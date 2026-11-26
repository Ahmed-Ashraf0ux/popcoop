using System;
using System.Text;

namespace PopCoop.Core;

/// <summary>
/// Stable identity for a world object. Static objects are keyed by the level they live in
/// and their authored path inside that level, so two peers that loaded the same build agree
/// on the id without ever negotiating it.
/// </summary>
public static class EntityKey
{
    private const ulong OffsetBasis = 0xcbf29ce484222325UL;
    private const ulong Prime = 0x100000001b3UL;

    /// <summary>FNV-1a, 64 bit, over the given bytes.</summary>
    public static ulong Fnv1a64(ReadOnlySpan<byte> bytes)
    {
        var hash = OffsetBasis;
        foreach (var b in bytes)
        {
            hash ^= b;
            hash *= Prime;
        }
        return hash;
    }

    /// <summary>
    /// Key for a static object: FNV-1a 64 over <c>levelKey + "/" + normalised scene path</c>.
    /// Separators are normalised so a path from a scene graph and a path typed by hand agree.
    /// </summary>
    public static ulong StaticFor(string levelKey, string scenePath)
    {
        if (string.IsNullOrWhiteSpace(levelKey))
            throw new ArgumentException("level key is required", nameof(levelKey));

        var material = levelKey.Trim() + "/" + NormalisePath(scenePath ?? string.Empty);
        return Fnv1a64(Encoding.UTF8.GetBytes(material));
    }

    /// <summary>Forward slashes only, no leading, trailing or duplicated separators.</summary>
    public static string NormalisePath(string path)
    {
        var parts = path.Replace('\\', '/').Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
        return string.Join("/", parts);
    }
}
