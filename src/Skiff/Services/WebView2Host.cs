using System.Diagnostics;
using Microsoft.Web.WebView2.Core;
using Skiff.Core;
using Skiff.Core.Settings;

namespace Skiff.Services;

/// <summary>
/// Owns the single process-wide <see cref="CoreWebView2Environment"/>.
/// Every WebView2 controller in Skiff must be created from this environment.
/// </summary>
/// <remarks>
/// The environment is created exactly once, so the Chromium switches derived
/// from <see cref="SkiffSettings"/> (the MSE buffer caps) are fixed for the life
/// of the process: a change to them only takes effect after an application
/// restart. The settings view surfaces that, and this class deliberately never
/// re-creates the environment at run time.
/// </remarks>
public static class WebView2Host
{
    private static readonly SemaphoreSlim EnvironmentGate = new(1, 1);
    private static CoreWebView2Environment? _environment;

    /// <summary>
    /// Returns the shared environment, creating it on first use with the
    /// additional browser arguments derived from <paramref name="settings"/>.
    /// Later calls ignore both parameters because the environment is a
    /// singleton; the first caller (the shell window) is therefore the one that
    /// decides the MSE buffer caps.
    /// </summary>
    public static async Task<CoreWebView2Environment> EnsureEnvironmentAsync(
        SkiffSettings? settings = null,
        CoreWebView2EnvironmentOptions? options = null)
    {
        if (_environment is not null)
        {
            return _environment;
        }

        await EnvironmentGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_environment is not null)
            {
                return _environment;
            }

            _environment = await CoreWebView2Environment
                .CreateAsync(
                    userDataFolder: SkiffPaths.UdfPath,
                    options: options ?? CreateOptions(settings))
                .ConfigureAwait(false);
            return _environment;
        }
        finally
        {
            EnvironmentGate.Release();
        }
    }

    /// <summary>
    /// Builds the environment options for <paramref name="settings"/>: an empty
    /// argument string (the default configuration) yields <c>null</c> so WebView2
    /// keeps its official defaults; otherwise the exact
    /// <c>--mse-*-buffer-size-limit-mb=&lt;v&gt;</c> switches are passed through
    /// <see cref="CoreWebView2EnvironmentOptions.AdditionalBrowserArguments"/>.
    /// </summary>
    public static CoreWebView2EnvironmentOptions? CreateOptions(SkiffSettings? settings)
    {
        var arguments = BrowserArguments.Build(settings);
        if (arguments.Length == 0)
        {
            return null;
        }

        Debug.WriteLine($"[webview2] additional browser arguments: {arguments}");
        return new CoreWebView2EnvironmentOptions
        {
            AdditionalBrowserArguments = arguments,
        };
    }

    /// <summary>
    /// Creates a controller on the given window handle WITHOUT navigating it.
    /// The new-window→tab path hands this controller's CoreWebView2 to
    /// <c>NewWindowRequestedEventArgs.NewWindow</c>, which the SDK requires to
    /// be unnavigated: the runtime itself performs the navigation to the
    /// requested URI once the event's deferral completes. Must be called on the
    /// UI thread that owns <paramref name="hwnd"/>.
    /// </summary>
    public static async Task<CoreWebView2Controller> CreateUnnavigatedControllerAsync(IntPtr hwnd)
    {
        var environment = await EnsureEnvironmentAsync();
        return await environment.CreateCoreWebView2ControllerAsync(hwnd);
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
