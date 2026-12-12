using System.Globalization;
using Skiff.Core.Lifecycle;
using Skiff.Core.Memory;

namespace Skiff.Core.Settings;

/// <summary>
/// Raw text/toggle state of the settings form. The WPF <c>SettingsView</c> only
/// moves strings in and out of these members; every parse, normalization and
/// validation decision lives in <see cref="SettingsForm"/> so it is unit-testable
/// without a UI.
/// </summary>
/// <param name="LowAfter">Hidden time before a tab drops to Low, as hh:mm:ss or, for a day or more, d.hh:mm:ss.</param>
/// <param name="FrozenAfter">Hidden time before a tab freezes, as hh:mm:ss or, for a day or more, d.hh:mm:ss.</param>
/// <param name="DiscardAfter">Hidden time before a tab is discarded, as hh:mm:ss or, for a day or more, d.hh:mm:ss.</param>
/// <param name="AudioProtection">Audio-stop protection tail, as hh:mm:ss or, for a day or more, d.hh:mm:ss.</param>
/// <param name="SoftMb">Watchdog soft budget in whole MiB.</param>
/// <param name="HardMb">Watchdog hard budget in whole MiB.</param>
/// <param name="SlopeMb">Watchdog growth-slope budget in whole MiB.</param>
/// <param name="SlopeWindow">Watchdog slope look-back window, as hh:mm:ss or, for a day or more, d.hh:mm:ss.</param>
/// <param name="MinRestartInterval">Watchdog restart debounce interval, as hh:mm:ss or, for a day or more, d.hh:mm:ss.</param>
/// <param name="Whitelist">One whitelisted host per line.</param>
/// <param name="BlocklistEnabled">Whether the tracker blocklist is active.</param>
/// <param name="MseVideoBufferMb">Video MSE buffer cap in MiB; empty = official default.</param>
/// <param name="MseAudioBufferMb">Audio MSE buffer cap in MiB; empty = official default.</param>
/// <param name="FollowSystemProxy">Reserved M2 switch: follow the system proxy.</param>
/// <param name="DoNotDisturb">Governance pause ("do not disturb").</param>
/// <param name="Theme">UI theme name; normalized to system/light/dark on build.</param>
public record SettingsFormData(
    string LowAfter,
    string FrozenAfter,
    string DiscardAfter,
    string AudioProtection,
    string SoftMb,
    string HardMb,
    string SlopeMb,
    string SlopeWindow,
    string MinRestartInterval,
    string Whitelist,
    bool BlocklistEnabled,
    string MseVideoBufferMb,
    string MseAudioBufferMb,
    bool FollowSystemProxy,
    bool DoNotDisturb,
    string Theme = "system");

/// <summary>
/// Converts between <see cref="SkiffSettings"/> and <see cref="SettingsFormData"/>
/// with validation and normalization. Pure logic: no file I/O, no WPF.
/// </summary>
/// <remarks>
/// Watchdog budgets are edited in whole MiB (the design's budget unit) and
/// converted to the byte values <see cref="WatchdogConfig"/> stores. A
/// hand-edited settings file whose byte value is not a whole MiB is therefore
/// rounded down for display and saved back as the displayed MiB value; that is
/// the deliberate, documented boundary of the form (the JSON file stays the
/// source of truth for exact byte values).
/// </remarks>
public static class SettingsForm
{
    /// <summary>Bytes in one MiB, matching the default budget values exactly.</summary>
    public const long BytesPerMegabyte = 1024L * 1024L;

    /// <summary>
    /// Fills the form from <paramref name="settings"/>: durations as hh:mm:ss
    /// (or d.hh:mm:ss for a day or more),
    /// budgets as whole MiB, an empty MSE field for the official default.
    /// </summary>
    public static SettingsFormData ToFormData(SkiffSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return new SettingsFormData(
            FormatDuration(settings.Lifecycle.LowAfter),
            FormatDuration(settings.Lifecycle.FrozenAfter),
            FormatDuration(settings.Lifecycle.DiscardAfter),
            FormatDuration(settings.Lifecycle.AudioProtection),
            FormatMegabytes(settings.Watchdog.SoftBytes),
            FormatMegabytes(settings.Watchdog.HardBytes),
            FormatMegabytes(settings.Watchdog.SlopeBytes),
            FormatDuration(settings.Watchdog.SlopeWindow),
            FormatDuration(settings.Watchdog.MinRestartInterval),
            FormatWhitelist(settings.Whitelist),
            settings.BlocklistEnabled,
            FormatOptionalMegabytes(settings.MseVideoBufferMb),
            FormatOptionalMegabytes(settings.MseAudioBufferMb),
            settings.FollowSystemProxy,
            settings.DoNotDisturb,
            settings.Theme);
    }

    /// <summary>
    /// Validates and normalizes <paramref name="data"/>. Returns <c>false</c>
    /// with every human-readable problem in <paramref name="errors"/> when any
    /// field is unusable; <paramref name="settings"/> then holds the defaults and
    /// must not be saved.
    /// </summary>
    public static bool TryBuild(
        SettingsFormData data,
        out SkiffSettings settings,
        out IReadOnlyList<string> errors)
    {
        ArgumentNullException.ThrowIfNull(data);

        var problems = new List<string>();

        var lowAfter = ParseDuration(data.LowAfter, "生命周期 Low 阈值", problems);
        var frozenAfter = ParseDuration(data.FrozenAfter, "生命周期 Frozen 阈值", problems);
        var discardAfter = ParseDuration(data.DiscardAfter, "生命周期 Discard 阈值", problems);
        var audioProtection = ParseDuration(data.AudioProtection, "发声保护尾时长", problems);

        var softMb = ParseMegabytes(data.SoftMb, "看门狗软预算", problems);
        var hardMb = ParseMegabytes(data.HardMb, "看门狗硬预算", problems);
        var slopeMb = ParseMegabytes(data.SlopeMb, "看门狗斜率预算", problems);
        var slopeWindow = ParseDuration(data.SlopeWindow, "斜率窗口", problems);
        var minRestartInterval = ParseDuration(data.MinRestartInterval, "最小重启间隔", problems);

        var videoMb = ParseOptionalMegabytes(data.MseVideoBufferMb, "MSE 视频缓冲上限", problems);
        var audioMb = ParseOptionalMegabytes(data.MseAudioBufferMb, "MSE 音频缓冲上限", problems);

        if (lowAfter > TimeSpan.Zero
            && frozenAfter > TimeSpan.Zero
            && discardAfter > TimeSpan.Zero
            && !(lowAfter < frozenAfter && frozenAfter < discardAfter))
        {
            problems.Add("生命周期阈值需满足 Low < Frozen < Discard。");
        }

        if (softMb > 0 && hardMb > 0 && softMb >= hardMb)
        {
            problems.Add("看门狗软预算必须小于硬预算。");
        }

        if (problems.Count > 0)
        {
            settings = SkiffSettings.Default;
            errors = problems;
            return false;
        }

        settings = new SkiffSettings(
            new LifecycleThresholds(lowAfter, frozenAfter, discardAfter, audioProtection),
            new WatchdogConfig(
                softMb * BytesPerMegabyte,
                hardMb * BytesPerMegabyte,
                slopeMb * BytesPerMegabyte,
                slopeWindow,
                minRestartInterval),
            ParseWhitelist(data.Whitelist),
            data.BlocklistEnabled,
            videoMb,
            audioMb,
            data.FollowSystemProxy,
            data.DoNotDisturb,
            SkiffSettings.NormalizeTheme(data.Theme));
        errors = Array.Empty<string>();
        return true;
    }

    /// <summary>Duration formats the form accepts, most common first.</summary>
    /// <remarks>
    /// Explicit formats are required: <see cref="TimeSpan.TryParse(string?, IFormatProvider, out TimeSpan)"/>
    /// reads a three-part value whose first component is ≥ 24 as DAYS
    /// (the <c>d:hh:mm:ss</c> form), so "24:00:00" would silently become 24 days.
    /// Here bare hours are limited to 0-23 and anything ≥ 24 h must be written
    /// day-qualified (<c>d.hh:mm:ss</c>), which is exactly what
    /// <see cref="FormatDuration"/> emits.
    /// </remarks>
    private static readonly string[] DurationFormats =
    [
        @"hh\:mm\:ss",
        @"h\:mm\:ss",
        @"d\.hh\:mm\:ss",
        @"d\.h\:mm\:ss",
    ];

    /// <summary>
    /// Parses a positive duration written as <c>hh:mm:ss</c> or, for values of a
    /// day or more, <c>d.hh:mm:ss</c>. A plain number is rejected on purpose:
    /// <see cref="TimeSpan"/> would read "5" as five days, which is never a
    /// threshold a user means to type. Zero and negative values are rejected too
    /// because every field this parser feeds is a positive threshold.
    /// </summary>
    public static bool TryParseDuration(string? text, out TimeSpan value)
    {
        value = default;
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        return TimeSpan.TryParseExact(
                trimmed,
                DurationFormats,
                CultureInfo.InvariantCulture,
                out value)
            && value > TimeSpan.Zero;
    }

    /// <summary>
    /// Formats a duration as <c>hh:mm:ss</c>, or as <c>d.hh:mm:ss</c> once it is a
    /// whole day or more (invariant culture). Dropping the day component here
    /// would make every ≥24 h value impossible to round-trip.
    /// </summary>
    public static string FormatDuration(TimeSpan value) =>
        value.Days > 0
            ? value.ToString(@"d\.hh\:mm\:ss", CultureInfo.InvariantCulture)
            : value.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);

    /// <summary>
    /// Parses an optional whole-MiB value: null/blank means "use the official
    /// default", anything else must be a positive integer.
    /// </summary>
    public static bool TryParseOptionalMegabytes(string? text, out int? value)
    {
        value = null;
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return true;
        }

        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0)
        {
            value = parsed;
            return true;
        }

        return false;
    }

    /// <summary>Formats an optional MiB value; null becomes an empty field.</summary>
    public static string FormatOptionalMegabytes(int? megabytes) =>
        megabytes?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    /// <summary>Formats a byte budget as whole MiB.</summary>
    public static string FormatMegabytes(long bytes) =>
        (bytes / BytesPerMegabyte).ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Splits the multiline whitelist field into a case-insensitive host set:
    /// surrounding whitespace is trimmed, blank lines and duplicates dropped.
    /// </summary>
    public static HashSet<string> ParseWhitelist(string? multiline)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(multiline))
        {
            return hosts;
        }

        foreach (var line in multiline.Split(
                     ["\r\n", "\n", "\r"],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var host = line.Trim();
            if (host.Length > 0)
            {
                hosts.Add(host);
            }
        }

        return hosts;
    }

    /// <summary>
    /// Renders the whitelist as one host per line. Ordering is case-insensitive
    /// alphabetical so an unchanged set always displays identically.
    /// </summary>
    public static string FormatWhitelist(IEnumerable<string> hosts)
    {
        ArgumentNullException.ThrowIfNull(hosts);
        return string.Join(
            Environment.NewLine,
            hosts.OrderBy(host => host, StringComparer.OrdinalIgnoreCase));
    }

    private static TimeSpan ParseDuration(string? text, string label, List<string> problems)
    {
        if (TryParseDuration(text, out var value) && value > TimeSpan.Zero)
        {
            return value;
        }

        problems.Add(
            $"{label}必须是大于 0 的时间（格式 hh:mm:ss；≥24 小时用 d.hh:mm:ss，例如 1.00:00:00）。");
        return TimeSpan.Zero;
    }

    private static int ParseMegabytes(string? text, string label, List<string> problems)
    {
        if (int.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            && value > 0)
        {
            return value;
        }

        problems.Add($"{label}必须是大于 0 的整数（MiB）。");
        return 0;
    }

    private static int? ParseOptionalMegabytes(string? text, string label, List<string> problems)
    {
        if (TryParseOptionalMegabytes(text, out var value))
        {
            return value;
        }

        problems.Add($"{label}必须留空（官方默认）或为大于 0 的整数（MiB）。");
        return null;
    }
}
