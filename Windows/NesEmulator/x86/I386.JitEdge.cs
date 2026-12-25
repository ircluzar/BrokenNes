// X86_JITEDGE=1 (x64 megasprint, lane PE200; reports/COLD2-PLAN.md section 4, "PE", the page-end rule; TRIAL, default off, hash-identical when off).
//
// WHAT. Step1 takes its fast fetch path only for an instruction that starts 16+ bytes before the end of its page, and only that path
// looks a compiled block up. So an instruction in the last 16 bytes of a page is never looked up and never compiled, however hot it is
// (StarCraft runs one such loop 150 times a frame for ever). With the switch:
//   - Step1's slow fetch path looks a block up (JitTry: the same entry, the same visit count) for an instruction in the last 16 bytes
//     of the page that IS the cached fetch page after Peek8, under the fast path's own CS-limit tests (EdgeTry);
//   - the region walk (JitCompile) takes such an instruction when it ENDS INSIDE the page (EdgeOk). A region still never goes on into
//     the next page, and an instruction that crosses the page end stays with the interpreter.
//
// WHY IT IS EXACT. For such an instruction today's interpreter does this: Peek8 reads its first byte from the cached fetch page (no
// translation when the page is the cached one), every further byte comes through Peek8 / Fetch16Slow / Fetch32Slow from the same cached
// page (it ends inside the page), and because the cached fetch pointer (_ifPaddr) is 0 a CMP / TEST there does NOT fold with a JZ / JNZ
// after it (TryJcc8 returns at once) and a spin is not skipped. A compiled instruction does the same thing with the same clock and one
// step, provided its DEntry has no fold: so an instruction in the last 16 bytes never gets Folds (the JZ / JNZ after it is its own
// instruction, as in the interpreter). An out-of-line instruction (DK_INTERP) runs through Step1(false), which takes the slow path by
// the same address test, so it is the interpreter's own. Nothing reads a byte of the next physical page.
// No emitter change: both back ends compile from the DEntry list. A block entry at such an address is reached from Step1 (EdgeTry),
// or by the x64 chain through a published table entry (published only after the dispatcher entered it from Step1; the chain's own
// tests - budget, generation, key, for another page the CS limit of 4 GB and the read tag - then stand for Peek8 on a TLB hit, as for
// every other entry). The IL back end's JExitLink never links to such an address (its own 4096 - 16 test): it returns to Exec1.
//
// Switches: X86_JITEDGE=1 on; X86_JITEDGESTAT=1 counters at exit (stderr, `edge:` lines; counts only, also with the switch off);
// X86_JITEDGEPROBE=<hex physical page>[,<page>...] wall time of everything Exec1 does while the next instruction is on one of those
// physical pages (the probe of test 2; changes no guest state); X86_JITEDGEMUT=n planted errors (tests only): 1 the walk takes an
// instruction that crosses the page end, 2 an instruction in the last 16 bytes folds with the JZ / JNZ after it (also one read from
// the next physical page), 3 the lookup does not test that the page is the cached fetch page, 4 the lookup does not test the CS limit,
// 5 (lane PEFIX) LinkFind takes a target in the last 16 bytes of the cached fetch page from the TLB (the old test; caught by rvpe-stale), 6 LinkFind without
// the CS-limit tests (EdgeLinkOk: proven equal, must stay IDENTICAL), 7 (lane PEFIX2) EdgeTry takes the last 16 bytes under A0000h (caught by rvpf-9f).

using System.Runtime.CompilerServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    internal static readonly bool JitEdge = Environment.GetEnvironmentVariable("X86_JITEDGE") == "1";
    internal static readonly bool EdgeStat = Environment.GetEnvironmentVariable("X86_JITEDGESTAT") == "1";
    private static readonly int EdgeMut = int.TryParse(Environment.GetEnvironmentVariable("X86_JITEDGEMUT"), out var emu) ? EdgeMutSay(emu) : 0;
    private static int EdgeMutSay(int m) { if (m != 0) Console.Error.WriteLine($"x86 jit: X86_JITEDGEMUT={m}: the page-end rule is WRONG ON PURPOSE in this process (a planted error)"); return m; }

    // counters (X86_JITEDGESTAT=1): 0 Exec1 steps the interpreter ran, 1 of them on the slow fetch path, 2 slow steps in the last 16 bytes
    // of the cached fetch page that end inside the page, 3 that cross its end, 4 length unknown, 5 edge lookups, 6 lookups that ran a block,
    // 7 regions built, 8 regions that hold an instruction of the last 16 bytes, 9 such instructions in regions, 10 instructions in regions,
    // 11 walk: refused (crosses the page end), 12 walk: fold withheld, 13 lookups refused by the CS limit, 14 slow steps on another page / not cached
    internal static readonly long[] EdgeN = new long[18];
    private static readonly Dictionary<uint, long> EdgeAt = new();
    private static int _edgeHook;
    private void EdgeHookExit() { if (System.Threading.Interlocked.Exchange(ref _edgeHook, 1) == 0) AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { EdgeReport(); } catch (Exception ex) { Console.Error.WriteLine("edge: report failed: " + ex.Message); } }; }

    /// <summary>Step1's slow fetch path, after Peek8 read the first byte: a compiled block from an instruction in the last 16 bytes of the
    /// cached fetch page (OK / FAIL / JIT_END as JitTry; JIT_DECLINE: interpret it, as without the switch).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int EdgeTry(uint laddr)
    {
        if ((laddr & 0xfff) < 4096 - 16) return JIT_DECLINE;   // (X86_NOPAGEMISS, or the fast path's LimNear: as without the switch)
        if (((ulong)laddr ^ _ifLaddr) >= 4096 && EdgeMut != 3) return JIT_DECLINE;   // (Peek8 did not cache this page: device memory, the top of RAM, a page past the CS limit)
        if (!JitOn || _interp) return JIT_DECLINE;
        if ((LimNear(Ip) || LimPage(Ip, laddr)) && EdgeMut != 4) { if (EdgeStat) EdgeN[13]++; return JIT_DECLINE; }
        uint paddr = _ifXaddr ^ laddr;
        // Peek8 never caches the fetch page FROM such an address (pa + 16 is device memory: the last 16 bytes under A0000h), only from the page's first 4080
        // bytes. A block entered here would be published, and a native chain from another page would then enter it and make this page the fetch page, which
        // the interpreter does not do. Every published entry in the last 16 bytes comes through here, so refusing it here keeps all chains out (rvpf-9f).
        if (InIoMem(paddr + 16) && EdgeMut != 7) return JIT_DECLINE;
        if (EdgeMut == 3 && paddr + 32 >= MemSize) return JIT_DECLINE;
        if (EdgeStat) EdgeN[5]++;
        _seqArm = false;
        int rc = JitTry(paddr);
        if (rc == JIT_DECLINE) { if (JitStats) JitCountInterp(paddr); return JIT_DECLINE; }
        if (EdgeStat) EdgeN[6]++;
        return rc;
    }

    /// <summary>The region walk: may the instruction <paramref name="e"/> at <paramref name="pa"/> (in the last 16 bytes of its page) be in a region?
    /// Only when it ends inside the page.</summary>
    private bool EdgeOk(in DEntry e, uint pa)
    {
        if (((pa & 0xfff) + e.Len <= 4096) || EdgeMut == 1) return true;
        if (EdgeStat) EdgeN[11]++;
        return false;
    }
    /// <summary>The region walk: no fold for an instruction of the last 16 bytes (the interpreter's TryJcc8 does nothing on the slow fetch path).</summary>
    private bool EdgeNoFold(uint pa) { if (EdgeMut == 2) return false; if (EdgeStat) EdgeN[12]++; return true; }

    /// <summary>Lane PEFIX. LinkFind (X64Backend.Link.cs), a target in the last 16 bytes of the cached fetch page: may it be entered? The same two
    /// CS-limit tests as EdgeTry, so that the two ways into such a block ask the same questions.
    /// They are not needed for the result: LinkFind gets here only under a 4 GB limit or after DosLimFind, which under part 80 refused every page
    /// that runs past the limit. So LimPage is false (4 GB limit: except an Ip whose page wraps past 4 GB, where no byte of an instruction that ends
    /// inside the page is past the limit), and LimNear can only be true because the limit lies in the first bytes of the NEXT page; the region holds
    /// only instructions that end inside this page, so all their bytes are inside the limit, and LimNear's only effect (fetch byte by byte, no fold)
    /// is what an instruction of the last 16 bytes gets anyway. X86_JITEDGEMUT=6 takes the test out: every program must stay IDENTICAL.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool EdgeLinkOk(uint ip, uint laddr)
    {
        if (!(LimNear(ip) || LimPage(ip, laddr)) || EdgeMut == 6) { if (EdgeStat) EdgeStatLink(laddr); return true; }
        if (EdgeStat) EdgeN[13]++;
        return false;
    }
    /// <summary>Counts only: 15 LinkFind targets in the last 16 bytes of the cached fetch page; of them [16] the TLB disagrees with that page, [17] not in the TLB.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EdgeStatLink(uint laddr)
    {
        if (_edgeHook == 0) EdgeHookExit();
        uint lp = laddr >> 12; int ix = TlbIdx(lp); EdgeN[15]++;
        if ((Cr0 & CR0_PG) == 0) return;
        if (_tlbLpgno[ix] != lp) EdgeN[17]++; else if (_tlbXaddr[ix] != _ifXaddr) EdgeN[16]++;
    }

    /// <summary>Lane PEFIX, a second finding (NOT part of X86_JITEDGE, any page offset): X86_X64ABAFIX=1. A native run that chains from linear page A to B
    /// and back to A leaves with the fetch page still cached as A, so FlowChainExitSlow / LinkExitSlow keep its OLD physical page; when the TLB entry
    /// of A changed under the running code (a PTE written and not flushed, its TLB entry pushed out and read again), the interpreter, which cached B
    /// in between, takes A from the TLB. With the switch the physical page is compared too. Program pf-aba.
    /// Lane PEFIX2 (review REV-PEFIX issue 2), the same switch: those exits do their work once per table entry (LastP; LinkExit's CurP), but an entry is keyed
    /// by the PHYSICAL address: the same block at another linear page of the same frame is the same entry. So 'already done' now means the same entry AND the
    /// same XIpD. Those two give the linear address: la = CS base + XIpD + the entry's IpRel, and the CS base changes only in an interpreter step, after
    /// which LinkFind sets all four fields (or the run goes on at the same linear address, or ends). Program rvpf-alias.
    /// X86_X64ABAMUT=n (planted errors, tests only): 1 LinkExit does not compare XIpD, 2 the two slow exits do not, 3 they do not compare the physical page,
    /// 4 LinkFind does not note the XIpD, 5 the slow exits do not note it.</summary>
    internal static readonly bool AbaFix = Environment.GetEnvironmentVariable("X86_X64ABAFIX") == "1";
    internal static readonly int AbaMut = int.TryParse(Environment.GetEnvironmentVariable("X86_X64ABAMUT"), out var amu) ? AbaMutSay(amu) : 0;
    private static int AbaMutSay(int m) { if (m != 0) Console.Error.WriteLine($"x86 x64: X86_X64ABAMUT={m}: the chain exits' fetch-page rule is WRONG ON PURPOSE in this process (a planted error)"); return m; }

    // ---- counters and probe (no guest state)
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EdgeStatSlow(uint laddr)
    {
        if (_edgeHook == 0) EdgeHookExit();
        EdgeN[1]++;
        if (((ulong)laddr ^ _ifLaddr) >= 4096 || (laddr & 0xfff) < 4096 - 16) { EdgeN[14]++; return; }
        uint pa = _ifXaddr ^ laddr;
        if (pa + 32 >= MemSize) { EdgeN[4]++; return; }
        int len = DcLength(pa, out _);
        if (len <= 0) { var e = new DEntry(); DcDecodeFast(ref e, pa); len = e.Kind != DK_SLOW ? e.Len : 0; }
        EdgeN[len <= 0 ? 4 : (pa & 0xfff) + len <= 4096 ? 2 : 3]++;
        EdgeAt[pa] = EdgeAt.GetValueOrDefault(pa) + 1;
    }
    private void EdgeStatBuild(uint[] pas)
    {
        if (_edgeHook == 0) EdgeHookExit();
        int n = 0; foreach (uint p in pas) if ((p & 0xfff) >= 4096 - 16) n++;
        EdgeN[7]++; EdgeN[10] += pas.Length; if (n > 0) { EdgeN[8]++; EdgeN[9] += n; }
    }
    private void EdgeReport()
    {
        Console.Error.WriteLine($"edge: X86_JITEDGE={(JitEdge ? 1 : 0)} mut {EdgeMut}; interpreted steps {EdgeN[0]}, on the slow fetch path {EdgeN[1]} (another page or not cached {EdgeN[14]}); last 16 bytes of the cached page: end inside {EdgeN[2]}, cross the end {EdgeN[3]}, length unknown {EdgeN[4]}; edge lookups {EdgeN[5]}, ran a block {EdgeN[6]}, refused by the CS limit {EdgeN[13]}; regions built {EdgeN[7]} ({EdgeN[10]} instructions), with an instruction of the last 16 bytes {EdgeN[8]} ({EdgeN[9]} instructions); walk refused (crosses) {EdgeN[11]}, folds withheld {EdgeN[12]}; LinkFind targets in the last 16 bytes of the cached page {EdgeN[15]} (the TLB disagrees {EdgeN[16]}, not in the TLB {EdgeN[17]})");
        foreach (var kv in EdgeAt.OrderByDescending(x => x.Value).Take(12)) Console.Error.WriteLine($"edge:   pa {kv.Key:X8}: {kv.Value} interpreted steps");
        if (EdgeProbePages != null)
        {
            double f = 1e9 / System.Diagnostics.Stopwatch.Frequency;
            long c0 = System.Diagnostics.Stopwatch.GetTimestamp(); long sink = 0; for (int i = 0; i < 1000000; i++) sink += System.Diagnostics.Stopwatch.GetTimestamp() - System.Diagnostics.Stopwatch.GetTimestamp();
            double pair = (System.Diagnostics.Stopwatch.GetTimestamp() - c0) * f / 1e6;
            Console.Error.WriteLine($"edgeprobe: pages {string.Join(",", EdgeProbePages.Select(p => p.ToString("X")))}: Exec1 iterations in all {EdgeProbeAll}; started on the pages {EdgeProbeN}, ns {EdgeProbeTicks * f:F0}, guest instructions {EdgeProbeIns}, visits {EdgeProbeVisits}; of them started in the last 16 bytes {EdgeProbeEN}, ns {EdgeProbeETicks * f:F0}, guest instructions {EdgeProbeEIns}; one timer pair costs {pair:F1} ns (sink {sink & 1})");
        }
    }

    // X86_JITEDGEPROBE: the wall time of every Exec1 iteration (one interpreted instruction, or one entry into compiled code with everything
    // chained behind it) whose first instruction is on a probed physical page, and the guest instructions (Cycle) it retired.
    internal static readonly uint[]? EdgeProbePages = Environment.GetEnvironmentVariable("X86_JITEDGEPROBE") is string epp && epp.Length > 0 ? epp.Split(',').Select(s => Convert.ToUInt32(s, 16)).ToArray() : null;
    internal static readonly bool EdgeProbe = EdgeProbePages != null;
    internal static long EdgeProbeN, EdgeProbeTicks, EdgeProbeIns, EdgeProbeVisits;
    internal static long EdgeProbeEN, EdgeProbeETicks, EdgeProbeEIns, EdgeProbeAll;
    private bool _edgeProbeIn;
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int Step1EdgeProbe()
    {
        if (_edgeHook == 0) EdgeHookExit();
        uint laddr = SegBase[SEG_CS] + NextIp;
        bool hit = false;
        if (((ulong)laddr ^ _ifLaddr) < 4096) { uint pg = (_ifXaddr ^ laddr) >> 12; foreach (uint p in EdgeProbePages!) if (p == pg) hit = true; }
        EdgeProbeAll++;
        if (!hit) { _edgeProbeIn = false; return Step1(true); }
        if (!_edgeProbeIn) { _edgeProbeIn = true; EdgeProbeVisits++; }
        long c0 = Cycle, t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        int r = Step1(true);
        long dt = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        EdgeProbeTicks += dt; EdgeProbeN++; EdgeProbeIns += Cycle - c0;
        if ((laddr & 0xfff) >= 4096 - 16) { EdgeProbeETicks += dt; EdgeProbeEN++; EdgeProbeEIns += Cycle - c0; }
        return r;
    }
}
