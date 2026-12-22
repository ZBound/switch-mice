using Microsoft.Win32.SafeHandles;
using MouseLens.Core.Hid;

namespace MouseLens.Core.Protocols;

internal enum HidppResult { Ok, Hidpp10Error, Hidpp20Error, Timeout, IoError }

internal readonly struct HidppReply
{
    public HidppResult Result { get; init; }
    /// <summary>Payload after the 4-byte header (report id, device index, feature index, fn|swId).</summary>
    public byte[] Params { get; init; }
    public byte ErrorCode { get; init; }
    public bool Ok => Result == HidppResult.Ok;

    public byte P(int i) => Params != null && i < Params.Length ? Params[i] : (byte)0;
    public int U16(int i) => (P(i) << 8) | P(i + 1);

    public static readonly HidppReply Timeout = new() { Result = HidppResult.Timeout, Params = Array.Empty<byte>() };
    public static readonly HidppReply IoError = new() { Result = HidppResult.IoError, Params = Array.Empty<byte>() };
}

/// <summary>
/// HID++ transport over Windows HID collections. Windows splits the vendor interface into one
/// collection per report id: requests go out on the long (0x11) collection, but a receiver answers
/// HID++ 1.0 errors (0x8F, e.g. "device asleep") with short (0x10) reports on the other collection.
/// Both are read at once, and a report only counts as the reply when device index, feature index,
/// function and software id all match; notifications and stale replies are skipped.
/// </summary>
internal sealed class HidppChannel : IDisposable
{
    public const byte ReportShort = 0x10;
    public const byte ReportLong = 0x11;
    public const byte ErrorHidpp10 = 0x8F;
    public const byte ErrorHidpp20 = 0xFF;

    private readonly SafeFileHandle? _long;
    private readonly SafeFileHandle? _short;
    private readonly List<HidInputReader> _readers = new();
    private readonly Dictionary<(byte Dev, ushort Feature), byte?> _features = new();
    private byte _swId;

    private HidppChannel(SafeFileHandle? lng, int longIn, SafeFileHandle? sht, int shortIn)
    {
        _long = lng;
        _short = sht;
        if (lng != null) _readers.Add(new HidInputReader(lng, longIn));
        if (sht != null) _readers.Add(new HidInputReader(sht, shortIn));
    }

    // 0xFF00 = receivers and USB devices; 0xFF43 = Bluetooth HID++ (long reports only).
    private static bool IsVendorPage(HidDeviceInfo i) => i.UsagePage is 0xFF00 or 0xFF43;

    private static HidDeviceInfo? FindLong(IReadOnlyList<HidDeviceInfo> ifaces) =>
        ifaces.FirstOrDefault(i => IsVendorPage(i) && i.OutputReportLength == 20 && i.InputReportLength == 20)
        ?? ifaces.FirstOrDefault(i => IsVendorPage(i) && i.OutputReportLength >= 20 && i.InputReportLength >= 20);

    private static HidDeviceInfo? FindShort(IReadOnlyList<HidDeviceInfo> ifaces) =>
        ifaces.FirstOrDefault(i => IsVendorPage(i) && i.OutputReportLength == 7 && i.InputReportLength == 7);

    public static bool HasInterface(IReadOnlyList<HidDeviceInfo> ifaces) => FindLong(ifaces) != null || FindShort(ifaces) != null;

    public static HidppChannel? Open(IReadOnlyList<HidDeviceInfo> ifaces)
    {
        var li = FindLong(ifaces);
        var si = FindShort(ifaces);
        SafeFileHandle? lh = li == null ? null : NativeHid.OpenReadWrite(li.DevicePath, overlapped: true);
        SafeFileHandle? sh = si == null ? null : NativeHid.OpenReadWrite(si.DevicePath, overlapped: true);
        if (lh?.IsInvalid == true) { lh.Dispose(); lh = null; }
        if (sh?.IsInvalid == true) { sh.Dispose(); sh = null; }
        if (lh == null && sh == null) return null;
        return new HidppChannel(lh, li?.InputReportLength ?? 20, sh, si?.InputReportLength ?? 7);
    }

    /// <summary>Software ids 1..15 rotate so a late reply to an earlier, timed-out request never matches.</summary>
    private byte NextSwId()
    {
        _swId = (byte)(_swId % 15 + 1);
        return _swId;
    }

    public HidppReply Request(byte devIdx, byte featIdx, byte fn, ReadOnlySpan<byte> args, int timeoutMs = 260, int attempts = 2)
    {
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            byte fnSw = (byte)((fn << 4) | NextSwId());
            bool useShort = _long == null;
            if (useShort && args.Length > 3) return HidppReply.IoError;

            var req = new byte[useShort ? 7 : 20];
            req[0] = useShort ? ReportShort : ReportLong;
            req[1] = devIdx;
            req[2] = featIdx;
            req[3] = fnSw;
            args.CopyTo(req.AsSpan(4));

            if (HidTrace.On) HidTrace.Log($"HID++ TX dev={devIdx:X2} feat={featIdx:X2} fn={fn:X} sw={fnSw & 0x0F:X}: {HidTrace.Hex(req)}");
            if (!NativeHid.WriteOutputOverlapped(useShort ? _short! : _long!, req))
            {
                if (HidTrace.On) HidTrace.Log("HID++ write failed");
                return HidppReply.IoError;
            }

            var reply = Await(devIdx, featIdx, fnSw, timeoutMs);
            if (HidTrace.On) HidTrace.Log($"HID++ => {reply.Result}{(reply.Result is HidppResult.Hidpp10Error or HidppResult.Hidpp20Error ? $" code=0x{reply.ErrorCode:X2}" : "")}");
            if (reply.Result != HidppResult.Timeout) return reply;
        }
        return HidppReply.Timeout;
    }

    public HidppReply Request(byte devIdx, byte featIdx, byte fn, params byte[] args) => Request(devIdx, featIdx, fn, args.AsSpan());

    private HidppReply Await(byte devIdx, byte featIdx, byte fnSw, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            foreach (var r in _readers)
            {
                // Reports already queued complete synchronously; keep draining until one is pending.
                for (var data = r.Begin(); data != null; data = r.Begin())
                    if (Inspect(data, devIdx, featIdx, fnSw) is { } hit) return hit;
            }

            var pending = _readers.Where(r => r.IsPending).ToList();
            if (pending.Count == 0) return HidppReply.IoError;

            int remaining = (int)(deadline - Environment.TickCount64);
            if (remaining <= 0) return HidppReply.Timeout;
            int signalled = WaitHandle.WaitAny(pending.Select(r => r.Event).ToArray(), remaining);
            if (signalled == WaitHandle.WaitTimeout) return HidppReply.Timeout;

            var got = pending[signalled].End();
            if (got != null && Inspect(got, devIdx, featIdx, fnSw) is { } reply) return reply;
        }
    }

    private static HidppReply? Inspect(byte[] r, byte devIdx, byte featIdx, byte fnSw)
    {
        var m = Match(r, devIdx, featIdx, fnSw);
        if (HidTrace.On) HidTrace.Log($"HID++ RX{(m == null ? " (ignored)" : "")}: {HidTrace.Hex(r)}");
        return m;
    }

    /// <summary>Pure frame matcher (also used by tests): null when the report is not the reply to this request.</summary>
    internal static HidppReply? Match(byte[] r, byte devIdx, byte featIdx, byte fnSw)
    {
        if (r.Length < 7 || r[0] is not (ReportShort or ReportLong or 0x12) || r[1] != devIdx) return null;

        if (r[2] == featIdx && r[3] == fnSw)
            return new HidppReply { Result = HidppResult.Ok, Params = r[4..] };
        if (r[2] == ErrorHidpp20 && r[3] == featIdx && r[4] == fnSw)
            return new HidppReply { Result = HidppResult.Hidpp20Error, Params = Array.Empty<byte>(), ErrorCode = r[5] };
        if (r[2] == ErrorHidpp10 && r[3] == featIdx && r[4] == fnSw)
            return new HidppReply { Result = HidppResult.Hidpp10Error, Params = Array.Empty<byte>(), ErrorCode = r[5] };
        return null;
    }

    /// <summary>IRoot.getProtocolVersion with a ping byte; Ok means a HID++ 2.0 device answers at this index.</summary>
    public HidppReply Ping(byte devIdx) => Request(devIdx, 0x00, 0x01, new byte[] { 0x00, 0x00, 0x5A }, timeoutMs: 300, attempts: 1);

    /// <summary>IRoot.getFeature, cached per device index. Null when the device lacks the feature.</summary>
    public byte? Feature(byte devIdx, ushort featureId)
    {
        if (_features.TryGetValue((devIdx, featureId), out var cached)) return cached;
        var r = Request(devIdx, 0x00, 0x00, (byte)(featureId >> 8), (byte)(featureId & 0xFF));
        byte? idx = r.Ok && r.P(0) != 0 ? r.P(0) : null;
        if (r.Result != HidppResult.Timeout) _features[(devIdx, featureId)] = idx; // don't cache a lost frame
        if (HidTrace.On) HidTrace.Log($"HID++ feature 0x{featureId:X4} on dev {devIdx:X2} -> {(idx is byte i ? $"index {i:X2}" : "absent")}");
        return idx;
    }

    public void Dispose()
    {
        foreach (var r in _readers) r.Dispose();
        _long?.Dispose();
        _short?.Dispose();
    }
}
