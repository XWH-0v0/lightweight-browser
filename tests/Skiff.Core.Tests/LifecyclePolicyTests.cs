using Skiff.Core.Lifecycle;

namespace Skiff.Core.Tests;

public class LifecyclePolicyTests
{
    private static readonly TimeSpan IdleAudio = TimeSpan.FromMinutes(10);

    [Fact]
    public void NextState_Active_Overrides_Every_State_And_Exemption()
    {
        foreach (var state in AllStates)
        {
            var s = Signals(
                isActive: true,
                hiddenFor: TimeSpan.FromHours(2),
                isAudible: true,
                isPinned: true,
                hasFormInput: true,
                isCapturing: true,
                isWhitelisted: true,
                systemMemoryPressure: true);

            Assert.Equal(TabLifecycleState.Active, LifecyclePolicy.NextState(state, s));
        }
    }

    [Fact]
    public void NextState_Hidden_For_LowAfter_Becomes_Low()
    {
        var s = Signals(hiddenFor: TimeSpan.FromMinutes(5));

        Assert.Equal(TabLifecycleState.Low, LifecyclePolicy.NextState(TabLifecycleState.Active, s));
    }

    [Fact]
    public void NextState_Hidden_For_Below_LowAfter_Stays_Active()
    {
        var s = Signals(hiddenFor: TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59));

        Assert.Equal(TabLifecycleState.Active, LifecyclePolicy.NextState(TabLifecycleState.Active, s));
    }

    [Fact]
    public void NextState_Hidden_For_FrozenAfter_Becomes_Frozen()
    {
        var s = Signals(hiddenFor: TimeSpan.FromMinutes(30));

        Assert.Equal(TabLifecycleState.Frozen, LifecyclePolicy.NextState(TabLifecycleState.Active, s));
    }

    [Fact]
    public void NextState_Hidden_For_DiscardAfter_Becomes_Discarded()
    {
        var s = Signals(hiddenFor: TimeSpan.FromHours(2));

        Assert.Equal(TabLifecycleState.Discarded, LifecyclePolicy.NextState(TabLifecycleState.Active, s));
    }

    [Fact]
    public void NextState_Audible_Never_Demotes()
    {
        foreach (var state in AllStates)
        {
            var s = Signals(hiddenFor: TimeSpan.FromHours(2), isAudible: true);

            Assert.Equal(state, LifecyclePolicy.NextState(state, s));
        }
    }

    [Fact]
    public void NextState_Audio_Protection_Tail_59s_Does_Not_Demote()
    {
        var s = Signals(hiddenFor: TimeSpan.FromHours(2), sinceAudioStopped: TimeSpan.FromSeconds(59));

        Assert.Equal(TabLifecycleState.Active, LifecyclePolicy.NextState(TabLifecycleState.Active, s));
    }

    [Fact]
    public void NextState_Audio_Protection_Tail_61s_Demotes_By_Time()
    {
        var s = Signals(hiddenFor: TimeSpan.FromMinutes(5), sinceAudioStopped: TimeSpan.FromSeconds(61));

        Assert.Equal(TabLifecycleState.Low, LifecyclePolicy.NextState(TabLifecycleState.Active, s));
    }

    [Fact]
    public void NextState_Each_Exemption_Never_Demotes()
    {
        foreach (var state in AllStates)
        {
            var exemptions = new[]
            {
                Signals(hiddenFor: TimeSpan.FromHours(2), isPinned: true),
                Signals(hiddenFor: TimeSpan.FromHours(2), hasFormInput: true),
                Signals(hiddenFor: TimeSpan.FromHours(2), isCapturing: true),
                Signals(hiddenFor: TimeSpan.FromHours(2), isWhitelisted: true),
            };

            foreach (var s in exemptions)
            {
                Assert.Equal(state, LifecyclePolicy.NextState(state, s));
            }
        }
    }

    [Fact]
    public void NextState_Frozen_With_System_Memory_Pressure_Becomes_Discarded()
    {
        var s = Signals(hiddenFor: TimeSpan.FromMinutes(5), systemMemoryPressure: true);

        Assert.Equal(TabLifecycleState.Discarded, LifecyclePolicy.NextState(TabLifecycleState.Frozen, s));
    }

    [Fact]
    public void NextState_Exempt_Frozen_With_System_Memory_Pressure_Stays_Frozen()
    {
        var s = Signals(
            hiddenFor: TimeSpan.FromMinutes(5),
            isPinned: true,
            systemMemoryPressure: true);

        Assert.Equal(TabLifecycleState.Frozen, LifecyclePolicy.NextState(TabLifecycleState.Frozen, s));
    }

    [Fact]
    public void NextState_Memory_Pressure_Does_Not_Shortcut_Non_Frozen_States()
    {
        // Design pressure edge is Frozen -> Discarded only; Low does not jump to Discarded.
        var s = Signals(hiddenFor: TimeSpan.FromMinutes(5), systemMemoryPressure: true);

        Assert.Equal(TabLifecycleState.Low, LifecyclePolicy.NextState(TabLifecycleState.Low, s));
    }

    [Fact]
    public void NextState_Time_Already_Earned_Is_Never_Given_Back_While_Hidden()
    {
        // Current state never demotes below what elapsed hidden time already earned,
        // and never upgrades back while hidden.
        Assert.Equal(
            TabLifecycleState.Frozen,
            LifecyclePolicy.NextState(TabLifecycleState.Frozen, Signals(hiddenFor: TimeSpan.FromMinutes(1))));

        Assert.Equal(
            TabLifecycleState.Discarded,
            LifecyclePolicy.NextState(TabLifecycleState.Discarded, Signals(hiddenFor: TimeSpan.Zero)));
    }

    [Fact]
    public void Thresholds_Defaults_Are_Five_Minutes_Thirty_Minutes_Two_Hours_Sixty_Seconds()
    {
        var t = new LifecycleThresholds();

        Assert.Equal(TimeSpan.FromMinutes(5), t.LowAfter);
        Assert.Equal(TimeSpan.FromMinutes(30), t.FrozenAfter);
        Assert.Equal(TimeSpan.FromHours(2), t.DiscardAfter);
        Assert.Equal(TimeSpan.FromSeconds(60), t.AudioProtection);
    }

    [Fact]
    public void NextState_Custom_Thresholds_Drive_Time_Based_States()
    {
        var thresholds = new LifecycleThresholds(
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(20),
            TimeSpan.FromSeconds(30),
            TimeSpan.FromSeconds(60));

        Assert.Equal(
            TabLifecycleState.Low,
            LifecyclePolicy.NextState(
                TabLifecycleState.Active,
                Signals(hiddenFor: TimeSpan.FromSeconds(10)),
                thresholds));

        Assert.Equal(
            TabLifecycleState.Frozen,
            LifecyclePolicy.NextState(
                TabLifecycleState.Active,
                Signals(hiddenFor: TimeSpan.FromSeconds(20)),
                thresholds));

        Assert.Equal(
            TabLifecycleState.Discarded,
            LifecyclePolicy.NextState(
                TabLifecycleState.Active,
                Signals(hiddenFor: TimeSpan.FromSeconds(30)),
                thresholds));
    }

    [Fact]
    public void NextState_Custom_Audio_Protection_Is_Used()
    {
        var thresholds = new LifecycleThresholds(
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(20),
            TimeSpan.FromSeconds(30),
            TimeSpan.FromSeconds(5));

        var protectedTail = Signals(
            hiddenFor: TimeSpan.FromSeconds(30),
            sinceAudioStopped: TimeSpan.FromSeconds(4));

        Assert.Equal(
            TabLifecycleState.Active,
            LifecyclePolicy.NextState(TabLifecycleState.Active, protectedTail, thresholds));

        var expiredTail = Signals(
            hiddenFor: TimeSpan.FromSeconds(10),
            sinceAudioStopped: TimeSpan.FromSeconds(6));

        Assert.Equal(
            TabLifecycleState.Low,
            LifecyclePolicy.NextState(TabLifecycleState.Active, expiredTail, thresholds));
    }

    private static readonly TabLifecycleState[] AllStates =
    [
        TabLifecycleState.Active,
        TabLifecycleState.Low,
        TabLifecycleState.Frozen,
        TabLifecycleState.Discarded,
    ];

    private static TabSignals Signals(
        bool isActive = false,
        bool isHidden = true,
        TimeSpan hiddenFor = default,
        bool isAudible = false,
        TimeSpan sinceAudioStopped = default,
        bool isPinned = false,
        bool hasFormInput = false,
        bool isCapturing = false,
        bool isWhitelisted = false,
        bool systemMemoryPressure = false)
    {
        return new TabSignals(
            isActive,
            isHidden,
            hiddenFor,
            isAudible,
            sinceAudioStopped == default ? IdleAudio : sinceAudioStopped,
            isPinned,
            hasFormInput,
            isCapturing,
            isWhitelisted,
            systemMemoryPressure);
    }
}
