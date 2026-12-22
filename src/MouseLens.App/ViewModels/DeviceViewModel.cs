using System.Collections.ObjectModel;
using System.Windows.Input;
using MouseLens.App.Infrastructure;
using MouseLens.App.Services;
using MouseLens.Core.Models;

namespace MouseLens.App.ViewModels;

/// <summary>
/// One connected mouse. The card binds to this object for its whole lifetime: reads, writes and
/// re-scans update properties in place (no visual-tree rebuild, no focus loss).
///
/// Writes go through a per-device queue: operations run strictly in order on the HID worker,
/// a not-yet-started operation of the same kind is replaced by a newer one (rapid slider /
/// stepper / toggle input collapses into the last value), and every successful write is
/// read back before the UI accepts it.
/// </summary>
public sealed class DeviceViewModel : ObservableObject
{
    private static readonly int[] PresetValues = { 400, 800, 1600, 3200 };
    private const double SliderRange = 1000;
    private const int SliderCommitDelayMs = 450;
    private const int StepperCommitDelayMs = 550;

    private readonly IDeviceService _svc;
    private readonly IDeviceHost _host;
    private MouseDeviceState _state;
    private MouseDeviceState? _initial;

    private readonly List<WriteOp> _queue = new();
    private bool _pumping;
    private int? _requestedDpi;
    private CancellationTokenSource? _commitCts;
    private CancellationTokenSource? _busyCts;

    private int _activeStage = -1;
    private int? _pollingHz;
    private bool _motionSync, _linearCorrection, _rippleControl;
    private int _draftDpi;
    private bool _isDraggingDpi;
    private string _dpiInput = "";
    private bool _dpiInputDirty;
    private bool _dpiInputInvalid;
    private bool _isBusyVisible;

    public DeviceViewModel(IDeviceService svc, IDeviceHost host, DeviceSnapshot snapshot)
    {
        _svc = svc;
        _host = host;
        _state = snapshot.State;
        _initial = snapshot.Initial;

        StepDpiCommand = new RelayCommand(p => StepDpi(ParseInt(p, 1)));
        PresetCommand = new RelayCommand(p => { if (p is PresetOption o) SetDraftAndCommit(o.Dpi); });
        CommitDpiInputCommand = new RelayCommand(CommitDpiInput);
        RevertDpiInputCommand = new RelayCommand(RevertDpiInput);
        RestoreCommand = new RelayCommand(RestoreInitial);
        CopyDiagnosticsCommand = new AsyncRelayCommand(CopyDiagnosticsAsync);
        OpenLabCommand = new RelayCommand(() => _host.ShowLab());

        ApplyState(snapshot.State);
    }

    // ─────────────────────────── Identity ───────────────────────────

    public string Id => _state.Id;
    public MouseDeviceState State => _state;
    public string Title => $"{_state.Brand} {_state.Model}".Trim();
    public string ShortName => string.IsNullOrWhiteSpace(_state.Model) ? Title : _state.Model;
    public string ConnectionType => _state.ConnectionType;
    public string Sensor => _state.Sensor;
    public bool HasSensor => !string.IsNullOrWhiteSpace(_state.Sensor);
    public string VidPid => _state.VidPid;
    public string ProtocolName => _state.ProtocolName;
    public string StatusNote => _state.StatusNote;

    public bool HasBattery => _state.BatteryPercent.HasValue;
    public string BatteryText => _state.BatteryPercent is int p ? $"{p}%" : "";
    public bool IsCharging => _state.IsCharging == true;
    public bool IsBatteryLow => _state.BatteryPercent is <= 20 && !IsCharging;

    // ─────────────────────────── Capabilities ───────────────────────────

    private bool Has(MouseCapabilities c) => _state.Capabilities.HasFlag(c);

    public bool IsGeneric => _state.Capabilities == MouseCapabilities.None;
    public bool CanWriteDpi => Has(MouseCapabilities.WriteDpi) && _state.DpiX.HasValue;
    public bool HasStages => Has(MouseCapabilities.DpiStages) && Stages.Count > 1;
    public bool CanWritePolling => Has(MouseCapabilities.WritePollingRate) && PollingOptions.Count > 1;
    public bool CanMotionSync => Has(MouseCapabilities.MotionSync);
    public bool CanLinearCorrection => Has(MouseCapabilities.LinearCorrection);
    public bool CanRippleControl => Has(MouseCapabilities.RippleControl);
    public bool HasSensorToggles => CanMotionSync || CanLinearCorrection || CanRippleControl;
    public bool HasControls => CanWriteDpi || HasStages || CanWritePolling || HasSensorToggles;
    public bool IsReadOnlyWithData => !IsGeneric && !HasControls;

    public bool IsModified => _initial != null && HasControls && !SameSettings(_initial, _state);

    // ─────────────────────────── Metrics ───────────────────────────

    public bool HasDpi => _state.DpiX.HasValue;
    public string DpiValue => !HasDpi ? "—"
        : _state.DpiY.HasValue && _state.DpiY != _state.DpiX && !IsDpiPending ? $"{_state.DpiX}/{_state.DpiY}"
        : $"{_draftDpi}";
    public bool IsDpiPending => HasDpi && _draftDpi != (_requestedDpi ?? _state.DpiX);

    public bool HasPolling => _state.PollingRateHz.HasValue;
    public string PollingValue => _state.PollingRateHz is int hz ? $"{hz}" : "—";

    public string ThirdLabel => !string.IsNullOrWhiteSpace(_state.LiftOffDistance) ? "静默高度"
        : HasStages ? "当前档位"
        : HasBattery ? "电量"
        : "连接";

    public string ThirdValue => !string.IsNullOrWhiteSpace(_state.LiftOffDistance) ? _state.LiftOffDistance!.Replace(" mm", "")
        : HasStages ? $"{_activeStage + 1}/{Stages.Count}"
        : HasBattery ? $"{_state.BatteryPercent}"
        : _state.ConnectionType;

    public string ThirdUnit => !string.IsNullOrWhiteSpace(_state.LiftOffDistance) ? "mm"
        : !HasStages && HasBattery ? "%"
        : "";

    public bool ThirdIsText => string.IsNullOrWhiteSpace(_state.LiftOffDistance) && !HasStages && !HasBattery;

    // ─────────────────────────── Stages ───────────────────────────

    public ObservableCollection<StageOption> Stages { get; } = new();

    public int ActiveStageIndex
    {
        get => _activeStage;
        set
        {
            if (!HasStages || value < 0 || value >= Stages.Count || value == _activeStage) return;
            _activeStage = value;
            OnPropertiesChanged(nameof(ActiveStageIndex), nameof(ThirdValue));
            SetDraft(Stages[value].Dpi, fromSlider: false);

            int target = value;
            Enqueue(new WriteOp("stage",
                s => _svc.ApplyAsync(s, new MouseSettingsPatch { ActiveStageIndex = target }),
                (_, a) => $"已切换到档位 {target + 1} · {a.DpiX} DPI"));
        }
    }

    // ─────────────────────────── DPI editing ───────────────────────────

    public int MinDpi => Math.Max(1, _state.MinDpi);
    public int MaxDpi => Math.Max(MinDpi + 1, _state.MaxDpi);
    public int DpiStep => Math.Max(1, _state.DpiStep);
    public string DpiRangeText => $"{MinDpi}–{MaxDpi}，步进 {DpiStep}";
    public ObservableCollection<PresetOption> Presets { get; } = new();

    /// <summary>0..1000 on a quadratic curve: fine resolution where most users live (400–3200).</summary>
    public double SliderPosition
    {
        get => Math.Sqrt(Math.Clamp((_draftDpi - MinDpi) / (double)(MaxDpi - MinDpi), 0, 1)) * SliderRange;
        set
        {
            double t = Math.Clamp(value / SliderRange, 0, 1);
            int dpi = Snap((int)Math.Round(MinDpi + (MaxDpi - MinDpi) * t * t));
            if (dpi == _draftDpi) return;
            SetDraft(dpi, fromSlider: true);
            if (!_isDraggingDpi) ScheduleDpiCommit(SliderCommitDelayMs);
        }
    }

    /// <summary>Pushed from the view while the slider thumb is held; release commits immediately.</summary>
    public bool IsDraggingDpi
    {
        get => _isDraggingDpi;
        set
        {
            if (!Set(ref _isDraggingDpi, value)) return;
            if (!value) CommitDraftDpi();
            else CancelPendingCommit();
        }
    }

    public string DpiInput
    {
        get => _dpiInput;
        set
        {
            if (!Set(ref _dpiInput, value)) return;
            _dpiInputDirty = true;
            DpiInputInvalid = false;
            OnPropertyChanged(nameof(DpiInputHint));
        }
    }

    public bool DpiInputInvalid
    {
        get => _dpiInputInvalid;
        private set { if (Set(ref _dpiInputInvalid, value)) OnPropertyChanged(nameof(DpiInputHint)); }
    }

    public string DpiInputHint =>
        _dpiInputInvalid ? $"范围 {MinDpi}–{MaxDpi}"
        : _dpiInputDirty && _dpiInput != $"{_draftDpi}" ? "Enter 写入 · Esc 取消"
        : "";

    public ICommand StepDpiCommand { get; }
    public ICommand PresetCommand { get; }
    public ICommand CommitDpiInputCommand { get; }
    public ICommand RevertDpiInputCommand { get; }

    // ─────────────────────────── Polling & sensor ───────────────────────────

    public ObservableCollection<PollingOption> PollingOptions { get; } = new();

    public int? PollingRateHz
    {
        get => _pollingHz;
        set
        {
            if (value is not int hz || hz == _pollingHz || !CanWritePolling) return;
            _pollingHz = hz;
            OnPropertyChanged();
            Enqueue(new WriteOp("poll",
                s => _svc.ApplyAsync(s, new MouseSettingsPatch { PollingRateHz = hz }),
                (b, a) => $"回报率 {b.PollingRateHz} → {a.PollingRateHz} Hz"));
        }
    }

    public bool MotionSync
    {
        get => _motionSync;
        set => Toggle(ref _motionSync, value, "移动同步", v => new MouseSettingsPatch { MotionSync = v }, s => s.MotionSync);
    }

    public bool LinearCorrection
    {
        get => _linearCorrection;
        set => Toggle(ref _linearCorrection, value, "直线修正", v => new MouseSettingsPatch { LinearCorrection = v }, s => s.LinearCorrection);
    }

    public bool RippleControl
    {
        get => _rippleControl;
        set => Toggle(ref _rippleControl, value, "波纹修正", v => new MouseSettingsPatch { RippleControl = v }, s => s.RippleControl);
    }

    // ─────────────────────────── Busy & actions ───────────────────────────

    public bool IsBusy => _pumping;

    /// <summary>Shown only if an operation outlasts 140 ms, so fast writes never flicker.</summary>
    public bool IsBusyVisible { get => _isBusyVisible; private set => Set(ref _isBusyVisible, value); }

    public ICommand RestoreCommand { get; }
    public ICommand CopyDiagnosticsCommand { get; }
    public ICommand OpenLabCommand { get; }

    // ═══════════════════════════ State sync ═══════════════════════════

    /// <summary>Called by the host after a hot-plug / manual re-scan.</summary>
    public void UpdateFromScan(DeviceSnapshot snapshot)
    {
        _initial = snapshot.Initial ?? _initial;
        if (_pumping) return; // the queue will publish a fresher, verified state
        ApplyState(snapshot.State);
    }

    private void ApplyState(MouseDeviceState s)
    {
        _state = s;

        SyncStages(s);
        SyncPolling(s);
        SyncPresets();

        _activeStage = s.ActiveStageIndex ?? -1;
        _pollingHz = s.PollingRateHz;
        _motionSync = s.MotionSync == true;
        _linearCorrection = s.LinearCorrection == true;
        _rippleControl = s.RippleControl == true;

        bool editingDpi = _isDraggingDpi || _commitCts != null || _queue.Any(q => q.Kind == "dpi");
        if (!editingDpi)
        {
            _draftDpi = s.DpiX ?? Math.Clamp(1600, MinDpi, MaxDpi);
            if (!_dpiInputDirty) _dpiInput = $"{_draftDpi}";
        }
        UpdatePresetFlags();

        OnPropertyChanged(string.Empty); // refresh every binding on the card in place
    }

    private void SyncStages(MouseDeviceState s)
    {
        int count = s.Capabilities.HasFlag(MouseCapabilities.DpiStages)
            ? Math.Min(s.EnabledStageCount ?? s.DpiStages.Count, s.DpiStages.Count)
            : 0;
        while (Stages.Count > count) Stages.RemoveAt(Stages.Count - 1);
        for (int i = 0; i < count; i++)
        {
            if (i < Stages.Count) Stages[i].Dpi = s.DpiStages[i];
            else Stages.Add(new StageOption(i, s.DpiStages[i]));
        }
    }

    private void SyncPolling(MouseDeviceState s)
    {
        var rates = s.Capabilities.HasFlag(MouseCapabilities.WritePollingRate) ? s.SupportedPollingRates : new List<int>();
        if (PollingOptions.Select(o => o.Hz).SequenceEqual(rates)) return;
        PollingOptions.Clear();
        foreach (int hz in rates) PollingOptions.Add(new PollingOption(hz));
    }

    private void SyncPresets()
    {
        var values = PresetValues.Where(v => v >= MinDpi && v <= MaxDpi).ToList();
        if (Presets.Select(p => p.Dpi).SequenceEqual(values)) return;
        Presets.Clear();
        foreach (int v in values) Presets.Add(new PresetOption(v));
    }

    private void UpdatePresetFlags()
    {
        foreach (var p in Presets) p.IsCurrent = p.Dpi == _draftDpi;
    }

    private static bool SameSettings(MouseDeviceState a, MouseDeviceState b) =>
        a.DpiX == b.DpiX && a.DpiY == b.DpiY &&
        a.ActiveStageIndex == b.ActiveStageIndex &&
        a.PollingRateHz == b.PollingRateHz &&
        a.MotionSync == b.MotionSync &&
        a.LinearCorrection == b.LinearCorrection &&
        a.RippleControl == b.RippleControl &&
        a.DpiStages.SequenceEqual(b.DpiStages);

    // ═══════════════════════════ DPI draft & commit ═══════════════════════════

    private int Snap(int dpi)
    {
        int v = (int)Math.Round(dpi / (double)DpiStep) * DpiStep;
        return Math.Clamp(v, MinDpi, MaxDpi);
    }

    private void SetDraft(int dpi, bool fromSlider)
    {
        _draftDpi = dpi;
        _dpiInput = $"{dpi}";
        _dpiInputDirty = false;
        _dpiInputInvalid = false;
        UpdatePresetFlags();
        OnPropertiesChanged(nameof(DpiValue), nameof(IsDpiPending), nameof(DpiInput), nameof(DpiInputInvalid), nameof(DpiInputHint));
        if (!fromSlider) OnPropertyChanged(nameof(SliderPosition));
    }

    private void StepDpi(int steps)
    {
        if (!CanWriteDpi) return;
        SetDraft(Snap(_draftDpi + steps * DpiStep), fromSlider: false);
        ScheduleDpiCommit(StepperCommitDelayMs);
    }

    private void SetDraftAndCommit(int dpi)
    {
        if (!CanWriteDpi) return;
        SetDraft(Snap(dpi), fromSlider: false);
        CommitDraftDpi();
    }

    /// <summary>Used by the lab to apply a measured alignment.</summary>
    public void ApplyDpi(int dpi) => SetDraftAndCommit(dpi);

    private void CommitDpiInput()
    {
        if (!int.TryParse(_dpiInput.Trim(), out int v) || v < MinDpi || v > MaxDpi)
        {
            DpiInputInvalid = true;
            return;
        }
        SetDraftAndCommit(v);
    }

    private void RevertDpiInput()
    {
        CancelPendingCommit();
        SetDraft(_requestedDpi ?? _state.DpiX ?? _draftDpi, fromSlider: false);
    }

    private async void ScheduleDpiCommit(int delayMs)
    {
        CancelPendingCommit();
        var cts = _commitCts = new CancellationTokenSource();
        try
        {
            await Task.Delay(delayMs, cts.Token);
        }
        catch (TaskCanceledException)
        {
            return;
        }
        if (!ReferenceEquals(_commitCts, cts)) return;
        _commitCts = null;
        CommitDraftDpi();
    }

    private void CancelPendingCommit()
    {
        _commitCts?.Cancel();
        _commitCts = null;
    }

    private void CommitDraftDpi()
    {
        CancelPendingCommit();
        if (!CanWriteDpi) return;
        int target = _draftDpi;
        if (target == (_requestedDpi ?? _state.DpiX)) return;

        _requestedDpi = target;
        Enqueue(new WriteOp("dpi",
            s => _svc.ApplyAsync(s, new MouseSettingsPatch { Dpi = target }),
            (b, a) => $"DPI {b.DpiX} → {a.DpiX}",
            dpiTarget: target));
    }

    // ═══════════════════════════ Toggles ═══════════════════════════

    /// <summary>Optimistic toggle: the switch moves immediately, rolls back if the write fails.</summary>
    private void Toggle(ref bool field, bool value, string name,
        Func<bool, MouseSettingsPatch> patch, Func<MouseDeviceState, bool?> read,
        [System.Runtime.CompilerServices.CallerMemberName] string property = "")
    {
        if (field == value) return;
        field = value;
        OnPropertyChanged(property);
        bool v = value;
        Enqueue(new WriteOp(property,
            s => _svc.ApplyAsync(s, patch(v)),
            (_, a) => $"{name}已{(read(a) == true ? "开启" : "关闭")}"));
    }

    // ═══════════════════════════ Restore / undo ═══════════════════════════

    private void RestoreInitial()
    {
        if (!IsModified) { _host.Toast.Show("当前已是打开前的设置"); return; }
        Enqueue(new WriteOp("restore", s => _svc.RestoreInitialAsync(s), (_, _) => "已还原为打开前的设置"));
    }

    public void EnqueueRestoreTo(MouseDeviceState target, string description) =>
        Enqueue(new WriteOp("undo", s => _svc.RestoreToAsync(s, target), (_, _) => $"已撤销：{description}", undoable: false));

    private async Task CopyDiagnosticsAsync()
    {
        string text = await _svc.GetDiagnosticsAsync(Id);
        await _host.CopyToClipboardAsync(text, $"已复制 {VidPid} 的 HID 诊断信息，可直接粘贴给开发者 / AI");
    }

    // ═══════════════════════════ Write queue ═══════════════════════════

    private sealed class WriteOp
    {
        public WriteOp(string kind, Func<MouseDeviceState, Task<WriteResult>> run,
            Func<MouseDeviceState, MouseDeviceState, string> describe, bool undoable = true, int? dpiTarget = null)
        {
            Kind = kind;
            Run = run;
            Describe = describe;
            Undoable = undoable;
            DpiTarget = dpiTarget;
        }

        public string Kind { get; }
        public Func<MouseDeviceState, Task<WriteResult>> Run { get; }
        /// <summary>(before, after) → human summary.</summary>
        public Func<MouseDeviceState, MouseDeviceState, string> Describe { get; }
        public bool Undoable { get; }
        public int? DpiTarget { get; }
    }

    private void Enqueue(WriteOp op)
    {
        int last = _queue.Count - 1;
        if (last >= 0 && _queue[last].Kind == op.Kind && op.Kind != "undo") _queue[last] = op;
        else _queue.Add(op);
        if (!_pumping) _ = PumpAsync();
    }

    private async Task PumpAsync()
    {
        _pumping = true;
        BeginBusy();
        try
        {
            while (_queue.Count > 0)
            {
                var op = _queue[0];
                _queue.RemoveAt(0);
                var before = _state;

                WriteResult r;
                try { r = await op.Run(before); }
                catch (Exception ex) { r = new WriteResult(false, ex.Message, null); }

                if (op.DpiTarget.HasValue && !_queue.Any(q => q.Kind == "dpi") && _requestedDpi == op.DpiTarget)
                    _requestedDpi = null;

                if (r.Success && r.State != null)
                {
                    ApplyState(r.State);
                    bool verified = !r.Message.Contains("回读未响应");
                    string text = $"{ShortName} · {op.Describe(before, r.State)}{(verified ? " · 已回读校验" : " · 回读未响应，请刷新确认")}";
                    if (op.Undoable && !SameSettings(before, r.State))
                    {
                        _host.PushUndo(new UndoEntry(this, before, op.Describe(before, r.State)));
                        _host.Toast.Show(text, verified ? ToastKind.Success : ToastKind.Warning, "撤销", _host.Undo);
                    }
                    else
                    {
                        _host.Toast.Show(text, verified ? ToastKind.Success : ToastKind.Warning);
                    }
                }
                else
                {
                    if (op.DpiTarget.HasValue) _requestedDpi = null;
                    ApplyState(_state); // roll optimistic UI back to the last verified state
                    _host.Toast.Show($"{ShortName} · {r.Message}", ToastKind.Error);
                }
            }
        }
        finally
        {
            _pumping = false;
            EndBusy();
        }
    }

    private async void BeginBusy()
    {
        OnPropertyChanged(nameof(IsBusy));
        _busyCts?.Cancel();
        var cts = _busyCts = new CancellationTokenSource();
        try { await Task.Delay(140, cts.Token); }
        catch (TaskCanceledException) { return; }
        if (_pumping) IsBusyVisible = true;
    }

    private void EndBusy()
    {
        _busyCts?.Cancel();
        _busyCts = null;
        IsBusyVisible = false;
        OnPropertyChanged(nameof(IsBusy));
    }

    private static int ParseInt(object? p, int fallback) => p switch
    {
        int i => i,
        string s when int.TryParse(s, out int v) => v,
        _ => fallback
    };
}
