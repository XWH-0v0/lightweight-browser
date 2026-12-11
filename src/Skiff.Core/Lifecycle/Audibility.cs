using Skiff.Core.Player;

namespace Skiff.Core.Lifecycle;

/// <summary>
/// Combines the two runtime sources of "this tab is producing audio":
/// <c>CoreWebView2.IsDocumentPlayingAudio</c> (reliable only for a
/// running/visible controller) and the page probe's <see cref="PlayerState"/>
/// (reported every second even while the controller is hidden). Pure function so
/// the lifecycle tests can cover every combination.
/// </summary>
public static class Audibility
{
    /// <summary>
    /// True when either the WebView2 core reports audio output, or the page's
    /// main video is actively playing unmuted with non-zero volume.
    /// </summary>
    /// <remarks>
    /// The player fallback matters because WebView2 reports
    /// <c>IsDocumentPlayingAudio == false</c> for a controller whose
    /// <c>IsVisible</c> is false, even while the page keeps playing. The probe
    /// state is cleared on navigation by <c>MonitorScript</c>, and <see cref="PlayerState.Paused"/>
    /// defaults to true when a message predates the field, so the fallback never
    /// fabricates audibility from stale/unknown data.
    /// </remarks>
    public static bool IsAudible(bool coreReportsAudio, PlayerState? player)
    {
        if (coreReportsAudio)
        {
            return true;
        }

        return player is not null
            && !player.Paused
            && !player.Muted
            && player.Volume > 0;
    }
}
