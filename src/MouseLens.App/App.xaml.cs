using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using MouseLens.App.Infrastructure;
using MouseLens.App.Services;
using MouseLens.App.ViewModels;
using System.IO;
using System.IO.Compression;
using MouseLens.Core.Registry;
using MouseLens.Core.Services;

namespace MouseLens.App;

public partial class App : Application
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    protected override void OnStartup(StartupEventArgs e)
    {
        DeviceDatabase.EmbeddedFallback = OpenBuiltInDatabase;
        bool Flag(string name) => e.Args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));

        if (Flag("--dump"))
        {
            RunDump(includeDiagnostics: Flag("--diag"), trace: Flag("--trace"));
            Shutdown(0);
            return;
        }

        base.OnStartup(e);
        SliderDrag.Initialize();
        FontSetup.Apply(Resources);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) => args.SetObserved();

        bool demo = Flag("--demo");
        IDeviceService service = demo ? new DemoDeviceService() : new HidDeviceService();
        var vm = new MainViewModel(service, demo);
        // Mica is opt-in: it requires DWM glass, and glass forces grayscale (non-ClearType) text.
        var window = new MainWindow(vm, allowMica: Flag("--mica"));
        MainWindow = window;
        window.Show();
        _ = vm.InitializeAsync();
    }

    /// <summary>Gzip copy of Data\devices.json embedded at build time (see the csproj).</summary>
    private static Stream? OpenBuiltInDatabase()
    {
        var gz = typeof(App).Assembly.GetManifestResourceStream("MouseLens.devices.json.gz");
        return gz == null ? null : new GZipStream(gz, CompressionMode.Decompress);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (MainWindow?.DataContext is MainViewModel vm)
        {
            vm.Toast.Show($"发生错误：{e.Exception.Message}", ToastKind.Error);
            e.Handled = true;
        }
    }

    private static void RunDump(bool includeDiagnostics, bool trace)
    {
        AttachConsole(-1);
        Console.OutputEncoding = Encoding.UTF8;
        if (trace) MouseLens.Core.Hid.HidTrace.Sink = line => Console.WriteLine("  · " + line);
        var mgr = new MouseManager();
        var winPtr = WindowsPointerService.Read();
        Console.WriteLine($"MouseLens DB: {mgr.DatabaseDeviceCount} models ({mgr.Database.SourceDescription}) | WinPointer: {winPtr.ScaleLabel} | Accel: {winPtr.EnhancePointerPrecision}");
        foreach (string w in mgr.Database.Warnings) Console.WriteLine($"  ! {w}");
        var mice = mgr.ScanConnectedMice();
        Console.WriteLine($"Detected mice: {mice.Count}");
        foreach (var m in mice)
        {
            Console.WriteLine($"- {m.DisplayName} [{m.VidPid}] | {m.ConnectionType} | {m.Sensor} | Proto={m.ProtocolName} | DPI=({m.DpiX},{m.DpiY}) | Poll={m.PollingRateHz}Hz | LOD={m.LiftOffDistance} | MS={m.MotionSync} Lin={m.LinearCorrection} Rip={m.RippleControl} | Stages=[{string.Join(",", m.DpiStages)}] | Rates=[{string.Join(",", m.SupportedPollingRates)}] | DpiRange={m.MinDpi}-{m.MaxDpi}/{m.DpiStep} | Bat={(m.BatteryPercent is int b ? $"{b}%" : "")}{(m.IsCharging == true ? "(充电)" : "")} | Note={m.StatusNote}");
        }
        if (includeDiagnostics)
        {
            Console.WriteLine();
            Console.Write(mgr.BuildDiagnosticsReport());
        }
    }
}
