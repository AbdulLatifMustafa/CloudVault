namespace CloudVault.Desktop.Services;

using System.IO;
using System.Text.Json;
using CloudVault.Desktop.Models;
using CloudVault.Infrastructure.Configuration;

public sealed class AppPreferences
{
    public AppThemeMode ThemeMode { get; set; } = AppThemeMode.System;
    public string LanguageCode { get; set; } = "en-US";
    public ExplorerViewMode ViewMode { get; set; } = ExplorerViewMode.Grid;
    public FileSortField SortField { get; set; } = FileSortField.Date;
    public bool SortDescending { get; set; } = true;
    public string DefaultDownloadFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    public bool ConfirmBeforeDelete { get; set; } = true;
    public bool ReducedMotion { get; set; }
    public bool NotificationsEnabled { get; set; } = true;
    public bool StartWithWindows { get; set; }
    public bool StartMinimizedToTray { get; set; }
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool ShowTrayIcon { get; set; } = true;
    public bool KeepRunningInBackground { get; set; } = true;
    public bool AutoRefreshEnabled { get; set; } = true;
    public int MaxConcurrentTransfers { get; set; } = 3;
    public bool RememberWindowBounds { get; set; } = true;
    public HashSet<Guid> FavoriteFileIds { get; set; } = [];
    public HashSet<string> VirtualFolders { get; set; } = [];
    public TransferBandwidthPreferences Bandwidth { get; set; } = new();
}

/// <summary>
/// Persists UI preferences locally under LocalAppData (non-destructively preserving
/// existing preferences.json fields from prior versions, while ignoring obsolete ApiBaseUrl).
/// </summary>
public sealed class PreferencesService
{
    private readonly string _path;
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public AppPreferences Current { get; private set; }

    public PreferencesService(LocalPaths? paths = null)
    {
        var dir = paths?.DataRootPath
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CloudVault");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "preferences.json");
        Current = Load();
    }

    private AppPreferences Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var json = File.ReadAllText(_path);
                return JsonSerializer.Deserialize<AppPreferences>(json, JsonOpts) ?? new AppPreferences();
            }
        }
        catch
        {
            // Fall back safely if file is malformed.
        }
        return new AppPreferences();
    }

    public void Save()
    {
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Current, JsonOpts));
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
            // Non-fatal preference save failure.
        }
    }
}
