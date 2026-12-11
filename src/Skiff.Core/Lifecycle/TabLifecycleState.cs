namespace Skiff.Core.Lifecycle;

/// <summary>
/// Lifecycle state of one tab. The states are ordered by increasing unload depth:
/// <see cref="Low"/> suspends background work, <see cref="Frozen"/> parks the renderer,
/// and <see cref="Discarded"/> releases the tab's page entirely.
/// </summary>
public enum TabLifecycleState
{
    Active,
    Low,
    Frozen,
    Discarded,
}

/// <summary>
/// Time-based thresholds that drive demotion. All values are elapsed hidden time
/// except <paramref name="AudioProtection"/>, the tail after audio stops during
/// which a tab must not be demoted.
/// </summary>
public record LifecycleThresholds(
    TimeSpan LowAfter,
    TimeSpan FrozenAfter,
    TimeSpan DiscardAfter,
    TimeSpan AudioProtection)
{
    /// <summary>Defaults: 5 minutes, 30 minutes, 2 hours, 60 seconds.</summary>
    public LifecycleThresholds()
        : this(
            TimeSpan.FromMinutes(5),
            TimeSpan.FromMinutes(30),
            TimeSpan.FromHours(2),
            TimeSpan.FromSeconds(60))
    {
    }

    /// <summary>The default lifecycle thresholds.</summary>
    public static LifecycleThresholds Default { get; } = new();
}

/// <summary>
/// Observation of a tab for one policy tick. <paramref name="HiddenFor"/> is the
/// elapsed time the tab has been hidden; <paramref name="SinceAudioStopped"/> is
/// the elapsed time since the tab last produced audio.
/// </summary>
public record TabSignals(
    bool IsActive,
    bool IsHidden,
    TimeSpan HiddenFor,
    bool IsAudible,
    TimeSpan SinceAudioStopped,
    bool IsPinned,
    bool HasFormInput,
    bool IsCapturing,
    bool IsWhitelisted,
    bool SystemMemoryPressure);
