using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using Skiff.Core;
using Skiff.Core.Settings;
using Skiff.Services;

namespace Skiff;

/// <summary>
/// Application entry point. A named mutex ("Skiff.SingleInstance") makes the app
/// single-instance; the second instance signals a named auto-reset event that a
/// background thread of the first instance waits on, then exits. The first
/// instance restores/activates its main window on that signal.
///
/// Why an event instead of WM_COPYDATA: the mutex alone proves the instance
/// exists, and a named event needs no window-class plumbing or message
/// marshalling. A second instance that starts while the first is still creating
/// the event retries briefly, then exits without focusing anything.
/// </summary>
public partial class App : Application
{
    private const string MutexName = "Skiff.SingleInstance";
    private const string ActivationEventName = "Skiff.SingleInstance.Activate";

    private readonly CancellationTokenSource _activationCts = new();
    private Mutex? _instanceMutex;
    private EventWaitHandle? _activationEvent;
    private Thread? _activationThread;

    protected override void OnStartup(StartupEventArgs e)
    {
        _instanceMutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        if (!createdNew)
        {
            // Another Skiff is already running: ask it to come to the front, then
            // leave without creating a window.
            SignalFirstInstance();
            Shutdown();
            return;
        }

        _activationEvent = new EventWaitHandle(
            initialState: false,
            EventResetMode.AutoReset,
            ActivationEventName);
        _activationThread = new Thread(ActivationLoop)
        {
            IsBackground = true,
            Name = "Skiff.ActivationListener",
        };
        _activationThread.Start();

        base.OnStartup(e);

        // The shell and every implicit control style read theme resources, so
        // the persisted theme must be applied before the first window is
        // created (otherwise the window would flash light and re-style).
        ThemeManager.Initialize(SkiffSettings.Load(SkiffPaths.SettingsPath).Theme);

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ThemeManager.Detach();
        _activationCts.Cancel();
        try
        {
            // Unblock the listener so it can observe the cancellation.
            _activationEvent?.Set();
        }
        catch (ObjectDisposedException)
        {
            // Already torn down; nothing to wake.
        }

        _activationThread?.Join(TimeSpan.FromMilliseconds(500));
        _activationEvent?.Dispose();
        _instanceMutex?.Dispose();
        _activationCts.Dispose();
        base.OnExit(e);
    }

    private static void SignalFirstInstance()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (EventWaitHandle.TryOpenExisting(ActivationEventName, out var handle))
            {
                using (handle)
                {
                    handle.Set();
                }

                return;
            }

            // The first instance may still be starting up; give it a moment.
            Thread.Sleep(100);
        }
    }

    private void ActivationLoop()
    {
        while (!_activationCts.IsCancellationRequested)
        {
            bool signaled;
            try
            {
                signaled = _activationEvent!.WaitOne(TimeSpan.FromMilliseconds(250));
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (signaled && !_activationCts.IsCancellationRequested)
            {
                Dispatcher.BeginInvoke(new Action(BringMainWindowToFront));
            }
        }
    }

    private void BringMainWindowToFront()
    {
        var window = MainWindow;
        if (window is null)
        {
            return;
        }

        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Show();
        window.Activate();

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero)
        {
            SetForegroundWindow(hwnd);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);
}
