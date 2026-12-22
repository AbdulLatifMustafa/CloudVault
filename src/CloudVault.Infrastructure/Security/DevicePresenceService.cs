namespace CloudVault.Infrastructure.Security;

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudVault.Domain.Common;
using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;
using CloudVault.Infrastructure.Configuration;
using CloudVault.Infrastructure.Persistence;
using CloudVault.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// Cryptographic per-installation device identity (UUID + ECDSA P-256 keypair stored via DPAPI),
/// optional privacy-preserving Public IP / Country / City lookup, and i18n-aware inline-keyboard
/// bot alerts (Approve / Deny / Block). English by default; switches to Arabic with app language.
/// </summary>
public sealed class DevicePresenceService : IDevicePresenceService
{
    private sealed record PersistedDeviceIdentity(string DeviceId, string PrivateKeyPkcs8Base64, string PublicKeyFingerprint);
    private sealed record CachedGeoInfo(string PublicIp, string Country, string City, DateTimeOffset FetchedAt);

    private readonly LocalPaths _paths;
    private readonly ISecretProtector _protector;
    private readonly ICloudVaultDbContextFactory _dbFactory;
    private readonly HttpClient _http;
    private readonly Func<bool> _isArabicResolver;
    private readonly ILogger<DevicePresenceService>? _logger;
    private readonly Lock _gate = new();
    private PersistedDeviceIdentity? _cached;
    private CachedGeoInfo? _cachedGeo;
    private int _failedAttempts;

    public DevicePresenceService(
        LocalPaths paths,
        ISecretProtector protector,
        ICloudVaultDbContextFactory dbFactory,
        HttpClient http,
        Func<bool>? isArabicResolver = null,
        ILogger<DevicePresenceService>? logger = null)
    {
        _paths = paths;
        _protector = protector;
        _dbFactory = dbFactory;
        _http = http;
        _isArabicResolver = isArabicResolver ?? (() => false);
        _logger = logger;
    }

    public DeviceIdentitySummary GetCurrentDeviceIdentity()
    {
        var id = GetOrCreateIdentity();
        var geo = _cachedGeo;
        return new DeviceIdentitySummary(
            id.DeviceId,
            Environment.MachineName,
            Environment.UserName,
            ResolveLanIp(),
            id.PublicKeyFingerprint,
            geo?.PublicIp ?? "—",
            geo?.Country ?? "—",
            geo?.City ?? "—");
    }

    public async Task<DeviceIdentitySummary> GetCurrentDeviceIdentityWithGeoAsync(CancellationToken ct = default)
    {
        var id = GetOrCreateIdentity();
        var geo = _cachedGeo;
        if (geo is null || (DateTimeOffset.UtcNow - geo.FetchedAt).TotalMinutes > 15)
        {
            geo = await FetchPublicGeoAsync(ct);
            _cachedGeo = geo;
        }

        return new DeviceIdentitySummary(
            id.DeviceId,
            Environment.MachineName,
            Environment.UserName,
            ResolveLanIp(),
            id.PublicKeyFingerprint,
            geo.PublicIp,
            geo.Country,
            geo.City);
    }

    public async Task<Result> SendLoginAlertAsync(
        string authMethod,
        bool isNewDevice,
        bool isSecurityWarning,
        string? extraNote = null,
        CancellationToken ct = default)
    {
        var dev = await GetCurrentDeviceIdentityWithGeoAsync(ct);
        var isAr = _isArabicResolver();
        var fp = dev.PublicKeyFingerprint[..Math.Min(12, dev.PublicKeyFingerprint.Length)];
        var timestamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss");
        var location = FormatLocation(dev);

        string text;
        if (isAr)
        {
            var header = isSecurityWarning
                ? "[تنبيه أمني] CloudVault"
                : (isNewDevice ? "[جهاز جديد] CloudVault" : "[تسجيل دخول] CloudVault");
            var trustLabel = isNewDevice ? "جهاز جديد غير معروف" : "جهاز موثوق";
            var noteLine = string.IsNullOrWhiteSpace(extraNote) ? "" : $"\nملاحظة: {extraNote}";
            text = $"{header}\n\n" +
                   $"الجهاز: {dev.MachineName} ({trustLabel})\n" +
                   $"مستخدم النظام: {dev.OsUser}\n" +
                   $"الطريقة: {authMethod}\n" +
                   $"IP العام والموقع: {location}\n" +
                   $"الشبكة المحلية: {dev.LocalIp}\n" +
                   $"بصمة الجهاز: {fp}\n" +
                   $"الوقت: {timestamp}{noteLine}";
        }
        else
        {
            var header = isSecurityWarning
                ? "[Security Alert] CloudVault"
                : (isNewDevice ? "[New Device] CloudVault" : "[Sign-In] CloudVault");
            var trustLabel = isNewDevice ? "Unrecognized device" : "Trusted device";
            var noteLine = string.IsNullOrWhiteSpace(extraNote) ? "" : $"\nNote: {extraNote}";
            text = $"{header}\n\n" +
                   $"Device: {dev.MachineName} ({trustLabel})\n" +
                   $"OS User: {dev.OsUser}\n" +
                   $"Method: {authMethod}\n" +
                   $"Public IP & Location: {location}\n" +
                   $"Local Network: {dev.LocalIp}\n" +
                   $"Fingerprint: {fp}\n" +
                   $"Time: {timestamp}{noteLine}";
        }

        return await SendAlertTextAsync(text, replyMarkupJson: null, ct);
    }

    public async Task<Result> SendApprovalRequestAlertAsync(string authMethod, CancellationToken ct = default)
    {
        var dev = await GetCurrentDeviceIdentityWithGeoAsync(ct);
        var isAr = _isArabicResolver();
        var fp = dev.PublicKeyFingerprint[..Math.Min(12, dev.PublicKeyFingerprint.Length)];
        var timestamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss");
        var location = FormatLocation(dev);

        var text = isAr
            ? $"[طلب إذن دخول] CloudVault\n\n" +
              $"يحاول جهاز جديد الدخول باستخدام بيانات API الخاصة بك:\n" +
              $"الجهاز: {dev.MachineName}\n" +
              $"مستخدم النظام: {dev.OsUser}\n" +
              $"الطريقة: {authMethod}\n" +
              $"IP العام والموقع: {location}\n" +
              $"الشبكة المحلية: {dev.LocalIp}\n" +
              $"بصمة الجهاز: {fp}\n" +
              $"الوقت: {timestamp}\n\n" +
              $"اختر الإجراء المطلوب بالأسفل:"
            : $"[Access Request] CloudVault\n\n" +
              $"A new device is attempting to access your vault with the same Bot API:\n" +
              $"Device: {dev.MachineName}\n" +
              $"OS User: {dev.OsUser}\n" +
              $"Method: {authMethod}\n" +
              $"Public IP & Location: {location}\n" +
              $"Local Network: {dev.LocalIp}\n" +
              $"Fingerprint: {fp}\n" +
              $"Time: {timestamp}\n\n" +
              $"Choose an action below:";

        var keyboard = new
        {
            inline_keyboard = new[]
            {
                new[]
                {
                    new { text = isAr ? "سماح بالدخول" : "Approve", callback_data = $"cvdev:approve:{dev.DeviceId}" },
                    new { text = isAr ? "رفض / فصل" : "Deny", callback_data = $"cvdev:deny:{dev.DeviceId}" },
                    new { text = isAr ? "حظر دائم" : "Block", callback_data = $"cvdev:block:{dev.DeviceId}" }
                }
            }
        };

        return await SendAlertTextAsync(text, JsonSerializer.Serialize(keyboard), ct);
    }

    public async Task<Result> RecordFailedLoginAttemptAndAlertIfNeededAsync(string authMethod, CancellationToken ct = default)
    {
        int count;
        lock (_gate)
        {
            _failedAttempts++;
            count = _failedAttempts;
        }

        if (count >= 3)
        {
            var note = _isArabicResolver()
                ? $"تم رصد {count} محاولات دخول فاشلة متتالية على هذا الجهاز."
                : $"Detected {count} consecutive failed sign-in attempts on this device.";
            return await SendLoginAlertAsync(authMethod, isNewDevice: false, isSecurityWarning: true, extraNote: note, ct: ct);
        }

        return Result.Success();
    }

    public void ResetFailedLoginCounter()
    {
        lock (_gate) _failedAttempts = 0;
    }

    private async Task<CachedGeoInfo> FetchPublicGeoAsync(CancellationToken ct)
    {
        // Privacy-preserving bare GET (zero tokens, zero vault data sent!).
        try
        {
            using var geoHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            using var resp = await geoHttp.GetAsync("https://ipwho.is/", ct);
            if (resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (!root.TryGetProperty("success", out var ok) || ok.GetBoolean())
                {
                    var ip = root.TryGetProperty("ip", out var ipEl) ? ipEl.GetString() ?? "—" : "—";
                    var country = root.TryGetProperty("country", out var cEl) ? cEl.GetString() ?? "—" : "—";
                    var city = root.TryGetProperty("city", out var ctEl) ? ctEl.GetString() ?? "—" : "—";
                    if (!string.IsNullOrWhiteSpace(ip) && ip != "—")
                        return new CachedGeoInfo(ip, country, city, DateTimeOffset.UtcNow);
                }
            }
        }
        catch { }

        try
        {
            using var ipHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            var body = await ipHttp.GetStringAsync("https://api.ipify.org?format=json", ct);
            using var doc = JsonDocument.Parse(body);
            var ip = doc.RootElement.TryGetProperty("ip", out var ipEl) ? ipEl.GetString() ?? "—" : "—";
            if (!string.IsNullOrWhiteSpace(ip) && ip != "—")
                return new CachedGeoInfo(ip, "—", "—", DateTimeOffset.UtcNow);
        }
        catch { }

        return new CachedGeoInfo("—", "—", "—", DateTimeOffset.UtcNow);
    }

    private static string FormatLocation(DeviceIdentitySummary dev)
    {
        if (dev.PublicIp == "—" && dev.Country == "—") return dev.LocalIp;
        if (dev.Country == "—") return dev.PublicIp;
        return dev.City == "—" ? $"{dev.PublicIp} ({dev.Country})" : $"{dev.PublicIp} ({dev.City}, {dev.Country})";
    }

    private async Task<Result> SendAlertTextAsync(string text, string? replyMarkupJson, CancellationToken ct)
    {
        try
        {
            var cfg = await TelegramBotSupport.LoadRuntimeConfigAsync(_dbFactory, _protector, ct);
            if (cfg is null || string.IsNullOrWhiteSpace(cfg.BotToken) || string.IsNullOrWhiteSpace(cfg.ChatId))
                return Result.Success();

            var res = await TelegramBotSupport.SendMessageAsync(_http, cfg.EndpointUrl, cfg.BotToken, cfg.ChatId, text, replyMarkupJson, ct);
            if (!res.IsSuccess)
                _logger?.LogWarning("Device alert sendMessage failed ({Kind}).", res.Error?.Kind);
            return res;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("Device alert send failed ({ErrorType}).", ex.GetType().Name);
            return Result.Failure(ErrorKind.Network, "Could not deliver login alert.");
        }
    }

    private PersistedDeviceIdentity GetOrCreateIdentity()
    {
        lock (_gate)
        {
            if (_cached is not null) return _cached;

            var identityPath = Path.Combine(_paths.DataRootPath, "device.identity.bin");
            if (File.Exists(identityPath))
            {
                try
                {
                    var protectedBytes = File.ReadAllBytes(identityPath);
                    var rawBytes = _protector.UnprotectBytes(protectedBytes);
                    if (rawBytes is not null)
                    {
                        var loaded = JsonSerializer.Deserialize<PersistedDeviceIdentity>(Encoding.UTF8.GetString(rawBytes));
                        if (loaded is not null && !string.IsNullOrWhiteSpace(loaded.DeviceId))
                        {
                            _cached = loaded;
                            return _cached;
                        }
                    }
                }
                catch { }
            }

            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var priv = ecdsa.ExportPkcs8PrivateKey();
            var pub = ecdsa.ExportSubjectPublicKeyInfo();
            var fingerprint = Convert.ToHexString(SHA256.HashData(pub)).ToLowerInvariant();
            var created = new PersistedDeviceIdentity($"dev_{Guid.NewGuid():N}"[..16], Convert.ToBase64String(priv), fingerprint);
            CryptographicOperations.ZeroMemory(priv);

            Directory.CreateDirectory(_paths.DataRootPath);
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(created));
            var cipher = _protector.ProtectBytes(bytes);
            var tmp = identityPath + ".tmp";
            File.WriteAllBytes(tmp, cipher);
            File.Move(tmp, identityPath, overwrite: true);

            _cached = created;
            return _cached;
        }
    }

    private static string ResolveLanIp() => NetworkAddressResolver.GetPrimaryLanIpv4();
}
