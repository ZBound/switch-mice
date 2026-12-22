using System.Text.Json;
using MouseLens.Core.Models;

namespace MouseLens.Core.Registry;

public sealed class DeviceDatabase
{
    private readonly Dictionary<string, DeviceRegistryEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _entries.Count;

    public static DeviceDatabase LoadDefault()
    {
        var db = new DeviceDatabase();
        string baseDir = AppContext.BaseDirectory;
        db.LoadFileIfExists(Path.Combine(baseDir, "Data", "devices.json"));
        db.LoadFileIfExists(Path.Combine(baseDir, "Data", "devices.user.json"));
        return db;
    }

    public void LoadFileIfExists(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            string json = File.ReadAllText(path);
            var root = JsonSerializer.Deserialize<DeviceRegistryRoot>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            if (root?.Devices == null) return;
            foreach (var entry in root.Devices)
            {
                if (!string.IsNullOrWhiteSpace(entry.Vid) && !string.IsNullOrWhiteSpace(entry.Pid))
                    _entries[entry.VidPidKey] = entry;
            }
        }
        catch
        {
            // Keep running cleanly even if user JSON has syntax error
        }
    }

    public DeviceRegistryEntry? Find(ushort vid, ushort pid)
    {
        _entries.TryGetValue($"{vid:X4}:{pid:X4}", out var entry);
        return entry;
    }
}
