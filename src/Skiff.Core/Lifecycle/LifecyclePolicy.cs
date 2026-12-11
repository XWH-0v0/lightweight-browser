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
    /// <remarks>
    /// Priority: activation wins over everything; the media/content exemptions
    /// win over all demotion (the tab stays exactly where it is); otherwise the
    /// state follows elapsed hidden time using inclusive (≥) thresholds, never
    /// moving back up while hidden. System memory pressure promotes an already
    /// <see cref="TabLifecycleState.Frozen"/> tab to
    /// <see cref="TabLifecycleState.Discarded"/>.
    /// </remarks>
    public static TabLifecycleState NextState(TabLifecycleState current, TabSignals s)
    {
        if (s.IsActive)
        {
            return TabLifecycleState.Active;
        }

        if (IsExempt(s))
        {
            return current;
        }

        var byTime = StateForElapsed(s.HiddenFor);

        // Time may deepen demotion but must never undo a state already earned.
        var target = (TabLifecycleState)Math.Max((int)current, (int)byTime);

        if (s.SystemMemoryPressure && current == TabLifecycleState.Frozen)
        {
            return TabLifecycleState.Discarded;
        }

        return target;
    }

    private static bool IsExempt(TabSignals s)
    {
        return s.IsAudible
            || s.SinceAudioStopped < LifecycleThresholds.Default.AudioProtection
            || s.IsPinned
            || s.HasFormInput
            || s.IsCapturing
            || s.IsWhitelisted;
    }

    private static TabLifecycleState StateForElapsed(TimeSpan hiddenFor)
    {
        if (hiddenFor >= LifecycleThresholds.Default.DiscardAfter)
        {
            return TabLifecycleState.Discarded;
        }

        if (hiddenFor >= LifecycleThresholds.Default.FrozenAfter)
        {
            return TabLifecycleState.Frozen;
        }

        return hiddenFor >= LifecycleThresholds.Default.LowAfter
            ? TabLifecycleState.Low
            : TabLifecycleState.Active;
    }
}
