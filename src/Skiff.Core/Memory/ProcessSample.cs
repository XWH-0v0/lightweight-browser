namespace Skiff.Core.Memory;

/// <summary>
/// Chromium process role inside the shared WebView2 environment.
/// </summary>
public enum ProcessKind
{
    /// <summary>The browser (main) process that owns the shared environment.</summary>
    Browser,

    /// <summary>A renderer process that hosts page frames.</summary>
    Renderer,

    /// <summary>The GPU process.</summary>
    Gpu,

    /// <summary>A utility process (audio, network, storage, ...).</summary>
    Utility,

    /// <summary>Any other process kind (sandbox helper, PPAPI, unknown).</summary>
    Other,
}

/// <summary>
/// One memory observation of one process at one instant.
/// </summary>
/// <param name="Pid">Operating-system process id.</param>
/// <param name="Kind">Chromium role of the process.</param>
/// <param name="PrivateBytes">
/// Private commit bytes from <c>PROCESS_MEMORY_COUNTERS_EX.PrivateUsage</c>.
/// </param>
/// <param name="At">When the sample was taken.</param>
public record ProcessSample(int Pid, ProcessKind Kind, long PrivateBytes, DateTimeOffset At);
