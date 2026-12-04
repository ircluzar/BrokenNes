# Critique: heavy cognitive parallel workline design

Read-only review, 2026-12-04, main `b26034a9`. Nothing was built, run, claimed or edited. Items marked "checked" I read from files today; the rest is reasoning from the scout reports and the design.

**Verdict:** the principles (ceiling test first, shadow twin, dead list, script verdicts) are sound. The plan fails in five places: one rig climb gates six speed climbs, the keep rule is statistically weaker than it claims, the build lane and timed PCs cannot carry ten climbs, several metrics cannot be measured today, and compatibility gets 2 of 10 seats with no x86 compatibility at all.

## 1. Missing or wrongly benched climbs

- **x86 compatibility has no climb.** It is the user's standing focus (memory `project_focus_1120.md`). A no-approval climb exists that neither side listed on its own: **X86-STRICT**. The code gaps are verified (`EX_DB` never thrown, DR0-7 plain storage, `TaskSwitch` uses `Abort()`, CR4 bits refused). Oracle: test386 plus self-written bare-metal tests. It needs no download and hardens the core for Win2000, XP and Linux later.
- **X86-D3DCONF's free oracles were benched with the rest.** Celsius vs Rankine on fixed-function scenes and compiled vs interpreted shaders (`X86_NVFPDIFF`) need no test app and no download.
- **FIRST-DIVERGENCE and HANDHELD-TRUTH wait on "the ROM store exists", but 576 GB/GBC and 350 SMS/GG ROMs are local.** 689 non-OK handheld titles are probably mostly harness skew (GG 251 Jank vs SMS 7 on the same core family). This is the largest compat number in the survey and it also feeds GB-TESTROMS.
- **The 150% goal says "in the desktop app, no sound stutter".** The X86-JIT metric is a headless mean. p99 (X86-P99) is benched, and no in-app or app-path speed read-out is planned.
- **N64 tested mode vs shipped mode was dropped.** Checked: the `COR64_VI_SPEEDUP` default is 11 in `Telemetry.cs`, behind the `FASTER_VI` define that `cor64.csproj` adds only when `Cor64FasterVi` is true. No desktop host file sets the variable; only `Workshop/Tas/N64Target.cs` does. Whether the BrokenNes build sets `Cor64FasterVi` is not verified.
- **NEST-AOT** has an offline block-equivalence oracle (pure C#, no ROM library) but is benched with the ROM-gated Nested climbs.
- **Open state findings touch the planned oracles.** NES load-save not idempotent, the md Z80 SBC_16 crash and Timeflow "layout differs" all bear on the state-hash and round-trip checks NES-LAZY and MD-SOUNDSYNC rely on. STATE-ZERO is benched under "capacity frees up".

## 2. Metrics not measurable today

- **RIG-TIMING** is one climb with one "worst cell" metric built from five scout candidates. Section 4.1 says an uncertified cell cannot merge, so NES-LAZY, MD-SOUNDSYNC and N64-ILCPU wait on a single serial lane (x86 cell, then N64, then retro, then WASM).
- **RIG-GATE stage A ("193 with 0 skips")** may be unreachable: some ROMs may exist only on the dead NAS. Stage B has the same dependency, because revert-mutants need the ROM that showed the symptom.
- **NES-LAZY:** no bench verb exists, the 7-ROM set includes 4 commercial ROMs of unknown location, and AccuracyCoin is not on disk. The Lite summit needs the WASM cell, which is last in the rig queue, and one AOT publish per arm.
- **SNES-TIMING stage B:** the 60-title set is gone with the NAS. "Our own SNES ROMs" is a different metric. The Stage A harness lived in a wiped scratchpad.
- **MD-SOUNDSYNC:** bench ROMs are not located, and the 2.96 ms baseline is a dev-PC number from 10-16.
- **GB-TESTROMS:** only 168 of 4,510 have a pass rule. The 95% goal is a guess, since gambatte and gbmicrotest include model-specific cases.
- **Speed guards for GB and SNES ("not more than 1% slower")** point at bench cells that do not exist (no `--ab` golden bench for GB).
- **X86-Q2-10 headline:** defined on the dev PC, where one arm read 255, 266 and 476 ms. A 10-minute two-slot run cannot place 142.7 ms within 10% while other sessions, 30 workflow agents and the user share the PC. The 120-frame window also includes warm-up.
- **X86-JIT window:** 600 frames after a state load is about 12 s and largely below the 8192-visit compile threshold. "Steady-state frames" is not defined; the scout's split used 12,000 frames.
- **N64-ILCPU "10-minute A/B on one PC":** my arithmetic gives 7 games x 3600 frames at about 128% = about 5.5 min per arm, so A B B A x 3 blocks is about 66 min on EMERALD alone.

## 3. Oracles that will not catch regressions

- **X86-JIT.** "Budget per basic block", cross-page regions and a shadow return stack change where interrupts, faults and self-modifying-code invalidations land. The planned flat ring-3 fuzzer covers none of that. Five presets on two games is a narrow net for a block-shape redesign; the gametest states (Far Cry, UT2004, HL), Win98 boot and long soaks are not in the list.
- **Overfitting.** Every x86 keep is judged on the same two states. There is no holdout (second StarCraft state, AoE menu, the P2 400 model, qdos models).
- **Shadow twin compares "at sync points".** A lazy-scheduler bug shows as a wrong value on a CPU-visible read between sync points (`$2002`, `$2004`, `$2007`, `$4015`, IRQ and NMI line per cycle, audio samples). Both twins in one process also need proof of no shared static mutable state.
- **NES-LAZY wide net** (library hash sweep, UAT goldens) is unavailable: the library is gone and the gate ran 11 of 193.
- **Accuracy rule "untouched goldens stay byte-identical"** is vacuous for GB and SNES while their golden ROM roots point at `X:/EMULATION` (checked in `UAT/cases`). Section 4.3 blocks only "shared board code" before stage A.
- **GB pass rules have no negative control.** A parser bug (gambatte hex-on-screen, "Passed" text) inflates the metric silently.
- **SNES-TIMING has a single black-box oracle (Mesen).** No tie-breaker is named, and BOARD_SFC timing changes shift Super VRUN, Nested and WideMess certifications, which are not in its guard list.
- **SVMD-FLUID is measured on the BrokenNes Genesis core.** Its BlastEm stall knobs are default-off, and it boots about 1.5 frames fast vs Genplus. Real-hardware rounds already found slowness nobody had measured. Room 1 over 2,400 frames skips loads, shop and boss.
- **RIG-TIMING calibration** kept only the synthetic planted-work switch and dropped the scout's known pairs (s13e vs s11 = 1.22x; `X86_NORAMRANGE` = null).

## 4. Resource conflicts

- **Build lane.** One serial slot A for 10 climbs x up to 6 builds per round x 2-4 min is hours per wave. The x86 "local smoke" (400 MB state, about 3.7 GB run) is heavy by the design's own definition, so every x86 try also queues on slot B.
- **Fleet.** Four exclusive timed PCs leave four shared PCs for all exactness work, RIG-GATE mutants, Mesen runs and every N64 exactness seat.
- **Quake II on AMBER (8 GB).** The run allocates 5.6 GB per 120 frames and the kit allows one FX 5200 run there; memory pressure will colour the timing.
- **Fleet owner rules** (checked, `E:/fleet/AGENTS.md`): Windows Update stays automatic and Defender is untouched, so timed PCs get unavoidable noise bursts and reboots. The watchdog kills Chrome, Node and Python under memory pressure (WASM cells, Python runners). "One agent drives the whole fleet at a time": the lease file must sit under that single hold.
- **Rule conflict.** `RUN_1203.md` (checked) still says "Timed A/Bs stay on the dev PC heavy slot, never the fleet". Question 2 must be answered before any timed PC is assigned.
- **Git.** Checked: `.git` is 2.1 GB inside OneDrive with 26 worktrees already. Twenty more worktrees and about 30 committing agents write refs and objects into that OneDrive folder (lock contention, sync conflicts), even with working files on C:.
- **Dev PC.** 6c/12t with up to 3 workflows x 10 agents plus the user. It rebooted from overload once.

## 5. Protocol holes

- **Keep threshold (0.5%) is below the rig's target detectable change (1%).**
- **Per-frame pairing treats autocorrelated frames as independent**, which overstates confidence.
- **Sequential stop (3 to 8 blocks) at a fixed 95% inflates false keeps.** So does running dozens of tries.
- **A/A is same-build only.** Code layout and JIT inlining shift results by about 1-2% between builds (general knowledge, not measured here); that noise is invisible to same-build A/A.
- **"Switch off by default"** has no rule for when it flips on or when the old path is deleted. Thirty merged default-off switches give the user nothing and double the JIT emitter.
- **Rebase moves the baseline.** Accuracy merges from other climbs change goldens under a speed lane; "one direction per core" does not cover shared harness and board code.
- **The 13 waiting x86 branches cannot run under x86bench as they are.** Checked: `--framelog` arrived 2026-11-29 (`57ae2388d`); the branches were archived 11-27. Several overlap the 18 dead-list items.
- **Dispatcher and leases die with the conductor session.** A reboot of a timed PC mid-lease is not handled.
- **RyuJIT optimisation level.** `X86_JITMAX` is 128 instructions per region (checked). A fallback to minimal optimisation depends on IL size and block count; the thresholds are from my memory, unverified. Make this the first X86-JIT measurement.
- **14 interview questions** is long for a user who wants one decision at a time; three are low-stakes defaults.

## Fixes

- Split RIG-TIMING: one shared library (estimator, lease, verdict script) plus a bench cell owned by each climb, certified in parallel. Keep fleet turnaround as its own small lane.
- Set keep = gain at or above the certified detectable change of that cell. Compute intervals over blocks, not frames. Fix the sequential rule in advance and measure A/A false alarms under that same rule.
- Add a cross-build null (a dead-method build) to A/A, and the two known historical pairs to calibration.
- Re-measure every kept step on a holdout preset set, used only at merge.
- Define the warm window per preset (skip until the block-compile count is flat) and report cold and warm separately.
- N64 and other multi-game cells: each game's A/B wholly on one PC, games spread over PCs, paired ratios combined.
- Quake II headline: idle check before the run (abort if not quiet), per-frame paired median, more reps. Put the Quake II timed rig on a 16 GB PC.
- Timed rigs: log idle CPU before and after each block and discard dirty blocks. Leases survive a reboot and expire. Never touch Update or Defender.
- Gate per family: no core merge until that family's goldens run locally with 0 skips. A case whose ROM is nowhere is listed LOST and blocks that family, not the count.
- Re-root the GB, GBC, SMS and GG goldens from the local 576 + 350 ROMs on day 1.
- Shadow twin compares the bus-observable stream (every CPU-visible read, IRQ and NMI edges per cycle, audio samples). Check for shared statics first.
- X86-JIT fuzzer must inject interrupts, budget cuts, faults and code writes at random points and compare at every exit. Add the gametest states and long soaks to the wide net. Add p99 as a guard.
- GB pass rules: a planted-bug core must fail and reference pictures must agree before the baseline counts. Set the summit after step 0.
- SNES-TIMING: add BizHawk bsnes as tie-breaker. Guard on Super VRUN, Nested and WideMess certifications. Mark Stage B "blocked on library".
- SVMD-FLUID: guard each kept step on a second emulator (BlastEm or Genplus) and on the stall-knob-on core. Add load, shop and boss windows.
- Switch rule: the merge flips the default on. The old path stays only where it is the oracle twin; otherwise it is deleted after N merges.
- Speed lanes re-baseline after every rebase that moved a golden.
- Portfolio: add X86-STRICT and FIRST-DIVERGENCE (GB/SMS/GG first) to the first waves. Move SVMD-FLUID or MD-SOUNDSYNC to the bench until their ROMs and rig cell exist. Run the D3DCONF free differentials as tier-3 filler.
- Preflight additions: which build flags the desktop N64 uses, where the 7 NES bench ROMs and Sega bench ROMs are, fleet hold status, and a refresh of `RUN_1203.md` once question 2 is answered.
- Builds: ask about a fleet build box (pushed SDK zip, recorded) in the interview, not after the queue backs up. Run x86 smoke as the first job of the fleet ticket.
- Git: a workline bare repo on C: outside OneDrive as the object store for all `cog` worktrees, including game repos. Fetch into the primary checkout only at merge.
- Old branches: judge from notes first. Give fleet time only to those not on the dead list, with the bench flags cherry-picked.
- Interview: cut to about 8 questions. Show questions 10, 13 and 14 on the page as "assumed unless you object".

## Files read

- `C:/BrokenNes-work/heavylock.sh`
- `C:/BrokenNes-work/fleet/RUN_1203.md`
- `C:/BrokenNes-work/fleet/X86_JOBS.md`
- `E:/fleet/AGENTS.md`
- `C:/Users/philt/OneDrive/Documents/PROJECTS/BrokenNes/tools/x86bench/README.md`
- `C:/Users/philt/OneDrive/Documents/PROJECTS/BrokenNes/tools/x86bench/x86bench.py`
- `C:/Users/philt/OneDrive/Documents/PROJECTS/BrokenNes/Windows/NesEmulator/x86/I386.Jit.cs`
- `C:/Users/philt/OneDrive/Documents/PROJECTS/BrokenNes/third_party/cor64/src/cor64/Telemetry.cs`
- `C:/Users/philt/OneDrive/Documents/PROJECTS/BrokenNes/third_party/cor64/src/cor64/cor64.csproj`
- `C:/Users/philt/OneDrive/Documents/PROJECTS/BrokenNes/UAT/run-suite.ps1`
- `C:/Users/philt/OneDrive/Documents/PROJECTS/BrokenNes/UAT/cases`
- `C:/Users/philt/.claude/projects/C--Users-philt-OneDrive-Documents-PROJECTS-BrokenNes/memory/project_experiment_verdicts.md`
- `C:/Users/philt/.claude/projects/C--Users-philt-OneDrive-Documents-PROJECTS-BrokenNes/memory/project_focus_1120.md`
- `C:/Users/philt/.claude/projects/C--Users-philt-OneDrive-Documents-PROJECTS-BrokenNes/memory/feedback_nas_hands_off.md`
- `C:/Users/philt/.claude/projects/C--Users-philt-OneDrive-Documents-PROJECTS-BrokenNes/memory/feedback_no_usage_cap.md`