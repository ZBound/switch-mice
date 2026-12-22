using MouseLens.Core.Hid;
using MouseLens.Core.Models;

namespace MouseLens.Core.Protocols;

/// <summary>
/// Common Chinese 2.4G / Compx / ATK / VGN / VXE / MCHOSE / Darmoshark / Attack Shark HID adapter.
/// Supports standard 17-byte Compx battery/status queries (Report ID 0x08, Cmd 0x04) used across many Nordic/Compx mice.
/// </summary>
public sealed class CompxCommonAdapter : IMouseProtocolAdapter
{
    public string Name => "Compx / 国产公版 HID";

    private static readonly HashSet<ushort> KnownVids = new()
    {
        0x373B, // ATK / VXE / VGN
        0x3554, // Compx / VGN / Darmoshark / Attack Shark / Lamzu / Pulsar
        0x3710, // MCHOSE
        0x25A7, // Areson / Compx
        0x1EA7  // Compx / Gaming
    };

    public bool CanHandle(IReadOnlyList<HidDeviceInfo> interfaces, DeviceRegistryEntry? registryEntry)
    {
        bool matched = registryEntry?.Protocol.Equals("compx", StringComparison.OrdinalIgnoreCase) == true
                       || interfaces.Any(i => KnownVids.Contains(i.VendorId));
        return matched && FindVendorInterface(interfaces) != null;
    }

    private static HidDeviceInfo? FindVendorInterface(IReadOnlyList<HidDeviceInfo> interfaces) =>
        interfaces.FirstOrDefault(i => i.UsagePage >= 0xFF00 && i.OutputReportLength == 17 && i.InputReportLength == 17)
        ?? interfaces.FirstOrDefault(i => i.UsagePage >= 0xFF00 && i.OutputReportLength >= 17 && i.InputReportLength >= 17);

    private static byte CompxChecksum(byte[] pkt)
    {
        int sum = 0;
        for (int i = 0; i < 16; i++) sum += pkt[i];
        return (byte)((0x55 - sum) & 0xFF);
    }

    public bool TryReadState(IReadOnlyList<HidDeviceInfo> interfaces, MouseDeviceState state)
    {
        var ctl = FindVendorInterface(interfaces);
        if (ctl == null) return false;

        using var h = NativeHid.OpenReadWrite(ctl.DevicePath, overlapped: true);
        if (h.IsInvalid) return false;

        int len = Math.Max((int)ctl.OutputReportLength, 17);
        var req = new byte[len];
        req[0] = 0x08; // Report ID 8
        req[1] = 0x04; // Query battery & basic status
        req[16] = CompxChecksum(req);

        if (!NativeHid.WriteOutput(h, req))
            return false;

        var resp = NativeHid.ReadInputWithTimeout(h, ctl.InputReportLength, 250);
        if (resp == null || resp.Length < 10)
            return false;

        if (resp[1] == 0x04 && resp[6] <= 100)
        {
            state.ProtocolName = Name;
            state.BatteryPercent = resp[6];
            state.IsCharging = resp[7] == 1;
            state.Capabilities |= MouseCapabilities.ReadBattery;
            state.StatusNote = "公版 HID 电量直读成功；该固件未公开 DPI 读取指令（回报率可在「实测」页检测）";
            return true;
        }

        return false;
    }

    public bool TryApplySettings(IReadOnlyList<HidDeviceInfo> interfaces, MouseDeviceState currentState, MouseSettingsPatch patch, out string message)
    {
        message = "当前公版固件暂不支持免驱写入，请使用厂商网页驱动";
        return false;
    }
}
