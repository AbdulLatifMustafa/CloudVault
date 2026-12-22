namespace CloudVault.Desktop.Services;

using CloudVault.Application.Services;
using CloudVault.Infrastructure.Persistence;

/// <summary>
/// Isolated coordinator for System Tray icon, localization updates, event-driven transfer
/// tooltips, deduplicated desktop notifications, and Windows startup registration.
/// Keeps all System Tray responsibilities strictly outside MainViewModel.
/// </summary>
public sealed class TrayCoordinator : IDisposable
{
    private readonly NativeTrayIconService _tray;
    private readonly WindowsStartupService _startup;
    private readonly PreferencesService _prefs;
    private readonly ILocalizationService _loc;
    private readonly AppFileLogger _appLogger;
    private readonly NotificationDeduplicator _dedup = new(TimeSpan.FromSeconds(10));

    private int _lastUpCount;
    private int _lastDownCount;
    private bool _disposed;

    public bool IsTrayAvailable => _tray.IsAvailable && _tray.IsVisible;

    public event Action? OpenRequested;
    public event Action? SettingsRequested;
    public event Action? ExitRequested;

    public TrayCoordinator(
        NativeTrayIconService tray,
        WindowsStartupService startup,
        PreferencesService prefs,
        ILocalizationService loc,
        AppFileLogger appLogger)
    {
        _tray = tray;
        _startup = startup;
        _prefs = prefs;
        _loc = loc;
        _appLogger = appLogger;

        _tray.OpenRequested += HandleOpen;
        _tray.SettingsRequested += HandleSettings;
        _tray.ExitRequested += HandleExit;
        _loc.LanguageChanged += HandleLanguageChanged;
    }

    public void Initialize()
    {
        if (_prefs.Current.ShowTrayIcon)
        {
            var ok = _tray.SetVisible(true);
            if (!ok)
            {
                _appLogger.Write("WARN", "Tray", _loc.Get("Str_TrayInitWarning"));
            }
        }
        RefreshLocalizationAndTooltip();
    }

    public void ApplyShowTrayIcon(bool show)
    {
        _tray.SetVisible(show);
        if (show) RefreshLocalizationAndTooltip();
    }

    public Task<bool> SyncStartupRegistrationAsync()
        => _startup.ApplyAsync(_prefs.Current.StartWithWindows, _prefs.Current.StartMinimizedToTray);

    public void UpdateTransferCounts(int activeUploads, int activeDownloads)
    {
        if (activeUploads == _lastUpCount && activeDownloads == _lastDownCount) return;
        _lastUpCount = activeUploads;
        _lastDownCount = activeDownloads;
        RefreshLocalizationAndTooltip();
    }

    public void NotifyEvent(string category, string dedupKey, string titleKey, string bodyKey, bool isError = false, bool isWarning = false)
    {
        if (!_prefs.Current.NotificationsEnabled) return;
        if (!_dedup.ShouldEmit(category, dedupKey)) return;

        var title = _loc.Get(titleKey);
        var body = _loc.Get(bodyKey);
        _tray.ShowNotification(title, body, isError, isWarning);
    }

    public void NotifyTransferCompleted(bool isUpload, string safeFileName)
    {
        var key = isUpload ? $"up|{safeFileName}" : $"dl|{safeFileName}";
        NotifyEvent(
            isUpload ? "upload_ok" : "download_ok",
            key,
            isUpload ? "Str_NotifUploadCompleteTitle" : "Str_NotifDownloadCompleteTitle",
            isUpload ? "Str_NotifUploadCompleteBody" : "Str_NotifDownloadCompleteBody");
    }

    public void NotifyTransferFailed(string safeFileName)
        => NotifyEvent("transfer_err", safeFileName, "Str_NotifTransferFailedTitle", "Str_NotifTransferFailedBody", isError: true);

    public void NotifyStorageError(string key)
        => NotifyEvent("storage_err", key, "Str_NotifStorageErrorTitle", "Str_NotifTransferFailedBody", isWarning: true);

    public WindowCloseAction EvaluateWindowClose(bool isExplicitExit)
        => CloseActionPolicy.Evaluate(
            isExplicitExit,
            _prefs.Current.MinimizeToTrayOnClose,
            _prefs.Current.KeepRunningInBackground,
            IsTrayAvailable);

    private void RefreshLocalizationAndTooltip()
    {
        var isRtl = _loc.CurrentLanguage.StartsWith("ar", StringComparison.OrdinalIgnoreCase);
        var isIdle = _lastUpCount == 0 && _lastDownCount == 0;

        var tooltip = isIdle
            ? _loc.Get("Str_TrayTooltipIdle")
            : string.Format(_loc.Get("Str_TrayTooltipActive"), _lastUpCount, _lastDownCount);
        var activity = isIdle
            ? _loc.Get("Str_TrayActivityIdle")
            : string.Format(_loc.Get("Str_TrayActivityFormat"), _lastUpCount, _lastDownCount);

        _tray.UpdateMenuAndTooltip(
            tooltip,
            _loc.Get("Str_TrayOpenCloudVault"),
            activity,
            _loc.Get("Str_TrayOpenSettings"),
            _loc.Get("Str_TrayExit"),
            isRtl);
    }

    private void HandleOpen() => OpenRequested?.Invoke();
    private void HandleSettings() => SettingsRequested?.Invoke();
    private void HandleExit() => ExitRequested?.Invoke();
    private void HandleLanguageChanged(string _) => RefreshLocalizationAndTooltip();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _tray.OpenRequested -= HandleOpen;
        _tray.SettingsRequested -= HandleSettings;
        _tray.ExitRequested -= HandleExit;
        _loc.LanguageChanged -= HandleLanguageChanged;

        OpenRequested = null;
        SettingsRequested = null;
        ExitRequested = null;
        _dedup.Clear();
        _tray.Dispose();
    }
}
