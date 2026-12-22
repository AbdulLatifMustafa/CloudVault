namespace CloudVault.Domain.Entities;

public enum SqlDiagnosticLevel
{
    Basic,
    Detailed,
    Debug
}

public enum SqlLogCategory
{
    Queries,
    Transactions,
    Errors,
    Migrations,
    Performance
}

public enum SqlBackupKind
{
    Automatic,
    Manual
}

public sealed record SqlLogEntryInfo(
    DateTimeOffset Timestamp,
    string OperationId,
    string Category,
    long DurationMs,
    bool Succeeded,
    string Description,
    string? ExceptionDetail = null);

public sealed record SqlMigrationRecord(
    int Version,
    string Name,
    DateTimeOffset AppliedAt);

public sealed record SqlPerformanceSnapshot(
    long DatabaseSizeBytes,
    long WalSizeBytes,
    long ShmSizeBytes,
    long TotalOperations,
    long FailedOperations,
    long SlowQueries,
    double AvgQueryDurationMs,
    long MaxQueryDurationMs,
    long SlowQueryThresholdMs,
    SqlDiagnosticLevel DiagnosticLevel,
    DateTimeOffset CapturedAt);

public sealed record SqlDiagnosticOptions(
    SqlDiagnosticLevel DiagnosticLevel = SqlDiagnosticLevel.Basic,
    long SlowQueryThresholdMs = 250,
    int AutoBackupRetentionCount = 15,
    int ManualBackupRetentionCount = 20,
    int LogRetentionDays = 30);

public sealed record SqlBackupEntryInfo(
    string FileName,
    string FullPath,
    long SizeBytes,
    DateTimeOffset CreatedAt,
    SqlBackupKind Kind,
    bool IsVerified)
{
    public string FormattedSize => ByteFormatter.Format(SizeBytes);
    public string KindLabel => Kind == SqlBackupKind.Automatic ? "Automatic" : "Manual";
    public string DateLabel => CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}
