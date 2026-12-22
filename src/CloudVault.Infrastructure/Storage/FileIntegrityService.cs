namespace CloudVault.Infrastructure.Storage;

using CloudVault.Domain.Common;
using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;
using CloudVault.Domain.ValueObjects;
using CloudVault.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Standalone service responsible for SHA-256 physical object integrity checks,
/// reference-count reconciliation, orphan cleanup, and interrupted-transfer recovery.
/// </summary>
public sealed class FileIntegrityService : IDeduplicationIntegrityService
{
    private readonly ICloudVaultDbContextFactory _dbFactory;
    private readonly IStorageProviderRouter _router;
    private readonly ISecretProtector _protector;
    private readonly CatalogWriteLock _catalogLock;

    public FileIntegrityService(
        ICloudVaultDbContextFactory dbFactory,
        IStorageProviderRouter router,
        ISecretProtector protector,
        CatalogWriteLock? catalogLock = null)
    {
        _dbFactory = dbFactory;
        _router = router;
        _protector = protector;
        _catalogLock = catalogLock ?? new CatalogWriteLock();
    }

    public async Task<Result<IntegrityCheckReport>> RunIntegrityCheckAsync(
        bool repairReferenceCounts = true,
        CancellationToken ct = default)
    {
        var issues = new List<string>();
        var checkedCount = 0;
        var verifiedOk = 0;
        var missing = 0;
        var corrupted = 0;
        var orphaned = 0;
        var refMismatches = 0;

        var interruptedCleaned = (await RecoverInterruptedOperationsAsync(ct)).Value;

        await _catalogLock.WaitAsync(ct);
        try
        {
            await using var db = _dbFactory.CreateDbContext();
            var objects = await db.PhysicalObjects.ToListAsync(ct);

            foreach (var obj in objects)
            {
                checkedCount++;
                var actualRefCount = await db.FileObjectReferences
                    .CountAsync(r => r.PhysicalStorageObjectId == obj.Id, ct);
                if (obj.ReferenceCount != actualRefCount)
                {
                    refMismatches++;
                    issues.Add($"Refcount mismatch on {obj.Sha256Hash[..12]}: stored {obj.ReferenceCount}, actual {actualRefCount}.");
                    if (repairReferenceCounts)
                    {
                        obj.ReferenceCount = actualRefCount;
                    }
                }

                if (actualRefCount == 0)
                {
                    orphaned++;
                    issues.Add($"Orphaned physical object {obj.Sha256Hash[..12]} ({obj.ProviderKey}).");
                    continue;
                }

                var plainRef = _protector.UnprotectString(obj.ProtectedRefJson);
                if (string.IsNullOrWhiteSpace(plainRef))
                {
                    corrupted++;
                    obj.Status = "corrupted";
                    issues.Add($"Cannot decrypt reference metadata for {obj.Sha256Hash[..12]}.");
                    continue;
                }

                var provider = _router.GetProvider(obj.ProviderKey);
                var checkRes = await provider.VerifyIntegrityAsync(plainRef, obj.IsEncrypted, obj.Sha256Hash, ct);
                if (checkRes.IsSuccess)
                {
                    verifiedOk++;
                    obj.Status = "active";
                    obj.LastVerifiedAt = DateTimeOffset.UtcNow;
                }
                else if (checkRes.Error?.Kind == ErrorKind.NotFound)
                {
                    missing++;
                    obj.Status = "missing";
                    issues.Add($"Missing object {obj.Sha256Hash[..12]} ({obj.ProviderKey}).");
                }
                else
                {
                    corrupted++;
                    obj.Status = "corrupted";
                    issues.Add($"Corrupted object {obj.Sha256Hash[..12]}: {checkRes.Error?.Message}");
                }
            }

            await db.SaveChangesAsync(ct);
        }
        finally
        {
            _catalogLock.Release();
        }

        return Result<IntegrityCheckReport>.Success(new IntegrityCheckReport(
            checkedCount,
            verifiedOk,
            missing,
            corrupted,
            orphaned,
            refMismatches,
            interruptedCleaned,
            issues,
            DateTimeOffset.UtcNow));
    }

    public async Task<Result<int>> CleanupOrphanedObjectsAsync(CancellationToken ct = default)
    {
        var removed = 0;
        var toDelete = new List<(Guid Id, string ProviderKey, string? PlainRef)>();

        await _catalogLock.WaitAsync(ct);
        try
        {
            await using var db = _dbFactory.CreateDbContext();
            var objects = await db.PhysicalObjects.ToListAsync(ct);
            foreach (var obj in objects)
            {
                var actualCount = await db.FileObjectReferences
                    .CountAsync(r => r.PhysicalStorageObjectId == obj.Id, ct);
                if (actualCount == 0)
                {
                    toDelete.Add((obj.Id, obj.ProviderKey, _protector.UnprotectString(obj.ProtectedRefJson)));
                }
            }
        }
        finally
        {
            _catalogLock.Release();
        }

        foreach (var (id, providerKey, plainRef) in toDelete)
        {
            if (!string.IsNullOrWhiteSpace(plainRef))
            {
                await _router.GetProvider(providerKey).DeleteAsync(plainRef, ct);
            }

            await _catalogLock.WaitAsync(ct);
            try
            {
                await using var db = _dbFactory.CreateDbContext();
                var p = await db.PhysicalObjects.FirstOrDefaultAsync(x => x.Id == id, ct);
                if (p is not null && !await db.FileObjectReferences.AnyAsync(r => r.PhysicalStorageObjectId == id, ct))
                {
                    db.PhysicalObjects.Remove(p);
                    await db.SaveChangesAsync(ct);
                    removed++;
                }
            }
            finally
            {
                _catalogLock.Release();
            }
        }

        return Result<int>.Success(removed);
    }

    public async Task<Result<int>> RecoverInterruptedOperationsAsync(CancellationToken ct = default)
    {
        var cleaned = 0;
        await using var db = _dbFactory.CreateDbContext();
        var stale = await db.TransferHistory
            .Where(t => t.Status == "in_progress" || t.Status == "queued")
            .ToListAsync(ct);
        foreach (var t in stale)
        {
            t.Status = "interrupted";
            t.CompletedAt ??= DateTimeOffset.UtcNow;
            t.ErrorMessage ??= "Recovered after interruption.";
            cleaned++;
        }
        if (stale.Count > 0) await db.SaveChangesAsync(ct);
        return Result<int>.Success(cleaned);
    }
}
