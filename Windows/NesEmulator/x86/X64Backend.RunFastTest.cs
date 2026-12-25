// x64 megasprint, lane RUN200 (S200 row 6): the directed test of X86_X64RUNFAST.
//
// X86_X64RUNFASTTEST=<steps> (with X86_X64RUNFAST=1 and X86_X64LIVESEG=1): when the first x64 backend is made, a random walk over the
// segment registers of a private CPU runs instead of the tool (lane P200's walk: one field of one register alone, a whole register,
// PE, VM, the stack mask, a generation step without a change). After most steps Run's segment test on the live-segment record
// (RfSpecGo: the record made current, then compared) is asked for a few of 40 specialisations and compared with the old test
// (JSSameLive per specialised segment, and the stack mask). Then the read-tag test of part fc (RfTagHeld) is compared, for tag
// states the games never show (the first tag alone, the second alone), with "TagSet would write nothing new".
// The process then EXITS: 0 when nothing differed, 3 otherwise. Planted errors X86_X64RUNMUT=1..7 must give exit code 3
// (8, the Codes slot, is not reached here: check mode in the games and the fuzz are its tools).

using System.Runtime.InteropServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    private sealed unsafe partial class X64Backend
    {
        internal static readonly long RunFastTestN = long.TryParse(Environment.GetEnvironmentVariable("X86_X64RUNFASTTEST"), out long rftn) ? rftn : 0;

        internal static void RunFastSelfTest()
        {
            if (!RfSpec || !LiveSegOn) { Console.Error.WriteLine("x64 runfast self-test: REFUSED: it needs X86_X64RUNFAST=1 (part spec) and X86_X64LIVESEG=1"); Environment.Exit(90); }
            var cpu = new I386(CpuModel.PentiumII, 0x100000, new MtBus());
            byte* h = (byte*)NativeMemory.AllocZeroed((nuint)HotState.Size);
            var rng = new Random(int.TryParse(Environment.GetEnvironmentVariable("X86_X64RUNFASTSEED"), out int rfseed) ? rfseed : 20261225);   // REV-RUN200: a fresh seed for the walk
            uint[] sels = { 0, 3, 0x08, 0x10, 0x23, 0x123, 0x167 }, bases = { 0, 0x1000, 0x10000, 0x80000000u, 0x400 }, lims = { 0, 3, 0xffff, 0xee60, 0xfffff, 0xffffffffu, 2 },
                fls = { 0x93, 0x4093, 0x9b, 0x409b, 0x97, 0x4097, 0x91, 0x99, 0x9f, 0x82, 0, 0x4091, 0x13 };
            T Pick<T>(T[] a) => a[rng.Next(a.Length)];
            var specs = new List<SegSpec>();
            cpu.Cr0 |= 1;
            for (int s = 0; s < 6; s++) { cpu.SegSel[s] = 0x167; cpu.SegBase[s] = 0; cpu.SegLimit[s] = 0xffffffffu; cpu.SegFlags[s] = 0x4093; }
            for (int n = 0; n < 40; n++)
            {   // one to three segments each, mostly with the usual values, some with one field of one segment away from them
                var sp = new SegSpec { Mask = 1 << rng.Next(6) | 1 << rng.Next(6) | (n % 5 == 4 ? 1 << rng.Next(6) : 0), Spm = n % 9 == 8 ? 0xffffu : 0xffffffffu };
                int odd = rng.Next(6), f = rng.Next(4); uint ks = cpu.SegSel[odd], kb = cpu.SegBase[odd], kl = cpu.SegLimit[odd], kf = cpu.SegFlags[odd];
                if (n % 3 == 2) { if (f == 0) cpu.SegSel[odd] = Pick(sels); else if (f == 1) cpu.SegBase[odd] = Pick(bases); else if (f == 2) cpu.SegLimit[odd] = Pick(lims); else cpu.SegFlags[odd] = Pick(fls); }
                for (int s = 0; s < 6; s++) { sp.Base[s] = cpu.SegBase[s]; sp.Span[s] = cpu.JSegSpan(s); sp.Lo[s] = cpu.JSegLo(s); }
                cpu.SegSel[odd] = ks; cpu.SegBase[odd] = kb; cpu.SegLimit[odd] = kl; cpu.SegFlags[odd] = kf;
                specs.Add(sp);
            }
            cpu.SegGen++; cpu._spm = cpu.SpMask = 0xffffffffu;
            long bad = 0, cmp = 0, yes = 0, real = 0, tagBad = 0, tagCmp = 0, tagYes = 0;
            long[] noBy = new long[5];   // "no" by its first cause in the old test: 0 ok bit, 1 base, 2 span, 3 lo, 4 stack mask
            for (long i = 0; i < RunFastTestN; i++)
            {
                int what = rng.Next(100), sg = rng.Next(6); bool ch = false;
                if (what < 60 && rng.Next(3) != 0) what = 99;
                if (what < 15) { uint v = cpu.SegSel[sg] == 0x167 ? Pick(sels) : 0x167; ch = cpu.SegSel[sg] != v; cpu.SegSel[sg] = v; }
                else if (what < 30) { uint v = cpu.SegBase[sg] == 0 ? Pick(bases) : 0; ch = cpu.SegBase[sg] != v; cpu.SegBase[sg] = v; }
                else if (what < 45) { uint v = cpu.SegLimit[sg] == 0xffffffffu ? Pick(lims) : 0xffffffffu; ch = cpu.SegLimit[sg] != v; cpu.SegLimit[sg] = v; }
                else if (what < 60) { uint v = cpu.SegFlags[sg] == 0x4093 ? Pick(fls) : 0x4093; ch = cpu.SegFlags[sg] != v; cpu.SegFlags[sg] = v; }
                else if (what < 64)
                {
                    uint a = Pick(sels), b = Pick(bases), l = Pick(lims), f = Pick(fls);
                    if (rng.Next(2) == 0) { a = 0x167; b = 0; l = 0xffffffffu; f = 0x4093; }
                    ch = cpu.SegSel[sg] != a || cpu.SegBase[sg] != b || cpu.SegLimit[sg] != l || cpu.SegFlags[sg] != f;
                    cpu.SegSel[sg] = a; cpu.SegBase[sg] = b; cpu.SegLimit[sg] = l; cpu.SegFlags[sg] = f;
                }
                else if (what < 65) cpu.Cr0 ^= 1;
                else if (what < 66) cpu._h.Flags ^= VM;
                else if (what < 67) { cpu._spm = cpu.SpMask = cpu._spm == 0xffffffffu ? 0xffffu : 0xffffffffu; }
                else if (what < 70) { }
                else if (what < 73) cpu.SegGen++;
                if (ch) { cpu.SegGen++; real++; }
                if (rng.Next(10) < 3) continue;
                for (int n = rng.Next(4); n > 0; n--)
                {
                    var sp = specs[rng.Next(specs.Count)];
                    bool want = true; int why = -1;
                    for (int s = 0; s < 6 && want; s++)
                        if ((sp.Mask >> s & 1) != 0 && !cpu.JSSameLive(s, sp.Base[s], sp.Span[s], sp.Lo[s]))
                        { want = false; why = !cpu.JSegOk(s) ? 0 : cpu.SegBase[s] != sp.Base[s] ? 1 : cpu.JSegSpan(s) != sp.Span[s] ? 2 : 3; }
                    if (want && cpu._spm != sp.Spm) { want = false; why = 4; }
                    bool got;
                    if (RfFlat) { var rf = new uint[RfE0]; RfSpecFill(rf, sp); got = RfSpecGoFlat(cpu, h, rf); }   // (part flat: the same test on the flat record's copy)
                    else got = RfSpecGo(cpu, h, sp);
                    cmp++; if (want) yes++; else noBy[why]++;
                    if (got != want && bad++ < 4) Console.Error.WriteLine($"x64 runfast self-test: step {i}: the test on the record says {got} (mask {sp.Mask:X2}), JSSameLive and the stack mask say {want} (first cause {why})");
                }
                if ((i & 7) == 0)
                {   // part fc's tag test against TagSet's own rule, on every state of the two tags of a slot
                    uint lp = rng.Next(4) == 0 ? (uint)rng.Next((int)LoPages) : (uint)rng.Next(1 << 20);
                    int tg = (rng.Next(2) == 0 ? 2 * TlbSize : 0) + TlbIdx(lp);
                    uint* tags = cpu._tlbTag; uint k0 = tags[tg], k1 = tags[tg + 4 * TlbSize];
                    int st = rng.Next(4);
                    tags[tg] = (st & 1) != 0 ? lp : lp ^ 0x40000u; tags[tg + 4 * TlbSize] = (st & 2) != 0 ? lp : lp ^ 0x40000u;
                    bool wantT = tags[tg] == lp && (lp < LoPages || tags[tg + 4 * TlbSize] == lp);   // (TagSet(tg, lp) would change nothing)
                    bool gotT = RfTagHeld(tags, tg, lp); tagCmp++; if (wantT) tagYes++;
                    if (gotT != wantT && tagBad++ < 4) Console.Error.WriteLine($"x64 runfast self-test: step {i}: the tag test says {gotT} for page {lp:X} (tags {tags[tg]:X} / {tags[tg + 4 * TlbSize]:X}), TagSet's rule says {wantT}");
                    tags[tg] = k0; tags[tg + 4 * TlbSize] = k1;
                }
            }
            bool pass = bad == 0 && tagBad == 0;
            Console.Error.WriteLine($"x64 runfast self-test: {RunFastTestN} steps, {real} real segment changes; segment-test compares {cmp} ({yes} 'holds'; 'no' by first cause: ok bit {noBy[0]}, base {noBy[1]}, span {noBy[2]}, lo {noBy[3]}, stack mask {noBy[4]}), differences {bad}; tag-test compares {tagCmp} ({tagYes} 'held'), differences {tagBad}; part flat {(RfFlat ? "on (the flat record's copy is tested)" : "off")}; RUNMUT={RfMut}: {(pass ? "PASS" : "FAIL")}");
            Console.Out.WriteLine($"x64 runfast self-test: {(pass ? "PASS" : "FAIL")} (segment-test differences {bad}, tag-test differences {tagBad})");
            Environment.Exit(pass ? 0 : 3);
        }
    }
}
