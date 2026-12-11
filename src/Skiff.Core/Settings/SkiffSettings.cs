using System.Text.Json;
using Skiff.Core.Lifecycle;
using Skiff.Core.Memory;

namespace Skiff.Core.Settings;

/// <summary>
/// User-editable Skiff configuration: lifecycle and watchdog thresholds, the
/// per-site unload whitelist, the tracker blocklist switch, the video/audio
/// MSE buffer overrides and the governance "do not disturb" switch.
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
    bool DoNotDisturb = false)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    /// <summary>
    /// Defaults: consumer lifecycle/watchdog thresholds, an empty whitelist,
    /// blocklist enabled, automatic MSE buffer sizing (null overrides), no
    /// explicit system proxy following and governance active.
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
        DoNotDisturb: false);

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
    /// creating the parent directory when needed.
    /// </summary>
    public void Save(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(fullPath, JsonSerializer.Serialize(this, JsonOptions));
    }

    private static SkiffSettings FromDto(SettingsDto dto)
    {
        return new SkiffSettings(
            dto.Lifecycle ?? LifecycleThresholds.Default,
            dto.Watchdog ?? WatchdogConfig.Default,
            dto.Whitelist is null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(dto.Whitelist, StringComparer.OrdinalIgnoreCase),
            dto.BlocklistEnabled ?? Default.BlocklistEnabled,
            dto.MseVideoBufferMb,
            dto.MseAudioBufferMb,
            dto.FollowSystemProxy ?? Default.FollowSystemProxy,
            dto.DoNotDisturb ?? Default.DoNotDisturb);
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
        bool? DoNotDisturb);
}
