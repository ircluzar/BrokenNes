using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NesEmulator.X86;

namespace BrokenNes.Workshop.X86;

/// <summary>
/// <c>--x86cpu [--vec cpuvec.bin] [--only 386DX,P55C]</c>: checks the x86 CPU models (I386.Model.cs) on a bare i386 bus.
/// <list type="bullet">
/// <item>Opcode gating: which 486 / Pentium / MMX / P6 instructions are #UD on each model.</item>
/// <item>CPUID: vendor, signature and feature bits; whether EFLAGS.AC / EFLAGS.ID stick (the classic 386 / 486 / CPUID detection).</item>
/// <item>RDTSC: counts the model's core clock (clock / instruction rate), WRMSR 10h moves it.</item>
/// <item>The x87 + MMX vectors of tools/x86-cpu/cpuvec.asm (expected values worked out by hand): every line must be "ok".</item>
/// <item>A save state of a model with FPU / MMX state reloads and saves the same bytes, and refuses another model.</item>
/// </list>
/// Exit code 0 = everything passed.
/// </summary>
internal static class X86CpuCli
{
    private sealed class Bus : IX86Bus
    {
        public readonly StringBuilder Out = new();
        public int LastVec = -1;
        public byte In8(int port) => 0xff;
        public ushort In16(int port) => 0xffff;
        public uint In32(int port) => 0xffffffff;
        public int LastPost = -1;
        public void Out8(int port, byte v) { if (port == 0xe9) Out.Append((char)v); else if (port == 0x80) LastVec = v; else if (port == 0x190) LastPost = v; }
        public void Out16(int port, ushort v) => Out8(port, (byte)v);
        public void Out32(int port, uint v) => Out8(port, (byte)v);
        public bool MapsIoMem => false;
        public byte MemRead8(uint a) => 0;
        public void MemWrite8(uint a, byte v) { }
        public ushort MemRead16(uint a) => 0;
        public void MemWrite16(uint a, ushort v) { }
        public uint MemRead32(uint a) => 0;
        public void MemWrite32(uint a, uint v) { }
        public int AckIrq() => 8;
    }

    private const int Mem = 2 * 1024 * 1024;
    private static int _fails;

    private static (I386 cpu, Bus bus) Make(CpuModel m)
    {
        var bus = new Bus();
        var cpu = new I386(m, Mem, bus);
        // IVT: vector n -> 0000:0600 + n * 8: MOV AL, n; OUT 80h, AL; HLT
        for (int n = 0; n < 32; n++)
        {
            uint stub = 0x600 + (uint)n * 8;
            cpu.Mem[n * 4] = (byte)stub; cpu.Mem[n * 4 + 1] = (byte)(stub >> 8); cpu.Mem[n * 4 + 2] = 0; cpu.Mem[n * 4 + 3] = 0;
            cpu.Mem[stub] = 0xb0; cpu.Mem[stub + 1] = (byte)n; cpu.Mem[stub + 2] = 0xe6; cpu.Mem[stub + 3] = 0x80; cpu.Mem[stub + 4] = 0xf4;
        }
        cpu.Reset();
        cpu.SetCsIp(0x1000, 0);
        foreach (int s in new[] { I386.SEG_DS, I386.SEG_ES, I386.SEG_SS }) cpu.LoadSeg(s, 0x1000);
        cpu.R[4] = 0xfff0;
        return (cpu, bus);
    }

    private static void Run(I386 cpu, int max)
    {
        for (int i = 0; i < max && !cpu.Halt; i++) cpu.Step(1);
    }

    private static void Check(bool ok, string what)
    {
        if (!ok) { _fails++; Console.WriteLine("  FAIL " + what); }
    }

    /// <summary>The 8086 / 8088 / 286 (x86old lane): what CPU-detection code tests (FLAGS bits 12-15 through PUSHF, the unmasked shift count, SGDT's
    /// top byte, SMSW), the 186 / 286 / 386 opcodes each one has or aliases, and the clock step on a running machine (time continuous, state round trip).</summary>
    private static void OldChecks()
    {
        Console.WriteLine("pre-386 models (8088 / 8086 / 286):");
        // returns AX after running code (then HLT), and the last vector (6 = #UD)
        (uint ax, int vec, I386 cpu) R(CpuModel m, params byte[] code)
        {
            var (cpu, bus) = Make(m);
            Array.Copy(code, 0, cpu.Mem, 0x10000, code.Length);
            cpu.Mem[0x10000 + code.Length] = 0xf4;
            Run(cpu, 40);
            return (cpu.R[0] & 0xffff, bus.LastVec, cpu);
        }
        CpuModel x = CpuModel.I8088, d = CpuModel.I8086, a = CpuModel.I80286, t = CpuModel.I386DX;
        // PUSHF; POP AX: bits 12-15
        byte[] pf = { 0x9c, 0x58 };
        foreach (var (m, want) in new[] { (x, 0xf000u), (d, 0xf000u), (a, 0u), (t, 0u) }) Check((R(m, pf).ax & 0xf000) == want, $"PUSHF bits 12-15 on {m.Id}: {R(m, pf).ax:X4}");
        // MOV AX, F000; PUSH AX; POPF; PUSHF; POP AX: the 286 keeps them 0 in real mode, the 386 keeps what was written (IOPL, NT)
        byte[] pf2 = { 0xb8, 0x00, 0xf0, 0x50, 0x9d, 0x9c, 0x58 };
        Check((R(a, pf2).ax & 0xf000) == 0, $"286 real mode: POPF cannot set bits 12-15 ({R(a, pf2).ax:X4})");
        Check((R(t, pf2).ax & 0x7000) == 0x7000, $"386: POPF sets IOPL / NT ({R(t, pf2).ax:X4})");
        // MOV AX, 1; MOV CL, 33; SHL AX, CL: 8086 = 0 (count not masked), 186+ = 2
        byte[] sh = { 0xb8, 0x01, 0x00, 0xb1, 0x21, 0xd3, 0xe0 };
        Check(R(x, sh).ax == 0, $"8088 SHL AX, 33 = 0 ({R(x, sh).ax:X})"); Check(R(a, sh).ax == 2, $"286 SHL AX, 33 = 2 ({R(a, sh).ax:X})");
        // SGDT [0x100]; MOV AX, [0x104]: the 286 stores FFh in the top byte
        byte[] sg = { 0x0f, 0x01, 0x06, 0x00, 0x01, 0xa1, 0x04, 0x01 };
        Check((R(a, sg).ax >> 8) == 0xff, $"286 SGDT top byte FF ({R(a, sg).ax:X4})"); Check((R(t, sg).ax >> 8) == 0, $"386 SGDT top byte 0 ({R(t, sg).ax:X4})");
        // SMSW AX: 286 FFF0 | MSW
        Check(R(a, 0x0f, 0x01, 0xe0).ax == 0xfff0, $"286 SMSW = FFF0 ({R(a, 0x0f, 0x01, 0xe0).ax:X4})");
        // PUSH SP; POP AX: 8086 pushes the new SP
        Check(R(x, 0x54, 0x58).ax == 0xffee, $"8088 PUSH SP pushes SP-2 ({R(x, 0x54, 0x58).ax:X4})"); Check(R(a, 0x54, 0x58).ax == 0xfff0, $"286 PUSH SP pushes SP ({R(a, 0x54, 0x58).ax:X4})");
        // opcodes: 186 / 286 / 386 forms
        var ops = new (string name, byte[] code, bool on8088, bool on286)[]
        {
            ("PUSHA", new byte[] { 0x60 }, false, true), ("PUSH imm8", new byte[] { 0x6a, 0x01 }, false, true), ("SHL imm", new byte[] { 0xc1, 0xe0, 0x02 }, false, true),
            ("ENTER", new byte[] { 0xc8, 0, 0, 0 }, false, true), ("SMSW", new byte[] { 0x0f, 0x01, 0xe0 }, false, true),
            ("66 prefix", new byte[] { 0x66, 0x40 }, false, false), ("FS:", new byte[] { 0x64, 0x90 }, false, false), ("MOVZX", new byte[] { 0x0f, 0xb6, 0xc0 }, false, false),
            ("JNZ near", new byte[] { 0x0f, 0x85, 0, 0 }, false, false), ("MOV EAX,CR0", new byte[] { 0x0f, 0x20, 0xc0 }, false, false), ("MOV AX,FS", new byte[] { 0x8c, 0xe0 }, true, false),
        };
        foreach (var (name, code, o88, o286) in ops)
        {
            var r88 = R(x, code); var r286 = R(a, code);
            Check(r88.vec != 6, $"{name} on 8088: no #UD on an 8086 (vector {r88.vec})");
            Check((r286.vec == 6) == !o286, $"{name} on 286: {(r286.vec == 6 ? "#UD" : "ran")}");
            Console.WriteLine($"  {name,-12} 8088 {(r88.vec == 6 ? "#UD" : "no #UD")}, 286 {(r286.vec == 6 ? "#UD" : "ok")}");
        }
        // 8088 aliases: 0x6A 0x01 is JPE/JPO-class (0x7A) on an 8086: PUSH imm8 must not push
        Check(R(x, 0x6a, 0x01).cpu.R[4] == 0xfff0, "8088: 6A is a Jcc alias, not PUSH imm8");
        // the clock step on a running machine: the PIT carries on without a jump, the instruction rate follows, a state keeps the clock
        var pm = new PcMachine(PcConfig.DosOld, CpuModel.I80286, PcVideo.Vga);
        for (int i = 0; i < 3; i++) pm.RunFrame();
        long pit0 = pm.PitNow, ips0 = pm.InstructionsPerSecond;
        Check(pm.SetCpuClock(8_000_000), "286: clock to 8 MHz");
        Check(pm.PitNow == pit0, $"clock step: PIT time continuous ({pit0} -> {pm.PitNow})");
        Check(pm.InstructionsPerSecond == CpuModel.I80286.WithClockHz(8_000_000).Ips && pm.InstructionsPerSecond < ips0, $"clock step: IPS {ips0} -> {pm.InstructionsPerSecond}");
        pm.RunFrame();
        var st = pm.SaveState();
        var pm2 = new PcMachine(PcConfig.DosOld, CpuModel.I80286, PcVideo.Vga);
        pm2.LoadState(st);
        Check(pm2.Cpu.Model.ClockHz == 8_000_000 && pm2.InstructionsPerSecond == pm.InstructionsPerSecond, $"state keeps the 286's clock ({pm2.Cpu.Model.ClockHz})");
        Check(pm2.PitNow == pm.PitNow, $"state keeps guest time ({pm.PitNow} / {pm2.PitNow})");   // (byte identity of a reloaded PC state is not checked: a plain dos-386 machine differs too, at the same offset)
        Check(!new PcMachine(PcConfig.Dos386, CpuModel.I386DX, PcVideo.Vga).SetCpuClock(40_000_000), "386DX: no clock steps (fixed clock)");
        Console.WriteLine($"  clock step 12 -> 8 MHz: PIT {pit0} -> {pm.PitNow}, IPS {ips0} -> {pm.InstructionsPerSecond}; state at {pm2.Cpu.Model.Name}");
    }

    /// <summary>NEC V20 / V30 and the 386SX (x86more lane): the NEC quirks detection programs test (AAD / AAM immediate ignored, D6 = XLAT, MUL keeps ZF),
    /// the 186 opcodes on an XT-bus chip, the NEC 0F group, and the 386SX's 24-bit address wrap, dword bus cost and clock steps.</summary>
    /// <summary>The prefetch queue (x86queue lane, I386.Queue.cs): a backwards REP STOSB overwrites the 8 INC DX after it with NOPs; the
    /// bytes already in the queue still run, so DX = the queue length (8088 / V20 4, 8086 / V30 / 286 6, 386+ 0: no queue model there).
    /// A JMP $+2 after the REP empties the queue (DX = 0).</summary>
    private static void QueueChecks()
    {
        Console.WriteLine("prefetch queue:");
        uint Dx(CpuModel m, bool flush)
        {
            var (cpu, _) = Make(m);
            int t = flush ? 0x0f : 0x0d;   // first INC DX
            var code = new System.Collections.Generic.List<byte> { 0xfd, 0xb9, 0x08, 0x00, 0xbf, (byte)(t + 7), 0x00, 0xb0, 0x90, 0x31, 0xd2, 0xf3, 0xaa };
            if (flush) code.AddRange(new byte[] { 0xeb, 0x00 });
            for (int i = 0; i < 8; i++) code.Add(0x42);
            code.Add(0xf4);
            code.CopyTo(cpu.Mem, 0x10000);
            Run(cpu, 100);
            return cpu.R[2] & 0xffff;
        }
        foreach (var (m, want) in new[] { (CpuModel.I8088, 4u), (CpuModel.I8086, 6u), (CpuModel.NecV20, 4u), (CpuModel.NecV30, 6u), (CpuModel.I80286, 6u), (CpuModel.I386DX, 0u), (CpuModel.I386SX, 0u) })
        {
            uint got = Dx(m, false), fl = Dx(m, true);
            Check(got == want, $"{m.Id} queue length {got} (want {want})");
            Check(fl == 0, $"{m.Id} JMP $+2 flushes the queue (DX {fl})");
            Console.WriteLine($"  {m.Id}: queue {got} bytes, after JMP $+2 {fl}");
        }
    }

    private static void NecSxChecks()
    {
        Console.WriteLine("NEC V20 / V30 and 386SX:");
        (uint ax, int vec, I386 cpu) R(CpuModel m, params byte[] code)
        {
            var (cpu, bus) = Make(m);
            Array.Copy(code, 0, cpu.Mem, 0x10000, code.Length);
            cpu.Mem[0x10000 + code.Length] = 0xf4;
            Run(cpu, 200);
            return (cpu.R[0] & 0xffff, bus.LastVec, cpu);
        }
        CpuModel x = CpuModel.I8088, v = CpuModel.NecV20, w = CpuModel.NecV30;
        // MOV AX, 0101; AAD 10h: Intel 11h, NEC 0Bh (base 10)
        byte[] aad = { 0xb8, 0x01, 0x01, 0xd5, 0x10 };
        Check(R(x, aad).ax == 0x11 && R(v, aad).ax == 0x0b && R(w, aad).ax == 0x0b, $"AAD 10h: 8088 {R(x, aad).ax:X4}, V20 {R(v, aad).ax:X4}");
        // MOV AX, 0023h; AAM 10h: Intel 0203h, NEC 0305h
        byte[] aam = { 0xb8, 0x23, 0x00, 0xd4, 0x10 };
        Check(R(x, aam).ax == 0x0203 && R(v, aam).ax == 0x0305, $"AAM 10h: 8088 {R(x, aam).ax:X4}, V20 {R(v, aam).ax:X4}");
        // MOV AX, 0; MOV BX, 0400h; STC; D6: Intel SALC = FFh, NEC = XLAT ([BX + 0] = 5Ah)
        byte[] salc = { 0xb8, 0x00, 0x00, 0xbb, 0x00, 0x04, 0xf9, 0xd6 };
        uint SalcOn(CpuModel m) { var (cpu, _) = Make(m); cpu.Mem[0x10400] = 0x5a; Array.Copy(salc, 0, cpu.Mem, 0x10000, salc.Length); cpu.Mem[0x10000 + salc.Length] = 0xf4; Run(cpu, 50); return cpu.R[0] & 0xff; }
        Check(SalcOn(x) == 0xff && SalcOn(v) == 0x5a, $"D6: 8088 SALC {SalcOn(x):X2}, V20 XLAT {SalcOn(v):X2}");
        // XOR AX, AX (ZF = 1); MOV AL, 2; MOV BL, 3; MUL BL; PUSHF; POP AX: NEC keeps ZF
        byte[] mz = { 0x31, 0xc0, 0xb0, 0x02, 0xb3, 0x03, 0xf6, 0xe3, 0x9c, 0x58 };
        Check((R(v, mz).ax & 0x40) != 0 && (R(x, mz).ax & 0x40) == 0, $"MUL keeps ZF on NEC (flags V20 {R(v, mz).ax:X4}, 8088 {R(x, mz).ax:X4})");
        Check((R(v, 0x9c, 0x58).ax & 0xf000) == 0xf000, "V20 PUSHF bits 12-15 = 1");
        Check(R(v, 0x54, 0x58).ax == 0xffee, $"V20 PUSH SP pushes SP-2 ({R(v, 0x54, 0x58).ax:X4})");
        // 186 opcodes run (8088: aliases): PUSH imm8 pushes, PUSHA pushes 8 words, SHL imm, ENTER
        Check(R(v, 0x6a, 0x01).cpu.R[4] == 0xffee && R(x, 0x6a, 0x01).cpu.R[4] == 0xfff0, "V20 PUSH imm8 (8088: a Jcc alias)");
        Check(R(w, 0x60).cpu.R[4] == 0xffe0, $"V30 PUSHA ({R(w, 0x60).cpu.R[4]:X4})");
        Check(R(v, 0xb8, 0x01, 0x00, 0xc1, 0xe0, 0x03).ax == 8, "V20 SHL AX, 3 (C1)");
        Check(R(v, 0xb8, 0x01, 0x00, 0xb1, 0x21, 0xd3, 0xe0).ax == 0, "V20 SHL AX, 33 = 0 (count not masked, as the 8086)");
        foreach (var code in new[] { new byte[] { 0x66, 0x90 }, new byte[] { 0x64, 0x90 }, new byte[] { 0x63, 0xc0 }, new byte[] { 0x0f, 0x05 } })
            Check(R(v, code).vec != 6, $"V20 no #UD on {code[0]:X2} {code[1]:X2}");
        // NEC 0F: SET1 AX, CL (CL = 5); CLR1 AX, 5 (imm); NOT1 / TEST1
        Check(R(v, 0x31, 0xc0, 0xb1, 0x05, 0x0f, 0x15, 0xc0).ax == 0x20, "SET1 AX, CL");
        Check(R(v, 0xb8, 0xff, 0xff, 0x0f, 0x1b, 0xc0, 0x05).ax == 0xffdf, "CLR1 AX, 5");
        Check(R(v, 0xb0, 0x01, 0x0f, 0x1e, 0xc0, 0x07).ax == 0x81, "NOT1 AL, 7");
        Check((R(v, 0xb8, 0x00, 0x00, 0x0f, 0x19, 0xc0, 0x03, 0x9c, 0x58).ax & 0x40) != 0, "TEST1 AX, 3 (clear bit: ZF)");
        // MOV BL, 12h; MOV AL, 34h; ROL4 BL: BL = 24h, AL = 31h; ROR4 BL (from 12h / 34h): BL = 41h, AL = 32h
        { var r = R(v, 0xb3, 0x12, 0xb0, 0x34, 0x0f, 0x28, 0xc3); Check((r.ax & 0xff) == 0x31 && (r.cpu.R[3] & 0xff) == 0x24, $"ROL4 BL: AL {r.ax & 0xff:X2} BL {r.cpu.R[3] & 0xff:X2}"); }
        { var r = R(v, 0xb3, 0x12, 0xb0, 0x34, 0x0f, 0x2a, 0xc3); Check((r.ax & 0xff) == 0x32 && (r.cpu.R[3] & 0xff) == 0x41, $"ROR4 BL: AL {r.ax & 0xff:X2} BL {r.cpu.R[3] & 0xff:X2}"); }
        // ADD4S: [0300] = 99 01 (BCD 199), [0400] = 01 00 (1); SI = 300, DI = 400, CL = 4: [0400] = 00 02 (200); SUB4S back: 01 00 ... (200 - 199)
        uint Bcd(byte op)
        {
            var (cpu, _) = Make(v);
            cpu.Mem[0x10300] = 0x99; cpu.Mem[0x10301] = 0x01; cpu.Mem[0x10400] = 0x01; cpu.Mem[0x10401] = 0x00;
            byte[] c = { 0xbe, 0x00, 0x03, 0xbf, 0x00, 0x04, 0xb1, 0x04, 0x0f, op, 0xa1, 0x00, 0x04 };
            Array.Copy(c, 0, cpu.Mem, 0x10000, c.Length); cpu.Mem[0x10000 + c.Length] = 0xf4; Run(cpu, 50);
            return cpu.R[0] & 0xffff;
        }
        Check(Bcd(0x20) == 0x0200, $"ADD4S 199 + 1 = {Bcd(0x20):X4}"); Check(Bcd(0x22) == 0x9802, $"SUB4S 1 - 199 = {Bcd(0x22):X4} (borrow)"); Check(Bcd(0x26) == 0x0001, "CMP4S leaves memory alone");
        // INS / EXT: DI = 500, CL = 4 (offset), DL = 7 (8 bits): INS CL, DL with AX = 00A5h -> [0500] = 0A50h, CL = 12; EXT back
        {
            var (cpu, _) = Make(v);
            byte[] c = { 0xb8, 0xa5, 0x00, 0xbf, 0x00, 0x05, 0xb1, 0x04, 0xb2, 0x07, 0x0f, 0x31, 0xd1, 0xbe, 0x00, 0x05, 0xb1, 0x04, 0x31, 0xc0, 0x0f, 0x33, 0xd1 };
            Array.Copy(c, 0, cpu.Mem, 0x10000, c.Length); cpu.Mem[0x10000 + c.Length] = 0xf4; Run(cpu, 50);
            uint mem = (uint)(cpu.Mem[0x10500] | cpu.Mem[0x10501] << 8);
            Check(mem == 0x0a50 && (cpu.R[0] & 0xffff) == 0xa5 && (cpu.R[1] & 0xff) == 12, $"INS / EXT bit field: [500] {mem:X4}, AX {cpu.R[0] & 0xffff:X4}, CL {cpu.R[1] & 0xff}");
        }
        // NEC timing: CVTBD (AAM) is far cheaper than Intel's 83 clocks; MUL too
        long Cyc(CpuModel m, params byte[] code) { var r = R(m, code); return r.cpu.Cycle; }
        Console.WriteLine($"  AAM x 1 cycles: 8088 {Cyc(x, 0xd4, 0x0a)}, V20 {Cyc(v, 0xd4, 0x0a)}; V20 / V30 IPS at 4.77 / 8 MHz: {v.Ips:N0} / {w.Ips:N0}");
        Check(Cyc(v, 0xd4, 0x0a) < Cyc(x, 0xd4, 0x0a), "V20 AAM cheaper than 8088");
        // V20 clock step + state
        var pm = new PcMachine(PcConfig.DosOld, CpuModel.NecV20, PcVideo.Vga);
        pm.RunFrame();
        Check(pm.SetCpuClock(8_000_000), "V20: clock to 8 MHz");
        pm.RunFrame();
        var pm2 = new PcMachine(PcConfig.DosOld, CpuModel.NecV20, PcVideo.Vga); pm2.LoadState(pm.SaveState());
        Check(pm2.Cpu.Model.Id == "V20" && pm2.Cpu.Model.ClockHz == 8_000_000, $"V20 state keeps model and clock ({pm2.Cpu.Model.Name})");
        bool refused = false;
        try { new PcMachine(PcConfig.DosOld, CpuModel.I8088, PcVideo.Vga).LoadState(pm.SaveState()); } catch (InvalidDataException) { refused = true; }
        Check(refused, "a V20 state does not load into an 8088 machine");

        // 386SX: the 24-bit address bus (a linear address at 16 MB + n reaches n), 16 MB cap, dword cost, clock steps
        CpuModel sx = CpuModel.I386SX, dx = CpuModel.I386DX;
        {
            var (cpu, _) = Make(sx);
            cpu.Mem[0x123] = 0x77;
            cpu.SegBase[I386.SEG_DS] = 0x1000000;
            Check(cpu.CpuLoad(8, I386.SEG_DS, 0x123, out uint b) && b == 0x77, $"386SX: 1000123h wraps to 123h ({b:X2})");
        }
        bool capped = false;
        try { new PcMachine(PcConfig.Dos386 with { MemoryMB = 32 }, sx, PcVideo.Vga); } catch (ArgumentException) { capped = true; }
        Check(capped, "386SX: 32 MB refused (24 address lines)");
        // 1000 x MOV EAX, [BX] vs MOV AX, [BX]: the dword form costs more on the SX only
        long Loop(CpuModel m, bool dword)
        {
            var (cpu, _) = Make(m);
            var c = new System.Collections.Generic.List<byte> { 0xb9, 0xe8, 0x03 };   // MOV CX, 1000
            int top = c.Count; if (dword) c.Add(0x66); c.AddRange(new byte[] { 0x8b, 0x07 }); c.AddRange(new byte[] { 0xe2, (byte)(top - c.Count - 2) });
            Array.Copy(c.ToArray(), 0, cpu.Mem, 0x10000, c.Count); cpu.Mem[0x10000 + c.Count] = 0xf4;
            Run(cpu, 5000); return cpu.Cycle;
        }
        long sxw = Loop(sx, false), sxd = Loop(sx, true), dxw = Loop(dx, false), dxd = Loop(dx, true);
        Console.WriteLine($"  1000 loads: 386SX word {sxw} / dword {sxd}, 386DX word {dxw} / dword {dxd} (instruction units)");
        Check(sxd - sxw > 300 && dxd - dxw < 1100 && sxd - sxw > dxd - dxw, "386SX: dword loads cost an extra bus cycle (DX: no)");
        var ps = new PcMachine(PcConfig.Dos386, sx, PcVideo.Vga);
        ps.RunFrame();
        Check(ps.SetCpuClock(16_000_000) && ps.InstructionsPerSecond == sx.WithClockHz(16_000_000).Ips, "386SX: clock to 16 MHz");
        ps.RunFrame();
        var ps2 = new PcMachine(PcConfig.Dos386, sx, PcVideo.Vga); ps2.LoadState(ps.SaveState());
        Check(ps2.Cpu.Model.Id == "386SX" && ps2.Cpu.Model.ClockHz == 16_000_000, $"386SX state keeps model and clock ({ps2.Cpu.Model.Name})");
        refused = false;
        try { new PcMachine(PcConfig.Dos386, dx, PcVideo.Vga).LoadState(ps.SaveState()); } catch (InvalidDataException) { refused = true; }
        Check(refused, "a 386SX state does not load into a 386DX machine");
        foreach (var (s, id) in new[] { ("V20", "V20"), ("v30@10", "V30"), ("386SX@16", "386SX"), ("NECV20@8", "V20") })
            Check(CpuModel.Parse(s)?.Id == id, $"Parse {s} = {CpuModel.Parse(s)?.Name}");
        foreach (var k in new[] { "dos-xt-v20", "dos-xt-v30", "dos-386sx" }) Check(PcMachinePreset.Known(k), $"preset {k}");
    }

    public static int Run(string[] args)
    {
        string? vec = Arg(args, "--vec");
        var models = CpuModel.Ids.Select(id => CpuModel.Parse(id)!).ToList();
        string? only = Arg(args, "--only");
        if (only != null) models = models.Where(m => only.Split(',').Contains(m.Id, StringComparer.OrdinalIgnoreCase)).ToList();
        _fails = 0;
        string? dos = Arg(args, "--dos");
        if (dos != null)
        {   // a DOS program on the FreeDOS disk, once per model: its port E9h output (CPUDET.COM prints its findings there)
            var prog = File.ReadAllBytes(dos);
            int frames = int.Parse(Arg(args, "--frames") ?? "3000");
            if (Arg(args, "--machine") is string mach)
            {   // --machine dos-xt / dos-at: the app's own disk for that board (PcSession builds it; pre-386 boards get the 8086 kernel), its CPU
                var ses = new PcSession(prog, Path.GetFileName(dos), machine: mach);
                int f = 0;
                for (; f < frames && !ses.Machine.DebugPort.ToString().Contains("END"); f++) ses.RunFrame();
                Console.WriteLine($"== {ses.MachineKey} {ses.CpuModelNow?.Id}: {f} frames{(ses.Machine.Stopped != null ? ", STOPPED " + ses.Machine.Stopped : "")}");
                foreach (var l in ses.Machine.DebugPort.ToString().Split(new[] { (char)13, (char)10 }, StringSplitOptions.RemoveEmptyEntries)) Console.WriteLine("   " + l);
                return ses.Machine.DebugPort.ToString().Contains("END") ? 0 : 1;
            }
            foreach (var m in models)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var ses = new PcSession(prog, Path.GetFileName(dos), model: m);
                int f = 0;
                for (; f < frames && !ses.Machine.DebugPort.ToString().Contains("END"); f++) ses.RunFrame();
                Console.WriteLine($"== {m.Id} ({m.Name}): {f} frames, {sw.Elapsed.TotalSeconds:F1}s{(ses.Machine.Stopped != null ? ", STOPPED " + ses.Machine.Stopped : "")}");
                if (Environment.GetEnvironmentVariable("X86CPU_DBG") == "1") { var c = ses.Machine.Cpu; Console.WriteLine($"   cpu {c.SegSel[1]:x4}:{c.Ip:x8} halt {c.Halt} cycle {c.Cycle} tick {BitConverter.ToUInt32(c.Mem, 0x46c)} eflags {c.PeekFlags():x8}"); }
                foreach (var l in ses.Machine.DebugPort.ToString().Split(new[] { (char)13, (char)10 }, StringSplitOptions.RemoveEmptyEntries)) Console.WriteLine("   " + l);
            }
            return 0;
        }
        string? t386 = Arg(args, "--t386");
        if (t386 != null)
        {   // test386.asm as the BIOS of each model: the last POST code at its HLT (FFh = all passed)
            var img = File.ReadAllBytes(t386);
            foreach (var m in models)
            {
                var bus = new Bus();
                var cpu = new I386(m, 4 * 1024 * 1024, bus);
                Array.Copy(img, 0, cpu.Mem, 0x100000 - img.Length, img.Length);
                cpu.Reset();
                string? stop = null;
                long n = 0;
                try { while (!cpu.Halt && n < 400_000_000) { cpu.Step(10000); n += 10000; } } catch (I386AbortException e) { stop = e.Message; }
                Console.WriteLine($"test386 {m.Id,-10} POST {bus.LastPost:X2} after {cpu.Cycle:N0} instructions{(stop != null ? " (" + stop + ")" : "")}");
            }
            return 0;
        }

        // ---- gating ----
        // (name, code, which models run it: a predicate on the model)
        var ops = new List<(string name, byte[] code, Func<CpuModel, bool> exists)>
        {
            ("CPUID", new byte[] { 0x0f, 0xa2 }, m => m.Legacy || m.Cpuid),
            ("BSWAP", new byte[] { 0x66, 0x0f, 0xc8 }, m => m.Legacy || m.Ops486),
            ("CMPXCHG", new byte[] { 0x0f, 0xb0, 0xc1 }, m => m.Legacy || m.Ops486),
            ("XADD", new byte[] { 0x0f, 0xc1, 0xc1 }, m => m.Legacy || m.Ops486),
            ("INVLPG", new byte[] { 0x0f, 0x01, 0x3e, 0x00, 0x00 }, m => m.Legacy || m.Ops486),
            ("WBINVD", new byte[] { 0x0f, 0x09 }, m => m.Legacy || m.Ops486),
            ("RDTSC", new byte[] { 0x0f, 0x31 }, m => m.Legacy || m.Ops586),
            ("CMPXCHG8B", new byte[] { 0x0f, 0xc7, 0x0e, 0x00, 0x01 }, m => m.Legacy || m.Ops586),
            ("RDMSR", new byte[] { 0x66, 0xb9, 0x10, 0, 0, 0, 0x0f, 0x32 }, m => m.Ops586),
            ("MOV EAX,CR4", new byte[] { 0x0f, 0x20, 0xe0 }, m => m.Legacy || m.Ops586),
            ("MOVQ mm", new byte[] { 0x0f, 0x6f, 0xc1 }, m => m.Mmx),
            ("EMMS", new byte[] { 0x0f, 0x77 }, m => m.Mmx),
            ("PADDB mm", new byte[] { 0x0f, 0xfc, 0xc1 }, m => m.Mmx),
            ("PSHUFW", new byte[] { 0x0f, 0x70, 0xc1, 0x00 }, m => m.Sse),   // the P3's MMX extensions (MMX rules, no OSFXSR)
            ("ADDPS", new byte[] { 0x0f, 0x58, 0xc1 }, m => false),           // SSE with CR4.OSFXSR clear: #UD on every chip
            ("CMOVZ", new byte[] { 0x0f, 0x44, 0xc1 }, m => m.Ops686),
            ("RDPMC", new byte[] { 0x0f, 0x33 }, m => m.Ops686),
            ("NOP 0F1F", new byte[] { 0x0f, 0x1f, 0xc0 }, m => m.Ops686),
            ("UD2", new byte[] { 0x0f, 0x0b }, m => false),
        };
        Console.WriteLine("opcode gating (#UD = not on this chip):");
        Console.WriteLine("  " + "".PadRight(12) + string.Join("", models.Select(m => m.Id.PadRight(11))));
        foreach (var (name, code, exists) in ops)
        {
            var row = new StringBuilder("  " + name.PadRight(12));
            foreach (var m in models)
            {
                var (cpu, bus) = Make(m);
                int steps = code[0] == 0x66 && code[1] == 0xb9 ? 2 : 1;
                Array.Copy(code, 0, cpu.Mem, 0x10000, code.Length);
                cpu.Mem[0x10000 + code.Length] = 0xf4;
                Run(cpu, steps + 4);
                bool ud = bus.LastVec == 6;
                row.Append((ud ? "#UD" : "ok").PadRight(11));
                Check(ud == !exists(m), $"{name} on {m.Id}: {(ud ? "#UD" : "ran")} (vector {bus.LastVec})");
            }
            Console.WriteLine(row);
        }

        // ---- CPUID / EFLAGS detection ----
        Console.WriteLine("CPUID / EFLAGS:");
        foreach (var m in models)
        {
            var (cpu, bus) = Make(m);
            // PUSHFD; POP EAX; MOV ECX,EAX; XOR EAX,240000h; PUSH EAX; POPFD; PUSHFD; POP EAX; XOR EAX,ECX; HLT
            byte[] code = { 0x66, 0x9c, 0x66, 0x58, 0x66, 0x89, 0xc1, 0x66, 0x35, 0x00, 0x00, 0x24, 0x00, 0x66, 0x50, 0x66, 0x9d, 0x66, 0x9c, 0x66, 0x58, 0x66, 0x31, 0xc8, 0xf4 };
            Array.Copy(code, 0, cpu.Mem, 0x10000, code.Length);
            Run(cpu, 50);
            bool ac = (cpu.R[0] & 0x40000) != 0, id = (cpu.R[0] & 0x200000) != 0;
            string cpuid = "-";
            if (m.Legacy || m.Cpuid)
            {
                var (c2, _) = Make(m);
                // CPUID(0) -> save EBX EDX ECX at 0:9000; CPUID(1) -> EAX EDX at 0:900C
                byte[] q = { 0x66, 0x31, 0xc0, 0x0f, 0xa2, 0x66, 0x89, 0x1e, 0x00, 0x90, 0x66, 0x89, 0x16, 0x04, 0x90, 0x66, 0x89, 0x0e, 0x08, 0x90,
                             0x66, 0xb8, 1, 0, 0, 0, 0x0f, 0xa2, 0x66, 0xa3, 0x0c, 0x90, 0x66, 0x89, 0x16, 0x10, 0x90, 0xf4 };
                Array.Copy(q, 0, c2.Mem, 0x10000, q.Length);
                Run(c2, 50);
                string vendor = Encoding.ASCII.GetString(c2.Mem, 0x19000, 12);
                uint sig = BitConverter.ToUInt32(c2.Mem, 0x1900c), edx = BitConverter.ToUInt32(c2.Mem, 0x19010);
                cpuid = $"\"{vendor}\" sig {sig:x4} edx {edx:x8}";
                if (!m.Legacy) { Check(vendor == "GenuineIntel", $"{m.Id} vendor {vendor}"); Check(sig == m.Signature && edx == m.FeatureEdx, $"{m.Id} cpuid 1"); }
            }
            Console.WriteLine($"  {m.Id,-10} AC {(ac ? "sticks" : "fixed")}  ID {(id ? "sticks" : "fixed")}  CPUID {cpuid}  {m.Ips / 1_000_000.0:F1} M instr/s at {m.ClockHz / 1_000_000} MHz");
            if (!m.Legacy) { Check(ac == m.Ops486, $"{m.Id} AC"); Check(id == m.Cpuid, $"{m.Id} ID"); }
        }

        // ---- RDTSC ----
        {
            var m = CpuModel.PentiumMmx;
            var (cpu, _) = Make(m);
            // 1000 x NOP then RDTSC; HLT
            for (int i = 0; i < 1000; i++) cpu.Mem[0x10000 + i] = 0x90;
            cpu.Mem[0x10000 + 1000] = 0x0f; cpu.Mem[0x10000 + 1001] = 0x31; cpu.Mem[0x10000 + 1002] = 0xf4;
            Run(cpu, 1010);
            ulong tsc = ((ulong)cpu.R[2] << 32) | cpu.R[0];
            long expect = (long)(1000 * (double)m.ClockHz / m.Ips);
            Console.WriteLine($"RDTSC after 1000 instructions on P55C: {tsc} (clock / IPS = {(double)m.ClockHz / m.Ips:F3} per instruction)");
            Check(Math.Abs((long)tsc - expect) <= 2, $"rdtsc {tsc} vs {expect}");
            // WRMSR 10h := 5000000000, then RDTSC: just above it
            var (c2, _) = Make(m);
            byte[] q = { 0x66, 0xb9, 0x10, 0, 0, 0, 0x66, 0xb8, 0x00, 0xf2, 0x05, 0x2a, 0x66, 0xba, 1, 0, 0, 0, 0x0f, 0x30, 0x0f, 0x31, 0xf4 };
            Array.Copy(q, 0, c2.Mem, 0x10000, q.Length);
            Run(c2, 20);
            ulong t2 = ((ulong)c2.R[2] << 32) | c2.R[0];
            Console.WriteLine($"RDTSC after WRMSR 10h := 5000000000: {t2}");
            Check(t2 >= 5_000_000_000UL && t2 < 5_000_000_100UL, "wrmsr tsc");
        }

        // ---- the x87 / MMX vectors ----
        if (vec != null)
        {
            var bin = File.ReadAllBytes(vec);
            foreach (var m in models)
            {
                var (cpu, bus) = Make(m);
                Array.Copy(bin, 0, cpu.Mem, 0x10000, bin.Length);
                Run(cpu, 2_000_000);
                var lines = bus.Out.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
                int ok = lines.Count(l => l.StartsWith("ok ")), bad = lines.Count(l => l.StartsWith("FAIL"));
                bool fpu = lines.Contains("fpu present"), mmx = lines.Contains("mmx present"), done = lines.Contains("DONE");
                Console.WriteLine($"cpuvec {m.Id,-10} {(fpu ? "fpu" : "no fpu")}, {(mmx ? "mmx" : "no mmx")}: {ok} ok, {bad} FAIL{(done ? "" : $", NOT DONE (vector {bus.LastVec})")}");
                foreach (var l in lines.Where(l => l.StartsWith("FAIL"))) Console.WriteLine("    " + l);
                Check(done && bad == 0, $"cpuvec on {m.Id}");
                if (!m.Legacy) { Check(fpu == m.Fpu, $"{m.Id} fpu detect"); Check(mmx == m.Mmx, $"{m.Id} mmx detect"); }
            }
        }

        // ---- save state round trip ----
        {
            var m = CpuModel.PentiumMmx;
            var (cpu, bus) = Make(m);
            // FLDPI; MOVQ is not needed: FLD1; and an MMX write would reset TOP. FLDPI FLD1 HLT
            byte[] q = { 0xd9, 0xeb, 0xd9, 0xe8, 0xf4 };
            Array.Copy(q, 0, cpu.Mem, 0x10000, q.Length);
            Run(cpu, 10);
            byte[] a = Save(cpu);
            var (c2, _) = Make(m);
            using (var r = new BinaryReader(new MemoryStream(a))) c2.LoadState(r);
            byte[] b = Save(c2);
            Check(a.AsSpan().SequenceEqual(b), "P55C state round trip");
            var (c3, _) = Make(CpuModel.I486DX2);
            bool refused = false;
            try { using var r = new BinaryReader(new MemoryStream(a)); c3.LoadState(r); } catch (InvalidDataException) { refused = true; }
            Check(refused, "a P55C state must not load into a 486DX2");
            Console.WriteLine($"save state: P55C round trip {(a.AsSpan().SequenceEqual(b) ? "identical" : "DIFFERENT")}, into a 486DX2 {(refused ? "refused" : "ACCEPTED")}");
        }

        if (only == null) OldChecks();
        if (only == null) NecSxChecks();
        if (only == null) QueueChecks();

        Console.WriteLine(_fails == 0 ? "x86cpu: all passed" : $"x86cpu: {_fails} FAILED");
        return _fails == 0 ? 0 : 1;
    }

    private static byte[] Save(I386 cpu)
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.UTF8, true)) cpu.SaveState(w);
        return ms.ToArray();
    }

    private static string? Arg(string[] a, string n) { int i = Array.FindIndex(a, x => x.Equals(n, StringComparison.OrdinalIgnoreCase)); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }
}
