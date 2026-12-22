using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace MouseLens.App.Infrastructure;

/// <summary>Thin DWM wrapper: dark frame, Win11 rounded corners, border tint and Mica backdrop.</summary>
internal static class WindowEffects
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMWCP_ROUND = 2;
    private const int DWMSBT_MAINWINDOW = 2; // Mica
    private const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);

    private const int GWL_STYLE = -16;
    private const int WS_SYSMENU = 0x00080000;
    private const int WM_STYLECHANGING = 0x007C;

    private const int SM_CXSIZEFRAME = 32;
    private const int SM_CYSIZEFRAME = 33;
    private const int SM_CXPADDEDBORDER = 92;

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS { public int Left, Right, Top, Bottom; }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    /// <summary>Mica needs Windows 11 22H2 (build 22621) for DWMWA_SYSTEMBACKDROP_TYPE.</summary>
    public static bool IsMicaSupported => Environment.OSVersion.Version.Build >= 22621;

    public static void ApplyFrame(IntPtr hwnd, Color border)
    {
        int dark = 1;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        int corner = DWMWCP_ROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        int colorRef = border.R | (border.G << 8) | (border.B << 16);
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref colorRef, sizeof(int));
    }

    /// <summary>Turns on Mica behind a transparent WPF client area. Returns false if unavailable.</summary>
    public static bool TryEnableMica(IntPtr hwnd)
    {
        if (!IsMicaSupported) return false;
        var source = HwndSource.FromHwnd(hwnd);
        if (source?.CompositionTarget == null) return false;

        source.CompositionTarget.BackgroundColor = Colors.Transparent;
        var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        DwmExtendFrameIntoClientArea(hwnd, ref margins);
        int backdrop = DWMSBT_MAINWINDOW;
        return DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int)) == 0;
    }

    /// <summary>
    /// Mica needs the DWM frame extended over the whole client area, and DWM then paints the
    /// native caption into that glass, where it shows through our translucent title bar:
    /// the min / max / close glyphs (gone once the window has no WS_SYSMENU) and, while the
    /// window is active, a lighter caption-height band (gone with the caption colour set to NONE).
    /// The system menu itself still exists: call <see cref="KeepNativeCaptionHidden"/> from the
    /// window hook so WPF cannot add the style back, and show the menu with SystemCommands.
    /// </summary>
    public static void HideNativeCaption(IntPtr hwnd)
    {
        int none = DWMWA_COLOR_NONE;
        DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref none, sizeof(int));

        long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
        if ((style & WS_SYSMENU) != 0)
            SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style & ~WS_SYSMENU));
    }

    /// <summary>WM_STYLECHANGING filter that keeps WS_SYSMENU off. Returns true if it handled the message.</summary>
    public static bool KeepNativeCaptionHidden(int msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg != WM_STYLECHANGING || wParam.ToInt32() != GWL_STYLE) return false;
        // STYLESTRUCT { DWORD styleOld; DWORD styleNew; }
        int styleNew = Marshal.ReadInt32(lParam, 4);
        if ((styleNew & WS_SYSMENU) != 0)
            Marshal.WriteInt32(lParam, 4, styleNew & ~WS_SYSMENU);
        return false; // let the change proceed (minus WS_SYSMENU)
    }

    /// <summary>
    /// A maximised WindowChrome window overhangs the monitor by the resize frame; this is the
    /// inset (in DIPs) that keeps content on-screen.
    /// </summary>
    public static Thickness MaximizedInset(Visual visual)
    {
        var dpi = VisualTreeHelper.GetDpi(visual);
        double x = (GetSystemMetrics(SM_CXSIZEFRAME) + GetSystemMetrics(SM_CXPADDEDBORDER)) / dpi.DpiScaleX;
        double y = (GetSystemMetrics(SM_CYSIZEFRAME) + GetSystemMetrics(SM_CXPADDEDBORDER)) / dpi.DpiScaleY;
        return new Thickness(x, y, x, y);
    }
}
