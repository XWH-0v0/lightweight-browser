using System.Globalization;

namespace Skiff.Core.Settings;

/// <summary>
/// Builds the Chromium command-line switches Skiff passes through
/// <c>CoreWebView2EnvironmentOptions.AdditionalBrowserArguments</c> at
/// environment creation time.
/// </summary>
/// <remarks>
/// Only the MSE buffer caps are exposed for now (design §5.1.3): the official
/// defaults are left untouched unless the user configured an override, so an
/// unset setting produces an empty argument string and WebView2 behaves exactly
/// as before. The environment is a process-wide singleton, so a change here only
/// takes effect after the application restarts (surfaced by the settings view).
/// </remarks>
public static class BrowserArguments
{
    /// <summary>Chromium switch capping the per-stream video MSE buffer, in MiB.</summary>
    public const string MseVideoBufferSizeLimitSwitch = "--mse-video-buffer-size-limit-mb";

    /// <summary>Chromium switch capping the per-stream audio MSE buffer, in MiB.</summary>
    public const string MseAudioBufferSizeLimitSwitch = "--mse-audio-buffer-size-limit-mb";

    /// <summary>
    /// The argument string for <paramref name="settings"/>, or an empty string
    /// when neither MSE override is configured. A null settings snapshot also
    /// yields an empty string (nothing configured).
    /// </summary>
    public static string Build(SkiffSettings? settings)
    {
        return settings is null
            ? string.Empty
            : Build(settings.MseVideoBufferMb, settings.MseAudioBufferMb);
    }

    /// <summary>
    /// The argument string for the two MSE overrides. A null override leaves the
    /// official default in place (no switch); a non-positive value is treated as
    /// unconfigured so a hand-edited settings file can never feed Chromium an
    /// invalid switch value.
    /// </summary>
    public static string Build(int? videoBufferMb, int? audioBufferMb)
    {
        var parts = new List<string>(2);
        if (videoBufferMb is > 0)
        {
            parts.Add(Format(MseVideoBufferSizeLimitSwitch, videoBufferMb.Value));
        }

        if (audioBufferMb is > 0)
        {
            parts.Add(Format(MseAudioBufferSizeLimitSwitch, audioBufferMb.Value));
        }

        return string.Join(' ', parts);
    }

    private static string Format(string @switch, int megabytes) =>
        @switch + "=" + megabytes.ToString(CultureInfo.InvariantCulture);
}
