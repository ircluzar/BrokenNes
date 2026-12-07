using System;
using System.Text;
using NesEmulator.Gb;
using NesEmulator.Sega;
using NesEmulator.Snes;
using NesEmulator.X86;

namespace BrokenNes.Workshop;

/// <summary>
/// <c>--gate-probes</c> (RIG-GATE t106): ROM-free probes of chip corners no game in the golden suite reaches. Each drives one chip
/// object directly and prints what it saw; the gate pins the sha256 of the output (tools/coggate/selfchecks.json, check gate-probes),
/// so the values are what the build of 2026-12-07 did, checked against the documented behaviour where a line says "want".
/// </summary>
internal static class GateProbes
{
    private static int fail;

    private static void Line(string name, string got, string want)
    {
        bool ok = got == want;
        if (!ok) fail++;
        Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {name}: {got}{(ok ? "" : "  (want " + want + ")")}");
    }

    private static byte[] SnesRom(string title, byte mapMode, byte chipset)
    {
        var rom = new byte[0x80000];
        int h = 0x7FC0;
        var t = Encoding.ASCII.GetBytes(title.PadRight(21));
        Array.Copy(t, 0, rom, h, 21);
        rom[h + 0x15] = mapMode; rom[h + 0x16] = chipset; rom[h + 0x17] = 0x09; rom[h + 0x18] = 0x05;
        rom[h + 0x1C] = 0xFF; rom[h + 0x1D] = 0xFF; rom[h + 0x1E] = 0x00; rom[h + 0x1F] = 0x00;
        rom[h + 0x3C] = 0x00; rom[h + 0x3D] = 0x80;
        return rom;
    }

    public static int Run(string[] args)
    {
        Console.WriteLine("== RIG-GATE chip probes");

        // SNES: a multiply ($4202 x $4203) also loads RDDIV ($4214/5) with the multiplier (fullsnes; Mesen, bsnes).
        {
            var board = new BOARD_SFC(SnesCartridge.Load(SnesRom("RIG-GATE MUL", 0x20, 0x00)));
            board.Write(0x004204, 0x00); board.Write(0x004205, 0x10); board.Write(0x004206, 0x07);   // a divide first: RDDIV = $0249
            board.Write(0x004202, 0x12); board.Write(0x004203, 0x34);
            string got = $"{board.Read(0x004215):X2}{board.Read(0x004214):X2} {board.Read(0x004217):X2}{board.Read(0x004216):X2}";
            Line("snes mul rddiv/rdmpy", got, "0034 03A8");
        }

        // Super FX: ALT2 then ALT1 leaves ALT1 alone (ALT1 clears ALT2): ADC R3 (5 + 7 = 12), not ADC #3 (8).
        {
            var rom = SnesRom("RIG-GATE GSU", 0x20, 0x13);
            byte[] prog = { 0xA0, 0x05, 0xA3, 0x07, 0x3E, 0x3D, 0x53, 0x00, 0x01, 0x01, 0x01, 0x01 };
            Array.Copy(prog, 0, rom, 0, prog.Length);
            var gsu = new GSU_SFC(SnesCartridge.Load(rom));
            gsu.Write(0, 0x301E, 0x00, 0); gsu.Write(0, 0x301F, 0x80, 0);   // R15 = $8000: go
            gsu.RunTo(100000);
            string got = $"R0={gsu.Read(0, 0x3001, 100000):X2}{gsu.Read(0, 0x3000, 100000):X2}";
            Line("gsu alt2+alt1 adc", got, "R0=000C");
        }

        // SA-1: cumulative-sum mode; writing $2250 with bit 1 set clears the sum, so the second run starts at 0.
        {
            var sa1 = new SA1_SFC(SnesCartridge.Load(SnesRom("RIG-GATE SA1", 0x23, 0x35)));
            var sb = new StringBuilder();
            for (int run = 0; run < 2; run++)
            {
                sa1.Write(0, 0x2250, 0x02, 0);
                for (int k = 0; k < 2; k++)
                {
                    sa1.Write(0, 0x2251, 0x10, 0); sa1.Write(0, 0x2252, 0x00, 0);
                    sa1.Write(0, 0x2253, 0x03, 0); sa1.Write(0, 0x2254, 0x00, 0);
                }
                for (uint a = 0x230A; a >= 0x2306; a--) sb.Append(sa1.Read(0, a, 0).ToString("X2"));
                sb.Append(' ');
            }
            Line("sa1 cumulative sum x2", sb.ToString().TrimEnd(), "0000000060 0000000060");
        }

        // Genesis: in H40 the sprite table base drops only bit 0 of R5: a write at $FC00 (R5 = $7E) fills the sprite cache.
        {
            var v = new MdVdp(SegaTimeline.Genesis(SegaRegion.Ntsc));
            v.Reg[1] = 0x44; v.Reg[12] = 0x81; v.Reg[5] = 0x7E; v.Reg[15] = 2;
            long t = 0;
            void Ctl(ushort x) { t += 28; v.WriteControl(x, t); if (v.Time > t) t = v.Time; }
            void Data(ushort x) { t += 28; v.WriteData(x, t); if (v.Time > t) t = v.Time; }
            int addr = 0xFC00;
            Ctl((ushort)(0x4000 | addr & 0x3FFF)); Ctl((ushort)(addr >> 14 & 3));
            Data(0x00E4); Data(0x0503);
            v.RunTo(v.Time + 20000);
            Line("md sat cache h40", $"{v.SpriteCache[0]:X2}{v.SpriteCache[1]:X2}{v.SpriteCache[2]:X2}{v.SpriteCache[3]:X2}", "00E40503");
        }

        // Game Boy: the interrupt-side LY=LYC comparison holds the old line until dot 454, so LYC set to the current line at
        // dots 452-453 still raises the STAT interrupt (LYC source only).
        {
            var sb = new StringBuilder();
            for (int d = 448; d <= 455; d++)
            {
                var ppu = new PPU_GB(GbModel.Dmg);
                ppu.ResetPostBoot();
                int irqs = 0;
                ppu.RequestInterrupt = bit => { if (bit == 1) irqs++; };
                ppu.WriteRegister(0x45, 0x90); ppu.WriteRegister(0x41, 0x40);
                int guard = 0;
                while (!(ppu.LY == 10 && ppu.Dot >= d) && guard++ < 200000) ppu.Tick(1);
                irqs = 0;
                ppu.WriteRegister(0x45, 10);
                for (int k = 0; k < 8; k++) ppu.Tick(1);
                sb.Append($"{d}:{ppu.Dot}/{irqs} ");
            }
            Console.WriteLine("  info  gb lyc write dot:dot-after/stat-irqs " + sb.ToString().TrimEnd());
        }

        // x86 PIT: periods missed while IRQ 0 could not be seen are dropped (one pulse, then the next whole period).
        {
            long now = 0; int irqs = 0;
            var pit = new Pit8254(() => now, () => irqs++);
            pit.Out(0x43, 0x34); pit.Out(0x40, 100); pit.Out(0x40, 0);
            now = 1050;
            for (int i = 0; i < 5; i++) pit.UpdateIrq();
            Line("x86 pit missed periods", $"irqs={irqs} next={pit.NextIrq0()}", "irqs=1 next=1100");
        }

        Console.WriteLine(fail == 0 ? "verdict: PASS" : $"verdict: FAIL ({fail})");
        return fail == 0 ? 0 : 1;
    }
}
