namespace CloudVault.Desktop.Services;

using System.Windows;
using CloudVault.Desktop.Models;
using Microsoft.Win32;

public sealed class ThemeService : IThemeService
{
    private const string DarkUri = "Themes/DarkTheme.xaml";
    private const string LightUri = "Themes/LightTheme.xaml";

    public AppThemeMode CurrentMode { get; private set; } = AppThemeMode.Dark;
    public bool IsDarkActive { get; private set; } = true;

    public event Action<AppThemeMode, bool>? ThemeChanged;

    public void Apply(AppThemeMode mode)
    {
        CurrentMode = mode;
        var useDark = mode switch
        {
            AppThemeMode.Dark => true,
            AppThemeMode.Light => false,
            AppThemeMode.System => !IsSystemLightTheme(),
            _ => true
        };

        IsDarkActive = useDark;
        var targetSource = new Uri(useDark ? DarkUri : LightUri, UriKind.Relative);

        var merged = Application.Current.Resources.MergedDictionaries;
        var existing = merged.FirstOrDefault(d =>
            d.Source is not null &&
            (d.Source.OriginalString.EndsWith("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) ||
             d.Source.OriginalString.EndsWith("LightTheme.xaml", StringComparison.OrdinalIgnoreCase)));

        var newDict = new ResourceDictionary { Source = targetSource };
        if (existing is not null)
        {
            var idx = merged.IndexOf(existing);
            merged[idx] = newDict;
        }
        else
        {
            merged.Insert(0, newDict);
        }

        ThemeChanged?.Invoke(CurrentMode, IsDarkActive);
    }

    public static bool IsSystemLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var val = key?.GetValue("AppsUseLightTheme");
            return val is int i && i == 1;
        }
        catch
        {
            return false;
        }
    }
}
