using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Shell;
using System.Windows.Media;
using MouseLens.App.Infrastructure;
using MouseLens.App.ViewModels;

namespace MouseLens.App;

/// <summary>
/// View shell only: window chrome, DWM effects and Win32 message plumbing. All behaviour lives
/// in <see cref="MainViewModel"/>.
/// </summary>
public partial class MainWindow : Window
{
    private const int WM_INPUT = 0x00FF;
    private const int WM_DEVICECHANGE = 0x0219;
    private const int DBT_DEVNODES_CHANGED = 0x0007;
    private const int DBT_DEVICEARRIVAL = 0x8000;
    private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;

    private readonly MainViewModel _vm;
    private readonly bool _allowMica;
    private bool _micaOn;

    public MainWindow(MainViewModel vm, bool allowMica)
    {
        _vm = vm;
        _allowMica = allowMica;
        InitializeComponent();
        // Mica needs the DWM frame extended over the client area (see the XAML note on ClearType).
        if (allowMica && WindowEffects.IsMicaSupported)
            WindowChrome.GetWindowChrome(this).GlassFrameThickness = new Thickness(-1);
        DataContext = vm;
        SourceInitialized += OnSourceInitialized;
        StateChanged += (_, _) => SyncWindowState();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        WindowEffects.ApplyFrame(hwnd, Color.FromRgb(0x2A, 0x2D, 0x33));

        if (_allowMica && WindowEffects.TryEnableMica(hwnd))
        {
            // Mica shows through a translucent base; surfaces are alpha layers, so the ramp holds.
            Background = Brushes.Transparent;
            Root.Background = new SolidColorBrush((Color)FindResource("BaseMicaTintColor"));
            WindowEffects.HideNativeCaption(hwnd);
            _micaOn = true;
        }

        HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
        _vm.Lab.Attach(hwnd);
        SyncWindowState();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_micaOn) WindowEffects.KeepNativeCaptionHidden(msg, wParam, lParam);

        if (msg == WM_INPUT)
        {
            _vm.Lab.ProcessInput(msg, lParam);
        }
        else if (msg == WM_DEVICECHANGE)
        {
            int evt = wParam.ToInt32();
            if (evt is DBT_DEVNODES_CHANGED or DBT_DEVICEARRIVAL or DBT_DEVICEREMOVECOMPLETE)
                _vm.NotifyDevicesChanged();
        }
        return IntPtr.Zero;
    }

    private void SyncWindowState()
    {
        bool max = WindowState == WindowState.Maximized;
        Root.Margin = max ? WindowEffects.MaximizedInset(this) : new Thickness(0);
        MaximizeIcon.Data = (Geometry)FindResource(max ? "Icon.Restore" : "Icon.Maximize");
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        bool typing = Keyboard.FocusedElement is TextBox;

        // Without WS_SYSMENU (see WindowEffects.HideNativeCaption) Windows no longer opens
        // the system menu on Alt+Space, so open it ourselves under the brand mark.
        // Key.System means the key arrived as WM_SYSKEYDOWN, i.e. with Alt held.
        if (e.Key == Key.System && e.SystemKey == Key.Space
            && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Windows)) == 0)
        {
            ShowSystemMenuAt(new Point(12, 40));
            e.Handled = true;
            return;
        }

        // Space starts / stops distance counting without moving the mouse to a button.
        if (e.Key == Key.Space && _vm.IsLabTab && !typing && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (!e.IsRepeat) _vm.Lab.ToggleCounting();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && !typing)
        {
            if (_vm.IsLabTab && _vm.Lab.IsCounting) _vm.Lab.CancelCounting();
            else if (_vm.Toast.IsOpen) _vm.Toast.Dismiss();
            else Keyboard.ClearFocus();
            e.Handled = true;
            return;
        }

        base.OnPreviewKeyDown(e);
    }

    private void AppMenuButton_Click(object sender, RoutedEventArgs e) => OpenMenu(AppMenuButton);

    internal static void OpenMenu(FrameworkElement anchor, ContextMenu? menu = null)
    {
        menu ??= anchor.ContextMenu;
        if (menu == null) return;
        menu.PlacementTarget = anchor;
        menu.Placement = PlacementMode.Bottom;
        menu.HorizontalOffset = 0;
        menu.VerticalOffset = 4;
        menu.IsOpen = true;
    }

    private void ShowSystemMenuAt(Point local)
    {
        // SystemCommands wants logical screen coordinates; PointToScreen returns device pixels.
        var dpi = VisualTreeHelper.GetDpi(this);
        var screen = PointToScreen(local);
        SystemCommands.ShowSystemMenu(this, new Point(screen.X / dpi.DpiScaleX, screen.Y / dpi.DpiScaleY));
    }

    private void ToastHost_MouseEnter(object sender, MouseEventArgs e) => _vm.Toast.Pause();
    private void ToastHost_MouseLeave(object sender, MouseEventArgs e) => _vm.Toast.Resume();

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
