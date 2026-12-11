using System.Diagnostics;
using Microsoft.Web.WebView2.Core;
using Skiff.Core.Theater;

namespace Skiff.Services;

/// <summary>
/// Applies or removes the per-tab theatrical crop (剧场裁剪) on one WebView2
/// controller.
/// </summary>
/// <remarks>
/// Enabling registers <see cref="TheaterCrop.EnableScript"/> with
/// <c>AddScriptToExecuteOnDocumentCreatedAsync</c> so the style element is
/// re-created in every document the tab navigates to (session restore included),
/// and also executes it immediately for the already-loaded document. Disabling
/// removes that registration and the live style element. A failure is logged and
/// swallowed: the crop is a comfort feature and must never break a tab or the
/// hot-restart path. UI-thread affine like every controller operation.
/// </remarks>
public sealed class TheaterCropInjector
{
    private readonly CoreWebView2 _core;
    private readonly Action<string> _log;
    private string? _registrationId;
    private bool _disposed;

    public TheaterCropInjector(CoreWebView2 core, Action<string>? log = null)
    {
        _core = core ?? throw new ArgumentNullException(nameof(core));
        _log = log ?? (message => Debug.WriteLine(message));

        // Re-apply after every committed navigation: a registration added while
        // the first document was already being created must still cover pages
        // loaded later, and an SPA that replaced its own <head> is repaired too.
        _core.NavigationCompleted += Core_NavigationCompleted;
    }

    /// <summary>Whether this injector currently keeps the crop installed.</summary>
    public bool IsEnabled { get; private set; }

    /// <summary>
    /// Turns the crop on or off. Idempotent: enabling twice re-executes the same
    /// style injection instead of stacking registrations.
    /// </summary>
    public async Task SetEnabledAsync(bool enabled)
    {
        if (_disposed)
        {
            return;
        }

        if (enabled)
        {
            await EnableAsync();
        }
        else
        {
            await DisableAsync();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        // The controller is being released; its script registration dies with
        // it, so only the local state needs dropping.
        _disposed = true;
        IsEnabled = false;
        _registrationId = null;
        try
        {
            _core.NavigationCompleted -= Core_NavigationCompleted;
        }
        catch (Exception ex)
        {
            // Detaching from a controller that is already gone is best effort.
            Debug.WriteLine($"[theater] navigation handler detach failed: {ex.GetType().Name}");
        }
    }

    private void Core_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_disposed || !IsEnabled)
        {
            return;
        }

        _ = ReapplyAsync();
    }

    private async Task ReapplyAsync()
    {
        try
        {
            await _core.ExecuteScriptAsync(TheaterCrop.EnableScript);
        }
        catch (Exception ex)
        {
            _log($"[theater] crop re-apply failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task EnableAsync()
    {
        try
        {
            if (_registrationId is null)
            {
                _registrationId =
                    await _core.AddScriptToExecuteOnDocumentCreatedAsync(TheaterCrop.EnableScript);
            }

            if (_disposed)
            {
                return;
            }

            await _core.ExecuteScriptAsync(TheaterCrop.EnableScript);
            IsEnabled = true;
            _log($"[theater] crop enabled for {_core.Source}");
        }
        catch (Exception ex)
        {
            // A hostile/locked-down page may reject script execution; the crop
            // simply stays off.
            _log($"[theater] crop enable failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task DisableAsync()
    {
        var registrationId = _registrationId;
        _registrationId = null;
        IsEnabled = false;

        if (registrationId is not null)
        {
            try
            {
                _core.RemoveScriptToExecuteOnDocumentCreated(registrationId);
            }
            catch (Exception ex)
            {
                _log($"[theater] crop registration removal failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (_disposed)
        {
            return;
        }

        try
        {
            await _core.ExecuteScriptAsync(TheaterCrop.DisableScript);
            _log($"[theater] crop disabled for {_core.Source}");
        }
        catch (Exception ex)
        {
            _log($"[theater] crop disable failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
