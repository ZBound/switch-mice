using Microsoft.Win32;
using MouseLens.Core.Models;

namespace MouseLens.Core.Services;

public static class WindowsPointerService
{
    public static WindowsPointerInfo Read()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Mouse");
            if (key == null) return new WindowsPointerInfo();
            int sens = int.TryParse(key.GetValue("MouseSensitivity")?.ToString(), out var s) ? s : 10;
            int speed = int.TryParse(key.GetValue("MouseSpeed")?.ToString(), out var sp) ? sp : 0;
            return new WindowsPointerInfo
            {
                Sensitivity = sens,
                EnhancePointerPrecision = speed != 0
            };
        }
        catch
        {
            return new WindowsPointerInfo();
        }
    }
}
