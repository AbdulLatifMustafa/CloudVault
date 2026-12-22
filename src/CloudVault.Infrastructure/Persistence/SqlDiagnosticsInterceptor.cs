namespace CloudVault.Infrastructure.Persistence;

using System.Data.Common;
using CloudVault.Domain.Entities;
using Microsoft.EntityFrameworkCore.Diagnostics;

/// <summary>
/// EF Core command & transaction interceptor capturing real query durations,
/// slow queries, failures, rollbacks, and optional Debug-level sanitized query diagnostics.
/// Never logs parameter values or secrets.
/// </summary>
public sealed class SqlDiagnosticsInterceptor : DbCommandInterceptor
{
    private readonly SqlFileLogger _logger;

    public SqlDiagnosticsInterceptor(SqlFileLogger logger)
    {
        _logger = logger;
    }

    public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
    {
        _logger.RecordQueryTiming((long)eventData.Duration.TotalMilliseconds, true, true, Summarize(command.CommandText));
        return result;
    }

    public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
        _logger.RecordQueryTiming((long)eventData.Duration.TotalMilliseconds, true, true, Summarize(command.CommandText));
        return ValueTask.FromResult(result);
    }

    public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        _logger.RecordQueryTiming((long)eventData.Duration.TotalMilliseconds, true, true, Summarize(command.CommandText));
        return result;
    }

    public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        _logger.RecordQueryTiming((long)eventData.Duration.TotalMilliseconds, true, true, Summarize(command.CommandText));
        return ValueTask.FromResult(result);
    }

    public override object? ScalarExecuted(DbCommand command, CommandExecutedEventData eventData, object? result)
    {
        _logger.RecordQueryTiming((long)eventData.Duration.TotalMilliseconds, true, true, Summarize(command.CommandText));
        return result;
    }

    public override ValueTask<object?> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData eventData, object? result, CancellationToken cancellationToken = default)
    {
        _logger.RecordQueryTiming((long)eventData.Duration.TotalMilliseconds, true, true, Summarize(command.CommandText));
        return ValueTask.FromResult(result);
    }

    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData)
    {
        _logger.RecordQueryTiming((long)eventData.Duration.TotalMilliseconds, false, true, Summarize(command.CommandText), eventData.Exception);
        base.CommandFailed(command, eventData);
    }

    public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        _logger.RecordQueryTiming((long)eventData.Duration.TotalMilliseconds, false, true, Summarize(command.CommandText), eventData.Exception);
        return base.CommandFailedAsync(command, eventData, cancellationToken);
    }

    private static string Summarize(string? sql) => SqlLogSanitizer.Sanitize(sql);
}

public sealed class SqlTransactionDiagnosticsInterceptor : DbTransactionInterceptor
{
    private readonly SqlFileLogger _logger;

    public SqlTransactionDiagnosticsInterceptor(SqlFileLogger logger)
    {
        _logger = logger;
    }

    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
    {
        _logger.RecordEvent(SqlLogCategory.Transactions, "TRANSACTION_COMMIT", (long)eventData.Duration.TotalMilliseconds, true);
        base.TransactionCommitted(transaction, eventData);
    }

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        _logger.RecordEvent(SqlLogCategory.Transactions, "TRANSACTION_COMMIT", (long)eventData.Duration.TotalMilliseconds, true);
        return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
    }

    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData)
    {
        _logger.RecordEvent(SqlLogCategory.Transactions, "TRANSACTION_ROLLBACK", (long)eventData.Duration.TotalMilliseconds, true);
        base.TransactionRolledBack(transaction, eventData);
    }

    public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        _logger.RecordEvent(SqlLogCategory.Transactions, "TRANSACTION_ROLLBACK", (long)eventData.Duration.TotalMilliseconds, true);
        return base.TransactionRolledBackAsync(transaction, eventData, cancellationToken);
    }

    public override void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData)
    {
        _logger.RecordEvent(SqlLogCategory.Transactions, $"TRANSACTION_FAILED ({eventData.Action})", (long)eventData.Duration.TotalMilliseconds, false, exception: eventData.Exception);
        _logger.RecordEvent(SqlLogCategory.Errors, $"TRANSACTION_FAILED ({eventData.Action})", (long)eventData.Duration.TotalMilliseconds, false, exception: eventData.Exception);
        base.TransactionFailed(transaction, eventData);
    }

    public override Task TransactionFailedAsync(DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        _logger.RecordEvent(SqlLogCategory.Transactions, $"TRANSACTION_FAILED ({eventData.Action})", (long)eventData.Duration.TotalMilliseconds, false, exception: eventData.Exception);
        _logger.RecordEvent(SqlLogCategory.Errors, $"TRANSACTION_FAILED ({eventData.Action})", (long)eventData.Duration.TotalMilliseconds, false, exception: eventData.Exception);
        return base.TransactionFailedAsync(transaction, eventData, cancellationToken);
    }
}
