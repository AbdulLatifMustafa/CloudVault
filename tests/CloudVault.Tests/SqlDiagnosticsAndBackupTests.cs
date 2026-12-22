namespace CloudVault.Tests;

using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;
using CloudVault.Infrastructure.Configuration;
using CloudVault.Infrastructure.DependencyInjection;
using CloudVault.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

public sealed class SqlDiagnosticsAndBackupTests
{
    private readonly ITestOutputHelper _output;

    public SqlDiagnosticsAndBackupTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"cv_sql_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryCleanup(string dir)
    {
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void Sql_And_Log_Directories_Are_Independent_And_Create_No_Empty_Files()
    {
        var tempDir = CreateTempDir();
        try
        {
            var paths = new LocalPaths(tempDir);
            Assert.True(Directory.Exists(paths.SqlRootPath));
            Assert.True(Directory.Exists(paths.LogsDirectory));
            Assert.NotEqual(paths.SqlRootPath, paths.LogsDirectory);
            Assert.Equal("SQL", Path.GetFileName(paths.SqlRootPath));
            Assert.Equal("Log", Path.GetFileName(paths.LogsDirectory));

            // No empty files generated on init
            Assert.Empty(Directory.GetFiles(paths.SqlRootPath, "*", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(paths.LogsDirectory, "*", SearchOption.AllDirectories));
        }
        finally
        {
            TryCleanup(tempDir);
        }
    }

    [Fact]
    public void Secret_Sanitizer_Redacts_Tokens_Passwords_Emails_Literals_And_Blobs()
    {
        // Use a synthetic token constructed at runtime so no real or token-shaped literal is stored in source control.
        var syntheticBotToken = "1234567890:" + "SyntheticTestTokenForRedactionCheck01";
        var raw = $"UPDATE storage_provider_configs SET ProtectedCredential='{syntheticBotToken}' WHERE password=MySuperSecret!123 AND email=owner@example.com AND blob=QUJDREVGR0hJSktMTU5PUFFSU1RVVldYWVowMTIzNDU2Nzg5MDEyMzQ1Njc4OQ==";
        var safe = SqlLogSanitizer.Sanitize(raw);

        Assert.DoesNotContain("1234567890:Synthetic", safe);
        Assert.DoesNotContain("MySuperSecret!123", safe);
        Assert.DoesNotContain("owner@example.com", safe);
        Assert.DoesNotContain("QUJDREVGR0hJSktMTU5PUFFSU1RV", safe);
        Assert.Contains("[REDACTED", safe);
    }

    [Fact]
    public void Daily_Rotation_Diagnostic_Levels_And_Slow_Query_Detection_Work()
    {
        var tempDir = CreateTempDir();
        try
        {
            var paths = new LocalPaths(tempDir);
            var sqlLogger = new SqlFileLogger(paths, new SqlDiagnosticOptions(
                DiagnosticLevel: SqlDiagnosticLevel.Basic,
                SlowQueryThresholdMs: 50));

            // Basic level suppresses normal Queries and slow-query Performance entries
            sqlLogger.RecordQueryTiming(10, true, true, "SELECT * FROM file_entries");
            sqlLogger.RecordQueryTiming(120, true, true, "SELECT * FROM transfer_history_entries");
            Assert.Empty(sqlLogger.ListLogFiles(SqlLogCategory.Queries));
            Assert.Empty(sqlLogger.ListLogFiles(SqlLogCategory.Performance));

            // Errors ALWAYS logged even at Basic level
            sqlLogger.RecordQueryTiming(5, false, true, "SELECT bad_col FROM file_entries", new InvalidOperationException("password=TopSecret123"));
            var errFiles = sqlLogger.ListLogFiles(SqlLogCategory.Errors);
            Assert.Single(errFiles);
            var errText = File.ReadAllText(errFiles[0]);
            Assert.DoesNotContain("TopSecret123", errText);
            Assert.Contains("[FAIL]", errText);

            // Switch to Detailed -> slow query logged to SQL/Logs/Performance/yyyy/MM/yyyy-MM-dd.txt
            sqlLogger.UpdateOptions(sqlLogger.Options with { DiagnosticLevel = SqlDiagnosticLevel.Detailed });
            sqlLogger.RecordQueryTiming(180, true, true, "SELECT Id FROM file_entries");
            var perfFiles = sqlLogger.ListLogFiles(SqlLogCategory.Performance);
            Assert.Single(perfFiles);
            Assert.Contains("SLOW_QUERY", File.ReadAllText(perfFiles[0]));

            // Switch to Debug -> sanitized queries logged to SQL/Logs/Queries/yyyy/MM/yyyy-MM-dd.txt
            sqlLogger.UpdateOptions(sqlLogger.Options with { DiagnosticLevel = SqlDiagnosticLevel.Debug });
            sqlLogger.RecordQueryTiming(3, true, true, "SELECT Id FROM file_entries WHERE Name='private.pdf'");
            var qFiles = sqlLogger.ListLogFiles(SqlLogCategory.Queries);
            Assert.Single(qFiles);
            var qText = File.ReadAllText(qFiles[0]);
            Assert.DoesNotContain("private.pdf", qText);
            Assert.Contains("[REDACTED]", qText);
        }
        finally
        {
            TryCleanup(tempDir);
        }
    }

    [Fact]
    public async Task Wal_Safe_Backup_Restore_Integrity_Rejection_And_Reports_Work_EndToEnd()
    {
        var tempDir = CreateTempDir();
        try
        {
            var sc = new ServiceCollection();
            sc.AddApplication();
            sc.AddInfrastructure(dataRootOverride: tempDir, isArabicResolver: () => false);
            using var sp = sc.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

            var maintenance = sp.GetRequiredService<LocalDatabaseMaintenanceService>();
            var sqlDiag = sp.GetRequiredService<ISqlDiagnosticsService>();
            var dbFactory = sp.GetRequiredService<ICloudVaultDbContextFactory>();

            await maintenance.InitializeAsync();

            // 1. Migrations tracked & logged
            var migs = await sqlDiag.GetMigrationHistoryAsync();
            Assert.Equal(6, migs.Count);
            Assert.NotEmpty(sqlDiag.ListLogFiles(SqlLogCategory.Migrations));

            // 2. Insert a record & trigger transaction rollback logging
            var userId = Guid.NewGuid();
            await using (var db = dbFactory.CreateDbContext())
            {
                db.LocalUsers.Add(new LocalUserEntity
                {
                    Id = userId,
                    Name = "BackupOwner",
                    EmailNormalized = "backup@local",
                    Email = "backup@local",
                    PasswordHash = "HASH_VALUE_MUST_NOT_EXPORT",
                    Role = "owner",
                    StorageQuotaBytes = 0,
                    CreatedAt = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync();

                await using var tx = await db.Database.BeginTransactionAsync();
                db.AuditEvents.Add(new AuditEventEntity
                {
                    Id = Guid.NewGuid(),
                    UserId = userId,
                    Category = "test",
                    Action = "rollback_test",
                    Summary = "Should be rolled back",
                    CreatedAt = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync();
                await tx.RollbackAsync();
            }

            var txLines = sqlDiag.ReadLogLines(SqlLogCategory.Transactions, 20);
            Assert.Contains(txLines, l => l.Contains("TRANSACTION_ROLLBACK"));

            // 3. Create manual verified WAL-safe backup under SQL/Backups/Manual/yyyy/MM/
            var manualRes = await maintenance.CreateBackupAsync("manual_test");
            Assert.True(manualRes.IsSuccess, manualRes.Error?.Message);
            Assert.Contains(Path.Combine("SQL", "Backups", "Manual"), manualRes.Value!.FullPath);
            Assert.True(File.Exists(manualRes.Value.FullPath));

            // Automatic daily backup also exists under SQL/Backups/Automatic/
            var categorized = sqlDiag.ListCategorizedBackups();
            Assert.Contains(categorized, b => b.Kind == SqlBackupKind.Automatic);
            Assert.Contains(categorized, b => b.Kind == SqlBackupKind.Manual);

            // 4. Delete the user from live DB, then restore from manual backup -> user returns!
            await using (var db = dbFactory.CreateDbContext())
            {
                var u = await db.LocalUsers.FirstAsync(x => x.Id == userId);
                db.LocalUsers.Remove(u);
                await db.SaveChangesAsync();
                Assert.Equal(0, await db.LocalUsers.CountAsync());
            }

            var restoreRes = await maintenance.RestoreBackupAsync(manualRes.Value.FullPath);
            Assert.True(restoreRes.IsSuccess, restoreRes.Error?.Message);

            await using (var db = dbFactory.CreateDbContext())
            {
                Assert.Equal(1, await db.LocalUsers.CountAsync(x => x.Id == userId));
            }

            // 5. Corrupted backup must be rejected without touching live DB
            var badBackup = Path.Combine(tempDir, "corrupt.db");
            await File.WriteAllTextAsync(badBackup, "NOT_A_VALID_SQLITE_FILE");
            var badRes = await maintenance.RestoreBackupAsync(badBackup);
            Assert.False(badRes.IsSuccess);
            Assert.Equal(Domain.Common.ErrorKind.Integrity, badRes.Error?.Kind);

            // 6. Export reports & organized safe schema scripts (zero private rows!)
            var diagReport = await sqlDiag.ExportDiagnosticReportAsync();
            Assert.True(diagReport.IsSuccess && File.Exists(diagReport.Value));
            var perfReport = await sqlDiag.ExportPerformanceReportAsync();
            Assert.True(perfReport.IsSuccess && File.Exists(perfReport.Value));
            var scriptsRes = await sqlDiag.ExportOrganizedScriptsAsync();
            Assert.True(scriptsRes.IsSuccess && scriptsRes.Value >= 10);

            var schemaPath = Path.Combine(sqlDiag.SqlRootPath, "Scripts", "Schema", "current_schema.sql");
            var schemaSql = await File.ReadAllTextAsync(schemaPath);
            Assert.Contains("CREATE TABLE", schemaSql);
            Assert.DoesNotContain("HASH_VALUE_MUST_NOT_EXPORT", schemaSql);
            Assert.DoesNotContain("backup@local", schemaSql);

            // 7. Integrity report created
            var integRes = await maintenance.CheckDatabaseIntegrityAsync();
            Assert.True(integRes.IsSuccess);
            var integFiles = Directory.GetFiles(Path.Combine(sqlDiag.SqlRootPath, "Reports", "Integrity"), "*.json");
            Assert.NotEmpty(integFiles);

            // Log actual generated SQL/ and Log/ file tree for verification
            var allSqlFiles = Directory.GetFiles(sqlDiag.SqlRootPath, "*", SearchOption.AllDirectories);
            var allAppLogs = Directory.GetFiles(sqlDiag.AppLogsRootPath, "*", SearchOption.AllDirectories);
            _output.WriteLine($"GENERATED_SQL_FILES={allSqlFiles.Length}");
            _output.WriteLine($"GENERATED_APP_LOG_FILES={allAppLogs.Length}");
            foreach (var f in allSqlFiles.Take(20))
            {
                _output.WriteLine("SQL: " + Path.GetRelativePath(tempDir, f));
            }
            foreach (var f in allAppLogs)
            {
                _output.WriteLine("LOG: " + Path.GetRelativePath(tempDir, f));
            }
        }
        finally
        {
            TryCleanup(tempDir);
        }
    }

    [Fact]
    public async Task Concurrent_Operations_And_Retention_Cleanup_Work_Safely()
    {
        var tempDir = CreateTempDir();
        try
        {
            var paths = new LocalPaths(tempDir);
            var sqlLogger = new SqlFileLogger(paths, new SqlDiagnosticOptions(
                DiagnosticLevel: SqlDiagnosticLevel.Debug,
                SlowQueryThresholdMs: 50,
                AutoBackupRetentionCount: 2,
                ManualBackupRetentionCount: 2,
                LogRetentionDays: 7));
            var appLogger = new AppFileLogger(paths, retentionDays: 7);

            // Concurrent writes from 16 threads must not throw or corrupt
            var tasks = Enumerable.Range(0, 16).Select(i => Task.Run(() =>
            {
                for (var j = 0; j < 20; j++)
                {
                    sqlLogger.RecordQueryTiming(j, true, true, $"SELECT Id FROM file_entries /* t{i}_{j} */");
                    appLogger.Write("INFO", "Concurrency", $"msg {i}_{j}");
                }
            }));
            await Task.WhenAll(tasks);

            // Plant expired daily log files (30 days old) in both SQL/Logs and Log/
            var oldDate = DateTimeOffset.UtcNow.AddDays(-30);
            var oldSqlLog = paths.GetSqlLogFilePath(SqlLogCategory.Queries.ToString(), oldDate);
            var oldAppLog = paths.GetAppLogFilePath(oldDate);
            Directory.CreateDirectory(Path.GetDirectoryName(oldSqlLog)!);
            Directory.CreateDirectory(Path.GetDirectoryName(oldAppLog)!);
            await File.WriteAllTextAsync(oldSqlLog, "old sql");
            await File.WriteAllTextAsync(oldAppLog, "old app");

            var removedSql = sqlLogger.CleanupExpiredLogs();
            var removedApp = appLogger.CleanupExpiredLogs();
            Assert.Equal(1, removedSql);
            Assert.Equal(1, removedApp);
            Assert.False(File.Exists(oldSqlLog));
            Assert.False(File.Exists(oldAppLog));

            // Test backup retention trimming
            var dbFactory = new SqliteDbContextFactory(paths.DatabasePath, sqlLogger);
            var maint = new LocalDatabaseMaintenanceService(paths, dbFactory, sqlLogger, appLogger);
            await maint.InitializeAsync();
            for (var i = 0; i < 4; i++)
            {
                var r = await maint.CreateBackupAsync($"manual_{i}");
                Assert.True(r.IsSuccess);
                await Task.Delay(15);
            }

            var manualBackups = maint.ListCategorizedBackups().Where(b => b.Kind == SqlBackupKind.Manual).ToList();
            Assert.Equal(2, manualBackups.Count);
        }
        finally
        {
            TryCleanup(tempDir);
        }
    }
}
