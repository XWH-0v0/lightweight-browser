namespace Skiff.Core;

/// <summary>
/// Well-known file-system locations owned by Skiff.
/// </summary>
public static class SkiffPaths
{
    private static readonly string SkiffRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Skiff");

    /// <summary>
    /// WebView2 user data folder (UDF). Every WebView2 controller in the app
    /// must share this folder so that all tabs live in one browser process group.
    /// </summary>
    public static string UdfPath { get; } = Path.Combine(SkiffRoot, "UDF");

    /// <summary>
    /// Ordered tab session written on tab changes and read back on startup
    /// (see <see cref="Skiff.Core.Session.SessionStore"/>). Deliberately a
    /// sibling of the UDF: WebView2 owns everything below <see cref="UdfPath"/>.
    /// </summary>
    public static string SessionPath { get; } = Path.Combine(SkiffRoot, "session.json");

    /// <summary>
    /// Bookmark bar contents (see <see cref="Skiff.Core.Bookmarks.BookmarkStore"/>),
    /// also kept outside the WebView2-owned UDF.
    /// </summary>
    public static string BookmarksPath { get; } = Path.Combine(SkiffRoot, "bookmarks.json");

    /// <summary>
    /// User-editable settings (see <see cref="Settings.SkiffSettings"/>), read at
    /// startup and re-read by the lifecycle engine when the file changes. Kept
    /// outside the WebView2-owned UDF like the session and bookmark files.
    /// </summary>
    public static string SettingsPath { get; } = Path.Combine(SkiffRoot, "settings.json");

    /// <summary>
    /// Default target for the diagnostics CSV export. The diagnostics view opens
    /// its save dialog on this path, so pressing Save without browsing writes
    /// here instead of scattering measurement files.
    /// </summary>
    public static string DiagnosticsPath { get; } = Path.Combine(SkiffRoot, "diagnostics.csv");
}
