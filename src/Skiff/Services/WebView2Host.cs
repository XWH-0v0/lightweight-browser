using Microsoft.Web.WebView2.Core;
using Skiff.Core;

namespace Skiff.Services;

/// <summary>
/// Owns the single process-wide <see cref="CoreWebView2Environment"/>.
/// Every WebView2 controller in Skiff must be created from this environment.
/// </summary>
public static class WebView2Host
{
    private static readonly SemaphoreSlim EnvironmentGate = new(1, 1);
    private static CoreWebView2Environment? _environment;

    /// <summary>
    /// Returns the shared environment, creating it on first use. Later calls
    /// ignore <paramref name="options"/> because the environment is a singleton.
    /// </summary>
    public static async Task<CoreWebView2Environment> EnsureEnvironmentAsync(
        CoreWebView2EnvironmentOptions? options = null)
    {
        if (_environment is not null)
        {
            return _environment;
        }

        await EnvironmentGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return _environment ??= await CoreWebView2Environment
                .CreateAsync(userDataFolder: SkiffPaths.UdfPath, options: options)
                .ConfigureAwait(false);
        }
        finally
        {
            EnvironmentGate.Release();
        }
    }

    /// <summary>
    /// Creates a controller on the given window handle and navigates it to
    /// <paramref name="url"/>. Used by raw-HWND hosting paths such as hot restart.
    /// <paramref name="configureCore"/> runs after the controller exists and
    /// before the initial navigation, so a seam can add
    /// <c>WebResourceRequested</c> filters before the first page request. Must be
    /// called on the UI thread that owns <paramref name="hwnd"/>: WebView2
    /// controllers are UI-thread affine, so the await continuations stay on that
    /// thread instead of resuming on the thread pool.
    /// </summary>
    public static async Task<CoreWebView2Controller> CreateControllerAsync(
        IntPtr hwnd,
        string url,
        Action<CoreWebView2>? configureCore = null)
    {
        var environment = await EnsureEnvironmentAsync();
        var controller = await environment.CreateCoreWebView2ControllerAsync(hwnd);
        var core = controller.CoreWebView2
            ?? throw new InvalidOperationException("WebView2 controller has no CoreWebView2 instance.");
        configureCore?.Invoke(core);
        core.Navigate(url);
        return controller;
    }
}
