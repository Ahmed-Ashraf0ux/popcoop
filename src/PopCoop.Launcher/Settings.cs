using System.IO;
using System.Text.Json;

namespace PopCoop.Launcher;

internal sealed class Settings
{
    public string? GameDir { get; set; }
    public int Port { get; set; } = 27015;
    public string? LastHost { get; set; }
    public string Mode { get; set; } = "host";

    /// <summary>Use the Spacewar (AppID 480) relay instead of a direct IP connection.</summary>
    public bool SteamMode { get; set; }

    /// <summary>Optional user-chosen screenshot used as the hero artwork (personal use).</summary>
    public string? ArtworkPath { get; set; }

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PopCoop", "launcher.json");

    public static Settings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new Settings();
            var json = File.ReadAllText(FilePath);
            var settings = JsonSerializer.Deserialize<Settings>(json) ?? new Settings();
            if (settings.Port <= 0 || settings.Port > 65535) settings.Port = 27015;
            return settings;
        }
        catch (Exception)
        {
            return new Settings();
        }
    }

    public void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(FilePath)!;
            Directory.CreateDirectory(dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception)
        {
            // A launcher preference is never worth failing a session over.
        }
    }
}
