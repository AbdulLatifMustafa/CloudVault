namespace CloudVault.Desktop.Views;

using System.Windows;
using System.Windows.Controls;
using CloudVault.Desktop.ViewModels;

public partial class SettingsPanel : UserControl
{
    public SettingsPanel() => InitializeComponent();

    private async void ChangePassword_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        await vm.ChangePasswordCommand.ExecuteAsync((CurrentPwdBox.Password, NewPwdBox.Password));
        CurrentPwdBox.Clear();
        NewPwdBox.Clear();
    }

    private async void GenerateRecoveryKey_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        await vm.RegenerateRecoveryKeyCommand.ExecuteAsync("");
    }

    private void CopyRecoveryKey_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || string.IsNullOrWhiteSpace(vm.GeneratedRecoveryKey)) return;
        Clipboard.SetText(vm.GeneratedRecoveryKey);
        vm.StatusMessage = "Recovery key copied to clipboard.";
    }

    private void CopyShamirShareC_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || string.IsNullOrWhiteSpace(vm.GeneratedShamirShareC)) return;
        Clipboard.SetText(vm.GeneratedShamirShareC);
        vm.StatusMessage = vm.IsArabic ? "تم نسخ الجزء الاحتياطي C." : "Shamir Share C copied to clipboard.";
    }

    private async void SaveTelegram_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        await vm.SaveTelegramSettingsCommand.ExecuteAsync((TgTokenBox.Password, TgApiHashBox.Password));
        TgTokenBox.Clear();
        TgApiHashBox.Clear();
    }

    private async void DiscoverChats_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        await vm.DiscoverTelegramChatsCommand.ExecuteAsync(TgTokenBox.Password);
    }

    private async void SendKeyToBot_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        await vm.SendRecoveryKeyToBotCommand.ExecuteAsync(("", TgTokenBox.Password));
    }

    private async void UploadCloudBackup_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        await vm.UploadEncryptedBackupToTelegramCommand.ExecuteAsync(CloudBackupKeyBox.Password);
        CloudBackupKeyBox.Clear();
    }

    private async void RestoreCloudBackup_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        await vm.RestoreEncryptedBackupFromTelegramCommand.ExecuteAsync((TgTokenBox.Password, CloudBackupKeyBox.Password));
        CloudBackupKeyBox.Clear();
    }

    private void ToggleApiGuide_Click(object sender, RoutedEventArgs e)
    {
        ApiGuideCallout.Visibility = ApiGuideCallout.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void OpenMyTelegramOrg_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://my.telegram.org") { UseShellExecute = true });
        }
        catch { }
    }

    private void CopyDockerBotApi_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var apiId = string.IsNullOrWhiteSpace(vm.TelegramApiIdInput) ? "YOUR_API_ID" : vm.TelegramApiIdInput.Trim();
        var cmd = $"docker run -d -p 8081:8081 --name telegram-bot-api -e TELEGRAM_API_ID={apiId} -e TELEGRAM_API_HASH=YOUR_API_HASH aiogram/telegram-bot-api:latest --local";
        Clipboard.SetText(cmd);
        vm.StatusMessage = vm.IsArabic
            ? "تم نسخ أمر Docker لتشغيل خادم Bot API المحلي (استبدل YOUR_API_HASH)."
            : "Copied Docker command for Local Bot API Server (replace YOUR_API_HASH).";
    }
}
