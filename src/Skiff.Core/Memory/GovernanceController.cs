using System.Diagnostics;
using Skiff.Core.Settings;

namespace Skiff.Core.Memory;

/// <summary>
/// Snapshot of the governance-relevant facts about the active tab.
/// </summary>
/// <param name="TabId">Active tab id.</param>
/// <param name="VideoPlaying">True when the tab's main video is playing.</param>
/// <param name="ControllerReady">True when the tab still has a live WebView2 controller.</param>
public sealed record GovernanceTab(string TabId, bool VideoPlaying, bool ControllerReady);

/// <summary>One watchdog decision that should start a restart on the next step.</summary>
/// <param name="TabId">Tab the restart applies to.</param>
/// <param name="Decision">Watchdog decision that triggered it.</param>
/// <param name="Reason">Reason token recorded on the diagnostics row.</param>
/// <param name="PrivateBytes">Tab-attributed private bytes at evaluation time.</param>
/// <param name="Pid">First renderer pid attributed to the tab, or 0 when unattributable.</param>
public readonly record struct WatchdogTrigger(
    string TabId, RestartDecision Decision, string Reason, long PrivateBytes, int Pid);

/// <summary>
/// Everything the <see cref="GovernanceController"/> needs from the shell. The
/// shell owns tabs, settings and process accounting; the controller owns the
/// per-tab watchdog history and the restart-debounce timestamps.
/// </summary>
public interface IGovernanceHost
{
    /// <summary>The active tab, or <c>null</c> when no tab is active.</summary>
    GovernanceTab? ActiveTab { get; }

    /// <summary>Ids of every tab that is currently open.</summary>
    IReadOnlyList<string> LiveTabIds { get; }

    /// <summary>Current user settings (watchdog budgets and the do-not-disturb switch).</summary>
    SkiffSettings Settings { get; }

    /// <summary>True while a hot restart is in flight.</summary>
    bool IsRestarting { get; }

    /// <summary>True once the window starts closing.</summary>
    bool IsClosing { get; }

    /// <summary>
    /// System available physical memory and the low-memory threshold in bytes. A
    /// failed counter must report "plenty available" so it can only ever fail to
    /// defer, never spuriously cold-restart.
    /// </summary>
    (long AvailableBytes, long LowThresholdBytes) ReadSystemMemory();

    /// <summary>Tab → owning process ids as of the latest sample.</summary>
    IReadOnlyDictionary<string, IReadOnlyList<int>> FrameMap { get; }
}

/// <summary>
/// One 10s-tick governance step for the active tab only: attribute the active
/// tab's memory, feed its history (oldest first) to <see cref="GrowthWatchdog"/>
/// with the host's system-memory facts, and produce a restart request when one is
/// warranted.
/// </summary>
/// <remarks>
/// This is the logic extracted from <c>MainWindow</c> so it can be covered by
/// Core tests. Guard order, the per-tab history pruning, the restart reason
/// tokens and the fail-open system-memory semantics are unchanged.
/// Callers guarantee thread affinity: <see cref="IGovernanceHost"/> members must
/// be read on the UI thread (the shell implements them that way).
/// </remarks>
public sealed class GovernanceController
{
    /// <summary>
    /// One tab's history is kept for the slope window plus one tick; older points
    /// can never affect the decision.
    /// </summary>
    private static readonly TimeSpan HistoryMargin = TimeSpan.FromSeconds(10);

    /// <summary>Safety cap on history points per tab (10s ticks, ~10min window).</summary>
    private const int HistoryLimit = 200;

    private readonly IGovernanceHost _host;
    private readonly TabMemoryAggregator _aggregator = new();
    private readonly Dictionary<string, List<TabMemoryPoint>> _history = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastRestartAt = new(StringComparer.Ordinal);

    public GovernanceController(IGovernanceHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
    }

    /// <summary>
    /// One governance step for the active tab. Returns <c>null</c> for every
    /// guard: already restarting/closing, do-not-disturb, no active tab, no
    /// playing main video (or no controller), a non-positive memory attribution,
    /// or a watchdog decision of <see cref="RestartDecision.None"/>.
    /// </summary>
    /// <param name="samples">Latest process-memory snapshot.</param>
    /// <param name="now">Evaluation instant (UTC).</param>
    public WatchdogTrigger? Evaluate(IReadOnlyList<ProcessSample> samples, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(samples);

        if (_host.IsRestarting || _host.IsClosing)
        {
            return null;
        }

        var settings = _host.Settings;
        if (settings.DoNotDisturb)
        {
            Debug.WriteLine("[watchdog] skipped: do-not-disturb is on");
            return null;
        }

        if (_host.ActiveTab is not { } active)
        {
            return null;
        }

        if (!active.VideoPlaying || !active.ControllerReady)
        {
            // Only the ACTIVE tab whose probe reports a playing MAIN video is in
            // scope; a hidden audible tab must never be restarted behind the user.
            return null;
        }

        var activeTabId = active.TabId;
        var privateBytes = TabBytes(activeTabId, samples);
        if (privateBytes <= 0)
        {
            return null;
        }

        var config = settings.Watchdog;
        var history = GetHistory(activeTabId);
        history.Add(new TabMemoryPoint(now, privateBytes));
        PruneHistory(now, config);

        var (availableBytes, lowMemoryThresholdBytes) = _host.ReadSystemMemory();
        var lastRestart = _lastRestartAt.TryGetValue(activeTabId, out var at)
            ? at
            : (DateTimeOffset?)null;
        var decision = GrowthWatchdog.Evaluate(
            history,
            now,
            videoPlaying: true,
            lastRestart,
            availableBytes,
            lowMemoryThresholdBytes,
            config);

        if (decision == RestartDecision.None)
        {
            return null;
        }

        var reason = DescribeRestartReason(decision, history[^1], config);
        var pid = TabPid(activeTabId);
        Debug.WriteLine(
            $"[watchdog {DateTime.Now:HH:mm:ss}] tab {activeTabId}: {decision} ({reason}) "
            + $"bytes={privateBytes} available={availableBytes} threshold={lowMemoryThresholdBytes}");
        return new WatchdogTrigger(activeTabId, decision, reason, privateBytes, pid);
    }

    /// <summary>
    /// Records that a restart for <paramref name="tabId"/> happened at
    /// <paramref name="at"/>. Debounce itself is judged by
    /// <see cref="GrowthWatchdog"/> through <see cref="WatchdogConfig.MinRestartInterval"/>.
    /// </summary>
    public void RecordRestart(string tabId, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(tabId);
        _lastRestartAt[tabId] = at;
    }

    /// <summary>
    /// Sum of the private bytes of the processes mapped to <paramref name="tabId"/>.
    /// An unmapped tab, or an empty sample list, yields zero.
    /// </summary>
    public long TabBytes(string tabId, IReadOnlyList<ProcessSample> samples)
    {
        ArgumentNullException.ThrowIfNull(tabId);
        ArgumentNullException.ThrowIfNull(samples);

        _aggregator.SetFrameMap(_host.FrameMap);

        // Unlike the M0 prototype there is no fallback: an unknown/not-yet
        // attributable tab reports zero instead of the whole environment total.
        return samples.Count == 0 ? 0 : _aggregator.TabBytes(tabId, samples);
    }

    /// <summary>
    /// Memory HUD attribution for one real tab: its mapped process bytes, plus a
    /// flag telling whether any owning pid is shared by several tabs. There is no
    /// <c>main</c> fallback: unattributable bytes stay on the "environment" row.
    /// </summary>
    public (long Bytes, bool Shared) TabAttribution(string tabId, IReadOnlyList<ProcessSample> samples)
    {
        ArgumentNullException.ThrowIfNull(tabId);
        ArgumentNullException.ThrowIfNull(samples);

        _aggregator.SetFrameMap(_host.FrameMap);
        if (samples.Count == 0)
        {
            return (0, false);
        }

        var frameMap = _host.FrameMap;
        var bytes = _aggregator.TabBytes(tabId, samples);
        var shared = frameMap.TryGetValue(tabId, out var pids) && pids.Any(_aggregator.IsSharedPid);
        return (bytes, shared);
    }

    /// <summary>First renderer pid attributed to <paramref name="tabId"/>, or 0 when unattributable.</summary>
    public int TabPid(string tabId)
    {
        ArgumentNullException.ThrowIfNull(tabId);

        var frameMap = _host.FrameMap;
        return frameMap.TryGetValue(tabId, out var pids) && pids.Count > 0 ? pids[0] : 0;
    }

    /// <summary>
    /// A copy of the watchdog history of <paramref name="tabId"/>; an unknown tab
    /// yields an empty list.
    /// </summary>
    public IReadOnlyList<TabMemoryPoint> HistorySnapshot(string tabId)
    {
        ArgumentNullException.ThrowIfNull(tabId);
        return _history.TryGetValue(tabId, out var history)
            ? history.ToArray()
            : Array.Empty<TabMemoryPoint>();
    }

    private List<TabMemoryPoint> GetHistory(string tabId)
    {
        if (!_history.TryGetValue(tabId, out var history))
        {
            history = new List<TabMemoryPoint>();
            _history[tabId] = history;
        }

        return history;
    }

    private void PruneHistory(DateTimeOffset now, WatchdogConfig config)
    {
        var retention = config.SlopeWindow + HistoryMargin;
        var live = new HashSet<string>(_host.LiveTabIds, StringComparer.Ordinal);

        foreach (var tabId in _history.Keys.ToArray())
        {
            if (!live.Contains(tabId))
            {
                _history.Remove(tabId);
                continue;
            }

            var history = _history[tabId];
            history.RemoveAll(point => point.At < now - retention);
            if (history.Count > HistoryLimit)
            {
                history.RemoveRange(0, history.Count - HistoryLimit);
            }
        }

        foreach (var tabId in _lastRestartAt.Keys.ToArray())
        {
            if (!live.Contains(tabId))
            {
                _lastRestartAt.Remove(tabId);
            }
        }
    }

    private static string DescribeRestartReason(
        RestartDecision decision,
        TabMemoryPoint latest,
        WatchdogConfig config)
    {
        if (decision == RestartDecision.DeferLowMemory)
        {
            return "low-memory";
        }

        if (latest.Bytes >= config.HardBytes)
        {
            return "hard-budget";
        }

        return latest.Bytes >= config.SoftBytes ? "soft-budget" : "slope";
    }
}
