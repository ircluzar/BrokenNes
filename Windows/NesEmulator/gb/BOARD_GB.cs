using System;
using System.IO;
using System.Text;

namespace NesEmulator.Gb;

/// <summary>Joypad bits for <see cref="BOARD_GB.Buttons"/>.</summary>
[Flags]
public enum GbButtons : byte { Right = 1, Left = 2, Up = 4, Down = 8, A = 16, B = 32, Select = 64, Start = 128 }

/// <summary>
/// The Game Boy / Game Boy Color mainboard: memory map, timer, interrupt controller, joypad, serial port,
/// OAM DMA and (CGB) WRAM banking, double speed and VRAM DMA. Owns the CPU, PPU, APU and cartridge; every CPU
/// memory access advances the whole machine by one M-cycle before it happens.
///
/// No boot ROM is used or needed: the machine starts in the documented post-boot state, like skipping the logo.
/// </summary>
public sealed class BOARD_GB : IGbCpuBus
{
    public const double DmgFps = 4194304.0 / 70224;   // ~59.73

    public readonly GbModel Model;
    public readonly GbCartridge Cart;
    /// <summary>The CPU running the game: CPU_GB unless a factory supplied another <see cref="IGbCpu"/>.</summary>
    public IGbCpu Core { get; private set; }
    /// <summary>The SM83 (throws if a foreign CPU was plugged in - use <see cref="Core"/> then).</summary>
    public CPU_GB Cpu => (CPU_GB)Core;
    /// <summary>CPU clock relative to the Game Boy's (1 = stock). Above 1 the CPU and its on-die timer, serial port
    /// and OAM DMA get more cycles per frame; the PPU, APU and cartridge clock keep Game Boy time.</summary>
    public double CpuClockFactor { get; set; } = 1.0;
    private double dotAcc;
    public readonly PPU_GB Ppu;
    /// <summary>The sound chip: APU_GB unless a factory supplied another <see cref="IGbApu"/> (cross-console bridges).</summary>
    public IGbApu Apu { get; private set; }

    /// <summary>Hot-swap the CPU mid-game (BrokenNes 2 core swapping): memory, video and sound carry on; the new CPU runs
    /// from its own state (a CPU swapped out earlier resumes where it stopped).</summary>
    public void SwapCpu(IGbCpu cpu) => Core = cpu;

    /// <summary>Hot-swap the sound chip mid-game; the caller carries the channel state over (SaveState / LoadState).</summary>
    public void SwapApu(IGbApu apu) => Apu = apu;
    /// <summary>Game Boy Color hardware running a Game Boy Color game (full colour mode).</summary>
    public bool CgbMode => Model == GbModel.Cgb && Cart.SupportsCgb;

    private readonly byte[] wram;
    private readonly byte[] hram = new byte[0x7F];
    /// <summary>The work RAM (8 KB; 32 KB on a Color) and the high RAM, for tools that read or write the machine's memory (the corruption domains).</summary>
    public byte[] Wram => wram;
    public byte[] Hram => hram;
    private byte ie, iflag = 0xE1;
    private int wramBank = 1;

    public GbButtons Buttons;
    private byte joypSelect = 0x30;
    private byte lastJoypLines = 0x0F;

    /// <summary>Everything the game sent out of the serial port (Blargg's tests print their results here).</summary>
    public readonly StringBuilder SerialOut = new();

    /// <summary>Called before each instruction with the PC it is about to execute (test runners, tracers).</summary>
    public Action<ushort>? InstructionHook;

    public long CycleCount { get; private set; }      // M-cycles since power-on
    public bool DoubleSpeed { get; private set; }

    public BOARD_GB(GbCartridge cart, GbModel model) : this(cart, model, null) { }

    public BOARD_GB(GbCartridge cart, GbModel model, Func<GbModel, IGbApu>? apuFactory) : this(cart, model, apuFactory, null) { }

    /// <summary><paramref name="apuFactory"/>: build the sound chip (null = the stock APU_GB).</summary>
    /// <summary><paramref name="cpuFactory"/>: build the CPU on this board (null = the stock CPU_GB).</summary>
    public BOARD_GB(GbCartridge cart, GbModel model, Func<GbModel, IGbApu>? apuFactory, Func<IGbCpuBus, IGbCpu>? cpuFactory)
    {
        Model = model;
        Cart = cart;
        wram = new byte[model == GbModel.Cgb ? 0x8000 : 0x2000];
        Core = cpuFactory?.Invoke(this) ?? new CPU_GB(this);
        Ppu = new PPU_GB(model);
        Apu = apuFactory?.Invoke(model) ?? new APU_GB(model);
        Ppu.RequestInterrupt = bit =>
        {
            if (bit == 0 && Butcher is { DropNmiNow: true }) return;   // Butchering mode: a dropped vertical-blank interrupt
            byte mask = (byte)(1 << bit);
            iflag |= mask; irqNew |= mask;
            if (Ppu.InterruptLate) irqLate |= mask;
        };
        Ppu.HBlankStarted = () => { if (hdmaActive) hdmaRequest = true; };
        Reset();
    }

    public void Reset()
    {
        bool cgbGame = Cart.SupportsCgb;
        Core.ResetPostBoot(Model, cgbGame);
        Ppu.CompatMode = Model == GbModel.Cgb && !cgbGame;
        Ppu.ResetPostBoot();
        if (Model == GbModel.Dmg && Cart.Rom.Length >= 0x134) Ppu.LoadBootLogo(Cart.Rom.AsSpan(0x104, 48));
        if (Ppu.CompatMode) GbCompatPalettes.Apply(Ppu, Cart);
        Apu.ResetPostBoot();
        Array.Clear(wram); Array.Clear(hram); Array.Clear(Ppu.OamHigh);
        ie = 0; iflag = 0xE1; wramBank = 1; joypSelect = 0x00;
        divCounter = Model == GbModel.Cgb ? (ushort)0x1EA0 : (ushort)0xABC8;
        tima = 0; tma = 0; tac = 0xF8; timaState = 0;
        sb = 0; sc = 0x7E; serialBits = 0; serialCounter = 0;
        dmaRunning = false; dmaPos = DmaIdle; dmaStartPos = 0; dmaReg = 0xFF; dmaHeld = false; dmaHalted = 0; dmaAwake = 2;
        hdmaActive = false; hdmaRequest = false; hdmaBlocks = 0; hdmaSrc = 0; hdmaDst = 0;
        key1 = 0; DoubleSpeed = false;
        CycleCount = 0; clockAccumulator = 0;
        SerialOut.Clear();
    }

    // =================================================================================== frame loop
    public long FrameCount => Ppu.FrameCount;

    /// <summary>Run until the PPU finishes a frame (a blank frame's worth of time when the LCD is off).</summary>
    public void RunFrame()
    {
        long target = Ppu.FrameCount + 1;
        int guard = 0;
        while (Ppu.FrameCount < target && guard++ < 2_000_000) StepInstruction();
        RunFrameEndHousekeeping();
    }

    /// <summary>Per-frame bookkeeping RunFrame does after the frame (the cartridge clock); callers that step the board
    /// themselves (StepInstruction) call it once per frame.</summary>
    public void RunFrameEndHousekeeping() { Cart.AdvanceClock(clockAccumulator); clockAccumulator = 0; }

    public void StepInstruction()
    {
        if (Core.Stopped)
        {
            // STOP: the system clock halts until a button is pressed. Keep the frame cadence going for the frontend.
            if ((byte)Buttons != 0) Core.Wake();
            else { Idle(); return; }
        }
        InstructionHook?.Invoke(Core.PC);
        DebugHook?.BeforeInstruction();
        Core.Step();
    }

    // ---- the debugger (Windows/NesEmulator/debug); each null unless a debugger armed it ----
    /// <summary>Called before every CPU step (instruction, interrupt dispatch or halted cycle).</summary>
    public IGbInstructionHook? DebugHook;
    /// <summary>Every OAM DMA and VRAM DMA byte (the CPU's own accesses are watched through a bus interposed in front of the CPU, <see cref="CPU_GB.DebugInterpose"/>).</summary>
    public IGbBusDebugTap? DebugTap;
    /// <summary>The work RAM bank at $D000-$DFFF (1-7; 1 on a monochrome Game Boy).</summary>
    public int DebugWramBank => wramBank;
    /// <summary>IE and IF as the CPU sees them.</summary>
    public byte DebugIe => ie;
    public byte DebugIf => (byte)(iflag | 0xE0);
    /// <summary>For the hardware checks (D4): an OAM DMA is copying (the CPU may only use HRAM), KEY1's armed speed switch, JOYP's select bits.</summary>
    public bool DebugOamDmaActive => dmaPos < 0xA0;
    public byte DebugKey1 => key1;
    public byte DebugJoypSelect => joypSelect;

    // =================================================================================== one M-cycle
    private int clockAccumulator;
    // PPU interrupts raised during the current M-cycle land after the CPU's bus access in that cycle (a read of
    // IF does not see them yet, a write to IF does not clear them); the "late" ones also land after the point
    // where a halted CPU samples IF, so they wake it one M-cycle later. Dispatch after the cycle sees all of them.
    private byte irqNew, irqLate;

    private void Cycle()
    {
        CycleCount++;
        irqNew = 0; irqLate = 0;
        int dots = DoubleSpeed ? 2 : 4;
        if (CpuClockFactor != 1.0) { dotAcc += dots / CpuClockFactor; dots = (int)dotAcc; dotAcc -= dots; }
        clockAccumulator += dots;

        TickTimer();
        TickSerial();
        TickOamDma();
        Ppu.Tick(dots);
        Apu.Tick(dots);
    }

    // IGbCpuBus -----------------------------------------------------------------------------
    public byte Read(ushort address)
    {
        if (hdmaRequest) RunHdmaBlock();
        Cycle();
        return ReadBus(address, cpu: true);
    }

    public void Write(ushort address, byte value)
    {
        if (hdmaRequest) RunHdmaBlock();
        Cycle();
        WriteBus(address, value);
    }

    public void Idle()
    {
        if (hdmaRequest) RunHdmaBlock();
        Cycle();
    }

    public byte PendingInterrupts => (byte)(ie & iflag & ~(Core.Halted ? irqLate : 0) & 0x1F);
    public void AcknowledgeInterrupt(int bit) => iflag &= (byte)~(1 << bit);

    public bool Stop()
    {
        divCounter = 0;   // STOP resets DIV
        if (Model == GbModel.Cgb && (key1 & 1) != 0)
        {
            DoubleSpeed = !DoubleSpeed;
            key1 = 0;
            // The switch stalls the CPU for ~2050 M-cycles, and an OAM DMA transfer stands still with it, with the same lag as
            // for HALT: it moves for two M-cycles after the STOP opcode fetch (the operand fetch and one more) and again from
            // the second M-cycle after the stall. (gambatte oamdmasrcC0_speedchange_readC000: the read right after the switch
            // conflicts with byte $11; oamdma_late_speedchange_stat_1 / _2: a transfer two cycles from its end at STOP does end.)
            dmaStalled = true; dmaHalted = 1; dmaAwake = 0;
            for (int i = 0; i < 2050; i++) Cycle();
            dmaStalled = false;
            return true;
        }
        return false;
    }

    // =================================================================================== memory map
    /// <summary>Read without side effects or time (debuggers, test runners).</summary>
    public byte Peek(ushort a) => ReadBus(a, cpu: false);
    /// <summary>A CPU write that takes no time (the gnuboy dispatch option on CPU_GB: <see cref="CPU_GB.FreeDispatch"/>).</summary>
    public void WriteUntimed(ushort a, byte v) => WriteBus(a, v);

    private byte ReadBus(ushort a, bool cpu)
    {
        if (cpu && dmaPos < 0xA0 && a < 0xFE00 && DmaConflict(a)) return DmaConflictRead(a);
        switch (a >> 12)
        {
            case 0x0: case 0x1: case 0x2: case 0x3: case 0x4: case 0x5: case 0x6: case 0x7:
                return Butcher?.CpuPins != null && cpu ? Butcher.CpuRead8(a, 15, x => Cart.ReadRom((ushort)x)) : Cart.ReadRom(a);
            case 0x8: case 0x9: return Ppu.ReadVram(a);
            case 0xA: case 0xB: return Cart.ReadRam(a);
            case 0xC: return Butcher?.RamBusFaults != null && cpu ? Butcher.RamRead8(a & 0x0FFF, 13, i => wram[(i & 0x1000) != 0 ? (wramBank << 12) | (i & 0x0FFF) : i & 0x0FFF]) : wram[a & 0x0FFF];
            case 0xD: return Butcher?.RamBusFaults != null && cpu ? Butcher.RamRead8(0x1000 | (a & 0x0FFF), 13, i => wram[(i & 0x1000) != 0 ? (wramBank << 12) | (i & 0x0FFF) : i & 0x0FFF]) : wram[(wramBank << 12) | (a & 0x0FFF)];
            case 0xE: return wram[a & 0x0FFF];
            default:
                if (a < 0xFE00) return wram[(wramBank << 12) | (a & 0x0FFF)];
                if (a < 0xFF00) return dmaPos < 0xA0 && cpu ? (byte)0xFF : Ppu.ReadOam(a);
                if (a >= 0xFF80 && a < 0xFFFF) return hram[a - 0xFF80];
                if (a == 0xFFFF) return ie;
                return ReadIo(a & 0xFF);
        }
    }

    private void WriteBus(ushort a, byte v)
    {
        if (dmaPos < 0xA0 && a < 0xFE00 && DmaConflict(a)) { DmaConflictWrite(a, v); return; }
        switch (a >> 12)
        {
            case 0x0: case 0x1: case 0x2: case 0x3: case 0x4: case 0x5: case 0x6: case 0x7:
                if (Butcher?.CpuPins != null) Butcher.CpuWrite8(a, v, 15, (x, y) => Cart.WriteRom((ushort)x, y)); else Cart.WriteRom(a, v);
                return;
            case 0x8: case 0x9: Ppu.WriteVram(a, v); return;
            case 0xA: case 0xB: Cart.WriteRam(a, v); return;
            case 0xC: wram[a & 0x0FFF] = v; return;
            case 0xD: wram[(wramBank << 12) | (a & 0x0FFF)] = v; return;
            case 0xE: wram[a & 0x0FFF] = v; return;
            default:
                if (a < 0xFE00) { wram[(wramBank << 12) | (a & 0x0FFF)] = v; return; }
                if (a < 0xFF00) { if (dmaPos >= 0xA0) Ppu.WriteOam(a, v); return; }
                if (a >= 0xFF80 && a < 0xFFFF) { hram[a - 0xFF80] = v; return; }
                if (a == 0xFFFF) { ie = v; return; }
                WriteIo(a & 0xFF, v); return;
        }
    }

    private byte ReadIo(int r)
    {
        switch (r)
        {
            case 0x00: return ReadJoypad();
            case 0x01: return sb;
            case 0x02: return (byte)(sc | (Model == GbModel.Cgb ? 0x7C : 0x7E));
            case 0x04: return (byte)(divCounter >> 8);
            case 0x05: return tima;
            case 0x06: return tma;
            case 0x07: return (byte)(tac | 0xF8);
            case 0x0F: return (byte)(iflag & ~irqNew | 0xE0);
            case 0x46: return dmaReg;
            case 0x4D: return Model == GbModel.Cgb ? (byte)(0x7E | (DoubleSpeed ? 0x80 : 0) | (key1 & 1)) : (byte)0xFF;
            case 0x55: return Model == GbModel.Cgb ? (byte)((hdmaActive ? 0 : 0x80) | ((hdmaBlocks - 1) & 0x7F)) : (byte)0xFF;
            case 0x70: return Model == GbModel.Cgb ? (byte)(0xF8 | wramBank) : (byte)0xFF;
        }
        if (r >= 0x10 && r <= 0x3F) return Apu.ReadRegister(r);
        if (r >= 0x40 && r <= 0x4B || r == 0x4F || r >= 0x68 && r <= 0x6C) return Ppu.ReadRegister(r);
        return 0xFF;
    }

    private void WriteIo(int r, byte v)
    {
        switch (r)
        {
            case 0x00: joypSelect = (byte)(v & 0x30); UpdateJoypadIrq(); return;
            case 0x01: sb = v; return;
            case 0x02: sc = (byte)(v & (Model == GbModel.Cgb ? 0x83 : 0x81)); if ((sc & 0x81) == 0x81) { serialBits = 8; serialCounter = 0; } return;
            case 0x04: SetDiv(0); return;
            case 0x05:
                if (timaState == 2) return;            // the reload cycle wins over a TIMA write
                if (timaState == 1) timaState = 0;     // writing during the overflow cycle cancels the reload
                tima = v; return;
            case 0x06: tma = v; if (timaState == 2) tima = v; return;
            case 0x07:
            {
                bool before = TimerInput();
                tac = (byte)(v & 7);
                if (before && !TimerInput()) IncrementTima();
                return;
            }
            case 0x0F: iflag = (byte)(v & 0x1F | irqNew); return;
            case 0x46: dmaReg = v; dmaStartPos = (dmaPos + 2) & 0xFF; dmaRunning = true; dmaHeld = false; dmaHalted = 0; dmaAwake = 2; return;
            case 0x4D: if (Model == GbModel.Cgb) key1 = (byte)(v & 1); return;
            case 0x51: hdmaSrc = (ushort)((hdmaSrc & 0x00F0) | v << 8); return;
            case 0x52: hdmaSrc = (ushort)((hdmaSrc & 0xFF00) | (v & 0xF0)); return;
            case 0x53: hdmaDst = (ushort)((hdmaDst & 0x00F0) | (v & 0x1F) << 8); return;
            case 0x54: hdmaDst = (ushort)((hdmaDst & 0x1F00) | (v & 0xF0)); return;
            case 0x55: if (Model == GbModel.Cgb) StartVramDma(v); return;
            case 0x70: if (Model == GbModel.Cgb) { wramBank = v & 7; if (wramBank == 0) wramBank = 1; } return;
        }
        if (r >= 0x10 && r <= 0x3F)
        {
            if (Butcher?.SoundBus != null) { var (r2, v2) = Butcher.SoundBusBend(r - 0x10, v, 6); if (r2 + 0x10 <= 0x3F) r = r2 + 0x10; v = v2; }
            if (Butcher is { SoundActive: true } bs) v = bs.FilterApuWrite((ushort)r, v);
            Apu.WriteRegister(r, v); return;
        }
        if (r >= 0x40 && r <= 0x4B && Butcher?.VideoBusFaults != null) { var (r2, v2) = Butcher.VideoBusBend(r - 0x40, v, 4); if (r2 <= 0x0B) r = r2 + 0x40; v = (byte)v2; }
        if (r >= 0x40 && r <= 0x4B || r == 0x4F || r >= 0x68 && r <= 0x6C) Ppu.WriteRegister(r, v);
    }

    // =================================================================================== joypad
    private byte ReadJoypad()
    {
        byte lines = JoypadLines();
        return (byte)(0xC0 | joypSelect | lines);
    }

    private byte JoypadLines()
    {
        int b = (byte)Buttons, lines = 0x0F;
        if ((joypSelect & 0x10) == 0) lines &= ~(b & 0x0F);          // direction keys
        if ((joypSelect & 0x20) == 0) lines &= ~(b >> 4 & 0x0F);      // action buttons
        return (byte)lines;
    }

    /// <summary>A line going low raises the joypad interrupt. Call after changing <see cref="Buttons"/>.</summary>
    public void UpdateJoypadIrq()
    {
        byte lines = JoypadLines();
        if ((lastJoypLines & ~lines & 0x0F) != 0) iflag |= 0x10;
        lastJoypLines = lines;
    }

    // =================================================================================== timer
    private ushort divCounter;        // the 16-bit counter whose upper byte is DIV
    private byte tima, tma, tac;
    private int timaState;            // 0 normal, 1 overflowed (reads 00, reload next cycle), 2 reload cycle

    private int TimerBit => (tac & 3) switch { 0 => 9, 1 => 3, 2 => 5, _ => 7 };
    private bool TimerInput() => (tac & 4) != 0 && (divCounter >> TimerBit & 1) != 0;
    private int ApuBit => DoubleSpeed ? 13 : 12;

    private void TickTimer()
    {
        if (timaState == 1) { tima = tma; iflag |= 0x04; timaState = 2; }
        else if (timaState == 2) timaState = 0;
        SetDiv((ushort)(divCounter + 4));
    }

    private void SetDiv(ushort value)
    {
        bool before = TimerInput();
        bool apuBefore = (divCounter >> ApuBit & 1) != 0;
        divCounter = value;
        if (before && !TimerInput()) IncrementTima();
        if (apuBefore && (divCounter >> ApuBit & 1) == 0) Apu.FrameSequencerStep();
    }

    private void IncrementTima()
    {
        tima++;
        if (tima == 0) timaState = 1;
    }

    // =================================================================================== serial
    private byte sb, sc;
    private int serialBits, serialCounter;

    /// <summary>Butchering mode's link-port noise: a byte arrives as if a partner had sent it (a transfer in progress, even on the external clock, finishes).</summary>
    public void ButcherSerial(byte v)
    {
        sb = v;
        if ((sc & 0x80) != 0) { sc &= 0x7F; serialBits = 0; serialCounter = 0; iflag |= 0x08; }
    }

    private void TickSerial()
    {
        if (serialBits == 0 || (sc & 1) == 0) return;       // external clock with no partner never finishes
        int cyclesPerBit = (sc & 2) != 0 && Model == GbModel.Cgb ? 4 : 128;   // 8192 Hz (or 262144 Hz CGB fast)
        if (++serialCounter < cyclesPerBit) return;
        serialCounter = 0;
        if (serialBits == 8) SerialOut.Append((char)sb);
        sb = (byte)(sb << 1 | 1);                            // nothing connected: 1s shift in
        if (--serialBits == 0) { sc &= 0x7F; iflag |= 0x08; }
    }

    // =================================================================================== OAM DMA
    // A write to $FF46 at M-cycle N: byte n goes to OAM in M-cycle N+2+n, and OAM is the DMA's (the CPU reads $FF,
    // its writes are dropped) from N+2 to N+161. A write while a transfer runs lets the old one go on for one more
    // cycle (already reading the new source page), then the new one starts at byte 0. dmaPos is the byte moved in
    // the current M-cycle ($FE = idle, $FF = the cycle before byte 0); dmaStartPos is where a restart takes over.
    // (mooneye oam_dma_start / oam_dma_restart; gambatte oamdma busyread_1..4, srcchange.)
    private const int DmaIdle = 0xFE;
    private bool dmaRunning, dmaHeld, dmaStalled;
    private int dmaHalted, dmaAwake;   // M-cycles the CPU has been halted / running, counted while a transfer runs
    private int dmaPos = DmaIdle, dmaStartPos;
    private byte dmaReg;

    // The bus the transfer reads from. While it runs, a CPU access to the same bus does not get through:
    // a read returns the byte the DMA is moving in that M-cycle, a write lands in the OAM byte being written
    // instead of in memory. DMG: cartridge ROM, cartridge RAM, work RAM and its echo are one bus, video RAM is the
    // other. CGB: work RAM has a bus of its own. (gambatte oamdma_src*_busypop / busypush / busyread, whose DMG and
    // CGB expectations differ exactly there, e.g. src0000_busypopBFFF dmg08_out65766576 cgb04c_out657665AA.)
    // Source pages $E0-$FF: the DMG reads the work RAM echo; the CGB reads nothing there (every byte is $FF) while the
    // transfer still sits on the cartridge bus. (gambatte srcE000 / srcEF00 / srcF000 / srcFE00 / srcFF00: the dmg08
    // expectations equal the srcC000 / srcDF00 ones, every cgb04c one has FF in OAM, e.g. srcE000_readFE00 dmg08_out2 cgb04c_out0.)
    private const int DmaSrcRom = 0, DmaSrcSram = 1, DmaSrcVram = 2, DmaSrcWram = 3, DmaSrcNone = 4;
    private int DmaSrcKind => dmaReg < 0x80 ? DmaSrcRom : dmaReg < 0xA0 ? DmaSrcVram : dmaReg < 0xC0 ? DmaSrcSram
        : dmaReg >= 0xE0 && Model == GbModel.Cgb ? DmaSrcNone : DmaSrcWram;

    private bool DmaConflict(ushort a)
    {
        bool vram = a >= 0x8000 && a < 0xA000;
        int kind = DmaSrcKind;
        if (kind == DmaSrcVram) return vram;
        if (Model == GbModel.Cgb && kind == DmaSrcWram) return a >= 0xC000;
        return !vram;
    }

    // CGB, transfer on the cartridge bus, CPU on the work RAM bus: the access does reach work RAM, but the bank
    // line is the DMA source's (bit 4 of $FF46) and not the CPU address's (gambatte src0000_busypopDFFF cgb04c_out657655AA,
    // src7F00_busypopDFFF: the $DFFF and $E000 reads come from $CFFF/$C000 or $DFFF/$D000 by the source page).
    private int DmaWramIndex(ushort a) => ((dmaReg & 0x10) != 0 ? wramBank << 12 : 0) | (a & 0x0FFF);

    private byte DmaConflictRead(ushort a)
    {
        if (Model == GbModel.Cgb)
        {
            int kind = DmaSrcKind;
            if (kind != DmaSrcWram && a >= 0xC000) return wram[DmaWramIndex(a)];
            byte r = Ppu.Oam[dmaPos];
            if (kind == DmaSrcVram) Ppu.Oam[dmaPos] = 0;
            return r;
        }
        return Ppu.Oam[dmaPos];
    }

    private void DmaConflictWrite(ushort a, byte v)
    {
        int kind = DmaSrcKind;
        if (Model == GbModel.Cgb)
        {
            if (a < 0xC000) Ppu.Oam[dmaPos] = kind != DmaSrcVram ? v : (byte)0;
            else if (kind != DmaSrcWram) wram[DmaWramIndex(a)] = v;
        }
        else Ppu.Oam[dmaPos] = kind == DmaSrcWram ? (byte)(Ppu.Oam[dmaPos] & v) : v;
    }

    /// <summary>Butchering mode (corruption/Butcher.cs): sprite and sound filters. Null when off.</summary>
    public Butcher? Butcher;
    /// <summary>Butchering mode's own sound writes (drop-outs, stutter): straight to the chip, not filtered.</summary>
    public void ButcherSoundWrite(ushort reg, byte v) => Apu.WriteRegister(reg, v);
    /// <summary>Butchering mode's interrupt lines: a ghost vertical blank, a stuck timer interrupt.</summary>
    public void ButcherInterrupt(int bit) { byte mask = (byte)(1 << bit); iflag |= mask; irqNew |= mask; }

    private void TickOamDma()
    {
        if (!dmaRunning) return;
        // HALT holds the transfer: it goes on for two M-cycles after the HALT opcode was fetched, stands still (OAM stays
        // the DMA's) while the CPU is halted, and moves again from the second M-cycle after the CPU has left HALT.
        // (gambatte oamdmasrc80_halt_lycirq_read8000 / halt_m2irq_read8000: 12 NOPs, HALT, wake-up one frame later, 15 NOPs,
        // and the conflicting read still gets byte $1F of the transfer; oamdma_late_halt_stat_2: a transfer two cycles from its
        // end when HALT is fetched does end.)
        if (Core.Halted || dmaStalled) { dmaAwake = 0; if (dmaHalted < 3) dmaHalted++; if (dmaHalted > 2) dmaHeld = true; }
        else { dmaHalted = 0; if (dmaAwake < 2) dmaAwake++; if (dmaAwake > 1) dmaHeld = false; }
        if (dmaHeld) return;
        dmaPos = (dmaPos + 1) & 0xFF;
        if (dmaPos == dmaStartPos)
        {
            dmaPos = 0; dmaStartPos = 0;
            Ppu.SetOamHidden(true);
            if (Butcher is { SpritesActive: true } bs) bs.BeforeOamDma(Ppu.Oam);
        }
        if (dmaPos < 0xA0)
        {
            ushort shown = (ushort)(dmaReg << 8 | dmaPos), src = shown;
            if (src >= 0xE000) src -= 0x2000;                  // $E0-$FF sources read the WRAM echo
            byte v = DmaSrcKind == DmaSrcNone ? (byte)0xFF
                : Butcher?.Dma != null ? Butcher.DmaRead8(src, x => ReadBus((ushort)x, cpu: false)) : ReadBus(src, cpu: false);   // Butchering mode: the OAM DMA source bus
            if (DebugTap is { } tap) { tap.OnRead(shown, v, GbBusSource.OamDma); tap.OnWrite((ushort)(0xFE00 + dmaPos), v, GbBusSource.OamDma); }
            Ppu.Oam[dmaPos] = v;
        }
        else if (dmaPos == 0xA0)
        {
            Ppu.SetOamHidden(false);
            if (dmaStartPos != 0) return;   // a restart is about to take over
            dmaPos = DmaIdle; dmaRunning = false;
            if (Butcher is { } bb) { if (bb.SpritesActive) bb.AfterOamDma(Ppu.Oam); bb.NoteDmaRamPage(dmaReg >= 0xC0 && dmaReg < 0xE0 ? dmaReg - 0xC0 : -1); }
        }
    }

    // =================================================================================== CGB VRAM DMA
    private byte key1;
    private bool hdmaActive, hdmaRequest;
    private int hdmaBlocks;
    private ushort hdmaSrc, hdmaDst;

    private void StartVramDma(byte v)
    {
        if (hdmaActive && (v & 0x80) == 0) { hdmaActive = false; return; }   // cancel a running HBlank DMA
        hdmaBlocks = (v & 0x7F) + 1;
        if ((v & 0x80) != 0)
        {
            hdmaActive = true;
            if (Ppu.LcdOn && Ppu.Mode == 0) hdmaRequest = true;
        }
        else
        {
            while (hdmaBlocks > 0) CopyVramBlock();
        }
    }

    private void RunHdmaBlock()
    {
        hdmaRequest = false;
        if (!hdmaActive || Core.Halted) return;
        CopyVramBlock();
        if (hdmaBlocks == 0) hdmaActive = false;
    }

    private void CopyVramBlock()
    {
        for (int i = 0; i < 16; i++)
        {
            byte v = ReadBus(hdmaSrc, cpu: false);
            if (DebugTap is { } tap) { tap.OnRead(hdmaSrc, v, GbBusSource.VramDma); tap.OnWrite((ushort)(0x8000 + hdmaDst), v, GbBusSource.VramDma); }
            Ppu.DmaWriteVram(hdmaDst, v);
            hdmaSrc++; hdmaDst = (ushort)((hdmaDst + 1) & 0x1FFF);
        }
        hdmaBlocks--;
        for (int i = 0; i < (DoubleSpeed ? 16 : 8); i++) Cycle();   // the CPU is stalled while a block copies
        if (hdmaDst == 0) { hdmaBlocks = 0; }
    }

    // =================================================================================== battery + state
    public bool HasBattery => Cart.HasBattery;

    /// <summary>Battery file contents: cartridge RAM, plus the 48-byte RTC trailer for MBC3+RTC carts.</summary>
    public byte[] ExportSave()
    {
        var rtc = Cart.Rtc;
        if (rtc == null) return (byte[])Cart.Ram.Clone();
        var trailer = rtc.ExportTrailer(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var b = new byte[Cart.Ram.Length + trailer.Length];
        Cart.Ram.CopyTo(b, 0); trailer.CopyTo(b, Cart.Ram.Length);
        return b;
    }

    public void ImportSave(byte[] data)
    {
        Array.Copy(data, Cart.Ram, Math.Min(data.Length, Cart.Ram.Length));
        if (Cart.Rtc != null && data.Length >= Cart.Ram.Length + 44)
            Cart.Rtc.ImportTrailer(data, Cart.Ram.Length, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    public byte[] SaveState()
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write("GBST"u8); w.Write(7);   // 7: + OAM DMA held by HALT; 6: + the PPU's OAM scan state; 5: + the CGB memory at $FEA0-$FEFF; 4: the OAM DMA fields changed meaning (position of the byte in transfer; see LoadState). 2: + the picture (frames the LCD does not fully draw keep earlier pixels, so a load must bring them back); 3: + dotAcc
            Core.SaveState(w); Ppu.SaveState(w); Apu.SaveState(w); Cart.SaveState(w);
            w.Write(wram); w.Write(hram); w.Write(ie); w.Write(iflag); w.Write(wramBank); w.Write(joypSelect);
            w.Write(divCounter); w.Write(tima); w.Write(tma); w.Write(tac); w.Write(timaState);
            w.Write(sb); w.Write(sc); w.Write(serialBits); w.Write(serialCounter);
            w.Write(dmaRunning); w.Write(dmaStartPos); w.Write(dmaPos); w.Write((ushort)(dmaReg << 8)); w.Write(dmaReg);
            w.Write(key1); w.Write(hdmaActive); w.Write(hdmaRequest); w.Write(hdmaBlocks); w.Write(hdmaSrc); w.Write(hdmaDst);
            w.Write(DoubleSpeed); w.Write(CycleCount);
            w.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(Ppu.FrameBuffer.AsSpan())); w.Write(Ppu.ShadeBuffer);
            w.Write(dotAcc);   // the clock-variant CPUs' (GB-NESCLOCK, GB-SNESCLOCK, GB-HALF...) fraction of a dot: left out, a load kept the live one and the picture drifted (bfuzz undo-mismatch)
            w.Write(Ppu.OamHigh);
            Ppu.SaveScanState(w);
            w.Write(dmaHeld); w.Write(dmaHalted); w.Write(dmaAwake);
        }
        return ms.ToArray();
    }

    public void LoadState(byte[] state)
    {
        using var r = new BinaryReader(new MemoryStream(state));
        if (r.ReadUInt32() != 0x54534247) throw new InvalidDataException("Not a BrokenNes Game Boy state.");
        int version = r.ReadInt32();
        if (version is not (>= 1 and <= 7)) throw new InvalidDataException("Not a BrokenNes Game Boy state.");
        Core.LoadState(r); Ppu.LoadState(r); Apu.LoadState(r); Cart.LoadState(r);
        r.ReadBytes(wram.Length).CopyTo(wram, 0); r.ReadBytes(hram.Length).CopyTo(hram, 0);
        ie = r.ReadByte(); iflag = r.ReadByte(); wramBank = r.ReadInt32(); joypSelect = r.ReadByte();
        divCounter = r.ReadUInt16(); tima = r.ReadByte(); tma = r.ReadByte(); tac = r.ReadByte(); timaState = r.ReadInt32();
        sb = r.ReadByte(); sc = r.ReadByte(); serialBits = r.ReadInt32(); serialCounter = r.ReadInt32();
        {
            bool f0 = r.ReadBoolean(); int f1 = r.ReadInt32(), f2 = r.ReadInt32(); r.ReadUInt16(); dmaReg = r.ReadByte();
            if (version >= 4) { dmaRunning = f0; dmaStartPos = f1; dmaPos = f2; }
            else
            {
                // Up to version 3: active flag, cycles until the (re)start, index of the next byte.
                dmaRunning = f0 || f1 > 0;
                dmaPos = f0 ? (f2 - 1) & 0xFF : f1 == 1 ? 0xFF : DmaIdle;
                dmaStartPos = f0 && f1 > 0 ? (dmaPos + f1) & 0xFF : 0;
            }
        }
        key1 = r.ReadByte(); hdmaActive = r.ReadBoolean(); hdmaRequest = r.ReadBoolean(); hdmaBlocks = r.ReadInt32(); hdmaSrc = r.ReadUInt16(); hdmaDst = r.ReadUInt16();
        DoubleSpeed = r.ReadBoolean(); CycleCount = r.ReadInt64();
        if (version >= 2)
        {
            r.ReadBytes(Ppu.FrameBuffer.Length * 4).CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(Ppu.FrameBuffer.AsSpan()));
            r.ReadBytes(Ppu.ShadeBuffer.Length).CopyTo(Ppu.ShadeBuffer, 0);
        }
        dotAcc = version >= 3 ? r.ReadDouble() : 0;
        if (version >= 5) r.ReadBytes(Ppu.OamHigh.Length).CopyTo(Ppu.OamHigh, 0); else Array.Clear(Ppu.OamHigh);
        if (version >= 6) Ppu.LoadScanState(r); else Ppu.ResetScanState(dmaPos < 0xA0);
        if (version >= 7) { dmaHeld = r.ReadBoolean(); dmaHalted = r.ReadInt32(); dmaAwake = r.ReadInt32(); } else { dmaHeld = false; dmaHalted = 0; dmaAwake = 2; }
    }
}
