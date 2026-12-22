using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using MouseLens.App.Infrastructure;
using MouseLens.App.Services;

namespace MouseLens.App.ViewModels;

public sealed class MainViewModel : ObservableObject, IDeviceHost
{
    private const int MaxUndo = 30;

    private readonly IDeviceService _svc;
    private readonly DispatcherTimer _hotplugDebounce;
    private readonly List<UndoEntry> _undo = new();

    private int _selectedTab;
    private bool _isScanning;
    private bool _hasScanned;
    private bool _rescanRequested;
    private string _pointerText = "读取 Windows 指针设置…";
    private bool _pointerWarning;

    public MainViewModel(IDeviceService svc, bool isDemo)
    {
        _svc = svc;
        IsDemo = isDemo;
        Lab = new LabViewModel(this, simulate: isDemo);

        _hotplugDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
        _hotplugDebounce.Tick += async (_, _) =>
        {
            _hotplugDebounce.Stop();
            await ScanAsync("检测到 USB 设备变动，已自动刷新");
        };

        RefreshCommand = new AsyncRelayCommand(() => ScanAsync("已重新扫描全部鼠标"));
        UndoCommand = new RelayCommand(Undo);
        SelectTabCommand = new RelayCommand(p => SelectedTab = p is string s && int.TryParse(s, out int i) ? i : 0);
        RevealDatabaseCommand = new RelayCommand(RevealDatabase);
        CopyAllDiagnosticsCommand = new AsyncRelayCommand(async () =>
            await CopyToClipboardAsync(await _svc.GetDiagnosticsAsync(null), "已复制全部鼠标的 HID 诊断信息"));
        OpenAboutCommand = new RelayCommand(() => IsAboutOpen = true);
        CloseAboutCommand = new RelayCommand(() => IsAboutOpen = false);
        OpenUrlCommand = new RelayCommand(p => OpenUrl(p as string ?? RepoUrl));

        AsyncRelayCommand.UnhandledError = ex => Toast.Show($"操作失败：{ex.Message}", ToastKind.Error);
    }

    public ObservableCollection<DeviceViewModel> Devices { get; } = new();
    public LabViewModel Lab { get; }
    public ToastViewModel Toast { get; } = new();
    public bool IsDemo { get; }

    public AsyncRelayCommand RefreshCommand { get; }
    public ICommand UndoCommand { get; }
    public ICommand SelectTabCommand { get; }
    public ICommand RevealDatabaseCommand { get; }
    public ICommand CopyAllDiagnosticsCommand { get; }
    public ICommand OpenAboutCommand { get; }
    public ICommand CloseAboutCommand { get; }
    public ICommand OpenUrlCommand { get; }

    // ─────────────────────────── About ───────────────────────────

    public const string RepoUrl = "https://github.com/ZBound/switch-mice";
    public string RepoUrlText => RepoUrl;
    public string ReleasesUrl => RepoUrl + "/releases/latest";
    public string IssuesUrl => RepoUrl + "/issues";

    public string VersionText { get; } = "v" + (typeof(MainViewModel).Assembly.GetName().Version is { } v
        ? $"{v.Major}.{v.Minor}.{v.Build}" : "1.0.0");

    private bool _isAboutOpen;
    public bool IsAboutOpen { get => _isAboutOpen; set => Set(ref _isAboutOpen, value); }

    private void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Toast.Show($"无法打开浏览器：{ex.Message}", ToastKind.Error);
        }
    }

    public int SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (!Set(ref _selectedTab, Math.Clamp(value, 0, 1))) return;
            OnPropertiesChanged(nameof(IsDevicesTab), nameof(IsLabTab));
            Lab.IsActive = _selectedTab == 1;
        }
    }

    public bool IsDevicesTab => _selectedTab == 0;
    public bool IsLabTab => _selectedTab == 1;

    public bool IsScanning
    {
        get => _isScanning;
        private set { if (Set(ref _isScanning, value)) OnPropertyChanged(nameof(ShowSkeleton)); }
    }

    public bool ShowSkeleton => _isScanning && !_hasScanned;
    public bool IsEmpty => _hasScanned && Devices.Count == 0;

    public string DatabaseText => _svc.DatabaseCount > 0 ? $"{_svc.DatabaseCount} 款设备库" : "设备库未加载";
    public string DatabaseNote => _svc.DatabaseNote;
    /// <summary>Running on the built-in copy or with no database: shown as a warning badge.</summary>
    public bool DatabaseDegraded => _svc.DatabaseCount == 0 || (_svc.DatabasePath == null && !IsDemo);
    public string DeviceCountText => !_hasScanned ? "扫描中" : Devices.Count == 0 ? "未检测到鼠标" : $"{Devices.Count} 只鼠标";
    public string PointerText { get => _pointerText; private set => Set(ref _pointerText, value); }
    public bool PointerWarning { get => _pointerWarning; private set => Set(ref _pointerWarning, value); }

    // ─────────────────────────── Scanning ───────────────────────────

    public async Task InitializeAsync()
    {
        IsScanning = true;
        try
        {
            await _svc.InitializeAsync();
            OnPropertiesChanged(nameof(DatabaseText), nameof(DatabaseNote), nameof(DatabaseDegraded));
        }
        catch (Exception ex)
        {
            Toast.Show($"设备库加载失败：{ex.Message}", ToastKind.Error);
        }
        await ScanAsync(null);
    }

    /// <summary>WM_DEVICECHANGE fires in bursts; debounce into one scan.</summary>
    public void NotifyDevicesChanged()
    {
        _hotplugDebounce.Stop();
        _hotplugDebounce.Start();
    }

    private async Task ScanAsync(string? toast)
    {
        if (_isScanning && _hasScanned)
        {
            _rescanRequested = true;
            return;
        }

        IsScanning = true;
        try
        {
            do
            {
                _rescanRequested = false;
                var result = await _svc.ScanAsync();
                Merge(result);
            } while (_rescanRequested);

            if (toast != null) Toast.Show(toast);
        }
        catch (Exception ex)
        {
            Toast.Show($"扫描失败：{ex.Message}", ToastKind.Error);
        }
        finally
        {
            _hasScanned = true;
            IsScanning = false;
            OnPropertiesChanged(nameof(IsEmpty), nameof(DeviceCountText), nameof(ShowSkeleton));
        }
    }

    /// <summary>Keyed merge: existing cards are updated in place, only real arrivals/removals change the list.</summary>
    private void Merge(ScanResult result)
    {
        var p = result.Pointer;
        PointerText = $"Windows 指针 {p.ScaleLabel} · 提高指针精确度{(p.EnhancePointerPrecision ? "已开启（游戏中建议关闭）" : "已关闭")}";
        PointerWarning = p.EnhancePointerPrecision;

        var incoming = result.Devices;
        for (int i = Devices.Count - 1; i >= 0; i--)
        {
            var d = Devices[i];
            if (incoming.All(s => !s.State.Id.Equals(d.Id, StringComparison.OrdinalIgnoreCase)))
            {
                Devices.RemoveAt(i);
                _undo.RemoveAll(u => ReferenceEquals(u.Device, d));
            }
        }

        for (int i = 0; i < incoming.Count; i++)
        {
            var snap = incoming[i];
            var existing = Devices.FirstOrDefault(d => d.Id.Equals(snap.State.Id, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
            {
                Devices.Insert(Math.Min(i, Devices.Count), new DeviceViewModel(_svc, this, snap));
                continue;
            }
            existing.UpdateFromScan(snap);
            int at = Devices.IndexOf(existing);
            if (at != i && i < Devices.Count) Devices.Move(at, i);
        }

        Lab.SetKnownDevices(Devices.ToList());
    }

    // ─────────────────────────── IDeviceHost ───────────────────────────

    public void PushUndo(UndoEntry entry)
    {
        _undo.Add(entry);
        if (_undo.Count > MaxUndo) _undo.RemoveAt(0);
    }

    public void Undo()
    {
        if (_undo.Count == 0)
        {
            Toast.Show("没有可撤销的写入");
            return;
        }
        var entry = _undo[^1];
        if (entry.Device.IsBusy)
        {
            Toast.Show("正在写入，请稍候再撤销", ToastKind.Warning);
            return;
        }
        _undo.RemoveAt(_undo.Count - 1);
        entry.Device.EnqueueRestoreTo(entry.Before, entry.Description);
    }

    public void ShowLab() => SelectedTab = 1;

    public async Task CopyToClipboardAsync(string text, string toast)
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                Toast.Show(toast, ToastKind.Success);
                return;
            }
            catch (ExternalException)
            {
                await Task.Delay(60); // clipboard held by another process
            }
        }
        Toast.Show("剪贴板被其他程序占用，请稍后再试", ToastKind.Error);
    }

    private void RevealDatabase()
    {
        string? path = _svc.DatabasePath;
        if (path == null)
        {
            Toast.Show("正在使用内置设备库：EXE 旁没有 Data\\devices.json", ToastKind.Warning);
            return;
        }
        try
        {
            if (File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else
                Toast.Show($"未找到设备库文件：{path}", ToastKind.Error);
        }
        catch (Exception ex)
        {
            Toast.Show($"无法打开资源管理器：{ex.Message}", ToastKind.Error);
        }
    }
}
