namespace CloudVault.Domain.Contracts;

using CloudVault.Domain.Common;
using CloudVault.Domain.Entities;

/// <summary>
/// Read-only diagnostics, backup history, migration history, script export, and retention
/// contract for the dedicated SQL/ directory. Intentionally forbids arbitrary SQL execution.
/// </summary>
public interface ISqlDiagnosticsService
{
    string SqlRootPath { get; }
    string AppLogsRootPath { get; }
    SqlDiagnosticOptions Options { get; }

    void UpdateOptions(SqlDiagnosticOptions options);
    void RecordEvent(SqlLogCategory category, string description, long durationMs = 0, bool succeeded = true, string? operationId = null, Exception? exception = null);
    IReadOnlyList<string> ListLogFiles(SqlLogCategory category);
    IReadOnlyList<string> ReadLogLines(SqlLogCategory category, int maxLines = 200);
    Task<IReadOnlyList<SqlMigrationRecord>> GetMigrationHistoryAsync(CancellationToken ct = default);
    IReadOnlyList<SqlBackupEntryInfo> ListCategorizedBackups();
    SqlPerformanceSnapshot GetPerformanceSnapshot();
    Task<Result<string>> ExportDiagnosticReportAsync(CancellationToken ct = default);
    Task<Result<string>> ExportPerformanceReportAsync(CancellationToken ct = default);
    Task<Result<string>> ExportSafeSchemaScriptAsync(CancellationToken ct = default);
    Task<Result<int>> ExportOrganizedScriptsAsync(CancellationToken ct = default);
    int ApplyRetentionCleanup();
}
