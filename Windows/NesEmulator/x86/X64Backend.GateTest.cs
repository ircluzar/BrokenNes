// S200 row 3, lane GATE200: the directed test of the spec gates (X86_X64GATE=1).
//
// Workshop --x86link gatetest [steps]: a random walk over the segment registers of a private CPU (lane P200's walk: one field of
// one segment register alone, a whole register, PE, VM, the stack mask, or nothing), the record synced as the dispatcher does
// (MemSegSync), and after most steps a few calls of the lane's stub as a chain site makes them (T1 = a table entry, T2 or T3 = a
// wanted key that the entry's key misses), through a small native block. The stub's answer is compared with the plain rule:
// same address and paging bit, the generation of now, and the entry's specialisation is none or holds by Run's prologue test
// (JSSameLive per segment of the mask, and the stack mask). T0 and T1 must come back unchanged.
// Cases drawn: an entry at another address, an empty slot, with the other paging bit, of an older generation, without a specialisation, with an
// id over the cap, with an id that has no gate yet, and (rarely) a CPU without a record.
// Prints PASS / FAIL; exit code 0 / 3. Every planted error (X86_X64GATEMUT) must give FAIL (or kill the process: norec).

using System.Runtime.InteropServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    /// <summary>Lane GATE200, for --x86link gatetest: the directed test of the spec gates. 0 pass, 3 fail, 90 refused.</summary>
    public static int GateSelfTest(long steps)
    {
        var be = BackendX64();
        if (be == null) { Console.Error.WriteLine("x64 gate self-test: the x64 back end is not available"); return 90; }
        return be.GateTestRun(steps);
    }

    private sealed unsafe partial class X64Backend
    {
        internal int GateTestRun(long steps)
        {
            if (GateCfg.Check) { Console.Error.WriteLine("x64 gate self-test: REFUSED: X86_X64GATE=check never chains; the test needs X86_X64GATE=1"); return 90; }
            if (!GateCfg.On) { Console.Error.WriteLine("x64 gate self-test: REFUSED: it needs X86_X64GATE=1 (with X86_X64CHAIN and X86_X64LIVESEG=1)"); return 90; }
            var rt = _rt; if (rt == null) { Console.Error.WriteLine("x64 gate self-test: no native runtime"); return 90; }
            var cpu = new I386(CpuModel.PentiumII, 0x100000, new MtBus());
            byte* h = (byte*)NativeMemory.AllocZeroed((nuint)HotState.Size);
            var rng = new Random(20261225);
            uint[] sels = { 0, 3, 0x08, 0x10, 0x23, 0x123, 0x167 }, bases = { 0, 0x1000, 0x10000, 0x80000000u, 0x400 }, lims = { 0, 3, 0xffff, 0xee60, 0xfffff, 0xffffffffu, 2 },
                fls = { 0x93, 0x4093, 0x9b, 0x409b, 0x97, 0x4097, 0x91, 0x99, 0x9f, 0x82, 0, 0x4091, 0x13 };
            T Pick<T>(T[] a) => a[rng.Next(a.Length)];
            var specs = new List<SegSpec>();
            cpu.Cr0 |= 1;
            for (int s = 0; s < 6; s++) { cpu.SegSel[s] = 0x167; cpu.SegBase[s] = 0; cpu.SegLimit[s] = 0xffffffffu; cpu.SegFlags[s] = 0x4093; }
            // 48 fixed specialisations: one to three segments each, mostly with the usual values, a third with one field of one segment away
            for (int n = 0; n < 48; n++)
            {
                var sp = new SegSpec { Mask = 1 << rng.Next(6) | 1 << rng.Next(6) | (n % 5 == 4 ? 1 << rng.Next(6) : 0), Spm = n % 9 == 8 ? 0xffffu : 0xffffffffu };
                int odd = rng.Next(6), f = rng.Next(4); uint ks = cpu.SegSel[odd], kb = cpu.SegBase[odd], kl = cpu.SegLimit[odd], kf = cpu.SegFlags[odd];
                if (n % 3 == 2) { if (f == 0) cpu.SegSel[odd] = Pick(sels); else if (f == 1) cpu.SegBase[odd] = Pick(bases); else if (f == 2) cpu.SegLimit[odd] = Pick(lims); else cpu.SegFlags[odd] = Pick(fls); }
                for (int s = 0; s < 6; s++) { sp.Base[s] = cpu.SegBase[s]; sp.Span[s] = cpu.JSegSpan(s); sp.Lo[s] = cpu.JSegLo(s); }
                cpu.SegSel[odd] = ks; cpu.SegBase[odd] = kb; cpu.SegLimit[odd] = kl; cpu.SegFlags[odd] = kf;
                specs.Add(sp); FlowSpecId(sp);
            }
            // the last 6 get their gate only in the middle of the walk ("an id that has no gate yet")
            for (int n = 0; n < specs.Count - 6; n++) GateEnsure(specs[n], FlowSpecId(specs[n]));
            cpu.SegGen++; cpu._spm = cpu.SpMask = 0xffffffffu;

            // the caller: T0 = a mark, T1 = the entry, key register = [want]; call the stub; Arg1 = its answer; exit code 1 (7: T0 or T1 changed)
            byte* ent = (byte*)NativeMemory.AllocZeroed(64); ulong* want = (ulong*)NativeMemory.AllocZeroed(16);
            nint[] call = new nint[2];
            for (int v = 0; v < 2; v++)
            {
                X64R key = v == 0 ? X64Map.T2 : X64Map.T3;
                var a = new X64Asm(); int bad = a.NewLabel();
                a.MovRI64(X64Map.T0, 0x5151A7A7C3C3L); a.MovRI64(X64Map.T1, (long)ent);
                a.MovRI64(key, (long)want); a.MovRM(8, key, new X64M(key));
                a.CallTo(GateStub(key));
                a.MovRI(4, X64Map.T2, 0); a.SetccR(X64Cc.E, X64Map.T2);
                a.MovRI64(X64Map.T3, 0x5151A7A7C3C3L); a.AluRR(X64Alu.Cmp, 8, X64Map.T0, X64Map.T3); a.Jcc(X64Cc.NE, bad);
                a.MovRI64(X64Map.T3, (long)ent); a.AluRR(X64Alu.Cmp, 8, X64Map.T1, X64Map.T3); a.Jcc(X64Cc.NE, bad);
                a.MovRI(4, X64Map.ExitCode, 1); a.JmpTo(rt.ExitStub);
                a.Bind(bad); a.MovRI(4, X64Map.ExitCode, 7); a.JmpTo(rt.ExitStub);
                call[v] = rt.Install(a, out string? why);
                if (call[v] == 0) { Console.Error.WriteLine("x64 gate self-test: the caller could not be installed: " + why); return 90; }
            }

            long bad0 = 0, cmp = 0, yes = 0, real = 0, clob = 0, norec = 0; long[] kinds = new long[9];
            ulong gen = 1000;
            for (long i = 0; i < steps; i++)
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
                else if (what < 68) { cpu._spm = cpu.SpMask = cpu._spm == 0xffffffffu ? 0xffffu : 0xffffffffu; }
                else if (what < 70) gen++;
                if (ch) { cpu.SegGen++; real++; }
                if (i == steps / 2) for (int n = specs.Count - 6; n < specs.Count; n++) GateEnsure(specs[n], FlowSpecId(specs[n]));
                if (rng.Next(10) < 3) continue;                                // several changes between two syncs
                MemSegSync(cpu, h);                                             // (the dispatcher: before every native entry)
                *(ulong*)(h + XGwGen) = gen;
                for (int n = 1 + rng.Next(4); n > 0; n--)
                {
                    var sp = specs[rng.Next(specs.Count)]; int id = FlowSpecId(sp), src = FlowSpecId(specs[rng.Next(specs.Count)]);
                    if (rng.Next(8) == 0) src = 0;
                    uint pa = (uint)rng.Next(1 << 24); bool pg = rng.Next(2) == 0;
                    int kind = rng.Next(100) switch { < 52 => 0, < 62 => 1, < 69 => 2, < 77 => 3, < 87 => 4, < 92 => 5, < 95 => 6, < 98 => 8, _ => 7 };
                    // 0 the plain case; 1 no specialisation at the target; 2 another address; 3 the other paging bit; 4 an older generation;
                    // 5 an id over the cap; 6 the same key as wanted except the id (source = target id would be a hit: skipped); 7 no record;
                    // 8 a slot nothing was ever published in (no native address)
                    if (kind == 1) id = 0;
                    if (id == src) { if (src != 0) src = 0; else continue; }
                    ulong ekey = pa | (pg ? 1UL << 32 : 0) | (ulong)id << 33, wkey = pa | (pg ? 1UL << 32 : 0) | (ulong)src << 33;
                    if (kind == 2) ekey ^= 1UL << rng.Next(32);
                    if (kind == 3) ekey ^= 1UL << 32;
                    if (kind == 5) { id = GateCap + rng.Next(5000); ekey = pa | (pg ? 1UL << 32 : 0) | (ulong)id << 33; }
                    ulong egen = kind == 4 ? gen - 1 - (ulong)rng.Next(3) : gen;
                    nint keepRec = *(nint*)(h + XSeg);
                    if (kind == 7) { norec++; *(nint*)(h + XSeg) = 0; }   // (under GATEMUT=norec the gate reads through address 0: the process dies there, which is the catch)
                    *(ulong*)ent = ekey; *(ulong*)(ent + 8) = egen; *(nint*)(ent + 16) = kind == 8 ? 0 : call[0]; *want = wkey;
                    bool holds = cpu._spm == sp.Spm;
                    for (int s = 0; s < 6 && holds; s++) if ((sp.Mask >> s & 1) != 0 && !cpu.JSSameLive(s, sp.Base[s], sp.Span[s], sp.Lo[s])) holds = false;
                    bool gateThere = id != 0 && id < GateCap && _gateTab != null && _gateTab[id] != 0;
                    bool wantYes = kind != 2 && kind != 3 && kind != 4 && kind != 8 && (id == 0 || kind != 5 && kind != 7 && gateThere && holds);
                    X64ExitRec rec = default;
                    int rc = rt.EnterFast(h, call[rng.Next(2)], &rec);
                    *(nint*)(h + XSeg) = keepRec;
                    bool got = (rec.Arg1 & 1) != 0; cmp++; kinds[kind]++; if (wantYes) yes++;
                    if (rc != 1) { if (clob++ < 4) Console.Error.WriteLine($"x64 gate self-test: step {i}: the stub changed T0 or T1 (exit code {rc})"); }
                    if (got != wantYes) { if (bad0++ < 6) Console.Error.WriteLine($"x64 gate self-test: step {i}: the stub says {got} (case {kind}, target id {id} mask {sp.Mask:X2} spm {sp.Spm:X}, source id {src}, gate there {gateThere}), the plain rule says {wantYes} (holds {holds}, cpu spm {cpu._spm:X})"); }
                }
            }
            bool pass = bad0 == 0 && clob == 0 && cmp > 0 && yes > 0 && yes < cmp;
            Console.Error.WriteLine(GateSummary());
            Console.Error.WriteLine($"x64 gate self-test: {steps} steps, {real} real segment changes; stub compares {cmp} ({yes} 'chain'); by case: plain {kinds[0]}, no specialisation {kinds[1]}, another address {kinds[2]}, other paging bit {kinds[3]}, older generation {kinds[4]}, id over the cap {kinds[5]}, plain again {kinds[6]}, no record {kinds[7]}, empty slot {kinds[8]}; differences {bad0}, T0 / T1 changed {clob}; GATEMUT=\"{GateCfg.Mut}\": {(pass ? "PASS" : "FAIL")}");
            Console.Out.WriteLine($"x64 gate self-test: {(pass ? "PASS" : "FAIL")} (compares {cmp}, differences {bad0}, clobbers {clob})");
            return pass ? 0 : 3;
        }
    }
}
