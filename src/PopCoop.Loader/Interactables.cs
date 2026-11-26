using System;
using System.Collections.Generic;
using System.Text;
using Alkawa.Core;
using Alkawa.Gameplay;
using Alkawa.Gameplay.Controller;
using Il2CppInterop.Runtime;
using PopCoop.Core;
using PopCoop.Net;
using UnityEngine;

namespace PopCoop.Loader;

/// <summary>
/// World interactables (InteractiveElement = lever/chest/pickup/gate) and their network apply
/// path. Entity identity is the level key plus the object's scene path (FNV-1a 64), so both peers
/// agree without negotiating. Local triggers are detected with a Harmony postfix on
/// <c>InteractiveElementLogicBase.TriggerLogic</c> (the game's single funnel for every IE logic),
/// sent as a type-6 interaction packet and replayed on the peer by calling the same logic's
/// TriggerLogic.
/// </summary>
internal static class Interactables
{
    internal sealed class Entry
    {
        public ulong Key;
        public string Path = "";
        public string ClassName = "";
        public InteractiveElementBaseComponent? Component;
        public List<string> LogicTypes = new();
        public List<InteractiveElementLogicBase> Logics = new();
        public Vector3 Position;
        public string State = "?";
    }

    /// <summary>Set while a remote interaction is being applied, so the local trigger hook does
    /// not echo it back to the peer.</summary>
    public static bool RemoteApplying;

    /// <summary>Interaction action that asks the peer to replay a conversation or cutscene logic.
    /// The key is the interactive element and the value is the logic index.</summary>
    public const byte ConversationTriggerAction = 24;

    /// <summary>While a level transition is in flight, remote interaction/state packets are
    /// dropped: touching objects that are being unloaded crashes the client.</summary>
    private static DateTime _sceneGraceUntil;

    public static void BeginSceneTransition(double seconds = 6.0)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        // Never shorten a window that is already open: a 3 s scan-detected change must not cut
        // down the watchdog's 12 s transition settle.
        if (until > _sceneGraceUntil) _sceneGraceUntil = until;
        Diag.Log($"interact: scene transition grace {seconds:F0}s");
    }

    /// <summary>The Tick watchdog sees a real level change before any scan. Record it so the first
    /// later Scan does not mistake the new scene for a fresh transition and start another grace
    /// (which used to block a portal press right after a load).</summary>
    public static void NoteLevelChanged(string sceneName)
    {
        _level = sceneName ?? "";
        ByKey.Clear();
        Ordered.Clear();
        _gpeScene = "";
    }

    public static bool InSceneTransition => DateTime.UtcNow < _sceneGraceUntil;

    public static int LastAppliedCount { get; private set; }
    public static ulong LastAppliedKey { get; private set; }
    public static byte LastAppliedAction { get; private set; }
    public static int LastAppliedValue { get; private set; }

    /// <summary>Direct GameplayElement (door/mechanism) activations applied from the peer.</summary>
    public static int GpeAppliedCount { get; private set; }
    public static ulong LastGpeAppliedKey { get; private set; }
    public static bool LastGpeAppliedActive { get; private set; }

    /// <summary>Late-join world-state entries we sent / applied.</summary>
    public static int StateReplaySent { get; private set; }
    public static int StateReplayApplied { get; private set; }
    public static int LevelChangesApplied { get; private set; }
    public static int LevelChangesRequested { get; private set; }
    public static int PortalLoadsApplied { get; private set; }

    public static string AppliedSummary =>
        $"applied={LastAppliedCount} lastKey=0x{LastAppliedKey:X16} action={LastAppliedAction} value={LastAppliedValue} " +
        $"gpeApplied={GpeAppliedCount} lastGpeKey=0x{LastGpeAppliedKey:X16} lastGpeActive={LastGpeAppliedActive} " +
        $"stateReplaySent={StateReplaySent} stateReplayApplied={StateReplayApplied} levelChangesApplied={LevelChangesApplied} levelChangesRequested={LevelChangesRequested} portalLoads={PortalLoadsApplied}";
    private static readonly Dictionary<ulong, Entry> ByKey = new();
    private static readonly Dictionary<ulong, DateTime> SuppressUntil = new();
    private static readonly Dictionary<ulong, DateTime> AppliedAt = new();
    private static readonly Dictionary<ulong, DateTime> LastSent = new();
    private static readonly List<Entry> Ordered = new();
    private static readonly Dictionary<ulong, int> _gpeLastState = new();
    private static string _gpeScene = "";
    private static int _gpePollTick;
    private static DateTime _suppressGpeDiffUntil;
    private static DateTime _lastPortalSkipLog;
    private static readonly HashSet<IntPtr> _gpeDebugLogged = new();
    private static bool GpeDebug => Environment.GetEnvironmentVariable("POPCOOP_GPE_DEBUG") == "1";
    private static string _level = "";

    public static string Describe()
    {
        Scan();
        var sb = new StringBuilder("level=").Append(_level).Append(" interactables=").Append(Ordered.Count);
        for (var i = 0; i < Ordered.Count; i++)
        {
            var e = Ordered[i];
            sb.Append('\n').Append(i).Append(" key=0x").Append(e.Key.ToString("X16"))
              .Append(" class=").Append(e.ClassName)
              .Append(" pos=").Append(e.Position.x.ToString("F1")).Append(',').Append(e.Position.y.ToString("F1"))
              .Append(" state=").Append(e.State)
              .Append(" logics=").Append(string.Join(",", e.LogicTypes))
              .Append(" '").Append(e.Path).Append('\'');
        }
        return sb.ToString();
    }

    public static void Scan(bool force = false)
    {
        var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        if (!force && scene == _level && Ordered.Count > 0) return;
        if (!string.IsNullOrEmpty(_level) && scene != _level) BeginSceneTransition(3.0);
        _level = scene;
        ByKey.Clear();
        Ordered.Clear();
        try
        {
            var found = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<InteractiveElementBaseComponent>());
            foreach (var o in found)
            {
                var component = o.Cast<InteractiveElementBaseComponent>();
                var go = ((UnityEngine.MonoBehaviour)component).gameObject;
                if (go == null) continue;
                var entry = new Entry
                {
                    Path = ScenePath(go),
                    ClassName = component.GetType().Name,
                    Component = component,
                    Position = go.transform.position,
                };
                entry.Key = EntityKey.StaticFor(scene, entry.Path);
                try { entry.State = component.CurrentState.ToString(); }
                catch (Exception ex) { entry.State = "<" + ex.GetType().Name + ">"; }
                if (ByKey.ContainsKey(entry.Key)) continue;
                CollectLogics(component, entry);
                ByKey[entry.Key] = entry;
                Ordered.Add(entry);
            }
            Diag.Log($"interactables: scanned {Ordered.Count} in {scene}");
        }
        catch (Exception ex)
        {
            Diag.Log("interactables: scan failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static void CollectLogics(InteractiveElementBaseComponent component, Entry entry)
    {
        try
        {
            var action = component.m_IEActionSubComponent;
            var logics = action?.m_IELogics;
            if (logics == null) return;
            for (var i = 0; i < logics.Count; i++)
            {
                var logic = logics[i];
                if (logic == null) continue;
                entry.Logics.Add(logic);
                entry.LogicTypes.Add(CloneDrive.RuntimeClassName(logic));
            }
        }
        catch (Exception ex)
        {
            entry.LogicTypes.Add("<logics:" + ex.GetType().Name + ">");
        }
    }

    /// <summary>Trigger one of the scanned interactables locally (bridge/test path). Goes through
    /// the normal TriggerLogic funnel, so the local trigger hook sends it to the peer.</summary>
    public static (bool Ok, string Output) TriggerAt(int index, int logicIndex)
    {
        Scan();
        if (index < 0 || index >= Ordered.Count) return (false, "index out of range: " + index);
        var entry = Ordered[index];
        if (entry.Logics.Count == 0) return (false, "no logics on " + entry.Path);
        if (logicIndex < 0 || logicIndex >= entry.Logics.Count) logicIndex = 0;
        try
        {
            entry.Logics[logicIndex].TriggerLogic(null!);
            return (true, $"triggered {entry.Path} logic[{logicIndex}]={entry.LogicTypes[logicIndex]} key=0x{entry.Key:X16}");
        }
        catch (Exception ex)
        {
            return (false, "trigger failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>Trigger a scanned interactable by entity key through the game's player-input
    /// simulation path (bridge/test entry point; the local hook forwards it to the peer).</summary>
    public static (bool Ok, string Output) CompleteByKey(ulong key)
    {
        Scan();
        if (!ByKey.TryGetValue(key, out var entry))
        {
            Scan(force: true);
            if (!ByKey.TryGetValue(key, out entry)) return (false, "no interactable with key 0x" + key.ToString("X16"));
        }
        try
        {
            var okCount = 0;
            foreach (var logic in entry.Logics)
            {
                try { logic.JumpToComplete(); okCount++; }
                catch (Exception ex) { Diag.Log("interact: local JumpToComplete failed: " + ex.GetType().Name + ": " + ex.Message); }
            }
            var sent = NetSession.SendInteraction(key, 13, 0);
            Diag.Log($"interact: complete {entry.Path} logics={okCount} key=0x{key:X16} sent={sent}");
            return (true, "completed " + okCount + " logic(s) key=0x" + key.ToString("X16") + " sent=" + sent);
        }
        catch (Exception ex)
        {
            return (false, "complete by key failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    public static (bool Ok, string Output) TriggerByKey(ulong key)
    {
        Scan();
        if (!ByKey.TryGetValue(key, out var entry))
        {
            Scan(force: true);
            if (!ByKey.TryGetValue(key, out entry)) return (false, "no interactable with key 0x" + key.ToString("X16"));
        }
        try
        {
            entry.Component!.SimulatePlayerInteraction(
                EInteractiveElementInteractionType.InputPressed,
                EPlayerInteractInput.Interact);
            return (true, $"simulated input on 0x{key:X16} '{entry.Path}' logics={string.Join(",", entry.LogicTypes)}");
        }
        catch (Exception ex)
        {
            return (false, "trigger by key failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>Test entry point: call the first logic's TriggerLogic directly with the local player
    /// as instigator (what the game does once its own input/trigger checks have passed). The local
    /// detection hook forwards it; the peer applies it through the game's player-input path.</summary>
    public static (bool Ok, string Output) TriggerLogicByKey(ulong key)
    {
        Scan();
        if (!ByKey.TryGetValue(key, out var entry))
        {
            Scan(force: true);
            if (!ByKey.TryGetValue(key, out entry)) return (false, "no interactable with key 0x" + key.ToString("X16"));
        }
        if (entry.Logics.Count == 0) return (false, "no logics on 0x" + key.ToString("X16"));
        UnityEngine.GameObject? instigator = null;
        var players = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<Alkawa.Gameplay.Player.Components.PlayerComponent>());
        foreach (var p in players)
        {
            var component = p.Cast<Alkawa.Gameplay.Player.Components.PlayerComponent>();
            var go = ((UnityEngine.MonoBehaviour)component).gameObject;
            if (go != null && !go.name.StartsWith("PopCoop Player")) { instigator = go; break; }
        }
        try
        {
            entry.Logics[0].TriggerLogic(instigator!);
            return (true, $"key=0x{key:X16} TriggerLogic on '{entry.Path}' logic={entry.LogicTypes[0]} instigator={(instigator != null ? instigator.name : "null")}");
        }
        catch (Exception ex)
        {
            return (false, "trigger logic by key failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>Test entry point: invoke the first logic's TriggerLogic with the cloned remote
    /// player GameObject as instigator, exercising the <see cref="InteractionHook"/> clone filter.</summary>
    public static (bool Ok, string Output) TriggerCloneByKey(ulong key)
    {
        Scan();
        if (!ByKey.TryGetValue(key, out var entry))
        {
            Scan(force: true);
            if (!ByKey.TryGetValue(key, out entry)) return (false, "no interactable with key 0x" + key.ToString("X16"));
        }
        if (entry.Logics.Count == 0) return (false, "no logics on 0x" + key.ToString("X16"));
        var clone = CommandRouter.FindClone();
        if (clone == null) return (false, "no clone body in scene");
        try
        {
            entry.Logics[0].TriggerLogic(clone);
            return (true, $"key=0x{key:X16} TriggerLogic(clone) on '{entry.Path}' logic={entry.LogicTypes[0]} instigator={clone.name}");
        }
        catch (Exception ex)
        {
            return (false, "trigger clone by key failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>Set or clear the scene-transition settle window explicitly (for testing deferred drain).</summary>
    public static (bool Ok, string Output) SettleWindow(double seconds)
    {
        _sceneGraceUntil = seconds <= 0 ? DateTime.MinValue : DateTime.UtcNow.AddSeconds(seconds);
        return (true, $"settle window {seconds:F1}s (inTransition={InSceneTransition})");
    }

    /// <summary>Apply an interaction packet received from the peer.</summary>
    public static bool ApplyRemote(InteractionState state)
    {
        // Client-initiated WorldPortal request: the host loads the destination level and its level
        // broadcast (action 12) brings the client along.
        if (state.Action == 16)
        {
            if (!NetSession.IsHost) return false;
            var portalLoaded = LevelTravel.LoadBySceneHash(state.Key);
            if (portalLoaded.Ok)
            {
                PortalLoadsApplied++;
                Diag.Log("portal sync: host loaded requested destination: " + portalLoaded.Output);
                return true;
            }
            Diag.Log("portal sync: host load failed: " + portalLoaded.Output);
            return false;
        }

        // Level-change notifications must not be dropped by the scene-transition grace window:
        // they are the packets that start the next transition.
        // 12 = host broadcast, 14 = client request to the host.
        if (state.Action == 12 || state.Action == 14)
        {
            if (state.Action == 14 && !NetSession.IsHost)
            {
                Diag.Log("level sync: ignoring client level request on a non-host");
                return false;
            }
            if (NetSession.LocalLevelChangePending)
            {
                Diag.Log("level sync: host notification ignored while local level change is pending");
                return true;
            }
            var current = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            if (current.Length > 0 && LevelTravel.SceneHash(current) == state.Key)
            {
                Diag.Log($"level sync: already in {current}, notification ignored");
                return true;
            }
            var loaded = LevelTravel.LoadBySceneHash(state.Key);
            if (loaded.Ok)
            {
                if (state.Action == 12) NetSession.SuppressLevelNotify(30.0);
                if (state.Action == 14) LevelChangesRequested++;
                else LevelChangesApplied++;
                Diag.Log("level sync: applied " + (state.Action == 14 ? "client request" : "host level change") + ": " + loaded.Output);
                return true;
            }
            Diag.Log("level sync: " + loaded.Output);
            return false;
        }

        if (InSceneTransition)
        {
            Diag.Log($"interact: dropped during scene transition action={state.Action} key=0x{state.Key:X16}");
            return false;
        }

        // Remote player death/respawn visibility: hide or show the cloned body. Display only.
        if (state.Action == 18 || state.Action == 19)
        {
            var ok = NetSession.SetCloneVisible(state.Action == 19);
            Diag.Log("player state: remote " + (state.Action == 19 ? "alive" : "dead") + " applied=" + ok);
            return ok;
        }

        // Direct GameplayElement activation/deactivation (doors, mechanisms) is not an IE.
        if (state.Action == 11) return ApplyGpeState(state.Key, state.Value);

        // Chest/pickup state sync and client completion requests.
        if (state.Action == 15)
        {
            if (!NetSession.IsHost) return false;
            Scan();
            if (!ByKey.TryGetValue(state.Key, out var requestEntry) || requestEntry.Logics.Count == 0)
            {
                Diag.Log($"interact: chest request for unknown key=0x{state.Key:X16}");
                return false;
            }
            RemoteApplying = true;
            try
            {
                var instigator = LocalPlayerObject();
                foreach (var logic in requestEntry.Logics)
                {
                    try { logic.TriggerLogic(instigator!); }
                    catch (Exception ex) { Diag.Log("interact: chest request trigger failed: " + ex.GetType().Name + ": " + ex.Message); }
                }
                var complete = false;
                foreach (var logic in requestEntry.Logics)
                {
                    try { if (logic.IsComplete()) { complete = true; break; } }
                    catch (Exception) { }
                }
                if (complete)
                {
                    // Broadcast the authoritative open state; the client applies it without loot.
                    NetSession.SendInteraction(state.Key, 13, 0);
                    AppliedAt[state.Key] = DateTime.UtcNow;
                    LastAppliedCount++;
                    LastAppliedKey = state.Key;
                    LastAppliedAction = state.Action;
                    Diag.Log($"interact: host completed requested chest key=0x{state.Key:X16}, state sent");
                }
                else
                {
                    Diag.Log($"interact: host chest request key=0x{state.Key:X16} not completable yet (puzzle/state)");
                }
                return true;
            }
            finally
            {
                RemoteApplying = false;
            }
        }

        // Force-complete an IE logic (chest/pickup open state; test/QA path and late sync).
        if (state.Action == 13)
        {
            Scan();
            if (!ByKey.TryGetValue(state.Key, out var completeEntry) || completeEntry.Logics.Count == 0)
            {
                Diag.Log($"interact: complete for unknown key=0x{state.Key:X16}");
                return false;
            }
            RemoteApplying = true;
            try
            {
                var chestLike = false;
                foreach (var type in completeEntry.LogicTypes) { if (IsChestLike(type)) { chestLike = true; break; } }
                if (chestLike && completeEntry.Component != null)
                {
                    // State-only: do not run chest logic (it would grant loot locally).
                    completeEntry.Component.InitFromSave(3); // EInteractiveElementState.Completed
                    Diag.Log($"interact: state-only chest completion key=0x{state.Key:X16}");
                }
                else
                {
                    foreach (var logic in completeEntry.Logics)
                    {
                        try { logic.JumpToComplete(); }
                        catch (Exception ex) { Diag.Log("interact: JumpToComplete failed: " + ex.GetType().Name + ": " + ex.Message); }
                    }
                }
                AppliedAt[state.Key] = DateTime.UtcNow;
                LastAppliedCount++;
                LastAppliedKey = state.Key;
                LastAppliedAction = state.Action;
                LastAppliedValue = state.Value;
                Diag.Log($"interact: completed key=0x{state.Key:X16}");
                return true;
            }
            finally
            {
                RemoteApplying = false;
            }
        }

        Scan();
        if (!ByKey.TryGetValue(state.Key, out var entry))
        {
            Diag.Log($"interact: no local object for key=0x{state.Key:X16} action={state.Action} value={state.Value}");
            return false;
        }

        var now = DateTime.UtcNow;
        if (AppliedAt.TryGetValue(state.Key, out var applied) && (now - applied).TotalSeconds < 10)
        {
            Diag.Log($"interact: duplicate ignored key=0x{state.Key:X16}");
            return false;
        }

        var component = entry.Component;
        if (component == null || ((UnityEngine.MonoBehaviour)component).gameObject == null)
        {
            Scan(force: true);
            if (!ByKey.TryGetValue(state.Key, out entry) || entry.Component == null) return false;
            component = entry.Component;
        }

        SuppressUntil[state.Key] = DateTime.UtcNow.AddSeconds(2);
        RemoteApplying = true;
        try
        {
            switch (state.Action)
            {
                case 1:
                {
                    if (entry.Logics.Count == 0) return false;
                    var index = Mathf.Clamp(state.Value, 0, entry.Logics.Count - 1);
                    var instigator = LocalPlayerObject();
                    entry.Logics[index].TriggerLogic(instigator!);
                    AppliedAt[state.Key] = now;
                    LastAppliedCount++;
                    LastAppliedKey = state.Key;
                    LastAppliedAction = state.Action;
                    LastAppliedValue = state.Value;
                    Diag.Log($"interact: applied key=0x{state.Key:X16} logic[{index}]={entry.LogicTypes[index]} instigator={(instigator != null ? instigator.name : "null")}");
                    return true;
                }
                case 2:
                {
                    component.TriggerAllInteractiveElements();
                    AppliedAt[state.Key] = now;
                    LastAppliedCount++;
                    LastAppliedKey = state.Key;
                    LastAppliedAction = state.Action;
                    LastAppliedValue = state.Value;
                    Diag.Log($"interact: applied key=0x{state.Key:X16} via TriggerAllInteractiveElements");
                    return true;
                }
                case 10:
                {
                    // Late-join replay of the serialized IE state (CanInteract/Interacted/...).
                    component.InitFromSave(state.Value);
                    AppliedAt[state.Key] = now;
                    StateReplayApplied++;
                    LastAppliedCount++;
                    LastAppliedKey = state.Key;
                    LastAppliedAction = state.Action;
                    LastAppliedValue = state.Value;
                    Diag.Log($"interact: state replay key=0x{state.Key:X16} state={state.Value}");
                    return true;
                }
                default:
                    Diag.Log($"interact: unknown action {state.Action} for key=0x{state.Key:X16}");
                    return false;
            }
        }
        catch (Exception ex)
        {
            Diag.Log($"interact: apply failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
        finally
        {
            RemoteApplying = false;
        }
    }

    /// <summary>
    /// Replays a conversation or cutscene logic on this peer. Runs from the network-only queue,
    /// so it can apply while the game is in a conversation/cutscene flow; a scene transition still
    /// drops it. A conversation that is already active is left alone (both peers triggered the
    /// same volume), and a completed one-shot cutscene is not replayed.
    /// </summary>
    public static bool ApplyConversationTrigger(ulong key, int logicIndex)
    {
        if (InSceneTransition)
        {
            Diag.Log($"interact: playback dropped during scene transition key=0x{key:X16}");
            return false;
        }

        try
        {
            var cm = Singleton<ConversationManager>.Instance;
            if (cm != null && cm.IsConversationActive)
            {
                Diag.Log($"interact: playback skipped, a conversation is already active key=0x{key:X16}");
                return false;
            }

            Scan();
            if (!ByKey.TryGetValue(key, out var entry) || entry.Logics.Count == 0)
            {
                Diag.Log($"interact: playback for unknown key=0x{key:X16}");
                return false;
            }

            var index = Mathf.Clamp(logicIndex, 0, entry.Logics.Count - 1);
            var classname = index < entry.LogicTypes.Count ? entry.LogicTypes[index] : "";
            if (!IsConversationOrCutscene(classname))
            {
                Diag.Log($"interact: playback refused for non-playback logic {classname} key=0x{key:X16}");
                return false;
            }

            if (AppliedAt.TryGetValue(key, out var applied) && (DateTime.UtcNow - applied).TotalSeconds < 10)
            {
                Diag.Log($"interact: playback duplicate ignored key=0x{key:X16}");
                return false;
            }

            try
            {
                if (entry.Logics[index].IsComplete())
                {
                    Diag.Log($"interact: playback skipped, logic already complete {classname} key=0x{key:X16}");
                    return false;
                }
            }
            catch (Exception) { }

            if (IsConversationChoice(classname)) ConversationChoiceSync.SetContext(key);

            RemoteApplying = true;
            try
            {
                var instigator = LocalPlayerObject();
                entry.Logics[index].TriggerLogic(instigator!);
            }
            finally
            {
                RemoteApplying = false;
            }

            AppliedAt[key] = DateTime.UtcNow;
            LastAppliedCount++;
            LastAppliedKey = key;
            LastAppliedAction = ConversationTriggerAction;
            LastAppliedValue = index;
            Diag.Log($"interact: replayed shared playback {classname} key=0x{key:X16} logic[{index}]");
            return true;
        }
        catch (Exception ex)
        {
            Diag.Log("interact: playback failed: " + ex.GetType().Name + ": " + ex.Message);
            return false;
        }
    }

    /// <summary>Called from the TriggerLogic postfix when the game triggers an interaction
    /// locally. Maps the logic back to its owning component's key and sends it.</summary>
    public static void OnLocalTrigger(InteractiveElementLogicBase logic)
    {
        if (!NetSession.InteractionSync || RemoteApplying || InSceneTransition) return;
        try
        {
            Scan();
            foreach (var entry in Ordered)
            {
                for (var i = 0; i < entry.Logics.Count; i++)
                {
                    if (entry.Logics[i].Pointer != logic.Pointer) continue;
                    var now = DateTime.UtcNow;
                    if (SuppressUntil.TryGetValue(entry.Key, out var until) && now < until) return;
                    if (LastSent.TryGetValue(entry.Key, out var last) && (now - last).TotalMilliseconds < 400) return;
                    LastSent[entry.Key] = now;
                    var classname = entry.LogicTypes[i];
                    if (IsConversationOrCutscene(classname))
                    {
                        // Dialogue and cutscene playback is shared: the peer replays the same
                        // interactive-element logic with its own local characters and camera.
                        // State-changing conversation actions are idempotent, and the resulting
                        // story flags/quest stages travel on the separate story effect channel.
                        if (IsConversationChoice(classname)) ConversationChoiceSync.SetContext(entry.Key);
                        AppliedAt[entry.Key] = now;
                        var sentPlayback = NetSession.SendInteraction(entry.Key, ConversationTriggerAction, i);
                        Diag.Log($"interact: shared playback {classname} key=0x{entry.Key:X16} logic[{i}] sent={sentPlayback}");
                        return;
                    }
                    if (IsSystemLogic(classname))
                    {
                        Diag.Log($"interact: skip system logic {classname} key=0x{entry.Key:X16} (each client simulates it locally)");
                        return;
                    }
                    _suppressGpeDiffUntil = DateTime.UtcNow.AddSeconds(1.5);
                    if (IsChestLike(classname))
                    {
                        // Loot authority: the host's chest opening is authoritative. Send the
                        // resulting open state (action 13) instead of re-running TriggerLogic on
                        // the peer, which would roll a second loot table there.
                        var stateSent = NetSession.SendInteraction(entry.Key, 13, 0);
                        Diag.Log($"interact: local chest {entry.Path} key=0x{entry.Key:X16} state sent={stateSent}");
                        return;
                    }
                    var sent = NetSession.SendInteraction(entry.Key, 1, i);
                    Diag.Log($"interact: local trigger {entry.Path} logic[{i}]={entry.LogicTypes[i]} key=0x{entry.Key:X16} sent={sent}");
                    return;
                }
            }
            Diag.Log("interact: local trigger for uncontracted logic " + SafeTypeName(logic));
        }
        catch (Exception ex)
        {
            Diag.Log("interact: local trigger mapping failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>System/flow interactions (checkpoint saves, portal spawns, conversations,
    /// notifications) run on each client by itself; replaying them on the peer risks re-entrancy
    /// and save/cutscene side effects, so only player-action interactions are forwarded.</summary>
    private static UnityEngine.GameObject? LocalPlayerObject()
    {
        try
        {
            var players = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<Alkawa.Gameplay.Player.Components.PlayerComponent>());
            foreach (var p in players)
            {
                var component = p.Cast<Alkawa.Gameplay.Player.Components.PlayerComponent>();
                var go = ((UnityEngine.MonoBehaviour)component).gameObject;
                if (go != null && !go.name.StartsWith("PopCoop Player")) return go;
            }
        }
        catch (Exception)
        {
            // no local player in this scene
        }
        return null;
    }

    /// <summary>Chest/pickup-like logics whose local execution would roll loot; the host is the
    /// authority for these (the client requests and applies the host's state).</summary>
    public static bool IsChestLike(string className)
    {
        if (string.IsNullOrEmpty(className)) return false;
        return className.Contains("Chest", StringComparison.OrdinalIgnoreCase) ||
               className.Contains("CollectibleItem", StringComparison.OrdinalIgnoreCase) ||
               className.Contains("InventoryItem", StringComparison.OrdinalIgnoreCase) ||
               className.Contains("Loot", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Client side: ask the host to execute a chest/pickup logic (loot authority).</summary>
    public static bool RequestChestCompletion(InteractiveElementLogicBase logic)
    {
        if (RemoteApplying) return false;
        try
        {
            Scan();
            foreach (var entry in Ordered)
            {
                for (var i = 0; i < entry.Logics.Count; i++)
                {
                    if (entry.Logics[i].Pointer != logic.Pointer) continue;
                    if (!IsChestLike(entry.LogicTypes[i])) continue;
                    var sent = NetSession.SendInteraction(entry.Key, 15, 0);
                    Diag.Log($"interact: chest request {entry.Path} key=0x{entry.Key:X16} sent={sent}");
                    return sent;
                }
            }
            Diag.Log("interact: chest request for uncontracted logic " + SafeTypeName(logic));
        }
        catch (Exception ex)
        {
            Diag.Log("interact: chest request failed: " + ex.GetType().Name + ": " + ex.Message);
        }
        return false;
    }

    /// <summary>Sync-aware WorldPortal handling. When connected, a portal activation is routed
    /// through the host and both sides load the destination level with the safe LevelTravel path
    /// instead of the game-native portal transition (which hangs with a peer connected). The host
    /// resolves/loads directly; a client sends interaction action 16 and waits for the host's level
    /// broadcast. Returns false when the logic is not a connected WorldPortal (caller falls back to
    /// the normal game path).</summary>
    public static bool TrySyncWorldPortal(InteractiveElementLogicBase logic)
    {
        if (Plugin.NativePortal) return false;
        if (!NetSession.InteractionSync || !NetSession.HasPeer || RemoteApplying) return false;

        // Identify the logic by type before touching the scene: mapping logic -> component needs a
        // full Scan()/FindObjectsOfType, which must not run while the world streams. Most logics
        // fired during a level load are not portals, and this returns without a scan for them.
        if (!CloneDrive.RuntimeClassName(logic).Contains("WorldPortal", StringComparison.OrdinalIgnoreCase))
            return false;

        if (InSceneTransition)
        {
            // A portal pressed while the world is still streaming: do not resolve it and do not
            // let the game's native transition run uncontrolled. The player can press again after
            // the settle window.
            if ((DateTime.UtcNow - _lastPortalSkipLog).TotalSeconds > 2)
            {
                _lastPortalSkipLog = DateTime.UtcNow;
                Diag.Log("portal sync: WorldPortal during scene transition, blocked");
            }
            return true;
        }
        try
        {
            Scan();
            foreach (var entry in Ordered)
            {
                Entry? hit = null;
                for (var i = 0; i < entry.Logics.Count; i++)
                {
                    if (entry.Logics[i].Pointer != logic.Pointer) continue;
                    if (!entry.LogicTypes[i].Contains("WorldPortal", StringComparison.OrdinalIgnoreCase))
                        return false;
                    hit = entry;
                    break;
                }
                if (hit == null || hit.Component == null) continue;
                var go = ((UnityEngine.MonoBehaviour)hit.Component).gameObject;
                if (go == null) return false;
                Alkawa.Engine.PortalComponent? portal = null;
                try
                {
                    var comp = go.GetComponent(Il2CppType.Of<Alkawa.Engine.PortalComponent>());
                    if (comp != null) portal = comp.Cast<Alkawa.Engine.PortalComponent>();
                    if (portal == null)
                    {
                        var comps = go.GetComponentsInChildren(Il2CppType.Of<Alkawa.Engine.PortalComponent>(), true);
                        if (comps != null && comps.Length > 0) portal = comps[0].Cast<Alkawa.Engine.PortalComponent>();
                    }
                }
                catch (Exception ex)
                {
                    Diag.Log("portal sync: PortalComponent lookup failed: " + ex.GetType().Name + ": " + ex.Message);
                }
                if (portal == null) return false;
                var level = portal.LinkedLevelData;
                if (level == null) return false;
                string sceneName;
                try { sceneName = level.SceneRef?.SceneName ?? ""; }
                catch (Exception) { return false; }
                if (sceneName.Length == 0) return false;
                var hash = LevelTravel.SceneHash(sceneName);
                if (NetSession.IsHost)
                {
                    var loaded = LevelTravel.LoadBySceneHash(hash);
                    Diag.Log($"portal sync: host portal {hit.Path} -> {sceneName} ({loaded.Ok})");
                    return loaded.Ok;
                }
                var sent = NetSession.SendInteraction(hash, 16, 0);
                Diag.Log($"portal sync: client portal {hit.Path} -> {sceneName}, request sent={sent}");
                return true;
            }
        }
        catch (Exception ex)
        {
            Diag.Log("portal sync: failed: " + ex.GetType().Name + ": " + ex.Message);
        }
        return false;
    }

    /// <summary>Conversation and cutscene logics whose playback is shared between peers.</summary>
    public static bool IsConversationOrCutscene(string className)
    {
        if (string.IsNullOrEmpty(className)) return false;
        return className.Contains("Conversation", StringComparison.OrdinalIgnoreCase) ||
               className.Contains("Cutscene", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A conversation logic that opens the option selector; its picked index is synced.</summary>
    public static bool IsConversationChoice(string className) =>
        !string.IsNullOrEmpty(className) &&
        className.Contains("ConversationChoice", StringComparison.OrdinalIgnoreCase);

    private static bool IsSystemLogic(string className)
    {
        if (string.IsNullOrEmpty(className)) return false;
        return className.Contains("Checkpoint", StringComparison.OrdinalIgnoreCase) ||
               className.Contains("Conversation", StringComparison.OrdinalIgnoreCase) ||
               className.Contains("Notification", StringComparison.OrdinalIgnoreCase) ||
               className.Contains("Spawn", StringComparison.OrdinalIgnoreCase) ||
               className.Contains("Portal", StringComparison.OrdinalIgnoreCase) ||
               className.Contains("Trigger", StringComparison.OrdinalIgnoreCase) ||
               className.Contains("Teleport", StringComparison.OrdinalIgnoreCase) ||
               className.Contains("Save", StringComparison.OrdinalIgnoreCase) ||
               className.Contains("DiscoverMinimap", StringComparison.OrdinalIgnoreCase) ||
               className.Contains("StartQuest", StringComparison.OrdinalIgnoreCase) ||
               className.Contains("Cutscene", StringComparison.OrdinalIgnoreCase) ||
               className.Contains("PrepareVideo", StringComparison.OrdinalIgnoreCase);
    }

    private static string SafeTypeName(object value)
    {
        try { return value.GetType().FullName ?? "?"; }
        catch (Exception) { return "?"; }
    }

    public static string DescribeGpe()
    {
        var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        var sb = new StringBuilder("level=").Append(scene);
        var found = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<GameplayElementBaseComponent>());
        sb.Append(" gameplayElements=").Append(found.Length);
        var index = 0;
        foreach (var o in found)
        {
            try
            {
                var gpe = o.Cast<GameplayElementBaseComponent>();
                var go = ((UnityEngine.MonoBehaviour)gpe).gameObject;
                if (go == null) continue;
                var key = EntityKey.StaticFor(scene, ScenePath(go));
                var state = "?";
                try { state = gpe.m_ActivationStateInfo?.m_activationState.ToString() ?? "?"; }
                catch (Exception ex) { state = "<" + ex.GetType().Name + ">"; }
                var logics = new List<string>();
                try
                {
                    var action = gpe.m_GPEActionSubComponent;
                    var list = action?.m_GPEActionLogics;
                    if (list != null)
                        for (var j = 0; j < list.Count; j++)
                        {
                            var logic = list[j];
                            if (logic != null) logics.Add(SafeTypeName(logic));
                        }
                }
                catch (Exception ex) { logics.Add("<" + ex.GetType().Name + ">"); }
                sb.Append('\n').Append(index).Append(" key=0x").Append(key.ToString("X16"))
                  .Append(" state=").Append(state)
                  .Append(" logics=").Append(string.Join(",", logics))
                  .Append(" '").Append(ScenePath(go)).Append('\'');
                index++;
            }
            catch (Exception ex)
            {
                sb.Append("\n<").Append(ex.GetType().Name).Append(">");
            }
        }
        return sb.ToString();
    }

    public static (bool Ok, string Output) ApplyGpe(ulong key, bool active)
    {
        var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        var found = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<GameplayElementBaseComponent>());
        foreach (var o in found)
        {
            var gpe = o.Cast<GameplayElementBaseComponent>();
            var go = ((UnityEngine.MonoBehaviour)gpe).gameObject;
            if (go == null) continue;
            if (EntityKey.StaticFor(scene, ScenePath(go)) != key) continue;
            try
            {
                // Local test/direct entry point: the polled state detection forwards the change
                // to the peer (do not suppress it with RemoteApplying).
                gpe.ToggleGPE_External(active);
                return (true, "ToggleGPE_External(" + active + ") on 0x" + key.ToString("X16"));
            }
            catch (Exception ex)
            {
                return (false, "GPE apply failed: " + ex.GetType().Name + ": " + ex.Message);
            }
        }
        return (false, "no GPE with key 0x" + key.ToString("X16"));
    }

    /// <summary>Polled detection of direct GameplayElement state changes (no Harmony patch on
    /// ToggleGPE_External: patching that method crashed the client during scene streaming). Runs on
    /// the main thread from the pump; compares current activation states with the last known ones
    /// and forwards differences as interaction action 11.</summary>
    public static void PollGpeStates(bool force = false)
    {
        if (!NetSession.InteractionSync || InSceneTransition) return;
        // Never scan game objects while the world is streaming: loading frames are long and the
        // scene graph is mutating (this was the connected-transition crash source).
        try
        {
            var active = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            if (!active.IsValid() || !active.isLoaded) return;
            if (UnityEngine.Time.unscaledDeltaTime > NetSession.DtCeiling) return;
            if (Alkawa.Engine.GameFlow.HasActiveState &&
                Alkawa.Engine.GameFlow.ActiveGameFlowState != Alkawa.Engine.EGameFlowStateType.InGame) return;
        }
        catch (Exception) { return; }
        if (!force && ++_gpePollTick % 15 != 0) return;
        try
        {
            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            if (scene != _gpeScene)
            {
                _gpeScene = scene;
                _gpeLastState.Clear();
                _gpeDebugLogged.Clear();
            }
            var found = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<GameplayElementBaseComponent>());
            var now = DateTime.UtcNow;
            var suppressDiffs = now < _suppressGpeDiffUntil;
            foreach (var o in found)
            {
                var gpe = o.Cast<GameplayElementBaseComponent>();
                if (gpe == null) continue;
                var go = ((UnityEngine.MonoBehaviour)gpe).gameObject;
                if (go == null) continue;
                var debugThis = GpeDebug && _gpeDebugLogged.Add(gpe.Pointer);
                if (debugThis) Diag.Log("gpe debug: begin ptr=0x" + gpe.Pointer.ToString("X") + " name=" + SafeName(go));
                int state;
                try
                {
                    var info = gpe.m_ActivationStateInfo;
                    if (info == null) { if (debugThis) Diag.Log("gpe debug: null info"); continue; }
                    state = (int)info.m_activationState;
                }
                catch (Exception) { if (debugThis) Diag.Log("gpe debug: state read failed"); continue; }

                var key = EntityKey.StaticFor(scene, ScenePath(go));
                if (debugThis) Diag.Log("gpe debug: ok key=0x" + key.ToString("X16") + " state=" + state);
                if (!_gpeLastState.TryGetValue(key, out var previous))
                {
                    _gpeLastState[key] = state;
                    continue;
                }
                if (previous == state) continue;
                _gpeLastState[key] = state;
                if (suppressDiffs || RemoteApplying) continue;
                var sent = NetSession.SendInteraction(key, 11, state);
                Diag.Log($"gpe: local state change {previous}->{state} key=0x{key:X16} sent={sent}");
            }
        }
        catch (Exception ex)
        {
            Diag.Log("gpe: poll failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>Entity key of a GameplayElement (door/mechanism) in the current scene.</summary>
    public static ulong GpeKeyOf(GameplayElementBaseComponent gpe, string scene)
    {
        var go = ((UnityEngine.MonoBehaviour)gpe).gameObject;
        return EntityKey.StaticFor(scene, ScenePath(go));
    }

    private static string SafeName(GameObject go)
    {
        try { return go.name; } catch (Exception) { return "<name failed>"; }
    }

    /// <summary>Apply a direct GameplayElement activation state received from the peer
    /// (0 = activated, 1 = deactivated, as in EActivationState).</summary>
    public static bool ApplyGpeState(ulong key, int activationState)
    {
        var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        var found = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<GameplayElementBaseComponent>());
        foreach (var o in found)
        {
            var gpe = o.Cast<GameplayElementBaseComponent>();
            if (gpe == null) continue;
            var go = ((UnityEngine.MonoBehaviour)gpe).gameObject;
            if (go == null) continue;
            if (EntityKey.StaticFor(scene, ScenePath(go)) != key) continue;

            var requested = activationState == 0; // Activated
            var current = "?";
            try { current = gpe.m_ActivationStateInfo?.m_activationState.ToString() ?? "?"; }
            catch (Exception) { }
            var currentActive = current == "Activated";
            if (activationState == 0 && currentActive || activationState == 1 && current == "Deactivated")
            {
                Diag.Log($"gpe: state replay key=0x{key:X16} already {current}");
                StatStateReplayAppliedNoop();
                return true;
            }

            RemoteApplying = true;
            try
            {
                gpe.ToggleGPE_External(requested);
                _gpeLastState[GpeKeyOf(gpe, scene)] = activationState;
                GpeAppliedCount++;
                LastGpeAppliedKey = key;
                LastGpeAppliedActive = requested;
                Diag.Log($"gpe: applied ToggleGPE_External({requested}) key=0x{key:X16} was={current}");
                return true;
            }
            catch (Exception ex)
            {
                Diag.Log("gpe: apply failed: " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
            finally
            {
                RemoteApplying = false;
            }
        }
        Diag.Log($"gpe: no local GPE for key=0x{key:X16}");
        return false;
    }

    /// <summary>Send the current world state (non-system IE states + GPE activation states) to the
    /// peer. Called when a peer joins or reconnects; the receiver replays it in
    /// <see cref="ApplyRemote"/> (actions 10/11).</summary>
    public static int SendWorldState()
    {
        if (!NetSession.InteractionSync || InSceneTransition) return 0;
        try
        {
            Scan();
            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            var sent = 0;

            foreach (var entry in Ordered)
            {
                if (entry.Component == null) continue;
                var system = entry.LogicTypes.Count > 0 && IsSystemLogic(entry.LogicTypes[0]);
                if (system) continue;
                int state;
                try { state = (int)entry.Component.CurrentState; }
                catch (Exception) { continue; }
                if (NetSession.SendInteraction(entry.Key, 10, state)) sent++;
            }

            var gpes = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<GameplayElementBaseComponent>());
            foreach (var o in gpes)
            {
                var gpe = o.Cast<GameplayElementBaseComponent>();
                if (gpe == null) continue;
                var go = ((UnityEngine.MonoBehaviour)gpe).gameObject;
                if (go == null) continue;
                int state;
                try
                {
                    var info = gpe.m_ActivationStateInfo;
                    if (info == null) continue;
                    state = (int)info.m_activationState;
                }
                catch (Exception) { continue; }
                if (NetSession.SendInteraction(EntityKey.StaticFor(scene, ScenePath(go)), 11, state)) sent++;
            }

            StateReplaySent += sent;
            Diag.Log($"state replay: sent {sent} entries for {scene}");
            return sent;
        }
        catch (Exception ex)
        {
            Diag.Log("state replay failed: " + ex.GetType().Name + ": " + ex.Message);
            return 0;
        }
    }

    private static void StatStateReplayAppliedNoop()
    {
        StateReplayApplied++;
    }

    public static string ScenePath(GameObject go)
    {
        var names = new List<string>();
        var transform = go.transform;
        while (transform != null)
        {
            names.Add(transform.name);
            transform = transform.parent;
        }
        names.Reverse();
        return string.Join("/", names);
    }
}





















