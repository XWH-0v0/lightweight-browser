using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Skiff.Core;
using Skiff.Core.Bookmarks;
using Skiff.Core.Diagnostics;
using Skiff.Core.Lifecycle;
using Skiff.Core.Memory;
using Skiff.Core.Restart;
using Skiff.Core.Session;
using Skiff.Core.Settings;
using Skiff.Core.Shell;
using Skiff.Services;
using Skiff.Views;

namespace Skiff;

/// <summary>
/// Multi-tab browser shell: tab strip, address bar, bookmark bar, the bottom
/// status bar (memory sampling + hot-restart progress) and the M0-3 prototype
/// hot-restart button. Web content is hosted by <see cref="BrowserSurface"/>, one
/// raw WebView2 controller per tab from the single shared environment.
/// </summary>
public partial class MainWindow : Window, IGovernanceHost
{
    private const string StartupUrl = "https://www.bilibili.com";
    private static readonly TimeSpan MemorySampleInterval = TimeSpan.FromSeconds(10);

    /// <summary>Coalesces the frequent TabsChanged bursts (redirects, SPA URL changes) into one write.</summary>
    private static readonly TimeSpan SessionSaveDelay = TimeSpan.FromSeconds(1);

    /// <summary>How many completed restart outcomes stay on the persistent line.</summary>
    private const int RestartHistoryLimit = 3;

    /// <summary>How long a normal user-facing bubble (bottom strip) stays visible.</summary>
    private static readonly TimeSpan BubbleNormalDuration = TimeSpan.FromSeconds(4);

    /// <summary>How long an error/restart-outcome bubble stays visible (spec: 错误 8s).</summary>
    private static readonly TimeSpan BubbleErrorDuration = TimeSpan.FromSeconds(8);

    /// <summary>Reason token used for a user-triggered restart.</summary>
    private const string RestartReasonManual = "manual";

    /// <summary>
    /// Upper bound for the per-tab scroll capture on a session save. A wedged or
    /// script-blocking page must not delay the debounced save/crash flush forever.
    /// </summary>
    private static readonly TimeSpan SessionScrollCaptureTimeout = TimeSpan.FromSeconds(2);

    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;
    private const int VkShift = 0x10;
    private const int VkEscape = 0x1B;
    private const int VkLeft = 0x25;
    private const int VkRight = 0x27;
    private const int VkD = 0x44;
    private const int VkF5 = 0x74;
    private const int VkF11 = 0x7A;
    private const int VkL = 0x4C;
    private const int VkT = 0x54;
    private const int VkW = 0x57;

    /// <summary>Frame map handed to the task-manager view before the first sample.</summary>
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<int>> EmptyFrameMap =
        new Dictionary<string, IReadOnlyList<int>>();

    /// <summary>Tab → main frame id handed to process accounting before the first tab is ready.</summary>
    private static readonly IReadOnlyDictionary<string, uint> EmptyMainFrameIds =
        new Dictionary<string, uint>();

    private readonly List<string> _restartHistory = new();
    private readonly DiagnosticsLog _diagnostics = new();
    private readonly ObservableCollection<TabItemViewModel> _tabItems = [];
    private readonly ObservableCollection<BookmarkItemViewModel> _bookmarkItems = [];
    private readonly List<Bookmark> _bookmarks = [];
    private readonly ScrollOffsetCache _scrollCache = new();

    /// <summary>
    /// Latest memory HUD summary (what the retired bottom status bar showed). The
    /// diagnostics window consumes it through a provider (Task 4); a failed sample
    /// only updates this string — the bottom bubble is for user-facing messages.
    /// </summary>
    private string _memorySummary = "内存采样：等待初始化…";

    /// <summary>
    /// Latest technical hot-restart progress line fed by
    /// <see cref="HotRestartService"/> (prewarm/navigate/wait-ready detail). It is
    /// surfaced by the diagnostics window only, never by the bubble.
    /// </summary>
    private string _latestRestartProgress = "";

    private CoreWebView2Environment? _environment;
    private IProcessAccounting? _processAccounting;
    private RequestBlocker? _requestBlocker;
    private IReadOnlyList<ProcessSample> _lastSamples = Array.Empty<ProcessSample>();
    private DispatcherTimer? _memoryTimer;
    private DispatcherTimer? _sessionSaveTimer;
    private DispatcherTimer? _bubbleTimer;
    private DispatcherTimer? _loadProgressTimer;
    private double _lastLoadWidth = -1;
    private double _lastLoadOpacity = -1;
    private bool _samplingMemory;
    private TabManager? _tabs;
    private LifecycleEngine? _lifecycle;
    private GovernanceController? _governance;
    private HotRestartService? _hotRestart;
    private DiagnosticsView? _diagnosticsWindow;
    private TaskManagerView? _taskManagerWindow;
    private SettingsView? _settingsWindow;
    private bool _restarting;
    private string? _renderedActiveTabId;
    private bool _closing;
    private bool _themeSubscribed;
    private bool _sessionSaving;
    private bool _sessionSavePending;
    private bool _windowFullscreen;
    private bool _contentFullscreen;
    private string? _contentFullscreenTabId;
    private bool _contentGeometryFull;
    private bool _contentMonitorCover;
    private bool _fsHookAttached;

    /// <summary>
    /// Attach the fullscreen window-pos hook as soon as the HWND source exists.
    /// The async init path runs after SourceInitialized may already have fired,
    /// so registering only on that event silently never attached the hook.
    /// </summary>
    private void EnsureFullscreenHook()
    {
        if (_fsHookAttached)
        {
            return;
        }

        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WndProc_ContentFullscreenCover);
            _fsHookAttached = true;
        }
    }
    private readonly FullScreenTrace? _fsTrace = FullScreenTrace.OpenFromEnvironment();
    private WindowState _contentRestoreState;
    private WindowStyle _contentRestoreStyle;
    private ResizeMode _contentRestoreResizeMode;
    private Rect _contentRestoreBounds;
    private WindowState _fullscreenRestoreState = WindowState.Normal;
    private WindowStyle _fullscreenRestoreStyle = WindowStyle.SingleBorderWindow;
    private ResizeMode _fullscreenRestoreResizeMode = ResizeMode.CanResize;

    public MainWindow()
    {
        InitializeComponent();
        AddressBar.Text = StartupUrl;
        TabStrip.ItemsSource = _tabItems;
        BookmarkBar.ItemsSource = _bookmarkItems;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        // The HWND exists by the time Loaded fires, so the caption can follow the
        // start-up theme immediately; later switches come through ThemeManager.
        WindowThemeHelper.Apply(this);
        if (!_themeSubscribed)
        {
            ThemeManager.Changed += ThemeManager_Changed;
            _themeSubscribed = true;
        }

        try
        {
            // The environment is created exactly once, so the MSE buffer caps
            // from settings.json must be known here; a settings edit that changes
            // them is surfaced as "restart required" in the settings view.
            var startupSettings = SkiffSettings.Load(SkiffPaths.SettingsPath);
            _environment = await WebView2Host.EnsureEnvironmentAsync(startupSettings);
            if (_closing)
            {
                return;
            }

            // Force the HwndHost's child window into existence before the first
            // controller is created; WebView2 controllers need their parent HWND.
            BrowserHost.UpdateLayout();
            if (BrowserHost.BrowserHostHwnd == IntPtr.Zero)
            {
                // HwndHost builds its window on the first realized layout pass;
                // give the loaded-priority queue one turn before failing.
                await Dispatcher.Yield(DispatcherPriority.Loaded);
                BrowserHost.UpdateLayout();
            }

            if (BrowserHost.BrowserHostHwnd == IntPtr.Zero)
            {
                throw new InvalidOperationException("浏览区域窗口尚未创建（HwndHost 未初始化）。");
            }

            _requestBlocker = new RequestBlocker(onBlocked: OnBlockedRequest);
            _tabs = new TabManager(BrowserHost, OnTabManagerLog, _requestBlocker);
            _tabs.TabsChanged += Tabs_TabsChanged;
            _tabs.FullScreenChanged += Tabs_FullScreenChanged;
            _tabs.LoadingChanged += (_, _) => UpdateLoadProgress();
            SourceInitialized += (_, _) => EnsureFullscreenHook();
            EnsureFullscreenHook();
            _loadProgressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            _loadProgressTimer.Tick += (_, _) => UpdateLoadProgress();
            _loadProgressTimer.Start();
            _tabs.AcceleratorKeyPressed += Tabs_AcceleratorKeyPressed;

            _sessionSaveTimer = new DispatcherTimer { Interval = SessionSaveDelay };
            _sessionSaveTimer.Tick += SessionSaveTimer_Tick;

            LoadBookmarks();
            RestoreSession();

            _processAccounting = new ProcessAccounting(
                _environment,
                () => _tabs?.MainFrameIds ?? EmptyMainFrameIds);
            _hotRestart = new HotRestartService(_environment, _tabs, ShowRestartStatus);

            // Lifecycle ticks on the same 10s timer as the memory sampler
            // (StartMemorySampling). It is created after session restore so the
            // first tick already sees every restored tab.
            _lifecycle = new LifecycleEngine(_tabs, OnLifecycleLog);

            // Badge refresh on each applied demotion, not only on the 10s tick.
            _lifecycle.StateChanged += RefreshTabBadges;

            // Same settings snapshot drives the live blocklist toggle (≤1 tick).
            _lifecycle.SettingsChanged += settings => _requestBlocker?.UpdateSettings(settings);
            _requestBlocker?.UpdateSettings(_lifecycle.Settings);

            // R6: the tab being hot-restarted must not be demoted (frozen/discarded)
            // before its prewarm has been swapped in.
            _lifecycle.IsPrewarmExempt = tabId => _hotRestart?.IsRestartExempt(tabId) == true;

            // The governance controller owns the per-tab watchdog history and the
            // restart-debounce timestamps; created after the lifecycle wiring so
            // every member it reads through IGovernanceHost is live.
            _governance = new GovernanceController(this);
            HotRestartButton.IsEnabled = true;
            UpdateThemeMenuChecks();
            StartMemorySampling();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"WebView2 初始化失败：{ex.Message}",
                "轻舟 Skiff",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    // ---- governance host (GovernanceController seam) --------------------

    /// <summary>
    /// The active tab's governance-relevant facts: the main video must be playing
    /// and the controller still live. <c>null</c> covers every "no active tab"
    /// state (startup, closing, all tabs gone).
    /// </summary>
    GovernanceTab? IGovernanceHost.ActiveTab
    {
        get
        {
            var tabs = _tabs;
            if (tabs?.ActiveTab is not { } active)
            {
                return null;
            }

            var state = tabs.GetMonitor(active.TabId)?.LatestState;
            return new GovernanceTab(
                active.TabId,
                VideoPlaying: state is not null && !state.Paused,
                ControllerReady: tabs.GetController(active.TabId) is not null);
        }
    }

    IReadOnlyList<string> IGovernanceHost.LiveTabIds =>
        _tabs?.Tabs.Select(tab => tab.TabId).ToArray() ?? Array.Empty<string>();

    SkiffSettings IGovernanceHost.Settings => _lifecycle?.Settings ?? SkiffSettings.Default;

    bool IGovernanceHost.IsRestarting => _restarting;

    bool IGovernanceHost.IsClosing => _closing;

    (long AvailableBytes, long LowThresholdBytes) IGovernanceHost.ReadSystemMemory() =>
        SystemMemory.Read();

    IReadOnlyDictionary<string, IReadOnlyList<int>> IGovernanceHost.FrameMap =>
        _processAccounting?.FrameMap ?? EmptyFrameMap;

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_closing)
        {
            return;
        }

        _closing = true;

        if (_themeSubscribed)
        {
            ThemeManager.Changed -= ThemeManager_Changed;
            _themeSubscribed = false;
        }

        // Cancel the in-flight restart and release any prewarm controller the
        // orchestrator has not adopted yet; otherwise its renderer would outlive
        // the window (the process exit is the only other backstop).
        _hotRestart?.CancelInflight();
        _sessionSaveTimer?.Stop();
        _memoryTimer?.Stop();
        _bubbleTimer?.Stop();
        _loadProgressTimer?.Stop();
        _lifecycle?.Dispose();

        // Persist the final tab list (including an empty one) and release every
        // controller so the shared WebView2 browser process can shut down.
        SaveSession();
        _hotRestart?.Dispose();
        _tabs?.Dispose();
        try
        {
            BrowserHost.Dispose();
        }
        catch (Exception ex)
        {
            // Host teardown is best effort; the window close continues regardless.
            Debug.WriteLine($"[shell] browser host dispose failed: {ex}");
        }
    }

    /// <summary>
    /// R19: the SDK recommends hiding the WebView while the window is minimized
    /// (Chromium then throttles work and can purge caches) and showing it again
    /// when restored. Only the active tab's controller is touched; hidden-tab
    /// visibility stays owned by <see cref="TabManager"/>.
    /// </summary>
    private void Window_StateChanged(object? sender, EventArgs e)
    {
        var tabs = _tabs;
        if (tabs?.ActiveTab is not { } active)
        {
            return;
        }

        var controller = tabs.GetController(active.TabId);
        if (controller is null)
        {
            return;
        }

        try
        {
            if (WindowState == WindowState.Minimized)
            {
                controller.IsVisible = false;
            }
            else if (WindowState is WindowState.Normal or WindowState.Maximized)
            {
                controller.IsVisible = true;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[shell] window state visibility update failed: {ex}");
        }
    }

    // ---- tab strip ------------------------------------------------------

    private void Tabs_TabsChanged()
    {
        // Content (element) fullscreen belongs to one tab and one live document.
        // Reconcile on every tab-list change: switching away exits it, a closed
        // / discarded / hot-restarted fullscreen tab restores the chrome, and
        // switching to a tab whose document is already fullscreen adopts it.
        if (_contentFullscreen)
        {
            var fsCore = _contentFullscreenTabId is { } fsTab ? _tabs?.GetCore(fsTab) : null;
            if (fsCore is null || !fsCore.ContainsFullScreenElement)
            {
                ExitContentFullscreen();
            }
            else if (_tabs?.ActiveTabId != _contentFullscreenTabId)
            {
                _ = fsCore.ExecuteScriptAsync("document.exitFullscreen()");
            }
        }
        else if (!_contentFullscreen && _tabs?.ActiveTabId is { } newActive
            && _tabs.GetCore(newActive)?.ContainsFullScreenElement == true)
        {
            EnterContentFullscreen(newActive);
        }

        RefreshTabStrip();
        ScheduleSessionSave();
        UpdateLoadProgress();
    }

    /// <summary>
    /// Paints the active tab's load progress frame from the pure Core model.
    /// Skips unchanged frames so the 30ms timer does not invalidate layout
    /// while idle; the reserved 3px row keeps the page from shifting.
    /// </summary>
    private void UpdateLoadProgress()
    {
        if (_closing || _tabs is null)
        {
            return;
        }

        var active = _tabs.ActiveTabId;
        var (started, completed) = active is null ? (null, null) : _tabs.GetLoadTimes(active);
        var snapshot = LoadProgressModel.Compute(started, completed, DateTimeOffset.UtcNow);
        var width = snapshot.Visible ? snapshot.Fraction * LoadProgressRow.ActualWidth : 0;

        if (Math.Abs(width - _lastLoadWidth) < 0.5 && Math.Abs(snapshot.Opacity - _lastLoadOpacity) < 0.01)
        {
            return;
        }

        _lastLoadWidth = width;
        _lastLoadOpacity = snapshot.Opacity;
        LoadProgressBar.Width = width;
        LoadProgressBar.Opacity = snapshot.Opacity;
    }

    /// <summary>
    /// Host adaptation for document (element) fullscreen: the runtime only
    /// grants requestFullscreen when the host subscribes to
    /// <c>ContainsFullScreenElementChanged</c>; without this the bilibili player
    /// silently fell back to 网页全屏. Entering hides the shell chrome and covers
    /// the whole monitor (taskbar included); leaving restores the exact prior
    /// window state and chrome.
    /// </summary>
    private void Tabs_FullScreenChanged(string tabId, bool contains)
    {
        _fsTrace?.Write("event", $"tab={tabId} contains={contains} active={_tabs?.ActiveTabId} contentFs={_contentFullscreen} winState={WindowState} style={WindowStyle}");
        if (_closing)
        {
            return;
        }

        if (contains && !_contentFullscreen && tabId == _tabs?.ActiveTabId)
        {
            EnterContentFullscreen(tabId);
        }
        else if (!contains && _contentFullscreen && tabId == _contentFullscreenTabId)
        {
            ExitContentFullscreen();
        }
    }

    private void EnterContentFullscreen(string tabId)
    {
        try
        {
            _contentRestoreState = WindowState;
            _contentRestoreStyle = WindowStyle;
            _contentRestoreResizeMode = ResizeMode;
            // RestoreBounds keeps the pre-maximize geometry; Left/Top/Width/Height
            // report the maximized work-area rect while maximized.
            _contentRestoreBounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;
            _contentFullscreen = true;
            _contentFullscreenTabId = tabId;
            _contentGeometryFull = false;
            _contentMonitorCover = false;
            _fsTrace?.Write("enter", $"tab={tabId} restoreState={_contentRestoreState} restoreStyle={_contentRestoreStyle} bounds={_contentRestoreBounds}");

            // Apply the chrome/window adaptation after the runtime's fullscreen
            // transition settles: resizing/re-styling the host window inside (or
            // immediately after) the ContainsFullScreenElementChanged callback
            // races the transition and the grant aborts (seen from maximized).
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                ApplyContentFullscreenGeometry();
            };
            timer.Start();

            // Safety net: from a maximized host the runtime can abort the grant
            // (WPF's async maximize layout overrides the parent resize mid
            // transition). If the document is not fullscreen shortly after
            // enter, restore the window instead of leaving chrome hidden.
            var guard = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            guard.Tick += (_, _) =>
            {
                guard.Stop();
                if (!_contentFullscreen || _closing)
                {
                    return;
                }

                var gTab = _contentFullscreenTabId;
                var core = gTab is not null ? _tabs?.GetCore(gTab) : null;
                _fsTrace?.Write("guard", $"tab={gTab} corePresent={core is not null} contains={core?.ContainsFullScreenElement} winState={WindowState}");
                if (core is null || !core.ContainsFullScreenElement)
                {
                    ExitContentFullscreen();
                    ShowShellStatus("全屏进入被运行时中止，已还原窗口状态。");
                }
            };
            guard.Start();
            Debug.WriteLine($"[shell] content fullscreen enter (tab {tabId})");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[shell] content fullscreen enter failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void ApplyContentFullscreenGeometry()
    {
        if (!_contentFullscreen || _closing)
        {
            return;
        }

        try
        {
            TabStripChrome.Visibility = Visibility.Collapsed;
            ToolbarChrome.Visibility = Visibility.Collapsed;
            BookmarkChrome.Visibility = Visibility.Collapsed;

            if (WindowState != WindowState.Normal)
            {
                // Maximized host: do NOT transition WindowState (WPF's async
                // restore cascade aborts the runtime's fullscreen transition).
                // Stay "maximized" internally, drop the non-client style, and let
                // the WM_WINDOWPOSCHANGING hook force the monitor rect (taskbar
                // included) on every window-pos change. Exit restores the style
                // and WPF re-asserts the work area by itself.
                _contentMonitorCover = true;
                _contentGeometryFull = false;
                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.NoResize;
                _fsTrace?.Write("geometry", $"branch=maximized-monitor-cover winState={WindowState}");
                UpdateLayout();
                return;
            }

            _contentGeometryFull = true;
            _contentMonitorCover = false;
            _fsTrace?.Write("geometry", $"branch=normal-full winState={WindowState}");

            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;

            // Cover the monitor including the taskbar: physical rect -> DIPs.
            var hwnd = new WindowInteropHelper(this).Handle;
            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            var info = new MonitorInfo { CbSize = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                Left = info.Monitor.Left / dpi.DpiScaleX;
                Top = info.Monitor.Top / dpi.DpiScaleY;
                Width = (info.Monitor.Right - info.Monitor.Left) / dpi.DpiScaleX;
                Height = (info.Monitor.Bottom - info.Monitor.Top) / dpi.DpiScaleY;
            }
            else
            {
                WindowState = WindowState.Maximized;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[shell] content fullscreen geometry failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void ExitContentFullscreen()
    {
        try
        {
            _fsTrace?.Write("exit", $"restoreState={_contentRestoreState} winState={WindowState} geometryFull={_contentGeometryFull} monitorCover={_contentMonitorCover}");
            TabStripChrome.Visibility = Visibility.Visible;
            ToolbarChrome.Visibility = Visibility.Visible;
            BookmarkChrome.Visibility = Visibility.Visible;

            if (_contentMonitorCover)
            {
                // Maximized-cover branch: WPF may have flipped its internal
                // WindowState to Normal while the hook forced the monitor rect
                // (external resize detection), so restore the captured state
                // explicitly; WPF then re-asserts the work-area geometry.
                _contentMonitorCover = false;
                WindowStyle = _contentRestoreStyle;
                ResizeMode = _contentRestoreResizeMode;
                if (_contentRestoreState != WindowState.Normal)
                {
                    WindowState = _contentRestoreState;
                }

                _contentFullscreen = false;
                _contentFullscreenTabId = null;
                Debug.WriteLine("[shell] content fullscreen exit (maximized monitor cover)");
                return;
            }

            if (!_contentGeometryFull)
            {
                if (_contentRestoreState != WindowState.Normal)
                {
                    WindowState = _contentRestoreState;
                }

                _contentFullscreen = false;
                _contentFullscreenTabId = null;
                Debug.WriteLine("[shell] content fullscreen exit (chrome-only)");
                return;
            }

            WindowState = WindowState.Normal;
            WindowStyle = _contentRestoreStyle;
            ResizeMode = _contentRestoreResizeMode;
            Left = _contentRestoreBounds.X;
            Top = _contentRestoreBounds.Y;
            Width = _contentRestoreBounds.Width;
            Height = _contentRestoreBounds.Height;
            if (_contentRestoreState == WindowState.Maximized)
            {
                WindowState = WindowState.Maximized;
            }

            _contentFullscreen = false;
            _contentFullscreenTabId = null;
            Debug.WriteLine("[shell] content fullscreen exit");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[shell] content fullscreen exit failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private const uint MonitorDefaultToNearest = 2;
    private const int WmWindowPosChanging = 0x0046;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos
    {
        public IntPtr Hwnd;
        public IntPtr HwndInsertAfter;
        public int X;
        public int Y;
        public int Cx;
        public int Cy;
        public uint Flags;
    }

    /// <summary>
    /// While a maximized host is in content fullscreen, force every proposed
    /// window rectangle to the full monitor rect (taskbar included). WPF keeps
    /// believing the window is maximized (no WindowState transition, so no async
    /// restore cascade aborting the runtime's fullscreen transition); on exit the
    /// override stops and WPF re-asserts the work area by itself.
    /// </summary>
    private IntPtr WndProc_ContentFullscreenCover(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmWindowPosChanging && _contentMonitorCover && !_closing)
        {
            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            var info = new MonitorInfo { CbSize = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                var pos = Marshal.PtrToStructure<WindowPos>(lParam);
                pos.X = info.Monitor.Left;
                pos.Y = info.Monitor.Top;
                pos.Cx = info.Monitor.Right - info.Monitor.Left;
                pos.Cy = info.Monitor.Bottom - info.Monitor.Top;
                pos.Flags &= ~(SwpNoSize | SwpNoMove);
                Marshal.StructureToPtr(pos, lParam, fDeleteOld: false);
            }
        }

        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int CbSize;
        public MonitorRect Monitor;
        public MonitorRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo info);

    /// <summary>
    /// Incremental tab-strip refresh: <see cref="TabStripDiff"/> reconciles the
    /// rendered rows with the tab list (Remove/Insert/Move only), surviving rows
    /// are updated in place through INotifyPropertyChanged, and the coarse
    /// per-tick facts go through <see cref="RefreshTabBadges"/>. The old
    /// Clear+rebuild regenerated every row container on every TabsChanged burst
    /// (SPA URL/title changes), which visibly janked the shell with many tabs.
    /// </summary>
    private void RefreshTabStrip()
    {
        if (_tabs is null)
        {
            return;
        }

        var activeId = _tabs.ActiveTabId;
        var activeChanged = !string.Equals(activeId, _renderedActiveTabId, StringComparison.Ordinal);

        var desired = _tabs.Tabs;
        var ops = TabStripDiff.Compute(
            _tabItems.Select(item => item.TabId).ToArray(),
            desired.Select(tab => tab.TabId).ToArray());
        foreach (var op in ops)
        {
            switch (op.Kind)
            {
                case TabStripOpKind.Remove:
                    var stale = _tabItems.FirstOrDefault(item => item.TabId == op.TabId);
                    if (stale is not null)
                    {
                        _tabItems.Remove(stale);
                    }

                    break;
                case TabStripOpKind.Insert:
                    var inserted = desired.First(tab => tab.TabId == op.TabId);
                    _tabItems.Insert(op.Index, CreateTabItem(inserted, activeId));
                    break;
                case TabStripOpKind.Move:
                    var from = -1;
                    for (var i = 0; i < _tabItems.Count; i++)
                    {
                        if (_tabItems[i].TabId == op.TabId)
                        {
                            from = i;
                            break;
                        }
                    }

                    if (from >= 0 && from != op.Index)
                    {
                        _tabItems.Move(from, op.Index);
                    }

                    break;
            }
        }

        // Surviving rows: update the record-backed facts in place. State,
        // tooltip and audibility are RefreshTabBadges' job (same INPC path).
        for (var i = 0; i < desired.Count && i < _tabItems.Count; i++)
        {
            var tab = desired[i];
            var item = _tabItems[i];
            item.Title = TitleForTab(tab);
            item.IsPinned = tab.IsPinned;
            item.IsActive = tab.TabId == activeId;
            item.IsTheaterCropped = tab.IsTheaterCropped;
        }

        RefreshTabBadges();

        _renderedActiveTabId = activeId;

        var active = _tabs.ActiveTab;
        if (active is null)
        {
            SetWindowTitle("轻舟 Skiff");
        }
        else
        {
            var activeTitle = _tabs.GetTitle(active.TabId);
            SetWindowTitle(string.IsNullOrWhiteSpace(activeTitle)
                ? "轻舟 Skiff"
                : $"{activeTitle} - 轻舟 Skiff");

            // Do not clobber what the user is typing; activation always refreshes.
            // The equality guard keeps a same-URL refresh from resetting the
            // caret/selection of an unfocused address bar.
            if ((activeChanged || !AddressBar.IsKeyboardFocusWithin)
                && !string.Equals(AddressBar.Text, active.Url, StringComparison.Ordinal))
            {
                AddressBar.Text = active.Url;
            }
        }

        UpdateNavButtons();
        UpdateStar();
    }

    private string TitleForTab(TabRecord tab)
    {
        var title = _tabs?.GetTitle(tab.TabId);
        return string.IsNullOrWhiteSpace(title) ? tab.Url : title;
    }

    private void SetWindowTitle(string title)
    {
        if (!string.Equals(Title, title, StringComparison.Ordinal))
        {
            Title = title;
        }
    }

    /// <summary>
    /// Builds one row view-model for a newly inserted tab (the only path that
    /// still constructs a container; surviving rows are never rebuilt).
    /// </summary>
    private TabItemViewModel CreateTabItem(TabRecord tab, string? activeId)
    {
        var state = _lifecycle?.GetState(tab.TabId) ?? TabLifecycleState.Active;
        return new TabItemViewModel(
            tab.TabId,
            TitleForTab(tab),
            tab.IsPinned,
            tab.TabId == activeId,
            tab.IsTheaterCropped,
            state,
            TabBadge.StateLabel(state),
            ResolveMemoryTooltip(tab.TabId),
            ResolveIsAudible(tab.TabId));
    }

    private void TabItem_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_restarting || sender is not FrameworkElement { Tag: string tabId })
        {
            return;
        }

        try
        {
            _tabs?.ActivateTab(tabId);
        }
        catch (ArgumentException)
        {
            // The tab was closed between the click and the dispatch.
        }
    }

    private void TabCloseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_restarting || sender is not FrameworkElement { Tag: string tabId })
        {
            return;
        }

        CloseTab(tabId);
    }

    /// <summary>
    /// Tab-id carried by the <c>Border</c> a tab <see cref="ContextMenu"/> was opened
    /// on: every entry of that menu is a top-level MenuItem, so its logical parent is
    /// the ContextMenu and the menu remembers its placement target (the tab Border
    /// whose <see cref="FrameworkElement.Tag"/> holds the id). The same seam the
    /// removed 🎬/📌 buttons used, so <c>SetPinned</c>/<c>SetTheaterCrop</c>/
    /// <c>CloseTab</c> stay the only tab mutations.
    /// </summary>
    private static string? TabIdFromMenuItem(object sender) =>
        sender is MenuItem { Parent: ContextMenu { PlacementTarget: FrameworkElement { Tag: string tabId } } }
            ? tabId
            : null;

    private void TabPinMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_tabs is null || TabIdFromMenuItem(sender) is not { } tabId)
        {
            return;
        }

        var tab = _tabs.Tabs.FirstOrDefault(candidate =>
            string.Equals(candidate.TabId, tabId, StringComparison.Ordinal));
        if (tab is not null)
        {
            _tabs.SetPinned(tabId, !tab.IsPinned);
        }
    }

    /// <summary>
    /// Per-tab theatrical crop toggle (剧场裁剪): hides recommendations, the
    /// sidebar and comments through injected CSS while keeping the player. The
    /// flag lives on the tab record, so the debounced session save persists it
    /// and a restored/discarded-then-rebuilt tab comes back cropped.
    /// </summary>
    private void TabTheaterMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_tabs is null || TabIdFromMenuItem(sender) is not { } tabId)
        {
            return;
        }

        var tab = _tabs.Tabs.FirstOrDefault(candidate =>
            string.Equals(candidate.TabId, tabId, StringComparison.Ordinal));
        if (tab is null)
        {
            return;
        }

        var enabled = !tab.IsTheaterCropped;
        if (_tabs.SetTheaterCrop(tabId, enabled))
        {
            ShowShellStatus(enabled
                ? "已开启剧场裁剪：隐藏推荐/侧栏/评论，只保留播放器。"
                : "已关闭剧场裁剪。");
        }
    }

    private void TabCloseMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (TabIdFromMenuItem(sender) is not { } tabId)
        {
            return;
        }

        if (_restarting)
        {
            // Same guard as the Ctrl+W seam: no tab teardown while the swap runs.
            ShowShellStatus("热重启进行中，暂时不能关闭标签。");
            return;
        }

        CloseTab(tabId);
    }

    private void CloseTab(string tabId)
    {
        var tabs = _tabs;
        if (tabs is null)
        {
            return;
        }

        tabs.CloseTab(tabId);
        if (tabs.Count == 0)
        {
            // Browsers close the window with their last tab; the session is saved
            // empty (next launch falls back to the startup page).
            Close();
        }
    }

    private void NewTabButton_Click(object sender, RoutedEventArgs e) => NewTab();

    private void NewTab()
    {
        var tabs = _tabs;
        if (tabs is null)
        {
            return;
        }

        if (_restarting)
        {
            // Minor (d): no competing tab creation while the swap reparents views.
            ShowShellStatus("热重启进行中，暂时不能新建标签。");
            return;
        }

        var tab = tabs.CreateTab(TabManager.BlankUrl);
        tabs.ActivateTab(tab.TabId);
        FocusAddressBar();
    }

    // ---- address bar / navigation --------------------------------------

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveCore is { CanGoBack: true } core)
        {
            core.GoBack();
        }
    }

    private void ForwardButton_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveCore is { CanGoForward: true } core)
        {
            core.GoForward();
        }
    }

    private void ReloadButton_Click(object sender, RoutedEventArgs e) => ActiveCore?.Reload();

    /// <summary>
    /// Enables the toolbar navigation buttons from the active controller. Called at
    /// the end of every tab-strip rebuild (TabsChanged already fires on navigation
    /// and source changes), so the states track the page without extra events.
    /// </summary>
    private void UpdateNavButtons()
    {
        var core = ActiveCore;
        BackButton.IsEnabled = core?.CanGoBack == true;
        ForwardButton.IsEnabled = core?.CanGoForward == true;
        ReloadButton.IsEnabled = core is not null;
    }

    /// <summary>
    /// Switches the toolbar star between the outlined and the filled icon: the
    /// active tab's current URL already lives in the bookmark store
    /// (case-insensitive, the same comparison AddBookmark uses to update instead of
    /// duplicating).
    /// </summary>
    private void UpdateStar()
    {
        var tabs = _tabs;
        var url = tabs?.ActiveTab is { } active
            ? tabs.GetCore(active.TabId)?.Source ?? active.Url
            : null;
        var starred = !string.IsNullOrWhiteSpace(url)
            && _bookmarks.Exists(bookmark => string.Equals(bookmark.Url, url, StringComparison.OrdinalIgnoreCase));

        if (FindResource(starred ? "IconStarFilled" : "IconStar") is Geometry geometry)
        {
            BookmarkStarIcon.Data = geometry;
        }
    }

    private void AddressBar_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Navigate(AddressBar.Text);
        }
    }

    private CoreWebView2? ActiveCore =>
        _tabs?.ActiveTab is { } tab ? _tabs.GetCore(tab.TabId) : null;

    private void Navigate(string input)
    {
        var core = ActiveCore;
        if (core is null || !TryNormalizeUrl(input, out var uri))
        {
            return;
        }

        core.Navigate(uri.AbsoluteUri);
    }

    private static bool TryNormalizeUrl(string input, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        var text = input.Trim();
        if (text.Length == 0)
        {
            return false;
        }

        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "https://" + text;
        }

        return Uri.TryCreate(text, UriKind.Absolute, out uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    // ---- shortcuts ------------------------------------------------------

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (TryHandleShortcut(
                KeyInterop.VirtualKeyFromKey(key),
                IsKeyDown(VkControl),
                IsKeyDown(VkMenu),
                IsKeyDown(VkShift)))
        {
            e.Handled = true;
        }
    }

    /// <summary>
    /// Shortcuts pressed while web content has focus. Windowed WebView2 blocks the
    /// browser process until this handler returns, and cross-process calls fail in
    /// that window, so only mark the key handled here and run the tab operation on
    /// the dispatcher right after. The modifier state is captured now because the
    /// user may release the keys before the dispatcher runs the action.
    /// </summary>
    private void Tabs_AcceleratorKeyPressed(CoreWebView2AcceleratorKeyPressedEventArgs e)
    {
        if (e.KeyEventKind is not (CoreWebView2KeyEventKind.KeyDown or CoreWebView2KeyEventKind.SystemKeyDown))
        {
            return;
        }

        var virtualKey = (int)e.VirtualKey;
        var control = IsKeyDown(VkControl);
        var alt = IsKeyDown(VkMenu);
        var shift = IsKeyDown(VkShift);
        if (!IsShortcutKey(virtualKey, control, alt, shift))
        {
            return;
        }

        e.Handled = true;
        Dispatcher.BeginInvoke(new Action(() => TryHandleShortcut(virtualKey, control, alt, shift)));
    }

    private static bool IsShortcutKey(int virtualKey, bool control, bool alt, bool shift)
    {
        // Shift+Esc opens the task manager (the browser convention). Escape with
        // no Shift belongs to the page, so it is never swallowed.
        if (shift && !control && !alt && virtualKey == VkEscape)
        {
            return true;
        }

        if (control && !alt
            && virtualKey is VkT or VkW or VkL or VkD)
        {
            return true;
        }

        if (alt && !control
            && virtualKey is VkLeft or VkRight)
        {
            return true;
        }

        return virtualKey is VkF5 or VkF11;
    }

    private bool TryHandleShortcut(int virtualKey, bool control, bool alt, bool shift)
    {
        if (shift && !control && !alt && virtualKey == VkEscape)
        {
            OpenTaskManager();
            return true;
        }

        if (IsShortcutKey(virtualKey, control, alt, shift))
        {
            switch (virtualKey)
            {
                case VkT:
                    NewTab();
                    return true;
                case VkW:
                    if (_tabs?.ActiveTab is { } activeTab)
                    {
                        if (_restarting)
                        {
                            ShowShellStatus("热重启进行中，暂时不能关闭标签。");
                        }
                        else
                        {
                            CloseTab(activeTab.TabId);
                        }
                    }

                    return true;
                case VkL:
                    FocusAddressBar();
                    return true;
                case VkD:
                    AddBookmark();
                    return true;
                case VkF5:
                    ActiveCore?.Reload();
                    return true;
                case VkF11:
                    ToggleWindowFullscreen();
                    return true;
                case VkLeft:
                    if (ActiveCore is { CanGoBack: true } backCore)
                    {
                        backCore.GoBack();
                    }

                    return true;
                case VkRight:
                    if (ActiveCore is { CanGoForward: true } forwardCore)
                    {
                        forwardCore.GoForward();
                    }

                    return true;
            }
        }

        return false;
    }

    private void FocusAddressBar()
    {
        AddressBar.Focus();
        AddressBar.SelectAll();
    }

    /// <summary>
    /// F11 window-level fullscreen (spec §5.1.1 basics): removes the window chrome
    /// and maximizes, then restores the exact previous style/state. Reached from
    /// both shortcut seams (WPF focus via <see cref="Window_PreviewKeyDown"/> and
    /// web-content focus via <see cref="Tabs_AcceleratorKeyPressed"/>), so it works
    /// while a page has the keyboard.
    /// </summary>
    private void ToggleWindowFullscreen()
    {
        // Content (element) fullscreen owns the window geometry; F11 must not
        // fight it. ESC / the player's exit restores first.
        if (_contentFullscreen)
        {
            return;
        }

        try
        {
            if (!_windowFullscreen)
            {
                _fullscreenRestoreState = WindowState;
                _fullscreenRestoreStyle = WindowStyle;
                _fullscreenRestoreResizeMode = ResizeMode;

                // WPF refuses some style changes while maximized; normalize first.
                if (WindowState != WindowState.Normal)
                {
                    WindowState = WindowState.Normal;
                }

                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.NoResize;
                WindowState = WindowState.Maximized;
                _windowFullscreen = true;
            }
            else
            {
                WindowState = WindowState.Normal;
                WindowStyle = _fullscreenRestoreStyle;
                ResizeMode = _fullscreenRestoreResizeMode;
                if (_fullscreenRestoreState == WindowState.Maximized)
                {
                    WindowState = WindowState.Maximized;
                }

                _windowFullscreen = false;
            }

            Debug.WriteLine($"[shell] window fullscreen={_windowFullscreen}");
        }
        catch (Exception ex)
        {
            // A refused style/state transition must not crash the shell.
            Debug.WriteLine($"[shell] fullscreen toggle failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool IsKeyDown(int virtualKey) => (GetKeyState(virtualKey) & 0x8000) != 0;

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int virtualKey);

    // ---- bookmarks ------------------------------------------------------

    private void LoadBookmarks()
    {
        try
        {
            var path = SkiffPaths.BookmarksPath;
            if (File.Exists(path))
            {
                _bookmarks.AddRange(BookmarkStore.Deserialize(File.ReadAllText(path)));
            }
        }
        catch (Exception ex)
        {
            ShowShellError($"书签读取失败：{ex.Message}");
            Debug.WriteLine($"[bookmarks] load failed: {ex}");
        }

        RefreshBookmarkBar();
    }

    private void AddBookmarkButton_Click(object sender, RoutedEventArgs e) => AddBookmark();

    private void AddBookmark()
    {
        var tabs = _tabs;
        if (tabs?.ActiveTab is not { } active)
        {
            return;
        }

        var url = tabs.GetCore(active.TabId)?.Source ?? active.Url;
        if (string.IsNullOrWhiteSpace(url)
            || string.Equals(url, TabManager.BlankUrl, StringComparison.OrdinalIgnoreCase))
        {
            ShowShellStatus("当前页面没有可收藏的地址。");
            return;
        }

        var title = tabs.GetTitle(active.TabId);
        if (string.IsNullOrWhiteSpace(title) || string.Equals(title, url, StringComparison.Ordinal))
        {
            title = url;
        }

        // Re-bookmarking the same URL updates its title instead of duplicating it.
        var existing = _bookmarks.FindIndex(
            bookmark => string.Equals(bookmark.Url, url, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0)
        {
            _bookmarks[existing] = new Bookmark(title, url);
        }
        else
        {
            _bookmarks.Add(new Bookmark(title, url));
        }

        RefreshBookmarkBar();
        SaveBookmarks();
        UpdateStar();
        ShowShellStatus(existing >= 0 ? "已更新书签。" : "已添加书签。");
    }

    private void BookmarkItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string url })
        {
            Navigate(url);
        }
    }

    private void RefreshBookmarkBar()
    {
        _bookmarkItems.Clear();
        foreach (var bookmark in _bookmarks)
        {
            _bookmarkItems.Add(new BookmarkItemViewModel(bookmark.Title, bookmark.Url));
        }
    }

    private void SaveBookmarks()
    {
        try
        {
            WriteFileAtomically(SkiffPaths.BookmarksPath, BookmarkStore.Serialize(_bookmarks));
        }
        catch (Exception ex)
        {
            // A failed bookmark write must not take the shell down.
            ShowShellError($"书签保存失败：{ex.Message}");
            Debug.WriteLine($"[bookmarks] save failed: {ex}");
        }
    }

    // ---- session restore / save ----------------------------------------

    private void RestoreSession()
    {
        var tabs = _tabs;
        if (tabs is null)
        {
            return;
        }

        var restored = 0;
        try
        {
            var path = SkiffPaths.SessionPath;
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                foreach (var tab in SessionStore.Deserialize(json))
                {
                    if (string.IsNullOrWhiteSpace(tab.Url))
                    {
                        continue;
                    }

                    try
                    {
                        // Seed the cache with the value being restored: a close
                        // before the first successful capture would otherwise
                        // persist a fabricated 0 and lose the position again.
                        var scrollY = ScrollOffsetCache.Clamp(tab.ScrollY);
                        var record = tabs.CreateTab(
                            tab.Url,
                            tab.IsPinned,
                            tab.TheaterCropped,
                            scrollY);
                        _scrollCache.Update(record.TabId, scrollY);
                        restored++;
                    }
                    catch (ArgumentException)
                    {
                        // A corrupt entry (rejected by CreateTab) is skipped instead
                        // of aborting the rest of the session.
                    }
                }
            }
        }
        catch (Exception ex)
        {
            ShowShellError($"会话恢复失败：{ex.Message}");
            Debug.WriteLine($"[session] restore failed: {ex}");
        }

        if (restored == 0)
        {
            tabs.CreateTab(StartupUrl);
            return;
        }

        ShowShellStatus($"已恢复 {restored} 个标签。");
    }

    private void ScheduleSessionSave()
    {
        if (_sessionSaveTimer is null || _closing)
        {
            return;
        }

        _sessionSaveTimer.Stop();
        _sessionSaveTimer.Start();
    }

    private async void SessionSaveTimer_Tick(object? sender, EventArgs e)
    {
        _sessionSaveTimer?.Stop();
        if (_sessionSaving)
        {
            // A scroll capture/save is still in flight; coalesce into one more
            // debounced pass instead of running two atomic writes concurrently.
            _sessionSavePending = true;
            return;
        }

        _sessionSaving = true;
        try
        {
            await SaveSessionAsync();
        }
        catch (Exception ex)
        {
            // SaveSessionAsync handles its own IO failures; this is a defensive
            // guard so an async-void timer cannot surface an escaped exception.
            Debug.WriteLine($"[session] save tick failed: {ex}");
        }
        finally
        {
            _sessionSaving = false;
            if (_sessionSavePending && !_closing)
            {
                _sessionSavePending = false;
                ScheduleSessionSave();
            }
        }
    }

    /// <summary>
    /// Debounced save: captures each live tab's scroll offset (best effort, a
    /// wedged page cannot stall the save beyond <see cref="SessionScrollCaptureTimeout"/>)
    /// before writing, so a discarded/restored tab returns to where the user was.
    /// A close owns the final write through the synchronous <see cref="SaveSession"/>;
    /// an in-flight capture that resumes after closing writes nothing.
    /// </summary>
    private async Task SaveSessionAsync()
    {
        var tabs = _tabs;
        if (tabs is null || _closing)
        {
            return;
        }

        var snapshot = tabs.Tabs;
        await CaptureScrollPositionsAsync(tabs, snapshot);
        if (_closing)
        {
            return;
        }

        WriteSession(tabs.Tabs);
        PruneScrollCache(tabs);
    }

    /// <summary>
    /// Final synchronous session write for <see cref="Window_Closing"/>: uses the
    /// scroll offsets captured by the last debounced save (a close cannot await a
    /// script round-trip). A tab with no captured offset keeps 0.
    /// </summary>
    private void SaveSession()
    {
        var tabs = _tabs;
        if (tabs is null)
        {
            return;
        }

        WriteSession(tabs.Tabs);
    }

    private void WriteSession(IReadOnlyList<TabRecord> tabs)
    {
        try
        {
            var session = tabs
                .Select(tab => new SessionTab(
                    tab.Url,
                    tab.IsPinned,
                    _scrollCache.Get(tab.TabId),
                    TheaterCropped: tab.IsTheaterCropped))
                .ToArray();
            WriteFileAtomically(SkiffPaths.SessionPath, SessionStore.Serialize(session));
        }
        catch (Exception ex)
        {
            // SessionStore.Save/this write throws on IO errors; surface it instead
            // of crashing and keep browsing.
            ShowShellError($"会话保存失败：{ex.Message}");
            Debug.WriteLine($"[session] save failed: {ex}");
        }
    }

    private async Task CaptureScrollPositionsAsync(TabManager tabs, IReadOnlyList<TabRecord> snapshot)
    {
        var captures = new List<Task>(snapshot.Count);
        foreach (var tab in snapshot)
        {
            var core = tabs.GetCore(tab.TabId);
            if (core is null)
            {
                // A discarded tab keeps the offset captured before it was released.
                continue;
            }

            captures.Add(CaptureScrollPositionAsync(tab.TabId, core));
        }

        if (captures.Count > 0)
        {
            await Task.WhenAll(captures);
        }
    }

    private async Task CaptureScrollPositionAsync(string tabId, CoreWebView2 core)
    {
        try
        {
            _scrollCache.Update(tabId, await ScrollCapture.CaptureAsync(
                core,
                SessionScrollCaptureTimeout,
                message => Debug.WriteLine($"[session] tab {tabId}: {message}")));
        }
        catch (Exception ex)
        {
            // Scroll is best effort; the session still saves.
            Debug.WriteLine($"[session] tab {tabId} scroll capture failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void PruneScrollCache(TabManager tabs)
    {
        _scrollCache.Prune(tabs.Tabs.Select(tab => tab.TabId));
    }

    /// <summary>
    /// Writes through a sibling temp file so a crash mid-write cannot leave a
    /// half-written session/bookmark file (a corrupt file is tolerated anyway).
    /// Delegates to the Core helper shared with <see cref="SkiffSettings.Save"/>.
    /// </summary>
    private static void WriteFileAtomically(string path, string contents) =>
        AtomicFile.WriteAllText(path, contents);

    // ---- hot restart (Task 11 orchestrator) -----------------------------

    /// <summary>
    /// Manual restart. The orchestrator owns capture → prewarm → swap → verify →
    /// rollback/cold routing; the shell only starts it with reason "manual",
    /// reports the outcome and records the diagnostics row.
    /// </summary>
    private async void HotRestartButton_Click(object sender, RoutedEventArgs e)
    {
        var tabs = _tabs;
        if (_restarting || _closing || _hotRestart is null || tabs?.ActiveTab is not { } active)
        {
            return;
        }

        if (tabs.GetController(active.TabId) is null || tabs.GetMonitor(active.TabId) is null)
        {
            ShowShellStatus("当前标签尚未就绪，无法热重启。");
            return;
        }

        await RunRestartAsync(
            active.TabId,
            RestartDecision.PrewarmRestart,
            RestartReasonManual,
            ResolveTabBytes(active.TabId, _lastSamples),
            ResolveTabPid(active.TabId));
    }

    /// <summary>
    /// Shared restart entry point for the watchdog and the manual button. All
    /// outcomes — done, aborted, rolled back, cold restarted, deferred — are
    /// appended to <see cref="DiagnosticsLog"/> as one <c>Kind=Restart</c> row so
    /// the existing CSV export carries trigger reason, duration and outcome.
    /// </summary>
    private async Task<RestartOutcome?> RunRestartAsync(
        string tabId,
        RestartDecision decision,
        string reason,
        long privateBytes,
        int pid)
    {
        var service = _hotRestart;
        if (service is null || decision == RestartDecision.None || _restarting || _closing)
        {
            return null;
        }

        _restarting = true;
        HotRestartButton.IsEnabled = false;

        // Sticky user summary: the bubble stays up (no auto-hide timer) until the
        // outcome lands. Technical progress lines go to the diagnostics sink only.
        ShowBubble("热重启进行中…", BubbleNormalDuration, sticky: true);

        var stopwatch = Stopwatch.StartNew();
        RestartOutcome outcome;
        try
        {
            outcome = await RestartOrchestrator.RunAsync(tabId, decision, service);
        }
        catch (Exception ex)
        {
            // Defensive only: RunAsync maps every restart fault to an outcome.
            Debug.WriteLine($"[restart] orchestrator escaped: {ex}");
            outcome = RestartOutcome.Deferred;
        }
        finally
        {
            _restarting = false;
            HotRestartButton.IsEnabled = service is not null && !_closing;
        }

        var elapsed = stopwatch.Elapsed;
        _governance?.RecordRestart(tabId, DateTimeOffset.UtcNow);
        AppendRestartDiagnostic(tabId, reason, outcome, elapsed, privateBytes, pid);

        if (_closing)
        {
            return outcome;
        }

        var summary = $"{RestartOutcomeLabel(outcome)}（{reason}，{elapsed.TotalSeconds:F1}s）";
        AppendRestartHistory(summary);

        // Outcome replaces the sticky progress bubble; a restart error/summary stays
        // on screen twice as long as a routine message.
        ShowBubble($"热重启：{summary}", BubbleErrorDuration);
        return outcome;
    }

    /// <summary>
    /// Appends the restart event to the same bounded diagnostics feed the memory
    /// rows use, so the Task 10 CSV export needs no new code:
    /// <c>at,tabId,pid,Restart,&lt;tab bytes&gt;,restart:&lt;Outcome&gt;;reason=...;ms=...</c>.
    /// The pid is the old renderer pid when the frame map knows it.
    /// </summary>
    private void AppendRestartDiagnostic(
        string tabId,
        string reason,
        RestartOutcome outcome,
        TimeSpan elapsed,
        long privateBytes,
        int pid)
    {
        try
        {
            _diagnostics.Append(new DiagRow(
                DateTimeOffset.Now,
                tabId,
                pid,
                RestartDiagnostics.Kind,
                privateBytes,
                RestartDiagnostics.FormatEvent(outcome, reason, elapsed)));
        }
        catch (Exception ex)
        {
            // Diagnostics must never take down the restart/close path.
            Debug.WriteLine($"[restart] diagnostics append failed: {ex}");
        }
    }

    private static string RestartOutcomeLabel(RestartOutcome outcome) => outcome switch
    {
        RestartOutcome.Done => "热重启完成",
        RestartOutcome.AbortedNoState => "无主视频状态，旧实例保留",
        RestartOutcome.AbortedTimeout => "预热未就绪，旧实例保留",
        RestartOutcome.RolledBack => "校验失败，已回滚到旧实例",
        RestartOutcome.ColdRestarted => "校验失败，已冷重启",
        RestartOutcome.Deferred => "低压降级冷重启/延后",
        _ => outcome.ToString(),
    };

    /// <summary>
    /// Memory attributed to the real tab <paramref name="tabId"/> through the
    /// per-tab frame map (<see cref="ProcessAccounting"/>). Unlike the M0
    /// prototype there is no <c>main</c> fallback: an unknown/not-yet-attributable
    /// tab reports zero instead of the whole environment aggregate. Returns zero
    /// until the governance controller exists (session restore can refresh the tab
    /// strip before <c>Window_Loaded</c> creates it).
    /// </summary>
    private long ResolveTabBytes(string tabId, IReadOnlyList<ProcessSample> samples) =>
        _governance?.TabBytes(tabId, samples) ?? 0;

    /// <summary>Old renderer pid for the diagnostics row, or 0 when unattributable.</summary>
    private int ResolveTabPid(string tabId) => _governance?.TabPid(tabId) ?? 0;

    /// <summary>
    /// Memory HUD attribution for one real tab: its mapped process bytes, with
    /// <c>*</c> when any owning pid is shared by several tabs (same-site shared
    /// renderer, iframe/worker process or WMI-fallback renderer). The task manager
    /// lists the same bytes per process and marks the shared pids. There is no
    /// <c>main</c> fallback: unattributable bytes stay on the "environment" row.
    /// Returns (0, false) until the governance controller exists.
    /// </summary>
    private (long Bytes, bool Shared) ResolveTabAttribution(string tabId, IReadOnlyList<ProcessSample> samples) =>
        _governance?.TabAttribution(tabId, samples) ?? (0, false);

    /// <summary>
    /// Sink for the <see cref="HotRestartService"/> technical progress lines
    /// (prewarm navigate, wait-ready, swap steps). Those are diagnostics material,
    /// not user summaries: they update the live restart-progress string the
    /// diagnostics window reads and go to the debug output — never to the bubble.
    /// </summary>
    private void ShowRestartStatus(string line)
    {
        _latestRestartProgress = line;
        Debug.WriteLine(line);
    }

    /// <summary>
    /// Restart outcomes need a surface that survives the progress line and the 10s
    /// memory HUD update; the bounded list is rendered by the diagnostics window so
    /// the real-machine validation can still read the last results after the fact.
    /// </summary>
    private void AppendRestartHistory(string outcome)
    {
        _restartHistory.Add($"[{DateTime.Now:HH:mm:ss}] {outcome}");
        if (_restartHistory.Count > RestartHistoryLimit)
        {
            _restartHistory.RemoveAt(0);
        }

        Debug.WriteLine($"[restart][history] {outcome}");
    }

    /// <summary>
    /// User-facing shell message: the bottom bubble only carries summaries
    /// ("已添加书签", "已恢复 N 个标签", restart progress/outcome). The bubble hides
    /// itself after <paramref name="duration"/> unless <paramref name="sticky"/> is
    /// set or a hot restart is in flight (its progress must not vanish).
    /// </summary>
    private void ShowBubble(string text, TimeSpan duration, bool sticky = false)
    {
        BubbleText.Text = text;
        BubbleBorder.Visibility = Visibility.Visible;

        if (_bubbleTimer is null)
        {
            _bubbleTimer = new DispatcherTimer();
            _bubbleTimer.Tick += BubbleTimer_Tick;
        }

        _bubbleTimer.Stop();
        if (sticky || _restarting)
        {
            return;
        }

        _bubbleTimer.Interval = duration;
        _bubbleTimer.Start();
    }

    private void BubbleTimer_Tick(object? sender, EventArgs e)
    {
        _bubbleTimer?.Stop();
        BubbleBorder.Visibility = Visibility.Collapsed;
    }

    private void ShowShellStatus(string message)
    {
        Debug.WriteLine($"[shell] {message}");
        ShowBubble(message, BubbleNormalDuration);
    }

    /// <summary>
    /// Failure summary: the same bubble with the longer error dwell (8s) so a write
    /// failure does not flash by. Periodic sampling failures never reach the bubble
    /// (they only update <see cref="_memorySummary"/>).
    /// </summary>
    private void ShowShellError(string message)
    {
        Debug.WriteLine($"[shell] {message}");
        ShowBubble(message, BubbleErrorDuration);
    }

    private void OnTabManagerLog(string message) => Debug.WriteLine(message);

    private void OnLifecycleLog(string message) => Debug.WriteLine(message);

    // ---- chrome menu (⋮) ------------------------------------------------

    /// <summary>
    /// Left click opens the ⋮ menu under the button (right click reaches the same
    /// ContextMenu through ContextMenuService). The seam names inside it
    /// (HotRestartButton / DiagnosticsButton / SettingsButton) are unchanged, so the
    /// drill and every handler keep working with a MenuItem instead of a Button.
    /// </summary>
    private void MenuButton_Click(object sender, RoutedEventArgs e)
    {
        MainMenu.PlacementTarget = MenuButton;
        MainMenu.Placement = PlacementMode.Bottom;
        MainMenu.IsOpen = true;
    }

    private void NewTabMenuItem_Click(object sender, RoutedEventArgs e) => NewTab();

    private void TaskManagerMenuItem_Click(object sender, RoutedEventArgs e) => OpenTaskManager();

    /// <summary>
    /// Re-reads the theme check marks every time the menu opens, so a theme changed
    /// from another writer (the settings window) cannot leave a stale tick behind —
    /// including the right-click open path, which does not run the button handler.
    /// </summary>
    private void MainMenu_Opened(object sender, RoutedEventArgs e) => UpdateThemeMenuChecks();

    /// <summary>
    /// Theme submenu: applies and persists the chosen mode immediately (the write
    /// touches only the theme field, so an unrelated invalid settings value cannot
    /// block a theme switch), then re-reads the check marks from
    /// <see cref="ThemeManager.Mode"/> so exactly one entry stays checked.
    /// </summary>
    private void ThemeMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string mode })
        {
            ThemeManager.SetAndPersist(mode);
            UpdateThemeMenuChecks();
        }
    }

    private void UpdateThemeMenuChecks()
    {
        var mode = ThemeManager.Mode;
        ThemeSystemItem.IsChecked = string.Equals(mode, "system", StringComparison.Ordinal);
        ThemeLightItem.IsChecked = string.Equals(mode, "light", StringComparison.Ordinal);
        ThemeDarkItem.IsChecked = string.Equals(mode, "dark", StringComparison.Ordinal);
    }

    /// <summary>
    /// Live theme switch: repaint the native caption and broadcast the new host
    /// background to every controller (open tabs and hot-restart prewarms) so a
    /// reload/restart never flashes white in the dark theme. Both services are
    /// <c>null</c> before <see cref="Window_Loaded"/> builds them and after
    /// <see cref="Window_Closing"/> tears them down.
    /// </summary>
    private void ThemeManager_Changed()
    {
        WindowThemeHelper.Apply(this);
        _tabs?.ApplyThemeToAllControllers();
        _hotRestart?.ApplyThemeToPrewarm();
    }

    private void ExitMenuItem_Click(object sender, RoutedEventArgs e) => Close();

    // ---- diagnostics (M1 Task 10) ---------------------------------------

    /// <summary>
    /// Opens (or re-activates) the diagnostics window. It renders the bounded
    /// buffer this window fills on the 10s tick plus the live lifecycle/restart
    /// history; the export button writes the buffer as CSV.
    /// </summary>
    private void DiagnosticsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_diagnosticsWindow is { IsLoaded: true })
        {
            _diagnosticsWindow.Activate();
            return;
        }

        var view = new DiagnosticsView(
            _diagnostics,
            () => _lifecycle?.RecentTransitions ?? Array.Empty<LifecycleTransition>(),
            () => _restartHistory.ToArray(),
            () => _memorySummary,
            () => _latestRestartProgress)
        {
            Owner = this,
        };
        view.Closed += (_, _) => _diagnosticsWindow = null;
        _diagnosticsWindow = view;
        view.Show();
    }

    // ---- settings (Task 13) ---------------------------------------------

    /// <summary>
    /// Opens (or re-activates) the settings window. The window validates the
    /// form, writes <c>settings.json</c> and hands the fresh snapshot back here:
    /// the blocklist toggle applies immediately, while the lifecycle engine picks
    /// up thresholds/budgets/whitelist on its next 10s tick (it reloads the file
    /// when its timestamp changes). The MSE buffer caps and the proxy switch are
    /// read only when the shared WebView2 environment is created, so the window
    /// states that those require an application restart.
    /// </summary>
    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsWindow is { IsLoaded: true })
        {
            _settingsWindow.Activate();
            return;
        }

        var view = new SettingsView(SkiffSettings.Load(SkiffPaths.SettingsPath), OnSettingsSaved)
        {
            Owner = this,
        };
        view.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow = view;
        view.Show();
    }

    private void OnSettingsSaved(SkiffSettings settings)
    {
        _requestBlocker?.UpdateSettings(settings);

        // Saving the appearance section applies the theme immediately (same live
        // switch as the ⋮ theme submenu). The Changed guard means an unchanged
        // value is a no-op.
        ThemeManager.Apply(settings.Theme);

        ShowShellStatus(
            "设置已保存：白名单/拦截开关立即生效，生命周期与看门狗在下一个 10s tick 生效；"
            + "MSE 缓冲上限与系统代理需重启应用。");
    }

    // ---- task manager + HUD badges (Task 12) ----------------------------

    /// <summary>
    /// Opens (or re-activates) the process/task manager. Shift+Esc reaches this
    /// from both WPF focus and web-content focus through the accelerator seam.
    /// </summary>
    private void OpenTaskManager()
    {
        if (_tabs is null)
        {
            return;
        }

        if (_taskManagerWindow is { IsLoaded: true })
        {
            _taskManagerWindow.Activate();
            return;
        }

        var view = new TaskManagerView(
            () => _lastSamples,
            () => _processAccounting?.FrameMap ?? EmptyFrameMap,
            () => _tabs?.Tabs ?? Array.Empty<TabRecord>(),
            tabId => _tabs?.GetTitle(tabId) ?? tabId,
            tabId => _lifecycle?.GetState(tabId) ?? TabLifecycleState.Active,
            RestartTabFromTaskManagerAsync)
        {
            Owner = this,
        };
        view.Closed += (_, _) => _taskManagerWindow = null;
        _taskManagerWindow = view;
        view.Show();
    }

    /// <summary>
    /// Manual restart requested from the task manager: the same orchestrated
    /// <see cref="RestartDecision.PrewarmRestart"/> path as the toolbar button,
    /// with the readiness guards kept in one place. The returned line is shown in
    /// the task manager.
    /// </summary>
    private async Task<string> RestartTabFromTaskManagerAsync(string tabId)
    {
        var tabs = _tabs;
        if (tabs is null || _closing)
        {
            return "窗口正在关闭。";
        }

        if (_restarting)
        {
            return "已有热重启进行中。";
        }

        if (tabs.GetController(tabId) is null || tabs.GetMonitor(tabId) is null)
        {
            return "标签尚未就绪，无法热重启。";
        }

        var outcome = await RunRestartAsync(
            tabId,
            RestartDecision.PrewarmRestart,
            RestartReasonManual,
            ResolveTabBytes(tabId, _lastSamples),
            ResolveTabPid(tabId));
        return outcome is null ? "热重启未执行。" : $"热重启：{RestartOutcomeLabel(outcome.Value)}";
    }

    /// <summary>Diagnostics sink for one blocked-request row (diagnostics view + CSV).</summary>
    private void OnBlockedRequest(DiagRow row)
    {
        try
        {
            _diagnostics.Append(row);
        }
        catch (Exception ex)
        {
            // Diagnostics must never take down a page request.
            Debug.WriteLine($"[blocker] diagnostics append failed: {ex}");
        }
    }

    /// <summary>
    /// Rewrites the in-place tab-row state of the existing rows on every 10s tick and
    /// on each applied lifecycle transition: the speaker icon (audibility), the
    /// lifecycle state that drives the sleeping-title dim, and the tooltip label plus
    /// memory digits. The old memory badge and state dot are gone from the tab.
    /// </summary>
    private void RefreshTabBadges()
    {
        if (_closing)
        {
            return;
        }

        foreach (var item in _tabItems)
        {
            var state = _lifecycle?.GetState(item.TabId) ?? TabLifecycleState.Active;
            item.IsAudible = ResolveIsAudible(item.TabId);
            item.LifecycleState = state;
            item.StateLabel = TabBadge.StateLabel(state);
            item.MemoryTooltip = ResolveMemoryTooltip(item.TabId);
        }
    }

    /// <summary>
    /// Audibility of one tab, exactly the expression <see cref="LifecycleEngine"/>
    /// uses: the controller's own audio flag (unreliable while hidden) combined with
    /// the page probe's player snapshot and its media-agnostic audibility signal.
    /// </summary>
    private bool ResolveIsAudible(string tabId)
    {
        var tabs = _tabs;
        var core = tabs?.GetCore(tabId);
        var monitor = tabs?.GetMonitor(tabId);
        return Audibility.IsAudible(
            core?.IsDocumentPlayingAudio ?? false,
            monitor?.LatestState,
            monitor?.IsMediaAudible ?? false);
    }

    /// <summary>
    /// Per-tab memory tooltip: the same attribution the task manager and the CSV
    /// export use, with the shared-count marker explained. The digits moved from the
    /// tab badge into this tooltip (信息按需).
    /// </summary>
    private string ResolveMemoryTooltip(string tabId)
    {
        var (bytes, shared) = ResolveTabAttribution(tabId, _lastSamples);
        return $"本标签私有内存：{TabBadge.Format(bytes, shared)}"
            + $"（{TabBadge.SharedMarker} 表示共享进程按各标签全量计入）";
    }

    // ---- memory HUD (per-tab frame attribution) -------------------------

    /// <summary>
    /// Samples process memory every 10 seconds and shows the active tab's
    /// attributed bytes plus the per-kind environment breakdown. Per-tab
    /// attribution comes from the 标签 → frame → 进程 map built by
    /// <see cref="ProcessAccounting"/>.
    /// </summary>
    private void StartMemorySampling()
    {
        _memoryTimer = new DispatcherTimer { Interval = MemorySampleInterval };
        _memoryTimer.Tick += MemoryTimer_Tick;
        _memoryTimer.Start();
        _ = SampleAndTickAsync();
    }

    private async void MemoryTimer_Tick(object? sender, EventArgs e)
    {
        try
        {
            await SampleAndTickAsync();
        }
        catch (Exception ex)
        {
            // An async-void dispatcher handler must never let an exception escape
            // to the dispatcher (it would take the shell down between ticks).
            Debug.WriteLine($"[mem] tick failed: {ex}");
        }
    }

    /// <summary>
    /// One 10s pass shared by the M1 loops: sample the process memory HUD, append
    /// the diagnostics rows it produced, let the lifecycle engine observe every
    /// tab, then run the watchdog for the active playing tab and start the Task 11
    /// orchestrator when a restart is warranted. Diagnostics are appended before
    /// the lifecycle pass so a window reported by a tab that gets discarded this
    /// tick is not lost.
    /// </summary>
    private async Task SampleAndTickAsync()
    {
        var samples = await SampleMemoryAsync();
        if (samples.Count > 0)
        {
            // Keep the last complete snapshot for the manual-restart diagnostics
            // row when a sampling overlap returns an empty batch.
            _lastSamples = samples;
        }

        var now = DateTimeOffset.UtcNow;
        AppendDiagnosticsRows(DateTimeOffset.Now, samples);
        _lifecycle?.Tick();

        RefreshTabBadges();

        if (_governance?.Evaluate(samples, now) is { } trigger)
        {
            // The orchestrator's guards keep exactly one attempt in flight; the
            // await keeps the 10s tick from evaluating the same overage twice.
            await RunRestartAsync(
                trigger.TabId,
                trigger.Decision,
                trigger.Reason,
                trigger.PrivateBytes,
                trigger.Pid);
        }
    }

    private async Task<IReadOnlyList<ProcessSample>> SampleMemoryAsync()
    {
        if (_processAccounting is null || _samplingMemory)
        {
            return Array.Empty<ProcessSample>();
        }

        _samplingMemory = true;
        try
        {
            var samples = await _processAccounting.SampleAsync();
            var activeTabId = _tabs?.ActiveTabId;
            var tabBytes = activeTabId is null
                ? 0
                : ResolveTabBytes(activeTabId, samples);

            var rendererCount = 0;
            long rendererBytes = 0, gpuBytes = 0, utilityBytes = 0, browserBytes = 0;
            foreach (var sample in samples)
            {
                switch (sample.Kind)
                {
                    case ProcessKind.Renderer:
                        rendererCount++;
                        rendererBytes += sample.PrivateBytes;
                        break;
                    case ProcessKind.Gpu:
                        gpuBytes += sample.PrivateBytes;
                        break;
                    case ProcessKind.Utility:
                        utilityBytes += sample.PrivateBytes;
                        break;
                    case ProcessKind.Browser:
                        browserBytes += sample.PrivateBytes;
                        break;
                }
            }

            var summary =
                $"内存 活跃标签：{FormatMegabytes(tabBytes)}（renderer {rendererCount} 个 / {FormatMegabytes(rendererBytes)}，"
                + $"GPU {FormatMegabytes(gpuBytes)}，utility {FormatMegabytes(utilityBytes)}，browser {FormatMegabytes(browserBytes)}）";
            _memorySummary = summary;
            Debug.WriteLine($"[mem {DateTime.Now:HH:mm:ss}] {summary}");
            return samples;
        }
        catch (Exception ex)
        {
            // A periodic sampling failure is diagnostics material only: it updates
            // the summary line (read by the diagnostics window) and must not make a
            // bubble flash every 10 seconds.
            _memorySummary = $"内存采样失败：{ex.Message}";
            Debug.WriteLine($"[mem {DateTime.Now:HH:mm:ss}] sampling failed: {ex}");
            return Array.Empty<ProcessSample>();
        }
        finally
        {
            _samplingMemory = false;
        }
    }

    /// <summary>
    /// Turns one sample pass into diagnostics rows: one per sampled process
    /// (attributed through the current frame map; a pid owned by several tabs
    /// keeps the first owner and notes the overlap in Event), plus one
    /// <c>LongTask</c> row for each tab whose monitor reported a non-empty
    /// longtask window since the previous tick. The buffer is bounded by
    /// <see cref="DiagnosticsLog.Capacity"/>.
    /// </summary>
    /// <remarks>
    /// Attribution uses the real 标签 → frame → 进程 map: one row per sampled
    /// process under its first owning tab (with <c>shared=</c> naming every
    /// owner when the pid is shared), and the <c>environment</c> row for browser,
    /// GPU and utility processes that belong to no tab.
    /// </remarks>
    private void AppendDiagnosticsRows(DateTimeOffset at, IReadOnlyList<ProcessSample> samples)
    {
        var frameMap = _processAccounting?.FrameMap ?? new Dictionary<string, IReadOnlyList<int>>();
        var reports = new List<LongTaskReport>();

        if (_tabs is not null)
        {
            foreach (var tab in _tabs.Tabs)
            {
                var monitor = _tabs.GetMonitor(tab.TabId);
                if (monitor is null
                    || !monitor.TryTakeLongTask(out var count, out var totalMs)
                    || count <= 0)
                {
                    continue;
                }

                var pid = frameMap.TryGetValue(tab.TabId, out var pids) && pids.Count > 0 ? pids[0] : 0;
                reports.Add(new LongTaskReport(tab.TabId, pid, count, totalMs));
            }
        }

        _diagnostics.Append(DiagnosticsRows.Build(at, samples, frameMap, reports));
    }

    private static string FormatMegabytes(long bytes) =>
        (bytes / (1024.0 * 1024.0)).ToString("F1", CultureInfo.InvariantCulture) + " MB";
}

/// <summary>
/// Tab-strip row. Reconciled incrementally against <see cref="TabManager.Tabs"/>
/// (TabStripDiff): only new tabs construct a row; every fact of a surviving row
/// (title, pin, active, crop, audibility, lifecycle state, tooltip text) updates
/// in place through <see cref="INotifyPropertyChanged"/>. The tab no longer shows
/// a memory number or a state dot — both moved into the tooltip and the
/// sleeping-title dim.
/// </summary>
public sealed class TabItemViewModel : INotifyPropertyChanged
{
    private bool _isAudible;
    private TabLifecycleState _lifecycleState;
    private string _stateLabel;
    private string _memoryTooltip;
    private string _title;
    private bool _isPinned;
    private bool _isActive;
    private bool _isTheaterCropped;

    public TabItemViewModel(
        string tabId,
        string title,
        bool isPinned,
        bool isActive,
        bool isTheaterCropped,
        TabLifecycleState lifecycleState,
        string stateLabel,
        string memoryTooltip,
        bool isAudible = false)
    {
        TabId = tabId;

        // Pinned tabs are marked by the pin icon binding, not by a title prefix.
        _title = title;
        IsPinned = isPinned;
        IsActive = isActive;
        IsTheaterCropped = isTheaterCropped;
        _lifecycleState = lifecycleState;
        _stateLabel = stateLabel;
        _memoryTooltip = memoryTooltip;
        _isAudible = isAudible;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string TabId { get; }

    /// <summary>Page title (falls back to the URL); updated in place on refresh.</summary>
    public string Title
    {
        get => _title;
        set => Set(ref _title, value);
    }

    public bool IsPinned
    {
        get => _isPinned;
        set => Set(ref _isPinned, value);
    }

    public bool IsActive
    {
        get => _isActive;
        set => Set(ref _isActive, value);
    }

    /// <summary>Whether the tab's theatrical crop (剧场裁剪) is enabled.</summary>
    public bool IsTheaterCropped
    {
        get => _isTheaterCropped;
        set => Set(ref _isTheaterCropped, value);
    }

    /// <summary>Whether the tab is currently producing audio (speaker icon).</summary>
    public bool IsAudible
    {
        get => _isAudible;
        set => Set(ref _isAudible, value);
    }

    /// <summary>
    /// Lifecycle state, used by the title-dim trigger for a sleeping
    /// (Low/Frozen/Discarded) tab.
    /// </summary>
    public TabLifecycleState LifecycleState
    {
        get => _lifecycleState;
        set => Set(ref _lifecycleState, value);
    }

    /// <summary>User-facing lifecycle label shown in the tab tooltip.</summary>
    public string StateLabel
    {
        get => _stateLabel;
        set
        {
            if (Set(ref _stateLabel, value))
            {
                Notify(nameof(TooltipText));
            }
        }
    }

    /// <summary>Per-tab memory digits (shared marker explained) for the tab tooltip.</summary>
    public string MemoryTooltip
    {
        get => _memoryTooltip;
        set
        {
            if (Set(ref _memoryTooltip, value))
            {
                Notify(nameof(TooltipText));
            }
        }
    }

    /// <summary>
    /// The one-line tooltip surface (state label + memory digits). It is bound on the
    /// tab row itself because a ToolTip popup is outside the logical tree and would
    /// not see this row's DataContext.
    /// </summary>
    public string TooltipText => $"状态：{StateLabel}\n{MemoryTooltip}";

    private bool Set<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        Notify(propertyName);
        return true;
    }

    private void Notify(string? propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>Bookmark-bar row; <see cref="Url"/> is passed to navigation on click.</summary>
public sealed class BookmarkItemViewModel(string title, string url)
{
    public string Title { get; } = string.IsNullOrWhiteSpace(title) ? url : title;

    public string Url { get; } = url;
}
