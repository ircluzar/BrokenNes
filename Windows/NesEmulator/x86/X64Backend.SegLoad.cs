// x64 sprint, lane SEGLOAD (2026-12-25; first version: lane K1, 2026-12-24): native segment loads.
// X86_X64SEGLOAD=1 (default off: no line of this file runs, the emitted code is as before). Needs X86_X64LIVESEG=1, X86_X64SEGPART=1 and
// X86_X64REACH=1 (its parts SEL and FWAIT: the record's selectors and CPL); refused loudly without them, and with X86_X64RUNS / X86_X64RUN=gc.
//
// FORMS. MOV DS / ES / FS / GS, r/m16 (DK_SRMOV; a miss takes lane Mem's helper HSrMov). Decoder-only forms, decoded by lane S3's
// ReachDecode: MOV SS, r/m16, POP Sreg (07 17 1F, 0F A1, 0F A9), LES LDS LSS LFS LGS (C4 C5, 0F B2 B4 B5); a miss is an interpreter
// step with the reason SegLd. In both cases the load C# has done is then kept in the table. 32-bit code with paging on only.
//
// THE ROUTINE replays a load that C# has already done. It reads the 8 descriptor bytes from guest RAM through the SUPERVISOR read tag
// (ReadDesc translates with cpl 0), compares them, the selector and the CPL with a 64-entry table (one bank per kind: data registers,
// SS), and copies what C# computed: selector, base, limit, flags (the record's SpIn copy), base / span / lo and the usable bits (the
// live-segment record), the selector copy (SxSel). It writes no managed segment state: a dirty mask says which registers moved, and
// SegLdFold, at the one return from native code, copies them to SegSel / SegBase / SegLimit / SegFlags and moves SegGen.
// Everything is a function of the key (LoadSegChecked, SetSegDesc, JSegOk, JSegRdOk, JSegSpan, JSegLo in protected mode, not VM86), and
// the descriptor bytes are compared on EVERY load, so a write to the GDT / LDT, by the guest or by a device, needs no invalidation. A
// load that faults is never kept, so a hit cannot fault. The accessed bit is part of the compared bytes and is otherwise ignored, as
// the C# path does outside strict mode. The null selector goes the same way (SetSeg reads descriptor 0); SS never holds it.
// GDTR, CR3, CR0.WP and the LDT's base and limit are read from the CPU object itself (lane L7's handle slot) and its pinned arrays:
// nothing to keep in step, no work at a native entry.
//
// THE WALK. When the TLB slot of the descriptor's page holds another page (Age of Empires: the LDT's page 80003 and page C0003 share a slot,
// 234 times a frame), C# would walk the page tables. An 8-entry table remembers the walk C# has done: CR3 and WP, the two entries'
// addresses and values, with both accessed bits set. When all of it is still so, the walk's result is known and it writes nothing to
// memory; the routine, once the load is certain, writes the TLB slot exactly as TlbRefill + TranslateLpgno(read, cpl 0) would.
//
// WHO READS A SEGMENT REGISTER IN NATIVE CODE (audit, 2026-12-25). From the record, which the routine keeps current: live memory operands and
// stack forms (Mem), MOV r/m, Sreg and PUSH Sreg (Reach), spec gates (Gate), the x87 operand selector FDS (Fpu; was the pinned SegSel). From
// the pinned arrays: SegLimit[CS] and SegBase[CS] (Flow, Dos): CS is never loaded here. MOV r, Sreg of X86_X64DOS=sr read the pinned
// SegSel: with this switch on, lane S3's form is used instead. FCS (Fpu) reads SegSel[CS]. Everything else is C# after the fold.
//
// X86_X64SEGLDMUT=n (TEST ONLY): 1 the descriptor's second word is not compared, 2 CPL is not in the key, 3 the current CPL's read tag
// instead of the supervisor's, 4 the record's span is not copied, 5 SegGen does not move in the fold, 6 no table-limit test, 7 the
// selector is not compared, 8 the fold leaves the flags out, 9 the usable bits are not updated, 10 SS: the stack mask is not updated,
// 11 MOV r, Sreg keeps reading the managed SegSel array (X86_X64DOS=sr), 12 so do the native x87 forms (FDS). The walk: 13 the PTE is not
// compared, 14 the PDE is not, 15 CR3 is not, 16 CR0.WP is not, 17 the slot keeps the old page's other tags, 18 the slot is not written,
// 19 the slot's PTE address is not written, 20 its permission is not. The forms: 21 MOV SS / POP SS without the extra step, 22 POP Sreg
// leaves ESP, 23 POP Sreg moves ESP before the load is certain, 24 Lxx writes the register before the load is certain, 25 Lxx r16 writes 32 bits, 26 a
// changed specialised segment does not leave the region, 27 nor does a changed stack mask, 28 a memory operand's clock unit is missing,
// 29 no test of the mode (PE, VM). From the review (REV-SEGLOAD): 41 SS uses the data bank, 42 GS is not marked dirty, 43 SxSel not updated, 44 the slot
// already holds the page, 45 a descriptor over a page end, 46 a walk kept without accessed bits, 47 the leave test without span / lo, 48 the fold loses the
// limit, 50 the LDT's limit from the GDT, 51 the walk's PTE without its accessed bit, 52 a far pointer's selector not guarded, 53 no fold at a step exit,
// 54 a step that failed is kept. The seams of join W7: 60 no fold at the exit of an access whose TLB tag is missing (REFILL's sites: a refused try then interprets
// with the old segment registers), 61 this lane's first field (the selector) lies on
// FORMS7's SyCpl.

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
            if (string.Equals(Environment.GetEnvironmentVariable("X86_X64WX"), "flip", StringComparison.OrdinalIgnoreCase))
            { Console.Error.WriteLine("x86 x64 backend: X86_X64SEGLOAD=1 REFUSED with X86_X64WX=flip: that mode runs native code with garbage collection allowed, and the routine reads the CPU object, which may then move under it; native segment loads stay OFF in this process"); return false; }
            if (LinkCfg.AnySpec)
            { Console.Error.WriteLine("x86 x64 backend: X86_X64SEGLOAD=1 REFUSED with X86_X64LINK=anyspec / every: its chains hold only while no segment register changes inside native code; native segment loads stay OFF in this process"); return false; }
            if (!LiveSegOn || SegPart != 1 || !ReachSelOn || !ReachFwaitOn || !MemNativeOk || RunsOn || RunGc || FpuHelperOnly)
            { Console.Error.WriteLine("x86 x64 backend: X86_X64SEGLOAD=1 REFUSED: it needs X86_X64LIVESEG=1, X86_X64SEGPART=1, X86_X64REACH=1 (or SEL and FWAIT), the default TLB tags, native x87, no X86_X64RUNS and no X86_X64RUN=gc; native segment loads stay OFF in this process"); return false; }
            Console.Error.WriteLine($"x86 x64 backend: X86_X64SEGLOAD=1: segment loads natively through a descriptor replay table: MOV DS / ES / FS / GS{(ReachOn ? ", MOV SS, POP Sreg, LDS / LES / LFS / LGS / LSS" : " (X86_X64FORMS is off: no other form)")}");
            if (SegLdMut != 0) Console.Error.WriteLine($"*** x86 x64 backend: X86_X64SEGLDMUT={SegLdMut}: a PLANTED DEFECT is active in the native segment load (test only): results are WRONG by design ***");
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { var n = SegLdNow(); Console.Error.WriteLine($"x86 x64 segload: sites {SegLdSites} (MOV SS {SegLdFormSites[0]}, POP Sreg {SegLdFormSites[1]}, Lxx {SegLdFormSites[2]}), native hits {(CountOn ? $"{n[0]} (of them with a page walk {SegLdCnt[1]}; left the region for a changed segment {SegLdCnt[2]})" : "(X86_X64COUNT)")}, misses {n[1]} (filled {n[2]}), folds {n[3]} with {n[4]} segments{SegLdWhyLine()}"); };
            return true;
        }

        // the record's extra part (lane Mem's record, made longer and 64-byte aligned when the switch is on). SlSlot: the address of the slot
        // that holds the CPU object's address; SlLimP / SlBasP: of SegLimit[LDT] / SegBase[LDT]; SlTag: the supervisor read tags; SlLpP / SlLookP /
        // SlPpteP: _tlbLpgno / _tlbLookup / _tlbPpte. All fixed for the CPU's life (SegLdInit). The rest is the routine's scratch.
        // SlFrom: where the other lanes' fields end (join W7: lane FORMS7's SyCpl / SyIntr start at SpSize, so SySize).
        internal const int SlFrom = SySize, SlOfs = (SlFrom + 63) & ~63, SlSel = SlOfs, SlDirty = SlOfs + 4, SlSlot = SlOfs + 8, SlLimP = SlOfs + 16, SlBasP = SlOfs + 24, SlTag = SlOfs + 32, SlLpP = SlOfs + 40, SlLookP = SlOfs + 48, SlPpteP = SlOfs + 56,
            SlLa = SlOfs + 64, SlIx = SlOfs + 68, SlWalkAt = SlOfs + 72, SlWalk = SlOfs + 128, SlWalkN = 8, SlTab = SlWalk + 32 * SlWalkN, SlEnt = 64, SlN = 64, SlSize = SlTab + 2 * SlN * SlEnt;
        // an entry: +0 the descriptor (8), +8 selector | 1 << 31, +12 CPL, +16 sel base limit flags, +32 span, +36 lo, +40 usable (write, read: 0 / ~0 each), +48 stack mask
        // a walk:   +0 the linear page, +4 CR3 | WP | 2, +8 the PDE's address, +12 its value, +16 the PTE's address, +20 its value, +24 xaddr, +28 the permission index
        /// <summary>Native counters (X86_X64COUNT): [0] hits, [1] of them with a page walk, [2] region left because a specialised segment changed.</summary>
        internal static readonly long* SegLdCnt = (long*)NativeMemory.AllocZeroed(64);
        internal static long SegLdMiss, SegLdFill, SegLdFolds, SegLdFoldSegs, SegLdSites;
        internal static readonly long[] SegLdFormSites = new long[3];
        internal static long[] SegLdNow() => new[] { SegLdCnt[0], SegLdMiss, SegLdFill, SegLdFolds, SegLdFoldSegs };
        internal static int SegLdIx(uint sel) => (int)((sel >> 3 ^ sel >> 9) & (SlN - 1));   // (the index lane NAT-B counted the hit rates with)

        private sealed class SegLdPin { public GCHandle Lp, Look; public int OGdtB, OGdtL, OCr3; public bool Ok; ~SegLdPin() { if (Lp.IsAllocated) Lp.Free(); if (Look.IsAllocated) Look.Free(); } }
        private static readonly ConditionalWeakTable<I386, SegLdPin> _segLdPins = new();
        /// <summary>This CPU's pins, and whether the routine may be used for it at all (strict mode, a masked address bus, no CPU object address: never).</summary>
        private static SegLdPin SegLdPinOf(I386 cpu) => _segLdPins.GetValue(cpu, c =>
        {
            var p = new SegLdPin { Lp = GCHandle.Alloc(c._tlbLpgno, GCHandleType.Pinned), Look = GCHandle.Alloc(c._tlbLookup, GCHandleType.Pinned) };
            var fp = _fpuPins.GetValue(c, MakePin);
            p.Ok = fp.Why == null && !c._strict && c._amask == 0xffffffffu && !c._old && !c._sx;
            if (p.Ok)
            {   // (byte offsets inside one object do not change when the collector moves it)
                p.OGdtB = _oCr0 + (int)Unsafe.ByteOffset(ref c.Cr0, ref c.GdtBase); p.OGdtL = _oCr0 + (int)Unsafe.ByteOffset(ref c.Cr0, ref c.GdtLimit); p.OCr3 = _oCr0 + (int)Unsafe.ByteOffset(ref c.Cr0, ref c.Cr3);
            }
            return p;
        });
        /// <summary>From MemSegSync, when a CPU's record is new.</summary>
        private static void SegLdInit(I386 cpu, byte* r)
        {
            var p = SegLdPinOf(cpu); if (!p.Ok) return;
            *(nint*)(r + SlSlot) = _fpuPins.GetValue(cpu, MakePin).Slot;
            *(nint*)(r + SlLimP) = FlowCsLimitAt(cpu) + 4 * (SEG_LDT - SEG_CS); *(nint*)(r + SlBasP) = FlowCsBaseAt(cpu) + 4 * (SEG_LDT - SEG_CS);
            *(nint*)(r + SlTag) = (nint)cpu._tlbTag; *(nint*)(r + SlLpP) = p.Lp.AddrOfPinnedObject(); *(nint*)(r + SlLookP) = p.Look.AddrOfPinnedObject(); *(nint*)(r + SlPpteP) = PtePtr(cpu);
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
                sel[s] = q[0]; bas[s] = q[1]; if (SegLdMut != 48) lim[s] = q[2]; if (SegLdMut != 8) fl[s] = q[3]; ch = true;
            }
            if (!ch || SegLdMut == 5) return;
            bool cur = *(uint*)(r + SrGen) == cpu.SegGen;                                       // (current at every native entry: the record already holds the new values, so it stays current)
            cpu.SegGen++;
            if (cur) *(uint*)(r + SrGen) = cpu.SegGen;
        }

        /// <summary>After C# has done the load of segment register s: keep it (the CPU's registers hold SetSegDesc's results).</summary>
        internal static void SegLdKeep(I386 cpu, byte* r, int s)
        {
            if (r == null || *(nint*)(r + SlSlot) == 0 || (cpu.Cr0 & (CR0_PG | 1)) != (CR0_PG | 1) || (cpu._h.Flags & VM) != 0 || cpu._dbData) return;
            uint sel = cpu.SegSel[s], off = sel & ~7u, bas = (sel & 4) != 0 ? cpu.SegBase[SEG_LDT] : cpu.GdtBase, lim = (sel & 4) != 0 ? cpu.SegLimit[SEG_LDT] : cpu.GdtLimit, la = bas + off, lp = la >> 12;
            if (off + 7 > lim || (la & 0xfff) > 0xff8 && SegLdMut != 45) return;
            int e = (int)(lp & (TlbSize - 1));
            if (cpu._tlbTag[e] != lp) return;                                                    // (the C# load translated it just now; not plain RAM: no tag, never native)
            uint pa = cpu._tlbXaddr[e] ^ la;
            byte* t = r + SlTab + (s == SEG_SS && SegLdMut != 41 ? SlN * SlEnt : 0) + SegLdIx(sel) * SlEnt;
            *(ulong*)t = *(ulong*)((byte*)cpu._h.Mem + pa); *(uint*)(t + 8) = sel | 0x80000000u; *(uint*)(t + 12) = (uint)cpu.Cpl;
            *(uint*)(t + 16) = sel; *(uint*)(t + 20) = cpu.SegBase[s]; *(uint*)(t + 24) = cpu.SegLimit[s]; *(uint*)(t + 28) = cpu.SegFlags[s];
            *(uint*)(t + 32) = cpu.JSegSpan(s); *(uint*)(t + 36) = cpu.JSegLo(s);
            *(uint*)(t + 40) = cpu.JSegOk(s) ? ~0u : 0; *(uint*)(t + 44) = cpu.JSegRdOk(s) ? ~0u : 0; *(uint*)(t + 48) = cpu.SpMask;
            SegLdFill++;
            SegLdWalkKeep(cpu, r, lp);
        }
        /// <summary>What TlbRefill would find for linear page lp now, when it would write nothing to memory (both accessed bits set) and the page is plain RAM.</summary>
        private static void SegLdWalkKeep(I386 cpu, byte* r, uint lp)
        {
            byte* w = r + SlWalk + (lp & (SlWalkN - 1)) * 32; byte* m = (byte*)cpu._h.Mem;
            uint wp = (cpu.Cr0 & CR0_WP) != 0 ? 1u : 0, dir = cpu.Cr3 & ~0xfffu, pdeAt = dir + (lp >> 10) * 4;
            *(uint*)(w + 4) = 0;
            if (lp < LoPages || PteDCache || PteDWatch || pdeAt > cpu.MemSize - 4) return;
            uint pde = *(uint*)(m + pdeAt); if ((pde & (SegLdMut == 46 ? 1u : 0x21)) != (SegLdMut == 46 ? 1u : 0x21)) return;
            uint pteAt = (pde & ~0xfffu) + (lp & 1023) * 4; if (pteAt > cpu.MemSize - 4) return;
            uint pte = *(uint*)(m + pteAt); if (SegLdMut == 46) pte &= ~0x20u; if ((pte & (SegLdMut == 46 ? 1u : 0x21)) != (SegLdMut == 46 ? 1u : 0x21) || !cpu.M8RamPg(pte & ~0xfffu)) return;
            *(uint*)w = lp; *(uint*)(w + 8) = pdeAt; *(uint*)(w + 12) = pde; *(uint*)(w + 16) = pteAt; *(uint*)(w + 20) = pte;
            *(uint*)(w + 24) = (pte & ~0xfffu) ^ (lp << 12); *(uint*)(w + 28) = wp * 4 + ((pte & pde) >> 1 & 3);
            *(uint*)(w + 4) = dir | wp | 2;
        }

        /// <summary>Misses by reason (X86_X64COUNT): the line empty, another selector there, the same selector with another descriptor, with another CPL, none of these.</summary>
        internal static readonly long[] SegLdWhy = new long[5];
        /// <summary>The state of the TLB slot of the descriptor's page at a miss: [0] the supervisor read tag is there, [1] only the user half's, [2] this page without a read tag, [3] empty, [4] another page.</summary>
        internal static readonly long[] SegLdTag = new long[5];
        private static readonly Dictionary<uint, long> _segLdSel = new();
        private static void SegLdTagWhy(I386 cpu, byte* r)
        {
            uint sel = *(uint*)(r + SlSel) & 0xffff, lp = ((sel & 4) != 0 ? cpu.SegBase[SEG_LDT] : cpu.GdtBase) + (sel & ~7u) >> 12; int e = (int)(lp & (TlbSize - 1));
            SegLdTag[cpu._tlbTag[e] == lp ? 0 : cpu._tlbTag[e + 2 * TlbSize] == lp ? 1 : cpu._tlbLpgno[e] == lp ? 2 : cpu._tlbLpgno[e] == 0xffffffff ? 3 : 4]++;
        }
        private static void SegLdWhyMiss(I386 cpu, byte* r, int s)
        {
            uint sel = cpu.SegSel[s]; byte* t = r + SlTab + (s == SEG_SS ? SlN * SlEnt : 0) + SegLdIx(sel) * SlEnt; uint k = *(uint*)(t + 8);
            uint lim = (*(uint*)t & 0xffff) | (*(uint*)(t + 4) & 0xf0000);
            int w = k == 0 ? 0 : (k & 0xffff) != sel ? 1 : *(uint*)(t + 20) != cpu.SegBase[s] || *(uint*)(t + 28) != cpu.SegFlags[s] || (cpu.SegFlags[s] & 0x8000) == 0 && lim != cpu.SegLimit[s] ? 2 : *(uint*)(t + 12) != (uint)cpu.Cpl ? 3 : 4;
            SegLdWhy[w]++; uint pk = sel << 16 | (w == 1 ? k & 0xffff : (uint)w); _segLdSel[pk] = _segLdSel.GetValueOrDefault(pk) + 1;
        }
        internal static string SegLdWhyLine() => !CountOn ? "" : $"; misses by reason: line empty {SegLdWhy[0]}, another selector {SegLdWhy[1]}, descriptor changed {SegLdWhy[2]}, CPL {SegLdWhy[3]}, other {SegLdWhy[4]}; the descriptor page's TLB slot at a miss: right {SegLdTag[0]}, user tag only {SegLdTag[1]}, no tag {SegLdTag[2]}, empty {SegLdTag[3]}, another page {SegLdTag[4]}; top (selector:what was there or the reason): " + string.Join(" ", _segLdSel.OrderByDescending(x => x.Value).Take(12).Select(x => $"{x.Key >> 16:X}:{x.Key & 0xffff:X}={x.Value}"));

        private const int HidSegLd = 67;
        /// <summary>The miss of a DK_SRMOV site: lane Mem's helper, then the table is filled.</summary>
        private static int HSegLd(I386 cpu, BlockInfo b, int k, ref long cyc)
        {
            byte* r = *(byte**)((byte*)cpu._hAddr + XSeg); int s = b.Ins(k).Reg;
            SegLdMiss++; if (CountOn) SegLdTagWhy(cpu, r);
            int rc = HSrMov(cpu, b, k, ref cyc);
            if (rc == HFail) return rc;
            if (CountOn) SegLdWhyMiss(cpu, r, s);
            SegLdKeep(cpu, r, s);
            return rc;
        }
        /// <summary>DISPATCHER HOOK (XC_STEP with the reason SegLd, after JInterp returned OK): the miss of a decoder-only form. The segment register comes from the region's copy of its code.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SegLdStepped(I386 cpu, BlockInfo bi, int k)
        {
            int len = bi.R.Ins[k].Len; Span<byte> b = stackalloc byte[16];
            if (len > 15 || !ReachBytes(bi.R, bi.R.Pas[k], len, b)) return;
            int p = 0; while (p < len && b[p] is 0x66 or 0x26 or 0x2e or 0x36 or 0x3e or 0x64 or 0x65) p++;
            int s = b[p] == 0x0f ? SegLdRegOf(0x0f00 | b[p + 1]) : SegLdRegOf(b[p]);
            if (s < 0) return;
            byte* r = *(byte**)((byte*)cpu._hAddr + XSeg);
            SegLdMiss++; if (CountOn) { *(uint*)(r + SlSel) = cpu.SegSel[s]; SegLdWhyMiss(cpu, r, s); }
            SegLdKeep(cpu, r, s);
        }
        /// <summary>The segment register a decoder-only form loads, by opcode (0F xx: 0Fxx), or -1. (8E here is MOV SS: the others have a Kind.)</summary>
        internal static int SegLdRegOf(int op) => op switch { 0x8e or 0x17 or 0x0fb2 => SEG_SS, 0x07 or 0xc4 => SEG_ES, 0x1f or 0xc5 => SEG_DS, 0x0fa1 or 0x0fb4 => SEG_FS, 0x0fa9 or 0x0fb5 => SEG_GS, _ => -1 };

        private readonly nint[] _segLdStub = new nint[6]; private readonly object _segLdLock = new();
        /// <summary>The routine for one segment register. In: T0 = the selector (zero-extended 16 bits). Out: ZF set = done; clear = not done and
        /// nothing guest-visible changed. Clobbers T0..T3 and the host flags. 0: no room in the arena (the caller does without).</summary>
        private nint SegLdStub(int s, I386 cpu)
        {
            nint got = Volatile.Read(ref _segLdStub[s]); if (got != 0) return got;
            var pin = SegLdPinOf(cpu);
            lock (_segLdLock)
            {
                if (_segLdStub[s] != 0) return _segLdStub[s];
                const X64R t0 = X64Map.T0, r = X64Map.T1, t2 = X64Map.T2, t3 = X64Map.T3;
                var a = new X64Asm(); int no = a.NewLabel(), evict = a.NewLabel(); X64M R(int o) => new(r, o);
                // protected mode and not VM86: the record's mode word (PE, VM << 1) is made current before every native entry, and native code changes
                // neither (MOV CR0, LMSW and IRET are interpreter steps). PG with PE clear is refused by a real CPU, not by MOV CR0 here: a real-mode load.
                a.MovRM(8, r, St(XSeg)); if (SegLdMut != 29) { a.AluMI(X64Alu.Cmp, 4, R(SrMode), 1); a.Jcc(X64Cc.NE, no); }
                a.MovMR(4, R(SlSel), t0); if (SegLdMut == 61) a.MovMR(4, R(SyCpl), t0);
                // t2 = the table's limit, t3 = its base: GDTR, or the LDT register when the selector's TI bit is set
                a.MovRM(8, t3, R(SlSlot)); a.MovRM(8, t3, new X64M(t3)); a.MovRM(4, t2, new X64M(t3, pin.OGdtL)); a.MovRM(4, t3, new X64M(t3, pin.OGdtB));
                a.TestRI(4, t0, 4);
                a.MovRM(8, r, R(SlLimP)); if (SegLdMut != 50) a.CmovRM(4, X64Cc.NE, t2, new X64M(r)); a.MovRM(8, r, St(XSeg)); a.MovRM(8, r, R(SlBasP)); a.CmovRM(4, X64Cc.NE, t3, new X64M(r));
                a.MovRR(4, r, t0); a.AluRI(X64Alu.Or, 4, r, 7);                                      // the offset of the descriptor's last byte
                if (SegLdMut != 6) { a.AluRR(X64Alu.Cmp, 4, r, t2); a.Jcc(X64Cc.A, no); }
                a.AluRI(X64Alu.And, 4, t0, 0xfff8); a.Lea(4, t2, new X64M(t3, t0, 1));                // la
                a.MovRR(4, t0, t2); a.AluRI(X64Alu.And, 4, t0, 0xfff); if (SegLdMut != 45) { a.AluRI(X64Alu.Cmp, 4, t0, 0xff8); a.Jcc(X64Cc.A, no); }   // all of it on one page
                a.MovRR(4, t0, t2); a.ShiftRI(X64Sh.Shr, 4, t0, 12); a.MovRR(4, t3, t0); a.AluRI(X64Alu.And, 4, t3, TlbSize - 1);
                if (SegLdMut == 3) a.MovRM(8, r, St(XTlbR)); else { a.MovRM(8, r, St(XSeg)); a.MovRM(8, r, R(SlTag)); }
                a.AluRM(X64Alu.Cmp, 4, t0, new X64M(r, t3, 4)); a.Jcc(X64Cc.NE, evict);               // the supervisor read tag
                a.MovRM(8, r, St(XTlbX)); a.AluRM(X64Alu.Xor, 4, t2, new X64M(r, t3, 4));
                a.MovRM(8, t2, new X64M(X64Map.Mem, t2, 1));                                          // both words of the descriptor
                SegLdBody(a, s, no); SegLdYes(a);

                a.Bind(evict);   // t0 = the page, t2 = la, t3 = the slot
                a.MovRM(8, r, St(XSeg)); a.MovMR(4, R(SlIx), t3); a.MovMR(4, R(SlLa), t2);
                a.MovRM(8, t2, R(SlLpP)); if (SegLdMut != 44) { a.AluRM(X64Alu.Cmp, 4, t0, new X64M(t2, t3, 4)); a.Jcc(X64Cc.E, no); }   // (the page is there, without the tag: C#)
                a.MovRR(4, t3, t0); a.AluRI(X64Alu.And, 4, t3, SlWalkN - 1); a.ShiftRI(X64Sh.Shl, 4, t3, 5); a.Lea(8, t3, new X64M(r, t3, 1, SlWalk));
                a.AluRM(X64Alu.Cmp, 4, t0, new X64M(t3)); a.Jcc(X64Cc.NE, no);
                a.MovRM(8, t2, R(SlSlot)); a.MovRM(8, t2, new X64M(t2)); a.MovRM(4, t0, new X64M(t2, _oCr0)); a.MovRM(4, t2, new X64M(t2, pin.OCr3));
                a.ShiftRI(X64Sh.Shr, 4, t0, 16); a.AluRI(X64Alu.And, 4, t0, 1); a.AluRI(X64Alu.And, 4, t2, ~0xfff); a.Lea(4, t0, new X64M(t0, t2, 1, 2));
                a.AluRM(X64Alu.Xor, 4, t0, new X64M(t3, 4)); if (SegLdMut == 15) a.AluRI(X64Alu.And, 4, t0, 1); else if (SegLdMut == 16) a.AluRI(X64Alu.And, 4, t0, ~1); a.TestRR(4, t0, t0); a.Jcc(X64Cc.NE, no);
                a.MovRM(4, t0, new X64M(t3, 8)); a.MovRM(4, t0, new X64M(X64Map.Mem, t0, 1)); if (SegLdMut != 14) { a.AluRM(X64Alu.Cmp, 4, t0, new X64M(t3, 12)); a.Jcc(X64Cc.NE, no); }
                a.MovRM(4, t0, new X64M(t3, 16)); a.MovRM(4, t0, new X64M(X64Map.Mem, t0, 1)); if (SegLdMut == 51) a.AluRI(X64Alu.Or, 4, t0, 0x20); if (SegLdMut != 13) { a.AluRM(X64Alu.Cmp, 4, t0, new X64M(t3, 20)); a.Jcc(X64Cc.NE, no); }
                a.MovMR(8, R(SlWalkAt), t3); a.MovRM(4, t2, R(SlLa)); a.AluRM(X64Alu.Xor, 4, t2, new X64M(t3, 24)); a.MovRM(8, t2, new X64M(X64Map.Mem, t2, 1));
                SegLdBody(a, s, no);
                if (SegLdMut != 18)
                {   // the load is done: the slot as TlbRefill and TranslateLpgno leave it
                    a.MovRM(8, t3, R(SlWalkAt)); a.MovRM(4, t2, R(SlIx));
                    void Put(X64M arr, int from) { a.MovRM(8, t0, arr); a.MovRM(4, r, new X64M(t3, from)); a.MovMR(4, new X64M(t0, t2, 4), r); }
                    Put(St(XTlbX), 24);
                    a.MovRM(8, r, St(XSeg)); Put(R(SlLpP), 0);
                    if (SegLdMut != 20) { a.MovRM(8, r, St(XSeg)); Put(R(SlLookP), 28); }
                    if (SegLdMut != 19) { a.MovRM(8, r, St(XSeg)); Put(R(SlPpteP), 16); }
                    a.MovRM(8, r, St(XSeg)); a.MovRM(8, t0, R(SlTag)); a.MovRM(4, r, new X64M(t3));
                    for (int i = 0; i < 8; i++) { var tg = new X64M(t0, t2, 4, i * TlbSize * 4); if (i is 0 or 4) a.MovMR(4, tg, r); else if (SegLdMut != 17) a.MovMI(4, tg, -1); }   // (page >= LoPages: SegLdWalkKeep)
                }
                if (CountOn) { a.MovRI64(t2, (long)(SegLdCnt + 1)); a.IncM(8, new X64M(t2)); }
                SegLdYes(a);
                a.Bind(no); a.TestRR(8, X64R.RSP, X64R.RSP); a.Ret();
                nint at = _rt!.Install(a, out string? why);
                if (at == 0) { if (!_segLdNoRoom) Console.Error.WriteLine($"x86 x64 segload: the routine could not be installed ({why}): these sites use the helper / the interpreter"); _segLdNoRoom = true; return 0; }
                Volatile.Write(ref _segLdStub[s], at);
                return at;
            }
        }
        private static bool _segLdNoRoom;
        private static void SegLdYes(X64Asm a) { a.AluRR(X64Alu.Cmp, 4, X64Map.T1, X64Map.T1); a.Ret(); }
        /// <summary>t2 = the descriptor. The table's test (-> no), then the commit: nothing in it can fail. Leaves r = the record.</summary>
        private static void SegLdBody(X64Asm a, int s, int no)
        {
            const X64R t0 = X64Map.T0, r = X64Map.T1, t2 = X64Map.T2, t3 = X64Map.T3;
            X64M R(int o) => new(r, o); int bank = SlTab + (s == SEG_SS && SegLdMut != 41 ? SlN * SlEnt : 0); long bits = 1L << s | 1L << 32 + s;
            a.MovRM(8, r, St(XSeg)); a.MovRM(4, t0, R(SlSel));
            a.MovRR(4, t3, t0); a.ShiftRI(X64Sh.Shr, 4, t3, 6); a.AluRR(X64Alu.Xor, 4, t3, t0); a.ShiftRI(X64Sh.Shr, 4, t3, 3); a.AluRI(X64Alu.And, 4, t3, SlN - 1); a.ShiftRI(X64Sh.Shl, 4, t3, 6);
            a.Lea(8, t3, new X64M(r, t3, 1, bank));
            a.AluRM(X64Alu.Cmp, SegLdMut == 1 ? 4 : 8, t2, new X64M(t3)); a.Jcc(X64Cc.NE, no);
            if (SegLdMut == 7) { a.AluMI(X64Alu.Cmp, 4, new X64M(t3, 8), 0); a.Jcc(X64Cc.E, no); }
            else { a.AluRI(X64Alu.Or, 4, t0, unchecked((int)0x80000000)); a.AluRM(X64Alu.Cmp, 4, t0, new X64M(t3, 8)); a.Jcc(X64Cc.NE, no); }
            if (SegLdMut != 2) { a.MovRM(4, t0, R(SxCpl)); a.AluRM(X64Alu.Cmp, 4, t0, new X64M(t3, 12)); a.Jcc(X64Cc.NE, no); }
            // the commit
            a.MovRM(8, t0, new X64M(t3, 16)); a.MovMR(8, R(SpIn + 16 * s), t0); if (SegLdMut != 43) a.MovMR(4, R(SxSel + 4 * s), t0); a.ShiftRI(X64Sh.Shr, 8, t0, 32); a.MovMR(4, R(SrBase + 4 * s), t0);
            a.MovRM(8, t2, new X64M(t3, 24)); a.MovMR(8, R(SpIn + 16 * s + 8), t2);
            a.MovRM(8, t0, new X64M(t3, 32)); if (SegLdMut != 4) a.MovMR(4, R(SrSpan + 4 * s), t0); a.ShiftRI(X64Sh.Shr, 8, t0, 32); a.MovMR(4, R(SrLo + 4 * s), t0);
            if (s == SEG_SS && SegLdMut != 10) { a.MovRM(4, t0, new X64M(t3, 48)); a.MovMR(4, R(SrSpm), t0); }
            a.MovRM(8, t2, new X64M(t3, 40)); a.MovRM(8, t0, R(SrOk)); a.AluRR(X64Alu.Xor, 8, t2, t0); a.MovRI64(t3, bits); a.AluRR(X64Alu.And, 8, t2, t3); a.AluRR(X64Alu.Xor, 8, t0, t2);   // (SrOk, SrRd: neighbours)
            if (SegLdMut != 9) a.MovMR(8, R(SrOk), t0);
            if (!(SegLdMut == 42 && s == SEG_GS)) a.AluMI(X64Alu.Or, 4, R(SlDirty), 1 << s);
            if (CountOn) { a.MovRI64(t2, (long)SegLdCnt); a.IncM(8, new X64M(t2)); }
        }

        internal sealed partial class Ctx
        {
            /// <summary>May this region load segments natively? (the CPU's kind, the region's mode, the routine for s: its address)</summary>
            private nint SegLdAt(int s) => R.C16 || !R.Pg || Cpu == null || Denied("segload") || !SegLdPinOf(Cpu).Ok ? 0 : Be.SegLdStub(s, Cpu);

            /// <summary>After a hit: the edge to the next instruction, or, when the region holds segment s's values (or the stack mask) as constants
            /// and they changed, out of the region: a chain through a spec gate, else the dispatcher (HSrMov's HLeave).</summary>
            private void SegLdEdge(int s, bool ss2)
            {
                var sp = R.Spec; bool inMask = sp != null && (sp.Mask >> s & 1) != 0, spm = sp != null && s == SEG_SS;
                if (ss2 && SegLdMut != 21) A.AluMI(X64Alu.Add, 4, St(XSteps), 1);                 // (MOV SS / POP SS: _steps++, no interrupt after it)
                if (inMask && SegLdMut != 26 || spm && SegLdMut != 27)
                {
                    int leave = A.NewLabel(), on = A.NewLabel();
                    A.MovRM(8, T1, St(XSeg));
                    if (inMask && SegLdMut != 26)
                    {
                        A.TestMI(4, new X64M(T1, SrOk), 1 << s); A.Jcc(X64Cc.E, leave);
                        A.AluMI(X64Alu.Cmp, 4, new X64M(T1, SrBase + 4 * s), unchecked((int)sp!.Base[s])); A.Jcc(X64Cc.NE, leave);
                        A.AluMI(X64Alu.Cmp, 4, new X64M(T1, SrSpan + 4 * s), unchecked((int)sp.Span[s])); if (SegLdMut != 47) A.Jcc(X64Cc.NE, leave);
                        A.AluMI(X64Alu.Cmp, 4, new X64M(T1, SrLo + 4 * s), unchecked((int)sp.Lo[s])); if (SegLdMut != 47) A.Jcc(X64Cc.NE, leave);
                    }
                    if (spm && SegLdMut != 27) { A.AluMI(X64Alu.Cmp, 4, new X64M(T1, SrSpm), unchecked((int)sp!.Spm)); A.Jcc(X64Cc.E, on); } else A.Jmp(on);
                    A.Bind(leave);
                    if (CountOn) { A.MovRI64(T2, (long)(SegLdCnt + 2)); A.IncM(8, new X64M(T2)); }
                    Commit();
                    int outL = A.NewLabel();
                    if (GateCfg.On && FlowChain != 0 && (Pe >> 12) == (Pa >> 12) && !Denied("flow-chain"))
                    {   // (FlowChainStatic without its first test: a block of THIS specialisation is just what must not run)
                        int go = A.NewLabel();
                        A.Jcc(X64Cc.LE, outL);
                        A.MovRM(8, T1, St(XChain)); A.TestRR(8, T1, T1); A.Jcc(X64Cc.E, outL);
                        A.Lea(8, T1, new X64M(T1, FlowHash(Pe) * 32)); A.MovRI64(T2, unchecked((long)FlowKey(Pe, R.Pg, 0)));
                        GateMiss(T2, go); A.Jmp(outL);
                        A.Bind(go);
                        A.MovRM(4, T2, St(XIpD)); A.AluRI(X64Alu.Add, 4, T2, unchecked((int)(Pe + D[K]))); A.AluRM(X64Alu.Sub, 4, T2, new X64M(T1, 24));
                        FlowChainGo(6);
                    }
                    A.Bind(outL); LeaveCode(NextRel);
                    A.Bind(on);
                }
                Edge(Pe, true);
            }

            /// <summary>MOV DS / ES / FS / GS (DK_SRMOV) through the routine. False: not taken (the caller uses lane Mem's helper).</summary>
            internal bool SegLdSite()
            {
                int s = E.Reg; nint stub = SegLdAt(s); if (stub == 0) return false;
                if (Mem) { if (!MemCan(E.Seg) || !MemOperand(2, false, out var m)) return false; A.MovzxRM(4, T0, 2, m); }
                else A.MovzxRR(4, T0, 2, G(E.Rm));
                int hit = A.NewLabel(), after = A.NewLabel();
                Interlocked.Increment(ref SegLdSites);
                A.CallTo(stub); A.Jcc(X64Cc.E, hit);
                A.LeaRip(X64Map.ExitArg0, after); A.MovRI(4, X64Map.ExitArg1, K | HidSegLd << 16); A.MovRI(4, X64Map.ExitCode, XC_HELPER); A.JmpTo(Rt.ExitStub);
                A.Bind(hit);
                SegLdEdge(s, false); bool fell = Fell;
                A.Bind(after);                                                                    // (the miss comes back here: the dispatcher counted the clock and the step)
                Known = Kn.None;
                if (!fell) { if (InRegion(Pe, out int j) && Join[j]) A.Jmp(B[j]); else LeaveCode(NextRel); }
                Ended = true; Fell = fell;
                return true;
            }

            /// <summary>A decoder-only form: MOV SS, r/m16 (form 0: rm / the operand in c.E), POP Sreg (1), Lxx reg, m (2). A miss: the interpreter's
            /// step with the reason SegLd. False: `return c.Interp(MemWhy)`.</summary>
            internal bool SegLdForm(int form, int s, int bits, bool mem, int rm, int reg, bool ss2)
            {
                nint stub = SegLdAt(s); MemWhy = X64Why.Declined; if (stub == 0) return false;
                int n = bits / 8; X64M m;
                if (form == 0)
                {
                    if (mem) { Ea(T3); if (!MemAt(T3, E.Seg, 2, false, out m)) return false; A.MovzxRM(4, T0, 2, m); }
                    else A.MovzxRR(4, T0, 2, G(rm));
                }
                else if (form == 1)
                {   // PopSeg: load 2 bytes at SS : ESP, LoadSegChecked, then ESP += n
                    A.MovRR(4, T3, X64Map.Esp);
                    if (!MemStack(T3, 2, false, out m)) return false;
                    A.MovzxRM(4, T0, 2, m);
                    if (SegLdMut == 23) A.Lea(4, X64Map.Esp, new X64M(X64Map.Esp, n));
                }
                else
                {   // LoadFarPtr: the offset (n bytes) and the selector after it, LoadSegChecked, then the register
                    Ea(T3); if (!MemAt(T3, E.Seg, SegLdMut == 52 ? n : n + 2, false, out m)) return false;
                    if (n == 4) A.MovRM(4, T0, m); else A.MovzxRM(4, T0, 2, m);
                    A.MovMR(4, St(XSpill), T0); if (SegLdMut == 24) StoreG(bits, reg, T0);
                    A.MovzxRM(4, T0, 2, new X64M(X64Map.Mem, T3, 1, n));
                }
                A.CallTo(stub); GuardJcc(X64Cc.NE, X64Why.SegLd);
                if (form == 1 && SegLdMut is not (22 or 23)) A.Lea(4, X64Map.Esp, new X64M(X64Map.Esp, n));
                if (form == 2) { A.MovRM(4, T0, St(XSpill)); StoreG(SegLdMut == 25 ? 32 : bits, reg, T0); }
                if (mem && SegLdMut != 28) Cost[K] += Cpu!._memCost;
                Interlocked.Increment(ref SegLdSites); Interlocked.Increment(ref SegLdFormSites[form]);
                SegLdEdge(s, ss2);
                Ended = true;
                return true;
            }
        }

        // ================================================================================================================ the directed test
        /// <summary>A random walk on two CPUs: descriptors of every type in a GDT and an LDT (some off the end of the table, some on another page,
        /// accessed bit clear and set), written while the table holds them; every register; CPL 0..3; selectors with every RPL; the TLB
        /// emptied; other pages that share the descriptor pages' slots read and written at CPL 0 and 3; the descriptor pages themselves read at
        /// CPL 3; their page-table entries rewritten (present, user, writable, accessed, another physical page), with and without a flush; two page
        /// directories; CR0.WP. CPU a: the routine, and on a miss the C# load + SegLdKeep. CPU b: only LoadSegChecked. After every step the
        /// four arrays, SpMask, "SegGen moved exactly when something changed", the fault, the whole live-segment record, the TLB slots of the
        /// descriptor pages with all eight tags, and the page-table entries must agree. (The tags are what shows planted error 3: a load
        /// served through the user half leaves the supervisor's tag unset, no segment value shows it.)</summary>
        internal int SegLdTestRun(long steps, int seed)
        {
            if (!SegLdOn) { Console.Error.WriteLine("x64 segload self-test: REFUSED: it needs X86_X64SEGLOAD=1 and its switches"); return 90; }
            var rt = _rt!; var rng = new Random(seed != 0 ? seed : 20261224);
            var a = new I386(CpuModel.PentiumII, 0x100000, new MtBus()); var b = new I386(CpuModel.PentiumII, 0x100000, new MtBus()); var both = new[] { a, b };
            const uint gdtPa = 0x5000, gdt = 0x45000, ldtPa = 0x9000, ldt = 0x40000 + 0xf00, dir0 = 0x1000, dir1 = 0x2000, pt0 = 0x3000, pt1 = 0x4000, ptB = 0x6000, alt = 0xB000; const int gN = 40, lN = 48;   // (the LDT crosses a page: linear 40F00..41080 -> 9F00.., A080)
            uint[] pages = { 0x40, 0x41, 0x45 }, home = { ldtPa, ldtPa + 0x1000, gdtPa };
            void W32(uint at, uint v) { foreach (var c in both) BitConverter.TryWriteBytes(c.Mem.AsSpan((int)at), v); }
            uint R32(I386 c, uint at) => BitConverter.ToUInt32(c.Mem, (int)at);
            foreach (var c in both) c.ResetPm(0x1000);
            foreach (uint d in new[] { dir0, dir1 }) { W32(d, (d == dir0 ? pt0 : pt1) | 7); W32(d + 16, ptB | 7); }
            for (uint i = 0; i < 256; i++) { W32(pt0 + i * 4, i << 12 | 3); W32(pt1 + i * 4, i << 12 | 3); W32(ptB + i * 4, 0x10000 + (i & 15) << 12 & 0xff000 | ((i & 1) != 0 ? 7u : 3u)); }
            for (int i = 0; i < 3; i++) { W32(pt0 + pages[i] * 4, home[i] | 3); W32(pt1 + pages[i] * 4, alt + (uint)i * 0x1000 | 3); }
            foreach (var c in both) { c.GdtBase = gdt; c.GdtLimit = gN * 8 - 1; c.SegBase[SEG_LDT] = ldt; c.SegLimit[SEG_LDT] = lN * 8 - 1; c.Cr3 = dir0; c.Cr0 |= CR0_PG; c.TlbClear(); c._spm = c.SpMask; }
            uint LdtPa(uint o) => ldtPa + 0xf00 + o;
            void Desc(bool l, int i, ulong v) { uint pa = l ? LdtPa((uint)i * 8) : gdtPa + (uint)i * 8; W32(pa, (uint)v); W32(pa + 4, (uint)(v >> 32)); }
            ulong Rnd()
            {
                uint lim = rng.Next(5) switch { 0 => 0xfffffu, 1 => 0, 2 => (uint)rng.Next(8), 3 => 0xffff, _ => (uint)rng.Next(0x100000) }, bas = rng.Next(3) == 0 ? 0 : (uint)rng.NextInt64(1L << 32);
                uint acc = rng.Next(12) == 0 ? (uint)rng.Next(256) : 0x90u | (rng.Next(4) != 0 ? 3u : (uint)rng.Next(4)) << 5 | (rng.Next(3) != 0 ? 2u | (uint)rng.Next(2) : (uint)rng.Next(16)), fl = (uint)rng.Next(16);
                return (ulong)(lim & 0xffff | bas << 16) | (ulong)((bas >> 16 & 0xff) | acc << 8 | (lim >> 16 & 15) << 16 | fl << 20 | (bas & 0xff000000)) << 32;
            }
            for (int i = 0; i < gN; i++) Desc(false, i, rng.Next(4) == 0 && i == 0 ? 0 : Rnd());
            for (int i = 0; i < lN; i++) Desc(true, i, Rnd());
            for (uint i = 0; i < 0x3000; i += 8) { ulong v = Rnd(); W32(alt + i, (uint)v); W32(alt + i + 4, (uint)(v >> 32)); }
            byte* h = (byte*)a._hAddr; uint* arg = (uint*)NativeMemory.AllocZeroed(16);
            FirstEntry(a, h);
            var call = new nint[6];
            for (int s = 0; s < 6; s++)
            {
                if (s == SEG_CS) continue;
                var x = new X64Asm(); int bad = x.NewLabel(); nint stub = SegLdPinOf(a).Ok ? SegLdStub(s, a) : 0;
                if (stub == 0) { Console.Error.WriteLine("x64 segload self-test: no routine"); return 90; }
                x.MovRI64(X64Map.T0, (long)arg); x.MovRM(4, X64Map.T0, new X64M(X64Map.T0)); x.CallTo(stub); x.Jcc(X64Cc.NE, bad);
                x.MovRI(4, X64Map.ExitCode, 1); x.JmpTo(rt.ExitStub); x.Bind(bad); x.MovRI(4, X64Map.ExitCode, 7); x.JmpTo(rt.ExitStub);
                call[s] = rt.Install(x, out string? why); if (call[s] == 0) { Console.Error.WriteLine("x64 segload self-test: the caller could not be installed: " + why); return 90; }
            }
            long hits = 0, miss = 0, fault = 0, bad0 = 0, writes = 0, accClr = 0, nulls = 0, walks = 0, userOnly = 0, pf = 0, real = 0; var perSeg = new long[6]; byte* t = stackalloc byte[SrSize]; int lastSel = 8, lastI = 0; bool lastL = false;
            bool Touch(uint la, int rwm, int cpl) { bool r0 = false; for (int n = 0; n < 2; n++) { var c = both[n]; var m = new OptAddr(); bool ok = c.TranslateLaddr(ref m, rwm, la, 4, cpl); c.Excno = 0; c.Excerr = 0; if (n == 0) r0 = ok; else if (ok != r0) bad0++; } return r0; }
            for (long i = 0; i < steps && bad0 < 8; i++)
            {
                int what = rng.Next(100);
                if (what < 3) { lastL = rng.Next(2) == 0; lastI = rng.Next(lastL ? lN : gN); Desc(lastL, lastI, Rnd()); writes++; }
                else if (what < 6)
                {   // one bit of a descriptor in use (often the accessed bit, often the last one loaded)
                    bool l = (lastSel & 4) != 0; int ix = lastSel >> 3; if (ix < (l ? lN : gN)) { uint pa = l ? LdtPa((uint)ix * 8) : gdtPa + (uint)ix * 8; ulong v = BitConverter.ToUInt64(a.Mem, (int)pa); Desc(l, ix, v ^ 1UL << (rng.Next(3) == 0 ? 40 : rng.Next(64))); writes++; }
                }
                else if (what < 10) { a.Cpl = b.Cpl = rng.Next(3) != 0 ? 3 : rng.Next(4); }
                else if (what < 12) { a.TlbClear(); b.TlbClear(); }
                else if (what < 13) { uint lm = (uint)(rng.Next(gN / 2, gN + 1) * 8 - 1 - rng.Next(2)); a.GdtLimit = b.GdtLimit = lm; }
                else if (what < 14) { uint lm = (uint)(rng.Next(lN / 2, lN + 1) * 8 - 1 - rng.Next(2)); a.SegLimit[SEG_LDT] = b.SegLimit[SEG_LDT] = lm; }
                else if (what < 34) Touch(0x1000000 + (pages[rng.Next(3)] << 12), rng.Next(1, 3), rng.Next(2) * 3);   // another page in the slot (page | 1000h)
                else if (what < 38) Touch(pages[rng.Next(3)] << 12, rng.Next(1, 3), 3);                        // the descriptor page at CPL 3
                else if (what < 41)
                {   // a descriptor page's PTE (or PDE), rewritten
                    int pg = rng.Next(3); uint dir = a.Cr3, at = (dir == dir0 ? pt0 : pt1) + pages[pg] * 4;
                    if (rng.Next(6) == 0) W32(dir, R32(a, dir) ^ (rng.Next(2) == 0 ? 0x20u : 4u));
                    else W32(at, (rng.Next(4) != 0 ? home[pg] : alt + (uint)pg * 0x1000) | (rng.Next(20) != 0 ? 1u : 0) | (uint)rng.Next(4) << 1 | (rng.Next(4) != 0 ? 0x20u : 0));
                    if (rng.Next(3) != 0) foreach (var c in both) { int e = (int)pages[pg]; c._tlbLpgno[e] = 0xffffffff; c.TagClear(e); }   // (INVLPG)
                }
                else if (what < 42) { foreach (var c in both) { c.Cr3 = c.Cr3 == dir0 ? dir1 : dir0; c.TlbClear(); } }
                else if (what < 45) { foreach (var c in both) { c.Cr0 ^= 1; c.TlbClear(); } }                 // PG without PE for a while: real-mode loads
                else if (what < 47) { bool fl = rng.Next(2) == 0; foreach (var c in both) { c.Cr0 ^= CR0_WP; if (fl) c.TlbClear(); } }
                if ((a.Cr0 & 1) == 0 && rng.Next(3) == 0) foreach (var c in both) c.Cr0 |= 1;   // (back without a flush: the slots and the table stay)
                int sel = rng.Next(4) == 0 ? lastSel & ~3 | rng.Next(4) : rng.Next(12) == 0 ? rng.Next(4) : rng.Next(2) == 0 ? (3 + rng.Next(10)) << 3 | 3 | rng.Next(2) << 2 : rng.Next(40) == 0 ? rng.Next(0x10000) : rng.Next(Math.Max(gN, lN)) << 3 | rng.Next(8);
                int sg = rng.Next(5); if (sg >= SEG_CS) sg++;
                if (sg == SEG_SS && rng.Next(2) == 0) { sel = sel & ~3 | a.Cpl; }
                lastSel = sel; a._spm = a.SpMask; b._spm = b.SpMask;
                *(nint*)(h + XTlbR) = (nint)(a._tlbTag + (a.Cpl == 3 ? 2 * TlbSize : 0)); *(uint*)(h + XIpD) = 0; *(long*)(h + XCycle) = 0; *(int*)(h + XSteps) = 1 << 20;
                if ((a.Cr0 & 1) == 0) real++;
                ReachSync(a, h); byte* r = *(byte**)(h + XSeg);
                uint ga = a.SegGen, gb = b.SegGen; arg[0] = (uint)sel;
                uint dlp = ((sel & 4) != 0 ? ldt : gdt) + ((uint)sel & 0xfff8u) >> 12; bool gone = a._tlbLpgno[dlp & (uint)(TlbSize - 1)] != dlp, user = !gone && a._tlbTag[dlp & (uint)(TlbSize - 1)] != dlp;
                X64ExitRec rec = default; int rc = rt.EnterFast(h, call[sg], &rec);
                SegLdFold(a, h);
                bool okA = true, hit = rc == 1; uint xa = 0, xb = 0;
                if (!hit)
                {
                    if (a.SegGen != ga) { bad0++; Console.Error.WriteLine($"x64 segload self-test: step {i}: a miss changed the segment state"); }
                    miss++; okA = a.LoadSegChecked(sg, (uint)sel); if (okA) { SegLdKeep(a, r, sg); if (sg == SEG_SS) a._spm = a.SpMask; } else { fault++; if (a.Excno == EX_PF) pf++; xa = (uint)a.Excno << 16 ^ (uint)a.Excerr ^ (a.Excno == EX_PF ? a.Cr2 : 0); a.Excno = 0; a.Excerr = 0; }
                    ReachSync(a, h); if (okA && user) userOnly++;
                }
                else { hits++; perSeg[sg]++; if (gone) walks++; if ((sel & ~3) == 0) nulls++; else if ((a.SegFlags[sg] & 1) == 0) accClr++; }
                bool okB = b.LoadSegChecked(sg, (uint)sel); if (okB && sg == SEG_SS) b._spm = b.SpMask; if (!okB) { xb = (uint)b.Excno << 16 ^ (uint)b.Excerr ^ (b.Excno == EX_PF ? b.Cr2 : 0); b.Excno = 0; b.Excerr = 0; }
                bool same = okA == okB && xa == xb && a.SpMask == b.SpMask && a._spm == b._spm && (a.SegGen != ga) == (b.SegGen != gb);
                for (int s = 0; s < 6; s++) same &= a.SegSel[s] == b.SegSel[s] && a.SegBase[s] == b.SegBase[s] && a.SegLimit[s] == b.SegLimit[s] && a.SegFlags[s] == b.SegFlags[s];
                uint ok = 0, rd = 0; for (int s = 0; s < 6; s++) MemSegOne(b, t, s, ref ok, ref rd);
                bool rs = *(uint*)(r + SrOk) == ok && *(uint*)(r + SrRd) == rd && *(uint*)(r + SrSpm) == b._spm && *(uint*)(r + SrGen) == a.SegGen && new ReadOnlySpan<byte>(r + SrBase, 72).SequenceEqual(new ReadOnlySpan<byte>(t + SrBase, 72));
                for (int s = 0; s < 6; s++) rs &= *(uint*)(r + SxSel + 4 * s) == b.SegSel[s] && *(uint*)(r + SpIn + 16 * s) == b.SegSel[s] && *(uint*)(r + SpIn + 16 * s + 12) == b.SegFlags[s];
                bool tl = true;
                foreach (uint pg in pages)
                {
                    int e = (int)pg; tl &= a._tlbLpgno[e] == b._tlbLpgno[e] && a._tlbXaddr[e] == b._tlbXaddr[e] && a._tlbLookup[e] == b._tlbLookup[e] && a._tlbPpte[e] == b._tlbPpte[e];
                    for (int hf = 0; hf < 8; hf++) tl &= a._tlbTag[e + hf * TlbSize] == b._tlbTag[e + hf * TlbSize];
                    tl &= R32(a, pt0 + pg * 4) == R32(b, pt0 + pg * 4) && R32(a, pt1 + pg * 4) == R32(b, pt1 + pg * 4) && R32(a, ptB + pg * 4) == R32(b, ptB + pg * 4);
                }
                tl &= R32(a, dir0) == R32(b, dir0) && R32(a, dir1) == R32(b, dir1) && R32(a, dir0 + 16) == R32(b, dir0 + 16) && R32(a, dir1 + 16) == R32(b, dir1 + 16);
                if (!same || !rs || !tl) { bad0++; Console.Error.WriteLine($"x64 segload self-test: step {i}: seg {sg} selector {sel:X4} CPL {a.Cpl} {(hit ? "HIT" : "miss")}{(gone ? " (page not in the TLB)" : user ? " (page there without the supervisor's tag)" : "")}: C# loads {okB}, the routine {okA}; registers and fault same {same}, record same {rs}, TLB and page tables same {tl}"); }
            }
            NativeMemory.Free(arg);
            bool pass = bad0 == 0 && real > 0 && hits > steps / 16 && accClr > 0 && nulls > 0 && perSeg[SEG_SS] > 0 && walks > steps / 2000 && userOnly > 0 && pf > 0;
            Console.WriteLine($"x64 segload self-test: {steps} steps, seed {seed}: hits {hits} (ES {perSeg[0]} SS {perSeg[SEG_SS]} DS {perSeg[SEG_DS]} FS {perSeg[SEG_FS]} GS {perSeg[SEG_GS]}; null {nulls}, accessed bit clear {accClr}, with a page walk {walks}), loads with PE clear {real}, misses {miss} (faults {fault}, page faults {pf}; the page there without the supervisor's tag {userOnly}), descriptor writes {writes}; differences {bad0}; SEGLDMUT={SegLdMut}: {(pass ? "PASS" : "FAIL")}");
            return pass ? 0 : 3;
        }
    }
}
