namespace CloudVault.Desktop;

using System.Collections.Specialized;
using System.Windows;
using CloudVault.Application.Services;
using CloudVault.Desktop.Services;
using CloudVault.Desktop.ViewModels;
using CloudVault.Domain.Contracts;
using CloudVault.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

public partial class App : System.Windows.Application
{
    private SingleInstanceService? _singleInstance;
    private TrayCoordinator? _tray;
    private MainWindow? _mainWindow;
    private MainViewModel? _mainViewModel;
    private NotifyCollectionChangedEventHandler? _onTransfersChanged;
    private bool _isShuttingDown;

    public ServiceProvider? Services { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        // 1. Reliable Single Instance enforcement before heavy DI initialization
        _singleInstance = new SingleInstanceService();
        if (!_singleInstance.TryAcquireOrSignalExisting())
        {
            _singleInstance.Dispose();
            _singleInstance = null;
            Shutdown(0);
            return;
        }

        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        var sc = new ServiceCollection();
        sc.AddCloudVaultServices();

        Services = sc.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        var prefs = Services.GetRequiredService<PreferencesService>();
        _mainViewModel = Services.GetRequiredService<MainViewModel>();
        _tray = Services.GetRequiredService<TrayCoordinator>();
        _tray.Initialize();

        // Sync Windows startup entry asynchronously off the UI thread (keeps registry clean/non-duplicate)
        _ = _tray.SyncStartupRegistrationAsync();

        // Wire event-driven transfer count updates to tray tooltip/menu (zero polling, cleanly unsubscribed on exit)
        _onTransfersChanged = (_, _) => _tray?.UpdateTransferCounts(
            _mainViewModel?.ActiveUploadsCount ?? 0,
            _mainViewModel?.ActiveDownloadsCount ?? 0);
        _mainViewModel.ActiveUploads.CollectionChanged += _onTransfersChanged;
        _mainViewModel.ActiveDownloads.CollectionChanged += _onTransfersChanged;

        _mainWindow = Services.GetRequiredService<MainWindow>();
        MainWindow = _mainWindow;

        _tray.OpenRequested += RestoreAndActivateMainWindow;
        _tray.SettingsRequested += OpenSettingsFromTray;
        _tray.ExitRequested += RequestControlledExit;
        _singleInstance.StartListening(() => Dispatcher.BeginInvoke(RestoreAndActivateMainWindow));

        var startMinimized = (StartupCommandBuilder.HasMinimizedArgument(e.Args) || prefs.Current.StartMinimizedToTray)
            && _tray.IsTrayAvailable;

        if (startMinimized)
        {
            _ = _mainViewModel.InitializeAsync();
            Services.GetService<AppFileLogger>()?.Write("INFO", "Lifecycle", "CloudVault started minimized to System Tray.");
        }
        else
        {
            _mainWindow.Show();
        }
    }

    public void RestoreAndActivateMainWindow()
    {
        if (_isShuttingDown || _mainWindow is null) return;
        _mainWindow.RestoreFromHiddenOrMinimized();
    }

    private void OpenSettingsFromTray()
    {
        RestoreAndActivateMainWindow();
        _mainViewModel?.OpenSettingsCategoryCommand.Execute("General");
    }

    public void RequestControlledExit()
    {
        if (_isShuttingDown) return;
        _isShuttingDown = true;

        // Safely cancel any active uploads/downloads so incomplete transfers are never reported as completed
        if (_mainViewModel is not null)
        {
            foreach (var t in _mainViewModel.ActiveUploads.ToArray())
            {
                try { t.Cts?.Cancel(); } catch { }
            }
            foreach (var t in _mainViewModel.ActiveDownloads.ToArray())
            {
                try { t.Cts?.Cancel(); } catch { }
            }
        }

        try { Services?.GetService<AppFileLogger>()?.Write("INFO", "Lifecycle", "Controlled application shutdown initiated."); } catch { }
        try { _mainWindow?.MarkExplicitExit(); } catch { }
        try { _mainWindow?.Close(); } catch { }

        Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _isShuttingDown = true;

        // Unsubscribe all event handlers cleanly before disposal
        if (_mainViewModel is not null && _onTransfersChanged is not null)
        {
            _mainViewModel.ActiveUploads.CollectionChanged -= _onTransfersChanged;
            _mainViewModel.ActiveDownloads.CollectionChanged -= _onTransfersChanged;
        }
        _onTransfersChanged = null;

        if (_tray is not null)
        {
            _tray.OpenRequested -= RestoreAndActivateMainWindow;
            _tray.SettingsRequested -= OpenSettingsFromTray;
            _tray.ExitRequested -= RequestControlledExit;
        }

        try { Services?.GetService<ISmartShareService>()?.RevokeAll(); } catch { }
        try { Services?.GetService<ISqlDiagnosticsService>()?.ApplyRetentionCleanup(); } catch { }
        try { Services?.GetService<AppFileLogger>()?.Write("INFO", "Lifecycle", "CloudVault exited cleanly."); } catch { }

        _tray?.Dispose();
        _tray = null;

        _singleInstance?.Dispose();
        _singleInstance = null;

        _mainViewModel = null;
        _mainWindow = null;

        Services?.Dispose();
        Services = null;

        base.OnExit(e);
    }
}
