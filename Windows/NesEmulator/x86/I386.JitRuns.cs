using System;
using System.Runtime.CompilerServices;

namespace NesEmulator.X86;

// Lane L12 (x64 megasprint, 2026-12-21): straight-line runs the sequential skip keeps out of the hot count.
//
// The sequential skip (I386.Jit.cs, JitSeqSkip) interprets the instructions right after a cold head without a table lookup, so only the
// head's visits count toward JITHOT: a head followed by 20 skipped instructions spends 21 interpreted steps a visit, yet needs the same
// 8192 visits as a lone instruction before its region is compiled (r9 split-14s: 69.1M of StarCraft's 88.5M interpreted steps, 103.6M of
// AoE's 130.6M, are such skipped steps).
//
// X86_JITRUNS=1 (default off): a new head's straight-line run is measured once (decoded forward to the first control transfer), and the
// head starts with the visits that make its region compile after about X86_JITRUNSHOT interpreted STEPS (default: JITHOT) instead of
// JITHOT visits: need = clamp(steps / runLength, X86_JITRUNSFLOOR, JITHOT). Runs shorter than X86_JITRUNSMIN (default 3) keep the plain
// count. Only WHEN a region is compiled changes (as with any other JITHOT), never what the code does: the region is found and built by
// the ordinary JitCompile / JitBuild.
// MEASURED 2026-12-21 (ZIRCON, C:/BrokenNes-work/x64sprint/reports/L12.md): exact (oracle SC / AoE 300M clean, hashes identical), interpreted
// steps -58% on both games, but SLOWER with the IL backend: +6 to +8% frame time even in a window with no compile work at all
// (X86_JITRUNSFREEZE control, N=5), about +10% while regions are still being compiled. Keep it off for IL. Which part of the loss is slow
// cold blocks and which is the larger code footprint slowing hot blocks is not separated.
// X86_JITRUNSSTAT=1: counters at process exit (heads by run length, credits, table evictions); with or without X86_JITRUNS.
public sealed partial class I386
{
    private static readonly bool JitRunsStat = Environment.GetEnvironmentVariable("X86_JITRUNSSTAT") == "1";
    /// <summary>X86_JITRUNSFREEZE=N (measurement control, default off; with or without X86_JITRUNS): N guest instructions after the first new
    /// head, no further region is asked for (the hot threshold becomes unreachable, the credit stops), so the frames after it carry no
    /// compile work in either arm of an A/B. One line on stderr when it takes effect. Exact like any other threshold.</summary>
    private static readonly long JitRunsFreeze = long.TryParse(Environment.GetEnvironmentVariable("X86_JITRUNSFREEZE"), out long jrz) && jrz > 0 ? jrz : 0;
    private bool _jrFreezeArmed, _jrFrozen;
    private long _jrCycle0;
    private static readonly bool JitRunsCredit = Environment.GetEnvironmentVariable("X86_JITRUNS") == "1";
    /// <summary>The hook's guard: off = the hook is one untaken static-readonly test on JitVisit's (cold, NoInlining) path.</summary>
    private static readonly bool JitRunsOn = JitRunsCredit || JitRunsStat || JitRunsFreeze > 0;
    private static readonly int JitRunsHot = int.TryParse(Environment.GetEnvironmentVariable("X86_JITRUNSHOT"), out int jrh) && jrh > 0 ? jrh : 0;   // (0: JITHOT; not read here - the order of static initializers across the partial files is not fixed)
    private static readonly int JitRunsFloor = int.TryParse(Environment.GetEnvironmentVariable("X86_JITRUNSFLOOR"), out int jrf) && jrf > 0 ? jrf : 256;
    private static readonly int JitRunsMin = int.TryParse(Environment.GetEnvironmentVariable("X86_JITRUNSMIN"), out int jrm) && jrm > 0 ? jrm : 3;
    private const int JitRunsMax = 64;

    /// <summary>X86_JITRUNSSTAT: new heads, heads credited, visits credited, evictions (an entry of another address overwritten), of which
    /// with compiled code / still counting with over 64 visits; heads by run length (compilable instructions).</summary>
    public long JrHeads, JrCredited, JrCreditVisits, JrEvict, JrEvictCode, JrEvictWarm;
    public readonly long[] JrLenHist = new long[JitRunsMax + 1];
    private static I386? _jrStatCpu;

    /// <summary>JitVisit's first hook (X86_JITRUNSSTAT only), before the entry is overwritten: new heads and evictions.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void JitRunEvict(ref JitEntry en, int ji, uint paddr)
    {
        if (_jrStatCpu == null) { _jrStatCpu = this; AppDomain.CurrentDomain.ProcessExit += (_, _) => _jrStatCpu?.JitRunsReport(); }
        JrHeads++;
        if (!en.Used || en.Start == paddr) return;
        JrEvict++;
        if (_jcd[ji] != null) JrEvictCode++;
        else if (en.Visits > 64 && !en.Failed && !en.Pending) JrEvictWarm++;
    }

    /// <summary>JitVisit's second hook: the visits a new head starts with beyond its first (0 = the plain count).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int JitRunCreditOf(uint paddr)
    {
        if (JitRunsFreeze > 0)
        {
            if (_jrFrozen) return 0;
            if (!_jrFreezeArmed) { _jrFreezeArmed = true; _jrCycle0 = Cycle; }
            else if (Cycle - _jrCycle0 >= JitRunsFreeze)
            {
                _jrFrozen = true; _jitHotNow = int.MaxValue;
                Console.Error.WriteLine($"jitruns: FROZEN after {Cycle - _jrCycle0} instr: posted {JitPosted} installed {JitCompiled} pending {_jitPending} worker-compile {JitEmitTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F0} ms");
                return 0;
            }
            if (!JitRunsCredit && !JitRunsStat) return 0;
        }
        int n = JitRunLength(paddr);
        if (JitRunsStat) JrLenHist[n]++;
        if (!JitRunsCredit || n < JitRunsMin) return 0;
        int need = Math.Clamp((JitRunsHot > 0 ? JitRunsHot : JitHot) / n, Math.Min(JitRunsFloor, JitHot), JitHot);
        int credit = JitHot - need;
        if (credit <= 0) return 0;
        if (JitRunsStat) { JrCredited++; JrCreditVisits += credit; }
        return credit;
    }

    /// <summary>The compilable instructions of the straight-line run from <paramref name="pa"/>: the head, then what the interpreter
    /// runs after it with the sequential skip armed (fall-through on the same page), up to and with the first jump / call / return /
    /// conditional jump. 0: the head itself is not a compilable form (its region would fail, or it is the last 16 bytes of the page).</summary>
    private int JitRunLength(uint pa)
    {
        uint page = pa >> 12;
        int n = 0;
        var e = new DEntry();
        for (int i = 0; i < JitRunsMax; i++)
        {
            if ((pa & 0xfff) >= 4096 - 16 || pa + 32 >= MemSize || (pa >> 12) != page) break;
            DcDecode(ref e, pa);
            if (e.Kind == DK_SLOW) break;
            if (e.Kind != DK_INTERP) n++;
            else if (i == 0) return 0;   // (an out-of-line head: nothing to gain from an early region)
            if (e.Kind is DK_JMP or DK_CALL or DK_RET or DK_JCC || e.Folds || e.Kind == DK_INTERP && e.Op == 1) break;
            pa += e.Len;
        }
        return n;
    }

    private void JitRunsReport()
    {
        var sb = new System.Text.StringBuilder();
        if (JitRunsFreeze > 0 || _jrFreezeArmed) sb.Append($"jitruns: instr since first head {Cycle - _jrCycle0} frozen {(_jrFrozen ? 1 : 0)} posted {JitPosted}\n");
        sb.Append($"jitruns: on {(JitRunsCredit ? 1 : 0)} hot {JitRunsHot} floor {JitRunsFloor} min {JitRunsMin} heads {JrHeads} credited {JrCredited} creditVisits {JrCreditVisits} evict {JrEvict} evictCode {JrEvictCode} evictWarm {JrEvictWarm}\njitruns: lenhist");
        for (int i = 0; i <= JitRunsMax; i++) if (JrLenHist[i] != 0) sb.Append($" {i}:{JrLenHist[i]}");
        Console.Error.WriteLine(sb.ToString());
    }
}
