# Heavy cognitive parallel workline: architecture

Read-only planning, 2026-12-04. Base: local main `b26034a9` (77 commits ahead of origin). Nothing was built, run, claimed or edited. Numbers are the scouts' unless marked "checked".

## 0. Checked today (it changes the plan)

- `C:/BrokenNes-work/heavylock.sh` has 3 slots and none is held now. This workline may use 2, so it needs its own cap (3.2). `tools/x86bench/x86bench.py` claims a slot by itself unless `--no-lock` is passed.
- Only `Z:` (`\\STORAGE\Archives`) is mapped. `X:` and `T:` are absent, so the N64 scout's "X: is mounted today" is wrong. The golden suite marks a missing ROM as SKIP (`UAT/run-suite.ps1` line 453), so the gate is blind as reported.
- `x86bench ab` reports the median of per-rep means. Each `run.json` already holds per-frame ms, instruction and hash lists, so a per-frame paired estimator can be tried on existing runs with no new fleet time.
- `Workshop/X86/X86Fuzz.cs` makes real-mode streams only. A flat 32-bit JIT-vs-interpreter fuzzer does not exist.
- N64: the x64 emitter is on by default (`third_party/cor64/src/cor64/Mips/R4300I/CpuX64.cs` line 35).
- `Windows/Resources/gb-test-roms` holds 4,510 `.gb/.gbc` files.
- Dev PC: i7-8700 (6c/12t), 64 GB, 439 GB free on C:. One workflow is capped at min(16, CPUs - 2) = 10 concurrent agents here.
- A draft page exists: `C:/Users/philt/OneDrive/Documents/PROJECTS/BrokenNes/docs/projects/cognitive-climb/page.html`. It reads `climb/overview`, `climb/resources`, `climb/questions`, `climb/feed` and the `climbs` collection. Section 5 is a superset of what it reads.
- Fleet PCs end a job at its time limit (default 20 min, `E:/fleet/AGENTS.md`). `RUN_1203.md` and `X86_JOBS.md` disagree on timed A/B on the fleet (question 2).

## 1. Principles

### 1.1 What a climb is

- **One metric**: a unit, a direction, a fixed measuring recipe (machine, preset, frames, estimator) and a target (the summit). Guard metrics may not get worse.
- **One oracle** that says whether a step is allowed, with a planted negative control. An oracle that never caught a planted fault is not trusted.
- **Baseline** is measured on the rig at kickoff, with its spread. Numbers from notes are "prior" until then.
- **A step** is the smallest change that can be judged. A script computes keep or revert against thresholds fixed before the run. An unclear result gets one more measurement, then counts as reverted (noise is a no).
- **A log of every try**: hypothesis, prediction written before the run, result, evidence path, lesson. Failed ideas go on the climb's dead list. A dead idea is reopened only with a written reason why the old measurement does not apply.
- **End states**: summit (new stage or retire), parked with a verdict, or blocked on a named question.

### 1.2 Rules that save test time

Tests are scarce and thinking is not, so each test must carry more thought.

1. **Ceiling test before lever.** Bound the gain first by dropping, stubbing or counting (`X86_NVNORASTER`, a null device, counted events times unit cost). A lever whose ceiling is under twice the rig's detectable change is not built unless it unlocks another.
2. **Cost model before structure.** A redesign starts from deterministic counters. The model must predict the last three merged steps before it ranks new ones.
3. **Every change behind a switch, old path kept.** The switch is the A/B arm and the old path stays as a twin. Independent switches share one build (an arm bundle), so one build serves several tries. `static readonly` switches fold away under desktop JIT but not in WASM AOT, so Lite numbers are taken with the switch compiled out.
4. **Shadow twin for equivalence work.** Lazy or batched schedulers (NES-LAZY, MD-SOUNDSYNC, later SA-1 and the N64 interrupt horizon) run reference and candidate in one process and compare CPU-visible state at each sync point. This names the first divergence; frame hashes find it late or never.
5. **One direction per core at a time.** A core has either a speed climb (hashes frozen) or an accuracy climb (hashes move). Both together only through one integrator who sequences windows.
6. **Numbers come from scripts.** Models read them. Every figure on the page has an evidence path.
7. **Agents never wait on a long test.** A test over 10 minutes is a ticket; the round ends and a harvest run picks up the result.

### 1.3 How the top model is used

| Role | Work | Effort |
|---|---|---|
| Cartographer | Reads the subsystem, old notes and dead list; builds the cost or failure model | max |
| Tree builders (3 angles: structural, algorithmic, runtime/codegen) | Independent hypothesis trees. Each node: claim, mechanism, predicted delta, ceiling test, cost to try, kill rule, files touched | max |
| Skeptics | Before code: refute each top hypothesis from code and history. Before merge: see only diff, claim and raw data, one lens each | max |
| Implementer | One hypothesis on one branch behind a switch | high |
| Diagnostician (accuracy) | First divergence, then the hardware rule with its source, then a minimal repro | max |
| Submit / collect | Tickets, logs | low |

Predicted versus measured delta is stored per try. A model that predicts badly is fixed before more levers are built on it.

### 1.4 Workflow shapes (one well-scoped run each; the conductor stays in the loop between runs)

| Shape | When | Stages | Returns |
|---|---|---|---|
| MODEL | Climb start, each plateau | Parallel readers, then 3 independent trees, judge merge, pre-mortem (3 skeptics per top hypothesis, majority kills), completeness critic | Ranked tree plus measurement tickets |
| ROUND | Repeated | `pipeline()` over K hypotheses: implement, local smoke, ticket (wait inline only if 10 min or less), judge from `verdict.json` | Try records as a patch for the climb doc |
| HARVEST | Long tickets done | Judge and re-rank only | Same |
| DIAGNOSE | Accuracy climbs | `pipeline()` over failure clusters: localise, state the rule, implement in every engine, suite ticket, judge | Try records, new guard cases |
| VERIFY-MERGE | Per batch of kept steps | Parallel skeptics (wide exactness, timing re-derived from raw data, portability and code, shared contracts, "find the scene where it loses"), majority rule, integrate, cumulative A/B, gates, merge | Merge record |
| PLATEAU | Stop rule fired | 3-5 independent redesigns, parallel judges (ceiling, cost, risk) | Continue, park or a question |

Harness facts to build on:
- `pipeline()` is the default; a barrier only for dedup or synthesis.
- Returns are schema-validated and already shaped as artifact patches.
- `args` carry leases, worktree paths, a timestamp (scripts have no clock), the dead-list path and the user's go-ahead quoted verbatim (agents refuse otherwise).
- The conductor makes worktrees under `C:/BrokenNes-work/cog/wt`. Do not use `isolation:'worktree'`: a harness worktree sits under the repo's `.claude/worktrees`, which is inside OneDrive.
- Resume with `resumeFromRunId` after a usage pause.

## 2. Lanes

### 2.1 Selection rule

Rank = value x cognitive depth x "unblocked today", divided by test cost per try and oracle weakness. Test-infra that makes every later try cheaper goes first. Climbs that need a download, a licence, a hardware test or the lost ROM library wait on the bench.

### 2.2 Initial portfolio (10)

| # | Climb (scout ids merged) | Kind | Metric (direction) | Prior baseline | Summit |
|---|---|---|---|---|---|
| 1 | RIG-TIMING (TIMING-ORACLE, X86-BENCHRIG, timing parts of N64-BENCH and RETRO-BENCH, FLEET-TURNAROUND) | test-infra | Smallest change one 10-minute single-PC A/B can detect, worst cell in use (down) | Not measured. Dev PC over 10% (one arm read 255, 266, 476 ms). About 1% spread by hand on QUARTZ | 1% desktop cells, 2% threaded and WASM; A/A false alarms 5% or less; commit to verdict 4 min (from about 12) |
| 2 | RIG-GATE (GATE-KILLRATE) | test-infra | Stage A: golden cases that run (up). Stage B: planted regressions caught by a 5-minute gate (up) | A: 11 of 193 (2026-11-27). B: not measured | A: 193 with 0 ROM skips. B: 90% |
| 3 | X86-JIT (X86-DISPATCH + X86-BODY, one block-shape design, one integrator) | speed | StarCraft + AoE frame time, geomean, fleet i3 (down) | About 22.7 ms, derived by me from the 12-03 ranges (sc98 17.0-19.6, aoe 26.0-30.4) | x 0.75 (StarCraft at or above 100% on an i3). The 150% goal needs 2-3x and is a later stage |
| 4 | GB-TESTROMS | compat | Test ROMs passing of the local 4,510 (up) | 143 of the 168 ever run | Set after step 0; working goal 95% of DMG/CGB-applicable |
| 5 | NES-LAZY (plus the NES bench verb) | speed | NES FIX ms per frame, 7-ROM geomean, fleet (down) | Not measured (estimate 2.5-5 ms); Lite 16.0 ms under load | Half; Lite 8 ms or less |
| 6 | X86-Q2-10 | speed | Quake II timedemo ms per frame, dev PC, 4 workers (down) | 210.5 (note) or 219.8-222.6 (verify run on disk) | 142.7 (10%) |
| 7 | SNES-TIMING | compat | Stage A: 65816 timing cells that differ from Mesen (down). Stage B: probe titles with identical write timing, of 60 (up) | Not measured | A: 0. B: 50 |
| 8 | N64-ILCPU (plus the CLOCK probe as a measurement) | speed | 7-game geomean % real time on the IL path (up) | IL not measured; native about 128% on PEARL | Stage 1: equal to native on the same rig. Stage 2: 150% |
| 9 | MD-SOUNDSYNC | speed | Genesis ms per frame, bench geomean (down) | 2.96 (dev PC, 2026-10-16) | 2.47 (1.2x), then 68000 and bus |
| 10 | SVMD-FLUID (plus the 68000 profiler from SEGA-PROBE) | speed, game | Game ticks per 300 frames, room 1 (up) | 262 (260-265, 2026-11-16) | 294 |

Why this order:
1. **RIG-TIMING**: every speed climb is blind without it. Thirteen x86 speed branches have waited for a verdict since 11-27, which shows measurement, not ideas, is the limit.
2. **RIG-GATE**: 182 of 193 cases are skipped. Shared-code speed merges are unsafe until stage A.
3. **X86-JIT**: the named 150% goal, fully fleet-runnable, and 28 rounds of local tuning are spent. Only a redesign is left.
4. **GB-TESTROMS**: best thinking per test minute in the survey. Self-judging ROMs, seconds per try, nothing to download or approve.
5. **NES-LAZY**: the only Lite console with no headroom. It also pays into the bridges, TAS search and every NES test run.
6. **X86-Q2-10**: the named 10% goal. The run is now producer-bound, so it needs a new design, not more raster work.
7. **SNES-TIMING**: the largest pool with one model cause (286 Jank). Stage A needs no commercial ROM.
8. **N64-ILCPU**: removes the x64 dependency with a bit-exact oracle.
9. **MD-SOUNDSYNC**: 22.7% of a browser frame is sound catch-up, and the fix is a proof, not tuning.
10. **SVMD-FLUID**: our own game and ROM. Sixteen rounds of asm shaving stalled at 0.88.

### 2.3 First pitches per climb

**RIG-TIMING**
1. Zero fleet cost: re-analyse existing `run.json` sets (s13verify, s13totq, s13tota, trickle Phase R) with a per-frame paired estimator and report the predicted detectable change.
2. A/A campaigns on four PCs score the estimator choices: wall vs process CPU vs thread cycle time; one physical core pinned vs free; warm-up cut; A B B A blocks; sequential stop at 8 blocks.
3. A planted-effect switch (known k% of extra deterministic work per frame, off by default, hash-neutral) for x86, N64 and retro. The rig must recover +0.5, 1 and 2%.
4. One command: ticket, lease, delta sync (changed assemblies only), job, `verdict.json`. The exe must be proven present on the PC before start (x86sync twice verified an empty folder).
5. Shakedown workload: the 13 waiting x86 speed branches (verdict against their own base, nothing deleted) and a runtime-settings sweep per cell (tiered PGO, GC settings). Those are exact by construction, so any gain is free.
6. Then the N64 cell (per-frame log, counter score, gameplay states) and the retro cell (`--bench` with golden and `--ab` for NES and GB).

**RIG-GATE**
- Stage A: a hash-addressed ROM store on C: (not the NAS), synced to the fleet. Cases pin `romSha256`. A missing ROM is a FAIL. Battery shards run on the fleet.
- Stage B: mutants are reverts of known fix commits plus single-operator mutants. Build the kill matrix; a greedy cover picks the 5-minute gate. Each surviving mutant names a hole, closed by a small test ROM kept in git.

**X86-JIT**
1. Rig step: a flat 32-bit JIT-vs-interpreter fuzzer (this is phase 1 of X86-SILICON), deterministic counters under `X86_JITSYNC`, and an empty-block microbench for ns per block entry, exit and link.
2. Check the optimisation level RyuJIT really uses for emitted regions. Very large methods can fall back to minimal optimisation (from my memory of the runtime; verify in its source). Log IL size and block count per region.
3. Block shape from the cost model: entries at block heads only with the budget per basic block (keep the any-entry version for resumes), a per-exit target slot checked against a code-map generation, a tail loop instead of nested calls, a shadow return stack, cross-page regions with a page-generation guard.
4. Cold-tail middle tier on `DEntry`, the StarCraft self-modifying copy loop, the top three system slow paths.
- Dead list seeded with the 18 measured no-gain items (`C:/BrokenNes-work/resume_1121/jitspeed.md`, `interp.md`).

**X86-Q2-10**
1. Measure the NORASTER floor on current main; it decides the lane order. Split the cold and warm window. Find the allocation sources (5.6 GB per 120 frames).
2. Move vertex-side work (T&L, ImmEmit, setup) to the raster workers with a state snapshot, proven against the s07 sync audit and the 1..8 thread hash matrix.
3. Compiled-block store straight into the FIFO ring. The JIT part goes through the X86-JIT integrator.
4. Join audit round 2 with `X86_NVSYNCLOG`.
- Inner loop on the fleet (producer-only and 2-worker runs). The dev-PC number is taken only at merge points.

**NES-LAZY**
1. NES bench verb (golden, `--ab`, per-frame log), baseline, and the share of PPU and APU stepping in a frame (the ceiling).
2. A written list of every way CPU-visible state depends on PPU or APU time. Three skeptics try to find a missing event before any code exists.
3. Shadow-twin mode; then lazy APU; lazy PPU with an event horizon (NMI edge, sprite-0 dot, A12 edges per mapper, MMC5 hook, frame end); a concrete-type FIX bus; switch-decoded addressing.
4. Scanline fast path with the dot path as twin.
- No merge to main before RIG-GATE stage A.

**SNES-TIMING**
- Stage A: generated 65816 programs, all 256 opcodes x M/X/E/DL not 0/page cross, against Mesen's cycle counter. Black box only (user rule: no Mesen source for SNES).
- Stage B: line geometry (1360-clock line, long dots), auto-joypad window, DMA/HDMA cost, interrupt latency, SMP ratio. The probe set starts with our own SNES ROMs until the library is back.

**N64-ILCPU**
1. Refresh the kit. Measure `COR64_X64=0` vs 1 on the 7 games. Run the CLOCK probe (VI rate 2, 3, 4 on never-idle games, measurement only) to size N64-CLOCK.
2. Port the native-only wins to IL; region compiler with guest registers in IL locals; exact interrupt horizon as one down-counter; block-level interpreter-vs-IL fuzz.
3. Explain the LAZYBR divergence on Racer first (an estimated 3-6% waits behind it).

**MD-SOUNDSYNC**
1. Locate bench ROMs (fleet copies or our own Genesis ROMs); baseline on the rig.
2. Prove that `MdSoundUnit.RunTo` does not depend on how the interval is cut, with a randomised partition fuzz on the state hash. Then sync only on observable touches, and go lazy only over a horizon where the Z80 cannot reach the bank window.
3. 68000 per-access bookkeeping; one "next VDP event" compare.

**SVMD-FLUID**
1. Emulator-side 68000 cycle and call-edge profiler with SGDK symbols (probe builds no longer fit in RAM).
2. V-counter deadline scheduler for deferrable work, ROM-baked animation frames, incremental sprite table, per-area map-word table, neighbour-room build in idle frames.
- Stop at the lag checkpoint and hand a ROM, staged in `C:\BrokenNes-work\releases_pending` while T: is off-limits.

**GB-TESTROMS**
1. Pass rules for gambatte, gbmicrotest, same-suite and age in `GbTestCli`; full baseline; failure clusters per folder; a denominator rule (SGB/AGB-only ROMs excluded by rule, not by result).
2. One cycle model per cluster: mode-3 length and STAT, LCD-on, timer, OAM bug, CGB specifics. Speed guard on the GB bench cell at each merge.

### 2.4 Bench (in promotion order)

| Climb | Promote when |
|---|---|
| X86-SILICON (real-CPU truth for ring-3 x86) | The user says yes to question 9. Its fuzzer phase is already built inside X86-JIT |
| FIRST-DIVERGENCE (= DIVERGE), then HANDHELD-TRUTH, MD-PHASE, NES-EXACT | The ROM store exists |
| X86-NVRASTER | A timed PC is free half the time, or the Q2 producer lane has merged |
| WASM-GAP | NES-LAZY and MD-SOUNDSYNC reach a first summit or plateau, and the WASM cell exists |
| NEST-ORACLE, then NEST-STACK, NEST-CLOCK, NEST-RAMCODE; NEST-AOT (offline oracle) | The user puts Nested in scope and the ROM library is back |
| N64-CLOCK | The probe result is in and the user decides on a second golden set |
| N64-SYSTEST | Free N64 seats (the krom part needs no approval) |
| HEADLESS-THRU | Ticket wait limits the retro climbs |
| X86-D3DCONF, N64-SWRDP | Their prerequisites are settled (test-app toolchain and states; the Vulkan exception) |
| SVSNES-LOADOUT, CTWSMS-LAG, NESFAB-LAYOUT, XPORT-HORIZON | The user reopens the parked game items |
| X86-P99, X86-VOODOO, X86-GPUTIME-CAL, STATE-ZERO, SNES-WORST, BRIDGE-RT, N64-RSPLIVE, N64-ROOTCAUSE, DEEP-GOLDENS | Capacity frees up |
| X86-NT2K, X86-LINUX, X86-3DMARK, X86-DOSSET, X86-HL2READY, X86-W98RES, SNES-DARK, FM2-SYNC, SVP-RT, SVDOS-MINSPEC, NEST-VRAMQ/RASTER/APU | User-gated or low value; not planned |

DET-COST is not a climb of its own: its counters are part of RIG-TIMING and of each speed climb's cost model.

### 2.5 Cross-climb rules

- **Direction per core at start**: speed for x86 CPU, x86 NV, NES FIX, Genesis, N64; accuracy for SNES and GB. The opposite climb of each core stays on the bench.
- **x86 integrator**: the X86-JIT lead owns `I386.Jit.cs`, `I386.Exec.cs`, `I386.Cache.cs`. X86-Q2-10 owns `NvGeForce.*` and sends JIT needs as requests. A cross-climb try records both metrics.
- **Shared patterns doc** (`docs/projects/cognitive-climb/patterns.md`, to write): exact event horizons, partition-invariance fuzz, shadow twin, region compilers with guest registers in IL locals. Four climbs use the same methods.
- **WIP limits**: 10 active climbs, 3 in VERIFY-MERGE, 1 merge in flight.

## 3. Resource plan

### 3.1 Fleet (8 usable PCs)

| PC | RAM | Vulkan | Default role |
|---|---|---|---|
| QUARTZ | 8 | no | Timed rig T1: x86 CPU A/B (X86-JIT) |
| AMBER | 8 | no | Timed rig T2: Quake II producer-only and 2-worker A/B (X86-Q2-10) |
| ZIRCON | 12 | yes | Timed rig T3: retro bench (NES-LAZY, MD-SOUNDSYNC, speed guards for GB and SNES) |
| EMERALD | 16 | yes | Timed rig T4: N64 A/B (N64-ILCPU) |
| DIAMOND | 16 | yes | Shared: x86 exactness for X86-JIT (parity, gate, fuzz); 1 N64 seat |
| SAPPHIRE | 16 | yes | Shared: Quake II hash and thread matrices; 1 N64 seat |
| CORAL | 16 | yes | Shared: retro suites and sweeps (GB, NES twin sweeps, SVMD runs); 1 N64 seat |
| OPAL | 16 | yes | Shared: Mesen runs for SNES-TIMING, Genesis sweeps, RIG-GATE mutants; 1 N64 seat |
| PEARL | - | - | Held worst-case box. Never used without the user's word |
| STONE | - | - | Offline |

Rules:
- A timed lease is exclusive: the PC runs nothing else, both builds run interleaved on that PC, and no result is compared across PCs.
- Shared PCs take up to 3 x86 jobs by RAM (2 on 12 GB) or up to 4 light retro jobs. One N64 emulator per PC.
- Three tiers:
  1. A ticket an agent waits on.
  2. Verification for a merge.
  3. Sweeps, A/A sentinels, the mutant matrix and library hash sweeps. Tier 3 fills idle capacity and the nights, in batches of 20 minutes or less so a PC frees fast.
- Under contention, tier-1 capacity is shared by rank weight: ranks 1-3 weight 3, ranks 4-7 weight 2, ranks 8-10 weight 1.
- Before each lease, an SSH check that the PC is idle and holds no job from another session. Never stop a job we did not start. Record every new folder on a PC.

### 3.2 Dev PC (2 heavy slots)

| Slot | Use |
|---|---|
| A: build and merge lane | Serial queue of builds, publishes, family gates and merges. Nothing holds it idle |
| B: measure and debug lane | Dev-PC-only measurements, profiles, AOT publish for Lite, Mesen lockstep sentinels |

- **Heavy** means over 2 cores for over 60 seconds, or over 4 GB RAM. Everything heavy needs a slot.
- **Cap of 2**: a small wrapper (`coglock`, to write) counts owners named `cog/...` and refuses a third claim, so the workline never takes heavylock's third slot. Tools that self-claim are called with `--no-lock` under a workline ticket.
- **Quake II headline confirm**: takes both slots for about 10 minutes at merge points, so nothing else of ours runs.
- **Build load**: at most 6 builds per round per climb; rounds start staggered; arm bundles and delta sync cut the count. If the build queue's median wait passes 15 minutes, propose a build box on the fleet (SDK as a pushed, recorded zip).
- **Agents**: light tool use only outside the slots (read, grep, edit, SSH). Start with 3 workflows in flight; raise while average CPU is under 70%. Hard line: under 80%.
- **Disk**: worktrees and build outputs only under `C:/BrokenNes-work/cog/wt`, never in the OneDrive repo. Two worktrees per climb, tries as branches. Never `--force` remove a worktree.
- **GUI**: BizHawk and FCEUX need a window, so they run on the fleet, not here.

### 3.3 How experiments queue

- **Ticket**: one folder per try, `C:/BrokenNes-work/cog/<CLIMB>/t<NNN>/` with `ticket.json` (hypothesis, branch, commit, build, arms, jobs, class timed/shared/n64, expected minutes, tier), then `verdict.json`, raw results and `notes.md`.
- **States**: queued, leased, synced, running, collected, judged. An infra failure is retried and does not count as a try.
- **Dispatcher**: a script started by the conductor session (no scheduled task; the keeper stays off). It orders by tier, then age, with round-robin between climbs. It reads the lease file and submits with `submit.py ... --direct`. Until it exists, the conductor hands PCs out by hand in workflow `args`.
- **Allocation**: the conductor is the only one who assigns PCs and slots. Agents never pick a PC.
- **Job length**: every fleet job sets its time limit. Long chains are cut into chunks with states.

### 3.4 Kickoff order

1. **Preflight** (survey only): fleet state by SSH (up, idle, other sessions' jobs, exe present per build, which ROM libraries are on the PCs by hash); local ROM and bench-state inventory; heavy slots; other agents.
2. **Scaffolding**: make `C:/BrokenNes-work/cog/` (state, queue, results, wt, ledger), the slot wrapper and the lease file.
3. **Kits**: push the current-main x86 build, the N64 kit (`n64_provision.py`) and the GB test ROMs.
4. **Baseline evening**: each climb's number with its spread goes on the page.
5. **Ramp**:
   - Day 1: RIG-TIMING, RIG-GATE stage A, MODEL runs for X86-JIT and NES-LAZY, GB-TESTROMS step 0, SNES-TIMING stage A.
   - Day 2: X86-Q2-10, N64-ILCPU.
   - Day 3: MD-SOUNDSYNC, SVMD-FLUID.
   - Add a climb only while the median wait of tier-1 tickets is under 15 minutes and the dev PC averages under 70% CPU.

## 4. Protocol

### 4.1 Speed step

1. **Baseline**: the integration branch tip, measured on the climb's rig the same day. The rig's A/A sentinel for that cell must be green.
2. **Hypothesis**: taken from the tree, with predicted delta, ceiling and kill rule written first. Check it against the dead list.
3. **Change**: branch `cog/<CLIMB>/t<NNN>`, behind a switch that is off by default, reference path kept. Commit message `[<CLIMB> t<NNN>] ...`.
4. **Local smoke** (2 minutes or less): build, hashes equal with the switch on and off on one preset.
5. **Measure**: one PC, A B B A blocks, 3 blocks first, sequential stop up to 8. Per-frame paired ratio on steady-state frames. Wall time for threaded cells, CPU time for single-thread cells. Every run must have identical frame hashes and instruction counts.
6. **Verdict by script**:
   - Keep when the 95% interval excludes zero and the gain is 0.5% or more, with no guard worse than its detectable change.
   - A neutral step is kept only as a named prerequisite.
   - Otherwise revert.
7. **Exactness**: the twin differential (shadow twin where built), golden hashes on the bench scenes, and a wide net fitted to the change (library hash sweep, thread-count matrix, state round trip, gate).
8. **Light verify**: an independent agent re-derives the number from raw data and reruns the oracle. Then the step joins `cog/<CLIMB>/int`.
9. **Cumulative check**: every 5 kept steps and before each merge, the integration branch against the pinned base must show at least 70% of the summed gains. If not, bisect.
10. **Page**: the try is written at queue time and at verdict time. A history point is added at each official re-measure.

Until RIG-TIMING certifies a cell (A/A plus planted effect), verdicts in that cell are "provisional" and cannot merge.

### 4.2 Accuracy step

- Same flow with DIAGNOSE.
- **Keep** when the metric goes up, the passing set has no regression, untouched goldens stay byte-identical, and every touched golden is listed with the proof (test ROM, reference emulator, hardware fact).
- A new guard case is added per fix.
- **Speed guard**: the core's bench cell is not more than 1% slower. A larger cost needs the user's OK.

### 4.3 Merge (the conductor is the only merge marshal)

1. VERIFY-MERGE passes (majority of skeptics fail to refute).
2. Rebase onto current `refs/heads/main` in the climb's worktree.
3. Run the family gate and the hermetic gate. Before RIG-GATE stage A, a change to shared board code does not merge.
4. Guard: `git merge-base --is-ancestor $(git rev-parse refs/heads/main) NEW`, then `git update-ref refs/heads/main NEW OLD`.
5. Sync the primary checkout (`checkout HEAD --` for the index-only files).
6. Never push. Rebuild the user's desktop exe only when their window is closed. Game repos: commit locally on their current branch.
7. Page: history point marked merged, feed line, overview totals.

### 4.4 Stop rules

| Level | Rule |
|---|---|
| Try | Unclear after 2 measurements: reverted, logged "no signal" |
| Hypothesis | 2 different implementations fail: dead list, with the reason |
| Climb plateau | 3 rounds in a row without a kept step, or 6 failed tries in a row where a try costs 10 minutes or more: PLATEAU run |
| Park | The plateau panel's best idea has a ceiling under 5% of the remaining gap, or 2 plateau runs in a row: park with a written verdict; free the resources; promote the next bench climb |
| Review | The conductor reviews each climb every 10 rounds |
| Games | Stop at the lag checkpoint (near-invisible lag), hand a ROM, ask before a hard 0 |
| Usage | No new rounds at ceiling minus 2%. At the ceiling every agent commits verified work and stops; no half-done merge; update the page; tell the user |

### 4.5 Ask the user (one question at a time; other lanes keep going)

- Any download, any licence screen, any hardware test.
- Any read or write on T:, P: or Z:; any use of PEARL; re-enabling the keeper; a push.
- A speed step that is not bit-exact (picture diff listed first).
- A default that changes what the user sees or hears (N64 clock, default engine, a tolerance).
- A golden change no reference can decide.
- A state format that stops old states from loading.
- Parking a ranked climb or reopening a parked item.
- Removing branches or worktrees.

### 4.6 Page updates

- **Events**: try queued, running, judged; lease change; baseline or official re-measure; merge; plateau; park; summit; question asked or answered.
- **Writer**: only the conductor writes the artifact, from workflow returns, read before write with the version check.
- **Local mirror**: `C:/BrokenNes-work/cog/state/*.json` is the source of truth. A snapshot is committed to `docs/projects/cognitive-climb/state/` at each merge.

## 5. Artifact data model

Field names match the draft page where it already reads them (`v`, `h`, `r`, `ev`, `d`, `t`, `m`, `s`). Mapping to the long names: `d` = date, `v` = value, `h` = hypothesis, `r` = result, `ev` = evidence. Values in the examples are examples.

### `climb/overview`

```json
{
  "updated": "2026-12-04 15:00",
  "phase": "Planning: interview",
  "headline": "Heavy cognitive parallel workline",
  "sub": "Speed and compatibility hill climbs across BrokenNes and the games we make.",
  "totals": {"climbs": 10, "active": 0, "blocked": 0, "parked": 0, "summits": 0,
             "tries": 0, "kept": 0, "reverted": 0, "running": 0, "queued": 0, "merges": 0},
  "main": {"commit": "b26034a9", "unpushed": 77, "gate": "11 of 193 golden cases run (2026-11-27)"},
  "usage": {"pool": "Fable weekly", "pct": 0, "stop_new": 88, "pause": 90, "checked": "2026-12-04 15:00"},
  "waves": [{"name": "Rig", "climbs": ["RIG-TIMING", "RIG-GATE"], "s": "todo"},
            {"name": "Day 1", "climbs": ["X86-JIT", "GB-TESTROMS", "NES-LAZY", "SNES-TIMING"], "s": "todo"},
            {"name": "Day 2-3", "climbs": ["X86-Q2-10", "N64-ILCPU", "MD-SOUNDSYNC", "SVMD-FLUID"], "s": "todo"}],
  "bench": [{"id": "X86-SILICON", "title": "Real-CPU truth for ring-3 x86", "trigger": "your yes"}],
  "protocol": [
    "Baseline measured on the rig today, with its spread. Old notes do not count.",
    "One hypothesis, one small change, behind a switch. The old path stays as the reference.",
    "The prediction is written down before the run.",
    "Old and new run interleaved on one quiet fleet PC, same frames, hashes must match.",
    "A script gives the verdict. Noise is a no.",
    "Exactness: twin check, golden hashes, wide sweep. Accuracy fixes: a test ROM or reference decides, and every changed picture is listed.",
    "Independent skeptics attack kept steps before a merge.",
    "Merge guard on every merge. Never pushed.",
    "Every try is logged here, kept or not."
  ]
}
```

The page computes its own stats from `climbs`. `totals` is a cache for other readers, written by the conductor.

### `climbs/<ID>` (one doc per climb)

```json
{
  "id": "X86-JIT", "short": "x86 JIT", "rank": 3, "wave": 1, "family": "x86",
  "kind": "speed",
  "title": "StarCraft and Age of Empires: less time outside cheap compiled code",
  "status": "planned",
  "owner": "",
  "metric": {"name": "StarCraft + Age of Empires frame time, fleet i3 (geomean)",
             "unit": "ms", "dir": "down",
             "how": "x86bench sc98 + aoe, 600 frames, paired A B B A on QUARTZ, steady-state frames",
             "mde": null},
  "stage": "1",
  "stages": [],
  "baseline": null,
  "baseline_note": "Prior about 22.7 ms from 2026-12-03 fleet ranges. Re-measure at kickoff.",
  "current": null,
  "target": null,
  "target_note": "Baseline x 0.75. The 150% goal is a later stage.",
  "guards": [{"name": "frame hashes + end-state md5: sc98 aoe qdos q2 gf256", "s": "unknown"},
             {"name": "JIT vs interpreter parity", "s": "unknown"},
             {"name": "x86 gate (SST 99.09%, test386, Win98 boot)", "s": "unknown"}],
  "oracle": "Identical frame hashes and end-state md5 on five presets; JIT vs interpreter parity; X86_JITDELAY stress; x86 gate; flat 32-bit fuzzer (to build).",
  "history": [{"d": "2026-12-05", "v": 22.4, "commit": "b26034a9", "note": "baseline, 8 blocks, spread 0.6%", "merged": true}],
  "tries": [{"id": "t003", "d": "2026-12-06",
             "h": "Per-exit target slot checked against a code-map generation replaces the hash lookup",
             "pred": "-4% to -8%", "r": "reverted", "delta": "-0.3% (-0.9..+0.3)",
             "ev": "C:/BrokenNes-work/cog/X86-JIT/t003/verdict.json",
             "branch": "cog/X86-JIT/t003", "commit": "1a2b3c4",
             "cost": {"fleet_min": 24, "heavy_min": 6},
             "lesson": "the link path was not the cost"}],
  "next": ["Entry at block heads only, budget per basic block"],
  "dead": [{"h": "X86_PAGELINK", "why": "links 7 M to 23 M per 10 s, no wall gain",
            "ev": "C:/BrokenNes-work/resume_1121/jitspeed.md"}],
  "blocked_on": [],
  "needs": {"timed": "QUARTZ", "shared": 3, "n64_seats": 0, "heavy": "publish builds"},
  "int_branch": "cog/X86-JIT/int",
  "worktree": "C:/BrokenNes-work/cog/wt/X86-JIT",
  "rules": {"plateau_rounds": 3, "plateau_tries": 6},
  "updated": "2026-12-06 14:40"
}
```

- `kind`: `speed` | `compat` | `test-infra`.
- `status`: `planned` | `active` | `blocked` | `plateau` | `parked` | `done`.
- `tries[].r`: `queued` | `running` | `kept` | `reverted` | `inconclusive` | `failed` (infra).
- `baseline`, `current`, `target` are numbers, or `null` when not measured. The board then shows 0%.
- A climb with stages keeps one metric at a time. A finished stage moves to `stages[{name, metric, baseline, final, target, d}]`.
- Keep a doc small: evidence is a path; past 150 tries the oldest move to `climbs_archive/<ID>-<n>`. The db's document size limit was not checked.

Seed values for the ten docs are the table in 2.2 (`baseline: null` wherever it says prior or not measured).

### `climb/resources`

```json
{
  "updated": "2026-12-06 14:40",
  "rows": [
    {"m": "QUARTZ", "cls": "timed", "ram": 8, "vulkan": false, "climb": "X86-JIT",
     "job": "t004 A/B sc98+aoe, block 3 of 8", "s": "running",
     "lease": {"kind": "timed", "by": "X86-JIT", "until": "2026-12-06 14:55"}, "queued": 2},
    {"m": "DIAMOND", "cls": "shared", "ram": 16, "vulkan": true, "climb": "X86-JIT, N64-ILCPU",
     "job": "parity t004; ab30 t002", "s": "running", "queued": 0},
    {"m": "PEARL", "cls": "held", "climb": "", "job": "", "s": "held: worst-case box"},
    {"m": "STONE", "cls": "offline", "climb": "", "job": "", "s": "offline"},
    {"m": "Dev PC slot A", "cls": "heavy", "climb": "NES-LAZY", "job": "build t004", "s": "running"},
    {"m": "Dev PC slot B", "cls": "heavy", "climb": "", "job": "", "s": "idle"}
  ],
  "queue": [{"ticket": "X86-JIT/t005", "kind": "timed", "tier": 1, "wants": "QUARTZ", "eta_min": 10}],
  "wait": {"tier1_median_min": 4, "build_lane_min": 3},
  "note": "Keeper stays off. PEARL is not used."
}
```

### `climb/questions`

```json
{
  "items": [
    {"id": "q-roms", "q": "Where should agents get ROMs from now that X: and T: are gone?",
     "rec": "A local hash-indexed folder on C:, rebuilt from the fleet and local copies. The NAS stays untouched.",
     "why": "The golden suite skips 182 of 193 cases without them.",
     "blocks": ["RIG-GATE", "SNES-TIMING", "MD-SOUNDSYNC"],
     "s": "open", "asked": "", "answer": "", "answered": ""}
  ]
}
```

`s`: `open` | `asked` | `answered` | `dropped`. The page shows `q`, `rec`, `answer`, and greys `answered`.

### `climb/feed`

```json
{"items": [{"d": "12-06 14:40", "t": "X86-JIT t003 reverted: no gain from the per-exit slot", "climb": "X86-JIT", "k": "reverted"}]}
```

Newest first, 200 entries at most. `k`: `kept` | `reverted` | `merge` | `baseline` | `plateau` | `parked` | `summit` | `question` | `infra`.

### Page changes the model needs (small)

- Styles for `queued` and `inconclusive` results and for `blocked`, `plateau`, `parked` status.
- Show `guards`, `blocked_on`, `stage` and `baseline_note` on a card.
- Show `pred` beside the delta in the try log.
- Resources table: class and queue columns.
- Questions: show `why` and `blocks`.

## 6. Questions for the user (in this order, one at a time)

1. **ROM library.** The golden tests and several climbs need the ROM library, and X: and T: are gone from this PC (only Z: is mapped). Where should agents get ROMs from?
   - Recommended: a local hash-indexed folder on C:, rebuilt from the copies still on the fleet PCs and this PC. The NAS (T:, P:, Z:) stays untouched until you say otherwise. If a full copy exists somewhere, give the path and it is copied once.
2. **Timed tests on the fleet.** May speed A/B tests run on a fleet PC when both builds run interleaved on that same PC and it runs nothing else?
   - Recommended: yes. Never compare across PCs. The dev PC is used only for the Quake II headline number.
3. **Job dispatcher.** The fleet keeper is off. May this workline run its own dispatcher from the session (no scheduled task, it stops with the session), with a lease file so agents do not collide?
   - Recommended: yes; the keeper stays disabled.
4. **Portfolio.** Start with these ten: timing rig, regression gate, x86 JIT (StarCraft/AoE), Game Boy test ROMs, NES lazy stepping, Quake II 10%, SNES timing, N64 portable CPU, Genesis sound sync, Super VRUN Genesis speed?
   - Recommended: yes. Nested, the Lite WASM gap and the other x86 compatibility lines wait on the bench.
5. **Merging.** May verified steps merge into local main without asking each time (merge guard, never pushed)?
   - Recommended: yes.
6. **Golden pictures.** When an accuracy fix changes a golden picture and a test ROM or reference emulator proves the new result, may agents re-record it and list the change on the page without asking?
   - Recommended: yes; ask only when nothing can prove which picture is right.
7. **Usage stop.** What is the stop for this workline on the Fable weekly pool?
   - Recommended: no new work at 88%, pause at 90%, checked about every 2 hours once past 70%.
8. **N64 and the portable rule.** N64 runs by default on a native x64 code emitter, which breaks the portable rule of 2026-11-29. Should the portable IL CPU become the default once it matches the native one, with the x64 emitter kept as an optional switch?
   - Recommended: yes. The Vulkan renderer stays the known exception for now.
9. **Real-CPU test tool.** May I build a test-only tool that runs small generated 32-bit instruction snippets on the real CPUs (this PC and the fleet) to record what hardware does? The emulator itself stays pure portable .NET.
   - Recommended: yes.
10. **Quake II headline runs.** The 10% goal is defined on this PC with 4 drawing threads. May a confirm run take both workline heavy slots for about 10 minutes at merge points, a few times a day?
    - Recommended: yes; all step-by-step timing stays on the fleet.
11. **Two test downloads.** May I download two public self-judging test ROMs, AccuracyCoin (NES) and n64-systemtest (N64), pinned with sha256?
    - Recommended: yes. Every other download is asked when its climb is promoted.
12. **Parked game items.** Three game speed items were parked earlier: Super VRUN SNES two-player and max-loadout lag, Master System lag, SMB1 Remake's last lag pass. Keep them parked while Super VRUN Genesis speed runs?
    - Recommended: yes.
13. **PEARL.** It stays held as the worst-case box. May a measurement run there at each summit, and nothing else?
    - Recommended: yes.
14. **Old experiment branches.** Thirteen x86 speed experiment branches still wait for a verdict. May the new timing rig measure them as its first workload and record positive or failure, deleting nothing?
    - Recommended: yes.

## Files

- Draft page: `C:/Users/philt/OneDrive/Documents/PROJECTS/BrokenNes/docs/projects/cognitive-climb/page.html`
- Workline note: `C:/Users/philt/.claude/projects/C--Users-philt-OneDrive-Documents-PROJECTS-BrokenNes/memory/project_cognitive_climb.md`
- Heavy slots: `C:/BrokenNes-work/heavylock.sh`
- Fleet: `E:/fleet/AGENTS.md`, `C:/BrokenNes-work/fleet/RUN_1203.md`, `C:/BrokenNes-work/fleet/X86_JOBS.md`, `C:/BrokenNes-work/fleet/submit.py`
- Timing evidence: `C:/BrokenNes-work/s13verify/ab.out`, `C:/Users/philt/OneDrive/Documents/PROJECTS/BrokenNes/tools/x86bench/README.md`
- Gate: `C:/Users/philt/OneDrive/Documents/PROJECTS/BrokenNes/UAT/run-suite.ps1`, `C:/Users/philt/OneDrive/Documents/PROJECTS/BrokenNes/UAT/cases`
- x86 dead-list sources: `C:/BrokenNes-work/resume_1121/jitspeed.md`, `C:/BrokenNes-work/resume_1121/interp.md`