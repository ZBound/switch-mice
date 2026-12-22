using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using System.Windows.Threading;
using MouseLens.App.Infrastructure;
using MouseLens.Core.RawInput;

namespace MouseLens.App.ViewModels;

/// <summary>
/// Raw Input calibration lab. Raw input is only registered while the lab is visible, rows are
/// updated in place on a 120 ms tick, and distance counting is driven by the keyboard (Space)
/// so the mouse never has to travel to a button — that travel used to pollute the measurement.
/// </summary>
public sealed class LabViewModel : ObservableObject
{
    private readonly RawInputLab _lab = new();
    private readonly IDeviceHost _host;
    private readonly DispatcherTimer _timer;
    private IntPtr _hwnd;
    private IReadOnlyList<DeviceViewModel> _known = Array.Empty<DeviceViewModel>();

    private bool _isActive;
    private bool _isCounting;
    private string _distanceText = "10";
    private bool _distanceInvalid;
    private string _referenceKey = "";

    public LabViewModel(IDeviceHost host)
    {
        _host = host;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(120) };
        _timer.Tick += (_, _) => Tick();
        ToggleCountingCommand = new RelayCommand(ToggleCounting);
        ResetCommand = new RelayCommand(Reset);
    }

    public ObservableCollection<LabDeviceViewModel> Devices { get; } = new();
    public bool HasDevices => Devices.Count > 0;

    public ICommand ToggleCountingCommand { get; }
    public ICommand ResetCommand { get; }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (!Set(ref _isActive, value)) return;
            if (value)
            {
                if (_hwnd != IntPtr.Zero) _lab.Register(_hwnd);
                _timer.Start();
                Tick();
            }
            else
            {
                if (_isCounting) StopCounting(announce: false);
                _timer.Stop();
                _lab.Unregister();
            }
        }
    }

    public bool IsCounting
    {
        get => _isCounting;
        private set
        {
            if (!Set(ref _isCounting, value)) return;
            OnPropertiesChanged(nameof(CountButtonText), nameof(CountingHint));
        }
    }

    public string CountButtonText => _isCounting ? "结束计距" : "开始计距";

    public string CountingHint => _isCounting
        ? "计距中 · 沿尺子平移鼠标到终点，再按 Space 结束"
        : "鼠标放在尺子起点，按 Space 开始 — 手无需离开鼠标";

    public string DistanceText
    {
        get => _distanceText;
        set
        {
            if (!Set(ref _distanceText, value)) return;
            DistanceInvalid = !TryParseDistance(value, out _);
            if (!_distanceInvalid) Tick();
        }
    }

    public bool DistanceInvalid { get => _distanceInvalid; private set => Set(ref _distanceInvalid, value); }

    public double DistanceCm => TryParseDistance(_distanceText, out double v) ? v : 10.0;

    public void Attach(IntPtr hwnd)
    {
        _hwnd = hwnd;
        if (_isActive) _lab.Register(hwnd);
    }

    public void ProcessInput(int msg, IntPtr lParam)
    {
        if (_lab.IsRegistered) _lab.ProcessWindowMessage(msg, lParam);
    }

    public void SetKnownDevices(IReadOnlyList<DeviceViewModel> devices)
    {
        _known = devices;
        if (_isActive) Tick();
    }

    public void ToggleCounting()
    {
        if (_isCounting) StopCounting(announce: true);
        else
        {
            _lab.ResetDistanceOnly();
            _lab.IsCountingDistance = true;
            IsCounting = true;
            Tick();
        }
    }

    /// <summary>Esc while counting: discard this run instead of computing a result.</summary>
    public void CancelCounting()
    {
        if (!_isCounting) return;
        _lab.IsCountingDistance = false;
        _lab.ResetDistanceOnly();
        IsCounting = false;
        Tick();
        _host.Toast.Show("已取消本次计距");
    }

    private void StopCounting(bool announce)
    {
        _lab.IsCountingDistance = false;
        IsCounting = false;
        Tick();
        if (announce)
            _host.Toast.Show(Devices.Any(d => d.MeasuredDpi.HasValue)
                ? "计距完成 · 已换算真实 DPI 与偏差倍率"
                : "计距完成 · 位移过小，请滑动更长距离", ToastKind.Success);
    }

    /// <summary>
    /// Zeroes peaks, distance and comparisons in place. Rows are kept (the trackers survive a
    /// reset, so clearing the list only made every row leave and re-enter in the same frame —
    /// and flashed the "waiting" card in between), and so is the chosen reference mouse.
    /// </summary>
    private void Reset()
    {
        if (_isCounting) StopCounting(announce: false);
        _lab.ResetMeasurements();
        Tick();
    }

    internal void SetReference(LabDeviceViewModel row)
    {
        _referenceKey = row.Key;
        Tick();
    }

    private void Tick()
    {
        var snap = _lab.GetSnapshot();
        double inches = DistanceCm / 2.54;
        bool added = false;

        foreach (var (key, sample) in snap.OrderBy(k => k.Key))
        {
            var row = Devices.FirstOrDefault(r => r.Key == key);
            if (row == null)
            {
                row = new LabDeviceViewModel(key, this);
                Devices.Add(row);
                added = true;
            }
            var device = _known.FirstOrDefault(d => d.Id.Equals(key, StringComparison.OrdinalIgnoreCase));
            row.Update(sample, inches, device);
        }
        if (added) OnPropertyChanged(nameof(HasDevices));

        if (Devices.Count == 0) return;
        if (Devices.All(r => r.Key != _referenceKey))
            _referenceKey = (Devices.FirstOrDefault(r => r.Device?.CanWriteDpi != true) ?? Devices[0]).Key;

        var reference = Devices.First(r => r.Key == _referenceKey);
        foreach (var row in Devices)
            row.UpdateComparison(reference, ReferenceEquals(row, reference), _isCounting);
    }

    private static bool TryParseDistance(string text, out double cm) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out cm) && cm is > 0.5 and < 200;
}

public sealed class LabDeviceViewModel : ObservableObject
{
    private const double MinCounts = 50;
    private readonly LabViewModel _owner;

    private string _name = "";
    private int _liveHz, _peakHz;
    private double _counts;
    private int? _measuredDpi;
    private string _deviationText = "";
    private bool _isReference;
    private string _ratioText = "";
    private int? _alignTarget;

    public LabDeviceViewModel(string key, LabViewModel owner)
    {
        Key = key;
        _owner = owner;
        SetReferenceCommand = new RelayCommand(() => _owner.SetReference(this));
        AlignCommand = new RelayCommand(() =>
        {
            if (_alignTarget is int t && Device?.CanWriteDpi == true) Device.ApplyDpi(t);
        });
    }

    public string Key { get; }
    public DeviceViewModel? Device { get; private set; }

    public string Name { get => _name; private set => Set(ref _name, value); }
    public int LiveHz { get => _liveHz; private set => Set(ref _liveHz, value); }
    public int PeakHz { get => _peakHz; private set => Set(ref _peakHz, value); }
    public double Counts { get => _counts; private set { if (Set(ref _counts, value)) OnPropertyChanged(nameof(CountsText)); } }
    public string CountsText => $"{_counts:F0}";
    public int? MeasuredDpi { get => _measuredDpi; private set { if (Set(ref _measuredDpi, value)) OnPropertyChanged(nameof(MeasuredDpiText)); } }
    public string MeasuredDpiText => _measuredDpi?.ToString() ?? "—";
    public string DeviationText { get => _deviationText; private set { if (Set(ref _deviationText, value)) OnPropertyChanged(nameof(HasInsight)); } }
    public bool IsReference { get => _isReference; private set => Set(ref _isReference, value); }
    public string RatioText { get => _ratioText; private set { if (Set(ref _ratioText, value)) OnPropertiesChanged(nameof(HasRatio), nameof(HasInsight)); } }
    public bool HasRatio => _ratioText.Length > 0;
    public bool HasInsight => _ratioText.Length > 0 || _deviationText.Length > 0;
    public int? AlignTarget { get => _alignTarget; private set { if (Set(ref _alignTarget, value)) OnPropertiesChanged(nameof(CanAlign), nameof(AlignText)); } }
    public bool CanAlign => _alignTarget.HasValue;
    public string AlignText => _alignTarget is int t ? $"对齐基准 → {t} DPI" : "";

    public ICommand SetReferenceCommand { get; }
    public ICommand AlignCommand { get; }

    internal void Update(RawInputSample sample, double inches, DeviceViewModel? device)
    {
        Device = device;
        Name = device != null ? device.Title : $"鼠标 {Key}";
        LiveHz = sample.LivePollingHz;
        PeakHz = sample.PeakPollingHz;
        Counts = sample.TotalDistanceCounts;
        MeasuredDpi = _counts > MinCounts ? (int)Math.Round(_counts / inches) : null;

        int? nominal = device?.HasDpi == true ? device.State.DpiX : null;
        DeviationText = MeasuredDpi is int m && nominal is int n && n > 0
            ? $"标称 {n} · 偏差 {(m - n) * 100.0 / n:+0.0;-0.0;0.0}%"
            : "";
    }

    internal void UpdateComparison(LabDeviceViewModel reference, bool isReference, bool counting)
    {
        IsReference = isReference;
        if (isReference || reference._counts < MinCounts || _counts < MinCounts)
        {
            RatioText = "";
            AlignTarget = null;
            return;
        }

        double ratio = _counts / reference._counts;
        RatioText = $"相对基准 ×{ratio:F3} · {(ratio - 1) * 100:+0.0;-0.0;0.0}%";

        if (!counting && Device is { CanWriteDpi: true, State.DpiX: int current } && Math.Abs(ratio - 1) > 0.005)
        {
            int step = Math.Max(1, Device.DpiStep);
            int target = (int)Math.Round(current / ratio / step) * step;
            target = Math.Clamp(target, Device.MinDpi, Device.MaxDpi);
            AlignTarget = target != current ? target : null;
        }
        else
        {
            AlignTarget = null;
        }
    }
}
