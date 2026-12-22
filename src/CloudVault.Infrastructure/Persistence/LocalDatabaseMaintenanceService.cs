namespace CloudVault.Infrastructure.Persistence;

using System.Diagnostics;
using CloudVault.Domain.Common;
using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;
using CloudVault.Infrastructure.Configuration;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

public interface ICloudVaultDbContextFactory
{
    CloudVaultDbContext CreateDbContext();
}

public sealed class SqliteDbContextFactory : ICloudVaultDbContextFactory
{
    private readonly string _connectionString;
    private readonly SqlDiagnosticsInterceptor? _cmdInterceptor;
    private readonly SqlTransactionDiagnosticsInterceptor? _txInterceptor;

    public SqliteDbContextFactory(string databasePath, SqlFileLogger? sqlLogger = null)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            ForeignKeys = true,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true,
            DefaultTimeout = 10
        };
        _connectionString = builder.ToString();

        if (sqlLogger is not null)
        {
            _cmdInterceptor = new SqlDiagnosticsInterceptor(sqlLogger);
            _txInterceptor = new SqlTransactionDiagnosticsInterceptor(sqlLogger);
        }
    }

    public CloudVaultDbContext CreateDbContext()
    {
        var builder = new DbContextOptionsBuilder<CloudVaultDbContext>()
            .UseSqlite(_connectionString);

        if (_cmdInterceptor is not null && _txInterceptor is not null)
        {
            builder.AddInterceptors(_cmdInterceptor, _txInterceptor);
        }

        return new CloudVaultDbContext(builder.Options);
    }
}

/// <summary>
/// Handles SQLite WAL configuration, foreign-key enforcement, versioned migrations,
/// integrity checks, WAL-safe Online Backup API backups under SQL/Backups/{Automatic|Manual}/YYYY/MM/,
/// backup verification before committing, safe restore with recovery reports, and retention rotation.
/// </summary>
public sealed class LocalDatabaseMaintenanceService : ILocalDatabaseMaintenance, IAppPreferencesStore
{
    private readonly LocalPaths _paths;
    private readonly ICloudVaultDbContextFactory _dbFactory;
    private readonly SqlFileLogger _sqlLogger;
    private readonly AppFileLogger _appLogger;
    private readonly ILogger<LocalDatabaseMaintenanceService>? _logger;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public string DataRootPath => _paths.DataRootPath;
    public string DatabasePath => _paths.DatabasePath;
    public string BackupDirectory => _paths.SqlBackupsRoot;
    public SqlFileLogger SqlLogger => _sqlLogger;
    public AppFileLogger AppLogger => _appLogger;

    internal static readonly (int Version, string Name, string Sql)[] Migrations =
    [
        (1, "0001_initial_local_schema", """
            CREATE TABLE IF NOT EXISTS local_users (
                Id TEXT PRIMARY KEY,
                Name TEXT NOT NULL,
                EmailNormalized TEXT NOT NULL UNIQUE,
                Email TEXT NOT NULL,
                PasswordHash TEXT NOT NULL,
                RecoveryKeyHash TEXT NULL,
                Role TEXT NOT NULL,
                StorageQuotaBytes INTEGER NOT NULL,
                AppLockEnabled INTEGER NOT NULL DEFAULT 0,
                AutoLockMinutes INTEGER NOT NULL DEFAULT 15,
                CreatedAt TEXT NOT NULL,
                LastLoginAt TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS local_sessions (
                Id TEXT PRIMARY KEY,
                UserId TEXT NOT NULL,
                TokenHash TEXT NOT NULL UNIQUE,
                DeviceName TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                ExpiresAt TEXT NOT NULL,
                RevokedAt TEXT NULL,
                FOREIGN KEY (UserId) REFERENCES local_users(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS folder_entries (
                Id TEXT PRIMARY KEY,
                OwnerId TEXT NOT NULL,
                Path TEXT NOT NULL,
                Name TEXT NOT NULL,
                ParentPath TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                UNIQUE (OwnerId, Path),
                FOREIGN KEY (OwnerId) REFERENCES local_users(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS physical_storage_objects (
                Id TEXT PRIMARY KEY,
                provider_key TEXT NOT NULL,
                sha256_hash TEXT NOT NULL,
                LogicalSizeBytes INTEGER NOT NULL,
                StoredSizeBytes INTEGER NOT NULL,
                IsEncrypted INTEGER NOT NULL DEFAULT 0,
                ProtectedRefJson TEXT NOT NULL,
                reference_count INTEGER NOT NULL CHECK (reference_count >= 0),
                status TEXT NOT NULL,
                LastVerifiedAt TEXT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL,
                UNIQUE (provider_key, sha256_hash)
            );

            CREATE TABLE IF NOT EXISTS file_entries (
                Id TEXT PRIMARY KEY,
                OwnerId TEXT NOT NULL,
                Name TEXT NOT NULL,
                FolderPath TEXT NOT NULL,
                SizeBytes INTEGER NOT NULL,
                MimeType TEXT NOT NULL,
                Sha256Hash TEXT NOT NULL,
                Status TEXT NOT NULL,
                Version INTEGER NOT NULL DEFAULT 1,
                IsFavorite INTEGER NOT NULL DEFAULT 0,
                Visibility TEXT NOT NULL DEFAULT 'private',
                AllowSharing INTEGER NOT NULL DEFAULT 1,
                MaxShareCount INTEGER NOT NULL DEFAULT 25,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL,
                DeletedAt TEXT NULL,
                FOREIGN KEY (OwnerId) REFERENCES local_users(Id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS IX_file_entries_owner_folder_status ON file_entries (OwnerId, FolderPath, Status);
            CREATE INDEX IF NOT EXISTS IX_file_entries_sha256 ON file_entries (Sha256Hash);

            CREATE TABLE IF NOT EXISTS file_object_references (
                Id TEXT PRIMARY KEY,
                FileEntryId TEXT NOT NULL UNIQUE,
                PhysicalStorageObjectId TEXT NOT NULL,
                OwnerId TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                FOREIGN KEY (FileEntryId) REFERENCES file_entries(Id) ON DELETE CASCADE,
                FOREIGN KEY (PhysicalStorageObjectId) REFERENCES physical_storage_objects(Id) ON DELETE RESTRICT
            );
            CREATE INDEX IF NOT EXISTS IX_file_object_refs_phys ON file_object_references (PhysicalStorageObjectId);

            CREATE TABLE IF NOT EXISTS local_share_grants (
                Id TEXT PRIMARY KEY,
                FileEntryId TEXT NOT NULL,
                GranteeEmail TEXT NOT NULL,
                GranteeName TEXT NOT NULL,
                Permission TEXT NOT NULL,
                ExpiresAt TEXT NULL,
                RevokedAt TEXT NULL,
                CreatedAt TEXT NOT NULL,
                FOREIGN KEY (FileEntryId) REFERENCES file_entries(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS transfer_history_entries (
                Id TEXT PRIMARY KEY,
                UserId TEXT NOT NULL,
                Direction TEXT NOT NULL,
                FileName TEXT NOT NULL,
                FolderPath TEXT NOT NULL,
                ProviderKey TEXT NOT NULL,
                TotalBytes INTEGER NOT NULL,
                TransferredBytes INTEGER NOT NULL,
                Status TEXT NOT NULL,
                ErrorMessage TEXT NULL,
                StartedAt TEXT NOT NULL,
                CompletedAt TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_transfer_history_user_started ON transfer_history_entries (UserId, StartedAt);

            CREATE TABLE IF NOT EXISTS storage_provider_configs (
                ProviderKey TEXT PRIMARY KEY,
                IsEnabled INTEGER NOT NULL,
                IsActive INTEGER NOT NULL,
                EncryptContent INTEGER NOT NULL,
                EndpointUrl TEXT NULL,
                StorageDirectory TEXT NULL,
                QuotaBytes INTEGER NOT NULL,
                ProtectedCredential TEXT NULL,
                ProtectedDestination TEXT NULL,
                UpdatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS app_preferences (
                Key TEXT PRIMARY KEY,
                JsonValue TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS audit_events (
                Id TEXT PRIMARY KEY,
                UserId TEXT NULL,
                Category TEXT NOT NULL,
                Action TEXT NOT NULL,
                Summary TEXT NOT NULL,
                TargetId TEXT NULL,
                CreatedAt TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_audit_events_created ON audit_events (CreatedAt);
            """),
        (2, "0002_seed_default_providers", """
            INSERT OR IGNORE INTO storage_provider_configs
                (ProviderKey, IsEnabled, IsActive, EncryptContent, EndpointUrl, StorageDirectory, QuotaBytes, UpdatedAt)
            VALUES
                ('local', 1, 1, 0, NULL, NULL, 53687091200, strftime('%Y-%m-%dT%H:%M:%fZ', 'now'));

            INSERT OR IGNORE INTO storage_provider_configs
                (ProviderKey, IsEnabled, IsActive, EncryptContent, EndpointUrl, StorageDirectory, QuotaBytes, UpdatedAt)
            VALUES
                ('remote_relay', 0, 0, 1, 'https://api.telegram.org', NULL, 0, strftime('%Y-%m-%dT%H:%M:%fZ', 'now'));
            """),
        (3, "0003_add_remote_api_credentials", """
            ALTER TABLE storage_provider_configs ADD COLUMN ProtectedApiId TEXT NULL;
            ALTER TABLE storage_provider_configs ADD COLUMN ProtectedApiHash TEXT NULL;
            """),
        (4, "0004_unlimited_default_quota", """
            UPDATE local_users SET StorageQuotaBytes = 0 WHERE StorageQuotaBytes = 53687091200;
            UPDATE storage_provider_configs SET QuotaBytes = 0 WHERE QuotaBytes = 53687091200;
            """),
        (5, "0005_remove_local_storage_provider", """
            DELETE FROM storage_provider_configs WHERE ProviderKey = 'local';
            INSERT OR IGNORE INTO storage_provider_configs
                (ProviderKey, IsEnabled, IsActive, EncryptContent, EndpointUrl, StorageDirectory, QuotaBytes, UpdatedAt)
            VALUES
                ('remote_relay', 0, 1, 1, 'https://api.telegram.org', NULL, 0, strftime('%Y-%m-%dT%H:%M:%fZ', 'now'));
            UPDATE storage_provider_configs SET IsActive = 1 WHERE ProviderKey = 'remote_relay';
            """),
        (6, "0006_transfer_history_keyset_index", """
            ALTER TABLE transfer_history_entries ADD COLUMN FileCategory TEXT NOT NULL DEFAULT 'other';
            ALTER TABLE transfer_history_entries ADD COLUMN StartedAtMs INTEGER NOT NULL DEFAULT 0;
            CREATE INDEX IF NOT EXISTS IX_transfer_hist_seek_all ON transfer_history_entries (UserId, StartedAtMs DESC, Id DESC);
            CREATE INDEX IF NOT EXISTS IX_transfer_hist_seek_dir ON transfer_history_entries (UserId, Direction, StartedAtMs DESC, Id DESC);
            CREATE INDEX IF NOT EXISTS IX_transfer_hist_seek_dir_cat ON transfer_history_entries (UserId, Direction, FileCategory, StartedAtMs DESC, Id DESC);
            CREATE INDEX IF NOT EXISTS IX_transfer_hist_seek_cat ON transfer_history_entries (UserId, FileCategory, StartedAtMs DESC, Id DESC);
            """)
    ];

    public LocalDatabaseMaintenanceService(
        LocalPaths paths,
        ICloudVaultDbContextFactory dbFactory,
        SqlFileLogger? sqlLogger = null,
        AppFileLogger? appLogger = null,
        ILogger<LocalDatabaseMaintenanceService>? logger = null)
    {
        _paths = paths;
        _dbFactory = dbFactory;
        _sqlLogger = sqlLogger ?? new SqlFileLogger(paths);
        _appLogger = appLogger ?? new AppFileLogger(paths);
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var initSw = Stopwatch.StartNew();
        await _writeGate.WaitAsync(ct);
        try
        {
            _paths.EnsureDirectories();
            await using var db = _dbFactory.CreateDbContext();
            await db.Database.OpenConnectionAsync(ct);
            try
            {
                await using (var pragmaCmd = db.Database.GetDbConnection().CreateCommand())
                {
                    pragmaCmd.CommandText = "PRAGMA journal_mode = WAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
                    await pragmaCmd.ExecuteNonQueryAsync(ct);
                }

                await using (var migTableCmd = db.Database.GetDbConnection().CreateCommand())
                {
                    migTableCmd.CommandText = """
                        CREATE TABLE IF NOT EXISTS schema_migrations (
                            Version INTEGER PRIMARY KEY,
                            Name TEXT NOT NULL,
                            AppliedAt TEXT NOT NULL
                        );
                        """;
                    await migTableCmd.ExecuteNonQueryAsync(ct);
                }

                var applied = new HashSet<int>();
                await using (var readCmd = db.Database.GetDbConnection().CreateCommand())
                {
                    readCmd.CommandText = "SELECT Version FROM schema_migrations;";
                    await using var reader = await readCmd.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                        applied.Add(reader.GetInt32(0));
                    }
                }

                foreach (var (version, name, sql) in Migrations.OrderBy(m => m.Version))
                {
                    if (applied.Contains(version)) continue;

                    var migSw = Stopwatch.StartNew();
                    await using var tx = await db.Database.BeginTransactionAsync(ct);
                    try
                    {
                        await db.Database.ExecuteSqlRawAsync(sql, ct);
                        await db.Database.ExecuteSqlInterpolatedAsync(
                            $"INSERT INTO schema_migrations (Version, Name, AppliedAt) VALUES ({version}, {name}, {DateTimeOffset.UtcNow.ToString("O")});",
                            ct);
                        await tx.CommitAsync(ct);
                        migSw.Stop();
                        _sqlLogger.RecordEvent(SqlLogCategory.Migrations, $"MIGRATION_APPLIED v{version} ({name})", migSw.ElapsedMilliseconds, true);
                        _logger?.LogInformation("Applied SQLite migration {Version} ({Name}).", version, name);
                    }
                    catch (Exception ex)
                    {
                        migSw.Stop();
                        await tx.RollbackAsync(CancellationToken.None);
                        _sqlLogger.RecordEvent(SqlLogCategory.Migrations, $"MIGRATION_FAILED v{version} ({name})", migSw.ElapsedMilliseconds, false, exception: ex);
                        _sqlLogger.RecordEvent(SqlLogCategory.Errors, $"MIGRATION_FAILED v{version} ({name})", migSw.ElapsedMilliseconds, false, exception: ex);
                        throw;
                    }
                }

                // Backfill Keyset Seek columns for legacy rows.
                var legacyTransfers = await db.TransferHistory.Where(t => t.StartedAtMs == 0).ToListAsync(ct);
                if (legacyTransfers.Count > 0)
                {
                    foreach (var lt in legacyTransfers)
                    {
                        lt.StartedAtMs = lt.StartedAt.ToUnixTimeMilliseconds();
                        lt.FileCategory = FileCategoryClassifier.Classify(lt.FileName);
                    }
                    await db.SaveChangesAsync(ct);
                }

                // Mark leftover in-progress transfers as interrupted after crash/restart.
                var stale = await db.TransferHistory
                    .Where(t => t.Status == "in_progress" || t.Status == "queued")
                    .ToListAsync(ct);
                if (stale.Count > 0)
                {
                    foreach (var t in stale)
                    {
                        t.Status = "interrupted";
                        t.ErrorMessage ??= "Application closed before transfer completed.";
                        t.CompletedAt ??= DateTimeOffset.UtcNow;
                    }
                    await db.SaveChangesAsync(ct);
                }
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }

            initSw.Stop();
            _sqlLogger.RecordEvent(SqlLogCategory.Performance, $"DB_INIT complete (WAL=ON, FK=ON, migrations={Migrations.Length})", initSw.ElapsedMilliseconds, true);
            _appLogger.Write("INFO", "Database", "Database initialized successfully.");

            // Create daily automatic backup if none exists today under SQL/Backups/Automatic/
            var existingToday = ListCategorizedBackups()
                .Any(b => b.Kind == SqlBackupKind.Automatic && b.CreatedAt.LocalDateTime.Date == DateTime.Today);
            if (!existingToday && File.Exists(_paths.DatabasePath))
            {
                await CreateBackupInternalAsync("auto_daily", SqlBackupKind.Automatic, ct);
            }

            // Apply configured retention cleanup
            _sqlLogger.CleanupExpiredLogs();
            _appLogger.CleanupExpiredLogs();
        }
        catch (Exception ex)
        {
            initSw.Stop();
            _sqlLogger.RecordEvent(SqlLogCategory.Errors, "DB_INIT failed", initSw.ElapsedMilliseconds, false, exception: ex);
            _appLogger.Write("ERROR", "Database", "Database initialization failed.", ex);
            throw;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<Result<string>> CheckDatabaseIntegrityAsync(CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await using var db = _dbFactory.CreateDbContext();
            await db.Database.OpenConnectionAsync(ct);
            try
            {
                await using var cmd = db.Database.GetDbConnection().CreateCommand();
                cmd.CommandText = "PRAGMA integrity_check;";
                var result = Convert.ToString(await cmd.ExecuteScalarAsync(ct)) ?? "unknown";
                sw.Stop();
                var ok = string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase);

                _sqlLogger.RecordEvent(ok ? SqlLogCategory.Performance : SqlLogCategory.Errors,
                    $"INTEGRITY_CHECK result={result}", sw.ElapsedMilliseconds, ok);

                WriteReport("Integrity", $"integrity_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}.json", new
                {
                    checkedAt = DateTimeOffset.UtcNow,
                    result,
                    ok,
                    durationMs = sw.ElapsedMilliseconds,
                    databaseSizeBytes = File.Exists(_paths.DatabasePath) ? new FileInfo(_paths.DatabasePath).Length : 0L,
                    walSizeBytes = File.Exists(_paths.DatabasePath + "-wal") ? new FileInfo(_paths.DatabasePath + "-wal").Length : 0L
                });

                return ok
                    ? Result<string>.Success("ok")
                    : Result<string>.Failure(ErrorKind.Integrity, $"SQLite integrity check reported: {result}");
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            _sqlLogger.RecordEvent(SqlLogCategory.Errors, "INTEGRITY_CHECK exception", sw.ElapsedMilliseconds, false, exception: ex);
            return Result<string>.Failure(ErrorKind.Storage, $"Integrity check failed: {ex.Message}");
        }
    }

    public async Task<Result<DatabaseBackupInfo>> CreateBackupAsync(string? reason = null, CancellationToken ct = default)
    {
        var r = reason ?? "manual";
        var kind = r.StartsWith("auto", StringComparison.OrdinalIgnoreCase) || r.StartsWith("pre_restore", StringComparison.OrdinalIgnoreCase)
            ? SqlBackupKind.Automatic
            : SqlBackupKind.Manual;

        await _writeGate.WaitAsync(ct);
        try
        {
            return await CreateBackupInternalAsync(r, kind, ct);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task<Result<DatabaseBackupInfo>> CreateBackupInternalAsync(string reason, SqlBackupKind kind, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        string? tempPath = null;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var targetDir = _paths.GetSqlBackupDirectory(kind == SqlBackupKind.Automatic, now);
            Directory.CreateDirectory(targetDir);

            var safeReason = new string(reason.Where(c => char.IsLetterOrDigit(c) || c is '_' or '-').ToArray());
            if (string.IsNullOrWhiteSpace(safeReason)) safeReason = kind == SqlBackupKind.Automatic ? "auto" : "manual";

            var fileName = $"cloudvault_{now:yyyyMMdd_HHmmss_fff}_{safeReason}.db";
            var dest = Path.Combine(targetDir, fileName);
            tempPath = dest + ".tmp";

            // Use SQLite's supported Online Backup API for WAL-consistent snapshots (never blind file copy!)
            var srcConnStr = new SqliteConnectionStringBuilder
            {
                DataSource = _paths.DatabasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();
            var dstConnStr = new SqliteConnectionStringBuilder
            {
                DataSource = tempPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString();

            await using (var srcConn = new SqliteConnection(srcConnStr))
            await using (var dstConn = new SqliteConnection(dstConnStr))
            {
                await srcConn.OpenAsync(ct);
                await dstConn.OpenAsync(ct);
                srcConn.BackupDatabase(dstConn);

                // Ensure the backup snapshot is a single self-contained portable file (no stray -wal/-shm sidecars)
                await using var modeCmd = dstConn.CreateCommand();
                modeCmd.CommandText = "PRAGMA journal_mode = DELETE;";
                await modeCmd.ExecuteNonQueryAsync(ct);
            }

            // Verify backup integrity BEFORE committing to final destination
            var verifyRes = await VerifyBackupFileAsync(tempPath, ct);
            if (!verifyRes.IsSuccess)
            {
                CleanupTempBackupFiles(tempPath);
                sw.Stop();
                _sqlLogger.RecordEvent(SqlLogCategory.Errors, $"BACKUP_VERIFY_FAILED ({kind}/{safeReason}): {verifyRes.Error?.Message}", sw.ElapsedMilliseconds, false);
                return Result<DatabaseBackupInfo>.Failure(ErrorKind.Integrity, verifyRes.Error?.Message ?? "Backup verification failed.");
            }

            // Atomic move — never overwrites last known valid backup
            File.Move(tempPath, dest, overwrite: false);
            CleanupTempBackupFiles(tempPath);
            tempPath = null;

            ApplyBackupRetention(kind);

            var fi = new FileInfo(dest);
            sw.Stop();
            _sqlLogger.RecordEvent(SqlLogCategory.Performance, $"BACKUP_CREATED kind={kind} file={fileName} bytes={fi.Length} verified=ok", sw.ElapsedMilliseconds, true);
            _appLogger.Write("INFO", "Backup", $"Created verified {kind} SQLite backup {fileName} ({fi.Length} bytes).");
            _logger?.LogInformation("Created verified {Kind} SQLite backup {BackupFile} ({Bytes} bytes).", kind, fileName, fi.Length);

            return Result<DatabaseBackupInfo>.Success(new DatabaseBackupInfo(fileName, dest, fi.Length, fi.CreationTimeUtc));
        }
        catch (Exception ex)
        {
            sw.Stop();
            if (tempPath is not null)
            {
                CleanupTempBackupFiles(tempPath);
            }
            _sqlLogger.RecordEvent(SqlLogCategory.Errors, $"BACKUP_FAILED kind={kind}", sw.ElapsedMilliseconds, false, exception: ex);
            _appLogger.Write("ERROR", "Backup", $"Backup failed ({kind}).", ex);
            _logger?.LogError(ex, "Failed to create SQLite backup.");
            return Result<DatabaseBackupInfo>.Failure(ErrorKind.Storage, $"Backup failed: {ex.Message}");
        }
    }

    public static async Task<Result> VerifyBackupFileAsync(string backupPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(backupPath) || !File.Exists(backupPath))
            return Result.Failure(ErrorKind.NotFound, "Backup file does not exist.");

        var testConnStr = new SqliteConnectionStringBuilder
        {
            DataSource = backupPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        try
        {
            await using var testConn = new SqliteConnection(testConnStr);
            await testConn.OpenAsync(ct);
            await using var cmd = testConn.CreateCommand();
            cmd.CommandText = "PRAGMA integrity_check;";
            var status = Convert.ToString(await cmd.ExecuteScalarAsync(ct));
            return string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase)
                ? Result.Success()
                : Result.Failure(ErrorKind.Integrity, $"Backup integrity check returned: {status}");
        }
        catch (SqliteException ex)
        {
            return Result.Failure(ErrorKind.Integrity, $"Backup file is not a valid SQLite database: {ex.Message}");
        }
    }

    public IReadOnlyList<DatabaseBackupInfo> ListBackups()
        => ListCategorizedBackups()
            .Select(b => new DatabaseBackupInfo(b.FileName, b.FullPath, b.SizeBytes, b.CreatedAt))
            .ToList();

    public IReadOnlyList<SqlBackupEntryInfo> ListCategorizedBackups()
    {
        var results = new List<SqlBackupEntryInfo>();

        void Scan(string root, SqlBackupKind kind)
        {
            if (!Directory.Exists(root)) return;
            foreach (var file in Directory.GetFiles(root, "cloudvault_*.db", SearchOption.AllDirectories))
            {
                var fi = new FileInfo(file);
                results.Add(new SqlBackupEntryInfo(fi.Name, fi.FullName, fi.Length, fi.CreationTimeUtc, kind, IsVerified: true));
            }
        }

        Scan(_paths.SqlBackupsAutomaticRoot, SqlBackupKind.Automatic);
        Scan(_paths.SqlBackupsManualRoot, SqlBackupKind.Manual);

        // Read-only compatibility for legacy pre-SQL/ backups folder
        var legacyDir = Path.Combine(_paths.DataRootPath, "backups");
        if (Directory.Exists(legacyDir))
        {
            foreach (var file in Directory.GetFiles(legacyDir, "cloudvault_*.db"))
            {
                var fi = new FileInfo(file);
                var kind = fi.Name.Contains("auto", StringComparison.OrdinalIgnoreCase) ? SqlBackupKind.Automatic : SqlBackupKind.Manual;
                results.Add(new SqlBackupEntryInfo(fi.Name, fi.FullName, fi.Length, fi.CreationTimeUtc, kind, IsVerified: false));
            }
        }

        return results.OrderByDescending(b => b.CreatedAt).ToList();
    }

    public int ApplyBackupRetention(SqlBackupKind? kindFilter = null)
    {
        var opts = _sqlLogger.Options;
        var deleted = 0;

        void Trim(SqlBackupKind kind, int keep)
        {
            var root = kind == SqlBackupKind.Automatic ? _paths.SqlBackupsAutomaticRoot : _paths.SqlBackupsManualRoot;
            if (!Directory.Exists(root)) return;
            var files = Directory.GetFiles(root, "cloudvault_*.db", SearchOption.AllDirectories)
                .Select(p => new FileInfo(p))
                .OrderByDescending(f => f.CreationTimeUtc)
                .ToList();

            foreach (var old in files.Skip(Math.Max(1, keep)))
            {
                try
                {
                    File.Delete(old.FullName);
                    deleted++;
                }
                catch { }
            }
        }

        if (kindFilter is null or SqlBackupKind.Automatic) Trim(SqlBackupKind.Automatic, opts.AutoBackupRetentionCount);
        if (kindFilter is null or SqlBackupKind.Manual) Trim(SqlBackupKind.Manual, opts.ManualBackupRetentionCount);
        return deleted;
    }

    public async Task<Result> RestoreBackupAsync(string backupFullPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(backupFullPath) || !File.Exists(backupFullPath))
            return Result.Failure(ErrorKind.NotFound, "Selected backup file does not exist.");

        var sw = Stopwatch.StartNew();
        await _writeGate.WaitAsync(ct);
        try
        {
            // Verify backup integrity before touching the live DB
            var verify = await VerifyBackupFileAsync(backupFullPath, ct);
            if (!verify.IsSuccess)
            {
                sw.Stop();
                _sqlLogger.RecordEvent(SqlLogCategory.Errors, $"RESTORE_REJECTED invalid backup: {Path.GetFileName(backupFullPath)}", sw.ElapsedMilliseconds, false);
                return Result.Failure(ErrorKind.Integrity, "Backup file failed SQLite integrity check and was not restored.");
            }

            string? preRestoreFile = null;
            if (File.Exists(_paths.DatabasePath))
            {
                var pre = await CreateBackupInternalAsync("pre_restore", SqlBackupKind.Automatic, ct);
                preRestoreFile = pre.IsSuccess ? pre.Value?.FileName : null;
            }

            SqliteConnection.ClearAllPools();

            // Use SQLite Online Backup API to restore cleanly into the active DB file
            var srcConnStr = new SqliteConnectionStringBuilder { DataSource = backupFullPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
            var dstConnStr = new SqliteConnectionStringBuilder { DataSource = _paths.DatabasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
            await using (var srcConn = new SqliteConnection(srcConnStr))
            await using (var dstConn = new SqliteConnection(dstConnStr))
            {
                await srcConn.OpenAsync(ct);
                await dstConn.OpenAsync(ct);
                srcConn.BackupDatabase(dstConn);
            }

            // Verify restored live DB
            var liveVerify = await VerifyBackupFileAsync(_paths.DatabasePath, ct);
            sw.Stop();

            WriteReport("Diagnostics", $"recovery_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}.json", new
            {
                restoredAt = DateTimeOffset.UtcNow,
                sourceBackup = Path.GetFileName(backupFullPath),
                preRestoreBackup = preRestoreFile,
                postRestoreVerified = liveVerify.IsSuccess,
                durationMs = sw.ElapsedMilliseconds
            });

            if (!liveVerify.IsSuccess)
            {
                _sqlLogger.RecordEvent(SqlLogCategory.Errors, "RESTORE_POST_VERIFY_FAILED", sw.ElapsedMilliseconds, false);
                return Result.Failure(ErrorKind.Integrity, "Restored database failed post-restore integrity verification.");
            }

            _sqlLogger.RecordEvent(SqlLogCategory.Performance, $"RESTORE_OK source={Path.GetFileName(backupFullPath)} preRestore={preRestoreFile ?? "none"}", sw.ElapsedMilliseconds, true);
            _appLogger.Write("WARN", "Database", $"Restored SQLite database from {Path.GetFileName(backupFullPath)}.");
            _logger?.LogWarning("Restored SQLite database from {BackupPath}.", backupFullPath);
            return Result.Success();
        }
        catch (Exception ex)
        {
            sw.Stop();
            _sqlLogger.RecordEvent(SqlLogCategory.Errors, "RESTORE_FAILED", sw.ElapsedMilliseconds, false, exception: ex);
            _appLogger.Write("ERROR", "Database", "Database restore failed.", ex);
            _logger?.LogError(ex, "Database restore failed.");
            return Result.Failure(ErrorKind.Storage, $"Restore failed: {ex.Message}");
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<string?> LoadJsonAsync(string key, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var item = await db.Preferences.AsNoTracking().FirstOrDefaultAsync(x => x.Key == key, ct);
        return item?.JsonValue;
    }

    public async Task SaveJsonAsync(string key, string json, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var existing = await db.Preferences.FirstOrDefaultAsync(x => x.Key == key, ct);
        if (existing is null)
        {
            db.Preferences.Add(new AppPreferenceEntity { Key = key, JsonValue = json, UpdatedAt = DateTimeOffset.UtcNow });
        }
        else
        {
            existing.JsonValue = json;
            existing.UpdatedAt = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync(ct);
    }

    private static void CleanupTempBackupFiles(string tempPath)
    {
        foreach (var candidate in new[] { tempPath, tempPath + "-wal", tempPath + "-shm" })
        {
            try { if (File.Exists(candidate)) File.Delete(candidate); } catch { }
        }
    }

    private void WriteReport(string category, string fileName, object payload)
    {
        try
        {
            var dir = _paths.GetSqlReportsDirectory(category);
            Directory.CreateDirectory(dir);
            var json = System.Text.Json.JsonSerializer.Serialize(payload, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(dir, fileName), json);
        }
        catch { }
    }
}
