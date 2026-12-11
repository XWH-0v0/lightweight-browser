using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Skiff.Core.Player;

namespace Skiff.Services;

/// <summary>
/// Owns the page-side monitor probe for one WebView2 controller: injects
/// <c>Assets/monitor.js</c> into every document created in that controller and
/// turns the resulting <c>{ "type": "player", ... }</c> WebMessages into the
/// latest <see cref="PlayerState"/> plus the readiness numbers the hot-restart
/// prototype waits on. Unknown message types (form/capture/longtask belong to
/// later tasks) are tolerated and ignored.
/// </summary>
public sealed class MonitorScript : IDisposable
{
    private const string ResourceName = "Skiff.Assets.monitor.js";

    private static readonly Lazy<string> ScriptSource =
        new(LoadScript, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly CoreWebView2 _core;
    private bool _installed;

    public MonitorScript(CoreWebView2 core)
    {
        _core = core ?? throw new ArgumentNullException(nameof(core));
    }

    /// <summary>
    /// Latest main-video state reported by the current document, or <c>null</c>
    /// when the page has no main video (cleared on every navigation).
    /// </summary>
    public PlayerState? LatestState { get; private set; }

    /// <summary>
    /// <c>HTMLMediaElement.readyState</c> that accompanied <see cref="LatestState"/>;
    /// 0 when no state has been received yet.
    /// </summary>
    public int LatestReadyState { get; private set; }

    /// <summary>
    /// End of the furthest buffered range (seconds) that accompanied
    /// <see cref="LatestState"/>; 0 when unknown.
    /// </summary>
    public double LatestBufferedEnd { get; private set; }

    /// <summary>
    /// Registers the document-created script and starts listening for messages.
    /// Must be called on the UI thread that owns the controller.
    /// </summary>
    public async Task InstallAsync()
    {
        if (_installed)
        {
            return;
        }

        await _core.AddScriptToExecuteOnDocumentCreatedAsync(ScriptSource.Value);
        _core.WebMessageReceived += Core_WebMessageReceived;
        _core.NavigationStarting += Core_NavigationStarting;
        _installed = true;
    }

    public void Dispose()
    {
        if (!_installed)
        {
            return;
        }

        _core.WebMessageReceived -= Core_WebMessageReceived;
        _core.NavigationStarting -= Core_NavigationStarting;
        _installed = false;
    }

    private void Core_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        // The outgoing document's last state must not leak into the next page; the
        // probe reports again once the new document has a main video.
        LatestState = null;
        LatestReadyState = 0;
        LatestBufferedEnd = 0;
    }

    private void Core_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var json = e.WebMessageAsJson;
            if (string.IsNullOrWhiteSpace(json))
            {
                return;
            }

            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out var typeElement)
                || typeElement.ValueKind != JsonValueKind.String
                || typeElement.GetString() != "player")
            {
                return;
            }

            var state = PlayerState.Parse(json);
            if (state is null)
            {
                Debug.WriteLine("[monitor] ignored malformed player message");
                return;
            }

            LatestState = state;
            LatestReadyState = ReadInt32(root, "readyState");
            LatestBufferedEnd = ReadDouble(root, "bufferedEnd");
        }
        catch (Exception ex)
        {
            // A malformed or hostile message must not break the browser shell.
            Debug.WriteLine($"[monitor] message handling failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static int ReadInt32(JsonElement root, string name) =>
        root.TryGetProperty(name, out var element)
        && element.ValueKind == JsonValueKind.Number
        && element.TryGetInt32(out var value)
            ? value
            : 0;

    private static double ReadDouble(JsonElement root, string name) =>
        root.TryGetProperty(name, out var element)
        && element.ValueKind == JsonValueKind.Number
        && element.TryGetDouble(out var value)
        && double.IsFinite(value)
            ? value
            : 0;

    private static string LoadScript()
    {
        using var stream = typeof(MonitorScript).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{ResourceName}' is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
