namespace Skiff.Core.Memory;

/// <summary>
/// One observation of a tab's attributed memory at one instant.
/// </summary>
/// <param name="At">When the observation was taken.</param>
/// <param name="Bytes">Attributed private bytes for the tab at <paramref name="At"/>.</param>
public record TabMemoryPoint(DateTimeOffset At, long Bytes);

/// <summary>
/// Budgets and observation windows for <see cref="GrowthWatchdog"/>. All sizes
/// are bytes.
/// </summary>
/// <param name="SoftBytes">Budget at or above which a prewarm restart is warranted.</param>
/// <param name="HardBytes">Hard budget at or above which a prewarm restart is warranted.</param>
/// <param name="SlopeBytes">Maximum net growth allowed inside <paramref name="SlopeWindow"/>.</param>
/// <param name="SlopeWindow">Look-back window used to measure growth.</param>
/// <param name="MinRestartInterval">Debounce interval after the most recent restart.</param>
public record WatchdogConfig(
    long SoftBytes,
    long HardBytes,
    long SlopeBytes,
    TimeSpan SlopeWindow,
    TimeSpan MinRestartInterval)
{
    /// <summary>
    /// Defaults: 800 MiB soft, 1200 MiB hard, 150 MiB slope budget, 10 minute
    /// slope window and 10 minute minimum restart interval.
    /// </summary>
    public WatchdogConfig()
        : this(
            838_860_800,
            1_258_291_200,
            157_286_400,
            TimeSpan.FromMinutes(10),
            TimeSpan.FromMinutes(10))
    {
    }

    /// <summary>The default watchdog configuration.</summary>
    public static WatchdogConfig Default { get; } = new();
}

/// <summary>
/// Outcome of one watchdog evaluation.
/// </summary>
public enum RestartDecision
{
    /// <summary>No restart is warranted.</summary>
    None,

    /// <summary>A prewarm (warm) restart should start now.</summary>
    PrewarmRestart,

    /// <summary>
    /// The system is low on memory; the orchestrator should cold-restart the
    /// shared environment rather than prewarm a new one.
    /// </summary>
    DeferLowMemory,
}

/// <summary>
/// Pure growth watchdog for a playing tab. No timers, no history storage: the
/// caller supplies the sampled history and current system facts, and applies the
/// returned decision.
/// </summary>
public static class GrowthWatchdog
{
    /// <summary>
    /// Evaluates <paramref name="history"/> with <see cref="WatchdogConfig.Default"/>.
    /// </summary>
    public static RestartDecision Evaluate(
        IReadOnlyList<TabMemoryPoint> history,
        DateTimeOffset now,
        bool videoPlaying,
        DateTimeOffset? lastRestart,
        long systemAvailableBytes,
        long lowMemoryThresholdBytes)
    {
        return Evaluate(
            history,
            now,
            videoPlaying,
            lastRestart,
            systemAvailableBytes,
            lowMemoryThresholdBytes,
            WatchdogConfig.Default);
    }

    /// <summary>
    /// Evaluates <paramref name="history"/> using <paramref name="config"/> for
    /// every budget, slope and restart-interval decision.
    /// </summary>
    /// <remarks>
    /// Decision order: None-gates (video not playing, empty history); minimum
    /// restart interval; budget/slope warrant; only then the low-memory check.
    /// Low memory never creates a restart by itself: it only switches an already
    /// warranted restart from prewarm to the orchestrator's cold path. The slope
    /// is the last minus the first sample inside <c>[now - SlopeWindow, now]</c>,
    /// and a window with fewer than two samples never triggers it.
    /// </remarks>
    public static RestartDecision Evaluate(
        IReadOnlyList<TabMemoryPoint> history,
        DateTimeOffset now,
        bool videoPlaying,
        DateTimeOffset? lastRestart,
        long systemAvailableBytes,
        long lowMemoryThresholdBytes,
        WatchdogConfig config)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(config);

        if (!videoPlaying)
        {
            return RestartDecision.None;
        }

        if (history.Count == 0)
        {
            return RestartDecision.None;
        }

        if (lastRestart is { } last && now - last < config.MinRestartInterval)
        {
            return RestartDecision.None;
        }

        // A restart must first be warranted by this tab's own budget/slope.
        // System memory pressure only changes HOW a warranted restart runs; it
        // must never cold-restart a healthy, below-budget tab (which would kill
        // a stable playing video every MinRestartInterval under low memory).
        var latest = history[^1];
        var warranted = latest.Bytes >= config.SoftBytes
            || latest.Bytes >= config.HardBytes
            || GrowthExceedsSlopeBudget(history, now, config);
        if (!warranted)
        {
            return RestartDecision.None;
        }

        return systemAvailableBytes < lowMemoryThresholdBytes
            ? RestartDecision.DeferLowMemory
            : RestartDecision.PrewarmRestart;
    }

    private static bool GrowthExceedsSlopeBudget(
        IReadOnlyList<TabMemoryPoint> history,
        DateTimeOffset now,
        WatchdogConfig config)
    {
        var windowStart = now - config.SlopeWindow;
        var samples = 0;
        TabMemoryPoint? first = null;
        TabMemoryPoint? last = null;

        foreach (var point in history)
        {
            // Window is inclusive on both edges: [now - SlopeWindow, now].
            if (point.At < windowStart || point.At > now)
            {
                continue;
            }

            if (first is null || point.At < first.At)
            {
                first = point;
            }

            if (last is null || point.At >= last.At)
            {
                last = point;
            }

            samples++;
        }

        if (samples < 2 || first is null || last is null)
        {
            return false;
        }

        return last.Bytes - first.Bytes > config.SlopeBytes;
    }
}
