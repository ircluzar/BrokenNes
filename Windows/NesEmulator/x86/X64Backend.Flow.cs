// x64 megasprint: lane FLOW's file (stub and worked examples by lane core, 2026-12-21; the forms by lane L6, 2026-12-22).
// THE CONTRACT is at the top of X64Backend.Core.cs: read it first (6: control flow). Reference: Step1's Jcc / JMP / CALL / RET / LOOP
// cases, Ret / CallNear / Grp5 / IncDec in I386.Exec.cs; the IL cases DK_JCC / DK_JMP / DK_CALL / DK_RET / DK_GRP5 and its Continue.
//
// HANDLER SIGNATURE:  private static bool EmitXxx(Ctx c)   registered in RegisterFlow with Register(DK_XXX, EmitXxx).
//
// THIS LANE'S KINDS AND WHAT IS NATIVE (everything else is a counted interpreter site: c.Interp):
//   DK_JCC  (18)  Jcc rel8 / rel32 (core's example), and Op >= 0xE0: LOOPNE / LOOPE / LOOP / JCXZ / JECXZ (count register by the ADDRESS
//                 size: CX with a 67 prefix, else ECX). Not native: an operand-size prefix (66) on any of them. LOOPE / LOOPNE are
//                 native since the fix pass (proven by the directed templates of Workshop/X86/X86ArmFuzzCli.Flow.cs, mutant loopz);
//                 X86_X64LOOPZ=0 or X86_X64DENY=flow-loopz sends them back to the interpreter (counted).
//   DK_JMP  (19)  JMP rel8 / rel32 (core's example). Not native: with a 66 prefix.
//   DK_CALL (20)  CALL rel32 on a 32-bit stack whose SS is specialised: the push (guards first, lane Mem's MemAt), then the edge. The
//                 target is a join of the region (MarkJoinsFlow): a CALL whose target is one of the region's instructions on the same
//                 page goes on natively (in-region chaining; X86_X64DENY=flow-call-in: always leaves).
//   DK_RET  (21)  RET / RET imm16, 32-bit operand, 32-bit stack: the pop, the interpreter's CS-limit test as a guard (a return address
//                 past the limit: the interpreter runs the instruction and raises its #GP), ESP, then: back to a return site of this
//                 region (the superblock's RetTo list, same page only; X86_X64DENY=flow-ret-in: never) or leave with the popped Ip.
//   DK_GRP5 (27)  FF /2 CALL Ev, /4 JMP Ev, /6 PUSH Ev (32-bit operand; register or memory), FE / FF /0 /1 INC / DEC Eb / Ev (8 / 16 / 32
//                 bits, register or memory; CF kept through c.LoadCF). Indirect targets always leave (no native chaining yet).
// Names for X86_X64DENY: flow-call, flow-call-in, flow-ret, flow-ret-in, flow-callev, flow-jmpev, flow-pushev, flow-incdec, flow-loop,
// flow-loopz, flow-chain, flow-chain-dyn, flow-chain-cross.
//
// PLANTED MUTANTS (tests only; default off, read once): X86_X64FLOWMUT=<name> makes ONE form wrong on purpose, to show that
// --x86armfuzz --arm interp,x64 catches it: call (pushes the return Ip + 1), ret (ESP 4 too far), retlim (no CS-limit guard: caught
// only with X86_ARMFUZZ_FLOW=1 X86_ARMFUZZ_FLOWLIM=1, a RET past a CS limit of 1FFFFF), retin (a return to an in-region site skips the
// budget test), callev (pushes the target instead of the return Ip), jmpev (target + 1), pushev (ESP not moved), incdec (CF not kept:
// cleared), loop (the count is not decremented when it becomes 0), loopz (LOOPE / LOOPNE ignore ZF: caught with X86_ARMFUZZ_FLOW=1),
// jcxz (inverted); chaining: chainip, chaingen, chainbud, chainkey, chaintag (no TLB tag test on a chain to another page: caught
// with X86_ARMFUZZ_FLOW=1 X86_ARMFUZZ_FLOWFAR=1, a linear page remapped between two versions of a function); xclash (not a wrong
// form: makes the X-record overlap check of FlowXCheck see a foreign field on XChain, to show that chaining is then refused).
// THE DIRECTED TEMPLATES (lane Flow's tests): Workshop/X86/X86ArmFuzzCli.Flow.cs; they change what a seed means only when
// X86_ARMFUZZ_FLOW is set.
//
// RUN-TIME COUNTS (X86_X64COUNT=1; printed at process end as `x86 x64 flow:`): CALLs that went on inside the region / left, RETs that
// went back to a region site / left with a computed Ip, CALL Ev / JMP Ev exits.
//
// NOT HERE YET (see reports/L6.md, REQUESTS): the dispatcher hooks of native chaining are the core's to add (reports/L6/core_chain.patch),
// 16-bit operand forms, 16-bit stacks.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    private sealed unsafe partial class X64Backend
    {
        /// <summary>X86_X64FLOWMUT: a planted error in one form of this lane (tests only; see the file header).</summary>
        private static readonly string? FlowMut = Environment.GetEnvironmentVariable("X86_X64FLOWMUT") is string fm && fm.Length > 0 ? FlowMutSay(fm) : null;
        private static string FlowMutSay(string m) { Console.Error.WriteLine($"x86 x64 backend: X86_X64FLOWMUT=\"{m}\": lane Flow's form \"{m}\" is WRONG ON PURPOSE in this process (a planted mutant)"); return m; }

        /// <summary>X86_X64COUNT: [0] CALL rel went on in the region, [1] CALL rel not in the region, [2] RET back to a region site, [3] RET
        /// not to a site, [4] CALL Ev, [5] JMP Ev, [6] chains taken on static edges, [7] on computed targets (native memory: the blocks increment it).</summary>
        internal static readonly long* FlowCnt = FlowCntInit();
        private static long* FlowCntInit()
        {
            long* p = (long*)NativeMemory.AllocZeroed(16 * sizeof(long));
            if (Environment.GetEnvironmentVariable("X86_X64COUNT") == "1") AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                Console.Error.WriteLine($"x86 x64 flow: CALL rel in-region {p[0]} not in-region {p[1]}; RET to a region site {p[2]} left {p[3]}; CALL Ev left {p[4]}; JMP Ev left {p[5]}; static edges to another page not chained {p[9]}; chains taken: static edges {p[6]}, computed targets {p[7]}; lookups for another page (limit and TLB tag passed) {p[8]} (X86_X64CHAIN={FlowChain}; block entries published {FlowChainPublished}, dispatcher exits from a chained block {FlowChainedExits}, of them on another fetch page {FlowCrossExits}, native runs with chaining off for a CS limit under 4 GB {FlowChainLimitRuns}, dispatcher entries with no block entry published (the CPU's current block is not the entered one) {FlowChainNoPublish}{(FlowChainRefused != 0 ? "; CHAINING WAS ASKED FOR AND REFUSED: X-record overlap" : "")}; chain lookups that missed: no block entry at the target {p[10]}, a block entry there of another segment specialisation {p[13]}, entry of an older code-write generation {p[11]}, the target page's TLB tag (another page) {p[12]}); 'CALL rel not in-region' includes its chained ones");
            return p;
        }

        /// <summary>Keeps a CPU's SegLimit array pinned for as long as the CPU lives: RET's guard reads SegLimit[CS] from native code.</summary>
        private sealed class FlowPin { public GCHandle H; ~FlowPin() { if (H.IsAllocated) H.Free(); } }
        private static readonly ConditionalWeakTable<I386, FlowPin> _flowPins = new();
        /// <summary>The address of cpu.SegLimit[SEG_CS] (the array object is fixed for the CPU's life; a block only ever runs on the CPU it was compiled for).</summary>
        private static nint FlowCsLimitAt(I386 cpu) => _flowPins.GetValue(cpu, c => new FlowPin { H = GCHandle.Alloc(c.SegLimit, GCHandleType.Pinned) }).H.AddrOfPinnedObject() + 4 * SEG_CS;
        private static readonly ConditionalWeakTable<I386, FlowPin> _flowBasePins = new();
        /// <summary>The address of cpu.SegBase[SEG_CS] (level-2 chaining: the target's linear address).</summary>
        private static nint FlowCsBaseAt(I386 cpu) => _flowBasePins.GetValue(cpu, c => new FlowPin { H = GCHandle.Alloc(c.SegBase, GCHandleType.Pinned) }).H.AddrOfPinnedObject() + 4 * SEG_CS;

        // ============================================================================================ native chaining (X86_X64CHAIN)
        // X86_X64CHAIN=1 (default off; needs the three dispatcher hook lines of reports/L6/core_chain.patch in X64Backend.Core.cs's Run:
        // without them the chain code is emitted but never taken, because XChain (a byte range no other lane writes: FlowXCheck) stays 0). A block-to-block edge no longer returns to
        // C#: it looks the target up in a per-CPU table of block entries and jumps there. No code is patched and nothing is unlinked:
        //   THE TABLE (native, per CPU, FlowTabN entries of 32 bytes, direct-mapped by the target's physical address):
        //     +0  key    u64  physical address | paging << 32 | segment-specialisation id << 33
        //     +8  gen    u64  the CPU's code-write generation (_gwGen) when the dispatcher last entered this block here
        //     +16 native ptr  the native address of that entry (what the dispatcher jumps to)
        //     +24 iprel  u32  the entry's IpRel (the new XIpD = the target's Ip - this)
        //   The dispatcher writes an entry every time it enters a block (FlowChainEnter): at that moment Exec1's JitTry has just found
        //   the block's bytes unchanged (JitSame), so the block is valid at generation _gwGen.
        //   WHY A HIT IS EXACT. _gwGen moves on at every store onto a code line and at every outside write to RAM; both happen only
        //   in C#. Native code never stores onto a marked code line (lane Mem's write guard restarts in the interpreter), so while a
        //   native run lasts, XGwGen (the generation at the dispatcher's entry, refreshed after every helper) is the current one and
        //   an entry with gen == XGwGen is a block JitSame would accept. The same key means the same physical address, the same paging
        //   mode and a segment specialisation with the very same values as the block the dispatcher entered and checked. The target
        //   is on the page being fetched from (static edges: checked at compile time; computed targets: at run time), so Exec1's
        //   next Step1 would take the fast fetch path and JitTry would run a block from that address: the same instructions with the
        //   same state. The budget is tested first, as Exec1's loop does. What is skipped is only bookkeeping of the front-end
        //   (visit counters, statistics), never guest state.
        //   The table keeps its blocks alive (two managed arrays beside it), so an entry can never point at released code.
        //   AFTER A CHAIN the dispatcher must know which block an exit came from: the chain stores the entry's address in XBlk, and
        //   FlowChainExit gives Run that block's BlockInfo, the new XIpD, and sets the CPU's current block (_jitCur) for helpers.
        // A RULE FOR EVERY LANE: a native store onto a marked code line is forbidden while chaining exists (today's MemAt obeys it).
        // X-RECORD BYTES OF THIS LANE: 224..255 (XGwGen, XBlk, XChainObj, XChain; 8 bytes each). XChain was 152 until the fix pass: that
        // is lane Mem's XSeg (review REV-L6, issue 1). FlowXCheck (below) tests at start that no other X-record field of the build
        // lies on these bytes, and refuses chaining (loud, counted) when one does.
        internal const int XGwGen = 224, XBlk = 232, XChainObj = 240, XChain = 248;
        /// <summary>X86_X64CHAIN: 0 off (default), 1 chaining to targets on the page being fetched from, 2 also onto another page (see FlowCross).</summary>
        internal static readonly int FlowChain = Environment.GetEnvironmentVariable("X86_X64CHAIN") is string fch && int.TryParse(fch, out int fchn) && fchn is 1 or 2 && FlowXCheck(fchn) ? FlowChainSay(fchn) : 0;
        /// <summary>1 when X86_X64CHAIN was asked for and refused because another field of the X-record overlaps this lane's bytes (printed with the flow counts).</summary>
        internal static int FlowChainRefused;
        /// <summary>
        /// The X-record is shared by every lane's file, and a lane cannot see the others' offsets at compile time before the join.
        /// At start: every `const int X...` of the backend class whose value is an X-record offset (120..255), other than this lane's
        /// four, must lie outside 224..255, and this lane's must lie past the core's spill slots. Else chaining is refused: an
        /// overlap would hand another lane's pointer to the chain code. (X86_X64FLOWMUT=xclash plants a foreign field at XChain.)
        /// </summary>
        private static bool FlowXCheck(int level)
        {
            var mine = new[] { nameof(XGwGen), nameof(XBlk), nameof(XChainObj), nameof(XChain) };
            var bad = new List<string>();
            var seen = new List<(string name, int at)>();
            foreach (var f in typeof(X64Backend).GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
                if (f.IsLiteral && f.FieldType == typeof(int) && f.Name.Length > 1 && f.Name[0] == 'X' && char.IsUpper(f.Name[1]) && !f.Name.StartsWith("XC_") && Array.IndexOf(mine, f.Name) < 0)
                    seen.Add((f.Name, (int)f.GetRawConstantValue()!));
            if (Environment.GetEnvironmentVariable("X86_X64FLOWMUT") == "xclash") seen.Add(("XClashPlanted", XChain));
            foreach (var (name, at) in seen)
            {
                if (at < 120 || at > 255) continue;                                             // (not an offset of the X-record)
                int len = name == nameof(XSpill) ? 64 : 8;
                if (at + len > XGwGen) bad.Add($"{name} = {at} (bytes {at}..{at + len - 1})");
            }
            if (XGwGen < XSpill + 64 || XChain + 8 > 256 || XBlk != XGwGen + 8 || XChainObj != XBlk + 8 || XChain != XChainObj + 8) bad.Add("lane Flow's own layout");
            if (bad.Count == 0) return true;
            FlowChainRefused = 1;
            Console.Error.WriteLine($"x86 x64 backend: X86_X64CHAIN={level} REFUSED (native chaining stays OFF in this process): lane Flow's X-record bytes {XGwGen}..{XChain + 7} are also used by {string.Join(", ", bad)}");
            return false;
        }
        /// <summary>
        /// Level 2: a chain onto ANOTHER page does natively what Exec1's next fetch (Peek8) does on a TLB hit, and nothing when that
        /// is not certain: the CS limit is 4 GB (FlowChainEnter: so the fetch is allowed, the page may be cached under every
        /// X86_ACCFIX setting, and the page's limit flag is false), the read tag of this CPL holds the target's linear
        /// page (lane Mem's tag test: a translation that allows a read here, plain RAM, no side effect), and a block entry is
        /// published for the physical address the TLB gives (so it is an address Exec1 once ran a block from: 16+ bytes inside a RAM
        /// page). The fetch page (_ifLaddr / _ifXaddr / _ifLim) is not in the pinned block: FlowChainExit sets it from the last
        /// chained entry before the dispatcher does anything else, so C# never sees the old page. As the IL superblocks' Cross.
        /// Needs paging, the plain TLB index (no X86_TLBHASH) and the default page-miss entry (no X86_NOPAGEMISSJIT).
        /// </summary>
        internal static bool FlowCross => FlowChain >= 2 && !TlbHash && !NoPageMissJit && MemNativeOk;
        private static int FlowChainSay(int n) { Console.Error.WriteLine($"x86 x64 backend: X86_X64CHAIN={n}: native block-to-block chaining ON (lane Flow; needs the dispatcher hooks, else no chain is ever taken)"); return n; }
        internal const int FlowTabBits = 14, FlowTabN = 1 << FlowTabBits, FlowHashShift = 14;
        internal static int FlowHash(uint pa) => (int)((pa ^ (pa >> FlowHashShift)) & (FlowTabN - 1));
        internal static ulong FlowKey(uint pa, bool pg, int specId) => pa | (pg ? 1UL << 32 : 0) | (LinkCfg.AnySpec ? 0 : (ulong)specId << 33);   // W3-S4-link (X86_X64LINK=anyspec: no specialisation in the key; LinkStamp carries it)

        private static readonly Dictionary<string, int> _flowSpecIds = new();
        private static readonly ConditionalWeakTable<SegSpec, object> _flowSpecOf = new();
        /// <summary>A number for a segment specialisation's VALUES (0 = none): equal numbers = the dispatcher's prologue test of one is the test of the other.</summary>
        internal static int FlowSpecId(SegSpec? s)
        {
            if (s == null || s.Mask == 0) return 0;
            if (_flowSpecOf.TryGetValue(s, out object? o)) return (int)o;
            string k = $"{s.Mask}:{s.Spm}:{string.Join(",", s.Base)}:{string.Join(",", s.Span)}:{string.Join(",", s.Lo)}";
            int id;
            lock (_flowSpecIds) { if (!_flowSpecIds.TryGetValue(k, out id)) { id = _flowSpecIds.Count + 1; _flowSpecIds[k] = id; } }
            return (int)_flowSpecOf.GetValue(s, _ => id);
        }

        /// <summary>A CPU's chain table. Lives as long as the CPU (ConditionalWeakTable); the X-record holds a weak handle to it.</summary>
        private sealed class FlowCpu
        {
            public byte* Tab; public GCHandle Self; public nint LastP; public uint LastIpd;
            public readonly BlockInfo?[] Infos = new BlockInfo?[FlowTabN];
            public readonly JitCode?[] Codes = new JitCode?[FlowTabN];
            ~FlowCpu() { if (Tab != null) { NativeMemory.Free(Tab); Tab = null; } if (Self.IsAllocated) Self.Free(); }
        }
        private static readonly ConditionalWeakTable<I386, FlowCpu> _flowCpus = new();
        /// <summary>Dispatcher statistics: block entries published, runs that ended in a block reached by a chain, of them on another fetch page than the run began on.</summary>
        internal static long FlowChainPublished, FlowChainedExits, FlowCrossExits, FlowChainLimitRuns, FlowChainNoPublish;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static FlowCpu FlowCpuNew(I386 cpu, byte* h)
        {
            var fc = _flowCpus.GetValue(cpu, _ => new FlowCpu());
            if (fc.Tab == null) { fc.Tab = (byte*)NativeMemory.AllocZeroed((nuint)FlowTabN * 32); fc.Self = GCHandle.Alloc(fc, GCHandleType.Weak); }
            *(nint*)(h + XChainObj) = GCHandle.ToIntPtr(fc.Self);
            *(nint*)(h + XChain) = (nint)fc.Tab;
            return fc;
        }

        /// <summary>DISPATCHER HOOK 1 (Run, after the X-record is written, before the first Enter): publish this block entry in the
        /// CPU's chain table as valid at the current code-write generation, and start the run's chain state.</summary>
        internal void FlowChainEnter(I386 cpu, BlockInfo bi, int entry, byte* h, nint at)
        {
            // W3B-B1-dos (X86_X64DOS=skip without lim): under a CS limit this run takes no chain and publishes nothing: three stores, then out
            if (DosCfg.SkipFast && cpu.SegLimit[SEG_CS] != 0xffffffffu) { *(nint*)(h + XChain) = 0; *(nint*)(h + XBlk) = 0; FlowChainLimitRuns++; DosN[DnSkip]++; return; }
            nint o = *(nint*)(h + XChainObj);
            FlowCpu fc = o != 0 && GCHandle.FromIntPtr(o).Target is FlowCpu f ? f : FlowCpuNew(cpu, h);
            ulong gen = LinkStamp(cpu);   // W3-S4-link (= cpu._gwGen unless X86_X64LINK=anyspec)
            *(ulong*)(h + XGwGen) = gen; *(nint*)(h + XBlk) = 0; fc.LastP = 0;
            // chains only while the CS limit is 4 GB: then no fetch at any Ip can fault on the limit, which is the one test of Exec1's
            // fetch a chain to the fetched page would skip. (CS does not change inside a native run.) Else XChain = 0: counted.
            if (cpu.SegLimit[SEG_CS] == 0xffffffffu || DosLimOk(cpu, cpu.Ip) /* W3B-B1-dos: X86_X64DOS=lim */) *(nint*)(h + XChain) = (nint)fc.Tab; else { *(nint*)(h + XChain) = 0; FlowChainLimitRuns++; if (DosCfg.Skip) { DosN[DnSkip]++; return; } /* W3B-B1-dos: X86_X64DOS=skip */ }
            var code = cpu._jitCur;
            if (code == null || code.Start != bi.R.Start) { FlowChainNoPublish++; return; }   // (not entered through the front-end's lookup: nothing to publish; a lost chain, never an interpreter fallback: counted)
            uint pa = bi.R.Pas[entry];
            int idx = FlowHash(pa);
            byte* e = fc.Tab + idx * 32;
            if (!ReferenceEquals(fc.Infos[idx], bi) || *(nint*)(e + 16) != at)
            {
                *(ulong*)(e + 8) = ulong.MaxValue;                   // (not valid while it is rewritten; only this thread reads it)
                *(ulong*)e = FlowKey(pa, bi.R.Pg, FlowSpecId(bi.R.Spec)); *(nint*)(e + 16) = at; *(uint*)(e + 24) = bi.IpRel[entry];
                fc.Infos[idx] = bi; FlowChainPublished++;
                if (GateCfg.On) GateEnsure(bi.R.Spec, FlowSpecId(bi.R.Spec));   // GATE200 (X86_X64GATE: the gate of this block's specialisation exists before a chain can find the entry)
            }
            fc.Codes[idx] = code;
            *(ulong*)(e + 8) = gen;
            // level 2: a chain onto this block's page tests the read tag of its linear page. Code that is only ever fetched has none:
            // set it when the TLB entry allows a read at this CPL (what a data read of the page would do; the IL superblocks' JCross)
            if (FlowChain >= 2 && bi.R.Pg) cpu.JCross(cpu.SegBase[SEG_CS] + cpu.Ip);
        }

        /// <summary>DISPATCHER HOOK 2 (Run, right after every Enter returns): the block the exit came from. Unchanged when no chain
        /// was taken; else the chained block's BlockInfo, its XIpD, and the CPU's current block.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal BlockInfo FlowChainExit(I386 cpu, byte* h, BlockInfo bi, ref uint ipd)
        {
            nint p = *(nint*)(h + XBlk);
            return p == 0 ? bi : FlowChainExitSlow(cpu, h, p, ref ipd);
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static BlockInfo FlowChainExitSlow(I386 cpu, byte* h, nint p, ref uint ipd)
        {
            var fc = (FlowCpu)GCHandle.FromIntPtr(*(nint*)(h + XChainObj)).Target!;
            int idx = (int)(((byte*)p - fc.Tab) >> 5);
            ipd = *(uint*)(h + XIpD);
            cpu._jitCur = fc.Codes[idx];
            FlowChainedExits++;
            if (FlowChain >= 2 && (p != fc.LastP || AbaFix && ipd != fc.LastIpd && AbaMut != 2 /* PEFIX2, see AbaFix */))
            {   // the fetch page becomes the page of the last chained entry: a translation the TLB held when the chain was taken (and
                // no C# ran since: a helper's exit comes through here first, and LastP keeps it from being set again after the helper)
                fc.LastP = p; if (AbaMut != 5) fc.LastIpd = ipd;
                byte* e = (byte*)p;
                uint la = cpu.SegBase[SEG_CS] + ipd + *(uint*)(e + 24), pa = (uint)*(ulong*)e;
                ulong lpage = la & ~4095ul;
                if (cpu._ifLaddr != lpage || AbaFix && cpu._ifXaddr != (pa ^ la) && AbaMut != 3 /* PEFIX, see AbaFix */) { cpu._ifLaddr = lpage; cpu._ifXaddr = pa ^ la; if (AccLimX) cpu._ifLim = false; FlowCrossExits++; }
            }
            return fc.Infos[idx]!;
        }

        /// <summary>DISPATCHER HOOK 3 (Run, before it re-enters native code after a helper): the helper ran C#, which may have written
        /// code lines: chains go on only against the generation of now.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void FlowChainResume(I386 cpu, byte* h) { *(ulong*)(h + XGwGen) = LinkStamp(cpu) /* W3-S4-link */; if (cpu.SegLimit[SEG_CS] != 0xffffffffu && !DosLimKeep(cpu) /* W3B-B1-dos */) *(nint*)(h + XChain) = 0; }

        /// <summary>LOOPE / LOOPNE native (default since the fix pass: the directed templates reach the form and catch the mutant loopz).
        /// X86_X64LOOPZ=0: the interpreter's, counted Declined (as before the fix pass).</summary>
        internal static readonly bool FlowLoopZ = Environment.GetEnvironmentVariable("X86_X64LOOPZ") != "0";

        partial void RegisterFlow()
        {
            Register(DK_JCC, EmitJcc);
            Register(DK_JMP, EmitJmp);
            Register(DK_CALL, EmitCall);
            Register(DK_RET, EmitRet);
            Register(DK_GRP5, EmitGrp5);
        }

        /// <summary>More in-region targets: the target of every CALL rel32, and the return sites the front-end found for a RET (superblocks).</summary>
        partial void MarkJoinsFlow(Ctx c)
        {
            var r = c.R;
            for (int k = 0; k < r.Count; k++)
            {
                var e = r.Ins[k];
                if (e.Kind == DK_CALL && !e.O16) c.MarkJoin(r.Pas[k] + e.Len + e.Imm);
                if (e.Kind == DK_RET && r.Sup != null && k < r.Sup.RetTo.Length && r.Sup.RetTo[k] != null) foreach (int j in r.Sup.RetTo[k]) if ((uint)j < (uint)c.N) c.Join[j] = true;
            }
        }

        internal sealed partial class Ctx
        {
            /// <summary>Is the stack one a native push / pop can use: SS specialised (MemAt) and a 32-bit stack pointer (SpMask FFFFFFFF, checked by the dispatcher before every entry)?</summary>
            internal bool FlowStack32 => (Spec != null ? Spec.Spm == 0xffffffffu : LiveSegOn) && MemCan(SEG_SS);   // W3-S3: a region without a specialisation has a live stack segment with X86_X64LIVESEG (MemStack tests the stack size at run time)

            /// <summary>X86_X64COUNT: count event i. CLOBBERS the scratch register (T2 by default) and the host flags.</summary>
            internal void FlowCount(int i, X64R via = T2) { if (CountOn) { A.MovRI64(via, (long)(FlowCnt + i)); A.IncM(8, new X64M(via)); } }

            /// <summary>An unconditional edge to physical address targetPa that never stays in the region (as c.JumpTo with the target outside); ends the instruction.</summary>
            internal void FlowLeaveTo(uint targetPa) { Commit(); LeaveCode(targetPa + D[K]); Ended = true; }

            /// <summary>Will c.JumpTo(targetPa) stay inside the region? (the core's own test)</summary>
            internal bool FlowInRegion(uint targetPa) => InRegion(targetPa, out int j) && Join[j];

            /// <summary>X86_X64COUNT only: a key miss. key = the wanted key, T1 = the entry. Counts [13] when the entry is a block at this very
            /// address (and paging mode) of ANOTHER segment specialisation, else [10]. Clobbers key, T2 and the host flags.</summary>
            private void FlowKeyMiss(X64R key)
            {
                int other = A.NewLabel(), done = A.NewLabel();
                A.AluRM(X64Alu.Xor, 8, key, new X64M(T1)); A.ShiftRI(X64Sh.Shl, 8, key, 31);   // (bits 0..32 of the two keys: the address and the paging bit)
                A.Jcc(X64Cc.NE, other, true);
                FlowCount(13); A.Jmp(done);
                A.Bind(other); FlowCount(10);
                A.Bind(done);
            }

            /// <summary>The chain's common tail: T1 = the table entry, which matched. newIpd in T2 is stored, the entry noted, and control goes to the block.</summary>
            private void FlowChainGo(int counter)
            {
                A.MovMR(4, St(XIpD), T2);
                A.MovMR(8, St(XBlk), T1);
                FlowCount(counter);
                A.JmpM(new X64M(T1, 16));
            }

            /// <summary>
            /// After Commit() (host flags: LE = the budget is used up), an edge to physical address targetPa, which is on this
            /// instruction's page and not an in-region join: chain to a block that starts there (X86_X64CHAIN) or leave to Exec1.
            /// </summary>
            private void FlowChainStatic(uint targetPa)
            {
                bool gate = GateCfg.On;   // GATE200
                int leave = A.NewLabel(), kmiss = CountOn || gate ? A.NewLabel() : leave, gmiss = CountOn ? A.NewLabel() : leave, go = A.NewLabel();
                if (FlowMut != "chainbud") A.Jcc(X64Cc.LE, leave);
                A.MovRM(8, T1, St(XChain)); A.TestRR(8, T1, T1); A.Jcc(X64Cc.E, leave);                  // (0: the dispatcher has no hooks)
                A.Lea(8, T1, new X64M(T1, FlowHash(targetPa) * 32));
                A.MovRI64(T2, unchecked((long)FlowKey(targetPa, R.Pg, FlowSpecId(R.Spec)))); A.AluMR(X64Alu.Cmp, 8, new X64M(T1), T2); A.Jcc(X64Cc.NE, kmiss);
                A.MovRM(8, T2, St(XGwGen)); A.AluMR(X64Alu.Cmp, 8, new X64M(T1, 8), T2); if (FlowMut != "chaingen") A.Jcc(X64Cc.NE, gmiss);
                A.Bind(go);
                A.MovRM(4, T2, St(XIpD)); A.AluRI(X64Alu.Add, 4, T2, unchecked((int)(targetPa + D[K]) + (FlowMut == "chainip" ? 1 : 0))); A.AluRM(X64Alu.Sub, 4, T2, new X64M(T1, 24));   // the target's Ip - its IpRel
                FlowChainGo(6);
                if (gate) { A.Bind(kmiss); GateMiss(T2, go); if (CountOn) { A.Jmp(leave); A.Bind(gmiss); FlowCount(11); } }   // GATE200 (X86_X64GATE: a block there of another specialisation that holds: chain)
                else if (CountOn) { A.Bind(kmiss); FlowKeyMiss(T2); A.Jmp(leave); A.Bind(gmiss); FlowCount(11); }
                A.Bind(leave);
                LeaveCode(targetPa + D[K]);
            }

            private bool FlowChainable(uint targetPa) => FlowChain != 0 && (targetPa >> 12) == (Pa >> 12) && !(InRegion(targetPa, out int j) && Join[j]) && !Denied("flow-chain");
            /// <summary>A static edge whose target is on another page (its physical address is not known: only its Ip is).</summary>
            private bool FlowCrossable(uint targetPa) => FlowCross && !R.C16 /* W3-S6: a 16-bit region's edges go through the core's Edge, which masks the target Ip */ && R.Pg && Cpu != null && (targetPa >> 12) != (Pa >> 12) && !Denied("flow-chain") && !Denied("flow-chain-cross");

            /// <summary>c.JumpTo with chaining: an unconditional edge; ends the instruction.</summary>
            internal void FlowJumpTo(uint targetPa)
            {
                if (FlowCrossable(targetPa)) { LoadIp(T0, RelOf(targetPa)); FlowLeaveDynOrSites(T0, null, 9, false, 6); return; }
                if (!FlowChainable(targetPa)) { JumpTo(targetPa); return; }
                Commit(); FlowChainStatic(targetPa); Ended = true;
            }
            /// <summary>c.Branch with chaining: a conditional edge.</summary>
            internal void FlowBranch(X64Cc taken, uint targetPa)
            {
                bool cross = FlowCrossable(targetPa);
                if (!cross && !FlowChainable(targetPa)) { Branch(taken, targetPa); return; }
                int nt = A.NewLabel();
                A.Jcc((X64Cc)((int)taken ^ 1), nt);
                if (cross) { LoadIp(T0, RelOf(targetPa)); FlowLeaveDynOrSites(T0, null, 9, false, 6); Ended = false; }
                else { Commit(); FlowChainStatic(targetPa); }
                A.Bind(nt);
            }

            /// <summary>
            /// After a RET / JMP Ev / CALL Ev: the instruction is complete, the next Ip is in <paramref name="nextIp"/> (T0). When it
            /// is the Ip of one of <paramref name="sites"/> (instructions of this region on this page with the same Ip offset, marked
            /// as joins) and the budget allows, go on there natively; else, with X86_X64CHAIN, when it is on this page and a block
            /// starts there, chain to it; else leave with NextIp = that value. Ends the instruction.
            /// </summary>
            internal void FlowLeaveDynOrSites(X64R nextIp, List<int>? sites, int leftCounter, bool mutNoBudget = false, int chainCounter = 7)
            {
                if (nextIp != T0) throw new ArgumentException("x64: FlowLeaveDynOrSites' register is T0");
                bool chain = FlowChain != 0 && !Denied("flow-chain-dyn");
                if ((sites == null || sites.Count == 0) && !chain) { FlowCount(leftCounter); LeaveDyn(nextIp); return; }
                Commit();                                                                       // (host flags: LE = the budget is used up)
                bool gate = chain && GateCfg.On;   // GATE200
                int dyn = A.NewLabel(), kmiss = CountOn || gate ? A.NewLabel() : dyn, gmiss = CountOn ? A.NewLabel() : dyn, tmiss = CountOn ? A.NewLabel() : dyn, go = A.NewLabel();
                int lmiss = CountOn && DosCfg.Lim ? A.NewLabel() : dyn;   // W3B-B1-dos
                if (!mutNoBudget && FlowMut != "chainbud") A.Jcc(X64Cc.LE, dyn);
                if (sites != null && sites.Count > 0)
                {
                    A.MovRR(4, T2, nextIp); A.AluRM(X64Alu.Sub, 4, T2, St(XIpD));               // the value IpRel of the target would have
                    foreach (int j in sites)
                    {
                        int no = A.NewLabel();
                        A.AluRI(X64Alu.Cmp, 4, T2, unchecked((int)(R.Pas[j] + D[j]))); A.Jcc(X64Cc.NE, no, true);
                        FlowCount(2);
                        A.Jmp(B[j]);
                        A.Bind(no);
                    }
                }
                if (chain)
                {
                    A.MovRM(8, T1, St(XChain)); A.TestRR(8, T1, T1); A.Jcc(X64Cc.E, dyn);
                    A.MovRR(4, T2, nextIp); A.AluRM(X64Alu.Sub, 4, T2, St(XIpD));
                    if (D[K] != 0) A.AluRI(X64Alu.Sub, 4, T2, unchecked((int)D[K]));            // T2 = the target's physical address IF it is on this page
                    A.MovRR(4, T3, T2); A.AluRI(X64Alu.Xor, 4, T3, unchecked((int)Pa)); A.AluRI(X64Alu.Cmp, 4, T3, 4096);
                    if (FlowCross && R.Pg && Cpu != null && !Denied("flow-chain-cross"))
                    {   // another page (FlowCross): T2 = the physical address the TLB gives for the target, or leave
                        int lookup = A.NewLabel();
                        A.Jcc(X64Cc.B, lookup);
                        A.MovRI64(T3, FlowCsBaseAt(Cpu)); A.MovRM(4, T3, new X64M(T3)); A.AluRR(X64Alu.Add, 4, T3, nextIp);              // la = CS base + Ip (the CS limit is 4 GB: XChain != 0)
                        if (DosCfg.Lim) DosCrossLimit(nextIp, lmiss);   // W3B-B1-dos: X86_X64DOS=lim (or under a limit: the target's page ends inside it)
                        A.MovRR(4, T1, T3); A.ShiftRI(X64Sh.Shr, 4, T1, 12);                                                              // the linear page
                        A.MovRR(4, T2, T1); A.AluRI(X64Alu.And, 4, T2, TlbSize - 1);
                        A.AluRM(X64Alu.Cmp, 4, T1, new X64M(X64Map.Tlb, T2, 4, 0)); if (FlowMut != "chaintag") A.Jcc(X64Cc.NE, tmiss);
                        FlowCount(8, T1);                                                                                                 // (T1 is free here; T2 is the slot)                                // the read tag of this CPL
                        A.MovRM(8, T1, St(XTlbX)); A.MovRM(4, T2, new X64M(T1, T2, 4)); A.AluRR(X64Alu.Xor, 4, T2, T3);                   // pa = xaddr ^ la
                        A.MovRM(8, T1, St(XChain));
                        A.Bind(lookup);
                    }
                    else A.Jcc(X64Cc.AE, dyn);
                    A.MovRR(4, T3, T2); A.ShiftRI(X64Sh.Shr, 4, T3, FlowHashShift); A.AluRR(X64Alu.Xor, 4, T3, T2); A.AluRI(X64Alu.And, 4, T3, FlowTabN - 1); A.ShiftRI(X64Sh.Shl, 4, T3, 5);
                    A.AluRR(X64Alu.Add, 8, T1, T3);                                             // the entry
                    A.MovRI64(T3, unchecked((long)FlowKey(0, R.Pg, FlowSpecId(R.Spec)))); A.AluRR(X64Alu.Or, 8, T3, T2);
                    A.AluMR(X64Alu.Cmp, 8, new X64M(T1), T3); if (FlowMut != "chainkey") A.Jcc(X64Cc.NE, kmiss);
                    A.MovRM(8, T3, St(XGwGen)); A.AluMR(X64Alu.Cmp, 8, new X64M(T1, 8), T3); if (FlowMut != "chaingen") A.Jcc(X64Cc.NE, gmiss);
                    A.Bind(go);
                    A.MovRR(4, T2, nextIp); A.AluRM(X64Alu.Sub, 4, T2, new X64M(T1, 24));       // the target's Ip - its IpRel
                    FlowChainGo(chainCounter);
                    if (gate) { A.Bind(kmiss); GateMiss(T3, go); if (CountOn) { A.Jmp(dyn); A.Bind(gmiss); FlowCount(11); A.Jmp(dyn); A.Bind(tmiss); FlowCount(12); if (DosCfg.Lim) { A.Jmp(dyn); A.Bind(lmiss); FlowCount(14); } /* W3B-B1-dos */ } }   // GATE200 (X86_X64GATE)
                    else if (CountOn) { A.Bind(kmiss); FlowKeyMiss(T3); A.Jmp(dyn); A.Bind(gmiss); FlowCount(11); A.Jmp(dyn); A.Bind(tmiss); FlowCount(12); if (DosCfg.Lim) { A.Jmp(dyn); A.Bind(lmiss); FlowCount(14); } /* W3B-B1-dos */ }
                }
                A.Bind(dyn);
                FlowCount(leftCounter);
                A.MovRR(4, X64Map.ExitArg1, nextIp); A.MovRI(4, X64Map.ExitArg0, IpRel); A.MovRI(4, X64Map.ExitCode, XC_LEAVE_IP); A.JmpTo(Rt.ExitStub);
                Ended = true;
            }
        }

        /// <summary>Jcc rel (core's worked example): the condition through c.Cond (contract 5), the edge through c.Branch. Op &gt;= E0: the LOOP family.</summary>
        private static bool EmitJcc(Ctx c)
        {
            var e = c.E;
            if (e.O16 && !c.R.C16 /* W3-S6: native in a 16-bit region, X86_X64C16 */) return c.Interp();   // a 16-bit operand size in 32-bit code: not proven
            if (e.Op >= 0xe0) return EmitLoop(c);
            if (!c.Cond(e.Op & 15, out X64Cc taken)) return c.Interp(X64Why.Flags);
            c.FlowBranch(taken, c.Pe + e.Imm);                                  // taken: the clock, the budget, then the target (in the region, a chain, or out); else falls through
            return true;
        }

        /// <summary>
        /// LOOPNE (E0) / LOOPE (E1) / LOOP (E2) / JCXZ (E3), as Step1: E0-E2: the count (CX or ECX by the ADDRESS size) minus 1, written
        /// back; taken when it is not 0 and (LOOP, or ZF set for LOOPE, clear for LOOPNE). E3: taken when the count is 0, nothing
        /// written. No flag changes. The ZF test comes first (c.Cond may hold a guard), then the count.
        /// </summary>
        private static bool EmitLoop(Ctx c)
        {
            var e = c.E; var a = c.A;
            if (c.Denied("flow-loop")) return c.Interp(X64Why.Denied);
            int cb = e.A16 ? 2 : 4; X64R cx = Ctx.G(1);
            uint target = c.Pe + e.Imm;
            if (e.Op == 0xe3)
            {
                a.TestRR(cb, cx, cx);
                c.FlowBranch(FlowMut == "jcxz" ? X64Cc.NE : X64Cc.E, target);
                return true;
            }
            // LOOPE / LOOPNE: the stock arm fuzz writes only LOOP and JECXZ; the directed templates (X86_ARMFUZZ_FLOW=1) write these
            // on ECX and CX and catch the planted mutant "loopz". X86_X64LOOPZ=0 / X86_X64DENY=flow-loopz: the interpreter's.
            if (e.Op != 0xe2 && !FlowLoopZ) return c.Interp(X64Why.Declined);
            if (e.Op != 0xe2 && c.Denied("flow-loopz")) return c.Interp(X64Why.Denied);
            bool zf = e.Op != 0xe2 && FlowMut != "loopz";
            if (zf)
            {
                if (!c.Cond(e.Op == 0xe1 ? 4 : 5, out X64Cc holds)) return c.Interp(X64Why.Flags);
                a.SetccR(holds, Ctx.T0);                                        // T0b = 1: the ZF half of the condition holds
            }
            a.Lea(4, Ctx.T1, new X64M(cx, -1));                                 // (lea: no host flags, a 32-bit result)
            if (FlowMut == "loop") { int keep = a.NewLabel(); a.TestRR(cb, Ctx.T1, Ctx.T1); a.Jcc(X64Cc.E, keep, true); a.MovRR(cb, cx, Ctx.T1); a.Bind(keep); }
            else a.MovRR(cb, cx, Ctx.T1);                                       // (16 bits: the upper half of ECX stays, as SReg)
            a.TestRR(cb, cx, cx);
            if (zf) { a.SetccR(X64Cc.NE, Ctx.T1); a.AluRR(X64Alu.And, 1, Ctx.T0, Ctx.T1); }   // ZF clear = both halves hold
            c.FlowBranch(X64Cc.NE, target);
            return true;
        }

        /// <summary>JMP rel (core's worked example).</summary>
        private static bool EmitJmp(Ctx c)
        {
            if (c.E.O16 && !c.R.C16 /* W3-S6 */) return c.Interp();
            c.FlowJumpTo(c.Pe + c.E.Imm);
            return true;
        }

        /// <summary>
        /// CALL rel32. The interpreter's CallNear(rel, true): Push(32, NextIp) (translate SS : ESP - 4 for writing: a fault changes
        /// nothing; ESP -= 4; store), then NextIp += rel. Native: the guards (MemAt: tag hit, no code on the line), the store, ESP, the
        /// edge. A push onto a line that holds compiled code restarts in the interpreter, so native code never changes compiled code.
        /// </summary>
        private static bool EmitCall(Ctx c)
        {
            var e = c.E; var a = c.A;
            if (e.O16 || !c.FlowStack32) return c.Interp(e.O16 ? X64Why.Declined : X64Why.MemShape);
            if (c.Denied("flow-call")) return c.Interp(X64Why.Denied);
            a.Lea(4, Ctx.T3, new X64M(X64Map.Esp, -4));
            if (!c.MemStack(Ctx.T3, 4, true, out var m)) return c.Interp(c.MemWhy);   // W3-S3 (MemStack = MemAt on SS + the live stack-size test)
            c.LoadIp(Ctx.T0, c.NextRel + (FlowMut == "call" ? 1u : 0u));        // the return Ip (T0 and T1 are free after MemAt)
            a.MovMR(4, m, Ctx.T0);
            a.Lea(4, X64Map.Esp, new X64M(X64Map.Esp, -4));
            uint target = c.Pe + e.Imm;
            if (c.FlowInRegion(target) && !c.Denied("flow-call-in")) { c.FlowCount(0); c.JumpTo(target); }
            else { c.FlowCount(1); if (c.FlowInRegion(target)) c.FlowLeaveTo(target); else c.FlowJumpTo(target); }   // (flow-call-in denied: out, never a chain)
            return true;
        }

        /// <summary>
        /// RET / RET imm16 (32-bit operand). The interpreter's Ret(imm): translate SS : ESP for reading; nip = the dword; nip above the
        /// CS limit: #GP with nothing changed; ESP += 4 + imm; NextIp = nip. Native: the load's guards, the limit as a guard (the
        /// interpreter raises the fault), ESP, then the in-region return sites or the computed leave.
        /// </summary>
        private static bool EmitRet(Ctx c)
        {
            var e = c.E; var a = c.A;
            if (e.O16 || !c.FlowStack32) return c.Interp(e.O16 ? X64Why.Declined : X64Why.MemShape);
            if (c.Cpu == null) return c.Interp();                               // (the runtime's own tests: no CPU, no CS limit to read)
            if (c.Denied("flow-ret")) return c.Interp(X64Why.Denied);
            a.MovRR(4, Ctx.T3, X64Map.Esp);
            if (!c.MemStack(Ctx.T3, 4, false, out var m)) return c.Interp(c.MemWhy);   // W3-S3
            a.MovRM(4, Ctx.T0, m);                                              // nip
            if (FlowMut != "retlim")
            {
                a.MovRI64(Ctx.T1, FlowCsLimitAt(c.Cpu));
                a.AluRM(X64Alu.Cmp, 4, Ctx.T0, new X64M(Ctx.T1));               // nip > SegLimit[CS]: the interpreter's #GP
                c.GuardJcc(X64Cc.A, X64Why.Guard);
            }
            a.Lea(4, X64Map.Esp, new X64M(X64Map.Esp, unchecked((int)(4 + e.Imm + (FlowMut == "ret" ? 4u : 0u)))));
            var sites = new List<int>();
            if (c.R.Sup != null && c.K < c.R.Sup.RetTo.Length && c.R.Sup.RetTo[c.K] != null && !c.Denied("flow-ret-in"))
                foreach (int j in c.R.Sup.RetTo[c.K])
                    if ((uint)j < (uint)c.N && c.Join[j] && (c.R.Pas[j] >> 12) == (c.Pa >> 12) && c.D[j] == c.D[c.K] && !sites.Contains(j) && sites.Count < 8) sites.Add(j);
            c.FlowLeaveDynOrSites(Ctx.T0, sites, 3, FlowMut == "retin");
            return true;
        }

        /// <summary>
        /// FE / FF. /2 CALL Ev, /4 JMP Ev, /6 PUSH Ev (Grp5: v = E is read first, then CallNear(v, false) / NextIp = v / Push(32, v)) and
        /// /0 /1 INC / DEC E (IncDec: CF is taken out of the lazy record into Flags, CcDst = Sext(result), CcOp = INCn / DECn, CcMask =
        /// PF AF ZF SF OF, then the result is written).
        /// </summary>
        private static bool EmitGrp5(Ctx c)
        {
            var e = c.E; var a = c.A; int bits = e.Bits, sz = bits / 8;
            bool mem = c.Mem;
            X64M m = default;
            if (e.Reg is 0 or 1)
            {
                if (c.Denied("flow-incdec")) return c.Interp(X64Why.Denied);
                bool dec = e.Reg == 1;
                if (mem && !c.MemOperand(sz, true, out m)) return c.Interp(c.MemWhy);              // guards: the operand, for writing
                c.LoadCF(Ctx.T0);                                                                    // guard: the carry (0 / 1)
                if (!mem) c.LoadG(bits, Ctx.T1, e.Rm); else if (sz == 4) a.MovRM(4, Ctx.T1, m); else a.MovzxRM(4, Ctx.T1, sz, m);
                a.Lea(4, Ctx.T1, new X64M(Ctx.T1, dec ? -1 : 1));
                c.FlagDst(bits, Ctx.T1);
                a.AluMI(X64Alu.And, 4, Ctx.FlagMem(HotState.OfsFlags), unchecked((int)~CF));
                if (FlowMut != "incdec") a.AluMR(X64Alu.Or, 4, Ctx.FlagMem(HotState.OfsFlags), Ctx.T0);
                c.FlagsTouched();
                c.FlagOp(dec ? (bits == 8 ? Cc.DEC8 : bits == 16 ? Cc.DEC16 : Cc.DEC32) : (bits == 8 ? Cc.INC8 : bits == 16 ? Cc.INC16 : Cc.INC32), PF | AF | ZF | SF | OF, bits);
                if (mem) a.MovMR(sz, m, Ctx.T1); else c.StoreG(bits, e.Rm, Ctx.T1);
                return true;
            }
            if (e.Reg is not (2 or 4 or 6) || bits != 32) return c.Interp();
            bool push = e.Reg != 4;
            if (push && !c.FlowStack32) return c.Interp(X64Why.MemShape);
            if (c.Denied(e.Reg == 2 ? "flow-callev" : e.Reg == 4 ? "flow-jmpev" : "flow-pushev")) return c.Interp(X64Why.Denied);
            // v -> T0 (read first, as the interpreter; T0 lives across the stack's MemAt)
            if (mem) { if (!c.MemOperand(4, false, out m)) return c.Interp(c.MemWhy); a.MovRM(4, Ctx.T0, m); }
            else a.MovRR(4, Ctx.T0, Ctx.G(e.Rm));
            if (e.Reg == 4)
            {
                if (FlowMut == "jmpev") a.Lea(4, Ctx.T0, new X64M(Ctx.T0, 1));
                c.FlowLeaveDynOrSites(Ctx.T0, null, 5);
                return true;
            }
            a.Lea(4, Ctx.T3, new X64M(X64Map.Esp, -4));
            if (!c.MemStack(Ctx.T3, 4, true, out var ms)) return c.Interp(c.MemWhy);   // W3-S3
            if (e.Reg == 2 && FlowMut != "callev") { c.LoadIp(Ctx.T1, c.NextRel); a.MovMR(4, ms, Ctx.T1); }
            else a.MovMR(4, ms, Ctx.T0);
            if (!(e.Reg == 6 && FlowMut == "pushev")) a.Lea(4, X64Map.Esp, new X64M(X64Map.Esp, -4));
            if (e.Reg == 2) c.FlowLeaveDynOrSites(Ctx.T0, null, 4);
            return true;
        }
    }
}
