using System.Windows;
using System.Windows.Controls;

namespace MouseLens.App.Views;

public partial class DeviceCardView : UserControl
{
    public DeviceCardView() => InitializeComponent();

    private void MoreButton_Click(object sender, RoutedEventArgs e) =>
        MainWindow.OpenMenu(MoreButton, Card.ContextMenu);
}
