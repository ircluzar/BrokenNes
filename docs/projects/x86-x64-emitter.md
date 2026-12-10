# x86 core: an x64 back-end for the block compiler (design + estimate, 2026-12-10)

Why: N64's cor64 x64 emitter runs about 2x its IL engine (decided 2026-12-10: N64 = x64 PCs only). The x86 core's block
compiler (`Windows/NesEmulator/x86/I386.Jit.cs`, 2057 lines + `I386.FpuJit.cs` 150 + `I386.JitCache.cs` 272) emits IL with
System.Reflection.Emit and lets RyuJIT make the machine code. This doc measures where a Win98 benchmark spends its time and
designs a native back-end on top of cor64's `X64Asm` / `ExecMem` (`third_party/cor64/src/cor64/Mips/X64/`).

## 1. Measured profile: Quake II software timedemo in Win98 (bench kit)

Run (main 5573837b built in worktree x86x64, one cog heavy slot, dev PC):

```
X86_TIMEPROBE=1 X86_JITSTAT=1 X86_NONIC=1 BrokenNes.Workshop.exe --x86boot --machine WIN98-P166
  --hdd bench/disks/C.img --hdd2 bench/disks/D.img --cd bench/bench1.iso --apu SB16_D072
  --loadstate bench/st/q2_soft_demo_running.bin --frames 30 --stepsfile (@1500=>) --frametimes --jitstat
```

1565 frames, mean 12.41 ms/frame = **115% real time** (p50 9.8 ms, p99 52 ms), probes on.

| where the CPU thread's time went (1565 frames) | ms | share |
|---|---|---|
| inside compiled blocks (10.33 M block runs, out-of-line instrs included) | 9970 | 53% |
| interpreted steps with no compiled block (77.0 M steps, ~75 ns each) | 5765 | 31% |
| dispatch / Exec1 loop / lookups / between batches | ~3150 | 16% |
| (out-of-line instructions inside blocks: 166,751, only 34 ms) | | |
| (sound card 138 ms, S3 render 285 ms: small) | | |

Background compiler: 260 regions posted and installed, **18.44 ms worker time per region** (4795 ms total; IL build only
276 ms of it, the rest is RyuJIT), 11.2 KB of IL per region (~47 instructions per region, ~240 B IL per guest instruction).

Why the interpreted share is so big: of the 77 M interpreted steps, 67.6 M are at addresses with no JIT entry yet ("none",
4370 ms) and 7.1 M are still counting toward the hot threshold (1108 ms), 2.3 M wait in the compile queue (227 ms).
`JitHot` is 8192 visits because a lower threshold made the background RyuJIT queue fall ~100 M instructions behind
(I386.Jit.cs comment, 2026-11-21 cpuwarm/cpuwarm2). The top interpreted opcodes are plain MOV / ALU / x87 loads
(8B 619 ms, D9 484, D8 333, 89 331, 03 277, 8A 261): exactly the forms the compiler already handles - they are just not hot
*yet*. x87 is well covered once compiled: 106.0 M compiled x87 ops vs 13.6 M interpreted.

Lazy-flag conditions through the `JCond` helper: 2.44 M SUB/JB-type (op 1 cc 2) and 0.40 M op 21 - small.
Block exits: 11.8 M linked, 8.69 M "target on another fetch page", 1.08 M budget, 0.53 M no code at target.

**Reading:** a native back-end wins in two places, and the second one is probably the larger:
1. **Code quality inside blocks** (53% of CPU time). The N64 experience says ~2x on block-internal time; for x86 the IL is
   already tight (registers as bytes of `R[]`, inline TLB, lazy flags in fields), so plan for **1.3-1.7x** here.
2. **Compile latency** (the 31% interpreted). A direct emitter produces a region in ~0.05-0.2 ms instead of 18 ms
   (~100x), so `JitHot` can drop from 8192 to ~64-256 without the queue falling behind. Most of the 5.8 s of interpreted
   steps would then run compiled. That is worth up to ~25-30% of CPU time on its own in this window (more right after a
   state load or a level load, which is when players see stutter).

Combined estimate for this benchmark: **~1.4-1.8x** CPU-thread throughput (115% -> roughly 160-200% real time), plus
fewer warm-up hitches. The worst-case box (PEARL, x86 games at 43-57%) would gain proportionally.

## 2. The current IL compiler, the parts a back-end must reproduce

- Contract (I386.Jit.cs header): a region = up to 128 decoded instructions (DcDecode, I386.Cache.cs, DEntry kinds DK_*),
  every instruction an entry point (`JitFn(I386 c, int entry)`, entry -1 = compile only), same state changes as Exec1 in
  the same order, same `Cycle` / `_steps` accounting (per-instruction cost from JitExtraCost), exits on budget, jump out,
  self-modifying store (`_codeMark`), fault, segment check failure.
- Prologue: code-bytes check (page generations), segment specialization (SegSpec), TLB half for the CPL (`permR`).
- Memory: RAM fast path on `Mem[]` with the C0000/A0000 holes, paging via the inline `_tlbTag` compare, slow path helpers
  (JXlat, JRd/JWr family); code-write detection per 64-byte line.
- Flags: lazy (`FOp`, `FMask`, `FFlags`, result/operand fields), the CMP/TEST+Jcc fold, `JCond` for the rest.
- Out of line: DK_INTERP calls the interpreter's own handler (OOL), then JStill / segment reloads.
- ~45 distinct helpers are called (`Call("J...")`), JCond / JExitLink / JNextIp / JSegBase the most common.
- A persisted translation cache (I386.JitCache.cs) stores emitted IL methods across runs.

## 3. Design: `X86_X64=1` native back-end

**Shape: per region, all or nothing, IL fallback.** Same as cor64's CpuX64: a region whose every DEntry kind is supported
is emitted natively; any other region goes to the existing IL Emit unchanged. So the back-end can grow one kind at a time,
and the IL path stays the exact reference (A/B and parity by flipping `X86_X64`).

**Call:** `int fn(XCtx* c, int entry)` through `delegate* unmanaged[SuppressGCTransition]`, as cor64 does. To keep every
call site (`code.Fn(this, k)`) unchanged, `JitCode.Fn` becomes a small managed shim that fills the context and calls the
native pointer; later the dispatch loop can call the pointer directly.

**Pinned state (no GC inside native code):** the I386 object is not pinned today; the native code needs fixed addresses for
`R[]`, `Mem[]`, `_tlbTag`, `_codeMark`, and the lazy-flag / Cycle / step fields. Plan: allocate `R`, `Mem`, `_tlbTag`,
`_codeMark` with `GC.AllocateArray(pinned: true)` (Mem is already one big array; pinned-object-heap is fine for it), and move
the hot scalar fields the blocks write (`FOp FMask FFlags FRes FA FB`, `Cycle`, `_steps`, `Ip`, `NextIp`) into one
`[StructLayout(Sequential)]` native block (`X86Ctx`) the I386 class reads through a pointer. That field move is the biggest
intrusive change (every interpreter access to those fields goes through a ref) and must be benchmarked on its own first.

**Host registers (Win64 ABI, callee-saved pinned like cor64):** rbx = X86Ctx*, rsi = &R[0], rdi = &Mem[0],
r12 = &_tlbTag[permR], r13 = cycle delta, r14d = steps left, r15 = &_codeMark[0]; rax rcx rdx r8-r11 scratch.
Cycle / steps are kept in registers for the whole region and written back at every exit (this is the X86_PEND idea that
measured slower under IL because RyuJIT spilled it; native code does not spill).

**Flags: compute from host flags instead of lazy fields where the next reader is in the region.** The x86 guest's ALU ops are
the host's ALU ops: `add eax, [mem]` sets exactly the guest's CF/OF/SF/ZF/AF/PF. Per instruction the emitter knows
(liveness pass over the region) whether the flags it sets are read before being overwritten:
- dead: emit the bare host op (no flag work at all - the common case in Quake's inner loops);
- read by a Jcc / SETcc / ADC / SBB inside the region: keep them in host EFLAGS or `lahf`/`seto` into a scratch reg;
- live at a region exit: store the same lazy fields the IL stores (bit-exact with the interpreter's view).
This is where most of the native gain comes from; the IL version must store lazy fields after every flag-setting op.

**Memory accesses:** the same three-way test as the IL (RAM window, TLB tag compare, else exit-to-helper). Natively the fast
path is `mov eax, r32; shr; cmp [r12+idx*4]; jne slow; mov ecx,[rdi+phys]` - 6-8 instructions. Slow paths are cold stubs at
the end of the block that return an exit code + resume index (cor64's "native code never calls managed code" rule), so MMIO,
split accesses and faults run through the existing managed helpers and re-enter at the next instruction (entry table).

**x87 / MMX:** phase 2. FpuJit's fast path already keeps the x87 stack as doubles in an array; natively that is SSE2
`movsd/addsd/mulsd` on `[rbx + st_off]` with the TOP index in a register; 80-bit precision is not modelled by the fast path
today either, so parity is with FpuJit, not with real hardware. MMX maps 1:1 to SSE2 integer ops on 64-bit lanes.

**Code memory:** reuse cor64 `ExecMem` (W^X double mapping, size classes, Retire/Reclaim at a safe point). Reclaim point for
x86 = top of the CPU batch (no native frame live). Move `X64Asm` + `ExecMem` to a shared assembly or link the files into
the x86 project (namespace stays). X64Asm needs additions: 8/16-bit operand forms (0x66 prefix, byte regs incl. ah via
no-REX encoding), `adc/sbb/rol/ror/rcl/rcr/shld/shrd/bt*`, `setcc/cmovcc`, `lahf/sahf`, `movzx/movsx`, SSE2 scalar double.

**Translation cache:** the persisted IL cache (JitCache) does not apply; native code is cheap enough to emit every run, so
JcOn is simply bypassed for native regions (the cache was invented to hide RyuJIT's 18 ms/region).

**Lower JitHot with native:** separate default when `X86_X64=1` (start at 128, tune with the existing cpuwarm suite).
Compile on the CPU thread synchronously (no worker, no pending state) if a region costs < 0.3 ms - removes the
"pending" interpreter class entirely.

## 4. Parity and proof plan

- Switch: `X86_X64=1` (opt-in until the gates below pass; then default on x64, IL as fallback and on non-x64).
- Unit parity: the existing X86P6Cli / X86SseCli child-run harness (`X86_JITSYNC=1 X86_JITHOT=2`) with seeds, native vs IL vs
  interpreter, register + flag + memory state after every region exit.
- Whole-system parity: Win98 boot + the bench states with `--frames N` and screen/state hash, `X86_X64=0` vs `1`
  bit-exact (the compiler contract makes the guest deterministic per instruction count).
- Speed: the bench kit's Q2 soft run above, Quake DOS demo3, StarCraft/AoE suite on Garage2 (quiet rig) via g2run.sh.

## 5. Effort estimate (agent-days, one lane)

| phase | content | est. |
|---|---|---|
| P0 | X86Ctx field move + pinned arrays (IL path still the only back-end), benchmark that it is not slower; share X64Asm/ExecMem | 2-3 |
| P1 | native prologue/exits/entry table/linking + integer kinds MOV/ALU/GRP1/INC/DEC/LEA/PUSH/POP/JCC/JMP/CALL/RET/TEST/MOVX/SETCC (covers most regions without x87); flag liveness | 5-7 |
| P2 | x87 fast path + MMX + string ops (Quake/Q2/StarCraft regions) | 4-6 |
| P3 | DK_INTERP out-of-line protocol, segment specialization, paging/TLB details, self-modifying code; parity fuzz; JitHot retune | 4-5 |
| P4 | soak (Win98 desktop, StarCraft, AoE, Win2000 line), fleet gates, default-on decision | 2-3 |
| | **total** | **~17-24 agent-days**, ~4000-5000 new lines |

Risk notes: (1) the X86Ctx move touches the interpreter's hottest fields - it can cost speed on the interpreter path if
done badly, so it is gated on its own A/B; (2) lazy-flag bit-exactness at exits (AF, OF on shifts by 0/1) must be checked
per kind against the interpreter, not against the host CPU; (3) Windows-only like cor64 (ExecMem uses section double
mapping); Linux/macOS (Avalonia line) would need an mmap twin of ExecMem.

## 6. Spike

Not built in this round. The smallest meaningful shape (a MOV/ADD/JNZ loop) still needs the whole region contract: the
prologue code-bytes and segment checks, the entry table, Cycle/steps accounting and the lazy-flag write-back at exits, and
pinned addresses for `R[]`/`Mem[]`, which today are ordinary managed arrays of a movable object. A spike that skipped those
would not be bit-exact; doing them is P0 + most of P1. Recommended first step for the next lane: P0 on its own (pinning +
X86Ctx), measured with the Q2 run above, then P1.

## 7. Cheap win available now, without a back-end

The profile says 31% of CPU time is interpreted steps waiting for the JIT threshold. Independently of the native back-end,
an A/B of the per-region RyuJIT cost (e.g. tier-0 first via the existing `JitTier` path with a lower `JitHot` only for
regions under N instructions) on this Q2 state is worth one run on Garage2.
