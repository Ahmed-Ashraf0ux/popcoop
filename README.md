# PopCoop — co-op for Prince of Persia: The Lost Crown

Two players, one world. This is the installer and the current state of the mod.

**Status: early.** Player 2 exists, renders, is tinted, moves under physics, and plays the game's
own idle/walk/run locomotion animation with skeletal facing (mirror) flipped from the peer's
movement direction. Player transforms, movement input and player-action interactions (levers and
other interactive elements) cross the network (including under packet loss via 3x retransmit +
dedupe), and chest completion is host-authoritative. Level changes sync through the host,
including client-initiated ones; a WorldPortal route is verified end-to-end (`CIT_LOW_02` ->
`CIT_LOW_11`) with both peers alive and synced for 10 s after the `0x3` finalizer fix. AI/combat
actor streaming has a verified wire, and remote enemies render through a visual-only scene clone or
a procedural capsule fallback. Hit events apply position-matched damage on both peers behind
`POPCOOP_HIT_EVENTS=1`. Story sync (`POPCOOP_STORY_SYNC=1`) captures the six ability flags, every
unlockable ability and quest stage progression on the host, suppresses quest ticking on the client
and applies the effects there; the story epoch and sequence are host-authoritative. Inventory is
per player by default (each machine's character sheet); `POPCOOP_SHARED_INVENTORY=1` shares it. Conversation and cutscene playback is shared by replaying the triggering
interactive element on the peer, with host-driven line advancement. The save path is a staged
import, a read-only save-authority sidecar (baselines, backups, metadata exchange) and a
hash-verified `save pull` content transfer over a TCP side channel; a pull keeps this machine's
character sheet and restores it after the imported story save loads. The live save is never
written in-session. Do not expect a playable co-op campaign.

## Requirements

- Prince of Persia: The Lost Crown, build `1.4.3+TU16.421692.3046900`
  (exe SHA-256 `447BC0A6FB6B36E70F23DE9B6E9E4D8DDE128C2EA1427E93F69AC6B4997B0ED8`).
  Both players need this exact build.
- Windows 10/11 x64.
- .NET 6 runtime comes bundled with BepInEx below; nothing global is installed.

## Build from source

1. Install BepInEx **6.0.0-pre.2** into the game and launch it once, so `BepInEx\interop` exists.
2. Build the plugin with the game folder (the loader references BepInEx and the interop assemblies):
   ```powershell
   dotnet build src\PopCoop.Loader -c Release -p:GameDir="C:\Games\Prince of Persia - The Lost Crown"
   dotnet build src\PopCoop.Launcher -c Release
   ```
3. To build the friend package, put `BepInEx-Unity.IL2CPP-win-x64-6.0.0-pre.2.zip` in
   `toolsepinex-pre2\` and run `build-release.ps1` (the `tools\` folder is not tracked).

## Install

**For a friend (release package):**

```powershell
powershell -ExecutionPolicy Bypass -File build-release.ps1 -Version 0.1.0
```

Send `release\PopCoop-0.1.0.zip`. The friend extracts it and runs **`PopCoop.Launcher.exe`**;
on first run the launcher asks for the folder containing `TheLostCrown.exe`, installs the bundled
BepInEx **6.0.0-pre.2** and the mod itself, then shows the Host/Join screen. No terminal, no
installer script, no extra download. See [PACKAGING.md](PACKAGING.md).

**From this repo (BepInEx already installed):**

```powershell
.\install.ps1 -GameDir "C:\Games\Prince of Persia - The Lost Crown"
```

The installer backs up `BepInEx\config\BepInEx.cfg` before touching it and writes `popcoop`
config in its own folder. On a fresh folder where BepInEx has never run, it creates
`BepInEx.cfg` with `UnityLogListening = false`; without that the IL2CPP chainloader dies in
Il2CppInterop on this build. BepInEx **6.0.0-pre.2** is the working pin (`be.793` fails).
Uninstall with `.\install.ps1 -GameDir <dir> -Uninstall`.

## Play

Both players run the game and the mod. One hosts:

```
net host 27015
```

The other joins:

```
net join <host ip> 27015
```

Commands are typed into the BepInEx console, or sent over the bridge (see below). The
handshake refuses to connect if the two installs differ: it compares the game version, the
IL2CPP metadata hash and the Addressables catalog hash.

`net enemies on` makes the host stream nearby AI transforms. `net aiscan` lists what the
current scene has. `net animstate` reports the remote body's animation state. `net proxies
on|off|status` enables the remote-enemy proxy pump (it tracks wire actors and renders a visual-only
scene clone, or a procedural capsule when no safe template exists).

## Launcher (optional)

`src\PopCoop.Launcher` is a small WPF launcher (no extra runtime beyond .NET 8) that starts the
game, connects the mod bridge, hosts or joins a session, shows live status and can pull the host's
save.

```powershell
dotnet build src\PopCoop.Launcher -c Release
.\src\PopCoop.Launcher\bin\Release\net8.0-windows\PopCoop.Launcher.exe
```

- **Host:** pick the install, choose **Host**, press **Play**. Share the address shown (or use
  **Use Steam** below).
- **Join:** choose **Join**, enter the host address, press **Play**.
- **Steam (Spacewar, AppID 480):** tick **Use Steam**. The host presses **Play** to create a
  friends-only Spacewar lobby; **Invite** opens the Steam invite dialog, and **Copy** shares the
  lobby id. The joiner accepts the Steam invite or pastes the lobby id (leave it blank to find a
  friend's lobby), then presses **Play**. Accepting an invite while PopCoop is open switches the
  launcher to Join + Steam and starts joining automatically; if PopCoop is closed, Steam may try
  to launch Spacewar instead, so start PopCoop first. If the Steam invite dialog does not appear
  (a WPF app is not always hooked by the overlay), use **Copy** and send the lobby id. Packets
  ride Valve's relay: no IPs, no port forwarding, no VPN. Steam must be running and signed in on
  both PCs. Both players show as "playing Spacewar" — expected for AppID 480.
- **Save:** **Backup** runs `save backup`; **Pull host save** runs `save pull <host> <port+1>` and
  stages the host's slot for the next start. Save transfer is TCP and is **not** relayed by the
  Steam path; use a VPN/direct route for that button.
- **Look:** the palette is sampled from the game's battlefield (ember, sand and gold over
  near-black) and the hero uses an original Persian girih/sun/dune composition. **Use artwork**
  loads your own screenshot as the hero and stores the path locally; the launcher ships no
  extracted game art. Right-click the button to clear it.
- Publish a self-contained single file for a friend with:
  `dotnet publish src\PopCoop.Launcher -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true`

### Playing across town

The friend needs a route to the host. Best first:

1. **Steam relay (recommended, built in).** Tick **Use Steam**; the launcher creates/joins a
   friends-only Spacewar lobby and moves the mod's UDP over Valve's relay. No IPs, no router
   changes, works behind CGNAT. Steam must be signed in on both PCs.
2. **Tailscale or ZeroTier.** Install either on both PCs, join the same tailnet/network, and use
   the host's virtual address (the launcher detects both).
3. **Port forwarding.** Forward **UDP 27015** (game) and **TCP 27016** (save) to the host, then
   join the public IP. This fails on CGNAT/mobile ISPs.

## What works, honestly

| Feature | State |
|---|---|
| Second hero body | works: cloned, tinted, physics-driven, follows remote snapshots |
| Remote body locomotion animation | works: idle/walk/run plus skeletal facing (mirror) driven from the peer's movement input; verified with two clients |
| Content fingerprint handshake | works, unit-tested |
| Player transform + input replication | works, verified with two live clients |
| Enemy transform replication (legacy type 5) | wire exists and is exercised with a synthetic harness; real AI uses the actor wire (type 7) |
| AI/combat actor streaming | works: actor wire (type 7: stable entity key, transform, yaw, health, alive) streams real `AIComponent`s from the host to the peer; verified two-client with four real Kushanwarrior AI spawned by the KIN_BAT_02 tutorial spawner (plus a synthetic harness mode). Rendering remote enemies and combat authority are not implemented yet |
| Interaction sync (levers and other player-action interactive elements) | works in-game: local `TriggerLogic` is detected and replayed on the peer (toggle-GPE lever verified both directions); system/flow interactions (checkpoints, portals, conversations) are deliberately not replayed |
| Direct GPE (door/mechanism) activation | works: polled activation-state detection is forwarded and replayed (`ToggleGPE_External`) on the peer |
| Chest/pickup apply in real levels | works on the current Tick: levels load (`level goto`), a real mystery chest completion is applied on the peer, and chest completion is host-authoritative (client requests it; peer applies state only, so loot is not rolled twice). Verified with two live clients on `1abb977` |
| Late join / reconnect world-state replay | works: host replays IE states + GPE activation states on (re)connect; peer applies them. One host-freeze flake was seen at client disconnect; the rerun passed |
| Level transitions | host-initiated and **client-initiated** level changes sync through the host (client sends a request, host loads and broadcasts; a 10 s host heartbeat repairs missed changes); verified both directions via `level goto`. WorldPortal activations are routed through the host too (action 16): client request, host load and both arrivals are verified (`CIT_LOW_02` -> `CIT_LOW_11`), and the clean post-`0x3`-fix `GameHarness` re-test passes with both peers alive, connected and in `CIT_LOW_11` for 10 s. `NetSession.Tick` gates every game-object access behind a stability window (12 s scene settle, 15 stable frames); gameplay interactions also wait for that window |
| Remote-enemy rendering | works: actor wire (type 7) feeds a pooled proxy model that clones a visual-only scene AI object, or falls back to a procedural capsule when no safe template exists; `net proxies on\|status` reports mode, template and track counts. Proxies are display-only and safe to drop on level change |
| Enemy health/death/position sync (host-authoritative) | works: both peers stream local AI state; the peer applies the lower HP, hides enemies reported dead, and the client lerps its AI to the host's position/yaw. Verified two-client: client damage appears on the host, a client kill drops both sides 4->3, max actor distance 0.2 m |
| Remote player animations | works: the snapshot carries the local `EPlayerAnims` value; the peer plays jumps, dodges and attacks on the clone once per change (locomotion stays on the moveX buckets). `net animstate` shows `remoteAnim=`. Verified with two clients (A `AttackCombo01` -> B clone `AttackCombo01`). Display only: the clone's attack does not deal damage |
| Player death/respawn visibility | works: the local player's HP crossing zero sends a network-only action; the peer hides the cloned body and shows it again on respawn. Verified with two clients (findplayer count 2 -> 1 -> 2). Health pools are still per player, not shared |
| Combat hit events (opt-in) | works with `POPCOOP_HIT_EVENTS=1`: an observed local AI HP drop sends type 8 (actor position, attacker role id, damage, result HP, alive, epoch/seq); the peer position-matches at 4 m and applies min(local, reported) HP. Verified both directions with two clients: client hit appears on the host (`combatApplied=1`, trace `Applied`), host hit on the client. Flag defaults off; HP streaming remains the fallback |
| Dialogue and cutscene playback | works: conversation/cutscene `TriggerLogic` is forwarded as action 24 and replayed on the peer with its own local characters and camera; the host's conversation line changes drive the client's `GoToNextLine` (actions 22/23), and a host stop marker stops both. Conversation choices are host-authoritative: a client pick becomes a request, the host applies it and broadcasts the option index; once the host has decided, a different client pick is ignored. Verified live: both peers in conversation `id=8` at line `2645`, and a synthetic two-peer choice applied option 0 on both (`qa-20261118-165129`, `probe-choice-20261118-174411`) |
| Shared save/progression | staged import plus a read-only sidecar and content transfer: `SaveImporter` verifies a manifest hash and export-time baseline, backs up the live slot with a timestamp, replaces it atomically at plugin `Load()`, and deletes the staging pair. `SaveAuthoritySync` keeps baselines and pre-session backups under `%LOCALAPPDATA%\PopCoop\save-authority` and exchanges metadata over `MsgSaveMeta` (`save status\|backup\|inspect`). `net host` also serves the live slot on port+1; the peer runs `save pull <host> [port]`, which verifies the SHA-256, snapshots the local character sheet, stages the file for the next load, and restores that sheet once the imported save's world is ready (`qa-20261118-164616`). The live save is never written in-session |
| Story sync (abilities, inventory and quest stages) | effect-capture core (`StoryEffects`: ordered/epoch transactions, flags-OR/stages-max merge) with `POPCOOP_STORY_SYNC=1`: the host polls six `PlayerAbilitiesStateInfo` flags (vision, minimap, lantern, clairvoyance, map unlocked once, ubiquity), every `EPlayerUnlockableAbility` through the public `IsAbilityUnlocked`/`UnlockAbility` API and the quest graph (`QuestManager` quest and element stages), sends them over `MsgStory`, and the client applies them in the stable window with an echo guard. The client's `QuestManager.m_canUpdate` is suppressed while connected. Story epochs and sequences are host-authoritative. Inventory (`InventoryStateInfo.m_inventory`) is **per player by default**; `POPCOOP_SHARED_INVENTORY=1` (or `story sharedinv on`) mirrors it host->client with merge-max. Verified live: `DoubleJump` replicates, inventory stays local by default and mirrors when shared, conversation lines match (`qa-20261118-165129`) |
| Two game clients on one machine | works for local QA since session 4: the second test install's `GameAssembly.dll` gets a two-byte local guard patch, both clients run minimised/off-screen and enter the game through game-side calls; owner install and saves are untouched. Two-machine play needs none of this. |
| Two machines | verified between Win11 HostPC (`192.168.50.1`) and Hyper-V Win10 LTSC GuestVM (`192.168.50.2`, GuestVM hosting on port 27015 after host firewall blocked inbound UDP) in `KIN_BAT_02`: bidirectional player movement with fixed `MirrorAnimationV2.Mirror` polarity, `AttackCombo01`, player death/revive, two-way ToggleGPE interaction, and enemy spawn/HP/lower-HP-wins/kill (`4->3` both sides) with visual screenshots on both machines. `Interactables.PollGpeStates` now shares `NetSession.DtCeiling` (`0.75 s`) so ~6 FPS VMs still replicate GPE spawners |

## Known issues (2026-11-18)

- Enemy health, deaths and positions now sync (host-authoritative): the lower HP wins, a dead
  enemy is removed on both sides, and the client's AI follows the host's position. Attack
  animations, damage numbers and AI decisions (targeting/patrol) are still local; the peer's dead
  enemy disappears rather than ragdolling. Remote enemies now render as visual-only proxies
  (scene clone or capsule fallback); proxy animation and damage numbers stay local.
- Story sync is opt-in (`POPCOOP_STORY_SYNC=1`) and covers six ability flags, every unlockable
  ability, inventory counts (merge-max) and quest/element stages. Conversation and cutscene
  playback is shared; conversation **choices** are host-authoritative (a client pick is a
  request), so the branch cannot diverge. Objective text and cutscene subtitles are not rewritten.
- Saves are per machine by design: the host owns the story/world save, and each machine's slot
  also carries that player's own character sheet (inventory; abilities follow the host). A staged
  import at plugin load, a read-only save-authority sidecar (`save status|backup|inspect`), a
  hash-verified `save pull` content transfer and a manual `save-transfer.ps1` copy tool exist.
  A pulled save applies at the next game start and the local character sheet is restored after
  load; there is no live in-session merge and no semantic progression merge.
- There is no second controllable character on one machine. Each machine runs one real player
  (with its own inventory, abilities and camera); the clone is that player's remote body. Shared
  abilities/inventory are progression mirroring, not a separate P2 sheet.
- Player health pools are not shared: each player's HP is local, and only death/respawn visibility
  is synced (the clone hides while the other player is dead).
- **Silent exit code `0x3` root cause fixed (2026-11-18):** Frida + IL analysis proved that
  `BepInEx` (`6.0.0-pre.2`) never ran `InjectorHelpers.Setup()` (only called lazily inside
  `ClassInjector.RegisterTypeInIl2Cpp`), leaving `GarbageCollector_RunFinalizer_Patch` unhooked
  while `Il2CppObjectPool.DisableCaching` stayed `false`. Calling `Il2CppObjectPool.Get<T>` on
  non-finalizable IL2CPP objects (`UIScreensBehavior[]`, `GameObject`, `Transform`, `List<T>`)
  registered `GC.ReRegisterForFinalize(obj)` -> Boehm's GC Finalizer thread later ran
  `run_finalize` (`0x320fb0`) with `MethodInfo* == NULL` -> access violation at `0x33aaa9` ->
  `bloomberg_cpp.dll` `AnalyzePrologue` -> `TerminateProcess(-1, 3)`. `Plugin.Load()` now disables
  `Il2CppObjectPool.DisableCaching` and installs `RunFinalizerPatch.ApplyHook()`, eliminating `0x3`
  in `probe-code3-bloomberg` (`0` bad finalizer regs), `enemy-damage`, `regression`, `chest`, and
  all four `chaos` profiles (`lan`, `good_wifi`, `bad_wifi`, `hell` + `4 s s2c` partition).
  The clean post-fix `GameHarness` `WorldPortal` re-test also passes (`CIT_LOW_02` ->
  `CIT_LOW_11`, both peers alive and connected for 10 s).
- The second player is a cloned body, not a registered player: no inventory, abilities or camera.
- A client auto-reconnects to its last join target after a disconnect (2/5/10 s backoff).

## Shared saves (manual)

Saves stay per machine, because both players' games write to their own
`%APPDATA%\GSE Saves\2638890\remote\win64_save\data001Slot.bin`. To carry one player's
progress to the other, close the game and use the helper:

```powershell
.\save-transfer.ps1                                   # local save hash/size
.\save-transfer.ps1 -Mode export -File .\host-save.bin # on the host
.\save-transfer.ps1 -Mode import -File .\host-save.bin # on the other machine
```

Import verifies the `.sha256` manifest, backs up the current save next to it, and refuses while
the game is running. This is a copy, not a live shared save: the two machines diverge again as
soon as both play.

## Local two-client testing (session 4)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\two-client-test.ps1
```

The script launches A (`C:\popcoop-game`) and B (`C:\popcoop-game2`) minimised and off-screen,
patches/reverts B's test-install guard copy, enters both games without clicks, hosts/joins on
27015, spawns both bodies, drives A's stick input and asserts that B's clone plays walk/run and
flips its mirror facing. It then triggers a `ToggleGPE` interactive element (lever) on A and
asserts that B applies it (and the reverse direction), and captures off-screen screenshots. It
prints PASS and leaves the owner save and the user's cursor/foreground untouched. Diagnostics land
in each install's `BepInEx/config/popcoop/plugin.log`.

## QA suite (2026-11-18)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File qa\run-live-suite.ps1 `
    -RepoRoot "C:\popcoop" -GameA C:\popcoop-game -GameB C:\popcoop-game2
```

`qa\` is the tracked, tool-backed suite: a scorer self-test first, then regression, chest,
reconnect, enemy-damage, enemy-pos, anim, player-death, portal, story-combat, character and
save-transfer; `-Control`, `-Invariants`, `-Chaos`, `-Animcheck`, `-Only`, and `-Mutant` are
separate modes. Build: 0 warnings, **174/174 unit tests**. Live results:
- **Full suite (`qa-20261118-180618`): 13/13 gates PASS** — regression, chest, reconnect,
  enemy-damage, enemy-pos, anim, player-death, portal, story-combat, character, save-transfer and
  animcheck, plus the scorer self-test. Owner save unchanged; guard reverted.
- **Chaos (`qa-20261118-114007`, seed 1): ALL PASS, zero `0x3`:** `lan` (0 drops), `good_wifi`
  (3 drops, interaction applied via 3x retransmit + dedupe), `bad_wifi` (75 drops), `hell`
  (449 drops), and `4 s s2c` partition + heal (`4/4` actors, `0.00 m` nearest, `0` HP mismatch).
- **Animcheck:** 400 samples, 99 avatar comparisons, `group_mismatch_pct=1.01`,
  `pos_err_p95=18.0`, no pose/facing/animation threshold breach.
- **Mutation twins (all caught):** `mutant-clone-triggers` (`qa-20261118-155411`),
  `mutant-interact-early` (`qa-20261118-160730`), `mutant-no-character`
  (`qa-20261118-165649`), `mutant-no-save-transfer` (`qa-20261118-170143`) and
  `mutant-no-choice` (`qa-20261118-175416`); `HpMergeTests` is unit-proven.
- **Probe (`probe-code3-20261118-111832`):** Frida attached to host verified `0` bad finalizer
  registrations, `0` null-finalize AVs, and `0` `0x3` exits across `good_wifi` + `bad_wifi` kill
  45 s soak.

## Why a bridge

`PopCoop` exposes a localhost RPC (protocol v1 of
[coop-anything/tools/bridge](https://github.com/cranebeaker/coop-anything/tree/main/tools/bridge))
so tests can drive the game: `ping`, `exec`, and commands like `cloneplayer`, `recolor cyan`,
`walk2 3 2`, `net host`, `net aiscan`, `enterbg` (background menu entry), `net animstate`,
`level list|goto` (load any of the 336 level entries), `ie scan|trigger|complete` (world interactions).
It binds loopback only.

## Known limitations

- `AlkawaBehaviour.transform` throws by design; use the GameObject's transform.
- The colour only takes on Alkawa's Ubershader through `_BaseColorPremult` plus emission.
- Custom `MonoBehaviour` injection is impossible on this build (Il2CppInterop throws); the frame
  pump rides Harmony postfixes on `LoadSaveManager.AlkawaUpdate` and `Camera.get_main`.
- The game's single-instance guard is `Alkawa.Engine.UbiconnectPCManager.PreInitialize`: it holds
  `Global\7b2c96eb-fc18-48de-947e-9b67534a8f03` and shows `Game already running!` to a second copy.
  It runs before the BepInEx plugin in some cases, so the plugin's opt-in in-memory patch
  (`POPCOOP_MULTI_INSTANCE=1`) can lose the race; the QA test patches the test install instead.
- Save store (found): `%APPDATA%\GSE Saves\2638890\remote\win64_save\data001Slot.bin`
  (Goldberg emulator, `DSSS` container). Redirecting `%APPDATA%` does not move it; the game
  resolves the folder through the Windows known-folder API.
- `UIScript` is a plain managed class, not a Unity Object: `FindObjectsOfType` on it throws.
  UI scripts live on the `UIScreensBehavior` MonoBehaviour (`m_UIScreenList[].m_UIScriptList`).
- **Never call `Camera.main` from a frame-pump tick**: the pump is a Harmony postfix on
  `Camera.get_main`, so `Camera.main` re-enters it and the client dies silently (native stack
  overflow) within ~1-2 s of the first remote movement. Cache the camera in the
  `Camera.get_main` postfix (`MainThreadPump.MainCamera`).
- The cloned body is not a registered player: its active ability is `Puppet`, so input injection
  alone does not animate it. Animation/facing are driven on the main thread with
  `PlayerAnimationSubComponent.Play(...)` and `MirrorAnimationV2.Mirror`; do not write
  `CharacterFacing` or call `ForceFacing` on the clone.









