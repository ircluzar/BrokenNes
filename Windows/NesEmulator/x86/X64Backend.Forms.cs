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
//   X86_X64SHD=1    SHLD / SHRD Ed, Gd, imm8 (0F A4 / 0F AC), 32-bit operand and address size, register or memory destination.
//                   Measured: Quake DOS 2 x 2.0 M SHRD + 2.0 M SHLD per 2000 frames on the P166, 15 M on the P3.
//                   Reference: I386.Exec.cs ShldShrd (CcSrc1 = x, CcDst = the result, CcDst2 = the result of count - 1 (x itself for
//                   count 1), CcOp SHLD / SHRD, CcMask LOGIC; count & 31 == 0 changes nothing: left to the interpreter).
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
//   X86_X64ECOPY=1  an ENTRY COPY. The core lets a handler use what it knows about the flag record at compile time (CMP then Jcc);
//                   a run that STARTS between the producer and the consumer must not use that, so the core sends those entries to
//                   the interpreter for one step (counted "<kind>/Flags at a run's entry"; its own note says "to do: a cold copy
//                   that tests the record at run time"). Measured: Quake II on the Voodoo 1 does it 2.22 M times per 2000 frames
//                   (one JZ after a TEST whose region ends at the TEST), Quake DOS P3 1.54 M, StarCraft 765 K.
//                   This switch emits, for each such entry, the same instruction once more after the block's hot code, compiled
//                   as the first instruction of a block is (nothing known about the record: every condition is tested at run
//                   time), and goes on at the next instruction's own entry. A handler that says no there keeps the interpreter step.
//                   NOT part of FORMS2.
//   X86_X64FORMS2=1 the first three (one of them =0 takes it out again). X86_X64POPF is NOT part of it (built after its gates).
//   X86_X64FORMSMUT=n (TEST ONLY) a planted defect: 1 STI without the pending-interrupt test, 2 STI without the budget test, 3 STI
//                   without the IOPL test, 4 SHLD / SHRD: CcDst2 from the full count, 5 SHRD takes the source's bits from the wrong
//                   end, 6 the slow MOV helper stores register Rm, 7 PAUSE costs one clock unit more, 8 SHLD / SHRD with a memory
//                   operand does not add the memory cost, 9 the slow MOV helper loads into the next register, 10 POPF without
//                   the pending-interrupt test, 11 POPF at CPL > 0 takes the popped IOPL, 12 POPF with IOPL < CPL takes the
//                   popped IF, 13 POPF leaves the lazy-flag mask, 14 POPF without the VM test, 15 POPF keeps the old VM bit out
//                   (takes the popped one), 16 the entry copy is compiled as if a logic operation had made the record,
//                   17 the entry copy of a decoder-only form with a memory operand counts the memory cost twice,
//                   18 a slow-memory restart of an entry copy takes the helper stub (and goes on in the hot code),
//                   19 the slow MOV helper does not make the CPU's clock current (a device sees the clock of the run's entry),
//                   20 the same for the x87 slow helper (225), 21 the record (CPL, pending interrupt) is not copied at the first
//                   sync after a slow-memory helper (a device write that raises the IRQ, then STI / POPFD).
//                   22 SHLD / SHRD takes a SIB byte with no index and scale 1-3 (equal on this base: the base has no
//                   X86_ACCFIX part 100; the count line shows it, and after the join an i386 model would differ).
//
// X86_X64COUNT=1 prints the lane's line: compile-time sites and run-time helper calls ("x86 x64 forms (B2):").

using System.Runtime.CompilerServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    private sealed unsafe partial class X64Backend
    {
        private const int HidMovSlow = 224, HidFpuSlow = 225;   // (225: lane L7's x87 helper with the clock made current first, see HFpuSlow)

        private static bool FormsEnv(string name)
            => Environment.GetEnvironmentVariable("X86_X64FORMS2") == "1" ? Environment.GetEnvironmentVariable(name) != "0" : Environment.GetEnvironmentVariable(name) == "1";
        /// <summary>For lane S3's ReachRec (a static initialiser in another file: this reads the environment, no field of this file).</summary>
        internal static bool FormsRecEnv() => FormsEnv("X86_X64STI") || Environment.GetEnvironmentVariable("X86_X64POPF") == "1";
        internal static readonly bool FormsStiOn = FormsEnv("X86_X64STI"), FormsShdOn = FormsEnv("X86_X64SHD"), FormsSlowOn = FormsEnv("X86_X64SLOWH");
        /// <summary>The lane takes the DK_INTERP handler (and gives what it does not know to lane S3's, or to the interpreter).</summary>
        internal static readonly bool FormsPopfOn = Environment.GetEnvironmentVariable("X86_X64POPF") == "1";
        /// <summary>The record's two fields are kept current (STI and POPF read them).</summary>
        internal static readonly bool FormsRecOn = FormsStiOn || FormsPopfOn;
        internal static readonly bool FormsDecOn = FormsStiOn || FormsShdOn || FormsPopfOn;
        /// <summary>X86_X64ECOPY=1: entries that must not use the compile-time flag knowledge get a native copy of their instruction.</summary>
        internal static readonly bool FormsEcopyOn = Environment.GetEnvironmentVariable("X86_X64ECOPY") == "1";
        internal static readonly int FormsMut = int.TryParse(Environment.GetEnvironmentVariable("X86_X64FORMSMUT"), out int fm) ? fm : 0;

        /// <summary>Compile-time sites: 0 STI, 1 PAUSE, 2 SHLD, 3 SHRD, 4 slow stub MOV store, 5 slow stub MOV load, 6 slow stub x87, 7 POPF,
        /// 8 entry copies, 9 entries whose handler said no in the copy (the interpreter step stays).</summary>
        internal static readonly long[] FormsSites = new long[10];
        /// <summary>Run-time calls of the slow MOV helper: 0 stores, 1 loads, 2 faults, 3 left (the block's code changed).</summary>
        internal static readonly long[] FormsSlowRuns = new long[4];

        // The record: two fields after lane S3's (which are after lane L5's).
        //   SyCpl   u32  the CPL          SyIntr  u32  1 = an interrupt is pending (I386.Intr)
        internal const int SyCpl = SxSize, SyIntr = SxSize + 4, SySize = SxSize + 8;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void FormsSync(I386 cpu, byte* r)
        {
            if (FormsMut == 21 && _formsMutSkip) { _formsMutSkip = false; return; }   // (21: planted defect, no copy after a slow-memory helper; FormsMut is read-only: nothing is left of this line without it)
            *(uint*)(r + SyCpl) = (uint)cpu.Cpl;
            *(uint*)(r + SyIntr) = cpu.Intr ? 1u : 0u;
        }

        private static bool _formsMutSkip;

        partial void RegisterForms()
        {
            if (FormsDecOn) Register(DK_INTERP, EmitFormsB2);
            if (FormsSlowOn) { RegisterHelper(HidMovSlow, &HMovSlow); RegisterHelper(HidFpuSlow, &HFpuSlow); }
            if (FormsMut != 0) Console.Error.WriteLine($"x86 x64 forms: X86_X64FORMSMUT={FormsMut}: A PLANTED DEFECT IS ON (test only)");
        }

        internal static string FormsSummary()
        {
            if (!CountOn || !(FormsDecOn || FormsSlowOn || FormsEcopyOn)) return "";
            long S(int i) => Interlocked.Read(ref FormsSites[i]);
            return Environment.NewLine + $"  x86 x64 forms (B2): switches sti {(FormsStiOn ? 1 : 0)} shd {(FormsShdOn ? 1 : 0)} slowh {(FormsSlowOn ? 1 : 0)}; native sites compiled: sti {S(0)} pause {S(1)} shld {S(2)} shrd {S(3)} popf {S(7)} (switch {(FormsPopfOn ? 1 : 0)}); "
                + $"slow-memory stubs compiled: mov store {S(4)} mov load {S(5)} x87 {S(6)}; slow mov helper calls: stores {FormsSlowRuns[0]} loads {FormsSlowRuns[1]} faults {FormsSlowRuns[2]} left for changed code {FormsSlowRuns[3]}"
                + (FormsEcopyOn ? $"; entry copies (X86_X64ECOPY) compiled {S(8)}, kept as an interpreter step {S(9)}" : "");
        }

        // ---------------------------------------------------------------------------------------------------------------- DK_INTERP
        private static bool FormsRest(Ctx c) => ReachOn ? EmitReachForm(c) : c.Interp(X64Why.InterpForm);

        /// <summary>The DK_INTERP handler with one of the lane's switches: STI, PAUSE, SHLD / SHRD imm; everything else as before.</summary>
        private static bool EmitFormsB2(Ctx c)
        {
            var cpu = c.Cpu;
            int len = c.E.Len;
            Span<byte> b = stackalloc byte[16];
            if (cpu == null || cpu._old || cpu._sx || c.R.C16 || len < 1 || len > 15 || !ReachBytes(c.R, c.Pa, len, b)) return FormsRest(c);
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
            if (FormsShdOn && FormsShd(c, b, len, out bool right, out int mod, out int reg, out int rm, out int count))
            {
                if (c.Denied("forms-shd")) return c.Interp(X64Why.Denied);
                var e = c.E; X64M m = default; bool mem = mod != 3;
                if (mem)
                {
                    if (!c.MemCan(e.Seg)) return c.Interp(c.MemWhy);
                    c.Ea(Ctx.T3);
                    if (!c.MemAt(Ctx.T3, e.Seg, 4, true, out m)) return c.Interp(c.MemWhy);
                    a.MovRM(4, Ctx.T0, m);
                }
                else a.MovRR(4, Ctx.T0, Ctx.G(rm));
                var sx = right ? X64Sh.Shr : X64Sh.Shl; var sy = right ? X64Sh.Shl : X64Sh.Shr;   // (x moves one way, y's bits come in from the other end)
                c.FlagSrc1(32, Ctx.T0);
                int c2 = FormsMut == 4 ? count + 1 : count;
                if (c2 == 1) c.FlagDst2(32, Ctx.T0);
                else
                {
                    a.MovRR(4, Ctx.T1, Ctx.T0); a.ShiftRI(sx, 4, Ctx.T1, c2 - 1);
                    a.MovRR(4, Ctx.T2, Ctx.G(reg)); a.ShiftRI(sy, 4, Ctx.T2, (33 - c2) & 31);
                    a.AluRR(X64Alu.Or, 4, Ctx.T1, Ctx.T2);
                    c.FlagDst2(32, Ctx.T1);
                }
                a.MovRR(4, Ctx.T1, Ctx.G(reg)); a.ShiftRI(right && FormsMut == 5 ? X64Sh.Shr : sy, 4, Ctx.T1, 32 - count);
                a.ShiftRI(sx, 4, Ctx.T0, count);
                a.AluRR(X64Alu.Or, 4, Ctx.T0, Ctx.T1);
                c.FlagDst(32, Ctx.T0);
                if (mem) a.MovMR(4, m, Ctx.T0); else a.MovRR(4, Ctx.G(rm), Ctx.T0);
                c.FlagOp(right ? Cc.SHRD : Cc.SHLD, LOGIC, 32);
                if (mem && FormsMut != 8) c.Cost[c.K] += cpu._memCost;        // (the interpreter's DecodeModrm; the region's table has the instruction without it)
                Interlocked.Increment(ref FormsSites[right ? 3 : 2]);
                return true;
            }
            return FormsRest(c);
        }

        /// <summary>0F A4 / 0F AC with segment prefixes only, 32-bit operand and address size, count &amp; 31 != 0. True: c.E has the
        /// memory operand's fields as the front-end's decoder sets them (c.Ea works).</summary>
        private static bool FormsShd(Ctx c, Span<byte> b, int len, out bool right, out int mod, out int reg, out int rm, out int count)
        {
            right = false; mod = 3; reg = 0; rm = 0; count = 0;
            int p = 0, seg = -1;
            for (; p < len; p++)
            {
                byte x = b[p];
                if (x == 0x26) seg = SEG_ES; else if (x == 0x2e) seg = SEG_CS; else if (x == 0x36) seg = SEG_SS;
                else if (x == 0x3e) seg = SEG_DS; else if (x == 0x64) seg = SEG_FS; else if (x == 0x65) seg = SEG_GS;
                else break;                                                   // (66 / 67 / F0 / F2 / F3: not this form)
            }
            if (p > 4 || p + 3 > len || b[p] != 0x0f || b[p + 1] is not (0xa4 or 0xac)) return false;
            right = b[p + 1] == 0xac; p += 2;
            uint mr = b[p++];
            mod = (int)(mr >> 6); reg = (int)(mr >> 3 & 7); rm = (int)(mr & 7);
            var e = c.E;
            e.Base = 8; e.Index = 8; e.Scale = 0; e.Disp = 0; e.A16 = false; e.O16 = false; e.SegRaw = (sbyte)seg; e.Seg = (sbyte)seg;
            if (mod != 3)
            {   // (as DcDecodeFast, 32-bit addressing)
                uint disp = 0; int sg = seg;
                if (rm == 4)
                {
                    if (p >= len) return false;
                    uint sib = b[p++]; int bb = (int)(sib & 7);
                    if (bb == 5 && mod == 0) { if (p + 4 > len) return false; disp = BitConverter.ToUInt32(b.Slice(p, 4)); p += 4; }
                    else { e.Base = (byte)bb; if ((bb == 4 || bb == 5) && sg == -1) sg = SEG_SS; }
                    int ii = (int)(sib >> 3 & 7);
                    if (ii != 4) { e.Index = (byte)ii; e.Scale = (byte)(sib >> 6); }
                    else if (sib >= 0x40 && FormsMut != 22) return false;    // (no index, scale 1-3: an i386 scales the BASE, X86_ACCFIX part 100 on main; the decode cache leaves this form to the interpreter on every model, and so does this decoder)
                }
                else if (rm == 5 && mod == 0) { if (p + 4 > len) return false; disp = BitConverter.ToUInt32(b.Slice(p, 4)); p += 4; }
                else { e.Base = (byte)rm; if (rm == 5 && sg == -1) sg = SEG_SS; }
                if (mod == 1) { if (p >= len) return false; disp += (uint)(sbyte)b[p]; p++; }
                else if (mod == 2) { if (p + 4 > len) return false; disp += BitConverter.ToUInt32(b.Slice(p, 4)); p += 4; }
                if (sg == -1) sg = SEG_DS;
                e.Disp = disp; e.Seg = (sbyte)sg;
            }
            if (p + 1 != len) return false;                                   // (not the instruction the front-end measured)
            count = b[p] & 31;
            if (count == 0) return false;                                     // (nothing changes, but a memory operand is still translated for writing: the interpreter)
            c.E = e;
            return true;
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
            if (FormsMut != 19) cpu.Cycle = cyc;
            if (FormsMut == 21) _formsMutSkip = true;
            cpu.JPrep(b.Ip(cpu, k), b.NextIp(cpu, k), b.Pa(k) + e.Len, e.O16, e.A16, e.Seg, e.Mod, e.Reg, e.Rm, HelperEa(cpu, e));
            if (e.Kind == DK_MOVEG)
            {
                if (!cpu.TranslateE(bits, 2)) { FormsSlowRuns[2]++; return HFail; }
                cpu.WriteE(bits, cpu.LReg(bits, FormsMut == 6 ? e.Rm : e.Reg));
                FormsSlowRuns[0]++;
                if (b.CodeSame(cpu)) return HOk;
                FormsSlowRuns[3]++; return HLeave;
            }
            if (!cpu.TranslateE(bits, 1)) { FormsSlowRuns[2]++; return HFail; }
            cpu.SReg(bits, FormsMut == 9 ? (e.Reg + 1) & 7 : e.Reg, cpu.ReadE(bits));
            FormsSlowRuns[1]++;
            return HOk;
        }

        /// <summary>An x87 memory form on the slow memory path, whole: lane L7's helper (HidFpu) after the clock is made current, as
        /// HMovSlow (with #NM pending the helper takes the memory cost back and nothing is accessed, so the value written here is
        /// only seen when the access happens). Lane L7's own calls of HidFpu (X86_X64FPU=helper) are not changed.</summary>
        private static int HFpuSlow(I386 cpu, BlockInfo b, int k, ref long cyc)
        {
            if (FormsMut != 20) cpu.Cycle = cyc;
            if (FormsMut == 21) _formsMutSkip = true;
            return HFpu(cpu, b, k, ref cyc);
        }

        internal sealed partial class Ctx
        {
            /// <summary>
            /// X86_X64ECOPY: instruction k's entry must not run the hot code (it uses flag knowledge of an earlier instruction of the
            /// same run). Emits here (after the hot code, before the cold stubs) the label and the instruction once more with nothing
            /// known, as the walk does for a block's first instruction, then goes on at instruction k + 1's entry (its own copy when
            /// that one has the same problem, else its hot code, which by the core's marking uses nothing from before it).
            /// False: nothing emitted (the core adds the interpreter-step stub as before).
            /// </summary>
            private HashSet<int>? _formsCopyCold;
            internal bool FormsEntryCopy(int k, int[] entryStub)
            {
                if (!FormsEcopyOn || Cpu == null) return false;
                var e = R.Ins[k]; int kind = e.Kind;
                if (kind == DK_INTERP && !ReachOn && !FormsDecOn) return false;
                if (X64Rt.Deny.Kind(kind) || Only != null && !Only[kind] || Be._emit[kind] == null || X64Rt.Deny.Name("forms-ecopy")) return false;
                K = k; E = e; Pa = R.Pas[k]; Pe = Pa + e.Len;
                A.Bind(entryStub[k]);
                // A handler may add to Cost[k] while it emits (a decoder-only form's memory operand: lane S3's and this lane's), and
                // the hot code has done that once already: the copy must count the SAME clock, so when the table moved, the copy is
                // emitted again from the value that ends at the hot one. Anything else: the interpreter step stays.
                int hot = Cost[k];
                bool ok = false;
                // The copy gets restart stubs of its own (not the hot code's, which the walk cached): a stub of the hot code may go
                // on in the hot code of instruction k + 1 (X86_X64SLOWH's helper stub does), and that is not allowed after a copy.
                foreach (var key in _restart.Keys.Where(q => q.Item1 == k).ToArray()) _restart.Remove(key);
                int coldAt = Cold.Count;
                for (int pass = 0; pass < 2; pass++)
                {
                    Known = FormsMut == 16 ? Kn.Logic : Kn.None; if (FormsMut == 16) KnownBits = 32;
                    Ended = false; Fell = false; _interpWhy = X64Why.None; MemWhy = X64Why.MemShape; _usedKnown = false; _stubExit = false;
                    var mk = A.Mark(); int coldMk = Cold.Count;
                    coldAt = coldMk;
                    ok = Be._emit[kind]!(this) && !_stubExit;
                    if (ok && !Ended) Edge(Pe, true);
                    int moved = Cost[k] - hot;
                    if (ok && (moved == 0 || FormsMut == 17)) break;                // (17: planted defect, the copy counts the memory cost twice)
                    A.Rewind(mk); Cold.RemoveRange(coldMk, Cold.Count - coldMk);
                    foreach (var key in _restart.Keys.Where(q => q.Item1 == k).ToArray()) _restart.Remove(key);
                    if (!ok || pass == 1) { ok = false; break; }
                    Cost[k] = hot - moved;
                }
                Cost[k] = hot;
                foreach (var key in _restart.Keys.Where(q => q.Item1 == k).ToArray()) _restart.Remove(key);
                if (ok)
                {
                    if (FormsMut != 18) for (int i = coldAt; i < Cold.Count; i++) if (Cold[i].Kind == 0) (_formsCopyCold ??= new()).Add(Cold[i].Label);
                    if (Fell) A.Jmp(EntryStub[k + 1] ? entryStub[k + 1] : B[k + 1]);
                    Interlocked.Increment(ref FormsSites[8]);
                }
                else
                {   // the handler said no without the knowledge: the interpreter step, as the core's stub
                    A.MovRI(4, X64Map.ExitArg0, R.Pas[k] + D[k]); A.MovRI(4, X64Map.ExitArg1, k | (int)X64Why.Flags << 16); A.MovRI(4, X64Map.ExitCode, XC_STEP); A.JmpTo(Rt.ExitStub);
                    Interlocked.Increment(ref FormsSites[9]);
                }
                Known = Kn.None; _usedKnown = false; Ended = false; Fell = false; _stubExit = false;
                return true;
            }

            /// <summary>
            /// The cold stub of a failed guard of instruction k (the label is bound): with X86_X64SLOWH and a slow-memory restart of a
            /// MOV or an x87 memory form, the helper exit instead of the interpreter step, then on as after c.Helper (the next
            /// instruction of the region, or out). The guards come before the instruction's first write (contract 2), so the state is
            /// the one at its start, which is what a whole-instruction helper needs. False: nothing emitted.
            /// </summary>
            internal bool FormsSlowStub(int k, X64Why why, int label)
            {
                if (_formsCopyCold != null && _formsCopyCold.Contains(label)) return false;   // (a restart of an entry copy: the step, then lane S3's resume through the entry table)
                if (!FormsSlowOn || why != X64Why.MemSlow || Cpu == null || Cpu._old || Cpu._sx) return false;
                var e = R.Ins[k];
                int id, site;
                if (e.Kind is DK_MOVEG or DK_MOVGE && e.Mod != 3 && e.Bits is 8 or 16 or 32) { id = HidMovSlow; site = e.Kind == DK_MOVEG ? 4 : 5; if (X64Rt.Deny.Name("forms-slowmov")) return false; }
                else if (e.Kind == DK_FPU && e.Mod != 3) { id = HidFpuSlow; site = 6; if (X64Rt.Deny.Name("forms-slowfpu") || Be._helpers[HidFpu] == 0) return false; }
                else return false;
                if (Be._helpers[id] == 0) return false;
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
