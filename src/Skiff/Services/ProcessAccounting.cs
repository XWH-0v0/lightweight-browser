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
    /// Tab → owning process ids as of the last <see cref="SampleAsync"/>. For
    /// the single-tab M0 prototype this is either <c>{ "main": [renderers] }</c>
    /// or empty before the first sample.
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
    /// <summary>Tab id of the single M0 tab; multi-tab ids arrive with TabManager.</summary>
    public const string MainTabId = "main";

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessVmRead = 0x0010;

    private readonly CoreWebView2Environment _environment;
    private IReadOnlyDictionary<string, IReadOnlyList<int>> _frameMap =
        new Dictionary<string, IReadOnlyList<int>>();

    public ProcessAccounting(CoreWebView2Environment environment)
    {
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
    }

    public IReadOnlyDictionary<string, IReadOnlyList<int>> FrameMap => _frameMap;

    public async Task<IReadOnlyList<ProcessSample>> SampleAsync()
    {
        try
        {
            return await SampleFromWebView2Async().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Older Evergreen runtimes may not implement the process-info API
            // (or the call may fail for this environment); the spec's fallback is
            // child-process enumeration plus command-line type classification.
            Debug.WriteLine(
                $"[mem] WebView2 process-info API unavailable ({ex.GetType().Name}: {ex.Message}); "
                + "falling back to process-tree enumeration.");
            return SampleFromProcessTree();
        }
    }

    private async Task<IReadOnlyList<ProcessSample>> SampleFromWebView2Async()
    {
        var extendedInfos = await _environment.GetProcessExtendedInfosAsync().ConfigureAwait(false);
        var at = DateTimeOffset.Now;
        var samples = new List<ProcessSample>(extendedInfos.Count);
        var rendererPids = new List<int>();

        foreach (var extendedInfo in extendedInfos)
        {
            var processInfo = extendedInfo.ProcessInfo;
            var kind = MapKind(processInfo.Kind);

            // Only renderers with active frames belong to a tab; a renderer with
            // no frame association (e.g. a stale process) counts toward no tab.
            if (kind == ProcessKind.Renderer && extendedInfo.AssociatedFrameInfos.Count > 0)
            {
                rendererPids.Add(processInfo.ProcessId);
            }

            if (TryReadPrivateBytes(processInfo.ProcessId, out var privateBytes))
            {
                samples.Add(new ProcessSample(processInfo.ProcessId, kind, privateBytes, at));
            }
        }

        _frameMap = new Dictionary<string, IReadOnlyList<int>> { [MainTabId] = rendererPids };
        return samples;
    }

    /// <summary>
    /// Fallback for runtimes without <c>GetProcessExtendedInfosAsync</c>: the
    /// browser process is the <c>msedgewebview2.exe</c> process whose parent is
    /// Skiff itself; its direct children are classified by the Chromium
    /// <c>--type=</c> switch. Without frame association every renderer child is
    /// attributed to the single M0 tab.
    /// </summary>
    private IReadOnlyList<ProcessSample> SampleFromProcessTree()
    {
        var at = DateTimeOffset.Now;
        var samples = new List<ProcessSample>();
        var rendererPids = new List<int>();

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
                        rendererPids.Add(process.Pid);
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

        _frameMap = new Dictionary<string, IReadOnlyList<int>> { [MainTabId] = rendererPids };
        return samples;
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
