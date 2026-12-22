namespace CloudVault.Tests;

using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using CloudVault.Application.Services;
using CloudVault.Domain.Common;
using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;
using CloudVault.Domain.ValueObjects;
using CloudVault.Infrastructure.Configuration;
using CloudVault.Infrastructure.DependencyInjection;
using CloudVault.Infrastructure.Persistence;
using CloudVault.Infrastructure.Security;
using CloudVault.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

public sealed class Phase2ArchitectureAndBenchmarkTests
{
    private readonly ITestOutputHelper _output;

    public Phase2ArchitectureAndBenchmarkTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"cv_p2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryCleanup(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Ignore transient SQLite handle release delays on Windows.
        }
    }

    [Fact]
    public void DI_Container_Builds_With_ValidateOnBuild_And_Resolves_All_Core_Services()
    {
        var tempDir = CreateTempDir();
        try
        {
            var sc = new ServiceCollection();
            sc.AddApplication();
            sc.AddInfrastructure(dataRootOverride: tempDir, isArabicResolver: () => false);

            using var sp = sc.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateScopes = true,
                ValidateOnBuild = true
            });

            // Domain / Application contracts
            Assert.NotNull(sp.GetRequiredService<OneTimeCodeManager>());
            Assert.NotNull(sp.GetRequiredService<SessionService>());
            Assert.NotNull(sp.GetRequiredService<FileManagerService>());
            Assert.NotNull(sp.GetRequiredService<ILocalAuthService>());
            Assert.NotNull(sp.GetRequiredService<IFileCatalogService>());
            Assert.NotNull(sp.GetRequiredService<IDeduplicationIntegrityService>());
            Assert.NotNull(sp.GetRequiredService<IStorageProviderRouter>());
            Assert.NotNull(sp.GetRequiredService<IStorageSettingsService>());
            Assert.NotNull(sp.GetRequiredService<ISmartShareService>());
            Assert.NotNull(sp.GetRequiredService<IDevicePresenceService>());
            Assert.NotNull(sp.GetRequiredService<IVaultSyncService>());
            Assert.NotNull(sp.GetRequiredService<IRemotePairingService>());
            Assert.NotNull(sp.GetRequiredService<ILocalDatabaseMaintenance>());
            Assert.NotNull(sp.GetRequiredService<IAppPreferencesStore>());

            // Decomposed Infrastructure singletons share the exact same instances
            var writeLock1 = sp.GetRequiredService<CatalogWriteLock>();
            var writeLock2 = sp.GetRequiredService<CatalogWriteLock>();
            Assert.Same(writeLock1, writeLock2);

            var history1 = sp.GetRequiredService<TransferHistoryRepository>();
            var history2 = sp.GetRequiredService<TransferHistoryRepository>();
            Assert.Same(history1, history2);

            var integrity1 = sp.GetRequiredService<FileIntegrityService>();
            var integrity2 = sp.GetRequiredService<IDeduplicationIntegrityService>();
            Assert.Same(integrity1, integrity2);

            var catalog1 = sp.GetRequiredService<FileCatalogService>();
            var catalog2 = sp.GetRequiredService<IFileCatalogService>();
            Assert.Same(catalog1, catalog2);

            // Catalog and Integrity are distinct cohesive services (not monolithic God class)
            Assert.NotSame(catalog1, integrity1);
        }
        finally
        {
            TryCleanup(tempDir);
        }
    }

    [Fact]
    public async Task Decomposed_TransferHistoryRepository_And_FileIntegrityService_Work_EndToEnd()
    {
        var tempDir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(tempDir, "cloudvault.db");
            var dbFactory = new SqliteDbContextFactory(dbPath);
            var maintenance = new LocalDatabaseMaintenanceService(new LocalPaths(tempDir), dbFactory);
            await maintenance.InitializeAsync();

            var userId = Guid.NewGuid();
            await using (var db = dbFactory.CreateDbContext())
            {
                db.LocalUsers.Add(new LocalUserEntity
                {
                    Id = userId,
                    Name = "Phase2 Tester",
                    Email = "p2@cloudvault.local",
                    Role = "owner",
                    PasswordHash = "hash",
                    StorageQuotaBytes = 0,
                    CreatedAt = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync();
            }

            var repo = new TransferHistoryRepository(dbFactory);
            var t1 = Guid.NewGuid();
            var t2 = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;

            await repo.RecordTransferStartAsync(t1, userId, "upload", "photo.png", "/", "telegram", 1024, now.AddSeconds(-10), CancellationToken.None);
            await repo.RecordTransferStartAsync(t2, userId, "download", "doc.txt", "/", "telegram", 2048, now.AddSeconds(-5), CancellationToken.None);
            await repo.FinalizeTransferAsync(t1, 1024, "completed", null, CancellationToken.None);
            // Leave t2 in_progress to test FileIntegrityService recovery!

            var page = await repo.QueryTransferHistoryPageAsync(userId, new TransferPageRequest(PageSize: 10, IncludeTotalCount: true));
            Assert.True(page.IsSuccess);
            Assert.Equal(2, page.Value!.TotalCount);
            Assert.Equal("download", page.Value.Items[0].Direction);

            // Standalone FileIntegrityService recovers interrupted transfer t2
            var protector = new DpapiSecretProtector();
            var router = new FakeRouter();
            var integrity = new FileIntegrityService(dbFactory, router, protector, new CatalogWriteLock());
            var recovered = await integrity.RecoverInterruptedOperationsAsync();
            Assert.True(recovered.IsSuccess);
            Assert.Equal(1, recovered.Value);

            // Delete single completed entry & clear uploads
            var del = await repo.DeleteTransferHistoryItemAsync(userId, t2);
            Assert.True(del.IsSuccess);
            var clr = await repo.ClearTransferHistoryAsync(userId, "upload");
            Assert.True(clr.IsSuccess);

            var after = await repo.QueryTransferHistoryPageAsync(userId, new TransferPageRequest(PageSize: 10, IncludeTotalCount: true));
            Assert.True(after.IsSuccess);
            Assert.Equal(0, after.Value!.TotalCount);
        }
        finally
        {
            TryCleanup(tempDir);
        }
    }

    [Fact]
    public async Task Decomposed_Catalog_Handles_Concurrent_Deletes_Without_Negative_RefCount()
    {
        var tempDir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(tempDir, "cloudvault.db");
            var dbFactory = new SqliteDbContextFactory(dbPath);
            var maintenance = new LocalDatabaseMaintenanceService(new LocalPaths(tempDir), dbFactory);
            await maintenance.InitializeAsync();

            var userId = Guid.NewGuid();
            await using (var db = dbFactory.CreateDbContext())
            {
                db.LocalUsers.Add(new LocalUserEntity
                {
                    Id = userId,
                    Name = "Concurrency User",
                    Email = "conc@cloudvault.local",
                    Role = "owner",
                    PasswordHash = "hash",
                    StorageQuotaBytes = 0,
                    CreatedAt = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync();
            }

            var sharedLock = new CatalogWriteLock();
            var history = new TransferHistoryRepository(dbFactory);
            var protector = new DpapiSecretProtector();
            var router = new FakeRouter();
            var catalog = new FileCatalogService(dbFactory, router, protector, history, sharedLock);

            // Create 1 source file and upload 8 logical copies (deduplicated to 1 physical object)
            var srcFile = Path.Combine(tempDir, "same.bin");
            await File.WriteAllBytesAsync(srcFile, RandomNumberGenerator.GetBytes(8192));

            var ids = new List<InternalFileId>();
            for (var i = 0; i < 8; i++)
            {
                var up = await catalog.UploadFileAsync(userId, srcFile, $"/f{i}");
                Assert.True(up.IsSuccess, up.Error?.Message);
                ids.Add(up.Value!.Id);
            }

            // Delete all 8 concurrently
            var tasks = ids.Select(id => Task.Run(() => catalog.DeletePermanentlyAsync(userId, id))).ToArray();
            var results = await Task.WhenAll(tasks);
            Assert.All(results, r => Assert.True(r.IsSuccess, r.Error?.Message));

            await using (var db = dbFactory.CreateDbContext())
            {
                Assert.Equal(0, await db.Files.CountAsync());
                Assert.Equal(0, await db.PhysicalObjects.CountAsync());
            }
            Assert.Equal(1, router.Provider.DeleteCalls);
        }
        finally
        {
            TryCleanup(tempDir);
        }
    }

    [Fact]
    public async Task Security_No_Plaintext_Secret_Persisted_With_Shamir_And_BotAnchor()
    {
        var masterKey = RandomNumberGenerator.GetBytes(32);
        var botToken = "FAKE-TEST-TOKEN-NOT-REAL-0001";
        var chatId = "123456789";

        var shares = ShamirSecretSharing.Split(masterKey, threshold: 2, totalShares: 3);
        Assert.Equal(3, shares.Length);
        foreach (var s in shares)
        {
            Assert.False(s.Data.AsSpan().SequenceEqual(masterKey));
        }

        // Verify any 2-of-3 pairs reconstruct identically
        Assert.Equal(masterKey, ShamirSecretSharing.Combine(new[] { shares[0], shares[1] }));
        Assert.Equal(masterKey, ShamirSecretSharing.Combine(new[] { shares[0], shares[2] }));
        Assert.Equal(masterKey, ShamirSecretSharing.Combine(new[] { shares[1], shares[2] }));

        // Verify Bot-Anchored Wrap never contains plaintext master key bytes
        var wrapped = ShamirSecretSharing.WrapMasterKeyWithAnchor(masterKey, botToken, chatId);
        var wrappedBytes = Convert.FromBase64String(wrapped);
        Assert.Equal(84, wrappedBytes.Length);
        Assert.Equal(-1, wrappedBytes.AsSpan().IndexOf(masterKey));

        var unwrapped = ShamirSecretSharing.UnwrapMasterKeyWithAnchor(wrapped, botToken, chatId);
        Assert.Equal(masterKey, unwrapped);

        // Wrong chatId must fail authenticated decryption
        Assert.ThrowsAny<CryptographicException>(() => ShamirSecretSharing.UnwrapMasterKeyWithAnchor(wrapped, botToken, "999999999"));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Performance_Benchmarks_Real_Measurements()
    {
        var tempDir = CreateTempDir();
        try
        {
            // 1. Keyset vs OFFSET Pagination on 2,000 SQLite rows
            var dbPath = Path.Combine(tempDir, "bench.db");
            var dbFactory = new SqliteDbContextFactory(dbPath);
            var maintenance = new LocalDatabaseMaintenanceService(new LocalPaths(tempDir), dbFactory);
            await maintenance.InitializeAsync();

            var userId = Guid.NewGuid();
            const int totalRows = 2000;
            const int pageSize = 100;
            var baseTs = DateTimeOffset.UtcNow.AddDays(-10);

            await using (var db = dbFactory.CreateDbContext())
            {
                db.LocalUsers.Add(new LocalUserEntity
                {
                    Id = userId,
                    Name = "Bench User",
                    Email = "bench@cloudvault.local",
                    Role = "owner",
                    PasswordHash = "hash",
                    StorageQuotaBytes = 0,
                    CreatedAt = baseTs
                });

                var entries = new List<TransferHistoryEntity>(totalRows);
                for (var i = 0; i < totalRows; i++)
                {
                    var ts = baseTs.AddSeconds(i);
                    var name = $"file_{i:D5}.{(i % 3 == 0 ? "png" : i % 3 == 1 ? "txt" : "mp4")}";
                    entries.Add(new TransferHistoryEntity
                    {
                        Id = Guid.NewGuid(),
                        UserId = userId,
                        Direction = i % 2 == 0 ? "upload" : "download",
                        FileName = name,
                        FolderPath = "/",
                        ProviderKey = StorageProviderKeys.RemoteRelay,
                        TotalBytes = 1024 + i,
                        TransferredBytes = 1024 + i,
                        Status = "completed",
                        FileCategory = FileCategoryClassifier.Classify(name),
                        StartedAtMs = ts.ToUnixTimeMilliseconds(),
                        StartedAt = ts,
                        CompletedAt = ts.AddMilliseconds(50)
                    });
                }
                db.TransferHistory.AddRange(entries);
                await db.SaveChangesAsync();
            }

            var repo = new TransferHistoryRepository(dbFactory);
            // Warm up
            var p1 = await repo.QueryTransferHistoryPageAsync(userId, new TransferPageRequest(PageSize: pageSize, IncludeTotalCount: true));
            Assert.True(p1.IsSuccess);
            var cursor = p1.Value!.NextCursor;
            for (var p = 2; p <= 14; p++)
            {
                var step = await repo.QueryTransferHistoryPageAsync(userId, new TransferPageRequest(PageSize: pageSize, AfterCursor: cursor, IncludeTotalCount: false));
                cursor = step.Value!.NextCursor;
            }

            var sw = Stopwatch.StartNew();
            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var keysetPage = await repo.QueryTransferHistoryPageAsync(userId, new TransferPageRequest(PageSize: pageSize, AfterCursor: cursor, IncludeTotalCount: false));
            var keysetAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            sw.Stop();
            var keysetMs = sw.Elapsed.TotalMilliseconds;
            Assert.True(keysetPage.IsSuccess);
            Assert.Equal("keyset_forward", keysetPage.Value!.EngineUsed);

            sw.Restart();
            allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var offsetPage = await repo.QueryTransferHistoryPageAsync(userId, new TransferPageRequest(PageSize: pageSize, OffsetOverride: 14 * pageSize, IncludeTotalCount: false));
            var offsetAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            sw.Stop();
            var offsetMs = sw.Elapsed.TotalMilliseconds;
            Assert.True(offsetPage.IsSuccess);
            Assert.Equal("indexed_jump", offsetPage.Value!.EngineUsed);

            // 2. SHA-256 streaming hash (16 MB)
            var payload = RandomNumberGenerator.GetBytes(16 * 1024 * 1024);
            using var ms = new MemoryStream(payload, writable: false);
            sw.Restart();
            var hash = await SHA256.HashDataAsync(ms);
            sw.Stop();
            var shaMs = sw.Elapsed.TotalMilliseconds;
            var shaThroughput = 16.0 / Math.Max(0.0001, sw.Elapsed.TotalSeconds);
            Assert.Equal(32, hash.Length);

            // 3. AES-256-GCM encrypt/decrypt round-trip (16 MB)
            var key = RandomNumberGenerator.GetBytes(32);
            var nonce = RandomNumberGenerator.GetBytes(12);
            var cipher = new byte[payload.Length];
            var tag = new byte[16];
            var plainOut = new byte[payload.Length];
            using (var gcm = new AesGcm(key, 16))
            {
                sw.Restart();
                gcm.Encrypt(nonce, payload, cipher, tag);
                sw.Stop();
                var gcmEncMbps = 16.0 / Math.Max(0.0001, sw.Elapsed.TotalSeconds);

                sw.Restart();
                gcm.Decrypt(nonce, cipher, tag, plainOut);
                sw.Stop();
                var gcmDecMbps = 16.0 / Math.Max(0.0001, sw.Elapsed.TotalSeconds);
                Assert.Equal(payload[0], plainOut[0]);

                // 4. Shamir 2-of-3 split + combine (100 iterations)
                sw.Restart();
                for (var i = 0; i < 100; i++)
                {
                    var sh = ShamirSecretSharing.Split(key, 2, 3);
                    var rec = ShamirSecretSharing.Combine(new[] { sh[0], sh[2] });
                    Assert.Equal(key[0], rec[0]);
                }
                sw.Stop();
                var shamirUsPerOp = sw.Elapsed.TotalMicroseconds / 100.0;

                // 5. GZip + AES-256-GCM envelope (CVMAN01 / CVBK01 simulation on 1 MB metadata JSON)
                var meta = RandomNumberGenerator.GetBytes(1024 * 1024);
                sw.Restart();
                using var gzOut = new MemoryStream();
                using (var gz = new GZipStream(gzOut, CompressionLevel.Fastest, leaveOpen: true))
                {
                    gz.Write(meta, 0, meta.Length);
                }
                var compressed = gzOut.ToArray();
                var envCipher = new byte[compressed.Length];
                var envTag = new byte[16];
                gcm.Encrypt(nonce, compressed, envCipher, envTag);
                sw.Stop();
                var envMs = sw.Elapsed.TotalMilliseconds;

                _output.WriteLine($"BENCH_KEYSET_P15_MS={keysetMs:F3} ALLOC_BYTES={keysetAlloc}");
                _output.WriteLine($"BENCH_OFFSET_P15_MS={offsetMs:F3} ALLOC_BYTES={offsetAlloc}");
                _output.WriteLine($"BENCH_SHA256_16MB_MS={shaMs:F3} MBPS={shaThroughput:F1}");
                _output.WriteLine($"BENCH_AES256GCM_ENC_16MB_MBPS={gcmEncMbps:F1} DEC_MBPS={gcmDecMbps:F1}");
                _output.WriteLine($"BENCH_SHAMIR_2OF3_US_PER_OP={shamirUsPerOp:F1}");
                _output.WriteLine($"BENCH_CVMAN01_GZIP_GCM_1MB_MS={envMs:F3}");
            }
        }
        finally
        {
            TryCleanup(tempDir);
        }
    }

    private sealed class FakeRouter : IStorageProviderRouter
    {
        public FakeStorageProvider Provider { get; } = new();
        public string ActiveProviderKey => StorageProviderKeys.RemoteRelay;
        public Task<IStorageProvider> GetActiveProviderAsync(CancellationToken ct = default) => Task.FromResult<IStorageProvider>(Provider);
        public IStorageProvider GetProvider(string providerKey) => Provider;
        public Task<IReadOnlyList<StorageProviderOption>> GetProviderOptionsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<StorageProviderOption>>([new StorageProviderOption(Provider.ProviderKey, Provider.DisplayName, true, true, true, Provider.MaxUploadBytes)]);
    }

    private sealed class FakeStorageProvider : IStorageProvider
    {
        public string ProviderKey => StorageProviderKeys.RemoteRelay;
        public string DisplayName => "Fake Telegram";
        public bool SupportsEncryption => true;
        public long MaxUploadBytes => 50L * 1024 * 1024;
        public long MaxDownloadBytes => 20L * 1024 * 1024;
        public int DeleteCalls;
        private readonly Dictionary<string, byte[]> _blobs = new();

        public Task<bool> IsConfiguredAsync(CancellationToken ct = default) => Task.FromResult(true);

        public async Task<Result<StoredObjectDescriptor>> StoreAsync(
            Stream sourceStream,
            long declaredLength,
            string expectedSha256,
            bool encryptContent,
            IProgress<long>? bytesWritten = null,
            CancellationToken ct = default)
        {
            using var ms = new MemoryStream();
            await sourceStream.CopyToAsync(ms, ct);
            var key = $"fake:{Guid.NewGuid():N}";
            _blobs[key] = ms.ToArray();
            bytesWritten?.Report(declaredLength);
            return Result<StoredObjectDescriptor>.Success(new StoredObjectDescriptor(
                ProviderKey,
                key,
                ms.Length,
                expectedSha256,
                encryptContent));
        }

        public async Task<Result<long>> ReadToAsync(
            string opaqueReference,
            bool isEncrypted,
            string expectedSha256,
            Stream destinationStream,
            IProgress<long>? bytesRead = null,
            CancellationToken ct = default)
        {
            if (!_blobs.TryGetValue(opaqueReference, out var bytes))
                return Result<long>.Failure(ErrorKind.NotFound, "Not found");
            await destinationStream.WriteAsync(bytes, ct);
            bytesRead?.Report(bytes.Length);
            return Result<long>.Success(bytes.Length);
        }

        public Task<Result> DeleteAsync(string opaqueReference, CancellationToken ct = default)
        {
            Interlocked.Increment(ref DeleteCalls);
            _blobs.Remove(opaqueReference);
            return Task.FromResult(Result.Success());
        }

        public Task<Result<bool>> ExistsAsync(string opaqueReference, CancellationToken ct = default)
            => Task.FromResult(Result<bool>.Success(_blobs.ContainsKey(opaqueReference)));

        public Task<Result<bool>> VerifyIntegrityAsync(string opaqueReference, bool isEncrypted, string expectedSha256, CancellationToken ct = default)
            => Task.FromResult(_blobs.ContainsKey(opaqueReference)
                ? Result<bool>.Success(true)
                : Result<bool>.Failure(ErrorKind.NotFound, "Missing"));

        public Task<Result<ProviderHealthResult>> TestConnectionAsync(CancellationToken ct = default)
            => Task.FromResult(Result<ProviderHealthResult>.Success(new ProviderHealthResult(true, ProviderKey, "OK", 1)));
    }
}
