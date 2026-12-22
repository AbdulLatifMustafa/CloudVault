namespace CloudVault.Infrastructure.Persistence;

using System.Globalization;
using System.Text;
using CloudVault.Infrastructure.Configuration;

/// <summary>
/// Centralized operational file logger for the independent Log/ directory
/// (separate from SQL/ diagnostics). Writes daily rotating UTF-8 logs on demand
/// with secret redaction and retention cleanup.
/// </summary>
public sealed class AppFileLogger
{
    private readonly LocalPaths _paths;
    private readonly object _fileLock = new();
    private int _retentionDays = 30;

    public AppFileLogger(LocalPaths paths, int retentionDays = 30)
    {
        _paths = paths;
        _retentionDays = Math.Max(1, retentionDays);
    }

    public string LogsRootPath => _paths.LogsDirectory;

    public void SetRetentionDays(int days) => Volatile.Write(ref _retentionDays, Math.Max(1, days));

    public void Write(string level, string category, string message, Exception? ex = null)
    {
        var now = DateTimeOffset.UtcNow;
        var safeMsg = SqlLogSanitizer.Sanitize(message);
        var line = ex is null
            ? $"[{now:O}] [{level.ToUpperInvariant()}] [{category}] {safeMsg}{Environment.NewLine}"
            : $"[{now:O}] [{level.ToUpperInvariant()}] [{category}] {safeMsg} | EX: {SqlLogSanitizer.SanitizeException(ex)}{Environment.NewLine}";

        var path = _paths.GetAppLogFilePath(now);
        var dir = Path.GetDirectoryName(path)!;

        lock (_fileLock)
        {
            Directory.CreateDirectory(dir);
            File.AppendAllText(path, line, Encoding.UTF8);
        }
    }

    public int CleanupExpiredLogs(DateTimeOffset? utcNowOverride = null)
    {
        var cutoff = (utcNowOverride ?? DateTimeOffset.UtcNow).Date.AddDays(-Volatile.Read(ref _retentionDays));
        if (!Directory.Exists(_paths.LogsDirectory)) return 0;

        var deleted = 0;
        lock (_fileLock)
        {
            foreach (var file in Directory.GetFiles(_paths.LogsDirectory, "*.txt", SearchOption.AllDirectories))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (DateTime.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fileDate)
                    && fileDate.Date < cutoff)
                {
                    try
                    {
                        File.Delete(file);
                        deleted++;
                    }
                    catch { }
                }
            }
        }
        return deleted;
    }
}
