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
//   window       X86_JA_WINDOW=N (0 = off, the default): the other direction. An address that has not reached its threshold N epochs
//                after its first sample starts counting again: only code reached JitHot times WITHIN N epochs is compiled at all
//                (the slow tail stays interpreted: on the IL backend a cold compiled run costs about as much as interpreting it,
//                see reports/L11.md). X86_JA_EPOCHS=0 turns the early rule off (window only).
//
// Measured 2026-12-21 (reports/L11.md, EMERALD, IL backend, N=10 interleaved, 2000 frames): the early rule cuts interpreted steps
// by 54-57% (StarCraft 81.8M -> 37.7M, AoE 138.1M -> 59.6M) but is SLOWER, StarCraft +15%, AoE +23% ms/frame: regions compiled early
// are built from less-seen code and take the hot paths over from the well-shaped late regions (ns per retired instruction 8.6 -> 10.0
// and 9.0 -> 12.1), and the block byte checks' slow path runs 4-5x more often. The window rule (512) is neutral (-0.1 / -0.3%).
// So: default OFF, kept for the coverage milestones (MC1 / M3) to try again on a backend with cheaper block entry.
//
// Exactness: only WHEN a region is asked for changes, never what compiled code does (the same class as X86_JITHOT / X86_JITHOTPG /
// X86_JITBACKP). Off: JitAdapt is a static readonly false, the .NET JIT folds the hook away and JitTry's old expression runs
// untouched: nothing here is allocated or called. Deterministic with X86_JITSYNC from a fresh process (guest instruction counts only,
// nothing pending). Within a process a state load clears this file's tables (JaStateLoaded, the COV-L11 hook in LoadState), but the
// JIT's own history (JitEntry.Visits, compiled regions) is kept across a state load and a Reset as before, and Reset keeps the page
// backoff with it: a second load in the same process is not a fresh run, with or without this switch.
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
    private static readonly int JaEpochs = JaEnv("X86_JA_EPOCHS", 8, 0, 255);
    /// <summary>X86_JA_SHIFT (default 22): an epoch is 2^shift guest instructions (Cycle).</summary>
    private static readonly int JaShift = JaEnv("X86_JA_SHIFT", 22, 8, 40);
    /// <summary>X86_JA_PEND (default 4): no early compile while more regions than this wait for the background compiler.</summary>
    private static readonly int JaPend = JaEnv("X86_JA_PEND", 4, 0, 1 << 20);
    /// <summary>X86_JA_CHURN (default 1): every 2^this churn events on a page double the epochs its addresses need (-1 = 99: no backoff).</summary>
    private static readonly int JaChurnShift = JaEnv("X86_JA_CHURN", 1, 0, 99);
    /// <summary>X86_JA_WINDOW (default 0 = off): epochs an address has, from its first sample, to reach its threshold before its count starts again.</summary>
    private static readonly int JaWindow = JaEnv("X86_JA_WINDOW", 0, 0, 60000);
    /// <summary>X86_JITADAPT=1: the adaptive threshold (this file). The hook in JitTry reads only this when it is off.</summary>
    private static readonly bool JitAdapt = JaSwitch();
    private static bool JaSwitch()
    {
        if (Environment.GetEnvironmentVariable("X86_JITADAPT") != "1") return false;
        string? clash = Environment.GetEnvironmentVariable("X86_JITHOTQ") == "1" ? "X86_JITHOTQ" : JaEnv("X86_JITHOTPG", 0, 0, int.MaxValue) > 0 ? "X86_JITHOTPG" : null;
        if (clash != null) { Console.Error.WriteLine($"jitadapt: OFF - X86_JITADAPT=1 was asked for but {clash} is set (not combined): the fixed threshold runs"); return false; }
        Console.Error.WriteLine($"jitadapt: ON sample {JaSample} epochs {JaEpochs} shift {JaShift} pend {JaPend} churn-shift {JaChurnShift} window {JaWindow}");
        return true;
    }

    private uint[]? _jaEp;       // by JitIndex: bits 0-7 = the epoch last sampled, 8-15 = distinct epochs sampled (0 = none yet), 16-31 = the epoch the count began (set fresh at visit 1 / 2: JaFresh)
    private byte[]? _jaChurn;    // by physical page: invalidations / dropped compiles seen (saturating)
    /// <summary>Counters (printed at exit when on): regions asked for early / by the fixed rule, churn events, samples that were ready
    /// but held back by the queue / by the page's backoff, samples taken.</summary>
    public long JaEarly, JaFixed, JaChurnEvents, JaHeldQueue, JaHeldChurn, JaSamples, JaWindowResets, JaStateLoads;
    public string JitAdaptStat() => $"jitadapt: early {JaEarly} fixed {JaFixed} churn-events {JaChurnEvents} held-by-queue {JaHeldQueue} held-by-churn {JaHeldChurn} samples {JaSamples} window-resets {JaWindowResets} state-loads {JaStateLoads} churn-pages {(_jaChurn == null ? 0 : _jaChurn.Count(b => b != 0))}";

    /// <summary>JitTry's threshold test with X86_JITADAPT=1 (the entry has no code, is not failed, not pending): counts the visit and
    /// says whether its region is asked for now.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool JaHot(ref JitEntry en, uint paddr, int ji)
    {
        int v = ++en.Visits;
        if (v <= 2) JaFresh(v, paddr, ji);   // a count begins (whatever X86_JA_SAMPLE / X86_JITHOT are: the slot is never read stale)
        if (v >= _jitHotNow) return JaWindow == 0 || JaInWindow(ji) ? JaCountFixed() : false;
        if ((v & (JaSample - 1)) != 0 || v == 1) return false;
        return JaSampleAt(paddr, ji);
    }

    private bool JaCountFixed() { JaFixed++; return true; }
    /// <summary>X86_JA_WINDOW, at the threshold: was it reached within the window? If not the count starts again.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool JaInWindow(int ji)
    {
        if (_jaEp == null) JaInit();
        uint ep16 = (uint)(Cycle >> JaShift) & 0xffff;
        if (((ep16 - (_jaEp![ji] >> 16)) & 0xffff) <= (uint)JaWindow) return true;
        JaWindowResets++;
        _je[ji].Visits = 1;
        return false;
    }

    /// <summary>The count of an entry begins: visit 1 = counting again from zero (its code was invalidated, or its region was dropped /
    /// cut at install: a churn event on its page), visit 2 = a new entry (JitVisit starts it at 1) or a count restarted by the window
    /// rule. Either way the slot is set fresh: no epochs sampled, the window starts now. (Review fix: the slot used to be set at the
    /// first SAMPLE, which never came for X86_JA_SAMPLE=1 or X86_JA_SAMPLE >= X86_JITHOT, so the window rule read a stale slot.)</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void JaFresh(int v, uint paddr, int ji)
    {
        if (_jaEp == null) JaInit();
        if (v == 1)
        {
            JaChurnEvents++;
            uint pg = paddr >> 12;
            if (pg < (uint)_jaChurn!.Length && _jaChurn[pg] != 255) _jaChurn[pg]++;
        }
        _jaEp![ji] = ((uint)(Cycle >> JaShift) & 0xffff) << 16;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool JaSampleAt(uint paddr, int ji)
    {
        if (_jaEp == null) JaInit();
        uint pg = paddr >> 12;
        JaSamples++;
        uint ep16 = (uint)(Cycle >> JaShift) & 0xffff, ep = ep16 & 255;
        ref uint s = ref _jaEp![ji];
        int n = (int)(s >> 8) & 255;
        if (n == 0 || (s & 255) != ep) { if (n < 255) n++; s = (s & 0xffff0000) | ep | (uint)n << 8; }
        if (JaWindow > 0 && ((ep16 - (s >> 16)) & 0xffff) > (uint)JaWindow)
        {   // too slow: the count starts again (1, as a new entry: the next visit is not taken for churn and sets the slot fresh)
            JaWindowResets++;
            _je[ji].Visits = 1;
            return false;
        }
        if (JaEpochs == 0 || n < JaEpochs) return false;
        int k = pg < (uint)_jaChurn!.Length ? _jaChurn[pg] >> Math.Min(JaChurnShift, 7) : 0;
        if (JaChurnShift >= 8) k = 0;
        if (k > 0 && (k >= 8 || n < Math.Min(255, JaEpochs << k))) { JaHeldChurn++; return false; }
        if (_jitPending > JaPend) { JaHeldQueue++; return false; }
        JaEarly++;
        return true;
    }

    // One exit handler for the process, weak references to the machines: a machine made with the switch on is not kept alive by it.
    private static readonly List<WeakReference<I386>> JaLive = new();
    private static bool _jaExitHooked;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void JaInit()
    {
        _jaEp = new uint[1 << JitBits];
        _jaChurn = new byte[(MemSize >> 12) + 1];
        lock (JaLive)
        {
            JaLive.RemoveAll(w => !w.TryGetTarget(out _));
            JaLive.Add(new WeakReference<I386>(this));
            if (_jaExitHooked) return;
            _jaExitHooked = true;
            AppDomain.CurrentDomain.ProcessExit += static (_, _) =>
            {
                lock (JaLive) foreach (var w in JaLive) if (w.TryGetTarget(out var c)) Console.Error.WriteLine(c.JitAdaptStat());
            };
        }
    }

    /// <summary>LoadState's COV-L11 hook: another guest state is in memory, so the page backoff and the epoch samples of the previous
    /// one are dropped (the counters stay: they are per process). Off: nothing was ever allocated, nothing happens.</summary>
    internal void JaStateLoaded()
    {
        if (_jaEp == null) return;
        Array.Clear(_jaEp); Array.Clear(_jaChurn!);
        JaStateLoads++;
    }
}
