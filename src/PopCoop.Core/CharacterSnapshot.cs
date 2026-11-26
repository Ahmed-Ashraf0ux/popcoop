using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace PopCoop.Core;

/// <summary>
/// One machine's character progression (inventory item counts), kept separately from the
/// host-authoritative story/world save. A player's character sheet survives a host-save import:
/// the pull captures this snapshot first and the Loader re-applies it once the world is ready.
///
/// Text format (UTF-8, one entry per line, blank lines ignored):
/// <code>
/// item=&lt;int id&gt;:&lt;int count&gt;
/// </code>
/// Unknown lines are ignored so the format can grow.
/// </summary>
public sealed class CharacterSnapshot
{
    /// <summary>Item id to owned count. Only positive counts are stored.</summary>
    public Dictionary<int, int> Items { get; } = new Dictionary<int, int>();

    public void Set(int itemId, int count)
    {
        if (count <= 0) Items.Remove(itemId);
        else Items[itemId] = count;
    }

    public int Count => Items.Count;

    public string Encode()
    {
        var ids = new List<int>(Items.Keys);
        ids.Sort();
        var sb = new StringBuilder();
        foreach (var id in ids)
        {
            sb.Append("item=")
              .Append(id.ToString(CultureInfo.InvariantCulture))
              .Append(':')
              .Append(Items[id].ToString(CultureInfo.InvariantCulture))
              .Append('\n');
        }
        return sb.ToString();
    }

    public static bool TryDecode(string? text, out CharacterSnapshot snapshot, out string error)
    {
        snapshot = new CharacterSnapshot();
        error = "";
        if (string.IsNullOrWhiteSpace(text)) return true;

        var lines = text!.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) continue;
            if (!line.StartsWith("item=", StringComparison.Ordinal)) continue;

            var body = line.Substring(5);
            var colon = body.IndexOf(':');
            if (colon <= 0 || colon == body.Length - 1)
            {
                error = "malformed item line " + (i + 1) + ": " + line;
                return false;
            }

            if (!int.TryParse(body.Substring(0, colon), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ||
                !int.TryParse(body.Substring(colon + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count))
            {
                error = "non-numeric item line " + (i + 1) + ": " + line;
                return false;
            }

            if (id < 0)
            {
                error = "negative item id on line " + (i + 1);
                return false;
            }

            snapshot.Set(id, count);
        }

        return true;
    }
}
