using System;
using System.IO;
using Alkawa.Gameplay;
using PopCoop.Core;

namespace PopCoop.Loader;

/// <summary>
/// Persists this machine's character progression (inventory counts) across a host-save import.
/// A pull captures the snapshot before staging; the Loader re-applies it on the first stable tick
/// after the imported save loads, so the host owns the story/world save while each player keeps
/// their own character sheet.
/// </summary>
internal static class CharacterSnapshotStore
{
    private static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PopCoop", "character");

    public static string PendingFilePath => Path.Combine(Root, "pending-restore.txt");

    /// <summary>Reads the local player's inventory and writes it as the pending restore.</summary>
    public static (bool Ok, string Detail) Capture()
    {
        try
        {
            var inventory = StorySync.LocalInventoryComponent();
            if (inventory == null) return (false, "no local player inventory");
            var items = inventory.GetStateInfo()?.m_inventory;
            if (items == null) return (false, "inventory state unavailable");

            var snapshot = new CharacterSnapshot();
            foreach (var pair in items)
            {
                var item = pair.Value;
                if (item == null || item.m_itemAmount <= 0) continue;
                snapshot.Set((int)pair.Key, item.m_itemAmount);
            }

            Directory.CreateDirectory(Root);
            File.WriteAllText(PendingFilePath, snapshot.Encode());
            Diag.Log($"character snapshot: captured {snapshot.Count} item(s) to {PendingFilePath}");
            return (true, $"captured {snapshot.Count} item(s)");
        }
        catch (Exception ex)
        {
            var detail = "capture failed: " + ex.GetType().Name + ": " + ex.Message;
            Diag.Log("character snapshot: " + detail);
            return (false, detail);
        }
    }

    /// <summary>
    /// Applies the pending snapshot once the local player exists. Keeps the marker while the
    /// player is not ready (main menu, loading) so a later stable tick retries.
    /// </summary>
    public static bool TryApplyPending()
    {
        try
        {
            if (!File.Exists(PendingFilePath)) return false;

            var text = File.ReadAllText(PendingFilePath);
            if (!CharacterSnapshot.TryDecode(text, out var snapshot, out var error))
            {
                Diag.Log("character snapshot: rejected: " + error);
                TryDelete();
                return false;
            }

            var inventory = StorySync.LocalInventoryComponent();
            if (inventory == null) return false;

            var applied = 0;
            foreach (var pair in snapshot.Items)
            {
                var type = (EItemType)pair.Key;
                var current = 0;
                try { current = inventory.GetItemAmount(type); }
                catch (Exception) { }
                if (pair.Value <= current) continue;
                inventory.SetItemAmount(type, pair.Value);
                applied++;
            }

            TryDelete();
            Diag.Log($"character snapshot: restored {applied} item(s) after the save import");
            return true;
        }
        catch (Exception ex)
        {
            Diag.Log("character snapshot: apply failed: " + ex.GetType().Name + ": " + ex.Message);
            return false;
        }
    }

    private static void TryDelete()
    {
        try { File.Delete(PendingFilePath); } catch (Exception) { }
    }
}
