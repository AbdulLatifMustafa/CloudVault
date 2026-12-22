namespace CloudVault.Infrastructure.DependencyInjection;

using CloudVault.Application.Services;
using CloudVault.Domain.Contracts;
using CloudVault.Infrastructure.Configuration;
using CloudVault.Infrastructure.Persistence;
using CloudVault.Infrastructure.Security;
using CloudVault.Infrastructure.Sharing;
using CloudVault.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Modular dependency injection composition roots for CloudVault core layers.
/// Keeps CloudVault.Application free of external DI packages while allowing
/// headless tests and desktop hosts to validate the exact same service graph.
/// </summary>
public static class InfrastructureServiceRegistration
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddSingleton<OneTimeCodeManager>();
        services.AddSingleton<SessionService>();
        services.AddSingleton<FileManagerService>();
        return services;
    }

    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        string? dataRootOverride = null,
        Func<bool>? isArabicResolver = null,
        HttpMessageHandler? httpHandlerOverride = null)
    {
        // Core paths, independent Log/ and SQL/ diagnostics, SQLite EF Core, and maintenance
        services.AddSingleton(_ => string.IsNullOrWhiteSpace(dataRootOverride)
            ? new LocalPaths()
            : new LocalPaths(dataRootOverride));
        services.AddSingleton(sp => new SqlFileLogger(sp.GetRequiredService<LocalPaths>()));
        services.AddSingleton(sp => new AppFileLogger(sp.GetRequiredService<LocalPaths>()));
        services.AddSingleton<ICloudVaultDbContextFactory>(sp =>
            new SqliteDbContextFactory(
                sp.GetRequiredService<LocalPaths>().DatabasePath,
                sp.GetRequiredService<SqlFileLogger>()));
        services.AddSingleton<LocalDatabaseMaintenanceService>();
        services.AddSingleton<ILocalDatabaseMaintenance>(sp =>
            sp.GetRequiredService<LocalDatabaseMaintenanceService>());
        services.AddSingleton<IAppPreferencesStore>(sp =>
            sp.GetRequiredService<LocalDatabaseMaintenanceService>());
        services.AddSingleton<ISqlDiagnosticsService, SqlDiagnosticsService>();

        // Security primitives (DPAPI, PBKDF2-SHA256, master key)
        services.AddSingleton<ISecretProtector, DpapiSecretProtector>();
        services.AddSingleton<IPasswordHasher>(_ => new Pbkdf2PasswordHasher());
        services.AddSingleton<ITokenStore>(sp => new SecureTokenStore(
            sp.GetRequiredService<ISecretProtector>(),
            sp.GetRequiredService<LocalPaths>().DataRootPath));
        services.AddSingleton(sp => new LocalMasterKeyProvider(
            sp.GetRequiredService<LocalPaths>().DataRootPath,
            sp.GetRequiredService<ISecretProtector>()));

        // Single reusable HttpClient for Telegram Bot API operations
        services.AddSingleton(_ => httpHandlerOverride is null
            ? new HttpClient { Timeout = TimeSpan.FromMinutes(10) }
            : new HttpClient(httpHandlerOverride, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(10) });

        // Sole storage provider: Direct Telegram Bot API (AES-256-GCM + DPAPI credentials)
        services.AddSingleton<IStorageProvider, TelegramStorageProvider>();
        services.AddSingleton<IStorageProviderRouter, StorageProviderRouter>();
        services.AddSingleton<IStorageSettingsService, StorageSettingsService>();
        services.AddSingleton<ISmartShareService, LocalSmartShareService>();

        // Multi-device security & presence
        var arabicCheck = isArabicResolver ?? (() => false);
        services.AddSingleton<IDevicePresenceService>(sp => new DevicePresenceService(
            sp.GetRequiredService<LocalPaths>(),
            sp.GetRequiredService<ISecretProtector>(),
            sp.GetRequiredService<ICloudVaultDbContextFactory>(),
            sp.GetRequiredService<HttpClient>(),
            arabicCheck));
        services.AddSingleton<IVaultSyncService>(sp => new TelegramManifestSyncService(
            sp.GetRequiredService<HttpClient>(),
            sp.GetRequiredService<ICloudVaultDbContextFactory>(),
            sp.GetRequiredService<ISecretProtector>(),
            sp.GetRequiredService<LocalMasterKeyProvider>(),
            sp.GetRequiredService<IDevicePresenceService>(),
            sp.GetRequiredService<LocalPaths>(),
            sp.GetRequiredService<TransferHistoryRepository>()));
        services.AddSingleton<IRemotePairingService>(sp => new TelegramPairingAndBackupService(
            sp.GetRequiredService<HttpClient>(),
            sp.GetRequiredService<ICloudVaultDbContextFactory>(),
            sp.GetRequiredService<ISecretProtector>(),
            sp.GetRequiredService<LocalMasterKeyProvider>(),
            sp.GetRequiredService<ILocalDatabaseMaintenance>(),
            sp.GetRequiredService<LocalPaths>(),
            historyRepo: sp.GetRequiredService<TransferHistoryRepository>()));

        // Decomposed catalog, transfer history, integrity, and local auth
        services.AddSingleton<CatalogWriteLock>();
        services.AddSingleton<TransferHistoryRepository>();
        services.AddSingleton<FileIntegrityService>();
        services.AddSingleton<IDeduplicationIntegrityService>(sp => sp.GetRequiredService<FileIntegrityService>());
        services.AddSingleton<FileCatalogService>();
        services.AddSingleton<IFileCatalogService>(sp => sp.GetRequiredService<FileCatalogService>());
        services.AddSingleton<ILocalAuthService, LocalAuthService>();

        return services;
    }
}
