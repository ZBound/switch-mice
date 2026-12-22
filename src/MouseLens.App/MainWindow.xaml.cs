using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using MouseLens.Core.Models;
using MouseLens.Core.RawInput;
using MouseLens.Core.Services;

namespace MouseLens.App;

public partial class MainWindow : Window
{
    private const int WM_DEVICECHANGE = 0x0219;
    private const int DBT_DEVNODES_CHANGED = 0x0007;

    // Win32 DWM attributes for seamless dark title bar & Win11 rounded corners
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private readonly MouseManager _manager = new();
    private readonly RawInputLab _rawLab = new();
    private readonly DispatcherTimer _labTimer;
    private readonly DispatcherTimer _hotplugDebounce;
    private readonly DispatcherTimer _toastTimer;
    private List<MouseDeviceState> _devices = new();

    public MainWindow()
    {
        InitializeComponent();

        DbCountText.Text = $"{_manager.DatabaseDeviceCount} 款设备库";

        _labTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _labTimer.Tick += (_, _) => RenderLabView();

        _hotplugDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
        _hotplugDebounce.Tick += (_, _) =>
        {
            _hotplugDebounce.Stop();
            ScanAndRender("检测到 USB 外设变动，已自动刷新");
        };

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            StatusBanner.Visibility = Visibility.Collapsed;
        };

        SourceInitialized += (_, _) => ApplyDarkTitleBar();
        Loaded += MainWindow_Loaded;
    }

    private void ApplyDarkTitleBar()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        int useDark = 1;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int));

        // Exact match for #0B0F15 in COLORREF (0x00BBGGRR)
        int captionColor = 0x00150F0B;
        DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref captionColor, sizeof(int));

        // Subtle #1F2937 window border
        int borderColor = 0x0037291F;
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));

        int roundCorner = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref roundCorner, sizeof(int));
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
        _rawLab.Register(hwnd);
        ScanAndRender();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5)
            ScanAndRender("已刷新全部已连接鼠标");
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x00FF) // WM_INPUT
        {
            _rawLab.ProcessWindowMessage(msg, lParam);
        }
        else if (msg == WM_DEVICECHANGE && wParam.ToInt32() == DBT_DEVNODES_CHANGED)
        {
            _hotplugDebounce.Stop();
            _hotplugDebounce.Start();
        }
        return IntPtr.Zero;
    }

    private void ScanAndRender(string? bannerMsg = null)
    {
        var winPtr = WindowsPointerService.Read();
        WinPointerText.Text = $"Windows 指针: {winPtr.ScaleLabel}  ·  加速: {(winPtr.EnhancePointerPrecision ? "开（建议关）" : "已关闭")}";

        _devices = _manager.ScanConnectedMice();
        RenderDeviceCards();

        FooterRightText.Text = $"已检测到 {_devices.Count} 只鼠标 · v1.0";
        if (!string.IsNullOrWhiteSpace(bannerMsg))
            ShowBanner(bannerMsg, isError: false);
    }

    private void RenderDeviceCards()
    {
        DevicesPanel.Children.Clear();

        if (_devices.Count == 0)
        {
            DevicesPanel.Children.Add(new Border
            {
                Background = (Brush)FindResource("SurfaceBrush"),
                BorderBrush = (Brush)FindResource("BorderSubtle"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(28),
                Child = new TextBlock
                {
                    Text = "未检测到已连接的物理鼠标，请插入鼠标或按 F5 刷新。",
                    Foreground = (Brush)FindResource("TextSecondary"),
                    FontSize = 13,
                    HorizontalAlignment = HorizontalAlignment.Center
                }
            });
            return;
        }

        foreach (var dev in _devices)
            DevicesPanel.Children.Add(BuildDeviceCard(dev));
    }

    private UIElement BuildDeviceCard(MouseDeviceState dev)
    {
        var card = new Border
        {
            Background = (Brush)FindResource("SurfaceBrush"),
            BorderBrush = (Brush)FindResource("BorderSubtle"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(18, 15, 18, 16),
            Margin = new Thickness(0, 0, 0, 12)
        };

        var root = new StackPanel();
        card.Child = root;

        // 1. Header row: Name + Pills + Restore button
        var topDock = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var titleBlock = new StackPanel();

        var nameRow = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        nameRow.Children.Add(new TextBlock
        {
            Text = $"{dev.Brand} {dev.Model}".Trim(),
            FontSize = 15.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextPrimary"),
            Margin = new Thickness(0, 0, 10, 2)
        });
        nameRow.Children.Add(MakePill(dev.ConnectionType, "#112436", "#7DD3FC"));
        if (!string.IsNullOrWhiteSpace(dev.Sensor))
            nameRow.Children.Add(MakePill(dev.Sensor, "#1E1930", "#C4B5FD"));
        if (dev.BatteryPercent.HasValue)
        {
            string chg = dev.IsCharging == true ? " ⚡" : "";
            nameRow.Children.Add(MakePill($"{dev.BatteryPercent}%{chg}", "#10281E", "#6EE7B7"));
        }
        nameRow.Children.Add(MakePill(dev.VidPid, "#161E2A", "#64748B"));

        titleBlock.Children.Add(nameRow);
        titleBlock.Children.Add(new TextBlock
        {
            Text = $"{dev.ProtocolName}  ·  {dev.StatusNote}",
            FontSize = 11.5,
            Foreground = (Brush)FindResource("TextMuted"),
            Margin = new Thickness(0, 3, 0, 0)
        });

        DockPanel.SetDock(titleBlock, Dock.Left);
        topDock.Children.Add(titleBlock);

        if (dev.Capabilities.HasFlag(MouseCapabilities.WriteDpi) && _manager.HasInitialSnapshot(dev.Id))
        {
            var restoreBtn = new Button
            {
                Content = "还原打开前",
                Style = (Style)FindResource("FlatBtn"),
                VerticalAlignment = VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Right,
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 11.5
            };
            restoreBtn.Click += (_, _) =>
            {
                var (ok, msg, verified) = _manager.RestoreInitial(dev);
                ShowBanner($"[{dev.Model}] {msg}", !ok);
                if (ok && verified != null)
                {
                    ReplaceDeviceState(verified);
                    RenderDeviceCards();
                }
            };
            DockPanel.SetDock(restoreBtn, Dock.Right);
            topDock.Children.Add(restoreBtn);
        }

        root.Children.Add(topDock);

        // 2. Hero Metrics Bar (Recessed clean strip)
        var heroBorder = new Border
        {
            Background = (Brush)FindResource("SurfaceRecessedBrush"),
            BorderBrush = (Brush)FindResource("BorderSubtle"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 12)
        };

        var heroGrid = new Grid();
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        string dpiVal = dev.DpiX.HasValue
            ? (dev.DpiY.HasValue && dev.DpiY != dev.DpiX ? $"{dev.DpiX}/{dev.DpiY}" : $"{dev.DpiX}")
            : "需实测";
        var col0 = MakeHeroStat("当前 DPI", dpiVal, dev.DpiX.HasValue ? "DPI" : "", "#38BDF8", 24);
        Grid.SetColumn(col0, 0);
        heroGrid.Children.Add(col0);

        var col1 = MakeHeroStat("回报率", dev.PollingRateHz.HasValue ? $"{dev.PollingRateHz}" : "需实测", dev.PollingRateHz.HasValue ? "Hz" : "", "#F1F5F9", 20);
        Grid.SetColumn(col1, 1);
        heroGrid.Children.Add(col1);

        string thirdLabel = !string.IsNullOrWhiteSpace(dev.LiftOffDistance) ? "静默高度 (LOD)" : "当前档位";
        string thirdVal = !string.IsNullOrWhiteSpace(dev.LiftOffDistance)
            ? dev.LiftOffDistance!
            : (dev.ActiveStageIndex.HasValue && dev.EnabledStageCount.HasValue ? $"{dev.ActiveStageIndex.Value + 1} / {dev.EnabledStageCount.Value}" : "--");
        var col2 = MakeHeroStat(thirdLabel, thirdVal, "", "#CBD5E1", 18);
        Grid.SetColumn(col2, 2);
        heroGrid.Children.Add(col2);

        heroBorder.Child = heroGrid;
        root.Children.Add(heroBorder);

        // 3. Stage Pills (if multi-stage)
        if (dev.Capabilities.HasFlag(MouseCapabilities.DpiStages) && dev.DpiStages.Count > 0)
        {
            var stageRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 10), VerticalAlignment = VerticalAlignment.Center };
            stageRow.Children.Add(MakeSectionLabel("板载档位"));
            int count = Math.Min(dev.EnabledStageCount ?? dev.DpiStages.Count, dev.DpiStages.Count);
            for (int i = 0; i < count; i++)
            {
                int stageIdx = i;
                bool active = dev.ActiveStageIndex == stageIdx;
                var btn = new Button
                {
                    Content = $"{dev.DpiStages[i]}",
                    Style = (Style)FindResource(active ? "ChipActiveBtn" : "ChipBtn"),
                    Margin = new Thickness(0, 0, 5, 4)
                };
                btn.Click += (_, _) => ApplyPatch(dev, new MouseSettingsPatch { ActiveStageIndex = stageIdx });
                stageRow.Children.Add(btn);
            }
            root.Children.Add(stageRow);
        }

        // 4. Tactile DPI Stepper + Input + Polling Rate Chips
        if (dev.Capabilities.HasFlag(MouseCapabilities.WriteDpi))
        {
            var editRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8), VerticalAlignment = VerticalAlignment.Center };
            editRow.Children.Add(MakeSectionLabel("DPI 微调"));

            int curDpi = dev.DpiX ?? 1600;
            int step = dev.DpiStep > 0 ? dev.DpiStep : 50;

            var dpiBox = new TextBox
            {
                Text = curDpi.ToString(),
                Width = 70,
                Style = (Style)FindResource("DarkInput"),
                Margin = new Thickness(0, 0, 4, 4)
            };

            void CommitDpi(int target)
            {
                target = Math.Clamp(target, 50, dev.MaxDpi);
                ApplyPatch(dev, new MouseSettingsPatch { Dpi = target });
            }

            var minusBtn = new Button { Content = $"-{step}", Style = (Style)FindResource("ChipBtn"), Margin = new Thickness(0, 0, 4, 4) };
            minusBtn.Click += (_, _) => CommitDpi(curDpi - step);

            var plusBtn = new Button { Content = $"+{step}", Style = (Style)FindResource("ChipBtn"), Margin = new Thickness(0, 0, 6, 4) };
            plusBtn.Click += (_, _) => CommitDpi(curDpi + step);

            var applyBtn = new Button { Content = "应用", Style = (Style)FindResource("AccentBtn"), Padding = new Thickness(11, 4, 11, 4), Margin = new Thickness(0, 0, 14, 4) };
            applyBtn.Click += (_, _) =>
            {
                if (!int.TryParse(dpiBox.Text.Trim(), out int v) || v < 50 || v > dev.MaxDpi)
                {
                    ShowBanner($"请输入 50 ~ {dev.MaxDpi} 之间的有效 DPI 数值", isError: true);
                    return;
                }
                CommitDpi(v);
            };
            dpiBox.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) applyBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            };

            editRow.Children.Add(minusBtn);
            editRow.Children.Add(dpiBox);
            editRow.Children.Add(plusBtn);
            editRow.Children.Add(applyBtn);
            root.Children.Add(editRow);

            if (dev.Capabilities.HasFlag(MouseCapabilities.WritePollingRate))
            {
                var pollRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8), VerticalAlignment = VerticalAlignment.Center };
                pollRow.Children.Add(MakeSectionLabel("回报率"));
                foreach (int hz in dev.SupportedPollingRates)
                {
                    int targetHz = hz;
                    bool isCur = dev.PollingRateHz == targetHz;
                    var hzBtn = new Button
                    {
                        Content = targetHz >= 1000 ? $"{targetHz / 1000}K" : $"{targetHz}",
                        Style = (Style)FindResource(isCur ? "ChipActiveBtn" : "ChipBtn"),
                        Margin = new Thickness(0, 0, 5, 4)
                    };
                    hzBtn.Click += (_, _) => ApplyPatch(dev, new MouseSettingsPatch { PollingRateHz = targetHz });
                    pollRow.Children.Add(hzBtn);
                }
                root.Children.Add(pollRow);
            }
        }

        // 5. Real Pill Toggle Switches for Sensor Flags
        if (dev.Capabilities.HasFlag(MouseCapabilities.MotionSync) ||
            dev.Capabilities.HasFlag(MouseCapabilities.LinearCorrection) ||
            dev.Capabilities.HasFlag(MouseCapabilities.RippleControl))
        {
            var toggleRow = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            if (dev.Capabilities.HasFlag(MouseCapabilities.MotionSync))
                toggleRow.Children.Add(MakeSwitch("移动同步", dev.MotionSync == true, val => ApplyPatch(dev, new MouseSettingsPatch { MotionSync = val })));
            if (dev.Capabilities.HasFlag(MouseCapabilities.LinearCorrection))
                toggleRow.Children.Add(MakeSwitch("直线修正", dev.LinearCorrection == true, val => ApplyPatch(dev, new MouseSettingsPatch { LinearCorrection = val })));
            if (dev.Capabilities.HasFlag(MouseCapabilities.RippleControl))
                toggleRow.Children.Add(MakeSwitch("波纹修正", dev.RippleControl == true, val => ApplyPatch(dev, new MouseSettingsPatch { RippleControl = val })));
            root.Children.Add(toggleRow);
        }

        return card;
    }

    private CheckBox MakeSwitch(string label, bool isOn, Action<bool> onChanged)
    {
        var sw = new CheckBox
        {
            Content = label,
            IsChecked = isOn,
            Style = (Style)FindResource("PillSwitch"),
            Margin = new Thickness(0, 0, 8, 4)
        };
        sw.Click += (_, _) => onChanged(sw.IsChecked == true);
        return sw;
    }

    private TextBlock MakeSectionLabel(string text) => new()
    {
        Text = text,
        Width = 58,
        FontSize = 11.5,
        Foreground = (Brush)FindResource("TextMuted"),
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 6, 4)
    };

    private StackPanel MakeHeroStat(string label, string value, string unit, string valueHex, double fontSize)
    {
        var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = (Brush)FindResource("TextMuted")
        });
        var valRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
        valRow.Children.Add(new TextBlock
        {
            Text = value,
            FontSize = fontSize,
            FontWeight = FontWeights.Bold,
            Foreground = (Brush)new BrushConverter().ConvertFromString(valueHex)!
        });
        if (!string.IsNullOrEmpty(unit))
        {
            valRow.Children.Add(new TextBlock
            {
                Text = unit,
                FontSize = 11.5,
                Foreground = (Brush)FindResource("TextSecondary"),
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(4, 0, 0, 3)
            });
        }
        sp.Children.Add(valRow);
        return sp;
    }

    private static Border MakePill(string text, string bgHex, string fgHex) => new()
    {
        Background = (Brush)new BrushConverter().ConvertFromString(bgHex)!,
        CornerRadius = new CornerRadius(5),
        Padding = new Thickness(7, 2, 7, 2),
        Margin = new Thickness(0, 0, 5, 2),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = text,
            FontSize = 11,
            Foreground = (Brush)new BrushConverter().ConvertFromString(fgHex)!
        }
    };

    private void ApplyPatch(MouseDeviceState dev, MouseSettingsPatch patch)
    {
        var (ok, msg, verified) = _manager.ApplyAndVerify(dev, patch);
        ShowBanner($"[{dev.Model}] {msg}", !ok);
        if (ok && verified != null)
        {
            ReplaceDeviceState(verified);
            RenderDeviceCards();
        }
    }

    private void ReplaceDeviceState(MouseDeviceState updated)
    {
        int idx = _devices.FindIndex(d => d.Id.Equals(updated.Id, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) _devices[idx] = updated;
    }

    private void RenderLabView()
    {
        var snap = _rawLab.GetSnapshot();
        LabDevicesPanel.Children.Clear();

        double cm = double.TryParse(DistanceCmInput.Text.Trim(), out var parsedCm) && parsedCm > 0 ? parsedCm : 10.0;
        double inches = cm / 2.54;
        var movedDevices = new List<(string Name, double MeasuredDpi, double Counts)>();

        foreach (var kv in snap.OrderBy(k => k.Key))
        {
            var sample = kv.Value;
            var known = _devices.FirstOrDefault(d => d.Id.Equals(sample.DeviceVidPid, StringComparison.OrdinalIgnoreCase));
            string displayName = known != null ? $"{known.Brand} {known.Model} ({sample.DeviceVidPid})" : $"鼠标 {sample.DeviceVidPid}";
            double dist = sample.TotalDistanceCounts;
            double estDpi = dist > 20 ? dist / inches : 0;
            if (estDpi > 0) movedDevices.Add((displayName, estDpi, dist));

            var card = new Border
            {
                Background = (Brush)FindResource("SurfaceBrush"),
                BorderBrush = (Brush)FindResource("BorderSubtle"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(16, 12, 16, 14),
                Margin = new Thickness(0, 0, 0, 10)
            };

            var sp = new StackPanel();
            sp.Children.Add(new TextBlock
            {
                Text = displayName,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("TextPrimary"),
                Margin = new Thickness(0, 0, 0, 10)
            });

            var grid = new Grid();
            for (int c = 0; c < 4; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var c0 = MakeHeroStat("实时回报率", $"{sample.LivePollingHz}", "Hz", "#38BDF8", 18);
            var c1 = MakeHeroStat("峰值回报率", $"{sample.PeakPollingHz}", "Hz", "#34D399", 18);
            var c2 = MakeHeroStat("累计位移", $"{dist:F0}", "cnt", "#E2E8F0", 16);
            var c3 = MakeHeroStat($"实测 DPI ({cm:0.#}cm)", estDpi > 0 ? $"{estDpi:F0}" : "--", estDpi > 0 ? "DPI" : "", "#FBBF24", 18);
            Grid.SetColumn(c0, 0); Grid.SetColumn(c1, 1); Grid.SetColumn(c2, 2); Grid.SetColumn(c3, 3);
            grid.Children.Add(c0); grid.Children.Add(c1); grid.Children.Add(c2); grid.Children.Add(c3);

            sp.Children.Add(grid);
            card.Child = sp;
            LabDevicesPanel.Children.Add(card);
        }

        if (snap.Count == 0)
        {
            LabDevicesPanel.Children.Add(new TextBlock
            {
                Text = "晃动任意鼠标，实时回报率与位移数据会自动出现在这里...",
                Foreground = (Brush)FindResource("TextMuted"),
                FontSize = 12.5,
                Margin = new Thickness(4, 10, 0, 0)
            });
        }

        if (movedDevices.Count >= 2)
        {
            var a = movedDevices[0];
            var b = movedDevices[1];
            double ratio = a.Counts / Math.Max(1.0, b.Counts);
            RatioText.Text = $"双鼠偏差对比：{a.Name} 相对 {b.Name} 移动倍率 = {ratio:F3}x（{(ratio >= 1 ? "+" : "")}{(ratio - 1) * 100:F1}%）。";
            RatioCard.Visibility = Visibility.Visible;
        }
        else
        {
            RatioCard.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowBanner(string text, bool isError)
    {
        StatusBanner.Background = (Brush)new BrushConverter().ConvertFromString(isError ? "#2A1418" : "#10251E")!;
        StatusBanner.BorderBrush = (Brush)new BrushConverter().ConvertFromString(isError ? "#6E2832" : "#1E4D3B")!;
        StatusBannerText.Foreground = (Brush)new BrushConverter().ConvertFromString(isError ? "#FCA5A5" : "#6EE7B7")!;
        StatusBannerText.Text = text;
        StatusBanner.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void TabDevicesBtn_Click(object sender, RoutedEventArgs e)
    {
        DevicesView.Visibility = Visibility.Visible;
        LabView.Visibility = Visibility.Collapsed;
        TabDevicesBtn.Style = (Style)FindResource("SegTabActiveBtn");
        TabLabBtn.Style = (Style)FindResource("SegTabBtn");
        _labTimer.Stop();
    }

    private void TabLabBtn_Click(object sender, RoutedEventArgs e)
    {
        DevicesView.Visibility = Visibility.Collapsed;
        LabView.Visibility = Visibility.Visible;
        TabDevicesBtn.Style = (Style)FindResource("SegTabBtn");
        TabLabBtn.Style = (Style)FindResource("SegTabActiveBtn");
        _labTimer.Start();
        RenderLabView();
    }

    private void RefreshBtn_Click(object sender, RoutedEventArgs e) => ScanAndRender("已刷新全部已连接鼠标");

    private void OpenDbBtn_Click(object sender, RoutedEventArgs e)
    {
        string dbPath = Path.Combine(AppContext.BaseDirectory, "Data", "devices.json");
        if (File.Exists(dbPath))
            Process.Start(new ProcessStartInfo(dbPath) { UseShellExecute = true });
        else
            ShowBanner($"未找到设备库文件: {dbPath}", isError: true);
    }

    private void ToggleCountBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_rawLab.IsCountingDistance)
        {
            _rawLab.ResetDistanceOnly();
            _rawLab.IsCountingDistance = true;
            ToggleCountBtn.Content = "停止计距";
            ShowBanner("已开始记录位移：请将鼠标平稳滑动设定距离后点击“停止计距”。", isError: false);
        }
        else
        {
            _rawLab.IsCountingDistance = false;
            ToggleCountBtn.Content = "开始计距";
            RenderLabView();
            ShowBanner("计距完成，已算出估算真实 DPI 与偏差倍率。", isError: false);
        }
    }

    private void ResetLabBtn_Click(object sender, RoutedEventArgs e)
    {
        _rawLab.IsCountingDistance = false;
        ToggleCountBtn.Content = "开始计距";
        _rawLab.ResetMeasurements();
        RenderLabView();
    }
}
