namespace NesEmulator
{
public interface IBus
{
	byte Read(ushort address);
	void Write(ushort address, byte value);
}

/// <summary>The debugger's view of the NES CPU bus (Windows/NesEmulator/debug). Installed only while a read or write watch is set:
/// <see cref="Bus.DebugTap"/> is null otherwise, and the bus pays one null test on its slow path (the page-table RAM path pays nothing).</summary>
public interface IBusDebugTap
{
	/// <summary>A CPU read that reached the slow path (every register, cartridge and, while the RAM pages are masked, RAM read), with the value read.</summary>
	void OnRead(ushort address, byte value);
	/// <summary>A CPU write that reached the slow path, after it landed.</summary>
	void OnWrite(ushort address, byte value);
	/// <summary>A CPU write that reached the slow path, before it lands: the debugger's write hooks may change <paramref name="value"/>, or
	/// drop the write (false). Default: every write lands as it is.</summary>
	bool BeforeWrite(ushort address, ref byte value) => true;
	/// <summary>An OAM DMA from CPU page <paramref name="page"/> was just copied (256 bytes read by the DMA, written to OAM).</summary>
	void OnOamDma(byte page);
	/// <summary>A DMC sample fetch halted the CPU on its read of <paramref name="address"/> (the precise-DMA model; the hardware checks of D4
	/// count the controller and $2007 reads a DMC DMA actually lands on). Called before the read itself.</summary>
	void OnDmcDmaHalt(ushort address);
}

/// <summary>The debugger's per-instruction hook on the NES (<see cref="NES.DebugHook"/>; null = no debugger, one null test per instruction).</summary>
public interface INesInstructionHook
{
	/// <summary>Called before each <c>ExecuteInstruction</c> with the CPU cycle the instruction starts on (may block: a breakpoint parks the emulation thread here).</summary>
	void BeforeInstruction(long cpuCycle);
}

/// <summary>
/// The switches of the NES-LAZY climb (docs/projects/cognitive-climb; model C:/BrokenNes-work/cog/NES-LAZY/MODEL.md, round 1): one per ticket,
/// on by default when listed in <see cref="DefaultOn"/>. One source, two flavours. In a timed build (and the app, the plugin, Lite) a switch is a <c>static readonly</c> read once
/// from the environment (<c>NESLAZY=LOOP,PRGPAGES</c> or <c>NESLAZY_LOOP=1</c>), so the JIT folds <c>bus.Lazy.Loop</c> to a constant. In a twin
/// build (NES_TWIN: Workshop) it is a field of the machine fixed when its bus is built, so one process can hold a reference machine (all off)
/// and a candidate (some on) side by side: the twin sets <see cref="NextSpec"/> before it builds each one.
/// </summary>
public sealed class NesLazySwitches
{
	public static readonly string[] Names = { "LOOP", "MMC5DEBT", "PRGPAGES", "APUDEBT", "CHRPAGES", "PPUDEBT", "PPURUN", "APURUN" };
	/// <summary>The switches on when the environment names none (NESLAZY / NESLAZY_&lt;name&gt; unset): the ones that won their fleet A/Bs
	/// (docs/projects/nes-lazy-switches.md). NESLAZY_&lt;name&gt;=0 turns one off; NESLAZY=NONE turns them all off.</summary>
	public static readonly string[] DefaultOn = { "LOOP", "MMC5DEBT", "PRGPAGES", "APUDEBT", "CHRPAGES", "PPUDEBT", "PPURUN", "APURUN" };
	private static bool FromEnvironment(string name)
	{
		try
		{
			string? one = System.Environment.GetEnvironmentVariable("NESLAZY_" + name);
			if (one == "1") return true;
			if (one == "0") return false;
			string? all = System.Environment.GetEnvironmentVariable("NESLAZY");
			if (all != null) return System.Array.IndexOf(all.ToUpperInvariant().Split(',', ';', ' '), name) >= 0;   // NESLAZY="" or "NONE" = all off
			return System.Array.IndexOf(DefaultOn, name) >= 0;
		}
		catch { return System.Array.IndexOf(DefaultOn, name) >= 0; }
	}
#if NES_TWIN
	public const string Flavour = "instance";
	private readonly bool loop, mmc5Debt, prgPages, apuDebt, chrPages, ppuDebt, ppuRun, apuRun;
	/// <summary>The switches of the next machine built on this thread ("" = all off; null = the environment's). The twin sets it per machine.</summary>
	[System.ThreadStatic] public static string? NextSpec;
	private NesLazySwitches(string? spec)
	{
		bool On(string name) => spec == null ? FromEnvironment(name) : System.Array.IndexOf(spec.ToUpperInvariant().Split(',', ';', ' '), name) >= 0;
		loop = On("LOOP"); mmc5Debt = On("MMC5DEBT"); prgPages = On("PRGPAGES"); apuDebt = On("APUDEBT"); chrPages = On("CHRPAGES"); ppuDebt = On("PPUDEBT"); ppuRun = On("PPURUN"); apuRun = On("APURUN");
	}
	internal static NesLazySwitches ForNewBus() => new NesLazySwitches(NextSpec);
	public bool Loop => loop; public bool Mmc5Debt => mmc5Debt; public bool PrgPages => prgPages; public bool ApuDebt => apuDebt; public bool ChrPages => chrPages; public bool PpuDebt => ppuDebt; public bool PpuRun => ppuRun; public bool ApuRun => apuRun;
#else
	public const string Flavour = "static";
	private static readonly bool s_loop = FromEnvironment("LOOP"), s_mmc5Debt = FromEnvironment("MMC5DEBT"), s_prgPages = FromEnvironment("PRGPAGES"), s_apuDebt = FromEnvironment("APUDEBT"), s_chrPages = FromEnvironment("CHRPAGES"), s_ppuDebt = FromEnvironment("PPUDEBT"), s_ppuRun = FromEnvironment("PPURUN"), s_apuRun = FromEnvironment("APURUN");
	private static readonly NesLazySwitches Shared = new NesLazySwitches();
	private NesLazySwitches() { }
	internal static NesLazySwitches ForNewBus() => Shared;
	public bool Loop => s_loop; public bool Mmc5Debt => s_mmc5Debt; public bool PrgPages => s_prgPages; public bool ApuDebt => s_apuDebt; public bool ChrPages => s_chrPages; public bool PpuDebt => s_ppuDebt; public bool PpuRun => s_ppuRun; public bool ApuRun => s_apuRun;
#endif
	/// <summary>The switches that are on, comma separated ("" = none).</summary>
	public string Describe()
	{
		var on = new System.Collections.Generic.List<string>();
		if (Loop) on.Add("LOOP"); if (Mmc5Debt) on.Add("MMC5DEBT"); if (PrgPages) on.Add("PRGPAGES"); if (ApuDebt) on.Add("APUDEBT"); if (ChrPages) on.Add("CHRPAGES"); if (PpuDebt) on.Add("PPUDEBT"); if (PpuRun) on.Add("PPURUN"); if (ApuRun) on.Add("APURUN");
		return string.Join(",", on);
	}
}

public class Bus : IBus
{
		// === Page Table ===
		// 256 pages of 256 bytes each cover full 64KB CPU address space.
		// Pages pointing to internal RAM or other linear data regions allow direct index without mirror masking.
		// Callback pages fall back to branch logic for PPU/APU/cartridge access.
		private struct Page { public byte[]? data; public int offset; public bool writable; }
		private Page[] pages = new Page[256];
		private bool pageTableInitialized;
		private void BuildPageTable()
		{
			// Internal 2KB RAM mirrored every 0x0800 up to 0x1FFF
			for (int p = 0x00; p <= 0x1F; p++)
			{
				pages[p].data = ram; // single backing array
				pages[p].offset = (p % 0x08) * 0x100; // mirror by 2KB (8 pages)
				pages[p].writable = true;
			}
			// PPU registers 0x2000-0x3FFF mirrored every 8 bytes: leave as callback (data=null)
			for (int p = 0x20; p <= 0x3F; p++) pages[p] = default;
			// APU + IO + Expansion 0x4000-0x5FFF remain callback (future fine pages possible)
			for (int p = 0x40; p <= 0x5F; p++) pages[p] = default;
			// Cartridge space 0x6000-0xFFFF: callback (mappers may later patch with direct data spans for common banks)
			for (int p = 0x60; p <= 0xFF; p++) pages[p] = default;
			pageTableInitialized = true;
		}

		// --- Lightweight instrumentation ---
		public struct Instrumentation
		{
			public long Reads; public long Writes; public long ApuSteps; public long OamDmaWrites; public long BatchFlushes;
			public void Reset(){ Reads=Writes=ApuSteps=OamDmaWrites=BatchFlushes=0; }
			public Instrumentation Snapshot() => this; // value copy
		}
		private Instrumentation instr;
		public Instrumentation GetInstrumentation() => instr.Snapshot();
#if NES_TWIN
		/// <summary>The NES-LAZY measuring tap (board/NesTwin.cs): the twin's hashes and the bench's census. Null unless <c>--nestwin</c> or
		/// <c>--nesbench --census</c> installed one: one null test at the head of the slow read and slow write paths, none on the RAM path.</summary>
		public NesTwinTap? Twin;
		private bool twinSkip;   // one shot: the slow read TwinReadSlow is making for itself (reads nested deeper are recorded)
		private long twinCycleOverride = -1;
		/// <summary>The CPU cycle of the bus access being made (inside a precise instruction: its start + accesses made + cycles halted - 1; inside
		/// an instruction's tail or an OAM DMA: the cycle that loop is on).</summary>
		internal long TwinCycle => twinCycleOverride >= 0 ? twinCycleOverride : instructionStartCycle + preciseAccessCycles + preciseStallCycles - 1;
		/// <summary>The CPU cycle the running instruction (or interrupt sequence) started on.</summary>
		internal long TwinInstructionCycle => instructionStartCycle;
		/// <summary>Planted divergences for the twin's self-test (<c>--nestwin --plant</c>): 0 = none. Test only; never set in a normal run.</summary>
		public int TwinPlantStatusDots, TwinPlantDmcStall;
		/// <summary>More planted divergences (MODEL.md section 5's own and the skeptic's): every read sees the PPU N dots later (PreDotsRead + N);
		/// PRG reads do not refresh the open-bus latch; PPU register writes land N dots early; the MMC5's sound is never stepped. 0 = none.</summary>
		public int TwinPlantPreRead, TwinPlantOpenBus, TwinPlantPpuWriteDots, TwinPlantMmc5Skip;
		/// <summary>Planted bug for NES-LAZY t004 (<c>--plant apuhorizon:N</c>, with <c>--switches APUDEBT</c>): the APU debt may run N cycles past its horizon,
		/// so a frame event or a DMC fetch runs up to N cycles late (the forced-sync check is off under it, so the streams must find it). 0 = off.</summary>
		public int TwinPlantApuHorizon;
		private int twinRealHorizon;
		private ushort twinWriteAddress;
		/// <summary>How many times a planted divergence changed what this machine did (0 on a machine with no plant: the plant's hardware was never used).</summary>
		public long TwinFired;
		/// <summary>What the savestate does not hold and a lazy core could get wrong: the MMC5's sound channels and the PPU's unserialised latches.
		/// The twin folds it into its S stream beside the savestate (a core with debt must be level before it answers).</summary>
		public string TwinExtraState() { Mmc5Level(); return "mmc5audio{" + (mmc5Audio?.TwinState() ?? "") + "} ppu{" + ((ppu as PPU_FIX)?.TwinExtraState() ?? "") + "}"; }
		/// <summary>The MMC5 sound's planted divergence (its frame counter reloads N cycles late). Test only.</summary>
		public int TwinPlantMmc5Frame { set { Mmc5Level(); if (mmc5Audio != null) mmc5Audio.TwinPlantFrame = value; } }
		/// <summary>Planted bug for <c>--mmc5fuzz</c>'s drain operation: the MMC5 level mixed into the samples <see cref="GetAudioSamples"/> returns is the one of
		/// the drain before. Nothing else shows it (not $5015, not <see cref="GetExpansionAudioSample"/>, not the state).</summary>
		public int TwinPlantMmc5Mix; private float twinLastMix;
#endif
		public void ResetInstrumentation() => instr.Reset();
		// Open bus: real hardware has no "return 0" for unmapped reads - the data bus simply
		// holds whatever byte was last driven onto it (decaying after ~600ms with no activity,
		// which isn't modeled here; this is the same no-decay approximation most emulators use).
		// Updated on every successful read/write so an unmapped-address read can fall back to it.
		private byte lastBusValue = 0;
		// Exposed so PPU cores can return real open-bus behavior for write-only/unimplemented
		// PPU registers ($2000/$2001/$2003/$2005/$2006) instead of a hardcoded 0.
		public byte GetOpenBus() => lastBusValue;
		// Restores the open-bus value from a savestate - SaveState()/LoadState() previously dropped
		// this silently (it lives on Bus, not inside any CPU/PPU/APU core's own GetState()), so a
		// reload always reset it to 0 regardless of what the live bus was last driven with.
		public void SetOpenBus(byte value) => lastBusValue = value;
		// Accumulated CPU stall cycles injected by hardware operations (e.g., OAM DMA) for fast-path approximations.
		internal int PendingCpuStallCycles = 0;
		public int ConsumePendingCpuStallCycles(){ int c = PendingCpuStallCycles; PendingCpuStallCycles = 0; return c; }
		// A DMC sample fetch halts the CPU while the APU takes the bus. Like OAM DMA's stall this is
		// real hardware behavior, not a speed/accuracy trade-off, so it is unconditional. The exact
		// cost is 3-4 cycles depending on where the request lands relative to the CPU's read/write
		// cycle (and as little as 2 when it collides with an OAM DMA); a flat 4 is the standard
		// approximation and is what the batched CPU->APU stepping here can actually express - the
		// APU only runs after the CPU has already executed its cycles, so the stall is accounted at
		// the next FlushBatch rather than injected mid-instruction. That makes the *aggregate* cycle
		// budget correct (the CPU no longer gets free work during every DMA) without being able to
		// place the stolen cycle exactly; tests that check which specific cycle a DMA steals still
		// need genuine mid-instruction interleaving.
		public void AddDmcDmaStallCycles(int cycles = 4)
		{
			// Inside a precise window the DMC's stall is applied on the spot by PreciseTick, so it
			// goes to its own counter. Critically this keeps it separate from OAM DMA's 513-cycle
			// stall, which shares PendingCpuStallCycles but must keep landing exactly where it
			// always has (see CpuFastOamDmaStall) - letting PreciseTick swallow that one instead
			// measurably breaks NMI timing.
			if (preciseWindow) PendingDmcStallCycles += cycles; else PendingCpuStallCycles += cycles;
		}
		private int PendingDmcStallCycles;
		// A DMC sample fetch requested under PPU_FIX's precise stepping: serviced at the CPU's next READ,
		// as on hardware - see PreciseTick.
		private bool dmcDmaPending;
		private ushort preciseReadAddress; // the address of the read PreciseTick is stepping for
		/// <summary>A requested DMC fetch not yet serviced - savestated, as it can span a frame boundary.</summary>
		public bool DmcDmaPending { get => dmcDmaPending; set => dmcDmaPending = value; }
		/// <summary>APU_FIX's DMC asks for its sample byte. Under precise stepping the CPU is halted at its next
		/// read cycle (see PreciseTick); otherwise the flat 4-cycle stall is added as before.</summary>
		public void RequestDmcDma() { if (PreciseSteppingActive) dmcDmaPending = true; else AddDmcDmaStallCycles(); }

		// === Precise-DMA window ===
		// The batched CPU->PPU/APU model above runs a whole instruction (in fact up to ~24 cycles
		// of them) before the APU gets to see those cycles, so a DMC sample fetch always lands
		// late: its bus read updates the open bus *after* the CPU reads that should have observed
		// it, and its stall cycles apply at the next batch boundary instead of the exact cycle.
		// When NES.RunFrame predicts a fetch is imminent (see IDmcDmaSchedulable) it opens this
		// window for one instruction, and every CPU bus access then advances PPU/APU by exactly
		// one CPU cycle first - the 6502 performs one bus access per cycle, so access count is
		// cycle position. That places the fetch on its real cycle without per-cycle interleaving
		// anywhere else: the window is armed for well under 1% of instructions, and when it's
		// closed the only cost on the hot path is the predictable `preciseWindow` branch below.
		private bool preciseWindow;
		private bool insidePreciseTick; // re-entrancy guard: the DMA's OWN bus read must not re-tick
		// Kept separate because they mean different things to the caller: AccessCycles are cycles
		// the CPU itself spent (so they offset against the instruction's own cycle count), while
		// StallCycles are cycles the CPU was halted for (pure extra elapsed time on top of it).
		private int preciseAccessCycles;
		private int preciseStallCycles;

		/// <summary>
		/// The active APU if it can predict its DMC fetches, else null (which leaves NES.RunFrame
		/// on its plain batched path). Resolved per frame rather than cached on core-switch since
		/// the APU core can be swapped from many places, including savestate loads.
		/// </summary>
		public IDmcDmaSchedulable? GetDmcSchedulable() { SyncApu(); return activeApu as IDmcDmaSchedulable; }

		public void BeginPreciseWindow() { preciseWindow = true; preciseAccessCycles = 0; preciseStallCycles = 0; }

		// Absolute CPU cycle at which the current instruction started (-1 = unknown), and the bus
		// access count at that moment; together they give the cycle of any access inside the
		// instruction without adding work to Read/Write, which already count accesses.
		private long instructionStartCycle = -1;
		private long accessCountAtInstructionStart;
		/// <summary>PPU_FIX's dot counter as the current instruction started (-1 = unknown).</summary>
		public long InstructionStartDot = -1;
		/// <summary>Called by NES.RunFrame before each instruction with the absolute CPU cycle it starts on.</summary>
		public void MarkInstructionStart(long cpuCycle)
		{
			instructionStartCycle = cpuCycle;
			accessCountAtInstructionStart = instr.Reads + instr.Writes;
			// A write that landed past its own cycle already ran this instruction's first dot(s) - count from the true start.
			InstructionStartDot = ppu is IPpuFixTiming fixPpu ? fixPpu.DotCounter + (preciseCarryDots < 0 ? preciseCarryDots : 0) : -1;
		}
		/// <summary>The CPU cycle of the bus access being performed now, or -1 when the run path does not mark instructions (PPU_MES010's doubled-$2007-read rule).</summary>
		public long CurrentCpuAccessCycle => instructionStartCycle < 0 ? -1 : CurrentAccessCycle();
		// The access being performed now: it has already been counted, hence the -1.
		private long CurrentAccessCycle() => instructionStartCycle + (instr.Reads + instr.Writes - accessCountAtInstructionStart - 1);
		// Parity alignment between NES.globalCpuCycle's origin and the hardware get/put phase.
		// 1: Mesen 2.1.1 numbers the first opcode fetch cycle 7 where globalCpuCycle (with the 8-cycle
		// reset sequence) has 8, so its 'odd' is our even. At 0 every DMA whose parity mattered took the
		// other length and slipped the whole machine a cycle against the PPU from the first frame on.
		public static int OamDmaParityOffset = 1;

		/// <summary>
		/// Set by NES.RunFrame for the frame: true when the PPU is caught up after every instruction
		/// (or within it, in precise mode), so at any CPU access it is at most one instruction
		/// behind. PPU_FIX gates timing-sensitive models on it - see its CollideDataAccessWithRender.
		/// </summary>
		public bool PpuCaughtUpPerInstruction;

		/// <summary>
		/// Closes the window. accessCycles = CPU cycles advanced by bus accesses (one per access);
		/// stallCycles = extra cycles PPU/APU advanced while the CPU sat halted for a DMA.
		/// </summary>
		/// <summary>DMA cycles the CPU has spent halted so far in the running precise instruction (0 outside precise stepping).</summary>
		public int InstructionStallCycles => preciseWindow ? preciseStallCycles : 0;
		public (int accessCycles, int stallCycles) EndPreciseWindow()
		{
			preciseWindow = false;
			if (preciseCarryDots > 0) { ppu!.Step(preciseCarryDots); preciseCarryDots = 0; } // a negative carry (dots already run ahead) is repaid by the next access
			return (preciseAccessCycles, preciseStallCycles);
		}

		// Where in a CPU cycle the bus access falls, in PPU dots. The 3 dots of each cycle used to be
		// stepped entirely BEFORE the access, which left register writes landing a whole CPU cycle
		// (3 dots) later than Mesen 2.1.1 on every one of Bayou Billy's 270 per-line $2005 writes.
		// Each access now sees a set number of its cycle's dots (below); the rest carry to the next
		// access (settled at the end of the instruction, so per-instruction totals are unchanged).
		// A first fit (reads 2, writes 0) matched Bayou's write dots and Zelda II's sprite-0-polled
		// title split, but was made while the CPU/PPU phase was a whole cycle out (fixed since: 8-cycle
		// reset sequence, OAM DMA parity, dot-exact interrupt landing). Refitted with the phase right,
		// input fed on Mesen's schedule, and EVERY frame compared rather than one in 30: reads see 1 dot
		// of their cycle, as in Mesen's master-clock model, and every write - PPU and mapper registers
		// alike - takes effect 4 dots in, one dot into the following cycle. That extra dot is what
		// PPU_FIX's background fetches need (they latch on the first dot of each 2-dot fetch where the
		// hardware latches on the second) to see a mid-line write where Mesen 2.1.1 does. One uniform
		// rule replaced per-register fits: frame by frame on the four games with mid-line raster
		// effects, Bayou Billy 0 -> 61/61 exact, Lifeforce 38 -> 57/61, Kirby 23 -> 32/61, Mega Man 3
		// unchanged; no certified game moved. A write landing past its own cycle borrows those dots
		// from the next access (preciseCarryDots goes negative), so each instruction still totals
		// exactly 3 dots a cycle.
		private const int PreDotsRead = 1, PreDotsWrite = 4;
		// $2002 reads see 3 dots more than that: Mesen 2.1.1's own read log stamps a PPUSTATUS read 3 dots
		// later in its cycle than PreDotsRead places it. That decides whether a sprite-0 hit or VBlank
		// raised in those dots is seen. Lifeforce polls for a sprite-0 hit at x=0 that rises on dot 1 of
		// the line. Mesen's read catches it and BrokenNes's didn't, so it left its loop 14 cycles late
		// and the sprite-disabling write missed the next row. Measured 0/1/2/3: every-frame Lifeforce
		// 57/57/58/61 of 61 with Kirby, Bayou and Mega Man 3 unchanged, and all 15 certified games 59/59
		// in both timing modes at 3.
		private const int StatusReadExtraDots = 3;
		private int preciseCarryDots;
		/// <summary>For CPU_FIX's interrupt-poll timing: the bus access of the running instruction the PPU/APU is
		/// being stepped for (0-based); int.MaxValue in precise mode outside the window (the instruction's tail);
		/// -1 when not in precise stepping at all.</summary>
		public int PreciseInterruptPhase => preciseWindow ? preciseAccessCycles : (PreciseSteppingActive ? int.MaxValue : -1);
		/// <summary>Set by NES.RunFrame per frame (and its idle and event paths). Setting it also re-decides NES-LAZY t004 (APUDEBT), which runs only
		/// under precise stepping.</summary>
		public bool PreciseSteppingActive { get => preciseSteppingActive; set { preciseSteppingActive = value; if (Lazy.ApuDebt) RefreshLazyApu(); } }
		private bool preciseSteppingActive;
		/// <summary>Dots already run ahead for the next access (a write landing past its cycle leaves this negative
		/// across an instruction boundary) - part of the machine's timing, so savestated.</summary>
		public int PreciseCarryDots { get => preciseCarryDots; set => preciseCarryDots = value; }
		// Halt, dummy, then the sample read on the next get cycle: 3 cycles when that is the one right
		// after the dummy, 4 when an alignment cycle is needed.
#if NES_TWIN
		private int DmcDmaLength(long haltCycle) { if (TwinPlantDmcStall != 0) TwinFired++; return (((haltCycle + 2 + OamDmaParityOffset) & 1) == 0 ? 3 : 4) + TwinPlantDmcStall; }   // + the planted stall (0 unless the twin's self-test set it)
#else
		private int DmcDmaLength(long haltCycle) => ((haltCycle + 2 + OamDmaParityOffset) & 1) == 0 ? 3 : 4;
#endif
		/// <summary>The cycles a precise instruction spent that CPU_FIX made no bus access for - dummy reads it
		/// doesn't model (PLA's, RTS's, an implied op's second fetch) - run one at a time after its window closes,
		/// as the reads they are: a DMC DMA pending at one halts the CPU there, as it would on the dummy read.
		/// Flushing them as one lump let a fetch requested during them wait for the next instruction's opcode
		/// fetch - a cycle late, with the other stall length. Returns cycles run: cycles plus any DMA stall.</summary>
		/// <remarks>Not when the instruction's last access was a write (PHA, STA abs,X, RMW...): its unmodelled cycles
		/// came BEFORE that write on hardware, and a write ends the instruction, so the halt waits for the next opcode fetch.</remarks>
		public int RunInstructionTail(int cycles)
		{
			long c = instructionStartCycle + preciseAccessCycles + preciseStallCycles; int run = 0;
			for (int i = 0; i < cycles; i++)
			{
				if (dmcDmaPending && !lastPreciseAccessWrite)
				{
					dmcDmaPending = false;
					int dma = DmcDmaLength(c);
#if NES_TWIN
					Twin?.OnInterrupt(this, NesTwinTap.KindDmcHalt, c, 0x10000, dma);   // a halt on an unmodelled dummy read (no address)
					twinCycleOverride = c;
#endif
					for (int k = 0; k < dma; k++) TickHaltedCycle();
					c += dma; run += dma;
				}
#if NES_TWIN
				twinCycleOverride = c;
#endif
				TickHaltedCycle(); c++; run++;
			}
#if NES_TWIN
			twinCycleOverride = -1;
#endif
			return run;
		}
		private bool oamDmaPending; private long oamDmaWriteCycle; private int oamDmaPage = -1; private bool lastPreciseAccessWrite;
		// One DMA cycle with the CPU halted: the PPU/APU advance a cycle (settling any dots a write borrowed).
		private void TickHaltedCycle() { if (lzOn) { LazyHaltedCycles(1); return; } int dots = 3 + preciseCarryDots; preciseCarryDots = 0; if (dots > 0) ppu!.Step(dots); else preciseCarryDots = dots; StepAPU(1); }
		/// <summary>Runs an OAM DMA started by the instruction that just finished, cycle by cycle, following
		/// Mesen 2.1.1's DMA loop: a halt cycle, then 256 get/put read-write pairs, aligned to get cycles. A DMC
		/// fetch requested meanwhile uses the DMA's cycles as its own halt and dummy cycles and then takes a get
		/// cycle from it (usually costing 2 cycles, not a separate 3-4 cycle stall) - one landing inside Kirby's
		/// per-frame sprite DMA was stalled again after it, putting the rest of the frame a cycle off Mesen's.
		/// Returns the cycles run. The sprite copy itself already happened at the $4014 write.</summary>
		public int RunPendingOamDma()
		{
			if (!oamDmaPending) return 0;
			oamDmaPending = false;
			long c = oamDmaWriteCycle + 1;
			bool dmcRunning = dmcDmaPending, needHalt = false, needDummy = dmcDmaPending; dmcDmaPending = false;
			TickHaltedCycle(); c++; int cycles = 1; // halt (also the DMC's, if one was already waiting)
			if (dmcDmaPending) { dmcDmaPending = false; dmcRunning = true; needHalt = true; needDummy = true; }
			int spriteCounter = 0; bool spriteActive = true;
			while (dmcRunning || spriteActive)
			{
				bool get = ((c + OamDmaParityOffset) & 1) == 0, dmcRead = false, dmaPut = false;
				int dmaIndex = (spriteCounter >> 1);
#if NES_TWIN
				twinCycleOverride = c;
#endif
				if (get) { if (dmcRunning && !needHalt && !needDummy) dmcRead = true; else if (spriteActive) spriteCounter++; }
				else if (spriteActive && (spriteCounter & 1) == 1) { dmaPut = true; if (++spriteCounter == 512) spriteActive = false; }
				if (needHalt) needHalt = false; else if (needDummy) needDummy = false;
				TickHaltedCycle(); c++; cycles++;
				if (dmaPut && oamDmaPage >= 0)
				{
					// Mesen 2.1.1's DMA: the byte read on the get cycle goes to $2004 on the put cycle, through the PPU's
					// own $2004 rules (a put while rendering is lost and only bumps OAMADDR).
					bool wasIn = insidePreciseTick; insidePreciseTick = true;
					if (lzOn && lzPpu!.QuietUntil(lzPos))
					{
						// PPUDEBT: in the vertical blank the put needs no catch-up (a source page in PPU space levels it by itself, before the put as always)
						byte q = Read((ushort)((oamDmaPage << 8) | dmaIndex)); lzPpu.WriteOamDmaByteQuiet(q, lzPos);
						insidePreciseTick = wasIn;
					}
					else
					try { byte b = Read((ushort)((oamDmaPage << 8) | dmaIndex)); if (lzOn) SyncPpu(); ((PPU_FIX)ppu!).WriteOamDmaByte(b); }
					finally { insidePreciseTick = wasIn; }
				}
#if NES_TWIN
				if (dmcRead) Twin?.OnInterrupt(this, NesTwinTap.KindDmcInOamDma, c - 1, 0, 0);   // the DMC's fetch took this get cycle from the DMA
#endif
				if (dmcRead) dmcRunning = false;
				if (dmcDmaPending) { dmcDmaPending = false; dmcRunning = true; needHalt = true; needDummy = true; }
			}
#if NES_TWIN
			twinCycleOverride = -1;
			Twin?.OnInterrupt(this, NesTwinTap.KindOamDma, oamDmaWriteCycle, oamDmaPage & 0xFF, cycles);
#endif
			oamDmaPage = -1;
			return cycles;
		}
		private void PreciseTick(bool isWrite)
		{
			if (insidePreciseTick) return;
			insidePreciseTick = true;
			// A pending DMC DMA halts the CPU on this read: halt cycle, dummy cycle, then the sample
			// read on the next "get" cycle (1 alignment cycle if needed) - 3 or 4 cycles, all BEFORE the
			// CPU's own read happens. Get cycles are Mesen's even cycles (OamDmaParityOffset maps ours).
			// Stalling right after whichever access triggered it, read or write, for a flat 4 cycles put
			// Kirby's DMC stalls a cycle or an instruction off Mesen's and moved its status-bar split.
			if (!isWrite && dmcDmaPending)
			{
				dmcDmaPending = false;
				DebugTap?.OnDmcDmaHalt(preciseReadAddress);   // the debugger's checks (null when none is armed; this branch is the rare DMC halt)
				int dma = DmcDmaLength(instructionStartCycle + preciseAccessCycles + preciseStallCycles);
#if NES_TWIN
				Twin?.OnInterrupt(this, NesTwinTap.KindDmcHalt, instructionStartCycle + preciseAccessCycles + preciseStallCycles, preciseReadAddress, dma);
#endif
				int dots = dma * 3 + preciseCarryDots; preciseCarryDots = 0;
				if (dots > 0) ppu!.Step(dots);
				StepAPU(dma);
				preciseStallCycles += dma;
				// The halt and dummy cycles re-read the address the CPU was about to read. For a controller
				// port that is one extra shift-register clock (the reads before the DMC's own fetch run
				// back to back, so they clock it once), which deletes a bit: NTSC's DPCM controller glitch,
				// as Mesen 2.1.1 models it. Kirby reads the pad twice to catch exactly this; without it the
				// two reads agreed where Mesen's disagreed, and its input handling took another path.
				if (preciseReadAddress == 0x4016) input.Read4016(lastBusValue);
				else if (preciseReadAddress == 0x4017) input2.Read4016(lastBusValue);
			}
			lastPreciseAccessWrite = isWrite;
#if NES_TWIN
			int pre = isWrite ? PreDotsWrite : PreDotsRead + TwinPlantPreRead;   // + the planted dot(s): 0 unless the twin's self-test set them
			if (TwinPlantPreRead != 0 && !isWrite) TwinFired++;
			if (isWrite && TwinPlantPpuWriteDots != 0 && twinWriteAddress >= 0x2000 && twinWriteAddress < 0x4000) { pre -= TwinPlantPpuWriteDots; TwinFired++; }
#else
			int pre = isWrite ? PreDotsWrite : PreDotsRead;
#endif
			int now = preciseCarryDots + pre; preciseCarryDots = 3 - pre;
			if (now > 0) ppu!.Step(now); else preciseCarryDots += now; // a write landing past its own cycle borrows from the next
			StepAPU(1); preciseAccessCycles++;
			// If that cycle triggered a DMA, the CPU is halted for its duration right here - so
			// advance PPU/APU across the stall while the CPU stands still, which is exactly what
			// the DMA does on hardware. Outside this window the same cycles get consumed at the
			// next FlushBatch instead (see ConsumePendingCpuStallCycles).
			int stall = PendingDmcStallCycles;
			if (stall > 0)
			{
				PendingDmcStallCycles = 0;
				if (preciseCarryDots > 0) { ppu!.Step(preciseCarryDots); preciseCarryDots = 0; }
				ppu!.Step(stall * 3);
				StepAPU(stall);
				preciseStallCycles += stall;
			}
			insidePreciseTick = false;
		}
		// Count a PPU/APU batch flush
		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
		public void CountBatchFlush() { instr.BatchFlushes++; }
		/// <summary>NES-LAZY t001 (<c>NESLAZY_LOOP</c>): true when <c>FlushBatch(0)</c> with no pending stall does nothing but the PPU_FIX
		/// held-MMC3 release test, the counter and <c>NotePpuProgress</c>: PPU_FIX (Step(0) = that test only), the exact APU_FIX (Step(0)
		/// returns at once; its subclasses hide Step), no CPU-clocked mapper (ClockMapper(0) re-drives the IRQ line). MMC5Audio.Step(0) is an
		/// empty loop. Read once per RunFrame: none of these change inside a frame.</summary>
		internal bool ZeroFlushIsTrivial => ppu is PPU_FIX && cpu is CPU_FIX && activeApu != null && activeApu.GetType() == typeof(APU_FIX) && clockedMapper == null;
		// Core dictionaries
		private readonly System.Collections.Generic.Dictionary<string, ICPU> _cpuCores; // eager for now
		// Lazy APU & PPU: cache types and create instances on demand to avoid early large buffer allocations
		private readonly System.Collections.Generic.Dictionary<string, System.Type> _apuTypes;
		private readonly System.Collections.Generic.Dictionary<string, IAPU> _apuInstances = new(System.StringComparer.OrdinalIgnoreCase);
		// Lazy PPU: cache types and create instances on demand to avoid early large buffer allocations
		private readonly System.Collections.Generic.Dictionary<string, System.Type> _ppuTypes;
		private readonly System.Collections.Generic.Dictionary<string, IPPU> _ppuInstances = new(System.StringComparer.OrdinalIgnoreCase);
		// Active instances & public handles
		private ICPU activeCpu;
		private IPPU activePpu;
		private IAPU activeApu;
		public ICPU cpu; // points to activeCpu
		public IPPU ppu; // points to activePpu
		public IAPU apu; // points to activeApu
		public IAPU apuJank; // famiclone
		public IAPU apuQN; // QuickNes
		private readonly byte[] apuRegLatch = new byte[0x18]; // $4000-$4017 last written values
		// Which of those latches the ROM has actually written, as a bitmask over the 24 registers.
		// Without this, a core hot-swap replays the whole array - including registers the ROM never
		// touched, whose latch still reads 0 - and a write of 0 to an APU register is NOT a no-op:
		// $4000/$4004/$400C set the envelope start flag (loading the decay counter to 15), $4015
		// silences every channel, $4017 resets the frame sequencer. Those phantom writes gave the
		// incoming core state the cartridge never asked for, which showed up as pulse/noise
		// envelope volumes disagreeing with Mesen on the first frames after a swap.
		private uint apuRegLatchWritten;
		// Plugin hosts only (null otherwise: the cost is one null check per APU register write): called for every CPU
		// write to $4000-$4017 with <see cref="ApuClock"/>, the APU cycles stepped so far, so a host can replay the
		// writes on other chips at exactly the same moments. ApuClock follows what the active APU is stepped by.
		public System.Action<ushort, byte, long> ApuWriteTap;
		public long ApuClock;
		/// <summary>Copies the last value written to each APU register ($4000-$4017) into <paramref name="regs"/> and returns the bitmask of those the ROM has written.</summary>
		public uint CopyApuLatch(byte[] regs) { System.Array.Copy(apuRegLatch, regs, System.Math.Min(regs.Length, apuRegLatch.Length)); return apuRegLatchWritten; }
		/// <summary>Puts the latch back as <see cref="CopyApuLatch"/> gave it (a host that restores a saved machine: the latch is not part of the state, and a per-channel stem is made from it). Changes no APU register.</summary>
		public void SetApuLatch(byte[] regs, uint written) { System.Array.Copy(regs, apuRegLatch, System.Math.Min(regs.Length, apuRegLatch.Length)); apuRegLatchWritten = written & 0xFFFFFF; }
		// MMC5 expansion audio
		private MMC5Audio mmc5Audio;
	public Cartridge cartridge;
	public byte[] ram; //2KB RAM
	public Input input = new Input();
	// Second controller port (player 2)
	public Input input2 = new Input();
	// Global speed configuration instance (mutable toggles)
	public SpeedConfig SpeedConfig { get; } = new SpeedConfig();

	/// <summary>The NES-LAZY switches of this machine (all off unless NESLAZY names some): see <see cref="NesLazySwitches"/>.</summary>
	public readonly NesLazySwitches Lazy = NesLazySwitches.ForNewBus();
	/// <summary>NES-LAZY t005: moves on every CPU write to cartridge space ($4020+) and every state load, so PPU_FIX rebuilds its CHR / nametable page table.</summary>
	public int ChrMapSeq;

	public Bus(Cartridge cartridge)
	{
		this.cartridge = cartridge;
		clockedMapper = cartridge?.mapper as ICpuClockedMapper;
		if (cartridge?.mapper is Mapper1 mmc1) mmc1.CycleSource = () => CurrentCpuAccessCycle;
		_cpuCores = CoreRegistry.CreateInstances<ICPU>(this, "CPU_");
		_apuTypes = new System.Collections.Generic.Dictionary<string, System.Type>(CoreRegistry.ApuTypes, System.StringComparer.OrdinalIgnoreCase);
		_ppuTypes = new System.Collections.Generic.Dictionary<string, System.Type>(CoreRegistry.PpuTypes, System.StringComparer.OrdinalIgnoreCase);
		// Defaults
		// Prefer speed-optimized core (SPD) for immediate benchmarking if available; fallback to FMC then first.
		if (_cpuCores.TryGetValue("SPD", out var cpuSpd))
		{
			activeCpu = cpuSpd!;
		}
		else
		{
			activeCpu = _cpuCores.TryGetValue("FMC", out var cpuFmc)
				? cpuFmc!
				: (_cpuCores.Count > 0 ? System.Linq.Enumerable.First(_cpuCores.Values) : throw new System.Exception("No CPU cores found"));
		}
		cpu = activeCpu;
		// Prefer FMC PPU by default; fall back to any available. Create lazily, but never allow null assignment.
		activePpu = GetOrCreatePpu("FMC") ?? GetOrCreatePpu("CUBE") ?? CreateFirstAvailablePpu() ?? throw new System.Exception("No PPU cores found");
#if BROKENNES_SLIM
		NesEmulator.Systems.SlimLibrary.PowerOnPalette(activePpu);
#endif
		ppu = activePpu;
		// APU defaults (lazy)
		apu = GetOrCreateApu("FIX") ?? CreateFirstAvailableApu() ?? throw new System.Exception("No APU cores found");
		apuJank = GetOrCreateApu("FMC") ?? apu;
		apuQN = GetOrCreateApu("QN") ?? apu;
		activeApu = apuJank; // default famiclone selection
		ram = new byte[2048];
		InitializeRamPowerOnPattern(ram);
		BuildPageTable();
		// Optional: allow cores to run deferred initialization that requires a constructed Bus
		TryInitializeCores();
		// Initialize MMC5 audio with IRQ callback into CPU
		mmc5Audio = new MMC5Audio((irq) => { if (irq) cpu?.RequestIRQ(true); });
		if (Lazy.PrgPages) RefreshPrgPages();
	}

	// === NESLAZY_PRGPAGES (NES-LAZY ticket t003, docs: C:/BrokenNes-work/cog/NES-LAZY/MODEL.md) ===
	// PRG ROM reads at $8000-$FFFF served by the page table (pages[0x80..0xFF] point into cartridge.prgROM) instead of
	// ReadSlow -> Cartridge.CPURead -> IMapper.CPURead. Only for mapper types whose PRG read is a pure function of
	// (bank registers, address) with no side effect and no open bus at $8000+: exactly Mapper0, 1, 2, 3, 4, 7 and 30 without
	// flash (subclasses such as Mapper64/118/119/47 do not qualify: exact type). The pages are rebuilt after every
	// write to $8000-$FFFF (bank registers) and $5000-$5015 (the MMC5 audio PCM read mode, which watches PRG reads), on state
	// load, and when Butchering mode or the debugger tap comes or goes; while either is attached, or the MMC5 PCM read mode
	// is on, every PRG page stays on the slow path. The page record a twin sees is the same as the slow path's (see Read).
	/// <summary>Rebuilds the PRG ROM pages (NESLAZY_PRGPAGES; a no-op layout of slow-path pages when the mapper does not qualify). Public for hosts that swap the mapper.</summary>
	public void RefreshPrgPages()
	{
		var m = cartridge?.mapper;
		byte[]? rom = cartridge?.prgROM;
		bool ok = Lazy.PrgPages && m != null && rom != null && rom.Length > 0 && butcher == null && debugTap == null
			&& (mmc5Audio == null || !mmc5Audio.PcmReadMode) && PrgPagesExactMapper(m);
		for (int c = 0x80; c < 0x100; c += 0x20)   // 8 KB chunks: every qualifying mapper banks in units of 8 KB or more
		{
			ushort a = (ushort)(c << 8);
			if (ok && m!.TryCpuToPrgIndex(a, out int i0) && m.TryCpuToPrgIndex((ushort)(a + 0x1FFF), out int i1) && i1 == i0 + 0x1FFF && i0 >= 0 && i1 < rom!.Length)
				for (int p = 0; p < 0x20; p++) { pages[c + p].data = rom; pages[c + p].offset = i0 + p * 0x100; pages[c + p].writable = false; }
			else
				for (int p = 0; p < 0x20; p++) pages[c + p] = default;
		}
	}
	private static bool PrgPagesExactMapper(IMapper m)
	{
		var t = m.GetType();
		return t == typeof(Mapper0) || t == typeof(Mapper2) || t == typeof(Mapper3) || t == typeof(Mapper7)
			|| t == typeof(Mapper1) || t == typeof(Mapper4) || (t == typeof(Mapper30) && !((Mapper30)m).UsesFlash);
	}

	/// <summary>
	/// Fills power-on RAM with the repeating 8-byte pattern 00 00 00 00 FF FF FF FF, matching
	/// FCEUX's default RAMInitOption=0 (its FCEU_MemoryRand, fceu.cpp) - and, per FCEUX's own
	/// comment there, "used in FCEUX since time immemorial".
	///
	/// This is not cosmetic. Several real games read uninitialized RAM at boot (RNG seeding,
	/// debug-mode checks, high-score tables) - FCEUX's source names Cybernoid, Huang Di, F-15 City
	/// War, 1942 and Cheetahmen II as examples that visibly change behavior with the fill pattern.
	/// Zero-filling instead makes those games take a different path from their very first frame,
	/// which is exactly what breaks .fm2 movie portability: a movie recorded against one power-on
	/// RAM state desyncs when replayed against another. Matching FCEUX's pattern is what lets the
	/// same .fm2 replay identically in both emulators.
	///
	/// Deliberately matches FCEUX's *default* only; its other RAMInitOption modes (all-FF, all-00,
	/// seeded-random) exist for hardware-variation testing and aren't modeled here.
	/// </summary>
	private static void InitializeRamPowerOnPattern(byte[] target)
	{
		for (int i = 0; i < target.Length; i++)
			target[i] = (i & 4) != 0 ? (byte)0xFF : (byte)0x00;
	}

	// Optional extension point: cores may implement this to receive a post-ctor Bus reference
	public interface IBusAware { void Initialize(Bus bus); }

	private void TryInitializeCores()
	{
		try { foreach (var c in _cpuCores.Values) if (c is IBusAware ia) ia.Initialize(this); } catch {}
		try { foreach (var kv in _ppuInstances) if (kv.Value is IBusAware ia) ia.Initialize(this); } catch {}
		try { foreach (var kv in _apuInstances) if (kv.Value is IBusAware ia) ia.Initialize(this); } catch {}
	}

	// === CPU Core Hot-Swap Support (parallel to APU system) ===
	public enum CpuCore { FMC = 0, FIX = 1, LOW = 2 }

	public void SetCpuCore(CpuCore core)
	{
		DropLazyApu();
		// capture current state for possible transfer
		var prevState = activeCpu != null ? activeCpu.GetState() : new object();
		bool ignoreInvalid = activeCpu?.IgnoreInvalidOpcodes ?? false;
		ICPU? newCpu = core switch {
			CpuCore.FMC => GetCpu("FMC") ?? activeCpu,
			CpuCore.FIX => GetCpu("FIX") ?? activeCpu,
			CpuCore.LOW => GetCpu("LOW") ?? activeCpu,
			_ => GetCpu("FMC") ?? activeCpu
		};
		if (newCpu != null && !ReferenceEquals(newCpu, activeCpu))
		{
			try { newCpu.SetState(prevState); } catch { }
			// propagate current invalid opcode handling preference
			newCpu.IgnoreInvalidOpcodes = ignoreInvalid;
		}
		if (newCpu != null) { activeCpu = newCpu; cpu = activeCpu; }
	}

	public CpuCore GetActiveCpuCore() {
		var id = System.Linq.Enumerable.FirstOrDefault(_cpuCores, kv => object.ReferenceEquals(kv.Value, activeCpu)).Key;
		return id switch { "FMC" => CpuCore.FMC, "FIX" => CpuCore.FIX, "LOW" => CpuCore.LOW, _ => CpuCore.FMC };
	}
	private ICPU? GetCpu(string id) => _cpuCores.TryGetValue(id, out var c)?c:null;

	public enum ApuCore { Modern, Jank, QuickNes }

	// === Generic reflection-driven core discovery helpers ===
	public System.Collections.Generic.IReadOnlyList<string> GetCpuCoreIds() => _cpuCores.Keys.OrderBy(k=>k, System.StringComparer.OrdinalIgnoreCase).ToList();
	public System.Collections.Generic.IReadOnlyList<string> GetPpuCoreIds() => _ppuTypes.Keys.OrderBy(k=>k, System.StringComparer.OrdinalIgnoreCase).ToList();
	public System.Collections.Generic.IReadOnlyList<string> GetApuCoreIds() => _apuTypes.Keys.OrderBy(k=>k, System.StringComparer.OrdinalIgnoreCase).ToList();

	// Generic setters by suffix id (e.g. "FMC", "FIX", "NGTV") allowing new cores without editing enums
	public bool SetCpuCoreById(string id)
	{
		DropLazyApu();
		if (string.IsNullOrWhiteSpace(id)) return false;
		if (!_cpuCores.TryGetValue(id, out var newCpu)) return false;
		if (ReferenceEquals(newCpu, activeCpu)) { cpu = activeCpu; return true; }
		var prevState = activeCpu.GetState();
		bool ignoreInvalid = activeCpu.IgnoreInvalidOpcodes;
		try { newCpu.SetState(prevState); } catch { }
		newCpu.IgnoreInvalidOpcodes = ignoreInvalid;
		activeCpu = newCpu; cpu = activeCpu; return true;
	}
#if BROKENNES_SLIM
	internal bool firstPpuChoice = true;   // until a picture core is chosen; NES clears it once the machine has run (SlimLibrary.PowerOnMemory)
#endif
	public bool SetPpuCoreById(string id)
	{
		if (string.IsNullOrWhiteSpace(id)) return false;
		id = CoreRegistry.MigratePpuId(id);   // a retired id (DMGX ...) is its successor, never "no such core" (a save state, a setting, the HTTP API)
		var newPpu = GetOrCreatePpu(id);
		if (newPpu == null) return false;
#if BROKENNES_SLIM
		bool first = firstPpuChoice; firstPpuChoice = false;
#endif
		if (ReferenceEquals(newPpu, activePpu)) { ppu = activePpu; return true; }
		var prevState = activePpu.GetState();
#if BROKENNES_SLIM
		if (first) NesEmulator.Systems.SlimLibrary.PowerOnMemory(prevState);
#endif
		// Drop large transient buffers on the PPU before switching to reduce memory
		try { if (activePpu != null) activePpu.ClearBuffers(); } catch { }
		try { newPpu.SetState(prevState); } catch { }
		// Ensure the new PPU starts with clean buffers for a fresh redraw
		try { newPpu.ClearBuffers(); } catch { }
		activePpu = newPpu; ppu = activePpu; return true;
	}
	public bool SetApuCoreById(string id)
	{
		DropLazyApu();
		if (string.IsNullOrWhiteSpace(id)) return false;
		var newApu = GetOrCreateApu(id);
		if (newApu == null) return false;
		if (ReferenceEquals(newApu, activeApu)) { return true; }
		var previousApu = activeApu;
		try { previousApu?.Reset(); } catch { } // silences MIDI/SF2 voices on the outgoing core
		activeApu = newApu; // reapply latched registers so new core inherits state
		try { activeApu.ClearAudioBuffers(); } catch { }
		for (int i=0;i<apuRegLatch.Length;i++)
		{
			ushort addr = (ushort)(0x4000 + i);
			if (addr == 0x4014) continue;
			if ((apuRegLatchWritten & (1u << i)) == 0) continue; // never written - replaying 0 is a real write
			try { activeApu.WriteAPURegister(addr, apuRegLatch[i]); } catch { }
		}
		return true;
	}

	// === PPU Core Hot-Swap Support ===
		public enum PpuCore { FMC = 0, FIX = 1, LQ = 2, ULQ = 3, CUBE = 4, LOW = 5, BFR = 6 }
		public void SetPpuCore(PpuCore core)
	{
		var prevState = activePpu != null ? activePpu.GetState() : new object();
			IPPU? newPpu = core switch {
				PpuCore.FMC => GetPpu("FMC") ?? activePpu,
				PpuCore.FIX => GetPpu("FIX") ?? activePpu,
				PpuCore.LQ => GetPpu("LQ") ?? activePpu,
				PpuCore.ULQ => GetPpu("ULQ") ?? activePpu,
				PpuCore.CUBE => GetPpu("CUBE") ?? activePpu,
				PpuCore.LOW => GetPpu("LOW") ?? activePpu,
				PpuCore.BFR => GetPpu("BFR") ?? activePpu,
				_ => GetPpu("FMC") ?? activePpu
			};
		if (newPpu != null && !ReferenceEquals(newPpu, activePpu))
		{
			// Drop buffers on core to reduce memory pressure during swaps
			try { if (activePpu != null) activePpu.ClearBuffers(); } catch { }
			try { newPpu.SetState(prevState); } catch { }
			// Ensure clean start on the new core too
			try { newPpu.ClearBuffers(); } catch { }
		}
	if (newPpu != null) { activePpu = newPpu; ppu = activePpu; }
	}
		public PpuCore GetActivePpuCore() {
			// Find by instance dictionary
			foreach (var kv in _ppuInstances)
				if (object.ReferenceEquals(kv.Value, activePpu))
					return kv.Key switch { "FMC" => PpuCore.FMC, "FIX" => PpuCore.FIX, "LQ" => PpuCore.LQ, "ULQ" => PpuCore.ULQ, "CUBE" => PpuCore.CUBE, "LOW" => PpuCore.LOW, "BFR" => PpuCore.BFR, _ => PpuCore.FMC };
			return PpuCore.FMC;
		}

		private IPPU? GetPpu(string id) => GetOrCreatePpu(id);
		private IPPU? GetOrCreatePpu(string id)
		{
			if (_ppuInstances.TryGetValue(id, out var existing)) return existing;
			if (!_ppuTypes.TryGetValue(id, out var type)) return null;
			var created = CoreRegistry.CreateInstance<IPPU>(type, this);
			if (created != null) _ppuInstances[id] = created;
			return created;
		}

		private IPPU? CreateFirstAvailablePpu()
		{
			foreach (var id in _ppuTypes.Keys)
			{
				var p = GetOrCreatePpu(id);
				if (p != null) return p;
			}
			return null;
		}

		private IAPU? GetOrCreateApu(string id)
		{
			if (_apuInstances.TryGetValue(id, out var existing)) return existing;
			if (!_apuTypes.TryGetValue(id, out var type)) return null;
			var created = CoreRegistry.CreateInstance<IAPU>(type, this);
			if (created != null) _apuInstances[id] = created;
			return created;
		}

		private IAPU? CreateFirstAvailableApu()
		{
			foreach (var id in _apuTypes.Keys)
			{
				var a = GetOrCreateApu(id);
				if (a != null) return a;
			}
			return null;
		}

	public void SetApuCore(ApuCore core)
	{
		DropLazyApu();
		var previousApu = activeApu;
		switch(core)
		{
			case ApuCore.Modern: activeApu = apu ?? GetOrCreateApu("FIX") ?? activeApu; break;
			case ApuCore.Jank: activeApu = apuJank ?? GetOrCreateApu("FMC") ?? activeApu; break;
			case ApuCore.QuickNes: activeApu = apuQN ?? GetOrCreateApu("QN") ?? activeApu; break;
		}
		if (!ReferenceEquals(previousApu, activeApu))
		{
			try { previousApu?.Reset(); } catch { } // silences MIDI/SF2 voices on the outgoing core
			try { activeApu?.ClearAudioBuffers(); } catch { }
		}
		// Reapply latched register values so the new core picks up current state
		for (int i=0;i<apuRegLatch.Length;i++)
		{
			ushort addr = (ushort)(0x4000 + i);
			if (addr == 0x4014) continue; // skip OAMDMA
			if ((apuRegLatchWritten & (1u << i)) == 0) continue; // never written - replaying 0 is a real write
			activeApu.WriteAPURegister(addr, apuRegLatch[i]);
		}
	}

	public ApuCore GetActiveApuCore()
	{
		if (activeApu == apuQN) return ApuCore.QuickNes;
		if (activeApu == apuJank) return ApuCore.Jank;
		return ApuCore.Modern;
	}

	public IAPU ActiveAPU { get { SyncApu(); return activeApu; } }

		// --- APU Hard Reset Support ---
		// When switching games rapidly, leftover ring buffer audio or latched register values
		// could audibly "bleed" into the next title or cause famiclone/native mode confusion.
		// Recreate cores and clear latches so the new cartridge starts from a pristine state.
		public void HardResetAPUs()
		{
		DropLazyApu();
		   var prev = GetActiveApuCore();
		   // Silence MIDI/SF2 voices and drop queued audio on the active core before recreating
		   try { activeApu?.Reset(); } catch {}
		   // Drop and recreate known instances
		   void Recreate(string key, ref IAPU field)
		   {
		       _apuInstances.Remove(key);
		       var inst = GetOrCreateApu(key);
		       if (inst != null) field = inst;
		   }
		   Recreate("FIX", ref apu);
		   Recreate("FMC", ref apuJank);
		   Recreate("QN", ref apuQN);
		   // Restore previously selected active core (will reapply register latches next)
		   SetApuCore(prev);
		   // Clear latches to avoid carrying writes between games
		   System.Array.Clear(apuRegLatch, 0, apuRegLatch.Length);
		   apuRegLatchWritten = 0;
		}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	public byte Read(ushort address)
	{
		if (fastTick)   // PPUDEBT: the same cycle, owed instead of run (see LazySlowTick)
		{
			long b = lzBase + 3;
			if (b < lzStop) { lzBase = b; lzPos = b - 3 + PreDotsRead; preciseAccessCycles++; lastPreciseAccessWrite = false; }
			else LazySlowTick(address, false);
		}
		else if (preciseWindow) // see BeginPreciseWindow - normally false, branch is free
		{
			preciseReadAddress = address; PreciseTick(false);
			// PPUSTATUS reads see the PPU StatusReadExtraDots further into their cycle than other reads do,
			// borrowing them from the next access like a late write (the cycle still totals 3 dots).
#if NES_TWIN
			if (PreciseSteppingActive && (address & 0xE007) == 0x2002) { int extra = StatusReadExtraDots + TwinPlantStatusDots; if (TwinPlantStatusDots != 0) TwinFired++; ppu!.Step(extra); preciseCarryDots -= extra; }   // + the planted dots (0 unless the twin's self-test set them)
#else
			if (PreciseSteppingActive && (address & 0xE007) == 0x2002) { ppu!.Step(StatusReadExtraDots); preciseCarryDots -= StatusReadExtraDots; }
#endif
		}
		instr.Reads++;
		// Page table fast path: internal RAM and any future linear mapped regions
		ref Page page = ref pages[address >> 8];
		if (page.data != null)
		{
			// address & 0xFF + page.offset gives direct index (mirroring handled in offset computation)
			byte v = page.data[page.offset + (address & 0xFF)];
			lastBusValue = v;
#if NES_TWIN
			// a read outside RAM that a page serves (cartridge RAM today, PRG ROM under NESLAZY_PRGPAGES) is the same bus record as one the slow path serves
			if (address >= 0x2000 && Twin != null) Twin.OnRead(this, address, v, insidePreciseTick);
#endif
			return v;
		}
		byte r = ReadSlow(address);
#if NES_TWIN
		if (TwinPlantOpenBus != 0 && address >= 0x8000) { TwinFired++; return r; }   // the planted bug: a PRG read leaves the open-bus latch as it was
#endif
		lastBusValue = r;
		return r;
	}

	private byte ReadSlow(ushort address)
	{
		if (DebugTap != null && !debugTapBusy) return DebugReadSlow(address);   // the debugger's watches (null when none is set)
#if NES_TWIN
		if (Twin != null) { if (!twinSkip) return TwinReadSlow(address); twinSkip = false; }   // the NES-LAZY tap (null unless --nestwin / --nesbench --census)
#endif
		if (address < 0x2000) return Butcher?.RamBusFaults != null ? Butcher.RamRead8(address & 0x7FF, 11, i => ram[i & 0x7FF]) : ram[address & 0x7FF];   // RAM here only while Butchering mode masks its pages
		// PPU registers 0x2000-0x3FFF (mirrored every 8)
		if (address < 0x4000)
		{
			ushort reg = (ushort)(0x2000 + (address & 0x0007));
			if (lzOn) { if (reg == 0x2002 && fastTick) lzPos += StatusReadExtraDots; SyncPpu(); }   // PPUDEBT: level first (a $2002 read's extra dots: see Read)
			if (Butcher != null && reg == 0x2002) return Butcher.Sprite0Guard(ppu.ReadPPURegister(reg), ppu);
			return ppu.ReadPPURegister(reg);
		}
		// Controllers are read from 0x4016 (P1) and 0x4017 (P2) on real hardware
		if (address == 0x4016) return input.Read4016(lastBusValue);
		if (address == 0x4017) return input2.Read4016(lastBusValue);
		// APU registers (e.g., 0x4015 status) remain handled here
		if (address <= 0x4017 && address >= 0x4000) { SyncApu(); return activeApu.ReadAPURegister(address); }
	// Mapper expansion registers (e.g., MMC5 $5000-$5FFF)
	if (address >= 0x5000 && address < 0x6000)
	{
		if (cartridge.IsCpuReadOpenBus(address)) return lastBusValue;
		byte val = cartridge.CPURead(address);
		// Merge in MMC5 audio status/IRQ where applicable
		if (address == 0x5015)
		{
			Mmc5Level();
			byte exp = mmc5Audio != null ? mmc5Audio.Read5015() : (byte)0;
			val |= (byte)(exp & 0x03);
		}
		else if (address == 0x5010)
		{
			Mmc5Level();
			byte exp = mmc5Audio != null ? mmc5Audio.Read5010() : (byte)0;
			val |= (byte)(exp & 0x80);
		}
		return val;
	}
		if (address >= 0x6000)
		{
			if (cartridge.IsCpuReadOpenBus(address)) return lastBusValue;
			byte v = address >= 0x8000 && Butcher?.CpuPins != null ? Butcher.CpuPrgRead(address, cartridge.CPURead) : cartridge.CPURead(address);
			// Trigger MMC5 PCM only on PRG ROM range $8000-$BFFF
			if (address >= 0x8000 && address <= 0xBFFF && mmc5Audio != null && mmc5Audio.PcmReadMode) { Mmc5Level(); mmc5Audio.ReadROMTrigger(v); }
			return v;
		}
		// Open bus: no device drove the data bus for this address, so it holds whatever byte
		// was last transferred anywhere on the bus (see lastBusValue's declaration).
		return lastBusValue;
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	public void Write(ushort address, byte value)
	{
#if NES_TWIN
		twinWriteAddress = address;
#endif
		if (fastTick)
		{
			long b = lzBase + 3;
			if (b < lzStop) { lzBase = b; lzPos = b - 3 + PreDotsWrite; preciseAccessCycles++; lastPreciseAccessWrite = true; }
			else LazySlowTick(address, true);
		}
		else if (preciseWindow) PreciseTick(true); // see BeginPreciseWindow - normally false, branch is free
		instr.Writes++;
		// A write always drives its value onto the data bus, whether or not any device at this
		// address latches it - so it always updates the open-bus value (see lastBusValue).
		lastBusValue = value;
		ref Page page = ref pages[address >> 8];
		if (page.data != null && page.writable)
		{
#if NES_TWIN
			if (address >= 0x2000 && Twin != null) Twin.OnWrite(this, address, value);   // a write outside RAM that a page takes: the same bus record as one the slow path takes
#endif
			page.data[page.offset + (address & 0xFF)] = value; return; // RAM fast path (mirrors handled)
		}
		WriteSlow(address, value);
		if (Lazy.PrgPages && (address >= 0x8000 || (address >= 0x5000 && address <= 0x5015))) RefreshPrgPages();   // bank registers / MMC5 PCM read mode
	}

	private void WriteSlow(ushort address, byte value)
	{
		if (DebugTap != null && !debugTapBusy) { DebugWriteSlow(address, value); return; }   // the debugger's watches (null when none is set)
#if NES_TWIN
		if (Twin != null && address >= 0x2000) Twin.OnWrite(this, address, value);           // the NES-LAZY tap (null unless --nestwin / --nesbench --census)
#endif
		if (address < 0x2000) { if (Butcher?.RamBusFaults == null || !Butcher.RamWrite8(address & 0x7FF, value, 11, (i, v) => ram[i & 0x7FF] = v)) ram[address & 0x7FF] = value; return; }
		// Touch idle loop detector (direct call; avoids reflection cost)
		if (cpu is CPU_SPD spdCpu) spdCpu.IdleLoopMaybeWriteTouch(address);
		if (address < 0x4000)
		{
			ushort reg = (ushort)(0x2000 + (address & 0x0007));
			if (Butcher?.VideoBusFaults != null) { var (r2, v2) = Butcher.VideoBusBend(reg & 7, value, 3); reg = (ushort)(0x2000 + (r2 & 7)); value = (byte)v2; }
			if (lzOn) SyncPpu();
			ppu.WritePPURegister(reg, value);
			if (lzOn && reg == 0x2001) LazyRestop();   // rendering switched: the next event may be nearer
			if (Butcher != null && reg <= 0x2001) Butcher.NotePpuRegister(reg, value);
			// Zero cost when nobody is watching: one null test on a reference field, on a path that
			// is already the SLOW path (the page table sends every RAM write straight to pages[],
			// so WriteSlow is only reached for $2000-$3FFF, $4000-$401F and cartridge space). The
			// dispatch itself lives in a separate non-inlined method so the JIT keeps this branch a
			// predictable, never-taken test instead of inlining an observer's body into WriteSlow.
			if (PpuRegisterWriteObserver != null) NotifyPpuRegisterWrite(reg, value);
			return;
		}
		// Writing bit0 to 0x4016 controls controller strobe; apply to both ports
		if (address == 0x4016) { input.Write4016(value); input2.Write4016(value); return; }
		if (address == 0x4014) {
			// The copy itself must not tick the precise window. FastOamDma normally BlockCopies out
			// of RAM and touches no bus at all, but its fallback for mapper-controlled source pages
			// issues 256 Read()s - inside a precise window each of those would advance PPU/APU by a
			// CPU cycle, on top of the flat 513-cycle stall applied just below, and the DMA would
			// cost the PPU roughly 770 cycles instead of 513. The stall is the accounting for this
			// transfer; the reads are not. (`insidePreciseTick` is PreciseTick's own re-entrancy
			// guard, and reusing it here is exactly the same statement: these bus accesses belong to
			// a cycle that has already been charged.)
			bool timedDma = preciseWindow && PreciseSteppingActive && cpu is CPU_FIX && ppu is PPU_FIX && Butcher == null;
			if (timedDma) oamDmaPage = value;   // copied byte by byte on the DMA's put cycles (RunPendingOamDma)
			else { bool wasInside = insidePreciseTick; insidePreciseTick = true; try { ppu.WriteOAMDMA(value); } finally { insidePreciseTick = wasInside; } }
			instr.OamDmaWrites++;
			// The CPU stall is real hardware behavior, not a speed/accuracy trade-off -
			// CpuFastOamDmaStall previously gated this off entirely, meaning "strict" mode
			// (which disables SpeedConfig toggles) made OAM DMA cost zero CPU cycles instead
			// of restoring accuracy. Always apply it.
			//
			// 513 or 514: the DMA must start on an even ("get") CPU cycle, so a write landing on an
			// odd cycle costs one extra alignment cycle. CPU_FIX gets the exact figure; the other
			// CPU cores keep the flat 513 their goldens were recorded with. It matters beyond the
			// cycle itself: a flat 513 drifts the NMI's landing point in the game's idle loop by
			// half a cycle a frame, and Lifeforce stirs its RNG in exactly that loop - measured
			// against Mesen 2.1.1, whose log shows a write on an odd cycle costing 514, even 513.
			// Under precise stepping the DMA instead runs cycle by cycle after the instruction (see
			// RunPendingOamDma), so a DMC fetch falling inside it shares its cycles as on hardware.
			if (preciseWindow && PreciseSteppingActive && cpu is CPU_FIX) { oamDmaPending = true; oamDmaWriteCycle = instructionStartCycle + preciseAccessCycles - 1 + preciseStallCycles; return; }
			PendingCpuStallCycles += (cpu is CPU_FIX && instructionStartCycle >= 0
				&& ((CurrentAccessCycle() + OamDmaParityOffset) & 1) == 1) ? 514 : 513;
			return; }
		if (address <= 0x4017 && address >= 0x4000)
		{
			int idx = address - 0x4000;
			if (idx >=0 && idx < apuRegLatch.Length) { apuRegLatch[idx] = value; apuRegLatchWritten |= 1u << idx; }
			if (ApuWriteTap != null) { if (lzOn) LazyFoldApu(); ApuWriteTap(address, value, ApuClock); }
			if (Butcher?.SoundBus != null && address != 0x4014 && address <= 0x4015)
			{
				var (r2, v2) = Butcher.SoundBusBend(address - 0x4000, value, 5);
				int a2 = 0x4000 + (r2 & 0x1F);
				if (a2 <= 0x4013 || a2 == 0x4015) address = (ushort)a2;   // a register the APU has: bent there; else the original stays
				value = v2;
			}
			if (Butcher is { SoundActive: true } bs) value = bs.FilterApuWrite(address, value);
			SyncApu(); activeApu.WriteAPURegister(address, value); return;
		}
	// $4020-$4FFF reaches only boards that decode registers there (ILowRegisterMapper: NINA-03/06, Sachen).
		if (lzOn && address >= 0x4020 && (address >= 0x8000 || address < 0x6000 || !lzPlainWram))
		{
			SyncPpu(); ChrMapSeq++; WriteCartridge(address, value); LazyRestop();   // the dots before the write see the old banks; an MMC3 acknowledge is seen by Step's release test at the next access
			return;
		}
		if (address >= 0x4020) ChrMapSeq++;
		WriteCartridge(address, value);
	}

	// A CPU write at $4018 and up: the cartridge's (and the debug port's).
	private void WriteCartridge(ushort address, byte value)
	{
	if (address >= 0x4020 && address < 0x5000) { if (cartridge.mapper is ILowRegisterMapper) cartridge.CPUWrite(address, value); return; }
	// Mapper expansion registers (e.g., MMC5 $5000-$5FFF)
	if (address >= 0x5000 && address < 0x6000)
	{
		cartridge.CPUWrite(address, value);
		// Mirror writes to MMC5 audio range ($5000-$5015)
		if (address <= 0x5015 && Butcher is { SoundActive: true } bx) value = bx.FilterMmc5Write(address, value);   // Butchering mode: the cart's sound chip too
		if (address <= 0x5015) { Mmc5Level(); mmc5Audio?.WriteExp(address, value); }
		if (address <= 0x5015 && activeApu is IApuExpansionAudio expApu) expApu.WriteExpansionAudio(address, value);
		return;
	}
		if (address >= 0x6000)
		{
			if (address >= 0x8000 && Butcher?.CpuPins != null && Butcher.CpuPrgWrite(address, value, cartridge.CPUWrite)) return;
			cartridge.CPUWrite(address, value);
			// Same zero-cost-when-unattached shape as the PPU observer above: one null test on a
			// reference field, on a path that is ALREADY the slow path (the page table routes every
			// RAM write straight to pages[], so WriteSlow only ever sees $2000-$3FFF, $4000-$401F
			// and cartridge space). The $8000 test is second so the common unattached case costs a
			// single predictable never-taken branch. The dispatch lives in a separate non-inlined
			// method so the JIT cannot pull an observer body into WriteSlow.
			//
			// Restricted to $8000-$FFFF because that is where every mapper's control registers live
			// (and, on mapper 30's flash variant, the flash command protocol); $6000-$7FFF is cart
			// WRAM, whose traffic is ordinary data and would bury the register writes.
			if (MapperRegisterWriteObserver != null && address >= 0x8000) NotifyMapperRegisterWrite(address, value);
			return;
		}
		// Only $4018-$4FFF get here, where nothing answers on a NES. The BrokenDev debug port ($401C-$401F, milestone D7 of
		// docs/projects/brokendev-debugging-plan.md) listens to its four while BrokenNes's debugger or dev mode attaches it: the write still
		// goes nowhere, and with the port off this is one null test that only these dead writes ever reach.
		if (DebugPortWrite != null && address >= 0x401C && address <= 0x401F) DebugPortWrite(address, value);
	}

	/// <summary>The BrokenDev debug port (Windows/NesEmulator/debug/port): called with the CPU's writes to $401C-$401F. Null unless attached.</summary>
	public System.Action<ushort, byte>? DebugPortWrite;

	// === OAM DMA Fast Path ===
	// If source page is internal RAM (0x0000-0x1FFF mirrors) perform a single BlockCopy instead of 256 bus.Read calls.
	// For now only RAM pages fast path; future: detect linear PRG ROM banks for immediate copy.
	/// <summary>Butchering mode (corruption/Butcher.cs). Null when off: one null test on the slow paths it filters.</summary>
	public Butcher? Butcher { get => butcher; set { butcher = value; if (Lazy.PrgPages) RefreshPrgPages(); } }   // NESLAZY_PRGPAGES: Butchering mode's CPU pins need the slow path
	private Butcher? butcher;
	/// <summary>Butchering mode's own APU writes (a channel drop-out, a stutter replay): straight to the chip, not filtered.</summary>
	public void ButcherApuWrite(ushort address, byte value) { SyncApu(); activeApu.WriteAPURegister(address, value); }

	public void FastOamDma(byte page, byte[] destOam, ref byte oamAddr)
	{
		if (Butcher is { } bb)
		{
			if (bb.SpritesActive) { bb.BeforeOamDma(destOam); FastOamDmaCore(page, destOam, ref oamAddr); bb.AfterOamDma(destOam); }
			else FastOamDmaCore(page, destOam, ref oamAddr);
			if (destOam.Length > 0) bb.NoteSprite0(destOam[0]);
			bb.NoteDmaPage(page);
			return;
		}
		FastOamDmaCore(page, destOam, ref oamAddr);
	}

	private void FastOamDmaCore(byte page, byte[] destOam, ref byte oamAddr)
	{
		ushort baseAddr = (ushort)(page << 8);
		if (!pageTableInitialized) { // safety fallback
			for (int i=0;i<256;i++) destOam[oamAddr++] = Read((ushort)(baseAddr + i));
			return;
		}
		int pageIndex = baseAddr >> 8;
		
		// Safety bounds check for corrupted state
		if (pageIndex < 0 || pageIndex >= pages.Length)
		{
			// Corrupted page index - use safe fallback
			for (int i=0;i<256;i++) destOam[oamAddr++] = Read((ushort)(baseAddr + i));
			return;
		}
		
		// Pages $00-$1F are always the internal RAM (all mirrors point to the same array). Tested by index, not by the page's array, so a
		// debugger that masks the RAM pages (DebugMaskRam) leaves the DMA exactly as it was: one block copy, no bus reads.
		bool isRam = pageIndex < 0x20;
		if (isRam)
		{
			// Compute linear offset inside 2KB RAM mirroring
			int mirrorBase = (pageIndex % 0x08) * 0x100; // same as BuildPageTable
			
			// Safety bounds check before BlockCopy
			if (ram != null && destOam != null && 
			    mirrorBase >= 0 && mirrorBase + 256 <= ram.Length &&
			    oamAddr + 256 <= destOam.Length)
			{
				System.Buffer.BlockCopy(ram, mirrorBase, destOam, oamAddr, 256);
				oamAddr = (byte)(oamAddr + 256);
			}
			else
			{
				// Bounds would be violated - use safe per-byte copy with bounds checks
				for (int i = 0; i < 256; i++)
				{
					if (oamAddr < destOam.Length)
						destOam[oamAddr++] = Read((ushort)(baseAddr + i));
					else
						break;
				}
			}
			return;
		}
		// Fallback per-byte for non-linear / mapper controlled sources
		for (int i=0;i<256;i++) destOam[oamAddr++] = Read((ushort)(baseAddr + i));
	}

	// === Debug Peek/Poke (raw CPU address space) ===
	// === PPU register write observer ===================================================
	//
	// Fires once for every CPU write that reaches a PPU register ($2000-$2007, and therefore every
	// mirror of them up to $3FFF), carrying the register, the byte, and WHERE IN THE FRAME the
	// write landed. That last part is the whole point: a $2005/$2007 write is only safe inside
	// vblank, and "did this write land on a visible scanline" is a question no amount of
	// after-the-fact memory comparison can answer - the evidence is gone by the end of the frame.
	// See Workshop/VrunCorruptCli.cs (the late-PPU-write check) for the consumer this was added for.
	//
	// Contract:
	//   * called AFTER ppu.WritePPURegister has applied the write, so an observer that wants to
	//     read back the effect (e.g. the new PPUMASK) sees the post-write state.
	//   * `mask` is PPUMASK sampled at that same instant. It is passed rather than left for the
	//     observer to fetch because "was the PPU rendering when this happened" has to be answered
	//     at the write's instant; asking a frame later is a different question with a different
	//     answer.
	//   * `scanline`/`dot` are -1/-1 when the active PPU core does not implement IPpuProbe (most
	//     of the gimmick cores do not). An observer must treat -1 as "unknown", never as a line
	//     number. Mask is 0 in that case for the same reason - see IPpuProbe's doc comment.
	//   * `scanline`/`dot` carry the batching lag documented on PPU_FIX's IPpuProbe members: the
	//     PPU is caught up between CPU instructions, not between CPU cycles.
	//
	// Instance state, not static: two NES instances in one process (the desktop app supports it)
	// must not see each other's writes.
	public delegate void PpuRegisterWriteHandler(ushort reg, byte value, int scanline, int dot, byte mask);
	public PpuRegisterWriteHandler? PpuRegisterWriteObserver;

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
	private void NotifyPpuRegisterWrite(ushort reg, byte value)
	{
		var obs = PpuRegisterWriteObserver;
		if (obs == null) return;
		if (ppu is IPpuProbe probe) obs(reg, value, probe.ProbeScanline, probe.ProbeDot, probe.ProbeMask);
		else obs(reg, value, -1, -1, 0);
	}

	// === Mapper register write observer ==============================================
	//
	// The mapper-side twin of PpuRegisterWriteObserver, and it exists for the same reason: a
	// per-frame sample cannot see a register that is written and restored INSIDE one frame.
	//
	// Concretely, and this is the measurement that motivated it: a frame-boundary sample of
	// mapper 30's CHR bank on a 60,000-frame VRUN run reported bank 0 on 59,997 frames and bank 1
	// on 3. Not because the game barely banks CHR - it banks mid-frame, several times per frame,
	// and restores bank 0 before the frame ends. "Zero divergences" from such a sample is not
	// evidence of anything. A per-WRITE stream is, because it records the event itself rather
	// than the state left behind afterwards.
	//
	// Contract:
	//   * fires AFTER cartridge.CPUWrite has applied the write, so PrgBank/ChrBank/Mirroring are
	//     the values the write PRODUCED, not the ones it replaced.
	//   * only $8000-$FFFF; see the call site for why $6000-$7FFF is excluded.
	//   * fires on EVERY write in that range, whether or not the mapper did anything with it -
	//     including the flash command bytes of a mapper-30 battery cart, which change no bank at
	//     all. A comparison against another emulator has to see the writes it ignored too, or a
	//     one-sided extra write shifts the whole stream and every later line "diverges".
	//   * Scanline/Dot are -1/-1 when the PPU core does not implement IPpuProbe, and carry the
	//     same up-to-one-instruction batching lag documented there. Never read -1 as a line.
	//   * EffectiveValue is the byte the BANK REGISTER most recently latched, which is this write's
	//     byte exactly when LatchCount advanced on this write. It differs from Value only on boards
	//     with BUS CONFLICTS, where the latched byte is the CPU's byte ANDed with the ROM byte at
	//     the same address. Mapper 30's flash variant has no conflict (the write is decoded by the
	//     flash chip, not driven against a ROM output), so the two are equal there - but a harness
	//     must not assume that, because the plain-ROM variant of the same mapper does conflict.
	//     When LatchCount did NOT advance the mapper ignored this write (a flash command byte, say)
	//     and EffectiveValue still shows the previous latch; that is a fact about the write, not a
	//     bug, and the consumer should print it as "no latch" rather than as this write's value.
	//   * Instance state, not static: two NES instances in one process must not see each other's
	//     writes.
	public readonly struct MapperRegisterWrite
	{
		public readonly ushort Address;
		public readonly byte Value;           // byte the CPU drove onto the bus
		public readonly byte EffectiveValue;  // after any bus conflict; == Value when there is none
		// Bank-register latches since power-on. The consumer diffs it across consecutive writes to
		// tell "this write reprogrammed the register" from "the mapper ignored this write" - a
		// question the bank numbers alone cannot answer, since rewriting the same value changes
		// nothing observable. -1 when the mapper exposes no IMapperRegisterProbe.
		public readonly long LatchCount;
		public readonly int PrgBank;          // 16KB bank index visible at $8000, -1 if unresolvable
		public readonly int ChrBank;          // mapper's CHR bank signature (mapper 30: 0-3)
		public readonly int Mirroring;        // (int)Cartridge.mirroringMode after the write
		// Mapper-private, mapper-defined: for mapper 30 it packs the flash command state machine.
		// Compared only for interest, never as a divergence criterion - two emulators can model the
		// same flash chip with different internal encodings and still behave identically.
		public readonly int MapperStatus;
		public readonly int Scanline;
		public readonly int Dot;

		public MapperRegisterWrite(ushort address, byte value, byte effectiveValue, long latchCount,
			int prgBank, int chrBank, int mirroring, int mapperStatus, int scanline, int dot)
		{
			Address = address; Value = value; EffectiveValue = effectiveValue; LatchCount = latchCount;
			PrgBank = prgBank; ChrBank = chrBank; Mirroring = mirroring; MapperStatus = mapperStatus;
			Scanline = scanline; Dot = dot;
		}
	}

	/// <summary>Optional mapper-side detail for MapperRegisterWriteObserver. Declared here rather
	/// than on IMapper so that adding it costs nothing to the two dozen mappers that would only
	/// ever return defaults - a mapper opts in by implementing it, and the observer degrades to
	/// EffectiveValue == Value / LatchCount == -1 for every mapper that does not.</summary>
	public interface IMapperRegisterProbe
	{
		byte ProbeLastRegisterValue { get; }
		long ProbeRegisterLatchCount { get; }
		int ProbeMapperStatus { get; }
	}

	public delegate void MapperRegisterWriteHandler(in MapperRegisterWrite write);
	public MapperRegisterWriteHandler? MapperRegisterWriteObserver;

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
	private void NotifyMapperRegisterWrite(ushort address, byte value)
	{
		var obs = MapperRegisterWriteObserver;
		if (obs == null) return;
		var mapper = cartridge?.mapper;
		if (mapper == null) return;

		// $8000 rather than the written address on purpose: the question the log answers is "which
		// bank is the CPU looking at now", and on a UxROM-style board only the LOW window moves.
		// Resolving the written address instead would report the fixed bank for any write above
		// $BFFF, which is exactly where mapper 30's flash carts put their bank-select writes.
		int prgBank = mapper.TryCpuToPrgIndex(0x8000, out int prgIndex) ? prgIndex / 0x4000 : -1;
		int chrBank = (int)mapper.GetChrBankSignature();
		int mirroring = (int)cartridge.mirroringMode;

		byte effective = value;
		long latchCount = -1;
		int status = 0;
		if (mapper is IMapperRegisterProbe mp)
		{
			effective = mp.ProbeLastRegisterValue;
			latchCount = mp.ProbeRegisterLatchCount;
			status = mp.ProbeMapperStatus;
		}

		int sl = -1, dot = -1;
		if (ppu is IPpuProbe probe) { sl = probe.ProbeScanline; dot = probe.ProbeDot; }

		var w = new MapperRegisterWrite(address, value, effective, latchCount, prgBank, chrBank, mirroring, status, sl, dot);
		obs(in w);
	}

	// === Debugger tap (Windows/NesEmulator/debug) ======================================
	// Null unless the debugger has a read or write watch set. ReadSlow and WriteSlow test it first; the RAM fast path never sees it, so a
	// watch on RAM masks the RAM pages (DebugMaskRam) and RAM accesses then come through the slow path too. Everything the machine does is
	// unchanged with the tap on: the same values land in the same places on the same cycles (the debugger's checks prove it frame by frame).
	public IBusDebugTap? DebugTap { get => debugTap; set { debugTap = value; if (Lazy.PrgPages) RefreshPrgPages(); } }   // NESLAZY_PRGPAGES: a watch sees PRG reads only on the slow path
	private IBusDebugTap? debugTap;
	private bool debugTapBusy;   // re-entry guard: the tapped path calls the original one

	/// <summary>Sends RAM accesses ($0000-$1FFF) through the slow path (where <see cref="DebugTap"/> sees them), or back to the page table.</summary>
	/// <summary>Butchering mode's RAM bus: RAM through the slow path while its pins are faulted (the debugger's own mask wins).</summary>
	private bool butcherRamMasked;
	public void ButcherMaskRam(bool on)
	{
		if (on == butcherRamMasked || DebugTap != null) return;
		butcherRamMasked = on; DebugMaskRam(on);
	}

	public void DebugMaskRam(bool masked)
	{
		for (int p = 0x00; p <= 0x1F; p++)
		{
			pages[p].data = masked ? null : ram;
			pages[p].offset = (p % 0x08) * 0x100;
			pages[p].writable = !masked;
		}
	}

#if NES_TWIN
	// The tap's read: the read itself (with the tap out of the way, so a nested read - the DMC's fetch from inside the APU step this read
	// ticked - is seen as its own record first), then the record. RAM reads that come here (pages masked) are not bus-observable records.
	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
	private byte TwinReadSlow(ushort address)
	{
		bool nested = insidePreciseTick;
		twinSkip = true; byte v;
		try { v = ReadSlow(address); } finally { twinSkip = false; }
		if (address >= 0x2000) Twin!.OnRead(this, address, v, nested);
		return v;
	}
#endif

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
	private byte DebugReadSlow(ushort address)
	{
		var tap = DebugTap!;
		if (lzOn) SyncPpu();   // the tap's checks look at the PPU's position (a tap set in the middle of a frame)
		byte v;
		if (address < 0x2000) v = ram[address & 0x07FF];
		else { debugTapBusy = true; try { v = ReadSlow(address); } finally { debugTapBusy = false; } }
		tap.OnRead(address, v);
		return v;
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
	private void DebugWriteSlow(ushort address, byte value)
	{
		var tap = DebugTap!;
		if (lzOn) SyncPpu();
		if (!tap.BeforeWrite(address, ref value)) return;   // the debugger's write hooks: a dropped write lands nowhere
		lastBusValue = value;                               // (a rewritten one drives its new value)
		if (address < 0x2000) ram[address & 0x07FF] = value;
		else { debugTapBusy = true; try { WriteSlow(address, value); } finally { debugTapBusy = false; } }
		tap.OnWrite(address, value);
		if (address == 0x4014) tap.OnOamDma(value);
	}

	public byte PeekByte(ushort address) => Read(address);
	public void PokeByte(ushort address, byte value) => Write(address, value);
	public byte PeekRam(int index) => (index >=0 && index < ram.Length) ? ram[index] : (byte)0;
	public void PokeRam(int index, byte value) { if (index>=0 && index < ram.Length) ram[index]=value; }

	// === NES-LAZY t004: APU cycle debt (NESLAZY_APUDEBT; model C:/BrokenNes-work/cog/NES-LAZY/MODEL.md, H-A1) ===
	// With the switch on, CPU_FIX + exactly APU_FIX + precise stepping + no Butchering mode, StepAPU owes the APU its cycles instead of
	// running them, up to a horizon (APU_FIX.LazyHorizon: the next frame-sequencer event or DMC fetch, cap 256). The cycle that reaches the
	// horizon runs the whole debt in the same StepAPU call an eager bus would have run that cycle in, so the IRQ line, the DMC fetch's bus
	// read and its halt request happen at the same moment and in the same order against the PPU, the MMC5 sound and a CPU-clocked mapper.
	// Everything else that looks at the APU syncs first: $4000-$4017 reads and writes (not the pads), the audio drain, ActiveAPU (state save
	// and load, probes, the debugger), core switches. A sync from outside StepAPU never runs a horizon iteration (checked in twin builds).
	private APU_FIX? lazyApu;   // non-null = the debt is on
	private int apuDebt;        // APU cycles owed (ApuClock already counts them)
	private int apuHorizon = -1; // the debt may grow up to this many cycles; -1 = recompute at the next StepAPU (after anything touched the APU)
	private const int ApuDebtCap = 256;
	/// <summary>APU cycles owed right now (0 unless NESLAZY_APUDEBT is on).</summary>
	public int ApuDebtCycles => apuDebt;
	/// <summary>Diagnostics: forced syncs (from outside StepAPU) and the APU cycles they ran.</summary>
	public long ApuDebtForcedSyncs, ApuDebtForcedCycles;
	private void RefreshLazyApu()
	{
		var want = Lazy.ApuDebt && preciseSteppingActive && activeApu != null && activeApu.GetType() == typeof(APU_FIX)
			&& activeCpu != null && activeCpu.GetType() == typeof(CPU_FIX) && Butcher == null ? (APU_FIX)activeApu : null;
		if (ReferenceEquals(want, lazyApu)) return;
		SyncApu(); lazyApu = want; apuHorizon = -1;
	}
	/// <summary>Runs the owed APU cycles now (a no-op unless NESLAZY_APUDEBT is on), and makes the next StepAPU recompute its horizon,
	/// since the caller may be about to change the APU.</summary>
	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	public void SyncApu()
	{
		if (lazyApu == null) return;
		if (lzOn) { LazyFoldApu(); lzStop = long.MinValue; }
		apuHorizon = -1;
		if (apuDebt != 0) SyncApuSlow();
	}
	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
	private void SyncApuSlow()
	{
		int d = apuDebt; apuDebt = 0;
#if NES_TWIN || DEBUG
		// MODEL.md: a forced sync must never cross a DMC fetch (its bus read would land at a register access, not on its cycle) or a frame event
		int h = lazyApu!.LazyHorizon();
#if NES_TWIN
		if (TwinPlantApuHorizon == 0)
#endif
		if (d > h) throw new System.InvalidOperationException($"NESLAZY_APUDEBT: a forced sync of {d} APU cycles crosses the horizon at {h}");
#endif
		ApuDebtForcedSyncs++; ApuDebtForcedCycles += d;
		lazyApu!.Step(d);
	}
	/// <summary>Drops the debt mode (after running the debt) before a core switch; the next frame re-decides it.</summary>
	private void DropLazyApu() { SyncApu(); lazyApu = null; apuHorizon = -1; }

	// === PPUDEBT (VR sprint; docs/projects/nes-ppu-lumps.md): the PPU's dots and the APU's cycles owed together ===
	// Inside NES.RunLazyInstructions a CPU cycle is three additions and one compare: lzBase is the dot on which the next CPU cycle starts, lzPos the dot
	// an eager bus would have run the PPU to by now (PreDotsRead / PreDotsWrite into the cycle, as PreciseTick), and lzStop the first lzBase
	// at which something must run: the PPU's next event (PPU_FIX.NextEventAt), the APU's horizon (t004), a DMC DMA waiting for a read. The access that reaches it
	// goes through LazySlowTick, which does what PreciseTick does in the same order. Everything that looks at the PPU or changes what it draws
	// levels it first (SyncPpu): its registers, cartridge writes, the OAM DMA, the debugger's tap; everything outside the instruction loop sees
	// a levelled machine, because the mode is left (EndLazyPpu) before any callback and at every exit from the loop.
	private PPU_FIX? lzPpu;
	private bool lzOn, fastTick, lzPlainWram;
	private long lzBase, lzPos, lzEventAt, lzStop;
	private long lzApuMark;   // lzBase when the owed APU cycles were last counted into apuDebt / ApuClock

	/// <summary>Starts owing dots, if this machine is one the debt is exact for: CPU_FIX + exactly PPU_FIX + exactly APU_FIX (its own debt on), precise stepping, no MMC5, no
	/// CPU-clocked board, no Butchering mode, no debugger tap or register observer. Otherwise false, and the caller stays on the eager loop.</summary>
	internal bool TryBeginLazyPpu()
	{
		if (lzOn) return true;
		if (!Lazy.PpuDebt || !Lazy.Mmc5Debt || lazyApu == null || !preciseSteppingActive || ppu is not PPU_FIX p || p.GetType() != typeof(PPU_FIX) || cpu is not CPU_FIX
			|| clockedMapper != null || cartridge?.mapper is null or Mapper5 || butcher != null || debugTap != null || PpuRegisterWriteObserver != null || MapperRegisterWriteObserver != null
			|| PendingCpuStallCycles != 0 || PendingDmcStallCycles != 0 || oamDmaPending || insidePreciseTick || preciseCarryDots < -1 || preciseCarryDots > 2) return false;
#if NES_TWIN
		if (TwinPlantStatusDots != 0 || TwinPlantDmcStall != 0 || TwinPlantPreRead != 0 || TwinPlantOpenBus != 0 || TwinPlantPpuWriteDots != 0 || TwinPlantMmc5Skip != 0 || TwinPlantApuHorizon != 0
			|| p.TwinPlantSprite0 != 0 || p.TwinPlantNmiDots != 0 || p.TwinPlantM3Early != 0) return false;   // the planted bugs live on the eager path
#endif
		var m = cartridge.mapper; var t = m.GetType();
		lzPlainWram = t == typeof(Mapper0) || t == typeof(Mapper1) || t == typeof(Mapper2) || t == typeof(Mapper3) || t == typeof(Mapper7) || t == typeof(Mapper30) || (t == typeof(Mapper4) && !((Mapper4)m).Mmc6);   // $6000-$7FFF is RAM only: nothing the PPU sees
		lzPpu = p; p.BeginLumps();
		lzPos = p.DotsRun; lzBase = lzPos + preciseCarryDots; lzApuMark = lzBase;
		lzOn = true; apuHorizon = -1;
		LazyRestop();
		return true;
	}
	/// <summary>Runs everything owed and goes back to eager stepping: from here on the machine is exactly what an eager run would have left.</summary>
	internal void EndLazyPpu()
	{
		if (!lzOn) return;
		SyncPpu(); LazyFoldApu();
		preciseCarryDots = (int)(lzBase - lzPos);
		lzOn = false; fastTick = false; lzPpu = null;
		SyncApu();
	}
	/// <summary>PPUDEBT: runs the PPU's owed dots.</summary>
	internal void SyncPpu()
	{
		var p = lzPpu!; int n = (int)(lzPos - p.DotsRun);
		if (n <= 0) return;
		p.StepLump(n);
		if (lzPos >= lzEventAt) LazyRestop();
	}
	private void LazyRestop()
	{
		lzEventAt = lzPpu!.NextEventAt();
#if NES_TWIN
		if (TwinPlantPpuHorizon != 0) lzEventAt += TwinPlantPpuHorizon;
#endif
		LazyStopAt();
	}
	private void LazyStopAt()
	{
		if (dmcDmaPending) { lzStop = long.MinValue; return; }
		long apuStop = lzApuMark + 3L * (apuHorizon - apuDebt + 1), ppuStop = lzEventAt + 3 - PreDotsWrite;   // a write sees the PPU at lzBase + PreDotsWrite of the cycle it starts
		lzStop = apuStop < ppuStop ? apuStop : ppuStop;
	}
	private void LazyFoldApu()
	{
		int k = (int)((lzBase - lzApuMark) / 3);
		if (k == 0) return;
		lzApuMark = lzBase; apuDebt += k; ApuClock += k; instr.ApuSteps += k; Mmc5Owe(k);
	}
	// The end of a CPU cycle (or a DMC halt): the PPU's event if it was reached, then the APU's horizon if it was passed - StepAPU's order.
	private void LazyRunDue()
	{
		if (lzPos >= lzEventAt) { SyncPpu(); if (lzPos >= lzEventAt) LazyRestop(); }
		if (lzBase - lzApuMark > 3L * (apuHorizon - apuDebt))
		{
			LazyFoldApu();
			int d = apuDebt; apuDebt = 0;
			lazyApu!.Step(d);
			apuHorizon = lazyApu.LazyHorizon();
			if (apuHorizon > 1 << 20) apuHorizon = 1 << 20;
		}
		LazyStopAt();
	}
	/// <summary>The access of a CPU cycle at which something is due: PreciseTick, on the owed counters.</summary>
	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
	private void LazySlowTick(ushort address, bool isWrite)
	{
		fastTick = false; insidePreciseTick = true;
		if (!isWrite && dmcDmaPending)
		{
			dmcDmaPending = false;
			DebugTap?.OnDmcDmaHalt(address);
			int dma = DmcDmaLength(instructionStartCycle + preciseAccessCycles + preciseStallCycles);
#if NES_TWIN
			Twin?.OnInterrupt(this, NesTwinTap.KindDmcHalt, instructionStartCycle + preciseAccessCycles + preciseStallCycles, address, dma);
#endif
			lzBase += dma * 3; if (lzPos < lzBase) lzPos = lzBase;
			LazyRunDue();
			preciseStallCycles += dma;
			if (address == 0x4016) input.Read4016(lastBusValue);   // the DPCM controller glitch: see PreciseTick
			else if (address == 0x4017) input2.Read4016(lastBusValue);
		}
		lastPreciseAccessWrite = isWrite;
		long pos = lzBase + (isWrite ? PreDotsWrite : PreDotsRead);
		if (pos > lzPos) lzPos = pos;
		lzBase += 3;
		LazyRunDue();
		preciseAccessCycles++;
		insidePreciseTick = false; fastTick = true;
	}
	// CPU cycles with no access of their own (an instruction's tail, an OAM DMA): TickHaltedCycle, n times.
	private void LazyHaltedCycles(int n)
	{
		lzBase += 3 * n; lzPos = lzBase;
		if (lzBase >= lzStop) LazyRunDue();
	}
	/// <summary>MarkInstructionStart + BeginPreciseWindow.</summary>
	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	internal void BeginLazyInstruction(long cpuCycle)
	{
		instructionStartCycle = cpuCycle;
		accessCountAtInstructionStart = instr.Reads + instr.Writes;
		InstructionStartDot = lzBase;   // DotCounter + min(carry, 0): at an instruction's start the PPU is never behind lzBase
		preciseWindow = true; preciseAccessCycles = 0; preciseStallCycles = 0; fastTick = true;
	}
	/// <summary>EndPreciseWindow: the finished instruction's last dots are due.</summary>
	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	internal void EndLazyInstruction(out int accessCycles, out int stallCycles)
	{
		preciseWindow = false; fastTick = false;
		if (lzPos < lzBase) { lzPos = lzBase; if (lzPos >= lzEventAt) LazyRunDue(); }
		accessCycles = preciseAccessCycles; stallCycles = preciseStallCycles;
	}
	internal int LazyPpuLine => lzPpu!.LineNow;
#if NES_TWIN
	/// <summary>Planted bug for PPUDEBT (<c>--plant ppuhorizon:N</c>, with <c>--switches ...PPUDEBT</c>): the PPU's events are found N dots late. 0 = off.</summary>
	public int TwinPlantPpuHorizon;
	/// <summary>Planted bug for PPURUN (<c>--plant pixel</c>): one pixel of line 100 wrong. 0 = off.</summary>
	public int TwinPlantPixel;
#endif

	public void StepAPU(int cpuCycles)
	{
		int apuCycles = cpuCycles;
		if (activeCpu is IApuCycleScaler scaler)
			apuCycles = scaler.ScaleApuCycles(cpuCycles);
		var lz = lazyApu;
		if (lz == null) activeApu.Step(apuCycles);
		else
		{
			int d = apuDebt + apuCycles;
			if (d > apuHorizon)
			{
				apuDebt = 0;
#if NES_TWIN
				if (TwinPlantApuHorizon != 0 && apuHorizon >= 0 && d - apuCycles > twinRealHorizon) TwinFired++;   // the plant let the horizon iteration slip into an earlier call
#endif
				lz.Step(d);
				int h = lz.LazyHorizon();
				apuHorizon = h < ApuDebtCap ? h : ApuDebtCap;
#if NES_TWIN
				twinRealHorizon = apuHorizon; apuHorizon += TwinPlantApuHorizon;
#endif
			}
			else apuDebt = d;
		}
		ApuClock += apuCycles;
#if NES_TWIN
		if (TwinPlantMmc5Skip != 0) TwinFired++; else if (Lazy.Mmc5Debt) Mmc5Owe(apuCycles); else mmc5Audio?.Step(apuCycles);   // the planted bug: the MMC5's sound never runs (0 unless the twin's self-test set it)
#else
		if (Lazy.Mmc5Debt) Mmc5Owe(apuCycles); else mmc5Audio?.Step(apuCycles);
#endif
		instr.ApuSteps += apuCycles;
		if (clockedMapper != null) ClockMapper(cpuCycles);
	}
	// Boards whose IRQ counter runs off the CPU clock (ICpuClockedMapper: mappers 64, 67, 69). Null for
	// every other cartridge, so they pay one test. The board's IRQ output is a level: held while it is
	// asserted, and released (RequestIRQ(false)) once the game acknowledges it.
	private ICpuClockedMapper? clockedMapper;
	private bool clockedMapperIrq;
	private void ClockMapper(int cpuCycles)
	{
		clockedMapper!.CpuClock(cpuCycles);
		bool line = clockedMapper.IrqLine;
		if (line) cpu?.RequestIRQ(true);
		else if (clockedMapperIrq) cpu?.RequestIRQ(false);
		clockedMapperIrq = line;
	}
	// NES-LAZY t002 (MMC5DEBT, off by default): the MMC5 sound owes its APU cycles and runs them in one lump (MMC5Audio.StepLump) at the
	// first moment anything can see it: a $5000-$5015 write, a $5010 / $5015 read, a PRG read in PCM read mode, the sample drain, the
	// expansion sample, the twin's state. The savestate holds none of the chip, so a save or load needs no levelling. Capped so the
	// owed count never overflows in a run that never drains.
	private int mmc5Owed;
	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	private void Mmc5Owe(int apuCycles) { mmc5Owed += apuCycles; if (mmc5Owed > 1 << 20) Mmc5Level(); }
	private void Mmc5Level()
	{
					if (lzOn) LazyFoldApu();
		if (mmc5Owed == 0) return;
		int n = mmc5Owed; mmc5Owed = 0;
		mmc5Audio?.StepLump(n);
	}
	public float[] GetAudioSamples(int max=0)
	{
		SyncApu();
		Mmc5Level();
		var samples = activeApu.GetAudioSamples(max);
		if (samples.Length == 0 || mmc5Audio == null || activeApu is IApuExpansionAudio) return samples;
		float add = mmc5Audio.GetCurrentSample();
#if NES_TWIN
		if (TwinPlantMmc5Mix != 0) { float now = add; add = twinLastMix; twinLastMix = now; TwinFired++; }   // the planted bug: the mix is one drain old (0 unless the fuzz set it)
		Twin?.OnAudioMix(this, add, samples.Length);
#endif
		if (add == 0f) return samples;
		for (int i = 0; i < samples.Length; i++) samples[i] += add;
		return samples;
	}
	public int GetQueuedSamples() { SyncApu(); return activeApu.GetQueuedSampleCount(); }
	public int GetAudioSampleRate() => activeApu.GetSampleRate();

	// Optional: expose expansion audio current sample for other mixers
	public float GetExpansionAudioSample() { Mmc5Level(); return activeApu is IApuExpansionAudio ? 0f : mmc5Audio?.GetCurrentSample() ?? 0f; }

	// --- QuickNes helpers ---
	public void UseQuickNesAPU() => SetApuCore(ApuCore.QuickNes);
	public void SetApuRegion(bool pal)
	{
		if (activeApu is APU_QN qn) qn.SetRegion(pal);
	}
	public void SetApuNonlinearMixing(bool enabled)
	{
		if (activeApu is APU_QN qn) qn.SetNonlinearMixing(enabled);
	}
}
}
