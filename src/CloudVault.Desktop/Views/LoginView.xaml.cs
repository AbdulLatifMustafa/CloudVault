namespace CloudVault.Desktop.Views;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CloudVault.Desktop.ViewModels;

public partial class LoginView : UserControl
{
    public LoginView() => InitializeComponent();

    private async void VerifyBotToken_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        await vm.VerifyBotTokenStepCommand.ExecuteAsync(SetupBotTokenBox.Password);
        SetupBotTokenBox.Clear();
    }

    private async void SetupToken_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm)
        {
            await vm.VerifyBotTokenStepCommand.ExecuteAsync(SetupBotTokenBox.Password);
            SetupBotTokenBox.Clear();
        }
    }

    private async void OtpBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm)
            await vm.VerifyBotOtpCommand.ExecuteAsync(null);
    }

    private async void OfflineKey_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm)
            await vm.LoginWithOfflineKeyCommand.ExecuteAsync(null);
    }

    private async void RestoreVault_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        await vm.RestoreVaultFromLoginCommand.ExecuteAsync(RestoreBotTokenBox.Password);
        RestoreBotTokenBox.Clear();
    }

    private void Bg_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is Grid) Window.GetWindow(this)?.DragMove();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is { } w) w.WindowState = WindowState.Minimized;
    }

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is { } w)
            w.WindowState = w.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Window.GetWindow(this)?.Close();
}
