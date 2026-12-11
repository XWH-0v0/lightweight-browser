using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Web.WebView2.Core;
using Skiff.Core;
using Skiff.Core.Blocking;
using Skiff.Core.Diagnostics;
using Skiff.Core.Settings;

namespace Skiff.Services;

/// <summary>
/// Per-core request interception for the shared WebView2 environment. Every
/// controller (new tab, rebuilt tab and hot-restart prewarm) gets one
/// <c>WebResourceRequested</c> filter for all resources, all contexts and all
/// request sources (documents/iframes included); a matching request is answered
/// with an empty <c>403 Blocked</c> response when
/// <see cref="SkiffSettings.BlocklistEnabled"/> is on.
/// </summary>
/// <remarks>
/// <para>
/// Behaviour is subject to <see cref="Blocklist.ShouldBlock"/>, whose hard
/// Bilibili allowlist (<c>bilibili.com</c>, <c>hdslb.com</c>,
/// <c>bilivideo.com</c>) wins over the blocklist, so playback/danmaku/comments
/// are never touched. Non-HTTP(S) scheme requests are ignored by the blocklist
/// itself.
/// </para>
/// <para>
/// The toggle is live without an application restart: when the 10s lifecycle
/// tick re-reads a changed <c>settings.json</c> it raises
/// <c>LifecycleEngine.SettingsChanged</c>, and the shell forwards that snapshot
/// to <see cref="UpdateSettings"/> (plus one initial sync at startup). Turning
/// the blocklist off/on therefore takes effect within one tick (≤10s) for every
/// already-installed controller. The very first settings load happens in the
/// constructor (<see cref="SkiffPaths.SettingsPath"/>).
/// </para>
/// <para>
/// One instance per shell window; calls happen on the WPF UI thread, which is
/// also where WebView2 raises <c>WebResourceRequested</c>.
/// </para>
/// </remarks>
public sealed class RequestBlocker
{
    /// <summary>Diagnostics kind of a blocked request row.</summary>
    public const string BlockedKind = "Blocked";

    /// <summary>
    /// Reference-keyed guard: a <see cref="CoreWebView2"/> may be handed to the
    /// installer from more than one seam (prewarm, then adoption), so the filter
    /// and handler are attached exactly once.
    /// </summary>
    private readonly ConditionalWeakTable<CoreWebView2, object> _installed = new();

    private readonly Action<DiagRow>? _onBlocked;
    private readonly Action<string> _log;
    private SkiffSettings _settings;

    /// <param name="settings">Initial settings; when omitted, loaded from <see cref="SkiffPaths.SettingsPath"/>.</param>
    /// <param name="onBlocked">Diagnostics sink for one row per blocked request (optional).</param>
    /// <param name="log">Debug sink; <see cref="Debug.WriteLine(string)"/> by default.</param>
    public RequestBlocker(
        SkiffSettings? settings = null,
        Action<DiagRow>? onBlocked = null,
        Action<string>? log = null)
    {
        _settings = settings ?? SkiffSettings.Load(SkiffPaths.SettingsPath);
        _onBlocked = onBlocked;
        _log = log ?? (message => Debug.WriteLine(message));
    }

    /// <summary>Settings snapshot the handler consults; replace with <see cref="UpdateSettings"/>.</summary>
    public SkiffSettings Settings => _settings;

    /// <summary>
    /// Applies a fresh settings snapshot (on a changed <c>settings.json</c> and
    /// once at startup). The toggle is read per request, so no controller
    /// recreation is needed.
    /// </summary>
    public void UpdateSettings(SkiffSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
    }

    /// <summary>
    /// Installs the all-resource filter and handler on <paramref name="core"/>.
    /// Safe to call from every controller-creation seam: the second call for the
    /// same core is a no-op. Must run before the page is navigated so early
    /// requests are covered.
    /// </summary>
    public void EnsureInstalled(CoreWebView2 core, string tabId)
    {
        ArgumentNullException.ThrowIfNull(core);
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);

        if (_installed.TryGetValue(core, out _))
        {
            return;
        }

        // R22: use the 3-arg overload. The SDK documents the 2-arg overload as
        // deprecated and not behaving as expected for iframe requests, and
        // news-site ads are commonly iframe documents. SourceKinds.All also
        // covers service/shared-worker requests.
        core.AddWebResourceRequestedFilter(
            "*",
            CoreWebView2WebResourceContext.All,
            CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += (_, args) => OnWebResourceRequested(core, tabId, args);
        _installed.Add(core, new object());
        _log($"[blocker {DateTime.Now:HH:mm:ss}] installed on tab {tabId} (enabled={_settings.BlocklistEnabled})");
    }

    private void OnWebResourceRequested(
        CoreWebView2 core,
        string tabId,
        CoreWebView2WebResourceRequestedEventArgs args)
    {
        if (!_settings.BlocklistEnabled)
        {
            return;
        }

        if (!Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var uri)
            || !Blocklist.ShouldBlock(uri))
        {
            return;
        }

        try
        {
            // Empty body, status 403, reason "Blocked": the page sees a refused
            // request (ad scripts fail closed) without any response body.
            args.Response = core.Environment.CreateWebResourceResponse(
                null,
                403,
                "Blocked",
                string.Empty);
        }
        catch (Exception ex)
        {
            // A disposed controller racing teardown must not throw out of the event.
            _log($"[blocker {DateTime.Now:HH:mm:ss}] response failed for {uri.Host}: {ex.GetType().Name}: {ex.Message}");
            return;
        }

        _log($"[blocker {DateTime.Now:HH:mm:ss}] tab {tabId} blocked {uri.Host}{uri.AbsolutePath}");
        _onBlocked?.Invoke(new DiagRow(
            DateTimeOffset.Now,
            tabId,
            0,
            BlockedKind,
            0,
            uri.AbsoluteUri));
    }
}
