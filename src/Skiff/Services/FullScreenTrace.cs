using System.IO;
using System.Text;

namespace Skiff.Services;

/// <summary>
/// Env-gated append-only trace for the content-fullscreen host adaptation
/// (maximized-host grant-abort investigation). Enabled only when
/// <see cref="EnvironmentVariable"/> names a writable file; otherwise every
/// call is a no-op. Mirrors <see cref="LifecycleTrace"/> conventions: flushed
/// per line, FileShare.Read, never throws into the shell.
/// </summary>
internal sealed class FullScreenTrace
{
    /// <summary>Set to a writable file path to enable the trace.</summary>
    public const string EnvironmentVariable = "SKIFF_FULLSCREEN_TRACE";

    private readonly StreamWriter _writer;
    private readonly object _gate = new();

    private FullScreenTrace(StreamWriter writer)
    {
        _writer = writer;
    }

    public static FullScreenTrace? OpenFromEnvironment()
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

            var stream = new FileStream(fullPath, FileMode.Append, FileAccess.Write, FileShare.Read);
            var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            return new FullScreenTrace(writer);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void Write(string kind, string detail)
    {
        try
        {
            lock (_gate)
            {
                _writer.WriteLine($"{DateTimeOffset.Now:yyyy-MM-ddTHH:mm:ss.fffffffzzz}\t{kind}\t{detail}");
            }
        }
        catch (Exception)
        {
            // A diagnostic facility must never break the shell.
        }
    }
}
