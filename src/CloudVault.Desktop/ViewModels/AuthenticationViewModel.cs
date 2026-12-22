namespace CloudVault.Desktop.ViewModels;

using System.Collections.ObjectModel;
using System.Windows.Threading;
using CloudVault.Application.Services;
using CloudVault.Desktop.Models;
using CloudVault.Desktop.Services;
using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;
using CloudVault.Domain.ValueObjects;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

/// <summary>
/// Manages Bot-First 3-step onboarding, returning-user 6-digit OTP challenges,
/// offline Recovery Key login, cross-device CVBK01 vault restore, and app lock/unlock.
/// </summary>
public sealed partial class AuthenticationViewModel : ObservableObject
{
    private readonly SessionService _session;
    private readonly IStorageSettingsService _storageSettings;
    private readonly IRemotePairingService _pairing;
    private readonly IDevicePresenceService _devicePresence;
    private readonly OneTimeCodeManager _otp;
    private readonly ILocalizationService _loc;
    private readonly Func<bool> _isArabic;
    private readonly Action<string, string, string> _toast;
    private readonly Action<string> _setStatus;
    private readonly Func<ObservableCollection<DiscoveredChatTarget>> _getDiscoveredChats;
    private readonly Action<bool> _setHasDiscoveredChats;
    private readonly Func<UserProfile, string?, Task> _onAuthenticatedAsync;
    private readonly Action<bool> _onLockStateChanged;

    private readonly DispatcherTimer? _otpTimer;
    private string _pendingOnboardingToken = "";

    public AuthenticationViewModel(
        SessionService session,
        IStorageSettingsService storageSettings,
        IRemotePairingService pairing,
        IDevicePresenceService devicePresence,
        OneTimeCodeManager otp,
        ILocalizationService loc,
        Func<bool> isArabic,
        Action<string, string, string> toast,
        Action<string> setStatus,
        Func<ObservableCollection<DiscoveredChatTarget>> getDiscoveredChats,
        Action<bool> setHasDiscoveredChats,
        Func<UserProfile, string?, Task> onAuthenticatedAsync,
        Action<bool> onLockStateChanged,
        bool enableTimer = true)
    {
        _session = session;
        _storageSettings = storageSettings;
        _pairing = pairing;
        _devicePresence = devicePresence;
        _otp = otp;
        _loc = loc;
        _isArabic = isArabic;
        _toast = toast;
        _setStatus = setStatus;
        _getDiscoveredChats = getDiscoveredChats;
        _setHasDiscoveredChats = setHasDiscoveredChats;
        _onAuthenticatedAsync = onAuthenticatedAsync;
        _onLockStateChanged = onLockStateChanged;

        if (enableTimer)
        {
            _otpTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _otpTimer.Tick += (_, _) => UpdateOtpCountdown();
        }
    }

    [ObservableProperty] private LoginAuthMode _loginMode = LoginAuthMode.NewBotSetup;
    [ObservableProperty] private bool _isBotLinkedForLogin;
    [ObservableProperty] private bool _isSigningIn;
    [ObservableProperty] private int _onboardingStep = 1;
    [ObservableProperty] private bool _autoBackupOnSetup = true;
    [ObservableProperty] private string _verifiedBotHandle = "";
    [ObservableProperty] private string _verifiedBotName = "";
    [ObservableProperty] private string _selectedOnboardingChatId = "";
    [ObservableProperty] private string _selectedOnboardingChatTitle = "";
    [ObservableProperty] private string _quickLoginUserName = "";
    [ObservableProperty] private bool _isOtpChallengeActive;
    [ObservableProperty] private bool _isOfflineKeyLoginMode;
    [ObservableProperty] private string _otpCodeInput = "";
    [ObservableProperty] private string _otpCountdownText = "03:00";
    [ObservableProperty] private string _offlineRecoveryKeyInput = "";
    [ObservableProperty] private string _restoreRecoveryKeyInput = "";
    [ObservableProperty] private string _authError = "";
    [ObservableProperty] private string _authSuccessMessage = "";
    [ObservableProperty] private string _unlockError = "";

    public bool IsQuickLoginMode => LoginMode == LoginAuthMode.QuickSignIn;
    public bool IsNewSetupMode => LoginMode == LoginAuthMode.NewBotSetup;
    public bool IsRestoreVaultMode => LoginMode == LoginAuthMode.RestoreFromBackup;
    public bool IsStep1 => LoginMode == LoginAuthMode.NewBotSetup && OnboardingStep == 1;
    public bool IsStep2 => LoginMode == LoginAuthMode.NewBotSetup && OnboardingStep == 2;
    public bool IsStep3 => LoginMode == LoginAuthMode.NewBotSetup && OnboardingStep == 3;

    partial void OnLoginModeChanged(LoginAuthMode value)
    {
        AuthError = "";
        AuthSuccessMessage = "";
        NotifyModeFlags();
    }

    partial void OnOnboardingStepChanged(int value) => NotifyModeFlags();

    public void NotifyModeFlags()
    {
        OnPropertyChanged(nameof(IsStep1));
        OnPropertyChanged(nameof(IsStep2));
        OnPropertyChanged(nameof(IsStep3));
        OnPropertyChanged(nameof(IsQuickLoginMode));
        OnPropertyChanged(nameof(IsNewSetupMode));
        OnPropertyChanged(nameof(IsRestoreVaultMode));
    }

    public void UpdateOtpCountdown()
    {
        var rem = _otp.RemainingTime;
        if (rem <= TimeSpan.Zero || !_otp.HasActiveChallenge)
        {
            _otpTimer?.Stop();
            OtpCountdownText = "00:00";
            if (IsOtpChallengeActive)
            {
                IsOtpChallengeActive = false;
                AuthError = _loc.Get("Str_OtpExpired");
            }
            return;
        }
        OtpCountdownText = $"{(int)rem.TotalMinutes:D2}:{rem.Seconds:D2}";
    }

    public void ResetOnLogout()
    {
        _otp.Clear();
        _otpTimer?.Stop();
        IsOtpChallengeActive = false;
        OtpCodeInput = "";
        _pendingOnboardingToken = "";
    }

    [RelayCommand]
    public void SwitchLoginMode(LoginAuthMode mode)
    {
        if (mode != LoginAuthMode.NewBotSetup)
        {
            _pendingOnboardingToken = "";
        }
        LoginMode = mode;
        IsOfflineKeyLoginMode = false;
    }

    [RelayCommand]
    public void ToggleOfflineKeyLogin()
    {
        IsOfflineKeyLoginMode = !IsOfflineKeyLoginMode;
        AuthError = "";
        AuthSuccessMessage = "";
    }

    [RelayCommand]
    public void OnboardingBack()
    {
        AuthError = "";
        AuthSuccessMessage = "";
        if (OnboardingStep > 1) OnboardingStep--;
    }

    [RelayCommand]
    public async Task VerifyBotTokenStepAsync(string? botToken)
    {
        AuthError = "";
        AuthSuccessMessage = "";
        var clean = botToken?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(clean))
        {
            AuthError = _loc.Get("Str_BotTokenRequired");
            return;
        }

        IsSigningIn = true;
        try
        {
            var me = await _pairing.GetBotIdentityAsync(clean, "https://api.telegram.org");
            if (!me.IsSuccess || me.Value is null)
            {
                AuthError = me.Error?.Message ?? "Invalid bot token.";
                return;
            }

            _pendingOnboardingToken = clean;
            VerifiedBotHandle = me.Value.Handle;
            VerifiedBotName = me.Value.DisplayName;
            OnboardingStep = 2;
            AuthSuccessMessage = _isArabic()
                ? $"تم التحقق من البوت {me.Value.Handle} — أرسل الآن /start للبوت في تيليجرام."
                : $"Verified bot {me.Value.Handle} — now send /start to your bot in Telegram.";
        }
        finally
        {
            IsSigningIn = false;
        }
    }

    [RelayCommand]
    public async Task DiscoverChatsForOnboardingAsync()
    {
        AuthError = "";
        AuthSuccessMessage = "";
        if (string.IsNullOrWhiteSpace(_pendingOnboardingToken))
        {
            OnboardingStep = 1;
            AuthError = _loc.Get("Str_BotTokenRequired");
            return;
        }

        IsSigningIn = true;
        try
        {
            var res = await _pairing.DiscoverChatsAfterStartAsync(_pendingOnboardingToken, "https://api.telegram.org");
            if (!res.IsSuccess || res.Value is null)
            {
                AuthError = res.Error?.Message ?? "Could not fetch chats from bot.";
                return;
            }

            var chats = _getDiscoveredChats();
            chats.Clear();
            foreach (var c in res.Value) chats.Add(c);
            _setHasDiscoveredChats(chats.Count > 0);

            if (chats.Count == 0)
            {
                AuthError = _loc.Get("Str_NoStartFound");
                return;
            }

            if (chats.Count == 1)
            {
                SelectOnboardingChat(chats[0]);
            }
            else
            {
                AuthSuccessMessage = _isArabic()
                    ? $"تم العثور على {chats.Count} محادثات — اختر المحادثة المطلوبة."
                    : $"Found {chats.Count} chats — select one to continue.";
            }
        }
        finally
        {
            IsSigningIn = false;
        }
    }

    [RelayCommand]
    public void SelectOnboardingChat(DiscoveredChatTarget? target)
    {
        if (target is null) return;
        SelectedOnboardingChatId = target.ChatId;
        SelectedOnboardingChatTitle = string.IsNullOrWhiteSpace(target.DisplayTitle) ? VerifiedBotName : target.DisplayTitle;
        OnboardingStep = 3;
        AuthError = "";
        AuthSuccessMessage = _isArabic()
            ? $"تم اختيار: {target.SummaryLabel}"
            : $"Selected: {target.SummaryLabel}";
    }

    [RelayCommand]
    public async Task CompleteBotOnboardingAsync()
    {
        AuthError = "";
        AuthSuccessMessage = "";
        if (string.IsNullOrWhiteSpace(_pendingOnboardingToken) || string.IsNullOrWhiteSpace(SelectedOnboardingChatId))
        {
            OnboardingStep = 1;
            AuthError = _loc.Get("Str_BotTokenRequired");
            return;
        }

        IsSigningIn = true;
        try
        {
            var saveRes = await _storageSettings.SaveRemoteProviderSettingsAsync(
                _pendingOnboardingToken,
                SelectedOnboardingChatId,
                null,
                null,
                "https://api.telegram.org",
                enabled: true,
                encryptUploads: true);

            if (!saveRes.IsSuccess)
            {
                AuthError = saveRes.Error?.Message ?? "Failed to save bot configuration.";
                return;
            }

            var displayName = string.IsNullOrWhiteSpace(SelectedOnboardingChatTitle) ? "Vault Owner" : SelectedOnboardingChatTitle;
            var accRes = await _session.RegisterOrLinkRemoteAccountAsync(displayName, SelectedOnboardingChatId);
            if (!accRes.IsSuccess)
            {
                AuthError = accRes.Error?.Message ?? "Could not create local vault account.";
                return;
            }

            var (user, recoveryKey) = accRes.Value;
            QuickLoginUserName = user.Name;
            IsBotLinkedForLogin = true;

            var sendRes = await _pairing.SendRecoveryKeyMessageAsync(
                _pendingOnboardingToken,
                SelectedOnboardingChatId,
                "https://api.telegram.org",
                user.Name,
                recoveryKey,
                _isArabic());

            if (!sendRes.IsSuccess)
                _toast("Key Delivery Warning", sendRes.Error?.Message ?? "Save your recovery key from Security settings.", "warning");
            else
                _toast("Key Sent to Telegram", _loc.Get("Str_RecoverySentToast"), "success");

            if (AutoBackupOnSetup)
            {
                var bk = await _pairing.UploadEncryptedDatabaseBackupAsync(recoveryKey);
                if (bk.IsSuccess && bk.Value is not null)
                    _toast("Backup Uploaded", bk.Value.FileName, "success");
            }

            _pendingOnboardingToken = "";
            await _onAuthenticatedAsync(user, recoveryKey);
            _setStatus(_isArabic() ? "الخزنة جاهزة ومرتبطة بالبوت" : "Vault linked and ready");
        }
        finally
        {
            IsSigningIn = false;
        }
    }

    [RelayCommand]
    public async Task SendBotOtpAsync()
    {
        AuthError = "";
        AuthSuccessMessage = "";
        IsSigningIn = true;
        try
        {
            var code = _otp.IssueCode(OneTimeCodeManager.DefaultTtlMinutes);
            var sendRes = await _pairing.SendLoginCodeMessageAsync(
                null,
                null,
                null,
                string.IsNullOrWhiteSpace(QuickLoginUserName) ? "CloudVault" : QuickLoginUserName,
                code,
                OneTimeCodeManager.DefaultTtlMinutes,
                _isArabic());

            if (!sendRes.IsSuccess)
            {
                _otp.Clear();
                AuthError = sendRes.Error?.Message ?? "Could not send sign-in code.";
                return;
            }

            IsOtpChallengeActive = true;
            OtpCodeInput = "";
            OtpCountdownText = $"{OneTimeCodeManager.DefaultTtlMinutes:D2}:00";
            _otpTimer?.Start();
            AuthSuccessMessage = _loc.Get("Str_OtpSentSuccess");
        }
        finally
        {
            IsSigningIn = false;
        }
    }

    [RelayCommand]
    public async Task VerifyBotOtpAsync()
    {
        AuthError = "";
        var status = _otp.VerifyCode(OtpCodeInput);
        switch (status)
        {
            case OneTimeCodeVerifyStatus.Valid:
                _otpTimer?.Stop();
                IsOtpChallengeActive = false;
                OtpCodeInput = "";
                IsSigningIn = true;
                try
                {
                    var loginRes = await _session.CompleteVerifiedRemoteLoginAsync();
                    if (!loginRes.IsSuccess || loginRes.Value is null)
                    {
                        AuthError = loginRes.Error?.Message ?? "Sign-in failed.";
                        return;
                    }
                    QuickLoginUserName = loginRes.Value.Name;
                    _devicePresence.ResetFailedLoginCounter();
                    await _onAuthenticatedAsync(loginRes.Value, null);
                    _ = _devicePresence.SendLoginAlertAsync("One-Time Code (OTP)", isNewDevice: false, isSecurityWarning: false);
                }
                finally
                {
                    IsSigningIn = false;
                }
                break;

            case OneTimeCodeVerifyStatus.Expired:
                _otpTimer?.Stop();
                IsOtpChallengeActive = false;
                AuthError = _loc.Get("Str_OtpExpired");
                break;

            case OneTimeCodeVerifyStatus.TooManyAttempts:
                _otpTimer?.Stop();
                IsOtpChallengeActive = false;
                OtpCodeInput = "";
                AuthError = _loc.Get("Str_OtpTooManyAttempts");
                _ = _devicePresence.RecordFailedLoginAttemptAndAlertIfNeededAsync("One-Time Code (OTP)");
                break;

            case OneTimeCodeVerifyStatus.NoActiveChallenge:
                IsOtpChallengeActive = false;
                AuthError = _loc.Get("Str_OtpRequestFirst");
                break;

            default:
                AuthError = _isArabic()
                    ? $"الرمز غير صحيح. المحاولات المتبقية: {_otp.RemainingAttempts}"
                    : $"Incorrect code. Attempts remaining: {_otp.RemainingAttempts}";
                _ = _devicePresence.RecordFailedLoginAttemptAndAlertIfNeededAsync("One-Time Code (OTP)");
                break;
        }
    }

    [RelayCommand]
    public async Task LoginWithOfflineKeyAsync(string? keyOverride = null)
    {
        AuthError = "";
        AuthSuccessMessage = "";
        var key = string.IsNullOrWhiteSpace(keyOverride) ? OfflineRecoveryKeyInput : keyOverride;
        IsSigningIn = true;
        try
        {
            var res = await _session.LoginWithRecoveryKeyAsync(key);
            if (!res.IsSuccess || res.Value is null)
            {
                AuthError = res.Error?.Message ?? "Invalid recovery key.";
                return;
            }

            OfflineRecoveryKeyInput = "";
            IsOfflineKeyLoginMode = false;
            QuickLoginUserName = res.Value.Name;
            await _onAuthenticatedAsync(res.Value, null);
        }
        finally
        {
            IsSigningIn = false;
        }
    }

    [RelayCommand]
    public async Task RestoreVaultFromLoginAsync(string? botToken)
    {
        AuthError = "";
        AuthSuccessMessage = "";
        var cleanToken = botToken?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(cleanToken) || string.IsNullOrWhiteSpace(RestoreRecoveryKeyInput))
        {
            AuthError = _loc.Get("Str_RestoreInputsRequired");
            return;
        }

        IsSigningIn = true;
        try
        {
            var restoreRes = await _pairing.RestoreEncryptedDatabaseBackupAsync(
                cleanToken,
                null,
                "https://api.telegram.org",
                RestoreRecoveryKeyInput);

            if (!restoreRes.IsSuccess || restoreRes.Value is null)
            {
                AuthError = restoreRes.Error?.Message ?? "Restore failed.";
                return;
            }

            var loginRes = await _session.LoginWithRecoveryKeyAsync(RestoreRecoveryKeyInput);
            if (!loginRes.IsSuccess || loginRes.Value is null)
            {
                loginRes = await _session.CompleteVerifiedRemoteLoginAsync();
            }

            if (!loginRes.IsSuccess || loginRes.Value is null)
            {
                AuthError = loginRes.Error?.Message ?? "Backup restored, please sign in again.";
                return;
            }

            RestoreRecoveryKeyInput = "";
            IsBotLinkedForLogin = true;
            QuickLoginUserName = loginRes.Value.Name;
            await _onAuthenticatedAsync(loginRes.Value, null);
            _toast("Vault Restored", restoreRes.Value.FileName, "success");
        }
        finally
        {
            IsSigningIn = false;
        }
    }

    public void LockApp()
    {
        _session.Lock();
        UnlockError = "";
        _onLockStateChanged(true);
        _setStatus("Vault locked");
    }

    public async Task UnlockAppAsync(string password)
    {
        UnlockError = "";
        var res = await _session.UnlockAsync(password);
        if (!res.IsSuccess)
        {
            UnlockError = res.Error?.Message ?? "Incorrect password.";
            return;
        }
        _onLockStateChanged(false);
        _setStatus("Local vault ready");
    }
}
