using Microsoft.Win32.SafeHandles;
using MouseLens.Core.Hid;
using MouseLens.Core.Models;

namespace MouseLens.Core.Protocols;

public sealed class RazerProtocolAdapter : IMouseProtocolAdapter
{
    public string Name => "Razer HID (OpenRazer)";

    private static readonly byte[] CandidateTxIds = { 0x1F, 0x3F, 0xFF };

    // Report status byte (OpenRazer): 0x02 ok, 0x03 failure, 0x04 timeout (dongle cannot reach the
    // mouse, i.e. asleep or off), 0x05 not supported.
    private const byte StatusOk = 0x02;
    private const byte StatusTimeout = 0x04;

    // Legacy 0x00/0x85 (arg[0]) and extended 0x00/0xC0 (arg[1]) polling-rate codes.
    private static readonly Dictionary<byte, int> LegacyPollCodes = new() { [0x01] = 1000, [0x02] = 500, [0x08] = 125 };
    private static readonly Dictionary<byte, int> ExtendedPollCodes = new()
    {
        [0x01] = 8000, [0x02] = 4000, [0x04] = 2000, [0x08] = 1000, [0x10] = 500, [0x20] = 250, [0x40] = 125
    };

    // Models OpenRazer drives with 0x00/0xC0. Other models may still answer 0xC0, but not with a
    // meaningful code (a Viper V2 Pro at 1000 Hz returns 0x01, i.e. "8000"), so for them the
    // extended command is only a fallback when 0x00/0x85 gives nothing.
    private static readonly HashSet<ushort> ExtendedPollPids = new()
    {
        0x0091, // Viper 8KHz
        0x009E, 0x009F, // Viper Mini SE wired / wireless
        0x00B2, // DeathAdder V3
        0x00B3, // HyperPolling wireless dongle
        0x00BE, 0x00BF, // DeathAdder V4 Pro wired / wireless
        0x00C1, // Viper V3 Pro wireless
        0x00C3, // DeathAdder V3 Pro wireless (alt)
        0x00E5, 0x00E6, // Viper V4 Pro wired / wireless
    };

    private static bool PrefersExtendedPolling(IReadOnlyList<HidDeviceInfo> interfaces) =>
        interfaces.Any(i => ExtendedPollPids.Contains(i.ProductId));

    private static int? ReadLegacyPollRate(SafeFileHandle h, byte tx)
    {
        var r = SendCommand(h, tx, 0x00, 0x85, 0x01);
        return r != null && LegacyPollCodes.TryGetValue(r[9], out int hz) ? hz : null;
    }

    /// <summary>Which polling command this mouse speaks, and its current rate (null if neither answers).</summary>
    private static (bool Extended, int? Hz) ProbePolling(IReadOnlyList<HidDeviceInfo> interfaces, SafeFileHandle h, byte tx)
    {
        bool prefer = PrefersExtendedPolling(interfaces);
        if (prefer && ReadExtendedPollRate(h, tx) is int e1) return (true, e1);
        if (ReadLegacyPollRate(h, tx) is int legacy) return (false, legacy);
        if (!prefer && ReadExtendedPollRate(h, tx) is int e2) return (true, e2);
        return (prefer, null);
    }

    public bool CanHandle(IReadOnlyList<HidDeviceInfo> interfaces, DeviceRegistryEntry? registryEntry)
    {
        if (registryEntry?.Protocol.Equals("razer", StringComparison.OrdinalIgnoreCase) == true)
            return interfaces.Any(i => i.FeatureReportLength == 91);
        return interfaces.Any(i => i.VendorId == 0x1532 && i.FeatureReportLength == 91);
    }

    private static HidDeviceInfo? FindControlInterface(IReadOnlyList<HidDeviceInfo> interfaces) =>
        interfaces.FirstOrDefault(i => i.FeatureReportLength == 91 && i.IsStandardMouse)
        ?? interfaces.FirstOrDefault(i => i.FeatureReportLength == 91);

    private static byte[]? SendCommand(SafeFileHandle handle, byte txId, byte cmdClass, byte cmdId, byte dataSize, byte[]? args = null) =>
        SendCommand(handle, txId, cmdClass, cmdId, dataSize, args, out _);

    private static byte[]? SendCommand(SafeFileHandle handle, byte txId, byte cmdClass, byte cmdId, byte dataSize, byte[]? args, out byte status)
    {
        status = 0;
        var req = new byte[91];
        req[0] = 0x00; // Report ID
        req[1] = 0x00; // Status: new command
        req[2] = txId;
        req[6] = dataSize;
        req[7] = cmdClass;
        req[8] = cmdId;
        if (args != null)
            Array.Copy(args, 0, req, 9, Math.Min(args.Length, 80));

        byte crc = 0;
        for (int i = 3; i <= 88; i++) crc ^= req[i];
        req[89] = crc;

        if (!NativeHid.HidD_SetFeature(handle, req, 91))
            return null;

        Thread.Sleep(35);
        var resp = new byte[91];
        resp[0] = 0x00;
        if (!NativeHid.HidD_GetFeature(handle, resp, 91))
            return null;

        status = resp[1];
        if (HidTrace.On)
            HidTrace.Log($"RAZER tx={txId:X2} {cmdClass:X2}/{cmdId:X2} size={dataSize} args={HidTrace.Hex(args ?? Array.Empty<byte>(), 8)} -> status={resp[1]:X2} size={resp[6]} args={HidTrace.Hex(resp[9..25])}");
        return resp[1] == StatusOk ? resp : null;
    }

    private static byte DetectTxId(SafeFileHandle handle, out byte[]? dpiResp) => DetectTxId(handle, out dpiResp, out _);

    private static byte DetectTxId(SafeFileHandle handle, out byte[]? dpiResp, out bool asleep)
    {
        asleep = true;
        foreach (byte tx in CandidateTxIds)
        {
            var resp = SendCommand(handle, tx, 0x04, 0x85, 0x07, new byte[] { 0x01 }, out byte status);
            if (status != StatusTimeout) asleep = false;
            if (resp != null)
            {
                int dx = (resp[10] << 8) | resp[11];
                if (dx is >= 50 and <= 45000)
                {
                    dpiResp = resp;
                    return tx;
                }
            }
        }
        dpiResp = null;
        return 0x1F;
    }

    public bool TryReadState(IReadOnlyList<HidDeviceInfo> interfaces, MouseDeviceState state)
    {
        var ctl = FindControlInterface(interfaces);
        if (ctl == null) return false;

        using var h = NativeHid.OpenQuery(ctl.DevicePath);
        if (h.IsInvalid) return false;

        byte tx = DetectTxId(h, out var dpiResp, out bool asleep);
        if (dpiResp == null)
        {
            if (asleep)
            {
                state.ProtocolName = Name;
                state.StatusNote = LogitechHidppAdapter.SleepNote;
            }
            return false;
        }

        state.ProtocolName = Name;
        state.DpiX = (dpiResp[10] << 8) | dpiResp[11];
        state.DpiY = (dpiResp[12] << 8) | dpiResp[13];
        state.MinDpi = 100;
        state.Capabilities |= MouseCapabilities.ReadDpi | MouseCapabilities.WriteDpi;
        // Polling rate: extended 0x00/0xC0 (up to 8 kHz) or legacy 0x00/0x85, see ProbePolling.
        var (extended, pollHz) = ProbePolling(interfaces, h, tx);
        state.SupportedPollingRates = (extended ? ExtendedPollCodes : LegacyPollCodes).Values.OrderBy(v => v).ToList();
        if (pollHz != null)
        {
            state.PollingRateHz = pollHz;
            state.Capabilities |= MouseCapabilities.ReadPollingRate | MouseCapabilities.WritePollingRate;
        }

        // Battery level (0x07 / 0x80) - only succeeds on wireless Razer mice
        var batResp = SendCommand(h, tx, 0x07, 0x80, 0x02);
        if (batResp != null)
        {
            int raw = batResp[10];
            if (raw > 0 && raw <= 255)
            {
                state.BatteryPercent = (int)Math.Round(raw * 100.0 / 255.0);
                state.Capabilities |= MouseCapabilities.ReadBattery;
                var chgResp = SendCommand(h, tx, 0x07, 0x84, 0x02);
                if (chgResp != null)
                    state.IsCharging = chgResp[10] == 1;
            }
        }

        state.StatusNote = "固件直读成功";
        return true;
    }

    public bool TryApplySettings(IReadOnlyList<HidDeviceInfo> interfaces, MouseDeviceState currentState, MouseSettingsPatch patch, out string message)
    {
        var ctl = FindControlInterface(interfaces);
        if (ctl == null)
        {
            message = "未找到 Razer HID 控制接口";
            return false;
        }

        using var h = NativeHid.OpenQuery(ctl.DevicePath);
        if (h.IsInvalid)
        {
            message = "无法打开 Razer HID 句柄";
            return false;
        }

        byte tx = DetectTxId(h, out var probe, out bool asleep);
        if (probe == null && asleep)
        {
            message = LogitechHidppAdapter.SleepNote;
            return false;
        }
        if (patch.Dpi.HasValue)
        {
            int dpi = Math.Clamp(patch.Dpi.Value, 100, currentState.MaxDpi);
            byte hi = (byte)((dpi >> 8) & 0xFF);
            byte lo = (byte)(dpi & 0xFF);
            var r = SendCommand(h, tx, 0x04, 0x05, 0x07, new byte[] { 0x01, hi, lo, hi, lo, 0x00, 0x00 });
            if (r == null)
            {
                message = "写入 Razer DPI 失败";
                return false;
            }
        }

        if (patch.PollingRateHz.HasValue)
        {
            int hz = patch.PollingRateHz.Value;
            if (ProbePolling(interfaces, h, tx).Extended)
            {
                byte code = ExtendedPollCodes.FirstOrDefault(kv => kv.Value == hz).Key;
                if (code == 0) { message = $"Razer 不支持 {hz} Hz"; return false; }
                // 0x00/0x40 with arg[0] = 0x00, then again with 0x01: Synapse sends both on some
                // models (OpenRazer does the same); the second one is allowed to fail.
                if (SendCommand(h, tx, 0x00, 0x40, 0x02, new byte[] { 0x00, code }) == null)
                {
                    message = "写入 Razer 回报率失败";
                    return false;
                }
                SendCommand(h, tx, 0x00, 0x40, 0x02, new byte[] { 0x01, code });
            }
            else
            {
                byte code = LegacyPollCodes.FirstOrDefault(kv => kv.Value == hz).Key;
                if (code == 0) { message = $"该 Razer 鼠标只支持 125 / 500 / 1000 Hz"; return false; }
                if (SendCommand(h, tx, 0x00, 0x05, 0x01, new byte[] { code }) == null)
                {
                    message = "写入 Razer 回报率失败";
                    return false;
                }
            }
        }

        message = "已写入 Razer 板载固件";
        return true;
    }

    /// <summary>0x00/0xC0 → code in arg[1]; null when the mouse has no extended polling command.</summary>
    private static int? ReadExtendedPollRate(SafeFileHandle h, byte tx)
    {
        var r = SendCommand(h, tx, 0x00, 0xC0, 0x01);
        return r != null && ExtendedPollCodes.TryGetValue(r[10], out int hz) ? hz : null;
    }
}
