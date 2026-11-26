using System.IO;
using System.Text.Json;

namespace PopCoop.Launcher;

internal static class GameLocator
{
    public static IEnumerable<string> Candidates(string? remembered)
    {
        if (!string.IsNullOrWhiteSpace(remembered)) yield return remembered!;

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        yield return @"C:\Games\Prince of Persia - The Lost Crown";
        yield return @"C:\popcoop-game";
        yield return Path.Combine(programFilesX86, @"Steam\steamapps\common\Prince of Persia The Lost Crown");
        yield return Path.Combine(programFiles, @"Steam\steamapps\common\Prince of Persia The Lost Crown");
        yield return Path.Combine(programFiles, @"Epic Games\PrinceOfPersiaTheLostCrown");
        yield return Path.Combine(programFilesX86, @"Ubisoft\Ubisoft Game Launcher\games\Prince of Persia The Lost Crown");
    }

    public static string? Detect(string? remembered)
    {
        var candidates = Candidates(remembered).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return candidates.FirstOrDefault(d => IsGame(d) && IsModInstalled(d))
               ?? candidates.FirstOrDefault(IsGame);
    }

    public static bool IsGame(string dir) =>
        !string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir, "TheLostCrown.exe"));

    public static bool IsModInstalled(string dir) =>
        IsGame(dir) && File.Exists(Path.Combine(dir, "BepInEx", "plugins", "PopCoop", "PopCoop.Loader.dll"));

    public static string BridgeFilePath(string dir) =>
        Path.Combine(dir, "BepInEx", "config", "popcoop", "bridge.json");

    /// <summary>Reads the endpoint the game wrote at plugin load; null while the game is not up.</summary>
    public static string? ReadBridgeEndpoint(string dir)
    {
        try
        {
            var file = BridgeFilePath(dir);
            if (!File.Exists(file)) return null;

            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (!doc.RootElement.TryGetProperty("endpoints", out var endpoints) ||
                endpoints.ValueKind != JsonValueKind.Array ||
                endpoints.GetArrayLength() == 0)
                return null;

            return endpoints[0].GetString();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
