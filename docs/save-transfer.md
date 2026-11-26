# Save content transfer

Status: implemented in `src/PopCoop.Core/SaveTransfer.cs` (protocol, unit-tested) and
`src/PopCoop.Loader/SaveTransferService.cs` (TCP side channel). The live save is never written
by the transfer; the received file is staged and the existing `SaveImporter` applies it at the
next plugin load with a timestamped backup.

## Split authority

The game stores story and character in one slot, so the split is by **authority**, not by file:

- **Host-authoritative story/world**: story flags, quest stages, ability unlocks and world
  interactions are applied live on the client (see [story-sync.md](story-sync.md)). The host's
  slot is the canonical story copy.
- **Per-machine character**: each player's inventory is their own. `POPCOOP_SHARED_INVENTORY=1`
  (or `story sharedinv on`) opts into a shared, merge-max pool.
- Each machine saves its own slot: the client's slot contains the host-applied story plus its own
  character. Normal play therefore needs no save import at all.
- A `save pull` (for bootstrapping a fresh client or recovering a story) captures the local
  character sheet to `%LOCALAPPDATA%\PopCoop\character\pending-restore.txt` before staging, and
  the Loader re-applies it on the first stable tick after the imported save's world loads.

## Flow

1. `net host 27015` also starts the save server on **port + 1** (27016). A busy port is logged
   and does not fail hosting. `POPCOOP_SAVE_SERVE=0` disables the side channel, and
   `save serve <port>` starts it explicitly. `save servestop` stops it.
2. The peer runs `save pull <host> [port]`. The client opens a TCP connection, sends its content
   fingerprint, and receives a header plus the raw slot.
3. Before writing anything, the client captures its own character sheet (`CharacterSnapshotStore`)
   so the host's save cannot erase this player's inventory.
4. The client verifies the SHA-256, writes `<BepInEx config>/popcoop/save-import/data001Slot.bin`
   and a manifest with the hash (no `baseline=` line, because the peer's live save intentionally
   differs), then reports `status=Ready`.
4. On the next game start, `Plugin.TryApplyStagedSave()` backs up the local slot and replaces it
   atomically. The staging pair is deleted only after the written hash matches.

## Protocol

```
Request  (29 bytes): "PULL" | version 1 | fingerprint (24 ASCII bytes, zero padded)
Response (45 bytes + payload):
  "PCSV" | version 1 | length (int64 LE) | sha256 (32 raw) | payload
Denial:   "DENY" | version 1 | reason length (int32 LE) | reason (UTF-8)
```

Chunks are 64 KiB. The receiver rejects a payload over 64 MiB, a short read, a bad magic/version,
or a hash mismatch. The fingerprint check makes a mismatched build fail with a readable denial
instead of serving an incompatible save; it is a compatibility gate, not authentication, so the
side-channel port should only be reachable on a trusted LAN while serving.

## Safety rules

- Read-only on the live slot during transfer (`FileShare.ReadWrite`, one in-memory snapshot).
- The staged file is verified by hash before it becomes eligible.
- `SaveImporter.Apply()` takes a timestamped backup before replacing anything and verifies the
  written hash afterwards.
- No in-session replacement of the live save and no semantic merge: the pulled save is the
  peer's whole slot, applied at the next load.

## QA

`qa/run-live-suite.ps1 -Only save-transfer` starts a pair, serves from the host, pulls on the
client, compares the staged hash with the served slot, and cleans the staging files.
`-Mutant mutant-no-save-transfer` sets `POPCOOP_MUTANT_NO_SAVE_TRANSFER=1` on the host; the gate
must fail, proving the check can detect a missing transfer.
