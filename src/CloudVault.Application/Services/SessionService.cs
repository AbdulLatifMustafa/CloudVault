namespace CloudVault.Application.Services;

using CloudVault.Domain.Common;
using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;

public sealed class SessionService
{
    private readonly ILocalAuthService _auth;

    public UserProfile? CurrentUser => _auth.CurrentUser;
    public bool IsAuthenticated => _auth.IsAuthenticated;
    public bool IsLocked => _auth.IsLocked;

    public SessionService(ILocalAuthService auth)
    {
        _auth = auth;
    }

    public Task<bool> HasAnyUserAsync(CancellationToken ct = default)
        => _auth.HasAnyUserAsync(ct);

    public Task<Result<UserProfile>> RestoreSessionAsync(CancellationToken ct = default)
        => _auth.RestoreSessionAsync(ct);

    public Task<Result<UserProfile>> LoginAsync(string email, string password, CancellationToken ct = default)
        => _auth.LoginAsync(email, password, ct);

    public Task<Result<UserProfile>> RegisterAsync(string name, string email, string password, CancellationToken ct = default)
        => _auth.RegisterAsync(name, email, password, ct);

    public Task LogoutAsync(CancellationToken ct = default)
        => _auth.LogoutAsync(ct);

    public void Lock() => _auth.LockSession();

    public Task<Result> UnlockAsync(string password, CancellationToken ct = default)
        => _auth.UnlockAsync(password, ct);

    public Task<Result> ChangePasswordAsync(string currentPassword, string newPassword, CancellationToken ct = default)
        => _auth.ChangePasswordAsync(currentPassword, newPassword, ct);

    public Task<Result<string>> RegenerateRecoveryKeyAsync(string currentPassword, CancellationToken ct = default)
        => _auth.RegenerateRecoveryKeyAsync(currentPassword, ct);

    public Task<Result> ResetPasswordWithRecoveryKeyAsync(string email, string recoveryKey, string newPassword, CancellationToken ct = default)
        => _auth.ResetPasswordWithRecoveryKeyAsync(email, recoveryKey, newPassword, ct);

    public Task<Result<UserProfile>> UpdateProfileAsync(string name, bool appLockEnabled, int autoLockMinutes, CancellationToken ct = default)
        => _auth.UpdateProfileAsync(name, appLockEnabled, autoLockMinutes, ct);

    public Task<Result<UserProfile>> RefreshCurrentUserAsync(CancellationToken ct = default)
        => _auth.RefreshCurrentUserAsync(ct);

    public Task<Result<(UserProfile User, string RecoveryKey)>> RegisterOrLinkRemoteAccountAsync(
        string displayName, string remoteDestinationRef, CancellationToken ct = default)
        => _auth.RegisterOrLinkRemoteAccountAsync(displayName, remoteDestinationRef, ct);

    public Task<Result<UserProfile>> CompleteVerifiedRemoteLoginAsync(CancellationToken ct = default)
        => _auth.CompleteVerifiedRemoteLoginAsync(ct);

    public Task<Result<UserProfile>> LoginWithRecoveryKeyAsync(string recoveryKey, CancellationToken ct = default)
        => _auth.LoginWithRecoveryKeyAsync(recoveryKey, ct);

    public Task<Result<UserProfile>> GetPrimaryLocalUserAsync(CancellationToken ct = default)
        => _auth.GetPrimaryLocalUserAsync(ct);
}
