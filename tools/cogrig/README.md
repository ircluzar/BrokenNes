# cogrig: the shared timing rig (RIG-TIMING)

One script gives the verdict of a speed try: **keep**, **revert** or **unclear**. It runs two arms (A = base, B = try)
interleaved on one PC, in A B B A blocks, checks that the PC is idle around every block, and applies one frozen
sequential rule (`cogrig-hl1`, constants in `rule.json`). Plan: `docs/projects/cognitive-climb/PLAN.md`.

Python 3 standard library only. Run everything with `python -I`. Nothing here imports numpy.

```
python -I tools/cogrig/cogrig.py selftest --quick          # 1 minute, no PC load to speak of
python -I tools/cogrig/cogrig.py idle [--survey 600]       # is this PC idle enough? (read-only)
```

## A try, start to finish

```
# once per (bench recipe, PC): the cell
cogrig.py cell new x86-sc98 --pc ZIRCON --runner "<template>" --presets sc98 --clock wall \
          --warm-units 100 --timed-units 500 --min-free-mb 3000 [--mode switch|build] [--q 1] [--leg-s 70]
cogrig.py certify --cell x86-sc98@ZIRCON --step pilot|aa|null|builds|plant|pairs|finish --lease TOKEN --build <dir on the PC>

# per try: the pre-registration, then the run
cogrig.py session --cell x86-sc98@ZIRCON --ticket C:/BrokenNes-work/cog/X86-JIT/t007 \
          --a "build=C:\brokennes\x86\bin\m1" --b "build=C:\brokennes\x86\bin\m1;env=X86_TRY=1" [--expect identical]
cogrig.py drive --session C:/BrokenNes-work/cog/X86-JIT/t007/rig --pc ZIRCON --lease TOKEN      # or --local
cogrig.py verdict --session C:/BrokenNes-work/cog/X86-JIT/t007/rig                              # recompute any time
```

| Where | What |
|---|---|
| `C:/BrokenNes-work/cog/<CLIMB>/t<NNN>/rig/` | `session.json`, `blocks.jsonl`, `verdict.json`, `chunk_log.jsonl`, `legs/` |
| `C:/BrokenNes-work/cog/cells/<cell>@<PC>.json` | cell recipe and certificate (`--cells DIR` or `COGRIG_CELLS` to move it) |
| `C:\brokennes\cog\rig\<id>\` on a fleet PC | chunk working folder |

Exit codes of `verdict` and `drive`: **0 keep, 10 revert, 20 unclear, 30 infra** (never counted as a try),
**11 more blocks needed** (`verdict` only), 2 usage or refused. `chunk`: 0 decided or plan exhausted, 11 more chunks
needed, 12 a foreign workload process was seen, 3 invalid session.

## Reading a verdict

- `ratio` = time B / time A; `gain` = 1 - ratio; `speedup` = 1 / ratio. `interval` is on the ratio.
- `reason`: `keep`; `slower` (B is slower); `below_cdc` (any gain is below the cell's certified detectable change);
  `exactness` (`--expect identical` and the hashes differ); `straddles` / `real_below_floor` (16 blocks, no decision);
  infra: `nondeterministic`, `rig_dirty`, `rig_drift`, `foreign_job`, `rig_chunk_fail`, `rig_plan_exhausted`.
- `provisional: true` means the cell is not certified (or its certificate lapsed or changed): the verdict cannot merge.
- `regression` (for `--guard` sessions): the upper bound is below 0 and the estimate is at or below minus the keep floor.
- `ratio_all_quads` is the same estimate with the dirty quads left in. A large difference from `ratio` is a warning.
- An estimate from an early stop (look 0 or 1) is biased high. The merge-time re-measure corrects it.
- A second measurement is a new session, judged alone. There are no extensions.

## The rule `cogrig-hl1`

- **Leg**: one runner process. **Quad**: 4 legs of one preset in order ABBA or BAAB; the order of quad `i` is the low
  bit of `sha256(seed + ":" + i)`, `seed = sha256(session id)`. **Quad value** `y = mean(ln A) - mean(ln B)`.
- **Block**: `q` quads of every preset; `y = sum(w_g * mean(y_g))`. The block is the only statistical unit.
- Estimate: Hodges-Lehmann (median of the Walsh averages). Interval: `[W(T+1), W(M-T)]`, exact signed-rank levels.
- Looks only at 6, 9, 12, 16 clean blocks with T = 0, 2, 7, 21 (levels 1/64, 3/512, 19/4096, 429/65536).
- `delta = -ln(1 - cdc)`; keep floor `phi = (2/3) * delta`. At each look, in order:
  nondeterministic (infra) > exactness (revert) > `L > 0 and theta >= phi` and no preset guard failure (keep) >
  `U < 0` (revert, slower) > `U < delta` (revert, below_cdc) > continue, or unclear at 16.
- `--fixed N`: one look at N blocks with the largest T whose exact one-sided level is <= 2.5% (certification steps).
- Build mode adds the build-layout term `tau` of the certificate to both bounds (`c_tau = 2.3`).

## Noise sources and what answers each

| Source | Answer in the rig |
|---|---|
| Linear drift inside a quad (thermal, cache warm-up) | ABBA / BAAB cancels it exactly |
| Position effects (first leg slow) | the per-quad coin turns them into symmetric noise |
| Slow drift, random walk over the session | every comparison is inside one quad |
| Outlier blocks, heavy tails | rank-based interval; twin spread is recorded, never used to drop |
| CPU bursts from other processes | foreign CPU per leg (job-object accounting) marks the quad dirty; it is re-run |
| Background load before or after | 5 s busy sample, CPU and memory canaries before and after each quad |
| Another emulator or job on the PC | workload process check; the chunk ends with `foreign_job` |
| Reboot, long pause | uptime check; primer legs again after a reboot or 15 minutes without a leg |
| Process start-up, JIT tiering, first-touch | the runner's frozen warm-up window; proven by the W vs 2W pilot |
| Build layout (alignment) in two-exe comparisons | `switch` mode avoids it; `build` mode widens the interval by `tau` |
| Peeking, extending, re-running until it passes | session hash, fixed looks, schedule check, no extensions |
| Unseen interference (disk, throttling without CPU use) | canaries and `rig_drift` only: a stated limit |

## Runner contract

One command line per leg: one arm, one preset, a fresh process. Template placeholders: `{build} {preset} {out} {arm}`
(also `{python}` and `{cogrig}` = this folder). The template is split first and filled after, so paths may hold spaces.
Environment: the arm's own variables plus `COGRIG_SESSION`, `COGRIG_ARM`, `COGRIG_PRESET`, `COGRIG_OUT`,
`COGRIG_WARM_UNITS`, `COGRIG_TIMED_UNITS`. Exactly one such line on stdout and exit code 0:

```
COGRIG v1 key=<preset> ms=<float> clock=cpu|wall units=<int> hash=<hex> work=<int> [cpu_ms=<f>] [wall_ms=<f>] [plant_ms=<f>] [warm_ms=<f>] [gc=<g0>/<g1>/<g2>]
```

`ms` is the time over the frozen timed window only. `hash` covers every frame of the window. `work` is the guest
instruction count or 0. Two legs of one arm and preset that differ in `hash`, `work` or `units` end the session as
`nondeterministic`.

| Adapter | Use |
|---|---|
| `runners/x86.py` | Workshop `--x86boot --loadstate --framelog`; window = frames [warm, warm+timed). Presets from `tools/x86bench/x86bench.py`, or `--presets-json`; `--states` / `--work` re-root the dev-PC paths |
| `runners/generic_cmd.py` | times any command as a whole (no warm-up split) |
| `runners/fake.py` | synthetic, for the self-test |
| `plant/CogPlant.cs` | planted work (`COGRIG_PLANT_ITERS`) and true null switch (`COGRIG_NULL`); **not linked into any project yet** |

Modes: `switch` (default: one exe, two environments) and `build` (two exes).

## Idle check and dirty rule

Load data only, never leg timings. Nothing is killed. Windows Update and Defender are not touched.

Before each quad (waits 30 s and retries up to 10 times, then the chunk ends; a quad that did not start is not dirty):
busy <= 3% of all logical CPUs over 5 s; free RAM >= the cell's `min_free_mb`; uptime >= 10 minutes; CPU canary
(sha256 of 16 MiB, minimum of 9) and memory canary (64 MiB copy, minimum of 9) within 1.0% of the chunk reference.
A workload process (Workshop, dotnet, Mesen, EmuHawk, cor64, node, chrome, FleetJob) that is not ours **and used CPU
during the sample or is new** ends the chunk with `foreign_job`.

A quad is dirty when a leg has foreign CPU over 0.08 logical CPU, the post sample or a canary fails, the canaries
moved by more than 1.0%, the uptime went down, or a leg timed out (3x expected) or failed. A dirty quad stays in
`blocks.jsonl` with its reasons and is re-run at the end of the plan with the next coin. More dirty quads than
max(2, 25% of the planned quads) is the infra result `rig_dirty`.

Primer: one discarded leg per arm at the start of chunk 0, after a reboot, or after 15 minutes without a leg.

Cell fields `busy_max`, `foreign_max`, `canary_tol`, `foreign_names` exist so a smoke run can pass on a busy PC.
**A cell with loosened limits is never certified.**

## Certifying a cell

Per PC name and recipe, on an exclusive `timed` lease (`C:/BrokenNes-work/cog/lease.py`). Never on a shared PC.

| Step | `certify --step` | Runs | Pass |
|---|---|---|---|
| C0 | `pilot` | 8 A/A blocks; 12 fixed blocks W vs 2W warm-up | leg time fits the chunk budget; W vs 2W is not keep or slower (else double `--warm-units`, `cell new --force`, repeat) |
| C1 | `aa` | 48 fixed A/A blocks | mean within 2 SE of 0; fair-sign p > 0.05; replay gives the CDC; at most 1 alarm in the 3 real 16-block segments |
| C2 | `null` | `COGRIG_NULL=1` on vs off, 16 fixed | not keep, not slower, abs(theta) < phi/2 |
| C3 | `builds` (`build` mode) | 6 dead-code builds, 12 fixed each (`--variants v1=DIR,..`) | hash-identical; none alarms with the final `tau`; C1 replay repeated with `tau` |
| C4 | `plant` | arm A planted (`--plant-iters N` = the iterations that cost 1.0 delta): 4 sequential at 1.0, 1 at 2.0, 16 fixed at 0.5 | keep in >= 3 of 4; keep by the second look; estimates match the measured truth |
| C5 | `pairs` | a known pair (`--a --b --pair-name`) | recorded; the caller gates it |
| | `finish` | | status `certified`, `tau-provisional` (build cell without C3) or `provisional` (C0 + C1 only); lapses after 14 days |

The CDC is the smallest value of 0.5, 0.75, 1, 1.5, 2, 3, 5% at which the rule, replayed 2,000 times on the stored
A/A blocks with fresh random signs, gives keep + slower <= 5%, keep >= 90% with +delta, keep >= 99% with +2 delta
and unclear <= 10%. `cogrig.py replay --cell C@PC` shows the table. Rule of thumb: the block SD should be at most
0.7 x CDC (0.5 x with outlier blocks).

## Self-test (`selftest --full`, 2026-12-04, seed 20261204, 2,000 sessions per row, CDC 1%)

| Model | keep at 0% | slower at 0% | keep at 0.5% | keep at 1% | keep at 2% | keep at 5% | infra at 1% |
|---|---|---|---|---|---|---|---|
| M1 normal | 0.05% | 1.40% | 27.75% | 97.20% | 100% | 100% | 0 |
| M2 student t3 | 0.15% | 1.35% | 24.45% | 97.05% | 100% | 100% | 0 |
| M3 ramps | 0.45% | 1.95% | 27.00% | 97.05% | 100% | 100% | 0 |
| M4 random walk | 0.60% | 1.70% | 26.65% | 96.35% | 100% | 100% | 0 |
| M5 outlier blocks (leg SD 0.5%) | 0.20% | 1.05% | 24.35% | 94.65% | 99.95% | 100% | 0 |
| M6 bursts, reported and dropped | 0.35% | 1.50% | 26.95% | 93.45% | 98.55% | 99.00% | 3.45% |
| M7 bursts, unseen (report only at 1%) | 0.90% | 1.45% | 24.35% | 79.10% | 99.90% | 100% | 0 |
| M8 two tiering modes | 1.10% | 1.45% | 25.85% | 95.20% | 100% | 100% | 0 |
| M9 first leg slow | 0.55% | 1.45% | 24.85% | 96.70% | 100% | 100% | 0 |
| M10 slot bias AR(0.7) | 0.50% | 1.75% | 25.45% | 96.10% | 100% | 100% | 0 |

Sign-only null, 200,000 sessions: the interval excluded 0 from above at some look in 2.371%, from below in 2.374%
(limit 2.7%, Monte Carlo SE 0.035%). The fast simulator and the real `judge` path agreed on 1,200 of 1,200 sessions.

## Where this differs from the build spec

- **The 2.5% false-keep bound is measured, not "by construction".** The four exact levels add up to 3.27%, so a union
  bound does not give 2.5%. The looks are nested and the measured any-look rate is 2.37%.
- **`verdict` has exit code 11** (more blocks needed) and `chunk` has 12 (`foreign_job`).
- **Rows 1 and 2 (nondeterministic, exactness) are checked after every quad**, not only at looks. They do not depend
  on timings.
- **Foreign workload check needs activity**: a process with a listed name counts only if it used >= 0.05 s CPU in the
  sample or is new. Stale `dotnet ... --help` processes sit on three fleet PCs and would block those PCs for ever.
- **A reboot is detected by the uptime going down**, not by comparing boot times (clock steps move a computed boot time).
- **Every `blocks.jsonl` line carries `session_sha256`**, and `session.sha256` is written beside the session before
  the first leg. The certificate hash in a session covers the recipe, limits and certified numbers, not the whole
  file, so sentinel counters can change without making sessions provisional.
- **Dirty quads are replaced after the last planned quad.** A block with a dirty quad is skipped by earlier looks.
- **Plant check (C4) tolerances include the standard error**: max(0.25 delta, 15% of truth, 2.5 SE), on the mean of a
  dose's sessions; the dose ratio is 2 within max(20%, 2.5 relative SE). The spec's fixed tolerance is about one
  standard error of a 6-block session at s = 0.6 delta: a correct rig would fail it about one time in three.
- **`tau_upper80`** is in the schema but the spec gives no formula; it is written as null.
- **x86 cells are `clock=wall`**: the framelog's per-frame ms is a stopwatch, and Workshop used more CPU time than
  wall time in the smoke run (it is not single-threaded).
- Extra reasons: `foreign_job`, `rig_chunk_fail`, `rig_plan_exhausted` (driver-level infra results).

## Not built or not proven yet

- `drive --pc` (fleet jobs through `E:/fleet/jobs.py`) is written but **has never run on a fleet PC**. It starts jobs
  with `low=False`: the fleet's default BelowNormal priority would add noise.
- `certify` was exercised only through the fake runner (pilot, aa, null, plant, finish). `builds` and `pairs` have
  no test. The pilot's optional A/A of two clock or affinity settings is not built. The nightly A/A sentinel and
  the certificate lapse on sentinel alarms or fingerprint change are not built (only the 14-day expiry is checked).
  The fingerprint is gathered for `--local` only.
- `CogPlant.cs` is not linked into Workshop or cor64, so no real bench prints `plant_ms` and C2/C4 cannot run on a
  real cell yet. N64, SNES, Sega, NES and GB adapters are their climbs' work.
- `runners/x86.py` on a fleet PC needs a presets JSON (or `tools/x86bench` beside it) and the `--states` re-root.
- The process-tree CPU accounting (job object) worked on the dev PC as a normal user. As the fleet SSH job user it
  is untested. Defender (`MsMpEng`) CPU was unreadable on the dev PC without admin rights.
- Not simulated: the `tau` term, multi-preset blocks, the drift guard factor 2.0.
