using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Skiff.Core;
using Skiff.Core.Lifecycle;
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
        _tabs.TabsChanged += Tabs_TabsChanged;
        _log(
            $"[lifecycle] started: low={_settings.Lifecycle.LowAfter}, "
            + $"frozen={_settings.Lifecycle.FrozenAfter}, discard={_settings.Lifecycle.DiscardAfter}, "
            + $"audio={_settings.Lifecycle.AudioProtection}");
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
    /// Runs one lifecycle pass. Fire-and-forget-safe: reentrancy is guarded and
    /// exceptions are logged instead of escaping to the timer. Normally driven by
    /// the same 10s <see cref="System.Windows.Threading.DispatcherTimer"/> as the
    /// memory sampler (see <c>MainWindow.StartMemorySampling</c>).
    /// </summary>
    public void Tick() => _ = TickAsync();

    /// <summary>Awaitable form of <see cref="Tick"/> for callers that want to sequence work.</summary>
    public async Task TickAsync()
    {
        if (_disposed || _ticking)
        {
            return;
        }

        _ticking = true;
        try
        {
            ReloadSettingsIfChanged();

            var now = DateTimeOffset.UtcNow;
            var systemMemoryPressure = IsSystemMemoryPressure();
            var activeTabId = _tabs.ActiveTabId;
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
    }

    private async Task EvaluateTabAsync(
        TabRecord tab,
        string? activeTabId,
        DateTimeOffset now,
        bool systemMemoryPressure)
    {
        if (IsPrewarmExempt?.Invoke(tab.TabId) == true)
        {
            // R6: a prewarm instance must survive untouched until the swap.
            return;
        }

        var isActive = string.Equals(tab.TabId, activeTabId, StringComparison.Ordinal);
        var controller = _tabs.GetController(tab.TabId);
        var core = controller?.CoreWebView2;

        if (isActive && controller is null && _discarded.ContainsKey(tab.TabId))
        {
            // Rebuild retry path (activation normally starts it in the event
            // handler; this covers a rebuild that failed or a missed event).
            await RebuildDiscardedAsync(tab.TabId);
            return;
        }

        var monitor = _tabs.GetMonitor(tab.TabId);
        var isAudible = core?.IsDocumentPlayingAudio ?? false;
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

        if (isActive)
        {
            // The tracker has already reset the stored state and hidden clock;
            // make sure a formerly Low/Frozen controller is fully awake.
            if (core is not null
                && (core.IsSuspended || core.MemoryUsageTargetLevel != CoreWebView2MemoryUsageTargetLevel.Normal))
            {
                RestoreActiveCore(tab.TabId, core);
            }

            return;
        }

        var current = observation.CurrentState;
        if (observation.NextState == current)
        {
            // The policy is idempotent (Math.Max(current, byTime) re-returns the
            // state a hidden tab already holds). Re-applying it would repeat COM
            // work and append a fake from==to transition every 10s, drowning the
            // real transitions in the diagnostics ring. A failed earlier action
            // did not advance the stored state, so its retry still differs and
            // falls through here.
            return;
        }

        switch (observation.NextState)
        {
            case TabLifecycleState.Low when core is not null:
                ApplyLow(tab.TabId, core, current, observation.Signals);
                break;
            case TabLifecycleState.Frozen when core is not null && controller is not null:
                await ApplyFrozenAsync(tab.TabId, controller, core, current, observation.Signals);
                break;
            case TabLifecycleState.Discarded when core is not null:
                await ApplyDiscardedAsync(tab, core, current, observation.Signals);
                break;
            default:
                // Active/Discarded without a controller needs no WebView2 action.
                break;
        }
    }

    private void ApplyLow(string tabId, CoreWebView2 core, TabLifecycleState from, TabSignals signals)
    {
        try
        {
            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
        }
        catch (Exception ex)
        {
            _log($"[lifecycle] tab {tabId} low-memory action failed: {ex.GetType().Name}: {ex.Message}");
            return;
        }

        _tracker.SetState(tabId, TabLifecycleState.Low);
        Record(tabId, from, TabLifecycleState.Low, $"hidden {signals.HiddenFor}");
    }

    private async Task ApplyFrozenAsync(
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
            return;
        }

        bool suspended;
        try
        {
            suspended = await core.TrySuspendAsync();
        }
        catch (Exception ex)
        {
            _log($"[lifecycle] tab {tabId} suspend failed: {ex.GetType().Name}: {ex.Message}");
            return;
        }

        if (!suspended)
        {
            _log($"[lifecycle] tab {tabId} suspend was refused (best effort)");
            return;
        }

        if (_tabs.GetController(tabId) is null)
        {
            // The tab was closed while the suspend was in flight.
            return;
        }

        if (string.Equals(_tabs.ActiveTabId, tabId, StringComparison.Ordinal))
        {
            // Activation raced the suspend. WebView2 auto-resumes on visibility,
            // but resume explicitly so the memory target returns to Normal. The
            // activation event handler already recorded Frozen/Low->Active; do
            // not append a duplicate transition here.
            RestoreActiveCore(tabId, core);
            _tracker.ResetForActivation(tabId);
            return;
        }

        _tracker.SetState(tabId, TabLifecycleState.Frozen);
        Record(tabId, from, TabLifecycleState.Frozen, $"hidden {signals.HiddenFor}, suspend accepted");
    }

    private async Task ApplyDiscardedAsync(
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
        if (_disposed
            || string.Equals(_tabs.ActiveTabId, tab.TabId, StringComparison.Ordinal)
            || _tabs.GetController(tab.TabId) is null)
        {
            return;
        }

        if (!_tabs.DiscardTab(tab.TabId))
        {
            return;
        }

        _discarded[tab.TabId] = new DiscardedSnapshot(url, scrollY);
        _tracker.SetState(tab.TabId, TabLifecycleState.Discarded);
        Record(
            tab.TabId,
            from,
            TabLifecycleState.Discarded,
            $"hidden {signals.HiddenFor}, scrollY={scrollY}");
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

    private async Task RebuildDiscardedAsync(string tabId)
    {
        if (!_discarded.TryGetValue(tabId, out var snapshot) || !_rebuilding.Add(tabId))
        {
            return;
        }

        var from = TabLifecycleState.Discarded;
        try
        {
            from = _tracker.GetState(tabId);
            if (!await _tabs.RebuildTabAsync(tabId, snapshot.ScrollY))
            {
                _log($"[lifecycle] tab {tabId} rebuild failed; the next tick will retry");
                return;
            }

            _discarded.Remove(tabId);
            _tracker.ResetForActivation(tabId);
            Record(
                tabId,
                from,
                TabLifecycleState.Active,
                $"rebuilt after discard (scrollY={snapshot.ScrollY})");
        }
        catch (Exception ex)
        {
            _log($"[lifecycle] tab {tabId} rebuild failed: {ex.GetType().Name}: {ex.Message}");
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

        var activeTabId = _tabs.ActiveTabId;
        if (string.Equals(activeTabId, _lastActiveTabId, StringComparison.Ordinal))
        {
            return;
        }

        _lastActiveTabId = activeTabId;
        if (activeTabId is null || IsPrewarmExempt?.Invoke(activeTabId) == true)
        {
            return;
        }

        if (_discarded.ContainsKey(activeTabId))
        {
            // Keep the Discarded state until the rebuild succeeds so a failed
            // rebuild is retried by the next tick instead of looking Active.
            _ = RebuildDiscardedAsync(activeTabId);
            return;
        }

        var previous = _tracker.ResetForActivation(activeTabId);
        var core = _tabs.GetCore(activeTabId);
        if (core is not null)
        {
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
            }
        }

        foreach (var tabId in _discarded.Keys.ToArray())
        {
            if (!live.Contains(tabId))
            {
                _discarded.Remove(tabId);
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
        _log(
            $"[lifecycle] settings reloaded: low={_settings.Lifecycle.LowAfter}, "
            + $"frozen={_settings.Lifecycle.FrozenAfter}, discard={_settings.Lifecycle.DiscardAfter}, "
            + $"audio={_settings.Lifecycle.AudioProtection}");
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
