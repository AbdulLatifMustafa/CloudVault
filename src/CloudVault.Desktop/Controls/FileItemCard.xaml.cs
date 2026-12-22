namespace CloudVault.Desktop.Controls;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CloudVault.Desktop.Models;
using CloudVault.Desktop.ViewModels;

public partial class FileItemCard : UserControl
{
    public FileItemCard() => InitializeComponent();

    private MainViewModel? ViewModel => Window.GetWindow(this)?.DataContext as MainViewModel;

    private void Card_Click(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not ExplorerItem item || ViewModel is null) return;
        if (e.ClickCount == 2)
        {
            if (item.IsFolder) ViewModel.OpenFolderCommand.Execute(item.FullPath);
            else ViewModel.LoadPreviewCommand.Execute(item.File);
            return;
        }

        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        ViewModel.SelectItemWithMulti(item, ctrl);
    }

    private void MenuDownload_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is ExplorerItem item) ViewModel?.DownloadItemCommand.Execute(item);
    }

    private void MenuShare_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is ExplorerItem item) ViewModel?.ShareFileViaBotCommand.Execute(item);
    }

    private void MenuStream_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is ExplorerItem item) ViewModel?.StreamMediaNowCommand.Execute(item);
    }

    private void MenuSmartShare_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is ExplorerItem item) ViewModel?.CreateSmartShareLinkCommand.Execute(item);
    }

    private void MenuDetails_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is ExplorerItem item && ViewModel is { } vm)
        {
            vm.SelectItemWithMulti(item, false);
            vm.LoadPreviewCommand.Execute(item.File);
        }
    }

    private void MenuFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is ExplorerItem item) ViewModel?.ToggleFavoriteCommand.Execute(item);
    }

    private void MenuRename_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is ExplorerItem item) ViewModel?.PromptRenameCommand.Execute(item);
    }

    private void MenuCopy_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is ExplorerItem item) ViewModel?.CopyItemLinkCommand.Execute(item);
    }

    private void MenuDelete_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is ExplorerItem item) ViewModel?.PromptDeleteCommand.Execute(item);
    }
}
