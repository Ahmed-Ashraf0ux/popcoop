# Story sync: effect capture for Prince of Persia: The Lost Crown

Design and first implemented slice for co-op story sync. The method is the effect-capture design in
`https://github.com/cranebeaker/coop-anything/blob/main/playbook/effect-capture-story-sync.md`: **only the host runs story
logic, the host records each primitive change as an effect, the client applies the effect value
directly and never re-runs the step that produced it.**

| tag | meaning |
|---|---|
| **OBSERVED** | the type, field, method or RVA appears in `out\dump\dump.cs` (or the named recon note) |
| **DERIVED** | follows from observed code or data, not a runtime test |
| **UNKNOWN** | needs a two-client run; this lane did not launch the game |

Sources, all read-only: `C:\popcoop\out\dump\dump.cs` (line numbers below are
`dump.cs` lines), `out\dump\script.json`, `local\level-transition-recon.md`,
`local\interaction-apply-audit.md`, `local\interaction-recon.md`, and the repo sources
`src\PopCoop.Loader\*`.

Implemented code: `src\PopCoop.Core\StoryEffects.cs` (effect list core),
`tests\PopCoop.Core.Tests\StoryEffectsTests.cs`, `src\PopCoop.Loader\StorySync.cs`,
`src\PopCoop.Loader\ConversationSync.cs`, plus wiring in `Plugin.cs`, `NetSession.cs`,
`Interactables.cs`, `CommandRouter.cs` and the `MsgStory`/`MsgStoryReset` wire in
`src\PopCoop.Net\NetPeer.cs`. The host captures:

- the six `PlayerAbilitiesStateInfo` flags;
- every `EPlayerUnlockableAbility` through the public `IsAbilityUnlocked`/`UnlockAbility` API;
- inventory counts from `InventoryStateInfo.m_inventory` (Stage/merge-max, so mirroring never
  removes an item the client already has);
- `QuestManager` quest and element stages.

The client applies them and its `QuestManager.m_canUpdate` is set to `false` while connected, so
client quest scripts do not advance independently. Conversation and cutscene playback is shared by
forwarding the triggering `InteractiveElementLogicBase.TriggerLogic` as action 24 and replaying it
on the peer; `ConversationSync` then mirrors the host's line changes (action 22) and stop marker
(action 23). Conversation choices are host-authoritative: `ConversationChoiceSync` captures
`SelectableOption.Trigger`, sends a client pick to the host as a request, and the host applies it
and broadcasts the authoritative option index (action 25); once the host has decided, a different
client pick is ignored, so the branch cannot diverge. No gameplay method is patched, no native call
is added and no save file is written. Story epochs and sequences are
host-authoritative: only the host rebases and re-sends a baseline, and the client adopts the host
epoch through `StoryState.Accept` (a client-side rebase previously reset the sequence and stalled
replication).

---

## 1. Where the story state actually lives

Four stores matter, and they are **different objects with different lifetimes**. Treat them as one
logical story, four physical copies.

### 1.1 Quest / objective / journal (the story proper)

`QuestManager : SavableManager<QuestManager>` (dump 51024) is the singleton that owns the live quest
graph. Its containers and per-frame progression fields:

| symbol | dump | detail |
|---|---|---|
| `QuestManager.m_questsContainer` | 51027 | `QuestsContainer` (dump 50938): `m_Quests` 50941, `m_QuestsEnded` 50942, `m_nbQuestsToUpdatePerFrame` 50944, `UpdateQuests` RVA 0x6FEC90 (50954) |
| `QuestManager.m_mainQuests` / `m_sideQuests` | 51068 / 51070 | `List<QuestProgressionDatasBase>` (dump 49159) — the authored progression rules, not runtime state |
| `QuestManager.m_mainObjectiveDescription` | 51064 | `UISmartLocId`, the objective banner text |
| `QuestManager.m_currentProgressionHintConversationId` | 51066 | `int` |
| `QuestManager.m_worldItems` | 51071 | `SerializableDictionary<EWorldItem, GameStatsManager.sWorldItemStat>` — discovered world items (chests, lore, sand flasks) |
| `QuestManager.Save` / `Load` | 51162 / 51168 | `static void Save(Recorder, ref QuestSaveDataFrame)` RVA 0x702080; `static void Load(Recorder, ref QuestSaveDataFrame, ref QuestSaveDataFrame, float)` RVA 0x702850 |
| `QuestManager.GetQuestStateOf(string _guid)` | 51319 | RVA 0x7077F0 — public read of one quest state by GUID |
| `QuestManager.ValidateQuest` | 51258 / 51261 | RVA 0x705DD0 / 0x705F50 — the step that *changes* quest state; runs quest actions |
| `QuestManager.TriggerQuestChangeState` | 51144 | RVA 0x7019C0 — broadcasts `QuestChangeStateEventParameters` |
| `QuestManager.StartNewQuest` | 51225 | RVA 0x704A00 |
| `QuestManager.SetAllowPatching` / `IsPatchingAllowed` | 51114 / 51117 | RVA 0x701040 / 0x701050 — the game's own gate around quest patching |

Runtime per-element state is plain data on `QuestElement_Base : Savable` (dump 50281):
`m_states : QuestElementState[]` 50287, `State : EQuestElementState` 50289 (setter RVA 0x461BF0,
50326 — a CompilerGenerated backing-field write), `PreviousState` 50291, `m_questStateChanged` 50297,
`m_saveID` 50295. `EQuestElementState` (dump 50266): `Unavailable=-1, DataNotLoaded=0, DataLoaded=1,
Started=2, Ending=3, Ended=4, None=5`.

The journal view is derived, not stored separately: `QuestLogEntry` (dump 50808) reads
`QuestElement_Base.State` (`GetQuestState` RVA 0x6FE070, `GetQuestLogInfosState` 0x6FDF30..), and
`QuestLogInfos` (dump 50889) carries `m_objectiveText` 50893, `m_locationText` 50895,
`m_currentValue` 50899, `m_thresholdValue` 50900, `m_state : EQuestLogInfoState` 50902
(`EQuestLogInfoState` dump 50877: `None=0, NotStarted=1, Started=2, Ended=3`).
`QuestManager.GatherQuestLogEntries` (dump 51289, RVA 0x706A90) is the single read used by the quest
menu.

### 1.2 Save frame for quests

Saved representation, all `[Serializable]` and plain data:

| symbol | dump | fields |
|---|---|---|
| `QuestSaveDataFrame : EntityDataFrame` | 51510 | `m_mainObjectiveDescription` 51513, `m_currentMainQuestName` 51514, `m_currentProgressionHintConversationId` 51515, `m_Data : QuestSaveData[]` 51517, `m_worldItemsStats` 51519 |
| `QuestSaveData : QuestElementSaveData` | 51422 | `m_questNameLocId` 51428, `m_contentSave` 51430, `m_isSilent` 51431, `m_isNew` 51434, `m_convId` 51435, `m_GUID` 51436, `m_parsedElementsNameOrder` 51442, `m_questElementsFlatList` 51444, `m_saveVersion` 51446 |
| `QuestElementSaveData : Savable.SaveData` | 51394 | `m_elementName` 51397, `m_currentState : EQuestElementState` 51398, `m_currentCount` 51399, `m_waitForCondition` 51400, `m_saveID` 51401, `m_logInfoState : EQuestLogInfoState` 51402 |
| `QuestRecorder : Recorder` | 51350 | `Save` RVA 0x7080F0 (51386), `Load` RVA 0x708380 (51389) — the bridge between the recorder system and `QuestManager.Save/Load` |

### 1.3 Player progression (ability unlocks, items, map, upgrades)

`PlayerProgressionSubComponent` (dump 120855) owns one `PlayerProgressionSerialized`
(`m_progressionSerialized` 120860) and saves it as a whole module:
`PlayerProgressionSaveData.m_progression` (dump 120843 field 120846), `CreateSaveData` RVA 0xA7E730,
`Save` 0xA7E770, `Load` 0xA7E810 (dump 120920/120923/120926), and the two hand-off calls
`InjectProgressionData(bool _isFromLoading = False)` RVA 0xA7E6A0 (120911) /
`FetchProgressionData` RVA 0xA7E6D0 (120914).

`PlayerProgressionSerialized` (dump 108425) is a bag of typed modules:

| module | dump | fields that matter here |
|---|---|---|
| `m_playerAbilitiesProgressionData` 108430 → `PlayerAbilitiesProgressionData` (108254) | 108257 | `m_unlockedAbilities : List<EPlayerAction>`, `m_newAbilities : List<EPlayerUnlockableAbility>` 108258, `m_hasMapAlreayUnlockedOnce` 108259, `m_isDLC1RestrictionActive` 108260 |
| `m_playerInventoryProgressionData` 108440 → `PlayerInventoryProgressionData` (108311) | 108314 | `m_inventory : List<InventoryItem>`, `m_newItems` 108315, `m_itemLootCount` 108316, reveal flags 108317-108323 |
| `m_playerStoneOfKnowledgeProgressionData` 108432 → 108490 | 108495 | `m_unlockedStoneOfKnowledges`, `m_stoneLevels` 108497 |
| `m_playerUpgradeProgressionData` 108436 → 108539 | 108542 | `m_healthUpgrades`, `m_swordUpgrades`, … |
| `m_playerMapProgressionData` 108438 → `PlayerMapProgressionDataPacked` 108371 | 108374 | `m_subMapsDiscovered : List<string>` |
| `m_playerFocusProgressionData` 108434 → 108273 | 108276 | focus ability slots |

Interface used to push/pull those modules: `IPlayerProgression` (dump 112175) declares exactly
`InjectProgressionData(PlayerProgressionSerialized)` and `FetchProgressionData(PlayerProgressionSerialized)`.
Implementors (dump 116575, 118377, 119526, 120439, 121178, 121331, 121897) include
`PlayerAbilitiesSubComponent` (RVA 0xA23580 inject, 0xA23D10 fetch — dump 116956/116962).

### 1.4 Live ability state (what gameplay reads every frame)

`PlayerAbilitiesStateInfo : BaseStateInfo` (dump 108560) is the per-player runtime state object,
reached by `PlayerAbilitiesSubComponent.StateInfo` (getter RVA 0x739DA0, dump 116685) from
`PlayerComponent.PlayerAbilities` (getter RVA 0xD602D0, dump 179142).

| field | dump | offset | reader |
|---|---|---|---|
| `m_isVisionUnlocked` | 108591 | 0xD8 | `get_CanUseVision` RVA 0x9C4650 (dump 108819) |
| `m_isMinimapUnlocked` | 108589 | 0xCA | `get_IsMinimapUnlocked` RVA 0x9C4420 / `set_IsMinimapUnlocked` 0x9C4430 (108801/108804), `get_CanUseMiniMap` 0x9C4570 (108813) |
| `m_isLanternUnlocked` | 108593 | 0xDA | `get_CanUseLantern` RVA 0x9C45E0 (108816) |
| `m_isClairvoyanceEnabled` | 108587 | 0xC8 | `get_CanUseClairvoyance` RVA 0x9C4490 (108807) |
| `m_hasMapAlreayUnlockedOnce` | 108592 | 0xD9 | map unlock bookkeeping |

These are **plain bool fields** on a long-lived object: no update loop recomputes them, and gameplay
reads them through the `CanUse*` getters. That is why slice 1 uses one of them (§11).

### 1.5 Two other stores, for completeness

* `CodexManager : Singleton<CodexManager>` (dump 27067): `m_unlockedEntries : Dictionary<Guid,
  UnlockedCodexEntryData>` 27071; `Save(ref CodexManager.CodexSaveData)` RVA 0x630250 (27111),
  `Load(ref CodexManager.CodexSaveData)` RVA 0x630650 (27114), data `CodexSaveData` (dump 27054).
* Inventory runtime state `InventoryStateInfo` (dump 31903, `m_inventory 31906`) with
  `InventoryStateInfoSaveData` (dump 31890) and `InventorySubComponent.AddItem(EItemType,int,
  EItemAcquisitionMode)` RVA 0x75CDD0 (dump 58470). Note the same items also live in
  `PlayerInventoryProgressionData` (§1.3), i.e. two physical copies — a future hazard, §10.

---

## 2. How a save load populates those stores, relative to level load

The chain is recorder based, not a single "load the world" call. **OBSERVED** symbols, order
**DERIVED** from the method names and the call sites recorded in `local\level-transition-recon.md`
§1.2 (that note lists the RVAs and the observed call sites for this build).

```
LoadSaveManager.OnTriggerMenuLoad(ESaveSlotType, uint, Action<LoadSaveStatus>)   0x730DD0  (dump 54321)
  → LoadSaveSystem read (async)  →  LoadSaveManager.OnLoading(container, ctx)     0x734570  (dump 54369)
       ├─ DirectToJson.DeserializeType<LoadSaveManager.SaveHelper>(...)      → m_list : List<SceneSave>
       ├─ LoadSaveHelper.PatchSave(SaveHelper)                               0x72DDC0
       ├─ resolve LevelData from SaveHelper.m_levelDataGUID
       ├─ GameFlow.set_WorldStreamingStartSettings(settings)                 0x525C20
       └─ GameFlow.PushState(EGameFlowStateType.Loading = 4)                 0x526480
            → GameFlowStateLoading … WorldStreamingManager.StartWorldStreaming  0x5A59E0
                 → Addressables scene loads → scene objects wake in the new level
                      → LoadComponent.AlkawaAwake/AlkawaStart
                           → LoadSaveManager.NotifyCreation(load, save)      0x736730  (dump 54411)
                           → LoadSaveManager.RequestLoad(load, save)         0x736630  (dump 54408)
                                → LoadComponent.TriggerLoad(Savable.Context, List<EntityDataFrame>)
                                                                             0x72D4E0  (dump 53996)
                                     → Recorder.Load(...) → Savable.Load(...)
                                        → QuestManager.Load  0x702850  /  QuestManager.LoadInternal 0x702EB0
                                        → CodexManager.Load  0x630650
```

`LoadSaveManager` keeps the deserialised world in `m_data : Dictionary<int, SceneSave>` (dump 54191),
and `SceneSave` (dump 54528) maps `m_sceneGUID` 54532 → `m_entities : List<EntitySave>` 54533;
`EntitySave` (dump 54487) holds `m_frames : List<EntityDataFrame>` 54490 and the
`m_objectGUID` 54491 key.

Two consequences that the sync design must respect:

1. **Scene-scoped restore happens while the level streams in, not before it.** `LoadComponent.
   TriggerLoad` runs when the scene object wakes, so a story value that belongs to a level is only
   restored once that level is loaded. Quest state is restored through the recorder path, and
   `QuestRecorder` is the recorder that bridges to `QuestManager.Load` (**DERIVED**: the dump has no
   call graph, so the `QuestRecorder.Load` → `QuestManager.Load` edge is inferred from the two
   signatures and the class hierarchy).
2. **Player progression is a separate module**, written/read by
   `OnLoadingProgression` RVA 0x736350 (dump 54399) into handler `m_handlerProgression` 54193 with
   the module name `"Progression"` (54229/54235), and applied to the player through
   `PlayerProgressionSubComponent.Load` → `InjectProgressionData` (**DERIVED**). That means a
   progression effect and a scene effect land at *different* moments in the load. A single
   "story snapshot" cannot be applied at one instant during a level change.

`LoadSaveManager.IsLoadingSaveData` (property 54257, getter 0x72E7D0) and
`HasSaveRequestInProgress` (dump 54330, RVA 0x731640) are the two flags that say "a load or save is
in flight". Both must be false before any effect is applied.

---

## 3. Effect vocabulary for this game

An effect is one primitive. The vocabulary is the union of what the quest/runtime stores above can
express, each with exactly one written merge rule (playbook §4, §9). `StoryEffectKind`
(`src\PopCoop.Core\StoryEffects.cs`) implements the first three; the rest are the next kinds to
append, in order, when a real script is surveyed.

| # | effect | Core kind | game primitive | dump citation |
|---|---|---|---|---|
| 1 | `ability.<name>` | `Flag` (OR) | `PlayerAbilitiesStateInfo.m_isVisionUnlocked` / `m_isMinimapUnlocked` / `m_isLanternUnlocked` | 108591, 108589, 108593 |
| 2 | `quest.<guid>.stage` | `Stage` (max) | `QuestElement_Base.State` (`EQuestElementState`) | 50289, `EQuestElementState` 50266 |
| 3 | `quest.<guid>.outcome` | `FirstWins` | mutually exclusive quest end (success/fail) recorded in `QuestSaveData.m_questElementsFlatList` | 51444 |
| 4 | `objective.text` | next kind | `QuestManager.m_mainObjectiveDescription` (`UISmartLocId`) | 51064 |
| 5 | `quest.<guid>.counter` | `Stage` (max) | `QuestElementSaveData.m_currentCount` | 51399 |
| 6 | `item.add.<itemType>` | next kind (delta) | `PlayerInventoryProgressionData.m_inventory` / `InventorySubComponent.AddItem` 0x75CDD0 | 108314, 58470 |
| 7 | `codex.<entryGuid>` | next kind (OR) | `CodexManager.m_unlockedEntries` | 27071 |
| 8 | `worlditem.<EWorldItem>` | next kind (OR) | `QuestManager.m_worldItems` | 51071 |
| 9 | `upgrade.<stat>` | `Stage` (max) | `PlayerUpgradeProgressionData.m_healthUpgrades` … | 108542 |

Rules carried over from the playbook: **deltas for numbers** (rows 6), **names not indices** (use
`QuestSaveData.m_GUID` 51436 and `QuestElementSaveData.m_elementName` 51397 as the key material, never
`m_saveID` 51401 or an array index), and **append-only kinds** with a version bump.

The symbolic name is hashed once into a stable key with the existing
`PopCoop.Core.EntityKey.Fnv1a64` (see `StoryState.KeyOf`), so both machines derive the same 64-bit
key without negotiating it. Key 0 is reserved as "no key".

---

## 4. Ownership model

| state | authority | why |
|---|---|---|
| quest stage, quest outcome, objective text, counters | **host only** | `QuestManager.ValidateQuest` (0x705DD0) runs `QuestElementState.OnEnter` actions (`OnEnter` 0x6F6670, `StartActions` 0x6F6920): items, teleports, GPE toggles, notifications. Running it twice duplicates rewards and double-drives triggers. |
| ability unlock, map unlock, upgrades, codex entries | **host only** | these are the results of the same quest steps; they are monotonic |
| the journal / objective panel / notification banners | **per client display** | derived from the stores; each machine may draw its own UI, but the values behind it are host-authoritative |
| player position, animation, combat, own inventory consumption | **each client owns its avatar** | out of scope here (other lanes) |
| save file | **per machine** | never written by this lane; `LoadSaveManager.AskForSave` (0x732950) is called by the game's own `InteractiveElementLogic_Save` (`local\interaction-recon.md` §1.4) |

An incoming effect is applied as **data**, never as a trigger: write the field the game itself reads
(§1.4, §1.1), do not call `ValidateQuest`, `AddQuest`, `TryToEnterNewState`, `UnlockAbility` or
`AskForSave`. This is the "set without running result scripts" requirement of playbook §7.

---

## 5. Transactions, numbering and epoch

* The host numbers every accepted effect with a dense, growing `seq` (`StoryEffect.Seq`, starting at
  1) and one `epoch`.
* `StoryState.Accept` (Core) applies strictly in order: `seq == last+1` applies and drains any
  buffered run; `seq <= last` is a duplicate; a gap is buffered (bounded, oldest dropped at the
  limit); an older `epoch` is dropped and a newer one rebases.
* Epoch source: the transport's connection epoch, folded together with a local world-generation
  counter — `EpochOf(connectionEpoch) = (connectionEpoch & 0xFFFF) * 1000 + worldGen`
  (`StorySync.EpochOf`). `connectionEpoch` comes from `NetPeer.ConnectionEpoch`, already used by
  `NetSession` at `src\PopCoop.Loader\NetSession.cs:625`. `worldGen` increments on a local level
  change, capped at 999.
* A level change keeps `seq` monotonic and only moves `worldGen`; that is deliberate, because a
  client that missed the change would otherwise see the new `seq = 1` as a duplicate (§10, failure 6).
* Rewind (host loads an older save): host sends the reset marker (interaction action 21) carrying
  its current `seq`; the client calls `StoryState.Resume(epoch, seq)` and then takes the baseline.
  `StorySync` exposes the handler but does not yet send the marker automatically (§13).

### Transport

Slice 1 reuses the existing interaction packet and therefore does not touch `NetPeer.cs`:
`InteractionState { ulong Key; byte Action; int Value }` (`src\PopCoop.Net\NetPeer.cs:38-50`).

| action | meaning | key | value |
|---|---|---|---|
| 20 | one flag effect | effect key | `StoryWire.PackFlag(seq, value)` = `(seq & 0xFFFF) << 16 \| value` |
| 21 | rewind marker | 0 | host's current `seq` |

`shortcut: 16-bit sequence and a one-bit payload; widen this (and the action) before sending stage
numbers, counters or ids through the interaction packet.` The full `int` payload stays in the Core
record and in `StoryEffectCodec` (28-byte envelope: magic `0x53`, version 1, kind, key, value, seq,
epoch, FNV-1a 32 checksum) for the next transport.

Actions 20/21 are deliberately **not** in `NetSession.IsNetworkOnlyAction`, so they follow the
existing deferred path and are applied only after the stable window (§9), not in the pre-gate drain.

---

## 6. Echo guard

Applying a remote effect must not look like a local change that the capture step then republishes.

* `StorySync._applying` is set around the field write (`ApplyVision`) and the capture step returns
  early while it is set, counting `echo`.
* `_lastCaptured` records the value this machine last published or applied, so a write that does not
  change the value publishes nothing.
* The OR merge rule is the second net: a client that already has `true` cannot publish a `false`.
* Clients never publish at all (`StorySync.Tick` returns unless `NetSession.IsHost`), so a client's
  local divergence stays local.

Verified in the harness for the pure part (`StoryState` merge/duplicate tests). The in-game echo
counter is **UNKNOWN** until a two-client run (§13).

---

## 7. Merge policy

| kind | rule | why |
|---|---|---|
| `Flag` | OR | story flags are sticky: once a quest gives an ability, no later effect may take it away |
| `Stage` | maximum | a quest never goes backwards by accident (playbook §9) |
| `FirstWins` | first committed value wins | mutually exclusive outcomes (quest success vs fail, one of two endings) |
| numbers that are not monotonic (items, currency) | delta, applied once per seq | the next kind to add; absolute values would duplicate on resend |

A `Merged` result still consumes the sequence number: the log stays dense, and the client's
high-water mark stays honest.

---

## 8. Late join, reconnect, baseline

* `EnsureEpoch` runs on every stable tick. When `connectionEpoch` changes, both sides rebase to a
  fresh epoch and the host sets `_baselinePending`.
* On the next stable tick the host sends one effect per tracked key (`StoryState.Snapshot`),
  numbered after the current `seq`. `StorySync.SendBaseline` logs `story: baseline sent, N key(s)`.
* A level change also sets `_baselinePending`, which repairs effects lost to the deferred-queue
  clear (§10, failure 3).
* Fresh join with a different save is **not** solved here: the playbook's summary/diff baseline
  (§10 of the page) needs the (key, hash) exchange and is out of scope for slice 1 (§13).

---

## 9. Safe application point

The existing Tick design is the reference and is kept unchanged:

| gate | source | meaning |
|---|---|---|
| `GameFlow.HasActiveState && GameFlow.ActiveGameFlowState != EGameFlowStateType.InGame` → return | `src\PopCoop.Loader\NetSession.cs:591`, `GameFlow.get_ActiveGameFlowState` RVA 0x525D60 (dump 548788), `EGameFlowStateType` dump 549524 (`Loading=4, InGame=5, Cutscene=6, ChangingLevel=17`) | never touch the world in Loading / Cutscene / ChangingLevel / Respawn |
| `Interactables.InSceneTransition` or frame time > 0.15 s → return | same file :599 | 12 s transition settle (`Interactables.BeginSceneTransition(12.0)` at :534) |
| `_stableTicks++ < 15` → return | same file :611 | 15 stable frames before any object work |
| deferred interaction drain | same file :614-619 | where a remote story effect is applied |
| `StorySync.Tick()` | inserted after the drain, same file | host sampling and baseline, i.e. only after all gates above |

Game methods that independently signal a safe point (**OBSERVED** symbols):

| signal | RVA | use |
|---|---|---|
| `WorldStreamingManager.IsIdling` | 0x5A4B30 (dump 567859) | no streaming work queued |
| `WorldStreamingManager.IsStreamingReady` | 0x5A4B00 (dump 567850) | streaming online |
| `WorldStreamingManager.CurrentState` / `EStreamingManagerState` | 0x5630A0 (dump 567839), enum 567434 (`EStarted=20, EIdle=30`) | the state the game's own teleport path requires |
| `SceneController.HasPendingTask` | 0x58F1E0 (dump 564615) | a scene load/unload is in flight |
| `GameFlowEventManager.OnPlayerAfterEnterLevel` | field +0xC8 (dump 548932) | level entered and fired after the streaming completion |
| `GameFlowEventManager.OnTriggerGameFlowState` | field +0x120 (dump 548943) | every flow push/pop |
| `GameFlowState.OnStateChanged` | static field +0x0 (dump 549565) | same, from the state objects |
| `LoadSaveManager.IsLoadingSaveData` / `HasSaveRequestInProgress` | 0x72E7D0 (54257) / 0x731640 (54330) | never apply into a load or save |

The implemented path uses the first four lines of that table implicitly (it is inside the stable
window) and does not add a second gate, so there is exactly one place that decides "safe".

---

## 10. Failure modes

| # | hazard | evidence | mitigation in this design |
|---|---|---|---|
| 1 | **Blind write into the wrong object.** Writing a quest/GPE/ability field on a client whose scene or player object belongs to another level, or during streaming, hits a stale or recycled native pointer. | `local\interaction-apply-audit.md` §1.4/§3: deferred re-triggers 3.9 s and 10.1 s after the action; `local\drive-crash-recon.md` §0: the fatal runs are silent native exits, no managed exception, no WER entry | apply only inside the stable window (§9); read the target object immediately before the write; log before/after; do nothing when the object is missing (`_applyMissing`) |
| 2 | **Double-trigger of quest/cutscene/save logic.** A replayed `ValidateQuest` re-runs `OnEnter` actions; a replayed save IE calls `LoadSaveManager.AskForSave` twice. | `QuestElementState.OnEnter` 0x6F6670 / `StartActions` 0x6F6920 (dump 49878/49902); `InteractiveElementLogic_Save.TriggerLogic_Internal` 0x97D120 calls `AskForSave` (`local\interaction-recon.md` §1.4, call site 0x97D179); the crash run correlated with a *second duplicate remote Checkpoint apply* (`local\interaction-apply-audit.md` §0 point 3, §3.4) | never call those methods; effects carry data only; seq dedupe rejects the second copy; no Harmony detour on any gameplay method |
| 3 | **Replay during streaming / mid-transition.** Effects applied while a scene is activating can land in the unloaded scene. | `src\PopCoOp.Loader\NetSession.cs:567-570` ("applying it mid-stream is the documented silent-hang trap"); `LevelTravel.cs:48-49` ("pushing a Loading state on top of a cutscene/loading state hangs the client") | deferred queue + 12 s settle + 15 stable frames + InGame gate; baseline resend after a level change repairs drops (deferred queue is cleared on level change, `NetSession.cs:543-548`) |
| 4 | **Save desync.** Client holds an effect the save does not (or the reverse), so the next save writes a different world. | `PlayerProgressionSaveData.m_progression` (120846) is written from whatever the subcomponent holds; `LoadSaveManager.AskForSave` 0x732950 is game-driven | slice 1 writes only a runtime field that is *not* in the save frame (§11) and never triggers a save; the persistent store change is a separate, later slice (§13) |
| 5 | **UI / quest log differences.** The journal is derived from state, but banners and notifications are fired by the quest step, not by the state write. | `QuestManager.EnableNotifNewOrCompletedQuest` 0x706270 (dump 51267), `m_OnQuestNotifUI` 51057; `QuestLogEntry` reads state, `GatherQuestLogEntries` 0x706A90 | accepted for slice 1: a client applies a value and shows the resulting UI state, but gets no banner. Documented limit; a later kind can carry a display-only hint |
| 6 | **Sequence reset mistaken for duplicates.** If `seq` restarted per level, a client that missed the level change would treat the new `seq = 1` as `<= last`. | `StoryState.Accept` (`seq <= _lastSeq` → `Duplicate`) | `seq` is monotonic per connection; only the epoch's world generation moves on a level change |
| 7 | **Unbounded buffering.** A permanent gap grows the pending map. | Core: `_pending` bounded to 256, oldest dropped and counted `rejected` | counters visible in `story read`; `rej > 0` means the transport lost something the buffer could not hold |
| 8 | **Two physical copies of the same state** (inventory in `PlayerInventoryProgressionData` *and* `InventoryStateInfo`; quest state in `QuestManager` *and* `QuestSaveDataFrame`). | dump 108314 vs 31893; 50287 vs 51444 | effects name one store and one field; the later inventory slice must decide which copy is authoritative and repair the other, not write both blindly |
| 9 | **Client-side scripts still run.** Applying a value does not stop the client's own quest update loop from advancing on local triggers. | `QuestManager.AlkawaUpdate` 0x700BE0 (dump 51102), `QuestsContainer.UpdateQuests` 0x6FEC90 | slice 1 uses a field no quest step writes, so this cannot fire. Suppressing client quest scripts is required before any quest-stage effect (playbook §7) and is **not implemented** (§13) |

---

## 11. Implemented slice 1: the ability `Vision` flag

### 11.1 The symbol

| item | value | citation |
|---|---|---|
| story meaning | ability unlock, `EPlayerUnlockableAbility.Vision = 23` | dump 165503 (enum 165476) |
| persistent store (host truth) | `PlayerAbilitiesProgressionData.m_unlockedAbilities : List<EPlayerAction>` | dump 108257 |
| **applied field** | `PlayerAbilitiesStateInfo.m_isVisionUnlocked : bool`, offset 0xD8 | dump 108591 |
| object path | `PlayerComponent.PlayerAbilities` (RVA 0xD602D0, 179142) → `PlayerAbilitiesSubComponent.StateInfo` (RVA 0x739DA0, 116685) → field | dump 178953, 116647 |
| game reader | `get_CanUseVision` RVA 0x9C4650 | dump 108819 |
| game unlock path (never called here) | `PlayerAbilitiesSubComponent.UnlockAbility(EPlayerUnlockableAbility, bool, bool, float)` RVA 0xA1EAB0; cutscene step `UnlockAbilityStep.Play_Internal` 0xAE9530 | dump 116791; 131310 |
| ability id → action mapping table | `PlayerAbilitiesConverter.UnlockableActionToPlayerActions` | dump 165547/165550 |

Why this field is a legitimate apply target and not a blind write:

* it is a **named public bool field** in the dump (offset 0xD8), so the write needs no offset guess;
* the dump shows a **reader on the gameplay side** (`get_CanUseVision`), i.e. the value is consumed
  after the write, not stored and ignored;
* it is **not** part of `PlayerProgressionSaveData` (§1.3), so slice 1 cannot corrupt a save;
* nothing in `PlayerAbilitiesSubComponent`'s update path is known to recompute it (`UpdateLanternActivation`
  0xA1E2D0 is the only related updater and it reads rather than resets — **DERIVED**).

### 11.2 Where the sender detects it

Host side, inside the stable window, no hook: `StorySync.Capture()` reads
`state.m_isVisionUnlocked` once per stable tick and compares it to `_lastCaptured`. On a change the
effect is numbered and sent. This is a poll on a bool, not a Harmony detour, so no gameplay method
is patched (coordinator constraint) and the game keeps running its own logic untouched.

### 11.3 Where the receiver applies it

`NetSession.ApplyInteraction` routes action 20 to `StorySync.ApplyRemote`, which is called from the
deferred drain (§9). It rebuilds the `StoryEffect`, feeds `StoryState.Accept`, and only on
`Applied` writes the field:

```
var before = state.m_isVisionUnlocked;
state.m_isVisionUnlocked = flag;
var after = state.m_isVisionUnlocked;
Diag.Log("story: client applied vision " + before + "->" + after + " seq=... epoch=...");
```

If the local ability state is missing the write is skipped and counted (`missing=`), and the
sequence number is not consumed, so the log shows why nothing happened.

### 11.4 What is still a guess

* Whether `m_isVisionUnlocked` alone is enough for the *ability* to be usable, or whether the
  `Ability` object also needs to be enabled through `InjectProgressionData` (0xA23580). The dump
  shows the field is read, not that it is sufficient. **UNKNOWN**; step 4 of the test below answers it.
* Whether the minimap/vision HUD listens to a change event rather than polling the field. No listener
  is named in the dump around the field. **UNKNOWN.**
* Whether the client's own story step would later set the same field to `false`. Nothing in the dump
  shows a writer that clears it. **UNKNOWN.**
* The exact `EPlayerAction` that `m_unlockedAbilities` stores for `Vision` (the mapping goes through
  `PlayerAbilitiesConverter`, whose dictionary contents are runtime data). **UNKNOWN**, and the
  reason the persistent store is not written in this slice.

---

## 12. Live test procedure (two clients)

This lane did not run the game. Everything below is for the coordinator.

### 12.1 Setup

1. Both installs launch with `POPCOOP_STORY_SYNC=1` set in the environment (a new variable, same
   pattern as `POPCOOP_NO_ACTORS` etc.: `src\PopCoop.Loader\Plugin.cs`).
2. Both load the same save slot and end up in the same level, connected, `flow` reports
   `InGame`, and the pair stays stable for at least 15 frames (the Tick gate).
3. Sanity check the gate is off by default: with the variable **unset**, `story read` must print
   `sync=off` on both machines and `story set vision 1` must change only the local machine.

### 12.2 Baseline read (both machines)

```
story read
```

Expected shape on both (fields, not byte-exact):

```
story: sync=on role=host peer=up epoch=<n> seq=0 applied=0 merged=0 dup=0 stale=0 buf=0 rej=0 sent=0 missing=0 echo=0 | vision field=<0|1> tracked=none
story: sync=on role=client peer=up epoch=<n> seq=0 applied=0 merged=0 dup=0 stale=0 buf=0 rej=0 sent=0 missing=0 echo=0 | vision field=<0|1> tracked=none
```

Record both `vision field=` values; they must be equal before the test starts. If the client already
has `1`, pick another flag or use a save where it is `0`.

### 12.3 Drive the effect

On the **host**:

```
story set vision 1
```

Expected host: `vision 0->1 sync=on host`, then on the next stable tick the diag log
`story: sent 'vision' key=0x… value=1 seq=1 epoch=… ok=True`.

Expected client diag log: `story: client applied vision 0->1 seq=1 epoch=…`.

### 12.4 Both-clients-equal readback

```
story read
```

Expected on **both**: `vision field=1`, `tracked=0x<same key>=1`, and
`applied=1 seq=1` on the client, `sent=1 seq=1` on the host. The 16-hex key must be identical on
both machines; that is the check that the symbolic name hashed the same way.

### 12.5 Idempotence and merge (still both machines)

1. Host: `story set vision 1` again → no new send (`sent` unchanged); the local write is a no-op.
2. Host: `story set vision 0` → host's `vision field` becomes `0`, but the published value stays `1`
   (`merged` increments on the host, no packet). Client's `vision field` stays `1`. This is the OR
   rule working as designed; if the client goes to `0` here, the merge rule is broken.
3. Host: `story set vision 1` → publishes seq 2 (`merged`, no value change on the client).

### 12.6 Streaming / cutscene gate

With the host in `InGame` and the client entering a cutscene or a level transition:

1. Host: `story set vision 1` (from `0`).
2. Immediately on the client: `story read` → `vision field` still `0`, `buf=1` or `applied=0`.
3. When the client is back `InGame` and stable: `story read` → `vision field=1`, `applied=1`.

If the client's value changes *during* the cutscene, the application point is wrong and the change
must be reverted before shipping.

### 12.7 Stop conditions

Stop and report on: client process exit or hang; `missing > 0`; `rej > 0`; `vision field` never
equal on both sides after step 12.4; a save prompt or save write appearing during the test.

---

## 13. Unknowns / not proven in this lane

1. **No runtime test was run.** Slice 1 is compiled against the real interop assemblies and the
   pure core is covered by 27 passing asserts (see §14), but no game process was launched.
2. **Sufficiency of `m_isVisionUnlocked`.** The dump shows the reader, not that the ability becomes
   usable. If the ability object still needs enabling, the next step is the game's own load-path call
   `PlayerAbilitiesSubComponent.InjectProgressionData(PlayerProgressionSerialized)` (0xA23580) with a
   progression object holding the mapped `EPlayerAction` — unverified, and it may fire ritual/UI
   side effects (`m_displayRitual`, `AbilityUnlockEventParameters` dump 36402).
3. **No quest-stage effect yet.** A stage effect needs (a) the client's own quest scripts suppressed
   (playbook §7), and (b) proof that `QuestElement_Base.State` is not recomputed by
   `QuestElementState.OnUpdate` (0x6F69C0) / `InternalStatesUpdate` 0x6F9D50 on the next tick.
   Read-only RE on `QuestManager` (`out\dump\dump.cs:51024-51140`) notes `m_canUpdate` (+0x88),
   `m_debugApplyPatch` (+0xB4, separate from update gating), and `m_isPlayerInWorld` (+0x138) around
   `AlkawaUpdate` (RVA 0x700BE0), while `m_eventListener` (+0x80 / `StartListening` 0x701680) and
   `ValidateQuest` (0x705DD0) remain independent; no client suppression hook has been proven or
   written, so only `ability.vision` is live.
4. **No persistent-store write.** `m_unlockedAbilities` (108257) is the save-side truth; writing it
   needs the `InjectProgressionData` path and a decision on save authority (see
   `docs/save-authority.md`). Out of scope deliberately.
5. **World rewind handling is implemented but not driven.** `StoryState.Resume` and the action-21
   handler exist and are unit tested; nothing sends action 21 automatically when the host loads an
   older save.
6. **Baseline for a client with a different save file** (playbook §10 summary/diff) is not
   implemented; slice 1 assumes both peers start from the same slot state.
7. **Echo guard is defensive.** Only the host publishes, so a client cannot echo; the counter is
   there for the case where a machine changes role mid-session, which is untested.
8. **The 16-bit `seq` and 1-bit payload** in `StoryWire` are a transport compromise. Fine for one
   bool, insufficient for stage numbers/ids; widen before kind #2.
9. **No ack/resend.** Send failure only sets `_baselinePending`, which repairs on the next stable
   tick; there is no per-transaction retransmit or acknowledgement (playbook §5). The baseline resend
   is a snapshot, not a reliable log.
10. **Notification/banner parity** (failure 5) is accepted, not solved.

---

## 14. Code map and verification state

| file | content |
|---|---|
| `src\PopCoop.Core\StoryEffects.cs` | `StoryEffectKind`, `StoryApplyResult`, `StoryEffect`, `StoryEffectCodec` (28-byte envelope + checksum), `StoryState` (ordering, gap buffer, dedupe, epoch, merge rules, counters, `Resume`, `KeyOf`), `StoryWire` (16/1-bit packing) |
| `tests\PopCoop.Core.Tests\StoryEffectsTests.cs` | round trip, every-prefix truncation, every-byte corruption, unknown kind, key/seq validation, stable keys, in-order apply, duplicate, gap+buffer+drain, OR merge, max merge, first-wins, stale epoch, epoch rebase, `Rebase`, `Resume`, bounded buffer, snapshot, wire packing |
| `src\PopCoop.Loader\StorySync.cs` | host poll/capture, baseline, client apply, echo guard, counters, `story read` / `story set` |
| `src\PopCoop.Loader\Plugin.cs` | `StorySyncEnabled` from `POPCOOP_STORY_SYNC=1` |
| `src\PopCoop.Loader\NetSession.cs` | route actions 20/21 to `StorySync.ApplyRemote`; call `StorySync.Tick()` after the deferred drain (inside the stable window); two read-only accessors |
| `src\PopCoop.Loader\CommandRouter.cs` | `story` command |

Verification actually performed in this lane:

* `StoryEffects.cs` + `StoryEffectsTests.cs` compiled with Roslyn (`csc.exe`, C# latest, .NET 8
  reference assemblies) together with an assertion shim that runs every `[Fact]`/`[Theory]`:
  **pass=27 fail=0**.
* All of `src\PopCoop.Loader`, `src\PopCoop.Core`, `src\PopCoop.Bridge`, `src\PopCoop.Net` compiled
  with the same `csc.exe` against `C:\popcoop-game\BepInEx\core` and
  `C:\popcoop-game\BepInEx\interop` (the exact assemblies the project references): **0 errors**.
  This is what proves the field name `m_isVisionUnlocked`, the path
  `PlayerComponent.PlayerAbilities.StateInfo`, and the `PlayerAbilitiesStateInfo` type are real and
  spellable from the mod.
* No `dotnet` SDK is installed on the build machine (`dotnet --list-sdks` is empty), so `dotnet
  build` / `dotnet test` could not be run and the committed xunit project was not executed by
  xunit itself; the shim ran the same test file.
