using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace MouseLens.Core.RawInput;

public enum RawMouseButton { Left, Right, Middle, Back, Forward }

/// <summary>Press-to-press statistics for one button. Intervals are milliseconds.</summary>
public sealed record ButtonStats(
    RawMouseButton Button,
    int Presses,
    double? LastIntervalMs,
    double? MinIntervalMs,
    int SuspectCount,
    IReadOnlyList<double> RecentIntervalsMs);

public sealed record RawMouseSnapshot(
    string VidPid,
    int LiveHz,
    int PeakHz,
    long MoveEvents,
    IReadOnlyList<ButtonStats> Buttons);

/// <summary>
/// Mouse Raw Input on a dedicated thread. WPF's UI thread stalls during layout / render, and at
/// 1–8 kHz a stall of a few milliseconds is dozens of lost or bunched WM_INPUT messages, so this
/// thread owns a message-only window, sleeps in MsgWaitForMultipleObjectsEx and drains everything
/// queued with GetRawInputBuffer in one call.
/// <para>Polling rate = movement reports in a fixed 500 ms window. Counting (instead of timing
/// gaps between messages) is immune to how reads are batched. Double-click test = time between
/// two consecutive presses of the same button on the same device; below
/// <see cref="SuspectIntervalMs"/> is flagged as switch chatter.</para>
/// </summary>
public sealed class RawInputMonitor : IDisposable
{
    public const double SuspectIntervalMs = 80;
    private const int RecentCount = 8;
    private const double WindowSeconds = 0.5;

    private readonly object _sync = new();
    private readonly Dictionary<IntPtr, Tracker> _byHandle = new();
    private readonly Dictionary<string, Tracker> _byKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly long _windowTicks = (long)(Stopwatch.Frequency * WindowSeconds);
    private static readonly long MaxSpreadTicks = Stopwatch.Frequency / 20; // 50 ms

    private long _lastDrain;
    private Thread? _thread;
    private uint _threadId;
    private volatile bool _accept = true;

    /// <summary>False while the app window is not active: input still drains but is not counted.</summary>
    public bool AcceptInput { get => _accept; set => _accept = value; }
    public bool IsRunning => _thread != null;
    /// <summary>Count SendInput-injected input too (hDevice == 0, keyed "injected"). Tests only.</summary>
    public bool IncludeInjected { get; set; }
    public string? LastError { get; private set; }

    // ─────────────────────────── lifecycle ───────────────────────────

    public bool Start()
    {
        if (_thread != null) return true;
        using var ready = new ManualResetEventSlim(false);
        bool ok = false;
        var thread = new Thread(() => Run(ready, r => ok = r))
        {
            IsBackground = true,
            Name = "MouseLens Raw Input",
            Priority = ThreadPriority.AboveNormal
        };
        thread.Start();
        if (!ready.Wait(TimeSpan.FromSeconds(3)) || !ok)
        {
            LastError ??= "Raw Input 线程启动超时";
            return false;
        }
        _thread = thread;
        return true;
    }

    public void Stop()
    {
        var thread = _thread;
        if (thread == null) return;
        _thread = null;
        PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        thread.Join(TimeSpan.FromSeconds(1));
    }

    public void Dispose() => Stop();

    public void Reset()
    {
        lock (_sync)
        {
            foreach (var t in _byKey.Values) t.Reset();
        }
    }

    public IReadOnlyList<RawMouseSnapshot> GetSnapshot()
    {
        long now = Stopwatch.GetTimestamp();
        lock (_sync)
        {
            // Trackers exist from a device's first report until it is unplugged, so rows survive 清零.
            return _byKey.Values
                .OrderBy(t => t.Key, StringComparer.OrdinalIgnoreCase)
                .Select(t => t.Snapshot(now, _windowTicks))
                .ToList();
        }
    }

    // ─────────────────────────── input thread ───────────────────────────

    private void Run(ManualResetEventSlim ready, Action<bool> report)
    {
        _threadId = GetCurrentThreadId();
        IntPtr hwnd = IntPtr.Zero;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            hwnd = CreateMessageWindow();
            var rid = new[] { new RAWINPUTDEVICE { usUsagePage = 0x01, usUsage = 0x02, dwFlags = RIDEV_INPUTSINK | RIDEV_DEVNOTIFY, hwndTarget = hwnd } };
            if (!RegisterRawInputDevices(rid, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "RegisterRawInputDevices 失败");

            // Force the thread's message queue to exist before Start() returns (PostThreadMessage needs it).
            PeekMessage(out _, IntPtr.Zero, 0, 0, PM_NOREMOVE);
            report(true);
            ready.Set();

            const int bufferSize = 64 * 1024; // ~1300 mouse reports per drain
            buffer = Marshal.AllocHGlobal(bufferSize);

            while (true)
            {
                // Wakes on *new* raw input or posted messages. GetQueueStatus clears the "new"
                // flags first, so input arriving while we drain wakes the next wait (nothing is lost).
                MsgWaitForMultipleObjectsEx(0, IntPtr.Zero, INFINITE, QS_RAWINPUT | QS_POSTMESSAGE | QS_SENDMESSAGE, 0);
                GetQueueStatus(QS_RAWINPUT);
                Drain(buffer, bufferSize);

                // Everything except WM_INPUT: raw input is only ever consumed by GetRawInputBuffer,
                // so a report can't be counted twice (buffer + message).
                if (!PumpOthers(0, WM_INPUT - 1) || !PumpOthers(WM_INPUT + 1, 0xFFFF)) return;
            }
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            report(false);
            ready.Set();
        }
        finally
        {
            var remove = new[] { new RAWINPUTDEVICE { usUsagePage = 0x01, usUsage = 0x02, dwFlags = RIDEV_REMOVE, hwndTarget = IntPtr.Zero } };
            RegisterRawInputDevices(remove, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            if (hwnd != IntPtr.Zero) DestroyWindow(hwnd);
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Returns false on WM_QUIT.</summary>
    private bool PumpOthers(uint min, uint max)
    {
        while (PeekMessage(out MSG msg, IntPtr.Zero, min, max, PM_REMOVE))
        {
            if (msg.message == WM_QUIT) return false;
            if (msg.message == WM_INPUT_DEVICE_CHANGE && msg.wParam == (IntPtr)GIDC_REMOVAL) Forget(msg.lParam);
            DispatchMessage(ref msg);
        }
        return true;
    }

    private void Drain(IntPtr buffer, int bufferSize)
    {
        uint header = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        while (true)
        {
            uint size = (uint)bufferSize;
            uint count = GetRawInputBuffer(buffer, ref size, header);
            if (count == 0 || count == uint.MaxValue) return;

            // One read can return several reports that queued while this thread was not running.
            // Stamping them all "now" would bunch them into the current window and over-read the
            // rate at window edges, so spread them evenly back to the previous read (capped).
            long now = Stopwatch.GetTimestamp();
            long span = Math.Min(now - _lastDrain, MaxSpreadTicks);
            _lastDrain = now;
            bool accept = _accept;
            lock (_sync)
            {
                IntPtr p = buffer;
                for (uint i = 0; i < count; i++)
                {
                    if (accept) Process(p, now - span * (count - 1 - i) / count, BufferDataOffset);
                    int dwSize = Marshal.ReadInt32(p, 4);
                    p = Align(p + dwSize);
                }
            }
        }
    }

    // RAWINPUTHEADER is 24 bytes on x64, 16 on x86 — but a 32-bit process on 64-bit Windows gets
    // the 64-bit layout (and 8-byte alignment) from GetRawInputBuffer. The app ships x64 only.
    private static readonly bool Wide = IntPtr.Size == 8 || Environment.Is64BitOperatingSystem;
    private static readonly int BufferDataOffset = Wide ? 24 : 16;

    /// <summary>NEXTRAWINPUTBLOCK: entries in a GetRawInputBuffer block are QWORD-aligned on 64-bit.</summary>
    private static IntPtr Align(IntPtr p)
    {
        long a = (Wide ? 8 : 4) - 1;
        return new IntPtr((p.ToInt64() + a) & ~a);
    }

    private void Process(IntPtr raw, long now, int dataOffset)
    {
        if (Marshal.ReadInt32(raw, 0) != RIM_TYPEMOUSE) return;
        // hDevice is at offset 8 in both layouts; handle values fit in 32 bits.
        IntPtr hDevice = IntPtr.Size == 8 ? Marshal.ReadIntPtr(raw, 8) : new IntPtr(Marshal.ReadInt32(raw, 8));
        if (hDevice == IntPtr.Zero && !IncludeInjected) return; // injected / synthesized input

        IntPtr m = raw + dataOffset;
        ushort flags = (ushort)Marshal.ReadInt16(m, 0);
        ushort buttons = (ushort)Marshal.ReadInt16(m, 4);
        int dx = Marshal.ReadInt32(m, 12);
        int dy = Marshal.ReadInt32(m, 16);

        var tracker = TrackerFor(hDevice);
        if (tracker == null) return;
        if ((flags & MOUSE_MOVE_ABSOLUTE) == 0 && (dx != 0 || dy != 0)) tracker.OnMove(now, _windowTicks);
        if (buttons != 0) tracker.OnButtons(buttons, now);
    }

    private Tracker? TrackerFor(IntPtr hDevice)
    {
        if (_byHandle.TryGetValue(hDevice, out var t)) return t;
        string key = hDevice == IntPtr.Zero ? "injected" : ResolveVidPid(hDevice);
        if (key.Length == 0) { _byHandle[hDevice] = null!; return null; } // virtual / remote mouse: ignore
        // A receiver can expose several mouse collections under one VID:PID: they share a tracker.
        if (!_byKey.TryGetValue(key, out t)) _byKey[key] = t = new Tracker(key);
        _byHandle[hDevice] = t;
        return t;
    }

    private void Forget(IntPtr hDevice)
    {
        lock (_sync)
        {
            if (!_byHandle.Remove(hDevice, out var t) || t == null) return;
            if (!_byHandle.Values.Contains(t)) _byKey.Remove(t.Key);
        }
    }

    /// <summary>
    /// Adds one synthetic report (Stopwatch timestamp), bypassing Win32: used by --demo and by
    /// tests of the statistics. <paramref name="buttonFlags"/> uses RI_MOUSE_*_DOWN bits.
    /// </summary>
    public void AddSample(string key, ushort buttonFlags, int dx, int dy, long timestamp)
    {
        lock (_sync)
        {
            if (!_byKey.TryGetValue(key, out var t)) _byKey[key] = t = new Tracker(key);
            if (dx != 0 || dy != 0) t.OnMove(timestamp, _windowTicks);
            if (buttonFlags != 0) t.OnButtons(buttonFlags, timestamp);
        }
    }

    // ─────────────────────────── per-device state ───────────────────────────

    private sealed class Tracker
    {
        private readonly Queue<long> _moves = new();
        private readonly ButtonTracker[] _buttons = Enum.GetValues<RawMouseButton>().Select(b => new ButtonTracker(b)).ToArray();
        private int _peakHz;
        private long _moveEvents;
        private long _lastMove, _motionStart;

        public Tracker(string key) => Key = key;
        public string Key { get; }

        public void OnMove(long now, long window)
        {
            _moveEvents++;
            // A pause of 100 ms (12 reports even at 125 Hz) starts a new motion.
            if (_lastMove == 0 || now - _lastMove > window / 5) _motionStart = now;
            _lastMove = now;
            _moves.Enqueue(now);
            Prune(now, window);
            // Peak only from windows the motion fills completely: a window that is still filling
            // (motion just started, or just after 清零) reads low and would pass for a lower rate.
            if (now - _motionStart < window) return;
            int hz = (int)Math.Round(_moves.Count / WindowSeconds);
            if (hz > _peakHz) _peakHz = hz;
        }

        public void OnButtons(ushort flags, long now)
        {
            if ((flags & 0x0001) != 0) _buttons[0].OnPress(now); // RI_MOUSE_LEFT_BUTTON_DOWN
            if ((flags & 0x0004) != 0) _buttons[1].OnPress(now); // RIGHT_DOWN
            if ((flags & 0x0010) != 0) _buttons[2].OnPress(now); // MIDDLE_DOWN
            if ((flags & 0x0040) != 0) _buttons[3].OnPress(now); // BUTTON_4_DOWN (back)
            if ((flags & 0x0100) != 0) _buttons[4].OnPress(now); // BUTTON_5_DOWN (forward)
        }

        public void Reset()
        {
            _moves.Clear();
            _peakHz = 0;
            _moveEvents = 0;
            _lastMove = 0;
            foreach (var b in _buttons) b.Reset();
        }

        public RawMouseSnapshot Snapshot(long now, long window)
        {
            Prune(now, window);
            return new RawMouseSnapshot(Key, (int)Math.Round(_moves.Count / WindowSeconds), _peakHz, _moveEvents,
                _buttons.Where(b => b.Presses > 0).Select(b => b.Snapshot()).ToList());
        }

        private void Prune(long now, long window)
        {
            while (_moves.Count > 0 && now - _moves.Peek() > window) _moves.Dequeue();
        }
    }

    private sealed class ButtonTracker
    {
        private readonly RawMouseButton _button;
        private readonly Queue<double> _recent = new();
        private long _lastPress;
        private double? _last, _min;

        public ButtonTracker(RawMouseButton button) => _button = button;
        public int Presses { get; private set; }
        public int Suspects { get; private set; }

        public void OnPress(long now)
        {
            if (Presses > 0)
            {
                double ms = (now - _lastPress) * 1000.0 / Stopwatch.Frequency;
                _last = ms;
                if (_min == null || ms < _min) _min = ms;
                if (ms < SuspectIntervalMs) Suspects++;
                _recent.Enqueue(ms);
                if (_recent.Count > RecentCount) _recent.Dequeue();
            }
            _lastPress = now;
            Presses++;
        }

        public void Reset()
        {
            Presses = 0;
            Suspects = 0;
            _last = _min = null;
            _recent.Clear();
        }

        public ButtonStats Snapshot() => new(_button, Presses, _last, _min, Suspects, _recent.ToArray());
    }

    // ─────────────────────────── device names ───────────────────────────

    // USB: VID_046D&PID_C539 · Bluetooth: VID&02046d_PID&b023 (vendor-source prefix before the id)
    private static readonly Regex VidPidRegex = new(@"VID[_&](?:0[0-9A-F]{1,3})?([0-9A-F]{4})[&_]+PID[_&]([0-9A-F]{4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string ResolveVidPid(IntPtr hDevice)
    {
        uint chars = 0;
        GetRawInputDeviceInfo(hDevice, RIDI_DEVICENAME, IntPtr.Zero, ref chars);
        if (chars == 0 || chars > 1024) return "";
        IntPtr buf = Marshal.AllocHGlobal((int)chars * 2);
        try
        {
            if (GetRawInputDeviceInfo(hDevice, RIDI_DEVICENAME, buf, ref chars) == uint.MaxValue) return "";
            var m = VidPidRegex.Match(Marshal.PtrToStringUni(buf) ?? "");
            return m.Success ? $"{m.Groups[1].Value.ToUpperInvariant()}:{m.Groups[2].Value.ToUpperInvariant()}" : "";
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    // ─────────────────────────── message-only window ───────────────────────────

    private static readonly IntPtr HWND_MESSAGE = new(-3);
    private static ushort _classAtom;
    private static readonly object ClassLock = new();

    private static IntPtr CreateMessageWindow()
    {
        IntPtr hInstance = GetModuleHandle(null);
        lock (ClassLock)
        {
            if (_classAtom == 0)
            {
                // The window procedure is user32's own DefWindowProcW: no managed callback to keep alive.
                var wc = new WNDCLASSEX
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                    lpfnWndProc = GetProcAddress(GetModuleHandle("user32.dll"), "DefWindowProcW"),
                    hInstance = hInstance,
                    lpszClassName = "MouseLens.RawInput"
                };
                _classAtom = RegisterClassEx(ref wc);
                if (_classAtom == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "RegisterClassEx 失败");
            }
        }
        IntPtr hwnd = CreateWindowEx(0, "MouseLens.RawInput", "", 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, hInstance, IntPtr.Zero);
        if (hwnd == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowEx 失败");
        return hwnd;
    }

    // ─────────────────────────── interop ───────────────────────────

    private const uint WM_QUIT = 0x0012;
    private const uint WM_INPUT = 0x00FF;
    private const uint WM_INPUT_DEVICE_CHANGE = 0x00FE;
    private const int GIDC_REMOVAL = 2;
    private const uint RIDI_DEVICENAME = 0x20000007;
    private const int RIM_TYPEMOUSE = 0;
    private const uint RIDEV_REMOVE = 0x00000001;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const uint RIDEV_DEVNOTIFY = 0x00002000;
    private const ushort MOUSE_MOVE_ABSOLUTE = 0x01;
    private const uint PM_NOREMOVE = 0x0000;
    private const uint PM_REMOVE = 0x0001;
    private const uint QS_POSTMESSAGE = 0x0008;
    private const uint QS_SENDMESSAGE = 0x0040;
    private const uint QS_RAWINPUT = 0x0400;
    private const uint INFINITE = 0xFFFFFFFF;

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
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX, ptY;
        public uint lPrivate;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputBuffer(IntPtr data, ref uint size, uint headerSize);

    [DllImport("user32.dll")]
    private static extern uint GetQueueStatus(uint flags);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetRawInputDeviceInfo(IntPtr hDevice, uint command, IntPtr data, ref uint size);

    [DllImport("user32.dll")]
    private static extern uint MsgWaitForMultipleObjectsEx(uint count, IntPtr handles, uint milliseconds, uint wakeMask, uint flags);

    [DllImport("user32.dll", EntryPoint = "PeekMessageW")]
    private static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint filterMin, uint filterMax, uint remove);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern IntPtr DispatchMessage(ref MSG msg);

    [DllImport("user32.dll", EntryPoint = "PostThreadMessageW", SetLastError = true)]
    private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", EntryPoint = "RegisterClassExW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);
}
