namespace Skiff.Core;

/// <summary>
/// Crash-safe small-file writes: content goes to a sibling <c>.tmp</c> file that
/// is then moved over the target, so a crash mid-write can never leave a
/// half-written settings/session/bookmark file behind.
/// </summary>
public static class AtomicFile
{
    /// <summary>
    /// Writes <paramref name="contents"/> to <paramref name="path"/> through
    /// <c>path + ".tmp"</c>, creating the parent directory when needed. The
    /// target keeps its previous content until the replacement is complete.
    /// Throws <see cref="IOException"/> / <see cref="UnauthorizedAccessException"/>
    /// on failure; callers decide how to surface a failed save.
    /// </summary>
    public static void WriteAllText(string path, string contents)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(contents);

        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = fullPath + ".tmp";
        File.WriteAllText(tempPath, contents);
        File.Move(tempPath, fullPath, overwrite: true);
    }
}
