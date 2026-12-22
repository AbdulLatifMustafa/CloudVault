namespace CloudVault.Infrastructure.Sharing;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CloudVault.Domain.Common;
using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;
using CloudVault.Domain.ValueObjects;
using CloudVault.Infrastructure.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// Zero-admin, zero-backend embedded HTTP/1.1 streaming share server using TcpListener(IPAddress.Any, 0).
/// - Streams videos/audio/images/PDF/text directly in any browser with HTTP 206 Range seeking.
/// - PreviewOnly mode blocks /dl/ downloads (HTTP 403) and renders inline HTML5 playback only.
/// - Uses 128-bit cryptographically random tokens compared in constant time.
/// - Automatically wipes decrypted temporary files on revoke, expiration, or exit.
/// </summary>
public sealed class LocalSmartShareService : ISmartShareService
{
    private sealed class ShareEntry
    {
        public required Guid Id { get; init; }
        public required InternalFileId FileId { get; init; }
        public required string FileName { get; init; }
        public required string MimeType { get; init; }
        public required long SizeBytes { get; init; }
        public required byte[] TokenBytes { get; init; }
        public required string TokenHex { get; init; }
        public required string LocalTempPath { get; init; }
        public required SmartShareMode Mode { get; init; }
        public required DateTimeOffset CreatedAt { get; init; }
        public required DateTimeOffset? ExpiresAt { get; set; }
        public int HitCount;
        public bool IsRevoked;
    }

    private readonly string _shareTempDir;
    private readonly string _binDir;
    private readonly ILogger<LocalSmartShareService>? _logger;
    private readonly ConcurrentDictionary<Guid, ShareEntry> _shares = new();
    private readonly ConcurrentDictionary<string, ShareEntry> _tokenIndex = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, Task<Result<SmartShareLinkInfo>>> _inFlightByFile = new();
    private readonly Lock _inFlightGate = new();
    private readonly Lock _serverGate = new();
    private readonly Lock _tunnelGate = new();
    private readonly Lock _lanCacheGate = new();
    private string? _cachedLanIp;
    private DateTimeOffset _lanCacheExpiry = DateTimeOffset.MinValue;
    private TcpListener? _listener;
    private CancellationTokenSource? _acceptCts;
    private Process? _tunnelProcess;
    private string? _publicTunnelBaseUrl;
    private int _boundPort;
    private bool _disposed;

    private static readonly Regex TunnelUrlRegex = new(
        @"https://[a-zA-Z0-9\-]+\.trycloudflare\.com",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private const string EmbeddedCloudflaredGzipResource = "CloudVault.Embedded.cloudflared.exe.gz";
    private const string EmbeddedCloudflaredRawResource = "CloudVault.Embedded.cloudflared.exe";
    private const string CloudflaredDownloadUrl =
        "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe";

    public int ListeningPort => _boundPort;
    public string? PublicTunnelBaseUrl { get { lock (_tunnelGate) return _publicTunnelBaseUrl; } }
    public bool IsPublicTunnelRunning
    {
        get
        {
            lock (_tunnelGate)
            {
                return _tunnelProcess is { HasExited: false } && !string.IsNullOrWhiteSpace(_publicTunnelBaseUrl);
            }
        }
    }

    public LocalSmartShareService(LocalPaths paths, ILogger<LocalSmartShareService>? logger = null)
    {
        _shareTempDir = Path.Combine(paths.TempDirectory, "shares");
        _binDir = Path.Combine(paths.DataRootPath, "bin");
        Directory.CreateDirectory(_shareTempDir);
        _logger = logger;
    }

    public IReadOnlyList<SmartShareLinkInfo> GetActiveShares()
    {
        PruneExpired();
        var host = GetLocalLanAddress();
        return _shares.Values
            .Where(s => !s.IsRevoked)
            .OrderByDescending(s => s.CreatedAt)
            .Select(s => ToInfo(s, host))
            .ToList();
    }

    public Task<Result<SmartShareLinkInfo>> CreateShareLinkAsync(
        InternalFileId fileId,
        string fileName,
        long sizeBytes,
        string mimeType,
        SmartShareMode mode,
        TimeSpan? expiresIn,
        Func<string, CancellationToken, Task<Result>> materializeDecryptedFileAsync,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        PruneExpired();

        // Fast path 1: reuse existing valid link of same mode or upgrade mode WITHOUT re-downloading.
        var existingFast = TryReuseOrUpgradeExisting(fileId, mode, expiresIn);
        if (existingFast is not null)
        {
            return Task.FromResult(Result<SmartShareLinkInfo>.Success(existingFast));
        }

        // Fast path 2: Single-Flight coalescing per fileId so concurrent clicks / view switches
        // await the exact same background download instead of hanging or duplicating work.
        Task<Result<SmartShareLinkInfo>> inFlightTask;
        lock (_inFlightGate)
        {
            var afterLock = TryReuseOrUpgradeExisting(fileId, mode, expiresIn);
            if (afterLock is not null)
            {
                return Task.FromResult(Result<SmartShareLinkInfo>.Success(afterLock));
            }

            if (!_inFlightByFile.TryGetValue(fileId.Value, out inFlightTask!))
            {
                inFlightTask = CreateShareLinkCoreAsync(fileId, fileName, sizeBytes, mimeType, mode, expiresIn, materializeDecryptedFileAsync, ct);
                _inFlightByFile[fileId.Value] = inFlightTask;
                _ = inFlightTask.ContinueWith(_ =>
                {
                    lock (_inFlightGate)
                    {
                        _inFlightByFile.TryRemove(fileId.Value, out var _);
                    }
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        return AwaitWithCallerCancellationAsync(inFlightTask, ct);
    }

    private static async Task<Result<SmartShareLinkInfo>> AwaitWithCallerCancellationAsync(
        Task<Result<SmartShareLinkInfo>> task, CancellationToken ct)
    {
        if (!ct.CanBeCanceled) return await task.ConfigureAwait(false);
        try
        {
            return await task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Result<SmartShareLinkInfo>.Failure(ErrorKind.Cancelled, "Share creation cancelled.");
        }
    }

    private SmartShareLinkInfo? TryReuseOrUpgradeExisting(InternalFileId fileId, SmartShareMode mode, TimeSpan? expiresIn)
    {
        var existingForFile = _shares.Values
            .Where(s => !s.IsRevoked && s.FileId == fileId)
            .OrderByDescending(s => s.CreatedAt)
            .ToList();

        var healthyExisting = existingForFile.FirstOrDefault(s => HasHealthyTempFile(s.LocalTempPath));
        if (healthyExisting is null) return null;

        // Clean any extra stale duplicates
        foreach (var extra in existingForFile.Where(s => s.Id != healthyExisting.Id))
        {
            RevokeShare(extra.Id);
        }

        if (healthyExisting.Mode == mode)
        {
            if (expiresIn.HasValue && expiresIn.Value > TimeSpan.Zero)
                healthyExisting.ExpiresAt = DateTimeOffset.UtcNow.Add(expiresIn.Value);
            return ToInfo(healthyExisting, GetLocalLanAddress());
        }

        // Zero-re-download mode switch: reuse the exact decrypted file on disk atomically with a fresh token!
        EnsureListenerStarted();
        var newId = Guid.NewGuid();
        var tokenBytes = RandomNumberGenerator.GetBytes(16);
        var tokenHex = Convert.ToHexString(tokenBytes).ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;
        var upgraded = new ShareEntry
        {
            Id = newId,
            FileId = healthyExisting.FileId,
            FileName = healthyExisting.FileName,
            MimeType = healthyExisting.MimeType,
            SizeBytes = healthyExisting.SizeBytes,
            TokenBytes = tokenBytes,
            TokenHex = tokenHex,
            LocalTempPath = healthyExisting.LocalTempPath,
            Mode = mode,
            CreatedAt = now,
            ExpiresAt = expiresIn.HasValue && expiresIn.Value > TimeSpan.Zero ? now.Add(expiresIn.Value) : healthyExisting.ExpiresAt
        };

        _shares[newId] = upgraded;
        _tokenIndex[tokenHex] = upgraded;
        // Remove previous entry record ONLY (do NOT delete the shared temp file!).
        if (_shares.TryRemove(healthyExisting.Id, out var old))
        {
            old.IsRevoked = true;
            _tokenIndex.TryRemove(old.TokenHex, out _);
        }
        return ToInfo(upgraded, GetLocalLanAddress());
    }

    private static bool HasHealthyTempFile(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists && fi.Length > 0;
        }
        catch { return false; }
    }

    private async Task<Result<SmartShareLinkInfo>> CreateShareLinkCoreAsync(
        InternalFileId fileId,
        string fileName,
        long sizeBytes,
        string mimeType,
        SmartShareMode mode,
        TimeSpan? expiresIn,
        Func<string, CancellationToken, Task<Result>> materializeDecryptedFileAsync,
        CancellationToken ct)
    {
        // Revoke any stale broken entries for this file (temp file missing/empty)
        foreach (var stale in _shares.Values.Where(s => !s.IsRevoked && s.FileId == fileId).ToList())
        {
            RevokeShare(stale.Id);
        }

        Directory.CreateDirectory(_shareTempDir);
        var safeFileName = string.IsNullOrWhiteSpace(fileName) ? "file" : Path.GetFileName(fileName.Trim());
        var id = Guid.NewGuid();
        var tempPath = Path.Combine(_shareTempDir, $"share_{id:N}_{safeFileName}");

        // Adaptive timeout: 30s for small files, scaling smoothly up to 120s for larger media (never hangs 10 min!)
        var sizeMb = Math.Max(0, sizeBytes / (1024.0 * 1024.0));
        var timeoutSeconds = Math.Clamp((int)Math.Ceiling(30 + (sizeMb * 2.0)), 30, 120);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        try
        {
            Result matRes = Result.Failure(ErrorKind.Storage, "Could not prepare file for smart sharing.");
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                SafeDelete(tempPath);
                matRes = await Task.Run(() => materializeDecryptedFileAsync(tempPath, timeoutCts.Token), timeoutCts.Token)
                    .ConfigureAwait(false);

                if (matRes.IsSuccess && HasHealthyTempFile(tempPath))
                    break;

                if (attempt == 1 && !timeoutCts.IsCancellationRequested && matRes.Error?.Kind == ErrorKind.Network)
                {
                    await Task.Delay(600, timeoutCts.Token).ConfigureAwait(false);
                    continue;
                }
                break;
            }

            if (!matRes.IsSuccess || !File.Exists(tempPath))
            {
                SafeDelete(tempPath);
                return Result<SmartShareLinkInfo>.Failure(
                    matRes.Error?.Kind ?? ErrorKind.Storage,
                    matRes.Error?.Message ?? "Could not prepare file for smart sharing.");
            }

            EnsureListenerStarted();

            var actualSize = new FileInfo(tempPath).Length;
            var tokenBytes = RandomNumberGenerator.GetBytes(16);
            var tokenHex = Convert.ToHexString(tokenBytes).ToLowerInvariant();
            var now = DateTimeOffset.UtcNow;
            var effectiveMime = ResolveMimeType(safeFileName, mimeType);

            var entry = new ShareEntry
            {
                Id = id,
                FileId = fileId,
                FileName = safeFileName,
                MimeType = effectiveMime,
                SizeBytes = actualSize > 0 ? actualSize : sizeBytes,
                TokenBytes = tokenBytes,
                TokenHex = tokenHex,
                LocalTempPath = tempPath,
                Mode = mode,
                CreatedAt = now,
                ExpiresAt = expiresIn.HasValue && expiresIn.Value > TimeSpan.Zero ? now.Add(expiresIn.Value) : null
            };

            _shares[id] = entry;
            _tokenIndex[tokenHex] = entry;
            var info = ToInfo(entry, GetLocalLanAddress());
            _logger?.LogInformation("Created smart share link {ShareId} (mode={Mode}, mime={Mime}).", id, mode, effectiveMime);
            return Result<SmartShareLinkInfo>.Success(info);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            SafeDelete(tempPath);
            _logger?.LogWarning("Smart share preparation timed out after {Seconds}s.", timeoutSeconds);
            return Result<SmartShareLinkInfo>.Failure(ErrorKind.Network,
                $"Preparing share link timed out after {timeoutSeconds}s. Please check your Telegram connection and try again.");
        }
        catch (OperationCanceledException)
        {
            SafeDelete(tempPath);
            return Result<SmartShareLinkInfo>.Failure(ErrorKind.Cancelled, "Share creation cancelled.");
        }
        catch (Exception ex)
        {
            SafeDelete(tempPath);
            _logger?.LogError("Failed to create smart share link ({ErrorType}).", ex.GetType().Name);
            return Result<SmartShareLinkInfo>.Failure(ErrorKind.Storage, "Could not start local streaming share server.");
        }
    }

    public Result RevokeShare(Guid shareId)
    {
        if (!_shares.TryRemove(shareId, out var entry))
            return Result.Failure(ErrorKind.NotFound, "Share link not found.");

        entry.IsRevoked = true;
        _tokenIndex.TryRemove(entry.TokenHex, out _);
        // Only delete temp file if no other active entry references the same physical file
        if (!_shares.Values.Any(s => !s.IsRevoked && string.Equals(s.LocalTempPath, entry.LocalTempPath, StringComparison.OrdinalIgnoreCase)))
        {
            SafeDelete(entry.LocalTempPath);
        }
        return Result.Success();
    }

    public void RevokeAll()
    {
        foreach (var kv in _shares.ToArray())
        {
            if (_shares.TryRemove(kv.Key, out var entry))
            {
                entry.IsRevoked = true;
                _tokenIndex.TryRemove(entry.TokenHex, out _);
                SafeDelete(entry.LocalTempPath);
            }
        }
    }

    public string GetLocalLanAddress()
    {
        var now = DateTimeOffset.UtcNow;
        lock (_lanCacheGate)
        {
            if (_cachedLanIp is not null && now < _lanCacheExpiry)
                return _cachedLanIp;
        }
        var ip = NetworkAddressResolver.GetPrimaryLanIpv4();
        lock (_lanCacheGate)
        {
            _cachedLanIp = ip;
            _lanCacheExpiry = now.AddSeconds(30);
        }
        return ip;
    }

    private void EnsureListenerStarted()
    {
        lock (_serverGate)
        {
            if (_listener is not null) return;

            var listener = new TcpListener(IPAddress.Any, 0);
            listener.Start();
            _boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            _listener = listener;
            _acceptCts = new CancellationTokenSource();
            var ct = _acceptCts.Token;

            _ = Task.Run(() => AcceptLoopAsync(listener, ct), ct);
            _logger?.LogInformation("Started embedded smart share HTTP server on port {Port}.", _boundPort);
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                // Keep listener alive on transient socket errors
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 10_000;
                client.SendTimeout = 60_000;

                await using var stream = client.GetStream();
                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headerCts.CancelAfter(TimeSpan.FromSeconds(10));
                var requestText = await ReadRequestHeaderAsync(stream, headerCts.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestText)) return;

            var lines = requestText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return;

            var requestLine = lines[0].Split(' ');
            if (requestLine.Length < 2)
            {
                await WriteSimpleResponseAsync(stream, "400 Bad Request", "Bad Request", ct);
                return;
            }

            var method = requestLine[0].ToUpperInvariant();
            if (method is not ("GET" or "HEAD"))
            {
                await WriteSimpleResponseAsync(stream, "405 Method Not Allowed", "Method Not Allowed", ct);
                return;
            }

            var rawTarget = requestLine[1];
            var path = rawTarget.Split('?')[0].Trim();
            string? rangeHeader = null;
            for (int i = 1; i < lines.Length; i++)
            {
                if (lines[i].StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                {
                    rangeHeader = lines[i]["Range:".Length..].Trim();
                    break;
                }
            }

            // Expected routes: /s/<token>, /raw/<token>, /dl/<token>
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2)
            {
                await WriteSimpleResponseAsync(stream, "404 Not Found", "Invalid share link.", ct);
                return;
            }

            var route = parts[0].ToLowerInvariant();
            var tokenCandidate = parts[1].ToLowerInvariant();
            var entry = FindShareByToken(tokenCandidate);
            if (entry is null || !File.Exists(entry.LocalTempPath))
            {
                await WriteSimpleResponseAsync(stream, "404 Not Found", "This share link has expired or been revoked.", ct);
                return;
            }

            if (route == "s")
            {
                Interlocked.Increment(ref entry.HitCount);
                var html = BuildViewerHtml(entry);
                var htmlBytes = Encoding.UTF8.GetBytes(html);
                var hdr = BuildHeader("200 OK", "text/html; charset=utf-8", htmlBytes.LongLength, "inline");
                await stream.WriteAsync(hdr, ct);
                if (method == "GET") await stream.WriteAsync(htmlBytes, ct);
                return;
            }

            if (route == "dl")
            {
                if (entry.Mode != SmartShareMode.AllowDownload)
                {
                    await WriteSimpleResponseAsync(stream, "403 Forbidden", "This link is preview-only. Downloads are disabled by the owner.", ct);
                    return;
                }
                Interlocked.Increment(ref entry.HitCount);
                await StreamFileAsync(stream, entry, method == "HEAD", asAttachment: true, rangeHeader, ct);
                return;
            }

            if (route == "raw")
            {
                await StreamFileAsync(stream, entry, method == "HEAD", asAttachment: false, rangeHeader, ct);
                return;
            }

            await WriteSimpleResponseAsync(stream, "404 Not Found", "Unknown share endpoint.", ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // Client aborted request / seek cleanly.
            }
        }
    }

    private ShareEntry? FindShareByToken(string candidateHex)
    {
        PruneExpired();
        if (string.IsNullOrWhiteSpace(candidateHex) || candidateHex.Length != 32) return null;
        if (!_tokenIndex.TryGetValue(candidateHex, out var entry) || entry.IsRevoked) return null;

        byte[] candidateBytes;
        try { candidateBytes = Convert.FromHexString(candidateHex); }
        catch { return null; }

        return CryptographicOperations.FixedTimeEquals(entry.TokenBytes, candidateBytes) ? entry : null;
    }

    private static async Task StreamFileAsync(
        NetworkStream network,
        ShareEntry entry,
        bool headOnly,
        bool asAttachment,
        string? rangeHeader,
        CancellationToken ct)
    {
        await using var fs = new FileStream(entry.LocalTempPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var total = fs.Length;
        var disposition = asAttachment
            ? $"attachment; filename=\"{SanitizeHeaderFileName(entry.FileName)}\""
            : "inline";

        long start = 0;
        long end = total > 0 ? total - 1 : 0;
        bool isPartial = false;

        if (!asAttachment && !string.IsNullOrWhiteSpace(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) && total > 0)
        {
            var spec = rangeHeader["bytes=".Length..].Split(',')[0].Trim();
            var bounds = spec.Split('-', 2);
            if (bounds.Length == 2)
            {
                if (long.TryParse(bounds[0], out var s))
                {
                    start = Math.Clamp(s, 0, total - 1);
                    end = long.TryParse(bounds[1], out var e) ? Math.Clamp(e, start, total - 1) : total - 1;
                    isPartial = true;
                }
                else if (long.TryParse(bounds[1], out var suffixLen) && suffixLen > 0)
                {
                    start = Math.Max(0, total - suffixLen);
                    end = total - 1;
                    isPartial = true;
                }
            }
        }

        var contentLength = total == 0 ? 0 : (end - start + 1);
        var sb = new StringBuilder();
        sb.Append(isPartial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
        sb.Append($"Content-Type: {entry.MimeType}\r\n");
        sb.Append($"Content-Length: {contentLength}\r\n");
        sb.Append("Accept-Ranges: bytes\r\n");
        if (isPartial)
            sb.Append($"Content-Range: bytes {start}-{end}/{total}\r\n");
        sb.Append($"Content-Disposition: {disposition}\r\n");
        sb.Append("X-Content-Type-Options: nosniff\r\n");
        sb.Append("Referrer-Policy: no-referrer\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        sb.Append("Connection: close\r\n\r\n");

        await network.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct);
        if (headOnly || contentLength == 0) return;

        fs.Seek(start, SeekOrigin.Begin);
        var buffer = new byte[64 * 1024];
        long remaining = contentLength;
        while (remaining > 0)
        {
            var toRead = (int)Math.Min(buffer.Length, remaining);
            var read = await fs.ReadAsync(buffer.AsMemory(0, toRead), ct);
            if (read == 0) break;
            await network.WriteAsync(buffer.AsMemory(0, read), ct);
            remaining -= read;
        }
    }

    private static string BuildViewerHtml(ShareEntry entry)
    {
        var safeName = WebUtility.HtmlEncode(entry.FileName);
        var rawUrl = $"/raw/{entry.TokenHex}";
        var dlUrl = $"/dl/{entry.TokenHex}";
        var isImage = entry.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
        var isVideo = entry.MimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
        var isAudio = entry.MimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);
        var isPdf = entry.MimeType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase);
        var isText = entry.MimeType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
                     || entry.MimeType.Contains("json", StringComparison.OrdinalIgnoreCase)
                     || entry.MimeType.Contains("xml", StringComparison.OrdinalIgnoreCase);

        string previewMarkup;
        if (isImage)
        {
            previewMarkup = $"<img src=\"{rawUrl}\" alt=\"{safeName}\" style=\"max-width:100%;max-height:74vh;border-radius:12px;display:block;margin:0 auto;\" />";
        }
        else if (isVideo)
        {
            previewMarkup = $"<video controls playsinline preload=\"metadata\" controlsList=\"{(entry.Mode == SmartShareMode.PreviewOnly ? "nodownload" : "")}\" style=\"width:100%;max-height:74vh;border-radius:12px;background:#000;\"><source src=\"{rawUrl}\" type=\"{entry.MimeType}\" /></video>";
        }
        else if (isAudio)
        {
            previewMarkup = $"<div style=\"padding:32px 0;text-align:center;\"><audio controls style=\"width:100%;max-width:520px;\"><source src=\"{rawUrl}\" type=\"{entry.MimeType}\" /></audio></div>";
        }
        else if (isPdf)
        {
            previewMarkup = $"<iframe src=\"{rawUrl}\" style=\"width:100%;height:74vh;border:0;border-radius:12px;background:#fff;\"></iframe>";
        }
        else if (isText)
        {
            string snippet;
            try
            {
                using var sr = new StreamReader(entry.LocalTempPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var buf = new char[64 * 1024];
                var read = sr.Read(buf, 0, buf.Length);
                snippet = WebUtility.HtmlEncode(new string(buf, 0, read));
            }
            catch
            {
                snippet = "Preview unavailable.";
            }
            previewMarkup = $"<pre style=\"background:#111318;padding:18px;border-radius:12px;overflow:auto;max-height:70vh;font-size:13px;line-height:1.55;white-space:pre-wrap;color:#e5e7eb;\">{snippet}</pre>";
        }
        else
        {
            previewMarkup = $"<div style=\"padding:40px;text-align:center;color:#9ca3af;\">Direct inline preview isn't available for this file type.</div>";
        }

        var badgeText = entry.Mode == SmartShareMode.AllowDownload ? "Stream + Download" : "Preview / Stream Only";
        var downloadBtn = entry.Mode == SmartShareMode.AllowDownload
            ? $"<a href=\"{dlUrl}\" style=\"background:#0a84ff;color:#fff;text-decoration:none;padding:9px 18px;border-radius:9px;font-weight:600;font-size:13px;\">Download ({ByteFormatter.Format(entry.SizeBytes)})</a>"
            : "<span style=\"background:rgba(255,159,10,.15);color:#ff9f0a;padding:6px 12px;border-radius:99px;font-size:12px;font-weight:600;\">Download disabled</span>";

        return $$"""
            <!doctype html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width,initial-scale=1" />
              <title>{{safeName}} · CloudVault Smart Share</title>
              <style>
                body { margin:0; font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',sans-serif; background:#141519; color:#f3f4f6; }
                .wrap { max-width:980px; margin:24px auto; padding:0 16px; }
                .card { background:#1e2026; border:1px solid #2e323c; border-radius:16px; padding:20px; box-shadow:0 16px 40px rgba(0,0,0,.35); }
                .head { display:flex; flex-wrap:wrap; align-items:center; justify-content:space-between; gap:12px; margin-bottom:16px; }
                .title { font-size:16px; font-weight:600; word-break:break-word; }
                .meta { font-size:12px; color:#9ca3af; margin-top:3px; }
                .pill { background:rgba(10,132,255,.15); color:#60a5fa; padding:4px 10px; border-radius:99px; font-size:11px; font-weight:600; }
              </style>
            </head>
            <body>
              <div class="wrap">
                <div class="card">
                  <div class="head">
                    <div>
                      <div class="title">{{safeName}}</div>
                      <div class="meta">CloudVault Smart Share · {{ByteFormatter.Format(entry.SizeBytes)}} · <span class="pill">{{badgeText}}</span></div>
                    </div>
                    {{downloadBtn}}
                  </div>
                  {{previewMarkup}}
                </div>
              </div>
            </body>
            </html>
            """;
    }

    private SmartShareLinkInfo ToInfo(ShareEntry entry, string host)
    {
        var baseUrl = $"http://{host}:{_boundPort}";
        var tunnelBase = PublicTunnelBaseUrl;
        var publicUrl = !string.IsNullOrWhiteSpace(tunnelBase) ? $"{tunnelBase.TrimEnd('/')}/s/{entry.TokenHex}" : null;
        return new SmartShareLinkInfo(
            entry.Id,
            entry.FileId,
            entry.FileName,
            entry.MimeType,
            entry.SizeBytes,
            $"{baseUrl}/s/{entry.TokenHex}",
            $"{baseUrl}/raw/{entry.TokenHex}",
            entry.Mode,
            entry.CreatedAt,
            entry.ExpiresAt,
            Volatile.Read(ref entry.HitCount),
            !entry.IsRevoked,
            publicUrl);
    }

    public bool IsPublicTunnelBinaryAvailable() => FindCloudflaredBinary() is not null || HasEmbeddedCloudflaredResource();

    public async Task<Result<string>> EnsurePublicTunnelBinaryAsync(IProgress<string>? status = null, CancellationToken ct = default)
    {
        var existing = FindCloudflaredBinary();
        if (existing is not null) return Result<string>.Success(existing);

        Directory.CreateDirectory(_binDir);
        var destPath = Path.Combine(_binDir, "cloudflared.exe");

        // 1) Prefer embedded cloudflared bundled inside the final executable (zero download required)
        var embeddedRes = await TryExtractEmbeddedCloudflaredAsync(destPath, status, ct);
        if (embeddedRes is not null) return embeddedRes;

        // 2) Fallback: download official binary when running a build without the embedded resource (e.g., Debug)
        var tempPath = destPath + ".download";

        try
        {
            status?.Report("Downloading official cloudflared binary…");
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            using var resp = await http.GetAsync(CloudflaredDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return Result<string>.Failure(ErrorKind.Network, $"Could not download cloudflared (HTTP {(int)resp.StatusCode}).");
            }

            await using (var remote = await resp.Content.ReadAsStreamAsync(ct))
            await using (var local = File.Create(tempPath))
            {
                await remote.CopyToAsync(local, ct);
            }

            var validation = await ValidateExecutableAsync(tempPath, ct);
            if (!validation.IsSuccess)
            {
                SafeDelete(tempPath);
                return Result<string>.Failure(validation.Error!.Kind, validation.Error.Message);
            }

            File.Move(tempPath, destPath, overwrite: true);
            _logger?.LogInformation("Downloaded official cloudflared binary ({Bytes} bytes).", new FileInfo(destPath).Length);
            return Result<string>.Success(destPath);
        }
        catch (OperationCanceledException)
        {
            SafeDelete(tempPath);
            return Result<string>.Failure(ErrorKind.Cancelled, "Download cancelled.");
        }
        catch (Exception ex)
        {
            SafeDelete(tempPath);
            _logger?.LogWarning("Failed to download cloudflared ({ErrorType}).", ex.GetType().Name);
            return Result<string>.Failure(ErrorKind.Network, "Unable to download cloudflared. Check your internet connection.");
        }
    }

    private static bool HasEmbeddedCloudflaredResource()
    {
        var entry = Assembly.GetEntryAssembly();
        if (entry is null) return false;
        return entry.GetManifestResourceInfo(EmbeddedCloudflaredGzipResource) is not null
            || entry.GetManifestResourceInfo(EmbeddedCloudflaredRawResource) is not null;
    }

    private async Task<Result<string>?> TryExtractEmbeddedCloudflaredAsync(string destPath, IProgress<string>? status, CancellationToken ct)
    {
        var entry = Assembly.GetEntryAssembly();
        if (entry is null) return null;

        var isGzip = entry.GetManifestResourceInfo(EmbeddedCloudflaredGzipResource) is not null;
        var resourceName = isGzip
            ? EmbeddedCloudflaredGzipResource
            : (entry.GetManifestResourceInfo(EmbeddedCloudflaredRawResource) is not null ? EmbeddedCloudflaredRawResource : null);

        if (resourceName is null) return null;

        var tempPath = destPath + ".extract";
        try
        {
            status?.Report("Preparing built-in cloudflared tunnel engine…");
            await using var resourceStream = entry.GetManifestResourceStream(resourceName);
            if (resourceStream is null) return null;

            await using (var outFile = File.Create(tempPath))
            {
                if (isGzip)
                {
                    await using var gz = new GZipStream(resourceStream, CompressionMode.Decompress);
                    await gz.CopyToAsync(outFile, ct);
                }
                else
                {
                    await resourceStream.CopyToAsync(outFile, ct);
                }
            }

            var validation = await ValidateExecutableAsync(tempPath, ct);
            if (!validation.IsSuccess)
            {
                SafeDelete(tempPath);
                return Result<string>.Failure(validation.Error!.Kind, validation.Error.Message);
            }

            File.Move(tempPath, destPath, overwrite: true);
            _logger?.LogInformation("Extracted embedded cloudflared binary ({Bytes} bytes).", new FileInfo(destPath).Length);
            return Result<string>.Success(destPath);
        }
        catch (OperationCanceledException)
        {
            SafeDelete(tempPath);
            return Result<string>.Failure(ErrorKind.Cancelled, "Tunnel engine extraction cancelled.");
        }
        catch (Exception ex)
        {
            SafeDelete(tempPath);
            _logger?.LogWarning("Failed to extract embedded cloudflared ({ErrorType}).", ex.GetType().Name);
            return Result<string>.Failure(ErrorKind.Storage, "Could not extract the built-in cloudflared engine.");
        }
    }

    private static async Task<Result> ValidateExecutableAsync(string path, CancellationToken ct)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists || fi.Length < 5 * 1024 * 1024)
            return Result.Failure(ErrorKind.Integrity, "cloudflared binary is unexpectedly small or incomplete.");

        var magic = new byte[2];
        await using var check = File.OpenRead(path);
        if (await check.ReadAsync(magic, ct) < 2 || magic[0] != (byte)'M' || magic[1] != (byte)'Z')
            return Result.Failure(ErrorKind.Integrity, "cloudflared file is not a valid Windows executable.");

        return Result.Success();
    }

    public async Task<Result<string>> StartPublicTunnelAsync(IProgress<string>? status = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_tunnelGate)
        {
            if (_tunnelProcess is { HasExited: false } && !string.IsNullOrWhiteSpace(_publicTunnelBaseUrl))
            {
                return Result<string>.Success(_publicTunnelBaseUrl);
            }
        }

        EnsureListenerStarted();

        var binRes = await EnsurePublicTunnelBinaryAsync(status, ct);
        if (!binRes.IsSuccess || string.IsNullOrWhiteSpace(binRes.Value))
        {
            return Result<string>.Failure(binRes.Error!.Kind, binRes.Error.Message);
        }

        status?.Report("Starting secure public HTTPS tunnel…");
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var psi = new ProcessStartInfo
        {
            FileName = binRes.Value,
            Arguments = $"tunnel --no-autoupdate --url http://127.0.0.1:{_boundPort}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        void InspectLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            var m = TunnelUrlRegex.Match(line);
            if (m.Success) tcs.TrySetResult(m.Value);
        }

        proc.OutputDataReceived += (_, e) => InspectLine(e.Data);
        proc.ErrorDataReceived += (_, e) => InspectLine(e.Data);
        proc.Exited += (_, _) =>
        {
            tcs.TrySetException(new InvalidOperationException("Tunnel process exited before returning a public URL."));
            lock (_tunnelGate)
            {
                if (_tunnelProcess == proc)
                {
                    _tunnelProcess = null;
                    _publicTunnelBaseUrl = null;
                }
            }
        };

        try
        {
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            proc.Dispose();
            return Result<string>.Failure(ErrorKind.Storage, $"Could not launch cloudflared: {ex.Message}");
        }

        lock (_tunnelGate)
        {
            StopPublicTunnelLocked();
            _tunnelProcess = proc;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
            var completed = await Task.WhenAny(tcs.Task, Task.Delay(Timeout.Infinite, timeoutCts.Token));
            if (completed != tcs.Task)
            {
                StopPublicTunnel();
                return Result<string>.Failure(ErrorKind.Network, "Timed out waiting for public HTTPS link from Cloudflare Quick Tunnel.");
            }

            var publicBase = await tcs.Task;
            lock (_tunnelGate)
            {
                _publicTunnelBaseUrl = publicBase;
            }
            _logger?.LogInformation("Public HTTPS tunnel established successfully.");
            return Result<string>.Success(publicBase);
        }
        catch (OperationCanceledException)
        {
            StopPublicTunnel();
            return Result<string>.Failure(ErrorKind.Cancelled, "Public tunnel startup cancelled.");
        }
        catch (Exception ex)
        {
            StopPublicTunnel();
            return Result<string>.Failure(ErrorKind.Network, $"Could not establish public tunnel: {ex.Message}");
        }
    }

    public void StopPublicTunnel()
    {
        lock (_tunnelGate)
        {
            StopPublicTunnelLocked();
        }
    }

    private void StopPublicTunnelLocked()
    {
        _publicTunnelBaseUrl = null;
        if (_tunnelProcess is { } p)
        {
            _tunnelProcess = null;
            try
            {
                if (!p.HasExited) p.Kill(entireProcessTree: true);
            }
            catch { }
            try { p.Dispose(); } catch { }
        }
    }

    private string? FindCloudflaredBinary()
    {
        var local = Path.Combine(_binDir, "cloudflared.exe");
        if (File.Exists(local)) return local;

        var pf86 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "cloudflared", "cloudflared.exe");
        if (File.Exists(pf86)) return pf86;

        var pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "cloudflared", "cloudflared.exe");
        if (File.Exists(pf)) return pf;

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), "cloudflared.exe");
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    private void PruneExpired()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _shares.ToArray())
        {
            if (kv.Value.ExpiresAt.HasValue && kv.Value.ExpiresAt.Value <= now)
            {
                if (_shares.TryRemove(kv.Key, out var expired))
                {
                    expired.IsRevoked = true;
                    _tokenIndex.TryRemove(expired.TokenHex, out _);
                    SafeDelete(expired.LocalTempPath);
                }
            }
        }
    }

    private static async Task<string> ReadRequestHeaderAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[4096];
        var ms = new MemoryStream();
        while (ms.Length < 16 * 1024)
        {
            var r = await stream.ReadAsync(buf, ct);
            if (r == 0) break;
            ms.Write(buf, 0, r);
            var text = Encoding.ASCII.GetString(ms.ToArray());
            if (text.Contains("\r\n\r\n", StringComparison.Ordinal))
                return text;
        }
        return Encoding.ASCII.GetString(ms.ToArray());
    }

    private static byte[] BuildHeader(string status, string contentType, long length, string disposition)
        => Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {length}\r\n" +
            $"Content-Disposition: {disposition}\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "Referrer-Policy: no-referrer\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n");

    private static async Task WriteSimpleResponseAsync(NetworkStream stream, string status, string message, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(message);
        await stream.WriteAsync(BuildHeader(status, "text/plain; charset=utf-8", body.LongLength, "inline"), ct);
        await stream.WriteAsync(body, ct);
    }

    private static string ResolveMimeType(string fileName, string? fallback)
        => MimeTypeResolver.Resolve(fileName, fallback);

    private static string SanitizeHeaderFileName(string name)
        => new(name.Where(c => c >= 32 && c < 127 && c is not '"' and not '\\').ToArray());

    private static void SafeDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopPublicTunnel();
        RevokeAll();
        try { _acceptCts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _acceptCts?.Dispose();
    }
}
