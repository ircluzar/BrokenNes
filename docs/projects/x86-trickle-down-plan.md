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
