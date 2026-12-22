namespace CloudVault.Domain.Contracts;

using CloudVault.Domain.Common;
using CloudVault.Domain.Entities;
using CloudVault.Domain.ValueObjects;

/// <summary>
/// Provider-independent physical storage contract.
/// Concrete implementations (local disk, remote bot relay) reside strictly in Infrastructure.
/// </summary>
public interface IStorageProvider
{
    string ProviderKey { get; }
    string DisplayName { get; }
    bool SupportsEncryption { get; }
    long MaxUploadBytes { get; }
    long MaxDownloadBytes { get; }

    Task<bool> IsConfiguredAsync(CancellationToken ct = default);

    Task<Result<StoredObjectDescriptor>> StoreAsync(
        Stream sourceStream,
        long declaredLength,
        string expectedSha256,
        bool encryptContent,
        IProgress<long>? bytesWritten = null,
        CancellationToken ct = default);

    Task<Result<long>> ReadToAsync(
        string opaqueReference,
        bool isEncrypted,
        string expectedSha256,
        Stream destinationStream,
        IProgress<long>? bytesRead = null,
        CancellationToken ct = default);

    Task<Result> DeleteAsync(string opaqueReference, CancellationToken ct = default);
    Task<Result<bool>> ExistsAsync(string opaqueReference, CancellationToken ct = default);
    Task<Result<bool>> VerifyIntegrityAsync(string opaqueReference, bool isEncrypted, string expectedSha256, CancellationToken ct = default);
    Task<Result<ProviderHealthResult>> TestConnectionAsync(CancellationToken ct = default);
}

public interface IStorageProviderRouter
{
    string ActiveProviderKey { get; }
    Task<IStorageProvider> GetActiveProviderAsync(CancellationToken ct = default);
    IStorageProvider GetProvider(string providerKey);
    Task<IReadOnlyList<StorageProviderOption>> GetProviderOptionsAsync(CancellationToken ct = default);
}

public interface IPasswordHasher
{
    string HashPassword(string password);
    bool VerifyPassword(string password, string encodedHash);
}

public interface ISecretProtector
{
    string ProtectString(string plainText);
    string? UnprotectString(string protectedBase64);
    byte[] ProtectBytes(byte[] plainBytes);
    byte[]? UnprotectBytes(byte[] protectedBytes);
    bool IsPlatformProtected { get; }
}

public interface ITokenStore
{
    string? LoadToken();
    void SaveToken(string token);
    void ClearToken();
}

public interface ILocalAuthService
{
    UserProfile? CurrentUser { get; }
    bool IsAuthenticated { get; }
    bool IsLocked { get; }

    Task<bool> HasAnyUserAsync(CancellationToken ct = default);
    Task<Result<UserProfile>> RestoreSessionAsync(CancellationToken ct = default);
    Task<Result<UserProfile>> RegisterAsync(string name, string email, string password, CancellationToken ct = default);
    Task<Result<UserProfile>> LoginAsync(string email, string password, CancellationToken ct = default);
    Task LogoutAsync(CancellationToken ct = default);

    void LockSession();
    Task<Result> UnlockAsync(string password, CancellationToken ct = default);
    Task<Result> ChangePasswordAsync(string currentPassword, string newPassword, CancellationToken ct = default);
    Task<Result<string>> RegenerateRecoveryKeyAsync(string currentPassword, CancellationToken ct = default);
    Task<Result> ResetPasswordWithRecoveryKeyAsync(string email, string recoveryKey, string newPassword, CancellationToken ct = default);
    Task<Result<UserProfile>> UpdateProfileAsync(string name, bool appLockEnabled, int autoLockMinutes, CancellationToken ct = default);
    Task<Result<UserProfile>> RefreshCurrentUserAsync(CancellationToken ct = default);
    Task<Result<(UserProfile User, string RecoveryKey)>> RegisterOrLinkRemoteAccountAsync(string displayName, string remoteDestinationRef, CancellationToken ct = default);
    Task<Result<UserProfile>> CompleteVerifiedRemoteLoginAsync(CancellationToken ct = default);
    Task<Result<UserProfile>> LoginWithRecoveryKeyAsync(string recoveryKey, CancellationToken ct = default);
    Task<Result<UserProfile>> GetPrimaryLocalUserAsync(CancellationToken ct = default);
}

public interface IFileCatalogService
{
    Task<Result<IReadOnlyList<CloudFileItem>>> ListFilesAsync(
        Guid userId,
        string? folderPath = null,
        string? search = null,
        bool includeTrashed = false,
        bool favoritesOnly = false,
        CancellationToken ct = default);

    Task<Result<CloudFileItem>> GetFileAsync(Guid userId, InternalFileId fileId, CancellationToken ct = default);

    Task<Result<CloudFileItem>> UploadFileAsync(
        Guid userId,
        string localFilePath,
        string folderPath = "/",
        string? providerKeyOverride = null,
        IProgress<UploadProgressSnapshot>? progress = null,
        CancellationToken ct = default);

    Task<Result<long>> DownloadFileAsync(
        Guid userId,
        InternalFileId fileId,
        string destinationPath,
        IProgress<UploadProgressSnapshot>? progress = null,
        CancellationToken ct = default);

    Task<Result<CloudFileItem>> RenameFileAsync(Guid userId, InternalFileId fileId, string newName, CancellationToken ct = default);
    Task<Result<CloudFileItem>> MoveFileAsync(Guid userId, InternalFileId fileId, string targetFolderPath, CancellationToken ct = default);
    Task<Result<CloudFileItem>> SetFavoriteAsync(Guid userId, InternalFileId fileId, bool isFavorite, CancellationToken ct = default);

    Task<Result> MoveToTrashAsync(Guid userId, InternalFileId fileId, CancellationToken ct = default);
    Task<Result> RestoreFromTrashAsync(Guid userId, InternalFileId fileId, CancellationToken ct = default);
    Task<Result> DeletePermanentlyAsync(Guid userId, InternalFileId fileId, CancellationToken ct = default);
    Task<Result<int>> EmptyTrashAsync(Guid userId, CancellationToken ct = default);

    Task<Result<IReadOnlyList<FolderItem>>> ListFoldersAsync(Guid userId, CancellationToken ct = default);
    Task<Result<FolderItem>> CreateFolderAsync(Guid userId, string folderPath, CancellationToken ct = default);
    Task<Result> DeleteFolderAsync(Guid userId, string folderPath, CancellationToken ct = default);

    Task<Result<IReadOnlyList<FileShareGrant>>> ListSharesAsync(Guid userId, InternalFileId fileId, CancellationToken ct = default);
    Task<Result<FileShareGrant>> ShareFileAsync(Guid userId, InternalFileId fileId, string granteeEmail, string permission, DateTimeOffset? expiresAt = null, CancellationToken ct = default);
    Task<Result> RevokeShareAsync(Guid userId, InternalFileId fileId, Guid shareId, CancellationToken ct = default);

    Task<Result<StorageUsageSummary>> GetStorageUsageAsync(Guid userId, CancellationToken ct = default);
    Task<Result<IReadOnlyList<TransferHistoryItem>>> GetTransferHistoryAsync(Guid userId, int limit = 100, CancellationToken ct = default);
    Task<Result<TransferPageResult>> QueryTransferHistoryPageAsync(Guid userId, TransferPageRequest request, CancellationToken ct = default);
    Task<Result> DeleteTransferHistoryItemAsync(Guid userId, Guid entryId, CancellationToken ct = default);
    Task<Result> ClearTransferHistoryAsync(Guid userId, string? direction = null, CancellationToken ct = default);
    Task<Result<IReadOnlyList<AuditEventItem>>> GetAuditEventsAsync(Guid? userId = null, int limit = 100, CancellationToken ct = default);
}

public interface IDeduplicationIntegrityService
{
    Task<Result<IntegrityCheckReport>> RunIntegrityCheckAsync(bool repairReferenceCounts = true, CancellationToken ct = default);
    Task<Result<int>> CleanupOrphanedObjectsAsync(CancellationToken ct = default);
    Task<Result<int>> RecoverInterruptedOperationsAsync(CancellationToken ct = default);
}

public interface IStorageSettingsService
{
    Task<StorageSettingsSnapshot> GetSnapshotAsync(CancellationToken ct = default);
    Task<Result> SaveRemoteProviderSettingsAsync(
        string? credential,
        string? destinationRef,
        string? apiId,
        string? apiHash,
        string endpointUrl,
        bool enabled,
        bool encryptUploads,
        CancellationToken ct = default);
    Task<Result> ClearRemoteCredentialsAsync(CancellationToken ct = default);
    Task<Result<ProviderHealthResult>> TestProviderConnectionAsync(string providerKey, CancellationToken ct = default);
}

public interface ILocalDatabaseMaintenance
{
    string DataRootPath { get; }
    string DatabasePath { get; }
    string BackupDirectory { get; }

    Task InitializeAsync(CancellationToken ct = default);
    Task<Result<string>> CheckDatabaseIntegrityAsync(CancellationToken ct = default);
    Task<Result<DatabaseBackupInfo>> CreateBackupAsync(string? reason = null, CancellationToken ct = default);
    IReadOnlyList<DatabaseBackupInfo> ListBackups();
    Task<Result> RestoreBackupAsync(string backupFullPath, CancellationToken ct = default);
}

public interface IAppPreferencesStore
{
    Task<string?> LoadJsonAsync(string key, CancellationToken ct = default);
    Task SaveJsonAsync(string key, string json, CancellationToken ct = default);
}

/// <summary>
/// Backend-less device-only pairing, automatic destination discovery, recovery-key delivery,
/// and portable encrypted database backup/restore over the configured remote bot channel.
/// Implementations reside strictly in Infrastructure.
/// </summary>
public interface IRemotePairingService
{
    Task<Result<BotIdentityInfo>> GetBotIdentityAsync(
        string? credentialOverride,
        string? endpointOverride,
        CancellationToken ct = default);

    Task<Result<IReadOnlyList<DiscoveredChatTarget>>> DiscoverChatsAfterStartAsync(
        string? credentialOverride,
        string? endpointOverride,
        CancellationToken ct = default);

    Task<Result> SendRecoveryKeyMessageAsync(
        string? credentialOverride,
        string? destinationOverride,
        string? endpointOverride,
        string userDisplayName,
        string recoveryKey,
        bool arabicMessage,
        CancellationToken ct = default);

    Task<Result> SendLoginCodeMessageAsync(
        string? credentialOverride,
        string? destinationOverride,
        string? endpointOverride,
        string userDisplayName,
        string oneTimeCode,
        int expiresInMinutes,
        bool arabicMessage,
        CancellationToken ct = default);

    Task<Result<RemoteBackupDescriptor>> UploadEncryptedDatabaseBackupAsync(
        string backupPassphraseOrRecoveryKey,
        CancellationToken ct = default);

    Task<Result<RemoteBackupDescriptor>> RestoreEncryptedDatabaseBackupAsync(
        string? credentialOverride,
        string? destinationOverride,
        string? endpointOverride,
        string backupPassphraseOrRecoveryKey,
        CancellationToken ct = default);

    Task<RemoteBackupSummary> GetLatestBackupSummaryAsync(CancellationToken ct = default);

    Task<Result> SendSharedDocumentAsync(
        string localFilePath,
        string displayFileName,
        string? destinationOverride,
        CancellationToken ct = default);
}

/// <summary>
/// Embedded zero-backend LAN/local streaming &amp; smart share link host.
/// Supports HTTP 206 Range streaming for instant video/audio/image playback without forced download.
/// </summary>
public interface ISmartShareService : IDisposable
{
    IReadOnlyList<SmartShareLinkInfo> GetActiveShares();

    Task<Result<SmartShareLinkInfo>> CreateShareLinkAsync(
        InternalFileId fileId,
        string fileName,
        long sizeBytes,
        string mimeType,
        SmartShareMode mode,
        TimeSpan? expiresIn,
        Func<string, CancellationToken, Task<Result>> materializeDecryptedFileAsync,
        CancellationToken ct = default);

    Result RevokeShare(Guid shareId);
    void RevokeAll();
    string GetLocalLanAddress();

    string? PublicTunnelBaseUrl { get; }
    bool IsPublicTunnelRunning { get; }
    bool IsPublicTunnelBinaryAvailable();
    Task<Result<string>> EnsurePublicTunnelBinaryAsync(IProgress<string>? status = null, CancellationToken ct = default);
    Task<Result<string>> StartPublicTunnelAsync(IProgress<string>? status = null, CancellationToken ct = default);
    void StopPublicTunnel();
}

/// <summary>
/// Manages local device cryptographic identity (ECDSA P-256), smart login/intrusion alerting
/// over the configured bot channel, and remote device trust/revocation tracking.
/// </summary>
public interface IDevicePresenceService
{
    DeviceIdentitySummary GetCurrentDeviceIdentity();
    Task<DeviceIdentitySummary> GetCurrentDeviceIdentityWithGeoAsync(CancellationToken ct = default);
    Task<Result> SendLoginAlertAsync(string authMethod, bool isNewDevice, bool isSecurityWarning, string? extraNote = null, CancellationToken ct = default);
    Task<Result> SendApprovalRequestAlertAsync(string authMethod, CancellationToken ct = default);
    Task<Result> RecordFailedLoginAttemptAndAlertIfNeededAsync(string authMethod, CancellationToken ct = default);
    void ResetFailedLoginCounter();
}

/// <summary>
/// Zero-backend multi-device synchronization engine:
/// - Shamir 2-of-3 (GF(256)) threshold protection for master.key (default)
/// - Optional explicit Bot-Anchored key wrap (for zero-code recovery when opted in)
/// - Pinned compact Merkle Manifest (CVMAN01) with HLC/LWW-CRDT lazy metadata sync (zero blob downloads!)
/// </summary>
public interface IVaultSyncService
{
    Task<SyncStatusSummary> GetStatusAsync(CancellationToken ct = default);
    Task<Result<(string ShareAEncoded, string ShareCEncoded)>> SetupOrRotateShamirSharesAsync(CancellationToken ct = default);
    Task<Result> SetBotAnchorConvenienceModeAsync(bool enabled, CancellationToken ct = default);
    Task<Result<byte[]>> RecoverMasterKeyFromShamirAsync(string shareAOrC, string? optionalSecondShare = null, CancellationToken ct = default);
    Task<Result<string>> PushManifestAsync(CancellationToken ct = default);
    Task<Result<SyncPullResult>> PullAndMergeManifestAsync(Guid ownerUserId, CancellationToken ct = default);
    Task<Result> RevokeRemoteDeviceAsync(string targetDeviceId, CancellationToken ct = default);
    Task<Result> SetDeviceTrustStateAsync(string targetDeviceId, string trustState, CancellationToken ct = default);
    Task<Result<int>> ProcessBotDeviceApprovalCallbacksAsync(CancellationToken ct = default);
    Task<IReadOnlyList<SyncedDeviceRecord>> GetSyncedDevicesAsync(CancellationToken ct = default);
}
