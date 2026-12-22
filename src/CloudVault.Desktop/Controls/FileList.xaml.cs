namespace CloudVault.Desktop.Controls;

using System.Windows.Controls;
using System.Windows.Input;
using CloudVault.Desktop.Models;
using CloudVault.Desktop.ViewModels;

public partial class FileList : UserControl
{
    public FileList() => InitializeComponent();

    private void Grid_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not MainViewModel vm || vm.SelectedItem is not ExplorerItem item) return;
        if (item.IsFolder) vm.OpenFolderCommand.Execute(item.FullPath);
        else vm.LoadPreviewCommand.Execute(item.File);
    }
}
