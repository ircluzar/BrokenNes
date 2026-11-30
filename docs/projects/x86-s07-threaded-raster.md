# x86 s07: threaded, deferred raster (design + sync-point audit)

Step s07 of docs/projects/x86-3d-speed-plan.md, phase P2. Written 2026-11-29 as a read-only audit of main at 1a5d9255,
for the builder of branch x86-s07-mt. Code is in Windows/NesEmulator/x86/NvGeForce*.cs unless another file is named.

User decisions this follows: drawing threads "Auto, capped" (4 on the dev PC, 2 on a fleet i3). Results must be bit-exact
between 1 and N threads and identical to main. Pure portable .NET: no native x64, no host-GPU drawing. Each step merges when
its checks pass, and nothing is pushed. The s11 GPU timing (docs/projects/x86-gpu-timing.md) is not built here, but nothing in
this design may block its deferred pusher / `Nv.Advance`.

## 0. Shape in one paragraph

The emulation thread (the producer) keeps doing everything it does today up to and including triangle setup: the pusher,
methods, vertex fetch, VP / fixed function, clipping, culling, bounding boxes, `RtSnap` / `RcSnap` / `CbSnap` / `LoadFp`, the
texture DMA resolve, and the triangle counters. Instead of running the pixel loops, it appends the draw to a **raster batch** and
goes on running the guest. N dedicated worker threads run the pixel loops of every batch **in submission order**. Each worker
owns a fixed set of screen-row bands of the target surface. A pixel's colour, zeta and stencil bytes therefore only ever see
one thread, and that thread applies the triangles in the serial order. Anything on the producer that reads or writes VRAM
first calls a range check (`VramSync`), and that waits only for the in-flight batches that touch those bytes. Draws that cannot
be proved independent run exactly as today, on the producer, after a full join. `X86_NVTHREADS=1` never starts a worker and is
the current synchronous path.

## 1. Sync-point audit

Legend:
- **J** = full join: wait until every queued batch has retired.
- **R(r/w, range)** = `VramSync`: wait only for the newest in-flight batch whose footprint overlaps the range.
  - A producer **read** conflicts with batch **writes**.
  - A producer **write** conflicts with batch **writes and reads**.
- **S** = the draw runs synchronously on the producer after J (today's code, unchanged).
- **safe** = no wait needed, with the reason given.

What a worker touches: VRAM bytes inside its batch's footprint only. That is colour and zeta / stencil writes inside the target
footprint, plus texel and palette reads inside the texture footprints. Workers never touch PRAMIN, system memory, BAR0
registers, `_reg`, G(), PTIMER, IRQs or logs (section 2.6 enforces this). So the audit is about the producer meeting VRAM, and
about guest-visible values that the raster produces.

### 1.1 PGRAPH methods (producer, inside `Graph()` / `Rankine()` / `Celsius()`)

| Point | Where | Decision | Why |
|---|---|---|---|
| QUERY_GET 0x1800, occlusion (data>>24 == 1) | Rankine.cs:65 | **pixel ledger + J up to the current sequence**, then the DMA write as R(w) | `RankinePixels - _queryBase` is guest-visible. The pixel count of every batch up to the current one must be final. |
| QUERY_GET, other report types | Rankine.cs:65 | R(w) on the 16-byte report if it lands in VRAM; safe if it lands in system memory | Only the timestamp (`TimeNs`, producer-side) and constant zeroes are written. |
| Query reset 0x17c8 | Rankine.cs:75 | **no join**: record a ledger mark (`_queryMarkSeq = nextSeq`) | Today it reads `RankinePixels`. In the threaded path the base is "the pixels of the batches before the mark" (section 2.7). |
| FENCE_VALUE 0x1d70 | Rankine.cs:58 | R(w) if DMA_FENCE is in VRAM; safe if it is in system memory | The guest learns "done" from the fence. Anything it then does to rendered or read memory goes through BAR1 or 2D methods, and those are synced (1.2, 1.3). Vertices and indices were already consumed at submit. |
| NOTIFY 0x104, `WriteNotify`, `RaiseNotify` | Graph.cs:103-126, :137 | R(w) on the 16 bytes if the notifier is in VRAM; otherwise safe | Same argument as the fence. The IRQ and `_reg` writes are producer state only. |
| M2MF notify (class 0x39, `WriteNotify(…,1)`) | Graph.cs:154 | as NOTIFY | |
| REF_CNT method 0x50 | Fifo.cs:220 | safe | A register. The raster never reads or writes it. |
| Semaphores (NV34 channel methods < 0x100) | Fifo.cs:221 | safe today, because they are only logged. **Rule for later:** a semaphore acquire or release whose memory is in VRAM is R(r) / R(w). | |
| FLIP_WAIT 0x130 experiment (X86_NVFLIPINTR) | Rankine.cs:49 | safe | Only `_reg` and IRQ. |
| `RankineClear` (0x1d94, 0x1438) | Rankine.cs:94-151 | **queued clear batch**, using the same footprint and band rules as a draw. If that is not possible: S (J, then today's loop). | It is a per-(x, y) fill of the target, so band ownership applies directly. Doing a clear on the producer while draws to the same target are in flight would reorder writes. |
| VP uploads, VP constants, viewport (c118 / c119) | Rankine.cs:31-46, :78-79 | safe | The vertex side runs at submit on the producer. Workers get the screen-space vertices. |
| `LoadFp` at BEGIN (0x1808 != 0) | Pipe.cs:572 | R(r) on the program words if the FP is in VRAM (render-to-program is not plausible, but the check is cheap). The batch gets its **own copy** of `_fp`, `_rs.FpConst`, `_fpFinMask`, `_fpPacks`, `_fpFetchOnly`, `_passTc` and the compiled `FpJit`. | `_rs.FpByLen[n]` and `FpConst` are overwritten by the next LoadFp of the same length. |
| Vertex fetch (VB in VRAM, `DmaReadU32`), index batch 0x1824 (`DmaRead32Any`), inline 0x1818 | Pipe.cs:159-208, :49 | R(r) on each read range (one per array per draw, not per word) | Render-to-vertex-buffer is the only hazard. It is rare, but the check is one interval compare. |
| 2D engine: `Gdi`, `SolidRect`, `Blit`, `Ifc`, `Index`, `Sifm`, `SwzUpload` (texture uploads), `M2mf` (with VRAM src or dst) | Graph.cs:154-163, :262-580 | **phase A:** J at the top of the 2D dispatch when anything is in flight. **phase B:** R(r, source) and R(w, destination) per operation, using the surface base + pitch × rows (blit, IFC, GDI), the swizzled level bytes (SwzUpload), or `oin + lines*pin` / `oout + lines*pout` (M2MF). | 2D reads and writes VRAM through `Px` / `Put` / `_v.Ram` / `DmaWrite8`. Texture uploads into a texture that an in-flight draw reads must wait for that draw. Uploads into other memory must not wait (Q2 lightmaps). |
| `DmaRead32` / `DmaWrite32` / `DmaRead8` / `DmaWrite8` into VRAM (any producer use) | Fifo.cs:83-84, Graph.cs:327-336 | R(r) / R(w) inside the VRAM branch | A single choke point for every producer DMA access to VRAM. |
| `Vram32` / `VramW32` | Fifo.cs:55-56 | R(r) / R(w) | The same choke point, also used by the pusher for push buffers in VRAM. |
| `Ramin32` / `RaminW32`, RAMHT / RAMFC / DMA objects, `SwitchTo` | Fifo.cs:53-54, :125 | producer reads: safe. Producer writes: R(w). | Workers never write PRAMIN (draws whose writes can reach PRAMIN are S, see `WritesReachRamin`), so producer reads see final data. Writes only conflict if a texture footprint overlaps the top 1 MB, so the check almost never waits. |

### 1.2 CPU accesses (guest code through the PCI bus; all on the producer thread)

Every guest load or store to the card goes through `PcMachine.Mmio()` → `IPciMmio` (PcMachine.cs:200-216). The chunked
fast path at PcMachine.cs:190 falls back to element-wise accesses on MMIO windows. So the only ways in are these:

| Point | Where | Decision | Why |
|---|---|---|---|
| BAR1 aperture read (LFB, surface Lock, D3D readback, screenshots) | NvGeForce.cs:401 `Bar1.MmioRead` | R(r, [o, o+size)) | The core hazard: the guest reads rendered pixels. |
| BAR1 aperture write (LFB texture / vertex / surface writes, DirectDraw blits by the CPU) | NvGeForce.cs:408 | R(w, [o, o+size)) | It must land after earlier raster writes to those bytes and must not change texels that an in-flight draw still reads. |
| BAR0 PRAMIN window 0x700000-0x7FFFFF (`Read8`, `Write8`, `MmioRead` / `MmioWrite` fast paths) | NvGeForce.cs:259-296, :310-317 | reads safe, writes R(w) | Same as `RaminW32`. |
| BAR0 registers (PMC, PFIFO, PGRAPH STATUS 0x400700, PTIMER, PCRTC, USER PUT/GET/REF) | NvGeForce.cs:326-394, Fifo.cs:94-121 | safe, **with an invariant:** no register may ever reflect worker progress | STATUS stays "idle", and DMA_PUSH, GET and PUT come from the synchronous pusher. Guest timing must not depend on the host thread count (determinism). s11 adds a modelled `busy` from cost counts, never from workers. |
| PUT write → `RunPusher` | Fifo.cs:108-121, :140 | safe | Runs methods synchronously and submits batches. s11 moves it to `Nv.Advance` at batch boundaries, which is still the producer thread, so the rules in this table do not change. |
| A0000 banked window (enhanced mode, CR1D bank) | NvGeForce.cs:192-213 `MemWrite` / `MemRead`, called from Vga.cs:182 / :253 | R(w) / R(r) on the byte | Rare in 3D, and a cheap "nothing in flight" branch keeps it free. |
| Plain VGA planar / text writes to `Vga.Ram` | Vga.cs:182-200, :318 | J when anything is in flight (one `Nv?.InFlight` branch) | VGA modes and 3D batches never overlap in practice. A mode switch already joins (1.4). |
| System memory (AGP / PCI textures, vertex and push buffers in `Cpu.Mem`) | PcMachine.cs:144-161 `SysRead32` / `SysWrite32` | safe **because workers never read system memory**. A texture unit that is not `Fast` (system memory, paged DMA object, or BAR-backed) makes the draw S. | The JIT writes `Cpu.Mem` with no hook, so system memory cannot be range-checked. Vertices and indices from system memory are read at submit, which is the serial moment. |
| DMA object pointing at the card's own BARs (`SysRead32` → `Nv.MmioRead`: PTIMER reads advance `_timerReads`) | PcMachine.cs:146-149 | S, and workers never call `SysRead32` | A side-effecting read. It must happen at the serial moment, on the producer. |

### 1.3 Scanout, frame hash, frame shots

| Point | Where | Decision | Why |
|---|---|---|---|
| `NvGeForce.Render()` (scanout, once per frame from `RunFrame`) | NvGeForce.cs:130, PcMachine.cs:447-449, Vga.cs:401-404 | R(r, [StartByte, StartByte + h*stride)) plus R(r) on the 2 KB cursor image (Reg 0x60080C) | The front buffer is read. Draws into the back buffer keep running across the frame boundary, and that is the main gain at frame ends. The picture is still bit-identical, because only bytes nobody writes in flight are read. |
| Frame hash, `--framelog`, `--frameshots`, x86bench, PcSession `_frame` copy | PcSession.cs:492, Workshop flags | safe | They read `Vga.Frame` (the picture), and `Render` made that exact. |
| PCRTC START change (flip by M2MF into BAR0 0x600800, or a CPU write) | NvGeForce.cs:369, PcMachine.cs:146 | safe | A register. The next `Render` syncs on the new range. The M2MF source read is R(r) (1.1). |
| `X86_NVDRAWTRACE` probe read, the `pcrtc start` OpLog line | Pipe.cs:550, NvGeForce.cs:369 | S (diagnostics force the synchronous mode, 1.6) | |

### 1.4 Video mode changes, reset

| Point | Where | Decision |
|---|---|---|
| Int10 mode set (`LeaveEnhanced`, clears of `Vga.Ram`) | PcMachine.Video.cs:29-35, :422 | J |
| Mode set that keeps memory (`v.Ram.Clone()` … `Array.Copy` back) | PcMachine.Video.cs:433, :478 | J |
| VBE / NV VBE mode set clear | PcMachine.Nv.cs:175, PcMachine.Vbe.cs:294 | J |
| Font loads into plane 2, BIOS text writes (`TxtW`) | PcMachine.Video.cs:81-135, :392, :410-411 | J (a cheap branch when idle) |
| CRTC / CR28 / pitch / DAC writes | NvGeForce.cs:106-125 | safe (scanout only, synced at `Render`) |
| `NvGeForce.Reset()` | NvGeForce.cs:69 | J, then drop the per-context caches |
| Machine reset, power cycle | PcMachine | J (through `Nv.Reset`) |

### 1.5 Save states

| Point | Where | Decision | Why |
|---|---|---|---|
| `PcMachine.SaveState(stream, undo)` (normal, undo snapshots, BeginSaveState, the `--x86session` state check) | PcMachine.cs:640, PcSession.cs:593-619 | **J at the top**, before `Vga.Save` writes `Ram` | The state holds VRAM. The queue is empty afterwards, so no raster queue is ever saved and the **state format is unchanged**. |
| `LoadStateCore` | PcMachine.cs:699-716 | **J at the top** (workers may still be writing `Vga.Ram`). After `Nv.Load`: drop `RtValid`, the RC / CB snapshots and the batch pool. Keep the JIT caches, which are keyed by content. | Load writes `Vga.Ram` in place (Vga.cs:622). |
| `Nv.Save` / `Nv.Load` | NvGeForce.cs:418-450 | covered by the joins above | `RankinePixels` and `_queryBase` are not in the state today. Do not add them in s07. |

### 1.6 Diagnostics and test modes

| Knob | Decision | Why |
|---|---|---|
| X86_NVLOG (sets `OpLog`, `MethodLog`, `Log`) | the whole run is synchronous (threads = 1) | `OpLog` is called inside the pixel loops (`_pixDiag`, `PkDiag`, `RcnDiag`, the Celsius `tri` lines) and in `RunFp` (interpreter when `OpLog != null`). The log order must match main. |
| X86_NVDRAWTRACE, X86_NVTEXDUMP, X86_NVPROGDUMP with log | synchronous | These read VRAM on the producer, write files, and use per-draw `_dc` counters. |
| X86_NVFPDIFF (`ShaderJitDiff`) | allowed threaded. The diff copies are per context. A throw on a worker is captured and rethrown at the next join (section 2.9). | It tests the compiled shaders under threads too. |
| X86_NVFPINTERP | allowed threaded (the interpreter scratch is per context) | |
| X86_NVNORASTER | no batches at all (`RankineFlush` returns early, Pipe.cs:474) | |
| X86_TIMEPROBE, AllocProbe | allowed. Add a raster-wait tick counter (producer time spent in J / R). | That is the number that tells whether threading pays. |
| `FifoDump`, `FindDma` | safe (registers and PRAMIN) | |

## 2. Deferral design

### 2.1 Where the work splits

The producer keeps `RankineFlush` (Pipe.cs:471) and the Celsius `DrawPrim` (Celsius.cs:265) up to the triangle setup. The
current `RTriIn` (Pipe.cs:1022) and Celsius `Tri` (Celsius.cs:512) split in two:

1. **setup, producer:**
   - area / NaN reject;
   - the `RtSnap` check;
   - cull;
   - `RankineTris++` / `Triangles3D++`;
   - the target and scissor clip;
   - the bounding box and its 4 M-pixel reject;
   - the stencil face choice;
   - `WritesReachRamin`;
   - `finMask`.

   The Celsius `Tri` reads ~40 G() values per triangle. They go into a per-draw `CtState` snapshot, which is the Celsius twin
   of `RtState`.
2. **pixels, worker:** the `y`/`x` loops exactly as they are now, with `y` limited to the worker's rows of the bbox.

`RTri` / `RTriClip` / `RPoint` / `RLine` (clipping, point sprites, lines) stay on the producer. They emit setup records.

### 2.2 What a batch captures

A batch is one draw or one clear (a later tuning can pack several small draws into one batch with a pixel-estimate threshold).
It is immutable once published, and it is pooled and recycled when it retires, so a steady state allocates nothing.

- `seq` (monotonic long) and kind (Rankine draw, Celsius draw, clear, barrier).
- `DrawState` (shared by every triangle of the draw):
  - Rankine: a copy of `RtState`, `StF[8]` / `StB[8]`, `Tex[16]` with `Fast` / `Addr` / `PalFast` / `PalAddr` resolved, and `_rcube[16]`.
  - The FP: a copy of the `FpInsn[]`, of `FpConst`, `_fpFinMask`, `_fpPacks`, `_fpFetchOnly` / `PkMode2`, `_passTc[4]`, and the `FpJit` reference.
  - RC: the `RcSnap` fields (`_rcsEn`, C0 / C1, fog, `InA` / `InC` / `OutA` / `OutC`, K0 / K1, F0 / F1), a copy of `_rcsK`, and the
    compiled `RcFn` / `RcFpFn` references.
  - Celsius: `CtState`, `Tex t0 / t1`, the `CbSnap` fields, `_cbsK`, and the compiled `_cbsFn`.
  - **Rule:** take `RcSnap` / `CbSnap` at submit when `_gVer` moved. Workers never look at `_gVer` or G(). Today `RunRc` (Pipe.cs:1214)
    and `Combine` (Celsius.cs:694, :788) re-snapshot lazily per pixel, and that would be a data race with `GSet`.
- Triangle records: 3 vertices plus the setup results (bbox, area, `inv`, face, stencil block index).
  - Rankine vertices are `RVert` (X, Y, Z, Iw, Var[64]). They are copied from a per-batch vertex arena, because `_rs.Vs` and
    `ClipPool` are reused by the next flush.
  - Copy only the `finMask` slots plus X/Y/Z/Iw to save bandwidth. Copying all 64 keeps the code simpler and is fine to start.
  - Celsius `CVert` is a struct, so it is copied by value.
- The footprint (section 2.4): colour range, zeta range, up to 16 texture ranges and palette ranges, and the flags `Solo` and
  `BarrierBefore`.
- A per-worker pixel count slot (section 2.7) and a per-worker exception slot.

Compiled delegates are stateless and shared. The `JitCache` stays behind `JitLock` and `_jitFront` stays producer-only.
**Workers never call `JitGet`**: compiles happen at submit, on the producer, as now.

### 2.3 Raster contexts (the refactor that makes this possible)

The pixel code lives in instance methods of `NvGeForce`, and they use instance scratch. Move it into a
`sealed class NvRaster`. There is one per worker plus one for the producer's synchronous path. It holds:

- every per-context array named in the RasterScratch.cs / ShaderJit.cs headers: `_fin`, `_fr`, `_fh`, `_fs`, `_fcc`, `_pk`,
  `_pkReg`, `_pkSet`, `_fres`, `_fpv`, `_rcRegA/B`, `_cbRegA/B`, `_cbuf`, `_jt`, `_jpa`, the diff copies `_rcRegD`, `_cbRegD`,
  `_rcDiffO`, `_cbOut`;
- the per-pixel flags `_fpHalfOut` and `_fpPacks`;
- the methods `RunFp` / `RunFpRef` / `FpSrc` / `RunRc` / `RcStagesRef` / `CbStagesRef` / `Combine` / `RTex` / `Texel` /
  `TexRead` / `PalRead` / `DxtTexel` / `SampleLevel` / `SampleLod` / `Blend` / `StencilOp` / `WriteStencil` / `Cmp` / `LerpAll`
  and `JTex` / `JBump` / `JPack`;
- read-only references: `byte[] Ram` (= `Vga.Ram`, which is `readonly`, so it is never reallocated), `VramMask`, `VramBytes`,
  and the static swizzle tables.

The delegate types `FpFn(NvGeForce self, …)` change to `FpFn(NvRaster self, …)`, and `MiJTex` / `MiJBump` / `MiJPack` / `FiJt`
point at `NvRaster`. Cache keys do not change.

`NvRaster` has **no** `SysRead32`, no `OpLog`, no `G()` and no `DmaAddr`. A non-`Fast` path asserts, and there is a debug
check, because those draws are S.

In mode 1 the producer's own `NvRaster` runs the same method bodies inline. So "1 thread == main" holds by construction, and
"N == 1" depends only on the ownership argument below.

### 2.4 Why VRAM writes stay bit-identical

**Band ownership.** A worker `w` of N owns the target rows `y` with `(y >> BandShift) % N == w` (interleaved bands of 16 rows by
default, which balances an uneven 3D scene). The partition depends only on `y`. Every worker walks every batch in `seq` order
and, inside a batch, every triangle in emission order. For its own rows it runs the unchanged pixel body.

**Claim:** each VRAM byte that the raster writes is written by one thread only, in the same sequence of read-modify-writes as
the serial run. Every pixel result then equals serial. The pixel body is a pure function of the following inputs:

- the vertex data and the draw state (immutable);
- `px` and `py`. Barycentrics are recomputed per pixel (Pipe.cs:1086-1088, Celsius `Persp` at px+1 / py+1 for the LOD), so
  no value is carried along a row;
- that pixel's own previous colour / z / stencil bytes;
- texels.

The claim needs these conditions, all checked at submit. If one fails, the fallback is given.

1. **No intra-target aliasing:**
   - `pitch >= (x1+1) * bpp` for colour and for zeta;
   - no `& VramMask` wrap, meaning the highest byte of the footprint is <= `VramBytes - 4`;
   - the colour footprint and the zeta footprint are disjoint.

   Fallback: S.
2. **No cross-batch aliasing:** a batch whose colour or zeta footprint overlaps the footprint of an in-flight batch **with a
   different layout** gets `BarrierBefore`. A different layout means a different (base, pitch, bpp) tuple: render-to-texture
   into a sub-rectangle, or a target moved by a row offset. With a barrier, every worker finishes every earlier batch before
   any worker starts this one. Same-layout batches (the normal case: every draw of a frame into one back buffer and one z
   buffer) need no barrier.
3. **Reads vs writes (render-to-texture, feedback):**
   - The texture and palette footprints of batch J overlap the writes of an earlier in-flight batch: `BarrierBefore`.
   - They overlap J's **own** colour or zeta footprint (a feedback draw that samples its target): `Solo`. That means a
     barrier, then worker 0 runs all rows in serial order, then a barrier. This is exact because it is the serial schedule.
   - Texture footprint = `Addr` up to `Addr` + the size of all levels (`LevelBytes` chain; × 6 faces with `CubeAlign` for
     cubes; `Pitch × H` for rect). An over-estimate is always correct and only costs a barrier.
4. **PRAMIN-reaching writes** (`WritesReachRamin` on the draw's union bbox) and any non-`Fast` texture or palette that the
   draw uses: S. This is today's code path after a J. It also keeps the `_rs.RtValid = false` re-snapshot behaviour exactly.
5. **Stale per-context state:** see risk R1. Programs that read FP registers before writing them are `Solo`.

Blending, alpha test, colour masks (`Keep`), z test and write, stencil test and ops, and Z16 / Z24S8 are all read-modify-writes
of the pixel's own bytes, so ownership covers them. Two workers write neighbouring bytes of different pixels (16 bpp,
unaligned 32 bpp); x64 byte and word stores do not touch neighbouring bytes, so that is fine.

The clear batch uses the same ownership (rows `y0 … y0+h` of the clear rect). The clear's own `& VramMask` wrap becomes
condition 1, with S as the fallback.

**Ordering between the producer and workers** is the `VramSync` rule from section 1, which goes by the newest overlapping
batch:
- a producer write waits for every batch up to the newest batch that reads or writes those bytes;
- a producer read waits for every batch up to the newest batch that writes them.

Batches retire in order, so `min(done[w]) >= seq` is the wait condition. Later non-overlapping batches keep running. That is
exact: no byte the producer touches is touched by a batch running concurrently with it.

### 2.5 In-flight bookkeeping

- A ring of up to 64 published batches. When it is full, the producer waits for the oldest one (back-pressure bounds both
  memory and latency, and it is deterministic in its result).
- `VramSync(lo, hi, write)`:
  1. return if nothing is in flight (`_tail == min done`, one volatile read);
  2. reject if `[lo, hi)` misses the cached union `[minLo, maxHi)` of all in-flight ranges;
  3. otherwise scan the batches from newest to oldest for an overlap, then wait for that `seq`.

  BAR1 and `Vram32` are hot, so steps 1 and 2 must stay a few instructions.
- Publication: a single producer and N consumers.
  - The producer writes the batch, then `Volatile.Write(_tail, seq)`.
  - Worker `w` publishes `Volatile.Write(_done[w], seq)` after its rows of the batch.
  - A barrier entry waits until `min(_done) >= seq - 1`.
  - Waiting spins briefly (`SpinWait`) and then blocks on a `ManualResetEventSlim` / `SemaphoreSlim`.
  - The Interlocked / Volatile pairs give the happens-before edge for the `Vga.Ram` bytes.

### 2.6 Workers, thread count, lifecycle

- **Dedicated threads, not the ThreadPool.** The pool's injection delay and other users (audio, UI, the NAT) would add jitter.
  The threads are `IsBackground = true`, at normal priority (BelowNormal would starve on a busy fleet box), named `nvraster-w`.
- **Started lazily** at the first 3D batch. A worker exits after about 2 s idle and is restarted on demand. This avoids a leak
  when sessions are created and dropped (Butchering, fuzz and battery runs make many machines), because `NvGeForce` has no
  Dispose. Several machines in one process each get their own workers. A static process-wide counter keeps the **total**
  under the cap.
- **Count:**
  - `X86_NVTHREADS` unset or 0: auto = `clamp(Environment.ProcessorCount - 2, 1, 4)`. The 2 that are left over are the
    emulation thread plus UI / audio. That gives 4 on the dev PC and 2 on a 4-thread fleet i3; 1 means synchronous.
  - `X86_NVTHREADS=1`: synchronous, no workers, today's path (the producer's `NvRaster` inline).
  - `X86_NVTHREADS=N` (N >= 2): N band workers, capped at 16.
  - The test-only `X86_NVTHREADS=d1` runs one deferred worker that owns all rows. It tests deferral and the `VramSync` points
    without banding.
- Benchmarks on the dev PC use at most 4 workers and one bench per heavylock slot (the "never redline" rule).
- The producer never rasterizes in threaded mode, except for S draws. Its job is to keep the guest running, and the overlap
  of CPU and FIFO work with the raster is the point.

### 2.7 The pixel ledger (occlusion queries)

- Each batch has `pix[w]`, which its worker fills.
- When a batch retires (`min done >= seq`), the producer folds its pixels into `RankinePixelsRetired` lazily, at the next sync
  or query, in `seq` order.
- `0x17c8` stores `_queryMarkSeq = nextSeq`, plus `_queryBase = RankinePixelsRetired` once everything before the mark has
  retired.
- `QUERY_GET` (type 1) does a J, then computes `RankinePixels - base(mark)` exactly as now. Joining here is accepted: occlusion
  queries need the results anyway.
- `RankinePixels` and `Pixels3D` stay public diagnostics. They are exact after any J.
- `_dc[]`, `_pixDiag` and `_zDiag` become per-context and are only meaningful in synchronous / log mode.

### 2.8 Compatibility with s11 (GPU timing)

- s11 charges costs from **setup counts at submit**: triangles, bbox and span coverage, VP / FP lengths, bytes per method. All
  of these live on the producer in this design, and never come from raster results (gpu-timing R9). The setup record should
  keep the edge data so that s11 can count covered fragments from the spans without the pixel loop.
- The deferred pusher (`Nv.Advance` from `RunBatch` / `IdleFor`) only changes *when* methods run on the producer. Every rule
  in section 1 is attached to a method or access, not to the moment of the PUT write, so it carries over unchanged.
- Status, busy, fences and GET stay functions of the modelled timeline, never of the workers. That is the invariant in 1.2.

### 2.9 Errors

A worker exception is stored as the first error of its batch. The worker stops taking work. The next J or wait on the
producer rethrows it wrapped (`NvRasterException` with the batch `seq` and kind), so the battery fails loudly. That follows
the no-silent-fallbacks rule. There is no automatic switch to synchronous mode.

## 3. Risks and test plan

### Risks

| # | Risk | Mitigation |
|---|---|---|
| R1 | **Stale per-context registers.** `RunFpRef` clears only R0-R3 (`_fr[0..16]`) and H0-H7 (`_fh[0..32]`) per pixel (Pipe.cs:652-654). A program that reads a higher temp before writing it sees the previous pixel's value, and the compiled form loads the same arrays. The "previous pixel" depends on the band split, so 1 ≠ N, and even "identical to main" would not hold. The same applies to any `_fin` slot outside `finMask` that is read anyway. | Static check at `LoadFp`: any register component read before it is written (write masks included) → the batch is `Solo`. The JIT graph builder already knows its loads, so expose a `ReadsUndefined` flag. Then test with the shuffle mode below. |
| R2 | A G()-reading path missed on a worker (the lazy `RcSnap` / `CbSnap`, `RPoint` size, `RTexInfo`) gives a race with `GSet` | Workers get no `NvGeForce` reference at all (an `NvRaster` cannot reach G()). The compiler enforces it. |
| R3 | A missed VRAM access on the producer gives wrong pixels only under threads | One choke point per path (`Vram32` / `VramW32` / `DmaRead*` / `DmaWrite*` / `Bar1` / `MemRead` / `MemWrite` / `Render` / `RankineClear` / 2D dispatch). Plus the race detector below. |
| R4 | Footprint under-estimate for swizzled, DXT, cube or rect textures, or wrap modes, gives a missed barrier | Compute from the same `LevelBytes` / `Level` helpers that `Texel` uses, and round up to whole levels × faces. Add an assert in the detector mode that every texel address lies inside the batch's texture footprint. |
| R5 | Too many joins (BAR1 polling, lightmap uploads, per-object occlusion queries, Q2's `glReadPixels`-free path) eat the gain | The timeprobe raster-wait counter, with a per-reason histogram (`X86_NVSYNCLOG=1`: reason, range, how far behind). Then phase B of the 2D sync. |
| R6 | Thread oversubscription on fleet i3s or the dev PC when several benches run | Auto cap, a process-wide total, the heavylock rules, `X86_NVTHREADS` override. |
| R7 | Memory: vertex copies per batch (816 B per triangle with all 64 varyings) | Copy only the `finMask` slots, and use pooled arenas trimmed like `TrimPools`. |
| R8 | Save / load during a run (undo, fuzz, the `--state` check) races a worker | J at the top of `SaveState` and `LoadStateCore`. The fuzz battery is the test. |
| R9 | Worker threads keeping processes alive or leaking across sessions | Background threads, idle exit, process-wide count. Test: create and drop 50 machines in `--x86session` and check the thread count. |

### Test plan (every step in the x86-s07-mt worktree, one check at a time, never the whole parallel battery)

1. **Mode 1 == main.** With `X86_NVTHREADS=1` after the `NvRaster` refactor, the x86bench hashes must be identical to main on:
   - q2 (120 frames);
   - gf256 at 200 frames;
   - q2_ingame;
   - GeForce 256 st_q2game2;
   - FX 5200 3DMark03 GT4 (st_gt4r.bin on m03.img) and GT2 (st_gt2r).

   Also run `X86_NVFPDIFF=1` on GT2 and GT4. This proves the refactor alone.
2. **Shuffle mode (single thread, deterministic):** `X86_NVRASTORDER=shuffle[:seed]` processes the rows of each triangle in a
   seeded permuted band order on the producer.
   - It must give hashes identical to step 1 on every state.
   - A difference means cross-pixel state (R1) or a non-local pixel dependency, and it is debuggable without threads.
   - Also `X86_NVRASTORDER=reverse`.
3. **1 vs N hash test:** `d1`, 2, 3, 4 (and 7 on Garage2) must all equal step 1 on every state above. Odd counts catch
   band-arithmetic bugs.
4. **Stress mode:** `X86_NVSTRESS=seed:p`.
   - At every `VramSync` and BAR access, with probability p, do a full J.
   - At random points, sleep a worker 0-200 µs.
   - Run with a tiny ring (`X86_NVRING=2`) and a tiny band (`BandShift=0`, 1-row bands).

   The hashes must still equal step 1. This shakes out ordering that only works by luck of timing.
5. **Race detector (test only):** `X86_NVRACE=1`.
   - Keep a shadow ownership array, 1 byte per 64 B of VRAM. A writer stamps it with (seq, worker).
   - At each producer VRAM access, assert that no in-flight batch has an unretired stamp on those bytes after the
     `VramSync` (a missed sync point).
   - On every worker write, assert the stamp is not another worker's stamp of the same or a later seq (a broken
     ownership condition).
   - Assert that texel reads lie inside the declared texture footprint (R4).

   It is slow; run it on the short windows only.
6. **Regression:** StarCraft and AoE states (tools/x86-speed/scspeed/ab.sh) must be identical and not slower. They are 2D, so
   every BAR1 write must take the "nothing in flight" branch.
7. **x86 checks, one after another:** `--x86test`, `--x86video`, `--x86cards`, `--x86engines`, `--x86pci`, `--x86session I386`,
   `--x86bugrt`. Add one session case that saves and loads a state mid-3D under 4 threads, and compares it against
   `X86_NVTHREADS=1`.
8. **Speed:** x86bench `ab` (interleaved, 120 frames, heavylock slot, at most 4 workers):
   - q2 and gf256: main vs the branch with auto threads;
   - record ms per frame, the raster-wait share and the sync histogram.
9. **Merge:**
   - merge guard (`git merge-base --is-ancestor main NEW`), ff-only from the primary checkout;
   - rebuild the desktop exe (`dotnet build Windows -c Release`) if it is not running;
   - no push.

### Suggested build order

1. **s07a** `NvRaster` refactor plus the `CtState` / `DrawState` snapshots, synchronous only (test 1).
2. **s07b** batches with the `d1` deferred worker, `VramSync` at every point in section 1 (phase A 2D = J), the ledger, and
   the save / load joins (tests 1, 4 with `d1`, 7).
3. **s07c** bands, N workers, the auto cap, `Solo` / `BarrierBefore`, the R1 static check (tests 2-6).
4. **s07d** phase B 2D range syncs, the clear batch, and tuning: band height, batching small draws, varyings-only copies
   (test 8).

## 4. As built (s07, branch x86-s07-mt)

Code: `Windows/NesEmulator/x86/NvGeForce.RasterMt.cs` (pool, batches, footprints, the R1 check, the sync API), plus the splits of
`RTriIn` (setup + `RPix`), Celsius `Tri` (setup + `CPix`) and `RankineClear` (setup + `ClearPix`), and the sync points listed below.
`X86_NVTHREADS=1` makes no pool: every draw takes the same setup and calls `RPix` / `CPix` / `ClearPix` over the whole bbox, which is
main's loop body unchanged.

### Deviations from sections 1-3

- **Raster contexts are NvGeForce instances, not a new `NvRaster` class.** A private constructor makes a second `NvGeForce` that
  shares only the `Vga` (video memory); no `Reset`, no graphics state (its G() reads nothing), no `OpLog`, no `SysRead32`. The pixel
  methods, the JIT delegates (`FpFn(NvGeForce self, ...)`, `JTex` / `JBump` / `JPack`) and the per-pixel scratch are used as they are.
  A worker takes a batch's draw state by pointing its fields at the batch's arrays (`_rtex`, `_rcube`, `_passTc`, `_rcs*`, `_cbs*`,
  `_rs.FpConst`, `_fp`: these lost `readonly`), so no pixel code moved and R2 is covered the other way round: a missed G() read on a
  worker reads zeros and breaks the hash tests instead of racing.
- **Barrier / Solo are producer joins.** A batch that conflicts with in-flight work (its texture reads hit in-flight writes, its writes
  hit in-flight reads, or its writes overlap in-flight writes with another base / pitch) waits for a full join before it is published.
  A triangle that cannot go to the bands (aliasing, wrap, pitch narrower than the row, feedback into its own textures, a non-fast
  texture, an R1 program, `X86_NVJOINSTRESS`) is drawn on the producer after a full join (the serial schedule).
- **VramSync waits for everything** (a full join) when the range overlaps; the in-flight footprint is kept per layout (writes) and as
  a sorted interval set (reads), and is dropped as soon as every worker has caught up.
- **Writes into the top MB (PRAMIN zone).** The GeForce 256 Quake II state keeps its Z buffer at 31 MB (= RaminBase), so every
  triangle there was `WritesReachRamin`. Such triangles still go to the bands when their colour / zeta writes miss every DMA object
  word the draw reads (texture, palette, colour and zeta objects: `DepDma`); their textures stay on the fast path (identical texels, the
  objects do not change) and the RtSnap stays valid. While any in-flight write reaches the top MB (`RaminHot`), producer PRAMIN reads
  (`Ramin32`, the BAR0 PRAMIN window) also sync.
- **Clears are batches** (kind 2, same band rule over the clear rect), with a join + the old loop as the fallback.
- **2D is phase A only**: any method of a working 2D class (0x39, 0x4A/4B, 0x5F/9F, 0x61/65/21, 0x60/64, 0x7B, 0x77/89/63, 0x5E/1E)
  joins while batches are in flight. On Quake II this is the GDI class (0x4A) a few times a frame.
- **The frame end joins** (`Vga.Render`): scanout, the frame hash and every tool that reads `Vga.Ram` between frames see the finished
  picture. Joins also at `RunClock` / a stopped or debugger-stopped frame, BIOS INT 10h, VBE mode set clears, `Vga.LoadFont`, VGA
  planar accesses, `Vga.Save` / `Load`, `PcMachine.SaveState` / `LoadStateCore`, `NvGeForce.Reset`, `PcSession.TextScreen`.
  Range syncs: BAR1 reads / writes, the A0000 bank window, PRAMIN writes (BAR0 window, `RaminW32`), `Vram32` / `VramW32`,
  `DmaRead8` / `DmaWrite8` (push buffers, vertices, indices, FP words, fences, notifiers, reports). Occlusion queries (QUERY_GET type 1,
  0x17C8) join, then the pixel counts of the workers are folded into `RankinePixels` / `Pixels3D` (exact after any join).
- **Batching**: one batch per draw (Rankine flush, Celsius DrawPrim, clear), split at 1024 triangles; a ring of 4096 batches. Sleeping
  workers are woken only when about 8192 bbox pixels are queued, at the end of a pusher run, or when the producer waits.
- **Thread count**: no process-wide cap; workers end after 2 s idle and restart on demand.
- **R1 check** (`FpReadsUndefined`, at LoadFp when threads are on): a program that reads an R / H component that is neither cleared
  per pixel nor written earlier (unconditionally) draws on the producer.

### Knobs

`X86_NVTHREADS` (auto = clamp(ProcessorCount - 2, 1, 4); 1 = synchronous; N; d1), `X86_NVJOINSTRESS=permille[:seed]` (random joins
at sync points and publishes, random synchronous triangles / clears, random worker pauses), `X86_NVBAND=shift`, `X86_NVBATCHCAP=n`,
`X86_NVRING=n`, `X86_NVWAKEPIX=n`, `X86_NVRASTORDER=reverse`, `X86_NVSYNCLOG=1` (batches, synchronous triangles and joins / wait time
by reason, printed at exit).
- **2D fills**: GDI (0x4A/4B) SRCCOPY rectangles are batches too (kind 3, bands over the rows); other ROPs and the mono / text
  methods range-sync on the destination surface instead of the class join.

### Results (dev PC, 12 logical CPUs, auto = 4 workers; 2026-11-29)

Exactness (frame hashes vs main 1a5d9255, every one identical): q2 120 frames and gf256 200 frames with 1, d1, 2, 3, 4, auto,
3 + reverse band order + 4-row bands, and stress (`X86_NVJOINSTRESS=40:7`, 1-row bands, a 3-batch ring, 3-triangle batches);
q2_ingame and GeForce 256 st_q2game2 (60 frames) and 3DMark03 GT4 (st_gt4r) / GT2 (st_gt2r) on m03.img (30 frames) with 1, d1, 3, 4,
reverse and stress, plus `X86_NVFPDIFF=1` with 4 workers on GT2 and GT4. Save states after 30 q2 frames: byte-identical to main with
1, 4 and auto (402,974,341 bytes). StarCraft (1500 frames) and AoE (600 frames, not on the GeForce): identical, same speed.
The x86 checks (--x86test, --x86video, --x86cards, --x86engines, --x86pci, --x86session I386, --x86bugrt) pass.

Speed, x86bench `ab` (interleaved, 120 frames, median of the rep means):

| Preset | main | threads 1 | threads 2 | auto (4) |
|---|---|---|---|---|
| q2 (FX 5200) | 755 ms | 762 ms (main 799 in that ab) | 375 ms (main 794), 2.12x | 244 ms, **3.09x** |
| gf256 (GeForce 256) | 62.0 ms | 60.3 ms (main 58.3: +3.4%) | 42.3 ms (main 64.7), 1.53x | 38.7 ms, **1.60x** |

After s07 the producer (guest CPU + pusher + vertex side) is the limit on q2: it waits ~14% of the time for the frame-end join;
the workers spend ~17-26% spinning idle. Hot spots now: producer I386.Exec1 26%, x86blk 7%, RunPusherBody 4%, FixedFunction 2%;
workers RPix 32-36%, Texel 14-16%, the compiled FP 8-11%, RunRc 7%, Blend 7%.
