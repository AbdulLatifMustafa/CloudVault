namespace CloudVault.Desktop.ViewModels;

using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CloudVault.Application.Services;
using CloudVault.Desktop.Models;
using CloudVault.Desktop.Services;
using CloudVault.Domain.Common;
using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;
using CloudVault.Domain.ValueObjects;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

/// <summary>
/// Lightweight composition and navigation coordinator for CloudVault Desktop.
/// Delegates domain/UI state and workflows to 7 dedicated SRP child ViewModels:
/// Auth, Security, Transfers, Storage, Explorer, Activity, and Settings.
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly SessionService _session;
    private readonly FileManagerService _files;
    private readonly TransferService _transfers;
    private readonly IStorageSettingsService _storageSettings;
    private readonly IRemotePairingService _pairing;
    private readonly IVaultSyncService _vaultSync;
    private readonly ILocalDatabaseMaintenance _dbMaintenance;
    private readonly PreferencesService _prefs;
    private readonly IThemeService _theme;
    private readonly ILocalizationService _loc;
    private readonly IFlowDirectionService _flow;
    private readonly IAdaptiveLayoutService _adaptive;
    private readonly ITransferSettingsService _transferSettings;
    private readonly ITransferMetricsService _metrics;
    private readonly TrayCoordinator _tray;
    private readonly DispatcherTimer _metricsTimer;

    // Dedicated SRP Child ViewModels (genuine composition, not partial classes)
    public ActivityViewModel Activity { get; }
    public DatabaseSqlViewModel SqlViewer { get; }
    public TransfersViewModel Transfers { get; }
    public SecurityViewModel Security { get; }
    public StorageViewModel Storage { get; }
    public AuthenticationViewModel Auth { get; }
    public ExplorerViewModel Explorer { get; }
    public SettingsViewModel Settings { get; }

    // Navigation & shell UI state
    [ObservableProperty] private NavigationSection _currentSection = NavigationSection.Overview;
    [ObservableProperty] private bool _isAuthenticated;
    [ObservableProperty] private bool _isAppLocked;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isInspectorOpen;
    [ObservableProperty] private bool _isProfileMenuOpen;
    [ObservableProperty] private bool _isTransferPopupOpen;
    [ObservableProperty] private string _statusMessage = "Local vault ready";
    [ObservableProperty] private StorageUsageSummary? _usage;
    [ObservableProperty] private string _shareEmail = "";
    [ObservableProperty] private string _sharePermission = "read";
    [ObservableProperty] private string _previewText = "";
    [ObservableProperty] private BitmapImage? _previewImage;

    // Dialogs
    [ObservableProperty] private bool _isConfirmOpen;
    [ObservableProperty] private string _confirmTitle = "";
    [ObservableProperty] private string _confirmMessage = "";
    [ObservableProperty] private string _confirmButtonText = "Confirm";
    [ObservableProperty] private bool _confirmIsDanger;
    private Func<Task>? _confirmAction;

    [ObservableProperty] private bool _isPromptOpen;
    [ObservableProperty] private string _promptTitle = "";
    [ObservableProperty] private string _promptLabel = "";
    [ObservableProperty] private string _promptValue = "";
    [ObservableProperty] private string _promptConfirmText = "Save";
    private Func<string, Task>? _promptAction;

    [ObservableProperty] private bool _isErrorDialogOpen;
    [ObservableProperty] private string _errorDialogTitle = "Error";
    [ObservableProperty] private string _errorDialogMessage = "";

    public MainViewModel(
        SessionService session,
        FileManagerService files,
        TransferService transfers,
        IStorageSettingsService storageSettings,
        IStorageProviderRouter providerRouter,
        IRemotePairingService pairing,
        ISmartShareService smartShare,
        IDevicePresenceService devicePresence,
        IVaultSyncService vaultSync,
        OneTimeCodeManager otp,
        IDeduplicationIntegrityService integrity,
        ILocalDatabaseMaintenance dbMaintenance,
        ISqlDiagnosticsService sqlDiagnostics,
        PreferencesService prefs,
        IThemeService theme,
        ILocalizationService loc,
        ICultureService culture,
        IFlowDirectionService flow,
        IAdaptiveLayoutService adaptive,
        IAccessibilityService a11y,
        ITransferSettingsService transferSettings,
        ITransferScheduler scheduler,
        ITransferMetricsService metrics,
        TrayCoordinator tray)
    {
        _ = providerRouter;
        _ = a11y;
        _ = scheduler;

        _session = session;
        _files = files;
        _transfers = transfers;
        _storageSettings = storageSettings;
        _pairing = pairing;
        _vaultSync = vaultSync;
        _dbMaintenance = dbMaintenance;
        _prefs = prefs;
        _theme = theme;
        _loc = loc;
        _flow = flow;
        _adaptive = adaptive;
        _transferSettings = transferSettings;
        _metrics = metrics;
        _tray = tray;

        Activity = new ActivityViewModel(files, () => NotificationsEnabled);
        SqlViewer = new DatabaseSqlViewModel(sqlDiagnostics, dbMaintenance, () => IsArabic, Toast, ShowErrorDialog);
        Transfers = new TransfersViewModel(
            files,
            () => CurrentSection,
            () => IsArabic,
            Toast,
            ShowErrorDialog,
            (t, d, onAccept) => OpenConfirm(t, d, IsArabic ? "مسح" : "Clear", true, onAccept),
            NotifyTransferCounts);
        Security = new SecurityViewModel(
            vaultSync,
            devicePresence,
            session,
            () => IsArabic,
            Toast,
            ShowErrorDialog,
            RefreshAsync,
            LogoutAsync);
        Storage = new StorageViewModel(
            storageSettings,
            pairing,
            integrity,
            dbMaintenance,
            session,
            loc,
            () => IsArabic,
            () => CurrentUserName,
            s => StatusMessage = s,
            Toast,
            ShowErrorDialog,
            key => { Security.GeneratedRecoveryKey = key; NotifyUser(); },
            async () =>
            {
                await RefreshAsync();
                await LoadHistoryAndAuditAsync();
                await Security.RefreshStatusAsync();
                NotifyUser();
            },
            RefreshAsync,
            () => _vaultSync.PushManifestAsync());
        Explorer = new ExplorerViewModel(
            files,
            smartShare,
            prefs,
            () => CurrentSection,
            () => IsArabic,
            s => StatusMessage = s,
            Toast,
            ShowErrorDialog,
            () =>
            {
                OnPropertyChanged(nameof(ShowEmptyExplorer));
                OnPropertyChanged(nameof(TotalFilesCount));
                OnPropertyChanged(nameof(FavoritesCount));
            });
        Settings = new SettingsViewModel(
            prefs,
            theme,
            loc,
            session,
            Toast,
            ShowErrorDialog,
            NotifyComputed);
        Auth = new AuthenticationViewModel(
            session,
            storageSettings,
            pairing,
            devicePresence,
            otp,
            loc,
            () => IsArabic,
            Toast,
            s => StatusMessage = s,
            () => Storage.DiscoveredChats,
            has => Storage.HasDiscoveredChats = has,
            OnAuthenticatedAsync,
            locked => IsAppLocked = locked);

        // Relay PropertyChanged notifications from child VMs for seamless top-level XAML bindings
        Transfers.PropertyChanged += (_, e) => RelayTransferPropertyChanged(e.PropertyName);
        Security.PropertyChanged += (_, e) => RelaySecurityPropertyChanged(e.PropertyName);
        Storage.PropertyChanged += (_, e) => RelayStoragePropertyChanged(e.PropertyName);
        Explorer.PropertyChanged += (_, e) => RelayExplorerPropertyChanged(e.PropertyName);
        Settings.PropertyChanged += (_, e) => RelaySettingsPropertyChanged(e.PropertyName);
        Auth.PropertyChanged += (_, e) => RelayAuthPropertyChanged(e.PropertyName);

        _theme.Apply(Settings.ThemeMode);
        _loc.SetLanguage(_prefs.Current.LanguageCode);
        _theme.ThemeChanged += (_, _) => NotifyComputed();
        _loc.LanguageChanged += _ => NotifyComputed();
        _flow.DirectionChanged += _ => OnPropertyChanged(nameof(CurrentFlowDirection));
        _adaptive.LayoutChanged += _ => NotifyLayout();
        _transferSettings.SettingsChanged += NotifyBandwidthChanged;

        _metricsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _metricsTimer.Tick += (_, _) => RefreshLiveMetrics();
        _metricsTimer.Start();

        NotifyLayout();
        Explorer.RebuildBreadcrumbs();
        Explorer.RefreshActiveSmartShares();
    }

    private async Task OnAuthenticatedAsync(UserProfile user, string? recoveryKey)
    {
        if (!string.IsNullOrWhiteSpace(recoveryKey))
            Security.GeneratedRecoveryKey = recoveryKey;
        Settings.ProfileNameDraft = user.Name;
        Security.AppLockEnabled = user.AppLockEnabled;
        await Storage.LoadSettingsAsync();
        IsAuthenticated = true;
        IsAppLocked = false;
        NotifyUser();
        await RefreshAsync();
        await LoadHistoryAndAuditAsync();
        await AutoRecoverFromRemoteManifestIfEmptyAsync(user.Id);
        _ = Security.RefreshStatusAsync();
    }

    private bool _isAutoRecovering;

    private async Task AutoRecoverFromRemoteManifestIfEmptyAsync(Guid userId)
    {
        if (_isAutoRecovering || Explorer.AllFiles.Count > 0) return;
        _isAutoRecovering = true;
        try
        {
            var snap = await _storageSettings.GetSnapshotAsync();
            if (!snap.Remote.HasCredential) return;

            StatusMessage = IsArabic
                ? "قاعدة البيانات فارغة — جارٍ التحقق تلقائياً من الملفات المرفوعة في تيليجرام…"
                : "Local database is empty — checking Telegram for previously uploaded files…";

            var pullRes = await _vaultSync.PullAndMergeManifestAsync(userId);
            if (!pullRes.IsSuccess || pullRes.Value is null)
            {
                StatusMessage = pullRes.Error?.Kind switch
                {
                    ErrorKind.NotFound => IsArabic ? "لا يوجد فهرس مثبّت سابق في القناة" : "No previous pinned manifest found in channel",
                    ErrorKind.Integrity => pullRes.Error.Message,
                    ErrorKind.Network => IsArabic ? "تعذّر الاتصال بتيليجرام لاستعادة الفهرس" : "Could not reach Telegram to recover manifest",
                    _ => IsArabic ? "لا يمكن استعادة الفهرس حالياً" : "Manifest recovery unavailable"
                };
                return;
            }

            if (pullRes.Value.CurrentDeviceRevoked)
            {
                await LogoutAsync();
                ShowErrorDialog(
                    IsArabic ? "تم إيقاف هذا الجهاز" : "Device Revoked",
                    IsArabic ? "تم سحب صلاحية هذا الجهاز عن بُعد من القناة." : "This device was remotely revoked from the vault channel.");
                return;
            }

            if (pullRes.Value.NewRemoteFiles > 0 || pullRes.Value.MetadataUpserted > 0)
            {
                await RefreshAsync();
                await LoadHistoryAndAuditAsync();
                var count = Math.Max(pullRes.Value.NewRemoteFiles, pullRes.Value.MetadataUpserted);
                Toast(
                    IsArabic ? "تمت استعادة الملفات تلقائياً" : "Files Recovered Automatically",
                    IsArabic
                        ? $"تم جلب {count} ملف من فهرس تيليجرام المثبّت بدون إعادة تحميل."
                        : $"Recovered {count} file(s) from pinned Telegram manifest (metadata only).",
                    "success");
                StatusMessage = IsArabic ? $"تمت استعادة {count} ملف من تيليجرام" : $"Recovered {count} file(s) from Telegram";
            }
        }
        catch
        {
            StatusMessage = IsArabic ? "تعذّرت الاستعادة التلقائية — يمكنك إعادة المحاولة من الأمان" : "Auto-recovery skipped — you can retry from Security settings";
        }
        finally
        {
            _isAutoRecovering = false;
        }
    }

    public async Task InitializeAsync()
    {
        try
        {
            await _dbMaintenance.InitializeAsync();
            OnPropertyChanged(nameof(DatabasePathLabel));
            await Storage.LoadSettingsAsync();

            var hasUser = await _session.HasAnyUserAsync();
            var snap = await _storageSettings.GetSnapshotAsync();
            Auth.IsBotLinkedForLogin = snap.Remote.HasCredential;

            if (hasUser)
            {
                var primary = await _session.GetPrimaryLocalUserAsync();
                if (primary.IsSuccess && primary.Value is not null)
                    Auth.QuickLoginUserName = primary.Value.Name;
            }

            if (!hasUser || !Auth.IsBotLinkedForLogin)
            {
                Auth.LoginMode = LoginAuthMode.NewBotSetup;
                Auth.OnboardingStep = 1;
                IsAuthenticated = false;
                StatusMessage = IsArabic ? "اربط بوت تيليجرام لبدء استخدام الخزنة" : "Link your Telegram bot to start";
                return;
            }

            var restore = await _session.RestoreSessionAsync();
            if (restore.IsSuccess && restore.Value is not null)
            {
                IsAuthenticated = true;
                IsAppLocked = _session.IsLocked;
                Settings.ProfileNameDraft = restore.Value.Name;
                Auth.QuickLoginUserName = restore.Value.Name;
                Security.AppLockEnabled = restore.Value.AppLockEnabled;
                StatusMessage = IsAppLocked ? "Vault locked" : "Local vault ready";
                NotifyUser();
                await RefreshAsync();
                await LoadHistoryAndAuditAsync();
                await AutoRecoverFromRemoteManifestIfEmptyAsync(restore.Value.Id);
            }
            else
            {
                Auth.LoginMode = LoginAuthMode.QuickSignIn;
                Auth.IsOfflineKeyLoginMode = false;
                Auth.IsOtpChallengeActive = false;
                IsAuthenticated = false;
                StatusMessage = IsArabic ? "سجّل الدخول عبر رمز البوت" : "Sign in via Telegram bot code";
            }
        }
        catch (Exception ex)
        {
            ShowErrorDialog("Initialization Error", $"Could not initialize local SQLite vault: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------
    // Forwarding Collections & Properties (preserves 100% of XAML bindings)
    // ------------------------------------------------------------------
    public ObservableCollection<ExplorerItem> VisibleItems => Explorer.VisibleItems;
    public ObservableCollection<ExplorerItem> RecentFiles => Explorer.RecentFiles;
    public ObservableCollection<BreadcrumbSegment> Breadcrumbs => Explorer.Breadcrumbs;
    public ObservableCollection<DeletedSessionItem> TrashItems => Explorer.TrashItems;
    public ObservableCollection<FileShareGrant> SelectedFileShares => Explorer.SelectedFileShares;
    public ObservableCollection<string> AvailableFolders => Explorer.AvailableFolders;
    public ObservableCollection<SmartShareLinkInfo> ActiveSmartShares => Explorer.ActiveSmartShares;
    public ObservableCollection<SmartShareLinkInfo> FilteredActiveSmartShares => Explorer.FilteredActiveSmartShares;
    public ObservableCollection<ExplorerItem> ShareableVaultFiles => Explorer.ShareableVaultFiles;
    public ObservableCollection<ExplorerItem> PagedShareableVaultFiles => Explorer.PagedShareableVaultFiles;
    public ObservableCollection<int> SharedPageNumbers => Explorer.SharedPageNumbers;
    public int[] SharedPageSizeChoices => Explorer.SharedPageSizeChoices;

    public ObservableCollection<ActivityItem> ActivityLog => Activity.ActivityLog;
    public ObservableCollection<ToastNotification> Toasts => Activity.Toasts;

    public ObservableCollection<DiscoveredChatTarget> DiscoveredChats => Storage.DiscoveredChats;
    public ObservableCollection<SyncedDeviceRecord> SyncedDevicesRegistry => Security.SyncedDevicesRegistry;

    public int[] TransferPageSizeChoices => Transfers.PageSizeChoices;
    public ObservableCollection<TransferEntry> ActiveUploads => Transfers.ActiveUploads;
    public ObservableCollection<TransferEntry> ActiveDownloads => Transfers.ActiveDownloads;
    public ObservableCollection<TransferEntry> PagedUploadItems => Transfers.PagedUploadItems;
    public ObservableCollection<TransferEntry> PagedDownloadItems => Transfers.PagedDownloadItems;
    public ObservableCollection<TransferEntry> PagedHistoryItems => Transfers.PagedHistoryItems;
    public ObservableCollection<int> TransferPageNumbers => Transfers.PageNumbers;
    public ObservableCollection<TransferEntry> ActiveTransfersList => Transfers.ActiveTransfersList;

    // Transfer forwarding properties
    public int TransferPageSize { get => Transfers.PageSize; set => Transfers.PageSize = value; }
    public string TransferSearchQuery { get => Transfers.SearchQuery; set => Transfers.SearchQuery = value; }
    public string TransferFileTypeFilter { get => Transfers.FileTypeFilter; set => Transfers.FileTypeFilter = value; }
    public bool TransferViewAsGrid { get => Transfers.ViewAsGrid; set => Transfers.ViewAsGrid = value; }
    public bool TransferViewAsList => Transfers.ViewAsList;
    public int TransferCurrentPage { get => Transfers.CurrentPage; set => Transfers.CurrentPage = value; }
    public int TransferTotalPages { get => Transfers.TotalPages; set => Transfers.TotalPages = value; }
    public int TransferTotalFilteredCount => Transfers.TotalFilteredCount;
    public string TransferPageRangeLabel => Transfers.PageRangeLabel;
    public bool TransferCanPrevPage => Transfers.CanPrevPage;
    public bool TransferCanNextPage => Transfers.CanNextPage;
    public bool ShowTransferPagination => Transfers.ShowPagination;
    public bool IsTransferTypeAll => Transfers.IsTypeAll;
    public bool IsTransferTypeText => Transfers.IsTypeText;
    public bool IsTransferTypeImage => Transfers.IsTypeImage;
    public bool IsTransferTypeVideo => Transfers.IsTypeVideo;
    public bool IsTransferTypeAudio => Transfers.IsTypeAudio;
    public bool IsTransferTypeArchive => Transfers.IsTypeArchive;
    public bool IsTransferTypeCode => Transfers.IsTypeCode;
    public int RecentUploadsCount => Transfers.RecentUploadsCount;
    public int TotalDownloadsCount => Transfers.TotalDownloadsCount;
    public int ActiveUploadsCount => Transfers.ActiveUploadsCount;
    public int ActiveDownloadsCount => Transfers.ActiveDownloadsCount;
    public int TotalActiveTransfers => Transfers.TotalActiveTransfers;
    public bool HasActiveTransfers => Transfers.HasActiveTransfers;
    public string ActiveTransferBadgeText => Transfers.ActiveBadgeText;

    // Explorer forwarding properties
    public string CurrentFolderPath { get => Explorer.CurrentFolderPath; set => Explorer.CurrentFolderPath = value; }
    public string SearchQuery { get => Explorer.SearchQuery; set => Explorer.SearchQuery = value; }
    public string ExplorerFileTypeFilter { get => Explorer.FileTypeFilter; set => Explorer.FileTypeFilter = value; }
    public ExplorerViewMode ViewMode { get => Explorer.ViewMode; set => Explorer.ViewMode = value; }
    public FileSortField SortField { get => Explorer.SortField; set => Explorer.SortField = value; }
    public bool SortDescending { get => Explorer.SortDescending; set => Explorer.SortDescending = value; }
    public ExplorerItem? SelectedItem { get => Explorer.SelectedItem; set => Explorer.SelectedItem = value; }
    public ExplorerItem? SelectedSharedItem { get => Explorer.SelectedSharedItem; set => Explorer.SelectedSharedItem = value; }
    public bool SmartShareAllowDownload { get => Explorer.SmartShareAllowDownload; set => Explorer.SmartShareAllowDownload = value; }
    public int SmartShareDurationMinutes { get => Explorer.SmartShareDurationMinutes; set => Explorer.SmartShareDurationMinutes = value; }
    public string LastSmartShareUrl => Explorer.LastSmartShareUrl;
    public bool IsShareBusy => Explorer.IsShareBusy;
    public bool HasActiveSmartShares => Explorer.HasActiveSmartShares;
    public bool HasFilteredActiveSmartShares => Explorer.HasFilteredActiveSmartShares;
    public bool ShowNoActiveSharesBanner => Explorer.ShowNoActiveSharesBanner;
    public bool HasShareableVaultFiles => Explorer.HasShareableVaultFiles;
    public string SharedSearchQuery { get => Explorer.SharedSearchQuery; set => Explorer.SharedSearchQuery = value; }
    public int SharedPageSize { get => Explorer.SharedPageSize; set => Explorer.SharedPageSize = value; }
    public int SharedCurrentPage { get => Explorer.SharedCurrentPage; set => Explorer.SharedCurrentPage = value; }
    public int SharedTotalPages => Explorer.SharedTotalPages;
    public int SharedTotalFilteredCount => Explorer.SharedTotalFilteredCount;
    public string SharedPageRangeLabel => Explorer.SharedPageRangeLabel;
    public bool SharedCanPrevPage => Explorer.SharedCanPrevPage;
    public bool SharedCanNextPage => Explorer.SharedCanNextPage;
    public bool ShowSharedPagination => Explorer.ShowSharedPagination;
    public bool IsPublicTunnelActive => Explorer.IsPublicTunnelActive;
    public bool IsPublicTunnelBusy => Explorer.IsPublicTunnelBusy;
    public string PublicTunnelStatusText => Explorer.PublicTunnelStatusText;
    public string MoveTargetFolder { get => Explorer.MoveTargetFolder; set => Explorer.MoveTargetFolder = value; }
    public bool CanNavigateBack => Explorer.CanNavigateBack;
    public bool CanNavigateForward => Explorer.CanNavigateForward;
    public bool IsGridMode => ViewMode == ExplorerViewMode.Grid;
    public bool IsListMode => ViewMode == ExplorerViewMode.List;
    public bool IsColumnsMode => ViewMode == ExplorerViewMode.Columns;
    public bool IsExplorerTypeAll => Explorer.IsTypeAll;
    public bool IsExplorerTypeText => Explorer.IsTypeText;
    public bool IsExplorerTypeImage => Explorer.IsTypeImage;
    public bool IsExplorerTypeVideo => Explorer.IsTypeVideo;
    public bool IsExplorerTypeAudio => Explorer.IsTypeAudio;
    public bool IsExplorerTypeArchive => Explorer.IsTypeArchive;
    public bool IsExplorerTypeCode => Explorer.IsTypeCode;
    public bool ShowEmptyExplorer => !IsLoading && VisibleItems.Count == 0;
    public int TotalFilesCount => Explorer.TotalFilesCount;
    public int FavoritesCount => Explorer.FavoritesCount;

    // Auth forwarding properties
    public bool IsSigningIn => Auth.IsSigningIn;
    public string AuthError => Auth.AuthError;
    public string AuthSuccessMessage => Auth.AuthSuccessMessage;
    public string UnlockError => Auth.UnlockError;
    public LoginAuthMode LoginMode { get => Auth.LoginMode; set => Auth.LoginMode = value; }
    public bool IsBotLinkedForLogin => Auth.IsBotLinkedForLogin;
    public int OnboardingStep => Auth.OnboardingStep;
    public bool AutoBackupOnSetup { get => Auth.AutoBackupOnSetup; set => Auth.AutoBackupOnSetup = value; }
    public string VerifiedBotHandle => Auth.VerifiedBotHandle;
    public string VerifiedBotName => Auth.VerifiedBotName;
    public string SelectedOnboardingChatId => Auth.SelectedOnboardingChatId;
    public string SelectedOnboardingChatTitle => Auth.SelectedOnboardingChatTitle;
    public string QuickLoginUserName => Auth.QuickLoginUserName;
    public bool IsOtpChallengeActive => Auth.IsOtpChallengeActive;
    public bool IsOfflineKeyLoginMode => Auth.IsOfflineKeyLoginMode;
    public string OtpCodeInput { get => Auth.OtpCodeInput; set => Auth.OtpCodeInput = value; }
    public string OtpCountdownText => Auth.OtpCountdownText;
    public string OfflineRecoveryKeyInput { get => Auth.OfflineRecoveryKeyInput; set => Auth.OfflineRecoveryKeyInput = value; }
    public string RestoreRecoveryKeyInput { get => Auth.RestoreRecoveryKeyInput; set => Auth.RestoreRecoveryKeyInput = value; }
    public bool IsQuickLoginMode => Auth.IsQuickLoginMode;
    public bool IsNewSetupMode => Auth.IsNewSetupMode;
    public bool IsRestoreVaultMode => Auth.IsRestoreVaultMode;
    public bool IsStep1 => Auth.IsStep1;
    public bool IsStep2 => Auth.IsStep2;
    public bool IsStep3 => Auth.IsStep3;

    // Security forwarding properties
    public bool IsBotAnchorConvenienceEnabled { get => Security.IsBotAnchorConvenienceEnabled; set => Security.IsBotAnchorConvenienceEnabled = value; }
    public bool HasShamirShares => Security.HasShamirShares;
    public bool IsSyncBusy => Security.IsSyncBusy;
    public string GeneratedShamirShareC => Security.GeneratedShamirShareC;
    public string SyncStatusText => Security.SyncStatusText;
    public string CurrentDeviceTitle => Security.CurrentDeviceTitle;
    public string CurrentDeviceLocation => Security.CurrentDeviceLocation;
    public bool AppLockEnabled { get => Security.AppLockEnabled; set => Security.AppLockEnabled = value; }
    public string GeneratedRecoveryKey => Security.GeneratedRecoveryKey;

    // Storage forwarding properties
    public bool TelegramEnabled { get => Storage.TelegramEnabled; set => Storage.TelegramEnabled = value; }
    public bool TelegramEncryptUploads { get => Storage.TelegramEncryptUploads; set => Storage.TelegramEncryptUploads = value; }
    public bool TelegramCustomServerEnabled { get => Storage.TelegramCustomServerEnabled; set => Storage.TelegramCustomServerEnabled = value; }
    public string TelegramChatIdInput { get => Storage.TelegramChatIdInput; set => Storage.TelegramChatIdInput = value; }
    public string TelegramApiIdInput { get => Storage.TelegramApiIdInput; set => Storage.TelegramApiIdInput = value; }
    public string TelegramApiCredsStatusText => Storage.TelegramApiCredsStatusText;
    public string TelegramEffectiveLimitLabel => Storage.TelegramEffectiveLimitLabel;
    public string TelegramEndpointUrl { get => Storage.TelegramEndpointUrl; set => Storage.TelegramEndpointUrl = value; }
    public string TelegramStatusHint => Storage.TelegramStatusHint;
    public bool IsPairingBusy => Storage.IsPairingBusy;
    public bool HasDiscoveredChats => Storage.HasDiscoveredChats;
    public string PairingStatusText => Storage.PairingStatusText;
    public string LastRemoteBackupText => Storage.LastRemoteBackupText;
    public string MaintenanceStatusText => Storage.MaintenanceStatusText;
    public string ActiveProviderKey { get => Storage.ActiveProviderKey; set => Storage.ActiveProviderKey = value; }
    public string ActiveProviderBadgeLabel => Storage.ActiveProviderBadgeLabel;
    public string ActiveProviderSummaryText => Storage.ActiveProviderSummaryText;

    // Settings forwarding properties
    public AppThemeMode ThemeMode { get => Settings.ThemeMode; set => Settings.ThemeMode = value; }
    public string SettingsCategory { get => Settings.Category; set => Settings.Category = value; }
    public string ProfileNameDraft { get => Settings.ProfileNameDraft; set => Settings.ProfileNameDraft = value; }
    public bool IsSettingsGeneral => Settings.IsGeneral;
    public bool IsSettingsAccount => Settings.IsAccount;
    public bool IsSettingsSecurity => Settings.IsSecurity;
    public bool IsSettingsTelegram => Settings.IsTelegram;
    public bool IsSettingsTransfers => Settings.IsTransfers;
    public bool IsSettingsAbout => Settings.IsAbout;
    public bool IsNavGeneralSettingsActive => CurrentSection == NavigationSection.Settings && SettingsCategory == "General";
    public bool IsNavAccountSettingsActive => CurrentSection == NavigationSection.Settings && SettingsCategory == "Account";
    public bool IsNavSecuritySettingsActive => CurrentSection == NavigationSection.Settings && SettingsCategory == "Security";
    public bool IsNavTelegramStorageActive => CurrentSection == NavigationSection.Settings && SettingsCategory == "Telegram";
    public bool IsNavTransfersSettingsActive => CurrentSection == NavigationSection.Settings && SettingsCategory == "Transfers";
    public bool IsNavAboutSettingsActive => CurrentSection == NavigationSection.Settings && SettingsCategory == "About";

    // Preferences-backed properties
    public string DefaultDownloadFolder { get => _prefs.Current.DefaultDownloadFolder; set { _prefs.Current.DefaultDownloadFolder = value; _prefs.Save(); OnPropertyChanged(); } }
    public bool ConfirmBeforeDelete { get => _prefs.Current.ConfirmBeforeDelete; set { _prefs.Current.ConfirmBeforeDelete = value; _prefs.Save(); OnPropertyChanged(); } }
    public bool ReducedMotion { get => _prefs.Current.ReducedMotion; set { _prefs.Current.ReducedMotion = value; _prefs.Save(); OnPropertyChanged(); } }
    public bool NotificationsEnabled { get => _prefs.Current.NotificationsEnabled; set { _prefs.Current.NotificationsEnabled = value; _prefs.Save(); OnPropertyChanged(); } }
    public bool StartWithWindows
    {
        get => _prefs.Current.StartWithWindows;
        set
        {
            if (_prefs.Current.StartWithWindows == value) return;
            _prefs.Current.StartWithWindows = value;
            _prefs.Save();
            OnPropertyChanged();
            _ = _tray.SyncStartupRegistrationAsync().ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully && !t.Result)
                {
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                        ShowErrorDialog(_loc.Get("Str_TrayStartupErrorTitle"), _loc.Get("Str_TrayStartupErrorBody")));
                }
            });
        }
    }
    public bool StartMinimizedToTray
    {
        get => _prefs.Current.StartMinimizedToTray;
        set
        {
            if (_prefs.Current.StartMinimizedToTray == value) return;
            _prefs.Current.StartMinimizedToTray = value;
            _prefs.Save();
            OnPropertyChanged();
            if (_prefs.Current.StartWithWindows) _ = _tray.SyncStartupRegistrationAsync();
        }
    }
    public bool MinimizeToTrayOnClose { get => _prefs.Current.MinimizeToTrayOnClose; set { _prefs.Current.MinimizeToTrayOnClose = value; _prefs.Save(); OnPropertyChanged(); } }
    public bool ShowTrayIcon
    {
        get => _prefs.Current.ShowTrayIcon;
        set
        {
            if (_prefs.Current.ShowTrayIcon == value) return;
            _prefs.Current.ShowTrayIcon = value;
            _prefs.Save();
            OnPropertyChanged();
            _tray.ApplyShowTrayIcon(value);
        }
    }
    public bool KeepRunningInBackground { get => _prefs.Current.KeepRunningInBackground; set { _prefs.Current.KeepRunningInBackground = value; _prefs.Save(); OnPropertyChanged(); } }

    // Computed layout, user & storage display strings
    public FlowDirection CurrentFlowDirection => _flow.CurrentDirection;
    public bool IsArabic => _loc.CurrentLanguage.StartsWith("ar", StringComparison.OrdinalIgnoreCase);
    public bool IsEnglish => !IsArabic;
    public bool IsDarkTheme => _theme.IsDarkActive;
    public bool IsSidebarExpanded => _adaptive.SidebarMode != SidebarDisplayMode.Rail;
    public double SidebarWidth => _adaptive.SidebarWidth;
    public int DashboardStatColumns => _adaptive.DashboardStatColumns;
    public bool IsCompactToolbar => _adaptive.IsCompactToolbar;

    public bool IsOverviewVisible => CurrentSection == NavigationSection.Overview;
    public bool IsExplorerVisible => CurrentSection is NavigationSection.MyFiles or NavigationSection.Recent or NavigationSection.Favorites or NavigationSection.SharedWithMe;
    public bool IsSharedHubVisible => CurrentSection == NavigationSection.SharedWithMe;
    public bool IsExplorerFilesVisible => CurrentSection is NavigationSection.MyFiles or NavigationSection.Recent or NavigationSection.Favorites;
    public bool IsTransfersVisible => CurrentSection is NavigationSection.Uploads or NavigationSection.Downloads or NavigationSection.TransferHistory;
    public bool IsStorageVisible => CurrentSection == NavigationSection.Storage;
    public bool IsTrashVisible => CurrentSection == NavigationSection.Trash;
    public bool IsDevicesVisible => CurrentSection == NavigationSection.Devices;
    public bool IsActivityVisible => CurrentSection == NavigationSection.Activity;
    public bool IsSettingsVisible => CurrentSection == NavigationSection.Settings;
    public bool IsBreadcrumbVisible => CurrentSection == NavigationSection.MyFiles;

    public string CurrentUserName => _session.CurrentUser?.Name ?? "Local User";
    public string CurrentUserEmail => _session.CurrentUser?.Email ?? "";
    public string CurrentUserRole => _session.CurrentUser?.Role ?? "owner";
    public string CurrentUserInitials => string.Join("", CurrentUserName.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(p => char.ToUpperInvariant(p[0])));
    public string GreetingText => string.Format(_loc.Get("Str_WelcomeUser"), CurrentUserName.Split(' ')[0]);
    public string DeviceName => Environment.MachineName;
    public string OsVersionLabel => Environment.OSVersion.VersionString;
    public string RuntimeLabel => $".NET {Environment.Version} · Local SQLite";
    public string DatabasePathLabel => _dbMaintenance.DatabasePath;

    public bool IsUnlimitedQuota => (Usage?.QuotaBytes ?? 0) <= 0;
    public double UsagePercent => IsUnlimitedQuota ? 0 : (Usage?.UsagePercent ?? 0);
    public string UsagePercentLabel => IsUnlimitedQuota ? "∞" : $"{UsagePercent:0.#}%";
    public string UsedStorageLabel => ByteFormatter.Format(Usage?.LogicalUsedBytes ?? 0);
    public string AvailableStorageLabel => IsUnlimitedQuota ? "∞" : ByteFormatter.Format(Math.Max(0, (Usage?.QuotaBytes ?? 0) - (Usage?.LogicalUsedBytes ?? 0)));
    public string TotalStorageLabel => IsUnlimitedQuota ? _loc.Get("Str_Unlimited") : ByteFormatter.Format(Usage?.QuotaBytes ?? 0);
    public string UsedLowerText => IsUnlimitedQuota ? $"{UsedStorageLabel} · {_loc.Get("Str_Unlimited")}" : $"{UsedStorageLabel} / {TotalStorageLabel}";
    public string DeduplicationSavedLabel => ByteFormatter.Format(Usage?.DeduplicatedSavedBytes ?? 0);
    public int PhysicalObjectCount => Usage?.PhysicalObjectCount ?? 0;
    public int SharedFilesCount => 0;
    public string CurrentSpeedLabel => ActiveUploadsCount > 0 ? LiveUploadSpeedText : LiveDownloadSpeedText;
    public string ThroughputText => $"Up {LiveUploadSpeedText} · Down {LiveDownloadSpeedText}";

    public string PageTitle => CurrentSection switch
    {
        NavigationSection.Overview => _loc.Get("Str_NavOverview"),
        NavigationSection.MyFiles => _loc.Get("Str_NavMyFiles"),
        NavigationSection.Recent => _loc.Get("Str_NavRecent"),
        NavigationSection.Favorites => _loc.Get("Str_NavFavorites"),
        NavigationSection.SharedWithMe => _loc.Get("Str_NavShared"),
        NavigationSection.Trash => _loc.Get("Str_NavTrash"),
        NavigationSection.Uploads => _loc.Get("Str_NavUploads"),
        NavigationSection.Downloads => _loc.Get("Str_NavDownloads"),
        NavigationSection.TransferHistory => _loc.Get("Str_NavTransferHistory"),
        NavigationSection.Storage => _loc.Get("Str_NavStorage"),
        NavigationSection.Devices => _loc.Get("Str_NavDevices"),
        NavigationSection.Activity => _loc.Get("Str_NavActivity"),
        NavigationSection.Settings => SettingsCategory switch
        {
            "Telegram" => _loc.Get("Str_NavTelegramStorage"),
            "Transfers" => _loc.Get("Str_TransferBandwidth"),
            "Security" => _loc.Get("Str_SecurityTitle"),
            "Account" => _loc.Get("Str_AccountTitle"),
            "About" => _loc.Get("Str_AboutTitle"),
            _ => _loc.Get("Str_GeneralSettingsTitle")
        },
        _ => "CloudVault"
    };

    partial void OnCurrentSectionChanged(NavigationSection value)
    {
        OnPropertyChanged(nameof(IsOverviewVisible));
        OnPropertyChanged(nameof(IsExplorerVisible));
        OnPropertyChanged(nameof(IsSharedHubVisible));
        OnPropertyChanged(nameof(IsExplorerFilesVisible));
        OnPropertyChanged(nameof(IsTransfersVisible));
        OnPropertyChanged(nameof(IsStorageVisible));
        OnPropertyChanged(nameof(IsTrashVisible));
        OnPropertyChanged(nameof(IsDevicesVisible));
        OnPropertyChanged(nameof(IsActivityVisible));
        OnPropertyChanged(nameof(IsSettingsVisible));
        OnPropertyChanged(nameof(IsBreadcrumbVisible));
        OnPropertyChanged(nameof(PageTitle));
        NotifyNavSettingsActive();

        if (value == NavigationSection.Trash) _ = LoadTrashAsync();
        else if (value is NavigationSection.Uploads or NavigationSection.Downloads or NavigationSection.TransferHistory)
            _ = Transfers.LoadPageAsync(resetCursors: true);
        else if (value == NavigationSection.Activity)
        {
            _ = Activity.RefreshAuditEventsAsync();
            _ = SqlViewer.RefreshAsync();
        }
        else if (value == NavigationSection.SharedWithMe) Explorer.RefreshActiveSmartShares();
        else if (value == NavigationSection.Devices) _ = Security.RefreshStatusAsync();
        else Explorer.RebuildVisibleItems();
    }

    // ------------------------------------------------------------------
    // Delegated Commands
    // ------------------------------------------------------------------
    [RelayCommand] private void Navigate(NavigationSection section) { CurrentSection = section; IsProfileMenuOpen = false; }
    [RelayCommand] private void OpenSettingsCategory(string category) { SettingsCategory = category; CurrentSection = NavigationSection.Settings; IsProfileMenuOpen = false; NotifyNavSettingsActive(); }
    [RelayCommand] private void OpenFolder(string path) { if (string.IsNullOrWhiteSpace(path)) return; Explorer.PushFolderNavigation(path); CurrentSection = NavigationSection.MyFiles; Explorer.RebuildBreadcrumbs(); Explorer.RebuildVisibleItems(); }
    [RelayCommand] private void NavigateBack() { if (!Explorer.StepBack()) return; CurrentSection = NavigationSection.MyFiles; Explorer.RebuildBreadcrumbs(); Explorer.RebuildVisibleItems(); }
    [RelayCommand] private void NavigateForward() { if (!Explorer.StepForward()) return; CurrentSection = NavigationSection.MyFiles; Explorer.RebuildBreadcrumbs(); Explorer.RebuildVisibleItems(); }
    [RelayCommand] private void SetViewMode(ExplorerViewMode mode) => ViewMode = mode;
    [RelayCommand] private void ToggleSortDirection() => SortDescending = !SortDescending;
    [RelayCommand] private void ToggleInspector() => IsInspectorOpen = !IsInspectorOpen;
    [RelayCommand] private void ToggleProfileMenu() => IsProfileMenuOpen = !IsProfileMenuOpen;
    [RelayCommand] private void ToggleTransferPopup() => IsTransferPopupOpen = !IsTransferPopupOpen;
    [RelayCommand] private void CloseTransferPopup() => IsTransferPopupOpen = false;
    [RelayCommand] private void DismissErrorDialog() => IsErrorDialogOpen = false;
    [RelayCommand] private void SetTheme(AppThemeMode mode) => Settings.SetTheme(mode);
    [RelayCommand] private void ToggleThemeQuick() => Settings.SetTheme(_theme.IsDarkActive ? AppThemeMode.Light : AppThemeMode.Dark);
    [RelayCommand] private void SetLanguage(string cultureCode) => Settings.ApplyLanguage(cultureCode);
    [RelayCommand] private void ToggleLanguageQuick() => Settings.ToggleLanguage();

    // Transfer commands
    [RelayCommand] private void SetTransferTypeFilter(string typeKey) => Transfers.SetTypeFilter(typeKey);
    [RelayCommand] private void ClearTransferSearch() => Transfers.ClearSearch();
    [RelayCommand] private void SetExplorerTypeFilter(string typeKey) => ExplorerFileTypeFilter = string.IsNullOrWhiteSpace(typeKey) ? "all" : typeKey;
    [RelayCommand] private void SetTransferGridMode(bool asGrid) => Transfers.SetGridMode(asGrid);
    [RelayCommand] private Task TransferPrevPageAsync() => Transfers.PrevPageAsync();
    [RelayCommand] private Task TransferNextPageAsync() => Transfers.NextPageAsync();
    [RelayCommand] private Task TransferGoToPageAsync(int page) => Transfers.GoToPageAsync(page);
    [RelayCommand] private Task DeleteTransferHistoryEntryAsync(TransferEntry? entry) => Transfers.DeleteHistoryEntryAsync(entry);
    [RelayCommand] private Task ClearHistoryAsync() => Transfers.ClearHistoryAsync();

    // Auth commands
    [RelayCommand] private void SwitchLoginMode(LoginAuthMode mode) => Auth.SwitchLoginMode(mode);
    [RelayCommand] private void ToggleOfflineKeyLogin() => Auth.ToggleOfflineKeyLogin();
    [RelayCommand] private void OnboardingBack() => Auth.OnboardingBack();
    [RelayCommand] private Task VerifyBotTokenStepAsync(string? botToken) => Auth.VerifyBotTokenStepAsync(botToken);
    [RelayCommand] private Task DiscoverChatsForOnboardingAsync() => Auth.DiscoverChatsForOnboardingAsync();
    [RelayCommand] private void SelectOnboardingChat(DiscoveredChatTarget? target) => Auth.SelectOnboardingChat(target);
    [RelayCommand] private Task CompleteBotOnboardingAsync() => Auth.CompleteBotOnboardingAsync();
    [RelayCommand] private Task SendBotOtpAsync() => Auth.SendBotOtpAsync();
    [RelayCommand] private Task VerifyBotOtpAsync() => Auth.VerifyBotOtpAsync();
    [RelayCommand] private Task LoginWithOfflineKeyAsync(string? keyOverride = null) => Auth.LoginWithOfflineKeyAsync(keyOverride);
    [RelayCommand] private Task RestoreVaultFromLoginAsync(string? botToken) => Auth.RestoreVaultFromLoginAsync(botToken);
    [RelayCommand] private void LockApp() { if (IsAuthenticated) Auth.LockApp(); }
    [RelayCommand] private Task UnlockAppAsync(string password) => Auth.UnlockAppAsync(password);
    [RelayCommand] private Task SaveProfileAsync() => Settings.SaveProfileAsync(Security.AppLockEnabled, NotifyUser);
    [RelayCommand] private Task ChangePasswordAsync((string Current, string Next) input) => Security.ChangePasswordAsync(input);
    [RelayCommand] private Task RegenerateRecoveryKeyAsync(string currentPassword) => Security.RegenerateRecoveryKeyAsync(currentPassword);

    [RelayCommand]
    private async Task LogoutAsync()
    {
        Auth.ResetOnLogout();
        await _session.LogoutAsync();
        IsAuthenticated = false;
        IsAppLocked = false;
        Explorer.Clear();
        Transfers.Reset();
        Activity.Clear();
        Security.ClearTransientSecrets();
        var snap = await _storageSettings.GetSnapshotAsync();
        Auth.IsBotLinkedForLogin = snap.Remote.HasCredential;
        Auth.LoginMode = Auth.IsBotLinkedForLogin ? LoginAuthMode.QuickSignIn : LoginAuthMode.NewBotSetup;
        StatusMessage = "Signed out";
        NotifyUser();
    }

    // Security & sync commands
    [RelayCommand] private Task GenerateShamirSharesAsync() => Security.GenerateShamirSharesAsync();
    [RelayCommand] private Task ApplyBotAnchorModeAsync() => Security.ApplyBotAnchorModeAsync();
    [RelayCommand] private Task PushSyncManifestAsync() => Security.PushManifestAsync();
    [RelayCommand] private Task PullSyncManifestAsync() => Security.PullManifestAsync();
    [RelayCommand] private Task ApproveDeviceAsync(SyncedDeviceRecord? device) => Security.ApproveDeviceAsync(device);
    [RelayCommand] private Task DenyDeviceAsync(SyncedDeviceRecord? device) => Security.DenyDeviceAsync(device);
    [RelayCommand] private Task BlockDeviceAsync(SyncedDeviceRecord? device) => Security.BlockDeviceAsync(device);
    [RelayCommand] private Task RefreshAndSyncDevicesAsync() => Security.RefreshAndSyncDevicesAsync();
    [RelayCommand] private Task ProcessBotApprovalsAsync() => Security.ProcessBotApprovalsAsync();
    [RelayCommand] private Task RevokeSyncedDeviceAsync(SyncedDeviceRecord? device) => Security.RevokeDeviceAsync(device);

    // Storage & backup commands
    [RelayCommand] private void ChooseDownloadFolder() { var dlg = new OpenFolderDialog { Title = "Select default download folder" }; if (dlg.ShowDialog() == true) DefaultDownloadFolder = dlg.FolderName; }
    [RelayCommand] private Task SaveTelegramSettingsAsync((string NewToken, string NewApiHash) secrets) => Storage.SaveTelegramSettingsAsync(secrets);
    [RelayCommand] private Task ClearTelegramCredentialsAsync() => Storage.ClearTelegramCredentialsAsync();
    [RelayCommand] private Task DiscoverTelegramChatsAsync(string? tokenOverride) => Storage.DiscoverTelegramChatsAsync(tokenOverride);
    [RelayCommand] private void SelectDiscoveredChat(DiscoveredChatTarget? target) => Storage.SelectDiscoveredChat(target);
    [RelayCommand] private Task SendRecoveryKeyToBotAsync((string CurrentPassword, string TokenOverride) input) => Storage.SendRecoveryKeyToBotAsync(input);
    [RelayCommand] private Task UploadEncryptedBackupToTelegramAsync(string? passphraseOrKey) => Storage.UploadEncryptedBackupAsync(passphraseOrKey);
    [RelayCommand] private Task RestoreEncryptedBackupFromTelegramAsync((string TokenOverride, string PassphraseOrKey) input) => Storage.RestoreEncryptedBackupAsync(input);
    [RelayCommand] private Task TestProviderHealthAsync(string providerKey) => Storage.TestProviderHealthAsync(providerKey);
    [RelayCommand] private Task RunIntegrityCheckAsync() => Storage.RunIntegrityCheckAsync();
    [RelayCommand] private Task CreateDatabaseBackupAsync() => Storage.CreateDatabaseBackupAsync();
    [RelayCommand] private Task CleanupOrphansAsync() => Storage.CleanupOrphansAsync();

    // Smart share commands
    [RelayCommand] private Task TogglePublicTunnelAsync() => Explorer.TogglePublicTunnelAsync();
    [RelayCommand] private Task CreateSmartShareLinkAsync(ExplorerItem? item) => Explorer.CreateSmartShareLinkAsync(item);
    [RelayCommand] private Task StreamMediaNowAsync(ExplorerItem? item) => Explorer.StreamMediaNowAsync(item);
    [RelayCommand] private void CopySmartShareUrl(SmartShareLinkInfo? link) => Explorer.CopySmartShareUrl(link);
    [RelayCommand] private void OpenSmartShareInBrowser(SmartShareLinkInfo? link) => Explorer.OpenSmartShareInBrowser(link);
    [RelayCommand] private void RevokeSmartShare(SmartShareLinkInfo? link) => Explorer.RevokeSmartShare(link);
    [RelayCommand] private void RevokeAllSmartShares() => Explorer.RevokeAllSmartShares();
    [RelayCommand] private void ClearSharedSearch() => Explorer.ClearSharedSearch();
    [RelayCommand] private void SelectSharedItem(ExplorerItem? item) => Explorer.SelectSharedItem(item);
    [RelayCommand] private void SharedPrevPage() => Explorer.SharedPrevPage();
    [RelayCommand] private void SharedNextPage() => Explorer.SharedNextPage();
    [RelayCommand] private void SharedGoToPage(int page) => Explorer.SharedGoToPage(page);

    private ExplorerItem? ResolveExplorerItemForTransfer(TransferEntry? entry)
    {
        if (entry is null) return null;
        var match = Explorer.AllFiles.FirstOrDefault(f => f.Id.Value == entry.Id)
            ?? Explorer.AllFiles.FirstOrDefault(f =>
                string.Equals(f.Name, entry.FileName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(f.FolderPath, entry.TargetFolderPath, StringComparison.OrdinalIgnoreCase))
            ?? Explorer.AllFiles.FirstOrDefault(f => string.Equals(f.Name, entry.FileName, StringComparison.OrdinalIgnoreCase));
        return match is null ? null : ExplorerViewModel.MapFileItem(match);
    }

    [RelayCommand]
    private async Task ShareTransferEntryAsync(TransferEntry? entry)
    {
        var item = ResolveExplorerItemForTransfer(entry);
        if (item is null)
        {
            ShowErrorDialog(IsArabic ? "الملف غير متاح" : "File Not Found", IsArabic ? "هذا الملف لم يعد موجوداً في الخزنة." : "This file is no longer in your vault.");
            return;
        }
        await Explorer.CreateSmartShareLinkAsync(item);
    }

    [RelayCommand]
    private async Task StreamTransferEntryAsync(TransferEntry? entry)
    {
        var item = ResolveExplorerItemForTransfer(entry);
        if (item is null)
        {
            ShowErrorDialog(IsArabic ? "الملف غير متاح" : "File Not Found", IsArabic ? "هذا الملف لم يعد موجوداً في الخزنة." : "This file is no longer in your vault.");
            return;
        }
        await Explorer.StreamMediaNowAsync(item);
    }

    [RelayCommand]
    private async Task SendTransferViaBotAsync(TransferEntry? entry)
    {
        var item = ResolveExplorerItemForTransfer(entry);
        if (item is null)
        {
            ShowErrorDialog(IsArabic ? "الملف غير متاح" : "File Not Found", IsArabic ? "هذا الملف لم يعد موجوداً في الخزنة." : "This file is no longer in your vault.");
            return;
        }
        await ShareFileViaBotAsync(item);
    }

    // File & folder operations
    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (!IsAuthenticated) return;
        IsLoading = true;
        try
        {
            var filesRes = await _files.ListAsync();
            if (filesRes.IsSuccess && filesRes.Value is not null)
            {
                Explorer.AllFiles.Clear();
                Explorer.AllFiles.AddRange(filesRes.Value);
            }

            var foldersRes = await _files.ListFoldersAsync();
            AvailableFolders.Clear();
            AvailableFolders.Add("/");
            if (foldersRes.IsSuccess && foldersRes.Value is not null)
                foreach (var f in foldersRes.Value)
                    if (!AvailableFolders.Contains(f.Path)) AvailableFolders.Add(f.Path);

            var usageRes = await _files.GetUsageAsync();
            if (usageRes.IsSuccess && usageRes.Value is not null)
            {
                Usage = usageRes.Value;
                ActiveProviderKey = usageRes.Value.ActiveProviderKey;
            }

            Explorer.RebuildVisibleItems();
            Explorer.RebuildRecent();
            NotifyStorage();
            StatusMessage = $"Ready · {Explorer.AllFiles.Count} files";
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private void PickAndUploadFiles()
    {
        var dlg = new OpenFileDialog { Multiselect = true, Title = "Select files to store in CloudVault" };
        if (dlg.ShowDialog() == true)
            foreach (var path in dlg.FileNames) EnqueueUpload(path, CurrentFolderPath);
    }

    [RelayCommand]
    private void PickAndUploadFolder()
    {
        var dlg = new OpenFolderDialog { Title = "Select folder to upload" };
        if (dlg.ShowDialog() != true) return;
        var baseName = Path.GetFileName(dlg.FolderName.TrimEnd(Path.DirectorySeparatorChar));
        var targetRoot = CurrentFolderPath == "/" ? $"/{baseName}" : $"{CurrentFolderPath}/{baseName}";
        foreach (var file in Directory.EnumerateFiles(dlg.FolderName, "*", SearchOption.AllDirectories))
        {
            var relDir = Path.GetDirectoryName(Path.GetRelativePath(dlg.FolderName, file))?.Replace('\\', '/');
            var dest = string.IsNullOrWhiteSpace(relDir) || relDir == "." ? targetRoot : $"{targetRoot}/{relDir}";
            EnqueueUpload(file, dest);
        }
    }

    public void UploadDroppedFiles(string[] paths)
    {
        foreach (var p in paths) if (File.Exists(p)) EnqueueUpload(p, CurrentFolderPath);
    }

    private void EnqueueUpload(string localPath, string targetFolder)
    {
        var fi = new FileInfo(localPath);
        var entry = new TransferEntry { Direction = TransferDirection.Upload, FileName = fi.Name, LocalPath = localPath, TargetFolderPath = targetFolder, TotalBytes = fi.Length, Cts = new CancellationTokenSource() };
        ActiveUploads.Insert(0, entry);
        ActiveTransfersList.Insert(0, entry);
        NotifyTransferCounts();

        _ = Task.Run(async () =>
        {
            entry.Status = TransferStatus.Running;
            var res = await _transfers.UploadWithProgressAsync(entry, (bytes, bps, eta) =>
                System.Windows.Application.Current?.Dispatcher.Invoke(() => { entry.TransferredBytes = bytes; entry.BytesPerSecond = bps; entry.EtaLabel = eta; }), entry.Cts.Token);

            System.Windows.Application.Current?.Dispatcher.Invoke(async () =>
            {
                ActiveUploads.Remove(entry);
                ActiveTransfersList.Remove(entry);
                if (res.IsSuccess)
                {
                    entry.Status = TransferStatus.Completed;
                    entry.TransferredBytes = entry.TotalBytes;
                    Transfers.RecentUploadsCount++;
                    Transfers.InvalidateCache();
                    await Transfers.LoadPageAsync(resetCursors: true);
                    Toast("Upload Complete", $"{entry.FileName} stored securely.", "success");
                    _tray.NotifyTransferCompleted(isUpload: true, entry.FileName);
                    await RefreshAsync();
                    var syncRes = await _vaultSync.PushManifestAsync();
                    if (!syncRes.IsSuccess)
                    {
                        Toast(
                            IsArabic ? "تحذير مزامنة الفهرس" : "Manifest Sync Warning",
                            syncRes.Error?.Message ?? "Could not pin sync manifest in Telegram.",
                            "warning");
                    }
                }
                else
                {
                    entry.Status = res.Error?.Kind == ErrorKind.Cancelled ? TransferStatus.Canceled : TransferStatus.Failed;
                    entry.ErrorMessage = res.Error?.Message;
                    await Transfers.LoadPageAsync(resetCursors: true);
                    _tray.NotifyTransferFailed(entry.FileName);
                    ShowErrorDialog("Upload Failed", res.Error?.Message ?? "Failed to store file.");
                }
                NotifyTransferCounts();
            });
        });
    }

    [RelayCommand]
    private void DownloadItem(ExplorerItem? item)
    {
        if (item is null || item.IsFolder || item.FileId is null) return;
        var dlg = new SaveFileDialog { FileName = item.Name, InitialDirectory = DefaultDownloadFolder };
        if (dlg.ShowDialog() != true) return;

        var entry = new TransferEntry { Direction = TransferDirection.Download, FileName = item.Name, LocalPath = dlg.FileName, RemoteFileId = item.FileId, TotalBytes = item.SizeBytes, Cts = new CancellationTokenSource() };
        ActiveDownloads.Insert(0, entry);
        ActiveTransfersList.Insert(0, entry);
        NotifyTransferCounts();

        _ = Task.Run(async () =>
        {
            entry.Status = TransferStatus.Running;
            var res = await _transfers.DownloadWithProgressAsync(entry, (bytes, bps, eta) =>
                System.Windows.Application.Current?.Dispatcher.Invoke(() => { entry.TransferredBytes = bytes; entry.BytesPerSecond = bps; entry.EtaLabel = eta; }), entry.Cts.Token);

            System.Windows.Application.Current?.Dispatcher.Invoke(async () =>
            {
                ActiveDownloads.Remove(entry);
                ActiveTransfersList.Remove(entry);
                if (res.IsSuccess)
                {
                    entry.Status = TransferStatus.Completed;
                    entry.TransferredBytes = res.Value;
                    Transfers.TotalDownloadsCount++;
                    Transfers.InvalidateCache();
                    await Transfers.LoadPageAsync(resetCursors: true);
                    Toast("Download Verified", $"{entry.FileName} passed SHA-256 verification.", "success");
                    _tray.NotifyTransferCompleted(isUpload: false, entry.FileName);
                }
                else
                {
                    entry.Status = TransferStatus.Failed;
                    entry.ErrorMessage = res.Error?.Message;
                    await Transfers.LoadPageAsync(resetCursors: true);
                    _tray.NotifyTransferFailed(entry.FileName);
                    ShowErrorDialog("Download Failed", res.Error?.Message ?? "Failed to download file.");
                }
                NotifyTransferCounts();
            });
        });
    }

    [RelayCommand]
    private async Task ShareFileViaBotAsync(ExplorerItem? item)
    {
        var target = item ?? SelectedItem;
        if (target is null || target.IsFolder || target.FileId is null) return;

        var tempDir = Path.Combine(Path.GetTempPath(), "CloudVaultShare");
        Directory.CreateDirectory(tempDir);
        var tempFile = Path.Combine(tempDir, $"{Guid.NewGuid():N}_{target.Name}");
        StatusMessage = IsArabic ? $"جارٍ تجهيز {target.Name} للمشاركة عبر تيليجرام…" : $"Preparing {target.Name} to share via Telegram…";

        try
        {
            var dlRes = await _files.DownloadAsync(target.FileId.Value, tempFile);
            if (!dlRes.IsSuccess) { ShowErrorDialog("Share Failed", dlRes.Error?.Message ?? "Could not retrieve file for sharing."); return; }
            var sendRes = await _pairing.SendSharedDocumentAsync(tempFile, target.Name, null);
            if (!sendRes.IsSuccess) { ShowErrorDialog("Share Failed", sendRes.Error?.Message ?? "Could not send file via Telegram bot."); return; }
            Toast(IsArabic ? "تمت المشاركة عبر البوت" : "Shared via Telegram Bot", target.Name, "success");
            StatusMessage = IsArabic ? "تمت المشاركة بنجاح" : "Shared successfully";
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    [RelayCommand] private void PromptNewFolder() => OpenPrompt("New Folder", "Folder name", "New Folder", "Create", async name => { var clean = name.Trim().Trim('/'); if (string.IsNullOrWhiteSpace(clean)) return; var full = CurrentFolderPath == "/" ? $"/{clean}" : $"{CurrentFolderPath}/{clean}"; var res = await _files.CreateFolderAsync(full); if (!res.IsSuccess) { ShowErrorDialog("Folder Error", res.Error?.Message ?? "Could not create folder."); return; } await RefreshAsync(); });
    [RelayCommand] private void PromptRename(ExplorerItem? item) { if (item is null || item.IsFolder || item.FileId is null) return; OpenPrompt("Rename File", "New name", item.Name, "Rename", async newName => { var res = await _files.RenameAsync(item.FileId.Value, newName); if (!res.IsSuccess) { ShowErrorDialog("Rename Error", res.Error?.Message ?? "Rename failed."); return; } await RefreshAsync(); }); }

    [RelayCommand]
    private void PromptDelete(ExplorerItem? item)
    {
        if (item is null || item.IsFolder || item.FileId is null) return;
        async Task DoDelete()
        {
            var res = await _files.MoveToTrashAsync(item.FileId.Value);
            if (!res.IsSuccess) { ShowErrorDialog("Delete Error", res.Error?.Message ?? "Failed to delete file."); return; }
            SelectedItem = null;
            await RefreshAsync();
            await LoadTrashAsync();
            Toast("Moved to Trash", $"{item.Name} moved to Trash.", "info");
        }
        if (!ConfirmBeforeDelete) { _ = DoDelete(); return; }
        OpenConfirm("Move to Trash?", $"'{item.Name}' will be moved to Trash. Physical storage is kept until you permanently delete it.", "Move to Trash", true, DoDelete);
    }

    [RelayCommand] private async Task MoveSelectedAsync() { if (SelectedItem?.FileId is null) return; var res = await _files.MoveAsync(SelectedItem.FileId.Value, MoveTargetFolder); if (!res.IsSuccess) { ShowErrorDialog("Move Error", res.Error?.Message ?? "Move failed."); return; } await RefreshAsync(); Toast("File Moved", $"Moved to {MoveTargetFolder}.", "success"); }
    [RelayCommand] private async Task ToggleFavoriteAsync(ExplorerItem? item) { if (item?.FileId is null) return; var res = await _files.SetFavoriteAsync(item.FileId.Value, !item.IsFavorite); if (res.IsSuccess) { item.IsFavorite = !item.IsFavorite; await RefreshAsync(); } }
    [RelayCommand] private async Task ShareSelectedAsync() { if (SelectedItem?.FileId is null || string.IsNullOrWhiteSpace(ShareEmail)) return; var res = await _files.ShareAsync(SelectedItem.FileId.Value, ShareEmail, SharePermission); if (!res.IsSuccess) { ShowErrorDialog("Share Error", res.Error?.Message ?? "Failed to add share record."); return; } ShareEmail = ""; await LoadSharesAsync(SelectedItem.FileId.Value); }
    [RelayCommand] private async Task RevokeShareAsync(FileShareGrant grant) { var res = await _files.RevokeShareAsync(grant.FileId, grant.Id); if (res.IsSuccess) await LoadSharesAsync(grant.FileId); }
    [RelayCommand] private void CopyItemLink(ExplorerItem? item) { if (item is null || string.IsNullOrWhiteSpace(item.ContentHash)) return; Clipboard.SetText(item.ContentHash); Toast("Copied", $"SHA-256 copied for {item.Name}.", "info"); }

    [RelayCommand]
    private async Task LoadPreviewAsync(object? parameter = null)
    {
        PreviewText = "";
        PreviewImage = null;
        var target = parameter as CloudFileItem ?? SelectedItem?.File;
        if (target is null) return;
        IsInspectorOpen = true;
        await LoadSharesAsync(target.Id);

        var category = TransferEntry.ClassifyCategory(target.Name);
        if (category is not ("image" or "text" or "code")) return;

        var tempPath = Path.Combine(Path.GetTempPath(), $"cv_prev_{Guid.NewGuid():N}_{Path.GetFileName(target.Name)}");
        try
        {
            var dl = await _files.DownloadAsync(target.Id, tempPath);
            if (!dl.IsSuccess || !File.Exists(tempPath)) return;
            if (category == "image")
            {
                var bytes = await File.ReadAllBytesAsync(tempPath);
                using var ms = new MemoryStream(bytes);
                var bmp = new BitmapImage();
                bmp.BeginInit(); bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.DecodePixelWidth = 520; bmp.StreamSource = ms; bmp.EndInit(); bmp.Freeze();
                PreviewImage = bmp;
            }
            else
            {
                using var sr = new StreamReader(tempPath, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var buf = new char[16 * 1024];
                var read = await sr.ReadAsync(buf, 0, buf.Length);
                PreviewText = read > 0 ? new string(buf, 0, read) : "";
            }
        }
        catch { }
        finally { try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { } }
    }

    public void SelectItemWithMulti(ExplorerItem item, bool multi)
    {
        foreach (var v in VisibleItems) v.IsSelected = v == item;
        SelectedItem = item;
        IsInspectorOpen = true;
        if (item.FileId.HasValue) _ = LoadSharesAsync(item.FileId.Value);
    }

    // Modal commands
    [RelayCommand] private async Task ConfirmModalAcceptAsync() { IsConfirmOpen = false; var act = _confirmAction; _confirmAction = null; if (act is not null) await act(); }
    [RelayCommand] private void ConfirmModalCancel() { IsConfirmOpen = false; _confirmAction = null; }
    [RelayCommand] private async Task PromptModalAcceptAsync() { IsPromptOpen = false; var act = _promptAction; _promptAction = null; if (act is not null) await act(PromptValue); }
    [RelayCommand] private void PromptModalCancel() { IsPromptOpen = false; _promptAction = null; }

    private void OpenConfirm(string title, string message, string buttonText, bool danger, Func<Task> action)
    {
        ConfirmTitle = title; ConfirmMessage = message; ConfirmButtonText = buttonText; ConfirmIsDanger = danger; _confirmAction = action; IsConfirmOpen = true;
    }

    private void OpenPrompt(string title, string label, string value, string confirmText, Func<string, Task> action)
    {
        PromptTitle = title; PromptLabel = label; PromptValue = value; PromptConfirmText = confirmText; _promptAction = action; IsPromptOpen = true;
    }

    private void ShowErrorDialog(string title, string message) { ErrorDialogTitle = title; ErrorDialogMessage = message; IsErrorDialogOpen = true; }
    private void Toast(string title, string message, string kind) => Activity.PushToast(title, message, kind);

    private async Task LoadTrashAsync()
    {
        var res = await _files.ListAsync(includeTrashed: true);
        TrashItems.Clear();
        if (res.IsSuccess && res.Value is not null)
            foreach (var f in res.Value) TrashItems.Add(new DeletedSessionItem(f.Name, f.FolderPath, f.SizeBytes, f.DeletedAt ?? f.UpdatedAt));
    }

    private async Task LoadHistoryAndAuditAsync()
    {
        await Transfers.RefreshCountsAndCurrentPageAsync();
        await Activity.RefreshAuditEventsAsync();
    }

    private async Task LoadSharesAsync(InternalFileId fileId)
    {
        var res = await _files.ListSharesAsync(fileId);
        SelectedFileShares.Clear();
        if (res.IsSuccess && res.Value is not null)
            foreach (var s in res.Value) SelectedFileShares.Add(s);
    }

    public void UpdateViewportWidth(double width) => _adaptive.UpdateForWidth(width);

    // ------------------------------------------------------------------
    // PropertyChanged relays (zero overhead, full WPF binding support)
    // ------------------------------------------------------------------
    private void RelayTransferPropertyChanged(string? name)
    {
        var mapped = name switch
        {
            nameof(TransfersViewModel.PageSize) => nameof(TransferPageSize),
            nameof(TransfersViewModel.SearchQuery) => nameof(TransferSearchQuery),
            nameof(TransfersViewModel.FileTypeFilter) => nameof(TransferFileTypeFilter),
            nameof(TransfersViewModel.ViewAsGrid) => nameof(TransferViewAsGrid),
            nameof(TransfersViewModel.ViewAsList) => nameof(TransferViewAsList),
            nameof(TransfersViewModel.CurrentPage) => nameof(TransferCurrentPage),
            nameof(TransfersViewModel.TotalPages) => nameof(TransferTotalPages),
            nameof(TransfersViewModel.TotalFilteredCount) => nameof(TransferTotalFilteredCount),
            nameof(TransfersViewModel.PageRangeLabel) => nameof(TransferPageRangeLabel),
            nameof(TransfersViewModel.CanPrevPage) => nameof(TransferCanPrevPage),
            nameof(TransfersViewModel.CanNextPage) => nameof(TransferCanNextPage),
            nameof(TransfersViewModel.ShowPagination) => nameof(ShowTransferPagination),
            nameof(TransfersViewModel.IsTypeAll) => nameof(IsTransferTypeAll),
            nameof(TransfersViewModel.IsTypeText) => nameof(IsTransferTypeText),
            nameof(TransfersViewModel.IsTypeImage) => nameof(IsTransferTypeImage),
            nameof(TransfersViewModel.IsTypeVideo) => nameof(IsTransferTypeVideo),
            nameof(TransfersViewModel.IsTypeAudio) => nameof(IsTransferTypeAudio),
            nameof(TransfersViewModel.IsTypeArchive) => nameof(IsTransferTypeArchive),
            nameof(TransfersViewModel.IsTypeCode) => nameof(IsTransferTypeCode),
            nameof(TransfersViewModel.RecentUploadsCount) => nameof(RecentUploadsCount),
            nameof(TransfersViewModel.TotalDownloadsCount) => nameof(TotalDownloadsCount),
            nameof(TransfersViewModel.ActiveUploadsCount) => nameof(ActiveUploadsCount),
            nameof(TransfersViewModel.ActiveDownloadsCount) => nameof(ActiveDownloadsCount),
            nameof(TransfersViewModel.TotalActiveTransfers) => nameof(TotalActiveTransfers),
            nameof(TransfersViewModel.HasActiveTransfers) => nameof(HasActiveTransfers),
            nameof(TransfersViewModel.ActiveBadgeText) => nameof(ActiveTransferBadgeText),
            _ => name
        };
        if (mapped is not null) OnPropertyChanged(mapped);
    }

    private void RelayExplorerPropertyChanged(string? name)
    {
        var mapped = name switch
        {
            nameof(ExplorerViewModel.FileTypeFilter) => nameof(ExplorerFileTypeFilter),
            nameof(ExplorerViewModel.IsTypeAll) => nameof(IsExplorerTypeAll),
            nameof(ExplorerViewModel.IsTypeText) => nameof(IsExplorerTypeText),
            nameof(ExplorerViewModel.IsTypeImage) => nameof(IsExplorerTypeImage),
            nameof(ExplorerViewModel.IsTypeVideo) => nameof(IsExplorerTypeVideo),
            nameof(ExplorerViewModel.IsTypeAudio) => nameof(IsExplorerTypeAudio),
            nameof(ExplorerViewModel.IsTypeArchive) => nameof(IsExplorerTypeArchive),
            nameof(ExplorerViewModel.IsTypeCode) => nameof(IsExplorerTypeCode),
            nameof(ExplorerViewModel.IsGridView) => nameof(IsGridMode),
            nameof(ExplorerViewModel.IsListView) => nameof(IsListMode),
            _ => name
        };
        if (mapped is not null) OnPropertyChanged(mapped);
        if (name == nameof(ExplorerViewModel.ViewMode))
        {
            OnPropertyChanged(nameof(IsGridMode));
            OnPropertyChanged(nameof(IsListMode));
            OnPropertyChanged(nameof(IsColumnsMode));
        }
    }

    private void RelaySecurityPropertyChanged(string? name) { if (name is not null) OnPropertyChanged(name); }
    private void RelayStoragePropertyChanged(string? name) { if (name is not null) OnPropertyChanged(name); }
    private void RelayAuthPropertyChanged(string? name) { if (name is not null) OnPropertyChanged(name); }

    private void RelaySettingsPropertyChanged(string? name)
    {
        var mapped = name switch
        {
            nameof(SettingsViewModel.Category) => nameof(SettingsCategory),
            nameof(SettingsViewModel.IsGeneral) => nameof(IsSettingsGeneral),
            nameof(SettingsViewModel.IsAccount) => nameof(IsSettingsAccount),
            nameof(SettingsViewModel.IsSecurity) => nameof(IsSettingsSecurity),
            nameof(SettingsViewModel.IsTelegram) => nameof(IsSettingsTelegram),
            nameof(SettingsViewModel.IsTransfers) => nameof(IsSettingsTransfers),
            nameof(SettingsViewModel.IsAbout) => nameof(IsSettingsAbout),
            _ => name
        };
        if (mapped is not null) OnPropertyChanged(mapped);
        if (name == nameof(SettingsViewModel.Category)) { NotifyNavSettingsActive(); OnPropertyChanged(nameof(PageTitle)); }
    }

    private void NotifyNavSettingsActive()
    {
        OnPropertyChanged(nameof(IsNavGeneralSettingsActive));
        OnPropertyChanged(nameof(IsNavAccountSettingsActive));
        OnPropertyChanged(nameof(IsNavSecuritySettingsActive));
        OnPropertyChanged(nameof(IsNavTelegramStorageActive));
        OnPropertyChanged(nameof(IsNavTransfersSettingsActive));
        OnPropertyChanged(nameof(IsNavAboutSettingsActive));
    }

    private void NotifyLayout()
    {
        OnPropertyChanged(nameof(IsSidebarExpanded));
        OnPropertyChanged(nameof(SidebarWidth));
        OnPropertyChanged(nameof(DashboardStatColumns));
        OnPropertyChanged(nameof(IsCompactToolbar));
    }

    private void NotifyUser()
    {
        OnPropertyChanged(nameof(CurrentUserName));
        OnPropertyChanged(nameof(CurrentUserEmail));
        OnPropertyChanged(nameof(CurrentUserRole));
        OnPropertyChanged(nameof(CurrentUserInitials));
        OnPropertyChanged(nameof(GreetingText));
    }

    private void NotifyStorage()
    {
        OnPropertyChanged(nameof(Usage));
        OnPropertyChanged(nameof(UsagePercent));
        OnPropertyChanged(nameof(UsagePercentLabel));
        OnPropertyChanged(nameof(UsedStorageLabel));
        OnPropertyChanged(nameof(AvailableStorageLabel));
        OnPropertyChanged(nameof(TotalStorageLabel));
        OnPropertyChanged(nameof(UsedLowerText));
        OnPropertyChanged(nameof(DeduplicationSavedLabel));
        OnPropertyChanged(nameof(PhysicalObjectCount));
        OnPropertyChanged(nameof(TotalFilesCount));
        OnPropertyChanged(nameof(FavoritesCount));
        OnPropertyChanged(nameof(ActiveProviderKey));
        OnPropertyChanged(nameof(ActiveProviderBadgeLabel));
        OnPropertyChanged(nameof(ActiveProviderSummaryText));
    }

    private void NotifyTransferCounts()
    {
        OnPropertyChanged(nameof(ActiveUploadsCount));
        OnPropertyChanged(nameof(ActiveDownloadsCount));
        OnPropertyChanged(nameof(TotalActiveTransfers));
        OnPropertyChanged(nameof(HasActiveTransfers));
        OnPropertyChanged(nameof(ActiveTransferBadgeText));
        OnPropertyChanged(nameof(RecentUploadsCount));
        OnPropertyChanged(nameof(TotalDownloadsCount));
        OnPropertyChanged(nameof(CurrentSpeedLabel));
        OnPropertyChanged(nameof(ThroughputText));
    }

    private void NotifyComputed()
    {
        OnPropertyChanged(nameof(IsArabic));
        OnPropertyChanged(nameof(IsEnglish));
        OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(GreetingText));
        NotifyStorage();
    }
}
