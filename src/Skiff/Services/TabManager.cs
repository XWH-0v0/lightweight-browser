using System.Diagnostics;
using System.Globalization;
using Microsoft.Web.WebView2.Core;
using Skiff.Core.Navigation;
using Skiff.Core.Shell;
using DrawingRectangle = System.Drawing.Rectangle;

namespace Skiff.Services;

/// <summary>
/// One tab as exposed to the rest of the shell and to later lifecycle/restart
/// tasks: a stable id, the current URL, the pinned flag that session restore
/// must preserve and the per-tab theatrical crop flag. The record is immutable;
/// a tab's URL or flags change replaces it.
/// </summary>
/// <param name="IsTheaterCropped">
/// Whether the tab currently hides recommendations/sidebar/comments through the
/// injected theater-crop CSS. Persisted with the session; an additive optional
/// positional parameter (ruling R23) so existing construction sites keep
/// compiling.
/// </param>
public record TabRecord(
    string TabId,
    string Url,
    bool IsPinned,
    bool IsTheaterCropped = false);

/// <summary>
/// Owns the tab list and exactly one <see cref="CoreWebView2Controller"/> per
/// tab. All controllers are created through <see cref="WebView2Host"/> (one
/// shared environment, one browser process group) and parented to the single
/// <see cref="BrowserSurface"/> HWND.
///
/// Contract (Task 9/11/12 consume this):
/// <list type="bullet">
/// <item><see cref="CreateTab(string)"/> rejects a null/empty/whitespace URL with
/// <see cref="ArgumentException"/> and returns immediately; the controller is
/// created asynchronously, so <see cref="GetController"/> returns <c>null</c>
/// until that tab finishes initializing. A tab whose controller fails to
/// initialize stays in the list (with its URL) so the user can retry/reload.</item>
/// <item><see cref="CloseTab"/> disposes the tab's monitor and controller; an
/// unknown tab id is a no-op (closing is idempotent).</item>
/// <item><see cref="ActivateTab"/> only swaps controller visibility and focus —
/// no page is reloaded. An unknown tab id throws <see cref="ArgumentException"/>.</item>
/// <item><see cref="DiscardTab"/> and <see cref="RebuildTabAsync"/> are the
/// minimal lifecycle additions (Task 9 R20): a discarded tab keeps its entry and
/// URL but loses its controller; rebuild creates a fresh controller from the same
/// shared environment, navigates the stored URL and restores the captured scroll.</item>
/// <item><see cref="TabsChanged"/> fires on create/close/activate/URL/title
/// changes and drives both the tab-strip refresh and the debounced session save.</item>
/// </list>
/// Must be used on the WPF UI thread: WebView2 controllers are UI-thread affine.
/// </summary>
public sealed class TabManager : IDisposable
{
    /// <summary>URL used for a new empty tab (Ctrl+T); still a valid non-blank URL.</summary>
    public const string BlankUrl = "about:blank";

    private const string LoadingTitle = "新标签";

    private readonly BrowserSurface _surface;
    private readonly Action<string> _log;
    private readonly RequestBlocker? _requestBlocker;
    private readonly List<TabEntry> _entries = [];
    private readonly OnceGuard<CoreWebView2Controller> _eventsAttached = new();
    private string? _activeTabId;
    private bool _disposed;

    /// <param name="surface">The HWND-backed browser area; its window must be created (window loaded) before the first tab is created.</param>
    /// <param name="log">Optional diagnostic sink (Debug output by default).</param>
    /// <param name="requestBlocker">
    /// Optional request-interception owner. When supplied, every controller the
    /// manager creates (initial tab and rebuild) gets the blocklist filter before
    /// its first navigation, and <see cref="AdoptController"/> proves the
    /// hot-restart prewarm was covered too.
    /// </param>
    public TabManager(BrowserSurface surface, Action<string>? log = null, RequestBlocker? requestBlocker = null)
    {
        _surface = surface ?? throw new ArgumentNullException(nameof(surface));
        _log = log ?? (message => Debug.WriteLine(message));
        _requestBlocker = requestBlocker;
        _surface.LayoutChanged += Surface_LayoutChanged;
    }

    /// <summary>
    /// Raised whenever the set of tabs, the active tab, a tab URL or a tab title
    /// changed. The session writer listens to it (debounced by the caller).
    /// </summary>
    public event Action? TabsChanged;

    /// <summary>
    /// Raised for every WebView2 accelerator key press (Ctrl/Alt combos and keys
    /// that do not map to a character, e.g. F5) while web content has focus. The
    /// shell handles its shortcuts here and sets
    /// <see cref="CoreWebView2AcceleratorKeyPressedEventArgs.Handled"/>.
    /// </summary>
    public event Action<CoreWebView2AcceleratorKeyPressedEventArgs>? AcceleratorKeyPressed;

    /// <summary>
    /// Raised when a tab's document enters/leaves element fullscreen
    /// (<c>CoreWebView2.ContainsFullScreenElement</c>). The shell adapts its
    /// chrome and window geometry; without a host subscriber the runtime
    /// refuses the page's requestFullscreen (final batch: bilibili 全屏 fell
    /// back to 网页全屏).
    /// </summary>
    public event Action<string, bool>? FullScreenChanged;

    /// <summary>
    /// Raised when a tab starts (true) or finishes (false) a real navigation.
    /// Same-document SPA navigations raise no NavigationStarting and therefore
    /// no event — the load progress bar stays quiet, Chrome-like.
    /// </summary>
    public event Action<string, bool>? LoadingChanged;

    /// <summary>
    /// Navigation timestamps of one tab for the load progress model; unknown
    /// tabs and discarded tabs report (null, null) = no bar.
    /// </summary>
    public (DateTimeOffset? Started, DateTimeOffset? Completed) GetLoadTimes(string tabId)
    {
        var entry = Find(tabId);
        return entry is null ? (null, null) : (entry.LoadStartedAt, entry.LoadCompletedAt);
    }

    /// <summary>Ordered snapshot of the tab list.</summary>
    public IReadOnlyList<TabRecord> Tabs => _entries.Select(entry => entry.Record).ToArray();

    /// <summary>The tab whose controller is currently visible, or <c>null</c> when there are no tabs.</summary>
    public TabRecord? ActiveTab => Find(_activeTabId)?.Record;

    /// <summary>Id of the active tab, or <c>null</c> when there are no tabs.</summary>
    public string? ActiveTabId => _activeTabId;

    public int Count => _entries.Count;

    /// <summary>The WPF browser area; the hot-restart service creates prewarm controllers in it.</summary>
    public BrowserSurface Surface => _surface;

    /// <summary>
    /// Creates a tab and starts loading <paramref name="url"/>. Throws
    /// <see cref="ArgumentException"/> for a null/empty/whitespace URL (a tab
    /// without a URL cannot be session-restored and cannot be navigated).
    /// </summary>
    public TabRecord CreateTab(string url) => CreateTab(url, isPinned: false, theaterCropped: false);

    /// <summary>
    /// Creates a tab, optionally restoring its pinned flag. The overload exists
    /// for session restore; normal user-created tabs are not pinned.
    /// </summary>
    public TabRecord CreateTab(string url, bool isPinned) =>
        CreateTab(url, isPinned, theaterCropped: false);

    /// <summary>
    /// Creates a tab with both persisted flags. The theater crop is applied once
    /// the controller exists (immediately and again after every navigation), so
    /// a restored cropped tab comes back cropped. <paramref name="scrollY"/> is
    /// the persisted vertical offset restored once the first navigation
    /// completes; existing callers keep the default of 0 (no restore).
    /// </summary>
    public TabRecord CreateTab(string url, bool isPinned, bool theaterCropped, int scrollY = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ThrowIfDisposed();

        var entry = AddEntry(url, isPinned, theaterCropped, scrollY);
        _ = InitializeTabAsync(entry);
        return entry.Record;
    }

    /// <summary>
    /// Creates the tab entry (id, record, list slot, first-tab activation) and
    /// fires <see cref="TabsChanged"/> WITHOUT starting controller
    /// initialization. Shared by <see cref="CreateTab(string,bool,bool,int)"/>
    /// and the new-window path, which initializes its controller itself because
    /// the SDK hands the unnavigated CoreWebView2 to the runtime.
    /// </summary>
    private TabEntry AddEntry(string url, bool isPinned, bool theaterCropped, int scrollY)
    {
        var entry = new TabEntry(new TabRecord(Guid.NewGuid().ToString("N"), url, isPinned, theaterCropped))
        {
            Title = url,
            PendingScrollY = Math.Max(0, scrollY),
        };
        _entries.Add(entry);
        if (_activeTabId is null)
        {
            _activeTabId = entry.Record.TabId;
        }

        Log($"tab {entry.Record.TabId} created: {url} (pinned={isPinned}, theater={theaterCropped})");
        TabsChanged?.Invoke();
        return entry;
    }

    /// <summary>
    /// Closes a tab, disposing its controller (the point of per-tab controllers:
    /// leaked renderers/workers/JS heap die with it). Unknown ids are ignored so
    /// a stale UI click cannot crash the shell. When the active tab is closed the
    /// neighbour at the same index (else the previous one) is activated.
    /// </summary>
    public void CloseTab(string tabId)
    {
        if (string.IsNullOrWhiteSpace(tabId))
        {
            return;
        }

        ThrowIfDisposed();

        var index = _entries.FindIndex(entry => entry.Record.TabId == tabId);
        if (index < 0)
        {
            return;
        }

        var entry = _entries[index];
        entry.Closed = true;
        _entries.RemoveAt(index);
        DisposeEntry(entry);
        Log($"tab {tabId} closed");

        if (_activeTabId == tabId)
        {
            var next = _entries.Count == 0 ? null : _entries[Math.Min(index, _entries.Count - 1)];
            _activeTabId = next?.Record.TabId;
            if (next?.Controller is not null)
            {
                ShowController(next);
            }
        }

        TabsChanged?.Invoke();
    }

    /// <summary>
    /// Makes <paramref name="tabId"/> the visible tab. Activation is a visibility
    /// swap only: the page keeps running and is never reloaded.
    /// </summary>
    public void ActivateTab(string tabId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);
        ThrowIfDisposed();

        var entry = RequireEntry(tabId);
        if (_activeTabId == tabId)
        {
            return;
        }

        _activeTabId = tabId;
        foreach (var candidate in _entries)
        {
            if (candidate.Controller is null)
            {
                continue;
            }

            if (candidate == entry)
            {
                ShowController(candidate);
            }
            else
            {
                candidate.Controller.IsVisible = false;
            }
        }

        Log($"tab {tabId} activated");
        TabsChanged?.Invoke();
    }

    /// <summary>
    /// The tab's controller, or <c>null</c> while it is still initializing or
    /// after it failed to initialize.
    /// </summary>
    public CoreWebView2Controller? GetController(string tabId) => Find(tabId)?.Controller;

    /// <summary>The tab's CoreWebView2, or <c>null</c> while it is not ready.</summary>
    public CoreWebView2? GetCore(string tabId) => Find(tabId)?.Controller?.CoreWebView2;

    /// <summary>The monitor probe attached to the tab, or <c>null</c> while it is not ready.</summary>
    public MonitorScript? GetMonitor(string tabId) => Find(tabId)?.Monitor;

    /// <summary>
    /// Broadcasts the current theme's native host background to every live
    /// controller, so a tab created/rebuilt in the dark theme never paints the
    /// default white surface behind its page. Called by the shell when
    /// <see cref="ThemeManager.Changed"/> fires; discarded tabs have no
    /// controller and are skipped.
    /// </summary>
    public void ApplyThemeToAllControllers()
    {
        if (_disposed)
        {
            return;
        }

        foreach (var entry in _entries)
        {
            ApplyHostBackground(entry.Controller);
        }
    }

    /// <summary>
    /// Sets <see cref="CoreWebView2Controller.DefaultBackgroundColor"/> to
    /// <see cref="ThemeManager.HostBackgroundColor"/> (converted from the WPF
    /// media colour to the WebView2 drawing colour). Best effort: a controller
    /// that closed concurrently must not fail a tab operation or a theme switch.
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

    /// <summary>
    /// Tab id → main frame id (<c>CoreWebView2.FrameId</c>) for every tab with a
    /// live controller. <see cref="ProcessAccounting"/> joins each renderer's
    /// <c>AssociatedFrameInfos</c> against this map to attribute shared-environment
    /// processes to tabs. A tab whose id is still <c>0</c> (WebView2 reports 0
    /// before its first navigation) is included with 0 so it still receives
    /// shared processes. Reading this property retries the capture for any tab
    /// whose navigation events were missed, so it must be read on the UI thread.
    /// </summary>
    public IReadOnlyDictionary<string, uint> MainFrameIds
    {
        get
        {
            var map = new Dictionary<string, uint>(_entries.Count, StringComparer.Ordinal);
            foreach (var entry in _entries)
            {
                var core = entry.Controller?.CoreWebView2;
                if (core is null)
                {
                    continue;
                }

                TryCaptureMainFrameId(entry, core);
                map[entry.Record.TabId] = entry.MainFrameId;
            }

            return map;
        }
    }

    /// <summary>
    /// Installs the shared request-blocker filter on <paramref name="core"/>. The
    /// hot-restart prewarm controller is created outside this class, so it calls
    /// this seam after creation and before navigation; the call is idempotent.
    /// </summary>
    public void EnsureRequestBlocker(CoreWebView2 core, string tabId)
    {
        _requestBlocker?.EnsureInstalled(core, tabId);
    }

    /// <summary>
    /// Sets the tab's pinned flag. Pinned tabs are exempt from lifecycle demotion
    /// (the lifecycle policy checks the flag on every tick) and the change fires
    /// <see cref="TabsChanged"/> so the shell persists it with the session.
    /// Returns <c>false</c> for an unknown tab id.
    /// </summary>
    public bool SetPinned(string tabId, bool isPinned)
    {
        ThrowIfDisposed();

        var entry = Find(tabId);
        if (entry is null)
        {
            return false;
        }

        if (entry.Record.IsPinned == isPinned)
        {
            return true;
        }

        entry.Record = entry.Record with { IsPinned = isPinned };
        Log($"tab {tabId} pinned={isPinned}");
        TabsChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// Turns the tab's theatrical crop on or off. The flag is kept in the tab
    /// record (so the session persists it and it survives discard/rebuild), and
    /// a live controller applies/removes the CSS immediately; a discarded tab
    /// gets it on rebuild. Returns <c>false</c> for an unknown tab id.
    /// </summary>
    public bool SetTheaterCrop(string tabId, bool enabled)
    {
        ThrowIfDisposed();

        var entry = Find(tabId);
        if (entry is null)
        {
            return false;
        }

        if (entry.Record.IsTheaterCropped == enabled)
        {
            return true;
        }

        entry.Record = entry.Record with { IsTheaterCropped = enabled };
        Log($"tab {tabId} theater-crop={enabled}");
        TabsChanged?.Invoke();
        if (entry.TheaterCrop is { } injector)
        {
            // The flag is the source of truth; a failed injection is logged by
            // the injector and retried on the next navigation.
            _ = injector.SetEnabledAsync(enabled);
        }

        return true;
    }

    /// <summary>
    /// Releases the tab's controller/monitor while keeping its tab entry (URL,
    /// title, pinned flag) for a later <see cref="RebuildTabAsync"/>. This is the
    /// lifecycle engine's <see cref="Core.Lifecycle.TabLifecycleState.Discarded"/>
    /// action: the renderer/workers/JS heap die with the controller, but the
    /// user still sees the tab. The active tab is never discarded (returns
    /// <c>false</c>); an unknown or already-discarded tab is a no-op.
    /// </summary>
    public bool DiscardTab(string tabId) => DiscardTab(tabId, allowActive: false);

    /// <summary>
    /// Releases the tab's controller/monitor. <paramref name="allowActive"/>
    /// exists for the Task 11 cold-restart fallback: a tab that must be rebuilt in
    /// place is briefly active with no controller, and the immediate
    /// <see cref="RebuildTabAsync"/> re-creates it before the user interacts. The
    /// lifecycle engine still calls the default overload, which refuses the active
    /// tab.
    /// </summary>
    public bool DiscardTab(string tabId, bool allowActive)
    {
        ThrowIfDisposed();

        var entry = Find(tabId);
        if (entry is null || entry.Controller is null)
        {
            return false;
        }

        if (!allowActive && IsActive(entry))
        {
            // Lifecycle policy never demotes the active tab; refuse defensively.
            Log($"tab {tabId} discard refused: tab is active");
            return false;
        }

        DisposeEntry(entry);
        entry.Discarded = true;
        entry.LoadStartedAt = null;
        entry.LoadCompletedAt = null;
        Log($"tab {tabId} discarded: controller released, entry kept ({entry.Record.Url})");
        TabsChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// Rebuilds a discarded tab's controller and navigates it back to its stored
    /// URL, optionally restoring <paramref name="scrollY"/> once the page has
    /// loaded. The controller is created on <see cref="TabManager.BlankUrl"/>
    /// first so the monitor probe is installed before the real navigation and
    /// the scroll restore handler cannot miss the load event.
    /// Returns <c>true</c> when the controller was rebuilt and navigation
    /// started; on failure the tab stays discarded so the next activation tick
    /// can retry.
    /// </summary>
    public async Task<bool> RebuildTabAsync(string tabId, int scrollY)
    {
        ThrowIfDisposed();

        var entry = RequireEntry(tabId);
        if (entry.Controller is not null)
        {
            return true;
        }

        CoreWebView2Controller? controller = null;
        MonitorScript? monitor = null;
        try
        {
            controller = await WebView2Host.CreateControllerAsync(
                _surface.BrowserHostHwnd,
                BlankUrl,
                core => EnsureRequestBlocker(core, entry.Record.TabId));
            // The theme's native host background exists before the first paint;
            // setting it after the initial about:blank navigation is still early
            // enough because no page content has rendered yet.
            ApplyHostBackground(controller);
            if (entry.Closed || _disposed)
            {
                CloseController(controller);
                return false;
            }

            var core = controller.CoreWebView2
                ?? throw new InvalidOperationException("WebView2 controller has no CoreWebView2 instance.");
            TryCaptureMainFrameId(entry, core);
            monitor = new MonitorScript(core);
            await monitor.InstallAsync();
            if (entry.Closed || _disposed)
            {
                monitor.Dispose();
                CloseController(controller);
                return false;
            }

            entry.Controller = controller;
            entry.Monitor = monitor;
            entry.TheaterCrop = new TheaterCropInjector(core, _log);
            entry.Discarded = false;
            AttachControllerEvents(entry, controller);
            ApplyGeometry(controller);
            if (IsActive(entry))
            {
                // Same rule as initial tab creation: do not steal keyboard focus
                // from the address bar while an offscreen load is in flight.
                ShowController(entry, moveFocus: false);
            }
            else
            {
                controller.IsVisible = false;
            }

            // The crop is installed before the real navigation so the first
            // document of the rebuilt page already carries it.
            await ApplyTheaterCropIfEnabledAsync(entry);

            if (scrollY > 0)
            {
                ScheduleScrollRestore(core, scrollY);
            }

            core.Navigate(entry.Record.Url);
            Log($"tab {tabId} rebuilt: {entry.Record.Url} (scrollY={scrollY})");
            TabsChanged?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            Log($"tab {tabId} rebuild failed: {ex.GetType().Name}: {ex.Message}");
            if (monitor is not null)
            {
                try
                {
                    monitor.Dispose();
                }
                catch (Exception monitorEx)
                {
                    Log($"tab {tabId} rebuild monitor dispose failed: {monitorEx.Message}");
                }
            }

            CloseController(controller);
            ReleaseTheaterCrop(entry);
            if (!entry.Closed && !_disposed)
            {
                entry.Controller = null;
                entry.Monitor = null;
                entry.Discarded = true;
                entry.Title = "重建失败";
                TabsChanged?.Invoke();
            }

            return false;
        }
    }

    /// <summary>
    /// One-shot post-load scroll restore for a rebuilt tab. The controller was
    /// created on <see cref="BlankUrl"/> before the real navigation, so the first
    /// completion event can belong to that throwaway document; the target
    /// navigation is identified by id and only its completion restores scroll.
    /// Best effort: a page that blocks script or navigates away simply keeps its
    /// own scroll.
    /// </summary>
    private void ScheduleScrollRestore(CoreWebView2 core, int scrollY)
    {
        ulong targetNavigationId = 0;
        var targetStarted = false;

        void OnStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
        {
            if (string.Equals(e.Uri, BlankUrl, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            targetStarted = true;
            targetNavigationId = e.NavigationId;
        }

        void OnCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (!targetStarted || e.NavigationId != targetNavigationId)
            {
                return;
            }

            core.NavigationStarting -= OnStarting;
            core.NavigationCompleted -= OnCompleted;
            if (!e.IsSuccess)
            {
                return;
            }

            _ = RestoreScrollAsync(core, scrollY);
        }

        core.NavigationStarting += OnStarting;
        core.NavigationCompleted += OnCompleted;
    }

    private async Task RestoreScrollAsync(CoreWebView2 core, int scrollY)
    {
        try
        {
            await core.ExecuteScriptAsync(
                $"window.scrollTo(0, {scrollY.ToString(CultureInfo.InvariantCulture)});");
            // Re-arm the debounced session save now that the offset is applied: a
            // close before the next capture would otherwise persist the pre-restore
            // value. Save itself never raises TabsChanged, so this cannot loop.
            TabsChanged?.Invoke();
        }
        catch (Exception ex)
        {
            // A page that is already gone or blocks script needs no retry.
            Log($"scroll restore failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Display title of the tab (page title, falling back to its URL); empty for
    /// an unknown tab id.
    /// </summary>
    public string GetTitle(string tabId) => Find(tabId)?.Title ?? string.Empty;

    /// <summary>
    /// Replaces the tab's controller/monitor after a hot restart. The service
    /// has already disposed the previous controller, so the manager only rewires
    /// its own references and event handlers.
    /// </summary>
    /// <param name="moveFocus">
    /// Move keyboard focus into the new view. Task 11 passes <c>false</c> when the
    /// user's focus was outside the browser area (e.g. in the address bar) so an
    /// automatic restart cannot steal it.
    /// </param>
    public void AdoptController(
        string tabId,
        CoreWebView2Controller controller,
        MonitorScript monitor,
        bool moveFocus = true)
    {
        ArgumentNullException.ThrowIfNull(controller);
        ArgumentNullException.ThrowIfNull(monitor);
        ThrowIfDisposed();

        var entry = RequireEntry(tabId);
        var core = controller.CoreWebView2
            ?? throw new InvalidOperationException("WebView2 controller has no CoreWebView2 instance.");
        // Defensive seam for the hot-restart prewarm: the service installs before
        // its navigation, and this call proves adoption never leaves a live
        // controller without the filter (idempotent).
        EnsureRequestBlocker(core, tabId);
        entry.Controller = controller;
        entry.Monitor = monitor;
        entry.MainFrameId = 0;
        TryCaptureMainFrameId(entry, core);
        entry.TheaterCrop?.Dispose();
        entry.TheaterCrop = new TheaterCropInjector(core, _log);
        entry.Discarded = false;
        AttachControllerEvents(entry, controller);
        entry.Title = TitleFrom(core, entry.Record.Url);
        ApplyGeometry(controller);
        if (IsActive(entry))
        {
            ShowController(entry, moveFocus);
        }
        else
        {
            controller.IsVisible = false;
        }

        SyncRecordFromCore(entry);
        if (entry.Record.IsTheaterCropped && entry.TheaterCrop is { } crop)
        {
            // Adoption happens after the swapped page is already loaded, so the
            // crop is re-applied to the live document.
            _ = crop.SetEnabledAsync(true);
        }

        Log($"tab {tabId} adopted restarted controller");
        TabsChanged?.Invoke();
    }

    /// <summary>
    /// Disposes every tab controller/monitor. Called when the window closes so the
    /// shared WebView2 browser process shuts down instead of staying alive.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _surface.LayoutChanged -= Surface_LayoutChanged;
        foreach (var entry in _entries)
        {
            entry.Closed = true;
            DisposeEntry(entry);
        }

        _entries.Clear();
        _activeTabId = null;
    }

    private async Task InitializeTabAsync(TabEntry entry)
    {
        CoreWebView2Controller? controller = null;
        MonitorScript? monitor = null;
        try
        {
            controller = await WebView2Host.CreateControllerAsync(
                _surface.BrowserHostHwnd,
                entry.Record.Url,
                core =>
                {
                    EnsureRequestBlocker(core, entry.Record.TabId);
                    // The restore hook must be installed before core.Navigate(url)
                    // so the first navigation's events are observed. A pending
                    // offset is consumed once; later navigations keep their own
                    // scroll position.
                    if (entry.PendingScrollY > 0)
                    {
                        ScheduleScrollRestore(core, entry.PendingScrollY);
                        entry.PendingScrollY = 0;
                    }
                });
            // Same host background as a rebuilt tab: no white flash behind the
            // first navigation in the dark theme.
            ApplyHostBackground(controller);
            if (entry.Closed || _disposed)
            {
                CloseController(controller);
                return;
            }

            var core = controller.CoreWebView2
                ?? throw new InvalidOperationException("WebView2 controller has no CoreWebView2 instance.");
            TryCaptureMainFrameId(entry, core);
            monitor = new MonitorScript(core);
            await monitor.InstallAsync();
            if (entry.Closed || _disposed)
            {
                monitor.Dispose();
                CloseController(controller);
                return;
            }

            entry.Controller = controller;
            entry.Monitor = monitor;
            entry.TheaterCrop = new TheaterCropInjector(core, _log);
            AttachControllerEvents(entry, controller);
            entry.Title = TitleFrom(core, entry.Record.Url);
            ApplyGeometry(controller);
            if (IsActive(entry))
            {
                // Do not take keyboard focus here: initialization completes while
                // the user may already be typing in the address bar (Ctrl+T).
                ShowController(entry, moveFocus: false);
            }
            else
            {
                controller.IsVisible = false;
            }

            SyncRecordFromCore(entry);
            await ApplyTheaterCropIfEnabledAsync(entry);
            Log($"tab {entry.Record.TabId} ready: {entry.Record.Url}");
            TabsChanged?.Invoke();
        }
        catch (Exception ex)
        {
            // One tab failing to initialize (e.g. the environment died) must not
            // take the shell down; keep the tab record so the user can close it.
            Log($"tab {entry.Record.TabId} initialization failed: {ex.GetType().Name}: {ex.Message}");
            if (monitor is not null)
            {
                try
                {
                    monitor.Dispose();
                }
                catch (Exception monitorEx)
                {
                    Log($"tab {entry.Record.TabId} monitor dispose failed: {monitorEx.Message}");
                }
            }

            CloseController(controller);
            ReleaseTheaterCrop(entry);
            if (!entry.Closed && !_disposed)
            {
                entry.Title = "初始化失败";
                TabsChanged?.Invoke();
            }
        }
    }

    private void AttachControllerEvents(TabEntry entry, CoreWebView2Controller controller)
    {
        // Exactly once per controller reference: a hot-restart rollback re-adopts
        // the SAME still-live controller, and a second event set would open two
        // tabs per new-window click and close two tabs per Ctrl+W (final-review
        // F2). The handlers capture the tab entry, which survives re-adoption.
        if (!_eventsAttached.TryMark(controller))
        {
            Log($"tab {entry.Record.TabId} events already attached to this controller; skip");
            return;
        }

        var core = controller.CoreWebView2!;
        core.SourceChanged += (_, _) =>
        {
            TryCaptureMainFrameId(entry, core);
            OnSourceChanged(entry);
        };
        // FrameId is only valid from the first navigation on; retry on completion
        // so a tab that started on about:blank is attributable once it loads.
        core.NavigationCompleted += (_, _) => TryCaptureMainFrameId(entry, core);
        core.DocumentTitleChanged += (_, _) => OnTitleChanged(entry);
        // Every new-window request (target=_blank anchors, window.open) becomes
        // a tab in this window. Without this handler WebView2's default is a
        // stray top-level popup window — the bilibili "windows keep piling up"
        // bug. Attached here so initial creation, rebuild and hot-restart
        // adoption all cover it.
        core.NewWindowRequested += (_, e) => OnNewWindowRequested(e);
        core.ContainsFullScreenElementChanged += (_, _) => OnFullScreenChanged(entry, core);
        core.NavigationStarting += (_, _) =>
        {
            if (entry.Closed || _disposed)
            {
                return;
            }

            entry.LoadStartedAt = DateTimeOffset.UtcNow;
            entry.LoadCompletedAt = null;
            LoadingChanged?.Invoke(entry.Record.TabId, true);
        };
        core.NavigationCompleted += (_, _) =>
        {
            if (entry.Closed || _disposed)
            {
                return;
            }

            entry.LoadCompletedAt = DateTimeOffset.UtcNow;
            LoadingChanged?.Invoke(entry.Record.TabId, false);
        };
        controller.AcceleratorKeyPressed += (_, e) => OnAcceleratorKeyPressed(entry, e);
    }

    private void OnFullScreenChanged(TabEntry entry, CoreWebView2 core)
    {
        if (entry.Closed || _disposed)
        {
            return;
        }

        bool contains;
        try
        {
            contains = core.ContainsFullScreenElement;
        }
        catch (Exception ex)
        {
            Log($"tab {entry.Record.TabId} fullscreen state read failed: {ex.GetType().Name}: {ex.Message}");
            return;
        }

        Log($"tab {entry.Record.TabId} fullscreen element={contains}");
        FullScreenChanged?.Invoke(entry.Record.TabId, contains);
    }

    /// <summary>
    /// Grace period for the runtime to start navigating the CoreWebView2 handed
    /// to <c>NewWindowRequestedEventArgs.NewWindow</c> before the fallback
    /// navigation fires (see <see cref="WatchNewWindowNavigationAsync"/>).
    /// </summary>
    private static readonly TimeSpan NewWindowNavigationGrace = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Routes one new-window request into a new foreground tab of this window.
    /// The deferral keeps the opener's script blocked until the new tab's
    /// controller exists, so <c>window.open</c> still returns a live WindowProxy
    /// (sites that write into the opened window keep working).
    /// </summary>
    private void OnNewWindowRequested(CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (_disposed)
        {
            return;
        }

        var uri = NewWindowPolicy.ResolveTargetUri(e.Uri);
        var entry = AddEntry(uri, isPinned: false, theaterCropped: false, scrollY: 0);
        ActivateTab(entry.Record.TabId);
        var deferral = e.GetDeferral();
        _ = InitializeNewWindowTabAsync(entry, uri, e, deferral);
    }

    /// <summary>
    /// Initializes the tab created for a new-window request. SDK ordering
    /// contract: the document-created script must be installed BEFORE setting
    /// <c>e.NewWindow</c>, the WebResourceRequested filter AFTER it, and the
    /// provided CoreWebView2 must be unnavigated — the runtime navigates it to
    /// the requested URI once the deferral completes. Every exit path completes
    /// the deferral; a failure must never leave the opener's script blocked.
    /// </summary>
    private async Task InitializeNewWindowTabAsync(
        TabEntry entry,
        string uri,
        CoreWebView2NewWindowRequestedEventArgs e,
        CoreWebView2Deferral deferral)
    {
        CoreWebView2Controller? controller = null;
        MonitorScript? monitor = null;
        try
        {
            controller = await WebView2Host.CreateUnnavigatedControllerAsync(_surface.BrowserHostHwnd);
            ApplyHostBackground(controller);
            if (entry.Closed || _disposed)
            {
                CloseController(controller);
                return;
            }

            var core = controller.CoreWebView2
                ?? throw new InvalidOperationException("WebView2 controller has no CoreWebView2 instance.");
            monitor = new MonitorScript(core);
            await monitor.InstallAsync();
            if (entry.Closed || _disposed)
            {
                monitor.Dispose();
                CloseController(controller);
                return;
            }

            entry.Controller = controller;
            entry.Monitor = monitor;
            entry.TheaterCrop = new TheaterCropInjector(core, _log);
            AttachControllerEvents(entry, controller);
            ApplyGeometry(controller);
            e.NewWindow = core;
            EnsureRequestBlocker(core, entry.Record.TabId);
            if (IsActive(entry))
            {
                // A user-clicked link focuses the new tab (Chrome parity); a
                // script-opened window must not steal focus from the shell.
                ShowController(entry, moveFocus: e.IsUserInitiated);
            }
            else
            {
                controller.IsVisible = false;
            }

            entry.Title = TitleFrom(core, entry.Record.Url);
            Log($"tab {entry.Record.TabId} opened from new-window request: {uri}");
            TabsChanged?.Invoke();
            _ = WatchNewWindowNavigationAsync(entry, core, uri);
        }
        catch (Exception ex)
        {
            Log($"tab {entry.Record.TabId} new-window initialization failed: {ex.GetType().Name}: {ex.Message}");
            if (monitor is not null)
            {
                try
                {
                    monitor.Dispose();
                }
                catch (Exception monitorEx)
                {
                    Log($"tab {entry.Record.TabId} new-window monitor dispose failed: {monitorEx.Message}");
                }
            }

            CloseController(controller);
            ReleaseTheaterCrop(entry);
            if (!entry.Closed && !_disposed)
            {
                entry.Controller = null;
                entry.Monitor = null;
                entry.Title = "初始化失败";
                TabsChanged?.Invoke();
            }
        }
        finally
        {
            deferral.Complete();
        }
    }

    /// <summary>
    /// Safety net for the new-window path: the runtime is expected to navigate
    /// the provided <c>e.NewWindow</c> itself; if no navigation started within
    /// the grace period the tab would sit on a dead blank page, so navigate it
    /// to the resolved URI. Best effort and logged when it fires.
    /// </summary>
    private async Task WatchNewWindowNavigationAsync(TabEntry entry, CoreWebView2 core, string uri)
    {
        var navigated = false;
        void OnStarting(object? sender, CoreWebView2NavigationStartingEventArgs args) => navigated = true;
        core.NavigationStarting += OnStarting;
        try
        {
            // No ConfigureAwait: the continuation must stay on the UI thread
            // that owns the controller.
            await Task.Delay(NewWindowNavigationGrace);
        }
        finally
        {
            core.NavigationStarting -= OnStarting;
        }

        if (!NewWindowPolicy.ShouldFallbackNavigate(uri, navigated)
            || entry.Closed || _disposed || !ReferenceEquals(entry.Controller?.CoreWebView2, core))
        {
            return;
        }

        Log($"tab {entry.Record.TabId} new-window navigation did not start; fallback navigate to {uri}");
        try
        {
            core.Navigate(uri);
        }
        catch (Exception ex)
        {
            Log($"tab {entry.Record.TabId} new-window fallback navigate failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Captures the controller's main frame id for process attribution. Best
    /// effort: WebView2 reports 0 before the first navigation and older runtimes
    /// may not implement the property, in which case the next navigation retries.
    /// </summary>
    private void TryCaptureMainFrameId(TabEntry entry, CoreWebView2 core)
    {
        if (entry.MainFrameId != 0)
        {
            return;
        }

        try
        {
            var frameId = core.FrameId;
            if (frameId != 0)
            {
                entry.MainFrameId = frameId;
                Log($"tab {entry.Record.TabId} main frame id {frameId}");
            }
        }
        catch (Exception ex)
        {
            Log($"tab {entry.Record.TabId} frame id capture failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void OnSourceChanged(TabEntry entry)
    {
        if (entry.Closed || _disposed)
        {
            return;
        }

        SyncRecordFromCore(entry);
        TabsChanged?.Invoke();
    }

    private void OnTitleChanged(TabEntry entry)
    {
        if (entry.Closed || _disposed)
        {
            return;
        }

        var core = entry.Controller?.CoreWebView2;
        if (core is null)
        {
            return;
        }

        var title = TitleFrom(core, entry.Record.Url);
        if (!string.Equals(title, entry.Title, StringComparison.Ordinal))
        {
            entry.Title = title;
            TabsChanged?.Invoke();
        }
    }

    private void OnAcceleratorKeyPressed(TabEntry entry, CoreWebView2AcceleratorKeyPressedEventArgs e)
    {
        if (entry.Closed || _disposed)
        {
            return;
        }

        AcceleratorKeyPressed?.Invoke(e);
    }

    private void SyncRecordFromCore(TabEntry entry)
    {
        var source = entry.Controller?.CoreWebView2?.Source;
        if (!string.IsNullOrWhiteSpace(source)
            && !string.Equals(source, entry.Record.Url, StringComparison.Ordinal))
        {
            entry.Record = entry.Record with { Url = source };
        }
    }

    private static string TitleFrom(CoreWebView2 core, string fallbackUrl) =>
        string.IsNullOrWhiteSpace(core.DocumentTitle) ? fallbackUrl : core.DocumentTitle;

    private void Surface_LayoutChanged()
    {
        if (_disposed)
        {
            return;
        }

        foreach (var entry in _entries)
        {
            if (entry.Controller is null)
            {
                continue;
            }

            try
            {
                ApplyGeometry(entry.Controller);
            }
            catch (Exception ex)
            {
                // A controller can be mid-teardown; geometry is best effort.
                Log($"tab {entry.Record.TabId} geometry update failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private void ShowController(TabEntry entry, bool moveFocus = true)
    {
        var controller = entry.Controller;
        if (controller is null)
        {
            return;
        }

        ApplyGeometry(controller);
        controller.IsVisible = true;
        if (!moveFocus)
        {
            return;
        }

        try
        {
            controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
        }
        catch (Exception ex)
        {
            Log($"tab {entry.Record.TabId} focus failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Applies the browser-area size/DPI to one controller. BoundsMode is switched
    /// to logical pixels first so Bounds can be fed straight from WPF's DIP
    /// ActualWidth/ActualHeight and RasterizationScale maps them to physical pixels.
    /// </summary>
    private void ApplyGeometry(CoreWebView2Controller controller)
    {
        var width = Math.Max(1.0, _surface.ActualWidth);
        var height = Math.Max(1.0, _surface.ActualHeight);
        controller.BoundsMode = CoreWebView2BoundsMode.UseRasterizationScale;
        controller.RasterizationScale = _surface.RasterizationScale;
        controller.Bounds = new DrawingRectangle(
            0,
            0,
            (int)Math.Round(width, MidpointRounding.AwayFromZero),
            (int)Math.Round(height, MidpointRounding.AwayFromZero));
    }

    private void DisposeEntry(TabEntry entry)
    {
        ReleaseTheaterCrop(entry);

        var monitor = entry.Monitor;
        entry.Monitor = null;
        if (monitor is not null)
        {
            try
            {
                monitor.Dispose();
            }
            catch (Exception ex)
            {
                Log($"tab {entry.Record.TabId} monitor dispose failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        var controller = entry.Controller;
        entry.Controller = null;
        entry.MainFrameId = 0;
        CloseController(controller);
    }

    /// <summary>
    /// Detaches and disposes the tab's theater-crop injector (final-review F4:
    /// a failed initialization must not leave it subscribed to the closed core;
    /// a later rebuild would otherwise replace it without Dispose). Idempotent.
    /// </summary>
    private static void ReleaseTheaterCrop(TabEntry entry)
    {
        var theater = entry.TheaterCrop;
        entry.TheaterCrop = null;
        theater?.Dispose();
    }

    private void CloseController(CoreWebView2Controller? controller)
    {
        if (controller is null)
        {
            return;
        }

        try
        {
            controller.Close();
        }
        catch (Exception ex)
        {
            // A controller that is already gone needs no cleanup.
            Log($"controller close failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private TabEntry? Find(string? tabId)
    {
        if (string.IsNullOrWhiteSpace(tabId))
        {
            return null;
        }

        return _entries.FirstOrDefault(entry => entry.Record.TabId == tabId);
    }

    private TabEntry RequireEntry(string tabId)
    {
        return Find(tabId) ?? throw new ArgumentException($"Unknown tab id '{tabId}'.", nameof(tabId));
    }

    private bool IsActive(TabEntry entry) => string.Equals(entry.Record.TabId, _activeTabId, StringComparison.Ordinal);

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private void Log(string message) => _log($"[tabs {DateTime.Now:HH:mm:ss}] {message}");

    /// <summary>
    /// Applies the persisted crop flag to a freshly created controller. Failures
    /// are logged inside the injector; the tab keeps the flag so a rebuild or a
    /// later navigation retries.
    /// </summary>
    private static async Task ApplyTheaterCropIfEnabledAsync(TabEntry entry)
    {
        if (!entry.Record.IsTheaterCropped || entry.TheaterCrop is not { } injector)
        {
            return;
        }

        await injector.SetEnabledAsync(true);
    }

    private sealed class TabEntry(TabRecord record)
    {
        public TabRecord Record { get; set; } = record;

        public string Title { get; set; } = LoadingTitle;

        public CoreWebView2Controller? Controller { get; set; }

        public MonitorScript? Monitor { get; set; }

        /// <summary>
        /// Main frame id of the live controller (<c>CoreWebView2.FrameId</c>);
        /// 0 until the first navigation reports one. Used for process
        /// attribution, not persistence.
        /// </summary>
        public uint MainFrameId { get; set; }

        /// <summary>Theater-crop CSS injector for the live controller, if any.</summary>
        public TheaterCropInjector? TheaterCrop { get; set; }

        /// <summary>True while the controller was released by <see cref="DiscardTab"/>.</summary>
        public bool Discarded { get; set; }

        /// <summary>Start of the current/last real navigation; null = no bar.</summary>
        public DateTimeOffset? LoadStartedAt;

        /// <summary>Completion of the current/last real navigation; null = loading.</summary>
        public DateTimeOffset? LoadCompletedAt;

        /// <summary>
        /// Persisted vertical offset to restore after the first navigation.
        /// Consumed once by <see cref="InitializeTabAsync"/>; 0 means no restore.
        /// </summary>
        public int PendingScrollY;

        public bool Closed { get; set; }
    }
}
