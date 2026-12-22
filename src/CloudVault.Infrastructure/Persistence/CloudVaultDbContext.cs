namespace CloudVault.Infrastructure.Persistence;

using Microsoft.EntityFrameworkCore;

public sealed class CloudVaultDbContext : DbContext
{
    public DbSet<LocalUserEntity> LocalUsers => Set<LocalUserEntity>();
    public DbSet<LocalSessionEntity> LocalSessions => Set<LocalSessionEntity>();
    public DbSet<FolderEntryEntity> Folders => Set<FolderEntryEntity>();
    public DbSet<PhysicalStorageObjectEntity> PhysicalObjects => Set<PhysicalStorageObjectEntity>();
    public DbSet<FileEntryEntity> Files => Set<FileEntryEntity>();
    public DbSet<FileObjectReferenceEntity> FileObjectReferences => Set<FileObjectReferenceEntity>();
    public DbSet<LocalShareGrantEntity> Shares => Set<LocalShareGrantEntity>();
    public DbSet<TransferHistoryEntity> TransferHistory => Set<TransferHistoryEntity>();
    public DbSet<StorageProviderConfigEntity> StorageProviderConfigs => Set<StorageProviderConfigEntity>();
    public DbSet<AppPreferenceEntity> Preferences => Set<AppPreferenceEntity>();
    public DbSet<AuditEventEntity> AuditEvents => Set<AuditEventEntity>();

    public CloudVaultDbContext(DbContextOptions<CloudVaultDbContext> options) : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<LocalUserEntity>(e =>
        {
            e.ToTable("local_users");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.EmailNormalized).IsUnique();
            e.Property(x => x.Name).HasMaxLength(160).IsRequired();
            e.Property(x => x.Email).HasMaxLength(256).IsRequired();
            e.Property(x => x.EmailNormalized).HasMaxLength(256).IsRequired();
            e.Property(x => x.PasswordHash).HasMaxLength(512).IsRequired();
            e.Property(x => x.RecoveryKeyHash).HasMaxLength(512);
            e.Property(x => x.Role).HasMaxLength(32).IsRequired();
        });

        b.Entity<LocalSessionEntity>(e =>
        {
            e.ToTable("local_sessions");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasOne(x => x.User).WithMany(u => u.Sessions).HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<FolderEntryEntity>(e =>
        {
            e.ToTable("folder_entries");
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.OwnerId, x.Path }).IsUnique();
            e.HasOne(x => x.Owner).WithMany(u => u.Folders).HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<PhysicalStorageObjectEntity>(e =>
        {
            e.ToTable("physical_storage_objects", t => t.HasCheckConstraint("CK_physical_refcount_nonneg", "reference_count >= 0"));
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ProviderKey, x.Sha256Hash }).IsUnique();
            e.Property(x => x.ProviderKey).HasColumnName("provider_key").HasMaxLength(64).IsRequired();
            e.Property(x => x.Sha256Hash).HasColumnName("sha256_hash").HasMaxLength(64).IsRequired();
            e.Property(x => x.ReferenceCount).HasColumnName("reference_count");
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(32).IsRequired();
        });

        b.Entity<FileEntryEntity>(e =>
        {
            e.ToTable("file_entries");
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.OwnerId, x.FolderPath, x.Status });
            e.HasIndex(x => x.Sha256Hash);
            e.HasOne(x => x.Owner).WithMany(u => u.Files).HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<FileObjectReferenceEntity>(e =>
        {
            e.ToTable("file_object_references");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.FileEntryId).IsUnique();
            e.HasIndex(x => x.PhysicalStorageObjectId);
            e.HasOne(x => x.FileEntry).WithOne(f => f.ObjectReference).HasForeignKey<FileObjectReferenceEntity>(x => x.FileEntryId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.PhysicalObject).WithMany(p => p.References).HasForeignKey(x => x.PhysicalStorageObjectId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<LocalShareGrantEntity>(e =>
        {
            e.ToTable("local_share_grants");
            e.HasKey(x => x.Id);
            e.HasOne(x => x.FileEntry).WithMany(f => f.Shares).HasForeignKey(x => x.FileEntryId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<TransferHistoryEntity>(e =>
        {
            e.ToTable("transfer_history_entries");
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.UserId, x.StartedAt });
        });

        b.Entity<StorageProviderConfigEntity>(e =>
        {
            e.ToTable("storage_provider_configs");
            e.HasKey(x => x.ProviderKey);
        });

        b.Entity<AppPreferenceEntity>(e =>
        {
            e.ToTable("app_preferences");
            e.HasKey(x => x.Key);
        });

        b.Entity<AuditEventEntity>(e =>
        {
            e.ToTable("audit_events");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.CreatedAt);
        });
    }
}
