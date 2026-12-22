using System.Text.Json.Serialization;

namespace MouseLens.Core.Models;

public sealed class DeviceRegistryRoot
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0";

    [JsonPropertyName("devices")]
    public List<DeviceRegistryEntry> Devices { get; set; } = new();
}

public sealed class DeviceRegistryEntry
{
    [JsonPropertyName("vid")]
    public string Vid { get; set; } = "";

    [JsonPropertyName("pid")]
    public string Pid { get; set; } = "";

    [JsonPropertyName("brand")]
    public string Brand { get; set; } = "";

    [JsonPropertyName("model")]
    public string Model { get; set; } = "";

    [JsonPropertyName("protocol")]
    public string Protocol { get; set; } = "generic";

    [JsonPropertyName("sensor")]
    public string Sensor { get; set; } = "";

    [JsonPropertyName("connection")]
    public string Connection { get; set; } = "";

    [JsonPropertyName("maxDpi")]
    public int MaxDpi { get; set; } = 30000;

    [JsonPropertyName("dpiStep")]
    public int DpiStep { get; set; } = 50;

    [JsonPropertyName("notes")]
    public string Notes { get; set; } = "";

    public string VidPidKey => $"{Vid.ToUpperInvariant()}:{Pid.ToUpperInvariant()}";
}
