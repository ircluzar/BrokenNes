using System;

namespace NesEmulator.Snes;

/// <summary>
/// The SNES board - the SFC family's fourth member, and the reason the family cannot simply be
/// dropped into NES.cs: the 24-bit bus, 128KB WRAM, CPU I/O block ($4200-$421F), DMA and the
/// master-clock scheduler all live here. "The board follows the game": SNES games get this board,
/// NES games keep NES.cs, and cross-family cores meet through bridges, not by editing either board.
///
/// Time is counted in master clocks (21.477 MHz). One scanline is 1364 master clocks and an NTSC
/// frame is 262 lines - the same grid the NES PPU runs on, which is what will make NES/SNES core
/// mixing timing-compatible later.
///
/// PHASE 1 scope: general-purpose DMA (HDMA registers are stored but not run), H/V IRQ, NMI,
/// auto-joypad, the multiply/divide unit, and a fake SPC700 handshake on $2140-$2143 until APU_SFC
/// exists.
/// </summary>
public sealed partial class BOARD_SFC : ISnesBus
{
    public const int ClocksPerLine = 1364, LinesPerFrame = 262, VBlankLine = 225;

    public CPU_SFC Cpu { get; }
    public PPU_SFC Ppu { get; }
    public SnesCartridge Cart { get; }

    public readonly byte[] Wram = new byte[0x20000];
    private uint wramPortAddress;

    // ---- Timing ----
    public long MasterClock { get; private set; }
    public long FrameCount { get; private set; }
    public int Scanline { get; private set; }
    private int lineClock;
    private bool inVBlank, frameReady;
    private long autoJoyBusyUntil;

    // ---- CPU I/O ($4200-$421F) ----
    private byte nmitimen, wrio = 0xFF, wrmpya = 0xFF, wrmpyb, memsel, hdmaen;
    private ushort wrdiv = 0xFFFF, rddiv, rdmpy, htime = 0x1FF, vtime = 0x1FF;
    private bool nmiFlag, irqFlag, chipIrq;   // chipIrq: the cartridge chip's line (SA-1), ORed into the CPU's IRQ input
    private byte mdr;   // CPU open bus: the last value on the data bus

    // ---- Controllers ----
    /// <summary>Held buttons per port, in SNES serial order: bit15=B ... bit4=R (see <see cref="SnesButtons"/>).</summary>
    public readonly ushort[] Pads = new ushort[2];
    private readonly ushort[] autoJoy = new ushort[4];
    private readonly uint[] serialShift = new uint[2];
    private bool joyLatch;

    // ---- DMA ($43x0-$43xA) ----
    private readonly byte[] dmaRegs = new byte[0x80];

    // ---- Audio unit ($2140-$217F) ----
    public ISnesApu Apu { get; private set; }

    /// <summary>Hot-swap the audio unit mid-game (BrokenNes 2 core swapping): the next port access and RunTo go to the new
    /// unit. The caller brings it to the board's time first (APU_SFC.SyncTo, or a bridge built at MasterClock).</summary>
    public void SwapApu(ISnesApu apu) => Apu = apu;

    /// <summary>Cartridge chip (DSP-1, ...) consulted before ROM/SRAM decoding, or null.</summary>
    public ISnesCoprocessor? Coprocessor { get; }

    // The WideMess's registers (WideMess), fast mode, 1 MB work RAM and fast DMA: BOARD_SFC.WideMess.cs.

    /// <param name="apu">Audio unit; defaults to the silent <see cref="APU_HLE"/> loader stand-in.</param>
    /// <param name="coprocessor">Cartridge chip, when the game has one and its firmware was found.</param>
    public BOARD_SFC(SnesCartridge cart, ISnesApu? apu = null, ISnesCoprocessor? coprocessor = null)
        : this(cart, apu, coprocessor, cpuFactory: null, ppuFactory: null) { }

    /// <summary>
    /// Same board, with the CPU and/or PPU built by the caller (cross-console bridges). Null factories
    /// build the stock parts. <paramref name="cpuFactory"/> receives this board as the CPU's bus; a
    /// factory that hands the CPU a wrapper instead of the board itself gets the interface bus path
    /// (<see cref="CPU_SFC.DirectBus"/> only applies when the bus is the board). Whatever PPU is
    /// supplied, the board installs its own <see cref="PPU_SFC.CounterSource"/> (H/V counter latch).
    /// </summary>
    public BOARD_SFC(SnesCartridge cart, ISnesApu? apu, ISnesCoprocessor? coprocessor,
                     Func<ISnesBus, CPU_SFC>? cpuFactory, Func<PPU_SFC>? ppuFactory)
    {
        Cart = cart;
        Coprocessor = coprocessor;
        Apu = apu ?? new APU_HLE();
        Ppu = ppuFactory?.Invoke() ?? new PPU_SFC();
        Ppu.CounterSource = () => (lineClock >> 2, Scanline);
        Cpu = cpuFactory?.Invoke(this) ?? new CPU_SFC(this);
        Coprocessor?.Attach(level => { chipIrq = level; Cpu.SetIrq(irqFlag || chipIrq); }, BuildPageTable);
        Coprocessor?.AttachBusProbe(() => busAddress);
        Coprocessor?.AttachBusReader(a => ReadNoTick((a >> 16) & 0xFF, a & 0xFFFF));
        for (int i = 0; i < 0x80; i++) dmaRegs[i] = 0xFF;
        wramHigh = cart.WideMessMap ? new byte[WramHighBytes] : null;   // the WideMess map's work RAM (a .wms game only)
        Reset();
    }

    public void Reset()
    {
        nmitimen = 0; memsel = 0; hdmaen = 0; nmiFlag = irqFlag = false;
        WideMess?.Reset();
        BuildPageTable();
        UpdateNextEvent();
        Apu.Reset();
        Coprocessor?.Reset();
        Ppu.Reset();
        Ppu.BeginFrame();
        Cpu.Reset();
    }

    /// <summary>Optional per-instruction observer for debug tooling (PC sampling, tracing).</summary>
    public Action<CPU_SFC>? InstructionHook;

    public byte NmiTimen => nmitimen;
    public long NmiCount { get; private set; }

    /// <summary>Frames completed, counted at vblank start (the same point Mesen's endFrame fires).</summary>
    public long VBlankCount { get; private set; }

    /// <summary>Debug: sees every CPU write that takes the decoding path (all I/O registers), before it lands.</summary>
    public Action<uint, uint, byte>? WriteWatch;

    public int LineClock => lineClock;

    /// <summary>Run until the next vblank start (one video frame).</summary>
    public void RunFrame()
    {
        frameReady = false;
        long guard = MasterClock + ClocksPerLine * (long)LinesPerFrame * 4;
        var hook = InstructionHook;
        var dbg = DebugHook;   // the debugger (BOARD_SFC.Debug.cs): null unless armed
        while (!frameReady && MasterClock < guard)
        {
            hook?.Invoke(Cpu);
            dbg?.BeforeInstruction();
            Cpu.Step();
        }
    }

    // =====================================================================================
    //  Clock
    // =====================================================================================

    /// <summary>HDMA transfers happen once per line at the start of hblank (dot ~276).</summary>
    private const int HdmaClock = 276 * 4;
    private int vblankLine = VBlankLine;   // 225, or 240 with overscan; latched at frame start
    private int stall;                     // master clocks HDMA stole from the CPU, charged on the next tick

    /// <summary>
    /// DRAM refresh: the CPU is paused for 40 master clocks at H~538 on every scanline (~2.9% of its
    /// time). Games that compute across frames or poll hardware drift without it.
    /// </summary>
    public static bool DramRefresh = true;
    private const int RefreshClock = 538, RefreshClocks = 40;

    /// <summary>false = reference paths only (per-access event checks, bank/offset decoding).</summary>
    public static bool FastPaths = true;

    // lineClock value at which the next thing can happen on this line (H-IRQ, HDMA, line end).
    // Accesses that stay below it only advance the clocks.
    private int nextEvent;

    private void Tick(int clocks)
    {
        if (FastPaths && stall == 0 && lineClock + clocks < nextEvent)
        {
            MasterClock += clocks;
            lineClock += clocks;
            return;
        }
        TickReference(clocks);
        if (soundGuard && MasterClock >= soundGuardUntil) EndSoundGuard();   // the console fast CPU's sound-port guard (BOARD_SFC.WideMess.cs)
        UpdateNextEvent();
    }

    /// <summary>Earliest lineClock at which TickReference has work to do. Conservative is fine.</summary>
    private void UpdateNextEvent()
    {
        int next = lineClock < HdmaClock ? HdmaClock : ClocksPerLine;
        if (DramRefresh && lineClock < RefreshClock) next = RefreshClock;
        int mode = nmitimen & 0x30;
        if (mode == 0x10 || (mode == 0x30 && Scanline == vtime))
        {
            int target = htime * 4;
            if (target > lineClock && target < next) next = target;
        }
        if (soundGuard)
        {
            long end = soundGuardUntil - MasterClock + lineClock;
            if (end < next) next = (int)Math.Max(end, lineClock + 1);
        }
        nextEvent = next;
    }

    private void TickReference(int clocks)
    {
        if (stall != 0) { clocks += stall; stall = 0; }
        MasterClock += clocks;
        int before = lineClock;
        lineClock += clocks;
        int to = Math.Min(lineClock, ClocksPerLine);
        CheckHIrq(before, to);
        if (DramRefresh && before < RefreshClock && RefreshClock <= to) stall += RefreshClocks;
        if (before < HdmaClock && HdmaClock <= to) RunHdmaLine();
        while (lineClock >= ClocksPerLine)
        {
            lineClock -= ClocksPerLine;
            NextLine();
            to = Math.Min(lineClock, ClocksPerLine);
            CheckHIrq(-1, to);
            if (DramRefresh && RefreshClock <= to) stall += RefreshClocks;
            if (HdmaClock <= to) RunHdmaLine();
        }
    }

    private void NextLine()
    {
        Scanline++;
        Coprocessor?.RunTo(MasterClock);
        if (Scanline == LinesPerFrame) StartFrame();
        else if (Scanline == vblankLine)
        {
            inVBlank = true;
            nmiFlag = true;
            if ((nmitimen & 0x80) != 0 && ButcherCpu is not { DropNmiNow: true }) { Cpu.RaiseNmi(); NmiCount++; }
            if ((nmitimen & 0x01) != 0) RunAutoJoypad();
            Ppu.OnVBlankStart();
            Apu.RunTo(MasterClock);   // keep audio flowing even when the game leaves the ports alone
            frameReady = true;
            VBlankCount++;
        }
        else if (Scanline < vblankLine)
        {
            long t = SnesProfiler.Begin();
            Ppu.RenderLine(Scanline);
            if (t != 0) SnesProfiler.PpuTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t;
        }
        // V-IRQ alone fires at the start of the matching line.
        if ((nmitimen & 0x30) == 0x20 && Scanline == vtime) RaiseIrq();
    }

    private void StartFrame()
    {
        Scanline = 0;
        inVBlank = false;
        nmiFlag = false;
        FrameCount++;
        Ppu.BeginFrame();
        vblankLine = Ppu.VisibleHeight + 1;
        HdmaInit();
    }

    private void CheckHIrq(int fromClock, int toClock)
    {
        int mode = nmitimen & 0x30;
        if (mode is not (0x10 or 0x30)) return;
        if (mode == 0x30 && Scanline != vtime) return;
        int target = htime * 4;
        if (fromClock < target && target <= toClock) RaiseIrq();
    }

    private void RaiseIrq() { irqFlag = true; Cpu.SetIrq(true); }
    private void ClearIrq() { irqFlag = false; Cpu.SetIrq(chipIrq || butcherIrq); }
    // Butchering mode's interrupt lines
    private bool butcherIrq;
    public void ButcherGhostNmi() => Cpu.RaiseNmi();
    public void ButcherHoldIrq(bool line) { butcherIrq = line; Cpu.SetIrq(irqFlag || chipIrq || butcherIrq); }

    private void RunAutoJoypad()
    {
        autoJoy[0] = Pads[0]; autoJoy[1] = Pads[1]; autoJoy[2] = autoJoy[3] = 0;
        autoJoyBusyUntil = MasterClock + 4224;
        // The auto-read latches the pads and clocks all 16 bits out of their shift registers: a manual $4016/$4017 read
        // afterwards (no new latch) returns 1s, as on Mesen and bsnes. NHL '94's multitap probe reads $4016 right after the
        // auto-read: a 0 there marked the pad missing ($0776) and the EA logo timed out to a blank demo instead of waiting.
        joyLatch = false; serialShift[0] = serialShift[1] = 0xFFFFFFFF;
    }

    // =====================================================================================
    //  ISnesBus
    // =====================================================================================

    public void Idle() => Tick(idleClocks);   // 6; 2 in WideMess fast mode

    // The SNES CPU's current bus address, for the SA-1's bus-conflict timing.
    private uint busAddress;

    /// <summary>Butchering mode's cartridge pins on the CPU's A bus (unsafe; ROM-region reads, A0-A23, D0-D7). Null when off.</summary>
    public Butcher? ButcherCpu;

    public byte Read(uint address)
    {
        if (ButcherCpu?.CpuPins != null && IsRomRegion(address)) return ButcherCpu.CpuRead8(address, 24, ReadUnbent);
        if (ButcherCpu?.RamBusFaults != null && WramIndex(address) is int wi and >= 0) { ReadUnbent(address); return ButcherCpu.RamRead8(wi, 17, i => Wram[i & 0x1FFFF]); }   // timing as usual, the value through the bent RAM pins
        return ReadUnbent(address);
    }

    // Banks 40-7D / C0-FF, and $8000-$FFFF of the others: where cartridges answer (7E-7F are the console's own RAM).
    private static int WramIndex(uint a) { uint bank = (a >> 16) & 0xFF, off = a & 0xFFFF; if (bank == 0x7E || bank == 0x7F) return (int)((bank & 1) << 16 | off); if ((bank & 0x40) == 0 && off < 0x2000) return (int)off; return -1; }
    private static bool IsRomRegion(uint a) { uint bank = (a >> 16) & 0xFF; return bank != 0x7E && bank != 0x7F && ((bank & 0x40) != 0 || (a & 0x8000) != 0); }

    private byte ReadUnbent(uint address)
    {
        busAddress = address;
        if (FastPaths)
        {
            ref Page page = ref livePages[address >> 12];
            byte[]? data = page.Data;
            if (data != null)
            {
                // Copy before Tick: a chip running inside Tick (SA-1, Super FX) may rebuild the table.
                int index = page.Offset + (int)(address & 0xFFF);
                Tick(page.Speed);
                return mdr = data[index];
            }
        }
        uint bank = address >> 16, offset = address & 0xFFFF;
        Tick(AccessClocks(bank, offset));
        return mdr = ReadNoTick(bank, offset);
    }

    /// <summary>The BrokenDev debug port (Windows/NesEmulator/debug/port): called with the writes to $4230-$423F of the system banks (24-bit
    /// address). Null unless attached; the write still lands where it always did (nowhere on a SNES; the WideMess's reserved range).</summary>
    public System.Action<uint, byte>? DebugPortWrite;

    public void Write(uint address, byte value)
    {
        busAddress = address;
        if (FastPaths)
        {
            ref Page page = ref livePages[address >> 12];
            if (page.Writable)
            {
                byte[] data = page.Data!;
                int index = page.Offset + (int)(address & 0xFFF);
                Tick(page.Speed);
                mdr = value;
                data[index] = value;
                return;
            }
        }
        uint bank = address >> 16, offset = address & 0xFFFF;
        Tick(AccessClocks(bank, offset));
        mdr = value;
        WriteWatch?.Invoke(bank, offset, value);
        WriteNoTick(bank, offset, value);
    }

    // ---- Page table: 4KB pages over the 24-bit bus that map straight to WRAM or ROM ----
    // Everything else (I/O, SRAM, open bus) has no Data and goes through the decoding path.

    private struct Page
    {
        public byte[]? Data;
        public int Offset;
        public int Speed;
        public bool Writable;
    }

    private readonly Page[] pages = new Page[4096];
    /// <summary>The table the CPU's accesses use: <see cref="pages"/>, or <see cref="soundGuardPages"/> (the same pages at SNES speeds) while the console fast CPU's sound-port guard runs.</summary>
    private Page[] livePages = null!;   // set by BuildPageTable in the constructor

    private void BuildPageTable()
    {
        BuildPages(pages, fastCpu);
        // the console fast CPU (milestone 6) keeps a second table at SNES speeds for its sound-port guard
        if (consoleFastCpu && fastCpu) BuildPages(soundGuardPages ??= new Page[4096], false);
        livePages = soundGuard && soundGuardPages != null ? soundGuardPages : pages;
    }

    private void BuildPages(Page[] pages, bool fast)
    {
        int AccessClocks(uint bank, uint offset) => TimedAccessClocks(bank, offset, fast);
        for (int p = 0; p < pages.Length; p++)
        {
            uint bank = (uint)p >> 4, offset = (uint)(p & 15) << 12;
            ref Page page = ref pages[p];
            page = default;
            if (bank is 0x7E or 0x7F)
            {
                page = new Page { Data = Wram, Offset = (int)((bank - 0x7E) << 16 | offset), Speed = AccessClocks(bank, offset), Writable = true };
            }
            else if (IsSystemBank(bank) && offset < 0x8000)
            {
                if (offset < 0x2000) page = new Page { Data = Wram, Offset = (int)offset, Speed = AccessClocks(bank, offset), Writable = true };
            }
            else if (wramHigh != null && IsWramHighBank(bank))
            {
                page = new Page { Data = wramHigh, Offset = (int)((bank - 0x70) << 16 | offset), Speed = AccessClocks(bank, offset), Writable = true };
            }
            else if (Coprocessor != null && Coprocessor.Owns(bank, offset))
            {
                // Chip ports stay on the slow path; chip-mapped ROM (SA-1 banks) may still be direct.
                if (Coprocessor.TryMapPage(bank, offset, out var data, out int index))
                    page = new Page { Data = data, Offset = index, Speed = AccessClocks(bank, offset) };
            }
            else if (Cart.TryMapRomLinear(bank, offset, 0x1000, out int romIndex))
            {
                page = new Page { Data = Cart.Rom, Offset = romIndex, Speed = AccessClocks(bank, offset) };
            }
        }
    }

    private int AccessClocks(uint bank, uint offset) => TimedAccessClocks(bank, offset, fastCpu && !soundGuard);

    private int TimedAccessClocks(uint bank, uint offset, bool fast)
    {
        if (fast) return FastAccessClocks(bank, offset);   // WideMess fast mode (BOARD_SFC.WideMess.cs)
        if ((bank & 0x40) != 0)                           // $40-$7F, $C0-$FF
            return bank >= 0xC0 && (memsel & 1) != 0 ? 6 : 8;
        if (offset < 0x2000) return 8;
        if (offset < 0x4000) return 6;
        if (offset < 0x4200) return 12;                   // old-style joypad ports: NES speed
        if (offset < 0x6000) return 6;
        if (offset < 0x8000) return 8;
        return bank >= 0x80 && (memsel & 1) != 0 ? 6 : 8;
    }

    private static bool IsSystemBank(uint bank) => (bank & 0x40) == 0;

    private byte ReadNoTick(uint bank, uint offset)
    {
        if (bank is 0x7E or 0x7F) return Wram[(bank - 0x7E) << 16 | offset];
        if (wramHigh != null && IsWramHighBank(bank)) return wramHigh[(bank - 0x70) << 16 | offset];
        if (IsSystemBank(bank) && offset < 0x8000)
        {
            if (offset < 0x2000) return Wram[offset];
            if (offset >= 0x2100 && offset < 0x2200) return ReadBBus((byte)offset);
            if (offset is 0x4016 or 0x4017) return ReadSerialPad((int)offset - 0x4016);
            if (offset >= 0x4200 && offset < 0x4220) return ReadCpuIo(offset);
            if (offset >= 0x4300 && offset < 0x4380) return dmaRegs[offset & 0x7F];
            if (offset >= 0x4220 && offset < 0x4240 && WideMess is { Unlocked: true } wm) return wm.ReadCpu(offset);
        }
        if (Coprocessor != null && Coprocessor.Owns(bank, offset)) return Coprocessor.Read(bank, offset, MasterClock);
        return Cart.TryRead(bank, offset, out byte v) ? v : mdr;
    }

    private void WriteNoTick(uint bank, uint offset, byte value)
    {
        if (bank is 0x7E or 0x7F) { Wram[(bank - 0x7E) << 16 | offset] = value; return; }
        if (wramHigh != null && IsWramHighBank(bank)) { wramHigh[(bank - 0x70) << 16 | offset] = value; return; }
        if (IsSystemBank(bank) && offset < 0x8000)
        {
            if (offset < 0x2000) { Wram[offset] = value; return; }
            if (offset >= 0x2100 && offset < 0x2200)
            {
                byte br = (byte)offset;
                if (ButcherCpu?.VideoBusFaults != null) { var (r2, v2) = ButcherCpu.VideoBusBend(br, value, 8); br = (byte)r2; value = (byte)v2; }
                WriteBBus(br, value); return;
            }
            if (offset == 0x4016) { WriteJoyLatch(value); return; }
            if (offset >= 0x4200 && offset < 0x4220) { WriteCpuIo(offset, value); return; }
            if (offset >= 0x4300 && offset < 0x4380) { dmaRegs[offset & 0x7F] = value; return; }
            if (offset >= 0x4220 && offset < 0x4240)
            {
                // the BrokenDev debug port ($4230-$423F, milestone D7): it only listens, the write goes on exactly as before (null when off)
                if (DebugPortWrite != null && offset >= 0x4230) DebugPortWrite(bank << 16 | offset, value);
                if (WideMess != null && WideMess.WriteCpu(offset, value)) return;
            }
        }
        if (Coprocessor != null && Coprocessor.Owns(bank, offset)) { Coprocessor.Write(bank, offset, value, MasterClock); return; }
        Cart.Write(bank, offset, value);
    }

    // ---- B-bus ($2100-$21FF) ----

    private byte ReadBBus(byte reg)
    {
        if (reg < 0x40) { int v = Ppu.ReadRegister(reg); return v < 0 ? mdr : (byte)v; }
        if (reg < 0x80) { if (consoleFastCpu) SoundPortAccess(); Apu.RunTo(MasterClock); return Apu.ReadPort(reg & 3); }
        if (reg == 0x80) return ReadWramPort();
        if (reg >= WmsExtension.FirstBBus && WideMess is { Unlocked: true } wm) return wm.ReadB(reg, mdr);
        return mdr;
    }

    // DMA and HDMA writes to the B-bus, visible to WriteWatch like CPU writes (timing fingerprints).
    private void DmaWriteBBus(byte reg, byte value) { WriteWatch?.Invoke(0, 0x2100u | reg, value); WriteBBus(reg, value); }

    private void WriteBBus(byte reg, byte value)
    {
        if (reg < 0x40) { Ppu.WriteRegister(reg, value); return; }
        if (reg < 0x80) { if (consoleFastCpu) SoundPortAccess(); Apu.RunTo(MasterClock); Apu.WritePort(reg & 3, value); return; }
        switch (reg)
        {
            // the port's address: 17 bits ($2183 bit 0), or 20 bits ($2183 bits 0-3) on an unlocked WideMess with the WideMess map (wramPortMask)
            case 0x80: WriteWramPort(value); break;
            case 0x81: wramPortAddress = (wramPortAddress & ~0xFFu) | value; break;
            case 0x82: wramPortAddress = (wramPortAddress & ~0xFF00u) | (uint)value << 8; break;
            case 0x83: wramPortAddress = (wramPortAddress & 0x0FFFF) | ((uint)value << 16 & wramPortMask); break;
            default: if (reg >= WmsExtension.FirstBBus) WideMess?.WriteB(reg, value); break;
        }
    }

    // ---- CPU I/O ----

    private byte ReadCpuIo(uint offset)
    {
        switch (offset)
        {
            case 0x4210: { byte v = (byte)((nmiFlag ? 0x80 : 0) | (mdr & 0x70) | 0x02); nmiFlag = false; return v; }
            case 0x4211: { byte v = (byte)((irqFlag ? 0x80 : 0) | (mdr & 0x7F)); ClearIrq(); return v; }
            case 0x4212:
            {
                bool hblank = lineClock < 4 || lineClock >= 274 * 4;
                bool joyBusy = MasterClock < autoJoyBusyUntil;
                return (byte)((inVBlank ? 0x80 : 0) | (hblank ? 0x40 : 0) | (joyBusy ? 0x01 : 0) | (mdr & 0x3E));
            }
            case 0x4213: return wrio;
            case 0x4214: return (byte)rddiv;
            case 0x4215: return (byte)(rddiv >> 8);
            case 0x4216: return (byte)rdmpy;
            case 0x4217: return (byte)(rdmpy >> 8);
        }
        if (offset >= 0x4218) { ushort w = autoJoy[(offset - 0x4218) >> 1]; return (offset & 1) == 0 ? (byte)w : (byte)(w >> 8); }
        return mdr;
    }

    private void WriteCpuIo(uint offset, byte value)
    {
        switch (offset)
        {
            case 0x4200:
            {
                bool nmiWasOff = (nmitimen & 0x80) == 0;
                nmitimen = value;
                if (nmiWasOff && (value & 0x80) != 0 && nmiFlag) Cpu.RaiseNmiAfterNext();   // enabling mid-vblank fires after the next instruction
                if ((value & 0x30) == 0) { ClearIrq(); }
                UpdateNextEvent();
                break;
            }
            case 0x4201: wrio = value; break;
            case 0x4202: wrmpya = value; break;
            case 0x4203: wrmpyb = value; rdmpy = (ushort)(wrmpya * value); rddiv = value; break;
            case 0x4204: wrdiv = (ushort)((wrdiv & 0xFF00) | value); break;
            case 0x4205: wrdiv = (ushort)((wrdiv & 0x00FF) | value << 8); break;
            case 0x4206:
                if (value == 0) { rddiv = 0xFFFF; rdmpy = wrdiv; }
                else { rddiv = (ushort)(wrdiv / value); rdmpy = (ushort)(wrdiv % value); }
                break;
            case 0x4207: htime = (ushort)((htime & 0x100) | value); UpdateNextEvent(); break;
            case 0x4208: htime = (ushort)((htime & 0x0FF) | (value & 1) << 8); UpdateNextEvent(); break;
            case 0x4209: vtime = (ushort)((vtime & 0x100) | value); UpdateNextEvent(); break;
            case 0x420A: vtime = (ushort)((vtime & 0x0FF) | (value & 1) << 8); UpdateNextEvent(); break;
            case 0x420B: RunDma(value); break;
            case 0x420C:
                hdmaen = value;
                hdmaenLog[hdmaenLogPos++ & 7] = (FrameCount, Scanline, lineClock, value);   // diagnostics
                break;
            case 0x420D:
                if (((memsel ^ value) & 1) != 0) { memsel = value; BuildPageTable(); }   // FastROM changes page speeds
                memsel = value;
                break;
        }
    }

    // ---- Controllers ----

    private void WriteJoyLatch(byte value)
    {
        bool latch = (value & 1) != 0;
        if (latch) { serialShift[0] = Pads[0]; serialShift[1] = Pads[1]; }
        joyLatch = latch;
    }

    private byte ReadSerialPad(int port)
    {
        if (joyLatch) serialShift[port] = Pads[port];
        byte bit = (byte)((serialShift[port] >> 15) & 1);
        serialShift[port] = (serialShift[port] << 1) | 1;   // reads past 16 bits return 1
        return (byte)((mdr & 0xFC) | bit);
    }

    // ---- General-purpose DMA ----

    private static readonly int[][] DmaPatterns =
    {
        new[] { 0 }, new[] { 0, 1 }, new[] { 0, 0 }, new[] { 0, 0, 1, 1 },
        new[] { 0, 1, 2, 3 }, new[] { 0, 1, 0, 1 }, new[] { 0, 0 }, new[] { 0, 0, 1, 1 },
    };

    // HDMA's table and data reads through Butchering mode's DMA pins (the same source bus as general DMA).
    private byte HdmaRead(uint bank, uint offset) => ButcherCpu?.Dma != null ? ButcherCpu.DmaRead8(bank << 16 | (offset & 0xFFFF), x => ReadNoTick(x >> 16, x & 0xFFFF)) : ReadNoTick(bank, offset);

    // A DMA cannot start another: on hardware the A-bus I/O registers ($420B among them) are not reachable by the DMA
    // itself. Only a corrupted transfer (Butchering mode's CPU pins) aims one at $420B - without this guard each nested
    // start recursed until the stack overflowed and took the whole app down.
    private bool dmaRunning;

    private void RunDma(byte channels)
    {
        if (channels == 0 || dmaRunning) return;
        dmaRunning = true;
        bool nmiBefore = Cpu.NmiPendingNow;
        try { RunDmaChannels(channels); } finally { dmaRunning = false; }
        if (!nmiBefore) Cpu.DeferNmiOneInstruction();
    }

    private void RunDmaChannels(byte channels)
    {
        Tick(8);
        var tap = DebugTap;   // a debugger watch sees every DMA byte (null when none is set)
        for (int ch = 0; ch < 8; ch++)
        {
            if ((channels & (1 << ch)) == 0) continue;
            int r = ch << 4;
            byte dmap = dmaRegs[r], bbad = dmaRegs[r + 1];
            ushort aAddr = (ushort)(dmaRegs[r + 2] | dmaRegs[r + 3] << 8);
            byte aBank = dmaRegs[r + 4];
            int count = dmaRegs[r + 5] | dmaRegs[r + 6] << 8;
            if (count == 0) count = 0x10000;
            bool toA = (dmap & 0x80) != 0;
            int step = (dmap & 0x08) != 0 ? 0 : (dmap & 0x10) != 0 ? -1 : 1;
            var pattern = DmaPatterns[dmap & 7];

            Tick(8);
            for (int n = 0; count > 0; n++, count--)
            {
                byte bReg = (byte)(bbad + pattern[n % pattern.Length]);
                if (tap != null) DebugDmaByte(toA, aBank, aAddr, bReg, ch, SnesBusSource.Dma);
                else if (toA) WriteNoTick(aBank, aAddr, ReadBBus(bReg));
                else DmaWriteBBus(bReg, ButcherCpu?.Dma != null ? ButcherCpu.DmaRead8((uint)(aBank << 16 | aAddr), x => ReadNoTick(x >> 16, x & 0xFFFF)) : ReadNoTick(aBank, aAddr));
                aAddr = (ushort)(aAddr + step);
                Tick(dmaByteClocks);   // 8; 4 with WideMess fast DMA
            }
            dmaRegs[r + 2] = (byte)aAddr; dmaRegs[r + 3] = (byte)(aAddr >> 8);
            dmaRegs[r + 5] = 0; dmaRegs[r + 6] = 0;
        }
    }

    // ---- HDMA: per-line register streams (gradients, wavy scroll, windows...) ----
    // The reload/advance sequence follows bsnes/higan's approach (from memory); see THIRD_PARTY_NOTICES.md.
    // Channel registers reused from DMA: $43x8/9 = table address (A2A), $43xA = line counter,
    // $43x5/6 + $43x7 = indirect data address.

    private readonly bool[] hdmaDone = new bool[8], hdmaDoTransfer = new bool[8];
    private readonly int[] hdmaBytes = new int[8], hdmaBytesLastFrame = new int[8];   // diagnostics
    private readonly (long frame, int line, int clock, byte value)[] hdmaenLog = new (long, int, int, byte)[8];
    private int hdmaenLogPos;

    /// <summary>Diagnostics: the enabled HDMA channels and what each one writes.</summary>
    public string DescribeHdma()
    {
        var sb = new System.Text.StringBuilder($"HDMAEN={hdmaen:X2}");
        sb.Append(" recent $420C writes:");
        for (int k = 0; k < 8; k++)
        {
            var e = hdmaenLog[(hdmaenLogPos + k) & 7];
            if (e.frame != 0 || e.value != 0) sb.Append($" [f{e.frame} L{e.line} c{e.clock} ={e.value:X2}]");
        }
        for (int ch = 0; ch < 8; ch++)
        {
            if ((hdmaen & (1 << ch)) == 0) continue;
            int r = ch << 4;
            sb.Append($" | ch{ch}: DMAP={dmaRegs[r]:X2} -> $21{dmaRegs[r + 1]:X2} table=${dmaRegs[r + 4]:X2}:{dmaRegs[r + 3]:X2}{dmaRegs[r + 2]:X2}");
            if ((dmaRegs[r] & 0x40) != 0) sb.Append($" indirect bank ${dmaRegs[r + 7]:X2}");
            sb.Append($" [done={hdmaDone[ch]} nltr={dmaRegs[r + 0xA]:X2} a2a={dmaRegs[r + 9]:X2}{dmaRegs[r + 8]:X2} bytesLastFrame={hdmaBytesLastFrame[ch]}]");
        }
        return sb.ToString();
    }

    private void HdmaInit()
    {
        Array.Copy(hdmaBytes, hdmaBytesLastFrame, 8);
        Array.Clear(hdmaBytes);
        for (int ch = 0; ch < 8; ch++)
        {
            // Every channel is re-armed at line 0, enabled or not. A channel the game enables later in
            // the frame then runs from whatever table address and line counter it holds; games write
            // those directly for a mid-frame start (Super Ghouls 'n Ghosts does at line 38).
            hdmaDone[ch] = false; hdmaDoTransfer[ch] = false;
            if ((hdmaen & (1 << ch)) == 0) continue;
            int r = ch << 4;
            dmaRegs[r + 8] = dmaRegs[r + 2]; dmaRegs[r + 9] = dmaRegs[r + 3];
            dmaRegs[r + 0xA] = 0;
            HdmaReload(ch, fetchCharged: false);
        }
    }

    /// <summary>
    /// When the line counter's low 7 bits run out, fetch the next table entry. <paramref name="fetchCharged"/>: the caller already paid the
    /// 8 clocks of the table byte fetch (every line does, see <see cref="RunHdmaLine"/>); HDMA init has not.
    /// </summary>
    private void HdmaReload(int ch, bool fetchCharged)
    {
        int r = ch << 4;
        if ((dmaRegs[r + 0xA] & 0x7F) != 0) return;
        byte bank = dmaRegs[r + 4];
        ushort a2a = (ushort)(dmaRegs[r + 8] | dmaRegs[r + 9] << 8);
        byte count = HdmaRead(bank, a2a++);
        DebugTap?.OnRead((uint)bank << 16 | (ushort)(a2a - 1), count, SnesBusSource.Hdma, ch);   // a debugger watch sees the table fetches
        dmaRegs[r + 0xA] = count;
        hdmaDone[ch] = count == 0;
        hdmaDoTransfer[ch] = !hdmaDone[ch];
        if (!fetchCharged) stall += 8;
        if ((dmaRegs[r] & 0x40) != 0 && !hdmaDone[ch])
        {
            dmaRegs[r + 5] = HdmaRead(bank, a2a++);
            dmaRegs[r + 6] = HdmaRead(bank, a2a++);
            if (DebugTap is { } t) { t.OnRead((uint)bank << 16 | (ushort)(a2a - 2), dmaRegs[r + 5], SnesBusSource.Hdma, ch); t.OnRead((uint)bank << 16 | (ushort)(a2a - 1), dmaRegs[r + 6], SnesBusSource.Hdma, ch); }
            stall += 16;
        }
        dmaRegs[r + 8] = (byte)a2a; dmaRegs[r + 9] = (byte)(a2a >> 8);
    }

    private void RunHdmaLine()
    {
        if (hdmaen == 0 || Scanline >= vblankLine) return;
        stall += 18;
        var tap = DebugTap;   // a debugger watch sees every HDMA byte (null when none is set)
        for (int ch = 0; ch < 8; ch++)
        {
            if ((hdmaen & (1 << ch)) == 0 || hdmaDone[ch]) continue;
            int r = ch << 4;
            byte dmap = dmaRegs[r], bbad = dmaRegs[r + 1];
            if (hdmaDoTransfer[ch])
            {
                bool indirect = (dmap & 0x40) != 0, toA = (dmap & 0x80) != 0;
                int lo = indirect ? r + 5 : r + 8;   // address register that advances
                byte bank = indirect ? dmaRegs[r + 7] : dmaRegs[r + 4];
                foreach (int offset in DmaPatterns[dmap & 7])
                {
                    ushort addr = (ushort)(dmaRegs[lo] | dmaRegs[lo + 1] << 8);
                    byte bReg = (byte)(bbad + offset);
                    if (tap != null) DebugDmaByte(toA, bank, addr, bReg, ch, SnesBusSource.Hdma);
                    else if (toA) WriteNoTick(bank, addr, ReadBBus(bReg));
                    else DmaWriteBBus(bReg, HdmaRead(bank, addr));
                    addr++;
                    dmaRegs[lo] = (byte)addr; dmaRegs[lo + 1] = (byte)(addr >> 8);
                    stall += 8;
                    hdmaBytes[ch]++;
                }
            }
            dmaRegs[r + 0xA]--;
            hdmaDoTransfer[ch] = (dmaRegs[r + 0xA] & 0x80) != 0;   // repeat mode transfers every line
            // Every active channel reads the next table byte on every line (8 clocks), whether or not the counter ran out: the byte is
            // kept only on a reload. Charging it only on reloads gave the CPU 8 clocks per channel per line too many (5 channels: ~3% of
            // the CPU), measured against Mesen with Workshop --snes-timing-test (hdma1-long / hdma5-long / hdma5-repeat).
            stall += 8;
            HdmaReload(ch, fetchCharged: true);
        }
    }
}

/// <summary>SNES pad bits in serial (shift-out) order, as stored in <see cref="BOARD_SFC.Pads"/>.</summary>
[Flags]
public enum SnesButtons : ushort
{
    None = 0,
    R = 1 << 4, L = 1 << 5, X = 1 << 6, A = 1 << 7,
    Right = 1 << 8, Left = 1 << 9, Down = 1 << 10, Up = 1 << 11,
    Start = 1 << 12, Select = 1 << 13, Y = 1 << 14, B = 1 << 15,
}
