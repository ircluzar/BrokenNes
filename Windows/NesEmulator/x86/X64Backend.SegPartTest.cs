// x64 megasprint, lane P200 (S200 row 2 step A0): the directed test of X86_X64SEGPART.
//
// --x86link segparttest [steps] [seed] (with X86_X64SEGPART=1 or check; join W5: its own command, always with a verdict): a random walk over the segment
// registers of a private CPU runs instead of the tool: every step changes one field of one segment register (selector, base, limit or
// flags alone: the cases the games never show), a whole register, PE or VM, or nothing, with SegGen moved as the front-end does (on a
// real change; sometimes without one). After most steps MemSegSync's record is compared with the record computed in full, and
// LinkSpecOk's answer for a few of 40 specialisations with the plain test (Run's prologue). Exit code: 0 when nothing
// differed, 3 otherwise. The planted errors (X86_X64MEMMUT=19, 20; X86_X64LINKMUT=part-flags, part-keep) must give exit code 3.

using System.Runtime.InteropServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    /// <summary>For --x86link segparttest. 0 pass, 3 fail, 90 refused.</summary>
    public static int SegPartSelfTest(long steps, int seed) { if (BackendX64() == null) { Console.Error.WriteLine("x64 segpart self-test: the x64 back end is not available"); return 90; } return X64Backend.SegPartSelfTest(steps, seed); }

    private sealed unsafe partial class X64Backend
    {
        internal static int SegPartSelfTest(long SegPartTestN, int seed)
        {
            if (SegPart == 0) { Console.Error.WriteLine("x64 segpart self-test: REFUSED: it needs X86_X64SEGPART=1 or check"); return 90; }
            var cpu = new I386(CpuModel.PentiumII, 0x100000, new MtBus());
            byte* h = (byte*)NativeMemory.AllocZeroed((nuint)HotState.Size);
            var lc = new LinkCpu();
            var rng = new Random(seed != 0 ? seed : 20261224);
            uint[] sels = { 0, 3, 0x08, 0x10, 0x23, 0x123, 0x167 }, bases = { 0, 0x1000, 0x10000, 0x80000000u, 0x400 }, lims = { 0, 3, 0xffff, 0xee60, 0xfffff, 0xffffffffu, 2 },
                fls = { 0x93, 0x4093, 0x9b, 0x409b, 0x97, 0x4097, 0x91, 0x99, 0x9f, 0x82, 0, 0x4091, 0x13 };
            T Pick<T>(T[] a) => a[rng.Next(a.Length)];
            var specs = new List<SegSpec>();
            cpu.Cr0 |= 1;
            for (int s = 0; s < 6; s++) { cpu.SegSel[s] = 0x167; cpu.SegBase[s] = 0; cpu.SegLimit[s] = 0xffffffffu; cpu.SegFlags[s] = 0x4093; }
            // 40 fixed specialisations (ids 1..40: LinkSpecOk remembers ids under 63 only): one or two segments each, mostly with the
            // usual values, some with one field of one segment away from them
            for (int n = 0; n < 40; n++)
            {
                var sp = new SegSpec { Mask = 1 << rng.Next(6) | 1 << rng.Next(6), Spm = n % 9 == 8 ? 0xffffu : 0xffffffffu };
                int odd = rng.Next(6), f = rng.Next(4); uint ks = cpu.SegSel[odd], kb = cpu.SegBase[odd], kl = cpu.SegLimit[odd], kf = cpu.SegFlags[odd];
                if (n % 3 == 2) { if (f == 0) cpu.SegSel[odd] = Pick(sels); else if (f == 1) cpu.SegBase[odd] = Pick(bases); else if (f == 2) cpu.SegLimit[odd] = Pick(lims); else cpu.SegFlags[odd] = Pick(fls); }
                for (int s = 0; s < 6; s++) { sp.Base[s] = cpu.SegBase[s]; sp.Span[s] = cpu.JSegSpan(s); sp.Lo[s] = cpu.JSegLo(s); }
                cpu.SegSel[odd] = ks; cpu.SegBase[odd] = kb; cpu.SegLimit[odd] = kl; cpu.SegFlags[odd] = kf;
                specs.Add(sp); FlowSpecId(sp);
            }
            cpu.SegGen++; cpu._spm = cpu.SpMask = 0xffffffffu;
            long recBad = 0, memoBad = 0, recCmp = 0, memoCmp = 0, memoYes = 0, real = 0;
            byte* t = stackalloc byte[SrSize];
            for (long i = 0; i < SegPartTestN; i++)
            {
                int what = rng.Next(100), sg = rng.Next(6); bool ch = false;
                // one field alone: away from the usual value, or back to it (so specialisations hold again and again, and stop holding
                // for a change of the flags alone, of the limit alone ...). calm: 2 of 3 steps change nothing.
                if (what < 60 && rng.Next(3) != 0) what = 99;
                if (what < 15) { uint v = cpu.SegSel[sg] == 0x167 ? Pick(sels) : 0x167; ch = cpu.SegSel[sg] != v; cpu.SegSel[sg] = v; }
                else if (what < 30) { uint v = cpu.SegBase[sg] == 0 ? Pick(bases) : 0; ch = cpu.SegBase[sg] != v; cpu.SegBase[sg] = v; }
                else if (what < 45) { uint v = cpu.SegLimit[sg] == 0xffffffffu ? Pick(lims) : 0xffffffffu; ch = cpu.SegLimit[sg] != v; cpu.SegLimit[sg] = v; }
                else if (what < 60) { uint v = cpu.SegFlags[sg] == 0x4093 ? Pick(fls) : 0x4093; ch = cpu.SegFlags[sg] != v; cpu.SegFlags[sg] = v; }
                else if (what < 64)
                {   // a whole register, often one of two usual sets (a ring change loads the same few descriptors again and again)
                    uint a = Pick(sels), b = Pick(bases), l = Pick(lims), f = Pick(fls);
                    if (rng.Next(2) == 0) { a = 0x167; b = 0; l = 0xffffffffu; f = 0x4093; }
                    ch = cpu.SegSel[sg] != a || cpu.SegBase[sg] != b || cpu.SegLimit[sg] != l || cpu.SegFlags[sg] != f;
                    cpu.SegSel[sg] = a; cpu.SegBase[sg] = b; cpu.SegLimit[sg] = l; cpu.SegFlags[sg] = f;
                }
                else if (what < 65) cpu.Cr0 ^= 1;                              // PE (the memo's mode key, not SegGen)
                else if (what < 66) cpu._h.Flags ^= VM;                        // VM
                else if (what < 67) { cpu._spm = cpu.SpMask = cpu._spm == 0xffffffffu ? 0xffffu : 0xffffffffu; }
                else if (what < 70) { }
                else if (what < 73) cpu.SegGen++;                              // (a generation step without a change: a state load, a reload of TR)
                if (ch) { cpu.SegGen++; real++; }
                if (rng.Next(10) < 3) continue;                                // several changes between two syncs
                if (rng.Next(4) != 0)
                {
                    MemSegSync(cpu, h);
                    byte* r = *(byte**)(h + XSeg); uint ok = 0, rd = 0; recCmp++;
                    for (int s = 0; s < 6; s++)
                    {   // (the record's rule before A0, written out again)
                        if (cpu.JSegOk(s)) { ok |= 1u << s; rd |= 1u << s; } else if (cpu.JSegRdOk(s)) rd |= 1u << s;
                        *(uint*)(t + SrBase + 4 * s) = cpu.SegBase[s]; *(uint*)(t + SrSpan + 4 * s) = cpu.JSegSpan(s); *(uint*)(t + SrLo + 4 * s) = cpu.JSegLo(s);
                    }
                    if (*(uint*)(r + SrOk) != ok || *(uint*)(r + SrRd) != rd || *(uint*)(r + SrSpm) != cpu._spm || !new ReadOnlySpan<byte>(r + SrBase, 72).SequenceEqual(new ReadOnlySpan<byte>(t + SrBase, 72)))
                    { if (recBad++ < 4) Console.Error.WriteLine($"x64 segpart self-test: step {i}: the record differs (ok {*(uint*)(r + SrOk):X2} / {ok:X2}, rd {*(uint*)(r + SrRd):X2} / {rd:X2})"); *(uint*)(r + SrValid) = 0; }
                }
                for (int n = rng.Next(6); n > 0 && specs.Count > 0; n--)
                {
                    var sp = specs[rng.Next(specs.Count)]; int id = FlowSpecId(sp);
                    bool want = cpu._spm == sp.Spm;
                    for (int s = 0; s < 6 && want; s++) if ((sp.Mask >> s & 1) != 0 && !cpu.JSSameLive(s, sp.Base[s], sp.Span[s], sp.Lo[s])) want = false;
                    bool got = LinkSpecOk(cpu, lc, sp, id); memoCmp++; if (want) memoYes++;
                    if (got != want) { if (memoBad++ < 4) Console.Error.WriteLine($"x64 segpart self-test: step {i}: LinkSpecOk says {got} for specialisation {id} (mask {sp.Mask:X2}), the plain test says {want}"); lc.OkMask = 0; }
                }
            }
            bool pass = recCmp > 0 && memoCmp > 0 && recBad == 0 && memoBad == 0 && SegPartBad == 0 && SegPartLinkBad == 0;
            Console.Error.WriteLine(SegPartSummary());
            Console.Error.WriteLine($"x64 segpart self-test: {SegPartTestN} steps, {real} real segment changes; record compares {recCmp}, differences {recBad}; LinkSpecOk compares {memoCmp} ({memoYes} 'holds'), differences {memoBad}; MEMMUT={MemMut} LINKMUT=\"{LinkCfg.Mut}\": {(pass ? "PASS" : "FAIL")}");
            Console.Out.WriteLine($"x64 segpart self-test: {(pass ? "PASS" : "FAIL")} (record differences {recBad}, memo differences {memoBad}, check-mode differences {SegPartBad} / {SegPartLinkBad})");
            return pass ? 0 : 3;
        }
    }
}
