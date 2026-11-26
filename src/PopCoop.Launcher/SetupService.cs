using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace PopCoop.Launcher;

/// <summary>
/// In-app setup: installs the bundled BepInEx pre.2 (only when missing), copies the plugin from
/// the launcher's payload folder, writes the config this build needs and leaves a marker. No
/// PowerShell, no terminal, no external downloads.
/// </summary>
internal static class SetupService
{
    public const string ExpectedGameSha256 =
        "447BC0A6FB6B36E70F23DE9B6E9E4D8DDE128C2EA1427E93F69AC6B4997B0ED8";

    public static string PayloadRoot => Path.Combine(AppContext.BaseDirectory, "payload");
    public static string PluginPayload => Path.Combine(PayloadRoot, "plugin");
    public static string BepInExPayload => Path.Combine(PayloadRoot, "bepinex");

    public static bool IsModInstalled(string gameDir)
    {
        if (!GameLocator.IsGame(gameDir)) return false;
        return File.Exists(Path.Combine(gameDir, "BepInEx", "core", "BepInEx.Unity.IL2CPP.dll"))
               && File.Exists(Path.Combine(gameDir, "BepInEx", "plugins", "PopCoop", "PopCoop.Loader.dll"));
    }

    public static Task<(bool Ok, string Detail)> InstallAsync(string gameDir, IProgress<string>? progress = null)
    {
        return Task.Run(() =>
        {
            try
            {
                if (!GameLocator.IsGame(gameDir))
                    return (false, "TheLostCrown.exe was not found in " + gameDir + ".");

                var bepDll = Path.Combine(gameDir, "BepInEx", "core", "BepInEx.Unity.IL2CPP.dll");
                if (!File.Exists(bepDll))
                {
                    var zip = FindBepInExZip();
                    if (zip is null)
                        return (false, "This launcher is missing payload\\bepinex (the bundled BepInEx zip).");

                    progress?.Report("Installing BepInEx 6.0.0-pre.2…");
                    ZipFile.ExtractToDirectory(zip, gameDir, overwriteFiles: true);
                    if (!File.Exists(bepDll))
                        return (false, "BepInEx extraction did not produce " + bepDll + ".");
                }

                progress?.Report("Installing PopCoop…");
                var pluginSource = FindPluginSource();
                if (pluginSource is null)
                    return (false, "This launcher is missing payload\\plugin (the PopCoop DLLs).");

                var pluginDest = Path.Combine(gameDir, "BepInEx", "plugins", "PopCoop");
                Directory.CreateDirectory(pluginDest);
                foreach (var dll in Directory.GetFiles(pluginSource, "PopCoop.*.dll"))
                    File.Copy(dll, Path.Combine(pluginDest, Path.GetFileName(dll)), overwrite: true);

                progress?.Report("Configuring BepInEx…");
                ConfigureBepInEx(gameDir);

                File.WriteAllText(Path.Combine(gameDir, ".popcoop-installed"),
                    "{\"installed\":\"" + DateTime.UtcNow.ToString("o") + "\",\"version\":\"0.1.0\"}");

                var buildNote = "";
                try
                {
                    var hash = HashFile(Path.Combine(gameDir, "TheLostCrown.exe"));
                    if (!string.Equals(hash, ExpectedGameSha256, StringComparison.OrdinalIgnoreCase))
                        buildNote = " Note: this game build differs from the tested build; both players must run the same one.";
                }
                catch (Exception) { }

                progress?.Report("Ready.");
                return (true, "PopCoop installed into " + pluginDest + "." + buildNote);
            }
            catch (Exception ex)
            {
                return (false, ex.GetType().Name + ": " + ex.Message);
            }
        });
    }

    private static string? FindBepInExZip()
    {
        if (!Directory.Exists(BepInExPayload)) return null;
        return Directory.GetFiles(BepInExPayload, "*.zip").FirstOrDefault();
    }

    private static string? FindPluginSource()
    {
        if (Directory.Exists(PluginPayload)) return PluginPayload;

        // Developer convenience when running from the repo build output.
        var dev = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "PopCoop.Loader", "bin", "Release", "net6.0"));
        return Directory.Exists(dev) ? dev : null;
    }

    private static void ConfigureBepInEx(string gameDir)
    {
        var cfg = Path.Combine(gameDir, "BepInEx", "config", "BepInEx.cfg");
        const string key = "UnityLogListening = false";

        if (File.Exists(cfg))
        {
            var lines = File.ReadAllLines(cfg).ToList();
            var patched = false;
            for (var i = 0; i < lines.Count; i++)
            {
                if (lines[i].TrimStart().StartsWith("UnityLogListening", StringComparison.OrdinalIgnoreCase))
                {
                    lines[i] = key;
                    patched = true;
                }
            }
            if (!patched)
            {
                lines.Add("");
                lines.Add("[Logging]");
                lines.Add(key);
            }
            File.WriteAllLines(cfg, lines);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cfg)!);
            File.WriteAllText(cfg, "[Logging]\r\n\r\n" + key + "\r\n");
        }
    }

    private static string HashFile(string path)
    {
        using var sha = SHA256.Create();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(sha.ComputeHash(stream));
    }
}
