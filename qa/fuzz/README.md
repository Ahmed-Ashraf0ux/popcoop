# PopCoop sync-rule fuzzer target

A game-free model of PopCoop's combat authority, actor matching, HP merge, ownership epoch, deferred
interaction and host save/load rules, wrapped in the hub's `tools/fuzz` framework. It runs 2 to 4 copies of
the rules in one process, connects them with the framework's lossy link, and checks them with the framework's
oracles.

**This is a model of the pure rules, not the engine.** It does not load Unity, does not run IL2CPP, does not
read a save, and never launches the game. See [What this does not cover](#what-this-does-not-cover).

## Why this exists

`src/PopCoop.Core/CombatAuthority.cs` and `src/PopCoop.Core/ActorMatcher.cs` are small and testable, but the
engine apply path in `src/PopCoop.Loader/NetSession.cs` (`ApplyRemoteActorStates`) is where the sync rules meet
loss, duplication, reordering, late packets and host loads. Those combinations are hard to reach by playing.
This target reproduces the rules without the engine so the fuzzer can try thousands of sessions per minute.

The C# source is read-only here. The model mirrors these behaviours:

| Model rule | Mirrors |
|---|---|
| Host matches a hit to the nearest local AI within 4 m, one-to-one, greedily by distance | `ActorMatcher.Match(..., 4f)` called from `NetSession.ApplyRemoteActorStates` |
| HP goes down only; a peer never heals | `target < info.m_CurrentHP` in `ApplyRemoteActorStates` |
| A remote death is applied once per key | `_appliedDeathKeys` in `ApplyRemoteActorStates` |
| Authoritative HP is clamped and death is idempotent | `CombatAuthority.Apply` |
| Client damage prediction is reconciled by the authoritative value | `CombatAuthority.PredictDamage` |
| New connection/world epoch clears per-actor sequence tracking; older epochs are stale | `CombatAuthority.Epoch` handling |
| One owner per actor per ownership epoch; epochs never go down | `coop::OwnershipService` / `OwnershipView` rules |
| Old-epoch state, duplicate sequence, own echo and non-owner publishes are rejected | `OwnershipView::check` verdicts |
| A level transition defers interactions until the world settles | the stable-window / deferred drain in `NetSession.Tick` |

## Files

| File | What it is |
|---|---|
| `popcoop_target.cpp` | the model and the `ITarget` adapter, registered as target `popcoop` |
| `run-popcoop-fuzz.ps1` | builds out of the hub and runs the clean acceptance and the five twins |
| `twins.md` | the mutation-twin table with the seed, shrink size and oracle that fired |
| `repro/<bug>/` | the shrunk scenario and JSON report for each twin, committed as evidence |

The hub is read-only. `tools/` and `local/` are not tracked here. The build and every run's `--out` folder
live under `%TEMP%` by default.

## The model

### Machines, time, link

* 2 to 4 machines; machine 0 is the host.
* A virtual clock advances in 10 ms steps. There is no wall clock and no thread.
* Packets go through the framework's `LossyLink`; a named `--profile` owns the link, otherwise `SetLink` ops
  change it.
* No global state. Every machine has its own actor map, player markers, event-ack state, intent stream and
  packet ring. A `Scenario` builds a fresh target, so two sessions never share state.

### Actors and ownership

* Four AI actors with stable refs `0x200..0x203`, fixed positions in decimetres (the 4 m matcher radius is
  40 dm), HP ratio carried as integer permille 0..1000, dead flag.
* The host owns every AI actor. Ownership is logged with `logOwn(Grant, ...)`; every host load bumps each
  actor's ownership epoch and logs a new grant. An epoch never decreases.
* Clients never publish actor state. The only client-originated messages are player-marker moves, hit intents
  and activate intents.

### Move

A `Move` moves the acting machine's player marker. Actors stay where the host put them. A client updates its
own marker immediately and sends a `Move` intent. The host applies the intent, updates its copy of that
marker and broadcasts a `PlayerPos` event. The origin machine rejects its own echo; every other machine
applies it in event order.

### Hit

A `Hit` on a client:

1. picks a live actor slot (modulo the live actors in that machine's view);
2. builds an intent naming a position near that actor (deterministic aim spread, at most 2.5 m) and a damage
   amount;
3. applies the damage locally as a prediction (`CombatAuthority.PredictDamage` behaviour), then sends the
   intent on the ordered intent stream.

The host applies intents in per-client sequence order (gaps are buffered), then:

1. matches the named position to the nearest live actor within 4 m, one-to-one and greedily by distance,
   with a stable tie-break (the `ActorMatcher` rule);
2. applies `hp = max(0, hp - damage)`, marks death once;
3. broadcasts the resulting `(position, hp, dead, epoch, per-actor seq)` state.

The host logs the intent (accepted or rejected with `no match`) and the authoritative state. Clients log the
state apply or rejection.

The 4 m matcher is exercised in normal play by aim spread and by the Stale op replaying an old hit position.
A `no match` reject is a correct outcome and is counted.

### HP merge

A client applies an incoming state only if all of these hold:

* the world epoch is not older than its own;
* the actor epoch is not older;
* the event sequence is newer than the last state event it applied;
* the per-actor sequence is newer within the epoch;
* the update lowers HP, **or** reports dead.

A higher HP is rejected as `not lower` (stale/not authoritative); it never heals and never revives. A death is
applied once per actor; repeated death events consume their sequence and change nothing (`death already
applied`). A new ownership epoch is a new baseline and is delivered through a full Reset, not through a heal.

### Ownership and authority checks

* Host state applies only from the host; a client-originated actor publish is rejected as `not owner`.
* An older world epoch is rejected as `stale world epoch`.
* An older actor epoch is rejected as `stale epoch`.
* An update sequence that did not advance is rejected as `duplicate seq`.
* A state event older than one already applied is rejected as `old state event`.
* A client's own `PlayerPos` echo is rejected as `own echo`.

### Deferred interaction

`Activate` is the one interaction object (`0x300`, an open/closed flag). While a level transition is
settling, an activate intent is queued and logged as rejected (`queued for transition`). The host drains the
queue after the settle and applies each intent exactly once. The initial world has a 150 ms settle; every host
load has a 300 ms settle. A load drops queued intents from the old world as stale. A duplicate or retried
intent is consumed once because the intent stream is ordered per `(client, world epoch, seq)`.

### Save / load

`Save` snapshots the host's actor HP/dead flags and the door. `Load` restores them, bumps the world epoch
(`logOwn(WorldEpoch)`), bumps every actor's ownership epoch and re-grants it, emits a full `Reset` event with
the new baseline, then emits a state event for every actor.

An older-epoch message is rejected. Requests made before the load are rejected as `stale world epoch`.
Clients clear their intent stream on the new world epoch and re-assert their own marker, so a move made
before the load is not lost silently.

Out-of-order reliable delivery during a load is handled explicitly:

* a state event that arrived before its Reset and was rejected is retried against the new baseline;
* a state event from the **new** epoch that was applied before the Reset survives the Reset baseline;
* a prediction on top of either is dropped, using the last authoritative HP/death value;
* a state event from the **previous** epoch never survives the Reset.

### Stale packets and the Stale op

`Stale` (receiver `m`, sender `a`, `c=1` raw duplicate or `c=0` old content in a fresh packet) does this:

* `c=1`: sends a recorded raw packet back to the receiver. Intent and event batches are in the rings, so
  duplicate intents and duplicate events are provoked.
* `c=0`, sender is the host: appends two deliberately stale state events to the reliable event log:
  * a pre-load death carrying the previous world/actor epoch, so only the epoch checks can reject it;
  * an older, higher HP stamped with the current epoch, so only the lower-HP merge can reject it.
* `c=0`, sender is a client:
  * to the host, replays an old hit intent with a fresh intent sequence (old position/damage), which can
    provoke `no match` or an extra hit;
  * to another client, sends an illegal client actor publish, so the non-owner rejection is reached.

On `heal()`, the target appends one final late death (old epoch) and one final late heal (current epoch, higher
HP) once. This models a packet that was already on the wire when the session went quiet. Without it, a random
Stale op can land before the last real hit, and a heal would be corrected before the final comparison; the
late replay makes the final state itself prove the defence.

## Quiescence and the oracle answers

`view(m)` contains every player marker, every actor (with its ref as `ident`) and the door, sorted by net id.
`digest(m, cat)` hashes players (0), actors (1), the door (2) and the world epoch plus all things (3).
`repairs(m)` is always 0: this model has no digest/repair path; the reliable event stream is the recovery.
`connected(m)` is true for every machine: Join/Leave are out of scope. `heal()` freezes new activity, switches
the link to perfect and reconnects everyone.

`quiescent()` is strict. It requires all of:

* `heal()` was called and the network is idle;
* no level transition is settling and the deferred queue is empty;
* every client has acknowledged every event in the host log;
* every client has applied its intent stream contiguously and the host has acknowledged it;
* no buffered intent gap remains.

It does **not** claim the worlds are equal; that is the `converge` oracle's job. Returning true while a
message is still pending would be a hollow quiescence and would make `converge` lie.

## Build and run

The hub is `C:\coop-anything` by default. Build outside the repo:

```powershell
cmake -S "C:\coop-anything\tools\fuzz" -B "$env:TEMP\popcoop-fuzz-build" ^
  -DCOOPFUZZ_TARGET_SOURCES="C:/path/to/worktree/qa/fuzz/popcoop_target.cpp;C:/coop-anything/tools/fuzz/example/example_target.cpp" ^
  -DCOOPFUZZ_TESTS=OFF
cmake --build "$env:TEMP\popcoop-fuzz-build" --config Release --parallel 1
```

On this machine CMake and Ninja live inside the Visual Studio Build Tools install, so the runner sets up
`vcvars64.bat` and passes `-G Ninja`. The target sources must use forward slashes: CMake interprets `\U` and
`\N` in a `-D` value as escapes.

Run the clean acceptance and the twins with the script:

```powershell
.\qa\fuzz\run-popcoop-fuzz.ps1
.\qa\fuzz\run-popcoop-fuzz.ps1 -SkipClean          # only the five twins
.\qa\fuzz\run-popcoop-fuzz.ps1 -SkipBuild          # reuse the temp build
```

Directly through the hub driver (build already done):

```powershell
$env:COOPFUZZ_BUILD_DIR = "$env:TEMP\popcoop-fuzz-build"
python -I "C:\coop-anything\tools\fuzz\run.py" --target popcoop --count 200 --players 2 --no-build --out "$env:TEMP\popcoop-fuzz-out"
python -I "C:\coop-anything\tools\fuzz\run.py" --target popcoop --count 200 --players 3 --no-build --out "$env:TEMP\popcoop-fuzz-out"
python -I "C:\coop-anything\tools\fuzz\run.py" --target popcoop --minutes 2 --players 4 --profile bad_wifi --no-build --out "$env:TEMP\popcoop-fuzz-out"
python -I "C:\coop-anything\tools\fuzz\run.py" --target popcoop --bug double_apply --count 100 --no-build --out "$env:TEMP\popcoop-fuzz-out\twins\double_apply"
```

A twin run must exit 1 with the oracle named in `twins.md`. `run.py` writes failures under its `--out`; the
runner gives every twin its own folder so two twins with the same seed do not overwrite each other's report.

## Acceptance evidence (2026-11-16)

| Run | Sessions | Result |
|---|---|---|
| 200 seeds, 2 players | 200 | `RESULT: ALL OK` |
| 200 seeds, 3 players | 200 | `RESULT: ALL OK` |
| `--minutes 2 --players 4 --profile bad_wifi` | 33,276 | `RESULT: ALL OK` |

Coverage from those runs (exact totals are in the saved logs):

| Counter | 2p | 3p | 4p bad_wifi, 2 min |
|---|---:|---:|---:|
| `deaths` | 808 | 808 | 191,298 |
| `own_grants` (ownership events) | 3,024 | 3,024 | 668,904 |
| `reject_stale world epoch` | 4,257 | 6,530 | 1,023,007 |
| `reject_duplicate intent` | 53,379 | 68,524 | 11,859,495 |
| `reject_not owner` | 0 (2 machines have no third peer) | 766 | 394,397 |
| `reject_own echo` | 11,778 | 15,760 | 3,310,131 |
| `reject_not lower` | 1,815 | 2,411 | 1,332,685 |
| `hits_no_match` | 973 | 504 | 83,606 |
| `activations_queued` / `activations_deferred_applied` | 6 / 6 | 4 / 4 | 35,283 / 35,089 |
| `client_predictions` | 1,799 | 2,175 | 592,413 |
| `states_replayed_after_reset` | 0 | 3 | 624 |
| net lost / duplicated / corrupted | 43,989 / 23,434 / 1,005 | 79,035 / 42,540 / 1,867 | 5,064,589 / 1,922,785 / 193,000 |

The clean 4p run also reached `stale_raw_injected=325,098`, `stale_epoch_content_injected=48,341` and
`stale_hp_content_injected=40,839`, so the epoch and HP-merge defences are reached by the random session, not
just by the deterministic late replay.

Shrink coverage: every twin shrunk (378–379 ops down to 1–3 ops; see `twins.md`), so the shrinker is not
returning the original scenario and the failures are reproducible.

`python -I tools/test_all.py` was **not** run; this lane only required the target and its runner.

## Development history (red → green)

The clean runs and the twins are the tests. Three model bugs were found by the fuzzer during this lane and
fixed only after a seed reproduced them:

* A false `double_apply` on machine 0: log idem tags used `tag << 62`, so tags 4..9 wrapped modulo 2^64 into
  the space of tags 1..3. A per-actor Reset log id collided with a state-event log id. Fixed with an 8-bit tag
  and a 56-bit payload; the first failing bad_wifi seed was 10576.
* A `converge` failure after a load: a post-load state event could arrive before its Reset, get rejected (or
  applied), and then be lost or kept because the Reset used only a sequence comparison. Fixed with an
  epoch-aware Reset keep, a last-authoritative HP/death copy, and a retry queue for state events that arrive
  before the Reset baseline. The failing seeds were 1223 and 1226.
* A `converge` failure with a client prediction on top of a post-load event: the Reset kept the predicted HP
  instead of the last authoritative HP. Fixed by restoring the authoritative copy at Reset; seed 26466.
* `death_all` initially passed 100 seeds because a client prediction had already marked the named actor dead,
  so the death handler's applied-death path never ran. The twin now runs for repeated deaths too.
* `no_position_match` initially passed because clients did not predict, so a hit applied to the wrong actor was
  still a valid authoritative outcome. Client prediction makes the intended target observable.

The committed `repro/` scenarios are from the final runs, after these fixes.

## Reading a failure

The fuzzer prints the seed, the oracle and the first detail, then writes:

* `fail_seedN_<oracle>.min.scenario.json` — the shrunk session, replayable with `--replay`;
* `fail_seedN_<oracle>.min.report.json` — violations, stats, ownership log and apply log.

Read the `apply_log` in the report from the first `VIOLATION`. A `converge` failure on a load is usually a
state/Reset ordering bug; a `stale_applied` is an epoch/sequence check that did not run; a `double_apply` is a
message id that repeated for a different message, or a dedupe path that was skipped. The model's `idem` is an
8-bit tag plus a 56-bit payload, so two message kinds can never share an id.

## What this does not cover

* **Engine hooks.** No `AIComponent`, no `GameObject`, no transforms, hitboxes, animations, `SetActive`, or
  IL2CPP. It cannot prove that the real apply path calls the rules at the right time.
* **The real network stack.** The framework's `LossyLink` models latency, loss, duplication and corruption;
  it is not the mod's transport, serialization or handshake. Real MTU, timing and socket behaviour need the
  in-game bots and the bad-link relay.
* **Real save files.** `Save`/`Load` are an in-memory snapshot of actor HP/dead and the door. The manual
  save-transfer helper and the owner install's saves are not touched.
* **Ownership handoff.** The host owns every AI actor in this model. There is no Transfer/Ack/Commit
  handshake, no nearest-player ownership, no companions. Only Grant and world/actor epoch bumps are modeled.
* **Inventory, encounters and multiple doors.** `Pickup`, `Drop`, `Spawn`, `Join` and `Leave` ops are counted
  and ignored. The model has one activation object.
* **Continuous AI movement.** Actors stay where the host put them. There is no AI tick and no actor position
  drift. Position staleness only comes from the deliberate aim spread and stale replays.
* **Repair/digest traffic.** `repairs()` is 0. The reliable event stream retransmits; the
  `repairs_after_quiescence` oracle is therefore trivially green, not a tested repair path.
* **Exact floating point HP.** HP is integer permille. This matches the comparison order in the mod but not
  every float edge case.
* **Client prediction fidelity.** Prediction is a single local HP subtraction with a last-authoritative copy
  used at reset. It is not the game's animation, hit reaction or UI.
* **Player HP/death, chat, quests, loot, encounters.** Out of scope.

The fuzzer only sees what `view()`, `digest()` and the apply/ownership logs report. A bug in a field the view
does not contain, or in a message that is not logged, is invisible. Grow the view/log and add a twin before
trusting a green run.

## Safety

No game launch, no live script, no install/save modification, no guard-patch change, no hub tool edit. The
build is in `%TEMP%`; the repo only gains `qa/fuzz/`.
