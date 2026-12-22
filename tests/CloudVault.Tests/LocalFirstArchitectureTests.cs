namespace CloudVault.Tests;

using System.Net;
using System.Security.Cryptography;
using System.Text;
using CloudVault.Application.Services;
using CloudVault.Domain.Common;
using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;
using CloudVault.Domain.ValueObjects;
using CloudVault.Infrastructure.Configuration;
using CloudVault.Infrastructure.Persistence;
using CloudVault.Infrastructure.Security;
using CloudVault.Infrastructure.Sharing;
using CloudVault.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Xunit;

public sealed class TelegramOnlyArchitectureTests : IDisposable
{
    private readonly string _tempRoot;

    public TelegramOnlyArchitectureTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"cv_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private sealed class InMemoryTokenStore : ITokenStore
    {
        public string? Token { get; private set; }
        public string? LoadToken() => Token;
        public void SaveToken(string token) => Token = token;
        public void ClearToken() => Token = null;
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private sealed class FakeTelegramServer
    {
        private int _seq;
        public Dictionary<string, byte[]> Blobs { get; } = new();
        public List<string> UploadedFileNames { get; } = [];
        public List<string> CalledEndpoints { get; } = [];
        public List<(string ChatId, string Text)> SentMessages { get; } = [];
        public List<string> SentReplyMarkups { get; } = [];
        public int CallbackAckCount { get; private set; }
        public string? UpdatesJsonOverride { get; set; }
        public HttpStatusCode UpdatesStatusCode { get; set; } = HttpStatusCode.OK;
        public int DeleteCount { get; private set; }
        public int PinnedMessageId { get; private set; }
        public string? PinnedFileId { get; private set; }
        public string? PinnedFileName { get; private set; }
        private readonly List<(string FileId, int MsgId, string ChatId, string FileName, long Size, long Unix)> _uploadedDocs = [];

        public HttpResponseMessage Handle(HttpRequestMessage req)
        {
            var url = req.RequestUri!.AbsolutePath;
            lock (CalledEndpoints) { CalledEndpoints.Add(url); }
            if (url.EndsWith("/getMe"))
                return JsonResp("""{"ok":true,"result":{"id":1,"username":"mock_cv_bot","first_name":"CloudVault Bot"}}""");

            if (url.EndsWith("/pinChatMessage"))
            {
                var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                var parsed = body.Split('&')
                    .Select(p => p.Split('=', 2))
                    .Where(p => p.Length == 2)
                    .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));
                if (int.TryParse(parsed.GetValueOrDefault("message_id", "0"), out var mid))
                {
                    lock (_uploadedDocs)
                    {
                        var found = _uploadedDocs.FirstOrDefault(d => d.MsgId == mid);
                        if (!string.IsNullOrWhiteSpace(found.FileId))
                        {
                            PinnedMessageId = mid;
                            PinnedFileId = found.FileId;
                            PinnedFileName = found.FileName;
                        }
                    }
                }
                return JsonResp("""{"ok":true,"result":true}""");
            }

            if (url.EndsWith("/getChat"))
            {
                if (string.IsNullOrWhiteSpace(PinnedFileId))
                    return JsonResp("""{"ok":true,"result":{"id":-100123456,"type":"channel"}}""");
                return JsonResp($"{{\"ok\":true,\"result\":{{\"id\":-100123456,\"type\":\"channel\",\"pinned_message\":{{\"message_id\":{PinnedMessageId},\"document\":{{\"file_id\":\"{PinnedFileId}\",\"file_name\":\"{PinnedFileName}\"}}}}}}}}");
            }

            if (url.EndsWith("/getUpdates"))
            {
                if (UpdatesStatusCode != HttpStatusCode.OK)
                    return new HttpResponseMessage(UpdatesStatusCode) { Content = new StringContent("""{"ok":false,"description":"Conflict: webhook active"}""", Encoding.UTF8, "application/json") };

                if (UpdatesJsonOverride is not null)
                    return JsonResp(UpdatesJsonOverride);

                lock (_uploadedDocs)
                {
                    var items = _uploadedDocs.Select(d =>
                        $"{{\"update_id\":{d.MsgId},\"message\":{{\"message_id\":{d.MsgId},\"date\":{d.Unix},\"chat\":{{\"id\":{d.ChatId},\"type\":\"channel\",\"title\":\"Backup Vault\"}},\"document\":{{\"file_id\":\"{d.FileId}\",\"file_name\":\"{d.FileName}\",\"file_size\":{d.Size}}}}}}}");
                    return JsonResp($"{{\"ok\":true,\"result\":[{string.Join(",", items)}]}}");
                }
            }

            if (url.EndsWith("/answerCallbackQuery"))
            {
                CallbackAckCount++;
                return JsonResp("""{"ok":true,"result":true}""");
            }

            if (url.EndsWith("/sendMessage"))
            {
                var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                var parsed = body.Split('&')
                    .Select(p => p.Split('=', 2))
                    .Where(p => p.Length == 2)
                    .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));
                lock (SentMessages)
                {
                    SentMessages.Add((parsed.GetValueOrDefault("chat_id", ""), parsed.GetValueOrDefault("text", "")));
                    if (parsed.TryGetValue("reply_markup", out var rm)) SentReplyMarkups.Add(rm);
                }
                return JsonResp("""{"ok":true,"result":{"message_id":42}}""");
            }

            if (url.EndsWith("/sendDocument") || url.EndsWith("/sendPhoto") || url.EndsWith("/sendVideo") || url.EndsWith("/sendAudio"))
            {
                var id = $"tg_fid_{Interlocked.Increment(ref _seq)}";
                var mp = req.Content as MultipartFormDataContent;
                var chatId = mp!.First(p => p.Headers.ContentDisposition?.Name?.Trim('"') == "chat_id")
                    .ReadAsStringAsync().GetAwaiter().GetResult();
                var filePart = mp!.First(p => p.Headers.ContentDisposition?.Name?.Trim('"') is "document" or "photo" or "video" or "audio");
                var fileName = filePart.Headers.ContentDisposition?.FileName?.Trim('"') ?? "";
                lock (UploadedFileNames)
                {
                    UploadedFileNames.Add(fileName);
                }
                var bytes = filePart.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                lock (Blobs)
                {
                    Blobs[id] = bytes;
                }
                lock (_uploadedDocs)
                {
                    _uploadedDocs.Add((id, _seq, chatId, fileName, bytes.LongLength, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
                }
                return JsonResp($"{{\"ok\":true,\"result\":{{\"message_id\":{_seq},\"document\":{{\"file_id\":\"{id}\",\"file_name\":\"{fileName}\"}}}}}}");
            }

            if (url.EndsWith("/getFile"))
            {
                var q = req.RequestUri.Query;
                var fid = q.Split("file_id=").Last().Split('&').First();
                lock (Blobs)
                {
                    if (!Blobs.ContainsKey(fid))
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
                return JsonResp($"{{\"ok\":true,\"result\":{{\"file_id\":\"{fid}\",\"file_path\":\"docs/{fid}.bin\"}}}}");
            }

            if (url.Contains("/docs/"))
            {
                var fid = Path.GetFileNameWithoutExtension(url);
                lock (Blobs)
                {
                    if (Blobs.TryGetValue(fid, out var data))
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (url.EndsWith("/deleteMessage"))
            {
                lock (Blobs)
                {
                    DeleteCount++;
                    Blobs.Clear();
                }
                return JsonResp("""{"ok":true,"result":true}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private sealed record TestHarness(
        LocalPaths Paths,
        SqliteDbContextFactory DbFactory,
        LocalDatabaseMaintenanceService Maintenance,
        DpapiSecretProtector Protector,
        Pbkdf2PasswordHasher Hasher,
        InMemoryTokenStore TokenStore,
        LocalMasterKeyProvider KeyProvider,
        TelegramStorageProvider TelegramProvider,
        StorageProviderRouter Router,
        StorageSettingsService Settings,
        FileCatalogService Catalog,
        LocalAuthService Auth,
        SessionService Session,
        FileManagerService Files,
        TelegramPairingAndBackupService Pairing,
        FakeTelegramServer Server);

    private async Task<TestHarness> CreateHarnessAsync(bool configureTelegram = true, FakeTelegramServer? sharedServer = null)
    {
        var server = sharedServer ?? new FakeTelegramServer();
        var dir = Path.Combine(_tempRoot, $"run_{Guid.NewGuid():N}");
        var paths = new LocalPaths(dir);
        var dbFactory = new SqliteDbContextFactory(paths.DatabasePath);
        var maintenance = new LocalDatabaseMaintenanceService(paths, dbFactory);
        await maintenance.InitializeAsync();

        var protector = new DpapiSecretProtector();
        var hasher = new Pbkdf2PasswordHasher(100_000);
        var tokenStore = new InMemoryTokenStore();
        var keyProvider = new LocalMasterKeyProvider(paths.DataRootPath, protector);
        var http = new HttpClient(new StubHttpHandler(server.Handle));
        var tgProvider = new TelegramStorageProvider(http, dbFactory, protector, keyProvider, paths);
        var router = new StorageProviderRouter(tgProvider);
        var settings = new StorageSettingsService(dbFactory, router, protector);
        var catalog = new FileCatalogService(dbFactory, router, protector);
        var auth = new LocalAuthService(dbFactory, hasher, tokenStore);
        var session = new SessionService(auth);
        var files = new FileManagerService(catalog, auth);
        var pairing = new TelegramPairingAndBackupService(http, dbFactory, protector, keyProvider, maintenance, paths, kdfIterations: 100_000);

        if (configureTelegram)
        {
            await settings.SaveRemoteProviderSettingsAsync(
                "999:TEST_TOKEN",
                "-100123456",
                "12345678",
                "0123456789abcdef0123456789abcdef",
                "https://api.telegram.org",
                enabled: true,
                encryptUploads: true);
        }

        return new TestHarness(paths, dbFactory, maintenance, protector, hasher, tokenStore, keyProvider, tgProvider, router, settings, catalog, auth, session, files, pairing, server);
    }

    private string CreateSampleFile(string name, byte[] content)
    {
        var path = Path.Combine(_tempRoot, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    [Fact]
    public void Domain_And_Application_Have_Zero_Telegram_Or_Laravel_References()
    {
        var domainTypes = typeof(IStorageProvider).Assembly.GetTypes();
        var appTypes = typeof(FileManagerService).Assembly.GetTypes();
        var names = domainTypes.Concat(appTypes).SelectMany(t => t.GetMembers().Select(m => m.Name).Append(t.Name));

        foreach (var name in names)
        {
            Assert.DoesNotContain("Telegram", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("BotToken", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ChannelId", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Laravel", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Sanctum", name, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Migration_Removes_Local_Provider_And_Sets_Unlimited_Quota()
    {
        var h = await CreateHarnessAsync(configureTelegram: false);
        await using var db = h.DbFactory.CreateDbContext();
        var providers = await db.StorageProviderConfigs.ToListAsync();
        Assert.Single(providers);
        Assert.Equal(StorageProviderKeys.RemoteRelay, providers[0].ProviderKey);
        Assert.True(providers[0].IsActive);

        var reg = await h.Session.RegisterAsync("Owner", "owner@vault.local", "StrongPass!2026");
        Assert.True(reg.IsSuccess);
        Assert.Equal(0, reg.Value!.StorageQuotaBytes); // 0 = Unlimited!
    }

    [Fact]
    public async Task Upload_Fails_Gracefully_When_Telegram_Is_Not_Configured()
    {
        var h = await CreateHarnessAsync(configureTelegram: false);
        await h.Session.RegisterAsync("Unconf", "u@vault.local", "StrongPass!2026");
        var src = CreateSampleFile("wait.txt", Encoding.UTF8.GetBytes("hello"));
        var res = await h.Files.UploadAsync(src, "/");
        Assert.False(res.IsSuccess);
        Assert.Equal(ErrorKind.NotConfigured, res.Error!.Kind);
    }

    [Fact]
    public async Task Telegram_Only_Upload_Download_Dedup_Encryption_And_Safe_Delete_Work()
    {
        var h = await CreateHarnessAsync();
        await h.Session.RegisterAsync("Alice", "alice@vault.local", "Pass!12345");

        var content = Encoding.UTF8.GetBytes("Encrypted Telegram-only deduplication payload!");
        var srcA = CreateSampleFile("secret_plan.pdf", content);
        var srcB = CreateSampleFile("secret_copy.pdf", content);

        var upA = await h.Files.UploadAsync(srcA, "/docs");
        var upB = await h.Files.UploadAsync(srcB, "/backup");
        Assert.True(upA.IsSuccess && upB.IsSuccess);
        Assert.Equal(StorageProviderKeys.RemoteRelay, upA.Value!.ProviderKey);
        Assert.True(upA.Value.IsEncrypted);

        // Opaque filename + CVEGCM01 magic header — zero plaintext exposed!
        Assert.Single(h.Server.Blobs);
        Assert.DoesNotContain("secret_plan", h.Server.UploadedFileNames[0]);
        Assert.True(FileEncryption.StartsWithMagic(h.Server.Blobs.Values.First()));

        // Deduplicated: 2 logical files share 1 physical object with refcount = 2
        await using (var db = h.DbFactory.CreateDbContext())
        {
            Assert.Equal(2, await db.Files.CountAsync());
            var phys = await db.PhysicalObjects.SingleAsync();
            Assert.Equal(2, phys.ReferenceCount);
        }

        // Delete A -> physical Telegram blob kept (refcount 1), B downloads intact!
        Assert.True((await h.Files.DeletePermanentlyAsync(upA.Value.Id)).IsSuccess);
        Assert.Single(h.Server.Blobs);

        var dlPath = Path.Combine(_tempRoot, "out_b.pdf");
        Assert.True((await h.Files.DownloadAsync(upB.Value!.Id, dlPath)).IsSuccess);
        Assert.Equal(content, File.ReadAllBytes(dlPath));

        // Delete B -> physical Telegram blob deleted!
        Assert.True((await h.Files.DeletePermanentlyAsync(upB.Value.Id)).IsSuccess);
        Assert.Empty(h.Server.Blobs);
        Assert.Equal(1, h.Server.DeleteCount);
    }

    [Fact]
    public async Task Concurrent_Uploads_And_Deletions_Preserve_NonNegative_ReferenceCount()
    {
        var h = await CreateHarnessAsync();
        await h.Session.RegisterAsync("Concur", "concur@vault.local", "Pass!12345");
        var src = CreateSampleFile("concur.bin", Encoding.UTF8.GetBytes(new string('A', 4096)));

        var uploads = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => h.Files.UploadAsync(src, $"/b{i}")));
        Assert.All(uploads, r => Assert.True(r.IsSuccess));

        await using (var db = h.DbFactory.CreateDbContext())
        {
            Assert.Equal(6, (await db.PhysicalObjects.SingleAsync()).ReferenceCount);
        }

        var deletes = await Task.WhenAll(uploads.Select(u => h.Files.DeletePermanentlyAsync(u.Value!.Id)));
        Assert.All(deletes, r => Assert.True(r.IsSuccess));

        await using (var db = h.DbFactory.CreateDbContext())
        {
            Assert.Equal(0, await db.PhysicalObjects.CountAsync());
        }
    }

    [Fact]
    public async Task ApiId_ApiHash_Are_Dpapi_Protected_And_Local_Bot_Api_Unlocks_2GB()
    {
        var h = await CreateHarnessAsync();
        var snap = await h.Settings.GetSnapshotAsync();
        Assert.True(snap.Remote.HasApiCredentials);
        Assert.Equal(TelegramStorageProvider.StandardBotUploadLimitBytes, snap.Remote.MaxUploadBytes);
        Assert.DoesNotContain("12345678", snap.Remote.MaskedApiIdHint ?? "");
        Assert.DoesNotContain("0123456789abcdef0123456789abcdef", snap.Remote.MaskedApiHashHint ?? "");

        var localLimits = TelegramStorageProvider.ResolveLimits("http://127.0.0.1:8081");
        Assert.Equal(TelegramStorageProvider.LocalBotApiUploadLimitBytes, localLimits.UploadLimitBytes);
    }

    [Fact]
    public async Task Local_Auth_Full_Lifecycle_And_Backup_Restore_Succeed()
    {
        var h = await CreateHarnessAsync();
        var reg = await h.Session.RegisterAsync("Lina", "lina@vault.local", "StrongPass!2026");
        Assert.True(reg.IsSuccess);

        var rk = await h.Session.RegenerateRecoveryKeyAsync("StrongPass!2026");
        Assert.True(rk.IsSuccess);

        h.Session.Lock();
        Assert.True(h.Session.IsLocked);
        Assert.True((await h.Session.UnlockAsync("StrongPass!2026")).IsSuccess);

        var reset = await h.Session.ResetPasswordWithRecoveryKeyAsync("lina@vault.local", rk.Value!, "NewPass!2027");
        Assert.True(reset.IsSuccess);
        Assert.True((await h.Session.LoginAsync("lina@vault.local", "NewPass!2027")).IsSuccess);

        var backup = await h.Maintenance.CreateBackupAsync("snap");
        Assert.True(backup.IsSuccess);
        Assert.True((await h.Maintenance.CheckDatabaseIntegrityAsync()).IsSuccess);
        Assert.True((await h.Maintenance.RestoreBackupAsync(backup.Value!.FullPath)).IsSuccess);
    }

    [Fact]
    public async Task Aes256Gcm_RoundTrips_And_Detects_Tampering()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var plain = Encoding.UTF8.GetBytes("AES-256-GCM integrity test");
        using var input = new MemoryStream(plain);
        using var cipher = new MemoryStream();
        var (_, sha) = await FileEncryption.EncryptStreamAsync(input, cipher, plain.Length, key, 0);

        cipher.Position = 0;
        using var output = new MemoryStream();
        var (_, decSha) = await FileEncryption.DecryptStreamAsync(cipher, output, key);
        Assert.Equal(sha, decSha);
        Assert.Equal(plain, output.ToArray());

        var bad = cipher.ToArray();
        bad[^1] ^= 0xFF;
        await Assert.ThrowsAnyAsync<CryptographicException>(() =>
            FileEncryption.DecryptStreamAsync(new MemoryStream(bad), new MemoryStream(), key));
    }

    [Fact]
    public void Dpapi_Protects_Secrets_And_InternalFileId_Validates()
    {
        var p = new DpapiSecretProtector();
        var enc = p.ProtectString("999:SECRET_BOT_TOKEN");
        if (OperatingSystem.IsWindows()) Assert.DoesNotContain("SECRET_BOT_TOKEN", enc);
        Assert.Equal("999:SECRET_BOT_TOKEN", p.UnprotectString(enc));
        Assert.Throws<FormatException>(() => InternalFileId.Parse("invalid"));
    }

    [Fact]
    public async Task Bot_Chat_Discovery_Parses_Start_And_Channels_And_Handles_409_Conflict()
    {
        var h = await CreateHarnessAsync(configureTelegram: false);
        h.Server.UpdatesJsonOverride = """
            {
              "ok": true,
              "result": [
                { "update_id": 1, "channel_post": { "date": 1700000100, "chat": { "id": -100999888, "type": "channel", "title": "My CloudVault Channel" } } },
                { "update_id": 2, "message": { "date": 1700000050, "text": "/start", "chat": { "id": 555666777, "type": "private", "first_name": "Ahmed", "username": "ahmed_dev" } } },
                { "update_id": 3, "message": { "date": 1700000090, "text": "hi", "chat": { "id": 555666777, "type": "private", "first_name": "Ahmed", "username": "ahmed_dev" } } }
              ]
            }
            """;

        var me = await h.Pairing.GetBotIdentityAsync("999:TEMP_TOKEN", "https://api.telegram.org");
        Assert.True(me.IsSuccess);
        Assert.Equal("@mock_cv_bot", me.Value!.Handle);

        var discovered = await h.Pairing.DiscoverChatsAfterStartAsync("999:TEMP_TOKEN", "https://api.telegram.org");
        Assert.True(discovered.IsSuccess);
        Assert.Equal(2, discovered.Value!.Count);
        // /start private chat prioritized first, deduplicated!
        Assert.Equal("555666777", discovered.Value[0].ChatId);
        Assert.Contains("Ahmed", discovered.Value[0].DisplayTitle);
        Assert.Equal("-100999888", discovered.Value[1].ChatId);
        Assert.Equal("channel", discovered.Value[1].ChatType);

        // HTTP 409 conflict when webhook active
        h.Server.UpdatesStatusCode = HttpStatusCode.Conflict;
        var conflict = await h.Pairing.DiscoverChatsAfterStartAsync("999:TEMP_TOKEN", "https://api.telegram.org");
        Assert.False(conflict.IsSuccess);
        Assert.Equal(ErrorKind.Conflict, conflict.Error!.Kind);
    }

    [Fact]
    public async Task Recovery_Key_Sent_Via_Bot_Is_Only_Stored_Hashed_In_Sqlite()
    {
        var h = await CreateHarnessAsync();
        await h.Session.RegisterAsync("Omar", "omar@vault.local", "StrongPass!2026");

        var keyRes = await h.Session.RegenerateRecoveryKeyAsync("StrongPass!2026");
        Assert.True(keyRes.IsSuccess);
        var rawKey = keyRes.Value!;

        var sendRes = await h.Pairing.SendRecoveryKeyMessageAsync(null, null, null, "Omar", rawKey, arabicMessage: true);
        Assert.True(sendRes.IsSuccess);
        Assert.Single(h.Server.SentMessages);
        Assert.Equal("-100123456", h.Server.SentMessages[0].ChatId);
        Assert.Contains(rawKey, h.Server.SentMessages[0].Text);

        await using var db = h.DbFactory.CreateDbContext();
        var user = await db.LocalUsers.SingleAsync();
        Assert.NotNull(user.RecoveryKeyHash);
        Assert.DoesNotContain(rawKey, user.RecoveryKeyHash);
        Assert.DoesNotContain(Pbkdf2PasswordHasher.NormalizeRecoveryKey(rawKey), user.RecoveryKeyHash);
    }

    [Fact]
    public async Task Encrypted_Portable_Backup_Restores_Cross_Device_With_MasterKey_And_Rejects_Wrong_Key()
    {
        // Device A creates account, uploads encrypted file, generates recovery key, uploads CVBK01 backup
        var deviceA = await CreateHarnessAsync();
        await deviceA.Session.RegisterAsync("Nour", "nour@vault.local", "StrongPass!2026");
        var rk = (await deviceA.Session.RegenerateRecoveryKeyAsync("StrongPass!2026")).Value!;

        var secretContent = Encoding.UTF8.GetBytes("Cross-device encrypted Telegram vault payload!");
        var src = CreateSampleFile("cross_device.txt", secretContent);
        var uploaded = await deviceA.Files.UploadAsync(src, "/notes");
        Assert.True(uploaded.IsSuccess);

        var backupRes = await deviceA.Pairing.UploadEncryptedDatabaseBackupAsync(rk);
        Assert.True(backupRes.IsSuccess);
        Assert.EndsWith(".cvbk", backupRes.Value!.FileName);

        var summary = await deviceA.Pairing.GetLatestBackupSummaryAsync();
        Assert.True(summary.HasLatestBackup);
        Assert.Equal(backupRes.Value.FileName, summary.LastBackupFileName);

        // Device B starts completely fresh (brand-new LocalPaths, brand-new master key) connected to the same fake Telegram server
        var deviceB = await CreateHarnessAsync(configureTelegram: false, sharedServer: deviceA.Server);

        // Wrong key (lowercase/different) fails cleanly with Integrity error without touching DB
        var badRestore = await deviceB.Pairing.RestoreEncryptedDatabaseBackupAsync(
            "999:TEST_TOKEN", "-100123456", "https://api.telegram.org", "WRONG-KEY-1234-5678-90AB");
        Assert.False(badRestore.IsSuccess);
        Assert.Equal(ErrorKind.Integrity, badRestore.Error!.Kind);
        Assert.False(await deviceB.Session.HasAnyUserAsync());

        // Right recovery key (even formatted lowercase without dashes!) restores DB + master key + decrypts existing file!
        var normalizedLower = Pbkdf2PasswordHasher.NormalizeRecoveryKey(rk).ToLowerInvariant();
        var goodRestore = await deviceB.Pairing.RestoreEncryptedDatabaseBackupAsync(
            "999:TEST_TOKEN", "-100123456", "https://api.telegram.org", normalizedLower);
        Assert.True(goodRestore.IsSuccess);

        Assert.True((await deviceB.Session.LoginAsync("nour@vault.local", "StrongPass!2026")).IsSuccess);
        var list = await deviceB.Files.ListAsync();
        Assert.True(list.IsSuccess);
        var restoredItem = Assert.Single(list.Value!);
        Assert.Equal("cross_device.txt", restoredItem.Name);

        var dlPath = Path.Combine(_tempRoot, "restored_device_b.txt");
        var dlRes = await deviceB.Files.DownloadAsync(restoredItem.Id, dlPath);
        Assert.True(dlRes.IsSuccess);
        Assert.Equal(secretContent, File.ReadAllBytes(dlPath));
    }

    [Fact]
    public void Backup_Envelope_Detects_Header_Or_Tag_Tampering()
    {
        var payload = Encoding.UTF8.GetBytes("sqlite-zip-payload");
        var enc = TelegramPairingAndBackupService.EncryptBackupEnvelope(payload, "ABCD1234EFGH5678JKLM9012", 100_000);
        var dec = TelegramPairingAndBackupService.DecryptBackupEnvelope(enc, "ABCD1234EFGH5678JKLM9012");
        Assert.Equal(payload, dec);

        var badTag = enc.ToArray();
        badTag[^1] ^= 0x01;
        Assert.ThrowsAny<CryptographicException>(() =>
            TelegramPairingAndBackupService.DecryptBackupEnvelope(badTag, "ABCD1234EFGH5678JKLM9012"));

        var badHeader = enc.ToArray();
        badHeader[12] ^= 0x01; // flip salt byte (bound by AAD)
        Assert.ThrowsAny<CryptographicException>(() =>
            TelegramPairingAndBackupService.DecryptBackupEnvelope(badHeader, "ABCD1234EFGH5678JKLM9012"));
    }

    [Fact]
    public void OneTimeCodeManager_Enforces_Validity_Expiry_And_MaxAttempts()
    {
        var now = DateTimeOffset.UtcNow;
        var mgr = new OneTimeCodeManager(() => now);

        Assert.Equal(OneTimeCodeVerifyStatus.NoActiveChallenge, mgr.VerifyCode("123456"));

        var code = mgr.IssueCode(3);
        Assert.Equal(6, code.Length);
        Assert.True(code.All(char.IsDigit));
        Assert.True(mgr.HasActiveChallenge);

        // 4 wrong attempts leave 1 remaining
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(OneTimeCodeVerifyStatus.Invalid, mgr.VerifyCode("000000"));
        }
        Assert.Equal(1, mgr.RemainingAttempts);

        // 5th wrong attempt locks out and clears challenge
        Assert.Equal(OneTimeCodeVerifyStatus.TooManyAttempts, mgr.VerifyCode("000000"));
        Assert.False(mgr.HasActiveChallenge);

        // Expiry check
        var expiring = mgr.IssueCode(3);
        now = now.AddMinutes(4);
        Assert.Equal(OneTimeCodeVerifyStatus.Expired, mgr.VerifyCode(expiring));
        Assert.False(mgr.HasActiveChallenge);

        // Valid code succeeds and immediately clears challenge (single-use)
        var fresh = mgr.IssueCode(3);
        Assert.Equal(OneTimeCodeVerifyStatus.Valid, mgr.VerifyCode(fresh));
        Assert.Equal(OneTimeCodeVerifyStatus.NoActiveChallenge, mgr.VerifyCode(fresh));
    }

    [Fact]
    public async Task Bot_First_Account_Otp_Delivery_And_Offline_Recovery_Login_Work()
    {
        var h = await CreateHarnessAsync();

        var reg = await h.Session.RegisterOrLinkRemoteAccountAsync("Karim", "-100123456");
        Assert.True(reg.IsSuccess);
        var (user, recoveryKey) = reg.Value;
        Assert.Equal("Karim", user.Name);
        Assert.Equal(0, user.StorageQuotaBytes); // Unlimited

        await h.Session.LogoutAsync();
        Assert.False(h.Session.IsAuthenticated);

        // Send 6-digit OTP via Telegram bot
        var otp = new OneTimeCodeManager();
        var code = otp.IssueCode(3);
        var send = await h.Pairing.SendLoginCodeMessageAsync(null, null, null, user.Name, code, 3, arabicMessage: true);
        Assert.True(send.IsSuccess);
        Assert.Single(h.Server.SentMessages);
        Assert.Contains(code, h.Server.SentMessages[0].Text);

        // Verify OTP & complete session
        Assert.Equal(OneTimeCodeVerifyStatus.Valid, otp.VerifyCode(code));
        var otpLogin = await h.Session.CompleteVerifiedRemoteLoginAsync();
        Assert.True(otpLogin.IsSuccess);
        Assert.Equal(user.Id, otpLogin.Value!.Id);

        // Logout & sign in offline using Recovery Key (wrong key rejected, right key preserves hash)
        await h.Session.LogoutAsync();
        Assert.False((await h.Session.LoginWithRecoveryKeyAsync("WRONG-KEY-1234-5678-90AB")).IsSuccess);
        var offlineLogin = await h.Session.LoginWithRecoveryKeyAsync(recoveryKey.ToLowerInvariant());
        Assert.True(offlineLogin.IsSuccess);
        Assert.Equal(user.Id, offlineLogin.Value!.Id);

        // Can still sign in offline again (login does NOT consume the recovery key)
        await h.Session.LogoutAsync();
        Assert.True((await h.Session.LoginWithRecoveryKeyAsync(recoveryKey)).IsSuccess);
    }

    [Fact]
    public async Task Smart_Share_Streams_Video_With_Http_206_Blocks_Download_When_PreviewOnly_And_Cleans_Up()
    {
        var paths = new LocalPaths(Path.Combine(_tempRoot, "smart_share_run"));
        using var share = new LocalSmartShareService(paths);
        var videoBytes = Encoding.ASCII.GetBytes("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ");
        var fileId = InternalFileId.Parse(Guid.NewGuid().ToString());

        var created = await share.CreateShareLinkAsync(
            fileId,
            "demo.mp4",
            videoBytes.LongLength,
            "video/mp4",
            SmartShareMode.PreviewOnly,
            TimeSpan.FromMinutes(30),
            async (dest, ct) => { await File.WriteAllBytesAsync(dest, videoBytes, ct); return Result.Success(); });

        Assert.True(created.IsSuccess);
        var info = created.Value!;

        // Creating a second link for the SAME file & mode MUST reuse it (zero duplicates!)
        var duplicate = await share.CreateShareLinkAsync(
            fileId,
            "demo.mp4",
            videoBytes.LongLength,
            "video/mp4",
            SmartShareMode.PreviewOnly,
            TimeSpan.FromMinutes(30),
            async (dest, ct) => { await File.WriteAllBytesAsync(dest, videoBytes, ct); return Result.Success(); });
        Assert.True(duplicate.IsSuccess);
        Assert.Equal(info.Id, duplicate.Value!.Id);
        Assert.Single(share.GetActiveShares());

        var localViewerUrl = info.Url.Replace(share.GetLocalLanAddress(), "127.0.0.1");
        var localRawUrl = info.RawStreamUrl.Replace(share.GetLocalLanAddress(), "127.0.0.1");
        var localDlUrl = localViewerUrl.Replace("/s/", "/dl/");

        using var http = new HttpClient();

        // 1. HTML5 viewer page renders <video> and marks downloads disabled
        var html = await http.GetStringAsync(localViewerUrl);
        Assert.Contains("<video", html);
        Assert.Contains("Download disabled", html);

        // 2. HTTP 206 Partial Content Range seeking works!
        using var rangeReq = new HttpRequestMessage(HttpMethod.Get, localRawUrl);
        rangeReq.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(5, 14);
        using var rangeResp = await http.SendAsync(rangeReq);
        Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
        Assert.Equal("56789ABCDE", await rangeResp.Content.ReadAsStringAsync());

        // 3. /dl/ returns 403 Forbidden in PreviewOnly mode!
        using var dlResp = await http.GetAsync(localDlUrl);
        Assert.Equal(HttpStatusCode.Forbidden, dlResp.StatusCode);

        // 4. Revoke deletes link + temp file immediately
        Assert.True(share.RevokeShare(info.Id).IsSuccess);
        using var deadResp = await http.GetAsync(localViewerUrl);
        Assert.Equal(HttpStatusCode.NotFound, deadResp.StatusCode);
        Assert.Empty(share.GetActiveShares());
    }

    [Fact]
    public async Task Smart_Share_SingleFlight_Coalescing_And_Zero_Redownload_Mode_Upgrade()
    {
        var paths = new LocalPaths(Path.Combine(_tempRoot, "smart_share_singleflight"));
        using var share = new LocalSmartShareService(paths);
        var payload = Encoding.UTF8.GetBytes("smart-share-payload-bytes");
        var fileId = InternalFileId.Parse(Guid.NewGuid().ToString());
        var materializeCalls = 0;

        // Fire 5 concurrent calls for the same fileId — must coalesce into 1 download!
        var tasks = Enumerable.Range(0, 5).Select(_ => share.CreateShareLinkAsync(
            fileId,
            "photo.jpg",
            payload.LongLength,
            "image/jpeg",
            SmartShareMode.PreviewOnly,
            TimeSpan.FromMinutes(30),
            async (dest, ct) =>
            {
                Interlocked.Increment(ref materializeCalls);
                await Task.Delay(80, ct);
                await File.WriteAllBytesAsync(dest, payload, ct);
                return Result.Success();
            })).ToArray();

        var results = await Task.WhenAll(tasks);
        Assert.All(results, r => Assert.True(r.IsSuccess));
        Assert.Equal(1, materializeCalls);
        Assert.Single(share.GetActiveShares());
        var previewInfo = results[0].Value!;
        Assert.All(results, r => Assert.Equal(previewInfo.Id, r.Value!.Id));

        // Upgrade PreviewOnly -> AllowDownload MUST reuse the existing temp file (still 1 download!)
        var upgraded = await share.CreateShareLinkAsync(
            fileId,
            "photo.jpg",
            payload.LongLength,
            "image/jpeg",
            SmartShareMode.AllowDownload,
            TimeSpan.FromMinutes(30),
            async (dest, ct) =>
            {
                Interlocked.Increment(ref materializeCalls);
                await File.WriteAllBytesAsync(dest, payload, ct);
                return Result.Success();
            });
        Assert.True(upgraded.IsSuccess);
        Assert.Equal(1, materializeCalls);
        Assert.Single(share.GetActiveShares());
        Assert.NotEqual(previewInfo.Id, upgraded.Value!.Id);

        using var http = new HttpClient();
        var oldUrl = previewInfo.Url.Replace(share.GetLocalLanAddress(), "127.0.0.1");
        var newDlUrl = upgraded.Value.Url.Replace(share.GetLocalLanAddress(), "127.0.0.1").Replace("/s/", "/dl/");
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(oldUrl)).StatusCode);
        var dlResp = await http.GetAsync(newDlUrl);
        Assert.Equal(HttpStatusCode.OK, dlResp.StatusCode);
        Assert.Equal(payload, await dlResp.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Telegram_Smart_Media_Share_Routes_Photo_Video_Audio_And_Document_Endpoints()
    {
        var h = await CreateHarnessAsync();
        var dummyPng = CreateSampleFile("pic.png", [137, 80, 78, 71]);
        var dummyMp4 = CreateSampleFile("clip.mp4", [0, 0, 0, 24]);
        var dummyMp3 = CreateSampleFile("song.mp3", [73, 68, 51, 3]);
        var dummyTxt = CreateSampleFile("note.txt", Encoding.UTF8.GetBytes("hi"));

        Assert.True((await h.Pairing.SendSharedDocumentAsync(dummyPng, "pic.png", null)).IsSuccess);
        Assert.True((await h.Pairing.SendSharedDocumentAsync(dummyMp4, "clip.mp4", null)).IsSuccess);
        Assert.True((await h.Pairing.SendSharedDocumentAsync(dummyMp3, "song.mp3", null)).IsSuccess);
        Assert.True((await h.Pairing.SendSharedDocumentAsync(dummyTxt, "note.txt", null)).IsSuccess);

        Assert.Contains(h.Server.CalledEndpoints, e => e.EndsWith("/sendPhoto"));
        Assert.Contains(h.Server.CalledEndpoints, e => e.EndsWith("/sendVideo"));
        Assert.Contains(h.Server.CalledEndpoints, e => e.EndsWith("/sendAudio"));
        Assert.Contains(h.Server.CalledEndpoints, e => e.EndsWith("/sendDocument"));
    }

    [Fact]
    public async Task Keyset_Cursor_Pagination_Partitions_350_Rows_With_Zero_Duplicates_And_Category_Search()
    {
        var h = await CreateHarnessAsync();
        var user = (await h.Session.RegisterAsync("Pager", "pager@vault.local", "StrongPass!2026")).Value!;

        // Insert 350 synthetic transfer history rows across mixed categories & directions
        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-400);
        await using (var db = h.DbFactory.CreateDbContext())
        {
            for (int i = 0; i < 350; i++)
            {
                var isImage = i % 5 == 0;
                var fileName = isImage ? $"photo_{i:D3}.png" : $"report_{i:D3}.txt";
                var ts = baseTime.AddSeconds(i);
                db.TransferHistory.Add(new TransferHistoryEntity
                {
                    Id = Guid.NewGuid(),
                    UserId = user.Id,
                    Direction = i % 10 == 0 ? "download" : "upload",
                    FileName = fileName,
                    FolderPath = "/",
                    ProviderKey = StorageProviderKeys.RemoteRelay,
                    TotalBytes = 1024 + i,
                    TransferredBytes = 1024 + i,
                    Status = "completed",
                    FileCategory = FileCatalogService.ClassifyFileCategory(fileName),
                    StartedAt = ts,
                    StartedAtMs = ts.ToUnixTimeMilliseconds(),
                    CompletedAt = ts
                });
            }
            await db.SaveChangesAsync();
        }

        // Walk ALL 4 pages (100, 100, 100, 50) using pure Keyset Forward Seek!
        var seenIds = new HashSet<Guid>();
        var p1 = (await h.Catalog.QueryTransferHistoryPageAsync(user.Id, new TransferPageRequest(PageSize: 100))).Value!;
        Assert.Equal(350, p1.TotalCount);
        Assert.Equal(100, p1.Items.Count);
        Assert.True(p1.HasNextPage);
        Assert.Equal("seek_head", p1.EngineUsed);
        foreach (var item in p1.Items) Assert.True(seenIds.Add(item.Id));

        var p2 = (await h.Catalog.QueryTransferHistoryPageAsync(user.Id, new TransferPageRequest(PageSize: 100, AfterCursor: p1.NextCursor))).Value!;
        Assert.Equal(100, p2.Items.Count);
        Assert.True(p2.HasNextPage);
        Assert.True(p2.HasPreviousPage);
        Assert.Equal("keyset_forward", p2.EngineUsed);
        foreach (var item in p2.Items) Assert.True(seenIds.Add(item.Id));

        // Reverse seek back to Page 1 must match p1 EXACTLY!
        var backToP1 = (await h.Catalog.QueryTransferHistoryPageAsync(user.Id, new TransferPageRequest(PageSize: 100, BeforeCursor: p2.PreviousCursor))).Value!;
        Assert.Equal("keyset_reverse", backToP1.EngineUsed);
        Assert.Equal(p1.Items.Select(x => x.Id), backToP1.Items.Select(x => x.Id));

        var p3 = (await h.Catalog.QueryTransferHistoryPageAsync(user.Id, new TransferPageRequest(PageSize: 100, AfterCursor: p2.NextCursor))).Value!;
        Assert.Equal(100, p3.Items.Count);
        foreach (var item in p3.Items) Assert.True(seenIds.Add(item.Id));

        var p4 = (await h.Catalog.QueryTransferHistoryPageAsync(user.Id, new TransferPageRequest(PageSize: 100, AfterCursor: p3.NextCursor))).Value!;
        Assert.Equal(50, p4.Items.Count);
        Assert.False(p4.HasNextPage);
        foreach (var item in p4.Items) Assert.True(seenIds.Add(item.Id));

        Assert.Equal(350, seenIds.Count); // Exact partition — ZERO duplicates, ZERO skips!

        // SQLite category filter (350 / 5 = 70 PNG images)
        var imgPage = (await h.Catalog.QueryTransferHistoryPageAsync(user.Id, new TransferPageRequest(FileCategory: "image", PageSize: 100))).Value!;
        Assert.Equal(70, imgPage.TotalCount);
        Assert.All(imgPage.Items, x => Assert.EndsWith(".png", x.FileName));

        // SQLite LIKE name search
        var searchPage = (await h.Catalog.QueryTransferHistoryPageAsync(user.Id, new TransferPageRequest(SearchQuery: "report_12", PageSize: 100))).Value!;
        Assert.All(searchPage.Items, x => Assert.Contains("report_12", x.FileName));
    }

    [Fact]
    public void Shamir_2_Of_3_And_Bot_Anchor_Wrap_And_Hlc_Work_Mathematically()
    {
        var secret = RandomNumberGenerator.GetBytes(32);
        var shares = ShamirSecretSharing.Split(secret, threshold: 2, totalShares: 3);

        // ALL 3 subsets of size 2 reconstruct the exact secret!
        Assert.Equal(secret, ShamirSecretSharing.Combine([shares[0], shares[1]]));
        Assert.Equal(secret, ShamirSecretSharing.Combine([shares[0], shares[2]]));
        Assert.Equal(secret, ShamirSecretSharing.Combine([shares[1], shares[2]]));

        // Single share MUST fail!
        Assert.ThrowsAny<CryptographicException>(() => ShamirSecretSharing.Combine([shares[0]]));

        // Encoded share checksum catches tampering!
        var encA = ShamirSecretSharing.EncodeShare(shares[0]);
        Assert.True(ShamirSecretSharing.TryDecodeShare(encA, out var decA));
        Assert.Equal(shares[0].Data, decA.Data);
        var corrupted = encA[..^1] + (encA[^1] == 'A' ? 'B' : 'A');
        Assert.False(ShamirSecretSharing.TryDecodeShare(corrupted, out _));

        // Optional Bot-Anchored key wrap round-trips and rejects wrong anchor!
        var wrapped = ShamirSecretSharing.WrapMasterKeyWithAnchor(secret, "999:TOKEN", "-100123");
        Assert.Equal(secret, ShamirSecretSharing.UnwrapMasterKeyWithAnchor(wrapped, "999:TOKEN", "-100123"));
        Assert.ThrowsAny<CryptographicException>(() => ShamirSecretSharing.UnwrapMasterKeyWithAnchor(wrapped, "999:WRONG", "-100123"));

        // HybridLogicalClock deterministic ordering even with backwards clock skew!
        var c1 = new HybridLogicalClock(1000, 0, "dev_a");
        var c2 = c1.Tick(900); // OS clock jumped backwards!
        Assert.True(c2.CompareTo(c1) > 0);
        Assert.Equal(1000, c2.PhysicalMs);
        Assert.Equal(1, c2.Logical);
        var merged = c2.Merge(new HybridLogicalClock(1500, 4, "dev_b"), 1100);
        Assert.Equal(1500, merged.PhysicalMs);
        Assert.Equal(5, merged.Logical);
    }

    [Fact]
    public async Task Device_Presence_Alerts_Respect_I18n_English_Default_And_Failed_Threshold()
    {
        var h = await CreateHarnessAsync();
        bool useArabic = false;
        var http = new HttpClient(new StubHttpHandler(h.Server.Handle));
        var presence = new DevicePresenceService(h.Paths, h.Protector, h.DbFactory, http, () => useArabic);

        // Default English (ZERO Arabic, ZERO emoji)
        Assert.True((await presence.SendLoginAlertAsync("OTP", isNewDevice: false, isSecurityWarning: false)).IsSuccess);
        Assert.Contains("[Sign-In] CloudVault", h.Server.SentMessages[^1].Text);
        Assert.DoesNotContain("تسجيل دخول", h.Server.SentMessages[^1].Text);

        // Switch app language to Arabic -> alert switches to Arabic (ZERO emoji)
        useArabic = true;
        Assert.True((await presence.SendLoginAlertAsync("OTP", isNewDevice: true, isSecurityWarning: false)).IsSuccess);
        Assert.Contains("[جهاز جديد] CloudVault", h.Server.SentMessages[^1].Text);

        // 1st and 2nd failures stay quiet; 3rd failure triggers Security Alert!
        var beforeCount = h.Server.SentMessages.Count;
        await presence.RecordFailedLoginAttemptAndAlertIfNeededAsync("OTP");
        await presence.RecordFailedLoginAttemptAndAlertIfNeededAsync("OTP");
        Assert.Equal(beforeCount, h.Server.SentMessages.Count);

        await presence.RecordFailedLoginAttemptAndAlertIfNeededAsync("OTP");
        Assert.Equal(beforeCount + 1, h.Server.SentMessages.Count);
        Assert.Contains("[تنبيه أمني] CloudVault", h.Server.SentMessages[^1].Text);
    }

    [Fact]
    public async Task Two_Device_Lazy_Manifest_Sync_Lists_Files_Without_Blob_Download_And_Enforces_Remote_Revoke()
    {
        // Device A uploads a file, generates Shamir 2-of-3, opts into Bot-Anchored wrap, pushes pinned CVMAN01 manifest.
        var devA = await CreateHarnessAsync();
        await devA.Session.RegisterAsync("Owner", "owner@vault.local", "StrongPass!2026");
        var src = CreateSampleFile("sync_video.mp4", Encoding.UTF8.GetBytes("VIDEO_BLOB_DATA_DO_NOT_DOWNLOAD_ON_SYNC"));
        Assert.True((await devA.Files.UploadAsync(src, "/videos")).IsSuccess);

        var httpA = new HttpClient(new StubHttpHandler(devA.Server.Handle));
        var presA = new DevicePresenceService(devA.Paths, devA.Protector, devA.DbFactory, httpA);
        var syncA = new TelegramManifestSyncService(httpA, devA.DbFactory, devA.Protector, devA.KeyProvider, presA, devA.Paths);

        var shamir = await syncA.SetupOrRotateShamirSharesAsync();
        Assert.True(shamir.IsSuccess);
        Assert.True((await syncA.SetBotAnchorConvenienceModeAsync(true)).IsSuccess);
        Assert.NotNull(devA.Server.PinnedFileId);

        // Device B starts completely fresh on the SAME fake Telegram channel!
        var devB = await CreateHarnessAsync(configureTelegram: true, sharedServer: devA.Server);
        var userB = (await devB.Session.RegisterAsync("Owner", "owner@vault.local", "StrongPass!2026")).Value!;
        var httpB = new HttpClient(new StubHttpHandler(devA.Server.Handle));
        var presB = new DevicePresenceService(devB.Paths, devB.Protector, devB.DbFactory, httpB);
        var syncB = new TelegramManifestSyncService(httpB, devB.DbFactory, devB.Protector, devB.KeyProvider, presB, devB.Paths);

        var pull = await syncB.PullAndMergeManifestAsync(userB.Id);
        Assert.True(pull.IsSuccess);
        Assert.Equal(1, pull.Value!.NewRemoteFiles);
        Assert.False(pull.Value.CurrentDeviceRevoked);

        // Device B sees "sync_video.mp4" immediately with ZERO video blob download!
        var listB = await devB.Files.ListAsync();
        Assert.Single(listB.Value!);
        Assert.Equal("sync_video.mp4", listB.Value![0].Name);

        // Device B also gets folder hierarchy and completed upload history entry immediately (Uploads tab!)
        var foldersB = await devB.Files.ListFoldersAsync();
        Assert.Contains(foldersB.Value!, f => f.Path == "/videos");
        var histB = await devB.Files.QueryTransferHistoryPageAsync(new TransferPageRequest(Direction: "upload", PageSize: 20, IncludeTotalCount: true));
        Assert.True(histB.IsSuccess);
        Assert.Equal(1, histB.Value!.TotalCount);
        Assert.Equal("sync_video.mp4", histB.Value.Items[0].FileName);

        // Re-pulling is 100% idempotent (zero duplicate files or upload history rows)
        var pullAgain = await syncB.PullAndMergeManifestAsync(userB.Id);
        Assert.True(pullAgain.IsSuccess);
        Assert.Equal(0, pullAgain.Value!.NewRemoteFiles);
        var histB2 = await devB.Files.QueryTransferHistoryPageAsync(new TransferPageRequest(Direction: "upload", PageSize: 20, IncludeTotalCount: true));
        Assert.Equal(1, histB2.Value!.TotalCount);

        // Register Device B by pushing, then Device A revokes Device B remotely!
        Assert.True((await syncB.PushManifestAsync()).IsSuccess);
        Assert.True((await syncA.PullAndMergeManifestAsync(devA.Session.CurrentUser!.Id)).IsSuccess);
        var devBId = presB.GetCurrentDeviceIdentity().DeviceId;
        Assert.True((await syncA.RevokeRemoteDeviceAsync(devBId)).IsSuccess);

        var pullAfterRevoke = await syncB.PullAndMergeManifestAsync(userB.Id);
        Assert.True(pullAfterRevoke.IsSuccess);
        Assert.True(pullAfterRevoke.Value!.CurrentDeviceRevoked);
    }

    [Fact]
    public async Task Device_Approval_Inline_Keyboard_And_Block_Callback_Work_With_I18n()
    {
        var h = await CreateHarnessAsync();
        await h.Session.RegisterAsync("Owner", "owner@vault.local", "StrongPass!2026");

        bool useArabic = false;
        var http = new HttpClient(new StubHttpHandler(h.Server.Handle));
        var pres = new DevicePresenceService(h.Paths, h.Protector, h.DbFactory, http, () => useArabic);
        var sync = new TelegramManifestSyncService(http, h.DbFactory, h.Protector, h.KeyProvider, pres, h.Paths);

        // Register current device in manifest
        Assert.True((await sync.PushManifestAsync()).IsSuccess);
        var devId = pres.GetCurrentDeviceIdentity().DeviceId;

        // 1. Send inline approval keyboard alert (English default, zero emoji)
        Assert.True((await pres.SendApprovalRequestAlertAsync("OTP")).IsSuccess);
        Assert.Contains("[Access Request] CloudVault", h.Server.SentMessages[^1].Text);
        Assert.Single(h.Server.SentReplyMarkups);
        Assert.Contains($"cvdev:approve:{devId}", h.Server.SentReplyMarkups[0]);
        Assert.Contains($"cvdev:deny:{devId}", h.Server.SentReplyMarkups[0]);
        Assert.Contains($"cvdev:block:{devId}", h.Server.SentReplyMarkups[0]);

        // 2. Simulate owner tapping "Block" in Telegram!
        h.Server.UpdatesJsonOverride = $$"""
            {
              "ok": true,
              "result": [
                {
                  "update_id": 99,
                  "callback_query": {
                    "id": "cb_123",
                    "data": "cvdev:block:{{devId}}"
                  }
                }
              ]
            }
            """;

        var cbRes = await sync.ProcessBotDeviceApprovalCallbacksAsync();
        Assert.True(cbRes.IsSuccess);
        Assert.Equal(1, cbRes.Value);
        Assert.Equal(1, h.Server.CallbackAckCount);

        var devices = await sync.GetSyncedDevicesAsync();
        var updated = Assert.Single(devices);
        Assert.Equal("blocked", updated.EffectiveTrustState);
        Assert.True(updated.IsBlocked);
        Assert.True(updated.IsRevoked);

        // 3. Switch language to Arabic -> alert text switches cleanly
        useArabic = true;
        Assert.True((await pres.SendApprovalRequestAlertAsync("OTP")).IsSuccess);
        Assert.Contains("[طلب إذن دخول] CloudVault", h.Server.SentMessages[^1].Text);
    }

    [Fact]
    public async Task Transfer_History_Supports_Single_Delete_And_Direction_Scoped_Clear()
    {
        var h = await CreateHarnessAsync();
        var user = (await h.Session.RegisterAsync("Hist", "hist@vault.local", "StrongPass!2026")).Value!;

        var up1 = Guid.NewGuid();
        var up2 = Guid.NewGuid();
        var dl1 = Guid.NewGuid();
        var dl2 = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await using (var db = h.DbFactory.CreateDbContext())
        {
            db.TransferHistory.AddRange(
                new TransferHistoryEntity { Id = up1, UserId = user.Id, Direction = "upload", FileName = "a.txt", FolderPath = "/", ProviderKey = StorageProviderKeys.RemoteRelay, TotalBytes = 10, TransferredBytes = 10, Status = "completed", FileCategory = "text", StartedAt = now, StartedAtMs = now.ToUnixTimeMilliseconds() },
                new TransferHistoryEntity { Id = up2, UserId = user.Id, Direction = "upload", FileName = "b.txt", FolderPath = "/", ProviderKey = StorageProviderKeys.RemoteRelay, TotalBytes = 10, TransferredBytes = 10, Status = "completed", FileCategory = "text", StartedAt = now.AddSeconds(1), StartedAtMs = now.AddSeconds(1).ToUnixTimeMilliseconds() },
                new TransferHistoryEntity { Id = dl1, UserId = user.Id, Direction = "download", FileName = "c.png", FolderPath = "/", ProviderKey = StorageProviderKeys.RemoteRelay, TotalBytes = 20, TransferredBytes = 20, Status = "completed", FileCategory = "image", StartedAt = now.AddSeconds(2), StartedAtMs = now.AddSeconds(2).ToUnixTimeMilliseconds() },
                new TransferHistoryEntity { Id = dl2, UserId = user.Id, Direction = "download", FileName = "d.png", FolderPath = "/", ProviderKey = StorageProviderKeys.RemoteRelay, TotalBytes = 20, TransferredBytes = 20, Status = "completed", FileCategory = "image", StartedAt = now.AddSeconds(3), StartedAtMs = now.AddSeconds(3).ToUnixTimeMilliseconds() });
            await db.SaveChangesAsync();
        }

        // Single item delete removes only up1
        Assert.True((await h.Catalog.DeleteTransferHistoryItemAsync(user.Id, up1)).IsSuccess);
        var ups = (await h.Catalog.QueryTransferHistoryPageAsync(user.Id, new TransferPageRequest(Direction: "upload"))).Value!;
        Assert.Equal(1, ups.TotalCount);
        Assert.Equal("b.txt", ups.Items[0].FileName);

        // Direction-scoped clear on "download" removes BOTH downloads while leaving upload "b.txt" intact!
        Assert.True((await h.Catalog.ClearTransferHistoryAsync(user.Id, "download")).IsSuccess);
        var dls = (await h.Catalog.QueryTransferHistoryPageAsync(user.Id, new TransferPageRequest(Direction: "download"))).Value!;
        Assert.Equal(0, dls.TotalCount);
        var upsAfter = (await h.Catalog.QueryTransferHistoryPageAsync(user.Id, new TransferPageRequest(Direction: "upload"))).Value!;
        Assert.Equal(1, upsAfter.TotalCount);
    }

    [Fact]
    public void Shared_Domain_Classifiers_And_Infrastructure_Helpers_Are_Consistent()
    {
        // FileCategoryClassifier canonical mappings
        Assert.Equal("image", FileCategoryClassifier.Classify("avatar.WEBP"));
        Assert.Equal("text", FileCategoryClassifier.Classify("notes.md"));
        Assert.Equal("text", FileCategoryClassifier.Classify("server.log"));
        Assert.Equal("video", FileCategoryClassifier.Classify("movie.mp4"));
        Assert.Equal("audio", FileCategoryClassifier.Classify("track.flac"));
        Assert.Equal("archive", FileCategoryClassifier.Classify("bundle.tar.gz"));
        Assert.Equal("code", FileCategoryClassifier.Classify("Program.cs"));
        Assert.Equal("other", FileCategoryClassifier.Classify("binary.dat"));

        Assert.Equal("PNG", FileCategoryClassifier.GetExtensionBadge("pic.png"));
        Assert.Equal("FILE", FileCategoryClassifier.GetExtensionBadge("Makefile"));
        Assert.Equal("CSPRO", FileCategoryClassifier.GetExtensionBadge("App.csproj"));

        // MimeTypeResolver canonical mappings
        Assert.Equal("video/mp4", MimeTypeResolver.Resolve("clip.mp4"));
        Assert.Equal("image/png", MimeTypeResolver.Resolve("pic.png"));
        Assert.Equal("application/pdf", MimeTypeResolver.Resolve("doc.pdf"));
        Assert.Equal("text/plain; charset=utf-8", MimeTypeResolver.Resolve("readme.md"));
        Assert.Equal("video/webm", MimeTypeResolver.ResolveMediaUploadMime("clip.webm"));
        Assert.Equal("application/octet-stream", MimeTypeResolver.ResolveMediaUploadMime("data.bin"));

        // NetworkAddressResolver returns valid IPv4
        var ip = NetworkAddressResolver.GetPrimaryLanIpv4();
        Assert.True(System.Net.IPAddress.TryParse(ip, out var parsed) && parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);

        // TelegramBotSupport retry_after extraction
        Assert.Equal(12, TelegramBotSupport.ExtractRetryAfter("""{"parameters":{"retry_after":12}}"""));
        Assert.Equal(60, TelegramBotSupport.ExtractRetryAfter("""{"parameters":{"retry_after":999}}"""));
        Assert.Equal(3, TelegramBotSupport.ExtractRetryAfter("not-json"));
    }

    [Fact]
    public async Task TelegramBotSupport_Loads_Dpapi_Protected_Config_And_Handles_Missing_Config()
    {
        var empty = await CreateHarnessAsync(configureTelegram: false);
        var loadedEmpty = await TelegramBotSupport.LoadRuntimeConfigAsync(empty.DbFactory, empty.Protector);
        Assert.NotNull(loadedEmpty);
        Assert.False(loadedEmpty!.Enabled);
        Assert.Equal("", loadedEmpty.BotToken);

        var configured = await CreateHarnessAsync(configureTelegram: true);
        var loaded = await TelegramBotSupport.LoadRuntimeConfigAsync(configured.DbFactory, configured.Protector);
        Assert.NotNull(loaded);
        Assert.True(loaded!.Enabled);
        Assert.Equal("999:TEST_TOKEN", loaded.BotToken);
        Assert.Equal("-100123456", loaded.ChatId);
    }

    private static HttpResponseMessage JsonResp(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
