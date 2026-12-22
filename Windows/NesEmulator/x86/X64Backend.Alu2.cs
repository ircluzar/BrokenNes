// x64 megasprint: lane ALU2's file (stub and worked example by lane core, 2026-12-21; the forms by lane L4B, 2026-12-22).
// THE CONTRACT is at the top of X64Backend.Core.cs: read it first. Reference: the interpreter (I386.Exec.cs: Grp2 / DGrp2_8 / _16 / _32,
// Grp3Body, Imul2, JFlagOp ...). NOTE (lane L9): the IL emitter is NOT the reference for byte shifts by 16 / 24.
//
// HANDLER SIGNATURE:  private static bool EmitXxx(Ctx c)   registered in RegisterAlu2 with Register(DK_XXX, EmitXxx).
//
// THIS LANE'S KINDS:
//   DK_GRP2   (7)    shifts and rotates C0 / C1 / D0 / D1 / D2 / D3 (Reg = ROL ROR RCL RCR SHL SHR SAL SAR; Op & 3: 0 = imm8 (Imm), 1 = by 1, else CL)
//                    NATIVE: all eight operations, 8 / 16 / 32 bits, every count, by imm8 / 1 / CL, register and memory operands.
//   DK_GRP3   (10)   F6 / F7 /2 NOT, /3 NEG, /4 MUL, /5 IMUL, /6 DIV, /7 IDIV
//                    NATIVE: all six, 8 / 16 / 32 bits, register and memory. DIV / IDIV: the #DE cases (divisor 0, quotient overflow) are
//                    guards BEFORE the host division: the block is left with nothing changed and the interpreter raises the fault.
//   DK_IMUL   (26)   IMUL G, E (0F AF) / IMUL G, E, imm (69 / 6B), 16 / 32 bits, register and memory: NATIVE.
//   DK_FLAGOP (36)   CLC STC CMC CLD STD: NATIVE. CLI and FWAIT (they can fault): through helper HidFlagOp (the interpreter's JFlagOp; the
//                    block goes on after it).
//   Not reachable from here (DK_INTERP forms: the decoder gives them no DEntry fields, the core sends them to the interpreter before any
//   handler is asked; counted as InterpForm): SHLD / SHRD, BT / BTS / BTR / BTC, BSF / BSR, BSWAP, CMPXCHG / XADD, SAHF / LAHF, STI, the
//   BCD group. See reports/L4B.md, REQUESTS.
//
// THE SEQUENCES are lane R-ALU's proven recipes (branch x64-R-ALU, tools/x64rt/recipes/AluRecipes.cs PART 1; 100 M random vectors per
// family + exhaustive 8-bit, 0 differences against the interpreter), lifted as they are, with two changes: the record's fields, CcOp and
// CcMask are stored through the core (c.FlagDst / FlagDst2 / FlagSrc1 / FlagSrc2 / FlagOp: the same machine code today), and the
// planted-error hook is this file's own switch (X86_X64MUT2, below). Where a recipe changes Flags / CcMask in place (rotates, CLC / STC /
// CMC, the two DIV quirks) the handler says c.FlagsTouched().
// They are proven for the default X86_ACCFIX configuration only (AccRot = AccShd = AccShb = true, AccIdv = false) on a 386DX-or-later
// model: Alu2Ok() is that test; when it fails every form of GRP2, NEG / MUL / DIV and IMUL goes to the interpreter (counted, Declined).
//
// REGISTER USE (contract 3): T0 = the operand / the result, T1 / T2 = scratch (T2 only between core services: none of the services
// used inside a recipe touches it), T3 = the address of a memory operand (kept in spill slot 0 while RCL / RCR need a fourth scratch).
// The CL forms need ECX as the host's count register, which IS guest ECX: its value is kept in spill slot 1 and put back before the
// result is written (so SHL ECX, CL and SHL CL, CL work as any other).
//
// SWITCHES (default off; read only when the x64 backend is constructed):
//   X86_X64DENY names: grp2, grp2-cl, grp2-mem, rot, rcl, neg, mul, div, idiv, imul2, flagop, flagop-helper.
//   X86_X64MUT2=<n>    TEST ONLY: plant error n (1..16, see Mut2) so that a harness run can show it is caught. 0 / unset = none.

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    private sealed unsafe partial class X64Backend
    {
        /// <summary>Helper ids of this lane: 32..63.</summary>
        private const int HidFlagOp = 32;

        /// <summary>X86_X64MUT2=n (test only): 1 SHL imm: CcDst2 from the wrong bit; 2 SHR imm: CcSrc1 not stored; 3 SAR imm: logical shift;
        /// 4 SHL / SHR by CL: no byte 16 / 24 rule; 5 ROL / ROR: OF always 0; 6 rotates: CcMask keeps CF / OF; 7 RCL / RCR: carry in inverted;
        /// 8 NEG: CcOp always NEG32; 9 MUL r/m8: CcDst not sign-extended from 16; 10 DIV r/m32: overflow test off by one; 11 IDIV: result
        /// committed without the fit test; 12 IMUL 16: CcDst sign-extended; 13 CMC: carry not inverted; 14 shift / rotate of a memory
        /// operand: no store; 15 CL forms: ECX not put back; 16 CLD / STD exchanged.</summary>
        private static readonly int Mut2 = int.TryParse(Environment.GetEnvironmentVariable("X86_X64MUT2"), out int m2) ? m2 : 0;

        /// <summary>The recipes are proven for this X86_ACCFIX configuration (the default) only.</summary>
        private static readonly bool Alu2Acc = AccRot && AccShd && AccShb && !AccIdv;
        private static bool Alu2Ok(Ctx c) => Alu2Acc && (c.Cpu == null || !c.Cpu._old && !c.Cpu._sx);

        private const int R2NCF = unchecked((int)~CF), R2NCO = unchecked((int)~(CF | OF)), R2NZF = unchecked((int)~ZF);
        private static X64M R2Flags => St(HotState.OfsFlags);
        private static X64M R2Mask => St(HotState.OfsCcMask);
        private static X64M R2Op => St(HotState.OfsCcOp);
        private static X64M R2Dst => St(HotState.OfsCcDst);
        private static X64M R2Dst2 => St(HotState.OfsCcDst2);
        private static X64M R2Src1 => St(HotState.OfsCcSrc1);
        private static X64M R2Src2 => St(HotState.OfsCcSrc2);
        /// <summary>Spill slot 0: T3 (the address of the memory operand); slot 1: guest ECX during a CL form.</summary>
        private static X64M R2SpillT3 => St(XSpill);
        private static X64M R2SpillCx => St(XSpill + 8);

        partial void RegisterAlu2()
        {
            if (Mut2 != 0) Console.Error.WriteLine($"x86 x64 backend: X86_X64MUT2={Mut2}: A PLANTED ERROR is compiled into lane Alu2's forms (test only; results of this run are WRONG on purpose)");
            RegisterHelper(HidFlagOp, &HFlagOp);
            Register(DK_GRP2, EmitGrp2);
            Register(DK_GRP3, EmitGrp3);
            Register(DK_IMUL, EmitImul);
            Register(DK_FLAGOP, EmitFlagOp);
        }

        // ================================================================================================================ operands
        /// <summary>dst (a temporary) = E, zero-extended. m: the memory operand when the instruction has one (after c.MemOperand).</summary>
        private static void R2LoadE(Ctx c, X64R dst, in X64M m)
        {
            var e = c.E; int sz = e.Bits / 8;
            if (!c.Mem) c.LoadG(e.Bits, dst, e.Rm);
            else if (sz == 4) c.A.MovRM(4, dst, m);
            else c.A.MovzxRM(4, dst, sz, m);
        }
        /// <summary>E = the low Bits of src (a temporary).</summary>
        private static void R2StoreE(Ctx c, X64R src, in X64M m)
        {
            var e = c.E;
            if (c.Mem) c.A.MovMR(e.Bits / 8, m, src); else c.StoreG(e.Bits, e.Rm, src);
        }

        private static void R2Need(bool ok, string what) { if (!ok) throw new ArgumentException("x64 Alu2 recipe: " + what); }
        private static void R2Mov(X64Asm a, X64R d, X64R s) { if (d != s) a.MovRR(4, d, s); }
        private static void R2Sx(X64Asm a, int bits, X64R d, X64R s) { if (bits == 32) R2Mov(a, d, s); else a.MovsxRR(4, d, bits >> 3, s); }
        private static void R2Zx(X64Asm a, int bits, X64R d, X64R s) { if (bits == 32) R2Mov(a, d, s); else a.MovzxRR(4, d, bits >> 3, s); }
        private static int R2SxI(int bits, uint imm) => bits == 8 ? (sbyte)imm : bits == 16 ? (short)imm : (int)imm;

        // ================================================================================================================ the carry
        private static void R2CfCase(X64Asm a, Cc op, X64R c, X64R t)
        {
            void Set(X64Cc cc) { a.SetccR(cc, c); a.MovzxRR(4, c, 1, c); }
            switch (op)
            {
                case Cc.ADC: a.MovRM(4, c, R2Dst); a.AluRM(X64Alu.Cmp, 4, c, R2Src2); Set(X64Cc.BE); break;
                case Cc.ADD: a.MovRM(4, c, R2Dst); a.AluRM(X64Alu.Cmp, 4, c, R2Src2); Set(X64Cc.B); break;
                case Cc.SBB: a.MovRM(4, c, R2Src1); a.AluRM(X64Alu.Cmp, 4, c, R2Src2); Set(X64Cc.BE); break;
                case Cc.SUB: a.MovRM(4, c, R2Src1); a.AluRM(X64Alu.Cmp, 4, c, R2Src2); Set(X64Cc.B); break;
                case Cc.NEG8: case Cc.NEG16: case Cc.NEG32: a.AluMI(X64Alu.Cmp, 4, R2Dst, 0); Set(X64Cc.NE); break;
                case Cc.IMUL8: a.MovRM(4, c, R2Dst); a.MovsxRR(4, t, 1, c); a.AluRR(X64Alu.Cmp, 4, t, c); Set(X64Cc.NE); break;
                case Cc.IMUL16: a.MovRM(4, c, R2Dst); a.MovsxRR(4, t, 2, c); a.AluRR(X64Alu.Cmp, 4, t, c); Set(X64Cc.NE); break;
                case Cc.IMUL32: a.MovRM(4, c, R2Dst); a.ShiftRI(X64Sh.Sar, 4, c, 31); a.AluRM(X64Alu.Cmp, 4, c, R2Dst2); Set(X64Cc.NE); break;
                case Cc.MUL8: a.TestMI(4, R2Dst, unchecked((int)0xffffff00)); Set(X64Cc.NE); break;
                case Cc.MUL16: a.TestMI(4, R2Dst, unchecked((int)0xffff0000)); Set(X64Cc.NE); break;
                case Cc.MUL32: a.AluMI(X64Alu.Cmp, 4, R2Dst2, 0); Set(X64Cc.NE); break;
                case Cc.SAR: case Cc.SHL: case Cc.SHR: case Cc.SHRD: a.MovRM(4, c, R2Dst2); a.AluRI(X64Alu.And, 4, c, 1); break;
                case Cc.SHLD: a.MovRM(4, c, R2Dst2); a.ShiftRI(X64Sh.Shr, 4, c, 31); break;
                default: a.AluRR(X64Alu.Xor, 4, c, c); break;   // DEC* INC* BSF BSR AND OR XOR: GetCF()'s default
            }
        }
        private static readonly Cc[] R2CfOrder = { Cc.SUB, Cc.ADD, Cc.SBB, Cc.ADC, Cc.SHL, Cc.SHR, Cc.SAR, Cc.NEG32, Cc.NEG8, Cc.NEG16, Cc.SHLD, Cc.SHRD,
            Cc.IMUL32, Cc.MUL32, Cc.IMUL16, Cc.MUL16, Cc.IMUL8, Cc.MUL8 };

        /// <summary>cf = the interpreter's GetCF() (0 or 1), whatever the record holds (every CcOp: RCR after SHR, CMC after MUL ...). It
        /// only READS the record (Ctx.FlagMem's use), has no guard and uses no static knowledge, so it is right at any entry. t: scratch.
        /// Host flags lost.</summary>
        private static void R2GetCF(Ctx c, X64R cf, X64R t)
        {
            var a = c.A; R2Need(cf != t, "GetCF: c is t");
            int lazy = a.NewLabel(), done = a.NewLabel();
            a.TestMI(4, R2Mask, (int)CF); a.Jcc(X64Cc.NE, lazy, true);
            a.MovRM(4, cf, R2Flags); a.AluRI(X64Alu.And, 4, cf, 1); a.Jmp(done);
            a.Bind(lazy);
            a.MovRM(4, t, R2Op);
            foreach (Cc op in R2CfOrder)
            {
                int next = a.NewLabel();
                a.AluRI(X64Alu.Cmp, 4, t, (int)op); a.Jcc(X64Cc.NE, next, true); R2CfCase(a, op, cf, t); a.Jmp(done); a.Bind(next);
            }
            a.AluRR(X64Alu.Xor, 4, cf, cf);
            a.Bind(done);
        }

        // ================================================================================================================ NEG
        /// <summary>NEG: CcSrc1 = Sext(x), CcDst = Sext(-x), NEG8 / 16 / 32, ALL. res may be x (32 bits: a guest register in place).</summary>
        private static void R2Neg(Ctx c, int bits, X64R x, X64R res)
        {
            var a = c.A; int sz = bits >> 3;
            R2Sx(a, bits, res, x); c.FlagSrc1(32, res); a.NegR(sz, res); if (bits != 32) a.MovsxRR(4, res, sz, res);
            c.FlagDst(32, res); c.FlagOp(Mut2 == 8 ? Cc.NEG32 : bits == 8 ? Cc.NEG8 : bits == 16 ? Cc.NEG16 : Cc.NEG32, ALL, bits);
        }

        // ================================================================================================================ SHL / SHR / SAR
        /// <summary>SHL (kind 4 or 6), SHR (5), SAR (7) by a constant. False and NOTHING emitted when count &amp; 31 is 0. t: scratch.</summary>
        private static bool R2ShiftI(Ctx c, int kind, int bits, int count, X64R x, X64R res, X64R t)
        {
            var a = c.A;
            R2Need(kind is 4 or 5 or 6 or 7, "ShiftI kind"); R2Need(t != x && t != res, "ShiftI: t");
            int y = count & 31, sz = bits >> 3; if (y == 0) return false;
            bool quirk = bits == 8 && (y == 16 || y == 24);   // X86_ACCFIX part 8 (AccShb)
            if (kind == 7)
            {
                R2Sx(a, bits, res, x); a.MovRR(4, t, res); if (y > 1) a.ShiftRI(X64Sh.Sar, 4, t, y - 1); a.AluRI(X64Alu.And, 4, t, 1); c.FlagDst2(32, t);
                a.ShiftRI(Mut2 == 3 ? X64Sh.Shr : X64Sh.Sar, 4, res, y); c.FlagDst(32, res); c.FlagOp(Cc.SAR, LOGIC, bits);
            }
            else if (kind == 5)
            {
                R2Zx(a, bits, res, x); a.MovRR(4, t, res);
                if (quirk) a.ShiftRI(X64Sh.Shr, 4, t, 7); else if (y > 1) a.ShiftRI(X64Sh.Shr, 4, t, y - 1);
                a.AluRI(X64Alu.And, 4, t, 1); c.FlagDst2(32, t);
                a.ShiftRI(X64Sh.Shr, 4, res, y); a.Lea(4, t, new X64M(res, res, 1)); if (bits != 32) a.MovsxRR(4, t, sz, t);
                if (Mut2 != 2) c.FlagSrc1(32, t);
                c.FlagDst(32, res); c.FlagOp(Cc.SHR, LOGIC, bits);
            }
            else
            {
                R2Zx(a, bits, res, x);
                if (quirk) { a.MovRR(4, t, res); a.AluRI(X64Alu.And, 4, t, 1); c.FlagDst2(32, t); }
                else if (y <= bits) { a.MovRR(4, t, res); if (bits - y > 0 && !(Mut2 == 1 && y > 1)) a.ShiftRI(X64Sh.Shr, 4, t, bits - y); a.AluRI(X64Alu.And, 4, t, 1); c.FlagDst2(32, t); }
                else c.FlagDst2(0u);
                a.ShiftRI(X64Sh.Shl, 4, res, y); if (bits != 32) a.MovsxRR(4, res, sz, res);
                c.FlagDst(32, res); c.FlagOp(Cc.SHL, LOGIC, bits);
            }
            return true;
        }

        /// <summary>SHL / SHR / SAR by CL: the count in RCX (destroyed: the caller keeps guest ECX); x, res, t not RCX. CL &amp; 31 == 0:
        /// nothing is written and `skip` is jumped to (with RCX already masked).</summary>
        private static void R2ShiftCl(Ctx c, int kind, int bits, X64R x, X64R res, X64R t, int skip)
        {
            var a = c.A; var cx = X64R.RCX;
            R2Need(kind is 4 or 5 or 6 or 7, "ShiftCl kind"); R2Need(x != cx && res != cx && t != cx && t != x && t != res, "ShiftCl registers");
            int sz = bits >> 3;
            if (kind == 7) R2Sx(a, bits, res, x); else R2Zx(a, bits, res, x);
            a.AluRI(X64Alu.And, 4, cx, 31); a.Jcc(X64Cc.E, skip);
            a.MovRR(4, t, res);
            if (kind == 7)
            {
                a.ShiftRCl(X64Sh.Sar, 4, res); c.FlagDst(32, res); a.DecR(4, cx); a.ShiftRCl(X64Sh.Sar, 4, t);
                a.AluRI(X64Alu.And, 4, t, 1); c.FlagDst2(32, t); c.FlagOp(Cc.SAR, LOGIC, bits);
            }
            else if (kind == 5)
            {
                a.ShiftRCl(X64Sh.Shr, 4, res); c.FlagDst(32, res);
                if (bits == 8 && Mut2 != 4)
                {
                    int q = a.NewLabel(), j = a.NewLabel();
                    a.AluRI(X64Alu.Cmp, 1, cx, 16); a.Jcc(X64Cc.E, q, true); a.AluRI(X64Alu.Cmp, 1, cx, 24); a.Jcc(X64Cc.E, q, true);
                    a.DecR(4, cx); a.ShiftRCl(X64Sh.Shr, 4, t); a.Jmp(j, true); a.Bind(q); a.ShiftRI(X64Sh.Shr, 4, t, 7); a.Bind(j);
                }
                else { a.DecR(4, cx); a.ShiftRCl(X64Sh.Shr, 4, t); }
                a.AluRI(X64Alu.And, 4, t, 1); c.FlagDst2(32, t);
                a.Lea(4, t, new X64M(res, res, 1)); if (bits != 32) a.MovsxRR(4, t, sz, t); c.FlagSrc1(32, t); c.FlagOp(Cc.SHR, LOGIC, bits);
            }
            else
            {
                a.ShiftRCl(X64Sh.Shl, 4, res); if (bits != 32) a.MovsxRR(4, res, sz, res); c.FlagDst(32, res);
                int q = a.NewLabel();
                if (bits == 8 && Mut2 != 4) { a.AluRI(X64Alu.Cmp, 1, cx, 16); a.Jcc(X64Cc.E, q, true); a.AluRI(X64Alu.Cmp, 1, cx, 24); a.Jcc(X64Cc.E, q, true); }
                a.NegR(4, cx); a.AluRI(X64Alu.Add, 4, cx, bits); a.ShiftRCl(X64Sh.Shr, 4, t);   // (x >> ((bits - y) & 31)) as C# does
                a.Bind(q);
                a.AluRI(X64Alu.And, 4, t, 1); c.FlagDst2(32, t); c.FlagOp(Cc.SHL, LOGIC, bits);
            }
        }

        // ================================================================================================================ ROL / ROR / RCL / RCR
        // The interpreter puts CF and OF in the EFLAGS word and takes them out of CcMask; the other lazy flags stay lazy.
        private static void R2RotFlags(Ctx c, bool topTwo, int bits, X64R res, X64R? cfIn, X64R t, X64R t2)
        {
            // t = cf1 | of1 << 11.  ROL: cf1 = res & 1, of1 = (res >> 31) ^ cf1.  ROR: cf1 = bit (bits - 1), of1 = bit (bits - 1) ^ bit (bits - 2).
            // RCL: cf1 = cfIn (the host carry after the rotate), of1 = (res >> 31) ^ cf1.  RCR: cf1 = cfIn, of1 as ROR.
            var a = c.A;
            if (cfIn is X64R ci) R2Mov(a, t, ci);
            else if (topTwo) { a.MovRR(4, t, res); a.ShiftRI(X64Sh.Shr, 4, t, bits - 1); a.AluRI(X64Alu.And, 4, t, 1); }
            else { a.MovRR(4, t, res); a.AluRI(X64Alu.And, 4, t, 1); }
            if (topTwo) { a.Lea(4, t2, new X64M(res, res, 1)); a.AluRR(X64Alu.Xor, 4, t2, res); a.ShiftRI(X64Sh.Shr, 4, t2, bits - 1); a.AluRI(X64Alu.And, 4, t2, 1); }
            else { a.MovRR(4, t2, res); a.ShiftRI(X64Sh.Shr, 4, t2, 31); a.AluRR(X64Alu.Xor, 4, t2, t); }
            if (Mut2 == 5 && cfIn == null) a.AluRR(X64Alu.Xor, 4, t2, t2);
            a.ShiftRI(X64Sh.Shl, 4, t2, 11); a.AluRR(X64Alu.Or, 4, t, t2);
            a.AluMI(X64Alu.And, 4, R2Flags, R2NCO); a.AluMR(X64Alu.Or, 4, R2Flags, t); if (Mut2 != 6) a.AluMI(X64Alu.And, 4, R2Mask, R2NCO);
            c.FlagsTouched();
        }

        /// <summary>ROL / ROR by a constant. 0 = nothing emitted (count &amp; 31 is 0), 1 = flags only (an 8 / 16-bit rotate by a multiple
        /// of the width: the value is not written), 2 = flags and res.</summary>
        private static int R2RotI(Ctx c, bool right, int bits, int count, X64R x, X64R res, X64R t, X64R t2)
        {
            var a = c.A;
            R2Need(t != x && t != res && t2 != x && t2 != res && t != t2, "RotI scratch");
            int y0 = count & 31, y = y0 & (bits - 1), sz = bits >> 3; if (y0 == 0) return 0;
            if (y != 0) { R2Mov(a, res, x); a.ShiftRI(right ? X64Sh.Ror : X64Sh.Rol, sz, res, y); if (bits != 32) a.MovsxRR(4, res, sz, res); }
            else a.MovsxRR(4, res, sz, x);   // AccRot: the flags come from the sign-extended operand
            R2RotFlags(c, right, bits, res, null, t, t2);
            return y != 0 ? 2 : 1;
        }

        /// <summary>ROL / ROR by CL: count in RCX (destroyed). CL &amp; 31 == 0: nothing, `skip`. When the count is a multiple of the width
        /// res equals x (the interpreter writes no value there; writing the same value back is not observable).</summary>
        private static void R2RotCl(Ctx c, bool right, int bits, X64R x, X64R res, X64R t, X64R t2, int skip)
        {
            var a = c.A; var cx = X64R.RCX;
            R2Need(x != cx && res != cx && t != cx && t2 != cx && t != x && t != res && t2 != x && t2 != res && t != t2, "RotCl registers");
            int sz = bits >> 3;
            R2Sx(a, bits, res, x);
            a.AluRI(X64Alu.And, 4, cx, 31); a.Jcc(X64Cc.E, skip);
            a.ShiftRCl(right ? X64Sh.Ror : X64Sh.Rol, sz, res); if (bits != 32) a.MovsxRR(4, res, sz, res);
            R2RotFlags(c, right, bits, res, null, t, t2);
        }

        /// <summary>RCL / RCR by a constant. cf = the incoming carry (0 / 1, from R2GetCF), destroyed. 0 / 1 / 2 as R2RotI (1: the count
        /// is a multiple of bits + 1).</summary>
        private static int R2RclI(Ctx c, bool right, int bits, int count, X64R x, X64R res, X64R cf, X64R t, X64R t2)
        {
            var a = c.A;
            R2Need(cf != x && cf != res && t != x && t != res && t != cf && t2 != x && t2 != res && t2 != cf && t2 != t, "RclI scratch");
            int y0 = count & 31, sz = bits >> 3; if (y0 == 0) return 0;
            if (Mut2 == 7) a.AluRI(X64Alu.Xor, 4, cf, 1);
            R2Mov(a, res, x); a.BtRI(4, 4, cf, 0); a.ShiftRI(right ? X64Sh.Rcr : X64Sh.Rcl, sz, res, y0);
            a.SetccR(X64Cc.B, cf); if (bits != 32) a.MovsxRR(4, res, sz, res); a.MovzxRR(4, cf, 1, cf);
            R2RotFlags(c, right, bits, res, cf, t, t2);
            return y0 % (bits + 1) != 0 ? 2 : 1;
        }

        /// <summary>RCL / RCR by CL: count in RCX (destroyed), cf = the incoming carry (destroyed). As R2RotCl.</summary>
        private static void R2RclCl(Ctx c, bool right, int bits, X64R x, X64R res, X64R cf, X64R t, X64R t2, int skip)
        {
            var a = c.A; var cx = X64R.RCX;
            R2Need(x != cx && res != cx && cf != cx && t != cx && t2 != cx && cf != x && cf != res && t != x && t != res && t != cf && t2 != x && t2 != res && t2 != cf && t2 != t, "RclCl registers");
            int sz = bits >> 3;
            R2Mov(a, res, x);
            a.AluRI(X64Alu.And, 4, cx, 31); a.Jcc(X64Cc.E, skip);
            if (Mut2 == 7) a.AluRI(X64Alu.Xor, 4, cf, 1);
            a.BtRI(4, 4, cf, 0); a.ShiftRCl(right ? X64Sh.Rcr : X64Sh.Rcl, sz, res);
            a.SetccR(X64Cc.B, cf); if (bits != 32) a.MovsxRR(4, res, sz, res); a.MovzxRR(4, cf, 1, cf);
            R2RotFlags(c, right, bits, res, cf, t, t2);
        }

        // ================================================================================================================ MUL / IMUL
        /// <summary>One-operand MUL / IMUL. acc = the register holding guest EAX, v = the operand. 32 bits: lo = RAX, hi = RDX in place.
        /// 8 / 16 bits: lo, hi temporaries (all 32 bits written): AX = lo's low 16 (16 bits: DX = hi's low 16). lo is not v; hi is not lo.</summary>
        private static void R2Mul1(Ctx c, bool signed, int bits, X64R acc, X64R v, X64R lo, X64R hi)
        {
            var a = c.A;
            R2Need(lo != v && hi != lo, "Mul1 registers");
            if (bits == 32)
            {
                if (signed) { c.FlagSrc1(32, acc); c.FlagSrc2(32, v); a.MovsxdRR(lo, acc); a.MovsxdRR(hi, v); }
                else { a.MovRR(4, lo, acc); a.MovRR(4, hi, v); c.FlagSrc1(32, lo); c.FlagSrc2(32, hi); }
                a.ImulRR(8, lo, hi); a.MovRR(8, hi, lo); a.ShiftRI(X64Sh.Shr, 8, hi, 32); a.MovRR(4, lo, lo);   // (lo: the 64-bit product -> its low half, upper half 0)
                c.FlagDst(32, lo); c.FlagDst2(32, hi); c.FlagOp(signed ? Cc.IMUL32 : Cc.MUL32, ALL, bits);
                return;
            }
            int sz = bits >> 3;
            if (signed) { a.MovsxRR(4, lo, sz, acc); a.MovsxRR(4, hi, sz, v); } else { a.MovzxRR(4, lo, sz, acc); a.MovzxRR(4, hi, sz, v); }
            c.FlagSrc1(32, lo); c.FlagSrc2(32, hi); a.ImulRR(4, lo, hi);
            if (bits == 8 && !signed && Mut2 != 9) a.MovsxRR(4, lo, 2, lo);   // MUL8: CcDst = Sext16(product)
            c.FlagDst(32, lo);
            if (bits == 16) { a.MovRR(4, hi, lo); a.ShiftRI(X64Sh.Shr, 4, hi, 16); }
            c.FlagOp(bits == 8 ? (signed ? Cc.IMUL8 : Cc.MUL8) : (signed ? Cc.IMUL16 : Cc.MUL16), ALL, bits);
        }

        /// <summary>IMUL r, r/m (0F AF): x = the register operand, y = the r/m operand. res (may be x; y only if x is y): 32 bits: zero
        /// upper half (a guest register in place); 16 bits: a temporary. 16 bits: CcDst is the full 32-bit product, CcDst2 stays.</summary>
        private static void R2Imul2RR(Ctx c, int bits, X64R x, X64R y, X64R res, X64R t)
        {
            var a = c.A;
            R2Need(bits is 16 or 32, "Imul2RR bits"); R2Need((res != y || x == y) && t != x && t != y && t != res, "Imul2RR registers");
            if (bits == 16)
            {
                a.MovsxRR(4, t, 2, y); a.MovsxRR(4, res, 2, x); c.FlagSrc1(32, res); c.FlagSrc2(32, t); a.ImulRR(4, res, t); if (Mut2 == 12) a.MovsxRR(4, res, 2, res);
                c.FlagDst(32, res); c.FlagOp(Cc.IMUL16, ALL, bits);
            }
            else
            {
                c.FlagSrc1(32, x); c.FlagSrc2(32, y); a.MovsxdRR(t, y); a.MovsxdRR(res, x); a.ImulRR(8, res, t);
                c.FlagDst(32, res); a.MovRR(8, t, res); a.ShiftRI(X64Sh.Shr, 8, t, 32); c.FlagDst2(32, t); a.MovRR(4, res, res); c.FlagOp(Cc.IMUL32, ALL, bits);
            }
        }

        /// <summary>IMUL r, r/m, imm (69 / 6B): x = the r/m operand (the interpreter's first factor), imm as decoded.</summary>
        private static void R2Imul2RI(Ctx c, int bits, X64R x, uint imm, X64R res, X64R t)
        {
            var a = c.A;
            R2Need(bits is 16 or 32, "Imul2RI bits"); R2Need(t != x && t != res, "Imul2RI registers");
            int si = R2SxI(bits, imm);
            if (bits == 16)
            {
                a.MovsxRR(4, res, 2, x); c.FlagSrc1(32, res); c.FlagSrc2(unchecked((uint)si)); a.ImulRRI(4, res, res, si); if (Mut2 == 12) a.MovsxRR(4, res, 2, res);
                c.FlagDst(32, res); c.FlagOp(Cc.IMUL16, ALL, bits);
            }
            else
            {
                c.FlagSrc1(32, x); c.FlagSrc2(unchecked((uint)si)); a.MovsxdRR(res, x); a.ImulRRI(8, res, res, si);
                c.FlagDst(32, res); a.MovRR(8, t, res); a.ShiftRI(X64Sh.Shr, 8, t, 32); c.FlagDst2(32, t); a.MovRR(4, res, res); c.FlagOp(Cc.IMUL32, ALL, bits);
            }
        }

        // ================================================================================================================ DIV / IDIV
        // Both work IN PLACE in RAX / RDX (guest EAX / EDX with the identity map) and jump to `fault` (#DE: divide by zero or quotient
        // overflow, exactly when the interpreter's DivErr) with EAX, EDX and the record as they were: `fault` is c.Restart, the
        // interpreter then raises the fault (and charges its _divCost itself). The host CPU never faults.

        /// <summary>DIV. v = the divisor (not RAX / RDX), t: scratch (may be v). The two tiny386 quirks the interpreter keeps are here:
        /// 8-bit 5 / 2 sets ZF (in the EFLAGS word, out of CcMask), 16-bit 5555h / 2 clears it.</summary>
        private static void R2Div(Ctx c, int bits, X64R v, X64R t, int fault)
        {
            var a = c.A; X64R ax = X64R.RAX, dx = X64R.RDX;
            R2Need(v != ax && v != dx && t != ax && t != dx, "Div registers");
            if (bits == 32)
            {
                a.AluRR(X64Alu.Cmp, 4, dx, v); a.Jcc(Mut2 == 10 ? X64Cc.A : X64Cc.AE, fault);          // v == 0, or the quotient needs more than 32 bits
                a.Grp3R(6, 4, v);
                return;
            }
            int nq = a.NewLabel();
            if (bits == 8)
            {
                a.MovzxRR(4, t, 1, v); a.ShiftRI(X64Sh.Shl, 4, t, 8); a.AluRR(X64Alu.Cmp, 2, ax, t); a.Jcc(X64Cc.AE, fault);   // AH >= v: v == 0, or the quotient needs more than 8 bits
                a.ShiftRI(X64Sh.Shr, 4, t, 8);
                a.AluRI(X64Alu.Cmp, 2, ax, 5); a.Jcc(X64Cc.NE, nq, true); a.AluRI(X64Alu.Cmp, 4, t, 2); a.Jcc(X64Cc.NE, nq, true);
                a.AluMI(X64Alu.And, 4, R2Mask, R2NZF); a.AluMI(X64Alu.Or, 4, R2Flags, (int)ZF);
                a.Bind(nq);
                a.Grp3R(6, 1, t);                                                                     // div r8: AX / t -> AL, AH; nothing else changes
                return;
            }
            a.MovzxRR(4, t, 2, v); a.AluRR(X64Alu.Cmp, 2, dx, t); a.Jcc(X64Cc.AE, fault);             // DX >= v
            a.AluRI(X64Alu.Cmp, 2, ax, 0x5555); a.Jcc(X64Cc.NE, nq, true); a.TestRR(2, dx, dx); a.Jcc(X64Cc.NE, nq, true); a.AluRI(X64Alu.Cmp, 4, t, 2); a.Jcc(X64Cc.NE, nq, true);
            a.AluMI(X64Alu.And, 4, R2Mask, R2NZF); a.AluMI(X64Alu.And, 4, R2Flags, R2NZF);
            a.Bind(nq);
            a.Grp3R(6, 2, t);                                                                         // div r16: DX:AX / t -> AX, DX; the upper halves stay
        }

        /// <summary>IDIV (no quirk; the record is never touched). v = the divisor, t: scratch (may be v); s, s2: two more (EAX and EDX
        /// are kept in them while the host divides in a wider form; the result is committed with conditional moves, so the fault label
        /// is reached with EAX / EDX as they were). Byte IDIV: AccIdv = false only (Alu2Ok).</summary>
        private static void R2Idiv(Ctx c, int bits, X64R v, X64R t, X64R s, X64R s2, int fault)
        {
            var a = c.A; X64R ax = X64R.RAX, dx = X64R.RDX;
            R2Need(v != ax && v != dx && t != ax && t != dx, "Idiv registers");
            R2Need(s != ax && s != dx && s2 != ax && s2 != dx && s != s2 && s != t && s2 != t && s != v && s2 != v, "Idiv: s / s2");
            void Commit(int sz, X64R d, X64R from) { if (Mut2 == 11) a.MovRR(sz, d, from); else a.CmovRR(sz, X64Cc.E, d, from); }
            if (bits == 8)
            {
                a.MovsxRR(4, t, 1, v); a.TestRR(4, t, t); a.Jcc(X64Cc.E, fault);
                a.MovRR(4, s, ax); a.MovRR(4, s2, dx);
                a.MovsxRR(4, ax, 2, ax); a.Cdq(); a.Grp3R(7, 4, t);                                   // sext(AX) / sext(v): cannot overflow 32 bits
                a.MovsxRR(4, t, 1, ax); a.AluRR(X64Alu.Cmp, 4, t, ax);                                // equal <=> the quotient fits a signed byte
                a.Byte(0x88); a.Byte(0xD4);                                                           // mov ah, dl: AX = remainder : quotient (the flags stay)
                Commit(2, s, ax);
                a.MovRR(4, ax, s); a.MovRR(4, dx, s2);
                a.Jcc(X64Cc.NE, fault);
                return;
            }
            a.MovRR(4, ax, ax);                                                                       // (a zero upper half is needed below; it is one already with the identity map)
            if (bits == 16)
            {
                a.MovsxRR(8, t, 2, v); a.TestRR(4, t, t); a.Jcc(X64Cc.E, fault);
                a.MovRR(4, s, ax); a.MovRR(4, s2, dx);
                a.ShiftRI(X64Sh.Shl, 4, dx, 16); a.MovzxRR(4, ax, 2, ax); a.AluRR(X64Alu.Or, 4, ax, dx);
                a.MovsxdRR(ax, ax); a.Cqo(); a.Grp3R(7, 8, t);                                        // sext(DX:AX) / sext(v): cannot overflow 64 bits
                a.MovsxRR(8, t, 2, ax); a.AluRR(X64Alu.Cmp, 8, t, ax);
                Commit(2, s, ax); Commit(2, s2, dx);
                a.MovRR(4, ax, s); a.MovRR(4, dx, s2);
                a.Jcc(X64Cc.NE, fault);
                return;
            }
            int ok = a.NewLabel(), ovf = a.NewLabel();
            a.MovsxdRR(t, v); a.TestRR(4, t, t); a.Jcc(X64Cc.E, fault);
            a.MovRR(4, s, ax); a.MovRR(4, s2, dx);
            a.ShiftRI(X64Sh.Shl, 8, dx, 32); a.AluRR(X64Alu.Or, 8, ax, dx);                           // rax = EDX:EAX
            a.AluRI(X64Alu.Cmp, 8, t, -1); a.Jcc(X64Cc.NE, ok, true); a.MovRR(8, dx, ax); a.NegR(8, dx); a.Jcc(X64Cc.O, ovf, true); a.Bind(ok);   // long.MinValue / -1 (the host would fault): ZF is 0 at ovf
            a.Cqo(); a.Grp3R(7, 8, t);
            a.MovsxdRR(t, ax); a.AluRR(X64Alu.Cmp, 8, t, ax);
            Commit(4, s, ax); Commit(4, s2, dx);
            a.Bind(ovf);
            a.MovRR(4, ax, s); a.MovRR(4, dx, s2);
            a.Jcc(X64Cc.NE, fault);
        }

        // ================================================================================================================ the handlers
        /// <summary>
        /// DK_GRP2: ROL ROR RCL RCR SHL SHR SAL SAR on E by imm8 / 1 / CL. The interpreter (Grp2OpCore): the count, TranslateE for WRITING
        /// (whatever the count: the guards of a memory operand come first here too), then Grp2: a masked count of 0 changes nothing at
        /// all; a shift writes the SHL / SHR / SAR record and E; a rotate writes E, CF and OF (in the EFLAGS word, out of CcMask).
        /// </summary>
        private static bool EmitGrp2(Ctx c)
        {
            var e = c.E; var a = c.A; int bits = e.Bits, sz = bits / 8, kind = e.Reg, ck = e.Op & 3;
            if (!Alu2Ok(c)) return c.Interp();
            bool rot = kind is 0 or 1, rc = kind is 2 or 3, mem = c.Mem;
            if (c.Denied("grp2") || ck == 2 && c.Denied("grp2-cl") || mem && c.Denied("grp2-mem") || rot && c.Denied("rot") || rc && c.Denied("rcl")) return c.Interp(X64Why.Denied);
            X64M m = default;
            if (mem && !c.MemOperand(sz, true, out m)) return c.Interp(c.MemWhy);
            if (ck != 2)
            {   // by a constant
                int count = ck == 0 ? (int)e.Imm : 1;
                if ((count & 31) == 0) return true;                                                   // nothing (the guards above stay)
                bool inPlace = !mem && bits == 32;                                                    // a 32-bit register: computed where it is
                X64R v = inPlace ? Ctx.G(e.Rm) : Ctx.T0;
                int wr = 2;
                if (rc)
                {
                    R2GetCF(c, Ctx.T1, Ctx.T2);                                                       // (reads only: before the first write)
                    if (!inPlace) R2LoadE(c, Ctx.T0, m);
                    if (mem) a.MovMR(4, R2SpillT3, Ctx.T3);
                    wr = R2RclI(c, kind == 3, bits, count, v, v, Ctx.T1, Ctx.T2, Ctx.T3);
                    if (mem) a.MovRM(4, Ctx.T3, R2SpillT3);
                }
                else
                {
                    if (!inPlace) R2LoadE(c, Ctx.T0, m);
                    if (rot) wr = R2RotI(c, kind == 1, bits, count, v, v, Ctx.T1, Ctx.T2);
                    else R2ShiftI(c, kind, bits, count, v, v, Ctx.T1);
                }
                if (wr == 2 && !inPlace && !(mem && Mut2 == 14)) R2StoreE(c, Ctx.T0, m);
                return true;
            }
            {   // by CL: ECX is the host's count register and the guest's ECX; its value waits in a spill slot
                int skip = a.NewLabel(), end = a.NewLabel();
                if (rc) R2GetCF(c, Ctx.T1, Ctx.T2);
                R2LoadE(c, Ctx.T0, m);
                a.MovMR(4, R2SpillCx, X64R.RCX);
                if (rc)
                {
                    if (mem) a.MovMR(4, R2SpillT3, Ctx.T3);
                    R2RclCl(c, kind == 3, bits, Ctx.T0, Ctx.T0, Ctx.T1, Ctx.T2, Ctx.T3, skip);
                    if (mem) a.MovRM(4, Ctx.T3, R2SpillT3);
                }
                else if (rot) R2RotCl(c, kind == 1, bits, Ctx.T0, Ctx.T0, Ctx.T1, Ctx.T2, skip);
                else R2ShiftCl(c, kind, bits, Ctx.T0, Ctx.T0, Ctx.T1, skip);
                if (Mut2 != 15) a.MovRM(4, X64R.RCX, R2SpillCx);
                if (!(mem && Mut2 == 14)) R2StoreE(c, Ctx.T0, m);                                     // (after ECX is back: E may be ECX / CL / CH)
                a.Jmp(end, true);
                a.Bind(skip);
                a.MovRM(4, X64R.RCX, R2SpillCx);
                a.Bind(end);
                c.FlagsTouched();                                                                     // (the record is the new one or the old one: not known statically)
                return true;
            }
        }

        /// <summary>
        /// DK_GRP3 /2../7 (the decoder makes /0 and /1 DK_G3TEST). Grp3Body: NOT and NEG translate E for writing; MUL / IMUL / DIV / IDIV
        /// read it (the extra clock of MUL / DIV is in the core's cost of the instruction, as the IL's).
        /// </summary>
        private static bool EmitGrp3(Ctx c)
        {
            var e = c.E; var a = c.A; int bits = e.Bits, sz = bits / 8; bool mem = c.Mem;
            X64M m = default;
            if (e.Reg < 2) return c.Interp();
            if (e.Reg == 2)
            {   // NOT E: E = ~E, no flags (lane core's worked example)
                if (mem)
                {
                    if (!c.MemOperand(sz, true, out m)) return c.Interp(c.MemWhy);
                    a.Grp3M(2, sz, m);                                                                // not [m]: read and write in one host instruction, after the guards
                    return true;
                }
                if (sz == 1 && e.Rm >= 4) { c.LoadG(8, Ctx.T0, e.Rm); a.NotR(4, Ctx.T0); c.StoreG(8, e.Rm, Ctx.T0); }
                else a.NotR(sz, Ctx.G(e.Rm));
                return true;
            }
            if (!Alu2Ok(c)) return c.Interp();
            if (c.Denied(e.Reg switch { 3 => "neg", 4 or 5 => "mul", 6 => "div", _ => "idiv" })) return c.Interp(X64Why.Denied);
            if (mem && !c.MemOperand(sz, e.Reg == 3, out m)) return c.Interp(c.MemWhy);
            switch (e.Reg)
            {
                case 3:   // NEG
                    if (!mem && bits == 32) { R2Neg(c, 32, Ctx.G(e.Rm), Ctx.G(e.Rm)); return true; }
                    R2LoadE(c, Ctx.T0, m); R2Neg(c, bits, Ctx.T0, Ctx.T0); R2StoreE(c, Ctx.T0, m);
                    return true;
                case 4:
                case 5:   // MUL / IMUL: eDX:eAX (AX for 8 bits) = eAX * E
                    if (bits == 32)
                    {
                        X64R v = !mem && e.Rm != 0 ? Ctx.G(e.Rm) : Ctx.T0;                            // (the operand EAX itself: a copy; EDX may be hi)
                        if (mem) a.MovRM(4, Ctx.T0, m); else if (e.Rm == 0) a.MovRR(4, Ctx.T0, X64R.RAX);
                        R2Mul1(c, e.Reg == 5, 32, X64R.RAX, v, X64R.RAX, X64R.RDX);
                    }
                    else
                    {
                        R2LoadE(c, Ctx.T1, m);
                        R2Mul1(c, e.Reg == 5, bits, X64R.RAX, Ctx.T1, Ctx.T0, Ctx.T1);
                        a.MovRR(2, X64R.RAX, Ctx.T0); if (bits == 16) a.MovRR(2, X64R.RDX, Ctx.T1);
                    }
                    return true;
                case 6:   // DIV
                    R2LoadE(c, Ctx.T0, m);
                    if (GuardForce) a.Jmp(c.Restart(X64Why.Forced));
                    R2Div(c, bits, Ctx.T0, Ctx.T0, c.Restart(X64Why.Guard));
                    c.FlagsTouched();                                                                 // (the two quirks change ZF)
                    return true;
                default:  // IDIV
                    R2LoadE(c, Ctx.T0, m);
                    if (GuardForce) a.Jmp(c.Restart(X64Why.Forced));
                    R2Idiv(c, bits, Ctx.T0, Ctx.T0, Ctx.T1, Ctx.T2, c.Restart(X64Why.Guard));
                    return true;
            }
        }

        /// <summary>DK_IMUL: Imul2(bits, reg, a, b): Op 0 (0F AF): a = the register, b = E; Op 1 (69 / 6B): a = E, b = the immediate.</summary>
        private static bool EmitImul(Ctx c)
        {
            var e = c.E; var a = c.A; int bits = e.Bits, sz = bits / 8; bool mem = c.Mem;
            if (!Alu2Ok(c) || bits == 8) return c.Interp();
            if (c.Denied("imul2")) return c.Interp(X64Why.Denied);
            X64M m = default;
            if (mem && !c.MemOperand(sz, false, out m)) return c.Interp(c.MemWhy);
            X64R g = Ctx.G(e.Reg);
            if (e.Op == 0)
            {
                if (bits == 32)
                {
                    if (mem) a.MovRM(4, Ctx.T0, m);
                    R2Imul2RR(c, 32, g, mem ? Ctx.T0 : Ctx.G(e.Rm), g, Ctx.T1);
                }
                else
                {
                    if (mem) a.MovzxRM(4, Ctx.T2, 2, m);                                              // (T2: no core service that uses it runs inside the recipe)
                    R2Imul2RR(c, 16, g, mem ? Ctx.T2 : Ctx.G(e.Rm), Ctx.T0, Ctx.T1);
                    c.StoreG(16, e.Reg, Ctx.T0);
                }
            }
            else if (bits == 32)
            {
                if (mem) a.MovRM(4, Ctx.T0, m);
                R2Imul2RI(c, 32, mem ? Ctx.T0 : Ctx.G(e.Rm), e.Imm, g, Ctx.T1);
            }
            else
            {
                if (mem) a.MovzxRM(4, Ctx.T0, 2, m);
                R2Imul2RI(c, 16, mem ? Ctx.T0 : Ctx.G(e.Rm), e.Imm, Ctx.T0, Ctx.T1);
                c.StoreG(16, e.Reg, Ctx.T0);
            }
            return true;
        }

        /// <summary>DK_FLAGOP (JFlagOp): CMC F5, CLC F8, STC F9, CLD FC, STD FD natively; CLI FA and FWAIT 9B can fault: the helper.</summary>
        private static bool EmitFlagOp(Ctx c)
        {
            var e = c.E; var a = c.A;
            if (c.Denied("flagop")) return c.Interp(X64Why.Denied);
            switch (e.Op)
            {
                case 0xf8: a.AluMI(X64Alu.And, 4, R2Mask, R2NCF); a.AluMI(X64Alu.And, 4, R2Flags, R2NCF); break;
                case 0xf9: a.AluMI(X64Alu.And, 4, R2Mask, R2NCF); a.AluMI(X64Alu.Or, 4, R2Flags, (int)CF); break;
                case 0xf5:
                    R2GetCF(c, Ctx.T0, Ctx.T1);
                    if (Mut2 != 13) a.AluRI(X64Alu.Xor, 4, Ctx.T0, 1);
                    a.AluMI(X64Alu.And, 4, R2Mask, R2NCF); a.AluMI(X64Alu.And, 4, R2Flags, R2NCF); a.AluMR(X64Alu.Or, 4, R2Flags, Ctx.T0);
                    break;
                case 0xfc: case 0xfd:
                    if ((e.Op == 0xfc) != (Mut2 == 16)) a.AluMI(X64Alu.And, 4, R2Flags, unchecked((int)~DF)); else a.AluMI(X64Alu.Or, 4, R2Flags, (int)DF);
                    break;
                case 0xfa: case 0x9b:
                    if (c.Denied("flagop-helper")) return c.Interp(X64Why.Denied);
                    if (ReachFlagOp(c) != 0) return true;   // W3-S3 (X86_X64FWAIT: CLI / FWAIT natively)
                    c.FlagsTouched(); c.Helper(HidFlagOp);
                    return true;
                default: return c.Interp();
            }
            c.FlagsTouched();
            return true;
        }

        /// <summary>CLI / FWAIT as the IL's DK_FLAGOP case: JPrep (they may fault), JFlagOp.</summary>
        private static int HFlagOp(I386 cpu, BlockInfo b, int k, ref long cyc)
        {
            var e = b.Ins(k);
            cpu.JPrep(b.Ip(cpu, k), b.NextIp(cpu, k), b.Pa(k) + e.Len, e.O16, e.A16, e.SegRaw, e.Mod, e.Reg, e.Rm, 0);
            return cpu.JFlagOp(e.Op) ? HOk : HFail;
        }
    }
}
