using MouseLens.App.Infrastructure;
using MouseLens.Core.Models;

namespace MouseLens.App.ViewModels;

public sealed class StageOption : ObservableObject
{
    private int _dpi;

    public StageOption(int index, int dpi)
    {
        Index = index;
        _dpi = dpi;
    }

    public int Index { get; }
    public string Number => $"{Index + 1}";

    public int Dpi
    {
        get => _dpi;
        set { if (Set(ref _dpi, value)) OnPropertyChanged(nameof(Label)); }
    }

    public string Label => $"{_dpi}";
    public override string ToString() => $"档位 {Index + 1}：{_dpi} DPI"; // automation name
}

public sealed class PollingOption
{
    public PollingOption(int hz)
    {
        Hz = hz;
        Label = hz >= 1000 ? $"{hz / 1000}K" : $"{hz}";
    }

    public int Hz { get; }
    public string Label { get; }
    public override string ToString() => $"{Hz} Hz";
}

public sealed class PresetOption : ObservableObject
{
    private bool _isCurrent;

    public PresetOption(int dpi) => Dpi = dpi;

    public int Dpi { get; }
    public bool IsCurrent { get => _isCurrent; set => Set(ref _isCurrent, value); }
    public override string ToString() => $"{Dpi}";
}

public sealed record UndoEntry(DeviceViewModel Device, MouseDeviceState Before, string Description);

public interface IDeviceHost
{
    ToastViewModel Toast { get; }
    void PushUndo(UndoEntry entry);
    void Undo();
    void ShowLab();
    Task CopyToClipboardAsync(string text, string toast);
}
