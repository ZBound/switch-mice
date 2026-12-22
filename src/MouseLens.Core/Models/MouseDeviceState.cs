namespace MouseLens.Core.Models;

[Flags]
public enum MouseCapabilities
{
    None = 0,
    ReadDpi = 1 << 0,
    WriteDpi = 1 << 1,
    ReadPollingRate = 1 << 2,
    WritePollingRate = 1 << 3,
    ReadBattery = 1 << 4,
    MotionSync = 1 << 5,
    LinearCorrection = 1 << 6,
    RippleControl = 1 << 7,
    DpiStages = 1 << 8,
    LiftOffDistance = 1 << 9
}

public sealed class MouseDeviceState
{
    public required string Id { get; init; }
    public ushort VendorId { get; init; }
    public ushort ProductId { get; init; }
    public string VidPid => $"{VendorId:X4}:{ProductId:X4}";
    public string Brand { get; set; } = "";
    public string Model { get; set; } = "";
    /// <summary>Brand + model with the brand not repeated (see <see cref="DeviceNaming.Compose"/>).</summary>
    public string DisplayName => DeviceNaming.Compose(Brand, Model);
    public string Sensor { get; set; } = "";
    public string ConnectionType { get; set; } = "USB";
    public string ProtocolName { get; set; } = "Generic HID";
    public string StatusNote { get; set; } = "";
    /// <summary>Protocol-level sub-device address, e.g. the HID++ receiver slot the mouse answered on.</summary>
    public int? ProtocolDeviceIndex { get; set; }

    public MouseCapabilities Capabilities { get; set; } = MouseCapabilities.None;

    public int? DpiX { get; set; }
    public int? DpiY { get; set; }
    public int MinDpi { get; set; } = 50;
    public int MaxDpi { get; set; } = 30000;
    public int DpiStep { get; set; } = 50;
    public int? ActiveStageIndex { get; set; }
    public int? EnabledStageCount { get; set; }
    public List<int> DpiStages { get; set; } = new();

    public int? PollingRateHz { get; set; }
    public List<int> SupportedPollingRates { get; set; } = new() { 125, 250, 500, 1000 };

    public int? BatteryPercent { get; set; }
    public bool? IsCharging { get; set; }

    public bool? MotionSync { get; set; }
    public bool? LinearCorrection { get; set; }
    public bool? RippleControl { get; set; }
    public string? LiftOffDistance { get; set; }

    public MouseDeviceState Clone() => new()
    {
        Id = Id,
        VendorId = VendorId,
        ProductId = ProductId,
        Brand = Brand,
        Model = Model,
        Sensor = Sensor,
        ConnectionType = ConnectionType,
        ProtocolName = ProtocolName,
        StatusNote = StatusNote,
        ProtocolDeviceIndex = ProtocolDeviceIndex,
        Capabilities = Capabilities,
        DpiX = DpiX,
        DpiY = DpiY,
        MinDpi = MinDpi,
        MaxDpi = MaxDpi,
        DpiStep = DpiStep,
        ActiveStageIndex = ActiveStageIndex,
        EnabledStageCount = EnabledStageCount,
        DpiStages = new List<int>(DpiStages),
        PollingRateHz = PollingRateHz,
        SupportedPollingRates = new List<int>(SupportedPollingRates),
        BatteryPercent = BatteryPercent,
        IsCharging = IsCharging,
        MotionSync = MotionSync,
        LinearCorrection = LinearCorrection,
        RippleControl = RippleControl,
        LiftOffDistance = LiftOffDistance
    };
}

public sealed class MouseSettingsPatch
{
    public int? Dpi { get; set; }
    public int? ActiveStageIndex { get; set; }
    public int? PollingRateHz { get; set; }
    public bool? MotionSync { get; set; }
    public bool? LinearCorrection { get; set; }
    public bool? RippleControl { get; set; }

    public bool IsEmpty =>
        Dpi == null && ActiveStageIndex == null && PollingRateHz == null &&
        MotionSync == null && LinearCorrection == null && RippleControl == null;
}
