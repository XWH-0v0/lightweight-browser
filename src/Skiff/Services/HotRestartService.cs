using System.Diagnostics;
using System.Globalization;
using Microsoft.Web.WebView2.Core;
using Skiff.Core.Player;
using DrawingRectangle = System.Drawing.Rectangle;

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
/// <param name="Succeeded">True when the new controller is live and the old one was released.</param>
/// <param name="Path">Resume mechanism used to reach the captured position.</param>
/// <param name="Elapsed">Wall time from request to completed swap.</param>
/// <param name="Detail">Human-readable readiness/restore numbers for the status bar and validation log.</param>
/// <param name="Controller">The new controller on success; <c>null</c> on abort.</param>
/// <param name="Monitor">The monitor attached to <paramref name="Controller"/> on success; <c>null</c> on abort.</param>
public sealed record HotRestartResult(
    bool Succeeded,
    HotRestartPath Path,
    TimeSpan Elapsed,
    string Detail,
    CoreWebView2Controller? Controller,
    MonitorScript? Monitor);

/// <summary>
/// M0-3 prototype of prewarm hot restart, adapted to Task 8's per-tab raw
/// <see cref="CoreWebView2Controller"/> hosting (the WPF control was dropped so
/// the shell can expose the real controller to the lifecycle engine).
///
/// Prewarm visibility: the replacement controller is created in the same
/// browser-area HWND, <c>IsVisible = true</c> and sized to the tab area, but
/// positioned far outside the parent window with a negative Bounds X. Windows
/// clips child HWNDs to their parent, so the user never sees it, while the page
/// is a normal, visible page that the site loads like a real tab (the hidden-page
/// throttling that broke the first prototype does not apply to a visible window).
///
/// Flow: capture the latest <see cref="PlayerState"/> from the active monitor →
/// create the prewarmed controller → navigate to <c>Url + "?t=" + floor(currentTime)</c>
/// → wait for readyState ≥ 3 and |currentTime − target| ≤ 2s (30s cap) → if the
/// site ignored <c>?t=</c>, seek with a page script and record which path was
/// used → make the new controller visible at the tab bounds and hide the old one
/// → restore playbackRate/volume/muted via script → dispose the old monitor and
/// controller. Disposing the old controller is the point: leaked renderers /
/// workers / JS heap / GPU resources die with it.
/// </summary>
public sealed class HotRestartService
{
    private const int ReadyStateHaveFutureData = 3;
    private const double ProgressToleranceSeconds = 2.0;

    /// <summary>X position that parks the prewarmed window outside the parent's client area.</summary>
    private const int OffscreenLeft = -20000;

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
    /// Runs one hot restart on the active tab. Must be called on the UI thread:
    /// WebView2 controllers are UI-thread affine, and the awaits deliberately keep
    /// the UI SynchronizationContext. On success the caller must hand the returned
    /// controller/monitor to <see cref="TabManager.AdoptController"/>; the old
    /// controller is already closed.
    /// </summary>
    public async Task<HotRestartResult> RestartAsync(
        CoreWebView2Controller activeController,
        MonitorScript activeMonitor,
        BrowserSurface surface,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(activeController);
        ArgumentNullException.ThrowIfNull(activeMonitor);
        ArgumentNullException.ThrowIfNull(surface);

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

        var width = (int)Math.Round(Math.Max(1.0, surface.ActualWidth), MidpointRounding.AwayFromZero);
        var height = (int)Math.Round(Math.Max(1.0, surface.ActualHeight), MidpointRounding.AwayFromZero);
        var scale = surface.RasterizationScale;

        CoreWebView2Controller? prewarm = null;
        MonitorScript? prewarmMonitor = null;
        var prewarmDisposed = false;

        try
        {
            prewarm = await _environment.CreateCoreWebView2ControllerAsync(surface.BrowserHostHwnd);
            prewarm.BoundsMode = CoreWebView2BoundsMode.UseRasterizationScale;
            prewarm.RasterizationScale = scale;
            PlaceController(prewarm, OffscreenLeft, width, height);
            prewarm.IsVisible = true;

            var prewarmCore = prewarm.CoreWebView2
                ?? throw new InvalidOperationException("预热 WebView 未初始化 CoreWebView2。");
            prewarmMonitor = new MonitorScript(prewarmCore);
            await prewarmMonitor.InstallAsync();

            var url = AppendTimeParameter(state.Url, (long)targetTime);
            Log($"prewarm navigate {url}");
            prewarmCore.Navigate(url);

            var readiness = await WaitForReadyAsync(prewarmCore, prewarmMonitor, targetTime, stopwatch, cancellationToken);
            if (!readiness.Succeeded)
            {
                DisposePrewarm(prewarm, prewarmMonitor);
                prewarmDisposed = true;
                return Fail(stopwatch, readiness.Detail);
            }

            Log($"ready via {readiness.Path}: {readiness.Detail}");

            // Swap only after the new instance can play: move the prewarmed
            // controller into the visible tab area and hide the old one in the
            // same synchronous step, so the user never sees the loading page.
            activeController.IsVisible = false;
            prewarm.BoundsMode = CoreWebView2BoundsMode.UseRasterizationScale;
            prewarm.RasterizationScale = scale;
            PlaceController(prewarm, 0, width, height);
            prewarm.IsVisible = true;

            var restoreDetail = await RestorePlaybackAsync(prewarmCore, state);

            // Release the old controller last, after the new one is already on
            // screen; a dispose failure is logged rather than blanking the tab.
            DisposeMonitor(activeMonitor);
            try
            {
                activeController.Close();
            }
            catch (Exception ex)
            {
                Log($"old controller close failed: {ex.GetType().Name}: {ex.Message}");
            }

            var detail = $"{readiness.Detail}; {restoreDetail}";
            Log($"completed in {Format(stopwatch.Elapsed.TotalSeconds)}s via {readiness.Path}: {detail}");
            return new HotRestartResult(true, readiness.Path, stopwatch.Elapsed, detail, prewarm, prewarmMonitor);
        }
        catch (OperationCanceledException)
        {
            if (!prewarmDisposed)
            {
                DisposePrewarm(prewarm, prewarmMonitor);
            }

            throw;
        }
        catch (Exception ex)
        {
            if (!prewarmDisposed)
            {
                DisposePrewarm(prewarm, prewarmMonitor);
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

    private static void PlaceController(CoreWebView2Controller controller, int x, int width, int height) =>
        controller.Bounds = new DrawingRectangle(x, 0, width, height);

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

    private void DisposePrewarm(CoreWebView2Controller? prewarm, MonitorScript? monitor)
    {
        DisposeMonitor(monitor);
        if (prewarm is null)
        {
            return;
        }

        try
        {
            prewarm.Close();
        }
        catch (Exception ex)
        {
            Log($"prewarm close failed: {ex.GetType().Name}: {ex.Message}");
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
            // Unsubscribing from a controller that is already gone is harmless;
            // the controller is closed next anyway.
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
