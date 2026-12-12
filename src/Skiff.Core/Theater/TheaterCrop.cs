using System.Text.Json;

namespace Skiff.Core.Theater;

/// <summary>
/// Page-side "theatrical crop" (剧场裁剪): a CSS fragment that hides the
/// recommendation columns, sidebars and comment sections around a video while
/// keeping the player itself visible, plus the two scripts that apply and remove
/// it in a live document.
/// </summary>
/// <remarks>
/// Pure strings only: the shell injects <see cref="EnableScript"/> through
/// WebView2 (registered per document on a cropped tab) and
/// <see cref="DisableScript"/> when the user turns the crop off. The CSS targets
/// bilibili's video-page containers first and falls back to generic
/// sidebar/recommendation containers on other sites. No rule may hide the
/// player: every <c>display: none</c> selector is limited to the surrounding
/// chrome, and the player containers carry an explicit keep rule
/// (<see cref="PlayerKeepSelectors"/>).
/// </remarks>
public static class TheaterCrop
{
    /// <summary>DOM id of the injected <c>&lt;style&gt;</c> element.</summary>
    public const string StyleElementId = "skiff-theater-crop-style";

    /// <summary>
    /// Container selectors that stay visible. Kept separate from <see cref="Css"/>
    /// hide rules so a regression that hides one of these is detectable in tests
    /// and in review.
    /// </summary>
    public static readonly IReadOnlyList<string> PlayerKeepSelectors =
    [
        "#bilibili-player",
        "#playerWrap",
        ".bpx-player-container",
        ".bpx-player-video-area",
        ".bpx-player-video-wrap",
        "video",
    ];

    /// <summary>
    /// The CSS injected by <see cref="EnableScript"/>. Bilibili selectors come
    /// first (the M1 target site); the generic <c>aside</c> /
    /// recommendation-container fallbacks cover other sites.
    /// </summary>
    public const string Css =
        """
        /* Skiff theater crop v1: hide recommendations/sidebar/comments, keep the player. */
        #comment,
        #commentapp,
        #reco_list,
        bili-comments,
        .comment-container,
        .comment-list,
        .bili-comments,
        .reply-list,
        .video-comment,
        .right-container,
        .recommend-list,
        .recommend-container,
        .bili-video-card,
        .video-card,
        .video-page-special-card,
        .video-page-game-card,
        .ad-report,
        .video-page-ad,
        .rank-list-wrap,
        .pop-live-card,
        aside,
        [id^="reco"],
        [class*="recommend-list"],
        [class*="comment-container"] {
            display: none !important;
        }

        /* Player keep rule. These boxes never hide anything: if a broad hide
           selector above ever matched an ancestor, keeping the player visible is
           still the best recovery and matches the "only the player" promise. */
        #bilibili-player,
        #playerWrap,
        .bpx-player-container,
        .bpx-player-video-area,
        .bpx-player-video-wrap,
        video {
            visibility: visible !important;
        }
        """;

    /// <summary>
    /// Document-created script: creates (or updates) the style element. Executed
    /// in the page's main world, so it survives navigation when registered with
    /// <c>AddScriptToExecuteOnDocumentCreatedAsync</c>.
    /// </summary>
    /// <remarks>
    /// Only the top frame may inject: the document-created registration fires in
    /// every frame, while the disable path (<c>ExecuteScriptAsync</c>) only
    /// reaches the main frame, so a sub-frame injection would be an unremovable
    /// leftover. The pending DOMContentLoaded listener races a user disable and
    /// therefore re-checks <c>window.__skiffCropOff</c> before doing any work.
    /// When every known player container reports zero client rects (an ancestor
    /// is <c>display: none</c>, which the keep rule cannot rescue) the script
    /// fails open and removes its own style element instead of leaving a broken
    /// page.
    /// </remarks>
    public static string EnableScript { get; } = BuildEnableScript();

    /// <summary>Script that removes the style element from the live document.</summary>
    public static string DisableScript { get; } = BuildDisableScript();

    private static string BuildEnableScript()
    {
        // JSON-encode the CSS so quotes/newlines cannot break the JavaScript
        // string literal; the id is a compile-time constant without quotes.
        // The keep selectors travel as a JSON array generated from the single
        // source of truth, so CSS and script cannot drift apart.
        // The injector tolerates both a document that already has a root element
        // and the document-created moment where it does not yet: the style is
        // then created/updated again on DOMContentLoaded (or by the shell's
        // navigation-completed re-apply), so a missing root never throws.
        var cssLiteral = JsonSerializer.Serialize(Css);
        var keepLiteral = JsonSerializer.Serialize(PlayerKeepSelectors);
        return "(() => {"
            + "if (window.top !== window.self) { return; }"
            + "window.__skiffCropOff = false;"
            + "const id = '" + StyleElementId + "';"
            + "const css = " + cssLiteral + ";"
            + "const keep = " + keepLiteral + ";"
            + "const inject = () => {"
            + "if (window.__skiffCropOff) { return; }"
            + "let el = document.getElementById(id);"
            + "if (!el) { el = document.createElement('style'); el.id = id;"
            + "const root = document.head || document.documentElement;"
            + "if (root) { root.appendChild(el); } }"
            + "if (el) { el.textContent = css; }"
            + "const players = [];"
            + "for (const s of keep) { const found = document.querySelector(s); if (found) { players.push(found); } }"
            + "if (players.length > 0 && players.every(p => p.getClientRects().length === 0)) {"
            + "const style = document.getElementById(id);"
            + "if (style) { style.remove(); }"
            + "}"
            + "};"
            + "window.__skiffCropInject = inject;"
            + "inject();"
            + "document.addEventListener('DOMContentLoaded', inject, { once: true });"
            + "})();";
    }

    private static string BuildDisableScript() =>
        "(() => {"
        // Same frame rule as EnableScript: never run in a sub-frame.
        + "if (window.top !== window.self) { return; }"
        // Set the flag first: a pending DOMContentLoaded injector must see it as
        // soon as this script starts, and drop before touching the DOM.
        + "window.__skiffCropOff = true;"
        + "if (window.__skiffCropInject) {"
        + "document.removeEventListener('DOMContentLoaded', window.__skiffCropInject);"
        + "delete window.__skiffCropInject;"
        + "}"
        + "const el = document.getElementById('" + StyleElementId + "');"
        + "if (el) { el.remove(); }"
        + "})();";
}
