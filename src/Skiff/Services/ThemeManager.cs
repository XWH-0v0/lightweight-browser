using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using Skiff.Core;
using Skiff.Core.Settings;

namespace Skiff.Services;

/// <summary>
/// Owns the live application theme: the persisted mode (<c>system</c> /
/// <c>light</c> / <c>dark</c>), the effective theme resolved from it, and the
/// in-place replacement of the merged Light/Dark resource dictionary.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="App"/> merges <c>Themes/Controls.xaml</c>, <c>Themes/Icons.xaml</c>
/// and one theme dictionary (<c>Themes/Light.xaml</c> or <c>Themes/Dark.xaml</c>).
/// Only that last dictionary is ever swapped; Controls and Icons resolve their
/// brushes with <c>DynamicResource</c>, so a swap restyles every live control
/// and already-open window without rebuilding them.
/// </para>
/// <para>
/// Threading: <see cref="Apply"/> and <see cref="SetAndPersist"/> are expected on
/// the UI thread (they touch <see cref="Application.Resources"/>);
/// <see cref="Apply"/> marshals a background call through
/// <see cref="System.Windows.Threading.Dispatcher.BeginInvoke(Delegate)"/> so a
/// future off-thread caller can never mutate the resource dictionaries from the
/// wrong thread. <see cref="Changed"/> is always raised on that dispatcher; a
/// <c>UserPreferenceChanged</c> notification arriving on a system thread is
/// marshalled back the same way.
/// </para>
/// </remarks>
public static class ThemeManager
{
    private const string SystemMode = "system";
    private const string LightMode = "light";
    private const string DarkMode = "dark";

    private const string LightDictionaryUri = "pack://application:,,,/Themes/Light.xaml";
    private const string DarkDictionaryUri = "pack://application:,,,/Themes/Dark.xaml";
    private const string LightDictionaryMarker = "Themes/Light.xaml";
    private const string DarkDictionaryMarker = "Themes/Dark.xaml";

    private const string PersonalizeKeyPath =
        @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    private const string AppsUseLightThemeName = "AppsUseLightTheme";

    private static readonly Color LightHostBackground = Color.FromRgb(0xFF, 0xFF, 0xFF);
    private static readonly Color DarkHostBackground = Color.FromRgb(0x20, 0x21, 0x24);

    private static bool _listening;

    /// <summary>
    /// The configured theme value, normalized to <c>system</c>, <c>light</c> or
    /// <c>dark</c>. This is what the theme menu check state reflects.
    /// </summary>
    public static string Mode { get; private set; } = SystemMode;

    /// <summary>
    /// The effective theme, always <c>light</c> or <c>dark</c>. In
    /// <c>system</c> mode this follows the Windows app theme.
    /// </summary>
    public static string Current { get; private set; } = LightMode;

    /// <summary>
    /// Raised on the UI thread only when the configured mode or effective theme
    /// actually changes, so listeners
    /// (settings window link-up, WebView2 host background broadcast) can react
    /// to a theme change without polling <see cref="Current"/>.
    /// </summary>
    public static event Action? Changed;

    /// <summary>
    /// Native host background for the current theme (light: #FFFFFF, dark:
    /// #202124), used by the WebView2 host/window so no white flash appears
    /// between page loads.
    /// </summary>
    public static Color HostBackgroundColor =>
        string.Equals(Current, DarkMode, StringComparison.Ordinal)
            ? DarkHostBackground
            : LightHostBackground;

    /// <summary>
    /// App-start entry point: starts listening for Windows theme changes (only
    /// relevant in <c>system</c> mode) and applies <paramref name="mode"/>. Must
    /// run before the first window is created so the initial resources are the
    /// persisted theme.
    /// </summary>
    public static void Initialize(string mode)
    {
        if (!_listening)
        {
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            _listening = true;
        }

        Apply(mode);
    }

    /// <summary>
    /// Sets the configured mode, resolves it (<c>system</c> reads the registry),
    /// replaces the merged theme dictionary in place and raises
    /// <see cref="Changed"/> when the configured mode or the effective theme
    /// actually changed. Must be called on the UI thread; an off-thread call is
    /// marshalled to the application dispatcher instead of touching
    /// <see cref="Application.Resources"/> from the wrong thread.
    /// </summary>
    public static void Apply(string mode)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() => Apply(mode)));
            return;
        }

        ApplyCore(mode);
    }

    /// <summary>
    /// UI-thread body of <see cref="Apply"/>. Compares the mode and the effective
    /// theme before the swap so an idempotent <c>Apply</c> (for example the
    /// settings window re-reporting the value the menu already set) does not
    /// raise <see cref="Changed"/>, matching the OS-change path that only
    /// re-applies when the resolution differs.
    /// </summary>
    private static void ApplyCore(string mode)
    {
        var normalized = SkiffSettings.NormalizeTheme(mode);
        var resolved = string.Equals(normalized, SystemMode, StringComparison.Ordinal)
            ? ResolveSystemTheme()
            : normalized;

        var previousMode = Mode;
        var previousCurrent = Current;

        Mode = normalized;
        Current = resolved;

        ReplaceThemeDictionary(resolved);

        if (!string.Equals(previousMode, Mode, StringComparison.Ordinal)
            || !string.Equals(previousCurrent, Current, StringComparison.Ordinal))
        {
            RaiseChanged();
        }
    }

    /// <summary>
    /// Applies <paramref name="mode"/> immediately and then persists only the
    /// theme field: the settings file is re-read, updated with
    /// <c>with { Theme = ... }</c> and written atomically. A write failure is
    /// logged with <see cref="Debug.WriteLine(string)"/> and never thrown — the
    /// theme is already live and the menu action must not fail spuriously.
    /// </summary>
    public static void SetAndPersist(string mode)
    {
        Apply(mode);

        try
        {
            var path = SkiffPaths.SettingsPath;
            // Persist the normalized argument rather than Mode: a future off-thread
            // caller must not read a stale value that a queued Apply has not written yet.
            var settings = SkiffSettings.Load(path) with { Theme = SkiffSettings.NormalizeTheme(mode) };
            settings.Save(path);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"ThemeManager: failed to persist theme '{mode}': {ex}");
        }
    }

    /// <summary>
    /// Stops listening for Windows theme changes. Called from
    /// <see cref="App.OnExit"/> so a shutting-down process leaves no
    /// <see cref="SystemEvents"/> subscription behind.
    /// </summary>
    internal static void Detach()
    {
        if (!_listening)
        {
            return;
        }

        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _listening = false;
    }

    /// <summary>
    /// Resolves <c>system</c> through the per-user personalization key:
    /// <c>AppsUseLightTheme</c> 1 => light, 0 => dark. A missing value, a
    /// non-integer or any registry error degrades to light.
    /// </summary>
    private static string ResolveSystemTheme()
    {
        try
        {
            var value = Registry.GetValue(PersonalizeKeyPath, AppsUseLightThemeName, 1);
            if (value is int useLightTheme)
            {
                return useLightTheme == 0 ? DarkMode : LightMode;
            }

            return LightMode;
        }
        catch (Exception)
        {
            return LightMode;
        }
    }

    /// <summary>
    /// Finds the merged Light/Dark dictionary by its pack URI (its
    /// <see cref="ResourceDictionary.Source"/> contains <c>Themes/Light.xaml</c>
    /// or <c>Themes/Dark.xaml</c>) and replaces it in place at the same index.
    /// The Controls and Icons dictionaries are never touched. If no theme
    /// dictionary was merged (unexpected), the resolved one is appended.
    /// A dictionary that fails to load is logged and ignored: the current
    /// dictionary stays in place so a menu/settings action can never crash on a
    /// missing or corrupt theme resource.
    /// </summary>
    private static void ReplaceThemeDictionary(string resolved)
    {
        var application = Application.Current;
        if (application is null)
        {
            return;
        }

        var merged = application.Resources.MergedDictionaries;
        var useDark = string.Equals(resolved, DarkMode, StringComparison.Ordinal);

        ResourceDictionary replacement;
        try
        {
            replacement = new ResourceDictionary
            {
                Source = new Uri(useDark ? DarkDictionaryUri : LightDictionaryUri, UriKind.Absolute),
            };
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"ThemeManager: failed to load the '{resolved}' theme dictionary: {ex}");
            return;
        }

        for (var i = 0; i < merged.Count; i++)
        {
            var source = merged[i].Source?.OriginalString;
            if (source is null)
            {
                continue;
            }

            if (source.Contains(LightDictionaryMarker, StringComparison.OrdinalIgnoreCase)
                || source.Contains(DarkDictionaryMarker, StringComparison.OrdinalIgnoreCase))
            {
                merged[i] = replacement;
                return;
            }
        }

        merged.Add(replacement);
    }

    /// <summary>
    /// Raises <see cref="Changed"/> on the UI dispatcher. Without an
    /// <see cref="Application"/> (no WPF shell yet) there is no UI thread to
    /// marshal to, so the handlers run inline.
    /// </summary>
    private static void RaiseChanged()
    {
        var handler = Changed;
        if (handler is null)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            handler();
            return;
        }

        if (dispatcher.CheckAccess())
        {
            handler();
        }
        else
        {
            dispatcher.BeginInvoke(new Action(handler));
        }
    }

    /// <summary>
    /// Reacts to Windows personalization changes, but only while the configured
    /// mode is <c>system</c>: an explicit light/dark choice must ignore the OS
    /// theme. The event arrives on a system thread, so resolution and the
    /// dictionary swap are marshalled back to the UI dispatcher; unrelated
    /// preference changes that leave the effective theme unchanged are ignored.
    /// </summary>
    private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (!string.Equals(Mode, SystemMode, StringComparison.Ordinal))
        {
            return;
        }

        var application = Application.Current;
        if (application is null)
        {
            return;
        }

        application.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!string.Equals(Mode, SystemMode, StringComparison.Ordinal))
            {
                return;
            }

            if (string.Equals(ResolveSystemTheme(), Current, StringComparison.Ordinal))
            {
                return;
            }

            Apply(SystemMode);
        }));
    }
}
