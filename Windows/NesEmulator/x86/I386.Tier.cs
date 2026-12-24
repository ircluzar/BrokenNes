// X86_TIER=1 (x64 megasprint, lane COLD200; S200-PLAN row 1, "dense tier", stage A; TRIAL, default off, hash-identical when off).
//
// WHAT. Code the region compiler never takes (it runs once or a few times per frame) is 22% / 37% of the StarCraft / AoE frame, all of it
// in Exec1's interpreter steps. Here a straight-line stretch of such code is decoded ONCE into 24-byte records (handler number, registers,
// displacement, immediate, clock cost, the instruction's own bytes) and run by one loop with one switch: no prefix loop, no ModR/M decode,
// no per-step entry, and a memory operand that is a TLB-tag hit on a plain segment skips the interpreter's translation calls.
//
// EXACTNESS RULE OF THIS FILE: a record either does EXACTLY what Step1 would do for that instruction, or it changes NOTHING and the
// instruction goes to Step1 itself ("bail"). Every fault, every TLB miss, every page-split access, every segment that is not plain,
// every form outside the list is a bail, so no fault path and no slow path is written twice. What a record relies on:
//   - its bytes: compared with the live physical bytes before EVERY execution (so a store into the code, by this run or anyone, is seen
//     at the next record, as the interpreter's own fetch would see it); a record is a pure function of those bytes and of "32-bit code";
//   - the fetch page: a run is entered only from Step1's fast fetch path (the page is the cached fetch page, the CS-limit test passed),
//     never leaves that physical page (no instruction starts in its last 16 bytes) and repeats LimNear before each further instruction;
//   - the clock: Cycle moves per instruction by the interpreter's own constant for that instruction (1 + _opCost + _memCost + _opCost0F,
//     the same tables, read at decode time); forms with a data-dependent charge (REP, MUL / DIV, shifts on the old CPUs) are not in the list;
//   - the step budget: _steps is decremented per instruction as Exec1's loop does, and a run stops when it is used up;
//   - the front end: a run continues to the next instruction only where Step1 would have skipped the block-table lookup (the
//     sequential skip is armed); wherever Step1 would look up, the run ends and Step1 looks up. So which regions compile, and when,
//     does not change with the switch.
// The four traps of S200-PLAN 2.2: (1) clock: above; (2) chained runs: there are none in stage A (every entry is Step1's);
// (3) physical bytes / two pages: a run lies in ONE physical page and nothing in a record depends on the paging mode or the address;
// (4) the code page's accessed bit: set by Peek8 when the page became the fetch page, before any run can start on it.
//
// Switches: X86_TIER=1 on; X86_TIERHOT=n (default 8) visits of a head before it is decoded; X86_TIERBITS=n (default 18) table size (ints, indexed by the low address bits);
// X86_TIERSTAT=1 counters at exit (stderr); X86_TIERCHK=1 every fast memory operand is also translated by the interpreter's own
// Translate and compared (abort on a difference); X86_TIERMUT=n planted errors (tests only): 1 no byte compare, 2 no limit test,
// 3 no page-split test, 4 no dirty-bit write, 5 no CMP / TEST + Jcc fold, 6 clock one unit short on a memory operand, 7 a write
// takes the read tag, 8 the run ignores the sequential-skip flag, 9 the run ignores the step budget.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    internal static readonly bool TierEnv = Environment.GetEnvironmentVariable("X86_TIER") == "1";
    private static readonly int TierHot = int.TryParse(Environment.GetEnvironmentVariable("X86_TIERHOT"), out var th) && th >= 1 ? th : 8;
    private static readonly int TierBits = int.TryParse(Environment.GetEnvironmentVariable("X86_TIERBITS"), out var tb2) && tb2 is >= 12 and <= 24 ? tb2 : 18;
    private static readonly uint TierMask = (1u << TierBits) - 1;
    private static readonly bool TierStat = Environment.GetEnvironmentVariable("X86_TIERSTAT") == "1";
    private static readonly bool TierChk = Environment.GetEnvironmentVariable("X86_TIERCHK") == "1";
    private static readonly int TierMut = int.TryParse(Environment.GetEnvironmentVariable("X86_TIERMUT"), out var tmu) ? tmu : 0;
    private const int TIER_NONE = -1, TIER_NOTIER = int.MinValue, TIER_MAXRUN = 64, TIER_ARENA = 1 << 19;

    [StructLayout(LayoutKind.Sequential, Pack = 1, Size = 24)]
    private struct TRec { public ulong Code; public uint Disp, Imm; public byte H, Len, Cost, R, B, X, Sc, Seg; }
    // The table: one int per slot, slot = the low X86_TIERBITS bits of the RAM address, NO address tag. > 0: the index of a record decoded from an
    // address with these low bits (a head, or an instruction inside a stretch: stretches share their tails); 0 or negative: -(visits) of a head;
    // TIER_NOTIER: a head outside the list. Two addresses with the same low bits share a slot: harmless, because a record is trusted only after
    // its bytes compared equal at the address it is about to run at, and a record is a pure function of its bytes.
    private struct TSeg { public uint Base, Lo; public long SpanR, SpanW; }   // span -1: not plain for that access (bail)

    private int _tierState;   // 0 not decided, 1 on, 2 off (logged)
    private TRec[] _tr = null!;
    private int[] _tt = null!;
    private int _trN;
    private readonly TSeg[] _ts = new TSeg[6];
    private uint _tsGen = 0xffffffff, _tsPe = 0xffffffff;

    // counters (X86_TIERSTAT; process-wide)
    private const int TN_RUN = 0, TN_REC = 1, TN_MODE = 2, TN_NOTIER = 3, TN_COUNT = 4, TN_BUILD = 5, TN_BUILT = 6, TN_RESET = 7, TN_STALE = 8,
        TN_BAIL0 = 9, TN_BAILN = 10, TN_EVICT = 11, TN_LINK = 12, TN_BUDGET = 13, TN_ONE = 14, TN_END = 15, TN_BR = 16, TN_LIM = 17, TN_REDO = 18;
    private static readonly long[] TierN = new long[24];
    private static readonly string[] TierNName = { "runs entered", "records run", "steps refused: 16-bit code, 16-bit stack or a data breakpoint", "steps at a head outside the list",
        "steps at a head still counting", "stretches decoded", "records decoded", "arena resets", "records refused: bytes changed", "bails at a run's first record (the step went to Step1)",
        "bails inside a run (the run ended one record early)", "table entries replaced", "links followed into another stretch", "runs ended by the step budget", "runs of one record (the sequential skip was not armed)",
        "runs ended at a stretch end", "runs ended by a taken branch, a call, a return or a short Jcc", "runs ended near the CS limit", "records decoded again in place after their bytes changed" };
    private static readonly bool NoTierRedo = Environment.GetEnvironmentVariable("X86_TIERREDO") == "0";
    private static readonly long[] TierBailH = new long[256];
    private static readonly long[] TierNoOp = new long[65536];   // X86_TIERSTAT: steps at a head outside the list, by its first two bytes

    // handler numbers (H). Below H_RARE: inline in TierRun's switch; from H_RARE: TierRare; H_END / H_LINK end a stretch
    private const byte H_MOV_RR = 1, H_MOV_RM = 2, H_MOV_MR = 3, H_MOV_RI = 4, H_LEA = 5, H_PUSH_R = 6, H_POP_R = 7, H_JCC8 = 8, H_JCC32 = 9, H_JMP = 10,
        H_CALL = 11, H_RET = 12, H_ADD_RR = 13, H_OR_RR = 14, H_AND_RR = 15, H_SUB_RR = 16, H_XOR_RR = 17, H_CMP_RR = 18, H_TEST_RR = 19,
        H_ADD_RI = 20, H_OR_RI = 21, H_AND_RI = 22, H_SUB_RI = 23, H_XOR_RI = 24, H_CMP_RI = 25, H_CMP_RM = 26, H_INC = 27, H_DEC = 28, H_MOV8_RM = 29, H_NOP = 30,
        H_TEST_MR = 31, H_CMP_MI = 32,
        H_RARE = 64, H_MOV_MI = 64, H_MOV8_MR = 65, H_MOV8_RR = 66, H_MOV8_MI = 67, H_PUSH_I = 68, H_PUSH_M = 69, H_ALUV_RR = 70, H_ALUV_RI = 71, H_ALU_RM = 72,
        H_ALU_MR = 73, H_ALU_MI = 74, H_CMP_MR = 75, H_TEST_RI = 76, H_TEST_MI = 77, H_TEST8_RR = 78, H_TEST8_RI = 79, H_TEST8_MI = 80, H_SHIFT_RI = 81,
        H_SHIFT_RCL = 82, H_CDQ = 83, H_CALL_M = 84, H_CALL_R = 85, H_JMP_M = 86, H_JMP_R = 87, H_MOVX_RR = 88, H_MOVX_RM = 89, H_NOT_R = 90, H_NEG_R = 91,
        H16_MOV_RR = 100, H16_MOV_RM = 101, H16_MOV_MR = 102, H16_MOV_RI = 103, H16_MOV_MI = 104, H16_ALU_RR = 105, H16_ALU_RI = 106, H16_ALU_RM = 107,
        H16_ALU_MR = 108, H16_ALU_MI = 109, H16_TEST_RR = 110, H16_TEST_MR = 111, H16_INC = 112, H16_DEC = 113, H16_LEA = 114,
        H8_ALU_RR = 120, H8_ALU_RI = 121, H8_ALU_RM = 122, H8_ALU_MR = 123, H8_ALU_MI = 124, H_LEAVE = 125, H_INCDEC_M = 126, H_SETCC_R = 127, H_SETCC_M = 128,
        H_END = 254, H_LINK = 255;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TierInit()
    {
        string? off = _interp ? "a CPU model that is always interpreted (pre-386 or 386SX)" : _pq != null ? "a prefetch-queue model" : IdleProf ? "X86_IDLEPROF" : Census ? "X86_JITCENSUS"
            : InterpCensus ? "X86_INTERPCENSUS" : PcMachine.TimeProbe ? "X86_TIMEPROBE" : null;
        if (off != null) { _tierState = 2; Console.Error.WriteLine($"tier: X86_TIER=1 but the tier is OFF for this CPU: {off}"); return; }
        _tr = new TRec[TIER_ARENA]; _tt = new int[1 << TierBits];
        TierReset(false);
        _tierState = 1;
        Console.Error.WriteLine($"tier: on (stage A trial; hot {TierHot}, table 2^{TierBits}, arena {TIER_ARENA} records{(TierChk ? ", CHECK MODE" : "")}{(TierMut != 0 ? $", PLANTED ERROR {TierMut}" : "")})");
        if (TierStat && System.Threading.Interlocked.Exchange(ref _tierExitHook, 1) == 0) AppDomain.CurrentDomain.ProcessExit += (_, _) => TierReport();
    }
    private static int _tierExitHook;
    /// <summary>The X86_TIERSTAT counters (index 1 = records run), for the directed tests (--x86tier, lane COLDI3).</summary>
    public static long[] TierStats() => (long[])TierN.Clone();
    private static void TierReport()
    {
        for (int i = 0; i < TierNName.Length; i++) Console.Error.WriteLine($"tierstat: {TierN[i],14} {TierNName[i]}");
        Console.Error.WriteLine("tierstat: heads outside the list, by first two bytes: " + string.Join(" ", Enumerable.Range(0, 65536).Where(i => TierNoOp[i] > 0).OrderByDescending(i => TierNoOp[i]).Take(40).Select(i => $"{i >> 8:X2}{i & 255:X2}:{TierNoOp[i]}")));
        Console.Error.WriteLine("tierstat: bails by handler: " + string.Join(" ", Enumerable.Range(0, 256).Where(i => TierBailH[i] > 0).OrderByDescending(i => TierBailH[i]).Take(16).Select(i => $"{i}:{TierBailH[i]}")));
    }
    private void TierReset(bool count)
    {
        _trN = 1;
        Array.Clear(_tt);
        if (count && TierStat) TierN[TN_RESET]++;
    }

    /// <summary>The plain-segment facts (as LimitOk / SegCheck / TypeOk would decide them), per segment; recomputed when a segment register or PE changed.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TierSegs()
    {
        _tsGen = SegGen; _tsPe = Cr0 & 1;
        for (int s = 0; s < 6; s++)
        {
            uint f = SegFlags[s], lim = SegLimit[s], lo, hi;
            bool ok = !((Cr0 & 1) != 0 && lim == 0 && (SegSel[s] & ~3u) == 0);   // SegCheck: a null selector
            if ((f & 0xc) != 0x4) { lo = 0; hi = lim; }
            else { lo = lim + 1; hi = (f & SEG_B_BIT) != 0 ? 0xffffffff : 0xffff; if (lim == 0xffffffff || hi < lo) ok = false; }
            bool rd = ok, wr = ok;
            if ((f & 0x10) != 0) { bool code = (f & 8) != 0, rw = (f & 2) != 0; if (code && !rw) rd = false; if (code || !rw) wr = false; }   // TypeOk
            long span = TierMut == 2 ? 0xffffffffL : (long)hi - lo;
            _ts[s] = new TSeg { Base = SegBase[s], Lo = TierMut == 2 ? 0 : lo, SpanR = rd ? span : -1, SpanW = wr ? span : -1 };
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TierChkX(int rwm, int seg, uint addr, int size, uint pa)
    {
        var m = new OptAddr();
        uint ex0 = (uint)Excno;
        if (!Translate(ref m, rwm, seg, addr, size) || m.Two || m.A1 != pa || !IsRam(m.A1))
            throw new I386AbortException($"tier check: fast path {pa:X8} against Translate {(m.Two ? "split " : "")}{m.A1:X8} (rwm {rwm} seg {seg} addr {addr:X8} size {size} excno {ex0}->{Excno}) at {SegSel[SEG_CS]:x4}:{Ip:x8}");
    }

    /// <summary>A read of <paramref name="size"/> bytes at seg:addr that the interpreter's Translate would pass with no side effect: its RAM address.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TRd(int seg, uint addr, uint size, uint cplOff, out uint pa)
    {
        pa = 0;
        ref TSeg s = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_ts), seg);
        if ((long)(addr - s.Lo) + (size - 1) > s.SpanR) return false;
        uint la = s.Base + addr, lp = la >> 12; int e = TlbIdx(lp);
        if (_tlbTag[cplOff + (uint)e] != lp) return false;
        if ((la & 0xfff) > 0x1000 - size && TierMut != 3) return false;
        pa = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_tlbXaddr), e) ^ la;
        if (!IsRam(pa)) return false;
        if (TierChk) TierChkX(1, seg, addr, (int)size, pa);
        return true;
    }
    /// <summary>The same for a write (or read-modify-write, <paramref name="rwm"/> 3): no side effect yet; TDirty(e) is the translation's own write.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TWr(int seg, uint addr, uint size, uint cplOff, out uint pa, out int e)
    {
        pa = 0;
        ref TSeg s = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_ts), seg);
        uint la = s.Base + addr, lp = la >> 12; e = TlbIdx(lp);
        if ((long)(addr - s.Lo) + (size - 1) > s.SpanW) return false;
        if (_tlbTag[cplOff + (TierMut == 7 ? 0u : (uint)TlbSize) + (uint)e] != lp) return false;
        if ((la & 0xfff) > 0x1000 - size && TierMut != 3) return false;
        pa = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_tlbXaddr), e) ^ la;
        if (!IsRam(pa)) return false;
        // check mode: the guard again, from its definition (a write goes ahead only on an entry a WRITE translation has passed at this privilege)
        if (TierChk && _tlbTag[cplOff + (uint)TlbSize + (uint)e] != lp)
            throw new I386AbortException($"tier check: write through an entry with no write tag (seg {seg} addr {addr:X8} size {size}) at {SegSel[SEG_CS]:x4}:{Ip:x8}");
        return true;
    }
    /// <summary>What TranslateLpgno does on a write that passed: the PTE's dirty bit (every time, or once per entry with X86_PTEDCACHE).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void TDirty(int e, int rwm, int seg, uint addr, int size, uint pa)
    {
        bool due = !PteDCache || !_tlbD[e];
        if (TierMut != 4 && due) { int pp = _tlbPpte[e]; Mem[pp] |= 1 << 6; CodeWr1((uint)pp); if (PteDCache) _tlbD[e] = true; }
        if (TierChk)
        {   // check mode: the dirty bit must be there BEFORE the interpreter's own translation runs (which would set it), then the address compare
            if (due && (Cr0 & 0x80000000) != 0 && (Mem[_tlbPpte[e]] & 0x40) == 0)
                throw new I386AbortException($"tier check: write with the PTE dirty bit not set (seg {seg} addr {addr:X8}) at {SegSel[SEG_CS]:x4}:{Ip:x8}");
            TierChkX(rwm, seg, addr, size, pa);
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint TEa(ref TRec r, ref uint R)
    {
        uint a = r.Disp;
        if (r.B < 8) a += Unsafe.Add(ref R, r.B);
        if (r.X < 8) a += Unsafe.Add(ref R, r.X) << r.Sc;
        return a;
    }

    /// <summary>Step1's hook (fast fetch path, after the block lookup declined or was skipped; Ip = NextIp = this instruction, at RAM address
    /// <paramref name="paddr"/>): runs the stretch decoded from here, one or more instructions, and returns OK as Step1 would after the
    /// last of them; or TIER_NONE with nothing changed (Step1 interprets this instruction).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int TierRun(uint paddr)
    {
        if (_tierState != 1) { if (_tierState == 0) TierInit(); if (_tierState != 1) return TIER_NONE; }
        if (_c16 || _spm != 0xffffffff || _dbData) { if (TierStat) TierN[TN_MODE]++; return TIER_NONE; }
        ref int te = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_tt), (nint)(paddr & TierMask));
        int ix = te;
        if (ix <= 0)
        {
            if (ix == TIER_NOTIER) { if (TierStat) { TierN[TN_NOTIER]++; TierNoOp[Mem[paddr] << 8 | Mem[paddr + 1]]++; } return TIER_NONE; }
            if (1 - ix < TierHot) { te = ix - 1; if (TierStat) TierN[TN_COUNT]++; return TIER_NONE; }
            ix = TierBuild(paddr);
            te = ix;   // (the table itself never moves: a reset only clears it)
            if (ix == TIER_NOTIER) { if (TierStat) TierN[TN_NOTIER]++; return TIER_NONE; }
        }
        if (_tsGen != SegGen || _tsPe != (Cr0 & 1)) TierSegs();
        uint cplOff = Cpl == 3 ? 2u * (uint)TlbSize : 0u;
        bool one = JitOn && (!_seqArm || !JitSeqSkip) && TierMut != 8;   // Step1 would look up the next instruction: one record, then back
        ref TRec r = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_tr), ix);
        ref uint R = ref _h.R0;
        uint pa = paddr, ip = Ip;
        bool first = true;
        if (TierStat) { TierN[TN_RUN]++; if (one) TierN[TN_ONE]++; }
        for (;;)
        {
            if (((Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Mem), (nint)pa)) ^ r.Code) << ((8 - r.Len) << 3)) != 0 && TierMut != 1)
            {
                // the bytes changed (a patched immediate or jump, a new program at the address): decode this one instruction again, in its
                // record, when it still has the same length (the records after it are checked against their own bytes as always)
                if (TierStat) TierN[TN_STALE]++;
                var nr = new TRec();
                if (NoTierRedo || TierDecode(pa, ref nr) == 0 || nr.Len != r.Len || (pa & 0xfff) + 16 > 4096)
                {
                    if (first) te = 0;   // decoded again once counted again
                    goto bail;
                }
                r = nr;
                if (TierStat) TierN[TN_REDO]++;
            }
            uint nip = ip + r.Len, m, v;
            int e;
            switch (r.H)
            {
                case H_MOV_RR: Unsafe.Add(ref R, r.R) = Unsafe.Add(ref R, r.B); break;
                case H_MOV_RM:
                    if (!TRd(r.Seg, TEa(ref r, ref R), 4, cplOff, out m)) goto bail;
                    Unsafe.Add(ref R, r.R) = U32(m); break;
                case H_MOV_MR:
                {
                    uint a = TEa(ref r, ref R);
                    if (!TWr(r.Seg, a, 4, cplOff, out m, out e)) goto bail;
                    TDirty(e, 2, r.Seg, a, 4, m);
                    US32(m, Unsafe.Add(ref R, r.R)); break;
                }
                case H_MOV_RI: Unsafe.Add(ref R, r.R) = r.Imm; break;
                case H_LEA: Unsafe.Add(ref R, r.R) = TEa(ref r, ref R); break;
                case H_PUSH_R:
                {
                    v = Unsafe.Add(ref R, r.R);
                    uint sp = Unsafe.Add(ref R, 4) - 4;
                    if (!TWr(SEG_SS, sp, 4, cplOff, out m, out e)) goto bail;
                    TDirty(e, 2, SEG_SS, sp, 4, m);
                    Unsafe.Add(ref R, 4) = sp;
                    US32(m, v); break;
                }
                case H_POP_R:
                {
                    uint sp = Unsafe.Add(ref R, 4);
                    if (!TRd(SEG_SS, sp, 4, cplOff, out m)) goto bail;
                    v = U32(m);
                    Unsafe.Add(ref R, 4) = sp + 4;
                    Unsafe.Add(ref R, r.R) = v; break;
                }
                case H_JCC8:
                    if (Cond(r.R)) { NextIp = nip + r.Imm; goto branch; }
                    if (!JitSeqJcc) { _seqArm = false; NextIp = nip; goto branch; }   // (as OpJcc8: the fall-through is looked up)
                    break;
                case H_JCC32:
                    if (Cond(r.R)) { NextIp = nip + r.Imm; goto branch; }
                    break;
                case H_JMP: NextIp = nip + r.Imm; goto branch;
                case H_CALL:
                {
                    uint sp = Unsafe.Add(ref R, 4) - 4;
                    if (!TWr(SEG_SS, sp, 4, cplOff, out m, out e)) goto bail;
                    TDirty(e, 2, SEG_SS, sp, 4, m);
                    Unsafe.Add(ref R, 4) = sp;
                    US32(m, nip);
                    NextIp = nip + r.Imm; goto branch;
                }
                case H_RET:
                {
                    uint sp = Unsafe.Add(ref R, 4);
                    if (!TRd(SEG_SS, sp, 4, cplOff, out m)) goto bail;
                    v = U32(m);
                    if (v > SegLimit[SEG_CS]) goto bail;   // (#GP in Ret)
                    Unsafe.Add(ref R, 4) = sp + 4 + r.Imm;
                    NextIp = v; goto branch;
                }
                case H_ADD_RR: Unsafe.Add(ref R, r.R) = Alu(0, 32, Unsafe.Add(ref R, r.R), Unsafe.Add(ref R, r.B)); break;
                case H_OR_RR: Unsafe.Add(ref R, r.R) = Alu(1, 32, Unsafe.Add(ref R, r.R), Unsafe.Add(ref R, r.B)); break;
                case H_AND_RR: Unsafe.Add(ref R, r.R) = Alu(4, 32, Unsafe.Add(ref R, r.R), Unsafe.Add(ref R, r.B)); break;
                case H_SUB_RR: Unsafe.Add(ref R, r.R) = Alu(5, 32, Unsafe.Add(ref R, r.R), Unsafe.Add(ref R, r.B)); break;
                case H_XOR_RR: Unsafe.Add(ref R, r.R) = Alu(6, 32, Unsafe.Add(ref R, r.R), Unsafe.Add(ref R, r.B)); break;
                case H_CMP_RR: Alu(7, 32, Unsafe.Add(ref R, r.R), Unsafe.Add(ref R, r.B)); goto fold;
                case H_TEST_RR: Alu(4, 32, Unsafe.Add(ref R, r.R), Unsafe.Add(ref R, r.B)); goto fold;
                case H_ADD_RI: Unsafe.Add(ref R, r.R) = Alu(0, 32, Unsafe.Add(ref R, r.R), r.Imm); break;
                case H_OR_RI: Unsafe.Add(ref R, r.R) = Alu(1, 32, Unsafe.Add(ref R, r.R), r.Imm); break;
                case H_AND_RI: Unsafe.Add(ref R, r.R) = Alu(4, 32, Unsafe.Add(ref R, r.R), r.Imm); break;
                case H_SUB_RI: Unsafe.Add(ref R, r.R) = Alu(5, 32, Unsafe.Add(ref R, r.R), r.Imm); break;
                case H_XOR_RI: Unsafe.Add(ref R, r.R) = Alu(6, 32, Unsafe.Add(ref R, r.R), r.Imm); break;
                case H_CMP_RI: Alu(7, 32, Unsafe.Add(ref R, r.R), r.Imm); goto fold;
                case H_CMP_RM:
                    if (!TRd(r.Seg, TEa(ref r, ref R), 4, cplOff, out m)) goto bail;
                    Alu(7, 32, Unsafe.Add(ref R, r.R), U32(m)); goto fold;
                case H_TEST_MR:
                    if (!TRd(r.Seg, TEa(ref r, ref R), 4, cplOff, out m)) goto bail;
                    Alu(4, 32, U32(m), Unsafe.Add(ref R, r.R)); goto fold;
                case H_CMP_MI:
                    if (!TRd(r.Seg, TEa(ref r, ref R), 4, cplOff, out m)) goto bail;
                    Alu(7, 32, U32(m), r.Imm); goto fold;
                case H_INC: IncDecReg(32, r.R, false); break;
                case H_DEC: IncDecReg(32, r.R, true); break;
                case H_MOV8_RM:
                    if (!TRd(r.Seg, TEa(ref r, ref R), 1, cplOff, out m)) goto bail;
                    SReg(8, r.R, U8(m)); break;
                case H_NOP: break;
                default:
                {
                    int k = TierRare(ref r, cplOff, nip, pa);
                    if (k == 0) goto bail;
                    if (k == 2) goto branch;
                    break;
                }
                fold:   // CMP / TEST: tiny386's fold of a taken short JZ / JNZ that follows (TryJcc8; the operand is a register or plain RAM here)
                    _ifPaddr = pa + r.Len; NextIp = nip;
                    if (TierMut != 5) TryJcc8();
                    if (NextIp != nip) goto branch;
                    break;
            }
            // the instruction is done and the next one follows it
            if (TierStat) TierN[TN_REC]++;
            Cycle += r.Cost; pa += r.Len; ip = nip; NextIp = nip;
            if (one) break;
            if (_steps <= 1 && TierMut != 9) { if (TierStat) TierN[TN_BUDGET]++; break; }
            r = ref Unsafe.Add(ref r, 1);
            if (r.H >= H_END)
            {
                if (r.H == H_END) { if (TierStat) TierN[TN_END]++; break; }
                r = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_tr), (nint)r.Imm);
                if (TierStat) TierN[TN_LINK]++;
            }
            if (LimNear(ip) || (pa & 0xfff) >= 4096 - 16) { if (TierStat) TierN[TN_LIM]++; break; }   // (Step1's fast-fetch tests; the page test never fires: no stretch holds such an instruction)
            _steps--; Ip = ip; first = false;   // (Exec1's loop step and Step1's first lines for the next instruction)
        }
        _ifPaddr = pa;
        return OK;
    branch:   // the instruction is done and NextIp is not simply the next record (or the lookup is due)
        if (TierStat) { TierN[TN_REC]++; TierN[TN_BR]++; }
        Cycle += r.Cost;
        _ifPaddr = pa + r.Len;
        return OK;
    bail:     // nothing of this instruction has happened
        if (TierStat) { TierBailH[r.H]++; TierN[first ? TN_BAIL0 : TN_BAILN]++; }
        if (first) return TIER_NONE;
        _steps++;   // (the run counted the previous instruction's loop step; Exec1 does that itself after OK)
        _ifPaddr = pa;
        return OK;
    }

    /// <summary>The less common forms. 0 = bail (nothing changed), 1 = done, 2 = done and NextIp is set (a transfer, or a fold that jumped).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int TierRare(ref TRec r, uint cplOff, uint nip, uint pa)
    {
        ref uint R = ref _h.R0;
        uint m, m2, v, a;
        int e;
        switch (r.H)
        {
            case H_MOV_MI:
                a = TEa(ref r, ref R);
                if (!TWr(r.Seg, a, 4, cplOff, out m, out e)) return 0;
                TDirty(e, 2, r.Seg, a, 4, m);
                US32(m, r.Imm); return 1;
            case H_MOV8_MR:
                a = TEa(ref r, ref R);
                if (!TWr(r.Seg, a, 1, cplOff, out m, out e)) return 0;
                TDirty(e, 2, r.Seg, a, 1, m);
                US8(m, LReg(8, r.R)); return 1;
            case H_MOV8_MI:
                a = TEa(ref r, ref R);
                if (!TWr(r.Seg, a, 1, cplOff, out m, out e)) return 0;
                TDirty(e, 2, r.Seg, a, 1, m);
                US8(m, r.Imm); return 1;
            case H_MOV8_RR: SReg(8, r.R, LReg(8, r.B)); return 1;
            case H_PUSH_I: v = r.Imm; goto push;
            case H_PUSH_M:
                if (!TRd(r.Seg, TEa(ref r, ref R), 4, cplOff, out m)) return 0;
                v = U32(m); goto push;
            case H_ALUV_RR: Unsafe.Add(ref R, r.R) = Alu(r.Sc, 32, Unsafe.Add(ref R, r.R), Unsafe.Add(ref R, r.B)); return 1;
            case H_ALUV_RI: Unsafe.Add(ref R, r.R) = Alu(r.Sc, 32, Unsafe.Add(ref R, r.R), r.Imm); return 1;
            case H_ALU_RM:
                if (!TRd(r.Seg, TEa(ref r, ref R), 4, cplOff, out m)) return 0;
                Unsafe.Add(ref R, r.R) = Alu((int)r.Imm, 32, Unsafe.Add(ref R, r.R), U32(m)); return 1;
            case H_ALU_MR:
                a = TEa(ref r, ref R);
                if (!TWr(r.Seg, a, 4, cplOff, out m, out e)) return 0;
                TDirty(e, 3, r.Seg, a, 4, m);
                US32(m, Alu((int)r.Imm, 32, U32(m), Unsafe.Add(ref R, r.R))); return 1;
            case H_ALU_MI:
                a = TEa(ref r, ref R);
                if (!TWr(r.Seg, a, 4, cplOff, out m, out e)) return 0;
                TDirty(e, 3, r.Seg, a, 4, m);
                US32(m, Alu(r.R, 32, U32(m), r.Imm)); return 1;
            case H_CMP_MR:
                if (!TRd(r.Seg, TEa(ref r, ref R), 4, cplOff, out m)) return 0;
                Alu(7, 32, U32(m), Unsafe.Add(ref R, r.R)); goto fold;
            case H_TEST_RI: Alu(4, 32, Unsafe.Add(ref R, r.R), r.Imm); goto fold;
            case H_TEST_MI:
                if (!TRd(r.Seg, TEa(ref r, ref R), 4, cplOff, out m)) return 0;
                Alu(4, 32, U32(m), r.Imm); goto fold;
            case H_TEST8_RR: Alu(4, 8, LReg(8, r.R), LReg(8, r.B)); goto fold;
            case H_TEST8_RI: Alu(4, 8, LReg(8, r.R), r.Imm); goto fold;
            case H_TEST8_MI:
                if (!TRd(r.Seg, TEa(ref r, ref R), 1, cplOff, out m)) return 0;
                Alu(4, 8, U8(m), r.Imm); goto fold;
            case H_SHIFT_RI: _mod = 3; _rm = r.R; Grp2(r.Sc, 32, r.Imm); return 1;
            case H_SHIFT_RCL: _mod = 3; _rm = r.R; Grp2(r.Sc, 32, L8(1)); return 1;
            case H_CDQ: Unsafe.Add(ref R, 2) = 0u - (Unsafe.Add(ref R, 0) >> 31); return 1;
            case H_CALL_M:
                if (!TRd(r.Seg, TEa(ref r, ref R), 4, cplOff, out m)) return 0;
                v = U32(m); goto call;
            case H_CALL_R: v = Unsafe.Add(ref R, r.R); goto call;
            case H_JMP_M:
                if (!TRd(r.Seg, TEa(ref r, ref R), 4, cplOff, out m)) return 0;
                NextIp = U32(m); return 2;
            case H_JMP_R: NextIp = Unsafe.Add(ref R, r.R); return 2;
            case H_MOVX_RR:
                v = LReg((r.Imm & 1) != 0 ? 16 : 8, r.B);
                if ((r.Imm & 2) != 0) v = (r.Imm & 1) != 0 ? Sext16(v) : Sext8(v);
                if ((r.Imm & 4) != 0) S16(r.R, v); else Unsafe.Add(ref R, r.R) = v;
                return 1;
            case H_MOVX_RM:
                if ((r.Imm & 1) != 0) { if (!TRd(r.Seg, TEa(ref r, ref R), 2, cplOff, out m)) return 0; v = U16(m); if ((r.Imm & 2) != 0) v = Sext16(v); }
                else { if (!TRd(r.Seg, TEa(ref r, ref R), 1, cplOff, out m)) return 0; v = U8(m); if ((r.Imm & 2) != 0) v = Sext8(v); }
                if ((r.Imm & 4) != 0) S16(r.R, v); else Unsafe.Add(ref R, r.R) = v;
                return 1;
            case H_NOT_R: Unsafe.Add(ref R, r.R) = ~Unsafe.Add(ref R, r.R); return 1;
            case H_NEG_R:
                _h.CcSrc1 = Unsafe.Add(ref R, r.R); _h.CcDst = 0 - _h.CcSrc1; _h.CcOp = (int)Cc.NEG32; _h.CcMask = ALL;
                Unsafe.Add(ref R, r.R) = _h.CcDst; return 1;
            // ---- 16-bit operands (a 66 prefix in 32-bit code) ----
            case H16_MOV_RR: S16(r.R, L16(r.B)); return 1;
            case H16_MOV_RM:
                if (!TRd(r.Seg, TEa(ref r, ref R), 2, cplOff, out m)) return 0;
                S16(r.R, U16(m)); return 1;
            case H16_MOV_MR:
                a = TEa(ref r, ref R);
                if (!TWr(r.Seg, a, 2, cplOff, out m, out e)) return 0;
                TDirty(e, 2, r.Seg, a, 2, m);
                US16(m, L16(r.R)); return 1;
            case H16_MOV_RI: S16(r.R, r.Imm); return 1;
            case H16_MOV_MI:
                a = TEa(ref r, ref R);
                if (!TWr(r.Seg, a, 2, cplOff, out m, out e)) return 0;
                TDirty(e, 2, r.Seg, a, 2, m);
                US16(m, r.Imm); return 1;
            case H16_ALU_RR:   // (Sc = the operation; 7 = CMP)
                v = Alu(r.Sc, 16, L16(r.R), L16(r.B));
                if (r.Sc == 7) goto fold;
                S16(r.R, v); return 1;
            case H16_ALU_RI:
                v = Alu(r.Sc, 16, L16(r.R), r.Imm);
                if (r.Sc == 7) goto fold;
                S16(r.R, v); return 1;
            case H16_ALU_RM:   // G, E (X86: Imm >> 8 is free; the operation is in Imm)
                if (!TRd(r.Seg, TEa(ref r, ref R), 2, cplOff, out m)) return 0;
                v = Alu((int)r.Imm, 16, L16(r.R), U16(m));
                if (r.Imm == 7) goto fold;
                S16(r.R, v); return 1;
            case H16_ALU_MR:   // E, G
                a = TEa(ref r, ref R);
                if (r.Imm == 7) { if (!TRd(r.Seg, a, 2, cplOff, out m)) return 0; Alu(7, 16, U16(m), L16(r.R)); goto fold; }
                if (!TWr(r.Seg, a, 2, cplOff, out m, out e)) return 0;
                TDirty(e, 3, r.Seg, a, 2, m);
                US16(m, Alu((int)r.Imm, 16, U16(m), L16(r.R))); return 1;
            case H16_ALU_MI:   // (R = the operation)
                a = TEa(ref r, ref R);
                if (r.R == 7) { if (!TRd(r.Seg, a, 2, cplOff, out m)) return 0; Alu(7, 16, U16(m), r.Imm); goto fold; }
                if (!TWr(r.Seg, a, 2, cplOff, out m, out e)) return 0;
                TDirty(e, 3, r.Seg, a, 2, m);
                US16(m, Alu(r.R, 16, U16(m), r.Imm)); return 1;
            case H16_TEST_RR: Alu(4, 16, L16(r.R), L16(r.B)); goto fold;
            case H16_TEST_MR:
                if (!TRd(r.Seg, TEa(ref r, ref R), 2, cplOff, out m)) return 0;
                Alu(4, 16, U16(m), L16(r.R)); goto fold;
            case H16_INC: IncDecReg(16, r.R, false); return 1;
            case H16_DEC: IncDecReg(16, r.R, true); return 1;
            case H16_LEA: S16(r.R, TEa(ref r, ref R)); return 1;
            // ---- 8-bit ALU, LEAVE, INC / DEC of a dword in memory, SETcc ----
            case H8_ALU_RR:
                v = Alu(r.Sc, 8, LReg(8, r.R), LReg(8, r.B));
                if (r.Sc == 7) goto fold;
                SReg(8, r.R, v); return 1;
            case H8_ALU_RI:
                v = Alu(r.Sc, 8, LReg(8, r.R), r.Imm);
                if (r.Sc == 7) goto fold;
                SReg(8, r.R, v); return 1;
            case H8_ALU_RM:
                if (!TRd(r.Seg, TEa(ref r, ref R), 1, cplOff, out m)) return 0;
                v = Alu((int)r.Imm, 8, LReg(8, r.R), U8(m));
                if (r.Imm == 7) goto fold;
                SReg(8, r.R, v); return 1;
            case H8_ALU_MR:
                a = TEa(ref r, ref R);
                if (r.Imm == 7) { if (!TRd(r.Seg, a, 1, cplOff, out m)) return 0; Alu(7, 8, U8(m), LReg(8, r.R)); goto fold; }
                if (!TWr(r.Seg, a, 1, cplOff, out m, out e)) return 0;
                TDirty(e, 3, r.Seg, a, 1, m);
                US8(m, Alu((int)r.Imm, 8, U8(m), LReg(8, r.R))); return 1;
            case H8_ALU_MI:
                a = TEa(ref r, ref R);
                if (r.R == 7) { if (!TRd(r.Seg, a, 1, cplOff, out m)) return 0; Alu(7, 8, U8(m), r.Imm); goto fold; }
                if (!TWr(r.Seg, a, 1, cplOff, out m, out e)) return 0;
                TDirty(e, 3, r.Seg, a, 1, m);
                US8(m, Alu(r.R, 8, U8(m), r.Imm)); return 1;
            case H_LEAVE:
                a = Unsafe.Add(ref R, 5);
                if (!TRd(SEG_SS, a, 4, cplOff, out m)) return 0;
                Unsafe.Add(ref R, 4) = a + 4; Unsafe.Add(ref R, 5) = U32(m); return 1;
            case H_INCDEC_M:
                a = TEa(ref r, ref R);
                if (!TWr(r.Seg, a, 4, cplOff, out m, out e)) return 0;
                TDirty(e, 3, r.Seg, a, 4, m);
                _mod = 0; _meml.Two = false; _meml.A1 = m;   // (IncDec reads and writes its operand through these)
                IncDec(32, r.Imm != 0); return 1;
            case H_SETCC_R: SReg(8, r.B, Cond(r.R) ? 1u : 0u); return 1;
            case H_SETCC_M:
                a = TEa(ref r, ref R);
                if (!TWr(r.Seg, a, 1, cplOff, out m, out e)) return 0;
                TDirty(e, 2, r.Seg, a, 1, m);
                US8(m, Cond(r.R) ? 1u : 0u); return 1;
            default: return 0;
        }
    fold:
        _ifPaddr = pa + r.Len; NextIp = nip;
        if (TierMut != 5) TryJcc8();
        return NextIp != nip ? 2 : 1;
    push:
        a = Unsafe.Add(ref R, 4) - 4;
        if (!TWr(SEG_SS, a, 4, cplOff, out m2, out e)) return 0;
        TDirty(e, 2, SEG_SS, a, 4, m2);
        Unsafe.Add(ref R, 4) = a;
        US32(m2, v); return 1;
    call:
        a = Unsafe.Add(ref R, 4) - 4;
        if (!TWr(SEG_SS, a, 4, cplOff, out m2, out e)) return 0;
        TDirty(e, 2, SEG_SS, a, 4, m2);
        Unsafe.Add(ref R, 4) = a;
        US32(m2, nip);
        NextIp = v; return 2;
    }

    // ================= decode (once per stretch) =================

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int TierBuild(uint paddr)
    {
        if (_trN + TIER_MAXRUN + 2 > _tr.Length) TierReset(true);
        int start = _trN, n = 0;
        uint pa = paddr;
        while (n < TIER_MAXRUN && (pa & 0xfff) < 4096 - 16 && pa + 16 < MemSize)
        {
            ref int q = ref _tt[pa & TierMask];
            if (n > 0 && q > 0) { _tr[_trN++] = new TRec { H = H_LINK, Imm = (uint)q }; goto done; }   // the stretch runs into records that exist: continue there
            var r = new TRec();
            int k = TierDecode(pa, ref r);
            if (k == 0) break;
            if (n > 0) q = _trN;   // (an instruction inside the stretch: whoever arrives here later starts from this record)
            _tr[_trN++] = r; n++; pa += r.Len;
            if (k == 2) break;
        }
        if (n == 0) return TIER_NOTIER;
        _tr[_trN++] = new TRec { H = H_END };
    done:
        if (TierStat) { TierN[TN_BUILD]++; TierN[TN_BUILT] += n; }
        return start;
    }

    /// <summary>ModR/M + SIB + displacement at <paramref name="p"/> (32-bit addressing, no prefix), as Modsib32: the operand fields of the record.
    /// Returns the bytes used, or 0 for a form left to the interpreter.</summary>
    private int TierModrm(uint p, ref TRec r, out int mod, out int reg, out int rm)
    {
        uint modrm = Mem[p]; int n = 1;
        mod = (int)(modrm >> 6); reg = (int)((modrm >> 3) & 7); rm = (int)(modrm & 7);
        r.B = 8; r.X = 8; r.Sc = 0; r.Disp = 0; r.Seg = SEG_DS;
        if (mod == 3) return 1;
        if (rm == 4)
        {
            uint sib = Mem[p + 1]; n = 2;
            int b = (int)(sib & 7), i = (int)((sib >> 3) & 7);
            if (b == 5 && mod == 0) { r.Disp = P32(p + 2); n = 6; }
            else { r.B = (byte)b; if (b == 4 || b == 5) r.Seg = SEG_SS; }
            if (i != 4) { r.X = (byte)i; r.Sc = (byte)(sib >> 6); }
            else if (sib >= 0x40 && _sibBase && !(b == 5 && mod == 0)) return 0;   // X86_ACCFIX part 100 (an i386 scales the base): the interpreter's
        }
        else if (rm == 5 && mod == 0) { r.Disp = P32(p + 1); n = 5; }
        else { r.B = (byte)rm; if (rm == 5) r.Seg = SEG_SS; }
        if (mod == 1) { r.Disp += Sext8(Mem[p + (uint)n]); n += 1; }
        else if (mod == 2) { r.Disp += P32(p + (uint)n); n += 4; }
        return n;
    }

    /// <summary>One instruction at RAM address <paramref name="pa"/> into <paramref name="r"/>: 0 = not in the list (the stretch ends before it),
    /// 1 = in the list, 2 = in the list and the stretch ends after it (a transfer; a short Jcc, whose fall-through Step1 looks up).</summary>
    private int TierDecode(uint pa0, ref TRec r)
    {
        // prefixes: 66 (operand size) and one segment override, as Step1's prefix loop; any other prefix is left to the interpreter
        int np = 0, sego = -1; bool o16 = false;
        for (; np < 3; np++)
        {
            uint pb = Mem[pa0 + (uint)np];
            if (pb == 0x66) o16 = true;
            else if (pb == 0x26) sego = SEG_ES; else if (pb == 0x2e) sego = SEG_CS; else if (pb == 0x36) sego = SEG_SS; else if (pb == 0x3e) sego = SEG_DS;
            else if (pb == 0x64) sego = SEG_FS; else if (pb == 0x65) sego = SEG_GS;
            else break;
        }
        if (NoTierPfx && np != 0) return 0;
        uint pa = pa0 + (uint)np;
        uint b = Mem[pa];
        if (IsPrefix[b]) return 0;
        int len, mod, reg, rm, n, k = 1;
        bool mem = false;
        int cost0f = 0;
        if (o16)
        {
            if ((len = TierDecode16(pa, b, ref r, out mem, out cost0f)) == 0) return 0;
            goto fin;
        }
        switch (b)
        {
            case 0x01: case 0x09: case 0x11: case 0x19: case 0x21: case 0x29: case 0x31: case 0x39:   // ALU Ev, Gv
            {
                int op = (int)(b >> 3);
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0) return 0;
                len = 1 + n; mem = mod != 3;
                if (!mem) { r.R = (byte)rm; r.B = (byte)reg; TierAluRR(ref r, op); }
                else { r.R = (byte)reg; r.Imm = (uint)op; r.H = op == 7 ? H_CMP_MR : H_ALU_MR; }
                break;
            }
            case 0x03: case 0x0b: case 0x13: case 0x1b: case 0x23: case 0x2b: case 0x33: case 0x3b:   // ALU Gv, Ev
            {
                int op = (int)(b >> 3);
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0) return 0;
                len = 1 + n; mem = mod != 3;
                if (!mem) { r.R = (byte)reg; r.B = (byte)rm; TierAluRR(ref r, op); }
                else { r.R = (byte)reg; r.Imm = (uint)op; r.H = op == 7 ? H_CMP_RM : H_ALU_RM; }
                break;
            }
            case 0x00: case 0x08: case 0x10: case 0x18: case 0x20: case 0x28: case 0x30: case 0x38:   // ALU Eb, Gb
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0) return 0;
                len = 1 + n; mem = mod != 3;
                if (!mem) { r.H = H8_ALU_RR; r.R = (byte)rm; r.B = (byte)reg; r.Sc = (byte)(b >> 3); } else { r.H = H8_ALU_MR; r.R = (byte)reg; r.Imm = b >> 3; }
                break;
            case 0x02: case 0x0a: case 0x12: case 0x1a: case 0x22: case 0x2a: case 0x32: case 0x3a:   // ALU Gb, Eb
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0) return 0;
                len = 1 + n; mem = mod != 3;
                if (!mem) { r.H = H8_ALU_RR; r.R = (byte)reg; r.B = (byte)rm; r.Sc = (byte)(b >> 3); } else { r.H = H8_ALU_RM; r.R = (byte)reg; r.Imm = b >> 3; }
                break;
            case 0x04: case 0x0c: case 0x14: case 0x1c: case 0x24: case 0x2c: case 0x34: case 0x3c:   // ALU AL, Ib
                r.H = H8_ALU_RI; r.R = 0; r.Sc = (byte)(b >> 3); r.Imm = Mem[pa + 1]; len = 2; break;
            case 0x80:
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0) return 0;
                mem = mod != 3; r.Imm = Mem[pa + 1 + (uint)n]; len = 2 + n;
                if (!mem) { r.H = H8_ALU_RI; r.R = (byte)rm; r.Sc = (byte)reg; } else { r.H = H8_ALU_MI; r.R = (byte)reg; }
                break;
            case 0xa8: r.H = H_TEST8_RI; r.R = 0; r.Imm = Mem[pa + 1]; len = 2; break;
            case 0xc9: r.H = H_LEAVE; len = 1; break;
            case 0x05: case 0x0d: case 0x15: case 0x1d: case 0x25: case 0x2d: case 0x35: case 0x3d:   // ALU eAX, Iv
                r.R = 0; r.Imm = P32(pa + 1); len = 5; TierAluRI(ref r, (int)(b >> 3)); break;
            case >= 0x40 and <= 0x47: r.H = H_INC; r.R = (byte)(b & 7); len = 1; break;
            case >= 0x48 and <= 0x4f: r.H = H_DEC; r.R = (byte)(b & 7); len = 1; break;
            case >= 0x50 and <= 0x57: r.H = H_PUSH_R; r.R = (byte)(b & 7); len = 1; break;
            case >= 0x58 and <= 0x5f: r.H = H_POP_R; r.R = (byte)(b & 7); len = 1; break;
            case 0x68: r.H = H_PUSH_I; r.Imm = P32(pa + 1); len = 5; break;
            case 0x6a: r.H = H_PUSH_I; r.Imm = Sext8(Mem[pa + 1]); len = 2; break;
            case >= 0x70 and <= 0x7f: r.H = H_JCC8; r.R = (byte)(b & 15); r.Imm = Sext8(Mem[pa + 1]); len = 2; if (!JitSeqJcc) k = 2; break;
            case 0x81: case 0x83:
            {
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0) return 0;
                mem = mod != 3;
                if (b == 0x81) { r.Imm = P32(pa + 1 + (uint)n); len = 5 + n; } else { r.Imm = Sext8(Mem[pa + 1 + (uint)n]); len = 2 + n; }
                if (!mem) { r.R = (byte)rm; TierAluRI(ref r, reg); }
                else { r.R = (byte)reg; r.H = reg == 7 ? H_CMP_MI : H_ALU_MI; }
                break;
            }
            case 0x84:
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0 || mod != 3) return 0;
                r.H = H_TEST8_RR; r.R = (byte)rm; r.B = (byte)reg; len = 2; break;
            case 0x85:
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0) return 0;
                len = 1 + n; mem = mod != 3;
                if (!mem) { r.H = H_TEST_RR; r.R = (byte)rm; r.B = (byte)reg; } else { r.H = H_TEST_MR; r.R = (byte)reg; }
                break;
            case 0x88:
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0) return 0;
                len = 1 + n; mem = mod != 3;
                if (!mem) { r.H = H_MOV8_RR; r.R = (byte)rm; r.B = (byte)reg; } else { r.H = H_MOV8_MR; r.R = (byte)reg; }
                break;
            case 0x89:
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0) return 0;
                len = 1 + n; mem = mod != 3;
                if (!mem) { r.H = H_MOV_RR; r.R = (byte)rm; r.B = (byte)reg; } else { r.H = H_MOV_MR; r.R = (byte)reg; }
                break;
            case 0x8a:
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0) return 0;
                len = 1 + n; mem = mod != 3;
                if (!mem) { r.H = H_MOV8_RR; r.R = (byte)reg; r.B = (byte)rm; } else { r.H = H_MOV8_RM; r.R = (byte)reg; }
                break;
            case 0x8b:
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0) return 0;
                len = 1 + n; mem = mod != 3;
                if (!mem) { r.H = H_MOV_RR; r.R = (byte)reg; r.B = (byte)rm; } else { r.H = H_MOV_RM; r.R = (byte)reg; }
                break;
            case 0x8d:
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0 || mod == 3) return 0;
                len = 1 + n; mem = true; r.H = H_LEA; r.R = (byte)reg; break;
            case 0x90: r.H = H_NOP; len = 1; break;
            case 0x99: r.H = H_CDQ; len = 1; break;
            case 0xa1: case 0xa3:   // MOV eAX, moffs / moffs, eAX (the interpreter charges the memory operand here too)
                r.B = 8; r.X = 8; r.Seg = SEG_DS; r.Disp = P32(pa + 1); r.R = 0; len = 5; mem = true; r.H = b == 0xa1 ? H_MOV_RM : H_MOV_MR; break;
            case 0xa9: r.H = H_TEST_RI; r.R = 0; r.Imm = P32(pa + 1); len = 5; break;
            case >= 0xb8 and <= 0xbf: r.H = H_MOV_RI; r.R = (byte)(b & 7); r.Imm = P32(pa + 1); len = 5; break;
            case 0xc1: case 0xd1: case 0xd3:
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0 || mod != 3) return 0;
                r.R = (byte)rm; r.Sc = (byte)reg;
                if (b == 0xc1) { r.H = H_SHIFT_RI; r.Imm = Mem[pa + 2]; len = 3; } else if (b == 0xd1) { r.H = H_SHIFT_RI; r.Imm = 1; len = 2; } else { r.H = H_SHIFT_RCL; len = 2; }
                break;
            case 0xc2: r.H = H_RET; r.Imm = P16(pa + 1); len = 3; k = 2; break;
            case 0xc3: r.H = H_RET; r.Imm = 0; len = 1; k = 2; break;
            case 0xc6: case 0xc7:
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0 || reg != 0) return 0;
                mem = mod != 3;
                if (b == 0xc6) { if (!mem) return 0; r.H = H_MOV8_MI; r.Imm = Mem[pa + 1 + (uint)n]; len = 2 + n; }
                else { r.Imm = P32(pa + 1 + (uint)n); len = 5 + n; if (!mem) { r.H = H_MOV_RI; r.R = (byte)rm; } else r.H = H_MOV_MI; }
                break;
            case 0xe8: r.H = H_CALL; r.Imm = P32(pa + 1); len = 5; k = 2; break;
            case 0xe9: r.H = H_JMP; r.Imm = P32(pa + 1); len = 5; k = 2; break;
            case 0xeb: r.H = H_JMP; r.Imm = Sext8(Mem[pa + 1]); len = 2; k = 2; break;
            case 0xf6:
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0 || reg != 0) return 0;
                mem = mod != 3; r.Imm = Mem[pa + 1 + (uint)n]; len = 2 + n;
                if (!mem) { r.H = H_TEST8_RI; r.R = (byte)rm; } else r.H = H_TEST8_MI;
                break;
            case 0xf7:
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0) return 0;
                mem = mod != 3;
                if (reg == 0) { r.Imm = P32(pa + 1 + (uint)n); len = 5 + n; if (!mem) { r.H = H_TEST_RI; r.R = (byte)rm; } else r.H = H_TEST_MI; }
                else if ((reg == 2 || reg == 3) && !mem) { r.H = reg == 2 ? H_NOT_R : H_NEG_R; r.R = (byte)rm; len = 2; }
                else return 0;
                break;
            case 0xff:
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0) return 0;
                len = 1 + n; mem = mod != 3;
                switch (reg)
                {
                    case 0: case 1: if (mem) { r.H = H_INCDEC_M; r.Imm = (uint)reg; } else { r.H = reg == 0 ? H_INC : H_DEC; r.R = (byte)rm; } break;
                    case 2: if (mem) r.H = H_CALL_M; else { r.H = H_CALL_R; r.R = (byte)rm; } k = 2; break;
                    case 4: if (mem) r.H = H_JMP_M; else { r.H = H_JMP_R; r.R = (byte)rm; } k = 2; break;
                    case 6: if (mem) r.H = H_PUSH_M; else { r.H = H_PUSH_R; r.R = (byte)rm; } break;
                    default: return 0;
                }
                break;
            case 0x0f:
            {
                uint b2 = Mem[pa + 1];
                if ((b2 & 0xf0) == 0x80) { r.H = H_JCC32; r.R = (byte)(b2 & 15); r.Imm = P32(pa + 2); len = 6; break; }   // (OpTwo's own path: no 0F-table charge)
                if (b2 is not (0xb6 or 0xb7 or 0xbe or 0xbf or (>= 0x90 and <= 0x9f))) return 0;
                if (!_legacy && !ModelAllows0F(b2)) return 0;
                if (_opCost0F != null) cost0f = _opCost0F[b2];
                if ((n = TierModrm(pa + 2, ref r, out mod, out reg, out rm)) == 0) return 0;
                len = 2 + n; mem = mod != 3;
                if (b2 < 0xa0) { r.R = (byte)(b2 & 15); if (!mem) { r.H = H_SETCC_R; r.B = (byte)rm; } else r.H = H_SETCC_M; break; }
                r.Imm = (b2 & 1) | (b2 >= 0xbe ? 2u : 0u); r.R = (byte)reg;
                if (!mem) { r.H = H_MOVX_RR; r.B = (byte)rm; } else r.H = H_MOVX_RM;
                break;
            }
            default: return 0;
        }
    fin:
        if (sego >= 0) { if (!mem) return 0; r.Seg = (byte)sego; }   // (an override on a form with no memory operand: the interpreter's)
        len += np;
        if (len > 8) return 0;   // (the record holds 8 bytes to compare)
        int cost = 1 + (_opCost != null ? _opCost[b] : 0) + (mem ? _memCost : 0) + cost0f;
        if (TierMut == 6 && mem) cost--;
        if ((uint)cost > 255) return 0;
        r.Len = (byte)len; r.Cost = (byte)cost;
        r.Code = Unsafe.ReadUnaligned<ulong>(ref Mem[pa0]) & (ulong.MaxValue >> ((8 - len) << 3));
        return k;
    }
    private static readonly bool NoTierPfx = Environment.GetEnvironmentVariable("X86_TIERPFX") == "0";   // (A/B: without the prefixed forms)

    /// <summary>The 66-prefixed forms (16-bit operand in 32-bit code; no transfer, no stack form): the length after the prefixes, or 0.</summary>
    private int TierDecode16(uint pa, uint b, ref TRec r, out bool mem, out int cost0f)
    {
        int mod, reg, rm, n, len;
        mem = false; cost0f = 0;
        switch (b)
        {
            case 0x01: case 0x09: case 0x11: case 0x19: case 0x21: case 0x29: case 0x31: case 0x39:   // ALU Ew, Gw
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0) return 0;
                mem = mod != 3;
                if (!mem) { r.H = H16_ALU_RR; r.R = (byte)rm; r.B = (byte)reg; r.Sc = (byte)(b >> 3); }
                else { r.H = H16_ALU_MR; r.R = (byte)reg; r.Imm = b >> 3; }
                return 1 + n;
            case 0x03: case 0x0b: case 0x13: case 0x1b: case 0x23: case 0x2b: case 0x33: case 0x3b:   // ALU Gw, Ew
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0) return 0;
                mem = mod != 3;
                if (!mem) { r.H = H16_ALU_RR; r.R = (byte)reg; r.B = (byte)rm; r.Sc = (byte)(b >> 3); }
                else { r.H = H16_ALU_RM; r.R = (byte)reg; r.Imm = b >> 3; }
                return 1 + n;
            case 0x05: case 0x0d: case 0x15: case 0x1d: case 0x25: case 0x2d: case 0x35: case 0x3d:
                r.H = H16_ALU_RI; r.R = 0; r.Sc = (byte)(b >> 3); r.Imm = P16(pa + 1); return 3;
            case >= 0x40 and <= 0x47: r.H = H16_INC; r.R = (byte)(b & 7); return 1;
            case >= 0x48 and <= 0x4f: r.H = H16_DEC; r.R = (byte)(b & 7); return 1;
            case 0x81: case 0x83:
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0) return 0;
                mem = mod != 3;
                if (b == 0x81) { r.Imm = P16(pa + 1 + (uint)n); len = 3 + n; } else { r.Imm = Sext8(Mem[pa + 1 + (uint)n]); len = 2 + n; }
                if (!mem) { r.H = H16_ALU_RI; r.R = (byte)rm; r.Sc = (byte)reg; } else { r.H = H16_ALU_MI; r.R = (byte)reg; }
                return len;
            case 0x85:
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0) return 0;
                mem = mod != 3;
                if (!mem) { r.H = H16_TEST_RR; r.R = (byte)rm; r.B = (byte)reg; } else { r.H = H16_TEST_MR; r.R = (byte)reg; }
                return 1 + n;
            case 0x89:
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0) return 0;
                mem = mod != 3;
                if (!mem) { r.H = H16_MOV_RR; r.R = (byte)rm; r.B = (byte)reg; } else { r.H = H16_MOV_MR; r.R = (byte)reg; }
                return 1 + n;
            case 0x8b:
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0) return 0;
                mem = mod != 3;
                if (!mem) { r.H = H16_MOV_RR; r.R = (byte)reg; r.B = (byte)rm; } else { r.H = H16_MOV_RM; r.R = (byte)reg; }
                return 1 + n;
            case 0x8d:
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0 || mod == 3) return 0;
                mem = true; r.H = H16_LEA; r.R = (byte)reg; return 1 + n;
            case 0xa1: case 0xa3:
                r.B = 8; r.X = 8; r.Seg = SEG_DS; r.Disp = P32(pa + 1); r.R = 0; mem = true; r.H = b == 0xa1 ? H16_MOV_RM : H16_MOV_MR; return 5;
            case >= 0xb8 and <= 0xbf: r.H = H16_MOV_RI; r.R = (byte)(b & 7); r.Imm = P16(pa + 1); return 3;
            case 0xc7:
                if ((n = TierModrm(pa + 1, ref r, out mod, out reg, out rm)) == 0 || reg != 0) return 0;
                mem = mod != 3; r.Imm = P16(pa + 1 + (uint)n);
                if (!mem) { r.H = H16_MOV_RI; r.R = (byte)rm; } else r.H = H16_MOV_MI;
                return 3 + n;
            case 0x0f:
            {
                uint b2 = Mem[pa + 1];
                if (b2 is not (0xb6 or 0xb7 or 0xbe or 0xbf)) return 0;
                if (!_legacy && !ModelAllows0F(b2)) return 0;
                if (_opCost0F != null) cost0f = _opCost0F[b2];
                if ((n = TierModrm(pa + 2, ref r, out mod, out reg, out rm)) == 0) return 0;
                mem = mod != 3;
                r.Imm = (b2 & 1) | (b2 >= 0xbe ? 2u : 0u) | 4u; r.R = (byte)reg;
                if (!mem) { r.H = H_MOVX_RR; r.B = (byte)rm; } else r.H = H_MOVX_RM;
                return 2 + n;
            }
            default: return 0;
        }
    }
    private static void TierAluRR(ref TRec r, int op) { r.Sc = (byte)op; r.H = op switch { 0 => H_ADD_RR, 1 => H_OR_RR, 4 => H_AND_RR, 5 => H_SUB_RR, 6 => H_XOR_RR, 7 => H_CMP_RR, _ => H_ALUV_RR }; }
    private static void TierAluRI(ref TRec r, int op) { r.Sc = (byte)op; r.H = op switch { 0 => H_ADD_RI, 1 => H_OR_RI, 4 => H_AND_RI, 5 => H_SUB_RI, 6 => H_XOR_RI, 7 => H_CMP_RI, _ => H_ALUV_RI }; }
}
