using MouseLens.Core.Hid;
using MouseLens.Core.Models;
using MouseLens.Core.Protocols;
using MouseLens.Core.Registry;

namespace MouseLens.Core.Services;

/// <summary>
/// Device discovery + protocol dispatch. Not thread-safe: callers must serialise access
/// (the app runs every call on a worker under a single gate).
/// </summary>
public sealed class MouseManager
{
    private readonly DeviceDatabase _db;
    private readonly List<IMouseProtocolAdapter> _adapters;
    private readonly Dictionary<string, MouseDeviceState> _initialSnapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<HidDeviceInfo>> _lastInterfaceGroups = new(StringComparer.OrdinalIgnoreCase);

    public int DatabaseDeviceCount => _db.Count;
    public DeviceDatabase Database => _db;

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
                MinDpi = 50,
                DpiStep = dbEntry?.DpiStep ?? 50,
                ProtocolName = "通用 HID（只读/实测模式）",
                StatusNote = "未匹配私有协议：只读识别；可在「实测」页检测回报率与微动双击"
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

    /// <summary>Restores every writable setting to the snapshot taken the first time the device was seen.</summary>
    public (bool Success, string Message, MouseDeviceState? VerifiedState) RestoreInitial(MouseDeviceState currentState)
    {
        if (!_initialSnapshots.TryGetValue(currentState.Id, out var snap))
            return (false, "没有可还原的初始快照", null);
        return RestoreTo(currentState, snap);
    }

    /// <summary>
    /// Diff-based restore: only fields that differ from <paramref name="target"/> are written, each
    /// step is read back, and per-stage DPI tables are restored stage by stage before the active
    /// stage is put back. Used for "还原打开前设置" and for undo.
    /// </summary>
    public (bool Success, string Message, MouseDeviceState? VerifiedState) RestoreTo(MouseDeviceState currentState, MouseDeviceState target)
    {
        var working = currentState;
        int written = 0;

        bool stageTable = working.Capabilities.HasFlag(MouseCapabilities.DpiStages)
                          && working.DpiStages.Count > 0
                          && target.DpiStages.Count == working.DpiStages.Count;

        if (stageTable)
        {
            for (int i = 0; i < target.DpiStages.Count; i++)
            {
                if (working.DpiStages[i] == target.DpiStages[i]) continue;
                var (ok, msg, verified) = ApplyAndVerify(working, new MouseSettingsPatch { ActiveStageIndex = i, Dpi = target.DpiStages[i] });
                if (!ok || verified == null) return (false, $"还原档位 {i + 1} 失败：{msg}", null);
                working = verified;
                written++;
            }
        }

        var patch = new MouseSettingsPatch();
        if (target.ActiveStageIndex.HasValue && working.ActiveStageIndex != target.ActiveStageIndex)
            patch.ActiveStageIndex = target.ActiveStageIndex;
        if (!stageTable && target.DpiX.HasValue && working.DpiX != target.DpiX && working.Capabilities.HasFlag(MouseCapabilities.WriteDpi))
            patch.Dpi = target.DpiX;
        if (target.PollingRateHz.HasValue && working.PollingRateHz != target.PollingRateHz && working.Capabilities.HasFlag(MouseCapabilities.WritePollingRate))
            patch.PollingRateHz = target.PollingRateHz;
        if (target.MotionSync.HasValue && working.MotionSync != target.MotionSync && working.Capabilities.HasFlag(MouseCapabilities.MotionSync))
            patch.MotionSync = target.MotionSync;
        if (target.LinearCorrection.HasValue && working.LinearCorrection != target.LinearCorrection && working.Capabilities.HasFlag(MouseCapabilities.LinearCorrection))
            patch.LinearCorrection = target.LinearCorrection;
        if (target.RippleControl.HasValue && working.RippleControl != target.RippleControl && working.Capabilities.HasFlag(MouseCapabilities.RippleControl))
            patch.RippleControl = target.RippleControl;

        if (patch.IsEmpty)
            return (true, written == 0 ? "已与目标设置一致，无需写入" : $"已还原 {written} 项（已回读验证）", working);

        var (fok, fmsg, fverified) = ApplyAndVerify(working, patch);
        return fok ? (true, "已还原设置（已回读验证）", fverified) : (false, fmsg, null);
    }

    /// <summary>
    /// Plain-text HID descriptor summary (VID/PID, usage pages, report lengths, MI/COL tags) for one
    /// device or all detected mice — meant to be pasted into an issue / AI chat to add a protocol.
    /// </summary>
    public string BuildDiagnosticsReport(string? deviceId = null)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"MouseLens HID 诊断 · {DateTime.Now:yyyy-MM-dd HH:mm} · Windows {Environment.OSVersion.Version}");
        sb.AppendLine($"设备库: {_db.Count} 条 · {_db.SourceDescription}");
        foreach (string w in _db.Warnings) sb.AppendLine($"  ! {w}");

        var groups = deviceId == null
            ? _lastInterfaceGroups.ToList()
            : _lastInterfaceGroups.Where(kv => kv.Key.Equals(deviceId, StringComparison.OrdinalIgnoreCase)).ToList();

        if (groups.Count == 0)
        {
            sb.AppendLine("（未检测到鼠标接口，请先刷新）");
            return sb.ToString();
        }

        foreach (var (key, ifaces) in groups.OrderBy(g => g.Key))
        {
            var first = ifaces[0];
            var entry = _db.Find(first.VendorId, first.ProductId);
            var adapter = _adapters.FirstOrDefault(a => a.CanHandle(ifaces, entry));
            sb.AppendLine();
            sb.AppendLine($"## [{key}] {(string.IsNullOrWhiteSpace(first.ManufacturerName) ? "-" : first.ManufacturerName)} / {(string.IsNullOrWhiteSpace(first.ProductName) ? "-" : first.ProductName)}");
            sb.AppendLine($"设备库: {(entry == null ? "未收录" : $"{DeviceNaming.Compose(entry.Brand, entry.Model)} (protocol={entry.Protocol})")}");
            sb.AppendLine($"协议适配: {adapter?.Name ?? "无（通用只读）"}");
            sb.AppendLine($"接口 ({ifaces.Count}):");
            foreach (var i in ifaces.OrderBy(i => i.DevicePath, StringComparer.OrdinalIgnoreCase))
                sb.AppendLine($"  - {PathTag(i.DevicePath),-14} UsagePage=0x{i.UsagePage:X4} Usage=0x{i.Usage:X4} In={i.InputReportLength} Out={i.OutputReportLength} Feature={i.FeatureReportLength} Ver=0x{i.VersionNumber:X4}");
        }
        return sb.ToString();
    }

    private static readonly System.Text.RegularExpressions.Regex PathTagRegex =
        new(@"(mi_[0-9a-f]{2})|(col[0-9a-f]{2})", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static string PathTag(string path)
    {
        var tags = PathTagRegex.Matches(path).Select(m => m.Value.ToUpperInvariant()).ToList();
        return tags.Count == 0 ? "-" : string.Join("&", tags);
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
