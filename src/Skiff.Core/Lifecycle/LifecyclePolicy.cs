namespace Skiff.Core.Lifecycle;

/// <summary>
/// Pure decision function for the tab lifecycle state machine. No timers, no
/// side effects: callers feed one observation per tick and apply the result.
/// </summary>
public static class LifecyclePolicy
{
    /// <summary>
    /// Returns the next lifecycle state for <paramref name="current"/> given
    /// <paramref name="s"/>, using <see cref="LifecycleThresholds.Default"/>.
    /// </summary>
    public static TabLifecycleState NextState(TabLifecycleState current, TabSignals s)
    {
        return NextState(current, s, LifecycleThresholds.Default);
    }

    /// <summary>
    /// Returns the next lifecycle state for <paramref name="current"/> given
    /// <paramref name="s"/> and <paramref name="thresholds"/>. Every time and
    /// audio-protection decision uses the supplied thresholds.
    /// </summary>
    /// <remarks>
    /// Priority: activation wins over everything; the media/content exemptions
    /// win over all demotion (the tab stays exactly where it is); otherwise the
    /// state follows elapsed hidden time using inclusive (≥) thresholds, never
    /// moving back up while hidden. System memory pressure promotes an already
    /// <see cref="TabLifecycleState.Frozen"/> tab to
    /// <see cref="TabLifecycleState.Discarded"/>.
    /// </remarks>
    public static TabLifecycleState NextState(
        TabLifecycleState current,
        TabSignals s,
        LifecycleThresholds thresholds)
    {
        ArgumentNullException.ThrowIfNull(thresholds);

        if (s.IsActive)
        {
            return TabLifecycleState.Active;
        }

        if (IsExempt(s, thresholds))
        {
            return current;
        }

        var byTime = StateForElapsed(s.HiddenFor, thresholds);

        // Time may deepen demotion but must never undo a state already earned.
        var target = (TabLifecycleState)Math.Max((int)current, (int)byTime);

        if (s.SystemMemoryPressure && current == TabLifecycleState.Frozen)
        {
            return TabLifecycleState.Discarded;
        }

        return target;
    }

    private static bool IsExempt(TabSignals s, LifecycleThresholds thresholds)
    {
        return s.IsAudible
            || s.SinceAudioStopped < thresholds.AudioProtection
            || s.IsPinned
            || s.HasFormInput
            || s.IsCapturing
            || s.IsWhitelisted;
    }

    private static TabLifecycleState StateForElapsed(TimeSpan hiddenFor, LifecycleThresholds thresholds)
    {
        if (hiddenFor >= thresholds.DiscardAfter)
        {
            return TabLifecycleState.Discarded;
        }

        if (hiddenFor >= thresholds.FrozenAfter)
        {
            return TabLifecycleState.Frozen;
        }

        return hiddenFor >= thresholds.LowAfter
            ? TabLifecycleState.Low
            : TabLifecycleState.Active;
    }
}
