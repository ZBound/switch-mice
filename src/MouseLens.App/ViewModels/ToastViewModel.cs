using System.Windows.Input;
using System.Windows.Threading;
using MouseLens.App.Infrastructure;

namespace MouseLens.App.ViewModels;

public enum ToastKind { Info, Success, Warning, Error }

/// <summary>Single non-blocking toast; a new message replaces the current one in place.</summary>
public sealed class ToastViewModel : ObservableObject
{
    private readonly DispatcherTimer _timer = new();
    private string _message = "";
    private ToastKind _kind;
    private string? _actionText;
    private ICommand? _actionCommand;
    private bool _isOpen;

    public ToastViewModel()
    {
        _timer.Tick += (_, _) => Dismiss();
        DismissCommand = new RelayCommand(Dismiss);
    }

    public string Message { get => _message; private set => Set(ref _message, value); }
    public ToastKind Kind { get => _kind; private set => Set(ref _kind, value); }
    public string? ActionText { get => _actionText; private set => Set(ref _actionText, value); }
    public ICommand? ActionCommand { get => _actionCommand; private set => Set(ref _actionCommand, value); }
    public bool IsOpen { get => _isOpen; private set => Set(ref _isOpen, value); }
    public ICommand DismissCommand { get; }

    public void Show(string message, ToastKind kind = ToastKind.Info, string? actionText = null, Action? action = null)
    {
        Message = message;
        Kind = kind;
        ActionText = action == null ? null : actionText;
        ActionCommand = action == null ? null : new RelayCommand(() => { Dismiss(); action(); });
        IsOpen = true;

        _timer.Stop();
        _timer.Interval = TimeSpan.FromSeconds(kind == ToastKind.Error || action != null ? 5 : 3);
        _timer.Start();
    }

    public void Pause() => _timer.Stop();

    public void Resume()
    {
        if (IsOpen) { _timer.Stop(); _timer.Start(); }
    }

    public void Dismiss()
    {
        _timer.Stop();
        IsOpen = false;
    }
}
