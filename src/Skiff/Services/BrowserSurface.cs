using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Skiff.Services;

/// <summary>
/// WPF host for the raw WebView2 controllers.
///
/// Hosting choice for Task 8: every tab owns one <c>CoreWebView2Controller</c>
/// created from the single shared <c>CoreWebView2Environment</c>
/// (<see cref="WebView2Host"/>) and parented to this one child HWND. That is the
/// only hosting shape that can hand Task 9/11/12 the real
/// <c>CoreWebView2Controller</c> (low-memory level, suspend/resume, dispose), and
/// it keeps all tabs in one browser process group. A single WPF
/// <c>WebView2</c> control per tab was rejected because the WPF control does not
/// expose its controller.
///
/// Airspace: this HWND-backed surface can never be overlaid by WPF elements, so
/// the tab strip, address bar and bookmark bar all live outside its layout slot
/// (they are docked above it).
/// </summary>
public sealed class BrowserSurface : HwndHost
{
    private const int WsChild = 0x40000000;
    private const int WsVisible = 0x10000000;
    private const int WsClipSiblings = 0x04000000;
    private const int WsClipChildren = 0x02000000;

    private IntPtr _hwnd;

    public BrowserSurface()
    {
        // The WebView2 child window owns the mouse/keyboard interaction; the host
        // itself should not take focus (otherwise a click on an empty pixel could
        // leave keyboard focus nowhere).
        Focusable = false;
        SizeChanged += (_, _) => LayoutChanged?.Invoke();
    }

    /// <summary>
    /// The HWND that created WebView2 controllers are parented to. Read it only
    /// after the window is loaded (WPF calls <see cref="BuildWindowCore"/> during
    /// layout); <see cref="IntPtr.Zero"/> means "not created yet".
    /// </summary>
    public IntPtr BrowserHostHwnd => _hwnd;

    /// <summary>DPI scale the controller bounds' logical pixels are multiplied by.</summary>
    public double RasterizationScale => VisualTreeHelper.GetDpi(this).DpiScaleX;

    /// <summary>
    /// Raised when the hosted window's size or DPI changed, so the owner can
    /// re-apply controller bounds/rasterization scale.
    /// </summary>
    public event Action? LayoutChanged;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _hwnd = CreateWindowEx(
            0,
            "static",
            string.Empty,
            WsChild | WsVisible | WsClipSiblings | WsClipChildren,
            0,
            0,
            1,
            1,
            hwndParent.Handle,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                $"Could not create the WebView2 host window (Win32 error {Marshal.GetLastWin32Error()}).");
        }

        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (hwnd.Handle != IntPtr.Zero)
        {
            DestroyWindow(hwnd.Handle);
        }

        _hwnd = IntPtr.Zero;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        LayoutChanged?.Invoke();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateWindowExW")]
    private static extern IntPtr CreateWindowEx(
        uint exStyle,
        string className,
        string windowName,
        uint style,
        int x,
        int y,
        int width,
        int height,
        IntPtr parent,
        IntPtr menu,
        IntPtr instance,
        IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);
}
