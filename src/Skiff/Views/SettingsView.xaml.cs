using System.IO;
using System.Windows;
using System.Windows.Controls;
using Skiff.Core;
using Skiff.Core.Settings;
using Skiff.Services;

namespace Skiff.Views;

/// <summary>
/// Editable settings surface for one shell window: lifecycle thresholds, the
/// growth-watchdog budgets, the unload whitelist, the blocklist / proxy / "do not
/// disturb" switches, the two MSE buffer caps and the UI theme.
/// </summary>
/// <remarks>
/// Every parse, normalization and validation rule lives in
/// <see cref="SettingsForm"/> (unit-tested in Skiff.Core.Tests); this class only
/// moves strings between the form and the record, writes
/// <see cref="SkiffPaths.SettingsPath"/> on save and reports problems.
/// Saving notifies <see cref="MainWindow"/> so the blocklist applies immediately;
/// the lifecycle engine reloads thresholds/budgets/whitelist on its next 10s
/// tick. The MSE caps and the proxy switch are baked into the shared WebView2
/// environment at startup, so a change to those is reported as requiring an
/// application restart instead of silently doing nothing.
/// The theme combo is a live mirror of <see cref="ThemeManager.Mode"/>: a theme
/// changed from the menu updates the combo without writing settings, and the
/// save path takes the combo's current value, so a saved form can never roll the
/// live theme back to the value it had when the window opened.
/// </remarks>
public partial class SettingsView : Window
{
    private readonly Action<SkiffSettings>? _onSaved;
    private SkiffSettings _loaded;

    public SettingsView(SkiffSettings settings, Action<SkiffSettings>? onSaved = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        InitializeComponent();
        _onSaved = onSaved;
        _loaded = settings;
        Apply(SettingsForm.ToFormData(settings));

        ThemeManager.Changed += ThemeManager_Changed;
        Closed += SettingsView_Closed;
        WindowThemeHelper.Apply(this);
    }

    private void Apply(SettingsFormData form)
    {
        LowAfterBox.Text = form.LowAfter;
        FrozenAfterBox.Text = form.FrozenAfter;
        DiscardAfterBox.Text = form.DiscardAfter;
        AudioProtectionBox.Text = form.AudioProtection;
        SoftBox.Text = form.SoftMb;
        HardBox.Text = form.HardMb;
        SlopeBox.Text = form.SlopeMb;
        SlopeWindowBox.Text = form.SlopeWindow;
        MinRestartBox.Text = form.MinRestartInterval;
        WhitelistBox.Text = form.Whitelist;
        BlocklistCheck.IsChecked = form.BlocklistEnabled;
        DoNotDisturbCheck.IsChecked = form.DoNotDisturb;
        ProxyCheck.IsChecked = form.FollowSystemProxy;
        MseVideoBox.Text = form.MseVideoBufferMb;
        MseAudioBox.Text = form.MseAudioBufferMb;
        SelectTheme(form.Theme);
    }

    private SettingsFormData ReadForm() => new(
        LowAfterBox.Text,
        FrozenAfterBox.Text,
        DiscardAfterBox.Text,
        AudioProtectionBox.Text,
        SoftBox.Text,
        HardBox.Text,
        SlopeBox.Text,
        SlopeWindowBox.Text,
        MinRestartBox.Text,
        WhitelistBox.Text,
        BlocklistCheck.IsChecked == true,
        MseVideoBox.Text,
        MseAudioBox.Text,
        ProxyCheck.IsChecked == true,
        DoNotDisturbCheck.IsChecked == true,
        ThemeModeFromCombo());

    /// <summary>
    /// Mirrors <see cref="ThemeManager.Mode"/> into the combo: a theme changed
    /// from the main menu while this window is open must not be silently undone
    /// by the next save. Setting the same value again is skipped so the refresh
    /// cannot feed back into a theme change.
    /// </summary>
    private void ThemeManager_Changed()
    {
        var mode = ThemeManager.Mode;
        if (ThemeCombo.SelectedItem is not ComboBoxItem { Tag: string selected }
            || !string.Equals(selected, mode, StringComparison.Ordinal))
        {
            SelectTheme(mode);
        }

        WindowThemeHelper.Apply(this);
    }

    private void SettingsView_Closed(object? sender, EventArgs e)
    {
        ThemeManager.Changed -= ThemeManager_Changed;
        Closed -= SettingsView_Closed;
    }

    /// <summary>Selects the combo entry whose tag is <paramref name="theme"/> (fallback: follow system).</summary>
    private void SelectTheme(string theme)
    {
        var mode = SkiffSettings.NormalizeTheme(theme);
        foreach (var item in ThemeCombo.Items)
        {
            if (item is ComboBoxItem { Tag: string tag }
                && string.Equals(tag, mode, StringComparison.Ordinal))
            {
                ThemeCombo.SelectedItem = item;
                return;
            }
        }

        ThemeCombo.SelectedIndex = 0;
    }

    /// <summary>
    /// The selected theme mode, or the live manager value if the combo somehow has
    /// no selection (it always has one of the three fixed items).
    /// </summary>
    private string ThemeModeFromCombo() =>
        ThemeCombo.SelectedItem is ComboBoxItem { Tag: string mode } ? mode : ThemeManager.Mode;

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!SettingsForm.TryBuild(ReadForm(), out var settings, out var errors))
        {
            ShowErrors(errors);
            return;
        }

        try
        {
            settings.Save(SkiffPaths.SettingsPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            ShowErrors([$"写入设置文件失败：{ex.Message}"]);
            return;
        }

        var restartNeeded = settings.MseVideoBufferMb != _loaded.MseVideoBufferMb
            || settings.MseAudioBufferMb != _loaded.MseAudioBufferMb
            || settings.FollowSystemProxy != _loaded.FollowSystemProxy;
        _loaded = settings;
        ValidationStatus.Text = string.Empty;
        StatusText.Text = restartNeeded
            ? $"[{DateTime.Now:HH:mm:ss}] 已保存；MSE 缓冲/代理设置需重启应用后生效。"
            : $"[{DateTime.Now:HH:mm:ss}] 已保存到 {SkiffPaths.SettingsPath}";
        _onSaved?.Invoke(settings);
    }

    private void RestoreDefaultsButton_Click(object sender, RoutedEventArgs e)
    {
        // The defaults carry Theme = "system", so Apply fills the appearance
        // combo back to "跟随系统" along with every other field.
        Apply(SettingsForm.ToFormData(SkiffSettings.Default));
        ValidationStatus.Text = string.Empty;
        StatusText.Text = "已填入默认值（主题为跟随系统），点击“保存”写盘。";
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void ShowErrors(IReadOnlyList<string> errors)
    {
        ValidationStatus.Text = string.Join(
            Environment.NewLine,
            errors.Select(error => "• " + error));
        StatusText.Text = "未保存：请修正下列问题。";
    }
}
