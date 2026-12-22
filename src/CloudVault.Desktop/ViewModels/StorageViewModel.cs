namespace CloudVault.Desktop.ViewModels;

using System.Collections.ObjectModel;
using CloudVault.Application.Services;
using CloudVault.Desktop.Services;
using CloudVault.Domain.Common;
using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;
using CloudVault.Domain.ValueObjects;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

/// <summary>
/// Manages Telegram storage provider settings, API ID/Hash progressive disclosure,
/// bot chat discovery, CVBK01 encrypted backups, SQLite maintenance, and integrity checks.
/// </summary>
public sealed partial class StorageViewModel : ObservableObject
{
    private readonly IStorageSettingsService _storageSettings;
    private readonly IRemotePairingService _pairing;
    private readonly IDeduplicationIntegrityService _integrity;
    private readonly ILocalDatabaseMaintenance _dbMaintenance;
    private readonly SessionService _session;
    private readonly ILocalizationService _loc;
    private readonly Func<bool> _isArabic;
    private readonly Func<string> _getUserName;
    private readonly Action<string> _setStatus;
    private readonly Action<string, string, string> _toast;
    private readonly Action<string, string> _showError;
    private readonly Action<string> _onRecoveryKeyGenerated;
    private readonly Func<Task> _onVaultRestoredAsync;
    private readonly Func<Task> _onOrphansCleanedAsync;
    private readonly Func<Task>? _onKeyRotatedSyncAsync;

    public StorageViewModel(
        IStorageSettingsService storageSettings,
        IRemotePairingService pairing,
        IDeduplicationIntegrityService integrity,
        ILocalDatabaseMaintenance dbMaintenance,
        SessionService session,
        ILocalizationService loc,
        Func<bool> isArabic,
        Func<string> getUserName,
        Action<string> setStatus,
        Action<string, string, string> toast,
        Action<string, string> showError,
        Action<string> onRecoveryKeyGenerated,
        Func<Task> onVaultRestoredAsync,
        Func<Task> onOrphansCleanedAsync,
        Func<Task>? onKeyRotatedSyncAsync = null)
    {
        _storageSettings = storageSettings;
        _pairing = pairing;
        _integrity = integrity;
        _dbMaintenance = dbMaintenance;
        _session = session;
        _loc = loc;
        _isArabic = isArabic;
        _getUserName = getUserName;
        _setStatus = setStatus;
        _toast = toast;
        _showError = showError;
        _onRecoveryKeyGenerated = onRecoveryKeyGenerated;
        _onVaultRestoredAsync = onVaultRestoredAsync;
        _onOrphansCleanedAsync = onOrphansCleanedAsync;
        _onKeyRotatedSyncAsync = onKeyRotatedSyncAsync;
    }

    public ObservableCollection<DiscoveredChatTarget> DiscoveredChats { get; } = [];

    [ObservableProperty] private bool _telegramEnabled;
    [ObservableProperty] private bool _telegramEncryptUploads = true;
    [ObservableProperty] private bool _telegramCustomServerEnabled;
    [ObservableProperty] private string _telegramChatIdInput = "";
    [ObservableProperty] private string _telegramApiIdInput = "";
    [ObservableProperty] private string _telegramApiCredsStatusText = "";
    [ObservableProperty] private string _telegramEffectiveLimitLabel = "50 MB ↑ / 20 MB ↓";
    [ObservableProperty] private string _telegramEndpointUrl = "https://api.telegram.org";
    [ObservableProperty] private string _telegramStatusHint = "Not configured";
    [ObservableProperty] private bool _isPairingBusy;
    [ObservableProperty] private bool _hasDiscoveredChats;
    [ObservableProperty] private string _pairingStatusText = "";
    [ObservableProperty] private string _lastRemoteBackupText = "";
    [ObservableProperty] private string _maintenanceStatusText = "";
    [ObservableProperty] private string _activeProviderKey = StorageProviderKeys.RemoteRelay;

    public string ActiveProviderBadgeLabel => _loc.Get("Str_NavTelegramStorage");
    public string ActiveProviderSummaryText => TelegramEnabled
        ? "Telegram Bot Storage (AES-256-GCM encrypted)."
        : "Telegram Bot Storage (not configured yet).";

    partial void OnTelegramCustomServerEnabledChanged(bool value)
    {
        if (value)
        {
            if (string.IsNullOrWhiteSpace(TelegramEndpointUrl) ||
                TelegramEndpointUrl.Contains("api.telegram.org", StringComparison.OrdinalIgnoreCase))
            {
                TelegramEndpointUrl = "http://127.0.0.1:8081";
            }
            TelegramEffectiveLimitLabel = "2 GB ↑ / 2 GB ↓";
        }
        else
        {
            TelegramEndpointUrl = "https://api.telegram.org";
            TelegramEffectiveLimitLabel = "50 MB ↑ / 20 MB ↓";
        }
    }

    public async Task LoadSettingsAsync()
    {
        var snap = await _storageSettings.GetSnapshotAsync();
        ActiveProviderKey = StorageProviderKeys.RemoteRelay;
        TelegramEnabled = snap.Remote.IsEnabled;
        TelegramEncryptUploads = snap.Remote.EncryptUploads;
        TelegramEndpointUrl = snap.Remote.EndpointUrl;
        TelegramCustomServerEnabled = !snap.Remote.EndpointUrl.Contains("api.telegram.org", StringComparison.OrdinalIgnoreCase);
        TelegramEffectiveLimitLabel = $"{ByteFormatter.Format(snap.Remote.MaxUploadBytes)} ↑ / {ByteFormatter.Format(snap.Remote.MaxDownloadBytes)} ↓";
        TelegramApiCredsStatusText = snap.Remote.HasApiCredentials
            ? (_isArabic()
                ? $"تم حفظ API ID ({snap.Remote.MaskedApiIdHint}) و API Hash ({snap.Remote.MaskedApiHashHint}) مشفّرَين بـ DPAPI. {_loc.Get("Str_ApiCredsHint")}"
                : $"Saved DPAPI-encrypted API ID ({snap.Remote.MaskedApiIdHint}) & API Hash ({snap.Remote.MaskedApiHashHint}). {_loc.Get("Str_ApiCredsHint")}")
            : _loc.Get("Str_ApiCredsHint");
        TelegramStatusHint = snap.Remote.HasCredential
            ? $"Configured ({snap.Remote.MaskedCredentialHint})"
            : (_isArabic() ? "غير مُعدّ — أدخل توكن البوت ومعرّف القناة للتفعيل" : "Not configured — enter Bot Token & Chat ID to opt in.");
        await RefreshRemoteBackupSummaryAsync();
        OnPropertyChanged(nameof(ActiveProviderBadgeLabel));
        OnPropertyChanged(nameof(ActiveProviderSummaryText));
    }

    public async Task RefreshRemoteBackupSummaryAsync()
    {
        var summary = await _pairing.GetLatestBackupSummaryAsync();
        if (!summary.HasLatestBackup)
        {
            LastRemoteBackupText = _loc.Get("Str_NoRemoteBackupYet");
            return;
        }

        var localTime = summary.LastBackupAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "—";
        LastRemoteBackupText = _isArabic()
            ? $"آخر نسخة: {summary.LastBackupFileName} ({ByteFormatter.Format(summary.LastBackupSizeBytes)}) · {localTime}"
            : $"Last backup: {summary.LastBackupFileName} ({ByteFormatter.Format(summary.LastBackupSizeBytes)}) · {localTime}";
    }

    [RelayCommand]
    public async Task SaveTelegramSettingsAsync((string NewToken, string NewApiHash) secrets)
    {
        var effectiveEndpoint = TelegramCustomServerEnabled
            ? TelegramEndpointUrl
            : "https://api.telegram.org";

        var res = await _storageSettings.SaveRemoteProviderSettingsAsync(
            string.IsNullOrWhiteSpace(secrets.NewToken) ? null : secrets.NewToken,
            string.IsNullOrWhiteSpace(TelegramChatIdInput) ? null : TelegramChatIdInput,
            TelegramCustomServerEnabled && !string.IsNullOrWhiteSpace(TelegramApiIdInput) ? TelegramApiIdInput : null,
            TelegramCustomServerEnabled && !string.IsNullOrWhiteSpace(secrets.NewApiHash) ? secrets.NewApiHash : null,
            effectiveEndpoint,
            TelegramEnabled,
            TelegramEncryptUploads);

        if (!res.IsSuccess)
        {
            _showError("Telegram Settings", res.Error?.Message ?? "Could not save Telegram settings.");
            return;
        }

        TelegramChatIdInput = "";
        TelegramApiIdInput = "";
        await LoadSettingsAsync();
        _toast("Telegram Updated", "Settings encrypted with Windows DPAPI and saved locally.", "success");
    }

    [RelayCommand]
    public async Task ClearTelegramCredentialsAsync()
    {
        await _storageSettings.ClearRemoteCredentialsAsync();
        await LoadSettingsAsync();
        _toast("Cleared", "Telegram bot credentials removed.", "info");
    }

    [RelayCommand]
    public async Task DiscoverTelegramChatsAsync(string? tokenOverride)
    {
        if (IsPairingBusy) return;
        IsPairingBusy = true;
        PairingStatusText = _isArabic() ? "جارٍ فحص البوت وجلب المحادثات…" : "Checking bot identity and discovering chats…";
        try
        {
            var endpoint = TelegramCustomServerEnabled ? TelegramEndpointUrl : "https://api.telegram.org";
            var tok = string.IsNullOrWhiteSpace(tokenOverride) ? null : tokenOverride;

            var me = await _pairing.GetBotIdentityAsync(tok, endpoint);
            if (!me.IsSuccess)
            {
                PairingStatusText = me.Error?.Message ?? "Could not reach bot.";
                _showError("Bot Connection Error", PairingStatusText);
                return;
            }

            var discovered = await _pairing.DiscoverChatsAfterStartAsync(tok, endpoint);
            if (!discovered.IsSuccess)
            {
                PairingStatusText = discovered.Error?.Message ?? "Could not discover chats.";
                _showError("Chat Discovery Error", PairingStatusText);
                return;
            }

            DiscoveredChats.Clear();
            foreach (var c in discovered.Value!) DiscoveredChats.Add(c);
            HasDiscoveredChats = DiscoveredChats.Count > 0;

            if (DiscoveredChats.Count == 0)
            {
                PairingStatusText = _isArabic()
                    ? $"تم الاتصال بالبوت {me.Value!.Handle}، لكن لا توجد رسائل جديدة. افتح البوت وأرسل /start ثم اضغط مجددًا."
                    : $"Connected to {me.Value!.Handle}, but no recent chats found. Send /start to your bot and try again.";
                _toast("No Chats Found", PairingStatusText, "info");
            }
            else if (DiscoveredChats.Count == 1)
            {
                TelegramChatIdInput = DiscoveredChats[0].ChatId;
                PairingStatusText = _isArabic()
                    ? $"تم الاتصال بـ {me.Value!.Handle} وتعبئة Chat ID تلقائيًا: {DiscoveredChats[0].SummaryLabel}"
                    : $"Connected to {me.Value!.Handle} and auto-filled Chat ID: {DiscoveredChats[0].SummaryLabel}";
                _toast("Chat Discovered", PairingStatusText, "success");
            }
            else
            {
                PairingStatusText = _isArabic()
                    ? $"تم الاتصال بـ {me.Value!.Handle} — اختر إحدى المحادثات ({DiscoveredChats.Count}) بالأسفل."
                    : $"Connected to {me.Value!.Handle} — select one of {DiscoveredChats.Count} discovered chats below.";
                _toast("Chats Discovered", $"{DiscoveredChats.Count} chats ready to link.", "success");
            }
        }
        finally
        {
            IsPairingBusy = false;
        }
    }

    [RelayCommand]
    public void SelectDiscoveredChat(DiscoveredChatTarget? target)
    {
        if (target is null) return;
        TelegramChatIdInput = target.ChatId;
        PairingStatusText = _isArabic()
            ? $"تم اختيار: {target.SummaryLabel} — اضغط «حفظ الإعدادات» لتأكيد الربط."
            : $"Selected: {target.SummaryLabel} — click Save Settings to finalize pairing.";
    }

    [RelayCommand]
    public async Task SendRecoveryKeyToBotAsync((string CurrentPassword, string TokenOverride) input)
    {
        if (IsPairingBusy) return;

        IsPairingBusy = true;
        try
        {
            var keyRes = await _session.RegenerateRecoveryKeyAsync(input.CurrentPassword ?? "");
            if (!keyRes.IsSuccess || string.IsNullOrWhiteSpace(keyRes.Value))
            {
                _showError("Recovery Key Error", keyRes.Error?.Message ?? "Could not generate recovery key.");
                return;
            }

            _onRecoveryKeyGenerated(keyRes.Value);

            var endpoint = TelegramCustomServerEnabled ? TelegramEndpointUrl : "https://api.telegram.org";
            var sendRes = await _pairing.SendRecoveryKeyMessageAsync(
                string.IsNullOrWhiteSpace(input.TokenOverride) ? null : input.TokenOverride,
                string.IsNullOrWhiteSpace(TelegramChatIdInput) ? null : TelegramChatIdInput,
                endpoint,
                _getUserName(),
                keyRes.Value,
                _isArabic());

            if (!sendRes.IsSuccess)
            {
                PairingStatusText = _isArabic()
                    ? $"تم توليد المفتاح محليًا ولكن فشل الإرسال: {sendRes.Error?.Message}"
                    : $"Key generated locally, but Telegram delivery failed: {sendRes.Error?.Message}";
                _showError("Telegram Delivery Failed", PairingStatusText);
                return;
            }

            // Immediately re-wrap & upload a fresh CVBK01 backup with this NEW key
            // (preserving the exact same master.key inside so ALL old files remain decryptable!).
            var bkRes = await _pairing.UploadEncryptedDatabaseBackupAsync(keyRes.Value);
            await RefreshRemoteBackupSummaryAsync();
            if (_onKeyRotatedSyncAsync is not null)
            {
                try { await _onKeyRotatedSyncAsync(); } catch { }
            }

            if (bkRes.IsSuccess && bkRes.Value is not null)
            {
                PairingStatusText = _isArabic()
                    ? $"تم إرسال المفتاح الجديد وتحديث النسخة المشفّرة ({bkRes.Value.FileName}) تلقائيًا لتستعيد كل ملفاتك القديمة به فورًا."
                    : $"New recovery key sent and latest CVBK01 backup ({bkRes.Value.FileName}) re-encrypted automatically with it.";
                _toast(_isArabic() ? "تم إرسال المفتاح وتحديث النسخة" : "Key Sent & Backup Updated", PairingStatusText, "success");
            }
            else
            {
                PairingStatusText = _isArabic()
                    ? "تم إرسال مفتاح الحفظ والاسترداد بنجاح، لكن تعذّر تحديث النسخة الاحتياطية تلقائيًا."
                    : "Recovery key delivered, but automatic CVBK01 backup update failed.";
                _toast("Key Sent to Telegram", PairingStatusText, "warning");
            }
        }
        finally
        {
            IsPairingBusy = false;
        }
    }

    [RelayCommand]
    public async Task UploadEncryptedBackupAsync(string? passphraseOrKey)
    {
        if (IsPairingBusy) return;
        IsPairingBusy = true;
        PairingStatusText = _isArabic() ? "جارٍ تشفير ورفع نسخة قاعدة البيانات إلى تيليجرام…" : "Encrypting and uploading database backup to Telegram…";
        try
        {
            var res = await _pairing.UploadEncryptedDatabaseBackupAsync(passphraseOrKey ?? "");
            if (!res.IsSuccess || res.Value is null)
            {
                PairingStatusText = res.Error?.Message ?? "Backup upload failed.";
                _showError("Cloud Backup Failed", PairingStatusText);
                return;
            }

            await RefreshRemoteBackupSummaryAsync();
            PairingStatusText = _isArabic()
                ? $"تم رفع النسخة المشفّرة بنجاح: {res.Value.FileName} ({res.Value.FormattedSize})"
                : $"Encrypted backup uploaded: {res.Value.FileName} ({res.Value.FormattedSize})";
            _toast("Encrypted Backup Uploaded", res.Value.FileName, "success");
        }
        finally
        {
            IsPairingBusy = false;
        }
    }

    [RelayCommand]
    public async Task RestoreEncryptedBackupAsync((string TokenOverride, string PassphraseOrKey) input)
    {
        if (IsPairingBusy) return;
        IsPairingBusy = true;
        PairingStatusText = _isArabic() ? "جارٍ تحميل النسخة المشفّرة وفك تشفيرها والتحقق منها…" : "Downloading, decrypting, and verifying remote backup…";
        try
        {
            var endpoint = TelegramCustomServerEnabled ? TelegramEndpointUrl : "https://api.telegram.org";
            var res = await _pairing.RestoreEncryptedDatabaseBackupAsync(
                string.IsNullOrWhiteSpace(input.TokenOverride) ? null : input.TokenOverride,
                string.IsNullOrWhiteSpace(TelegramChatIdInput) ? null : TelegramChatIdInput,
                endpoint,
                input.PassphraseOrKey ?? "");

            if (!res.IsSuccess || res.Value is null)
            {
                PairingStatusText = res.Error?.Message ?? "Backup restore failed.";
                _showError("Restore Failed", PairingStatusText);
                return;
            }

            await _session.RefreshCurrentUserAsync();
            await LoadSettingsAsync();
            await _onVaultRestoredAsync();

            PairingStatusText = _isArabic()
                ? $"تمت الاستعادة بنجاح من {res.Value.FileName} ({res.Value.FormattedSize})."
                : $"Restored vault successfully from {res.Value.FileName} ({res.Value.FormattedSize}).";
            _toast("Vault Restored", res.Value.FileName, "success");
        }
        finally
        {
            IsPairingBusy = false;
        }
    }

    [RelayCommand]
    public async Task TestProviderHealthAsync(string providerKey)
    {
        var res = await _storageSettings.TestProviderConnectionAsync(providerKey);
        if (res.IsSuccess && res.Value is not null)
        {
            MaintenanceStatusText = res.Value.Message;
            _toast(res.Value.IsHealthy ? "Provider Healthy" : "Provider Check Failed", res.Value.Message, res.Value.IsHealthy ? "success" : "warning");
        }
    }

    [RelayCommand]
    public async Task RunIntegrityCheckAsync()
    {
        _setStatus("Running integrity check…");
        var dbRes = await _dbMaintenance.CheckDatabaseIntegrityAsync();
        var catRes = await _integrity.RunIntegrityCheckAsync(repairReferenceCounts: true);
        if (catRes.IsSuccess && catRes.Value is { } r)
        {
            MaintenanceStatusText = $"SQLite: {(dbRes.IsSuccess ? "OK" : dbRes.Error?.Message)} · Objects checked: {r.ObjectsChecked}, Verified: {r.VerifiedOk}, Missing: {r.MissingObjects}, Corrupted: {r.CorruptedObjects}, Orphans: {r.OrphanedObjects}, RefCount repaired: {r.ReferenceCountMismatches}, Interrupted cleaned: {r.InterruptedCleaned}.";
            _toast("Integrity Check Complete", $"{r.VerifiedOk}/{r.ObjectsChecked} objects verified OK.", r.CorruptedObjects + r.MissingObjects > 0 ? "warning" : "success");
        }
        _setStatus("Local vault ready");
    }

    [RelayCommand]
    public async Task CreateDatabaseBackupAsync()
    {
        var res = await _dbMaintenance.CreateBackupAsync("manual");
        if (!res.IsSuccess || res.Value is null)
        {
            _showError("Backup Failed", res.Error?.Message ?? "Backup failed.");
            return;
        }
        MaintenanceStatusText = $"Backup created: {res.Value.FileName} ({res.Value.FormattedSize})";
        _toast("Backup Created", res.Value.FileName, "success");
    }

    [RelayCommand]
    public async Task CleanupOrphansAsync()
    {
        var res = await _integrity.CleanupOrphanedObjectsAsync();
        if (res.IsSuccess)
        {
            MaintenanceStatusText = $"Removed {res.Value} orphaned physical object(s).";
            await _onOrphansCleanedAsync();
        }
    }
}
