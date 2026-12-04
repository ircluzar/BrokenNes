# x86 speed trickle-down plan (older CPUs and GPUs)

Planned 2026-11-30, to start after the weekly usage reset (2026-12-03 09:00 UTC).

User, 2026-11-30: "add a future workline planned for after the reset, where we want to basically review the various older gpus and cpus and ensure that the speed acceleration stuff we did for the newer ones trickles down to the other ones so that every cpu and gpu can benefit of the optimizations."

## Why

The x86 3D speed line (docs/projects/x86-3d-speed-plan.md, s03-s10 + s07) made the GeForce FX 5200 (NV34 Rankine) and the GeForce 256 (NV10 Celsius) much faster:

- Quake II on P3 866 + FX 5200: 0.36% -> 5.9% real time.
- GeForce 256 Q2 test: 186 -> ~39 ms per frame.

The older cards have their own code and gained nothing: S3 Trio64 2D, S3 ViRGE 3D (S3d), 3dfx Voodoo 1, and plain VGA. The CPU side gained only from the x87 fast path (s10), which is global; StarCraft and AoE on the P166 + S3 moved 0-5%.

## Rules (same as the 3D speed line)

- Pure portable .NET: no native x64 code generation, no host-GPU drawing (feedback_portable_software_lines).
- Bit-exact: frame hashes and save-state bytes identical to main. Threaded paths must give identical results for 1..N threads. Any near-exact difference is listed with a picture (tools/x86bench diff) and needs the user's OK.
- Measure first: interleaved A/B (tools/x86bench ab) on a heavylock slot. Long game runs go to the fleet (never PEARL).
- Merge each step when its checks pass (merge guard, ff-only, desktop exe rebuilt), never push without the user.
- Respect the weekly usage stop.

## Phase R - review (first, read-only + measure)

For each emulated card and CPU model:
1. Pick a representative bench state and add an x86bench preset:
   - S3 Trio64: StarCraft st_ingame, AoE st_a23.
   - ViRGE: a 3D state from C:\BrokenNes-work\virge.
   - Voodoo: a Glide state from C:\BrokenNes-work\voodoo.
   - VGA/DOS: Quake DOS timedemo.
   - CPU-only: Quake DOS (x87 heavy), test386 / SST loops.
2. Profile the state, then split CPU time from card time with a NORASTER-style switch where the card has one.
3. Map each 3D-line technique to the card's code and say whether it applies, with an estimated gain.

Output: a ranked list of steps with expected gains, in this doc.

## Phase R results (2026-12-03)

Measured on the fleet (one job per idle PC, EventPipe sample profiles + X86_TIMEPROBE / X86_JITSTAT runs) and on the dev PC under a heavylock slot.
Raw data: C:\BrokenNes-work\trickle (profiles, bucket.py) and C:\BrokenNes-work\x86fleet\results\tr1203w0..w3.

### Presets (tools/x86bench, `x86bench presets`)

| Preset | Card / CPU | State | Notes |
|---|---|---|---|
| sc98 | S3 Trio64 + SB16, P166 MMX | sc98_st_sbingame2.bin (StarCraft in game) | 600 frames |
| aoe | S3 Trio64, P166 MMX | aoe_st_a23.bin (AoE in game) | 600 frames |
| voodoo | 3dfx Voodoo 1 (Glide), P166 MMX | voodoo_st_q16.bin (Quake II demo on 3dfxgl) | 300 frames |
| qdos | VGA mode 13h, P166 MMX | qdos_p166_f4500.bin (Quake 1.06 timedemo, FreeDOS) | CPU + x87 only |
| qdos_386 / qdos_486 / qdos_dx4 / qdos_p2 / qdos_p3 | same disk, other CPU models | qdos_386_s30000 / qdos_486dx2_s9000 / qdos_486dx4_s6000 / qdos_p2_s701 / qdos_p3_s301 | a state records its CPU model, so each model has its own state (all in the timedemo) |

Missing: **ViRGE 3D**. The old ViRGE disks/states in C:\BrokenNes-work\virge were scratch and are gone. A new one needs a cold Win98 boot, the S3V driver install, a restart and a D3D test: not cheap, so not made. test386 / SST are correctness loops, not speed loops: not used as presets (Quake DOS covers the CPU + x87 side).

### Where the time goes

| Preset (PC) | Real time | Card | CPU: compiled blocks | CPU: interpreter + dispatch | x87 helpers | Other |
|---|---|---|---|---|---|---|
| voodoo Q2 (CORAL, 1500 fr) | 48% | **Voodoo raster 48%** + 4% setup | 16% | 18% | 13% | GC/scanout small |
| sc98 StarCraft (CORAL / QUARTZ 12000 fr) | 73-84% | S3 2D ~0%, scanout 1% | 32% | 60% (Exec1 self 45%) | 0% | sound 3% |
| aoe AoE (EMERALD / ZIRCON 12000 fr) | 47-55% | S3 2D 0.3%, scanout 1% | 22% | 63% (Exec1 self 48%) | 3% | sound/OPL 5%, Memmove 4% |
| qdos P166 (EMERALD) | - | VGA REP MOVS frame copy ~13% (Movs/MovsChunk + Store32Slow) | 20% | 61% (warm-up heavy) | 11% | machine 6% |

Long TIMEPROBE runs (12000 frames, so warm-up is diluted):
- AoE: Exec1 303 s; compiled blocks 188 s (62%); steps without a compiled block 318 M / 51 s (17%), of which 251 M are the "none" decline path (sequential interpretation after a decline) and 62 M "counting"; the rest (~21%) is Exec1 dispatch between blocks. Cross-page block exits are not linked (linkwhy otherpage 34.8 M in the local JITSTAT run): each returns to Exec1.
- StarCraft: Exec1 228 s; compiled 161 s (70%); uncompiled 25 s (11%); dispatch ~18%.

So on the S3 Trio64 games the card is ~1%: the S3 2D engine and the VGA render are not worth a step. The CPU side (Exec1 dispatch, uncompiled steps) is the whole cost.

### JIT coverage per CPU model

Quake DOS timedemo, one state per model, X86_JITSTAT=1 (js_q\*.txt, val_qdos_*):

| Model | Guest timedemo | ns per guest instr (short run) | Interpreted instrs |
|---|---|---|---|
| 386DX+387 | - | 7.7 | warm-up only (warming / pending) |
| 486DX2 / DX4 | - | 6.1 | warm-up only |
| P166 MMX | 18.6 fps | 7.9 | warm-up only |
| Pentium II | 70.8 fps | 9.5 | warm-up only |
| Pentium III | 122.9 fps | 9.9 | warm-up only |

No CPU model takes a slower path: every model compiles the same blocks and interprets only while warming up. The P2/P3 numbers are higher per instruction because their states sit in heavier timedemo frames, not because of a model path. The s09/s10 gains are global and reach every model.

### Voodoo detail

300-frame mode histogram (X86_VDOLOG): two pixel modes are ~95% of the pixels:
- fbz 000B4771 / cp 0C480015 / am A9040400 / tm 8C26150F (P8 bilinear perspective, no blend): 29.4 M pixels.
- fbz 000B4371 / am A9002010 (lightmap blend) / tm 8C261A0D (RGB565): 29.1 M pixels.

### Technique map

| Technique | S3 Trio64 2D | ViRGE S3d | Voodoo 1 | VGA | CPU models |
|---|---|---|---|---|---|
| s03 allocation-free pixels | n/a (~0% of time) | already (TriState struct) | done in B1 (no closure) | n/a | - |
| s04 per-draw snapshot | n/a | already | **B1** (NativeTri) | n/a | - |
| s05 texture fast path | n/a | unmeasured (no state) | part of B1 (lookup + layout snapshot); more = s06 | n/a | - |
| s06 per-mode pixel paths | n/a | unmeasured | 2 modes = 95% of pixels: est. 1.2-1.4x on the raster share | n/a | - |
| s07 deferred ordered raster | n/a | unmeasured | **B2**: raster 48% overlaps the CPU, est. up to ~1.8x | n/a | - |
| s08 cheaper MMIO word | n/a | unmeasured | Voodoo setup ~4%: small | n/a | - |
| GDI span fills | ~0% of time in the games | - | - | REP MOVS to VGA ~13% of Quake DOS: bulk copy est. 1.1x | - |
| s09/s10 JIT + x87 | - | - | - | - | already global; no per-model gap |

### Ranked steps

1. **Voodoo deferred raster worker (s07 style)**: the raster is half of Voodoo Q2 time; est. up to 1.8x on Voodoo games. Needs B1's snapshot first. (B1 + B2.)
2. **Voodoo per-mode pixel paths (s05/s06)**: the two Q2 modes as specialized loops; est. 1.2-1.4x of the raster share (less once B2 hides the raster behind the CPU).
3. **CPU: link cross-page block exits / cheaper Exec1 dispatch**: ~20% of StarCraft/AoE time is dispatch, ~11-17% uncompiled steps. The only big lever for the S3 games; it is JIT-lane work (all models gain).
4. **VGA REP MOVS bulk path**: ~13% of Quake DOS (mode 13h frame copy); est. 1.1x on DOS games.
5. Not worth a step now: S3 Trio64 2D / render (~1%), sound (3-5%), Voodoo MMIO word cost (~4%). ViRGE: unmeasured until a state exists.

### Phase B results

| Step | Branch / commit | Voodoo Q2 (voodoo preset) | Bit-exact evidence |
|---|---|---|---|
| B1 native pixel loop on a per-triangle snapshot | x86-trickle-b1 004ba3bb | dev PC 1.09x (noisy); CORAL 1.02x | 4 reps x 600 frames identical to main; --x86voodoo 22/22 |
| B2 ordered raster worker + front-buffer-only picture wait | x86-trickle-b2 e668f4ca + 7ad18bb2 | dev PC 1.48x (4 reps: 26.7 -> 18.1 ms); CORAL (fleet PC running nothing else, interleaved, 4 reps each) 28.4 -> 21.2 ms = 1.34x | frames + state bytes identical: main / X86_VDOTHREADS=0 / 1 (2000 frames on CORAL + QUARTZ, 400 on the dev PC); StarCraft, AoE, Quake DOS, q2, gf256 identical to main |

What limits B2 now: the single worker. X86_VDOSYNCLOG=1 shows the picture skips its wait on ~88% of frames, but when a whole Quake II scene is queued (~1000 jobs) the worker is behind (~0.2 s of waits per 100 frames). Next for the Voodoo: make the raster itself faster (rank 2, per-mode pixel paths) or split rows over 2+ workers (needs a barrier for queued texture stores and rotating stipple).

## Techniques to carry down

| From step | Technique | Likely targets |
|---|---|---|
| s03 | Allocation-free per-pixel paths (no per-pixel arrays/clones) | Voodoo pixel pipeline, ViRGE S3d, S3 BitBLT/ROP |
| s04 | Flat register/state store + per-draw state snapshot | Voodoo registers, ViRGE S3d registers |
| s05 | Texture fetch fast path (resolve once per draw, power-of-two masks, tables) | Voodoo TMU, ViRGE texturing |
| s06 | Pre-decoded / compiled per-draw pixel paths (delegates, interpreter kept as reference + diff mode) | Voodoo fbzColorPath / alphaMode / textureMode / fogMode combos, ViRGE blend/texture modes, S3 ROP3 |
| s07 | Threaded, deferred band raster with sync-point audit | Voodoo triangles (best match), ViRGE 3D, large S3 BitBLTs |
| s08 | Cheaper command FIFO / per-word cost | Voodoo CMDFIFO / PCI writes, ViRGE command DMA, S3 MMIO image transfers |
| GDI fix | Span fills for plain copies (SRCCOPY rows) | S3 2D rect fills and BitBLT, VGA |
| s09/s10 | JIT threshold (no win), inline x87 (global) | Check JIT coverage on every CPU model (386/486/P5/P166/PII/P3): do the older models take slower paths (cycle models, flags, MMIO) that the P3 numbers hid? |

## Phase B - build (one step at a time, from the ranked list)

Each step: build in a worktree, A/B, bit-exact checks (its own card's states plus the FX 5200/GF256 regression windows, StarCraft/AoE, x86 checks), adversarial verify, merge, dashboard update.

## Done means

Every card and CPU model has an x86bench preset, a measured before/after, and the techniques that apply are carried down. The not-applicable ones are written down with the reason.
