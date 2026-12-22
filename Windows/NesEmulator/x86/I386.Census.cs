// X86_JITCENSUS (cognitive climb X86-JIT, ticket t001): deterministic counts of where compiled blocks are entered and left, what the
// uncompiled steps were declined for, which helpers compiled code calls out of line, and the TLB misses. A measurement build only:
// counts, never times. Off (the default): every test below is on a static readonly bool that is false, which the .NET JIT folds away
// in optimized code, so no counter code is left on any path; the IL emitted for compiled blocks is the same in both modes.
// With X86_JITSYNC=1 the counts repeat exactly from run to run.

using System.Runtime.CompilerServices;
using System.Text;

namespace NesEmulator.X86;

public sealed partial class I386
{
    /// <summary>X86_JITCENSUS: the exit / decline / helper / TLB census (Workshop --x86boot prints the window X86_CENSUSWIN, default 600-1800).</summary>
    public static readonly bool Census = Environment.GetEnvironmentVariable("X86_JITCENSUS") != null;
    /// <summary>X86_INTERPCENSUS=1: the per-address census of interpreted steps (I386.InterpCensus.cs; declared here, above its readers below).</summary>
    public static readonly bool InterpCensus = IcSwitch();
    /// <summary>X86_INTERPCENSUS=1 together with X86_JITCENSUS is refused, loudly: both wrap the same Exec1 step and block-run sites, so the JIT census would lose its data.</summary>
    private static bool IcSwitch()
    {
        if (Environment.GetEnvironmentVariable("X86_INTERPCENSUS") != "1") return false;
        if (!Census) return true;
        Console.Error.WriteLine("interpcensus: REFUSED: X86_INTERPCENSUS=1 and X86_JITCENSUS are both set. The two censuses wrap the same sites and cannot run together: the JIT census runs, the interpreted census is OFF and writes no files. Run them in two separate runs.");
        return false;
    }
    /// <summary>JitTry records its decline path in _jtWhy (X86_TIMEPROBE or a census).</summary>
    private static readonly bool JtWhyOn = PcMachine.TimeProbe || Census || InterpCensus;
    /// <summary>A compiled block entered from Exec1 goes through a counting wrapper (X86_JITSTAT or the census).</summary>
    private static bool JitRunSlow => JitStats || Census || InterpCensus;   // (a property: as a field initializer in this partial file it could run before JitStats / Census were set (partial-file init order), leaving it false: JITSTAT block counts read 0 since d55a8b7e)

    // exits through JExitLink: kind of the exiting instruction x outcome x target page x target has code x target stability
    public const int CK_JMP = 0, CK_JCC = 1, CK_CALL = 2, CK_RET = 3, CK_ICALL = 4, CK_IJMP = 5, CK_FALL = 6, CK_OTHER = 7, CK_N = 8;
    public static readonly string[] CenKindName = { "JMP rel", "Jcc taken", "CALL rel", "RET", "CALL ind", "JMP ind", "fall off region", "other" };
    public const int CO_BUDGET = 0, CO_NOLINK = 1, CO_LINKED = 2, CO_NOCODE = 3, CO_OTHERPAGE = 4, CO_LINKDECL = 5, CO_N = 6;
    public static readonly string[] CenOutName = { "batch end (budget)", "link depth / X86_NOLINK", "linked", "unlinked: no code at target (fetch page)", "unlinked: target off the fetch page", "linked target declined" };
    private const int CX_N = CK_N * CO_N * 2 * 3 * 3;
    // helpers compiled code calls
    public static readonly string[] CenHelpName = { "JInterp (out-of-line instruction)", "JXlat (TLB tag miss)", "JRdSlow", "JWrSlow", "JRdLin", "JWrLin", "JSegLoad (prologue)", "JStill", "JPrep",
        "JGrp2", "JGrp3", "JGrp5", "JLeave", "JFlagOp", "JStk", "JMovSeg", "JRepStr", "JCodeSame", "JImul2", "JCall", "JRet", "JAlu", "JGetCF", "JCond (Cond call)", "JFpu", "JFxMem", "JFxReg", "JMmx",
        "JLimitFault", "JSpecFail", "JSSameLive", "JPhys", "JSpinRam", "CodeWrite (store on a code line; interpreter and compiled)" };
    private const int CH_INTERP = 0, CH_XLAT = 1, CH_RDSLOW = 2, CH_WRSLOW = 3, CH_RDLIN = 4, CH_WRLIN = 5, CH_SEGLOAD = 6, CH_STILL = 7, CH_PREP = 8, CH_GRP2 = 9, CH_GRP3 = 10, CH_GRP5 = 11,
        CH_LEAVE = 12, CH_FLAGOP = 13, CH_STK = 14, CH_MOVSEG = 15, CH_REPSTR = 16, CH_CODESAME = 17, CH_IMUL2 = 18, CH_CALL = 19, CH_RET = 20, CH_ALU = 21, CH_GETCF = 22, CH_COND = 23, CH_FPU = 24,
        CH_FXMEM = 25, CH_FXREG = 26, CH_MMX = 27, CH_LIMFAULT = 28, CH_SPECFAIL = 29, CH_SSLIVE = 30, CH_PHYS = 31, CH_SPINRAM = 32, CH_CODEWRITE = 33, CH_N = 34;
    public static readonly string[] CenWhyName = { "no lookup (sequential skip)", "invalidated block", "entry failed", "entry pending (compile queued earlier)", "compile queued now", "counting toward JITHOT", "new entry",
        "block declined in its prologue", "fetch page not cached, not cacheable" };
    // scalar slots
    private const int CS_STEPS = 0, CS_RUNS = 1, CS_RC_OK = 2, CS_RC_FAIL = 3, CS_RC_END = 4, CS_RC_DECL = 5, CS_EXITOK = 6, CS_EXITFAIL = 7, CS_TLBREFILL = 8, CS_TLBFAULT = 9, CS_FETCHMISS = 10,
        CS_INVVARIANT = 11, CS_XLAT_TLBHIT = 12, CS_INSTR_IN = 13, CS_ENTRY_SAMEPREV = 14, CS_IRQ = 15, CS_N = 16;
    public static readonly string[] CenScalarName = { "Exec1 steps", "block entries from Exec1", "  returned OK", "  returned FAIL (fault raised inside the block)", "  returned END", "  declined in the prologue",
        "exits through JExitOk (after an out-of-line instruction that changed the flow, or an unusable segment)", "exits through JExitFail (fault)", "TLB refills (page walks, interpreter + compiled)", "page faults raised by a translation",
        "fetch-page misses at Exec1 (first fetch on another page)", "invalidated block replaced by a stored variant and run", "JXlat calls that found the page in the TLB (tag miss only)", "guest clock spent inside blocks entered from Exec1, linked blocks included (Cycle delta: cost-model cycles, not instructions)",
        "block entries from Exec1 at the same address as the previous entry", "interrupts delivered (at a batch start)" };
    // layout of the one counter array: scalars, why, helpers, exits, out-of-line by first opcode byte (256, 0F xx as 256 + xx)
    private const int C_SC = 0, C_WHY = C_SC + CS_N, C_HELP = C_WHY + 16, C_EXIT = C_HELP + CH_N, C_OOL = C_EXIT + CX_N, C_POLL = C_OOL + 512, C_CYCLE = C_POLL + 16, C_TOTAL = C_CYCLE + 1;
    // static on purpose: no instance field is added to I386, so its field layout (and with it the machine code of every method, switch off)
    // is the same as without this file. One census per process: two machines in one process (pair runs) add up.
    private static readonly long[] _cen = Census ? new long[C_TOTAL] : Array.Empty<long>();
    private static readonly Dictionary<ulong, uint> _cenLast = new();
    private static uint _cenPrevEntry;
    public long[] CensusSnapshot() { var c = (long[])_cen.Clone(); if (c.Length > 0) c[C_CYCLE] = Cycle; return c; }
    public void CenPoll(int k) => _cen[C_POLL + k]++;
    public static readonly string[] CenPollName = { "batches", "batches where a device poll changed the interrupt request state", "  sound card (Card.Advance)", "  GeForce timing", "  network card (Nic.Poll)", "  floppy (Fdc.Poll)", "  timer (Pit.UpdateIrq)", "  keyboard controller (Kbc.Pump)", "batches with the CPU halted" };
    private bool TlbRefillCensus(int e, uint lpgno) { CenS(CS_TLBREFILL); return TlbRefill(e, lpgno); }

    [MethodImpl(MethodImplOptions.NoInlining)] private static void CenH(int h) => _cen[C_HELP + h]++;
    [MethodImpl(MethodImplOptions.NoInlining)] private static void CenS(int s) => _cen[C_SC + s]++;

    /// <summary>Exec1's step under the census: as Step1(true), counting the steps that ran no compiled block by JitTry's decline path.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int Step1Census()
    {
        Step1Calls++;
        long[] c = _cen;
        c[C_SC + CS_STEPS]++;
        long runs = c[C_SC + CS_RUNS] + c[C_SC + CS_INVVARIANT];
        bool miss = ((ulong)(SegBase[SEG_CS] + NextIp) ^ _ifLaddr) >= 4096 - 16;
        if (miss) c[C_SC + CS_FETCHMISS]++;
        _jtWhy = 0;
        int r = Step1(true);
        if (c[C_SC + CS_RUNS] + c[C_SC + CS_INVVARIANT] == runs) c[C_WHY + (_jtWhy == 0 && miss ? 8 : _jtWhy)]++;
        return r;
    }

    /// <summary>A block entered from Exec1 (JitTry) under the census.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int JitRunCensus(JitCode code, int k)
    {
        if (InterpCensus) return IcRun(code, k);
        long c0 = Cycle;
        int rc = code.Fn(this, k);
        CenRun(code, rc, Cycle - c0);
        return rc;
    }
    private void CenRun(JitCode code, int rc, long instr)
    {
        long[] c = _cen;
        if (rc == JIT_DECLINE) { c[C_SC + CS_RC_DECL]++; _jtWhy = 7; return; }
        c[C_SC + CS_RUNS]++;
        c[C_SC + (rc == OK ? CS_RC_OK : rc == FAIL ? CS_RC_FAIL : CS_RC_END)]++;
        c[C_SC + CS_INSTR_IN] += instr;
        if (code.Start == _cenPrevEntry) c[C_SC + CS_ENTRY_SAMEPREV]++;
        _cenPrevEntry = code.Start;
    }

    /// <summary>The exit classification (reads only: the exiting instruction is decoded again from memory, the target's entry is looked up
    /// without touching the fetch cache or the TLB). Returns the index base of this exit; the caller adds the outcome.</summary>
    private int CenExitClass(JitCode? blk, uint ip, uint nextIp)
    {
        int kind = CK_OTHER; uint site = 0xffffffff;
        uint csb = SegBase[SEG_CS];
        if (blk != null)
        {
            uint pa = (blk.Start & ~0xfffu) | ((csb + ip) & 0xfff);   // (a region never leaves its 4 KB page)
            site = pa;
            if ((pa & 0xfff) < 4096 - 16 && pa + 32 < MemSize)
            {
                var e = new DEntry();
                DcDecode(ref e, pa);
                uint end = ip + e.Len;
                if (blk.C16) end &= 0xffff;
                switch (e.Kind)
                {
                    case DK_JMP: kind = CK_JMP; break;
                    case DK_JCC: kind = nextIp == end ? CK_FALL : CK_JCC; break;
                    case DK_CALL: kind = CK_CALL; break;
                    case DK_RET: kind = CK_RET; break;
                    case DK_GRP5 when e.Reg == 2: kind = CK_ICALL; break;
                    case DK_GRP5 when e.Reg == 4: kind = CK_IJMP; break;
                    case DK_SLOW: kind = CK_OTHER; break;
                    default:
                        if (nextIp == end) kind = CK_FALL;
                        else if (JitFoldsAt(e, pa + e.Len)) { uint e2 = end + 2; if (blk.C16) e2 &= 0xffff; kind = nextIp == e2 ? CK_FALL : CK_JCC; }
                        else kind = CK_OTHER;
                        break;
                }
            }
        }
        uint la = csb + nextIp, la0 = csb + ip;
        int same = (la >> 12) == (la0 >> 12) ? 0 : 1;
        // the target's physical address without side effects: paging off = linear; paging on = the TLB entry if it holds the page
        int code = 2; uint tpa = 0xffffffff;
        bool pg = (Cr0 & CR0_PG) != 0;
        if (!pg) tpa = la;
        else if (same == 0 && site != 0xffffffff) tpa = (site & ~0xfffu) | (la & 0xfff);
        else { uint lp = la >> 12; int te = TlbIdx(lp); if (_tlbLpgno[te] == lp) tpa = _tlbXaddr[te] ^ la; }
        if (tpa != 0xffffffff)
        {
            int ji = JitIndex(tpa);
            ref var en = ref _je[ji];
            code = en.Used && en.Start == tpa && en.C16 == Code16 && en.Pg == pg && _jcd[ji] != null ? 1 : 0;
        }
        int stab = 0;
        if (site != 0xffffffff)
        {
            ulong key = (ulong)site << 1 | (kind == CK_FALL ? 1u : 0u);
            if (_cenLast.TryGetValue(key, out uint prev)) stab = prev == la ? 1 : 2;
            _cenLast[key] = la;
        }
        return ((kind * 2 + same) * 3 + code) * 3 + stab;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CenExitIdx(int cls, int outcome) => C_EXIT + cls * CO_N + outcome;

    /// <summary>JExitLink under the census: the same steps in the same order, plus the counts.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int JExitLinkCensus(uint ip, uint nextIp, long cyc, int st)
    {
        int cls = CenExitClass(_jitCur, ip, nextIp);
        long[] c = _cen;
        Ip = ip; NextIp = nextIp; Cycle = cyc; _steps = st + 1;
        if (st <= 0 || !JitLink || _linkDepth >= 64) { LinkWhy[st <= 0 ? 0 : 1]++; c[CenExitIdx(cls, st <= 0 ? CO_BUDGET : CO_NOLINK)]++; return OK; }
        _steps = st;
        _c16 = Code16; _spm = SpMask;
        uint laddr = SegBase[SEG_CS] + nextIp;
        if (((ulong)laddr ^ _ifLaddr) >= 4096 - 16 && !NoPageLink) LinkPage(laddr, nextIp);
        if (((ulong)laddr ^ _ifLaddr) < 4096 - 16)
        {
            uint paddr = _ifXaddr ^ laddr;
            int ji = JitIndex(paddr);
            ref var en = ref _je[ji];
            if (en.Used && en.Start == paddr && en.C16 == _c16 && en.Pg == ((Cr0 & CR0_PG) != 0) && _jcd[ji] is JitCode code && JitSame(code))
            {
                Ip = nextIp;
                _jitCur = code;
                _linkDepth++;
                int rc = code.Fn(this, en.K);
                _linkDepth--;
                LinkWhy[2]++;
                if (rc != JIT_DECLINE) { c[CenExitIdx(cls, CO_LINKED)]++; return rc; }
                c[CenExitIdx(cls, CO_LINKDECL)]++;
                Ip = ip; Cycle = cyc;
                LinkWhy[((ulong)(SegBase[SEG_CS] + nextIp) ^ _ifLaddr) < 4096 - 16 ? 3 : 4]++;
                _steps = st + 1;
                return OK;
            }
        }
        bool onPage = ((ulong)(SegBase[SEG_CS] + nextIp) ^ _ifLaddr) < 4096 - 16;
        LinkWhy[onPage ? 3 : 4]++;
        c[CenExitIdx(cls, onPage ? CO_NOCODE : CO_OTHERPAGE)]++;
        _steps = st + 1;
        return OK;
    }

    private void CenOol(uint ip)
    {
        long[] c = _cen;
        c[C_HELP + CH_INTERP]++;
        if (_jitCur == null) return;
        uint pa = (_jitCur.Start & ~0xfffu) | ((SegBase[SEG_CS] + ip) & 0xfff);
        if (pa + 8 >= MemSize) return;
        int p = 0; uint b;
        do { b = Mem[pa + (uint)p++]; } while (IsPrefix[b] && p < 5);
        c[C_OOL + (b == 0x0f ? 256 + Mem[pa + (uint)p] : (int)b)]++;
    }

    /// <summary>The census of a frame window: <paramref name="a"/> and <paramref name="b"/> are CensusSnapshot() at its start and end.</summary>
    public static IEnumerable<string> CensusReport(long[] a, long[] b, int frames, string tag)
    {
        long D(int i) => b[i] - a[i];
        string F(long v) => $"{v,12} {(double)v / frames,12:F1}";
        yield return $"census {tag}: {frames} frames; columns: total, per frame";
        for (int i = 0; i < CS_N; i++) if (CenScalarName[i].Length > 0) yield return $"census {tag} | {F(D(C_SC + i))} | {CenScalarName[i]}";
        yield return $"census {tag} | {F(D(C_CYCLE))} | guest clock (Cycle delta: the cost model's cycles, not an instruction count; instructions = batches x batch size)";
        for (int i = 0; i < CenPollName.Length; i++) yield return $"census {tag} | {F(D(C_POLL + i))} | {CenPollName[i]}";
        long un = 0; for (int i = 0; i < 9; i++) un += D(C_WHY + i);
        yield return $"census {tag} | {F(un)} | uncompiled steps (Exec1 steps that ran no block)";
        for (int i = 0; i < 9; i++) yield return $"census {tag} | {F(D(C_WHY + i))} |   why {i}: {CenWhyName[i]}";
        // exits
        long X(Func<int, int, int, int, int, bool> f)
        {
            long s = 0;
            for (int k = 0; k < CK_N; k++) for (int o = 0; o < CO_N; o++) for (int p = 0; p < 2; p++) for (int cd = 0; cd < 3; cd++) for (int sb = 0; sb < 3; sb++)
                if (f(k, o, p, cd, sb)) s += D(C_EXIT + (((k * 2 + p) * 3 + cd) * 3 + sb) * CO_N + o);
            return s;
        }
        long all = X((k, o, p, cd, sb) => true);
        yield return $"census {tag} | {F(all)} | exits through JExitLink (all)";
        yield return $"census {tag} | {F(all + D(C_SC + CS_EXITOK) + D(C_SC + CS_EXITFAIL) + D(C_SC + CS_RC_DECL))} | block exits of every kind (JExitLink + JExitOk + JExitFail + prologue declines; helper faults that return FAIL directly are in 'returned FAIL')";
        for (int o = 0; o < CO_N; o++) { int oo = o; yield return $"census {tag} | {F(X((k, o2, p, cd, sb) => o2 == oo))} |   outcome: {CenOutName[o]}"; }
        yield return $"census {tag} | exits by kind: total/frame | budget | linked | unlinked same page | unlinked other page | of the unlinked: target has code / no code / unknown (TLB) | of all: same target as last time / changed / first";
        for (int k = 0; k < CK_N; k++)
        {
            int kk = k;
            long t = X((k2, o, p, cd, sb) => k2 == kk);
            if (t == 0) continue;
            double pf(long v) => (double)v / frames;
            long bud = X((k2, o, p, cd, sb) => k2 == kk && o == CO_BUDGET), lnk = X((k2, o, p, cd, sb) => k2 == kk && o == CO_LINKED);
            bool Un(int o) => o is CO_NOCODE or CO_OTHERPAGE or CO_NOLINK or CO_LINKDECL;
            long us = X((k2, o, p, cd, sb) => k2 == kk && Un(o) && p == 0), uo = X((k2, o, p, cd, sb) => k2 == kk && Un(o) && p == 1);
            long uc = X((k2, o, p, cd, sb) => k2 == kk && Un(o) && cd == 1), un0 = X((k2, o, p, cd, sb) => k2 == kk && Un(o) && cd == 0), uu = X((k2, o, p, cd, sb) => k2 == kk && Un(o) && cd == 2);
            long s1 = X((k2, o, p, cd, sb) => k2 == kk && sb == 1), s2 = X((k2, o, p, cd, sb) => k2 == kk && sb == 2), s0 = X((k2, o, p, cd, sb) => k2 == kk && sb == 0);
            yield return $"census {tag} | kind {CenKindName[k],-16} | {pf(t),9:F1} | {pf(bud),8:F1} | {pf(lnk),8:F1} | {pf(us),8:F1} | {pf(uo),8:F1} | {pf(uc),8:F1} / {pf(un0),8:F1} / {pf(uu),8:F1} | {pf(s1),8:F1} / {pf(s2),8:F1} / {pf(s0),8:F1}";
        }
        // the M1 question: unlinked exits (they go back through Exec1) by kind x page x has code x stable target
        yield return $"census {tag} | unlinked exits back to Exec1, per frame: kind | same page, code, stable | same page, code, changed | other page, code, stable | other page, code, changed | other page, no code | other page, unknown";
        for (int k = 0; k < CK_N; k++)
        {
            int kk = k;
            bool Un(int o) => o is CO_NOCODE or CO_OTHERPAGE or CO_NOLINK or CO_LINKDECL;
            double q(int p, int cd, int sbm) => (double)X((k2, o, p2, cd2, sb) => k2 == kk && Un(o) && p2 == p && cd2 == cd && (sbm < 0 || (sbm == 1 ? sb == 1 : sb != 1))) / frames;
            if (X((k2, o, p, cd, sb) => k2 == kk && Un(o)) == 0) continue;
            yield return $"census {tag} | unl {CenKindName[k],-16} | {q(0, 1, 1),8:F1} | {q(0, 1, 0),8:F1} | {q(1, 1, 1),8:F1} | {q(1, 1, 0),8:F1} | {q(1, 0, -1),8:F1} | {q(1, 2, -1),8:F1}";
        }
        long hs = 0; for (int h = 0; h < CH_N; h++) hs += D(C_HELP + h);
        yield return $"census {tag} | {F(hs)} | helper calls from compiled code (all kinds below)";
        for (int h = 0; h < CH_N; h++) if (D(C_HELP + h) != 0) yield return $"census {tag} | {F(D(C_HELP + h))} |   {CenHelpName[h]}";
        var ool = Enumerable.Range(0, 512).Where(i => D(C_OOL + i) > 0).OrderByDescending(i => D(C_OOL + i)).Take(24);
        yield return $"census {tag} | out-of-line instructions by opcode, per frame: " + string.Join(" ", ool.Select(i => $"{(i >= 256 ? "0F" : "")}{i & 255:X2}={(double)D(C_OOL + i) / frames:F1}"));
        var sb2 = new StringBuilder();
        for (int i = 0; i < C_TOTAL; i++) { long v = D(i); if (v != 0) sb2.Append(i).Append(':').Append(v).Append(' '); }
        ulong hh = 14695981039346656037UL; for (int i = 0; i < C_TOTAL; i++) { ulong v = (ulong)D(i); for (int j = 0; j < 8; j++) { hh ^= (byte)(v >> (j * 8)); hh *= 1099511628211UL; } }
        yield return $"census {tag} | hash {hh:X16} (all counters of the window; two X86_JITSYNC=1 runs must print the same)";
        yield return $"census {tag} | raw {sb2}";
    }
}
