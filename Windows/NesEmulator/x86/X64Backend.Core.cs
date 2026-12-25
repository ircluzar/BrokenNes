// x64 megasprint, lane CORE (2026-12-21): the native x64 backend's CORE: the region walk, the register and flag rules, the exits, the
// restart of an instruction in the interpreter, the helper service, the per-form counters, and THE CONTRACT the six emitter lanes build on.
// Owner: lane core (this file and X64Backend.cs). The emitter lanes write ONLY their own file:
//
//   X64Backend.Alu.cs    MOV, ALU, TEST, LEA, INC / DEC, MOVZX / MOVSX, SETcc, CMOVcc, XCHG, CBW ...
//   X64Backend.Alu2.cs   shifts and rotates, NOT / NEG / MUL / DIV, IMUL, the flag instructions, bit operations
//   X64Backend.Mem.cs    the shared load / store services (Ctx.MemOperand / MemAt / Ea) + PUSH / POP / LEAVE / the stack forms / MOV Sreg
//   X64Backend.Str.cs    STOS, MOVS / CMPS / LODS / SCAS, the REP forms
//   X64Backend.Flow.cs   Jcc, JMP, CALL, RET, the indirect forms (GRP5), later native chaining
//   X64Backend.Fpu.cs    x87, MMX, SSE
//
// ======================================================================================================================================
// THE CONTRACT (read all of it before writing a form)
// ======================================================================================================================================
// 0. GROUND TRUTH. The interpreter (Step1 and the functions it calls: Alu, Grp2, IncDecReg ...) is the reference for every form: the
//    registers, EVERY flag bit and the lazy-flag record as the interpreter leaves it (defined and undefined results alike), memory, the
//    clock (Cycle), the step budget (_steps), Ip / NextIp. The IL emitter (I386.Jit.cs Emit) is a guide to what can be done inline, not
//    the reference (lane L9 found it differs on byte shifts by 16 / 24). A form that is not proven is not written: return c.Interp().
//
// 1. A HANDLER. `bool Emit(Ctx c)`, registered per DEntry Kind in your file's Register* method with Register(DK_xxx, Emit). It writes
//    the code of instruction c.K (c.E = its decoded form, c.Pa / c.Pe = its physical address / the address after it) and returns:
//      true                 the instruction is complete. If the handler did not end it itself (c.JumpTo / c.LeaveDyn / c.LeaveAfter /
//                           c.Helper / c.Interp), the core adds the fall-through edge: clock, budget, on to the next instruction.
//      c.Interp(why)        (returns true) the whole instruction runs in the interpreter: the block is left before it, the interpreter
//                           executes it, counted per form and reason. This is the ONLY fallback and it is never silent.
//      false                the same as c.Interp(X64Why.Declined) after the core has thrown away whatever the handler emitted.
//    One Kind has one handler; a handler that does only some of a Kind's forms returns c.Interp() for the others.
//
// 2. ORDER INSIDE AN INSTRUCTION: GUARDS FIRST. Everything that can fail (a memory operand's translation, a limit, a code line under a
//    store, anything you are not sure of) is tested BEFORE the first guest-visible write (a guest register, the flag record, memory).
//    A failed guard jumps to c.Restart(why): the block is left with the state as it was before the instruction and the interpreter runs
//    it (faults included: native code never raises a fault). Guards may be conservative; a false alarm only costs time.
//    The clock and the step budget are NOT yours: the core counts them at the instruction's end (a restarted instruction is counted by
//    the interpreter). Never touch XCycle / XSteps.
//
// 3. REGISTERS (X64Map, X64Backend.cs): the identity map. Guest register n is host register c.G(n): EAX ECX EDX EBX = rax rcx rdx rbx,
//    ESP = r15, EBP ESI EDI = rbp rsi rdi.
//      - 32-bit guest operations use the 32-bit host forms (the upper half of the host register must stay 0: never write a guest
//        register with a 64-bit operation, movsxd, or a 64-bit lea).
//      - 16-bit: the 16-bit host forms (the rest of the register stays, as SReg).
//      - 8-bit: guest byte register 0..3 = AL CL DL BL, 4..7 = AH CH DH BH, the host's own legacy byte registers. Register-register
//        forms: A.RRb(opcode, reg, rm) (no REX prefix). A high-byte register cannot be in an instruction that needs a REX prefix
//        (r8-r15, RAM operands): use c.LoadG / c.StoreG, which do it through a temporary.
//      - Temporaries (dead at every instruction boundary): T0 (r8) is yours always. T1 (r9) is yours except across c.MemOperand / c.MemAt.
//        T2 (r10) is the scratch of EVERY core service (flags, memory, edges): never keep a value in it across a c.* call. T3 (r11)
//        holds the physical address after c.MemOperand / c.MemAt until the handler ends; before that it is yours.
//      - rsp, r12, r13, r14 are never written. No push / pop / call / ret. xmm0-xmm5 are free.
//      - 8 more 8-byte slots: [State + XSpill + 8 * i], i = 0..7 (dead at every instruction boundary).
//
// 4. MEMORY (X64Backend.Mem.cs; signatures are part of this contract, the bodies are lane Mem's to improve):
//      bool c.MemOperand(int bytes, bool write, out X64M m)   the instruction's own ModRM memory operand
//      bool c.MemAt(X64R ea, int seg, int bytes, bool write, out X64M m)   [seg : ea] for an offset already in T3 (stack, strings)
//    They emit the guards (segment, limit, TLB tag hit at this CPL, no page split, plain RAM; for a write also "no compiled code on
//    these lines") with the failure path = c.Restart, and give the operand `m` = [RAM + T3]: read it, write it, or use it as the
//    memory operand of any host instruction (mov eax, m / add m, ecx / cmp byte m, 5). A write through m needs write = true.
//    False = this operand cannot be native in this region (segment not specialised, paging off ...): `return c.Interp(c.MemWhy)`.
//    They clobber T1, T2, T3 and the host flags, so: memory first, then compute.
//
// 5. FLAGS. The interpreter's lazy record (HotState.CcOp / CcDst / CcDst2 / CcSrc1 / CcSrc2 / CcMask + Flags) must hold exactly what
//    the interpreter's function would have written, at the end of every instruction. Write it ONLY through the core:
//      c.FlagSrc1 / FlagSrc2 / FlagDst / FlagDst2 (bits, reg)   store a field, sign-extended from `bits` as Sext does (reg: any 32-bit register)
//      c.FlagOp(Cc op, uint mask, bits)                          CcOp and CcMask; call it last
//      c.FlagsTouched()                                           you changed Flags or the record in any other way (say so, always)
//    and read conditions ONLY through
//      bool c.Cond(int cc, out X64Cc host)   emits code that puts guest condition cc (0..15, the Jcc numbering) into the host flags;
//                                             true: branch on `host`. False: not available here -> `return c.Interp(X64Why.Flags)`.
//    Host flags do not live across instructions (the core's clock and budget code changes them), and c.* services change them.
//    A CMP / TEST form ends with c.Fold() (the interpreter folds a taken JZ / JNZ rel8 into the compare, with the spin skip).
//    (Clarified by lane CORE VERIFY, no change of meaning.) c.FlagOp is COMPILE-TIME knowledge: after FlagOp(SUB / ADD / AND / OR / XOR)
//    the core assumes the record in memory IS that operation's on EVERY path that falls through to the next instruction (jumps are safe:
//    a join forgets what is known). So the stores of the fields and of FlagOp must be executed unconditionally. A form that writes the record only on some run-time paths (a shift whose count may be 0, REP CMPS / SCAS with
//    ECX = 0, CMPXCHG-like forms with two records, ADC / SBB whose CcOp depends on the carry) calls c.FlagsTouched() AFTER its last
//    FlagOp, or writes the record through Ctx.FlagMem and calls c.FlagsTouched(). Forgetting it gives wrong conditions in the next
//    Jcc / SETcc / ADC of the same block, and X86_X64COND=dyn hides it. X86_X64COND=check finds it: every use of the knowledge first
//    tests the record in memory (CcOp, CcMask); a mismatch restarts the consumer in the interpreter (so the run stays exact) and is
//    counted as KnownBad, with a LOUD line in the run's report. Run the fuzz with X86_X64COND=check when you add a flag producer.
//
// 6. CONTROL FLOW. Ip is not a register: an instruction's Ip is known at compile time relative to the entry (c.IpRel).
//      c.Branch(X64Cc taken, uint targetPa)   a conditional edge: taken -> clock, budget, the target (inside the region or out); not
//                                              taken -> continues after it (the handler then returns true = falls through)
//      c.JumpTo(uint targetPa)                 an unconditional edge; ends the instruction
//      c.LeaveDyn(X64R nextIp)                 leave with NextIp = a computed value (RET, JMP / CALL Ev); ends the instruction (not T2)
//      c.LeaveAfter()                          leave after this instruction (it may have changed what the block assumed); ends it
//    A jump inside the region goes native only to an instruction the core marked as a join before emitting (static Jcc / JMP / fold
//    targets; lane Flow adds more in MarkJoinsFlow); any other target leaves the block, which is always exact.
//
// 7. HELPERS (work that must be done in C#: x87 through the existing helpers, rare forms). No native code calls managed code. A helper
//    is a service exit: c.Helper(id) leaves the block, the dispatcher calls your `static int H(I386 cpu, BlockInfo b, int k, ref long cyc)`
//    (registered with RegisterHelper) and re-enters after the instruction. Return HOk (go on), HFail (a fault was raised: the block ends
//    with FAIL as the IL's ExitFail) or HLeave (done, but leave after it: it may have written code, changed a segment ...).
//    `cyc` is the clock with this instruction counted, as the IL's local at a helper call; change it only as the IL does (the #NM refund).
//    A helper that can write guest memory returns b.CodeSame(cpu) ? HOk : HLeave.
//
// 8. KILL SWITCHES. X86_X64DENY (X64Rt.Deny): k<n> / kind:<n> is applied by the core; a named form is yours: `if (c.Denied("shl-cl"))
//    return c.Interp(X64Why.Denied)`. X86_X64ONLY=<kinds> (k3,k18 ...) lets ONLY those kinds be native (bring-up: one form at a time).
//    X86_X64GUARD=force makes every c.Restart guard emitted through c.GuardJcc fail (tests the restart path of every form).
//    X86_X64COUNT=1 counts the instructions each Kind completes natively at run time, register and memory forms apart (two more host
//    instructions per guest one).
//
// 9. WHAT THE CORE DOES NOT DO YET (each can be improved here without touching a handler): the clock and the budget are counted per
//    instruction in memory (no per-run batching); the flag record is stored at once (no dead-store removal, no host-flag reuse);
//    c.Cond knows the producer only along a fall-through path (else the Jcc is interpreted); after an interpreter step or a taken exit
//    the block returns to Exec1 (no native chaining, no resume after a step); 16-bit code regions are declined to IL (Shape).
//
// THE X-RECORD: bytes 120..255 of the pinned HotState block (reserved for this by I386.Hot.cs), written by the dispatcher before every
// entry and read back after every exit. Nothing in it is guest state; no savestate holds it.
//   +120 XIpD   u32   Ip - IpRel[entry]: the Ip of instruction k is XIpD + IpRel[k]
//   +124 XSteps i32   the step budget (the IL local `st`)
//   +128 XCycle i64   the clock (the IL local `cyc`)
//   +136 XTlbR  ptr   the read-tag half of _tlbTag for the current CPL (loaded into r13 by the entry stub)
//   +144 XTlbX  ptr   _tlbXaddr (pinned by the backend for the CPU's life)
//   +160 XSpill 8 x 8 bytes for the handlers
//
// EXIT CODES (r8d at the exit stub; r9 / r10 = arguments): 0..15 = a JitFn result as it is (legacy), XC_LEAVE (Ip = arg0, NextIp = arg1,
// both relative: OK), XC_LEAVE_IP (NextIp = arg1 absolute), XC_STEP (interpret instruction arg1 & 0xFFFF, reason arg1 >> 16),
// XC_HELPER (arg0 = the native address to come back to, arg1 = k | id << 16).

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86;

/// <summary>Why an instruction ran in the interpreter instead of natively (compile time: the site; run time: the exit). Counted per form.</summary>
internal enum X64Why : byte
{
    None = 0,
    /// <summary>A DK_INTERP form: the front-end itself sends it to the interpreter (the IL backend calls JInterp there too).</summary>
    InterpForm = 1,
    /// <summary>No handler is registered for the Kind.</summary>
    NoEmitter = 2,
    /// <summary>X86_X64DENY / X86_X64ONLY.</summary>
    Denied = 3,
    /// <summary>The handler does not do this form of the Kind (returned false or c.Interp()).</summary>
    Declined = 4,
    /// <summary>The flag producer is not known here (c.Cond said no), or the block was entered at an instruction that needs it.</summary>
    Flags = 5,
    /// <summary>The memory operand cannot be native in this region: paging off, the segment is not specialised, a TLB mode the native test does not know.</summary>
    MemShape = 6,
    /// <summary>Run time: the TLB tag missed, the access splits a page, is not plain RAM, or is past the segment limit.</summary>
    MemSlow = 7,
    /// <summary>Run time: a store onto a line that holds compiled code.</summary>
    CodeLine = 8,
    /// <summary>Run time: any other guard of a handler.</summary>
    Guard = 9,
    /// <summary>X86_X64GUARD=force.</summary>
    Forced = 10,
    /// <summary>Run time, X86_X64COND=check only: a handler used the core's compile-time knowledge of the flag record, but the record in memory was
    /// not that operation's (a producer wrote it on some paths only and did not call c.FlagsTouched(): a handler bug, contract 5).</summary>
    KnownBad = 11,
    /// <summary>Run time, X86_X64RUNS only (lane S1-clock): the step budget did not cover the run this instruction starts (or is entered in): the interpreter runs it.</summary>
    Budget = 12,   // W3-S1
    /// <summary>Run time, X86_X64SEGLOAD only (lane SEGLOAD): a native segment load the replay table does not hold: the interpreter does it, the table keeps it.</summary>
    SegLd = 13,
    Count = 14,
}

public sealed unsafe partial class I386
{
    /// <summary>Tests only (lane C1-core, --x86armfuzz chain routine K): the chain table's slot of a physical address, from the REAL hash (lane Flow's FlowHash), so that a test never keeps a copy of it.</summary>
    public static int X64ChainSlot(uint pa) => X64Backend.FlowHash(pa);

    /// <summary>Offset of XTlbR in the pinned block (X64Layout.Hot needs it outside the backend class).</summary>
    internal const int X64XTlbR = 136;

    private sealed unsafe partial class X64Backend : IJitBackend
    {
        // ---------------------------------------------------------------------------------------------------------------- constants
        internal const int XIpD = 120, XSteps = 124, XCycle = 128, XTlbR = X64XTlbR, XTlbX = 144, XSpill = 160;
        internal const int XC_LEAVE = 16, XC_LEAVE_IP = 17, XC_STEP = 18, XC_HELPER = 19;
        /// <summary>A helper's result (contract 7).</summary>
        internal const int HFail = 0, HOk = 1, HLeave = 2, HStepped = 3 /* FORMS7: only the timer-port helper */;

        internal static X64M St(int ofs) => new(X64Map.State, ofs);

        // ---------------------------------------------------------------------------------------------------------------- switches
        /// <summary>X86_X64ONLY=k3,k18: only these Kinds may be native (the others are interpreted, counted as Denied).</summary>
        private static readonly bool[]? Only = ParseOnly(Environment.GetEnvironmentVariable("X86_X64ONLY"));
        /// <summary>X86_X64GUARD=force: every guard made with Ctx.GuardJcc fails.</summary>
        internal static readonly bool GuardForce = Environment.GetEnvironmentVariable("X86_X64GUARD") == "force";
        /// <summary>X86_X64COUNT=1: run-time counts of natively completed instructions per Kind.</summary>
        internal static readonly bool CountOn = Environment.GetEnvironmentVariable("X86_X64COUNT") == "1";
        /// <summary>X86_X64RUN=gc: enter blocks with a full transition to preemptive mode (default: none; a block is bounded by the step budget).</summary>
        private static readonly bool RunGc = Environment.GetEnvironmentVariable("X86_X64RUN") == "gc";
        /// <summary>X86_X64MINNATIVE=N (percent, default 0): a region with a smaller share of native instructions is declined to IL (Form), counted.</summary>
        private static readonly int MinNative = int.TryParse(Environment.GetEnvironmentVariable("X86_X64MINNATIVE"), out int mn) ? Math.Clamp(mn, 0, 100) : 0;
        /// <summary>X86_X64LIST=&lt;hex physical address&gt;: write that region's machine code (hex, per instruction) to stderr when it is compiled.</summary>
        private static readonly uint ListAt = uint.TryParse(Environment.GetEnvironmentVariable("X86_X64LIST"), System.Globalization.NumberStyles.HexNumber, null, out uint la) ? la : 0xffffffff;

        /// <summary>X86_X64COND=dyn: Ctx.Cond / LoadCF never use what the core knows about the flag producer (the run-time test everywhere).</summary>
        internal static readonly bool CondDyn = Environment.GetEnvironmentVariable("X86_X64COND") == "dyn";
        /// <summary>X86_X64COND=check (lane CORE VERIFY): every use of the compile-time flag knowledge is verified against the record in memory first;
        /// a mismatch -> the consumer is interpreted, counted as X64Why.KnownBad (a handler broke contract 5). Default off.</summary>
        internal static readonly bool CondCheck = Environment.GetEnvironmentVariable("X86_X64COND") == "check";
        /// <summary>X86_X64MUT=1..5 (lane CORE VERIFY; TEST ONLY, default 0): one PLANTED DEFECT in the core, to show that the gates catch a wrong backend
        /// (as X86_TWINMUT does for the IL compiler): 1 stale flag knowledge (a logic producer is remembered as a SUB), 2 the clock (LEA costs one
        /// unit more), 3 the budget (an edge leaves one instruction late), 4 the register map (a store to AH..BH goes to AL..BL), 5 the run-time
        /// SF test (bit 30 of CcDst). Loud at start; the run's results are WRONG by design.</summary>
        internal static readonly int Mut = ParseMut();
        private static int ParseMut()
        {
            if (!int.TryParse(Environment.GetEnvironmentVariable("X86_X64MUT"), out int m) || m == 0) return 0;
            Console.Error.WriteLine($"*** x86 x64 backend: X86_X64MUT={m}: a PLANTED DEFECT is active in the native backend (test only): results are WRONG by design ***");
            return m;
        }

        private static bool[]? ParseOnly(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var t = new bool[256];
            foreach (string x0 in s.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string x = x0.Trim(); if (x.StartsWith("k", StringComparison.OrdinalIgnoreCase)) x = x[1..];
                if (int.TryParse(x, out int k) && (uint)k < 256) t[k] = true; else Console.Error.WriteLine($"x86 x64 backend: X86_X64ONLY token \"{x0}\" not understood (IGNORED)");
            }
            Console.Error.WriteLine($"x86 x64 backend: X86_X64ONLY=\"{s}\": only these kinds may be native, every other form is interpreted (counted as Denied)");
            return t;
        }

        // ---------------------------------------------------------------------------------------------------------------- counters
        /// <summary>Per process. [kind, why]: interpreter sites compiled; [kind]: native forms compiled.</summary>
        internal static readonly long[,] SitesInterp = new long[256, (int)X64Why.Count];
        internal static readonly long[] SitesNative = new long[256];
        /// <summary>Run time, [kind, why]: instructions that left a native block for the interpreter (CPU thread; plain adds).</summary>
        internal static readonly long[,] RunInterp = new long[256, (int)X64Why.Count];
        /// <summary>Run time: entries, exits by code, declines of the entry prologue (segment specialisation no longer holds).</summary>
        internal static long RunEntries, RunLeaves, RunSteps, RunStepsAtEntry, RunHelpers, RunHelperFails, RunHelperLeaves, RunSpecFails, RunLegacy, RegionsUnderMin;
        /// <summary>X86_X64COUNT: [kind + 256 when the instruction has a ModRM memory operand] natively completed instructions (native memory: blocks increment it).</summary>
        internal static readonly long* NativeDone = (long*)NativeMemory.AllocZeroed(512 * sizeof(long));

        /// <summary>The per-form lines of a run's report (X64Rt.AddSummary("core", ...): printed with X64Rt.Summary by I386.BackendSummary).</summary>
        internal static string FormSummary()
        {
            var sb = new System.Text.StringBuilder();
            long nat = 0, itp = 0;
            for (int k = 0; k < 256; k++) { nat += Interlocked.Read(ref SitesNative[k]); for (int w = 0; w < (int)X64Why.Count; w++) itp += Interlocked.Read(ref SitesInterp[k, w]); }
            sb.Append($"x86 x64 forms compiled: native {nat}, interpreter sites {itp} ({(nat + itp == 0 ? 0 : 100.0 * nat / (nat + itp)):F2}% native)");
            sb.Append("; native by kind:");
            foreach (var (k, v) in Enumerable.Range(0, 256).Select(k => (k, v: Interlocked.Read(ref SitesNative[k]))).Where(x => x.v > 0).OrderByDescending(x => x.v)) sb.Append($" {DkName(k)}={v}");
            sb.Append("; interpreter sites by kind and reason:");
            var sites = new List<(long N, string T)>();
            for (int k = 0; k < 256; k++) for (int w = 1; w < (int)X64Why.Count; w++) { long v = Interlocked.Read(ref SitesInterp[k, w]); if (v > 0) sites.Add((v, $" {DkName(k)}/{(X64Why)w}={v}")); }
            foreach (var s in sites.OrderByDescending(x => x.N)) sb.Append(s.T);
            if (sites.Count == 0) sb.Append(" none");
            sb.AppendLine();
            sb.Append($"x86 x64 run: entries {RunEntries}, leaves {RunLeaves}, interpreter steps {RunSteps} ({RunStepsAtEntry} at a block's entry), helper calls {RunHelpers} (faults {RunHelperFails}, leaves {RunHelperLeaves}), prologue declines {RunSpecFails}, legacy exits {RunLegacy}, regions under X86_X64MINNATIVE {Interlocked.Read(ref RegionsUnderMin)}");
            sb.Append("; interpreter steps by kind and reason:");
            var runs = new List<(long N, string T)>();
            for (int k = 0; k < 256; k++) for (int w = 1; w < (int)X64Why.Count; w++) { long v = RunInterp[k, w]; if (v > 0) runs.Add((v, $" {DkName(k)}/{(X64Why)w}={v}")); }
            foreach (var s in runs.OrderByDescending(x => x.N).Take(40)) sb.Append(s.T);
            if (runs.Count == 0) sb.Append(" none");
            { long kb = 0; for (int k = 0; k < 256; k++) kb += RunInterp[k, (int)X64Why.KnownBad];
              if (CondCheck) { sb.AppendLine(); sb.Append(kb == 0 ? "x86 x64 X86_X64COND=check: 0 uses of stale flag knowledge" : $"*** x86 x64 X86_X64COND=check: {kb} uses of STALE FLAG KNOWLEDGE (KnownBad above, by the CONSUMER's kind): a flag producer earlier in those blocks wrote the record on some paths only without c.FlagsTouched() (contract 5). WITHOUT the check these would have been WRONG RESULTS ***"); } }
            if (CountOn)
            {
                long tot = 0; for (int k = 0; k < 512; k++) tot += NativeDone[k];
                sb.AppendLine();
                sb.Append($"x86 x64 native instructions run (X86_X64COUNT): {tot}; interpreter steps from blocks {RunSteps}; native share of the two {(tot + RunSteps == 0 ? 0 : 100.0 * tot / (tot + RunSteps)):F2}%; by kind (/m: with a ModRM memory operand):");
                foreach (var (k, v) in Enumerable.Range(0, 512).Select(k => (k, v: NativeDone[k])).Where(x => x.v > 0).OrderByDescending(x => x.v)) sb.Append($" {DkName(k & 255)}{(k >= 256 ? "/m" : "")}={v}");
            }
            return sb.ToString();
        }

        // ---------------------------------------------------------------------------------------------------------------- blocks
        /// <summary>What the dispatcher (and a helper) knows about a compiled block.</summary>
        internal sealed partial class BlockInfo   // W3-S6 (partial: the 16-bit Ip span, X64Backend.Hard.cs)
        {
            public nint Native; public int Bytes;
            /// <summary>Offset of the native entry of instruction k.</summary>
            public int[] Entry = Array.Empty<int>();
            internal Dictionary<uint, int>? ReachIx;   // W3-S3 (X86_X64RESUME=2: IpRel -> instruction, made on first use)
            /// <summary>Pas[k] + D[k]: the Ip of instruction k is XIpD + IpRel[k]; NextRel[k] = the same for the address after it.</summary>
            public uint[] IpRel = Array.Empty<uint>(), NextRel = Array.Empty<uint>();
            /// <summary>The Ip of instruction k / of the address after it in the current run (helpers: the IL's IpAt).</summary>
            public uint Ip(I386 cpu, int k) => *(uint*)((byte*)cpu._hAddr + XIpD) + IpRel[k];
            public uint NextIp(I386 cpu, int k) => *(uint*)((byte*)cpu._hAddr + XIpD) + NextRel[k];
            public int[] Cost = Array.Empty<int>();
            public JitRegion R = null!;
            public SegSpec? Spec;
            public int Slot;
            public byte[]? S1Rem; public int[]? S1Pre, S1Head; public BlockInfo? S1Twin;   // W3-S1 (X86_X64RUNS: per entry, the native instructions left in its run / lane Flow's chain entry)
            public DEntry Ins(int k) => R.Ins[k];
            public uint Pa(int k) => R.Pas[k];
            /// <summary>After a helper that may have written guest memory: is this block's code unchanged? (as the IL's JCodeSame)</summary>
            public bool CodeSame(I386 cpu) => cpu.JCodeSame();
        }

        private BlockInfo?[] _blocks = new BlockInfo?[1024];
        private readonly Stack<int> _freeSlots = new();
        private int _slotTop = 1;   // (slot 0 is never used: Handle 0 = none)
        private readonly object _slotLock = new();

        private int SlotFor(BlockInfo b)
        {
            lock (_slotLock)
            {
                int s = _freeSlots.Count > 0 ? _freeSlots.Pop() : _slotTop++;
                if (s >= _blocks.Length) { var nb = new BlockInfo?[_blocks.Length * 2]; Array.Copy(_blocks, nb, _blocks.Length); Volatile.Write(ref _blocks, nb); }
                b.Slot = s; Volatile.Write(ref _blocks[s], b);
                return s;
            }
        }

        // ---------------------------------------------------------------------------------------------------------------- handlers
        /// <summary>An emitter: contract 1.</summary>
        internal delegate bool Emitter(Ctx c);
        private readonly Emitter?[] _emit = new Emitter?[256];
        private readonly nint[] _helpers = new nint[256];   // delegate*<I386, BlockInfo, int, ref long, int>
        private readonly X64Runtime? _rt;
        private readonly bool _isShared, _gated;
        public long Compiles, RunsBadEntry, Released;
        private int _installErrors;

        public X64Backend() : this(X64Rt.Shared) { _isShared = true; }
        /// <summary>(Tests: a backend over its own runtime, or over none.)</summary>
        internal X64Backend(X64Runtime? rt)
        {
            _rt = rt; _gated = rt != null && rt.Gated;
            RegisterAlu(); RegisterAlu2(); RegisterMem(); RegisterStr(); RegisterFlow(); RegisterFpu();
            RegisterReach();   // W3-S3
            RegisterForms();   // W3-B2 (FORMS7)
            // The run report's lane lines: X64Rt's registry (lane C1-core; see X64Rt.AddSummary for why no order of lanes can loop). Join W4: the
            // lines the W3 join had put behind X64Rt.Extra are registry sources now, in the same order (core, str, fpu, reach, the join's own
            // line, hard, s1); a source that returns "" prints nothing. A new lane calls X64Rt.AddSummary("name", fn) from its own Register*.
            X64Rt.AddSummary("core", FormSummary); X64Rt.AddSummary("str", StrSummary); X64Rt.AddSummary("fpu", FpuSummary);
            X64Rt.AddSummary("reach", () => ReachSummary().TrimStart('\r', '\n'));   // W3-S3 ("" without X86_X64COUNT)
            X64Rt.AddSummary("forms", () => FormsSummary().TrimStart('\r', '\n'));   // W3-B2 ("" without X86_X64COUNT or the lane's switches)
            X64Rt.AddSummary("w3join", () => CountOn ? $"x86 x64 w3 join: resumes after a step: link {W3N[0]}, reach-after-link {W3N[1]} (leave sync {(W3LeaveSync ? 1 : 0)})" : "");
            X64Rt.AddSummary("hard", HardSummary); X64Rt.AddSummary("s1", S1Summary);   // W3-S6, W3-S1
            X64Rt.AddSummary("refill", RefillSummary);   // lane REFILL
            X64Rt.AddSummary("t0", () => T0Summary().TrimStart('\r', '\n'));   // P200 T0 probe ("" without X86_X64T0PROBE; came in with join W5's merge of x64-COLDI3)
            if (rt != null && HardFull == 2) rt.Arena.Fit = true;   // W3-S6
        }

        // the emitter lanes' hooks: each registers its Kinds with Register(kind, handler) in its own file
        partial void RegisterAlu();
        partial void RegisterAlu2();
        partial void RegisterMem();
        partial void RegisterStr();
        partial void RegisterFlow();
        partial void RegisterFpu();
        partial void RegisterReach();   // W3-S3
        partial void RegisterForms();   // W3-B2
        /// <summary>Lane Flow: mark more instructions as jump targets inside the region (c.MarkJoin(pa)) before anything is emitted.</summary>
        partial void MarkJoinsFlow(Ctx c);

        internal void Register(int kind, Emitter e) { if (_emit[kind] != null) throw new InvalidOperationException($"x64: two emitters for DEntry Kind {kind}"); _emit[kind] = e; }
        /// <summary>Register a helper (contract 7) under an id 1..255 of your lane's range: Alu 1-31, Alu2 32-63, Mem 64-95, Str 96-127, Flow 128-159, Fpu 160-223, Forms 224-239.</summary>
        internal void RegisterHelper(int id, delegate*<I386, BlockInfo, int, ref long, int> h)
        {
            if (id <= 0 || id > 255) throw new ArgumentOutOfRangeException(nameof(id));
            if (_helpers[id] != 0) throw new InvalidOperationException($"x64: two helpers with id {id}");
            _helpers[id] = (nint)h;
        }

        public JitBackendKind Kind => JitBackendKind.X64;
        public string Name => "x64";
        public bool Available => _rt != null && (!_isShared || X64Rt.WhyUnavailable == null);
        public string? WhyUnavailable => Available ? null : X64Rt.WhyUnavailable ?? "the native runtime did not start";
        /// <summary>Machine-code bytes per region. Generous: the arena, not the host JIT, is the limit here.</summary>
        public int SizeMax => 1 << 20;

        // ================================================================================================================ Ctx
        /// <summary>What a handler gets (contract 1-8). One per Compile; the fields move on with each instruction.</summary>
        internal sealed partial class Ctx
        {
            public readonly X64Backend Be;
            public readonly X64Asm A = new();
            public readonly JitRegion R;
            public readonly X64Runtime Rt;
            /// <summary>The CPU the region is compiled for: ONLY what is fixed for its life may be read (never registers, memory, the TLB).</summary>
            public readonly I386? Cpu;
            /// <summary>The instruction being emitted, its decoded form, its physical address and the address after it.</summary>
            public int K; public DEntry E; public uint Pa, Pe;
            /// <summary>The instruction has a ModRM memory operand.</summary>
            public bool Mem => DcHasModrm(E.Kind) && E.Mod != 3;
            /// <summary>The region's segment specialisation (bases / limits as constants, checked by the dispatcher before every entry), or null.</summary>
            public SegSpec? Spec => R.Spec;

            public const X64R T0 = X64Map.T0, T1 = X64Map.T1, T2 = X64Map.T2, T3 = X64Map.T3, State = X64Map.State;

            // ---- region tables
            internal readonly int N;
            internal readonly int[] B;            // label of instruction k's body
            internal readonly uint[] D;           // Ip offset of instruction k (its Ip relative to the entry's = Pas[k] + D[k])
            internal readonly int[] Cost;
            internal readonly bool[] Join, EntryStub;
            internal readonly Dictionary<uint, int> Index = new();
            internal readonly List<(int Label, int K, X64Why Why, uint NextRel, int Kind)> Cold = new();   // Kind 0: step, 1: leave
            private readonly Dictionary<(int, X64Why), int> _restart = new();
            internal int Native, OutOfLine;
            /// <summary>The instruction ended itself (an edge, a helper, an interpreter site): the core adds no fall-through edge.</summary>
            internal bool Ended;
            /// <summary>Control falls natively from this instruction into the next one (the flag knowledge may be kept).</summary>
            internal bool Fell;
            /// <summary>The reason a memory service said no (for `return c.Interp(c.MemWhy)`).</summary>
            public X64Why MemWhy = X64Why.MemShape;
            private X64Why _interpWhy; private bool _stubExit;

            // ---- what the core knows about the lazy-flag record at this point (along a fall-through path only)
            internal enum Kn : byte { None, Sub, Add, Logic }
            internal Kn Known; internal int KnownBits;
            /// <summary>The instruction that made the known record; a handler used the knowledge (so every entry after the producer up to here must not run natively).</summary>
            internal int KnownFrom; private bool _usedKnown;

            internal Ctx(X64Backend be, I386? cpu, JitRegion r, X64Runtime rt)
            {
                Be = be; Cpu = cpu; R = r; Rt = rt; N = r.Count;
                B = new int[N]; D = new uint[N]; Cost = new int[N]; Join = new bool[N]; EntryStub = new bool[N];
                int[]? xc = r.ExtraCost ?? cpu?.JitCosts(r.Pas, r.Ins, r.CodeBytes!, r.CodeAt!, r.CodeLen!);   // (from the region's copy of its code, never from RAM: this may be a compiler thread)
                for (int k = 0; k < N; k++)
                {
                    Index[r.Pas[k]] = k;
                    D[k] = r.Sup != null ? r.Sup.D[k] : 0u - r.Start;
                    Cost[k] = 1 + (xc != null ? xc[k] : 0);   // (as the IL's cost[k])
                }
            }

            // ---------------------------------------------------------------------------------------------------- registers
            /// <summary>The host register of guest register n (32 / 16-bit; and the low byte of 0..3).</summary>
            public static X64R G(int n) => X64Map.Guest[n & 7];
            /// <summary>Guest register n of `bits`, zero-extended, into dst (a temporary). 8 bits: n = 0..3 AL CL DL BL, 4..7 AH CH DH BH.</summary>
            public void LoadG(int bits, X64R dst, int n)
            {
                if (bits == 32) A.MovRR(4, dst, G(n));
                else if (bits == 16) A.MovzxRR(4, dst, 2, G(n));
                else if (n < 4) A.MovzxRR(4, dst, 1, G(n));
                else { A.MovzxRR(4, dst, 2, G(n - 4)); A.ShiftRI(X64Sh.Shr, 4, dst, 8); }   // (changes the host flags)
            }
            /// <summary>Guest register n of `bits` = the low bits of src (a temporary, not a guest register's own host register for 8-bit
            /// high halves). 16 / 8 bits leave the rest of the register, as SReg. No host flags change.</summary>
            public void StoreG(int bits, int n, X64R src)
            {
                if (bits == 32) A.MovRR(4, G(n), src);
                else if (bits == 16) A.MovRR(2, G(n), src);
                else if (n < 4) A.MovRR(1, G(n), src);
                else if (Mut == 4) A.MovRR(1, G(n - 4), src);   // (planted defect 4)
                else { A.XchgLH(n - 4); A.MovRR(1, G(n - 4), src); A.XchgLH(n - 4); }
            }

            // ---------------------------------------------------------------------------------------------------- Ip
            /// <summary>The Ip of this instruction / of the address after it, relative to XIpD (the Ip itself = [State + XIpD] + this).</summary>
            public uint IpRel => Pa + D[K];
            public uint NextRel => Pe + D[K];
            /// <summary>The same for any physical address reached from this instruction (a jump target).</summary>
            public uint RelOf(uint pa) => pa + D[K];
            /// <summary>dst = the Ip of relative value rel (as the IL's IpAt): for a CALL's return address.</summary>
            public void LoadIp(X64R dst, uint rel) { A.MovRM(4, dst, St(XIpD)); if (rel != 0) A.Lea(4, dst, new X64M(dst, unchecked((int)rel))); }

            // ---------------------------------------------------------------------------------------------------- fallback
            /// <summary>The whole instruction through the interpreter (contract 1). Always `return c.Interp(why);`.</summary>
            public bool Interp(X64Why why = X64Why.Declined) { _interpWhy = why == X64Why.None ? X64Why.Declined : why; return false; }
            /// <summary>The label a failed guard jumps to (contract 2): leave before this instruction, the interpreter runs it.</summary>
            public int Restart(X64Why why = X64Why.Guard)
            {
                if (!_restart.TryGetValue((K, why), out int l)) { l = A.NewLabel(); _restart[(K, why)] = l; Cold.Add((l, K, why, 0, 0)); }
                return l;
            }
            /// <summary>jcc -> Restart(why). With X86_X64GUARD=force the guard always fails (an unconditional jump follows the test).</summary>
            public void GuardJcc(X64Cc failWhen, X64Why why = X64Why.Guard)
            {
                A.Jcc(failWhen, Restart(why));
                if (GuardForce) A.Jmp(Restart(X64Why.Forced));
            }
            /// <summary>Is this named form on X86_X64DENY? (contract 8)</summary>
            public bool Denied(string form) => X64Rt.Deny.Name(form);

            // ---------------------------------------------------------------------------------------------------- flags
            private void FlagField(int ofs, int bits, X64R reg)
            {
                if (bits == 32) { A.MovMR(4, St(ofs), reg); return; }
                A.MovsxRR(4, T2, bits == 8 ? 1 : 2, reg); A.MovMR(4, St(ofs), T2);
            }
            /// <summary>CcSrc1 = Sext(bits, reg). reg: a 32-bit register name whose low `bits` hold the value (not T2 for bits &lt; 32... T2 is fine: it is read before it is written).</summary>
            public void FlagSrc1(int bits, X64R reg) => FlagField(HotState.OfsCcSrc1, bits, reg);
            public void FlagSrc2(int bits, X64R reg) => FlagField(HotState.OfsCcSrc2, bits, reg);
            public void FlagDst(int bits, X64R reg) => FlagField(HotState.OfsCcDst, bits, reg);
            public void FlagDst2(int bits, X64R reg) => FlagField(HotState.OfsCcDst2, bits, reg);
            /// <summary>A field = a constant (an immediate operand): the value is stored as given (sign-extend it yourself, as Sext).</summary>
            public void FlagSrc1(uint v) => A.MovMI(4, St(HotState.OfsCcSrc1), unchecked((int)v));
            public void FlagSrc2(uint v) => A.MovMI(4, St(HotState.OfsCcSrc2), unchecked((int)v));
            public void FlagDst(uint v) => A.MovMI(4, St(HotState.OfsCcDst), unchecked((int)v));
            public void FlagDst2(uint v) => A.MovMI(4, St(HotState.OfsCcDst2), unchecked((int)v));
            /// <summary>CcOp = op, CcMask = mask: the record is complete (the fields were stored before). `bits`: the operand size of the
            /// producer. The core remembers SUB / ADD with all six flags lazy and AND / OR / XOR with the five of LOGIC, for c.Cond.</summary>
            public void FlagOp(Cc op, uint mask, int bits)
            {
                A.MovMI(4, St(HotState.OfsCcOp), (int)op); A.MovMI(4, St(HotState.OfsCcMask), unchecked((int)mask));
                Known = op == Cc.SUB && mask == ALL ? Kn.Sub : op == Cc.ADD && mask == ALL ? Kn.Add : op is Cc.AND or Cc.OR or Cc.XOR && mask == LOGIC ? Kn.Logic : Kn.None;
                if (Mut == 1 && Known == Kn.Logic) Known = Kn.Sub;   // (planted defect 1)
                KnownBits = bits; KnownFrom = K;
            }
            /// <summary>The handler changed Flags or the record without FlagOp (or does not know what a helper did).</summary>
            public void FlagsTouched() => Known = Kn.None;
            /// <summary>The operands of a lazy-flag field, for handlers that need to read the record (ADC's CF ...): [State + HotState.OfsXxx].</summary>
            public static X64M FlagMem(int hotStateOfs) => St(hotStateOfs);

            /// <summary>X86_X64COND=check: is the record in memory what the core believes (Known)? No -> Restart(KnownBad). Clobbers T2 and the host flags.</summary>
            private void CheckKnown(Kn kn)
            {
                if (!CondCheck) return;
                int bad = Restart(X64Why.KnownBad);
                A.AluMI(X64Alu.Cmp, 4, St(HotState.OfsCcMask), unchecked((int)(kn == Kn.Logic ? LOGIC : ALL))); A.Jcc(X64Cc.NE, bad);
                if (kn == Kn.Logic) { A.MovRM(4, T2, St(HotState.OfsCcOp)); A.AluRI(X64Alu.Sub, 4, T2, (int)Cc.AND); A.AluRI(X64Alu.Cmp, 4, T2, 2); A.Jcc(X64Cc.A, bad); }
                else { A.AluMI(X64Alu.Cmp, 4, St(HotState.OfsCcOp), (int)(kn == Kn.Sub ? Cc.SUB : Cc.ADD)); A.Jcc(X64Cc.NE, bad); }
            }

            /// <summary>
            /// Guest condition cc (0..15: O NO B AE E NE BE A S NS P NP L GE LE G) into the host flags (contract 5). True: branch on
            /// <paramref name="host"/> (jcc / setcc / cmovcc). False: not available for this cc here; `return c.Interp(X64Why.Flags)`.
            /// Call it BEFORE the instruction's first guest-visible write: it may contain a guard (-> c.Restart(Flags)).
            ///  - The producer is known (a SUB / CMP, an ADD, or an AND / OR / XOR / TEST made with FlagOp earlier on the same fall-through
            ///    path): the same sized host operation is repeated on the stored fields; all sixteen conditions. A block entered AT such
            ///    an instruction, or between the producer and it, interprets that instruction (those entries are stubs; counted).
            ///  - Not known: tested at run time as the IL emitter's CondTop does. ZF / SF conditions (E NE S NS): always (CcDst when the
            ///    flag is lazy, else Flags). B AE BE A L GE LE G: when the record is a SUB or a logic operation with the needed flags
            ///    lazy, else the guard fails and the interpreter runs the instruction. O NO P NP: false.
            /// X86_X64COND=dyn uses the run-time form everywhere (to find a handler that forgot FlagsTouched).
            /// Clobbers T2 and the host flags.
            /// </summary>
            public bool Cond(int cc, out X64Cc host)
            {
                cc &= 15; host = (X64Cc)cc;
                int sz = KnownBits / 8;
                var kn = CondDyn ? Kn.None : Known;
                if (kn != Kn.None) CheckKnown(kn);
                switch (kn)
                {
                    case Kn.Sub: A.MovRM(4, T2, St(HotState.OfsCcSrc1)); A.AluRM(X64Alu.Cmp, sz, T2, St(HotState.OfsCcSrc2)); _usedKnown = true; return true;
                    case Kn.Add: A.MovRM(4, T2, St(HotState.OfsCcSrc1)); A.AluRM(X64Alu.Add, sz, T2, St(HotState.OfsCcSrc2)); _usedKnown = true; return true;
                    case Kn.Logic: A.AluMI(X64Alu.Cmp, 4, St(HotState.OfsCcDst), 0); _usedKnown = true; return true;
                }
                if (cc is 4 or 5 or 8 or 9)
                {   // ZF / SF: lazy -> from CcDst (every lazy operation: ZF = CcDst == 0, SF = its bit 31), else the bit in Flags. T2 != 0 = set
                    uint flag = cc < 8 ? ZF : SF;
                    int lazy = A.NewLabel(), done = A.NewLabel();
                    A.TestMI(4, St(HotState.OfsCcMask), unchecked((int)flag)); A.Jcc(X64Cc.NE, lazy, true);
                    A.MovRM(4, T2, St(HotState.OfsFlags)); A.AluRI(X64Alu.And, 4, T2, unchecked((int)flag)); A.Jmp(done, true);
                    A.Bind(lazy);
                    A.MovRM(4, T2, St(HotState.OfsCcDst));
                    if (cc < 8) { A.AluRI(X64Alu.Cmp, 4, T2, 1); A.AluRR(X64Alu.Sbb, 4, T2, T2); }   // (-1 when CcDst == 0)
                    else A.ShiftRI(X64Sh.Shr, 4, T2, Mut == 5 ? 30 : 31);   // (30: planted defect 5)
                    A.Bind(done);
                    A.TestRR(4, T2, T2);
                    host = (cc & 1) == 0 ? X64Cc.NE : X64Cc.E;
                    return true;
                }
                if (cc is 0 or 1 or 10 or 11) { if (!ReachCondOn) return false; ReachCondCall(this); return true; }   // W3-S3 (X86_X64CONDS: the shared flags routine)
                {
                    uint need = (cc >> 1) switch { 1 => CF, 3 => CF | ZF, 6 => SF | OF, _ => ZF | SF | OF };
                    int notSub = A.NewLabel(), done = A.NewLabel();
                    int slow = ReachCondOn ? A.NewLabel() : -1;   // W3-S3 (X86_X64CONDS: what the two guards below sent to the interpreter goes to the shared flags routine)
                    A.MovRM(4, T2, St(HotState.OfsCcMask)); A.AluRI(X64Alu.And, 4, T2, unchecked((int)need)); A.AluRI(X64Alu.Cmp, 4, T2, unchecked((int)need));
                    if (slow >= 0) A.Jcc(X64Cc.NE, slow, true); else   // W3-S3
                    GuardJcc(X64Cc.NE, X64Why.Flags);
                    A.AluMI(X64Alu.Cmp, 4, St(HotState.OfsCcOp), (int)Cc.SUB); A.Jcc(X64Cc.NE, notSub, true);
                    A.MovRM(4, T2, St(HotState.OfsCcSrc1)); A.AluRM(X64Alu.Cmp, 4, T2, St(HotState.OfsCcSrc2)); A.Jmp(done, true);   // (sign-extended operands: these eight conditions are the sized ones)
                    A.Bind(notSub);
                    A.MovRM(4, T2, St(HotState.OfsCcOp)); A.AluRI(X64Alu.Sub, 4, T2, (int)Cc.AND); A.AluRI(X64Alu.Cmp, 4, T2, 2);
                    if (slow >= 0) A.Jcc(X64Cc.A, slow, true); else   // W3-S3
                    GuardJcc(X64Cc.A, X64Why.Flags);
                    A.AluMI(X64Alu.Cmp, 4, St(HotState.OfsCcDst), 0);                                                               // (logic: CF = OF = 0, ZF / SF of the result)
                    if (slow >= 0) { A.Jmp(done, true); A.Bind(slow); ReachCondCall(this); }   // W3-S3
                    A.Bind(done);
                    return true;
                }
            }

            /// <summary>
            /// dst (a temporary other than T2, or T2 itself) = the guest's CF, 0 or 1 (for INC / DEC, which keep it, ADC / SBB, RCL ...).
            /// A guard like Cond: call it before the first guest-visible write. Known producer: computed; else at run time: Flags bit 0
            /// when CF is not lazy, the operands when the record is a SUB / ADD / logic operation, else the guard fails (the interpreter
            /// runs the instruction). Clobbers T2 and the host flags.
            /// </summary>
            public void LoadCF(X64R dst)
            {
                int sz = KnownBits / 8;
                var kn = CondDyn ? Kn.None : Known;
                if (kn != Kn.None) CheckKnown(kn);
                if (kn == Kn.Logic) { A.AluRR(X64Alu.Xor, 4, dst, dst); _usedKnown = true; return; }
                if (kn is Kn.Sub or Kn.Add)
                {
                    A.MovRM(4, T2, St(HotState.OfsCcSrc1)); A.AluRM(kn == Kn.Sub ? X64Alu.Cmp : X64Alu.Add, sz, T2, St(HotState.OfsCcSrc2));
                    A.AluRR(X64Alu.Sbb, 4, dst, dst); A.Grp3R(3, 4, dst); _usedKnown = true; return;   // sbb: -CF; neg: CF
                }
                int lazy = A.NewLabel(), notSub = A.NewLabel(), notAdd = A.NewLabel(), have = A.NewLabel();
                A.TestMI(4, St(HotState.OfsCcMask), (int)CF); A.Jcc(X64Cc.NE, lazy, true);
                A.MovRM(4, T2, St(HotState.OfsFlags)); A.BtRI(4, 4, T2, 0); A.Jmp(have, true);                                        // bt: host CF = bit 0
                A.Bind(lazy);
                A.AluMI(X64Alu.Cmp, 4, St(HotState.OfsCcOp), (int)Cc.SUB); A.Jcc(X64Cc.NE, notSub, true);
                A.MovRM(4, T2, St(HotState.OfsCcSrc1)); A.AluRM(X64Alu.Cmp, 4, T2, St(HotState.OfsCcSrc2)); A.Jmp(have, true);       // SUB: Src1 < Src2
                A.Bind(notSub);
                A.AluMI(X64Alu.Cmp, 4, St(HotState.OfsCcOp), (int)Cc.ADD); A.Jcc(X64Cc.NE, notAdd, true);
                A.MovRM(4, T2, St(HotState.OfsCcDst)); A.AluRM(X64Alu.Cmp, 4, T2, St(HotState.OfsCcSrc2)); A.Jmp(have, true);        // ADD: Dst < Src2
                A.Bind(notAdd);
                A.MovRM(4, T2, St(HotState.OfsCcOp)); A.AluRI(X64Alu.Sub, 4, T2, (int)Cc.AND); A.AluRI(X64Alu.Cmp, 4, T2, 2);
                int slowCF = ReachCondOn ? A.NewLabel() : -1;   // W3-S3 (X86_X64CONDS: the shared flags routine gives the carry)
                if (slowCF >= 0) A.Jcc(X64Cc.A, slowCF, true); else   // W3-S3
                GuardJcc(X64Cc.A, X64Why.Flags);
                A.Clc();                                                                                                              // logic: 0
                if (slowCF >= 0) { A.Jmp(have, true); A.Bind(slowCF); ReachCondCall(this); }   // W3-S3
                A.Bind(have);
                A.AluRR(X64Alu.Sbb, 4, dst, dst); A.Grp3R(3, 4, dst);
            }

            /// <summary>
            /// After a CMP / TEST wrote the record (FlagDst + FlagOp): the interpreter's TryJcc8. When the bytes after the instruction are
            /// JZ / JNZ rel8 (DEntry.Folds) and the jump is taken, it is part of this instruction (one clock unit, one step), with the
            /// spin skip when it jumps to itself. <paramref name="pure"/>: the compare read only registers or plain RAM (true for every
            /// operand a native handler gets: a register, or a memory operand that passed c.MemOperand).
            /// </summary>
            public void Fold(bool pure = true)
            {
                if (RunsOn) { S1Fold(pure); return; }   // W3-S1
                if (!E.Folds) return;
                int notTaken = A.NewLabel();
                A.AluMI(X64Alu.Cmp, 4, St(HotState.OfsCcDst), 0);
                A.Jcc((E.FoldNb & 1) != 0 ? X64Cc.E : X64Cc.NE, notTaken);   // (74 JZ: taken when CcDst == 0; 75 JNZ: when != 0)
                uint tg = Pe + 2 + E.FoldRel;
                if (tg == Pa && pure)
                {   // spin: if (st > 1) { cyc += st - 1; st = 1; }
                    int noSpin = A.NewLabel();
                    A.MovRM(4, T2, St(XSteps)); A.AluRI(X64Alu.Cmp, 4, T2, 1); A.Jcc(X64Cc.LE, noSpin, true);
                    A.AluRI(X64Alu.Sub, 4, T2, 1); A.AluMR(X64Alu.Add, 8, St(XCycle), T2); A.MovMI(4, St(XSteps), 1);
                    A.Bind(noSpin);
                }
                Edge(tg, false);
                A.Bind(notTaken);
            }

            // ---------------------------------------------------------------------------------------------------- edges
            /// <summary>Lane Flow, in MarkJoinsFlow: instruction at pa may be jumped to from inside the region.</summary>
            public void MarkJoin(uint pa) { if (Index.TryGetValue(pa, out int j)) Join[j] = true; }

            private bool InRegion(uint target, out int j) => Index.TryGetValue(target, out j) && (target >> 12) == (Pa >> 12) && D[j] == D[K];

            /// <summary>The instruction is done on this path: count it (X86_X64COUNT), the clock, the budget. Leaves the host flags of
            /// `sub [XSteps], 1` (LE = the budget is used up).</summary>
            private void Commit()
            {
                if (RunsOn) { S1Commit(true); return; }   // W3-S1
                if (CountOn) { A.MovRI64(T2, (long)(NativeDone + E.Kind + (Mem ? 256 : 0))); A.IncM(8, new X64M(T2)); }
                if (S1Probe != 0) S1ProbeCode();   // W3-S1 (ceiling test, default off)
                A.AluMI(X64Alu.Add, 8, St(XCycle), Cost[K] + (Mut == 2 && E.Kind == DK_LEA ? 1 : 0));   // (+: planted defect 2)
                A.AluMI(X64Alu.Sub, 4, St(XSteps), 1);
            }
            private void LeaveCode(uint nextRel)
            {
                A.MovRI(4, X64Map.ExitArg0, IpRel); A.MovRI(4, X64Map.ExitArg1, nextRel); A.MovRI(4, X64Map.ExitCode, XC_LEAVE); A.JmpTo(Rt.ExitStub);
            }
            /// <summary>After this instruction, on to physical address target: inside the region when it is one of its instructions on
            /// this page (a fall-through: the next one; a jump: a marked join) and the budget allows, else out.</summary>
            private void Edge(uint target, bool fall)
            {
                if (R.C16 && !fall) HardC16Wrap(target);   // W3-S6 (a jump in 16-bit code: the target Ip is masked to 16 bits)
                if (RunsOn) { S1Edge(target, fall); return; }   // W3-S1
                if (LinkCfg.Fall && LinkEdge(target, fall)) return;   // W3-S4-link: X86_X64LINK=fall
                Commit();
                if (InRegion(target, out int j) && (fall && j == K + 1 || Join[j]))
                {
                    int leave = A.NewLabel(); Cold.Add((leave, K, X64Why.None, target + D[K], 1));
                    A.Jcc(Mut == 3 ? X64Cc.L : X64Cc.LE, leave);   // (L: planted defect 3)
                    if (fall && j == K + 1) Fell = true; else A.Jmp(B[j]);
                }
                else LeaveCode(target + D[K]);
            }
            /// <summary>A conditional edge (contract 6): when the host condition `taken` holds, this instruction ends and control goes to
            /// physical address targetPa; else the code goes on after it.</summary>
            public void Branch(X64Cc taken, uint targetPa)
            {
                if (RunsOn && S1Branch(taken, targetPa)) return;   // W3-S1
                int nt = A.NewLabel();
                A.Jcc((X64Cc)((int)taken ^ 1), nt);
                Edge(targetPa, false);
                A.Bind(nt);
            }
            /// <summary>An unconditional edge to physical address targetPa; ends the instruction.</summary>
            public void JumpTo(uint targetPa) { Edge(targetPa, false); Ended = true; }
            /// <summary>Leave after this instruction with NextIp = the 32-bit value in `nextIp` (any register but T2); ends the instruction.</summary>
            public void LeaveDyn(X64R nextIp)
            {
                if (nextIp == T2) throw new ArgumentException("x64: LeaveDyn's register must not be T2");
                if (RunsOn) S1Commit(false); else   // W3-S1
                Commit();
                A.MovRR(4, X64Map.ExitArg1, nextIp); A.MovRI(4, X64Map.ExitArg0, IpRel); A.MovRI(4, X64Map.ExitCode, XC_LEAVE_IP); A.JmpTo(Rt.ExitStub);
                Ended = true;
            }
            /// <summary>Leave after this instruction (NextIp = the address after it); ends the instruction.</summary>
            public void LeaveAfter() { if (RunsOn) S1Commit(false); else /* W3-S1 */ Commit(); LeaveCode(NextRel); Ended = true; }

            /// <summary>
            /// The instruction's work is done by helper `id` in C# (contract 7). Everything the helper needs is in the DEntry and the CPU
            /// state (the guest registers are in HotState.R when it runs). Ends the instruction: on HOk the block goes on with the next one.
            /// </summary>
            public void Helper(int id)
            {
                if ((uint)id > 255 || Be._helpers[id] == 0) throw new InvalidOperationException($"x64: helper {id} is not registered");
                int after = A.NewLabel();
                if (RunsOn) S1Before(false);   // W3-S1
                A.LeaRip(X64Map.ExitArg0, after); A.MovRI(4, X64Map.ExitArg1, K | id << 16); A.MovRI(4, X64Map.ExitCode, XC_HELPER); A.JmpTo(Rt.ExitStub);
                A.Bind(after);   // (the dispatcher counted the clock and the step, and checked the budget)
                if (CountOn) { A.MovRI64(T2, (long)(NativeDone + E.Kind + (Mem ? 256 : 0))); A.IncM(8, new X64M(T2)); }
                Known = Kn.None;
                if (InRegion(Pe, out int j) && j == K + 1) Fell = true; else if (InRegion(Pe, out j) && Join[j]) A.Jmp(B[j]); else LeaveCode(NextRel);
                Ended = true;
            }

            /// <summary>(Seam compatibility: lane L2's X86_X64STUB handler calls c.Exit(JIT_DECLINE). An emitter lane never calls this.)</summary>
            public void Exit(int code)
            {
                if (code != JIT_DECLINE) throw new InvalidOperationException("x64: Ctx.Exit is only the seam test's decline; use the edge services");
                _stubExit = true;
            }

            // ---------------------------------------------------------------------------------------------------- the walk
            internal void EmitRegion()
            {
                var r = R;
                A.I32(N); for (int k = 0; k < N; k++) A.I32(0);
                A.Align(16, 0);
                for (int k = 0; k < N; k++) B[k] = A.NewLabel();
                for (int k = 0; k < N; k++)
                {
                    var e = r.Ins[k]; uint pe = r.Pas[k] + e.Len;
                    if (e.Kind is DK_JCC or DK_JMP) MarkJoin(pe + e.Imm);
                    if (e.Folds) MarkJoin(pe + 2 + e.FoldRel);
                    if (Index.TryGetValue(pe, out int nx) && nx != k + 1) Join[nx] = true;   // (the next instruction by address is elsewhere in the list)
                }
                Be.MarkJoinsFlow(this);
                bool fell = false;
                var list = r.Start == ListAt ? new List<(int K, int At)>() : null;
                for (int k = 0; k < N; k++)
                {
                    K = k; E = r.Ins[k]; Pa = r.Pas[k]; Pe = Pa + E.Len;
                    if (RunsOn) S1Start(k, fell); else   // W3-S1
                    A.Bind(B[k]);
                    int dosAt = A.Length;   // W3B-B1-dos (X86_X64DOS=sizes)
                    list?.Add((k, A.Length));
                    if (!fell || Join[k]) Known = Kn.None;
                    Ended = false; Fell = false; _interpWhy = X64Why.None; MemWhy = X64Why.MemShape;
                    int kind = E.Kind;
                    X64Why w = X64Why.None;
                    // W3B-B1-dos (X86_X64DOS=shd). Fix pass (review finding 3): offered only when the core's own Deny / Only tests let kind INTERP through
                    bool dosNat = kind == DK_INTERP && DosCfg.Shd && !X64Rt.Deny.Kind(kind) && (Only == null || Only[kind]) && DosEmitInterp(this);
                    if (dosNat) { }
                    else if (kind == DK_INTERP && !ReachOn && !FormsDecOn /* W3-B2 */) w = X64Why.InterpForm;   // W3-S3 (X86_X64FORMS: lane S3's handler decodes it; what it does not know is an InterpForm site as before). Join W4: B1's native SHLD / SHRD is asked first, S3's handler gets the rest
                    else if (X64Rt.Deny.Kind(kind) || Only != null && !Only[kind]) w = X64Why.Denied;
                    else if (Be._emit[kind] == null) w = X64Why.NoEmitter;
                    else if (r.C16 && HardC16Deny(E)) w = X64Why.Declined;   // W3-S6 (16-bit regions: CALL / RET / indirect / x87 stay interpreted)
                    int knf = KnownFrom; _usedKnown = false;
                    if (w == X64Why.None && !dosNat)
                    {
                        var mk = A.Mark(); int coldMk = Cold.Count; var kn = Known; int knb = KnownBits; _stubExit = false;
                        if (!Be._emit[kind]!(this) || _stubExit)
                        {   // the handler gave up (or it is the seam test's stub): drop what it wrote, interpret the instruction
                            A.Rewind(mk); if (RunsOn) S1Rewind(); /* W3-S1 */ Cold.RemoveRange(coldMk, Cold.Count - coldMk); Known = kn; KnownBits = knb; KnownFrom = knf; _usedKnown = false; Ended = false; Fell = false;
                            foreach (var key in _restart.Keys.Where(q => q.Item1 == k).ToArray()) _restart.Remove(key);
                            if (_stubExit) OutOfLine--;   // (the seam test's stub counted it itself)
                            w = _stubExit ? X64Why.NoEmitter : _interpWhy == X64Why.None ? X64Why.Declined : _interpWhy;
                        }
                    }
                    if (w != X64Why.None)
                    {
                        if (RunsOn) S1Before(true);   // W3-S1
                        A.MovRI(4, X64Map.ExitArg0, IpRel); A.MovRI(4, X64Map.ExitArg1, k | (int)w << 16); A.MovRI(4, X64Map.ExitCode, XC_STEP); A.JmpTo(Rt.ExitStub);
                        OutOfLine++; Interlocked.Increment(ref SitesInterp[kind, (int)w]);
                        if (DosCfg.Sizes) DosSize(E, Mem, A.Length - dosAt, false);   // W3B-B1-dos
                        fell = false;
                        continue;
                    }
                    // the handler relied on what the core knows about the flag record: that is true only when the producer ran in this very
                    // run of the block, so a run may not START after the producer and before the end of this instruction: those entries
                    // interpret their instruction (counted as Flags at run time). (To do, core only: a cold copy of that stretch that tests
                    // the record at run time, instead of the interpreter.)
                    if (_usedKnown) for (int i = knf + 1; i <= k; i++) EntryStub[i] = true;
                    Native++; Interlocked.Increment(ref SitesNative[kind]);
                    if (!Ended) Edge(Pe, true);
                    if (DosCfg.Sizes) DosSize(E, Mem, A.Length - dosAt, true);   // W3B-B1-dos
                    fell = Fell;
                }
                // the cold part: restart stubs (interpret instruction k) and budget-out leaves, then the stubs of entries that must not run natively
                S1HotEnd();   // W3-S1
                int dosCold = A.Length;   // W3B-B1-dos
                var entryStub = new int[N];
                for (int k = 0; k < N; k++) if (EntryStub[k]) { entryStub[k] = A.NewLabel(); Cold.Add((entryStub[k], k, X64Why.Flags, 0, 0)); }
                foreach (var cs in Cold)
                {
                    A.Bind(cs.Label);
                    if (cs.Kind >= 2) { RfCold(cs.K, cs.Kind, cs.NextRel); continue; }   // lane REFILL (a missing TLB tag)
                    if (RunsOn) S1ColdFix(cs.Label, cs.K);   // W3-S1
                    else if (cs.Kind == 0 && FormsSlowStub(cs.K, cs.Why)) continue;   // W3-B2 (X86_X64SLOWH: a helper exit instead of the interpreter step)
                    A.MovRI(4, X64Map.ExitArg0, r.Pas[cs.K] + D[cs.K]);
                    if (cs.Kind == 0) { A.MovRI(4, X64Map.ExitArg1, cs.K | (int)cs.Why << 16); A.MovRI(4, X64Map.ExitCode, XC_STEP); }
                    else { A.MovRI(4, X64Map.ExitArg1, cs.NextRel); A.MovRI(4, X64Map.ExitCode, XC_LEAVE); }
                    A.JmpTo(Rt.ExitStub);
                }
                S1ColdEnd();   // W3-S1
                RfRoutines();   // lane REFILL (X86_X64LINEMARK)
                CpgCold();   // CPG200 hook (X86_M7CPG=2: the store sites' miss stubs; X64Backend.Mem.cs)
                A.Align(16);
                for (int k = 0; k < N; k++) A.Set32(4 + 4 * k, A.LabelPos(EntryStub[k] ? entryStub[k] : B[k]));
                S1Entries();   // W3-S1
                if (list != null) List(list);
                if (DosCfg.Sizes) { Interlocked.Add(ref DosSzCold, A.Length - dosCold); Interlocked.Add(ref DosSzHead, 4 + 4 * N + 15 & ~15); Interlocked.Add(ref DosSzTotal, A.Length); Interlocked.Increment(ref DosSzRegions); }   // W3B-B1-dos
            }

            private void List(List<(int K, int At)> at)
            {
                var sb = new System.Text.StringBuilder($"x64 list: region {R.Start:X8}, {N} instructions, {A.Length} bytes (before relocation: rel32 fields to the exit stub are 0)\n");
                for (int i = 0; i < at.Count; i++)
                {
                    int end = i + 1 < at.Count ? at[i + 1].At : A.Length; var e = R.Ins[at[i].K];
                    sb.Append($"  [{at[i].K,3}] pa {R.Pas[at[i].K]:X8} {DkName(e.Kind),-7} op {e.Op:X2} mod {e.Mod} reg {e.Reg} rm {e.Rm} bits {e.Bits}: {Convert.ToHexString(A.Span.Slice(at[i].At, end - at[i].At))}\n");
                }
                Console.Error.Write(sb.ToString());
            }
        }

        // ================================================================================================================ Compile
        public bool Compile(I386 cpu, JitRegion r, out JitBlockCode code, out JitDecline why, out int index, out int detail)
        {
            code = default; why = JitDecline.None; index = -1; detail = -1;
            if (!Available) { why = JitDecline.Unavailable; X64Rt.Count("decline-unavailable"); return false; }
            if (r.C16 && !HardC16Ok(r) /* W3-S6: X86_X64C16 */) { why = JitDecline.Shape; detail = 16; X64Rt.Count("decline-shape-16bit"); return false; }
            try
            {
                int n = r.Count;
                var c = new Ctx(this, cpu, r, _rt!);
                c.EmitRegion();
                if (MinNative > 0 && n > 0 && c.Native * 100 < MinNative * n)
                {
                    Interlocked.Increment(ref RegionsUnderMin); X64Rt.Count("decline-under-minnative");
                    why = JitDecline.Form; index = 0; detail = r.Ins[0].Kind; return false;
                }
                var a = c.A;
                int size = a.Length;
                var bi = new BlockInfo { R = r, Spec = r.Spec != null && r.Spec.Mask != 0 ? r.Spec : null, Entry = new int[n], IpRel = new uint[n], NextRel = new uint[n], Cost = c.Cost, RfSlow = c.RfSlow, Bytes = size };
                for (int k = 0; k < n; k++) { bi.IpRel[k] = r.Pas[k] + c.D[k]; bi.NextRel[k] = r.Pas[k] + r.Ins[k].Len + c.D[k]; }
                if (r.C16) HardC16Block(bi);   // W3-S6
                if (RunsOn) c.S1Info(bi);   // W3-S1
                nint at = _rt!.Install(a, out string? err);
                if (at == 0 && err == "arena full" && HardArenaFull(r, out code)) return true;   // W3-S6 (counted, LOUD; X86_X64FULL=interp / flush: a declining block instead of IL)
                if (at == 0) { why = err == "arena full" ? JitDecline.ArenaFull : JitDecline.Error; X64Rt.Count(err == "arena full" ? "arena-full" : "install-error"); if (why == JitDecline.Error && Interlocked.Increment(ref _installErrors) <= 8) Console.Error.WriteLine($"x86 x64 backend: install of region {r.Start:X8} failed: {err}"); return false; }
                bi.Native = at;
                int* tab = (int*)at;
                for (int k = 0; k < n; k++) bi.Entry[k] = tab[1 + k];
                int slot = SlotFor(bi);
                if (S1TwinOn && FlowChain == 0) bi.S1Twin = S1MakeTwin(cpu, r, bi);   // W3-S1
                code = new JitBlockCode { Backend = JitBackendKind.X64, Native = at, Handle = slot, Size = size - (4 + 4 * n + 15 & ~15), NativeInstrs = c.Native, OutOfLineInstrs = c.OutOfLine };
                Interlocked.Increment(ref Compiles);
                return true;
            }
            catch (Exception e)
            {
                why = JitDecline.Error; X64Rt.Count("compile-error");
                if (Interlocked.Increment(ref _installErrors) <= 16) Console.Error.WriteLine($"x86 x64 backend: Compile of region {r.Start:X8} threw {e.GetType().Name}: {e.Message}\n{e.StackTrace}");
                return false;
            }
        }

        public void Release(I386 cpu, in JitBlockCode code)
        {
            if (code.Native == 0 || _rt == null) return;
            int slot = (int)code.Handle;
            BlockInfo? bi;
            lock (_slotLock) { bi = (uint)slot < (uint)_blocks.Length ? _blocks[slot] : null; if (bi == null || bi.Native != code.Native) return; _blocks[slot] = null; _freeSlots.Push(slot); }
            _rt.Free(code.Native, bi.Bytes); Released++;
            if (bi.S1Twin != null) _rt.Free(bi.S1Twin.Native, bi.S1Twin.Bytes);   // W3-S1
        }

        // ================================================================================================================ Run
        /// <summary>Keeps a CPU's _tlbXaddr pinned (native code reads it through XTlbX) for as long as the CPU lives.</summary>
        private sealed class Pin { public GCHandle H; ~Pin() { if (H.IsAllocated) H.Free(); } }
        private static readonly ConditionalWeakTable<I386, Pin> _pins = new();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void FirstEntry(I386 cpu, byte* h)
        {
            var p = _pins.GetValue(cpu, c => new Pin { H = GCHandle.Alloc(c._tlbXaddr, GCHandleType.Pinned) });
            *(nint*)(h + XTlbX) = p.H.AddrOfPinnedObject();
        }

        // W3 join: the sync on S4's two leave paths (default on = safe), and counters of the two resume-after-step paths (S4, S3 after S4 declined)
        internal static readonly bool W3LeaveSync = Environment.GetEnvironmentVariable("X86_X64W3LEAVESYNC") != "0";
        internal static readonly long[] W3N = new long[2];
        /// <summary>X86_X64W3MUT=n (TEST ONLY): one PLANTED DEFECT of the join's seam S3 x S4. 1: no S3 record sync after S4's resume after a step.
        /// W3 fix pass (the review's defects, numbered as its X86_X64REVW3MUT): 3 no S3 record sync after a helper while S4's step resume is on,
        /// 5 as 1 but only when S4 resumed through the TABLE (in another block), 6 as 1 but only when it resumed in the SAME block. Another value: refused loudly, nothing changes.</summary>
        internal static readonly int W3Mut = W3MutSay();
        private static int W3MutSay()
        {
            string? s = Environment.GetEnvironmentVariable("X86_X64W3MUT");
            if (string.IsNullOrEmpty(s) || s == "0") return 0;
            if (s is not ("1" or "3" or "5" or "6")) { Console.Error.WriteLine($"x86 x64 backend: X86_X64W3MUT=\"{s}\" is NOT a planted defect of the W3 join (known: 1 3 5 6): NOTHING is changed in this process"); return 0; }
            Console.Error.WriteLine($"*** x86 x64 backend: X86_X64W3MUT={s}: a PLANTED DEFECT is active in the W3 join seam (test only): results are WRONG by design ***"); return int.Parse(s);
        }
        /// <summary>(X86_X64W3MUT only) the sync after S4's resume after a step is left out: <paramref name="fall0"/> = LinkN[LnStepFall] before LinkAfterStep (it moves when the resume was in the same block).</summary>
        private static bool W3MutSkip(long fall0) => W3Mut == 1 || W3Mut == 5 && LinkN[LnStepFall] == fall0 || W3Mut == 6 && LinkN[LnStepFall] != fall0;

        // ---- P200 test T0 (X86_X64T0PROBE=1, diagnostics, default off = a constant false: no load, no branch): the time between
        // two marks goes to ONE bucket, so the buckets add up to the whole wall time between the first and the last mark. One mark =
        // one RDTSC (a 9-byte routine in the arena, called without a GC transition; Stopwatch when it cannot be installed, said loudly).
        // Buckets: what Run does for each cause of a native enter, apart from the native code, the interpreter step and the helper body.
        internal static readonly bool T0Probe = T0Say();
        private static bool T0Say() { if (Environment.GetEnvironmentVariable("X86_X64T0PROBE") != "1") return false; Console.Error.WriteLine("x86 x64 backend: X86_X64T0PROBE=1: time marks in the dispatcher (P200 test T0, diagnostics: this run is SLOWER, its hashes are unchanged)"); return true; }
        internal const int T0GapSame = 0, T0GapStep = 1, T0GapLong = 2, T0Pro = 3, T0ProNo = 4, T0Native = 5, T0LeaveRet = 6, T0Relink = 7, T0StepPre = 8, T0StepBody = 9, T0StepGo = 10, T0StepRet = 11,
            T0HelpPre = 12, T0HelpGo = 13, T0HelpRet = 14, T0Other = 15, T0Cal = 16, T0Help0 = 32, T0Size = T0Help0 + 256;
        internal static readonly string[] T0Names = { "gap: Run return to the next Run call, no guest instruction between (Exec1 + JitTry)", "gap: with interpreter work between (not dispatcher)", "gap: longer than 20 us (machine loop, devices; not dispatcher)",
            "Run prologue up to the first enter", "Run prologue that declined", "native code (enter stub + code + exit stub)", "leave: exit to Run's return", "leave re-dispatched: exit to the next enter (LinkLeave)", "step: exit to the interpreter call",
            "step: the interpreter (JInterp)", "step: after it to the next enter (LinkAfterStep / ReachResume)", "step: after it to Run's return", "helper: exit to the helper call", "helper: after it to the next enter", "helper: after it to Run's return", "other returns (budget tail, legacy)" };
        internal static readonly long[] T0T = new long[T0Size], T0C = new long[T0Size];
        internal static long T0Last, T0Tsc0, T0Sw0; internal static int T0Cur; internal static long T0RunCyc = long.MinValue;
        internal static delegate* unmanaged[SuppressGCTransition]<long> T0Rd; private static X64Runtime? T0Rt;
        /// <summary>MemSegSync's recompute (lane Mem's hunk): ticks and count, by the bucket the dispatcher was in (T0Cur).</summary>
        internal static readonly long[] T0SegT = new long[T0Size], T0SegC = new long[T0Size];
        [MethodImpl(MethodImplOptions.AggressiveInlining)] internal static long T0Now() => T0Rd != null ? T0Rd() : System.Diagnostics.Stopwatch.GetTimestamp();
        [MethodImpl(MethodImplOptions.AggressiveInlining)] internal static void T0Mark(int b) { long now = T0Now(); T0T[b] += now - T0Last; T0C[b]++; T0Last = now; }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void T0Start()
        {
            var a = new X64Asm(); a.Byte(0x0F); a.Byte(0x31); a.Byte(0x48); a.Byte(0xC1); a.Byte(0xE2); a.Byte(0x20); a.Byte(0x48); a.Byte(0x09); a.Byte(0xD0); a.Ret();   // rdtsc; shl rdx, 32; or rax, rdx; ret
            T0Rt = _rt; nint at = _rt!.Install(a, out string? err);
            if (at != 0) T0Rd = (delegate* unmanaged[SuppressGCTransition]<long>)at; else Console.Error.WriteLine($"x86 x64 backend: X86_X64T0PROBE: the RDTSC routine could not be installed ({err}): marks use Stopwatch (dearer)");
            T0Sw0 = System.Diagnostics.Stopwatch.GetTimestamp(); T0Tsc0 = T0Last = T0Now();
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void T0Enter(I386 cpu)
        {
            if (T0Last == 0) { T0Start(); T0RunCyc = long.MinValue; return; }
            long now = T0Now(), d = now - T0Last; T0Last = now;
            int b = d > T0LongTicks ? T0GapLong : cpu.Cycle == T0RunCyc ? T0GapSame : T0GapStep;
            T0T[b] += d; T0C[b]++;
        }
        internal const long T0LongTicks = 60000;   // (about 18 us of RDTSC ticks at 3.4 GHz)
        [MethodImpl(MethodImplOptions.NoInlining)] private static void T0Ret(I386? cpu, int b) { T0Mark(b); T0RunCyc = cpu != null ? cpu.Cycle : long.MinValue; }
        internal static string T0Summary()
        {
            if (!T0Probe || T0Last == 0 || T0Rt == null) return ""; var _rt = T0Rt;
            long sw1 = System.Diagnostics.Stopwatch.GetTimestamp(), tsc1 = T0Now();
            double ns = (sw1 - T0Sw0) * 1e9 / System.Diagnostics.Stopwatch.Frequency / Math.Max(1, tsc1 - T0Tsc0);   // ns per tick of the marks
            // what one mark adds to the interval it closes (a tight loop: the least it can be), and an empty native round trip (enter stub + exit stub)
            const int QN = 4_000_000; long keepLast = T0Last;
            long q0 = T0Now(); T0Last = q0; for (int i = 0; i < QN; i++) T0Mark(T0Cal); long q1 = T0Now();
            double markNs = (q1 - q0) * ns / QN; T0Last = keepLast;
            double stubNs = 0;
            var e = new X64Asm(); e.MovRI(4, X64Map.ExitCode, 1); e.JmpTo(_rt.ExitStub); nint blk = _rt.Install(e, out _);
            if (blk != 0)
            {
                byte* st = (byte*)NativeMemory.AllocZeroed((nuint)HotState.Size); X64ExitRec rec = default;
                for (int i = 0; i < 100000; i++) _rt.EnterFast(st, blk, &rec);
                long r0 = T0Now(); for (int i = 0; i < QN; i++) _rt.EnterFast(st, blk, &rec); long r1 = T0Now();
                stubNs = (r1 - r0) * ns / QN; NativeMemory.Free(st); _rt.Free(blk, e.Length);
            }
            var sb = new System.Text.StringBuilder();
            sb.AppendLine(); sb.Append($"x86 x64 t0probe: clock {(T0Rd != null ? "rdtsc" : "Stopwatch")}, {ns:F4} ns per tick; one mark adds {markNs:F1} ns to its interval (tight loop); an empty native round trip (enter stub + exit stub) {stubNs:F1} ns; wall between first and last mark {(tsc1 - T0Tsc0) * ns / 1e6:F1} ms");
            long tot = 0; for (int i = 0; i < T0Size; i++) if (i != T0Cal) tot += T0T[i];
            sb.AppendLine(); sb.Append("x86 x64 t0probe buckets: name | count | raw ms | raw ns each | ns each less one mark | segsync recomputes inside: count, ms");
            void Line(int i, string name)
            {
                if (T0C[i] == 0) return;
                double ms = T0T[i] * ns / 1e6, each = T0T[i] * ns / T0C[i];
                sb.AppendLine(); sb.Append($"x86 x64 t0probe  {name} | {T0C[i]} | {ms:F1} | {each:F1} | {each - markNs:F1} | {T0SegC[i]}, {T0SegT[i] * ns / 1e6:F1}");
            }
            for (int i = 0; i < T0Cal; i++) Line(i, T0Names[i]);
            long hT = 0, hC = 0; for (int i = T0Help0; i < T0Size; i++) { hT += T0T[i]; hC += T0C[i]; }
            sb.AppendLine(); sb.Append($"x86 x64 t0probe  helper bodies, all | {hC} | {hT * ns / 1e6:F1} | {(hC > 0 ? hT * ns / hC : 0):F1} | {(hC > 0 ? hT * ns / hC - markNs : 0):F1} | -");
            for (int i = T0Help0; i < T0Size; i++) Line(i, $"helper body h{i - T0Help0}");
            long sT = 0, sC = 0; for (int i = 0; i < T0Size; i++) { sT += T0SegT[i]; sC += T0SegC[i]; }
            sb.AppendLine(); sb.Append($"x86 x64 t0probe segsync: recomputes {sC}, {sT * ns / 1e6:F1} ms, {(sC > 0 ? sT * ns / sC : 0):F1} ns each raw (its own pair of marks is inside the enclosing bucket: about {markNs:F1} ns more there per recompute); sum of all buckets {tot * ns / 1e6:F1} ms");
            return sb.ToString();
        }

        // ---- RUN200 (S200 row 6, the way into native code). Two things, both default off = constants false: no load, no branch.
        // (1) X86_X64RUNPROBE=1 (diagnostics; needs X86_X64T0PROBE=1): P200's two T0 buckets "Run prologue" and "gap: Run's return to
        //     the next Run call" cut into parts with more marks of the same kind (same clock, same T0Last chain; every mark costs what
        //     T0's summary prints). The parts are kept apart for Run calls that follow a Run return with no guest instruction between
        //     ("same") and Run calls that follow interpreter work ("step"). Marks outside this file: Exec1's start, JitTry (two).
        // (2) X86_X64RUNFAST=<parts> (1 = all; spec, fc; check = all + every fast answer compared with the old one): the trial.
        //     spec: the prologue's segment test reads the live-segment record (made current first) instead of calling JSSameLive per
        //           specialised segment. The record's bit / base / span / lo of segment s ARE JSegOk(s) / SegBase[s] / JSegSpan(s) /
        //           JSegLo(s) at the current SegGen, PE and VM (MemSegSync), which is all JSSameLive reads. Needs X86_X64LIVESEG=1.
        //     fc:   FlowChainEnter's work with three reads / writes less: the chain table from the CPU's link state instead of the weak
        //           GC handle, no store of the same JitCode into the table's Codes slot, and no JCross call when the read tag of the
        //           entry's page is already set (JCross would write the same tag again or do nothing).
        //     check = both + every fast answer compared with the old one, and the live-segment record compared with a freshly computed
        //     one before every native entry. (A third part, flat, was measured, gained nothing, hung with X86_X64TWIN and was deleted at join W5.)
        // X86_X64RUNMUT=<n> (TEST ONLY): PLANTED ERRORS of this lane: 1 the ok bit not tested, 2 base, 3 span, 4 lo, 5 the stack mask,
        //     6 the record is not made current before the test, 7 fc: JCross skipped on the first tag alone, 8 fc: Codes slot never written,
        //     Join W5: 12 fc: no DosLimOk (X86_X64DOS=lim: no chain under a CS limit after a fast enter), 13 fc: no gate made at a publish (X86_X64GATE),
        //     14 the record is not made current before an UNSPECIALISED block (REV-RUN200's error 12: the hazard of the moved ReachSync).
        internal static readonly bool RpOn = RpSay();
        private static bool RpSay()
        {
            if (Environment.GetEnvironmentVariable("X86_X64RUNPROBE") != "1") return false;
            if (!T0Probe) throw new InvalidOperationException("X86_X64RUNPROBE=1 needs X86_X64T0PROBE=1");
            Console.Error.WriteLine("x86 x64 backend: X86_X64RUNPROBE=1: more time marks in Run's prologue and its caller path (RUN200, diagnostics: this run is SLOWER, its hashes are unchanged)");
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.Error.WriteLine(RpSummary());
            return true;
        }
        internal const int RpA = 0, RpA1 = 1, RpA2 = 2, RpB = 3, RpC = 5, RpP = 7, RpSize = 20;
        internal static readonly string[] RpNames = { "gap A: Run's return to JitTry, Exec1 not left (same)", "gap A1: Run's return to Exec1's next start (the machine's loop between) (same)", "gap A2: Exec1's start to JitTry (same)",
            "gap B: JitTry (entry lookup, JitSame) up to the block call (same)", "gap B (step)", "gap C: the block call (delegate, NativeBlock.Run) to Run's first line (same)", "gap C (step)",
            "prologue a: block lookup (same)", "prologue b: segment specialisation test (same)", "prologue c: X-record (same)", "prologue d: ReachSync (same)", "prologue e: FlowChainEnter (same)",
            "prologue a: block lookup (step)", "prologue b: segment specialisation test (step)", "prologue c: X-record (step)", "prologue d: ReachSync (step)", "prologue e: FlowChainEnter (step)", "-", "-", "-" };
        internal static readonly long[] RpT = new long[RpSize], RpN = new long[RpSize];
        internal static int RpKind; internal static bool RpExecSeen;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] internal static void RpMark(int b) { long now = T0Now(); RpT[b] += now - T0Last; RpN[b]++; T0Last = now; }
        /// <summary>Exec1's first line: the time since Run's return when no guest instruction ran since (the machine's loop).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void RpExec(I386 cpu)
        {
            if (T0Last == 0 || cpu.Cycle != T0RunCyc) return;
            long now = T0Now(), d = now - T0Last; T0Last = now; RpExecSeen = true;
            if (d > T0LongTicks) { T0T[T0GapLong] += d; T0C[T0GapLong]++; } else { RpT[RpA1] += d; RpN[RpA1]++; }
        }
        /// <summary>JitTry's first line.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void RpTry(I386 cpu)
        {
            if (T0Last == 0) return;
            long now = T0Now(), d = now - T0Last; T0Last = now;
            if (cpu.Cycle == T0RunCyc)
            {
                RpKind = 0;
                if (RpExecSeen) { RpT[RpA2] += d; RpN[RpA2]++; }
                else if (d > T0LongTicks) { T0T[T0GapLong] += d; T0C[T0GapLong]++; }
                else { RpT[RpA] += d; RpN[RpA]++; }
            }
            else { RpKind = 1; int b = d > T0LongTicks ? T0GapLong : T0GapStep; T0T[b] += d; T0C[b]++; }
            RpExecSeen = false;
        }
        /// <summary>JitTry, right before it calls the block.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)] internal static void RpCall() { if (T0Last != 0) RpMark(RpB + RpKind); }
        internal static string RpSummary()
        {
            if (!RpOn || T0Last == 0) return "";
            long sw1 = System.Diagnostics.Stopwatch.GetTimestamp(), tsc1 = T0Now();
            double ns = (sw1 - T0Sw0) * 1e9 / System.Diagnostics.Stopwatch.Frequency / Math.Max(1, tsc1 - T0Tsc0);
            var sb = new System.Text.StringBuilder();
            sb.Append($"x86 x64 runprobe (RUN200): name | count | raw ms | raw ns each (one mark, as the t0probe line says, is inside each)");
            for (int i = 0; i < RpSize; i++) if (RpN[i] != 0) { sb.AppendLine(); sb.Append($"x86 x64 runprobe  {RpNames[i]} | {RpN[i]} | {RpT[i] * ns / 1e6:F1} | {RpT[i] * ns / RpN[i]:F1}"); }
            return sb.ToString();
        }

        internal static readonly int RfMut = int.TryParse(Environment.GetEnvironmentVariable("X86_X64RUNMUT"), out int rfm) ? rfm : 0;
        internal static readonly int RfParts = RfSay();
        internal const int RfSpecBit = 1, RfFcBit = 2, RfCheckBit = 256;
        private static int RfSay()
        {
            string? v = Environment.GetEnvironmentVariable("X86_X64RUNFAST");
            if (Environment.GetEnvironmentVariable("X86_X64RUNFASTTEST") != null || Environment.GetEnvironmentVariable("X86_X64SEGPARTTEST") != null) throw new InvalidOperationException("X86_X64RUNFASTTEST / X86_X64SEGPARTTEST are commands now: --x86link runfasttest | segparttest [steps] [seed]");
            if (v is null or "" or "0") { if (RfMut != 0) throw new InvalidOperationException("X86_X64RUNMUT needs X86_X64RUNFAST"); return 0; }
            int m = 0;
            foreach (string p in v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                m |= p switch { "1" or "all" => RfSpecBit | RfFcBit, "spec" => RfSpecBit, "fc" => RfFcBit, "check" => RfSpecBit | RfFcBit | RfCheckBit, _ => throw new InvalidOperationException($"X86_X64RUNFAST: unknown part '{p}' (1, all, spec, fc, check)") };
            // (the environment is read here, not the other files' static fields: across partial files the order of static
            // initializers is not fixed, and a field of another file may still be false when this runs. Run tests the fields too.
            // Nor LinkCfg: touching it here would run ITS initializers before X86_X64CHAIN is read, and `run` / `exit` / `fall`
            // would come out off - measured: leaves re-dispatched 0 in the first build.)
            string lnk = "," + (Environment.GetEnvironmentVariable("X86_X64LINK") ?? "") + ","; bool anySpec = lnk.Contains(",anyspec,") || lnk.Contains(",every,");
            bool liveSeg = Environment.GetEnvironmentVariable("X86_X64LIVESEG") == "1", chain = Environment.GetEnvironmentVariable("X86_X64CHAIN") is "1" or "2", census = Environment.GetEnvironmentVariable("X86_JITCENSUS") != null;
            if ((m & RfSpecBit) != 0 && !liveSeg) { m &= ~RfSpecBit; Console.Error.WriteLine("x86 x64 backend: X86_X64RUNFAST: part spec is OFF, it needs X86_X64LIVESEG=1 (the old segment test runs)"); }
            if ((m & RfSpecBit) != 0 && census) { m &= ~RfSpecBit; Console.Error.WriteLine("x86 x64 backend: X86_X64RUNFAST: part spec is OFF under the census (JSSameLive is counted there)"); }
            if ((m & RfFcBit) != 0 && (!chain || anySpec)) { m &= ~RfFcBit; Console.Error.WriteLine("x86 x64 backend: X86_X64RUNFAST: part fc is OFF, it needs X86_X64CHAIN and no X86_X64LINK=anyspec (the old FlowChainEnter runs)"); }
            Console.Error.WriteLine($"x86 x64 backend: X86_X64RUNFAST={v}: parts{((m & RfSpecBit) != 0 ? " spec" : "")}{((m & RfFcBit) != 0 ? " fc" : "")}{((m & RfCheckBit) != 0 ? "; CHECK MODE: every fast answer is compared with the old one (slower)" : "")} (RUN200, S200 row 6)");
            if (RfMut != 0) Console.Error.WriteLine($"*** x86 x64 backend: X86_X64RUNMUT={RfMut}: a PLANTED ERROR is active in RUN200's prologue (test only): results may be WRONG by design ***");
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.Error.WriteLine(RfSummary());
            return m;
        }
        internal static readonly bool RfSpec = (RfParts & RfSpecBit) != 0, RfFc = (RfParts & RfFcBit) != 0, RfCheck = (RfParts & RfCheckBit) != 0;
        /// <summary>Fast segment tests / of them "no" / check compares / check differences; fast chain enters / sent to the old one / Codes stores saved / JCross calls saved / made; check differences of fc.</summary>
        internal static long RfSpecN, RfSpecNo, RfSpecChecks, RfSpecBad, RfFcN, RfFcOld, RfFcCodeSame, RfFcTagSet, RfFcCross, RfFcBad, RfRecChecks, RfRecBad;
        internal static string RfSummary() => $"x86 x64 runfast (X86_X64RUNFAST, parts {RfParts & 255}{(RfCheck ? " check" : "")}): segment tests on the record {RfSpecN} ({RfSpecNo} said no); check compares {RfSpecChecks}, DIFFERENCES {RfSpecBad}; chain enters {RfFcN} (+ {RfFcOld} by the old routine), Codes stores saved {RfFcCodeSame}, JCross calls saved {RfFcTagSet}, made {RfFcCross}; check DIFFERENCES fc {RfFcBad}; record against a fresh one: compares {RfRecChecks}, DIFFERENCES {RfRecBad}";

        /// <summary>Part spec: Run's segment test on the live-segment record (current: the caller has run ReachSync).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool RfSpecOk(I386 cpu, byte* h, SegSpec sp)
        {
            byte* r = *(byte**)(h + XSeg);
            int m = sp.Mask & 63; uint ok = *(uint*)(r + SrOk);
            if ((ok & (uint)m) != (uint)m && RfMut != 1) return false;
            uint[] b = sp.Base, sn = sp.Span, lo = sp.Lo;
            uint bad = 0;
            for (int s = 0; m != 0; s++, m >>= 1)
                if ((m & 1) != 0) bad |= (RfMut == 2 ? 0 : *(uint*)(r + SrBase + 4 * s) ^ b[s]) | (RfMut == 3 ? 0 : *(uint*)(r + SrSpan + 4 * s) ^ sn[s]) | (RfMut == 4 ? 0 : *(uint*)(r + SrLo + 4 * s) ^ lo[s]);
            return bad == 0 && (cpu._spm == sp.Spm || RfMut == 5);
        }
        /// <summary>Part spec as Run uses it: the record made current, then the test on it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool RfSpecGo(I386 cpu, byte* h, SegSpec sp)
        {
            if (RfMut != 6) ReachSync(cpu, h); else if (*(nint*)(h + XSeg) == 0) ReachSync(cpu, h);
            return RfSpecOk(cpu, h, sp);
        }
        /// <summary>Part fc: are the read tags of linear page lp (tag slot tg) what TagSet(tg, lp) would write? Then JCross has nothing to do.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool RfTagHeld(uint* tags, int tg, uint lp) => tags[tg] == lp && (lp < LoPages || tags[tg + 4 * TlbSize] == lp || RfMut == 7) && !M7LoMut;
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool RfSpecCheck(I386 cpu, SegSpec sp, bool fast)
        {
            RfSpecChecks++;
            bool old = cpu._spm == sp.Spm;
            for (int s = 0; s < 6 && old; s++) if ((sp.Mask >> s & 1) != 0 && !cpu.JSSameLive(s, sp.Base[s], sp.Span[s], sp.Lo[s])) old = false;
            if (old != fast && RfSpecBad++ < 8) Console.Error.WriteLine($"*** x86 x64 runfast CHECK: the segment test on the record says {fast}, JSSameLive says {old} (mask {sp.Mask:X2}, SegGen {cpu.SegGen}): the old answer is taken ***");
            return old;
        }

        /// <summary>Check mode (join W5, REV-RUN200 issue 3): the live-segment record native code is about to read, against one computed here
        /// from the CPU's registers alone. The other two checks cannot see a stale record: they read the same one. A difference is counted,
        /// LOUD, and the fresh values are taken.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RfRecCheck(I386 cpu, byte* h, uint start)
        {
            RfRecChecks++;
            byte* r = *(byte**)(h + XSeg); byte* t = stackalloc byte[SrSize]; uint ok = 0, rd = 0;
            for (int s = 0; s < 6; s++) MemSegOne(cpu, t, s, ref ok, ref rd);
            bool sel = true, cpl = true;
            if (r != null)
            {
                if (ReachSelOn) for (int s = 0; s < 6; s++) sel &= *(uint*)(r + SxSel + 4 * s) == cpu.SegSel[s];
                if (ReachFwaitOn) cpl = *(uint*)(r + SxCpl) == (uint)cpu.Cpl;
                if (*(uint*)(r + SrOk) == ok && *(uint*)(r + SrRd) == rd && *(uint*)(r + SrSpm) == cpu._spm && sel && cpl && new ReadOnlySpan<byte>(r + SrBase, 72).SequenceEqual(new ReadOnlySpan<byte>(t + SrBase, 72))) return;
            }
            if (RfRecBad++ < 8) Console.Error.WriteLine($"*** x86 x64 runfast CHECK: the live-segment record before block {start:X8} DIFFERS from the CPU's registers (ok {(r == null ? 0 : *(uint*)(r + SrOk)):X2} / {ok:X2}, selectors same {sel}, CPL same {cpl}, SegGen {cpu.SegGen}): the record is made current ***");
            if (r != null) *(uint*)(r + SrValid) = 0;
            ReachSync(cpu, h);
        }

        /// <summary>Check mode of part fc: the fast routine, then the old one over it; what the old one left must be what the fast one left
        /// (the X-record's chain fields, the table entry, its two object slots, both read tags of the entry's page).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void RfChainCheck(I386 cpu, BlockInfo bi, int entry, byte* h, nint at)
        {
            RfChainEnter(cpu, bi, entry, h, at);
            if (*(nint*)(h + XChainObj) == 0 || GCHandle.FromIntPtr(*(nint*)(h + XChainObj)).Target is not FlowCpu fc) { FlowChainEnter(cpu, bi, entry, h, at); return; }
            int idx = FlowHash(bi.R.Pas[entry]); byte* e = fc.Tab + idx * 32;
            uint la = cpu.SegBase[SEG_CS] + cpu.Ip, lp = la >> 12; int tg = (cpu.Cpl == 3 ? 2 * TlbSize : 0) + TlbIdx(lp);
            ulong e0 = *(ulong*)e, e1 = *(ulong*)(e + 8), e2 = *(ulong*)(e + 16), e3 = *(ulong*)(e + 24), g = *(ulong*)(h + XGwGen);
            nint ch = *(nint*)(h + XChain), xb = *(nint*)(h + XBlk), lp0 = fc.LastP; var i0 = fc.Infos[idx]; var c0 = fc.Codes[idx]; uint t0 = cpu._tlbTag[tg], t1 = cpu._tlbTag[tg + 4 * TlbSize];
            long pub = FlowChainPublished;
            FlowChainEnter(cpu, bi, entry, h, at);
            bool same = e0 == *(ulong*)e && e1 == *(ulong*)(e + 8) && e2 == *(ulong*)(e + 16) && e3 == *(ulong*)(e + 24) && g == *(ulong*)(h + XGwGen) && ch == *(nint*)(h + XChain) && xb == *(nint*)(h + XBlk) && lp0 == fc.LastP
                && ReferenceEquals(i0, fc.Infos[idx]) && ReferenceEquals(c0, fc.Codes[idx]) && t0 == cpu._tlbTag[tg] && t1 == cpu._tlbTag[tg + 4 * TlbSize] && pub == FlowChainPublished;
            if (!same && RfFcBad++ < 8) Console.Error.WriteLine($"*** x86 x64 runfast CHECK: FlowChainEnter changed what the fast chain enter left (entry {idx}, tags {t0:X}/{cpu._tlbTag[tg]:X} {t1:X}/{cpu._tlbTag[tg + 4 * TlbSize]:X}, codes same {ReferenceEquals(c0, fc.Codes[idx])}): the old routine's state is kept ***");
        }

        /// <summary>Part fc: lane Flow's FlowChainEnter (DISPATCHER HOOK 1), the same effects with fewer reads and writes (see above).
        /// TO THE JOIN: this is a copy of FlowChainEnter's body; if lane GATE200 changes the table entry, fold the three changes into
        /// FlowChainEnter itself and delete this.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RfChainEnter(I386 cpu, BlockInfo bi, int entry, byte* h, nint at)
        {
            // Join W5 (RUN200 x B1-dos x GATE200): this routine is a second copy of FlowChainEnter, written on a base that had neither X86_X64DOS nor X86_X64GATE.
            // Their three hunks of FlowChainEnter are repeated here in the same places (skip's early out, lim's DosLimOk, the gate made at a publish); without
            // them part fc turned chains under a CS limit off again and left fast-published specialised entries without a gate (exact, slower; X86_X64RUNMUT 12 / 13 plant that).
            if (DosCfg.SkipFast && cpu.SegLimit[SEG_CS] != 0xffffffffu) { *(nint*)(h + XChain) = 0; *(nint*)(h + XBlk) = 0; FlowChainLimitRuns++; DosN[DnSkip]++; return; }   // W3B-B1-dos (as FlowChainEnter's first line)
            FlowCpu? fc = cpu._linkCpu is LinkCpu lc ? lc.Fc : null;
            if (fc == null || *(nint*)(h + XChainObj) == 0) { RfFcOld++; FlowChainEnter(cpu, bi, entry, h, at); return; }   // (no table yet, or the link state has not seen it: the old routine makes both)
            RfFcN++;
            ulong gen = cpu._gwGen;   // (LinkStamp without anyspec; part fc is off with anyspec)
            *(ulong*)(h + XGwGen) = gen; *(nint*)(h + XBlk) = 0; fc.LastP = 0;
            if (cpu.SegLimit[SEG_CS] == 0xffffffffu || RfMut != 12 && DosLimOk(cpu, cpu.Ip) /* W3B-B1-dos: X86_X64DOS=lim */) *(nint*)(h + XChain) = (nint)fc.Tab; else { *(nint*)(h + XChain) = 0; FlowChainLimitRuns++; if (DosCfg.Skip) { DosN[DnSkip]++; return; } /* W3B-B1-dos: X86_X64DOS=skip */ }
            var code = cpu._jitCur;
            if (code == null || code.Start != bi.R.Start) { FlowChainNoPublish++; return; }
            uint pa = bi.R.Pas[entry];
            int idx = FlowHash(pa);
            byte* e = fc.Tab + idx * 32;
            if (!ReferenceEquals(fc.Infos[idx], bi) || *(nint*)(e + 16) != at)
            {
                *(ulong*)(e + 8) = ulong.MaxValue;
                *(ulong*)e = FlowKey(pa, bi.R.Pg, FlowSpecId(bi.R.Spec)); *(nint*)(e + 16) = at; *(uint*)(e + 24) = bi.IpRel[entry];
                fc.Infos[idx] = bi; FlowChainPublished++;
                if (GateCfg.On && RfMut != 13) GateEnsure(bi.R.Spec, FlowSpecId(bi.R.Spec));   // GATE200 (as FlowChainEnter)
            }
            if (!ReferenceEquals(fc.Codes[idx], code)) { if (RfMut != 8) fc.Codes[idx] = code; } else RfFcCodeSame++;
            *(ulong*)(e + 8) = gen;
            if (FlowChain >= 2 && bi.R.Pg)
            {
                uint la = cpu.SegBase[SEG_CS] + cpu.Ip, lp = la >> 12; int tg = (cpu.Cpl == 3 ? 2 * TlbSize : 0) + TlbIdx(lp);
                if (RfTagHeld(cpu._tlbTag, tg, lp)) RfFcTagSet++;   // (JCross: nothing, or TagSet of the very same values)
                else { RfFcCross++; cpu.JCross(la); }
            }
        }

        /// <summary>
        /// The dispatcher: the entry prologue (what the IL block's prologue checks: the specialised segments still hold), the X-record,
        /// the native code, and what its exit asks for. Returns what a JitFn returns, with Ip / NextIp / Cycle / _steps as Exec1 expects.
        /// </summary>
        public int Run(I386 cpu, in JitBlockCode code, int entry)
        {
            if (T0Probe && cpu != null) { if (RpOn && T0Last != 0) RpMark(RpC + RpKind); else T0Enter(cpu); }   // P200 T0; RUN200 probe
            if (HardFlushDue && cpu != null) HardFlush(cpu, entry);   // W3-S6 (X86_X64FULL=flush; off: a constant false; never on a compiler thread's entry -1)
            var blocks = _blocks; int slot = (int)code.Handle;
            BlockInfo? bi = (uint)slot < (uint)blocks.Length ? blocks[slot] : null;
            if (bi == null || bi.Native != code.Native || (uint)entry >= (uint)bi.Entry.Length)   // (Native: the slot was given to another block since)
            {
                if (HardFull != 0 && HardDeclineRun(in code, entry)) { if (T0Probe && cpu != null) T0Ret(cpu, T0ProNo); return JIT_DECLINE; }   // W3-S6 (a region that did not fit: interpreted, counted)
                if (entry != -1) { RunsBadEntry++; X64Rt.Count("run-bad-entry"); }   // (-1 = "compile only" for the IL backend: nothing to do here)
                if (T0Probe && cpu != null) T0Ret(cpu, T0ProNo);
                return JIT_DECLINE;
            }
            if (cpu == null) return RunBare(bi, entry);
            if (RpOn) RpMark(RpP + 5 * RpKind);   // RUN200 probe
            var sp = bi.Spec;
            if (sp != null && RfSpec && LiveSegOn)
            {   // RUN200 part spec: the same test on the live-segment record (made current here instead of further down)
                bool okf = RfSpecGo(cpu, (byte*)cpu._hAddr, sp); RfSpecN++;
                if (RfCheck) okf = RfSpecCheck(cpu, sp, okf);
                if (!okf) { RfSpecNo++; RunSpecFails++; cpu.JSpecFail(entry); cpu._declWhy = 40; if (T0Probe) T0Ret(cpu, T0ProNo); return JIT_DECLINE; }
            }
            else if (sp != null)
            {   // segment specialisation, as the IL prologue (per specialised segment: usable, same base / span / lo; and the stack mask)
                for (int s = 0; s < 6; s++)
                    if ((sp.Mask >> s & 1) != 0 && !cpu.JSSameLive(s, sp.Base[s], sp.Span[s], sp.Lo[s])) { RunSpecFails++; cpu.JSpecFail(entry); cpu._declWhy = 40; if (T0Probe) T0Ret(cpu, T0ProNo); return JIT_DECLINE; }
                if (cpu._spm != sp.Spm) { RunSpecFails++; cpu.JSpecFail(entry); cpu._declWhy = 40; if (T0Probe) T0Ret(cpu, T0ProNo); return JIT_DECLINE; }
            }
            if (HardC16 && bi.C16 && !HardC16Entry(cpu, bi, entry)) { if (T0Probe) T0Ret(cpu, T0ProNo); return JIT_DECLINE; }   // W3-S6 (16-bit block: all its Ips inside 64 KB in this run; HardC16 off = a constant false: no load, no branch)
            if (RpOn) RpMark(RpP + 1 + 5 * RpKind);   // RUN200 probe
            byte* h = (byte*)cpu._hAddr;
            if (*(nint*)(h + XTlbX) == 0) FirstEntry(cpu, h);
            uint ipd = cpu.Ip - bi.IpRel[entry];
            long cyc0 = cpu.Cycle; int st0 = cpu._steps;
            *(uint*)(h + XIpD) = ipd; *(long*)(h + XCycle) = cyc0; *(int*)(h + XSteps) = st0;
            if (RunsOn && bi.S1Rem != null)   // W3-S1: the head's work for this entry (K = Cycle + steps in the XCycle slot), or the budget tail
            { int rem = bi.S1Rem[entry]; if (S1Mut == 6 ? st0 < rem : st0 <= rem) { if (bi.S1Twin == null) { if (T0Probe) T0Ret(cpu, T0Other); return S1Tail(cpu, bi, entry, cpu.Ip, cyc0, st0, true); } S1TwinRuns++; bi = bi.S1Twin; } else { *(long*)(h + XCycle) = cyc0 + st0 - bi.S1Pre![entry]; *(int*)(h + XSteps) = st0 - rem; } }
            *(nint*)(h + XTlbR) = (nint)(cpu._tlbTag + (cpu.Cpl == 3 ? 2 * TlbSize : 0));
            if (RpOn) RpMark(RpP + 2 + 5 * RpKind);   // RUN200 probe
            if ((LiveSegOn || ReachRec) && !(RfSpec && LiveSegOn && (sp != null || RfMut == 14 && *(nint*)(h + XSeg) != 0) && RfMut != 6)) ReachSync(cpu, h);   // W3-S3 (lane L5's core_liveseg.patch: the live-segment record, X86_X64LIVESEG; + this lane's fields)   // RUN200 part spec: done before the segment test
            if (RfCheck && LiveSegOn) RfRecCheck(cpu, h, bi.R.Start);   // join W5 (check mode only)
            if (RpOn) RpMark(RpP + 3 + 5 * RpKind);   // RUN200 probe
            nint at = bi.Native + bi.Entry[entry];
            var rt = _rt!;
            X64ExitRec rec = default;
            RunEntries++; if (LinkCfg.Exit) cpu._linkRun++;   // W3-S4-link (X86_X64LINK=exit: the CPU's own run number)
            if (RfFc && FlowChain != 0 && !LinkCfg.AnySpec) { if (RfCheck) RfChainCheck(cpu, bi, entry, h, bi.S1Head != null ? bi.Native + bi.S1Head[entry] : at); else RfChainEnter(cpu, bi, entry, h, bi.S1Head != null ? bi.Native + bi.S1Head[entry] : at); }   // RUN200 part fc (off: a constant false)
            else
            if (FlowChain != 0) FlowChainEnter(cpu, bi, entry, h, bi.S1Head != null ? bi.Native + bi.S1Head[entry] : at /* W3-S1 */);   // lane Flow (X86_X64CHAIN): publish this entry, start the run's chain state
            if (RpOn) RpMark(RpP + 4 + 5 * RpKind);   // RUN200 probe
            if (T0Probe) T0Cur = T0Pro;
            for (;;)
            {
                if (T0Probe) T0Mark(T0Cur);
                int rc = _gated ? rt.EnterGated(h, at, &rec) : RunGc ? rt.Enter(h, at, &rec) : rt.EnterFast(h, at, &rec);   // (_gated: X86_X64WX=flip)
                if (T0Probe) T0Mark(T0Native);
                if (SegLdOn && !(SegLdMut == 53 && rc == XC_STEP) && !(SegLdMut == 60 && rc == XC_STEP && (uint)rec.Arg1 >> 24 != 0)) SegLdFold(cpu, h);   // K1 (X86_X64SEGLOAD): segment registers loaded natively, before anything here reads one
                if (FlowChain != 0) bi = LinkCfg.Exit ? LinkExit(cpu, h, bi, ref ipd) : FlowChainExit(cpu, h, bi, ref ipd);   // W3-S4-link (X86_X64LINK=exit);   // lane Flow: the block this exit came from (a chain may have changed it)
                if (RunsOn && (bi.S1Rem != null || S1Mut == 9)) *(long*)(h + XCycle) -= *(int*)(h + XSteps);   // W3-S1: K -> Cycle (a twin keeps the plain clock)
                switch (rc)
                {
                    case XC_LEAVE:
                        RunLeaves++;
                        if (LinkCfg.Run && LinkLeave(cpu, h, ref bi, ref ipd, ipd + (uint)rec.Arg1, ref at)) { if (T0Probe) T0Cur = T0Relink; if (W3LeaveSync && (LiveSegOn || ReachRec)) ReachSync(cpu, h); continue; }   // W3 join: S3's record sync (X86_X64W3LEAVESYNC=0 takes it out; not proven safe)   // W3-S4-link: X86_X64LINK=run
                        cpu.Ip = ipd + (uint)rec.Arg0; cpu.NextIp = ipd + (uint)rec.Arg1; cpu.Cycle = *(long*)(h + XCycle); cpu._steps = *(int*)(h + XSteps) + 1;
                        if (T0Probe) T0Ret(cpu, T0LeaveRet);
                        return OK;
                    case XC_LEAVE_IP:
                        RunLeaves++;
                        if (LinkCfg.Run && LinkLeave(cpu, h, ref bi, ref ipd, (uint)rec.Arg1, ref at)) { if (T0Probe) T0Cur = T0Relink; if (W3LeaveSync && (LiveSegOn || ReachRec)) ReachSync(cpu, h); continue; }   // W3 join: S3's record sync (X86_X64W3LEAVESYNC=0 takes it out; not proven safe)   // W3-S4-link: X86_X64LINK=run
                        cpu.Ip = ipd + (uint)rec.Arg0; cpu.NextIp = (uint)rec.Arg1; cpu.Cycle = *(long*)(h + XCycle); cpu._steps = *(int*)(h + XSteps) + 1;
                        if (T0Probe) T0Ret(cpu, T0LeaveRet);
                        return OK;
                    case XC_STEP:
                    {
                        int k = (int)(rec.Arg1 & 0xffff), w = (int)(rec.Arg1 >> 16) & 0xff;
                        if (w == (int)X64Why.Budget)   // W3-S1: the budget ends inside the run that starts at k: the twin from k on, or the interpreter
                        {
                            if (bi.S1Twin == null) { if (T0Probe) T0Ret(cpu, T0Other); return S1Tail(cpu, bi, k, ipd + (uint)rec.Arg0, *(long*)(h + XCycle), *(int*)(h + XSteps), false); }
                            S1TwinHeads++; bi = bi.S1Twin; at = bi.Native + bi.Entry[k];
                            if (T0Probe) T0Cur = T0Other;
                            continue;
                        }
                        if (RefillOn && RfMutant == 17 && (uint)rec.Arg1 >> 24 != 0 && bi.RfDev is { } rm && rm[k] >= RfStopAt && k + 1 < bi.Entry.Length) { at = bi.Native + bi.Entry[k + 1]; continue; }   // (planted error, TEST ONLY)
                        if (RfCount && (uint)rec.Arg1 >> 24 != 0 && bi.RfDev is { } rc0 && rc0[k] >= RfStopAt) RfStopped++;
                        if (RefillOn && ((uint)rec.Arg1 >> 24) is uint rd && rd != 0 && (bi.RfDev is not { } rv || rv[k] < RfStopAt) && (RfCount ? RefillAsk(cpu, bi, k, ipd + (uint)rec.Arg0, (uint)(rec.Arg0 >> 32), rd) : RefillTry(cpu, bi, k, ipd + (uint)rec.Arg0, (uint)(rec.Arg0 >> 32), rd)))
                        {   // lane REFILL (X86_X64REFILL): the TLB entry was filled: the same instruction again (nothing of it was done or counted)
                            at = bi.Native + bi.Entry[RfMutant == 6 && k + 1 < bi.Entry.Length ? k + 1 : k]; if (RfMutant == 20) RfSeamMut(h); if (T0Probe) T0Cur = T0StepGo;
                            continue;
                        }
                        if ((uint)rec.Arg1 >> 24 != 0 && bi.RfSlow is { } sl && sl[k] != 0)
                        {   // lane REFILL's seam for FORMS7: refused, or no longer asked: the slow-memory helper instead of the interpreter step
                            rec.Arg0 = (ulong)(bi.Native + (nint)(uint)sl[k]); rec.Arg1 = (uint)k | (uint)(sl[k] >> 32) << 16;
                            if (RfMutant == 19) { at = (nint)rec.Arg0; continue; }   // (planted error, TEST ONLY)
                            goto case XC_HELPER;
                        }
                        RunInterp[bi.R.Ins[k].Kind, w < (int)X64Why.Count ? w : 0]++; RunSteps++;
                        if (DosCfg.Sizes) DosStepCensus(cpu, bi, k);   // W3B-B1-dos (X86_X64DOS=sizes)
                        long cyc = *(long*)(h + XCycle); int st = *(int*)(h + XSteps);
                        if (cyc == cyc0 && st == st0) RunStepsAtEntry++;
                        if (CountOn) ReachStep(cpu, bi, k, w, cyc == cyc0 && st == st0);   // W3-S3
                        if (T0Probe) T0Mark(T0StepPre);
                        int r = HardDevMut != 0 ? HardDevStep(cpu, ipd + (uint)rec.Arg0, cyc, st) /* W3-S6 */ : cpu.JInterp(ipd + (uint)rec.Arg0, cyc, st);                        // as the IL's out-of-line instruction; then back to Exec1
                        if (SegLdOn && w == (int)X64Why.SegLd && (r == OK || SegLdMut == 54)) SegLdStepped(cpu, bi, k);   // SEGLOAD (X86_X64SEGLOAD): the load is kept for the next time
                        if (T0Probe) { T0Mark(T0StepBody); T0Cur = T0StepGo; }
                        // W3 join (S3 x S4): both lanes go on natively after an interpreter step. S4's first (it also finds another block), then S3's. When S4 says no, the
                        // X-record, bi, ipd and at are as before; on two of its "no" exits it has already set cpu._c16 = false and cpu._spm = cpu.SpMask (what Step1 does at its
                        // start): harmless, S3's ReachResume (JStill) and the interpreter's Step1 set both again before they are read (review REV-W3, section 1).
                        long w3f = W3Mut != 0 ? LinkN[LnStepFall] : 0;   // (test only: X86_X64W3MUT 5 / 6)
                        if (LinkCfg.Step && r == OK && LinkAfterStep(cpu, h, ref bi, k, ref ipd, ref at)) { if ((LiveSegOn || ReachRec) && !(W3Mut != 0 && W3MutSkip(w3f))) ReachSync(cpu, h); W3N[0]++; continue; }   // W3-S4-link: X86_X64LINK=step; W3 join: + S3's record sync on S4's resume path
                        if (r == OK && ReachResumeOn && ReachResume(cpu, bi, k, h, ipd, ref at)) { W3N[1]++; continue; }   // W3-S3 (X86_X64RESUME: on at instruction k + 1)
                        if (T0Probe) T0Ret(cpu, T0StepRet);
                        return r == OK ? OK : r == FAIL ? FAIL : JIT_END;
                    }
                    case XC_HELPER:
                    {
                        int k = (int)(rec.Arg1 & 0xffff), id = (int)(rec.Arg1 >> 16) & 0xff;
                        RunHelpers++;
                        if (CountOn) ReachHelp(cpu, bi, k, id);   // W3-S3
                        long cyc = *(long*)(h + XCycle) + bi.Cost[k]; int st = *(int*)(h + XSteps);
                        if (T0Probe) T0Mark(T0HelpPre);
                        if (ClkFix && ClkMut != 6) { long cc = ClkMut == 7 ? cyc - bi.Cost[k] : cyc; if (ClkCount) cpu.JClkBegin(cc); else cpu.Cycle = cc; }   // lane CLK (X86_CLKFIX, default on): a helper that reaches a memory-mapped device gives it the instruction's clock, as the interpreter (cyc has the instruction's cost: the interpreter adds it before the access); X86_CLKMUT=6 is the planted defect "not done"
                        int r = HardDevMut != 0 ? HardDevHelper(_helpers[id], cpu, bi, k, ref cyc) /* W3-S6 */ : ((delegate*<I386, BlockInfo, int, ref long, int>)_helpers[id])(cpu, bi, k, ref cyc); if (ClkCount) cpu.JClkEnd();
                        if (T0Probe) { T0Mark(T0Help0 + (id & 255)); T0Cur = T0HelpGo; }
                        if (r == HStepped) { RunHelperLeaves++; if (T0Probe) T0Ret(cpu, T0HelpRet); return OK; }   // FORMS7 (X86_X64PIT): the helper did the instruction as an interpreter step does and something ended the batch or moved the CPU: Ip / NextIp / Cycle / _steps are the step's
                        if (r == HFail) { RunHelperFails++; cpu.Ip = ipd + bi.IpRel[k]; cpu.Cycle = cyc; cpu._steps = st; if (T0Probe) T0Ret(cpu, T0HelpRet); return FAIL; }   // (JExitFail)
                        st--;
                        if (r != HOk || st <= 0)
                        {
                            if (r != HOk) RunHelperLeaves++;
                            cpu.Ip = ipd + bi.IpRel[k]; cpu.NextIp = ipd + bi.NextRel[k]; cpu.Cycle = cyc; cpu._steps = st + 1;
                            if (T0Probe) T0Ret(cpu, T0HelpRet);
                            return OK;
                        }
                        *(long*)(h + XCycle) = RunsOn && bi.S1Rem != null ? cyc + st : cyc /* W3-S1 */; *(int*)(h + XSteps) = st;
                        *(nint*)(h + XTlbR) = (nint)(cpu._tlbTag + (cpu.Cpl == 3 ? 2 * TlbSize : 0));
                        if ((LiveSegOn || ReachRec) && !(W3Mut == 3 && LinkCfg.Step)) ReachSync(cpu, h);   // W3-S3 (lane L5's core_liveseg.patch: a helper may have loaded a segment register); X86_X64W3MUT=3: test only
                        if (FlowChain != 0) FlowChainResume(cpu, h);   // lane Flow: the helper may have written code lines
                        at = (nint)rec.Arg0;
                        continue;
                    }
                    default:
                        RunLegacy++;
                        if ((uint)rc > 15) throw new InvalidOperationException($"x64: native code left with exit code {rc}, which the dispatcher does not know (a backend bug)");
                        if (T0Probe) T0Ret(cpu, T0Other);
                        return rc;
                }
            }
        }

        // ---- the runtime's own tests (X64Tests.BackendSeam): no CPU; a private state block, a budget that never ends
        private byte* _bare;
        internal byte* StateForTests() { if (_bare == null) _bare = (byte*)NativeMemory.AllocZeroed(HotState.Size); return _bare; }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private int RunBare(BlockInfo bi, int entry)
        {
            byte* h = StateForTests();
            *(uint*)(h + XIpD) = 0; *(long*)(h + XCycle) = 0; *(int*)(h + XSteps) = 1 << 30;
            X64ExitRec rec = default;
            int rc = _gated ? _rt!.EnterGated(h, bi.Native + bi.Entry[entry], &rec) : _rt!.Enter(h, bi.Native + bi.Entry[entry], &rec);
            return rc is XC_LEAVE or XC_LEAVE_IP ? OK : rc == XC_STEP ? JIT_DECLINE : rc;
        }

        /// <summary>For helpers: the effective address of instruction k's memory operand from the guest registers in HotState.R (as the
        /// IL's `ea` local: Disp + base + (index &lt;&lt; scale), 16-bit addressing masked).</summary>
        internal static uint HelperEa(I386 cpu, in DEntry e)
        {
            uint ea = e.Disp;
            if (e.Base < 8) ea += Unsafe.Add(ref cpu._h.R0, e.Base);
            if (e.Index < 8) ea += Unsafe.Add(ref cpu._h.R0, e.Index) << e.Scale;
            return e.A16 ? ea & 0xffff : ea;
        }
    }
}
