using System.Windows.Controls;
using System.Windows.Input;

namespace MouseLens.App.Views;

public partial class LabView : UserControl
{
    public LabView() => InitializeComponent();

    // The pad is only a target: presses are counted from Raw Input on its own thread. Swallowing
    // them here keeps side buttons, middle-click and focus changes from doing anything else.
    private void OnPadMouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;
    private void OnPadMouseUp(object sender, MouseButtonEventArgs e) => e.Handled = true;
}
