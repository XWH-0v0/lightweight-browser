using System.Globalization;
using System.IO;
using System.Text;
using Skiff.Core.Lifecycle;

namespace Skiff.Services;

/// <summary>
/// Env-gated, append-only diagnostic trace for the lifecycle engine (round-2
/// multi-tab audible investigation). Enabled only when the process environment
/// variable <see cref="EnvironmentVariable"/> names a file path; otherwise every
/// call is a no-op and the engine behaves exactly as without it.
/// </summary>
/// <remarks>
/// This is intentionally not compiled out in Release: real-machine diagnosis
/// uses a normal build. The file is opened with <see cref="FileShare.Read"/> and
/// flushed per line so an external tail/collector can follow it while Skiff
/// runs. Rows are tab-separated; the header is written only for an empty file.
/// </remarks>
internal sealed class LifecycleTrace : IDisposable
{
    /// <summary>Set to a writable file path to enable the trace.</summary>
    public const string EnvironmentVariable = "SKIFF_LIFECYCLE_TRACE";

    private const string Header =
        "at\tkind\ttabId\tisActive\tisAudible\tisPinned\thasFormInput\tisCapturing\t"
        + "isWhitelisted\thiddenFor\tsinceAudioStopped\tcurrentState\tnextState\taction\t"
        + "corePresent\tisSuspended\tisVisible\tdetail";

    private readonly StreamWriter _writer;
    private readonly object _gate = new();
    private bool _disposed;

    private LifecycleTrace(StreamWriter writer)
    {
        _writer = writer;
    }

    /// <summary>
    /// Opens the trace file named by <see cref="EnvironmentVariable"/>. Returns
    /// <c>null</c> when the variable is unset/empty or the file cannot be opened;
    /// a diagnostic facility must never break the browser shell.
    /// </summary>
    public static LifecycleTrace? OpenFromEnvironment()
    {
        try
        {
            var path = Environment.GetEnvironmentVariable(EnvironmentVariable);
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            var fullPath = Path.GetFullPath(path);
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var needsHeader = !File.Exists(fullPath) || new FileInfo(fullPath).Length == 0;
            var stream = new FileStream(fullPath, FileMode.Append, FileAccess.Write, FileShare.Read);
            var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = true,
            };
            var trace = new LifecycleTrace(writer);
            if (needsHeader)
            {
                trace.WriteRaw(Header);
            }

            return trace;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>One evaluated tab on one lifecycle tick.</summary>
    public void WriteTick(
        string tabId,
        bool isActive,
        bool isAudible,
        bool isPinned,
        bool hasFormInput,
        bool isCapturing,
        bool isWhitelisted,
        TimeSpan hiddenFor,
        TimeSpan sinceAudioStopped,
        TabLifecycleState currentState,
        TabLifecycleState nextState,
        string action,
        bool corePresent,
        bool isSuspended,
        bool isVisible,
        string detail)
    {
        WriteRaw(string.Join(
            '\t',
            Timestamp(),
            "tick",
            tabId,
            Bool(isActive),
            Bool(isAudible),
            Bool(isPinned),
            Bool(hasFormInput),
            Bool(isCapturing),
            Bool(isWhitelisted),
            Duration(hiddenFor),
            Duration(sinceAudioStopped),
            currentState.ToString(),
            nextState.ToString(),
            action,
            Bool(corePresent),
            Bool(isSuspended),
            Bool(isVisible),
            detail));
    }

    /// <summary>An event row (activation, discard/rebuild, settings reload, prune).</summary>
    public void WriteEvent(string kind, string tabId, string action, string detail)
    {
        WriteRaw(string.Join(
            '\t',
            Timestamp(),
            kind,
            tabId,
            "-",
            "-",
            "-",
            "-",
            "-",
            "-",
            "-",
            "-",
            "-",
            "-",
            action,
            "-",
            "-",
            "-",
            detail));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _writer.Dispose();
            }
            catch (Exception)
            {
                // Nothing useful to do while shutting down a diagnostic sink.
            }
        }
    }

    private void WriteRaw(string line)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                _writer.WriteLine(line);
            }
            catch (Exception)
            {
                // A full/locked trace file must not affect lifecycle behavior.
            }
        }
    }

    private static string Timestamp() =>
        DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture);

    private static string Bool(bool value) => value ? "true" : "false";

    private static string Duration(TimeSpan value) =>
        value.ToString("c", CultureInfo.InvariantCulture);
}
