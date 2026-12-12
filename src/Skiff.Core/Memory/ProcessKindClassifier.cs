namespace Skiff.Core.Memory;

/// <summary>
/// Classifies a Chromium process by its <c>--type=</c> command-line switch. This
/// is the shared implementation behind the WebView2 process-info API's
/// <see cref="ProcessKind"/> mapping and the WMI/process-tree fallback, so the
/// memory snapshot and the kill guard agree on what a command line means.
/// </summary>
public static class ProcessKindClassifier
{
    /// <summary>
    /// Returns the Chromium role encoded in <paramref name="commandLine"/>. A
    /// command line without a known <c>--type=</c> switch maps to
    /// <see cref="ProcessKind.Other"/>; callers that know the switch is absent
    /// entirely (the browser main process) must handle that case themselves.
    /// </summary>
    /// <param name="commandLine">Full command line of the process.</param>
    public static ProcessKind ByCommandLine(string commandLine)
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
}
