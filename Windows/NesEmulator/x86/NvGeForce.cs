// NVIDIA GeForce 256 DDR (NV10, PCI 10DE:0101, 32 MB): the card's 2D/VGA/PCI skeleton (the G0 rung of C:\BrokenNes-work\geforce\SCOPE.md).
// The Vga class stays the card's VGA core (as on the S3); this class adds the NV extended CRTC registers (CR19-CR4F behind the CR1F lock),
// BAR0 (16 MB of registers: PMC, PBUS, PFIFO, PTIMER, PFB, straps, PROM, PGRAPH, PCRTC, PRAMDAC, the VGA mirrors PRMVIO/PRMCIO/PRMDIO,
// PRAMIN) and BAR1 (the VRAM aperture). Written for BrokenNes from the envytools register docs (MIT, read as reference); no code taken
// from another emulator. The video BIOS (VBE 2.0) is ours: PcMachine.Nv.cs.
//
// Modelled now: identity (PMC_BOOT_0, PFB memory amount, straps), the VGA mirrors (bytes at the address: the ViRGE dword-read lesson),
// PCRTC vblank interrupt + START, PRAMDAC general control (565 / 8-bit DAC) with the PLLs stored, PRAMIN = the top 1 MB of VRAM,
// PTIMER as a deterministic function of the frame index + read count (no machine clock in MMIO reads: the Voodoo JIT-parity lesson),
// the picture (8/15/16/32 bpp from CR28 + PCRTC START + the NV pitch bits).
// Store-only (reads give back what was written, status says idle/empty): PFIFO, PGRAPH, USER channels - the command path is G2/G3.

using System;
using System.Collections.Generic;
using System.IO;

namespace NesEmulator.X86;

/// <summary>The NVIDIA chips we build.</summary>
public enum NvChip { NV10 = 0, NV34 = 2 }   // (1 was the GeForce4 MX NV17, retired 2026-11-28)

public sealed partial class NvGeForce : IPciMmio
{
    public const ushort Vendor = 0x10de, Device = 0x0101;
    public const string Id = "NV10";
    /// <summary>Video memory: 32 MB on the NV10, 128 MB on the FX 5200 (NV34).</summary>
    public readonly int VramBytes;
    public readonly uint VramMask;
    public static int VramFor(NvChip c) => c == NvChip.NV34 ? 128 * 1024 * 1024 : 32 * 1024 * 1024;
    public const uint Bar0Size = 16 * 1024 * 1024, Bar1Size = 128 * 1024 * 1024;
    public const uint Boot0 = 0x010000a5;
    public int RaminBase => VramBytes - 0x100000;
    /// <summary>A PRAMIN byte's place in VRAM: instance memory grows down from the end of VRAM in 32-bit words (all address bits flipped
    /// but the low 2; envytools memory/nv1-vram.rst, the same on NV4-NV40). Resman puts buffers right below it (a Z buffer at 31 MB).</summary>
    public int RaminVram(uint x) => (int)(((x & 0xfffff) ^ ~3u) & (VramMask));

    private readonly Vga _v;
    /// <summary>The PCI function (set by the bus): the PBUS config mirror reads it.</summary>
    public PciFunction? Pci;
    /// <summary>Reads a byte of the video BIOS image (the option ROM at C0000): the PROM block.</summary>
    public Func<int, byte>? RomByte;
    /// <summary>The BAR1 window: video memory, mirrored over the 128 MB aperture.</summary>
    public readonly IPciMmio Aperture;

    // registers that keep what was written (sorted: a deterministic savestate)
    private readonly RegStore _reg = new();
    public bool Unlocked;
    public long Frame;                 // frames since power on (PTIMER, vblank)
    private long _timerReads;          // PTIMER reads in this frame (time moves forward on every read, deterministically)
    public uint PcrtcIntr, PcrtcIntrEn, PcrtcStart, PmcIntrEn, PmcEnable;
    public int Bank;                   // the 64 KB A0000 bank of our VBE (CR1D)
    public int VbeMode;
    public long MmioReads, MmioWrites; // diagnostics
    /// <summary>Diagnostics: every BAR0 access (offset, value, size, write) when set (the driver bring-up log).</summary>
    public Action<uint, uint, int, bool>? Log;

    /// <summary>The chip this card is: the GeForce 256 DDR (NV10)
    /// or the GeForce FX 5200 (NV34: Rankine 3D, DX9 vertex/fragment programs, 128 MB).</summary>
    public readonly NvChip Chip;
    public bool Nv34 => Chip == NvChip.NV34;
    public ushort DeviceId => Chip switch { NvChip.NV34 => 0x0322, _ => Device };
    public uint BootId => Chip switch { NvChip.NV34 => 0x034200a1u, _ => Boot0 };
    public byte Revision => Chip switch { NvChip.NV34 => 0xa1, _ => 0x10 };
    public string CardId => Chip.ToString();
    public string CardName => Chip switch { NvChip.NV34 => "GeForce FX 5200", _ => "GeForce 256 DDR" };

    public NvGeForce(Vga v, NvChip chip = NvChip.NV10) { _v = v; Chip = chip; VramBytes = VramFor(chip); VramMask = (uint)VramBytes - 1; Aperture = new Bar1(this); Reset(); }

    public void Reset()
    {
        _mt?.Join("reset");
        _reg.Clear();
        ResetFifo();
        ResetTiming();
        Unlocked = false; Frame = 0; _timerReads = 0;
        PcrtcIntr = PcrtcIntrEn = PcrtcStart = PmcIntrEn = 0;
        PmcEnable = 0x00000000;
        Bank = 0; VbeMode = 0;
        // power-on values the driver reads back
        _reg[0x100200] = 0x00000000;   // PFB CFG0
        _reg[0x101000] = 0x00000040;   // straps: crystal 14.318 MHz, PCI
        _reg[0x680500] = 0x00011a0c;   // NVPLL (stored only: the picture keeps the board's frame clock)
        _reg[0x680504] = 0x00011a0c;   // MPLL
        _reg[0x680508] = 0x00010c0d;   // VPLL
        _reg[0x680600] = 0x00100000;   // PRAMDAC_GENERAL_CONTROL: 8-bit DAC off, 555 (bit 12 off)
        for (int i = 0x19; i < 0x100; i++) _v.Cr[i] = 0;
        _v.Cr[0x37] = _v.Cr[0x3f] = _v.Cr[0x51] = 0x31;   // DDC lines released
        _cr2[0x37] = _cr2[0x3f] = _cr2[0x51] = 0x31;
    }

    // ================= the extended CRTC (3D4/3D5) =================

    public static bool IsExt(int i) => i >= 0x19;

    public byte CrRead(int i)
    {
        if (i == 0x1f) return (byte)(Unlocked ? 3 : 0);
        if (!Unlocked) return 0;
        return i switch
        {
            // DDC buses (CR36/37, CR3E/3F, CR50/51: read / drive): open drain, no monitor on them, so each line reads what the card drives
            // (bit 5 of the drive register = SCL -> bit 2, bit 4 = SDA -> bit 3); a released line reads high
            0x36 or 0x3e or 0x50 => (byte)(((_v.Cr[i + 1] & 0x20) != 0 ? 4 : 0) | ((_v.Cr[i + 1] & 0x10) != 0 ? 8 : 0)),
            _ => _v.Cr[i],
        };
    }

    public void CrWrite(int i, byte v)
    {
        if (i == 0x1f) { if (v == 0x57) Unlocked = true; else if (v == 0x99) Unlocked = false; return; }
        if (!Unlocked) return;
        _v.Cr[i] = v;
        if (i == 0x28) SyncDac8();
    }

    // ================= the picture =================

    public int Depth => _v.Cr[0x28] & 3;              // 0 VGA, 1 8 bpp, 2 15/16 bpp, 3 32 bpp
    public bool Enhanced => Depth != 0;
    public bool Is565 => (Reg(0x680600) & 0x1000) != 0;
    public int BytesPerPixel => Depth switch { 1 => 1, 2 => 2, _ => 4 };
    public int Width => ((_v.Cr[1] + 1) | ((_v.Cr[0x2d] & 2) << 7)) * 8;
    public int Height => ((_v.Cr[0x12] | ((_v.Cr[7] & 2) << 7) | ((_v.Cr[7] & 0x40) << 3) | ((_v.Cr[0x25] & 2) << 9)) + 1) >> ((_v.Cr[9] & 0x80) != 0 ? 1 : 0);   // (CR09 bit 7: double scan, the 320x240 / 400x300 modes)
    public int Stride => (_v.Cr[0x13] | ((_v.Cr[0x19] >> 5) << 8) | (((_v.Cr[0x42] >> 6) & 1) << 11)) * 8;
    private static readonly bool NoDac8 = Environment.GetEnvironmentVariable("X86_NVNODAC8") == "1";
    /// <summary>8-bit DAC: PRAMDAC_GENERAL_CONTROL bit 20 in the extended (CR28 != 0) modes; VGA modes keep the 6-bit DAC (AoE 8bpp DirectDraw palette).</summary>
    private void SyncDac8() => _v.Dac8 = !NoDac8 && (Reg(0x680600) & 0x100000) != 0 && (_v.Cr[0x28] & 3) != 0;
    public int StartByte => (int)(PcrtcStart & (VramMask));

    private readonly int[] _pal = new int[256];

    /// <summary>Before Vga.Render shows the GeForce picture: waits for the in-flight raster batches that write the bytes it reads (the
    /// front buffer rows, the cursor image, the first 8000 bytes NvMessageText probes), not for every batch (s13: no full join per frame).</summary>
    public void ScanoutSync()
    {
        var p = _mt;
        if (p == null) return;
        p.PublishOpen();   // (an open batch's triangles count as in flight too)
        if (!p.Busy) return;
        int h = Height, stride = Stride, bpp = BytesPerPixel, w = Width;
        long lo = StartByte, hi = lo + (long)Math.Max(0, h - 1) * stride + (long)w * bpp;
        if (h <= 0 || stride <= 0 || hi > VramBytes) { lo = 0; hi = VramBytes; }
        if (PcProbe.On) p.ProbeBacklog(lo, hi, (_v.Cr[0x31] & 1) != 0 ? Reg(0x60080c) & VramMask : -1);
        if (PcProbe.ScanSync == 2) return;                                   // (X86_NVSCANSYNC=none: the ceiling test, PcProbe.cs - the picture may show unfinished draws)
        if (PcProbe.ScanSync != 1) p.Sync(0, 8000, false, "scan-text");     // (X86_NVSCANSYNC=notext: ceiling test)
        p.Sync(lo, hi, false, "scanout");
        if ((_v.Cr[0x31] & 1) != 0) { long ca = Reg(0x60080c) & VramMask; p.Sync(ca, ca + 2048, false, "scan-cursor"); }
    }

    public void Render()
    {
        int w = Width, h = Height, stride = Stride, bpp = BytesPerPixel;
        _v.Ensure(w, h);
        w = _v.Width; h = _v.Height;
        var fr = _v.Frame; var ram = _v.Ram;
        int start = StartByte;
        if (bpp == 1) for (int i = 0; i < 256; i++) _pal[i] = _v.Dac(i & _v.DacMask);
        bool r565 = Is565;
        for (int y = 0; y < h; y++)
        {
            int src = start + y * stride, o = y * w;
            if (src < 0 || src + w * bpp > VramBytes) { Array.Fill(fr, unchecked((int)0xff000000), o, w); continue; }
            switch (bpp)
            {
                case 1: for (int x = 0; x < w; x++) fr[o + x] = _pal[ram[src + x]]; break;
                case 2:
                    for (int x = 0; x < w; x++)
                    {
                        int p = ram[src + 2 * x] | ram[src + 2 * x + 1] << 8, r, g, b;
                        if (!r565) { r = (p >> 10) & 31; g = (p >> 5) & 31; b = p & 31; r = r << 3 | r >> 2; g = g << 3 | g >> 2; }
                        else { r = (p >> 11) & 31; g = (p >> 5) & 63; b = p & 31; r = r << 3 | r >> 2; g = g << 2 | g >> 4; }
                        b = b << 3 | b >> 2;
                        fr[o + x] = unchecked((int)0xff000000) | r << 16 | g << 8 | b;
                    }
                    break;
                default: for (int x = 0; x < w; x++) fr[o + x] = unchecked((int)0xff000000) | (BitConverter.ToInt32(ram, src + 4 * x) & 0xffffff); break;
            }
        }
        // the hardware cursor (CR31 bit 0): 32x32 A1R5G5B5 at PCRTC CURSOR (60080Ch), position PRAMDAC CU_START_POS (680300h, y << 16 | x);
        // alpha 1 = the colour, alpha 0 with a colour = XOR with the picture (Windows' inverting cursors)
        if ((_v.Cr[0x31] & 1) != 0)
        {
            uint pos = Reg(0x680300), ca = Reg(0x60080c) & (VramMask);
            int cx = (short)(pos & 0xffff), cy = (short)(pos >> 16);
            for (int y = 0; y < 32; y++)
                for (int x = 0; x < 32; x++)
                {
                    int sx = cx + x, sy = cy + y;
                    if (sx < 0 || sy < 0 || sx >= w || sy >= h) continue;
                    int a2 = (int)ca + (y * 32 + x) * 2;
                    if (a2 + 1 >= VramBytes) continue;
                    int p = ram[a2] | ram[a2 + 1] << 8;
                    int rgb = ((p >> 10) & 31) << 19 | ((p >> 5) & 31) << 11 | (p & 31) << 3;
                    rgb |= (rgb >> 5) & 0x070707;
                    if ((p & 0x8000) != 0) fr[sy * w + sx] = unchecked((int)0xff000000) | rgb;
                    else if ((p & 0x7fff) != 0) fr[sy * w + sx] ^= rgb;
                }
        }
    }

    /// <summary>Back to plain VGA (a standard BIOS mode set).</summary>
    public void LeaveEnhanced()
    {
        _v.Cr[0x28] = 0; _v.Cr[0x19] = 0; _v.Cr[0x25] = 0; _v.Cr[0x2d] = 0; _v.Cr[0x42] = 0; _v.Cr[0x1d] = 0;
        Bank = 0; VbeMode = 0; PcrtcStart = 0;
    }

    // ================= A0000-BFFFF in an enhanced mode: our VBE's 64 KB bank (CR1D) =================

    private bool EnhancedMap => Enhanced && (_v.Sr[4] & 0x08) != 0;

    public bool MemWrite(uint addr, byte v)
    {
        if (!EnhancedMap) return false;
        uint off = addr - 0xa0000;
        if (off >= 0x10000) return true;
        uint a = (uint)(Bank << 16) + off;
        VSync(a, a + 1, true, "bank");
        if (a < VramBytes) _v.Ram[a] = v;
        return true;
    }

    public bool MemRead(uint addr, out byte v)
    {
        v = 0xff;
        if (!EnhancedMap) return false;
        uint off = addr - 0xa0000;
        if (off >= 0x10000) return true;
        uint a = (uint)(Bank << 16) + off;
        VSync(a, a + 1, false, "bank");
        if (a < VramBytes) v = _v.Ram[a];
        return true;
    }

    // ================= once per frame =================

    // PTIMER: frames x 1/70 s + 1 us per read, plus the base the driver set by writing TIME_0/TIME_1 (kept in the register store at
    // 9404h/9414h, so it is in the savestate); ALARM_0 (9420h) raises PTIMER_INTR bit 0 when the low word passes it
    private long TimeBase => (long)((ulong)Reg(0x009414) << 32 | Reg(0x009404));
    // (GPU timing on: the last batch boundary's guest time + 1 ns per read since it, NvGeForce.Timing.cs)
    private long TimeNs(long reads) => GpuTiming ? TimeBase + _gLastNs + reads : TimeBase + Frame * 14_285_714 + reads * 1000;

    public void TickFrame()
    {
        if (GpuTiming) Frame++;   // (PTIMER and ALARM_0 follow the batch boundaries: GpuAdvance)
        else
        {
            uint lo0 = (uint)TimeNs(0);
            Frame++; _timerReads = 0;
            uint lo1 = (uint)TimeNs(0), alarm = Reg(0x009420);
            if (unchecked(alarm - lo0) < unchecked(lo1 - lo0) || alarm == lo1) { _reg[0x009100] = Reg(0x009100) | 1; }
        }
        PcrtcIntr |= 1;   // vblank
        UpdateIrq();
    }

    /// <summary>Drives INTA# (the board routes it through PIRQA).</summary>
    public Action<bool>? SetIrq;
    private void UpdateIrq() => SetIrq?.Invoke(Irq);

    /// <summary>The card's interrupt line (INTA#): PMC's enabled sources.</summary>
    public bool Irq => (PmcIntrEn & 1) != 0 && PmcIntr != 0;
    private uint PmcIntr => ((PcrtcIntr & PcrtcIntrEn) != 0 ? 1u << 24 : 0)
        | ((Reg(0x002100) & Reg(0x002140)) != 0 ? 1u << 8 : 0) | ((Reg(0x400100) & Reg(0x400140)) != 0 ? 1u << 12 : 0)
        | ((Reg(0x009100) & Reg(0x009140)) != 0 ? 1u << 20 : 0);

    // ================= BAR0 =================

    private uint Reg(uint a) => _reg.Get(a);

    // a VGA mirror: the port at the address (3B0-3DF)
    private static int MirrorPort(uint off, uint blk) => off - blk is >= 0x3b0 and <= 0x3df ? (int)(off - blk) : -1;

    // ---- head 1 (NV34): its own CRTC at PRMCIO 0x603000 (3D4 index / 3D5 data); the lock (CR1F) is shared with head 0 ----
    private readonly byte[] _cr2 = new byte[256];
    private byte _cr2Idx;
    private bool TwoHeads => Chip != NvChip.NV10;

    private byte Cr2Read(int i)
    {
        if (i == 0x1f) return (byte)(Unlocked ? 3 : 0);
        if (!Unlocked) return 0;
        return i is 0x36 or 0x3e or 0x50 ? (byte)(((_cr2[i + 1] & 0x20) != 0 ? 4 : 0) | ((_cr2[i + 1] & 0x10) != 0 ? 8 : 0)) : _cr2[i];
    }

    private byte Read8(uint off)
    {
        if (TwoHeads && off is 0x6033d4 or 0x6033b4) return _cr2Idx;
        if (TwoHeads && off is 0x6033d5 or 0x6033b5) return Cr2Read(_cr2Idx);
        if (off >= 0x700000 && off < 0x800000) { int ra = RaminVram(off - 0x700000); VSync(ra, ra + 1, false, "ramin-r"); return _v.Ram[ra]; }
        if (off >= 0x300000 && off < 0x310000) return RomByte?.Invoke((int)(off - 0x300000)) ?? 0xff;
        int p;
        if (off is >= 0x0c0000 and < 0x0c0400 && (p = MirrorPort(off, 0x0c0000)) >= 0) return _v.In(p);
        if (off is >= 0x601000 and < 0x601400 && (p = MirrorPort(off, 0x601000)) >= 0) return _v.In(p);
        if (off is >= 0x681000 and < 0x681400 && (p = MirrorPort(off, 0x681000)) >= 0) return _v.In(p);
        uint d = Read32(off & ~3u);
        return (byte)(d >> (int)((off & 3) * 8));
    }

    private void Write8(uint off, byte v)
    {
        if (TwoHeads && off is 0x6033d4 or 0x6033b4) { _cr2Idx = v; return; }
        if (TwoHeads && off is 0x6033d5 or 0x6033b5) { if (_cr2Idx == 0x1f) CrWrite(0x1f, v); else if (Unlocked) _cr2[_cr2Idx] = v; return; }
        if (off >= 0x700000 && off < 0x800000) { int ra = RaminVram(off - 0x700000); VSync(ra, ra + 1, true, "ramin"); _v.Ram[ra] = v; return; }
        if (off >= 0x300000 && off < 0x310000) return;
        int p;
        if (off is >= 0x0c0000 and < 0x0c0400 && (p = MirrorPort(off, 0x0c0000)) >= 0) { _v.Out(p, v); return; }
        if (off is >= 0x601000 and < 0x601400 && (p = MirrorPort(off, 0x601000)) >= 0) { _v.Out(p, v); return; }
        if (off is >= 0x681000 and < 0x681400 && (p = MirrorPort(off, 0x681000)) >= 0) { _v.Out(p, v); return; }
        // a narrow write to a 32-bit register: merged into the register's current value
        uint a = off & ~3u; int sh = (int)(off & 3) * 8;
        Write32(a, (Read32Raw(a) & ~(0xffu << sh)) | ((uint)v << sh));
    }

    private static bool ByteBlock(uint off) => off is >= 0x700000 and < 0x800000 or >= 0x300000 and < 0x310000
        or >= 0x0c0000 and < 0x0c0400 or >= 0x601000 and < 0x601400 or >= 0x681000 and < 0x681400 or >= 0x603000 and < 0x603400;

    public uint MmioRead(uint off, int size)
    {
        MmioReads++;
        if (PcProbe.On) PcProbe.Bar0Reads++;
        uint v;
        if (size == 4 && (off & 3) == 0 && !ByteBlock(off)) v = Read32(off);
        else if (size == 4 && (off & 3) == 0 && off is >= 0x700000 and < 0x800000) v = Ramin32(off - 0x700000);
        else { v = 0; for (int i = 0; i < size; i++) v |= (uint)Read8(off + (uint)i) << (8 * i); }   // the bytes AT the address
        Log?.Invoke(off, v, size, false);
        return v;
    }

    public void MmioWrite(uint off, uint v, int size)
    {
        if (PcMachine.TimeProbe) { long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); MmioWriteBody(off, v, size); int k = off >= 0x800000 ? 0 : 1; WTicks[k] += System.Diagnostics.Stopwatch.GetTimestamp() - t0; WCount[k]++; return; }
        if (PcProbe.On) { if (off >= 0x800000) PcProbe.Bar0User++; else PcProbe.Bar0Other++; }
        MmioWriteBody(off, v, size);
    }
    /// <summary>X86_TIMEPROBE: BAR0 writes (0 USER: the channels' PUT / PIO methods, 1 the other registers): counts and wall ticks.</summary>
    public readonly long[] WCount = new long[2], WTicks = new long[2];

    private void MmioWriteBody(uint off, uint v, int size)
    {
        MmioWrites++;
        Log?.Invoke(off, v, size, true);
        if (size == 4 && (off & 3) == 0 && !ByteBlock(off)) { Write32(off, v); return; }
        if (size == 4 && (off & 3) == 0 && off is >= 0x700000 and < 0x800000) { RaminW32(off - 0x700000, v); return; }
        for (int i = 0; i < size; i++) Write8(off + (uint)i, (byte)(v >> (8 * i)));
    }

    // the stored value, for a merge (no side effects)
    private uint Read32Raw(uint a) => a switch
    {
        0x000140 => PmcIntrEn, 0x000200 => PmcEnable, 0x600100 => PcrtcIntr, 0x600140 => PcrtcIntrEn, 0x600800 => PcrtcStart,
        _ => Reg(a),
    };

    private uint Read32(uint a)
    {
        switch (a)
        {
            case 0x000000: return BootId;
            case 0x000100: return PmcIntr;
            case 0x000140: return PmcIntrEn;
            case 0x000200: return PmcEnable;
            case 0x002400: return 0x00000010;                    // PFIFO RUNOUT_STATUS: empty
            case 0x003214: return GpuTiming && _gPending && !Stalled ? 0u : 0x00000010;   // CACHE1_STATUS: empty (timing on: words queued = not empty)
            case 0x003220: return (Reg(a) & ~0x100u) | (Reg(0x003240) == Reg(0x003244) ? 0x100u : 0);   // DMA_PUSH: bit 8 = push buffer empty
            case 0x009400:                                       // PTIMER TIME_0 / TIME_1: frames x 1/70 s + 1 us per read (deterministic)
            case 0x009410:
            {
                long ns = TimeNs(++_timerReads);
                if (GpuTiming) { if (ns <= _gTimerLast) ns = _gTimerLast + 1; _gTimerLast = ns; }   // (monotonic)
                return a == 0x009400 ? (uint)ns & 0xffffffe0 : (uint)(ns >> 32);
            }
            case 0x100200: return Reg(a);
            case 0x10020c: return (uint)VramBytes;                     // PFB MEM_AMOUNT
            case 0x400700: return GpuTiming && GpuBusy ? 1u : 0;   // PGRAPH STATUS: idle (timing on: busy until the queued work and its cost are done)
            case 0x600100: return PcrtcIntr;
            case 0x600140: return PcrtcIntrEn;
            case 0x600800: return PcrtcStart;
        }
        if (a is >= 0x001800 and < 0x001900) return Pci?.Read32((int)(a - 0x001800)) ?? 0;   // PBUS: the PCI configuration mirror
        if (a is >= 0x800000 and < 0x1000000) return UserRead(a);
        if (a is >= 0x003800 and < 0x003900 && (a & 4) != 0 && Reg(0x003ff0) != 0) { _reg[0x003ff0] = Reg(0x003ff0) - 1; }   // the ISR read an entry's data: taken
        if (a is >= 0x003800 and < 0x003a00 && (a & 4) == 0 && TracePut == 0x80000000u + (Reg(a) & 0x1ffc)) PutHit = true;   // (--nvtrace: the ISR takes that method)                             // USER: the channels' submission areas
        return Reg(a);
    }

    private void Write32(uint a, uint v)
    {
        switch (a)
        {
            case 0x000000: case 0x000100: case 0x10020c: return;
            case 0x000140: PmcIntrEn = v; UpdateIrq(); return;
            case 0x000200: PmcEnable = v; return;
            case 0x600100: PcrtcIntr &= ~v; UpdateIrq(); return;   // write 1 to clear
            case 0x600140: PcrtcIntrEn = v & 1; UpdateIrq(); return;
            case 0x680600: _reg[0x680600] = v; SyncDac8(); return;   // PRAMDAC_GENERAL_CONTROL bit 20: 8 bits per DAC channel
            case 0x600800: { uint ns = v & (VramMask) & ~3u; if (ns != PcrtcStart) OpLog?.Invoke($"pcrtc start {PcrtcStart:X} -> {ns:X} mid {BitConverter.ToUInt32(_v.Ram, (int)((ns + (uint)(Height / 2 * Stride + Width * 2)) & VramMask & ~3u)):X8} w {Width} h {Height} st {Stride} d {Depth}"); PcrtcStart = ns; return; }
            case 0x009400: case 0x009410:
            {
                long now = TimeNs(_timerReads);
                long want = a == 0x009400 ? (long)(((ulong)now & 0xffffffff00000000) | v) : (long)(((ulong)v << 32) | ((ulong)now & 0xffffffff));
                long nb = TimeBase + (want - now);
                _reg[0x009404] = (uint)nb; _reg[0x009414] = (uint)((ulong)nb >> 32);
                _gTimerLast = long.MinValue;
                return;
            }
        }
        if (a is >= 0x001800 and < 0x001900) { if (Pci != null) for (int i = 0; i < 4; i++) Pci.WriteByte((int)(a - 0x001800) + i, (byte)(v >> (8 * i))); return; }
        if (a is >= 0x800000 and < 0x1000000) { UserWrite(a, v); return; }
        if (a is 0x001100 or 0x002100 or 0x009100 or 0x400100)   // interrupt status: write 1 to clear
        {
            _reg[a] = Reg(a) & ~v; UpdateIrq();
            if (a == 0x002100 && (v & 1) != 0)
            {
                if (Reg(0x003ff0) != 0) { _reg[a] |= 1; UpdateIrq(); }   // a software method still in CACHE1: the puller raises CACHE_ERROR again
                else { _reg[0x003250] = Reg(0x003250) & ~0x1110u; Kick(); }
            }   // (the ISR takes a method by moving CACHE1 GET; the pusher resumes once GET == PUT)
            return;
        }
        if (a == 0x003250) v = (v & 1) | (Reg(a) & 0x1110);
        if (a is 0x003210 or 0x003270) v &= 0x7c;   // CACHE1 PUT / GET: 32 entries   // PULL0: bits 4/8/12 are the puller's status (hash failed / software device), read-only
        _reg[a] = v;
        if (a is 0x003240 or 0x003220 or 0x003200 or 0x003270 or 0x002500) Kick();
    }

    // ================= BAR1: the VRAM aperture =================

    private sealed class Bar1 : IPciMmio
    {
        private readonly NvGeForce _n;
        public Bar1(NvGeForce n) => _n = n;
        public uint MmioRead(uint off, int size)
        {
            var ram = _n._v.Ram; int o = (int)(off & (_n.VramMask));
            if (PcProbe.On) PcProbe.Bar1Reads++;
            _n.VSync(o, o + size, false, "bar1");
            if (size == 4 && o <= _n.VramBytes - 4) return BitConverter.ToUInt32(ram, o);
            uint v = 0; for (int i = 0; i < size; i++) v |= (uint)ram[(o + i) & (_n.VramMask)] << (8 * i);
            return v;
        }
        public void MmioWrite(uint off, uint v, int size)
        {
            var ram = _n._v.Ram; int o = (int)(off & (_n.VramMask));
            if (PcProbe.On) PcProbe.Bar1Writes++;
            _n.VSync(o, o + size, true, "bar1");
            if (size == 4 && o <= _n.VramBytes - 4) { BitConverter.TryWriteBytes(ram.AsSpan(o), v); return; }
            for (int i = 0; i < size; i++) ram[(o + i) & (_n.VramMask)] = (byte)(v >> (8 * i));
        }
    }

    // ================= savestate (the video memory is the VGA's, saved with it) =================

    public void Save(BinaryWriter w)
    {
        w.Write(7);   // version (7: PRAMIN in reverse at the end of VRAM)
        w.Write(Unlocked); w.Write(Frame); w.Write(_timerReads);
        w.Write(PcrtcIntr); w.Write(PcrtcIntrEn); w.Write(PcrtcStart); w.Write(PmcIntrEn); w.Write(PmcEnable);
        w.Write(Bank); w.Write(VbeMode);
        w.Write(_reg.Count);
        foreach (var (k, v) in _reg.Entries()) { w.Write(k); w.Write(v); }
        SaveFifo(w);
        if (TwoHeads) { w.Write(_cr2Idx); w.Write(_cr2); }   // (NV34 states only: the NV10 format is unchanged)
        if (Nv34) { w.Write(0x4e563334); SaveRankine(w); }   // "NV34": the Rankine VP memory
        if (GpuTiming) SaveTiming(w);   // "GTIM": last, timing on only (an off state is byte for byte what it was)
    }

    public void Load(BinaryReader r)
    {
        int ver = r.ReadInt32();
        if (ver is not (1 or 2 or 3 or 4 or 5 or 6 or 7)) throw new InvalidDataException("unknown GeForce state version");
        Unlocked = r.ReadBoolean(); Frame = r.ReadInt64(); _timerReads = r.ReadInt64();
        PcrtcIntr = r.ReadUInt32(); PcrtcIntrEn = r.ReadUInt32(); PcrtcStart = r.ReadUInt32(); PmcIntrEn = r.ReadUInt32(); PmcEnable = r.ReadUInt32();
        Bank = r.ReadInt32(); VbeMode = r.ReadInt32();
        _reg.Clear();
        int n = r.ReadInt32();
        for (int i = 0; i < n; i++) { uint k = r.ReadUInt32(); _reg[k] = r.ReadUInt32(); }
        SyncDac8();
        if (ver >= 4) LoadFifo(r, ver); else ResetFifo();
        if (TwoHeads && r.BaseStream.Position < r.BaseStream.Length) { _cr2Idx = r.ReadByte(); r.Read(_cr2, 0, 256); }
        if (Nv34 && r.BaseStream.Position + 4 <= r.BaseStream.Length && r.ReadInt32() == 0x4e563334) LoadRankine(r);
        LoadTiming(r);   // no "GTIM" tail: timing off (every state saved before 2026-12-03)
        if (ver < 7)   // a state from before the reversed PRAMIN: move instance memory from the old straight layout (top 1 MB) to the real one
        {
            var old = _v.Ram.AsSpan(RaminBase, 0x100000).ToArray();
            for (uint x = 0; x < 0x100000; x += 4) BitConverter.TryWriteBytes(_v.Ram.AsSpan(RaminVram(x)), BitConverter.ToUInt32(old, (int)x));
        }
    }
}
