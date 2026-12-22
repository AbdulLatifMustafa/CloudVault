namespace CloudVault.Desktop.Views;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

public partial class TransferCenterView : UserControl
{
    public TransferCenterView() => InitializeComponent();

    private void UploadMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.ContextMenu is { } menu)
        {
            menu.PlacementTarget = btn;
            menu.Placement = PlacementMode.Bottom;
            menu.DataContext = DataContext;
            menu.IsOpen = true;
        }
    }
}
