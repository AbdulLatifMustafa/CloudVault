namespace CloudVault.Desktop.ViewModels;

using System.Collections.ObjectModel;
using CloudVault.Application.Services;
using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

/// <summary>
/// Manages Shamir 2-of-3 threshold key splitting, optional Bot-Anchored Wrap mode,
/// CVMAN01 lazy metadata sync, device presence & geolocation, and remote trust controls.
/// </summary>
public sealed partial class SecurityViewModel : ObservableObject
{
    private readonly IVaultSyncService _vaultSync;
    private readonly IDevicePresenceService _devicePresence;
    private readonly SessionService _session;
    private readonly Func<bool> _isArabic;
    private readonly Action<string, string, string> _toast;
    private readonly Action<string, string> _showError;
    private readonly Func<Task> _refreshExplorerAsync;
    private readonly Func<Task> _logoutAsync;

    public SecurityViewModel(
        IVaultSyncService vaultSync,
        IDevicePresenceService devicePresence,
        SessionService session,
        Func<bool> isArabic,
        Action<string, string, string> toast,
        Action<string, string> showError,
        Func<Task> refreshExplorerAsync,
        Func<Task> logoutAsync)
    {
        _vaultSync = vaultSync;
        _devicePresence = devicePresence;
        _session = session;
        _isArabic = isArabic;
        _toast = toast;
        _showError = showError;
        _refreshExplorerAsync = refreshExplorerAsync;
        _logoutAsync = logoutAsync;
    }

    public ObservableCollection<SyncedDeviceRecord> SyncedDevicesRegistry { get; } = [];

    [ObservableProperty] private bool _isBotAnchorConvenienceEnabled;
    [ObservableProperty] private bool _hasShamirShares;
    [ObservableProperty] private bool _isSyncBusy;
    [ObservableProperty] private string _generatedShamirShareC = "";
    [ObservableProperty] private string _syncStatusText = "";
    [ObservableProperty] private string _currentDeviceTitle = Environment.MachineName;
    [ObservableProperty] private string _currentDeviceLocation = "—";
    [ObservableProperty] private bool _appLockEnabled;
    [ObservableProperty] private string _generatedRecoveryKey = "";

    [RelayCommand]
    public async Task GenerateShamirSharesAsync()
    {
        if (IsSyncBusy) return;
        IsSyncBusy = true;
        try
        {
            var res = await _vaultSync.SetupOrRotateShamirSharesAsync();
            if (!res.IsSuccess)
            {
                _showError("Shamir 2-of-3", res.Error?.Message ?? "Could not generate Shamir shares.");
                return;
            }
            GeneratedShamirShareC = res.Value.ShareCEncoded;
            HasShamirShares = true;
            await RefreshStatusAsync();
            _toast(
                _isArabic() ? "تم توليد أجزاء Shamir (2-of-3)" : "Shamir 2-of-3 Shares Created",
                _isArabic() ? "تم حفظ الجزء B محلياً وتثبيت A في القناة. احتفظ بالجزء C خارج الجهاز." : "Share B saved via DPAPI, Share A pinned in channel. Store Share C safely off-device.",
                "success");
        }
        finally
        {
            IsSyncBusy = false;
        }
    }

    [RelayCommand]
    public async Task ApplyBotAnchorModeAsync()
    {
        if (IsSyncBusy) return;
        IsSyncBusy = true;
        try
        {
            var res = await _vaultSync.SetBotAnchorConvenienceModeAsync(IsBotAnchorConvenienceEnabled);
            if (!res.IsSuccess)
            {
                _showError("Sync Settings", res.Error?.Message ?? "Could not update convenience mode.");
                return;
            }
            await RefreshStatusAsync();
            _toast(
                _isArabic() ? "تم تحديث وضع الاسترداد" : "Recovery Mode Updated",
                IsBotAnchorConvenienceEnabled
                    ? (_isArabic() ? "تم تفعيل الاسترداد بتوكن البوت وحده (اختياري)." : "Bot-only recovery enabled (convenience mode).")
                    : (_isArabic() ? "تم الرجوع إلى حماية Shamir 2-of-3 الافتراضية." : "Switched back to Shamir 2-of-3 threshold protection."),
                "info");
        }
        finally
        {
            IsSyncBusy = false;
        }
    }

    [RelayCommand]
    public async Task PushManifestAsync()
    {
        if (IsSyncBusy) return;
        IsSyncBusy = true;
        try
        {
            var res = await _vaultSync.PushManifestAsync();
            if (!res.IsSuccess)
            {
                SyncStatusText = res.Error?.Message ?? "Manifest push failed.";
                _showError("Sync Error", SyncStatusText);
                return;
            }
            await RefreshStatusAsync();
            _toast(_isArabic() ? "تم تحديث الفهرس المثبّت" : "Sync Manifest Updated", res.Value![..10], "success");
        }
        finally
        {
            IsSyncBusy = false;
        }
    }

    [RelayCommand]
    public async Task PullManifestAsync()
    {
        if (IsSyncBusy || _session.CurrentUser is null) return;
        IsSyncBusy = true;
        try
        {
            var res = await _vaultSync.PullAndMergeManifestAsync(_session.CurrentUser.Id);
            if (!res.IsSuccess || res.Value is null)
            {
                SyncStatusText = res.Error?.Message ?? "Sync failed.";
                _showError("Sync Error", SyncStatusText);
                return;
            }

            if (res.Value.CurrentDeviceRevoked)
            {
                await _logoutAsync();
                _showError(
                    _isArabic() ? "تم إيقاف هذا الجهاز" : "Device Revoked",
                    _isArabic() ? "تم سحب صلاحية هذا الجهاز عن بُعد من القناة." : "This device was remotely revoked from the vault channel.");
                return;
            }

            await _refreshExplorerAsync();
            await RefreshStatusAsync();

            var msg = res.Value.NewRemoteFiles > 0
                ? (_isArabic() ? $"تم اكتشاف {res.Value.NewRemoteFiles} ملف جديد من جهاز آخر (الأسماء فقط بدون تحميل)." : $"Synced {res.Value.NewRemoteFiles} new file(s) from another device (metadata only).")
                : (_isArabic() ? "الخزنة متزامنة بالكامل — لا توجد تغييرات جديدة." : "Vault is up to date — zero changes.");
            SyncStatusText = msg;
            _toast(_isArabic() ? "تمت المزامنة" : "Sync Complete", msg, "success");
        }
        finally
        {
            IsSyncBusy = false;
        }
    }

    [RelayCommand]
    public async Task ApproveDeviceAsync(SyncedDeviceRecord? device)
    {
        if (device is null) return;
        var res = await _vaultSync.SetDeviceTrustStateAsync(device.DeviceId, "approved");
        if (!res.IsSuccess) { _showError("Device Error", res.Error?.Message ?? "Failed."); return; }
        await RefreshStatusAsync();
        _toast(_isArabic() ? "تم السماح للجهاز" : "Device Approved", device.MachineName, "success");
    }

    [RelayCommand]
    public async Task DenyDeviceAsync(SyncedDeviceRecord? device)
    {
        if (device is null) return;
        var res = await _vaultSync.SetDeviceTrustStateAsync(device.DeviceId, "denied");
        if (!res.IsSuccess) { _showError("Device Error", res.Error?.Message ?? "Failed."); return; }
        await RefreshStatusAsync();
        _toast(_isArabic() ? "تم فصل ورفض الجلسة" : "Session Denied / Disconnected", device.MachineName, "warning");
    }

    [RelayCommand]
    public async Task BlockDeviceAsync(SyncedDeviceRecord? device)
    {
        if (device is null) return;
        var res = await _vaultSync.SetDeviceTrustStateAsync(device.DeviceId, "blocked");
        if (!res.IsSuccess) { _showError("Device Error", res.Error?.Message ?? "Failed."); return; }
        await RefreshStatusAsync();
        _toast(_isArabic() ? "تم حظر الجهاز" : "Device Blocked", device.MachineName, "warning");
    }

    [RelayCommand]
    public async Task RefreshAndSyncDevicesAsync()
    {
        if (IsSyncBusy) return;
        IsSyncBusy = true;
        try
        {
            await _vaultSync.PushManifestAsync();
            if (_session.CurrentUser is not null)
                await _vaultSync.PullAndMergeManifestAsync(_session.CurrentUser.Id);
            await RefreshStatusAsync();
            _toast(_isArabic() ? "تم تحديث الأجهزة والموقع" : "Devices & Geo Synced", CurrentDeviceLocation, "success");
        }
        finally
        {
            IsSyncBusy = false;
        }
    }

    [RelayCommand]
    public async Task ProcessBotApprovalsAsync()
    {
        if (IsSyncBusy) return;
        IsSyncBusy = true;
        try
        {
            var res = await _vaultSync.ProcessBotDeviceApprovalCallbacksAsync();
            if (!res.IsSuccess)
            {
                _showError("Bot Approvals", res.Error?.Message ?? "Could not check bot approvals.");
                return;
            }
            await RefreshStatusAsync();
            _toast(_isArabic() ? "فحص أذونات البوت" : "Bot Approvals Checked",
                _isArabic() ? $"تم تطبيق {res.Value} إجراء من تيليجرام." : $"Applied {res.Value} approval action(s) from Telegram.",
                "info");
        }
        finally
        {
            IsSyncBusy = false;
        }
    }

    [RelayCommand]
    public async Task RevokeDeviceAsync(SyncedDeviceRecord? device)
    {
        if (device is null) return;
        var res = await _vaultSync.RevokeRemoteDeviceAsync(device.DeviceId);
        if (!res.IsSuccess)
        {
            _showError("Device Error", res.Error?.Message ?? "Could not revoke device.");
            return;
        }
        await RefreshStatusAsync();
        _toast(_isArabic() ? "تم سحب صلاحية الجهاز" : "Device Revoked", device.MachineName, "warning");
    }

    public async Task RefreshStatusAsync()
    {
        var devGeo = await _devicePresence.GetCurrentDeviceIdentityWithGeoAsync();
        CurrentDeviceTitle = $"{devGeo.MachineName} ({devGeo.OsUser})";
        CurrentDeviceLocation = devGeo.Country == "—"
            ? (devGeo.PublicIp == "—" ? $"LAN: {devGeo.LocalIp}" : $"{devGeo.PublicIp} · LAN: {devGeo.LocalIp}")
            : $"{devGeo.PublicIp} · {(devGeo.City == "—" ? devGeo.Country : $"{devGeo.City}, {devGeo.Country}")}";

        var st = await _vaultSync.GetStatusAsync();
        IsBotAnchorConvenienceEnabled = st.IsBotAnchorEnabled;
        HasShamirShares = st.HasShamirShares;
        var rootShort = string.IsNullOrWhiteSpace(st.LastManifestMerkleRoot) ? "—" : st.LastManifestMerkleRoot[..Math.Min(10, st.LastManifestMerkleRoot.Length)];
        var syncTime = st.LastSyncedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "—";
        SyncStatusText = $"ID: {st.LocalDeviceId}  |  Merkle: {rootShort}  |  Sync: {syncTime}";

        SyncedDevicesRegistry.Clear();
        foreach (var d in await _vaultSync.GetSyncedDevicesAsync()) SyncedDevicesRegistry.Add(d);
    }

    public async Task ChangePasswordAsync((string Current, string Next) input)
    {
        var res = await _session.ChangePasswordAsync(input.Current, input.Next);
        if (!res.IsSuccess)
        {
            _showError("Password Error", res.Error?.Message ?? "Could not update password.");
            return;
        }
        _toast("Password Updated", "Local password hash was rotated securely.", "success");
    }

    public async Task RegenerateRecoveryKeyAsync(string currentPassword)
    {
        var res = await _session.RegenerateRecoveryKeyAsync(currentPassword);
        if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.Value))
        {
            _showError("Recovery Key", res.Error?.Message ?? "Could not regenerate key.");
            return;
        }
        GeneratedRecoveryKey = res.Value;
        _toast("New Recovery Key", "Copy and store this key offline — it is shown only once.", "warning");
    }

    public void ClearTransientSecrets()
    {
        GeneratedRecoveryKey = "";
        GeneratedShamirShareC = "";
    }
}
