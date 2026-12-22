# x86bench: speed + exactness bench for the x86 console

Part of the x86 3D speed plan (docs/projects/x86-3d-speed-plan.md, phase P0). It generalises the q2perf kit
(C:\BrokenNes-work\q2perf) into one tool. Each run loads a savestate with `Workshop --x86boot --loadstate`, runs N frames
and records:

- host ms per guest frame: mean, p50, p99, min, max, % of real time (70 Hz frames);
- guest instructions per frame;
- peak working set, private bytes, GC heap, allocated MB, GC counts;
- an FNV-1a hash of every frame's picture.

`ab` interleaves two builds. `diff` lists every non-identical frame with both pictures and a diff picture.
The plan's accuracy rule says every near-exact difference must be listed with a picture diff, and `diff` produces that list.

Run it with `python -I` from the repo root. `diff` needs Pillow.

## Workshop flags it uses (added with this tool, off by default)

| Flag | What it does |
|---|---|
| `--framelog FILE` | One line per frame: `index ms instr hash w h`. The last line is `# end frames N peak_ws_mb .. private_mb .. gc_heap_mb .. allocated_mb .. gc012 a/b/c`. The hash and the write happen after the frame's timed span. |
| `--frameshots DIR [--frameshotlist 3,17,40]` | Saves `fNNNNN.png` for the listed frames (every frame if there is no list), also after the timed span. |

Frame indices count every frame the run executes after `--loadstate`, starting at 0.
A build without these flags makes `run` stop with an error.

## Builds

Wherever the commands below take a build, give one of:

- a `BrokenNes.Workshop.exe` path;
- a folder holding that exe;
- a repo checkout. The tool builds it with `dotnet build -c Release` into
  `C:\BrokenNes-work\x86bench\bin\<dirname>_<commit>`, adding `_dirty<hash>` when there are uncommitted changes under
  Workshop/Windows/Core. A build already made for that commit is reused.

```
python -I tools/x86bench/x86bench.py build C:\BrokenNes-work\wt\my-branch      # prints the exe
```

## Presets

```
python -I tools/x86bench/x86bench.py presets
```

| Preset | Machine | State | What it shows |
|---|---|---|---|
| `q2` | WIN98-P3-866, `--video fx5200`, `--mem 256`, SB16, X86_NONIC=1, C: = q2_win98_fx5200_2gb.img, D: = q2_game.n98d | states\q2_demostart.bin | Quake II 3.05 GL, demo1 timedemo, 640x480. The state is frame 12746 of q2perf's mkstateb.sh (Enter on START.BAT + 30 frames). The timedemo draws from about +5 to +145, so 120 frames are the bench window. |
| `gf256` | WIN98-P166, `--video geforce` (GeForce 256 DDR, NVIDIA 5.32), SB16, C: = gf256_q2_c.img, CD = x86_cds\quake2.cue | states\gf256_q2_timedemo.bin | Quake II 3.05 GL demo1 timedemo on the GeForce 256, full screen. See "How the gf256 state was made". |
| `sc98` | WIN98-P166 (S3 Trio64, SB16), C: = hd_scpairC_256.img, D: = hd_scpairD.img, CD = starcraft_xp_cd1.iso | states\sc98_st_sbingame2.bin | StarCraft in a game: the S3 2D + CPU case (trickle-down plan). |
| `aoe` | WIN98-P166, C: = hd_aoeC.img, D: = hd_aoeD.img, CD = age_of_empires.iso | states\aoe_st_a23.bin | Age of Empires in a game: CPU-heavy, S3 2D. |
| `voodoo` | WIN98-P166-VOODOO (3dfx Voodoo 1), C: = voodoo_hd_q2.img, CD = quake2.cue | states\voodoo_st_q16.bin | Quake II demo on 3dfxgl (Glide): the Voodoo raster. |
| `qdos` | WIN98-P166, C: = qdos_quakedos.img (FreeDOS) | states\qdos_p166_f4500.bin | Quake 1.06 timedemo in VGA mode 13h: CPU + x87 only. |
| `qdos_386` `qdos_486` `qdos_dx4` `qdos_p2` `qdos_p3` | as qdos, `--cpu 386DX+387 / 486DX2 / 486DX4 / P2 / P3` | states\qdos_386_s30000 / qdos_486dx2_s9000 / qdos_486dx4_s6000 / qdos_p2_s701 / qdos_p3_s301 .bin | The same timedemo on the other CPU models (a state records its CPU model). |

The states and disks are copies in `C:\BrokenNes-work\x86bench\states\`, so other agents' work cannot change them.
`SHA256SUMS.txt` there lists them. Keep the disks with their states: a state only replays exactly on the disk it was saved with.

## Commands

One run (claims a heavylock slot itself, waits if all 3 are taken, always releases it):

```
python -I tools/x86bench/x86bench.py run C:\BrokenNes-work\wt\my-branch --preset q2 --frames 120
python -I tools/x86bench/x86bench.py run path\to\BrokenNes.Workshop.exe --preset gf256 --frames 120 --shots
python -I tools/x86bench/x86bench.py run EXE --preset q2 --env X86_NVNORASTER=1 --label noraster
python -I tools/x86bench/x86bench.py run EXE --state D:\my.bin --arg=--machine --arg=WIN98-P3-866 --arg=--video --arg=fx5200
```

The output goes to `C:\BrokenNes-work\x86bench\runs\run_<preset>_<time>\` unless `--out` names a folder:

- `run.json`: the summary, a summary without the first 10 frames, memory, and the per-frame ms, instr and hash lists;
- `run.log`: the Workshop output;
- `framelog.txt`;
- `end.png`;
- `shots\` (only with `--shots`).

A/B interleaved (A,B,A,B,... on one slot, default 3 reps):

```
python -I tools/x86bench/x86bench.py ab C:\Users\philt\OneDrive\Documents\PROJECTS\BrokenNes C:\BrokenNes-work\wt\my-branch --preset q2 --frames 120 --reps 3
```

It prints:

- each run's line;
- a table: mean ms per rep, the median of the means, the median p50 and p99, % real time, peak MB;
- B's speed against A;
- an exactness check of every run against A1. A2/A3 against A1 shows whether the run is deterministic. B against A1 shows the change.

It writes `ab.json`. When B's pictures differ, it prints the `diff` command to run.

Picture diff of two runs:

```
python -I tools/x86bench/x86bench.py diff RUNDIR_A RUNDIR_B [--max-shots 50] [--out DIR]
```

For each non-identical frame, `diff` lists:

- pixels changed (of the total): a pixel counts when any channel differs, even by 1;
- max channel delta;
- `a_shots\fNNNNN.png` and `b_shots\fNNNNN.png`;
- `diff_fNNNNN.png`: changed pixels in red, scaled by the delta, over a dimmed copy of A.

It also writes `diff.json` and `diff.md`, a table ready for a report. When the runs have no `--shots`, `diff` re-runs each one with
`--frameshots` for just those frames, on a heavylock slot. It warns if a re-run's hashes do not match the original, because that
means the run is not deterministic.

Exit codes:

- `run`: 0 when Workshop exited 0;
- `diff`: 0 when all frames are identical, 3 when some differ or the runs have different frame counts. `ab` also flags a run with a different frame count from A1 (a crashed or stopped run is not "identical").

Options for every run: `--no-lock` (the caller already holds a slot), `--timeout SECONDS`, `--env NAME=V`, `--arg=X`.

## Fleet A/B: N interleaved rounds with a noise band (x64 megasprint, lane L8)

`fleet-ab` runs several arms on one fleet PC, one process at a time. It generalises the m8g scripts
(`C:\BrokenNes-work\x86ceiling\m8g\ab.ps1` + `rab.py`, later `r9d\ab.ps1` + `sum.ps1`). The code is `fleetab.py`; the PC side is
`fleet_ab.ps1`, sent with a `spec.json` at each start.

```
python -I C:/BrokenNes-work/cog/lease.py claim DIAMOND timed --who me --climb x64sprint --hours 2      # first: the PC's lease
python -I tools/x86bench/x86bench.py fleet-ab DIAMOND myab --arms "base|r9land" "new|mybin" "x64|mybin||x64" --reps 10 --frames 2000
python -I tools/x86bench/x86bench.py fleet-poll DIAMOND myab        # exit 0 = all done, 2 = still running, 1 = ended early
python -I tools/x86bench/x86bench.py fleet-sum DIAMOND myab --expect sc98=bc92d925bf/82ac75aaf4 --expect aoe=25e5088e17/d38c89e60e
python -I tools/x86bench/x86bench.py stats C:\BrokenNes-work\x86bench\runs\fleet_DIAMOND_myab         # the table again, no fleet needed
```

- **Arm** = `tag|bin|K=V;K=V|backend`. `bin` is a folder under `C:\brokennes\x86\bin` on the PC, or a full path to a folder or exe.
  The env list and the back end are optional. The first arm is the reference.
- **`--arm` (back end)**: `il` sets `X86_BACKEND=il`, `x64` sets `X86_BACKEND=x64`, `interp` sets `X86_NOJIT=1`, `default` sets nothing.
  The runner removes these variables from the inherited environment first, so a run only has what its arm names.
  `run` and `ab` take `--arm` too; `ab` also takes `--arm-a` / `--arm-b` (one build, two back ends).
- **The back end is checked, never trusted.** `X86_BACKEND` arrives with lane L2; a build without it ignores the variable and runs
  IL, with the same hashes. So every run is made with `--jitstat`, and `fleet-sum` / `stats` / `run` / `ab` read each run's own output
  (`NAME.txt`, `run.log`):

  | Arm | Confirmed when the output has |
  |---|---|
  | `interp` | `jit: compiled 0 reused 0` |
  | `il` | lane L2's `x86 backend: asked il; regions il N x64 0` with N over 0 (the arm sets `X86_BACKENDSTAT=1` to get that line) |
  | `x64` | `x86 backend: asked x64` with x64 regions and native block runs over 0, no `KILL SWITCH` line, no `X86_X64STUB` seam test |
  | `default` | nothing to confirm (the build's own default; its line is shown when there is one) |

  An arm that names a back end and is **not confirmed** (no such line: a build before L2) or **wrong** (the line says something else,
  e.g. asked x64 and every region fell back to il) is listed under "problems", its timing is left out, its hashes are said to prove
  nothing about that back end, and the exit code is 3. For a confirmed x64 arm the header gives the x64 share of compiled instructions
  and the regions that fell back to il / to the interpreter, per run (min..max). An arm whose env list sets `X86_BACKEND` or
  `X86_NOJIT` itself is checked the same way. On a build before L2 use `default` for the IL arm.
  Known on 2026-12-21: lane L2's build a83c53b3 prints no line for il even with `X86_BACKENDSTAT=1` (in I386.Backend.cs the
  `BackendStat` field is initialised after `BackendX64On = BackendPick()` reads it), so an `il` arm stays "not confirmed" until L2
  moves that line; its x64 arm compiles 0 native regions, which this check reports as wrong.
- **Games** (`--games sc98,aoe`): the kit layout `C:\brokennes\x86\data`. `sc98` = st_sbingame2.bin and `aoe` = st_a23.bin (the M0 states);
  `sc98lfb` / `aoelfb` = the sc_lfb_ingame / aoe_lfb_rmpm states of rounds 5-9.
- **Order**: round r runs every arm once, the arm order rotated by r; each arm runs every game.
- **Per run** it keeps `NAME.fl` (framelog) and `NAME.txt` (output). The wav is hashed (MD5, 10 digits) and deleted unless `--keep-wav`.
  `results.tsv` has one line per run: rc, the emulator/build processes seen before the run, CPU load, wav hash, start time, wall
  seconds, the emulator's CPU seconds, and the CPU seconds the rest of the PC used meanwhile (GetSystemTimes minus the emulator).
  A restarted job skips the runs that already have a `.done` file.
- **A timed run must be alone.** `fleet-ab` refuses to start when the PC runs a BrokenNes / dotnet / MSBuild / VBCSCompiler process
  (a finished build leaves VBCSCompiler for 10 minutes), or has under 6 GB free. A run that saw another such process is listed under
  "problems" and its timing is left out. So is a **disturbed** run: one where the rest of the PC used more than 0.5 core on average
  (`--max-other`; an idle DIAMOND shows 0.06-0.20, a Defender scan or a build 1 or more). `--untimed` is for exactness-only runs on a
  shared PC. Do not poll or fetch while a timed job runs: wait for about 30 s per 2000-frame run, then `fleet-poll` once.
- The tool does not claim the lease: claim `timed` (or `shared` with `--untimed`) before, release after.

`fleet-sum` fetches the framelogs into `C:\BrokenNes-work\x86bench\runs\fleet_<PC>_<name>` (or `--out`) and prints, per game:

| Column | Meaning |
|---|---|
| N | usable rounds of that arm |
| median ms | the median over the rounds of each run's **warm median** (host ms per guest frame, frames 100+; `--warm`) |
| RT % | 16.667 / ms (the fleet reports' real-time figure) |
| min, max | the fastest and slowest round |
| spread % | (max - min) / median |
| band +-% | **noise band** = half the spread. A difference smaller than this cannot be told from round-to-round noise by medians alone |
| MAD % | median absolute deviation of the rounds |
| mean-ms med | the same median taken over each run's warm mean (this one sees spikes) |
| pic/wav | MD5 (10 digits) of the run's frame hashes joined / of its wav; all rounds of an arm must agree |

Under the table, each other arm against the first one: the **paired per-round delta** (arm / reference - 1 in the same round), its
median, range and a 95% bootstrap interval of the median (fixed seed), and whether the median is inside the reference's noise band.
**INSIDE alone is not the M1 gate.** The band is half the reference's min-max range (+-1.14% for SC on DIAMOND), so a real 1.1%
slowdown still prints INSIDE. The same line therefore also prints `under 1%: yes|NO` (the median, `--gate-pct`) and
`M1 gate: PASS | FAIL | NOT RESOLVED`: PASS needs the median inside the band AND under 1% AND the interval's upper end under 1%;
NOT RESOLVED means the median passes but the interval reaches 1% or more (run more rounds). Quote both numbers in a report.
Run the reference bin twice (`"base|bin" "aa|bin"`) to measure what an A/A delta looks like on that PC.

With 6000 frames or more it adds a soak view per run: rc, p99, max, frames over 33 and 50 ms, the median of the first and last tenth
(drift), the same drift for guest instructions per frame (a heavier scene is not a slowdown), and the memory line of the framelog.

DIAMOND baseline on 8c05d286 (2026-12-21, N=10 rounds x 2000 frames, same bin as both arms): SC 11.21 ms (148.7%), noise band
+-1.1%; AoE 11.04 ms (151.0%), +-0.9%; A/A paired delta medians -0.33% and +0.17%, single rounds up to 1.9% apart. Details:
`C:\BrokenNes-work\x64sprint\reports\L8.md`.

It writes `ab.json` and `ab.md`. Exit code 3 when the job is incomplete or there is a problem (rc, frame count, hashes that differ
inside an arm or from `--expect`, a busy PC, a disturbed run, a back end that is not confirmed). `stats` on a folder without
`results.tsv` says so and exits 1.

`ab` (local) prints N, each side's noise band, the paired delta with the same gate line, and each side's back end as read from its
`run.log`; a side whose back end is not confirmed gets no speed-up and no delta, and `ab` (and `run`) exit 3. The local runner also
removes `X86_BACKEND`, `X86_BACKENDSTAT`, `X86_NOJIT`, `X86_X64STUB`, `X86_X64DENY` from the inherited environment first.
A run's warm median is the true median (the mean of the two middle frames for an even count).

## Counting, not timing: X86_JITCENSUS and the exit bench (cognitive climb X86-JIT, ticket t001)

- `X86_JITCENSUS=1` on any `--x86boot` run prints, for the frame windows 0-A and A-B (`X86_CENSUSWIN=A-B`, default 600-1800), per frame:
  Exec1 steps, block entries from Exec1, exits through JExitLink by kind of the exiting instruction x outcome x page x "target has code" x
  "same target as last time", the uncompiled steps by decline reason, helper calls from compiled code by kind, out-of-line instructions by
  opcode, JXlat calls, TLB refills, fetch-page misses, and the batches where a device poll changed the interrupt request state.
  Counts only. With `X86_JITSYNC=1` two runs print the same `hash` line. Frames and states are the same as without the switch; the frame
  time is not (about +50%): never time a census run. Switch off, no counter code runs (static readonly tests; the census state is static,
  so the CPU class has no new field). One census per process: two machines in one process add up.
- `Workshop --x86bench --exits [--m 16] [--k 256] [--nopaging] [--only 5,6]`: the cost of one transfer between compiled blocks, from the
  slope of wall time over iteration counts of guest loops (inline, CALL + RET same page / other page, JMP other page, CALL through a table
  to K pages). No timestamp inside a run. One process per arm (`X86_NOLINK=1`, `X86_PAGELINK=1` are read at start-up). Do not pin the
  process to one logical CPU: the .NET tiering then never finishes and the loops run at interpreter speed.

## Rules

- Heavy runs only on a heavylock slot. The tool claims one itself. Never run two benches on one slot.
- Short interleaved A/B runs go on the dev PC. Long game runs go to the fleet, never PEARL.
- Timing is only comparable inside one `ab` (same slot, interleaved). Other agents' load moves absolute numbers.
- Frame hashes must be identical. Any near-exact difference is listed with `diff` and reported.

## How the gf256 state was made (2026-11-29)

The kit started from `C:\BrokenNes-work\geforce\st_q2game2.bin`, the GeForce 256 checker's Quake II in-game state. That checker
was clean on 72b65c5f and is still clean on main 8a464a73. Its disk is `geforce\disks\q2.img`, copied here as `gf256_q2_c.img`.
Quake II's data is on the CD (quake2.cue); C:\QUAKE2 holds the exe. The older `st_q2game.bin` was not used because its textures
show as noise on current builds.

Typing `timedemo 1` / `demomap demo1.dm2` into the in-game console leaves the console half down over the whole demo, so
Quake II was quit and started again from Run... These steps went through `--stepsfile`. Write the cddir in capitals: the
step parser turns `\d`, `\l`, `\u`, `\r`, `\w`, `\n`, `\t` and `\e` into control keys.

```
@5=>`
@5=>quit\n
@700=>
@5=>{win+r}
@100=>{end}{shift+home}{del}
@10=>C:\QUAKE2\QUAKE2.EXE +set vid_ref gl +set cddir D:\INSTALL\DATA +set timedemo 1 +demomap demo1.dm2
@10=>{enter}
@120=>   (x5)
@120=>{save:...\mkgf\gf_pre.bin}
```

1. `gf_pre.bin` is still loading models.
2. Running it for 136 more frames and saving with `--savestate` gives `gf256_q2_timedemo.bin`.
3. From that state, the demo draws 3D from about +5 frames. The picture changes every 3-4 guest frames (the timedemo runs at about
   20 fps of guest time).
4. Rendered frames take about 300 ms on the dev PC. The frames in between are the CPU side only. The whole timedemo lasts about
   2,400 frames, and on this machine it reports "969 frames, 35.0 seconds: 19.7 fps".

The files are in `C:\BrokenNes-work\x86bench\mkgf\` (td6.steps, t6.log, t6_step*.png, mk7.log). A save does not change the run: rechecked
2026-11-29 (t5 vs t6 identical on all 2238 frames; more save/no-save and save+load runs in C:\BrokenNes-work\savedet and
savedet2 also identical). The earlier "frames differed" note compared shots taken at different frames.

## Baseline (main 8a464a73 + this kit, dev PC, 2026-11-29, 120 frames, one run each)

| Preset | mean ms | p50 | p99 | real time | instr/frame | peak MB |
|---|---|---|---|---|---|---|
| q2 | 4122.8 | 3798.1 | 9499.5 | 0.35% | 12.18 M | 4417 |
| gf256 | 186.5 | 103.8 | 523.3 | 7.66% | 2.15 M | 1574 |

Self-test: `ab` of the same build against itself on gf256 (60 frames, 2 reps) gave identical frames across all 4 runs, and the
median means were within 0.4% of each other. Runs are in `C:\BrokenNes-work\x86bench\runs\` (main_q2_120, main_gf256_120,
selftest_ab_gf256).
