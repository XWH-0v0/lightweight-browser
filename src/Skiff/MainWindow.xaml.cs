using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Skiff.Core.Memory;
using Skiff.Services;

namespace Skiff;

/// <summary>
/// Single-tab browser shell: address bar plus one WebView2 control.
/// </summary>
public partial class MainWindow : Window
{
    private const string StartupUrl = "https://www.bilibili.com";
    private static readonly TimeSpan MemorySampleInterval = TimeSpan.FromSeconds(10);

    private readonly TabMemoryAggregator _memoryAggregator = new();
    private IProcessAccounting? _processAccounting;
    private DispatcherTimer? _memoryTimer;
    private bool _samplingMemory;

    public MainWindow()
    {
        InitializeComponent();
        AddressBar.Text = StartupUrl;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var environment = await WebView2Host.EnsureEnvironmentAsync();
            await Browser.EnsureCoreWebView2Async(environment);
            Navigate(StartupUrl);
            _processAccounting = new ProcessAccounting(environment);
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

    private void Browser_SourceChanged(object? sender, CoreWebView2SourceChangedEventArgs e)
    {
        AddressBar.Text = Browser.Source?.ToString() ?? string.Empty;
    }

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
        if (Browser.CoreWebView2 is null || !TryNormalizeUrl(input, out var uri))
        {
            return;
        }

        Browser.CoreWebView2.Navigate(uri.AbsoluteUri);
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
