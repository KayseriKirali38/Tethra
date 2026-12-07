using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tethra.App;

/// <summary>Who may connect: both transports, or only one.</summary>
public enum ConnectionMode { Auto, Cable, Bluetooth }

public sealed class PairedDevice
{
    /// <summary>The phone's HELLO device id, lowercase hex (culture-independent key).</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime LastSeenUtc { get; set; }
}

/// <summary>
/// Local settings in %LOCALAPPDATA%\Tethra\settings.json. Nothing here ever leaves the PC.
/// Thread-safe: the connect loop and the UI both use it.
/// </summary>
public sealed class AppSettings
{
    public string DeviceId { get; set; } = "";
    /// <summary>"" = follow Windows, else a BCP-47 tag ("en-US", "tr-TR").</summary>
    public string Language { get; set; } = "";
    public ConnectionMode Connection { get; set; } = ConnectionMode.Auto;
    public List<PairedDevice> Paired { get; set; } = new();

    private static readonly Lock Gate = new();
    private static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tethra", "settings.json");

    public static AppSettings Load()
    {
        AppSettings s;
        try
        {
            s = File.Exists(FilePath)
                ? JsonSerializer.Deserialize(File.ReadAllText(FilePath), SettingsJson.Default.AppSettings) ?? new()
                : new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Media.Log.Write("settings.json unreadable, starting fresh", ex);
            s = new();
        }
        if (s.DeviceId.Length != 32)
        {
            s.DeviceId = Convert.ToHexStringLower(Guid.NewGuid().ToByteArray());
            s.Save();
        }
        return s;
    }

    public void Save()
    {
        lock (Gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, SettingsJson.Default.AppSettings));
            File.Move(tmp, FilePath, overwrite: true);
        }
    }

    [JsonIgnore] public byte[] DeviceIdBytes => Convert.FromHexString(DeviceId);

    public bool IsPaired(string id)
    {
        lock (Gate) return Paired.Any(p => p.Id == id);
    }

    public void RememberPaired(string id, string name)
    {
        lock (Gate)
        {
            var p = Paired.FirstOrDefault(p => p.Id == id);
            if (p == null) Paired.Add(p = new PairedDevice { Id = id });
            p.Name = name;
            p.LastSeenUtc = DateTime.UtcNow;
        }
        Save();
    }

    public void Forget(string id)
    {
        lock (Gate) Paired.RemoveAll(p => p.Id == id);
        Save();
    }

    public List<PairedDevice> PairedSnapshot()
    {
        lock (Gate) return Paired.OrderByDescending(p => p.LastSeenUtc).ToList();
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJson : JsonSerializerContext;
