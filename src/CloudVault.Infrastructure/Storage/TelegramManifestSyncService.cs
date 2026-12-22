namespace CloudVault.Infrastructure.Storage;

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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// Zero-backend multi-device synchronization engine:
/// - Default security: Shamir's Secret Sharing 2-of-3 over GF(2^8) (Share A pinned in bot channel,
///   Share B protected by DPAPI on device, Share C given to user as off-device backup code).
/// - Optional convenience toggle: Bot-Anchored Key Wrap ("CVAW01") allowing recovery with Bot Token + Chat ID alone.
/// - Compact pinned Merkle Manifest ("CVMAN01") compressed with GZip and merged with Hybrid Logical Clock (HLC)
///   + LWW-Element-Set CRDT. Lists ALL remote files immediately with ZERO blob downloads (lazy hydration).
/// - Tracks synced devices and supports remote device revocation ("IsRevoked").
/// </summary>
public sealed class TelegramManifestSyncService : IVaultSyncService
{
    public const string ShamirShareBPrefKey = "shamir_share_b_v1";
    public const string ShamirShareAPrefKey = "shamir_share_a_v1";
    public const string BotAnchorPrefKey = "sync_bot_anchor_enabled_v1";
    public const string LastMerklePrefKey = "sync_last_merkle_root_v1";
    public const string LastSyncedAtPrefKey = "sync_last_synced_at_v1";
    public const string SyncedDevicesPrefKey = "sync_devices_registry_v1";
    public const string HlcStatePrefKey = "sync_hlc_state_v1";

    private sealed record ManifestEnvelope(
        string Format,
        string MerkleRoot,
        long UpdatedAtMs,
        string OriginDeviceId,
        string? ShareA,
        string? BotAnchoredMasterKey,
        string EncryptedPayloadBase64);

    private sealed record ManifestFileEntry(
        Guid Id,
        string Name,
        string FolderPath,
        long SizeBytes,
        string MimeType,
        string Sha256Hash,
        bool IsEncrypted,
        string RawRefJson,
        long HlcMs,
        int HlcLogical,
        string HlcDeviceId,
        bool IsDeleted,
        bool IsFavorite);

    private sealed record ManifestPayload(
        int Version,
        List<ManifestFileEntry> Files,
        List<SyncedDeviceRecord> Devices);

    private sealed record BotConfig(string EndpointUrl, string BotToken, string ChatId);

    private readonly HttpClient _http;
    private readonly ICloudVaultDbContextFactory _dbFactory;
    private readonly ISecretProtector _protector;
    private readonly LocalMasterKeyProvider _keyProvider;
    private readonly IDevicePresenceService _devicePresence;
    private readonly LocalPaths _paths;
    private readonly TransferHistoryRepository? _historyRepo;
    private readonly ILogger<TelegramManifestSyncService>? _logger;
    private readonly SemaphoreSlim _syncGate = new(1, 1);

    public TelegramManifestSyncService(
        HttpClient http,
        ICloudVaultDbContextFactory dbFactory,
        ISecretProtector protector,
        LocalMasterKeyProvider keyProvider,
        IDevicePresenceService devicePresence,
        LocalPaths paths,
        TransferHistoryRepository? historyRepo = null,
        ILogger<TelegramManifestSyncService>? logger = null)
    {
        _http = http;
        _dbFactory = dbFactory;
        _protector = protector;
        _keyProvider = keyProvider;
        _devicePresence = devicePresence;
        _paths = paths;
        _historyRepo = historyRepo;
        _logger = logger;
    }

    public async Task<SyncStatusSummary> GetStatusAsync(CancellationToken ct = default)
    {
        var dev = _devicePresence.GetCurrentDeviceIdentity();
        var botAnchor = await ReadBoolPrefAsync(BotAnchorPrefKey, defaultValue: false, ct);
        var hasShareB = !string.IsNullOrWhiteSpace(await ReadPrefAsync(ShamirShareBPrefKey, ct));
        var lastRoot = await ReadPrefAsync(LastMerklePrefKey, ct);
        var lastSyncRaw = await ReadPrefAsync(LastSyncedAtPrefKey, ct);
        DateTimeOffset? lastSync = DateTimeOffset.TryParse(lastSyncRaw, out var dt) ? dt : null;
        var devices = await GetSyncedDevicesAsync(ct);
        var selfRevoked = devices.Any(d => d.DeviceId == dev.DeviceId && d.IsRevoked);

        int activeFiles = 0;
        try
        {
            await using var db = _dbFactory.CreateDbContext();
            activeFiles = await db.Files.AsNoTracking().CountAsync(f => f.Status == "active", ct);
        }
        catch { }

        return new SyncStatusSummary(
            botAnchor,
            hasShareB,
            dev.DeviceId,
            lastRoot,
            lastSync,
            activeFiles,
            0,
            selfRevoked);
    }

    public async Task<Result<(string ShareAEncoded, string ShareCEncoded)>> SetupOrRotateShamirSharesAsync(CancellationToken ct = default)
    {
        var masterKey = _keyProvider.GetOrCreateMasterKey();
        var shares = ShamirSecretSharing.Split(masterKey, threshold: 2, totalShares: 3);

        var shareA = ShamirSecretSharing.EncodeShare(shares[0]);
        var shareB = ShamirSecretSharing.EncodeShare(shares[1]);
        var shareC = ShamirSecretSharing.EncodeShare(shares[2]);

        // Store Share B protected by Windows DPAPI on this device; cache Share A to embed in pinned manifest.
        await SaveProtectedPrefAsync(ShamirShareBPrefKey, shareB, ct);
        await SaveProtectedPrefAsync(ShamirShareAPrefKey, shareA, ct);

        // Push updated manifest containing Share A (reveals zero bits without Share B or Share C).
        await PushManifestAsync(ct);

        _logger?.LogInformation("Generated and stored Shamir 2-of-3 master key shares.");
        return Result<(string, string)>.Success((shareA, shareC));
    }

    public async Task<Result> SetBotAnchorConvenienceModeAsync(bool enabled, CancellationToken ct = default)
    {
        await SavePrefAsync(BotAnchorPrefKey, enabled ? "true" : "false", ct);
        await PushManifestAsync(ct);
        _logger?.LogInformation("Updated bot-anchored convenience mode (enabled={Enabled}).", enabled);
        return Result.Success();
    }

    public async Task<Result<byte[]>> RecoverMasterKeyFromShamirAsync(
        string shareAOrC,
        string? optionalSecondShare = null,
        CancellationToken ct = default)
    {
        var decoded = new List<ShamirSecretSharing.ShamirShare>();

        if (ShamirSecretSharing.TryDecodeShare(shareAOrC, out var first))
            decoded.Add(first);

        if (!string.IsNullOrWhiteSpace(optionalSecondShare) && ShamirSecretSharing.TryDecodeShare(optionalSecondShare, out var second))
            decoded.Add(second);

        if (decoded.Count < 2)
        {
            var localB = await ReadProtectedPrefAsync(ShamirShareBPrefKey, ct);
            if (ShamirSecretSharing.TryDecodeShare(localB, out var shareB) && decoded.All(d => d.Index != shareB.Index))
                decoded.Add(shareB);
        }

        if (decoded.Count < 2)
        {
            var localA = await ReadProtectedPrefAsync(ShamirShareAPrefKey, ct);
            if (ShamirSecretSharing.TryDecodeShare(localA, out var shareA) && decoded.All(d => d.Index != shareA.Index))
                decoded.Add(shareA);
        }

        if (decoded.Count < 2)
        {
            return Result<byte[]>.Failure(ErrorKind.Validation, "At least 2 valid Shamir shares are required to recover the master key.");
        }

        try
        {
            var recovered = ShamirSecretSharing.Combine(decoded.Take(2).ToArray());
            if (recovered.Length != 32)
                return Result<byte[]>.Failure(ErrorKind.Integrity, "Recovered key length is invalid.");

            _keyProvider.ReplaceMasterKey(recovered, _paths.BackupDirectory);
            return Result<byte[]>.Success(recovered);
        }
        catch (Exception ex)
        {
            return Result<byte[]>.Failure(ErrorKind.Integrity, $"Could not reconstruct master key: {ex.Message}");
        }
    }

    public async Task<Result<string>> PushManifestAsync(CancellationToken ct = default)
    {
        var cfgRes = await ResolveBotConfigAsync(ct);
        if (!cfgRes.IsSuccess) return Result<string>.Failure(cfgRes.Error!.Kind, cfgRes.Error.Message);
        var cfg = cfgRes.Value!;

        await _syncGate.WaitAsync(ct);
        try
        {
            var hlc = await TickHlcAsync(ct);
            var devices = await UpsertCurrentDeviceAsync("active_sync", isRevoked: false, ct);
            var files = await BuildManifestFileListAsync(hlc, ct);
            var payload = new ManifestPayload(1, files, devices);

            var payloadJson = JsonSerializer.SerializeToUtf8Bytes(payload);
            var merkleRoot = ComputeMerkleRoot(files, devices);

            // Compress with GZip before AES-256-GCM encryption -> tiny manifest (~5-30 KB for hundreds of files!)
            byte[] compressed;
            using (var ms = new MemoryStream())
            {
                await using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                {
                    await gz.WriteAsync(payloadJson, ct);
                }
                compressed = ms.ToArray();
            }

            var masterKey = _keyProvider.GetOrCreateMasterKey();
            byte[] encryptedPayload;
            using (var plainMs = new MemoryStream(compressed))
            using (var cipherMs = new MemoryStream())
            {
                await FileEncryption.EncryptStreamAsync(plainMs, cipherMs, compressed.Length, masterKey, 0, null, ct);
                encryptedPayload = cipherMs.ToArray();
            }

            var shareA = await ReadProtectedPrefAsync(ShamirShareAPrefKey, ct);
            var botAnchorOn = await ReadBoolPrefAsync(BotAnchorPrefKey, defaultValue: false, ct);
            string? wrappedAnchor = botAnchorOn
                ? ShamirSecretSharing.WrapMasterKeyWithAnchor(masterKey, cfg.BotToken, cfg.ChatId)
                : null;

            var envelope = new ManifestEnvelope(
                "CVMAN01",
                merkleRoot,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                hlc.DeviceId,
                shareA,
                wrappedAnchor,
                Convert.ToBase64String(encryptedPayload));

            var envelopeBytes = JsonSerializer.SerializeToUtf8Bytes(envelope);

            // Upload compact manifest document to bot channel and pin it (silent — no notification spam).
            var sendUrl = $"{cfg.EndpointUrl}/bot{cfg.BotToken}/sendDocument";
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(cfg.ChatId), "chat_id");
            form.Add(new StringContent("true"), "disable_notification");
            form.Add(new StringContent($"CloudVault Sync Manifest (CVMAN01) · {files.Count} files · {merkleRoot[..10]}"), "caption");
            var content = new ByteArrayContent(envelopeBytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(content, "document", "cv_manifest.cvmn");

            using var resp = await _http.PostAsync(sendUrl, form, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return Result<string>.Failure(ErrorKind.Network, $"Manifest upload failed (HTTP {(int)resp.StatusCode}).");

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
                return Result<string>.Failure(ErrorKind.Storage, "Bot API rejected manifest upload.");

            var messageId = doc.RootElement.GetProperty("result").GetProperty("message_id").GetInt64();

            // Pin manifest message silently so any second device finds it in 1 single getChat call!
            var pinSucceeded = false;
            string? pinError = null;
            try
            {
                var pinUrl = $"{cfg.EndpointUrl}/bot{cfg.BotToken}/pinChatMessage";
                using var pinContent = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["chat_id"] = cfg.ChatId,
                    ["message_id"] = messageId.ToString(),
                    ["disable_notification"] = "true"
                });
                using var pinResp = await _http.PostAsync(pinUrl, pinContent, ct);
                pinSucceeded = pinResp.IsSuccessStatusCode;
                if (!pinSucceeded)
                {
                    pinError = $"HTTP {(int)pinResp.StatusCode}";
                }
            }
            catch (Exception ex)
            {
                pinError = ex.GetType().Name;
            }

            await SavePrefAsync(LastMerklePrefKey, merkleRoot, ct);
            await SavePrefAsync(LastSyncedAtPrefKey, DateTimeOffset.UtcNow.ToString("O"), ct);
            if (!pinSucceeded)
            {
                _logger?.LogWarning("CVMAN01 uploaded (msg {MsgId}) but pinChatMessage failed ({Reason}).", messageId, pinError);
                return Result<string>.Failure(ErrorKind.Storage, $"Manifest uploaded, but Telegram could not pin it ({pinError}). Grant 'Pin Messages' permission to your bot.");
            }
            _logger?.LogInformation("Pushed & pinned CVMAN01 manifest ({Files} files, {Bytes} bytes).", files.Count, envelopeBytes.Length);
            return Result<string>.Success(merkleRoot);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("PushManifestAsync failed ({ErrorType}).", ex.GetType().Name);
            return Result<string>.Failure(ErrorKind.Network, "Could not push sync manifest.");
        }
        finally
        {
            _syncGate.Release();
        }
    }

    public async Task<Result<SyncPullResult>> PullAndMergeManifestAsync(Guid ownerUserId, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Result<SyncPullResult>.Failure(ErrorKind.Cancelled, "Manifest sync cancelled.");

        Result<BotConfig> cfgRes;
        try
        {
            cfgRes = await ResolveBotConfigAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return Result<SyncPullResult>.Failure(ErrorKind.Cancelled, "Manifest sync cancelled.");
        }
        if (!cfgRes.IsSuccess) return Result<SyncPullResult>.Failure(cfgRes.Error!.Kind, cfgRes.Error.Message);
        var cfg = cfgRes.Value!;

        try
        {
            await _syncGate.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return Result<SyncPullResult>.Failure(ErrorKind.Cancelled, "Manifest sync cancelled.");
        }
        try
        {
            // 1. Fetch pinned message via single getChat call (zero scanning!)
            var getChatUrl = $"{cfg.EndpointUrl}/bot{cfg.BotToken}/getChat?chat_id={Uri.EscapeDataString(cfg.ChatId)}";
            using var chatResp = await _http.GetAsync(getChatUrl, ct);
            if (!chatResp.IsSuccessStatusCode)
                return Result<SyncPullResult>.Failure(ErrorKind.Network, $"getChat failed (HTTP {(int)chatResp.StatusCode}).");

            var chatBody = await chatResp.Content.ReadAsStringAsync(ct);
            using var chatDoc = JsonDocument.Parse(chatBody);
            if (!chatDoc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
                return Result<SyncPullResult>.Failure(ErrorKind.Storage, "Bot API rejected getChat.");

            var resultEl = chatDoc.RootElement.GetProperty("result");
            if (!resultEl.TryGetProperty("pinned_message", out var pinned)
                || !pinned.TryGetProperty("document", out var docEl)
                || !docEl.TryGetProperty("file_id", out var fidEl))
            {
                return Result<SyncPullResult>.Failure(ErrorKind.NotFound, "No pinned CVMAN01 sync manifest found in bot channel.");
            }

            var fileName = docEl.TryGetProperty("file_name", out var fnEl) ? fnEl.GetString() ?? "" : "";
            if (!fileName.EndsWith(".cvmn", StringComparison.OrdinalIgnoreCase))
            {
                return Result<SyncPullResult>.Failure(ErrorKind.NotFound, "Pinned document is not a CloudVault manifest (.cvmn).");
            }

            var fileId = fidEl.GetString()!;
            var dlRes = await DownloadRawBytesAsync(cfg, fileId, ct);
            if (!dlRes.IsSuccess || dlRes.Value is null)
                return Result<SyncPullResult>.Failure(dlRes.Error!.Kind, dlRes.Error.Message);

            var envelope = JsonSerializer.Deserialize<ManifestEnvelope>(dlRes.Value);
            if (envelope is null || envelope.Format != "CVMAN01")
                return Result<SyncPullResult>.Failure(ErrorKind.Integrity, "Invalid CVMAN01 manifest format.");

            // Cache Share A locally if present (safe alone — reveals zero bits without B or C).
            if (!string.IsNullOrWhiteSpace(envelope.ShareA))
                await SaveProtectedPrefAsync(ShamirShareAPrefKey, envelope.ShareA, ct);

            // Fast Merkle Root short-circuit: ONLY skip when local DB actually has files!
            // (If cloudvault.db was wiped/reset to 0 files, NEVER skip recovery!)
            int localActiveCount;
            await using (var cntDb = _dbFactory.CreateDbContext())
            {
                localActiveCount = await cntDb.Files.AsNoTracking().CountAsync(f => f.Status == "active", ct);
            }
            var localRoot = await ReadPrefAsync(LastMerklePrefKey, ct);
            if (localActiveCount > 0 && string.Equals(localRoot, envelope.MerkleRoot, StringComparison.OrdinalIgnoreCase))
            {
                var currentDevs = await GetSyncedDevicesAsync(ct);
                var selfId = _devicePresence.GetCurrentDeviceIdentity().DeviceId;
                return Result<SyncPullResult>.Success(new SyncPullResult(
                    0, 0, 0, envelope.MerkleRoot, currentDevs.Any(d => d.DeviceId == selfId && d.IsRevoked), currentDevs));
            }

            // Obtain master.key WITHOUT silently generating a bogus new key file!
            byte[]? masterKey;
            try
            {
                masterKey = _keyProvider.TryLoadExistingMasterKey();
            }
            catch (CryptographicException)
            {
                masterKey = null;
            }

            if (masterKey is null)
            {
                if (!string.IsNullOrWhiteSpace(envelope.BotAnchoredMasterKey))
                {
                    masterKey = ShamirSecretSharing.UnwrapMasterKeyWithAnchor(envelope.BotAnchoredMasterKey, cfg.BotToken, cfg.ChatId);
                    _keyProvider.ReplaceMasterKey(masterKey, _paths.BackupDirectory);
                }
                else
                {
                    return Result<SyncPullResult>.Failure(ErrorKind.Integrity, "Decryption key is missing on this device. Recover using Shamir 2-of-3 shares or restore master.key.bin.");
                }
            }

            // Decrypt AES-256-GCM payload (fallback to Bot-Anchored wrap if local key differs on fresh device!)
            byte[] compressed;
            try
            {
                compressed = await DecryptPayloadAsync(envelope.EncryptedPayloadBase64, masterKey, ct);
            }
            catch (CryptographicException) when (!string.IsNullOrWhiteSpace(envelope.BotAnchoredMasterKey))
            {
                masterKey = ShamirSecretSharing.UnwrapMasterKeyWithAnchor(envelope.BotAnchoredMasterKey, cfg.BotToken, cfg.ChatId);
                _keyProvider.ReplaceMasterKey(masterKey, _paths.BackupDirectory);
                compressed = await DecryptPayloadAsync(envelope.EncryptedPayloadBase64, masterKey, ct);
            }

            byte[] payloadJson;
            using (var ms = new MemoryStream(compressed))
            await using (var gz = new GZipStream(ms, CompressionMode.Decompress))
            using (var outMs = new MemoryStream())
            {
                await gz.CopyToAsync(outMs, ct);
                payloadJson = outMs.ToArray();
            }

            var payload = JsonSerializer.Deserialize<ManifestPayload>(payloadJson)
                ?? throw new CryptographicException("Corrupted manifest payload.");

            if (payload.Version != 1)
            {
                return Result<SyncPullResult>.Failure(ErrorKind.Integrity, $"Unsupported manifest schema version ({payload.Version}). Please update CloudVault.");
            }

            // Merge metadata ONLY (O(N), transactional, deduplicated, ZERO blob downloads!)
            var (upserted, deleted, newFiles) = await MergeFilesCrdtAsync(ownerUserId, payload.Files, ct);
            var mergedDevices = await MergeDevicesAsync(payload.Devices, ct);
            var localDevId = _devicePresence.GetCurrentDeviceIdentity().DeviceId;
            var isRevoked = mergedDevices.Any(d => d.DeviceId == localDevId && d.IsRevoked);

            await SavePrefAsync(LastMerklePrefKey, envelope.MerkleRoot, ct);
            await SavePrefAsync(LastSyncedAtPrefKey, DateTimeOffset.UtcNow.ToString("O"), ct);

            return Result<SyncPullResult>.Success(new SyncPullResult(upserted, deleted, newFiles, envelope.MerkleRoot, isRevoked, mergedDevices));
        }
        catch (OperationCanceledException)
        {
            return Result<SyncPullResult>.Failure(ErrorKind.Cancelled, "Manifest sync cancelled.");
        }
        catch (JsonException)
        {
            return Result<SyncPullResult>.Failure(ErrorKind.Integrity, "Invalid or corrupted CVMAN01 manifest JSON.");
        }
        catch (CryptographicException)
        {
            return Result<SyncPullResult>.Failure(ErrorKind.Integrity, "Manifest decryption failed — master key does not match.");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("PullAndMergeManifestAsync failed ({ErrorType}).", ex.GetType().Name);
            return Result<SyncPullResult>.Failure(ErrorKind.Network, "Could not sync manifest from bot channel.");
        }
        finally
        {
            _syncGate.Release();
        }
    }

    public async Task<Result> RevokeRemoteDeviceAsync(string targetDeviceId, CancellationToken ct = default)
        => await SetDeviceTrustStateAsync(targetDeviceId, "denied", ct);

    public async Task<Result> SetDeviceTrustStateAsync(string targetDeviceId, string trustState, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(targetDeviceId))
            return Result.Failure(ErrorKind.Validation, "Device ID is required.");

        var normalized = (trustState ?? "denied").Trim().ToLowerInvariant();
        if (normalized is not ("approved" or "pending" or "denied" or "blocked"))
            return Result.Failure(ErrorKind.Validation, "Invalid device trust state.");

        var devices = (await GetSyncedDevicesAsync(ct)).ToList();
        var idx = devices.FindIndex(d => d.DeviceId == targetDeviceId);
        if (idx < 0) return Result.Failure(ErrorKind.NotFound, "Device not found in registry.");

        var isTrusted = normalized == "approved";
        var isRevoked = normalized is "denied" or "blocked";
        devices[idx] = devices[idx] with
        {
            TrustState = normalized,
            IsTrusted = isTrusted,
            IsRevoked = isRevoked,
            LastSeenAt = DateTimeOffset.UtcNow
        };
        await SavePrefAsync(SyncedDevicesPrefKey, JsonSerializer.Serialize(devices), ct);
        await PushManifestAsync(ct);
        return Result.Success();
    }

    public async Task<Result<int>> ProcessBotDeviceApprovalCallbacksAsync(CancellationToken ct = default)
    {
        var cfgRes = await ResolveBotConfigAsync(ct);
        if (!cfgRes.IsSuccess) return Result<int>.Failure(cfgRes.Error!.Kind, cfgRes.Error.Message);
        var cfg = cfgRes.Value!;

        try
        {
            var allowed = Uri.EscapeDataString("[\"callback_query\"]");
            var url = $"{cfg.EndpointUrl}/bot{cfg.BotToken}/getUpdates?timeout=1&allowed_updates={allowed}";
            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
                return Result<int>.Failure(ErrorKind.Network, $"getUpdates failed (HTTP {(int)resp.StatusCode}).");

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean()
                || !doc.RootElement.TryGetProperty("result", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return Result<int>.Success(0);
            }

            int processed = 0;
            foreach (var update in arr.EnumerateArray())
            {
                if (!update.TryGetProperty("callback_query", out var cq)) continue;
                var cqId = cq.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                var data = cq.TryGetProperty("data", out var dataEl) ? dataEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(data) || !data.StartsWith("cvdev:", StringComparison.Ordinal)) continue;

                var parts = data.Split(':', 3);
                if (parts.Length != 3) continue;
                var action = parts[1].ToLowerInvariant();
                var targetDeviceId = parts[2];

                var state = action switch
                {
                    "approve" => "approved",
                    "block" => "blocked",
                    _ => "denied"
                };

                var apply = await SetDeviceTrustStateAsync(targetDeviceId, state, ct);
                if (apply.IsSuccess) processed++;

                if (!string.IsNullOrWhiteSpace(cqId))
                {
                    try
                    {
                        var ackUrl = $"{cfg.EndpointUrl}/bot{cfg.BotToken}/answerCallbackQuery";
                        using var ackContent = new FormUrlEncodedContent(new Dictionary<string, string>
                        {
                            ["callback_query_id"] = cqId,
                            ["text"] = $"Device {targetDeviceId}: {state.ToUpperInvariant()}"
                        });
                        using var _ = await _http.PostAsync(ackUrl, ackContent, ct);
                    }
                    catch { }
                }
            }

            return Result<int>.Success(processed);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("ProcessBotDeviceApprovalCallbacksAsync failed ({ErrorType}).", ex.GetType().Name);
            return Result<int>.Failure(ErrorKind.Network, "Could not process bot approval callbacks.");
        }
    }

    public async Task<IReadOnlyList<SyncedDeviceRecord>> GetSyncedDevicesAsync(CancellationToken ct = default)
    {
        var json = await ReadPrefAsync(SyncedDevicesPrefKey, ct);
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<SyncedDeviceRecord>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private async Task<(int Upserted, int Deleted, int NewFiles)> MergeFilesCrdtAsync(
        Guid ownerUserId,
        List<ManifestFileEntry> remoteFiles,
        CancellationToken ct)
    {
        if (remoteFiles.Count == 0) return (0, 0, 0);

        // 1. Pre-deduplicate remote entries deterministically using LWW (HlcMs, HlcLogical, HlcDeviceId).
        var deduped = new Dictionary<Guid, ManifestFileEntry>(remoteFiles.Count);
        foreach (var entry in remoteFiles)
        {
            ct.ThrowIfCancellationRequested();
            if (!deduped.TryGetValue(entry.Id, out var existing))
            {
                deduped[entry.Id] = entry;
            }
            else
            {
                var incomingHlc = new HybridLogicalClock(entry.HlcMs, entry.HlcLogical, entry.HlcDeviceId ?? "");
                var existingHlc = new HybridLogicalClock(existing.HlcMs, existing.HlcLogical, existing.HlcDeviceId ?? "");
                if (incomingHlc.CompareTo(existingHlc) > 0)
                    deduped[entry.Id] = entry;
            }
        }

        int upserted = 0, deleted = 0, newFiles = 0;
        var nowUtc = DateTimeOffset.UtcNow;

        await using var db = _dbFactory.CreateDbContext();
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        try
        {
            // 2. Bulk pre-load existing state into O(1) Dictionaries/HashSets (4 queries total — ZERO N+1!)
            var localFiles = await db.Files.ToDictionaryAsync(f => f.Id, ct);
            var physByHash = await db.PhysicalObjects
                .Where(p => p.ProviderKey == StorageProviderKeys.RemoteRelay)
                .ToDictionaryAsync(p => p.Sha256Hash, StringComparer.OrdinalIgnoreCase, ct);
            var folderPaths = (await db.Folders
                .AsNoTracking()
                .Where(f => f.OwnerId == ownerUserId)
                .Select(f => f.Path)
                .ToListAsync(ct))
                .ToHashSet(StringComparer.Ordinal);
            var existingHistIds = (await db.TransferHistory
                .AsNoTracking()
                .Select(t => t.Id)
                .ToListAsync(ct))
                .ToHashSet();

            // Guarantee root "/" folder exists
            if (folderPaths.Add("/"))
            {
                db.Folders.Add(new FolderEntryEntity
                {
                    Id = Guid.NewGuid(),
                    OwnerId = ownerUserId,
                    Path = "/",
                    Name = "Home",
                    ParentPath = "/",
                    CreatedAt = nowUtc
                });
            }

            foreach (var rf in deduped.Values)
            {
                ct.ThrowIfCancellationRequested();
                var normFolder = FileCatalogService.NormalizeFolderPath(rf.FolderPath);
                var entryTime = DateTimeOffset.FromUnixTimeMilliseconds(rf.HlcMs);

                if (!localFiles.TryGetValue(rf.Id, out var local))
                {
                    if (rf.IsDeleted) continue; // Tombstone — never resurrect

                    if (!physByHash.TryGetValue(rf.Sha256Hash, out var phys))
                    {
                        phys = new PhysicalStorageObjectEntity
                        {
                            Id = Guid.NewGuid(),
                            ProviderKey = StorageProviderKeys.RemoteRelay,
                            Sha256Hash = rf.Sha256Hash,
                            LogicalSizeBytes = rf.SizeBytes,
                            StoredSizeBytes = rf.SizeBytes,
                            IsEncrypted = rf.IsEncrypted,
                            ProtectedRefJson = _protector.ProtectString(rf.RawRefJson),
                            ReferenceCount = 1,
                            Status = "active",
                            CreatedAt = entryTime,
                            UpdatedAt = nowUtc
                        };
                        db.PhysicalObjects.Add(phys);
                        physByHash[rf.Sha256Hash] = phys;
                    }
                    else
                    {
                        phys.ReferenceCount++;
                        db.Entry(phys).Property(p => p.ReferenceCount).IsModified = true;
                    }

                    var newFile = new FileEntryEntity
                    {
                        Id = rf.Id,
                        OwnerId = ownerUserId,
                        Name = rf.Name,
                        FolderPath = normFolder,
                        SizeBytes = rf.SizeBytes,
                        MimeType = rf.MimeType,
                        Sha256Hash = rf.Sha256Hash,
                        Status = "active",
                        Version = 1,
                        IsFavorite = rf.IsFavorite,
                        CreatedAt = entryTime,
                        UpdatedAt = entryTime
                    };
                    db.Files.Add(newFile);
                    localFiles[rf.Id] = newFile;

                    db.FileObjectReferences.Add(new FileObjectReferenceEntity
                    {
                        Id = Guid.NewGuid(),
                        FileEntryId = rf.Id,
                        PhysicalStorageObjectId = phys.Id,
                        OwnerId = ownerUserId,
                        CreatedAt = nowUtc
                    });

                    // Ensure full parent folder hierarchy in O(depth) using HashSet
                    if (normFolder != "/")
                    {
                        var parts = normFolder.Split('/', StringSplitOptions.RemoveEmptyEntries);
                        var current = "";
                        var parent = "/";
                        foreach (var part in parts)
                        {
                            current += "/" + part;
                            if (folderPaths.Add(current))
                            {
                                db.Folders.Add(new FolderEntryEntity
                                {
                                    Id = Guid.NewGuid(),
                                    OwnerId = ownerUserId,
                                    Path = current,
                                    Name = part,
                                    ParentPath = parent,
                                    CreatedAt = entryTime
                                });
                            }
                            parent = current;
                        }
                    }

                    // Restore idempotent completed upload history record for Uploads & Transfer History
                    if (existingHistIds.Add(rf.Id))
                    {
                        db.TransferHistory.Add(new TransferHistoryEntity
                        {
                            Id = rf.Id,
                            UserId = ownerUserId,
                            Direction = "upload",
                            FileName = rf.Name,
                            FolderPath = normFolder,
                            ProviderKey = StorageProviderKeys.RemoteRelay,
                            TotalBytes = rf.SizeBytes,
                            TransferredBytes = rf.SizeBytes,
                            Status = "completed",
                            FileCategory = FileCategoryClassifier.Classify(rf.Name),
                            StartedAtMs = rf.HlcMs,
                            StartedAt = entryTime,
                            CompletedAt = entryTime
                        });
                    }

                    upserted++;
                    newFiles++;
                }
                else
                {
                    var localMs = local.UpdatedAt.ToUnixTimeMilliseconds();
                    if (rf.HlcMs > localMs)
                    {
                        if (rf.IsDeleted)
                        {
                            local.Status = "trashed";
                            local.DeletedAt = entryTime;
                            deleted++;
                        }
                        else
                        {
                            local.Name = rf.Name;
                            local.FolderPath = normFolder;
                            local.IsFavorite = rf.IsFavorite;
                            local.Status = "active";
                            upserted++;
                        }
                        local.UpdatedAt = entryTime;
                        db.Entry(local).State = EntityState.Modified;
                    }
                }
            }

            if (upserted > 0 || deleted > 0)
            {
                await db.SaveChangesAsync(ct);
                _historyRepo?.InvalidateCountCache();
            }

            await tx.CommitAsync(ct);
            return (upserted, deleted, newFiles);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<List<SyncedDeviceRecord>> UpsertCurrentDeviceAsync(string authMethod, bool isRevoked, CancellationToken ct)
    {
        var dev = await _devicePresence.GetCurrentDeviceIdentityWithGeoAsync(ct);
        var list = (await GetSyncedDevicesAsync(ct)).ToList();
        var idx = list.FindIndex(d => d.DeviceId == dev.DeviceId);
        var now = DateTimeOffset.UtcNow;

        if (idx < 0)
        {
            // First device is automatically approved owner; additional devices keep explicit approval state.
            var trustState = isRevoked ? "denied" : "approved";
            list.Add(new SyncedDeviceRecord(
                dev.DeviceId, dev.MachineName, dev.OsUser, dev.LocalIp, dev.PublicKeyFingerprint,
                now, now, authMethod, IsTrusted: !isRevoked, IsRevoked: isRevoked,
                PublicIp: dev.PublicIp, Country: dev.Country, City: dev.City, TrustState: trustState));
        }
        else
        {
            list[idx] = list[idx] with
            {
                MachineName = dev.MachineName,
                OsUser = dev.OsUser,
                LocalIp = dev.LocalIp,
                PublicIp = dev.PublicIp != "—" ? dev.PublicIp : list[idx].PublicIp,
                Country = dev.Country != "—" ? dev.Country : list[idx].Country,
                City = dev.City != "—" ? dev.City : list[idx].City,
                LastSeenAt = now,
                LastAuthMethod = authMethod
            };
        }

        await SavePrefAsync(SyncedDevicesPrefKey, JsonSerializer.Serialize(list), ct);
        return list;
    }

    private async Task<List<SyncedDeviceRecord>> MergeDevicesAsync(List<SyncedDeviceRecord> remote, CancellationToken ct)
    {
        var map = (await GetSyncedDevicesAsync(ct)).ToDictionary(d => d.DeviceId, StringComparer.Ordinal);
        foreach (var rd in remote)
        {
            if (!map.TryGetValue(rd.DeviceId, out var existing))
            {
                map[rd.DeviceId] = rd;
            }
            else
            {
                // Security precedence: "blocked" always wins; otherwise newest timestamp wins.
                var newest = rd.LastSeenAt >= existing.LastSeenAt ? rd : existing;
                var state = (existing.EffectiveTrustState == "blocked" || rd.EffectiveTrustState == "blocked")
                    ? "blocked"
                    : newest.EffectiveTrustState;
                var isRevoked = state is "denied" or "blocked";
                map[rd.DeviceId] = newest with
                {
                    TrustState = state,
                    IsRevoked = isRevoked,
                    IsTrusted = state == "approved"
                };
            }
        }
        var merged = map.Values.OrderByDescending(d => d.LastSeenAt).ToList();
        await SavePrefAsync(SyncedDevicesPrefKey, JsonSerializer.Serialize(merged), ct);
        return merged;
    }

    private async Task<List<ManifestFileEntry>> BuildManifestFileListAsync(HybridLogicalClock hlc, CancellationToken ct)
    {
        await using var db = _dbFactory.CreateDbContext();
        var files = await db.Files.AsNoTracking().ToListAsync(ct);
        var refs = await db.FileObjectReferences.AsNoTracking().ToDictionaryAsync(r => r.FileEntryId, r => r.PhysicalStorageObjectId, ct);
        var physMap = await db.PhysicalObjects.AsNoTracking().ToDictionaryAsync(p => p.Id, ct);

        var result = new List<ManifestFileEntry>(files.Count);
        foreach (var f in files)
        {
            if (!refs.TryGetValue(f.Id, out var physId) || !physMap.TryGetValue(physId, out var phys)) continue;
            var rawRef = _protector.UnprotectString(phys.ProtectedRefJson) ?? "";
            if (string.IsNullOrWhiteSpace(rawRef)) continue;

            result.Add(new ManifestFileEntry(
                f.Id, f.Name, f.FolderPath, f.SizeBytes, f.MimeType, f.Sha256Hash,
                phys.IsEncrypted, rawRef, f.UpdatedAt.ToUnixTimeMilliseconds(), hlc.Logical, hlc.DeviceId,
                f.Status == "trashed", f.IsFavorite));
        }

        return result.OrderBy(f => f.Id).ToList();
    }

    private static string ComputeMerkleRoot(List<ManifestFileEntry> sortedFiles, List<SyncedDeviceRecord> devices)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new System.Buffers.ArrayBufferWriter<byte>(256);
        foreach (var f in sortedFiles)
        {
            buf.Clear();
            Encoding.UTF8.GetBytes($"F|{f.Id}|{f.Name}|{f.FolderPath}|{f.Sha256Hash}|{f.HlcMs}|{f.IsDeleted}|{f.IsFavorite}\n", buf);
            sha.AppendData(buf.WrittenSpan);
        }
        foreach (var d in devices.OrderBy(x => x.DeviceId, StringComparer.Ordinal))
        {
            buf.Clear();
            Encoding.UTF8.GetBytes($"D|{d.DeviceId}|{d.IsRevoked}|{d.LastSeenAt.ToUnixTimeSeconds()}\n", buf);
            sha.AppendData(buf.WrittenSpan);
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    private async Task<HybridLogicalClock> TickHlcAsync(CancellationToken ct)
    {
        var devId = _devicePresence.GetCurrentDeviceIdentity().DeviceId;
        var raw = await ReadPrefAsync(HlcStatePrefKey, ct);
        HybridLogicalClock current;
        try
        {
            current = !string.IsNullOrWhiteSpace(raw)
                ? JsonSerializer.Deserialize<HybridLogicalClock>(raw) ?? new HybridLogicalClock(0, 0, devId)
                : new HybridLogicalClock(0, 0, devId);
        }
        catch
        {
            current = new HybridLogicalClock(0, 0, devId);
        }

        var next = current.Tick(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await SavePrefAsync(HlcStatePrefKey, JsonSerializer.Serialize(next), ct);
        return next;
    }

    private static async Task<byte[]> DecryptPayloadAsync(string encryptedBase64, byte[] masterKey, CancellationToken ct)
    {
        var cipher = Convert.FromBase64String(encryptedBase64);
        using var inMs = new MemoryStream(cipher);
        using var outMs = new MemoryStream();
        await FileEncryption.DecryptStreamAsync(inMs, outMs, masterKey, null, ct);
        return outMs.ToArray();
    }

    private async Task<Result<byte[]>> DownloadRawBytesAsync(BotConfig cfg, string fileId, CancellationToken ct)
    {
        var getFileUrl = $"{cfg.EndpointUrl}/bot{cfg.BotToken}/getFile?file_id={Uri.EscapeDataString(fileId)}";
        using var resp = await _http.GetAsync(getFileUrl, ct);
        if (!resp.IsSuccessStatusCode)
            return Result<byte[]>.Failure(ErrorKind.Network, $"getFile failed (HTTP {(int)resp.StatusCode}).");

        var body = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
            return Result<byte[]>.Failure(ErrorKind.NotFound, "Manifest file unavailable.");

        var filePath = doc.RootElement.GetProperty("result").GetProperty("file_path").GetString();
        var dlUrl = $"{cfg.EndpointUrl}/file/bot{cfg.BotToken}/{filePath!.TrimStart('/')}";
        using var dlResp = await _http.GetAsync(dlUrl, ct);
        if (!dlResp.IsSuccessStatusCode)
            return Result<byte[]>.Failure(ErrorKind.Network, $"Manifest download failed (HTTP {(int)dlResp.StatusCode}).");

        return Result<byte[]>.Success(await dlResp.Content.ReadAsByteArrayAsync(ct));
    }

    private async Task<Result<BotConfig>> ResolveBotConfigAsync(CancellationToken ct)
    {
        var cfg = await TelegramBotSupport.LoadRuntimeConfigAsync(_dbFactory, _protector, ct);
        if (cfg is null || string.IsNullOrWhiteSpace(cfg.BotToken) || string.IsNullOrWhiteSpace(cfg.ChatId))
            return Result<BotConfig>.Failure(ErrorKind.NotConfigured, "Bot credentials are not configured.");
        return Result<BotConfig>.Success(new BotConfig(cfg.EndpointUrl, cfg.BotToken, cfg.ChatId));
    }

    private async Task<string?> ReadPrefAsync(string key, CancellationToken ct)
    {
        await using var db = _dbFactory.CreateDbContext();
        var row = await db.Preferences.AsNoTracking().FirstOrDefaultAsync(p => p.Key == key, ct);
        return row?.JsonValue;
    }

    private async Task<bool> ReadBoolPrefAsync(string key, bool defaultValue, CancellationToken ct)
        => bool.TryParse(await ReadPrefAsync(key, ct), out var b) ? b : defaultValue;

    private async Task SavePrefAsync(string key, string value, CancellationToken ct)
    {
        await using var db = _dbFactory.CreateDbContext();
        var row = await db.Preferences.FirstOrDefaultAsync(p => p.Key == key, ct);
        if (row is null)
            db.Preferences.Add(new AppPreferenceEntity { Key = key, JsonValue = value, UpdatedAt = DateTimeOffset.UtcNow });
        else
        {
            row.JsonValue = value;
            row.UpdatedAt = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task SaveProtectedPrefAsync(string key, string plain, CancellationToken ct)
        => await SavePrefAsync(key, _protector.ProtectString(plain), ct);

    private async Task<string?> ReadProtectedPrefAsync(string key, CancellationToken ct)
    {
        var enc = await ReadPrefAsync(key, ct);
        return string.IsNullOrWhiteSpace(enc) ? null : _protector.UnprotectString(enc);
    }
}
