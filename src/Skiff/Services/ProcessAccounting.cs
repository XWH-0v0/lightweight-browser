using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32.SafeHandles;
using Skiff.Core.Memory;

namespace Skiff.Services;

/// <summary>
/// One snapshot of the memory used by the processes of the shared WebView2
/// environment, plus the tab → owning-process map those processes are
/// attributed to. The sampling cadence (10s in M0) is driven by the caller.
/// </summary>
public interface IProcessAccounting
{
    /// <summary>
    /// Takes one process snapshot, refreshing <see cref="FrameMap"/> from the
    /// same WebView2 process-info call used for the snapshot.
    /// </summary>
    Task<IReadOnlyList<ProcessSample>> SampleAsync();

    /// <summary>
    /// Tab → owning process ids as of the last <see cref="SampleAsync"/>, built
    /// by joining each renderer's hosted frame ids against every tab's main
    /// frame id (see <see cref="TabFrameAttribution"/>). Empty before the first
    /// sample.
    /// </summary>
    IReadOnlyDictionary<string, IReadOnlyList<int>> FrameMap { get; }
}

/// <summary>
/// Process accounting backed by the WebView2 process-info API
/// (<see cref="CoreWebView2Environment.GetProcessExtendedInfosAsync"/>), whose
/// extended infos carry the renderer → frame association, and by
/// <c>GetProcessMemoryInfo</c> for per-process private bytes. When that API is
/// unavailable (an Evergreen runtime older than the SDK) the snapshot falls back
/// to enumerating the WebView2 browser process's child processes and classifying
/// them by their <c>--type=</c> command-line switch.
/// </summary>
public sealed class ProcessAccounting : IProcessAccounting
{
    /// <summary>
    /// Legacy M0 pseudo-tab id. Attribution now uses the real tab ids reported by
    /// <c>TabManager</c>; the constant survives only so older diagnostics/tests
    /// that still name it keep compiling.
    /// </summary>
    public const string MainTabId = "main";

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessVmRead = 0x0010;

    private static readonly IReadOnlyDictionary<string, uint> EmptyTabMainFrameIds =
        new Dictionary<string, uint>();

    private readonly CoreWebView2Environment _environment;
    private readonly Func<IReadOnlyDictionary<string, uint>>? _tabMainFrameIds;
    private IReadOnlyDictionary<string, IReadOnlyList<int>> _frameMap =
        new Dictionary<string, IReadOnlyList<int>>();

    /// <param name="environment">The shared environment whose process group is sampled.</param>
    /// <param name="tabMainFrameIds">
    /// Optional seam returning each live tab's main frame id (<c>TabManager</c>).
    /// Queried on every sample so a rebuilt/re-adopted controller is picked up;
    /// a tab whose id is still unknown maps as <c>0</c> and receives shared
    /// processes only.
    /// </param>
    public ProcessAccounting(
        CoreWebView2Environment environment,
        Func<IReadOnlyDictionary<string, uint>>? tabMainFrameIds = null)
    {
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _tabMainFrameIds = tabMainFrameIds;
    }

    public IReadOnlyDictionary<string, IReadOnlyList<int>> FrameMap => _frameMap;

    public async Task<IReadOnlyList<ProcessSample>> SampleAsync()
    {
        // Snapshot the tab frame ids on the caller's (UI) thread before the
        // WebView2 await resumes on the thread pool: TabManager is UI-thread
        // affine, and the snapshot also keeps attribution consistent for this
        // one sample even if a tab is created/closed meanwhile.
        var tabMainFrameIds = GetTabMainFrameIds();
        try
        {
            return await SampleFromWebView2Async(tabMainFrameIds).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Older Evergreen runtimes may not implement the process-info API
            // (or the call may fail for this environment); the spec's fallback is
            // child-process enumeration plus command-line type classification.
            Debug.WriteLine(
                $"[mem] WebView2 process-info API unavailable ({ex.GetType().Name}: {ex.Message}); "
                + "falling back to process-tree enumeration.");
            return SampleFromProcessTree(tabMainFrameIds);
        }
    }

    private async Task<IReadOnlyList<ProcessSample>> SampleFromWebView2Async(
        IReadOnlyDictionary<string, uint> tabMainFrameIds)
    {
        var extendedInfos = await _environment.GetProcessExtendedInfosAsync().ConfigureAwait(false);
        var at = DateTimeOffset.Now;
        var samples = new List<ProcessSample>(extendedInfos.Count);
        var rendererProcesses = new List<FrameAttributedProcess>();

        foreach (var extendedInfo in extendedInfos)
        {
            var processInfo = extendedInfo.ProcessInfo;
            var kind = MapKind(processInfo.Kind);

            if (kind == ProcessKind.Renderer)
            {
                // The same process-info call carries the renderer → frame
                // association, so attribution and the memory snapshot describe
                // one instant. A renderer with no frames is still recorded: the
                // join treats it as shared (pure iframe/worker/stale process).
                var frameIds = new List<uint>();
                try
                {
                    foreach (var frameInfo in extendedInfo.AssociatedFrameInfos)
                    {
                        if (frameInfo.FrameId != 0)
                        {
                            frameIds.Add(frameInfo.FrameId);
                        }
                    }
                }
                catch (Exception ex)
                {
                    // An older Evergreen runtime may not expose frame ids; the
                    // renderer then behaves like an unattributable process and is
                    // counted as shared instead of breaking the whole snapshot.
                    Debug.WriteLine(
                        $"[mem] frame association unavailable for pid {processInfo.ProcessId} "
                        + $"({ex.GetType().Name}: {ex.Message}); treating it as shared.");
                    frameIds.Clear();
                }

                rendererProcesses.Add(new FrameAttributedProcess(processInfo.ProcessId, frameIds));
            }

            if (TryReadPrivateBytes(processInfo.ProcessId, out var privateBytes))
            {
                samples.Add(new ProcessSample(processInfo.ProcessId, kind, privateBytes, at));
            }
        }

        _frameMap = TabFrameAttribution.BuildMap(tabMainFrameIds, rendererProcesses);
        return samples;
    }

    /// <summary>
    /// Fallback for runtimes without <c>GetProcessExtendedInfosAsync</c>: the
    /// browser process is the <c>msedgewebview2.exe</c> process whose parent is
    /// Skiff itself; its direct children are classified by the Chromium
    /// <c>--type=</c> switch. WMI exposes no frame association, so every renderer
    /// child is mapped to every tab as a shared (full-count) process — the same
    /// conservative convention the frame join uses for unattributable
    /// iframe/worker renderers.
    /// </summary>
    private IReadOnlyList<ProcessSample> SampleFromProcessTree(
        IReadOnlyDictionary<string, uint> tabMainFrameIds)
    {
        var at = DateTimeOffset.Now;
        var samples = new List<ProcessSample>();
        var rendererProcesses = new List<FrameAttributedProcess>();

        var webView2Processes = QueryWebView2Processes();
        var browserPid = 0;
        foreach (var process in webView2Processes)
        {
            if (process.ParentPid == Environment.ProcessId)
            {
                browserPid = process.Pid;
                break;
            }
        }

        if (browserPid != 0)
        {
            foreach (var process in webView2Processes)
            {
                ProcessKind kind;
                if (process.Pid == browserPid)
                {
                    kind = ProcessKind.Browser;
                }
                else if (process.ParentPid == browserPid)
                {
                    kind = ClassifyByCommandLine(process.CommandLine);
                    if (kind == ProcessKind.Renderer)
                    {
                        rendererProcesses.Add(new FrameAttributedProcess(
                            process.Pid,
                            Array.Empty<uint>()));
                    }
                }
                else
                {
                    continue;
                }

                if (TryReadPrivateBytes(process.Pid, out var privateBytes))
                {
                    samples.Add(new ProcessSample(process.Pid, kind, privateBytes, at));
                }
            }
        }

        _frameMap = TabFrameAttribution.BuildMap(tabMainFrameIds, rendererProcesses);
        return samples;
    }

    private IReadOnlyDictionary<string, uint> GetTabMainFrameIds()
    {
        if (_tabMainFrameIds is null)
        {
            return EmptyTabMainFrameIds;
        }

        try
        {
            return _tabMainFrameIds();
        }
        catch (Exception ex)
        {
            // Attribution is best effort: a failing provider must not break the
            // memory snapshot the HUD/CSV depend on.
            Debug.WriteLine($"[mem] tab frame id provider failed: {ex.GetType().Name}: {ex.Message}");
            return EmptyTabMainFrameIds;
        }
    }

    private static List<(int Pid, int ParentPid, string CommandLine)> QueryWebView2Processes()
    {
        const string query =
            "SELECT ProcessId, ParentProcessId, CommandLine FROM Win32_Process WHERE Name = 'msedgewebview2.exe'";
        var processes = new List<(int Pid, int ParentPid, string CommandLine)>();
        using var searcher = new ManagementObjectSearcher(query);
        using var results = searcher.Get();
        foreach (ManagementBaseObject result in results)
        {
            try
            {
                processes.Add((
                    Convert.ToInt32(result["ProcessId"], CultureInfo.InvariantCulture),
                    Convert.ToInt32(result["ParentProcessId"], CultureInfo.InvariantCulture),
                    result["CommandLine"] as string ?? string.Empty));
            }
            finally
            {
                result.Dispose();
            }
        }

        return processes;
    }

    private static ProcessKind ClassifyByCommandLine(string commandLine)
    {
        if (commandLine.Contains("--type=renderer", StringComparison.OrdinalIgnoreCase))
        {
            return ProcessKind.Renderer;
        }

        if (commandLine.Contains("--type=gpu-process", StringComparison.OrdinalIgnoreCase))
        {
            return ProcessKind.Gpu;
        }

        if (commandLine.Contains("--type=utility", StringComparison.OrdinalIgnoreCase))
        {
            return ProcessKind.Utility;
        }

        return ProcessKind.Other;
    }

    private static ProcessKind MapKind(CoreWebView2ProcessKind kind) => kind switch
    {
        CoreWebView2ProcessKind.Browser => ProcessKind.Browser,
        CoreWebView2ProcessKind.Renderer => ProcessKind.Renderer,
        CoreWebView2ProcessKind.Gpu => ProcessKind.Gpu,
        CoreWebView2ProcessKind.Utility => ProcessKind.Utility,
        _ => ProcessKind.Other,
    };

    private static bool TryReadPrivateBytes(int pid, out long privateBytes)
    {
        privateBytes = 0;

        using var processHandle = OpenProcess(
            ProcessQueryLimitedInformation | ProcessVmRead,
            inheritHandle: false,
            (uint)pid);
        if (processHandle.IsInvalid)
        {
            return false;
        }

        var counters = new ProcessMemoryCountersEx
        {
            Size = (uint)Marshal.SizeOf<ProcessMemoryCountersEx>(),
        };
        if (!GetProcessMemoryInfo(processHandle, ref counters, counters.Size))
        {
            return false;
        }

        privateBytes = (long)counters.PrivateUsage;
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx
    {
        public uint Size;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
        public nuint PrivateUsage;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(
        uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        uint processId);

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(
        SafeProcessHandle process,
        ref ProcessMemoryCountersEx counters,
        uint size);
}
