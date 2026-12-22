// x64 megasprint, lane R-FPU: PROVEN native x64 sequences for the x87 forms, as the core really models them (I386.Fpu.cs / I386.FpuJit.cs:
// 80-bit registers, arithmetic in IEEE double round-to-nearest whatever the control word says, integer stores exact with the control
// word's rounding mode, IE / ZE / OE only). Two parts:
//
//   X64FpuRecipes   the emitters, over X64Asm. Register-agnostic: the FPU state is addressed through an X64FpuLayout (one base register
//                   plus displacements), the scratch registers come in an X64FpuRegs. Nothing here touches X64Backend*.cs or I386*.cs.
//   FpuRecipeTests  the driver (x64rt fpu ...): runs every recipe natively against the interpreter's own C# routine. Alone (shim) the
//                   reference is a verbatim twin of the I386.Fpu.cs model; with "- <BrokenNes dll>" it is the REAL compiled I386
//                   (private methods bound by reflection on an I386 object), and the twin is checked against it too.
//
// THE CONTRACT OF EVERY RECIPE (the emitter lanes rely on it):
//   1. Check first, commit after. A recipe jumps to its `slow` label only BEFORE it has written anything the guest can see. At `slow`
//      the caller runs the instruction through the ordinary helper (JFx2_* / JFxMem / JFxReg / JPrep + JFpu), counted. The only thing
//      a recipe may have written before `slow` is the St() double cache (_fd / _fdM / _fdE), which is not guest state and stays a valid
//      cache (each triple is ExtToDouble of its own key).
//   2. Past `slow` the result is bit-identical to the interpreter: registers, tags, TOP, status word, memory operand. No guessing:
//      whatever is not proven (NaN operands or results, infinities out of arithmetic, stack faults, unmasked exceptions, 80-bit
//      unnormals / denormal doubles out of ExtToDouble) goes to `slow`.
//   3. MXCSR must be 0x1F80 in its control bits (round to nearest, all masked, no DAZ / FTZ): what .NET runs with, and what
//      X64Layout.PinMxcsr pins. The recipes never write MXCSR; they only set its sticky status bits, which nothing reads.
//   4. RCX is the shift count: the recipes that shift by a variable amount clobber it (named in each summary). None of the registers of
//      X64FpuRegs may be RCX or the layout's base. EFLAGS are clobbered. xmm: only the three of X64FpuRegs.
//   5. Out-of-line parts (cache miss, zero / denormal, special values) are deferred: call Flush() after the block's own last instruction
//      (after its exit jump), or they are never emitted (Flush throws nothing; an unflushed tail is caught by X64Asm.Relocate: unbound label).

using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86
{
    /// <summary>Where the x87 state is: [Base + displacement]. Arrays are in the core's own shapes: _fm ulong[8], _fe ushort[8], _fd double[8],
    /// _fdM ulong[8], _fdE ushort[8]; the scalars are 4 bytes each (_fempty, _ftop, _ftagValid, _fcw, _fsw, _fip, _fcs, _fdp, _fds, _fop, Cr0).</summary>
    internal sealed class X64FpuLayout
    {
        public X64R Base;
        public int Fm, Fe, Fd, FdM, FdE, Empty, Top, TagValid, Fcw, Fsw, Fip, Fcs, Fdp, Fds, Fop, Cr0;
        public X64M F(int off) => new(Base, off);
        public X64M A(int off, X64R index, int scale) => new(Base, index, scale, off);
    }

    /// <summary>The scratch registers of a recipe: six general registers (none RCX, none the layout's base, all different) and three xmm.
    /// When T is RAX the compares use LAHF (2 instructions) instead of three CMOVs.</summary>
    internal readonly struct X64FpuRegs
    {
        public readonly X64R P0, P1, M, Se, D, T; public readonly int X0, X1, X2;
        public X64FpuRegs(X64R p0, X64R p1, X64R m, X64R se, X64R d, X64R t, int x0, int x1, int x2)
        { P0 = p0; P1 = p1; M = m; Se = se; D = d; T = t; X0 = x0; X1 = x1; X2 = x2; }
    }

    /// <summary>The memory operand kinds of the arithmetic / load / store forms.</summary>
    internal enum X64FpuMem : byte { M32Real, M64Real, M16Int, M32Int, M64Int, M80 }

    internal sealed class X64FpuRecipes
    {
        private readonly X64Asm a; private readonly X64FpuLayout L; private readonly X64FpuRegs R;
        private readonly List<Action> _tail = new();
        private const X64R RCX = X64R.RCX;
        /// <summary>TEST ONLY (x64rt fpu canary=1): a deliberately wrong recipe, to prove the driver sees it. Always 0 in a product.</summary>
        internal static int TestMutant;

        public X64FpuRecipes(X64Asm asm, X64FpuLayout layout, X64FpuRegs regs)
        {
            a = asm; L = layout; R = regs;
            X64R[] g = { regs.P0, regs.P1, regs.M, regs.Se, regs.D, regs.T };
            for (int i = 0; i < g.Length; i++)
            {
                if (g[i] == RCX || g[i] == X64R.RSP || g[i] == layout.Base) throw new ArgumentException("x64 fpu: scratch register " + g[i] + " is rcx / rsp / the base");
                for (int j = 0; j < i; j++) if (g[i] == g[j]) throw new ArgumentException("x64 fpu: scratch register used twice");
            }
            if (regs.X0 == regs.X1 || regs.X0 == regs.X2 || regs.X1 == regs.X2) throw new ArgumentException("x64 fpu: xmm register used twice");
        }

        /// <summary>Emit the deferred out-of-line parts. Call once the block's straight-line code is complete.</summary>
        public void Flush() { for (int i = 0; i < _tail.Count; i++) _tail[i](); _tail.Clear(); }

        // ---------------- small encodings X64Asm has no name for ----------------
        private void Bsr(X64R dst, X64R src) => a.RR(8, 0x0FBD, (int)dst, (int)src);
        private void Bts(int size, X64R r, X64R bit) => a.RR(size, 0x0FAB, (int)bit, (int)r);
        private void Btr(int size, X64R r, X64R bit) => a.RR(size, 0x0FB3, (int)bit, (int)r);
        private void MovqXR(int x, X64R r) => a.SseRR(0x66, 0x6E, x, (int)r, true);
        private void MovqRX(X64R r, int x) => a.SseRR(0x66, 0x7E, x, (int)r, true);
        private void MovsdXM(int x, in X64M m) => a.SseRM(0xF2, 0x10, x, m);
        private void MovsdMX(in X64M m, int x) => a.SseRM(0xF2, 0x11, x, m);
        private void Ucomisd(int x, int y) => a.SseRR(0x66, 0x2E, x, y);
        private static X64M Off(in X64M m, int d) => m.HasIndex ? new X64M(m.Base, m.Index, m.Scale, m.Disp + d) : new X64M(m.Base, m.Disp + d);

        // ================= the value conversions (pure: registers in, registers out) =================

        /// <summary>DoubleToExt: the double whose bits are in <paramref name="b"/> (kept) to the 80-bit pair m (64 bits) / se (zero-extended
        /// 16 bits). Scratch t. Clobbers RCX on the denormal path. With <paramref name="infNanSlow"/> >= 0 an infinity or a NaN jumps there
        /// (nothing written) instead of being converted. 14 instructions straight-line for a normal number.</summary>
        public void DoubleToExt(X64R b, X64R m, X64R se, X64R t, int infNanSlow = -1)
        {
            int special = a.NewLabel(), done = a.NewLabel();
            a.MovRR(8, se, b); a.ShiftRI(X64Sh.Shr, 8, se, 52);                              // sign << 11 | exponent
            a.MovRR(8, m, b); a.ShiftRI(X64Sh.Shl, 8, m, 12); a.ShiftRI(X64Sh.Shr, 8, m, 1);  // fraction << 11
            a.MovRR(4, t, se); a.AluRI(X64Alu.And, 4, t, 0x7ff);
            a.ShiftRI(X64Sh.Shr, 4, se, 11); a.ShiftRI(X64Sh.Shl, 4, se, 15);                 // the sign at bit 15
            a.AluRI(X64Alu.Sub, 4, t, 1); a.AluRI(X64Alu.Cmp, 4, t, 0x7fe); a.Jcc(X64Cc.AE, special);   // exponent 0 or 7FF
            a.Lea(4, se, new X64M(se, t, 1, 15361)); a.BtRI(5, 8, m, 63);                     // se = sign | exp - 1023 + 16383; the integer bit
            a.Bind(done);
            _tail.Add(() =>
            {
                int zd = a.NewLabel(), inf = a.NewLabel();
                a.Bind(special);
                a.AluRI(X64Alu.Cmp, 4, t, 0x7fe); a.Jcc(X64Cc.NE, zd, true);
                if (infNanSlow >= 0) a.Jmp(infNanSlow);
                else
                {
                    a.AluRI(X64Alu.Or, 4, se, 0x7fff);
                    a.TestRR(8, m, m); a.Jcc(X64Cc.E, inf, true);
                    a.BtRI(5, 8, m, 62);                                                      // a NaN: the quiet bit
                    a.Bind(inf); a.BtRI(5, 8, m, 63); a.Jmp(done);
                }
                a.Bind(zd);
                a.TestRR(8, m, m); a.Jcc(X64Cc.E, done);                                      // zero: m = 0, se = sign
                Bsr(RCX, m); a.AluRI(X64Alu.Xor, 4, RCX, 63); a.ShiftRCl(X64Sh.Shl, 8, m);    // a denormal: normalise
                a.MovRI(4, t, TestMutant == 5 ? 15360 : 15361); a.AluRR(X64Alu.Sub, 4, t, RCX); a.AluRR(X64Alu.Or, 4, se, t);
                a.Jmp(done);
            });
        }

        /// <summary>ExtToDouble: the 80-bit pair m / se (zero-extended 16 bits; both kept) to the double's bits in <paramref name="d"/>.
        /// Scratch t. Native: every normalised value whose double is a normal number (rounded to nearest even, the carry into the exponent
        /// and the overflow to infinity at 2^1024 - ulp/2 included), zeros (m = 0 with any exponent), infinities and NaNs (pseudo forms as
        /// the core reads them). To <paramref name="slow"/>: unnormals, 80-bit denormals, and values under 2^-1022 or from 2^1024 up (the
        /// core's Math.ScaleB path). 13 instructions straight-line.</summary>
        public void ExtToDouble(X64R m, X64R se, X64R d, X64R t, int slow)
        {
            int special = a.NewLabel(), sign = a.NewLabel();
            a.MovRR(4, t, se); a.AluRI(X64Alu.And, 4, t, 0x7fff); a.AluRI(X64Alu.Sub, 4, t, 15361);
            a.AluRI(X64Alu.Cmp, 4, t, 2045); a.Jcc(X64Cc.A, special);                         // double exponent 1 .. 2046 only
            a.TestRR(8, m, m); a.Jcc(X64Cc.NS, special);                                      // the integer bit must be set
            a.ShiftRI(X64Sh.Shl, 8, t, 52); a.MovRR(8, d, m); a.ShiftRI(X64Sh.Shr, 8, d, 11); a.AluRR(X64Alu.Add, 8, d, t);   // (exp - 1) << 52 + the 53 bits
            a.MovRR(4, t, m); a.AluRI(X64Alu.And, 4, t, 0x7ff); a.BtRI(4, 8, m, 11); a.AluRI(X64Alu.Adc, 4, t, TestMutant == 2 ? 0x400 : 0x3ff);          // the 11 lost bits + 3FF + the last kept bit
            a.ShiftRI(X64Sh.Shr, 4, t, 11); a.AluRR(X64Alu.Add, 8, d, t);                                                      // round to nearest even (a carry bumps the exponent)
            a.Bind(sign);
            a.MovRR(4, t, se); a.ShiftRI(X64Sh.Shr, 4, t, 15); a.ShiftRI(X64Sh.Shl, 8, t, 63); a.AluRR(X64Alu.Or, 8, d, t);
            _tail.Add(() =>
            {
                int infnan = a.NewLabel(), l = a.NewLabel();
                a.Bind(special);
                a.AluRI(X64Alu.Cmp, 4, t, 0x7fff - 15361); a.Jcc(X64Cc.E, infnan, true);
                a.TestRR(8, m, m); a.Jcc(X64Cc.NE, slow);
                a.AluRR(X64Alu.Xor, 4, d, d); a.Jmp(sign);                                    // zero
                a.Bind(infnan);
                a.MovRR(8, d, m); a.ShiftRI(X64Sh.Shl, 8, d, 1);
                a.MovRI64(t, 0x7ff0000000000000); a.Jcc(X64Cc.E, l, true);                    // (mov keeps the flags of the shift)
                a.BtRI(5, 8, t, 51);                                                          // a NaN: 7FF8... | the payload
                a.Bind(l); a.ShiftRI(X64Sh.Shr, 8, d, 12); a.AluRR(X64Alu.Or, 8, d, t); a.Jmp(sign);
            });
        }

        /// <summary>LongToExt: the signed 64-bit integer in <paramref name="v"/> (kept) to m / se. Scratch t. Clobbers RCX. Exact (FILD).</summary>
        public void LongToExt(X64R v, X64R m, X64R se, X64R t)
        {
            int done = a.NewLabel();
            a.MovRR(8, m, v); a.AluRR(X64Alu.Xor, 4, se, se); a.TestRR(8, m, m); a.Jcc(X64Cc.E, done, true);
            a.NegR(8, m); a.CmovRR(8, X64Cc.S, m, v);                                         // |v| (2^63 for long.MinValue)
            Bsr(RCX, m); a.Lea(4, se, new X64M(RCX, 16383)); a.AluRI(X64Alu.Xor, 4, RCX, 63); a.ShiftRCl(X64Sh.Shl, 8, m);
            a.MovRR(8, t, v); a.ShiftRI(X64Sh.Shr, 8, t, 63); a.ShiftRI(X64Sh.Shl, 4, t, 15); a.AluRR(X64Alu.Or, 4, se, t);
            a.Bind(done);
        }

        /// <summary>ExtToLong: m / se (kept) rounded to a signed integer of <paramref name="bits"/> (16, 32, 64) with the rounding mode
        /// of the control word (read from the layout at run time), in <paramref name="v"/>. Scratch fr, t. Clobbers RCX. NaN, infinity
        /// and out of range jump to <paramref name="invalid"/> with nothing written. Exact, every rounding mode (FIST / FISTP / FRNDINT).</summary>
        public void ExtToLong(X64R m, X64R se, int bits, X64R v, X64R fr, X64R t, int invalid)
        {
            int done = a.NewLabel(), noshift = a.NewLabel(), tiny = a.NewLabel(), round = a.NewLabel(), directed = a.NewLabel(), up = a.NewLabel(), range = a.NewLabel(), negc = a.NewLabel();
            a.MovRR(4, t, se); a.AluRI(X64Alu.And, 4, t, 0x7fff); a.AluRI(X64Alu.Cmp, 4, t, 0x7fff); a.Jcc(X64Cc.E, invalid);
            a.AluRR(X64Alu.Xor, 4, v, v);
            a.TestRR(8, m, m); a.Jcc(X64Cc.E, done);
            a.MovRI(4, RCX, 16446); a.AluRR(X64Alu.Sub, 4, RCX, t); a.Jcc(X64Cc.L, invalid); a.Jcc(X64Cc.E, noshift);   // shift = 16383 + 63 - e
            a.AluRI(X64Alu.Cmp, 4, RCX, 64); a.Jcc(X64Cc.AE, tiny);
            a.MovRR(8, v, m); a.ShiftRCl(X64Sh.Shr, 8, v); a.MovRR(8, fr, m); a.NegR(4, RCX); a.ShiftRCl(X64Sh.Shl, 8, fr);  // integer part, fraction << (64 - shift)
            a.Bind(round);
            a.MovRM(4, t, L.F(L.Fcw)); a.ShiftRI(X64Sh.Shr, 4, t, 10); a.AluRI(X64Alu.And, 4, t, 3); a.Jcc(X64Cc.NE, directed);
            a.MovRI64(t, unchecked((long)0x8000000000000000)); a.AluRR(X64Alu.Cmp, 8, fr, t); a.Jcc(X64Cc.B, range, true); a.Jcc(X64Cc.A, up, true);
            if (TestMutant != 3) { a.TestRI(4, v, 1); a.Jcc(X64Cc.E, range, true); }           // a tie: to even
            a.Bind(up); a.AluRI(X64Alu.Add, 8, v, 1); a.Jcc(X64Cc.B, invalid);
            a.Bind(range);
            a.MovRI(8, t, 1L << (bits - 1));
            a.TestRI(4, se, 0x8000); a.Jcc(X64Cc.NE, negc, true);
            a.AluRR(X64Alu.Cmp, 8, v, t); a.Jcc(X64Cc.AE, invalid); a.Jmp(done, true);
            a.Bind(negc); a.AluRR(X64Alu.Cmp, 8, v, t); a.Jcc(X64Cc.A, invalid); a.NegR(8, v);
            a.Bind(done);
            _tail.Add(() =>
            {
                a.Bind(tiny); a.MovRI(4, fr, 1); a.CmovRR(8, X64Cc.E, fr, m); a.Jmp(round);   // |x| < 1: the fraction is m itself at shift 64, "under a half" beyond
                a.Bind(noshift); a.MovRR(8, v, m); a.Jmp(range);
                a.Bind(directed);
                a.AluRI(X64Alu.Cmp, 4, t, 3); a.Jcc(X64Cc.E, range);                          // chop
                a.TestRR(8, fr, fr); a.Jcc(X64Cc.E, range);
                a.MovRR(4, RCX, se); a.ShiftRI(X64Sh.Shr, 4, RCX, 15); a.AluRR(X64Alu.Xor, 4, RCX, t);   // down (1) rounds up in magnitude when negative, up (2) when positive
                a.TestRI(4, RCX, 1); a.Jcc(X64Cc.NE, range); a.Jmp(up);
            });
        }

        // ================= the stack =================

        /// <summary>p = Phys(i) = (_ftop + i) &amp; 7.</summary>
        public void Phys(int i, X64R p)
        {
            a.MovRM(4, p, L.F(L.Top));
            if ((i & 7) != 0) { a.AluRI(X64Alu.Add, 4, p, i & 7); a.AluRI(X64Alu.And, 4, p, 7); }
        }
        private void PhysFrom(X64R p0, int i, X64R p) { a.Lea(4, p, new X64M(p0, i & 7)); a.AluRI(X64Alu.And, 4, p, 7); }

        /// <summary>The checks of every fast-path helper (JFx*): CR0.EM / TS (the #NM) and, for a waiting instruction, a pending x87
        /// exception (ES): to <paramref name="slow"/>, nothing changed.</summary>
        public void Guard(int slow, bool waiting = true)
        {
            a.TestMI(4, L.F(L.Cr0), 0xc); a.Jcc(X64Cc.NE, slow);
            if (waiting) { a.TestMI(4, L.F(L.Fsw), 0x80); a.Jcc(X64Cc.NE, slow); }
        }

        /// <summary>FpuBody's instruction / operand pointers (not for FLDCW, FNSTCW, FNSTSW, FNINIT, FNCLEX): _fip, _fcs, _fop and, with a
        /// memory operand, _fdp (the offset, in <paramref name="ea"/>) and _fds. csSel / dsSel: where the selectors are (SegSel[...], 4 bytes).</summary>
        public void Pointers(uint ip0, int fop, in X64M csSel, bool mem, X64R ea, in X64M dsSel)
        {
            a.MovMI(4, L.F(L.Fip), (int)ip0);
            a.MovRM(4, R.T, csSel); a.MovMR(4, L.F(L.Fcs), R.T);
            a.MovMI(4, L.F(L.Fop), fop);
            if (mem) { a.MovMR(4, L.F(L.Fdp), ea); a.MovRM(4, R.T, dsSel); a.MovMR(4, L.F(L.Fds), R.T); }
        }

        /// <summary>St(): the double of physical register <paramref name="p"/> (kept) in xmm <paramref name="x"/>, through the core's cache
        /// (_fd / _fdM / _fdE; a miss converts natively and fills the cache as St does). Leaves the register's 80-bit pair in M / Se.
        /// Uses M, Se, D, T. To <paramref name="slow"/> when ExtToDouble is not native for the value. 6 instructions on a cache hit.</summary>
        public void LoadSt(X64R p, int x, int slow)
        {
            int miss = a.NewLabel(), back = a.NewLabel();
            a.MovRM(8, R.M, L.A(L.Fm, p, 8)); a.MovzxRM(4, R.Se, 2, L.A(L.Fe, p, 2));
            a.AluRM(X64Alu.Cmp, 8, R.M, L.A(L.FdM, p, 8)); a.Jcc(X64Cc.NE, miss);
            a.AluRM(X64Alu.Cmp, 2, R.Se, L.A(L.FdE, p, 2)); a.Jcc(X64Cc.NE, miss);
            MovsdXM(x, L.A(L.Fd, p, 8));
            a.Bind(back);
            _tail.Add(() =>
            {
                a.Bind(miss);
                ExtToDouble(R.M, R.Se, R.D, R.T, slow);
                if (TestMutant != 10) a.MovMR(8, L.A(L.Fd, p, 8), R.D);
                a.MovMR(8, L.A(L.FdM, p, 8), R.M); a.MovMR(2, L.A(L.FdE, p, 2), R.Se);
                MovqXR(x, R.D); a.Jmp(back);
            });
        }

        /// <summary>The commit of SetSt for a register that is known not empty: the pair M / Se and the double in xmm x (its cache entry).
        /// <paramref name="cache"/>: 1 = the value is known not to be a NaN (always cached), 0 = test it, -1 = no cache entry (SetStRaw).</summary>
        private void StoreSt(X64R p, int x, int cache, bool clearEmpty)
        {
            a.MovMR(8, L.A(L.Fm, p, 8), R.M); a.MovMR(2, L.A(L.Fe, p, 2), R.Se);
            if (clearEmpty) { a.MovRM(4, R.T, L.F(L.Empty)); Btr(4, R.T, p); a.MovMR(4, L.F(L.Empty), R.T); }
            if (TestMutant != 6) { a.MovRM(4, R.T, L.F(L.TagValid)); Btr(4, R.T, p); a.MovMR(4, L.F(L.TagValid), R.T); }
            if (cache < 0) return;
            int skip = a.NewLabel();
            if (cache == 0) { Ucomisd(x, x); a.Jcc(X64Cc.P, skip, true); }
            MovsdMX(L.A(L.Fd, p, 8), x); a.MovMR(8, L.A(L.FdM, p, 8), R.M); a.MovMR(2, L.A(L.FdE, p, 2), R.Se);
            a.Bind(skip);
        }

        /// <summary>FPop, <paramref name="p0"/> = Phys(0) (clobbered when <paramref name="twice"/>). Uses T.</summary>
        private void Pop(X64R p0, bool twice = false)
        {
            a.MovRM(4, R.T, L.F(L.Empty)); Bts(4, R.T, p0);
            if (twice) { a.Lea(4, p0, new X64M(p0, 1)); a.AluRI(X64Alu.And, 4, p0, 7); Bts(4, R.T, p0); }
            a.MovMR(4, L.F(L.Empty), R.T);
            a.Lea(4, R.T, new X64M(p0, 1)); a.AluRI(X64Alu.And, 4, R.T, 7); a.MovMR(4, L.F(L.Top), R.T);
        }

        /// <summary>The first half of FPushRaw: P0 = the slot under TOP; to <paramref name="slow"/> when it is not empty (stack overflow).</summary>
        private void PushCheck(int slow)
        {
            a.MovRM(4, R.P0, L.F(L.Top)); a.AluRI(X64Alu.Sub, 4, R.P0, 1); a.AluRI(X64Alu.And, 4, R.P0, 7);
            a.MovRM(4, R.T, L.F(L.Empty)); a.BtRR(4, R.T, R.P0); a.Jcc(X64Cc.AE, slow);
        }
        /// <summary>The second half: C1 cleared, TOP moved, M / Se stored, the tags.</summary>
        private void PushCommit(int x, int cache)
        {
            a.AluMI(X64Alu.And, 4, L.F(L.Fsw), ~0x200);
            a.MovMR(4, L.F(L.Top), R.P0);
            StoreSt(R.P0, x, cache, true);
        }

        // ================= arithmetic (FArith) =================

        /// <summary>The D8-style operation (0 add, 1 mul, 4 sub, 5 subr, 6 div, 7 divr) of a = xmm xa and b = xmm xb; returns the xmm that
        /// holds the result (xa, or xb for the reversed two; the other operand is kept).</summary>
        private int ArithOp(int op, int xa, int xb)
        {
            switch (op)
            {
                case 0: a.SseRR(0xF2, 0x58, xa, xb); return xa;
                case 1: a.SseRR(0xF2, 0x59, xa, xb); return xa;
                case 4: a.SseRR(0xF2, 0x5C, xa, xb); return xa;
                case 6: a.SseRR(0xF2, 0x5E, xa, xb); return xa;
                case 5: if (xa == xb) { a.SseRR(0xF2, 0x5C, xa, xa); return xa; } if (TestMutant == 1) { a.SseRR(0xF2, 0x5C, xa, xb); return xa; } a.SseRR(0xF2, 0x5C, xb, xa); return xb;
                case 7: if (xa == xb) { a.SseRR(0xF2, 0x5E, xa, xa); return xa; } a.SseRR(0xF2, 0x5E, xb, xa); return xb;
                default: throw new ArgumentException("x64 fpu: arithmetic op " + op);
            }
        }

        /// <summary>FArith + SetSt of a FINITE result into the (not empty) register p: the result in xmm xr. An infinite or NaN result
        /// (every case in which FArith raises IE / ZE / OE, and every NaN operand) goes to <paramref name="slow"/> before anything is written.</summary>
        private void ArithStore(X64R p, int xr, int slow)
        {
            MovqRX(R.D, xr);
            DoubleToExt(R.D, R.M, R.Se, R.T, TestMutant == 9 ? -1 : slow);
            StoreSt(p, xr, 1, false);
        }

        /// <summary>D8 / DC / DE with a register operand: FADD / FMUL / FSUB / FSUBR / FDIV / FDIVR ST(0),ST(i) (esc 0), ST(i),ST(0)
        /// (esc 4), and the popping forms (esc 6); reg = the ModR/M reg field as the core's FpuReg takes it (not 2, 3). Clobbers RCX.</summary>
        public void ArithReg(int esc, int reg, int i, int slow)
        {
            if (esc != 0 && esc != 4 && esc != 6 || reg == 2 || reg == 3) throw new ArgumentException("x64 fpu: not an arithmetic register form");
            i &= 7;
            int dst = esc == 0 ? 0 : i, op = esc == 0 ? reg : reg >= 4 ? reg ^ 1 : reg;
            X64R p0 = R.P0, pi = i == 0 ? R.P0 : R.P1;
            a.MovRM(4, p0, L.F(L.Top));
            a.MovRM(4, R.T, L.F(L.Empty)); a.BtRR(4, R.T, p0); a.Jcc(X64Cc.B, slow);
            if (i != 0) { PhysFrom(p0, i, pi); a.BtRR(4, R.T, pi); a.Jcc(X64Cc.B, slow); }
            LoadSt(p0, R.X0, slow);
            int xi = R.X0;
            if (i != 0) { LoadSt(pi, R.X1, slow); xi = R.X1; }
            int xr = dst == 0 ? ArithOp(op, R.X0, xi) : ArithOp(op, xi, R.X0);
            ArithStore(dst == 0 ? p0 : pi, xr, slow);
            if (esc == 6) Pop(p0);
        }

        /// <summary>The memory operand of D8 / DA / DC / DE as the core converts it: m32real through cvtss2sd, m64real, m16int exact, and
        /// m32int THROUGH A FLOAT (the core's "esc == 0 ? float : int" makes the integer a float: 24 bits; kept, it is what the guest sees).</summary>
        private void LoadOperand(X64FpuMem kind, in X64M src, int x)
        {
            switch (kind)
            {
                case X64FpuMem.M32Real: a.SseRM(0xF3, 0x5A, x, src); break;
                case X64FpuMem.M64Real: MovsdXM(x, src); break;
                case X64FpuMem.M16Int: a.MovsxRM(4, R.T, 2, src); a.SseRR(0xF2, 0x2A, x, (int)R.T); break;
                case X64FpuMem.M32Int: if (TestMutant == 7) { a.SseRM(0xF2, 0x2A, x, src); break; } a.SseRM(0xF3, 0x2A, x, src); a.SseRR(0xF3, 0x5A, x, x); break;
                default: throw new ArgumentException("x64 fpu: operand kind " + kind);
            }
        }

        /// <summary>D8 / DA / DC / DE with a memory operand at the HOST address <paramref name="src"/> (the caller has translated it):
        /// reg 0, 1, 4-7 arithmetic into ST(0); reg 2 / 3 FCOM / FCOMP. Clobbers RCX.</summary>
        public void ArithMem(X64FpuMem kind, int reg, in X64M src, int slow)
        {
            X64R p0 = R.P0;
            a.MovRM(4, p0, L.F(L.Top));
            a.MovRM(4, R.T, L.F(L.Empty)); a.BtRR(4, R.T, p0); a.Jcc(X64Cc.B, slow);
            LoadSt(p0, R.X0, slow);
            LoadOperand(kind, src, R.X1);
            if (reg == 2 || reg == 3) { Compare(R.X0, R.X1, false, slow); if (reg == 3) Pop(p0); return; }
            ArithStore(p0, ArithOp(reg, R.X0, R.X1), slow);
        }

        // ================= compares =================

        /// <summary>FCompare: C0 / C2 / C3 from a = xmm xa against b = xmm xb, C1 cleared. A NaN with <paramref name="unordered"/> false
        /// raises IE: masked, the bit is set here; unmasked, to <paramref name="slow"/> first. Uses T and D.</summary>
        public void Compare(int xa, int xb, bool unordered, int slow)
        {
            X64R t = R.T, u = R.D;
            Ucomisd(xa, xb);
            if (t == X64R.RAX)
            {   // LAHF: CF, PF, ZF land on C0 (bit 8), C2 (bit 10), C3 (bit 14) of AX
                a.Lahf();
                if (!unordered)
                {
                    int ok = a.NewLabel(), merge = a.NewLabel();
                    a.Jcc(X64Cc.NP, ok, true);
                    a.TestMI(4, L.F(L.Fcw), 1); a.Jcc(X64Cc.E, slow);
                    a.MovRI(4, t, 0x4501); a.Jmp(merge, true);
                    a.Bind(ok); a.AluRI(X64Alu.And, 4, t, 0x4500);
                    a.Bind(merge);
                }
                else a.AluRI(X64Alu.And, 4, t, 0x4500);
            }
            else
            {
                a.MovRI(4, t, 0);
                a.MovRI(4, u, 0x0100); a.CmovRR(4, X64Cc.B, t, u);
                a.MovRI(4, u, 0x4000); a.CmovRR(4, X64Cc.E, t, u);
                a.MovRI(4, u, 0x4500); a.CmovRR(4, X64Cc.P, t, u);
                if (!unordered)
                {
                    int ok = a.NewLabel();
                    a.Jcc(X64Cc.NP, ok, true);
                    a.TestMI(4, L.F(L.Fcw), 1); a.Jcc(X64Cc.E, slow);
                    a.AluRI(X64Alu.Or, 4, t, 1);
                    a.Bind(ok);
                }
            }
            a.MovRM(4, u, L.F(L.Fsw)); a.AluRI(X64Alu.And, 4, u, TestMutant == 4 ? ~0x4500 : ~0x4700); a.AluRR(X64Alu.Or, 4, u, t); a.MovMR(4, L.F(L.Fsw), u);
        }

        /// <summary>FCOM / FCOMP ST(i) (D8 D0+i, D8 D8+i), FCOMPP (DE D9: i = 1, pops = 2), FUCOM / FUCOMP ST(i) (DD E0+i, DD E8+i),
        /// FUCOMPP (DA E9), and FTST (D9 E4: <paramref name="i"/> = -1, against +0.0).</summary>
        public void CompareReg(int i, bool unordered, int pops, int slow)
        {
            X64R p0 = R.P0;
            a.MovRM(4, p0, L.F(L.Top));
            a.MovRM(4, R.T, L.F(L.Empty)); a.BtRR(4, R.T, p0); a.Jcc(X64Cc.B, slow);
            int xb = R.X0;
            if (i > 0 && (i & 7) != 0) { PhysFrom(p0, i, R.P1); a.BtRR(4, R.T, R.P1); a.Jcc(X64Cc.B, slow); }
            LoadSt(p0, R.X0, slow);
            if (i < 0) { a.SseRR(0x66, 0x57, R.X1, R.X1); xb = R.X1; }
            else if ((i & 7) != 0) { LoadSt(R.P1, R.X1, slow); xb = R.X1; }
            Compare(R.X0, xb, unordered, slow);
            if (pops != 0) Pop(p0, pops == 2);
        }

        /// <summary>FXAM (D9 E5). Never slow.</summary>
        public void Fxam()
        {
            int store = a.NewLabel(), infnan = a.NewLabel(), zeroden = a.NewLabel(), notEmpty = a.NewLabel();
            a.MovRM(4, R.P0, L.F(L.Top));
            a.MovRM(4, R.D, L.F(L.Fsw)); a.AluRI(X64Alu.And, 4, R.D, ~0x4700);
            a.MovzxRM(4, R.Se, 2, L.A(L.Fe, R.P0, 2));
            a.MovRR(4, R.T, R.Se); a.ShiftRI(X64Sh.Shr, 4, R.T, 15); a.ShiftRI(X64Sh.Shl, 4, R.T, 9); a.AluRR(X64Alu.Or, 4, R.D, R.T);   // C1 = the sign
            a.MovRM(4, R.T, L.F(L.Empty)); a.BtRR(4, R.T, R.P0); a.Jcc(X64Cc.AE, notEmpty, true);
            a.AluRI(X64Alu.Or, 4, R.D, 0x4100); a.Jmp(store);
            a.Bind(notEmpty);
            a.AluRI(X64Alu.And, 4, R.Se, 0x7fff); a.MovRM(8, R.M, L.A(L.Fm, R.P0, 8));
            a.AluRI(X64Alu.Cmp, 4, R.Se, 0x7fff); a.Jcc(X64Cc.E, infnan, true);
            a.TestRR(4, R.Se, R.Se); a.Jcc(X64Cc.E, zeroden, true);
            a.TestRR(8, R.M, R.M); a.Jcc(X64Cc.NS, store, true);                              // an unnormal: unsupported (000)
            a.AluRI(X64Alu.Or, 4, R.D, 0x400); a.Jmp(store, true);
            a.Bind(infnan); a.AluRI(X64Alu.Or, 4, R.D, 0x100); a.ShiftRI(X64Sh.Shl, 8, R.M, 1); a.Jcc(X64Cc.NE, store, true); a.AluRI(X64Alu.Or, 4, R.D, 0x400); a.Jmp(store, true);
            a.Bind(zeroden); a.AluRI(X64Alu.Or, 4, R.D, 0x4000); a.TestRR(8, R.M, R.M); a.Jcc(X64Cc.E, store, true); a.AluRI(X64Alu.Or, 4, R.D, 0x400);
            a.Bind(store); a.MovMR(4, L.F(L.Fsw), R.D);
        }

        // ================= loads =================

        /// <summary>FLD m32real / m64real / m80 and FILD m16 / m32 / m64, the operand at the host address <paramref name="src"/>.
        /// Slow only on a stack overflow. Clobbers RCX.</summary>
        public void FldMem(X64FpuMem kind, in X64M src, int slow)
        {
            switch (kind)
            {
                case X64FpuMem.M32Real: case X64FpuMem.M64Real:
                    LoadOperand(kind, src, R.X0);
                    PushCheck(slow);
                    MovqRX(R.D, R.X0); DoubleToExt(R.D, R.M, R.Se, R.T);
                    PushCommit(R.X0, 0);
                    break;
                case X64FpuMem.M80:
                    a.MovRM(8, R.M, src); a.MovzxRM(4, R.Se, 2, Off(src, 8));
                    PushCheck(slow); PushCommit(0, -1);
                    break;
                default:
                    if (kind == X64FpuMem.M16Int) a.MovsxRM(8, R.D, 2, src); else if (kind == X64FpuMem.M32Int) a.MovsxdRM(R.D, src); else a.MovRM(8, R.D, src);
                    PushCheck(slow);
                    LongToExt(R.D, R.M, R.Se, R.T);
                    PushCommit(0, -1);
                    break;
            }
        }

        /// <summary>FLD ST(i) (D9 C0+i): the 80-bit value copied. Slow on an empty source or a stack overflow.</summary>
        public void FldSt(int i, int slow)
        {
            Phys(i, R.P1);
            a.MovRM(4, R.T, L.F(L.Empty)); a.BtRR(4, R.T, R.P1); a.Jcc(X64Cc.B, slow);
            PushCheck(slow);
            a.MovRM(8, R.M, L.A(L.Fm, R.P1, 8)); a.MovzxRM(4, R.Se, 2, L.A(L.Fe, R.P1, 2));
            PushCommit(0, -1);
        }

        /// <summary>FLD1 / FLDL2T / FLDL2E / FLDPI / FLDLG2 / FLDLN2 / FLDZ (D9 E8+k, k = 0..6): the core's FConst pair.</summary>
        public void FldConst(ulong m, ushort se, int slow)
        {
            PushCheck(slow);
            a.MovRI(8, R.M, unchecked((long)m)); a.MovRI(4, R.Se, se);
            PushCommit(0, -1);
        }

        // ================= stores =================

        /// <summary>FST / FSTP m32real / m64real (through St(), as FStVal32 / FStVal64) and FSTP m80, to the host address <paramref name="dst"/>.
        /// Slow on an empty ST(0), and when ExtToDouble is not native for the value.</summary>
        public void FstMem(X64FpuMem kind, in X64M dst, bool pop, int slow)
        {
            X64R p0 = R.P0;
            a.MovRM(4, p0, L.F(L.Top));
            a.MovRM(4, R.T, L.F(L.Empty)); a.BtRR(4, R.T, p0); a.Jcc(X64Cc.B, slow);
            if (kind == X64FpuMem.M80)
            {
                a.MovRM(8, R.M, L.A(L.Fm, p0, 8)); a.MovzxRM(4, R.Se, 2, L.A(L.Fe, p0, 2));
                a.MovMR(8, dst, R.M); a.MovMR(2, Off(dst, 8), R.Se);
            }
            else
            {
                LoadSt(p0, R.X0, slow);
                if (kind == X64FpuMem.M32Real) { a.SseRR(0xF2, 0x5A, R.X1, R.X0); a.SseRM(0x66, 0x7E, R.X1, dst); }
                else if (kind == X64FpuMem.M64Real) MovsdMX(dst, R.X0);
                else throw new ArgumentException("x64 fpu: store kind " + kind);
            }
            if (pop) Pop(p0);
        }

        /// <summary>FIST / FISTP m16 / m32 and FISTP m64 to the host address <paramref name="dst"/>: exact, the control word's rounding
        /// mode; an invalid value with IE masked stores the integer indefinite and sets IE (as FIntVal). Slow on an empty ST(0) and on an
        /// unmasked invalid. Clobbers RCX.</summary>
        public void FistMem(int bits, in X64M dst, bool pop, int slow)
        {
            X64M d = dst;
            X64R p0 = R.P0;
            int invalid = a.NewLabel(), store = a.NewLabel();
            a.MovRM(4, p0, L.F(L.Top));
            a.MovRM(4, R.T, L.F(L.Empty)); a.BtRR(4, R.T, p0); a.Jcc(X64Cc.B, slow);
            a.MovRM(8, R.M, L.A(L.Fm, p0, 8)); a.MovzxRM(4, R.Se, 2, L.A(L.Fe, p0, 2));
            ExtToLong(R.M, R.Se, bits, R.D, R.P1, R.T, invalid);
            a.Bind(store);
            a.MovMR(bits / 8, d, R.D);
            if (pop) Pop(p0);
            _tail.Add(() =>
            {
                a.Bind(invalid);
                a.TestMI(4, L.F(L.Fcw), 1); a.Jcc(X64Cc.E, slow);
                if (TestMutant != 8) a.AluMI(X64Alu.Or, 4, L.F(L.Fsw), 1);
                a.MovRI(8, R.D, bits == 64 ? long.MinValue : bits == 32 ? int.MinValue : unchecked((short)0x8000));
                a.Jmp(store);
            });
        }

        /// <summary>FST / FSTP ST(i) (DD D0+i, DD D8+i; the D9 D8+i / DF D0+i / DF D8+i aliases are the popping form): the 80-bit value copied.</summary>
        public void FstSt(int i, bool pop, int slow)
        {
            X64R p0 = R.P0;
            a.MovRM(4, p0, L.F(L.Top));
            a.MovRM(4, R.T, L.F(L.Empty)); a.BtRR(4, R.T, p0); a.Jcc(X64Cc.B, slow);
            a.MovRM(8, R.M, L.A(L.Fm, p0, 8)); a.MovzxRM(4, R.Se, 2, L.A(L.Fe, p0, 2));
            X64R pi = p0;
            if ((i & 7) != 0) { PhysFrom(p0, i, R.P1); pi = R.P1; }
            StoreSt(pi, 0, -1, true);
            if (pop) Pop(p0);
        }

        // ================= the rest =================

        /// <summary>FXCH ST(i) (D9 C8+i; DD C8+i and DF C8+i are aliases). <paramref name="swapCache"/>: also swap the two St() cache
        /// entries (the core does not: its next St() of either register misses and converts; swapped, both hit; the guest sees the same).</summary>
        public void Fxch(int i, bool swapCache, int slow)
        {
            X64R p0 = R.P0, pi = R.P1;
            a.MovRM(4, p0, L.F(L.Top));
            a.MovRM(4, R.T, L.F(L.Empty)); a.BtRR(4, R.T, p0); a.Jcc(X64Cc.B, slow);
            if ((i & 7) != 0)
            {
                PhysFrom(p0, i, pi); a.BtRR(4, R.T, pi); a.Jcc(X64Cc.B, slow);
                Swap(8, L.Fm, 8); Swap(2, L.Fe, 2);
                if (swapCache) { Swap(8, L.Fd, 8); Swap(8, L.FdM, 8); Swap(2, L.FdE, 2); }
            }
            a.AluMI(X64Alu.And, 4, L.F(L.Fsw), ~0x200);
            void Swap(int size, int arr, int scale)
            {
                if (size == 8) { a.MovRM(8, R.M, L.A(arr, p0, scale)); a.MovRM(8, R.D, L.A(arr, pi, scale)); }
                else { a.MovzxRM(4, R.M, 2, L.A(arr, p0, scale)); a.MovzxRM(4, R.D, 2, L.A(arr, pi, scale)); }
                a.MovMR(size, L.A(arr, p0, scale), R.D); a.MovMR(size, L.A(arr, pi, scale), R.M);
            }
        }

        /// <summary>FCHS (D9 E0) / FABS (D9 E1). <paramref name="keepCache"/>: give the St() cache entry the same sign change, so that it
        /// still hits (valid whether or not it was this register's: ExtToDouble is symmetric in the sign).</summary>
        public void FchsFabs(bool abs, bool keepCache, int slow)
        {
            X64R p0 = R.P0;
            a.MovRM(4, p0, L.F(L.Top));
            a.MovRM(4, R.T, L.F(L.Empty)); a.BtRR(4, R.T, p0); a.Jcc(X64Cc.B, slow);
            if (abs) a.AluMI(X64Alu.And, 2, L.A(L.Fe, p0, 2), 0x7fff); else a.AluMI(X64Alu.Xor, 2, L.A(L.Fe, p0, 2), 0x8000);
            if (keepCache)
            {
                if (abs) { a.AluMI(X64Alu.And, 2, L.A(L.FdE, p0, 2), 0x7fff); a.AluMI(X64Alu.And, 1, L.A(L.Fd + 7, p0, 8), 0x7f); }
                else { a.AluMI(X64Alu.Xor, 2, L.A(L.FdE, p0, 2), 0x8000); a.AluMI(X64Alu.Xor, 1, L.A(L.Fd + 7, p0, 8), 0x80); }
            }
            a.AluMI(X64Alu.And, 4, L.F(L.Fsw), ~0x200);
        }

        /// <summary>FNSTSW AX / m16: the status word with TOP, zero-extended, in <paramref name="dst"/> (the caller writes AX or memory).
        /// A no-wait form: Guard(slow, waiting: false).</summary>
        public void Fnstsw(X64R dst)
        {
            a.MovRM(4, dst, L.F(L.Fsw)); a.AluRI(X64Alu.And, 4, dst, ~0x3800);
            a.MovRM(4, R.T, L.F(L.Top)); a.ShiftRI(X64Sh.Shl, 4, R.T, 11); a.AluRR(X64Alu.Or, 4, dst, R.T);
        }
        /// <summary>FNSTCW m16: the control word in <paramref name="dst"/>. No-wait.</summary>
        public void Fnstcw(X64R dst) => a.MovRM(4, dst, L.F(L.Fcw));
        /// <summary>FLDCW m16, the word zero-extended in <paramref name="src"/> (kept). Slow when the new masks would leave an exception
        /// pending (FRecheck would set ES / B and may call Ferr).</summary>
        public void Fldcw(X64R src, int slow)
        {
            a.MovRR(4, R.T, src); a.AluRI(X64Alu.Or, 4, R.T, 0x40);
            a.MovRR(4, R.D, R.T); a.NotR(4, R.D); a.AluRM(X64Alu.And, 4, R.D, L.F(L.Fsw)); a.TestRI(4, R.D, 0x3f); a.Jcc(X64Cc.NE, slow);
            a.MovMR(4, L.F(L.Fcw), R.T);
            a.AluMI(X64Alu.And, 4, L.F(L.Fsw), ~0x8080);
        }
        /// <summary>FNCLEX (DB E2). No-wait.</summary>
        public void Fnclex() => a.AluMI(X64Alu.And, 4, L.F(L.Fsw), ~0x80ff);
        /// <summary>FFREE ST(i) (DD C0+i) / FFREEP ST(i) (DF C0+i).</summary>
        public void Ffree(int i, bool pop)
        {
            a.MovRM(4, R.P0, L.F(L.Top));
            X64R pi = R.P0;
            if ((i & 7) != 0) { PhysFrom(R.P0, i, R.P1); pi = R.P1; }
            a.MovRM(4, R.T, L.F(L.Empty)); Bts(4, R.T, pi); a.MovMR(4, L.F(L.Empty), R.T);
            if (pop) Pop(R.P0);
        }
        /// <summary>FINCSTP (D9 F7) / FDECSTP (D9 F6).</summary>
        public void FincDecStp(bool inc)
        {
            a.MovRM(4, R.T, L.F(L.Top)); a.AluRI(X64Alu.Add, 4, R.T, inc ? 1 : 7); a.AluRI(X64Alu.And, 4, R.T, 7); a.MovMR(4, L.F(L.Top), R.T);
            a.AluMI(X64Alu.And, 4, L.F(L.Fsw), ~0x200);
        }

        /// <summary>FSQRT (D9 FA): sqrtsd of St(0). Slow on an empty ST(0), a negative operand (the core's IE), a NaN or +infinity. Clobbers RCX.</summary>
        public void Fsqrt(int slow)
        {
            X64R p0 = R.P0;
            a.MovRM(4, p0, L.F(L.Top));
            a.MovRM(4, R.T, L.F(L.Empty)); a.BtRR(4, R.T, p0); a.Jcc(X64Cc.B, slow);
            LoadSt(p0, R.X0, slow);
            a.SseRR(0x66, 0x57, R.X1, R.X1); Ucomisd(R.X0, R.X1); a.Jcc(X64Cc.B, slow);      // x < 0, or a NaN (-0.0 is not below: sqrt gives -0.0, as Math.Sqrt)
            a.SseRR(0xF2, 0x51, R.X1, R.X0);
            MovqRX(R.D, R.X1);
            DoubleToExt(R.D, R.M, R.Se, R.T, slow);
            a.AluMI(X64Alu.And, 4, L.F(L.Fsw), ~0x400);                                       // FTranscend clears C2
            StoreSt(p0, R.X1, 1, false);
        }

        /// <summary>FRNDINT (D9 FC): the exact integer with the control word's rounding mode, the sign of a zero result kept. Slow on an
        /// empty ST(0) and on NaN / infinity / 2^63 and up (the core's RoundRc path). Clobbers RCX.</summary>
        public void Frndint(int slow)
        {
            X64R p0 = R.P0;
            int nz = a.NewLabel();
            a.MovRM(4, p0, L.F(L.Top));
            a.MovRM(4, R.T, L.F(L.Empty)); a.BtRR(4, R.T, p0); a.Jcc(X64Cc.B, slow);
            a.MovRM(8, R.M, L.A(L.Fm, p0, 8)); a.MovzxRM(4, R.Se, 2, L.A(L.Fe, p0, 2));
            ExtToLong(R.M, R.Se, 64, R.D, R.P1, R.T, slow);
            a.AluRI(X64Alu.And, 4, R.Se, 0x8000);                                             // the sign, for a zero result
            LongToExt(R.D, R.M, R.P1, R.T);
            a.TestRR(8, R.D, R.D); a.CmovRR(4, X64Cc.NE, R.Se, R.P1);
            a.AluMI(X64Alu.And, 4, L.F(L.Fsw), ~0x400);
            StoreSt(p0, 0, -1, false);
        }
    }
}

namespace X64Rt.Recipes
{
    using NesEmulator.X86;

    /// <summary>x64rt fpu [n=&lt;vectors per family&gt;] [threads=&lt;n&gt;] [seed=&lt;n&gt;] [only=&lt;family or form part&gt;] [edges=0] [mx=1] [twin=&lt;n&gt;] [nan=1] [md=&lt;file&gt;]
    /// Exit code = the number of differences (capped at 100).</summary>
    internal static unsafe class FpuRecipeTests
    {
        // ---------------- the test block ----------------
        private const int CtxSize = 2048;
        private const int In0 = 0x500, In1 = 0x508, Out0 = 0x510, Out1 = 0x518, Exit = 0x520, MxSave = 0x524, MxIn = 0x528, MxOut = 0x52C, XSave = 0x540, SegCs = 0x580, SegDs = 0x584, EaIn = 0x588;
        private const ulong Sentinel = 0xA5A5A5A5A5A5A5A5UL;

        private static X64FpuLayout MakeLayout(X64R b, int shift) => new()
        {
            Base = b, Fm = shift, Fe = shift + 64, Fd = shift + 80, FdM = shift + 144, FdE = shift + 208, Empty = shift + 224, Top = shift + 228, TagValid = shift + 232,
            Fcw = shift + 236, Fsw = shift + 240, Fip = shift + 244, Fcs = shift + 248, Fdp = shift + 252, Fds = shift + 256, Fop = shift + 260, Cr0 = shift + 264,
        };
        private const int StateBytes = 268;   // Fm .. Cr0 of a layout

        private sealed class Variant
        {
            public string Name = ""; public X64FpuLayout L = null!; public X64FpuRegs R; public int Shift;
        }
        private static readonly Variant[] Variants =
        {
            new() { Name = "v0 rbx / r8 r9 r10 r11 rdx rax / xmm0-2 (LAHF compares)", Shift = 0, L = MakeLayout(X64R.RBX, 0), R = new X64FpuRegs(X64R.R8, X64R.R9, X64R.R10, X64R.R11, X64R.RDX, X64R.RAX, 0, 1, 2) },
            new() { Name = "v1 r13 / rsi rdi rbp r14 r15 r12 / xmm9 12 14, disp32", Shift = 0x300, L = MakeLayout(X64R.R13, 0x300), R = new X64FpuRegs(X64R.RSI, X64R.RDI, X64R.RBP, X64R.R14, X64R.R15, X64R.R12, 9, 12, 14) },
            new() { Name = "v2 rdi / rax rdx r9 r8 r11 r10 / xmm5 3 4", Shift = 0, L = MakeLayout(X64R.RDI, 0), R = new X64FpuRegs(X64R.RAX, X64R.RDX, X64R.R9, X64R.R8, X64R.R11, X64R.R10, 5, 3, 4) },
        };

        private sealed class Env
        {
            public X64Asm A = null!; public X64FpuRecipes F = null!; public X64FpuLayout L = null!; public X64FpuRegs R; public int Slow;
            public X64M In0M => new(L.Base, In0); public X64M In1M => new(L.Base, In1); public X64M Out0M => new(L.Base, Out0); public X64M Out1M => new(L.Base, Out1);
            public X64M At(int off) => new(L.Base, off);
        }

        // ---------------- executable memory ----------------
        [DllImport("kernel32.dll", SetLastError = true)] private static extern nint VirtualAlloc(nint addr, nuint size, uint type, uint protect);
        private static byte* _code; private static int _codeUsed; private const int CodeSize = 64 << 20;
        private static nint Install(X64Asm a)
        {
            if (_code == null)
            {
                _code = (byte*)VirtualAlloc(0, CodeSize, 0x3000, 0x40);   // MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE (a test tool; the product uses X64Arena)
                if (_code == null) throw new InvalidOperationException("x64rt fpu: VirtualAlloc(RWX) failed, error " + Marshal.GetLastWin32Error());
            }
            int at = (_codeUsed + 15) & ~15;
            if (at + a.Length > CodeSize) throw new InvalidOperationException("x64rt fpu: out of code space");
            a.Relocate((nint)(_code + at));
            a.Span.CopyTo(new Span<byte>(_code + at, a.Length));
            _codeUsed = at + a.Length;
            return (nint)(_code + at);
        }

        /// <summary>One test function: void f(ctx in rcx). Exit code 0 = the recipe ran to its end, 1 = it left through `slow`.</summary>
        private static nint Build(Variant v, Action<Env> body, bool mx = false)
        {
            var a = new X64Asm();
            X64R[] saved = { X64R.RBX, X64R.RBP, X64R.RSI, X64R.RDI, X64R.R12, X64R.R13, X64R.R14, X64R.R15 };
            foreach (var r in saved) a.Push(r);
            if (v.L.Base != X64R.RCX) a.MovRR(8, v.L.Base, X64R.RCX);
            int[] xs = { v.R.X0, v.R.X1, v.R.X2 };
            for (int k = 0; k < 3; k++) if (xs[k] >= 6) a.SseRM(0, 0x11, xs[k], new X64M(v.L.Base, XSave + 16 * k));
            if (mx) { a.Stmxcsr(new X64M(v.L.Base, MxSave)); a.Ldmxcsr(new X64M(v.L.Base, MxIn)); }
            var e = new Env { A = a, L = v.L, R = v.R, Slow = a.NewLabel() };
            e.F = new X64FpuRecipes(a, v.L, v.R);
            int epi = a.NewLabel();
            body(e);
            a.MovMI(4, new X64M(v.L.Base, Exit), 0); a.Jmp(epi);
            a.Bind(e.Slow); a.MovMI(4, new X64M(v.L.Base, Exit), 1); a.Jmp(epi);
            e.F.Flush();
            a.Bind(epi);
            if (mx) { a.Stmxcsr(new X64M(v.L.Base, MxOut)); a.Ldmxcsr(new X64M(v.L.Base, MxSave)); }
            for (int k = 0; k < 3; k++) if (xs[k] >= 6) a.SseRM(0, 0x10, xs[k], new X64M(v.L.Base, XSave + 16 * k));
            for (int k = saved.Length - 1; k >= 0; k--) a.Pop(saved[k]);
            a.Ret();
            return Install(a);
        }

        /// <summary>Instructions and bytes of a recipe alone (variant 0's registers, out-of-line parts included).</summary>
        private static (int Inline, int Instr, int Bytes) Measure(Action<Env> body)
        {
            var v = Variants[0];
            var a = new X64Asm();
            var e = new Env { A = a, L = v.L, R = v.R, Slow = a.NewLabel() };
            e.F = new X64FpuRecipes(a, v.L, v.R);
            body(e);
            int n0 = a.Length;                 // the straight-line part: what runs when nothing is unusual (plus its not-taken branches)
            e.F.Flush();
            int n = a.Length;
            a.Bind(e.Slow);
            a.Relocate(0);
            return (CountInstr(a.Span.Slice(0, n0)), CountInstr(a.Span.Slice(0, n)), n);
        }

        /// <summary>A length decoder for exactly the instructions X64Asm emits here (throws on anything else).</summary>
        private static int CountInstr(ReadOnlySpan<byte> b)
        {
            int i = 0, count = 0;
            while (i < b.Length)
            {
                bool p66 = false, rexW = false;
                while (b[i] == 0x66 || b[i] == 0xF2 || b[i] == 0xF3) { if (b[i] == 0x66) p66 = true; i++; }
                if ((b[i] & 0xF0) == 0x40) { rexW = (b[i] & 8) != 0; i++; }
                int op = b[i++]; bool modrm; int imm = 0;
                if (op == 0x0F)
                {
                    int op2 = b[i++];
                    if (op2 >= 0x80 && op2 <= 0x8F) { modrm = false; imm = 4; }
                    else if (op2 == 0x0B || op2 >= 0xC8 && op2 <= 0xCF) modrm = false;
                    else { modrm = true; if (op2 == 0xBA) imm = 1; }
                }
                else if (op < 0x40 && (op & 7) < 4 || op == 0x63 || op >= 0x84 && op <= 0x8B || op == 0x8D || op >= 0xD0 && op <= 0xD3 || op == 0xFE || op == 0xFF) modrm = true;
                else if (op == 0x80 || op == 0x83 || op == 0xC0 || op == 0xC1 || op == 0xC6 || op == 0x6B) { modrm = true; imm = 1; }
                else if (op == 0x81 || op == 0xC7 || op == 0x69) { modrm = true; imm = p66 ? 2 : 4; }
                else if (op == 0xF6) { modrm = true; if ((b[i] >> 3 & 7) < 2) imm = 1; }
                else if (op == 0xF7) { modrm = true; if ((b[i] >> 3 & 7) < 2) imm = p66 ? 2 : 4; }
                else if (op >= 0x70 && op <= 0x7F || op == 0xEB) { modrm = false; imm = 1; }
                else if (op == 0xE8 || op == 0xE9) { modrm = false; imm = 4; }
                else if (op >= 0xB0 && op <= 0xB7) { modrm = false; imm = 1; }
                else if (op >= 0xB8 && op <= 0xBF) { modrm = false; imm = rexW ? 8 : p66 ? 2 : 4; }
                else if (op >= 0x50 && op <= 0x5F || op == 0x90 || op == 0x99 || op >= 0x9C && op <= 0x9F || op == 0xC3 || op == 0xCC || op == 0xF5 || op == 0xF8 || op == 0xF9) modrm = false;
                else throw new InvalidOperationException($"x64rt fpu: the length decoder does not know opcode {op:X2} at {i - 1}");
                if (modrm)
                {
                    int mr = b[i++], mod = mr >> 6, rm = mr & 7;
                    if (mod != 3)
                    {
                        if (rm == 4) { int sib = b[i++]; if (mod == 0 && (sib & 7) == 5) i += 4; }
                        else if (mod == 0 && rm == 5) i += 4;
                        if (mod == 1) i += 1; else if (mod == 2) i += 4;
                    }
                }
                i += imm; count++;
            }
            if (i != b.Length) throw new InvalidOperationException("x64rt fpu: the length decoder ran past the end");
            return count;
        }

        // ---------------- the reference: the core's FPU model ----------------
        private delegate void DToExt(double d, out ulong m, out ushort se);
        private delegate void LToExt(long v, out ulong m, out ushort se);
        private delegate bool XToLong(ulong m, ushort se, int rc, int bits, out long result);
        private delegate bool StV32(out uint bits);
        private delegate bool StV64(out ulong q);
        private delegate bool IntV(int bits, out long v);

        private abstract class Ref
        {
            public ulong[] Fm = new ulong[8]; public ushort[] Fe = new ushort[8];
            public double[] Fd = new double[8]; public ulong[] FdM = new ulong[8]; public ushort[] FdE = new ushort[8];
            public abstract int Empty { get; set; }
            public abstract int Top { get; set; }
            public abstract int TagValid { get; set; }
            public abstract uint Fcw { get; set; }
            public abstract uint Fsw { get; set; }
            public abstract uint Cr0 { get; set; }
            public abstract void FxArith(int reg, double b);
            public abstract void FPush(double v);
            public abstract void FPushRaw(ulong m, ushort se);
            public abstract bool FStVal32(out uint bits);
            public abstract bool FStVal64(out ulong q);
            public abstract bool FIntVal(int bits, out long v);
            public abstract void FPop();
            public abstract bool FUnder(int i);
            public abstract int FpuReg(int esc, int reg, int i);
            public abstract void FRecheck();
            public abstract void DoubleToExt(double d, out ulong m, out ushort se);
            public abstract double ExtToDouble(ulong m, ushort se);
            public abstract void LongToExt(long v, out ulong m, out ushort se);
            public abstract bool ExtToLong(ulong m, ushort se, int rc, int bits, out long result);
            public uint Status => (Fsw & ~0x3800u) | ((uint)Top << 11);
            public int Phys(int i) => (Top + i) & 7;
            public bool StEmpty(int i) => ((Empty >> Phys(i)) & 1) != 0;
        }

        /// <summary>The twin: I386.Fpu.cs's model, copied line for line (the names are the core's). Checked against the real one with "- dll".</summary>
        private sealed class Twin : Ref
        {
            private int _fempty = 0xff, _ftop, _ftagValid; private uint _fcw = 0x37f, _fsw, _cr0;
            private ulong[] _fm => Fm; private ushort[] _fe => Fe; private double[] _fd => Fd; private ulong[] _fdM => FdM; private ushort[] _fdE => FdE;
            public override int Empty { get => _fempty; set => _fempty = value; }
            public override int Top { get => _ftop; set => _ftop = value; }
            public override int TagValid { get => _ftagValid; set => _ftagValid = value; }
            public override uint Fcw { get => _fcw; set => _fcw = value; }
            public override uint Fsw { get => _fsw; set => _fsw = value; }
            public override uint Cr0 { get => _cr0; set => _cr0 = value; }
            private const uint FSW_IE = 1, FSW_ZE = 4, FSW_OE = 8, FSW_PE = 0x20, FSW_SF = 0x40, FSW_ES = 0x80, FSW_C0 = 0x100, FSW_C1 = 0x200, FSW_C2 = 0x400, FSW_C3 = 0x4000, FSW_B = 0x8000, FSW_CC = FSW_C0 | FSW_C1 | FSW_C2 | FSW_C3;
            private const ulong IndefM = 0xc000000000000000; private const ushort IndefE = 0xffff;
            private const int OK = 1;

            public static void SDoubleToExt(double d, out ulong m, out ushort se)
            {
                ulong bits = (ulong)BitConverter.DoubleToInt64Bits(d);
                ushort sign = (ushort)((bits >> 48) & 0x8000);
                int exp = (int)((bits >> 52) & 0x7ff);
                ulong frac = bits & 0xfffffffffffffUL;
                if (exp == 0x7ff) { se = (ushort)(sign | 0x7fff); m = frac == 0 ? 0x8000000000000000UL : 0xc000000000000000UL | (frac << 11); return; }
                if (exp == 0)
                {
                    if (frac == 0) { se = sign; m = 0; return; }
                    int lz = BitOperations.LeadingZeroCount(frac << 11);
                    m = (frac << 11) << lz;
                    se = (ushort)(sign | (1 - 1023 + 16383 - lz));
                    return;
                }
                m = 0x8000000000000000UL | (frac << 11);
                se = (ushort)(sign | (exp - 1023 + 16383));
            }
            public static double SExtToDouble(ulong m, ushort se)
            {
                bool neg = (se & 0x8000) != 0;
                int e = se & 0x7fff;
                if (e == 0x7fff)
                {
                    if ((m << 1) == 0) return neg ? double.NegativeInfinity : double.PositiveInfinity;
                    ulong nan = 0x7ff8000000000000UL | ((m >> 11) & 0xfffffffffffffUL) | (neg ? 0x8000000000000000UL : 0);
                    return BitConverter.Int64BitsToDouble((long)nan);
                }
                if (m == 0) return neg ? -0.0 : 0.0;
                if (e == 0) e = 1;
                int lz = BitOperations.LeadingZeroCount(m);
                m <<= lz; e -= lz;
                double v = Math.ScaleB((double)m, e - 16383 - 63);
                return neg ? -v : v;
            }
            public static void SLongToExt(long v, out ulong m, out ushort se)
            {
                if (v == 0) { m = 0; se = 0; return; }
                ushort sign = (ushort)(v < 0 ? 0x8000 : 0);
                ulong a = v < 0 ? (ulong)(-(v + 1)) + 1 : (ulong)v;
                int lz = BitOperations.LeadingZeroCount(a);
                m = a << lz;
                se = (ushort)(sign | (16383 + 63 - lz));
            }
            public static bool SExtToLong(ulong m, ushort se, int rc, int bits, out long result)
            {
                result = 0;
                bool neg = (se & 0x8000) != 0;
                int e = se & 0x7fff;
                if (e == 0x7fff) return false;
                if (m == 0) return true;
                int shift = 16383 + 63 - e;
                ulong ip; bool fracNz, gtHalf, eqHalf;
                if (shift <= 0)
                {
                    if (shift < 0) return false;
                    ip = m; fracNz = gtHalf = eqHalf = false;
                }
                else if (shift < 64)
                {
                    ip = m >> shift;
                    ulong fr = m << (64 - shift);
                    fracNz = fr != 0; gtHalf = fr > 0x8000000000000000UL; eqHalf = fr == 0x8000000000000000UL;
                }
                else if (shift == 64) { ip = 0; fracNz = true; gtHalf = m > 0x8000000000000000UL; eqHalf = m == 0x8000000000000000UL; }
                else { ip = 0; fracNz = true; gtHalf = false; eqHalf = false; }
                bool up = rc switch
                {
                    0 => gtHalf || (eqHalf && (ip & 1) != 0),
                    1 => neg && fracNz,
                    2 => !neg && fracNz,
                    _ => false,
                };
                if (up) { ip++; if (ip == 0) return false; }
                ulong lim = 1UL << (bits - 1);
                if (neg) { if (ip > lim) return false; result = ip == 0 ? 0 : -(long)(ip - 1) - 1; }
                else { if (ip >= lim) return false; result = (long)ip; }
                return true;
            }
            public override void DoubleToExt(double d, out ulong m, out ushort se) => SDoubleToExt(d, out m, out se);
            public override double ExtToDouble(ulong m, ushort se) => SExtToDouble(m, se);
            public override void LongToExt(long v, out ulong m, out ushort se) => SLongToExt(v, out m, out se);
            public override bool ExtToLong(ulong m, ushort se, int rc, int bits, out long result) => SExtToLong(m, se, rc, bits, out result);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private double St(int i)
            {
                int p = Phys(i);
                ulong m = _fm[p]; ushort se = _fe[p];
                if (m == _fdM[p] && se == _fdE[p]) return _fd[p];
                double d = SExtToDouble(m, se);
                _fd[p] = d; _fdM[p] = m; _fdE[p] = se;
                return d;
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private void SetSt(int i, double v)
            {
                int p = Phys(i);
                SDoubleToExt(v, out ulong m, out ushort se);
                _fm[p] = m; _fe[p] = se; _fempty &= ~(1 << p); _ftagValid &= ~(1 << p);
                if (!double.IsNaN(v)) { _fd[p] = v; _fdM[p] = m; _fdE[p] = se; }
            }
            private void SetStRaw(int i, ulong m, ushort se) { int p = Phys(i); _fm[p] = m; _fe[p] = se; _fempty &= ~(1 << p); _ftagValid &= ~(1 << p); }
            public override void FPop() { _fempty |= 1 << Phys(0); _ftop = (_ftop + 1) & 7; }
            private bool FRaise(uint bits)
            {
                _fsw |= bits;
                uint unmasked = bits & ~_fcw & 0x3f;
                if (unmasked == 0) return true;
                if ((_fsw & FSW_ES) == 0) _fsw |= FSW_ES | FSW_B;   // (and Ferr when CR0.NE is clear: a side effect outside the FPU state; such a case must be slow)
                return false;
            }
            public override void FPushRaw(ulong m, ushort se)
            {
                int p = (_ftop - 1) & 7;
                if (((_fempty >> p) & 1) == 0)
                {
                    _fsw |= FSW_C1;
                    if (!FRaise(FSW_IE | FSW_SF)) return;
                    m = IndefM; se = IndefE;
                }
                else _fsw &= ~FSW_C1;
                _ftop = p; _fm[p] = m; _fe[p] = se; _fempty &= ~(1 << p); _ftagValid &= ~(1 << p);
            }
            public override void FPush(double v)
            {
                SDoubleToExt(v, out ulong m, out ushort se); FPushRaw(m, se);
                if (!double.IsNaN(v)) { int p = _ftop; _fd[p] = v; _fdM[p] = m; _fdE[p] = se; }
            }
            public override bool FUnder(int i)
            {
                if (!StEmpty(i)) return false;
                _fsw &= ~FSW_C1;
                FRaise(FSW_IE | FSW_SF);
                return true;
            }
            private bool FUnder2(int i, int j) { bool a = StEmpty(i), b = StEmpty(j); if (!a && !b) return false; _fsw &= ~FSW_C1; FRaise(FSW_IE | FSW_SF); return true; }
            private bool IeMasked => (_fcw & 1) != 0;
            private void SetIndef(int i) { if (IeMasked) SetStRaw(i, IndefM, IndefE); }
            private static readonly double Indef = BitConverter.Int64BitsToDouble(unchecked((long)0xfff8000000000000UL));
            private bool FArith(int op, double a, double b, out double r)
            {
                r = op switch { 0 => a + b, 1 => a * b, 4 => a - b, 5 => b - a, 6 => a / b, _ => b / a };
                bool nanIn = double.IsNaN(a) || double.IsNaN(b);
                if (double.IsNaN(r) && !nanIn) { r = Indef; return FRaise(FSW_IE); }
                if (op >= 6)
                {
                    double num = op == 6 ? a : b, den = op == 6 ? b : a;
                    if (den == 0 && !nanIn && num != 0 && !double.IsInfinity(num)) return FRaise(FSW_ZE);
                }
                if (double.IsInfinity(r) && !double.IsInfinity(a) && !double.IsInfinity(b) && !nanIn) return FRaise(FSW_OE | FSW_PE);
                return true;
            }
            private void FCompare(double a, double b, bool unordered)
            {
                _fsw &= ~(FSW_C0 | FSW_C2 | FSW_C3 | FSW_C1);
                if (double.IsNaN(a) || double.IsNaN(b)) { _fsw |= FSW_C0 | FSW_C2 | FSW_C3; if (!unordered) FRaise(FSW_IE); }
                else if (a < b) _fsw |= FSW_C0;
                else if (a == b) _fsw |= FSW_C3;
            }
            private void FCompareEmpty() { _fsw |= FSW_C0 | FSW_C2 | FSW_C3; }
            public override bool FStVal32(out uint bits)
            {
                if (FUnder(0)) { bits = 0; if (!IeMasked) return false; bits = 0xffc00000u; }
                else bits = (uint)BitConverter.SingleToInt32Bits((float)St(0));
                return true;
            }
            public override bool FStVal64(out ulong q)
            {
                if (FUnder(0)) { q = 0; if (!IeMasked) return false; q = 0xfff8000000000000UL; }
                else q = (ulong)BitConverter.DoubleToInt64Bits(St(0));
                return true;
            }
            private int Rc => (int)((_fcw >> 10) & 3);
            public override bool FIntVal(int bits, out long v)
            {
                v = 0;
                if (!FUnder(0)) { int p = Phys(0); if (SExtToLong(_fm[p], _fe[p], Rc, bits, out v)) return true; }
                if (!FRaise(FSW_IE)) return false;
                v = bits == 16 ? unchecked((short)0x8000) : bits == 32 ? int.MinValue : long.MinValue;
                return true;
            }
            public override void FxArith(int reg, double b)
            {
                if (reg == 2 || reg == 3)
                {
                    if (FUnder(0)) FCompareEmpty(); else FCompare(St(0), b, false);
                    if (reg == 3) FPop();
                    return;
                }
                if (FUnder(0)) { SetIndef(0); return; }
                if (FArith(reg, St(0), b, out double r)) SetSt(0, r);
            }
            public override void FRecheck()
            {
                bool pend = (_fsw & ~_fcw & 0x3f) != 0;
                if (pend) { if ((_fsw & FSW_ES) == 0) _fsw |= FSW_ES | FSW_B; }
                else _fsw &= ~(FSW_ES | FSW_B);
            }
            private static readonly (ulong m, ushort e)[] FConst = FpuRecipeTests.FConst;
            public override int FpuReg(int esc, int reg, int i)
            {
                switch (esc)
                {
                    case 0: case 4: case 6:
                    {
                        if (reg == 2 || reg == 3)
                        {
                            if (esc == 6 && reg == 3 && i != 1) throw new NotSupportedException();
                            if (FUnder2(0, i)) FCompareEmpty(); else FCompare(St(0), St(i), false);
                            if (reg == 3 || esc == 6) FPop();
                            if (esc == 6 && reg == 3) FPop();
                            return OK;
                        }
                        int dst = esc == 0 ? 0 : i;
                        int op = esc == 0 ? reg : reg >= 4 ? reg ^ 1 : reg;
                        if (FUnder2(0, i)) SetIndef(dst);
                        else if (FArith(op, St(dst), St(dst == 0 ? i : 0), out double r)) SetSt(dst, r);
                        if (esc == 6) FPop();
                        return OK;
                    }
                    case 1:
                        switch (reg)
                        {
                            case 0:
                            {
                                if (FUnder(i)) { FPushRaw(IndefM, IndefE); return OK; }
                                int p = Phys(i);
                                FPushRaw(_fm[p], _fe[p]);
                                return OK;
                            }
                            case 1:
                            {
                                if (FUnder2(0, i)) { if (!IeMasked) return OK; if (StEmpty(0)) SetIndef(0); if (StEmpty(i)) SetIndef(i); }
                                int a = Phys(0), b = Phys(i);
                                (_fm[a], _fm[b]) = (_fm[b], _fm[a]); (_fe[a], _fe[b]) = (_fe[b], _fe[a]);
                                _fsw &= ~FSW_C1;
                                return OK;
                            }
                            case 3: return FStoreSt(i, true);
                            case 4:
                            {
                                if (i == 5) { FXam(); return OK; }
                                if (FUnder(0)) { SetIndef(0); return OK; }
                                int p = Phys(0);
                                switch (i)
                                {
                                    case 0: _fe[p] ^= 0x8000; _fsw &= ~FSW_C1; return OK;
                                    case 1: _fe[p] &= 0x7fff; _fsw &= ~FSW_C1; return OK;
                                    case 4: FCompare(St(0), 0.0, false); return OK;
                                }
                                break;
                            }
                            case 5:
                                if (i == 7) break;
                                FPushRaw(FConst[i].m, FConst[i].e);
                                return OK;
                            case 6: case 7: return FTranscend(reg * 8 + i);
                        }
                        break;
                    case 2:
                        if (reg == 5 && i == 1)
                        {
                            if (FUnder2(0, 1)) FCompareEmpty(); else FCompare(St(0), St(1), true);
                            FPop(); FPop();
                            return OK;
                        }
                        break;
                    case 3:
                        if (reg == 4 && i == 2) { _fsw &= ~(0x3fu | FSW_SF | FSW_ES | FSW_B); return OK; }
                        break;
                    case 5:
                        switch (reg)
                        {
                            case 0: _fempty |= 1 << Phys(i); return OK;
                            case 1: return FpuReg(1, 1, i);
                            case 2: return FStoreSt(i, false);
                            case 3: return FStoreSt(i, true);
                            case 4: case 5:
                                if (FUnder2(0, i)) FCompareEmpty(); else FCompare(St(0), St(i), true);
                                if (reg == 5) FPop();
                                return OK;
                        }
                        break;
                    case 7:
                        switch (reg)
                        {
                            case 0: _fempty |= 1 << Phys(i); FPop(); return OK;
                            case 1: return FpuReg(1, 1, i);
                            case 2: case 3: return FStoreSt(i, true);
                        }
                        break;
                }
                throw new NotSupportedException($"twin FpuReg {esc} {reg} {i}");
            }
            private int FStoreSt(int i, bool pop)
            {
                if (FUnder(0)) { if (!IeMasked) return OK; SetStRaw(i, IndefM, IndefE); }
                else { int p = Phys(0); SetStRaw(i, _fm[p], _fe[p]); }
                if (pop) FPop();
                return OK;
            }
            private void FXam()
            {
                _fsw &= ~FSW_CC;
                int p = Phys(0);
                if ((_fe[p] & 0x8000) != 0) _fsw |= FSW_C1;
                if (StEmpty(0)) { _fsw |= FSW_C3 | FSW_C0; return; }
                int e = _fe[p] & 0x7fff; ulong m = _fm[p];
                if (e == 0x7fff) _fsw |= (m << 1) == 0 ? FSW_C2 | FSW_C0 : FSW_C0;
                else if (e == 0) _fsw |= m == 0 ? FSW_C3 : FSW_C3 | FSW_C2;
                else if ((m >> 63) == 0) { }
                else _fsw |= FSW_C2;
            }
            private static double RoundRc(double v, int rc) => rc switch
            {
                0 => Math.Round(v, MidpointRounding.ToEven), 1 => Math.Floor(v), 2 => Math.Ceiling(v), _ => Math.Truncate(v),
            };
            private int FTranscend(int op)
            {
                switch (op)
                {
                    case 54: _ftop = (_ftop - 1) & 7; _fsw &= ~FSW_C1; return OK;
                    case 55: _ftop = (_ftop + 1) & 7; _fsw &= ~FSW_C1; return OK;
                }
                if (op != 58 && op != 60) throw new NotSupportedException();
                if (FUnder(0)) { SetIndef(0); return OK; }
                double x = St(0);
                _fsw &= ~FSW_C2;
                switch (op)
                {
                    case 58: if (x < 0) { FRaise(FSW_IE); SetIndef(0); return OK; } SetSt(0, Math.Sqrt(x)); return OK;
                    default:
                    {
                        int p = Phys(0);
                        if (SExtToLong(_fm[p], _fe[p], Rc, 64, out long l)) { ushort sign = (ushort)(_fe[p] & 0x8000); SLongToExt(l, out ulong m, out ushort se); if (l == 0) se = sign; SetStRaw(0, m, se); }
                        else SetSt(0, RoundRc(x, Rc));
                        return OK;
                    }
                }
            }
        }

        internal static readonly (ulong m, ushort e)[] FConst =
        {
            (0x8000000000000000UL, 0x3fff), (0xd49a784bcd1b8afeUL, 0x4000), (0xb8aa3b295c17f0bcUL, 0x3fff), (0xc90fdaa22168c235UL, 0x4000),
            (0x9a209a84fbcff799UL, 0x3ffd), (0xb17217f7d1cf79acUL, 0x3ffe), (0, 0),
        };

        /// <summary>The real thing: an I386 object of the given BrokenNes assembly (no constructor run: only the FPU fields are set up),
        /// its private FPU methods bound as delegates.</summary>
        private sealed class Real : Ref
        {
            private readonly Func<int> _gEmpty, _gTop, _gTag; private readonly Action<int> _sEmpty, _sTop, _sTag;
            private readonly Func<uint> _gFcw, _gFsw, _gCr0; private readonly Action<uint> _sFcw, _sFsw, _sCr0;
            private readonly Action<int, double> _fxArith; private readonly Action<double> _fPush; private readonly Action<ulong, ushort> _fPushRaw;
            private readonly StV32 _st32; private readonly StV64 _st64; private readonly IntV _intv; private readonly Action _fPop, _fRecheck;
            private readonly Func<int, bool> _fUnder; private readonly Func<int, int, int, int> _fpuReg;
            private readonly DToExt _d2x; private readonly Func<ulong, ushort, double> _x2d; private readonly LToExt _l2x; private readonly XToLong _x2l;
            private readonly object _cpu;
            private const BindingFlags BF = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            public Real(Assembly asm)
            {
                Type t = asm.GetType("NesEmulator.X86.I386") ?? throw new InvalidOperationException("no I386 in " + asm.FullName);
                _cpu = RuntimeHelpers.GetUninitializedObject(t);
                GC.SuppressFinalize(_cpu);
                void SetArr(string n, object v) => (t.GetField(n, BF) ?? throw new MissingFieldException(n)).SetValue(_cpu, v);
                SetArr("_fm", Fm); SetArr("_fe", Fe); SetArr("_fd", Fd); SetArr("_fdM", FdM); SetArr("_fdE", FdE);
                var c = Expression.Constant(_cpu);
                Func<T> G<T>(string n) => Expression.Lambda<Func<T>>(Expression.Field(c, t.GetField(n, BF) ?? throw new MissingFieldException(n))).Compile();
                Action<T> S<T>(string n) { var p = Expression.Parameter(typeof(T)); return Expression.Lambda<Action<T>>(Expression.Assign(Expression.Field(c, t.GetField(n, BF)!), p), p).Compile(); }
                _gEmpty = G<int>("_fempty"); _sEmpty = S<int>("_fempty"); _gTop = G<int>("_ftop"); _sTop = S<int>("_ftop"); _gTag = G<int>("_ftagValid"); _sTag = S<int>("_ftagValid");
                _gFcw = G<uint>("_fcw"); _sFcw = S<uint>("_fcw"); _gFsw = G<uint>("_fsw"); _sFsw = S<uint>("_fsw"); _gCr0 = G<uint>("Cr0"); _sCr0 = S<uint>("Cr0");
                D M<D>(string n, bool inst = true) where D : Delegate
                {
                    var want = typeof(D).GetMethod("Invoke")!.GetParameters().Select(p => p.ParameterType).ToArray();
                    var mi = t.GetMethods(BF).FirstOrDefault(x => x.Name == n && x.GetParameters().Select(p => p.ParameterType).SequenceEqual(want)) ?? throw new MissingMethodException("I386." + n);
                    return (D)(inst ? mi.CreateDelegate(typeof(D), _cpu) : mi.CreateDelegate(typeof(D)));
                }
                _fxArith = M<Action<int, double>>("FxArith"); _fPush = M<Action<double>>("FPush"); _fPushRaw = M<Action<ulong, ushort>>("FPushRaw");
                _st32 = M<StV32>("FStVal32"); _st64 = M<StV64>("FStVal64"); _intv = M<IntV>("FIntVal"); _fPop = M<Action>("FPop"); _fRecheck = M<Action>("FRecheck");
                _fUnder = M<Func<int, bool>>("FUnder"); _fpuReg = M<Func<int, int, int, int>>("FpuReg");
                _d2x = M<DToExt>("DoubleToExt", false); _x2d = M<Func<ulong, ushort, double>>("ExtToDouble", false); _l2x = M<LToExt>("LongToExt", false); _x2l = M<XToLong>("ExtToLong", false);
                Empty = 0xff; Fcw = 0x37f;
            }
            public override int Empty { get => _gEmpty(); set => _sEmpty(value); }
            public override int Top { get => _gTop(); set => _sTop(value); }
            public override int TagValid { get => _gTag(); set => _sTag(value); }
            public override uint Fcw { get => _gFcw(); set => _sFcw(value); }
            public override uint Fsw { get => _gFsw(); set => _sFsw(value); }
            public override uint Cr0 { get => _gCr0(); set => _sCr0(value); }
            public override void FxArith(int reg, double b) => _fxArith(reg, b);
            public override void FPush(double v) => _fPush(v);
            public override void FPushRaw(ulong m, ushort se) => _fPushRaw(m, se);
            public override bool FStVal32(out uint bits) => _st32(out bits);
            public override bool FStVal64(out ulong q) => _st64(out q);
            public override bool FIntVal(int bits, out long v) => _intv(bits, out v);
            public override void FPop() => _fPop();
            public override bool FUnder(int i) => _fUnder(i);
            public override int FpuReg(int esc, int reg, int i) => _fpuReg(esc, reg, i);
            public override void FRecheck() => _fRecheck();
            public override void DoubleToExt(double d, out ulong m, out ushort se) => _d2x(d, out m, out se);
            public override double ExtToDouble(ulong m, ushort se) => _x2d(m, se);
            public override void LongToExt(long v, out ulong m, out ushort se) => _l2x(v, out m, out se);
            public override bool ExtToLong(ulong m, ushort se, int rc, int bits, out long result) => _x2l(m, se, rc, bits, out result);
        }

        // ---------------- forms ----------------
        private struct Io { public ulong In0, In1, Exp0, Exp1; }
        private delegate void RefOp(Ref r, ref Io io);
        private enum Gen : byte { None, F32, F64, I16, I32, I64, Ext, Cw, DblBits, Long }

        private sealed class Form
        {
            public string Name = "", Family = "", Row = "";
            public Action<Env> Emit = null!; public RefOp Ref = null!; public Gen Gen;
            public bool NoGuard, NoWait, ReadsSt0, Pushes, Div; public int StI = -1;
            public Func<Ref, Io, bool>? PlainExtra; public bool NeverPlain;
            public nint[] Fn = new nint[Variants.Length]; public nint FnMx;
            public int Inline, Instr, Bytes, Index;
        }
        private static readonly List<Form> Forms = new();

        private static uint U32(ulong v) => (uint)v;
        private static bool IeMasked(Ref r) => (r.Fcw & 1) != 0;

        private static void Add(string family, string row, string name, Action<Env> emit, RefOp rf, Gen gen = Gen.None, bool st0 = false, int sti = -1, bool pushes = false,
            bool noWait = false, bool noGuard = false, Func<Ref, Io, bool>? plain = null, bool neverPlain = false, bool div = false)
        {
            Action<Env> full = noGuard ? emit : e => { e.F.Guard(e.Slow, !noWait); emit(e); };
            Forms.Add(new Form { Family = family, Row = row, Name = name, Emit = full, Ref = rf, Gen = gen, ReadsSt0 = st0, StI = sti, Pushes = pushes, NoWait = noWait, NoGuard = noGuard, PlainExtra = plain, NeverPlain = neverPlain, Div = div, Index = Forms.Count });
        }

        private static double OperandOf(X64FpuMem kind, ulong raw) => kind switch
        {
            X64FpuMem.M32Real => BitConverter.Int32BitsToSingle((int)(uint)raw),
            X64FpuMem.M32Int => (float)(int)(uint)raw,          // as JFxMem: the m32int goes through a float
            X64FpuMem.M64Real => BitConverter.Int64BitsToDouble((long)raw),
            _ => (short)(ushort)raw,
        };

        private static void DefineForms()
        {
            string[] opn = { "FADD", "FMUL", "FCOM", "FCOMP", "FSUB", "FSUBR", "FDIV", "FDIVR" };
            // ---- arithmetic, register forms
            foreach (int esc in new[] { 0, 4, 6 })
                foreach (int reg in new[] { 0, 1, 4, 5, 6, 7 })
                    for (int i = 0; i < 8; i++)
                    {
                        int esc_ = esc, reg_ = reg, i_ = i;
                        string nm = esc == 0 ? $"{opn[reg]} ST,ST({i})" : $"{opn[reg >= 4 ? reg ^ 1 : reg]}{(esc == 6 ? "P" : "")} ST({i}),ST";
                        Add("arith-reg", $"{(esc == 0 ? "D8" : esc == 4 ? "DC" : "DE")} {opn[esc == 0 ? reg : reg >= 4 ? reg ^ 1 : reg]}{(esc == 6 ? "P" : "")} reg", nm,
                            e => e.F.ArithReg(esc_, reg_, i_, e.Slow), (Ref r, ref Io io) => r.FpuReg(esc_, reg_, i_), st0: true, sti: i, div: reg >= 6);
                    }
            // ---- arithmetic and compare, memory forms
            foreach (var kind in new[] { X64FpuMem.M32Real, X64FpuMem.M64Real, X64FpuMem.M16Int, X64FpuMem.M32Int })
                for (int reg = 0; reg < 8; reg++)
                {
                    var kind_ = kind; int reg_ = reg;
                    Gen g = kind == X64FpuMem.M32Real ? Gen.F32 : kind == X64FpuMem.M64Real ? Gen.F64 : kind == X64FpuMem.M16Int ? Gen.I16 : Gen.I32;
                    string esc = kind == X64FpuMem.M32Real ? "D8" : kind == X64FpuMem.M32Int ? "DA" : kind == X64FpuMem.M64Real ? "DC" : "DE";
                    string op = (kind is X64FpuMem.M16Int or X64FpuMem.M32Int ? "FI" + opn[reg].Substring(1) : opn[reg]) + " " + kind.ToString().ToLowerInvariant();
                    Func<Ref, Io, bool>? pl = reg >= 6 && g is Gen.I16 or Gen.I32 ? (r, io) => OperandOf(kind_, io.In0) != 0 && !(reg_ == 7 && false) : null;
                    Add(reg is 2 or 3 ? "compare" : "arith-mem", $"{esc} {op}", $"{esc} /{reg} {op}",
                        e => e.F.ArithMem(kind_, reg_, e.In0M, e.Slow), (Ref r, ref Io io) => r.FxArith(reg_, OperandOf(kind_, io.In0)), g, st0: true, plain: pl, div: reg >= 6);
                }
            // ---- compares, register forms
            for (int i = 0; i < 8; i++)
            {
                int i_ = i;
                Add("compare", "D8 FCOM ST(i)", $"FCOM ST({i})", e => e.F.CompareReg(i_, false, 0, e.Slow), (Ref r, ref Io io) => r.FpuReg(0, 2, i_), st0: true, sti: i);
                Add("compare", "D8 FCOMP ST(i)", $"FCOMP ST({i})", e => e.F.CompareReg(i_, false, 1, e.Slow), (Ref r, ref Io io) => r.FpuReg(0, 3, i_), st0: true, sti: i);
                Add("compare", "DD FUCOM ST(i)", $"FUCOM ST({i})", e => e.F.CompareReg(i_, true, 0, e.Slow), (Ref r, ref Io io) => r.FpuReg(5, 4, i_), st0: true, sti: i);
                Add("compare", "DD FUCOMP ST(i)", $"FUCOMP ST({i})", e => e.F.CompareReg(i_, true, 1, e.Slow), (Ref r, ref Io io) => r.FpuReg(5, 5, i_), st0: true, sti: i);
            }
            Add("compare", "DE D9 FCOMPP", "FCOMPP", e => e.F.CompareReg(1, false, 2, e.Slow), (Ref r, ref Io io) => r.FpuReg(6, 3, 1), st0: true, sti: 1);
            Add("compare", "DA E9 FUCOMPP", "FUCOMPP", e => e.F.CompareReg(1, true, 2, e.Slow), (Ref r, ref Io io) => r.FpuReg(2, 5, 1), st0: true, sti: 1);
            Add("compare", "D9 E4 FTST", "FTST", e => e.F.CompareReg(-1, false, 0, e.Slow), (Ref r, ref Io io) => r.FpuReg(1, 4, 4), st0: true);
            Add("compare", "D9 E5 FXAM", "FXAM", e => e.F.Fxam(), (Ref r, ref Io io) => r.FpuReg(1, 4, 5));
            Add("compare", "DF E0 FNSTSW", "FNSTSW AX / m16", e => { e.F.Fnstsw(e.R.D); e.A.MovMR(8, e.Out0M, e.R.D); }, (Ref r, ref Io io) => io.Exp0 = r.Status, noWait: true);
            // ---- loads
            Add("load", "D9 /0 FLD m32real", "FLD m32real", e => e.F.FldMem(X64FpuMem.M32Real, e.In0M, e.Slow), (Ref r, ref Io io) => r.FPush(BitConverter.Int32BitsToSingle((int)U32(io.In0))), Gen.F32, pushes: true);
            Add("load", "DD /0 FLD m64real", "FLD m64real", e => e.F.FldMem(X64FpuMem.M64Real, e.In0M, e.Slow), (Ref r, ref Io io) => r.FPush(BitConverter.Int64BitsToDouble((long)io.In0)), Gen.F64, pushes: true);
            Add("load", "DB /5 FLD m80real", "FLD m80real", e => e.F.FldMem(X64FpuMem.M80, e.In0M, e.Slow), (Ref r, ref Io io) => r.FPushRaw(io.In0, (ushort)io.In1), Gen.Ext, pushes: true);
            Add("load", "DF /0 FILD m16int", "FILD m16int", e => e.F.FldMem(X64FpuMem.M16Int, e.In0M, e.Slow), (Ref r, ref Io io) => { r.LongToExt((short)(ushort)io.In0, out ulong m, out ushort se); r.FPushRaw(m, se); }, Gen.I16, pushes: true);
            Add("load", "DB /0 FILD m32int", "FILD m32int", e => e.F.FldMem(X64FpuMem.M32Int, e.In0M, e.Slow), (Ref r, ref Io io) => { r.LongToExt((int)U32(io.In0), out ulong m, out ushort se); r.FPushRaw(m, se); }, Gen.I32, pushes: true);
            Add("load", "DF /5 FILD m64int", "FILD m64int", e => e.F.FldMem(X64FpuMem.M64Int, e.In0M, e.Slow), (Ref r, ref Io io) => { r.LongToExt((long)io.In0, out ulong m, out ushort se); r.FPushRaw(m, se); }, Gen.I64, pushes: true);
            for (int i = 0; i < 8; i++) { int i_ = i; Add("load", "D9 C0+i FLD ST(i)", $"FLD ST({i})", e => e.F.FldSt(i_, e.Slow), (Ref r, ref Io io) => r.FpuReg(1, 0, i_), sti: i, pushes: true, neverPlain: true); }
            for (int k = 0; k < 7; k++) { int k_ = k; Add("load", "D9 E8+k FLD1 .. FLDZ", $"FLD const {k}", e => e.F.FldConst(FConst[k_].m, FConst[k_].e, e.Slow), (Ref r, ref Io io) => r.FpuReg(1, 5, k_), pushes: true); }
            // ---- stores
            foreach (bool pop in new[] { false, true })
            {
                bool pop_ = pop; string p = pop ? "P" : "";
                Add("store", $"D9 /{(pop ? 3 : 2)} FST{p} m32real", $"FST{p} m32real", e => e.F.FstMem(X64FpuMem.M32Real, e.Out0M, pop_, e.Slow),
                    (Ref r, ref Io io) => { if (!r.FStVal32(out uint b)) return; io.Exp0 = (io.Exp0 & ~0xffffffffUL) | b; if (pop_) r.FPop(); }, st0: true);
                Add("store", $"DD /{(pop ? 3 : 2)} FST{p} m64real", $"FST{p} m64real", e => e.F.FstMem(X64FpuMem.M64Real, e.Out0M, pop_, e.Slow),
                    (Ref r, ref Io io) => { if (!r.FStVal64(out ulong q)) return; io.Exp0 = q; if (pop_) r.FPop(); }, st0: true);
                for (int i = 0; i < 8; i++) { int i_ = i; Add("store", $"DD {(pop ? "D8" : "D0")}+i FST{p} ST(i)", $"FST{p} ST({i})", e => e.F.FstSt(i_, pop_, e.Slow), (Ref r, ref Io io) => r.FpuReg(5, pop_ ? 3 : 2, i_), st0: true); }
                foreach (int bits in new[] { 16, 32, 64 })
                {
                    if (bits == 64 && !pop) continue;
                    int bits_ = bits;
                    Add("int-store", $"{(bits == 32 ? "DB" : "DF")} /{(bits == 64 ? 7 : pop ? 3 : 2)} FIST{p} m{bits}int", $"FIST{p} m{bits}int", e => e.F.FistMem(bits_, e.Out0M, pop_, e.Slow),
                        (Ref r, ref Io io) =>
                        {
                            if (!r.FIntVal(bits_, out long v)) return;
                            ulong mask = bits_ == 64 ? ulong.MaxValue : (1UL << bits_) - 1;
                            io.Exp0 = (io.Exp0 & ~mask) | ((ulong)v & mask);
                            if (pop_) r.FPop();
                        }, st0: true, plain: (r, io) => (r.Fe[r.Phys(0)] & 0x7fff) <= 0x3fff + 13);
                }
            }
            Add("store", "DB /7 FSTP m80real", "FSTP m80real", e => e.F.FstMem(X64FpuMem.M80, e.Out0M, true, e.Slow),
                (Ref r, ref Io io) =>
                {
                    ulong m; ushort se;
                    if (r.FUnder(0)) { if (!IeMasked(r)) return; m = 0xc000000000000000; se = 0xffff; }
                    else { int p = r.Phys(0); m = r.Fm[p]; se = r.Fe[p]; }
                    io.Exp0 = m; io.Exp1 = (io.Exp1 & ~0xffffUL) | se;
                    r.FPop();
                }, st0: true);
            Add("int-store", "D9 FC FRNDINT", "FRNDINT", e => e.F.Frndint(e.Slow), (Ref r, ref Io io) => r.FpuReg(1, 7, 4), st0: true, plain: (r, io) => (r.Fe[r.Phys(0)] & 0x7fff) <= 0x3fff + 61);
            // ---- the rest
            for (int i = 0; i < 8; i++)
            {
                int i_ = i;
                Add("misc", "D9 C8+i FXCH ST(i)", $"FXCH ST({i})", e => e.F.Fxch(i_, false, e.Slow), (Ref r, ref Io io) => r.FpuReg(1, 1, i_), st0: true, sti: i, neverPlain: true);
                Add("misc", "D9 C8+i FXCH ST(i), cache swapped", $"FXCH ST({i}) +cache", e => e.F.Fxch(i_, true, e.Slow), (Ref r, ref Io io) => r.FpuReg(1, 1, i_), st0: true, sti: i, neverPlain: true);
                Add("misc", "DD C0+i FFREE ST(i)", $"FFREE ST({i})", e => e.F.Ffree(i_, false), (Ref r, ref Io io) => r.FpuReg(5, 0, i_));
                Add("misc", "DF C0+i FFREEP ST(i)", $"FFREEP ST({i})", e => e.F.Ffree(i_, true), (Ref r, ref Io io) => r.FpuReg(7, 0, i_));
            }
            foreach (bool kc in new[] { false, true })
            {
                bool kc_ = kc; string s = kc ? ", cache kept" : "";
                Add("misc", "D9 E0 FCHS" + s, "FCHS" + s, e => e.F.FchsFabs(false, kc_, e.Slow), (Ref r, ref Io io) => r.FpuReg(1, 4, 0), st0: true, neverPlain: true);
                Add("misc", "D9 E1 FABS" + s, "FABS" + s, e => e.F.FchsFabs(true, kc_, e.Slow), (Ref r, ref Io io) => r.FpuReg(1, 4, 1), st0: true, neverPlain: true);
            }
            Add("misc", "D9 /7 FNSTCW", "FNSTCW m16", e => { e.F.Fnstcw(e.R.D); e.A.MovMR(8, e.Out0M, e.R.D); }, (Ref r, ref Io io) => io.Exp0 = r.Fcw, noWait: true);
            Add("misc", "D9 /5 FLDCW", "FLDCW m16", e => { e.A.MovzxRM(4, e.R.P0, 2, e.In0M); e.F.Fldcw(e.R.P0, e.Slow); }, (Ref r, ref Io io) => { r.Fcw = (ushort)io.In0 | 0x40u; r.FRecheck(); }, Gen.Cw,
                plain: (r, io) => (r.Fsw & ~((ushort)io.In0 | 0x40u) & 0x3f) == 0);
            Add("misc", "DB E2 FNCLEX", "FNCLEX", e => e.F.Fnclex(), (Ref r, ref Io io) => r.FpuReg(3, 4, 2), noWait: true);
            Add("misc", "D9 F7 FINCSTP", "FINCSTP", e => e.F.FincDecStp(true), (Ref r, ref Io io) => r.FpuReg(1, 6, 7));
            Add("misc", "D9 F6 FDECSTP", "FDECSTP", e => e.F.FincDecStp(false), (Ref r, ref Io io) => r.FpuReg(1, 6, 6));
            Add("misc", "D9 FA FSQRT", "FSQRT", e => e.F.Fsqrt(e.Slow), (Ref r, ref Io io) => r.FpuReg(1, 7, 2), st0: true, plain: (r, io) => (r.Fe[r.Phys(0)] & 0x8000) == 0);
            Add("misc", "FpuBody pointers", "pointers (memory form)", e => { e.A.MovRM(4, e.R.P0, e.At(EaIn)); e.F.Pointers(0x12345678, 0x51c, e.At(SegCs), true, e.R.P0, e.At(SegDs)); e.A.MovMI(8, e.Out0M, 0); },
                (Ref r, ref Io io) => io.Exp0 = 0, noGuard: true);
            // ---- the conversions alone
            Add("conv", "DoubleToExt", "DoubleToExt", e => { e.A.MovRM(8, e.R.D, e.In0M); e.F.DoubleToExt(e.R.D, e.R.M, e.R.Se, e.R.T); e.A.MovMR(8, e.Out0M, e.R.M); e.A.MovMR(8, e.Out1M, e.R.Se); },
                (Ref r, ref Io io) => { r.DoubleToExt(BitConverter.Int64BitsToDouble((long)io.In0), out ulong m, out ushort se); io.Exp0 = m; io.Exp1 = se; }, Gen.DblBits, noGuard: true);
            Add("conv", "ExtToDouble", "ExtToDouble", e => { e.A.MovRM(8, e.R.M, e.In0M); e.A.MovzxRM(4, e.R.Se, 2, e.In1M); e.F.ExtToDouble(e.R.M, e.R.Se, e.R.D, e.R.T, e.Slow); e.A.MovMR(8, e.Out0M, e.R.D); },
                (Ref r, ref Io io) => io.Exp0 = (ulong)BitConverter.DoubleToInt64Bits(r.ExtToDouble(io.In0, (ushort)io.In1)), Gen.Ext, noGuard: true,
                plain: (r, io) => (io.In0 >> 63) != 0 && (io.In1 & 0x7fff) >= 15361 + 2 && (io.In1 & 0x7fff) <= 15361 + 2040);
            Add("conv", "LongToExt", "LongToExt", e => { e.A.MovRM(8, e.R.D, e.In0M); e.F.LongToExt(e.R.D, e.R.M, e.R.Se, e.R.T); e.A.MovMR(8, e.Out0M, e.R.M); e.A.MovMR(8, e.Out1M, e.R.Se); },
                (Ref r, ref Io io) => { r.LongToExt((long)io.In0, out ulong m, out ushort se); io.Exp0 = m; io.Exp1 = se; }, Gen.Long, noGuard: true);
            foreach (int bits in new[] { 16, 32, 64 })
            {
                int bits_ = bits;
                Add("conv", $"ExtToLong {bits}", $"ExtToLong {bits}", e =>
                    {
                        int inv = e.A.NewLabel(), end = e.A.NewLabel();
                        e.A.MovRM(8, e.R.M, e.In0M); e.A.MovzxRM(4, e.R.Se, 2, e.In1M);
                        e.F.ExtToLong(e.R.M, e.R.Se, bits_, e.R.D, e.R.P1, e.R.T, inv);
                        e.A.MovMR(8, e.Out0M, e.R.D); e.A.MovMI(8, e.Out1M, 1); e.A.Jmp(end);
                        e.A.Bind(inv); e.A.MovMI(8, e.Out0M, 0); e.A.MovMI(8, e.Out1M, 0);
                        e.A.Bind(end);
                    },
                    (Ref r, ref Io io) => { bool ok = r.ExtToLong(io.In0, (ushort)io.In1, (int)((r.Fcw >> 10) & 3), bits_, out long v); io.Exp0 = (ulong)v; io.Exp1 = ok ? 1u : 0u; }, Gen.Ext, noGuard: true);
            }
        }

        // ---------------- values ----------------
        private struct Rng
        {
            private ulong _s;
            public Rng(ulong seed) { _s = seed * 0x9E3779B97F4A7C15UL + 0x1234567; Next(); Next(); }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public ulong Next() { _s ^= _s << 13; _s ^= _s >> 7; _s ^= _s << 17; return _s * 0x2545F4914F6CDD1DUL; }
            public int Int(int n) => (int)((Next() >> 33) % (uint)n);
        }
        private static double D(ulong bits) => BitConverter.Int64BitsToDouble((long)bits);
        private static ulong B(double d) => (ulong)BitConverter.DoubleToInt64Bits(d);

        private static readonly double[] EdgeD = MakeEdgeD();
        private static double[] MakeEdgeD()
        {
            var l = new List<double>();
            ulong[] bits =
            {
                0, 1, 2, 3, 0x000fffffffffffff, 0x0008000000000000, 0x0010000000000000, 0x0010000000000001, 0x0018000000000000, 0x001fffffffffffff, 0x0020000000000000,
                0x3ff0000000000000, 0x3ff0000000000001, 0x3fefffffffffffff, 0x3ff8000000000000, 0x4000000000000000, 0x4004000000000000, 0x3fe0000000000000, 0x3fd0000000000000, 0x3fe8000000000000,
                0x4008000000000000, 0x400921fb54442d18, 0x3fd5555555555555, 0x3fb999999999999a, 0x4202a05f20000000, 0x40fe240c9fbe76c9,
                0x7fefffffffffffff, 0x7fe0000000000000, 0x7fdfffffffffffff, 0x5fefffffffffffff, 0x5ff0000000000000, 0x1ff0000000000000, 0x2000000000000000, 0x7fe0000000000001,
                0x43e0000000000000, 0x43dfffffffffffff, 0x43f0000000000000, 0x41e0000000000000, 0x41dfffffffc00000, 0x41dfffffffe00000, 0x41e0000000100000, 0x41e0000000200000,
                0x40e0000000000000, 0x40dfffc000000000, 0x40dfffe000000000, 0x40e0001000000000, 0x40e0002000000000, 0x4330000000000000, 0x4340000000000000, 0x4340000000000001, 0x433fffffffffffff,
                0x3fdfffffffffffff, 0x3fe0000000000001, 0x3ff7ffffffffffff, 0x4002000000000000, 0x4059000000000000, 0x47efffffe0000000, 0x47efffffefffffff, 0x47effffff0000000, 0x36a0000000000000, 0x3690000000000000, 0x3690000000000001, 0x380fffffc0000000,
                0x7ff0000000000000, 0x7ff8000000000000, 0x7ff8000000000001, 0x7ff0000000000001, 0x7ff4000000000000, 0x7fffffffffffffff, 0x7ff7ffffffffffff, 0x7ffc000012345678,
            };
            foreach (ulong b in bits) { l.Add(D(b)); l.Add(D(b | 0x8000000000000000)); }
            return l.ToArray();
        }
        private static readonly (ulong m, ushort se)[] EdgeX = MakeEdgeX();
        private static (ulong, ushort)[] MakeEdgeX()
        {
            var l = new List<(ulong, ushort)>();
            void A(ulong m, int se) { l.Add((m, (ushort)se)); l.Add((m, (ushort)(se | 0x8000))); }
            A(0x8000000000000000, 0x3fff); A(0x4000000000000000, 0x3fff); A(0x0000000000000001, 0x3fff); A(0, 0x3fff); A(0, 0);
            A(0x8000000000000000, 0); A(1, 0); A(0x7fffffffffffffff, 0); A(0xffffffffffffffff, 0); A(0x8000000000000000, 1); A(0x4000000000000000, 1);
            A(0xffffffffffffffff, 0x3fff); A(0xfffffffffffffbff, 0x3fff); A(0xfffffffffffffc00, 0x3fff); A(0xfffffffffffff800, 0x3fff); A(0xfffffffffffffc01, 0x3fff);
            A(0x8000000000000400, 0x3fff); A(0x8000000000000c00, 0x3fff); A(0x8000000000000401, 0x3fff); A(0x80000000000003ff, 0x3fff); A(0x8000000000000bff, 0x3fff); A(0x8000000000000800, 0x3fff);
            A(0xffffffffffffffff, 0x7ffe); A(0x8000000000000000, 0x7ffe); A(0x8000000000000000, 0x43fe); A(0xfffffffffffffc00, 0x43fe); A(0xfffffffffffffbff, 0x43fe); A(0xfffffffffffff800, 0x43fe); A(0x8000000000000000, 0x43ff);
            A(0x8000000000000000, 0x3c01); A(0x8000000000000000, 0x3c00); A(0xfffffffffffffc00, 0x3c00); A(0xffffffffffffffff, 0x3c00); A(0x8000000000000000, 0x3bcd); A(0x8000000000000000, 0x3bcc); A(0x8000000000000001, 0x3bcc); A(0xc000000000000000, 0x3bcc); A(0x8000000000000000, 0x3bcb);
            A(0, 0x7fff); A(0x8000000000000000, 0x7fff); A(1, 0x7fff); A(0x8000000000000001, 0x7fff); A(0xc000000000000000, 0x7fff); A(0xc000000000000001, 0x7fff); A(0xbfffffffffffffff, 0x7fff); A(0x4000000000000000, 0x7fff); A(0xffffffffffffffff, 0x7fff);
            A(0x8000000000000000, 0x3ffe); A(0xc000000000000000, 0x3fff); A(0xa000000000000000, 0x4000); A(0xe000000000000000, 0x4000); A(0xffffffffffffffff, 0x3ffd); A(0x8000000000000001, 0x3ffe); A(0x8000000000000000, 0x3ffd); A(0x8000000000000000, 0x3ffc);
            A(0xffffffffffffffff, 0x403d); A(0xfffffffffffffffe, 0x403e); A(0xffffffffffffffff, 0x403e); A(0x8000000000000000, 0x403e); A(0x8000000000000001, 0x403e); A(0x8000000000000000, 0x403f); A(0x8000000000000000, 0x403d); A(0xfffffffffffffffd, 0x403d);
            // k + fraction around the 16 / 32-bit limits and small integers (31 fraction bits)
            foreach (ulong k in new ulong[] { 0, 1, 2, 3, 32766, 32767, 32768, 32769, 0x7ffffffe, 0x7fffffff, 0x80000000, 0x80000001, 65535, 65536 })
                foreach (ulong f in new ulong[] { 0, 1, 0x3fffffff, 0x40000000, 0x40000001, 0x7fffffff })
                {
                    ulong fx = k << 31 | f; if (fx == 0) continue;
                    int lz = BitOperations.LeadingZeroCount(fx);
                    A(fx << lz, 16383 + 63 - 31 - lz);
                }
            return l.ToArray();
        }
        private static readonly uint[] EdgeF = { 0, 0x80000000, 1, 0x007fffff, 0x00800000, 0x3f800000, 0xbf800000, 0x3f000000, 0x40490fdb, 0x7f7fffff, 0xff7fffff, 0x7f800000, 0xff800000, 0x7fc00000, 0xffc00000, 0x7f800001, 0xff800001, 0x7fa00000, 0x7fffffff, 0x4b800000, 0x4f000000, 0xcf000000, 0x3eaaaaab, 0x00000100, 0x80000001 };
        private static readonly long[] EdgeI = { 0, 1, -1, 2, -2, 127, -128, 255, 256, 32767, -32768, 32768, 65535, 65536, 0x7fffffff, -0x80000000L, 0x80000000L, 0xffffffffL, 0x1000001, 0x1000003, -0x1000001, 0x7fffff7f, 0x7fffffc0, 0x7fffff80, 16777216, 16777217, 33554433, 0x20000000000001, 0x7fffffffffffffff, long.MinValue, long.MinValue + 1, 0x4000000000000000, 0x00ffffffffffffff, 0x0040000000000001, 1234567890123456789 };
        private static readonly uint[] EdgeCw = { 0x37f, 0x27f, 0x7f, 0x77f, 0xb7f, 0xf7f, 0x37e, 0x37b, 0x377, 0x340, 0x300, 0xffff, 0, 0x137f, 0x33f };

        private static double GenPlain(ref Rng g)
        {
            ulong r = g.Next();
            ulong exp = (ulong)(1023 - 40 + (int)(r % 81));
            ulong man = g.Next() & 0xfffffffffffffUL;
            switch ((r >> 20) & 7) { case 0: man &= ~0x1fffffffUL; break; case 1: man &= 0xfff0000000000UL; break; case 2: man = 0; break; case 3: if (((r >> 23) & 1) != 0) return D((r >> 63) << 63); break; }   // (1 in 16: a signed zero)
            return D((r >> 63) << 63 | exp << 52 | man);
        }
        private static double GenD(ref Rng g)
        {
            ulong r = g.Next();
            switch (r % 20)
            {
                case 0: case 1: case 2: case 3: return EdgeD[(int)((r >> 8) % (uint)EdgeD.Length)];
                case 4: case 5: case 6: case 7: case 8: case 9: return GenPlain(ref g);
                case 10: case 11: case 12: return D(g.Next());
                case 13: case 14: return ((long)((r >> 8) % 40001) - 20000) / 4.0;
                case 15: return D(g.Next() & 0x800fffffffffffffUL >> (int)((r >> 8) % 53));
                case 16: return D((g.Next() & 0x800fffffffffffffUL) | (ulong)(0x7fe - (int)((r >> 8) % 60)) << 52);
                case 17: return D((g.Next() & 0x800fffffffffffffUL) | (ulong)(1 + (int)((r >> 8) % 60)) << 52);
                case 18: return D((g.Next() & 0x800fffffffffffffUL) | 0x7ff0000000000000UL);
                default: return (double)(long)g.Next() / (1L << (int)((r >> 8) % 64));
            }
        }
        private static void GenExt(ref Rng g, out ulong m, out ushort se)
        {
            ulong r = g.Next();
            switch (r % 20)
            {
                case 0: case 1: case 2: case 3: case 4: case 5: case 6: Twin.SDoubleToExt(GenD(ref g), out m, out se); return;
                case 7: case 8: case 9: case 10: Twin.SDoubleToExt(GenPlain(ref g), out m, out se); return;
                case 11: case 12: case 13: (m, se) = EdgeX[(int)((r >> 8) % (uint)EdgeX.Length)]; return;
                case 14: case 15: m = g.Next() | 0x8000000000000000; se = (ushort)((r >> 63) << 15 | (ulong)(uint)(0x3fff - 6 + (int)((r >> 8) % 76))); return;      // full 64-bit significands around 1 .. 2^69
                case 16: m = g.Next() | 0x8000000000000000; if (((r >> 8) & 3) == 0) m &= ~0x7ffUL << (int)((r >> 12) % 12); se = (ushort)(r >> 40); return;  // any exponent, normalised
                case 17: m = g.Next() >> (int)((r >> 8) % 64); se = (ushort)(r >> 40); return;                                                               // anything (unnormals, pseudo values)
                case 18: Twin.SLongToExt((long)g.Next() >> (int)((r >> 8) % 64), out m, out se); return;
                default: m = g.Next() | 0x8000000000000000; se = (ushort)((r >> 63) << 15 | (ulong)(uint)(0x3c00 - 60 + (int)((r >> 8) % 120))); return;            // around the double denormal boundary
            }
        }
        private static void GenIo(ref Rng g, Gen kind, ref Io io)
        {
            ulong r = g.Next();
            switch (kind)
            {
                case Gen.F32:
                    io.In0 = (r % 10) switch
                    {
                        0 or 1 => EdgeF[(int)((r >> 8) % (uint)EdgeF.Length)],
                        2 or 3 => (uint)g.Next(),
                        _ => (uint)BitConverter.SingleToInt32Bits((float)((r & 0x100) != 0 ? GenPlain(ref g) : GenD(ref g))),
                    };
                    io.In0 |= g.Next() << 32;   // (the bytes after the operand: must not matter)
                    break;
                case Gen.F64: case Gen.DblBits: io.In0 = B((r & 0x100) != 0 ? GenPlain(ref g) : GenD(ref g)); break;
                case Gen.I16: case Gen.I32: case Gen.I64: case Gen.Long:
                    io.In0 = (r % 10) switch
                    {
                        0 or 1 or 2 => (ulong)EdgeI[(int)((r >> 8) % (uint)EdgeI.Length)],
                        3 or 4 or 5 => (ulong)((long)g.Next() >> (int)((r >> 8) % 64)),
                        6 => (ulong)((long)(r >> 8) % 2001 - 1000),
                        _ => g.Next(),
                    };
                    break;
                case Gen.Ext: { GenExt(ref g, out ulong m, out ushort se); io.In0 = m; io.In1 = (ulong)se | (g.Next() << 16); break; }
                case Gen.Cw: io.In0 = (r % 4) switch { 0 => EdgeCw[(int)((r >> 8) % (uint)EdgeCw.Length)], 1 => (r >> 8) & 0xffff, _ => 0x7f | ((r >> 8) & 0xf00) } | (g.Next() << 16); break;
                default: io.In0 = g.Next(); break;
            }
            if (kind != Gen.Ext) io.In1 = g.Next();
        }

        private static void Randomise(ref Rng g, Ref r)
        {
            ulong x = g.Next();
            r.Top = (int)(x & 7);
            r.Empty = ((x >> 3) % 10) switch { 0 or 1 or 2 => 0, 3 or 4 or 5 => (int)(g.Next() & g.Next() & g.Next() & 0xff), 6 or 7 => (int)(g.Next() & 0xff), _ => (int)((g.Next() | g.Next()) & 0xff) };
            r.TagValid = ((x >> 8) % 12) == 0 ? (int)(g.Next() & 0xff) : 0;
            for (int i = 0; i < 8; i++) GenExt(ref g, out r.Fm[i], out r.Fe[i]);
            uint cw = ((x >> 12) % 10) switch { 0 or 1 or 2 or 3 or 4 or 5 => 0x37fu, 6 or 7 => 0x7fu | (uint)((x >> 20) & 0xf00), 8 => ((uint)(x >> 20) & 0x1f3f) | 0x40, _ => EdgeCw[(int)((x >> 20) % (uint)EdgeCw.Length)] | 0x40 };
            r.Fcw = cw & 0xffff;
            uint sw = (uint)(x >> 36) & 0x4700;
            switch ((x >> 52) % 10) { case 0: case 1: sw |= (uint)(g.Next() & 0x7f) & (cw & 0x3f | 0x40); break; case 2: sw = (uint)g.Next() & 0xc7ff; break; }
            r.Fsw = sw;
            r.Cr0 = ((x >> 56) % 16) switch { 0 => 0x80000019u, 1 => 0x35u, 2 => 0x11u, 3 => 0x80000011u, _ => 0x80000031u };
        }

        // ---------------- running ----------------
        private sealed class Stat { public long Vec, Fast, Slow, Plain, PlainSlow, Diff, Declined; }
        private static readonly object Gate = new();
        private static int _shown;

        private static void PushState(Ref r, byte* c, X64FpuLayout L)
        {
            for (int i = 0; i < 8; i++) { *(ulong*)(c + L.Fm + 8 * i) = r.Fm[i]; *(ushort*)(c + L.Fe + 2 * i) = r.Fe[i]; }
            *(int*)(c + L.Empty) = r.Empty; *(int*)(c + L.Top) = r.Top; *(int*)(c + L.TagValid) = r.TagValid; *(uint*)(c + L.Fcw) = r.Fcw; *(uint*)(c + L.Fsw) = r.Fsw; *(uint*)(c + L.Cr0) = r.Cr0;
        }
        private static bool SameState(Ref r, byte* c, X64FpuLayout L)
        {
            for (int i = 0; i < 8; i++) if (*(ulong*)(c + L.Fm + 8 * i) != r.Fm[i] || *(ushort*)(c + L.Fe + 2 * i) != r.Fe[i]) return false;
            return *(int*)(c + L.Empty) == r.Empty && *(int*)(c + L.Top) == r.Top && *(int*)(c + L.TagValid) == r.TagValid && *(uint*)(c + L.Fcw) == r.Fcw && *(uint*)(c + L.Fsw) == r.Fsw && *(uint*)(c + L.Cr0) == r.Cr0;
        }
        private static bool SameGuest(byte* x, byte* y, X64FpuLayout L)
        {   // everything but the St() cache
            return new ReadOnlySpan<byte>(x + L.Fm, 80).SequenceEqual(new ReadOnlySpan<byte>(y + L.Fm, 80)) && new ReadOnlySpan<byte>(x + L.Empty, 44).SequenceEqual(new ReadOnlySpan<byte>(y + L.Empty, 44));
        }
        private static bool CacheValid(byte* c, X64FpuLayout L)
        {
            for (int i = 0; i < 8; i++)
                if (*(ulong*)(c + L.Fd + 8 * i) != B(Twin.SExtToDouble(*(ulong*)(c + L.FdM + 8 * i), *(ushort*)(c + L.FdE + 2 * i)))) return false;
            return true;
        }
        private static string Dump(byte* c, X64FpuLayout L)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append($"top {*(int*)(c + L.Top)} empty {*(int*)(c + L.Empty):X2} tagv {*(int*)(c + L.TagValid):X2} cw {*(uint*)(c + L.Fcw):X4} sw {*(uint*)(c + L.Fsw):X4} cr0 {*(uint*)(c + L.Cr0):X} |");
            for (int i = 0; i < 8; i++) sb.Append($" {*(ushort*)(c + L.Fe + 2 * i):X4}:{*(ulong*)(c + L.Fm + 8 * i):X16}");
            return sb.ToString();
        }
        private static string Dump(Ref r)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append($"top {r.Top} empty {r.Empty:X2} tagv {r.TagValid:X2} cw {r.Fcw:X4} sw {r.Fsw:X4} cr0 {r.Cr0:X} |");
            for (int i = 0; i < 8; i++) sb.Append($" {r.Fe[i]:X4}:{r.Fm[i]:X16}");
            return sb.ToString();
        }

        /// <summary>A plain register: not empty, and a normal number within 2^-100 .. 2^100 or (unless <paramref name="nonZero"/>) a signed zero.</summary>
        private static bool PlainReg(Ref r, int i, bool nonZero)
        {
            int p = r.Phys(i);
            if (((r.Empty >> p) & 1) != 0) return false;
            int e = r.Fe[p] & 0x7fff;
            if (r.Fm[p] == 0 && e == 0) return !nonZero;
            return (r.Fm[p] >> 63) != 0 && e >= 0x3fff - 100 && e <= 0x3fff + 100;
        }
        private static bool IsPlain(Form f, Ref r, in Io io)
        {
            if (f.NeverPlain) return false;
            if (!f.NoGuard && ((r.Fcw & 0x3f) != 0x3f)) return false;
            if (f.ReadsSt0 && !PlainReg(r, 0, f.Div)) return false;
            if (f.StI >= 0 && !PlainReg(r, f.StI, f.Div)) return false;
            if (f.Pushes && ((r.Empty >> ((r.Top - 1) & 7)) & 1) == 0) return false;
            switch (f.Gen)
            {
                case Gen.F32: { uint e = (U32(io.In0) >> 23) & 0xff; if ((U32(io.In0) & 0x7fffffff) == 0) { if (f.Div) return false; } else if (e < 127 - 60 || e > 127 + 60) return false; break; }
                case Gen.F64: { ulong e = (io.In0 >> 52) & 0x7ff; if ((io.In0 << 1) == 0) { if (f.Div) return false; } else if (e < 1023 - 100 || e > 1023 + 100) return false; break; }
            }
            return f.PlainExtra == null || f.PlainExtra(r, io);
        }

        private sealed class Worker
        {
            public Ref R = null!; public byte* Ctx, Snap; public Stat[] S = null!; public int Variant; public uint MxVal; public bool ExpectDiffs; public long MxCtlChanged;
            public Worker(Ref r) { R = r; Ctx = (byte*)NativeMemory.AlignedAlloc(CtxSize, 64); Snap = (byte*)NativeMemory.AlignedAlloc(CtxSize, 64); new Span<byte>(Ctx, CtxSize).Clear(); S = new Stat[Forms.Count]; for (int i = 0; i < S.Length; i++) S[i] = new Stat(); }

            /// <summary>One vector: the reference on R, the recipe on the block. True = the block must be re-synchronised from R.</summary>
            public bool One(Form f, ref Io io, bool mx = false)
            {
                var v = Variants[mx ? 0 : Variant]; var L = v.L; byte* c = Ctx; var st = S[f.Index];
                bool guard = !f.NoGuard && ((R.Cr0 & 0xc) != 0 || (!f.NoWait && (R.Fsw & 0x80) != 0));
                bool plain = !guard && IsPlain(f, R, io);
                Buffer.MemoryCopy(c, Snap, CtxSize, CtxSize);
                *(ulong*)(c + In0) = io.In0; *(ulong*)(c + In1) = io.In1; *(ulong*)(c + Out0) = Sentinel; *(ulong*)(c + Out1) = Sentinel; *(int*)(c + Exit) = 0xdead;
                *(uint*)(c + SegCs) = 0x1b7; *(uint*)(c + SegDs) = 0x23f; *(uint*)(c + EaIn) = (uint)io.In1;
                io.Exp0 = Sentinel; io.Exp1 = Sentinel;
                bool unmaskedBefore = (R.Fsw & 0x80) != 0;
                if (!guard) f.Ref(R, ref io);
                if (mx) { *(uint*)(c + MxIn) = MxVal; ((delegate* unmanaged<byte*, void>)f.FnMx)(c); if (((*(uint*)(c + MxOut)) & 0xffc0) != (MxVal & 0xffc0)) MxCtlChanged++; }
                else ((delegate* unmanaged<byte*, void>)f.Fn[Variant])(c);
                int exit = *(int*)(c + Exit);
                st.Vec++; if (plain) st.Plain++;
                string? why = null;
                if (exit == 0)
                {
                    st.Fast++;
                    if (guard) why = "ran although the helper's guard declines";
                    else if (!SameState(R, c, L)) why = "state differs";
                    else if (*(ulong*)(c + Out0) != io.Exp0 || *(ulong*)(c + Out1) != io.Exp1) why = $"output differs: native {*(ulong*)(c + Out0):X16} {*(ulong*)(c + Out1):X16}, reference {io.Exp0:X16} {io.Exp1:X16}";
                    else if (!unmaskedBefore && (R.Fsw & 0x80) != 0) why = "ran through an unmasked exception (ES set: the reference called Ferr)";
                    else if (f.Name.StartsWith("pointers") && (*(uint*)(c + L.Fip) != 0x12345678 || *(uint*)(c + L.Fcs) != 0x1b7 || *(uint*)(c + L.Fop) != 0x51c || *(uint*)(c + L.Fdp) != (uint)io.In1 || *(uint*)(c + L.Fds) != 0x23f)) why = "pointers differ";
                }
                else if (exit == 1)
                {
                    st.Slow++; if (guard) st.Declined++;
                    if (!SameGuest(c, Snap, L)) why = "left through slow after changing guest state";
                    else if (*(ulong*)(c + Out0) != Sentinel || *(ulong*)(c + Out1) != Sentinel) why = "left through slow after writing the operand";
                    else if (plain) { st.PlainSlow++; why = "slow on a plain vector"; }
                }
                else why = "exit code " + exit;
                if (why == null && (st.Vec & 7) == 0 && !CacheValid(c, L)) why = "the St() cache is not valid";
                if (why != null)
                {
                    st.Diff++;
                    if (!ExpectDiffs)
                        lock (Gate)
                            if (_shown++ < 25)
                            {
                                Console.WriteLine($"DIFF {f.Name} [{v.Name.Substring(0, 2)}{(mx ? " mxcsr " + MxVal.ToString("X") : "")}] {why}; in {io.In0:X16} {io.In1:X16}");
                                Console.WriteLine("   before " + Dump(Snap, L));
                                Console.WriteLine("   native " + Dump(c, L));
                                Console.WriteLine("   refer. " + Dump(R));
                            }
                }
                return exit != 0 || why != null;
            }
            public void Sync() => PushState(R, Ctx, Variants[Variant].L);
        }

        private static void SetReg(Ref r, int i, ulong m, ushort se) { int p = r.Phys(i); r.Fm[p] = m; r.Fe[p] = se; r.Empty &= ~(1 << p); }

        /// <summary>The edge cross product of one form: ST(0) x (ST(i) or the operand) over the edge lists, at three TOPs, several control words.</summary>
        private static void Edges(Worker w, Form f, ref Rng g)
        {
            var xs = new List<(ulong m, ushort se)>(EdgeX);
            foreach (double d in EdgeD) { Twin.SDoubleToExt(d, out ulong m, out ushort se); xs.Add((m, se)); }
            ulong[] ops;
            switch (f.Gen)
            {
                case Gen.F32: ops = EdgeF.Select(x => (ulong)x).ToArray(); break;
                case Gen.F64: case Gen.DblBits: ops = EdgeD.Select(B).ToArray(); break;
                case Gen.I16: case Gen.I32: case Gen.I64: case Gen.Long: ops = EdgeI.Select(x => (ulong)x).ToArray(); break;
                case Gen.Cw: ops = EdgeCw.Select(x => (ulong)x).ToArray(); break;
                default: ops = new ulong[] { 0 }; break;
            }
            bool two = f.StI > 0;                                   // a second register operand
            bool extOp = f.Gen == Gen.Ext;
            int nb = two || extOp ? xs.Count : ops.Length;
            bool usesA = f.ReadsSt0 || f.StI == 0 || f.Family == "misc" || f.Family == "compare";
            int na = usesA ? xs.Count : 1;
            uint[] cws = f.Family is "int-store" or "conv" ? new uint[] { 0x37f, 0x77f, 0xb7f, 0xf7f, 0x37e, 0xb7e } : new uint[] { 0x37f, 0x37e, 0x37b, 0x377, 0x7f, 0xf7f };
            foreach (int top in new[] { 0, 3, 7 })
                foreach (uint cw in cws)
                    for (int ia = 0; ia < na; ia++)
                        for (int ib = 0; ib < nb; ib++)
                        {
                            var r = w.R;
                            r.Top = top; r.Empty = f.Pushes ? 1 << ((top - 1) & 7) : 0; r.TagValid = 0; r.Fcw = cw; r.Fsw = (uint)(g.Next() & 0x4700); r.Cr0 = 0x80000031;
                            for (int k = 0; k < 8; k++) Twin.SDoubleToExt(GenPlain(ref g), out r.Fm[k], out r.Fe[k]);
                            if (usesA) SetReg(r, 0, xs[ia].m, xs[ia].se);
                            if (f.Pushes) r.Empty |= 1 << ((top - 1) & 7);
                            var io = default(Io); io.In1 = g.Next();
                            if (two) SetReg(r, f.StI, xs[ib].m, xs[ib].se);
                            else if (extOp) { io.In0 = xs[ib].m; io.In1 = (ulong)xs[ib].se | (g.Next() << 16); }
                            else io.In0 = f.Gen == Gen.None ? g.Next() : ops[ib] | (f.Gen is Gen.F32 or Gen.I16 or Gen.I32 or Gen.Cw ? g.Next() << 32 : 0);
                            if (f.Gen == Gen.I16) io.In0 = (io.In0 & 0xffff) | (g.Next() << 16);
                            if (f.Gen == Gen.Cw) io.In0 = (io.In0 & 0xffff) | (g.Next() << 16);
                            if (f.Pushes && f.StI >= 0 && !two) SetReg(r, f.StI, xs[ia].m, xs[ia].se);
                            if (f.Pushes) r.Empty |= 1 << ((top - 1) & 7);
                            w.Sync();
                            w.One(f, ref io);
                        }
        }

        private static void RandomRun(Worker w, Form[] fs, long n, ref Rng g, bool mx = false)
        {
            bool sync = true; var io = default(Io);
            for (long k = 0; k < n; k++)
            {
                if ((k & 0xfffff) == 0 && !mx) { w.Variant = (int)((k >> 20) + (long)(g.Next() % 3)) % Variants.Length; sync = true; }
                if (sync || (k & 7) == 0) { Randomise(ref g, w.R); if ((g.Next() & 3) == 0) MakePlain(ref g, w.R); w.Sync(); }
                Form f = fs[g.Int(fs.Length)];
                GenIo(ref g, f.Gen, ref io);
                sync = w.One(f, ref io, mx);
                if (sync) w.Sync();
            }
        }
        /// <summary>A game-like state: default masks, no pending exception, plain numbers, half the stack in use.</summary>
        private static void MakePlain(ref Rng g, Ref r)
        {
            r.Fcw = (g.Next() & 1) == 0 ? 0x37fu : 0x7fu | (uint)(g.Next() & 0xf00);
            r.Fsw &= 0x4700; r.Cr0 = 0x80000031; r.TagValid = 0;
            for (int i = 0; i < 8; i++) Twin.SDoubleToExt(GenPlain(ref g), out r.Fm[i], out r.Fe[i]);
            int n = 1 + g.Int(7); r.Empty = 0;
            for (int i = n; i < 8; i++) r.Empty |= 1 << r.Phys(i);
        }

        public static int Run(List<string> args, Assembly? real)
        {
            long n = 2_000_000; int threads = Math.Max(1, Environment.ProcessorCount - 1); ulong seed = 1; string? only = null, md = null; bool edges = true, mxTest = false, nan = false, canary = false, bench = false; long twinN = real != null ? 2_000_000 : 0;
            foreach (string s in args.Skip(1))
            {
                if (s.StartsWith("n=")) n = long.Parse(s.Substring(2));
                else if (s.StartsWith("threads=")) threads = int.Parse(s.Substring(8));
                else if (s.StartsWith("seed=")) seed = ulong.Parse(s.Substring(5));
                else if (s.StartsWith("only=")) only = s.Substring(5);
                else if (s.StartsWith("md=")) md = s.Substring(3);
                else if (s == "edges=0") edges = false;
                else if (s == "mx=1") mxTest = true;
                else if (s == "nan=1") nan = true;
                else if (s == "canary=1") canary = true;
                else if (s == "bench=1") bench = true;
                else if (s.StartsWith("twin=")) twinN = long.Parse(s.Substring(5));
                else { Console.Error.WriteLine("x64rt fpu: unknown argument " + s); return 98; }
            }
            if (!Environment.Is64BitProcess || RuntimeInformation.ProcessArchitecture != Architecture.X64 || !OperatingSystem.IsWindows()) { Console.Error.WriteLine("x64rt fpu: needs Windows x64"); return 97; }
            Func<Ref> mk = real != null ? () => new Real(real) : () => new Twin();
            Console.WriteLine($"x64rt fpu: reference = {(real != null ? "the REAL I386 of " + real.Location : "the twin of I386.Fpu.cs (shim)")}; n={n} per family, threads={threads}, seed={seed}, edges={(edges ? 1 : 0)}");
            DefineForms();
            foreach (var f in Forms)
            {
                (f.Inline, f.Instr, f.Bytes) = Measure(f.Emit);
                for (int v = 0; v < Variants.Length; v++) f.Fn[v] = Build(Variants[v], f.Emit);
                f.FnMx = Build(Variants[0], f.Emit, true);
            }
            Console.WriteLine($"x64rt fpu: {Forms.Count} forms x {Variants.Length} register sets compiled, {_codeUsed} bytes of code");
            foreach (var v in Variants) Console.WriteLine("  " + v.Name);
            long diffs = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();

            if (twinN > 0 && real != null) diffs += TwinCheck(real, twinN, seed);
            if (nan) NanOrder(mk);
            if (canary) diffs += Canary(mk, seed);
            if (bench) { Bench(mk); return 0; }

            var families = Forms.Select(f => f.Family).Distinct().ToArray();
            var total = new Stat[Forms.Count]; for (int i = 0; i < total.Length; i++) total[i] = new Stat();
            foreach (string fam in families)
            {
                var fs = Forms.Where(f => f.Family == fam && (only == null || f.Family.Contains(only) || f.Name.Contains(only, StringComparison.OrdinalIgnoreCase))).ToArray();
                if (fs.Length == 0) continue;
                var t0 = sw.Elapsed;
                var workers = new Worker[threads];
                var th = new Thread[threads];
                for (int t = 0; t < threads; t++)
                {
                    int t_ = t;
                    th[t] = new Thread(() =>
                    {
                        var w = new Worker(mk()); workers[t_] = w;
                        var g = new Rng(seed * 1000003 + (ulong)t_ * 7919 + (ulong)fam.GetHashCode(StringComparison.Ordinal));
                        if (edges) for (int k = t_; k < fs.Length; k += threads) for (int v = 0; v < Variants.Length; v++) { if (fs.Length > 60 && v != k % Variants.Length) continue; w.Variant = v; Edges(w, fs[k], ref g); }
                        RandomRun(w, fs, n / threads, ref g);
                    }, 16 << 20);
                    th[t].Start();
                }
                foreach (var t in th) t.Join();
                var fsum = new Stat();
                foreach (var w in workers)
                    for (int i = 0; i < total.Length; i++)
                    {
                        var a = w.S[i]; var b = total[i];
                        b.Vec += a.Vec; b.Fast += a.Fast; b.Slow += a.Slow; b.Plain += a.Plain; b.PlainSlow += a.PlainSlow; b.Diff += a.Diff; b.Declined += a.Declined;
                        fsum.Vec += a.Vec; fsum.Fast += a.Fast; fsum.Slow += a.Slow; fsum.Plain += a.Plain; fsum.PlainSlow += a.PlainSlow; fsum.Diff += a.Diff;
                    }
                diffs += fsum.Diff;
                Console.WriteLine($"FAMILY {fam}: forms {fs.Length}, vectors {fsum.Vec}, native {fsum.Fast} ({100.0 * fsum.Fast / Math.Max(1, fsum.Vec):F1}%), slow {fsum.Slow}, plain {fsum.Plain} (slow on plain {fsum.PlainSlow}), DIFFERENCES {fsum.Diff}, {(sw.Elapsed - t0).TotalSeconds:F0} s");
            }

            if (mxTest) diffs += MxcsrTest(mk, seed, Math.Min(n, 20_000_000));

            // the table, by row
            var rows = Forms.GroupBy(f => (f.Family, f.Row)).Select(gr => new
            {
                gr.Key.Family, gr.Key.Row, Forms = gr.Count(), InlMin = gr.Min(f => f.Inline), InlMax = gr.Max(f => f.Inline), InstrMin = gr.Min(f => f.Instr), InstrMax = gr.Max(f => f.Instr), BytesMin = gr.Min(f => f.Bytes), BytesMax = gr.Max(f => f.Bytes),
                Vec = gr.Sum(f => total[f.Index].Vec), Fast = gr.Sum(f => total[f.Index].Fast), Plain = gr.Sum(f => total[f.Index].Plain), PlainSlow = gr.Sum(f => total[f.Index].PlainSlow), Diff = gr.Sum(f => total[f.Index].Diff),
            }).ToArray();
            var sbm = new System.Text.StringBuilder();
            sbm.AppendLine("| family | recipe | forms | straight-line instr | all instr | bytes | vectors | native % | plain vectors (slow) | differences |");
            sbm.AppendLine("|---|---|---|---|---|---|---|---|---|---|");
            foreach (var r in rows)
                sbm.AppendLine($"| {r.Family} | {r.Row} | {r.Forms} | {(r.InlMin == r.InlMax ? r.InlMin.ToString() : r.InlMin + "-" + r.InlMax)} | {(r.InstrMin == r.InstrMax ? r.InstrMin.ToString() : r.InstrMin + "-" + r.InstrMax)} | {(r.BytesMin == r.BytesMax ? r.BytesMin.ToString() : r.BytesMin + "-" + r.BytesMax)} | {r.Vec} | {100.0 * r.Fast / Math.Max(1, r.Vec):F1} | {r.Plain} ({r.PlainSlow}) | {r.Diff} |");
            Console.WriteLine(sbm.ToString());
            if (md != null) File.WriteAllText(md, sbm.ToString());
            Console.WriteLine($"x64rt fpu: TOTAL vectors {total.Sum(s => s.Vec)}, differences {diffs}, {sw.Elapsed.TotalSeconds:F0} s: {(diffs == 0 ? "PASS" : "FAIL")}");
            return (int)Math.Min(100, diffs);
        }

        /// <summary>bench=1: ns per x87 instruction of four short game-like sequences, native recipes (one native loop, the helper guard before
        /// every instruction) against the same operations on the reference model (its methods called one by one: no address translation,
        /// no decode, so it is a LOWER bound of today's helper path). Indicative only; run alone on the PC.</summary>
        private static void Bench(Func<Ref> mk)
        {
            const int B0 = 0x5A0, K = 20_000_000;
            var v = Variants[0];
            var seqs = new (string Name, int N, Action<Env> Native, Action<Ref, float[], double[], int[]> Model)[]
            {
                ("dot2: FLD m32, FMUL m32, FLD m32, FMUL m32, FADDP ST(1), FSTP m32", 6,
                    e => { G(e); e.F.FldMem(X64FpuMem.M32Real, e.At(B0), e.Slow); G(e); e.F.ArithMem(X64FpuMem.M32Real, 1, e.At(B0 + 4), e.Slow); G(e); e.F.FldMem(X64FpuMem.M32Real, e.At(B0 + 8), e.Slow);
                           G(e); e.F.ArithMem(X64FpuMem.M32Real, 1, e.At(B0 + 12), e.Slow); G(e); e.F.ArithReg(6, 0, 1, e.Slow); G(e); e.F.FstMem(X64FpuMem.M32Real, e.Out0M, true, e.Slow); },
                    (r, f, d, n) => { r.FPush(f[0]); r.FxArith(1, f[1]); r.FPush(f[2]); r.FxArith(1, f[3]); r.FpuReg(6, 0, 1); if (r.FStVal32(out uint b)) { n[4] = (int)b; r.FPop(); } }),
                ("int: FILD m32, FMUL m64, FISTP m32", 3,
                    e => { G(e); e.F.FldMem(X64FpuMem.M32Int, e.At(B0 + 16), e.Slow); G(e); e.F.ArithMem(X64FpuMem.M64Real, 1, e.At(B0 + 24), e.Slow); G(e); e.F.FistMem(32, e.Out0M, true, e.Slow); },
                    (r, f, d, n) => { r.LongToExt(n[0], out ulong m, out ushort se); r.FPushRaw(m, se); r.FxArith(1, d[0]); if (r.FIntVal(32, out long q)) { n[4] = (int)q; r.FPop(); } }),
                ("cmp: FLD m32, FCOMP m32, FNSTSW AX", 3,
                    e => { G(e); e.F.FldMem(X64FpuMem.M32Real, e.At(B0), e.Slow); G(e); e.F.ArithMem(X64FpuMem.M32Real, 3, e.At(B0 + 4), e.Slow); e.F.Guard(e.Slow, false); e.F.Fnstsw(e.R.D); e.A.MovMR(8, e.Out0M, e.R.D); },
                    (r, f, d, n) => { r.FPush(f[0]); r.FxArith(3, f[1]); n[4] = (int)r.Status; }),
                ("xch: FLD m32, FLD m32, FXCH ST(1), FSUBP ST(1), FSTP m32", 5,
                    e => { G(e); e.F.FldMem(X64FpuMem.M32Real, e.At(B0), e.Slow); G(e); e.F.FldMem(X64FpuMem.M32Real, e.At(B0 + 4), e.Slow); G(e); e.F.Fxch(1, false, e.Slow); G(e); e.F.ArithReg(6, 5, 1, e.Slow); G(e); e.F.FstMem(X64FpuMem.M32Real, e.Out0M, true, e.Slow); },
                    (r, f, d, n) => { r.FPush(f[0]); r.FPush(f[1]); r.FpuReg(1, 1, 1); r.FpuReg(6, 5, 1); if (r.FStVal32(out uint b)) { n[4] = (int)b; r.FPop(); } }),
                ("xch, cache swapped: the same with Fxch(swapCache: true)", 5,
                    e => { G(e); e.F.FldMem(X64FpuMem.M32Real, e.At(B0), e.Slow); G(e); e.F.FldMem(X64FpuMem.M32Real, e.At(B0 + 4), e.Slow); G(e); e.F.Fxch(1, true, e.Slow); G(e); e.F.ArithReg(6, 5, 1, e.Slow); G(e); e.F.FstMem(X64FpuMem.M32Real, e.Out0M, true, e.Slow); },
                    (r, f, d, n) => { r.FPush(f[0]); r.FPush(f[1]); r.FpuReg(1, 1, 1); r.FpuReg(6, 5, 1); if (r.FStVal32(out uint b)) { n[4] = (int)b; r.FPop(); } }),
            };
            static void G(Env e) => e.F.Guard(e.Slow);
            float[] fv = { 1.25f, 3.5f, -0.75f, 2.125f }; double[] dv = { 0.3333333333333333 }; int[] nv = { 123457, 0, 0, 0, 0 };
            byte* c = (byte*)NativeMemory.AlignedAlloc(CtxSize, 64);
            Console.WriteLine($"BENCH ({K} loops x 5 runs each; ns per x87 instruction: min / median / max). Model = {mk().GetType().Name}");
            foreach (var q in seqs)
            {
                nint fn = Build(v, e =>
                {
                    int top = e.A.NewLabel();
                    e.A.MovRM(4, X64R.RSI, e.At(EaIn));
                    e.A.Bind(top);
                    q.Native(e);
                    e.A.DecR(4, X64R.RSI); e.A.Jcc(X64Cc.NE, top);
                });
                var tn = new double[5]; var tm = new double[5]; ulong outN = 0; int outM = 0; int exit = 0;
                for (int rep = 0; rep < 5; rep++)
                {
                    new Span<byte>(c, CtxSize).Clear();
                    *(int*)(c + v.L.Empty) = 0xff; *(uint*)(c + v.L.Fcw) = 0x37f; *(uint*)(c + v.L.Cr0) = 0x80000031;
                    for (int i = 0; i < 4; i++) *(float*)(c + B0 + 4 * i) = fv[i];
                    *(int*)(c + B0 + 16) = nv[0]; *(double*)(c + B0 + 24) = dv[0]; *(uint*)(c + EaIn) = K;
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    ((delegate* unmanaged<byte*, void>)fn)(c);
                    tn[rep] = sw.Elapsed.TotalMilliseconds * 1e6 / ((double)K * q.N); outN = *(ulong*)(c + Out0); exit = *(int*)(c + Exit);
                    Ref r = mk(); r.Empty = 0xff; r.Top = 0; r.Fcw = 0x37f; r.Fsw = 0; r.Cr0 = 0x80000031;
                    sw.Restart();
                    for (int k = 0; k < K; k++) q.Model(r, fv, dv, nv);
                    tm[rep] = sw.Elapsed.TotalMilliseconds * 1e6 / ((double)K * q.N); outM = nv[4];
                }
                Array.Sort(tn); Array.Sort(tm);
                Console.WriteLine($"BENCH {q.Name}: native {tn[0]:F2} / {tn[2]:F2} / {tn[4]:F2} ns, model {tm[0]:F2} / {tm[2]:F2} / {tm[4]:F2} ns, ratio {tm[2] / tn[2]:F2}x; exit {exit}, results {(uint)outN:X8} / {(uint)outM:X8} {((uint)outN == (uint)outM && exit == 0 ? "equal" : "DIFFERENT")}");
            }
            NativeMemory.AlignedFree(c);
        }

        /// <summary>The driver's own check: ten deliberately wrong recipes, each of which must be caught.</summary>
        private static long Canary(Func<Ref> mk, ulong seed)
        {
            string[] what = { "", "FSUBR computes a - b", "ExtToDouble rounds ties away", "ExtToLong rounds ties up", "the compare leaves C1", "DoubleToExt denormal exponent off by one", "SetSt leaves the valid-tag override",
                "m32int not through a float", "masked invalid FIST does not set IE", "infinite / NaN results stored natively", "a cache miss does not store the double" };
            long missed = 0;
            var all = Forms.ToArray();
            for (int k = 1; k < what.Length; k++)
            {
                X64FpuRecipes.TestMutant = k;
                var keep = all.Select(f => (nint[])f.Fn.Clone()).ToArray();
                foreach (var f in all) for (int v = 0; v < Variants.Length; v++) f.Fn[v] = Build(Variants[v], f.Emit);
                X64FpuRecipes.TestMutant = 0;
                var w = new Worker(mk()) { ExpectDiffs = true };
                var g = new Rng(seed + 99);
                RandomRun(w, all, 3_000_000, ref g);
                long d = w.S.Sum(s => s.Diff);
                Console.WriteLine($"CANARY {k} ({what[k]}): differences {d} in 3000000 vectors: {(d > 0 ? "caught" : "MISSED")}");
                if (d == 0) missed++;
                for (int i = 0; i < all.Length; i++) all[i].Fn = keep[i];
            }
            return missed;
        }

        /// <summary>The twin against the real I386, operation by operation on the same random stream.</summary>
        private static long TwinCheck(Assembly real, long n, ulong seed)
        {
            Ref a = new Twin(), b = new Real(real);
            var g = new Rng(seed + 77); long bad = 0; var io = default(Io); var io2 = default(Io);
            for (long k = 0; k < n; k++)
            {
                if ((k & 3) == 0)
                {
                    Randomise(ref g, a); if ((g.Next() & 3) == 0) MakePlain(ref g, a);
                    Array.Copy(a.Fm, b.Fm, 8); Array.Copy(a.Fe, b.Fe, 8); b.Empty = a.Empty; b.Top = a.Top; b.TagValid = a.TagValid; b.Fcw = a.Fcw; b.Fsw = a.Fsw; b.Cr0 = a.Cr0 | 0x20;
                    a.Cr0 |= 0x20;   // (CR0.NE set: the real FRaise would call Ferr, which is null here anyway)
                }
                Form f = Forms[g.Int(Forms.Count)];
                GenIo(ref g, f.Gen, ref io); io.Exp0 = io.Exp1 = Sentinel; io2 = io;
                f.Ref(a, ref io); f.Ref(b, ref io2);
                bool same = io.Exp0 == io2.Exp0 && io.Exp1 == io2.Exp1 && a.Empty == b.Empty && a.Top == b.Top && a.TagValid == b.TagValid && a.Fcw == b.Fcw && a.Fsw == b.Fsw;
                for (int i = 0; i < 8 && same; i++) same = a.Fm[i] == b.Fm[i] && a.Fe[i] == b.Fe[i];
                if (!same)
                {
                    if (bad++ < 10) { Console.WriteLine($"TWIN DIFF {f.Name} in {io.In0:X16} {io.In1:X16} out {io.Exp0:X16}/{io2.Exp0:X16}"); Console.WriteLine("   twin " + Dump(a)); Console.WriteLine("   real " + Dump(b)); }
                    Array.Copy(b.Fm, a.Fm, 8); Array.Copy(b.Fe, a.Fe, 8); a.Empty = b.Empty; a.Top = b.Top; a.TagValid = b.TagValid; a.Fcw = b.Fcw; a.Fsw = b.Fsw;
                }
            }
            Console.WriteLine($"TWIN vs REAL: {n} operations over {Forms.Count} forms, differences {bad}");
            return bad;
        }

        /// <summary>Which NaN survives in the reference when both operands are NaNs (it is whatever RyuJIT made of "a + b"): printed, not judged.
        /// The recipes send every NaN to slow, so they do not depend on it.</summary>
        private static void NanOrder(Func<Ref> mk)
        {
            Ref r = mk();
            ulong qa = 0x7ff8000000000aaa, qb = 0xfff8000000000bbb, sa = 0x7ff0000000000aaa, sb = 0xfff0000000000bbb;
            Console.WriteLine("NAN ORDER (ST(0) = A, the other operand = B; payloads AAA / BBB; q = quiet, s = signalling). Result payload per form:");
            foreach (var (na, nb, tag) in new[] { (qa, qb, "qA,qB"), (sa, sb, "sA,sB"), (qa, sb, "qA,sB"), (sa, qb, "sA,qB") })
            {
                var sbd = new System.Text.StringBuilder($"  {tag}:");
                foreach (int reg in new[] { 0, 1, 4, 5, 6, 7 })
                {
                    string Res(Action op)
                    {
                        r.Top = 0; r.Empty = 0; r.TagValid = 0; r.Fcw = 0x37f; r.Fsw = 0; r.Cr0 = 0x31;
                        Twin.SDoubleToExt(D(na), out r.Fm[0], out r.Fe[0]); r.Fm[0] = (r.Fm[0] & ~(1UL << 62)) | ((na >> 51) & 1) << 62;   // keep the signalling bit in the register
                        Twin.SDoubleToExt(D(nb), out r.Fm[1], out r.Fe[1]); r.Fm[1] = (r.Fm[1] & ~(1UL << 62)) | ((nb >> 51) & 1) << 62;
                        op();
                        ulong m = r.Fm[0]; return ((m >> 11) & 0xfff) == 0xaaa ? "A" : ((m >> 11) & 0xfff) == 0xbbb ? "B" : "?" + m.ToString("X");
                    }
                    sbd.Append($" /{reg} mem={Res(() => r.FxArith(reg, D(nb)))} reg={Res(() => r.FpuReg(0, reg, 1))} rev={Res(() => { r.FpuReg(4, reg, 1); (r.Fm[0], r.Fm[1]) = (r.Fm[1], r.Fm[0]); })}");
                }
                Console.WriteLine(sbd.ToString());
            }
        }

        /// <summary>MXCSR: the recipes under sticky status bits (must be identical), and under each non-default control setting (the
        /// differences are the counter-examples: why the control bits must be 0x1F80).</summary>
        private static long MxcsrTest(Func<Ref> mk, ulong seed, long n)
        {
            long fails = 0;
            var fs = Forms.Where(f => f.Family is "arith-reg" or "arith-mem" or "store" or "load" or "compare" || f.Name == "FSQRT").ToArray();
            foreach (var (mxcsr, name, mustMatch) in new[] { (0x1F80u, "default", true), (0x1FBFu, "default + all six sticky status bits", true), (0x3F80u, "round down", false), (0x5F80u, "round up", false), (0x7F80u, "chop", false), (0x9F80u, "flush to zero", false), (0x1FC0u, "denormals are zero", false) })
            {
                var w = new Worker(mk()) { MxVal = mxcsr, ExpectDiffs = !mustMatch };
                var g = new Rng(seed + 4242);
                RandomRun(w, fs, n, ref g, true);
                long d = w.S.Sum(s => s.Diff), v = w.S.Sum(s => s.Vec);
                Console.WriteLine($"MXCSR {mxcsr:X4} ({name}): vectors {v}, differences {d}{(mustMatch ? d == 0 ? " (identical: PASS)" : " FAIL" : " (counter-examples; expected > 0)")}, control bits changed by a recipe: {w.MxCtlChanged}");
                if (mustMatch) fails += d;
                fails += w.MxCtlChanged;
                if (!mustMatch && d > 0)
                {
                    var worst = fs.Select(f => (f.Row, w.S[f.Index].Diff)).GroupBy(x => x.Row).Select(x => (x.Key, x.Sum(y => y.Diff))).OrderByDescending(x => x.Item2).Take(4);
                    Console.WriteLine("    most affected: " + string.Join("; ", worst.Select(x => $"{x.Key} {x.Item2}")));
                }
            }
            return fails;
        }
    }
}
