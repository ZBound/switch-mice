using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace MouseLens.Core.RawInput;

public sealed class RawInputSample
{
    public string DeviceVidPid { get; init; } = "";
    public int LivePollingHz { get; init; }
    public int PeakPollingHz { get; init; }
    public long TotalCountsX { get; init; }
    public long TotalCountsY { get; init; }
    public double TotalDistanceCounts => Math.Sqrt(TotalCountsX * (double)TotalCountsX + TotalCountsY * (double)TotalCountsY);
}

public sealed class RawInputLab
{
    private const int WM_INPUT = 0x00FF;
    private const uint RID_INPUT = 0x10000003;
    private const uint RIDI_DEVICENAME = 0x20000007;
    private const uint RIM_TYPEMOUSE = 0;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const uint RIDEV_REMOVE = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage;
        public ushort usUsage;
        public uint dwFlags;
        public IntPtr hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint dwType;
        public uint dwSize;
        public IntPtr hDevice;
        public IntPtr wParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWMOUSE
    {
        public ushort usFlags;
        public uint ulButtons;
        public uint ulRawButtons;
        public int lLastX;
        public int lLastY;
        public uint ulExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUT
    {
        public RAWINPUTHEADER header;
        public RAWMOUSE mouse;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetRawInputDeviceInfo(IntPtr hDevice, uint uiCommand, IntPtr pData, ref uint pcbSize);

    private sealed class DeviceTracker
    {
        public string VidPid { get; init; } = "";
        public Queue<long> Timestamps { get; } = new();
        public int PeakHz { get; set; }
        public long SumX { get; set; }
        public long SumY { get; set; }
    }

    private readonly Dictionary<IntPtr, DeviceTracker> _trackers = new();
    private readonly long _freq = Stopwatch.Frequency;
    // USB: VID_046D&PID_C539 · Bluetooth: VID&02046d_PID&b023 (vendor-source prefix before the id)
    private static readonly Regex VidPidRegex = new(@"VID[_&](?:0[0-9A-F]{1,3})?([0-9A-F]{4})[&_]+PID[_&]([0-9A-F]{4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // WM_INPUT can arrive at 8 kHz: reuse one unmanaged buffer instead of allocating per message.
    private IntPtr _buffer = IntPtr.Zero;
    private uint _bufferSize;

    public bool IsCountingDistance { get; set; }
    public bool IsRegistered { get; private set; }
    public string LastActiveVidPid { get; private set; } = "";

    public void Unregister()
    {
        if (!IsRegistered) return;
        var rid = new[]
        {
            new RAWINPUTDEVICE { usUsagePage = 0x01, usUsage = 0x02, dwFlags = RIDEV_REMOVE, hwndTarget = IntPtr.Zero }
        };
        RegisterRawInputDevices(rid, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        IsRegistered = false;
    }

    public bool Register(IntPtr hwnd)
    {
        if (IsRegistered) return true;
        var rid = new[]
        {
            new RAWINPUTDEVICE
            {
                usUsagePage = 0x01,
                usUsage = 0x02,
                dwFlags = RIDEV_INPUTSINK,
                hwndTarget = hwnd
            }
        };
        IsRegistered = RegisterRawInputDevices(rid, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        return IsRegistered;
    }

    public void ResetMeasurements()
    {
        foreach (var t in _trackers.Values)
        {
            t.SumX = 0;
            t.SumY = 0;
            t.PeakHz = 0;
            t.Timestamps.Clear();
        }
    }

    public void ResetDistanceOnly()
    {
        foreach (var t in _trackers.Values)
        {
            t.SumX = 0;
            t.SumY = 0;
        }
    }

    public void ProcessWindowMessage(int msg, IntPtr lParam)
    {
        if (msg != WM_INPUT) return;

        uint size = 0;
        uint hdrSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        GetRawInputData(lParam, RID_INPUT, IntPtr.Zero, ref size, hdrSize);
        if (size == 0 || size > 1024) return;

        if (size > _bufferSize)
        {
            if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
            _buffer = Marshal.AllocHGlobal((int)size);
            _bufferSize = size;
        }
        IntPtr buf = _buffer;
        {
            if (GetRawInputData(lParam, RID_INPUT, buf, ref size, hdrSize) != size) return;
            var raw = Marshal.PtrToStructure<RAWINPUT>(buf);
            if (raw.header.dwType != RIM_TYPEMOUSE) return;
            if (raw.header.hDevice == IntPtr.Zero) return; // injected / synthesized input
            if ((raw.mouse.usFlags & 0x01) != 0) return;   // MOUSE_MOVE_ABSOLUTE (tablets, RDP)
            if (raw.mouse.lLastX == 0 && raw.mouse.lLastY == 0) return;

            if (!_trackers.TryGetValue(raw.header.hDevice, out var tracker))
            {
                string vp = ResolveVidPid(raw.header.hDevice);
                tracker = new DeviceTracker { VidPid = vp };
                _trackers[raw.header.hDevice] = tracker;
            }

            long now = Stopwatch.GetTimestamp();
            tracker.Timestamps.Enqueue(now);
            long windowTicks = _freq / 2; // 500ms sliding window
            while (tracker.Timestamps.Count > 0 && now - tracker.Timestamps.Peek() > windowTicks)
                tracker.Timestamps.Dequeue();

            int hz = tracker.Timestamps.Count * 2;
            if (hz > tracker.PeakHz) tracker.PeakHz = hz;

            if (IsCountingDistance)
            {
                tracker.SumX += raw.mouse.lLastX;
                tracker.SumY += raw.mouse.lLastY;
            }

            if (!string.IsNullOrEmpty(tracker.VidPid))
                LastActiveVidPid = tracker.VidPid;
        }
    }

    public Dictionary<string, RawInputSample> GetSnapshot()
    {
        var result = new Dictionary<string, RawInputSample>(StringComparer.OrdinalIgnoreCase);
        long now = Stopwatch.GetTimestamp();
        long windowTicks = _freq / 2;

        foreach (var t in _trackers.Values)
        {
            if (string.IsNullOrEmpty(t.VidPid)) continue;
            while (t.Timestamps.Count > 0 && now - t.Timestamps.Peek() > windowTicks)
                t.Timestamps.Dequeue();

            // A receiver may expose several mouse collections under one VID:PID — merge them.
            result.TryGetValue(t.VidPid, out var prev);
            result[t.VidPid] = new RawInputSample
            {
                DeviceVidPid = t.VidPid,
                LivePollingHz = Math.Max(prev?.LivePollingHz ?? 0, t.Timestamps.Count * 2),
                PeakPollingHz = Math.Max(prev?.PeakPollingHz ?? 0, t.PeakHz),
                TotalCountsX = (prev?.TotalCountsX ?? 0) + t.SumX,
                TotalCountsY = (prev?.TotalCountsY ?? 0) + t.SumY
            };
        }
        return result;
    }

    private static string ResolveVidPid(IntPtr hDevice)
    {
        uint size = 0;
        GetRawInputDeviceInfo(hDevice, RIDI_DEVICENAME, IntPtr.Zero, ref size);
        if (size == 0 || size > 512) return "";
        IntPtr buf = Marshal.AllocHGlobal((int)size * 2);
        try
        {
            if (GetRawInputDeviceInfo(hDevice, RIDI_DEVICENAME, buf, ref size) == unchecked((uint)-1))
                return "";
            string name = Marshal.PtrToStringUni(buf) ?? "";
            var m = VidPidRegex.Match(name);
            return m.Success ? $"{m.Groups[1].Value.ToUpperInvariant()}:{m.Groups[2].Value.ToUpperInvariant()}" : "";
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }
}
