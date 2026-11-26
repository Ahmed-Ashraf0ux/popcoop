using System;
using System.Collections.Generic;
using System.Text;
using Alkawa.Engine;
using Alkawa.GameSystems;
using HarmonyLib;

namespace PopCoop.Loader;

/// <summary>
/// Level travel for test/QA (and the base for synced level transitions). The game never calls
/// UnityEngine.SceneManager.LoadScene; real levels are Addressables scenes loaded by the
/// world-streaming stack. This mirrors the continue-save path: build a
/// WorldStreamingStartSettings for the wanted LevelData, publish it on the static GameFlow, then
/// push EGameFlowStateType.Loading (the same calls LoadSaveManager.OnLoading makes). All of this
/// runs on the Unity main thread.
/// </summary>
internal static class LevelTravel
{
    public static string Describe(string filter = "")
    {
        try
        {
            var world = GameManager.Instance?.MainGameWorld;
            if (world == null) return "no MainGameWorld (game not in a world?)";
            var sb = new StringBuilder("world=").Append(world.name)
                .Append(" flow=").Append(GameFlow.ActiveGameFlowState)
                .Append(" levels=");
            var levels = AllLevels(world, out var infos);
            sb.Append(levels.Count);
            var shown = 0;
            for (var i = 0; i < infos.Count && shown < 60; i++)
            {
                var info = infos[i];
                if (!string.IsNullOrEmpty(filter) &&
                    info.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                sb.Append('\n').Append(shown).Append(' ').Append(info);
                shown++;
            }
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return "level describe failed: " + ex.GetType().Name + ": " + ex.Message;
        }
    }

    /// <summary>World streaming can only be driven from the normal in-game flow; pushing a
    /// Loading state on top of a cutscene/loading state hangs the client.</summary>
    public static bool IsWorldBusy()
    {
        try
        {
            return GameFlow.HasActiveState && GameFlow.ActiveGameFlowState != EGameFlowStateType.InGame;
        }
        catch (Exception) { return true; }
    }

    public static string WorldFlow()
    {
        try { return GameFlow.ActiveGameFlowState.ToString(); }
        catch (Exception) { return "?"; }
    }

    public static (bool Ok, string Output) Go(string match)
    {
        try
        {
            if (IsWorldBusy()) return (false, "busy: flow=" + WorldFlow() + " (retry when InGame)");
            var world = GameManager.Instance?.MainGameWorld;
            if (world == null) return (false, "no MainGameWorld");
            var levels = AllLevels(world, out var infos);
            for (var i = 0; i < levels.Count; i++)
            {
                if (infos[i].IndexOf(match, StringComparison.OrdinalIgnoreCase) < 0) continue;
                var info = LoadLevelData(levels[i]);
                Diag.Log("level: goto '" + match + "' -> " + infos[i] + "; pushed Loading");
                return (true, "loading " + info);
            }
            return (false, "no level matching '" + match + "'");
        }
        catch (Exception ex)
        {
            return (false, "level goto failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>Push a world-streaming load for an explicit LevelData (main thread).</summary>
    public static string LoadLevelData(LevelData level, bool remote = false)
    {
        if (!remote) NetSession.NoteLocalLevelLoad(20.0);
        Interactables.BeginSceneTransition(8.0);
        var world = GameManager.Instance.MainGameWorld;
        var settings = new WorldStreamingStartSettings(world);
        settings.StartingLevel = level;
        settings.PerformPlayerTeleport = true;
        GameFlow.WorldStreamingStartSettings = settings;
        GameFlow.PushState(EGameFlowStateType.Loading);
        return LevelInfo(level);
    }

    public static string LevelInfo(LevelData level)
    {
        string scene = "?";
        try { scene = level.SceneRef?.ScenePath ?? "?"; } catch (Exception) { }
        string name = "?";
        try { name = level.name; } catch (Exception) { }
        return name + " | " + scene;
    }

    /// <summary>FNV-1a hash of the scene name; used to sync host level changes over the wire
    /// (interaction action 12).</summary>
    public static ulong SceneHash(string sceneName) =>
        PopCoop.Core.EntityKey.Fnv1a64(System.Text.Encoding.UTF8.GetBytes(sceneName ?? ""));

    /// <summary>Find a LevelData by the scene-name hash and load it (remote level-change sync).</summary>
    public static (bool Ok, string Output) LoadBySceneHash(ulong hash)
    {
        try
        {
            if (IsWorldBusy()) return (false, "busy: flow=" + WorldFlow());
            var world = GameManager.Instance?.MainGameWorld;
            if (world == null) return (false, "no MainGameWorld");
            var levels = AllLevels(world, out var infos);
            for (var i = 0; i < levels.Count; i++)
            {
                string sceneName = "";
                try { sceneName = levels[i].SceneRef?.SceneName ?? ""; } catch (Exception) { }
                if (sceneName.Length > 0 && SceneHash(sceneName) == hash)
                {
                    var info = LoadLevelData(levels[i], remote: true);
                    return (true, "remote level load " + info);
                }
            }
            return (false, "no level for scene hash 0x" + hash.ToString("X16"));
        }
        catch (Exception ex)
        {
            return (false, "remote level load failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static HashSet<string>? _knownSceneNames;

    /// <summary>True when the active scene is a real world level (not a streamed sub-scene or the
    /// bootstrap). World streaming can activate scene objects without a level transition; only
    /// real level names should trigger transition handling.</summary>
    public static bool IsKnownLevelScene(string sceneName)
    {
        if (string.IsNullOrEmpty(sceneName)) return false;
        try
        {
            if (_knownSceneNames == null || _knownSceneNames.Count == 0)
            {
                var world = GameManager.Instance?.MainGameWorld;
                if (world == null) return true; // world not loaded yet: behave conservatively
                var set = new HashSet<string>(StringComparer.Ordinal);
                foreach (var name in AllSceneNames(world)) set.Add(name);
                _knownSceneNames = set;
            }
            return _knownSceneNames.Contains(sceneName);
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static IEnumerable<string> AllSceneNames(WorldData world)
    {
        foreach (var biome in world.Biomes)
        {
            if (biome == null) continue;
            foreach (var area in biome.Areas)
            {
                if (area == null) continue;
                foreach (var level in area.Levels)
                {
                    if (level == null) continue;
                    string name = "";
                    try { name = level.SceneRef?.SceneName ?? ""; } catch (Exception) { }
                    if (name.Length > 0) yield return name;
                }
            }
        }
    }

    private static List<LevelData> AllLevels(WorldData world, out List<string> infos)
    {
        var result = new List<LevelData>();
        infos = new List<string>();
        foreach (var biome in world.Biomes)
        {
            if (biome == null) continue;
            foreach (var area in biome.Areas)
            {
                if (area == null) continue;
                foreach (var level in area.Levels)
                {
                    if (level == null) continue;
                    result.Add(level);
                    string scene = "?";
                    try
                    {
                        scene = level.SceneRef?.ScenePath ?? level.SceneRef?.SceneName ?? "?";
                    }
                    catch (Exception) { }
                    string name = "?";
                    try { name = level.name; } catch (Exception) { }
                    infos.Add(name + " | " + scene + " | " + level.GUID);
                }
            }
        }
        return result;
    }
}





