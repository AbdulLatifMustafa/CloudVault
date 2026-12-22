namespace CloudVault.Infrastructure.Storage;

using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using CloudVault.Domain.Common;
using CloudVault.Domain.Entities;
using CloudVault.Domain.ValueObjects;
using CloudVault.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// Dedicated repository for SQLite transfer history (O(log N) keyset cursor pagination
/// over composite B-Tree indexes with filter-scoped COUNT(*) caching) and audit events.
/// </summary>
public sealed class TransferHistoryRepository
{
    private readonly ICloudVaultDbContextFactory _dbFactory;
    private readonly ILogger<TransferHistoryRepository>? _logger;
    private readonly ConcurrentDictionary<string, int> _countCache = new();

    public TransferHistoryRepository(
        ICloudVaultDbContextFactory dbFactory,
        ILogger<TransferHistoryRepository>? logger = null)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    public async Task<Result<IReadOnlyList<TransferHistoryItem>>> GetTransferHistoryAsync(
        Guid userId,
        int limit = 100,
        CancellationToken ct = default)
    {
        var page = await QueryTransferHistoryPageAsync(
            userId,
            new TransferPageRequest(PageSize: Math.Clamp(limit, 1, 500), IncludeTotalCount: false),
            ct);
        return page.IsSuccess
            ? Result<IReadOnlyList<TransferHistoryItem>>.Success(page.Value!.Items)
            : Result<IReadOnlyList<TransferHistoryItem>>.Failure(page.Error!.Kind, page.Error.Message);
    }

    /// <summary>
    /// O(log N) Keyset (Seek) Cursor pagination over SQLite composite B-Tree indexes.
    /// Fetches at most (PageSize + 1) rows into RAM, supports forward/reverse cursor seek
    /// and indexed jump fallback, and caches filter-scoped COUNT(*) until writes invalidate it.
    /// </summary>
    public async Task<Result<TransferPageResult>> QueryTransferHistoryPageAsync(
        Guid userId,
        TransferPageRequest request,
        CancellationToken ct = default)
    {
        var pageSize = Math.Clamp(request.PageSize, 1, 500);
        var dir = string.IsNullOrWhiteSpace(request.Direction) || request.Direction.Equals("all", StringComparison.OrdinalIgnoreCase)
            ? null
            : request.Direction.Trim().ToLowerInvariant();
        var cat = string.IsNullOrWhiteSpace(request.FileCategory) || request.FileCategory.Equals("all", StringComparison.OrdinalIgnoreCase)
            ? null
            : request.FileCategory.Trim().ToLowerInvariant();
        var search = string.IsNullOrWhiteSpace(request.SearchQuery) ? null : request.SearchQuery.Trim();

        var userIdText = userId.ToString().ToUpperInvariant();
        var countCacheKey = $"{userIdText}|{dir ?? "*"}|{cat ?? "*"}|{search ?? "*"}";

        try
        {
            await using var db = _dbFactory.CreateDbContext();
            await db.Database.OpenConnectionAsync(ct);
            try
            {
                var conn = db.Database.GetDbConnection();

                var baseWhere = new List<string> { "UserId = $uid" };
                void BindBase(DbCommand cmd)
                {
                    AddParam(cmd, "$uid", userIdText);
                    if (dir is not null) AddParam(cmd, "$dir", dir);
                    if (cat is not null) AddParam(cmd, "$cat", cat);
                    if (search is not null) AddParam(cmd, "$q", $"%{search}%");
                }
                if (dir is not null) baseWhere.Add("Direction = $dir");
                if (cat is not null) baseWhere.Add("FileCategory = $cat");
                if (search is not null) baseWhere.Add("FileName LIKE $q");

                var totalCount = -1;
                if (request.IncludeTotalCount && !_countCache.TryGetValue(countCacheKey, out totalCount))
                {
                    await using var countCmd = conn.CreateCommand();
                    countCmd.CommandText = $"SELECT COUNT(*) FROM transfer_history_entries WHERE {string.Join(" AND ", baseWhere)};";
                    BindBase(countCmd);
                    totalCount = Convert.ToInt32(await countCmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
                    if (_countCache.Count > 64) _countCache.Clear();
                    _countCache[countCacheKey] = totalCount;
                }

                var pageWhere = new List<string>(baseWhere);
                string orderClause;
                var reverseResult = false;
                string engineUsed;
                var offset = 0;

                if (request.AfterCursor is not null)
                {
                    pageWhere.Add("(StartedAtMs < $cTs OR (StartedAtMs = $cTs AND Id < $cId))");
                    orderClause = "ORDER BY StartedAtMs DESC, Id DESC";
                    engineUsed = "keyset_forward";
                }
                else if (request.BeforeCursor is not null)
                {
                    pageWhere.Add("(StartedAtMs > $cTs OR (StartedAtMs = $cTs AND Id > $cId))");
                    orderClause = "ORDER BY StartedAtMs ASC, Id ASC";
                    reverseResult = true;
                    engineUsed = "keyset_reverse";
                }
                else
                {
                    offset = Math.Max(0, request.OffsetOverride ?? 0);
                    orderClause = "ORDER BY StartedAtMs DESC, Id DESC";
                    engineUsed = offset == 0 ? "seek_head" : "indexed_jump";
                }

                await using var cmd = conn.CreateCommand();
                var offsetSql = offset > 0 ? " OFFSET $off" : "";
                cmd.CommandText = $"""
                    SELECT Id, Direction, FileName, FolderPath, ProviderKey, TotalBytes, TransferredBytes,
                           Status, ErrorMessage, StartedAt, CompletedAt, FileCategory, StartedAtMs
                    FROM transfer_history_entries
                    WHERE {string.Join(" AND ", pageWhere)}
                    {orderClause}
                    LIMIT $lim{offsetSql};
                    """;
                BindBase(cmd);
                AddParam(cmd, "$lim", pageSize + 1);
                if (request.AfterCursor is { } a)
                {
                    AddParam(cmd, "$cTs", a.StartedAtMs);
                    AddParam(cmd, "$cId", a.Id.ToString().ToUpperInvariant());
                }
                else if (request.BeforeCursor is { } b)
                {
                    AddParam(cmd, "$cTs", b.StartedAtMs);
                    AddParam(cmd, "$cId", b.Id.ToString().ToUpperInvariant());
                }
                else if (offset > 0)
                {
                    AddParam(cmd, "$off", offset);
                }

                var rows = new List<TransferHistoryItem>(pageSize + 1);
                await using (var reader = await cmd.ExecuteReaderAsync(ct))
                {
                    while (await reader.ReadAsync(ct))
                    {
                        var id = Guid.Parse(reader.GetString(0));
                        var startedAtRaw = reader.GetString(9);
                        var startedAt = DateTimeOffset.TryParse(
                            startedAtRaw,
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.RoundtripKind,
                            out var dto)
                            ? dto
                            : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(12));
                        DateTimeOffset? completedAt = reader.IsDBNull(10)
                            ? null
                            : (DateTimeOffset.TryParse(
                                reader.GetString(10),
                                CultureInfo.InvariantCulture,
                                DateTimeStyles.RoundtripKind,
                                out var cDto) ? cDto : null);

                        rows.Add(new TransferHistoryItem(
                            id,
                            reader.GetString(1),
                            reader.GetString(2),
                            reader.GetString(3),
                            reader.GetString(4),
                            reader.GetInt64(5),
                            reader.GetInt64(6),
                            reader.GetString(7),
                            reader.IsDBNull(8) ? null : reader.GetString(8),
                            startedAt,
                            completedAt,
                            reader.IsDBNull(11) ? "other" : reader.GetString(11),
                            reader.GetInt64(12)));
                    }
                }

                var hasProbeExtra = rows.Count > pageSize;
                if (hasProbeExtra) rows.RemoveAt(pageSize);
                if (reverseResult) rows.Reverse();

                // Ground-truth self-healing guard: if we read the very first page and it has fewer than
                // pageSize rows, SQLite just proved the exact total count is rows.Count. Never allow a
                // stale cached COUNT(*) (e.g. after DB restore/delete) to produce impossible "1–0 / 1" UI!
                if (request.AfterCursor is null && request.BeforeCursor is null && offset == 0 && !hasProbeExtra)
                {
                    totalCount = rows.Count;
                    if (request.IncludeTotalCount)
                    {
                        if (_countCache.Count > 64) _countCache.Clear();
                        _countCache[countCacheKey] = totalCount;
                    }
                }

                var hasNext = reverseResult || hasProbeExtra;
                var hasPrev = reverseResult ? hasProbeExtra : (request.AfterCursor is not null || offset > 0);
                var nextCursor = rows.Count > 0 ? new TransferCursor(rows[^1].StartedAtMs, rows[^1].Id) : null;
                var prevCursor = rows.Count > 0 ? new TransferCursor(rows[0].StartedAtMs, rows[0].Id) : null;

                return Result<TransferPageResult>.Success(new TransferPageResult(
                    rows,
                    totalCount < 0 ? rows.Count : totalCount,
                    hasNext,
                    hasPrev,
                    nextCursor,
                    prevCursor,
                    engineUsed));
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Keyset transfer history query failed.");
            return Result<TransferPageResult>.Failure(ErrorKind.Storage, "Could not query transfer history page.");
        }
    }

    public async Task<Result> DeleteTransferHistoryItemAsync(Guid userId, Guid entryId, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var item = await db.TransferHistory
            .FirstOrDefaultAsync(t => t.UserId == userId && t.Id == entryId && t.Status != "in_progress", ct);
        if (item is null) return Result.Failure(ErrorKind.NotFound, "Transfer history record not found.");
        db.TransferHistory.Remove(item);
        await db.SaveChangesAsync(ct);
        _countCache.Clear();
        return Result.Success();
    }

    public async Task<Result> ClearTransferHistoryAsync(Guid userId, string? direction = null, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var q = db.TransferHistory.Where(t => t.UserId == userId && t.Status != "in_progress");
        if (!string.IsNullOrWhiteSpace(direction) && !direction.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            var dir = direction.Trim().ToLowerInvariant();
            q = q.Where(t => t.Direction == dir);
        }
        var rows = await q.ToListAsync(ct);
        db.TransferHistory.RemoveRange(rows);
        await db.SaveChangesAsync(ct);
        _countCache.Clear();
        return Result.Success();
    }

    public async Task<Result<IReadOnlyList<AuditEventItem>>> GetAuditEventsAsync(
        Guid? userId = null,
        int limit = 100,
        CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var q = db.AuditEvents.AsNoTracking();
        if (userId.HasValue) q = q.Where(a => a.UserId == userId.Value);
        var rows = await q.ToListAsync(ct);
        return Result<IReadOnlyList<AuditEventItem>>.Success(
            rows.OrderByDescending(a => a.CreatedAt)
                .Take(Math.Clamp(limit, 1, 500))
                .Select(a => new AuditEventItem(a.Id, a.Category, a.Action, a.Summary, a.TargetId, a.CreatedAt))
                .ToList());
    }

    public async Task RecordTransferStartAsync(
        Guid id,
        Guid userId,
        string direction,
        string fileName,
        string folderPath,
        string providerKey,
        long totalBytes,
        DateTimeOffset startedAt,
        CancellationToken ct)
    {
        try
        {
            await using var db = _dbFactory.CreateDbContext();
            db.TransferHistory.Add(new TransferHistoryEntity
            {
                Id = id,
                UserId = userId,
                Direction = direction,
                FileName = fileName,
                FolderPath = folderPath,
                ProviderKey = providerKey,
                TotalBytes = totalBytes,
                TransferredBytes = 0,
                Status = "in_progress",
                FileCategory = FileCategoryClassifier.Classify(fileName),
                StartedAtMs = startedAt.ToUnixTimeMilliseconds(),
                StartedAt = startedAt
            });
            await db.SaveChangesAsync(ct);
            _countCache.Clear();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to record transfer start for {TransferId}.", id);
        }
    }

    public async Task FinalizeTransferAsync(
        Guid id,
        long transferredBytes,
        string status,
        string? error,
        CancellationToken ct)
    {
        try
        {
            await using var db = _dbFactory.CreateDbContext();
            var entry = await db.TransferHistory.FirstOrDefaultAsync(t => t.Id == id, ct);
            if (entry is not null)
            {
                entry.TransferredBytes = transferredBytes;
                entry.Status = status;
                entry.ErrorMessage = error?.Length > 480 ? error[..480] : error;
                entry.CompletedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(ct);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to finalize transfer {TransferId}.", id);
        }
    }

    public void InvalidateCountCache() => _countCache.Clear();

    private static void AddParam(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }
}
