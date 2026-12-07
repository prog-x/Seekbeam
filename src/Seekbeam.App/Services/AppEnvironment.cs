using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Seekbeam.App.Native;
using Seekbeam.Core.Config;
using ThemeMode = Seekbeam.Core.Config.ThemeMode;
using Microsoft.Win32;

namespace Seekbeam.App.Services;

/// <summary>
/// Theme (light/dark, follows Windows by default, also while running) and DWM window styling. Dark mode recolours the
/// theme brushes and merges Themes/DarkControls.xaml, which redraws the standard controls; light mode keeps their Windows look.
/// </summary>
public static class Theme
{
    private static ResourceDictionary? _darkControls;
    private static ThemeMode _mode;
    private static bool _followingWindows;

    public static bool IsDark(ThemeMode mode)
    {
        if (mode == ThemeMode.Dark) return true;
        if (mode == ThemeMode.Light) return false;
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch (Exception) { return false; }
    }

    public static void Apply(ThemeMode mode)
    {
        bool dark = IsDark(mode);
        var r = Application.Current.Resources;
        void Set(string key, string color) => r[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)) { };
        if (dark)
        {
            Set("BgBrush", "#FF202124"); Set("PanelBrush", "#FF2B2C30"); Set("FgBrush", "#FFF1F1F3"); Set("SubFgBrush", "#FF9AA0A6");
            Set("BorderBrush", "#FF3C4043"); Set("SelBrush", "#FF33415C"); Set("AccentBrush", "#FF8AB4F8"); Set("HighlightBrush", "#FFFFD54F");
            Set("InputBrush", "#FF2B2C30"); Set("OkBrush", "#FF5BD27A"); Set("WarnBrush", "#FFFFB74D");
        }
        else
        {
            Set("BgBrush", "#FFFFFFFF"); Set("PanelBrush", "#FFF5F6F8"); Set("FgBrush", "#FF1F2328"); Set("SubFgBrush", "#FF6B7280");
            Set("BorderBrush", "#FFD7DBE0"); Set("SelBrush", "#FFE3ECFD"); Set("AccentBrush", "#FF3B5BDB"); Set("HighlightBrush", "#FFB45309");
            Set("InputBrush", "#FFFFFFFF"); Set("OkBrush", "#FF1E8E3E"); Set("WarnBrush", "#FFC07800");
        }
        r["IsDarkTheme"] = dark;
        var merged = r.MergedDictionaries;
        if (dark)
        {
            try
            {
                _darkControls ??= LoadDarkControls();
                if (!merged.Contains(_darkControls)) merged.Add(_darkControls);
            }
            catch (Exception ex) // never block startup over a style: the dark brushes alone still apply
            {
                Seekbeam.Core.Diagnostics.Log.Error("Theme", "Dark control styles: " + (ex.InnerException ?? ex).ToString());
            }
        }
        else if (_darkControls != null) merged.Remove(_darkControls);
        // Windows already shown keep their title bar colour otherwise.
        foreach (Window w in Application.Current.Windows)
            if (new WindowInteropHelper(w).Handle != IntPtr.Zero) StyleWindow(w, dark);
        _mode = mode;
        if (!_followingWindows)
        {
            _followingWindows = true;
            SystemEvents.UserPreferenceChanged += (_, e) =>
            {
                // Light/dark switch in Windows Settings (Personalisation › Colours) arrives as a General preference change.
                if (e.Category == UserPreferenceCategory.General && _mode == ThemeMode.System)
                    Application.Current?.Dispatcher.BeginInvoke(() => { if (IsDark(ThemeMode.System) != (bool)Application.Current.Resources["IsDarkTheme"]) Apply(ThemeMode.System); });
            };
        }
    }

    /// <summary>
    /// Themes/DarkControls.xaml, plus the system colours still used by the Windows templates (focus rectangle, scroll-bar
    /// corner, text selection…), set next to the theme brushes of <see cref="Apply"/>.
    /// </summary>
    private static ResourceDictionary LoadDarkControls()
    {
        var d = new ResourceDictionary { Source = new Uri("/Seekbeam;component/Themes/DarkControls.xaml", UriKind.Relative) };
        void Sys(ResourceKey key, string color) => d[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        Sys(SystemColors.ControlBrushKey, "#FF202124");
        Sys(SystemColors.WindowBrushKey, "#FF2B2C30");
        Sys(SystemColors.ControlTextBrushKey, "#FFF1F1F3");
        Sys(SystemColors.WindowTextBrushKey, "#FFF1F1F3");
        Sys(SystemColors.GrayTextBrushKey, "#FF9AA0A6");
        Sys(SystemColors.HighlightBrushKey, "#FF3B6FD8");
        Sys(SystemColors.HighlightTextBrushKey, "#FFFFFFFF");
        Sys(SystemColors.InactiveSelectionHighlightBrushKey, "#FF33415C");
        Sys(SystemColors.InactiveSelectionHighlightTextBrushKey, "#FFF1F1F3");
        Sys(SystemColors.InfoBrushKey, "#FF2B2C30");
        Sys(SystemColors.InfoTextBrushKey, "#FFF1F1F3");
        Sys(SystemColors.MenuBrushKey, "#FF2B2C30");
        Sys(SystemColors.MenuTextBrushKey, "#FFF1F1F3");
        return d;
    }

    /// <summary>Rounded corners (Windows 11) and dark title bar for a window.</summary>
    public static void StyleWindow(Window w, bool dark)
    {
        var h = new WindowInteropHelper(w).EnsureHandle();
        int round = Win32.DWMWCP_ROUND;
        Win32.DwmSetWindowAttribute(h, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        int d = dark ? 1 : 0;
        Win32.DwmSetWindowAttribute(h, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref d, sizeof(int));
    }
}

/// <summary>"Start with Windows": HKCU Run key (per-user, no elevation, no file written).</summary>
public static class StartupRegistration
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "Seekbeam";

    public static void Apply(bool enabled)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(Key, writable: true) ?? Registry.CurrentUser.CreateSubKey(Key);
            if (enabled && Environment.ProcessPath is { } exe) k.SetValue(Name, $"\"{exe}\" --background");
            else if (k.GetValue(Name) != null) k.DeleteValue(Name, false);
        }
        catch (Exception ex) { Seekbeam.Core.Diagnostics.Log.Warn("Startup", ex.Message); }
    }
}
