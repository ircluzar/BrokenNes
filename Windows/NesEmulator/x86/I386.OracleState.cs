// Intel 80386 core: what the lockstep oracle (Workshop --x86oracle) compares and plants (x64 megasprint lane ORC2; our own addition).
//
// PART 1 (reads only): OracleFields = every field of the CPU's save state by name, in the order SaveState writes it, with the x87 / MMX /
// SSE registers, the control words, CR4, the debug registers and the MSRs spelled out (the plain oracle compared the integer registers,
// EFLAGS, the segment caches, CR0/2/3 and the clock only). OracleRules = the documented normalisations (what is NOT compared raw, and why).
//
// PART 2 (tests only, --x86oracle --mutant NAME): planted errors. OracleMutArm wraps the entry function of compiled blocks (JitCode.Fn, the one
// entry both the il and the x64 backend are run through) so that ONE block, at its Nth run, leaves a wrong result behind: a wrong register,
// a wrong flag, a wrong x87 register or a wrong stored dword. OracleStaleCode rewrites an immediate of a compiled block without the
// code-write mark, so the stale compiled code keeps running. OracleMutState flips one bit of a named state field between two chunks.
//
// Nothing in this file is called by the emulator: no switch, no cost, no change to any hash. Part 2 writes CPU state and is reached only
// from the oracle tool with --mutant.

using System;
using System.Collections.Generic;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    /// <summary>Bytes of the CPU's save block before the RAM size field (SaveState's fixed part): the oracle checks the layout against it.</summary>
    public const int OracleCpuFixed = 283, OracleCpuFlagsAt = 40, OracleCpuLazyAt = 259, OracleCpuLazyLen = 24;

    /// <summary>The rules by which a field is NOT compared raw. Printed by the oracle at every start.</summary>
    public static readonly string[] OracleRules =
    {
        "R1 EFLAGS: compared with the lazy flags folded in (PeekFlags, which changes nothing) and masked with the model's FlagsMask; the raw lazy-flag fields (CcOp, CcDst, CcDst2, CcSrc1, CcSrc2, CcMask and the stored Flags word) are NOT compared: two arms may keep the same flags lazy in different ways",
        "R2 x87 double cache (_fd / _fdM / _fdE): the cache itself is NOT compared: it is derived from the 80-bit registers (keyed by their value), never saved, and two arms may fill it at different moments. Compared instead: FDCBAD, the mask of physical registers whose cache entry is keyed by the value the register holds NOW but holds another double than that value converts to (must be 0 on both machines)",
        "R3 TLB, fetch-page cache, code marks, page generations, compiled blocks, visit counters: NOT compared: rebuilt, never saved (not machine state)",
        "R4 save state bytes: the CPU's fixed block is compared with the 28 bytes of rule R1 masked; RAM and the model block through their own hashes; every byte after the CPU block (all devices, the disks' changed sectors) raw",
    };

    /// <summary>What OracleFields lists, as text (printed by the oracle at every start).</summary>
    public string OracleComparedText()
    {
        var s = new List<string>
        {
            "integer: EAX ECX EDX EBX ESP EBP ESI EDI, EIP (next) and IP (current), EFLAGS (rule R1), CPL, CODE16, SPMASK, HALT, INTR",
            "segments: ES CS SS DS FS GS LDT TR, each selector + cached base, limit, flags; IDT and GDT base + limit",
            "control: CR0 CR2 CR3 CR4, DR0-DR7, CYCLE, EXCNO, EXCERR",
        };
        if (_legacy) s.Add("model block: none (legacy CPU model: no CR4 / FPU / MSR state exists)");
        else
        {
            s.Add("x87: FDCBAD (rule R2), the 8 physical registers as bit patterns (64-bit significand + 16-bit sign/exponent), TOP, the empty mask and the forced-valid mask (the raw tags), the tag word as FSTENV gives it, control word, status word (with TOP folded in), last instruction / operand pointers and opcode (FIP FCS FDP FDS FOP)");
            s.Add("MMX: MM0-MM7 are the x87 significands (listed above; their exponent word FFFF is compared too)");
            s.Add("MSR: TSC offset, CESR, CTR0, CTR1" + (_has686 ? ", SYSENTER_CS / ESP / EIP, 28 MTRR, PerfEvtSel0/1, PerfCtr0/1, BIOS_SIGN" : " (no P6 MSRs on this model)"));
            s.Add(_hasSse ? "SSE: XMM0-XMM7 (two 64-bit halves each), MXCSR" : "SSE: none on this model");
            if (_sx) s.Add("386SX: the bus-cycle fraction");
            s.Add("MODEL: a hash of the whole model block as the save state writes it (anything added to it later is compared even if not named here)");
        }
        return string.Join("\n", s);
    }

    /// <summary>Every CPU field of the save state by name (RAM apart), lazy flags folded in without touching them (rule R1).</summary>
    public List<(string name, ulong value)> OracleFields()
    {
        var l = new List<(string, ulong)>(160);
        string[] rn = { "EAX", "ECX", "EDX", "EBX", "ESP", "EBP", "ESI", "EDI" };
        for (int i = 0; i < 8; i++) l.Add((rn[i], R[i]));
        l.Add(("EIP", NextIp)); l.Add(("IP", Ip)); l.Add(("EFLAGS", PeekFlags() & FlagsMask)); l.Add(("CPL", (ulong)(uint)Cpl)); l.Add(("CODE16", Code16 ? 1UL : 0));
        l.Add(("SPMASK", SpMask)); l.Add(("HALT", Halt ? 1UL : 0)); l.Add(("INTR", Intr ? 1UL : 0));
        string[] sn = { "ES", "CS", "SS", "DS", "FS", "GS", "LDT", "TR" };
        for (int i = 0; i < 8; i++) { l.Add((sn[i] + ".sel", SegSel[i])); l.Add((sn[i] + ".base", SegBase[i])); l.Add((sn[i] + ".limit", SegLimit[i])); l.Add((sn[i] + ".flags", SegFlags[i])); }
        l.Add(("IDT.base", IdtBase)); l.Add(("IDT.limit", IdtLimit)); l.Add(("GDT.base", GdtBase)); l.Add(("GDT.limit", GdtLimit));
        l.Add(("CR0", Cr0)); l.Add(("CR2", Cr2)); l.Add(("CR3", Cr3));
        for (int i = 0; i < 8; i++) l.Add(($"DR{i}", Dr[i]));
        l.Add(("CYCLE", (ulong)Cycle)); l.Add(("EXCNO", (uint)Excno)); l.Add(("EXCERR", Excerr));
        if (_legacy) return l;
        l.Add(("CR4", Cr4)); l.Add(("MSR.TSCOFS", (ulong)_tscOffset)); l.Add(("MSR.CESR", _msrCesr)); l.Add(("MSR.CTR0", _msrCtr0Lo)); l.Add(("MSR.CTR1", _msrCtr1Lo));
        for (int i = 0; i < 8; i++) { l.Add(($"FPR{i}.sig(MM{i})", _fm[i])); l.Add(($"FPR{i}.exp", _fe[i])); }
        l.Add(("FTOP", (ulong)(uint)_ftop)); l.Add(("FEMPTY", (ulong)(uint)_fempty)); l.Add(("FTAGVALID", (ulong)(uint)_ftagValid)); l.Add(("FTW", FTagWord()));
        l.Add(("FCW", _fcw)); l.Add(("FSW", (_fsw & ~0x3800u) | (uint)((_ftop & 7) << 11))); l.Add(("FSWRAW", _fsw));
        l.Add(("FIP", _fip)); l.Add(("FCS", _fcs)); l.Add(("FDP", _fdp)); l.Add(("FDS", _fds)); l.Add(("FOP", _fop));
        l.Add(("FDCBAD", OracleFdcBad()));
        if (_has686)
        {
            l.Add(("MSR.SYSENTER_CS", _sysCs)); l.Add(("MSR.SYSENTER_ESP", _sysEsp)); l.Add(("MSR.SYSENTER_EIP", _sysEip));
            for (int i = 0; i < _mtrr.Length; i++) l.Add(($"MSR.MTRR{i}", _mtrr[i]));
            l.Add(("MSR.EVTSEL0", _pmcEvt0)); l.Add(("MSR.EVTSEL1", _pmcEvt1)); l.Add(("MSR.PERFCTR0", _pmc0)); l.Add(("MSR.PERFCTR1", _pmc1)); l.Add(("MSR.BIOS_SIGN", _biosSign));
        }
        if (_hasSse)
        {
            for (int i = 0; i < 8; i++) { l.Add(($"XMM{i}.lo", _xmm[i * 4] | (ulong)_xmm[i * 4 + 1] << 32)); l.Add(($"XMM{i}.hi", _xmm[i * 4 + 2] | (ulong)_xmm[i * 4 + 3] << 32)); }
            l.Add(("MXCSR", _mxcsr));
        }
        if (_sx) l.Add(("SXFRAC", (ulong)(uint)_sxFrac));
        l.Add(("MODEL", ArmHash(ArmModelBytes(), 0, -1, 14695981039346656037UL)));
        return l;
    }

    /// <summary>Rule R2: the physical x87 registers whose double-cache entry is LIVE (keyed by the 80-bit value the register holds now, so the
    /// next St() returns it) and WRONG (not the double that value converts to). 0 on a sound machine, whenever the cache was filled. Reads only.</summary>
    public uint OracleFdcBad()
    {
        uint bad = 0;
        for (int p = 0; p < 8; p++)
            if (_fdM[p] == _fm[p] && _fdE[p] == _fe[p] && BitConverter.DoubleToInt64Bits(_fd[p]) != BitConverter.DoubleToInt64Bits(ExtToDouble(_fm[p], _fe[p]))) bad |= 1u << p;
        return bad;
    }

    /// <summary>The legacy CPU model (no FPU / CR4 / MSR state).</summary>
    public bool OracleLegacy => _legacy;

    /// <summary>Length of the model block in a save state (0 on the legacy model).</summary>
    public int OracleModelLen => ArmModelBytes().Length;

    /// <summary>Linear to physical through CR3 as it is now (4 KB and CR4.PSE 4 MB pages), FFFFFFFF = not present or outside RAM. Reads only.</summary>
    public uint OraclePhys(uint lin)
    {
        if ((Cr0 & 0x80000000u) == 0) return lin < MemSize ? lin : 0xffffffffu;
        uint pda = (Cr3 & 0xfffff000u) + (lin >> 22) * 4; if (pda + 4 > MemSize) return 0xffffffffu;
        uint pde = BitConverter.ToUInt32(Mem, (int)pda); if ((pde & 1) == 0) return 0xffffffffu;
        uint p;
        if ((pde & 0x80) != 0 && (Cr4 & 0x10) != 0) p = (pde & 0xffc00000u) | (lin & 0x3fffff);
        else { uint pta = (pde & 0xfffff000u) + ((lin >> 12) & 0x3ff) * 4; if (pta + 4 > MemSize) return 0xffffffffu; uint pte = BitConverter.ToUInt32(Mem, (int)pta); if ((pte & 1) == 0) return 0xffffffffu; p = (pte & 0xfffff000u) | (lin & 0xfff); }
        return p < MemSize ? p : 0xffffffffu;
    }

    // ======================= PART 2: planted errors (the oracle's --mutant; never reached by the emulator) =======================

    /// <summary>One planted error and what became of it.</summary>
    public sealed class OracleMut
    {
        public string Kind = "";
        public int N = 1000;                 // the block's run (since arming) at which the error is made
        public int RpReg = -1, RpFp = -1; public uint RpXor, RpFlag, RpMem = 0xffffffffu; public long FirstExitCycle = -1, ReplayCycle = -1;   // the edit as made the first time, for the replays
        public int StaleOther, StaleNone;    // codemark replays: the rewrite found another installed block with the instruction / none (nothing stale: no error made)
        public int Bit = 20;                 // alu: the bit of the register that is flipped (bit 0 of a pointer or a counter is too often harmless)
        public bool Fired;
        public long MinEntryCycle = -1;      // replay rule: the first run of Target entered at or after this cycle (and meeting the kind's condition)
        public uint BlockStart; public uint[] BlockAddrs = Array.Empty<uint>(); public bool BlockNative, BlockC16;
        public long RunAtFire, EntryCycle, ExitCycle, FirstEntryCycle; public uint EntryIp, ExitIp;
        public string What = "";
        public Action<I386>? RpAct;          // the edit of the kinds added by the fix pass, replayed as made
        public int FpBit = 40;               // x87any: the significand bit of ST(0) that is flipped (40 = one float ulp, 11 = one double ulp)
        public int Wrapped; public long RunsSeen; public int Fires;
        /// <summary>Why a counted run did not make the error (so "NOT MADE" names its cause): 0 the run did not end normally (fault, exit to the
        /// interpreter) or ran nothing, 7 the block already made an error that left no trace (another block is wanted), 1 the block was under its --mutn'th run, 2 the last instruction run was not one of the block's own (it
        /// ended inside a block it links to), 3 x87 kinds: the run did not change the x87 state, 4 x87 kinds: ST(0) empty / zero / infinite / NaN,
        /// 5 x87 kinds: the next instruction is not an x87 one, 6 the kind's own condition otherwise.</summary>
        public readonly long[] Why = new long[8];
        /// <summary>Blocks (by start address) whose error left no trace in an earlier attempt: the next attempt is made by another block.</summary>
        public HashSet<uint>? Skip;
        public string WhyText() => $"did not end normally {Why[0]}, under --mutn {Why[1]}, ended inside a linked block {Why[2]}, x87 state not changed by the run {Why[3]}, ST(0) empty or special {Why[4]}, next instruction not x87 {Why[5]}, the kind's other condition {Why[6]}, block set aside after an error of its own left no trace {Why[7]}";
        internal object? Target;
        internal readonly List<object> Wraps = new();
        // codemark: the edit (made by OracleStaleCode)
        public uint EditAddr, EditInstr; public byte EditXor; public bool EditReady;
        public bool InBlock(uint pa) => Array.IndexOf(BlockAddrs, pa) >= 0;
    }

    /// <summary>The planted errors made inside a compiled block's run (the tool's list of kinds).</summary>
    public static readonly string[] OracleBlockMutants = { "alu", "flag", "x87", "store", "x87any", "x87exp", "x87cw", "x87top", "x87tag", "x87dc", "mmx", "segld", "segov", "seglim" };
    public static bool OracleX87Kind(string k) => k is "x87" or "x87any" or "x87exp" or "x87cw" or "x87top" or "x87tag" or "x87dc";

    private sealed class OracleWrap
    {
        public I386 Cpu = null!; public OracleMut Mut = null!; public object Code = null!; public Delegate Real = null!; public nint RealFp; public long Runs; public bool X87, Mmx;
        public JitFn Fn = null!;
        public int Run(I386 c, int k)
        {
            var real = (JitFn)Real; var mut = Mut;
            if (k < 0 || mut.Fired || (mut.Target != null && !ReferenceEquals(mut.Target, Code)) || !ReferenceEquals(c, Cpu)) return real(c, k);
            if (mut.Kind == "codemark")
            {   // the block is picked at a run that ENTERS it at a MOV r32, imm32 / PUSH imm32: that instruction runs at every such entry
                var jc = (JitCode)Code; uint ea = (uint)k < (uint)jc.Addrs.Length ? jc.Addrs[k] : 0xffffffffu;
                int r0 = real(c, k); Runs++; mut.RunsSeen++;
                if (mut.Target == null && Runs >= mut.N && r0 == OK && c.OracleImmAt(jc, ea)) { c.OracleMutPick(mut, this); mut.EditInstr = ea; mut.EditAddr = ea + 1; mut.EditXor = 0x10; mut.EditReady = true; mut.RunAtFire = Runs; }
                return r0;
            }
            bool fk = OracleX87Kind(mut.Kind);
            if (fk && !X87) return real(c, k);
            if (mut.Kind == "mmx" && !Mmx) return real(c, k);
            long cy0 = c.Cycle; uint ip0 = c.Ip;
            // (the snapshot is on the stack: a block's run nests the runs of the blocks it links to, this block's own included)
            uint* _r = stackalloc uint[8]; ulong* _f = stackalloc ulong[8];
            for (int i = 0; i < 8; i++) _r[i] = c.R[i];
            int ftop = c._ftop, fempty = c._fempty; uint fsw = c._fsw;
            if (fk || mut.Kind == "mmx") for (int i = 0; i < 8; i++) _f[i] = c._fm[i] ^ c._fe[i];
            uint* _sb = stackalloc uint[8]; uint* _ss = stackalloc uint[8]; for (int i = 0; i < 8; i++) { _sb[i] = c.SegBase[i]; _ss[i] = c.SegSel[i]; }
            uint fcw0 = c._fcw;
            int rc = real(c, k);
            Runs++; mut.RunsSeen++;
            if (!mut.Fired && mut.MinEntryCycle < 0 && (rc != OK || c.Cycle == cy0)) mut.Why[0]++;
            if (mut.Fired || rc != OK || c.Cycle == cy0) return rc;   // (Fired: a block this run linked to has just made the error: once is once)
            if (mut.Target != null && !ReferenceEquals(mut.Target, Code)) return rc;
            if (mut.MinEntryCycle >= 0)
            {   // a replay: the SAME error again (the recorded edit, not the condition evaluated again: a replay cuts the block's runs differently),
                // after the run of the block that reaches the cycle at which the first one left it
                if (cy0 < mut.FirstExitCycle && c.Cycle >= mut.FirstExitCycle) c.OracleMutReplay(mut);
                return rc;
            }
            if (Runs < mut.N) { mut.Why[1]++; return rc; }
            if (mut.Skip != null && mut.Skip.Contains(((JitCode)Code).Start)) { mut.Why[7]++; return rc; }
            // the run of a block goes on through the blocks it links to: the error is made only where the LAST instruction run is one of this
            // block's own (the inner blocks' wrappers return first, so the block that really ran last makes it)
            { uint lp = c.OraclePhys(c.SegBase[SEG_CS] + c.Ip); if (lp == 0xffffffffu || Array.IndexOf(((JitCode)Code).Addrs, lp) < 0) { mut.Why[2]++; return rc; } }
            string? what = null;
            switch (mut.Kind)
            {
                case "alu":
                {   // a register this run of the block changed AND the next instruction reads (a wrong value nothing reads again is not a difference)
                    int rr = c.OracleNextReads();
                    if (rr >= 0 && rr != 4 && c.R[rr] != _r[rr]) { uint bit = 1u << (mut.Bit & 31); c.R[rr] ^= bit; mut.RpReg = rr; mut.RpXor = bit; what = $"register {rr} (changed by this run of the block: {_r[rr]:X8} -> {c.R[rr] ^ bit:X8}; the next instruction, at EIP {c.NextIp:X8}, reads it) left with bit {mut.Bit & 31} flipped: {c.R[rr]:X8}"; }
                }
                    break;
                case "flag": { uint f0 = c.PeekFlags(); what = c.OracleFlipFlag(); if (what != null) mut.RpFlag = (f0 ^ c.PeekFlags()) & (CF | PF | ZF | SF | OF); break; }
                case "x87":
                {
                    bool ch = c._ftop != ftop || c._fempty != fempty || c._fsw != fsw;
                    for (int i = 0; i < 8 && !ch; i++) ch = (c._fm[i] ^ c._fe[i]) != _f[i];
                    int p = c._ftop & 7;
                    // (bit 52: a wrong last bit of the 64-bit significand is rounded away by the next store to a float or double; and only where the
                    // next instruction is an x87 one, so ST(0) is read again)
                    uint npa = c.OraclePhys(c.SegBase[SEG_CS] + c.NextIp); bool nx87 = npa != 0xffffffffu && c.Mem[npa] >= 0xd8 && c.Mem[npa] <= 0xdf;
                    if (ch && nx87 && ((c._fempty >> p) & 1) == 0 && (c._fe[p] & 0x7fff) != 0x7fff && c._fm[p] != 0) { c._fm[p] ^= 1UL << 52; mut.RpFp = p; what = $"x87 ST(0) (physical register {p}; the x87 state was changed by this run of the block, the next instruction at EIP {c.NextIp:X8} is an x87 one) left with significand bit 52 flipped: {c._fe[p]:X4}:{c._fm[p]:X16}"; }
                    break;
                }
                case "x87any": case "x87exp": case "x87cw": case "x87top": case "x87tag": case "x87dc":
                {   // (fix pass, after review REV-ORC2) made where this run of a block with x87 opcodes changed the x87 state. x87any has NO
                    // condition on the next instruction (the old x87 kind is never made where no run of an x87 block ends before an x87
                    // instruction: StarCraft) and flips ONE FLOAT ULP by default (bit 40; --x87bit), the size of an emitter's rounding error
                    bool ch = c._ftop != ftop || c._fempty != fempty || c._fsw != fsw || c._fcw != fcw0;
                    for (int i = 0; i < 8 && !ch; i++) ch = (c._fm[i] ^ c._fe[i]) != _f[i];
                    if (!ch) break;
                    int p = c._ftop & 7; ulong fb = 1UL << (mut.FpBit & 63);
                    uint npa = c.OraclePhys(c.SegBase[SEG_CS] + c.NextIp); bool nx87 = npa != 0xffffffffu && c.Mem[npa] >= 0xd8 && c.Mem[npa] <= 0xdf;
                    bool st0 = ((c._fempty >> p) & 1) == 0 && (c._fe[p] & 0x7fff) != 0x7fff && c._fm[p] != 0;
                    string nxt = $"the next instruction at EIP {c.NextIp:X8} is {(nx87 ? "an x87 one" : "NOT an x87 one")}";
                    if (mut.Kind == "x87any" && st0) { c._fm[p] ^= fb; mut.RpAct = x => x._fm[p] ^= fb; what = $"x87 ST(0) (physical register {p}; the x87 state was changed by this run of the block; {nxt}) left with significand bit {mut.FpBit & 63} flipped: {c._fe[p]:X4}:{c._fm[p]:X16}"; }
                    else if (mut.Kind == "x87exp" && st0 && nx87) { c._fe[p] ^= 1; mut.RpAct = x => x._fe[p] ^= 1; what = $"x87 ST(0) (physical register {p}) left with exponent bit 0 flipped: {c._fe[p]:X4}:{c._fm[p]:X16}; {nxt}"; }
                    else if (mut.Kind == "x87cw" && nx87) { c._fcw ^= 0x400; mut.RpAct = x => x._fcw ^= 0x400; what = $"x87 control word left with rounding-control bit 10 flipped: {c._fcw:X4}; {nxt}"; }
                    else if (mut.Kind == "x87top" && nx87) { c._ftop = (c._ftop + 1) & 7; mut.RpAct = x => x._ftop = (x._ftop + 1) & 7; what = $"x87 TOP left one too high: {p} -> {c._ftop}; {nxt}"; }
                    else if (mut.Kind == "x87tag" && st0 && nx87) { c._fempty ^= 1 << p; mut.RpAct = x => x._fempty ^= 1 << p; what = $"x87 ST(0) (physical register {p}) left marked empty: FEMPTY {c._fempty:X2}; {nxt}"; }
                    else if (mut.Kind == "x87dc" && st0 && c._fdM[p] == c._fm[p] && c._fdE[p] == c._fe[p] && c._fd[p] != 0)
                    { double was = c._fd[p]; c._fd[p] = was * 1.5; mut.RpAct = x => { if (x._fdM[p] == x._fm[p] && x._fdE[p] == x._fe[p]) x._fd[p] *= 1.5; }; what = $"the double cache of x87 ST(0) (physical register {p}) left wrong with its key kept (rule R2: FDCBAD): {was:R} -> {c._fd[p]:R} for {c._fe[p]:X4}:{c._fm[p]:X16}; {nxt}"; }
                    break;
                }
                case "mmx":
                {   // an MMX register this run of a block with MMX opcodes wrote: bit 33 flipped
                    for (int i = 0; i < 8 && what == null; i++)
                        if ((c._fm[i] ^ c._fe[i]) != _f[i] && c._fe[i] == 0xffff) { int q = i; c._fm[q] ^= 1UL << 33; mut.RpAct = x => x._fm[q] ^= 1UL << 33; what = $"MM{q} (written by this run of the block) left with bit 33 flipped: {c._fm[q]:X16}"; }
                    break;
                }
                case "segld":
                {   // a segment register this run of the block loaded (selector or base changed): its cached base bit 12 flipped
                    for (int i = 0; i < 6 && what == null; i++)
                        if (i != SEG_CS && (c.SegBase[i] != _sb[i] || c.SegSel[i] != _ss[i])) { int q = i; c.SegBase[q] ^= 0x1000; c.SegGen++; mut.RpAct = x => { x.SegBase[q] ^= 0x1000; x.SegGen++; }; what = $"segment register {q} (loaded by this run of the block: selector {_ss[q]:X4} -> {c.SegSel[q]:X4}) left with cached base bit 12 flipped: {c.SegBase[q]:X8}"; }
                    break;
                }
                case "segov":
                {   // the segment the next instruction names with an override prefix (26 ES, 64 FS, 65 GS): its cached base bit 4 flipped
                    uint npa = c.OraclePhys(c.SegBase[SEG_CS] + c.NextIp); if (npa == 0xffffffffu) break;
                    byte b0 = c.Mem[npa]; int q = b0 == 0x26 ? 0 : b0 == 0x64 ? 4 : b0 == 0x65 ? 5 : -1;
                    if (q >= 0) { c.SegBase[q] ^= 0x10; c.SegGen++; mut.RpAct = x => { x.SegBase[q] ^= 0x10; x.SegGen++; }; what = $"segment register {q} (the next instruction at EIP {c.NextIp:X8} has prefix {b0:X2}) left with cached base bit 4 flipped: {c.SegBase[q]:X8}"; }
                    break;
                }
                case "seglim":
                {   // the cached limit of DS cut to 0FFF (an emitter that writes a wrong limit); the segment generation is not moved
                    if (c.SegLimit[3] > 0xfff && c.R[4] != 0) { uint was = c.SegLimit[3]; c.SegLimit[3] = 0xfff; mut.RpAct = x => x.SegLimit[3] = 0xfff; what = $"DS left with cached limit {was:X8} -> 00000FFF (segment generation not moved)"; }
                    break;
                }
                case "store":
                {
                    uint sp0 = _r[4] & c.SpMask, sp1 = c.R[4] & c.SpMask; int w = c.SpMask == 0xffff ? 2 : 4;
                    if (sp0 - sp1 == (uint)w)
                    {
                        uint pa = c.OraclePhys(c.SegBase[SEG_SS] + sp1);
                        if (pa != 0xffffffffu && pa + 4 <= c.MemSize && pa >= 0x1000 && !(pa >= 0xa0000 && pa < 0x100000)) { c.Mem[pa] ^= 1; c.RamWritten(pa, 1); mut.RpMem = pa; what = $"the {w}-byte value this run of the block pushed at SS:{sp1:X8} (RAM {pa:X8}) left with bit 0 flipped"; }
                    }
                    break;
                }
            }
            if (what == null)
            {
                int why = 6;
                if (OracleX87Kind(mut.Kind))
                {
                    bool ch = c._ftop != ftop || c._fempty != fempty || c._fsw != fsw || c._fcw != fcw0; for (int i = 0; i < 8 && !ch; i++) ch = (c._fm[i] ^ c._fe[i]) != _f[i];
                    int p = c._ftop & 7; uint npa = c.OraclePhys(c.SegBase[SEG_CS] + c.NextIp);
                    why = !ch ? 3 : !(((c._fempty >> p) & 1) == 0 && (c._fe[p] & 0x7fff) != 0x7fff && c._fm[p] != 0) && mut.Kind is not ("x87cw" or "x87top") ? 4 : !(npa != 0xffffffffu && c.Mem[npa] >= 0xd8 && c.Mem[npa] <= 0xdf) && mut.Kind is not ("x87any" or "x87dc") ? 5 : 6;
                }
                mut.Why[why]++;
                return rc;
            }
            c.OracleMutPick(mut, this);
            if (mut.Fires == 0) { mut.FirstEntryCycle = cy0; mut.FirstExitCycle = c.Cycle; }
            mut.Fired = true; mut.Fires++; mut.RunAtFire = Runs; mut.EntryCycle = cy0; mut.ExitCycle = c.Cycle; mut.EntryIp = ip0; mut.ExitIp = c.NextIp; mut.What = what;
            return rc;
        }
    }

    /// <summary>The register the next instruction reads, for the common one-byte and ModRM forms (PUSH r, INC / DEC r, MOV and the two-operand ALU
    /// forms 01 03 09 0B 21 23 29 2B 31 33 39 3B 85 89 8B); -1 = another form.</summary>
    private int OracleNextReads()
    {
        uint pa = OraclePhys(SegBase[SEG_CS] + NextIp); if (pa == 0xffffffffu || pa + 2 >= MemSize || (pa & 0xfff) > 0xff0 || Code16) return -1;
        byte b0 = Mem[pa], m = Mem[pa + 1]; int mod = m >> 6, reg = (m >> 3) & 7, rm = m & 7;
        if (b0 >= 0x40 && b0 <= 0x57) return b0 & 7;
        if (b0 == 0x8b || b0 == 0x03 || b0 == 0x0b || b0 == 0x23 || b0 == 0x2b || b0 == 0x33 || b0 == 0x3b) return mod == 3 ? rm : rm != 4 && !(mod == 0 && rm == 5) ? rm : -1;   // (the source register, or the base of the address)
        if (b0 == 0x89 || b0 == 0x01 || b0 == 0x09 || b0 == 0x21 || b0 == 0x29 || b0 == 0x31 || b0 == 0x39 || b0 == 0x85) return reg;
        return -1;
    }
    /// <summary>A planted error that left no trace (the tool saw both machines equal in every compared thing afterwards): every wrapper comes off, a
    /// stale block (codemark) gets its code-write mark after all, and the tool arms a fresh one.</summary>
    public void OracleMutRetire(OracleMut mut)
    {
        OracleMutDisarm(mut, keepTarget: false);
        if (mut.Kind == "codemark" && mut.EditReady && mut.EditAddr < MemSize) RamWritten(mut.EditAddr, 1);
    }

    /// <summary>Replay: make the recorded error again, now (the tool calls this too, when a replay reaches the cycle through interpreted steps).</summary>
    public void OracleMutReplay(OracleMut mut)
    {
        if (mut.Fired || mut.Fires == 0) return;
        if (mut.RpReg >= 0) R[mut.RpReg] ^= mut.RpXor;
        if (mut.RpFlag != 0) { uint f = GetFlags(); SetFlags(~f & mut.RpFlag, f & mut.RpFlag); }
        if (mut.RpFp >= 0) _fm[mut.RpFp] ^= 1UL << 52;
        if (mut.RpMem != 0xffffffffu) { Mem[mut.RpMem] ^= 1; RamWritten(mut.RpMem, 1); }
        mut.RpAct?.Invoke(this);
        mut.Fired = true; mut.Fires++; mut.ReplayCycle = Cycle;
    }

    private void OracleMutPick(OracleMut mut, OracleWrap w)
    {
        if (mut.Target != null) return;
        var code = (JitCode)w.Code;
        mut.Target = code; mut.BlockStart = code.Start; mut.BlockAddrs = (uint[])code.Addrs.Clone(); mut.BlockNative = code.Native; mut.BlockC16 = code.C16;
    }

    /// <summary>The flag the next instruction reads (Jcc, SETcc, CMOVcc, ADC, SBB, PUSHF, LAHF), flipped so that the instruction goes the other way; null = it reads none
    /// (or flipping one flag would not change it).</summary>
    private string? OracleFlipFlag()
    {
        uint pa = OraclePhys(SegBase[SEG_CS] + NextIp); if (pa == 0xffffffffu || pa + 2 >= MemSize || (pa & 0xfff) > 0xff0) return null;
        byte b0 = Mem[pa], b1 = Mem[pa + 1]; int cc = -1; uint bit = 0; string ins = "";
        if (b0 >= 0x70 && b0 <= 0x7f) { cc = b0 & 15; ins = "Jcc"; }
        else if (b0 == 0x0f && b1 >= 0x80 && b1 <= 0x8f) { cc = b1 & 15; ins = "Jcc near"; }
        else if (b0 == 0x0f && b1 >= 0x90 && b1 <= 0x9f) { cc = b1 & 15; ins = "SETcc"; }
        else if (b0 == 0x0f && b1 >= 0x40 && b1 <= 0x4f) { cc = b1 & 15; ins = "CMOVcc"; }
        else if (b0 is 0x9c or 0x9f || (b0 & 0xe4) == 0x10) { bit = CF; ins = b0 == 0x9c ? "PUSHF" : b0 == 0x9f ? "LAHF" : "ADC/SBB"; }
        else return null;
        uint f = PeekFlags();   // (nothing is folded unless the flag is really flipped: folding alone must not be part of the error)
        if (cc >= 0) switch (cc >> 1)
        {
            case 0: bit = OF; break;
            case 1: bit = CF; break;
            case 2: bit = ZF; break;
            case 3: bit = (f & ZF) == 0 ? CF : (f & CF) == 0 ? ZF : 0; break;
            case 4: bit = SF; break;
            case 5: bit = PF; break;
            case 6: bit = SF; break;
            case 7: bit = (f & ZF) == 0 ? SF : 0; break;
        }
        if (bit == 0) return null;
        if ((f & bit) != 0) SetFlags(0, bit); else SetFlags(bit, 0);
        return $"EFLAGS bit {bit:X} flipped ({f & FlagsMask:X} -> {GetFlags() & FlagsMask:X}) where the next instruction ({ins}, bytes {b0:X2} {b1:X2} at EIP {NextIp:X8}) reads it";
    }

    /// <summary>Compiled blocks now in the table (distinct).</summary>
    private List<JitCode> OracleCodes()
    {
        var seen = new HashSet<JitCode>(); var l = new List<JitCode>();
        foreach (var c in _jcd) if (c != null && c.Fn != null && seen.Add(c)) l.Add(c);
        return l;
    }
    public int OracleBlockCount => OracleCodes().Count;
    /// <summary>--strictflags: the stored EFLAGS word as it is (not folded) and the mask of the flags that are lazy now. Read only.</summary>
    public uint OracleStoredFlags => _h.Flags & FlagsMask;
    public uint OracleLazyMask => (uint)_h.CcMask;

    /// <summary>Arm a planted error of the given kind (alu | flag | x87 | store | codemark): every compiled block now in the table gets a counting
    /// wrapper around its entry function; the first block that reaches its Nth run since now and meets the kind's condition makes the error,
    /// once (codemark: is picked, the tool then calls OracleStaleCode). Returns the number of blocks wrapped.</summary>
    public int OracleMutArm(OracleMut mut)
    {
        foreach (var code in OracleCodes())
        {
            if (code.Fn.Target is OracleWrap) continue;
            var w = new OracleWrap { Cpu = this, Mut = mut, Code = code, Real = code.Fn, RealFp = (nint)code.Fp };
            foreach (uint a in code.Addrs) if (a < MemSize && Mem[a] >= 0xd8 && Mem[a] <= 0xdf) w.X87 = true;
            foreach (uint a in code.Addrs) if (a + 1 < MemSize && Mem[a] == 0x0f && ((Mem[a + 1] >= 0x60 && Mem[a + 1] <= 0x7f && Mem[a + 1] != 0x77) || (Mem[a + 1] >= 0xd1 && Mem[a + 1] <= 0xfe))) w.Mmx = true;
            w.Fn = w.Run;
            code.Fn = w.Fn; code.Fp = null;
            mut.Wraps.Add(w);
        }
        mut.Wrapped = mut.Wraps.Count;
        return mut.Wrapped;
    }

    /// <summary>Take every wrapper off but the target block's (keep = true: the replays need it), or all of them.</summary>
    public void OracleMutDisarm(OracleMut mut, bool keepTarget)
    {
        for (int i = mut.Wraps.Count - 1; i >= 0; i--)
        {
            var w = (OracleWrap)mut.Wraps[i]; var code = (JitCode)w.Code;
            if (keepTarget && ReferenceEquals(code, mut.Target)) continue;
            if (ReferenceEquals(code.Fn, w.Fn)) { code.Fn = (JitFn)w.Real; code.Fp = (delegate* managed<I386, int, int>)w.RealFp; }
            mut.Wraps.RemoveAt(i);
        }
    }

    /// <summary>Replay: the same error again, by the rule "the first run of the target block entered at or after the cycle it was entered at the first time".</summary>
    public bool OracleMutRearm(OracleMut mut)
    {
        mut.MinEntryCycle = mut.FirstEntryCycle;
        mut.Fired = Cycle >= mut.FirstExitCycle;   // (a checkpoint taken after the error already holds it)
        if (mut.Target is not JitCode code) return false;
        return code.Fn?.Target is OracleWrap;   // (false: the block was compiled again or dropped: the wrapper is gone)
    }

    /// <summary>Is the target block still the code installed at its start address?</summary>
    public bool OracleMutTargetLive(OracleMut mut) => mut.Target is JitCode code && _jcd[JitIndex(code.Start)] == code;

    /// <summary>codemark: is the instruction at RAM address a (one of the block's) a 32-bit MOV r32, imm32 (not ESP) or PUSH imm32, whole on its page?</summary>
    private bool OracleImmAt(JitCode code, uint a)
    {
        if (code.C16 || a == 0xffffffffu || a + 5 > MemSize || (a & 0xfff) >= 0xff8) return false;
        byte b = Mem[a];
        return (b >= 0xb8 && b <= 0xbf && b != 0xbc) || b == 0x68;
    }
    public bool OracleStalePick(OracleMut mut) => mut.EditReady;

    /// <summary>codemark: rewrite the picked immediate byte in RAM. marked = false (the planted error): the target byte is written WITHOUT the code-write mark
    /// and the block is stamped as checked (as if a store had skipped its mark), so the compiled block does not see the change.
    /// marked = true (the control, and the interpreter arm): written the way a device writes RAM, the page's generation moves on.</summary>
    public void OracleStaleCode(OracleMut mut, bool marked)
    {
        if (!mut.EditReady || mut.EditAddr >= MemSize) return;
        Mem[mut.EditAddr] ^= mut.EditXor;
        if (marked) RamWritten(mut.EditAddr, 1);
        else if (mut.Target is JitCode code && _jcd[JitIndex(code.Start)] == code) JitStamp(code);   // (the block takes the generations of now without comparing its bytes)
        else
        {   // (a replay whose reload dropped the picked block: whichever installed block holds the instruction now is the stale one)
            mut.StaleOther = 0;
            foreach (var c2 in OracleCodes()) if (Array.IndexOf(c2.Addrs, mut.EditInstr) >= 0) { JitStamp(c2); mut.StaleOther++; }
            if (mut.StaleOther == 0) mut.StaleNone++;
        }
    }

    /// <summary>codemark, replay from a checkpoint taken AFTER the rewrite (the load made every block compare its bytes): the target block is stamped
    /// as checked again, so it stays stale as it was the first time. False = it is no longer the code installed at its address.</summary>
    public bool OracleRestale(OracleMut mut)
    {
        if (mut.Target is not JitCode code || _jcd[JitIndex(code.Start)] != code) return false;
        JitStamp(code); code.SpecFail = false;
        return true;
    }

    /// <summary>State errors made between two chunks (they prove the comparator sees a field class, not that compiled code is checked).</summary>
    public static readonly string[] OracleStateMutants = { "ebx", "foldflags", "eflags", "fpr", "fpexp", "ftop", "ftag", "fcw", "fsw", "fop", "mmx", "xmm", "mxcsr", "cr4", "cr2", "dr", "msr", "segbase", "seglimit", "gdt", "tsc", "fdc", "tlb" };
    public bool OracleMutState(string what)
    {
        switch (what)
        {
            case "ebx": R[3] ^= 0x100; return true;
            case "foldflags": GetFlags(); return true;   // NOT an error: the lazy flags folded into EFLAGS on one machine only (does the machine depend on HOW its flags are kept?)
            case "eflags": { uint f = GetFlags(); if ((f & PF) != 0) SetFlags(0, PF); else SetFlags(PF, 0); return true; }
            case "segbase": SegBase[SEG_GS] ^= 0x1000; SegGen++; return true;
            case "seglimit": SegLimit[SEG_ES] ^= 0x10; SegGen++; return true;
            case "gdt": GdtLimit ^= 8; return true;
            case "cr2": Cr2 ^= 4; return true;
            case "dr": Dr[3] ^= 0x10; return true;
            case "tlb": TlbClear(); return true;   // NOT an error (rule R3: not machine state): a control, must make no difference
        }
        if (_legacy) return false;
        switch (what)
        {
            case "fpr": _fm[(_ftop + 7) & 7] ^= 1; return true;      // ST(7): a register no instruction is likely to read soon
            case "fpexp": _fe[(_ftop + 7) & 7] ^= 1; return true;
            case "ftop": _ftop = (_ftop + 1) & 7; return true;
            case "ftag": _fempty ^= 1 << ((_ftop + 7) & 7); return true;
            case "fcw": _fcw ^= 0x400; return true;
            case "fsw": _fsw ^= 0x4000; return true;
            case "fop": _fop ^= 1; return true;
            case "mmx": _fm[3] ^= 0x8000000000000000UL; return true;
            case "cr4": Cr4 ^= 0x200; return true;
            case "tsc": _tscOffset ^= 1; return true;
            case "msr": if (_has686) { _sysEip ^= 1; return true; } _msrCesr ^= 1; return true;
            case "xmm": if (!_hasSse) return false; _xmm[7 * 4 + 3] ^= 1; return true;
            case "mxcsr": if (!_hasSse) return false; _mxcsr ^= 0x8000; return true;
            // rule R2: a wrong double in a LIVE cache entry of ST(0) (the entry is filled first, as St() would)
            case "fdc": { int p = _ftop & 7; if (_fdM[p] != _fm[p] || _fdE[p] != _fe[p]) { _fd[p] = ExtToDouble(_fm[p], _fe[p]); _fdM[p] = _fm[p]; _fdE[p] = _fe[p]; } _fd[p] = _fd[p] * 1.5 + 1; return true; }
        }
        return false;
    }
}
