// x64 megasprint, wave 3A, lane S6-hard (2026-12-22): HARDENING of the native x64 backend. No speed work.
// Owner: lane S6-hard (this file). Every hook in a file of another lane is one line marked `// W3-S6` (list: reports/S6-hard.md).
//
// 1. A FULL ARENA (X86_X64FULL, default "il" = the behaviour before this lane, hash-identical).
//    Before: a region that did not fit was declined (ArenaFull), counted, and compiled by IL for the rest of the process: an "x64 run"
//    silently became a mix of the two compilers (that is how the IL arm's byte-shift defect showed up in x64 fuzz runs, reports/REV-L7.md
//    issue 2), and nothing ever brought the native backend back. Now, whatever the policy, the FIRST full arena is said LOUDLY on stderr
//    (with the arena's numbers), every one is counted, and the run's report carries a `*** ARENA FULL` line.
//      X86_X64FULL=il      (default) as before: the region goes to IL.
//      X86_X64FULL=interp  the region gets a block that declines every entry: its instructions are INTERPRETED (the interpreter is the
//                          ground truth, so a full arena can never bring another compiler's behaviour into the run). Counted.
//      X86_X64FULL=flush   as interp for the region that did not fit, AND the CPU that next enters native code drops everything it
//                          compiled (its variant table, its dispatch table, its chain table), the dead blocks are collected and their
//                          space goes back to the arena, which in this mode merges neighbouring free blocks and gives the top back
//                          (X64Arena.Fit*). Hot code is compiled again. Counted and reported (flushes, bytes won back, a LOUD line when
//                          a flush wins back less than a quarter of the arena: the arena is smaller than the live set).
//    X86_X64HARDMUT=1..3 (TEST ONLY): planted errors in the flush: 1 the chain table keeps its native targets, 2 the merging allocator
//    hands out a block that overlaps its neighbour by 64 bytes, 3 the flush frees the CPU's native blocks at once (while they are
//    still reachable), 6 the flush also runs where a COMPILER THREAD passes (the defect REV-S6 found: see HardFlush).
//    THE FLUSH RUNS ON THE CPU's OWN THREAD ONLY (fix pass, REV-S6 issue 1): the background compiler's workers call a new block with
//    entry -1 right after the Compile that asked for the flush; before the fix the flush ran there, on the worker, clearing the CPU's
//    tables while the CPU thread ran (measured by REV-S6: 13 of 21 flushes of a StarCraft run). Now such a pass is counted and left
//    alone; the flush waits for the CPU's next real entry. The report says how many flushes ran on a compiler thread: it must be 0.
//
// 2. PLANTED DEVICE-MEMORY ERRORS ON THE x64 PATH (X86_X64DEVMUT=n, TEST ONLY, default 0).
//    Native code never touches device memory: a device page has no RAM tag, so the access restarts in the interpreter (XC_STEP) or is
//    done by a helper (XC_HELPER). The IL compiler's 13 planted errors (X86_TWINMUT, JMutRd / JMutWr) sit in helpers native code never
//    calls, so on x64 they plant nothing and "SUPERDEV 13 of 13" proved nothing about x64 (reports/CORE_VERIFY.md F2). These are the
//    same errors on x64's own out-of-line path: while the dispatcher runs an instruction for a native block, the CPU's bus is wrapped
//    and the device access is made wrong in the same 12 ways (numbers as X86_TWINMUT; 11 lives in shared code and bites x64 already):
//    1 read twice, 2 read address ^ 1, 3 32-bit read as two 16-bit, 4 16-bit read high byte first, 5 read skips the device (0),
//    6 write dropped, 7 write twice, 8 32-bit write value ^ 80h, 9 one write in 1000 dropped, 10 one read in 1000 skips the device,
//    12 32-bit write high byte first, 13 32-bit write as two 16-bit.
//    The interpreter's own steps (code that is not compiled yet) are NOT touched: only what a native block asked for.
//    The native guards themselves (the tag test, the device window with paging off) have lane Mem's X86_X64MEMMUT 6, 9, 12, 16.
//
// 3. 16-BIT CODE REGIONS (X86_X64C16=1, default off: declined to IL as before). See the C16 section below.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86;

internal sealed unsafe partial class X64Arena
{
    /// <summary>X86_X64FULL=flush: free blocks are kept as merged runs (offset -> size, end -> offset), an allocation takes the smallest
    /// run that fits and a run that ends at the top gives the top back. Off (default): the exact-size stacks as before.</summary>
    internal bool Fit;
    private readonly Dictionary<int, int> _fitStart = new(), _fitEnd = new();
    internal long FitMerges, FitSplits, FitTopBack;
    internal int FitRuns { get { lock (_lock) return _fitStart.Count; } }
    /// <summary>The largest block an allocation can get now (the largest free run, or what is left above the top).</summary>
    internal long FitLargest { get { lock (_lock) { long m = _size - _top; foreach (var kv in _fitStart) if (kv.Value > m) m = kv.Value; return m; } } }

    /// <summary>(Under _lock.) A free run for n bytes (n is a multiple of 64): the smallest that fits; the rest stays a run.</summary>
    private bool FitTake(int n, out int off)
    {
        off = -1; int best = int.MaxValue;
        foreach (var kv in _fitStart) if (kv.Value >= n && kv.Value < best) { best = kv.Value; off = kv.Key; if (best == n) break; }
        if (off < 0) return false;
        _fitStart.Remove(off); _fitEnd.Remove(off + best);
        if (best > n)
        {
            int ro = off + n - (I386.HardMutArena == 2 ? Class : 0), rn = off + best - ro;   // (- Class: planted error 2)
            _fitStart[ro] = rn; _fitEnd[ro + rn] = ro; FitSplits++;
        }
        return true;
    }

    /// <summary>(Under _lock.) Give a block back: merged with the free runs before and after it; a run that reaches the top lowers the top.</summary>
    private void FitGive(int off, int n)
    {
        if (_fitEnd.Remove(off, out int ps)) { int pn = _fitStart[ps]; _fitStart.Remove(ps); off = ps; n += pn; FitMerges++; }
        if (_fitStart.Remove(off + n, out int nn)) { _fitEnd.Remove(off + n + nn); n += nn; FitMerges++; }
        if (off + n == _top) { _top = off; FitTopBack++; }
        else { _fitStart[off] = n; _fitEnd[off + n] = off; }
    }
}

public sealed unsafe partial class I386
{
    /// <summary>X86_X64HARDMUT=2 as the arena sees it (the arena is outside I386's nested backend class).</summary>
    internal static readonly int HardMutArena = int.TryParse(Environment.GetEnvironmentVariable("X86_X64HARDMUT"), out int hm) ? hm : 0;

    private sealed unsafe partial class X64Backend
    {
        // ================================================================================================================ a full arena
        /// <summary>X86_X64FULL: 0 il (default), 1 interp, 2 flush.</summary>
        internal static readonly int HardFull = HardFullParse();
        internal static readonly int HardMut = HardMutArena;
        private static int HardFullParse()
        {
            string v = (Environment.GetEnvironmentVariable("X86_X64FULL") ?? "").Trim().ToLowerInvariant();
            int p = v switch { "" or "il" => 0, "interp" => 1, "flush" => 2, _ => -1 };
            if (p < 0) { Console.Error.WriteLine($"x86 x64 backend: *** X86_X64FULL=\"{v}\" is not il, interp or flush *** the default (il) is used"); p = 0; }
            if (p != 0) Console.Error.WriteLine($"x86 x64 backend: X86_X64FULL={v}: a region that does not fit in the arena is {(p == 1 ? "INTERPRETED (never compiled by il)" : "interpreted, and the arena is FLUSHED (every block of the CPU dropped, hot code compiled again)")}");
            if (HardMutArena != 0) Console.Error.WriteLine($"*** x86 x64 backend: X86_X64HARDMUT={HardMutArena}: a PLANTED DEFECT is active in the arena-full path (test only): results may be WRONG or the process may crash, by design ***");
            return p;
        }
        /// <summary>Regions that did not fit (all policies) / of them given a declining block / runs of declining blocks / flushes asked, done.</summary>
        internal static long HardFullRegions, HardFullInstrs, HardDeclineBlocks, HardDeclineRuns, HardFlushAsked, HardFlushes, HardFlushWon, HardFlushPoor, HardFlushDropped;
        private static int _hardFlushWanted, _hardFullSaid;
        private static long _hardLastFlushInstalls = -1;
        /// <summary>X86_X64FLUSHGAP=n (default 200000000 guest clock units, 10 s of a 20 MHz-clocked guest; 0 = never stop): the 4th flush
        /// inside 3 * n clock units means the arena is smaller than the code that is hot at once: every flush is a whole-heap
        /// collection and the same code (the IL fallback regions too) is compiled again. The flushing then STOPS for the rest of the
        /// process, loudly: the policy is "interp" from there. Measured, StarCraft from the reference state, X86_JITHOT=32: a 1 MB arena
        /// without this drew 446 frames in 500 s and a 4 MB one 634 in 401 s (73 flushes in 500 frames, 1.9 M clock units apart, each
        /// one recompiling about 800 regions); policy interp drew 2000 frames in 102 s.
        /// By the guest clock, not the host's: the same run stops at the same place every time.</summary>
        internal static readonly long HardFlushGap = long.TryParse(Environment.GetEnvironmentVariable("X86_X64FLUSHGAP"), out long fg) ? Math.Max(0, fg) : 200_000_000;
        private static readonly long[] _hardFlushCycs = { long.MinValue, long.MinValue, long.MinValue }; private static volatile bool _hardFlushStopped;
        internal static long HardFlushThrash;
        /// <summary>Passes of a compiler thread (or of a compile-only call, entry -1) that saw a flush due and left it for the CPU's own
        /// next entry / flushes that RAN on a compiler thread (must be 0; only X86_X64HARDMUT=6 makes it otherwise).</summary>
        internal static long HardFlushLeft, HardFlushOnWorker;
        private const string HardWorkerName = "x86 block compiler";   // (I386.Jit.cs: the name of the background compiler's threads)

        /// <summary>HOOK (Compile, when Install said "arena full"): count it, say it LOUDLY the first time, and apply X86_X64FULL. True: the
        /// region gets a block that declines every entry (interp / flush); false: decline with ArenaFull as before (il).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal bool HardArenaFull(JitRegion r, out JitBlockCode code)
        {
            code = default;
            long nth = Interlocked.Increment(ref HardFullRegions); Interlocked.Add(ref HardFullInstrs, r.Count);
            if (Interlocked.Exchange(ref _hardFullSaid, 1) == 0)
            {
                var ar = _rt!.Arena;
                Console.Error.WriteLine($"x86 x64 backend: *** THE CODE ARENA IS FULL *** {ar.Size >> 20} MB (X86_X64ARENA), {ar.Used} bytes used, {ar.Live} live, {_rt.Installs} blocks installed, {ar.Frees} freed; region {r.Start:X8} ({r.Count} instructions) does not fit. " +
                    (HardFull == 0 ? "From now on every region that does not fit is compiled by the IL backend (X86_X64FULL=il, the default): this run is a MIX of x64 and il code. X86_X64FULL=interp keeps il out; X86_X64FULL=flush drops the compiled code and starts again."
                     : HardFull == 1 ? "X86_X64FULL=interp: regions that do not fit are INTERPRETED from now on (counted)."
                     : "X86_X64FULL=flush: the CPU drops its compiled code and the arena is reused (counted)."));
            }
            if (HardFull == 0) return false;
            if (HardFull == 2 && !_hardFlushStopped && Interlocked.Exchange(ref _hardFlushWanted, 1) == 0) Interlocked.Increment(ref HardFlushAsked);
            Interlocked.Increment(ref HardDeclineBlocks);
            // a block with no native code: Run declines every entry (HardDeclineRun), the interpreter runs the instruction
            code = new JitBlockCode { Backend = JitBackendKind.X64, Native = 0, Handle = HardDeclineHandle, Size = 0, NativeInstrs = 0, OutOfLineInstrs = r.Count };
            return true;
        }
        internal const long HardDeclineHandle = -6;

        /// <summary>HOOK (Run, a block without native code): is it one of ours? Counted apart from run-bad-entry.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool HardDeclineRun(in JitBlockCode code, int entry)
        {
            if (code.Handle != HardDeclineHandle || code.Native != 0) return false;
            if (entry != -1) HardDeclineRuns++;
            return true;
        }

        /// <summary>HOOK (Run, first line; X86_X64FULL=flush only): a full arena was seen since the last flush.</summary>
        internal static bool HardFlushDue { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => HardFull == 2 && _hardFlushWanted != 0; }

        /// <summary>The CPU drops everything it compiled (CPU thread, before a native entry; the block about to run stays alive: its
        /// caller holds it). Then the dead blocks are collected and their arena space is given back.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void HardFlush(I386 cpu, int entry)
        {
            // CPU THREAD ONLY. entry -1 is the "compile only" call: the background compiler's worker makes it (I386.Jit.cs Work(),
            // I386.Ahead.cs), on ITS thread, right after the Compile that set the flag. A flush there would clear cpu._jitCodes, cpu._jcd
            // and the chain table and reap blocks while the CPU thread runs native code. So: not here, the flag stays set, and the CPU's
            // next real entry (always on the CPU's thread) does it. The thread name is tested too, as a second lock on the same door.
            bool worker = Thread.CurrentThread.Name == HardWorkerName;
            if (entry == -1 || worker)
            {
                if (HardMut != 6) { Interlocked.Increment(ref HardFlushLeft); return; }   // (6: planted error = the code before the fix)
                if (worker && Interlocked.Increment(ref HardFlushOnWorker) == 1) Console.Error.WriteLine("x86 x64 backend: *** AN ARENA FLUSH RUNS ON A COMPILER THREAD *** (X86_X64HARDMUT=6, planted): the CPU's tables are cleared under the running CPU");
            }
            if (Interlocked.Exchange(ref _hardFlushWanted, 0) == 0) return;
            var rt = _rt!; var ar = rt.Arena;
            long live0 = ar.Live;
            if (_hardLastFlushInstalls == rt.Installs) { Interlocked.Exchange(ref _hardFlushWanted, 0); return; }   // (nothing was installed since the last flush: nothing to win)
            long cycNow = cpu.Cycle, third = _hardFlushCycs[0];
            _hardFlushCycs[0] = _hardFlushCycs[1]; _hardFlushCycs[1] = _hardFlushCycs[2]; _hardFlushCycs[2] = cycNow;
            if (HardFlushGap != 0 && third != long.MinValue && cycNow - third >= 0 && cycNow - third < 3 * HardFlushGap)
            {
                HardFlushThrash++;
                _hardFlushStopped = true;
                Console.Error.WriteLine($"x86 x64 backend: *** ARENA FLUSHING STOPPED *** this would be the 4th flush in {cycNow - third} guest clock units (limit: 3 x X86_X64FLUSHGAP = {3 * HardFlushGap}): the {ar.Size >> 20} MB arena is smaller than the code that is hot at once. From here a region that does not fit is INTERPRETED (as X86_X64FULL=interp), counted. Raise X86_X64ARENA (X86_X64FLUSHGAP=0 never stops).");
                return;
            }
            HardFlushes++;
            int dropped = 0;
            foreach (var vs in cpu._jitCodes.Values) foreach (var c in vs) if (c != null) dropped++;
            HardFlushDropped += dropped;
            if (HardMut == 3)
            {   // planted error 3: free the native blocks NOW, reachable or not
                BlockInfo?[] bs; lock (_slotLock) bs = (BlockInfo?[])_blocks.Clone();
                foreach (var b in bs) if (b != null) { lock (_slotLock) { _blocks[b.Slot] = null; _freeSlots.Push(b.Slot); } rt.Free(b.Native, b.Bytes); }
            }
            cpu._jitCodes.Clear();
            Array.Clear(cpu._jcd);
            if (_flowCpus.TryGetValue(cpu, out var fc))
            {
                Array.Clear(fc.Infos); Array.Clear(fc.Codes); fc.LastP = 0;
                if (fc.Tab != null && HardMut != 1)   // (planted error 1: the native table keeps its targets)
                {
                    NativeMemory.Clear(fc.Tab, (nuint)FlowTabN * 32);
                    for (int i = 0; i < FlowTabN; i++) *(ulong*)(fc.Tab + i * 32 + 8) = ulong.MaxValue;   // (no generation is this one: never a hit)
                }
            }
            GC.Collect(); GC.WaitForPendingFinalizers();
            cpu.X64Reap();
            long won = live0 - ar.Live;
            HardFlushWon += won;
            _hardLastFlushInstalls = rt.Installs;
            if (won < ar.Size / 4)
            {
                if (HardFlushPoor++ < 4) Console.Error.WriteLine($"x86 x64 backend: *** ARENA FLUSH {HardFlushes} won back only {won} of {ar.Size} bytes ({ar.Live} still live, {dropped} blocks dropped) ***{(I386.JitStats ? " X86_JITSTAT IS SET: it keeps every block of the run for its statistics, so a flush frees nothing in this run (test the flush without it; --x86armfuzz: --nostat);" : "")} blocks of other CPUs, of the running chain or of the background compiler are still alive, or the arena is smaller than the code that is hot at once: raise X86_X64ARENA");
            }
        }

        /// <summary>The lane's lines of a run's report (one hook in the constructor's list).</summary>
        internal static string HardSummary()
        {
            var sb = new System.Text.StringBuilder();
            long full = Interlocked.Read(ref HardFullRegions);
            var ar = X64Rt.Started ? X64Rt.Shared?.Arena : null;
            if (full != 0)
                sb.Append($"*** x86 x64 ARENA FULL: {full} regions ({Interlocked.Read(ref HardFullInstrs)} instructions) did not fit; policy X86_X64FULL={(HardFull == 0 ? "il (they were compiled by IL: this run MIXES the two compilers)" : HardFull == 1 ? "interp" : "flush")}");
            else sb.Append($"x86 x64 arena: never full; policy X86_X64FULL={(HardFull == 0 ? "il" : HardFull == 1 ? "interp" : "flush")}");
            if (HardFull != 0) sb.Append($"; declining blocks {Interlocked.Read(ref HardDeclineBlocks)} (their entries: {HardDeclineRuns}, each one an interpreted instruction)");
            if (HardFull == 2) sb.Append($"; flushes asked {Interlocked.Read(ref HardFlushAsked)}, done {HardFlushes}, blocks dropped {HardFlushDropped}, bytes won back {HardFlushWon}, poor flushes {HardFlushPoor}, flush left to the CPU thread by a compile-only pass {Interlocked.Read(ref HardFlushLeft)}, flushes that RAN ON A COMPILER THREAD {Interlocked.Read(ref HardFlushOnWorker)}{(Interlocked.Read(ref HardFlushOnWorker) != 0 ? " *** MUST BE 0 ***" : "")}{(_hardFlushStopped ? " *** FLUSHING STOPPED (arena smaller than the hot code): policy interp from there ***" : "")}");
            if (ar != null && ar.Fit) sb.Append($"; merging allocator: {ar.FitRuns} free runs, largest free {ar.FitLargest}, merges {ar.FitMerges}, splits {ar.FitSplits}, top given back {ar.FitTopBack}");
            if (full != 0) sb.Append(" ***");
            if (HardDevMut != 0) sb.AppendLine().Append($"*** x86 x64 X86_X64DEVMUT={HardDevMut} (PLANTED device error on the x64 out-of-line path): out-of-line instructions wrapped {HardDevWraps}, device reads seen {HardDevReads}, writes seen {HardDevWrites}, made wrong {HardDevHits} ***");
            if (HardC16) sb.AppendLine().Append(HardC16Summary());
            return sb.ToString();
        }

        // ================================================================================================================ planted device errors
        /// <summary>X86_X64DEVMUT (see the file header). TEST ONLY.</summary>
        internal static readonly int HardDevMut = HardDevParse();
        private static int HardDevParse()
        {
            if (!int.TryParse(Environment.GetEnvironmentVariable("X86_X64DEVMUT"), out int m) || m == 0) return 0;
            Console.Error.WriteLine($"*** x86 x64 backend: X86_X64DEVMUT={m}: a PLANTED DEFECT is active on the native backend's device-memory path (test only): results are WRONG by design ***");
            return m;
        }
        internal static long HardDevWraps, HardDevReads, HardDevWrites, HardDevHits;

        /// <summary>The CPU's bus with one planted error (numbers as X86_TWINMUT). Only memory calls change: they are device memory by definition.</summary>
        private sealed class HardBus : IX86Bus
        {
            public readonly IX86Bus B; private long _n;
            public HardBus(IX86Bus b) { B = b; }
            public byte In8(int port) => B.In8(port); public void Out8(int port, byte v) => B.Out8(port, v);
            public ushort In16(int port) => B.In16(port); public void Out16(int port, ushort v) => B.Out16(port, v);
            public uint In32(int port) => B.In32(port); public void Out32(int port, uint v) => B.Out32(port, v);
            public bool MapsIoMem => B.MapsIoMem;
            public int AckIrq() => B.AckIrq();
            private bool Rd(ref uint a, out uint zero)
            {   // true: the read is skipped (value 0)
                zero = 0; _n++; HardDevReads++;
                switch (HardDevMut)
                {
                    case 1: HardDevHits++; B.MemRead8(a); break;
                    case 2: HardDevHits++; a ^= 1; break;
                    case 5: HardDevHits++; return true;
                    case 10 when _n % 1000 == 0: HardDevHits++; return true;
                }
                return false;
            }
            public byte MemRead8(uint a) => Rd(ref a, out _) ? (byte)0 : B.MemRead8(a);
            public ushort MemRead16(uint a)
            {
                if (Rd(ref a, out _)) return 0;
                if (HardDevMut == 4) { HardDevHits++; uint hi = B.MemRead8(a + 1); uint lo = B.MemRead8(a); return (ushort)(lo | hi << 8); }
                return B.MemRead16(a);
            }
            public uint MemRead32(uint a)
            {
                if (Rd(ref a, out _)) return 0;
                if (HardDevMut == 3) { HardDevHits++; return B.MemRead16(a) | (uint)B.MemRead16(a + 2) << 16; }
                return B.MemRead32(a);
            }
            private bool Wr(uint a, uint v)
            {   // true: the write is dropped
                _n++; HardDevWrites++;
                switch (HardDevMut)
                {
                    case 6: HardDevHits++; return true;
                    case 7: HardDevHits++; B.MemWrite8(a, (byte)v); break;
                    case 9 when _n % 1000 == 0: HardDevHits++; return true;
                }
                return false;
            }
            public void MemWrite8(uint a, byte v) { if (!Wr(a, v)) B.MemWrite8(a, v); }
            public void MemWrite16(uint a, ushort v) { if (!Wr(a, v)) B.MemWrite16(a, v); }
            public void MemWrite32(uint a, uint v)
            {
                if (Wr(a, v)) return;
                switch (HardDevMut)
                {
                    case 8: HardDevHits++; v ^= 0x80; break;
                    case 12: HardDevHits++; B.MemWrite8(a + 3, (byte)(v >> 24)); B.MemWrite8(a + 2, (byte)(v >> 16)); B.MemWrite8(a + 1, (byte)(v >> 8)); B.MemWrite8(a, (byte)v); return;
                    case 13: HardDevHits++; B.MemWrite16(a, (ushort)v); B.MemWrite16(a + 2, (ushort)(v >> 16)); return;
                }
                B.MemWrite32(a, v);
            }
        }
        private static readonly ConditionalWeakTable<I386, HardBus> _hardBuses = new();

        /// <summary>HOOK (Run, XC_STEP; only when X86_X64DEVMUT is set): the interpreter runs the instruction a native block left for, on the wrong bus.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int HardDevStep(I386 cpu, uint ip, long cyc, int st)
        {
            ref IX86Bus slot = ref Unsafe.AsRef(in cpu._bus);
            var real = slot; var hb = _hardBuses.GetValue(cpu, c => new HardBus(real));
            HardDevWraps++; slot = hb;
            try { return cpu.JInterp(ip, cyc, st); }
            finally { slot = real; }
        }
        /// <summary>HOOK (Run, XC_HELPER; only when X86_X64DEVMUT is set): the same around a helper.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int HardDevHelper(nint fn, I386 cpu, BlockInfo bi, int k, ref long cyc)
        {
            ref IX86Bus slot = ref Unsafe.AsRef(in cpu._bus);
            var real = slot; var hb = _hardBuses.GetValue(cpu, c => new HardBus(real));
            HardDevWraps++; slot = hb;
            try { return ((delegate*<I386, BlockInfo, int, ref long, int>)fn)(cpu, bi, k, ref cyc); }
            finally { slot = real; }
        }

        // ================================================================================================================ 16-bit code regions
        // X86_X64C16=1 (default off: a 16-bit code region is declined to IL, as before). WHY: every real-mode and 16-bit protected-mode
        // region ran on IL, so the SST hardware suite (16-bit real mode, 1.76 M hardware vectors), the DOS boots and the 16-bit parts of
        // Win98 never ran one native instruction: "SST on the x64 arm" passed on IL's merits (reports/CORE_VERIFY.md F1).
        // WHAT differs in 16-bit code for native code (everything else is in the decoded form: DEntry.Bits / O16 / A16, which the
        // emitters already follow, because 32-bit code has the 66 / 67 prefixes too):
        //   - a RELATIVE JUMP's target Ip is masked to 16 bits (the interpreter's JumpRel: by the CODE size, whatever the operand size).
        //     Ctx.HardC16Wrap (hook in the core's Edge): the target's Ip is computed at run time; when it does not fit in 16 bits the
        //     instruction is committed and the block is left with the masked Ip. Otherwise the edge is the 32-bit one.
        //   - the instructions' own Ips are not masked (the interpreter adds the length without a mask). The spin fold compares
        //     physical addresses, which equals the interpreter's Ip compare only while no Ip of the block is past FFFF: the dispatcher
        //     checks before every entry that all of the block's Ips are inside 0..FFFF (10000 for the address after the last one),
        //     else it declines the entry (the interpreter runs the instruction), counted.
        //   - near CALL / RET and the indirect CALL / JMP stay INTERPRETED in 16-bit code (their 16-bit forms are refused by lane Flow
        //     already; the 32-bit forms with a 66 prefix are not proven against the interpreter's masking rules). x87 / MMX too (no
        //     16-bit x87 test in the lane's set; the FPU instruction pointers are written by code size).
        //   - native chaining is not combined with it: with X86_X64CHAIN set, 16-bit regions are declined as before (said once).
        //   - stack forms on a 16-bit stack are lane Mem's counted exits (Stack16) as before: no native PUSH / POP in real mode.
        // X86_X64C16DENY=k<n>,... : more DEntry Kinds that stay interpreted in 16-bit regions (to bisect a difference).
        // X86_X64HARDMUT=4, 5, 7 (TEST ONLY): 4 a jump's target Ip is not masked (no HardC16Wrap), 5 the entry test on the block's Ip span always
        // passes, 7 a jump that wraps leaves the block WITHOUT its commit (the clock and the budget of the instructions run so far are lost:
        // REV-S6's planted defect 1, which SST, test386 and armfuzz cannot see). 8 is in I386.cs (X86_PTEDCACHE: TlbRefill keeps the entry's
        // "dirty bit already set" mark, REV-S6's planted defect 4). All four are caught by the directed 16-bit floppy, UAT/pc16 (suite cases pc-d16-*).
        private static readonly bool[] _hardC16Deny = new bool[256];   // (before HardC16: static initialisers run in text order)
        internal static readonly bool HardC16 = HardC16Parse();
        internal static long HardC16Regions, HardC16Declined, HardC16EntryDeclines, HardC16Sites;
        private static bool HardC16Parse()
        {
            if (Environment.GetEnvironmentVariable("X86_X64C16") != "1") return false;
            // (not FlowChain itself: another file's static may not be set yet; parsed exactly as lane Flow parses it, so "+2" or " 2" count too: REV-S6 issue 8)
            if (Environment.GetEnvironmentVariable("X86_X64CHAIN") is string ch && int.TryParse(ch, out int chn) && chn is 1 or 2)
            {
                Console.Error.WriteLine("x86 x64 backend: *** X86_X64C16=1 is IGNORED with X86_X64CHAIN *** native 16-bit regions are not combined with chaining yet: 16-bit code regions are declined to IL as before");
                return false;
            }
            _hardC16Deny[DK_CALL] = _hardC16Deny[DK_RET] = _hardC16Deny[DK_FPU] = _hardC16Deny[DK_MMX] = true;
            string extra = Environment.GetEnvironmentVariable("X86_X64C16DENY") ?? "";
            foreach (string t0 in extra.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string t = t0.Trim().TrimStart('k', 'K');
                if (int.TryParse(t, out int k) && (uint)k < 256) _hardC16Deny[k] = true; else Console.Error.WriteLine($"x86 x64 backend: X86_X64C16DENY token \"{t0}\" not understood (IGNORED)");
            }
            Console.Error.WriteLine($"x86 x64 backend: X86_X64C16=1: 16-bit code regions are compiled natively (lane S6-hard){(extra.Length != 0 ? "; X86_X64C16DENY=" + extra : "")}");
            return true;
        }

        /// <summary>HOOK (Compile): may this 16-bit region be native? (Off: declined to IL as before, same counter.)</summary>
        internal static bool HardC16Ok(JitRegion r)
        {
            if (!HardC16 || r.Sup != null) { if (HardC16) Interlocked.Increment(ref HardC16Declined); return false; }
            Interlocked.Increment(ref HardC16Regions);
            return true;
        }
        /// <summary>HOOK (EmitRegion): a form that stays interpreted in a 16-bit region.</summary>
        internal static bool HardC16Deny(DEntry e)
        {
            bool no = _hardC16Deny[e.Kind] || e.Kind == DK_GRP5 && e.Reg is >= 2 and <= 5;
            if (no) Interlocked.Increment(ref HardC16Sites);
            return no;
        }

        internal sealed partial class BlockInfo
        {
            /// <summary>A 16-bit code region; the lowest Ip of its instructions and the highest address after one, relative to instruction 0's Ip.</summary>
            public bool C16; public int C16Lo, C16Hi;
        }
        /// <summary>HOOK (Compile, a 16-bit region): the Ip span of the block.</summary>
        internal static void HardC16Block(BlockInfo bi)
        {
            int lo = 0, hi = 0;
            for (int k = 0; k < bi.IpRel.Length; k++)
            {
                int a = unchecked((int)(bi.IpRel[k] - bi.IpRel[0])), b = unchecked((int)(bi.NextRel[k] - bi.IpRel[0]));
                if (a < lo) lo = a; if (b > hi) hi = b;
            }
            bi.C16 = true; bi.C16Lo = lo; bi.C16Hi = hi;
        }
        /// <summary>HOOK (Run, a 16-bit block): every Ip of the block inside 0..FFFF in this run (see above)? No: the entry is declined.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool HardC16Entry(I386 cpu, BlockInfo bi, int entry)
        {
            long ip0 = (long)cpu.Ip - unchecked((int)(bi.IpRel[entry] - bi.IpRel[0]));
            if (ip0 + bi.C16Lo >= 0 && ip0 + bi.C16Hi <= 0x10000 || HardMut == 5) return true;   // (5: planted error)
            HardC16EntryDeclines++;
            return false;
        }
        internal static string HardC16Summary() =>
            $"x86 x64 X86_X64C16=1: 16-bit code regions native {Interlocked.Read(ref HardC16Regions)}, declined {Interlocked.Read(ref HardC16Declined)} (superblocks), forms kept interpreted in them (CALL / RET / indirect / x87 / MMX / X86_X64C16DENY) {Interlocked.Read(ref HardC16Sites)}, entries declined because an Ip of the block is past FFFF {HardC16EntryDeclines}";

        internal sealed partial class Ctx
        {
            /// <summary>HOOK (the core's Edge, a jump edge of a 16-bit region, before the commit): the target's Ip does not fit in 16 bits ->
            /// commit the instruction and leave with the masked Ip (the interpreter's JumpRel). Clobbers T2 and the host flags.</summary>
            internal void HardC16Wrap(uint target)
            {
                if (HardMut == 4) return;   // (planted error 4)
                int ok = A.NewLabel();
                uint rel = target + D[K];
                A.MovRM(4, T2, St(XIpD)); if (rel != 0) A.Lea(4, T2, new X64M(T2, unchecked((int)rel)));
                A.TestRI(4, T2, unchecked((int)0xFFFF0000u));
                A.Jcc(X64Cc.E, ok);
                if (HardMut != 7) Commit();   // (7: planted error)
                A.MovRM(4, X64Map.ExitArg1, St(XIpD)); if (rel != 0) A.Lea(4, X64Map.ExitArg1, new X64M(X64Map.ExitArg1, unchecked((int)rel)));
                A.MovzxRR(4, X64Map.ExitArg1, 2, X64Map.ExitArg1);
                A.MovRI(4, X64Map.ExitArg0, IpRel); A.MovRI(4, X64Map.ExitCode, XC_LEAVE_IP); A.JmpTo(Rt.ExitStub);
                A.Bind(ok);
            }
        }
    }
}
