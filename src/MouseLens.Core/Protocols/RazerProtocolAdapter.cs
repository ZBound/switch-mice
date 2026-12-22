using Microsoft.Win32.SafeHandles;
using MouseLens.Core.Hid;
using MouseLens.Core.Models;

namespace MouseLens.Core.Protocols;

public sealed class RazerProtocolAdapter : IMouseProtocolAdapter
{
    public string Name => "Razer HID (OpenRazer)";

    private static readonly byte[] CandidateTxIds = { 0x1F, 0x3F, 0xFF };

    public bool CanHandle(IReadOnlyList<HidDeviceInfo> interfaces, DeviceRegistryEntry? registryEntry)
    {
        if (registryEntry?.Protocol.Equals("razer", StringComparison.OrdinalIgnoreCase) == true)
            return interfaces.Any(i => i.FeatureReportLength == 91);
        return interfaces.Any(i => i.VendorId == 0x1532 && i.FeatureReportLength == 91);
    }

    private static HidDeviceInfo? FindControlInterface(IReadOnlyList<HidDeviceInfo> interfaces) =>
        interfaces.FirstOrDefault(i => i.FeatureReportLength == 91 && i.IsStandardMouse)
        ?? interfaces.FirstOrDefault(i => i.FeatureReportLength == 91);

    private static byte[]? SendCommand(SafeFileHandle handle, byte txId, byte cmdClass, byte cmdId, byte dataSize, byte[]? args = null)
    {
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

        return resp[1] == 0x02 ? resp : null;
    }

    private static byte DetectTxId(SafeFileHandle handle, out byte[]? dpiResp)
    {
        foreach (byte tx in CandidateTxIds)
        {
            var resp = SendCommand(handle, tx, 0x04, 0x85, 0x07, new byte[] { 0x01 });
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

        byte tx = DetectTxId(h, out var dpiResp);
        if (dpiResp == null) return false;

        state.ProtocolName = Name;
        state.DpiX = (dpiResp[10] << 8) | dpiResp[11];
        state.DpiY = (dpiResp[12] << 8) | dpiResp[13];
        state.MinDpi = 100;
        state.Capabilities |= MouseCapabilities.ReadDpi | MouseCapabilities.WriteDpi;
        state.SupportedPollingRates = new List<int> { 125, 500, 1000 };

        // Polling rate (0x00 / 0x85)
        var pollResp = SendCommand(h, tx, 0x00, 0x85, 0x01);
        if (pollResp != null)
        {
            int hz = pollResp[9] switch
            {
                0x01 => 1000,
                0x02 => 500,
                0x08 => 125,
                _ => 0
            };
            if (hz > 0)
            {
                state.PollingRateHz = hz;
                state.Capabilities |= MouseCapabilities.ReadPollingRate | MouseCapabilities.WritePollingRate;
            }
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

        byte tx = DetectTxId(h, out _);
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
            byte code = patch.PollingRateHz.Value switch
            {
                1000 => 0x01,
                500 => 0x02,
                125 => 0x08,
                _ => 0x01
            };
            var r = SendCommand(h, tx, 0x00, 0x05, 0x01, new byte[] { code });
            if (r == null)
            {
                message = "写入 Razer 回报率失败";
                return false;
            }
        }

        message = "已写入 Razer 板载固件";
        return true;
    }
}
