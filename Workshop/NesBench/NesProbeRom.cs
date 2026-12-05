using System;
using System.Collections.Generic;

namespace BrokenNes.Workshop.NesBench;

/// <summary>
/// Probe ROMs written for the NES-LAZY twin and built here, in memory, by a two-pass assembler that knows only the opcodes they use (the same
/// idea as Windows/Resources/test-rom/build_test_rom.py). No ROM file is in git and none is read: a preset names one as <c>builtin:KEY</c>,
/// and its sha256 in presets.json pins the bytes. <c>--nestwin --write-probe KEY FILE</c> writes one out (for another emulator).
/// <para><b>frameirq</b> (ticket t004's horizon): the one thing none of the 19 game ROMs does, the CPU taking the APU's frame IRQ with the
/// I flag clear, at a moment that depends on the IRQ line alone. NROM, no picture (rendering stays off), no NMI. The frame counter runs in
/// 4-step mode with its IRQ on. Three modes, 16 IRQs each, in turn:
/// 0: a free loop of instructions of 2 to 7 cycles (71 cycles a turn, so successive IRQs land on different instruction phases); the handler
///    acknowledges by reading $4015;
/// 1: the main loop masks IRQs (SEI) for a stretch of 0 to 1,275 cycles and opens again (CLI): the IRQ is taken as it comes or held behind
///    the mask, and the CLI's one-instruction delay is in play;
/// 2: as 0, but the handler acknowledges with $4017 = $40 and restarts the sequence ($4017 = $00) a varying number of cycles later, so the
///    next IRQ's distance from the last APU register access changes every time.
/// What the twin sees: each IRQ entry is an I record (CPU cycle, pushed PC), so a line that rises late moves the entry to another cycle or
/// another instruction; every $4015 read and $4017 write is an R / W record with its cycle.</para>
/// </summary>
internal static class NesProbeRom
{
    public static readonly string[] Keys = { "frameirq" };

    public static byte[] Build(string key) => key.ToLowerInvariant() switch
    {
        "frameirq" => FrameIrq(),
        _ => throw new FormatException($"no built-in probe ROM '{key}' (have: {string.Join(", ", Keys)})"),
    };

    private static byte[] FrameIrq()
    {
        const int Count = 0x10, Mode = 0x11, V = 0x20, Sum = 0x21;   // zero page: IRQs taken, the mode, the main loop's counter and sum
        var a = new Asm(0xC000);
        a.L("reset"); a.Imp(0x78); a.Imp(0xD8);                       // SEI, CLD
        a.Imm(0xA2, 0xFF); a.Imp(0x9A);                               // LDX #$FF, TXS
        a.Imm(0xA9, 0x40); a.Abs(0x8D, 0x4017);                       // frame IRQ off while the machine is set up
        a.Imm(0xA9, 0x00); a.Abs(0x8D, 0x2000); a.Abs(0x8D, 0x2001); a.Abs(0x8D, 0x4010); a.Abs(0x8D, 0x4015);
        a.Abs(0x2C, 0x2002);                                          // BIT $2002
        a.L("vwait1"); a.Abs(0x2C, 0x2002); a.Rel(0x10, "vwait1");    // BPL: two vblanks, the usual start
        a.L("vwait2"); a.Abs(0x2C, 0x2002); a.Rel(0x10, "vwait2");
        a.Imm(0xA9, 0x00); a.Imp(0xAA);                               // LDA #0, TAX
        a.L("clear"); a.Zpx(0x95, 0x00); a.Imp(0xE8); a.Rel(0xD0, "clear");   // STA $00,X / INX / BNE
        a.Abs(0xAD, 0x4015);                                          // LDA $4015: a frame IRQ flag left from power-on is gone
        a.Imm(0xA9, 0x00); a.Abs(0x8D, 0x4017);                       // 4-step sequence, frame IRQ on
        a.Imp(0x58);                                                  // CLI

        a.L("main"); a.Zp(0xA5, Mode); a.Imm(0xC9, 0x01); a.Rel(0xF0, "masked");   // LDA mode / CMP #1 / BEQ
        // modes 0 and 2: the free loop. 71 cycles a turn with the three above (72 when the table read crosses a page).
        a.Zp(0xE6, V);                                                // INC v            5
        a.Zp(0xA5, V);                                                // LDA v            3
        a.Imp(0x18);                                                  // CLC              2
        a.Zp(0x65, Sum);                                              // ADC sum          3
        a.Zp(0x85, Sum);                                              // STA sum          3
        a.Zp(0xA6, V);                                                // LDX v            3
        a.Abs(0xBD, "table");                                         // LDA table,X      4 or 5
        a.Zpx(0xB5, 0x40);                                            // LDA $40,X        4
        a.Abs(0xEE, 0x0300);                                          // INC $0300        6
        a.Abs(0xFE, 0x0300);                                          // INC $0300,X      7
        a.Imp(0x48); a.Imp(0x68);                                     // PHA / PLA        3 + 4
        a.Imp(0xEA);                                                  // NOP              2
        a.Abs(0x20, "leaf");                                          // JSR leaf         6 (+ RTS 6)
        a.Abs(0x4C, "main");                                          // JMP main         3
        a.L("leaf"); a.Imp(0x60);                                     // RTS

        // mode 1: IRQs masked for a stretch that changes every turn, then open
        a.L("masked"); a.Imp(0x78);                                   // SEI
        a.Zp(0xE6, V); a.Zp(0xA6, V);                                 // INC v / LDX v
        a.L("hold"); a.Imp(0xCA); a.Rel(0xD0, "hold");                // DEX / BNE: 5 cycles a turn, 1 to 256 turns
        a.Imp(0x58);                                                  // CLI
        a.Imp(0xEA); a.Zp(0xE6, Sum); a.Imp(0xEA);                    // NOP / INC sum / NOP
        a.Abs(0x4C, "main");

        a.L("irq"); a.Imp(0x48); a.Imp(0x8A); a.Imp(0x48);            // PHA / TXA / PHA
        a.Zp(0xE6, Count); a.Zp(0xA5, Count); a.Imm(0x29, 0x0F); a.Rel(0xD0, "same");   // every 16th IRQ: the next mode
        a.Zp(0xE6, Mode); a.Zp(0xA5, Mode); a.Imm(0xC9, 0x03); a.Rel(0x90, "same");     // BCC
        a.Imm(0xA9, 0x00); a.Zp(0x85, Mode);
        a.L("same"); a.Zp(0xA5, Mode); a.Imm(0xC9, 0x02); a.Rel(0xF0, "by4017");
        a.Abs(0xAD, 0x4015);                                          // modes 0 and 1: the read of $4015 clears the flag
        a.Abs(0x4C, "out");
        a.L("by4017"); a.Imm(0xA9, 0x40); a.Abs(0x8D, 0x4017);        // mode 2: the inhibit bit clears it
        a.Zp(0xA5, Count); a.Imm(0x29, 0x1F); a.Imp(0xAA);            // LDA count / AND #$1F / TAX
        a.L("wait"); a.Imp(0xCA); a.Rel(0x10, "wait");                // DEX / BPL: 5 cycles a turn, 1 to 32 turns
        a.Imm(0xA9, 0x00); a.Abs(0x8D, 0x4017);                       // the sequence starts again here
        a.L("out"); a.Imp(0x68); a.Imp(0xAA); a.Imp(0x68);            // PLA / TAX / PLA
        a.L("nmi"); a.Imp(0x40);                                      // RTI

        a.Org(0xC2B0); a.L("table");                                  // placed so that table,X crosses a page for X >= $50
        for (int i = 0; i < 256; i++) a.Byte((byte)(i * 7 + 3));

        byte[] prg = a.Link(0x4000, ("nmi", 0xFFFA), ("reset", 0xFFFC), ("irq", 0xFFFE));
        byte[] rom = new byte[16 + prg.Length];
        // iNES: 1 x 16 KB PRG (mirrored at $8000 and $C000), no CHR ROM (CHR RAM), mapper 0, horizontal mirroring
        rom[0] = (byte)'N'; rom[1] = (byte)'E'; rom[2] = (byte)'S'; rom[3] = 0x1A; rom[4] = 1; rom[5] = 0;
        Array.Copy(prg, 0, rom, 16, prg.Length);
        return rom;
    }

    /// <summary>A two-pass 6502 assembler for these few programs: the caller gives the opcode byte and the operand (a number or a label).</summary>
    private sealed class Asm
    {
        private readonly int origin; private int pc;
        private readonly List<(int at, byte value)> bytes = new();
        private readonly Dictionary<string, int> labels = new();
        private readonly List<(int at, string label, bool relative)> fixups = new();
        public Asm(int origin) { this.origin = pc = origin; }
        public void Org(int address) { if (address < pc) throw new InvalidOperationException($"org ${address:X4} is behind the program (${pc:X4})"); pc = address; }
        public void L(string name) => labels.Add(name, pc);
        public void Byte(byte b) => bytes.Add((pc++, b));
        public void Imp(byte op) => Byte(op);
        public void Imm(byte op, int v) { Byte(op); Byte((byte)v); }
        public void Zp(byte op, int address) { Byte(op); Byte((byte)address); }
        public void Zpx(byte op, int address) { Byte(op); Byte((byte)address); }
        public void Abs(byte op, int address) { Byte(op); Byte((byte)address); Byte((byte)(address >> 8)); }
        public void Abs(byte op, string label) { Byte(op); fixups.Add((pc, label, false)); Byte(0); Byte(0); }
        public void Rel(byte op, string label) { Byte(op); fixups.Add((pc, label, true)); Byte(0); }
        public byte[] Link(int size, params (string label, int at)[] vectors)
        {
            var image = new byte[size]; Array.Fill(image, (byte)0xFF);
            foreach (var (at, value) in bytes) image[at - origin] = value;
            foreach (var (at, label, relative) in fixups)
            {
                if (!labels.TryGetValue(label, out int target)) throw new InvalidOperationException($"no label '{label}'");
                if (relative)
                {
                    int d = target - (at + 1);
                    if (d < -128 || d > 127) throw new InvalidOperationException($"branch to '{label}' is out of range ({d})");
                    image[at - origin] = (byte)d;
                }
                else { image[at - origin] = (byte)target; image[at - origin + 1] = (byte)(target >> 8); }
            }
            foreach (var (label, at) in vectors) { int t = labels[label]; image[at - origin] = (byte)t; image[at - origin + 1] = (byte)(t >> 8); }
            return image;
        }
    }
}
