namespace CloudVault.Desktop.Controls;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CloudVault.Desktop.ViewModels;

public partial class AppLockOverlay : UserControl
{
    public AppLockOverlay() => InitializeComponent();

    private async void Unlock_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        await vm.UnlockAppCommand.ExecuteAsync(UnlockPwdBox.Password);
        UnlockPwdBox.Clear();
    }

    private async void UnlockPwd_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not MainViewModel vm) return;
        await vm.UnlockAppCommand.ExecuteAsync(UnlockPwdBox.Password);
        UnlockPwdBox.Clear();
    }
}
