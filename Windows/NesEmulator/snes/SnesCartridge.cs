using System;
using System.Text;

namespace NesEmulator.Snes;

/// <summary>
/// SNES cartridge: LoROM or HiROM, optional battery SRAM. Plays the role the NES IMapper plays: it
/// owns the ROM/SRAM address decoding for every region the board does not claim for itself.
/// Coprocessors are separate <see cref="ISnesCoprocessor"/> objects the board consults first;
/// <see cref="Chip"/> only reports what the header asks for.
/// </summary>
public sealed partial class SnesCartridge
{
    public byte[] Rom { get; }
    public byte[] Sram { get; }
    public bool HiRom { get; }
    /// <summary>ExHiROM (map mode $35, over 4MB): the header is at $40FFC0, banks $00-$7D read the upper 4MB.</summary>
    public bool ExHiRom { get; }
    public string Title { get; }
    public byte MapMode { get; }
    public bool HasBattery { get; }

    private SnesCartridge(byte[] rom, bool hiRom, bool exHiRom = false)
    {
        Rom = rom;
        HiRom = hiRom || exHiRom;
        ExHiRom = exHiRom;
        int h = exHiRom ? 0x40FFC0 : hiRom ? 0xFFC0 : 0x7FC0;
        Title = Encoding.ASCII.GetString(rom, h, 21).TrimEnd(' ', '\0');
        MapMode = rom[h + 0x15];
        byte chipset = rom[h + 0x16];
        int sramShift = rom[h + 0x18];
        int sramSize = sramShift is > 0 and <= 8 ? 1024 << sramShift : 0;
        ChipsetByte = chipset;
        // Low nibble 3-6 means "ROM + coprocessor (+RAM, +battery)"; the high nibble names the chip.
        Chip = (chipset & 0x0F) < 3 ? SnesChip.None : (chipset >> 4) switch
        {
            0 => SnesChip.Dsp,
            1 => SnesChip.SuperFx,
            3 => SnesChip.Sa1,
            // $Fx = custom chip named by the extended header's subtype ($FFBF); $10 is Capcom's Cx4 (Mega Man X2 / X3)
            0xF when !hiRom && !exHiRom && rom[h - 0x01] == 0x10 => SnesChip.Cx4,
            _ => SnesChip.Other,
        };
        if (Chip == SnesChip.SuperFx)
        {
            // The Super FX's work RAM is the cartridge RAM (battery-backed on Yoshi's Island). Its size
            // is in the extended header ($FFBD) when there is one ($FFDA = $33); Star Fox has 32KB.
            int exp = rom[h + 0x1A] == 0x33 ? rom[h - 0x03] : 0;
            sramSize = exp is > 0 and <= 7 ? 1024 << exp : 0x8000;
        }
        Sram = new byte[sramSize];
        HasBattery = sramSize > 0 && (chipset & 0x0F) is 0x02 or 0x05 or 0x06 or 0x0A;
    }

    /// <summary>Debug: CPU writes that landed in battery RAM (plain carts; chips keep their own).</summary>
    public long SramWrites { get; private set; }

    public byte ChipsetByte { get; }
    public SnesChip Chip { get; }

    public static SnesCartridge Load(byte[] file)
    {
        byte[] rom = file;
        if (file.Length % 1024 == 512) rom = file.AsSpan(512).ToArray();   // strip copier header
        if (rom.Length < 0x8000) throw new InvalidOperationException($"SNES ROM too small ({rom.Length} bytes)");
        if (rom.Length > 0x410000 && (rom[0x40FFD5] & 0x0F) == 5
            && Score(rom, 0x40FFC0, hiRom: true) > Math.Max(Score(rom, 0xFFC0, hiRom: true), Score(rom, 0x7FC0, hiRom: false)))
            return new SnesCartridge(rom, hiRom: true, exHiRom: true);
        bool hi = rom.Length >= 0x10000 && Score(rom, 0xFFC0, hiRom: true) > Score(rom, 0x7FC0, hiRom: false);
        return new SnesCartridge(rom, hi);
    }

    /// <summary>How plausible a header is at this offset. Ties go to LoROM.</summary>
    private static int Score(byte[] rom, int h, bool hiRom)
    {
        int score = 0;
        int complement = rom[h + 0x1C] | rom[h + 0x1D] << 8;
        int checksum = rom[h + 0x1E] | rom[h + 0x1F] << 8;
        if ((checksum ^ complement) == 0xFFFF) score += 4;
        int mode = rom[h + 0x15] & 0x0F;
        if (hiRom ? mode is 1 or 5 : mode is 0 or 2) score += 2;
        int reset = rom[h + 0x3C] | rom[h + 0x3D] << 8;
        if (reset >= 0x8000) score += 1;
        // What the reset vector points at (bsnes/Mesen heuristic). Some carts carry a stray
        // header block in the wrong half (Batman: Revenge of the Joker has a valid HiROM-looking
        // title+checksum at $FFC0 but is wired LoROM; its $FFC0 "reset" lands mid-routine).
        if (reset >= 0x8000)
        {
            int target = hiRom ? (h & ~0xFFFF) | reset : (h & ~0x7FFF) | (reset & 0x7FFF);
            if (target < rom.Length)
                score += rom[target] switch
                {
                    0x78 or 0x18 or 0x38 or 0x9C or 0x4C or 0x5C => 8,              // sei clc sec stz jmp jml
                    0xC2 or 0xE2 or 0xAD or 0xAE or 0xAC or 0xAF or 0xA9 or 0xA2 or 0xA0 or 0x20 or 0x22 => 4,
                    0x40 or 0x60 or 0x6B or 0xCD or 0xEC or 0xCC => -4,               // rti rts rtl cmp cpx cpy
                    0x00 or 0x02 or 0xDB or 0x42 or 0xFF => -8,                       // brk cop stp wdm sbc-long
                    _ => 0,
                };
        }
        bool printable = true;
        for (int i = 0; i < 21; i++) { byte c = rom[h + i]; if (c < 0x20 || c > 0x7E) { printable = false; break; } }
        if (printable) score += 1;
        return score;
    }

    /// <summary>Returns false when nothing on the cartridge answers (the board supplies open bus).</summary>
    public bool TryRead(uint bank, uint offset, out byte value)
    {
        int i = Decode(bank, offset, out bool sram);
        if (i < 0) { value = 0; return false; }
        value = sram ? Sram[i] : Rom[i];
        return true;
    }

    /// <summary>
    /// True when [offset, offset+length) in this bank maps to ROM (not SRAM, not unmapped) as one
    /// contiguous run, e.g. so the board can serve a whole 4KB page straight from the ROM array.
    /// </summary>
    public bool TryMapRomLinear(uint bank, uint offset, int length, out int romIndex)
    {
        romIndex = Decode(bank, offset, out bool sram);
        if (romIndex < 0 || sram) return false;
        int last = Decode(bank, offset + (uint)length - 1, out bool sramLast);
        return !sramLast && last == romIndex + length - 1;
    }

    public void Write(uint bank, uint offset, byte value)
    {
        int i = Decode(bank, offset, out bool sram);
        if (i >= 0 && sram) { Sram[i] = value; SramWrites++; }
    }

    private int Decode(uint bank, uint offset, out bool sram)
    {
        sram = false;
        if (!HiRom)
        {
            uint b = bank & 0x7F;
            if (b >= 0x70 && b <= 0x7D && offset < 0x8000)
            {
                if (Sram.Length == 0) return -1;
                sram = true;
                return (int)(((b - 0x70) * 0x8000 + offset) % (uint)Sram.Length);
            }
            if (offset < 0x8000 && b < 0x40) return -1;  // system area, claimed by the board
            return (int)((b * 0x8000 + (offset & 0x7FFF)) % (uint)Rom.Length);
        }
        else
        {
            uint b = bank & 0x7F;
            if (b < 0x40)
            {
                if (offset >= 0x6000 && offset < 0x8000 && b >= 0x20)
                {
                    if (Sram.Length == 0) return -1;
                    sram = true;
                    return (int)(((b - 0x20) * 0x2000 + (offset - 0x6000)) % (uint)Sram.Length);
                }
                if (offset < 0x8000) return -1;
            }
            if (ExHiRom)   // bank bit 7 clear = the upper 4MB of the file
                return (int)(((((bank & 0x80) ^ 0x80) << 15) + (b & 0x3F) * 0x10000 + offset) % (uint)Rom.Length);
            return (int)(((b & 0x3F) * 0x10000 + offset) % (uint)Rom.Length);
        }
    }
}
