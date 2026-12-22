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
public sealed partial class I386
{
    private static int CvEnvPow2(string name, int lo, int hi)
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable(name), out int v) || v < lo) return 0;
        return (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Min(v, hi));
    }
    private static readonly bool CvStat = Environment.GetEnvironmentVariable("X86_X64COLDSTAT") == "1";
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
        if (rc == JIT_DECLINE && en.Used && en.Start == paddr && !en.Failed && !en.Pending && _jcd[ji] == null && en.Visits > 0) en.Visits += CvSample - 1;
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
    private void CvMarkAll(uint[] pas) { foreach (uint pa in pas) CvMark(pa); }
}
