using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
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
using Skiff.Services;
using Skiff.Views;

namespace Skiff;

/// <summary>
/// Multi-tab browser shell: tab strip, address bar, bookmark bar, the bottom
/// status bar (memory sampling + hot-restart progress) and the M0-3 prototype
/// hot-restart button. Web content is hosted by <see cref="BrowserSurface"/>, one
/// raw WebView2 controller per tab from the single shared environment.
/// </summary>
public partial class MainWindow : Window
{
    private const string StartupUrl = "https://www.bilibili.com";
    private static readonly TimeSpan MemorySampleInterval = TimeSpan.FromSeconds(10);

    /// <summary>Coalesces the frequent TabsChanged bursts (redirects, SPA URL changes) into one write.</summary>
    private static readonly TimeSpan SessionSaveDelay = TimeSpan.FromSeconds(1);

    /// <summary>How many completed restart outcomes stay on the persistent line.</summary>
    private const int RestartHistoryLimit = 3;

    /// <summary>Reason token used for a user-triggered restart.</summary>
    private const string RestartReasonManual = "manual";

    /// <summary>System available physical memory below this fraction defers the prewarm.</summary>
    private const double SystemMemoryLowFraction = 0.10;

    /// <summary>
    /// One tab's watchdog history is kept for the slope window plus one tick; older
    /// points can never affect the decision.
    /// </summary>
    private static readonly TimeSpan WatchdogHistoryMargin = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Upper bound for the per-tab scroll capture on a session save. A wedged or
    /// script-blocking page must not delay the debounced save/crash flush forever.
    /// </summary>
    private static readonly TimeSpan SessionScrollCaptureTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Safety cap on history points per tab (10s ticks, ~10min window).</summary>
    private const int WatchdogHistoryLimit = 200;

    /// <summary>
    /// Tab id written for sampled processes the frame map attributes to no tab
    /// (browser/GPU/utility, and renderer processes without an active frame).
    /// Shared pids keep their first owning tab id and carry
    /// <c>shared=&lt;tab|tab&gt;</c> in the row's Event column.
    /// </summary>
    private const string EnvironmentTabId = "environment";

    /// <summary>Diagnostics event kind of a page longtask window row.</summary>
    private const string LongTaskKind = "LongTask";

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

    private readonly TabMemoryAggregator _memoryAggregator = new();
    private readonly List<string> _restartHistory = new();
    private readonly Dictionary<string, List<TabMemoryPoint>> _watchdogHistory = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastRestartAt = new(StringComparer.Ordinal);
    private readonly DiagnosticsLog _diagnostics = new();
    private readonly ObservableCollection<TabItemViewModel> _tabItems = [];
    private readonly ObservableCollection<BookmarkItemViewModel> _bookmarkItems = [];
    private readonly List<Bookmark> _bookmarks = [];
    private readonly Dictionary<string, int> _scrollYByTab = new(StringComparer.Ordinal);

    private CoreWebView2Environment? _environment;
    private IProcessAccounting? _processAccounting;
    private RequestBlocker? _requestBlocker;
    private IReadOnlyList<ProcessSample> _lastSamples = Array.Empty<ProcessSample>();
    private DispatcherTimer? _memoryTimer;
    private DispatcherTimer? _sessionSaveTimer;
    private bool _samplingMemory;
    private TabManager? _tabs;
    private LifecycleEngine? _lifecycle;
    private HotRestartService? _hotRestart;
    private DiagnosticsView? _diagnosticsWindow;
    private TaskManagerView? _taskManagerWindow;
    private SettingsView? _settingsWindow;
    private bool _restarting;
    private string? _renderedActiveTabId;
    private bool _closing;
    private bool _sessionSaving;
    private bool _sessionSavePending;
    private bool _windowFullscreen;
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
            HotRestartButton.IsEnabled = true;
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

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_closing)
        {
            return;
        }

        _closing = true;

        // Cancel the in-flight restart and release any prewarm controller the
        // orchestrator has not adopted yet; otherwise its renderer would outlive
        // the window (the process exit is the only other backstop).
        _hotRestart?.CancelInflight();
        _sessionSaveTimer?.Stop();
        _memoryTimer?.Stop();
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
        RefreshTabStrip();
        ScheduleSessionSave();
    }

    private void RefreshTabStrip()
    {
        if (_tabs is null)
        {
            return;
        }

        var activeId = _tabs.ActiveTabId;
        var activeChanged = !string.Equals(activeId, _renderedActiveTabId, StringComparison.Ordinal);

        _tabItems.Clear();
        foreach (var tab in _tabs.Tabs)
        {
            var title = _tabs.GetTitle(tab.TabId);
            if (string.IsNullOrWhiteSpace(title))
            {
                title = tab.Url;
            }

            var state = _lifecycle?.GetState(tab.TabId) ?? TabLifecycleState.Active;
            var (bytes, shared) = ResolveTabAttribution(tab.TabId, _lastSamples);
            _tabItems.Add(new TabItemViewModel(
                tab.TabId,
                title,
                tab.IsPinned,
                tab.TabId == activeId,
                TabBadge.Format(bytes, shared),
                CreateStateBrush(state),
                TabBadge.StateLabel(state),
                tab.IsTheaterCropped));
        }

        _renderedActiveTabId = activeId;

        var active = _tabs.ActiveTab;
        if (active is null)
        {
            Title = "轻舟 Skiff";
            return;
        }

        var activeTitle = _tabs.GetTitle(active.TabId);
        Title = string.IsNullOrWhiteSpace(activeTitle)
            ? "轻舟 Skiff"
            : $"{activeTitle} - 轻舟 Skiff";

        // Do not clobber what the user is typing; activation always refreshes.
        if (activeChanged || !AddressBar.IsKeyboardFocusWithin)
        {
            AddressBar.Text = active.Url;
        }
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

    /// <summary>
    /// R18: toggles the tab's pinned flag. The manager fires TabsChanged, which
    /// rebuilds this strip (pin marker/visual state) and schedules the session
    /// save; the lifecycle policy then keeps the pinned tab out of demotion.
    /// </summary>
    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        if (_tabs is null || sender is not FrameworkElement { Tag: string tabId })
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

    private void NewTabButton_Click(object sender, RoutedEventArgs e) => NewTab();

    /// <summary>
    /// Per-tab theatrical crop toggle (剧场裁剪): hides recommendations, the
    /// sidebar and comments through injected CSS while keeping the player. The
    /// flag lives on the tab record, so the debounced session save persists it
    /// and a restored/discarded-then-rebuilt tab comes back cropped.
    /// </summary>
    private void TheaterButton_Click(object sender, RoutedEventArgs e)
    {
        if (_tabs is null || sender is not FrameworkElement { Tag: string tabId })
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

    private void NavigateButton_Click(object sender, RoutedEventArgs e) => Navigate(AddressBar.Text);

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
            ShowShellStatus($"书签读取失败：{ex.Message}");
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
            ShowShellStatus($"书签保存失败：{ex.Message}");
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
                        tabs.CreateTab(tab.Url, tab.IsPinned, tab.TheaterCropped);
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
            ShowShellStatus($"会话恢复失败：{ex.Message}");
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

        WriteSession(snapshot);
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
                    _scrollYByTab.TryGetValue(tab.TabId, out var scrollY) ? scrollY : 0,
                    TheaterCropped: tab.IsTheaterCropped))
                .ToArray();
            WriteFileAtomically(SkiffPaths.SessionPath, SessionStore.Serialize(session));
        }
        catch (Exception ex)
        {
            // SessionStore.Save/this write throws on IO errors; surface it instead
            // of crashing and keep browsing.
            ShowShellStatus($"会话保存失败：{ex.Message}");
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
            _scrollYByTab[tabId] = await ScrollCapture.CaptureAsync(
                core,
                SessionScrollCaptureTimeout,
                message => Debug.WriteLine($"[session] tab {tabId}: {message}"));
        }
        catch (Exception ex)
        {
            // Scroll is best effort; the session still saves.
            Debug.WriteLine($"[session] tab {tabId} scroll capture failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void PruneScrollCache(TabManager tabs)
    {
        var live = new HashSet<string>(tabs.Tabs.Select(tab => tab.TabId), StringComparer.Ordinal);
        foreach (var tabId in _scrollYByTab.Keys.ToArray())
        {
            if (!live.Contains(tabId))
            {
                _scrollYByTab.Remove(tabId);
            }
        }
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
    /// One 10s-tick governance step for the active tab only: aggregate the
    /// active tab's memory, feed its history (oldest first) to
    /// <see cref="GrowthWatchdog"/> with system available memory and the 10%
    /// low-memory threshold from <c>GlobalMemoryStatusEx</c>, then start the
    /// orchestrator when a restart is warranted. Returns <c>null</c> for every
    /// guard: no active/ready tab, no playing main video, do-not-disturb,
    /// already restarting, or a non-positive memory attribution.
    /// </summary>
    /// <remarks>
    /// Second-review guards: hidden-but-audible tabs are deliberately outside the
    /// governance scope (design §12), so the watchdog never runs for them; the
    /// "勿扰" setting skips governance entirely; the restarting tab is exempt from
    /// lifecycle demotion through <see cref="LifecycleEngine.IsPrewarmExempt"/>.
    /// </remarks>
    private WatchdogTrigger? EvaluateWatchdog(IReadOnlyList<ProcessSample> samples, DateTimeOffset now)
    {
        var tabs = _tabs;
        var lifecycle = _lifecycle;
        if (tabs is null || lifecycle is null || _restarting || _closing)
        {
            return null;
        }

        var settings = lifecycle.Settings;
        if (settings.DoNotDisturb)
        {
            Debug.WriteLine("[watchdog] skipped: do-not-disturb is on");
            return null;
        }

        if (tabs.ActiveTab is not { } active)
        {
            return null;
        }

        var activeTabId = active.TabId;
        var monitor = tabs.GetMonitor(activeTabId);
        var player = monitor?.LatestState;
        if (player is null || player.Paused || tabs.GetController(activeTabId) is null)
        {
            // Only the ACTIVE tab whose probe reports a playing MAIN video is in
            // scope; a hidden audible tab must never be restarted behind the user.
            return null;
        }

        var privateBytes = ResolveTabBytes(activeTabId, samples);
        if (privateBytes <= 0)
        {
            return null;
        }

        var config = settings.Watchdog;
        var history = GetWatchdogHistory(activeTabId);
        history.Add(new TabMemoryPoint(now, privateBytes));
        PruneWatchdogHistory(now, config, tabs);

        var (availableBytes, lowMemoryThresholdBytes) = ReadSystemMemory();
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
        var pid = ResolveTabPid(activeTabId);
        Debug.WriteLine(
            $"[watchdog {DateTime.Now:HH:mm:ss}] tab {activeTabId}: {decision} ({reason}) "
            + $"bytes={privateBytes} available={availableBytes} threshold={lowMemoryThresholdBytes}");
        return new WatchdogTrigger(activeTabId, decision, reason, privateBytes, pid);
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
        _lastRestartAt[tabId] = DateTimeOffset.UtcNow;
        AppendRestartDiagnostic(tabId, reason, outcome, elapsed, privateBytes, pid);

        if (_closing)
        {
            return outcome;
        }

        var summary = $"{RestartOutcomeLabel(outcome)}（{reason}，{elapsed.TotalSeconds:F1}s）";
        RestartStatus.Text = summary;
        AppendRestartHistory(summary);
        ShowShellStatus($"热重启：{summary}");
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

    private List<TabMemoryPoint> GetWatchdogHistory(string tabId)
    {
        if (!_watchdogHistory.TryGetValue(tabId, out var history))
        {
            history = new List<TabMemoryPoint>();
            _watchdogHistory[tabId] = history;
        }

        return history;
    }

    private void PruneWatchdogHistory(DateTimeOffset now, WatchdogConfig config, TabManager tabs)
    {
        var retention = config.SlopeWindow + WatchdogHistoryMargin;
        var live = new HashSet<string>(tabs.Tabs.Select(tab => tab.TabId), StringComparer.Ordinal);

        foreach (var tabId in _watchdogHistory.Keys.ToArray())
        {
            if (!live.Contains(tabId))
            {
                _watchdogHistory.Remove(tabId);
                continue;
            }

            var history = _watchdogHistory[tabId];
            history.RemoveAll(point => point.At < now - retention);
            if (history.Count > WatchdogHistoryLimit)
            {
                history.RemoveRange(0, history.Count - WatchdogHistoryLimit);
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

    /// <summary>
    /// Memory attributed to the real tab <paramref name="tabId"/> through the
    /// per-tab frame map (<see cref="ProcessAccounting"/>). Unlike the M0
    /// prototype there is no <c>main</c> fallback: an unknown/not-yet-attributable
    /// tab reports zero instead of the whole environment aggregate.
    /// </summary>
    private long ResolveTabBytes(string tabId, IReadOnlyList<ProcessSample> samples)
    {
        if (samples.Count == 0)
        {
            return 0;
        }

        return _memoryAggregator.TabBytes(tabId, samples);
    }

    /// <summary>Old renderer pid for the diagnostics row, or 0 when unattributable.</summary>
    private int ResolveTabPid(string tabId)
    {
        var frameMap = _processAccounting?.FrameMap;
        return frameMap is not null
            && frameMap.TryGetValue(tabId, out var pids)
            && pids.Count > 0
                ? pids[0]
                : 0;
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

    /// <summary>
    /// System available physical memory and the 10% low-memory threshold in
    /// bytes, via <c>GlobalMemoryStatusEx</c>. A failed call reports "plenty
    /// available" so a missing counter can only ever fail to defer, never
    /// spuriously cold-restart.
    /// </summary>
    private static (long AvailableBytes, long LowThresholdBytes) ReadSystemMemory()
    {
        var status = new MemoryStatusEx
        {
            Length = (uint)Marshal.SizeOf<MemoryStatusEx>(),
        };

        if (!GlobalMemoryStatusEx(ref status) || status.TotalPhys == 0)
        {
            return (long.MaxValue, 1);
        }

        var total = (long)Math.Min(status.TotalPhys, long.MaxValue);
        var available = (long)Math.Min(status.AvailPhys, long.MaxValue);
        return (available, Math.Max(1L, (long)(total * SystemMemoryLowFraction)));
    }

    private void ShowRestartStatus(string line)
    {
        RestartStatus.Text = line;
        Debug.WriteLine(line);
    }

    /// <summary>
    /// Restart outcomes need a surface that survives the progress line and the 10s
    /// memory HUD update; keep the last few completed restart results visible so the
    /// real-machine validation can read them after the fact.
    /// </summary>
    private void AppendRestartHistory(string outcome)
    {
        _restartHistory.Add($"[{DateTime.Now:HH:mm:ss}] {outcome}");
        if (_restartHistory.Count > RestartHistoryLimit)
        {
            _restartHistory.RemoveAt(0);
        }

        RestartHistory.Text = string.Join(Environment.NewLine, _restartHistory);
        Debug.WriteLine($"[restart][history] {outcome}");
    }

    private void ShowShellStatus(string message)
    {
        ShellStatus.Text = $"[{DateTime.Now:HH:mm:ss}] {message}";
        Debug.WriteLine($"[shell] {message}");
    }

    private void OnTabManagerLog(string message) => Debug.WriteLine(message);

    private void OnLifecycleLog(string message) => Debug.WriteLine(message);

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
            () => _restartHistory.ToArray())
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
    /// Rewrites the in-place badge fields of the existing tab rows: memory text
    /// (shared marker) and lifecycle dot colour/label. Runs on every 10s tick and
    /// on each applied lifecycle transition.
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
            var (bytes, shared) = ResolveTabAttribution(item.TabId, _lastSamples);
            item.MemoryText = TabBadge.Format(bytes, shared);
            item.StateBrush = CreateStateBrush(state);
            item.StateLabel = TabBadge.StateLabel(state);
        }
    }

    /// <summary>
    /// Memory HUD attribution for one real tab: its mapped process bytes, with
    /// <c>*</c> when any owning pid is shared by several tabs (same-site shared
    /// renderer, iframe/worker process or WMI-fallback renderer). The task manager
    /// lists the same bytes per process and marks the shared pids. There is no
    /// <c>main</c> fallback: unattributable bytes stay on the "environment" row.
    /// </summary>
    private (long Bytes, bool Shared) ResolveTabAttribution(string tabId, IReadOnlyList<ProcessSample> samples)
    {
        if (samples.Count == 0)
        {
            return (0, false);
        }

        var frameMap = _processAccounting?.FrameMap;
        var bytes = _memoryAggregator.TabBytes(tabId, samples);
        var shared = frameMap is not null
            && frameMap.TryGetValue(tabId, out var pids)
            && pids.Any(_memoryAggregator.IsSharedPid);
        return (bytes, shared);
    }

    private static Brush CreateStateBrush(TabLifecycleState state) =>
        (Brush)new BrushConverter().ConvertFromInvariantString(TabBadge.StateColor(state))!;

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

        if (EvaluateWatchdog(samples, now) is { } trigger)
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
            _memoryAggregator.SetFrameMap(_processAccounting.FrameMap);
            var activeTabId = _tabs?.ActiveTabId;
            var tabBytes = activeTabId is null
                ? 0
                : _memoryAggregator.TabBytes(activeTabId, samples);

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
            MemoryStatus.Text = summary;
            Debug.WriteLine($"[mem {DateTime.Now:HH:mm:ss}] {summary}");
            return samples;
        }
        catch (Exception ex)
        {
            MemoryStatus.Text = $"内存采样失败：{ex.Message}";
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
        var rows = new List<DiagRow>(samples.Count + 4);
        var frameMap = _processAccounting?.FrameMap ?? new Dictionary<string, IReadOnlyList<int>>();

        foreach (var sample in samples)
        {
            var owners = new List<string>();
            foreach (var (tabId, pids) in frameMap)
            {
                foreach (var pid in pids)
                {
                    if (pid == sample.Pid)
                    {
                        owners.Add(tabId);
                        break;
                    }
                }
            }

            var tab = owners.Count > 0 ? owners[0] : EnvironmentTabId;
            var detail = owners.Count > 1
                ? "shared=" + string.Join("|", owners)
                : string.Empty;
            rows.Add(new DiagRow(at, tab, sample.Pid, sample.Kind.ToString(), sample.PrivateBytes, detail));
        }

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
                rows.Add(new DiagRow(
                    at,
                    tab.TabId,
                    pid,
                    LongTaskKind,
                    0,
                    $"count={count},totalMs={totalMs.ToString("F1", CultureInfo.InvariantCulture)}"));
            }
        }

        _diagnostics.Append(rows);
    }

    private static string FormatMegabytes(long bytes) =>
        (bytes / (1024.0 * 1024.0)).ToString("F1", CultureInfo.InvariantCulture) + " MB";

    /// <summary>One watchdog decision that should start a restart on the next step.</summary>
    private readonly record struct WatchdogTrigger(
        string TabId,
        RestartDecision Decision,
        string Reason,
        long PrivateBytes,
        int Pid);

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
}

/// <summary>Tab-strip row. Rebuilt from <see cref="TabManager.Tabs"/> on every change.</summary>
public sealed class TabItemViewModel : INotifyPropertyChanged
{
    private string _memoryText;
    private Brush _stateBrush;
    private string _stateLabel;

    public TabItemViewModel(
        string tabId,
        string title,
        bool isPinned,
        bool isActive,
        string memoryText,
        Brush stateBrush,
        string stateLabel,
        bool isTheaterCropped = false)
    {
        TabId = tabId;
        // The title carries the pin marker so pinned tabs stay recognisable even
        // at a glance (R18 visual indicator).
        Title = isPinned ? "📌 " + title : title;
        IsPinned = isPinned;
        IsActive = isActive;
        IsTheaterCropped = isTheaterCropped;
        _memoryText = memoryText;
        _stateBrush = stateBrush;
        _stateLabel = stateLabel;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string TabId { get; }

    public string Title { get; }

    public bool IsPinned { get; }

    public bool IsActive { get; }

    /// <summary>Whether the tab's theatrical crop (剧场裁剪) is enabled.</summary>
    public bool IsTheaterCropped { get; }

    /// <summary>Per-tab MB text updated in place every 10s (with the shared marker).</summary>
    public string MemoryText
    {
        get => _memoryText;
        set => Set(ref _memoryText, value);
    }

    /// <summary>Lifecycle state dot colour.</summary>
    public Brush StateBrush
    {
        get => _stateBrush;
        set => Set(ref _stateBrush, value);
    }

    /// <summary>Lifecycle state label shown as the dot's tooltip.</summary>
    public string StateLabel
    {
        get => _stateLabel;
        set => Set(ref _stateLabel, value);
    }

    private void Set<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

/// <summary>Bookmark-bar row; <see cref="Url"/> is passed to navigation on click.</summary>
public sealed class BookmarkItemViewModel(string title, string url)
{
    public string Title { get; } = string.IsNullOrWhiteSpace(title) ? url : title;

    public string Url { get; } = url;
}
