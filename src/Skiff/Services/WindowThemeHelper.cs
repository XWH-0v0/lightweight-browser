using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Skiff.Services;

/// <summary>
/// Applies the theme to the native, non-client part of a window: the Windows
/// title bar follows the app theme through <c>DwmSetWindowAttribute</c>
/// (<c>DWMWA_USE_IMMERSIVE_DARK_MODE</c> = 20). Still the native caption — no
/// custom chrome — only its light/dark rendering is requested.
/// </summary>
/// <remarks>
/// Best effort by design: the API is only honoured on Windows 10 1809+ and can
/// fail (or return an error code) in restricted sessions or under remote
/// desktop, so every failure is swallowed after a debug trace and the caption
/// simply keeps its previous/system rendering. <see cref="Apply"/> also bridges
/// the window-handle-not-created-yet case: an <see cref="Window.SourceInitialized"/>
/// handler retries once the HWND exists.
/// </remarks>
public static class WindowThemeHelper
{
    /// <summary><c>DWMWA_USE_IMMERSIVE_DARK_MODE</c> (Windows 10 1809+).</summary>
    private const int DwmUseImmersiveDarkMode = 20;

    /// <summary>
    /// Requests the immersive dark title bar for <paramref name="window"/> from
    /// <see cref="ThemeManager.Current"/>. Safe to call repeatedly (for example
    /// from <see cref="ThemeManager.Changed"/>); when the window is not created
    /// yet the call is deferred to its <see cref="Window.SourceInitialized"/>
    /// event.
    /// </summary>
    public static void Apply(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        var handle = new WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero)
        {
            ApplyCaption(handle);
            return;
        }

        void OnSourceInitialized(object? sender, EventArgs e)
        {
            window.SourceInitialized -= OnSourceInitialized;
            ApplyCaption(new WindowInteropHelper(window).Handle);
        }

        window.SourceInitialized += OnSourceInitialized;
    }

    private static void ApplyCaption(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var dark = string.Equals(ThemeManager.Current, "dark", StringComparison.Ordinal) ? 1 : 0;
            _ = DwmSetWindowAttribute(handle, DwmUseImmersiveDarkMode, ref dark, sizeof(int));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[dwm] immersive dark mode failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
