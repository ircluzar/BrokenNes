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

1. **ROMs (2026-12-04):** "X and T are back, and yes, you should make a small repo of roms on this pc so we dont have to depend on X and T too hard. we are still coming back from the disaster recovery and i will need to move the nas to another room later this week so avoid depending too much on it".
   - Local store: `C:/BrokenNes-work/romstore` (hash-indexed, never in git). Copy from X:/T: once, gently (one file at a time), only what tests and climbs need. After that, nothing in the workline reads the NAS.

2. **Timing on the fleet (2026-12-04):** "yes, run timing tests on the fleet. for work that isnt timing sensitive, you may redline the fleet boxes".
   - Timed A/B: both builds interleaved on one exclusively leased PC, never compared across PCs. This replaces the "timed A/Bs stay on the dev PC" line in `C:/BrokenNes-work/fleet/RUN_1203.md`.
   - Shared (non-timed) PCs may be loaded to full capacity. PEARL stays excluded.
3. **Dispatcher (2026-12-04):** asked "OK to run this dispatcher?" (session-started script, lease file, agents never pick a PC, keeper stays disabled); answer: "yes".
4. **Portfolio (2026-12-04):** "yes, start with these 12" (the 12 climbs in the Portfolio section, 3 waves, rig first; the bench waits).
5. **Merging (2026-12-04):** asked "(a) verified bit-exact speed changes merge into local main without asking, never pushed; (b) accuracy fixes may re-record reference pictures when a test ROM or reference emulator proves the new one, each listed on the page; I recommend yes to both. OK?"; answer: "yes".
   - Still ask first: a speed change that is not bit-exact; no test ROM or reference can prove the picture; a default the user sees or hears changes; old save states would stop loading.
6. **Usage (2026-12-04):** "here's the deal, we have 3 fable resets. so we will do all the heavy cognitive work with fable. if we max out fable, which wont max out the week, i will use resets."
   - All heavy cognitive work runs on Fable. The Fable pool has no 90% stop: it may run to its limit, and the user then uses a reset (3 available).
   - When Fable runs out: agents commit verified work, the page says "waiting for a Fable reset", and the conductor tells the user. Nothing falls back to another model silently.
   - The weekly all-models 90% stop stays (conductor's reading; the user expects the week not to max out).
7. **Native x64 (2026-12-04):** asked whether the portable N64 CPU becomes the default once it matches the x64 engine; answer: "for both n64 and x86, x64 engines is the last resort. we do not work on native x64 until we have truly ran out of options."
   - No climb spends work on a native x64 engine, on N64 or x86. Every speed hypothesis targets the portable .NET paths.
   - N64: the portable IL CPU becomes the default when it matches the existing x64 engine (conductor's reading); the x64 engine stays as it is, as a switch and a comparison number, and gets no new work.
   - A native x64 idea may only be raised after a climb is parked with a written verdict that the portable options are exhausted, and it is asked first.
8. **Real-CPU truth tool (2026-12-04, picked in the question dialog):** "Yes (Recommended)". A test-only program may run generated 32-bit snippets on the real CPUs (dev PC and fleet) and record flags, registers and faults. Native code only inside that tool; built when X86-SILICON is promoted.
9. **Downloads (2026-12-04, dialog):** "Yes, both (Recommended)": AccuracyCoin (NES) and n64-systemtest (N64), each sha256-pinned and recorded; licences checked and reported before use. Any other download is asked separately.
10. **Build box (2026-12-04, dialog):** "Only if builds queue (Recommended)": one fleet PC gets the .NET SDK as a recorded zip (no installer) only when the dev PC build lane's median wait passes 15 minutes.
11. **Assumptions (2026-12-04, dialog):** "All four OK (Recommended)":
    - the Quake II headline run takes both workline slots for about 10 minutes at merge points;
    - PEARL runs one measurement at each summit and nothing else;
    - the 13 old x86 speed branches are judged from their notes, re-measured if not dead, nothing deleted;
    - the parked game items stay parked.

The user closed the interview with "we gotta get this rolling".

Kickoff answers (2026-12-04, second dialog):
12. **Old ZIRCON dispatcher:** "Yes, stop it (Recommended)": the s13abz `fleetq.py` process (pid 24668) is stopped; its job and state files are kept.
13. **n64-systemtest:** "Install Rust and build it": rustup and the toolchain go to a folder on C: (recorded, sha256), and the ROM is built on the dev PC.
14. **Weekly all-models stop:** "Raise to 95%" for this workline. Fable keeps no stop (answer 6).

## ROM store (built 2026-12-04)

- `C:/BrokenNes-work/romstore`: 234 files, 181 MB (210 copied from the NAS one at a time, 24 SMS files unpacked locally); 51 more files (895 MB, mostly N64 keepers) are indexed in place. Nothing referenced is lost. `index.json` (sha256), `missing.json`, `README.txt`, `REMAP.md`.
- Tests still point at X:/T:. The remap proposal is in `REMAP.md`: one lookup in `Resolve-RomPath` (UAT/run-suite.ps1) covers all 14 case manifests; Workshop needs env variables plus one helper. This is RIG-GATE's first step.
- Two lines of `UAT/determinism-roms.txt` are stale (files moved on T:); `C:/BrokenNes-work/sega_roms` and `sega_roster` no longer exist, so SMS cases skip until remapped.
- Whole libraries were not copied: the seven 8/16-bit libraries total about 3.8 GB, N64 4.93 GB.
- Library mirror (2026-12-04): asked "OK to copy those seven libraries to C: now?" (NES, SNES U, GB, GBC, SMS, GG, Genesis; about 3.8 GB; not N64); answer: "yes, copy those seven libraries". Target `C:/BrokenNes-work/romstore/lib/<console>`.
  - Done 2026-12-04 (61 minutes, one file at a time, 0 read errors): 5,134 files, 3.84 GB. nes 758, snes 764, gb 622, gbc 1,035, sms 342, gg 665, md 948. Every file matches its listed size.
  - Index: `lib_index.json` (sha256 from the local copy), separate from `index.json`. Resume or redo: `python C:/BrokenNes-work/romstore/_build/libcopy.py`.
  - Still on the NAS only: Nintendo 64, the other Super Nintendo sub-folders, the other X:/EMULATION libraries.
