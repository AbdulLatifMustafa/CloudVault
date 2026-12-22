namespace CloudVault.Infrastructure.Persistence;

public sealed class LocalUserEntity
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string EmailNormalized { get; set; } = "";
    public string Email { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string? RecoveryKeyHash { get; set; }
    public string Role { get; set; } = "owner";
    public long StorageQuotaBytes { get; set; } = 0; // 0 = Unlimited (bounded only by actual disk / provider limit)
    public bool AppLockEnabled { get; set; }
    public int AutoLockMinutes { get; set; } = 15;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }

    public ICollection<LocalSessionEntity> Sessions { get; set; } = [];
    public ICollection<FileEntryEntity> Files { get; set; } = [];
    public ICollection<FolderEntryEntity> Folders { get; set; } = [];
}

public sealed class LocalSessionEntity
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string TokenHash { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }

    public LocalUserEntity User { get; set; } = null!;
}

public sealed class FolderEntryEntity
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public string Path { get; set; } = "/";
    public string Name { get; set; } = "";
    public string ParentPath { get; set; } = "/";
    public DateTimeOffset CreatedAt { get; set; }

    public LocalUserEntity Owner { get; set; } = null!;
}

public sealed class PhysicalStorageObjectEntity
{
    public Guid Id { get; set; }
    public string ProviderKey { get; set; } = "local";
    public string Sha256Hash { get; set; } = "";
    public long LogicalSizeBytes { get; set; }
    public long StoredSizeBytes { get; set; }
    public bool IsEncrypted { get; set; }
    /// <summary>DPAPI-protected JSON containing provider-specific physical references (e.g. relative blob path or remote ids).</summary>
    public string ProtectedRefJson { get; set; } = "";
    public int ReferenceCount { get; set; }
    /// <summary>pending | active | pending_delete | corrupted | missing</summary>
    public string Status { get; set; } = "active";
    public DateTimeOffset? LastVerifiedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public ICollection<FileObjectReferenceEntity> References { get; set; } = [];
}

public sealed class FileEntryEntity
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public string Name { get; set; } = "";
    public string FolderPath { get; set; } = "/";
    public long SizeBytes { get; set; }
    public string MimeType { get; set; } = "application/octet-stream";
    public string Sha256Hash { get; set; } = "";
    public string Status { get; set; } = "active"; // active | trashed
    public int Version { get; set; } = 1;
    public bool IsFavorite { get; set; }
    public string Visibility { get; set; } = "private";
    public bool AllowSharing { get; set; } = true;
    public int MaxShareCount { get; set; } = 25;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }

    public LocalUserEntity Owner { get; set; } = null!;
    public FileObjectReferenceEntity? ObjectReference { get; set; }
    public ICollection<LocalShareGrantEntity> Shares { get; set; } = [];
}

public sealed class FileObjectReferenceEntity
{
    public Guid Id { get; set; }
    public Guid FileEntryId { get; set; }
    public Guid PhysicalStorageObjectId { get; set; }
    public Guid OwnerId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public FileEntryEntity FileEntry { get; set; } = null!;
    public PhysicalStorageObjectEntity PhysicalObject { get; set; } = null!;
}

public sealed class LocalShareGrantEntity
{
    public Guid Id { get; set; }
    public Guid FileEntryId { get; set; }
    public string GranteeEmail { get; set; } = "";
    public string GranteeName { get; set; } = "";
    public string Permission { get; set; } = "read";
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public FileEntryEntity FileEntry { get; set; } = null!;
}

public sealed class TransferHistoryEntity
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Direction { get; set; } = "upload"; // upload | download
    public string FileName { get; set; } = "";
    public string FolderPath { get; set; } = "/";
    public string ProviderKey { get; set; } = "local";
    public long TotalBytes { get; set; }
    public long TransferredBytes { get; set; }
    public string Status { get; set; } = "queued"; // queued | in_progress | completed | failed | cancelled | interrupted
    public string FileCategory { get; set; } = "other";
    public long StartedAtMs { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class StorageProviderConfigEntity
{
    public string ProviderKey { get; set; } = "";
    public bool IsEnabled { get; set; }
    public bool IsActive { get; set; }
    public bool EncryptContent { get; set; } = true;
    public string? EndpointUrl { get; set; }
    public string? StorageDirectory { get; set; }
    public long QuotaBytes { get; set; }
    /// <summary>DPAPI-protected provider secret (e.g., bot token).</summary>
    public string? ProtectedCredential { get; set; }
    /// <summary>DPAPI-protected destination reference (e.g., channel/chat ID).</summary>
    public string? ProtectedDestination { get; set; }
    /// <summary>DPAPI-protected Telegram API ID (optional, for Local Bot API / MTProto 2 GB limit).</summary>
    public string? ProtectedApiId { get; set; }
    /// <summary>DPAPI-protected Telegram API Hash (optional, for Local Bot API / MTProto 2 GB limit).</summary>
    public string? ProtectedApiHash { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AppPreferenceEntity
{
    public string Key { get; set; } = "";
    public string JsonValue { get; set; } = "{}";
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AuditEventEntity
{
    public Guid Id { get; set; }
    public Guid? UserId { get; set; }
    public string Category { get; set; } = "";
    public string Action { get; set; } = "";
    public string Summary { get; set; } = "";
    public string? TargetId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
