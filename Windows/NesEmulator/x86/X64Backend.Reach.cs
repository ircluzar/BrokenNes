// x64 megasprint, wave 3a, lane S3-reach (2026-12-22): KEEP INSTRUCTIONS INSIDE NATIVE CODE.
// Owner: lane S3-reach. Everything of the lane is in this file; the hooks in shared files are marked "// W3-S3" (list: reports/S3-reach.md).
//
// 1. Counters (X86_X64COUNT=1 only): which instructions leave a native block, by opcode for the decoder-only forms (DK_INTERP), by
//    "at a block's entry or not" for every Kind and reason, and helper calls by helper id. One line at the end of the run's report.
// 2. Lane L5's live segments (X86_X64LIVESEG=1) get their dispatcher lines (the hooks in X64Backend.Core.cs Run).
// 3. The CPU's record of lane L5 (X-record XSeg) is made longer (the Sx fields: CPL, "FWAIT / MMX cannot fault", the six selectors),
//    kept current by ReachSync, which the dispatcher calls where it called MemSegSync.
// 4. X86_X64FWAIT=1: CLI and FWAIT natively (they were helper calls: AoE 5.4 M per 2000 frames).
// 5. X86_X64SEL=1: MOV r/m, Sreg and PUSH Sreg natively (the selector from the record).
// 6. X86_X64RESUME=1: after an instruction ran in the interpreter (any reason) the block goes on natively at the next instruction
//    when everything the IL's out-of-line instruction checks holds (JStill, the specialised segments, the budget, the same page).
// 7. CALL / RET / PUSH Ev on a live stack segment (lane Flow's FlowStack32 hook).
// 9. X86_X64CONDS=1: a condition the core's run-time flag test cannot answer comes from one shared native routine (PeekFlags).
// 8. X86_X64MMX=1: the MMX forms natively (SSE2 twins) instead of the helper.
// Switches (all default off, all read only with X86_BACKEND=x64): X86_X64FWAIT, X86_X64SEL, X86_X64RESUME, X86_X64FORMS, X86_X64MMX, X86_X64CONDS;
// X86_X64REACH=1 turns all of them on. X86_X64REACHMUT=<n>: a planted error (test only, loud).

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    private sealed unsafe partial class X64Backend
    {
        // ---------------------------------------------------------------------------------------------------------------- counters
        /// <summary>Run time, X86_X64COUNT only: DK_INTERP steps by opcode: [b] one-byte, [256 + b2] 0F b2; [512 + 8 * g + reg] the groups
        /// (g: 0 = 8F, 1 = 0F BA, 2 = 0F 01, 3 = 0F 00, 4 = 0F C7, 5 = C6 / C7, 6 = FE / FF); [576 + b] with a 16-bit operand prefix.</summary>
        internal static readonly long[] ReachOps = new long[1024];
        /// <summary>[kind, why]: the steps that were the FIRST thing a run did (the block was entered at an interpreter site or an entry stub).</summary>
        internal static readonly long[,] ReachAtEntry = new long[256, (int)X64Why.Count];
        internal static readonly long[] ReachHelpers = new long[256];
        /// <summary>[id &lt;&lt; 8 | DEntry.Op]: helper calls by the instruction's Op (MMX: the opcode's second byte; STKOP: the opcode).</summary>
        internal static readonly long[] ReachHelperOps = new long[65536];
        /// <summary>Steps with the reason Flags: [CcOp &amp; 63, 0] not at a run's entry, [.., 1] at a run's entry; [64 + cc, ..] for a Jcc by its condition.</summary>
        internal static readonly long[,] ReachFlagSteps = new long[96, 2];
        internal static long ReachResumes, ReachResumeTried;
        internal static readonly long[] ReachResumeNo = new long[8];

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void ReachHelp(I386 cpu, BlockInfo bi, int k, int id)
        {
            ReachHelpers[id]++; ReachHelperOps[id << 8 | bi.R.Ins[k].Op]++;
            if (_reachSrPending) { _reachSrPending = false; if (cpu.SegGen == _reachSrGen) ReachSrMov[_reachSrIx + 16]++; }
            if (id != HidSrMov) return;
            // MOV Sreg, r/m (the helper that is left): by mode and register; the next helper call sees whether it changed anything
            _reachSrIx = (((cpu.Cr0 & 1) == 0 || (cpu._h.Flags & VM) != 0) ? 8 : 0) + (bi.R.Ins[k].Reg & 7);
            ReachSrMov[_reachSrIx]++; _reachSrPending = true; _reachSrGen = cpu.SegGen;
        }
        /// <summary>[mode * 8 + sreg] MOV Sreg helper calls (mode 0 protected, 1 real / V86); [16 + that] the ones after which no segment
        /// field had changed when the next helper was called (SegGen the same: the load put the same values back).</summary>
        internal static readonly long[] ReachSrMov = new long[32];
        private static bool _reachSrPending; private static uint _reachSrGen; private static int _reachSrIx;

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void ReachStep(I386 cpu, BlockInfo bi, int k, int w, bool atEntry)
        {
            var e = bi.R.Ins[k];
            if (atEntry && (uint)w < (uint)X64Why.Count) ReachAtEntry[e.Kind, w]++;
            if (w == (int)X64Why.Flags) { ReachFlagSteps[cpu._h.CcOp & 63, atEntry ? 1 : 0]++; if (e.Kind == DK_JCC) ReachFlagSteps[64 + (e.Op & 15) + (e.Op >= 0xe0 ? 16 : 0), atEntry ? 1 : 0]++; }
            if (e.Kind != DK_INTERP) return;
            uint pa = bi.R.Pas[k]; int p = 0; uint b; bool o16 = false;
            do { b = cpu.U8(pa + (uint)p++); if (b == 0x66) o16 = true; } while (IsPrefix[b] && p < 5);
            int ix;
            if (b == 0x0f)
            {
                uint b2 = cpu.U8(pa + (uint)p++); uint reg = cpu.U8(pa + (uint)p) >> 3 & 7;
                ix = b2 == 0xba ? 512 + 8 + (int)reg : b2 == 0x01 ? 512 + 16 + (int)reg : b2 == 0x00 ? 512 + 24 + (int)reg : b2 == 0xc7 ? 512 + 32 + (int)reg : 256 + (int)b2;
            }
            else
            {
                uint reg = cpu.U8(pa + (uint)p) >> 3 & 7;
                ix = b == 0x8f ? 512 + (int)reg : b is 0xc6 or 0xc7 ? 512 + 40 + (int)reg : b is 0xfe or 0xff ? 512 + 48 + (int)reg : (int)b;
            }
            ReachOps[ix]++;
            if (o16) ReachOps[576 + (int)(b & 0xff)]++;
        }

        private static string ReachOpName(int ix)
        {
            if (ix < 256) return ix.ToString("X2");
            if (ix < 512) return "0F" + (ix - 256).ToString("X2");
            if (ix < 576) { int g = ix - 512 >> 3, r = ix & 7; return new[] { "8F", "0FBA", "0F01", "0F00", "0FC7", "C6/C7", "FE/FF", "?" }[g] + "/" + r; }
            return "o16:" + (ix - 576).ToString("X2");
        }

        /// <summary>The lane's lines of the run report (X86_X64COUNT=1; "" otherwise). Starts with a line break.</summary>
        internal static string ReachSummary()
        {
            if (!CountOn) return "";
            var sb = new System.Text.StringBuilder();
            sb.AppendLine();
            sb.Append($"x86 x64 reach (S3): switches liveseg={(LiveSegOn ? 1 : 0)} fwait={(ReachFwaitOn ? 1 : 0)} conds={(ReachCondOn ? 1 : 0)} mmx={(ReachMmxOn ? 1 : 0)} sel={(ReachSelOn ? 1 : 0)} resume={(ReachResumeAny ? 2 : ReachResumeOn ? 1 : 0)} forms={(ReachOn ? 1 : 0)}; decoder-only steps by opcode:");
            var ops = new List<(long N, string T)>();
            for (int i = 0; i < ReachOps.Length; i++) if (ReachOps[i] > 0) ops.Add((ReachOps[i], $" {ReachOpName(i)}={ReachOps[i]}"));
            foreach (var s in ops.OrderByDescending(x => x.N).Take(60)) sb.Append(s.T);
            if (ops.Count == 0) sb.Append(" none");
            sb.Append("; steps at a run's entry by kind and reason:");
            var at = new List<(long N, string T)>();
            for (int k = 0; k < 256; k++) for (int w = 1; w < (int)X64Why.Count; w++) { long v = ReachAtEntry[k, w]; if (v > 0) at.Add((v, $" {DkName(k)}/{(X64Why)w}={v}")); }
            foreach (var s in at.OrderByDescending(x => x.N).Take(24)) sb.Append(s.T);
            if (at.Count == 0) sb.Append(" none");
            sb.Append("; helper calls by id:");
            bool any = false;
            for (int i = 0; i < 256; i++) if (ReachHelpers[i] > 0) { sb.Append($" h{i}={ReachHelpers[i]}"); any = true; }
            if (!any) sb.Append(" none");
            sb.Append("; helper calls by id and Op:");
            var ho = new List<(long N, string T)>();
            for (int i = 0; i < ReachHelperOps.Length; i++) if (ReachHelperOps[i] > 0) ho.Add((ReachHelperOps[i], $" h{i >> 8}:{i & 255:X2}={ReachHelperOps[i]}"));
            foreach (var x in ho.OrderByDescending(x => x.N).Take(40)) sb.Append(x.T);
            sb.Append("; MOV Sreg helper calls by mode and register (calls/of them that changed nothing):");
            for (int i = 0; i < 16; i++) if (ReachSrMov[i] > 0) sb.Append($" {(i < 8 ? "pm" : "real-v86")}:{"ES CS SS DS FS GS ?? ??".Split(' ')[i & 7]}={ReachSrMov[i]}/{ReachSrMov[16 + i]}");
            sb.Append("; steps for unknown flags by the record's CcOp (not at entry/at entry):");
            for (int i = 0; i < 64; i++) if (ReachFlagSteps[i, 0] + ReachFlagSteps[i, 1] > 0) sb.Append($" {(Cc)i}={ReachFlagSteps[i, 0]}/{ReachFlagSteps[i, 1]}");
            sb.Append("; of them Jcc by condition (E0+ = LOOPNZ LOOPZ LOOP JCXZ):");
            for (int i = 64; i < 96; i++) if (ReachFlagSteps[i, 0] + ReachFlagSteps[i, 1] > 0) sb.Append($" {(i < 80 ? ((X64Cc)(i - 64)).ToString() : "E" + (i - 80))}={ReachFlagSteps[i, 0]}/{ReachFlagSteps[i, 1]}");
            sb.Append($"; resume after a step (X86_X64RESUME): tried {ReachResumeTried}, resumed {ReachResumes} (of them at a jump's target {ReachResumeJumps}), not: last-or-not-next {ReachResumeNo[0]} other-NextIp {ReachResumeNo[1]} budget {ReachResumeNo[2]} JStill {ReachResumeNo[3]} code-changed {ReachResumeNo[4]} segments {ReachResumeNo[5]} next-instruction-not-at-its-address {ReachResumeNo[6]}");
            sb.Append($"; native sites compiled: flag-routine calls (X86_X64CONDS) {Interlocked.Read(ref ReachCondSites)} fwait/cli {Interlocked.Read(ref ReachSites[0])} movsr {Interlocked.Read(ref ReachSites[1])} push-sreg {Interlocked.Read(ref ReachSites[2])}; decoder-only forms native (X86_X64FORMS): mmx (X86_X64MMX) {Interlocked.Read(ref ReachMmxSites)} (left to the helper {Interlocked.Read(ref ReachMmxSitesNo)}); xchg-mem {ReachFormSites[1]} pop-ev {ReachFormSites[2]} bt-reg {ReachFormSites[3]} bt-imm {ReachFormSites[4]} bsf {ReachFormSites[5]} bsr {ReachFormSites[6]} bswap {ReachFormSites[7]}, not known to the lane {Interlocked.Read(ref ReachFormUnknown)}");
            return sb.ToString();
        }

        // ---------------------------------------------------------------------------------------------------------------- forms
        /// <summary>X86_X64FORMS=1 (default off): the decoder-only forms this file knows are emitted natively.</summary>
        internal static readonly bool ReachOn = Environment.GetEnvironmentVariable("X86_X64FORMS") == "1" || Environment.GetEnvironmentVariable("X86_X64REACH") == "1" && Environment.GetEnvironmentVariable("X86_X64FORMS") != "0";

        private static readonly bool ReachAll = Environment.GetEnvironmentVariable("X86_X64REACH") == "1";
        private static bool ReachSw(string name) => ReachAll ? Environment.GetEnvironmentVariable(name) != "0" : Environment.GetEnvironmentVariable(name) == "1";
        /// <summary>X86_X64FWAIT=1: CLI and FWAIT natively. X86_X64SEL=1: MOV r/m, Sreg and PUSH Sreg natively. X86_X64RESUME=1: the
        /// block goes on after an interpreter step. (X86_X64REACH=1: all of the lane's switches; one of them =0 takes it out again.)</summary>
        internal static readonly bool ReachFwaitOn = ReachSw("X86_X64FWAIT"), ReachSelOn = ReachSw("X86_X64SEL");
        /// <summary>X86_X64RESUME=1: on at the next instruction after an interpreter step; =2 (and X86_X64REACH=1): also at the target of a
        /// jump the interpreter took inside the block's page.</summary>
        internal static readonly bool ReachResumeAny = Environment.GetEnvironmentVariable("X86_X64RESUME") == "2" || ReachAll && Environment.GetEnvironmentVariable("X86_X64RESUME") is null;
        internal static readonly bool ReachResumeOn = ReachResumeAny || Environment.GetEnvironmentVariable("X86_X64RESUME") == "1";
        internal static long ReachResumeJumps;
        private static Dictionary<uint, int> ReachIndex(BlockInfo bi)
        {
            var d = new Dictionary<uint, int>(bi.IpRel.Length);
            for (int j = 0; j < bi.IpRel.Length; j++) d.TryAdd(bi.IpRel[j], j);
            return d;
        }
        /// <summary>Some switch of the lane needs the CPU's record (ReachSync) even without X86_X64LIVESEG.</summary>
        internal static readonly bool ReachRec = ReachFwaitOn || ReachSelOn || FormsRecEnv() /* W3-B2 (STI / POPF need the record) */;
        /// <summary>X86_X64REACHMUT=n (TEST ONLY): 1 CLI without the IOPL test, 2 FWAIT without the "cannot fault" test, 3 MOV r32, Sreg
        /// keeps the register's upper half, 4 PUSH Sreg stores 4 bytes, 5 resume without the budget test, 6 resume without the
        /// segment test, 7 MOV r, Sreg takes the next segment register, 8 resume without the code-changed test, 11 XCHG r, m stores the
        /// memory value back, 12 POP [esp + d] addresses with the old ESP, 13 BT.. imm: the neighbouring bit, 14 BSF / BSR of zero:
        /// ZF not set, 16 BT.. m, r: the address moves in bytes, 15 a decoder-only form with a memory operand costs one clock unit more, 21 MMX: no CR0.TS test, 22 MMX: the tags
        /// are not made valid, 23 MMX: the register's exponent word is not set, 24 PADDW adds bytes, 31 the flags routine: OF after DEC from the wrong value,
        /// 32 (W3 fix pass) resume without the test that the next instruction is at its physical address (the defect --x86link test tab-cs found).
        /// NET200 (test only, taken from the review branch x64-rev-S3, where they are X86_X64REVMUT 116 and 126, so that the standard net can be judged
        /// on them in the join): 116 the flags routine: AF after NEG from the low three bits only, 126 the resume keeps the old TLB record (no
        /// supervisor / user choice) over a privilege change.</summary>
        internal static readonly int ReachMut = ReachMutParse();
        private static int ReachMutParse()
        {
            if (!int.TryParse(Environment.GetEnvironmentVariable("X86_X64REACHMUT"), out int m) || m == 0) return 0;
            Console.Error.WriteLine($"*** x86 x64 backend: X86_X64REACHMUT={m}: a PLANTED DEFECT is active in lane S3-reach's code (test only): results are WRONG by design ***");
            return m;
        }
        internal static readonly long[] ReachSites = new long[8];

        private static int _reachSaid;
        partial void RegisterReach()
        {
            if (ReachOn && !FormsDecOn /* W3-B2: lane B2's handler is registered instead and calls this one */) Register(DK_INTERP, EmitReachForm);
            // W3 fix pass (review REV-W3, issue 4): one line when a switch of this lane (or lane L5's X86_X64LIVESEG) is on, as CHAIN and LINK have, so a timing run's log shows it without X86_X64COUNT. Nothing is printed with all of them off.
            if ((LiveSegOn || ReachOn || ReachRec || ReachResumeOn || ReachMmxOn || ReachCondOn) && Interlocked.Exchange(ref _reachSaid, 1) == 0)
                Console.Error.WriteLine($"x86 x64 backend: lane S3-reach: live segments (X86_X64LIVESEG) {(LiveSegOn ? "ON" : "off")}, X86_X64REACH={(ReachAll ? "1" : "-")}: forms {(ReachOn ? "ON" : "off")}, fwait/cli {(ReachFwaitOn ? "ON" : "off")}, sel {(ReachSelOn ? "ON" : "off")}, conds {(ReachCondOn ? "ON" : "off")}, mmx {(ReachMmxOn ? "ON" : "off")}, resume {(ReachResumeAny ? "ON (also at a jump's target)" : ReachResumeOn ? "ON" : "off")}");
        }

        // ---------------------------------------------------------------------------------------------------------------- decoder-only forms
        // The front-end gives these instructions no Kind (DK_INTERP: only the length is known) and the IL back end runs them through
        // the interpreter. Nothing of that changes. With X86_X64FORMS=1 this back end decodes them ITSELF, at compile time, from the
        // bytes the region was built from (JitRegion.CodeBytes: the front-end's own copy, the one the install compares with memory, so
        // there is no race with the guest writing its code), and emits the ones below. Every other one stays an interpreter site.
        //   XCHG r, m (86 / 87 with a memory operand), POP Ev (8F /0), BT / BTS / BTR / BTC Ev, Gv with a register operand (0F A3 AB
        //   B3 BB), BT.. Ev, imm8 (0F BA /4-7), BSF / BSR (0F BC / BD), BSWAP (0F C8+r).
        // 32-bit addressing only (67h: interpreter); no LOCK / REP prefix. Reference: I386.Exec.cs (case 0x86, PopE, BitOp, BitOpEG,
        // ExecTwo's BC / BD / C8). The clock: the interpreter adds _memCost for a memory operand (DecodeModrm, PopE); the region's
        // cost table has the instruction without it (JitExtraCost with mem = false), so the handler adds it.
        private enum RF { None, Xchg, Pop, BtR, BtI, Bsf, Bsr, Bswap, SegMov, SegPop, SegFar /* SEGLOAD: MOV SS, POP Sreg, Lxx (X86_X64SEGLOAD=1 only) */ }
        private struct RForm { public RF F; public int Bits, Mod, Reg, Rm, Op; public uint Imm; public bool Mem; }
        /// <summary>Compile-time counts: native sites per form, and decoder-only instructions the lane does not know.</summary>
        internal static readonly long[] ReachFormSites = new long[11];
        internal static long ReachFormUnknown;

        private static bool ReachBytes(JitRegion r, uint pa, int len, Span<byte> to)
        {
            byte[]? cb = r.CodeBytes; int[]? at = r.CodeAt, ln = r.CodeLen;
            if (cb == null || at == null || ln == null) return false;
            int ofs = 0;
            for (int i = 0; i < at.Length; i++)
            {
                if (pa >= (uint)at[i] && pa + (uint)len <= (uint)at[i] + (uint)ln[i]) { cb.AsSpan(ofs + (int)(pa - (uint)at[i]), len).CopyTo(to); return true; }
                ofs += ln[i];
            }
            return false;
        }

        /// <summary>Decode the DK_INTERP instruction at c.K. True: one of the lane's forms; c.E then has the memory operand's fields
        /// (Base / Index / Scale / Disp / Seg / A16 = false) as the front-end's decoder sets them, so c.Ea works.</summary>
        private static bool ReachDecode(Ctx c, out RForm f)
        {
            f = default;
            int len = c.E.Len;
            Span<byte> b = stackalloc byte[16];
            if (c.R.C16 || len < 1 || len > 15 || !ReachBytes(c.R, c.Pa, len, b)) return false;   // (16-bit code: the interpreter)
            int p = 0, seg = -1; bool o16 = false, lockP = false;
            for (; p < len; p++)
            {
                byte x = b[p];
                if (x == 0x66) o16 = true;
                else if (x == 0x26) seg = SEG_ES; else if (x == 0x2e) seg = SEG_CS; else if (x == 0x36) seg = SEG_SS;
                else if (x == 0x3e) seg = SEG_DS; else if (x == 0x64) seg = SEG_FS; else if (x == 0x65) seg = SEG_GS;
                else if (x == 0xf0) lockP = true;
                else if (x is 0x67 or 0xf2 or 0xf3) return false;
                else break;
            }
            if (p >= len || p > 4) return false;
            int v = o16 ? 16 : 32, op = b[p++];
            bool modrm = true; int immBytes = 0;
            if (op == 0x0f)
            {
                if (p >= len) return false;
                op = b[p++];
                switch (op)
                {
                    case 0xa3: case 0xab: case 0xb3: case 0xbb: f.F = RF.BtR; f.Op = op >> 3 & 3; f.Bits = v; break;
                    case 0xba: f.F = RF.BtI; f.Bits = v; immBytes = 1; break;
                    case 0xbc: f.F = RF.Bsf; f.Bits = v; break;
                    case 0xbd: f.F = RF.Bsr; f.Bits = v; break;
                    case >= 0xc8 and <= 0xcf: f.F = RF.Bswap; f.Bits = 32; f.Rm = op & 7; modrm = false; if (o16) return false; break;
                    case 0xa1 or 0xa9 when SegLdOn: f.F = RF.SegPop; f.Bits = v; f.Op = 0x0f00 | op; modrm = false; break;   // SEGLOAD
                    case 0xb2 or 0xb4 or 0xb5 when SegLdOn: f.F = RF.SegFar; f.Bits = v; f.Op = 0x0f00 | op; break;          // SEGLOAD
                    default: return false;
                }
            }
            else
            {
                switch (op)
                {
                    case 0x86: f.F = RF.Xchg; f.Bits = 8; break;
                    case 0x87: f.F = RF.Xchg; f.Bits = v; break;
                    case 0x8f: f.F = RF.Pop; f.Bits = v; break;
                    case 0x8e when SegLdOn: f.F = RF.SegMov; f.Bits = v; f.Op = op; break;                                    // SEGLOAD
                    case 0x07 or 0x17 or 0x1f when SegLdOn: f.F = RF.SegPop; f.Bits = v; f.Op = op; modrm = false; break;     // SEGLOAD
                    case 0xc4 or 0xc5 when SegLdOn: f.F = RF.SegFar; f.Bits = v; f.Op = op; break;                            // SEGLOAD
                    default: return false;
                }
            }
            var e = c.E;
            e.Base = 8; e.Index = 8; e.Scale = 0; e.Disp = 0; e.A16 = false; e.O16 = o16; e.SegRaw = (sbyte)seg; e.Seg = (sbyte)seg;
            if (modrm)
            {
                if (p >= len) return false;
                uint m = b[p++];
                int mod = (int)(m >> 6), reg = (int)(m >> 3 & 7), rm = (int)(m & 7);
                f.Mod = mod; f.Reg = reg; f.Rm = rm; f.Mem = mod != 3;
                uint disp = 0; int sg = seg;
                if (mod != 3)
                {   // (as DcDecodeFast, 32-bit addressing)
                    if (rm == 4)
                    {
                        if (p >= len) return false;
                        uint sib = b[p++]; int bb = (int)(sib & 7);
                        if (bb == 5 && mod == 0) { if (p + 4 > len) return false; disp = BitConverter.ToUInt32(b.Slice(p, 4)); p += 4; }
                        else { e.Base = (byte)bb; if ((bb == 4 || bb == 5) && sg == -1) sg = SEG_SS; }
                        int ii = (int)(sib >> 3 & 7);
                        if (ii != 4) { e.Index = (byte)ii; e.Scale = (byte)(sib >> 6); }
                        else if (sib >= 0x40 && c.Cpu!._sibBase && FormsMut != 22) return false;   // FORMS7 (REV-B2 FIX 3): no index, scale 1-3 on an i386 scales the BASE (X86_ACCFIX part 100): the interpreter's, as the decode cache's rule
                    }
                    else if (rm == 5 && mod == 0) { if (p + 4 > len) return false; disp = BitConverter.ToUInt32(b.Slice(p, 4)); p += 4; }
                    else { e.Base = (byte)rm; if (rm == 5 && sg == -1) sg = SEG_SS; }
                    if (mod == 1) { if (p >= len) return false; disp += (uint)(sbyte)b[p]; p++; }
                    else if (mod == 2) { if (p + 4 > len) return false; disp += BitConverter.ToUInt32(b.Slice(p, 4)); p += 4; }
                    if (sg == -1) sg = SEG_DS;
                }
                e.Disp = disp; e.Seg = (sbyte)sg;
            }
            if (immBytes == 1) { if (p >= len) return false; f.Imm = b[p++]; }
            if (p != len) return false;                                       // (not the instruction the front-end measured)
            switch (f.F)
            {
                case RF.Xchg: if (!f.Mem) return false; break;               // (the register form has a Kind)
                case RF.Pop: if (f.Reg != 0) return false; break;            // (8F /1-7: #UD with X86_ACCFIX)
                case RF.SegMov: if (f.Reg != SEG_SS) return false; break;    // SEGLOAD (DS / ES / FS / GS have a Kind; CS and 6 / 7: #UD)
                case RF.SegFar: if (!f.Mem) return false; break;             // SEGLOAD (mod 3: #UD)
                case RF.BtI: if (f.Reg < 4) return false; f.Op = f.Reg - 4; break;
            }
            // LOCK: the interpreter's LockAllowed (#UD otherwise): a memory destination of XCHG, BTS / BTR / BTC
            if (lockP && !(f.Mem && (f.F == RF.Xchg || f.F == RF.BtR && f.Op != 0 || f.F == RF.BtI && f.Op != 0))) return false;
            c.E = e;
            return true;
        }

        /// <summary>The DK_INTERP handler (registered only with X86_X64FORMS=1; the core asks it instead of making an interpreter site).</summary>
        private static bool EmitReachForm(Ctx c)
        {
            var cpu = c.Cpu;
            if (cpu == null || cpu._old || cpu._sx) return c.Interp(X64Why.InterpForm);
            if (!ReachDecode(c, out var f)) { Interlocked.Increment(ref ReachFormUnknown); return c.Interp(X64Why.InterpForm); }
            if (c.Denied("reach-form") || c.Denied("reach-" + f.F.ToString().ToLowerInvariant())) return c.Interp(X64Why.Denied);
            var a = c.A; var e = c.E; int bits = f.Bits, sz = bits / 8;
            X64M m = default;
            if (f.F >= RF.SegMov)
            {   // SEGLOAD (X64Backend.SegLoad.cs)
                if (!c.SegLdForm(f.F - RF.SegMov, SegLdRegOf(f.Op), bits, f.Mem, f.Rm, f.Reg, f.Op is 0x8e or 0x17)) return c.Interp(c.MemWhy);
                Interlocked.Increment(ref ReachFormSites[(int)f.F]);
                return true;
            }
            switch (f.F)
            {
                case RF.Xchg:
                {   // tmp = G; G = E; E = tmp (the address is computed before G changes)
                    c.Ea(Ctx.T3);
                    if (!c.MemAt(Ctx.T3, e.Seg, sz, true, out m)) return c.Interp(c.MemWhy);
                    if (sz == 4) a.MovRM(4, Ctx.T0, m); else a.MovzxRM(4, Ctx.T0, sz, m);
                    c.LoadG(bits, Ctx.T1, f.Reg);
                    a.MovMR(sz, m, ReachMut == 11 ? Ctx.T0 : Ctx.T1);
                    c.StoreG(bits, f.Reg, Ctx.T0);
                    break;
                }
                case RF.Pop:
                {   // PopE: load SS : ESP; ESP += n; then the destination (its address uses the NEW ESP); a fault leaves ESP as it was
                    a.MovRR(4, Ctx.T3, X64Map.Esp);
                    if (!c.MemStack(Ctx.T3, sz, false, out var ms)) return c.Interp(c.MemWhy);
                    a.MovRM(sz, Ctx.T0, ms);
                    if (f.Mem)
                    {
                        c.Ea(Ctx.T3, e.Base == 4 && ReachMut != 12 ? (uint)sz : 0u);
                        if (!c.MemAt(Ctx.T3, e.Seg, sz, true, out m)) return c.Interp(c.MemWhy);
                        a.MovMR(sz, m, Ctx.T0);
                        a.Lea(4, X64Map.Esp, new X64M(X64Map.Esp, sz));
                    }
                    else
                    {
                        a.Lea(4, X64Map.Esp, new X64M(X64Map.Esp, sz));
                        a.MovRR(sz, Ctx.G(f.Rm), Ctx.T0);                    // (16 bits: the upper half stays, as SReg; POP ESP ends with the loaded value)
                    }
                    break;
                }
                case RF.BtR: case RF.BtI:
                {   // BitOp: bb = offset % bits; CF = bit bb of E; BTS / BTR / BTC write E; CcMask &= ~CF; Flags.CF = the bit
                    int op = f.Op;
                    if (f.F == RF.BtI)
                    {
                        if (f.Mem) { c.Ea(Ctx.T3); if (!c.MemAt(Ctx.T3, e.Seg, sz, op != 0, out m)) return c.Interp(c.MemWhy); if (sz == 4) a.MovRM(4, Ctx.T1, m); else a.MovzxRM(4, Ctx.T1, 2, m); }
                        else c.LoadG(bits, Ctx.T1, f.Rm);
                        uint imm = (uint)(sbyte)f.Imm & (bits == 16 ? 0xffffu : 0xffffffffu);
                        a.BtRI(4 + op, 4, Ctx.T1, (int)(imm % (uint)bits) ^ (ReachMut == 13 ? 1 : 0));
                    }
                    else
                    {
                        if (f.Mem)
                        {   // BitOpEG: the address moves by the (signed) bit offset / operand size, in operand-size units; then the bit modulo the size
                            c.Ea(Ctx.T3);
                            if (bits == 32) a.MovRR(4, Ctx.T2, Ctx.G(f.Reg)); else a.MovsxRR(4, Ctx.T2, 2, Ctx.G(f.Reg));
                            a.ShiftRI(X64Sh.Sar, 4, Ctx.T2, bits == 16 ? 4 : 5);
                            a.Lea(4, Ctx.T3, new X64M(Ctx.T3, Ctx.T2, ReachMut == 16 ? 1 : sz, 0));
                            if (!c.MemAt(Ctx.T3, e.Seg, sz, op != 0, out m)) return c.Interp(c.MemWhy);
                            if (sz == 4) a.MovRM(4, Ctx.T1, m); else a.MovzxRM(4, Ctx.T1, 2, m);
                        }
                        else c.LoadG(bits, Ctx.T1, f.Rm);
                        a.MovRR(4, Ctx.T0, Ctx.G(f.Reg)); a.AluRI(X64Alu.And, 4, Ctx.T0, bits - 1);
                        a.RR(4, 0x0FA3 | op << 3, (int)Ctx.T0, (int)Ctx.T1);       // bt / bts / btr / btc T1, T0: host CF = the old bit
                    }
                    a.SetccR(X64Cc.B, Ctx.T0); a.MovzxRR(4, Ctx.T0, 1, Ctx.T0);
                    if (op != 0) { if (f.Mem) a.MovMR(sz, m, Ctx.T1); else c.StoreG(bits, f.Rm, Ctx.T1); }
                    a.AluMI(X64Alu.And, 4, St(HotState.OfsCcMask), unchecked((int)~CF));
                    a.AluMI(X64Alu.And, 4, St(HotState.OfsFlags), unchecked((int)~CF));
                    a.AluMR(X64Alu.Or, 4, St(HotState.OfsFlags), Ctx.T0);
                    c.FlagsTouched();
                    break;
                }
                case RF.Bsf: case RF.Bsr:
                {   // CcMask = 0 (nothing folded); src == 0: Flags |= ZF, the destination stays; else Flags &= ~ZF, G = the bit's index
                    if (f.Mem) { c.Ea(Ctx.T3); if (!c.MemAt(Ctx.T3, e.Seg, sz, false, out m)) return c.Interp(c.MemWhy); if (sz == 4) a.MovRM(4, Ctx.T0, m); else a.MovzxRM(4, Ctx.T0, 2, m); }
                    else c.LoadG(bits, Ctx.T0, f.Rm);
                    int zero = a.NewLabel(), done = a.NewLabel();
                    a.MovMI(4, St(HotState.OfsCcMask), 0);
                    a.TestRR(4, Ctx.T0, Ctx.T0); a.Jcc(X64Cc.E, zero, true);
                    a.RR(4, f.F == RF.Bsf ? 0x0FBC : 0x0FBD, (int)Ctx.T1, (int)Ctx.T0);   // bsf / bsr T1, T0 (T0 != 0)
                    a.AluMI(X64Alu.And, 4, St(HotState.OfsFlags), unchecked((int)~ZF));
                    c.StoreG(bits, f.Reg, Ctx.T1);
                    a.Jmp(done, true);
                    a.Bind(zero);
                    if (ReachMut != 14) a.AluMI(X64Alu.Or, 4, St(HotState.OfsFlags), (int)ZF);
                    a.Bind(done);
                    c.FlagsTouched();
                    break;
                }
                case RF.Bswap:
                    if (!cpu._legacy && !cpu._has486) return c.Interp(X64Why.InterpForm);
                    a.Bswap(4, Ctx.G(f.Rm));
                    break;
                default: return c.Interp(X64Why.InterpForm);
            }
            if (f.Mem) c.Cost[c.K] += cpu._memCost + (ReachMut == 15 ? 1 : 0);
            Interlocked.Increment(ref ReachFormSites[(int)f.F]);
            return true;
        }

        // ---------------------------------------------------------------------------------------------------------------- the record
        // Lane L5's per-CPU record (native memory, its address in the X-record at XSeg) with this lane's fields after it. Everything in
        // it can change only in C# (an interpreter step, a helper), and the dispatcher makes it current before every native entry and
        // after every helper, so native code may read it at any time.
        //   SxCpl  u32  the CPL
        //   SxFp   u32  bit 0: FWAIT cannot fault now, bit 1: an MMX instruction cannot fault now (CR0.EM / TS / NE, the x87 summary bit).
        //               Native x87 code never sets the summary bit (lane L7: whatever would leaves to the interpreter), so a set bit stays true.
        //   SxSel  6 x u32  the selectors (SegSel)
        internal const int SxCpl = SrSize, SxFp = SrSize + 4, SxSel = SrSize + 8, SxSize = SrSize + 32;

        /// <summary>The dispatcher's call (before a native entry, after a helper, before a resume): lane L5's MemSegSync, then this lane's fields.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReachSync(I386 cpu, byte* h)
        {
            MemSegSync(cpu, h);
            if (!ReachRec) return;
            byte* r = *(byte**)(h + XSeg);
            if (FormsRecOn) FormsSync(cpu, r);   // W3-B2 (the CPL and the pending interrupt)
            if (ReachFwaitOn)
            {
                uint cr0 = cpu.Cr0; bool es = (cpu._fsw & FSW_ES) != 0 && (cr0 & 0x20) != 0;
                *(uint*)(r + SxCpl) = (uint)cpu.Cpl;
                *(uint*)(r + SxFp) = ((cr0 & 0xa) != 0xa && (!cpu._hasFpu || !es) ? 1u : 0u) | ((cr0 & 0xc) == 0 && !es ? 2u : 0u);
            }
            if (ReachSelOn) Unsafe.CopyBlockUnaligned(ref *(r + SxSel), ref Unsafe.As<uint, byte>(ref MemoryMarshal.GetArrayDataReference(cpu.SegSel)), 24);
        }

        /// <summary>T = the record's address; no record (the dispatcher did not sync): the interpreter. Changes the host flags.</summary>
        private static void ReachRecTo(Ctx c, X64R t) { c.A.MovRM(8, t, St(XSeg)); c.A.TestRR(8, t, t); c.GuardJcc(X64Cc.E, X64Why.Guard); }

        // ---------------------------------------------------------------------------------------------------------------- CLI / FWAIT
        /// <summary>
        /// CLI (FA) and FWAIT (9B) natively (hook in lane Alu2's EmitFlagOp, before its helper). The interpreter:
        ///   CLI:   if (GetIOPL() &lt; Cpl) #GP(0); Flags &amp;= ~IF.
        ///   FWAIT: if ((Cr0 &amp; 0xa) == 0xa) #NM; with an FPU: if (the x87 summary bit and CR0.NE) #MF. Nothing else.
        /// The fault cases are guards (the interpreter raises them). 0: not taken (the helper as before); 1: emitted.
        /// </summary>
        internal static int ReachFlagOp(Ctx c)
        {
            if (!ReachFwaitOn || c.Cpu == null || c.Denied("reach-flagop")) return 0;
            var a = c.A;
            ReachRecTo(c, Ctx.T1);
            if (c.E.Op == 0x9b)
            {
                if (ReachMut != 2) { a.TestMI(4, new X64M(Ctx.T1, SxFp), 1); c.GuardJcc(X64Cc.E, X64Why.Guard); }
            }
            else
            {
                if (ReachMut != 1)
                {
                    a.MovRM(4, Ctx.T0, St(HotState.OfsFlags)); a.ShiftRI(X64Sh.Shr, 4, Ctx.T0, 12); a.AluRI(X64Alu.And, 4, Ctx.T0, 3);
                    a.AluRM(X64Alu.Cmp, 4, Ctx.T0, new X64M(Ctx.T1, SxCpl));
                    c.GuardJcc(X64Cc.B, X64Why.Guard);
                }
                a.AluMI(X64Alu.And, 4, St(HotState.OfsFlags), unchecked((int)~IF));
            }
            c.FlagsTouched();
            Interlocked.Increment(ref ReachSites[0]);
            return 1;
        }

        // ---------------------------------------------------------------------------------------------------------------- selectors
        /// <summary>
        /// MOV r/m, Sreg (8C) natively (hook in lane Mem's EmitMovSr, before its helper). The interpreter (386 and later):
        /// SReg(V, rm, SegSel[reg] &amp; FFFF) (a 32-bit register gets the selector zero-extended), or TranslateE(16, write) + Store16.
        /// 0: not taken; 1: emitted; 2: c.Interp was called.
        /// </summary>
        internal static int ReachMovSr(Ctx c)
        {
            var e = c.E; var a = c.A;
            if (!ReachSelOn || e.Reg > 5 || c.Denied("reach-movsr")) return 0;
            int sr = ReachMut == 7 ? (e.Reg + 1) % 6 : e.Reg;
            if (e.Mod == 3)
            {
                ReachRecTo(c, Ctx.T1);
                a.MovzxRM(4, Ctx.T0, 2, new X64M(Ctx.T1, SxSel + 4 * sr));
                c.StoreG(ReachMut == 3 ? 16 : e.Bits, e.Rm, Ctx.T0);
                Interlocked.Increment(ref ReachSites[1]);
                return 1;
            }
            if (!c.MemCan(e.Seg)) return 0;
            if (!c.MemOperand(2, true, out var m)) { c.Interp(c.MemWhy); return 2; }
            ReachRecTo(c, Ctx.T0);
            a.MovzxRM(4, Ctx.T0, 2, new X64M(Ctx.T0, SxSel + 4 * sr));
            a.MovMR(2, m, Ctx.T0);
            Interlocked.Increment(ref ReachSites[1]);
            return 1;
        }

        /// <summary>
        /// PUSH Sreg (06 0E 16 1E, 0F A0 / A8 as Op F0 / F8) natively on a 32-bit stack (hook in lane Mem's EmitStkOp, before its
        /// helper). The interpreter's PushSeg: translate SS : (ESP - n) for writing, 2 bytes (n = 2 or 4 by the operand size); ESP -= n;
        /// Store16 of the selector (with a 32-bit operand the upper two bytes of the slot are not written).
        /// </summary>
        internal static int ReachPushSeg(Ctx c)
        {
            var e = c.E; var a = c.A; int op = e.Op, n = e.O16 ? 2 : 4;
            if (!ReachSelOn || op == 0x9c || c.Denied("reach-pushseg")) return 0;
            int sr = op switch { 0x06 => SEG_ES, 0x0e => SEG_CS, 0x16 => SEG_SS, 0x1e => SEG_DS, 0xf0 => SEG_FS, 0xf8 => SEG_GS, _ => -1 };
            if (sr < 0) return 0;
            if (c.Spec != null ? c.Spec.Spm != 0xffffffffu || !c.MemCan(SEG_SS) : !LiveSegOn) return 0;
            a.Lea(4, Ctx.T3, new X64M(X64Map.Esp, -n));
            if (!c.MemStack(Ctx.T3, ReachMut == 4 ? 4 : 2, true, out var m)) { c.Interp(c.MemWhy); return 2; }
            ReachRecTo(c, Ctx.T0);
            a.MovzxRM(4, Ctx.T0, 2, new X64M(Ctx.T0, SxSel + 4 * sr));
            a.MovMR(ReachMut == 4 ? 4 : 2, m, Ctx.T0);
            a.Lea(4, X64Map.Esp, new X64M(X64Map.Esp, -n));
            Interlocked.Increment(ref ReachSites[2]);
            return 1;
        }

        // ---------------------------------------------------------------------------------------------------------------- MMX
        /// <summary>X86_X64MMX=1: the MMX forms natively (SSE2 on the low halves of XMM0 / XMM1) instead of the helper.</summary>
        internal static readonly bool ReachMmxOn = ReachSw("X86_X64MMX");
        internal static long ReachMmxSites, ReachMmxSitesNo;

        /// <summary>
        /// An MMX instruction (DK_MMX) natively; hook in lane FPU's EmitMmx, before its helper. Reference: I386.Mmx.cs (JMmx, MmxBody).
        ///   - the fault tests of JMmx (CR0.EM, CR0.TS, a pending x87 exception with CR0.NE) are guards: the interpreter raises them;
        ///   - a memory operand through c.MemOperand (8 bytes; 4 for MOVD and PUNPCKL*: MmxRead32), before anything is written;
        ///   - MmxTouch (TOP = 0, nothing empty, all tags valid), then the result into _fm[d] and FFFF into _fe[d] (SetMm).
        /// The x87 state is reached as lane L7 reaches it (the CPU object through its weak handle's slot, the pinned arrays): so not
        /// with X86_X64RUN=gc, and not when the pins could not be made. MM registers are the low halves of XMM0 / XMM1 for the length
        /// of one instruction; each MMX operation is its SSE2 twin (66 0F xx), which gives the same low 64 bits, except:
        ///   PUNPCKH*: PUNPCKL* of the two registers shifted down so that their high halves are the low ones;
        ///   PACK*:    the source placed above the destination (PUNPCKLQDQ), then the pack of the register with itself.
        /// 0: not taken (the helper as before); 1: emitted; 2: c.Interp was called.
        /// </summary>
        internal static int ReachMmx(Ctx c)
        {
            var e = c.E; var a = c.A; int op = e.Op, d = e.Reg, rm = e.Rm; bool mem = e.Mod != 3;
            if (!ReachMmxOn || RunGc || c.Cpu == null || FpuHelperOnly) return 0;
            bool known = op is (>= 0x60 and <= 0x6b) or 0x6e or 0x6f or 0x7e or 0x7f or (>= 0x74 and <= 0x76) or 0xd1 or 0xd2 or 0xd3 or 0xd5 or 0xd8 or 0xd9 or 0xdb
                or 0xdc or 0xdd or 0xdf or 0xe1 or 0xe2 or 0xe5 or 0xe8 or 0xe9 or 0xeb or 0xec or 0xed or 0xef or 0xf1 or 0xf2 or 0xf3 or 0xf5 or 0xf8 or 0xf9 or 0xfa
                or 0xfc or 0xfd or 0xfe;
            bool shImm = op is >= 0x71 and <= 0x73;
            if (shImm) known = !mem && (d == 2 || d == 6 || d == 4 && op != 0x73);          // (the others are #UD: the helper / interpreter)
            if (!known || c.Denied("reach-mmx") || mem && (e.A16 || !c.MemCan(e.Seg))) { Interlocked.Increment(ref ReachMmxSitesNo); return 0; }
            var pin = _fpuPins.GetValue(c.Cpu, MakePin);
            if (pin.Why != null) { Interlocked.Increment(ref ReachMmxSitesNo); return 0; }
            bool store = op is 0x7e or 0x7f;
            int mb = op is 0x6e or 0x7e or 0x60 or 0x61 or 0x62 ? 4 : 8;
            X64M m = default;
            if (mem && !c.MemOperand(mb, store, out m)) { c.Interp(c.MemWhy); return 2; }
            const X64R Obj = Ctx.T0, Arr = Ctx.T1;
            a.MovRI(8, Obj, pin.Slot); a.MovRM(8, Obj, new X64M(Obj));
            a.MovRI(8, Arr, pin.FmAt);
            // JMmx's tests
            int ok = a.NewLabel();
            a.TestMI(4, new X64M(Obj, _oCr0), ReachMut == 21 ? 4 : 0xc); c.GuardJcc(X64Cc.NE, X64Why.Guard);
            a.TestMI(4, new X64M(Obj, _oFsw), (int)FSW_ES); a.Jcc(X64Cc.E, ok, true);
            a.TestMI(4, new X64M(Obj, _oCr0), 0x20); c.GuardJcc(X64Cc.NE, X64Why.Guard);
            a.Bind(ok);
            X64M Mm(int i) => new X64M(Arr, 8 * i);
            void Touch() { a.MovMI(4, new X64M(Obj, _oTop), 0); a.MovMI(4, new X64M(Obj, _oEmpty), 0); a.MovMI(4, new X64M(Obj, _oTagValid), ReachMut == 22 ? 0 : 0xff); }
            void SetMm(int i) { a.SseRM(0x66, 0xD6, 0, Mm(i)); if (ReachMut != 23) a.MovMI(2, new X64M(Arr, pin.DFe + 2 * i), 0xffff); }   // movq [fm + 8 i], xmm0
            void Ldq(int x, in X64M src) => a.SseRM(0xF3, 0x7E, x, src);                                                                  // movq xmm, m64
            switch (op)
            {
                case 0x6e:   // MOVD mm, r/m32 (zero-extended)
                    if (mem) a.SseRM(0x66, 0x6E, 0, m); else a.SseRR(0x66, 0x6E, 0, (int)Ctx.G(rm));
                    Touch(); SetMm(d);
                    break;
                case 0x7e:   // MOVD r/m32, mm (the register is written before MmxTouch; neither can fault here)
                    a.MovRM(4, Ctx.T2, Mm(d));
                    if (mem) a.MovMR(4, m, Ctx.T2); else a.MovRR(4, Ctx.G(rm), Ctx.T2);
                    Touch();
                    break;
                case 0x6f:
                    Ldq(0, mem ? m : Mm(rm));
                    Touch(); SetMm(d);
                    break;
                case 0x7f:
                    Ldq(0, Mm(d));
                    if (mem) { a.SseRM(0x66, 0xD6, 0, m); Touch(); }
                    else { Touch(); SetMm(rm); }
                    break;
                case 0x71: case 0x72: case 0x73:
                    Ldq(0, Mm(rm));
                    a.SseRR(0x66, op, d, 0); a.Byte((int)(e.Imm & 0xff));                                       // psrl / psra / psll xmm0, imm8
                    Touch(); SetMm(rm);
                    break;
                default:
                {
                    if (mem) { if (mb == 4) a.SseRM(0x66, 0x6E, 1, m); else Ldq(1, m); } else Ldq(1, Mm(rm));
                    Ldq(0, Mm(d));
                    if (op is 0x68 or 0x69 or 0x6a)
                    {   // high halves: both down by 8 bytes, then the low interleave
                        a.SseRR(0x66, 0x73, 3, 0); a.Byte(4); a.SseRR(0x66, 0x73, 3, 1); a.Byte(4);            // psrldq xmm0 / xmm1, 4
                        a.SseRR(0x66, op - 8, 0, 1);
                    }
                    else if (op is 0x63 or 0x67 or 0x6b)
                    {
                        a.SseRR(0x66, 0x6C, 0, 1);                                                              // punpcklqdq xmm0, xmm1
                        a.SseRR(0x66, op, 0, 0);
                    }
                    else a.SseRR(0x66, ReachMut == 24 && op == 0xfd ? 0xfc : op, 0, 1);
                    Touch(); SetMm(d);
                    break;
                }
            }
            Interlocked.Increment(ref ReachMmxSites);
            return 1;
        }

        // ---------------------------------------------------------------------------------------------------------------- flags
        /// <summary>X86_X64CONDS=1: a condition (Jcc / SETcc / CMOVcc, the carry of ADC / SBB / INC ...) the core's run-time test cannot
        /// answer (the record is not a SUB / logic operation, the flags are not lazy, or O / NO / P / NP) is computed by one shared
        /// native routine (the interpreter's PeekFlags: lane R-ALU's proven recipe) instead of sending the instruction to the interpreter.</summary>
        internal static readonly bool ReachCondOn = ReachSw("X86_X64CONDS");
        internal static long ReachCondSites;
        private nint _reachPeek; private readonly object _reachPeekLock = new();

        /// <summary>
        /// The shared routine (one per runtime, made on first use): host CF PF AF ZF SF OF = the guest's, as the interpreter's
        /// PeekFlags() gives them (every lazy flag folded in, NOTHING of the record changed). Called with `call`; uses three stack
        /// slots; every register is as it was on return (RAX, T1 and T2 are saved). Lane R-ALU's PeekFlags + PeekCase + FlagsRegToHost
        /// (tools/x64rt/recipes/AluRecipes.cs on branch x64-R-ALU 5132e7db, 100 M vectors against the interpreter), unchanged but for
        /// the register names.
        /// </summary>
        private nint ReachPeekStub()
        {
            if (_reachPeek != 0) return _reachPeek;
            lock (_reachPeekLock)
            {
                if (_reachPeek != 0) return _reachPeek;
                var a = new X64Asm();
                X64R ax = X64R.RAX, f = Ctx.T2, t = Ctx.T1;
                X64M Mask = St(HotState.OfsCcMask), Flags = St(HotState.OfsFlags), Dst = St(HotState.OfsCcDst), Dst2 = St(HotState.OfsCcDst2), Src1 = St(HotState.OfsCcSrc1),
                    Src2 = St(HotState.OfsCcSrc2), Op = St(HotState.OfsCcOp);
                const int cf = (int)CF, pf = (int)PF, af = (int)AF, zf = (int)ZF, sf = (int)SF, of = (int)OF;
                a.Push(ax); a.Push(t); a.Push(f);
                int lazy = a.NewLabel(), apply = a.NewLabel(), done = a.NewLabel();
                a.AluMI(X64Alu.Cmp, 4, Mask, 0); a.Jcc(X64Cc.NE, lazy, true);
                a.MovRM(4, f, Flags); a.Jmp(done);
                a.Bind(lazy);
                a.AluMI(X64Alu.Cmp, 4, Dst, 0); a.Lahf(); a.ShiftRI(X64Sh.Shr, 4, ax, 8); a.AluRI(X64Alu.And, 4, ax, sf | zf | pf);   // SF ZF PF of Dst, at their EFLAGS positions
                a.MovRM(4, t, Op);
                void Carry() => a.AluRI(X64Alu.Adc, 4, ax, 0);                                            // bit 0 of eax is 0 here
                void Bit(X64Cc cc, int sh) { a.SetccR(cc, t); a.MovzxRR(4, t, 1, t); a.ShiftRI(X64Sh.Shl, 4, t, sh); a.AluRR(X64Alu.Or, 4, ax, t); }
                void AfArith() { a.MovRM(4, t, Src1); a.AluRM(X64Alu.Xor, 4, t, Src2); a.AluRM(X64Alu.Xor, 4, t, Dst); a.AluRI(X64Alu.And, 4, t, af); a.AluRR(X64Alu.Or, 4, ax, t); }
                void Top() { a.ShiftRI(X64Sh.Shr, 4, t, 20); a.AluRI(X64Alu.And, 4, t, of); a.AluRR(X64Alu.Or, 4, ax, t); }
                void OfAdd() { a.MovRM(4, t, Src1); a.AluRM(X64Alu.Xor, 4, t, Src2); a.NotR(4, t); a.MovRM(4, f, Dst); a.AluRM(X64Alu.Xor, 4, f, Src2); a.AluRR(X64Alu.And, 4, t, f); Top(); }
                void OfSub() { a.MovRM(4, t, Src1); a.AluRM(X64Alu.Xor, 4, t, Src2); a.MovRM(4, f, Dst); a.AluRM(X64Alu.Xor, 4, f, Src1); a.AluRR(X64Alu.And, 4, t, f); Top(); }
                void CfOf()
                {   // t8 = the lazy carry. CF = it. OF = GetCF(), which is the lazy carry only while Mask has CF (R-ALU's note)
                    int lz = a.NewLabel();
                    a.MovzxRR(4, t, 1, t); a.AluRR(X64Alu.Or, 4, ax, t);
                    a.TestMI(4, Mask, cf); a.Jcc(X64Cc.NE, lz, true); a.MovRM(4, t, Flags); a.AluRI(X64Alu.And, 4, t, 1); a.Bind(lz);
                    a.ShiftRI(X64Sh.Shl, 4, t, 11); a.AluRR(X64Alu.Or, 4, ax, t);
                }
                for (int op = 0; op <= (int)Cc.SHRD; op++)
                {
                    int next = a.NewLabel();
                    a.AluRI(X64Alu.Cmp, 4, t, op); a.Jcc(X64Cc.NE, next);
                    var o = (Cc)op;
                    int w = o is Cc.NEG8 or Cc.DEC8 or Cc.INC8 ? 0 : o is Cc.NEG16 or Cc.DEC16 or Cc.INC16 ? 1 : 2;
                    int sign = w == 0 ? unchecked((int)0xffffff80) : w == 1 ? unchecked((int)0xffff8000) : int.MinValue, top = w == 0 ? 0x7f : w == 1 ? 0x7fff : 0x7fffffff;
                    switch (o)
                    {
                        case Cc.ADD: a.MovRM(4, t, Dst); a.AluRM(X64Alu.Cmp, 4, t, Src2); Carry(); AfArith(); OfAdd(); break;
                        case Cc.ADC: a.MovRM(4, t, Src2); a.AluRM(X64Alu.Cmp, 4, t, Dst); a.Cmc(); Carry(); AfArith(); OfAdd(); break;
                        case Cc.SUB: a.MovRM(4, t, Src1); a.AluRM(X64Alu.Cmp, 4, t, Src2); Carry(); AfArith(); OfSub(); break;
                        case Cc.SBB: a.MovRM(4, t, Src2); a.AluRM(X64Alu.Cmp, 4, t, Src1); a.Cmc(); Carry(); AfArith(); OfSub(); break;
                        case Cc.NEG8: case Cc.NEG16: case Cc.NEG32:
                            a.AluMI(X64Alu.Cmp, 4, Dst, 1); a.Cmc(); Carry();
                            a.TestMI(4, Dst, ReachMut == 116 ? 0x7 : 0xf); Bit(X64Cc.NE, 4); a.AluMI(X64Alu.Cmp, 4, Dst, sign); Bit(X64Cc.E, 11); break;   // (116: NET200, test only)
                        case Cc.DEC8: case Cc.DEC16: case Cc.DEC32:
                            a.MovRM(4, t, Dst); a.AluRI(X64Alu.And, 4, t, 0xf); a.AluRI(X64Alu.Cmp, 4, t, 0xf); Bit(X64Cc.E, 4);
                            a.AluMI(X64Alu.Cmp, 4, Dst, ReachMut == 31 ? top - 1 : top); Bit(X64Cc.E, 11); break;
                        case Cc.INC8: case Cc.INC16: case Cc.INC32:
                            a.TestMI(4, Dst, 0xf); Bit(X64Cc.E, 4); a.AluMI(X64Alu.Cmp, 4, Dst, sign); Bit(X64Cc.E, 11); break;
                        case Cc.IMUL8: a.MovRM(4, t, Dst); a.MovsxRR(4, f, 1, t); a.AluRR(X64Alu.Cmp, 4, f, t); a.SetccR(X64Cc.NE, t); CfOf(); break;
                        case Cc.IMUL16: a.MovRM(4, t, Dst); a.MovsxRR(4, f, 2, t); a.AluRR(X64Alu.Cmp, 4, f, t); a.SetccR(X64Cc.NE, t); CfOf(); break;
                        case Cc.IMUL32: a.MovRM(4, t, Dst); a.ShiftRI(X64Sh.Sar, 4, t, 31); a.AluRM(X64Alu.Cmp, 4, t, Dst2); a.SetccR(X64Cc.NE, t); CfOf(); break;
                        case Cc.MUL8: a.TestMI(4, Dst, unchecked((int)0xffffff00)); a.SetccR(X64Cc.NE, t); CfOf(); break;
                        case Cc.MUL16: a.TestMI(4, Dst, unchecked((int)0xffff0000)); a.SetccR(X64Cc.NE, t); CfOf(); break;
                        case Cc.MUL32: a.AluMI(X64Alu.Cmp, 4, Dst2, 0); a.SetccR(X64Cc.NE, t); CfOf(); break;
                        case Cc.SAR: a.MovRM(4, t, Dst2); a.AluRI(X64Alu.And, 4, t, 1); a.AluRR(X64Alu.Or, 4, ax, t); break;
                        case Cc.SHL:
                            a.MovRM(4, t, Dst2); a.AluRI(X64Alu.And, 4, t, 1); a.AluRR(X64Alu.Or, 4, ax, t);
                            a.MovRM(4, f, Dst); a.ShiftRI(X64Sh.Shr, 4, f, 31); a.AluRR(X64Alu.Xor, 4, t, f); a.ShiftRI(X64Sh.Shl, 4, t, 11); a.AluRR(X64Alu.Or, 4, ax, t); break;
                        case Cc.SHR: a.MovRM(4, t, Dst2); a.AluRI(X64Alu.And, 4, t, 1); a.AluRR(X64Alu.Or, 4, ax, t); a.MovRM(4, t, Src1); Top(); break;
                        case Cc.SHLD: a.MovRM(4, t, Dst2); a.ShiftRI(X64Sh.Shr, 4, t, 31); a.AluRR(X64Alu.Or, 4, ax, t); a.MovRM(4, t, Src1); a.AluRM(X64Alu.Xor, 4, t, Dst); Top(); break;
                        case Cc.SHRD: a.MovRM(4, t, Dst2); a.AluRI(X64Alu.And, 4, t, 1); a.AluRR(X64Alu.Or, 4, ax, t); a.MovRM(4, t, Src1); a.AluRM(X64Alu.Xor, 4, t, Dst); Top(); break;
                    }
                    a.Jmp(apply); a.Bind(next);
                }
                // (BSF BSR AND OR XOR: CF = AF = OF = 0)
                a.Bind(apply);
                a.MovRM(4, t, Mask); a.AluRR(X64Alu.And, 4, ax, t); a.NotR(4, t); a.MovRM(4, f, Flags); a.AluRR(X64Alu.And, 4, f, t); a.AluRR(X64Alu.Or, 4, f, ax);
                a.Bind(done);
                // FlagsRegToHost: al = 7Fh + OF overflows exactly when OF
                a.MovRR(4, ax, f); a.ShiftRI(X64Sh.Shl, 4, ax, 8); a.BtRI(4, 4, f, 11); a.AluRI(X64Alu.Adc, 1, ax, 0x7f); a.Sahf();
                a.Pop(f); a.Pop(t); a.Pop(ax);
                a.Ret();
                nint at = _rt!.Install(a, out string? why);
                if (at == 0) throw new InvalidOperationException("x64 reach: the flags routine could not be installed: " + why);
                _reachPeek = at;
                return at;
            }
        }

        /// <summary>For the core's Cond / LoadCF (hook): emit the call. After it the host flags are the guest's.</summary>
        internal static void ReachCondCall(Ctx c)
        {
            c.A.CallTo(c.Be.ReachPeekStub());
            Interlocked.Increment(ref ReachCondSites);
        }

        // ---------------------------------------------------------------------------------------------------------------- resume
        /// <summary>
        /// After instruction k ran in the interpreter (JInterp returned OK): can the block go on natively at instruction k + 1?
        /// The conditions are the IL back end's for its out-of-line instructions (I386.Jit.cs, case DK_INTERP): the interpreter went on
        /// to the next instruction of the list (not a jump, not a REP that continues), the step budget is not used up, JStill (the code
        /// size, paging, the fetch page), the specialised segments and the stack size as the prologue tests them, and the block's code
        /// is unchanged. The next instruction must be on the same page (the IL crosses pages only through its superblock code).
        /// True: XCycle / XSteps / XTlbR / the record are current and <paramref name="at"/> is the native address to enter.
        /// False: nothing was changed that Exec1 does not set itself; the caller returns OK as before.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool ReachResume(I386 cpu, BlockInfo bi, int k, byte* h, uint ipd, ref nint at)
        {
            ReachResumeTried++;
            int k1 = k + 1;
            var r = bi.R;
            uint rel = cpu.NextIp - ipd;
            if (k1 < bi.Entry.Length && rel == bi.NextRel[k] && bi.IpRel[k1] == rel && r.Pas[k1] == r.Pas[k] + r.Ins[k].Len && (r.Pas[k1] >> 12) == (r.Pas[k] >> 12)) { }
            else if (ReachResumeAny)
            {   // a jump the interpreter took (or a REP that goes on) to an instruction of this block on the same page: the IL leaves and
                // Exec1 enters the compiled code again at that instruction; here the entry is taken at once, after the same tests
                var ix = bi.ReachIx ??= ReachIndex(bi);
                if (!ix.TryGetValue(rel, out k1) || (r.Pas[k1] >> 12) != (r.Pas[k] >> 12) || r.Pas[k1] - r.Pas[k] != bi.IpRel[k1] - bi.IpRel[k] || ((ipd + rel) ^ (ipd + bi.IpRel[k])) >> 12 != 0) { ReachResumeNo[1]++; return false; }
                ReachResumeJumps++;
            }
            else { ReachResumeNo[rel == bi.NextRel[k] ? 0 : 1]++; return false; }
            // W3 fix pass (found by --x86link test tab-cs, 20 of 4000 seeds with X86_X64RESUME=2 alone): `rel` is an Ip distance, and the tests above and
            // JStill below hold for the page of instruction k, the one the interpreter has just run. When that instruction loaded CS with ANOTHER BASE (a far
            // JMP / CALL / RET / IRET), the same Ip is another linear address: the block's instruction k1 is not the one the CPU fetches next, and the resume ran
            // code of this block in place of the far target. So, as lane S4's LinkAfterStep: the next instruction's linear address must be on the cached fetch
            // page, inside the CS limit, and at exactly k1's physical address. (X86_X64REACHMUT=32 takes the test out: test only.)
            uint nip = cpu.NextIp, nla = cpu.SegBase[SEG_CS] + nip;
            if (!(((ulong)nla ^ cpu._ifLaddr) < 4096 - 16 && !cpu.LimNear(nip) && !cpu.LimPage(nip, nla) && (cpu._ifXaddr ^ nla) == r.Pas[k1]) && ReachMut != 32) { ReachResumeNo[6]++; return false; }
            int st = cpu._steps - 1;
            if (st <= 0 && ReachMut != 5) { ReachResumeNo[2]++; return false; }
            if (!cpu.JStill(false, r.Pg, r.Pas[k], 0, false)) { ReachResumeNo[3]++; return false; }
            if (!bi.CodeSame(cpu) && ReachMut != 8) { ReachResumeNo[4]++; return false; }
            var sp = r.Spec;   // (the region's: bi.Spec is null for a specialisation of the stack size alone)
            if (sp != null && ReachMut != 6)
            {
                for (int s = 0; s < 6; s++)
                    if ((sp.Mask >> s & 1) != 0 && !cpu.JSSameLive(s, sp.Base[s], sp.Span[s], sp.Lo[s])) { ReachResumeNo[5]++; return false; }
                if (cpu._spm != sp.Spm) { ReachResumeNo[5]++; return false; }
            }
            *(long*)(h + XCycle) = cpu.Cycle; *(int*)(h + XSteps) = st;
            if (ReachMut != 126) *(nint*)(h + XTlbR) = (nint)(cpu._tlbTag + (cpu.Cpl == 3 ? 2 * TlbSize : 0));   // (126: NET200, test only)
            if (LiveSegOn || ReachRec) ReachSync(cpu, h);
            if (FlowChain != 0) FlowChainResume(cpu, h);
            at = bi.Native + bi.Entry[k1];
            ReachResumes++;
            return true;
        }
    }
}
