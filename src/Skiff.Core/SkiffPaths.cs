namespace Skiff.Core;

/// <summary>
/// Well-known file-system locations owned by Skiff.
/// </summary>
public static class SkiffPaths
{
    /// <summary>
    /// WebView2 user data folder (UDF). Every WebView2 controller in the app
    /// must share this folder so that all tabs live in one browser process group.
    /// </summary>
    public static string UdfPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Skiff",
        "UDF");
}
