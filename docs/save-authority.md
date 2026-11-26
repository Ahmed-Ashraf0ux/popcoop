# Shared save and progression authority

Status: design, the pure decision model (`src/PopCoop.Core/SaveAuthority.cs`) with unit tests,
and a Loader-side coordinator (`src/PopCoop.Loader/SaveAuthoritySync.cs`) backed by
`SaveAuthorityStore`. The Loader hashes the live slot, records host/peer baselines and
pre-session backups under `%LOCALAPPDATA%\PopCoop\save-authority`, and exchanges snapshot
metadata with the peer over `MsgSaveMeta`; bridge commands are `save status|backup|inspect`.
It stays strictly read-only on `%APPDATA%\GSE Saves`. Save **content** transfer is implemented
separately and safely: `net host` serves the live slot on port+1 and the peer runs
`save pull <host> [port]`, which hash-verifies the file and stages it for the next load; see
[save-transfer.md](save-transfer.md). Live in-session progression merging remains out of scope;
see [Unverified and out of scope](#unverified-and-out-of-scope).

The pure model uses only snapshot metadata and never touches `%APPDATA%`, the clock or the
game. The Loader will later hash the slot, fill a `SaveSnapshot` and ask the model what to do.

## 1. Facts this design must live with

Observed on the owner machine (hub `NOTES.md`, session 2):

- The save is
  `%APPDATA%\GSE Saves\2638890\remote\win64_save\data001Slot.bin`, 3,317,100 bytes, header
  `DSSS`. As of 2026-11-15 its SHA-256 is
  `0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF`. That value is an
  owner-save example, not a constant the mod may assume.
- `%APPDATA%\GSE Saves\settings\configs.user.ini` holds the Goldberg account
  (`account_steamid=76561190000000000`). The repack writes saves through the Goldberg/GSE
  layout, not Ubisoft Connect.
- `%APPDATA%` redirection per process does **not** isolate saves: the game resolves the
  known-folder path through the Windows API, so a profiled launch still sees the owner save.
- Saves are per-machine today. The mod has no save sync.
- The session already has two ordering devices:
  - `NetPeer.ConnectionEpoch` increments on every completed handshake
    (`src/PopCoop.Net/NetPeer.cs`, `Interactables`/`NetSession` world replay).
  - Late join replays world state: interaction action 10 for non-system
    `InteractiveElementLogicBase` state (`InitFromSave(state)`) and action 11 for
    `GameplayElementBaseComponent` activation state. The host sends it after the connection
    epoch changes and only once the world has been stable for 15 frames. It covers the
    **current scene**, not the whole save.
- Loot/chest completion is already host-authoritative (actions 13 and 15). Inventory is still
  per client.
- Content identity is already checked at handshake through `ContentFingerprint`
  (`v1-` + 16 hex chars over game version, global-metadata hash and Addressables catalog
  hash). A mismatch gets `MsgReject` today.

## 2. Ownership

**The host is the only save/progression authority for a session.** Peers are read-only
mirrors of session state, never sources of truth.

- The host owns the slot, the progression epoch (§3) and the authoritative world state sent
  to joining peers (actions 10/11, plus existing chest completion 13/15).
- A peer applies host state to its live session only. It does not rewrite its own slot from
  host state, and the mod never writes the host slot on the peer. There is no file transfer
  in this design.
- The game itself still autosaves on each machine. That is outside mod control today; the
  peer's local file can therefore change even though the mod treats it as non-authoritative.
  The epoch/baseline bookkeeping in §5 exists to notice that, not to prevent it.
- A peer snapshot never outranks a host snapshot, even when its numbers look higher
  (`SaveAuthority.Decide` rejects a higher peer epoch).

### Host disconnects mid-session

- No automatic host promotion. Authority is bounded by the epoch and by the host's slot. A
  peer cannot mint a new epoch without a host save commit, so promoting it would invent
  authority.
- The peer keeps playing on its own machine with the world state it already has. Further
  changes are **local-only**: they are not part of the shared progression and cannot be
  merged later without the conflict procedure in §4.
- The peer's local save may keep autosaving during this time. On reconnect the peer hashes
  its slot again. If the hash changed since the shared baseline, the peer is *dirty* and the
  next session starts in the conflict path, never in silent sync.
- The host, on its side, hashes its slot after the game finishes writing it and commits a new
  epoch (§3). A reconnect therefore produces a host epoch higher than the peer's last known
  host epoch. The host wins by epoch **only if** the peer is not dirty. If both sides
  changed since the shared baseline, the result is `Diverged` and the user decides (§4).
- The peer keeps a backup of its pre-session slot (§5) so the user has a recoverable copy if
  they choose the host's progression later (transfer itself is out of scope).
- Session UI should say plainly that host progression stopped and local progress is not
  shared. Silence here is how two files diverge without anyone noticing.

## 3. Progression epoch

`ProgressionEpoch` is a monotonic counter attached to one save slot and one content
fingerprint. It is not the existing `ConnectionEpoch`; that one counts handshakes. The
progression epoch counts **save commits**, so it survives reconnects and process restarts.

### What increments it

Only the host increments the stored epoch, and only in these three cases:

1. **New host session.** When the host opens a session it reads the stored epoch for
   `(slotId, contentFingerprint)` and stores `stored + 1` before the first peer joins. Every
   host session therefore supersedes previous host sessions.
2. **Host save commit.** After the game has written the slot and the file is stable (two
   consecutive identical `(size, mtime)` samples over a settle window), the host hashes the
   bytes and stores `stored + 1` together with the new baseline hash. A commit that does not
   change bytes still increments; ordering matters more than avoiding gaps.
3. **Content-fingerprint mismatch.** The stored state is keyed by
   `(slotId, ContentFingerprint)`. If the current fingerprint has no stored epoch, the host
   starts from the newest stored epoch for that slot plus one (or 1 if there is none) and
   records the new fingerprint. A game update therefore invalidates older clients instead of
   letting an old epoch order new content. The handshake already rejects a fingerprint
   mismatch before save logic runs; this rule covers a slot that survives the update.

A peer never increments the epoch. Its snapshot carries the last host epoch it observed.

### How a peer detects a stale epoch

The peer stores `lastHostEpoch` in its local state file (§5). On a handshake or replay
header carrying epoch `E`:

- `E < lastHostEpoch` → stale. Log it, drop the snapshot/replay, keep local state. A lower
  epoch never overwrites a higher one.
- `E > lastHostEpoch` → a newer host generation. Accept only after the content fingerprint
  matches; then `lastHostEpoch = E`.
- `E == lastHostEpoch` and the hash is identical → idempotent, accept, do not lower anything.
- `E == lastHostEpoch` and the hash differs → `Diverged`; go to §4.
- Missing header or missing local state → `Unknown`. Capture a baseline or ask the user;
  never guess.

After any accepted snapshot the caller keeps `max(storedEpoch, incomingEpoch)`; accepting an
identical lower-epoch snapshot must not roll the stored epoch back.

### How the host proves the epoch

Today `ConnectionEpoch` is local to each `NetPeer`; the wire carries no epoch. The design
adds the proof to the handshake/replay header (future Loader work, not this change):

- The host sends `(slotId, progressionEpoch, sha256)` bound to the already-negotiated
  `ContentFingerprint` when the peer joins and on each world-state replay.
- The peer checks the fingerprint first (existing `MsgReject` path), then applies the epoch
  rules above, then compares the hash with its stored baseline.
- This is trust-on-first-use inside a session, not authentication. There is no signature, so
  a malicious host can lie; defending against that is out of scope (§7). The point is to stop
  accidental ordering mistakes, stale replays and out-of-order packets.

## 4. Conflict rules

A conflict exists whenever both sides changed the same slot since the **shared baseline**:
the hash recorded after the last session where both sides agreed, or the pre-session hash if
none exists yet.

Procedure, in order, always:

1. **Compare hashes.** Identical bytes = `InSync`. Nothing to merge, nothing to write.
2. **Compare progression counters** when hashes differ and epochs cannot order the sides
   (equal epochs, or both sides dirty). Counters are evidence for the user prompt, not
   authority:
   - completed interactive elements (observable from action 10 state / `CurrentState`),
   - activated GPEs (observable from action 11 state),
   - chest/pickup completions (the IE subset already handled by actions 13/15),
   - save-slot completion percentage/title from
     `LoadSaveManager.BuildSaveGameDisplayInformation` (the slot list already shows values
     such as `Battleground 0.33%`),
   - collectibles, story checkpoint and ability unlocks: **not exposed by the current mod
     code**; treat as unknown until a reader is verified.
   These counters are per-scene for the replay set and do not cover the whole save. If the
   comparison is mixed or incomplete, the answer is "cannot order".
3. **Refuse and ask the user.** No automatic overwrite, no automatic merge, no "newest mtime
   wins". The prompt names both hashes, both epochs, the counter differences and the backup
   paths. The user chooses; the losing file stays untouched on disk.

The epoch decision (§3) is not allowed to bypass this procedure. It orders snapshots within
a clean session, but when both sides are dirty the result is `Diverged` regardless of which
epoch is higher.

### Decision table

`local` is the snapshot this machine holds; `remote` is the incoming one. `Compare` and
`Decide` are the model functions.

| # | Hash | Epochs | Roles | `Compare` | `Decide` | Action |
|---|---|---|---|---|---|---|
| 1 | equal | any | any | `InSync` | `Accept` | Idempotent. Refresh baseline captured time; keep `epoch = max(stored, incoming)`. |
| 2 | differ | remote > local | remote is host | `RemoteAhead` | `Accept` | Host is authoritative **if local is clean** (hash equals shared baseline). Back up local first; never overwrite silently. |
| 3 | differ | local > remote | local is host | `LocalAhead` | `Reject` incoming | Host keeps its file. Peer marks its copy stale; transfer is out of scope. |
| 4 | differ | local > remote | local is peer | `LocalAhead` | `Reject` incoming | A peer cannot outrank the host. Keep host state for the session, mark local dirty; user decides after. |
| 5 | differ | remote > local | remote is peer | `RemoteAhead` | `Reject` | Peer claims a higher epoch; refuse it. This is a bug or a tampered/buggy peer. |
| 6 | differ | equal | any | `Diverged` | `Diverged` | Counters, then user. |
| 7 | differ | any | both changed since shared baseline | either | — | Force `Diverged` before the epoch rule. Counters, then user. |
| 8 | any | missing snapshot or missing baseline | any | `Unknown` | `Unknown`/`Accept` | Capture baseline on both sides, or ask the user. Never start authority from `Unknown`. |
| 9 | equal | equal | same slot | `InSync` | `Accept` | No-op. |
| 10 | any | any | different slot ids | `Unknown` | `Reject` | Different slots are not comparable; refuse. |

Content-fingerprint mismatch never reaches this table: the handshake rejects it first.

## 5. Hash compare before and after a session

### Exact algorithm

- Input: the **entire** slot file bytes, exactly as stored, including the `DSSS` header. No
  parsing, no decompression, no text normalisation, no line-ending handling.
- `SHA-256` over those bytes, rendered as **lowercase hex**, 64 characters. This is
  `SaveAuthority.ComputeSha256(byte[])`; the `Stream` overload exists because the slot is
  about 3.3 MB.
- The `sha256` in `SaveSnapshot` is normalised to lowercase and validated as 64 hex chars.
  Comparison is ordinal string equality.
- Size and mtime are **stability hints only**. They never decide authority. A file being
  newer or larger says nothing about progression.
- Hash only when the file is stable: sample `(size, mtime)` twice over a settle window and
  require equality, or open with a read share that fails while the game is mid-write. Hashing
  a partially written save produces a false conflict.

### Where the baseline lives

Proposed new path, created by PopCoop, **not present today** and deliberately outside the GSE
save store so the emulator and the game never see it:

```
%LOCALAPPDATA%\PopCoop\save-authority\<slotId>-<contentFingerprint>.json
%LOCALAPPDATA%\PopCoop\save-authority\backups\<slotId>-<utc>-<sha256>.bin
```

The JSON holds the shared baseline and the local ordering state:

```json
{
  "slotId": "data001Slot.bin",
  "contentFingerprint": "v1-1184cca478c23412",
  "progressionEpoch": 7,
  "baselineSha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
  "baselineSize": 3317100,
  "baselineModifiedUtcTicks": 638000000000000000,
  "baselineCapturedUtcTicks": 638000000000000001,
  "lastHostSha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
  "lastHostEpoch": 7,
  "localDirty": false,
  "updatedUtcTicks": 638000000000000002
}
```

Rules for the file:

- One record per `(slot, fingerprint)`. Never store the slot itself in `%APPDATA%` and never
  write into `%APPDATA%\GSE Saves`.
- Write atomically (temp + replace). A corrupt sidecar degrades to `Unknown`, never to
  "accept".
- `localDirty` means the slot hash differs from `baselineSha256`. It is set by the post-session
  compare and cleared only by `InSync` or an explicit user choice.
- Backups are copies of the local slot only. The mod never edits a backup in place.

### When to compare

- **Before session start**, on both machines, after save load and before the first shared
  interaction: hash the slot, record/refresh the baseline, exchange metadata, run §4.
- **After session end**, on both machines, after the game has flushed: hash again, update
  `localDirty`, and on the host commit a new epoch (§3). "Session end" means host quit,
  disconnect or explicit stop — not a level transition and not a mid-session autosave.
- **On late join**: the joining peer hashes before applying replay, so it can tell whether it
  is dirty before the host's world state lands.

### What a mismatch means

- Different hashes = different bytes. That can mean different progression, a different save
  format/version, a corrupt file, or a different slot state. It does **not** mean "one side is
  better"; hence epoch and counters before any decision.
- Identical hashes = identical bytes (SHA-256 collision is not a practical concern here).
- A fingerprint mismatch is a different game content build and is rejected by the handshake;
  it is not a save conflict.

## 6. Late join

### What the joining peer receives today

After the handshake increments the connection epoch, the host sends the current scene's
world state once the world is stable:

- action 10: non-system `InteractiveElementLogicBase` state, applied with `InitFromSave`,
- action 11: `GameplayElementBaseComponent` activation state, applied through
  `ToggleGPE_External`.

`NetSession.Tick` defers the replay until 15 stable frames and skips it during transitions.
This is live world state for the active scene. It is **not** the save, not the host's
inventory, not ability unlocks and not story flags.

### What the peer must do with its own save

1. **Back up first.** Before joining, copy its own slot to the backup path in §5 and record
   `sha256`, `size`, `mtime`, `lastHostEpoch` and `localDirty`. The backup is mandatory even
   when hashes match, because the file will change later.
2. **Never overwrite silently.** Apply replay actions to the live session only. Do not write
   the host hash into the peer's slot, do not copy a host file (out of scope), and do not
   "fix" the peer file to look in sync.
3. **Record the host epoch** from the handshake/replay header and compare it with
   `lastHostEpoch`. A lower value means a stale/replayed session; drop the replay. A higher
   value updates the record only after the fingerprint and hash checks pass.
4. **Mark the session as host-derived.** Peer-local autosaves during the session make the
   file dirty; that is expected. The post-session compare records it instead of hiding it.
5. **On a rejected replay**, keep the local world and tell the user. Do not infer state from
   partial action 10/11 traffic.

The peer therefore has the host's *session* state, while its *save* remains its own. Making
the save itself match requires file transfer, which this design deliberately does not add.

## 7. What is still per-machine today

| Data | Today | Consequence | Risk |
|---|---|---|---|
| Save file (`data001Slot.bin`) | Per machine, per GSE account; no transfer. | Host and peer checkpoint independently; a peer that never receives the host save keeps its own progress. | Silent divergence; the owner save can be overwritten by a local autosave if the user is not backed up. |
| Inventory | Per client; only chest/pickup completion is host-authoritative. | Peer can miss loot the host rolled, or hold loot the host never saw. | Double-loot is blocked, but inventory equality is not guaranteed. |
| Ability unlocks | Per machine. | Peer may lack traversal/combat abilities the host has. | Level or puzzle progression can block the peer, and later scenes may be unreachable. |
| Story flags / quests | Per machine; heartbeat only keeps clients in the same scene. | Different cutscenes, objectives and NPC states. | Scene mismatch, spoilers, or a peer replaying a sequence the host already finished. |
| Collectibles | Per machine; not covered by the chest authority path. | Collection counts and completion percentages differ. | Peer sees missing or duplicate pickups; achievements diverge. |
| Baselines/backups (new) | Per machine, under `%LOCALAPPDATA%\PopCoop`. | Ordering is local knowledge, not shared state. | Losing the sidecar degrades to `Unknown`; it never grants authority. |

## 8. Model surface

`src/PopCoop.Core/SaveAuthority.cs`, netstandard2.1, nullable enabled, no Unity/BepInEx, no
I/O or clock reads in decisions:

- `SaveSnapshot`: slot id, size, mtime (UTC ticks), SHA-256 (lowercase hex), progression
  epoch, capture time (UTC ticks), role (host/peer).
- `ComputeSha256(byte[])` and `ComputeSha256(Stream)`: exact algorithm of §5.
- `Compare(local, remote)` → `InSync | LocalAhead | RemoteAhead | Diverged | Unknown`.
- `Decide(current, incoming)` → `Accept | Reject | Diverged | Unknown`, implementing §3 and
  the model-owned rows of §4.
- `NormaliseSha256`: lowercase + 64-hex validation.

The both-dirty override (table row 7) and the counter comparison are caller policy in the
Loader, because they need baseline and world-state data the pure model does not own.

## 9. Unverified and out of scope

Unverified — no live test has been run for any of it:

- No save file transfer, no two-machine session, no live hash comparison, no epoch exchange
  on the wire. The handshake still carries only the content fingerprint.
- No reader for slot completion percentage/title has been built into the mod; the field names
  behind `BuildSaveGameDisplayInformation` are not mapped here.
- Ability unlocks, story flags, collectibles and quest state are not exposed by current mod
  code; their counters are design placeholders, not observed data.
- The sidecar path and format are a proposal. Nothing creates them yet.
- Whether the game's autosave can be paused or made atomic from the mod is unknown.
- The owner save hash must remain
  `0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF`; this design does not
  read or write it.

Out of scope, explicitly:

- Actual slot-file transfer between machines.
- Cloud sync or any hosted save service.
- DRM/emulator bypass, GSE/Goldberg internals, account sharing, anti-cheat work.
- Automatic merge of two progressed saves.
- Cryptographic authentication of the host epoch.
- Editing the game install or the GSE save store.
