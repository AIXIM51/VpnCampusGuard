using System.Windows;
using System.Windows.Media;
using VpnCampusGuard.Contracts;
using Application = System.Windows.Application;

namespace VpnCampusGuard.Themes;

public static class ThemeManager
{
    public static AppThemeMode Mode { get; private set; } = AppThemeMode.Dark;
    public static event Action? Changed;

    public static void Apply(AppThemeMode mode)
    {
        mode = mode == AppThemeMode.Light ? mode : AppThemeMode.Dark;
        if (Mode == mode) return;

        var dictionaries = Application.Current.Resources.MergedDictionaries;
        var palette = dictionaries.Single(d => d.Source?.OriginalString.Contains("Themes/Tokens.") == true);
        dictionaries[dictionaries.IndexOf(palette)] = new ResourceDictionary
        {
            Source = new Uri($"/VpnCampusGuard;component/Themes/Tokens.{mode}.xaml", UriKind.Relative)
        };
        Mode = mode;
        Changed?.Invoke();
    }

    // WinForms 与 WPF 共用语义色板。
    public static System.Drawing.Color DrawingColor(string key)
    {
        var color = ((SolidColorBrush)Application.Current.FindResource(key)).Color;
        return System.Drawing.Color.FromArgb(color.A, color.R, color.G, color.B);
    }
}
