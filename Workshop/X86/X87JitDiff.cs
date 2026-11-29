using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NesEmulator.X86;

namespace BrokenNes.Workshop.X86;

/// <summary>
/// <c>--x87jitdiff</c>: x87 edge cases run in a hot real-mode loop on a Pentium II, so the first passes run interpreted and the later ones as
/// compiled blocks (run with X86_JITSYNC=1 X86_JITHOT=2). Every pass clears a scratch area, runs the cases and copies the scratch out; each
/// pass's copy must equal the first one, and the printed hashes (memory, save state) must be the same with X86_NOJIT, X86_NOFPUFAST and
/// the default. Cases: stack over/underflow (masked and not), NaN / infinity / denormal operands, every rounding and precision control,
/// FIST overflow, unordered compares, FXAM, FCOMI / FCMOV, transcendentals, an SS-based and a segment-override operand (FDS), a 32-bit
/// address, and an x87 store into the next instruction (self-modifying code inside a block).
/// </summary>
internal static class X87JitDiff
{
    private const uint Code = 0x1000, Data = 0x6000, Scratch = 0x7000, ScratchLen = 0xC00, Smc = 0x7d00, OutSeg = 0x2000;
    private const int Passes = 20;

    private sealed class Asm
    {
        public readonly List<byte> B = new();
        public uint Pc => Code + (uint)B.Count;
        private uint _out = Scratch;
        public uint Out(int n) { uint a = _out; _out += (uint)n; if (_out > Scratch + ScratchLen) throw new InvalidOperationException("scratch full"); return a; }
        public void Raw(params int[] b) { foreach (int x in b) B.Add((byte)x); }
        public void W(uint v) { Raw((int)(v & 0xff), (int)(v >> 8 & 0xff)); }
        public void M(int esc, int reg, uint a) { Raw(0xd8 + esc, reg << 3 | 6); W(a); }              // ESC esc /reg [a16]
        public void R(int esc, int reg, int i) => Raw(0xd8 + esc, 0xc0 | reg << 3 | i);              // ESC esc /reg ST(i)
        public void Sw() { M(5, 7, Out(2)); }                                                       // FNSTSW m16
        public void Env() { M(1, 6, Out(14)); }                                                      // FNSTENV (16-bit: 14 bytes)
        public void Init() => Raw(0xdb, 0xe3);
        public void Clex() => Raw(0xdb, 0xe2);
        public void Cw(uint a) => M(1, 5, a);
    }

    public static int Run(string[] args)
    {
        // constants
        var data = new Dictionary<string, uint>();
        var dbytes = new List<byte>();
        uint Add(string n, byte[] b) { uint a = Data + (uint)dbytes.Count; data[n] = a; dbytes.AddRange(b); while (dbytes.Count % 8 != 0) dbytes.Add(0); return a; }
        uint F(string n, uint bits) => Add(n, BitConverter.GetBytes(bits));
        uint D(string n, double v) => Add(n, BitConverter.GetBytes(v));
        uint Q(string n, ulong v) => Add(n, BitConverter.GetBytes(v));
        uint H(string n, ushort v) => Add(n, BitConverter.GetBytes(v));
        F("f1.5", 0x3fc00000); F("fsnan", 0x7f800001); F("fqnan", 0x7fc00000); F("finf", 0x7f800000); F("fden", 0x00000001); F("fneg0", 0x80000000);
        F("f3", 0x40400000); F("f0", 0); F("fmax", 0x7f7fffff); F("fbig", 0x7effffff);
        D("d1e300", 1e300); Q("dqnan", 0x7ff8000000000000); Q("dsnan", 0x7ff0000000000001); Q("dden", 1); D("d2.5", 2.5); D("dm2.5", -2.5);
        D("d3.5", 3.5); D("d1e10", 1e10); D("d0.1", 0.1); D("d0.5", 0.5); D("dm1", -1); D("d32767.5", 32767.5); D("dm32768.5", -32768.5);
        D("d2p31", 2147483648.0); D("d2p63", 9.2233720368547758e18); D("dthird", 1.0 / 3); D("dninf", double.NegativeInfinity); D("d1e-310", 1e-310);
        Q("q_big", 0x7fffffffffffffff); Q("q_min", 0x8000000000000000); Q("q_odd", 0x0020000000000001);
        F("i_odd", 16777217); F("i_big", 0x7fffffc1);
        H("h_min", 0x8000); H("h_7", 7);
        uint[] cws = new uint[16];
        for (int rc = 0; rc < 4; rc++) for (int pc = 0; pc < 4; pc++) cws[rc * 4 + pc] = H($"cw{rc}{pc}", (ushort)(0x3f | pc << 8 | rc << 10));
        H("cwIE", 0x37e); H("cwAll", 0x340); H("cwZE", 0x37b);
        uint counter = Data + 0xff0;

        var a = new Asm();
        a.Raw(0xc7, 0x06); a.W(counter); a.W(Passes);          // mov word [counter], Passes
        a.Raw(0x31, 0xdb);                                      // xor bx, bx (SMC table index)
        a.Raw(0x31, 0xff);                                      // xor di, di
        a.Raw(0x31, 0xed);                                      // xor bp, bp
        uint top = a.Pc;
        // clear the scratch: push es; push ds; pop es; push di; mov di, Scratch; mov cx, len/2; xor ax, ax; rep stosw; pop di; pop es
        a.Raw(0x06, 0x1e, 0x07, 0x57, 0xbf); a.W(Scratch); a.Raw(0xb9); a.W(ScratchLen / 2); a.Raw(0x31, 0xc0, 0xf3, 0xab, 0x5f, 0x07);

        // 1. rounding and precision control: every RC x PC
        for (int k = 0; k < 16; k++)
        {
            a.Init(); a.Cw(cws[k]);
            a.M(5, 0, data["d2.5"]); a.M(7, 2, a.Out(2));        // FLD m64 2.5; FIST m16
            a.M(7, 3, a.Out(2));                                 // FISTP m16
            a.M(5, 0, data["dm2.5"]); a.M(3, 3, a.Out(4));       // FISTP m32 of -2.5
            a.M(5, 0, data["d3.5"]); a.M(7, 7, a.Out(8));        // FISTP m64 of 3.5
            a.M(5, 0, data["d0.1"]); a.M(4, 1, data["dthird"]);  // FLD 0.1; FMUL m64 1/3
            a.M(0, 0, data["f3"]);                               // FADD m32 3
            a.M(1, 2, a.Out(4)); a.M(5, 3, a.Out(8));            // FST m32; FSTP m64
            a.M(5, 0, data["dthird"]); a.M(4, 6, data["d0.1"]); a.M(5, 3, a.Out(8));   // 1/3 / 0.1
            a.M(5, 0, data["dthird"]); a.R(1, 7, 4); a.M(5, 3, a.Out(8));               // FRNDINT
            a.M(5, 0, data["d32767.5"]); a.M(7, 3, a.Out(2));    // FISTP m16 32767.5 (overflow by RC)
            a.M(5, 0, data["dm32768.5"]); a.M(7, 3, a.Out(2));
            a.M(5, 0, data["d1e-310"]); a.M(1, 3, a.Out(4));     // tiny -> m32 (underflow)
            a.M(5, 0, data["d1e300"]); a.M(1, 3, a.Out(4));      // huge -> m32 (overflow by RC)
            a.M(6, 0, data["h_7"]); a.M(2, 6, data["f3"]); a.M(5, 3, a.Out(8));          // FIADD m16? (DE /0 m16int) then FIDIV m32int: 7/3 bits... (DA /6)
            a.Sw();
        }
        // 2. FIST overflow -> integer indefinite (masked), and unmasked (no store, ES)
        a.Init();
        a.M(5, 0, data["d1e10"]); a.M(7, 2, a.Out(2)); a.M(3, 2, a.Out(4)); a.M(7, 7, a.Out(8)); a.Sw();
        a.M(5, 0, data["d2p31"]); a.M(3, 3, a.Out(4)); a.M(5, 0, data["d2p63"]); a.M(7, 7, a.Out(8));
        a.M(1, 0, data["fqnan"]); a.M(3, 3, a.Out(4)); a.M(1, 0, data["finf"]); a.M(7, 3, a.Out(2)); a.Sw(); a.Env();
        a.Init(); a.Cw(data["cwIE"]);
        a.M(5, 0, data["d1e10"]); a.M(7, 3, a.Out(2)); a.Sw(); a.Env();                 // unmasked: nothing stored, the stack stays
        a.M(3, 2, a.Out(4)); a.M(1, 2, a.Out(4)); a.Sw();                               // (ES pending: the helper path)
        a.Clex(); a.M(7, 3, a.Out(2)); a.Sw(); a.Clex();
        // 3. stack underflow, masked
        a.Init();
        a.M(1, 2, a.Out(4)); a.Sw(); a.M(5, 2, a.Out(8)); a.Sw(); a.M(0, 0, data["f1.5"]); a.Sw();
        a.M(0, 2, data["f1.5"]); a.Sw(); a.M(4, 3, data["d2.5"]); a.Sw(); a.M(7, 2, a.Out(2)); a.Sw(); a.M(3, 3, a.Out(4)); a.Sw();
        a.R(1, 1, 1); a.Sw(); a.R(1, 4, 0); a.Sw(); a.R(1, 4, 4); a.Sw(); a.R(1, 4, 5); a.Sw(); a.R(5, 3, 1); a.Sw(); a.R(0, 0, 3); a.Sw();
        a.R(6, 1, 1); a.Sw(); a.R(6, 3, 1); a.Sw(); a.R(2, 5, 1); a.Sw(); a.R(5, 4, 2); a.Sw(); a.R(1, 6, 2); a.Sw(); a.R(1, 7, 2); a.Sw(); a.Env();
        a.R(3, 6, 1); a.Raw(0x9c, 0x8f, 0x06); a.W(a.Out(2));                           // FCOMI empty; pushf; pop [m]
        a.R(2, 0, 1); a.Sw();                                                            // FCMOVB empty
        // 3b. underflow unmasked
        a.Init(); a.Cw(data["cwIE"]); a.M(1, 3, a.Out(4)); a.Sw(); a.Env(); a.Clex();
        a.R(1, 1, 3); a.Sw(); a.Clex(); a.R(5, 2, 1); a.Sw(); a.Clex(); a.M(0, 0, data["f3"]); a.Sw(); a.Clex();
        // 4. stack overflow
        a.Init();
        for (int k = 0; k < 8; k++) a.R(1, 5, 0);                                         // FLD1 x8
        a.R(1, 5, 0); a.Sw(); a.M(1, 0, data["f1.5"]); a.Sw(); a.M(7, 0, data["h_7"]); a.Sw(); a.M(3, 0, data["f3"]); a.Sw();
        a.M(5, 0, data["d2.5"]); a.Sw(); a.M(7, 5, data["q_big"]); a.Sw(); a.R(1, 0, 3); a.Sw(); a.R(1, 5, 3); a.Sw(); a.Env();
        for (int k = 0; k < 8; k++) a.M(5, 3, a.Out(8));
        a.Sw();
        a.Init(); a.Cw(data["cwIE"]); for (int k = 0; k < 8; k++) a.R(1, 5, 6);              // FLDZ x8
        a.M(1, 0, data["f1.5"]); a.Sw(); a.Env(); a.Clex(); a.M(5, 3, a.Out(8)); a.M(5, 3, a.Out(8)); a.Sw();
        // 5. NaN / inf / denormal operands and unordered compares
        a.Init();
        a.M(1, 0, data["fsnan"]); a.M(1, 2, a.Out(4)); a.M(5, 2, a.Out(8)); a.Sw();
        a.M(0, 2, data["f1.5"]); a.Sw(); a.M(4, 2, data["dqnan"]); a.Sw(); a.M(0, 3, data["f1.5"]); a.Sw();
        a.M(5, 0, data["dqnan"]); a.M(5, 0, data["d2.5"]); a.R(5, 4, 1); a.Sw(); a.R(0, 2, 1); a.Sw(); a.R(2, 5, 1); a.Sw();
        a.M(5, 0, data["dsnan"]); a.M(5, 0, data["dqnan"]); a.R(6, 3, 1); a.Sw();
        a.R(7, 4, 0); a.Raw(0xa3); a.W(a.Out(2)); a.Raw(0x9e, 0x9c, 0x8f, 0x06); a.W(a.Out(2));   // FNSTSW AX; mov [m], ax; sahf; pushf; pop [m]
        a.M(5, 0, data["dqnan"]); a.M(5, 0, data["d2.5"]); a.R(3, 5, 1); a.Raw(0x9c, 0x8f, 0x06); a.W(a.Out(2)); a.Sw();   // FUCOMI
        a.R(3, 6, 1); a.Raw(0x9c, 0x8f, 0x06); a.W(a.Out(2)); a.Sw();                                                     // FCOMI qNaN
        a.R(7, 5, 1); a.Raw(0x9c, 0x8f, 0x06); a.W(a.Out(2)); a.Sw(); a.R(7, 6, 1); a.Raw(0x9c, 0x8f, 0x06); a.W(a.Out(2)); a.Sw();
        a.Init();
        foreach (string n in new[] { "fsnan", "fqnan", "finf", "fden", "fneg0", "f0", "f1.5" })
        { a.M(1, 0, data[n]); a.R(1, 4, 5); a.Sw(); a.R(1, 4, 4); a.Sw(); a.R(1, 4, 0); a.R(1, 4, 1); a.M(5, 3, a.Out(8)); }
        a.R(1, 4, 5); a.Sw();                                                            // FXAM empty
        a.M(1, 0, data["fden"]); a.M(0, 1, data["f1.5"]); a.M(1, 2, a.Out(4)); a.M(0, 6, data["fden"]); a.M(5, 3, a.Out(8)); a.Sw();
        a.M(5, 0, data["dden"]); a.M(4, 0, data["dden"]); a.M(5, 2, a.Out(8)); a.M(1, 3, a.Out(4)); a.Sw();
        a.M(1, 0, data["finf"]); a.M(0, 4, data["finf"]); a.M(5, 3, a.Out(8)); a.Sw();    // inf - inf
        a.M(1, 0, data["f3"]); a.M(0, 6, data["f0"]); a.M(5, 3, a.Out(8)); a.Sw();        // 3 / 0 (ZE)
        a.M(1, 0, data["f0"]); a.M(0, 6, data["f0"]); a.M(5, 3, a.Out(8)); a.Sw();        // 0 / 0
        a.M(1, 0, data["fmax"]); a.M(0, 1, data["fmax"]); a.M(1, 3, a.Out(4)); a.Sw();    // FLT_MAX^2 -> m32 overflow
        a.M(5, 0, data["dninf"]); a.M(7, 7, a.Out(8)); a.Sw();
        a.Init(); a.Cw(data["cwZE"]); a.M(1, 0, data["f3"]); a.M(0, 6, data["f0"]); a.Sw(); a.Env(); a.M(5, 3, a.Out(8)); a.Sw(); a.Clex();
        a.Init(); a.Cw(data["cwAll"]); a.M(5, 0, data["d1e300"]); a.M(1, 3, a.Out(4)); a.Sw(); a.Env(); a.Clex();
        a.M(5, 0, data["d0.1"]); a.M(1, 3, a.Out(4)); a.Sw(); a.Clex(); a.M(1, 0, data["fsnan"]); a.Sw(); a.Clex(); a.M(5, 3, a.Out(8)); a.Sw();
        // 6. integers, FILD / FISTP m64 round trips, DA / DE integer arithmetic
        a.Init();
        a.M(7, 5, data["q_big"]); a.M(7, 7, a.Out(8)); a.M(7, 5, data["q_min"]); a.M(7, 7, a.Out(8)); a.M(7, 5, data["q_odd"]); a.M(7, 7, a.Out(8)); a.Sw();
        a.M(7, 0, data["h_min"]); a.M(6, 1, data["h_min"]); a.M(2, 0, data["q_big"]); a.M(6, 4, data["h_7"]); a.M(6, 7, data["h_7"]); a.M(2, 2, data["h_7"]);
        a.Sw(); a.R(1, 5, 6); a.M(2, 0, data["i_odd"]); a.M(2, 1, data["i_odd"]); a.M(5, 3, a.Out(8)); a.R(1, 5, 0); a.M(2, 6, data["i_odd"]); a.M(5, 3, a.Out(8)); a.M(2, 3, data["h_7"]); a.Sw(); a.M(6, 2, data["h_min"]); a.Sw(); a.M(5, 3, a.Out(8));
        // 7. register forms, P6 FCMOV / FCOMI, transcendentals, constants
        a.Init();
        for (int c = 0; c < 7; c++) { a.R(1, 5, c); a.M(5, 3, a.Out(8)); }
        a.M(5, 0, data["d0.5"]); a.M(5, 0, data["dthird"]);
        for (int reg = 0; reg < 8; reg++) { a.R(0, reg == 2 || reg == 3 ? 0 : reg, 1); a.R(4, reg, 1); }
        a.Sw(); a.R(1, 1, 1); a.R(6, 0, 1); a.M(5, 2, a.Out(8)); a.Sw();
        a.M(5, 0, data["d0.5"]); a.M(5, 0, data["dm1"]);
        a.R(3, 6, 1); a.Raw(0x9c, 0x8f, 0x06); a.W(a.Out(2));
        for (int cc = 0; cc < 4; cc++) { a.R(2, cc, 1); a.R(3, cc, 1); }
        a.M(5, 2, a.Out(8));
        foreach (int t in new[] { 0, 1, 2, 3, 4, 5, 8, 9, 10, 11, 12, 13, 14, 15 })
        {
            a.Init(); a.M(5, 0, data["d2.5"]); a.M(5, 0, data["d0.5"]); a.R(1, 6 + (t >> 3), t & 7);
            a.Sw(); a.M(5, 3, a.Out(8)); a.M(5, 3, a.Out(8)); a.Sw();
        }
        a.Init(); a.M(5, 0, data["d2.5"]); a.R(1, 6, 6); a.R(1, 6, 7); a.Sw(); a.Env(); a.R(5, 0, 1); a.R(7, 0, 0); a.Sw();
        // 8. FDS / FIP: an SS-based operand (SS = 0500h), a segment override, a 32-bit address
        a.Init();
        a.Raw(0xd9, 0x86); a.W(data["f1.5"] - 0x5000); a.Env();                            // FLD m32 [bp + d16] (SS)
        a.Raw(0x64); a.M(1, 0, data["f3"] - 0x1000); a.Env();                              // FS: FLD (FS = 0100h)
        a.Raw(0x67); a.Raw(0xdd, 0x15); uint p32 = a.Out(8); a.Raw((int)(p32 & 0xff), (int)(p32 >> 8 & 0xff), 0, 0); a.Env();   // FST m64 [disp32]
        a.Raw(0x36); a.M(1, 3, a.Out(4)); a.Env(); a.Sw();                                 // SS: FSTP -> SS:a (0x5000 + a)
        a.Raw(0x8c, 0xd0); a.Raw(0xa3); a.W(a.Out(2));                                     // (mov ax, ss; mov [m], ax)
        // 9. an x87 store into the next instruction: FILD m16 [counter]; FISTP m16 [imm of the mov]; mov ax, imm16; mov [bx + Smc], ax
        a.M(7, 0, counter);
        a.M(7, 3, a.Pc + 4 + 1); a.Raw(0xb8); a.W(0); a.Raw(0x89, 0x87); a.W(Smc);                    // FISTP m16 -> mov ax, imm16
        a.M(7, 0, counter); a.M(3, 3, a.Pc + 4 + 2); a.Raw(0x66, 0xb8); a.W(0); a.W(0);                // FISTP m32 -> mov eax, imm32
        a.Raw(0x89, 0x87); a.W(Smc + 2); a.Raw(0x83, 0xc3, 0x04);                                      // mov [bx + Smc + 2], ax; add bx, 4
        // copy the scratch out: push cx; mov si, Scratch; mov cx, len; rep movsb; pop cx
        a.Raw(0xbe); a.W(Scratch); a.Raw(0xb9); a.W(ScratchLen); a.Raw(0xf3, 0xa4);
        a.Raw(0xff, 0x0e); a.W(counter);                                                  // dec word [counter]
        int rel = (int)top - (int)(a.Pc + 4); a.Raw(0x0f, 0x85); a.W((uint)(ushort)rel);  // jnz top
        a.Raw(0xf4);

        var model = CpuModel.PentiumII;
        var bus = new X86TestCli.TestBus();
        var cpu = new I386(model, 4 * 1024 * 1024, bus);
        cpu.Reset();
        Array.Copy(a.B.ToArray(), 0, cpu.Mem, Code, a.B.Count);
        Array.Copy(dbytes.ToArray(), 0, cpu.Mem, Data, dbytes.Count);
        cpu.Mem[counter] = Passes; cpu.Mem[counter + 1] = 0;
        cpu.Intr = false;
        for (int i = 0; i < 8; i++) cpu.R[i] = 0;
        cpu.R[4] = 0x0800; cpu.Flags = 2;
        cpu.LoadSeg(I386.SEG_CS, 0); cpu.LoadSeg(I386.SEG_DS, 0); cpu.LoadSeg(I386.SEG_ES, OutSeg); cpu.LoadSeg(I386.SEG_SS, 0x500); cpu.LoadSeg(I386.SEG_FS, 0x100); cpu.LoadSeg(I386.SEG_GS, 0);
        cpu.NextIp = Code; cpu.Ip = Code;
        long guard = 0;
        while (!cpu.Halt && guard++ < 200000) cpu.Step(64);
        Console.WriteLine($"x87jitdiff: code {a.B.Count} bytes, halted {cpu.Halt} at {cpu.NextIp:x}, counter {cpu.Mem[counter]}, cycle {cpu.Cycle}");
        int bad = 0;
        byte[] mem = cpu.Mem;
        uint ob = OutSeg * 16;
        for (int p = 1; p < Passes; p++)
            for (uint i = 0; i < ScratchLen; i++)
                if (mem[ob + p * ScratchLen + i] != mem[ob + i]) { if (bad++ < 20) Console.WriteLine($"  pass {p} differs from pass 0 at scratch +{i:x3} ({mem[ob + p * ScratchLen + i]:x2} vs {mem[ob + i]:x2})"); }
        for (int p = 0; p < Passes; p++)
        {
            uint want = (uint)(Passes - p);
            uint got = (uint)(mem[Smc + 4 * p] | mem[Smc + 4 * p + 1] << 8), got2 = (uint)(mem[Smc + 4 * p + 2] | mem[Smc + 4 * p + 3] << 8);
            if (got != want || got2 != want) { if (bad++ < 40) Console.WriteLine($"  SMC pass {p}: mov ax got {got:x} / {got2:x} (want {want:x})"); }
        }
        uint h = 2166136261u; for (uint i = 0; i < 0x40000; i++) { h ^= mem[i]; h *= 16777619u; }
        var ms = new MemoryStream(); using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true)) cpu.SaveState(w);
        string sh = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(ms.ToArray()))[..16];
        Console.WriteLine($"  fast path ran {cpu.FpuFastRan}, handed back {cpu.FpuFastBack}; x87 interpreted {cpu.FpuOps.Take(128).Sum()} compiled {cpu.FpuOps.Skip(128).Sum()}");
        Console.WriteLine($"  memhash {h:x8} statehash {sh} fsw {cpu.FpuStatus:x4} fcw {cpu.FpuControl:x4}");
        if (args.Contains("--dump")) File.WriteAllBytes(args[Array.IndexOf(args, "--dump") + 1], mem.AsSpan(0, 0x40000).ToArray());
        Console.WriteLine(bad == 0 ? "x87jitdiff: every pass matched pass 0" : $"x87jitdiff: {bad} mismatches");
        return bad == 0 && cpu.Halt ? 0 : 1;
    }
}
