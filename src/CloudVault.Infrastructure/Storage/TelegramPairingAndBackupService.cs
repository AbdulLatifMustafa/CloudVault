namespace CloudVault.Infrastructure.Storage;

using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudVault.Domain.Common;
using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;
using CloudVault.Infrastructure.Configuration;
using CloudVault.Infrastructure.Persistence;
using CloudVault.Infrastructure.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// Backend-less device-only Telegram bot pairing, automatic chat discovery after /start,
/// recovery-key delivery via sendMessage, and portable AES-256-GCM encrypted SQLite + master-key
/// backup &amp; cross-device restore ("CVBK01").
/// </summary>
public sealed class TelegramPairingAndBackupService : IRemotePairingService
{
    public const string LatestBackupPreferenceKey = "remote_latest_backup_v1";
    public const int DefaultBackupKdfIterations = 600_000;
    private const int MinBackupKdfIterations = 100_000;
    private const int MaxBackupKdfIterations = 5_000_000;
    private const int HeaderSize = 48;
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly byte[] BackupMagic = Encoding.ASCII.GetBytes("CVBK01\0\0");

    private sealed record TelegramBackupRef(
        string FileId,
        string MessageId,
        string ChatId,
        string FileName,
        long SizeBytes,
        string Sha256,
        DateTimeOffset CreatedAt);

    private sealed record ResolvedBotConfig(
        string EndpointUrl,
        string BotToken,
        string ChatId);

    private readonly HttpClient _http;
    private readonly ICloudVaultDbContextFactory _dbFactory;
    private readonly ISecretProtector _protector;
    private readonly LocalMasterKeyProvider _keyProvider;
    private readonly ILocalDatabaseMaintenance _dbMaintenance;
    private readonly LocalPaths _paths;
    private readonly int _kdfIterations;
    private readonly ILogger<TelegramPairingAndBackupService>? _logger;
    private readonly TransferHistoryRepository? _historyRepo;

    public TelegramPairingAndBackupService(
        HttpClient http,
        ICloudVaultDbContextFactory dbFactory,
        ISecretProtector protector,
        LocalMasterKeyProvider keyProvider,
        ILocalDatabaseMaintenance dbMaintenance,
        LocalPaths paths,
        int kdfIterations = DefaultBackupKdfIterations,
        ILogger<TelegramPairingAndBackupService>? logger = null,
        TransferHistoryRepository? historyRepo = null)
    {
        _http = http;
        _dbFactory = dbFactory;
        _protector = protector;
        _keyProvider = keyProvider;
        _dbMaintenance = dbMaintenance;
        _paths = paths;
        _kdfIterations = Math.Max(MinBackupKdfIterations, kdfIterations);
        _logger = logger;
        _historyRepo = historyRepo;
    }

    public async Task<Result<BotIdentityInfo>> GetBotIdentityAsync(
        string? credentialOverride,
        string? endpointOverride,
        CancellationToken ct = default)
    {
        var cfg = await ResolveConfigAsync(credentialOverride, null, endpointOverride, requireChatId: false, ct);
        if (!cfg.IsSuccess) return Result<BotIdentityInfo>.Failure(cfg.Error!.Kind, cfg.Error.Message);

        try
        {
            var url = $"{cfg.Value!.EndpointUrl}/bot{cfg.Value.BotToken}/getMe";
            using var resp = await _http.GetAsync(url, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                return Result<BotIdentityInfo>.Failure(ErrorKind.Unauthorized, "Invalid bot token (HTTP 401).");
            if (!resp.IsSuccessStatusCode)
                return Result<BotIdentityInfo>.Failure(ErrorKind.Network, $"Telegram getMe failed (HTTP {(int)resp.StatusCode}).");

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
                return Result<BotIdentityInfo>.Failure(ErrorKind.Unauthorized, TryGetDescription(doc.RootElement) ?? "Invalid bot token.");

            var result = doc.RootElement.GetProperty("result");
            var username = result.TryGetProperty("username", out var un) ? un.GetString() ?? "bot" : "bot";
            var firstName = result.TryGetProperty("first_name", out var fn) ? fn.GetString() ?? username : username;
            return Result<BotIdentityInfo>.Success(new BotIdentityInfo($"@{username.TrimStart('@')}", firstName));
        }
        catch (OperationCanceledException)
        {
            return Result<BotIdentityInfo>.Failure(ErrorKind.Cancelled, "Request cancelled.");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("Bot identity check failed ({ErrorType}).", ex.GetType().Name);
            return Result<BotIdentityInfo>.Failure(ErrorKind.Network, "Unable to contact Telegram API. Check your connection.");
        }
    }

    public async Task<Result<IReadOnlyList<DiscoveredChatTarget>>> DiscoverChatsAfterStartAsync(
        string? credentialOverride,
        string? endpointOverride,
        CancellationToken ct = default)
    {
        var cfg = await ResolveConfigAsync(credentialOverride, null, endpointOverride, requireChatId: false, ct);
        if (!cfg.IsSuccess) return Result<IReadOnlyList<DiscoveredChatTarget>>.Failure(cfg.Error!.Kind, cfg.Error.Message);

        try
        {
            var allowed = Uri.EscapeDataString("[\"message\",\"channel_post\",\"my_chat_member\"]");
            var url = $"{cfg.Value!.EndpointUrl}/bot{cfg.Value.BotToken}/getUpdates?timeout=1&allowed_updates={allowed}";
            using var resp = await _http.GetAsync(url, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                return Result<IReadOnlyList<DiscoveredChatTarget>>.Failure(ErrorKind.Unauthorized, "Invalid bot token (HTTP 401).");
            if (resp.StatusCode == HttpStatusCode.Conflict)
                return Result<IReadOnlyList<DiscoveredChatTarget>>.Failure(ErrorKind.Conflict,
                    "A webhook is currently active on this bot (HTTP 409). Disable the webhook via deleteWebhook before using automatic discovery.");
            if (!resp.IsSuccessStatusCode)
                return Result<IReadOnlyList<DiscoveredChatTarget>>.Failure(ErrorKind.Network, $"Telegram getUpdates failed (HTTP {(int)resp.StatusCode}).");

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
                return Result<IReadOnlyList<DiscoveredChatTarget>>.Failure(ErrorKind.Storage, TryGetDescription(doc.RootElement) ?? "Telegram rejected getUpdates.");

            if (!doc.RootElement.TryGetProperty("result", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return Result<IReadOnlyList<DiscoveredChatTarget>>.Success([]);

            var map = new Dictionary<string, (DiscoveredChatTarget Target, bool SawStart)>(StringComparer.Ordinal);
            foreach (var update in arr.EnumerateArray())
            {
                if (TryExtractChat(update, "message", out var target, out var isStart)
                    || TryExtractChat(update, "channel_post", out target, out isStart)
                    || TryExtractChat(update, "my_chat_member", out target, out isStart))
                {
                    if (!map.TryGetValue(target.ChatId, out var existing)
                        || (isStart && !existing.SawStart)
                        || (target.LastSeenAt ?? DateTimeOffset.MinValue) >= (existing.Target.LastSeenAt ?? DateTimeOffset.MinValue))
                    {
                        map[target.ChatId] = (target, isStart || existing.SawStart);
                    }
                }
            }

            var ordered = map.Values
                .OrderByDescending(x => x.SawStart)
                .ThenByDescending(x => x.Target.LastSeenAt ?? DateTimeOffset.MinValue)
                .Select(x => x.Target)
                .ToList();

            return Result<IReadOnlyList<DiscoveredChatTarget>>.Success(ordered);
        }
        catch (OperationCanceledException)
        {
            return Result<IReadOnlyList<DiscoveredChatTarget>>.Failure(ErrorKind.Cancelled, "Discovery cancelled.");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("Chat discovery failed ({ErrorType}).", ex.GetType().Name);
            return Result<IReadOnlyList<DiscoveredChatTarget>>.Failure(ErrorKind.Network, "Unable to discover chats from Telegram API.");
        }
    }

    public async Task<Result> SendRecoveryKeyMessageAsync(
        string? credentialOverride,
        string? destinationOverride,
        string? endpointOverride,
        string userDisplayName,
        string recoveryKey,
        bool arabicMessage,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(recoveryKey))
            return Result.Failure(ErrorKind.Validation, "Recovery key is empty.");

        var cfg = await ResolveConfigAsync(credentialOverride, destinationOverride, endpointOverride, requireChatId: true, ct);
        if (!cfg.IsSuccess) return Result.Failure(cfg.Error!.Kind, cfg.Error.Message);

        var safeName = string.IsNullOrWhiteSpace(userDisplayName) ? "CloudVault User" : userDisplayName.Trim();
        var text = arabicMessage
            ? $"CloudVault — مفتاح الحفظ والاسترداد\n\n" +
              $"مرحباً {safeName}،\n" +
              $"احتفظ بهذا المفتاح في مكان آمن وخارج هذا الجهاز. ستحتاجه لإعادة تعيين كلمة المرور أو لاستعادة النسخة الاحتياطية المشفّرة لقاعدة البيانات:\n\n" +
              $"{recoveryKey}\n\n" +
              $"تنبيه أمني: لا يحتفظ CloudVault بنسخة نصّية من هذا المفتاح (يخزّن بصمة PBKDF2-SHA256 فقط). لا تشاركه مع أي شخص."
            : $"CloudVault — Your Recovery & Backup Key\n\n" +
              $"Hello {safeName},\n" +
              $"Store this key safely off-device. You will need it to reset your password offline or restore your encrypted database backup:\n\n" +
              $"{recoveryKey}\n\n" +
              $"Security note: CloudVault only stores a PBKDF2-SHA256 hash of this key — never the raw key. Do not share it with anyone.";

        try
        {
            var res = await TelegramBotSupport.SendMessageAsync(_http, cfg.Value!.EndpointUrl, cfg.Value.BotToken, cfg.Value.ChatId, text, null, ct);
            if (!res.IsSuccess) return res;

            _logger?.LogInformation("Sent one-time recovery key message via configured bot channel.");
            return Result.Success();
        }
        catch (OperationCanceledException)
        {
            return Result.Failure(ErrorKind.Cancelled, "Send cancelled.");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("Recovery key sendMessage failed ({ErrorType}).", ex.GetType().Name);
            return Result.Failure(ErrorKind.Network, "Unable to send recovery key via Telegram API.");
        }
    }

    public async Task<Result> SendLoginCodeMessageAsync(
        string? credentialOverride,
        string? destinationOverride,
        string? endpointOverride,
        string userDisplayName,
        string oneTimeCode,
        int expiresInMinutes,
        bool arabicMessage,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(oneTimeCode))
            return Result.Failure(ErrorKind.Validation, "Login code is empty.");

        var cfg = await ResolveConfigAsync(credentialOverride, destinationOverride, endpointOverride, requireChatId: true, ct);
        if (!cfg.IsSuccess) return Result.Failure(cfg.Error!.Kind, cfg.Error.Message);

        var safeName = string.IsNullOrWhiteSpace(userDisplayName) ? "CloudVault" : userDisplayName.Trim();
        var text = arabicMessage
            ? $"CloudVault — رمز الدخول المؤقت\n\n" +
              $"مرحباً {safeName}،\n" +
              $"رمز التحقق المؤقت الخاص بك هو:\n\n" +
              $"{oneTimeCode}\n\n" +
              $"ينتهي هذا الرمز خلال {expiresInMinutes} دقائق. لا تشاركه مع أي شخص."
            : $"CloudVault — Sign-In Code\n\n" +
              $"Hello {safeName},\n" +
              $"Your one-time verification code is:\n\n" +
              $"{oneTimeCode}\n\n" +
              $"This code expires in {expiresInMinutes} minutes. Do not share it with anyone.";

        try
        {
            var res = await TelegramBotSupport.SendMessageAsync(_http, cfg.Value!.EndpointUrl, cfg.Value.BotToken, cfg.Value.ChatId, text, null, ct);
            if (!res.IsSuccess) return res;

            _logger?.LogInformation("Sent one-time sign-in code via configured bot channel.");
            return Result.Success();
        }
        catch (OperationCanceledException)
        {
            return Result.Failure(ErrorKind.Cancelled, "Send cancelled.");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("Login code sendMessage failed ({ErrorType}).", ex.GetType().Name);
            return Result.Failure(ErrorKind.Network, "Unable to send sign-in code via Telegram API.");
        }
    }

    public async Task<Result<RemoteBackupDescriptor>> UploadEncryptedDatabaseBackupAsync(
        string backupPassphraseOrRecoveryKey,
        CancellationToken ct = default)
    {
        var normalizedPass = NormalizeBackupPassphrase(backupPassphraseOrRecoveryKey);
        if (normalizedPass.Length < 8)
            return Result<RemoteBackupDescriptor>.Failure(ErrorKind.Validation, "Enter your recovery key or a backup passphrase (at least 8 characters).");

        var cfg = await ResolveConfigAsync(null, null, null, requireChatId: true, ct);
        if (!cfg.IsSuccess) return Result<RemoteBackupDescriptor>.Failure(cfg.Error!.Kind, cfg.Error.Message);

        var (maxUpload, _) = TelegramStorageProvider.ResolveLimits(cfg.Value!.EndpointUrl);
        var tempZipPath = Path.Combine(_paths.TempDirectory, $"cvbk_src_{Guid.NewGuid():N}.zip");
        var tempEncPath = Path.Combine(_paths.TempDirectory, $"cvbk_enc_{Guid.NewGuid():N}.cvbk");
        var tempDbSnap = Path.Combine(_paths.TempDirectory, $"cvbk_db_{Guid.NewGuid():N}.db");

        try
        {
            Directory.CreateDirectory(_paths.TempDirectory);

            // 1. Consistent online SQLite snapshot via VACUUM INTO
            await using (var db = _dbFactory.CreateDbContext())
            {
                await db.Database.OpenConnectionAsync(ct);
                try
                {
                    await using var cmd = db.Database.GetDbConnection().CreateCommand();
                    var escaped = tempDbSnap.Replace("'", "''");
                    cmd.CommandText = $"VACUUM INTO '{escaped}';";
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                finally
                {
                    await db.Database.CloseConnectionAsync();
                }
            }

            // 2. Bundle snapshot + raw master key inside ZIP (protected immediately by CVBK01 AES-256-GCM)
            var masterKey = _keyProvider.GetOrCreateMasterKey();
            using (var zipFs = File.Create(tempZipPath))
            using (var archive = new ZipArchive(zipFs, ZipArchiveMode.Create, leaveOpen: false))
            {
                archive.CreateEntryFromFile(tempDbSnap, "cloudvault.db", CompressionLevel.Optimal);
                var keyEntry = archive.CreateEntry("master.key", CompressionLevel.NoCompression);
                await using var ks = keyEntry.Open();
                await ks.WriteAsync(masterKey, ct);
            }

            // 3. Encrypt portable envelope with PBKDF2-SHA256 + AES-256-GCM
            var zipBytes = await File.ReadAllBytesAsync(tempZipPath, ct);
            var encBytes = EncryptBackupEnvelope(zipBytes, normalizedPass, _kdfIterations);
            CryptographicOperations.ZeroMemory(zipBytes);

            if (encBytes.LongLength > maxUpload)
            {
                return Result<RemoteBackupDescriptor>.Failure(ErrorKind.Validation,
                    $"Encrypted backup ({ByteFormatter.Format(encBytes.LongLength)}) exceeds current upload limit ({ByteFormatter.Format(maxUpload)}).");
            }

            await File.WriteAllBytesAsync(tempEncPath, encBytes, ct);
            var sha256 = Convert.ToHexString(SHA256.HashData(encBytes)).ToLowerInvariant();
            var now = DateTimeOffset.UtcNow;
            var fileName = $"cv_backup_{now:yyyyMMdd_HHmmss}.cvbk";

            // 4. Upload to Telegram chat/channel
            var url = $"{cfg.Value.EndpointUrl}/bot{cfg.Value.BotToken}/sendDocument";
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(cfg.Value.ChatId), "chat_id");
            form.Add(new StringContent($"CloudVault Encrypted Vault Backup (CVBK01) · {now:yyyy-MM-dd HH:mm} UTC"), "caption");
            await using var docStream = File.OpenRead(tempEncPath);
            var fileContent = new StreamContent(docStream);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(fileContent, "document", fileName);

            using var resp = await _http.PostAsync(url, form, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                return Result<RemoteBackupDescriptor>.Failure(ErrorKind.Unauthorized, "Invalid bot token (HTTP 401).");
            if (!resp.IsSuccessStatusCode)
                return Result<RemoteBackupDescriptor>.Failure(ErrorKind.Network, $"Telegram backup upload failed (HTTP {(int)resp.StatusCode}).");

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
                return Result<RemoteBackupDescriptor>.Failure(ErrorKind.Storage, TryGetDescription(doc.RootElement) ?? "Telegram rejected backup upload.");

            var resultEl = doc.RootElement.GetProperty("result");
            var msgId = resultEl.GetProperty("message_id").GetRawText();
            var tgFileId = resultEl.GetProperty("document").GetProperty("file_id").GetString();
            if (string.IsNullOrWhiteSpace(tgFileId))
                return Result<RemoteBackupDescriptor>.Failure(ErrorKind.Storage, "Telegram did not return a file ID for the backup.");

            var backupRef = new TelegramBackupRef(tgFileId, msgId, cfg.Value.ChatId, fileName, encBytes.LongLength, sha256, now);
            await SaveLatestBackupRefAsync(backupRef, ct);

            await using (var db = _dbFactory.CreateDbContext())
            {
                db.AuditEvents.Add(new AuditEventEntity
                {
                    Id = Guid.NewGuid(),
                    Category = "backup",
                    Action = "remote_backup_uploaded",
                    Summary = $"Uploaded encrypted SQLite backup ({fileName}, {ByteFormatter.Format(encBytes.LongLength)}).",
                    TargetId = msgId,
                    CreatedAt = now
                });
                await db.SaveChangesAsync(ct);
            }

            _logger?.LogInformation("Uploaded encrypted vault backup {FileName} ({Bytes} bytes).", fileName, encBytes.LongLength);
            return Result<RemoteBackupDescriptor>.Success(
                new RemoteBackupDescriptor(msgId, fileName, encBytes.LongLength, sha256, now));
        }
        catch (OperationCanceledException)
        {
            return Result<RemoteBackupDescriptor>.Failure(ErrorKind.Cancelled, "Backup upload cancelled.");
        }
        catch (Exception ex)
        {
            _logger?.LogError("Encrypted remote backup upload failed ({ErrorType}).", ex.GetType().Name);
            return Result<RemoteBackupDescriptor>.Failure(ErrorKind.Storage, "Failed to upload encrypted database backup.");
        }
        finally
        {
            SafeDelete(tempDbSnap);
            SafeDelete(tempZipPath);
            SafeDelete(tempEncPath);
        }
    }

    public async Task<Result<RemoteBackupDescriptor>> RestoreEncryptedDatabaseBackupAsync(
        string? credentialOverride,
        string? destinationOverride,
        string? endpointOverride,
        string backupPassphraseOrRecoveryKey,
        CancellationToken ct = default)
    {
        var normalizedPass = NormalizeBackupPassphrase(backupPassphraseOrRecoveryKey);
        if (normalizedPass.Length < 8)
            return Result<RemoteBackupDescriptor>.Failure(ErrorKind.Validation, "Enter your recovery key or backup passphrase (at least 8 characters).");

        var cfg = await ResolveConfigAsync(credentialOverride, destinationOverride, endpointOverride, requireChatId: false, ct);
        if (!cfg.IsSuccess) return Result<RemoteBackupDescriptor>.Failure(cfg.Error!.Kind, cfg.Error.Message);

        var tempExtractDir = Path.Combine(_paths.TempDirectory, $"cvbk_restore_{Guid.NewGuid():N}");

        try
        {
            // 1. Locate backup file_id from local DPAPI metadata OR auto-discover latest cv_backup_*.cvbk via getUpdates
            var backupRef = await LoadLatestBackupRefAsync(ct);
            if (backupRef is null || string.IsNullOrWhiteSpace(backupRef.FileId))
            {
                var found = await FindLatestBackupViaUpdatesAsync(cfg.Value!, ct);
                if (!found.IsSuccess || found.Value is null)
                    return Result<RemoteBackupDescriptor>.Failure(found.Error?.Kind ?? ErrorKind.NotFound,
                        found.Error?.Message ?? "No encrypted CloudVault backup (.cvbk) was found in bot updates.");
                backupRef = found.Value;
            }

            // 2. Download encrypted backup bytes
            var pathRes = await ResolveRemoteFilePathAsync(cfg.Value!, backupRef.FileId, ct);
            if (!pathRes.IsSuccess || string.IsNullOrWhiteSpace(pathRes.Value))
                return Result<RemoteBackupDescriptor>.Failure(pathRes.Error!.Kind, pathRes.Error.Message);

            var dlUrl = $"{cfg.Value!.EndpointUrl}/file/bot{cfg.Value.BotToken}/{pathRes.Value.TrimStart('/')}";
            using var resp = await _http.GetAsync(dlUrl, ct);
            if (!resp.IsSuccessStatusCode)
                return Result<RemoteBackupDescriptor>.Failure(ErrorKind.Network, $"Backup download failed (HTTP {(int)resp.StatusCode}).");

            var encBytes = await resp.Content.ReadAsByteArrayAsync(ct);
            var actualSha = Convert.ToHexString(SHA256.HashData(encBytes)).ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(backupRef.Sha256)
                && !string.Equals(actualSha, backupRef.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return Result<RemoteBackupDescriptor>.Failure(ErrorKind.Integrity, "Downloaded backup failed SHA-256 verification.");
            }

            // 3. Decrypt CVBK01 envelope BEFORE touching any live files!
            byte[] zipBytes;
            try
            {
                zipBytes = DecryptBackupEnvelope(encBytes, normalizedPass);
            }
            catch (CryptographicException)
            {
                return Result<RemoteBackupDescriptor>.Failure(ErrorKind.Integrity,
                    "Decryption failed — wrong recovery key/passphrase or the backup file is corrupted/tampered.");
            }

            // 4. Extract cloudvault.db + master.key into isolated temp dir
            Directory.CreateDirectory(tempExtractDir);
            var extractedDb = Path.Combine(tempExtractDir, "cloudvault.db");
            byte[]? restoredMasterKey = null;

            using (var ms = new MemoryStream(zipBytes))
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false))
            {
                var dbEntry = archive.GetEntry("cloudvault.db");
                if (dbEntry is null)
                    return Result<RemoteBackupDescriptor>.Failure(ErrorKind.Integrity, "Backup archive is missing cloudvault.db.");

                dbEntry.ExtractToFile(extractedDb, overwrite: true);

                var keyEntry = archive.GetEntry("master.key");
                if (keyEntry is not null)
                {
                    await using var ks = keyEntry.Open();
                    using var kms = new MemoryStream();
                    await ks.CopyToAsync(kms, ct);
                    var rawKey = kms.ToArray();
                    if (rawKey.Length == 32) restoredMasterKey = rawKey;
                }
            }
            CryptographicOperations.ZeroMemory(zipBytes);

            // 5. Verify SQLite integrity of restored snapshot
            var checkConnStr = new SqliteConnectionStringBuilder { DataSource = extractedDb, Mode = SqliteOpenMode.ReadOnly }.ToString();
            await using (var checkConn = new SqliteConnection(checkConnStr))
            {
                await checkConn.OpenAsync(ct);
                await using var cmd = checkConn.CreateCommand();
                cmd.CommandText = "PRAGMA integrity_check;";
                var status = Convert.ToString(await cmd.ExecuteScalarAsync(ct));
                if (!string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase))
                    return Result<RemoteBackupDescriptor>.Failure(ErrorKind.Integrity, "Restored SQLite snapshot failed integrity check.");
            }

            // 6. Safety backup of current DB + atomic restore
            if (File.Exists(_paths.DatabasePath))
            {
                await _dbMaintenance.CreateBackupAsync("pre_remote_restore", ct);
            }

            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "-wal", "-shm" })
            {
                var sidecar = _paths.DatabasePath + suffix;
                if (File.Exists(sidecar)) File.Delete(sidecar);
            }

            File.Copy(extractedDb, _paths.DatabasePath, overwrite: true);
            _historyRepo?.InvalidateCountCache();

            if (restoredMasterKey is { Length: 32 })
            {
                _keyProvider.ReplaceMasterKey(restoredMasterKey, _paths.BackupDirectory);
                CryptographicOperations.ZeroMemory(restoredMasterKey);
            }

            // 7. Re-protect user-supplied bot credentials in restored DB (critical for cross-device DPAPI change)
            if (!string.IsNullOrWhiteSpace(credentialOverride) || !string.IsNullOrWhiteSpace(destinationOverride))
            {
                await using var db = _dbFactory.CreateDbContext();
                var providerCfg = await db.StorageProviderConfigs.FirstOrDefaultAsync(c => c.ProviderKey == StorageProviderKeys.RemoteRelay, ct);
                if (providerCfg is not null)
                {
                    if (!string.IsNullOrWhiteSpace(credentialOverride))
                        providerCfg.ProtectedCredential = _protector.ProtectString(credentialOverride.Trim());
                    if (!string.IsNullOrWhiteSpace(destinationOverride))
                        providerCfg.ProtectedDestination = _protector.ProtectString(destinationOverride.Trim());
                    if (!string.IsNullOrWhiteSpace(endpointOverride))
                        providerCfg.EndpointUrl = endpointOverride.Trim().TrimEnd('/');
                    providerCfg.IsEnabled = true;
                    providerCfg.UpdatedAt = DateTimeOffset.UtcNow;
                    await db.SaveChangesAsync(ct);
                }
            }

            await SaveLatestBackupRefAsync(backupRef with { Sha256 = actualSha, SizeBytes = encBytes.LongLength }, ct);
            _logger?.LogInformation("Restored encrypted vault backup {FileName}.", backupRef.FileName);

            return Result<RemoteBackupDescriptor>.Success(
                new RemoteBackupDescriptor(backupRef.MessageId, backupRef.FileName, encBytes.LongLength, actualSha, backupRef.CreatedAt));
        }
        catch (OperationCanceledException)
        {
            return Result<RemoteBackupDescriptor>.Failure(ErrorKind.Cancelled, "Restore cancelled.");
        }
        catch (Exception ex)
        {
            _logger?.LogError("Encrypted remote backup restore failed ({ErrorType}).", ex.GetType().Name);
            return Result<RemoteBackupDescriptor>.Failure(ErrorKind.Storage, "Failed to restore encrypted backup from Telegram.");
        }
        finally
        {
            try { if (Directory.Exists(tempExtractDir)) Directory.Delete(tempExtractDir, recursive: true); } catch { }
        }
    }

    public async Task<RemoteBackupSummary> GetLatestBackupSummaryAsync(CancellationToken ct = default)
    {
        var refData = await LoadLatestBackupRefAsync(ct);
        if (refData is null)
        {
            return new RemoteBackupSummary(false, null, 0, null, null);
        }

        return new RemoteBackupSummary(
            true,
            refData.FileName,
            refData.SizeBytes,
            refData.CreatedAt,
            string.IsNullOrWhiteSpace(refData.MessageId) ? null : $"#{refData.MessageId}");
    }

    public async Task<Result> SendSharedDocumentAsync(
        string localFilePath,
        string displayFileName,
        string? destinationOverride,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(localFilePath) || !File.Exists(localFilePath))
            return Result.Failure(ErrorKind.NotFound, "File to share was not found.");

        var cfg = await ResolveConfigAsync(null, destinationOverride, null, requireChatId: true, ct);
        if (!cfg.IsSuccess) return Result.Failure(cfg.Error!.Kind, cfg.Error.Message);

        var fi = new FileInfo(localFilePath);
        var (maxUpload, _) = TelegramStorageProvider.ResolveLimits(cfg.Value!.EndpointUrl);
        if (fi.Length > maxUpload)
            return Result.Failure(ErrorKind.Validation, $"File exceeds current Bot API share limit ({ByteFormatter.Format(maxUpload)}).");

        var safeName = string.IsNullOrWhiteSpace(displayFileName) ? fi.Name : displayFileName.Trim();
        var ext = Path.GetExtension(safeName).ToLowerInvariant();
        var (endpointMethod, fieldName, mimeType, extraStreaming) = ext switch
        {
            ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" => ("sendPhoto", "photo", MimeTypeResolver.ResolveMediaUploadMime(safeName), false),
            ".mp4" or ".mov" or ".m4v" or ".webm" => ("sendVideo", "video", MimeTypeResolver.ResolveMediaUploadMime(safeName), true),
            ".mp3" or ".m4a" or ".wav" or ".ogg" => ("sendAudio", "audio", MimeTypeResolver.ResolveMediaUploadMime(safeName), false),
            _ => ("sendDocument", "document", "application/octet-stream", false)
        };

        try
        {
            var url = $"{cfg.Value.EndpointUrl}/bot{cfg.Value.BotToken}/{endpointMethod}";
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(cfg.Value.ChatId), "chat_id");
            form.Add(new StringContent($"CloudVault Share · {safeName} ({ByteFormatter.Format(fi.Length)})"), "caption");
            if (extraStreaming)
            {
                form.Add(new StringContent("true"), "supports_streaming");
            }
            await using var stream = File.OpenRead(localFilePath);
            var docContent = new StreamContent(stream);
            docContent.Headers.ContentType = new MediaTypeHeaderValue(mimeType);
            form.Add(docContent, fieldName, safeName);

            using var resp = await _http.PostAsync(url, form, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                return Result.Failure(ErrorKind.Unauthorized, "Invalid bot token (HTTP 401).");
            if (!resp.IsSuccessStatusCode)
                return Result.Failure(ErrorKind.Network, $"Telegram share failed (HTTP {(int)resp.StatusCode}).");

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
                return Result.Failure(ErrorKind.Storage, TryGetDescription(doc.RootElement) ?? "Telegram rejected shared media/document.");

            _logger?.LogInformation("Sent shared media/document via {Endpoint} ({Bytes} bytes).", endpointMethod, fi.Length);
            return Result.Success();
        }
        catch (OperationCanceledException)
        {
            return Result.Failure(ErrorKind.Cancelled, "Share cancelled.");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("Shared document delivery failed ({ErrorType}).", ex.GetType().Name);
            return Result.Failure(ErrorKind.Network, "Unable to send shared document via Telegram API.");
        }
    }

    public static byte[] EncryptBackupEnvelope(byte[] plaintextZip, string normalizedPassphrase, int iterations = DefaultBackupKdfIterations)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var key = Rfc2898DeriveBytes.Pbkdf2(normalizedPassphrase, salt, iterations, HashAlgorithmName.SHA256, 32);

        try
        {
            var header = new byte[HeaderSize];
            BackupMagic.CopyTo(header, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), (uint)iterations);
            salt.CopyTo(header, 12);
            nonce.CopyTo(header, 28);
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(40, 8), plaintextZip.LongLength);

            var output = new byte[HeaderSize + plaintextZip.Length + TagSize];
            header.CopyTo(output, 0);
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plaintextZip, output.AsSpan(HeaderSize, plaintextZip.Length), output.AsSpan(HeaderSize + plaintextZip.Length, TagSize), header);
            return output;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public static byte[] DecryptBackupEnvelope(byte[] envelope, string normalizedPassphrase)
    {
        if (envelope.Length < HeaderSize + TagSize || !envelope.AsSpan(0, BackupMagic.Length).SequenceEqual(BackupMagic))
        {
            throw new CryptographicException("Invalid CloudVault backup envelope header.");
        }

        var header = envelope.AsSpan(0, HeaderSize);
        var iterations = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(8, 4));
        if (iterations < MinBackupKdfIterations || iterations > MaxBackupKdfIterations)
        {
            throw new CryptographicException("Invalid backup KDF iteration count.");
        }

        var salt = header.Slice(12, SaltSize).ToArray();
        var nonce = header.Slice(28, NonceSize).ToArray();
        var plainLen = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(40, 8));
        if (plainLen < 0 || HeaderSize + plainLen + TagSize != envelope.Length)
        {
            throw new CryptographicException("Truncated or corrupted backup envelope length.");
        }

        var key = Rfc2898DeriveBytes.Pbkdf2(normalizedPassphrase, salt, iterations, HashAlgorithmName.SHA256, 32);
        try
        {
            var plain = new byte[plainLen];
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, envelope.AsSpan(HeaderSize, (int)plainLen), envelope.AsSpan(HeaderSize + (int)plainLen, TagSize), plain, header);
            return plain;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public static string NormalizeBackupPassphrase(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        var trimmed = input.Trim();
        var stripped = trimmed.Replace("-", "").Replace(" ", "");
        // CloudVault recovery keys are 24 base32-ish alphanumeric chars formatted as XXXX-XXXX-...
        if (stripped.Length == 24 && stripped.All(c => char.IsAsciiLetterOrDigit(c)))
        {
            return Pbkdf2PasswordHasher.NormalizeRecoveryKey(trimmed);
        }
        return trimmed;
    }

    private async Task<Result<ResolvedBotConfig>> ResolveConfigAsync(
        string? credentialOverride,
        string? destinationOverride,
        string? endpointOverride,
        bool requireChatId,
        CancellationToken ct)
    {
        await using var db = _dbFactory.CreateDbContext();
        var entity = await db.StorageProviderConfigs.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ProviderKey == StorageProviderKeys.RemoteRelay, ct);

        if (!string.IsNullOrWhiteSpace(credentialOverride))
        {
            var trimmedOverride = credentialOverride.Trim();
            if (trimmedOverride.Length < 10 || !trimmedOverride.Contains(':'))
            {
                return Result<ResolvedBotConfig>.Failure(
                    ErrorKind.Validation,
                    "The Bot Token field has an invalid value. Clear it (leave it empty) to use your saved bot token, or paste the full token from @BotFather.");
            }
        }

        var token = !string.IsNullOrWhiteSpace(credentialOverride)
            ? credentialOverride.Trim()
            : (!string.IsNullOrWhiteSpace(entity?.ProtectedCredential) ? _protector.UnprotectString(entity.ProtectedCredential) ?? "" : "");

        var chatId = !string.IsNullOrWhiteSpace(destinationOverride)
            ? destinationOverride.Trim()
            : (!string.IsNullOrWhiteSpace(entity?.ProtectedDestination) ? _protector.UnprotectString(entity.ProtectedDestination) ?? "" : "");

        var endpoint = !string.IsNullOrWhiteSpace(endpointOverride)
            ? endpointOverride.Trim().TrimEnd('/')
            : (string.IsNullOrWhiteSpace(entity?.EndpointUrl) ? "https://api.telegram.org" : entity!.EndpointUrl!.TrimEnd('/'));

        if (string.IsNullOrWhiteSpace(token))
            return Result<ResolvedBotConfig>.Failure(ErrorKind.NotConfigured, "Enter or save your Telegram Bot Token first.");

        if (requireChatId && string.IsNullOrWhiteSpace(chatId))
            return Result<ResolvedBotConfig>.Failure(ErrorKind.NotConfigured, "Enter or discover your Target Chat / Channel ID first.");

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) && !uri.IsLoopback))
            return Result<ResolvedBotConfig>.Failure(ErrorKind.Validation, "Endpoint URL must use HTTPS (or loopback HTTP).");

        return Result<ResolvedBotConfig>.Success(new ResolvedBotConfig(endpoint, token, chatId));
    }

    private async Task<Result<TelegramBackupRef>> FindLatestBackupViaUpdatesAsync(ResolvedBotConfig cfg, CancellationToken ct)
    {
        var allowed = Uri.EscapeDataString("[\"message\",\"channel_post\"]");
        var url = $"{cfg.EndpointUrl}/bot{cfg.BotToken}/getUpdates?timeout=1&allowed_updates={allowed}";
        using var resp = await _http.GetAsync(url, ct);
        if (resp.StatusCode == HttpStatusCode.Conflict)
            return Result<TelegramBackupRef>.Failure(ErrorKind.Conflict, "Webhook active on this bot (HTTP 409). Cannot scan updates for backup.");
        if (!resp.IsSuccessStatusCode)
            return Result<TelegramBackupRef>.Failure(ErrorKind.Network, $"Could not scan Telegram updates (HTTP {(int)resp.StatusCode}).");

        var body = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean()
            || !doc.RootElement.TryGetProperty("result", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return Result<TelegramBackupRef>.Failure(ErrorKind.NotFound, "No backup found in Telegram updates.");

        TelegramBackupRef? newest = null;
        foreach (var update in arr.EnumerateArray())
        {
            var containerName = update.TryGetProperty("channel_post", out _) ? "channel_post"
                : update.TryGetProperty("message", out _) ? "message" : null;
            if (containerName is null) continue;

            var msg = update.GetProperty(containerName);
            if (!msg.TryGetProperty("document", out var d)) continue;
            var fn = d.TryGetProperty("file_name", out var fnEl) ? fnEl.GetString() ?? "" : "";
            if (!fn.EndsWith(".cvbk", StringComparison.OrdinalIgnoreCase)) continue;

            var chatId = msg.TryGetProperty("chat", out var c) && c.TryGetProperty("id", out var cid) ? cid.GetRawText() : "";
            if (!string.IsNullOrWhiteSpace(cfg.ChatId) && !string.Equals(chatId, cfg.ChatId, StringComparison.Ordinal))
                continue;

            var fileId = d.TryGetProperty("file_id", out var fid) ? fid.GetString() ?? "" : "";
            var fileSize = d.TryGetProperty("file_size", out var fs) && fs.TryGetInt64(out var s) ? s : 0;
            var msgId = msg.TryGetProperty("message_id", out var mid) ? mid.GetRawText() : "";
            var createdAt = msg.TryGetProperty("date", out var dt) && dt.TryGetInt64(out var unix)
                ? DateTimeOffset.FromUnixTimeSeconds(unix) : DateTimeOffset.UtcNow;

            if (!string.IsNullOrWhiteSpace(fileId) && (newest is null || createdAt >= newest.CreatedAt))
            {
                newest = new TelegramBackupRef(fileId, msgId, chatId, fn, fileSize, "", createdAt);
            }
        }

        return newest is not null
            ? Result<TelegramBackupRef>.Success(newest)
            : Result<TelegramBackupRef>.Failure(ErrorKind.NotFound, "No encrypted CloudVault backup (.cvbk) found in recent bot updates.");
    }

    private async Task<Result<string>> ResolveRemoteFilePathAsync(ResolvedBotConfig cfg, string fileId, CancellationToken ct)
    {
        var url = $"{cfg.EndpointUrl}/bot{cfg.BotToken}/getFile?file_id={Uri.EscapeDataString(fileId)}";
        using var resp = await _http.GetAsync(url, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            var hint = (int)resp.StatusCode == 404
                ? " (check that the Bot Token field is empty to use your saved token, or that the backup message was not deleted in Telegram)."
                : ".";
            return Result<string>.Failure(ErrorKind.Network, $"Telegram getFile failed (HTTP {(int)resp.StatusCode}){hint}");
        }

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
            return Result<string>.Failure(ErrorKind.NotFound, TryGetDescription(doc.RootElement) ?? "Backup file unavailable.");

        var filePath = doc.RootElement.GetProperty("result").GetProperty("file_path").GetString();
        return string.IsNullOrWhiteSpace(filePath)
            ? Result<string>.Failure(ErrorKind.NotFound, "Telegram did not return a download path.")
            : Result<string>.Success(filePath);
    }

    private async Task SaveLatestBackupRefAsync(TelegramBackupRef backupRef, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(backupRef);
        var protectedJson = _protector.ProtectString(json);
        await using var db = _dbFactory.CreateDbContext();
        var existing = await db.Preferences.FirstOrDefaultAsync(p => p.Key == LatestBackupPreferenceKey, ct);
        if (existing is null)
        {
            db.Preferences.Add(new AppPreferenceEntity
            {
                Key = LatestBackupPreferenceKey,
                JsonValue = protectedJson,
                UpdatedAt = DateTimeOffset.UtcNow
            });
        }
        else
        {
            existing.JsonValue = protectedJson;
            existing.UpdatedAt = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task<TelegramBackupRef?> LoadLatestBackupRefAsync(CancellationToken ct)
    {
        try
        {
            await using var db = _dbFactory.CreateDbContext();
            var existing = await db.Preferences.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Key == LatestBackupPreferenceKey, ct);
            if (existing is null || string.IsNullOrWhiteSpace(existing.JsonValue)) return null;

            var json = _protector.UnprotectString(existing.JsonValue);
            if (string.IsNullOrWhiteSpace(json)) return null;
            return JsonSerializer.Deserialize<TelegramBackupRef>(json);
        }
        catch
        {
            return null;
        }
    }

    private static bool TryExtractChat(JsonElement update, string propName, out DiscoveredChatTarget target, out bool isStart)
    {
        target = default!;
        isStart = false;
        if (!update.TryGetProperty(propName, out var container) || !container.TryGetProperty("chat", out var chat))
            return false;

        if (!chat.TryGetProperty("id", out var idEl)) return false;
        var chatId = idEl.GetRawText();
        var type = chat.TryGetProperty("type", out var tEl) ? tEl.GetString() ?? "chat" : "chat";

        string title;
        if (chat.TryGetProperty("title", out var titleEl) && !string.IsNullOrWhiteSpace(titleEl.GetString()))
        {
            title = titleEl.GetString()!;
        }
        else
        {
            var first = chat.TryGetProperty("first_name", out var fn) ? fn.GetString() : "";
            var last = chat.TryGetProperty("last_name", out var ln) ? ln.GetString() : "";
            var username = chat.TryGetProperty("username", out var un) ? un.GetString() : "";
            title = $"{first} {last}".Trim();
            if (!string.IsNullOrWhiteSpace(username))
                title = string.IsNullOrWhiteSpace(title) ? $"@{username}" : $"{title} (@{username})";
        }

        DateTimeOffset? lastSeen = container.TryGetProperty("date", out var dt) && dt.TryGetInt64(out var unix)
            ? DateTimeOffset.FromUnixTimeSeconds(unix) : null;

        if (container.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
        {
            var msgText = txt.GetString() ?? "";
            isStart = msgText.StartsWith("/start", StringComparison.OrdinalIgnoreCase);
        }

        target = new DiscoveredChatTarget(chatId, title, type, lastSeen);
        return true;
    }

    private static string? TryGetDescription(JsonElement root) => TelegramBotSupport.TryGetDescription(root);

    private static void SafeDelete(string path) => TelegramBotSupport.SafeDeleteFile(path);
}
