// x64 megasprint, wave 3B, lane B2-forms: instructions that still left native code outside StarCraft and Age of Empires.
// Owner: lane B2-forms. Everything of the lane is in this file; the hooks in shared files are marked "// W3-B2" (list: reports/B2-forms.md).
//
// WHAT IS HERE (every switch default OFF; with all of them off no byte of emitted code and no dispatcher path changes)
//   X86_X64STI=1    STI (FB) and PAUSE (F3 90) natively. Measured: the Windows 2000 start spins in `pause; sti; nop; nop; cli; cmp; jz`
//                   (396 M of each per 1200 frames, 2 interpreter steps and 3 native entries per turn of a 7-instruction loop); the
//                   Win98 start has `sti; nop; nop; cli; jmp` 9.6 M times.
//                   The interpreter's STI:  if (GetIOPL() < Cpl) #GP(0);  Flags |= IF;  if (Intr || _steps < 2) _steps = 2;
//                   (the interrupt window: exactly one more instruction runs, then the batch ends and the pending interrupt is taken).
//                   Native: three guards, then `or [Flags], IF`:
//                     IOPL >= CPL            (else the interpreter raises #GP)
//                     no interrupt pending   (Intr is set only in C# (I386.RaiseIrq: the PIC), never while native code runs; the
//                                             dispatcher copies it into the CPU's record before every native entry, after every helper
//                                             and before every resume: FormsSync, called by lane S3's ReachSync)
//                     XSteps >= 2            (XSteps at an instruction = the interpreter's _steps at it; with less the interpreter makes
//                                             the batch one instruction longer)
//                   With all three true the interpreter's STI changes nothing but IF, so the native form is the same instruction; with
//                   one false the guard restarts the instruction in the interpreter, which does all of it (counted INTERP/Guard).
//                   PAUSE: the interpreter's case 90 after an F3 prefix returns at once (the clock: the opcode's cost, in the table).
//   X86_X64SLOWH=1  the slow-memory restart of MOV Ev, Gv / MOV Gv, Ev / an x87 memory form (X64Why.MemSlow: a TLB miss, device
//                   memory, a clear dirty bit, a limit) calls a helper instead of making an interpreter step: the helper has the
//                   decoded instruction, the interpreter step decodes it again and the resume after it tests the block again.
//                   Measured: Quake II on the Voodoo 1 stores its triangle setup straight into the card's registers
//                   (14.1 M MOV stores, 11.4 M FSTP, 2.0 M MOV loads per 2000 frames).
//                   MOV: helper 224 below (TranslateE + Store / Load, as the interpreter's MovEGCore / MovGECore). x87: helper 225,
//                   which is lane L7's own whole-instruction helper (HidFpu, the one X86_X64FPU=helper uses for every form) after
//                   the CPU's clock is made current. Both write cpu.Cycle first: a memory-mapped device may read the machine clock
//                   (review REV-B2, FIX 1: the dispatcher's helper path does not, the interpreter step it replaces does).
//                   Nothing is emitted in the block's hot path: only the cold restart stub changes.
//   X86_X64POPF=1   POPFD (9D), 32-bit operand size, 32-bit stack, paging on (so CR0.PE is set). Measured: the Win98 start makes
//                   4.77 M interpreter steps for it per 12500 frames, AoE 548 K per 2000.
//                   The interpreter's PopF (I386.Exec.cs): VM with IOPL < 3 -> #GP; mask = VM (+ IOPL when CPL > 0, + IF when
//                   IOPL < CPL); Flags = (Flags & mask) | (the popped dword & ~mask); &= FlagsMask; |= 2; CcMask = 0; ESP += 4;
//                   then END (the batch ends) when an interrupt is pending and IF is now set, or always on a strict model.
//                   Native: guards before the first write: the stack read (lane L5's MemStack), VM clear, NO INTERRUPT PENDING
//                   (so the END case never happens here; with one pending the interpreter does the whole instruction, whatever
//                   IF becomes); then the same mask from the record's CPL and the old IOPL. Not on a strict model or a 286 (its
//                   FlagsMask changes at run time), not in 16-bit code, not with a prefix.
//   X86_X64FORMS2=1 STI and SLOWH (one of them =0 takes it out again). X86_X64POPF and X86_X64PIT are NOT part of it.
//   X86_X64PIT=1    (lane FORMS7) IN AL from the timer's ports 40h - 42h (E4 ib, EC with DX there) and OUT 43h, AL with a counter-latch
//                   command (AL bits 7-6 not 3, bits 5-4 = 0; E6 43, EE with DX = 43h) through a helper instead of an interpreter step,
//                   for ANY guest code that has these instructions in a 32-bit block. Measured: Age of Empires' waits read the timer 243 times
//                   a frame (out 43h; in 40h; in 40h: reports/LEADCOUNT.md section 4). Everything else (another port in DX, another
//                   command, a prefix, 16-bit code, so V86 and real mode too, an old or strict CPU model) stays an interpreter step.
//                   The helper is the interpreter's own instruction, in its order: the clock with the instruction's cost, CheckIoperm (CPL / IOPL
//                   / VM / the TSS bitmap, with its faults), the port, AL. The port: IX86TimerPorts (the board's own code for a plain timer
//                   access: its wait state, then the 8254; it says no when anything else could see the access) or the ordinary bus call; after an
//                   ordinary call the budget, HLT, NextIp, the clock, CR0 / CR3, the segments and the block's code are tested, and when one moved the
//                   dispatcher leaves with exactly the interpreter step's state (HStepped).
// The lane's SHLD / SHRD and its entry copies (X86_X64ECOPY) are NOT here: the join has lane B1's SHLD / SHRD (X86_X64DOS=shd), and the entry
// copies had no proven gain and one loss (reports/B2-forms.md 9). Both are in the branch x64-B2-forms.
//   X86_X64FORMSMUT=n (TEST ONLY) a planted defect: 1 STI without the pending-interrupt test, 2 STI without the budget test, 3 STI
//                   without the IOPL test, 6 the slow MOV helper stores register Rm, 7 PAUSE costs one clock unit more, 9 the slow MOV
//                   helper loads into the next register, 10 POPF without the pending-interrupt test, 11 POPF at CPL > 0 takes the popped
//                   IOPL, 12 POPF with IOPL < CPL takes the popped IF, 13 POPF leaves the lazy-flag mask, 14 POPF without the VM test
//                   (cannot be caught: no VM86 code in a 32-bit block), 15 POPF keeps the old VM bit out, 19 the slow MOV helper gives a
//                   device the clock of the instruction's start of the run, 20 the same for the x87 slow helper, 21 the record (CPL, pending interrupt) is
//                   not copied at the first sync after a slow-memory helper, 22 lane S3's decoder takes a SIB byte with no index and scale 1-3 on an i386.
//                   PIT: 30 the helper's clock without the instruction's cost, 31 no wait state, 32 no CheckIoperm, 33 OUT 43h without the
//                   test of AL, 34 the end of the batch is not seen, 35 IN AL, DX without the test of DX, 36 AL is not written.
//
// X86_X64COUNT=1 prints the lane's line: compile-time sites and run-time helper calls ("x86 x64 forms (B2):").

using System.Runtime.CompilerServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    /// <summary>X86_X64FORMSMUT=31 (test only): the timer's fast path without the wait state.</summary>
    internal static readonly int PitMutNoWait = Environment.GetEnvironmentVariable("X86_X64FORMSMUT") == "31" ? 1 : 0;

    private sealed unsafe partial class X64Backend
    {
        private const int HidMovSlow = 224, HidFpuSlow = 225, HidPitIn = 226 /* - 228: ports 40h - 42h */, HidPitInDx = 229, HidPitLatch = 230;   // (225: lane L7's x87 helper with the clock made current first, see HFpuSlow)

        private static bool FormsEnv(string name)
            => Environment.GetEnvironmentVariable("X86_X64FORMS2") == "1" ? Environment.GetEnvironmentVariable(name) != "0" : Environment.GetEnvironmentVariable(name) == "1";
        /// <summary>For lane S3's ReachRec (a static initialiser in another file: this reads the environment, no field of this file).</summary>
        internal static bool FormsRecEnv() => FormsEnv("X86_X64STI") || Environment.GetEnvironmentVariable("X86_X64POPF") == "1";
        internal static readonly bool FormsStiOn = FormsEnv("X86_X64STI"), FormsSlowOn = FormsEnv("X86_X64SLOWH");
        /// <summary>The lane takes the DK_INTERP handler (and gives what it does not know to lane S3's, or to the interpreter).</summary>
        internal static readonly bool FormsPopfOn = Environment.GetEnvironmentVariable("X86_X64POPF") == "1";
        internal static readonly bool FormsPitOn = Environment.GetEnvironmentVariable("X86_X64PIT") == "1";
        /// <summary>The record's two fields are kept current (STI and POPF read them).</summary>
        internal static readonly bool FormsRecOn = FormsStiOn || FormsPopfOn;
        internal static readonly bool FormsDecOn = FormsStiOn || FormsPopfOn || FormsPitOn;
        internal static readonly int FormsMut = int.TryParse(Environment.GetEnvironmentVariable("X86_X64FORMSMUT"), out int fm) ? fm : 0;

        /// <summary>Compile-time sites: 0 STI, 1 PAUSE, 2 timer IN, 3 timer latch, 4 slow stub MOV store, 5 slow stub MOV load, 6 slow stub x87, 7 POPF.</summary>
        internal static readonly long[] FormsSites = new long[8];
        /// <summary>Run-time calls of the slow MOV helper: 0 stores, 1 loads (faults included), 2 faults, 3 left (the block's code changed).</summary>
        internal static readonly long[] FormsSlowRuns = new long[4];
        /// <summary>Run-time calls of the timer helpers: 0 reads, 1 latches, 2 of them through the ordinary bus call, 3 of them that left as a step (HStepped), 4 I/O permission faults.</summary>
        internal static readonly long[] FormsPitRuns = new long[5];

        // The record: two fields after P200's per-segment inputs (SpIn), which are after lane S3's and L5's.
        //   SyCpl   u32  the CPL          SyIntr  u32  1 = an interrupt is pending (I386.Intr)
        internal const int SyCpl = SpSize, SyIntr = SpSize + 4, SySize = SpSize + 8;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void FormsSync(I386 cpu, byte* r)
        {
            if (FormsMut == 21 && _formsMutSkip) { _formsMutSkip = false; return; }   // (21: planted defect, no copy after a slow-memory helper; FormsMut is read-only: nothing is left of this line without it)
            *(uint*)(r + SyCpl) = (uint)cpu.Cpl;
            *(uint*)(r + SyIntr) = cpu.Intr ? 1u : 0u;
            if (SegLdMut == 61) { *(uint*)(r + SlOfs) = (uint)cpu.Cpl; *(uint*)(r + SlDirty) = cpu.Intr ? 1u : 0u; }   // (planted error of join W7, TEST ONLY: the two fields lie on SEGLOAD's)
        }

        private static bool _formsMutSkip; private static int _formsSaid;

        partial void RegisterForms()
        {
            if (FormsDecOn) Register(DK_INTERP, EmitFormsB2);
            if (FormsSlowOn) { RegisterHelper(HidMovSlow, &HMovSlow); RegisterHelper(HidFpuSlow, &HFpuSlow); }
            if (FormsPitOn) { RegisterHelper(HidPitIn, &HPitIn40); RegisterHelper(HidPitIn + 1, &HPitIn41); RegisterHelper(HidPitIn + 2, &HPitIn42); RegisterHelper(HidPitInDx, &HPitInDx); RegisterHelper(HidPitLatch, &HPitLatch); }
            if ((FormsDecOn || FormsSlowOn) && Interlocked.Exchange(ref _formsSaid, 1) == 0)
                Console.Error.WriteLine($"x86 x64 backend: lane B2-forms / FORMS7: sti {(FormsStiOn ? "ON" : "off")}, slowh {(FormsSlowOn ? "ON" : "off")}, popf {(FormsPopfOn ? "ON" : "off")}, pit {(FormsPitOn ? "ON" : "off")}{(RunsOn ? "; X86_X64RUNS is on: this lane's forms are NOT used with it" : "")}");
            if (FormsMut != 0) Console.Error.WriteLine($"x86 x64 forms: X86_X64FORMSMUT={FormsMut}: A PLANTED DEFECT IS ON (test only)");
        }

        internal static string FormsSummary()
        {
            if (!CountOn || !(FormsDecOn || FormsSlowOn)) return "";
            long S(int i) => Interlocked.Read(ref FormsSites[i]);
            return Environment.NewLine + $"  x86 x64 forms (B2): switches sti {(FormsStiOn ? 1 : 0)} slowh {(FormsSlowOn ? 1 : 0)}; native sites compiled: sti {S(0)} pause {S(1)} popf {S(7)} (switch {(FormsPopfOn ? 1 : 0)}); "
                + $"slow-memory stubs compiled: mov store {S(4)} mov load {S(5)} x87 {S(6)}; slow mov helper calls: stores {FormsSlowRuns[0]} loads {FormsSlowRuns[1]} faults {FormsSlowRuns[2]} left for changed code {FormsSlowRuns[3]}"
                + (FormsPitOn ? $"; timer (X86_X64PIT) sites: in {S(2)} latch {S(3)}; calls: in {FormsPitRuns[0]} latch {FormsPitRuns[1]}, by the ordinary bus {FormsPitRuns[2]}, left as a step {FormsPitRuns[3]}, permission faults {FormsPitRuns[4]}" : "");
        }

        // ---------------------------------------------------------------------------------------------------------------- DK_INTERP
        private static bool FormsRest(Ctx c) => ReachOn ? EmitReachForm(c) : c.Interp(X64Why.InterpForm);

        /// <summary>The DK_INTERP handler with one of the lane's switches: STI, PAUSE, SHLD / SHRD imm; everything else as before.</summary>
        private static bool EmitFormsB2(Ctx c)
        {
            var cpu = c.Cpu;
            int len = c.E.Len;
            Span<byte> b = stackalloc byte[16];
            if (cpu == null || cpu._old || cpu._sx || RunsOn || c.R.C16 || len < 1 || len > 15 || !ReachBytes(c.R, c.Pa, len, b)) return FormsRest(c);
            var a = c.A;
            if (FormsStiOn && len == 1 && b[0] == 0xfb)
            {
                if (c.Denied("forms-sti")) return c.Interp(X64Why.Denied);
                a.MovRM(8, Ctx.T1, St(XSeg)); a.TestRR(8, Ctx.T1, Ctx.T1); c.GuardJcc(X64Cc.E, X64Why.Guard);   // (no record: the interpreter)
                if (FormsMut != 3)
                {
                    a.MovRM(4, Ctx.T0, St(HotState.OfsFlags)); a.ShiftRI(X64Sh.Shr, 4, Ctx.T0, 12); a.AluRI(X64Alu.And, 4, Ctx.T0, 3);
                    a.AluRM(X64Alu.Cmp, 4, Ctx.T0, new X64M(Ctx.T1, SyCpl));
                    c.GuardJcc(X64Cc.B, X64Why.Guard);
                }
                if (FormsMut != 1) { a.AluMI(X64Alu.Cmp, 4, new X64M(Ctx.T1, SyIntr), 0); c.GuardJcc(X64Cc.NE, X64Why.Guard); }
                if (FormsMut != 2) { a.AluMI(X64Alu.Cmp, 4, St(XSteps), 2); c.GuardJcc(X64Cc.L, X64Why.Guard); }
                a.AluMI(X64Alu.Or, 4, St(HotState.OfsFlags), unchecked((int)IF));
                c.FlagsTouched();
                Interlocked.Increment(ref FormsSites[0]);
                return true;
            }
            if (FormsStiOn && len == 2 && b[0] == 0xf3 && b[1] == 0x90)
            {
                if (c.Denied("forms-pause")) return c.Interp(X64Why.Denied);
                if (FormsMut == 7) c.Cost[c.K] += 1;
                Interlocked.Increment(ref FormsSites[1]);
                return true;                                                  // (nothing to do: the edge counts the clock and the step)
            }
            if (FormsPopfOn && len == 1 && b[0] == 0x9d && c.R.Pg && !cpu._strict && !cpu._is286)
            {
                if (c.Denied("forms-popf")) return c.Interp(X64Why.Denied);
                a.MovRR(4, Ctx.T3, X64Map.Esp);
                if (!c.MemStack(Ctx.T3, 4, false, out var ms)) return c.Interp(c.MemWhy);
                a.MovRM(4, Ctx.T0, ms);                                                              // T0 = the popped dword
                a.MovRM(8, Ctx.T1, St(XSeg)); a.TestRR(8, Ctx.T1, Ctx.T1); c.GuardJcc(X64Cc.E, X64Why.Guard);   // (no record: the interpreter)
                a.MovRM(4, Ctx.T2, St(HotState.OfsFlags));                                           // T2 = the old flags
                if (FormsMut != 14) { a.TestRI(4, Ctx.T2, unchecked((int)VM)); c.GuardJcc(X64Cc.NE, X64Why.Guard); }
                if (FormsMut != 10) { a.AluMI(X64Alu.Cmp, 4, new X64M(Ctx.T1, SyIntr), 0); c.GuardJcc(X64Cc.NE, X64Why.Guard); }
                a.MovRM(4, Ctx.T3, new X64M(Ctx.T1, SyCpl));                                         // T3 = the CPL (the record is not needed after it)
                a.MovRR(4, Ctx.T1, Ctx.T2); a.ShiftRI(X64Sh.Shr, 4, Ctx.T1, 12); a.AluRI(X64Alu.And, 4, Ctx.T1, 3);   // the old IOPL
                int l1 = a.NewLabel(), l2 = a.NewLabel();
                a.AluRR(X64Alu.Cmp, 4, Ctx.T1, Ctx.T3);
                a.MovRI(4, Ctx.T1, FormsMut == 15 ? 0 : unchecked((int)VM));                         // T1 = the mask of kept bits (MOV: the host flags stay)
                a.Jcc(X64Cc.AE, l1, true);
                if (FormsMut != 12) a.AluRI(X64Alu.Or, 4, Ctx.T1, unchecked((int)IF));               // IOPL < CPL: IF stays
                a.Bind(l1);
                a.TestRR(4, Ctx.T3, Ctx.T3); a.Jcc(X64Cc.E, l2, true);
                if (FormsMut != 11) a.AluRI(X64Alu.Or, 4, Ctx.T1, unchecked((int)IOPL));             // CPL > 0: IOPL stays
                a.Bind(l2);
                a.AluRR(X64Alu.And, 4, Ctx.T2, Ctx.T1);                                              // old & mask
                a.AluRI(X64Alu.Xor, 4, Ctx.T1, -1); a.AluRR(X64Alu.And, 4, Ctx.T0, Ctx.T1);          // popped & ~mask
                a.AluRR(X64Alu.Or, 4, Ctx.T0, Ctx.T2);
                a.AluRI(X64Alu.And, 4, Ctx.T0, unchecked((int)cpu.FlagsMask)); a.AluRI(X64Alu.Or, 4, Ctx.T0, 2);
                a.MovMR(4, St(HotState.OfsFlags), Ctx.T0);
                if (FormsMut != 13) a.MovMI(4, St(HotState.OfsCcMask), 0);
                a.Lea(4, X64Map.Esp, new X64M(X64Map.Esp, 4));
                c.FlagsTouched();
                Interlocked.Increment(ref FormsSites[7]);
                return true;
            }
            if (FormsPitOn && !cpu._strict && (len == 2 ? b[0] is 0xe4 && b[1] is >= 0x40 and <= 0x42 || b[0] == 0xe6 && b[1] == 0x43 : len == 1 && b[0] is 0xec or 0xee))
            {
                if (c.Denied("forms-pit")) return c.Interp(X64Why.Denied);
                bool latch = b[0] is 0xe6 or 0xee;
                if (len == 1 && !(FormsMut == 35 && !latch))
                {   // the port is in DX: the timer's, or the interpreter
                    a.MovzxRR(4, Ctx.T0, 2, Ctx.G(2)); a.AluRI(X64Alu.Sub, 4, Ctx.T0, latch ? 0x43 : 0x40); a.AluRI(X64Alu.Cmp, 4, Ctx.T0, latch ? 0 : 2); c.GuardJcc(X64Cc.A, X64Why.Guard);
                }
                if (latch && FormsMut != 33)
                {   // a counter-latch command: bits 5-4 = 0 and bits 7-6 not 3 (3 = read back)
                    a.TestRI(4, Ctx.G(0), 0x30); c.GuardJcc(X64Cc.NE, X64Why.Guard);
                    a.MovRR(4, Ctx.T0, Ctx.G(0)); a.AluRI(X64Alu.And, 4, Ctx.T0, 0xc0); a.AluRI(X64Alu.Cmp, 4, Ctx.T0, 0xc0); c.GuardJcc(X64Cc.E, X64Why.Guard);
                }
                Interlocked.Increment(ref FormsSites[latch ? 3 : 2]);
                c.Helper(latch ? HidPitLatch : len == 1 ? HidPitInDx : HidPitIn + b[1] - 0x40);
                return true;
            }
            return FormsRest(c);
        }

        // ---------------------------------------------------------------------------------------------------------------- the timer's ports
        private static int HPitIn40(I386 cpu, BlockInfo b, int k, ref long cyc) => PitPort(cpu, b, k, cyc, 0x40, false);
        private static int HPitIn41(I386 cpu, BlockInfo b, int k, ref long cyc) => PitPort(cpu, b, k, cyc, 0x41, false);
        private static int HPitIn42(I386 cpu, BlockInfo b, int k, ref long cyc) => PitPort(cpu, b, k, cyc, 0x42, false);
        private static int HPitInDx(I386 cpu, BlockInfo b, int k, ref long cyc) => PitPort(cpu, b, k, cyc, FormsMut == 35 ? 0x40 : (int)cpu.LReg(16, 2), false);
        private static int HPitLatch(I386 cpu, BlockInfo b, int k, ref long cyc) => PitPort(cpu, b, k, cyc, 0x43, true);

        /// <summary>The interpreter's In(8, port) / Out(8, port) (I386.Exec.cs), whole. <paramref name="cyc"/> has the instruction's cost, as the
        /// interpreter's Cycle has at the access.</summary>
        private static int PitPort(I386 cpu, BlockInfo b, int k, long cyc, int port, bool wr)
        {
            cpu.Cycle = FormsMut == 30 ? cyc - b.Cost[k] : cyc;
            FormsPitRuns[wr ? 1 : 0]++;
            if ((cpu.Cr0 & 1) != 0 && (cpu.Cpl > cpu.GetIOPL() || (cpu._h.Flags & VM) != 0) && FormsMut != 32)
            {   // (CheckIoperm's own first test, so that ring 0 does not pay for the rest)
                PitPrep(cpu, b, k);
                if (!cpu.CheckIoperm(port, 8)) { FormsPitRuns[4]++; return HFail; }
            }
            if (cpu._timer != null && cpu.Debug == null)
            {
                if (wr) { if (cpu._timer.TimerLatch((byte)cpu.LReg(8, 0))) return HOk; }
                else if (cpu._timer.TimerIn(port, out byte v)) { if (FormsMut != 36) cpu.SReg(8, 0, v); return HOk; }
            }
            // the ordinary bus: whatever is there may end the batch or change the CPU
            FormsPitRuns[2]++;
            PitPrep(cpu, b, k);
            int st = *(int*)((byte*)cpu._hAddr + XSteps); long c0 = cpu.Cycle; uint nip = cpu.NextIp, gen = cpu.SegGen, cr0 = cpu.Cr0, cr3 = cpu.Cr3;
            cpu._steps = st;
            if (wr) cpu.PortOut(8, port, cpu.LReg(8, 0)); else cpu.SReg(8, 0, cpu.PortIn(8, port));
            if ((cpu._steps != st || cpu.Halt || cpu.NextIp != nip || cpu.Cycle != c0 || cpu.SegGen != gen || cpu.Cr0 != cr0 || cpu.Cr3 != cr3) && FormsMut != 34) { FormsPitRuns[3]++; return HStepped; }
            return b.CodeSame(cpu) ? HOk : HLeave;
        }
        private static void PitPrep(I386 cpu, BlockInfo b, int k)
        {
            var e = b.Ins(k);
            cpu.JPrep(b.Ip(cpu, k), b.NextIp(cpu, k), b.Pa(k) + e.Len, false, false, -1, 0, 0, 0, 0);
        }


        // ---------------------------------------------------------------------------------------------------------------- slow memory
        /// <summary>MOV Ev, Gv / MOV Gv, Ev (88 - 8B, A0 - A3) with a memory operand, whole: the interpreter's MovEGCore / MovGECore
        /// after its decode (the dispatcher counted the clock: the region's cost has the memory operand).</summary>
        private static int HMovSlow(I386 cpu, BlockInfo b, int k, ref long cyc)
        {
            var e = b.Ins(k);
            int bits = e.Bits;
            // The clock a device sees (PcMachine.Clock = Cpu.Cycle + idle: the VGA status an NV card mirrors in its registers, CGA
            // snow): the interpreter step this helper replaces has the instruction's whole cost counted at its access (JInterp sets
            // Cycle, Exec1 adds the opcode's and DecodeModrm the memory operand's cost before the access). The dispatcher does not
            // write cpu.Cycle before a helper, so the helper does (review REV-B2, FIX 1).
            cpu.Cycle = FormsMut == 19 ? cyc - b.Cost[k] : cyc;
            if (FormsMut == 21) _formsMutSkip = true;
            cpu.JPrep(b.Ip(cpu, k), b.NextIp(cpu, k), b.Pa(k) + e.Len, e.O16, e.A16, e.Seg, e.Mod, e.Reg, e.Rm, HelperEa(cpu, e));
            FormsSlowRuns[e.Kind == DK_MOVEG ? 0 : 1]++;
            if (e.Kind == DK_MOVEG)
            {
                if (!cpu.TranslateE(bits, 2)) { FormsSlowRuns[2]++; return HFail; }
                cpu.WriteE(bits, cpu.LReg(bits, FormsMut == 6 ? e.Rm : e.Reg));
                if (b.CodeSame(cpu)) return HOk;
                FormsSlowRuns[3]++; return HLeave;
            }
            if (!cpu.TranslateE(bits, 1)) { FormsSlowRuns[2]++; return HFail; }
            cpu.SReg(bits, FormsMut == 9 ? (e.Reg + 1) & 7 : e.Reg, cpu.ReadE(bits));
            return HOk;
        }

        /// <summary>An x87 memory form on the slow memory path, whole: lane L7's helper (HidFpu) after the clock is made current, as
        /// HMovSlow (with #NM pending the helper takes the memory cost back and nothing is accessed, so the value written here is
        /// only seen when the access happens). Lane L7's own calls of HidFpu (X86_X64FPU=helper) are not changed.</summary>
        private static int HFpuSlow(I386 cpu, BlockInfo b, int k, ref long cyc)
        {
            cpu.Cycle = FormsMut == 20 ? cyc - b.Cost[k] : cyc;
            if (FormsMut == 21) _formsMutSkip = true;
            return HFpu(cpu, b, k, ref cyc);
        }

        internal sealed partial class Ctx
        {
            /// <summary>The slow-memory helper of instruction k, or 0 (also asked by lane REFILL's RfSlowId).</summary>
            internal int FormsSlowId(int k, X64Why why, out int site)
            {
                site = 0;
                if (!FormsSlowOn || RunsOn || why != X64Why.MemSlow || Cpu == null || Cpu._old || Cpu._sx) return 0;
                var e = R.Ins[k];
                int id;
                if (e.Kind is DK_MOVEG or DK_MOVGE && e.Mod != 3 && e.Bits is 8 or 16 or 32) { id = HidMovSlow; site = e.Kind == DK_MOVEG ? 4 : 5; if (X64Rt.Deny.Name("forms-slowmov")) return 0; }
                else if (e.Kind == DK_FPU && e.Mod != 3) { id = HidFpuSlow; site = 6; if (X64Rt.Deny.Name("forms-slowfpu") || Be._helpers[HidFpu] == 0) return 0; }
                else return 0;
                if (Be._helpers[id] == 0) return 0;
                return id;
            }
            /// <summary>
            /// The cold stub of a failed guard of instruction k (the label is bound): with X86_X64SLOWH and a slow-memory restart of a
            /// MOV or an x87 memory form, the helper exit instead of the interpreter step, then on as after c.Helper (the next
            /// instruction of the region, or out). The guards come before the instruction's first write (contract 2), so the state is
            /// the one at its start, which is what a whole-instruction helper needs. False: nothing emitted.
            /// </summary>
            internal bool FormsSlowStub(int k, X64Why why)
            {
                int id = FormsSlowId(k, why, out int site); if (id == 0) return false;
                var e = R.Ins[k];
                uint pa = R.Pas[k], pe = pa + e.Len;
                int after = A.NewLabel();
                A.LeaRip(X64Map.ExitArg0, after); A.MovRI(4, X64Map.ExitArg1, k | id << 16); A.MovRI(4, X64Map.ExitCode, XC_HELPER); A.JmpTo(Rt.ExitStub);
                A.Bind(after);   // (the dispatcher counted the clock and the step, and checked the budget)
                if (Index.TryGetValue(pe, out int j) && (pe >> 12) == (pa >> 12) && D[j] == D[k] && (j == k + 1 || Join[j])) A.Jmp(B[j]);
                else { A.MovRI(4, X64Map.ExitArg0, pa + D[k]); A.MovRI(4, X64Map.ExitArg1, pe + D[k]); A.MovRI(4, X64Map.ExitCode, XC_LEAVE); A.JmpTo(Rt.ExitStub); }
                Interlocked.Increment(ref FormsSites[site]);
                return true;
            }
        }
    }
}
