using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Skiff.Core.Memory;
using Skiff.Services;

namespace Skiff;

/// <summary>
/// Single-tab browser shell: address bar, one active WebView2 view, the bottom
/// status bar (memory sampling + hot-restart progress) and the M0-3 prototype
/// hot-restart button.
/// </summary>
public partial class MainWindow : Window
{
    private const string StartupUrl = "https://www.bilibili.com";
    private static readonly TimeSpan MemorySampleInterval = TimeSpan.FromSeconds(10);

    /// <summary>How many completed restart outcomes stay on the persistent line.</summary>
    private const int RestartHistoryLimit = 3;

    private readonly TabMemoryAggregator _memoryAggregator = new();
    private readonly List<string> _restartHistory = new();
    private CoreWebView2Environment? _environment;
    private IProcessAccounting? _processAccounting;
    private DispatcherTimer? _memoryTimer;
    private bool _samplingMemory;

    // The active view can be replaced by a hot restart; Browser is only the
    // initial (XAML) instance. Everything else must use _activeBrowser.
    private WebView2? _activeBrowser;
    private MonitorScript? _monitor;
    private HotRestartService? _hotRestart;
    private bool _restarting;

    public MainWindow()
    {
        InitializeComponent();
        AddressBar.Text = StartupUrl;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _environment = await WebView2Host.EnsureEnvironmentAsync();
            await Browser.EnsureCoreWebView2Async(_environment);
            _activeBrowser = Browser;
            Browser.CoreWebView2.SourceChanged += ActiveBrowser_SourceChanged;

            _monitor = new MonitorScript(Browser.CoreWebView2);
            await _monitor.InstallAsync();

            Navigate(StartupUrl);
            _processAccounting = new ProcessAccounting(_environment);
            _hotRestart = new HotRestartService(_environment, ShowRestartStatus);
            HotRestartButton.IsEnabled = true;
            StartMemorySampling();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"WebView2 初始化失败：{ex.Message}",
                "轻舟 Skiff",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void NavigateButton_Click(object sender, RoutedEventArgs e) => Navigate(AddressBar.Text);

    private void AddressBar_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Navigate(AddressBar.Text);
        }
    }

    private void ActiveBrowser_SourceChanged(object? sender, CoreWebView2SourceChangedEventArgs e)
    {
        AddressBar.Text = (sender as CoreWebView2)?.Source ?? string.Empty;
    }

    /// <summary>
    /// M0-3 prototype: capture the current main-video state with the monitor, then
    /// prewarm an offscreen-but-live replacement view, swap it in and dispose the
    /// old one. The service reports each step through <see cref="ShowRestartStatus"/>
    /// so the real-machine validation can record the ?t= conclusion and interruption
    /// time; the completed outcome is also appended to the persistent
    /// <see cref="RestartHistory"/> line.
    /// </summary>
    private async void HotRestartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_restarting || _hotRestart is null || _activeBrowser is null || _monitor is null)
        {
            return;
        }

        _restarting = true;
        HotRestartButton.IsEnabled = false;
        try
        {
            var result = await _hotRestart.RestartAsync(_activeBrowser, _monitor, BrowserContainer);
            if (!result.Succeeded || result.View is null || result.Monitor is null)
            {
                // The old view was left active; the service already logged why.
                var aborted = $"热重启中止：{result.Detail}";
                RestartStatus.Text = aborted;
                AppendRestartHistory(aborted);
                return;
            }

            _monitor = result.Monitor;
            _activeBrowser = result.View;
            _activeBrowser.CoreWebView2.SourceChanged += ActiveBrowser_SourceChanged;
            AddressBar.Text = _activeBrowser.CoreWebView2.Source ?? string.Empty;
            var completed =
                $"热重启完成（{PathLabel(result.Path)}，{result.Elapsed.TotalSeconds:F1}s）：{result.Detail}";
            RestartStatus.Text = completed;
            AppendRestartHistory(completed);
        }
        catch (Exception ex)
        {
            var failed = $"热重启失败：{ex.Message}";
            RestartStatus.Text = failed;
            AppendRestartHistory(failed);
            Debug.WriteLine($"[restart] failed: {ex}");
        }
        finally
        {
            _restarting = false;
            HotRestartButton.IsEnabled = _hotRestart is not null;
        }
    }

    private void ShowRestartStatus(string line)
    {
        RestartStatus.Text = line;
        Debug.WriteLine(line);
    }

    /// <summary>
    /// Restart outcomes need a surface that survives the progress line and the 10s
    /// memory HUD update; keep the last few completed restart results visible so the
    /// real-machine validation can read them after the fact.
    /// </summary>
    private void AppendRestartHistory(string outcome)
    {
        _restartHistory.Add($"[{DateTime.Now:HH:mm:ss}] {outcome}");
        if (_restartHistory.Count > RestartHistoryLimit)
        {
            _restartHistory.RemoveAt(0);
        }

        RestartHistory.Text = string.Join(Environment.NewLine, _restartHistory);
        Debug.WriteLine($"[restart][history] {outcome}");
    }

    private static string PathLabel(HotRestartPath path) => path switch
    {
        HotRestartPath.UrlTimestamp => "?t= 生效",
        HotRestartPath.ScriptSeek => "?t= 未生效，加载后脚本 seek",
        _ => "无恢复路径",
    };

    /// <summary>
    /// M0-1b prototype: samples process memory every 10 seconds and shows the
    /// aggregate for the single tab plus the per-kind breakdown (needed to judge
    /// whether the number is the right order of magnitude vs. Edge Shift+Esc).
    /// </summary>
    private void StartMemorySampling()
    {
        _memoryTimer = new DispatcherTimer { Interval = MemorySampleInterval };
        _memoryTimer.Tick += MemoryTimer_Tick;
        _memoryTimer.Start();
        _ = SampleMemoryAsync();
    }

    private async void MemoryTimer_Tick(object? sender, EventArgs e) => await SampleMemoryAsync();

    private async Task SampleMemoryAsync()
    {
        if (_processAccounting is null || _samplingMemory)
        {
            return;
        }

        _samplingMemory = true;
        try
        {
            var samples = await _processAccounting.SampleAsync();
            _memoryAggregator.SetFrameMap(_processAccounting.FrameMap);
            var tabBytes = _memoryAggregator.TabBytes(ProcessAccounting.MainTabId, samples);

            var rendererCount = 0;
            long rendererBytes = 0, gpuBytes = 0, utilityBytes = 0, browserBytes = 0;
            foreach (var sample in samples)
            {
                switch (sample.Kind)
                {
                    case ProcessKind.Renderer:
                        rendererCount++;
                        rendererBytes += sample.PrivateBytes;
                        break;
                    case ProcessKind.Gpu:
                        gpuBytes += sample.PrivateBytes;
                        break;
                    case ProcessKind.Utility:
                        utilityBytes += sample.PrivateBytes;
                        break;
                    case ProcessKind.Browser:
                        browserBytes += sample.PrivateBytes;
                        break;
                }
            }

            var summary =
                $"内存 main：{FormatMegabytes(tabBytes)}（renderer {rendererCount} 个 / {FormatMegabytes(rendererBytes)}，"
                + $"GPU {FormatMegabytes(gpuBytes)}，utility {FormatMegabytes(utilityBytes)}，browser {FormatMegabytes(browserBytes)}）";
            MemoryStatus.Text = summary;
            Debug.WriteLine($"[mem {DateTime.Now:HH:mm:ss}] {summary}");
        }
        catch (Exception ex)
        {
            MemoryStatus.Text = $"内存采样失败：{ex.Message}";
            Debug.WriteLine($"[mem {DateTime.Now:HH:mm:ss}] sampling failed: {ex}");
        }
        finally
        {
            _samplingMemory = false;
        }
    }

    private static string FormatMegabytes(long bytes) =>
        (bytes / (1024.0 * 1024.0)).ToString("F1", CultureInfo.InvariantCulture) + " MB";

    private void Navigate(string input)
    {
        if (_activeBrowser?.CoreWebView2 is null || !TryNormalizeUrl(input, out var uri))
        {
            return;
        }

        _activeBrowser.CoreWebView2.Navigate(uri.AbsoluteUri);
    }

    private static bool TryNormalizeUrl(string input, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        var text = input.Trim();
        if (text.Length == 0)
        {
            return false;
        }

        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "https://" + text;
        }

        return Uri.TryCreate(text, UriKind.Absolute, out uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }
}
