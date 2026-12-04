# Heavy cognitive parallel workline: plan

Started 2026-12-04 by the user.

> "for the next fleet work, i want to focus specifically on hard difficult cognitive work. stuff like investigating where to find speed increases, optimizations, ways to make it run better and faster ... we will call this the heavy cognitive parallel workline, and we will make a hill climbing artifact for this one in particular. you may use the fleet and 2 heavy slots ... i want to use fable with ultracode workflows to really really push the tech forwards."

- Live page: https://claude.ai/artifact/PB1m7DQzKbLG75XMTrESio. The page reads the db docs `climb/overview`, `climb/resources`, `climb/questions`, `climb/feed` and `climbs/<ID>`. Its source is `page.html`.
- Planning run: wf_6acc13c6-c41, 8 Fable scouts (one per domain), an architect and a critic.
  - `scouts.json` holds the 54 candidate climbs, each with its metric, oracle, cost per try and hypotheses.
  - `architecture.md` is the full design: principles, workflow shapes, resource plan, protocol and data model.
  - `critique.md` holds the holes found in that design.
- This file is the merged result. Where it and `architecture.md` disagree, this file wins.

## Scope

- Two kinds of work only: speed and compatibility, plus the test infrastructure both depend on. No feature adds.
- It covers BrokenNes (every console) and the games we make.
- Models: Fable for cartography, hypothesis trees, skeptics and diagnosis; it has its own weekly pool. Implementers run at high effort.
- Machines: the fleet (8 usable PCs; PEARL held, STONE offline) and 2 of the 3 heavylock slots on the dev PC.

## Climb rules (summary; details in architecture.md sections 1 and 4)

1. Each climb has one metric with a fixed recipe, one oracle with a planted negative control, a summit, and guard metrics.
2. The baseline is measured on the rig at kickoff. Numbers from old notes are only "prior".
3. Before building a lever, a ceiling test (drop, stub or count) bounds its gain. Before a redesign, a cost model built from deterministic counters.
4. One hypothesis per try. Each try goes behind a switch, and its prediction is written down before the run.
5. A script gives the verdict.
   - Keep only if the gain is at least that cell's **certified detectable change**.
   - The interval is computed over A B B A blocks, not over frames.
   - The sequential rule is fixed in advance.
   - Noise counts as a no.
6. Exactness:
   - The shadow twin compares the **bus-observable stream**: every CPU-visible read, IRQ/NMI edges and audio samples.
   - Golden hashes, plus a wide net fitted to the change.
   - Every kept step is re-measured on a **holdout** preset set at merge time.
7. Accuracy fixes are decided by a test ROM, a reference emulator or a hardware fact. Every golden picture that changes is listed.
8. Before a merge, independent skeptics each attack the step through one lens, and the majority decides.
9. Merge guard on every merge (`merge-base --is-ancestor`), and the desktop exe is rebuilt afterwards. Never pushed.
10. Switch rule: the merge turns the switch on by default. The old path stays only where it serves as the oracle twin; otherwise it is deleted.
11. Every try is logged, failures included. Failed hypotheses go on each climb's dead list.
12. Stop rules:
    - 2 unclear measurements: the try counts as reverted.
    - 2 failed implementations: the hypothesis is dead.
    - 3 rounds with nothing kept: a PLATEAU panel.
    - 2 plateaus in a row: the climb is parked with a written verdict.
    - Games stop at the lag checkpoint.

## Workflow shapes

One scoped Fable ultracode run each; the conductor stays in the loop between runs.

| Shape | Use |
|---|---|
| MODEL | Climb start or plateau: readers, then 3 independent hypothesis trees, a judge, a 3-skeptic pre-mortem and a completeness critic |
| ROUND | `pipeline()` over K hypotheses: implement, smoke, ticket, verdict |
| HARVEST | Judge long tickets that finished after their round |
| DIAGNOSE | Accuracy: first divergence, then the hardware rule with its source, a fix in every engine, a suite run |
| VERIFY-MERGE | Lens skeptics, then integrate, cumulative A/B, holdout, gates, merge |
| PLATEAU | 3 to 5 independent redesigns scored by judges |

## Portfolio (revised after the critique)

### Wave 0: the rig (first, because every other climb measures with it)

| ID | Kind | Metric | Prior | Summit |
|---|---|---|---|---|
| RIG-TIMING | test-infra | Certified detectable change per cell | Dev PC over 10%; about 1% by hand on QUARTZ | 1% desktop cells, 2% threaded/WASM; A/A false alarms 5% or less |
| RIG-GATE | test-infra | A: golden cases that run (0 ROM skips) per family. B: planted regressions caught by a 5-minute gate | A: 11 of 193 (2026-11-27). B: not measured | A: every family green or LOST-listed. B: 90% |

RIG-TIMING is a shared library: estimator, lease file, `verdict.json`, delta sync and an idle check. Each climb certifies its own bench cell in parallel. Calibration uses:
- A/A runs;
- a cross-build null (a dead-method build);
- a planted-work switch;
- known historical pairs: s13e vs s11 = 1.22x, and `X86_NORAMRANGE` = null.

### Wave 1

| ID | Kind | Metric | Prior | Summit |
|---|---|---|---|---|
| X86-JIT | speed | StarCraft + AoE warm-window ms/frame, fleet i3 (geomean) | about 22.7 ms (12-03 ranges) | x0.75 first, then the 150% goal. p99 is a guard |
| X86-Q2-10 | speed | Quake II timedemo ms/frame (inner loop on the fleet; headline on the dev PC) | 210.5 (note) / 219.8-222.6 (on disk) | 142.7 ms = 10% |
| X86-STRICT | compat | test386 + bare-metal tests passing for NT-class strictness (debug registers, EX_DB, task switch, CR4) | not measured | all pass; unblocks Win2000/XP/Linux |
| GB-TESTROMS | compat | Local self-checking test ROMs passing (of 4,510; rule-based denominator) | 143 of the 168 ever run | set after step 0 |
| HANDHELD-TRUTH | compat + test-infra | Real vs harness-skew among 689 non-OK GB/GBC/GG/SMS titles; FIRST-DIVERGENCE tool built here | not measured | every non-OK title real or reclassified |
| NES-LAZY | speed | NES FIX ms/frame, 7-ROM geomean | unmeasured (est. 2.5-5); Lite 16.0 ms | half; Lite 8 ms or less |

### Wave 2

| ID | Kind | Metric | Prior | Summit |
|---|---|---|---|---|
| SNES-TIMING | compat | A: 65816 timing cells that differ from Mesen (BizHawk bsnes as tie-breaker). B: probe titles (blocked on the library) | not measured | A: 0 |
| N64-ILCPU | speed | 7-game geomean % real time on the portable IL CPU | native about 128% on PEARL; IL unmeasured | equal to native, then 150% |
| MD-SOUNDSYNC | speed | Genesis ms/frame, bench geomean | 2.96 (dev PC, 10-16) | 2.47, then the 68000 and bus |
| SVMD-FLUID | speed (our game) | Super VRUN Genesis game ticks per 300 frames, room 1 + load/shop/boss windows | 262 | 294, then stop at the lag checkpoint |

MD-SOUNDSYNC and SVMD-FLUID start only when their ROMs and rig cell exist.

### Bench (promotion order)

1. X86-D3DCONF free differentials (Celsius vs Rankine, `X86_NVFPDIFF`): tier-3 filler from day 1.
2. X86-P99.
3. STATE-ZERO: open state findings that touch the oracles.
4. WASM-GAP.
5. N64-CLOCK and the N64 tested-vs-shipped VI mode.
6. NEST-AOT (offline oracle), then the other Nested climbs once the library is back.
7. X86-NVRASTER, X86-VOODOO, X86-GPUTIME-CAL, X86-SILICON.
8. MD-PHASE, NES-EXACT.
9. The parked game items: SVSNES-LOADOUT, CTWSMS-LAG, NESFAB-LAYOUT, XPORT-HORIZON.

The full list with triggers is in architecture.md section 2.4.

## Resources

- Fleet:
  - Timed PCs are exclusive leases: both builds run interleaved on that one PC, the idle check runs before and after each block, and a dirty block is thrown away.
  - Shared PCs carry exactness work, sweeps and mutants.
  - The Quake II rig goes on a 16 GB PC.
- Dev PC:
  - Slot A is the build and merge lane; slot B is the measure and debug lane.
  - A `coglock` wrapper stops the workline from taking a third slot.
  - At most 3 workflows in flight to start; CPU must average under 70%.
- Worktrees: `C:/BrokenNes-work/cog/wt`, never inside OneDrive. Tickets: `C:/BrokenNes-work/cog/<CLIMB>/t<NNN>/`.
- Only the conductor assigns PCs and slots and writes the page.

## Interview

The questions and the user's answers are recorded in `climb/questions` and in the section below.

## Answers

(filled in during the interview)
