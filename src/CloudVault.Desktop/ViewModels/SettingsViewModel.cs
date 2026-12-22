namespace CloudVault.Desktop.ViewModels;

using CloudVault.Application.Services;
using CloudVault.Desktop.Models;
using CloudVault.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;

/// <summary>
/// Manages macOS System Settings navigation category, theme/language preferences,
/// and user profile draft editing.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly PreferencesService _prefs;
    private readonly IThemeService _theme;
    private readonly ILocalizationService _loc;
    private readonly SessionService _session;
    private readonly Action<string, string, string> _toast;
    private readonly Action<string, string> _showError;
    private readonly Action _onSettingsChanged;

    public SettingsViewModel(
        PreferencesService prefs,
        IThemeService theme,
        ILocalizationService loc,
        SessionService session,
        Action<string, string, string> toast,
        Action<string, string> showError,
        Action onSettingsChanged)
    {
        _prefs = prefs;
        _theme = theme;
        _loc = loc;
        _session = session;
        _toast = toast;
        _showError = showError;
        _onSettingsChanged = onSettingsChanged;

        _category = "General";
        _themeMode = _prefs.Current.ThemeMode;
    }

    [ObservableProperty] private string _category;
    [ObservableProperty] private AppThemeMode _themeMode;
    [ObservableProperty] private string _profileNameDraft = "";

    public bool IsGeneral => Category == "General";
    public bool IsAccount => Category == "Account";
    public bool IsSecurity => Category == "Security";
    public bool IsTelegram => Category == "Telegram";
    public bool IsTransfers => Category == "Transfers";
    public bool IsAbout => Category == "About";

    partial void OnCategoryChanged(string value)
    {
        OnPropertyChanged(nameof(IsGeneral));
        OnPropertyChanged(nameof(IsAccount));
        OnPropertyChanged(nameof(IsSecurity));
        OnPropertyChanged(nameof(IsTelegram));
        OnPropertyChanged(nameof(IsTransfers));
        OnPropertyChanged(nameof(IsAbout));
        _onSettingsChanged();
    }

    partial void OnThemeModeChanged(AppThemeMode value)
    {
        _theme.Apply(value);
        _prefs.Current.ThemeMode = value;
        _prefs.Save();
        _onSettingsChanged();
    }

    public void ToggleLanguage()
    {
        var next = _loc.CurrentLanguage == "ar-EG" ? "en-US" : "ar-EG";
        ApplyLanguage(next);
    }

    public void ApplyLanguage(string langCode)
    {
        _prefs.Current.LanguageCode = langCode;
        _prefs.Save();
        _loc.SetLanguage(langCode);
        _onSettingsChanged();
    }

    public void CycleTheme()
    {
        ThemeMode = ThemeMode switch
        {
            AppThemeMode.Dark => AppThemeMode.Light,
            AppThemeMode.Light => AppThemeMode.System,
            _ => AppThemeMode.Dark
        };
    }

    public void SetTheme(AppThemeMode mode) => ThemeMode = mode;

    public async Task SaveProfileAsync(bool appLockEnabled, Action notifyUser)
    {
        if (_session.CurrentUser is null) return;
        var res = await _session.UpdateProfileAsync(ProfileNameDraft, appLockEnabled, _session.CurrentUser.AutoLockMinutes);
        if (!res.IsSuccess)
        {
            _showError("Profile Error", res.Error?.Message ?? "Could not save profile.");
            return;
        }
        notifyUser();
        _toast("Profile Saved", "Local account details updated.", "success");
    }
}
