using MouseLens.Core.Models;

namespace MouseLens.App.Services;

/// <summary>
/// In-memory simulator used with <c>--demo</c>: exercises the full UI (stages, toggles, writes,
/// undo, restore, latency) without touching real hardware.
/// </summary>
public sealed class DemoDeviceService : IDeviceService
{
    private readonly Dictionary<string, MouseDeviceState> _devices = new();
    private readonly Dictionary<string, MouseDeviceState> _initial = new();
    private readonly Random _rng = new(7);

    public DemoDeviceService()
    {
        Add(new MouseDeviceState
        {
            Id = "24AE:1464", VendorId = 0x24AE, ProductId = 0x1464,
            Brand = "Rapoo", Model = "VT3S V2", Sensor = "PAW3395", ConnectionType = "2.4G 无线",
            ProtocolName = "Rapoo VT/Nordic EEPROM", StatusNote = "板载 EEPROM 直读成功",
            Capabilities = MouseCapabilities.ReadDpi | MouseCapabilities.WriteDpi | MouseCapabilities.DpiStages |
                           MouseCapabilities.ReadPollingRate | MouseCapabilities.WritePollingRate |
                           MouseCapabilities.MotionSync | MouseCapabilities.LinearCorrection |
                           MouseCapabilities.RippleControl | MouseCapabilities.LiftOffDistance | MouseCapabilities.ReadBattery,
            MaxDpi = 26000, DpiStep = 50, EnabledStageCount = 5, ActiveStageIndex = 1,
            DpiStages = new() { 400, 800, 1600, 3200, 6400, 12800, 26000 },
            DpiX = 800, DpiY = 800, PollingRateHz = 1000,
            SupportedPollingRates = new() { 125, 250, 500, 1000, 2000, 4000, 8000 },
            BatteryPercent = 82, IsCharging = false,
            MotionSync = true, LinearCorrection = false, RippleControl = false, LiftOffDistance = "1.0 mm"
        });
        Add(new MouseDeviceState
        {
            Id = "1532:00A6", VendorId = 0x1532, ProductId = 0x00A6,
            Brand = "Razer", Model = "Viper V2 Pro (无线)", Sensor = "Focus Pro 30K", ConnectionType = "2.4G 无线",
            ProtocolName = "Razer HID (OpenRazer)", StatusNote = "固件直读成功",
            Capabilities = MouseCapabilities.ReadDpi | MouseCapabilities.WriteDpi | MouseCapabilities.ReadPollingRate |
                           MouseCapabilities.WritePollingRate | MouseCapabilities.ReadBattery,
            MinDpi = 100, MaxDpi = 30000, DpiStep = 50, DpiX = 1400, DpiY = 1400, PollingRateHz = 1000,
            SupportedPollingRates = new() { 125, 500, 1000 }, BatteryPercent = 14, IsCharging = true
        });
        Add(new MouseDeviceState
        {
            Id = "3554:FA07", VendorId = 0x3554, ProductId = 0xFA07,
            Brand = "Compx / VGN", Model = "HID Mouse (3554:FA07)", ConnectionType = "USB",
            ProtocolName = "通用 HID（只读/实测模式）", StatusNote = "未匹配私有协议：只读识别；可在「实测」页检测回报率与微动双击"
        });
    }

    private void Add(MouseDeviceState s)
    {
        _devices[s.Id] = s;
        _initial[s.Id] = s.Clone();
    }

    public int DatabaseCount => 256;
    public string? DatabasePath => System.IO.Path.Combine(AppContext.BaseDirectory, "Data", "devices.json");
    public string DatabaseNote => "演示模式：模拟设备，不读写硬件";

    public Task InitializeAsync() => Task.Delay(120);

    public async Task<ScanResult> ScanAsync(CancellationToken ct = default)
    {
        await Task.Delay(420, ct);
        var list = _devices.Values.Select(d => new DeviceSnapshot(d.Clone(), _initial[d.Id].Clone())).ToList();
        return new ScanResult(list, new WindowsPointerInfo { Sensitivity = 10, EnhancePointerPrecision = true });
    }

    public async Task<WriteResult> ApplyAsync(MouseDeviceState current, MouseSettingsPatch patch, CancellationToken ct = default)
    {
        await Task.Delay(_rng.Next(160, 380), ct);
        if (!_devices.TryGetValue(current.Id, out var dev)) return new(false, "设备已断开，请先刷新", null);
        if (dev.Capabilities == MouseCapabilities.None) return new(false, "当前设备不支持写入协议", null);

        if (patch.ActiveStageIndex is int idx && dev.DpiStages.Count > 0)
        {
            dev.ActiveStageIndex = Math.Clamp(idx, 0, (dev.EnabledStageCount ?? dev.DpiStages.Count) - 1);
            dev.DpiX = dev.DpiY = dev.DpiStages[dev.ActiveStageIndex.Value];
        }
        if (patch.Dpi is int dpi)
        {
            dpi = Math.Clamp(dpi, dev.MinDpi, dev.MaxDpi);
            dev.DpiX = dev.DpiY = dpi;
            if (dev.ActiveStageIndex is int a && dev.DpiStages.Count > a) dev.DpiStages[a] = dpi;
        }
        if (patch.PollingRateHz is int hz) dev.PollingRateHz = hz;
        if (patch.MotionSync is bool ms) dev.MotionSync = ms;
        if (patch.LinearCorrection is bool lc) dev.LinearCorrection = lc;
        if (patch.RippleControl is bool rc) dev.RippleControl = rc;
        return new(true, "已写入板载内存（已回读验证）", dev.Clone());
    }

    public async Task<WriteResult> RestoreToAsync(MouseDeviceState current, MouseDeviceState target, CancellationToken ct = default)
    {
        await Task.Delay(320, ct);
        if (!_devices.TryGetValue(current.Id, out var dev)) return new(false, "设备已断开", null);
        dev.DpiStages = new List<int>(target.DpiStages);
        dev.ActiveStageIndex = target.ActiveStageIndex;
        dev.DpiX = target.DpiX; dev.DpiY = target.DpiY;
        dev.PollingRateHz = target.PollingRateHz;
        dev.MotionSync = target.MotionSync; dev.LinearCorrection = target.LinearCorrection; dev.RippleControl = target.RippleControl;
        return new(true, "已还原设置（已回读验证）", dev.Clone());
    }

    public Task<WriteResult> RestoreInitialAsync(MouseDeviceState current, CancellationToken ct = default) =>
        RestoreToAsync(current, _initial[current.Id], ct);

    public Task<string> GetDiagnosticsAsync(string? deviceId, CancellationToken ct = default) =>
        Task.FromResult($"MouseLens HID 诊断（演示模式）\n设备: {deviceId ?? "全部"}\n  - MI_00 UsagePage=0x0001 Usage=0x0002 In=8 Out=0 Feature=0\n");
}
