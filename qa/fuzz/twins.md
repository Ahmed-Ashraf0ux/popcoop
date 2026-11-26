# PopCoop mutation twins

Five past-bug switches are compiled into `popcoop_target.cpp` and registered in `TargetInfo`. Each was run
through the hub driver with 100 seeds and required to fail, shrink, and keep failing on replay. The shrunk
scenario and the JSON report for every twin are committed under `qa/fuzz/repro/<bug>/`.

Run:

```powershell
$env:COOPFUZZ_BUILD_DIR = "$env:TEMP\popcoop-fuzz-build"
python -I "C:\coop-anything\tools\fuzz\run.py" --target popcoop --bug <bug> --count 100 --no-build --out "$env:TEMP\popcoop-fuzz-out\twins\<bug>"
```

## Result

| Twin | Expected oracle | Fired | Seed | Machines (run → shrunk) | Shrunk | Committed evidence |
|---|---|---|---|---:|---|---:|---|
| `hp_overwrite` | `converge` or `stale_applied` | `converge` | 1 | 3 → 2 | 1 op | `qa/fuzz/repro/hp_overwrite/` |
| `death_all` | `converge` | `converge` | 74 | 4 → 3 | 3 ops | `qa/fuzz/repro/death_all/` |
| `stale_accept` | `stale_applied` | `stale_applied` | 1 | 3 → 2 | 2 ops | `qa/fuzz/repro/stale_accept/` |
| `double_apply` | `double_apply` | `double_apply` | 1 | 3 → 3 | 1 op | `qa/fuzz/repro/double_apply/` |
| `no_position_match` | `converge` | `converge` | 1 | 3 → 3 | 1 op | `qa/fuzz/repro/no_position_match/` |

All five runs exited 1. All five minimized scenarios replay with exit 1. The `stale_accept` minimized scenario
has `converge` as its first violation and `stale_applied` later in the same report; the full 100-seed run's
first violation is `stale_applied` (see the seed line below).

Original run folders (before copying the first failure of each run into `repro/`):

```
%TEMP%\popcoop-fuzz-out\twins\hp_overwrite\fail_seed1_converge.min.report.json
%TEMP%\popcoop-fuzz-out\twins\death_all\fail_seed74_converge.min.report.json
%TEMP%\popcoop-fuzz-out\twins\stale_accept\fail_seed1_stale_applied.min.report.json
%TEMP%\popcoop-fuzz-out\twins\double_apply\fail_seed1_double_apply.min.report.json
%TEMP%\popcoop-fuzz-out\twins\no_position_match\fail_seed1_converge.min.report.json
```

The runner uses a separate `--out` folder per twin, so two twins with seed 1 cannot overwrite one another's
report.

## First failure lines

```
hp_overwrite:     FAIL seed 1 (3 machines): converge: host #201 ... hp0 dead ... vs m1 ... hp950 ...
death_all:        FAIL seed 74 (4 machines): converge: host #203 ... hp60 ... vs m1 ... hp0 dead ...
stale_accept:     FAIL seed 1 (3 machines): stale_applied: older ownership epoch applied (have 6): m2 pos ref=#200 epoch=5 ...
double_apply:     FAIL seed 1 (3 machines): double_apply: applied twice: m0 intent ... idem=710000000000001 ...
no_position_match: FAIL seed 1 (3 machines): converge: host #202 ... hp1000 ... vs m1 ... hp600 ...
```

## Why each oracle can see the twin

* `hp_overwrite` — the peer applies an older higher HP stamped with the current epoch. In a clean run the
  `hp >= local` check rejects it; with the twin it heals. The late replay at heal puts the higher HP after
  every real hit, so the final state shows the heal as a `converge` failure (a client above the host).
* `death_all` — a remote dead state kills every local actor, not only the one named by the event. The host
  still has the other actors alive, so `converge` fails. The twin runs for both an applied death and a
  repeated death, because clients predict kills and may have already marked the named actor dead.
* `stale_accept` — a pre-load death with the previous world/actor epoch is applied instead of rejected. The
  host's load restored the actor, so the client ends dead and `stale_applied` fires on the accepted old epoch;
  `converge` also fails because the worlds differ.
* `double_apply` — the host skips the ordered intent stream's duplicate check, so the same `(client, epoch,
  seq)` intent is accepted twice with one `idem`. `double_apply` fires on machine 0.
* `no_position_match` — the host applies a hit to the first actor in the world instead of the actor nearest
  the named position. The client has predicted the hit on its target; the host damages or ignores a different
  actor, so the target stays lower on the client and `converge` fails.

## Reproduce a twin

```powershell
# full sweep (must fail)
python -I "C:\coop-anything\tools\fuzz\run.py" --target popcoop --bug death_all --count 100 --no-build --out "$env:TEMP\popcoop-fuzz-out\twins\death_all"

# committed shrunk repro (must exit 1; inspect VIOLATION lines)
python -I "C:\coop-anything\tools\fuzz\run.py" --target popcoop --replay qa/fuzz/repro/death_all/scenario.json --no-build --out "$env:TEMP\popcoop-fuzz-out\repro-check"
```

The scenario JSON carries `"mutations": ["<bug>"]`, so replay re-enables the same twin without `--bug`.
