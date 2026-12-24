using System;
using System.Runtime.CompilerServices;

namespace NesEmulator.X86;

// Lane S5-cover (x64 megasprint wave 3A, 2026-12-22): the code that never gets compiled.
// Report: C:/BrokenNes-work/x64sprint/reports/S5-cover.md (measurements, what was tried, what stays off).
//
// X86_X64COLDSAMPLE=N (default off; N = 2..64, a power of two; works with either back end, the name follows the wave's convention):
// a cheaper lookup for cold heads. Today every interpreted instruction that is not covered by the sequential skip looks its address
// up in the 16 MB entry table (JitTry) to count one visit toward JITHOT: 17.6 M (StarCraft) / 26.2 M (AoE) lookups per 2000 frames
// that find nothing to run, each a likely cache miss. With the switch a bitmap (one bit per 2^X86_X64COLDSHIFT bytes of guest memory,
// default 16 bytes: 0.5 MB for 64 MB of RAM, and the heads of code being interpreted sit next to each other in it) says whether any
// entry there has compiled code or a failed start. Where it says no, only one visit in N (a Weyl sequence, no pattern of the guest
// can lock onto it) does the real lookup, and that one counts N visits. Everything else answers at once what the real lookup would
// have answered: "interpret, the sequential skip is armed".
// Exact: only WHEN a region is asked for changes (the class of X86_JITHOT), never what any code does. Deterministic with X86_JITSYNC.
// Off: CvOn is a static readonly false, the hook in Step1 folds to the old call and nothing here is allocated or run.
// Not combined with X86_JITADAPT (its epoch samples need every visit count): with both set this switch stays off, said on stderr.
// X86_X64COLDSTAT=1: counters at process end (skipped lookups, real lookups, and the bitmap's misses, which must stay 0).
//
// X86_X64DEMOTE=T (default off; T = 1..64 retired instructions per run): a region that does not pay is given back to the interpreter.
// The first X86_X64DEMOTERUNS (default 4096) runs of a region from Exec1 are counted with the guest instructions they retired (the
// blocks a run chains or links into included); a region whose runs retire fewer than T instructions on average is taken out of the
// dispatch table and its addresses count toward JITHOT again from a value they never come back from (about 10^9 visits below it).
// What that is for: every entry of a block from Exec1 costs a fixed amount (the lookup, the byte check, the dispatcher, the entry and
// exit stubs), and a region that leaves after one or two instructions (Win98's ring-0 thunks full of segment loads) pays it every time.
// Exact for the same reason as above: the interpreter runs that code instead. Counted and printed at process end (never silent).
// Works with either back end. The region's code stays in the variant table (a chain or a link into it stays valid).
// X86_X64DEMOTERETRY: a region given back is tried again later (see CvRetry); X86_X64DEMOTEAGAIN=1: a region that passed is judged again.
public sealed partial class I386
{
    private static int CvEnvPow2(string name, int lo, int hi)
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable(name), out int v) || v < lo) return 0;
        return (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Min(v, hi));
    }
    private static readonly bool CvStat = Environment.GetEnvironmentVariable("X86_X64COLDSTAT") == "1";
    /// <summary>X86_X64CVMUT=n (tests only, default 0): a planted error in this file's code, to prove a tool catches it.
    /// 1: the 1000th lookup answered from the bitmap flips a bit of EAX. 2: the 1000th judged run flips a bit of EAX.
    /// 3: JitRegister's marks are left out (the bitmap misses compiled code). 4: a real lookup counts 1 visit, not N.
    /// 5: the demote test is inverted (the regions that pay are given back).</summary>
    private static readonly int CvMut = int.TryParse(Environment.GetEnvironmentVariable("X86_X64CVMUT"), out int cm) ? cm : 0;
    private long _cvMutN;
    private static readonly int CvSample = CvPick();
    private static readonly bool CvOn = CvSample > 1;
    private static readonly int CvShift = int.TryParse(Environment.GetEnvironmentVariable("X86_X64COLDSHIFT"), out int cs) ? Math.Clamp(cs, 2, 12) : 4;
    /// <summary>A real lookup when the Weyl counter lands under this (2^32 / N).</summary>
    private static readonly uint CvThresh = CvSample > 1 ? (uint)(0x1_0000_0000UL / (ulong)CvSample) : 0;
    private static int CvPick()
    {
        int n = CvEnvPow2("X86_X64COLDSAMPLE", 2, 64);
        if (n > 1 && Environment.GetEnvironmentVariable("X86_JITADAPT") == "1")
        {
            Console.Error.WriteLine("x86 coldsample: *** X86_X64COLDSAMPLE is OFF in this run *** it is not combined with X86_JITADAPT (the epoch samples need every visit count)");
            return 0;
        }
        return n;
    }

    /// <summary>X86_X64COLDSEEN=0 turns this part off (default on with X86_X64COLDSAMPLE): a lookup answered from the bitmap leaves a
    /// "run here" bit (one per 4 bytes of guest memory), which region discovery takes as "seen" (JitSeen). Without it an address the
    /// CPU has run fewer than about N times usually has no table entry yet, discovery leaves it out, and the regions come out smaller
    /// and more numerous (StarCraft, 300 frames, synchronous: 240 regions instead of 177).</summary>
    private static readonly bool CvSeenOn = CvOn && Environment.GetEnvironmentVariable("X86_X64COLDSEEN") != "0";
    private byte[]? _cvSeen;
    private bool CvSeen(uint pa) { var s = _cvSeen; uint i = pa >> 5; return s != null && i < (uint)s.Length && (s[i] >> (int)((pa >> 2) & 7) & 1) != 0; }
    private byte[]? _cvBits;
    private uint _cvTick;
    /// <summary>X86_X64COLDSTAT: lookups answered from the bitmap, real lookups made where the bitmap said "nothing here", and of those
    /// the ones that found compiled code or a failed start after all (a mark is missing: must be 0) / a region still being compiled
    /// (harmless: interpreted either way).</summary>
    public long CvSkips, CvFulls, CvMiss, CvPend;
    private static I386? _cvStatCpu;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CvInit()
    {
        if (CvSeenOn) _cvSeen = new byte[(MemSize >> 5) + 2];
        _cvBits = new byte[(MemSize >> (CvShift + 3)) + 1];
        if ((CvStat || BackendEnv != null) && _cvStatCpu == null) { _cvStatCpu = this; AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Console.Error.WriteLine(_cvStatCpu?.CvReport()); } catch (Exception) { } }; }
    }
    public string CvReport() => $"x86 coldsample: on 1 in {CvSample}, {1 << CvShift} bytes per bit; lookups answered from the bitmap {CvSkips}, real lookups there {CvFulls}, bitmap misses {CvMiss} (must be 0), pending found {CvPend}" + (CvStat ? "" : " (counts need X86_X64COLDSTAT=1)");

    /// <summary>Step1's hook: JitTry, or the bitmap's answer for an address where no entry has code.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int CvTry(uint paddr)
    {
        var b = _cvBits;
        uint i = paddr >> (CvShift + 3);
        if (b != null && i < (uint)b.Length && (b[i] >> (int)((paddr >> CvShift) & 7) & 1) == 0)
        {
            if ((_cvTick += 0x9E3779B9u) >= CvThresh)
            {
                if (CvStat) CvSkips++;
                if (CvMut == 1 && ++_cvMutN == 1000) { _h.R0 ^= 0x100; Console.Error.WriteLine("x86 coldsample: *** X86_X64CVMUT=1: planted error made (EAX bit 8 flipped) ***"); }
                if (CvSeenOn) { var sn = _cvSeen!; uint si = paddr >> 5; if (si < (uint)sn.Length) sn[si] |= (byte)(1 << (int)((paddr >> 2) & 7)); }
                if (JtWhyOn) _jtWhy = 5;
                _seqArm = true;   // (what JitTry does for an entry still counting, or new)
                return JIT_DECLINE;
            }
            return CvFull(paddr);
        }
        if (b == null) CvInit();
        return JitTry(paddr);
    }

    /// <summary>The one real lookup in N at an unmarked address: it stands for N visits.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int CvFull(uint paddr)
    {
        int ji = JitIndex(paddr);
        if (CvStat)
        {
            CvFulls++;
            ref var e0 = ref _je[ji];
            if (e0.Used && e0.Start == paddr && e0.C16 == _c16 && e0.Pg == ((Cr0 & CR0_PG) != 0)) { if (_jcd[ji] != null || e0.Failed) CvMiss++; else if (e0.Pending) CvPend++; }
        }
        int rc = JitTry(paddr);
        ref var en = ref _je[ji];
        if (rc == JIT_DECLINE && en.Used && en.Start == paddr && !en.Failed && !en.Pending && _jcd[ji] == null && en.Visits > 0 && CvMut != 4) en.Visits += CvSample - 1;
        return rc;
    }

    /// <summary>An entry at <paramref name="pa"/> gets code, or is a failed start: every visit there looks it up from now on.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CvMark(uint pa)
    {
        if (_cvBits == null) CvInit();
        var b = _cvBits!;
        uint i = pa >> (CvShift + 3);
        if (i < (uint)b.Length) b[i] |= (byte)(1 << (int)((pa >> CvShift) & 7));
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CvMarkAll(uint[] pas) { if (CvMut == 3) return; foreach (uint pa in pas) CvMark(pa); }

    // ---------------------------------------------------------------------------------------------------------------- X86_X64DEMOTE
    private static readonly int CvDemoteMin = int.TryParse(Environment.GetEnvironmentVariable("X86_X64DEMOTE"), out int dm) && dm > 0 ? Math.Min(dm, 64) : 0;
    private static readonly bool CvDemoteOn = CvDemoteMin > 0;
    /// <summary>X86_X64DEMOTEAGAIN=1 (default off): a region that passed is judged again over its next X86_X64DEMOTERUNS runs, for ever
    /// (a region can stop paying later: another caller, a segment specialisation that no longer holds).</summary>
    private static readonly bool CvDemoteAgain = Environment.GetEnvironmentVariable("X86_X64DEMOTEAGAIN") == "1";
    private static readonly int CvDemoteRuns = int.TryParse(Environment.GetEnvironmentVariable("X86_X64DEMOTERUNS"), out int dr) && dr > 0 ? Math.Clamp(dr, 16, 16384) : 4096;
    /// <summary>X86_X64DEMOTE: regions judged, regions given back to the interpreter, their guest instructions, table entries cleared.</summary>
    public long CvJudged, CvDemoted, CvDemotedInstrs, CvDemotedEntries;
    private static I386? _cvDemCpu;
    public string CvDemoteReport() => $"x86 demote: under {CvDemoteMin} retired per run over the first {CvDemoteRuns} runs; regions judged {CvJudged}, GIVEN BACK to the interpreter {CvDemoted} ({CvDemotedInstrs} guest instructions, {CvDemotedEntries} table entries; a region given back twice counts twice), installs refused later {CvVetoes}, new trials {CvRetrials} (retry {CvRetry}, kept after one {CvRetrialKept})";

    /// <summary>X86_X64DEMOTERETRY=E (default 1200, 0 = never): a region that was given back gets another trial once E * 2^20 clock units
    /// (E = 1200: about 600 frames of these games) have passed since, twice as long after every further time it is given back (at most
    /// 64 times as long). The first runs of a region can be untypical (the block it chains into is not compiled yet, a state was just
    /// loaded): without this one early judgment would hold for the rest of the session. A trial costs the judge window's runs.</summary>
    private static readonly int CvRetry = int.TryParse(Environment.GetEnvironmentVariable("X86_X64DEMOTERETRY"), out int rt) && rt >= 0 ? rt : 1200;
    /// <summary>JitCompile's hook: the start of a region that was given back has counted up to JITHOT again. While memory still holds the
    /// bytes it was compiled from it is not installed again (JitCompile would find the old code in the variant table and install it,
    /// judged already), unless its time for another trial has come: then it is judged anew. Other bytes there: a new region.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool CvVeto(ref JitEntry en)
    {
        if (CvDemoted == 0) return false;
        if (JitFindVariant(en.Start | (_c16 ? 1UL << 32 : 0) | ((Cr0 & CR0_PG) != 0 ? 1UL << 33 : 0)) is not JitCode v || v.CvRuns >= 0) return false;
        if (CvRetry > 0 && ((int)(Cycle >> 20) - v.CvRet >= (long)CvRetry << Math.Min(v.CvBack - 1, 6) || CvMut == 6))   // (CVMUT=6, planted: no wait)
        {
            v.CvRuns = 0; v.CvRet = 0; v.CvDone = false; CvRetrials++;   // (JitCompile goes on: it finds this code and installs it)
            return false;
        }
        en.Visits = CvRetry > 0 ? 0 : int.MinValue / 2; CvVetoes++;
        return true;
    }
    public long CvRetrials, CvRetrialKept;
    public long CvVetoes;

    /// <summary>JitTry's hook: one of a region's first runs from Exec1 (the run itself is JitTry's own three lines).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int CvJudge(JitCode code, int k)
    {
        long s0 = _steps;
        int rc = PcMachine.TimeProbe ? JitRunTimed(code, k) : !JitRunSlow ? (Flat ? JitFlatRun(code, k) : JRun(code, k)) : JitStats ? JitRunCounted(code, k) : JitRunCensus(code, k);
        if (CvMut == 2 && rc == OK && ++_cvMutN == 1000) { _h.R0 ^= 0x100; Console.Error.WriteLine("x86 demote: *** X86_X64CVMUT=2: planted error made (EAX bit 8 flipped) ***"); }
        if (rc == OK) code.CvRet += (int)Math.Min(1 << 16, s0 - _steps + 1);   // (as JitRunCounted counts Retired; a declined entry retired nothing)
        if (++code.CvRuns < CvDemoteRuns) return rc;
        CvJudged++;
        bool pays = ((long)code.CvRet >= (long)CvDemoteMin * code.CvRuns) != (CvMut == 5);
        if (pays && CvDemoteAgain) { code.CvRuns = 0; code.CvRet = 0; } else code.CvDone = true;
        if (_cvDemCpu == null) { _cvDemCpu = this; AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Console.Error.WriteLine(_cvDemCpu?.CvDemoteReport()); } catch (Exception) { } }; }
        if (pays) { if (code.CvBack > 0 && !CvDemoteAgain) CvRetrialKept++; return rc; }
        CvDemoted++; CvDemotedInstrs += code.Count;
        code.CvRuns = -1; code.CvRet = (int)(Cycle >> 20); code.CvBack++; code.CvDone = true;   // (given back: CvVeto reads these)
        foreach (uint pa in code.Addrs)
        {
            int ji = JitIndex(pa);
            if (_jcd[ji] != code) continue;
            ref var e = ref _je[ji];
            _jcd[ji] = null; e.Failed = false; e.Pending = false; e.K = 0;
            e.Visits = CvRetry > 0 && pa == code.Start ? 0 : int.MinValue / 2;   // (the start asks again every JITHOT visits: CvVeto decides; the others never ask)
            CvDemotedEntries++;
        }
        return rc;
    }
}
