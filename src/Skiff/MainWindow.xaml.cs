using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Input;
using Microsoft.Web.WebView2.Core;
using Skiff.Services;

namespace Skiff;

/// <summary>
/// Single-tab browser shell: address bar plus one WebView2 control.
/// </summary>
public partial class MainWindow : Window
{
    private const string StartupUrl = "https://www.bilibili.com";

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
