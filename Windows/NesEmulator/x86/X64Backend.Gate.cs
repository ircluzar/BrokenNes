// S200 row 3, lane GATE200 (2026-12-24): SPEC GATES. Native chains between blocks of DIFFERENT segment specialisations.
// X86_X64GATE=1 (default off: with it unset no line of this file runs and the emitted code is byte-identical). Needs lane Flow's
// table (X86_X64CHAIN) and the live-segment record (X86_X64LIVESEG=1), else it is refused, loudly.
//
// WHAT IS LEFT TODAY. Lane Flow's chain key holds the id of the block's segment-specialisation values, so a block that uses DS
// and SS never chains to one that uses SS only: the edge leaves to the dispatcher, which finds the target in the same table from
// C# and tests its segments (lane S4-link's `run`: LinkFind + LinkSpecOk). Measured (P200 test T0): 6.66 M such re-dispatches per
// 2000 frames at 81 ns in StarCraft, 11.17 M at 65 ns in Age of Empires.
//
// THE GATE. One small native routine per distinct specialisation (FlowSpecId: a few dozen), made when a block of that
// specialisation is first published in a chain table. It tests on the CPU's live-segment record (lane Mem's XSeg) exactly what
// Run's prologue tests through JSSameLive: for each segment of the mask the usable bit (JSegOk), the base, the span and lo; and
// the stack mask. Returns with the host flag ZF set when all hold.
// THE CHAIN. A chain site compares the whole key first, as before (same address, paging mode and specialisation: nothing new on
// that path). Only on a key miss it calls the lane's stub, which accepts the entry when it is a block at the wanted address and
// paging mode (the low 33 bits of the key), of the generation of now (XGwGen, as the site itself tests on a key hit), and its
// specialisation holds: id 0 (no specialisation: Run tests nothing for such a block) or the id's gate says so.
//
// WHY IT IS EXACT. A chain is "what Exec1 + JitTry + Run's prologue would do next". For a target of another specialisation the
// only test the key compare stood for is Run's segment test of the TARGET, on the CPU's segments of now. The record holds
// JSegOk / base / span / lo of every segment and the stack mask as MemSegSync computed them at the last sync, and the
// dispatcher syncs before every native entry, after every helper and after every resumed step (ReachSync). Segment registers,
// CR0.PE, EFLAGS.VM and the stack mask do not change inside native code (segment loads are helpers or interpreter steps), so
// the record is the CPU's state whenever a chain site runs, and the gate's answer is JSSameLive's. Everything else (budget,
// table, generation, the page / TLB tag for another page, XIpD, XBlk) is lane Flow's code, unchanged and shared by both paths.
// Unlike the dead X86_X64LINK=anyspec there is NO work at a sync and NONE when a segment changes: the gate reads the record
// only when a chain between different specialisations is actually taken.
//
// No record (XSeg = 0), an id at or above GateCap, or a gate that could not be installed: the stub says no and the edge leaves to
// the dispatcher as today (counted with X86_X64COUNT; never an interpreter fallback: `run` re-dispatches it in C#).
//
// PLANTED ERRORS (tests only), X86_X64GATEMUT=<name>: ok (the gate skips the usable bits), spm (skips the stack mask), seg (skips
// the last segment of the mask), base (skips every base compare), gen (the stub skips the generation compare), any (the stub
// never calls the gate: every specialisation passes), norec (the gate does not test for a missing record: it reads address 0+).
//
// Hooks in other files are marked "// GATE200": 3 in X64Backend.Flow.cs (FlowChainEnter, FlowChainStatic, FlowLeaveDynOrSites).

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    private sealed unsafe partial class X64Backend
    {
        internal const int GateCap = 1024;
        /// <summary>X86_X64GATE=1: spec gates on (see the file header). Read after FlowChain and LiveSegOn (a class of its own).</summary>
        internal static class GateCfg
        {
            internal static readonly string Mut = Environment.GetEnvironmentVariable("X86_X64GATEMUT") ?? "";
            internal static readonly string[] MutNames = { "ok", "spm", "seg", "base", "gen", "any", "norec" };
            internal static readonly bool On = Say();
            private static bool Say()
            {
                string? v = Environment.GetEnvironmentVariable("X86_X64GATE");
                if (v is null or "" or "0")
                {
                    if (Mut.Length > 0) Console.Error.WriteLine($"x86 x64 backend: X86_X64GATEMUT=\"{Mut}\" without X86_X64GATE=1: NOTHING is changed in this process");
                    return false;
                }
                if (v != "1") throw new InvalidOperationException($"X86_X64GATE: unknown value '{v}' (1)");
                if (FlowChain == 0 || !LiveSegOn)
                {
                    Console.Error.WriteLine($"x86 x64 backend: X86_X64GATE=1 REFUSED: it needs lane Flow's table (X86_X64CHAIN=1 or 2; now {FlowChain}) and the live-segment record (X86_X64LIVESEG=1; now {(LiveSegOn ? "1" : "off")}); spec gates stay OFF in this process");
                    return false;
                }
                Console.Error.WriteLine("x86 x64 backend: X86_X64GATE=1: native chains between blocks of different segment specialisations (spec gates, S200 row 3)");
                if (Mut.Length > 0 && Array.IndexOf(MutNames, Mut) < 0) Console.Error.WriteLine($"x86 x64 backend: X86_X64GATEMUT=\"{Mut}\" is NOT a planted error of the gates (known: {string.Join(" ", MutNames)}): NOTHING is changed in this process");
                else if (Mut.Length > 0) Console.Error.WriteLine($"*** x86 x64 backend: X86_X64GATEMUT=\"{Mut}\": the gates' test \"{Mut}\" is REMOVED ON PURPOSE in this process (a planted error): results may be WRONG by design ***");
                AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Console.Error.WriteLine(GateSummary()); } catch (Exception) { } };
                return true;
            }
        }

        /// <summary>Native counters (X86_X64COUNT; the stub increments them): [0] chains taken to a block without a specialisation,
        /// [1] chains taken through a gate, [2] the gate said no, [3] no gate for the id (over GateCap, or not installed).
        /// C# side: gates made, ids over the cap, gates that could not be installed, chain sites compiled with a gate call.</summary>
        internal static readonly long* GateCnt = (long*)NativeMemory.AllocZeroed(8 * sizeof(long));
        internal static long GateMade, GateOver, GateNoInstall, GateSites, GateBytes;
        internal static string GateSummary() =>
            $"x86 x64 gate (X86_X64GATE=1): gates made {Interlocked.Read(ref GateMade)} ({Interlocked.Read(ref GateBytes)} bytes), specialisation ids at or over {GateCap} (no gate: the edge leaves) {Interlocked.Read(ref GateOver)}, gates not installed {Interlocked.Read(ref GateNoInstall)}, chain sites with a gate call {Interlocked.Read(ref GateSites)}"
            + (CountOn ? $"; key misses resolved natively: chained to a block without a specialisation {GateCnt[0]}, chained through a gate {GateCnt[1]}; not chained: the gate said no {GateCnt[2]}, no gate for the id {GateCnt[3]} (another address {FlowCnt[10]} and older generation {FlowCnt[11]} are on the flow line)" : " (X86_X64COUNT=1 for the run-time counts)");

        /// <summary>This back end's gate addresses by specialisation id (native: the stub reads it), the two stubs, and a lock for both.</summary>
        private nint* _gateTab; private nint _gateStubT2, _gateStubT3; private readonly object _gateLock = new();
        private nint* GateTab()
        {
            if (_gateTab != null) return _gateTab;
            lock (_gateLock) { if (_gateTab == null) _gateTab = (nint*)NativeMemory.AllocZeroed((nuint)GateCap * (nuint)sizeof(nint)); }
            return _gateTab;
        }

        /// <summary>DISPATCHER HOOK (FlowChainEnter, when it writes a table entry): the gate of this block's specialisation exists.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void GateEnsure(SegSpec? sp, int id)
        {
            if (id == 0 || sp == null) return;
            if (id >= GateCap) { Interlocked.Increment(ref GateOver); return; }
            nint* tab = GateTab();
            if (tab[id] != 0) return;
            lock (_gateLock)
            {
                if (tab[id] != 0) return;
                var a = new X64Asm();
                const X64R r = X64Map.T2, t = X64Map.T3;
                int no = a.NewLabel(), fail = a.NewLabel();
                string m = GateCfg.Mut;
                a.MovRM(8, r, new X64M(X64Map.State, XSeg));
                if (m != "norec") { a.TestRR(8, r, r); a.Jcc(X64Cc.E, fail); }                     // (no record: the dispatcher did not sync)
                if (m != "ok") { a.MovRM(4, t, new X64M(r, SrOk)); a.NotR(4, t); a.TestRI(4, t, sp.Mask & 63); a.Jcc(X64Cc.NE, no); }   // every segment of the mask usable (JSegOk)
                if (m != "spm") { a.AluMI(X64Alu.Cmp, 4, new X64M(r, SrSpm), unchecked((int)sp.Spm)); a.Jcc(X64Cc.NE, no); }             // the stack mask
                int last = -1; for (int s = 0; s < 6; s++) if ((sp.Mask >> s & 1) != 0) last = s;
                for (int s = 0; s < 6; s++)
                {
                    if ((sp.Mask >> s & 1) == 0 || m == "seg" && s == last) continue;
                    if (m != "base") { a.AluMI(X64Alu.Cmp, 4, new X64M(r, SrBase + 4 * s), unchecked((int)sp.Base[s])); a.Jcc(X64Cc.NE, no); }
                    a.AluMI(X64Alu.Cmp, 4, new X64M(r, SrSpan + 4 * s), unchecked((int)sp.Span[s])); a.Jcc(X64Cc.NE, no);
                    a.AluMI(X64Alu.Cmp, 4, new X64M(r, SrLo + 4 * s), unchecked((int)sp.Lo[s])); a.Jcc(X64Cc.NE, no);
                }
                a.AluRR(X64Alu.Cmp, 4, r, r);                                                       // ZF = 1: it holds
                a.Bind(no); a.Ret();
                a.Bind(fail); a.TestRR(8, X64R.RSP, X64R.RSP); a.Ret();                            // ZF = 0
                nint at = _rt!.Install(a, out string? why);
                if (at == 0)
                {
                    if (Interlocked.Increment(ref GateNoInstall) <= 4) Console.Error.WriteLine($"x86 x64 gate: the gate of specialisation {id} could not be installed ({why}): edges to its blocks leave to the dispatcher (counted)");
                    return;
                }
                Interlocked.Increment(ref GateMade); Interlocked.Add(ref GateBytes, a.Length);
                Volatile.Write(ref tab[id], at);
            }
        }

        /// <summary>
        /// The stub a chain site calls on a key miss. In: T1 = the table entry, <paramref name="key"/> (T2 or T3) = the wanted key.
        /// Out: ZF set = the entry is a block at the wanted address and paging mode, valid at the generation of now, whose
        /// specialisation holds (the site chains to it); ZF clear = no (the site leaves). Clobbers T2, T3 and the host flags; keeps T0, T1.
        /// </summary>
        private nint GateStub(X64R key)
        {
            ref nint slot = ref (key == X64Map.T2 ? ref _gateStubT2 : ref _gateStubT3);
            if (slot != 0) return slot;
            lock (_gateLock)
            {
                if (slot != 0) return slot;
                X64R k = key, s = key == X64Map.T2 ? X64Map.T3 : X64Map.T2; const X64R e = X64Map.T1;
                var a = new X64Asm();
                int other = a.NewLabel(), gen = a.NewLabel(), nogate = a.NewLabel(), id0 = a.NewLabel();
                void Cnt(long* p) { if (CountOn) { a.MovRI64(k, (long)p); a.IncM(8, new X64M(k)); } }
                void No() { a.TestRR(8, X64R.RSP, X64R.RSP); a.Ret(); }
                a.AluRM(X64Alu.Xor, 8, k, new X64M(e)); a.ShiftRI(X64Sh.Shl, 8, k, 31); a.Jcc(X64Cc.NE, other);   // bits 0..32 of the two keys: the address and the paging bit
                if (GateCfg.Mut != "gen") { a.MovRM(8, s, new X64M(X64Map.State, XGwGen)); a.AluMR(X64Alu.Cmp, 8, new X64M(e, 8), s); a.Jcc(X64Cc.NE, gen); }
                a.MovRM(8, s, new X64M(e)); a.ShiftRI(X64Sh.Shr, 8, s, 33); a.Jcc(X64Cc.E, id0);     // the entry's specialisation id; 0: Run tests nothing
                if (GateCfg.Mut == "any") a.Jmp(id0);
                a.AluRI(X64Alu.Cmp, 8, s, GateCap); a.Jcc(X64Cc.AE, nogate);
                a.MovRI64(k, (long)GateTab()); a.MovRM(8, s, new X64M(k, s, 8, 0)); a.TestRR(8, s, s); a.Jcc(X64Cc.E, nogate);
                if (!CountOn) a.JmpR(s);                                                              // the gate returns to the site with its answer
                else
                {
                    int said = a.NewLabel();
                    a.CallR(s); a.Jcc(X64Cc.NE, said);
                    Cnt(GateCnt + 1); a.AluRR(X64Alu.Cmp, 4, s, s); a.Ret();
                    a.Bind(said); Cnt(GateCnt + 2); No();
                }
                a.Bind(id0); Cnt(GateCnt + 0); a.AluRR(X64Alu.Cmp, 4, s, s); a.Ret();
                a.Bind(nogate); Cnt(GateCnt + 3); No();
                a.Bind(other); Cnt(FlowCnt + 10); No();
                a.Bind(gen); Cnt(FlowCnt + 11); No();
                nint at = _rt!.Install(a, out string? why);
                if (at == 0) throw new InvalidOperationException("x64 gate: the stub could not be installed: " + why);
                Interlocked.Add(ref GateBytes, a.Length);
                return slot = at;
            }
        }

        internal sealed partial class Ctx
        {
            /// <summary>EMITTER HOOK (lane Flow's two chain emitters, at their key-miss label): T1 = the table entry, <paramref name="key"/> =
            /// the wanted key (the compare just missed). Jumps to <paramref name="go"/> (the site's own code for a hit: the new XIpD,
            /// XBlk, the jump) when the entry is the wanted block under another specialisation that holds; else falls through.</summary>
            internal void GateMiss(X64R key, int go)
            {
                A.CallTo(Be.GateStub(key));
                A.Jcc(X64Cc.E, go);
                Interlocked.Increment(ref GateSites);
            }
        }
    }
}
