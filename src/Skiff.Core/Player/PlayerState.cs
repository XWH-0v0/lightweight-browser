using System.Text.Json;

namespace Skiff.Core.Player;

/// <summary>
/// Snapshot of the page's main video, captured by the injected monitor probe
/// (<c>src/Skiff/Assets/monitor.js</c>) and delivered as a WebMessage:
/// <c>{ "type": "player", ...PlayerState fields, "readyState": int, "bufferedEnd": double }</c>.
/// </summary>
/// <param name="Url">Page URL that owns the video.</param>
/// <param name="CurrentTime">Playback position in seconds; must be ≥ 0.</param>
/// <param name="PlaybackRate">Playback speed; must be in (0, 16].</param>
/// <param name="Volume">Volume in [0, 1].</param>
/// <param name="Muted">Whether the main video is muted.</param>
/// <param name="Fullscreen">Whether the page is in fullscreen.</param>
/// <param name="PartIndex">0-based part index; 0 for single-part pages or when the site has no part parameter.</param>
/// <param name="QualityLabel">Site-provided quality label (e.g. "1080P") when discoverable; otherwise <c>null</c>.</param>
/// <param name="Paused">Whether the main video is paused. Defaults to <c>true</c> when a message predates the field, so an unknown pause state can never fabricate an audibility exemption.</param>
public record PlayerState(
    string Url,
    double CurrentTime,
    double PlaybackRate,
    double Volume,
    bool Muted,
    bool Fullscreen,
    int PartIndex,
    string? QualityLabel,
    bool Paused = true)
{
    /// <summary>Upper bound of the supported playback-rate range, inclusive.</summary>
    private const double MaxPlaybackRate = 16.0;

    /// <summary>
    /// Parses a player WebMessage. Returns <c>null</c> — never throws — when the
    /// JSON is malformed, is not an object, omits any required video field, has a
    /// required field of the wrong type, or carries an out-of-range value:
    /// <c>playbackRate</c> must be in (0, 16], <c>volume</c> in [0, 1] and
    /// <c>currentTime</c> ≥ 0. Unknown extra fields (<c>type</c>,
    /// <c>readyState</c>, <c>bufferedEnd</c>, …) are ignored. <c>paused</c> is
    /// optional for compatibility with messages from before it was reported;
    /// when absent <see cref="Paused"/> is <c>true</c>.
    /// </summary>
    public static PlayerState? Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (!TryGetString(root, "url", out var url) || string.IsNullOrWhiteSpace(url))
            {
                return null;
            }

            if (!TryGetFiniteDouble(root, "currentTime", out var currentTime) || currentTime < 0)
            {
                return null;
            }

            if (!TryGetFiniteDouble(root, "playbackRate", out var playbackRate)
                || playbackRate <= 0
                || playbackRate > MaxPlaybackRate)
            {
                return null;
            }

            if (!TryGetFiniteDouble(root, "volume", out var volume) || volume < 0 || volume > 1)
            {
                return null;
            }

            if (!TryGetBoolean(root, "muted", out var muted)
                || !TryGetBoolean(root, "fullscreen", out var fullscreen)
                || !TryGetInt32(root, "partIndex", out var partIndex))
            {
                return null;
            }

            // Optional: older messages (and older monitor.js builds) omit paused.
            // Absent means "unknown", which is conservatively treated as paused.
            var paused = true;
            if (root.TryGetProperty("paused", out _) && !TryGetBoolean(root, "paused", out paused))
            {
                return null;
            }

            return new PlayerState(
                url,
                currentTime,
                playbackRate,
                volume,
                muted,
                fullscreen,
                partIndex,
                GetQualityLabel(root),
                paused);
        }
        catch (Exception)
        {
            // Parsing must never take down the monitoring pipeline: an unexpected
            // message shape simply means "no state", not a crash.
            return null;
        }
    }

    private static string? GetQualityLabel(JsonElement root)
    {
        if (!root.TryGetProperty("qualityLabel", out var element))
        {
            return null;
        }

        return element.ValueKind == JsonValueKind.String ? element.GetString() : null;
    }

    private static bool TryGetString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString() ?? string.Empty;
        return true;
    }

    private static bool TryGetFiniteDouble(JsonElement root, string name, out double value)
    {
        value = 0;
        return root.TryGetProperty(name, out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetDouble(out value)
            && double.IsFinite(value);
    }

    private static bool TryGetBoolean(JsonElement root, string name, out bool value)
    {
        value = false;
        if (!root.TryGetProperty(name, out var element))
        {
            return false;
        }

        if (element.ValueKind == JsonValueKind.True)
        {
            value = true;
            return true;
        }

        return element.ValueKind == JsonValueKind.False;
    }

    private static bool TryGetInt32(JsonElement root, string name, out int value)
    {
        value = 0;
        return root.TryGetProperty(name, out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetInt32(out value);
    }
}
