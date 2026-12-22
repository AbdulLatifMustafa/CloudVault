namespace CloudVault.Domain.Entities;

using CloudVault.Domain.ValueObjects;

public static class StorageProviderKeys
{
    public const string RemoteRelay = "remote_relay"; // Sole storage provider (direct Telegram Bot API in Infrastructure).
}

public sealed record UserProfile(
    Guid Id,
    string Name,
    string Email,
    string Role,
    long StorageQuotaBytes,
    long UsedLogicalBytes,
    bool AppLockEnabled,
    int AutoLockMinutes,
    bool HasRecoveryKey,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastLoginAt);

public sealed record AccessPolicySummary(
    string Visibility,
    bool AllowSharing,
    int MaxShareCount);

public sealed record CloudFileItem(
    InternalFileId Id,
    string Name,
    string FolderPath,
    long SizeBytes,
    string MimeType,
    string Status,
    int Version,
    bool IsOwner,
    bool IsFavorite,
    string ProviderKey,
    bool IsEncrypted,
    string ContentHash,
    AccessPolicySummary AccessPolicy,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? DeletedAt = null)
{
    public string FormattedSize => ByteFormatter.Format(SizeBytes);
}

public sealed record FolderItem(
    Guid Id,
    string Path,
    string Name,
    string ParentPath,
    DateTimeOffset CreatedAt);

public sealed record FileShareGrant(
    Guid Id,
    InternalFileId FileId,
    string GranteeEmail,
    string GranteeName,
    string Permission,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? RevokedAt,
    DateTimeOffset CreatedAt);

public sealed record StorageUsageSummary(
    long QuotaBytes,
    long LogicalUsedBytes,
    long PhysicalUsedBytes,
    long DeduplicatedSavedBytes,
    int ActiveFileCount,
    int TrashedFileCount,
    int PhysicalObjectCount,
    string ActiveProviderKey,
    bool ProviderReady)
{
    public double UsagePercent =>
        QuotaBytes <= 0 ? 0 : Math.Min(100.0, (double)LogicalUsedBytes / QuotaBytes * 100.0);

    public double DeduplicationRatioPercent =>
        LogicalUsedBytes <= 0 ? 0 : Math.Max(0, Math.Min(100.0, (double)DeduplicatedSavedBytes / LogicalUsedBytes * 100.0));
}

public sealed record AuthSession(
    string SessionToken,
    UserProfile User,
    DateTimeOffset ExpiresAt);

public sealed record TransferHistoryItem(
    Guid Id,
    string Direction,
    string FileName,
    string FolderPath,
    string ProviderKey,
    long TotalBytes,
    long TransferredBytes,
    string Status,
    string? ErrorMessage,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    string FileCategory = "other",
    long StartedAtMs = 0);

public sealed record TransferCursor(long StartedAtMs, Guid Id);

public sealed record TransferPageRequest(
    string? Direction = null,
    string? FileCategory = null,
    string? SearchQuery = null,
    int PageSize = 100,
    TransferCursor? AfterCursor = null,
    TransferCursor? BeforeCursor = null,
    int? OffsetOverride = null,
    bool IncludeTotalCount = true);

public sealed record TransferPageResult(
    IReadOnlyList<TransferHistoryItem> Items,
    int TotalCount,
    bool HasNextPage,
    bool HasPreviousPage,
    TransferCursor? NextCursor,
    TransferCursor? PreviousCursor,
    string EngineUsed);

public sealed record AuditEventItem(
    Guid Id,
    string Category,
    string Action,
    string Summary,
    string? TargetId,
    DateTimeOffset CreatedAt);

public sealed record StoredObjectDescriptor(
    string ProviderKey,
    string OpaqueReference,
    long StoredSizeBytes,
    string ContentSha256,
    bool IsEncrypted);

public sealed record IntegrityCheckReport(
    int ObjectsChecked,
    int VerifiedOk,
    int MissingObjects,
    int CorruptedObjects,
    int OrphanedObjects,
    int ReferenceCountMismatches,
    int InterruptedCleaned,
    IReadOnlyList<string> Issues,
    DateTimeOffset CheckedAt);

public sealed record DatabaseBackupInfo(
    string FileName,
    string FullPath,
    long SizeBytes,
    DateTimeOffset CreatedAt)
{
    public string FormattedSize => ByteFormatter.Format(SizeBytes);
}

public sealed record StorageProviderOption(
    string ProviderKey,
    string DisplayName,
    bool IsConfigured,
    bool IsActive,
    bool SupportsEncryption,
    long MaxFileSizeBytes);

public sealed record RemoteStorageSettingsSummary(
    bool IsEnabled,
    bool HasCredential,
    string? MaskedCredentialHint,
    string? MaskedDestinationHint,
    bool HasApiCredentials,
    string? MaskedApiIdHint,
    string? MaskedApiHashHint,
    string EndpointUrl,
    bool EncryptUploads,
    long MaxUploadBytes,
    long MaxDownloadBytes);

public sealed record StorageSettingsSnapshot(
    string ActiveProviderKey,
    RemoteStorageSettingsSummary Remote);

public sealed record ProviderHealthResult(
    bool IsHealthy,
    string ProviderKey,
    string Message,
    long LatencyMs = 0);

public sealed record UploadProgressSnapshot(
    long BytesTransferred,
    long TotalBytes,
    double BytesPerSecond);

public sealed record BotIdentityInfo(
    string Handle,
    string DisplayName);

public sealed record DiscoveredChatTarget(
    string ChatId,
    string DisplayTitle,
    string ChatType,
    DateTimeOffset? LastSeenAt)
{
    public string SummaryLabel => string.IsNullOrWhiteSpace(DisplayTitle)
        ? $"{ChatId} ({ChatType})"
        : $"{DisplayTitle} · {ChatId} ({ChatType})";
}

public sealed record RemoteBackupDescriptor(
    string BackupRef,
    string FileName,
    long SizeBytes,
    string Sha256,
    DateTimeOffset CreatedAt)
{
    public string FormattedSize => ByteFormatter.Format(SizeBytes);
}

public sealed record RemoteBackupSummary(
    bool HasLatestBackup,
    string? LastBackupFileName,
    long LastBackupSizeBytes,
    DateTimeOffset? LastBackupAt,
    string? LastBackupRefHint);

public enum SmartShareMode
{
    PreviewOnly,
    AllowDownload
}

public sealed record SmartShareLinkInfo(
    Guid Id,
    InternalFileId FileId,
    string FileName,
    string MimeType,
    long SizeBytes,
    string Url,
    string RawStreamUrl,
    SmartShareMode Mode,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt,
    int HitCount,
    bool IsActive,
    string? PublicUrl = null)
{
    public string FormattedSize => ByteFormatter.Format(SizeBytes);
    public bool AllowsDownload => Mode == SmartShareMode.AllowDownload;
    public bool IsPublicLink => !string.IsNullOrWhiteSpace(PublicUrl);
    public string EffectiveUrl => IsPublicLink ? PublicUrl! : Url;
    public string ExpiryLabel => ExpiresAt.HasValue
        ? ExpiresAt.Value.ToLocalTime().ToString("HH:mm · yyyy-MM-dd")
        : "Until closed";
}

// Phase 2 & 3 — Multi-Device Zero-Backend Sync (HLC + Merkle Manifest + Device Presence)
public sealed record HybridLogicalClock(long PhysicalMs, int Logical, string DeviceId) : IComparable<HybridLogicalClock>
{
    public int CompareTo(HybridLogicalClock? other)
    {
        if (other is null) return 1;
        var cmp = PhysicalMs.CompareTo(other.PhysicalMs);
        if (cmp != 0) return cmp;
        cmp = Logical.CompareTo(other.Logical);
        if (cmp != 0) return cmp;
        return string.Compare(DeviceId, other.DeviceId, StringComparison.Ordinal);
    }

    public HybridLogicalClock Tick(long nowMs)
    {
        if (nowMs > PhysicalMs)
            return new HybridLogicalClock(nowMs, 0, DeviceId);
        return new HybridLogicalClock(PhysicalMs, Logical + 1, DeviceId);
    }

    public HybridLogicalClock Merge(HybridLogicalClock remote, long nowMs)
    {
        var maxPhys = Math.Max(nowMs, Math.Max(PhysicalMs, remote.PhysicalMs));
        if (maxPhys == PhysicalMs && maxPhys == remote.PhysicalMs)
            return new HybridLogicalClock(maxPhys, Math.Max(Logical, remote.Logical) + 1, DeviceId);
        if (maxPhys == PhysicalMs)
            return new HybridLogicalClock(maxPhys, Logical + 1, DeviceId);
        if (maxPhys == remote.PhysicalMs)
            return new HybridLogicalClock(maxPhys, remote.Logical + 1, DeviceId);
        return new HybridLogicalClock(maxPhys, 0, DeviceId);
    }
}

public sealed record SyncedDeviceRecord(
    string DeviceId,
    string MachineName,
    string OsUser,
    string LocalIp,
    string PublicKeyFingerprint,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    string LastAuthMethod,
    bool IsTrusted,
    bool IsRevoked,
    string PublicIp = "—",
    string Country = "—",
    string City = "—",
    string TrustState = "approved")
{
    public string EffectiveTrustState => IsRevoked && TrustState == "approved" ? "denied" : (string.IsNullOrWhiteSpace(TrustState) ? (IsRevoked ? "blocked" : "approved") : TrustState);
    public bool IsApproved => EffectiveTrustState == "approved";
    public bool IsPending => EffectiveTrustState == "pending";
    public bool IsDenied => EffectiveTrustState == "denied";
    public bool IsBlocked => EffectiveTrustState == "blocked";
    public string LocationLabel => string.IsNullOrWhiteSpace(Country) || Country == "—"
        ? LocalIp
        : (string.IsNullOrWhiteSpace(City) || City == "—" ? $"{PublicIp} · {Country}" : $"{PublicIp} · {City}, {Country}");
    public string StatusLabel => EffectiveTrustState switch
    {
        "pending" => "Pending Approval",
        "denied" => "Denied / Disconnected",
        "blocked" => "Blocked",
        _ => (DateTimeOffset.UtcNow - LastSeenAt).TotalMinutes <= 5 ? "Online" : "Approved"
    };
    public string ShortFingerprint => PublicKeyFingerprint.Length > 12 ? PublicKeyFingerprint[..12] : PublicKeyFingerprint;
    public string LastSeenLabel => LastSeenAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

public sealed record SyncStatusSummary(
    bool IsBotAnchorEnabled,
    bool HasShamirShares,
    string? LocalDeviceId,
    string? LastManifestMerkleRoot,
    DateTimeOffset? LastSyncedAt,
    int CloudOnlyFilesCount,
    int NewFilesDiscovered,
    bool IsCurrentDeviceRevoked);

public sealed record SyncPullResult(
    int MetadataUpserted,
    int MetadataDeleted,
    int NewRemoteFiles,
    string MerkleRoot,
    bool CurrentDeviceRevoked,
    IReadOnlyList<SyncedDeviceRecord> Devices);

public sealed record DeviceIdentitySummary(
    string DeviceId,
    string MachineName,
    string OsUser,
    string LocalIp,
    string PublicKeyFingerprint,
    string PublicIp = "—",
    string Country = "—",
    string City = "—");

public static class ByteFormatter
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    public static string Format(long bytes)
    {
        if (bytes <= 0) return "0 B";
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.##} {Units[unit]}";
    }
}
