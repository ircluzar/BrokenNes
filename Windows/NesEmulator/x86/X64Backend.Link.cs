// x64 megasprint wave 3A, lane S4-link (2026-12-22): LINKING AND ENTRIES. Makes a block entry cheap and rare, on top of lane L6's
// table-driven chaining (X64Backend.Flow.cs, X86_X64CHAIN). Everything here is behind X86_X64LINK=<names> (default: nothing; with
// nothing set no line of this file runs and the emitted code is byte-identical). Hooks in other files are marked "// W3-S4-link"
// and listed in reports/S4-link.md.
//
// MEASURED FIRST (AMBER i5-6500T, Workshop --x86link bench, reports/S4-link.md section 2): one dispatcher entry + exit costs 41 to
// 64 ns; one native chain of lane L6 costs 4 to 6 ns; an interpreter step from a block costs 36 ns more than the IL's out-of-line
// call. So the lane's order is: fewer entries first, cheaper entries second, cheaper chains last.
//
// X86_X64LINK names (comma list; "all" = step,run,regen,exit,fall: the parts that won their timed A/B; "every" = all of them):
//   step   RESUME AFTER AN INTERPRETER STEP. Today a block that meets an instruction it cannot run natively leaves to Exec1 for
//          every such instruction (XC_STEP: the dispatcher runs the interpreter's Step1, returns; Exec1's loop looks the next
//          address up again and comes back through the whole dispatcher). With `step`, when the step ended normally and the next
//          instruction is the block's own next one, the dispatcher tests what Exec1's next iteration + JitTry + Run's prologue test
//          (same code size and paging mode, the fetch page still the block's page and the physical address still the next
//          instruction's, not near the CS limit, the block's bytes unchanged, its specialised segments and stack size still
//          holding, budget left) and re-enters the block at instruction k + 1 (its normal entry: Entry[k + 1], which is an
//          interpreter stub when a run may not start there). As the IL block does after its out-of-line call (JStill), stricter.
//   run    RE-DISPATCH INSIDE Run. A leave (XC_LEAVE / XC_LEAVE_IP) that lane L6's native chain did not take (an edge kind it
//          does not chain: fall-through out of a region, a folded CMP + Jcc; a target block with ANOTHER segment specialisation;
//          a counted miss) is looked up in lane L6's table from C#, with the same proof as the native chain (the published entry
//          of the current code-write generation, the fetch page or the TLB read tag of this CPL for another page, CS limit 4 GB,
//          budget left), plus the target's segment specialisation tested as Run's prologue tests it. A hit goes on in the target
//          block without returning to Exec1. Needs X86_X64CHAIN (the table); onto another page needs X86_X64CHAIN=2.
//          With `step`: also after an interpreter step whose next instruction is not the block's next one (a taken Jcc, a CALL).
//   regen  (with `run`) A table entry of an OLDER code-write generation is not a miss: the block's bytes are compared as JitTry
//          compares them (JitSame: the global generation, the page generations, then the bytes); when they are the same the entry
//          is published again at the generation of now and taken. Without it every store onto a code line anywhere (and every
//          outside write to RAM) sends each hot block through the whole dispatcher once more.
//   anyspec  (MEASURED: LOSES about 1%, not in "all".) CHAINS BETWEEN BLOCKS WITH DIFFERENT SEGMENT SPECIALISATIONS, natively. Lane L6's key holds the id of the block's
//          specialisation values, so a chain is found only when source and target were compiled with the very same set (a block
//          that uses DS and SS never chains to one that uses SS only: measured, most of the leaves that are left). Here the key
//          has no specialisation; instead the GENERATION an entry is valid at (and XGwGen, what native code compares it with) is
//          the code-write generation (low 40 bits) plus a number for the VALUES of the six segment registers as the dispatcher
//          tests them (raw: selector null or not, base, limit, flags; PE and VM) and the stack mask (LinkStamp). An entry is stamped only after its block's test
//          passed with those values (Run's prologue before FlowChainEnter; LinkFind), the test is a function of those values only,
//          and the segment registers do not change inside native code, so "same stamp" proves the target's prologue test would
//          pass. No native code changes: the same two compares. (Implies regen for the table lookups of `run`.)
//   fall   NATIVE CHAINS ON THE CORE'S OWN EDGES. Lane L6 chains the edges of its own handlers (JMP / Jcc / CALL / RET). The core's
//          Edge() - the fall-through at the end of a region, and every handler that still calls Branch / JumpTo - left to the
//          dispatcher (measured: most of the leaves `run` re-dispatches on the same page). Here Edge() uses lane L6's two
//          emitters as they are (FlowChainStatic on the page, FlowLeaveDynOrSites through the TLB tag for another page).
//   tag    (MEASURED: no gain, not in "all".) (with `run`) A leave to another page whose read tag is not set (code that is only ever fetched) sets it as lane L6's
//          FlowChainEnter does (JCross: only when the TLB holds the page and allows a read at this CPL), then looks again.
//   exit   A CHEAPER FlowChainExit. Lane L6's hook finds "the block this exit came from" through a weak GC handle on EVERY exit
//          once one chain was taken in the run (steps, helpers and leaves alike). Here the answer is remembered: the same table
//          entry in the same run is the same block, with no handle read, no array read and no write.
//
// WHY `step` AND `run` ARE EXACT. Exec1's loop is `for (; _steps > 0; _steps--) { r = Step1(true); if (r == OK) continue; ... }`:
// between two instructions it tests the budget and nothing else. Step1(true) runs a compiled block from the next address when
// the fetch page is cached for it (or, for another page, after Peek8 cached it), the address is not near the CS limit, and JitTry
// finds a valid block entry there whose prologue (Run) accepts the segments. Each of those tests is made here on the live CPU
// state before native code is entered again; when one fails the dispatcher returns to Exec1 as before (counted by reason, never
// silent). What is skipped is the front-end's bookkeeping (visit counters, the sequential-skip flag, statistics), never guest state.
// For `step`'s fall-through the block entered is the SAME block one instruction further: the front-end may have no entry of its
// own there (Exec1 would then interpret that instruction, with the same result by the back end's contract).
//
// PLANTED MUTANTS (tests only): X86_X64LINKMUT=<name> removes ONE test: step-code (the block's bytes after the step), step-page
// (the fetch page / physical address), step-mode (paging mode), step-spec (segments after the step), step-bud (budget),
// run-gen (the code-write generation), run-tag (the TLB tag for another page), run-spec (the target's segments), run-bud (budget),
// run-key (the paging bit of the key), run-regen (regen without the byte compare), exit-stale (exit: the remembered block is used
// for another table entry too). Each must be caught by --x86link test or --x86armfuzz (reports/S4-link.md).
//
// Tool: Workshop --x86link (Workshop/X86/X86LinkCli.cs): `bench` (ns per dispatcher entry / chain / step / helper on tiny guest
// loops) and `test` (directed unlinking tests: code writes, page remaps, CR0 / CR3, segment changes).

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    /// <summary>Lane S4-link's counters for the tools (process-wide, as the backend's): [0] dispatcher entries, [1] leaves, [2] interpreter
    /// steps from blocks, [3] helper calls, [4] chains on static edges, [5] chains on computed targets (4, 5: with X86_X64COUNT),
    /// [6] block entries published, [7] steps resumed in the block, [8] leaves / steps re-dispatched inside Run.</summary>
    public static long[] LinkStats() => X64Backend.LinkStatsNow();

    /// <summary>Lane S4-link, for --x86link bench: ns of one round trip through the entry stub and the exit stub with a block that
    /// leaves at once (EnterFast, and Enter with the GC transition), measured over <paramref name="n"/> entries.</summary>
    public static string LinkStubBench(int n)
    {
        var be = BackendX64();
        return be == null ? "the x64 back end is not available" : be.LinkStubBenchRun(n);
    }

    /// <summary>Lane S4-link: this CPU's link state (X64Backend.LinkCpu), made at the first use.</summary>
    private object? _linkCpu;
    /// <summary>Lane S4-link, `exit`: this CPU's own run number (one per Run call; the process-wide RunEntries is shared by every CPU and is not
    /// incremented under a lock, so two CPUs on two threads could have given a later run an earlier run's number: review REV-S4 2.3).</summary>
    private long _linkRun;

    private sealed unsafe partial class X64Backend
    {
        internal static long[] LinkStatsNow() { long nat = 0; if (CountOn) for (int k = 0; k < 512; k++) nat += NativeDone[k]; return new[] { RunEntries, RunLeaves, RunSteps, RunHelpers, FlowCnt[6], FlowCnt[7], FlowChainPublished, LinkN[LnStepFall], LinkN[LnRunSame] + LinkN[LnRunCross] + LinkN[LnStepRun], nat, LinkN[LnStepPage], LinkN[LnRunTagSet], LinkN[LnAnyNew], LinkN[LnStepRun], LinkCfg.Step && LinkCfg.Run ? 1 : 0 /* W3 fix pass: [13] steps re-dispatched to another block, [14] X86_X64LINK has step and run */, HardFullRegions /* PEFIX: [15] regions that did not fit in the code arena (compiled by il instead) */ }; }

        internal string LinkStubBenchRun(int n)
        {
            var rt = _rt; if (rt == null) return "no native runtime";
            var a = new X64Asm(); a.MovRI(4, X64Map.ExitCode, 1); a.JmpTo(rt.ExitStub);
            nint at = rt.Install(a, out string? err); if (at == 0) return "install failed: " + err;
            byte* h = (byte*)NativeMemory.AllocZeroed(HotState.Size);
            X64ExitRec rec = default; long sum = 0;
            for (int i = 0; i < 200000; i++) { sum += rt.EnterFast(h, at, &rec); sum += rt.Enter(h, at, &rec); }
            double best = double.MaxValue, bestGc = double.MaxValue;
            for (int r = 0; r < 5; r++)
            {
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                for (int i = 0; i < n; i++) sum += rt.EnterFast(h, at, &rec);
                long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                for (int i = 0; i < n; i++) sum += rt.Enter(h, at, &rec);
                long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
                best = Math.Min(best, (t1 - t0) * 1e9 / System.Diagnostics.Stopwatch.Frequency / n); bestGc = Math.Min(bestGc, (t2 - t1) * 1e9 / System.Diagnostics.Stopwatch.Frequency / n);
            }
            NativeMemory.Free(h); rt.Free(at, a.Length);
            return $"stub round trip (entry stub + a block that leaves at once + exit stub): EnterFast {best:F2} ns, Enter (GC transition) {bestGc:F2} ns ({n} entries, best of 5; check {sum})";
        }

        /// <summary>The switches (a class of its own: read at first use, after X64Backend's own static fields, FlowChain among them).</summary>
        internal static class LinkCfg
        {
            internal static readonly string Env = Environment.GetEnvironmentVariable("X86_X64LINK") ?? "";
            /// <summary>`all` = the parts that won their timed A/B (step, run, regen, exit, fall); `every` = all of them (tests);
            /// tag and anyspec did not win and must be named.</summary>
            private static bool Has(string n) { string l = "," + Env + ","; return Env.Length > 0 && (l.Contains(",every,") || l.Contains(",all,") && n is not ("tag" or "anyspec") || l.Contains("," + n + ",")); }
            private static bool NeedChain(string n)
            {
                if (!Has(n)) return false;
                if (FlowChain != 0) return true;
                Console.Error.WriteLine($"x86 x64 backend: X86_X64LINK={n} REFUSED: it needs lane Flow's table (X86_X64CHAIN=1 or 2); `{n}` stays OFF in this process");
                return false;
            }
            internal static readonly string Mut = Environment.GetEnvironmentVariable("X86_X64LINKMUT") ?? "";
            /// <summary>The planted mutants as constants (a string compare per test would cost more than the test).</summary>
            internal static readonly bool MRunBud = Mut == "run-bud", MRunGen = Mut == "run-gen", MRunKey = Mut == "run-key", MRunSpec = Mut == "run-spec", MRunTag = Mut == "run-tag", MStepBud = Mut == "step-bud", MStepCode = Mut == "step-code", MStepMode = Mut == "step-mode", MStepPage = Mut == "step-page", MStepSpec = Mut == "step-spec";
            internal static readonly bool MRunRegen = Mut == "run-regen", MExitStale = Mut == "exit-stale";
            /// <summary>Planted DEFECTS that are not test removals (from review REV-S4, which found lines no lane tool protected): after a step
            /// XTlbR / XGwGen / the stack mask / the chain table under a CS limit / the budget are left as they were, the table lookup
            /// does not set the current block, `exit` ignores the run number.</summary>
            internal static readonly bool MStepTlbr = Mut == "step-tlbr", MStepGwGen = Mut == "step-gwgen", MStepSpm = Mut == "step-spm", MStepXChain = Mut == "step-xchain", MStepCnt = Mut == "step-cnt", MRunJitCur = Mut == "run-jitcur", MExitRun = Mut == "exit-run";
            internal static readonly string[] MutNames = { "run-bud", "run-gen", "run-key", "run-spec", "run-tag", "run-regen", "run-jitcur", "step-bud", "step-code", "step-mode", "step-page", "step-spec", "step-tlbr", "step-gwgen", "step-spm", "step-xchain", "step-cnt", "exit-stale", "exit-run", "fall-page", "any-stale", "any-val", "part-flags", "part-keep" };   // (part-*: X86_X64SEGPART, lane P200)
            internal static readonly bool Step = Has("step");
            internal static readonly bool Run = NeedChain("run");
            internal static readonly bool Tag = Run && Has("tag");
            internal static readonly bool Fall = NeedChain("fall");
            internal static readonly bool MFallPage = Mut == "fall-page";
            internal static readonly bool AnySpec = NeedChain("anyspec");
            internal static readonly bool Regen = Run && (Has("regen") || AnySpec);
            internal static readonly bool MAnyStale = Mut == "any-stale", MAnyVal = Mut == "any-val";
            internal static readonly bool Exit = NeedChain("exit");
            internal static readonly bool Any = Say();
            private static bool Say()
            {
                if (Env.Length == 0 && Mut.Length == 0) return false;
                Console.Error.WriteLine($"x86 x64 backend: X86_X64LINK=\"{Env}\": lane S4-link: step {(Step ? "ON" : "off")}, run {(Run ? "ON" : "off")}, regen {(Regen ? "ON" : "off")}, anyspec {(AnySpec ? "ON" : "off")}, fall {(Fall ? "ON" : "off")}, tag {(Tag ? "ON" : "off")}, exit {(Exit ? "ON" : "off")} (X86_X64CHAIN={FlowChain})");
                if (Mut.Length > 0 && Array.IndexOf(MutNames, Mut) < 0) Console.Error.WriteLine($"x86 x64 backend: X86_X64LINKMUT=\"{Mut}\" is NOT a planted mutant of lane S4-link (known: {string.Join(" ", MutNames)}): NOTHING is changed in this process");
                else if (Mut.Length > 0) Console.Error.WriteLine($"x86 x64 backend: X86_X64LINKMUT=\"{Mut}\": lane S4-link's test \"{Mut}\" is REMOVED ON PURPOSE in this process (a planted mutant)");
                AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Console.Error.WriteLine(LinkSummary()); } catch (Exception) { } };
                return true;
            }
        }

        // ---- counters (plain longs: the dispatcher runs on the CPU's thread; read at process end)
        internal const int LnStepFall = 0, LnStepRun = 1, LnStepBud = 2, LnStepMode = 3, LnStepPage = 4, LnStepCode = 5, LnStepSpec = 6, LnStepElse = 7,
            LnRunSame = 8, LnRunCross = 9, LnRunBud = 10, LnRunOff = 11, LnRunNoCross = 12, LnRunTag = 13, LnRunNoEntry = 14, LnRunGen = 15, LnRunSpec = 16, LnRunTop = 17, LnSpecFull = 18, LnRunRegen = 19, LnExitFast = 20, LnExitSlow = 21, LnRunDiffSpec = 22, LnAnyCalc = 23, LnAnyNew = 24, LnAnyWrap = 25, LnAnyOver = 26, LnRunTagSet = 27, LnNoCold = 28, LnNoIl = 29, LnNoNative = 30, LnCount = 31;
        internal static readonly long[] LinkN = new long[LnCount];

        internal static string LinkSummary()
        {
            var n = LinkN;
            return $"x86 x64 link (X86_X64LINK={LinkCfg.Env}): interpreter steps resumed in the same block {n[LnStepFall]}, re-dispatched to another block {n[LnStepRun]}; steps that returned to Exec1: budget {n[LnStepBud]}, code size or paging mode changed {n[LnStepMode]}, fetch page or address {n[LnStepPage]}, block bytes changed {n[LnStepCode]}, segments {n[LnStepSpec]}, next instruction elsewhere and no link {n[LnStepElse]}"
                + $"; leaves re-dispatched inside Run: same fetch page {n[LnRunSame]}, another page {n[LnRunCross]}; leaves that returned to Exec1: budget {n[LnRunBud]}, chaining off in the run (CS limit) {n[LnRunOff]}, another page without level 2 or paging {n[LnRunNoCross]}, TLB tag {n[LnRunTag]}, no block entry published {n[LnRunNoEntry]}, entry of an older code-write generation {n[LnRunGen]}, target's segments {n[LnRunSpec]}, Ip in the last 16 bytes of the address space {n[LnRunTop]}; full segment tests {n[LnSpecFull]}; entries of an older generation found unchanged and published again {n[LnRunRegen]}; re-dispatched leaves whose target has other segment values than the block left (X86_X64COUNT=1 only) {n[LnRunDiffSpec]}; anyspec: segment value sets computed {n[LnAnyCalc]}, new numbers given {n[LnAnyNew]}, number space wrapped (every entry made stale) {n[LnAnyWrap]}, stamps with the code-write generation over 40 bits (never matched: chaining lost) {n[LnAnyOver]}; 'no block entry published' by what the front-end has at the target (X86_X64COUNT=1 only): no compiled block {n[LnNoCold]}, a block of the il back end {n[LnNoIl]}, a native block that is not in its table slot {n[LnNoNative]}; read tags set for a leave to another page {n[LnRunTagSet]}; exits from a chained block: remembered {n[LnExitFast]}, looked up {n[LnExitSlow]}";
        }

        /// <summary>A CPU's link state: lane Flow's table object (cached: its weak handle is slow to read), and the set of segment
        /// specialisations (lane Flow's ids, under 63) found to hold for the segment registers as they are now.</summary>
        private sealed class LinkCpu
        {
            public FlowCpu? Fc;
            /// <summary>Ids whose values were tested (JSSameLive for every specialised segment) while SegGen / the PE and VM bits /
            /// SpMask were these: the IL prologue's memo key (JSegLoad) plus SpMask.</summary>
            public ulong OkMask; public uint SegGen = 0xffffffffu, Mode = 0xffffffffu, Spm;
            /// <summary>X86_X64SEGPART (S200 row 2 step A0): the four inputs of each segment register (selector, base, limit, flags) at the
            /// last memo reset or partial reset, and per segment the ids that were remembered and whose specialisation uses it.</summary>
            public uint[]? PartIn; public readonly ulong[] PartIds = new ulong[6];
            public SegSpec? LastSpec; public int LastId;
            /// <summary>`exit`: the table entry the last exit of run number CurRun (the CPU's own _linkRun) came from, and its block.</summary>
            public nint CurP; public uint CurIpd; public long CurRun; public BlockInfo? CurBi;
            /// <summary>`anyspec`: the number (already shifted by 40) of the segment values of now, what it was computed from
            /// (SegGen, PE / VM, the stack mask), and a direct-mapped cache of value sets (26 values each) with their numbers.</summary>
            public ulong SegId; public uint SkGen = 0xffffffffu, SkMode = 0xffffffffu, SkSpm;
            public uint[]? SkTab, SkMru; public ulong[]? SkIds, SkMruId; public ulong SkNext = 1, Uniq; public int SkMruAt;
        }

        internal const int LinkSkN = 1024, LinkSkW = 26, LinkSkM = 4, LinkGenBits = 40;

        /// <summary>What a chain-table entry is valid at, and what native code compares it with (XGwGen): the code-write generation;
        /// with `anyspec` plus the number of the segment registers' values (see the file header). Lane Flow's three writers of
        /// XGwGen / an entry's generation call this.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ulong LinkStamp(I386 cpu)
        {
            if (!LinkCfg.AnySpec) return cpu._gwGen;
            var lc = LinkOf(cpu);
            uint mode = ((cpu._h.Flags >> 16) & 2) | (cpu.Cr0 & 1);
            if ((lc.SkGen != cpu.SegGen || lc.SkMode != mode || lc.SkSpm != cpu._spm) && !(LinkCfg.MAnyStale && lc.SegId != 0)) LinkSegId(cpu, lc, mode);
            ulong g = cpu._gwGen;
            if (g >> LinkGenBits != 0) { LinkN[LnAnyOver]++; return 1UL << 63 | lc.Uniq++; }   // (a stamp no entry holds: counted; no chain is taken on it)
            return g | lc.SegId;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void LinkSegId(I386 cpu, LinkCpu lc, uint mode)
        {
            // The RAW values every segment test reads (JSegOk / JSegSpan / JSegLo / the base: selector null or not, base, limit, flags;
            // PE and VM; the stack mask): equal raw values = equal tests. (The first version computed the tested values themselves:
            // about 100 ns a call, 3,700 calls a frame in StarCraft: it lost 4% - see the lane report.)
            LinkN[LnAnyCalc]++;
            uint* t = stackalloc uint[LinkSkW];
            uint[] sel = cpu.SegSel, bas = cpu.SegBase, lim = cpu.SegLimit, flg = cpu.SegFlags;
            for (int s = 0; s < 6; s++)
            {
                t[4 * s] = (sel[s] & ~3u) != 0 ? 1u : 0u; t[4 * s + 1] = LinkCfg.MAnyVal ? 0 : bas[s]; t[4 * s + 2] = lim[s]; t[4 * s + 3] = flg[s];
            }
            t[24] = cpu._spm; t[25] = mode;
            var cur = new ReadOnlySpan<uint>(t, LinkSkW);
            var mru = lc.SkMru ??= new uint[LinkSkM * LinkSkW]; var mid = lc.SkMruId ??= new ulong[LinkSkM];
            for (int i = 0; i < LinkSkM; i++)
                if (mid[i] != 0 && cur.SequenceEqual(mru.AsSpan(i * LinkSkW, LinkSkW))) { lc.SegId = mid[i]; lc.SkGen = cpu.SegGen; lc.SkMode = mode; lc.SkSpm = cpu._spm; return; }
            uint hsh = 0;
            for (int i = 0; i < LinkSkW; i++) hsh += t[i] * (uint)(2 * i + 1) * 0x9E3779B1u;   // (independent products: a slot number only, the values are compared)
            var tab = lc.SkTab ??= new uint[LinkSkN * LinkSkW]; var ids = lc.SkIds ??= new ulong[LinkSkN];
            int slot = (int)((hsh ^ hsh >> 15) & (LinkSkN - 1));
            if (!(ids[slot] != 0 && cur.SequenceEqual(tab.AsSpan(slot * LinkSkW, LinkSkW))))
            {
                if (lc.SkNext >> (63 - LinkGenBits) != 0)
                {   // the numbers ran out: every entry of the table becomes stale (its block stays: an exit may still name it), the
                    // caches are emptied and the numbers start again. No stamp of before can match one of after.
                    var fc = lc.Fc ?? LinkFc(lc, (byte*)cpu._hAddr);
                    if (fc != null && fc.Tab != null) for (int i = 0; i < FlowTabN; i++) *(ulong*)(fc.Tab + i * 32 + 8) = ulong.MaxValue;
                    Array.Clear(ids); Array.Clear(mid); lc.SkNext = 1; LinkN[LnAnyWrap]++;
                }
                cur.CopyTo(tab.AsSpan(slot * LinkSkW, LinkSkW));
                ids[slot] = lc.SkNext++ << LinkGenBits; LinkN[LnAnyNew]++;
            }
            int m = lc.SkMruAt = (lc.SkMruAt + 1) & (LinkSkM - 1);
            cur.CopyTo(mru.AsSpan(m * LinkSkW, LinkSkW)); mid[m] = ids[slot];
            lc.SegId = ids[slot]; lc.SkGen = cpu.SegGen; lc.SkMode = mode; lc.SkSpm = cpu._spm;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static LinkCpu LinkOf(I386 cpu) => cpu._linkCpu is LinkCpu lc ? lc : LinkNew(cpu);
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static LinkCpu LinkNew(I386 cpu) { var lc = new LinkCpu(); cpu._linkCpu = lc; return lc; }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static FlowCpu? LinkFc(LinkCpu lc, byte* h)
        {
            nint o = *(nint*)(h + XChainObj);
            return lc.Fc = o != 0 ? GCHandle.FromIntPtr(o).Target as FlowCpu : null;
        }

        /// <summary>Does segment specialisation <paramref name="sp"/> (lane Flow's id <paramref name="id"/>) hold on the CPU now? Run's
        /// prologue test, remembered per id while the segment registers stay as they are.</summary>
        private static bool LinkSpecOk(I386 cpu, LinkCpu lc, SegSpec? sp, int id)
        {
            if (sp == null) return true;
            uint mode = ((cpu._h.Flags >> 16) & 2) | (cpu.Cr0 & 1);
            if (lc.SegGen != cpu.SegGen || lc.Mode != mode || lc.Spm != cpu.SpMask)
            {
                if (SegPart != 0) LinkSpecPart(cpu, lc, mode);   // S200 row 2 step A0: only the ids that use a changed segment are forgotten
                else { lc.SegGen = cpu.SegGen; lc.Mode = mode; lc.Spm = cpu.SpMask; lc.OkMask = 0; }
            }
            if (cpu._spm != sp.Spm) return false;
            if ((uint)id < 63 && (lc.OkMask >> id & 1) != 0)
            {
                if (SegPart != 2) return true;
                SegPartLinkChecks++;
                for (int s = 0; s < 6; s++)
                    if ((sp.Mask >> s & 1) != 0 && !cpu.JSSameLive(s, sp.Base[s], sp.Span[s], sp.Lo[s]))
                    { if (SegPartLinkBad++ < 8) Console.Error.WriteLine($"*** x86 x64 segpart CHECK: LinkSpecOk remembered 'holds' for specialisation {id}, but segment {s} differs (SegGen {cpu.SegGen}): the full test's answer is taken ***"); lc.OkMask &= ~(1UL << id); return false; }
                return true;
            }
            LinkN[LnSpecFull]++;
            for (int s = 0; s < 6; s++)
                if ((sp.Mask >> s & 1) != 0 && !cpu.JSSameLive(s, sp.Base[s], sp.Span[s], sp.Lo[s])) return false;
            if ((uint)id < 63)
            {
                lc.OkMask |= 1UL << id;
                if (SegPart != 0) for (int s = 0; s < 6; s++) if ((sp.Mask >> s & 1) != 0) lc.PartIds[s] |= 1UL << id;
            }
            return true;
        }

        /// <summary>X86_X64SEGPART: LinkSpecOk's memo key moved. PE / VM / the stack mask as they were and a copy of the segment
        /// inputs at hand: forget the ids that use a segment register whose selector, base, limit or flags changed (JSSameLive for
        /// segment s reads nothing else besides PE and VM). Otherwise the whole memo, as before.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void LinkSpecPart(I386 cpu, LinkCpu lc, uint mode)
        {
            uint[] sel = cpu.SegSel, bas = cpu.SegBase, lim = cpu.SegLimit, fl = cpu.SegFlags;
            bool part = lc.PartIn != null && lc.Mode == mode && lc.Spm == cpu.SpMask;
            uint[] q = lc.PartIn ??= new uint[24];
            ulong drop = 0;
            for (int s = 0; s < 6; s++)
            {
                if (q[4 * s] == sel[s] && q[4 * s + 1] == bas[s] && q[4 * s + 2] == lim[s] && (q[4 * s + 3] == fl[s] || LinkCfg.Mut == "part-flags")) continue;
                q[4 * s] = sel[s]; q[4 * s + 1] = bas[s]; q[4 * s + 2] = lim[s]; q[4 * s + 3] = fl[s];
                if (LinkCfg.Mut != "part-keep") drop |= lc.PartIds[s];
            }
            if (part) { ulong kept = lc.OkMask & ~drop; SegPartLinkParts++; SegPartLinkKept += System.Numerics.BitOperations.PopCount(kept); lc.OkMask = kept; }
            else lc.OkMask = 0;
            lc.SegGen = cpu.SegGen; lc.Mode = mode; lc.Spm = cpu.SpMask;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int LinkSpecId(LinkCpu lc, SegSpec? sp)
        {
            if (sp == null) return 0;
            if (ReferenceEquals(lc.LastSpec, sp)) return lc.LastId;
            lc.LastSpec = sp; return lc.LastId = FlowSpecId(sp);
        }

        /// <summary>
        /// The table half of `run`: the block entry lane Flow's table holds for the instruction at Ip <paramref name="nextIp"/>, as the
        /// native chain finds it, with the target's segments tested. On a hit: the block, XIpD, the CPU's current block and fetch
        /// page are the target's and <paramref name="at"/> is its native entry.
        /// </summary>
        private static bool LinkFind(I386 cpu, byte* h, LinkCpu lc, FlowCpu fc, ref BlockInfo? bi, ref uint ipd, uint nextIp, ref nint at, bool afterStep)
        {
            if (nextIp > 0xfffffff0u) { LinkN[LnRunTop]++; return false; }                // (Exec1's LimNear: never a block from there)
            uint la = cpu.SegBase[SEG_CS] + nextIp, pa; bool cross = false, pg = (cpu.Cr0 & CR0_PG) != 0;
            if (DosCfg.Lim && DosLimFind(cpu, nextIp, la)) return false;   // W3B-B1-dos: X86_X64DOS=lim (the target's page runs past the CS limit)
            if (((ulong)la ^ cpu._ifLaddr) < 4096 - 16) pa = cpu._ifXaddr ^ la;           // the fetch page is cached for it: Step1's fast path
            else if (JitEdge && ((ulong)la ^ cpu._ifLaddr) < 4096 && EdgeMut != 5)
            {   // COV-PEFIX hook (X86_JITEDGE=1): the last 16 bytes of the CACHED fetch page: Peek8 reads there without asking the TLB, so the block is the one of that page, whatever the TLB says by now
                if (!cpu.EdgeLinkOk(nextIp, la)) { LinkN[LnRunNoEntry]++; return false; }
                pa = cpu._ifXaddr ^ la;
            }
            else
            {   // another page: lane Flow's level 2 (FlowCross): the read tag of this CPL holds the target's linear page
                if (!FlowCross || !pg) { LinkN[LnRunNoCross]++; return false; }
                uint lp = la >> 12; int ix = TlbIdx(lp);
                if ((cpu._tlbTag + (cpu.Cpl == 3 ? 2 * TlbSize : 0))[ix] != lp && !LinkCfg.MRunTag)
                {
                    if (!LinkCfg.Tag || !cpu.JCross(la)) { LinkN[LnRunTag]++; return false; }
                    LinkN[LnRunTagSet]++;
                }
                pa = cpu._tlbXaddr[ix] ^ la; cross = true;
            }
            int idx = FlowHash(pa);
            byte* e = fc.Tab + idx * 32;
            ulong key = *(ulong*)e;
            if ((uint)key != pa || *(nint*)(e + 16) == 0 || ((key >> 32 & 1) != 0) != pg && !LinkCfg.MRunKey)
            {
                LinkN[LnRunNoEntry]++;
                if (CountOn)
                {   // (diagnosis only: what Exec1's JitTry will find there)
                    int ji = JitIndex(pa); ref var en = ref cpu._je[ji];
                    var jc0 = en.Used && en.Start == pa ? cpu._jcd[ji] : null;
                    LinkN[jc0 == null ? LnNoCold : jc0.Native ? LnNoNative : LnNoIl]++;
                }
                return false;
            }
            var b2 = fc.Infos[idx];
            if (b2 == null) { LinkN[LnRunNoEntry]++; return false; }
            ulong stamp = LinkStamp(cpu);
            bool fresh = *(ulong*)(e + 8) == stamp;
            if (GateCfg.Check && !afterStep) BackendX64()!.GateChkCompare(cpu, e, b2, fresh);   // GATE200 (X86_X64GATE=check: the native stub's answer for this entry against the test below)
            if (!fresh && !LinkCfg.MRunGen)
            {   // an older code-write generation (anyspec: or other segment values). regen: what JitTry tests before it runs a block
                // (not marked as failing its prologue, its bytes still the ones it was compiled from); then, after the segment test
                // below, the entry is valid at the stamp of now
                var jc = fc.Codes[idx];
                if (!LinkCfg.Regen || jc == null || jc.SpecFail || !LinkCfg.MRunRegen && !cpu.JitSame(jc)) { LinkN[LnRunGen]++; return false; }
            }
            int id2 = LinkCfg.AnySpec ? -1 : (int)(key >> 33);
            // (anyspec + the same stamp: the block's segment test passed with these very values when the entry was stamped)
            if (!(fresh && LinkCfg.AnySpec) && !LinkCfg.MRunSpec && !LinkSpecOk(cpu, lc, b2.Spec, id2 < 0 ? id2 = LinkSpecId(lc, b2.Spec) : id2)) { LinkN[afterStep ? LnStepSpec : LnRunSpec]++; return false; }
            if (!fresh && !LinkCfg.MRunGen) { *(ulong*)(e + 8) = stamp; LinkN[LnRunRegen]++; }
            if (CountOn && !afterStep && bi != null && !ReferenceEquals(bi.Spec, b2.Spec) && LinkSpecId(lc, bi.Spec) != LinkSpecId(lc, b2.Spec)) LinkN[LnRunDiffSpec]++;
            bi = b2; if (!LinkCfg.MRunJitCur) cpu._jitCur = fc.Codes[idx];
            ipd = nextIp - *(uint*)(e + 24); *(uint*)(h + XIpD) = ipd;
            *(nint*)(h + XBlk) = (nint)e; fc.LastP = (nint)e;                             // (lane Flow's FlowChainExit: "the block the last exit came from")
            if (AbaMut != 4) fc.LastIpd = lc.CurIpd = ipd;                                  // (PEFIX2: and at which linear address, see AbaFix)
            lc.CurP = (nint)e; lc.CurRun = cpu._linkRun; lc.CurBi = b2;                      // (`exit`: the same answer, remembered)
            if (cross) { cpu._ifLaddr = la & ~4095ul; cpu._ifXaddr = pa ^ la; if (AccLimX) cpu._ifLim = false; }   // (as FlowChainExitSlow: what Peek8 does on a TLB hit)
            cpu._seqArm = false;                                                           // (as JitTry before it runs a block)
            at = *(nint*)(e + 16);
            LinkN[afterStep ? LnStepRun : cross ? LnRunCross : LnRunSame]++;
            return true;
        }

        /// <summary>DISPATCHER HOOK (Run, right after every Enter returns, X86_X64LINK=exit; in place of lane Flow's FlowChainExit, same
        /// result): the block the exit came from. XBlk = the table entry of the last chain taken in this run (0: none). Table
        /// entries are rewritten only by FlowChainEnter, at the start of a run, so inside one run (the CPU's _linkRun) the same entry is
        /// the same block and the CPU's current block and fetch page were set when it was first seen.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static BlockInfo LinkExit(I386 cpu, byte* h, BlockInfo bi, ref uint ipd)
        {
            nint p = *(nint*)(h + XBlk);
            if (p == 0) return bi;
            ipd = *(uint*)(h + XIpD);
            var lc = LinkOf(cpu);
            if ((p == lc.CurP && (!AbaFix || ipd == lc.CurIpd || AbaMut == 1) || LinkCfg.MExitStale && lc.CurBi != null) && (lc.CurRun == cpu._linkRun || LinkCfg.MExitRun && lc.CurBi != null)) { LinkN[LnExitFast]++; return lc.CurBi!; }
            return LinkExitSlow(cpu, h, p, lc, ipd);
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static BlockInfo LinkExitSlow(I386 cpu, byte* h, nint p, LinkCpu lc, uint ipd)
        {
            var fc = (lc.Fc ?? LinkFc(lc, h))!;
            int idx = (int)(((byte*)p - fc.Tab) >> 5);
            cpu._jitCur = fc.Codes[idx];
            FlowChainedExits++; LinkN[LnExitSlow]++;
            if (FlowChain >= 2 && (p != fc.LastP || AbaFix && ipd != fc.LastIpd && AbaMut != 2 /* PEFIX2, see AbaFix */))
            {   // (lane Flow's FlowChainExitSlow, unchanged: the fetch page becomes the page of the last chained entry)
                fc.LastP = p; if (AbaMut != 5) fc.LastIpd = ipd;
                byte* e = (byte*)p;
                uint la = cpu.SegBase[SEG_CS] + ipd + *(uint*)(e + 24), pa = (uint)*(ulong*)e;
                ulong lpage = la & ~4095ul;
                if (cpu._ifLaddr != lpage || AbaFix && cpu._ifXaddr != (pa ^ la) && AbaMut != 3 /* PEFIX, see AbaFix */) { cpu._ifLaddr = lpage; cpu._ifXaddr = pa ^ la; if (AccLimX) cpu._ifLim = false; FlowCrossExits++; }
            }
            lc.CurP = p; if (AbaMut != 5) lc.CurIpd = ipd; lc.CurRun = cpu._linkRun;
            return lc.CurBi = fc.Infos[idx]!;
        }

        /// <summary>DISPATCHER HOOK (Run, XC_LEAVE / XC_LEAVE_IP, X86_X64LINK=run): the block left with NextIp = <paramref name="nextIp"/>
        /// and the clock and budget in the X-record as Exec1 would get them. True: go on natively at <paramref name="at"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool LinkLeave(I386 cpu, byte* h, ref BlockInfo? bi, ref uint ipd, uint nextIp, ref nint at)
        {
            if (GateCfg.Check) GateChkTake();   // GATE200 (X86_X64GATE=check: the answer the native stub noted for this leave, if any)
            if (*(int*)(h + XSteps) <= 0 && !LinkCfg.MRunBud) { LinkN[LnRunBud]++; return false; }   // (Exec1's loop ends)
            if (*(nint*)(h + XChain) == 0) { LinkN[LnRunOff]++; return false; }                              // (the run's CS limit is under 4 GB, or no table yet)
            var lc = LinkOf(cpu);
            var fc = lc.Fc ?? LinkFc(lc, h);
            return fc != null && LinkFind(cpu, h, lc, fc, ref bi, ref ipd, nextIp, ref at, false);
        }

        /// <summary>DISPATCHER HOOK (Run, XC_STEP, after JInterp returned OK; X86_X64LINK=step): the interpreter ran instruction
        /// <paramref name="k"/> of the block. True: go on natively at <paramref name="at"/> (see the file header).</summary>
        internal static bool LinkAfterStep(I386 cpu, byte* h, ref BlockInfo? bi0, int k, ref uint ipd, ref nint at)
        {
            var bi = bi0!;
            int st = cpu._steps - 1;                                                       // (as the IL after its out-of-line call: JSteps - 1)
            if (st <= 0 && !LinkCfg.MStepBud) { LinkN[LnStepBud]++; return false; }
            if ((cpu.Code16 || ((cpu.Cr0 & CR0_PG) != 0) != bi.R.Pg) && !LinkCfg.MStepMode) { LinkN[LnStepMode]++; return false; }
            uint next = cpu.NextIp, la = cpu.SegBase[SEG_CS] + next;
            var lc = LinkOf(cpu);
            bool go = false;
            if (next == ipd + bi.NextRel[k] && k + 1 < bi.Entry.Length && bi.IpRel[k + 1] == bi.NextRel[k])
            {   // the block's own next instruction: Step1's fast fetch path must reach exactly its physical address
                bool page = ((ulong)la ^ cpu._ifLaddr) < 4096 - 16 && !cpu.LimNear(next) && !cpu.LimPage(next, la) && (cpu._ifXaddr ^ la) == bi.R.Pas[k + 1];
                if (!page && !LinkCfg.MStepPage) { LinkN[LnStepPage]++; return false; }
                if (!LinkCfg.MStepCode && !(cpu._jitCur!.GwGen == cpu._gwGen && GwGenOn) && !cpu.JCodeSame()) { LinkN[LnStepCode]++; return false; }   // (JitSame's first test, inline)
                cpu._c16 = false; if (!LinkCfg.MStepSpm) cpu._spm = cpu.SpMask;           // (as Step1 at its start, and JStill)
                if (!LinkCfg.MStepSpec && !LinkSpecOk(cpu, lc, bi.Spec, LinkSpecId(lc, bi.Spec))) { LinkN[LnStepSpec]++; return false; }
                at = bi.Native + bi.Entry[k + 1];
                cpu._seqArm = false;
                LinkN[LnStepFall]++;
                go = true;
            }
            else if (LinkCfg.Run && (cpu.SegLimit[SEG_CS] == 0xffffffffu || LinkCfg.MStepXChain || DosCfg.Lim /* W3B-B1-dos: LinkFind tests the target's page */))
            {   // elsewhere: lane Flow's table (the fetch page and the code-write generation are tested there, on the live state)
                var fc = lc.Fc ?? LinkFc(lc, h);
                if (fc == null) { LinkN[LnStepElse]++; return false; }
                cpu._c16 = false; if (!LinkCfg.MStepSpm) cpu._spm = cpu.SpMask;
                if (!LinkFind(cpu, h, lc, fc, ref bi0, ref ipd, next, ref at, true)) { LinkN[LnStepElse]++; return false; }
                go = true;
            }
            if (!go) { LinkN[LnStepElse]++; return false; }
            // the X-record for the re-entry, as Run writes it before an entry / after a helper
            *(long*)(h + XCycle) = cpu.Cycle; *(int*)(h + XSteps) = LinkCfg.MStepCnt ? st + 1 : st;
            if (!LinkCfg.MStepTlbr) *(nint*)(h + XTlbR) = (nint)(cpu._tlbTag + (cpu.Cpl == 3 ? 2 * TlbSize : 0));
            if (FlowChain != 0)
            {   // lane Flow's run state: the generation of now; chains only under a 4 GB CS limit (the step may have changed CS)
                if (!LinkCfg.MStepGwGen) *(ulong*)(h + XGwGen) = LinkStamp(cpu);
                var fc = lc.Fc ?? LinkFc(lc, h);
                // W3B-B1-dos fix pass (review finding 1): a run that began with skip's early out did not pass FlowChainEnter's
                // "fc.LastP = 0". The run's rule is: no chain taken yet in this run (XBlk == 0) <=> LastP == 0. Restore it here, the one
                // place besides FlowChainEnter that turns chaining on, so that the last chained entry of an EARLIER run never counts as
                // this run's (FlowChainExitSlow / LinkExitSlow would then leave the fetch page where it was). Counted when it cleared one.
                if (DosCfg.SkipFast && fc != null && *(nint*)(h + XBlk) == 0 && fc.LastP != 0 && !DosCfg.MSkipLastP) { fc.LastP = 0; DosN[DnSkipOn]++; }
                *(nint*)(h + XChain) = fc != null && (cpu.SegLimit[SEG_CS] == 0xffffffffu || LinkCfg.MStepXChain || DosLimOk(cpu, next) /* W3B-B1-dos */) ? (nint)fc.Tab : 0;
            }
            return true;
        }

        internal sealed partial class Ctx
        {
            /// <summary>EMITTER HOOK (the core's Edge, before its Commit; X86_X64LINK=fall): an edge that would leave to the dispatcher
            /// chains instead, with lane Flow's emitters. False: not an edge for a chain (the core emits it as before).</summary>
            internal bool LinkEdge(uint target, bool fall)
            {
                if (FlowChain == 0 || Denied("flow-chain")) return false;
                if (InRegion(target, out int j) && (fall && j == K + 1 || Join[j])) return false;      // (stays inside the region)
                if (!LinkCfg.MFallPage)
                {
                    if (FlowCrossable(target)) { bool ended = Ended; LoadIp(T0, RelOf(target)); FlowLeaveDynOrSites(T0, null, 9, false, 6); Ended = ended; return true; }
                    if ((target >> 12) != (Pa >> 12)) return false;                                 // (another page without level 2 / paging: out)
                }
                Commit(); FlowChainStatic(target);
                return true;
            }
        }
    }
}
