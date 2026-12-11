using Skiff.Core.Memory;

namespace Skiff.Core.Tests;

public class GrowthWatchdogTests
{
    private const long MiB = 1024 * 1024;
    private const long GiB = 1024 * MiB;

    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
    private static readonly long PlentyAvailable = 8 * GiB;
    private static readonly long LowMemoryThreshold = 2 * GiB;

    [Fact]
    public void Evaluate_Stable_600MiB_While_Playing_Returns_None()
    {
        Assert.Equal(RestartDecision.None, Evaluate(Stable(600 * MiB)));
    }

    [Fact]
    public void Evaluate_Stable_600MiB_Under_Low_System_Memory_Returns_None()
    {
        // I1: low system memory must not create a restart by itself. A healthy,
        // below-budget tab (stable 600 MiB) must keep playing; the deferral only
        // downgrades an already warranted restart to the cold path.
        Assert.Equal(
            RestartDecision.None,
            Evaluate(Stable(600 * MiB), systemAvailableBytes: 1 * GiB));
    }

    [Fact]
    public void Evaluate_900MiB_At_Or_Above_Soft_Budget_Returns_PrewarmRestart()
    {
        Assert.Equal(RestartDecision.PrewarmRestart, Evaluate(Stable(900 * MiB)));
    }

    [Fact]
    public void Evaluate_1300MiB_At_Or_Above_Hard_Budget_Returns_PrewarmRestart()
    {
        Assert.Equal(RestartDecision.PrewarmRestart, Evaluate(Stable(1300 * MiB)));
    }

    [Fact]
    public void Evaluate_Exactly_Soft_Budget_Returns_PrewarmRestart()
    {
        // 838_860_800 bytes is exactly the default 800 MiB soft budget; the ≥ edge fires.
        Assert.Equal(RestartDecision.PrewarmRestart, Evaluate(Stable(838_860_800)));
    }

    [Fact]
    public void Evaluate_Exactly_Hard_Budget_Returns_PrewarmRestart()
    {
        // 1_258_291_200 bytes is exactly the default 1200 MiB hard budget.
        Assert.Equal(RestartDecision.PrewarmRestart, Evaluate(Stable(1_258_291_200)));
    }

    [Fact]
    public void Evaluate_500_To_660MiB_Inside_Window_Returns_PrewarmRestart()
    {
        var history = Points(
            (TimeSpan.FromMinutes(-9), 500 * MiB),
            (TimeSpan.Zero, 660 * MiB));

        Assert.Equal(RestartDecision.PrewarmRestart, Evaluate(history));
    }

    [Fact]
    public void Evaluate_Slope_Window_Includes_Both_Edges()
    {
        // First sample sits exactly on now - SlopeWindow (10 min): [now - window, now].
        var history = Points(
            (TimeSpan.FromMinutes(-10), 500 * MiB),
            (TimeSpan.Zero, 660 * MiB));

        Assert.Equal(RestartDecision.PrewarmRestart, Evaluate(history));
    }

    [Fact]
    public void Evaluate_Slope_Needs_Two_Samples_Inside_Window_Returns_None()
    {
        // Only the latest sample is inside the 10 min window; the rise happened before it.
        var history = Points(
            (TimeSpan.FromMinutes(-20), 500 * MiB),
            (TimeSpan.Zero, 600 * MiB));

        Assert.Equal(RestartDecision.None, Evaluate(history));
    }

    [Fact]
    public void Evaluate_LastRestart_Within_Min_Interval_Returns_None()
    {
        Assert.Equal(
            RestartDecision.None,
            Evaluate(Stable(900 * MiB), lastRestart: Now - TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void Evaluate_LastRestart_Exactly_At_Min_Interval_Does_Not_Debounce()
    {
        // The debounce is "within" the interval: exactly MinRestartInterval ago is admitted.
        Assert.Equal(
            RestartDecision.PrewarmRestart,
            Evaluate(Stable(900 * MiB), lastRestart: Now - TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public void Evaluate_Low_System_Memory_Defers_Instead_Of_Prewarming()
    {
        // Budget overrun is deferred to the orchestrator's cold restart.
        Assert.Equal(
            RestartDecision.DeferLowMemory,
            Evaluate(Stable(900 * MiB), systemAvailableBytes: 1 * GiB));

        // Slope growth is deferred too: low memory takes precedence over PrewarmRestart.
        var rising = Points(
            (TimeSpan.FromMinutes(-9), 500 * MiB),
            (TimeSpan.Zero, 660 * MiB));
        Assert.Equal(
            RestartDecision.DeferLowMemory,
            Evaluate(rising, systemAvailableBytes: 1 * GiB));
    }

    [Fact]
    public void Evaluate_Recent_Restart_Debounces_Even_Under_Low_Memory()
    {
        Assert.Equal(
            RestartDecision.None,
            Evaluate(
                Stable(1300 * MiB),
                lastRestart: Now - TimeSpan.FromMinutes(5),
                systemAvailableBytes: 1 * GiB));
    }

    [Fact]
    public void Evaluate_Video_Not_Playing_Returns_None()
    {
        // Review Focus 1: the watchdog only fires while video is playing, even if
        // memory is above both budgets and the system is under low-memory pressure.
        Assert.Equal(
            RestartDecision.None,
            Evaluate(Stable(1300 * MiB), videoPlaying: false));

        Assert.Equal(
            RestartDecision.None,
            Evaluate(Stable(1300 * MiB), videoPlaying: false, systemAvailableBytes: 1 * GiB));
    }

    [Fact]
    public void Evaluate_Empty_History_Returns_None()
    {
        Assert.Equal(RestartDecision.None, Evaluate(Array.Empty<TabMemoryPoint>()));
    }

    [Fact]
    public void WatchdogConfig_Defaults_Match_Specification()
    {
        var config = WatchdogConfig.Default;

        Assert.Equal(838_860_800, config.SoftBytes);
        Assert.Equal(1_258_291_200, config.HardBytes);
        Assert.Equal(157_286_400, config.SlopeBytes);
        Assert.Equal(TimeSpan.FromMinutes(10), config.SlopeWindow);
        Assert.Equal(TimeSpan.FromMinutes(10), config.MinRestartInterval);
        Assert.Equal(WatchdogConfig.Default, new WatchdogConfig());
    }

    [Fact]
    public void Evaluate_Custom_Config_Drives_Budgets_Slope_And_Min_Interval()
    {
        var config = new WatchdogConfig(
            200 * MiB,
            400 * MiB,
            50 * MiB,
            TimeSpan.FromMinutes(1),
            TimeSpan.FromMinutes(1));

        // The default 800 MiB soft budget does not fire; the custom 200 MiB budget does.
        var atBudget300 = Stable(300 * MiB);
        Assert.Equal(RestartDecision.None, Evaluate(atBudget300));
        Assert.Equal(RestartDecision.PrewarmRestart, Evaluate(atBudget300, config: config));

        // Custom slope window (1 min) and slope budget (50 MiB) catch a steep rise.
        var steep = Points(
            (TimeSpan.FromSeconds(-30), 100 * MiB),
            (TimeSpan.Zero, 160 * MiB));
        Assert.Equal(RestartDecision.PrewarmRestart, Evaluate(steep, config: config));

        // Custom min interval (1 min) admits a restart that the default (10 min) debounces.
        var restartFiveMinutesAgo = Now - TimeSpan.FromMinutes(5);
        Assert.Equal(
            RestartDecision.None,
            Evaluate(atBudget300, lastRestart: restartFiveMinutesAgo));
        Assert.Equal(
            RestartDecision.PrewarmRestart,
            Evaluate(atBudget300, lastRestart: restartFiveMinutesAgo, config: config));
    }

    private static RestartDecision Evaluate(
        IReadOnlyList<TabMemoryPoint> history,
        bool videoPlaying = true,
        DateTimeOffset? lastRestart = null,
        long? systemAvailableBytes = null,
        WatchdogConfig? config = null)
    {
        var available = systemAvailableBytes ?? PlentyAvailable;

        return config is null
            ? GrowthWatchdog.Evaluate(
                history,
                Now,
                videoPlaying,
                lastRestart,
                available,
                LowMemoryThreshold)
            : GrowthWatchdog.Evaluate(
                history,
                Now,
                videoPlaying,
                lastRestart,
                available,
                LowMemoryThreshold,
                config);
    }

    private static TabMemoryPoint[] Stable(long bytes, int count = 6)
    {
        var points = new TabMemoryPoint[count];
        for (var i = 0; i < count; i++)
        {
            points[i] = new TabMemoryPoint(
                Now - TimeSpan.FromSeconds(10 * (count - 1 - i)),
                bytes);
        }

        return points;
    }

    private static TabMemoryPoint[] Points(params (TimeSpan Offset, long Bytes)[] samples)
    {
        var points = new TabMemoryPoint[samples.Length];
        for (var i = 0; i < samples.Length; i++)
        {
            points[i] = new TabMemoryPoint(Now + samples[i].Offset, samples[i].Bytes);
        }

        return points;
    }
}
