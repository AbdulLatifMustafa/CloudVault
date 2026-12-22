namespace CloudVault.Infrastructure.Persistence;

using System.Globalization;
using System.Text;
using CloudVault.Domain.Entities;
using CloudVault.Infrastructure.Configuration;

/// <summary>
/// Thread-safe, daily-rotating SQL diagnostic logger writing exclusively under
/// SQL/Logs/{Category}/{yyyy}/{MM}/{yyyy-MM-dd}.txt on demand (never creates empty files).
/// Enforces diagnostic levels (Basic / Detailed / Debug) and tracks real performance metrics.
/// </summary>
public sealed class SqlFileLogger
{
    private readonly LocalPaths _paths;
    private readonly object _fileLock = new();
    private SqlDiagnosticOptions _options;

    private long _totalOperations;
    private long _failedOperations;
    private long _slowQueries;
    private long _totalDurationMs;
    private long _maxDurationMs;

    public SqlFileLogger(LocalPaths paths, SqlDiagnosticOptions? initialOptions = null)
    {
        _paths = paths;
        _options = initialOptions ?? new SqlDiagnosticOptions();
    }

    public SqlDiagnosticOptions Options => Volatile.Read(ref _options);

    public void UpdateOptions(SqlDiagnosticOptions options)
    {
        var normalized = new SqlDiagnosticOptions(
            options.DiagnosticLevel,
            Math.Max(10, options.SlowQueryThresholdMs),
            Math.Max(1, options.AutoBackupRetentionCount),
            Math.Max(1, options.ManualBackupRetentionCount),
            Math.Max(1, options.LogRetentionDays));
        Volatile.Write(ref _options, normalized);
    }

    public void RecordQueryTiming(long durationMs, bool succeeded, bool isWriteOrQuery, string safeCommandSummary, Exception? ex = null)
    {
        Interlocked.Increment(ref _totalOperations);
        Interlocked.Add(ref _totalDurationMs, Math.Max(0, durationMs));
        UpdateMax(durationMs);

        var opts = Options;
        if (!succeeded)
        {
            Interlocked.Increment(ref _failedOperations);
            WriteEntry(SqlLogCategory.Errors, durationMs, false, safeCommandSummary, null, ex);
            return;
        }

        if (durationMs >= opts.SlowQueryThresholdMs)
        {
            Interlocked.Increment(ref _slowQueries);
            if (opts.DiagnosticLevel >= SqlDiagnosticLevel.Detailed)
            {
                WriteEntry(SqlLogCategory.Performance, durationMs, true, $"SLOW_QUERY ({durationMs} ms >= {opts.SlowQueryThresholdMs} ms): {safeCommandSummary}", null, null);
            }
        }

        if (isWriteOrQuery && opts.DiagnosticLevel >= SqlDiagnosticLevel.Debug)
        {
            WriteEntry(SqlLogCategory.Queries, durationMs, true, safeCommandSummary, null, null);
        }
    }

    public void RecordEvent(
        SqlLogCategory category,
        string description,
        long durationMs = 0,
        bool succeeded = true,
        string? operationId = null,
        Exception? exception = null)
    {
        var opts = Options;
        if (!succeeded)
        {
            Interlocked.Increment(ref _failedOperations);
        }

        var shouldWrite = category switch
        {
            SqlLogCategory.Errors => true,
            SqlLogCategory.Migrations => true,
            SqlLogCategory.Performance => !succeeded || opts.DiagnosticLevel >= SqlDiagnosticLevel.Detailed || description.StartsWith("INTEGRITY", StringComparison.OrdinalIgnoreCase) || description.StartsWith("BACKUP", StringComparison.OrdinalIgnoreCase) || description.StartsWith("RESTORE", StringComparison.OrdinalIgnoreCase) || description.StartsWith("DB_INIT", StringComparison.OrdinalIgnoreCase),
            SqlLogCategory.Transactions => !succeeded || opts.DiagnosticLevel >= SqlDiagnosticLevel.Detailed || description.Contains("ROLLBACK", StringComparison.OrdinalIgnoreCase),
            SqlLogCategory.Queries => !succeeded || opts.DiagnosticLevel >= SqlDiagnosticLevel.Debug,
            _ => true
        };

        if (!shouldWrite) return;
        WriteEntry(category, durationMs, succeeded, description, operationId, exception);
    }

    public SqlPerformanceSnapshot GetPerformanceSnapshot()
    {
        var opts = Options;
        var totalOps = Interlocked.Read(ref _totalOperations);
        var totalMs = Interlocked.Read(ref _totalDurationMs);
        var dbSize = GetFileSize(_paths.DatabasePath);
        var walSize = GetFileSize(_paths.DatabasePath + "-wal");
        var shmSize = GetFileSize(_paths.DatabasePath + "-shm");

        return new SqlPerformanceSnapshot(
            dbSize,
            walSize,
            shmSize,
            totalOps,
            Interlocked.Read(ref _failedOperations),
            Interlocked.Read(ref _slowQueries),
            totalOps > 0 ? Math.Round((double)totalMs / totalOps, 2) : 0,
            Interlocked.Read(ref _maxDurationMs),
            opts.SlowQueryThresholdMs,
            opts.DiagnosticLevel,
            DateTimeOffset.UtcNow);
    }

    public IReadOnlyList<string> ListLogFiles(SqlLogCategory category)
    {
        var root = Path.Combine(_paths.SqlLogsRoot, category.ToString());
        if (!Directory.Exists(root)) return [];

        return Directory.GetFiles(root, "*.txt", SearchOption.AllDirectories)
            .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public IReadOnlyList<string> ReadLogLines(SqlLogCategory category, int maxLines = 200)
    {
        var files = ListLogFiles(category);
        if (files.Count == 0) return [];

        var lines = new List<string>(Math.Min(maxLines, 200));
        foreach (var file in files)
        {
            if (lines.Count >= maxLines) break;
            try
            {
                lock (_fileLock)
                {
                    var fileLines = File.ReadAllLines(file, Encoding.UTF8);
                    for (var i = fileLines.Length - 1; i >= 0 && lines.Count < maxLines; i--)
                    {
                        if (!string.IsNullOrWhiteSpace(fileLines[i]))
                            lines.Add(fileLines[i]);
                    }
                }
            }
            catch
            {
                // Skip unreadable log file gracefully.
            }
        }
        return lines;
    }

    public int CleanupExpiredLogs(DateTimeOffset? utcNowOverride = null)
    {
        var cutoff = (utcNowOverride ?? DateTimeOffset.UtcNow).Date.AddDays(-Math.Max(1, Options.LogRetentionDays));
        if (!Directory.Exists(_paths.SqlLogsRoot)) return 0;

        var deleted = 0;
        lock (_fileLock)
        {
            foreach (var file in Directory.GetFiles(_paths.SqlLogsRoot, "*.txt", SearchOption.AllDirectories))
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

    private void WriteEntry(
        SqlLogCategory category,
        long durationMs,
        bool succeeded,
        string description,
        string? operationId,
        Exception? exception)
    {
        var now = DateTimeOffset.UtcNow;
        var opId = string.IsNullOrWhiteSpace(operationId) ? Guid.NewGuid().ToString("N")[..12] : operationId;
        var safeDesc = SqlLogSanitizer.Sanitize(description);
        var status = succeeded ? "OK" : "FAIL";
        var sb = new StringBuilder();
        sb.Append('[')
          .Append(now.ToString("O", CultureInfo.InvariantCulture))
          .Append("] [op:")
          .Append(opId)
          .Append("] [")
          .Append(category)
          .Append("] [")
          .Append(Math.Max(0, durationMs))
          .Append(" ms] [")
          .Append(status)
          .Append("] ")
          .Append(safeDesc);

        if (exception is not null)
        {
            sb.Append(" | EX: ").Append(SqlLogSanitizer.SanitizeException(exception));
        }

        var path = _paths.GetSqlLogFilePath(category.ToString(), now);
        var dir = Path.GetDirectoryName(path)!;

        lock (_fileLock)
        {
            Directory.CreateDirectory(dir);
            File.AppendAllText(path, sb.AppendLine().ToString(), Encoding.UTF8);
        }
    }

    private void UpdateMax(long durationMs)
    {
        while (true)
        {
            var current = Interlocked.Read(ref _maxDurationMs);
            if (durationMs <= current) return;
            if (Interlocked.CompareExchange(ref _maxDurationMs, durationMs, current) == current) return;
        }
    }

    private static long GetFileSize(string path)
        => File.Exists(path) ? new FileInfo(path).Length : 0L;
}
