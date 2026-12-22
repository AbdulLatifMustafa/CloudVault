namespace CloudVault.Desktop.Services;

using CloudVault.Desktop.ViewModels;
using CloudVault.Infrastructure.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>
/// Centralized DI composition root for CloudVault Desktop.
/// Separates Application, Infrastructure, and Desktop lifetimes cleanly.
/// </summary>
public static class ServiceRegistration
{
    public static IServiceCollection AddCloudVaultServices(this IServiceCollection services)
    {
        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.AddDebug();
            builder.SetMinimumLevel(LogLevel.Information);
        });

        services.AddInfrastructure(isArabicResolver: ResolveIsArabic);
        services.AddApplication();
        services.AddDesktop();
        return services;
    }

    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        string? dataRootOverride = null,
        Func<bool>? isArabicResolver = null,
        System.Net.Http.HttpMessageHandler? httpHandlerOverride = null)
        => InfrastructureServiceRegistration.AddInfrastructure(services, dataRootOverride, isArabicResolver, httpHandlerOverride);

    public static IServiceCollection AddApplication(this IServiceCollection services)
        => InfrastructureServiceRegistration.AddApplication(services);

    public static IServiceCollection AddDesktop(this IServiceCollection services)
    {
        services.AddSingleton<PreferencesService>();
        services.AddSingleton<IThemeService, ThemeService>();
        services.AddSingleton<ICultureService, CultureService>();
        services.AddSingleton<IFlowDirectionService, FlowDirectionService>();
        services.AddSingleton<ILocalizationService, LocalizationService>();
        services.AddSingleton<IAdaptiveLayoutService, AdaptiveLayoutService>();
        services.AddSingleton<IAccessibilityService, AccessibilityService>();
        services.AddSingleton<ITransferSettingsService, TransferSettingsService>();
        services.AddSingleton<IBandwidthManager, BandwidthManager>();
        services.AddSingleton<ITransferPriorityService, TransferPriorityService>();
        services.AddSingleton<ITransferScheduler, TransferScheduler>();
        services.AddSingleton<ITransferMetricsService, TransferMetricsService>();
        services.AddSingleton<TransferService>();
        services.AddSingleton<WindowsStartupService>();
        services.AddSingleton<NativeTrayIconService>();
        services.AddSingleton<TrayCoordinator>();

        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MainWindow>();
        return services;
    }

    private static bool ResolveIsArabic()
    {
        var current = System.Windows.Application.Current;
        if (current is App app && app.Services is not null)
        {
            return app.Services.GetService<ILocalizationService>()?
                .CurrentLanguage.StartsWith("ar", StringComparison.OrdinalIgnoreCase) == true;
        }
        return false;
    }
}
