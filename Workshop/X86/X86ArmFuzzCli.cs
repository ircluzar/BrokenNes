using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using NesEmulator.X86;

namespace BrokenNes.Workshop.X86;

/// <summary>
/// <c>--x86armfuzz [--arm A,B] [--seeds N] [--first S] [--shard K] [--jobs J] [--passes P] [--hot H] [--nostat] [--detail D] [--mutant NAME|all|list] [--mutcases N] [--out FILE]</c>:
/// the random-block fuzzer of the x64 megasprint (lane L9). It compares any two ARMS (interp | il | x64, see X86Arms.cs) on random guest programs.
/// <para>Each seed is one program: 32-bit protected mode (paging on in 3 of 4, a device window at A0000 in 1 of 2, expand-down flat DS/ES/SS as
/// Win98's in 1 of 5, their limit inside a page that is in use), 3-7 functions spread over up to 32 code pages (some straddle a page), called from a counted main loop so the code gets hot and is
/// compiled while it runs. The functions are random instructions of every integer form the emitter must get right (ALU / MOV / MOVZX / LEA / XCHG /
/// INC / DEC / NEG / NOT / MUL / DIV / IMUL / shifts and rotates / SHLD / SHRD / BT* / BSF / BSR / SETcc / CMOVcc / flag ops / stack / string ops with
/// REP / BSWAP / XADD / CMPXCHG, 8-, 16- and 32-bit, register and memory operands that split over pages, FS / GS / address-size prefixes), x87 and MMX
/// templates, Jcc skips, CMP + Jcc folds, counted loops, LOOP / JECXZ, direct / indirect / table calls, RET n, software interrupts, and faults taken
/// from compiled code late in the run (#DE, #PF, #GP, #UD).</para>
/// <para>Both arms run the program in the same random batches (1 to 2000 instructions) with interrupts raised at the same batch starts. After EVERY
/// batch the architectural state (registers, EFLAGS, segments, control registers, the instruction clock, FPU / MMX), the data, stack and low
/// windows of RAM and the device's access log are hashed; after every pass all of RAM. A program runs --passes times (2) from the same start, so the
/// second pass runs compiled from its first instruction. Each arm runs alone in child processes and writes one line per seed; the parent compares
/// the lines, and for a seed that differs replays both arms to name the first differing batch, then the first differing instruction, with the fields and bytes.</para>
/// <para><c>--mutant</c>: planted mutants the fuzzer must catch, in arm A only. T = translation (one instruction of the program is replaced by a
/// near miss of the same length: what a backend that mis-encodes that form would run), S = state (a bit of state flipped in the middle of a
/// batch: what a wrong exit / sync would leave), E = a mutant switch inside the IL compiler (X86_TWINMUT, X86_M7LOMUT; il arm only).</para>
/// Exit 0 = no difference (or every mutant caught), 1 = differences (or a mutant missed), 64 = an arm was refused.
/// </summary>
internal static partial class X86ArmFuzzCli   // T1-tests: partial (the directed templates of the lanes and of their reviews live in X86ArmFuzzCli.*.cs)
{
    private const int MemSize = 0x400000;
    /// <summary>Bumped whenever the generator changes what a seed means (a report names it with its seeds).</summary>
    private const int GenVersion = 6;   // (5, NET200: the join x64-w3 + the net; review-S1 hook before review-S3 as in the join; T1 templates 9, 10 changed, 11 - 13 new)
    // was 4:   // (4: T1 templates 8, 9, 10 exist behind X86_ARMFUZZ_T1; bins t6 / t7 still print 3)
    private const uint Gdt = 0x1000, Idt = 0x2000, Stubs = 0x3000, Low16 = 0x6400, XdLimit = 0x63FF, Sys = 0x7000, Cnt = 0x7100, Vars = 0x7200, Zero = 0x7300,
        Pd = 0x10000, Pt = 0x11000, StackTop = 0x7F000, Code = 0x100000, Data = 0x200000, Table = Data + 0xF000, Unmapped = 0x3FE000, Far = 0x300000;

    // ---------------- the device ----------------

    private sealed partial class Bus : IX86Bus, IX86TimerPorts
    {
        public bool Dev; public int Irqs;
        public readonly byte[] D = new byte[0x20000]; public long N; public ulong H = 1469598103934665603;
        public void Reset() { Array.Clear(D); N = 0; H = 1469598103934665603; Irqs = 0; if (PitOn) PitReset(); }
        public byte In8(int port) => PitOn ? PitIn(port) : (byte)0xff; public void Out8(int port, byte v) { if (PitOn) PitOut(port, v); }   // FORMS7 (X86ArmFuzzCli.Pit.cs)
        public ushort In16(int port) => 0xffff; public void Out16(int port, ushort v) { }
        public uint In32(int port) => 0xffffffff; public void Out32(int port, uint v) { }
        public bool MapsIoMem => Dev;
        private static int Ix(uint a) => (int)(a & 0x1ffff);
        private void Mix(uint a, uint v, int k) { N++; H = (H ^ a ^ (ulong)v << 32 ^ (ulong)k << 60) * 1099511628211; }
        // every access is logged with its kind and WIDTH (a split, merged, dropped, repeated or reordered device access shows), and a read
        // returns the byte mixed with the access count (a dropped / repeated read changes what the guest sees)
        // lane CLK (X86_ARMFUZZ_CLK=1; the review REV-B2's name X86_ARMFUZZ_REVCLK=1 too): the device sees the CPU's clock, as PcMachine.Clock (X86ArmFuzzCli.Clk.cs)
        public static readonly bool Clk = Environment.GetEnvironmentVariable("X86_ARMFUZZ_CLK") == "1" || Environment.GetEnvironmentVariable("X86_ARMFUZZ_REVCLK") == "1";
        public I386? RevCpu;   // (REV-B2's templates: a write to device address A1FF8 raises the CPU's interrupt line; lane CLK: the clock)
        public long ClkReads, ClkWrites;
        public byte MemRead8(uint a) { Mix(a, 0, 1); if (Clk && RevCpu != null) { ClkReads++; Mix(a, (uint)RevCpu.Cycle, 5); return (byte)(D[Ix(a)] ^ (byte)N ^ (byte)RevCpu.Cycle); } return (byte)(D[Ix(a)] ^ (byte)N); }
        public void MemWrite8(uint a, byte v) { Mix(a, v, 2); if (Clk && RevCpu != null) { ClkWrites++; Mix(a, (uint)RevCpu.Cycle, 6); } D[Ix(a)] = v; if (RvBOn && RevCpu != null && a == 0xA1FF8) RevCpu.RaiseIrq(); }
        public ushort MemRead16(uint a) { Mix(a, 16, 3); return (ushort)(MemRead8(a) | MemRead8(a + 1) << 8); }
        public void MemWrite16(uint a, ushort v) { Mix(a, 16, 4); MemWrite8(a, (byte)v); MemWrite8(a + 1, (byte)(v >> 8)); }
        public uint MemRead32(uint a) { Mix(a, 32, 3); return (uint)(MemRead8(a) | MemRead8(a + 1) << 8 | MemRead8(a + 2) << 16 | MemRead8(a + 3) << 24); }
        public void MemWrite32(uint a, uint v) { Mix(a, 32, 4); MemWrite8(a, (byte)v); MemWrite8(a + 1, (byte)(v >> 8)); MemWrite8(a + 2, (byte)(v >> 16)); MemWrite8(a + 3, (byte)(v >> 24)); }
        public int AckIrq() => 0x20 + (Irqs++ & 7);
    }

    // ---------------- mutation sites (translation mutants) ----------------

    private const int S_ALU = 1, S_GRP1 = 2, S_JCC = 3, S_SETCC = 4, S_SHIFT = 5, S_IMM = 6, S_DISP = 7, S_RR = 8, S_DIR = 9, S_WBIT = 10, S_MOVX = 11,
        S_INCDEC = 12, S_GRP3 = 13, S_STR = 14, S_REP = 15, S_FLAGOP = 16, S_SIB = 17, S_PUSHPOP = 18, S_XCHG = 19, S_BT = 20, S_SHLD = 21, S_CDQ = 22,
        S_FPU = 23, S_RETIMM = 24, S_LOOP = 25, S_CMOV = 26, S_MMX = 27, S_IMUL = 28;

    private sealed record Mutant(string Name, char Kind, int Site, Func<byte, int>? Tr, int State, string? EnvK, string? EnvV, string What);

    private static readonly Mutant[] Mutants = BuildMutants();
    private static Mutant[] BuildMutants()
    {
        var l = new List<Mutant>();
        void T(string n, int site, Func<byte, int> tr, string what) => l.Add(new Mutant(n, 'T', site, tr, 0, null, null, what));
        void S(string n, int st, string what) => l.Add(new Mutant(n, 'S', 0, null, st, null, null, what));
        void E(string k, string v, string what) => l.Add(new Mutant($"env:{k}={v}", 'E', 0, null, 0, k, v, what));
        int AluTo(byte b, int from, int to) => ((b >> 3) & 7) == from ? (b & ~0x38) | to << 3 : -1;
        T("t_add_adc", S_ALU, b => AluTo(b, 0, 2), "ADD emitted as ADC (carry-in leak)");
        T("t_sub_sbb", S_ALU, b => AluTo(b, 5, 3), "SUB emitted as SBB");
        T("t_xor_or", S_ALU, b => AluTo(b, 6, 1), "XOR emitted as OR");
        T("t_and_sub", S_ALU, b => AluTo(b, 4, 5), "AND emitted as SUB");
        T("t_cmp_sub", S_ALU, b => AluTo(b, 7, 5), "CMP writes its result (emitted as SUB)");
        T("t_adc_add", S_ALU, b => AluTo(b, 2, 0), "ADC drops the carry-in");
        T("t_grp1_op", S_GRP1, b => b ^ 0x08, "group-1 immediate ALU: neighbouring operation (ADD/OR, ADC/SBB, AND/SUB, XOR/CMP)");
        T("t_jcc_invert", S_JCC, b => b ^ 1, "Jcc condition inverted");
        T("t_jcc_l_le", S_JCC, b => (b & 15) == 0xC ? b ^ 2 : (b & 15) == 2 ? b ^ 4 : -1, "JL as JLE, JB as JBE (boundary case of the compare)");
        T("t_jcc_s_o", S_JCC, b => (b & 15) is 8 or 9 ? b ^ 8 : -1, "JS / JNS reads OF instead of SF");
        T("t_setcc_invert", S_SETCC, b => b ^ 1, "SETcc condition inverted");
        T("t_cmov_invert", S_CMOV, b => b ^ 1, "CMOVcc condition inverted");
        T("t_shl_shr", S_SHIFT, b => ((b >> 3) & 7) == 4 ? b ^ 0x08 : -1, "SHL emitted as SHR");
        T("t_shr_sar", S_SHIFT, b => ((b >> 3) & 7) == 5 ? b ^ 0x10 : -1, "SHR emitted as SAR (sign fill)");
        T("t_rol_rcl", S_SHIFT, b => ((b >> 3) & 7) is 0 or 1 ? b ^ 0x10 : -1, "ROL / ROR emitted as RCL / RCR (through carry)");
        T("t_imm_plus1", S_IMM, b => b ^ 1, "immediate off by one bit 0");
        T("t_imm_bit7", S_IMM, b => b ^ 0x80, "immediate bit 7 (sign extension of imm8) wrong");
        T("t_disp_4", S_DISP, b => b ^ 4, "memory operand address off by 4");
        T("t_disp_1", S_DISP, b => b ^ 1, "memory operand address off by 1");
        T("t_modrm_swap", S_RR, b => ((b >> 3) & 7) != (b & 7) ? 0xC0 | (b & 7) << 3 | (b >> 3) & 7 : -1, "register operands swapped");
        T("t_modrm_reg", S_RR, b => b ^ 0x08, "wrong register in the reg field");
        T("t_dir_bit", S_DIR, b => b ^ 2, "direction bit: source and destination exchanged");
        T("t_width_bit", S_WBIT, b => b ^ 1, "operand width: 8-bit form for a 32-bit instruction or the reverse");
        T("t_movzx_movsx", S_MOVX, b => b ^ 8, "MOVZX emitted as MOVSX or the reverse");
        T("t_movx_width", S_MOVX, b => b ^ 1, "MOVZX / MOVSX source width byte for word");
        T("t_inc_dec", S_INCDEC, b => b ^ 8, "INC emitted as DEC or the reverse");
        T("t_not_neg", S_GRP3, b => ((b >> 3) & 7) is 2 or 3 ? b ^ 0x08 : -1, "NOT emitted as NEG or the reverse");
        T("t_mul_imul", S_GRP3, b => ((b >> 3) & 7) is 4 or 5 or 6 or 7 ? b ^ 0x08 : -1, "MUL / IMUL, DIV / IDIV exchanged (signedness)");
        T("t_str_width", S_STR, b => b ^ 1, "string instruction element width");
        T("t_rep_drop", S_REP, b => (b & 0x100) != 0 ? -1 : 0x3E, "REP prefix dropped (one element instead of ECX)");
        T("t_flagop", S_FLAGOP, b => b ^ 1, "CLC / STC, CLD / STD exchanged");
        T("t_lea_scale", S_SIB, b => b ^ 0x40, "index scale of an address wrong");
        T("t_push_reg", S_PUSHPOP, b => b ^ 1, "PUSH / POP of the neighbouring register");
        T("t_xchg_mov", S_XCHG, b => 0x89, "XCHG emitted as MOV (second write lost)");
        T("t_bt_bts", S_BT, b => b ^ 8, "BT / BTS, BTR / BTC exchanged");
        T("t_shld_shrd", S_SHLD, b => b ^ 8, "SHLD emitted as SHRD or the reverse");
        T("t_cdq_cwde", S_CDQ, b => b ^ 1, "CDQ emitted as CWDE or the reverse");
        T("t_fpu_op", S_FPU, b => b ^ 0x08, "x87 arithmetic: FADD / FMUL, FSUB / FSUBR, FDIV / FDIVR, FCOM / FCOMP exchanged");
        T("t_ret_imm", S_RETIMM, b => b ^ 4, "RET n releases 4 bytes too few / too many");
        T("t_loop_loope", S_LOOP, b => 0xE1, "LOOP emitted as LOOPE (reads ZF)");
        T("t_mmx_op", S_MMX, b => b ^ 1, "MMX operation of the neighbouring element width / kind");
        T("t_f16_66", S_66, b => 0x3E, "F16 programs: operand-size prefix lost (a DS prefix in its place)");
        T("t_f16_67", S_67, b => 0x3E, "F16: address-size prefix lost");
        T("t_f16_sel", S_SEL, b => b ^ 8, "F16: the neighbouring descriptor loaded / called");
        T("t_f16_wc", S_WC, b => b ^ 1, "F16: a call gate copies one parameter too many / too few");
        T("t_f16_db", S_DB, b => b ^ 0x40, "F16: a descriptor's D / B bit taken wrong (code or stack size)");
        T("t_f16_acc", S_ACC, b => (b & 1) == 0 ? b | 1 : -1, "F16: the accessed bit is not written back by a segment load");
        S("s_cycle", 1, "instruction clock one too many (budget accounting)");
        S("s_cf", 2, "CF wrong at a sync point"); S("s_pf", 3, "PF wrong"); S("s_af", 4, "AF wrong"); S("s_zf", 5, "ZF wrong"); S("s_sf", 6, "SF wrong");
        S("s_df", 7, "DF wrong"); S("s_of", 8, "OF wrong");
        S("s_reg_bit0", 9, "a data register's bit 0 wrong"); S("s_reg_bit31", 10, "a data register's bit 31 wrong");
        S("s_reg_upper16", 11, "a 16-bit write cleared the upper half of a register"); S("s_esp", 12, "ESP off by 4");
        S("s_ptr", 13, "a pointer register off by 1"); S("s_mem_data", 14, "one bit of a data byte (a store went wrong)");
        S("s_mem_stack", 15, "one bit of the stack top"); S("s_mem_far", 16, "one bit of RAM nobody reads (only the whole-RAM hash can see it)");
        S("s_fpu_reg", 17, "one bit of an FPU register"); S("s_fpu_sw", 18, "FPU status C3"); S("s_fpu_cw", 19, "FPU rounding control"); S("s_cr2", 20, "CR2 wrong");
        S("s_ah", 21, "a high-byte register (AH/CH/DH/BH) wrong");
        foreach (int k in new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13 })
            E("X86_TWINMUT", k.ToString(), "IL compiler device-access mutant " + k switch { 1 => "(read twice)", 2 => "(read address ^ 1)", 3 => "(32-bit read as two 16-bit)", 4 => "(16-bit read, bytes in the other order)", 5 => "(read returns 0)", 6 => "(write dropped)", 7 => "(write doubled)", 8 => "(32-bit write value ^ 80h)", 9 => "(1 write in 1000 dropped)", 10 => "(1 read in 1000 returns 0)", 11 => "(VGA window taken for RAM)", 12 => "(32-bit write as 4 bytes high first)", _ => "(32-bit write as two 16-bit)" });
        E("X86_M7LOMUT", "1", "IL compiler: low pages tagged as high (the expand-down limit check is skipped)");
        return l.ToArray();
    }

    // ---------------- the program generator ----------------

    private sealed class Prog
    {
        public int Seed; public byte[] Img = Array.Empty<byte>(); public bool Paging, Dev, Xd, Strict;
        public readonly List<(int kind, uint addr)> Sites = new();
        public readonly List<(uint at, uint end, string name)> Funcs = new();
        public int[] Batch = Array.Empty<int>(); public bool[] Irq = Array.Empty<bool>();
        public uint MainHlt;
        public readonly List<(uint a, uint b)> T1Far = new();   // NET200: where template 11 of X86ArmFuzzCli.T1.cs put its far targets
    }

    private struct MemOp { public int Seg; public bool A16; public int Mod, Rm; public int Sib; public uint Disp; public int DispLen; }

    private sealed class Gen
    {
        public readonly Random R; public readonly List<byte> B = new(); public readonly uint Org; private readonly Prog P;
        public int Avoid; public bool RegOnly; public int OpAt, MrAt, DispAt, ImmAt, PreAt;
        public Gen(Random r, uint org, Prog p) { R = r; Org = org; P = p; }
        public uint Here => Org + (uint)B.Count;
        public Gen Db(params int[] b) { foreach (int x in b) B.Add((byte)x); return this; }
        public Gen D32(uint v) { Db((int)v, (int)(v >> 8), (int)(v >> 16), (int)(v >> 24)); return this; }
        public Gen D16(uint v) { Db((int)v, (int)(v >> 8)); return this; }
        public void Site(int kind, int at) { if (at >= 0) P.Sites.Add((kind, Org + (uint)at)); }
        public int Rnd(int n) => R.Next(n);
        public bool One(int n) => R.Next(n) == 0;

        /// <summary>A data register (EAX ECX EDX EBX) that may be written.</summary>
        public int DReg() { for (; ; ) { int r = R.Next(4); if ((Avoid >> r & 1) == 0) return r; } }
        public int Reg8() { for (; ; ) { int r = R.Next(8); if ((Avoid >> (r & 3) & 1) == 0) return r; } }
        public int AnyReg() => R.Next(8);
        public int PReg() => 5 + R.Next(3);
        /// <summary>0 = 8-bit, 1 = 16-bit (66), 2 = 32-bit.</summary>
        public int Size() { int k = R.Next(20); return k < 5 ? 0 : k < 8 ? 1 : 2; }
        public uint DataOff() => (uint)(One(5) ? R.Next(14) * 0x1000 + 0xffd + R.Next(6) : R.Next(0xEFF0));
        public uint Imm(int size) => R.Next(5) switch { 0 => (uint)R.Next(4), 1 => 0xffffffffu - (uint)R.Next(3), 2 => 0x80000000u >> (size == 0 ? 24 : size == 1 ? 16 : 0), 3 => (uint)R.Next(256), _ => (uint)R.NextInt64(0x100000000) };

        /// <summary>A memory operand that stays inside the test's data (may first emit an instruction that bounds an index register). null in a
        /// register-only stretch.</summary>
        public MemOp? PickMem(bool allowNull = true)
        {
            if (RegOnly) return null;
            var m = new MemOp { Sib = -1 };
            int k = R.Next(P.Dev ? 26 : 24);
            if (k < 6) { m.Mod = 0; m.Rm = 5; m.Disp = Data + DataOff(); m.DispLen = 4; }
            else if (k < 12) { m.Mod = 1; m.Rm = PReg(); m.Disp = (uint)(sbyte)R.Next(256); m.DispLen = 1; }
            else if (k < 15) { m.Mod = 2; m.Rm = PReg(); m.Disp = (uint)(R.Next(0x2000) - 0x1000); m.DispLen = 4; }
            else if (k < 17) { m.Mod = 0; m.Rm = 6 + R.Next(2); }
            else if (k < 20)
            {
                int idx = DReg();
                Db(0x83, 0xE0 | idx, 0x7F);   // and idx, 7Fh
                m.Mod = 1; m.Rm = 4; m.Sib = R.Next(4) << 6 | idx << 3 | PReg(); m.Disp = (uint)(sbyte)R.Next(256); m.DispLen = 1;
            }
            else if (k < 21) { m.A16 = true; m.Mod = 0; m.Rm = 6; m.Disp = Low16 + (uint)R.Next(0xB00); m.DispLen = 2; }
            else if (k < 23) { m.Seg = 0x64; m.Mod = 0; m.Rm = 5; m.Disp = DataOff(); m.DispLen = 4; }
            else if (k < 24) { m.Seg = 0x65; m.Mod = 0; m.Rm = 5; m.Disp = Data + DataOff(); m.DispLen = 4; }
            else { m.Mod = 0; m.Rm = 5; m.Disp = 0xA0000 + (uint)R.Next(0x1FF0); m.DispLen = 4; }
            return m;
        }

        /// <summary>prefixes, opcode bytes, ModRM (+ SIB + displacement). m == null: register form with rm.</summary>
        public Gen Ins(int size, MemOp? m, int reg, int rm, params int[] opc)
        {
            PreAt = B.Count;
            if (m is MemOp q) { if (q.Seg != 0) Db(q.Seg); if (q.A16) Db(0x67); }
            if (size == 1) Db(0x66);
            OpAt = B.Count; Db(opc);
            MrAt = B.Count; DispAt = -1; ImmAt = -1;
            if (m is MemOp x)
            {
                Db(x.Mod << 6 | (reg & 7) << 3 | x.Rm);
                if (x.Sib >= 0) Db(x.Sib);
                if (x.DispLen > 0) { DispAt = B.Count; if (x.DispLen == 1) Db((int)x.Disp); else if (x.DispLen == 2) D16(x.Disp); else D32(x.Disp); Site(S_DISP, DispAt); }
            }
            else Db(0xC0 | (reg & 7) << 3 | rm & 7);
            return this;
        }
        public Gen ImmOf(int size, uint v, bool site = true) { ImmAt = B.Count; if (size == 0) Db((int)v); else if (size == 1) D16(v); else D32(v); if (site) Site(S_IMM, ImmAt); return this; }
        public int DstReg(int size) => size == 0 ? Reg8() : DReg();
        public int SrcReg(int size) => AnyReg();

        private static readonly int[] RegOnlyItems = { 0, 1, 6, 9, 12, 14, 15, 17, 18, 20, 21, 24, 26, 27, 31 };

        /// <summary>One instruction (or a short fixed group) without control flow.</summary>
        public void Simple()
        {
            int it = RegOnly ? RegOnlyItems[R.Next(RegOnlyItems.Length)] : R.Next(41);
            switch (it)
            {
                case 0: case 1: case 2: case 3: case 4: case 5:
                {   // ALU r/m, r | r, r/m
                    int size = Size(), op = R.Next(8), w = size == 0 ? 0 : 1; var m = it >= 2 && !One(3) ? PickMem() : null;
                    int dir = R.Next(2);
                    if (m == null)
                    {
                        int dst = op == 7 ? SrcReg(size) : DstReg(size), src = SrcReg(size);
                        if (dir == 0) Ins(size, null, src, dst, op << 3 | w); else Ins(size, null, dst, src, op << 3 | 2 | w);
                        Site(S_RR, MrAt); Site(S_DIR, OpAt);
                    }
                    else Ins(size, m, dir == 0 || op == 7 ? SrcReg(size) : DstReg(size), 0, op << 3 | dir << 1 | w);
                    Site(S_ALU, OpAt); if (size == 2) Site(S_WBIT, OpAt);
                    break;
                }
                case 6: case 7:
                {   // ALU r/m, imm (80 / 81 / 83)
                    int size = Size(), op = R.Next(8); var m = it == 7 ? PickMem() : null; bool short8 = size != 0 && One(2);
                    Ins(size, m, op, op == 7 ? SrcReg(size) : DstReg(size), size == 0 ? 0x80 : short8 ? 0x83 : 0x81); Site(S_GRP1, MrAt);
                    ImmOf(short8 ? 0 : size, Imm(size));
                    break;
                }
                case 8:
                {   // ALU AL / eAX, imm
                    int size = Size(), op = R.Next(8); if ((Avoid & 1) != 0 && op != 7) goto case 6;
                    PreAt = B.Count; if (size == 1) Db(0x66); OpAt = B.Count; Db(op << 3 | 4 | (size == 0 ? 0 : 1)); Site(S_ALU, OpAt); ImmOf(size, Imm(size));
                    break;
                }
                case 9: case 10: case 11:
                {   // MOV r/m, r | r, r/m
                    int size = Size(), w = size == 0 ? 0 : 1; var m = it >= 10 ? PickMem() : null; int dir = R.Next(2);
                    if (m == null) { if (dir == 0) Ins(size, null, SrcReg(size), DstReg(size), 0x88 | w); else Ins(size, null, DstReg(size), SrcReg(size), 0x8A | w); Site(S_RR, MrAt); Site(S_DIR, OpAt); }
                    else Ins(size, m, dir == 0 ? SrcReg(size) : DstReg(size), 0, 0x88 | dir << 1 | w);
                    if (size == 2) Site(S_WBIT, OpAt);
                    break;
                }
                case 12:
                {   // MOV r, imm
                    int size = Size(); PreAt = B.Count; if (size == 1) Db(0x66); OpAt = B.Count; Db((size == 0 ? 0xB0 : 0xB8) | DstReg(size)); ImmOf(size, Imm(size));
                    break;
                }
                case 13:
                {   // MOV m, imm
                    int size = Size(); var m = PickMem(); Ins(size, m, 0, 0, size == 0 ? 0xC6 : 0xC7); ImmOf(size, Imm(size));
                    break;
                }
                case 14:
                {   // MOVZX / MOVSX
                    int size = 1 + R.Next(2); var m = One(2) ? PickMem() : null; int op = (One(2) ? 0xB6 : 0xBE) | R.Next(2);
                    Ins(size, m, DReg(), AnyReg(), 0x0F, op); Site(S_MOVX, OpAt + 1);
                    break;
                }
                case 15:
                {   // LEA r, [base + index * scale + disp] (no access: any registers)
                    int dst = DReg(), b = R.Next(8), idx = R.Next(8); if (idx == 4) idx = 1; if (b == 5) b = 6;
                    PreAt = B.Count; if (One(6)) Db(0x66); OpAt = B.Count; Db(0x8D); MrAt = B.Count;
                    Db(0x44 | dst << 3); Site(S_SIB, B.Count); Db(R.Next(4) << 6 | idx << 3 | b); DispAt = B.Count; Db(R.Next(256)); Site(S_DISP, DispAt);
                    break;
                }
                case 16:
                {   // XCHG
                    int size = Size(); var m = One(2) ? PickMem() : null;
                    if (m == null && size == 2 && One(3) && (Avoid & 1) == 0) { int r = DReg(); if (r == 0) r = 3; if ((Avoid >> r & 1) != 0) goto case 12; Db(0x90 | r); break; }
                    Ins(size, m, DstReg(size), DstReg(size), size == 0 ? 0x86 : 0x87); if (size != 0) Site(S_XCHG, OpAt);
                    break;
                }
                case 17:
                {   // INC / DEC
                    int size = Size(); var m = One(3) ? PickMem() : null;
                    if (m == null && size == 2 && One(2)) { OpAt = B.Count; Db(0x40 | R.Next(2) << 3 | DReg()); Site(S_INCDEC, OpAt); break; }
                    Ins(size, m, R.Next(2), DstReg(size), size == 0 ? 0xFE : 0xFF); Site(S_INCDEC, MrAt);
                    break;
                }
                case 18:
                {   // NOT / NEG / TEST imm / TEST r/m, r
                    int size = Size(), w = size == 0 ? 0 : 1; var m = One(3) ? PickMem() : null; int k = R.Next(4);
                    if (k == 0) { Ins(size, m, 0, SrcReg(size), 0xF6 | w); ImmOf(size, Imm(size)); }
                    else if (k == 1) Ins(size, m, SrcReg(size), SrcReg(size), 0x84 | w);
                    else { Ins(size, m, k, DstReg(size), 0xF6 | w); Site(S_GRP3, MrAt); }
                    break;
                }
                case 19:
                {   // MUL / IMUL / DIV / IDIV (the divisions with a divisor that cannot fault, 1 in 16 unguarded)
                    if ((Avoid & 5) != 0) goto case 12;
                    int k = 4 + R.Next(4);
                    if (k < 6) { int size = Size(); var m = One(2) ? PickMem() : null; Ins(size, m, k, AnyReg(), size == 0 ? 0xF6 : 0xF7); Site(S_GRP3, MrAt); break; }
                    if (One(16)) { Ins(2, null, k, 1 + R.Next(3), 0xF7); break; }
                    if ((Avoid & 2) != 0) goto case 12;
                    if (One(3)) { Db(0x0F, 0xB6, 0xC0, 0xB1).Db(1 + R.Next(255)); if (k == 7) Db(0x25).D32(0x3F); Ins(0, null, k, 1, 0xF6); Site(S_GRP3, MrAt); }   // movzx eax, al; mov cl, n; (and eax, 3Fh;) div cl
                    else
                    {
                        if (k == 6) Db(0x31, 0xD2); else Db(0x99);                                  // xor edx, edx | cdq
                        Db(0xB9); uint d = (uint)R.Next(2, 0x7fff) | (One(2) ? 0x10000u : 0); if (k == 7 && One(2)) d = (uint)-(int)d; D32(d);   // mov ecx, d (never 0, never -1)
                        Ins(2, null, k, 1, 0xF7); Site(S_GRP3, MrAt);
                    }
                    break;
                }
                case 20:
                {   // IMUL r, r/m [, imm]
                    int size = 1 + R.Next(2); var m = One(2) ? PickMem() : null; int k = R.Next(3);
                    if (k == 0) Ins(size, m, DReg(), AnyReg(), 0x0F, 0xAF);
                    else { Ins(size, m, DReg(), AnyReg(), k == 1 ? 0x6B : 0x69); Site(S_IMUL, OpAt); ImmOf(k == 1 ? 0 : size, Imm(size)); }
                    break;
                }
                case 21: case 22:
                {   // shifts and rotates: by 1, by CL, by imm8
                    int size = Size(), w = size == 0 ? 0 : 1, op = R.Next(8), k = R.Next(3); var m = it == 22 && One(2) ? PickMem() : null;
                    Ins(size, m, op, DstReg(size), (k == 0 ? 0xD0 : k == 1 ? 0xD2 : 0xC0) | w); Site(S_SHIFT, MrAt);
                    if (k == 2) ImmOf(0, (uint)(One(4) ? R.Next(256) : R.Next(33)), false);
                    break;
                }
                case 23:
                {   // SHLD / SHRD
                    int size = 1 + R.Next(2), k = R.Next(2); var m = One(3) ? PickMem() : null; bool cl = One(3);
                    Ins(size, m, AnyReg(), DReg(), 0x0F, (k == 0 ? 0xA4 : 0xAC) | (cl ? 1 : 0)); Site(S_SHLD, OpAt + 1); if (!cl) ImmOf(0, (uint)R.Next(36), false);
                    break;
                }
                case 24:
                {   // BT / BTS / BTR / BTC: register bit offset on a register, imm8 on anything
                    int size = 1 + R.Next(2), k = R.Next(4);
                    if (One(2)) { Ins(size, null, AnyReg(), k == 0 ? AnyReg() : DReg(), 0x0F, 0xA3 | k << 3); Site(S_BT, OpAt + 1); }
                    else { var m = One(2) ? PickMem() : null; Ins(size, m, 4 + k, k == 0 ? AnyReg() : DReg(), 0x0F, 0xBA); ImmOf(0, (uint)R.Next(64), false); }
                    break;
                }
                case 25:
                {   // BSF / BSR (source made non-zero: the destination of a zero source is undefined on hardware)
                    int size = 1 + R.Next(2), dst = DReg(), src = DReg();
                    Db(0x83, 0xC8 | src, 1 << R.Next(7));   // or src, bit
                    Ins(size, null, dst, src, 0x0F, 0xBC | R.Next(2));
                    break;
                }
                case 26:
                {   // SETcc
                    var m = One(3) ? PickMem() : null; Ins(0, m, 0, Reg8(), 0x0F, 0x90 | R.Next(16)); Site(S_SETCC, OpAt + 1);
                    break;
                }
                case 27:
                {   // CMOVcc
                    int size = 1 + R.Next(2); var m = One(3) ? PickMem() : null; Ins(size, m, DReg(), AnyReg(), 0x0F, 0x40 | R.Next(16)); Site(S_CMOV, OpAt + 1);
                    break;
                }
                case 28:
                {   // CLC STC CMC CLD STD
                    int k = R.Next(5); OpAt = B.Count; Db(k switch { 0 => 0xF8, 1 => 0xF9, 2 => 0xF5, 3 => 0xFC, _ => 0xFD }); if (k != 2) Site(S_FLAGOP, OpAt);
                    break;
                }
                case 29:
                {   // stack: push / pop pairs in several forms
                    int k = R.Next(6);
                    if (k == 0) { OpAt = B.Count; Db(0x50 | AnyReg()); Site(S_PUSHPOP, OpAt); Db(0x58 | DReg()); }
                    else if (k == 1) { Db(0x68).D32(Imm(2)); Db(0x58 | DReg()); }
                    else if (k == 2) { Db(0x6A, R.Next(256)); Db(0x58 | DReg()); }
                    else if (k == 3) { var m = PickMem(); Ins(2, m, 6, 0, 0xFF); Db(0x58 | DReg()); }
                    else if (k == 4) { Db(0x50 | AnyReg()); var m = PickMem(); Ins(2, m, 0, 0, 0x8F); }
                    else { Db(0x66, 0x50 | AnyReg()); Db(0x66, 0x58 | DReg()); }
                    break;
                }
                case 30:
                {   // CBW / CWDE / CWD / CDQ
                    if ((Avoid & 5) != 0) goto case 12;
                    if (One(3)) Db(0x66); OpAt = B.Count; Db(0x98 | R.Next(2)); Site(S_CDQ, OpAt);
                    break;
                }
                case 31:
                {   // BSWAP / XADD / CMPXCHG
                    int k = RegOnly ? 0 : R.Next(3);
                    if (k == 0) Db(0x0F, 0xC8 | DReg());
                    else if ((Avoid & 1) != 0) goto case 12;
                    else { int size = Size(); var m = One(2) ? PickMem() : null; Ins(size, m, DstReg(size), DstReg(size), 0x0F, (k == 1 ? 0xC0 : 0xB0) | (size == 0 ? 0 : 1)); }
                    break;
                }
                case 32: case 33:
                {   // string instructions, alone or with REP over a small ECX
                    int size = Size(), k = R.Next(5); int rep = R.Next(3);
                    if (rep != 0) Db(0xB9).D32((uint)R.Next(One(4) ? 1 : 40));
                    if (rep != 0) { Site(S_REP, B.Count); Db(k >= 3 && rep == 2 ? 0xF2 : 0xF3); }
                    if (size == 1) Db(0x66);
                    OpAt = B.Count; Db((k switch { 0 => 0xA4, 1 => 0xAA, 2 => 0xAC, 3 => 0xA6, _ => 0xAE }) | (size == 0 ? 0 : 1)); Site(S_STR, OpAt);
                    break;
                }
                case 34: case 35:
                {   // x87 templates (stack left as it was found)
                    int k = R.Next(6);
                    MemOp M() => PickMem()!.Value;
                    void Fld(bool dbl) { var m = M(); Ins(2, m, 0, 0, dbl ? 0xDD : 0xD9); }
                    void Fstp(bool dbl) { var m = M(); Ins(2, m, 3, 0, dbl ? 0xDD : 0xD9); }
                    if (k == 0) { Fld(One(2)); bool d = One(2); var m = M(); Ins(2, m, R.Next(8), 0, d ? 0xDC : 0xD8); Site(S_FPU, MrAt); Fstp(One(2)); }
                    else if (k == 1) { var m = M(); Ins(2, m, 0, 0, 0xDB); Fld(true); OpAt = B.Count; Db(0xDE, new[] { 0xC1, 0xC9, 0xE1, 0xE9, 0xF1, 0xF9 }[R.Next(6)]); Site(S_FPU, OpAt + 1); if (One(2)) { var m2 = M(); Ins(2, m2, 3, 0, 0xDB); } else Fstp(true); }
                    else if (k == 2) { Fld(true); Db(0xD9, new[] { 0xE0, 0xE1, 0xFA, 0xFC }[R.Next(4)]); Fstp(One(2)); }
                    else if (k == 3) { Fld(One(2)); Fld(One(2)); Db(0xDE, 0xD9); if ((Avoid & 1) == 0) { Db(0xDF, 0xE0); if (One(2)) Db(0x9E); } }
                    else if (k == 4) { Fld(true); Fld(false); Db(0xDB, 0xF1); Db(0xDD, 0xD8, 0xDD, 0xD8); }
                    else { Db(0xD9, new[] { 0xE8, 0xEB, 0xEE, 0xE9 }[R.Next(4)]); Fld(true); Db(0xD9, 0xC9); Db(0xDE, 0xF9); var m = M(); int rr = 2 + R.Next(2); Ins(2, m, rr, 0, 0xDF); if (rr == 2) Db(0xDD, 0xD8); }
                    break;
                }
                case 36:
                {   // MMX: load, operate, store, EMMS
                    MemOp M() => PickMem()!.Value;
                    int r = R.Next(8); var a = M(); Ins(2, a, r, 0, 0x0F, 0x6F);
                    int n = 1 + R.Next(3);
                    for (int i = 0; i < n; i++)
                    {
                        int op = new[] { 0xFC, 0xFD, 0xFE, 0xF8, 0xF9, 0xFA, 0xEF, 0xDB, 0xEB, 0xD8, 0xD9, 0xDC, 0xDD, 0xE5, 0xD5, 0x74, 0x75, 0x76 }[R.Next(18)];
                        if (One(2)) { var b = M(); Ins(2, b, r, 0, 0x0F, op); } else Ins(2, null, r, R.Next(8), 0x0F, op);
                        if (op is 0xFC or 0xF8 or 0xD8 or 0xDC or 0x74) Site(S_MMX, OpAt + 1);
                    }
                    var c = M(); Ins(2, c, r, 0, 0x0F, 0x7F); if (!One(4)) Db(0x0F, 0x77);
                    break;
                }
                case 37:
                {   // MOV AL / eAX, moffs and back
                    if ((Avoid & 1) != 0) goto case 12;
                    int size = Size(), k = R.Next(2); if (size == 1) Db(0x66); Db(0xA0 | k << 1 | (size == 0 ? 0 : 1)); D32(Data + DataOff());
                    break;
                }
                case 38:
                {   // PUSHAD ... POPAD | ENTER ... LEAVE around a register-only stretch
                    bool old = RegOnly; RegOnly = true; bool pa = One(2);
                    if (pa) Db(0x60); else Db(0xC8, R.Next(5) * 4, 0, 0);
                    int n = 1 + R.Next(3); for (int i = 0; i < n; i++) Simple();
                    if (pa) Db(0x61); else Db(0xC9);
                    RegOnly = old;
                    break;
                }
                case 39:
                {   // INT n (a handler that counts and returns), INT3, INTO
                    int k = R.Next(4); if (k == 0) Db(0xCC); else if (k == 1) Db(0xCE); else Db(0xCD, 0x30 + R.Next(4));
                    break;
                }
                default:
                {   // LAHF / SAHF / PUSHFD + POP / PUSH imm + POPFD
                    int k = (Avoid & 1) != 0 ? 3 : R.Next(4);
                    if (k == 0) Db(0x9F); else if (k == 1) Db(0x9E); else if (k == 2) Db(0x9C, 0x58 | DReg());
                    else Db(0x68).D32(((uint)R.Next(0x1000) & 0xCD5) | 0x202).Db(0x9D);
                    break;
                }
            }
        }
    }

    private static Prog Generate(int seed)
    {
        if (F16On != 0) return Generate16(seed);   // NETGAP: 16-bit protected-mode programs (X86ArmFuzzCli.F16.cs)
        var rng = new Random(seed * 2654435 + 17);
        var p = new Prog { Seed = seed, Img = new byte[MemSize], Paging = rng.Next(4) != 0, Dev = rng.Next(2) == 0, Xd = rng.Next(5) == 0 };
        var m = p.Img;
        void P32(uint a, uint v) { m[a] = (byte)v; m[a + 1] = (byte)(v >> 8); m[a + 2] = (byte)(v >> 16); m[a + 3] = (byte)(v >> 24); }
        void Put(uint a, params int[] b) { for (int i = 0; i < b.Length; i++) m[a + i] = (byte)b[i]; }

        // data: random bytes, with stretches of well-formed floats and doubles so the x87 templates see ordinary numbers as well as NaNs
        var buf = new byte[0xF000]; rng.NextBytes(buf); Array.Copy(buf, 0, m, Data, buf.Length);
        double[] nice = { 0.0, -0.0, 1.0, -1.5, 3.141592653589793, 1e300, -1e-300, 4.9e-324, double.PositiveInfinity, double.NaN, 123456789.0, -0.1, 2147483648.0, 1e-5 };
        for (uint a = Data + 0x7F00; a < Data + 0x8200; a += 8) if (rng.Next(3) != 0) BitConverter.GetBytes(rng.Next(3) == 0 ? nice[rng.Next(nice.Length)] : (rng.NextDouble() - 0.5) * Math.Pow(10, rng.Next(-8, 12))).CopyTo(m, a);
        for (uint a = Data + 0x3F00; a < Data + 0x4200; a += 4) if (rng.Next(3) != 0) BitConverter.GetBytes((float)((rng.NextDouble() - 0.5) * Math.Pow(10, rng.Next(-6, 9)))).CopyTo(m, a);

        // tables: GDT (flat code 08, flat data 10, data based at Data 18, expand-down flat data 20), IDT, the handler stubs
        Put(Gdt + 0x08, 0xFF, 0xFF, 0, 0, 0, 0x9B, 0xCF, 0); Put(Gdt + 0x10, 0xFF, 0xFF, 0, 0, 0, 0x93, 0xCF, 0);
        Put(Gdt + 0x18, 0xFF, 0xFF, 0, 0, 0x20, 0x93, 0x4F, 0); Put(Gdt + 0x20, (int)(XdLimit & 0xff), (int)(XdLimit >> 8), 0, 0, 0, 0x97, 0x40, 0);   // (the limit falls inside page 6: its upper part is in use, as on Win98)
        for (uint n = 0; n < 256; n++)
        {
            uint stub = Stubs + n * 8, gate = Idt + n * 8;
            Put(gate, (int)(stub & 0xff), (int)(stub >> 8), 0x08, 0, 0, 0x8E, 0, 0);
            if (n is 3 or 4 or (>= 0x20 and <= 0x27) or (>= 0x30 and <= 0x33)) { Put(stub, 0xFF, 0x05); P32(stub + 2, (RevS1 & 1) != 0 && n is >= 0x20 and <= 0x27 ? SpinCnt : Cnt + (n & 0x1f) * 4); m[stub + 6] = 0xCF; }   // inc dword [Cnt + ..]; iretd
            else Put(stub, 0xF4, 0xEB, 0xFD);                                                                                                                        // hlt; jmp to it
        }
        P32(Sys, 0x27 | Gdt << 16); P32(Sys + 4, Gdt >> 16); P32(Sys + 8, 0x7ff | Idt << 16); P32(Sys + 12, Idt >> 16);
        P32(Pd, Pt | 7);
        for (uint i = 0; i < 1024; i++) P32(Pt + i * 4, i << 12 | 7);
        P32(Pt + (Unmapped >> 12) * 4, 0);
        if (FlowOn) FlowTables(p, rng);   // L6 flow hook
        if (RevRunOn) RevRunTables(p);   // REV-RUN200 hook

        // functions, last first (a function calls only later ones), spread over the code pages
        int nf = 3 + rng.Next(5); var fAt = new uint[nf]; var fRet8 = new bool[nf]; int loopVar = 1;
        uint cursor = Code + 0x1000 + (uint)rng.Next(0x200);
        for (int f = nf - 1; f >= 0; f--)
        {
            if (rng.Next(3) == 0) cursor = (cursor & ~0xfffu) + 0x1000 + 0xF80 + (uint)rng.Next(0x70);   // starts just before a page end: it straddles
            else if (rng.Next(2) == 0) cursor = (cursor & ~0xfffu) + 0x1000 + (uint)rng.Next(0x800);
            var g = new Gen(rng, cursor, p); fAt[f] = cursor; fRet8[f] = rng.Next(4) == 0;
            int items = 6 + rng.Next(25), probeAt = rng.Next(6) == 0 ? rng.Next(items) : -1;
            for (int i = 0; i < items && g.B.Count < 0x700; i++)
            {
                if (i == probeAt) Probe(g, p);
                if (!S2fOn || !S2fItem(g, ref loopVar))   // S2 flags hook (X86_ARMFUZZ_FLAGS: X86ArmFuzzCli.S2Flags.cs)
                Item(g, p, f, nf, fAt, fRet8, ref loopVar);
            }
            if (fRet8[f]) { g.Db(0xC2); g.Site(S_RETIMM, g.B.Count); g.Db(8, 0); } else g.Db(0xC3);
            g.B.CopyTo(m, (int)cursor); p.Funcs.Add((cursor, g.Here, $"f{f}{(fRet8[f] ? " (ret 8)" : "")}"));
            cursor = g.Here + 1 + (uint)rng.Next(0x300);
        }
        for (int f = 0; f < nf; f++) P32(Table + (uint)f * 4, fAt[f]);

        // main
        uint dsel = p.Xd ? 0x20u : 0x10u;
        var x = new Gen(rng, Code, p);
        x.Db(0x0F, 0x01, 0x15).D32(Sys).Db(0x0F, 0x01, 0x1D).D32(Sys + 8);                                   // lgdt, lidt
        if (p.Paging) x.Db(0xB8).D32(Pd).Db(0x0F, 0x22, 0xD8, 0x0F, 0x20, 0xC0, 0x0D).D32(0x80010000).Db(0x0F, 0x22, 0xC0, 0xEB, 0x00);
        x.Db(0xB8).D32(0x18).Db(0x8E, 0xE0).Db(0xB8).D32(0x10).Db(0x8E, 0xE8);                             // fs = 18, gs = 10
        x.Db(0xB8).D32(dsel).Db(0x8E, 0xD8, 0x8E, 0xC0, 0x8E, 0xD0).Db(0xBC).D32(StackTop - (uint)rng.Next(4) * 4);   // ds = es = ss, esp
        x.Db(0xEA).D32(x.Here + 6).Db(0x08, 0x00);                                                           // jmp 08:next
        x.Db(0x68).D32(((uint)rng.Next(0x1000) & 0xCD5) | 0x202).Db(0x9D);                                   // flags (IF on)
        for (int r = 0; r < 4; r++) x.Db(0xB8 | r).D32(rng.Next(3) == 0 ? (uint)rng.Next(0x10000) : (uint)rng.NextInt64(0x100000000));
        int rounds = 3 + rng.Next(4);
        x.Db(0xC7, 0x05).D32(Vars).D32((uint)rounds);
        uint top = x.Here;
        uint pb = (uint)rng.Next(16);
        x.Db(0xBE).D32(Data + 0x4000 + pb).Db(0xBF).D32(Data + 0x8000 + (uint)rng.Next(16)).Db(0xBD).D32(Data + 0xC000 + (uint)rng.Next(16));
        int calls = 3 + rng.Next(4);
        for (int c = 0; c < calls; c++)
        {
            Call(x, rng.Next(nf), fAt, fRet8);
            if (rng.Next(3) == 0) x.Simple();
        }
        if (FlowFar != 0) FlowFarMain(x, p);   // L6 flow hook
        x.Db(0xFF, 0x0D).D32(Vars).Db(0x0F, 0x85).D32(top - (x.Here + 4));                                   // dec [rounds]; jnz top
        p.MainHlt = x.Here; x.Db(0xF4, 0xEB, 0xFD);
        if (x.B.Count > 0xF00) throw new InvalidOperationException("main too long");
        x.B.CopyTo(m, (int)Code); p.Funcs.Add((Code, x.Here, "main"));

        // the batch schedule (the same for every arm): 1 .. 2000 instructions, an interrupt raised before 1 batch in 8
        var bl = new List<int>(); var il = new List<bool>(); int sum = 0;
        // (T1-tests: the review-S1 spin loops wait for an interrupt and used up the 40000 instructions of a pass in 38% of the programs: 3 times as many there)
        while (sum < (RevS1Fix && (RevS1 & 1) != 0 ? 120000 : 40000))
        {
            int k = rng.Next(10), n = k == 0 ? 1 : k == 1 ? 2 + rng.Next(4) : k < 4 ? 6 + rng.Next(35) : k < 7 ? 41 + rng.Next(260) : 301 + rng.Next(1700);
            bl.Add(n); il.Add(rng.Next(RevS1 != 0 ? 2 : 8) == 0); sum += n;   // (REV-S1: an interrupt before every second batch)
        }
        if (S2fOn) S2fSchedule(rng, bl, il);   // S2 flags hook
        p.Batch = bl.ToArray(); p.Irq = il.ToArray();
        return p;
    }

    private static void Call(Gen g, int f, uint[] fAt, bool[] fRet8)
    {
        if (fRet8[f]) { g.Db(0x68).D32((uint)g.Rnd(1000)); g.Db(0x50 | g.AnyReg()); }
        int k = g.Rnd(8);
        if (k == 0 && (g.Avoid & 1) == 0) g.Db(0xB8).D32(fAt[f]).Db(0xFF, 0xD0);     // mov eax, f; call eax
        else if (k == 1) g.Db(0xFF, 0x15).D32(Table + (uint)f * 4);                   // call [table + 4 f]
        else g.Db(0xE8).D32(fAt[f] - (g.Here + 4));
    }

    /// <summary>A fault taken from compiled code: only in the last round of the main loop (by then the function runs compiled).</summary>
    private static void Probe(Gen g, Prog p)
    {
        var f = new Gen(g.R, 0, p);
        switch (g.Rnd(7))
        {
            case 0: f.Db(0xF6, 0x35).D32(Zero); break;                                      // div byte [zero]: #DE
            case 1: f.Db(0x8B, 0x05).D32(Unmapped + 4); break;                              // read of a page that is not present: #PF with paging
            case 2: f.Db(0x89, 0x05).D32(Unmapped + 0xFFE); break;                          // write over the end of that page
            case 3: f.Db(0x0F, 0x0B); break;                                                // UD2
            case 4: f.Db(0x64, 0x8B, 0x05).D32(0x100000 - (uint)g.Rnd(4)); break;           // fs: past / at its limit: #GP (or the last bytes)
            case 5: f.Db(0x8B, 0x05).D32(Low16 + (uint)g.Rnd(0x800)).Db(0x8B, 0x05).D32(0x6000 + (uint)g.Rnd(0x3FC)); break;   // the page's valid part, then below the expand-down limit on the same page: #GP with those segments
            default: f.Db(0x8A, 0x05).D32(Low16 + (uint)g.Rnd(0x800)).Db(0x88, 0x05).D32(XdLimit - 2 + (uint)g.Rnd(6)); break;   // a store around that limit
        }
        g.Db(0x83, 0x3D).D32(Vars).Db(0x01, 0x75, f.B.Count);                               // cmp dword [rounds], 1; jne over
        foreach (byte b in f.B) g.B.Add(b);
    }

    private static void Item(Gen g, Prog p, int f, int nf, uint[] fAt, bool[] fRet8, ref int loopVar)
    {
        // the directed templates (every one behind its own switch, default off: no random number is drawn and the stock generator is unchanged)
        if (T1On && g.Rnd(100) < T1Pct && T1Item(g, p)) return;   // T1-tests: templates for the planted errors nothing else caught (X86_ARMFUZZ_T1)
        if (FlowOn && g.Rnd(100) < FlowPct && FlowItem(g, p, f, nf, fAt, fRet8)) return;   // L6 flow hook (X86_ARMFUZZ_FLOW)
        if (ReachOn && g.Rnd(100) < ReachPct && ReachItem(g, p)) return;   // S3 reach hook (X86_ARMFUZZ_REACH)
        if (RvBOn && g.Rnd(100) < RvBPct && RvBItem(g, p)) return;   // REV-B2 hook (the review's templates, taken by lane CLK)
        if (FormsOn && g.Rnd(100) < FormsPct && FormsItem(g, p)) return;   // B2 forms hook (FORMS7)
        if (PitOn && g.Rnd(100) < PitPct && PitItem(g, p)) return;   // FORMS7 hook (X86_ARMFUZZ_PIT)
        if (ClkTOn && g.Rnd(100) < ClkTPct && ClkItem(g, p)) return;   // lane CLK hook
        if (RevS1 != 0 && g.B.Count < 0x500 && g.Rnd(4) == 0 && RevS1Item(g)) return;   // review of S1 (X86_ARMFUZZ_REVS1 = bits)   (NET200: before the review of S3, as in the join x64-w3, so that the join's pinned seed bases 8500001 / 8710001 keep their programs)
        if (RevOn && g.Rnd(100) < RevPct && RevItem(g, p)) return;   // review of S3 (X86_ARMFUZZ_REVS3)
        if (RevS2Gen && g.One(4) && !g.RegOnly && RevS2Item(g, ref loopVar)) return;   // review of S2 (X86_ARMFUZZ_REVS2)
        if (RevRunOn && g.Rnd(100) < RevRunPct && RevRunItem(g, p, f, nf, fAt, fRet8)) return;   // REV-RUN200 hook
        int k = g.Rnd(100);
        if (k < 68) { g.Simple(); return; }
        if (k < 76)
        {   // Jcc over one item (short) or a few (near)
            bool near = g.One(3); int cc = g.Rnd(16);
            if (near) { g.Db(0x0F); g.Site(S_JCC, g.B.Count); g.Db(0x80 | cc).D32(0); } else { g.Site(S_JCC, g.B.Count); g.Db(0x70 | cc, 0); }
            int q = g.B.Count; int n = near ? 1 + g.Rnd(3) : 1; for (int i = 0; i < n; i++) g.Simple();
            Patch(g, q, near);
            return;
        }
        if (k < 80)
        {   // CMP / TEST + JZ / JNZ (the fold)
            int a = g.AnyReg(), b = g.AnyReg(); if (g.One(3)) g.Db(0x85, 0xC0 | a << 3 | b); else if (g.One(2)) g.Db(0x39, 0xC0 | a << 3 | b); else { g.Db(0x83, 0xF8 | a); g.Db(g.Rnd(4)); }
            g.Site(S_JCC, g.B.Count); g.Db(0x74 | g.Rnd(2), 0); int q = g.B.Count; g.Simple(); Patch(g, q, false);
            return;
        }
        if (k < 84 && loopVar < 60)
        {   // a counted loop on a memory counter
            uint v = Vars + (uint)loopVar++ * 4;
            g.Db(0xC7, 0x05).D32(v).D32((uint)(2 + g.Rnd(5)));
            int top = g.B.Count; int n = 1 + g.Rnd(4); for (int i = 0; i < n; i++) g.Simple();
            g.Db(0xFF, 0x0D).D32(v);
            int d = top - (g.B.Count + 2); if (d >= -128) { g.Site(S_JCC, g.B.Count); g.Db(0x75, d); } else { g.Db(0x0F); g.Site(S_JCC, g.B.Count); g.Db(0x85).D32((uint)(top - (g.B.Count + 4))); }
            return;
        }
        if (k < 86)
        {   // LOOP over a register-only stretch that leaves ECX alone
            g.Db(0xB9).D32((uint)(1 + g.Rnd(6)));
            int old = g.Avoid; bool ro = g.RegOnly; g.Avoid |= 2; g.RegOnly = true;
            int top = g.B.Count; int n = 1 + g.Rnd(3); for (int i = 0; i < n; i++) g.Simple();
            g.Avoid = old; g.RegOnly = ro;
            g.Site(S_LOOP, g.B.Count); g.Db(0xE2, top - (g.B.Count + 2));
            return;
        }
        if (k < 87) { g.Db(0xE3, 0); int q = g.B.Count; g.Simple(); Patch(g, q, false); return; }          // JECXZ over one item
        if (k < 93 && f + 1 < nf) { Call(g, f + 1 + g.Rnd(nf - f - 1), fAt, fRet8); return; }
        if (k < 95)
        {   // JMP through a table slot written just before (an indirect jump to the next instruction, sometimes over one item)
            uint slot = Table + 0x100 + (uint)g.Rnd(0x100) * 4;
            g.Db(0xC7, 0x05).D32(slot); int at = g.B.Count; g.D32(0); g.Db(0xFF, 0x25).D32(slot);
            if (g.One(2)) g.Simple();
            uint to = g.Here; for (int i = 0; i < 4; i++) g.B[at + i] = (byte)(to >> (8 * i));
            return;
        }
        if (k < 97) { int n = 1 + g.Rnd(6); g.Db(0xEB, n); for (int i = 0; i < n; i++) g.Db(g.Rnd(256)); return; }   // JMP short over bytes that are never run
        g.Simple();
    }

    /// <summary>T1-tests: "cmp dword [rounds], 1; jne near over": what follows runs in the last round of main's loop only (13 bytes; close it with
    /// <see cref="LastRoundClose"/>). For template code that ends the program.</summary>
    private static int LastRoundOpen(Gen g) { g.Db(0x83, 0x3D).D32(Vars).Db(0x01, 0x0F, 0x85).D32(0); return g.B.Count; }
    private static void LastRoundClose(Gen g, int q) => Patch(g, q, true);

    private static void Patch(Gen g, int q, bool near)
    {
        int len = g.B.Count - q;
        if (near) { for (int i = 0; i < 4; i++) g.B[q - 4 + i] = (byte)(len >> (8 * i)); }
        else { if (len > 127) throw new InvalidOperationException("short jump over " + len); g.B[q - 1] = (byte)len; }
    }

    // ---------------- running one program on this process's arm ----------------

    private sealed class Rig
    {
        public readonly Bus Bus = new(); public I386 Cpu = null!; public int Uses; public string Arm = "";
        public long JitInstr, Compiled, Declines, Invalid, RunX64, RunIl;
        public void Fresh(bool dev, bool strict = false)
        {
            if (Cpu != null) Bank();
            Bus.Dev = dev; Cpu = new I386(strict ? FuzzCpu with { Strict = true } : FuzzCpu, MemSize, Bus); Uses = 0;
            if (!Cpu.SetArm(Arm, out string why)) throw new InvalidOperationException(why);
        }
        public void Bank() { if (Cpu == null) return; if (I386.JitStats) { JitInstr += Cpu.JitInstrsTotal; var (x, i) = Cpu.ArmRunInstrs(); RunX64 += x; RunIl += i; } Compiled += Cpu.JitCompiled; Declines += Cpu.JitDeclines; Invalid += Cpu.JitInvalid; }
    }

    private static ulong Mix(ulong h, ulong v) { h ^= v; h *= 1099511628211UL; return h ^ h >> 29; }

    private sealed class Tap
    {
        public StreamWriter? W; public int At = -1, Fine = -1; public string? MemOut;
    }

    /// <summary>Runs the program; returns (hash of every compare point, compare points, instructions, end reason, mutant applied).</summary>
    private static (ulong h, int points, long instr, string end, bool applied) RunCase(Rig rig, Prog p, int passes, Mutant? mut, Tap? tap)
    {
        var cpu = rig.Cpu; var bus = rig.Bus; ulong h = 14695981039346656037UL; int points = 0; long instr = 0; string end = "cap"; bool applied = false;
        var mr = new Random(p.Seed * 7919 + 5);
        // translation mutant: one site of its kind, patched in arm A's copy of the program (taken out again while RAM is hashed)
        uint tAddr = 0; byte tOld = 0, tNew = 0; bool tOn = false;
        if (mut is { Kind: 'T' })
        {
            var cand = p.Sites.Where(s => s.kind == mut.Site).Select(s => (s.addr, v: mut.Tr!(p.Img[s.addr]))).Where(c => c.v >= 0 && (byte)c.v != p.Img[c.addr]).ToList();
            if (cand.Count > 0) { var c = cand[mr.Next(cand.Count)]; tAddr = c.addr; tOld = p.Img[c.addr]; tNew = (byte)c.v; tOn = applied = true; }
        }
        int sPass = mr.Next(passes), sBatch = mr.Next(10);
        if (mut is { Kind: 'E' }) applied = true;
        for (int pass = 0; pass < passes; pass++)
        {
            Buffer.BlockCopy(p.Img, 0, cpu.Mem, 0, MemSize);
            if (tOn) cpu.Mem[tAddr] = tNew;
            bus.PitSlow = (p.Seed & 3) == 0;   // FORMS7
            bus.Reset();
            bus.RevCpu = RvBOn || Bus.Clk || PitOn ? cpu : null;   // REV-B2 / lane CLK
            cpu.ResetPm(Code); cpu.Cycle = 0; cpu.Intr = false; cpu.ArmResetModel();   // (every pass starts from the same architectural state, whatever ran before)
            end = "cap";
            for (int b = 0; b < p.Batch.Length; b++)
            {
                int n = p.Batch[b];
                if (tap != null && CutAt is { } cut && cut.Point == points) n = Math.Min(n, cut.N);   // NETGAP, X86_ARMFUZZ_CUT=point:n with --dump: that batch stops after n steps (find by halving where two arms part when single steps show nothing)
                if (p.Irq[b]) cpu.RaiseIrq();
                bool fine = tap != null && tap.Fine == points;
                try
                {
                    if (fine)
                    {
                        if (mut is { Kind: 'S' } && pass == sPass && b == sBatch) { StateMutate(cpu, mut.State, mr); applied = true; }
                        for (int i = 0; i < n && !cpu.Halt; i++)
                        {
                            uint ip = cpu.NextIp;
                            uint cl0 = cpu.R[1] & 0xff; cpu.Step(1);
                            tap!.W!.WriteLine($"fine {i} eip {ip:X8} cl {cl0:X2} cycle {cpu.Cycle} arch {cpu.ArmDigest():X16} win {Win(cpu):X16} bus {bus.H:X16}");
                            if (int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_TAPFINEAT"), out int tfa) && (i == tfa || i == tfa - 1)) foreach (var (name, v) in cpu.ArmFields()) tap.W.WriteLine($"ffield {i} {name} {v:X}");   // (review of S3)
                        }
                    }
                    else
                    {   // a state mutant: the state is wrong when a batch starts (what a wrong block exit leaves at a sync point); the batch then runs
                        // as on the other arm, so a wrong bit that the program overwrites before the next compare is rightly not seen
                        if (mut is { Kind: 'S' } && pass == sPass && b == sBatch) { StateMutate(cpu, mut.State, mr); applied = true; }
                        cpu.Step(n);
                    }
                }
                catch (I386AbortException e) { end = "abort " + e.Message; h = Mix(h, (ulong)e.Message.Sum(ch => (long)ch) + 0xAB0u); }
                ulong d = Mix(Mix(cpu.ArmDigest(), Win(cpu)), bus.H ^ (ulong)bus.N << 40);
                h = Mix(h, d);
                if (tap != null)
                {
                    tap.W!.WriteLine($"point {points} pass {pass} batch {b} n {n} irq {(p.Irq[b] ? 1 : 0)} cycle {cpu.Cycle} eip {cpu.NextIp:X8} halt {(cpu.Halt ? 1 : 0)} arch {cpu.ArmDigest():X16} win {Win(cpu):X16} bus {bus.H:X16}/{bus.N}");
                    if (tap.At == points)
                    {
                        foreach (var (name, v) in cpu.ArmFields()) tap.W.WriteLine($"field {name} {v:X}");
                        tap.W.WriteLine("model " + Convert.ToHexString(cpu.ArmModel()));
                        if (tap.MemOut != null) { if (tOn) cpu.Mem[tAddr] = tOld; File.WriteAllBytes(tap.MemOut, cpu.Mem.AsSpan(0, MemSize).ToArray()); if (tOn) cpu.Mem[tAddr] = tNew; }
                    }
                }
                points++;
                if (end.StartsWith("abort")) break;
                // T1-tests: with the review-S1 templates on, a template's own "sti; hlt" waits for the next interrupt (the batch schedule raises
                // one before every second batch); it used to end the program there (49% of those programs). Off: as before.
                if (cpu.Halt && RevS1Fix && (RevS1 & 16) != 0 && cpu.NextIp != p.MainHlt + 1 && !(cpu.NextIp >= Stubs && cpu.NextIp < Stubs + 0x800) && (cpu.GetFlags() & 0x200) != 0 && b + 1 < p.Batch.Length) continue;
                if (cpu.Halt) { end = cpu.NextIp == p.MainHlt + 1 ? "done" : cpu.NextIp >= Stubs && cpu.NextIp < Stubs + 0x800 ? $"fault{(cpu.NextIp - Stubs) / 8}" : $"hlt@{cpu.NextIp:X}"; break; }
            }
            instr += cpu.Cycle;
            if (tOn) cpu.Mem[tAddr] ^= (byte)(tOld ^ tNew);
            ulong full = cpu.ArmMemHash(0, MemSize);
            if (tOn) cpu.Mem[tAddr] ^= (byte)(tOld ^ tNew);
            h = Mix(h, full);
            if (tap != null) tap.W!.WriteLine($"passend {pass} end {end} cycle {cpu.Cycle} ram {full:X16}");
            // NETGAP, X86_ARMFUZZ_BGWAIT=1 (only with the background compiler, the net's bgflush leg): after a pass of every SECOND program wait until the compiler
            // thread has delivered everything it was asked for. So the next pass runs that code whatever the host's load, and the arena fills in every run.
            // The other programs run on freely (code arrives in the middle of a program).
            if (BgWait && (p.Seed & 1) == 0) cpu.JitFlush();
        }
        return (h, points, instr, end, applied);
    }

    private static readonly (int Point, int N)? CutAt = Environment.GetEnvironmentVariable("X86_ARMFUZZ_CUT") is { } cs && cs.Split(':') is { Length: 2 } cp ? (int.Parse(cp[0]), int.Parse(cp[1])) : null;
    private static readonly bool BgWait = Environment.GetEnvironmentVariable("X86_ARMFUZZ_BGWAIT") == "1" && Environment.GetEnvironmentVariable("X86_ARMFUZZ_BG") == "1";
    private static ulong Win(I386 c) => c.ArmMemHash(Data, Data + 0x10000) ^ c.ArmMemHash(0x7E000, 0x80000) * 3 ^ c.ArmMemHash(0x6000, 0x8000) * 5;

    private static void StateMutate(I386 c, int st, Random r)
    {
        void Fl(uint bit) { c.GetFlags(); c.Flags ^= bit; }
        switch (st)
        {
            case 1: c.Cycle++; break;
            case 2: Fl(1); break; case 3: Fl(4); break; case 4: Fl(0x10); break; case 5: Fl(0x40); break; case 6: Fl(0x80); break; case 7: Fl(0x400); break; case 8: Fl(0x800); break;
            case 9: c.R[r.Next(4)] ^= 1; break;
            case 10: c.R[r.Next(4)] ^= 0x80000000; break;
            case 11: { int i = r.Next(4); if ((c.R[i] >> 16) != 0) c.R[i] &= 0xffff; else c.R[i] ^= 0x10000; break; }
            case 12: c.R[4] += 4; break;
            case 13: c.R[6] += 1; break;
            case 14: c.Mem[Data + r.Next(0xF000)] ^= 1; break;
            case 15: { uint a = c.R[4] & (MemSize - 1); c.Mem[a] ^= 0x10; break; }
            case 16: c.Mem[Far + r.Next(0x80000)] ^= 1; break;
            case 17: c.ArmMutateModel(0); break;
            case 18: c.ArmMutateModel(1); break;
            case 19: c.ArmMutateModel(2); break;
            case 20: c.Cr2 ^= 1; break;
            case 21: c.R[r.Next(4)] ^= 0x100; break;
        }
    }

    // ---------------- the child: one arm, a range of seeds ----------------

    /// <summary>Exit code of a child that stopped at its time cap (the parent starts another child after the capped seed).</summary>
    private const int RcCapped = 67;

    /// <summary>The per-program time cap (--cap SECONDS, default 30 from the parent, 0 = none). A program is not allowed to hold a shard for ever
    /// (seed 207064 with lane S3's templates patches a byte and leaves REP LODSW with ECX about 1.6e9, on both arms alike). The CPU has no
    /// way to stop inside one Step, so the child writes "seed cap", flushes and EXITS with rc 67; the parent starts a new child at the next
    /// seed. A capped seed is never compared: the parent counts it ("capped") and names it, and a mutant that alone is capped is CAUGHT.</summary>
    private sealed class CapWatch
    {
        private readonly StreamWriter _w; private readonly long _ticks; private int _seed = -1; private long _t0;
        public CapWatch(StreamWriter w, int sec)
        {
            _w = w; _ticks = sec * Stopwatch.Frequency;
            if (sec <= 0) return;
            new System.Threading.Thread(() =>
            {
                for (; ; )
                {
                    System.Threading.Thread.Sleep(200);
                    lock (this)
                    {
                        if (_seed < 0 || Stopwatch.GetTimestamp() - _t0 < _ticks) continue;
                        _w.WriteLine($"{_seed} cap"); _w.WriteLine($"#capped {_seed} after {sec} s"); _w.Flush();
                        Environment.Exit(RcCapped);
                    }
                }
            }) { IsBackground = true }.Start();
        }
        public void Start(int seed) { lock (this) { _t0 = Stopwatch.GetTimestamp(); _seed = seed; } }
        /// <summary>(call inside lock (this), with the result line written in the same lock)</summary>
        public void Done() { _seed = -1; }
    }

    private static int Child(string[] args, string arm)
    {
        int first = int.Parse(Arg(args, "--first") ?? "0"), seeds = int.Parse(Arg(args, "--seeds") ?? "100"), passes = int.Parse(Arg(args, "--passes") ?? "2");
        string outPath = Arg(args, "--armout")!;
        Mutant? mut = Arg(args, "--mut") is string mn ? Mutants.First(x => x.Name == mn) : null;
        // --fresh: a new CPU for every program (no compiled blocks left by earlier ones). A mutant run always does: its catches must not come from
        // the history. The campaign reuses a CPU for 256 programs on purpose (stale blocks must be thrown away correctly).
        bool fresh = args.Contains("--fresh") || mut != null;
        var rigs = new[] { new Rig { Arm = arm }, new Rig { Arm = arm }, new Rig { Arm = arm } };   // (NETGAP: [2] = strict)
        using var w = new StreamWriter(outPath);
        if (Arg(args, "--dump") is string ds)
        {
            w.AutoFlush = true;   // (review of S3: a run that never ends still leaves its trace)
            var p = Generate(int.Parse(ds)); var rig = rigs[0]; rig.Fresh(p.Dev, p.Strict);
            var tap = new Tap { W = w, At = int.Parse(Arg(args, "--at") ?? "-1"), Fine = int.Parse(Arg(args, "--fine") ?? "-1"), MemOut = Arg(args, "--memout") };
            // the same history as the campaign run is NOT replayed (a fresh CPU): a difference that needs blocks left by earlier seeds shows as "no difference when replayed alone"
            RunCase(rig, p, passes, mut, tap);
            return 0;
        }
        long points = 0, instr = 0; int na = 0; var ends = new Dictionary<string, int>();
        w.AutoFlush = true;   // NET200: every result line at once: the parent watches this file and kills a child that stops writing (RunArm)
        var cap = new CapWatch(w, int.Parse(Arg(args, "--cap") ?? "0"));
        using var endsW = Environment.GetEnvironmentVariable("X86_ARMFUZZ_ENDS") == "1" ? new StreamWriter(outPath + ".ends") : null;   // T1-tests: where the programs that do not reach main's HLT stop
        var sw = Stopwatch.StartNew(); var bc0 = I386.ArmBackendNow();
        for (int s = first; s < first + seeds; s++)
        {
            var p = Generate(s);
            var rig = rigs[p.Strict ? 2 : p.Dev ? 1 : 0];
            if (rig.Cpu == null || rig.Uses >= 256 || fresh) rig.Fresh(p.Dev, p.Strict);
            rig.Uses++;
            Tap? rtap = null;   // (review of S3) X86_ARMFUZZ_TAPSEED=n: the trace of seed n INSIDE its shard (with the blocks earlier seeds left), to <armout>.tap
            if (int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_TAPSEED"), out int tsd) && tsd == s)
                rtap = new Tap { W = new StreamWriter(outPath + ".tap") { AutoFlush = true }, At = int.Parse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_TAPAT") ?? "-1"), Fine = int.Parse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_TAPFINE") ?? "-1"), MemOut = Environment.GetEnvironmentVariable("X86_ARMFUZZ_TAPMEM") is string tm ? outPath + tm : null };
            cap.Start(s);
            // (T1 fix pass) X86_ARMFUZZ_CAPTEST=n: a planted error in the NET ITSELF, never in use: every arm but the interpreter reports seed n as capped,
            // exactly as CapWatch does. "--x86net" must then FAIL that leg (the arm capped alone), and "--kill" must call it caught.
            if (arm != "interp" && int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_CAPTEST"), out int capt) && capt == s) { w.WriteLine($"{s} cap"); w.WriteLine($"#capped {s} by X86_ARMFUZZ_CAPTEST"); w.Flush(); Environment.Exit(RcCapped); }
            // NET200, X86_ARMFUZZ_HANGTEST=n: a planted error in the NET ITSELF, never in use: every arm but the interpreter never comes back from seed n
            // and its own watchdog does nothing (as native code that loops: the watchdog's exit never runs). The PARENT must kill the child, count the
            // seed as "capped on the arm alone" (= FAIL / CAUGHT) and run the rest of the shard in a new child.
            if (arm != "interp" && int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_HANGTEST"), out int hangt) && hangt == s) { lock (cap) cap.Done(); System.Threading.Thread.Sleep(System.Threading.Timeout.Infinite); }
            var (h, pts, ins, end, applied) = RunCase(rig, p, passes, mut, rtap);
            rtap?.W?.Dispose();
            points += pts; instr += ins; if (mut != null && !applied) na++;
            string ek = end.StartsWith("abort") ? "abort" : end.StartsWith("hlt@") ? "hlt-elsewhere" : end;
            // (T1-tests: "@last" = it stopped in the LAST round of main's loop, as the probes and the guarded templates do on purpose: the program ran its course)
            if (ek != "done" && ek != "abort" && BitConverter.ToUInt32(rig.Cpu.Mem, (int)Vars) == 1) ek += "@last";
            ends[ek] = ends.GetValueOrDefault(ek) + 1;
            if (endsW != null && end != "done")
            {   // (a fault's handler stub halts: the faulting EIP is on the stack, after the error code of #DF / #TS..#PF / #AC)
                uint sp = rig.Cpu.R[4] & (MemSize - 1); int vec = end.StartsWith("fault") ? int.Parse(end[5..]) : -1; uint at = vec >= 0 ? BitConverter.ToUInt32(rig.Cpu.Mem, (int)(sp + (vec is 8 or (>= 10 and <= 14) or 17 ? 4u : 0u)) & (MemSize - 4)) : rig.Cpu.NextIp;
                endsW.WriteLine($"{s} {end} eip {at:X8} bytes {(at < MemSize - 8 ? Convert.ToHexString(p.Img, (int)at, 6) : "-")} in {p.Funcs.FirstOrDefault(q => at >= q.at && at < q.end).name ?? "?"}");
            }
            lock (cap) { cap.Done(); w.WriteLine($"{s} {pts} {ins} {h:X16}{(mut != null && !applied ? " na" : "")}"); }
        }
        foreach (var r in rigs) r.Bank();
        if (Environment.GetEnvironmentVariable("X86_ARMFUZZ_SUM") is { Length: > 0 } sumTo) File.WriteAllText(sumTo + "_" + arm + "_" + first + ".txt", I386.BackendSummary());   // FORMS7: the back end's own report of the shard
        long ji = rigs.Sum(r => r.JitInstr);
        // (runx64 / runil + the backend counters: what really ran natively and what fell back to il; the parent adds the shards up and judges the arm)
        w.WriteLine($"#stat arm {arm} cases {seeds} points {points} instr {instr} jitinstr {(I386.JitStats ? ji : -1)} compiled {rigs.Sum(r => r.Compiled)} declines {rigs.Sum(r => r.Declines)} invalid {rigs.Sum(r => r.Invalid)} na {na} secs {sw.Elapsed.TotalSeconds:F1} ends {string.Join(",", ends.OrderBy(e => e.Key).Select(e => e.Key + ":" + e.Value))} runx64 {(I386.JitStats ? rigs.Sum(r => r.RunX64) : -1)} runil {(I386.JitStats ? rigs.Sum(r => r.RunIl) : -1)} {(I386.ArmBackendNow() - bc0).Wire()}");
        return 0;
    }

    // ---------------- the parent ----------------

    private static string? Arg(string[] a, string k) => X86Arms.Arg(a, k);

    public static int Run(string[] args)
    {
        if (args.Contains("--mutant") && Arg(args, "--mutant") == "list") { foreach (var m in Mutants) Console.WriteLine($"{m.Kind} {m.Name,-22} {m.What}"); return 0; }
        if (args.Contains("--f16reach")) return F16Reach(args);
        var arms = X86Arms.Parse(args, "il,interp");
        int hot = int.Parse(Arg(args, "--hot") ?? "2"); bool stat = !args.Contains("--nostat");
        if (args.Contains("--child"))
        {
            // (the parent already gave this process the arm's environment; set again so a hand-run child is the same)
            int arc = X86Arms.Apply("x86armfuzz", arms[0], hot, stat); if (arc != 0) return arc;
            return S2fStrict(Child(args, arms[0]), arms[0]);   // S2 flags hook (X86_ARMFUZZ_NOARENAFULL=1: a child whose arena filled up is not an x64 result)
        }
        if (arms.Length == 1 && args.Contains("--freshA")) arms = new[] { arms[0], arms[0] };   // --arm X --freshA: X on a fresh CPU per program against X with its history
        if (arms.Length != 2) throw new ArgumentException("--x86armfuzz --arm needs two arms (A,B)");
        // refuse here, loudly, before any work (the children would refuse too)
        foreach (var a in arms) { var probe = X86Arms.RunChild(a, new[] { "--x86armfuzz", "--child", "--arm", a, "--seeds", "0", "--armout", Path.Combine(Path.GetTempPath(), $"x86armfuzz_probe_{Environment.ProcessId}.txt") }, hot, stat); if (probe.Rc == X86Arms.RcRefused) { Console.WriteLine(probe.Out.Trim()); Console.WriteLine($"x86armfuzz: ARMS {arms[0]} vs {arms[1]}: REFUSED (arm {a} cannot run in this build); nothing was compared"); return X86Arms.RcRefused; } }
        try { File.Delete(Path.Combine(Path.GetTempPath(), $"x86armfuzz_probe_{Environment.ProcessId}.txt")); } catch { }

        int first = int.Parse(Arg(args, "--first") ?? "1"), seeds = int.Parse(Arg(args, "--seeds") ?? "2000"), shard = int.Parse(Arg(args, "--shard") ?? "1000");
        int jobs = int.Parse(Arg(args, "--jobs") ?? Math.Max(2, Environment.ProcessorCount).ToString()), passes = int.Parse(Arg(args, "--passes") ?? "2"), detail = int.Parse(Arg(args, "--detail") ?? "3");
        string dir = Path.Combine(Arg(args, "--work") ?? Path.GetTempPath(), $"x86armfuzz_{Environment.ProcessId}"); Directory.CreateDirectory(dir);
        var report = new StringBuilder();
        void Say(string s) { Console.WriteLine(s); report.AppendLine(s); }
        // --cap SECONDS: the per-program time cap (default 30, 0 = none; see CapWatch). --envA "K=V;K=V": switches of arm A's processes only
        // (an x64 arm with a switch list, or a planted error of the back end, against a reference arm that never sees them).
        var envA = (Arg(args, "--envA") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(kv => { int q = kv.IndexOf('='); if (q <= 0) throw new ArgumentException("--envA: K=V;K=V"); return (kv[..q], (string?)kv[(q + 1)..]); }).ToArray();
        var cfg = new Cfg(arms, hot, stat, passes, dir, jobs, shard, args.Contains("--freshA"), int.Parse(Arg(args, "--cap") ?? "30"), envA);
        int rc;
        try
        {
            if (Arg(args, "--mutant") is string mspec) rc = MutantRun(cfg, mspec, first, int.Parse(Arg(args, "--mutcases") ?? seeds.ToString()), Say, args.Contains("--mutdetail"));
            else rc = Campaign(cfg, first, seeds, detail, Say, int.Parse(Arg(args, "--classify") ?? "400"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
        if (Arg(args, "--out") is string op) File.WriteAllText(op, report.ToString());
        return rc;
    }

    private sealed record Cfg(string[] Arms, int Hot, bool Stat, int Passes, string Dir, int Jobs, int Shard, bool FreshA = false, int Cap = 30, (string, string?)[]? EnvA = null);

    private sealed class ArmRun { public readonly Dictionary<int, string> Lines = new(); public readonly List<string> Stats = new(); public readonly List<int> Capped = new(); public readonly List<int> Killed = new(); public readonly List<string> Notes = new(); public string Err = "", Inval = ""; public long FlushLeft; }   // NETGAP: Inval = why a child says its run is no result for its arm; FlushLeft = flushes a compiler thread saw due and left alone
    private static bool IsCap(string? l) => l != null && l.EndsWith(" cap");

    /// <summary>One arm over [first, first + seeds), in shards of child processes; extraEnv / mut for a mutant arm.</summary>
    private static ArmRun RunArm(Cfg c, string arm, int first, int seeds, string? mut, (string, string?)[]? extraEnv, int par, string tag, bool fresh = false, bool armA = false)
    {
        var res = new ArmRun(); var shards = new List<(int f, int n)>();
        if (armA && c.EnvA is { Length: > 0 }) extraEnv = c.EnvA.Concat(extraEnv ?? Array.Empty<(string, string?)>()).ToArray();
        for (int f = first; f < first + seeds; f += c.Shard) shards.Add((f, Math.Min(c.Shard, first + seeds - f)));
        Parallel.ForEach(shards, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, par) }, sh =>
        {
            // (a child that stops at the time cap of a program exits with rc 67 after naming the seed: the rest of the shard runs in a new child)
            int f = sh.f, n = sh.n, part = 0, stops = 0;
            // NET200: at most ShardStops programs of a shard may end at the time cap or by the parent's kill; then the shard is given up and FAILS (its
            // other programs are missing). Without this a planted error that hangs every program costs cap + 20 s a program: hours, and no verdict.
            const int ShardStops = 3;
            while (n > 0)
            {
                string file = Path.Combine(c.Dir, $"{tag}_{arm}_{sh.f}_{part++}.txt");
                var a = new List<string> { "--x86armfuzz", "--child", "--arm", arm, "--first", f.ToString(), "--seeds", n.ToString(), "--passes", c.Passes.ToString(), "--hot", c.Hot.ToString(), "--armout", file, "--cap", c.Cap.ToString() };
                if (!c.Stat) a.Add("--nostat");
                if (mut != null) { a.Add("--mut"); a.Add(mut); }
                if (fresh) a.Add("--fresh");
                // NET200: the parent's own deadline. The child's watchdog (CapWatch) ends a program after c.Cap seconds; a child that cannot run it
                // (native code that loops) writes nothing more: after c.Cap + 20 s without a new line the parent kills it.
                // The child's whole time limit: 90 s + 1 s a program (x64; 2 s interpreter, 4 s IL JIT). A shard of 256 takes 5 to 50 s on a 4-core PC, so
                // this is 7 times and more; a planted error that makes every program crawl below the program cap ends here, as a FAILED shard.
                int whole = c.Cap > 0 ? 90 + n * (arm == "il" ? 4 : arm == "interp" ? 2 : 1) : 0;
                var r = X86Arms.RunChild(arm, a, c.Hot, c.Stat, extraEnv, whole, c.Cap > 0 ? file : null, c.Cap > 0 ? c.Cap + 20 : 0);
                int capped = -1;
                // NET200: lane S6's "must be 0" counter, read here: a child that says an arena flush ran on a compiler thread has failed, whatever it computed
                if (r.Out.Contains("AN ARENA FLUSH RUNS ON A COMPILER THREAD")) lock (res) res.Err += $"[{arm} shard {sh.f}: an arena flush ran on a COMPILER THREAD (lane S6-hard: must be 0)] ";
                { var fm = System.Text.RegularExpressions.Regex.Match(r.Out, @"flush left to the CPU thread by a compile-only pass (\d+)"); if (fm.Success) lock (res) res.FlushLeft += long.Parse(fm.Groups[1].Value); }   // NETGAP
                lock (res)
                {
                    if (File.Exists(file))
                    {
                        foreach (var l in File.ReadAllLines(file))
                        {
                            if (l.StartsWith("#capped ")) { capped = int.Parse(l.Split(' ')[1]); res.Capped.Add(capped); }
                            else if (l.StartsWith('#')) res.Stats.Add(l);
                            else { int sp = l.IndexOf(' '); if (sp > 0) res.Lines[int.Parse(l[..sp])] = l; }
                        }
                        try { File.Delete(file); } catch { }
                    }
                    if (r.Rc == X86Arms.RcParentLate)
                    {   // the lines it wrote are read above; the rest of the shard is not run: the shard FAILS
                        int got = 0; foreach (var kv in res.Lines) if (kv.Key >= f && kv.Key < f + n) got++;
                        res.Killed.Add(f + got); res.Notes.Add($"parentlate {f + got}: the child ran over its whole time limit of {whole} s with {got} of {n} programs done; killed by the parent");
                        res.Err += $"[{arm} shard {sh.f}: STILL RUNNING after its whole time limit of {whole} s ({got} of {n} programs done): killed by the parent, the shard FAILS] ";
                        break;
                    }
                    if (r.Rc == X86Arms.RcParentKill)
                    {   // the program after the last one that wrote its line never came back: it is "capped" (on this arm), named, and the shard goes on after it
                        if (capped >= f) { res.Killed.Add(capped); res.Notes.Add($"parentkill {capped}: the child's own watchdog named the program and then could not exit; killed by the parent"); }   // (its "seed cap" line is already read)
                        else
                        {
                            int last = f - 1; foreach (var kv in res.Lines) if (kv.Key >= f && kv.Key < f + n && kv.Key > last) last = kv.Key;
                            capped = last + 1;
                            if (capped < f + n) { res.Lines[capped] = $"{capped} cap"; res.Capped.Add(capped); res.Killed.Add(capped); res.Notes.Add($"parentkill {capped}: no result line for {c.Cap + 20} s, the child was killed by the parent"); }
                            else res.Err += $"[{arm} shard {sh.f}: the child wrote every line and then hung: killed by the parent] ";
                        }
                        if (capped >= f + n - 1) break;
                        if (++stops >= ShardStops) { res.Err += $"[{arm} shard {sh.f}: GIVEN UP after {stops} programs that hit the time cap or were killed by the parent (last: {capped}); {f + n - (capped + 1)} programs of the shard were not run] "; break; }
                        n = f + n - (capped + 1); f = capped + 1; continue;
                    }
                    if (r.Rc == RcArenaFull) res.Inval += $"[{arm} shard {sh.f}: the native arena filled up, regions fell back to il] ";   // NETGAP: said apart: still a FAIL, but no catch of a planted error
                    if (r.Rc != 0 && !(r.Rc == RcCapped && capped >= f)) res.Err += $"[{arm} shard {sh.f}: rc {r.Rc}: {string.Join(" | ", r.Out.Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).TakeLast(4))}] ";
                }
                if (r.Rc != RcCapped || capped < f) break;
                if (++stops >= ShardStops && capped < f + n - 1) { lock (res) res.Err += $"[{arm} shard {sh.f}: GIVEN UP after {stops} programs that hit the time cap or were killed by the parent (last: {capped}); {f + n - (capped + 1)} programs of the shard were not run] "; break; }
                n = f + n - (capped + 1); f = capped + 1;
            }
        });
        return res;
    }

    private static string StatSum(ArmRun r)
    {
        long G(string k) => r.Stats.Sum(l => { var t = l.Split(' '); int i = Array.IndexOf(t, k); return i >= 0 ? long.Parse(t[i + 1]) : 0; });
        var ends = new Dictionary<string, long>();
        foreach (var l in r.Stats) { var t = l.Split(' '); int i = Array.IndexOf(t, "ends"); if (i >= 0) foreach (var e in t[i + 1].Split(',')) { var kv = e.Split(':'); ends[kv[0]] = ends.GetValueOrDefault(kv[0]) + long.Parse(kv[1]); } }
        long instr = G("instr"), ji = G("jitinstr");
        return $"cases {G("cases")}, compare points {G("points")}, instructions {instr}, run compiled {(ji < 0 ? "n/a" : $"{ji} ({100.0 * ji / Math.Max(1, instr):F1}%)")}, regions compiled {G("compiled")}, declines {G("declines")}, invalidated {G("invalid")}; ends: {string.Join(" ", ends.OrderByDescending(e => e.Value).Select(e => $"{e.Key} {e.Value}"))}";
    }

    /// <summary>The backend line of one arm's run (all shards): native share, fallbacks; invalid = why it is not a result for that arm (or null).</summary>
    private static string ArmNote(string arm, ArmRun r, out string? invalid)
    {
        long G(string k) => r.Stats.Sum(l => { var t = l.Split(' '); int i = Array.IndexOf(t, k); return i >= 0 ? long.Parse(t[i + 1]) : 0; });
        var c = r.Stats.Aggregate(default(I386.ArmBackendCounts), (s, l) => s + I386.ArmBackendCounts.FromWire(l));
        long rx = G("runx64"), ri = G("runil");
        string note = I386.ArmBackendNote(arm, c, rx < 0 ? -1 : rx, ri < 0 ? -1 : ri, G("instr"), out invalid);
        if (invalid == null && r.Stats.Count == 0) invalid = "no shard reported its counters";
        return note;
    }

    /// <summary>Print both arms' backend lines; returns the arms that are invalid ("arm x64: all 12 compiled regions FELL BACK to il", ...).</summary>
    private static List<string> ArmNotes(Cfg c, ArmRun[] runs, Action<string> Say)
    {
        var bad = new List<string>();
        for (int i = 0; i < 2; i++)
        {
            Say($"x86armfuzz: [{c.Arms[i]}] {ArmNote(c.Arms[i], runs[i], out string? inv)}");
            if (inv != null) { bad.Add($"arm {c.Arms[i]}: {inv}"); Say($"x86armfuzz: *** [{c.Arms[i]}] INVALID as an {c.Arms[i]} run: {inv} ***"); }
        }
        return bad;
    }

    private static int Campaign(Cfg c, int first, int seeds, int detail, Action<string> Say, int maxClassify)
    {
        var sw = Stopwatch.StartNew();
        ArmRun? ra = null, rb = null;
        Parallel.Invoke(() => ra = RunArm(c, c.Arms[0], first, seeds, null, null, c.Jobs / 2, "a", c.FreshA, true), () => rb = RunArm(c, c.Arms[1], first, seeds, null, null, c.Jobs / 2, "b"));
        Say($"x86armfuzz: generator v{GenVersion}, arms {c.Arms[0]} vs {c.Arms[1]}, seeds {first}..{first + seeds - 1}, passes {c.Passes}, hot {c.Hot}, stat {(c.Stat ? 1 : 0)}{(c.FreshA ? ", arm A on a fresh CPU per program (history check)" : "")}, {sw.Elapsed.TotalSeconds:F0} s");
        Say($"x86armfuzz: [{c.Arms[0]}] {StatSum(ra!)}");
        Say($"x86armfuzz: [{c.Arms[1]}] {StatSum(rb!)}");
        var invalidArms = ArmNotes(c, new[] { ra!, rb! }, Say);
        if (ra!.Err.Length + rb!.Err.Length > 0) Say($"x86armfuzz: CHILD ERRORS {ra.Err}{rb.Err}");
        var bad = new List<int>(); int missing = 0; var capped = new List<int>();
        for (int s = first; s < first + seeds; s++)
        {
            bool ha = ra.Lines.TryGetValue(s, out var la), hb = rb.Lines.TryGetValue(s, out var lb);
            if (IsCap(la) || IsCap(lb)) { capped.Add(s); continue; }   // (never compared: see CapWatch)
            if (!ha || !hb) { missing++; continue; }
            if (la != lb) bad.Add(s);
        }
        if (capped.Count > 0) Say($"x86armfuzz: {capped.Count} programs hit the time cap of {c.Cap} s on an arm ({c.Arms[0]}: {ra.Capped.Count}, {c.Arms[1]}: {rb.Capped.Count}) and were NOT compared (seeds {string.Join(",", capped.Take(20))}{(capped.Count > 20 ? ",..." : "")})");
        if (missing > 0) Say($"x86armfuzz: {missing} seeds have no result from one arm (a child crashed): counted as differences");
        // every difference is replayed and classified (the first --detail of them in full)
        // (byte SHL/SAL/SHR by 16/24: the IL front end's inline form; fixed behind X86_JITSHB=1 in x64-L2, default off)
        var classes = new Dictionary<string, List<int>>(); int di = 0;
        foreach (int s in bad.Take(maxClassify)) { string cl = Detail(c, s, null, null, Say, di++ >= detail); if (!classes.TryGetValue(cl, out var l)) classes[cl] = l = new List<int>(); l.Add(s); }
        foreach (var kv in classes.OrderByDescending(k => k.Value.Count)) Say($"x86armfuzz: DIFFERENCE CLASS [{kv.Key}]: {kv.Value.Count} programs (seeds {string.Join(",", kv.Value.Take(12))}{(kv.Value.Count > 12 ? ",..." : "")})");
        if (bad.Count > maxClassify) Say($"x86armfuzz: {bad.Count - maxClassify} more differences not classified (--classify N)");
        Say($"x86armfuzz: RESULT {seeds - missing - bad.Count - capped.Count} of {seeds} programs equal on both arms, {bad.Count} DIFFERENT{(bad.Count > 0 ? " (seeds " + string.Join(",", bad.Take(40)) + (bad.Count > 40 ? ",..." : "") + ")" : "")}, {missing} missing, {capped.Count} capped");
        int rc = bad.Count == 0 && missing == 0 && ra.Err.Length + rb.Err.Length == 0 ? 0 : 1;
        if (invalidArms.Count > 0)
        {
            Say($"x86armfuzz: ARMS {c.Arms[0]} vs {c.Arms[1]}: INVALID COMPARISON: {string.Join("; ", invalidArms)}. The result above compares what really ran, it is NOT a result for the arm named (exit {(rc == 0 ? X86Arms.RcInvalid : rc)})");
            if (rc == 0) rc = X86Arms.RcInvalid;
        }
        return rc;
    }

    private static int MutantRun(Cfg c, string spec, int first, int cases, Action<string> Say, bool mutDetail)
    {
        var list = spec == "all" ? Mutants.ToList() : spec.Split(',').Select(n => Mutants.FirstOrDefault(m => m.Name == n) ?? throw new ArgumentException("no mutant " + n + " (--mutant list)")).ToList();
        var sw = Stopwatch.StartNew();
        // the reference arm once, and the control: arm A without a mutant must equal it on these very seeds
        ArmRun? rb = null, ctl = null;
        Parallel.Invoke(() => rb = RunArm(c, c.Arms[1], first, cases, null, null, c.Jobs / 2, "ref", true), () => ctl = RunArm(c, c.Arms[0], first, cases, null, null, c.Jobs / 2, "ctl", true, true));
        int ctlBad = Enumerable.Range(first, cases).Count(s => !ctl!.Lines.TryGetValue(s, out var x) || !rb!.Lines.TryGetValue(s, out var y) || (x != y && !IsCap(x) && !IsCap(y)));
        // the compiler's own mutants (E) count events across programs (1 device access in 1000): those runs keep their CPU from program to program, as
        // the campaign does, and have their own control in that very shape (one process, the CPU kept)
        int ctl2Bad = 0;
        if (list.Any(m => m.Kind == 'E') && c.Arms[0] == "il")
        {
            var ctl2 = RunArm(c with { Shard = cases }, c.Arms[0], first, cases, null, null, 1, "ctl2", false, true);
            ctl2Bad = Enumerable.Range(first, cases).Count(s => !ctl2.Lines.TryGetValue(s, out var x) || !rb!.Lines.TryGetValue(s, out var y) || x != y);
        }
        ctlBad += ctl2Bad;
        Say($"x86armfuzz: generator v{GenVersion}, mutants in arm {c.Arms[0]} against reference {c.Arms[1]}, seeds {first}..{first + cases - 1}; control (no mutant): {cases - ctlBad} of {cases} equal (the CPU-kept control for the compiler's mutants: {ctl2Bad} different){(ctlBad > 0 ? "  *** CONTROL DIFFERS: catches below prove nothing ***" : "")}");
        Say($"x86armfuzz: [{c.Arms[0]} control] {StatSum(ctl!)}");
        var invalidArms = ArmNotes(c, new[] { ctl!, rb! }, Say);
        int caught = 0, missed = 0, skipped = 0; var rows = new string[list.Count];
        Parallel.For(0, list.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, c.Jobs) }, i =>
        {
            var m = list[i];
            if (m.Kind == 'E' && c.Arms[0] != "il") { rows[i] = $"  SKIP    {m.Name,-22} (a switch of the IL compiler: arm A is {c.Arms[0]})"; lock (rows) skipped++; return; }
            var one = c with { Shard = cases };
            var ra = RunArm(one, c.Arms[0], first, cases, m.Kind == 'E' ? null : m.Name, m.Kind == 'E' ? new[] { (m.EnvK!, (string?)m.EnvV) } : null, 1, "m" + i, m.Kind != 'E', true);
            int applied = 0, hit = 0, firstHit = -1;
            for (int s = first; s < first + cases; s++)
            {
                if (!ra.Lines.TryGetValue(s, out var la)) { applied++; hit++; if (firstHit < 0) firstHit = s; continue; }   // (the mutant crashed the child: caught)
                if (la.EndsWith(" na")) continue;
                if (rb!.Lines.TryGetValue(s, out var lr) && IsCap(lr)) continue;   // (the reference hit the time cap: nothing to compare with; a mutant that ALONE is capped is caught below)
                applied++;
                if (!rb!.Lines.TryGetValue(s, out var lb) || la != lb) { hit++; if (firstHit < 0) firstHit = s; }
            }
            bool ok = hit > 0;
            lock (rows) { if (ok) caught++; else missed++; }
            rows[i] = $"  {(ok ? "CAUGHT" : "MISSED")}  {m.Name,-22} {m.Kind} applied in {applied,4} of {cases} programs, differs in {hit,4} ({100.0 * hit / Math.Max(1, applied),5:F1}%){(ok ? $", first seed {firstHit}" : "")}  {m.What}{(ra.Err.Length > 0 ? "  child: " + ra.Err : "")}";
            if (ok && mutDetail) lock (rows) Detail(c, firstHit, m.Kind == 'E' ? null : m.Name, m.Kind == 'E' ? new[] { (m.EnvK!, (string?)m.EnvV) } : null, Say);
        });
        foreach (var r in rows) Say(r);
        Say($"x86armfuzz: MUTANTS caught {caught} of {caught + missed}{(skipped > 0 ? $" ({skipped} skipped: not for this arm)" : "")}, missed {missed}, control differences {ctlBad}, {sw.Elapsed.TotalSeconds:F0} s");
        int rc = missed == 0 && ctlBad == 0 ? 0 : 1;
        if (invalidArms.Count > 0)
        {
            Say($"x86armfuzz: MUTANTS: INVALID RUN: {string.Join("; ", invalidArms)}. The catches above are catches against what really ran, NOT against the arm named (exit {(rc == 0 ? X86Arms.RcInvalid : rc)})");
            if (rc == 0) rc = X86Arms.RcInvalid;
        }
        return rc;
    }

    /// <summary>A seed that differs: replay both arms alone, name the first differing compare point, the fields and bytes there, then the first
    /// differing instruction of that batch.</summary>
    private static string Detail(Cfg c, int seed, string? mut, (string, string?)[]? env, Action<string> Say0, bool quiet = false)
    {
        Action<string> Say = quiet ? _ => { } : Say0;
        var p = Generate(seed);
        Say($"--- seed {seed}: paging {(p.Paging ? 1 : 0)} device {(p.Dev ? 1 : 0)} expand-down {(p.Xd ? 1 : 0)}, {p.Funcs.Count} functions{(mut != null ? ", mutant " + mut : "")}{(env != null ? ", " + env[0].Item1 + "=" + env[0].Item2 : "")}");
        string[] Dump(int i, params string[] extra)
        {
            string f = Path.Combine(c.Dir, $"d{seed}_{i}_{Guid.NewGuid():N}.txt");
            var a = new List<string> { "--x86armfuzz", "--child", "--arm", c.Arms[i], "--dump", seed.ToString(), "--passes", c.Passes.ToString(), "--hot", c.Hot.ToString(), "--armout", f };
            if (!c.Stat) a.Add("--nostat");
            if (i == 0 && mut != null) { a.Add("--mut"); a.Add(mut); }
            a.AddRange(extra);
            var r = X86Arms.RunChild(c.Arms[i], a, c.Hot, c.Stat, i == 0 ? (c.EnvA ?? Array.Empty<(string, string?)>()).Concat(env ?? Array.Empty<(string, string?)>()) : null, c.Cap > 0 ? c.Cap * 4 + 60 : 0);
            var l = File.Exists(f) ? File.ReadAllLines(f) : new[] { $"(no output, rc {r.Rc}: {r.Out.Trim()})" };
            try { File.Delete(f); } catch { }
            return l;
        }
        var ta = Dump(0); var tb = Dump(1);
        int k = 0; while (k < Math.Min(ta.Length, tb.Length) && ta[k] == tb[k]) k++;
        if (k >= Math.Max(ta.Length, tb.Length)) { Say("    no difference when this seed is replayed alone on a fresh CPU: it needs the compiled blocks earlier seeds left (rerun the shard with --first at its start)"); return "not reproduced alone (needs earlier seeds' blocks)"; }
        Say($"    first differing line {k}:\n      {c.Arms[0],-6} {(k < ta.Length ? ta[k] : "(none)")}\n      {c.Arms[1],-6} {(k < tb.Length ? tb[k] : "(none)")}");
        string at = k < ta.Length ? ta[k] : tb[k]; var tok = at.Split(' ');
        int point = tok[0] == "point" ? int.Parse(tok[1]) : tok[0] == "passend" ? ta.Take(k).Count(l => l.StartsWith("point ")) - 1 : -1;
        if (point < 0) return "unclassified";
        string ma = Path.Combine(c.Dir, $"mem{seed}_a.bin"), mb = Path.Combine(c.Dir, $"mem{seed}_b.bin");
        var da = Dump(0, "--at", point.ToString(), "--memout", ma); var db = Dump(1, "--at", point.ToString(), "--memout", mb);
        var fa = da.Where(l => l.StartsWith("field ")).ToArray(); var fb = db.Where(l => l.StartsWith("field ")).ToArray();
        for (int i = 0; i < Math.Min(fa.Length, fb.Length); i++) if (fa[i] != fb[i]) Say($"      {fa[i].Split(' ')[1],-10} {c.Arms[0]} {fa[i].Split(' ')[2],-10} {c.Arms[1]} {fb[i].Split(' ')[2]}");
        string moa = da.FirstOrDefault(l => l.StartsWith("model ")) ?? "", mob = db.FirstOrDefault(l => l.StartsWith("model ")) ?? "";
        if (moa != mob) Say("      MODEL block (CR4, TSC, MSRs, FPU, P6, SSE) differs at byte offsets " + string.Join(",", Enumerable.Range(0, Math.Min(moa.Length, mob.Length) / 2 - 3).Where(i => moa.Substring(6 + i * 2, 2) != mob.Substring(6 + i * 2, 2)).Take(24)));
        if (File.Exists(ma) && File.Exists(mb))
        {
            var xa = File.ReadAllBytes(ma); var xb = File.ReadAllBytes(mb); int shown = 0, total = 0;
            for (int i = 0; i < MemSize; i++) if (xa[i] != xb[i]) { total++; if (shown++ < 16) Say($"      RAM {i:X6} ({Region((uint)i)}): {c.Arms[0]} {xa[i]:X2} {c.Arms[1]} {xb[i]:X2}"); }
            if (total > 16) Say($"      ... {total} RAM bytes differ");
            try { File.Delete(ma); File.Delete(mb); } catch { }
        }
        var fna = Dump(0, "--fine", point.ToString()); var fnb = Dump(1, "--fine", point.ToString());
        var ga = fna.Where(l => l.StartsWith("fine ")).ToArray(); var gb = fnb.Where(l => l.StartsWith("fine ")).ToArray();
        int j = 0; while (j < Math.Min(ga.Length, gb.Length) && ga[j] == gb[j]) j++;
        if (j >= Math.Min(ga.Length, gb.Length) && ga.Length == gb.Length) { Say("      stepping that batch one instruction at a time shows no difference: it depends on the batch shape (block boundaries / budget)"); return "batch-shape dependent (no difference when single-stepped)"; }
        string la = j < ga.Length ? ga[j] : "(none)", lb = j < gb.Length ? gb[j] : "(none)";
        uint eip = Convert.ToUInt32((j < gb.Length ? gb[j] : ga[j]).Split(' ')[3], 16);
        var (len, text) = X86Disasm.Decode(a => a < MemSize ? p.Img[a] : -1, eip, eip, true);
        Say($"      FIRST DIVERGENT INSTRUCTION (step {j} of that batch) at EIP {eip:X8} [{Region(eip)}]: {text}   bytes {Convert.ToHexString(p.Img, (int)Math.Min(eip, MemSize - 16), Math.Max(1, len))}\n        {c.Arms[0],-6} {la}\n        {c.Arms[1],-6} {lb}");
        // the class of the difference: the instruction's form (opcode, the reg field of a group, a shift count), not its operands
        int o = (int)eip; while (o < MemSize - 8 && p.Img[o] is 0x66 or 0x67 or 0x64 or 0x65 or 0xF2 or 0xF3 or 0x26 or 0x2E or 0x36 or 0x3E) o++;
        byte b0 = p.Img[o], b1 = p.Img[o + 1]; string cls = text.Split(' ')[0];
        string size = b0 is 0xC0 or 0xD0 or 0xD2 ? " r/m8" : b0 is 0xC1 or 0xD1 or 0xD3 ? (o > eip && p.Img[eip] == 0x66 ? " r/m16" : " r/m32") : "";
        uint cl = Convert.ToUInt32((j < gb.Length ? gb[j] : ga[j]).Split(' ')[5], 16);
        int mod = b1 >> 6, rm = b1 & 7, immAt = o + 2 + (mod == 3 ? 0 : (rm == 4 ? 1 : 0) + (mod == 1 ? 1 : mod == 2 || (mod == 0 && rm == 5) ? 4 : 0));
        if (b0 is 0xC0 or 0xC1) cls += $"{size}, count {p.Img[immAt] & 31}";
        else if (b0 is 0xD2 or 0xD3) cls += $"{size}, count {cl & 31} (CL)";
        else if (b0 is 0xD0 or 0xD1) cls += $"{size}, count 1";
        else cls = text.Length > 40 ? text[..40] : text;
        return cls;
    }

    private static string Region(uint a) => a >= Data && a < Data + 0x10000 ? "data" : a >= Code && a < Code + 0x20000 ? "code" : a >= 0x70000 && a < 0x80000 ? "stack" : a >= Stubs && a < Stubs + 0x800 ? "handler stubs" : a >= 0x6000 && a < 0x8000 ? "counters / low scratch" : a >= Pd && a < Pt + 0x1000 ? "page tables" : a >= 0xA0000 && a < 0xC0000 ? "device window" : "other";
}
