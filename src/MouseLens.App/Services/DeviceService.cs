using System.IO;
using MouseLens.Core.Models;
using MouseLens.Core.Services;

namespace MouseLens.App.Services;

public sealed record DeviceSnapshot(MouseDeviceState State, MouseDeviceState? Initial);

public sealed record ScanResult(IReadOnlyList<DeviceSnapshot> Devices, WindowsPointerInfo Pointer);

public sealed record WriteResult(bool Success, string Message, MouseDeviceState? State);

/// <summary>
/// UI-facing device API. Every call is asynchronous and HID traffic never touches the UI thread.
/// </summary>
public interface IDeviceService
{
    int DatabaseCount { get; }
    /// <summary>External devices.json in use, or null when the built-in copy is used.</summary>
    string? DatabasePath { get; }
    /// <summary>Where the database came from plus any load warnings (tooltip text).</summary>
    string DatabaseNote { get; }
    Task InitializeAsync();
    Task<ScanResult> ScanAsync(CancellationToken ct = default);
    Task<WriteResult> ApplyAsync(MouseDeviceState current, MouseSettingsPatch patch, CancellationToken ct = default);
    Task<WriteResult> RestoreToAsync(MouseDeviceState current, MouseDeviceState target, CancellationToken ct = default);
    Task<WriteResult> RestoreInitialAsync(MouseDeviceState current, CancellationToken ct = default);
    Task<string> GetDiagnosticsAsync(string? deviceId, CancellationToken ct = default);
}

/// <summary>
/// Real hardware backend. <see cref="MouseManager"/> is not thread-safe, so all calls run on the
/// thread pool behind one gate: HID transactions are strictly serialised (a scan triggered by
/// hot-plug waits for an in-flight write instead of interleaving with it).
/// </summary>
public sealed class HidDeviceService : IDeviceService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private MouseManager? _manager;

    public int DatabaseCount => _manager?.DatabaseDeviceCount ?? 0;
    public string? DatabasePath => _manager?.Database.SourcePath;
    public string DatabaseNote => _manager == null ? "" :
        string.Join("\n", new[] { _manager.Database.SourceDescription }.Concat(_manager.Database.Warnings));

    public Task InitializeAsync() => RunAsync(_ => 0, default);

    public Task<ScanResult> ScanAsync(CancellationToken ct = default) => RunAsync(m =>
    {
        var pointer = WindowsPointerService.Read();
        var list = m.ScanConnectedMice()
            .Select(s => new DeviceSnapshot(s, m.GetInitialSnapshot(s.Id)))
            .ToList();
        return new ScanResult(list, pointer);
    }, ct);

    public Task<WriteResult> ApplyAsync(MouseDeviceState current, MouseSettingsPatch patch, CancellationToken ct = default) =>
        RunAsync(m => ToResult(m.ApplyAndVerify(current, patch)), ct);

    public Task<WriteResult> RestoreToAsync(MouseDeviceState current, MouseDeviceState target, CancellationToken ct = default) =>
        RunAsync(m => ToResult(m.RestoreTo(current, target)), ct);

    public Task<WriteResult> RestoreInitialAsync(MouseDeviceState current, CancellationToken ct = default) =>
        RunAsync(m => ToResult(m.RestoreInitial(current)), ct);

    public Task<string> GetDiagnosticsAsync(string? deviceId, CancellationToken ct = default) =>
        RunAsync(m => m.BuildDiagnosticsReport(deviceId), ct);

    private static WriteResult ToResult((bool Success, string Message, MouseDeviceState? VerifiedState) r) =>
        new(r.Success, r.Message, r.VerifiedState);

    private async Task<T> RunAsync<T>(Func<MouseManager, T> work, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                _manager ??= new MouseManager();
                return work(_manager);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}
