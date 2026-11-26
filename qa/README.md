# qa: the PopCoop live suite

Seven gates drive two real clients on one Windows PC, compare what each side shows, and print
`RESULT: PASS` or `RESULT: FAIL`. The first gate proves the scorer can fail. A gate only passes
when it printed an explicit result line, exited 0 and left no crash text.

This folder is tracked. `tools/` and `local/` are not, so every tool is reached through
`-HubRoot` and every repo through `-RepoRoot`. Nothing here writes the owner install, the owner
save or the two test installs. Evidence goes under `local/evidence/`.

```
qa/
  lib/GameHarness.ps1    launch/enter, bridge calls, owned pids, guard, save hash, gate protocol
  scorer.ps1             one gate -> PASS / FAIL / SKIP / TIMEOUT
  scorer-selftest.ps1    feeds bad output to the real scorer; prints SELFTEST PASS
  run-live-suite.ps1     the gates, serial, with a wall-clock budget each
  probe_bridges.py       both bridges -> animcheck probe streams (JSONL)
  anim-profile.json      animcheck profile for PopCoop (units_per_meter 100)
  fixtures/good-gate.log known-good fixture for the scorer self-test
```

## Run it

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File qa\run-live-suite.ps1 `
    -GameA C:\popcoop-game -GameB C:\popcoop-game2
```

Defaults: `-HubRoot C:\coop-anything`, guard
`C:\popcoop\local\tools\guard-patch.py`, owner save
`%APPDATA%\GSE Saves\2638890\remote\win64_save\data001Slot.bin` (derived from `$env:APPDATA`),
evidence `local\evidence\qa-<timestamp>`, host port 27015. Pass `-OwnerSave` to point elsewhere.

Options:

| Option | What it does |
|---|---|
| (none) | scorer self-test, then regression, chest, reconnect, enemy-damage, enemy-pos, anim, player-death |
| `-Mutant <name>` | one gate with a `POPCOOP_*` switch on; the gate must FAIL |
| `-Control` | host alone does the same health write; the game's own HP path must respond |
| `-Invariants` | sample both `net ailist` at t0, t+3 s, t+6 s and report divergence |
| `-Chaos` | UDP relay in front of the host, profiles `lan`/`good_wifi`/`bad_wifi`/`hell`, fixed seed, then a 4 s s2c partition and heal |
| `-Animcheck` | sample both bridges at 5 Hz and run `tools/animcheck` with the avatar mapping |
| `-Only a,b` | run only the named gates (example: `-Only regression,reconnect` or `-Only portal,story-combat`) |
| `-JoinPort N` | port the client joins (default 27015; chaos passes the relay's listen port) |
| `-NoGameSlot` | skip the `tools/gameslot` lease |

Run one mutant:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File qa\run-live-suite.ps1 `
    -GameA C:\popcoop-game -GameB C:\popcoop-game2 -Mutant no-interact
```

Everything the suite starts is owned: pid, image path and creation time are recorded, and
cleanup kills only those processes whose pid, image and creation time still match. A game
process the run did not start makes it refuse to begin. `taskkill` by image name is never used.

## What each gate proves

All gates assert the mode first: two clients `connected`, both in the expected scene, and
`findplayer count=2` with a `PopCoop Player` body on each. A silent single-player fallback
cannot pass. Values below come from the existing `local/tools/two-client-*.ps1` scripts.

| Gate | Proves |
|---|---|
| `scorer-selftest` | the scorer rejects a missing result line, crash text, timeout, empty/missing file, wrong gate name and a PASS line with a bad exit code; a known-good fixture passes. Runs first; the suite stops if it fails. |
| `regression` | A's injected stick drives B's clone into `Walk`/`Run`, the clone's mirror flips when A turns, it returns to `Idle` when input stops, and A's `ToggleGPE` interaction appears in B's `ie applied` with the same key. |
| `chest` | both clients load `mysterychest` (`CIT_LOW_02`) before connecting; A completes a chest/pickup element and B's `applied` count rises; both report the same element state. |
| `reconnect` | the host stops, the client detects silence and retries, the host returns on 27015, both report `connected, port`. |
| `enemy-damage` | host spawns tutorial AI; the client sets HP 10 then 0; a low-HP actor appears on the host, then both actor counts drop (two-way health and death). |
| `enemy-pos` | the client's AI converges to the host's positions: max nearest distance < 0.8 m, and the gate fails at 1.0 m or more. |
| `anim` | A plays `AttackCombo01`; B reports `remoteAnim=AttackCombo01` and B's `plugin.log` has `clone remote anim -> AttackCombo01`. |
| `player-death` | A reports death; B's player count drops (clone hidden); A reports respawn; B's count returns to its baseline. |
| `portal` (`-Only portal`) | opt-in gate (not in the 7-gate default list): host loads `mysterychest` (`CIT_LOW_02`), client follows, waits 16 s settle, client B triggers WorldPortal `0x18DA06CD39B40F9A`, and both arrive in `CIT_LOW_11` and stay synced and alive for 10 s. |
| `story-combat` (`-Only story-combat`) | opt-in gate (not in the 7-gate default list): enables `POPCOOP_STORY_SYNC=1` and `POPCOOP_HIT_EVENTS=1`, verifies `story set vision` replicates host -> client via `story read`, spawns tutorial AI, and verifies `net aisethp` triggers `combatApplied>=1` in both directions (`client -> host` and `host -> client`). |
| `control` (`-Control`) | with no peer, the host changes one AI's HP with `net aisethp` and the game's own HP path reflects it. A co-op result must be read against this line. |
| `invariants` (`-Invariants`) | after a 10 s settle, actor count, alive count, HP (0.05) and nearest positions (4 m) agree at t0/t+3/t+6; only a post-settle divergence fails, and the first one is printed with key, pos and HP. |
| `chaos` (`-Chaos`) | each profile still moves the clone, applies an interaction, keeps enemy HP/positions and the connection; `bad_wifi` and `hell` must show relay drops > 0; a 4 s s2c partition heals and the clients converge. Seed and profile are printed; the packet log is in evidence. |
| `animcheck` (`-Animcheck`) | both probe streams compare the host player with the client clone: `avatar.compared > 0`, group mismatch <= 25 %, position p95 <= 1.2 m, no dead mismatch, no glitch. Missing probe fields produce SKIP, never PASS. |

## Mutation twins

`-Mutant` runs one gate with a switch set for the whole client process:

| Mutant | Switch | Gate that must FAIL | Set on |
|---|---|---|---|
| `no-actors` | `POPCOOP_NO_ACTORS=1` | enemy-damage | host |
| `no-snapshot` | `POPCOOP_NO_SNAPSHOT=1` | anim | host |
| `no-interact` | `POPCOOP_NO_INTERACT=1` | chest | both |
| `mutant-death-all` | `POPCOOP_MUTANT_DEATH_ALL=1` | enemy-damage | client |
| `mutant-clone-triggers` | `POPCOOP_MUTANT_CLONE_TRIGGERS=1` | chest | client |
| `mutant-interact-early` | `POPCOOP_MUTANT_INTERACT_EARLY=1` | chest | both |

The suite prints `MUTANT CAUGHT`, `MUTANT MISSED` or `MUTANT SKIPPED`. A missed mutant fails
the suite. A skipped mutant also fails the run: the twin did not prove anything, so a
`RESULT: PASS` would be hollow. A crash or a lost bridge is not a caught mutant. If the switch
is not in `src/**/*.cs`, the suite prints SKIP with the reason: a mutant that cannot be
switched on proves nothing, and pretending otherwise would be a hollow pass.

The lower-HP twin is proven in the unit suite instead:
`HpMergeTests.Mutation_twin_accepts_the_higher_value` (`dotnet test`) fails when
`POPCOOP_MUTANT_HP_OVERWRITE` semantics are passed to `HpMerge.Pick`. A live gate cannot force
a higher remote value after a lower one without instrumenting the game's own health code.
All three live `POPCOOP_MUTANT_*` switches (`..._DEATH_ALL`, `..._CLONE_TRIGGERS`,
`..._INTERACT_EARLY`) are wired in `src/PopCoop.Loader/`.

Policy from `playbook/automated-qa.md`: a test that cannot fail is worth nothing. Every gate
here has a mutation twin or a control, and the scorer itself is tested first. A gate that
prints no result is scored FAIL, a gate that ran out of time is TIMEOUT (not FAIL).

## Control, not a mod bug

`-Control` lets the host do the same action alone. If the game's own HP path does not respond,
the control says so and the co-op result must not be called a mod bug. The control prints its
result next to the gate summary. If no tutorial AI spawns, the control is SKIP with the reason,
not a PASS.

## Chaos details

The relay is started with the real CLI:

```
python -I <hub>\tools\chaos\chaos.py relay --target 127.0.0.1:27015 --profile bad_wifi `
    --seed 1 --log <evidence>\chaos-badwifi.jsonl --info-file <evidence>\chaos-info.json
```

Its printed `listen` port is the client's `-JoinPort`; `rpc` is used for `set_profile`,
`reset_stats`, `partition` (`{"dir":"s2c","on":true,"duration_ms":4000}`), `stats` and
`shutdown`. The client joins `127.0.0.1:<listen>`. Profiles run in order with the same fixed
seed. Drops are read from `stats` (`c2s.dropped + s2c.dropped`) and `bad_wifi`/`hell` must
show more than zero. The relay runs hidden, is registered as an owned process, and is shut down
in a `finally`.

## Animcheck details

`probe_bridges.py` samples both bridges at 5 Hz into one shared clock and writes
`host.probe.jsonl` / `client.probe.jsonl`: `machine`, `t_ms`, and per actor `ref` (FNV-1a of
the GameObject name), `pos` (Z up, centimetres), `cell` (scene hash), `valid3d`, `player`,
`anim.seqs[0].group` (the `EPlayerAnims` name from `net animstate`). The local player uses
`localAnim`, the clone uses `currentAnim`.

It cannot read yaw or bones: the bridge has no command for them. The probe writes those names
into `probe-meta.json` under `missing_fields`, and the gate prints SKIP with the exact field
after the available comparisons pass. `compared > 0` is asserted, because a PASS with zero
comparisons is not a PASS. `--delay-ms 350` matches the clone's 0.35 s lerp; the position
bound is 1.2 m because 5 Hz sampling quantises a walking position by about one sample.

## Evidence layout

```
<evidence>/
  suite.log                 run level: pids, guard, save hashes, gameslot, final lines
  scorer-selftest.log       first gate
  <gate>.log                timestamped lines, then GATE NAME and GATE RESULT
  chaos-info.json           relay listen + rpc ports
  chaos-badwifi.jsonl       chaos packet log (verdict, drop reason, delays)
  host.probe.jsonl          animcheck probe stream
  client.probe.jsonl        animcheck probe stream
  probe-meta.json           missing probe fields, refs, sample rate
  anim-report.json          animcheck counters
  anim-report.html          animcheck report
```

The summary is one line per gate and then `RESULT: PASS` / `RESULT: FAIL`, with the evidence
path and exit code 0/1.

## Guard, save and process rules

- The second-instance guard is applied to `-GameB` only, immediately before its launch, and
  reverted in a `finally` (gate cleanup, then suite cleanup). A failed apply attempts a revert
  before the gate stops.
- The owner save is hashed with SHA-256 before and after the run, read only. A changed hash
  fails the suite.
- Pre-existing game processes make the suite refuse to start. The suite never kills by image
  name, never edits an install, and never writes a save.
- `-GameSlot` behaviour: by default the suite takes a `tools/gameslot` lease
  (`--owner popcoop-qa --slots 1 --ttl 3600 --wait 900`) and registers every pid it starts, so
  two QA lanes cannot overlap. If the live lane does not take the same lease, the lock cannot
  stop it; use a manual lock, or `-NoGameSlot` only when you know the machine is free. A busy
  lease stops the suite before any launch.

## Known limits

- **One machine only.** Both clients run on one PC over loopback or the local relay. Nothing
  here proves a two-machine claim, NAT, Steam or a real internet path.
- **Wall-clock timeouts are cooperative.** Every wait loop checks the gate deadline and every
  bridge call has its own timeout, so a hung game becomes a gate TIMEOUT; a hang inside a
  non-looping .NET call is not pre-empted.
- **Bridge exit code 3 means the call timed out.** The helper reports `TimedOut`, and the gate
  treats it as a failed call. Code 2 is an RPC error from the game and keeps its text.
- **Hard-coded spawn keys.** The tutorial AI spawn uses the two GPE keys from the existing
  enemy scripts (`0x572D38C0FD0D94D7`, `0x32A5B7D6C236B3C2`). If the build moves those
  elements the enemy gates fail with "tutorial AI did not spawn" or SKIP (control); they do not
  silently pass.
- **Scene and level names.** `KIN_BAT_02` (normalised save) and `CIT_LOW_02` (`mysterychest`)
  are asserted. A different test save fails the mode assert on purpose.
- **Animcheck partial by design.** No yaw and no bones from the current bridge, so pose and
  facing are not proven; the gate says SKIP and names the fields.
- **Mutant mapping awaits live proof.** The `POPCOOP_MUTANT_*` switches and `no-snapshot` are
  wired in `src/PopCoop.Loader/`, and their live-gate failure mapping is verified when the
  coordinator runs the suite against the game.
- **Stale `bridge.json`.** The harness waits for the file to change from its pre-launch content
  instead of deleting it, so a game that reuses the same endpoint and bytes would look like a
  missing bridge. The bridge picks a free port per launch, so this is unlikely.
- **No desktop capture.** Evidence is game-side screenshots (`shot`), bridge output, relay logs
  and probe streams only.

## What has not been run

This folder was written without launching the game: no live gate, mutant, control, chaos or
animcheck run has happened here. Verified offline: `scorer-selftest.ps1` (15 cases, SELFTEST
PASS), PowerShell parse of every `.ps1`, the probe's parsers and FNV refs, the animcheck CLI
against a synthetic avatar pair (PASS case and a deliberate mismatch that FAILs), the gate
protocol and scorer on dry gates, and the divergence math. The coordinator runs the suite live
from the main workspace.

See `playbook/automated-qa.md`, `playbook/multi-instance-testing.md`,
`playbook/in-game-bridge.md`, `playbook/network-chaos-testing.md` and
`playbook/animation-sync-checks.md` in the coop-anything hub.
