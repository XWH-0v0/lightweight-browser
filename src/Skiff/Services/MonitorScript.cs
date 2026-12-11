using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Skiff.Core.Player;

namespace Skiff.Services;

/// <summary>
/// Owns the page-side monitor probe for one WebView2 controller: injects
/// <c>Assets/monitor.js</c> into every document created in that controller and
/// turns the resulting WebMessages into the latest <see cref="PlayerState"/>
/// plus the readiness numbers the hot-restart prototype waits on, and into the
/// lifecycle-exemption signals <see cref="HasFormInput"/> /
/// <see cref="IsCapturing"/> / <see cref="IsMediaAudible"/>. v2 also caches the
/// aggregated longtask window that <see cref="TryTakeLongTask"/> hands to the
/// diagnostics feed. Unknown message types are tolerated and ignored.
/// </summary>
public sealed class MonitorScript : IDisposable
{
    private const string ResourceName = "Skiff.Assets.monitor.js";

    private static readonly Lazy<string> ScriptSource =
        new(LoadScript, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly CoreWebView2 _core;
    private bool _installed;
    private bool _hasLongTask;
    private int _longTaskCount;
    private double _longTaskTotalMs;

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
    /// <c>true</c> when the current document reported a non-empty value in a
    /// <b>visible</b> editable element (monitor.js <c>{ "type": "form" }</c>, R24:
    /// hidden token inputs and invisible editables do not count). Cleared on
    /// navigation; a document that never reports form states reads as false.
    /// </summary>
    public bool HasFormInput { get; private set; }

    /// <summary>
    /// <c>true</c> while a getUserMedia or getDisplayMedia stream of the current
    /// document still has a live track (monitor.js <c>{ "type": "capture" }</c>).
    /// Cleared on navigation; a document that never reports capture states reads
    /// as false.
    /// </summary>
    public bool IsCapturing { get; private set; }

    /// <summary>
    /// <c>true</c> while ANY media element of the current document (audio or
    /// video) is playing, unmuted and has volume &gt; 0 (monitor.js
    /// <c>{ "type": "audio" }</c>). This is the media-agnostic half of the
    /// audibility exemption: a hidden music/podcast page has no main video and
    /// therefore never produces a player message. Cleared on navigation; a
    /// document that never reports the signal reads as false.
    /// </summary>
    public bool IsMediaAudible { get; private set; }

    /// <summary>
    /// Consumes the aggregated longtask window the current document reported
    /// (monitor.js <c>{ "type": "longtask", count, totalMs }</c>) since the last
    /// call. Returns <c>false</c> while no unreported window is pending. Cleared
    /// on navigation so a window cannot leak into the next page.
    /// </summary>
    public bool TryTakeLongTask(out int count, out double totalMs)
    {
        if (!_hasLongTask)
        {
            count = 0;
            totalMs = 0;
            return false;
        }

        count = _longTaskCount;
        totalMs = _longTaskTotalMs;
        _hasLongTask = false;
        _longTaskCount = 0;
        _longTaskTotalMs = 0;
        return true;
    }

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
        // probe reports again once the new document has a main video/form/capture.
        LatestState = null;
        LatestReadyState = 0;
        LatestBufferedEnd = 0;
        HasFormInput = false;
        IsCapturing = false;
        IsMediaAudible = false;
        _hasLongTask = false;
        _longTaskCount = 0;
        _longTaskTotalMs = 0;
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
                || typeElement.ValueKind != JsonValueKind.String)
            {
                return;
            }

            switch (typeElement.GetString())
            {
                case "player":
                    ReadPlayer(json, root);
                    break;
                case "form":
                    HasFormInput = ReadBoolean(root, "hasInput");
                    break;
                case "capture":
                    IsCapturing = ReadBoolean(root, "active");
                    break;
                case "audio":
                    IsMediaAudible = ReadBoolean(root, "audible");
                    break;
                case "longtask":
                    // A hostile page must not produce negative counters; a
                    // non-finite totalMs is already rejected by ReadDouble.
                    _longTaskCount = Math.Max(0, ReadInt32(root, "count"));
                    _longTaskTotalMs = Math.Max(0d, ReadDouble(root, "totalMs"));
                    _hasLongTask = true;
                    break;
                default:
                    // Unknown/future message types are tolerated and ignored.
                    break;
            }
        }
        catch (Exception ex)
        {
            // A malformed or hostile message must not break the browser shell.
            Debug.WriteLine($"[monitor] message handling failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void ReadPlayer(string json, JsonElement root)
    {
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

    private static bool ReadBoolean(JsonElement root, string name) =>
        root.TryGetProperty(name, out var element)
        && element.ValueKind is JsonValueKind.True or JsonValueKind.False
        && element.GetBoolean();

    private static string LoadScript()
    {
        using var stream = typeof(MonitorScript).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{ResourceName}' is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
