// x64 megasprint, lane L7 (2026-12-22): the PROVEN x87 recipes of lane R-FPU, as the product uses them (X64Backend.Fpu.cs).
// This is tools/x64rt/recipes/FpuRecipes.cs @ 28a57dbe, the namespace NesEmulator.X86 part (X64FpuLayout, X64FpuRegs, X64FpuMem,
// X64FpuRecipes), with ONE change: the five arrays (_fm, _fe, _fd, _fdM, _fdE) are addressed from X64FpuLayout.ArrBase and the scalars
// from X64FpuLayout.Base (in the product the scalars are fields of the CPU object and the arrays are pinned arrays elsewhere; lane
// R-FPU's driver used one block for both). Every array operand already went through X64FpuLayout.A, so only that method and the
// constructor's register check changed; no instruction sequence did. The proof (20,242,868,800 vectors against the real interpreter, 0
// differences) is reports/R-FPU.md; the driver stays in tools/x64rt with its own copy. Keep the two in step: a change here must be made
// there and re-run (x64rt fpu), or the other way round.
//
// THE CONTRACT OF EVERY RECIPE: see the tool's file header (check first, commit after; `slow` only before any guest-visible write; MXCSR
// control bits 1F80h; RCX is the shift count; Flush() emits the deferred out-of-line parts).

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86
{
    /// <summary>Where the x87 state is: [Base + displacement]. Arrays are in the core's own shapes: _fm ulong[8], _fe ushort[8], _fd double[8],
    /// _fdM ulong[8], _fdE ushort[8]; the scalars are 4 bytes each (_fempty, _ftop, _ftagValid, _fcw, _fsw, _fip, _fcs, _fdp, _fds, _fop, Cr0).</summary>
    internal sealed class X64FpuLayout
    {
        public X64R Base;
        /// <summary>(lane L7) The base register of the five arrays: Fm / Fe / Fd / FdM / FdE are displacements from it.</summary>
        public X64R ArrBase;
        public int Fm, Fe, Fd, FdM, FdE, Empty, Top, TagValid, Fcw, Fsw, Fip, Fcs, Fdp, Fds, Fop, Cr0;
        public X64M F(int off) => new(Base, off);
        public X64M A(int off, X64R index, int scale) => new(ArrBase, index, scale, off);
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
                if (g[i] == RCX || g[i] == X64R.RSP || g[i] == layout.Base || g[i] == layout.ArrBase) throw new ArgumentException("x64 fpu: scratch register " + g[i] + " is rcx / rsp / the base");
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
