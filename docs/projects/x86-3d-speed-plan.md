# x86 3D speed plan (FX 5200 + GeForce 256)

Started 2026-11-29. Goal: Quake II timedemo (Win98, P3 866 + FX 5200, 256 MB) at about 10% real time
without a native x64 code generator, and Quake II, UT2004 demo and Far Cry demo each reaching gameplay
through the gametest runner on a fleet PC.

## Measured starting point (2026-11-29, kit C:\BrokenNes-work\q2perf)

| Run | ms per frame | real time |
|---|---|---|
| Q2 demo1 timedemo, normal | 3952 | 0.36% |
| Same, X86_NVNORASTER=1 | 182 | 7.8% |
| Quake 1 DOS, CPU only | - | 20-28% |

10% = 142.7 ms per frame (12.18 M guest instructions).
- Raster about 95%: RunRc/RunFp allocate per pixel (2.06 GB per frame, 345 gen0 GCs per frame).
- CPU/FIFO 182 ms: compiled blocks about 78 ms, cold interpreted code about 36 ms, MMIO FIFO store about 36 ms, glue about 31 ms.

## Decisions (user interview 2026-11-29)

- **Scope:** speed plan + gametest runner improvements + FX 5200 GPU timing.
- **GPU timing:** a machine switch, ON by default for new machines. States record it; old states load with it off and replay exactly.
- **Cards:** FX 5200 (NV34 Rankine) and GeForce 256 (NV10 Celsius). Voodoo and ViRGE are left as they are.
- **Drawing threads:** auto, capped (for example 4 on the dev PC, 2 on a fleet i3). Results are identical for any thread count.
- **Done means:** Q2 timedemo at about 10%, plus Q2, UT2004 and Far Cry in gameplay on the fleet overnight.
- **Accuracy:** near-exact is allowed. Rare off-by-one colour differences are accepted when a step is much faster, and each one is listed with a picture diff. Everything else stays bit-exact. Threading must be bit-exact between 1 and N threads.
- **Machines:**
  - Short interleaved A/B runs on the dev PC through heavylock, max 3 slots, never redlined.
  - Long game runs on the fleet. Never PEARL.
- **Merging:** each step merges to main when its checks pass (merge guard, desktop exe rebuilt). No push until the user says.
- **If short of 10%:** keep finding and fixing the next hot spot. No native x64.
- **Dashboard:** one live artifact for this line, updated at every milestone.

## Phases

### P0 - harness (first, lanes in parallel)
- **Bench kit:**
  - Generalise q2perf into tools/x86bench: run a state for N frames, A/B interleaved, ms per frame, frame hashes, picture diff (count, max delta, diff PNG).
  - A second bench state for the GeForce 256 (a 3D game or 3DMark state on WIN98-P166-GEFORCE).
- **Runner:**
  - Per-game STEPS.txt, appended after START.BAT. Far Cry needs it to click "Launch Demo".
  - Per-step frame and wall times in report.md, with "slow" and "hung" told apart.
  - Check and cut the about 5 GB heap growth per {save:}.

### P1 - single-thread raster (NV34 first, then NV10 through the shared helpers)
1. Allocation-free RunRc/RunFp (double-buffered registers, no float[] per FP instruction).
2. Flat-array G() plus a per-draw state snapshot.
3. Texture fetch: host span per draw, power-of-two masks, swizzle tables, palette snapshot.
4. FP/RC pre-decode, then compiled delegates (no FMA). Near-exact cases are reported.

### P2 - threaded, deferred raster
- Band-parallel raster on worker threads, running beside the guest CPU.
- Join before every guest-visible read: QUERY_GET, FENCE, surface locks, BAR1/VRAM reads, render-to-texture, save states, scanout.
- Auto thread cap.
- Frame-hash test, 1 thread vs N threads.

### P3 - CPU/FIFO side
- ImmEmit without a per-vertex Clone.
- Direct JIT store path into the FIFO (target about 150 ns per store).
- JITHOT / X86_JITHOTPG retest on Q2.
- Inline x87 + SAHF/FNSTSW/_ftol.

### P4 - GPU timing model
- Model FX 5200 and GeForce 256 fill/setup time, calibrated against period benchmark numbers (archive.org reviews).
- The guest waits on GET/fences as on real hardware.
- Machine switch, default on; state flag is append-only.

### P5 - games
- Fleet overnight gametest runs: Quake II, UT2004 demo (botmatch) and Far Cry demo (Launch Demo, Research level).
- Shots and fps in the dashboard.

### P6 - climb
- Re-profile and fix the next hot spot until 10%, no native x64.

## Checks per step
- **Frame hashes:** on q2_demostart.bin (and the GeForce 256 state), with GPU timing off. They must be identical, or any near-exact difference is listed.
- **Timing:** interleaved A/B, 120 frames, on a heavylock slot.
- **Battery:** the x86 gate/battery must still pass.

## Decision 2026-11-29 (GPU timing bus)
User: "Add AGP, make it default". The GPU timing gets an AGP 4x/8x profile, the default for the FX 5200 and the GeForce 256; PCI stays as an option. See docs/projects/x86-gpu-timing.md risk R4 / step S10 (AGP moves into the main steps).
