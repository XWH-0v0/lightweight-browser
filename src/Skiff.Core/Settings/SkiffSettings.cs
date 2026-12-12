using System.Text.Json;
using Skiff.Core.Lifecycle;
using Skiff.Core.Memory;

namespace Skiff.Core.Settings;

/// <summary>
/// User-editable Skiff configuration: lifecycle and watchdog thresholds, the
/// per-site unload whitelist, the tracker blocklist switch, the video/audio
/// MSE buffer overrides, the governance "do not disturb" switch and the UI
/// theme.
/// </summary>
/// <remarks>
/// <see cref="Whitelist"/> is a mutable <see cref="HashSet{T}"/> and the
/// record-generated equality therefore compares it by reference. Compare two
/// settings by content (every field plus <see cref="HashSet{T}.SetEquals"/>) or
/// use <see cref="object.Equals(object)"/> only when both sides share the same
/// instance.
/// </remarks>
public record SkiffSettings(
    LifecycleThresholds Lifecycle,
    WatchdogConfig Watchdog,
    HashSet<string> Whitelist,
    bool BlocklistEnabled,
    int? MseVideoBufferMb,
    int? MseAudioBufferMb,
    bool FollowSystemProxy,
    bool DoNotDisturb = false,
    string Theme = "system")
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    /// <summary>Canonical theme names, lower-case, as persisted in the JSON.</summary>
    private static readonly string[] ThemeNames = ["system", "light", "dark"];

    /// <summary>
    /// Defaults: consumer lifecycle/watchdog thresholds, an empty whitelist,
    /// blocklist enabled, automatic MSE buffer sizing (null overrides), no
    /// explicit system proxy following, governance active and the system theme.
    /// </summary>
    /// <remarks>
    /// A fresh instance is returned on every access so that mutating one
    /// caller's whitelist can never leak into another caller's defaults.
    /// </remarks>
    public static SkiffSettings Default => new(
        LifecycleThresholds.Default,
        WatchdogConfig.Default,
        new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        BlocklistEnabled: true,
        MseVideoBufferMb: null,
        MseAudioBufferMb: null,
        FollowSystemProxy: false,
        DoNotDisturb: false,
        Theme: "system");

    /// <summary>
    /// Loads settings from <paramref name="path"/>. A missing, empty or corrupt
    /// file yields <see cref="Default"/>; this method never throws for bad input
    /// so a damaged user file cannot break startup.
    /// </summary>
    public static SkiffSettings Load(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return Default;
            }

            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                return Default;
            }

            var dto = JsonSerializer.Deserialize<SettingsDto>(json, JsonOptions);
            return dto is null ? Default : FromDto(dto);
        }
        catch (Exception)
        {
            // The settings file is user-editable: any corrupt byte sequence,
            // permission error or malformed JSON must fall back to defaults.
            return Default;
        }
    }

    /// <summary>
    /// Persists these settings to <paramref name="path"/> as indented JSON,
    /// creating the parent directory when needed. The write goes through
    /// <see cref="AtomicFile"/> (temp file + replace) so a crash mid-save cannot
    /// leave a half-written settings file behind.
    /// </summary>
    public void Save(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }

    private static SkiffSettings FromDto(SettingsDto dto)
    {
        return new SkiffSettings(
            NormalizeLifecycle(dto.Lifecycle),
            NormalizeWatchdog(dto.Watchdog),
            dto.Whitelist is null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(dto.Whitelist, StringComparer.OrdinalIgnoreCase),
            dto.BlocklistEnabled ?? Default.BlocklistEnabled,
            dto.MseVideoBufferMb,
            dto.MseAudioBufferMb,
            dto.FollowSystemProxy ?? Default.FollowSystemProxy,
            dto.DoNotDisturb ?? Default.DoNotDisturb,
            NormalizeTheme(dto.Theme));
    }

    /// <summary>
    /// Normalizes a persisted or user-entered theme name: surrounding whitespace
    /// is trimmed, <c>system</c>/<c>light</c>/<c>dark</c> are matched
    /// case-insensitively and returned in their canonical lower-case form, and
    /// anything else (null, blank or unknown) degrades to <c>system</c>. This is
    /// a normalization, not a validation: a hand-edited file never fails to load
    /// because of an unrecognized theme value.
    /// </summary>
    public static string NormalizeTheme(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return "system";
        }

        foreach (var theme in ThemeNames)
        {
            if (string.Equals(trimmed, theme, StringComparison.OrdinalIgnoreCase))
            {
                return theme;
            }
        }

        return "system";
    }

    /// <summary>
    /// Normalizes a partially hand-edited lifecycle object: a member that is
    /// missing from the JSON deserializes to <see cref="TimeSpan.Zero"/> (or a
    /// negative value), which would demote every tab immediately. Zero/negative
    /// thresholds therefore fall back to their defaults individually, leaving
    /// valid siblings untouched.
    /// </summary>
    private static LifecycleThresholds NormalizeLifecycle(LifecycleThresholds? thresholds)
    {
        if (thresholds is null)
        {
            return LifecycleThresholds.Default;
        }

        var defaults = LifecycleThresholds.Default;
        return new LifecycleThresholds(
            thresholds.LowAfter > TimeSpan.Zero ? thresholds.LowAfter : defaults.LowAfter,
            thresholds.FrozenAfter > TimeSpan.Zero ? thresholds.FrozenAfter : defaults.FrozenAfter,
            thresholds.DiscardAfter > TimeSpan.Zero ? thresholds.DiscardAfter : defaults.DiscardAfter,
            thresholds.AudioProtection > TimeSpan.Zero ? thresholds.AudioProtection : defaults.AudioProtection);
    }

    /// <summary>
    /// Normalizes a partially hand-edited watchdog object: non-positive budgets
    /// (including the zero deserialized for a missing member) and zero/negative
    /// slope window or minimum restart interval fall back to their defaults, so a
    /// partial file cannot turn the watchdog into a permanent restart loop or a
    /// watchdog that never fires.
    /// </summary>
    private static WatchdogConfig NormalizeWatchdog(WatchdogConfig? config)
    {
        if (config is null)
        {
            return WatchdogConfig.Default;
        }

        var defaults = WatchdogConfig.Default;
        return new WatchdogConfig(
            config.SoftBytes > 0 ? config.SoftBytes : defaults.SoftBytes,
            config.HardBytes > 0 ? config.HardBytes : defaults.HardBytes,
            config.SlopeBytes > 0 ? config.SlopeBytes : defaults.SlopeBytes,
            config.SlopeWindow > TimeSpan.Zero ? config.SlopeWindow : defaults.SlopeWindow,
            config.MinRestartInterval > TimeSpan.Zero
                ? config.MinRestartInterval
                : defaults.MinRestartInterval);
    }

    /// <summary>
    /// Nullable mirror used for deserialization so that missing members fall back
    /// to defaults while an explicit null for a whole object still degrades
    /// gracefully.
    /// </summary>
    private sealed record SettingsDto(
        LifecycleThresholds? Lifecycle,
        WatchdogConfig? Watchdog,
        HashSet<string>? Whitelist,
        bool? BlocklistEnabled,
        int? MseVideoBufferMb,
        int? MseAudioBufferMb,
        bool? FollowSystemProxy,
        bool? DoNotDisturb,
        string? Theme);
}
