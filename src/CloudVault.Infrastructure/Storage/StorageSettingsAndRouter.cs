namespace CloudVault.Infrastructure.Storage;

using CloudVault.Domain.Common;
using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;
using CloudVault.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

public sealed class StorageProviderRouter : IStorageProviderRouter
{
    private readonly IStorageProvider _telegramProvider;

    public string ActiveProviderKey => StorageProviderKeys.RemoteRelay;

    public StorageProviderRouter(IStorageProvider telegramProvider)
    {
        _telegramProvider = telegramProvider;
    }

    public Task<IStorageProvider> GetActiveProviderAsync(CancellationToken ct = default)
        => Task.FromResult(_telegramProvider);

    public IStorageProvider GetProvider(string providerKey)
        => _telegramProvider;

    public async Task<IReadOnlyList<StorageProviderOption>> GetProviderOptionsAsync(CancellationToken ct = default)
    {
        var configured = await _telegramProvider.IsConfiguredAsync(ct);
        return
        [
            new StorageProviderOption(
                _telegramProvider.ProviderKey,
                _telegramProvider.DisplayName,
                configured,
                IsActive: true,
                _telegramProvider.SupportsEncryption,
                _telegramProvider.MaxUploadBytes)
        ];
    }
}

public sealed class StorageSettingsService : IStorageSettingsService
{
    private readonly ICloudVaultDbContextFactory _dbFactory;
    private readonly IStorageProviderRouter _router;
    private readonly ISecretProtector _protector;
    private readonly ILogger<StorageSettingsService>? _logger;

    public StorageSettingsService(
        ICloudVaultDbContextFactory dbFactory,
        IStorageProviderRouter router,
        ISecretProtector protector,
        ILogger<StorageSettingsService>? logger = null)
    {
        _dbFactory = dbFactory;
        _router = router;
        _protector = protector;
        _logger = logger;
    }

    public async Task<StorageSettingsSnapshot> GetSnapshotAsync(CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var remote = await db.StorageProviderConfigs.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ProviderKey == StorageProviderKeys.RemoteRelay, ct);

        string? maskedCred = null;
        if (!string.IsNullOrWhiteSpace(remote?.ProtectedCredential))
        {
            var raw = _protector.UnprotectString(remote.ProtectedCredential);
            if (!string.IsNullOrWhiteSpace(raw)) maskedCred = MaskSecret(raw);
        }

        string? maskedDest = null;
        if (!string.IsNullOrWhiteSpace(remote?.ProtectedDestination))
        {
            var raw = _protector.UnprotectString(remote.ProtectedDestination);
            if (!string.IsNullOrWhiteSpace(raw)) maskedDest = MaskSecret(raw);
        }

        string? maskedApiId = null;
        if (!string.IsNullOrWhiteSpace(remote?.ProtectedApiId))
        {
            var raw = _protector.UnprotectString(remote.ProtectedApiId);
            if (!string.IsNullOrWhiteSpace(raw)) maskedApiId = MaskSecret(raw);
        }

        string? maskedApiHash = null;
        if (!string.IsNullOrWhiteSpace(remote?.ProtectedApiHash))
        {
            var raw = _protector.UnprotectString(remote.ProtectedApiHash);
            if (!string.IsNullOrWhiteSpace(raw)) maskedApiHash = MaskSecret(raw);
        }

        var endpoint = string.IsNullOrWhiteSpace(remote?.EndpointUrl) ? "https://api.telegram.org" : remote!.EndpointUrl!;
        var (maxUp, maxDown) = TelegramStorageProvider.ResolveLimits(endpoint);

        var remoteSummary = new RemoteStorageSettingsSummary(
            remote?.IsEnabled ?? false,
            !string.IsNullOrWhiteSpace(remote?.ProtectedCredential) && !string.IsNullOrWhiteSpace(remote?.ProtectedDestination),
            maskedCred,
            maskedDest,
            !string.IsNullOrWhiteSpace(remote?.ProtectedApiId) && !string.IsNullOrWhiteSpace(remote?.ProtectedApiHash),
            maskedApiId,
            maskedApiHash,
            endpoint,
            remote?.EncryptContent ?? true,
            maxUp,
            maxDown);

        return new StorageSettingsSnapshot(StorageProviderKeys.RemoteRelay, remoteSummary);
    }

    public async Task<Result> SaveRemoteProviderSettingsAsync(
        string? credential,
        string? destinationRef,
        string? apiId,
        string? apiHash,
        string endpointUrl,
        bool enabled,
        bool encryptUploads,
        CancellationToken ct = default)
    {
        var cleanEndpoint = string.IsNullOrWhiteSpace(endpointUrl)
            ? "https://api.telegram.org"
            : endpointUrl.Trim().TrimEnd('/');

        if (!Uri.TryCreate(cleanEndpoint, UriKind.Absolute, out var uri) ||
            (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) && !uri.IsLoopback))
        {
            return Result.Failure(ErrorKind.Validation, "Endpoint URL must use HTTPS (or loopback HTTP for local Bot API Server).");
        }

        if (!string.IsNullOrWhiteSpace(apiId) && !apiId.Trim().All(char.IsDigit))
        {
            return Result.Failure(ErrorKind.Validation, "API ID must contain digits only.");
        }

        if (!string.IsNullOrWhiteSpace(apiHash) && apiHash.Trim().Length < 16)
        {
            return Result.Failure(ErrorKind.Validation, "API Hash looks too short (expected 32 hex characters from my.telegram.org).");
        }

        await using var db = _dbFactory.CreateDbContext();
        var cfg = await db.StorageProviderConfigs.FirstOrDefaultAsync(c => c.ProviderKey == StorageProviderKeys.RemoteRelay, ct);
        if (cfg is null)
        {
            cfg = new StorageProviderConfigEntity { ProviderKey = StorageProviderKeys.RemoteRelay, IsActive = true };
            db.StorageProviderConfigs.Add(cfg);
        }

        if (!string.IsNullOrWhiteSpace(credential))
        {
            cfg.ProtectedCredential = _protector.ProtectString(credential.Trim());
        }
        if (!string.IsNullOrWhiteSpace(destinationRef))
        {
            cfg.ProtectedDestination = _protector.ProtectString(destinationRef.Trim());
        }
        if (!string.IsNullOrWhiteSpace(apiId))
        {
            cfg.ProtectedApiId = _protector.ProtectString(apiId.Trim());
        }
        if (!string.IsNullOrWhiteSpace(apiHash))
        {
            cfg.ProtectedApiHash = _protector.ProtectString(apiHash.Trim());
        }

        if (enabled && (string.IsNullOrWhiteSpace(cfg.ProtectedCredential) || string.IsNullOrWhiteSpace(cfg.ProtectedDestination)))
        {
            return Result.Failure(ErrorKind.Validation, "Bot token and target chat/channel ID are required to enable Telegram storage.");
        }

        cfg.EndpointUrl = cleanEndpoint;
        cfg.IsEnabled = enabled;
        cfg.IsActive = true;
        cfg.EncryptContent = encryptUploads;
        cfg.UpdatedAt = DateTimeOffset.UtcNow;

        db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            Category = "storage",
            Action = "telegram_settings_updated",
            Summary = $"Updated Telegram storage settings (enabled={enabled}, encrypt={encryptUploads}).",
            TargetId = StorageProviderKeys.RemoteRelay,
            CreatedAt = DateTimeOffset.UtcNow
        });

        await db.SaveChangesAsync(ct);
        _logger?.LogInformation("Updated Telegram storage config (enabled={Enabled}, encrypt={Encrypt}). Credentials never logged.", enabled, encryptUploads);
        return Result.Success();
    }

    public async Task<Result> ClearRemoteCredentialsAsync(CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var cfg = await db.StorageProviderConfigs.FirstOrDefaultAsync(c => c.ProviderKey == StorageProviderKeys.RemoteRelay, ct);
        if (cfg is null) return Result.Success();

        cfg.ProtectedCredential = null;
        cfg.ProtectedDestination = null;
        cfg.ProtectedApiId = null;
        cfg.ProtectedApiHash = null;
        cfg.IsEnabled = false;
        cfg.EndpointUrl = "https://api.telegram.org";
        cfg.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return Result.Success();
    }

    public async Task<Result<ProviderHealthResult>> TestProviderConnectionAsync(string providerKey, CancellationToken ct = default)
        => await _router.GetProvider(providerKey).TestConnectionAsync(ct);

    private static string MaskSecret(string secret)
    {
        if (secret.Length <= 6) return "••••••";
        return $"{secret[..3]}•••••{secret[^3..]}";
    }
}
