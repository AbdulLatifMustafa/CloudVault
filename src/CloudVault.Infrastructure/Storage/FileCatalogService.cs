namespace CloudVault.Infrastructure.Storage;

using System.Diagnostics;
using System.Security.Cryptography;
using CloudVault.Domain.Common;
using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;
using CloudVault.Domain.ValueObjects;
using CloudVault.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// Standalone local catalog implementing:
/// - Three-layer local SHA-256 deduplication (physical_storage_objects / file_entries / file_object_references)
/// - Atomic reference counting guarded by a write semaphore + SQLite transactions + CHECK(reference_count >= 0)
/// - Safe permanent deletion (physical blob purged ONLY when reference_count reaches 0)
/// - Orphan detection, integrity verification, and recovery from interrupted operations
/// - Folder hierarchy, local sharing grants, transfer history, and audit logging.
/// </summary>
public sealed class FileCatalogService : IFileCatalogService
{
    private readonly ICloudVaultDbContextFactory _dbFactory;
    private readonly IStorageProviderRouter _router;
    private readonly ISecretProtector _protector;
    private readonly TransferHistoryRepository _transferHistory;
    private readonly CatalogWriteLock _catalogLock;
    private readonly ILogger<FileCatalogService>? _logger;

    public FileCatalogService(
        ICloudVaultDbContextFactory dbFactory,
        IStorageProviderRouter router,
        ISecretProtector protector,
        TransferHistoryRepository? transferHistory = null,
        CatalogWriteLock? catalogLock = null,
        ILogger<FileCatalogService>? logger = null)
    {
        _dbFactory = dbFactory;
        _router = router;
        _protector = protector;
        _transferHistory = transferHistory ?? new TransferHistoryRepository(dbFactory);
        _catalogLock = catalogLock ?? new CatalogWriteLock();
        _logger = logger;
    }

    public static string ClassifyFileCategory(string fileName) => FileCategoryClassifier.Classify(fileName);

    public Task<Result<IReadOnlyList<TransferHistoryItem>>> GetTransferHistoryAsync(Guid userId, int limit = 100, CancellationToken ct = default)
        => _transferHistory.GetTransferHistoryAsync(userId, limit, ct);

    public Task<Result<TransferPageResult>> QueryTransferHistoryPageAsync(Guid userId, TransferPageRequest request, CancellationToken ct = default)
        => _transferHistory.QueryTransferHistoryPageAsync(userId, request, ct);

    public Task<Result> DeleteTransferHistoryItemAsync(Guid userId, Guid entryId, CancellationToken ct = default)
        => _transferHistory.DeleteTransferHistoryItemAsync(userId, entryId, ct);

    public Task<Result> ClearTransferHistoryAsync(Guid userId, string? direction = null, CancellationToken ct = default)
        => _transferHistory.ClearTransferHistoryAsync(userId, direction, ct);

    public Task<Result<IReadOnlyList<AuditEventItem>>> GetAuditEventsAsync(Guid? userId = null, int limit = 100, CancellationToken ct = default)
        => _transferHistory.GetAuditEventsAsync(userId, limit, ct);

    private Task RecordTransferStartAsync(Guid id, Guid userId, string direction, string fileName, string folderPath, string providerKey, long totalBytes, DateTimeOffset startedAt, CancellationToken ct)
        => _transferHistory.RecordTransferStartAsync(id, userId, direction, fileName, folderPath, providerKey, totalBytes, startedAt, ct);

    private Task FinalizeTransferAsync(Guid id, long transferredBytes, string status, string? error, CancellationToken ct)
        => _transferHistory.FinalizeTransferAsync(id, transferredBytes, status, error, ct);

    public async Task<Result<IReadOnlyList<CloudFileItem>>> ListFilesAsync(
        Guid userId,
        string? folderPath = null,
        string? search = null,
        bool includeTrashed = false,
        bool favoritesOnly = false,
        CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var query = db.Files.AsNoTracking()
            .Include(f => f.ObjectReference)
                .ThenInclude(r => r!.PhysicalObject)
            .Where(f => f.OwnerId == userId);

        if (includeTrashed)
        {
            query = query.Where(f => f.Status == "trashed");
        }
        else
        {
            query = query.Where(f => f.Status == "active");
        }

        if (favoritesOnly)
        {
            query = query.Where(f => f.IsFavorite);
        }

        if (!string.IsNullOrWhiteSpace(folderPath))
        {
            var norm = NormalizeFolderPath(folderPath);
            query = query.Where(f => f.FolderPath == norm);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLowerInvariant();
            query = query.Where(f => f.Name.ToLower().Contains(term));
        }

        var rows = await query.ToListAsync(ct);
        var items = rows
            .OrderByDescending(f => f.UpdatedAt)
            .Select(MapFile)
            .ToList();

        return Result<IReadOnlyList<CloudFileItem>>.Success(items);
    }

    public async Task<Result<CloudFileItem>> GetFileAsync(Guid userId, InternalFileId fileId, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var entity = await db.Files.AsNoTracking()
            .Include(f => f.ObjectReference)
                .ThenInclude(r => r!.PhysicalObject)
            .FirstOrDefaultAsync(f => f.Id == fileId.Value && f.OwnerId == userId, ct);

        return entity is null
            ? Result<CloudFileItem>.Failure(ErrorKind.NotFound, "File not found.")
            : Result<CloudFileItem>.Success(MapFile(entity));
    }

    public async Task<Result<CloudFileItem>> UploadFileAsync(
        Guid userId,
        string localFilePath,
        string folderPath = "/",
        string? providerKeyOverride = null,
        IProgress<UploadProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(localFilePath) || !File.Exists(localFilePath))
        {
            return Result<CloudFileItem>.Failure(ErrorKind.Validation, "Selected source file does not exist.");
        }

        var fi = new FileInfo(localFilePath);
        var fileName = Path.GetFileName(localFilePath);
        var normFolder = NormalizeFolderPath(folderPath);
        var mime = GuessMimeType(fileName);
        var startedAt = DateTimeOffset.UtcNow;
        var transferId = Guid.NewGuid();

        var provider = string.IsNullOrWhiteSpace(providerKeyOverride)
            ? await _router.GetActiveProviderAsync(ct)
            : _router.GetProvider(providerKeyOverride);

        if (!await provider.IsConfiguredAsync(ct))
        {
            return Result<CloudFileItem>.Failure(ErrorKind.NotConfigured,
                $"{provider.DisplayName} is not configured. Please check Storage Settings.");
        }

        // Record transfer start before I/O so interrupted runs are visible on restart.
        await RecordTransferStartAsync(transferId, userId, "upload", fileName, normFolder, provider.ProviderKey, fi.Length, startedAt, ct);

        try
        {
            // Check quota before hashing/uploading.
            await using (var qdb = _dbFactory.CreateDbContext())
            {
                var user = await qdb.LocalUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
                if (user is null)
                {
                    await FinalizeTransferAsync(transferId, 0, "failed", "Local account not found.", ct);
                    return Result<CloudFileItem>.Failure(ErrorKind.Unauthorized, "Local account not found.");
                }

                var used = await qdb.Files.AsNoTracking()
                    .Where(f => f.OwnerId == userId && f.Status == "active")
                    .SumAsync(f => (long?)f.SizeBytes, ct) ?? 0L;

                if (user.StorageQuotaBytes > 0 && used + fi.Length > user.StorageQuotaBytes)
                {
                    await FinalizeTransferAsync(transferId, 0, "failed", "Storage quota exceeded.", ct);
                    return Result<CloudFileItem>.Failure(ErrorKind.QuotaExceeded,
                        $"Uploading this file would exceed your local quota ({ByteFormatter.Format(user.StorageQuotaBytes)}).");
                }
            }

            // Step 1: Compute SHA-256 hash outside lock so large files don't block reads.
            string sha256Hex;
            await using (var hs = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true))
            {
                var hashBytes = await SHA256.HashDataAsync(hs, ct);
                sha256Hex = Convert.ToHexString(hashBytes).ToLowerInvariant();
            }

            // Step 2: Check for existing healthy deduplicated physical object under lock.
            await _catalogLock.WaitAsync(ct);
            try
            {
                await using var db = _dbFactory.CreateDbContext();
                var existingPhys = await db.PhysicalObjects
                    .FirstOrDefaultAsync(p => p.ProviderKey == provider.ProviderKey && p.Sha256Hash == sha256Hex && p.Status == "active", ct);

                if (existingPhys is not null)
                {
                    // Atomic deduplicated link — zero extra disk/remote upload!
                    await using var tx = await db.Database.BeginTransactionAsync(ct);
                    await EnsureFolderHierarchyAsync(db, userId, normFolder, ct);

                    var now = DateTimeOffset.UtcNow;
                    var entry = new FileEntryEntity
                    {
                        Id = Guid.NewGuid(),
                        OwnerId = userId,
                        Name = fileName,
                        FolderPath = normFolder,
                        SizeBytes = fi.Length,
                        MimeType = mime,
                        Sha256Hash = sha256Hex,
                        Status = "active",
                        Version = 1,
                        CreatedAt = now,
                        UpdatedAt = now
                    };

                    db.Files.Add(entry);
                    db.FileObjectReferences.Add(new FileObjectReferenceEntity
                    {
                        Id = Guid.NewGuid(),
                        FileEntryId = entry.Id,
                        PhysicalStorageObjectId = existingPhys.Id,
                        OwnerId = userId,
                        CreatedAt = now
                    });

                    existingPhys.ReferenceCount += 1;
                    existingPhys.UpdatedAt = now;

                    db.AuditEvents.Add(new AuditEventEntity
                    {
                        Id = Guid.NewGuid(),
                        UserId = userId,
                        Category = "file",
                        Action = "upload_deduplicated",
                        Summary = $"Uploaded '{fileName}' (deduplicated against local object).",
                        TargetId = entry.Id.ToString(),
                        CreatedAt = now
                    });

                    await db.SaveChangesAsync(ct);
                    await tx.CommitAsync(ct);

                    progress?.Report(new UploadProgressSnapshot(fi.Length, fi.Length, 0));
                    await FinalizeTransferAsync(transferId, fi.Length, "completed", null, ct);

                    entry.ObjectReference = new FileObjectReferenceEntity { PhysicalObject = existingPhys };
                    return Result<CloudFileItem>.Success(MapFile(entry));
                }
            }
            finally
            {
                _catalogLock.Release();
            }

            // Step 3: No existing physical object — write to Telegram OUTSIDE the catalog DB lock!
            bool encrypt;
            await using (var cfgDb = _dbFactory.CreateDbContext())
            {
                var pcfg = await cfgDb.StorageProviderConfigs.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.ProviderKey == provider.ProviderKey, ct);
                encrypt = pcfg?.EncryptContent ?? true;
            }

            var sw = Stopwatch.StartNew();
            var prog = progress is null
                ? null
                : new Progress<long>(sent =>
                {
                    var elapsed = Math.Max(0.05, sw.Elapsed.TotalSeconds);
                    progress.Report(new UploadProgressSnapshot(sent, fi.Length, sent / elapsed));
                });

            Result<StoredObjectDescriptor> storeRes;
            await using (var src = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true))
            {
                storeRes = await provider.StoreAsync(src, fi.Length, sha256Hex, encrypt, prog, ct);
            }

            if (!storeRes.IsSuccess || storeRes.Value is null)
            {
                var status = storeRes.Error?.Kind == ErrorKind.Cancelled ? "cancelled" : "failed";
                await FinalizeTransferAsync(transferId, 0, status, storeRes.Error?.Message, ct);
                return Result<CloudFileItem>.Failure(storeRes.Error!.Kind, storeRes.Error.Message);
            }

            var stored = storeRes.Value;

            // Step 4: Commit metadata atomically inside SQLite transaction.
            // If another concurrent upload stored the exact same hash while we were writing, attach to it and clean up ours!
            string? duplicateRefToDelete = null;
            FileEntryEntity createdEntry;
            PhysicalStorageObjectEntity linkedPhys;

            await _catalogLock.WaitAsync(ct);
            try
            {
                await using var db = _dbFactory.CreateDbContext();
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                await EnsureFolderHierarchyAsync(db, userId, normFolder, ct);

                var now = DateTimeOffset.UtcNow;
                var racePhys = await db.PhysicalObjects
                    .FirstOrDefaultAsync(p => p.ProviderKey == provider.ProviderKey && p.Sha256Hash == sha256Hex && p.Status == "active", ct);

                if (racePhys is not null)
                {
                    racePhys.ReferenceCount += 1;
                    racePhys.UpdatedAt = now;
                    linkedPhys = racePhys;
                    duplicateRefToDelete = stored.OpaqueReference;
                }
                else
                {
                    linkedPhys = new PhysicalStorageObjectEntity
                    {
                        Id = Guid.NewGuid(),
                        ProviderKey = stored.ProviderKey,
                        Sha256Hash = stored.ContentSha256,
                        LogicalSizeBytes = fi.Length,
                        StoredSizeBytes = stored.StoredSizeBytes,
                        IsEncrypted = stored.IsEncrypted,
                        ProtectedRefJson = _protector.ProtectString(stored.OpaqueReference),
                        ReferenceCount = 1,
                        Status = "active",
                        LastVerifiedAt = now,
                        CreatedAt = now,
                        UpdatedAt = now
                    };
                    db.PhysicalObjects.Add(linkedPhys);
                }

                createdEntry = new FileEntryEntity
                {
                    Id = Guid.NewGuid(),
                    OwnerId = userId,
                    Name = fileName,
                    FolderPath = normFolder,
                    SizeBytes = fi.Length,
                    MimeType = mime,
                    Sha256Hash = sha256Hex,
                    Status = "active",
                    Version = 1,
                    CreatedAt = now,
                    UpdatedAt = now
                };

                db.Files.Add(createdEntry);
                db.FileObjectReferences.Add(new FileObjectReferenceEntity
                {
                    Id = Guid.NewGuid(),
                    FileEntryId = createdEntry.Id,
                    PhysicalStorageObjectId = linkedPhys.Id,
                    OwnerId = userId,
                    CreatedAt = now
                });

                db.AuditEvents.Add(new AuditEventEntity
                {
                    Id = Guid.NewGuid(),
                    UserId = userId,
                    Category = "file",
                    Action = "upload",
                    Summary = $"Uploaded '{fileName}' ({ByteFormatter.Format(fi.Length)}).",
                    TargetId = createdEntry.Id.ToString(),
                    CreatedAt = now
                });

                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
            catch
            {
                // DB commit failed — roll back the newly written physical blob to avoid orphans.
                await provider.DeleteAsync(stored.OpaqueReference, CancellationToken.None);
                throw;
            }
            finally
            {
                _catalogLock.Release();
            }

            if (duplicateRefToDelete is not null)
            {
                await provider.DeleteAsync(duplicateRefToDelete, CancellationToken.None);
            }

            await FinalizeTransferAsync(transferId, fi.Length, "completed", null, ct);
            createdEntry.ObjectReference = new FileObjectReferenceEntity { PhysicalObject = linkedPhys };
            return Result<CloudFileItem>.Success(MapFile(createdEntry));
        }
        catch (OperationCanceledException)
        {
            await FinalizeTransferAsync(transferId, 0, "cancelled", "Upload cancelled.", CancellationToken.None);
            return Result<CloudFileItem>.Failure(ErrorKind.Cancelled, "Upload cancelled.");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "UploadFileAsync failed for '{FileName}'.", fileName);
            await FinalizeTransferAsync(transferId, 0, "failed", ex.Message, CancellationToken.None);
            return Result<CloudFileItem>.Failure(ErrorKind.Storage, $"Upload failed: {ex.Message}");
        }
    }

    public async Task<Result<long>> DownloadFileAsync(
        Guid userId,
        InternalFileId fileId,
        string destinationPath,
        IProgress<UploadProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        FileEntryEntity? file;
        PhysicalStorageObjectEntity? phys;
        await using (var db = _dbFactory.CreateDbContext())
        {
            file = await db.Files.AsNoTracking()
                .Include(f => f.ObjectReference)
                    .ThenInclude(r => r!.PhysicalObject)
                .FirstOrDefaultAsync(f => f.Id == fileId.Value && f.OwnerId == userId, ct);
            phys = file?.ObjectReference?.PhysicalObject;
        }

        if (file is null || phys is null)
        {
            return Result<long>.Failure(ErrorKind.NotFound, "File not found.");
        }

        var opaqueRef = _protector.UnprotectString(phys.ProtectedRefJson);
        if (string.IsNullOrWhiteSpace(opaqueRef))
        {
            return Result<long>.Failure(ErrorKind.Integrity, "Stored file reference could not be decrypted with the current Windows profile.");
        }

        var provider = _router.GetProvider(phys.ProviderKey);
        var transferId = Guid.NewGuid();
        await RecordTransferStartAsync(transferId, userId, "download", file.Name, file.FolderPath, phys.ProviderKey, file.SizeBytes, DateTimeOffset.UtcNow, ct);

        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var tempDest = destinationPath + $".part_{Guid.NewGuid():N}";

        try
        {
            var sw = Stopwatch.StartNew();
            var prog = progress is null
                ? null
                : new Progress<long>(read =>
                {
                    var elapsed = Math.Max(0.05, sw.Elapsed.TotalSeconds);
                    progress.Report(new UploadProgressSnapshot(read, file.SizeBytes, read / elapsed));
                });

            Result<long> readRes;
            await using (var outFs = new FileStream(tempDest, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            {
                readRes = await provider.ReadToAsync(opaqueRef, phys.IsEncrypted, phys.Sha256Hash, outFs, prog, ct);
                await outFs.FlushAsync(ct);
            }

            if (!readRes.IsSuccess)
            {
                SafeDelete(tempDest);
                var status = readRes.Error?.Kind == ErrorKind.Cancelled ? "cancelled" : "failed";
                await FinalizeTransferAsync(transferId, 0, status, readRes.Error?.Message, ct);
                return Result<long>.Failure(readRes.Error!.Kind, readRes.Error.Message);
            }

            File.Move(tempDest, destinationPath, overwrite: true);
            await FinalizeTransferAsync(transferId, readRes.Value, "completed", null, ct);
            return Result<long>.Success(readRes.Value);
        }
        catch (OperationCanceledException)
        {
            SafeDelete(tempDest);
            await FinalizeTransferAsync(transferId, 0, "cancelled", "Download cancelled.", CancellationToken.None);
            return Result<long>.Failure(ErrorKind.Cancelled, "Download cancelled.");
        }
        catch (Exception ex)
        {
            SafeDelete(tempDest);
            await FinalizeTransferAsync(transferId, 0, "failed", ex.Message, CancellationToken.None);
            return Result<long>.Failure(ErrorKind.Storage, $"Download failed: {ex.Message}");
        }
    }

    public async Task<Result<CloudFileItem>> RenameFileAsync(Guid userId, InternalFileId fileId, string newName, CancellationToken ct = default)
    {
        var clean = (newName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(clean) || clean.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return Result<CloudFileItem>.Failure(ErrorKind.Validation, "File name contains invalid characters or is empty.");
        }

        await using var db = _dbFactory.CreateDbContext();
        var file = await db.Files
            .Include(f => f.ObjectReference)
                .ThenInclude(r => r!.PhysicalObject)
            .FirstOrDefaultAsync(f => f.Id == fileId.Value && f.OwnerId == userId, ct);

        if (file is null) return Result<CloudFileItem>.Failure(ErrorKind.NotFound, "File not found.");

        file.Name = clean;
        file.MimeType = GuessMimeType(clean);
        file.Version += 1;
        file.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        return Result<CloudFileItem>.Success(MapFile(file));
    }

    public async Task<Result<CloudFileItem>> MoveFileAsync(Guid userId, InternalFileId fileId, string targetFolderPath, CancellationToken ct = default)
    {
        var norm = NormalizeFolderPath(targetFolderPath);
        await using var db = _dbFactory.CreateDbContext();
        var file = await db.Files
            .Include(f => f.ObjectReference)
                .ThenInclude(r => r!.PhysicalObject)
            .FirstOrDefaultAsync(f => f.Id == fileId.Value && f.OwnerId == userId, ct);

        if (file is null) return Result<CloudFileItem>.Failure(ErrorKind.NotFound, "File not found.");

        await EnsureFolderHierarchyAsync(db, userId, norm, ct);
        file.FolderPath = norm;
        file.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        return Result<CloudFileItem>.Success(MapFile(file));
    }

    public async Task<Result<CloudFileItem>> SetFavoriteAsync(Guid userId, InternalFileId fileId, bool isFavorite, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var file = await db.Files
            .Include(f => f.ObjectReference)
                .ThenInclude(r => r!.PhysicalObject)
            .FirstOrDefaultAsync(f => f.Id == fileId.Value && f.OwnerId == userId, ct);

        if (file is null) return Result<CloudFileItem>.Failure(ErrorKind.NotFound, "File not found.");

        file.IsFavorite = isFavorite;
        file.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return Result<CloudFileItem>.Success(MapFile(file));
    }

    public async Task<Result> MoveToTrashAsync(Guid userId, InternalFileId fileId, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var file = await db.Files.FirstOrDefaultAsync(f => f.Id == fileId.Value && f.OwnerId == userId, ct);
        if (file is null) return Result.Failure(ErrorKind.NotFound, "File not found.");

        var now = DateTimeOffset.UtcNow;
        file.Status = "trashed";
        file.DeletedAt = now;
        file.UpdatedAt = now;
        db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Category = "file",
            Action = "trashed",
            Summary = $"Moved '{file.Name}' to Trash.",
            TargetId = file.Id.ToString(),
            CreatedAt = now
        });
        await db.SaveChangesAsync(ct);
        return Result.Success();
    }

    public async Task<Result> RestoreFromTrashAsync(Guid userId, InternalFileId fileId, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var file = await db.Files.FirstOrDefaultAsync(f => f.Id == fileId.Value && f.OwnerId == userId, ct);
        if (file is null) return Result.Failure(ErrorKind.NotFound, "File not found.");

        file.Status = "active";
        file.DeletedAt = null;
        file.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return Result.Success();
    }

    public async Task<Result> DeletePermanentlyAsync(Guid userId, InternalFileId fileId, CancellationToken ct = default)
    {
        string? providerToPurge = null;
        string? protectedRefToPurge = null;
        Guid? physIdToPurge = null;

        await _catalogLock.WaitAsync(ct);
        try
        {
            await using var db = _dbFactory.CreateDbContext();
            await using var tx = await db.Database.BeginTransactionAsync(ct);

            var file = await db.Files
                .Include(f => f.ObjectReference)
                    .ThenInclude(r => r!.PhysicalObject)
                .FirstOrDefaultAsync(f => f.Id == fileId.Value && f.OwnerId == userId, ct);

            if (file is null) return Result.Failure(ErrorKind.NotFound, "File not found.");

            var fileName = file.Name;
            var objRef = file.ObjectReference;
            var phys = objRef?.PhysicalObject;

            if (objRef is not null)
            {
                db.FileObjectReferences.Remove(objRef);
            }
            db.Files.Remove(file);

            if (phys is not null)
            {
                // Atomic decrement guarded against going negative (plus DB CHECK constraint).
                var remainingRefs = await db.FileObjectReferences
                    .CountAsync(r => r.PhysicalStorageObjectId == phys.Id && r.FileEntryId != file.Id, ct);
                phys.ReferenceCount = Math.Max(0, remainingRefs);
                phys.UpdatedAt = DateTimeOffset.UtcNow;

                if (phys.ReferenceCount == 0)
                {
                    phys.Status = "pending_delete";
                    providerToPurge = phys.ProviderKey;
                    protectedRefToPurge = phys.ProtectedRefJson;
                    physIdToPurge = phys.Id;
                }
            }

            db.AuditEvents.Add(new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                Category = "file",
                Action = "deleted_permanent",
                Summary = $"Permanently deleted '{fileName}'.",
                TargetId = fileId.Value.ToString(),
                CreatedAt = DateTimeOffset.UtcNow
            });

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        finally
        {
            _catalogLock.Release();
        }

        // Purge physical blob outside DB transaction only when refcount reached 0.
        if (physIdToPurge.HasValue && providerToPurge is not null && protectedRefToPurge is not null)
        {
            var plainRef = _protector.UnprotectString(protectedRefToPurge);
            if (!string.IsNullOrWhiteSpace(plainRef))
            {
                var delRes = await _router.GetProvider(providerToPurge).DeleteAsync(plainRef, CancellationToken.None);
                if (delRes.IsSuccess)
                {
                    await _catalogLock.WaitAsync(CancellationToken.None);
                    try
                    {
                        await using var db = _dbFactory.CreateDbContext();
                        var p = await db.PhysicalObjects.FirstOrDefaultAsync(x => x.Id == physIdToPurge.Value && x.ReferenceCount == 0);
                        if (p is not null)
                        {
                            db.PhysicalObjects.Remove(p);
                            await db.SaveChangesAsync();
                        }
                    }
                    finally
                    {
                        _catalogLock.Release();
                    }
                }
            }
        }

        return Result.Success();
    }

    public async Task<Result<int>> EmptyTrashAsync(Guid userId, CancellationToken ct = default)
    {
        List<Guid> trashedIds;
        await using (var db = _dbFactory.CreateDbContext())
        {
            trashedIds = await db.Files.AsNoTracking()
                .Where(f => f.OwnerId == userId && f.Status == "trashed")
                .Select(f => f.Id)
                .ToListAsync(ct);
        }

        var count = 0;
        foreach (var id in trashedIds)
        {
            var res = await DeletePermanentlyAsync(userId, new InternalFileId(id), ct);
            if (res.IsSuccess) count++;
        }
        return Result<int>.Success(count);
    }

    public async Task<Result<IReadOnlyList<FolderItem>>> ListFoldersAsync(Guid userId, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var rows = await db.Folders.AsNoTracking()
            .Where(f => f.OwnerId == userId)
            .OrderBy(f => f.Path)
            .ToListAsync(ct);
        return Result<IReadOnlyList<FolderItem>>.Success(
            rows.Select(f => new FolderItem(f.Id, f.Path, f.Name, f.ParentPath, f.CreatedAt)).ToList());
    }

    public async Task<Result<FolderItem>> CreateFolderAsync(Guid userId, string folderPath, CancellationToken ct = default)
    {
        var norm = NormalizeFolderPath(folderPath);
        if (norm == "/") return Result<FolderItem>.Failure(ErrorKind.Validation, "Root folder already exists.");

        await using var db = _dbFactory.CreateDbContext();
        await EnsureFolderHierarchyAsync(db, userId, norm, ct);
        await db.SaveChangesAsync(ct);

        var created = await db.Folders.AsNoTracking().FirstAsync(f => f.OwnerId == userId && f.Path == norm, ct);
        return Result<FolderItem>.Success(new FolderItem(created.Id, created.Path, created.Name, created.ParentPath, created.CreatedAt));
    }

    public async Task<Result> DeleteFolderAsync(Guid userId, string folderPath, CancellationToken ct = default)
    {
        var norm = NormalizeFolderPath(folderPath);
        if (norm == "/") return Result.Failure(ErrorKind.Validation, "Cannot delete root folder.");

        await using var db = _dbFactory.CreateDbContext();
        var hasFiles = await db.Files.AnyAsync(f => f.OwnerId == userId && (f.FolderPath == norm || f.FolderPath.StartsWith(norm + "/")), ct);
        if (hasFiles)
        {
            return Result.Failure(ErrorKind.Conflict, "Folder is not empty. Move or delete its files first.");
        }

        var folders = await db.Folders.Where(f => f.OwnerId == userId && (f.Path == norm || f.Path.StartsWith(norm + "/"))).ToListAsync(ct);
        db.Folders.RemoveRange(folders);
        await db.SaveChangesAsync(ct);
        return Result.Success();
    }

    public async Task<Result<IReadOnlyList<FileShareGrant>>> ListSharesAsync(Guid userId, InternalFileId fileId, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var owned = await db.Files.AsNoTracking().AnyAsync(f => f.Id == fileId.Value && f.OwnerId == userId, ct);
        if (!owned) return Result<IReadOnlyList<FileShareGrant>>.Failure(ErrorKind.NotFound, "File not found.");

        var shares = await db.Shares.AsNoTracking()
            .Where(s => s.FileEntryId == fileId.Value && s.RevokedAt == null)
            .ToListAsync(ct);

        return Result<IReadOnlyList<FileShareGrant>>.Success(
            shares.OrderByDescending(s => s.CreatedAt)
                .Select(s => new FileShareGrant(s.Id, new InternalFileId(s.FileEntryId), s.GranteeEmail, s.GranteeName, s.Permission, s.ExpiresAt, s.RevokedAt, s.CreatedAt)).ToList());
    }

    public async Task<Result<FileShareGrant>> ShareFileAsync(Guid userId, InternalFileId fileId, string granteeEmail, string permission, DateTimeOffset? expiresAt = null, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var owned = await db.Files.AsNoTracking().AnyAsync(f => f.Id == fileId.Value && f.OwnerId == userId, ct);
        if (!owned) return Result<FileShareGrant>.Failure(ErrorKind.NotFound, "File not found.");

        var cleanEmail = granteeEmail.Trim().ToLowerInvariant();
        var grant = new LocalShareGrantEntity
        {
            Id = Guid.NewGuid(),
            FileEntryId = fileId.Value,
            GranteeEmail = cleanEmail,
            GranteeName = cleanEmail.Split('@')[0],
            Permission = string.IsNullOrWhiteSpace(permission) ? "read" : permission.Trim().ToLowerInvariant(),
            ExpiresAt = expiresAt,
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.Shares.Add(grant);
        await db.SaveChangesAsync(ct);

        return Result<FileShareGrant>.Success(new FileShareGrant(
            grant.Id, new InternalFileId(grant.FileEntryId), grant.GranteeEmail, grant.GranteeName, grant.Permission, grant.ExpiresAt, grant.RevokedAt, grant.CreatedAt));
    }

    public async Task<Result> RevokeShareAsync(Guid userId, InternalFileId fileId, Guid shareId, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var grant = await db.Shares
            .Include(s => s.FileEntry)
            .FirstOrDefaultAsync(s => s.Id == shareId && s.FileEntryId == fileId.Value && s.FileEntry.OwnerId == userId, ct);

        if (grant is null) return Result.Failure(ErrorKind.NotFound, "Share record not found.");

        grant.RevokedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return Result.Success();
    }

    public async Task<Result<StorageUsageSummary>> GetStorageUsageAsync(Guid userId, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var user = await db.LocalUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return Result<StorageUsageSummary>.Failure(ErrorKind.NotFound, "User not found.");

        var activeFiles = await db.Files.AsNoTracking().Where(f => f.OwnerId == userId && f.Status == "active").ToListAsync(ct);
        var trashedCount = await db.Files.AsNoTracking().CountAsync(f => f.OwnerId == userId && f.Status == "trashed", ct);
        var logicalUsed = activeFiles.Sum(f => f.SizeBytes);

        var physObjects = await db.PhysicalObjects.AsNoTracking().Where(p => p.Status == "active").ToListAsync(ct);
        var physUsed = physObjects.Sum(p => p.LogicalSizeBytes);
        var saved = Math.Max(0, logicalUsed - physUsed);

        var activeProvider = await _router.GetActiveProviderAsync(ct);
        var ready = await activeProvider.IsConfiguredAsync(ct);

        return Result<StorageUsageSummary>.Success(new StorageUsageSummary(
            user.StorageQuotaBytes,
            logicalUsed,
            physUsed,
            saved,
            activeFiles.Count,
            trashedCount,
            physObjects.Count,
            activeProvider.ProviderKey,
            ready));
    }

    private static async Task EnsureFolderHierarchyAsync(CloudVaultDbContext db, Guid userId, string normalizedPath, CancellationToken ct)
    {
        if (normalizedPath == "/")
        {
            if (!await db.Folders.AnyAsync(f => f.OwnerId == userId && f.Path == "/", ct))
            {
                db.Folders.Add(new FolderEntryEntity { Id = Guid.NewGuid(), OwnerId = userId, Path = "/", Name = "Home", ParentPath = "/", CreatedAt = DateTimeOffset.UtcNow });
            }
            return;
        }

        var parts = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = "";
        var parent = "/";
        foreach (var part in parts)
        {
            current += "/" + part;
            if (!await db.Folders.AnyAsync(f => f.OwnerId == userId && f.Path == current, ct))
            {
                db.Folders.Add(new FolderEntryEntity
                {
                    Id = Guid.NewGuid(),
                    OwnerId = userId,
                    Path = current,
                    Name = part,
                    ParentPath = parent,
                    CreatedAt = DateTimeOffset.UtcNow
                });
            }
            parent = current;
        }
    }

    public static string NormalizeFolderPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Trim() == "/") return "/";
        var cleaned = raw.Replace('\\', '/').Trim();
        var parts = cleaned.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => p is not "." and not ".." && p.Length > 0);
        var joined = "/" + string.Join('/', parts);
        return joined.Length == 0 ? "/" : joined;
    }

    private static CloudFileItem MapFile(FileEntryEntity f) => new(
        new InternalFileId(f.Id),
        f.Name,
        f.FolderPath,
        f.SizeBytes,
        f.MimeType,
        f.Status,
        f.Version,
        true,
        f.IsFavorite,
        f.ObjectReference?.PhysicalObject?.ProviderKey ?? StorageProviderKeys.RemoteRelay,
        f.ObjectReference?.PhysicalObject?.IsEncrypted ?? false,
        f.Sha256Hash,
        new AccessPolicySummary(f.Visibility, f.AllowSharing, f.MaxShareCount),
        f.CreatedAt,
        f.UpdatedAt,
        f.DeletedAt);

    private static string GuessMimeType(string fileName) => MimeTypeResolver.Resolve(fileName);

    private static void SafeDelete(string path) => TelegramBotSupport.SafeDeleteFile(path);
}
