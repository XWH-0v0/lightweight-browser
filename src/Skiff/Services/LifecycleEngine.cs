using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Skiff.Core;
using Skiff.Core.Lifecycle;
using Skiff.Core.Player;
using Skiff.Core.Settings;

namespace Skiff.Services;

/// <summary>
/// One applied lifecycle transition, kept in the append-only ring that the
/// Task 10 diagnostics view consumes.
/// </summary>
public sealed record LifecycleTransition(
    DateTimeOffset At,
    string TabId,
    TabLifecycleState From,
    TabLifecycleState To,
    string Reason);

/// <summary>
/// M1 tab-lifecycle integration: every 10s tick (shared with the memory sampler)
/// it builds one <see cref="TabSignals"/> per tab, asks
/// <see cref="LifecyclePolicy"/> for the next state, and applies the WebView2
/// action for that state:
/// <list type="bullet">
/// <item><see cref="TabLifecycleState.Low"/>: <c>CoreWebView2.MemoryUsageTargetLevel = Low</c>.</item>
/// <item><see cref="TabLifecycleState.Frozen"/>: hidden controller +
/// <c>CoreWebView2.TrySuspendAsync()</c> (the API requires IsVisible=false).</item>
/// <item><see cref="TabLifecycleState.Discarded"/>: capture URL/scrollY, then
/// release the controller through <see cref="TabManager.DiscardTab"/> while
/// keeping the tab entry.</item>
/// <item>Activation: resume a suspended controller and restore the normal memory
/// target; a discarded tab is rebuilt, navigated and scrolled back.</item>
/// </list>
/// The engine never fights the policy's exemptions: the active tab is never
/// demoted, and audible/pinned/form/capture/whitelisted tabs stay in their
/// current state regardless of hidden time.
/// </summary>
/// <remarks>
/// Must be used on the WPF UI thread: WebView2 controllers are UI-thread affine.
/// Task 11 hot-restart orchestration is deliberately not wired here; only the R6
/// prewarm hook is exposed for it.
/// </remarks>
public sealed class LifecycleEngine : IDisposable
{
    /// <summary>How many transitions stay available to the diagnostics view.</summary>
    private const int TransitionHistoryLimit = 200;

    /// <summary>System available physical memory below this fraction is pressure.</summary>
    private const double MemoryPressureFraction = 0.15;

    /// <summary>
    /// Upper bound for the pre-discard scroll capture. A suspended or wedged
    /// renderer must never stall the 10s tick loop forever.
    /// </summary>
    private static readonly TimeSpan ScrollCaptureTimeout = TimeSpan.FromSeconds(2);

    private readonly TabManager _tabs;
    private readonly Action<string> _log;
    private readonly LifecycleTrace? _trace;
    private readonly TabSignalTracker _tracker = new();
    private readonly Dictionary<string, DiscardedSnapshot> _discarded = new(StringComparer.Ordinal);
    private readonly HashSet<string> _rebuilding = new(StringComparer.Ordinal);
    private readonly List<LifecycleTransition> _transitions = [];

    private SkiffSettings _settings;
    private DateTime _settingsWriteTimeUtc;
    private string? _lastActiveTabId;
    private bool _ticking;
    private bool _disposed;

    /// <param name="tabs">The tab owner whose controllers are demoted/resumed.</param>
    /// <param name="log">Diagnostic sink; Debug output by default.</param>
    public LifecycleEngine(TabManager tabs, Action<string>? log = null)
    {
        _tabs = tabs ?? throw new ArgumentNullException(nameof(tabs));
        _log = log ?? (message => Debug.WriteLine(message));
        _settings = LoadSettings(out _settingsWriteTimeUtc);
        _lastActiveTabId = _tabs.ActiveTabId;
        _trace = LifecycleTrace.OpenFromEnvironment();
        _tabs.TabsChanged += Tabs_TabsChanged;
        _log(
            $"[lifecycle] started: low={_settings.Lifecycle.LowAfter}, "
            + $"frozen={_settings.Lifecycle.FrozenAfter}, discard={_settings.Lifecycle.DiscardAfter}, "
            + $"audio={_settings.Lifecycle.AudioProtection}");
        _trace?.WriteEvent(
            "start",
            "-",
            "engine-start",
            $"low={_settings.Lifecycle.LowAfter} frozen={_settings.Lifecycle.FrozenAfter} "
            + $"discard={_settings.Lifecycle.DiscardAfter} audio={_settings.Lifecycle.AudioProtection} "
            + $"active={_lastActiveTabId ?? "-"} tabs={_tabs.Count}");
    }

    /// <summary>
    /// R6 hook: when this returns true for a tab id, the engine skips policy
    /// evaluation/actions for that tab entirely. Task 11 sets it so a hidden
    /// hot-restart prewarm controller is not frozen or discarded before the swap.
    /// </summary>
    public Func<string, bool>? IsPrewarmExempt { get; set; }

    /// <summary>
    /// Settings last loaded from <see cref="SkiffPaths.SettingsPath"/> (reloaded
    /// on a tick when the file's last-write time changed).
    /// </summary>
    public SkiffSettings Settings => _settings;

    /// <summary>
    /// Applied transitions in chronological order (oldest first), capped at
    /// <see cref="TransitionHistoryLimit"/>. Task 10 renders this ring.
    /// </summary>
    public IReadOnlyList<LifecycleTransition> RecentTransitions => _transitions.ToArray();

    /// <summary>
    /// Raised after an applied transition (on the UI thread that drives the
    /// tick). The shell uses it to refresh the per-tab HUD badge as soon as a
    /// tab is demoted instead of waiting for the next 10s tick.
    /// </summary>
    public event Action? StateChanged;

    /// <summary>
    /// Raised when <c>settings.json</c> changed and a fresh snapshot was loaded
    /// (also on the UI thread). The request blocker consumes the same snapshot so
    /// the blocklist toggle needs no application restart.
    /// </summary>
    public event Action<SkiffSettings>? SettingsChanged;

    /// <summary>
    /// Current applied lifecycle state for a tab, for the HUD badge and the task
    /// manager. A tab not observed yet (or already pruned) reports Active.
    /// </summary>
    public TabLifecycleState GetState(string tabId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);
        return _tracker.TryGetState(tabId, out var state) ? state : TabLifecycleState.Active;
    }

    /// <summary>
    /// Runs one lifecycle pass. Fire-and-forget-safe: reentrancy is guarded and
    /// exceptions are logged instead of escaping to the timer. Normally driven by
    /// the same 10s <see cref="System.Windows.Threading.DispatcherTimer"/> as the
    /// memory sampler (see <c>MainWindow.StartMemorySampling</c>).
    /// </summary>
    public void Tick() => _ = TickAsync();

    /// <summary>Awaitable form of <see cref="Tick"/> for callers that want to sequence work.</summary>
    public async Task TickAsync()
    {
        if (_disposed)
        {
            return;
        }

        if (_ticking)
        {
            _trace?.WriteEvent("tick-overlap", "-", "skip:overlap", string.Empty);
            return;
        }

        _ticking = true;
        try
        {
            ReloadSettingsIfChanged();

            var now = DateTimeOffset.UtcNow;
            var systemMemoryPressure = IsSystemMemoryPressure();
            var activeTabId = _tabs.ActiveTabId;
            _trace?.WriteEvent(
                "tick-start",
                activeTabId ?? "-",
                "begin",
                $"pressure={systemMemoryPressure} tabs={_tabs.Count}");
            foreach (var tab in _tabs.Tabs)
            {
                if (_disposed)
                {
                    return;
                }

                await EvaluateTabAsync(tab, activeTabId, now, systemMemoryPressure);
            }

            PruneClosedTabs();
        }
        catch (Exception ex)
        {
            _log($"[lifecycle] tick failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _ticking = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _tabs.TabsChanged -= Tabs_TabsChanged;
        _trace?.WriteEvent("stop", "-", "engine-stop", string.Empty);
        _trace?.Dispose();
    }

    private async Task EvaluateTabAsync(
        TabRecord tab,
        string? activeTabId,
        DateTimeOffset now,
        bool systemMemoryPressure)
    {
        var isActive = string.Equals(tab.TabId, activeTabId, StringComparison.Ordinal);
        if (IsPrewarmExempt?.Invoke(tab.TabId) == true)
        {
            // R6: a prewarm instance must survive untouched until the swap.
            _trace?.WriteEvent("tick-skip", tab.TabId, "skip:prewarm", $"active={isActive}");
            return;
        }

        var controller = _tabs.GetController(tab.TabId);
        var core = controller?.CoreWebView2;

        if (isActive && controller is null && _discarded.ContainsKey(tab.TabId))
        {
            // Rebuild retry path (activation normally starts it in the event
            // handler; this covers a rebuild that failed or a missed event).
            var rebuildAction = await RebuildDiscardedAsync(tab.TabId);
            _trace?.WriteEvent("tick-rebuild", tab.TabId, rebuildAction, "discarded-tab-active");
            return;
        }

        var monitor = _tabs.GetMonitor(tab.TabId);
        var player = monitor?.LatestState;

        // CoreWebView2.IsDocumentPlayingAudio is false for a hidden controller
        // even while the page plays (real-machine round 3), so combine it with
        // the probe's per-second player snapshot.
        var isAudible = Audibility.IsAudible(core?.IsDocumentPlayingAudio ?? false, player);
        var hasFormInput = monitor?.HasFormInput ?? false;
        var isCapturing = monitor?.IsCapturing ?? false;
        var url = core?.Source;
        if (string.IsNullOrWhiteSpace(url))
        {
            url = tab.Url;
        }

        var observation = _tracker.Observe(
            tab.TabId,
            now,
            isActive,
            isAudible,
            tab.IsPinned,
            hasFormInput,
            isCapturing,
            IsWhitelisted(url, _settings.Whitelist),
            systemMemoryPressure,
            _settings.Lifecycle);

        var signals = observation.Signals;
        var current = observation.CurrentState;
        var next = observation.NextState;

        if (isActive)
        {
            // The tracker has already reset the stored state and hidden clock;
            // make sure a formerly Low/Frozen controller is fully awake.
            var activeAction = "skip:active";
            if (core is not null
                && (core.IsSuspended || core.MemoryUsageTargetLevel != CoreWebView2MemoryUsageTargetLevel.Normal))
            {
                RestoreActiveCore(tab.TabId, core);
                activeAction = "resume:active";
            }

            TraceTick(tab, signals, current, next, activeAction, controller, core, player, "active-tab");
            return;
        }

        if (next == current)
        {
            // The policy is idempotent (Math.Max(current, byTime) re-returns the
            // state a hidden tab already holds). Re-applying it would repeat COM
            // work and append a fake from==to transition every 10s, drowning the
            // real transitions in the diagnostics ring. A failed earlier action
            // did not advance the stored state, so its retry still differs and
            // falls through here.
            TraceTick(tab, signals, current, next, "skip:same-state", controller, core, player, string.Empty);
            return;
        }

        string action;
        switch (next)
        {
            case TabLifecycleState.Low when core is not null:
                action = ApplyLow(tab.TabId, core, current, signals);
                break;
            case TabLifecycleState.Frozen when core is not null && controller is not null:
                action = await ApplyFrozenAsync(tab.TabId, controller, core, current, signals);
                break;
            case TabLifecycleState.Discarded when core is not null:
                action = await ApplyDiscardedAsync(tab, core, current, signals);
                break;
            default:
                action = core is null ? "skip:no-core" : "skip:no-action";
                break;
        }

        TraceTick(tab, signals, current, next, action, controller, core, player, string.Empty);
    }

    /// <summary>Writes one tick row to the env-gated trace (no-op when disabled).</summary>
    private void TraceTick(
        TabRecord tab,
        TabSignals signals,
        TabLifecycleState current,
        TabLifecycleState next,
        string action,
        CoreWebView2Controller? controller,
        CoreWebView2? core,
        PlayerState? player,
        string detail)
    {
        // Keep the base 18-column format; append the player-only audibility
        // breakdown to the free-form detail column so the root-cause signal is
        // visible without changing parsers.
        var playerDetail = player is null
            ? "playerAudible=False playerPaused=- playerMuted=- playerVolume=-"
            : "playerAudible=" + (Audibility.IsAudible(false, player) ? "True" : "False")
                + " playerPaused=" + (player.Paused ? "True" : "False")
                + " playerMuted=" + (player.Muted ? "True" : "False")
                + " playerVolume=" + player.Volume.ToString(CultureInfo.InvariantCulture);
        var mergedDetail = string.IsNullOrEmpty(detail) ? playerDetail : detail + " " + playerDetail;

        _trace?.WriteTick(
            tab.TabId,
            signals.IsActive,
            signals.IsAudible,
            signals.IsPinned,
            signals.HasFormInput,
            signals.IsCapturing,
            signals.IsWhitelisted,
            signals.HiddenFor,
            signals.SinceAudioStopped,
            current,
            next,
            action,
            core is not null,
            core?.IsSuspended ?? false,
            controller?.IsVisible ?? false,
            mergedDetail);
    }

    private string ApplyLow(string tabId, CoreWebView2 core, TabLifecycleState from, TabSignals signals)
    {
        try
        {
            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
        }
        catch (Exception ex)
        {
            _log($"[lifecycle] tab {tabId} low-memory action failed: {ex.GetType().Name}: {ex.Message}");
            return "low:failed";
        }

        _tracker.SetState(tabId, TabLifecycleState.Low);
        Record(tabId, from, TabLifecycleState.Low, $"hidden {signals.HiddenFor}");
        return "low:set";
    }

    private async Task<string> ApplyFrozenAsync(
        string tabId,
        CoreWebView2Controller controller,
        CoreWebView2 core,
        TabLifecycleState from,
        TabSignals signals)
    {
        if (controller.IsVisible)
        {
            // TrySuspendAsync throws when the controller is visible; a hidden tab
            // should never be visible, so treat this as a transient no-op.
            return "frozen:skip-visible";
        }

        bool suspended;
        try
        {
            suspended = await core.TrySuspendAsync();
        }
        catch (Exception ex)
        {
            _log($"[lifecycle] tab {tabId} suspend failed: {ex.GetType().Name}: {ex.Message}");
            return "frozen:failed";
        }

        if (!suspended)
        {
            _log($"[lifecycle] tab {tabId} suspend was refused (best effort)");
            return "frozen:refused";
        }

        if (_tabs.GetController(tabId) is null)
        {
            // The tab was closed while the suspend was in flight.
            return "frozen:tab-closed";
        }

        if (string.Equals(_tabs.ActiveTabId, tabId, StringComparison.Ordinal))
        {
            // Activation raced the suspend. WebView2 auto-resumes on visibility,
            // but resume explicitly so the memory target returns to Normal. The
            // activation event handler already recorded Frozen/Low->Active; do
            // not append a duplicate transition here.
            RestoreActiveCore(tabId, core);
            var previous = _tracker.ResetForActivation(tabId);
            _trace?.WriteEvent(
                "reset-activation",
                tabId,
                "reset",
                $"previous={previous} reason=suspend-activation-race");
            return "frozen:resumed-activation";
        }

        _tracker.SetState(tabId, TabLifecycleState.Frozen);
        Record(tabId, from, TabLifecycleState.Frozen, $"hidden {signals.HiddenFor}, suspend accepted");
        return "frozen:suspended";
    }

    private async Task<string> ApplyDiscardedAsync(
        TabRecord tab,
        CoreWebView2 core,
        TabLifecycleState from,
        TabSignals signals)
    {
        var url = core.Source;
        if (string.IsNullOrWhiteSpace(url))
        {
            url = tab.Url;
        }

        if (core.IsSuspended)
        {
            // Frozen->Discarded is a normal path. A suspended renderer has its
            // script timers paused, so ExecuteScriptAsync could never complete;
            // resume briefly (the controller is about to be released anyway)
            // and still bound the capture below.
            try
            {
                core.Resume();
            }
            catch (Exception ex)
            {
                _log(
                    $"[lifecycle] tab {tab.TabId} resume before discard failed: "
                    + $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        var scrollY = await CaptureScrollYAsync(core);
        if (_disposed)
        {
            return "discard:aborted-engine-disposed";
        }

        if (string.Equals(_tabs.ActiveTabId, tab.TabId, StringComparison.Ordinal))
        {
            return "discard:aborted-active";
        }

        if (_tabs.GetController(tab.TabId) is null)
        {
            return "discard:aborted-closed";
        }

        if (!_tabs.DiscardTab(tab.TabId))
        {
            return "discard:refused";
        }

        _discarded[tab.TabId] = new DiscardedSnapshot(url, scrollY);
        _tracker.SetState(tab.TabId, TabLifecycleState.Discarded);
        Record(
            tab.TabId,
            from,
            TabLifecycleState.Discarded,
            $"hidden {signals.HiddenFor}, scrollY={scrollY}");
        return $"discard:scrollY={scrollY}";
    }

    private async Task<int> CaptureScrollYAsync(CoreWebView2 core)
    {
        try
        {
            var scriptTask = core.ExecuteScriptAsync("window.scrollY");
            var completed = await Task.WhenAny(scriptTask, Task.Delay(ScrollCaptureTimeout));
            if (!ReferenceEquals(completed, scriptTask))
            {
                _log("[lifecycle] scroll capture timed out; discarding without scroll");
                // Never let a late fault become unobserved.
                _ = scriptTask.ContinueWith(
                    task => _ = task.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return 0;
            }

            var json = await scriptTask;
            if (string.IsNullOrWhiteSpace(json))
            {
                return 0;
            }

            var text = json.Trim('"');
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                && double.IsFinite(value))
            {
                return (int)Math.Clamp(Math.Round(value), 0d, int.MaxValue);
            }
        }
        catch (Exception ex)
        {
            // A page that blocks script still gets discarded; scroll is optional.
            _log($"[lifecycle] scroll capture failed: {ex.GetType().Name}: {ex.Message}");
        }

        return 0;
    }

    private async Task<string> RebuildDiscardedAsync(string tabId)
    {
        if (!_discarded.TryGetValue(tabId, out var snapshot))
        {
            return "rebuild:no-snapshot";
        }

        if (!_rebuilding.Add(tabId))
        {
            return "rebuild:busy";
        }

        var from = TabLifecycleState.Discarded;
        try
        {
            from = _tracker.GetState(tabId);
            if (!await _tabs.RebuildTabAsync(tabId, snapshot.ScrollY))
            {
                _log($"[lifecycle] tab {tabId} rebuild failed; the next tick will retry");
                _trace?.WriteEvent(
                    "rebuild",
                    tabId,
                    "rebuild:retry",
                    $"scrollY={snapshot.ScrollY} previous={from}");
                return "rebuild:retry";
            }

            _discarded.Remove(tabId);
            var previous = _tracker.ResetForActivation(tabId);
            _trace?.WriteEvent(
                "reset-activation",
                tabId,
                "reset",
                $"previous={previous} reason=rebuild");
            _trace?.WriteEvent(
                "rebuild",
                tabId,
                "rebuild:ok",
                $"scrollY={snapshot.ScrollY} previous={from}");
            Record(
                tabId,
                from,
                TabLifecycleState.Active,
                $"rebuilt after discard (scrollY={snapshot.ScrollY})");
            return "rebuild:ok";
        }
        catch (Exception ex)
        {
            _log($"[lifecycle] tab {tabId} rebuild failed: {ex.GetType().Name}: {ex.Message}");
            _trace?.WriteEvent(
                "rebuild",
                tabId,
                "rebuild:failed",
                $"{ex.GetType().Name}: {ex.Message}");
            return "rebuild:failed";
        }
        finally
        {
            _rebuilding.Remove(tabId);
        }
    }

    private void Tabs_TabsChanged()
    {
        if (_disposed)
        {
            return;
        }

        var previousActiveTabId = _lastActiveTabId;
        var activeTabId = _tabs.ActiveTabId;
        var changed = !string.Equals(activeTabId, previousActiveTabId, StringComparison.Ordinal);
        _trace?.WriteEvent(
            "tabs-changed",
            activeTabId ?? "-",
            changed ? "active-changed" : "active-same",
            $"previousActive={previousActiveTabId ?? "-"} tabs={_tabs.Count}");

        if (!changed)
        {
            return;
        }

        _lastActiveTabId = activeTabId;
        if (activeTabId is null)
        {
            return;
        }

        if (IsPrewarmExempt?.Invoke(activeTabId) == true)
        {
            _trace?.WriteEvent("activation", activeTabId, "skip:prewarm", string.Empty);
            return;
        }

        if (_discarded.ContainsKey(activeTabId))
        {
            // Keep the Discarded state until the rebuild succeeds so a failed
            // rebuild is retried by the next tick instead of looking Active.
            _trace?.WriteEvent("activation", activeTabId, "discarded-rebuild", string.Empty);
            _ = RebuildDiscardedAsync(activeTabId);
            return;
        }

        var previous = _tracker.ResetForActivation(activeTabId);
        _trace?.WriteEvent(
            "reset-activation",
            activeTabId,
            "reset",
            $"previous={previous} reason=activation-event");
        var core = _tabs.GetCore(activeTabId);
        if (core is not null)
        {
            _trace?.WriteEvent(
                "activation",
                activeTabId,
                "resume",
                $"previous={previous} suspended={core.IsSuspended}");
            RestoreActiveCore(activeTabId, core);
        }

        if (previous != TabLifecycleState.Active)
        {
            Record(activeTabId, previous, TabLifecycleState.Active, "activated");
        }
    }

    private void RestoreActiveCore(string tabId, CoreWebView2 core)
    {
        try
        {
            if (core.IsSuspended)
            {
                core.Resume();
            }

            if (core.MemoryUsageTargetLevel != CoreWebView2MemoryUsageTargetLevel.Normal)
            {
                core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
            }
        }
        catch (Exception ex)
        {
            _log($"[lifecycle] tab {tabId} resume failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void PruneClosedTabs()
    {
        var live = new HashSet<string>(_tabs.Tabs.Select(tab => tab.TabId), StringComparer.Ordinal);
        foreach (var tabId in _tracker.TabIds)
        {
            if (!live.Contains(tabId))
            {
                _tracker.Remove(tabId);
                _trace?.WriteEvent("prune", tabId, "tracker-removed", string.Empty);
            }
        }

        foreach (var tabId in _discarded.Keys.ToArray())
        {
            if (!live.Contains(tabId))
            {
                _discarded.Remove(tabId);
                _trace?.WriteEvent("prune", tabId, "discarded-snapshot-removed", string.Empty);
            }
        }

        foreach (var tabId in _rebuilding.ToArray())
        {
            if (!live.Contains(tabId))
            {
                _rebuilding.Remove(tabId);
            }
        }
    }

    /// <summary>
    /// Cheap settings reload: compare the file's last-write time once per tick so
    /// accelerated thresholds (or a whitelist edit) apply without a restart.
    /// </summary>
    private void ReloadSettingsIfChanged()
    {
        var path = SkiffPaths.SettingsPath;
        DateTime writeTimeUtc;
        try
        {
            writeTimeUtc = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        }
        catch (Exception ex)
        {
            _log($"[lifecycle] settings timestamp read failed: {ex.GetType().Name}: {ex.Message}");
            return;
        }

        if (writeTimeUtc == _settingsWriteTimeUtc)
        {
            return;
        }

        _settings = LoadSettings(out _settingsWriteTimeUtc);
        SettingsChanged?.Invoke(_settings);
        _log(
            $"[lifecycle] settings reloaded: low={_settings.Lifecycle.LowAfter}, "
            + $"frozen={_settings.Lifecycle.FrozenAfter}, discard={_settings.Lifecycle.DiscardAfter}, "
            + $"audio={_settings.Lifecycle.AudioProtection}");
        _trace?.WriteEvent(
            "settings-reload",
            "-",
            "reloaded",
            $"low={_settings.Lifecycle.LowAfter} frozen={_settings.Lifecycle.FrozenAfter} "
            + $"discard={_settings.Lifecycle.DiscardAfter} audio={_settings.Lifecycle.AudioProtection}");
    }

    private static SkiffSettings LoadSettings(out DateTime writeTimeUtc)
    {
        try
        {
            var path = SkiffPaths.SettingsPath;
            writeTimeUtc = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
            return SkiffSettings.Load(path);
        }
        catch (Exception)
        {
            // A settings file that cannot even be stat'd falls back to defaults;
            // startup must never fail because of user configuration.
            writeTimeUtc = DateTime.MinValue;
            return SkiffSettings.Default;
        }
    }

    private void Record(string tabId, TabLifecycleState from, TabLifecycleState to, string reason)
    {
        var transition = new LifecycleTransition(DateTimeOffset.Now, tabId, from, to, reason);
        _transitions.Add(transition);
        if (_transitions.Count > TransitionHistoryLimit)
        {
            _transitions.RemoveAt(0);
        }

        _log($"[lifecycle {transition.At:HH:mm:ss}] tab {tabId}: {from}->{to} ({reason})");
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Host-suffix match for the user whitelist, consistent with the blocklist
    /// allowlist style: an entry matches the host itself or any subdomain.
    /// </summary>
    private static bool IsWhitelisted(string? url, IEnumerable<string> whitelist)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            return false;
        }

        var host = uri.Host.TrimEnd('.').ToLowerInvariant();
        foreach (var entry in whitelist)
        {
            var suffix = NormalizeWhitelistEntry(entry);
            if (suffix.Length == 0)
            {
                continue;
            }

            if (host.Equals(suffix, StringComparison.Ordinal)
                || host.EndsWith("." + suffix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeWhitelistEntry(string entry)
    {
        var text = entry.Trim();
        if (text.Contains("://", StringComparison.Ordinal)
            && Uri.TryCreate(text, UriKind.Absolute, out var parsed))
        {
            text = parsed.Host;
        }

        return text.Trim().TrimEnd('/').ToLowerInvariant();
    }

    private static bool IsSystemMemoryPressure()
    {
        var status = new MemoryStatusEx
        {
            Length = (uint)Marshal.SizeOf<MemoryStatusEx>(),
        };

        if (!GlobalMemoryStatusEx(ref status) || status.TotalPhys == 0)
        {
            return false;
        }

        return status.AvailPhys < status.TotalPhys * MemoryPressureFraction;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    private sealed record DiscardedSnapshot(string Url, int ScrollY);
}
