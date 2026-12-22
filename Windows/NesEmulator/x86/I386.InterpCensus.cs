// X86_INTERPCENSUS=1 (x64 megasprint lane L10, milestone MC0): which instructions Exec1 still INTERPRETS, by physical address and by
// reason, per frame. The JIT census (I386.Census.cs, X86_JITCENSUS) counts the same steps by reason only; this one answers "which
// addresses, and why did each never get (or lose) its compiled block", which the coverage lanes L11-L14 and the x64 backend need.
//
// Off (the default): every test is on a static readonly bool that is false, so the .NET JIT folds the calls away; no instance field is
// added to I386 (all state here is static), so the field layout and the machine code of every method are as without this file.
// On: counts only by default; with X86_TIMEPROBE=1 as well, wall ticks per reason and per address (the probe's own cost is printed).
// Deterministic with X86_JITSYNC=1: two runs print the same hash. One census per process (the first CPU that runs owns it; a second
// CPU is not censused, which is logged once).
// With other switches (nothing here is silent; IcInit prints one line per case):
//   X86_JITCENSUS    refused: the interpreted census stays off and says so (IcSwitch in I386.Census.cs); the JIT census keeps its data.
//   X86_TIMEPROBE=1  Step1Icen replaces Step1Timed and fills the probe's own counters the same way (Step1Calls, InterpTicks / InterpCount
//                    by first byte, WhyTicks / WhyCount with the probe's slots: 0 = no lookup / page miss, 1-6 JitTry's decline path).
//   X86_IPAGE=1      Step1's LinkPage step is done here first (same call, same arguments), so the reason is classified on the page
//                    state Step1 really sees.
//
// Output (X86_INTERPCENSUS_OUT=prefix, default "interpcensus"; read by tools/x86census/x86census.py):
//   prefix.frames.csv   one row per frame: steps, block runs, instructions retired in blocks, interpreted steps by reason, addresses
//   prefix.addr.csv     one row per interpreted address (all of them, most-interpreted first): counts by reason, whole run and warm
//                       window (frames >= X86_INTERPCENSUS_WARM, default 600), first / last frame, frames seen, mode, 8 code bytes
//   prefix.summary.txt  totals, share per reason, the hash
// Frames are the VGA's (Vga.FrameCount, one per PcMachine.RunFrame).

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace NesEmulator.X86;

public sealed partial class I386
{
    // (InterpCensus itself is declared in I386.Census.cs, above JtWhyOn / JitRunSlow, which read it: partial-file static init order)
    public const int IR_SKIP = 0, IR_INVALID = 1, IR_FAILED = 2, IR_PENDING = 3, IR_QUEUED = 4, IR_COUNTING = 5, IR_NEW = 6, IR_PROLOGUE = 7,
        IR_EDGE = 8, IR_UNCACHED = 9, IR_GATED = 10, IR_N = 11, IR_OOL = 11, IR_COLS = 12;
    /// <summary>Short names (CSV columns) and the lane's reason classes: never-hot = counting + new; declined form = failed + prologue (+ ool);
    /// pending = pending + queued; uncacheable fetch = edge + uncached.</summary>
    public static readonly string[] IcReason = { "skip_run", "invalidated", "failed_form", "pending", "queued_now", "never_hot_counting", "never_hot_new", "prologue_decline",
        "fetch_page_edge", "fetch_uncached", "jit_gated", "ool_in_block" };
    public static readonly string[] IcReasonText = {
        "skip-run: no entry lookup (sequential skip after a cold instruction)",
        "invalidated: the block's bytes changed, no stored variant",
        "declined form: the region's compile failed (entry marked failed)",
        "pending: compile queued earlier, not installed yet",
        "pending: reached JITHOT now, compile queued by this step",
        "never-hot: counting toward JITHOT",
        "never-hot: new entry (first visit, or its table slot was taken by another address)",
        "declined form: the block declined in its prologue (segment / mode)",
        "uncacheable fetch: instruction in the last 16 bytes of its page",
        "uncacheable fetch: fetch page not cached (limit near, slow fetch, fault)",
        "no lookup: JIT gated off here (interpreter mode / limit page / JIT off)",
        "out-of-line inside a compiled block (a form the compiler leaves to the interpreter; not an Exec1 step)" };

    private sealed class IcRec
    {
        public readonly long[] N = new long[IR_COLS], W = new long[IR_COLS];
        public long Ticks;
        public int First, Last = -1, Frames;
        public uint Lin; public byte Mode;
    }
    private static readonly Dictionary<ulong, IcRec> _ic = new();
    private static I386? _icCpu;
    private static Vga? _icVga;
    private static int _icVgaFrame, _icFrame, _icAddrFrame, _icNewFrame;
    private static bool _icRan, _icOtherCpu;
    private static long _icSteps, _icRuns, _icRetired, _icStepsF, _icRunsF, _icRetiredF, _icProbeCalls;
    private static readonly long[] _icTot = new long[IR_COLS], _icWarm = new long[IR_COLS], _icF = new long[IR_COLS], _icTicks = new long[IR_COLS];
    private static long _icWarmSteps, _icWarmRuns, _icWarmRetired, _icBlockTicks;
    private static StreamWriter? _icFramesOut;
    private static readonly int IcWarm = int.TryParse(Environment.GetEnvironmentVariable("X86_INTERPCENSUS_WARM"), out int w) ? w : 600;
    private static readonly string IcOut = Environment.GetEnvironmentVariable("X86_INTERPCENSUS_OUT") ?? "interpcensus";
    private static ulong _icHash = 14695981039346656037UL;

    private void IcInit()
    {
        _icCpu = this;
        _icVga = (_bus as PcMachine)?.Vga;
        _icVgaFrame = _icVga?.FrameCount ?? 0;
        _icFramesOut = new StreamWriter(IcOut + ".frames.csv", false, new UTF8Encoding(false));
        _icFramesOut.WriteLine("frame,exec1_steps,block_runs,retired_in_blocks,interp_steps," + string.Join(",", IcReason) + ",addresses,new_addresses");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => IcFinish();
        Console.Error.WriteLine($"interpcensus: on (X86_INTERPCENSUS=1), out {IcOut}.*, warm window from frame {IcWarm}, timed {PcMachine.TimeProbe}, jitsync {Environment.GetEnvironmentVariable("X86_JITSYNC") ?? "-"}");
        if (PcMachine.TimeProbe) Console.Error.WriteLine("interpcensus: X86_TIMEPROBE=1 is also on: Exec1 steps go through the census step (Step1Icen), not Step1Timed. The timeprobe's own lines (Exec1 steps, steps without a compiled block, by decline path, top by first byte) are filled by the census step with the same slots; its times include nothing of the census bookkeeping, but Exec1's total does.");
        if (JitStats || PcMachine.TimeProbe) Console.Error.WriteLine("interpcensus: X86_TIMEPROBE / X86_JITSTAT run blocks through their own wrappers: a block that declines in its prologue is counted as a block run here, not as prologue_decline.");
        if (IPageLink) Console.Error.WriteLine("interpcensus: X86_IPAGE=1 is also on: the census step links the fetch page first, exactly as Step1 does, and classifies on the linked page.");
    }

    /// <summary>Exec1's step under the interpreted census: as Step1(true), plus the count of a step that ran no compiled block.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int Step1Icen()
    {
        if (_icCpu != this)
        {
            if (_icCpu != null)
            {
                if (!_icOtherCpu) { _icOtherCpu = true; Console.Error.WriteLine("interpcensus: a second CPU is running in this process: it is NOT censused (one census per process, the first CPU owns it); its steps run uncounted" + (PcMachine.TimeProbe ? " and unseen by X86_TIMEPROBE" : "")); }
                return Step1(true);
            }
            IcInit();
        }
        if (_icVga != null && _icVga.FrameCount != _icVgaFrame) IcFrameEnd();
        uint laddr = SegBase[SEG_CS] + NextIp;
        if (IPageLink && ((ulong)laddr ^ _ifLaddr) >= 4096 - 16) LinkPage(laddr, NextIp);   // X86_IPAGE=1: Step1's own first step, done here (Step1 then finds the page linked and does not repeat it)
        int b = PcMachine.TimeProbe ? ((ulong)laddr ^ _ifLaddr) < 4096 - 16 ? Mem[(_ifXaddr ^ laddr) % (uint)Mem.Length] : 256 : 0;   // (the timeprobe's first-byte slot, as Step1Timed)
        if (PcMachine.TimeProbe) Step1Calls++;
        bool hit = ((ulong)laddr ^ _ifLaddr) < 4096 - 16 && !LimNear(NextIp);
        uint paddr = 0; int pre = -1;
        if (hit)
        {
            paddr = _ifXaddr ^ laddr;
            pre = !JitOn || _interp ? IR_GATED : _seqArm && paddr == _ifPaddr && JitSeqSkip ? IR_SKIP : LimPage(NextIp, laddr) ? IR_GATED : -1;
        }
        int st0 = _steps;
        long jr0 = JitTimedRuns + JitRuns;   // (X86_TIMEPROBE / X86_JITSTAT run blocks through their own wrappers: seen by their run counters;
        _jtWhy = 0; _icRan = false;          //  with either on, a prologue decline counts as a block run, as in their own reports)
        long t0 = PcMachine.TimeProbe ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        int r = Step1(true);
        long dt = PcMachine.TimeProbe ? System.Diagnostics.Stopwatch.GetTimestamp() - t0 : 0;
        _icSteps++;
        if (_icRan || JitTimedRuns + JitRuns != jr0)
        {   // a compiled block ran (and whatever it linked to): the instructions it retired, as JITSTAT counts them
            _icRuns++; _icRetired += st0 - _steps + 1; _icBlockTicks += dt;
            return r;
        }
        int why = _jtWhy != 0 ? _jtWhy : pre >= 0 ? pre : hit ? IR_GATED : (laddr & 0xfff) >= 4096 - 16 ? IR_EDGE : IR_UNCACHED;
        ulong key;
        if (hit) key = paddr;
        else if (((ulong)laddr ^ _ifLaddr) < 4096) key = _ifXaddr ^ laddr;               // the fetch cached the page (also for the last 16 bytes)
        else if ((Cr0 & CR0_PG) == 0) key = laddr;
        else { uint lp = laddr >> 12; int te = TlbIdx(lp); key = _tlbLpgno[te] == lp ? _tlbXaddr[te] ^ laddr : 1UL << 32 | laddr; }   // (bit 32: a linear address, page not found without side effects)
        IcCount(key, laddr, why, dt);
        if (PcMachine.TimeProbe)
        {   // the timeprobe's own tables, with its slots: 0 = no lookup / page miss (skip-run, page edge, uncached, gated), 1-6 = JitTry's decline path, 7 = prologue decline
            int slot = why <= IR_PROLOGUE ? why : 0;
            InterpTicks[b] += dt; InterpCount[b]++; WhyTicks[slot] += dt; WhyCount[slot]++; _icProbeCalls += 2;
        }
        return r;
    }

    private void IcCount(ulong key, uint laddr, int why, long dt)
    {
        if (!_ic.TryGetValue(key, out var rec))
        {
            rec = new IcRec { First = _icFrame, Lin = laddr, Mode = (byte)(((Flags & VM) != 0 ? 4 : 0) | (Code16 ? 2 : 0) | (Cpl == 0 ? 1 : 0) | ((Cr0 & CR0_PG) != 0 ? 8 : 0)) };
            _ic[key] = rec; _icNewFrame++;
        }
        if (rec.Last != _icFrame) { rec.Last = _icFrame; rec.Frames++; _icAddrFrame++; }
        rec.N[why]++; rec.Ticks += dt;
        _icTot[why]++; _icF[why]++; _icTicks[why] += dt;
        if (_icFrame >= IcWarm) { rec.W[why]++; _icWarm[why]++; }
    }

    /// <summary>A compiled block entered from Exec1 (JitTry, through JitRunCensus) or a stored variant (JitInvalidated) under the interpreted census.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int IcRun(JitCode code, int k)
    {
        int rc = Flat ? JitFlatRun(code, k) : JRun(code, k);
        if (rc == JIT_DECLINE) _jtWhy = IR_PROLOGUE; else _icRan = true;
        return rc;
    }

    /// <summary>An out-of-line instruction inside a compiled block (JInterp), by address: a form the compiler does not emit.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void IcOol(uint ip)
    {
        if (_icCpu != this) return;
        uint laddr = SegBase[SEG_CS] + ip;
        ulong key = _ifLaddr != ulong.MaxValue ? (((uint)_ifLaddr ^ _ifXaddr) & ~0xfffu | (laddr & 0xfff)) : 1UL << 32 | laddr;   // (the cached fetch page is the instruction's own)
        IcCount(key, laddr, IR_OOL, 0);
    }

    private static void IcFrameEnd()
    {
        long interp = 0; for (int i = 0; i < IR_N; i++) interp += _icF[i];
        long steps = _icSteps - _icStepsF, runs = _icRuns - _icRunsF, ret = _icRetired - _icRetiredF;
        var sb = new StringBuilder(160);
        sb.Append(_icFrame).Append(',').Append(steps).Append(',').Append(runs).Append(',').Append(ret).Append(',').Append(interp);
        for (int i = 0; i < IR_COLS; i++) sb.Append(',').Append(_icF[i]);
        sb.Append(',').Append(_icAddrFrame).Append(',').Append(_icNewFrame);
        string line = sb.ToString();
        _icFramesOut?.WriteLine(line);
        foreach (char ch in line) { _icHash ^= (byte)ch; _icHash *= 1099511628211UL; }
        if (_icFrame >= IcWarm) { _icWarmSteps += steps; _icWarmRuns += runs; _icWarmRetired += ret; }
        _icStepsF = _icSteps; _icRunsF = _icRuns; _icRetiredF = _icRetired;
        Array.Clear(_icF); _icAddrFrame = 0; _icNewFrame = 0;
        _icFrame++;
        _icVgaFrame = _icVga!.FrameCount;
    }

    private static bool _icDone;
    /// <summary>Writes the address table and the summary (process exit; also callable by a tool at the end of its run).</summary>
    public static void IcFinish()
    {
        if (_icDone || _icCpu == null) return;
        _icDone = true;
        if (_icVga != null && _icVga.FrameCount != _icVgaFrame) IcFrameEnd();   // (the last frame: its picture was drawn after its last step)
        var ci = CultureInfo.InvariantCulture;
        long partial = _icSteps - _icStepsF;   // (steps after the last complete frame: not in frames.csv, in the totals)
        _icFramesOut?.Dispose();
        var cpu = _icCpu;
        long Sum(long[] a) { long s = 0; for (int i = 0; i < IR_N; i++) s += a[i]; return s; }
        var rows = _ic.OrderByDescending(kv => Sum(kv.Value.N)).ThenByDescending(kv => kv.Value.N[IR_OOL]).ThenBy(kv => kv.Key).ToList();
        ulong h = _icHash;
        void H(string s) { foreach (char ch in s) { h ^= (byte)ch; h *= 1099511628211UL; } }
        using (var w = new StreamWriter(IcOut + ".addr.csv", false, new UTF8Encoding(false)))
        {
            w.WriteLine("rank,key,kind,lin,mode,interp_total,interp_warm,top_reason," + string.Join(",", IcReason) + "," + string.Join(",", IcReason.Select(x => "w_" + x)) + ",first_frame,last_frame,frames_seen,ticks,bytes");
            int rank = 0;
            foreach (var (key, rec) in rows)
            {
                long tot = Sum(rec.N), warm = Sum(rec.W);
                int top = 0; for (int i = 1; i < IR_COLS; i++) if (rec.N[i] > rec.N[top]) top = i;
                uint pa = (uint)key; bool lin = key >> 32 != 0;
                string bytes = "";
                if (!lin && pa + 8 < cpu.MemSize) bytes = Convert.ToHexString(cpu.Mem, (int)pa, 8);
                string md = ((rec.Mode & 4) != 0 ? "v86" : (rec.Mode & 2) != 0 ? "16" : "32") + ((rec.Mode & 1) != 0 ? "r0" : "r3") + ((rec.Mode & 8) != 0 ? "pg" : "");
                string det = $"{pa:X8},{(lin ? "lin" : "phys")},{rec.Lin:X8},{md},{tot},{warm},{IcReason[top]},{string.Join(",", rec.N)},{string.Join(",", rec.W)},{rec.First},{rec.Last},{rec.Frames}";
                H(det);   // (the hash covers the counts, not the ticks and not the bytes read at exit)
                w.WriteLine($"{++rank},{det},{rec.Ticks},{bytes}");
            }
        }
        double tk = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        using (var w = new StreamWriter(IcOut + ".summary.txt", false, new UTF8Encoding(false)))
        {
            long interp = Sum(_icTot), winterp = Sum(_icWarm);
            w.WriteLine($"interpcensus: frames {_icFrame} (complete), warm window from frame {IcWarm}, steps after the last complete frame {partial}");
            w.WriteLine($"interpcensus: Exec1 steps {_icSteps}, block runs {_icRuns}, instructions retired in blocks {_icRetired}, interpreted steps {interp}, out-of-line in blocks {_icTot[IR_OOL]}");
            long ins = interp + _icRetired;
            w.WriteLine(string.Create(ci, $"interpcensus: instructions {ins}: interpreted by Exec1 {100.0 * interp / Math.Max(1, ins):F2}%, out-of-line inside blocks {100.0 * _icTot[IR_OOL] / Math.Max(1, ins):F2}%, compiled (rest) {100.0 * (_icRetired - _icTot[IR_OOL]) / Math.Max(1, ins):F2}%"));
            long wins = winterp + _icWarmRetired;
            w.WriteLine(string.Create(ci, $"interpcensus: warm: Exec1 steps {_icWarmSteps}, block runs {_icWarmRuns}, retired in blocks {_icWarmRetired}, interpreted {winterp} = {100.0 * winterp / Math.Max(1, wins):F2}% of instructions, out-of-line {_icWarm[IR_OOL]} = {100.0 * _icWarm[IR_OOL] / Math.Max(1, wins):F2}%"));
            w.WriteLine($"interpcensus: addresses {_ic.Count} (with Exec1-interpreted steps {_ic.Count(kv => Sum(kv.Value.N) > 0)})");
            for (int i = 0; i < IR_COLS; i++)
                w.WriteLine(string.Create(ci, $"interpcensus: reason {i,2} {IcReason[i],-20} {_icTot[i],12} {100.0 * _icTot[i] / Math.Max(1, interp),6:F2}% | warm {_icWarm[i],12} {100.0 * _icWarm[i] / Math.Max(1, winterp),6:F2}% | {IcReasonText[i]}"));
            if (PcMachine.TimeProbe)
            {
                long q0 = System.Diagnostics.Stopwatch.GetTimestamp(), q = 0; for (int qi = 0; qi < 10_000_000; qi++) q += System.Diagnostics.Stopwatch.GetTimestamp(); long q1 = System.Diagnostics.Stopwatch.GetTimestamp();
                double probeNs = (q1 - q0) * 1e9 / System.Diagnostics.Stopwatch.Frequency / 10_000_000;
                long it = 0; for (int i = 0; i < IR_N; i++) it += _icTicks[i];
                w.WriteLine(string.Create(ci, $"interpcensus: timed: Exec1 {cpu.TicksExec1 * tk:F0} ms, interpreted steps {it * tk:F0} ms, steps that ran blocks {_icBlockTicks * tk:F0} ms; probe {probeNs:F1} ns per GetTimestamp ({q & 1}), 2 per Exec1 step (the census's own bookkeeping is outside the timed span but inside Exec1)"));
                for (int i = 0; i < IR_N; i++) if (_icTot[i] > 0)
                    w.WriteLine(string.Create(ci, $"interpcensus: timed reason {i,2} {IcReason[i],-20} {_icTicks[i] * tk,10:F1} ms raw, {_icTicks[i] * 1e9 / System.Diagnostics.Stopwatch.Frequency / _icTot[i],8:F1} ns/step raw, {Math.Max(0, _icTicks[i] * 1e9 / System.Diagnostics.Stopwatch.Frequency / _icTot[i] - probeNs),8:F1} ns/step less one probe"));
            }
            H($"{_icSteps},{_icRuns},{_icRetired},{interp}");
            w.WriteLine($"interpcensus: hash {h:X16} (frames.csv rows + address counts + totals; two X86_JITSYNC=1 runs must print the same)");
        }
        Console.Error.WriteLine($"interpcensus: wrote {IcOut}.frames.csv / .addr.csv / .summary.txt; {_ic.Count} addresses, hash {h:X16}");
    }
}
