using System.Globalization;
using System.Text.Json;
using MouseLens.Core.Models;

namespace MouseLens.Core.Registry;

/// <summary>
/// VID:PID → model database. The editable source is <c>Data\devices.json</c> next to the EXE,
/// merged with an optional <c>Data\devices.user.json</c>. When the external file is missing (the
/// single-file EXE copied on its own) or unreadable, the host-supplied built-in copy is used, so
/// names never silently degrade to raw HID strings ("Rapoo Rapoo Gaming Device").
/// </summary>
public sealed class DeviceDatabase
{
    public const string FileName = "devices.json";
    public const string UserFileName = "devices.user.json";

    /// <summary>Built-in copy of devices.json (the App embeds a gzip of it). Set by the host at startup.</summary>
    public static Func<Stream?>? EmbeddedFallback { get; set; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly Dictionary<string, DeviceRegistryEntry> _entries = new(StringComparer.Ordinal);
    private readonly List<string> _warnings = new();

    public int Count => _entries.Count;

    /// <summary>Full path of the external devices.json in use; null when the built-in copy is used.</summary>
    public string? SourcePath { get; private set; }
    public bool UsesBuiltInCopy { get; private set; }
    public string? UserFilePath { get; private set; }
    public IReadOnlyList<string> Warnings => _warnings;

    public string SourceDescription =>
        SourcePath != null ? SourcePath
        : UsesBuiltInCopy ? "内置副本（EXE 旁未找到可用的 Data\\devices.json）"
        : "无";

    public static DeviceDatabase LoadDefault()
    {
        var db = new DeviceDatabase();
        var dirs = CandidateDataDirectories().ToList();
        string? dataDir = dirs.FirstOrDefault(d => File.Exists(Path.Combine(d, FileName)));

        if (dataDir != null && db.TryLoadFile(Path.Combine(dataDir, FileName)))
            db.SourcePath = Path.Combine(dataDir, FileName);
        else
        {
            if (dataDir == null) db._warnings.Add($"未找到 Data\\{FileName}（已查找：{string.Join("；", dirs)}）");
            db.TryLoadBuiltIn();
        }

        string userPath = Path.Combine(dataDir ?? dirs.FirstOrDefault() ?? AppContext.BaseDirectory, UserFileName);
        if (File.Exists(userPath) && db.TryLoadFile(userPath))
            db.UserFilePath = userPath;
        return db;
    }

    /// <summary>EXE folder first (AppContext.BaseDirectory is the EXE folder for single-file apps too).</summary>
    private static IEnumerable<string> CandidateDataDirectories()
    {
        string?[] bases = { AppContext.BaseDirectory, Path.GetDirectoryName(Environment.ProcessPath), Environment.CurrentDirectory };
        return bases
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .Select(b => Path.GetFullPath(Path.Combine(b!, "Data")))
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    public bool TryLoadFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Merge(stream, Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            _warnings.Add($"{Path.GetFileName(path)} 读取失败：{ex.Message}");
            return false;
        }
    }

    private void TryLoadBuiltIn()
    {
        try
        {
            using var stream = EmbeddedFallback?.Invoke();
            if (stream == null) { _warnings.Add("没有可用的内置设备库"); return; }
            UsesBuiltInCopy = Merge(stream, "内置设备库");
        }
        catch (Exception ex)
        {
            _warnings.Add($"内置设备库读取失败：{ex.Message}");
        }
    }

    /// <summary>Parses one file; a syntax error rejects that file only and is reported, never swallowed.</summary>
    private bool Merge(Stream stream, string label)
    {
        DeviceRegistryRoot? root;
        try
        {
            root = JsonSerializer.Deserialize<DeviceRegistryRoot>(stream, JsonOptions);
        }
        catch (JsonException ex)
        {
            _warnings.Add($"{label} 格式错误（第 {ex.LineNumber + 1} 行）：{ex.Message}");
            return false;
        }
        if (root?.Devices == null) { _warnings.Add($"{label} 缺少 devices 数组"); return false; }

        int skipped = 0;
        foreach (var entry in root.Devices)
        {
            if (Key(entry.Vid, entry.Pid) is string key) _entries[key] = entry;
            else skipped++;
        }
        if (skipped > 0) _warnings.Add($"{label} 有 {skipped} 条 vid/pid 不是 4 位十六进制，已跳过");
        return true;
    }

    public DeviceRegistryEntry? Find(ushort vid, ushort pid)
    {
        _entries.TryGetValue($"{vid:X4}:{pid:X4}", out var entry);
        return entry;
    }

    /// <summary>Accepts "24AE", "24ae", "0x24AE", " 24AE " → "24AE"; anything else is rejected.</summary>
    internal static string? NormalizeHex(string? text)
    {
        string s = text?.Trim() ?? "";
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return s.Length is > 0 and <= 4 && ushort.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort v)
            ? v.ToString("X4", CultureInfo.InvariantCulture)
            : null;
    }

    private static string? Key(string? vid, string? pid) =>
        NormalizeHex(vid) is string v && NormalizeHex(pid) is string p ? $"{v}:{p}" : null;
}
