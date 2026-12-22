using MouseLens.Core.Hid;
using MouseLens.Core.Models;
using MouseLens.Core.Protocols;
using MouseLens.Core.Registry;

namespace MouseLens.Core.Services;

public sealed class MouseManager
{
    private readonly DeviceDatabase _db;
    private readonly List<IMouseProtocolAdapter> _adapters;
    private readonly Dictionary<string, MouseDeviceState> _initialSnapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<HidDeviceInfo>> _lastInterfaceGroups = new(StringComparer.OrdinalIgnoreCase);

    public int DatabaseDeviceCount => _db.Count;

    public MouseManager(DeviceDatabase? database = null)
    {
        _db = database ?? DeviceDatabase.LoadDefault();
        _adapters = new List<IMouseProtocolAdapter>
        {
            new RazerProtocolAdapter(),
            new RapooProtocolAdapter(),
            new LogitechHidppAdapter(),
            new CompxCommonAdapter()
        };
    }

    public List<MouseDeviceState> ScanConnectedMice()
    {
        var allHid = NativeHid.EnumerateAll();
        var groups = allHid
            .Where(d => d.VendorId != 0 && d.ProductId != 0)
            .GroupBy(d => d.VidPidKey, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _lastInterfaceGroups.Clear();
        var results = new List<MouseDeviceState>();

        foreach (var group in groups)
        {
            var ifaces = group.ToList();
            if (!ifaces.Any(i => i.IsStandardMouse))
                continue;

            // Skip touchpads (Digitizer usage page 0x000D)
            if (ifaces.Any(i => i.UsagePage == 0x000D))
                continue;

            var first = ifaces[0];
            var dbEntry = _db.Find(first.VendorId, first.ProductId);
            var adapter = _adapters.FirstOrDefault(a => a.CanHandle(ifaces, dbEntry));

            // Skip keyboards that merely expose a secondary macro mouse collection (e.g. MI_00 is keyboard and not in DB/adapters)
            bool mouseOnMi00 = ifaces.Any(i => i.IsStandardMouse && i.DevicePath.Contains("mi_00", StringComparison.OrdinalIgnoreCase));
            bool hasMiTag = ifaces.Any(i => i.DevicePath.Contains("mi_", StringComparison.OrdinalIgnoreCase));
            if (hasMiTag && !mouseOnMi00 && dbEntry == null && adapter == null)
                continue;

            var state = new MouseDeviceState
            {
                Id = group.Key,
                VendorId = first.VendorId,
                ProductId = first.ProductId,
                Brand = !string.IsNullOrWhiteSpace(dbEntry?.Brand) ? dbEntry.Brand : (string.IsNullOrWhiteSpace(first.ManufacturerName) ? GuessBrand(first.VendorId) : first.ManufacturerName),
                Model = !string.IsNullOrWhiteSpace(dbEntry?.Model) ? dbEntry.Model : (string.IsNullOrWhiteSpace(first.ProductName) ? $"HID Mouse ({group.Key})" : first.ProductName),
                Sensor = dbEntry?.Sensor ?? "",
                ConnectionType = !string.IsNullOrWhiteSpace(dbEntry?.Connection) ? dbEntry.Connection : "USB",
                MaxDpi = dbEntry?.MaxDpi ?? 30000,
                DpiStep = dbEntry?.DpiStep ?? 50,
                ProtocolName = "通用 HID（只读/实测模式）",
                StatusNote = "未匹配私有协议，可使用下方实测区检测回报率与真实 DPI"
            };

            if (adapter != null)
            {
                try
                {
                    adapter.TryReadState(ifaces, state);
                }
                catch (Exception ex)
                {
                    state.StatusNote = $"协议读取异常: {ex.Message}";
                }
            }

            _lastInterfaceGroups[state.Id] = ifaces;
            if (!_initialSnapshots.ContainsKey(state.Id))
                _initialSnapshots[state.Id] = state.Clone();

            results.Add(state);
        }

        // Put protocol-supported mice first
        return results
            .OrderByDescending(m => m.Capabilities != MouseCapabilities.None)
            .ThenBy(m => m.Brand)
            .ThenBy(m => m.Model)
            .ToList();
    }

    public bool HasInitialSnapshot(string deviceId) => _initialSnapshots.ContainsKey(deviceId);

    public MouseDeviceState? GetInitialSnapshot(string deviceId) =>
        _initialSnapshots.TryGetValue(deviceId, out var snap) ? snap.Clone() : null;

    public (bool Success, string Message, MouseDeviceState? VerifiedState) ApplyAndVerify(MouseDeviceState currentState, MouseSettingsPatch patch)
    {
        if (!_lastInterfaceGroups.TryGetValue(currentState.Id, out var ifaces))
            return (false, "设备已断开，请先刷新", null);

        var dbEntry = _db.Find(currentState.VendorId, currentState.ProductId);
        var adapter = _adapters.FirstOrDefault(a => a.CanHandle(ifaces, dbEntry));
        if (adapter == null)
            return (false, "当前设备不支持写入协议", null);

        if (!adapter.TryApplySettings(ifaces, currentState, patch, out string msg))
            return (false, msg, null);

        // Read-back verification
        var verified = currentState.Clone();
        verified.Capabilities = MouseCapabilities.None;
        bool readOk = adapter.TryReadState(ifaces, verified);
        return readOk
            ? (true, $"{msg}（已回读验证）", verified)
            : (true, $"{msg}（回读未响应）", currentState);
    }

    public (bool Success, string Message, MouseDeviceState? VerifiedState) RestoreInitial(MouseDeviceState currentState)
    {
        if (!_initialSnapshots.TryGetValue(currentState.Id, out var snap))
            return (false, "没有可还原的初始快照", null);

        var patch = new MouseSettingsPatch
        {
            ActiveStageIndex = snap.ActiveStageIndex,
            Dpi = snap.DpiX,
            PollingRateHz = snap.PollingRateHz,
            MotionSync = snap.MotionSync,
            LinearCorrection = snap.LinearCorrection,
            RippleControl = snap.RippleControl
        };
        return ApplyAndVerify(currentState, patch);
    }

    private static string GuessBrand(ushort vid) => vid switch
    {
        0x1532 => "Razer",
        0x24AE => "Rapoo",
        0x046D => "Logitech",
        0x373B => "ATK / VXE",
        0x3554 => "Compx / VGN",
        0x3710 => "MCHOSE",
        0x1038 => "SteelSeries",
        0x1B1C => "Corsair",
        0x0B05 => "ASUS ROG",
        0x3434 => "Keychron",
        0x258A => "SINO WEALTH",
        _ => $"VID_{vid:X4}"
    };
}
