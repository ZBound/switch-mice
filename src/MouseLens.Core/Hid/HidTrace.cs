namespace MouseLens.Core.Hid;

/// <summary>
/// Opt-in raw-frame log (the --trace flag). Lets a remote tester send back exactly what the mouse
/// answered, so a protocol can be debugged without the hardware. No sink = no cost beyond a null check.
/// </summary>
public static class HidTrace
{
    private static readonly long Origin = Environment.TickCount64;

    public static Action<string>? Sink { get; set; }
    public static bool On => Sink != null;

    public static void Log(string message)
    {
        var sink = Sink;
        sink?.Invoke($"[{Environment.TickCount64 - Origin,6} ms] {message}");
    }

    public static string Hex(byte[]? data, int max = 64)
    {
        if (data == null) return "(null)";
        int n = Math.Min(data.Length, max);
        string hex = BitConverter.ToString(data, 0, n).Replace('-', ' ');
        return n < data.Length ? hex + " …" : hex;
    }
}
