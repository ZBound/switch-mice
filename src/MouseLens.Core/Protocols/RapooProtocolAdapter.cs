using Microsoft.Win32.SafeHandles;
using MouseLens.Core.Hid;
using MouseLens.Core.Models;

namespace MouseLens.Core.Protocols;

public sealed class RapooProtocolAdapter : IMouseProtocolAdapter
{
    public string Name => "Rapoo VT/Nordic EEPROM";

    private const int Profile0Base = 1536;
    private const byte CmdReadEeprom = 0xA4;
    private const byte CmdWriteEeprom = 0xA5;
    private const byte ConnWireless = 0xA5;
    private const byte ConnWired = 0xFF;

    private static readonly double[] LodScaleLv = { 0.7, 0.8, 0.9, 1.0, 1.1, 1.2, 1.3, 1.4, 1.5, 1.6, 1.7 };
    private static readonly Dictionary<byte, int> PollingCodeToHz = new()
    {
        [8] = 125, [4] = 250, [2] = 500, [1] = 1000, [132] = 2000, [130] = 4000, [129] = 8000
    };
    private static readonly Dictionary<int, byte> HzToPollingCode = new()
    {
        [125] = 8, [250] = 4, [500] = 2, [1000] = 1, [2000] = 132, [4000] = 130, [8000] = 129
    };

    public bool CanHandle(IReadOnlyList<HidDeviceInfo> interfaces, DeviceRegistryEntry? registryEntry)
    {
        bool isRapoo = registryEntry?.Protocol.Equals("rapoo", StringComparison.OrdinalIgnoreCase) == true
                       || interfaces.Any(i => i.VendorId == 0x24AE);
        if (!isRapoo) return false;
        return FindOutInterface(interfaces) != null && FindFeatInterface(interfaces) != null;
    }

    private static HidDeviceInfo? FindOutInterface(IReadOnlyList<HidDeviceInfo> interfaces) =>
        interfaces.FirstOrDefault(i => i.UsagePage == 0xFF00 && i.Usage == 0x000E && i.OutputReportLength == 33)
        ?? interfaces.FirstOrDefault(i => i.UsagePage == 0xFF00 && i.OutputReportLength == 33);

    private static HidDeviceInfo? FindFeatInterface(IReadOnlyList<HidDeviceInfo> interfaces) =>
        interfaces.FirstOrDefault(i => i.UsagePage == 0xFF00 && i.Usage == 0x000F && i.FeatureReportLength == 33)
        ?? interfaces.FirstOrDefault(i => i.UsagePage == 0xFF00 && i.FeatureReportLength == 33);

    private static byte[]? SendEepromCmd(SafeFileHandle hOut, SafeFileHandle hFeat, byte conn, byte cmd, int offset, byte[]? writeData, byte readLen)
    {
        int addr = Profile0Base + offset;
        var pkt = new byte[33];
        pkt[0] = 0x06; // Report ID 6
        pkt[1] = conn;
        pkt[2] = cmd;
        pkt[3] = writeData != null ? (byte)writeData.Length : readLen;
        pkt[4] = (byte)(addr & 0xFF);
        pkt[5] = (byte)((addr >> 8) & 0xFF);
        pkt[6] = (byte)((addr >> 16) & 0xFF);
        pkt[7] = (byte)((addr >> 24) & 0xFF);
        if (writeData != null)
            Array.Copy(writeData, 0, pkt, 8, Math.Min(writeData.Length, 25));

        if (!NativeHid.WriteOutput(hOut, pkt))
            return null;

        for (int retry = 0; retry < 8; retry++)
        {
            Thread.Sleep(40);
            var resp = new byte[33];
            resp[0] = 0x08; // Report ID 8
            if (!NativeHid.HidD_GetFeature(hFeat, resp, 33))
                return null;
            if (resp[0] == 0x01)
                return resp;
            if (resp[0] != 0x02) // not busy
                return null;
        }
        return null;
    }

    private static byte DetectConnection(SafeFileHandle hOut, SafeFileHandle hFeat, out byte[]? curResp)
    {
        foreach (byte conn in new[] { ConnWireless, ConnWired })
        {
            var r = SendEepromCmd(hOut, hFeat, conn, CmdReadEeprom, 662, null, 4);
            if (r != null)
            {
                curResp = r;
                return conn;
            }
        }
        curResp = null;
        return ConnWireless;
    }

    public bool TryReadState(IReadOnlyList<HidDeviceInfo> interfaces, MouseDeviceState state)
    {
        var outIf = FindOutInterface(interfaces);
        var featIf = FindFeatInterface(interfaces);
        if (outIf == null || featIf == null) return false;

        using var hOut = NativeHid.OpenReadWrite(outIf.DevicePath);
        using var hFeat = NativeHid.OpenQuery(featIf.DevicePath);
        if (hOut.IsInvalid || hFeat.IsInvalid) return false;

        byte conn = DetectConnection(hOut, hFeat, out var gearCurResp);
        if (gearCurResp == null) return false;

        var rx = SendEepromCmd(hOut, hFeat, conn, CmdReadEeprom, 648, null, 14);
        var ry = SendEepromCmd(hOut, hFeat, conn, CmdReadEeprom, 712, null, 14);
        var perf = SendEepromCmd(hOut, hFeat, conn, CmdReadEeprom, 640, null, 8);
        var sett = SendEepromCmd(hOut, hFeat, conn, CmdReadEeprom, 704, null, 6);

        if (rx == null || ry == null) return false;

        int enabledStages = Math.Clamp(gearCurResp[4] + 1, 1, 7);
        int activeIdx = Math.Clamp((int)gearCurResp[6], 0, 6);

        var stagesX = new List<int>(7);
        var stagesY = new List<int>(7);
        for (int i = 0; i < 7; i++)
        {
            stagesX.Add(rx[4 + i * 2] | (rx[4 + i * 2 + 1] << 8));
            stagesY.Add(ry[4 + i * 2] | (ry[4 + i * 2 + 1] << 8));
        }

        state.ProtocolName = Name;
        state.ConnectionType = conn == ConnWireless ? "2.4G 无线" : "USB 有线";
        state.EnabledStageCount = enabledStages;
        state.ActiveStageIndex = activeIdx;
        state.DpiStages = stagesX;
        state.DpiX = stagesX[activeIdx];
        state.DpiY = stagesY[activeIdx];
        state.Capabilities |= MouseCapabilities.ReadDpi | MouseCapabilities.WriteDpi | MouseCapabilities.DpiStages;
        state.SupportedPollingRates = new List<int> { 125, 250, 500, 1000, 2000, 4000, 8000 };

        if (perf != null)
        {
            if (PollingCodeToHz.TryGetValue(perf[4], out int hz))
            {
                state.PollingRateHz = hz;
                state.Capabilities |= MouseCapabilities.ReadPollingRate | MouseCapabilities.WritePollingRate;
            }
            int lodIdx = perf[8];
            if (lodIdx >= 1 && lodIdx <= LodScaleLv.Length)
            {
                state.LiftOffDistance = $"{LodScaleLv[lodIdx - 1]:0.0} mm";
                state.Capabilities |= MouseCapabilities.LiftOffDistance;
            }
            state.MotionSync = perf[9] != 0;
            state.Capabilities |= MouseCapabilities.MotionSync;
        }

        if (sett != null)
        {
            byte corr = sett[7];
            state.LinearCorrection = (corr & 0x01) != 0;
            state.RippleControl = ((corr >> 1) & 0x01) != 0;
            state.Capabilities |= MouseCapabilities.LinearCorrection | MouseCapabilities.RippleControl;
        }

        state.StatusNote = "板载 EEPROM 直读成功";
        return true;
    }

    public bool TryApplySettings(IReadOnlyList<HidDeviceInfo> interfaces, MouseDeviceState currentState, MouseSettingsPatch patch, out string message)
    {
        var outIf = FindOutInterface(interfaces);
        var featIf = FindFeatInterface(interfaces);
        if (outIf == null || featIf == null)
        {
            message = "未找到雷柏 HID 控制接口";
            return false;
        }

        using var hOut = NativeHid.OpenReadWrite(outIf.DevicePath);
        using var hFeat = NativeHid.OpenQuery(featIf.DevicePath);
        if (hOut.IsInvalid || hFeat.IsInvalid)
        {
            message = "无法打开雷柏 HID 句柄";
            return false;
        }

        byte conn = DetectConnection(hOut, hFeat, out _);
        int stageIdx = patch.ActiveStageIndex ?? currentState.ActiveStageIndex ?? 0;

        if (patch.ActiveStageIndex.HasValue)
        {
            byte idx = (byte)Math.Clamp(patch.ActiveStageIndex.Value, 0, 6);
            if (SendEepromCmd(hOut, hFeat, conn, CmdWriteEeprom, 664, new[] { idx }, 0) == null)
            {
                message = "切换雷柏 DPI 档位失败";
                return false;
            }
        }

        if (patch.Dpi.HasValue)
        {
            int dpi = Math.Clamp(patch.Dpi.Value, 50, currentState.MaxDpi);
            byte[] val = { (byte)(dpi & 0xFF), (byte)((dpi >> 8) & 0xFF) };
            if (SendEepromCmd(hOut, hFeat, conn, CmdWriteEeprom, 648 + stageIdx * 2, val, 0) == null ||
                SendEepromCmd(hOut, hFeat, conn, CmdWriteEeprom, 712 + stageIdx * 2, val, 0) == null)
            {
                message = "写入雷柏 DPI 失败";
                return false;
            }
        }

        if (patch.PollingRateHz.HasValue && HzToPollingCode.TryGetValue(patch.PollingRateHz.Value, out byte pCode))
        {
            if (SendEepromCmd(hOut, hFeat, conn, CmdWriteEeprom, 640, new[] { pCode }, 0) == null)
            {
                message = "写入雷柏回报率失败";
                return false;
            }
        }

        if (patch.MotionSync.HasValue)
        {
            byte ms = patch.MotionSync.Value ? (byte)1 : (byte)0;
            if (SendEepromCmd(hOut, hFeat, conn, CmdWriteEeprom, 645, new[] { ms }, 0) == null)
            {
                message = "写入雷柏移动同步失败";
                return false;
            }
        }

        if (patch.LinearCorrection.HasValue || patch.RippleControl.HasValue)
        {
            bool lin = patch.LinearCorrection ?? currentState.LinearCorrection ?? false;
            bool rip = patch.RippleControl ?? currentState.RippleControl ?? false;
            byte corr = (byte)((lin ? 1 : 0) | (rip ? 2 : 0));
            if (SendEepromCmd(hOut, hFeat, conn, CmdWriteEeprom, 707, new[] { corr }, 0) == null)
            {
                message = "写入雷柏直线/波纹修正失败";
                return false;
            }
        }

        message = "已写入雷柏板载内存";
        return true;
    }
}
