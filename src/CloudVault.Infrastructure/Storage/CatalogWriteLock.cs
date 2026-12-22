namespace CloudVault.Infrastructure.Storage;

/// <summary>
/// Shared process-wide write gate synchronizing catalog mutations, reference counting,
/// orphan cleanup, and integrity verification so concurrent operations never race
/// or produce negative reference counts.
/// </summary>
public sealed class CatalogWriteLock : IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    public Task WaitAsync(CancellationToken ct = default) => _semaphore.WaitAsync(ct);

    public void Release() => _semaphore.Release();

    public void Dispose() => _semaphore.Dispose();
}
