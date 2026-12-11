using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Skiff.Core.Player;

namespace Skiff.Services;

/// <summary>Resume mechanism that actually put the prewarmed video at the target position.</summary>
public enum HotRestartPath
{
    /// <summary>Restart aborted, so no resume path completed.</summary>
    None = 0,

    /// <summary>The site honored the <c>?t=</c> URL timestamp.</summary>
    UrlTimestamp,

    /// <summary>The site ignored <c>?t=</c>; the target was reached with a page script seek.</summary>
    ScriptSeek,
}

/// <summary>Outcome of one prototype hot restart.</summary>
/// <param name="Succeeded">True when the new view is live and the old one was released.</param>
/// <param name="Path">Resume mechanism used to reach the captured position.</param>
/// <param name="Elapsed">Wall time from request to completed swap.</param>
/// <param name="Detail">Human-readable readiness/restore numbers for the status bar and validation log.</param>
/// <param name="View">The new active view on success; <c>null</c> on abort.</param>
/// <param name="Monitor">The monitor attached to <paramref name="View"/> on success; <c>null</c> on abort.</param>
public sealed record HotRestartResult(
    bool Succeeded,
    HotRestartPath Path,
    TimeSpan Elapsed,
    string Detail,
    WebView2? View,
    MonitorScript? Monitor);

/// <summary>
/// M0-3 prototype of prewarm hot restart for the single tab.
///
/// Hosting choice: the prototype prewarms a second WPF <see cref="WebView2"/>
/// control in the same container instead of a raw <see cref="CoreWebView2Controller"/>.
/// That control still creates its controller from the one shared environment
/// (<see cref="CoreWebView2Environment"/>), gives us an HWND-backed surface WPF can
/// move/show/hide, and keeps Task 1's single-WPF-WebView2 wiring intact.
///
/// Prewarm visibility (real-machine fix, 2026-12-11): a <see cref="Visibility.Hidden"/>
/// WPF WebView2 never loads its page — the HwndHost-backed surface is not alive, so
/// the page stayed at readyState 0 and every restart aborted. The prewarmed view is
/// therefore kept <see cref="Visibility.Visible"/> and given the browser area's size,
/// but parked far outside the main window's client area with a negative margin.
/// Windows clips child HWNDs to their parent, so the user never sees it, while the
/// page is a normal, visible page that Bilibili loads like a real tab. The swap
/// moves the view into the browser area in the same synchronous step that hides the
/// old view.
///
/// Flow (brief Step 5): capture the latest <see cref="PlayerState"/> from the active
/// monitor → create the prewarmed view (visible to Chromium, offscreen to the user)
/// → navigate to <c>Url + "?t=" + floor(currentTime)</c> → wait for readyState ≥ 3
/// and |currentTime − target| ≤ 2s (30s cap) → if the site ignored <c>?t=</c>, seek
/// with a page script and record which path was used → move the new view into place
/// / hide the old one → restore playbackRate/volume/muted via script → dispose the
/// old controller. Disposing the old controller is the point: leaked
/// renderers/workers/JS heap/GPU resources die with it.
/// </summary>
public sealed class HotRestartService
{
    private const int ReadyStateHaveFutureData = 3;
    private const double ProgressToleranceSeconds = 2.0;

    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// How long a ready-but-wrong-position page may settle before the probe decides
    /// <c>?t=</c> was not honored and falls back to a script seek. Sites may apply
    /// the timestamp asynchronously after the player becomes ready.
    /// </summary>
    private static readonly TimeSpan UrlTimestampGrace = TimeSpan.FromSeconds(2);

    private readonly CoreWebView2Environment _environment;
    private readonly Action<string> _log;

    public HotRestartService(CoreWebView2Environment environment, Action<string>? log = null)
    {
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _log = log ?? (_ => { });
    }

    /// <summary>
    /// Runs one hot restart. Must be called on the UI thread: WebView2 controllers
    /// and WPF controls are UI-thread affine, and the awaits deliberately keep the
    /// UI SynchronizationContext.
    /// </summary>
    public async Task<HotRestartResult> RestartAsync(
        WebView2 activeView,
        MonitorScript activeMonitor,
        Panel container,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(activeView);
        ArgumentNullException.ThrowIfNull(activeMonitor);
        ArgumentNullException.ThrowIfNull(container);

        var stopwatch = Stopwatch.StartNew();
        var state = activeMonitor.LatestState;
        if (state is null)
        {
            return Fail(stopwatch, "当前页面没有可捕获的主视频状态（无主视频或探针尚未上报）");
        }

        var targetTime = Math.Floor(state.CurrentTime);
        Log(
            $"captured url={state.Url} currentTime={Format(state.CurrentTime)}s target={Format(targetTime)}s "
            + $"rate={Format(state.PlaybackRate)} volume={Format(state.Volume)} part={state.PartIndex}");

        // Keep the prewarm view Visible: a hidden WPF WebView2 never loads its
        // page (real-machine finding, 2026-12-11). Give it the browser area's
        // size so the site sees a normal viewport, but park it outside the
        // window's client area — Windows clips child HWNDs to the parent, so the
        // user never sees it and the old page keeps rendering on top.
        var prewarmWidth = container.ActualWidth > 0 ? container.ActualWidth : 960;
        var prewarmHeight = container.ActualHeight > 0 ? container.ActualHeight : 540;
        var prewarmView = new WebView2
        {
            Width = prewarmWidth,
            Height = prewarmHeight,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(-20000, 0, 0, 0),
        };
        container.Children.Add(prewarmView);

        // Force the arrange pass now: it gives the WPF control its HWND before
        // WebView2 controller creation, and the controller then gets real bounds.
        prewarmView.UpdateLayout();

        var prewarmDisposed = false;
        MonitorScript? prewarmMonitor = null;

        try
        {
            await prewarmView.EnsureCoreWebView2Async(_environment);
            var core = prewarmView.CoreWebView2
                ?? throw new InvalidOperationException("预热 WebView 未初始化 CoreWebView2。");

            prewarmMonitor = new MonitorScript(core);
            await prewarmMonitor.InstallAsync();

            var url = AppendTimeParameter(state.Url, (long)targetTime);
            Log($"prewarm navigate {url}");
            core.Navigate(url);

            var readiness = await WaitForReadyAsync(core, prewarmMonitor, targetTime, stopwatch, cancellationToken);
            if (!readiness.Succeeded)
            {
                DisposeMonitor(prewarmMonitor);
                DisposeView(container, prewarmView);
                prewarmDisposed = true;
                return Fail(stopwatch, readiness.Detail);
            }

            Log($"ready via {readiness.Path}: {readiness.Detail}");

            // Swap only after the new instance can play. The prewarmed view is
            // already Visible but parked outside the window; move it into the
            // browser area in the same synchronous step that hides the old view,
            // so the user never sees the loading page or a blank frame.
            activeView.Visibility = Visibility.Hidden;
            prewarmView.Margin = new Thickness(0);
            prewarmView.Width = double.NaN;
            prewarmView.Height = double.NaN;
            prewarmView.HorizontalAlignment = HorizontalAlignment.Stretch;
            prewarmView.VerticalAlignment = VerticalAlignment.Stretch;
            prewarmView.UpdateLayout();

            var restoreDetail = await RestorePlaybackAsync(core, state);

            // Release the old controller last, after the new view is already on
            // screen; a dispose failure is logged rather than blanking the tab.
            DisposeMonitor(activeMonitor);
            try
            {
                DisposeView(container, activeView);
            }
            catch (Exception ex)
            {
                Log($"old view dispose failed: {ex.GetType().Name}: {ex.Message}");
            }

            var detail = $"{readiness.Detail}; {restoreDetail}";
            Log($"completed in {Format(stopwatch.Elapsed.TotalSeconds)}s via {readiness.Path}: {detail}");
            return new HotRestartResult(true, readiness.Path, stopwatch.Elapsed, detail, prewarmView, prewarmMonitor);
        }
        catch (OperationCanceledException)
        {
            DisposeMonitor(prewarmMonitor);
            if (!prewarmDisposed)
            {
                DisposeView(container, prewarmView);
            }

            throw;
        }
        catch (Exception ex)
        {
            DisposeMonitor(prewarmMonitor);
            if (!prewarmDisposed)
            {
                DisposeView(container, prewarmView);
            }

            return Fail(stopwatch, $"预热失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Appends the time parameter to the captured page URL, preserving an existing
    /// query string and any fragment. Bilibili accepts <c>?t=&lt;seconds&gt;</c> on
    /// video pages; whether it actually honors it is what M0-3 must observe.
    /// </summary>
    internal static string AppendTimeParameter(string url, long seconds)
    {
        var fragmentIndex = url.IndexOf('#');
        var fragment = fragmentIndex >= 0 ? url[fragmentIndex..] : string.Empty;
        var baseUrl = fragmentIndex >= 0 ? url[..fragmentIndex] : url;
        var separator = baseUrl.Contains('?') ? "&" : "?";
        return $"{baseUrl}{separator}t={seconds.ToString(CultureInfo.InvariantCulture)}{fragment}";
    }

    private async Task<ReadyOutcome> WaitForReadyAsync(
        CoreWebView2 core,
        MonitorScript monitor,
        double targetTime,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        var seekAttempted = false;
        DateTimeOffset? readySince = null;
        var lastDescription = "尚未收到主视频状态";

        while (stopwatch.Elapsed < ReadyTimeout)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var state = monitor.LatestState;
            if (state is not null)
            {
                lastDescription =
                    $"readyState={monitor.LatestReadyState}, currentTime={Format(state.CurrentTime)}, "
                    + $"target={Format(targetTime)}, buffered={Format(monitor.LatestBufferedEnd)}";

                if (monitor.LatestReadyState >= ReadyStateHaveFutureData)
                {
                    readySince ??= DateTimeOffset.UtcNow;
                    var delta = Math.Abs(state.CurrentTime - targetTime);
                    if (delta <= ProgressToleranceSeconds)
                    {
                        return new ReadyOutcome(
                            true,
                            seekAttempted ? HotRestartPath.ScriptSeek : HotRestartPath.UrlTimestamp,
                            lastDescription);
                    }

                    // The page is ready but at the wrong position. Give the site a
                    // grace period to apply ?t= on its own, then seek explicitly and
                    // remember that the URL path did not work.
                    if (!seekAttempted && DateTimeOffset.UtcNow - readySince.Value >= UrlTimestampGrace)
                    {
                        Log($"?t= 未生效（{lastDescription}），改用加载后脚本 seek");
                        seekAttempted = true;
                        var seekResult = await core.ExecuteScriptAsync(BuildSeekScript(targetTime));
                        Log($"script seek -> {seekResult}");
                    }
                }
            }

            await Task.Delay(PollInterval, cancellationToken);
        }

        return new ReadyOutcome(
            false,
            HotRestartPath.None,
            $"预热超时 {Format(ReadyTimeout.TotalSeconds)}s：{lastDescription}");
    }

    private async Task<string> RestorePlaybackAsync(CoreWebView2 core, PlayerState state)
    {
        try
        {
            var result = await core.ExecuteScriptAsync(BuildRestoreScript(state));
            return $"rate/volume restore -> {result}";
        }
        catch (Exception ex)
        {
            // Losing the site's rate/volume is annoying but must not abandon the
            // already-visible new instance and blank the tab.
            return $"rate/volume restore failed: {ex.GetType().Name}: {ex.Message}";
        }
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

    private static string BuildRestoreScript(PlayerState state)
    {
        var rate = state.PlaybackRate.ToString("R", CultureInfo.InvariantCulture);
        var volume = state.Volume.ToString("R", CultureInfo.InvariantCulture);
        var muted = state.Muted ? "true" : "false";
        return $$"""
            (() => {
                try {
                    const video = (window.__skiff && typeof window.__skiff.mainVideo === 'function')
                        ? window.__skiff.mainVideo()
                        : null;
                    if (!video) {
                        return 'no-video';
                    }
                    video.playbackRate = {{rate}};
                    video.volume = {{volume}};
                    video.muted = {{muted}};
                    return 'ok';
                } catch (e) {
                    return 'error';
                }
            })()
            """;
    }

    private static void DisposeView(Panel container, WebView2 view)
    {
        container.Children.Remove(view);
        view.Dispose();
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
            // Unsubscribing from a controller that is already gone is harmless;
            // the view is disposed next anyway.
            Log($"monitor dispose failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private HotRestartResult Fail(Stopwatch stopwatch, string detail)
    {
        Log($"aborted after {Format(stopwatch.Elapsed.TotalSeconds)}s: {detail}");
        return new HotRestartResult(false, HotRestartPath.None, stopwatch.Elapsed, detail, null, null);
    }

    private void Log(string message)
    {
        _log($"[restart {DateTime.Now:HH:mm:ss}] {message}");
    }

    private static string Format(double value) => value.ToString("F1", CultureInfo.InvariantCulture);

    private readonly record struct ReadyOutcome(bool Succeeded, HotRestartPath Path, string Detail);
}
