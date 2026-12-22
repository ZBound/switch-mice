namespace MouseLens.Core.Models;

public sealed class WindowsPointerInfo
{
    public int Sensitivity { get; init; } = 10;
    public bool EnhancePointerPrecision { get; init; }
    public string ScaleLabel => Sensitivity switch
    {
        1 => "1/11 (0.03x)",
        2 => "2/11 (0.06x)",
        4 => "3/11 (0.25x)",
        6 => "4/11 (0.50x)",
        8 => "5/11 (0.75x)",
        10 => "6/11 (1:1 原生)",
        12 => "7/11 (1.50x)",
        14 => "8/11 (2.00x)",
        16 => "9/11 (2.50x)",
        18 => "10/11 (3.00x)",
        20 => "11/11 (3.50x)",
        _ => $"{Sensitivity}/20"
    };
}
