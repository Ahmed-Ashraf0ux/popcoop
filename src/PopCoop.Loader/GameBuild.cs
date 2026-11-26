using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using PopCoop.Core;

namespace PopCoop.Loader;

internal static class GameBuild
{
    /// <summary>Product version of the running executable, as recorded in the fingerprint.</summary>
    public static string ExeVersion()
    {
        var exe = Process.GetCurrentProcess().MainModule?.FileName;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return "unknown";
        return FileVersionInfo.GetVersionInfo(exe).ProductVersion ?? "unknown";
    }

    /// <summary>
    /// Content fingerprint of this install: game version plus the two files that decide whether
    /// two peers agree on objects and assets. Mismatched peers refuse to connect.
    /// </summary>
    public static string Fingerprint()
    {
        try
        {
            var data = UnityEngine.Application.dataPath;           // ...\TheLostCrown_Data
            var metadata = Path.Combine(data, "il2cpp_data", "Metadata", "global-metadata.dat");
            var catalog = Path.Combine(data, "StreamingAssets", "aa", "catalog.json");
            return ContentFingerprint.Compute(ExeVersion(), Sha256(metadata), Sha256(catalog));
        }
        catch (Exception)
        {
            return "v1-unknown";
        }
    }

    private static string Sha256(string path)
    {
        if (!File.Exists(path)) return "missing";
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }
}
