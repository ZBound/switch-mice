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

    // Lift-off index (1-based, EEPROM offset 644) to mm. The scale depends on the sensor generation:
    // PAW3950U / PAW3955U models use the "LV" scale, legacy PAW3398 models the "MV" scale.
    private static readonly double[] LodScaleLv = { 0.7, 0.8, 0.9, 1.0, 1.1, 1.2, 1.3, 1.4, 1.5, 1.6, 1.7 };
    private static readonly double[] LodScaleMv = { 1.0, 1.1, 1.2, 1.3, 1.4, 1.5, 1.6, 1.7, 1.8, 1.9, 2.0 };

    internal static double[] LodScaleFor(string sensor) =>
        sensor.Contains("3398", StringComparison.OrdinalIgnoreCase) ? LodScaleMv : LodScaleLv;

    /// <summary>First scan of a device waits this long for its first status heartbeat (~every 3 s).</summary>
    private const int StatusFirstWaitMs = 3500;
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
            if (HidTrace.On) HidTrace.Log($"RAPOO TX {HidTrace.Hex(pkt[..8])} -> RX {HidTrace.Hex(resp)}");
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

        long started = Environment.TickCount64;
        var statusIfaces = RapooStatusMonitor.Candidates(interfaces);
        RapooStatusMonitor.Ensure(statusIfaces); // listen while the EEPROM reads below run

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
            var lodScale = LodScaleFor(state.Sensor);
            if (lodIdx >= 1 && lodIdx <= lodScale.Length)
            {
                state.LiftOffDistance = $"{lodScale[lodIdx - 1]:0.0} mm";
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

        // Battery from the status heartbeat (report 0x07, byte 8). No charging flag is known in it.
        var status = RapooStatusMonitor.Latest(statusIfaces, started + StatusFirstWaitMs);
        if (status != null)
        {
            state.BatteryPercent = status[8];
            state.Capabilities |= MouseCapabilities.ReadBattery;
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

/// <summary>
/// Rapoo mice push a status input report (id 0x07, about every 3 s) on the vendor collection
/// (UsagePage 0xFF00, Usage 0x0002, sometimes the 0x000E collection): byte 1 low nibble = link
/// (0 wireless, 2 wired), bytes 3..6 = live DPI X/Y, byte 8 = battery %. It cannot be requested,
/// so one background reader per collection keeps the latest copy; it ends when the device goes away.
/// </summary>
internal static class RapooStatusMonitor
{
    public const byte StatusReportId = 0x07;
    private const int MaxAgeMs = 30_000;

    private sealed class Listener
    {
        public volatile byte[]? Last;
        public long At;
        public readonly ManualResetEvent First = new(false);
    }

    private static readonly Dictionary<string, Listener> Listeners = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    public static List<HidDeviceInfo> Candidates(IReadOnlyList<HidDeviceInfo> interfaces) =>
        interfaces.Where(i => i.UsagePage == 0xFF00 && i.InputReportLength >= 9)
            .OrderBy(i => i.Usage == 0x0002 ? 0 : i.Usage == 0x000E ? 1 : 2)
            .Take(2)
            .ToList();

    public static void Ensure(IEnumerable<HidDeviceInfo> candidates)
    {
        lock (Gate)
        {
            foreach (var c in candidates)
            {
                if (Listeners.ContainsKey(c.DevicePath)) continue;
                var l = new Listener();
                Listeners[c.DevicePath] = l;
                var path = c.DevicePath;
                int len = c.InputReportLength;
                new Thread(() => Run(path, len, l)) { IsBackground = true, Name = "Rapoo status" }.Start();
            }
        }
    }

    /// <summary>Freshest status report; waits until <paramref name="waitUntilTick"/> only if none has arrived yet.</summary>
    public static byte[]? Latest(IEnumerable<HidDeviceInfo> candidates, long waitUntilTick)
    {
        List<Listener> ls;
        lock (Gate)
            ls = candidates.Select(c => Listeners.GetValueOrDefault(c.DevicePath)).OfType<Listener>().ToList();
        if (ls.Count == 0) return null;

        if (ls.All(l => l.Last == null))
        {
            int wait = (int)Math.Max(0, waitUntilTick - Environment.TickCount64);
            if (wait > 0) WaitHandle.WaitAny(ls.Select(l => (WaitHandle)l.First).ToArray(), wait);
        }

        long now = Environment.TickCount64;
        return ls.Where(l => l.Last != null && now - Interlocked.Read(ref l.At) <= MaxAgeMs)
            .OrderByDescending(l => Interlocked.Read(ref l.At))
            .Select(l => l.Last)
            .FirstOrDefault();
    }

    internal static bool IsStatusReport(byte[] r) => r.Length >= 9 && r[0] == StatusReportId && r[8] <= 100;

    private static void Run(string path, int length, Listener l)
    {
        try
        {
            using var h = NativeHid.OpenReadWrite(path, overlapped: true);
            if (h.IsInvalid) return;
            using var reader = new HidInputReader(h, length);
            while (true)
            {
                var data = reader.Begin();
                if (data == null)
                {
                    if (reader.Failed) return;
                    reader.Event.WaitOne();
                    data = reader.End();
                    if (reader.Failed) return;
                }
                if (data != null && HidTrace.On) HidTrace.Log($"RAPOO IN {HidTrace.Hex(data)}");
                if (data != null && IsStatusReport(data))
                {
                    l.Last = data;
                    Interlocked.Exchange(ref l.At, Environment.TickCount64);
                    l.First.Set();
                }
            }
        }
        catch
        {
            // Best effort: battery simply stays unknown.
        }
        finally
        {
            lock (Gate)
                if (Listeners.TryGetValue(path, out var cur) && ReferenceEquals(cur, l))
                    Listeners.Remove(path);
        }
    }
}
