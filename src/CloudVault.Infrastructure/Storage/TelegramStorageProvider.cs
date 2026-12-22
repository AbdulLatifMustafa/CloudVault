namespace CloudVault.Infrastructure.Storage;

using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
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
/// Direct Telegram Bot API storage provider (ADR-002).
/// - Bot token and chat ID are stored encrypted via Windows DPAPI and NEVER logged.
/// - All Telegram-specific identifiers stay encapsulated inside Infrastructure.
/// - Supports optional streaming AES-256-GCM encryption ("CVEGCM01") with opaque filenames.
/// - Handles HTTP 429 retry_after backoff, cancellation, and SHA-256 download verification.
/// - Standard Bot API limits: 50 MB upload / 20 MB download.
/// </summary>
public sealed class TelegramStorageProvider : IStorageProvider
{
    public const long StandardBotUploadLimitBytes = 50L * 1024 * 1024;
    public const long StandardBotDownloadLimitBytes = 20L * 1024 * 1024;
    public const long LocalBotApiUploadLimitBytes = 2000L * 1024 * 1024; // ~2 GB via self-hosted telegram-bot-api with api_id/api_hash
    public const long LocalBotApiDownloadLimitBytes = 2000L * 1024 * 1024;
    private const int MaxRetries = 3;

    public static bool IsCustomBotApiEndpoint(string? endpointUrl)
    {
        if (string.IsNullOrWhiteSpace(endpointUrl)) return false;
        if (!Uri.TryCreate(endpointUrl.Trim(), UriKind.Absolute, out var uri)) return false;
        return !uri.Host.Equals("api.telegram.org", StringComparison.OrdinalIgnoreCase);
    }

    public static (long UploadLimitBytes, long DownloadLimitBytes) ResolveLimits(string? endpointUrl)
        => IsCustomBotApiEndpoint(endpointUrl)
            ? (LocalBotApiUploadLimitBytes, LocalBotApiDownloadLimitBytes)
            : (StandardBotUploadLimitBytes, StandardBotDownloadLimitBytes);

    private sealed record TelegramObjectRef(string FileId, string MessageId, string ChatId);

    private readonly HttpClient _http;
    private readonly ICloudVaultDbContextFactory _dbFactory;
    private readonly ISecretProtector _protector;
    private readonly LocalMasterKeyProvider _keyProvider;
    private readonly LocalPaths _paths;
    private readonly ILogger<TelegramStorageProvider>? _logger;

    public string ProviderKey => StorageProviderKeys.RemoteRelay;
    public string DisplayName => "Telegram Bot Storage";
    public bool SupportsEncryption => true;
    public long MaxUploadBytes => StandardBotUploadLimitBytes;
    public long MaxDownloadBytes => StandardBotDownloadLimitBytes;

    public TelegramStorageProvider(
        HttpClient http,
        ICloudVaultDbContextFactory dbFactory,
        ISecretProtector protector,
        LocalMasterKeyProvider keyProvider,
        LocalPaths paths,
        ILogger<TelegramStorageProvider>? logger = null)
    {
        _http = http;
        _dbFactory = dbFactory;
        _protector = protector;
        _keyProvider = keyProvider;
        _paths = paths;
        _logger = logger;
    }

    public async Task<bool> IsConfiguredAsync(CancellationToken ct = default)
    {
        var cfg = await LoadConfigAsync(ct);
        return cfg is { Enabled: true } && !string.IsNullOrWhiteSpace(cfg.BotToken) && !string.IsNullOrWhiteSpace(cfg.ChatId);
    }

    public async Task<Result<StoredObjectDescriptor>> StoreAsync(
        Stream sourceStream,
        long declaredLength,
        string expectedSha256,
        bool encryptContent,
        IProgress<long>? bytesWritten = null,
        CancellationToken ct = default)
    {
        var cfg = await LoadConfigAsync(ct);
        if (cfg is null || !cfg.Enabled || string.IsNullOrWhiteSpace(cfg.BotToken) || string.IsNullOrWhiteSpace(cfg.ChatId))
        {
            return Result<StoredObjectDescriptor>.Failure(ErrorKind.NotConfigured,
                "Telegram storage is not configured or is disabled. Configure it in Settings.");
        }

        var (effectiveMaxUpload, _) = ResolveLimits(cfg.EndpointUrl);
        if (declaredLength > effectiveMaxUpload)
        {
            var modeLabel = IsCustomBotApiEndpoint(cfg.EndpointUrl) ? "Local Bot API Server" : "standard Telegram Bot API";
            return Result<StoredObjectDescriptor>.Failure(ErrorKind.Validation,
                $"File exceeds the {modeLabel} upload limit ({ByteFormatter.Format(effectiveMaxUpload)}). Configure a Local Bot API Server with your API ID & API Hash to unlock up to 2,000 MB.");
        }

        var useEncryption = encryptContent || cfg.EncryptUploads;
        var tempPath = Path.Combine(_paths.TempDirectory, $"tg_up_{Guid.NewGuid():N}.bin");

        try
        {
            long plainBytes;
            string computedSha;

            await using (var tmpOut = File.Create(tempPath))
            {
                if (useEncryption)
                {
                    var key = _keyProvider.GetOrCreateMasterKey();
                    (plainBytes, computedSha) = await FileEncryption.EncryptStreamAsync(
                        sourceStream, tmpOut, declaredLength, key, effectiveMaxUpload, bytesWritten, ct);
                }
                else
                {
                    using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buf = new byte[64 * 1024];
                    plainBytes = 0;
                    int read;
                    while ((read = await sourceStream.ReadAsync(buf, ct)) > 0)
                    {
                        plainBytes += read;
                        if (plainBytes > effectiveMaxUpload)
                        {
                            return Result<StoredObjectDescriptor>.Failure(ErrorKind.Validation,
                                $"File exceeds Telegram upload limit ({ByteFormatter.Format(effectiveMaxUpload)}).");
                        }
                        sha.AppendData(buf, 0, read);
                        await tmpOut.WriteAsync(buf.AsMemory(0, read), ct);
                        bytesWritten?.Report(plainBytes);
                    }
                    computedSha = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
                }
            }

            if (!string.Equals(computedSha, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return Result<StoredObjectDescriptor>.Failure(ErrorKind.Integrity, "Source file SHA-256 mismatch before upload.");
            }

            var storedSize = new FileInfo(tempPath).Length;
            if (storedSize > effectiveMaxUpload)
            {
                return Result<StoredObjectDescriptor>.Failure(ErrorKind.Validation,
                    $"Encrypted payload ({ByteFormatter.Format(storedSize)}) exceeds upload limit ({ByteFormatter.Format(effectiveMaxUpload)}).");
            }

            var opaqueFileName = $"cv_{Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant()}.bin";
            var sendUrl = $"{cfg.EndpointUrl.TrimEnd('/')}/bot{cfg.BotToken}/sendDocument";

            for (int attempt = 1; attempt <= MaxRetries; attempt++)
            {
                ct.ThrowIfCancellationRequested();

                using var form = new MultipartFormDataContent();
                form.Add(new StringContent(cfg.ChatId), "chat_id");
                await using var readStream = File.OpenRead(tempPath);
                var docContent = new StreamContent(readStream);
                docContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                form.Add(docContent, "document", opaqueFileName);

                using var resp = await _http.PostAsync(sendUrl, form, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);

                if (resp.StatusCode == HttpStatusCode.TooManyRequests && attempt < MaxRetries)
                {
                    var retrySecs = ExtractRetryAfter(body);
                    _logger?.LogWarning("Remote storage rate limited (429). Retrying in {Seconds}s (attempt {Attempt}/{Max}).", retrySecs, attempt, MaxRetries);
                    await Task.Delay(TimeSpan.FromSeconds(retrySecs), ct);
                    continue;
                }

                if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    return Result<StoredObjectDescriptor>.Failure(ErrorKind.Network, "Telegram API rate limit reached (HTTP 429). Please retry shortly.");
                }

                if ((int)resp.StatusCode >= 500 && attempt < MaxRetries)
                {
                    await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct);
                    continue;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    _logger?.LogWarning("Remote storage sendDocument failed with HTTP {Status}.", (int)resp.StatusCode);
                    return Result<StoredObjectDescriptor>.Failure(ErrorKind.Network, $"Telegram upload failed (HTTP {(int)resp.StatusCode}).");
                }

                using var doc = JsonDocument.Parse(body);
                if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
                {
                    var desc = TryGetDescription(doc.RootElement) ?? "Telegram API rejected the upload.";
                    return Result<StoredObjectDescriptor>.Failure(ErrorKind.Storage, desc);
                }

                var resultEl = doc.RootElement.GetProperty("result");
                var msgId = resultEl.GetProperty("message_id").GetRawText();
                var tgFileId = ExtractFileId(resultEl);
                if (string.IsNullOrWhiteSpace(tgFileId))
                {
                    return Result<StoredObjectDescriptor>.Failure(ErrorKind.Storage, "Telegram did not return a file identifier.");
                }

                var refJson = JsonSerializer.Serialize(new TelegramObjectRef(tgFileId, msgId, cfg.ChatId));
                _logger?.LogInformation("Uploaded object ({PlainBytes} plaintext bytes, encrypted={Encrypted}).", plainBytes, useEncryption);

                return Result<StoredObjectDescriptor>.Success(
                    new StoredObjectDescriptor(ProviderKey, refJson, storedSize, computedSha, useEncryption));
            }

            return Result<StoredObjectDescriptor>.Failure(ErrorKind.Network, "Telegram upload failed after maximum retries.");
        }
        catch (OperationCanceledException)
        {
            return Result<StoredObjectDescriptor>.Failure(ErrorKind.Cancelled, "Upload cancelled.");
        }
        catch (HttpRequestException ex)
        {
            // Never include ex.Message verbatim if it could contain the bot URL path; sanitize safely.
            _logger?.LogWarning("Network failure during remote upload ({ErrorType}).", ex.GetType().Name);
            return Result<StoredObjectDescriptor>.Failure(ErrorKind.Network, "Unable to reach Telegram API. Check your internet connection.");
        }
        catch (Exception ex)
        {
            _logger?.LogError("Unexpected failure during remote upload ({ErrorType}).", ex.GetType().Name);
            return Result<StoredObjectDescriptor>.Failure(ErrorKind.Storage, "Unexpected error while uploading to Telegram.");
        }
        finally
        {
            SafeDelete(tempPath);
        }
    }

    public async Task<Result<long>> ReadToAsync(
        string opaqueReference,
        bool isEncrypted,
        string expectedSha256,
        Stream destinationStream,
        IProgress<long>? bytesRead = null,
        CancellationToken ct = default)
    {
        var cfg = await LoadConfigAsync(ct);
        if (cfg is null || string.IsNullOrWhiteSpace(cfg.BotToken))
        {
            return Result<long>.Failure(ErrorKind.NotConfigured, "Telegram bot credentials are not configured.");
        }

        TelegramObjectRef? objRef;
        try
        {
            objRef = JsonSerializer.Deserialize<TelegramObjectRef>(opaqueReference);
        }
        catch
        {
            objRef = null;
        }

        if (objRef is null || string.IsNullOrWhiteSpace(objRef.FileId))
        {
            return Result<long>.Failure(ErrorKind.NotFound, "Stored Telegram object reference is invalid.");
        }

        try
        {
            var filePathRes = await ResolveRemoteFilePathAsync(cfg, objRef.FileId, ct);
            if (!filePathRes.IsSuccess || string.IsNullOrWhiteSpace(filePathRes.Value))
            {
                return Result<long>.Failure(filePathRes.Error!.Kind, filePathRes.Error.Message);
            }

            var dlUrl = $"{cfg.EndpointUrl.TrimEnd('/')}/file/bot{cfg.BotToken}/{filePathRes.Value.TrimStart('/')}";
            using var resp = await _http.GetAsync(dlUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return Result<long>.Failure(ErrorKind.Network, $"Telegram download failed (HTTP {(int)resp.StatusCode}).");
            }

            await using var remoteStream = await resp.Content.ReadAsStreamAsync(ct);
            long totalBytes;
            string actualSha;

            if (isEncrypted)
            {
                var key = _keyProvider.GetOrCreateMasterKey();
                (totalBytes, actualSha) = await FileEncryption.DecryptStreamAsync(remoteStream, destinationStream, key, bytesRead, ct);
            }
            else
            {
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buf = new byte[64 * 1024];
                totalBytes = 0;
                int read;
                while ((read = await remoteStream.ReadAsync(buf, ct)) > 0)
                {
                    sha.AppendData(buf, 0, read);
                    await destinationStream.WriteAsync(buf.AsMemory(0, read), ct);
                    totalBytes += read;
                    bytesRead?.Report(totalBytes);
                }
                actualSha = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            }

            if (!string.IsNullOrWhiteSpace(expectedSha256)
                && !string.Equals(actualSha, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return Result<long>.Failure(ErrorKind.Integrity, "Downloaded file failed SHA-256 integrity verification.");
            }

            return Result<long>.Success(totalBytes);
        }
        catch (CryptographicException)
        {
            return Result<long>.Failure(ErrorKind.Integrity, "Decryption failed — file may be tampered or master key does not match.");
        }
        catch (OperationCanceledException)
        {
            return Result<long>.Failure(ErrorKind.Cancelled, "Download cancelled.");
        }
        catch (HttpRequestException)
        {
            return Result<long>.Failure(ErrorKind.Network, "Unable to reach Telegram API while downloading.");
        }
        catch (Exception ex)
        {
            _logger?.LogError("Unexpected failure during remote download ({ErrorType}).", ex.GetType().Name);
            return Result<long>.Failure(ErrorKind.Storage, "Unexpected error while downloading from Telegram.");
        }
    }

    public async Task<Result> DeleteAsync(string opaqueReference, CancellationToken ct = default)
    {
        var cfg = await LoadConfigAsync(ct);
        if (cfg is null || string.IsNullOrWhiteSpace(cfg.BotToken))
        {
            return Result.Failure(ErrorKind.NotConfigured, "Telegram bot credentials are not configured.");
        }

        TelegramObjectRef? objRef;
        try { objRef = JsonSerializer.Deserialize<TelegramObjectRef>(opaqueReference); }
        catch { return Result.Success(); }

        if (objRef is null || string.IsNullOrWhiteSpace(objRef.MessageId) || string.IsNullOrWhiteSpace(objRef.ChatId))
        {
            return Result.Success();
        }

        try
        {
            var url = $"{cfg.EndpointUrl.TrimEnd('/')}/bot{cfg.BotToken}/deleteMessage";
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["chat_id"] = objRef.ChatId,
                ["message_id"] = objRef.MessageId
            });
            using var resp = await _http.PostAsync(url, content, ct);
            if (!resp.IsSuccessStatusCode)
            {
                _logger?.LogWarning("Remote deleteMessage returned HTTP {Status}.", (int)resp.StatusCode);
                return Result.Failure(ErrorKind.Network, $"Telegram deleteMessage failed (HTTP {(int)resp.StatusCode}).");
            }

            return Result.Success();
        }
        catch (Exception)
        {
            return Result.Failure(ErrorKind.Network, "Unable to reach Telegram API to delete message.");
        }
    }

    public async Task<Result<bool>> ExistsAsync(string opaqueReference, CancellationToken ct = default)
    {
        var cfg = await LoadConfigAsync(ct);
        if (cfg is null || string.IsNullOrWhiteSpace(cfg.BotToken))
        {
            return Result<bool>.Failure(ErrorKind.NotConfigured, "Telegram bot credentials are not configured.");
        }

        TelegramObjectRef? objRef;
        try { objRef = JsonSerializer.Deserialize<TelegramObjectRef>(opaqueReference); }
        catch { return Result<bool>.Success(false); }

        if (objRef is null || string.IsNullOrWhiteSpace(objRef.FileId))
        {
            return Result<bool>.Success(false);
        }

        var pathRes = await ResolveRemoteFilePathAsync(cfg, objRef.FileId, ct);
        return pathRes.IsSuccess
            ? Result<bool>.Success(true)
            : (pathRes.Error?.Kind == ErrorKind.NotFound ? Result<bool>.Success(false) : Result<bool>.Failure(pathRes.Error!.Kind, pathRes.Error.Message));
    }

    public async Task<Result<bool>> VerifyIntegrityAsync(string opaqueReference, bool isEncrypted, string expectedSha256, CancellationToken ct = default)
    {
        var res = await ReadToAsync(opaqueReference, isEncrypted, expectedSha256, Stream.Null, null, ct);
        if (res.IsSuccess) return Result<bool>.Success(true);
        return Result<bool>.Failure(res.Error!.Kind, res.Error.Message);
    }

    public async Task<Result<ProviderHealthResult>> TestConnectionAsync(CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var cfg = await LoadConfigAsync(ct);
        if (cfg is null || string.IsNullOrWhiteSpace(cfg.BotToken))
        {
            return Result<ProviderHealthResult>.Success(new ProviderHealthResult(false, ProviderKey, "Bot token is not configured."));
        }

        try
        {
            var url = $"{cfg.EndpointUrl.TrimEnd('/')}/bot{cfg.BotToken}/getMe";
            using var resp = await _http.GetAsync(url, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            sw.Stop();

            if (!resp.IsSuccessStatusCode)
            {
                return Result<ProviderHealthResult>.Success(new ProviderHealthResult(
                    false, ProviderKey, $"Telegram API returned HTTP {(int)resp.StatusCode}.", sw.ElapsedMilliseconds));
            }

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
            {
                return Result<ProviderHealthResult>.Success(new ProviderHealthResult(
                    false, ProviderKey, TryGetDescription(doc.RootElement) ?? "Invalid bot token.", sw.ElapsedMilliseconds));
            }

            var username = doc.RootElement.GetProperty("result").TryGetProperty("username", out var un) ? un.GetString() : "bot";
            return Result<ProviderHealthResult>.Success(new ProviderHealthResult(
                true, ProviderKey, $"Connected to @{username} ({sw.ElapsedMilliseconds} ms).", sw.ElapsedMilliseconds));
        }
        catch (Exception)
        {
            sw.Stop();
            return Result<ProviderHealthResult>.Success(new ProviderHealthResult(
                false, ProviderKey, "Network error while contacting Telegram API.", sw.ElapsedMilliseconds));
        }
    }

    private async Task<Result<string>> ResolveRemoteFilePathAsync(TelegramBotRuntimeConfig cfg, string fileId, CancellationToken ct)
    {
        var url = $"{cfg.EndpointUrl.TrimEnd('/')}/bot{cfg.BotToken}/getFile?file_id={Uri.EscapeDataString(fileId)}";
        for (int attempt = 1; attempt <= MaxRetries; attempt++)
        {
            using var resp = await _http.GetAsync(url, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (resp.StatusCode == HttpStatusCode.TooManyRequests && attempt < MaxRetries)
            {
                await Task.Delay(TimeSpan.FromSeconds(ExtractRetryAfter(body)), ct);
                continue;
            }

            if ((int)resp.StatusCode >= 500 && attempt < MaxRetries)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct);
                continue;
            }

            if (resp.StatusCode == HttpStatusCode.BadRequest || resp.StatusCode == HttpStatusCode.NotFound)
            {
                return Result<string>.Failure(ErrorKind.NotFound, "Remote object could not be located on Telegram.");
            }

            if (!resp.IsSuccessStatusCode)
            {
                return Result<string>.Failure(ErrorKind.Network, $"Telegram getFile failed (HTTP {(int)resp.StatusCode}).");
            }

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
            {
                return Result<string>.Failure(ErrorKind.NotFound, TryGetDescription(doc.RootElement) ?? "Remote file unavailable.");
            }

            var path = doc.RootElement.GetProperty("result").GetProperty("file_path").GetString();
            return string.IsNullOrWhiteSpace(path)
                ? Result<string>.Failure(ErrorKind.NotFound, "Telegram did not return a download path.")
                : Result<string>.Success(path);
        }

        return Result<string>.Failure(ErrorKind.Network, "Telegram getFile failed after retries.");
    }

    private async Task<TelegramBotRuntimeConfig?> LoadConfigAsync(CancellationToken ct)
        => await TelegramBotSupport.LoadRuntimeConfigAsync(_dbFactory, _protector, ct);

    private static string? ExtractFileId(JsonElement resultEl)
    {
        if (resultEl.TryGetProperty("document", out var d) && d.TryGetProperty("file_id", out var fid)) return fid.GetString();
        if (resultEl.TryGetProperty("video", out var v) && v.TryGetProperty("file_id", out var vfid)) return vfid.GetString();
        if (resultEl.TryGetProperty("audio", out var a) && a.TryGetProperty("file_id", out var afid)) return afid.GetString();
        if (resultEl.TryGetProperty("photo", out var p) && p.ValueKind == JsonValueKind.Array && p.GetArrayLength() > 0)
            return p[p.GetArrayLength() - 1].GetProperty("file_id").GetString();
        return null;
    }

    private static string? TryGetDescription(JsonElement root) => TelegramBotSupport.TryGetDescription(root);

    private static int ExtractRetryAfter(string body) => TelegramBotSupport.ExtractRetryAfter(body);

    private static void SafeDelete(string path) => TelegramBotSupport.SafeDeleteFile(path);
}
