using Skiff.Core.Lifecycle;

namespace Skiff.Core.Tests;

public class TabSignalTrackerTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // Accelerated thresholds used for real-machine validation: 10s/20s/30s.
    private static readonly LifecycleThresholds Fast = new(
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(20),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60));

    [Fact]
    public void Never_Audible_Tab_Is_Not_Audio_Protected_And_Demotes_On_Schedule()
    {
        var tracker = new TabSignalTracker();

        var first = Observe(tracker, Start);
        Assert.Equal(TimeSpan.Zero, first.Signals.HiddenFor);
        Assert.True(first.Signals.SinceAudioStopped >= TimeSpan.FromSeconds(60));
        Assert.Equal(TabLifecycleState.Active, first.NextState);

        var atTenSeconds = Observe(tracker, Start + TimeSpan.FromSeconds(10));
        Assert.Equal(TimeSpan.FromSeconds(10), atTenSeconds.Signals.HiddenFor);
        Assert.True(atTenSeconds.Signals.SinceAudioStopped >= TimeSpan.FromSeconds(60));
        Assert.Equal(TabLifecycleState.Low, atTenSeconds.NextState);
    }

    [Fact]
    public void Never_Audible_Tab_Reports_Real_Elapsed_Once_It_Exceeds_Audio_Protection()
    {
        var tracker = new TabSignalTracker();
        Observe(tracker, Start);

        var later = Observe(tracker, Start + TimeSpan.FromSeconds(90));

        Assert.Equal(TimeSpan.FromSeconds(90), later.Signals.SinceAudioStopped);
    }

    [Fact]
    public void Audible_Tab_Stays_Exempt_For_The_Protection_Tail_Then_Demotes_By_Time()
    {
        var tracker = new TabSignalTracker();
        Observe(tracker, Start, isAudible: true);

        var tail = Observe(tracker, Start + TimeSpan.FromSeconds(30));
        Assert.False(tail.Signals.IsAudible);
        Assert.Equal(TimeSpan.FromSeconds(30), tail.Signals.SinceAudioStopped);
        Assert.Equal(TabLifecycleState.Active, tail.NextState);

        var expired = Observe(tracker, Start + TimeSpan.FromSeconds(61));
        Assert.Equal(TimeSpan.FromSeconds(61), expired.Signals.SinceAudioStopped);
        Assert.Equal(TabLifecycleState.Discarded, expired.NextState);
    }

    [Fact]
    public void Audio_Stopped_Age_Counts_From_The_Last_Audible_Observation()
    {
        var tracker = new TabSignalTracker();
        Observe(tracker, Start);
        Observe(tracker, Start + TimeSpan.FromSeconds(50), isAudible: true);

        var later = Observe(tracker, Start + TimeSpan.FromSeconds(60));

        Assert.Equal(TimeSpan.FromSeconds(10), later.Signals.SinceAudioStopped);
    }

    [Fact]
    public void Activation_Resets_Hidden_For_And_Stored_State_So_The_Clamp_Does_Not_Stick()
    {
        var tracker = new TabSignalTracker();
        var thresholds = LifecycleThresholds.Default;

        Observe(tracker, Start, thresholds: thresholds);
        var hidden = Observe(tracker, Start + TimeSpan.FromMinutes(40), thresholds: thresholds);
        Assert.Equal(TabLifecycleState.Frozen, hidden.NextState);
        tracker.SetState("t1", TabLifecycleState.Frozen);

        var activated = Observe(
            tracker,
            Start + TimeSpan.FromMinutes(40) + TimeSpan.FromSeconds(1),
            isActive: true,
            thresholds: thresholds);
        Assert.Equal(TabLifecycleState.Active, activated.NextState);
        Assert.Equal(TabLifecycleState.Active, activated.CurrentState);
        Assert.False(activated.Signals.IsHidden);
        Assert.Equal(TimeSpan.Zero, activated.Signals.HiddenFor);

        var hiddenAgain = Observe(
            tracker,
            Start + TimeSpan.FromMinutes(40) + TimeSpan.FromSeconds(2),
            thresholds: thresholds);
        Assert.Equal(TimeSpan.Zero, hiddenAgain.Signals.HiddenFor);
        Assert.Equal(TabLifecycleState.Active, hiddenAgain.NextState);

        var later = Observe(
            tracker,
            Start + TimeSpan.FromMinutes(40) + TimeSpan.FromSeconds(3),
            thresholds: thresholds);
        Assert.Equal(TimeSpan.FromSeconds(1), later.Signals.HiddenFor);
        Assert.Equal(TabLifecycleState.Active, later.NextState);
    }

    [Fact]
    public void Hidden_For_Does_Not_Accumulate_While_Visible()
    {
        var tracker = new TabSignalTracker();

        Observe(tracker, Start);
        var hidden = Observe(tracker, Start + TimeSpan.FromSeconds(30));
        Assert.Equal(TimeSpan.FromSeconds(30), hidden.Signals.HiddenFor);

        var visible = Observe(tracker, Start + TimeSpan.FromSeconds(40), isActive: true);
        Assert.Equal(TimeSpan.Zero, visible.Signals.HiddenFor);

        var hiddenAgain = Observe(tracker, Start + TimeSpan.FromSeconds(50));
        Assert.Equal(TimeSpan.Zero, hiddenAgain.Signals.HiddenFor);

        var later = Observe(tracker, Start + TimeSpan.FromSeconds(60));
        Assert.Equal(TimeSpan.FromSeconds(10), later.Signals.HiddenFor);
    }

    [Fact]
    public void Discarded_State_Is_Kept_While_Hidden_Until_Activation_Resets_It()
    {
        var tracker = new TabSignalTracker();
        Observe(tracker, Start);
        var discarded = Observe(tracker, Start + TimeSpan.FromSeconds(30));
        Assert.Equal(TabLifecycleState.Discarded, discarded.NextState);
        tracker.SetState("t1", TabLifecycleState.Discarded);

        var stillDiscarded = Observe(tracker, Start + TimeSpan.FromSeconds(31));
        Assert.Equal(TabLifecycleState.Discarded, stillDiscarded.NextState);

        var activated = Observe(tracker, Start + TimeSpan.FromSeconds(32), isActive: true);
        Assert.Equal(TabLifecycleState.Active, activated.NextState);
    }

    [Fact]
    public void Repeated_Hidden_Observations_Report_The_Same_Next_State()
    {
        // The engine skips actions when NextState == CurrentState; the policy
        // must therefore keep returning the held state while nothing changed.
        var tracker = new TabSignalTracker();
        Observe(tracker, Start);

        var low = Observe(tracker, Start + TimeSpan.FromSeconds(10));
        Assert.Equal(TabLifecycleState.Low, low.NextState);
        tracker.SetState("t1", low.NextState);

        var stillLow = Observe(tracker, Start + TimeSpan.FromSeconds(11));
        Assert.Equal(TabLifecycleState.Low, stillLow.CurrentState);
        Assert.Equal(TabLifecycleState.Low, stillLow.NextState);

        var frozen = Observe(tracker, Start + TimeSpan.FromSeconds(20));
        Assert.Equal(TabLifecycleState.Low, frozen.CurrentState);
        Assert.Equal(TabLifecycleState.Frozen, frozen.NextState);
        tracker.SetState("t1", frozen.NextState);

        var stillFrozen = Observe(tracker, Start + TimeSpan.FromSeconds(21));
        Assert.Equal(TabLifecycleState.Frozen, stillFrozen.CurrentState);
        Assert.Equal(TabLifecycleState.Frozen, stillFrozen.NextState);
    }

    [Fact]
    public void Remove_Forgets_A_Tab_So_A_Later_Observation_Starts_Fresh()
    {
        var tracker = new TabSignalTracker();
        Observe(tracker, Start);
        Observe(tracker, Start + TimeSpan.FromSeconds(10));
        tracker.SetState("t1", TabLifecycleState.Low);

        tracker.Remove("t1");
        Assert.Empty(tracker.TabIds);

        var fresh = Observe(tracker, Start + TimeSpan.FromSeconds(20));
        Assert.Equal(TabLifecycleState.Active, fresh.CurrentState);
        Assert.Equal(TimeSpan.Zero, fresh.Signals.HiddenFor);
        Assert.True(fresh.Signals.SinceAudioStopped >= TimeSpan.FromSeconds(60));
    }

    [Fact]
    public void TryGetState_Reports_Stored_State()
    {
        var tracker = new TabSignalTracker();
        Observe(tracker, Start);
        Observe(tracker, Start + TimeSpan.FromSeconds(10));
        tracker.SetState("t1", TabLifecycleState.Low);

        Assert.True(tracker.TryGetState("t1", out var state));
        Assert.Equal(TabLifecycleState.Low, state);
    }

    [Fact]
    public void TryGetState_False_And_Active_For_Unknown_Or_Blank()
    {
        var tracker = new TabSignalTracker();

        Assert.False(tracker.TryGetState("missing", out var unknown));
        Assert.Equal(TabLifecycleState.Active, unknown);
        Assert.False(tracker.TryGetState(" ", out _));
    }

    private static TabSignalTracker.Observation Observe(
        TabSignalTracker tracker,
        DateTimeOffset now,
        bool isActive = false,
        bool isAudible = false,
        bool isPinned = false,
        bool hasFormInput = false,
        bool isCapturing = false,
        bool isWhitelisted = false,
        bool systemMemoryPressure = false,
        LifecycleThresholds? thresholds = null)
    {
        return tracker.Observe(
            "t1",
            now,
            isActive,
            isAudible,
            isPinned,
            hasFormInput,
            isCapturing,
            isWhitelisted,
            systemMemoryPressure,
            thresholds ?? Fast);
    }
}
