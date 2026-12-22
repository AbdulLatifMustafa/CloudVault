namespace CloudVault.Desktop.Controls;

using System.Windows;
using System.Windows.Controls;
using CloudVault.Desktop.Models;
using CloudVault.Desktop.ViewModels;

public partial class FileColumns : UserControl
{
    public FileColumns() => InitializeComponent();

    private void Item_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ExplorerItem item } && Window.GetWindow(this)?.DataContext is MainViewModel vm)
        {
            if (item.IsFolder) vm.OpenFolderCommand.Execute(item.FullPath);
            else vm.SelectItemWithMulti(item, false);
        }
    }
}
