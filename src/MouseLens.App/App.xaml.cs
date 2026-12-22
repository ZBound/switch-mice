using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using MouseLens.Core.Services;

namespace MouseLens.App;

public partial class App : Application
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Any(a => a.Equals("--dump", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(-1);
            Console.OutputEncoding = Encoding.UTF8;
            var mgr = new MouseManager();
            var winPtr = WindowsPointerService.Read();
            Console.WriteLine($"MouseLens DB: {mgr.DatabaseDeviceCount} models | WinPointer: {winPtr.ScaleLabel} | Accel: {winPtr.EnhancePointerPrecision}");
            var mice = mgr.ScanConnectedMice();
            Console.WriteLine($"Detected mice: {mice.Count}");
            foreach (var m in mice)
            {
                Console.WriteLine($"- {m.Brand} {m.Model} [{m.VidPid}] | {m.ConnectionType} | {m.Sensor} | Proto={m.ProtocolName} | DPI=({m.DpiX},{m.DpiY}) | Poll={m.PollingRateHz}Hz | LOD={m.LiftOffDistance} | MS={m.MotionSync} Lin={m.LinearCorrection} Rip={m.RippleControl} | Stages=[{string.Join(",", m.DpiStages)}]");
            }
            Shutdown(0);
            return;
        }

        base.OnStartup(e);
    }
}
