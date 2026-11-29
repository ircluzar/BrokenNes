# x86 GPU timing model (FX 5200 + GeForce 256)

Design written 2026-11-29 for phase P4 of [x86-3d-speed-plan.md](x86-3d-speed-plan.md). No code yet. Implementation
starts after the P1/P2 raster steps, which are editing `NvGeForce.Rankine.Pipe.cs`, `NvGeForce.Graph.cs` and
`NvGeForce.Celsius.cs` right now.

Paths are relative to `Windows/NesEmulator/x86/` unless they say otherwise. Line numbers are from main at c5e5caf8
and will move.

## Summary

- **Goal:** the emulated GeForce FX 5200 (NV34 Rankine) and GeForce 256 DDR (NV10 Celsius) draw no faster than the
  real cards. Today the GPU finishes every command inside the guest's MMIO store, and Quake II's timedemo reaches
  about 327 fps (about 4.7 game frames per vsync) on the P3 866 + FX 5200 machine.
- **How:**
  - Each FIFO method gets a cost in GPU core clocks. The cost comes from exact geometric counts: words pushed,
    vertices times vertex-program length, triangles, covered fragments, textures, and bytes of colour, Z and
    texel traffic.
  - A draw costs `fixed + max(vertex, setup, fragment core, memory)`.
  - The pusher no longer runs inside MMIO stores. It runs at CPU batch boundaries, only while the GPU timeline has
    caught up with guest time.
  - Completions follow on their own: GET, notifiers, fences, queries, REF, IRQs and flips land when the GPU really
    gets there.
- **Deterministic:** integer math only. No host clock, no thread count, no raster path, and no `X86_NVNORASTER` can
  change guest timing.
- **Switch:** `GpuTiming`, a machine switch. It is ON for new machines. A state records it in an append-only `GTIM`
  tail of the NV card blob. Off writes no tail, so off states stay byte for byte what they are today, and a state with
  no tail loads with timing off and replays exactly.
- **Calibration:**
  - A Workshop microbench reproduces the measured fill and triangle rates (Table B of the research).
  - Game runs check GPU-bound frame-rate ratios: Quake II now, and Quake III / 3DMark2001 if the user approves them.
- **Size:** 10 steps for one agent (S1-S10). S1-S9 are needed; S10 is optional.
- **Review 2026-11-29** (design critique, no code): added the channel scheduler (H9), PIO ordering (H1), live
  `busy` (H5), PTIMER monotonic/TIME-write/ALARM rules (H7), the system-memory fetch term (section 1), honest
  forward-compatibility wording (section 4), and R11-R16. The v1 fill fit was checked against its sources: the
  numbers are quoted correctly, but the GF256 multi-texture rate does not fit (11% low) and the FX multi-texture
  decomposition rests on an unproven "2 textures per pixel" reading (2.3, R16).

## 1. What is modelled

| Unit | Modelled as | Source of the count |
|---|---|---|
| Pusher / command fetch | 1 core clock per pushbuffer word, plus bus time when the pushbuffer is in system memory | `RunPusher` word loop (Fifo.cs:129-160), PIO path (Fifo.cs:110) |
| Per draw | fixed start-up cost per BEGIN_END / DrawPrim | `RankineFlush` (Rankine.Pipe.cs:443), Celsius `DrawPrim` (Celsius.cs:266) |
| Vertex | NV34: clocks from the vertex-program length. NV10: clocks from the T&L mode (lights, texgen) | VP length at flush; Celsius light-enable and texgen state |
| Triangle setup | clocks per triangle that reaches setup, and a smaller cost per culled or clipped-away triangle | `RTri` (Rankine.Pipe.cs:877), Celsius `Tri` (Celsius.cs:501) |
| Fragment core | covered fragments x clocks per fragment (textures, combiner stages, FP instructions) / pipes | covered-fragment count from the integer setup (see 1.1) |
| Memory | colour write, blend read, Z read/write, texel fetch, in bytes, against effective bandwidth | per-draw state: colour/Z format, masks, blend, Z func, texture formats and filters |
| System-memory fetch (review 2026-11-29) | vertex-array bytes (Rankine VTXBUF, Celsius arrays), texels, palettes and FP programs whose DMA object targets PCI/AGP memory: bytes / `bus_Bpc`, as a fifth term inside the draw's `max()` | `DmaRead32Any` in Rankine.Pipe.cs:55/177/551, `DmaAddr(t.Dma, ...)` at Rankine.Pipe.cs:810, Celsius `TexRead`/`PalRead` via `SysRead32` (Celsius.cs:357-371). Vertex fetch counts bytes per vertex fetched, from the array strides, once per index (no post-T&L cache, see R14) |
| Clears | width x height x (colour bytes + Z bytes), write-only, at full bandwidth | `RankineClear` (Rankine.cs:100), Celsius clear |
| 2D | bytes read + bytes written; system-memory sides at bus rate | `M2mf` (Graph.cs:215), `Gdi` (252), `SolidRect` (302), `SwzUpload` (315), `Sifm` (362), `Blit` (430), `Ifc` / `Index` |
| Flip / vblank | optional: FLIP_WAIT and semaphores hold the pusher until vblank (S10) | Rankine.cs:49-56, Fifo.cs:199 |

Not modelled:
- CPU-side costs (BAR1 writes, MMIO latency). These belong to the CPU model.
- Texture-cache misses by address.
- Memory page and bank conflicts.
- Real hierarchical-Z.
- Anything in the 3D-card ladder above these two cards.
- Voodoo and ViRGE stay as they are.

### 1.1 The counts must be exact and independent of the raster

- **Covered fragments** are counted before the Z test. They come from the integer edge setup: span extents per
  scanline after scissor and clip, worked out once per triangle before any band split.
  - This count is computed even when `X86_NVNORASTER=1`.
  - It is identical for 1 and N drawing threads and for the exact and near-exact raster paths.
  - A unit test pins it (S4).
- **Post-Z counts are never used for cost.** Z results could move with a near-exact raster change, and the deferred
  threaded raster (P2) may not have finished when the cost is charged. Z savings are folded into a per-card
  Z-traffic factor `kz` instead (section 2.3).
- `RankinePixels`, `RankineTris` and `Pixels3D` are diagnostic totals and stay that way. The cost model keeps its
  own per-method counts and never reads running totals.

## 2. Cost formulas and starting constants

### 2.1 Time base

- The GPU timeline is a `long` in **GPU core clocks** (`gpuClk`):
  - FX 5200: 250 MHz, 4 ns per clock.
  - GeForce 256: 120 MHz.
- Guest time at a batch boundary is `nowNs`, an integer worked out from `Clock` through the IPSE epochs, the way
  `MicrosNow` is (PcMachine.cs:58-72) but in ns.
- Clocks are worked out from the absolute value every time, so no rounding error builds up:
  `nowClk = nowNs * fMHz / 1000`. A `long` is enough for more than 400 days of guest time at 250 MHz.
- No floating point anywhere in the model. Fractions are 8.8 fixed point (suffix `_q8`).

### 2.2 Per-draw cost

```
draw_clk = C_draw + max(V, S, F, M)

V = sum over vertices of vtx_clk                 (vertex engine)
S = setup_clk * tris_set_up + cull_clk * tris_culled
F = sum over triangles of covered * frag_clk / pipes_eff
M = bytes_q8 / Bpc_q8                            (bytes per core clock, effective)

bytes per covered fragment =
      Bc * colour_write                          (2 or 4)
    + Bc * blend_reads_dst
    + Bz * kz * (z_test_reads + z_write)         (Bz 2 or 4; Z24S8 = 4)
    + sum over enabled textures of Bt(format) * Kt * Kf(filter)
```

- `max()` models the pipelined units inside one draw. Draws run one after another, with no overlap between draws.
- Every method also costs `1` clock per pushbuffer word (`P`), on top of what it does.
- Pushbuffer words fetched from a system-memory DMA object also cost bus time: `words * 4 / bus_Bpc`.
- Kf = 1.0 for nearest and bilinear, 2.0 for trilinear and anisotropic.
- Bt = 0.5 for DXT1 and 1 for DXT3/5. Otherwise Bt is the texel size.

**NV34 vertex:** `vtx_clk = max(2, ceil(vp_instr / 2))`.
- 2 clocks is the 0.5 vertex/clock peak (125 Mvert/s).
- The driver turns fixed function into a vertex program, so the length we see is the real length.
- Check: a 1-light program of about 18 instructions gives 9 clocks, 27.8 Mvert/s. A program of about 90
  instructions (8 lights) gives 45 clocks, 5.6 Mvert/s.
- Measured 3DMark2001 polygon rates: 22.3-33.1 and 3.8-4.9 MTri/s [4][5] (64-bit board 27.4 / 3.7). S7 replaces
  these guessed lengths with the lengths the driver really uploads.
- **Review 2026-11-29:** the 8-light guess (5.6 Mvert/s) is *above* the whole measured range: hitting 4.9 needs at
  least 51 clocks (about 102 instructions), 3.8 needs 66. Do not read the guess as a match. The comparison also
  assumes one transformed vertex per triangle (long strips); if the 3DMark high-polygon test is indexed with reuse,
  the real card transforms fewer vertices than it draws triangles and our per-vertex cost would be too high (R14).

**NV10 vertex:** `vtx_clk = 6 + 7 * lights + 2 * texgen_units`, or 4 for pass-through (pre-transformed) vertices.
- This gives 13 clocks with 1 light (9.2 Mvert/s) and 62 clocks with 8 lights (1.9 Mvert/s).
- Measured: 8.8 and 1.8 MTri/s [5].

**Fragment core cost:**
- **NV34, register-combiner / PS1.1 path:** `frag_clk = max(T, ceil(stages / 2))` with `pipes_eff = 4` (4x1).
- **NV34, fragment-program / PS1.4-2.0 path:** `frag_clk = max(T, alu_instr)` with `pipes_eff = 2`. Beyond3D
  measured about 500 Mpix/s peak on this path, so it behaves as 2 pipes [7].
- **NV10:** `frag_clk = T` (loopback: a second texture costs a second clock) with `pipes_eff = 4`. The two general
  combiners cost nothing extra.
- T is the number of enabled texture units, at least 1.

### 2.3 Starting constant table (cost table v1)

| Constant | FX 5200 128-bit (default) | FX 5200 64-bit (profile) | GeForce 256 DDR |
|---|---|---|---|
| core clock | 250 MHz | 250 MHz | 120 MHz |
| raw bandwidth | 6.4 GB/s (400 MT/s x 128-bit) | 2.66 GB/s (333 MT/s x 64-bit) | 4.8 GB/s (300 MT/s x 128-bit) |
| memory efficiency eta | 0.84 | 0.84 | 0.84 |
| `Bpc_q8` (raw x eta / core clock) | 21.5 B/clk (5504) | 8.94 B/clk (2289) | 33.6 B/clk (8602) |
| clears / 2D write `Bpc` (eta = 1) | 25.6 B/clk | 10.6 B/clk | 40 B/clk |
| `kz` (Z traffic factor) | 0.35 | 0.35 | 1.0 |
| `Kt` (texel bytes per texel size) | 0.55 | 0.55 | 1.0 |
| `C_draw` | 40 clk | 40 clk | 40 clk |
| `setup_clk` / `cull_clk` | 2 / 1 | 2 / 1 | 8 / 2 |
| bus (`bus_Bpc`) | PCI, about 100 MB/s effective: 0.4 B/clk | same | follows the card's straps (PCI 0.83 B/clk, AGP 2x about 4.4 B/clk) |

How the fill constants were fitted. All figures are 32-bit colour, 32-bit Z and one 32-bit texture: the
3DMark2001 SE fill test.

- **GeForce 256 DDR:**
  - Single texture: measured 252 Mpix/s [5]. 4.8 GB/s x 0.84 / 252 M = 16.0 B/pixel = 4 colour + 8 Z
    (kz = 1) + 4 texel (Kt = 1).
  - Multi-texture: 452 Mtex/s = 226 Mpix/s [5]. This sits near the loopback core cap (120 MHz x 4 / 2 = 240).
  - **Review 2026-11-29: the v1 model does not say core-bound here.** With kz = 1 and Kt = 1 a 2-texture pixel moves
    4 + 8 + 2 x 4 = 20 B, so M = 20 / 33.6 = 0.595 clk/px beats F = 0.5 clk/px: memory-bound at 4.032 GB/s / 20 B =
    202 Mpix/s = 403 Mtex/s, 11% under the measured 452 and outside C1's 10% band. No (kz, Kt) pair fits both GF256
    figures with kz <= 1 (solving gives Kt = 0.46, kz = 1.27). Either the second texel is cheaper (texture cache /
    shared texture: lower Kt for units after the first) or the fill test does not do the Z traffic we assume (see
    "what the fill test draws" below). S7 must settle it; do not ship v1 with this gap.
- **FX 5200:** the same fill test gives about 9 B/pixel effective on three different boards.
  - 128-bit 250/400: 596 Mpix/s [5]. Model: 6.4 x 0.84 / 9.0 = 597.
  - PCI 250/300: 471.7 [4]. Model: 4.8 x 0.84 / 9.0 = 448.
  - 64-bit 250/333: 254 [5]. Model: 2.66 x 0.84 / 9.0 = 248.
  - Multi-texture on the PCI board: 718.6 Mtex/s = 359 Mpix/s [4], 11.2 B/pixel, so the second texture adds 2.2 B.
  - Solving gives `Kt` = 0.55 and `kz` = 0.35.
  - **Review 2026-11-29: the PCI board's bus width is not in source [4]** (it gives only "250/150(300)", 6 ns
    memory). The 4.8 GB/s figure assumes 128-bit; many FX 5200 PCI boards are 64-bit (2.4 GB/s, which would need
    under 5 B/pixel and break the fit). The 128-bit reading is consistent with the other two boards, but it is an
    assumption.
  - **Review 2026-11-29: "Mtex/s = 2 x Mpix/s" is not safe for the FX.** Reviewers describe the 3DMark2001
    multi-texture test as 64 texture layers spread so that each pass carries as many layers as the card can apply
    in one pass. The GeForce 256 does 2 per pass; the FX exposes more (4 or 8 fixed-function stages), so its 718.6
    Mtex/s may be 180 or 90 Mpix-passes/s, not 359. With 4 per pass the v1 constants predict the core cap,
    1000 Mtex/s, 39% above the measurement. So `Kt` (and through it `kz`) is not determined by these numbers. S7
    must first read the caps the guest driver reports (MaxSimultaneousTextures) and mirror the test.
  - **What the fill test draws** (unknown, check in S7 before fitting): 64 full-screen layers; whether they are
    alpha-blended (adds a colour read per pixel), whether Z test/write are on, and the texture format and size.
    The C1 table rows below say "32-bit, Z on" as an assumption, not a fact from the sources.
- **Why the FX moves less than 12 B per pixel.** The FX has no colour or Z compression [1], so the most likely
  reason is that its early Z culling rejects hidden layers in the fill test. That is a guess.
  - `kz` is the least certain constant in the table.
  - Game calibration (C3) decides it.
  - The hw-museum FX multi-texture figures (297 / 279, lower than single-texture) are left out, unexplained.
    Swapped columns do not explain them (a 297 Mpix/s single-texture rate for the 128-bit board would be below the
    300 MT/s PCI board's 471.7). Note 297 x 2 = 594, about the single-texture figure, which would fit a Mpix/s
    column at 2 textures; the page's own unit labels are inconsistent.
- **The 64-bit FX profile** should come out at 0.45-0.52x the 128-bit board when GPU-bound. Measured Quake III
  ratios are 0.52 / 0.52 / 0.49 [8]. In the model the ratio is the bandwidth ratio, 8.94 / 21.5 = 0.42, plus the
  vertex work it shares. C2 checks this.
- **The 128-bit board is the default.** It matches our identity (device 0x0322, 128 MB) and the reference non-Ultra
  board. The 64-bit board is a profile only.

### 2.4 Non-draw methods

| Method | Cost (clk) |
|---|---|
| any state method | `P` (1 per word) |
| VP / FP program upload, texture-unit change | `P` + 20 (pipeline drain; starting value) |
| notify, fence, REF_CNT, QUERY_GET | `P` + 8 |
| clear | `C_draw + max(w*h/8, bytes / clearBpc)` |
| M2MF | `C_draw + max(vram_bytes / clearBpc, sys_bytes / bus_Bpc)`; reads and writes both count |
| blit (VRAM to VRAM) | `C_draw + 2*w*h*bpp / clearBpc` |
| solid rect / GDI fill | `C_draw + w*h*bpp / clearBpc` |
| SIFM (scaled) | `C_draw + max(dst px / 4, (src_bytes + dst_bytes) / Bpc)` |
| IFC / Index / SwzUpload | `P` (its data words are in the pushbuffer) + dst bytes / clearBpc |

### 2.5 Cost tables are versioned

- Constants live in an append-only list of cost tables: `GpuCostTable.V1`, `V2`, and so on. Once a table has been
  merged, it is never edited.
- The `GTIM` tail stores the table number. A state replays against the table it was saved with.
- New machines take the latest table.
- Tuning after the first merge means adding a table. Until the first merge (S9), v1 may change freely.

## 3. From cost to guest-visible busy time

All of this runs only when timing is on. Off keeps today's synchronous path unchanged, line for line.

**H1. No pusher inside MMIO stores.**
- With timing on, the `RunPusher()` calls at Fifo.cs:106 and NvGeForce.cs:377/384 set `_kick` instead.
- The PIO path (Fifo.cs:110) stays immediate, because PIO has no queue to defer. It still charges its cost, so later
  DMA work starts later.
  - **Review 2026-11-29: ordering hole.** With a deferred pusher, a PIO method can now run *before* DMA work that was
    queued earlier (on the same or another channel); on the real card both go through CACHE1 in order. A PIO write
    while any channel has GET != PUT must first drain (run `Advance`-style execution of the queued work at the
    current boundary time, charging its cost) or be queued behind it. The S3 agent logs whether the 45.23 / Win98
    driver uses PIO at all after init; if it does not, drain-then-execute is enough.
  - The RunPusher at NvGeForce.cs:377 (the ISR clearing CACHE_ERROR after a software method) also becomes a kick.

**H2. `Nv.Advance(nowNs)` at batch boundaries.**
- Called from `RunBatch` next to `Card?.Advance()` (PcMachine.cs:475-476), and from `IdleFor` (PcMachine.cs:517).
- What it does:

```
nowClk = nowNs * fMHz / 1000
if gpuClk < lastClk: gpuClk = lastClk        // idle GPU starts at the previous boundary, never earlier
while GET != PUT && !Stalled && gpuClk <= nowClk:
    execute one method (Method -> Graph -> Rankine/Celsius/2D, unchanged)
    gpuClk += cost(method)
lastClk = nowClk
busy = (GET != PUT) || gpuClk > nowClk
```

- A method is never split. A big draw runs at once and its cost pushes the next method later. Results therefore
  appear one draw early, which is harmless: work after the draw waits for the cost.
  - (Review 2026-11-29) "Early" is also visible outside the command stream: a vsync `Render` and CPU reads through
    BAR1 can see a big clear, blit or draw finished up to its own cost ahead of the real card (at most a few ms).
    Drivers that lock surfaces wait for idle first, so only front-buffer rendering and tearing look different.
    Accepted, listed as R15.
- The start time of an idle GPU is the previous boundary, not the exact PUT store: the CPU's `Cycle` is stale inside
  compiled blocks. This adds at most one batch (1024 instructions, about 1.2 µs on the P3 866) of latency, the same
  rule IRQ delivery already follows.

**H3. Charge after executing.** `cost(method)` is computed from the counts the method just produced
(section 1.1). The central point is Fifo.cs:147 (DMA) and Fifo.cs:110 (PIO).

**H4. Completions follow on their own.**
- The notifier (Graph.cs:47-56), M2MF notify (Graph.cs:98), NOTIFY awaken IRQ (Graph.cs:63-93), FENCE
  (Rankine.cs:58-64), QUERY_GET (Rankine.cs:65-74), REF_CNT (Fifo.cs:198) and the M2MF flip into PCRTC_START all
  happen when their method executes inside `Advance`. That is after the earlier work's busy time.
- D3D/DDraw and OpenGL "frames ahead" throttles start biting as on the real card.
- The 45.23 FX driver's flip (an M2MF copy into PCRTC_START through `SysWrite32` -> `Nv.MmioWrite`) is late too.
  Scanout shows the old frame until the GPU gets there.

**H5. Status registers come from the last boundary, never from `Clock`.**
- RUNOUT_STATUS 0x2400 (NvGeForce.cs:326) and CACHE1_STATUS 0x3214 (327) report empty only when GET == PUT.
- DMA_PUSH 0x3220 bit 8 (328) already follows GET/PUT.
- PGRAPH STATUS 0x400700 (337) reports busy while `busy`.
- USER DMA GET (+0x44) returns the stored GET, as it does today.
- **Review 2026-11-29: `busy` must be evaluated at read time**, as `(any channel GET != PUT) || gpuClk > lastClk`,
  not taken from a flag computed at the last boundary. All three values are deterministic mid-block (they only
  change at boundaries or at the guest's own MMIO stores). A flag set at the boundary would read idle right after a
  PUT store in the same batch, and a DDraw Lock right after a blit would then read VRAM before the blit ran.

**H6. HLT sleep is capped at the next GPU event.**
- In `RunBatchCpu` (PcMachine.cs:496-499), `sleepInstr` is capped so the CPU wakes at the boundary where
  `gpuClk <= nowClk` again, or where a pending notify will fire.
- An ISR that waits on the GPU therefore wakes on time. Without the cap it would lag up to `Batch*16`.

**H7. PTIMER with timing on.**
- Today PTIMER is frame x 1/70 s + 1 µs per read (NvGeForce.cs:217-218, 329-334).
- With timing on, it becomes `lastBoundaryNs` + 1 ns per read since that boundary. It stays monotonic and
  deterministic, and it does not read `Clock` mid-block.
- Notifier and query timestamps (`TimeNs(0)`) use the same source.
- **Review 2026-11-29, also in H7:**
  - Keep it monotonic: return `max(last returned + 1, lastBoundaryNs + reads)`. With 1024-instruction batches a
    poll loop cannot outrun the boundary today, but a faster CPU preset or a smaller `X86_BATCH` could.
  - The TIME_0/TIME_1 writes (NvGeForce.cs:360-366, they rebase `TimeBase` from `TimeNs(_timerReads)`) use the
    same source, or a driver that sets PTIMER gets a jump.
  - ALARM_0 (9420h -> PTIMER_INTR) is checked only in `TickFrame` today. With timing on, check it at every boundary
    in `Advance`, or the alarm interrupt lags PTIMER by up to a frame.
  - `_timerReads` is reset at each boundary instead of each frame. GTIM stores `lastBoundaryNs` so a host-side
    read between a load and the next boundary gives the same value.
- This keeps driver timeouts measured with PTIMER close to the GPU's real progress (risk R2).
- Off keeps today's PTIMER.

**H8. Optional (S10): FLIP_WAIT and semaphores.**
- Rankine.cs:49 FLIP methods and the channel semaphores at Fifo.cs:199 are dropped today.
- With timing on they would hold the pusher with `Stalled`-style logic until `Nv.TickFrame` (NvGeForce.cs:220)
  releases them at vblank.
- Do this only if a game is seen to need it, because it changes frame pacing a lot.

**H9 (review 2026-11-29). Channels: a scheduler is needed, and the decoder state must travel with the channel.**
- Today a PUT store to a channel that is not active calls `SwitchTo` at once (Fifo.cs:102-106), and `RunPusher`
  only ever runs the active channel. That is safe only because the synchronous pusher always leaves GET == PUT.
- With a deferred pusher, a PUT store on channel B while channel A still has queued work would switch A out with
  GET != PUT, and nothing would ever resume A until its own next PUT store. The Win98 drivers use several channels
  (DDraw, D3D, GL, the RM), so this would strand work or reorder it.
- With timing on:
  - a PUT store to an inactive channel only writes that channel's RAMFC PUT (no switch);
  - `Advance` runs the active channel until it is empty (or stalled), then switches to the next channel with
    RAMFC PUT != GET, in a fixed order (lowest chid after the current one, round robin). Optional later: a
    timeslice in GPU clocks, as PFIFO has; never a host-time slice;
  - a switch costs a fixed number of clocks (starting value 50) to save and load RAMFC.
- `SwitchTo` calls `ResetDecode()`. With `Advance` stopping between words, a switch can now happen in the middle of
  a method header's data count. The decoder state (`_dmaCount`, `_dmaMethod`, `_dmaSubc`, `_dmaNonInc`; DMA_STATE
  0x3228 on the real card) must be saved into that channel's RAMFC entry and restored, not reset. Simplest rule:
  switch only at a method-header boundary (`_dmaCount == 0`), which is also what a timeslice would do.
- `busy`, CACHE1 status and RUNOUT_STATUS look at every channel, not only the active one.
- Off keeps today's immediate switch, line for line.

**Why not run the pusher at PUT time with `Clock`?** A compiled block keeps `Cycle` in a local and stores it only on
exit (I386.Jit.cs:599-602), and the JIT is asynchronous (I386.Jit.cs:834-851). Reading `Clock` in an MMIO handler
would therefore break JIT parity (the rule at NvGeForce.cs:9 and Voodoo1.cs:144-147). Batch boundaries are exact in
every mode.

**Known dependency.** GPU timing depends on `X86_BATCH`, as IRQ delivery already does. A replay must use the same
batch size, which it already has to.

## 4. The switch

- **Name:** `GpuTiming` (machine property, `bool`). On by default for every new machine on an NV card (FX 5200 and
  GeForce 256). It has no effect on other cards.
- **Not in PcConfig.** The config must equal the machine's on load (PcMachine.cs:728-733), so a PcConfig field would
  make every old state refuse to load into a new machine.
- **Where it is set:**
  - the `PcMachine` constructor: a new optional parameter, default from `PcMachinePreset` (new optional field,
    default `true`);
  - `Nv.Reset` keeps it;
  - `LoadState` overwrites it from the NV blob;
  - the undo path (PcMachine.cs:665-671) restores it, because it travels in the blob.
- **State format.** Append-only `GTIM` tail, the last tail of the NV blob (`NvGeForce.Save/Load`,
  NvGeForce.cs:410-442):
  - NV10: after the FIFO, graph and Celsius data.
  - NV34: after `"NV34"` + Rankine + `"ATR1"`.
  - Contents: `"GTIM"`, int version 1, int cost table, int profile (0 = FX 128-bit, 1 = FX 64-bit, 2 = GF256 DDR),
    int scale_q8, long `gpuClk`, long `lastClk`, long `lastBoundaryNs` (H7), byte `_kick`, byte busy,
    int notify-pending. The per-channel decoder state (H9) lives in RAMFC, which is in VRAM and already saved.
  - It also carries the in-flight state that the synchronous path never needed to save: Rankine `_rPrim`,
    `_inline`, `_elems`, `_imm` (Rankine.Pipe.cs:14-17, 128), Celsius `_cVerts` / `_cCur` (Celsius.cs:761-770
    clears them today), `_notifyPend` (Graph.cs:60) and `_queryBase` (Rankine.cs:19).
  - Each part has its own length prefix, so later fields can be appended.
- **Off writes no tail.** Off states, goldens and frame hashes stay byte for byte what they are today. A missing tail
  means off.
- **Forward compatibility.** The tail goes inside the NV blob, not as a new top-level block, so builds from before
  this change skip it under their `Position < Length` checks. A new top-level block would hit "unknown block"
  (PcMachine.cs:755).
  - (Review 2026-11-29, checked in the code: the blob is its own MemoryStream, PcMachine.cs:621-627 / 214, so the
    length checks are per blob and the skip is real.)
  - Skipping is *loading*, not *replaying*: an old build that loads an on-state runs it with timing off, any queued
    work (GET != PUT) waits until the guest's next PUT store, and the in-flight BEGIN_END / Celsius vertices in the
    tail are lost. Say so in the desktop's load message; never promise exact replay of on-states in older builds.
  - The new loader looks for `"GTIM"` only after everything an older state can hold (the NV34 `"NV34"` read at
    NvGeForce.cs:436 consumes 4 bytes whatever they are, so GTIM must come after it, never instead of it).
- **Desktop.** A machine-settings checkbox, "Real GPU speed", on for new machines. Changing it means a cold boot, like
  changing the card. After a state load the checkbox shows the state's value: "off (from saved state)".

## 5. CLI and env knobs for tests

| Knob | Effect | Recorded in state |
|---|---|---|
| `--gputiming on\|off` (Workshop `X86BootCli`, desktop `PcSession`) | sets the switch for a cold boot; a loaded state overrides it | yes (tail or no tail) |
| `X86_NVTIMING=0\|1` | env override of the default, for scripts that cannot pass flags (gametest, fleet) | yes |
| `--gpuprofile fx128\|fx64\|gf256` | cost profile; must match the card (fx64 only on FX) | yes (profile) |
| `X86_NVTIMING_SCALE=<pct>` | calibration experiments: multiplies every cost (100 = real) | yes (scale_q8) |
| `X86_NVTIMING_TABLE=<n>` | forces an older cost table on a cold boot (A/B of tuning) | yes |
| `X86_NVTIMING_LOG=<path>` | per vsync: GPU busy clocks by kind (vertex, setup, fragment, memory, 2D, pusher), draws, frags, idle-wait polls of GET/status/PTIMER, frames-ahead depth | no (diagnostic only) |
| `--nvbench` (Workshop, new) | synthetic pushbuffers straight into `NvGeForce`, no guest; prints modelled Mpix/s, Mtex/s, Mtri/s | n/a |

## 6. Calibration test plan

All on the dev PC through heavylock (max 3 slots), or on the fleet for long runs. Never PEARL.

**C1. Microbench (`--nvbench`).** Against Table B.

| Test | FX 128-bit target | FX 64-bit | GF256 DDR | Source |
|---|---|---|---|---|
| fill, 32-bit, Z on, 1 tex | 596 Mpix/s | 254 | 252 | [5] |
| fill, multi-texture (as many layers per pass as the card's caps; see 2.3) | about 718 Mtex/s on the PCI board (bus width assumed 128-bit) | - | 452 Mtex/s | [4][5] |
| 16-bit colour + Z, 1 tex | below the 1000 core cap | - | close to the 480 core cap | [2] |
| polys, 1 light | 22-33 MTri/s | 27.4 | 8.8 | [4][5] |
| polys, 8 lights | 3.8-4.9 MTri/s | 3.7 | 1.8 | [4][5] |

- Within 10% of target. For FX polygons, anywhere in the measured range.
- The vertex-program lengths come from a capture of what the guest driver uploads for 1 and 8 lights (log VP
  lengths from a real D3D or GL run), not from guesses.

**C2. Ratio checks (independent of CPU).** In GPU-bound settings, check the ratios with `X86_NVTIMING_LOG`'s
GPU-only frame time (1 s / GPU busy per frame):
- FX 64 / FX 128 should be 0.45-0.52 [8].
- FX 128 / GF256 DDR should be about 2.4 at 1024x768 [8].

**C3. Game runs, Quake II timedemo (demo1).** First log where Quake II's pushbuffer and vertex data live (VRAM or
PCI memory) and its words per frame: if they are in PCI memory, R4's bus limit (about 2.5 M vertices/s) can make
640x480 bus-bound, and the "within 10% of off" expectation below does not hold. Run it on:
- `WIN98-P3-866 --video fx5200 --mem 256`;
- the same with `--gpuprofile fx64`;
- `--video geforce` with the P3 866 CPU.

Settings: 640x480x16 (default), 800x600x32 and 1024x768x32, timing on and off.

Expected:
- **Off:** unchanged, about 327 fps at 640x480.
- **640x480x16 on the FX:** within about 10% of off. The game is CPU-bound there; the GPU-only bound should be
  several hundred fps.
- **1024x768x32:** clearly below off on all three profiles, ordered FX128 > FX64 > GF256. The GPU-only fps should
  follow C2.
- **GF256 DDR at 1024x768x32:** should land near the Quake III GPU-bound period figures scaled for the lighter
  Quake II frame. No period Quake II number was found for either card, so C3 checks consistency only. The absolute
  numbers come from C4.

**C4. Absolute anchors (each needs the user's go-ahead).** Each needs a download and a separate licence approval
(see the licence rule in the user's notes). The agent stops at the licence screen.
- **Quake III Arena demo, demo001:**
  - FX 128-bit 1024x768: 185 fps; 800x600: 288 fps (modern CPU, GPU-bound) [8].
  - GF256 DDR 1024x768x32: 66.1 fps (PIII 500) [13]; 75.8 fps with the E5700 3.9 GHz [8] (the 76 figure is [8],
    not a PIII 550); 119.8 at 800x600 [8]. (Checked against the sources 2026-11-29; [8] gives no demo or colour
    depth in its text.)
  - On the P3 866, compare only the GPU-bound high-resolution figures. Accept ±15%.
- **3DMark2001 SE fill and polygon tests:** compare directly with C1 inside the guest [4][5].
- **UT2003 / UT2004 demo flyby:** FX PCI 250/300 gives 105.8 fps at 800x600 and 76.3 at 1024x768 (P4 2.4) [4].
  These are context only, because the CPUs differ.

**C5. Regression.**
- Frame hashes on `q2_demostart.bin` and the GF256 bench state with timing off must be identical to before.
- Timing on must give identical hashes with 1 vs N threads, with `X86_NVNORASTER=1` (same cost counts, same guest
  timeline), and between interpreter and JIT parity runs.
- A save mid-frame with a non-empty queue, then load, must replay the same frame hashes.
- An old state from main before S1 must load with timing off and replay its golden.

## 7. Expected effect on host raster work per vsync

- **Budget.** One 1/70 s vsync is 3.57 M GPU clocks on the FX (1.71 M on the GF256). That caps the frame at about
  8.5 M covered fragments of 32-bit + Z + 1 texture on the FX 128-bit (21.5 x 3.57 M / 9 B), or 14 M at the 4 px/clk
  core cap. On the GF256 DDR the cap is about 3.6 M (33.6 x 1.71 M / 16 B).
- **Quake II 640x480x16.** About 0.3 M pixels x 2-3 overdraw with lightmap multitexture is roughly 1 M fragments per
  frame, about 1 ms of FX time. The game stays CPU-bound, about 4.7 frames per vsync as today, and **host raster work
  barely changes**.
- **GPU-bound settings (1024x768x32, GF256, the 64-bit FX).** Frames per vsync drop to what the card can draw, for
  example from about 4.7 to about 1.5 on the GF256 at 1024x768x32. Host raster work per vsync falls by the same
  factor. The guest spends the rest waiting (HLT or polling).
- **Polling cost.** That wait costs host time too. A guest that polls GET or status in a tight loop takes the
  `JRdSlow` MMIO slow path on every read. `X86_NVTIMING_LOG` counts those polls. If one vsync of polling costs more
  host time than the raster work it replaced, see R3.
- **The point of the switch is correctness, not speed.** It is not a speedup lever for the 10% Quake II goal. The
  speed plan's P1-P3 steps still own that.

## 8. Risks

| # | Risk | Mitigation |
|---|---|---|
| R1 | Guest driver waits time out (the 30 s D3D/DDraw event wait; RM waits) | Queues are bounded (pushbuffer size), so the worst-case drain is milliseconds of guest time. Log every wait longer than 1 vsync. |
| R2 | PTIMER-based driver timeouts fire early: today's +1 µs per read runs about 20x faster than guest time in a poll loop | H7: PTIMER from the boundary ns + 1 ns per read, with timing on only. |
| R3 | Busy-wait games and drivers burn host time on MMIO polls while the GPU is busy | Measure first (poll counts in the log). If it matters: a deterministic poll fast-forward, where a read of GET or status while busy advances `_idle` to the GPU's next event. It must give the same result in the interpreter and the JIT (parity trap): decide per MMIO read, never per block. This is a separate step after S9. |
| R4 | The PCI bus rate makes immediate-mode games (Quake II pushes about 8-10 words per vertex) bus-bound: about 2.5 M vertices/s | It is real PCI behaviour, and the card's straps say PCI. Check against the PCI-board numbers [4]. If the user prefers the common AGP board, add an AGP strap and profile (a decision for the user, not a silent switch). |
| R5 | Constants are wrong (`kz` most of all) | C1-C4, versioned tables, `X86_NVTIMING_SCALE` for experiments. |
| R6 | In-flight state that the synchronous path never saved breaks mid-frame saves | The GTIM tail carries it (S2). Mid-queue save/load replay test (C5). |
| R7 | Cold-boot goldens and tests change once the default is on (for example X86VideoCli.cs:99) | They pass `--gputiming off` explicitly, or are re-pinned in S9 with the reason. |
| R8 | Deferred flips show a stale frame one vsync longer | That is real-card behaviour. Check the gametest shots after S9. |
| R9 | Interaction with the P2 threaded raster: costs must be charged before the worker threads finish | Costs come from setup counts at submit time (1.1), never from raster results. The P2 join points are unchanged. |
| R10 | A game that only worked because the GPU was instant (a race in the game or driver) | Toggle off per machine. Log it as a finding for the user. |
| R11 (review) | Multi-channel work stranded or reordered by the immediate `SwitchTo` on a PUT store (H9) | H9 scheduler + decoder state in RAMFC; S3 test with two channels queued at once (DDraw blit + D3D draw). |
| R12 (review) | Driver paths the synchronous model never exercised now run: pushbuffer ring wrap (jump back, wait for GET to pass), "FIFO full" waits, GET/REF reads of inactive channels from RAMFC | S3 runs a pushbuffer-filling stress (many draws per frame at 1024x768x32 on the GF256 profile) and logs every wrap and wait. |
| R13 (review) | Cold-boot runs are not states: gametest, fleet jobs and input-script replays take the switch from the preset or `X86_NVTIMING`, so the same script gives different results on boxes with different env, and results from before and after S9 are not comparable | Every cold-boot result record (gametest JSON, fleet job, golden manifest) writes GpuTiming, profile, table and scale; the battery refuses a golden whose record lacks them. |
| R14 (review) | No post-transform vertex cache: indexed meshes cost every index, the real cards reuse recent vertices | Fine for Quake II (immediate mode). If C1's polygon test or D3D games are indexed, add a small FIFO vertex cache model (exact, index-driven) as a v2 table item. |
| R15 (review) | Methods run whole at their start time, so scanout and BAR1 reads can see a big method's result early (H2) | Accepted; only front-buffer rendering shows it. |
| R16 (review) | v1 fill constants do not fit their own sources (GF256 multi-texture 11% low; FX multi-texture textures-per-pass unknown, see 2.3) | S7 first reproduces the 3DMark2001 test structure (layers per pass from the guest driver's caps, blend and Z state as the test sets them), then refits; C4's in-guest 3DMark2001 run is the real check. |

## 9. Implementation steps (one agent, in order)

Each step merges when its checks pass (merge guard, desktop exe rebuilt, dashboard updated). No push until the user
says. Start only after the P1 raster steps that touch Pipe.cs, Graph.cs and Celsius.cs have merged; rebase on them.

| Step | Work | Checks | Size |
|---|---|---|---|
| S1 | Switch plumbing: `GpuTiming` property, preset field, ctor parameter, `--gputiming`, `X86_NVTIMING`; empty `GTIM` tail (version, table, profile, scale). Default still OFF in this step. | Off: all goldens and hashes byte-identical; an old state loads off; on/off round trip through save/load and undo. | S |
| S2 | Save the in-flight state (Rankine BEGIN_END, Celsius verts, `_notifyPend`, `_queryBase`) in the GTIM tail only. | Mid-BEGIN_END save/load with timing on replays identical hashes. | S |
| S3 | Deferred pusher: `_kick`, `Nv.Advance` in `RunBatch` / `IdleFor`, H5 status registers (live `busy`), H9 channel scheduler + decoder state in RAMFC, PIO drain (H1), cost = P only. | Games boot and run Q2 with timing on; two channels queued at once; ring-wrap stress (R12); JIT parity; battery. | M |
| S4 | Exact cost counts: covered fragments from setup spans, vertex/tri counts, VP/FP lengths, bytes per method, for Rankine, Celsius and 2D. | Unit test: counts identical for 1 vs N threads, `X86_NVNORASTER`, exact vs near-exact. | M |
| S5 | `GpuCostTable.V1` for the three profiles, `--gpuprofile`, charging at Fifo.cs:147/110, system-memory fetch term (section 1), HLT cap (H6). | Q2 runs on all profiles; `X86_NVTIMING_LOG` works and shows where Q2's pushbuffer and vertices live. | M |
| S6 | PTIMER and timestamps from the boundary ns with timing on (H7: monotonic clamp, TIME writes, ALARM at boundaries). | Off unchanged; on: Win98 boot, DDraw, D3D and GL smoke tests. | S |
| S7 | `--nvbench` microbench + VP-length capture; tune v1 to C1. | C1 within 10%. | M |
| S8 | Game calibration C2/C3 on the fleet (gametest + bench kit), tune v1. Ask the user about C4 downloads, one question at a time. | C2 ratios, C3 orderings. | M |
| S9 | Default ON for new machines (presets, desktop, gametest); re-pin or explicitly turn off cold-boot goldens; cold-boot result records carry the switch (R13); battery covers on and off. Freeze v1. | Full battery, desktop exe rebuilt, the report lists every re-pinned golden. | S |
| S10 (optional) | FLIP_WAIT / semaphores (H8), poll fast-forward (R3), AGP profile (R4), each only if measurements or the user ask for it. | Per item. | M each |

## Sources

1. https://en.wikipedia.org/wiki/GeForce_FX_series
2. https://en.wikipedia.org/wiki/GeForce_256
3. https://vintage3d.org/dbc.php ; https://www.computerbase.de/2022-04/nvidia-geforce-fx-5200-grafikkarte/ (64-bit board clocks)
4. https://forums.anandtech.com/threads/benching-the-mx440-pci-the-9100-pci-the-fx-5200-pci-updated-w-new-drivers-and-oced-results.1043810/post-7434890 (FX 5200 PCI 250/300, P4 2.4)
5. https://hw-museum.cz/article/12/the-ultimate-gpu-benchmark--2000---2002-/5 (3DMark2001 SE fill and polygons; E5700 3.9 GHz)
6. https://hw-museum.cz/article/12/the-ultimate-gpu-benchmark--2000---2002-/6 (3DMark03)
7. https://forum.beyond3d.com/threads/what-is-the-chance-that-the-nv36-has-improvments.6814/page-2 (NV34 PS1.4/2.0 fill, from a search snippet)
8. https://hw-museum.cz/article/12/the-ultimate-gpu-benchmark--2000---2002-/17 (Quake III, GPU-bound)
9. https://pcstats.com/articles/1381/7.html (Albatron FX 5200P, Quake III)
10. https://guru3d.com/review/albatron-geforce-fx-5200-amp-5600-turbo/page-15 (from a search snippet)
11. https://hexus.net/tech/reviews/graphics/631-gainward-fx-5200-powerpack-pro660-tvdvi-pci/?page=3 (FX 5200 PCI, Quake III 1024x768x32 78.3)
12. https://overclockers.ru/hardnews/amp/11188/Testirovanie_GeForce_FX_5200_v_igre_Quake_III
13. https://www.hardware.fr/articles/20-3/performances-quake-iii.html (GF256 DDR, PIII 500)
14. https://www.tomshardware.com/reviews/full-review-nvidia,134-13.html (second-hand figure)
15. https://dosdays.co.uk/topics/retro_review_nvidia_geforce256_pt3.php (GF256 3DMark99/2000, UT)
16. http://www.dansdata.com/ltgf2.htm (Quake II crusher, GF256 vs GF2 GTS; from a search snippet)
17. https://hw-museum.cz/article/12/the-ultimate-gpu-benchmark--2000---2002-/26 (relative performance)
18. https://www.tomshardware.com/reviews/xabre-rattling,496-15.html ; https://www.tomshardware.com/reviews/attack-blind-spot,482-24.html (3DMark2001 multi-texture fill: 64 layers, as many per pass as the card can; seen only as search summaries 2026-11-29)

The research could not reach archive.org, the AnandTech articles, the Tom's Hardware charts or Vogons from the
tools, and found no period Quake II timedemo figure for either card. A real-card Quake II timedemo would be the best
anchor of all.
