// x64 megasprint, lane REFILL (2026-12-25; reports/REFILL.md). Two switches, both default OFF (off = the code and the exits as before):
//
//   X86_X64REFILL=1    a native memory access whose TLB tag is missing leaves with its linear address. The dispatcher fills the entry
//                      with the interpreter's own TranslateLpgno and enters the SAME instruction again, instead of interpreting it.
//                      This is not a TLB that keeps entries longer: the same walk, the same slot, the same replaced entry, at the same
//                      point of the guest's program as today's interpreter step.
//   X86_X64LINEMARK=1  (with X86_M7CPG=1, X86_X64LINK=... as BEST6) a store to a page that ever held code: X86_M7CPG=1 gives such a page no write tag, so
//                      every store to it was an interpreter step. Now the write tag's slot keeps "page | CpgCode" (X86_M7CPG=2's mark, which no
//                      reader takes for a hit), and the miss path tests the dirty bit and the code marks of the store's own lines
//                      natively. X86_M7CPG=2 had about 95 bytes of stub per store site; here a site has a short stub and shares one routine per
//                      region and shape. A store to a marked line goes to the interpreter exactly as before.
//
// WHY A RETRY IS EXACT. Nothing of the instruction was done before the guard failed (contract 2), and the clock and the budget are counted at
// its end. RefillTry says no BEFORE it changes anything whenever the interpreter's step could do more, less, or something else in another
// order than "translate this one access" (the RfNo list): then the step runs as today.
//   Split / Lo     a page crossing; an expand-down segment's page under 64 KB (the limit fault)
//   Fetch          the step would have to translate the instruction's own page first (within 16 bytes of its end, or not the cached page)
//   Had            the tag is there: another guard failed (the dirty bit, a marked code line)
//   Evict          an instruction's SECOND access that would replace a live entry: it may be the one its first access used
//   Order          a second access whose walk would set an accessed or dirty bit: the first access is a load done BEFORE that, and it may read
//                  that very page-table word (PUSH [the stack page's PTE]); a retry would load it after
//   Absent / Fault the walk or the rights fault: the interpreter raises it
//   PtCode         compiled code on the page tables' own lines (setting an accessed bit there moves the code generation)
//   Device / Code  not plain RAM; a store to a code page without X86_X64LINEMARK
//   Fpu            an x87 / MMX form that would fault before its access (#NM, a pending exception), and every x87 store
// WHO DOES NOT ASK (2026-12-25, after REV-REFILL: Quake II on the Voodoo had 27.4 million refused tries in 2000 frames). An x87 store gets no
// descriptor (always refused, known at compile time); an instruction refused as Device RfStopAt times with no refill between stops asking for
// the life of its block (BlockInfo.RfDev). Both then take the exit and the interpreter step of the switch off, whatever they touch later:
// a refusal is always exact, so asking less can not change a result. X86_X64REFILLSTOP=n: another limit; 0 = as before (asks for ever, x87 stores too).
// SEAM FOR LANE FORMS7 (X86_X64SLOWH: helpers 224 / 225 do a slow-memory MOV or x87 form without an interpreter step). A refused try, and one
// that is no longer made, goes on to the helper Ctx.RfSlowId names for the instruction: the dispatcher takes its own XC_HELPER case with
// BlockInfo.RfSlow's return address, with no extra trip through native code. Without FORMS7 RfSlowId says 0 and nothing changes.
// The join: reports/REFILL.md, "Join with FORMS7".
// An instruction with two accesses comes back at most twice: the second one never evicts, so the first stays filled.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    private sealed unsafe partial class X64Backend
    {
        internal static readonly bool RefillOn = Environment.GetEnvironmentVariable("X86_X64REFILL") is "1" or "1,count" && !GuardForce && !RunsOn;
        /// <summary>X86_X64REFILL=1,count: refusals by site and instructions that no longer ask are counted (slower: not for timing).</summary>
        internal static readonly bool RfCount = RefillOn && Environment.GetEnvironmentVariable("X86_X64REFILL") == "1,count";
        internal static readonly int RfStopAt = int.TryParse(Environment.GetEnvironmentVariable("X86_X64REFILLSTOP"), out int rs) && rs is >= 0 and < 256 ? rs == 0 ? int.MaxValue : rs : 16;
        internal static long RfStopped, RfStopSites;
        private static readonly Dictionary<(RfNo, uint, int), long> _rfBySite = new();
        internal sealed partial class BlockInfo { /// <summary>Per instruction: Device refusals since its last refill (up to RfStopAt).</summary>
            public byte[]? RfDev;
            /// <summary>Per instruction: where the code goes on after a slow-memory helper (offset from Native) | helper id &lt;&lt; 32; 0 = none.</summary>
            public ulong[]? RfSlow; }
        internal static readonly bool LineOn = LineMark && !GuardForce && !RunsOn;
        /// <summary>X86_X64LINEMARK=1,count: CpgRun is counted (write-tag hits, misses on a writable code page, of them stayed native).</summary>
        internal static readonly bool LineCount = LineOn && Environment.GetEnvironmentVariable("X86_X64LINEMARK") == "1,count";
        /// <summary>X86_X64REFILLMUT=n (TEST ONLY): one planted error. Refill: 1 the walk runs at CPL 0, 2 a store's refill leaves the dirty bit
        /// clear, 3 the accessed bits are not set, 4 a second access may evict, 5 the x87 / MMX fault tests are left out, 6 the retry skips the
        /// instruction, 7 a store is refilled as a read and its write tag set by hand (no rights test), 8 the
        /// Order rule is left out, 9 the Fetch rule is left out, 17 an instruction that stopped asking is not interpreted either, 18 an x87 store without a
        /// descriptor has no guard. The seams of join W7: 19 a refused try that goes on to FORMS7's slow-memory helper skips the helper, 20 a retry costs a step (so
        /// the extra step of a native MOV SS before it is lost). Line mark: 10 no line test, 11 only the first byte's line,
        /// 12 no dirty-bit test, 13 the first byte's page is compared, 14 EAX is not put back, 15 a failed test goes on as if it had passed, 16 the 64 KB-and-up sites
        /// test the all-pages half.</summary>
        internal static readonly int RfMutant = RfMutSay();
        private static int RfMutSay()
        {
            if (!int.TryParse(Environment.GetEnvironmentVariable("X86_X64REFILLMUT"), out int m) || m == 0) return 0;
            Console.Error.WriteLine($"*** x86 x64 backend: X86_X64REFILLMUT={m}: a PLANTED ERROR is active (test only): results are WRONG by design ***"); return m;
        }

        internal enum RfNo { Off = 0, Fetch, Split, Lo, Fpu, Had, Evict, Order, Absent, PtCode, Fault, Device, Code, After, Count }
        /// <summary>Refusals by reason; refills by kind of instruction (the CPU's thread).</summary>
        internal static readonly long[] RfRefused = new long[(int)RfNo.Count], RfDone = new long[256];
        internal static long RfSites, LmSites;

        internal static string RefillSummary()
        {
            if (!RefillOn && !LineOn) return "";
            long done = 0; for (int i = 0; i < 256; i++) done += RfDone[i];
            var sb = new System.Text.StringBuilder($"x86 x64 refill: X86_X64REFILL={(RefillOn ? 1 : 0)}: {Interlocked.Read(ref RfSites)} sites, refilled and retried {done}; refused:");
            for (int i = 0; i < (int)RfNo.Count; i++) if (RfRefused[i] != 0) sb.Append($" {(RfNo)i}={RfRefused[i]}");
            sb.Append($"; X86_X64LINEMARK={(LineOn ? 1 : 0)}: {Interlocked.Read(ref LmSites)} store sites, marked tags set {CpgSets}, by a new code page {CpgMarks}");
            if (LineCount) sb.Append($", misses on a writable code page {CpgRun[1]}, stayed native {CpgRun[2]}");
            if (RfCount)
            {
                sb.Append($"; stopped asking: {RfStopSites} instructions, {RfStopped} tries saved; refusing sites (reason, linear Ip, kind): {_rfBySite.Count}, the first:");
                foreach (var (k, v) in _rfBySite.OrderByDescending(x => x.Value).Take(24)) sb.Append($" {k.Item1}@{k.Item2:X8}/{DkName(k.Item3)}={v}");
                foreach (var g in _rfBySite.GroupBy(x => (x.Key.Item1, x.Key.Item3)).OrderByDescending(x => x.Sum(y => y.Value)).Take(12)) sb.Append($"; {g.Key.Item1}/{DkName(g.Key.Item2)}: {g.Count()} sites, {g.Sum(y => y.Value)}");
            }
            sb.Append("; refills by kind:");
            foreach (var (k, v) in Enumerable.Range(0, 256).Select(k => (k, v: RfDone[k])).Where(x => x.v > 0).OrderByDescending(x => x.v)) sb.Append($" {DkName(k)}={v}");
            return sb.ToString();
        }

        // the descriptor in bits 24..30 of a restart's second exit argument: log2(bytes) | write << 3 | 64 KB-and-up tags << 4 | second access << 5 | 40h
        private static uint RfDesc(int bytes, bool write, bool hi, bool second) =>
            System.Numerics.BitOperations.IsPow2(bytes) ? (uint)System.Numerics.BitOperations.Log2((uint)bytes) | (write ? 8u : 0) | (hi ? 16u : 0) | (second ? 32u : 0) | 64u : 0;

        private static bool RfSay(RfNo why) { RfRefused[(int)why]++; return false; }

        /// <summary>DISPATCHER HOOK (Run, XC_STEP, reason MemSlow, a descriptor in the exit argument): fill the TLB entry of this access as the
        /// interpreter's step would. True: enter instruction <paramref name="k"/> again. False: nothing was changed, interpret it.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool RefillAsk(I386 cpu, BlockInfo bi, int k, uint ip, uint la, uint d)
        {   // X86_X64REFILL=1,count
            long[] was = (long[])RfRefused.Clone(); bool r = RefillTry(cpu, bi, k, ip, la, d);
            if (!r) for (int i = 0; i < was.Length; i++) if (RfRefused[i] != was[i]) { var key = ((RfNo)i, cpu.SegBase[SEG_CS] + ip, (int)bi.R.Ins[k].Kind); _rfBySite.TryGetValue(key, out long n); _rfBySite[key] = n + 1; }
            return r;
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool RfDevice(BlockInfo bi, int k)
        {
            if (RfStopAt != int.MaxValue) { byte[] v = bi.RfDev ??= new byte[bi.Entry.Length]; if (++v[k] >= RfStopAt) RfStopSites++; }
            return RfSay(RfNo.Device);
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RfSeamMut(byte* h)
        {   // TEST ONLY (planted errors of join W7)
            if (RfMutant == 20) *(int*)(h + XSteps) -= 1;
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool RefillTry(I386 cpu, BlockInfo bi, int k, uint ip, uint la, uint d)
        {
            int bytes = 1 << (int)(d & 7); bool wr = (d & 8) != 0, hi = (d & 16) != 0;
            if ((cpu.Cr0 & CR0_PG) == 0 || cpu._dbData || !bi.R.Pg) return RfSay(RfNo.Off);
            if ((((ulong)(cpu.SegBase[SEG_CS] + ip) ^ cpu._ifLaddr) >= 4096 - 16 || cpu.LimNear(ip)) && RfMutant != 9) return RfSay(RfNo.Fetch);
            if ((la & 0xfff) + (uint)bytes > 0x1000) return RfSay(RfNo.Split);
            uint lp = la >> 12;
            if (hi && lp < LoPages) return RfSay(RfNo.Lo);
            int kind = bi.R.Ins[k].Kind;
            if (kind is DK_FPU or DK_MMX && RfMutant != 5 && (kind == DK_FPU && (wr || bytes > 8) || (cpu.Cr0 & 0xc) != 0 || (cpu._fsw & FSW_ES) != 0)) return RfSay(RfNo.Fpu);
            int e = TlbIdx(lp), cpl = RfMutant == 1 ? 0 : cpu.Cpl, tg = (cpl == 3 ? 2 * TlbSize : 0) + (wr ? TlbSize : 0) + (hi ? 4 * TlbSize : 0) + e;
            uint t = cpu._tlbTag[tg];
            if (t == lp || t == (lp | CpgCode)) return RfSay(RfNo.Had);
            uint pa; int lk;
            if (cpu._tlbLpgno[e] != lp)
            {
                if ((d & 32) != 0 && cpu._tlbLpgno[e] != 0xffffffff && RfMutant != 4) return RfSay(RfNo.Evict);
                uint pdeAt = (cpu.Cr3 & ~0xfffu) + (lp >> 10) * 4, pde = cpu.PRead32Safe(pdeAt);
                if ((pde & 1) == 0) return RfSay(RfNo.Absent);
                uint pteAt = (pde & ~0xfffu) + (lp & 1023) * 4, pte = cpu.PRead32Safe(pteAt);
                if ((pte & 1) == 0) return RfSay(RfNo.Absent);
                if ((cpu._codeMark[pdeAt >> 6] | cpu._codeMark[pteAt >> 6]) != 0) return RfSay(RfNo.PtCode);
                if ((d & 32) != 0 && ((pde & pte & 0x20) == 0 || wr && (pte & 0x40) == 0) && RfMutant != 8) return RfSay(RfNo.Order);
                pa = pte & ~0xfffu | la & 0xfff;
                lk = ((cpu.Cr0 & CR0_WP) != 0 ? 4 : 0) + (int)((pte & pde) >> 1 & 3);
            }
            else
            {
                pa = cpu._tlbXaddr[e] ^ la; lk = cpu._tlbLookup[e];
                if (wr && cpu._codeMark[(uint)cpu._tlbPpte[e] >> 6] != 0) return RfSay(RfNo.PtCode);
                if (wr && (d & 32) != 0 && (cpu.Mem[(uint)cpu._tlbPpte[e]] & 0x40) == 0 && RfMutant != 8) return RfSay(RfNo.Order);
            }
            if (PteLookup[lk * 4 + (cpl == 3 ? 2 : 0) + (wr && RfMutant != 7 ? 1 : 0)] != 0) return RfSay(RfNo.Fault);
            if (!cpu.M8RamPg(pa)) return RfDevice(bi, k);
            if (wr && M7Cpg && !CpgKeep && cpu._pgCode[pa >> 12] != 0) return RfSay(RfNo.Code);
            if (RfMutant is 2 or 3 or 7) RefillMut(cpu, wr, lp, la, cpl, e, tg);
            else cpu.TranslateLpgno(wr ? 3 : 1, lp, la, cpl, out _);
            t = cpu._tlbTag[tg];
            if (t != lp && t != (lp | CpgCode)) return RfSay(RfNo.After);   // (only filled entries were changed: the step finds them)
            RfDone[kind]++;
            if (bi.RfDev is { } rv) rv[k] = 0;
            return true;
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RefillMut(I386 cpu, bool wr, uint lp, uint la, int cpl, int e, int tg)
        {
            if (RfMutant == 3 && cpu._tlbLpgno[e] != lp)
            {
                uint pdeAt = (cpu.Cr3 & ~0xfffu) + (lp >> 10) * 4, pteAt = (cpu.PRead32Safe(pdeAt) & ~0xfffu) + (lp & 1023) * 4; byte a = cpu.Mem[pdeAt], b = cpu.Mem[pteAt];
                cpu.TranslateLpgno(wr ? 3 : 1, lp, la, cpl, out _); cpu.Mem[pdeAt] = a; cpu.Mem[pteAt] = (byte)(b | (wr ? 0x40 : 0)); return;
            }
            if (RfMutant is 2 or 7 && wr) { cpu.TranslateLpgno(1, lp, la, cpl, out _); cpu._tlbTag[tg] = lp; if (RfMutant == 7) cpu.Mem[cpu._tlbPpte[e]] |= 0x40; return; }
            cpu.TranslateLpgno(wr ? 3 : 1, lp, la, cpl, out _);
        }

        internal sealed partial class Ctx
        {
            private int _rfK = -1, _rfN;   // the instruction whose accesses are counted, and how many it has had
            private Dictionary<(int Bytes, bool Hi), int>? _lmStub;

            /// <summary>EMITTER HOOK (lane Mem's MemAtCore, at every access): is this the instruction's second (or later) access?</summary>
            private bool RfSecond() { if (_rfK != K) { _rfK = K; _rfN = 0; } return _rfN++ > 0; }

            /// <summary>EMITTER HOOK (MemAtCore, paging on, right after the tag compare: T3 = the linear address, T1 = the last byte's page, T2 =
            /// the slot): the branch taken when the tag is missing. Returns the label a store comes back to with T3 = the physical address and
            /// every test of a store passed, or -1. The stubs are entries of the core's Cold list, so a given-up instruction drops them.</summary>
            internal int RfMiss(int bytes, bool write, bool hi, bool second)
            {
                uint d = RefillOn ? RfDesc(bytes, write, hi, second) : 0;
                bool line = write && LineOn;
                if (write && RfStopAt != int.MaxValue && R.Ins[K].Kind == DK_FPU) { d = 0; if (RfMutant == 18) return -1; }   // (always refused)
                if (!line && d == 0) { GuardJcc(X64Cc.NE, X64Why.MemSlow); return -1; }
                int miss = A.NewLabel(), join = line ? A.NewLabel() : -1;
                A.Jcc(X64Cc.NE, miss);
                if (d != 0) Interlocked.Increment(ref RfSites);
                if (line) { Interlocked.Increment(ref LmSites); Cold.Add((miss, K, X64Why.MemSlow, (uint)join << 14 | (hi ? 1u << 13 : 0) | (uint)(bytes - 1) << 7 | d, 3)); }
                else Cold.Add((miss, K, X64Why.MemSlow, d, 2));
                if (line && LineCount) { A.MovRI64(T1, (long)CpgRun); A.IncM(8, new X64M(T1)); }   // (a write-tag hit; T1 is loaded again below)
                return join;
            }

            /// <summary>SEAM FOR LANE FORMS7: the whole-instruction helper that takes instruction k when its memory access can not stay native; 0 = the interpreter step.</summary>
            private int RfSlowId(int k) => FormsSlowId(k, X64Why.MemSlow, out _);
            internal ulong[]? RfSlow;
            /// <summary>The code behind a slow-memory helper: the next instruction of the region, or out (as c.Helper and FORMS7's stub go on).</summary>
            private void RfSlowAfter(int k)
            {
                uint pa = R.Pas[k], pe = pa + R.Ins[k].Len;
                if (Index.TryGetValue(pe, out int j) && (pe >> 12) == (pa >> 12) && D[j] == D[k] && (j == k + 1 || Join[j])) A.Jmp(B[j]);
                else { A.MovRI(4, X64Map.ExitArg0, pa + D[k]); A.MovRI(4, X64Map.ExitArg1, pe + D[k]); A.MovRI(4, X64Map.ExitCode, XC_LEAVE); A.JmpTo(Rt.ExitStub); }
            }
            /// <summary>EMITTER HOOK (EmitRegion's cold loop, entries of kind 2 and 3; the label is bound).</summary>
            internal void RfCold(int k, int kind, uint v)
            {
                uint d = v & 0x7f;
                if (kind == 3)
                {
                    int bytes = (int)(v >> 7 & 63) + 1, join = (int)(v >> 14); bool hi = (v >> 13 & 1) != 0;
                    _lmStub ??= new();
                    if (!_lmStub.TryGetValue((bytes, hi), out int stub)) _lmStub[(bytes, hi)] = stub = A.NewLabel();
                    int ret = A.NewLabel();
                    A.LeaRip(T1, ret); A.Jmp(stub);
                    A.Bind(ret); A.Jmp(join);           // passed: 5 bytes; not passed: the routine comes back behind them, T3 as it was
                }
                int slow = RfSlowId(k);
                if (slow != 0 && d == 0)
                {   // (X86_X64LINEMARK without X86_X64REFILL: no try is made, the helper's exit at once)
                    int after = A.NewLabel();
                    A.LeaRip(X64Map.ExitArg0, after); A.MovRI(4, X64Map.ExitArg1, k | slow << 16); A.MovRI(4, X64Map.ExitCode, XC_HELPER); A.JmpTo(Rt.ExitStub);
                    A.Bind(after); RfSlowAfter(k); return;
                }
                if (d != 0) A.ShiftRI(X64Sh.Shl, 8, T3, 32);
                A.MovRI(4, X64Map.ExitArg0, R.Pas[k] + D[k]);
                if (d != 0) A.AluRR(X64Alu.Or, 8, X64Map.ExitArg0, T3);
                A.MovRI(4, X64Map.ExitArg1, unchecked((int)((uint)k | (uint)X64Why.MemSlow << 16 | d << 24))); A.MovRI(4, X64Map.ExitCode, XC_STEP);
                A.JmpTo(Rt.ExitStub);
                if (slow != 0) { (RfSlow ??= new ulong[N])[k] = (uint)A.Length | (ulong)(uint)slow << 32; RfSlowAfter(k); }   // (the dispatcher comes back here after the helper)
            }

            /// <summary>EMITTER HOOK (after the cold loop): the region's line-mark routines, one per access size and tag half. In: T1 = the
            /// return address (+ 5 = "no"), T2 = the slot, T3 = the linear address. Out, passed: T3 = the physical address. EAX and ECX are
            /// kept in their own places in the CPU's record, which nothing reads while native code runs (the exit stub writes all eight).</summary>
            internal void RfRoutines()
            {
                if (_lmStub == null) return;
                foreach (var ((bytes, hi), label) in _lmStub)
                {
                    A.Bind(label);
                    int no = A.NewLabel();
                    A.MovMR(4, St(HotState.OfsR), X64R.RAX); A.MovMR(4, St(HotState.OfsR + 4), X64R.RCX);
                    A.Lea(4, X64R.RAX, new X64M(T3, RfMutant == 13 ? 0 : bytes - 1)); A.ShiftRI(X64Sh.Shr, 4, X64R.RAX, 12);
                    A.AluRI(X64Alu.Or, 4, X64R.RAX, unchecked((int)CpgCode));
                    A.AluRM(X64Alu.Cmp, 4, X64R.RAX, new X64M(X64Map.Tlb, T2, 4, (1 + (hi && RfMutant != 16 ? 4 : 0)) * TlbSize * 4));   // write allowed here, the page holds code
                    A.Jcc(X64Cc.NE, no);
                    if (LineCount) { A.MovRI64(X64R.RCX, (long)(CpgRun + 1)); A.IncM(8, new X64M(X64R.RCX)); }
                    A.MovRM(8, X64R.RAX, St(XTlbX)); A.MovRM(4, X64R.RAX, new X64M(X64R.RAX, T2, 4)); A.AluRR(X64Alu.Xor, 4, X64R.RAX, T3);   // the physical address
                    if (PteDirtyOn && Cpu != null && RfMutant != 12)
                    {   // the PTE's dirty bit, as on the hit path
                        A.MovRI(8, X64R.RCX, PtePtr(Cpu)); A.MovRM(4, X64R.RCX, new X64M(X64R.RCX, T2, 4));
                        A.TestMI(1, new X64M(X64Map.Mem, X64R.RCX, 1), 0x40);
                        A.Jcc(X64Cc.E, no);
                    }
                    if (RfMutant != 10)
                    {   // no compiled code on the first and the last byte's line
                        A.MovRM(8, X64R.RCX, St(HotState.OfsCodeMark));
                        A.MovRR(4, T2, X64R.RAX); A.ShiftRI(X64Sh.Shr, 4, T2, 6);
                        A.AluMI(X64Alu.Cmp, 1, new X64M(X64R.RCX, T2, 1), 0); A.Jcc(X64Cc.NE, no);
                        if (bytes > 1 && RfMutant != 11)
                        {
                            A.Lea(4, T2, new X64M(X64R.RAX, bytes - 1)); A.ShiftRI(X64Sh.Shr, 4, T2, 6);
                            A.AluMI(X64Alu.Cmp, 1, new X64M(X64R.RCX, T2, 1), 0); A.Jcc(X64Cc.NE, no);
                        }
                    }
                    if (LineCount) { A.MovRI64(X64R.RCX, (long)(CpgRun + 2)); A.IncM(8, new X64M(X64R.RCX)); }
                    A.MovRR(4, T3, X64R.RAX);
                    if (RfMutant != 14) A.MovRM(4, X64R.RAX, St(HotState.OfsR));
                    A.MovRM(4, X64R.RCX, St(HotState.OfsR + 4));
                    A.JmpR(T1);
                    A.Bind(no);
                    A.MovRM(4, X64R.RAX, St(HotState.OfsR)); A.MovRM(4, X64R.RCX, St(HotState.OfsR + 4));
                    if (RfMutant != 15) A.AluRI(X64Alu.Add, 8, T1, 5);
                    A.JmpR(T1);
                }
                _lmStub = null;
            }
        }
    }
}
