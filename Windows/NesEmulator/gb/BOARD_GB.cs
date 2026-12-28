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
    private byte io72, io73, io74, io75;   // the Color's undocumented read/write registers
    private int wramBank = 1;

    public GbButtons Buttons;
    private byte joypSelect = 0x30;
    private byte lastJoypLines = 0x0F;

    /// <summary>Everything the game sent out of the serial port (Blargg's tests print their results here).</summary>
    public readonly StringBuilder SerialOut = new();

    /// <summary>Called before each instruction with the PC it is about to execute (test runners, tracers).</summary>
    public Action<ushort>? InstructionHook { get => instructionHook; set { instructionHook = value; Rewatch(); } }
    private Action<ushort>? instructionHook;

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
            // The Color leaves HALT as if the picture chip's interrupt had come 2 dots later: every one raised in this M-cycle
            // waits for the next one, and at double speed (2 dots per M-cycle) the late half waits one more (irqLateNow).
            // gambatte halt/m1int_ly_2 (dmg08 90, cgb04c 91), halt/m0int_m0stat_scx3_2 and scx4_2 (dmg08 0, cgb04c 2) against
            // scx2_2 and scx5_2 (the same on both: 2 dots are a whole M-cycle for only 2 of 4 alignments),
            // halt/m0int_m0stat_scx2_ds_2 and scx3_ds_2 (cgb04c 2), dma/hdma_start_1 (the VRAM read after the wake-up is open).
            if (Ppu.InterruptLate || Model == GbModel.Cgb) irqLate |= mask;
            if (Ppu.InterruptLate) irqLateNow |= mask;
        };
        // An HBlank DMA block starts 2 dots after mode 0 begins (at the first M-cycle boundary after that): a VRAM read in the
        // M-cycle that ends less than 2 dots after mode 0 began still sees the old byte. gambatte dma/hdma_start_1 (mode 0 at
        // dot 1 of the read's M-cycle: copied before the next access, _2 reads 1), hdma_start_scx2_1 / scx3_1 (mode 0 at dot
        // 3 / 4 of the M-cycle before the read: the read still sees 0), hdma_start_scx5_2 (mode 0 at dot 2: copied by the
        // next boundary, the _2 read sees 1). Fewer than 2 dots fail scx2_1 and scx3_1, 3 or more fail scx5_2.
        Ppu.HBlankStarted = () =>
        {
            if (!hdmaActive) return;
            int left = HdmaStartDots - Ppu.TickDotsLeft;
            if (left <= 0) hdmaRequest = true; else hdmaDelay = left;
        };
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
        // P1 after the boot ROM: a Color with a monochrome cartridge leaves both select lines high (mooneye misc/boot_hwio-C: $FF00 = $FF).
        ie = 0; iflag = 0xE1; wramBank = 1; joypSelect = Model == GbModel.Cgb && !cgbGame ? (byte)0x30 : (byte)0x00;
        io72 = io73 = io74 = io75 = 0;
        // DIV's 16-bit counter at the hand-over, in this board's frame (a read sees the counter after its own M-cycle, so the
        // documented values are 4 lower here: DMG $ABCC -> $ABC8). Color with a Color cartridge: gambatte div/start_inc_1/_2
        // (cgb04c) read 1E in M-cycle 24 and 1F in M-cycle 25. Color with a monochrome cartridge (the boot ROM takes longer: it
        // loads the compatibility palettes): mooneye misc/boot_div-cgbABCDE reads 27 28 28 29 2A 2C in M-cycles 35, 99, 162, 226,
        // 290 and 355, which leaves one value.
        divCounter = Model == GbModel.Dmg ? (ushort)0xABC8 : cgbGame ? (ushort)0x1E9C : (ushort)0x2674;
        Apu.DivLevel((divCounter >> 12 & 1) != 0);   // the sound unit learns the DIV bit's level from edges; here there was none
        tima = 0; tma = 0; tac = 0xF8; timaState = 0;
        sb = 0; sc = 0x7E; serialBits = 0; serialCounter = 0;
        // $FF46 before any OAM DMA: $FF on a monochrome Game Boy, $00 on a Color (wilbertpol misc/boot_hwio-C).
        dmaRunning = false; dmaPos = DmaIdle; dmaStartPos = 0; dmaReg = Model == GbModel.Cgb ? (byte)0x00 : (byte)0xFF; dmaHeld = false; dmaHalted = 0; dmaAwake = 2;
        hdmaActive = false; hdmaRequest = false; hdmaDelay = 0; irqLateNow = 0; hdmaBlocks = 0; hdmaSrc = 0; hdmaDst = 0;
        key1 = 0; DoubleSpeed = false; Ppu.DoubleSpeedClock = false; preTicked = false; halfPhase = false; Ppu.DsLcdOnGrid = false;
        CycleCount = 0; clockAccumulator = 0;
        SerialOut.Clear();
        // Where the picture chip is at the hand-over. A monochrome Game Boy's boot ROM jumps to the cartridge 60 dots before
        // line 0 (PPU_GB.ResetPostBoot). A Color's boot ROM jumps in line 144: with a Color cartridge at dot 164 (gambatte
        // display_startstate, cgb04c: LY reads $90 in M-cycle 11, and STAT's mode 3 -> 0 edge of line 0 falls between
        // M-cycles 1162 and 1163 for SCX 0, 2 and 3, between 1163 and 1164 for SCX 5: one dot position fits all of them).
        // With a monochrome cartridge the Color's hand-over point is not known, so the picture chip keeps the monochrome position.
        // (DIV says that hand-over is 2,008 clocks later than with a Color cartridge, modulo 65,536; "the same point plus 2,008 dots"
        // makes mooneye acceptance/ppu/stat_irq_blocking fail on the Color, which passes on hardware, and no other test in the
        // c-sp collection depends on it.)
        if (Model == GbModel.Cgb && cgbGame) Ppu.AdvancePostBoot(CgbPostBootDots);
    }

    /// <summary>Dots from the monochrome hand-over point (line 153, dot 396) to the Color one with a Color cartridge (line 144, dot 164).</summary>
    private const int CgbPostBootDots = 60 + 144 * PPU_GB.DotsPerLine + 164;

    // =================================================================================== frame loop
    public long FrameCount => Ppu.FrameCount;

    /// <summary>Run until the PPU finishes a frame (a blank frame's worth of time when the LCD is off).</summary>
    public void RunFrame()
    {
        long target = Ppu.FrameCount + 1;
        int guard = 0;
        if (Core is CPU_GB cpu && Apu is APU_GB stock && CanBeLazy(cpu, stock))
        {
            try { RunLazyFrame(cpu, target, ref guard); }
            finally { LeaveLazy(); }
        }
        while (Ppu.FrameCount < target && guard++ < 2_000_000) StepInstruction();
        RunFrameEndHousekeeping();
    }

    // =================================================================================== the lazy frame
    // Cycle() advances every chip at every M-cycle. In most M-cycles nothing can happen that the CPU or the interrupt lines would
    // notice, so inside RunFrame the board works out how many M-cycles are certain to be quiet (Arm), lets the CPU spend them on
    // a counter (Read / Write / Idle with budget > 0), and brings the chips up to date in one go (Settle) before anything looks at
    // them or changes them. An M-cycle with an event, or whose timing is subtle (OAM DMA, HBlank DMA pending, a held-back interrupt, a
    // timer reload, a serial transfer, a mid-dot write), always goes through Cycle() itself: that stays the one description of
    // the hardware. The sound unit falls further behind, across those M-cycles too (FlushApu before each access and DIV-APU edge).
    // Outside RunFrame, and whenever something watches the machine (a hook, a debugger's bus, Butchering mode, a foreign renderer, CPU
    // or sound chip, another CPU clock), nothing is ever pending and every M-cycle runs as it always did. Exact: same picture,
    // samples and state bytes (docs/projects/gb-lazy-frame.md).
    private bool lazy;
    private bool watched;            // a hook or a DMA tap is armed
    private int budget, granted;     // quiet M-cycles left / at the last Settle or Arm; granted - budget are not run on the chips yet
    private int apuDebt;             // M-cycles the sound unit is behind the rest of the board
    private APU_GB? lazyApu;
    private int romLow, romHigh;     // Rom index = CPU address + this ($0000-$3FFF, $4000-$7FFF)

    private void Rewatch() => watched = instructionHook != null || debugHook != null || debugTap != null;

    private bool CanBeLazy(CPU_GB cpu, APU_GB apu) => !watched && !cpu.DebugInterposed && !cpu.FreeDispatch && CpuClockFactor == 1.0
        && Butcher == null && Ppu.Butcher == null && apu.Butcher == null && Ppu.TickObserver == null;

    private void RunLazyFrame(CPU_GB cpu, long target, ref int guard)
    {
        MapRom();
        lazyApu = (APU_GB)Apu; lazy = true; budget = granted = 0;
        while (Ppu.FrameCount < target && guard++ < 2_000_000)
        {
            if (watched || cpu.DebugInterposed) return;   // armed in mid-frame: the rest of the frame runs watched
            if (cpu.Stopped)
            {
                if ((byte)Buttons != 0) cpu.Wake();
                else { Idle(); continue; }
            }
            // A halted CPU with nothing pending sleeps through the quiet M-cycles: the next one that runs is the first that can wake it.
            if (budget > 0 && (cpu.Halted && (ie & iflag & 0x1F) == 0 || cpu.Locked)) budget = 0;
            cpu.Step();
        }
    }

    private void LeaveLazy() { Settle(); FlushApu(); lazy = false; budget = granted = 0; }

    private void MapRom() { romLow = Cart.RomWindow(false); romHigh = Cart.RomWindow(true) - 0x4000; }

    /// <summary>Run the M-cycles the CPU has spent since the last call on the timer and the picture chip (the sound unit's are noted).</summary>
    private void Settle()
    {
        int k = granted - budget;
        if (k == 0) return;
        granted = budget;
        int dots = DoubleSpeed ? k * 2 : k * 4;
        CycleCount += k; clockAccumulator += dots;
        int div = divCounter, after = div + 4 * k;          // Arm: no DIV-APU edge on the way, so no wrap either
        if ((tac & 4) != 0) { int s = TimerBit + 1; tima += (byte)((after >> s) - (div >> s)); }   // Arm: no overflow on the way
        divCounter = (ushort)after;
        Ppu.Tick(dots);
        apuDebt += k;
    }

    private void FlushApu()
    {
        int k = apuDebt;
        if (k == 0) return;
        apuDebt = 0;
        lazyApu!.TickMany(k, DoubleSpeed ? 2 : 4);
    }

    /// <summary>How many of the next M-cycles are certain to be quiet. Called with nothing pending, after every M-cycle that ran in full.</summary>
    private void Arm()
    {
        if (!lazy) return;
        budget = granted = 0;
        if ((irqNew | irqLate | irqLateNow) != 0 || hdmaRequest || hdmaDelay != 0 || preTicked || dmaRunning || dmaPos < 0xA0
            || timaState != 0 || divFrozen || serialBits != 0 && (sc & 1) != 0) return;
        int k = Ppu.QuietDots() >> (DoubleSpeed ? 1 : 2);
        if (k <= 0) return;
        int half = 1 << ApuBit, div = divCounter;
        k = Math.Min(k, (half - (div & (half - 1)) - 1) >> 2);          // the next edge of the DIV-APU's bit
        if ((tac & 4) != 0)
        {
            int s = TimerBit + 1;
            k = Math.Min(k, ((((div >> s) + 256 - tima) << s) - div - 1) >> 2);   // the falling edge that overflows TIMA
        }
        if (k > 0) budget = granted = k;
    }

    private byte ReadQuiet(ushort a)
    {
        if (a >= 0xFF80) return a == 0xFFFF ? ie : hram[a - 0xFF80];
        if (a >= 0xC000 && a < 0xE000) return wram[(a & 0x1000) != 0 ? (wramBank << 12) | (a & 0x0FFF) : a & 0x0FFF];
        if (a >= 0xA000 && a < 0xC000 && !Cart.HasRtc) return Cart.ReadRam(a);
        Settle();
        return ReadBus(a, cpu: true);
    }

    private void WriteQuiet(ushort a, byte v)
    {
        if (a < 0x8000) { if (Cart.HasRtc) Settle(); WriteBus(a, v); MapRom(); return; }
        if (a >= 0xA000 && a < 0xC000) { if (Cart.HasRtc) Settle(); WriteBus(a, v); return; }
        if (a == 0xFF00 || a == 0xFF0F || a == 0xFF70) { WriteBus(a, v); return; }   // P1, IF, SVBK: no chip's timing
        Settle();
        if (a >= 0xFF10 && a < 0xFF40) { WriteBus(a, v); return; }   // the sound unit never interrupts the CPU
        HalfDotWrite(a, v);
        WriteBus(a, v);
        if (a >= 0xFF00 || preTicked || irqNew != 0) budget = granted = 0;   // timing may have changed: the next M-cycle runs in full and asks again
    }

    /// <summary>Per-frame bookkeeping RunFrame does after the frame (the cartridge clock); callers that step the board
    /// themselves (StepInstruction) call it once per frame.</summary>
    public void RunFrameEndHousekeeping() { Cart.AdvanceClock(clockAccumulator); clockAccumulator = 0; }
    /// <summary>Bring the cartridge clock (MBC3 RTC / HuC-3) up to this M-cycle before the CPU touches it, so ticks land
    /// at the exact cycle (rtc3test measures them to 1 ms), not at the next frame end.</summary>
    private void SyncRtc() { if (Cart.HasRtc && clockAccumulator != 0) { Cart.AdvanceClock(clockAccumulator); clockAccumulator = 0; } }

    public void StepInstruction()
    {
        if (Core.Stopped)
        {
            // STOP: the system clock halts until a button is pressed. Keep the frame cadence going for the frontend.
            if ((byte)Buttons != 0) Core.Wake();
            else { Idle(); return; }
        }
        instructionHook?.Invoke(Core.PC);
        debugHook?.BeforeInstruction();
        Core.Step();
    }

    // ---- the debugger (Windows/NesEmulator/debug); each null unless a debugger armed it ----
    /// <summary>Called before every CPU step (instruction, interrupt dispatch or halted cycle).</summary>
    public IGbInstructionHook? DebugHook { get => debugHook; set { debugHook = value; Rewatch(); } }
    private IGbInstructionHook? debugHook;
    /// <summary>Every OAM DMA and VRAM DMA byte (the CPU's own accesses are watched through a bus interposed in front of the CPU, <see cref="CPU_GB.DebugInterpose"/>).</summary>
    public IGbBusDebugTap? DebugTap { get => debugTap; set { debugTap = value; Rewatch(); } }
    private IGbBusDebugTap? debugTap;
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
    private byte irqLateNow;   // raised in the late half of the current M-cycle (Color at double speed: still held back in the next one)

    private void Cycle()
    {
        CycleCount++;
        irqNew = 0; irqLate = Model == GbModel.Cgb && DoubleSpeed ? irqLateNow : (byte)0; irqLateNow = 0;
        int dots = DoubleSpeed ? 2 : 4;
        if (CpuClockFactor != 1.0) { dotAcc += dots / CpuClockFactor; dots = (int)dotAcc; dotAcc -= dots; }
        clockAccumulator += dots;

        TickTimer();
        TickSerial();
        TickOamDma();
        int hd = hdmaDelay;
        int pdots = dots;
        if (preTicked) { preTicked = false; pdots--; }   // t016: a mid-dot write already ran this dot
        Ppu.Tick(pdots);
        if (hd > 0 && hdmaDelay > 0) { hdmaDelay -= pdots; if (hdmaDelay <= 0) { hdmaDelay = 0; if (hdmaActive) hdmaRequest = true; } }
        if (lazy) apuDebt++; else Apu.Tick(dots);
    }

    // IGbCpuBus -----------------------------------------------------------------------------
    public byte Read(ushort address)
    {
        int left = budget;
        if (left <= 0) return ReadFull(address);
        budget = left - 1;
        if (address < 0x8000) return Cart.Rom[address + (address < 0x4000 ? romLow : romHigh)];
        return ReadQuiet(address);
    }

    public void Write(ushort address, byte value)
    {
        int left = budget;
        if (left <= 0) { WriteFull(address, value); return; }
        budget = left - 1;
        if (address >= 0xC000 && address < 0xE000) { wram[(address & 0x1000) != 0 ? (wramBank << 12) | (address & 0x0FFF) : address & 0x0FFF] = value; return; }
        if (address >= 0xFF80) { if (address == 0xFFFF) ie = value; else hram[address - 0xFF80] = value; return; }
        WriteQuiet(address, value);
    }

    public void Idle()
    {
        int left = budget;
        if (left > 0) { budget = left - 1; return; }
        Settle();
        if (hdmaRequest) RunHdmaBlock();
        Cycle();
        Arm();
    }

    // An M-cycle that runs on every chip.
    private byte ReadFull(ushort address)
    {
        Settle();
        if (hdmaRequest) RunHdmaBlock();
        Cycle();
        byte v = ReadBus(address, cpu: true);
        Arm();
        return v;
    }

    private void WriteFull(ushort address, byte value)
    {
        Settle();
        WriteNow(address, value);
        if (!lazy) return;
        if (address < 0x8000) MapRom();
        Arm();
    }

    private void WriteNow(ushort address, byte value)
    {
        if (hdmaRequest)
        {
            // A CPU write already on the bus when an HBlank DMA block takes it lands first. gambatte dma/hdma_late_length_1,
            // hdma_late_destl_1, hdma_late_wrambank_1 (the $FF55 / $FF54 / $FF70 write in the M-cycle the block starts in
            // decides the block), against hdma_start_2 (a read in that M-cycle already sees the copied byte).
            // Round 2 integration: the peripherals still tick before the write (Cycle first, as for every other write); only the
            // block moves after it. Same full sweep as write-before-Cycle, without moving IF/TIMA/STAT/LCDC writes a cycle early.
            Cycle();
            HalfDotWrite(address, value);
            WriteBus(address, value);
            RunHdmaBlock();
            return;
        }
        Cycle();
        HalfDotWrite(address, value);
        WriteBus(address, value);
    }

    public byte PendingInterrupts => (byte)(ie & iflag & ~(Core.Halted ? irqLate : 0) & 0x1F);
    public void AcknowledgeInterrupt(int bit) => iflag &= (byte)~(1 << bit);

    // CGB speed switch (ticket t013, GB-TESTROMS round 2).
    // The CPU stands still for 32,768 M-cycles of the NEW speed ($20000 clocks), and DIV, the timer, the picture chip and the
    // sound unit all keep running during the stall. The old model (2,050 M-cycles with DIV frozen) only matched the ROMs by
    // coincidence: the stall wraps the 16-bit DIV counter exactly twice, so DIV also reads 0 right after it.
    // Proof: gambatte speedchange_ly44_m3_ly / speedchange_ly97_ly / speedchange2_ly44_m3_ly_1 (LY after one and two switches),
    // speedchange_tima00_1a (TIMA counts 128 more = 32,768 / 256), the speedchange*_m3stat_scx* families, age spsw-*.
    // DIV is reset when the STOP opcode is fetched (one M-cycle before the operand) and then held for one M-cycle; a DIV that
    // starts counting one cycle earlier or later fails the speedchange*_div* and sound/ch2_late_div_write_nr52_ds ROMs.
    // Half-dot phase (ticket t016, GB-TESTROMS round 3; replaces t013's calibrated whole-dot offsets 3 / 1).
    // At double speed one CPU M-cycle is two dots, and the CPU clock can sit half a dot off the dot clock. The switch moves the
    // picture/sound chips by half-dots: 7 (3.5 dots) into double speed, 3 (1.5 dots) back to single, so a round trip is 5 dots
    // and leaves the CPU on the whole-dot grid again. While the CPU is half a dot off (halfPhase), a read sees the picture
    // chip as of the dot already finished (floor) and a write to a picture register, VRAM, OAM or the Color palettes lands
    // after the next dot edge (ceil): the chips tick one dot before the write and one dot less in the next M-cycle (preTicked).
    // Proof (full sweep vs round 2, t016/full/f_7_3_127): +58 / -32 cases, all Color; e.g. gambatte speedchange{2..5}_*ly44_m3
    // _m3stat_scx*_2, scx_during_m3_ds_2/6/7, scy_during_m3_ds_2/4, bgtilemap_spx0*_ds_*, m2enable late_enable*_ds_2,
    // age stat-mode-sprites-ds. Writes split vs not split: +23 / -11 (f_7_3_0); 3 / 1 whole dots: control, 0 flips.
    // Not modelled: the losses that still remain are mostly the stall end vs the timer / sound (tima0x 2a/2b, ch1 duty
    // pos6->7, ch2_nr52) which no picture-chip phase reaches. See C:/BrokenNes-work/cog/GB-TESTROMS/t016/RESULT.md.
    private const int SpeedSwitchStall = 32768;
    private const int HalfDotsToDouble = 7, HalfDotsToSingle = 3;
    // The phase is state (version 11): an odd half-dot move flips it, and an LCDC write that turns the LCD on starts the
    // picture chip's dot grid on the CPU clock edge, which puts the CPU back on the grid (no pre-tick, phase 0). Before
    // (t016) the phase was DoubleSpeed itself, so an LCD switched on in double speed started one dot late and every later
    // read saw it one dot behind: GBC LEGO Racers' logo loop never saw its LY (sweep regression 12-10, c66fadac2), and the
    // gambatte enable_display *_ds_2 ROMs failed. The t016 m3 ROMs need PPU_GB.DsLcdOnGrid on top.
    // It may be true in SINGLE speed, on purpose: after a double-speed LCD switch-on (phase 0) the 3 half-dots back to single
    // speed leave the running picture chip half a dot off a CPU that only counts whole dots. Reads then floor and writes ceil
    // exactly as at double speed, until the next LCD switch-on or speed switch. With the LCD off the phase means nothing.
    private bool halfPhase;   // the CPU clock is half a dot off the picture chip's dot grid (state, version 11)
    private bool preTicked;   // the chips already ran the first dot of the next M-cycle for a mid-dot write (state, version 10)
    private void HalfDotWrite(ushort a, byte v)
    {
        // An LCD switch-on starts the picture chip's dot grid on this CPU clock edge at either speed and from either phase. The
        // calibrated double-speed edges belong to a double-speed switch-on only.
        if (a == 0xFF40 && (v & 0x80) != 0 && !Ppu.LcdOn) { halfPhase = false; Ppu.DsLcdOnGrid = DoubleSpeed; return; }
        if (!halfPhase) return;
        if (!(a >= 0x8000 && a < 0xA000 || a >= 0xFE00 && a < 0xFEA0 || a >= 0xFF40 && a <= 0xFF4F || a >= 0xFF68 && a <= 0xFF6B)) return;
        Ppu.Tick(1);   // the picture chip only: the sound unit keeps its own schedule
        preTicked = true;
    }
    private bool stopDivReset;   // only true between StopOpcode and Stop inside one STOP instruction: not state
    private int divHold;         // only non-zero inside Stop's stall loop: not state

    public void StopOpcode()
    {
        Settle(); budget = granted = 0;
        stopDivReset = false;
        if (Model == GbModel.Cgb && (key1 & 1) != 0) { SetDiv(0); stopDivReset = true; divHold = 1; divFrozen = true; }
    }

    public bool Stop()
    {
        Settle(); budget = granted = 0;
        bool sw = Model == GbModel.Cgb && (key1 & 1) != 0;
        if (!stopDivReset) { SetDiv(0); if (sw) { divHold = 1; divFrozen = true; } }   // CPU cores without StopOpcode
        stopDivReset = false;
        if (sw)
        {
            int total = (halfPhase ? 1 : 0) + (DoubleSpeed ? HalfDotsToSingle : HalfDotsToDouble) - (preTicked ? 2 : 0);
            preTicked = false;
            int x = total >> 1;
            halfPhase = (total & 1) != 0; Ppu.DsLcdOnGrid = false;
            if (x > 0) Ppu.Tick(x);
            // The sound unit is never pre-ticked and an LCD switch-on does not move it, so its own phase is still exactly
            // DoubleSpeed: 3 dots in, 2 back (the 5-dot round trip of t016). Taking it from the picture chip's halfPhase would
            // make that 4 dots after a double-speed LCD-on. No test ROM or golden case is known to tell the two apart.
            int ax = ((DoubleSpeed ? 1 : 0) + (DoubleSpeed ? HalfDotsToSingle : HalfDotsToDouble)) >> 1;
            FlushApu();   // before the length of an M-cycle changes
            if (ax > 0) Apu.Tick(ax);
            DoubleSpeed = !DoubleSpeed; Ppu.DoubleSpeedClock = DoubleSpeed;
            key1 = 0;
            // An OAM DMA transfer stands still with the CPU, with the same lag as for HALT (gambatte
            // oamdmasrcC0_speedchange_readC000).
            dmaStalled = true; dmaHalted = 1; dmaAwake = 0;
            for (int i = 0; i < SpeedSwitchStall; i++) Cycle();
            divFrozen = false; divHold = 0;
            dmaStalled = false;
            return true;
        }
        divFrozen = false; divHold = 0;
        return false;
    }

    // =================================================================================== memory map
    /// <summary>Read without side effects or time (debuggers, test runners).</summary>
    public byte Peek(ushort a) => ReadBus(a, cpu: false);
    /// <summary>A CPU write that takes no time (the gnuboy dispatch option on CPU_GB: <see cref="CPU_GB.FreeDispatch"/>).</summary>
    public void WriteUntimed(ushort a, byte v) => WriteBus(a, v);
    /// <summary>A host's poke into the work RAM the CPU sees at $C000-$DFFF (offset 0-$1FFF): no time passes and a running
    /// OAM DMA does not redirect it (a CPU write in that window would land in OAM instead).</summary>
    public void PokeWorkRam(int offset, byte v) => wram[(offset & 0x1000) != 0 ? (wramBank << 12) | (offset & 0x0FFF) : offset & 0x0FFF] = v;

    private byte ReadBus(ushort a, bool cpu)
    {
        if (cpu && dmaPos < 0xA0 && a < 0xFE00 && DmaConflict(a)) return DmaConflictRead(a);
        switch (a >> 12)
        {
            case 0x0: case 0x1: case 0x2: case 0x3: case 0x4: case 0x5: case 0x6: case 0x7:
                return Butcher?.CpuPins != null && cpu ? Butcher.CpuRead8(a, 15, x => Cart.ReadRom((ushort)x)) : Cart.ReadRom(a);
            case 0x8: case 0x9: return Ppu.ReadVram(a);
            case 0xA: case 0xB: SyncRtc(); return Cart.ReadRam(a);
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
                SyncRtc();
                if (Butcher?.CpuPins != null) Butcher.CpuWrite8(a, v, 15, (x, y) => Cart.WriteRom((ushort)x, y)); else Cart.WriteRom(a, v);
                return;
            case 0x8: case 0x9: Ppu.WriteVram(a, v); return;
            case 0xA: case 0xB: SyncRtc(); Cart.WriteRam(a, v); return;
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
            case 0x02: return (byte)(sc | (CgbMode ? 0x7C : 0x7E));   // the fast-clock bit only exists in Color mode
            case 0x04: return (byte)(divCounter >> 8);
            case 0x05: return tima;
            case 0x06: return tma;
            case 0x07: return (byte)(tac | 0xF8);
            case 0x0F: return (byte)(iflag & ~irqNew | 0xE0);
            case 0x46: return dmaReg;
            // A Color running a monochrome cartridge hides its Color-only registers: KEY1, HDMA5, SVBK and $FF74 read $FF
            // (mooneye misc/boot_hwio-C and misc/bits/unused_hwio-C, both DMG-header ROMs verified on a CGB).
            case 0x4D: return CgbMode ? (byte)(0x7E | (DoubleSpeed ? 0x80 : 0) | (key1 & 1)) : (byte)0xFF;
            case 0x55: return CgbMode ? (byte)((hdmaActive ? 0 : 0x80) | ((hdmaBlocks - 1) & 0x7F)) : (byte)0xFF;
            case 0x70: return CgbMode ? (byte)(0xF8 | wramBank) : (byte)0xFF;
            // The Color's undocumented registers: $FF72 and $FF73 hold 8 bits, $FF74 holds 8 bits in Color mode only,
            // $FF75 holds bits 4-6. $FF76 / $FF77 are PCM12 / PCM34, the channels' digital outputs (0 while they are silent;
            // readable in compatibility mode too: mooneye misc/boot_hwio-C).
            case 0x72: return Model == GbModel.Cgb ? io72 : (byte)0xFF;
            case 0x73: return Model == GbModel.Cgb ? io73 : (byte)0xFF;
            case 0x74: return CgbMode ? io74 : (byte)0xFF;
            case 0x75: return Model == GbModel.Cgb ? (byte)(0x8F | io75) : (byte)0xFF;
            case 0x76: case 0x77: FlushApu(); return Model == GbModel.Cgb ? Apu.ReadPcm(r) : (byte)0xFF;
        }
        if (r >= 0x10 && r <= 0x3F) { FlushApu(); return Apu.ReadRegister(r); }
        if (r >= 0x40 && r <= 0x4B || r == 0x4F || r >= 0x68 && r <= 0x6C) return Ppu.ReadRegister(r);
        return 0xFF;
    }

    private void WriteIo(int r, byte v)
    {
        switch (r)
        {
            case 0x00: joypSelect = (byte)(v & 0x30); UpdateJoypadIrq(); return;
            case 0x01: sb = v; return;
            case 0x02: sc = (byte)(v & (CgbMode ? 0x83 : 0x81)); if ((sc & 0x81) == 0x81) { serialBits = 8; serialCounter = 0; } return;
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
            case 0x51: if (CgbMode) hdmaSrc = (ushort)((hdmaSrc & 0x00F0) | v << 8); return;
            case 0x52: if (CgbMode) hdmaSrc = (ushort)((hdmaSrc & 0xFF00) | (v & 0xF0)); return;
            case 0x53: if (CgbMode) hdmaDst = (ushort)((hdmaDst & 0x00F0) | (v & 0x1F) << 8); return;
            case 0x54: if (CgbMode) hdmaDst = (ushort)((hdmaDst & 0x1F00) | (v & 0xF0)); return;
            case 0x55: if (CgbMode) StartVramDma(v); return;   // no VRAM DMA with a monochrome cartridge ($FF55 keeps reading $FF: unused_hwio-C)
            case 0x72: io72 = v; return;
            case 0x73: io73 = v; return;
            case 0x74: if (CgbMode) io74 = v; return;
            case 0x75: io75 = (byte)(v & 0x70); return;
            // SVBK does nothing with a monochrome cartridge (unused_hwio-C writes $FF to it with its stack at $DFFF and returns).
            case 0x70: if (CgbMode) { wramBank = v & 7; if (wramBank == 0) wramBank = 1; } return;
        }
        if (r >= 0x10 && r <= 0x3F)
        {
            FlushApu();
            if (Butcher?.SoundBus != null) { var (r2, v2) = Butcher.SoundBusBend(r - 0x10, v, 6); if (r2 + 0x10 <= 0x3F) r = r2 + 0x10; v = v2; }
            if (Butcher is { SoundActive: true } bs) v = bs.FilterApuWrite((ushort)r, v);
            // Switching the sound unit on while the DIV-APU bit is high skips its first event. The write lands at the end of
            // its M-cycle, where DIV is already one step on (this board ticks DIV at the start of the cycle and is 4 behind
            // there, see Reset): gambatte sound/ch2_init_reset_env_counter_timing_7 (cgb04c) switches on in the M-cycle
            // before DIV reaches $3000 and expects the skip; looking 8 ahead instead fails 4 ROMs.
            if (r == 0x26) Apu.DivLevel(((divCounter + 4) >> ApuBit & 1) != 0);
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
        if (!divFrozen) SetDiv((ushort)(divCounter + 4)); else if (divHold > 0 && --divHold == 0) divFrozen = false;
    }

    // DIV stands still for divHold M-cycles at the start of a speed switch (see Stop). Only ever true inside STOP: not state.
    private bool divFrozen;

    private void SetDiv(ushort value)
    {
        bool before = TimerInput();
        bool apuBefore = (divCounter >> ApuBit & 1) != 0;
        divCounter = value;
        if (before && !TimerInput()) IncrementTima();
        bool apuAfter = (divCounter >> ApuBit & 1) != 0;
        if (apuBefore != apuAfter) FlushApu();
        if (apuBefore && !apuAfter) Apu.FrameSequencerStep();
        else if (!apuBefore && apuAfter) Apu.FrameSequencerRise();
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
        // and the conflicting read still gets byte $1F of the transfer. Those two ROMs are what changed with this rule;
        // oamdma_late_halt_stat_2 passed before it too and oamdma_late_halt_stat_1 still fails.)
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
    private int hdmaDelay;                 // dots left before a pending HBlank DMA block may start (0: none pending)
    private const int HdmaStartDots = 2;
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
        // A halted CPU holds the block back; it runs when the CPU wakes still in mode 0. gambatte dma/hdma_late_m3halt_m0unhalt
        // scx1_1-4 / scx2_1-4, hdma_m1halt_m0unhalt_hdma5, hdma_m2halt_m0unhalt_hdma5, hdma_late_m0halt_2 / _ds_2 / m0unhalt_2 / _ds_2.
        // OPEN: hdma_late_m0halt_1 / _ds_1, m0unhalt_1 / _ds_1 (one M-cycle earlier: the block must NOT run) still fail: the
        // hardware cut-off between them is not found yet.
        if (Core.Halted) { if (!Ppu.LcdOn || Ppu.Mode != 0) hdmaRequest = false; return; }
        hdmaRequest = false;
        if (!hdmaActive) return;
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

    // Board state version. 1: first. 2: + the picture (frames the LCD does not fully draw keep earlier pixels, so a load must bring
    // them back). 3: + dotAcc. 8 (GB-TESTROMS round 1, one step for three merged work lines): + $FF72-$FF75; the OAM DMA fields
    // changed meaning (position of the byte in transfer; see LoadState); + the CGB memory at $FEA0-$FEFF; + the PPU's OAM scan
    // state; + OAM DMA held by HALT. Versions 4-7 existed only on the unmerged work branches (each with a different layout) and
    // are refused. Versions 1-3 load.
    // 9 (cog-gb-hdma, t014): + the HBlank DMA start delay (dots) and the Color's held-back late interrupts.
    // 10 (cog-gb-halfdot, t016): + preTicked (a mid-dot write at double speed already ran the next M-cycle's first dot).
    // 11 (sweep 12-10, lego): + halfPhase (an LCD switched on in double speed puts the CPU back on the dot grid) + PPU DsLcdOnGrid.
    private const int StateVersion = 11;

    public byte[] SaveState()
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write("GBST"u8); w.Write(StateVersion);
            SyncRtc(); Core.SaveState(w); Ppu.SaveState(w); Apu.SaveState(w); Cart.SaveState(w);
            w.Write(wram); w.Write(hram); w.Write(ie); w.Write(iflag); w.Write(wramBank); w.Write(joypSelect);
            w.Write(divCounter); w.Write(tima); w.Write(tma); w.Write(tac); w.Write(timaState);
            w.Write(sb); w.Write(sc); w.Write(serialBits); w.Write(serialCounter);
            w.Write(dmaRunning); w.Write(dmaStartPos); w.Write(dmaPos); w.Write((ushort)(dmaReg << 8)); w.Write(dmaReg);
            w.Write(key1); w.Write(hdmaActive); w.Write(hdmaRequest); w.Write(hdmaBlocks); w.Write(hdmaSrc); w.Write(hdmaDst);
            w.Write(DoubleSpeed); w.Write(CycleCount);
            w.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(Ppu.FrameBuffer.AsSpan())); w.Write(Ppu.ShadeBuffer);
            w.Write(io72); w.Write(io73); w.Write(io74); w.Write(io75);
            w.Write(dotAcc);   // the clock-variant CPUs' (GB-NESCLOCK, GB-SNESCLOCK, GB-HALF...) fraction of a dot: left out, a load kept the live one and the picture drifted (bfuzz undo-mismatch)
            w.Write(Ppu.OamHigh);
            Ppu.SaveScanState(w);
            w.Write(dmaHeld); w.Write(dmaHalted); w.Write(dmaAwake);
            w.Write(hdmaDelay); w.Write(irqLateNow); w.Write(preTicked); w.Write(halfPhase); w.Write(Ppu.DsLcdOnGrid);
        }
        return ms.ToArray();
    }

    public void LoadState(byte[] state)
    {
        using var r = new BinaryReader(new MemoryStream(state));
        if (r.ReadUInt32() != 0x54534247) throw new InvalidDataException("Not a BrokenNes Game Boy state.");
        int version = r.ReadInt32();
        if (version is not (1 or 2 or 3 or 8 or 9 or 10 or StateVersion)) throw new InvalidDataException(version is >= 4 and <= 7 ? "A Game Boy state written by an unmerged work branch (version " + version + "): not supported." : "Not a BrokenNes Game Boy state.");
        Core.LoadState(r); Ppu.LoadState(r); Apu.LoadState(r); Cart.LoadState(r); clockAccumulator = 0;
        r.ReadBytes(wram.Length).CopyTo(wram, 0); r.ReadBytes(hram.Length).CopyTo(hram, 0);
        ie = r.ReadByte(); iflag = r.ReadByte(); wramBank = r.ReadInt32(); joypSelect = r.ReadByte();
        divCounter = r.ReadUInt16(); tima = r.ReadByte(); tma = r.ReadByte(); tac = r.ReadByte(); timaState = r.ReadInt32();
        sb = r.ReadByte(); sc = r.ReadByte(); serialBits = r.ReadInt32(); serialCounter = r.ReadInt32();
        {
            bool f0 = r.ReadBoolean(); int f1 = r.ReadInt32(), f2 = r.ReadInt32(); r.ReadUInt16(); dmaReg = r.ReadByte();
            if (version >= 8) { dmaRunning = f0; dmaStartPos = f1; dmaPos = f2; }
            else
            {
                // Up to version 3: active flag, cycles until the (re)start, index of the next byte.
                dmaRunning = f0 || f1 > 0;
                dmaPos = f0 ? (f2 - 1) & 0xFF : f1 == 1 ? 0xFF : DmaIdle;
                dmaStartPos = f0 && f1 > 0 ? (dmaPos + f1) & 0xFF : 0;
            }
        }
        key1 = r.ReadByte(); hdmaActive = r.ReadBoolean(); hdmaRequest = r.ReadBoolean(); hdmaBlocks = r.ReadInt32(); hdmaSrc = r.ReadUInt16(); hdmaDst = r.ReadUInt16();
        DoubleSpeed = r.ReadBoolean(); Ppu.DoubleSpeedClock = DoubleSpeed; preTicked = false; CycleCount = r.ReadInt64();
        if (version >= 2)
        {
            r.ReadBytes(Ppu.FrameBuffer.Length * 4).CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(Ppu.FrameBuffer.AsSpan()));
            r.ReadBytes(Ppu.ShadeBuffer.Length).CopyTo(Ppu.ShadeBuffer, 0);
        }
        if (version >= 8) { io72 = r.ReadByte(); io73 = r.ReadByte(); io74 = r.ReadByte(); io75 = r.ReadByte(); }
        else io72 = io73 = io74 = io75 = 0;
        dotAcc = version >= 3 ? r.ReadDouble() : 0;
        if (version >= 8) r.ReadBytes(Ppu.OamHigh.Length).CopyTo(Ppu.OamHigh, 0); else Array.Clear(Ppu.OamHigh);
        if (version >= 8) Ppu.LoadScanState(r); else Ppu.ResetScanState(dmaPos < 0xA0);
        if (version < 8) Apu.DivLevel((divCounter >> ApuBit & 1) != 0);   // older states: the sound unit never stored the DIV bit's level
        if (version >= 8) { dmaHeld = r.ReadBoolean(); dmaHalted = r.ReadInt32(); dmaAwake = r.ReadInt32(); } else { dmaHeld = false; dmaHalted = 0; dmaAwake = 2; }
        if (version >= 9) { hdmaDelay = r.ReadInt32(); irqLateNow = r.ReadByte(); } else { hdmaDelay = 0; irqLateNow = 0; }
        if (version >= 10) preTicked = r.ReadBoolean();   // older states: saved between instructions with no mid-dot write pending
        halfPhase = version >= 11 ? r.ReadBoolean() : DoubleSpeed;   // older states: the t016 rule (phase = double speed)
        Ppu.DsLcdOnGrid = version >= 11 && r.ReadBoolean();
    }
}
