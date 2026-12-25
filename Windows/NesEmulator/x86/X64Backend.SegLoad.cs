// x64 sprint, lane K1 (2026-12-24): the native MOV Sreg replay routine, BENCH STAGE (test K1 of reports/NAT-PLAN.md).
// X86_X64SEGLOAD=1 (default off: no line of this file runs, the emitted code is as before). Needs X86_X64LIVESEG=1, X86_X64SEGPART=1 and
// X86_X64SEL (in X86_X64REACH=1); refused loudly without them.
//
// The routine replays a segment load that C# has already done. It reads the 8 descriptor bytes from guest RAM through the SUPERVISOR
// read tag (ReadDesc translates with cpl 0), compares them, the selector and CPL with a 64-entry table (one bank per kind: data
// registers, SS), and copies what C# computed: selector, base, limit, flags (the record's SpIn copy), base / span / lo and the usable
// bits (the live-segment record), the selector copy (SxSel). It writes no managed state: a dirty mask says which registers moved, and
// SegLdFold, at the one return from native code, copies them to SegSel / SegBase / SegLimit / SegFlags and moves SegGen.
// Everything is a function of the key (SetSegDesc, JSegOk, JSegRdOk, JSegSpan, JSegLo in protected mode, not VM86), the descriptor bytes
// are compared on EVERY load, so a write to the GDT / LDT needs no invalidation. The accessed bit is part of the compared bytes and is
// otherwise ignored, as the C# path does outside strict mode. The null selector goes the same way (SetSeg reads descriptor 0).
// Not eligible (C# does it, counted): real mode, VM86, paging off, strict mode, a data breakpoint, a masked address bus.
//
// X86_X64SEGLDMUT=n (TEST ONLY): 1 the descriptor's second word is not compared, 2 CPL is not in the key, 3 the current CPL's read tag
// instead of the supervisor's, 4 the record's span is not copied, 5 SegGen does not move in the fold, 6 no table-limit test, 7 the
// selector is not compared, 8 the fold leaves the flags out, 9 the usable bits are not updated, 10 SS: the stack mask is not updated,
// 11 MOV r, Sreg keeps reading the managed SegSel array (X86_X64DOS=sr), which is behind until the fold: the defect --x86link test tab-seg found,
// 12 the native x87 forms store the operand segment's selector (FDS) from that array too (program k1-seg).

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    /// <summary>For --x86link segldtest [steps] [seed]. 0 pass, 3 fail, 90 refused.</summary>
    public static int SegLdSelfTest(long steps, int seed) { if (BackendX64() is not X64Backend be) { Console.Error.WriteLine("x64 segload self-test: the x64 back end is not available"); return 90; } return be.SegLdTestRun(steps, seed); }
    /// <summary>For the bench: hits (X86_X64COUNT only), misses, fills, folds, segments folded.</summary>
    public static long[] SegLdStats() => X64Backend.SegLdNow();

    private sealed unsafe partial class X64Backend
    {
        internal static readonly int SegLdMut = int.TryParse(Environment.GetEnvironmentVariable("X86_X64SEGLDMUT"), out int slm) ? slm : 0;
        internal static readonly bool SegLdOn = SegLdSay();
        private static bool SegLdSay()
        {
            string? v = Environment.GetEnvironmentVariable("X86_X64SEGLOAD");
            if (v is null or "" or "0") return false;
            if (v != "1") throw new InvalidOperationException($"X86_X64SEGLOAD: unknown value '{v}' (1)");
            if (!LiveSegOn || SegPart != 1 || !ReachSelOn || !MemNativeOk || RunsOn)
            { Console.Error.WriteLine("x86 x64 backend: X86_X64SEGLOAD=1 REFUSED: it needs X86_X64LIVESEG=1, X86_X64SEGPART=1, X86_X64REACH=1 (or SEL), the default TLB tags and no X86_X64RUNS; native segment loads stay OFF in this process"); return false; }
            Console.Error.WriteLine("x86 x64 backend: X86_X64SEGLOAD=1: MOV DS / ES / FS / GS natively through a descriptor replay table (lane K1, bench stage)");
            if (SegLdMut != 0) Console.Error.WriteLine($"*** x86 x64 backend: X86_X64SEGLDMUT={SegLdMut}: a PLANTED DEFECT is active in the native segment load (test only): results are WRONG by design ***");
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { var n = SegLdNow(); Console.Error.WriteLine($"x86 x64 segload: sites {SegLdSites}, native hits {(CountOn ? n[0].ToString() : "(X86_X64COUNT)")}, misses {n[1]} (filled {n[2]}), folds {n[3]} with {n[4]} segments{SegLdWhyLine()}"); };
            return true;
        }

        // the record's extra part (lane Mem's record, made longer and 64-byte aligned when the switch is on)
        internal const int SlOfs = (SpSize + 63) & ~63, SlElig = SlOfs, SlDirty = SlOfs + 4, SlGdtB = SlOfs + 8, SlGdtL = SlOfs + 12, SlLdtB = SlOfs + 16, SlLdtL = SlOfs + 20,
            SlCpl = SlOfs + 24, SlSel = SlOfs + 28, SlTag = SlOfs + 32, SlTab = SlOfs + 64, SlEnt = 64, SlN = 64, SlSize = SlTab + 2 * SlN * SlEnt;
        // an entry: +0 the descriptor (8), +8 key = selector | CPL << 16 | 1 << 31, +16 sel base limit flags, +32 span, +36 lo, +40 usable (write, read: 0 / ~0 each), +48 stack mask
        internal static readonly long* SegLdCnt = (long*)NativeMemory.AllocZeroed(64);
        internal static long SegLdMiss, SegLdFill, SegLdFolds, SegLdFoldSegs, SegLdSites;
        internal static long[] SegLdNow() => new[] { SegLdCnt[0], SegLdMiss, SegLdFill, SegLdFolds, SegLdFoldSegs };
        internal static int SegLdIx(uint sel) => (int)((sel >> 3 ^ sel >> 9) & (SlN - 1));   // (the index lane NAT-B counted the hit rates with)

        /// <summary>From MemSegSync (every native entry, after every helper / step): what may change outside native code only.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void SegLdSync(I386 cpu, byte* r)
        {
            uint cr0 = cpu.Cr0;
            *(uint*)(r + SlElig) = (cr0 & (CR0_PG | 1)) == (CR0_PG | 1) && (cpu._h.Flags & VM) == 0 && !cpu._strict && !cpu._dbData && cpu._amask == 0xffffffffu ? 1u : 0u;
            *(uint*)(r + SlGdtB) = cpu.GdtBase; *(uint*)(r + SlGdtL) = cpu.GdtLimit;
            *(uint*)(r + SlLdtB) = cpu.SegBase[SEG_LDT]; *(uint*)(r + SlLdtL) = cpu.SegLimit[SEG_LDT];
            *(uint*)(r + SlCpl) = (uint)cpu.Cpl << 16 | 0x80000000u;
            *(nint*)(r + SlTag) = (nint)(cpu._tlbTag + (SegLdMut == 3 && cpu.Cpl == 3 ? 2 * TlbSize : 0));
        }

        /// <summary>After every return from native code, before anything in C# reads a segment register.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void SegLdFold(I386 cpu, byte* h) { byte* r = *(byte**)(h + XSeg); if (r != null && *(uint*)(r + SlDirty) != 0) SegLdFoldGo(cpu, r); }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SegLdFoldGo(I386 cpu, byte* r)
        {
            uint d = *(uint*)(r + SlDirty); *(uint*)(r + SlDirty) = 0;
            uint[] sel = cpu.SegSel, bas = cpu.SegBase, lim = cpu.SegLimit, fl = cpu.SegFlags; bool ch = false; SegLdFolds++;
            for (; d != 0; d &= d - 1)
            {
                int s = System.Numerics.BitOperations.TrailingZeroCount(d); uint* q = (uint*)(r + SpIn + 16 * s); SegLdFoldSegs++;
                if (s == SEG_SS && SegLdMut != 10) cpu.SpMask = cpu._spm = *(uint*)(r + SrSpm);
                if (sel[s] == q[0] && bas[s] == q[1] && lim[s] == q[2] && fl[s] == q[3]) continue;
                sel[s] = q[0]; bas[s] = q[1]; lim[s] = q[2]; if (SegLdMut != 8) fl[s] = q[3]; ch = true;
            }
            if (!ch || SegLdMut == 5) return;
            bool cur = *(uint*)(r + SrGen) == cpu.SegGen;                                       // (current at every native entry: the record already holds the new values, so it stays current)
            cpu.SegGen++;
            if (cur) *(uint*)(r + SrGen) = cpu.SegGen;
        }

        /// <summary>After C# has done the load of segment register s: keep it (the CPU's registers hold SetSegDesc's results).</summary>
        internal static void SegLdKeep(I386 cpu, byte* r, int s)
        {
            if (*(uint*)(r + SlElig) == 0) return;
            uint sel = cpu.SegSel[s], off = sel & ~7u, bas = (sel & 4) != 0 ? cpu.SegBase[SEG_LDT] : cpu.GdtBase, lim = (sel & 4) != 0 ? cpu.SegLimit[SEG_LDT] : cpu.GdtLimit, la = bas + off, lp = la >> 12;
            if (off + 7 > lim || (la & 0xfff) > 0xff8) return;
            int e = (int)(lp & (TlbSize - 1));
            if (cpu._tlbTag[e] != lp) return;                                                    // (the C# load translated it just now; not plain RAM: no tag, never native)
            uint pa = cpu._tlbXaddr[e] ^ la;
            byte* t = r + SlTab + (s == SEG_SS ? SlN * SlEnt : 0) + SegLdIx(sel) * SlEnt;
            *(ulong*)t = *(ulong*)((byte*)cpu._h.Mem + pa); *(uint*)(t + 8) = sel | (uint)cpu.Cpl << 16 | 0x80000000u;
            *(uint*)(t + 16) = sel; *(uint*)(t + 20) = cpu.SegBase[s]; *(uint*)(t + 24) = cpu.SegLimit[s]; *(uint*)(t + 28) = cpu.SegFlags[s];
            *(uint*)(t + 32) = cpu.JSegSpan(s); *(uint*)(t + 36) = cpu.JSegLo(s);
            *(uint*)(t + 40) = cpu.JSegOk(s) ? ~0u : 0; *(uint*)(t + 44) = cpu.JSegRdOk(s) ? ~0u : 0; *(uint*)(t + 48) = cpu.SpMask;
            SegLdFill++;
        }

        /// <summary>Misses by reason (X86_X64COUNT): the line empty, another selector there, the same selector with another descriptor, with another CPL, none of these (no supervisor read tag, not eligible).</summary>
        internal static readonly long[] SegLdWhy = new long[5];
        private static readonly Dictionary<uint, long> _segLdSel = new();
        private static void SegLdWhyMiss(I386 cpu, byte* r, int s)
        {
            uint sel = cpu.SegSel[s], key = sel | (uint)cpu.Cpl << 16 | 0x80000000u; byte* t = r + SlTab + SegLdIx(sel) * SlEnt; uint k = *(uint*)(t + 8);
            uint lim = (*(uint*)t & 0xffff) | (*(uint*)(t + 4) & 0xf0000);
            int w = k == 0 ? 0 : (k & 0xffff) != sel ? 1 : *(uint*)(t + 20) != cpu.SegBase[s] || *(uint*)(t + 28) != cpu.SegFlags[s] || (cpu.SegFlags[s] & 0x8000) == 0 && lim != cpu.SegLimit[s] ? 2 : k != key ? 3 : 4;
            SegLdWhy[w]++; uint pk = sel << 16 | (w == 1 ? k & 0xffff : (uint)w); _segLdSel[pk] = _segLdSel.GetValueOrDefault(pk) + 1;
        }
        internal static string SegLdWhyLine() => !CountOn ? "" : $"; misses by reason: line empty {SegLdWhy[0]}, another selector {SegLdWhy[1]}, descriptor changed {SegLdWhy[2]}, CPL {SegLdWhy[3]}, no tag / other {SegLdWhy[4]}; top (selector:what was there or the reason): " + string.Join(" ", _segLdSel.OrderByDescending(x => x.Value).Take(12).Select(x => $"{x.Key >> 16:X}:{x.Key & 0xffff:X}={x.Value}"));

        private const int HidSegLd = 67;
        /// <summary>The miss: today's helper, then the table is filled.</summary>
        private static int HSegLd(I386 cpu, BlockInfo b, int k, ref long cyc)
        {
            SegLdMiss++;
            int rc = HSrMov(cpu, b, k, ref cyc);
            if (rc == HFail) return rc;
            if (CountOn) SegLdWhyMiss(cpu, *(byte**)((byte*)cpu._hAddr + XSeg), b.Ins(k).Reg);
            SegLdKeep(cpu, *(byte**)((byte*)cpu._hAddr + XSeg), b.Ins(k).Reg);
            return rc;
        }

        private readonly nint[] _segLdStub = new nint[6]; private readonly object _segLdLock = new();
        /// <summary>The routine for one segment register. In: T0 = the selector (zero-extended 16 bits). Out: ZF set = done; clear = not done and
        /// nothing guest-visible changed. Clobbers T0..T3 and the host flags.</summary>
        private nint SegLdStub(int s)
        {
            if (_segLdStub[s] != 0) return _segLdStub[s];
            lock (_segLdLock)
            {
                if (_segLdStub[s] != 0) return _segLdStub[s];
                const X64R t0 = X64Map.T0, r = X64Map.T1, t2 = X64Map.T2, t3 = X64Map.T3;
                var a = new X64Asm(); int no = a.NewLabel(); X64M R(int o) => new(r, o);
                int bank = SlTab + (s == SEG_SS ? SlN * SlEnt : 0); long bits = 1L << s | 1L << 32 + s;
                a.MovRM(8, r, St(XSeg)); a.AluMI(X64Alu.Cmp, 4, R(SlElig), 0); a.Jcc(X64Cc.E, no);
                a.MovMR(4, R(SlSel), t0);
                a.MovRR(4, t3, t0); a.AluRI(X64Alu.And, 4, t3, 4);                                  // the table: GDT / LDT
                a.MovRR(4, t2, t0); a.AluRI(X64Alu.Or, 4, t2, 7);                                   // the offset of the descriptor's last byte
                if (SegLdMut != 6) { a.AluRM(X64Alu.Cmp, 4, t2, new X64M(r, t3, 2, SlGdtL)); a.Jcc(X64Cc.A, no); }
                a.AluRM(X64Alu.Add, 4, t2, new X64M(r, t3, 2, SlGdtB)); a.AluRI(X64Alu.Sub, 4, t2, 7);
                a.MovRR(4, t0, t2); a.AluRI(X64Alu.And, 4, t0, 0xfff); a.AluRI(X64Alu.Cmp, 4, t0, 0xff8); a.Jcc(X64Cc.A, no);   // all of it on one page
                a.MovRR(4, t0, t2); a.ShiftRI(X64Sh.Shr, 4, t0, 12); a.MovRR(4, t3, t0); a.AluRI(X64Alu.And, 4, t3, TlbSize - 1);
                a.MovRM(8, r, R(SlTag)); a.AluRM(X64Alu.Cmp, 4, t0, new X64M(r, t3, 4)); a.Jcc(X64Cc.NE, no);   // the supervisor read tag
                a.MovRM(8, r, St(XTlbX)); a.AluRM(X64Alu.Xor, 4, t2, new X64M(r, t3, 4));
                a.MovRM(8, t2, new X64M(X64Map.Mem, t2, 1));                                          // both words of the descriptor
                a.MovRM(8, r, St(XSeg)); a.MovRM(4, t0, R(SlSel));
                a.MovRR(4, t3, t0); a.ShiftRI(X64Sh.Shr, 4, t3, 6); a.AluRR(X64Alu.Xor, 4, t3, t0); a.ShiftRI(X64Sh.Shr, 4, t3, 3); a.AluRI(X64Alu.And, 4, t3, SlN - 1); a.ShiftRI(X64Sh.Shl, 4, t3, 6);
                a.Lea(8, t3, new X64M(r, t3, 1, bank));
                a.AluRM(X64Alu.Cmp, SegLdMut == 1 ? 4 : 8, t2, new X64M(t3)); a.Jcc(X64Cc.NE, no);
                a.AluRM(X64Alu.Or, 4, t0, R(SlCpl));
                if (SegLdMut == 2) { a.AluRM(X64Alu.Xor, 4, t0, new X64M(t3, 8)); a.TestRI(4, t0, unchecked((int)0x8000ffff)); }
                else if (SegLdMut == 7) { a.AluRM(X64Alu.Xor, 4, t0, new X64M(t3, 8)); a.TestRI(4, t0, unchecked((int)0xffff0000)); }
                else a.AluRM(X64Alu.Cmp, 4, t0, new X64M(t3, 8));
                a.Jcc(X64Cc.NE, no);
                // the commit: nothing below can fail
                a.MovRM(8, t0, new X64M(t3, 16)); a.MovMR(8, R(SpIn + 16 * s), t0); a.MovMR(4, R(SxSel + 4 * s), t0); a.ShiftRI(X64Sh.Shr, 8, t0, 32); a.MovMR(4, R(SrBase + 4 * s), t0);
                a.MovRM(8, t2, new X64M(t3, 24)); a.MovMR(8, R(SpIn + 16 * s + 8), t2);
                a.MovRM(8, t0, new X64M(t3, 32)); if (SegLdMut != 4) a.MovMR(4, R(SrSpan + 4 * s), t0); a.ShiftRI(X64Sh.Shr, 8, t0, 32); a.MovMR(4, R(SrLo + 4 * s), t0);
                if (s == SEG_SS && SegLdMut != 10) { a.MovRM(4, t0, new X64M(t3, 48)); a.MovMR(4, R(SrSpm), t0); }
                a.MovRM(8, t2, new X64M(t3, 40)); a.MovRM(8, t0, R(SrOk)); a.AluRR(X64Alu.Xor, 8, t2, t0); a.MovRI64(t3, bits); a.AluRR(X64Alu.And, 8, t2, t3); a.AluRR(X64Alu.Xor, 8, t0, t2);   // (SrOk, SrRd: neighbours)
                if (SegLdMut != 9) a.MovMR(8, R(SrOk), t0);
                a.AluMI(X64Alu.Or, 4, R(SlDirty), 1 << s);
                if (CountOn) { a.MovRI64(t2, (long)SegLdCnt); a.IncM(8, new X64M(t2)); }
                a.AluRR(X64Alu.Cmp, 4, r, r); a.Ret();
                a.Bind(no); a.TestRR(8, X64R.RSP, X64R.RSP); a.Ret();
                nint at = _rt!.Install(a, out string? why);
                if (at == 0) throw new InvalidOperationException("x64 segload: the routine could not be installed: " + why);
                return _segLdStub[s] = at;
            }
        }

        internal sealed partial class Ctx
        {
            /// <summary>MOV Sreg (DS / ES / FS / GS) through the routine. False: not taken (the caller uses the helper).</summary>
            internal bool SegLdSite()
            {
                if (R.C16 || !R.Pg) return false;
                if (Mem) { if (!MemCan(E.Seg) || !MemOperand(2, false, out var m)) return false; A.MovzxRM(4, T0, 2, m); }
                else A.MovzxRR(4, T0, 2, G(E.Rm));
                int s = E.Reg, hit = A.NewLabel(), leave = A.NewLabel(), after = A.NewLabel(); var sp = R.Spec;
                Interlocked.Increment(ref SegLdSites);
                A.CallTo(Be.SegLdStub(s)); A.Jcc(X64Cc.E, hit);
                A.LeaRip(X64Map.ExitArg0, after); A.MovRI(4, X64Map.ExitArg1, K | HidSegLd << 16); A.MovRI(4, X64Map.ExitCode, XC_HELPER); A.JmpTo(Rt.ExitStub);
                bool spec = sp != null && (sp.Mask >> s & 1) != 0;
                if (spec) { A.Bind(leave); Commit(); LeaveCode(NextRel); }
                A.Bind(hit);
                if (spec)
                {   // the region holds this segment's values as constants: the very same, or out after the instruction (HSrMov's HLeave)
                    A.MovRM(8, T1, St(XSeg));
                    A.TestMI(4, new X64M(T1, SrOk), 1 << s); A.Jcc(X64Cc.E, leave);
                    A.AluMI(X64Alu.Cmp, 4, new X64M(T1, SrBase + 4 * s), unchecked((int)sp!.Base[s])); A.Jcc(X64Cc.NE, leave);
                    A.AluMI(X64Alu.Cmp, 4, new X64M(T1, SrSpan + 4 * s), unchecked((int)sp.Span[s])); A.Jcc(X64Cc.NE, leave);
                    A.AluMI(X64Alu.Cmp, 4, new X64M(T1, SrLo + 4 * s), unchecked((int)sp.Lo[s])); A.Jcc(X64Cc.NE, leave);
                }
                Edge(Pe, true); bool fell = Fell;
                A.Bind(after);                                                                    // (the miss comes back here: the dispatcher counted the clock and the step)
                Known = Kn.None;
                if (!fell) { if (InRegion(Pe, out int j) && Join[j]) A.Jmp(B[j]); else LeaveCode(NextRel); }
                Ended = true; Fell = fell;
                return true;
            }
        }

        // ================================================================================================================ the directed test
        /// <summary>A random walk: descriptors of every type in a GDT and an LDT (some off the end of the table, some on another page, accessed bit
        /// clear and set), written while the table holds them; every register; CPL 0..3; selectors with every RPL; paging tags dropped now
        /// and then. CPU a: the routine, and on a miss the C# load + SegLdKeep. CPU b: only LoadSegChecked. After every step the four
        /// arrays, SpMask, "SegGen moved exactly when something changed" and the whole live-segment record must agree.</summary>
        internal int SegLdTestRun(long steps, int seed)
        {
            if (!SegLdOn) { Console.Error.WriteLine("x64 segload self-test: REFUSED: it needs X86_X64SEGLOAD=1 and its switches"); return 90; }
            var rt = _rt!; var rng = new Random(seed != 0 ? seed : 20261224);
            var a = new I386(CpuModel.PentiumII, 0x100000, new MtBus()); var b = new I386(CpuModel.PentiumII, 0x100000, new MtBus());
            const uint gdt = 0x5000, ldtPa = 0x9000, ldt = 0x40000 + 0xf00, pd = 0x1000, pt = 0x2000; const int gN = 40, lN = 48;   // (the LDT crosses a page: linear 40F00..41080 -> 9F00.., A080)
            void W32(I386 c, uint at, uint v) => BitConverter.TryWriteBytes(c.Mem.AsSpan((int)at), v);
            foreach (var c in new[] { a, b })
            {
                c.ResetPm(0x1000);
                W32(c, pd, pt | 7); for (uint i = 0; i < 256; i++) W32(c, pt + i * 4, i << 12 | 3);          // supervisor pages: only a cpl 0 translation may read the tables
                W32(c, pt + 0x40 * 4, ldtPa | 3); W32(c, pt + 0x41 * 4, ldtPa + 0x1000 | 3);
                c.GdtBase = gdt; c.GdtLimit = gN * 8 - 1; c.SegBase[SEG_LDT] = ldt; c.SegLimit[SEG_LDT] = lN * 8 - 1; c.Cr3 = pd; c.Cr0 |= CR0_PG; c.TlbClear(); c._spm = c.SpMask;
            }
            uint LdtPa(uint o) => ldtPa + 0xf00 + o;
            void Desc(bool l, int i, ulong v) { uint pa = l ? LdtPa((uint)i * 8) : gdt + (uint)i * 8; foreach (var c in new[] { a, b }) { W32(c, pa, (uint)v); W32(c, pa + 4, (uint)(v >> 32)); } }
            ulong Rnd()
            {
                uint lim = rng.Next(5) switch { 0 => 0xfffffu, 1 => 0, 2 => (uint)rng.Next(8), 3 => 0xffff, _ => (uint)rng.Next(0x100000) }, bas = rng.Next(3) == 0 ? 0 : (uint)rng.NextInt64(1L << 32);
                uint acc = rng.Next(12) == 0 ? (uint)rng.Next(256) : 0x90u | (rng.Next(4) != 0 ? 3u : (uint)rng.Next(4)) << 5 | (rng.Next(3) != 0 ? 2u | (uint)rng.Next(2) : (uint)rng.Next(16)), fl = (uint)rng.Next(16);
                return (ulong)(lim & 0xffff | bas << 16) | (ulong)((bas >> 16 & 0xff) | acc << 8 | (lim >> 16 & 15) << 16 | fl << 20 | (bas & 0xff000000)) << 32;
            }
            for (int i = 0; i < gN; i++) Desc(false, i, rng.Next(4) == 0 && i == 0 ? 0 : Rnd());
            for (int i = 0; i < lN; i++) Desc(true, i, Rnd());
            byte* h = (byte*)a._hAddr; uint* arg = (uint*)NativeMemory.AllocZeroed(16);
            FirstEntry(a, h);
            var call = new nint[6];
            for (int s = 0; s < 6; s++)
            {
                if (s == SEG_CS) continue;
                var x = new X64Asm(); int bad = x.NewLabel();
                x.MovRI64(X64Map.T0, (long)arg); x.MovRM(4, X64Map.T0, new X64M(X64Map.T0)); x.CallTo(SegLdStub(s)); x.Jcc(X64Cc.NE, bad);
                x.MovRI(4, X64Map.ExitCode, 1); x.JmpTo(rt.ExitStub); x.Bind(bad); x.MovRI(4, X64Map.ExitCode, 7); x.JmpTo(rt.ExitStub);
                call[s] = rt.Install(x, out string? why); if (call[s] == 0) { Console.Error.WriteLine("x64 segload self-test: the caller could not be installed: " + why); return 90; }
            }
            long hits = 0, miss = 0, fault = 0, bad0 = 0, writes = 0, accClr = 0, nulls = 0; var perSeg = new long[6]; byte* t = stackalloc byte[SrSize]; int lastSel = 8, lastI = 0; bool lastL = false;
            for (long i = 0; i < steps && bad0 < 8; i++)
            {
                int what = rng.Next(100);
                if (what < 3) { lastL = rng.Next(2) == 0; lastI = rng.Next(lastL ? lN : gN); Desc(lastL, lastI, Rnd()); writes++; }
                else if (what < 6)
                {   // one bit of a descriptor in use (often the accessed bit, often the last one loaded)
                    bool l = (lastSel & 4) != 0; int ix = lastSel >> 3; if (ix < (l ? lN : gN)) { uint pa = l ? LdtPa((uint)ix * 8) : gdt + (uint)ix * 8; ulong v = BitConverter.ToUInt64(a.Mem, (int)pa); Desc(l, ix, v ^ 1UL << (rng.Next(3) == 0 ? 40 : rng.Next(64))); writes++; }
                }
                else if (what < 10) { a.Cpl = b.Cpl = rng.Next(3) != 0 ? 3 : rng.Next(4); }
                else if (what < 12) { a.TlbClear(); b.TlbClear(); }
                else if (what < 13) { uint lm = (uint)(rng.Next(gN / 2, gN + 1) * 8 - 1 - rng.Next(2)); a.GdtLimit = b.GdtLimit = lm; }
                else if (what < 14) { uint lm = (uint)(rng.Next(lN / 2, lN + 1) * 8 - 1 - rng.Next(2)); a.SegLimit[SEG_LDT] = b.SegLimit[SEG_LDT] = lm; }
                int sel = rng.Next(4) == 0 ? lastSel & ~3 | rng.Next(4) : rng.Next(12) == 0 ? rng.Next(4) : rng.Next(2) == 0 ? (3 + rng.Next(10)) << 3 | 3 | rng.Next(2) << 2 : rng.Next(40) == 0 ? rng.Next(0x10000) : rng.Next(Math.Max(gN, lN)) << 3 | rng.Next(8);
                int sg = rng.Next(5); if (sg >= SEG_CS) sg++;
                if (sg == SEG_SS && rng.Next(2) == 0) { sel = sel & ~3 | a.Cpl; }
                lastSel = sel; a._spm = a.SpMask; b._spm = b.SpMask;
                *(nint*)(h + XTlbR) = (nint)(a._tlbTag + (a.Cpl == 3 ? 2 * TlbSize : 0)); *(uint*)(h + XIpD) = 0; *(long*)(h + XCycle) = 0; *(int*)(h + XSteps) = 1 << 20;
                ReachSync(a, h); byte* r = *(byte**)(h + XSeg);
                uint ga = a.SegGen, gb = b.SegGen; arg[0] = (uint)sel;
                X64ExitRec rec = default; int rc = rt.EnterFast(h, call[sg], &rec);
                SegLdFold(a, h);
                bool okA = true, hit = rc == 1;
                if (!hit)
                {
                    if (a.SegGen != ga) { bad0++; Console.Error.WriteLine($"x64 segload self-test: step {i}: a miss changed the segment state"); }
                    miss++; okA = a.LoadSegChecked(sg, (uint)sel); if (okA) { SegLdKeep(a, r, sg); if (sg == SEG_SS) a._spm = a.SpMask; } else { fault++; a.Excno = 0; a.Excerr = 0; }
                    ReachSync(a, h);
                }
                else { hits++; perSeg[sg]++; if ((sel & ~3) == 0) nulls++; else if ((a.SegFlags[sg] & 1) == 0) accClr++; }
                bool okB = b.LoadSegChecked(sg, (uint)sel); if (okB && sg == SEG_SS) b._spm = b.SpMask; if (!okB) { b.Excno = 0; b.Excerr = 0; }
                bool same = okA == okB && a.SpMask == b.SpMask && a._spm == b._spm && (a.SegGen != ga) == (b.SegGen != gb);
                for (int s = 0; s < 6; s++) same &= a.SegSel[s] == b.SegSel[s] && a.SegBase[s] == b.SegBase[s] && a.SegLimit[s] == b.SegLimit[s] && a.SegFlags[s] == b.SegFlags[s];
                uint ok = 0, rd = 0; for (int s = 0; s < 6; s++) MemSegOne(b, t, s, ref ok, ref rd);
                bool rs = *(uint*)(r + SrOk) == ok && *(uint*)(r + SrRd) == rd && *(uint*)(r + SrSpm) == b._spm && *(uint*)(r + SrGen) == a.SegGen && new ReadOnlySpan<byte>(r + SrBase, 72).SequenceEqual(new ReadOnlySpan<byte>(t + SrBase, 72));
                for (int s = 0; s < 6; s++) rs &= *(uint*)(r + SxSel + 4 * s) == b.SegSel[s] && *(uint*)(r + SpIn + 16 * s) == b.SegSel[s] && *(uint*)(r + SpIn + 16 * s + 12) == b.SegFlags[s];
                if (!same || !rs) { bad0++; Console.Error.WriteLine($"x64 segload self-test: step {i}: seg {sg} selector {sel:X4} CPL {a.Cpl} {(hit ? "HIT" : "miss")}: C# loads {okB}, the routine {okA}; registers same {same}, record same {rs}"); }
            }
            bool pass = bad0 == 0 && hits > steps / 12 && accClr > 0 && nulls > 0 && perSeg[SEG_SS] > 0;
            Console.WriteLine($"x64 segload self-test: {steps} steps, seed {seed}: hits {hits} (ES {perSeg[0]} SS {perSeg[SEG_SS]} DS {perSeg[SEG_DS]} FS {perSeg[SEG_FS]} GS {perSeg[SEG_GS]}; null {nulls}, accessed bit clear {accClr}), misses {miss} (faults {fault}), descriptor writes {writes}; differences {bad0}; SEGLDMUT={SegLdMut}: {(pass ? "PASS" : "FAIL")}");
            return pass ? 0 : 3;
        }
    }
}
