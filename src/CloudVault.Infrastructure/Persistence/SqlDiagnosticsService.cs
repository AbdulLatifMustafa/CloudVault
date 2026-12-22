namespace CloudVault.Infrastructure.Persistence;

using System.Globalization;
using System.Text;
using System.Text.Json;
using CloudVault.Domain.Common;
using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;
using CloudVault.Infrastructure.Configuration;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Centralized read-only SQL diagnostics, script catalog organization, safe schema export,
/// diagnostic/performance report generation, and retention cleanup service.
/// Never executes arbitrary SQL scripts from disk or UI.
/// </summary>
public sealed class SqlDiagnosticsService : ISqlDiagnosticsService
{
    private readonly LocalPaths _paths;
    private readonly ICloudVaultDbContextFactory _dbFactory;
    private readonly LocalDatabaseMaintenanceService _maintenance;
    private readonly SqlFileLogger _sqlLogger;
    private readonly AppFileLogger _appLogger;

    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    public SqlDiagnosticsService(
        LocalPaths paths,
        ICloudVaultDbContextFactory dbFactory,
        LocalDatabaseMaintenanceService maintenance,
        SqlFileLogger sqlLogger,
        AppFileLogger appLogger)
    {
        _paths = paths;
        _dbFactory = dbFactory;
        _maintenance = maintenance;
        _sqlLogger = sqlLogger;
        _appLogger = appLogger;
    }

    public string SqlRootPath => _paths.SqlRootPath;
    public string AppLogsRootPath => _paths.LogsDirectory;
    public SqlDiagnosticOptions Options => _sqlLogger.Options;

    public void UpdateOptions(SqlDiagnosticOptions options)
    {
        _sqlLogger.UpdateOptions(options);
        _appLogger.SetRetentionDays(options.LogRetentionDays);
    }

    public void RecordEvent(
        SqlLogCategory category,
        string description,
        long durationMs = 0,
        bool succeeded = true,
        string? operationId = null,
        Exception? exception = null)
        => _sqlLogger.RecordEvent(category, description, durationMs, succeeded, operationId, exception);

    public IReadOnlyList<string> ListLogFiles(SqlLogCategory category)
        => _sqlLogger.ListLogFiles(category);

    public IReadOnlyList<string> ReadLogLines(SqlLogCategory category, int maxLines = 200)
        => _sqlLogger.ReadLogLines(category, maxLines);

    public async Task<IReadOnlyList<SqlMigrationRecord>> GetMigrationHistoryAsync(CancellationToken ct = default)
    {
        var list = new List<SqlMigrationRecord>();
        await using var db = _dbFactory.CreateDbContext();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = "SELECT Version, Name, AppliedAt FROM schema_migrations ORDER BY Version ASC;";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var raw = reader.GetString(2);
                var ts = DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
                    ? dto
                    : DateTimeOffset.MinValue;
                list.Add(new SqlMigrationRecord(reader.GetInt32(0), reader.GetString(1), ts));
            }
        }
        catch
        {
            // Return empty list if database hasn't initialized yet.
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
        return list;
    }

    public IReadOnlyList<SqlBackupEntryInfo> ListCategorizedBackups()
        => _maintenance.ListCategorizedBackups();

    public SqlPerformanceSnapshot GetPerformanceSnapshot()
        => _sqlLogger.GetPerformanceSnapshot();

    public async Task<Result<string>> ExportDiagnosticReportAsync(CancellationToken ct = default)
    {
        try
        {
            var dir = _paths.GetSqlReportsDirectory("Diagnostics");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"diagnostics_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}.json");

            var migrations = await GetMigrationHistoryAsync(ct);
            var backups = ListCategorizedBackups().Select(b => new
            {
                b.FileName,
                b.KindLabel,
                b.SizeBytes,
                b.CreatedAt,
                b.IsVerified
            });
            var payload = new
            {
                generatedAt = DateTimeOffset.UtcNow,
                sqlRootPath = _paths.SqlRootPath,
                appLogsRootPath = _paths.LogsDirectory,
                performance = GetPerformanceSnapshot(),
                migrations,
                backups,
                recentErrors = ReadLogLines(SqlLogCategory.Errors, 50)
            };

            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(payload, PrettyJson), Encoding.UTF8, ct);
            _appLogger.Write("INFO", "Diagnostics", $"Exported diagnostic report: {Path.GetFileName(path)}");
            return Result<string>.Success(path);
        }
        catch (Exception ex)
        {
            return Result<string>.Failure(ErrorKind.Storage, $"Could not export diagnostic report: {ex.Message}");
        }
    }

    public async Task<Result<string>> ExportPerformanceReportAsync(CancellationToken ct = default)
    {
        try
        {
            var dir = _paths.GetSqlReportsDirectory("Performance");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"performance_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}.json");
            var payload = new
            {
                generatedAt = DateTimeOffset.UtcNow,
                snapshot = GetPerformanceSnapshot(),
                recentSlowQueries = ReadLogLines(SqlLogCategory.Performance, 100)
            };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(payload, PrettyJson), Encoding.UTF8, ct);
            return Result<string>.Success(path);
        }
        catch (Exception ex)
        {
            return Result<string>.Failure(ErrorKind.Storage, $"Could not export performance report: {ex.Message}");
        }
    }

    /// <summary>
    /// Exports ONLY schema and index DDL (zero user rows, zero secrets) to SQL/Exports/SQL/.
    /// </summary>
    public async Task<Result<string>> ExportSafeSchemaScriptAsync(CancellationToken ct = default)
    {
        try
        {
            var dir = _paths.GetSqlExportsDirectory("SQL");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"schema_only_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}.sql");

            var sb = new StringBuilder();
            sb.AppendLine("-- CloudVault Safe Schema Export (DDL only — zero private rows or secrets)");
            sb.AppendLine($"-- Exported UTC: {DateTimeOffset.UtcNow:O}");
            sb.AppendLine();

            await using var db = _dbFactory.CreateDbContext();
            await db.Database.OpenConnectionAsync(ct);
            try
            {
                await using var cmd = db.Database.GetDbConnection().CreateCommand();
                cmd.CommandText = """
                    SELECT type, name, sql
                    FROM sqlite_master
                    WHERE sql IS NOT NULL AND name NOT LIKE 'sqlite_%'
                    ORDER BY CASE type WHEN 'table' THEN 0 WHEN 'index' THEN 1 ELSE 2 END, name;
                    """;
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    sb.AppendLine($"-- {reader.GetString(0).ToUpperInvariant()}: {reader.GetString(1)}");
                    sb.AppendLine(reader.GetString(2).TrimEnd(';') + ";");
                    sb.AppendLine();
                }
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }

            await File.WriteAllTextAsync(path, sb.ToString(), Encoding.UTF8, ct);
            return Result<string>.Success(path);
        }
        catch (Exception ex)
        {
            return Result<string>.Failure(ErrorKind.Storage, $"Could not export safe schema SQL: {ex.Message}");
        }
    }

    /// <summary>
    /// Materializes organized reference SQL scripts under SQL/Scripts/{Migrations,Schema,Indexes,Maintenance,Recovery}/.
    /// Scripts are documentation/reference artifacts and are NEVER executed automatically from disk.
    /// </summary>
    public async Task<Result<int>> ExportOrganizedScriptsAsync(CancellationToken ct = default)
    {
        try
        {
            var count = 0;

            var migDir = _paths.GetSqlScriptsDirectory("Migrations");
            Directory.CreateDirectory(migDir);
            foreach (var (version, name, sql) in LocalDatabaseMaintenanceService.Migrations.OrderBy(m => m.Version))
            {
                var p = Path.Combine(migDir, $"{version:D4}_{name}.sql");
                await File.WriteAllTextAsync(p, $"-- Reference Migration v{version}: {name}\n-- NOT auto-executed from disk.\n\n{sql.Trim()}\n", Encoding.UTF8, ct);
                count++;
            }

            var schemaRes = await ExportSafeSchemaScriptAsync(ct);
            if (schemaRes.IsSuccess && schemaRes.Value is not null)
            {
                var schemaDir = _paths.GetSqlScriptsDirectory("Schema");
                Directory.CreateDirectory(schemaDir);
                File.Copy(schemaRes.Value, Path.Combine(schemaDir, "current_schema.sql"), overwrite: true);
                count++;
            }

            var idxDir = _paths.GetSqlScriptsDirectory("Indexes");
            Directory.CreateDirectory(idxDir);
            await File.WriteAllTextAsync(Path.Combine(idxDir, "keyset_indexes.sql"), """
                -- Keyset (Seek) Pagination Composite Indexes (Reference Only)
                CREATE INDEX IF NOT EXISTS IX_transfer_hist_seek_all ON transfer_history_entries (UserId, StartedAtMs DESC, Id DESC);
                CREATE INDEX IF NOT EXISTS IX_transfer_hist_seek_dir ON transfer_history_entries (UserId, Direction, StartedAtMs DESC, Id DESC);
                CREATE INDEX IF NOT EXISTS IX_transfer_hist_seek_dir_cat ON transfer_history_entries (UserId, Direction, FileCategory, StartedAtMs DESC, Id DESC);
                CREATE INDEX IF NOT EXISTS IX_transfer_hist_seek_cat ON transfer_history_entries (UserId, FileCategory, StartedAtMs DESC, Id DESC);
                """, Encoding.UTF8, ct);
            count++;

            var maintDir = _paths.GetSqlScriptsDirectory("Maintenance");
            Directory.CreateDirectory(maintDir);
            await File.WriteAllTextAsync(Path.Combine(maintDir, "integrity_and_analyze.sql"), """
                -- Safe Maintenance Reference Queries
                PRAGMA integrity_check;
                PRAGMA foreign_key_check;
                ANALYZE;
                """, Encoding.UTF8, ct);
            count++;

            var recDir = _paths.GetSqlScriptsDirectory("Recovery");
            Directory.CreateDirectory(recDir);
            await File.WriteAllTextAsync(Path.Combine(recDir, "wal_checkpoint_reference.sql"), """
                -- WAL Checkpoint Reference (use the app's Backup/Restore workflow rather than raw file copy)
                PRAGMA wal_checkpoint(TRUNCATE);
                PRAGMA integrity_check;
                """, Encoding.UTF8, ct);
            count++;

            return Result<int>.Success(count);
        }
        catch (Exception ex)
        {
            return Result<int>.Failure(ErrorKind.Storage, $"Could not export SQL scripts: {ex.Message}");
        }
    }

    public int ApplyRetentionCleanup()
    {
        var removed = 0;
        removed += _sqlLogger.CleanupExpiredLogs();
        removed += _appLogger.CleanupExpiredLogs();
        removed += _maintenance.ApplyBackupRetention();
        return removed;
    }
}
