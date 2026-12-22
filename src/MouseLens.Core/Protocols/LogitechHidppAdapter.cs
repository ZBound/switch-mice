using Microsoft.Win32.SafeHandles;
using MouseLens.Core.Hid;
using MouseLens.Core.Models;

namespace MouseLens.Core.Protocols;

/// <summary>
/// Logitech HID++ 2.0 adapter supporting Adjustable DPI (0x2201), Battery (0x1000 / 0x1004), and Report Rate (0x8060 / 0x8061).
/// </summary>
public sealed class LogitechHidppAdapter : IMouseProtocolAdapter
{
    public string Name => "Logitech HID++ 2.0";

    private const byte SwId = 0x0A;

    public bool CanHandle(IReadOnlyList<HidDeviceInfo> interfaces, DeviceRegistryEntry? registryEntry)
    {
        bool isLogi = registryEntry?.Protocol.Equals("logitech_hidpp", StringComparison.OrdinalIgnoreCase) == true
                      || interfaces.Any(i => i.VendorId == 0x046D);
        return isLogi && FindLongInterface(interfaces) != null;
    }

    private static HidDeviceInfo? FindLongInterface(IReadOnlyList<HidDeviceInfo> interfaces) =>
        interfaces.FirstOrDefault(i => i.UsagePage == 0xFF00 && i.OutputReportLength >= 20 && i.InputReportLength >= 20)
        ?? interfaces.FirstOrDefault(i => i.UsagePage == 0xFF00 && i.OutputReportLength >= 7 && i.InputReportLength >= 7);

    private static byte[]? Transact(SafeFileHandle handle, int reportLen, byte devIdx, byte featureIdx, byte fnId, params byte[] args)
    {
        byte reportId = reportLen >= 20 ? (byte)0x11 : (byte)0x10;
        int len = reportId == 0x11 ? 20 : 7;
        var req = new byte[len];
        req[0] = reportId;
        req[1] = devIdx;
        req[2] = featureIdx;
        req[3] = (byte)((fnId << 4) | SwId);
        for (int i = 0; i < args.Length && 4 + i < len; i++)
            req[4 + i] = args[i];

        if (!NativeHid.WriteOutput(handle, req))
            return null;

        for (int attempt = 0; attempt < 5; attempt++)
        {
            var resp = NativeHid.ReadInputWithTimeout(handle, len, 180);
            if (resp == null || resp.Length < 4) return null;
            if (resp[1] == devIdx && (resp[2] == featureIdx || resp[2] == 0x8F || resp[2] == 0xFF))
                return resp;
        }
        return null;
    }

    private static byte? FindFeatureIndex(SafeFileHandle h, int reportLen, byte devIdx, ushort featureId)
    {
        var resp = Transact(h, reportLen, devIdx, 0x00, 0x00, (byte)(featureId >> 8), (byte)(featureId & 0xFF));
        if (resp == null || resp[2] == 0x8F || resp[2] == 0xFF) return null;
        return resp[4] == 0 ? null : resp[4];
    }

    private static byte? DetectDeviceIndex(SafeFileHandle h, int reportLen)
    {
        foreach (byte idx in new byte[] { 0xFF, 0x01, 0x02, 0x03 })
        {
            var ping = Transact(h, reportLen, idx, 0x00, 0x01, 0x00, 0x00, 0xAA);
            if (ping != null && ping[2] != 0x8F && ping[2] != 0xFF)
                return idx;
        }
        return null;
    }

    public bool TryReadState(IReadOnlyList<HidDeviceInfo> interfaces, MouseDeviceState state)
    {
        var ctl = FindLongInterface(interfaces);
        if (ctl == null) return false;

        using var h = NativeHid.OpenReadWrite(ctl.DevicePath, overlapped: true);
        if (h.IsInvalid) return false;

        var devIdxOpt = DetectDeviceIndex(h, ctl.OutputReportLength);
        if (devIdxOpt == null) return false;
        byte devIdx = devIdxOpt.Value;
        int len = ctl.OutputReportLength;

        state.ProtocolName = Name;
        bool readAny = false;

        // Feature 0x2201: Adjustable DPI
        var dpiFeat = FindFeatureIndex(h, len, devIdx, 0x2201);
        if (dpiFeat.HasValue)
        {
            var dpiResp = Transact(h, len, devIdx, dpiFeat.Value, 0x02, 0x00); // getSensorDpi(sensor=0)
            if (dpiResp != null && dpiResp.Length >= 7)
            {
                int dpi = (dpiResp[5] << 8) | dpiResp[6];
                if (dpi is >= 50 and <= 44000)
                {
                    state.DpiX = dpi;
                    state.DpiY = dpi;
                    state.MinDpi = 100;
                    state.Capabilities |= MouseCapabilities.ReadDpi | MouseCapabilities.WriteDpi;
                    readAny = true;
                }
            }
        }

        // Feature 0x1004 (Unified Battery) or 0x1000 (Battery Status)
        var uniBat = FindFeatureIndex(h, len, devIdx, 0x1004);
        if (uniBat.HasValue)
        {
            var bat = Transact(h, len, devIdx, uniBat.Value, 0x01);
            if (bat != null && bat.Length >= 7 && bat[4] <= 100)
            {
                state.BatteryPercent = bat[4];
                state.IsCharging = bat[6] is 1 or 2 or 3;
                state.Capabilities |= MouseCapabilities.ReadBattery;
                readAny = true;
            }
        }
        else
        {
            var stdBat = FindFeatureIndex(h, len, devIdx, 0x1000);
            if (stdBat.HasValue)
            {
                var bat = Transact(h, len, devIdx, stdBat.Value, 0x00);
                if (bat != null && bat.Length >= 7 && bat[4] <= 100)
                {
                    state.BatteryPercent = bat[4];
                    state.IsCharging = bat[6] is 1 or 2 or 3;
                    state.Capabilities |= MouseCapabilities.ReadBattery;
                    readAny = true;
                }
            }
        }

        // Feature 0x8060 (Report Rate)
        var rrFeat = FindFeatureIndex(h, len, devIdx, 0x8060);
        if (rrFeat.HasValue)
        {
            var rr = Transact(h, len, devIdx, rrFeat.Value, 0x01);
            if (rr != null && rr.Length >= 5 && rr[4] > 0)
            {
                state.PollingRateHz = 1000 / rr[4];
                state.Capabilities |= MouseCapabilities.ReadPollingRate | MouseCapabilities.WritePollingRate;
                readAny = true;
            }
        }

        if (readAny)
            state.StatusNote = "HID++ 2.0 直读成功";
        return readAny;
    }

    public bool TryApplySettings(IReadOnlyList<HidDeviceInfo> interfaces, MouseDeviceState currentState, MouseSettingsPatch patch, out string message)
    {
        var ctl = FindLongInterface(interfaces);
        if (ctl == null) { message = "未找到罗技 HID++ 接口"; return false; }

        using var h = NativeHid.OpenReadWrite(ctl.DevicePath, overlapped: true);
        if (h.IsInvalid) { message = "无法打开罗技 HID++ 句柄"; return false; }

        var devIdxOpt = DetectDeviceIndex(h, ctl.OutputReportLength);
        if (devIdxOpt == null) { message = "罗技设备未响应 HID++"; return false; }
        byte devIdx = devIdxOpt.Value;
        int len = ctl.OutputReportLength;

        if (patch.Dpi.HasValue)
        {
            var dpiFeat = FindFeatureIndex(h, len, devIdx, 0x2201);
            if (!dpiFeat.HasValue) { message = "该罗技鼠标不支持 0x2201 DPI 调节"; return false; }
            int dpi = Math.Clamp(patch.Dpi.Value, 100, currentState.MaxDpi);
            var r = Transact(h, len, devIdx, dpiFeat.Value, 0x03, 0x00, (byte)(dpi >> 8), (byte)(dpi & 0xFF));
            if (r == null) { message = "写入罗技 DPI 失败"; return false; }
        }

        if (patch.PollingRateHz.HasValue)
        {
            var rrFeat = FindFeatureIndex(h, len, devIdx, 0x8060);
            if (rrFeat.HasValue)
            {
                byte ms = (byte)Math.Clamp(1000 / Math.Max(125, patch.PollingRateHz.Value), 1, 8);
                if (Transact(h, len, devIdx, rrFeat.Value, 0x02, ms) == null)
                {
                    message = "写入罗技回报率失败";
                    return false;
                }
            }
        }

        message = "已写入罗技 HID++ 2.0";
        return true;
    }
}
