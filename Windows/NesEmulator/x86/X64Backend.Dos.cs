// x64 megasprint wave 3B, lane B1-dos (2026-12-22): LINKING FOR GUESTS WITH A CODE SEGMENT LIMIT (DOS extenders: Quake DOS, FreeDOS
// programs). Everything here is behind X86_X64DOS=<names> (default: nothing; with nothing set no line of this file runs and the
// emitted code is byte-identical). Hooks in other files are marked "// W3B-B1-dos" and listed in reports/B1-dos.md.
//
// THE PROBLEM (reports/S7-breadth.md, measured again in reports/B1-dos.md): lane Flow's chains (X86_X64CHAIN) and lane S4-link's
// re-dispatch (X86_X64LINK) are switched off for a whole native run whenever the CS limit is under 4 GB, because a chain skips the
// one test of Exec1's fetch that can fail there: the CS limit. A DOS extender's code segment always has such a limit, so Quake DOS
// took 0 chains, made 7.5 times as many block runs as the IL back end (which links under a limit), and still paid for publishing.
//
// X86_X64DOS names (comma list; "all" = the parts that won their timed A/B, see the report; "every" = all of them):
//   lim    CHAINS AND LINKS UNDER A CS LIMIT. A chain must not skip a test Exec1 makes before it runs a block from the target.
//          Which tests Exec1's fetch makes of the CS limit depends on X86_ACCFIXMASK (I386.cs: Step1, Peek8, LimNear, LimPage):
//          PLAIN (no part 10, no part 80: the default mask 2F / 12F). On the cached fetch page Step1 tests nothing of the limit
//            (the fast fetch path; a block runs from any address 16+ bytes before the page's end). For another page Peek8
//            translates CS:Ip for one byte: Ip > limit raises #GP; then the page is cached and a block may run. So:
//            - a chain to the SAME page needs no limit test at all (the interpreter makes none);
//            - a chain to ANOTHER page (level 2) tests Ip <= SegLimit[CS] in native code (DosCrossLimit), beside the TLB tag
//              test lane Flow already makes for the same Peek8; a miss leaves to the dispatcher (counted) and Peek8 raises
//              the fault.
//          PART 80 (opt-in, X86_ACCFIXMASK=AF / 1AF). Step1 runs a block only from a page that ends inside the limit (LimPage:
//            Ip + the bytes left on its linear page <= limit; then LimNear is false for every block start on it). So:
//            THE INVARIANT OF A NATIVE RUN: the page native code is running on ends inside the CS limit.
//            - It holds at the dispatcher's entry: Exec1, the IL's JExitLink and lane S4-link's re-dispatch test LimPage
//              before they call Run; FlowChainEnter tests it once more on the live state (DosLimOk) and keeps chaining off
//              for the run when it does not hold (counted; not reached today: a defensive test).
//            - A chain to the SAME page keeps it (same page, same CS: segment registers do not change inside native code).
//            - A chain to ANOTHER page tests it for the target's page in native code (DosCrossLimit: Ip + (4095 - (la & 4095))
//              <= SegLimit[CS], in 64 bits so that an Ip near 4 GB fails).
//          BOTH: lane S4-link's C# lookup (LinkFind) makes the same test for its target (DosLimFind). After a helper the chain
//          state is kept only while the segment registers are the ones of the entry (SegGen: every real change of a segment
//          register moves it); after an interpreter step lane S4-link's resume tests again on the live state. Faults are the
//          interpreter's own: native code never raises one, it leaves before the instruction.
//          Part 10 without part 80 (opt-in, never a default) is not analysed: `lim` is then REFUSED (loud) and chaining stays
//          off under a limit, as before.
//   skip   WHERE CHAINING IS OFF FOR A RUN, PAY NOTHING: FlowChainEnter then publishes nothing and sets no TLB tag (the entry
//          could only be reached by a chain, and no chain is taken under that CS). Without `lim` that is every run under a limit.
//          Without `lim` it also leaves FlowChainEnter before "fc.LastP = 0" (SkipFast): lane S4-link's resume after a step
//          (LinkAfterStep) restores that reset when the run has taken no chain (fix pass, review finding 1; mutant skip-lastp).
//   sr     MOV r32 / r16, Sreg IN NATIVE CODE (DosEmitMovSr): the selector is read from the CPU's pinned SegSel array (lane L7's
//          pin). Was a helper call = a full exit and entry; Quake DOS's timer routine makes 6 per call (12.0 M per 2000 frames).
//   shd    SHLD / SHRD r32, r32, imm8 IN NATIVE CODE (DosEmitInterp; held back by X86_X64DENY=dos-shd, by a kind-level deny of
//          INTERP (k22) and by X86_X64ONLY without kind 22): the decoder has no kind for them (DK_INTERP), so every one
//          was an interpreter step (6.0 M per 2000 frames in Quake DOS). The lazy flag record is written as ShldShrd writes it.
//   sizes  (a tool, no change of code: X86_X64DOS=sizes) machine-code bytes per instruction kind at compile time, printed at exit.
//
// PLANTED MUTANTS (tests only): X86_X64DOSMUT=<name>: sr-reg (the next segment register's selector), shd-d2 (CcDst2 shifted by count,
// not count - 1: a wrong CF), shd-src (another source register); and <name> removes ONE test: lim-cross (the native limit test of a chain to another
// page), lim-find (the C# lookup's), lim-enter (the entry's, part 80 only), lim-gen (the SegGen test after a helper). Each must be caught by
// --x86link test (programs cslim, cslimhot, shdsr); the report says which are (lim-enter and lim-gen guard states that
// today's dispatcher cannot produce).

using System.Runtime.CompilerServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    /// <summary>Lane B1-dos: the SegGen under which the running native run's chain state was set (DosLimOk).</summary>
    private uint _dosSegGen;

    /// <summary>Lane B1-dos's counters for the tools: [0] runs entered under a CS limit with chaining on, [1] with chaining off,
    /// [2] native limit misses (X86_X64COUNT), [3] C# lookup limit misses, [4] chain state dropped after a helper.</summary>
    public static long[] DosStats() => X64Backend.DosStatsNow();

    private sealed unsafe partial class X64Backend
    {
        internal const int DnLimOn = 0, DnLimOff = 1, DnFindMiss = 2, DnGenDrop = 3, DnSkip = 4, DnSkipOn = 5, DnCount = 6;
        internal static readonly long[] DosN = new long[DnCount];
        internal static long[] DosStatsNow() => new[] { DosN[DnLimOn], DosN[DnLimOff], FlowCnt[14], DosN[DnFindMiss], DosN[DnGenDrop] };

        /// <summary>The switches (a class of its own: read at first use).</summary>
        internal static class DosCfg
        {
            internal static readonly string Env = Environment.GetEnvironmentVariable("X86_X64DOS") ?? "";
            private static bool Has(string n) { string l = "," + Env + ","; return Env.Length > 0 && (l.Contains(",every,") || l.Contains(",all,") && n is not "sizes" || l.Contains("," + n + ",")); }
            internal static readonly string Mut = Environment.GetEnvironmentVariable("X86_X64DOSMUT") ?? "";
            internal static readonly bool MCross = Mut == "lim-cross", MFind = Mut == "lim-find", MEnter = Mut == "lim-enter", MGen = Mut == "lim-gen", MSr = Mut == "sr-reg", MShd = Mut == "shd-d2", MShdSrc = Mut == "shd-src", MSkipLastP = Mut == "skip-lastp";
            internal static readonly bool Lim = LimInit();
            internal static readonly bool Skip = Has("skip") && FlowChain != 0;
            /// <summary>skip without lim: FlowChainEnter decides before it reads anything else (X86_X64DOSMUT=skip-slow: the first version, after the table lookup).</summary>
            internal static readonly bool SkipFast = Skip && !Lim && Mut != "skip-slow";
            internal static readonly bool Sizes = Has("sizes");
            /// <summary>sr: MOV r, Sreg native. shd: SHLD / SHRD r32, r32, imm8 native (the decoder gives them no kind: DK_INTERP).</summary>
            internal static readonly bool Sr = Has("sr"), Shd = Has("shd");
            internal static readonly bool Any = Say();
            private static bool LimInit()
            {
                if (!Has("lim")) return false;
                if (FlowChain == 0) { Console.Error.WriteLine("x86 x64 backend: X86_X64DOS=lim REFUSED: it needs lane Flow's table (X86_X64CHAIN=1 or 2); `lim` stays OFF in this process"); return false; }
                if (AccLim && !AccLimX) { Console.Error.WriteLine("x86 x64 backend: X86_X64DOS=lim REFUSED: X86_ACCFIXMASK has part 10 without part 80 (not analysed); chaining stays OFF under a CS limit in this process"); return false; }
                return true;
            }
            private static bool Say()
            {
                if (Env.Length == 0 && Mut.Length == 0) return false;
                Console.Error.WriteLine($"x86 x64 backend: X86_X64DOS=\"{Env}\": lane B1-dos: lim {(Lim ? "ON" : "off")}, skip {(Skip ? "ON" : "off")}, sr {(Sr ? "ON" : "off")}, shd {(Shd ? "ON" : "off")}, sizes {(Sizes ? "ON" : "off")} (X86_X64CHAIN={FlowChain})");
                if (Mut.Length > 0) Console.Error.WriteLine($"x86 x64 backend: X86_X64DOSMUT=\"{Mut}\": lane B1-dos's test \"{Mut}\" is REMOVED ON PURPOSE in this process (a planted mutant)");
                AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Console.Error.WriteLine(DosSummary()); if (Sizes) { Console.Error.WriteLine(DosSizeSummary()); Console.Error.WriteLine(DosStepSummary()); } } catch (Exception) { } };
                return true;
            }
        }

        internal static string DosSummary()
        {
            var n = DosN;
            return $"x86 x64 dos (X86_X64DOS={DosCfg.Env}): native runs entered under a CS limit under 4 GB: with chaining on {n[DnLimOn]}, with chaining off (the entry's page runs past the limit) {n[DnLimOff]}; chains to another page refused by the native limit test (X86_X64COUNT=1 only) {FlowCnt[14]}; C# lookups refused by the limit test {n[DnFindMiss]}; chain state dropped after a helper (segment registers changed) {n[DnGenDrop]}; entries not published because chaining was off for the run (skip) {n[DnSkip]}, a stale last-chained entry of an earlier run cleared when a step resumed such a run (fix pass) {n[DnSkipOn]}; compile time: MOV r, Sreg sites native {DosSrSites} / left to the helper {DosSrHelper} (sr), SHLD / SHRD sites native {DosShdSites} (shd)";
        }

        /// <summary>FlowChainEnter / lane S4-link's resume, under a CS limit below 4 GB: may the run that goes on at Ip
        /// <paramref name="ip"/> chain? True when the page of ip ends inside the CS limit (what Exec1's LimPage tests before it runs
        /// a block). Records the segment generation the answer holds for.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool DosLimOk(I386 cpu, uint ip)
        {
            if (!DosCfg.Lim) return false;
            if (AccLimX && cpu.LimPageX(ip, cpu.SegBase[SEG_CS] + ip) && !DosCfg.MEnter) { DosN[DnLimOff]++; return false; }   // (plain mask: Step1 tests nothing on the cached page)
            cpu._dosSegGen = cpu.SegGen; DosN[DnLimOn]++;
            return true;
        }

        /// <summary>FlowChainResume (after a helper), under a CS limit below 4 GB: the chain state of the run stays only while the
        /// segment registers are the ones DosLimOk saw (no helper of today loads CS: a defensive test).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool DosLimKeep(I386 cpu)
        {
            if (!DosCfg.Lim) return false;
            if (cpu._dosSegGen == cpu.SegGen || DosCfg.MGen) return true;
            DosN[DnGenDrop]++; return false;
        }

        /// <summary>Lane S4-link's LinkFind: true = the target at Ip <paramref name="nextIp"/> (linear <paramref name="la"/>) is on a
        /// page that runs past the CS limit: no link (Exec1 will not run a block from there either: LimPage).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool DosLimFind(I386 cpu, uint nextIp, uint la)
        {
            uint lim = cpu.SegLimit[SEG_CS];
            if (lim == 0xffffffffu || DosCfg.MFind) return false;
            if (AccLimX) { if (!cpu.LimPageX(nextIp, la)) return false; }
            else if (((ulong)la ^ cpu._ifLaddr) < 4096 - 16 || nextIp <= lim) return false;      // (plain mask: the cached page: no test; another page: Peek8's one byte)
            DosN[DnFindMiss]++; return true;
        }

        // ---- sr (X86_X64DOS=sr): MOV r32 / r16, Sreg without leaving native code
        internal static long DosSrSites, DosSrHelper, DosShdSites;
        /// <summary>MOV Ew, Sw with a register destination: the selector from the CPU's pinned SegSel array (lane L7's pin: the
        /// address is a constant of this CPU's code), written as the interpreter's SReg does (32 bits: zero-extended; 16 bits:
        /// the low word only). The memory form, and a CPU without the pin, stay with lane Mem's helper.</summary>
        private static bool DosEmitMovSr(Ctx c)
        {
            var e = c.E; var a = c.A;
            if (e.Mod != 3 || e.Reg > 5 || c.Cpu == null || c.Cpu._old || c.Denied("movsr") || c.Denied("dos-sr")) { Interlocked.Increment(ref DosSrHelper); return EmitMovSr(c); }
            var pin = _fpuPins.GetValue(c.Cpu, MakePin);
            if (pin.Why != null || pin.SelAt == 0) { Interlocked.Increment(ref DosSrHelper); return EmitMovSr(c); }
            int seg = DosCfg.MSr ? (e.Reg + 1) % 6 : e.Reg;
            a.MovRI(8, Ctx.T2, (long)pin.SelAt + 4 * seg);
            if (e.Bits == 32 || DosCfg.Mut == "rv-sr16" /* REV-B1 mutant */) a.MovzxRM(4, Ctx.G(e.Rm), 2, new X64M(Ctx.T2));
            else { a.MovzxRM(4, Ctx.T2, 2, new X64M(Ctx.T2)); a.MovRR(2, Ctx.G(e.Rm), Ctx.T2); }
            Interlocked.Increment(ref DosSrSites);
            return true;
        }

        // ---- shd (X86_X64DOS=shd): SHLD / SHRD r32, r32, imm8 native
        /// <summary>The core's hook for an instruction the decoder has no kind for (DK_INTERP). True = native code was written.
        /// Only 0F A4 / 0F AC with a register destination and an immediate count 1..31, no prefix, 32-bit operands (an x64 region is
        /// 32-bit code), the four bytes on one page. The flag record is the interpreter's (ShldShrd): CcSrc1 = the old destination,
        /// CcDst = the result, CcDst2 = the value shifted by count - 1 (the old destination for count 1), CcOp = SHLD / SHRD,
        /// CcMask = LOGIC. The clock is the core's Cost[k] (1 + the 0F table's cost: what Step1 adds for the same bytes).</summary>
        internal static bool DosEmitInterp(Ctx c)
        {
            var cpu = c.Cpu; var a = c.A;
            if (cpu == null || cpu._old || c.R.C16 /* REV-W4 defect 1: in a 16-bit region 0F A4 / AC is the 16-bit form, the interpreter keeps it */ || c.E.Len != 4 || (c.Pa & 0xfff) > 0xffc || c.Denied("dos-shd")) return false;
            Span<byte> cb = stackalloc byte[4];
            if (!ReachBytes(c.R, c.Pa, 4, cb)) throw new InvalidOperationException("dos-shd: the instruction is not in the region's copy of its code");   // (never from guest RAM: this may be a compiler thread and the guest may have changed the page; counted as an error decline)
            if (PubMutShd) for (int i = 0; i < 4; i++) cb[i] = (byte)cpu.U8(c.Pa + (uint)i);   // HUNT200 hook (I386.JitPub.cs; test only: the old live read)
            if (cb[0] != 0x0f) return false;
            uint b1 = cb[1], mrm = cb[2]; int count = cb[3] & 31;
            if (b1 is not (0xa4 or 0xac) || mrm < 0xc0 || count == 0) return false;
            bool left = b1 == 0xa4;
            int opc = left ? 0x0FA4 : 0x0FAC;
            var x = Ctx.G((int)mrm & 7); var y = Ctx.G(DosCfg.MShdSrc ? (int)(mrm >> 3 & 7) ^ 1 : (int)(mrm >> 3 & 7));
            c.FlagSrc1(32, x);
            if (count == 1 && DosCfg.Mut != "rv-shd1" /* REV-B1 mutant */) c.FlagDst2(32, x);
            else { a.MovRR(4, Ctx.T2, x); a.RR(4, opc, (int)y, (int)Ctx.T2); a.Byte(DosCfg.MShd ? count : count - 1); c.FlagDst2(32, Ctx.T2); }
            a.RR(4, opc, (int)y, (int)x); a.Byte(count);
            if (count == 1 && DosCfg.Mut == "rv-shd1") c.FlagDst2(32, x); c.FlagDst(32, x); c.FlagOp(left ? Cc.SHLD : Cc.SHRD, LOGIC, 32);
            Interlocked.Increment(ref DosShdSites);
            return true;
        }

        // ---- sizes (X86_X64DOS=sizes): bytes of machine code per instruction kind, at compile time
        private static readonly long[] DosSzN = new long[512 * 3], DosSzFpu = new long[64 * 2 * 3];
        internal static long DosSzCold, DosSzHead, DosSzRegions, DosSzTotal;
        internal static void DosSize(in DEntry e, bool mem, int bytes, bool native)
        {
            int i = (e.Kind & 255) + (mem ? 256 : 0);
            lock (DosSzN)
            {
                DosSzN[i * 3] += 1; DosSzN[i * 3 + 1] += bytes; if (!native) DosSzN[i * 3 + 2] += 1;
                if (e.Kind == DK_FPU) { int f = ((e.Op & 7) * 8 + (e.Reg & 7)) * 2 + (mem ? 1 : 0); DosSzFpu[f * 3] += 1; DosSzFpu[f * 3 + 1] += bytes; if (!native) DosSzFpu[f * 3 + 2] += 1; }
            }
        }
        /// <summary>X86_X64DOS=sizes: the interpreter steps a block asked for, by the guest instruction's first three bytes (run time).</summary>
        private static readonly Dictionary<uint, long> DosStepN = new();
        internal static void DosStepCensus(I386 cpu, BlockInfo bi, int k)
        {
            uint pa = bi.R.Pas[k];
            uint key = (uint)bi.R.Ins[k].Kind << 24 | cpu.U8(pa) | cpu.U8(pa + 1) << 8 | cpu.U8(pa + 2) << 16;
            System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(DosStepN, key, out _)++;
        }
        internal static string DosStepSummary()
        {
            var sb = new System.Text.StringBuilder("x86 x64 dos interpreter steps by guest bytes (kind: first three bytes = count):");
            foreach (var kv in DosStepN.OrderByDescending(x => x.Value).Take(24)) sb.Append($" {DkName((int)(kv.Key >> 24))}:{kv.Key & 0xff:X2} {kv.Key >> 8 & 0xff:X2} {kv.Key >> 16 & 0xff:X2}={kv.Value}");
            return sb.ToString();
        }
        internal static string DosSizeSummary()
        {
            var sb = new System.Text.StringBuilder();
            long ins = 0, by = 0;
            for (int i = 0; i < 512; i++) { ins += DosSzN[i * 3]; by += DosSzN[i * 3 + 1]; }
            sb.Append($"x86 x64 dos sizes: regions {DosSzRegions}, instructions {ins}, bytes in instruction bodies {by}, in the cold part (restart stubs, budget leaves) {DosSzCold}, entry tables {DosSzHead}, all {DosSzTotal}; per instruction {(ins > 0 ? (double)DosSzTotal / ins : 0):F1} bytes (bodies {(ins > 0 ? (double)by / ins : 0):F1})\n");
            var rows = new List<(long by, string s)>();
            for (int i = 0; i < 512; i++)
                if (DosSzN[i * 3] != 0) rows.Add((DosSzN[i * 3 + 1], $"  {DkName(i & 255),-8}{(i >= 256 ? " mem" : " reg")}: {DosSzN[i * 3],7} instr, {DosSzN[i * 3 + 1],9} bytes, {(double)DosSzN[i * 3 + 1] / DosSzN[i * 3],6:F1} each, not native {DosSzN[i * 3 + 2]}"));
            rows.Sort((a, b) => b.by.CompareTo(a.by));
            foreach (var r in rows) sb.Append(r.s).Append('\n');
            rows.Clear();
            for (int f = 0; f < 128; f++)
                if (DosSzFpu[f * 3] != 0) rows.Add((DosSzFpu[f * 3 + 1], $"  x87 {0xd8 + (f >> 4):X2} /{(f >> 1) & 7}{((f & 1) != 0 ? " mem" : " reg")}: {DosSzFpu[f * 3],7} instr, {DosSzFpu[f * 3 + 1],9} bytes, {(double)DosSzFpu[f * 3 + 1] / DosSzFpu[f * 3],6:F1} each, not native {DosSzFpu[f * 3 + 2]}"));
            rows.Sort((a, b) => b.by.CompareTo(a.by));
            foreach (var r in rows) sb.Append(r.s).Append('\n');
            return sb.ToString();
        }

        internal sealed partial class Ctx
        {
            /// <summary>EMITTER HOOK (FlowLeaveDynOrSites, a chain to another page; X86_X64DOS=lim): T3 = the target's linear address,
            /// <paramref name="nextIp"/> its Ip. Jumps to <paramref name="miss"/> when Exec1 would not run a block there for the CS
            /// limit: plain mask: Ip &gt; SegLimit[CS] (Peek8's one-byte test); part 80: the target's page runs past the limit,
            /// Ip + (4095 - (la &amp; 4095)) &gt; SegLimit[CS] in 64 bits (as LimPageX). Clobbers T1, T2 and the host flags.</summary>
            internal void DosCrossLimit(X64R nextIp, int miss)
            {
                if (DosCfg.MCross) return;
                if (!AccLimX)
                {
                    A.MovRI64(T2, FlowCsLimitAt(Cpu!));
                    A.AluRM(X64Alu.Cmp, 4, nextIp, new X64M(T2)); A.Jcc(X64Cc.A, miss);
                    return;
                }
                A.MovRR(4, T1, T3); A.AluRI(X64Alu.Or, 4, T1, 4095); A.AluRR(X64Alu.Sub, 4, T1, T3);    // the bytes left on the page after la
                A.MovRR(4, T2, nextIp); A.AluRR(X64Alu.Add, DosCfg.Mut == "rv-cross32" ? 4 : 8, T1, T2);   /* REV-B1 mutant */                                    // the Ip of the page's last byte (64 bits)
                A.MovRI64(T2, FlowCsLimitAt(Cpu!)); A.MovRM(4, T2, new X64M(T2));
                A.AluRR(X64Alu.Cmp, 8, T1, T2); A.Jcc(X64Cc.A, miss);
            }
        }
    }
}
