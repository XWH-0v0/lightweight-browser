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
/// <c>GetProcessMemoryInfo</c> for per-process private bytes.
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
