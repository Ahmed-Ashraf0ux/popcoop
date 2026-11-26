using System;
using System.Collections.Generic;
using System.Text;
using Alkawa.Core;
using Alkawa.Engine;
using Alkawa.Gameplay;
using Alkawa.Gameplay.Controller;
using Alkawa.Gameplay.Player.Components;
using PopCoop.Core;
using UnityEngine;

namespace PopCoop.Loader;

/// <summary>
/// Effect-based story/ability/quest progression sync. The host is the only writer: it samples
/// primitive story effects (ability flags on <see cref="PlayerAbilitiesStateInfo"/> and active
/// quest element states on <see cref="QuestManager"/>) inside the stable window and publishes
/// them as numbered <see cref="StoryEffect"/> records; the client applies those values directly
/// onto the backing fields and suppresses autonomous quest ticking while connected.
/// </summary>
internal static class StorySync
{
    /// <summary>Interaction action carrying one flag effect through <see cref="PopCoop.Net.InteractionState"/>.</summary>
    public const byte EffectAction = 20;

    /// <summary>Interaction action meaning "drop your values, resume at this sequence number".</summary>
    public const byte ResetAction = 21;

    public const string VisionName = "ability.vision";
    public const string MinimapName = "ability.minimap";
    public const string LanternName = "ability.lantern";
    public const string ClairvoyanceName = "ability.clairvoyance";
    public const string MapUnlockedOnceName = "ability.map_unlocked_once";
    public const string UbiquityName = "ability.ubiquity";

    public static readonly ulong VisionKey = StoryState.KeyOf(VisionName);
    public static readonly ulong MinimapKey = StoryState.KeyOf(MinimapName);
    public static readonly ulong LanternKey = StoryState.KeyOf(LanternName);
    public static readonly ulong ClairvoyanceKey = StoryState.KeyOf(ClairvoyanceName);
    public static readonly ulong MapUnlockedOnceKey = StoryState.KeyOf(MapUnlockedOnceName);
    public static readonly ulong UbiquityKey = StoryState.KeyOf(UbiquityName);

    private static readonly StoryState State = new StoryState();
    private static readonly Dictionary<ulong, int> LastCapturedFlags = new Dictionary<ulong, int>();
    private static readonly Dictionary<ulong, int> LastCapturedQuestStages = new Dictionary<ulong, int>();

    // Numeric effect keys for the two larger state families. The high 16 bits name the family,
    // the low 32 bits carry the game enum value, so no string map is needed on the receiver.
    private const ulong KeyNamespaceMask = 0xFFFF000000000000UL;
    private const ulong AbilityUnlockKeyBase = 0x9A5A000000000000UL;
    private const ulong InventoryKeyBase = 0x9B5B000000000000UL;

    private static readonly Dictionary<int, bool> LastUnlockable = new Dictionary<int, bool>();
    private static readonly Dictionary<int, int> LastInventory = new Dictionary<int, int>();
    private static int _inventoryPollTick;
    private static int _restorePollTick;

    private static uint _worldGen;
    private static int _knownConnectionEpoch = int.MinValue;
    private static int _questPollTick;
    private static bool _baselinePending;
    private static bool _applying;
    private static bool _clientQuestUpdateSuppressed;
    private static string _lastScene = "";
    private static int _sent;
    private static int _applyMissing;
    private static int _echoSuppressed;
    private static int _questsApplied;

    public static bool Enabled
    {
        get => Plugin.StorySyncEnabled;
        set => Plugin.StorySyncEnabled = value;
    }

    /// <summary>
    /// Runs inside the stable window of <see cref="NetSession.Tick"/>: InGame only, after the 12 s
    /// transition settle and 15 stable frames, so no world object is touched while streaming.
    /// </summary>
    public static void Tick()
    {
        // A host-save import captures this machine's character sheet first; restore it once the
        // world is ready, independent of whether story sync is enabled.
        if (++_restorePollTick % 30 == 0) CharacterSnapshotStore.TryApplyPending();

        if (!Enabled)
        {
            RestoreClientQuestTickIfNeeded();
            return;
        }

        EnsureEpoch();
        NoteLevelChange();
        UpdateClientQuestTickGate();

        if (!NetSession.HasPeer || !NetSession.IsHost) return;

        if (_baselinePending && SendBaseline()) _baselinePending = false;
        CaptureAbilities();
        if (++_questPollTick % 10 == 0) CaptureQuests();
        if (++_inventoryPollTick % 20 == 0) CaptureInventory();
    }

    public static void ResetOnStop()
    {
        RestoreClientQuestTickIfNeeded();
        LastCapturedFlags.Clear();
        LastCapturedQuestStages.Clear();
        LastUnlockable.Clear();
        LastInventory.Clear();
    }

    /// <summary>Applies a batch of <see cref="StoryEffect"/> records received over <c>MsgStory</c>.</summary>
    public static void ApplyRemoteBatch(StoryEffect[] effects)
    {
        if (!Enabled || effects == null) return;
        foreach (var effect in effects)
            ApplyDecodedEffect(effect);
    }

    /// <summary>Applies a rewind marker received over <c>MsgStoryReset</c>.</summary>
    public static void ApplyRemoteReset(uint resumeSeq)
    {
        if (!Enabled) return;
        State.Resume(State.Epoch, resumeSeq);
        LastCapturedFlags.Clear();
        LastCapturedQuestStages.Clear();
        Diag.Log("story: client reset to seq " + resumeSeq + ", values dropped");
    }

    /// <summary>
    /// Applies one remote effect from the legacy interaction packet (Action 20/21).
    /// </summary>
    public static void ApplyRemote(byte action, ulong key, int value)
    {
        if (!Enabled) return;

        if (action == ResetAction)
        {
            var resumeSeq = value < 0 ? 0u : (uint)value;
            ApplyRemoteReset(resumeSeq);
            return;
        }

        if (action != EffectAction) return;
        if (!StoryWire.TryUnpackFlag(value, out var seq, out var flag))
        {
            Diag.Log("story: client rejected malformed effect packed=" + value);
            return;
        }

        ApplyDecodedEffect(new StoryEffect(StoryEffectKind.Flag, key, flag ? 1 : 0, seq, State.Epoch));
    }

    private static void ApplyDecodedEffect(StoryEffect incoming)
    {
        if (IsAbilityKey(incoming.Key) && LocalAbilityState() == null)
        {
            _applyMissing++;
            Diag.Log("story: client has no local ability state, effect dropped seq=" + incoming.Seq);
            return;
        }

        // Accept either the sender's current epoch or rebase if a fresh host epoch arrived first.
        var effect = incoming.Epoch == 0 ? new StoryEffect(incoming.Kind, incoming.Key, incoming.Value, incoming.Seq, State.Epoch) : incoming;
        var result = State.Accept(effect);
        if (result != StoryApplyResult.Applied)
        {
            Diag.Log("story: client ignored key=0x" + effect.Key.ToString("X16") + " seq=" + effect.Seq + " (" + result + ")");
            return;
        }

        ApplyAcceptedEffect(effect.Kind, effect.Key, effect.Value, effect.Seq);
    }

    /// <summary>Bridge command: <c>story read | story set &lt;key&gt; &lt;0|1&gt; | story sync on|off | story quests</c>.</summary>
    public static (bool Ok, string Output) Command(string args)
    {
        var bits = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var verb = bits.Length > 0 ? bits[0] : "read";

        switch (verb)
        {
            case "read":
                return (true, Describe());
            case "set":
                return Set(bits);
            case "sync":
                return SyncToggle(bits);
            case "quests":
                return (true, DescribeQuests());
            case "abilities":
                return (true, DescribeUnlockables());
            case "inv":
            case "inventory":
                return (true, DescribeInventory());
            case "unlock":
                return Unlock(bits);
            case "give":
                return Give(bits);
            case "sharedinv":
                return SharedInventoryToggle(bits);
            default:
                return (false, "usage: story read | story set <vision|minimap|lantern|clairvoyance|map|ubiquity> <0|1> | story sync on|off | story quests | story abilities | story inv | story unlock <id> | story give <itemId> <amount>");
        }
    }

    /// <summary>QA/debug: unlock one ability locally; the host publishes it on the next tick.</summary>
    private static (bool Ok, string Output) Unlock(string[] bits)
    {
        if (bits.Length < 2) return (false, "usage: story unlock <id|name>");
        var abilities = LocalAbilitiesComponent();
        if (abilities == null) return (false, "no local player abilities");

        EPlayerUnlockableAbility ability;
        if (int.TryParse(bits[1], out var id)) ability = (EPlayerUnlockableAbility)id;
        else
        {
            try { ability = (EPlayerUnlockableAbility)Enum.Parse(typeof(EPlayerUnlockableAbility), bits[1], true); }
            catch (Exception) { return (false, "unknown ability " + bits[1]); }
        }

        var before = abilities.IsAbilityUnlocked(ability);
        abilities.UnlockAbility(ability, true, false);
        var after = abilities.IsAbilityUnlocked(ability);

        // Force the capture pass to publish this id even if it was seen before.
        LastUnlockable.Remove((int)ability);
        return (true, $"unlock {ability} {before}->{after} sync={(Enabled ? "on" : "off")}");
    }

    /// <summary>QA/debug: set one inventory amount locally; the host mirrors it to the peer.</summary>
    private static (bool Ok, string Output) Give(string[] bits)
    {
        if (bits.Length < 3) return (false, "usage: story give <itemId> <amount>");
        if (!int.TryParse(bits[1], out var itemId) || !int.TryParse(bits[2], out var amount))
            return (false, "story give needs numeric item id and amount");

        var inventory = LocalInventoryComponent();
        if (inventory == null) return (false, "no local player inventory");

        var type = (EItemType)itemId;
        var before = 0;
        try { before = inventory.GetItemAmount(type); } catch (Exception) { }
        inventory.SetItemAmount(type, amount);
        var after = 0;
        try { after = inventory.GetItemAmount(type); } catch (Exception) { }

        LastInventory.Remove(itemId);
        return (true, $"give {type} {before}->{after} sync={(Enabled ? "on" : "off")}");
    }

    /// <summary>Opt-in shared inventory. Default: each machine keeps its own character sheet.</summary>
    private static (bool Ok, string Output) SharedInventoryToggle(string[] bits)
    {
        if (bits.Length > 1)
        {
            if (bits[1] == "on" || bits[1] == "1") Plugin.SharedInventory = true;
            else if (bits[1] == "off" || bits[1] == "0") Plugin.SharedInventory = false;
        }
        LastInventory.Clear();
        return (true, "shared inventory=" + (Plugin.SharedInventory ? "on" : "off"));
    }

    private static (bool Ok, string Output) SyncToggle(string[] bits)
    {
        if (bits.Length > 1)
        {
            if (bits[1] == "on" || bits[1] == "1") Enabled = true;
            else if (bits[1] == "off" || bits[1] == "0")
            {
                Enabled = false;
                RestoreClientQuestTickIfNeeded();
            }
        }
        return (true, "story sync=" + (Enabled ? "on" : "off"));
    }

    private static (bool Ok, string Output) Set(string[] bits)
    {
        if (bits.Length < 3) return (false, "usage: story set <vision|minimap|lantern|clairvoyance|map|ubiquity> <0|1>");
        if (!TryResolveKey(bits[1], out var key, out var shortName)) return (false, "unknown story key '" + bits[1] + "'");
        if (bits[2] != "0" && bits[2] != "1") return (false, "value must be 0 or 1");

        var wanted = bits[2] == "1";
        var state = LocalAbilityState();
        if (state == null) return (false, "no local player ability state (not in a world?)");

        var before = ReadAbilityFlag(state, key);
        WriteAbilityFlag(state, key, wanted);
        var after = ReadAbilityFlag(state, key);
        if (!Enabled || !NetSession.IsHost)
            LastCapturedFlags[key] = after ? 1 : 0;
        else
            LastCapturedFlags.Remove(key);

        Diag.Log("story: local " + shortName + " set " + before + "->" + after + " key=0x" + key.ToString("X16") +
                 " (sync " + (Enabled ? "on, published next stable tick" : "off, local only") + ")");
        return (true, shortName + " " + before + "->" + after + " sync=" + (Enabled ? "on" : "off") +
                      (NetSession.IsHost ? " host" : " client"));
    }

    private static string Describe()
    {
        var state = LocalAbilityState();
        var sb = new StringBuilder("story: sync=").Append(Enabled ? "on" : "off")
            .Append(" role=").Append(NetSession.IsHost ? "host" : "client")
            .Append(" peer=").Append(NetSession.HasPeer ? "up" : "down")
            .Append(" epoch=").Append(State.Epoch)
            .Append(" seq=").Append(State.LastAppliedSeq)
            .Append(" applied=").Append(State.AppliedCount)
            .Append(" merged=").Append(State.MergedCount)
            .Append(" dup=").Append(State.DuplicateCount)
            .Append(" stale=").Append(State.StaleEpochCount)
            .Append(" buf=").Append(State.PendingCount)
            .Append(" rej=").Append(State.RejectedCount)
            .Append(" sent=").Append(_sent)
            .Append(" missing=").Append(_applyMissing)
            .Append(" echo=").Append(_echoSuppressed)
            .Append(" questsApplied=").Append(_questsApplied)
            .Append(" unlocks=").Append(LastUnlockable.Count)
            .Append(" items=").Append(LastInventory.Count);

        sb.Append(" | vision field=");
        if (state == null)
        {
            sb.Append("n/a");
        }
        else
        {
            sb.Append(state.m_isVisionUnlocked ? "1" : "0")
              .Append(" minimap=").Append(state.IsMinimapUnlocked ? "1" : "0")
              .Append(" lantern=").Append(state.m_isLanternUnlocked ? "1" : "0")
              .Append(" clairvoyance=").Append(state.m_isClairvoyanceEnabled ? "1" : "0")
              .Append(" map=").Append(state.m_hasMapAlreayUnlockedOnce ? "1" : "0")
              .Append(" ubiquity=").Append(state.m_isUbiquityEnabled ? "1" : "0");
        }

        sb.Append(" tracked=");
        var snapshot = State.Snapshot();
        if (snapshot.Length == 0)
        {
            sb.Append("none");
        }
        else
        {
            for (var i = 0; i < snapshot.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("0x").Append(snapshot[i].Key.ToString("X16")).Append('=').Append(snapshot[i].Value);
            }
        }

        return sb.ToString();
    }

    private static string DescribeQuests()
    {
        try
        {
            var qm = Singleton<QuestManager>.Instance;
            var container = qm?.m_questsContainer;
            var quests = container?.GetQuests();
            if (quests == null) return "quests: none (QuestManager inactive)";
            var sb = new StringBuilder("quests: active=").Append(quests.Count)
                .Append(" canUpdate=").Append(qm!.m_canUpdate);
            for (var i = 0; i < quests.Count; i++)
            {
                var q = quests[i];
                if (q == null) continue;
                var guid = q.m_GUID ?? q.Name ?? ("#" + i);
                sb.Append(" | ").Append(guid).Append(':').Append(q.State);
            }
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return "quests: error " + ex.GetType().Name + ": " + ex.Message;
        }
    }

    private static void UpdateClientQuestTickGate()
    {
        try
        {
            var qm = Singleton<QuestManager>.Instance;
            if (qm == null) return;
            var shouldSuppress = NetSession.HasPeer && !NetSession.IsHost;
            if (shouldSuppress && qm.m_canUpdate)
            {
                qm.m_canUpdate = false;
                _clientQuestUpdateSuppressed = true;
            }
            else if (!shouldSuppress && _clientQuestUpdateSuppressed)
            {
                qm.m_canUpdate = true;
                _clientQuestUpdateSuppressed = false;
            }
        }
        catch (Exception) { }
    }

    private static void RestoreClientQuestTickIfNeeded()
    {
        if (!_clientQuestUpdateSuppressed) return;
        try
        {
            var qm = Singleton<QuestManager>.Instance;
            if (qm != null) qm.m_canUpdate = true;
            _clientQuestUpdateSuppressed = false;
        }
        catch (Exception) { }
    }

    private static void EnsureEpoch()
    {
        var connectionEpoch = NetSession.ConnectionEpochForStory;
        if (connectionEpoch == _knownConnectionEpoch) return;

        _knownConnectionEpoch = connectionEpoch;
        _worldGen = 0;
        LastCapturedFlags.Clear();
        LastCapturedQuestStages.Clear();

        if (!NetSession.IsHost)
        {
            // Only the host owns the story epoch and sequence. A client that rebased on its own
            // (later join, cutscene reload, scene flicker) reset LastAppliedSeq to 0 after it had
            // already applied the host baseline, so every later host effect looked like a gap and
            // stayed buffered. The client instead adopts the host's epoch in StoryState.Accept.
            Diag.Log("story: connection epoch " + connectionEpoch + ", client follows the host state");
            return;
        }

        State.Rebase(EpochOf(connectionEpoch));
        _baselinePending = true;
        Diag.Log("story: connection epoch " + connectionEpoch + ", rebased to " + State.Epoch);
    }

    private static void NoteLevelChange()
    {
        var scene = SafeSceneName();
        if (scene == _lastScene) return;

        _lastScene = scene;

        if (!NetSession.IsHost)
        {
            // The host rebases and re-sends its baseline on a level change; the client adopts the
            // new host epoch from those effects. Rebasing here would drop the host's sequence.
            Diag.Log("story: client scene changed to '" + scene + "', keeping host state");
            return;
        }

        _worldGen = Math.Min(_worldGen + 1, 999u);
        State.Rebase(EpochOf(_knownConnectionEpoch));
        LastCapturedFlags.Clear();
        LastCapturedQuestStages.Clear();
        _baselinePending = true;
        Diag.Log("story: level changed to '" + scene + "', epoch " + State.Epoch + ", baseline pending");
    }

    private static uint EpochOf(int connectionEpoch)
    {
        var epoch = (uint)((connectionEpoch & 0xFFFF) * 1000) + _worldGen;
        return epoch == 0 ? 1u : epoch;
    }

    private static bool SendBaseline()
    {
        var snapshot = State.Snapshot();
        if (snapshot.Length == 0) return true;

        var batch = new List<StoryEffect>(snapshot.Length);
        foreach (var pair in snapshot)
        {
            var kind = IsFlagKey(pair.Key) ? StoryEffectKind.Flag : StoryEffectKind.Stage;
            var effect = new StoryEffect(kind, pair.Key, pair.Value, State.LastAppliedSeq + 1, State.Epoch);
            if (State.Accept(effect) == StoryApplyResult.Applied)
                batch.Add(effect);
        }

        if (batch.Count > 0)
            TransmitBatch(batch);

        Diag.Log("story: baseline sent, " + snapshot.Length + " key(s), seq=" + State.LastAppliedSeq);
        return true;
    }

    private static void CaptureAbilities()
    {
        if (Plugin.MutantNoCharacter) return;
        if (_applying)
        {
            _echoSuppressed++;
            return;
        }

        var state = LocalAbilityState();
        if (state == null) return;

        var batch = new List<StoryEffect>();
        CaptureAbilityFlag(state, VisionKey, "vision", batch);
        CaptureAbilityFlag(state, MinimapKey, "minimap", batch);
        CaptureAbilityFlag(state, LanternKey, "lantern", batch);
        CaptureAbilityFlag(state, ClairvoyanceKey, "clairvoyance", batch);
        CaptureAbilityFlag(state, MapUnlockedOnceKey, "map_unlocked_once", batch);
        CaptureAbilityFlag(state, UbiquityKey, "ubiquity", batch);
        CaptureUnlockables(batch);

        if (batch.Count > 0)
            TransmitBatch(batch);
    }

    private static void CaptureAbilityFlag(PlayerAbilitiesStateInfo state, ulong key, string label, List<StoryEffect> batch)
    {
        var flag = ReadAbilityFlag(state, key) ? 1 : 0;
        if (LastCapturedFlags.TryGetValue(key, out var prev) && prev == flag) return;
        LastCapturedFlags[key] = flag;

        var effect = new StoryEffect(StoryEffectKind.Flag, key, flag, State.LastAppliedSeq + 1, State.Epoch);
        var result = State.Accept(effect);
        if (result != StoryApplyResult.Applied)
        {
            Diag.Log("story: '" + label + "' value=" + flag + " not published (" + result + ")");
            return;
        }

        batch.Add(effect);
    }

    /// <summary>
    /// Unlockable ability list (double jump, bow, chakram, scarf, time powers...). The game
    /// exposes a stable enum and a public <c>IsAbilityUnlocked</c> read, so one flag effect per
    /// unlocked id is enough; the client calls <c>UnlockAbility</c> for the same id.
    /// </summary>
    private static void CaptureUnlockables(List<StoryEffect> batch)
    {
        var abilities = LocalAbilitiesComponent();
        if (abilities == null) return;

        for (var id = 1; id < 32; id++)
        {
            var unlocked = false;
            try { unlocked = abilities.IsAbilityUnlocked((EPlayerUnlockableAbility)id); }
            catch (Exception) { continue; }
            if (!unlocked) continue;
            if (LastUnlockable.TryGetValue(id, out var was) && was) continue;

            var key = AbilityUnlockKeyBase | (ulong)(uint)id;
            var effect = new StoryEffect(StoryEffectKind.Flag, key, 1, State.LastAppliedSeq + 1, State.Epoch);
            if (State.Accept(effect) != StoryApplyResult.Applied) continue;
            LastUnlockable[id] = true;
            batch.Add(effect);
            Diag.Log("story: captured unlockable " + (EPlayerUnlockableAbility)id + " id=" + id);
        }
    }

    /// <summary>
    /// Inventory counts (potions, ammo, crystals, consumables). Stage semantics merge to the
    /// higher count on both sides, so mirroring never removes an item from the client.
    /// </summary>
    private static void CaptureInventory()
    {
        if (Plugin.MutantNoCharacter) return;
        // Character progression is per player by default; sharing is opt-in.
        if (!Plugin.SharedInventory) return;
        if (_applying) return;
        try
        {
            var inventory = LocalInventoryComponent();
            var state = inventory?.GetStateInfo();
            var items = state?.m_inventory;
            if (items == null) return;

            var batch = new List<StoryEffect>();
            foreach (var pair in items)
            {
                var item = pair.Value;
                if (item == null) continue;
                var id = (int)pair.Key;
                var amount = item.m_itemAmount;
                if (amount <= 0) continue;
                if (LastInventory.TryGetValue(id, out var previous) && previous == amount) continue;
                LastInventory[id] = amount;

                var key = InventoryKeyBase | (ulong)(uint)id;
                var effect = new StoryEffect(StoryEffectKind.Stage, key, amount, State.LastAppliedSeq + 1, State.Epoch);
                if (State.Accept(effect) == StoryApplyResult.Applied) batch.Add(effect);
            }

            if (batch.Count > 0) TransmitBatch(batch);
        }
        catch (Exception ex)
        {
            if (_inventoryPollTick < 3) Diag.Log("story: inventory capture failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static void CaptureQuests()
    {
        if (_applying) return;
        try
        {
            var qm = Singleton<QuestManager>.Instance;
            var quests = qm?.m_questsContainer?.GetQuests();
            if (quests == null || quests.Count == 0) return;

            var batch = new List<StoryEffect>();
            for (var i = 0; i < quests.Count; i++)
            {
                var q = quests[i];
                if (q == null) continue;
                var guid = q.m_GUID;
                if (string.IsNullOrEmpty(guid)) guid = q.Name;
                if (string.IsNullOrEmpty(guid)) continue;

                var qKey = StoryState.KeyOf("quest." + guid);
                var qStage = (int)q.State;
                if (!LastCapturedQuestStages.TryGetValue(qKey, out var prevStage) || qStage > prevStage)
                {
                    LastCapturedQuestStages[qKey] = qStage;
                    var effect = new StoryEffect(StoryEffectKind.Stage, qKey, qStage, State.LastAppliedSeq + 1, State.Epoch);
                    if (State.Accept(effect) == StoryApplyResult.Applied)
                        batch.Add(effect);
                }

                var elements = q.m_questElementToUpdateList;
                if (elements == null) continue;
                for (var j = 0; j < elements.Count; j++)
                {
                    var elem = elements[j];
                    if (elem == null || string.IsNullOrEmpty(elem.Name)) continue;
                    var eKey = StoryState.KeyOf("quest." + guid + "." + elem.Name);
                    var eStage = (int)elem.State;
                    if (!LastCapturedQuestStages.TryGetValue(eKey, out var prevElemStage) || eStage > prevElemStage)
                    {
                        LastCapturedQuestStages[eKey] = eStage;
                        var effect = new StoryEffect(StoryEffectKind.Stage, eKey, eStage, State.LastAppliedSeq + 1, State.Epoch);
                        if (State.Accept(effect) == StoryApplyResult.Applied)
                            batch.Add(effect);
                    }
                }
            }

            if (batch.Count > 0)
                TransmitBatch(batch);
        }
        catch (Exception) { }
    }

    private static void TransmitBatch(List<StoryEffect> batch)
    {
        var arr = batch.ToArray();
        var ok = NetSession.SendStoryEffects(arr);
        foreach (var effect in arr)
        {
            if (effect.Kind == StoryEffectKind.Flag)
            {
                var packed = StoryWire.PackFlag(effect.Seq, effect.Value != 0);
                ok = NetSession.SendInteraction(effect.Key, EffectAction, packed) || ok;
            }
            if (ok) _sent++;
            else _baselinePending = true;

            Diag.Log("story: sent kind=" + effect.Kind + " key=0x" + effect.Key.ToString("X16") +
                     " value=" + effect.Value + " seq=" + effect.Seq + " epoch=" + effect.Epoch + " ok=" + ok);
        }
    }

    private static void ApplyAcceptedEffect(StoryEffectKind kind, ulong key, int value, uint seq)
    {
        if (IsUnlockableKey(key))
        {
            ApplyUnlockable(key, value, seq);
            return;
        }

        if (IsInventoryKey(key))
        {
            ApplyInventory(key, value, seq);
            return;
        }

        if (IsAbilityKey(key))
        {
            var state = LocalAbilityState();
            if (state == null)
            {
                _applyMissing++;
                return;
            }

            _applying = true;
            try
            {
                var flag = value != 0;
                var before = ReadAbilityFlag(state, key);
                WriteAbilityFlag(state, key, flag);
                var after = ReadAbilityFlag(state, key);
                LastCapturedFlags[key] = after ? 1 : 0;
                Diag.Log("story: client applied ability key=0x" + key.ToString("X16") + " " +
                         before + "->" + after + " seq=" + seq + " epoch=" + State.Epoch);
            }
            finally
            {
                _applying = false;
            }
            return;
        }

        if (kind == StoryEffectKind.Stage)
        {
            ApplyQuestStage(key, value, seq);
        }
    }

    private static void ApplyQuestStage(ulong key, int stageValue, uint seq)
    {
        try
        {
            var qm = Singleton<QuestManager>.Instance;
            var quests = qm?.m_questsContainer?.GetQuests();
            if (quests == null) return;

            _applying = true;
            try
            {
                var targetState = (EQuestElementState)stageValue;
                for (var i = 0; i < quests.Count; i++)
                {
                    var q = quests[i];
                    if (q == null) continue;
                    var guid = q.m_GUID;
                    if (string.IsNullOrEmpty(guid)) guid = q.Name;
                    if (string.IsNullOrEmpty(guid)) continue;

                    var qKey = StoryState.KeyOf("quest." + guid);
                    if (qKey == key)
                    {
                        if ((int)q.State < stageValue)
                        {
                            q.PreviousState = q.State;
                            q.State = targetState;
                            _questsApplied++;
                            LastCapturedQuestStages[key] = stageValue;
                            Diag.Log("story: client applied quest '" + guid + "' -> " + targetState + " seq=" + seq);
                        }
                        return;
                    }

                    var elements = q.m_questElementToUpdateList;
                    if (elements == null) continue;
                    for (var j = 0; j < elements.Count; j++)
                    {
                        var elem = elements[j];
                        if (elem == null || string.IsNullOrEmpty(elem.Name)) continue;
                        var eKey = StoryState.KeyOf("quest." + guid + "." + elem.Name);
                        if (eKey != key) continue;
                        if ((int)elem.State < stageValue)
                        {
                            elem.PreviousState = elem.State;
                            elem.State = targetState;
                            _questsApplied++;
                            LastCapturedQuestStages[key] = stageValue;
                            Diag.Log("story: client applied quest element '" + guid + "." + elem.Name + "' -> " + targetState + " seq=" + seq);
                        }
                        return;
                    }
                }
            }
            finally
            {
                _applying = false;
            }
        }
        catch (Exception) { }
    }

    private static bool IsAbilityKey(ulong key) =>
        key == VisionKey || key == MinimapKey || key == LanternKey ||
        key == ClairvoyanceKey || key == MapUnlockedOnceKey || key == UbiquityKey;

    private static bool IsUnlockableKey(ulong key) => (key & KeyNamespaceMask) == AbilityUnlockKeyBase;
    private static bool IsInventoryKey(ulong key) => (key & KeyNamespaceMask) == InventoryKeyBase;
    private static bool IsFlagKey(ulong key) => IsAbilityKey(key) || IsUnlockableKey(key);

    private static void ApplyUnlockable(ulong key, int value, uint seq)
    {
        if (value == 0) return;
        var id = (int)(key & 0xFFFFFFFF);
        var abilities = LocalAbilitiesComponent();
        if (abilities == null)
        {
            _applyMissing++;
            return;
        }

        _applying = true;
        try
        {
            var ability = (EPlayerUnlockableAbility)id;
            if (!abilities.IsAbilityUnlocked(ability)) abilities.UnlockAbility(ability, true, false);
            LastUnlockable[id] = true;
            Diag.Log("story: client unlocked " + ability + " seq=" + seq);
        }
        catch (Exception ex)
        {
            Diag.Log("story: unlock apply failed id=" + id + ": " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            _applying = false;
        }
    }

    /// <summary>Merge-max: the mirror never lowers an amount this machine already has.</summary>
    private static void ApplyInventory(ulong key, int value, uint seq)
    {
        if (!Plugin.SharedInventory) return;
        if (value <= 0) return;
        var id = (int)(key & 0xFFFFFFFF);
        var inventory = LocalInventoryComponent();
        if (inventory == null)
        {
            _applyMissing++;
            return;
        }

        _applying = true;
        try
        {
            var itemType = (EItemType)id;
            var current = 0;
            try { current = inventory.GetItemAmount(itemType); }
            catch (Exception) { }
            if (value <= current) return;

            inventory.SetItemAmount(itemType, value);
            LastInventory[id] = value;
            Diag.Log("story: client inventory " + itemType + " " + current + "->" + value + " seq=" + seq);
        }
        catch (Exception ex)
        {
            Diag.Log("story: inventory apply failed id=" + id + ": " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            _applying = false;
        }
    }

    private static bool ReadAbilityFlag(PlayerAbilitiesStateInfo state, ulong key)
    {
        if (key == VisionKey) return state.m_isVisionUnlocked;
        if (key == MinimapKey) return state.IsMinimapUnlocked;
        if (key == LanternKey) return state.m_isLanternUnlocked;
        if (key == ClairvoyanceKey) return state.m_isClairvoyanceEnabled;
        if (key == MapUnlockedOnceKey) return state.m_hasMapAlreayUnlockedOnce;
        if (key == UbiquityKey) return state.m_isUbiquityEnabled;
        return false;
    }

    private static void WriteAbilityFlag(PlayerAbilitiesStateInfo state, ulong key, bool flag)
    {
        if (key == VisionKey) state.m_isVisionUnlocked = flag;
        else if (key == MinimapKey) state.IsMinimapUnlocked = flag;
        else if (key == LanternKey) state.m_isLanternUnlocked = flag;
        else if (key == ClairvoyanceKey) state.m_isClairvoyanceEnabled = flag;
        else if (key == MapUnlockedOnceKey) state.m_hasMapAlreayUnlockedOnce = flag;
        else if (key == UbiquityKey) state.m_isUbiquityEnabled = flag;
    }

    private static bool TryResolveKey(string text, out ulong key, out string shortName)
    {
        switch (text.ToLowerInvariant())
        {
            case "vision":
            case VisionName:
                key = VisionKey;
                shortName = "vision";
                return true;
            case "minimap":
            case MinimapName:
                key = MinimapKey;
                shortName = "minimap";
                return true;
            case "lantern":
            case LanternName:
                key = LanternKey;
                shortName = "lantern";
                return true;
            case "clairvoyance":
            case ClairvoyanceName:
                key = ClairvoyanceKey;
                shortName = "clairvoyance";
                return true;
            case "map":
            case "map_unlocked_once":
            case MapUnlockedOnceName:
                key = MapUnlockedOnceKey;
                shortName = "map";
                return true;
            case "ubiquity":
            case UbiquityName:
                key = UbiquityKey;
                shortName = "ubiquity";
                return true;
            default:
                key = 0;
                shortName = "";
                return false;
        }
    }

    private static PlayerAbilitiesStateInfo? LocalAbilityState()
    {
        try
        {
            var player = NetSession.LocalPlayerForStory();
            var abilities = player?.PlayerAbilities;
            return abilities?.StateInfo;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static PlayerAbilitiesSubComponent? LocalAbilitiesComponent()
    {
        try { return NetSession.LocalPlayerForStory()?.PlayerAbilities; }
        catch (Exception) { return null; }
    }

    internal static PlayerInventorySubComponent? LocalInventoryComponent()
    {
        try { return NetSession.LocalPlayerForStory()?.PlayerInventory; }
        catch (Exception) { return null; }
    }

    private static string DescribeUnlockables()
    {
        var abilities = LocalAbilitiesComponent();
        if (abilities == null) return "abilities: no local player";
        var sb = new StringBuilder("abilities:");
        for (var id = 1; id < 32; id++)
        {
            try
            {
                if (abilities.IsAbilityUnlocked((EPlayerUnlockableAbility)id))
                    sb.Append(' ').Append((EPlayerUnlockableAbility)id);
            }
            catch (Exception) { }
        }
        return sb.ToString();
    }

    private static string DescribeInventory()
    {
        var inventory = LocalInventoryComponent();
        var state = inventory?.GetStateInfo();
        var items = state?.m_inventory;
        if (items == null) return "inventory: no local player";
        var sb = new StringBuilder("inventory:");
        var count = 0;
        foreach (var pair in items)
        {
            var item = pair.Value;
            if (item == null || item.m_itemAmount <= 0) continue;
            sb.Append(' ').Append((int)pair.Key).Append('=').Append(item.m_itemAmount);
            count++;
        }
        return sb.Append(" total=").Append(count).ToString();
    }

    private static string SafeSceneName()
    {
        try
        {
            return UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? "";
        }
        catch (Exception)
        {
            return "";
        }
    }
}
