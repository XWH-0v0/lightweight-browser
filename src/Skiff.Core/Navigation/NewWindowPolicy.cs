namespace Skiff.Core.Navigation;

/// <summary>
/// Pure decisions for the new-window→new-tab path (the shell handles
/// <c>CoreWebView2.NewWindowRequested</c> and opens every request as a tab in
/// the same window instead of letting WebView2 spawn a top-level popup).
/// </summary>
public static class NewWindowPolicy
{
    /// <summary>
    /// Target for a blank request: <c>window.open('')</c> / <c>window.open()</c>
    /// report an empty URI, and a tab must still be navigable (the opener may
    /// then write into the returned WindowProxy).
    /// </summary>
    public const string BlankUrl = "about:blank";

    /// <summary>
    /// Normalizes the requested new-window URI: null/empty/whitespace becomes
    /// <see cref="BlankUrl"/>; any other value passes through verbatim (it is
    /// already a valid navigation target reported by the runtime).
    /// </summary>
    public static string ResolveTargetUri(string? requestedUri) =>
        string.IsNullOrWhiteSpace(requestedUri) ? BlankUrl : requestedUri;

    /// <summary>
    /// Whether the new-window fallback navigation should fire: only for a real
    /// target whose navigation never started. A blank target is legitimately
    /// blank — the opener may already have written into it through the returned
    /// WindowProxy (<c>document.write</c> fires no NavigationStarting), so
    /// re-navigating it would wipe that content (final-review F3).
    /// </summary>
    public static bool ShouldFallbackNavigate(string? targetUri, bool navigationStarted) =>
        !navigationStarted
        && !string.IsNullOrWhiteSpace(targetUri)
        && !string.Equals(targetUri, BlankUrl, StringComparison.OrdinalIgnoreCase);
}
