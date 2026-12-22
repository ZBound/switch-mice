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
            int outAt = Array.FindIndex(e.Args, a => a.Equals("--out", StringComparison.OrdinalIgnoreCase));
            string? outPath = outAt >= 0 && outAt + 1 < e.Args.Length ? e.Args[outAt + 1] : null;
            RunDump(includeDiagnostics: Flag("--diag"), trace: Flag("--trace"), outPath);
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

    /// <summary>
    /// Console scan report. With <paramref name="outPath"/> it is also written to that file (UTF-8 with
    /// BOM for Notepad): a GUI-subsystem EXE's output does not reliably follow cmd's "&gt;" redirection,
    /// so the one-click diagnostics script relies on this instead.
    /// </summary>
    private static void RunDump(bool includeDiagnostics, bool trace, string? outPath)
    {
        AttachConsole(-1);
        Console.OutputEncoding = Encoding.UTF8;
        var sb = new StringBuilder();
        var gate = new object();
        void Line(string text = "")
        {
            lock (gate) sb.AppendLine(text);
            Console.WriteLine(text);
        }

        if (trace) MouseLens.Core.Hid.HidTrace.Sink = line => Line("  · " + line);
        try
        {
            Line($"MouseLens {typeof(App).Assembly.GetName().Version} · {DateTime.Now:yyyy-MM-dd HH:mm:ss} · Windows {Environment.OSVersion.Version}");
            var mgr = new MouseManager();
            var winPtr = WindowsPointerService.Read();
            Line($"MouseLens DB: {mgr.DatabaseDeviceCount} models ({mgr.Database.SourceDescription}) | WinPointer: {winPtr.ScaleLabel} | Accel: {winPtr.EnhancePointerPrecision}");
            foreach (string w in mgr.Database.Warnings) Line($"  ! {w}");
            var mice = mgr.ScanConnectedMice();
            Line($"Detected mice: {mice.Count}");
            foreach (var m in mice)
            {
                Line($"- {m.DisplayName} [{m.VidPid}] | {m.ConnectionType} | {m.Sensor} | Proto={m.ProtocolName} | DPI=({m.DpiX},{m.DpiY}) | Poll={m.PollingRateHz}Hz | LOD={m.LiftOffDistance} | MS={m.MotionSync} Lin={m.LinearCorrection} Rip={m.RippleControl} | Stages=[{string.Join(",", m.DpiStages)}] | Rates=[{string.Join(",", m.SupportedPollingRates)}] | DpiRange={m.MinDpi}-{m.MaxDpi}/{m.DpiStep} | Bat={(m.BatteryPercent is int b ? $"{b}%" : "")}{(m.IsCharging == true ? "(充电)" : "")} | Note={m.StatusNote}");
            }
            if (includeDiagnostics)
            {
                Line();
                foreach (string l in mgr.BuildDiagnosticsReport().TrimEnd().Split('\n'))
                    Line(l.TrimEnd('\r'));
            }
        }
        catch (Exception ex)
        {
            Line($"!! 扫描异常: {ex}");
        }
        finally
        {
            MouseLens.Core.Hid.HidTrace.Sink = null;
            if (outPath != null)
            {
                string text;
                lock (gate) text = sb.ToString();
                File.WriteAllText(outPath, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            }
        }
    }
}
