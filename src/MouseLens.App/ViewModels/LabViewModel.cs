using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Threading;
using MouseLens.App.Infrastructure;
using MouseLens.Core.RawInput;

namespace MouseLens.App.ViewModels;

/// <summary>
/// Lab page: two measurements that need no ruler and are exact — polling rate per device and a
/// switch double-click (chatter) test. Raw input is read on <see cref="RawInputMonitor"/>'s own
/// thread only while this page is visible; the UI samples it every 100 ms and updates rows in place.
/// </summary>
public sealed class LabViewModel : ObservableObject, IDisposable
{
    private readonly RawInputMonitor _monitor = new();
    private readonly IDeviceHost _host;
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<(string, RawMouseButton), int> _seenPresses = new();
    private readonly DemoInput? _demo;
    private IReadOnlyList<DeviceViewModel> _known = Array.Empty<DeviceViewModel>();

    private bool _isActive;
    private bool _isWindowActive = true;
    private string? _error;
    private string _lastClickValue = "—";
    private string _lastClickCaption = "在此区域单击任意按键";
    private bool _lastClickSuspect;

    public LabViewModel(IDeviceHost host, bool simulate = false)
    {
        _host = host;
        if (simulate) _demo = new DemoInput(_monitor);
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += (_, _) => Tick();
        ResetCommand = new RelayCommand(Reset);
    }

    public ObservableCollection<LabDeviceViewModel> Devices { get; } = new();
    public bool HasDevices => Devices.Count > 0;
    public ICommand ResetCommand { get; }

    public string StatusText =>
        _demo != null ? "演示模式 · 模拟输入（不读取真实鼠标）"
        : _error != null ? $"Raw Input 启动失败：{_error}"
        : !_isWindowActive ? "窗口未激活 · 已暂停统计（切回本窗口继续）"
        : Devices.Count == 0 ? "后台线程接收中 · 晃动或点击任意鼠标"
        : $"后台线程接收中 · {Devices.Count} 只鼠标";

    public bool IsStatusWarning => _error != null || !_isWindowActive;

    public string LastClickValue { get => _lastClickValue; private set => Set(ref _lastClickValue, value); }
    public string LastClickCaption { get => _lastClickCaption; private set => Set(ref _lastClickCaption, value); }
    public bool LastClickSuspect { get => _lastClickSuspect; private set => Set(ref _lastClickSuspect, value); }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (!Set(ref _isActive, value)) return;
            if (value)
            {
                // Demo mode simulates input only: real mice would mix into the simulated devices.
                _error = _demo != null || _monitor.Start() ? null : _monitor.LastError ?? "未知错误";
                if (_error != null) _host.Toast.Show($"Raw Input 启动失败：{_error}", ToastKind.Error);
                _timer.Start();
                Tick();
            }
            else
            {
                _timer.Stop();
                _monitor.Stop();
            }
            OnPropertiesChanged(nameof(StatusText), nameof(IsStatusWarning));
        }
    }

    /// <summary>Clicks in other windows must not count: input is ignored while we are not in front.</summary>
    public void SetWindowActive(bool active)
    {
        _isWindowActive = active;
        _monitor.AcceptInput = active;
        OnPropertiesChanged(nameof(StatusText), nameof(IsStatusWarning));
    }

    public void SetKnownDevices(IReadOnlyList<DeviceViewModel> devices)
    {
        _known = devices;
        if (_isActive) Tick();
    }

    /// <summary>Zeroes every statistic in place; rows stay where they are (no re-entry animation).</summary>
    private void Reset()
    {
        _monitor.Reset();
        _seenPresses.Clear();
        LastClickValue = "—";
        LastClickCaption = "在此区域单击任意按键";
        LastClickSuspect = false;
        Tick();
    }

    private void Tick()
    {
        _demo?.Advance();
        var snapshot = _monitor.GetSnapshot();
        int before = Devices.Count;

        foreach (var sample in snapshot)
        {
            var row = Devices.FirstOrDefault(r => r.Key.Equals(sample.VidPid, StringComparison.OrdinalIgnoreCase));
            if (row == null)
            {
                row = new LabDeviceViewModel(sample.VidPid);
                Devices.Add(row);
            }
            var device = _known.FirstOrDefault(d => d.Id.Equals(sample.VidPid, StringComparison.OrdinalIgnoreCase));
            row.Update(sample, device?.Title);
            TrackLastClick(row, sample);
        }
        // The monitor keeps a device until it is unplugged, so 清零 leaves rows in place.
        for (int i = Devices.Count - 1; i >= 0; i--)
            if (snapshot.All(s => !s.VidPid.Equals(Devices[i].Key, StringComparison.OrdinalIgnoreCase)))
                Devices.RemoveAt(i);

        if (before != Devices.Count) OnPropertyChanged(nameof(HasDevices));
        OnPropertyChanged(nameof(StatusText));
    }

    private void TrackLastClick(LabDeviceViewModel row, RawMouseSnapshot sample)
    {
        foreach (var b in sample.Buttons)
        {
            var key = (sample.VidPid, b.Button);
            _seenPresses.TryGetValue(key, out int seen);
            if (b.Presses == seen) continue;
            _seenPresses[key] = b.Presses;

            string button = LabButtonViewModel.LabelFor(b.Button);
            if (b.LastIntervalMs is double ms && b.Presses > 1)
            {
                LastClickValue = LabButtonViewModel.FormatMs(ms);
                LastClickSuspect = ms < RawInputMonitor.SuspectIntervalMs;
                LastClickCaption = LastClickSuspect
                    ? $"{button} · {row.Name} · 低于 {RawInputMonitor.SuspectIntervalMs:0} ms，疑似微动连击"
                    : $"{button} · {row.Name} · 与上一次按下的间隔";
            }
            else
            {
                LastClickValue = "—";
                LastClickSuspect = false;
                LastClickCaption = $"{button} · {row.Name} · 再按一次得到间隔";
            }
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        _monitor.Dispose();
    }
}

/// <summary>
/// --demo only: a 1 kHz and an 8 kHz mouse in motion, clicking now and then, with the occasional
/// switch chatter, so the page can be seen and checked without hardware.
/// </summary>
internal sealed class DemoInput
{
    private readonly RawInputMonitor _monitor;
    private readonly Random _rng = new(7);
    private long _last = System.Diagnostics.Stopwatch.GetTimestamp();
    private long _nextClick;
    private int _clicks;

    public DemoInput(RawInputMonitor monitor) => _monitor = monitor;

    public void Advance()
    {
        long f = System.Diagnostics.Stopwatch.Frequency, now = System.Diagnostics.Stopwatch.GetTimestamp();
        long from = Math.Max(_last, now - f / 2);
        _last = now;
        Feed("1532:00A6", 1000, from, now);
        Feed("24AE:1464", 8000, from, now);

        if (_nextClick == 0) _nextClick = now + f / 3;
        while (_nextClick <= now)
        {
            _clicks++;
            string key = _clicks % 3 == 0 ? "24AE:1464" : "1532:00A6";
            ushort button = _clicks % 4 == 0 ? (ushort)0x0004 : (ushort)0x0001; // right / left down
            _monitor.AddSample(key, button, 0, 0, _nextClick);
            if (_clicks % 7 == 0) // chatter: a second "press" 30–60 ms later
                _monitor.AddSample(key, button, 0, 0, _nextClick + f * _rng.Next(30, 60) / 1000);
            _nextClick += f * _rng.Next(260, 900) / 1000;
        }
    }

    private void Feed(string key, int hz, long from, long to)
    {
        long step = System.Diagnostics.Stopwatch.Frequency / hz;
        for (long t = from + step; t <= to; t += step)
            _monitor.AddSample(key, 0, 1, 0, t);
    }
}

public sealed class LabDeviceViewModel : ObservableObject
{
    private static readonly int[] StandardRates = { 125, 250, 500, 1000, 2000, 4000, 8000 };

    private string _name;
    private int _liveHz, _peakHz, _suspects;
    private string _rateClass = "—";
    private bool _rateMeasured;

    public LabDeviceViewModel(string key)
    {
        Key = key;
        _name = $"鼠标 {key}";
    }

    public string Key { get; }
    public string Name { get => _name; private set => Set(ref _name, value); }
    public int LiveHz { get => _liveHz; private set => Set(ref _liveHz, value); }
    public int PeakHz { get => _peakHz; private set => Set(ref _peakHz, value); }

    /// <summary>Standard rate the peak belongs to ("1000"), or "—" until a fast enough motion was seen.</summary>
    public string RateClass { get => _rateClass; private set => Set(ref _rateClass, value); }
    public bool RateMeasured { get => _rateMeasured; private set => Set(ref _rateMeasured, value); }

    public int SuspectCount { get => _suspects; private set { if (Set(ref _suspects, value)) OnPropertyChanged(nameof(HasSuspect)); } }
    public bool HasSuspect => _suspects > 0;

    public ObservableCollection<LabButtonViewModel> Buttons { get; } = new();
    public bool HasButtons => Buttons.Count > 0;

    internal void Update(RawMouseSnapshot s, string? knownName)
    {
        Name = knownName ?? $"鼠标 {Key}";
        LiveHz = s.LiveHz;
        PeakHz = s.PeakHz;

        // Shown only when the peak sits within 6 % of a standard rate. Anything in between means
        // the motion was too slow to saturate the link (a slow 1000 Hz mouse can send 600
        // reports/s), and naming the nearest lower rate would be wrong.
        int cls = StandardRates.MinBy(r => Math.Abs(Math.Log((double)Math.Max(s.PeakHz, 1) / r)));
        RateMeasured = s.PeakHz > 0 && Math.Abs(s.PeakHz - cls) <= cls * 0.06;
        RateClass = RateMeasured ? $"{cls}" : "—";

        SuspectCount = s.Buttons.Sum(b => b.SuspectCount);

        // Buttons in a fixed order (left, right, middle, back, forward), updated in place.
        int before = Buttons.Count;
        foreach (var b in s.Buttons)
        {
            var row = Buttons.FirstOrDefault(r => r.Button == b.Button);
            if (row == null)
            {
                row = new LabButtonViewModel(b.Button);
                int at = 0;
                while (at < Buttons.Count && Buttons[at].Button < b.Button) at++;
                Buttons.Insert(at, row);
            }
            row.Update(b);
        }
        for (int i = Buttons.Count - 1; i >= 0; i--)
            if (s.Buttons.All(b => b.Button != Buttons[i].Button)) Buttons.RemoveAt(i); // after 清零
        if (before != Buttons.Count) OnPropertyChanged(nameof(HasButtons));
    }
}

public sealed class LabButtonViewModel : ObservableObject
{
    private int _presses, _suspects;
    private string _minText = "—";
    private bool _minSuspect;
    private IReadOnlyList<IntervalChip> _recent = Array.Empty<IntervalChip>();

    public LabButtonViewModel(RawMouseButton button)
    {
        Button = button;
        Label = LabelFor(button);
    }

    public RawMouseButton Button { get; }
    public string Label { get; }
    public int Presses { get => _presses; private set => Set(ref _presses, value); }
    public int SuspectCount { get => _suspects; private set { if (Set(ref _suspects, value)) OnPropertyChanged(nameof(HasSuspect)); } }
    public bool HasSuspect => _suspects > 0;
    public string MinText { get => _minText; private set => Set(ref _minText, value); }
    public bool MinSuspect { get => _minSuspect; private set => Set(ref _minSuspect, value); }
    public IReadOnlyList<IntervalChip> Recent { get => _recent; private set => Set(ref _recent, value); }

    internal void Update(ButtonStats s)
    {
        Presses = s.Presses;
        SuspectCount = s.SuspectCount;
        MinText = s.MinIntervalMs is double m ? FormatMs(m) : "—";
        MinSuspect = s.MinIntervalMs < RawInputMonitor.SuspectIntervalMs;
        if (!s.RecentIntervalsMs.SequenceEqual(_recent.Reverse().Select(c => c.Ms)))
            Recent = s.RecentIntervalsMs.Reverse().Select(ms => new IntervalChip(ms)).ToList(); // newest first
    }

    public static string LabelFor(RawMouseButton b) => b switch
    {
        RawMouseButton.Left => "左键",
        RawMouseButton.Right => "右键",
        RawMouseButton.Middle => "中键",
        RawMouseButton.Back => "后退侧键",
        _ => "前进侧键"
    };

    public static string FormatMs(double ms) => ms >= 10000 ? ">10 s" : ms >= 1000 ? $"{ms / 1000:0.0} s" : $"{ms:0} ms";
}

public sealed record IntervalChip(double Ms)
{
    public string Text => LabButtonViewModel.FormatMs(Ms);
    public bool IsSuspect => Ms < RawInputMonitor.SuspectIntervalMs;
    public override string ToString() => Text;
}
