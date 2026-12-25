using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NesEmulator.X86;

// Lane HUNT200 (x64 megasprint, 2026-12-24): the moment a background-compiled region takes over, made visible and repeatable.
//
// With the asynchronous compiler (the default) a region is ASKED FOR at a guest-defined point (JitBuild) and INSTALLED ("published") by the
// CPU's own thread at the first Step after the worker thread finished it (JitDrain). Which Step that is depends on the host: the one thing
// in a run that is not a function of the guest. The rule is that it changes nothing but the speed. These switches test that rule and turn a
// run that broke it into one that can be run again. All default off; with none of them set no line here runs (static readonly, folded away).
//
//   X86_JITPUBLOG=FILE     log every request (Q) and every publish (P): request number, Step number, Cycle, region start, kind. With no
//                          other switch the run is the ordinary asynchronous one (the log of a bad run is what a replay needs).
//   X86_JITPUBSEED=N       publish by a rule instead of by the host's timing: request number k is published D(N, k) Steps after it was asked
//                          for (D pseudo-random: 1/8 at once, 2/8 within 16 Steps, 2/8 within 256, 2/8 within X86_JITPUBMAX (default 4096),
//                          1/8 within 16 times that). The CPU thread WAITS for the worker when the Step comes first, so the whole run is a
//                          function of N: any seed that goes wrong goes wrong every time.
//   X86_JITPUBREPLAY=FILE  publish request k at the Step the log FILE says it was published at (in the log's order inside one Step);
//                          a request the log never published stays unpublished. A request whose region differs from the log's is counted
//                          ("diverged") and published at once.
//   X86_JITPUBINLINE=1     (with SEED or REPLAY) compile on the CPU's own thread at the request, hold the code until its Step: the worker
//                          thread does not exist for this run. Same seed, different result with and without it = the worker read live CPU state.
//   X86_JITPUBHALT=K       (with SEED or REPLAY, diagnosis) stop publishing after request number K: every later region stays interpreted.
//   X86_JITPUBPOISON=1     (any mode, also alone) compile on the CPU's own thread at the request, with the region's code bytes in guest RAM and the
//                          CPU's live mode / segments / registers OVERWRITTEN with other values for exactly the time of the compile, then put back.
//                          A compiler that reads only what it was handed makes the same code; one that reads live state (what a guest that changes its
//                          code during a background compile does once in many runs) goes wrong in EVERY run. No seed, no load, one run answers.
//                          =N (2, 3, ...): only about half of the bytes, only their low three bits, chosen by N: the changed code still looks like
//                          code of the same form (a compiler that decodes live bytes again then takes a wrong operand instead of refusing).
//   X86_JITPUBMUT=cost,shd (planted errors, test only) the two live reads this found, put back: the clock costs / x64's native SHLD form. With
//                          cost, every instruction whose live bytes gave another cost than the region's copy is counted and the first 20 written out.
// One line on stderr at exit ("hunt: ...") with the counts, so a run can be checked. Step numbers count Step calls that reach the drain
// (not halted), so they are the same in every run that is the same up to there.
public sealed partial class I386
{
    private static readonly string? PubLogPath = Environment.GetEnvironmentVariable("X86_JITPUBLOG") is string pl && pl != "" ? pl : null;
    private static readonly string? PubReplayPath = Environment.GetEnvironmentVariable("X86_JITPUBREPLAY") is string pr && pr != "" ? pr : null;
    private static readonly bool PubSeedOn = long.TryParse(Environment.GetEnvironmentVariable("X86_JITPUBSEED"), out _);
    private static readonly long PubSeed = long.TryParse(Environment.GetEnvironmentVariable("X86_JITPUBSEED"), out long ps) ? ps : 0;
    private static readonly int PubMax = int.TryParse(Environment.GetEnvironmentVariable("X86_JITPUBMAX"), out int pm) && pm > 0 ? pm : 4096;
    private static readonly long PubHalt = long.TryParse(Environment.GetEnvironmentVariable("X86_JITPUBHALT"), out long ph) ? ph : long.MaxValue;
    /// <summary>Publish by rule (seed or replay): the host's timing decides nothing.</summary>
    private static readonly bool PubOn = (PubSeedOn || PubReplayPath != null) && JitAsync;
    private static readonly bool PubInline = PubOn && Environment.GetEnvironmentVariable("X86_JITPUBINLINE") == "1";
    private static readonly bool PubAny = PubOn || PubLogPath != null;

    private static StreamWriter? _pubLog; private static readonly object _pubLock = new();
    private static long PubPosts, PubPublished, PubDropped, PubWaits, PubDiverged, PubNever, PubSteps, PubHeldAtExit;
    private static readonly long[] PubDelayHist = new long[40];   // log2 buckets of (publish Step - request Step)
    private static Dictionary<int, (long step, int seq, uint start)>? _pubPlan;   // replay: request number -> where
    private static bool _pubInit;
    private static readonly int PubPoisonN = int.TryParse(Environment.GetEnvironmentVariable("X86_JITPUBPOISON"), out int pn) ? pn : 0;
    private static readonly bool PubPoison = PubPoisonN > 0 && JitAsync;
    private static readonly string PubMut = Environment.GetEnvironmentVariable("X86_JITPUBMUT") ?? "";
    private static readonly bool PubMutCost = PubMut.Split(',').Contains("cost"), PubMutShd = PubMut.Split(',').Contains("shd");
    private static long PubPoisoned, PubLiveDiff;

    private void JitPubPoison(JitCode code, Action work)
    {
        if (PubPoisoned++ == 0) AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.Error.WriteLine($"hunt: X86_JITPUBPOISON: {PubPoisoned} regions compiled while their code bytes and the live CPU state held other values");
        int[] ro = code.RunAt, rl = code.RunLen; var keep = new byte[ro.Length][]; ulong r = PubMix(code.Start + ((ulong)PubPoisonN << 32));
        for (int i = 0; i < ro.Length; i++)
        {   // (straight into RAM: no code-line mark, no generation moves; every byte becomes another one)
            var s = Mem.AsSpan(ro[i], rl[i]); keep[i] = s.ToArray();
            for (int k = 0; k < s.Length; k++) { r = PubMix(r); if (PubPoisonN == 1) s[k] ^= (byte)((r & 0xff) | 1); else if ((r & 0x100) != 0) s[k] ^= (byte)((r & 7) | 1); }
        }
        uint[] sel = (uint[])SegSel.Clone(), bas = (uint[])SegBase.Clone(), lim = (uint[])SegLimit.Clone(), flg = (uint[])SegFlags.Clone();
        bool c16 = _c16; var cpl = Cpl; uint cr0 = Cr0, ip = Ip, spm = _spm, fl = _h.Flags;
        for (int i = 0; i < SegBase.Length; i++) { SegSel[i] ^= 0x5a5a; SegBase[i] ^= 0x00a5a5a0; SegLimit[i] ^= 0x0ff0ff0f; SegFlags[i] ^= 0x00c0f0ff; }
        _c16 = !c16; Cpl = cpl == 3 ? 0 : 3; Cr0 ^= CR0_PG | 1u; Ip ^= 0x5a5a5; _spm ^= 0xffff0000; _h.Flags ^= 0x00020cd5;
        try { work(); }   // (counts its own failures; the finished region waits in _jitDone as from the worker)
        finally
        {
            for (int i = 0; i < ro.Length; i++) keep[i].CopyTo(Mem.AsSpan(ro[i]));
            sel.CopyTo(SegSel, 0); bas.CopyTo(SegBase, 0); lim.CopyTo(SegLimit, 0); flg.CopyTo(SegFlags, 0);
            _c16 = c16; Cpl = cpl; Cr0 = cr0; Ip = ip; _spm = spm; _h.Flags = fl;
        }
    }

    /// <summary>X86_JITPUBMUT=cost: the clock costs as before the fix, from guest RAM at compile time; every one that differs from the copy's is counted.</summary>
    private int[] JitCostsLive(uint[] pas, DEntry[] ins, byte[] bytes, int[] runAt, int[] runLen)
    {
        var c = new int[pas.Length];
        for (int k = 0; k < c.Length; k++)
        {
            var e = ins[k]; bool mem = DcHasModrm(e.Kind) && e.Mod != 3;
            c[k] = JitExtraCost(pas[k], e.Kind, e.Reg, e.Bits, mem);
            int want = JitExtraCost(bytes, JitByteAt(pas[k], runAt, runLen), e.Kind, e.Reg, e.Bits, mem);
            if (c[k] == want) continue;
            long n = System.Threading.Interlocked.Increment(ref PubLiveDiff);
            if (n == 1) AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.Error.WriteLine($"hunt: X86_JITPUBMUT=cost: {PubLiveDiff} instructions got the clock of bytes that were not theirs");
            if (n <= 20) Console.Error.WriteLine($"hunt: live cost: region {pas[0]:X8} n {pas.Length} instruction {pas[k]:X8}: {c[k]} from RAM ({Mem[pas[k]]:X2} {Mem[pas[k] + 1]:X2}), {want} from the region's bytes ({bytes[JitByteAt(pas[k], runAt, runLen)]:X2}); step {_pubStep} cycle {Cycle}");
        }
        return c;
    }

    private long _pubStep; private int _pubPost;
    private readonly Dictionary<JitCode, (int post, long step, long at, int seq)> _pubOf = PubAny ? new() : null!;
    private readonly PriorityQueue<JitCode, (long at, int seq)> _pubHeld = PubOn ? new() : null!;
    private readonly Dictionary<JitCode, (JitCode, ulong, bool)> _pubDone = PubOn ? new() : null!;

    private static void PubInit()
    {
        lock (_pubLock)
        {
            if (_pubInit) return;
            _pubInit = true;
            if (PubLogPath != null) { _pubLog = new StreamWriter(PubLogPath) { AutoFlush = false }; _pubLog.WriteLine("# Q request step cycle start key n up | P request step cycle start kind(N native, I il, F failed) installed delay"); }
            if (PubReplayPath != null)
            {
                _pubPlan = new(); int seq = 0;
                foreach (string l in File.ReadLines(PubReplayPath))
                {
                    if (l.Length < 2 || l[0] != 'P') continue;
                    string[] c = l.Split(' ');
                    _pubPlan[int.Parse(c[1])] = (long.Parse(c[2]), seq++, Convert.ToUInt32(c[4], 16));
                }
            }
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try
                {
                    lock (_pubLock) { _pubLog?.Flush(); }
                    var sb = new System.Text.StringBuilder();
                    for (int i = 0; i < PubDelayHist.Length; i++) if (PubDelayHist[i] != 0) sb.Append($" <{1L << i}:{PubDelayHist[i]}");
                    Console.Error.WriteLine($"hunt: publish mode {(PubReplayPath != null ? "replay" : PubSeedOn && PubOn ? "seed " + PubSeed + " max " + PubMax : "host (log only)")}{(PubInline ? " inline" : "")}; steps {PubSteps} requests {PubPosts} published {PubPublished} dropped {PubDropped} cpu-waited {PubWaits} diverged {PubDiverged} never-in-log {PubNever} held-at-exit {PubHeldAtExit}; delay in steps{sb}");
                }
                catch (Exception) { }
            };
        }
    }

    private static ulong PubMix(ulong x) { x += 0x9E3779B97F4A7C15UL; x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL; x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL; return x ^ (x >> 31); }

    /// <summary>JitBuild's hook (asynchronous path, the CPU's thread): the request gets its number and, by rule, its publish Step.</summary>
    private void JitPubPost(JitCode code, ulong key, bool up)
    {
        if (!_pubInit) PubInit();
        int k = _pubPost++; PubPosts++;
        long at = long.MaxValue; int seq = k;
        if (PubOn)
        {
            if (_pubPlan != null)
            {
                if (!_pubPlan.TryGetValue(k, out var p)) { PubNever++; }
                else if (p.start != code.Start) { if (PubDiverged++ == 0) Console.Error.WriteLine($"hunt: replay diverged at request {k}: region {code.Start:X8}, the log has {p.start:X8}"); at = _pubStep + 1; }
                else { at = p.step; seq = p.seq; }
            }
            else
            {
                ulong r = PubMix((ulong)PubSeed * 0x100000001B3UL ^ (ulong)k);
                ulong span = (r & 7) switch { 0 => 1UL, 1 or 2 => 16UL, 3 or 4 => 256UL, 7 => (ulong)PubMax * 16, _ => (ulong)PubMax };
                at = _pubStep + 1 + (long)((r >> 3) % span);
            }
            if (k > PubHalt) at = long.MaxValue;
            if (at != long.MaxValue) _pubHeld.Enqueue(code, (at, seq)); else PubHeldAtExit++;
        }
        _pubOf[code] = (k, _pubStep, at, seq);
        if (_pubLog != null) lock (_pubLock) _pubLog.WriteLine($"Q {k} {_pubStep} {Cycle} {code.Start:X8} {key:X} {code.Count} {(up ? 1 : 0)}");
    }

    /// <summary>Step's hook, in the place of the drain: count the Step; publish what is due (by rule), or what the worker has finished (log only).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void JitPubStep()
    {
        _pubStep++; PubSteps++;
        if (!PubOn) { if (!_jitDone.IsEmpty) JitDrain(); return; }
        while (_pubHeld.TryPeek(out var code, out var pri) && pri.at <= _pubStep) { _pubHeld.Dequeue(); JitPubOne(code); }
    }

    private void JitPubOne(JitCode code)
    {
        (JitCode, ulong, bool) d;
        bool waited = false;
        while (!_pubDone.Remove(code, out d))
        {
            bool got = false;
            while (_jitDone.TryDequeue(out var f)) { _pubDone[f.Item1] = f; got = true; }
            if (!got) { waited = true; if (!JitWorker.HelpOne()) System.Threading.Thread.Yield(); }   // (compile a waiting region here rather than spin)
        }
        if (waited) PubWaits++;
        JitDrainOne(d);
    }

    /// <summary>JitFlush under a publish rule: everything asked for, in its order, now.</summary>
    private void JitPubAll() { while (_pubHeld.TryDequeue(out var code, out _)) JitPubOne(code); }

    /// <summary>JitDrainOne's hook: one line per publish.</summary>
    private void JitPubLogP(JitCode code, bool ok)
    {
        if (!_pubOf.Remove(code, out var q)) return;
        long delay = _pubStep - q.step; int b = 0; while ((1L << b) <= delay && b < PubDelayHist.Length - 1) b++;
        PubDelayHist[b]++;
        if (ok) PubPublished++; else PubDropped++;
        if (_pubLog != null) lock (_pubLock) _pubLog.WriteLine($"P {q.post} {_pubStep} {Cycle} {code.Start:X8} {(code.Fn == null ? 'F' : code.Native ? 'N' : 'I')} {(ok ? 1 : 0)} {delay}");
    }

    // X86_PTEDWATCH=1 (test only, default off; counts, changes nothing): a write translation that finds its PTE's dirty bit CLEAR although
    // this very TLB entry set it before = the guest cleared the bit and did not flush the entry. The interpreter sets it again there; a
    // compiled store that trusts its write tag does not (reports/S6-hard.md section 4), so from such a moment on the PTE depends on which
    // of the two ran the store. A count at exit and the first 40 events on stderr. Run it with X86_NOJIT=1 to see every store.
    internal static readonly bool PteDWatch = Environment.GetEnvironmentVariable("X86_PTEDWATCH") == "1";
    private readonly bool[] _pdwSet = PteDWatch ? new bool[TlbSize] : null!; private readonly uint[] _pdwPg = PteDWatch ? new uint[TlbSize] : null!; private readonly int[] _pdwPte = PteDWatch ? new int[TlbSize] : null!;
    private static long PdwEvents, PdwWrites; private static bool _pdwInit;
    private void PteDWatchHit(int e, uint laddr)
    {
        if (!_pdwInit) { _pdwInit = true; AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.Error.WriteLine($"hunt: X86_PTEDWATCH: {PdwWrites} write translations, {PdwEvents} found the dirty bit cleared by the guest under a live TLB entry"); }
        PdwWrites++;
        uint pg = laddr >> 12; bool d = (Mem[_tlbPpte[e]] & 0x40) != 0;
        if (_pdwSet[e] && _pdwPg[e] == pg && _pdwPte[e] == _tlbPpte[e] && !d)
        {
            if (PdwEvents++ < 40) Console.Error.WriteLine($"hunt: ptedwatch: cycle {Cycle} linear {laddr:X8} pte at {_tlbPpte[e]:X8} = {Mem[_tlbPpte[e]]:X2} cs:eip {SegSel[SEG_CS]:X4}:{Ip:X8} cpl {Cpl}");
        }
        _pdwSet[e] = true; _pdwPg[e] = pg; _pdwPte[e] = _tlbPpte[e];
    }

    // X86_GCSTRESS=MS (test only, default off): a thread forces a blocking, COMPACTING full collection every MS milliseconds (0 = back to back)
    // and keeps a changing set of small arrays alive between them, so every object that is not pinned moves many times a second. Managed code
    // does not care. Native code (the x64 back end) that holds the address of a managed object it did not pin reads or writes the old place:
    // on a loaded PC that happens once in many runs, with this switch it happens at once. One line on stderr at exit with the count.
    private static readonly int GcStressMs = int.TryParse(Environment.GetEnvironmentVariable("X86_GCSTRESS"), out int gs) && gs >= 0 ? gs : -1;
    private static long GcStressN; private static int _gcStressOn;
    internal static void GcStressStart()
    {
        if (GcStressMs < 0 || System.Threading.Interlocked.Exchange(ref _gcStressOn, 1) != 0) return;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.Error.WriteLine($"hunt: X86_GCSTRESS={GcStressMs}: {System.Threading.Interlocked.Read(ref GcStressN)} forced compacting collections");
        new System.Threading.Thread(() =>
        {
            var keep = new byte[64][]; ulong r = 88172645463325252UL;
            for (;;)
            {
                for (int k = 0; k < 16; k++) { r = PubMix(r); keep[(int)(r & 63)] = new byte[64 + (int)((r >> 8) & 0x3fff)]; }
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                System.Threading.Interlocked.Increment(ref GcStressN);
                if (GcStressMs > 0) System.Threading.Thread.Sleep(GcStressMs);
            }
        }) { IsBackground = true, Name = "x86 gc stress (test)" }.Start();
    }
}
