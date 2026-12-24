// x64 megasprint, wave 3A, lane S1-clock (2026-12-22): the clock and the step budget once per straight-line RUN instead of once per
// instruction, the taken edges and budget stubs out of line, and the code-size report (bytes per guest instruction, hot and cold).
// Owner: lane S1-clock. Everything here is behind X86_X64RUNS (default off: the core's per-instruction code, byte for byte).
// The hooks in the shared files are marked `// W3-S1` (list: reports/S1-clock.md).
//
// THE RULE (X86_X64RUNS=1; =2 also moves taken edges out of line)
//   A RUN is a stretch of consecutive instructions of the region that control can only enter at its first one from native code: it
//   starts at a join (a jump target), after an instruction that did not fall through natively (an interpreter site, a helper, a jump),
//   or after S1Cap instructions. N = the instructions of the run that complete natively (the last one may be an interpreter site or
//   a helper: it is then not counted).
//     head:  sub dword [XSteps], N ; jle short      one test for the whole run: the run is entered only with MORE than N steps left
//     body:  the instructions, with no clock and no budget code
//   so inside native code at least one step is always left after every instruction: the budget never ends inside a run. When it
//   would (steps <= N), nothing of the run is executed natively: `short` puts N back and the INTERPRETER runs the instruction
//   (X64Why.Budget, counted), Exec1 goes on from there, one instruction at a time, until the budget is used up, exactly as the
//   interpreter counts. Interrupt points do not move: they are Exec1's batch ends, and the instruction a batch ends after is the same.
//   The dispatcher does the head's work for the entry it takes: XSteps = steps - (instructions left in the run from the entry), or the
//   interpreter when the steps do not suffice (counted: budget tails).
//   Every way out of the middle of a run puts back what the head took for the instructions not done:
//     a taken edge after instruction i:  add [XSteps], N - (i + 1)   (fused with the target run's head: one add, one jle)
//     a restart / helper / interpreter site at instruction i:  add [XSteps], N - i
//   THE CLOCK: while this is on, the XCycle slot holds K = Cycle + steps (the true steps). An instruction that costs 1 clock unit and
//   1 step leaves K as it is, so native code only adds the EXTRA cost (the model's cost tables: Cost[k] - 1), summed per run and added
//   where the run is left. The dispatcher writes K on entry and reads Cycle = K - XSteps on every exit. The folded compare's spin skip
//   (Cycle += steps - 1; steps = 1; then the instruction's own step) leaves K as it is and the steps at 0: `mov [XSteps], 0`.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    private sealed unsafe partial class X64Backend
    {
        /// <summary>X86_X64RUNS=1: the clock and the budget once per run. =2: also the taken side of Jcc / the folded compare out of line.
        /// Default 0 (off): the core's per-instruction code.</summary>
        internal static readonly int S1Level = S1Say();
        internal static readonly bool RunsOn = S1Level >= 1;
        internal static readonly bool S1ColdOn = S1Level >= 2;
        private static int S1Say()
        {
            string? s = Environment.GetEnvironmentVariable("X86_X64RUNS");
            if (string.IsNullOrEmpty(s) || s == "0") return 0;
            foreach (var o in new[] { "X86_X64LINK", "X86_X64REACH", "X86_X64RESUME" })   // W3 join: those go on natively after a dispatcher exit with the plain clock in the X-record; a run of this lane expects K there
            { string? v = Environment.GetEnvironmentVariable(o); if (!string.IsNullOrEmpty(v) && v != "0") { Console.Error.WriteLine($"x86 x64 backend: X86_X64RUNS={s} IGNORED with {o}={v} (W3 join: not compatible, off)"); return 0; } }
            if (s is not ("1" or "2")) { Console.Error.WriteLine($"x86 x64 backend: X86_X64RUNS=\"{s}\" not understood (IGNORED: off)"); return 0; }
            return s[0] - '0';
        }
        /// <summary>X86_X64S1MUT=1..10 (TEST ONLY, default 0): one PLANTED DEFECT in this lane's code: 1 the head enters with exactly N steps
        /// (jl), 2 a taken edge puts back one step too few, 3 a restart stub puts nothing back, 4 the extra clock of a run is dropped at a
        /// taken edge, 5 the spin skip leaves one step, 6 the dispatcher enters with exactly the steps the rest of the run needs, 7 an entry in the middle of a run keeps the extra clock of the instructions before it, 8 (superruns) a run falls into a join without a head although nothing was taken for it, 9 (twins) the dispatcher reads a twin's clock as K, 10 the spin skip loses one clock unit. (5 and 10 are NOT CAUGHT by any tool: no workload of the sprint takes a spin skip in native code, counter [6] of S1Dyn stays 0; see the report.)</summary>
        internal static readonly int S1Mut = S1ParseMut();
        private static int S1ParseMut()
        {
            if (!int.TryParse(Environment.GetEnvironmentVariable("X86_X64S1MUT"), out int m) || m == 0) return 0;
            Console.Error.WriteLine($"*** x86 x64 backend: X86_X64S1MUT={m}: a PLANTED DEFECT is active in the run clock (test only): results are WRONG by design ***");
            return m;
        }
        /// <summary>X86_X64S1PROBE (TEST ONLY, a ceiling test, default off): dbl = every per-instruction clock / budget update is emitted
        /// twice (the second one adds 0: same host work, same state), so "x64 + dbl" minus "x64" is what ONE such update per instruction
        /// costs; pad = 19 bytes of NOP per instruction instead (what the bytes alone cost). Results stay exact. Only without X86_X64RUNS.</summary>
        internal static readonly int S1Probe = Environment.GetEnvironmentVariable("X86_X64S1PROBE") switch { "dbl" => 1, "pad" => 2, _ => 0 };

        /// <summary>X86_X64RUNX=&lt;bits&gt; (default 0; only with X86_X64RUNS): 1 = SUPERRUNS: a run that falls through into the next one
        /// (a join) takes that run's instructions at its own head too, so the fall-through path has no budget code at the join (the
        /// join's head, for the jumps that reach it, is in the cold part); a chain of such runs starts within S1SuperCap instructions.
        /// 2 = with X86_X64RUNS=2 a taken edge BACKWARDS (a loop) stays in line (the jump over it is the not-taken path's).</summary>
        internal static readonly int S1X = RunsOn && int.TryParse(Environment.GetEnvironmentVariable("X86_X64RUNX"), out int rx) ? rx & 3 : 0;
        internal static readonly bool S1Super = (S1X & 1) != 0, S1BackIn = (S1X & 2) != 0;
        /// <summary>X86_X64TWIN=1 (default 0; only with X86_X64RUNS, and not with lane Flow's X86_X64CHAIN): every region is compiled a
        /// second time as the core compiles it without this lane (clock and budget per instruction: the TWIN, never hot). Where the budget
        /// ends inside a run (the dispatcher's entry test, a head's `short` stub) the twin runs to the exact end of the batch; without it
        /// those instructions go through the interpreter one by one (the budget tails).</summary>
        internal static readonly bool S1TwinOn = RunsOn && Environment.GetEnvironmentVariable("X86_X64TWIN") == "1";
        internal static long S1Twins, S1TwinBytes, S1TwinNone, S1TwinRuns, S1TwinHeads;
        /// <summary>HOOK (Compile, after the block has its slot): the twin of region r, or null (counted; the tails then go to the interpreter).</summary>
        private BlockInfo? S1MakeTwin(I386 cpu, JitRegion r, BlockInfo main)
        {
            try
            {
                int n = r.Count;
                var c = new Ctx(this, cpu, r, _rt!) { Careful = true };
                c.EmitRegion();
                nint at = _rt!.Install(c.A, out _);
                if (at == 0) { Interlocked.Increment(ref S1TwinNone); X64Rt.Count("s1-twin-not-installed"); return null; }
                var tw = new BlockInfo { R = r, Spec = main.Spec, Entry = new int[n], IpRel = main.IpRel, NextRel = main.NextRel, Cost = c.Cost, Bytes = c.A.Length, Native = at, Slot = main.Slot };
                int* tab = (int*)at;
                for (int k = 0; k < n; k++) tw.Entry[k] = tab[1 + k];
                Interlocked.Increment(ref S1Twins); Interlocked.Add(ref S1TwinBytes, c.A.Length);
                return tw;
            }
            catch (Exception e)
            {
                Interlocked.Increment(ref S1TwinNone); X64Rt.Count("s1-twin-compile-error");
                if (Interlocked.Read(ref S1TwinNone) <= 4) Console.Error.WriteLine($"x86 x64 S1: the twin of region {r.Start:X8} threw {e.GetType().Name}: {e.Message}");
                return null;
            }
        }
        /// <summary>The longest run (the fused edge's immediate must fit 8 bits: N - i - 1 - N').</summary>
        private const int S1Cap = 100, S1SuperCap = 24;
        /// <summary>X86_X64COUNT: [0] heads run in line, [1] heads run in the cold part (a jump through B[k]), [2] fused in-region edges,
        /// [3] falls into a join without a head (superruns), [4] clock adds at a fall-through run end, [5] edges out of the region, [6] spin skips taken.</summary>
        internal static readonly long* S1Dyn = (long*)NativeMemory.AllocZeroed(8 * sizeof(long));

        // ---- counters (per process; compile time: Interlocked; run time: the CPU thread)
        internal static long S1Regions, S1Instrs, S1HotBytes, S1ColdBytes, S1RunsMade, S1RunInstrs, S1Heads, S1EdgesCold;
        /// <summary>Run time: entries the dispatcher gave to the interpreter because the steps left did not cover the rest of the run.</summary>
        internal static long S1Tails, S1TailMore;

        internal static string S1Summary()
        {
            long rg = Interlocked.Read(ref S1Regions), ins = Interlocked.Read(ref S1Instrs), hot = Interlocked.Read(ref S1HotBytes), cold = Interlocked.Read(ref S1ColdBytes);
            if (rg == 0) return "x86 x64 code size: no region compiled";
            var sb = new System.Text.StringBuilder();
            sb.Append($"x86 x64 code size: {rg} regions, {ins} guest instructions, hot {hot} bytes ({(double)hot / ins:F1} per instruction), cold {cold} bytes ({(double)cold / ins:F1} per instruction), both {(double)(hot + cold) / ins:F1} (tables and padding not counted)");
            if (RunsOn)
            {
                long runs = Interlocked.Read(ref S1RunsMade), ri = Interlocked.Read(ref S1RunInstrs);
                long bud = 0; for (int k = 0; k < 256; k++) bud += RunInterp[k, (int)X64Why.Budget];
                sb.AppendLine();
                sb.Append($"x86 x64 runs (X86_X64RUNS={S1Level}, X86_X64RUNX={S1X}): {runs} runs of {ri} native instructions ({(runs == 0 ? 0 : (double)ri / runs):F2} per run), {Interlocked.Read(ref S1Heads)} with a head, {Interlocked.Read(ref S1EdgesCold)} taken edges out of line; budget tails: {S1Tails} entries given to the interpreter by the dispatcher, {bud - S1Tails} by a head inside native code (both are in 'interpreter steps' above as Budget){(S1TailAll ? $"; X86_X64TAIL=1: {S1TailMore} more steps interpreted in those calls (not in 'interpreter steps')" : "")}");
            }
            if (S1TwinOn) { sb.AppendLine(); sb.Append($"x86 x64 twins (X86_X64TWIN=1): {Interlocked.Read(ref S1Twins)} compiled, {Interlocked.Read(ref S1TwinBytes)} bytes (not in the hot / cold figures), {Interlocked.Read(ref S1TwinNone)} NOT made (their tails go to the interpreter); entered {S1TwinRuns} times by the dispatcher at a block's entry, {S1TwinHeads} times from a head inside native code"); }
            if (RunsOn && CountOn) { sb.AppendLine(); sb.Append($"x86 x64 runs at run time (X86_X64COUNT): heads run in line {S1Dyn[0]}, in the cold part {S1Dyn[1]}, fused edges inside the region {S1Dyn[2]}, falls into a join without a head {S1Dyn[3]}, clock adds at a fall-through run end {S1Dyn[4]}, edges out of the region {S1Dyn[5]}, spin skips taken {S1Dyn[6]}"); }
            if (S1Probe != 0) { sb.AppendLine(); sb.Append($"*** x86 x64 X86_X64S1PROBE={(S1Probe == 1 ? "dbl" : "pad")}: a CEILING TEST is active (extra code per instruction): timings are not the product's ***"); }
            return sb.ToString();
        }

        /// <summary>X86_X64TAIL=1 (default 0): at a budget tail the interpreter runs ALL the steps that are left (at most S1Cap; the
        /// same instructions Exec1 would run one by one, each coming back through the dispatcher), not just one.</summary>
        internal static readonly bool S1TailAll = Environment.GetEnvironmentVariable("X86_X64TAIL") == "1";

        /// <summary>The budget tail (the dispatcher's entry test, or a head's `short` stub inside native code): instruction k at Ip
        /// through the interpreter, as an XC_STEP; counted. With X86_X64TAIL=1 the steps left after it too (they are fewer than the
        /// run's: every one would be a tail of its own or an interpreter step anyway... or not: the interpreter is exact either way).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int S1Tail(I386 cpu, BlockInfo bi, int k, uint ip, long cyc, int st, bool atEntry)
        {
            RunInterp[bi.R.Ins[k].Kind, (int)X64Why.Budget]++; RunSteps++; if (atEntry) { RunStepsAtEntry++; S1Tails++; }
            int r = cpu.JInterp(ip, cyc, st);
            if (!S1TailAll) return r == OK ? OK : r == FAIL ? FAIL : JIT_END;
            // Exec1's loop for the rest of the batch: `for (; _steps > 0; _steps--) Step1`, without the compiled code. The interpreter
            // may change _steps itself (STI, MOV SS, a device's EndBatch): it is read again after every step, as Exec1 does.
            for (;;)
            {
                if (r != OK) return r == FAIL ? FAIL : JIT_END;
                if (cpu._steps <= 1) return OK;            // (Exec1 takes the last one off and ends the batch)
                S1TailMore++;
                r = cpu.JInterp(cpu.NextIp, cpu.Cycle, cpu._steps - 1);
            }
        }

        internal sealed partial class Ctx
        {
            // ---- per region
            /// <summary>This compile is the region's twin: the core's own code, as if X86_X64RUNS were off.</summary>
            internal bool Careful;
            /// <summary>(hides the back end's switch: every hook of this lane in the emitter asks this one)</summary>
            private bool RunsOn => S1Level >= 1 && !Careful;
            private int[] _rOf = null!, _rN = null!, _rX = null!, _bodyL = null!, _shortL = null!, _fallExt = null!;
            private bool[] _rHead = null!, _coldHead = null!;
            private int _chain0;
            private int _rs = -1, _hotEnd;
            /// <summary>This instruction: a path completes it natively / it called a helper / it fell into the next one through the core's edge.</summary>
            private bool _commitK, _brk, _fellEdge;
            private const byte FxHead = 0, FxAdd = 1, FxAddF = 2;
            /// <summary>An `op dword [XSteps], imm8` whose immediate is known when the runs are: Head: sub N(run of K). Add / AddF: add
            /// N(run of K) - (K - start) - Plus - (Tgt &gt;= 0 ? N(run Tgt) : 0); 0 becomes a NOP (Add) or a cmp (AddF: the flags are read).</summary>
            private readonly List<(int Pos, byte Kind, int K, int Plus, int Tgt)> _fx = new();
            private readonly List<Action> _def = new();
            private int _mkFx, _mkDef;
            private HashSet<int>? _restartLabels;

            /// <summary>The ceiling test's extra code, before the real update (whose host flags the edge reads).</summary>
            private void S1ProbeCode()
            {
                if (S1Probe == 1) { A.AluMI(X64Alu.Add, 8, St(XCycle), 0); A.AluMI(X64Alu.Sub, 4, St(XSteps), 0); A.Nop(6); }   // (8 + 5 bytes, + 6 for the jle)
                else A.Nop(19);
            }

            private int S1Extra(int k) => Cost[k] - 1 + (Mut == 2 && R.Ins[k].Kind == DK_LEA ? 1 : 0);   // (+: the core's planted defect 2)
            /// <summary>The extra clock of instructions from..to of one run.</summary>
            private long S1Sum(int from, int to) { long e = 0; for (int m = from; m <= to; m++) e += S1Extra(m); return e; }
            private void S1Clock(long e) { if (e != 0) A.AluMI(X64Alu.Add, 8, St(XCycle), checked((int)e)); }
            private void S1CountDyn(int i) { if (CountOn) { A.MovRI64(T2, (long)(S1Dyn + i)); A.IncM(8, new X64M(T2)); } }
            private void S1Count(int k)
            {
                if (!CountOn) return;
                var e = R.Ins[k];
                A.MovRI64(T2, (long)(NativeDone + e.Kind + (DcHasModrm(e.Kind) && e.Mod != 3 ? 256 : 0))); A.IncM(8, new X64M(T2));
            }
            /// <summary>`add dword [XSteps], imm8` with the immediate to come (41 83 46 7C ib).</summary>
            private void S1Fix(byte kind, int k, int plus, int tgt)
            {
                int pos = A.Length;
                A.AluMI(kind == FxHead ? X64Alu.Sub : X64Alu.Add, 4, St(XSteps), 1);
                var b = A.Span;
                if (A.Length != pos + 5 || b[pos] != 0x41 || b[pos + 1] != 0x83 || b[pos + 2] != (kind == FxHead ? 0x6E : 0x46) || b[pos + 3] != XSteps)
                    throw new InvalidOperationException("x64 S1: the budget instruction is not the 5 bytes the patch expects");
                _fx.Add((pos, kind, k, plus, tgt));
            }
            private void S1StepExit(int k, X64Why w)
            {
                A.MovRI(4, X64Map.ExitArg0, R.Pas[k] + D[k]); A.MovRI(4, X64Map.ExitArg1, k | (int)w << 16); A.MovRI(4, X64Map.ExitCode, XC_STEP); A.JmpTo(Rt.ExitStub);
            }
            private void S1LeaveExit(int k, uint nextRel)
            {
                A.MovRI(4, X64Map.ExitArg0, R.Pas[k] + D[k]); A.MovRI(4, X64Map.ExitArg1, nextRel); A.MovRI(4, X64Map.ExitCode, XC_LEAVE); A.JmpTo(Rt.ExitStub);
            }

            /// <summary>HOOK (EmitRegion, where the core binds B[k]): the start of instruction k. Closes the run before it when k starts
            /// one, and emits the head. B[k] = the head when there is one (what native jumps reach); the body label is the dispatcher's entry.</summary>
            internal void S1Start(int k, bool fell)
            {
                if (k == 0)
                {
                    _rOf = new int[N]; _rN = new int[N]; _rX = new int[N]; _bodyL = new int[N]; _shortL = new int[N]; _rHead = new bool[N]; _coldHead = new bool[N]; _fallExt = new int[N];
                    for (int i = 0; i < N; i++) { _bodyL[i] = A.NewLabel(); _shortL[i] = A.NewLabel(); _fallExt[i] = -1; }   // (made before any Mark: a Rewind keeps them)
                }
                bool cont = _rs >= 0 && fell && !Join[k] && k - _rs < S1Cap && !_brk;
                if (!cont)
                {
                    bool viaFall = _rs >= 0 && fell && _fellEdge;   // (the core's fall-through edge: native, nothing in between)
                    if (_rs >= 0)
                    {
                        int prs = _rs;
                        S1Close(k - 1);
                        if (viaFall) { long e = S1Sum(prs, k - 1); if (e != 0) { S1CountDyn(4); S1Clock(e); } }   // (only the fall-through path comes through here: the run's extra clock)
                        if (S1Super && viaFall && k - _chain0 < S1SuperCap && S1Mut != 8) _fallExt[prs] = k;   // (the run before took this run's steps too)
                        else if (S1Super && viaFall && k - _chain0 < S1SuperCap) _fallExt[prs] = -2;                // (planted defect 8: no head, and nothing taken)
                    }
                    bool ext = _rs >= 0 && _fallExt[_rs] != -1;
                    if (!S1Super)
                    {
                        A.Bind(B[k]);
                        if (fell || Join[k])
                        {
                            S1CountDyn(0);
                            S1Fix(FxHead, k, 0, -1);
                            A.Jcc(S1Mut == 1 ? X64Cc.L : X64Cc.LE, _shortL[k]);   // (L: planted defect 1)
                            _rHead[k] = true; Interlocked.Increment(ref S1Heads);
                        }
                    }
                    else if (fell && !ext)
                    {   // control falls in with only "one step left" known (after a helper, or the chain is long enough): a head in line
                        A.Bind(B[k]);
                        S1CountDyn(0);
                        S1Fix(FxHead, k, 0, -1);
                        A.Jcc(S1Mut == 1 ? X64Cc.L : X64Cc.LE, _shortL[k]);
                        _rHead[k] = true; Interlocked.Increment(ref S1Heads);
                        _chain0 = k;
                    }
                    else
                    {   // nothing falls in that needs a test: the head (for the jumps to B[k]) goes to the cold part
                        if (ext) S1CountDyn(3);
                        if (Join[k]) { _coldHead[k] = true; _rHead[k] = true; Interlocked.Increment(ref S1Heads); } else A.Bind(B[k]);
                        if (!ext) _chain0 = k;
                    }
                    A.Bind(_bodyL[k]);
                    _rs = k;
                }
                else { A.Bind(B[k]); A.Bind(_bodyL[k]); }
                _cur = k; _rOf[k] = _rs; _commitK = false; _brk = false; _fellEdge = false;
                _mkFx = _fx.Count; _mkDef = _def.Count;
            }
            private void S1Close(int last)
            {
                _rN[_rs] = last - _rs + (_commitK ? 1 : 0);
                Interlocked.Increment(ref S1RunsMade); Interlocked.Add(ref S1RunInstrs, _rN[_rs]);
            }
            /// <summary>HOOK (EmitRegion, where the core rewinds a handler that gave up): what the handler recorded here is dropped too.</summary>
            internal void S1Rewind() { _fx.RemoveRange(_mkFx, _fx.Count - _mkFx); _def.RemoveRange(_mkDef, _def.Count - _mkDef); _commitK = false; _brk = false; _fellEdge = false; }

            /// <summary>HOOK (Commit, LeaveDyn, LeaveAfter): this instruction is complete on this path, which may leave the run: the run's
            /// extra clock so far, and the steps the head took for the instructions after this one. <paramref name="flags"/>: the host flags
            /// are read after it (LE = no step left; lane Flow's chains), so the instruction stays a compare when it has nothing to add.</summary>
            internal void S1Commit(bool flags)
            {
                S1Count(K);
                S1Clock(S1Sum(_rs, K));
                S1Fix(flags ? FxAddF : FxAdd, K, 1, -1);
                _commitK = true;
            }
            /// <summary>HOOK (Helper; the interpreter sites of EmitRegion): the block is left BEFORE this instruction is counted (the
            /// dispatcher or the interpreter counts it): the run's extra clock, and the steps the head took from this instruction on.</summary>
            internal void S1Before(bool site)
            {
                S1Clock(S1Sum(_rs, K - 1));
                if (site) return;                 // (an interpreter site has no native path: the run ends before it, nothing was taken for it)
                S1Fix(FxAdd, K, 0, -1);
                _brk = true;
            }

            /// <summary>HOOK (Edge): the core's edge after this instruction.</summary>
            internal void S1Edge(uint target, bool fall)
            {
                if (fall && InRegion(target, out int j) && j == K + 1) { S1Count(K); _commitK = true; _fellEdge = true; Fell = true; return; }
                _commitK = true;
                S1EdgeAt(K, target);
            }
            /// <summary>A taken (or unconditional) edge after instruction k to physical address target: into the region (the target run's
            /// head fused: one add, one test), or out.</summary>
            private void S1EdgeAt(int k, uint target)
            {
                S1Count(k);
                S1Clock(S1Mut == 4 ? 0 : S1Sum(_rOf[k], k));   // (0: planted defect 4)
                if (Index.TryGetValue(target, out int j) && (target >> 12) == (R.Pas[k] >> 12) && D[j] == D[k] && Join[j] && (_rHead[j] || j > _cur))
                {
                    S1CountDyn(2);
                    S1Fix(FxAddF, k, 1, j);
                    A.Jcc(X64Cc.LE, _shortL[j]);
                    A.Jmp(_bodyL[j]);
                    return;
                }
                S1CountDyn(5);
                S1Fix(FxAdd, k, 1, -1);
                S1LeaveExit(k, target + D[k]);
            }
            /// <summary>The last instruction whose start was emitted (a join after it will get a head).</summary>
            private int _cur = -1;

            /// <summary>HOOK (Branch), X86_X64RUNS=2: the taken side in the cold part (the not-taken path is one jcc). False: not done.</summary>
            internal bool S1Branch(X64Cc taken, uint targetPa)
            {
                if (!S1ColdOn || S1BackIn && targetPa <= Pa) return false;
                int stub = A.NewLabel(), k = K;
                A.Jcc(taken, stub);
                _commitK = true; Interlocked.Increment(ref S1EdgesCold);
                _def.Add(() => { A.Bind(stub); S1EdgeAt(k, targetPa); });
                return true;
            }

            /// <summary>HOOK (Fold): the interpreter's TryJcc8 after a CMP / TEST wrote the record, with the spin skip in K form.</summary>
            internal void S1Fold(bool pure)
            {
                if (!E.Folds) return;
                A.AluMI(X64Alu.Cmp, 4, St(HotState.OfsCcDst), 0);
                var notTaken = (E.FoldNb & 1) != 0 ? X64Cc.E : X64Cc.NE;        // (74 JZ: taken when CcDst == 0; 75 JNZ: when != 0)
                uint tg = Pe + 2 + E.FoldRel; bool spin = tg == Pa && pure; int k = K;
                _commitK = true;
                if (S1ColdOn)
                {
                    int stub = A.NewLabel();
                    A.Jcc((X64Cc)((int)notTaken ^ 1), stub); Interlocked.Increment(ref S1EdgesCold);
                    _def.Add(() => { A.Bind(stub); if (spin) S1Spin(k, tg); else S1EdgeAt(k, tg); });
                    return;
                }
                int nt = A.NewLabel();
                A.Jcc(notTaken, nt);
                if (spin) S1Spin(k, tg); else S1EdgeAt(k, tg);
                A.Bind(nt);
            }
            /// <summary>The spin skip: the interpreter's `if (st > 1) { cyc += st - 1; st = 1; }` then the instruction's own clock and step:
            /// K = Cycle + steps is unchanged by the skip, the steps end at 0, and the block is left (as the core's edge does at 0).</summary>
            private void S1Spin(int k, uint tg)
            {
                S1Count(k); S1CountDyn(6);
                S1Clock(S1Sum(_rOf[k], k));
                A.MovMI(4, St(XSteps), S1Mut == 5 ? 1 : 0);   // (1: planted defect 5)
                if (S1Mut == 10) A.AluMI(X64Alu.Sub, 8, St(XCycle), 1);   // (planted defect 10: the skip loses one clock unit)
                S1LeaveExit(k, tg + D[k]);
            }

            /// <summary>HOOK (EmitRegion, before the cold part): the last run is closed; the hot part ends here.</summary>
            internal void S1HotEnd()
            {
                _hotEnd = A.Length;
                if (!RunsOn || _rs < 0) return;
                S1Close(N - 1);
                for (int k = N - 1; k >= 0; k--)
                    if (_rOf[k] == k) _rX[k] = _rN[k] + (_fallExt[k] >= 0 ? _rX[_fallExt[k]] : 0);   // (a superrun's head takes the runs it falls into as well)
            }
            /// <summary>HOOK (EmitRegion, each cold stub of the core after its label): a restart stub of instruction k puts back the
            /// steps of the instructions from k on and adds the run's extra clock before k. (An entry stub is the dispatcher's: nothing.)</summary>
            internal void S1ColdFix(int label, int k)
            {
                _restartLabels ??= new HashSet<int>(_restart.Values);
                if (!_restartLabels.Contains(label)) return;
                int rs = _rOf[k];
                S1Clock(S1Sum(rs, k - 1));
                int v = _rX[rs] - (k - rs);
                if (v < 0) throw new InvalidOperationException("x64 S1: a restart stub after the run's native end");
                if (v != 0 && S1Mut != 3) A.AluMI(X64Alu.Add, 4, St(XSteps), v);   // (nothing: planted defect 3)
            }
            /// <summary>The offsets of lane Flow's chain entries (X86_X64CHAIN): the entry of instruction k WITH the budget test.</summary>
            private int[]? _chainHead;
            /// <summary>HOOK (EmitRegion, after the core's cold stubs): the budget stubs of the heads, the edges moved out of line, the
            /// chain entries, and the immediates that waited for the runs.</summary>
            internal void S1ColdEnd()
            {
                if (!RunsOn) return;
                for (int k = 0; k < N; k++)
                    if (_rHead[k])
                    {
                        if (_coldHead[k])
                        {   // the head for the jumps through B[k] (lane Flow's return sites, after a helper): at least one step is left there
                            A.Bind(B[k]);
                            S1CountDyn(1);
                            if (_rX[k] != 0) { A.AluMI(X64Alu.Sub, 4, St(XSteps), _rX[k]); A.Jcc(S1Mut == 1 ? X64Cc.L : X64Cc.LE, _shortL[k]); }
                            A.Jmp(_bodyL[k]);
                        }
                        A.Bind(_shortL[k]);
                        if (_rX[k] != 0) A.AluMI(X64Alu.Add, 4, St(XSteps), _rX[k]);
                        S1StepExit(k, X64Why.Budget);
                    }
                for (int i = 0; i < _def.Count; i++) _def[i]();   // (a stub may not add another)
                if (FlowChain != 0)
                {   // a chained entry comes from native code with at least one step left and nothing taken for this run yet
                    _chainHead = new int[N];
                    for (int k = 0; k < N; k++)
                    {
                        int rem = S1RemOf(k);
                        if (EntryStub[k]) { _chainHead[k] = -1; continue; }                // (the core's entry stub: filled in by S1Entries)
                        if (_rHead[k]) { _chainHead[k] = A.LabelPos(B[k]); continue; }     // (the head itself)
                        long pre = S1PreOf(k);
                        if (rem == 0 && pre == 0) { _chainHead[k] = A.LabelPos(_bodyL[k]); continue; }
                        int back = A.NewLabel();
                        _chainHead[k] = A.Length;
                        if (rem != 0) { A.AluMI(X64Alu.Sub, 4, St(XSteps), rem); A.Jcc(X64Cc.LE, back); }
                        if (pre != 0) A.AluMI(X64Alu.Sub, 8, St(XCycle), checked((int)pre));   // (the exits add the run's extra clock from its start)
                        A.Jmp(_bodyL[k]);
                        if (rem != 0) { A.Bind(back); A.AluMI(X64Alu.Add, 4, St(XSteps), rem); S1StepExit(k, X64Why.Budget); }
                    }
                }
                var b = A.Span;
                foreach (var f in _fx)
                {
                    int rs = _rOf[f.K];
                    int v = f.Kind == FxHead ? _rX[f.K] : _rX[rs] - (f.K - rs) - f.Plus - (f.Tgt >= 0 ? _rX[f.Tgt] : 0);
                    if (f.Kind != FxHead && f.Tgt < 0 && v < 0) throw new InvalidOperationException("x64 S1: an exit after the run's native end");
                    if (f.Kind != FxHead && f.Tgt < 0 && v > 0 && S1Mut == 2) v--;   // (planted defect 2)
                    if (v < -128 || v > 127) throw new InvalidOperationException("x64 S1: a budget immediate out of 8 bits");
                    if (v == 0 && f.Kind == FxAdd) { A.Set32(f.Pos, 0x00441F0F); A.Set32(f.Pos + 1, 0x0000441F); }                 // 0F 1F 44 00 00: a 5-byte NOP
                    else if (v == 0) A.Set32(f.Pos + 1, 0x83 | 0x7E << 8 | XSteps << 16);                                            // cmp dword [XSteps], 0
                    else A.Set32(f.Pos + 1, 0x83 | (f.Kind == FxHead ? 0x6E : 0x46) << 8 | XSteps << 16 | (v & 0xff) << 24);
                }
            }
            /// <summary>The native instructions of k's run from k on (what the dispatcher takes from the budget for an entry at k).</summary>
            private int S1RemOf(int k) { if (EntryStub[k]) return 0; int rs = _rOf[k]; return Math.Max(0, _rX[rs] - (k - rs)); }

            /// <summary>The extra clock of k's run before k: the exits add the run's extra clock from its START, so an entry at k (the
            /// dispatcher's, a chain's) takes this off first.</summary>
            private long S1PreOf(int k) => EntryStub[k] ? 0 : S1Sum(_rOf[k], k - 1);

            /// <summary>HOOK (EmitRegion, after the entry table is written): the dispatcher enters at the BODY (it has done the head's
            /// work); the statistics of the region.</summary>
            internal void S1Entries()
            {
                if (Careful) return;
                Interlocked.Increment(ref S1Regions); Interlocked.Add(ref S1Instrs, N);
                Interlocked.Add(ref S1HotBytes, _hotEnd - (4 + 4 * N + 15 & ~15)); Interlocked.Add(ref S1ColdBytes, A.Length - _hotEnd);
                if (!RunsOn) return;
                for (int k = 0; k < N; k++)
                {
                    if (!EntryStub[k]) A.Set32(4 + 4 * k, A.LabelPos(_bodyL[k]));
                    else if (_chainHead != null) _chainHead[k] = BitConverter.ToInt32(A.Span.Slice(4 + 4 * k, 4));
                }
            }
            /// <summary>HOOK (Compile): what the dispatcher needs.</summary>
            internal void S1Info(BlockInfo bi)
            {
                var rem = new byte[N]; var pre = new int[N];
                for (int k = 0; k < N; k++) { rem[k] = (byte)S1RemOf(k); pre[k] = S1Mut == 7 ? 0 : checked((int)S1PreOf(k)); }   // (0: planted defect 7)
                bi.S1Rem = rem; bi.S1Pre = pre; bi.S1Head = _chainHead;
            }
        }
    }
}
