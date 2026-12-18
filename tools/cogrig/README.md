# cogrig: the shared timing rig (RIG-TIMING)

One script gives the verdict of a speed try: **keep**, **revert** or **unclear**. It runs two arms (A = base, B = try)
interleaved on one PC, in A B B A blocks, checks that the PC is idle around every block, and applies one frozen
sequential rule (`cogrig-hl3`, constants in `rule.json`). Plan: `docs/projects/cognitive-climb/PLAN.md`.

Python 3 standard library only. Run everything with `python -I`. Nothing here imports numpy.

```
python -I tools/cogrig/cogrig.py selftest --quick          # 2 to 3 minutes, one core
python -I tools/cogrig/cogrig.py selftest --full           # 4 minutes, one core
python -I tools/cogrig/cogrig.py idle [--survey 600]       # is this PC idle enough? (read-only)
```

## A try, start to finish

```
# once per (bench recipe, PC): the cell
cogrig.py cell new x86-sc98 --pc ZIRCON --runner "<template>" --presets sc98 --clock wall \
          --warm-units 100 --timed-units 500 --min-free-mb 3000 [--mode switch|build] [--q 1] [--leg-s 70] [--no-quad-primer]
cogrig.py certify --cell x86-sc98@ZIRCON --step pilot|aa|null|builds|plant|pairs|finish --lease TOKEN --build <dir on the PC>

# per try: the pre-registration, then the run
cogrig.py session --cell x86-sc98@ZIRCON --ticket C:/BrokenNes-work/cog/X86-JIT/t007 \
          --a "build=C:\brokennes\x86\bin\m1" --b "build=C:\brokennes\x86\bin\m1;env=X86_TRY=1" [--expect identical]
cogrig.py drive --session C:/BrokenNes-work/cog/X86-JIT/t007/rig --pc ZIRCON --lease TOKEN      # or --local
cogrig.py verdict --session C:/BrokenNes-work/cog/X86-JIT/t007/rig                              # recompute any time
```

| Where | What |
|---|---|
| `C:/BrokenNes-work/cog/<CLIMB>/t<NNN>/rig/` | `session.json`, `session.sha256`, `blocks.jsonl`, `verdict.json`, `chunk_log.jsonl`, `legs/` |
| `C:/BrokenNes-work/cog/cells/<cell>@<PC>.json` | cell recipe and certificate (`--cells DIR` or `COGRIG_CELLS` to move it) |
| `C:\brokennes\cog\rig\<id>\` on a fleet PC | chunk working folder |

Helper verbs: `buildsha <build>` (hash of a build as it is on this PC), `rigsha` (version of this rig code),
`pack --session DIR` (manifest of a session folder for the verified pull-back), `chunk --max-quads N`.

Exit codes of `verdict` and `drive`: **0 keep, 10 revert, 20 unclear, 30 infra** (never counted as a try),
**11 more blocks needed** (`verdict` only), 2 usage or refused. `chunk`: 0 decided or plan exhausted, 11 more chunks
needed, 12 a foreign workload process stayed through the retries, 13 another chunk holds the session folder,
3 invalid session (wrong host, build missing or its hash differs, block lines lost).

## Reading a verdict

`verdict.json` is schema 2 (`schemas/verdict.schema.json`). It is written through a temporary file and `os.replace`:
a reader sees the old file or the whole new one.

- `ratio` = time B / time A; `gain` = 1 - ratio; `speedup` = 1 / ratio. `interval` is on the ratio.
- `reason`: `keep`; `slower` (B is slower); `below_cdc` (any gain is below the cell's certified detectable change);
  `exactness` (`--expect identical` and the hashes differ); `straddles` / `real_below_floor` (16 blocks, no decision);
  infra: `nondeterministic`, `no_hash`, `rig_dirty`, `rig_drift`, `rig_not_idle`, `rig_primer_failed`, `foreign_job`,
  `rig_chunk_fail`, `rig_plan_exhausted`. `reason_detail` names the cause in words (which check, which numbers).
- `host`: the PC that measured, read from `COMPUTERNAME` where the legs ran. `arms`: per arm the build path, the
  build's sha256 as measured on that PC, and the environment. `runner`: the command template.
- `audit`: sha256 of `blocks.jsonl`, the block values, the rig code version, Python version, the chunk's and the
  legs' process priority, the inherited `DOTNET_*` / `COMPlus_*` variables, the probe kind, how many quads were
  started against how many were recorded, and the same facts about the process that judged.
- `noise`: the arm-blind diagnostics (below). They never change keep or revert.
- `provisional: true` means the cell is not certified (or its certificate lapsed or changed), a build hash was not
  registered in the session, or the idle probe was the fake one on a real PC: the verdict cannot merge.
- `regression` (for `--guard` sessions): the upper bound is below 0 and the estimate is at or below minus the keep floor.
- `ratio_all_quads` is the same estimate with the dirty quads left in. A large difference from `ratio` is a warning.
- An estimate from an early stop is biased high: in the self-test a kept true 1.000% gain is reported as 1.057% on
  average. The merge-time re-measure corrects it.
- A second measurement is a new session, judged alone. There are no extensions.

## The rule `cogrig-hl3`

- **Leg**: one runner process. **Quad**: one discarded primer leg of the quad's first arm, then 4 timed legs of one
  preset in order ABBA or BAAB; the order of quad `i` is the low bit of `sha256(seed + ":" + i)`,
  `seed = sha256(session id)`. **Quad value** `y = mean(ln A) - mean(ln B)`.
- **Block**: `q` quads of every preset; `y = sum(w_g * mean(y_g))`. The block is the only statistical unit.
- Estimate: Hodges-Lehmann (median of the Walsh averages). Interval: `[W(T+1), W(M-T)]`, exact signed-rank levels.
- Looks only at 6, 9, 12, 16 clean blocks with T = 0, 2, 7, 21 (levels 1/64, 3/512, 19/4096, 429/65536).
- `delta = -ln(1 - cdc)`; keep floor `phi = (2/3) * delta`. At each look, in order:
  nondeterministic (infra) > exactness (revert) > `L > 0 and theta >= phi` and no preset guard failure (keep) >
  `U < 0` (revert, slower) > `U < delta` (revert, below_cdc) > continue, or unclear at 16.
- `--fixed N`: one look at N blocks with the largest T whose exact one-sided level is <= 2.5% (certification steps).
- Build mode adds the build-layout term to both bounds: `c_tau = 2.3` times the **upper 80% bound** of `tau`.

### What the interval promises (corrected)

The chance that the interval excludes the truth on one given side at some look, with blocks whose signs are fair coins:

| Blocks | One-sided any-look error |
|---|---|
| independent and equally noisy | **2.40%** (measured 2.354% / 2.382% in 200,000 sessions) |
| exact worst case over every ordering of block sizes | **1843/65536 = 2.81%** (the noise grows during the session) |
| exact best case | 1168/65536 = 1.78% |

The worst and best cases are exact enumerations (`tests/test_estimator.py`: the worst-case count is checked by full
enumeration for the ascending order and searched over random orders and hill climbs, none above 1843). The earlier
claim "at most 2.5%" was true only for equally noisy blocks. **The false-keep ceiling of the rule is 2.81%, not 2.5%.**
A real false keep also needs `theta >= phi`, so the measured rates are far below it (table). Self-test limits: iid
sign-only null 2.70%; growing-noise sign-only null 2.92% (2.81% + 3 Monte Carlo SE; measured 2.844% / 2.819%);
simulation rows 3.92% (2.81% + 3 SE of 2,000 sessions). The four exact levels add up to 3.27%, so a union bound
does not give either number.

## Noise sources and what answers each

| Source | Answer in the rig |
|---|---|
| Linear drift inside a quad (thermal, cache warm-up) | ABBA / BAAB cancels it exactly |
| First leg after a pause is slow (idle check, canaries, sleep) | the quad primer leg takes it; without the primer the coin only turns it into noise that can hide a 1% gain |
| Slow drift, random walk over the session | every comparison is inside one quad |
| Outlier blocks, heavy tails | rank-based interval; twin spread is recorded and named (`leg_outliers`), never used to drop |
| CPU bursts from other processes | foreign CPU per leg (job-object accounting) marks the quad dirty; it is re-run. Unknown foreign CPU = dirty |
| Background load before or after | 5 s busy sample, CPU and memory canaries before and after each quad |
| The PC is slower than when it was certified, or than at the session's first chunk | canary reference checked against the session's first and the cell's certified reference |
| Another emulator or job on the PC | workload process check, retried; a lasting one ends the chunk with `foreign_job` |
| Reboot, long pause | uptime check; primer legs again after a reboot or 15 minutes without a leg |
| Process start-up, JIT tiering, first-touch | the runner's frozen warm-up window; pilot checks `head_ms` and W vs 2W |
| Leg-level modes (tiering lottery, two speeds) | named when strong (`leg_outliers`); otherwise the certification replay must absorb them in the CDC |
| Build layout (alignment) in two-exe comparisons | `switch` mode avoids it; `build` mode widens the interval by the upper bound of `tau` |
| Wrong PC, stale build, other rig code, other runtime variables | recorded where the legs run, refused by chunk and judge |
| Peeking, extending, re-running until it passes | session hash, fixed looks, schedule check, no extensions |
| Unseen interference (disk, throttling without CPU use) | canaries and `rig_drift` only: a stated limit |

### Quad primer (design choice)

The skeptic's models showed that a slow first leg after the pause between quads is the costliest noise the old rule
did not handle: +3% on the first leg cut the keep rate of a true 1% gain to 61% (P2n) or 23% (P3n, quiet legs), and
no reordering fixes it because the slow leg is always inside the quad. Two answers were on the table: detect it and
report "unclear with a reason", or remove it. The rig does both, and the primer is the default:

- One discarded leg of the quad's first arm runs before each quad. It takes the cold-start cost, and it makes every
  timed leg follow a leg of the same kind. With it P1 is 96.3%, P3 100%, P2 92.8%.
- It costs 25% more legs (5 per quad instead of 4). A session of 6 blocks is 30 legs instead of 24.
- `cell new --no-quad-primer` turns it off for a cell whose legs are long and proven free of the effect. Then the
  diagnostics below are the only guard.
- P2 keeps a residual: the second leg after the pause is still 0.9% slow, the primer cannot take that.

### Noise diagnostics (arm-blind, report only)

Computed from the clean quads with the arm labels removed, so they cannot favour an arm:

| Flag | Meaning | Statistic |
|---|---|---|
| `first_leg_slow` / `first_leg_fast` | timed leg 1 differs from leg 4 of the quad | signed-rank interval of leg 1 - leg 4 excludes 0, and the effect is over 0.75 delta |
| `quad_pattern` | outer legs differ from inner legs beyond what the estimate explains | (outer - inner) minus sign x theta |
| `leg_outliers` | same-arm twin legs disagree | at least 2 twin differences further than 4.5 robust SD from their median |

A flag goes into `noise.flags` and into `reason_detail` of an unclear or below-CDC verdict ("the cause may be the
rig, not the try"). Keep and revert are never changed by a flag: that would be a second, untested rule. Clean normal
noise carries a flag in 1.9 to 4.8% of sessions (limit 7%). Honest limits of the flags:

- A steady ramp (M3, D2) raises `first_leg_fast` in most sessions although ABBA cancels the ramp exactly. On such a
  cell the flag is a note about the drift, not a defect of the verdict.
- F4 (two leg speeds 2% apart, runs of 3 legs), H2 (noise that shrinks during the session) and the P2 residual are
  **not detectable inside one session**. Only certification answers them: an F4 cell certifies at 1.5 or 2%, not 1%.
- M7 (unseen 5% bursts) is named in only 45% of its missed sessions.

## Audit: who measured what

Every `blocks.jsonl` line carries a `rig` record written where the legs ran: `host` (COMPUTERNAME), `probe`
(real or fake), `rig_sha` (sha256 over this folder's files: code, `rule.json`, schemas, the preset tables and
`plant/CogPlant.cs`; `*.md` files are documentation and are not hashed), `python`, `priority`, `dotnet_env`,
`build_sha` per arm.
Each leg carries its own `priority`, `head_ms` and the source of its foreign-CPU number.

| Check | Where | Result |
|---|---|---|
| This PC is not the cell's PC | `chunk`, `drive` before the first leg | rc 3 / refused, no block written |
| A block line was measured on another host, or hosts are mixed, or a line has no host | `judge` | refused |
| Build missing, or its hash is not the one registered in the session | `chunk` before any leg, again at each chunk | rc 3 |
| Build hash in the lines differs from the session's, or changes inside the session | `judge` | refused |
| A line has no `session_sha256` | `judge` | refused |
| Rig code version or runtime variables change inside a session | `judge` | refused |
| A bad JSON line that is not the last | `read_blocks` | refused (a torn last line is dropped: that is a killed chunk) |
| `blocks.jsonl` has fewer lines than `chunk_log.jsonl` recorded | `judge`, next `chunk` | refused |
| Pulled folder differs from the PC's manifest (sha256, bytes, line count per file) | `drive --pc` | refused, the local folder is not touched |
| A second chunk in the same session folder | `chunk` | rc 13 (lock file with pid and boot time; stale locks are taken over) |

The hash of a build folder covers its top-level `.exe`, `.dll` and `.json` files (names and contents). `session`
registers the hashes when the build is on this PC; for a fleet session `drive --pc` fills them from the PC with
`buildsha` before the first leg. A session without registered hashes gives a provisional verdict.

`drive --pc` pulls the **whole** session folder (blocks, chunk log, session hash, leg logs) into a temporary folder,
verifies it against `pack`, and only then replaces the local files.

Priority: every leg is created with an explicit `NORMAL_PRIORITY_CLASS` (or `HIGH` if the recipe says so), whatever
the parent's class, and the class read back from the process is logged. A leg whose class differs from the recipe
makes its quad dirty.

## Runner contract
One command line per leg: one arm, one preset, a fresh process. Template placeholders: `{build} {preset} {out} {arm}`
(also `{python}` and `{cogrig}` = this folder). The template is split first and filled after, so paths may hold spaces.
Environment: the arm's own variables plus `COGRIG_SESSION`, `COGRIG_ARM`, `COGRIG_PRESET`, `COGRIG_OUT`,
`COGRIG_WARM_UNITS`, `COGRIG_TIMED_UNITS`, `COGRIG_HEAD_UNITS`, `COGRIG_QUAD_POS`, `COGRIG_QUAD_PRIMER`. Exactly one such line on stdout and exit code 0:

```
COGRIG v1 key=<preset> ms=<float> clock=cpu|wall units=<int> hash=<hex> work=<int> [cpu_ms=<f>] [wall_ms=<f>] [plant_ms=<f>] [warm_ms=<f>] [head_ms=<f>] [gc=<g0>/<g1>/<g2>]
```

`ms` is the time over the frozen timed window only. `hash` covers every frame of the window. `work` is the guest
instruction count or 0. Two legs of one arm and preset that differ in `hash`, `work` or `units` end the session as
`nondeterministic`. `head_ms` is the time of the first `COGRIG_HEAD_UNITS` units of the timed window (a tenth of
it): the pilot uses it to see warm-up leaking into the window. `hash=none` means "no evidence": a session with
`--expect identical` then ends as the infra result `no_hash`, never as a pass.

| Adapter | Use |
|---|---|
| `runners/x86.py` | Workshop `--x86boot --loadstate --framelog`; window = frames [warm, warm+timed). `--table fleet` = `runners/x86_presets_fleet.json` (sc98 and aoe as they are on a fleet PC under `C:\brokennes\x86\data`, real file names and sha256 from `fleet/x86_manifest.json`; covered by `rig_sha`). `--table dev` (default) = `tools/x86bench/x86bench.py`, else `runners/x86_presets.json` (11 presets, written by `--export-presets`). `--presets-json FILE` = any other table (not hashed). **Warm window: `--warm-units 600 --timed-units 1200`**; the presets' own 600 frames from the state are the cold window (35% slower, `C:/BrokenNes-work/cog/X86-JIT/MODEL.md`) |
| `runners/generic_cmd.py` | times any command as a whole (no warm-up split) |
| `runners/fake.py` | synthetic, for the self-test |
| `plant/CogPlant.cs` | planted work (`COGRIG_PLANT=1 COGRIG_PLANT_ITERS=N`) and true null switch (`COGRIG_NULL=1`). Linked into Workshop: `X86BootCli.Frame()` calls `Burn()` inside the frame's timed span; the framelog gets a 7th column (plant ms of the frame) and `x86.py` prints `plant_ms=`. Without `COGRIG_PLANT=1` it is off: 400 frames of sc98 gave the same frame hashes and instruction counts as main build m4d7b66, with `COGRIG_PLANT_ITERS` alone, with `COGRIG_NULL=1`, and in the `-p:CogRigDead=1` build (one extra method nothing calls: the cross-build null). cor64 does not link it |

Modes: `switch` (default: one exe, two environments) and `build` (two exes).

## Idle check and dirty rule

Load data only, never leg timings. Nothing is killed. Windows Update and Defender are not touched.

Before each quad (waits 30 s and retries up to 10 times, then the chunk ends; a quad that did not start is not dirty):
busy <= 3% of all logical CPUs over 5 s; free RAM >= the cell's `min_free_mb`; uptime >= 10 minutes; CPU canary
(sha256 of 16 MiB, minimum of 9) and memory canary within 1.0% of the chunk reference. The memory canary copies 16 MiB in a
fixed layout inside 8 blocks that the chunk process makes once and keeps (locked into memory, 290 MiB); per block the
fastest of 7 copies, and the value is the mean over the blocks without the fastest and the slowest. Why this shape,
measured on QUARTZ in the first fleet pilots: the copy time of two buffers depends on their distance in the address
space (two separate buffers land at a random distance: 5.5 to 7.6 ms for 64 MiB) and on the pages they got (same
layout, fresh blocks: 5.42 to 5.58 ms), and the pages a fresh allocation gets change over minutes (the median over
40 fresh blocks moved between 5.40 and 5.51 ms during one idle chunk and made 3 of 9 quads dirty). The first version
(one pair of buffers, not locked) came back 2% slower after a leg had made the system take its pages back. The
post-quad sample starts 10 s after the last leg's exit (`settle_s`): right after a leg the system clears the memory
the leg gave back, and a copy can be 5% slow; that is the leg's own after-effect, not the PC's state.
A workload process (Workshop, dotnet, Mesen, EmuHawk, cor64, node, chrome, python, pwsh, powershell, BrokenNes.Mcp)
that is not ours **and used CPU during the sample or is new** makes the check fail; it is retried like the other
checks, and only a process that lasts through the retries ends the chunk with `foreign_job`.

Canary reference: taken at the start of each chunk, and only after a load sample has passed (a reference taken on a
busy PC would hide the load). It must be within 1.0% of the session's first reference (from the first chunk's log) and, on a
certified cell, of the reference stored at certification (`canary_ref` in `session.json`). The stored reference is the
median of every chunk reference of the 48-block A/A (not its first sample: a PC whose memory canary moved during the
A/A is certified in that whole state). A chunk that
cannot get such a reference ends as not idle; three in a row end the session as `rig_not_idle`.

**Scope of the foreign CPU (hl3).** By default it is everything outside the leg's process tree over the whole leg
(job object). A runner may report `fgn_cpu=` measured over the span that matters, and that value is then judged
(`foreign_src` `runner_span`; the whole-leg value stays in the record as `foreign_cpu_leg`). `runners/x86.py` does:
its span is the warm-up frames plus the timed window, and it never starts before the Workshop's `x86boot: loadstate`
line reached `run.log` (the state load has finished; until 2026-12-12 the span began 1 s before the first frame, which
on a cold cell, warm 0, took in the load's own disk work and marked x86-cold@OPAL rig_dirty). The load is reported
apart: `load_ms=` (Workshop's read + load) and `load_s=` (process start to the loadstate line). Reason, measured on QUARTZ
(`C:/BrokenNes-work/cog/RIG-TIMING/diag/legdiag.py`, one sc98 leg, every process's CPU sampled each second): the
leg's first 20 s read 3.9 GB of disks and state, and the kernel works 5.5 to 6 CPU-seconds for it (System process
4.3 s, interrupt time 1.6 s, Defender 0.3 s). Over the whole 50 s leg that is 0.12 to 0.14 logical CPU, above the
0.08 limit on every leg, for work the leg causes itself. In the frames span the rest of the PC used 0.03.

A quad is dirty when a leg has foreign CPU over 0.08 logical CPU or an unknown foreign CPU, the post sample or a
canary fails, the canaries moved by more than 1.0%, the uptime went down, a leg's priority is not the recipe's, or a
leg (the quad primer included) timed out or failed. A dirty quad stays in `blocks.jsonl` with its reasons and is
re-run at the end of the plan with the next coin. More dirty quads than max(2, 25% of the planned quads) is the infra
result `rig_dirty`. Leg timeouts are cut so that a chunk ends before its job's hard limit instead of being killed.

Foreign CPU of a leg comes from the job object of the leg's process tree. Where a job object cannot be made, the
fallback is system busy time minus the runner's own `cpu_ms`; the source is recorded per leg.

Primers: one discarded leg per arm at the start of chunk 0, after a reboot, or after 15 minutes without a leg; and
the quad primer before each quad. Three failed chunk primers end the session as `rig_primer_failed`.

Cell fields `busy_max`, `foreign_max`, `canary_tol`, `foreign_names` exist so a smoke run can pass on a busy PC.
**A cell with loosened limits is never certified** (`finish` gives status `none`).

## Certifying a cell

Per PC name and recipe, on an exclusive `timed` lease (`C:/BrokenNes-work/cog/lease.py`): `drive --pc` renews the
lease before every chunk and refuses a token whose lease is not `timed`. Never on a shared PC.

A step that was interrupted (driver killed, dev PC restarted, SSH gone for good) is resumed by the same command
with the same `--stamp`: the session folder is adopted when it is the session the step would make (same id, cell,
arms, plan, timed window), a running job on the PC is waited for, a finished session's verdict is used without
running anything, and the cell is updated at the end. A different session under the same stamp is refused.

| Step | `certify --step` | Runs | Pass |
|---|---|---|---|
| C0 | `pilot` | 8 A/A blocks; 12 fixed blocks W vs 2W warm-up | leg time fits the chunk budget; the first tenth of the timed window costs at most 0.5 x CDC more than the rest (`head_ms`); W vs 2W is not keep or slower (without `head_ms` it must be `below_cdc`) |
| C1 | `aa` | 48 fixed A/A blocks | mean within 2.6 SE of 0; fair-sign p > 0.01; heavy-tail gate; replay gives the CDC; at most 1 alarm in the 3 real 16-block segments |
| C2 | `null` | `COGRIG_NULL=1` on vs off, 16 fixed. With `--null-build DIR`: the base build against a build of the same source plus one dead method (`-p:CogRigDead=1`), 16 fixed, in build mode | not keep, not slower, abs(theta) < phi/2; hashes identical |
| C3 | `builds` (`build` mode) | 6 dead-code builds, 12 fixed each (`--variants v1=DIR,..`) | hash-identical; none alarms with the final `tau`; C1 replay repeated with `tau` |
| C4 | `plant` | arm A planted (`--plant-iters N` = the iterations that cost 1.0 delta): 4 sequential at 1.0, 1 at 2.0, 16 fixed at 0.5 | keep in >= 3 of 4; keep by the second look; estimates match the measured truth |
| C5 | `pairs` | a known pair (`--a --b --pair-name`) | recorded; the caller gates it |
| | `finish` | | status `certified`, `tau-provisional` (build cell without C3), `provisional` (C0 + C1 only) or `none` (loosened limits); lapses after 14 days |

The CDC is the smallest value of 0.5, 0.75, 1, 1.5, 2, 3, 5% at which the rule, replayed 2,000 times on the stored
A/A blocks with fresh random signs, gives keep >= 93% with +delta, keep >= 99% with +2 delta and unclear <= 10%.
`cogrig.py replay --cell C@PC` shows the table. Rule of thumb: the block SD should be at most 0.7 x CDC.

Changes made in the fix round, with the reason for each:

- **The replay's alarm condition (keep + slower <= 5% at 0) is no longer a condition.** With fresh random signs it
  holds for any data whatever, so it proved nothing. The number is still in the table.
- **Margin and noise inflation.** A CDC from 48 blocks is itself noisy: on a clean simulated cell 6 to 11 of 40
  certificates came out one grid step too small (true keep rate at the CDC 88.8% instead of >= 90%). Raising the
  margin alone (0.93 or 0.95) left 4 of 40. The replay now also multiplies the A/A values by 1.10 (`cert_s_inflate`)
  before replaying: the size of the noise is known only to about 10% from 48 blocks. Measured after the change, 40
  draws per model, three seeds: **a few certificates still have a true keep rate under 90%, none under 85%.**
  Seed 20261204: none under 90% (lowest 96.7 / 91.7 / 96.8 / 90.1% on M1, M2, F4, P1). Seeds 31337 and 90210777
  (second skeptic): M1 3 of 37 and 1 of 38 certificates under 90% (lowest 87.6%), P1 2 of 39 and 2 of 40 (lowest
  88.7%). So "keep >= 90% at the CDC" holds for about 19 certificates in 20, and the worst seen is 87.6%.
  The cost: 8 of 40 clean cells certify at 1.5% instead of 1%.
- **Heavy-tail gate.** A cell whose A/A blocks have robust-SD ratio (SD / 1.4826 MAD) over 1.5, or a block further
  than 5 robust SD from the median, is refused: the replay overstated detection on such cells (outlier model O1:
  true 81% where the replay promised 90%). O1 is refused in 40 of 40 draws. The gate also refuses 9 of 40 student-t3
  cells and 2 of 40 P1 cells. **The thresholds are tuned on simulated noise only; no real cell has met them yet.**
- **C1 thresholds 2.6 SE and p > 0.01** instead of 2 SE and 0.05: with four checks at 5% each a perfect rig failed
  C1 about one time in six. `aa_attempts` counts the runs of the step in the cell file, so repeats are visible.
- **Plant check (C4) uses the certified block SD** for its standard error, not the SD of its own short sessions:
  a perfect rig passes 94.7% of the time instead of 83.3%.
- **Certified canaries** are stored in the cell and checked by every later chunk (above).
- **`tau`**: the cell stores the point estimate and `tau_upper80` =
  `sqrt(max(0, sum(theta^2) / 3.0701 - mean(se^2)))` over the six dead-code builds (3.0701 = 20th percentile of
  chi-square with 6 df). Sessions use the upper bound. Reason and cost, 2,000 sessions per row, block SD 0.7 delta:

| True tau | zero-gain try kept, with the upper bound | with the point estimate | with no tau term | true 1% kept (upper bound) | true 2% kept (upper bound) |
|---|---|---|---|---|---|
| 0 | 0.20% | 0.30% | 0.30% | 90.8% | 100% |
| 0.2% | 0.70% | 1.35% | 1.80% | 63.4% | 100% |
| 0.4% | 1.10% | 3.60% | 9.35% | 27.9% | 86.3% |
| 0.7% | 1.30% | 3.55% | 20.00% | 11.1% | 43.8% |

  The point estimate is 0 in 17.6% of certifications of a cell whose true tau is 0.2%, and it lets through 3.6%
  false keeps at tau 0.4%. The upper bound holds the false keeps under 1.3% everywhere. The price is power: **a
  build-mode cell with tau of 0.4% or more cannot hold a 1% CDC**; C3 repeats the replay with tau and such a cell
  certifies at 2% or more. Use `switch` mode wherever one exe can carry both arms.

## Self-test (`selftest --full`, 2026-12-04, seed 20261204, 2,000 sessions per row, CDC 1%, PASS in 230 s)

Rows M1 to M10 are the first round's models. D, P, F, O, A and H rows are the stats skeptic's models, kept as
permanent rows. `P1n` to `P3n` are P1 to P3 with the quad primer off. Leg SD 0.7% unless the row says otherwise.

| Model | keep at 0% | slower at 0% | keep at 0.5% | keep at 1% | keep at 2% | keep at 5% | infra at 1% | flag at 1% (non-keep sessions) |
|---|---|---|---|---|---|---|---|---|
| M1 normal | 0.40% | 1.55% | 25.25% | 96.45% | 100.00% | 100.00% | 0.00% | - |
| M2 student t3, unit variance | 0.10% | 1.25% | 24.65% | 96.90% | 100.00% | 100.00% | 0.00% | - |
| M3 normal + 0.4%/leg ramp in the quad + 1% over the session | 0.70% | 1.65% | 26.50% | 96.80% | 100.00% | 100.00% | 0.00% | first_leg_fast 75% |
| M4 normal + random walk across legs, step 0.35% | 0.70% | 1.75% | 26.05% | 95.15% | 100.00% | 100.00% | 0.00% | - |
| M5 10% of quads at 5x SD | 0.20% | 1.75% | 26.05% | 95.60% | 99.65% | 100.00% | 0.00% | leg_outliers 35% |
| M6 4% of legs +5%, reported as foreign CPU (dropped) | 0.35% | 1.90% | 26.40% | 94.25% | 98.45% | 99.15% | 3.60% | - |
| M7 4% of legs +5%, not reported (unseen) | 1.30% | 1.20% | 25.35% | 77.65% | 99.80% | 100.00% | 0.00% | leg_outliers 45% |
| M8 20% of legs +1% (two tiering modes) | 0.85% | 1.60% | 27.65% | 94.35% | 100.00% | 100.00% | 0.00% | - |
| M9 first leg of each quad +0.3% | 0.20% | 1.85% | 28.50% | 96.25% | 100.00% | 100.00% | 0.00% | - |
| M10 slot bias AR(0.7) per position + 0.35% white | 0.55% | 1.55% | 25.65% | 96.70% | 100.00% | 100.00% | 0.00% | - |
| D1 linear drift +10% over the run | 0.25% | 1.60% | 27.85% | 96.05% | 100.00% | 100.00% | 0.00% | - |
| D2 linear drift +50% over the run | 0.20% | 1.65% | 29.00% | 96.65% | 100.00% | 100.00% | 0.00% | first_leg_fast 93% |
| D3 warm-up curve +20% decaying (8 legs) | 0.45% | 2.15% | 27.25% | 97.05% | 100.00% | 100.00% | 0.00% | first_leg_slow 22% |
| D4 sine drift 5%, period 23 legs, random phase | 0.40% | 1.40% | 28.10% | 96.10% | 100.00% | 100.00% | 0.00% | - |
| P1 first leg after the pause +1% | 0.50% | 1.70% | 26.25% | 96.30% | 100.00% | 100.00% | 0.00% | - |
| P2 first leg after the pause +3%, second +0.9% | 1.05% | 1.65% | 28.30% | 92.80% | 100.00% | 100.00% | 0.00% | first_leg_slow 56% |
| P3 first leg after the pause +3%, leg SD 0.1% | 0.00% | 1.00% | 0.00% | 100.00% | 100.00% | 100.00% | 0.00% | - |
| P1n P1 without the quad primer | 0.75% | 1.90% | 24.95% | 91.90% | 100.00% | 100.00% | 0.00% | first_leg_slow 72%, quad_pattern 12% |
| P2n P2 without the quad primer | 2.45% | 1.15% | 15.35% | 60.85% | 100.00% | 100.00% | 0.00% | first_leg_slow 100%, quad_pattern 86% |
| P3n P3 without the quad primer | 3.00% | 1.90% | 8.15% | 22.95% | 96.75% | 100.00% | 0.00% | first_leg_slow 100%, quad_pattern 93% |
| F1 bimodal: whole quad +15% in 30% of quads | 0.40% | 1.80% | 27.45% | 96.45% | 100.00% | 100.00% | 0.00% | - |
| F2 bimodal: each leg +8% with p 0.25 | 2.15% | 1.60% | 8.75% | 17.25% | 38.10% | 99.70% | 0.00% | leg_outliers 55% |
| F3 bimodal: leg mode +8%, share 25%, runs of 6 legs | 1.45% | 1.50% | 23.50% | 66.90% | 89.75% | 100.00% | 0.00% | leg_outliers 93% |
| F4 bimodal: leg mode +2%, share 50%, runs of 3 legs | 1.15% | 1.45% | 23.25% | 77.50% | 100.00% | 100.00% | 0.00% | - |
| O1 1 in 10 quads: one leg +30% | 0.75% | 1.65% | 25.00% | 80.75% | 86.60% | 87.50% | 0.00% | leg_outliers 81% |
| O2 1 in 10 quads at 20x SD | 1.05% | 1.35% | 24.90% | 80.05% | 90.85% | 96.85% | 0.00% | leg_outliers 90% |
| A1 AR(1) rho +0.9 across legs | 0.00% | 1.35% | 3.70% | 100.00% | 100.00% | 100.00% | 0.00% | - |
| A2 AR(1) rho -0.8 across legs | 0.05% | 1.65% | 22.35% | 98.80% | 100.00% | 100.00% | 0.00% | - |
| A3 AR(1) rho +0.99 SD 3% + white | 0.70% | 1.55% | 28.95% | 96.10% | 100.00% | 100.00% | 0.00% | - |
| A4 period-4 pattern locked to the quad, 0.5% | 1.95% | 1.35% | 16.85% | 61.70% | 100.00% | 100.00% | 0.00% | quad_pattern 83% |
| H1 noise SD grows 0.2% to 2% over the run | 0.25% | 1.45% | 29.45% | 93.10% | 100.00% | 100.00% | 0.00% | - |
| H2 noise SD shrinks 2% to 0.2% over the run | 1.50% | 1.30% | 17.25% | 72.90% | 99.70% | 100.00% | 0.00% | - |

What the self-test requires of each row:

- Every row: false keep and false slower at 0% gain at most 3.92%. Highest measured: keep 3.00% (P3n), slower 2.15% (D3).
- "Hard" rows (M1-M6, M8-M10, D1-D4, P1-P3, F1, A1-A3, H1): keep at 1% >= 90%, keep at 2% and 5% as before.
- M7 (unseen bursts): keep at 1% is reported only (77.65%).
- "Collapse" rows (P1n-P3n, F2-F4, O1, O2, A4, H2) are **not** required to detect a 1% gain. Where a flag can see
  the cause, the missed sessions must carry it: `first_leg_slow` P1n 72% (limit 50), P2n 100% (90), P3n 100% (90);
  `leg_outliers` F2 55% (45), F3 93% (80), O1 81% (60), O2 90% (70); `quad_pattern` A4 83% (65).
  F4 (77.5%) and H2 (72.9%) have no flag: see "Noise diagnostics".
- F2, O1 and O2 lose gains of 2% as well (38%, 87%, 91% kept). A cell with such noise must not certify at 1%: the
  heavy-tail gate refuses O1; F2-like cells get a CDC of 3% or more from the replay or are refused.

Other parts: exact levels and the worst-case count (96 checks); the fast simulator against the real `judge` path
(1,200 of 1,200 sessions agree); the two sign-only nulls; the tau table; synthetic certification; 17 unit checks of
the audit helpers; 48 end-to-end scenarios through `runners/fake.py`, among them: host mismatch refused (by the
judge and where the legs run), stale build hash refused (both places, and a build replaced in mid session),
truncated pull refused, missing `session_sha256` refused, torn verdict impossible, second chunk refused, lines cut
from `blocks.jsonl` refused, unknown foreign CPU dirty, session-level and certified canary reference, warm-up leak
caught by the pilot, slow first leg named without the primer and absorbed with it.

Not simulated: multi-preset blocks beyond one end-to-end case, the drift guard factor 2.0 (its false infra rate
was about 0.7% in the skeptic's run and is not a self-test row).

## Where this differs from the build spec

- **The false-keep bound is 2.81% in the worst case and 2.40% for equal blocks**, not "2.5% by construction".
- **`verdict` has exit code 11** (more blocks needed); `chunk` has 12 (`foreign_job`) and 13 (locked).
- **Rows 1 and 2 (nondeterministic, exactness) are checked after every quad**, not only at looks. They do not depend
  on timings.
- **One extra discarded leg per quad** (the quad primer), default on.
- **Foreign workload check needs activity**: a process with a listed name counts only if it used >= 0.05 s CPU in the
  sample or is new. Stale `dotnet ... --help` processes sit on three fleet PCs and would block those PCs for ever.
- **A reboot is detected by the uptime going down**, not by comparing boot times (clock steps move a computed boot time).
- **Every `blocks.jsonl` line carries `session_sha256` and the `rig` record**, and `session.sha256` is written beside
  the session before the first leg. The certificate hash in a session covers the recipe, limits and certified
  numbers (CDC, s, tau and its upper bound, canaries), not the whole file, so counters can change without making
  sessions provisional.
- **Dirty quads are replaced after the last planned quad.** A block with a dirty quad is skipped by earlier looks.
- **Plant check (C4) tolerances include the standard error**: max(0.25 delta, 15% of truth, 2.5 SE), on the mean of a
  dose's sessions; the dose ratio is 2 within max(20%, 2.5 relative SE).
- **Certification conditions** differ as listed under "Certifying a cell".
- **x86 cells are `clock=wall`**: the framelog's per-frame ms is a stopwatch, and Workshop used more CPU time than
  wall time in the smoke run (it is not single-threaded).
- Extra reasons: `no_hash`, `rig_not_idle`, `rig_primer_failed`, `foreign_job`, `rig_chunk_fail`, `rig_plan_exhausted`.
- **Rule id `cogrig-hl3`** (2026-12-04, first fleet cell): the statistics are those of `cogrig-hl2`; what changed
  is the scope of the foreign-CPU check (frames span when the runner reports `fgn_cpu`, see "Idle check and dirty
  rule") and one judge fix (a quad cut after one arm's leg is no longer "not identical"). No cell was certified
  under hl2.
- **Rule id `cogrig-hl2`.** Sessions and certificates made under `cogrig-hl1` (the first smoke data) are refused or
  provisional: their lines have no host, no build hashes and no quad primer.

## Not built or not proven yet

- `drive --pc` (fleet jobs through `E:/fleet/jobs.py`) starts jobs with `low=False`; the legs set their own
  priority either way. While a chunk runs it holds one sleeping SSH session on the PC and starts nothing else
  there (every SSH command is a new `powershell.exe`, a foreign workload name). Transient SSH failures (rc 255,
  timeouts) are retried; a failed pull is repeated; a pulled copy that does not verify is never adopted.
  First run on a fleet PC: cell `x86-sc98@QUARTZ` (see "First real cell").
- `certify` was exercised only through the fake runner (pilot, aa, null, plant, finish). `builds` and `pairs` have
  no end-to-end test (the tau arithmetic is tested). The nightly A/A sentinel and the certificate lapse on sentinel
  alarms or fingerprint change are not built (only the 14-day expiry and the certified canaries are checked).
  The fingerprint is gathered for `--local` only.
- The heavy-tail gate and the diagnostic thresholds have seen simulated noise only.
- `CogPlant.cs` is linked into Workshop only (x86 frame loop). cor64 and the N64, SNES, Sega, NES and GB adapters
  are their climbs' work.
- The process-tree CPU accounting (job object) worked on the dev PC as a normal user. As the fleet SSH job user it
  is untested; the fallback exists for that case. Defender (`MsMpEng`) CPU was unreadable on the dev PC without
  admin rights.
- A verdict needs `chunk_log.jsonl`: `verdict` and `chunk` refuse a folder whose `blocks.jsonl` has lines and
  whose chunk log is missing. Lines cut from `blocks.jsonl` together with the matching chunk-log lines are still
  not detectable from the folder alone; the dev-side copy (which a pull may only extend) is the guard.
