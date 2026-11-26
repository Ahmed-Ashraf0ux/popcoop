using System;
using System.Security.Cryptography;
using System.Text;

namespace PopCoop.Core;

/// <summary>
/// Identifies the exact game content a peer runs. Two peers with different fingerprints
/// must refuse to connect: object ids and asset bundles only line up across identical builds.
/// </summary>
public static class ContentFingerprint
{
    private const string Prefix = "popcoop";

    /// <summary>
    /// Returns <c>v1-</c> followed by the first 16 hex characters of the SHA-256 of
    /// <c>popcoop|exeVersion|metadataSha|catalogSha</c>, with the hash inputs lower-cased.
    /// </summary>
    public static string Compute(string exeVersion, string metadataSha256, string catalogSha256)
    {
        if (string.IsNullOrWhiteSpace(exeVersion))
            throw new ArgumentException("game version is required", nameof(exeVersion));
        if (string.IsNullOrWhiteSpace(metadataSha256))
            throw new ArgumentException("global-metadata hash is required", nameof(metadataSha256));
        if (string.IsNullOrWhiteSpace(catalogSha256))
            throw new ArgumentException("addressables catalog hash is required", nameof(catalogSha256));

        var material = string.Join("|", Prefix, exeVersion.Trim(), Normalise(metadataSha256), Normalise(catalogSha256));
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(material));
        return "v1-" + ToHex(hash).Substring(0, 16);
    }

    private static string Normalise(string hash) => hash.Trim().ToLowerInvariant();

    private static string ToHex(byte[] bytes)
    {
        var sb = new StringBuilder(bytes.Length * 2);
        foreach (var b in bytes) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }
}
