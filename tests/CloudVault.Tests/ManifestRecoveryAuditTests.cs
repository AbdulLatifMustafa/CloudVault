namespace CloudVault.Tests;

using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudVault.Domain.Common;
using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;
using CloudVault.Infrastructure.Configuration;
using CloudVault.Infrastructure.Persistence;
using CloudVault.Infrastructure.Security;
using CloudVault.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

public sealed class ManifestRecoveryAuditTests
{
    private readonly ITestOutputHelper _output;

    public ManifestRecoveryAuditTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private sealed class AuditHarness : IDisposable
    {
        public string TempDir { get; }
        public LocalPaths Paths { get; }
        public SqliteDbContextFactory DbFactory { get; }
        public LocalDatabaseMaintenanceService Maintenance { get; }
        public DpapiSecretProtector Protector { get; }
        public LocalMasterKeyProvider KeyProvider { get; }
        public TransferHistoryRepository HistoryRepo { get; }
        public DevicePresenceService Presence { get; }
        public TelegramManifestSyncService Sync { get; }
        public FakeManifestServer Server { get; }
        public Guid UserId { get; }

        public AuditHarness(bool createMasterKey = true, FakeManifestServer? sharedServer = null)
        {
            TempDir = Path.Combine(Path.GetTempPath(), $"cv_audit_{Guid.NewGuid():N}");
            Directory.CreateDirectory(TempDir);
            Paths = new LocalPaths(TempDir);
            DbFactory = new SqliteDbContextFactory(Paths.DatabasePath);
            Maintenance = new LocalDatabaseMaintenanceService(Paths, DbFactory);
            Protector = new DpapiSecretProtector();
            KeyProvider = new LocalMasterKeyProvider(Paths.DataRootPath, Protector);
            if (createMasterKey) _ = KeyProvider.GetOrCreateMasterKey();
            HistoryRepo = new TransferHistoryRepository(DbFactory);
            Server = sharedServer ?? new FakeManifestServer();
            var http = new HttpClient(new StubHandler(Server.Handle));
            Presence = new DevicePresenceService(Paths, Protector, DbFactory, http);
            Sync = new TelegramManifestSyncService(http, DbFactory, Protector, KeyProvider, Presence, Paths, HistoryRepo);
            UserId = Guid.NewGuid();
        }

        public async Task InitAsync()
        {
            await Maintenance.InitializeAsync();
            await using var db = DbFactory.CreateDbContext();
            db.LocalUsers.Add(new LocalUserEntity
            {
                Id = UserId,
                Name = "Audit Owner",
                EmailNormalized = "audit@vault.local",
                Email = "audit@vault.local",
                PasswordHash = "hash",
                Role = "owner",
                StorageQuotaBytes = 0,
                CreatedAt = DateTimeOffset.UtcNow
            });
            db.StorageProviderConfigs.Update(new StorageProviderConfigEntity
            {
                ProviderKey = StorageProviderKeys.RemoteRelay,
                IsEnabled = true,
                IsActive = true,
                EncryptContent = true,
                EndpointUrl = "https://api.telegram.org",
                QuotaBytes = 0,
                ProtectedCredential = Protector.ProtectString("111222333:AAFakeAuditTokenForTestingOnly000001"),
                ProtectedDestination = Protector.ProtectString("-1001234567890"),
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        public void Dispose()
        {
            try
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                if (Directory.Exists(TempDir)) Directory.Delete(TempDir, recursive: true);
            }
            catch { }
        }
    }

    private sealed class FakeManifestServer
    {
        public byte[]? PinnedManifestBytes { get; set; }
        public string PinnedFileName { get; set; } = "cv_manifest.cvmn";
        public bool ReturnHttp500 { get; set; }
        public bool OmitPinnedMessage { get; set; }
        public int ApiCallCount { get; private set; }
        public int BlobDownloadCount { get; private set; }

        public Task<HttpResponseMessage> Handle(HttpRequestMessage req, CancellationToken ct)
        {
            ApiCallCount++;
            if (ReturnHttp500)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("server error") });

            var url = req.RequestUri!.ToString();
            if (url.Contains("/getChat?", StringComparison.Ordinal))
            {
                if (OmitPinnedMessage || PinnedManifestBytes is null)
                {
                    return Task.FromResult(JsonOk("""{"ok":true,"result":{"id":-1001234567890}}"""));
                }
                return Task.FromResult(JsonOk("{\"ok\":true,\"result\":{\"id\":-1001234567890,\"pinned_message\":{\"message_id\":42,\"document\":{\"file_id\":\"MAN_ID_1\",\"file_name\":\"" + PinnedFileName + "\"}}}}"));
            }
            if (url.Contains("/getFile?", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""{"ok":true,"result":{"file_path":"documents/cv_manifest.cvmn"}}"""));
            }
            if (url.Contains("/file/bot", StringComparison.Ordinal))
            {
                if (url.Contains("cv_manifest.cvmn", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(PinnedManifestBytes ?? [])
                    });
                }
                BlobDownloadCount++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            if (url.Contains("/sendDocument", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""{"ok":true,"result":{"message_id":42}}"""));
            }
            if (url.Contains("/pinChatMessage", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""{"ok":true,"result":true}"""));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage JsonOk(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private static async Task<byte[]> BuildSyntheticManifestBytesAsync(
        byte[] masterKey,
        IEnumerable<object> files,
        int payloadVersion = 1,
        string format = "CVMAN01",
        string? merkleRootOverride = null,
        string? botAnchorWrapped = null)
    {
        var payload = new
        {
            Version = payloadVersion,
            Files = files.ToList(),
            Devices = Array.Empty<object>()
        };
        var payloadJson = JsonSerializer.SerializeToUtf8Bytes(payload);
        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            await using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                await gz.WriteAsync(payloadJson);
            compressed = ms.ToArray();
        }
        byte[] cipher;
        using (var inMs = new MemoryStream(compressed))
        using (var outMs = new MemoryStream())
        {
            await FileEncryption.EncryptStreamAsync(inMs, outMs, compressed.Length, masterKey, 0, null, CancellationToken.None);
            cipher = outMs.ToArray();
        }

        var envelope = new
        {
            Format = format,
            MerkleRoot = merkleRootOverride ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
            UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            OriginDeviceId = "dev_origin",
            ShareA = (string?)null,
            BotAnchoredMasterKey = botAnchorWrapped,
            EncryptedPayloadBase64 = Convert.ToBase64String(cipher)
        };
        return JsonSerializer.SerializeToUtf8Bytes(envelope);
    }

    private static object MakeFileEntry(
        Guid id,
        string name,
        string folderPath,
        string sha256,
        long hlcMs,
        int hlcLogical = 0,
        string hlcDeviceId = "dev_a",
        bool isDeleted = false,
        bool isFavorite = false,
        long size = 4096) => new
        {
            Id = id,
            Name = name,
            FolderPath = folderPath,
            SizeBytes = size,
            MimeType = "application/octet-stream",
            Sha256Hash = sha256,
            IsEncrypted = true,
            RawRefJson = $"{{\"message_id\":{Random.Shared.Next(1, 99999)},\"file_id\":\"tg_{id:N}\"}}",
            HlcMs = hlcMs,
            HlcLogical = hlcLogical,
            HlcDeviceId = hlcDeviceId,
            IsDeleted = isDeleted,
            IsFavorite = isFavorite
        };

    [Fact]
    public async Task Recovery_Handles_Missing_Manifest_Network_Error_And_Corrupted_Manifest_Safely()
    {
        using var h = new AuditHarness();
        await h.InitAsync();

        // 1. Missing pinned manifest
        h.Server.OmitPinnedMessage = true;
        var missingRes = await h.Sync.PullAndMergeManifestAsync(h.UserId);
        Assert.False(missingRes.IsSuccess);
        Assert.Equal(ErrorKind.NotFound, missingRes.Error?.Kind);

        // 2. Telegram unavailable (HTTP 500)
        h.Server.OmitPinnedMessage = false;
        h.Server.ReturnHttp500 = true;
        var netRes = await h.Sync.PullAndMergeManifestAsync(h.UserId);
        Assert.False(netRes.IsSuccess);
        Assert.Equal(ErrorKind.Network, netRes.Error?.Kind);

        // 3. Corrupted manifest JSON
        h.Server.ReturnHttp500 = false;
        h.Server.PinnedManifestBytes = Encoding.UTF8.GetBytes("{CORRUPTED_NOT_JSON");
        var corruptRes = await h.Sync.PullAndMergeManifestAsync(h.UserId);
        Assert.False(corruptRes.IsSuccess);
        Assert.Equal(ErrorKind.Integrity, corruptRes.Error?.Kind);

        // 4. Unsupported future manifest version
        h.Server.PinnedManifestBytes = await BuildSyntheticManifestBytesAsync(h.KeyProvider.GetOrCreateMasterKey(), [], payloadVersion: 99);
        var verRes = await h.Sync.PullAndMergeManifestAsync(h.UserId);
        Assert.False(verRes.IsSuccess);
        Assert.Equal(ErrorKind.Integrity, verRes.Error?.Kind);
    }

    [Fact]
    public async Task Recovery_Never_Silently_Generates_MasterKey_When_Missing()
    {
        using var h = new AuditHarness(createMasterKey: false);
        await h.InitAsync();

        var foreignKey = RandomNumberGenerator.GetBytes(32);
        var manifest = await BuildSyntheticManifestBytesAsync(foreignKey, [
            MakeFileEntry(Guid.NewGuid(), "secret.pdf", "/", Convert.ToHexString(SHA256.HashData("x"u8)).ToLowerInvariant(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
        ]);
        h.Server.PinnedManifestBytes = manifest;

        var keyPath = Path.Combine(h.Paths.DataRootPath, "master.key.bin");
        Assert.False(File.Exists(keyPath));

        var res = await h.Sync.PullAndMergeManifestAsync(h.UserId);
        Assert.False(res.IsSuccess);
        Assert.Equal(ErrorKind.Integrity, res.Error?.Kind);
        // Critical security invariant: master.key.bin MUST NOT have been silently created!
        Assert.False(File.Exists(keyPath));
    }

    [Fact]
    public async Task Recovery_Deduplicates_Manifest_Handles_Shared_Hashes_Normalizes_Folders_And_Resolves_Lww()
    {
        using var h = new AuditHarness();
        await h.InitAsync();
        var key = h.KeyProvider.GetOrCreateMasterKey();
        var sharedHash = Convert.ToHexString(SHA256.HashData("SHARED_CONTENT"u8)).ToLowerInvariant();
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var idDeleted = Guid.NewGuid();
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // Duplicate id1 (older vs newer name), shared SHA-256 across id1 & id2, unnormalized folder path, and tombstone
        var entries = new[]
        {
            MakeFileEntry(id1, "old_name.txt", "work\\2026\\", sharedHash, nowMs - 5000, 0, "dev_a"),
            MakeFileEntry(id1, "new_name.txt", "work\\2026\\", sharedHash, nowMs, 1, "dev_b", isFavorite: true),
            MakeFileEntry(id2, "copy.txt", "/work/2026/sub", sharedHash, nowMs, 0, "dev_a"),
            MakeFileEntry(idDeleted, "gone.txt", "/", Convert.ToHexString(SHA256.HashData("GONE"u8)).ToLowerInvariant(), nowMs, 0, "dev_a", isDeleted: true)
        };
        h.Server.PinnedManifestBytes = await BuildSyntheticManifestBytesAsync(key, entries);

        var res = await h.Sync.PullAndMergeManifestAsync(h.UserId);
        Assert.True(res.IsSuccess, res.Error?.Message);
        Assert.Equal(2, res.Value!.NewRemoteFiles);
        Assert.Equal(0, h.Server.BlobDownloadCount);

        await using (var db = h.DbFactory.CreateDbContext())
        {
            // LWW won for id1
            var f1 = await db.Files.FirstAsync(f => f.Id == id1);
            Assert.Equal("new_name.txt", f1.Name);
            Assert.Equal("/work/2026", f1.FolderPath);
            Assert.True(f1.IsFavorite);

            // Deduplicated physical object has ReferenceCount == 2 (not 2 rows!)
            Assert.Equal(1, await db.PhysicalObjects.CountAsync(p => p.Sha256Hash == sharedHash));
            var phys = await db.PhysicalObjects.FirstAsync(p => p.Sha256Hash == sharedHash);
            Assert.Equal(2, phys.ReferenceCount);

            // Root + parent folders exist
            Assert.True(await db.Folders.AnyAsync(f => f.Path == "/"));
            Assert.True(await db.Folders.AnyAsync(f => f.Path == "/work"));
            Assert.True(await db.Folders.AnyAsync(f => f.Path == "/work/2026"));
            Assert.True(await db.Folders.AnyAsync(f => f.Path == "/work/2026/sub"));

            // Tombstone not resurrected
            Assert.False(await db.Files.AnyAsync(f => f.Id == idDeleted));

            // Transfer history recovered for both active files (idempotent, no duplicates)
            Assert.Equal(2, await db.TransferHistory.CountAsync(t => t.Direction == "upload"));
        }

        // Repeat pull -> idempotent
        var res2 = await h.Sync.PullAndMergeManifestAsync(h.UserId);
        Assert.True(res2.IsSuccess);
        Assert.Equal(0, res2.Value!.NewRemoteFiles);

        // Older remote update must NOT overwrite newer local file metadata!
        var olderEntries = new[]
        {
            MakeFileEntry(id1, "stale_remote.txt", "/work/2026", sharedHash, nowMs - 10_000, 0, "dev_c")
        };
        h.Server.PinnedManifestBytes = await BuildSyntheticManifestBytesAsync(key, olderEntries);
        var res3 = await h.Sync.PullAndMergeManifestAsync(h.UserId);
        Assert.True(res3.IsSuccess);

        await using (var db = h.DbFactory.CreateDbContext())
        {
            var f1After = await db.Files.FirstAsync(f => f.Id == id1);
            Assert.Equal("new_name.txt", f1After.Name);
        }
    }

    [Fact]
    public async Task Recovery_Respects_CancellationToken()
    {
        using var h = new AuditHarness();
        await h.InitAsync();
        var key = h.KeyProvider.GetOrCreateMasterKey();
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var files = Enumerable.Range(0, 200)
            .Select(i => MakeFileEntry(Guid.NewGuid(), $"f_{i}.bin", "/bulk", Convert.ToHexString(SHA256.HashData(BitConverter.GetBytes(i))).ToLowerInvariant(), nowMs + i));
        h.Server.PinnedManifestBytes = await BuildSyntheticManifestBytesAsync(key, files);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var res = await h.Sync.PullAndMergeManifestAsync(h.UserId, cts.Token);
        Assert.False(res.IsSuccess);
        Assert.Equal(ErrorKind.Cancelled, res.Error?.Kind);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(1000)]
    [InlineData(10000)]
    [InlineData(50000)]
    public async Task Benchmark_Large_Manifest_Recovery(int fileCount)
    {
        using var h = new AuditHarness();
        await h.InitAsync();
        var key = h.KeyProvider.GetOrCreateMasterKey();
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var entries = new List<object>(fileCount);
        for (var i = 0; i < fileCount; i++)
        {
            var hash = Convert.ToHexString(SHA256.HashData(BitConverter.GetBytes(i))).ToLowerInvariant();
            entries.Add(MakeFileEntry(Guid.NewGuid(), $"file_{i:D6}.bin", $"/dept_{i % 20}/sub_{i % 5}", hash, nowMs + i));
        }

        h.Server.PinnedManifestBytes = await BuildSyntheticManifestBytesAsync(key, entries);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        var memBefore = GC.GetTotalMemory(true);
        var sw = Stopwatch.StartNew();

        var res = await h.Sync.PullAndMergeManifestAsync(h.UserId);

        sw.Stop();
        var memAfter = GC.GetTotalMemory(false);
        Assert.True(res.IsSuccess, res.Error?.Message);
        Assert.Equal(fileCount, res.Value!.NewRemoteFiles);
        Assert.Equal(0, h.Server.BlobDownloadCount);

        _output.WriteLine($"RECOVERY_BENCH files={fileCount} totalMs={sw.ElapsedMilliseconds} manifestKB={h.Server.PinnedManifestBytes.Length / 1024} apiCalls={h.Server.ApiCallCount} deltaMemMB={(memAfter - memBefore) / (1024.0 * 1024.0):F2}");
    }
}
