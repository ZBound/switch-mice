namespace MouseLens.Core.Hid;

public sealed class HidDeviceInfo
{
    public required string DevicePath { get; init; }
    public ushort VendorId { get; init; }
    public ushort ProductId { get; init; }
    public ushort VersionNumber { get; init; }
    public ushort UsagePage { get; init; }
    public ushort Usage { get; init; }
    public ushort InputReportLength { get; init; }
    public ushort OutputReportLength { get; init; }
    public ushort FeatureReportLength { get; init; }
    public string ProductName { get; init; } = "";
    public string ManufacturerName { get; init; } = "";

    public string VidPidKey => $"{VendorId:X4}:{ProductId:X4}";

    public bool IsStandardMouse => UsagePage == 0x0001 && Usage == 0x0002;
}
