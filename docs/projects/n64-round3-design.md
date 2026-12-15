# N64 CPU round 3: design (lane n64-cpu, 2026-12-14)

Branch `n64-cpu-r3` (worktree C:/BrokenNes-work/wt/n64-cpu-r3), off main bacb8f04.

## Stage 0: measure first (built, committed)
Round 2 tried levers inside the batched-segment hot path and got 1-3 %. Before redesigning the JIT, stage 0 counts where the guest steps actually run. `COR64_R3_STAT=1` is a measurement-only switch. It is off by default and changes no machine state: the hashes with it on equal the hashes with it off. SessionProbe prints:
- `R3STAT`: steps in a segment's hot path, steps run per step (StepTicks), segment entries, segment entries that took the per-step copy, chained block entries, the code words those entries validated, and link-site misses.
- `R3HIST`: per-step steps by kind:op. `br` = a branch, `ds` = a delay slot, `ps` = other, and the `sc-` prefix = inside a segment's per-step copy.

Script: UAT/n64/r3stat.sh (envab plus these lines). Local runs, 1800 frames, cold boot, one emulator under coglock:

| game | seg hot steps | per-step steps | per-step share | seg entries | seg -> slow copy | chain entries | words validated / executed step |
|---|---|---|---|---|---|---|---|
| SW Racer | 2.48 G | 0.38 G | 13 % | 457 M | 2.6 M (0.6 %) | 296 M | 1.12 |
| GoldenEye | 0.22 G | 0.054 G | 20 % | 41.6 M | 1.0 M | 14.6 M | 0.85 |
| Perfect Dark | 0.45 G | 0.66 G | **59 %** | 160 M | **46.9 M (29 %)** | 64 M | 0.88 |
| Mario Tennis | 0.12 G | 0.24 G | **66 %** | 49 M | n/m | 13 M | 0.58 |
| SM64 | 0.26 G | 0.49 G | **65 %** | 93 M | n/m | 34 M | 0.80 |

Perfect Dark R3HIST: about 90 % of its per-step steps are `sc-` (a segment's per-step copy), and they are plain lw/addiu/sll/addu/sw/lwc1. These are not ops that the segment code cannot handle. A segment falls into the per-step copy when the interrupt-check cadence (every 4 steps) would land inside it while the quiet window is not open (`Quiet` = 0 at entry: X64EXITS entryQ0 invalid = 1.97 M), or when it is entered mid-way (a check resume, a mid-block link). After that, every step to the segment end pays the full per-step tick and check.

X64EXITS (PD): 3.96 M check exits, all of them with Quiet = 0. That is the "establish the window" round trip to managed code. In Racer, 87 % of steps are already in hot segments.

So the 30 host cycles per instruction have two different causes:
1. **Racer-like games (hot segments dominate):** chained-entry code validation runs at about 1 word compare per executed instruction (VAL64 halves the compares, but not the loads). Average segment length is 5.4 steps, and each segment pays an entry test (budget, cadence, quiet). GPRs live in memory.
2. **PD / Tennis / SM64-like games (per-step dominates):** the cadence-4 interrupt check, together with a quiet window that is closed after every handler or interpreter step, pushes most of the work into the per-step copies.

Note: COR64_BATCH 16/64/256 gave identical hashes in the SessionProbe bench, and about the same speed on PD (local, noisy). The managed batch loop is not the bottleneck.

## The structural redesign (stages 1-4, each behind COR64_R3_*=0)
Every stage must stay exact (same steps, same interrupt-check points, same hashes) and pass KROM=1 gate.sh.

### Stage 1: COR64_R3_SEGCUT (per-step share, exact)
Today a segment is either all-fast or all-per-step. Instead, when the cadence lands inside the segment and the window is closed, enter a **split** path. Run fast up to the step where the first check is due (k = 4 - cad, known at entry), do the check inline there, then continue fast if it skips. If it is real, leave exactly as StepTicks would. This needs a computed entry into the fast code: emit the fast body as 4 phase variants, or as a jump table on (4 - cad) into a hot body with a check site every 4 steps. Bounded by the cadence, so at most 4 copies per segment, or 1 copy with check sites at fixed residues plus a phase-rotated entry.
Expected: PD/SM64/Tennis per-step share from 59-66 % to about the Racer level (13 %).

### Stage 2: COR64_R3_QCARRY (quiet window survives handlers, exact)
`m_QuietValid` is dropped by every handler or interpreter step. Recompute it in RecEntry from Cop0 (MI pending, SR IE/EXL, the Compare distance) instead of requiring a prior check exit. This is the same function RecCheckQ already evaluates, so it is exact, provided no check is skipped that would have fired. That holds because the window is derived from the same state at the same Count. Removes the 3.96 M Quiet = 0 check exits in PD.

### Stage 3: COR64_R3_PAGEGEN (code validation per page, not per word)
Replace word-by-word chain-entry validation with a per-4 KB-RDRAM-page code generation. The single choke points that write RDRAM are: the native store path (already page-flagged for RDP guard), MemoryController writes, PI/SI/SP DMA, and the RDP. Each bumps gen[page] only when page.hasCode (a bit set at compile time). A block records the gens of its 1-2 pages, and the chain entry compares 1-2 words. Exactness: a missed writer is a correctness bug, so the stage keeps a **shadow mode** (COR64_R3_PAGEGEN=2: do both checks and count disagreements) that must read 0 on the 353-game sweep before the stage goes default on.
Expected: Racer about -1 compare+load per instruction (about 10-15 % CPU).

### Stage 4: COR64_R3_REGALLOC (GPRs in host registers across a segment)
Round 2 found no free host registers, because the emitters use rax/rcx/rdx/r8-r11 as scratch. Plan: move the scratch set to rax/rcx/rdx/r8/r9, which frees r10/r11. With PTDERIVE, r14 is free (RCACHE uses it). Then cache the 3 hottest GPRs of the segment in r10/r11/r14. Write-back happens at every exit and cold path: the segment's slow labels already funnel through ExitCode and the per-step copy, so a single flush before each `slowL` / cold exit keeps the GPR file exact. Stores and loads keep going through the existing inline fast path.

### Order and measurement
Stage 1 first, because it addresses the largest measured share in the below-realtime titles (PD, Tennis, GoldenEye are on the list). Then 2, then 3 (with the shadow sweep), then 4. Each stage gets envab on exclusive fleet leases for SW Racer, GoldenEye, Perfect Dark and Mario Tennis plus the 31 below-realtime titles, and the KROM gate. The final step is the 353-game re-sweep with probe_lock, one emulator per PC.
