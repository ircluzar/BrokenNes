// X86_JITADAPT=1 (x64 megasprint lane L11, coverage; default OFF): an adaptive compile threshold.
//
// The fixed rule: an address is compiled when it has been reached JitHot (8192) times. Code that comes back every frame but only a
// few times each (rare branches off hot code, per-frame housekeeping) stays interpreted for minutes: CEILING9 measured ~24% (StarCraft)
// and ~36% (AoE) of Exec1 in interpreted steps. A lower fixed threshold loses on bursts of run-once code (boot, a state load: the
// background compiler falls behind, see JitHot's history), so the early rule here asks for evidence that the code RECURS:
//
//   per address  an address counted in JaEpochs distinct epochs (an epoch = 2^JaShift guest instructions, about a frame and a half),
//                sampled every JaSample-th visit, is compiled then (at least JaSample * JaEpochs visits), JitHot at the latest;
//   per page     every invalidation / dropped compile on a physical page (the entry is found counting again from zero) doubles
//                the epochs its addresses need (every 2^JaChurnShift events), up to the fixed rule: invalidation-churn backoff;
//   queue        nothing early while more than JaPend regions wait for the background compiler (a burst keeps the fixed rule).
//
// Exactness: only WHEN a region is asked for changes, never what compiled code does (the same class as X86_JITHOT / X86_JITHOTPG /
// X86_JITBACKP). Off: JitAdapt is a static readonly false, the .NET JIT folds the hook away and JitTry's old expression runs
// untouched: nothing here is allocated or called. Deterministic with X86_JITSYNC (guest instruction counts only, nothing pending).
// The visit count itself stays in JitEntry.Visits as before (SuperWarm reads it); the epoch samples live in a side table.
// Not combined with X86_JITHOTQ (it keeps counting pending entries) or X86_JITHOTPG: with either set the switch stays off, loudly.

using System.Runtime.CompilerServices;

namespace NesEmulator.X86;

public sealed partial class I386
{
    private static int JaEnv(string name, int dflt, int lo, int hi) => int.TryParse(Environment.GetEnvironmentVariable(name), out int v) ? Math.Clamp(v, lo, hi) : dflt;
    /// <summary>X86_JA_SAMPLE (power of two, default 16): the epoch is looked at every that many visits of an address.</summary>
    private static readonly int JaSample = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)JaEnv("X86_JA_SAMPLE", 16, 1, 4096));
    /// <summary>X86_JA_EPOCHS (default 8): distinct sampled epochs an address needs to be compiled early.</summary>
    private static readonly int JaEpochs = JaEnv("X86_JA_EPOCHS", 8, 1, 255);
    /// <summary>X86_JA_SHIFT (default 22): an epoch is 2^shift guest instructions (Cycle).</summary>
    private static readonly int JaShift = JaEnv("X86_JA_SHIFT", 22, 8, 40);
    /// <summary>X86_JA_PEND (default 4): no early compile while more regions than this wait for the background compiler.</summary>
    private static readonly int JaPend = JaEnv("X86_JA_PEND", 4, 0, 1 << 20);
    /// <summary>X86_JA_CHURN (default 1): every 2^this churn events on a page double the epochs its addresses need (-1 = 99: no backoff).</summary>
    private static readonly int JaChurnShift = JaEnv("X86_JA_CHURN", 1, 0, 99);
    /// <summary>X86_JITADAPT=1: the adaptive threshold (this file). The hook in JitTry reads only this when it is off.</summary>
    private static readonly bool JitAdapt = JaSwitch();
    private static bool JaSwitch()
    {
        if (Environment.GetEnvironmentVariable("X86_JITADAPT") != "1") return false;
        string? clash = Environment.GetEnvironmentVariable("X86_JITHOTQ") == "1" ? "X86_JITHOTQ" : JaEnv("X86_JITHOTPG", 0, 0, int.MaxValue) > 0 ? "X86_JITHOTPG" : null;
        if (clash != null) { Console.Error.WriteLine($"jitadapt: OFF - X86_JITADAPT=1 was asked for but {clash} is set (not combined): the fixed threshold runs"); return false; }
        Console.Error.WriteLine($"jitadapt: ON sample {JaSample} epochs {JaEpochs} shift {JaShift} pend {JaPend} churn-shift {JaChurnShift}");
        return true;
    }

    private ushort[]? _jaEp;     // by JitIndex: low byte = the epoch last sampled, high byte = distinct epochs sampled (set fresh at the first sample)
    private byte[]? _jaChurn;    // by physical page: invalidations / dropped compiles seen (saturating)
    /// <summary>Counters (printed at exit when on): regions asked for early / by the fixed rule, churn events, samples that were ready
    /// but held back by the queue / by the page's backoff, samples taken.</summary>
    public long JaEarly, JaFixed, JaChurnEvents, JaHeldQueue, JaHeldChurn, JaSamples;
    public string JitAdaptStat() => $"jitadapt: early {JaEarly} fixed {JaFixed} churn-events {JaChurnEvents} held-by-queue {JaHeldQueue} held-by-churn {JaHeldChurn} samples {JaSamples} churn-pages {(_jaChurn == null ? 0 : _jaChurn.Count(b => b != 0))}";

    /// <summary>JitTry's threshold test with X86_JITADAPT=1 (the entry has no code, is not failed, not pending): counts the visit and
    /// says whether its region is asked for now.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool JaHot(ref JitEntry en, uint paddr, int ji)
    {
        int v = ++en.Visits;
        if (v >= _jitHotNow) { JaFixed++; return true; }
        if ((v & (JaSample - 1)) != 0 && v != 1) return false;
        return JaSampleAt(v, paddr, ji);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool JaSampleAt(int v, uint paddr, int ji)
    {
        if (_jaEp == null) JaInit();
        uint pg = paddr >> 12;
        if (v == 1)
        {   // counting again from zero: its code was invalidated, or its region was dropped / cut at install (a new entry starts at 1 and is first seen here at 2)
            JaChurnEvents++;
            if (pg < (uint)_jaChurn!.Length && _jaChurn[pg] != 255) _jaChurn[pg]++;
            if (JaSample != 1) return false;
        }
        JaSamples++;
        int ep = (int)(Cycle >> JaShift) & 255;
        ref ushort s = ref _jaEp![ji];
        int n;
        if (v <= JaSample) { n = 1; s = (ushort)(ep | 1 << 8); }   // the first sample of this count: whatever the slot held belonged to an earlier count
        else
        {
            n = s >> 8;
            if ((s & 255) != ep) { if (n < 255) n++; s = (ushort)(ep | n << 8); }
        }
        if (n < JaEpochs) return false;
        int k = pg < (uint)_jaChurn!.Length ? _jaChurn[pg] >> Math.Min(JaChurnShift, 7) : 0;
        if (JaChurnShift >= 8) k = 0;
        if (k > 0 && (k >= 8 || n < Math.Min(255, JaEpochs << k))) { JaHeldChurn++; return false; }
        if (_jitPending > JaPend) { JaHeldQueue++; return false; }
        JaEarly++;
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void JaInit()
    {
        _jaEp = new ushort[1 << JitBits];
        _jaChurn = new byte[(MemSize >> 12) + 1];
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.Error.WriteLine(JitAdaptStat());
    }
}
