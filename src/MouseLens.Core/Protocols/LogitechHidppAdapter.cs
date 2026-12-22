using MouseLens.Core.Hid;
using MouseLens.Core.Models;

namespace MouseLens.Core.Protocols;

/// <summary>
/// Logitech HID++ 2.0. Finds the mouse behind a receiver (slots 1..6) or a direct USB / Bluetooth
/// device (index 0xFF), reads its real name, and talks to whichever generation of each feature it has:
/// DPI 0x2202 → 0x2201, report rate 0x8061 → 0x8060, battery 0x1004 → 0x1000 → 0x1001,
/// plus the onboard-profiles mode (0x8100) so the card can warn before a write.
/// </summary>
public sealed class LogitechHidppAdapter : IMouseProtocolAdapter
{
    public string Name => "Logitech HID++ 2.0";

    public const string SleepNote = "鼠标休眠中，移动后点击刷新";

    private const ushort FeatDeviceName = 0x0005;
    private const ushort FeatBatteryStatus = 0x1000;
    private const ushort FeatBatteryVoltage = 0x1001;
    private const ushort FeatUnifiedBattery = 0x1004;
    private const ushort FeatAdjustableDpi = 0x2201;
    private const ushort FeatExtendedDpi = 0x2202;
    private const ushort FeatReportRate = 0x8060;
    private const ushort FeatExtendedReportRate = 0x8061;
    private const ushort FeatOnboardProfiles = 0x8100;

    private const byte DirectIndex = 0xFF;
    private const int MaxSaneDpi = 60000;

    // HID++ 1.0 errors a receiver returns for a slot (Solaar semantics).
    private const byte ErrConnectFail = 0x04;   // paired device unreachable
    private const byte ErrUnknownDevice = 0x08; // nothing (reachable) at this index
    private const byte ErrResource = 0x09;      // paired device unreachable

    public bool CanHandle(IReadOnlyList<HidDeviceInfo> interfaces, DeviceRegistryEntry? registryEntry)
    {
        bool isLogi = registryEntry?.Protocol.Equals("logitech_hidpp", StringComparison.OrdinalIgnoreCase) == true
                      || interfaces.Any(i => i.VendorId == 0x046D);
        return isLogi && HidppChannel.HasInterface(interfaces);
    }

    // ─────────────────────────── Discovery ───────────────────────────

    private readonly record struct Target(byte? DevIdx, bool Asleep);

    /// <summary>
    /// Pings the preferred index first, then 0xFF (direct device) and receiver slots 1..6, and keeps
    /// the first device whose 0x0005 type is a pointing device. A device without 0x0005 is used only
    /// when no typed mouse answers.
    /// </summary>
    private static Target FindMouse(HidppChannel ch, int? preferred)
    {
        var order = new List<byte>();
        if (preferred is >= 0 and <= 0xFF) order.Add((byte)preferred.Value);
        order.Add(DirectIndex);
        for (byte s = 1; s <= 6; s++) order.Add(s);

        byte? untyped = null;
        bool anyOnline = false, unreachable = false, unknownSlot = false;

        foreach (byte idx in order.Distinct())
        {
            var ping = ch.Ping(idx);
            if (ping.Ok)
            {
                anyOnline = true;
                int? kind = ReadKind(ch, idx);
                if (kind is 3 or 4 or 5) return new Target(idx, false); // mouse / touchpad / trackball
                if (kind == null) untyped ??= idx;
                if (idx == DirectIndex) break; // a direct device answered: there is no receiver to walk
                continue;
            }

            if (ping.Result == HidppResult.Hidpp10Error && idx != DirectIndex)
            {
                if (ping.ErrorCode is ErrConnectFail or ErrResource) unreachable = true;
                else if (ping.ErrorCode == ErrUnknownDevice) unknownSlot = true;
            }
        }

        if (untyped != null) return new Target(untyped, false);
        // Paired-but-unreachable is a sleeping mouse. "Unknown device" on every slot of a receiver
        // that has nothing online is the same situation on receivers that do not tell the two apart.
        return new Target(null, unreachable || (unknownSlot && !anyOnline));
    }

    private static int? ReadKind(HidppChannel ch, byte dev)
    {
        var f = ch.Feature(dev, FeatDeviceName);
        if (f == null) return null;
        var r = ch.Request(dev, f.Value, 0x02); // getDeviceType
        return r.Ok ? r.P(0) : null;
    }

    private static string? ReadName(HidppChannel ch, byte dev)
    {
        var f = ch.Feature(dev, FeatDeviceName);
        if (f == null) return null;
        var count = ch.Request(dev, f.Value, 0x00); // getDeviceNameCount
        if (!count.Ok) return null;
        int len = Math.Min((int)count.P(0), 64);
        var bytes = new List<byte>(len);
        while (bytes.Count < len)
        {
            var part = ch.Request(dev, f.Value, 0x01, (byte)bytes.Count); // getDeviceName(charIndex)
            if (!part.Ok) break;
            int before = bytes.Count;
            foreach (byte b in part.Params)
            {
                if (b == 0 || bytes.Count >= len) break;
                bytes.Add(b);
            }
            if (bytes.Count == before) break;
        }
        string name = System.Text.Encoding.UTF8.GetString(bytes.ToArray()).Trim();
        return name.Length == 0 ? null : name;
    }

    // ─────────────────────────── Read ───────────────────────────

    public bool TryReadState(IReadOnlyList<HidDeviceInfo> interfaces, MouseDeviceState state)
    {
        using var ch = HidppChannel.Open(interfaces);
        if (ch == null) return false;

        state.ProtocolName = Name;
        var target = FindMouse(ch, state.ProtocolDeviceIndex);
        if (target.DevIdx is not byte dev)
        {
            if (target.Asleep) state.StatusNote = SleepNote;
            return false;
        }

        state.ProtocolDeviceIndex = dev;
        if (dev != DirectIndex && !state.ConnectionType.Contains("无线"))
            state.ConnectionType = "2.4G 无线";
        else if (dev == DirectIndex && interfaces.Any(i => i.UsagePage == 0xFF43))
            state.ConnectionType = "蓝牙";

        if (ReadName(ch, dev) is { } name)
            state.Model = name;

        bool readAny = ReadDpi(ch, dev, state);
        readAny |= ReadReportRate(ch, dev, state);
        readAny |= ReadBattery(ch, dev, state);

        string? mode = ReadOnboardMode(ch, dev);
        state.StatusNote = mode ?? (readAny ? "HID++ 2.0 直读成功" : "HID++ 2.0 已连接，未读到可用参数");
        return readAny;
    }

    private static bool ReadDpi(HidppChannel ch, byte dev, MouseDeviceState state)
    {
        if (ch.Feature(dev, FeatExtendedDpi) is byte ext)
        {
            var p = ch.Request(dev, ext, 0x05, 0x00); // getSensorDpiParameters(sensor 0)
            if (p.Ok && IsSaneDpi(p.U16(1)))
            {
                var caps = ch.Request(dev, ext, 0x01, 0x00); // getCapabilities: [2] bit0 = Y axis
                bool hasY = caps.Ok && (caps.P(2) & 0x01) != 0;
                int x = p.U16(1), y = p.U16(5);
                state.DpiX = x;
                state.DpiY = hasY && IsSaneDpi(y) ? y : x;
                ApplyRange(state, HidppCodec.ParseDpiList(ReadExtendedDpiList(ch, dev, ext)));
                state.Capabilities |= MouseCapabilities.ReadDpi | MouseCapabilities.WriteDpi;
                return true;
            }
        }

        if (ch.Feature(dev, FeatAdjustableDpi) is byte dpi)
        {
            var r = ch.Request(dev, dpi, 0x02, 0x00); // getSensorDpi(sensor 0)
            if (r.Ok && IsSaneDpi(r.U16(1)))
            {
                state.DpiX = state.DpiY = r.U16(1);
                var list = ch.Request(dev, dpi, 0x01, 0x00); // getSensorDpiList(sensor 0)
                if (list.Ok) ApplyRange(state, HidppCodec.ParseDpiList(list.Params.AsSpan(1)));
                state.Capabilities |= MouseCapabilities.ReadDpi | MouseCapabilities.WriteDpi;
                return true;
            }
        }
        return false;
    }

    /// <summary>getSensorDpiRanges(sensor 0, X axis, page): 3 header bytes per page, list ends with 0x0000.</summary>
    private static byte[] ReadExtendedDpiList(HidppChannel ch, byte dev, byte ext)
    {
        var bytes = new List<byte>();
        for (byte page = 0; page < 8; page++)
        {
            var r = ch.Request(dev, ext, 0x02, 0x00, 0x00, page);
            if (!r.Ok || r.Params.Length <= 3) break;
            bytes.AddRange(r.Params.Skip(3));
            if (bytes.Count >= 2 && bytes[^1] == 0 && bytes[^2] == 0) break;
        }
        return bytes.ToArray();
    }

    private static void ApplyRange(MouseDeviceState state, HidppCodec.DpiRange? range)
    {
        if (range is not { } r || !IsSaneDpi(r.Min) || !IsSaneDpi(r.Max) || r.Max <= r.Min) return;
        state.MinDpi = r.Min;
        state.MaxDpi = r.Max;
        if (r.Step is > 0 and <= 1000) state.DpiStep = r.Step;
    }

    private static bool IsSaneDpi(int dpi) => dpi is >= 50 and <= MaxSaneDpi;

    private static bool ReadReportRate(HidppChannel ch, byte dev, MouseDeviceState state)
    {
        if (ch.Feature(dev, FeatExtendedReportRate) is byte ext)
        {
            var cur = ch.Request(dev, ext, 0x02); // getReportRate → rate index
            int? hz = HidppCodec.ExtendedRateIndexToHz(cur.P(0));
            if (cur.Ok && hz != null)
            {
                var list = ch.Request(dev, ext, 0x01); // getReportRateList → u16 bitmask
                var rates = list.Ok ? HidppCodec.ExtendedRateMaskToHz(list.U16(0)) : new List<int>();
                if (!rates.Contains(hz.Value)) rates = rates.Append(hz.Value).OrderBy(v => v).ToList();
                state.PollingRateHz = hz;
                state.SupportedPollingRates = rates;
                state.Capabilities |= MouseCapabilities.ReadPollingRate | MouseCapabilities.WritePollingRate;
                return true;
            }
        }

        if (ch.Feature(dev, FeatReportRate) is byte rr)
        {
            var cur = ch.Request(dev, rr, 0x01); // getReportRate → milliseconds
            if (cur.Ok && cur.P(0) is >= 1 and <= 8)
            {
                int hz = 1000 / cur.P(0);
                var list = ch.Request(dev, rr, 0x00); // getReportRateList → bit n = (n+1) ms
                var rates = list.Ok ? HidppCodec.LegacyRateMaskToHz(list.P(0)) : new List<int>();
                if (!rates.Contains(hz)) rates = rates.Append(hz).OrderBy(v => v).ToList();
                state.PollingRateHz = hz;
                state.SupportedPollingRates = rates;
                state.Capabilities |= MouseCapabilities.ReadPollingRate | MouseCapabilities.WritePollingRate;
                return true;
            }
        }
        return false;
    }

    private static bool ReadBattery(HidppChannel ch, byte dev, MouseDeviceState state)
    {
        if (ch.Feature(dev, FeatUnifiedBattery) is byte uni)
        {
            var r = ch.Request(dev, uni, 0x01); // get_status: [0] %, [1] level flags, [2] charging
            if (r.Ok && HidppCodec.UnifiedBatteryPercent(r.P(0), r.P(1)) is int pct)
            {
                state.BatteryPercent = pct;
                state.IsCharging = r.P(2) is 1 or 2 or 3;
                state.Capabilities |= MouseCapabilities.ReadBattery;
                return true;
            }
        }

        if (ch.Feature(dev, FeatBatteryStatus) is byte std)
        {
            var r = ch.Request(dev, std, 0x00); // getBatteryLevelStatus: [0] %, [2] status
            if (r.Ok && r.P(0) is > 0 and <= 100)
            {
                state.BatteryPercent = r.P(0);
                state.IsCharging = r.P(2) is 1 or 2 or 3 or 4;
                state.Capabilities |= MouseCapabilities.ReadBattery;
                return true;
            }
        }

        if (ch.Feature(dev, FeatBatteryVoltage) is byte volt)
        {
            var r = ch.Request(dev, volt, 0x00); // getBatteryInfo: [0..1] mV, [2] flags
            int mv = r.U16(0);
            if (r.Ok && mv is > 2500 and < 5000)
            {
                byte flags = r.P(2);
                state.BatteryPercent = HidppCodec.VoltageToPercent(mv);
                // bit 7 = external power; bits 0..1: 0 charging, 1 full, 2 not charging
                state.IsCharging = (flags & 0x80) != 0 && (flags & 0x03) is 0 or 1;
                state.Capabilities |= MouseCapabilities.ReadBattery;
                return true;
            }
        }
        return false;
    }

    private static int? ReadOnboardModeValue(HidppChannel ch, byte dev)
    {
        if (ch.Feature(dev, FeatOnboardProfiles) is not byte f) return null;
        var r = ch.Request(dev, f, 0x02); // getOnboardMode: 1 = onboard, 2 = host
        return r.Ok ? r.P(0) : null;
    }

    private static string? ReadOnboardMode(HidppChannel ch, byte dev) => ReadOnboardModeValue(ch, dev) switch
    {
        1 => "板载内存模式：DPI / 回报率以板载配置文件为准，G HUB 或切换配置文件可能覆盖这里的修改",
        2 => "主机模式：设置由 G HUB 等软件接管，写入后可能被它改回",
        _ => null
    };

    // ─────────────────────────── Write ───────────────────────────

    public bool TryApplySettings(IReadOnlyList<HidDeviceInfo> interfaces, MouseDeviceState currentState, MouseSettingsPatch patch, out string message)
    {
        using var ch = HidppChannel.Open(interfaces);
        if (ch == null) { message = "无法打开罗技 HID++ 接口"; return false; }

        var target = FindMouse(ch, currentState.ProtocolDeviceIndex);
        if (target.DevIdx is not byte dev)
        {
            message = target.Asleep ? SleepNote : "罗技设备未响应 HID++";
            return false;
        }

        if (patch.Dpi.HasValue && !WriteDpi(ch, dev, currentState, patch.Dpi.Value, out message))
            return false;

        if (patch.PollingRateHz.HasValue && !WriteReportRate(ch, dev, patch.PollingRateHz.Value, out message))
            return false;

        message = "已写入罗技 HID++ 2.0";
        return true;
    }

    private static bool WriteDpi(HidppChannel ch, byte dev, MouseDeviceState current, int requested, out string message)
    {
        int dpi = Math.Clamp(requested, current.MinDpi, current.MaxDpi);
        byte hi = (byte)(dpi >> 8), lo = (byte)(dpi & 0xFF);

        if (ch.Feature(dev, FeatExtendedDpi) is byte ext)
        {
            // Keep the sensor's current lift-off setting; X and Y get the same value.
            var p = ch.Request(dev, ext, 0x05, 0x00);
            if (!p.Ok) { message = "读取罗技 DPI 参数失败"; return false; }
            var w = ch.Request(dev, ext, 0x06, 0x00, hi, lo, hi, lo, p.P(9)); // setSensorDpiParameters
            message = w.Ok ? "" : $"写入罗技 DPI 失败{ErrorSuffix(w)}";
            return w.Ok;
        }

        if (ch.Feature(dev, FeatAdjustableDpi) is byte adj)
        {
            var w = ch.Request(dev, adj, 0x03, 0x00, hi, lo); // setSensorDpi
            message = w.Ok ? "" : $"写入罗技 DPI 失败{ErrorSuffix(w)}";
            return w.Ok;
        }

        message = "该罗技鼠标没有可写的 DPI 功能（0x2202 / 0x2201）";
        return false;
    }

    private static bool WriteReportRate(HidppChannel ch, byte dev, int hz, out string message)
    {
        if (ch.Feature(dev, FeatExtendedReportRate) is byte ext)
        {
            var list = ch.Request(dev, ext, 0x01);
            if (HidppCodec.HzToExtendedRateIndex(hz) is not byte idx
                || (list.Ok && !HidppCodec.ExtendedRateMaskToHz(list.U16(0)).Contains(hz)))
            {
                message = $"该罗技鼠标不支持 {hz} Hz";
                return false;
            }
            var w = ch.Request(dev, ext, 0x03, idx); // setReportRate(index)
            message = w.Ok ? "" : $"写入罗技回报率失败{ErrorSuffix(w)}";
            return w.Ok;
        }

        if (ch.Feature(dev, FeatReportRate) is byte rr)
        {
            if (hz is not (125 or 250 or 500 or 1000))
            {
                message = $"该罗技鼠标（0x8060）最高 1000 Hz，不支持 {hz} Hz";
                return false;
            }
            var w = ch.Request(dev, rr, 0x02, (byte)(1000 / hz)); // setReportRate(ms)
            message = w.Ok ? "" : $"写入罗技回报率失败{ErrorSuffix(w)}";
            return w.Ok;
        }

        message = "该罗技鼠标没有可写的回报率功能（0x8061 / 0x8060）";
        return false;
    }

    private static string ErrorSuffix(HidppReply r) => r.Result switch
    {
        HidppResult.Hidpp20Error => $"（HID++ 错误 0x{r.ErrorCode:X2}）",
        HidppResult.Hidpp10Error => r.ErrorCode is ErrConnectFail or ErrResource or ErrUnknownDevice ? $"（{SleepNote}）" : $"（接收器错误 0x{r.ErrorCode:X2}）",
        HidppResult.Timeout => "（设备无响应）",
        _ => ""
    };
}

/// <summary>Pure HID++ payload decoding, kept apart from I/O so it can be checked without hardware.</summary>
public static class HidppCodec
{
    public readonly record struct DpiRange(int Min, int Max, int Step);

    /// <summary>
    /// DPI list shared by 0x2201 and 0x2202: big-endian u16 values ending at 0x0000; a value whose
    /// top three bits are 111 is a step, followed by the range's last value.
    /// </summary>
    public static DpiRange? ParseDpiList(ReadOnlySpan<byte> b)
    {
        int min = 0, max = 0, step = 0;
        for (int i = 0; i + 1 < b.Length;)
        {
            int v = (b[i] << 8) | b[i + 1];
            if (v == 0) break;
            if ((v >> 13) == 0b111)
            {
                if (i + 3 >= b.Length || min == 0) break;
                int last = (b[i + 2] << 8) | b[i + 3];
                if (last <= max) break;
                step = step == 0 ? v & 0x1FFF : Math.Min(step, v & 0x1FFF);
                max = last;
                i += 4;
            }
            else
            {
                if (min == 0) min = v;
                if (v > max) max = v;
                i += 2;
            }
        }
        return min > 0 && max > 0 ? new DpiRange(min, max, step) : null;
    }

    /// <summary>0x8061 rate index: 0 = 8 ms (125 Hz) … 6 = 125 µs (8000 Hz).</summary>
    public static int? ExtendedRateIndexToHz(byte index) => index <= 6 ? 125 << index : null;

    public static byte? HzToExtendedRateIndex(int hz)
    {
        for (byte i = 0; i <= 6; i++)
            if (125 << i == hz) return i;
        return null;
    }

    public static List<int> ExtendedRateMaskToHz(int mask) =>
        Enumerable.Range(0, 7).Where(i => (mask & (1 << i)) != 0).Select(i => 125 << i).ToList();

    /// <summary>0x8060 list: bit n means (n+1) ms is supported; only whole-Hz rates are offered.</summary>
    public static List<int> LegacyRateMaskToHz(byte mask) =>
        Enumerable.Range(0, 8).Where(n => (mask & (1 << n)) != 0 && 1000 % (n + 1) == 0)
            .Select(n => 1000 / (n + 1)).OrderBy(v => v).ToList();

    /// <summary>0x1004 state of charge, or the level flags when the device reports no percentage.</summary>
    public static int? UnifiedBatteryPercent(byte soc, byte levelFlags)
    {
        if (soc is > 0 and <= 100) return soc;
        if ((levelFlags & 0x08) != 0) return 90;
        if ((levelFlags & 0x04) != 0) return 50;
        if ((levelFlags & 0x02) != 0) return 20;
        if ((levelFlags & 0x01) != 0) return 5;
        return null;
    }

    // Single-cell Li-ion discharge curve (mV → %), linear between points.
    private static readonly (int Mv, int Pct)[] VoltageCurve =
    {
        (4186, 100), (4067, 90), (3989, 80), (3922, 70), (3859, 60), (3811, 50),
        (3778, 40), (3751, 30), (3717, 20), (3671, 10), (3646, 5), (3579, 2), (3500, 0)
    };

    /// <summary>0x1001 reports only millivolts; the percentage is an estimate from the curve above.</summary>
    public static int VoltageToPercent(int mv)
    {
        if (mv >= VoltageCurve[0].Mv) return 100;
        for (int i = 1; i < VoltageCurve.Length; i++)
        {
            var (hiMv, hiPct) = VoltageCurve[i - 1];
            var (loMv, loPct) = VoltageCurve[i];
            if (mv >= loMv)
                return (int)Math.Round(loPct + (hiPct - loPct) * (mv - loMv) / (double)(hiMv - loMv));
        }
        return 0;
    }
}
