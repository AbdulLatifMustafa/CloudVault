namespace CloudVault.Infrastructure.Configuration;

/// <summary>
/// Centralizes all local runtime directories in portable mode right beside the executable
/// (when writable), falling back safely to %LOCALAPPDATA%\CloudVault on read-only installs:
/// - Data/ : cloudvault.db, DPAPI-protected keys/credentials, preferences.json, and temp/
/// - Log/  : Application-wide operational logs.
/// - SQL/  : Database logs, scripts, WAL-safe backups, exports, and diagnostic reports.
/// All stored user files reside exclusively in Telegram.
/// </summary>
public sealed class LocalPaths
{
    public string DataRootPath { get; }
    public string DatabasePath { get; }
    public string BackupDirectory { get; }
    public string TempDirectory { get; }
    public string LogsDirectory { get; }
    public string LegacyPreferencesPath { get; }

    // Dedicated SQL/ root hierarchy (created on demand when files are written — no empty files)
    public string SqlRootPath { get; }
    public string SqlLogsRoot { get; }
    public string SqlScriptsRoot { get; }
    public string SqlBackupsRoot { get; }
    public string SqlBackupsAutomaticRoot { get; }
    public string SqlBackupsManualRoot { get; }
    public string SqlExportsRoot { get; }
    public string SqlReportsRoot { get; }

    public LocalPaths(string? dataRootOverride = null)
    {
        var isOverride = !string.IsNullOrWhiteSpace(dataRootOverride);
        var legacyLocalAppData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CloudVault");

        string portableRoot;
        if (isOverride)
        {
            portableRoot = Path.GetFullPath(dataRootOverride!);
            DataRootPath = portableRoot;
        }
        else
        {
            var resolvedBase = ResolveWritableBaseDirectory(legacyLocalAppData);
            portableRoot = resolvedBase;
            DataRootPath = string.Equals(resolvedBase, legacyLocalAppData, StringComparison.OrdinalIgnoreCase)
                ? legacyLocalAppData
                : Path.Combine(resolvedBase, "Data");
        }

        DatabasePath = Path.Combine(DataRootPath, "cloudvault.db");
        TempDirectory = Path.Combine(DataRootPath, "temp");
        LogsDirectory = Path.Combine(portableRoot, "Log");
        LegacyPreferencesPath = Path.Combine(DataRootPath, "preferences.json");

        SqlRootPath = Path.Combine(portableRoot, "SQL");
        SqlLogsRoot = Path.Combine(SqlRootPath, "Logs");
        SqlScriptsRoot = Path.Combine(SqlRootPath, "Scripts");
        SqlBackupsRoot = Path.Combine(SqlRootPath, "Backups");
        SqlBackupsAutomaticRoot = Path.Combine(SqlBackupsRoot, "Automatic");
        SqlBackupsManualRoot = Path.Combine(SqlBackupsRoot, "Manual");
        SqlExportsRoot = Path.Combine(SqlRootPath, "Exports");
        SqlReportsRoot = Path.Combine(SqlRootPath, "Reports");

        // Keep BackupDirectory pointing inside SQL/Backups for new writes
        BackupDirectory = SqlBackupsRoot;

        EnsureDirectories();

        // One-time non-destructive migration (COPY only, never deletes old folder!)
        if (!isOverride && !string.Equals(DataRootPath, legacyLocalAppData, StringComparison.OrdinalIgnoreCase))
        {
            MigrateFromLegacyLocalAppDataIfNeeded(legacyLocalAppData, DataRootPath);
        }
    }

    private static string ResolveWritableBaseDirectory(string fallbackRoot)
    {
        try
        {
            var exeDir = Path.GetFullPath(AppContext.BaseDirectory);
            var probe = Path.Combine(exeDir, $".cv_write_probe_{Guid.NewGuid():N}");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
            return exeDir;
        }
        catch
        {
            return fallbackRoot;
        }
    }

    private static void MigrateFromLegacyLocalAppDataIfNeeded(string legacyDir, string targetDataDir)
    {
        try
        {
            if (!Directory.Exists(legacyDir)) return;
            var targetDb = Path.Combine(targetDataDir, "cloudvault.db");
            var legacyDb = Path.Combine(legacyDir, "cloudvault.db");
            if (File.Exists(targetDb) || !File.Exists(legacyDb)) return;

            var filesToCopy = new[]
            {
                "cloudvault.db",
                "cloudvault.db-wal",
                "cloudvault.db-shm",
                "master.key.bin",
                "local_session.bin",
                "session.bin",
                "device.identity.bin",
                "device_credentials.bin",
                "preferences.json"
            };

            foreach (var name in filesToCopy)
            {
                var src = Path.Combine(legacyDir, name);
                var dst = Path.Combine(targetDataDir, name);
                if (File.Exists(src) && !File.Exists(dst))
                {
                    File.Copy(src, dst, overwrite: false);
                }
            }
        }
        catch
        {
            // Non-fatal: app will still initialize cleanly in Data/
        }
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(DataRootPath);
        Directory.CreateDirectory(TempDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(SqlRootPath);
    }

    public string GetSqlLogDirectory(string category, DateTimeOffset utcNow)
        => Path.Combine(SqlLogsRoot, category, utcNow.ToString("yyyy"), utcNow.ToString("MM"));

    public string GetSqlLogFilePath(string category, DateTimeOffset utcNow)
        => Path.Combine(GetSqlLogDirectory(category, utcNow), $"{utcNow:yyyy-MM-dd}.txt");

    public string GetSqlBackupDirectory(bool automatic, DateTimeOffset utcNow)
        => Path.Combine(automatic ? SqlBackupsAutomaticRoot : SqlBackupsManualRoot, utcNow.ToString("yyyy"), utcNow.ToString("MM"));

    public string GetSqlScriptsDirectory(string category)
        => Path.Combine(SqlScriptsRoot, category);

    public string GetSqlExportsDirectory(string format)
        => Path.Combine(SqlExportsRoot, format);

    public string GetSqlReportsDirectory(string category)
        => Path.Combine(SqlReportsRoot, category);

    public string GetAppLogFilePath(DateTimeOffset utcNow)
        => Path.Combine(LogsDirectory, utcNow.ToString("yyyy"), utcNow.ToString("MM"), $"{utcNow:yyyy-MM-dd}.txt");
}
