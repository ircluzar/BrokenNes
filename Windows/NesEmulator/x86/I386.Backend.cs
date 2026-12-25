// Intel 80386 core: the JIT backend seam (x64 megasprint lane L2, 2026-12-21). Written for BrokenNes (not part of the tiny386 port).
//
// The shared front-end (discovery, superblocks, byte ranges, JitStamp / JitSame, segment specialisation, variants, the async worker,
// JitDrain's install, the _je / _jcd dispatch, linking) hands every region to a code backend through IJitBackend.Compile(JitRegion):
//
//   JitBuild -> EmitFit (I386.Jit.cs: makes the JitRegion) -> JitFit (here: picks the backend, shrinks an over-size region) -> IJitBackend
//
//   IlBackend   today's Reflection.Emit block compiler (I386.Emit in I386.Jit.cs), unchanged: the same IL, byte for byte. The portable
//               default, the fallback, and the second oracle.
//   X64Backend  the native emitter (X64Backend.cs, lane L3 runtime; lanes L4-L7 emitters).
//
// X86_BACKEND=il|x64 (default il). With il nothing of the x64 backend is touched: no arena, no counter line, the same code as before.
// With x64 each region goes to X64Backend first; a region it does not compile (a form without an emitter yet, X86_X64DENY, a shape it
// does not handle, the kill switch, a full arena, an error) is compiled by IlBackend instead. That fallback is NEVER silent: every one is
// counted by reason and by form (the DEntry Kind of the first instruction the backend refused), the first 16 are written to stderr, and
// the process prints the counters to stderr when it ends (I386.BackendSummary(); also with X86_BACKEND=il set explicitly or
// X86_BACKENDSTAT=1; with X86_BACKEND unset, the default, nothing is printed).
//
// A native block reaches the front-end as a JitFn (NativeBlock.Run -> IJitBackend.Run, the backend's exit-code dispatcher), so every
// call site of a block (JitTry, JRun, JExitLink, the flat trampoline, the census and JITSTAT runners) is the same for both backends and
// the IL path has no new test on it. Its arena space is given back on the CPU's thread after the garbage collector found the block
// unreachable (NativeBlock's finalizer -> X64Reap), which is the same lifetime rule IL blocks have always had.
//
// X86_X64STUB=1 (seam test, off by default; needs X86_BACKEND=x64): every form that has no emitter yet gets one that leaves the block
// at once with JIT_DECLINE ("interpret this instruction"). Every region then compiles to native code, is installed, validated, entered
// through the native entry stub and left through the exit stub, and the interpreter runs the guest code: the whole seam is exercised
// with real guest programs before the first real emitter exists, and the result must equal the interpreter's.

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

namespace NesEmulator.X86;

public sealed partial class I386
{
    /// <summary>Today's block compiler behind the seam. Compile is <see cref="Emit"/> with the region's fields as its arguments: the IL it
    /// writes is exactly what it was before the seam. It never declines; a region it cannot compile throws as it always did (the M8RAM
    /// layout check: JitBuild's own catch counts and reports it), which the seam passes on untouched.</summary>
    private sealed class IlBackend : IJitBackend
    {
        public JitBackendKind Kind => JitBackendKind.Il;
        public string Name => "il";
        public bool Available => true;
        public string? WhyUnavailable => null;
        /// <summary>X86_JITILMAX: IL bytes per region (0 = any).</summary>
        public int SizeMax => JitIlMax;

        public bool Compile(I386 cpu, JitRegion r, out JitBlockCode code, out JitDecline why, out int index, out int detail)
        {
            why = JitDecline.None; index = -1; detail = -1;
            var fn = cpu.Emit(r.Start, r.Pas, r.Ins, r.Lo, r.Hi, r.C16, r.MemSize, r.IoMem, r.Pg, r.Spec, out int il, r.ExtraCost ?? cpu.JitCosts(r.Pas, r.Ins, r.CodeBytes!, r.CodeAt!, r.CodeLen!), sup: r.Sup);
            code = new JitBlockCode { Backend = JitBackendKind.Il, Fn = fn, Size = il, NativeInstrs = 0, OutOfLineInstrs = 0 };
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Run(I386 cpu, in JitBlockCode code, int entry) => code.Fn!(cpu, entry);
        public void Release(I386 cpu, in JitBlockCode code) { }
    }

    private static readonly IlBackend BackendIl = new();

    /// <summary>What X86_BACKEND asked for, as given (null: unset).</summary>
    private static readonly string? BackendEnv = Environment.GetEnvironmentVariable("X86_BACKEND");
    // (These two come BEFORE BackendX64On: static initialisers run in text order and BackendPick reads them. L2 close review, 2026-12-21:
    // BackendStat stood after it, so X86_BACKENDSTAT=1 without X86_BACKEND printed nothing.)
    /// <summary>X86_X64STUB=1: the seam test (see the file header).</summary>
    private static readonly bool X64Stub = Environment.GetEnvironmentVariable("X86_X64STUB") == "1";
    /// <summary>X86_BACKENDSTAT=1: print the counters at process end also when X86_BACKEND is unset (any run that sets X86_BACKEND prints them:
    /// a harness that asked for a backend can confirm which one ran; tools/x86bench reads the `x86 backend: asked` line).</summary>
    private static readonly bool BackendStat = Environment.GetEnvironmentVariable("X86_BACKENDSTAT") == "1";
    /// <summary>X86_BACKEND=x64: regions go to the native backend first. Anything but il / x64 is said LOUDLY, counted, and runs il.</summary>
    private static readonly bool BackendX64On = BackendPick();
    /// <summary>The backend this process asks for: "il" or "x64".</summary>
    public static string BackendName => BackendX64On ? "x64" : "il";
    /// <summary>X86_BACKEND held something that is neither il nor x64 (1) or not (0).</summary>
    public static int BackendBadEnv;
    /// <summary>X86_BACKEND=x64 was asked in a process whose block compiler is off (1): nothing can be compiled, said LOUDLY, counted.</summary>
    public static int BackendNoCompiler;
    /// <summary>X86_X64STUB=1 was set without X86_BACKEND=x64 (1): ignored, said LOUDLY, counted.</summary>
    public static int BackendStubIgnored;

    private static bool BackendPick()
    {
        string v = (BackendEnv ?? "il").Trim().ToLowerInvariant();
        bool x64 = v == "x64";
        if (!x64 && v != "il" && v.Length != 0)
        {
            BackendBadEnv = 1;
            Console.Error.WriteLine($"x86 backend: *** X86_BACKEND=\"{BackendEnv}\" is not il or x64 *** this run uses the il backend (counted: bad-env 1)");
        }
        // (the same test as JitOn in I386.Jit.cs, which may not be initialised yet when this runs)
        if (x64 && !(RuntimeFeature.IsDynamicCodeCompiled && Environment.GetEnvironmentVariable("X86_NOJIT") == null))
        {
            BackendNoCompiler = 1;
            Console.Error.WriteLine("x86 backend: *** X86_BACKEND=x64 but the block compiler is OFF in this process (X86_NOJIT is set, or the runtime cannot compile dynamic code) *** nothing is compiled, every instruction is interpreted; this run is NOT an x64 run (counted: no-compiler 1)");
        }
        if (X64Stub && !x64)
        {
            BackendStubIgnored = 1;
            Console.Error.WriteLine("x86 backend: *** X86_X64STUB=1 is IGNORED *** it needs X86_BACKEND=x64; this run uses the il backend and is not a seam test (counted: stub-ignored 1)");
        }
        if (x64 && Environment.GetEnvironmentVariable("X86_JITCACHE") is { Length: > 0 })
            Console.Error.WriteLine("x86 backend: *** X86_BACKEND=x64 with X86_JITCACHE *** a cache hit is a stored IL block that is installed WITHOUT passing the seam (I386.Jit.cs JitBuild), a miss is declined (Shape) and compiled by il: no region of this run can be native. The hits are counted at process end.");
        if (BackendEnv != null || BackendStat || BackendStubIgnored != 0) AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Console.Error.WriteLine(BackendSummary()); } catch (Exception) { } };
        return x64;
    }

    private static readonly object _x64Lock = new();
    private static X64Backend? _x64;
    private static bool _x64Tried;
    /// <summary>The process's native backend (started on first use; its runtime says LOUDLY once when it cannot start, and then every
    /// region is declined Unavailable and counted). Null only when X86_BACKEND is not x64.</summary>
    private static X64Backend? BackendX64()
    {
        if (!BackendX64On) return null;
        if (_x64Tried) return _x64;
        lock (_x64Lock)
        {
            if (_x64Tried) return _x64;
            var be = new X64Backend();
            if (X64Stub) X64StubRegister(be);
            _x64 = be; _x64Tried = true;
            return be;
        }
    }

    /// <summary>Can this process run the x64 arm (the tools' --arm x64)? True when X86_BACKEND=x64 and the native runtime started. Regions
    /// the backend declines still run on IL: the tools print <see cref="BackendSummary"/>, which says how many.</summary>
    public static bool BackendX64Ready(out string why)
    {
        why = "";
        if (!JitOn) { why = "arm x64 REFUSED: the block compiler is off in this process (X86_NOJIT is set, or the runtime cannot compile dynamic code)"; return false; }
        if (!BackendX64On) { why = $"arm x64 REFUSED: this process runs backend {BackendName} (X86_BACKEND is {(BackendEnv == null ? "unset" : "\"" + BackendEnv + "\"")}); set X86_BACKEND=x64 before the first CPU is made; NOT falling back to il"; return false; }
        var be = BackendX64()!;
        if (be.Available) return true;
        why = $"arm x64 REFUSED: the native x64 runtime is not available ({be.WhyUnavailable}); NOT falling back to il";
        return false;
    }

    // ---- counters (per process; JitBackendStats holds the per-reason / per-form ones) ----
    /// <summary>Guest instructions in the regions each backend compiled, and in the regions x64 declined (which IL compiled).</summary>
    public static long BackendInstrsIl, BackendInstrsX64, BackendInstrsFellBack;
    /// <summary>Of BackendInstrsX64: instructions the native code really does / instructions whose native code only leaves to the interpreter or
    /// a helper (JitBlockCode.NativeInstrs / OutOfLineInstrs). The second one is a fallback inside a native region: it is reported, never hidden
    /// in the x64 share (L2 close review).</summary>
    public static long BackendInstrsX64Native, BackendInstrsX64OutOfLine;
    /// <summary>Regions whose IL compile threw (JitBuild's catch then leaves the address to the interpreter, as it did before the seam, where
    /// only the M8RAM kind was reported): counted here so that "fell back to il" never hides an interpreted region (L2 close review).</summary>
    public static long BackendIlThrew;
    /// <summary>Native blocks entered (X86_BACKEND=x64), blocks given back to the arena, blocks made by the seam-test stub.</summary>
    public static long X64BlockRuns, X64BlocksReleased, X64StubBlocks;

    /// <summary>A native block as the front-end holds it: the JitFn it calls is <see cref="Run"/>. When nothing refers to it any more
    /// (its JitCode fell out of the variant table and the dispatch table) the finalizer queues its arena space for the CPU's thread.</summary>
    /// <summary>X86_X64RUNPROBE=1 (lane RUN200, diagnostics, default off): the probe's marks in Exec1 and JitTry (kept here, so the hooks read no static of X64Backend).</summary>
    private static readonly bool RunProbeOn = Environment.GetEnvironmentVariable("X86_X64RUNPROBE") == "1";
    private sealed class NativeBlock
    {
        private readonly X64Backend _be;
        private readonly JitBlockCode _blk;
        public NativeBlock(X64Backend be, in JitBlockCode blk) { _be = be; _blk = blk; }
        public int Run(I386 c, int k)
        {
            if (k >= 0) X64BlockRuns++;   // (entry -1 is the compile-only call, also made by worker threads: not a run)
            int rc = _be.Run(c, in _blk, k);
            GC.KeepAlive(this);   // (not collected, so not queued for release, while its code runs: a dispatcher service may reach X64Reap)
            return rc;
        }
        ~NativeBlock() { _x64Dead.Enqueue(_blk); }
    }

    private static readonly ConcurrentQueue<JitBlockCode> _x64Dead = new();
    /// <summary>Give dead native blocks back to the arena (the CPU's thread: JitBuild calls it before it asks for new code).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void X64Reap()
    {
        var be = _x64;
        if (be == null) return;
        while (_x64Dead.TryDequeue(out var blk))
        {
            try { be.Release(this, in blk); X64BlocksReleased++; }
            catch (Exception e) { X64Rt.Count("release-error"); Console.Error.WriteLine($"x86 x64 backend: Release failed: {e.GetType().Name}: {e.Message}"); }
        }
    }

    /// <summary>
    /// A region's code from the backend X86_BACKEND asks for (called on the CPU's thread with X86_JITSYNC, else on a JitWorker thread).
    /// The shrink loop is the one EmitFit had: a region whose code is over the backend's SizeMax loses the instructions discovered last
    /// (JitRegion.Take) until it fits; <paramref name="code"/>'s Addrs / Count / Waited follow, as before.
    /// </summary>
    private JitFn JitFit(JitCode code, JitRegion r)
    {
        if (BackendX64On && JitFitX64(code, r) is JitFn native) return native;
        IJitBackend be = BackendIl;
        for (;;)
        {
            JitBlockCode blk;
            try { be.Compile(this, r, out blk, out _, out _, out _); }   // (IlBackend never declines; an exception is JitBuild's to catch, as before: counted, passed on)
            catch (Exception) { Interlocked.Increment(ref BackendIlThrew); throw; }
            int n = r.Count, max = be.SizeMax;
            if (max == 0 || blk.Size <= max || n <= 8 || r.ExtraCost != null)
            {
                JitBackendStats.CountCompiled(JitBackendKind.Il, blk.Size);
                Interlocked.Add(ref BackendInstrsIl, n);
                return blk.Fn!;
            }
            int m = Math.Clamp((int)((long)n * max / blk.Size * 31 / 32), 8, n - 1);
            Interlocked.Increment(ref JitShrunk);
            var keep = new System.Collections.Generic.HashSet<uint>(r.Order.AsSpan(0, m).ToArray());
            var pas = r.Pas;
            var at = Enumerable.Range(0, n).Where(k => keep.Contains(pas[k])).ToArray();
            code.Waited ??= pas;
            r = r.Take(at);
            code.Addrs = r.Pas; code.Count = r.Count;
        }
    }

    /// <summary>X86_BACKEND=x64: the native backend's code for the region, or null after counting why not (the caller compiles it with IL).</summary>
    private JitFn? JitFitX64(JitCode code, JitRegion r)
    {
        var be = BackendX64()!;
        int n = r.Count;
        JitDecline why; int index = -1, detail = -1; string? note = null;
        JitBlockCode blk = default;
        if (!be.Available) why = JitDecline.Unavailable;
        else if (r.ExtraCost != null) { why = JitDecline.Shape; note = "X86_JITCACHE region (its code is persisted as IL)"; }
        else
        {
            bool ok;
            try { ok = be.Compile(this, r, out blk, out why, out index, out detail); }
            catch (Exception e) { ok = false; why = JitDecline.Error; note = e.GetType().Name + ": " + e.Message; X64Rt.Count("compile-threw"); }
            if (ok && be.SizeMax != 0 && blk.Size > be.SizeMax)
            {   // (the native limit is the arena's, 1 MB a region: never met by a 128-instruction region; no shrink loop until one is needed)
                _x64Dead.Enqueue(blk); ok = false; why = JitDecline.TooBig; detail = blk.Size;
            }
            if (ok)
            {
                JitBackendStats.CountCompiled(JitBackendKind.X64, blk.Size);
                Interlocked.Add(ref BackendInstrsX64, n);
                Interlocked.Add(ref BackendInstrsX64Native, blk.NativeInstrs); Interlocked.Add(ref BackendInstrsX64OutOfLine, blk.OutOfLineInstrs);
                code.Native = true;
                return new NativeBlock(be, in blk).Run;
            }
            if (why == JitDecline.None) why = JitDecline.Error;
        }
        if ((why == JitDecline.Form || why == JitDecline.Denied) && (uint)detail < 256) note = DkName(detail) + (note != null ? ", " + note : "");
        JitBackendStats.CountDecline(JitBackendKind.X64, why, JitFallback.Il, r.Start, index, detail, note);
        Interlocked.Add(ref BackendInstrsFellBack, n);
        return null;
    }

    /// <summary>X86_X64STUB=1: an emitter for every Kind that has none: leave at once with JIT_DECLINE (the interpreter runs the instruction).</summary>
    private static void X64StubRegister(X64Backend be)
    {
        int made = 0;
        for (int kind = 0; kind < 256; kind++)
        {
            try { be.Register(kind, c => { c.OutOfLine++; if (c.K == 0) Interlocked.Increment(ref X64StubBlocks); c.Exit(JIT_DECLINE); return true; }); made++; }
            catch (InvalidOperationException) { }   // (a real emitter has this Kind: keep it)
        }
        Console.Error.WriteLine($"x86 x64 backend: X86_X64STUB=1 (seam test): {made} of 256 instruction kinds get a native stub that declines to the interpreter; guest code is INTERPRETED through native block entries, this is not a native run");
    }

    private static string[]? _dkNames;
    /// <summary>A DEntry Kind's name (DK_ALUEG -> "ALUEG"), for the reports.</summary>
    private static string DkName(int kind)
    {
        var t = _dkNames;
        if (t == null)
        {
            t = new string[256];
            foreach (var f in typeof(I386).GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static))
                if (f.IsLiteral && f.Name.StartsWith("DK_", StringComparison.Ordinal) && f.FieldType == typeof(byte)) t[(byte)f.GetRawConstantValue()!] ??= f.Name[3..];
            _dkNames = t;
        }
        return t[kind & 255] ?? "k" + kind;
    }

    /// <summary>The backend counters of this process, as the lines a run's report needs: which backend was asked for, regions and guest
    /// instructions per backend, every decline by reason and by form, the fallbacks, and the native runtime's own line. Printed to
    /// stderr at process end when X86_BACKEND is set (or X86_BACKENDSTAT=1). The first line's wording is read by tools/x86bench (fleetab.py).</summary>
    public static string BackendSummary()
    {
        var sb = new System.Text.StringBuilder();
        long ilR = Interlocked.Read(ref JitBackendStats.Compiled[0]), x64R = Interlocked.Read(ref JitBackendStats.Compiled[1]);
        long ilI = Interlocked.Read(ref BackendInstrsIl), x64I = Interlocked.Read(ref BackendInstrsX64), fb = Interlocked.Read(ref BackendInstrsFellBack);
        sb.Append($"x86 backend: asked {BackendName}{(BackendBadEnv != 0 ? $" (X86_BACKEND=\"{BackendEnv}\" was not understood: bad-env 1)" : "")}");
        sb.Append($"; regions il {ilR} x64 {x64R}; guest instructions compiled il {ilI} x64 {x64I}");
        if (BackendX64On)
        {
            long all = ilR + x64R;
            sb.Append($"; x64 share of regions {(all == 0 ? 0 : 100.0 * x64R / all):F2}%, of compiled instructions {(ilI + x64I == 0 ? 0 : 100.0 * x64I / (ilI + x64I)):F2}%");
            sb.Append($"; FELL BACK to il: {Interlocked.Read(ref JitBackendStats.Fallbacks[(int)JitFallback.Il])} regions ({fb} instructions), to interp: {Interlocked.Read(ref JitBackendStats.Fallbacks[(int)JitFallback.Interp])}");
            sb.Append($"; native block runs {X64BlockRuns}, released {X64BlocksReleased}{(X64Stub ? $"; X86_X64STUB=1 seam test: {Interlocked.Read(ref X64StubBlocks)} stub blocks, guest code interpreted" : "")}");
        }
        if (BackendStubIgnored != 0) sb.Append("; X86_X64STUB=1 was IGNORED (needs X86_BACKEND=x64): stub-ignored 1");
        sb.AppendLine();
        if (BackendX64On)
        {
            // (own lines, after the first one: tools/x86bench reads that one and its wording is a contract)
            long nat = Interlocked.Read(ref BackendInstrsX64Native), ool = Interlocked.Read(ref BackendInstrsX64OutOfLine);
            sb.AppendLine($"x86 backend x64 instructions: {nat} native, {ool} out of line (their native code only leaves to the interpreter or a helper: {(x64I == 0 ? 0 : 100.0 * ool / x64I):F2}% of the x64 instructions); really native share of all compiled instructions {(ilI + x64I == 0 ? 0 : 100.0 * nat / (ilI + x64I)):F2}%{(nat + ool != x64I ? $" *** COUNT MISMATCH: native + out of line is not {x64I} ***" : "")}");
            if (BackendNoCompiler != 0) sb.AppendLine("x86 backend: *** NOT an x64 run *** X86_BACKEND=x64 was asked but the block compiler is off in this process: every instruction was interpreted (no-compiler 1)");
            else if (_x64 is X64Backend b0 && !b0.Available) sb.AppendLine($"x86 backend: *** NOT an x64 run *** the native x64 runtime is not available ({b0.WhyUnavailable}): every region ran on il or the interpreter");
            else if (x64R == 0) sb.AppendLine($"x86 backend: *** NOT an x64 run *** X86_BACKEND=x64 was asked but no region was compiled by x64 ({(ilR == 0 ? "no region was compiled at all: interpreter only" : $"all {ilR} regions fell back to il")})");
            else if (nat == 0) sb.AppendLine($"x86 backend: *** NOT an x64 run *** {x64R} regions have native entries but none of their instructions is native{(X64Stub ? " (X86_X64STUB=1 seam test)" : "")}: the interpreter ran the guest code");
        }
        long threw = Interlocked.Read(ref BackendIlThrew);
        if (threw != 0) sb.AppendLine($"x86 backend: *** {threw} region(s) could not be compiled by il (Emit threw) *** their code stays on the INTERPRETER (JitBuild marks the address failed){(BackendX64On ? "; under x64 they are inside the 'FELL BACK to il' count above although il did not compile them" : "")}");
        if (BackendX64On && JcOn)
            sb.AppendLine($"x86 backend: *** X86_JITCACHE *** {JcHitsReady + JcHitsCold} cache hits (ready {JcHitsReady}, cold {JcHitsCold}) were installed as stored IL blocks WITHOUT passing the seam: they are il regions that are in no count above");
        sb.AppendLine(JitBackendStats.Summary());
        if (BackendX64On)
        {
            var kinds = Enumerable.Range(0, 256).Select(k => (k, n: Interlocked.Read(ref JitBackendStats.DeclinedKind[k]))).Where(x => x.n > 0).OrderByDescending(x => x.n).ThenBy(x => x.k).ToArray();
            sb.AppendLine("x86 backend x64 declined forms (regions, by the first instruction kind the backend refused): " + (kinds.Length == 0 ? "none" : string.Join(" ", kinds.Select(x => $"{DkName(x.k)}(k{x.k})={x.n}"))));
            sb.Append(X64Rt.Summary());
        }
        else sb.Append("x86 x64 runtime: not asked for (X86_BACKEND=il)");
        return sb.ToString();
    }
}
