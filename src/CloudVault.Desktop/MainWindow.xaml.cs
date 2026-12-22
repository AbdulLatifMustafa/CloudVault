namespace CloudVault.Desktop;

using System.ComponentModel;
using System.Windows;
using CloudVault.Application.Services;
using CloudVault.Desktop.Services;
using CloudVault.Desktop.ViewModels;
using CloudVault.Infrastructure.Persistence;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly TrayCoordinator _tray;
    private readonly AppFileLogger? _appLogger;
    private bool _isExplicitExit;
    private bool _isHandlingClose;
    private WindowState _lastNonMinimizedState = WindowState.Maximized;

    public MainWindow(MainViewModel vm, TrayCoordinator tray, AppFileLogger? appLogger = null)
    {
        InitializeComponent();
        _vm = vm;
        _tray = tray;
        _appLogger = appLogger;
        DataContext = vm;

        // Apply WorkArea bounds immediately so WindowChrome never overlaps the Windows Taskbar on first paint.
        ApplyMaximizedBounds();
        StateChanged += Window_StateChanged;

        Loaded += async (_, _) =>
        {
            ApplyMaximizedBounds();
            var effectiveWidth = ActualWidth > 0 ? ActualWidth : SystemParameters.WorkArea.Width;
            _vm.UpdateViewportWidth(effectiveWidth);
            await _vm.InitializeAsync();
        };
    }

    public void RestoreFromHiddenOrMinimized()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized)
            WindowState = _lastNonMinimizedState;
        ApplyMaximizedBounds();
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    public void MarkExplicitExit() => _isExplicitExit = true;

    protected override void OnClosing(CancelEventArgs e)
    {
        // Guard against repeated rapid clicks on the X button.
        if (_isHandlingClose)
        {
            e.Cancel = true;
            return;
        }

        _isHandlingClose = true;
        try
        {
            var action = _tray.EvaluateWindowClose(_isExplicitExit);
            if (action is WindowCloseAction.MinimizeToTray or WindowCloseAction.HideToBackground)
            {
                e.Cancel = true;
                Hide();
                _appLogger?.Write("INFO", "Lifecycle", $"Main window hidden ({action}); background operations continue.");
                return;
            }

            base.OnClosing(e);
            if (System.Windows.Application.Current is App app && !_isExplicitExit)
            {
                app.RequestControlledExit();
            }
        }
        finally
        {
            _isHandlingClose = false;
        }
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState != WindowState.Minimized)
            _lastNonMinimizedState = WindowState;
        ApplyMaximizedBounds();
    }

    private void ApplyMaximizedBounds()
    {
        if (WindowState == WindowState.Maximized)
        {
            var work = SystemParameters.WorkArea;
            MaxHeight = work.Height + 14;
            MaxWidth = work.Width + 14;
            RootBorder.Padding = new Thickness(7, 7, 7, 7);
            RootBorder.BorderThickness = new Thickness(0);
        }
        else
        {
            MaxHeight = double.PositiveInfinity;
            MaxWidth = double.PositiveInfinity;
            RootBorder.Padding = new Thickness(0);
            RootBorder.BorderThickness = new Thickness(1);
        }
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        _vm.UpdateViewportWidth(e.NewSize.Width);
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!_vm.IsAuthenticated) return;
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            _vm.UploadDroppedFiles(files);
        }
    }
}
