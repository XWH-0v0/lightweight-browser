using Skiff.Core.Player;

namespace Skiff.Core.Lifecycle;

/// <summary>
/// Combines the runtime sources of "this tab is producing audio":
/// <c>CoreWebView2.IsDocumentPlayingAudio</c> (reliable only for a
/// running/visible controller), the page probe's <see cref="PlayerState"/>
/// (reported every second even while the controller is hidden) and the probe's
/// media-agnostic audibility flag (monitor.js <c>{ "type": "audio" }</c>, which
/// covers hidden audio-only pages — music/podcast — that have no main video and
/// therefore no player message). Pure function so the lifecycle tests can cover
/// every combination.
/// </summary>
public static class Audibility
{
    /// <summary>
    /// True when the WebView2 core reports audio output, the page's main video is
    /// actively playing unmuted with non-zero volume, or any media element
    /// (audio or video) is playing unmuted with non-zero volume.
    /// </summary>
    /// <remarks>
    /// The player fallback matters because WebView2 reports
    /// <c>IsDocumentPlayingAudio == false</c> for a controller whose
    /// <c>IsVisible</c> is false, even while the page keeps playing. The probe
    /// state is cleared on navigation by <c>MonitorScript</c>, and <see cref="PlayerState.Paused"/>
    /// defaults to true when a message predates the field, so the fallback never
    /// fabricates audibility from stale/unknown data. <paramref name="mediaAudible"/>
    /// defaults to <c>false</c> so a document that has not reported the
    /// media-agnostic signal yet stays non-audible, exactly as before.
    /// </remarks>
    public static bool IsAudible(bool coreReportsAudio, PlayerState? player, bool mediaAudible = false)
    {
        if (coreReportsAudio)
        {
            return true;
        }

        if (mediaAudible)
        {
            return true;
        }

        return player is not null
            && !player.Paused
            && !player.Muted
            && player.Volume > 0;
    }
}
