using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Skiff.Core.Player;
using Skiff.Core.Restart;
using DrawingRectangle = System.Drawing.Rectangle;

namespace Skiff.Services;

/// <summary>Resume mechanism that actually put the prewarmed video at the target position.</summary>
public enum HotRestartPath
{
    /// <summary>No resume path completed (aborted, rolled back or cold restarted).</summary>
    None = 0,

    /// <summary>The site honored the <c>?t=</c> URL timestamp.</summary>
    UrlTimestamp,

    /// <summary>The site ignored <c>?t=</c>; the target was reached with a page script seek.</summary>
    ScriptSeek,
}

/// <summary>
/// Task 11 production hot restart: the <see cref="IRestartServices"/>
/// implementation behind <see cref="RestartOrchestrator"/>. It owns the raw
/// WebView2 side of every step the pure orchestrator drives:
/// <list type="bullet">
/// <item><b>Prewarm</b>: a replacement <c>CoreWebView2Controller</c> is created in
/// the browser-area HWND, sized to the tab, parked at <c>Bounds.X = -20000</c> and
/// kept <c>IsVisible = true</c>. M0-3 proved a hidden-from-user but visible page
/// loads exactly like a real tab (the hidden-page throttling that broke the first
/// prototype does not apply). The page is muted and force-played through
/// <c>__skiff.mainVideo()</c> from the moment it exists, so the multi-second
/// prewarm window cannot play audio over the old page; it is not focusable by the
/// shell (raw controllers are never in WPF's tab order and the shell never calls
/// <c>MoveFocus</c> on a prewarm), and the tab being restarted is exempted from
/// lifecycle demotion until the swap finishes.</item>
/// <item><b>WaitReady</b>: <c>readyState ≥ 3</c> AND ≥10s buffered ahead of the
/// target AND |currentTime − target| ≤ 2s. Bilibili's <c>?t=</c> is preferred;
/// if the position is still wrong after a short grace the service falls back to
/// an explicit <c>__skiff.seek()</c> and records <see cref="HotRestartPath.ScriptSeek"/>.</item>
/// <item><b>Swap</b>: restore rate/volume/muted/paused on the new instance plus a
/// best-effort replacement of the site player's fullscreen mode (a scripted click
/// on the player's own control; the native Fullscreen API state cannot be
/// restored without user activation — Task 14 verifies on the real machine),
/// hide the old controller, adopt the new one in <see cref="TabManager"/>,
/// move keyboard focus only when the old view had it, then release the old
/// controller/monitor. The release is best effort: if it fails the old
/// controller is kept alive so <see cref="RollbackAsync"/> can still restore it.</item>
/// <item><b>Verify</b>: the swapped-in instance must be in the captured play/pause
/// state within 5s at the position extrapolated from the target (playback rate
/// applied), ±2s.</item>
/// <item><b>Rollback</b>: re-adopt the still-alive old instance and release the
/// new one, or throw when it is already gone (the orchestrator then cold
/// restarts).</item>
/// <item><b>Cold restart</b>: release the tab's controller, rebuild it from the
/// shared environment, seek back to the captured position and restore playback.</item>
/// </list>
/// Must be used on the WPF UI thread: WebView2 controllers are UI-thread affine.
/// </summary>
public sealed class HotRestartService : IRestartServices, IDisposable
{
    private const int ReadyStateHaveFutureData = 3;

    /// <summary>Position tolerance for readiness, verification and cold-restore seek.</summary>
    private const double ProgressToleranceSeconds = 2.0;

    /// <summary>How far ahead of the target a prewarm must have buffered.</summary>
    private const double RequiredBufferedSeconds = 10.0;

    /// <summary>X position that parks the prewarmed window outside the parent's client area.</summary>
    private const int OffscreenLeft = -20000;

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// How long a ready-but-wrong-position prewarm may wait for <c>?t=</c> before
    /// the service falls back to a page script seek (sites may apply the
    /// timestamp asynchronously after the player becomes ready).
    /// </summary>
    private static readonly TimeSpan UrlTimestampGrace = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan ColdReadyTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Upper bound for capturing the live scroll offset before a cold restart.
    /// A failure or timeout restores scroll to 0 (the previous behaviour) rather
    /// than delaying the restart.
    /// </summary>
    private static readonly TimeSpan ColdScrollCaptureTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Runs in the prewarmed document from creation: mute the main video and try
    /// to start it (muted autoplay is allowed), so the prewarm window is silent
    /// and has a chance to buffer. <see cref="BuildRestoreScript"/> clears the
    /// flag and restores the captured mute state at swap time.
    /// </summary>
    private const string PrewarmMuteScript = """
        (() => {
            try {
                window.__skiffPrewarmMute = true;
                const tick = () => {
                    try {
                        if (!window.__skiffPrewarmMute) {
                            window.clearInterval(timer);
                            return;
                        }
                        const video = (window.__skiff && typeof window.__skiff.mainVideo === 'function')
                            ? window.__skiff.mainVideo()
                            : document.querySelector('video');
                        if (!video) { return; }
                        video.muted = true;
                        const playing = video.play();
                        if (playing && typeof playing.catch === 'function') { playing.catch(() => {}); }
                    } catch (e) {
                        // Best effort only; muting is the important half.
                    }
                };
                const timer = window.setInterval(tick, 100);
                tick();
                window.setTimeout(() => {
                    try { window.clearInterval(timer); } catch (e) { }
                }, 60000);
            } catch (e) {
                // Never break the prewarmed page.
            }
        })()
        """;

    private readonly CoreWebView2Environment _environment;
    private readonly TabManager _tabs;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, PrewarmSession> _sessions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _restartingTabs = new(StringComparer.Ordinal);

    private string? _pendingCaptureTabId;
    private PlayerState? _pendingCaptureState;
    private bool _disposed;

    public HotRestartService(
        CoreWebView2Environment environment,
        TabManager tabs,
        Action<string>? log = null)
    {
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _tabs = tabs ?? throw new ArgumentNullException(nameof(tabs));
        _log = log ?? (_ => { });
    }

    /// <summary>
    /// LifecycleEngine R6 hook: true while <paramref name="tabId"/> has an
    /// in-flight restart, so the engine must not demote that tab before the swap
    /// completes. The prewarm instance itself is not a tab entry (the lifecycle
    /// engine never sees it); the exempted tab is the one whose content is being
    /// replaced.
    /// </summary>
    public bool IsRestartExempt(string tabId) =>
        !_disposed && _restartingTabs.Contains(tabId);

    /// <summary>
    /// Cancels the in-flight attempt. Called from <c>Window_Closing</c>: all
    /// polling loops observe the token, and <see cref="Dispose"/> then releases
    /// any prewarm controller the orchestrator has not adopted yet.
    /// </summary>
    public void CancelInflight()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Nothing to cancel after Dispose.
        }
    }

    // ---- IRestartServices ------------------------------------------------

    /// <inheritdoc />
    public Task<PlayerState?> CaptureAsync(string tabId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);

        if (_disposed)
        {
            return Task.FromResult<PlayerState?>(null);
        }

        // Arm the R6 exemption and remember which tab the following PrewarmAsync
        // belongs to (the pinned Prewarm signature carries no tab id). The
        // orchestrator runs attempts one at a time.
        _restartingTabs.Add(tabId);
        _pendingCaptureTabId = tabId;

        var state = _tabs.GetMonitor(tabId)?.LatestState;
        if (state is null)
        {
            // Nothing will be created for this attempt; do not leave the tab
            // exempt forever.
            _restartingTabs.Remove(tabId);
            if (string.Equals(_pendingCaptureTabId, tabId, StringComparison.Ordinal))
            {
                _pendingCaptureTabId = null;
                _pendingCaptureState = null;
            }

            Log($"capture: tab {tabId} has no main-video state");
            return Task.FromResult<PlayerState?>(null);
        }

        _pendingCaptureState = state;
        Log(
            $"captured url={state.Url} currentTime={Format(state.CurrentTime)}s "
            + $"rate={Format(state.PlaybackRate)} volume={Format(state.Volume)} "
            + $"muted={state.Muted} paused={state.Paused} fullscreen={state.Fullscreen} "
            + $"part={state.PartIndex}");
        return Task.FromResult<PlayerState?>(state);
    }

    /// <inheritdoc />
    public async Task<string> PrewarmAsync(string url, double t, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ThrowIfDisposed();

        var tabId = _pendingCaptureTabId;
        var expectedState = _pendingCaptureState;
        _pendingCaptureTabId = null;
        _pendingCaptureState = null;

        var handle = Guid.NewGuid().ToString("N");
        var targetTime = Math.Floor(t);
        CoreWebView2Controller? controller = null;
        MonitorScript? monitor = null;

        try
        {
            if (expectedState is null || tabId is null)
            {
                throw new InvalidOperationException("Prewarm requires a preceding CaptureAsync.");
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
            linked.Token.ThrowIfCancellationRequested();

            var surface = _tabs.Surface;
            var width = (int)Math.Round(Math.Max(1.0, surface.ActualWidth), MidpointRounding.AwayFromZero);
            var height = (int)Math.Round(Math.Max(1.0, surface.ActualHeight), MidpointRounding.AwayFromZero);

            controller = await _environment.CreateCoreWebView2ControllerAsync(surface.BrowserHostHwnd);
            // The prewarm controller bypasses TabManager's creation seam, so the
            // theme's native host background is applied here, before the target
            // navigation. Otherwise a dark-theme restart would flash white.
            ApplyHostBackground(controller);
            linked.Token.ThrowIfCancellationRequested();

            controller.BoundsMode = CoreWebView2BoundsMode.UseRasterizationScale;
            controller.RasterizationScale = surface.RasterizationScale;
            controller.Bounds = new DrawingRectangle(OffscreenLeft, 0, width, height);

            // M0-3: a visible (to the engine) page loads normally; clipping by the
            // parent HWND keeps it out of sight. IsVisible=false would throttle it.
            controller.IsVisible = true;

            // Minor (b): a raw CoreWebView2Controller has no Focusable property.
            // The shell never calls MoveFocus on a prewarm controller and this
            // offscreen child is clipped by the browser surface, so Tab traversal
            // and keyboard focus cannot land on the prewarmed page.

            // Review round 1 / Important 1: register the session immediately after
            // controller creation and before the next await. Window_Closing may run
            // during monitor install / script registration; from this point Dispose
            // always finds the controller in _sessions and releases it instead of
            // orphaning the renderer. The continuation re-checks the lifetime token
            // after every await so it can never re-register after Dispose cleared.
            var session = new PrewarmSession(handle, tabId, targetTime, controller)
            {
                ExpectedState = expectedState,
            };
            _sessions[handle] = session;
            controller = null; // ownership moved to the tracked session

            var core = session.Controller.CoreWebView2
                ?? throw new InvalidOperationException("预热 WebView 未初始化 CoreWebView2。");
            // Task 12: the prewarm controller is created outside TabManager, so
            // install the request blocker here before the target navigation (the
            // adoption seam re-checks it defensively).
            _tabs.EnsureRequestBlocker(core, tabId);
            monitor = new MonitorScript(core);
            session.Monitor = monitor;
            await monitor.InstallAsync();
            linked.Token.ThrowIfCancellationRequested();

            // Minor (a): mute/force-play the main video before the real navigation
            // so the prewarm window cannot play audio over the old page.
            await core.AddScriptToExecuteOnDocumentCreatedAsync(PrewarmMuteScript);
            linked.Token.ThrowIfCancellationRequested();

            var targetUrl = AppendTimeParameter(url, (long)targetTime);
            Log($"prewarm {handle[..8]} navigate {targetUrl}");
            core.Navigate(targetUrl);
            return handle;
        }
        catch (Exception ex)
        {
            // If Dispose raced one of the awaits it already removed and released the
            // session; the local monitor/controller references cover the
            // pre-registration window and a monitor whose InstallAsync completed
            // after that Dispose.
            if (_sessions.Remove(handle, out var registered))
            {
                DisposeSession(registered, disposeNew: true, disposeOld: false);
            }
            else
            {
                DisposePrewarmParts(monitor, controller);
            }

            ClearRestart(tabId);
            Log($"prewarm {handle[..8]} failed: {ex.GetType().Name}: {ex.Message}");
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<bool> WaitReadyAsync(string handle, double targetTime, TimeSpan timeout)
    {
        if (_disposed || !_sessions.TryGetValue(handle, out var session))
        {
            return false;
        }

        var stopwatch = Stopwatch.StartNew();
        var seekAttempted = false;
        DateTimeOffset? readySince = null;
        var lastDescription = "尚未收到主视频状态";

        while (stopwatch.Elapsed < timeout)
        {
            _lifetime.Token.ThrowIfCancellationRequested();

            var monitor = session.Monitor;
            if (monitor is null)
            {
                return false;
            }

            var state = monitor.LatestState;
            if (state is not null)
            {
                var ready = monitor.LatestReadyState >= ReadyStateHaveFutureData;
                var bufferedAhead = monitor.LatestBufferedEnd - targetTime;
                lastDescription =
                    $"readyState={monitor.LatestReadyState}, currentTime={Format(state.CurrentTime)}, "
                    + $"target={Format(targetTime)}, bufferedAhead={Format(bufferedAhead)}";

                if (ready && bufferedAhead >= RequiredBufferedSeconds)
                {
                    readySince ??= DateTimeOffset.UtcNow;
                    if (Math.Abs(state.CurrentTime - targetTime) <= ProgressToleranceSeconds)
                    {
                        session.Path = seekAttempted ? HotRestartPath.ScriptSeek : HotRestartPath.UrlTimestamp;
                        Log($"ready via {session.Path}: {lastDescription}");
                        return true;
                    }

                    // The page is ready but at the wrong position. Give the site a
                    // grace period to apply ?t= on its own, then seek explicitly.
                    if (!seekAttempted && DateTimeOffset.UtcNow - readySince.Value >= UrlTimestampGrace)
                    {
                        Log($"?t= 未生效（{lastDescription}），改用加载后脚本 seek");
                        seekAttempted = true;
                        var core = session.Controller.CoreWebView2;
                        if (core is not null)
                        {
                            var result = await core.ExecuteScriptAsync(BuildSeekScript(targetTime));
                            Log($"script seek -> {result}");
                        }
                    }
                }
            }

            await Task.Delay(PollInterval);
        }

        Log($"wait ready timeout {Format(timeout.TotalSeconds)}s: {lastDescription}");
        return false;
    }

    /// <inheritdoc />
    public async Task SwapAsync(string oldTabId, string newHandle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(oldTabId);
        ThrowIfDisposed();

        if (!_sessions.TryGetValue(newHandle, out var session))
        {
            throw new InvalidOperationException($"Unknown prewarm handle '{newHandle}'.");
        }

        if (session.Swapped)
        {
            throw new InvalidOperationException($"Prewarm handle '{newHandle}' was already swapped in.");
        }

        session.OldTabId ??= oldTabId;
        try
        {
            var oldController = _tabs.GetController(oldTabId);
            var oldMonitor = _tabs.GetMonitor(oldTabId);
            if (oldController is null || oldMonitor is null)
            {
                throw new InvalidOperationException($"Tab '{oldTabId}' has no live controller to swap out.");
            }

            var core = session.Controller.CoreWebView2
                ?? throw new InvalidOperationException("预热 WebView 未初始化 CoreWebView2。");
            var monitor = session.Monitor
                ?? throw new InvalidOperationException("预热 monitor 尚未安装完成。");

            var focusInBrowser = IsKeyboardFocusInsideBrowser();
            session.OldController = oldController;
            session.OldMonitor = oldMonitor;

            // Restore while the new controller is still offscreen: rate/volume/
            // muted/paused/fullscreen are all in place before the user sees it.
            var restoreDetail = await RestorePlaybackAsync(core, session.ExpectedState);
            Log($"swap restore: {restoreDetail}");

            oldController.IsVisible = false;
            _tabs.AdoptController(oldTabId, session.Controller, monitor, moveFocus: focusInBrowser);

            session.Swapped = true;
            session.SwappedAt = DateTimeOffset.UtcNow;
            session.SwapPosition = monitor.LatestState?.CurrentTime ?? session.TargetTime;

            // Release the old renderer last; a failed close leaves it available for
            // a rollback and is logged instead of blanking the tab.
            if (TryCloseController(oldController))
            {
                session.OldDisposed = true;
                session.OldController = null;
                DisposeMonitor(oldMonitor);
                session.OldMonitor = null;
            }
            else
            {
                Log($"old controller close failed; rollback stays available for tab {oldTabId}");
            }

            Log($"swapped tab {oldTabId} via {session.Path}");
        }
        finally
        {
            // The swap is the end of the demotion-exemption window.
            ClearRestart(oldTabId);
        }
    }

    /// <inheritdoc />
    public async Task<bool> VerifyAsync(string handle, PlayerState expected, TimeSpan window)
    {
        if (_disposed
            || !_sessions.TryGetValue(handle, out var session)
            || !session.Swapped
            || session.Monitor is null)
        {
            return false;
        }

        var monitor = session.Monitor;
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < window)
        {
            _lifetime.Token.ThrowIfCancellationRequested();

            var state = monitor.LatestState;
            if (state is not null)
            {
                var elapsed = (DateTimeOffset.UtcNow - session.SwappedAt).TotalSeconds;
                var expectedPosition = session.SwapPosition
                    + (expected.Paused ? 0d : elapsed * expected.PlaybackRate);
                var positionOk = Math.Abs(state.CurrentTime - expectedPosition) <= ProgressToleranceSeconds;
                var playStateOk = expected.Paused ? state.Paused : !state.Paused;
                if (positionOk && playStateOk)
                {
                    FinalizeSuccess(session);
                    Log(
                        $"verified handle {handle[..8]}: paused={state.Paused} "
                        + $"currentTime={Format(state.CurrentTime)} expected={Format(expectedPosition)}");
                    return true;
                }
            }

            await Task.Delay(PollInterval);
        }

        Log($"verify failed for handle {handle[..8]}");
        return false;
    }

    /// <inheritdoc />
    public Task RollbackAsync(string oldTabId, string newHandle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(oldTabId);

        if (_disposed || !_sessions.TryGetValue(newHandle, out var session))
        {
            throw new InvalidOperationException($"Unknown prewarm handle '{newHandle}'.");
        }

        try
        {
            var adopted = ReferenceEquals(_tabs.GetController(oldTabId), session.Controller);
            if (!session.Swapped && !adopted)
            {
                // The swap never happened. The old controller may already have been
                // hidden by a partially executed swap, so bring it back before
                // releasing the replacement.
                _sessions.Remove(newHandle);
                if (session.OldController is not null)
                {
                    session.OldController.IsVisible = true;
                }

                DisposeSession(session, disposeNew: true, disposeOld: false);
                return Task.CompletedTask;
            }

            if (session.OldDisposed || session.OldController is null || session.OldMonitor is null)
            {
                // The pinned interface has no "old alive" query; throwing is the
                // documented way to tell the orchestrator to cold restart.
                throw new InvalidOperationException("Previous instance is already released; rollback is impossible.");
            }

            if (adopted)
            {
                session.Controller.IsVisible = false;
                _tabs.AdoptController(oldTabId, session.OldController, session.OldMonitor);
            }
            else
            {
                // Swap hid the old controller but did not get as far as adopting the
                // replacement: re-show the old instance in place.
                session.OldController.IsVisible = true;
            }

            session.OldController = null;
            session.OldMonitor = null;
            session.Swapped = false;
            _sessions.Remove(newHandle);
            DisposeSession(session, disposeNew: true, disposeOld: false);
            Log($"rolled back tab {oldTabId}");
            return Task.CompletedTask;
        }
        finally
        {
            ClearRestart(oldTabId);
        }
    }

    /// <inheritdoc />
    public async Task ColdRestartAsync(string tabId, PlayerState state)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);
        ArgumentNullException.ThrowIfNull(state);
        ThrowIfDisposed();

        try
        {
            // Any handle still tracked for this tab belongs to the failed attempt.
            // Ownership rule: a swapped session's controller/monitor were handed to
            // TabManager by AdoptController and are released by DiscardTab below;
            // only its old-instance leftovers are still ours. An un-swapped session
            // is a service-owned prewarm, so release its controller/monitor (its
            // old-instance reference, if any, is the tab's controller).
            foreach (var pair in _sessions.ToArray())
            {
                if (!string.Equals(pair.Value.OldTabId, tabId, StringComparison.Ordinal))
                {
                    continue;
                }

                _sessions.Remove(pair.Key);
                DisposeSession(
                    pair.Value,
                    disposeNew: !pair.Value.Swapped,
                    disposeOld: pair.Value.Swapped);
            }

            // Capture the live offset before the controller is discarded. A
            // failed/timed-out capture restores scroll to 0 instead of blocking
            // the cold restart.
            var scrollY = 0;
            if (_tabs.GetCore(tabId) is { } core)
            {
                scrollY = await ScrollCapture.CaptureAsync(core, ColdScrollCaptureTimeout, Log) ?? 0;
            }

            if (_tabs.GetController(tabId) is not null
                && !_tabs.DiscardTab(tabId, allowActive: true))
            {
                throw new InvalidOperationException($"Tab '{tabId}' could not release its controller.");
            }

            if (!await _tabs.RebuildTabAsync(tabId, scrollY))
            {
                throw new InvalidOperationException($"Tab '{tabId}' could not be rebuilt.");
            }

            await RestoreColdPlaybackAsync(tabId, state);
            Log($"cold restarted tab {tabId} at {Format(state.CurrentTime)}s");
        }
        finally
        {
            ClearRestart(tabId);
        }
    }

    /// <inheritdoc />
    public Task DisposeHandleAsync(string handle)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            return Task.CompletedTask;
        }

        // Release even after Dispose: the tracking table is the service's ownership
        // record, and a late/orphaned handle must never be silently left open.
        if (!_sessions.Remove(handle, out var session))
        {
            return Task.CompletedTask;
        }

        try
        {
            if (session.Swapped)
            {
                // Ownership of the replacement controller moved to TabManager; only
                // leftovers from the old instance are still the service's.
                DisposeLeftoverOld(session);
            }
            else
            {
                DisposeSession(session, disposeNew: true, disposeOld: false);
            }
        }
        finally
        {
            ClearRestart(session.OldTabId);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Broadcasts the current theme's native host background to every tracked
    /// prewarm and swapped-out controller, so a theme switched while a hot
    /// restart is in flight (or while a swapped controller is still awaiting
    /// verification/rollback) cannot later flash white. Called by the shell when
    /// <see cref="ThemeManager.Changed"/> fires; a disposed service owns nothing
    /// and is a no-op.
    /// </summary>
    public void ApplyThemeToPrewarm()
    {
        if (_disposed)
        {
            return;
        }

        foreach (var session in _sessions.Values)
        {
            ApplyHostBackground(session.Controller);
            ApplyHostBackground(session.OldController);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already cancelled.
        }

        foreach (var session in _sessions.Values.ToArray())
        {
            // Same ownership rule as the cold path: only prewarms still owned by the
            // service are closed here; a swapped controller belongs to TabManager
            // (which Window_Closing disposes immediately after this service).
            DisposeSession(
                session,
                disposeNew: !session.Swapped,
                disposeOld: session.Swapped);
        }

        _sessions.Clear();
        _restartingTabs.Clear();
        _pendingCaptureTabId = null;
        _pendingCaptureState = null;
    }

    // ---- WebView2 helpers ------------------------------------------------

    /// <summary>
    /// Appends the time parameter to the captured page URL, preserving an existing
    /// query string and any fragment. Bilibili accepts <c>?t=&lt;seconds&gt;</c> on
    /// video pages (M0-3 proved it takes effect there).
    /// </summary>
    internal static string AppendTimeParameter(string url, long seconds)
    {
        var fragmentIndex = url.IndexOf('#');
        var fragment = fragmentIndex >= 0 ? url[fragmentIndex..] : string.Empty;
        var baseUrl = fragmentIndex >= 0 ? url[..fragmentIndex] : url;
        var separator = baseUrl.Contains('?') ? "&" : "?";
        return $"{baseUrl}{separator}t={seconds.ToString(CultureInfo.InvariantCulture)}{fragment}";
    }

    private async Task<string> RestorePlaybackAsync(CoreWebView2 core, PlayerState state)
    {
        try
        {
            var result = await core.ExecuteScriptAsync(BuildRestoreScript(state));
            return $"rate/volume/paused/fullscreen restore -> {result}";
        }
        catch (Exception ex)
        {
            // Losing playback settings is annoying but must not abandon an
            // already-visible new instance and blank the tab.
            return $"restore failed: {ex.GetType().Name}: {ex.Message}";
        }
    }

    /// <summary>
    /// Restores position and playback after a cold rebuild: wait (bounded) for the
    /// rebuilt page's main video to reach HAVE_FUTURE_DATA, seek to the captured
    /// position, then apply rate/volume/muted/paused/fullscreen.
    /// </summary>
    private async Task RestoreColdPlaybackAsync(string tabId, PlayerState state)
    {
        var monitor = _tabs.GetMonitor(tabId);
        if (monitor is null)
        {
            Log($"cold restore for tab {tabId} skipped: no monitor");
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < ColdReadyTimeout)
        {
            _lifetime.Token.ThrowIfCancellationRequested();
            if (monitor.LatestState is not null && monitor.LatestReadyState >= ReadyStateHaveFutureData)
            {
                break;
            }

            await Task.Delay(PollInterval);
        }

        var core = _tabs.GetCore(tabId);
        if (core is null)
        {
            Log($"cold restore for tab {tabId} skipped: no core");
            return;
        }

        var current = monitor.LatestState?.CurrentTime ?? 0d;
        if (Math.Abs(current - state.CurrentTime) > ProgressToleranceSeconds)
        {
            try
            {
                var seekResult = await core.ExecuteScriptAsync(BuildSeekScript(state.CurrentTime));
                Log($"cold seek to {Format(state.CurrentTime)}s -> {seekResult}");
            }
            catch (Exception ex)
            {
                Log($"cold seek failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        var detail = await RestorePlaybackAsync(core, state);
        Log($"cold restore: {detail}");
    }

    private static string BuildSeekScript(double targetSeconds)
    {
        var seconds = targetSeconds.ToString("R", CultureInfo.InvariantCulture);
        return $$"""
            (() => {
                try {
                    if (!window.__skiff || typeof window.__skiff.seek !== 'function') {
                        return 'no-monitor';
                    }
                    return window.__skiff.seek({{seconds}});
                } catch (e) {
                    return 'error';
                }
            })()
            """;
    }

    /// <summary>
    /// Builds the swap/cold restore script: clears the prewarm mute, restores
    /// rate/volume/muted/paused on the new instance, then makes a best-effort
    /// attempt to restore the SITE PLAYER's fullscreen state. The captured
    /// <see cref="PlayerState.Fullscreen"/> flag is unchanged; restore itself is
    /// best effort because the Fullscreen API refuses a request without user
    /// activation — see the comments in the script and the Task 14 residual
    /// limitation note in the report.
    /// </summary>
    private static string BuildRestoreScript(PlayerState state)
    {
        var rate = state.PlaybackRate.ToString("R", CultureInfo.InvariantCulture);
        var volume = state.Volume.ToString("R", CultureInfo.InvariantCulture);
        var muted = state.Muted ? "true" : "false";
        var paused = state.Paused ? "true" : "false";
        var fullscreen = state.Fullscreen ? "true" : "false";
        return $$"""
            (() => {
                try {
                    // Minor (a): stop the prewarm mute loop before restoring audio state.
                    window.__skiffPrewarmMute = false;
                    const video = (window.__skiff && typeof window.__skiff.mainVideo === 'function')
                        ? window.__skiff.mainVideo()
                        : document.querySelector('video');
                    if (!video) {
                        return 'no-video';
                    }
                    video.playbackRate = {{rate}};
                    video.volume = {{volume}};
                    video.muted = {{muted}};
                    if ({{paused}}) {
                        video.pause();
                    } else {
                        const playing = video.play();
                        if (playing && typeof playing.catch === 'function') { playing.catch(() => {}); }
                    }
                    if ({{fullscreen}} && !document.fullscreenElement) {
                        // Restore the SITE PLAYER's own fullscreen mode, not
                        // whole-document fullscreen (a different mode that is
                        // refused without user activation and was swallowed).
                        // The bpx player's "web fullscreen" control is a page
                        // mode that a scripted click can restore; the native
                        // fullscreen control is tried next if present.
                        let restored = false;
                        try {
                            const candidates = [
                                document.querySelector('.bpx-player-ctrl-web'),
                                document.querySelector(
                                    '.bpx-player-ctrl-full, .bpx-player-ctrl-fullscreen, '
                                    + '.bilibili-player-video-btn-fullscreen')
                            ];
                            for (let i = 0; i < candidates.length; i++) {
                                const control = candidates[i];
                                if (!control || !control.isConnected) { continue; }
                                try {
                                    control.click();
                                    restored = true;
                                    break;
                                } catch (e) {
                                    // Try the next control.
                                }
                            }
                        } catch (e) {
                            // Controls may be absent on a non-Bilibili player.
                        }

                        if (!restored) {
                            // Generic fallback: requestFullscreen needs a user
                            // activation, so arm a one-shot gesture handler and
                            // let the user's next click restore the player
                            // container instead of silently doing nothing.
                            // Residual limitation (Task 14): a native Fullscreen
                            // API state cannot be restored programmatically.
                            try {
                                const container = video.closest(
                                    '.bpx-player-container, .bpx-player-video-area, .bili-player-video')
                                    || video;
                                const request = function () {
                                    try {
                                        const pending = container.requestFullscreen
                                            ? container.requestFullscreen()
                                            : null;
                                        if (pending && typeof pending.catch === 'function') {
                                            pending.catch(function () { });
                                        }
                                    } catch (e) { }
                                };
                                const onGesture = function () {
                                    document.removeEventListener('pointerdown', onGesture, true);
                                    request();
                                };
                                document.addEventListener('pointerdown', onGesture, {
                                    capture: true,
                                    once: true
                                });
                                window.setTimeout(function () {
                                    try {
                                        document.removeEventListener('pointerdown', onGesture, true);
                                    } catch (e) { }
                                }, 15000);
                            } catch (e) {
                                // Fullscreen is cosmetic; playback restore stands.
                            }
                        }
                    }
                    return 'ok';
                } catch (e) {
                    return 'error';
                }
            })()
            """;
    }

    /// <summary>
    /// True when the keyboard focus currently belongs to the browser area. Used to
    /// decide whether the swap should move focus into the replacement view: if the
    /// user was typing in the address bar, an automatic restart must not steal it.
    /// </summary>
    private bool IsKeyboardFocusInsideBrowser()
    {
        try
        {
            var hwnd = _tabs.Surface.BrowserHostHwnd;
            var focus = GetFocus();
            return hwnd != IntPtr.Zero && focus != IntPtr.Zero && IsChild(hwnd, focus);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void FinalizeSuccess(PrewarmSession session)
    {
        if (!session.OldDisposed)
        {
            DisposeLeftoverOld(session);
        }

        session.OldController = null;
        session.OldMonitor = null;
        _sessions.Remove(session.Handle);
    }

    private void DisposeLeftoverOld(PrewarmSession session)
    {
        if (session.OldController is not null && TryCloseController(session.OldController))
        {
            session.OldDisposed = true;
        }

        DisposeMonitor(session.OldMonitor);
        session.OldController = null;
        session.OldMonitor = null;
    }

    private void DisposeSession(PrewarmSession session, bool disposeNew, bool disposeOld)
    {
        if (disposeNew)
        {
            TryCloseController(session.Controller);
            DisposeMonitor(session.Monitor);
        }

        if (disposeOld)
        {
            DisposeLeftoverOld(session);
        }
    }

    private void DisposePrewarmParts(MonitorScript? monitor, CoreWebView2Controller? controller)
    {
        DisposeMonitor(monitor);
        TryCloseController(controller);
    }

    /// <summary>
    /// Sets <see cref="CoreWebView2Controller.DefaultBackgroundColor"/> to the
    /// current theme host background (WPF media colour → WebView2 drawing
    /// colour). Best effort: a controller closed concurrently must not fail a
    /// prewarm or a theme broadcast.
    /// </summary>
    private void ApplyHostBackground(CoreWebView2Controller? controller)
    {
        if (controller is null)
        {
            return;
        }

        try
        {
            var color = ThemeManager.HostBackgroundColor;
            controller.DefaultBackgroundColor =
                System.Drawing.Color.FromArgb(color.A, color.R, color.G, color.B);
        }
        catch (Exception ex)
        {
            Log($"host background update failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private bool TryCloseController(CoreWebView2Controller? controller)
    {
        if (controller is null)
        {
            return true;
        }

        try
        {
            controller.Close();
            return true;
        }
        catch (Exception ex)
        {
            // A controller that is already gone needs no cleanup.
            Log($"controller close failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private void DisposeMonitor(MonitorScript? monitor)
    {
        if (monitor is null)
        {
            return;
        }

        try
        {
            monitor.Dispose();
        }
        catch (Exception ex)
        {
            // Unsubscribing from a controller that is already gone is harmless.
            Log($"monitor dispose failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void ClearRestart(string? tabId)
    {
        if (tabId is not null)
        {
            _restartingTabs.Remove(tabId);
        }

        _pendingCaptureTabId = null;
        _pendingCaptureState = null;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private void Log(string message) => _log($"[restart {DateTime.Now:HH:mm:ss}] {message}");

    private static string Format(double value) => value.ToString("F1", CultureInfo.InvariantCulture);

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);

    /// <summary>One prewarmed replacement instance and its rollback bookkeeping.</summary>
    private sealed class PrewarmSession(
        string handle,
        string? oldTabId,
        double targetTime,
        CoreWebView2Controller controller)
    {
        public string Handle { get; } = handle;

        public string? OldTabId { get; set; } = oldTabId;

        /// <summary>Floor of the captured position; the anchor readiness/verify use.</summary>
        public double TargetTime { get; } = targetTime;

        public CoreWebView2Controller Controller { get; } = controller;

        /// <summary>
        /// Monitor installed on the prewarm. Null only between the provisional
        /// registration (immediately after controller creation) and the monitor
        /// installation; <see cref="Dispose"/> can therefore always find and release
        /// the controller even when closing races those awaits.
        /// </summary>
        public MonitorScript? Monitor { get; set; }

        /// <summary>Resume path that put the prewarm at the target.</summary>
        public HotRestartPath Path { get; set; } = HotRestartPath.None;

        public bool Swapped { get; set; }

        public DateTimeOffset SwappedAt { get; set; }

        /// <summary>New-instance position when the swap completed; verify extrapolates from it.</summary>
        public double SwapPosition { get; set; }

        public CoreWebView2Controller? OldController { get; set; }

        public MonitorScript? OldMonitor { get; set; }

        public bool OldDisposed { get; set; }

        /// <summary>
        /// Captured state, used by the swap to restore rate/volume/muted/paused/
        /// fullscreen. Assigned by <see cref="SwapAsync"/> from the orchestrator's
        /// expected state is not available through the pinned signature, so it is
        /// filled at capture time by <see cref="CaptureAsync"/> instead.
        /// </summary>
        public PlayerState ExpectedState { get; set; } = null!;
    }
}
