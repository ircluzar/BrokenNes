namespace NesEmulator
{
// FIX family: the exclusive target for ongoing hardware-accuracy work (see
// project_fix_core_family memory). Started as an exact duplicate of PPU_FMC, the "standard
// control component" baseline - every other named core is either a speed/perf tradeoff or an
// intentional gimmick/personality core (see project_ppu_core_personalities memory) and is
// frozen going forward. Accuracy fixes land here, not on PPU_FMC or any other named core.
public class PPU_FIX : IPPU, IPpuFixTiming, IPpuViewProbe
{
	// Core metadata (new IPPU contract)
	public string CoreName => "Fix";
	public string Description => "Hardware-accuracy target core, forked from the Famiclone (FMC) baseline. All ongoing PPU accuracy work lands here; the other named cores are frozen.";
	public int Performance => 0;
	public int Rating => 3;
	public string Category => "Accuracy";
	private Bus bus;

	private byte[] vram; //2KB VRAM
	private byte[] paletteRAM; //32 bytes Palette RAM
	private byte[] oam; //256 bytes OAM

	private const int ScreenWidth = 256;
	private const int ScreenHeight = 240;
	private const int CyclesPerScanlines = 341;
	private const int TotalScanlines = 262;

	private byte PPUCTRL; //$2000
	private byte PPUMASK; //$2001
	private byte PPUSTATUS; //$2002
	private byte OAMADDR; //$2003
	private byte OAMDATA; //$2004
	private byte PPUSCROLLX, PPUSCROLLY; //$2005
	private ushort PPUADDR; //$2006
	private byte PPUDATA; //$2007

	// Hardware has exactly ONE write toggle ("w") shared by $2005 and $2006 - the second write to
	// EITHER register is signalled by the same flip-flop, and a $2002 READ clears it. PPU_FIX used
	// to keep two independent latches (addrLatch for $2006, scrollLatch for $2005) with only the
	// $2006 one cleared by a $2002 read, which lets the pair reach states hardware cannot be in
	// (one half-set while the other is clear) - measured against Mesen as w=1 vs w=0 on 25 frames
	// of a 10879-frame replay. The two fields survive only in PpuSharedState (shared with the
	// frozen cores); GetState writes this single bit into both of them.
	private bool w = false;
	private byte ppuDataBuffer;

	// The PPU has its own 8-bit dynamic latch on the CPU<->PPU data pins ("PPU I/O bus", commonly
	// called "PPU open bus") - completely separate from the CPU's own open bus (Bus.lastBusValue).
	// It is refreshed by every CPU access to $2000-$2007, including writes to the read-only $2002,
	// and is what a read of a write-only register (or the unused low bits of $2002, or the
	// undriven high bits of a palette read) returns. Unlike the CPU bus it is NOT touched by
	// instruction opcode/operand fetches - only by these register accesses - and each bit decays
	// back to 0 after roughly 600ms if nothing refreshes it.
	private byte ppuOpenBus;
	private readonly long[] ppuOpenBusDecayAt = new long[8]; // absolute dot count at which each bit decays to 0
	private long ppuDotCounter;
	private int vUpdateDelay; private ushort vUpdatePending;
	private ushort bgPatternAddr; // latched by the low-byte background fetch, reused by the high-byte fetch // $2006's delayed copy of t into v
	// The second $2006 write reaches v this many dots after the write takes effect (Bus.PreDotsWrite).
	// Mesen 2.1.1 models a 3-dot delay; 4 here is the same instant against PPU_FIX's first-dot fetches,
	// and measured frame by frame on Mega Man 3's mid-line $2006 split: best at 4 (60/61 frames exact with the
	// latched pattern address below; 3 and 5 both lose whole-tile rows).
	private const int VramAddrUpdateDelay = 4;
	/// <summary>Dots stepped since power-on, and the index of the dot that last raised an interrupt -
	/// CPU_FIX judges interrupt landing by exact dot distance from the instruction's start.</summary>
	public long DotCounter => ppuDotCounter;
	public long LastInterruptDot;
	long IPpuFixTiming.LastInterruptDot => LastInterruptDot;
	private const long PpuOpenBusDecayDots = 3_200_000; // ~600ms of PPU dots (real hardware decay)

	private void RefreshPpuOpenBus(byte value, byte mask = 0xFF)
	{
		ppuOpenBus = (byte)((ppuOpenBus & (~mask & 0xFF)) | (value & mask));
		long deadline = ppuDotCounter + PpuOpenBusDecayDots;
		for (int b = 0; b < 8; b++) if ((mask & (1 << b)) != 0) ppuOpenBusDecayAt[b] = deadline;
	}

	private byte ReadPpuOpenBus()
	{
		for (int b = 0; b < 8; b++) if (ppuDotCounter >= ppuOpenBusDecayAt[b]) ppuOpenBus &= (byte)~(1 << b);
		return ppuOpenBus;
	}

	private byte fineX; //x
	private ushort v; //current VRAM address
	private ushort t; //temp VRAM address

	private int scanlineCycle;
	private int scanline;

	// KNOWN GAP, deliberately not implemented here - see the note above the scanline-wrap test in
	// Step(). Hardware drops the last dot of the pre-render scanline every other frame (89342 dots
	// then 89341), and this core does not.

	// === The loopy-v render pipeline's per-dot schedule, precomputed ===
	//
	// vPipelineOn answers "is this scanline one where the PPU drives v, and is rendering on"; it is
	// recomputed only when the scanline advances or PPUMASK changes. DotAction then answers "does
	// this dot do anything" in one indexed load. Together they keep the 89342-iteration Step loop
	// paying a bool test and an array read for the ~93% of dots that do nothing.
	private const byte ActNone = 0, ActIncX = 1, ActEndOfLine = 2, ActCopyHori = 3, ActCopyVert = 4;

	// 512 entries, not 341, and indexed with `& 511`: that lets the JIT drop the bounds check on
	// what is otherwise the single hottest array read in the emulator. Entries 341-511 are never
	// reached (scanlineCycle is 0-340) and stay ActNone.
	private const int DotActionMask = 511;

	private static readonly byte[] DotAction = BuildDotAction();

	private static byte[] BuildDotAction()
	{
		var a = new byte[DotActionMask + 1];
		// One coarse-X increment per background tile fetched: dots 8, 16, ... 256, then the two
		// tiles prefetched for the next scanline at 328 and 336.
		for (int d = 8; d <= 256; d += 8) a[d] = ActIncX;
		a[328] = ActIncX;
		a[336] = ActIncX;
		a[256] = ActEndOfLine;                       // that increment PLUS the vertical one
		a[257] = ActCopyHori;                        // hori(v) := hori(t)
		for (int d = 280; d <= 304; d++) a[d] = ActCopyVert;  // vert(v) := vert(t), pre-render only
		return a;
	}

	private bool vPipelineOn;

	// Cached "the PPU's position at a CPU access is trustworthy", refreshed per scanline and per
	// $2001 write. Gates the $2007 rendering-collision model - see CollideDataAccessWithRender.
	private bool dataPortCollision;

	// After a savestate load: recompute the per-line cached flags for the line the state was taken on.
	// A freshly constructed core would otherwise finish the current scanline with vPipelineOn false
	// (no fetches, no coarse-X/Y increments, no dot-257 copy).
	private void RefreshLineFlagsAfterLoad() => UpdateVPipelineFlag();

	private void UpdateVPipelineFlag()
	{
		// Visible scanlines and the pre-render line are the ones that fetch; with rendering off the
		// PPU stops driving v entirely and it stays wherever the CPU left it. Read once per scanline
		// (and per $2001 write) rather than per dot; bus can be null during construction and core
		// hot-swap, which is why this is not done in the constructor.
		vPipelineOn = (scanline < 240 || scanline == 261) && (PPUMASK & 0x18) != 0;
		// Four-screen carts: CIRAM ($2000-$27FF) + the cart's 2 KiB ($2800-$2FFF) live in one 4 KiB vram (CIRAM first, so traces
		// and states keep CIRAM at 0-$7FF). Checked here because the cartridge is attached after construction and a state may bring a 2 KiB vram.
		fourScreen = bus?.cartridge?.fourScreen == true;
		if (fourScreen && vram.Length < 4096) { var nv = new byte[4096]; Array.Copy(vram, nv, vram.Length); vram = nv; }
		dataPortCollision = bus?.PpuCaughtUpPerInstruction ?? false;
		// Per-line caches for the pixel pipeline: only MMC5 listens to per-tile fetch hooks, and with no
		// cartridge the power-on test pattern is left on screen.
		hasCartridge = bus?.cartridge != null;
		if (inLump && ReferenceEquals(bus!.cartridge?.mapper, flagsMapper)) return;   // PPURUN: the rest depends on the mapper object only, and the page table moves with ChrMapSeq inside a lump
		flagsMapper = bus?.cartridge?.mapper;
		mmc3Lines = flagsMapper is Mapper4;
		mmc5TileHooks = bus?.cartridge?.mapper is Mapper5;
		// speed: these mappers (exact types) keep IMapper's default nametable hooks (no override, -1 / false), so a nametable fetch can skip the two interface calls
		var mt = bus?.cartridge?.mapper?.GetType();
		ntPlainMapper = mt == typeof(Mapper0) || mt == typeof(Mapper1) || mt == typeof(Mapper2) || mt == typeof(Mapper3) || mt == typeof(Mapper4) || mt == typeof(Mapper7) || mt == typeof(Mapper30);
		// NES-LAZY t005 (NESLAZY_CHRPAGES): the same exact-type whitelist; the page table is rebuilt at the next fetch (once a line at least)
		chrPagesOn = ntPlainMapper && bus!.Lazy.ChrPages;
		if (bus != null) chrSeq = unchecked(bus.ChrMapSeq - 1);
		chrBuiltThisLine = false;
	}

	// === NES-LAZY t005: CHR and nametable page pointers for the four fetch sites (BG pattern, nametable, attribute, sprite pattern) ===
	// For the whitelisted exact mapper types PPURead has no side effects and IMapper.TryPpuToChrIndex gives the index it reads, so the
	// table holds, per 1 KiB of $0000-$1FFF, the chip and the index of the page's first byte (null = that page stays on the slow path),
	// and per nametable the vram offset. Rebuilt lazily when the bus's ChrMapSeq moves (every CPU write to cartridge space, every state
	// load), at every line start and $2001 write, and after a PPU state load. Butchering mode (any Butcher object) always takes the slow path.
	private bool chrPagesOn;
	private int chrSeq = -1;
	private bool chrBuiltThisLine;
#if NES_TWIN
	// twin-only planted control (NESLAZY_T005PLANT=1): CPU writes no longer rebuild the table, only line starts do (a stale-bank bug)
	private static readonly bool T005Plant = System.Environment.GetEnvironmentVariable("NESLAZY_T005PLANT") == "1";
#else
	private const bool T005Plant = false;
#endif
	private readonly byte[]?[] chrPage = new byte[]?[8];
	private readonly int[] chrPageOff = new int[8];
	private readonly int[] ntPageOff = new int[4];

	private void RebuildChrPages()
	{
		chrSeq = bus.ChrMapSeq; chrBuiltThisLine = true;
		var c = bus.cartridge; var m = c.mapper;
		byte[] chip = c.chrBanks > 0 ? c.chrROM : c.chrRAM;
		for (int k = 0; k < 8; k++)
		{
			ushort a = (ushort)(k << 10);
			if (m.TryPpuToChrIndex(a, out int i0) && m.TryPpuToChrIndex((ushort)(a + 0x3FF), out int i1) && i0 >= 0 && i1 == i0 + 0x3FF && i1 < chip.Length)
			{ chrPage[k] = chip; chrPageOff[k] = i0; }
			else chrPage[k] = null;
		}
		for (int n = 0; n < 4; n++) ntPageOff[n] = MirrorVRAMAddressUnbent((ushort)(0x2000 + (n << 10)));
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	private byte FetchChr(ushort address)
	{
		if (chrPagesOn && address < 0x2000 && bus.Butcher == null)
		{
			if (chrSeq != bus.ChrMapSeq && !(T005Plant && chrBuiltThisLine)) RebuildChrPages();
			var p = chrPage[address >> 10];
			if (p != null) return p[chrPageOff[address >> 10] + (address & 0x3FF)];
		}
		return Read(address);
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	private byte FetchNt(ushort address)
	{
		if (chrPagesOn && bus.Butcher == null && (address & 0x3FFF) - 0x2000 < 0x1F00 && (address & 0x3FFF) >= 0x2000)
		{
			if (chrSeq != bus.ChrMapSeq && !(T005Plant && chrBuiltThisLine)) RebuildChrPages();
			return vram[ntPageOff[(address >> 10) & 3] + (address & 0x3FF)];
		}
		return Read(address);
	}
	private bool mmc5TileHooks, hasCartridge, ntPlainMapper, fourScreen;
	// PPUMASK-derived colour-output state, refreshed whenever $2001 changes and at the top of every
	// scanline. Both are pure output-stage effects - they never touch what is stored in palette RAM.
	//   greyMask  - PPUMASK bit 0 (greyscale) ANDs the palette INDEX with $30 on its way out of
	//               palette RAM, collapsing all four colour columns onto the grey one.
	//   emphBase  - byte offset into EmphasisPaletteBytes selected by PPUMASK bits 5/6/7.
	private int emphBase, emphRow;   // emphRow: the same block as a row of EmphasisPaletteRgba (emphBase / 3)
	private int greyMask = 0x3F;

	private void RefreshColorMask()
	{
		emphBase = ((PPUMASK >> 5) & 0x07) * 192; emphRow = emphBase / 3;
		greyMask = (PPUMASK & 0x01) != 0 ? 0x30 : 0x3F;
		UpdateVPipelineFlag(); // PPUMASK bits 3/4 also gate the loopy-v pipeline
	}

	// Lazy framebuffer allocation to reduce startup memory; allocate on first use
	private byte[]? frameBuffer = null;
	private int staticFrameCounter = 0;

	public PPU_FIX(Bus bus)
	{
		this.bus = bus;

		vram = new byte[2048];
		paletteRAM = new byte[32];
		oam = new byte[256];

		// Palette RAM powers on zero-filled, matching FCEUX (its PALRAM is zeroed at power-on).
		// Real hardware powers up with indeterminate palette contents, so there is no single
		// "correct" fill - but matching FCEUX is what lets a .fm2 recorded there replay
		// identically here, which is the point of the FIX cores. The old cosmetic default ramp
		// (InitializeDefaultPalette, kept below but no longer called) made every game's first
		// frames differ from FCEUX before the game wrote its own palette.
		// paletteRAM is already zero-filled by `new byte[32]`.

		PPUADDR = 0x0000;
		PPUCTRL = 0x00;
		PPUSTATUS = 0x00;
		PPUMASK = 0x00;

		ppuDataBuffer = 0x00;

		scanlineCycle = 0;
		scanline = 0;
		
		// Defer framebuffer allocation and any test pattern generation until first use
	}

	private void EnsureFrameBuffer()
	{
		if (frameBuffer == null || frameBuffer.Length != ScreenWidth * ScreenHeight * 4)
		{
			frameBuffer = new byte[ScreenWidth * ScreenHeight * 4];
		}
	}


	// New batched step to reduce managed/WASM call overhead; processes 'elapsedCycles' PPU cycles
	private static readonly byte[] EventDot = BuildEventDot();
	private static byte[] BuildEventDot() { var t = new byte[342]; t[1] = t[3] = 1; for (int d = 261; d <= 319; d++) if (((d - 257) & 7) == 4 || ((d - 257) & 7) == 6) t[d] = 1; return t; }
	// The line whose MMC3 A12 clock already happened (see the sprite-fetch hook below); -1 = none yet this line.
	private int mmc3ClockedLine = -1;
	// Not in the savestate: a state taken after this line's clock (past dot 261 with rendering on) already had it.
	private void DeriveMmc3ClockedLine() => mmc3ClockedLine = scanlineCycle > 261 && (PPUMASK & 0x18) != 0 ? scanline : -1;

#if NES_TWIN
	/// <summary>Planted divergence for the twin's self-test (<c>--nestwin --plant sprite0</c>): sprite 0's leftmost column does not hit (the hit comes a dot late). 0 = off. Test only.</summary>
	public int TwinPlantSprite0;
	/// <summary>More planted divergences (MODEL.md section 5): the vblank flag and its NMI come N dots late; MMC3 is clocked N dots early (dot 261 - N). 0 = off. Test only.</summary>
	public int TwinPlantNmiDots, TwinPlantM3Early;
	/// <summary>The latches the savestate does not hold (the twin's S stream takes them beside it).</summary>
	public string TwinExtraState() => $"suppressVblank={suppressVblank} mmc3ClockedLine={mmc3ClockedLine} vPipelineOn={vPipelineOn} lastInterruptDot={LastInterruptDot}";
#endif

	public void Step(int elapsedCycles)
	{
		ppuDotCounter += elapsedCycles;
		if (bus.cpu is CPU_FIX { Mmc3IrqHeld: true } heldCpu && bus.cartridge.mapper is Mapper4 { IrqLine: false }) heldCpu.ReleaseMmc3Irq();   // $E000 dropped MMC3's line before the IRQ was taken
		for (int c = 0; c < elapsedCycles; c++)
		{
			// Speed (Lite AOT, 2026-11-14): lines 240-260 (after 241's dot 1) do nothing per dot but count - no fetches, no pixels, no loopy-v, no events -
			// so the dots up to the line's last one are counted in one step (line 240 only after its dot 3: the MMC5 hook drops the "in frame" flag there - skipping it left
			// $5204 bit 6 set for a whole frame whenever a batch began at 240:0-2, and Nobunaga's Ambition 2 lost a frame each time); the last dot runs below as always (the end of line). With a $2006 copy
			// in flight (vUpdateDelay) every dot runs.
#if NES_TWIN
			if (scanline >= 240 && scanline <= 260 && vUpdateDelay == 0 && (scanline != 241 || scanlineCycle > 1 + TwinPlantNmiDots) && (scanline != 240 || scanlineCycle > 3))   // the planted late vblank dot is stepped singly too
#else
			if (scanline >= 240 && scanline <= 260 && vUpdateDelay == 0 && (scanline != 241 || scanlineCycle > 1) && (scanline != 240 || scanlineCycle > 3))
#endif
			{
				int k = Math.Min(340 - scanlineCycle, elapsedCycles - 1 - c);
				if (k > 0) { scanlineCycle += k; c += k; }
			}
			if (vUpdateDelay > 0 && --vUpdateDelay == 0) v = vUpdatePending;
			// Hardware clears VBlank (bit 7), sprite-0 hit (bit 6) and sprite overflow (bit 5) at
			// PRE-RENDER scanline 261, dot 1 - not at scanline 0 dot 0, and not only bits 7/6.
			// Clearing a full scanline late shifted the entire vblank window against rendering:
			// measured against Mesen as a constant ~326-dot phase offset, stable across 3000 frames
			// (see project_vrun_accuracy memory). Latent for a game that only waits on NMI, but it
			// is the classic cause of a corrupt top scanline for one that busy-waits on $2002 and
			// then races VRAM writes against the end of vblank, and it mis-times any raster effect
			// that counts cycles from the NMI.
			int sc = scanlineCycle;   // speed: dots 1, 3 and the sprite-fetch dots 261-319 are the only ones the event checks below can match (one table lookup instead of the comparisons)
			bool eventDot = (uint)sc < (uint)EventDot.Length && EventDot[sc] != 0;
			if (eventDot && scanline == 261 && sc == 1)
			{
				PPUSTATUS &= 0x1F;
				// 2C02 OAMADDR quirk (nesdev "PPU registers", Mesen): if OAMADDR is 8 or more when rendering starts, the eight
				// bytes at OAMADDR & $F8 are copied over OAM 0-7. Raid 2020 rotates its sprites by DMAing from $2003 = $40 and
				// relies on the copy (sprites 0-1 hidden); without it two sprites drew at the wrong place every other frame.
				if ((PPUMASK & 0x18) != 0 && OAMADDR >= 8) { int src = OAMADDR & 0xF8; for (int i = 0; i < 8; i++) oam[i] = oam[src + i]; }
			}

			// Hardware raises VBlank at scanline 241 dot 1, asserting /NMI there when enabled. This
			// used to live in the end-of-scanline block below, which fired it at the END of 241 -
			// i.e. scanline 242 dot 0, 340 dots late.
#if NES_TWIN
			// the planted bug: the flag and the NMI at 241:(1 + N) instead of 241:1 (N = 0 unless the twin's self-test set it)
			bool vblDot = scanline == 241 && sc == 1 + TwinPlantNmiDots && (eventDot || TwinPlantNmiDots != 0);
			if (vblDot && suppressVblank) suppressVblank = false;
			else if (vblDot)
#else
			if (eventDot && scanline == 241 && sc == 1 && suppressVblank) suppressVblank = false;
			else if (eventDot && scanline == 241 && sc == 1)
#endif
			{
				PPUSTATUS |= 0x80;
#if NES_TWIN
				if (TwinPlantNmiDots != 0) bus.TwinFired++;
				bus.Twin?.OnPpuEvent(bus, NesTwinTap.EvVblankFlag, ppuDotCounter - elapsedCycles + c, 0);
#endif
				if ((PPUCTRL & 0x80) != 0)
				{
					LastInterruptDot = ppuDotCounter - elapsedCycles + c;
					bus.cpu.RequestNMI();
#if NES_TWIN
					bus.Twin?.OnPpuEvent(bus, NesTwinTap.EvNmiEdge, LastInterruptDot, 0);
					if (bus.Twin?.Census is { } cnN) { cnN.NmiEdges++; cnN.CatchUp(bus, NesCensus.CuNmiEdge); }
#endif
				}
			}

			// Background/sprite fetches, shifters and one pixel out per dot - see RenderDot. Runs
			// before the loopy-v actions below so a fetch at dot 8k reads v before that dot's
			// coarse-X increment, as on hardware.
			if (scanline < 240 || scanline == 261) RenderDot();

			// MMC5 IRQ tick at early cycle 3 when rendering enabled
			if (eventDot && scanline >= 0 && scanline <= 240 && scanlineCycle == 3)
			{
				bool renderingOn = (PPUMASK & 0x18) != 0;
				if (bus.cartridge.mapper is Mapper5 mmc5)
				{
					mmc5.PpuScanlineHook(scanline, renderingOn);
#if NES_TWIN
					if (bus.Twin?.Census is { } cn5) { cn5.Mmc5LineHooks++; cn5.CatchUp(bus, NesCensus.CuMmc5Line); }
#endif
					if (mmc5.IsIrqAsserted()) bus.cpu.RequestIRQ(true);
				}
			}

			// MMC3 counts A12 rises from the sprite fetches, which happen on the pre-render line too.
			// Leaving 261 out skipped one clock per frame, so the counter reloaded on line 0
			// instead of 261 and every MMC3 IRQ landed one scanline late (SMB3's status-bar split
			// ran on 194 where Mesen runs it on 193, drawing the bar one row low). Clocked at dot 261,
			// the A12 rise of the first sprite-pattern fetch, rather than the commonly quoted 260 - with
			// CPU_FIX's last-cycle IRQ poll that puts Mega Man 3's MMC3-timed split writes on Mesen's dots.
			// Rendering switched on later in the sprite-fetch window (dots 262-320) still raises A12 on the next sprite
			// pattern fetch, and Mesen 2.1.1 counts that line: Hunt for Red October blanks lines 153-162 and turns the
			// background back on at 162:303, so its status-bar IRQ came a line (or two) late (OAM 42, from frame 2691).
			if (eventDot && scanlineCycle == 3) mmc3ClockedLine = -1;
#if NES_TWIN
			// the planted bug: the clock on dot 261 - N (N = 0 unless the twin's self-test set it)
			if ((eventDot || (TwinPlantM3Early != 0 && scanlineCycle == 261 - TwinPlantM3Early)) && (scanline < 240 || scanline == 261) && scanlineCycle >= 261 - TwinPlantM3Early && mmc3ClockedLine != scanline)
#else
			if (eventDot && (scanline < 240 || scanline == 261) && scanlineCycle >= 261 && mmc3ClockedLine != scanline)
#endif
			{
				if ((PPUMASK & 0x18) != 0 && bus.cartridge.mapper is Mapper4)
				{
					mmc3ClockedLine = scanline;
					Mapper4 mmc3 = (Mapper4)bus.cartridge.mapper;
					mmc3.ClockScanlineCounterHardware();
#if NES_TWIN
					if (TwinPlantM3Early != 0) bus.TwinFired++;
					bus.Twin?.OnPpuEvent(bus, NesTwinTap.EvMmc3Clock, ppuDotCounter - elapsedCycles + c, mmc3.IRQPending() ? 1 : 0);
					if (bus.Twin?.Census is { } cn3) { cn3.Mmc3Clocks++; if (mmc3.IRQPending()) cn3.Mmc3Irqs++; cn3.CatchUp(bus, NesCensus.CuMmc3Clock); }
#endif
					if (mmc3.IRQPending())
					{
						if (bus.cpu is CPU_FIX fixCpu) { fixCpu.RequestIRQAtDot(ppuDotCounter - elapsedCycles + c); fixCpu.Mmc3IrqHeld = true; } else bus.cpu.RequestIRQ(true);
						mmc3.ClearIRQ();
					}
				}
			}

			// === The rendering pipeline's own updates to v (the "loopy-v") ===
			//
			// v is the PPU's live VRAM address register, not a shadow of the last CPU write. On a
			// scanline where rendering is enabled the PPU drives it itself, and the CPU only sees
			// that value through $2007 or by a debugger looking at it. This block is that driver,
			// at the dots hardware uses:
			//   dots 8,16..256  coarse X += 1 (bit 10, the nametable-X select, flips when it
			//                   wraps past 31) - one increment per background tile fetched
			//   dot 256         fine Y += 1, carrying into coarse Y, which wraps at 29 with a
			//                   nametable-Y flip (and at 31 without one, for out-of-range scrolls)
			//   dot 257         hori(v) := hori(t) - reloads coarse X + nametable X for the line
			//   dots 280-304    (pre-render only) vert(v) := vert(t), repeated every dot so a CPU
			//                   write landing inside the window is overwritten, as on hardware
			//   dots 328,336    coarse X += 1 twice more - the two tiles prefetched for the NEXT
			//                   scanline, which is why v reads t+2 coarse X at the start of a line
			//
			// It runs ONLY while rendering is enabled, which is what makes $2007 usable: with
			// rendering off (forced blank or vblank) hardware leaves v exactly where the CPU put
			// it. The old code ran CopyXFromTToV()/IncrementY() unconditionally on every visible
			// scanline and assigned v = t at the end of pre-render, so v was clobbered even during
			// forced blank - which is why $2007 needed a private PPUADDR shadow to work at all.
			//
			// Cost matters here: this is inside a loop that runs 89342 times per frame, so the
			// question "does this dot do anything" is answered by one cached bool (vPipelineOn,
			// recomputed only when the scanline advances or $2001 is written) plus one lookup in a
			// 341-entry table, instead of the five or six comparisons the dot numbers would need.
			// Measured on page1_binty: spelling the tests out cost 13% of frame time, this costs 3%.
			byte dotAct;
			if (vPipelineOn && (dotAct = DotAction[scanlineCycle & DotActionMask]) != ActNone)
			{
				switch (dotAct)
				{
					case ActIncX:
						IncrementX(ref v);
						break;
					case ActEndOfLine:
						IncrementX(ref v);
						IncrementY();
						break;
					case ActCopyHori:
						CopyXFromTToV();
						break;
					case ActCopyVert:
						if (scanline == 261) CopyYFromTToV();
						break;
				}
			}

			scanlineCycle++;

			// Odd frames with rendering on drop the pre-render line's last dot, making the frame
			// 89341 dots instead of 89342 - the half-dot average is where NTSC's 60.0988fps comes
			// from, and Mesen does exactly this (pre-render dot 339 -> end of line).
			//
			// This was tried once before and made things worse, because NES.RunFrame was also
			// trueing the PPU up by the 0-2 dots its NTSC budget cannot express in CPU cycles
			// (`Step(ntscDotBudget - globalCpuCycle*3)`) without ever crediting them back - so the
			// PPU crept ahead of 3 x CPU every frame, and vblank (hence the NMI) landed at a slowly
			// wandering CPU cycle. RunFrame now skips that true-up for PPU_FIX (it exists to stand
			// in for this skip on PPUs that do not model it), so the PPU runs at exactly 3 dots per
			// CPU cycle, as on hardware, and the frame length comes from here alone.
			if (scanline == 261 && scanlineCycle == 340 && oddFrame && (PPUMASK & 0x18) != 0)
				scanlineCycle = 341;
			if (scanlineCycle >= 341)
			{
				scanlineCycle = 0;

				// The sprites fetched during this line's hblank are the ones the next line shows.
				CommitNextLineSprites();

				// Butchering mode's sprite-0 guarantee (Glitch Boy does the same): bent tiles or a jittered sprite 0 can lose the
				// real hit, and a game polling $2002 for it (SMB's status-bar split) then spins inside its NMI forever - its sprite
				// DMA never runs again, so even switching every effect off would not free it. At the end of sprite 0's last row,
				// with the hit still clear and BG + sprites on, the hit is forced. Off = one null test per line.
				if (bus.Butcher != null && scanline < 240) ButcherSprite0Guarantee();
				// Butchering mode's bands: finish this line (a shift band rotates it), then take the next line's overrides.
				if (bus.Butcher is { BandsActive: true } bb) ButcherBands(bb);
				else if (bandAny) ClearBands();

				// (VBlank set / NMI assert moved to scanline 241 dot 1 in the per-dot section above -
				// firing it here meant the end of scanline 241, i.e. 340 dots late.)
				// (v = t at the end of pre-render replaced by the dot 280-304 vert(v) := vert(t)
				// copy above, which is both the right dots and the right BITS: hardware reloads only
				// fine Y, coarse Y and nametable Y there, never the horizontal half.)

				scanline++;
				if (scanline == TotalScanlines)
				{
					scanline = 0;
					oddFrame = !oddFrame;
				}
				UpdateVPipelineFlag();
			}
		}
	}



	// =====================================================================================
	// Lumps (VR sprint, NES-LAZY switches PPUDEBT and PPURUN; docs/projects/nes-ppu-lumps.md)
	// =====================================================================================
	//
	// PPUDEBT: the bus owes this PPU its dots and runs them in one call, at the latest in the bus access in which the PPU does something the
	// CPU can see without asking (NextEventAt), and before anything looks at or changes the PPU. PPURUN: inside such a call, dots that
	// nothing can interrupt are run in groups - a background tile (8 dots) at a time, a line with rendering off, the sprite fetches - with the
	// same fetches, the same latches at the end and the same pixels as Step()'s dot-by-dot code, which stays the reference and still runs
	// every dot that is not part of such a group (MMC5, Butchering mode, a $2006 copy in flight, a group cut by a register access).
	private bool inLump, mmc3Lines;
	private IMapper? flagsMapper;
	internal long DotsRun => ppuDotCounter;
	internal int LineNow => scanline;
	/// <summary>A frame run with PPUDEBT starts: whatever was changed from outside between two frames (ROM edits, corruption, mapper pokes) is picked up as an eager run would at its next line.</summary>
	internal void BeginLumps() { chrSeq = unchecked(bus.ChrMapSeq - 1); }

	/// <summary>PPUDEBT: the smallest dot count D such that running the PPU to D may show the CPU something by itself: the vblank NMI (241:1), an MMC3 clock (dot 261 of a
	/// rendered line, or the later sprite-fetch dots while the line is not clocked), and the entries into lines 240, 241 and 0, which <c>NES.NotePpuProgress</c> watches.
	/// May be too early (an early catch-up is always exact), never too late. Holds until $2001 is written or a state is loaded.</summary>
	internal long NextEventAt()
	{
		long d = ppuDotCounter; int c = scanlineCycle, s = scanline;
		if ((uint)c > 340 || (uint)s > 261) return d + 1;
		if (mmc3Lines && bus.cpu is CPU_FIX { Mmc3IrqHeld: true } && bus.cartridge.mapper is Mapper4 { IrqLine: false }) return d + 1;   // Step's release test must run at the next access
		bool m3 = mmc3Lines && (PPUMASK & 0x18) != 0;
		int left = 341 - c;   // dots to the start of the next line
		if (s < 240)
		{
			if (m3)
			{
				if (c <= 261) return d + 262 - c;
				if (c <= 319 && mmc3ClockedLine != s) return d + 1;
				if (s < 239) return d + left + 262;
			}
			return d + left + (239 - s) * 341;
		}
		if (s == 240) return d + left;
		if (s == 241 && c <= 1) return d + 2 - c;
		if (s < 261) return d + left + (260 - s) * 341 + (m3 ? 262 : 340);
		if (m3 && c <= 261) return d + 262 - c;
		if (m3 && c <= 319 && mmc3ClockedLine != s) return d + 1;
		return d + (c < 339 ? 340 - c : 1);   // the odd frame's pre-render line is a dot short
	}

	/// <summary>Runs <paramref name="n"/> dots exactly as Step(n) does, in groups where it can (PPURUN).</summary>
	internal void StepLump(int n)
	{
		if (!bus.Lazy.PpuRun) { Step(n); return; }
#if NES_TWIN
		if (TwinPlantSprite0 != 0 || TwinPlantNmiDots != 0 || TwinPlantM3Early != 0) { Step(n); return; }
#endif
		inLump = true;
		while (n > 0)
		{
			int k = 0, c = scanlineCycle;
			if (scanline < 240)
			{
				if (vUpdateDelay == 0) k = RunGroup(n);
				if (k == 0) { k = (uint)(c - 1) < 256 ? 8 - ((c - 1) & 7) : c >= 257 && c < 262 && mmc3Lines ? 262 - c : 1; if (k > n) k = n; Step(k); }
			}
			else { k = 341 - c; if (k > n || k <= 0) k = n; Step(k); }
			n -= k;
		}
		inLump = false;
	}

	// One group of dots of a visible line, starting at the current dot: returns how many were run (0 = none fits here: the caller steps).
	private int RunGroup(int n)
	{
		int c = scanlineCycle;
		if (mmc5TileHooks || !hasCartridge || bandAny || bus.Butcher != null) return 0;
		if (c == 0) { if (frameBuffer == null) return 0; scanlineCycle = 1; ppuDotCounter++; return 1; }   // dot 0: nothing
		int k;
		if (!vPipelineOn)
		{
			// rendering off: the backdrop on dots 1-256, the empty sprite evaluation on 257, nothing after it
			if (c <= 256)
			{
				if (frameBuffer == null) return 0;
				k = 257 - c; if (k > n) k = n;
				uint col = EmphasisPaletteRgba[emphRow + (paletteRAM[0] & greyMask)];
				System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(frameBuffer.AsSpan((scanline * ScreenWidth + c - 1) * 4, k * 4)).Fill(col);
				if (c <= 3 && c + k > 3) mmc3ClockedLine = -1;
			}
			else
			{
				k = 340 - c; if (k <= 0) return 0; if (k > n) k = n;
				if (c == 257) { nSprCount = 0; nSprZeroOnLine = false; }
			}
			scanlineCycle = c + k; ppuDotCounter += k;
			return k;
		}
		if (c <= 249)
		{
			if ((c & 7) != 1 || n < 8 || frameBuffer == null) return 0;
			int tiles = (257 - c) >> 3; if (tiles > n >> 3) tiles = n >> 3;
			RunTiles(c - 1, tiles);
			k = tiles * 8;
		}
		else if (c >= 258 && c <= 320)
		{
			if (mmc3Lines && mmc3ClockedLine != scanline) return 0;   // MMC3 has not counted this line yet: its dots one by one
			k = 321 - c; if (k > n) k = n;
			int last = c + k - 1;
			for (int s = 0; s < nSprCount; s++)
			{
				int lo = 262 + s * 8;   // dot 257 + 8s + 5: the low byte; two dots later the high one
				if (lo >= c && lo <= last) FetchSpritePattern(s, false);
				if (lo + 2 >= c && lo + 2 <= last) FetchSpritePattern(s, true);
			}
			if (dataPortCollision) for (int d = last - 7 > c ? last - 7 : c; d <= last; d++) TrackFetchAddr(d);   // the latch is rewritten at least every 5 dots, and v stands still here
		}
		else if (c == 321 || c == 329)
		{
			if (n < 8) return 0;
			if (c == 321 && !ntPlainMapper) bus.cartridge?.mapper?.PpuPhaseHint(false, (PPUCTRL & 0x20) != 0, true);
			bgShiftLo <<= 1; bgShiftHi <<= 1; atShiftLo <<= 1; atShiftHi <<= 1;
			LoadBgShifters(); FetchBgNametable(); FetchBgAttribute();
			bgPatternAddr = BgPatternAddress(); bgNextLo = FetchChr(bgPatternAddr); bgNextHi = FetchChr((ushort)(bgPatternAddr + 8));
			bgShiftLo <<= 7; bgShiftHi <<= 7; atShiftLo <<= 7; atShiftHi <<= 7;
			if (dataPortCollision) fetchAddr = (ushort)(bgPatternAddr + 8);
			IncrementX(ref v);
			k = 8;
		}
		else if (c == 337 && n >= 4)
		{
			// the last tile into the shifters, the next line's first nametable byte, and the end of the line
			bgShiftLo <<= 1; bgShiftHi <<= 1; atShiftLo <<= 1; atShiftHi <<= 1;
			LoadBgShifters(); FetchBgNametable();
			if (dataPortCollision) fetchAddr = (ushort)(0x2000 | (v & 0x0FFF));
			ppuDotCounter += 4; scanlineCycle = 0;
			CommitNextLineSprites();
			scanline++;
			UpdateVPipelineFlag();
			return 4;
		}
		else return 0;
		scanlineCycle = c + k; ppuDotCounter += k;
		return k;
	}

	// 8 pixels of one bit plane byte as 8 bytes, the leftmost pixel (bit 7) in the lowest byte.
	private readonly ulong[] spread = BuildSpread();
	private static ulong[] BuildSpread()
	{
		var t = new ulong[256];
		for (int b = 0; b < 256; b++) { ulong q = 0; for (int j = 0; j < 8; j++) if ((b & (0x80 >> j)) != 0) q |= 1UL << (j * 8); t[b] = q; }
		return t;
	}
	private readonly uint[] rgbaTable = EmphasisPaletteRgba;
	private readonly uint[] lineRgba = new uint[32];   // the 32 palette entries as output pixels; entries 4, 8, 12 = the backdrop

	// This line's sprites laid out once: per column 0 = no opaque sprite pixel, else 0x10 | palette << 2 | pixel, + 0x20 behind the background, + 0x40 sprite 0.
	private readonly byte[] sprLine = new byte[264];
	private bool sprLineBuilt; private int sprLineLo, sprLineHi;
	private void BuildSpriteLine()
	{
		var b = sprLine;
		if (sprLineHi > sprLineLo) Array.Clear(b, sprLineLo, sprLineHi - sprLineLo);
		sprLineLo = sprSpanLo; sprLineHi = sprSpanHi; sprLineBuilt = true;
		for (int i = sprCount - 1; i >= 0; i--)   // the lowest sprite with an opaque pixel wins
		{
			int lo = sprLo[i], hi = sprHi[i];
			if ((lo | hi) == 0) continue;
			int at = sprAttr[i], x = sprX[i];
			int v = 0x10 | (at & 3) << 2 | (at & 0x20) | (i == 0 && sprZeroOnLine ? 0x40 : 0);
			bool flip = (at & 0x40) != 0;
			for (int dx = 0; dx < 8; dx++)
			{
				int bit = flip ? dx : 7 - dx;
				int p = ((lo >> bit) & 1) | (((hi >> bit) & 1) << 1);
				if (p != 0) b[x + dx] = (byte)(v | p);
			}
		}
	}

	// Dots x+1 .. x+8*tiles of a rendered visible line (x a multiple of 8). Per tile, what RenderDot and the loopy-v schedule do over its 8 dots: the
	// shifters move 8 times (the first dot loads the tile fetched before; dot 1 of the line neither shifts nor loads: dots 321-337 did), nametable,
	// attribute and pattern bytes are fetched from the same v, 8 pixels come out of the shifters, then coarse X (and at dot 256 Y) moves on.
	private void RunTiles(int x, int tiles)
	{
		if (x == 0) mmc3ClockedLine = -1;   // dot 3
		int mask = PPUMASK;
		var lut = lineRgba;
		{
			var pr = paletteRAM; var rgba = rgbaTable; int row = emphRow, grey = greyMask;
			for (int i = 0; i < lut.Length; i++) lut[i] = rgba[row + (pr[i] & grey)];
			lut[4] = lut[8] = lut[12] = lut[0];
		}
		bool pages = chrPagesOn;
		if (pages && chrSeq != bus.ChrMapSeq) RebuildChrPages();
		if (!sprLineBuilt) BuildSpriteLine();
		int sprLoX = (mask & 0x10) != 0 ? sprSpanLo : 256, sprHiX = sprSpanHi;
		if ((mask & 0x04) == 0 && sprLoX < 8) sprLoX = 8;
		int patBase = (PPUCTRL & 0x10) << 8, fineShift = 8 - fineX;
		var sp = spread; var nt = vram; var ntOff = ntPageOff; var chr = chrPage; var chrOff = chrPageOff;
		uint sLo = bgShiftLo, sHi = bgShiftHi, aLo = atShiftLo, aHi = atShiftHi;
		int tile = bgNextNt, at = bgNextAt, pLo = bgNextLo, pHi = bgNextHi, pAddr = bgPatternAddr, vv = v;
		ref uint dst = ref System.Runtime.CompilerServices.Unsafe.As<byte, uint>(ref frameBuffer![(scanline * ScreenWidth + x) * 4]);
		int end = x + tiles * 8;
		for (; x < end; x += 8)
		{
			if (x != 0)
			{
				sLo = (sLo << 1 & 0xFF00) | (uint)pLo; sHi = (sHi << 1 & 0xFF00) | (uint)pHi;
				aLo = (aLo << 1 & 0xFF00) | ((at & 1) != 0 ? 0xFFu : 0u); aHi = (aHi << 1 & 0xFF00) | ((at & 2) != 0 ? 0xFFu : 0u);
				tile = pages ? nt[ntOff[(vv >> 10) & 3] + (vv & 0x3FF)] : FetchNt((ushort)(0x2000 | (vv & 0x0FFF)));
			}
			int atLow = 0x3C0 | ((vv >> 4) & 0x38) | ((vv >> 2) & 0x07);
			int a = pages ? nt[ntOff[(vv >> 10) & 3] + atLow] : FetchNt((ushort)(0x2000 | (vv & 0x0C00) | atLow));
			at = (a >> (((vv >> 4) & 4) | (vv & 2))) & 3;
			pAddr = patBase + tile * 16 + ((vv >> 12) & 7);
			var page = pages ? chr[pAddr >> 10] : null;
			if (page != null) { int o = chrOff[pAddr >> 10] + (pAddr & 0x3FF); pLo = page[o]; pHi = page[o + 8]; }
			else { pLo = FetchChr((ushort)pAddr); pHi = FetchChr((ushort)(pAddr + 8)); }

			uint lo = (sLo >> fineShift) & 0xFF, hi = (sHi >> fineShift) & 0xFF;
			if ((mask & 0x08) == 0 || (x == 0 && (mask & 0x02) == 0)) lo = hi = 0;
			if (x + 8 > sprLoX && x < sprHiX) SpriteTile(ref dst, x, lo, hi, (aLo >> fineShift) & 0xFF, (aHi >> fineShift) & 0xFF, sprLoX);
			else if ((lo | hi) == 0)
			{
				var fill = System.Runtime.Intrinsics.Vector128.Create(lut[0]);
				System.Runtime.CompilerServices.Unsafe.WriteUnaligned(ref System.Runtime.CompilerServices.Unsafe.As<uint, byte>(ref dst), fill);
				System.Runtime.CompilerServices.Unsafe.WriteUnaligned(ref System.Runtime.CompilerServices.Unsafe.As<uint, byte>(ref System.Runtime.CompilerServices.Unsafe.Add(ref dst, 4)), fill);
			}
			else
			{
				ulong q = sp[(int)lo] | sp[(int)hi] << 1 | sp[(int)((aLo >> fineShift) & 0xFF)] << 2 | sp[(int)((aHi >> fineShift) & 0xFF)] << 3;
				uint q0 = (uint)q, q1 = (uint)(q >> 32);
				dst = lut[(int)(q0 & 15)];
				System.Runtime.CompilerServices.Unsafe.Add(ref dst, 1) = lut[(int)(q0 >> 8 & 15)];
				System.Runtime.CompilerServices.Unsafe.Add(ref dst, 2) = lut[(int)(q0 >> 16 & 15)];
				System.Runtime.CompilerServices.Unsafe.Add(ref dst, 3) = lut[(int)(q0 >> 24)];
				System.Runtime.CompilerServices.Unsafe.Add(ref dst, 4) = lut[(int)(q1 & 15)];
				System.Runtime.CompilerServices.Unsafe.Add(ref dst, 5) = lut[(int)(q1 >> 8 & 15)];
				System.Runtime.CompilerServices.Unsafe.Add(ref dst, 6) = lut[(int)(q1 >> 16 & 15)];
				System.Runtime.CompilerServices.Unsafe.Add(ref dst, 7) = lut[(int)(q1 >> 24)];
			}
			dst = ref System.Runtime.CompilerServices.Unsafe.Add(ref dst, 8);
			sLo = sLo << 7 & 0xFFFF; sHi = sHi << 7 & 0xFFFF; aLo = aLo << 7 & 0xFFFF; aHi = aHi << 7 & 0xFFFF;
			if ((vv & 0x1F) == 31) vv = (vv & 0xFFE0) ^ 0x0400; else vv++;
		}
		bgShiftLo = (ushort)sLo; bgShiftHi = (ushort)sHi; atShiftLo = (ushort)aLo; atShiftHi = (ushort)aHi;
		bgNextNt = (byte)tile; bgNextAt = (byte)at; bgNextLo = (byte)pLo; bgNextHi = (byte)pHi; bgPatternAddr = (ushort)pAddr;
		if (dataPortCollision) fetchAddr = (ushort)(pAddr + 8);
#if NES_TWIN
		if (bus.TwinPlantPixel != 0 && scanline == 100 && end == 256) { System.Runtime.CompilerServices.Unsafe.Add(ref dst, -1) ^= 1; bus.TwinFired++; }
#endif
		v = (ushort)vv;
		if (end == 256) IncrementY();
	}

	// The 8 pixels of a tile that sprites may touch: the priority mux and the sprite-0 hit of OutputPixel.
	private void SpriteTile(ref uint dst, int x, uint lo, uint hi, uint aLo, uint aHi, int from)
	{
		var lut = lineRgba; var line = sprLine;
		for (int j = 0; j < 8; j++)
		{
			int b = 7 - j, px = x + j;
			int bg = (int)((lo >> b & 1) | (hi >> b & 1) << 1), idx = bg == 0 ? 0 : (int)((aLo >> b & 1) << 2 | (aHi >> b & 1) << 3) | bg;
			int s = px >= from ? line[px] : 0;
			if (s != 0)
			{
				if (bg == 0) idx = s & 0x1F;
				else
				{
					if ((s & 0x40) != 0 && px != 255)
					{
#if NES_TWIN
						if ((PPUSTATUS & 0x40) == 0) bus.Twin?.OnPpuEvent(bus, NesTwinTap.EvSprite0Hit, scanline, px);
#endif
						PPUSTATUS |= 0x40;
					}
					if ((s & 0x20) == 0) idx = s & 0x1F;
				}
			}
			System.Runtime.CompilerServices.Unsafe.Add(ref dst, j) = lut[idx];
		}
	}


	public byte[] GetFrameBuffer() { EnsureFrameBuffer(); return frameBuffer!; }

	public void ClearBuffers()
	{
		// Release framebuffer so it will be recreated lazily on demand.
		frameBuffer = null;
	}

	public void GenerateStaticFrame()
	{
		EnsureFrameBuffer();
		// Old TV style static: fully decorrelated spatial noise each frame (no directional drift).
		// We derive a pseudo-random value from (x,y,frame) using a cheap integer hash.
		int w = ScreenWidth; int h = ScreenHeight;
		uint frameSeed = (uint)staticFrameCounter * 0x9E3779B1u + 0xB5297A4Du; // mix frame into seed
		for (int y = 0; y < h; y++)
		{
			uint rowSeed = frameSeed ^ (uint)(y * 0x1F123BB5u);
			for (int x = 0; x < w; x++)
			{
				uint h0 = rowSeed ^ (uint)(x * 0xA24BAEDCu);
				// Mix (Wang / xorshift-ish)
				h0 ^= h0 >> 15; h0 *= 0x2C1B3C6Du;
				h0 ^= h0 >> 12; h0 *= 0x297A2D39u;
				h0 ^= h0 >> 15;
				// Intensity 0..255 from high bits
				byte intensity = (byte)(h0 >> 24);
				// Optional subtle purple tint: mix grayscale with a lavender bias
				// Weight grayscale 75%, purple bias 25%.
				byte baseGray = intensity;
				// Purple bias curve (lavender ramp)
				byte pr = (byte)(40 + (intensity * 3) / 5);   // tends toward higher red
				byte pg = (byte)(intensity / 4);              // subdued green
				byte pb = (byte)(60 + (intensity * 4) / 5);   // stronger blue for violet
				byte r = (byte)((baseGray * 3 + pr) / 4);
				byte g = (byte)((baseGray * 3 + pg) / 4);
				byte b = (byte)((baseGray * 3 + pb) / 4);
				// Rare bright spark
				if ((h0 & 0x7FF) == 0) { r = g = b = 255; }
				int idx = (y * w + x) * 4;
				frameBuffer![idx + 0] = r;
				frameBuffer![idx + 1] = g;
				frameBuffer![idx + 2] = b;
				frameBuffer![idx + 3] = 255;
			}
		}
		staticFrameCounter++;
	}

	public void UpdateFrameBuffer()
	{
		// This method is called after rendering a frame
		// The frame buffer is already written pixel by pixel in RenderDot
		// Add some animated elements for testing
		EnsureFrameBuffer();
		if (bus?.cartridge == null)
		{
			AddAnimatedTestElements();
		}
	}


	// Frame parity for the odd-frame pre-render dot skip; toggles every frame, rendering or not.
	private bool oddFrame; // BrokenNes powers on at scanline 0, so its first pre-render line is Mesen's (even) frame 2

	// =====================================================================================
	// Per-dot rendering pipeline
	// =====================================================================================
	//
	// WHY: this core used to draw each scanline whole at dot 341, from state as it stood at the end
	// of the line. Anything a game changes partway along a line - fine-X scroll (applies from the
	// very next pixel), a CHR bank switch, a palette write, a $2001 mask change - then took effect
	// for the whole line, or for none of it. Measured against Mesen 2.1.1 that was the single largest
	// remaining source of wrong pictures: Bayou Billy's title rewrites $2005 at dot ~58 of every
	// line of its waving logo (every line drew with the next line's offset), and the split row of
	// every raster effect (Mega Man 3, Kirby, Zelda II, Lifeforce, SMB3) came out one row wrong.
	//
	// Now the background is fetched and shifted the way the 2C02 does it - nametable, attribute and
	// the two pattern bytes every 8 dots from the live v, into 16-bit shift registers reloaded every
	// 8 dots - and a pixel leaves the mux on every dot 1-256 using the live fine X, PPUMASK and
	// palette. Sprites for line N+1 are evaluated at dot 257 of line N and their patterns fetched
	// across dots 257-320 with the CHR banks in force at that moment; sprite-0 hit is raised at the
	// pixel where it happens. The loopy-v increments and copies are the existing DotAction schedule,
	// which this runs just ahead of on each dot.
	private ushort bgShiftLo, bgShiftHi, atShiftLo, atShiftHi;
	private byte bgNextNt, bgNextAt, bgNextLo, bgNextHi;

	// Sprites the current line shows (fetched during the previous line's hblank) ...
	private readonly byte[] sprX = new byte[8], sprLo = new byte[8], sprHi = new byte[8], sprAttr = new byte[8];
	private int sprCount;
	private bool sprZeroOnLine;
	// ... and the ones being evaluated/fetched for the next line.
	private readonly byte[] nSprX = new byte[8], nSprLo = new byte[8], nSprHi = new byte[8], nSprAttr = new byte[8], nSprTile = new byte[8], nSprRow = new byte[8];
	private int nSprCount;
	private bool nSprZeroOnLine;

	// Speed (Lite AOT, 2026-11-14): what RenderDot does at each dot, looked up once instead of a chain of range tests (same work, same order).
	//   bits 0-2  background: 0 nothing, 1 shift only, 2 shift + load the shifters + nametable fetch, 3 shift + attribute, 4 shift + pattern low, 5 shift + pattern high
	//   bit 3     a pixel out (dots 1-256)    bit 4  dot 257    bit 5  a sprite-pattern fetch dot (258-320, phase 5 or 7)    bit 6  dot 321
	/// <summary>The address the render pipeline last drove onto the PPU bus (a mid-render $2007 write lands there).</summary>
	private ushort fetchAddr;

	private const int RdBgMask = 7, RdPixel = 8, RdDot257 = 16, RdSprFetch = 32, RdDot321 = 64;
	private static readonly byte[] RdTab = BuildRdTab();
	private static byte[] BuildRdTab()
	{
		var t = new byte[341];
		for (int dot = 0; dot < 341; dot++)
		{
			int v = 0;
			if ((dot >= 2 && dot <= 257) || (dot >= 321 && dot <= 337))
				v = ((dot - 1) & 7) switch { 0 => 2, 2 => 3, 4 => 4, 6 => 5, _ => 1 };
			if (dot >= 1 && dot <= 256) v |= RdPixel;
			if (dot == 257) v |= RdDot257;
			else if (dot > 257 && dot <= 320) { int phase = (dot - 257) & 7; if (phase == 5 || phase == 7) v |= RdSprFetch; }
			else if (dot == 321) v |= RdDot321;
			t[dot] = (byte)v;
		}
		return t;
	}

	// The PPU bus address as the fetch pipeline drives it, on Mesen 2.1.1's schedule: each 2-dot fetch puts its
	// address out on its first (odd) dot - nametable, attribute, pattern low, pattern high - and dots 257-320 do two
	// garbage nametable fetches then the sprite pattern pair per slot (tile $FF for an empty slot). Only a $2007 write
	// during rendering looks at it (Commando's title is written with rendering on).
	private void TrackFetchAddr(int dot)
	{
		if (dot == 0) return;
		if (dot <= 256 || (dot >= 321 && dot <= 336))
		{
			switch (dot & 7)
			{
				case 1: fetchAddr = (ushort)(0x2000 | (v & 0x0FFF)); break;
				case 3: fetchAddr = AttrAddr(); break;
				case 5: fetchAddr = BgPatternAddress(); break;
				case 7: fetchAddr = (ushort)(BgPatternAddress() + 8); break;
			}
		}
		else if (dot <= 320)
		{
			// Mesen: garbage nametable (phase 0) and attribute (phase 2) fetches, then LoadSprite reads the low and high
			// pattern bytes in one go at phase 3, leaving the high byte's address on the bus.
			int ph = (dot - 257) & 7, slot = (dot - 257) >> 3;
			if (ph == 0) fetchAddr = (ushort)(0x2000 | (v & 0x0FFF));
			else if (ph == 2) fetchAddr = AttrAddr();
			else if (ph == 3)
			{
				bool tall = (PPUCTRL & 0x20) != 0;
				int tile = slot < nSprCount ? nSprTile[slot] : 0xFF, row = slot < nSprCount ? nSprRow[slot] : 0;
				if (slot < nSprCount && (nSprAttr[slot] & 0x80) != 0) row = (tall ? 15 : 7) - row;
				int addr = tall ? ((tile & 1) << 12) + ((tile & 0xFE) + (row >> 3)) * 16 + (row & 7) : ((PPUCTRL & 0x08) << 9) + tile * 16 + row;
				fetchAddr = (ushort)(addr + 8);
			}
		}
		else if (dot == 337 || dot == 339) fetchAddr = (ushort)(0x2000 | (v & 0x0FFF)); // the two extra nametable fetches
	}

	private ushort AttrAddr() => (ushort)(0x23C0 | (v & 0x0C00) | ((v >> 4) & 0x38) | ((v >> 2) & 0x07));

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	private void RenderDot()
	{
		int dot = scanlineCycle;
		int act = (uint)dot < (uint)RdTab.Length ? RdTab[dot] : 0;
		if (vPipelineOn)
		{
			if (dataPortCollision) TrackFetchAddr(dot);
			int bg = act & RdBgMask;
			if (bg != 0)
			{
				bgShiftLo <<= 1; bgShiftHi <<= 1; atShiftLo <<= 1; atShiftHi <<= 1;
				switch (bg)
				{
					case 2: // dots 9..257, 321, 329, 337: last tile into the shifters, next nametable byte
						LoadBgShifters();
						FetchBgNametable();
						break;
					case 3: FetchBgAttribute(); break;
					// The pattern address (tile, fine Y from v, table from $2000) is formed once, for the low
					// byte, and reused for the high byte - as on hardware and in Mesen 2.1.1 - so a mid-line
					// $2006/$2000 write landing between the two fetches cannot give one tile two rows or two
					// tables. Mega Man 3's stage-select split: 47 -> 60 of 61 frames exact.
					case 4: bgPatternAddr = BgPatternAddress(); bgNextLo = FetchChr(bgPatternAddr); break;
					case 5: bgNextHi = FetchChr((ushort)(bgPatternAddr + 8)); break;
				}
			}
			if ((act & (RdDot257 | RdSprFetch | RdDot321)) != 0)
			{
				if ((act & RdDot257) != 0)
				{
					bus.cartridge?.mapper?.PpuPhaseHint(true, ((PPUCTRL ^ bandTallXor) & 0x20) != 0, true);
					EvaluateNextLineSprites();
					// Dots 257-320 of every rendered line hold OAMADDR at 0 (hardware, Mesen). A game that leaves $2003 non-zero
					// and DMAs in the next vblank then fills OAM from 0, not from the stale address (Raid 2020: sprites 0-1 swapped).
					OAMADDR = 0;
				}
				else if ((act & RdSprFetch) != 0)
				{
					int slot = (dot - 257) >> 3;
					if (slot < nSprCount) FetchSpritePattern(slot, ((dot - 257) & 7) == 7);
				}
				else
				{
					bus.cartridge?.mapper?.PpuPhaseHint(false, ((PPUCTRL ^ bandTallXor) & 0x20) != 0, true);
				}
			}
		}
		else if ((act & RdDot257) != 0)
		{
			nSprCount = 0; nSprZeroOnLine = false; // rendering off: nothing is evaluated for the next line
		}

		if ((act & RdPixel) != 0 && scanline < 240) OutputPixel(dot - 1);
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	private void LoadBgShifters()
	{
		bgShiftLo = (ushort)((bgShiftLo & 0xFF00) | bgNextLo);
		bgShiftHi = (ushort)((bgShiftHi & 0xFF00) | bgNextHi);
		atShiftLo = (ushort)((atShiftLo & 0xFF00) | ((bgNextAt & 1) != 0 ? 0xFF : 0x00));
		atShiftHi = (ushort)((atShiftHi & 0xFF00) | ((bgNextAt & 2) != 0 ? 0xFF : 0x00));
	}

	// Band overrides for the line being drawn (Butcher.BandLine). All zero when no band is active.
	private int bandMaskClear, bandPtXor, bandNtXor, bandTallXor, bandShift; private bool bandAny;

	private void ClearBands() { bandMaskClear = bandPtXor = bandNtXor = bandTallXor = bandShift = 0; bandAny = false; }

	private void ButcherBands(Butcher bb)
	{
		if (bandShift != 0 && scanline < 240 && frameBuffer != null) ShiftRow(scanline, bandShift);
		int next = scanline + 1;
		if (next >= 240 || (PPUMASK & 0x18) == 0) { bandMaskClear = bandPtXor = bandNtXor = bandShift = 0; bandTallXor = bb.TallXor; bandAny = bandTallXor != 0; return; }
		bb.BandLine(next, out bandMaskClear, out bandPtXor, out bandNtXor, out bandShift, out int ySteps);
		bandTallXor = bb.TallXor;
		if (ySteps != 0) { int n = ((ySteps % 240) + 240) % 240; for (int i = 0; i < n; i++) IncrementY(); }
		bandAny = true;
	}

	/// <summary>A shift band: the finished row's picture moves left by <paramref name="by"/> pixels (right when negative), wrapping.</summary>
	private void ShiftRow(int line, int by)
	{
		var fb = frameBuffer!; int w = ScreenWidth;
		by = ((by % w) + w) % w; if (by == 0) return;
		int row = line * w * 4;
		var tmp = new byte[w * 4];
		Buffer.BlockCopy(fb, row, tmp, 0, w * 4);
		for (int x = 0; x < w; x++) Buffer.BlockCopy(tmp, ((x + by) % w) * 4, fb, row + x * 4, 4);
	}

	/// <summary>Butchering mode's VRAM rot (unsafe): the console's own 2 KB nametable RAM.</summary>
	public byte[] ButcherVram => vram;

	// Butchering mode's palette bus: the renderer's palette reads (5 index lines, 6 colour bits).
	private int PR(int i) => bus.Butcher?.PaletteBusFaults != null ? bus.Butcher.PaletteRead(i, 5, x => paletteRAM[x & 0x1F]) & 0x3F : paletteRAM[i];

	private void ButcherSprite0Guarantee()
	{
		if ((PPUSTATUS & 0x40) != 0 || (PPUMASK & 0x18) != 0x18) return;
		int y = oam[0];
		if (y >= 0xEF) return;
		int h = ((PPUCTRL ^ bandTallXor) & 0x20) != 0 ? 16 : 8;
		if (scanline == y + h) PPUSTATUS |= 0x40;
	}

	private void FetchBgNametable()
	{
		ushort ntAddr = (ushort)(0x2000 | ((v ^ bandNtXor) & 0x0FFF));
		if (mmc5TileHooks) bus.cartridge!.mapper.PpuNtFetch(ntAddr); // MMC5 ExRAM mode 1 tracks which tile is being fetched
		bgNextNt = FetchNt(ntAddr);
	}

	private void FetchBgAttribute()
	{
		if (mmc5TileHooks)
		{
			int mmc5Pal = bus.cartridge!.mapper.GetMmc5Mode1BgPaletteIndex();
			if (mmc5Pal >= 0) { bgNextAt = (byte)mmc5Pal; return; }
		}
		byte a = FetchNt((ushort)(0x23C0 | ((v ^ bandNtXor) & 0x0C00) | ((v >> 4) & 0x38) | ((v >> 2) & 0x07)));
		if ((v & 0x40) != 0) a >>= 4; // bottom half of the 32x32 attribute block
		if ((v & 0x02) != 0) a >>= 2; // right half
		bgNextAt = (byte)(a & 0x03);
	}

	private ushort BgPatternAddress() => (ushort)((((PPUCTRL ^ bandPtXor) & 0x10) << 8) + bgNextNt * 16 + ((v >> 12) & 0x07));

	// Line N's sprites are chosen during line N-1 (OAM Y is the row ABOVE the sprite's first row, so a
	// sprite is on line N when N - (y + 1) is inside its height). The pre-render line evaluates
	// nothing, which is why no sprite ever shows on line 0. Eight per line; a ninth sets overflow.
	private void EvaluateNextLineSprites()
	{
		nSprCount = 0; nSprZeroOnLine = false;
		if (scanline >= 240) return; // the pre-render line (261) evaluates nothing
		int h = ((PPUCTRL ^ bandTallXor) & 0x20) != 0 ? 16 : 8;
		// Line 239 still evaluates (for the line 240 that is never drawn): only its overflow flag can matter.
		bool keep = scanline < 239;
		int n = 0;
		for (; n < 64 && nSprCount < 8; n++)
		{
			int row = scanline - oam[n * 4];
			if ((uint)row >= (uint)h) continue;
			if (!keep) { nSprCount++; continue; }
			if (n == 0) nSprZeroOnLine = true;
			nSprTile[nSprCount] = oam[n * 4 + 1];
			nSprAttr[nSprCount] = oam[n * 4 + 2];
			nSprX[nSprCount] = oam[n * 4 + 3];
			nSprRow[nSprCount] = (byte)row;
			nSprLo[nSprCount] = 0; nSprHi[nSprCount] = 0;
			nSprCount++;
		}
		// Overflow, with the hardware's evaluation bug (as Mesen): once eight are found, the PPU keeps scanning but steps the byte
		// index m together with the sprite index n, so it compares tile / attribute / X bytes as if they were Y. Raid 2020 reads the
		// flag ($2002 bit 5) in its NMI as a timing/branch condition; the plain "ninth sprite in range" test missed it.
		if (nSprCount == 8)
		{
			int m = 0;
			while (n < 64)
			{
				int row = scanline - oam[n * 4 + m];
				if ((uint)row < (uint)h) { PPUSTATUS |= 0x20; break; }
				n++; m = (m + 1) & 3;
			}
		}
		if (!keep) nSprCount = 0;
	}

	// Replays Mesen 2.1.1's dot-by-dot sprite evaluator for this line from dot 65 through `dot`, and returns
	// the OAMADDR it leaves ((addrL & 3) | addrH << 2, written on every even dot). Only used when rendering is disabled
	// mid-evaluation; the per-line sprite result itself still comes from EvaluateNextLineSprites at dot 257.
	private byte OamAddrMidEvaluation(int dot)
	{
		int h = ((PPUCTRL ^ bandTallXor) & 0x20) != 0 ? 16 : 8;
		int addrH = (OAMADDR >> 2) & 0x3F, addrL = OAMADDR & 3, sec = 0; bool inRange = false, done = false; byte buf = 0; int addr = OAMADDR;
		for (int c = 65; c <= dot; c++)
		{
			if ((c & 1) == 1) { buf = oam[addr & 0xFF]; continue; }
			if (!done)
			{
				if (inRange)
				{
					addrL++; sec++;
					if (addrL >= 4) { addrH = (addrH + 1) & 0x3F; addrL = 0; if (addrH == 0) done = true; }
					if ((sec & 3) == 0) { inRange = false; if (addrL != 0) { done = true; } }
				}
				else if ((uint)(scanline - buf) < (uint)h && sec < 0x20 || (uint)(scanline - buf) < (uint)h && sec >= 0x20)
				{
					inRange = true; addrL++; sec++;
				}
				else if (sec < 0x20) { addrH = (addrH + 1) & 0x3F; addrL = 0; if (addrH == 0) done = true; }
				else { addrH = (addrH + 1) & 0x3F; addrL = (addrL + 1) & 3; if (addrH == 0) done = true; }
			}
			else addrH = (addrH + 1) & 0x3F;
			addr = (addrL & 3) | (addrH << 2);
		}
		return (byte)addr;
	}

	private void FetchSpritePattern(int slot, bool high)
	{
		bool tall = ((PPUCTRL ^ bandTallXor) & 0x20) != 0;
		int h = tall ? 16 : 8;
		int row = nSprRow[slot];
		if ((nSprAttr[slot] & 0x80) != 0) row = h - 1 - row;
		int tile = nSprTile[slot];
		int addr = tall
			? ((tile & 1) << 12) + ((tile & 0xFE) + (row >> 3)) * 16 + (row & 7)
			: ((PPUCTRL & 0x08) << 9) + tile * 16 + row;
		if (high) nSprHi[slot] = FetchChr((ushort)(addr + 8));
		else nSprLo[slot] = FetchChr((ushort)addr);
	}

	private void CommitNextLineSprites()
	{
		sprCount = nSprCount; sprZeroOnLine = nSprZeroOnLine;
		for (int i = 0; i < nSprCount; i++) { sprX[i] = nSprX[i]; sprLo[i] = nSprLo[i]; sprHi[i] = nSprHi[i]; sprAttr[i] = nSprAttr[i]; }
		nSprCount = 0; nSprZeroOnLine = false;
		RecalcSpriteSpan();
	}

	// Speed (Lite AOT, 2026-11-14): the x range [sprSpanLo, sprSpanHi) where this line's sprites have any opaque pixel. A pixel outside it skips the
	// sprite loop, which could only have found transparent pixels there: the output is unchanged. Recomputed whenever the line's sprite units change.
	private int sprSpanLo, sprSpanHi;
	private void RecalcSpriteSpan()
	{
		int lo = 256, hi = 0;
		for (int i = 0; i < sprCount; i++)
		{
			if ((sprLo[i] | sprHi[i]) == 0) continue;
			int x0 = sprX[i];
			if (x0 < lo) lo = x0;
			if (x0 + 8 > hi) hi = x0 + 8;
		}
		sprSpanLo = lo; sprSpanHi = hi; sprLineBuilt = false;
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	private void OutputPixel(int x)
	{
		if (x == 0) EnsureFrameBuffer();
		var fb = frameBuffer;
		if (fb == null || !hasCartridge) return; // no ROM: leave the test pattern alone

		int mask = PPUMASK & ~bandMaskClear;
		int colour;
		if ((mask & 0x18) == 0)
		{
			colour = paletteRAM[0]; // rendering off: the backdrop
		}
		else
		{
			int bgPix = 0, bgPal = 0;
			if ((mask & 0x08) != 0 && (x >= 8 || (mask & 0x02) != 0))
			{
				int sh = 15 - fineX;   // bit 15 - fineX of each shifter, without branches
				bgPix = ((bgShiftLo >> sh) & 1) | (((bgShiftHi >> sh) & 1) << 1);
				bgPal = ((atShiftLo >> sh) & 1) | (((atShiftHi >> sh) & 1) << 1);
			}
			int spPix = 0, spPal = 0; bool spFront = false;
			if ((mask & 0x10) != 0 && x >= sprSpanLo && x < sprSpanHi && (x >= 8 || (mask & 0x04) != 0))
			{
				for (int i = 0; i < sprCount; i++)
				{
					int dx = x - sprX[i];
					if ((uint)dx >= 8) continue;
					int bit = (sprAttr[i] & 0x40) != 0 ? dx : 7 - dx;
					int p = ((sprLo[i] >> bit) & 1) | (((sprHi[i] >> bit) & 1) << 1);
					if (p == 0) continue;
					// Sprite 0 hit: its opaque pixel over an opaque background pixel, never at x=255.
					// Both clip tests above already apply, as they do on hardware.
#if NES_TWIN
					if (i == 0 && sprZeroOnLine && bgPix != 0 && x != 255)
					{
						// the planted bug: sprite 0's leftmost column(s) never hit (0 unless the twin's self-test set it)
						if (dx < TwinPlantSprite0) { if ((PPUSTATUS & 0x40) == 0) bus.TwinFired++; }
						else { if ((PPUSTATUS & 0x40) == 0) bus.Twin?.OnPpuEvent(bus, NesTwinTap.EvSprite0Hit, scanline, x); PPUSTATUS |= 0x40; }
					}
#else
					if (i == 0 && sprZeroOnLine && bgPix != 0 && x != 255) PPUSTATUS |= 0x40;
#endif
					spPix = p; spPal = sprAttr[i] & 0x03; spFront = (sprAttr[i] & 0x20) == 0;
					break;
				}
			}
			int pal = spPix != 0 && (bgPix == 0 || spFront) ? 0x10 | (spPal << 2) | spPix : bgPix != 0 ? (bgPal << 2) | bgPix : 0;
			colour = bus.Butcher == null ? paletteRAM[pal] : PR(pal);   // speed: Butchering mode off is the common case
		}
		int fi = (scanline * ScreenWidth + x) * 4;
		// one 32-bit store of R, G, B, 255 (little-endian, as on every target: x64, ARM64, WebAssembly) instead of four byte stores
		System.Runtime.CompilerServices.Unsafe.WriteUnaligned(ref fb[fi], EmphasisPaletteRgba[emphRow + (colour & greyMask)]);
	}

	// Pipeline state for savestates: a state is taken wherever RunFrame stopped, usually mid-line,
	// and the shifters/latches/sprite units are what the rest of that line (and the next) draw from.
	private byte[] PackPipeline()
	{
		var b = new byte[8 + 4 + 2 + 32 + 2 + 48 + 3 + 2 + 1 + 32 + 2];
		int o = 0;
		void U16(ushort x) { b[o++] = (byte)x; b[o++] = (byte)(x >> 8); }
		U16(bgShiftLo); U16(bgShiftHi); U16(atShiftLo); U16(atShiftHi);
		b[o++] = bgNextNt; b[o++] = bgNextAt; b[o++] = bgNextLo; b[o++] = bgNextHi;
		b[o++] = (byte)sprCount; b[o++] = (byte)(sprZeroOnLine ? 1 : 0);
		for (int i = 0; i < 8; i++) { b[o++] = sprX[i]; b[o++] = sprLo[i]; b[o++] = sprHi[i]; b[o++] = sprAttr[i]; }
		b[o++] = (byte)nSprCount; b[o++] = (byte)(nSprZeroOnLine ? 1 : 0);
		for (int i = 0; i < 8; i++) { b[o++] = nSprX[i]; b[o++] = nSprLo[i]; b[o++] = nSprHi[i]; b[o++] = nSprAttr[i]; b[o++] = nSprTile[i]; b[o++] = nSprRow[i]; }
		b[o++] = (byte)vUpdateDelay; U16(vUpdatePending); // a $2006 copy still in flight
		U16(bgPatternAddr);
		// the PPU open-bus latch and each bit's decay, as dots from now (the dot counter itself is not in a state): a load must not decay them on the old timeline
		b[o++] = ppuOpenBus;
		for (int i = 0; i < 8; i++) { int rem = (int)Math.Clamp(ppuOpenBusDecayAt[i] - ppuDotCounter, int.MinValue, int.MaxValue); b[o++] = (byte)rem; b[o++] = (byte)(rem >> 8); b[o++] = (byte)(rem >> 16); b[o++] = (byte)(rem >> 24); }
		U16(fetchAddr); // the render pipeline's bus address (mid-render $2007 writes)
		return b;
	}

	private void UnpackPipeline(byte[]? b)
	{
		if (b == null || b.Length < 96)
		{
			// Older state: nothing to restore; the pipeline refills within one scanline.
			bgShiftLo = bgShiftHi = atShiftLo = atShiftHi = 0; sprCount = nSprCount = 0; sprZeroOnLine = nSprZeroOnLine = false; vUpdateDelay = 0;
			return;
		}
		int o = 0;
		ushort U16() { ushort x = (ushort)(b[o] | (b[o + 1] << 8)); o += 2; return x; }
		bgShiftLo = U16(); bgShiftHi = U16(); atShiftLo = U16(); atShiftHi = U16();
		bgNextNt = b[o++]; bgNextAt = b[o++]; bgNextLo = b[o++]; bgNextHi = b[o++];
		sprCount = b[o++]; sprZeroOnLine = b[o++] != 0;
		for (int i = 0; i < 8; i++) { sprX[i] = b[o++]; sprLo[i] = b[o++]; sprHi[i] = b[o++]; sprAttr[i] = b[o++]; }
		RecalcSpriteSpan();
		nSprCount = b[o++]; nSprZeroOnLine = b[o++] != 0;
		for (int i = 0; i < 8; i++) { nSprX[i] = b[o++]; nSprLo[i] = b[o++]; nSprHi[i] = b[o++]; nSprAttr[i] = b[o++]; nSprTile[i] = b[o++]; nSprRow[i] = b[o++]; }
		if (b.Length >= 99) { vUpdateDelay = b[o++]; vUpdatePending = U16(); } else vUpdateDelay = 0;
		if (b.Length >= 101) bgPatternAddr = U16();
		if (b.Length >= 134)
		{
			ppuOpenBus = b[o++];
			for (int i = 0; i < 8; i++) { int rem = b[o] | b[o + 1] << 8 | b[o + 2] << 16 | b[o + 3] << 24; o += 4; ppuOpenBusDecayAt[i] = ppuDotCounter + rem; }
		}
		fetchAddr = b.Length >= 136 ? U16() : (ushort)0;
	}




	private (byte r, byte g, byte b) GetSpriteColor(int colorIndex, int paletteIndex)
	{
		int paletteBase = 0x11 + (paletteIndex << 2);
		byte idx = paletteRAM[paletteBase + (colorIndex - 1)];
		int p = emphBase + (idx & greyMask) * 3;
		return (EmphasisPaletteBytes[p], EmphasisPaletteBytes[p+1], EmphasisPaletteBytes[p+2]);
	}

	private (byte r, byte g, byte b) GetColorFromPalette(int colorIndex, int paletteIndex)
	{
		byte idx;
		if (colorIndex == 0)
		{
			idx = paletteRAM[0];
		}
		else
		{
			int paletteBase = 1 + (paletteIndex << 2);
			idx = paletteRAM[(paletteBase + colorIndex - 1) & 0x1F];
		}
		int p = emphBase + (idx & greyMask) * 3;
		return (EmphasisPaletteBytes[p], EmphasisPaletteBytes[p+1], EmphasisPaletteBytes[p+2]);
	}

	// Add some animated elements to make the test pattern more interesting
	private void AddAnimatedTestElements()
	{
		EnsureFrameBuffer();
		int frame = scanline + scanlineCycle / 100;
		
		// Add moving "sprites" for testing
		for (int i = 0; i < 4; i++)
		{
			int spriteX = (32 + i * 64 + frame * (i + 1)) % (ScreenWidth - 16);
			int spriteY = 200 + (int)(Math.Sin(frame * 0.1 + i) * 20);
			
			DrawTestSprite(spriteX, spriteY, i);
		}
		
		// Add a moving scan line effect
		int scanLineY = (frame * 2) % ScreenHeight;
		for (int x = 0; x < ScreenWidth; x++)
		{
			int index = (scanLineY * ScreenWidth + x) * 4;
			if (index + 3 < frameBuffer!.Length)
			{
				frameBuffer![index + 0] = 255; // Bright white scan line
				frameBuffer![index + 1] = 255;
				frameBuffer![index + 2] = 255;
			}
		}
	}

	// Draw a simple test sprite
	private void DrawTestSprite(int x, int y, int spriteType)
	{
		EnsureFrameBuffer();
		int[] indices = {0x0F,0x16,0x2A,0x12};
		int idx = indices[spriteType % 4] & 0x3F;
		int p = idx * 3;
		(byte r, byte g, byte b) color = (PaletteBytes[p], PaletteBytes[p+1], PaletteBytes[p+2]);
		
		// Draw an 8x8 sprite with a simple pattern
		for (int dy = 0; dy < 8; dy++)
		{
			for (int dx = 0; dx < 8; dx++)
			{
				int px = x + dx;
				int py = y + dy;
				
				if (px >= 0 && px < ScreenWidth && py >= 0 && py < ScreenHeight)
				{
					// Simple cross pattern
					bool shouldDraw = (dx == 4) || (dy == 4) || 
					                 (dx == dy) || (dx == 7 - dy);
					
					if (shouldDraw)
					{
						int index = (py * ScreenWidth + px) * 4;
						if (index + 3 < frameBuffer!.Length)
						{
							frameBuffer![index + 0] = color.r;
							frameBuffer![index + 1] = color.g;
							frameBuffer![index + 2] = color.b;
							frameBuffer![index + 3] = 255;
						}
					}
				}
			}
		}
	}

	private bool suppressVblank;   // the $2002 race (see ReadPPURegister); one-shot, consumed at 241 dot 1

	public byte ReadPPURegister(ushort address)
	{
		byte result = 0x00;

		switch (address & 0x0007)
		{
			case 0x0002: // PPU Status
				{
					// Only bits 7-5 (VBlank/Sprite0Hit/Overflow) are actually driven by the
					// status register; bits 4-0 are whatever the PPU's own I/O bus (distinct
					// from the CPU's open bus) is still holding from the last $2000-$2007 access.
					byte status = PPUSTATUS;
					result = (byte)((status & 0xE0) | (ReadPpuOpenBus() & 0x1F));
					RefreshPpuOpenBus(status, 0xE0); // the read itself redrives bits 7-5 onto the latch
					// A read clears VBlank only. Sprite-0 hit and overflow hold until the pre-render
					// line: Zelda II polls sprite 0 twice in the frame after its pause menu closes,
					// and clearing bit 6 here left the second poll spinning forever.
					PPUSTATUS &= 0x7F;
					// The $2002 race: a read one dot before VBlank is raised (scanline 241, dot 0 done, dot 1 next) returns
					// it clear AND stops it being set this frame, so neither the flag nor the NMI happens. Vice: Project
					// Doom's boot loop (LDA $2002 / BPL) lands its read there on frame 3 and Mesen waits a whole frame more.
					if (scanline == 241 && scanlineCycle == 1) suppressVblank = true;
					// A read on the dot VBlank rises or the next one returns it set (and clears it) but cancels that frame's
					// NMI (Mesen 2.1.1 measured on Vice's boot: flag seen, no NMI taken).
					else if (scanline == 241 && (scanlineCycle == 2 || scanlineCycle == 3) && bus.cpu is CPU_FIX fixCpu) fixCpu.CancelNmi();
					w = false; // the ONE shared $2005/$2006 write toggle - both halves, not just $2006
					return result;
				}
			case 0x0004: // OAM Data
				result = oam[OAMADDR];
				RefreshPpuOpenBus(result);
				return result;
			case 0x0007: // PPU Data
				// Addressed by the live v, not by a private shadow: hardware has one address
				// register and $2007 uses it. (Which is also why a $2007 access while rendering is
				// on lands wherever the fetch pipeline has driven v to - see Step().)
				if ((v & 0x3FFF) >= 0x3F00)
				{
					// Palette reads are immediate, but the internal read buffer still gets
					// refilled with the underlying nametable byte "under" the palette mirror -
					// a real hardware quirk (a bare Read(v) here would refill the buffer
					// with the palette byte itself, corrupting the next non-palette $2007 read).
					byte pal = Read(v);
					// Greyscale (PPUMASK bit 0) masks the value on the way OUT of palette RAM -
					// it never affects what gets written. Palette RAM itself only drives 6 bits;
					// the top 2 come from the PPU I/O bus, same as $2002's low bits above.
					if ((PPUMASK & 0x01) != 0) pal &= 0x30;
					result = (byte)((ReadPpuOpenBus() & 0xC0) | (pal & 0x3F));
					ppuDataBuffer = Read((ushort)(v - 0x1000));
				}
				else
				{
					result = ppuDataBuffer;
					ppuDataBuffer = Read(v);
				}
				RefreshPpuOpenBus(result);
				// v is 15 bits on hardware; the increment wraps within it. While the PPU is fetching, a read
				// collides with the render pipeline exactly as a write does (the data is not corrupted,
				// only the address bookkeeping) - see CollideDataAccessWithRender.
				if (dataPortCollision && vPipelineOn) CollideDataAccessWithRender();
				else v = (ushort)((v + ((PPUCTRL & 0x04) != 0 ? 32 : 1)) & 0x7FFF);
				PPUADDR = v;
				return result;
			default:
				// Write-only registers ($2000/$2001/$2003/$2005/$2006): the PPU drives nothing
				// here - this returns whatever the PPU's own I/O bus last latched.
				return ReadPpuOpenBus();
		}
	}

	public void WritePPURegister(ushort address, byte value)
	{
		// Any CPU write to $2000-$2007 drives the byte onto the PPU's own I/O bus, including a
		// write to the read-only $2002 (the write has no effect on PPUSTATUS itself, but it
		// still drives the latch - see RefreshPpuOpenBus).
		RefreshPpuOpenBus(value);
		switch (address & 0x0007)
		{
			case 0x0000: // PPU Control
				{
					bool oldNmiEnable = (PPUCTRL & 0x80) != 0;
					PPUCTRL = value;
					t = (ushort)((t & 0xF3FF) | ((value & 0x03) << 10));
					bool newNmiEnable = (PPUCTRL & 0x80) != 0;
					// Hardware: the /NMI line is the combinational AND of PPUSTATUS.VBlank and
					// PPUCTRL.NMI-enable. Enabling NMI while the VBlank flag is already latched
					// (from a previous, unread VBlank) fires an NMI right here, not just at the
					// next scanline-241 boundary. This is the blargg nmi_control quirk (AccuracyCoin
					// "NMI Control" tests 3/5/6/7).
					if (!oldNmiEnable && newNmiEnable && (PPUSTATUS & 0x80) != 0)
					{
						LastInterruptDot = ppuDotCounter;
						bus.cpu.RequestNMI();
#if NES_TWIN
						bus.Twin?.OnPpuEvent(bus, NesTwinTap.EvNmiEdge, LastInterruptDot, 1);
#endif
					}
				}
				break;
			case 0x0001: // PPU Mask
				// Rendering switched off in the middle of a visible line's sprite evaluation (dots 65-256) leaves OAMADDR
				// where the evaluator had it, and the 257-320 reset to 0 then never comes (Mesen 2.1.1). A vblank DMA lands
				// on that address, plus one (the disable glitch bumps it): T&C Surf Design blanks at line 24 and its next OAM DMA
				// starts at 4n+1 (every sprite off by a byte).
				if ((PPUMASK & 0x18) != 0 && (value & 0x18) == 0 && scanline < 240 && scanlineCycle >= 66 && scanlineCycle <= 256)
					OAMADDR = (byte)(OamAddrMidEvaluation(scanlineCycle) + 1);   // + the 2C02's increment on the disabling write (Mesen)
				PPUMASK = value;
				// Greyscale / emphasis take effect from the very next pixel drawn, so resolve the
				// output-stage lookup here as well as per scanline - a mid-frame $2001 write is
				// exactly how the whole-screen flash effects this implements are done.
				RefreshColorMask();
				break;
			case 0x0002: // PPU Status
				// $2002 is read-only. A write drives the PPU I/O bus (above) and does nothing else:
				// it must NOT clear VBlank, and it must NOT touch the write toggle either - only a
				// READ of $2002 clears w (see the corresponding case in ReadPPURegister). This used
				// to clear the $2005 half of the old split latch, which no hardware behaviour
				// justifies and which would now clear the $2006 half with it.
				break;
			case 0x0003: // OAM Address
				OAMADDR = value;
				break;
			case 0x0004: // OAM Data
				OAMDATA = value;
				if ((scanline < 240 || scanline == 261) && (PPUMASK & 0x18) != 0)
				{
					// A write while rendering (visible or pre-render line) does not reach OAM: it only bumps the high
					// 6 bits of OAMADDR (Mesen 2.1.1). Spot's sprite DMA runs from line 258 into line 1, so the bytes
					// it puts after the pre-render line starts are lost there - writing them gave OAM 10 diffs.
					OAMADDR = (byte)(OAMADDR + 4);
					if (scanlineCycle >= 257 && scanlineCycle <= 320) OAMADDR = 0;   // the sprite fetch dots hold it at 0
					break;
				}
				oam[OAMADDR] = bus.Butcher is { SpritesActive: true } sb ? sb.FilterOamWrite(OAMADDR, OAMDATA) : OAMDATA;
				if ((OAMADDR & 3) == 2) oam[OAMADDR] &= 0xE3;   // attribute bits 2-4 do not exist in OAM: they read back 0 (Mesen too)
				OAMADDR++;
				break;
			case 0x0005: // PPU Scroll
				if (!w)
				{
					PPUSCROLLX = value;
					fineX = (byte)(value & 0x07);
					t = (ushort)((t & 0xFFE0) | (value >> 3));
				}
				else
				{
					PPUSCROLLY = value;
					t = (ushort)((t & 0x8FFF) | ((value & 0x07) << 12));
					t = (ushort)((t & 0xFC1F) | ((value & 0xF8) << 2));
				}
				w = !w; // the shared toggle, not a $2005-private one
				break;
			case 0x0006: // PPU Address
				if (!w)
				{
					// Hardware latches only the low SIX bits of the high byte into t and clears
					// bit 14: t is 15 bits wide and $2006 cannot set the top one.
					t = (ushort)((t & 0x00FF) | ((value & 0x3F) << 8));
				}
				else
				{
					t = (ushort)((t & 0xFF00) | value);
					// The second write copies t into the live address register - a few dots later.
					vUpdatePending = t; vUpdateDelay = VramAddrUpdateDelay;
					// A batch CPU (CPU_BAT_*) runs a whole line between PPU catch-ups, so no dots pass between its accesses: the copy lands at once,
					// as in the batching emulators it models (their PPUs applied every register write on the spot). Every other CPU runs PPU_FIX precise.
					if (bus.cpu is IBatchedCpu) { v = t; vUpdateDelay = 0; }
					PPUADDR = t;
				}
				w = !w; // same shared toggle as $2005
				break;
			case 0x0007: // PPU Data
				PPUDATA = value;
				if (dataPortCollision && vPipelineOn)
				{
					// Rendering owns the VRAM address bus: the write lands on the address the fetch pipeline last put
					// on it (not v), and the byte is that address's own low byte, not the CPU's data - as Mesen 2.1.1
					// (_ppuBusAddress). Commando's boot writes its title through $2007 with rendering on (lines 25-46):
					// writing at v put them in other nametable / CHR-RAM / palette cells than Mesen.
										// a write on dot 1 still sees dot 0's bus: Mesen's first-cycle pattern address of the tile fetched at 337/339 (measured against Mesen on Commando; on other dots the new fetch address is seen)
					ushort ba = scanlineCycle == 1 && scanline < 240 ? BgPatternAddress() : fetchAddr;
					Write(ba, (byte)(ba & 0xFF));
					CollideDataAccessWithRender();
				}
				else
				{
					Write(v, PPUDATA);
					v = (ushort)((v + ((PPUCTRL & 0x04) != 0 ? 32 : 1)) & 0x7FFF);
				}
				PPUADDR = v;
				break;
		}
	}

	// Butchering mode's console pins (corruption/Butcher.cs): the PPU's own address / data bus, before the mapper. Off = one null test.
	public byte Read(ushort address)
	{
		address = (ushort)(address & 0x3FFF);
		var bb = bus.Butcher;
		if (bb == null || !bb.ConsoleBent || address >= 0x3F00) return ReadUnbent(address);
		int a = bb.ConsoleReadAddr(address, out bool bendData);
		if (a < 0) return ReadUnbent(address);
		byte v = ReadUnbent((ushort)a);
		return bendData ? bb.ConsoleData(v) : v;
	}

	private byte ReadUnbent(ushort address)
	{

		if (address < 0x2000)
		{
			return bus.cartridge.PPURead(address);
		}
		else if (address >= 0x2000 && address <= 0x3EFF)
		{
			// Allow mapper to override nametable reads (MMC5 $5105 ExRAM/Fill)
			if (ntPlainMapper) return vram[MirrorVRAMAddress(address)];
			if (bus?.cartridge?.mapper is IMapper mNt && mNt.TryPpuNametableRead(address, out byte v)) return v;
			// If mapper provides per-quadrant NT mode 0/1, resolve CIRAM A/B directly
			if (bus?.cartridge?.mapper is IMapper mMode)
			{
				int mode = mMode.GetMmc5NtModeForAddress(address);
				if (mode == 0 || mode == 1)
				{
					int inner = address & 0x03FF;
					ushort ciramBase = (ushort)(mode == 0 ? 0x0000 : 0x0400);
					return vram[ciramBase + inner];
				}
			}
			ushort mirrored = MirrorVRAMAddress(address);
			return vram[mirrored];
		}
		else if (address >= 0x3F00 && address <= 0x3FFF)
		{
			ushort mirrored = (ushort)(address & 0x1F);
			if (mirrored >= 0x10 && (mirrored % 4) == 0) mirrored -= 0x10;
			return paletteRAM[mirrored];
		}

		return 0;
	}

	public void Write(ushort address, byte value)
	{
		address = (ushort)(address & 0x3FFF);
		var bb = bus.Butcher;
		if (bb?.Console is { BendWrites: true } f && address < 0x3F00)
		{
			int a = bb.ConsoleReadAddr(address, out bool bendData);
			if (a >= 0) { WriteUnbent((ushort)a, bendData ? f.Data(value) : value); return; }
		}
		WriteUnbent(address, value);
	}

	private void WriteUnbent(ushort address, byte value)
	{

		if (address < 0x2000)
		{
			bus.cartridge.PPUWrite(address, value);
		}
		else if (address >= 0x2000 && address <= 0x3EFF)
		{
			// Allow mapper to override nametable writes (ExRAM/Fill)
			if (bus?.cartridge?.mapper is IMapper mNt && mNt.TryPpuNametableWrite(address, value)) return;
			// If mapper provides per-quadrant NT mode 0/1, resolve CIRAM A/B directly
			if (bus?.cartridge?.mapper is IMapper mMode)
			{
				int mode = mMode.GetMmc5NtModeForAddress(address);
				if (mode == 0 || mode == 1)
				{
					int inner = address & 0x03FF;
					ushort ciramBase = (ushort)(mode == 0 ? 0x0000 : 0x0400);
					vram[ciramBase + inner] = value; return;
				}
			}
			ushort mirrored = MirrorVRAMAddress(address);
			vram[mirrored] = value;
		}
		else if (address >= 0x3F00 && address <= 0x3FFF)
		{
			ushort mirrored = (ushort)(address & 0x1F);
			if (mirrored >= 0x10 && (mirrored % 4) == 0) mirrored -= 0x10;
			// Palette RAM cells are physically only 6 bits wide; the top 2 bits never get
			// written and read back as whatever the PPU I/O bus holds (see ReadPPURegister's
			// $2007 case). All render-time lookups already mask with & 0x3F, so this doesn't
			// change what's drawn - it only changes what a $2007 read reports.
			paletteRAM[mirrored] = (byte)(value & 0x3F);
		}
	}

	// Butchering mode's CIRAM A10 pin (the cartridge's mirroring line): stuck low / high / inverted, after the mirroring.
	private ushort MirrorVRAMAddress(ushort address)
	{
		ushort m = MirrorVRAMAddressUnbent(address);
		return bus.Butcher is { CiramFault: > 0 } bc ? bc.CiramA10(m) : m;
	}

	private ushort MirrorVRAMAddressUnbent(ushort address)
	{
		ushort offset = (ushort)(address & 0x0FFF);

		if (fourScreen) return offset;   // four-screen: every nametable is its own 1 KiB (vram is 4 KiB)

		int ntIndex = offset / 0x400;
		int innerOffset = offset % 0x400;

		switch (bus.cartridge.mirroringMode)
		{
			case Mirroring.Vertical:
				return (ushort)((ntIndex % 2) * 0x400 + innerOffset);
			case Mirroring.Horizontal:
				return (ushort)(((ntIndex / 2) * 0x400) + innerOffset);
			case Mirroring.SingleScreenA:
				return (ushort)(innerOffset);
			case Mirroring.SingleScreenB:
				return (ushort)(0x400 + innerOffset);
			default:
				return offset;
		}
	}

	/// <summary>One byte of a cycle-timed OAM DMA (the precise CPU_FIX path): a $2004 write on its put cycle.</summary>
	public void WriteOamDmaByte(byte value) => WritePPURegister(0x2004, value);

	/// <summary>PPUDEBT: true while every dot up to (not including) absolute dot <paramref name="pos"/> is in the vertical blank (lines 241-260, after 241's dot 1): the
	/// PPU does nothing there that a $2004 write could see, so the OAM DMA need not catch it up.</summary>
	internal bool QuietUntil(long pos) => scanline >= 241 && scanline <= 260 && (scanline != 241 || scanlineCycle > 1) && pos <= ppuDotCounter + (260 - scanline) * 341 + (341 - scanlineCycle);
	/// <summary>PPUDEBT: <see cref="WriteOamDmaByte"/> on a PPU that is behind but <see cref="QuietUntil"/> <paramref name="pos"/>: the $2004 write as WritePPURegister does it outside
	/// rendering, with the open-bus decay counted from the true dot. No Butchering mode (the debt is off under it).</summary>
	internal void WriteOamDmaByteQuiet(byte value, long pos)
	{
		ppuOpenBus = value;
		long deadline = pos + PpuOpenBusDecayDots; var d = ppuOpenBusDecayAt;
		for (int b = 0; b < d.Length; b++) d[b] = deadline;
		OAMDATA = value;
		oam[OAMADDR] = (OAMADDR & 3) == 2 ? (byte)(value & 0xE3) : value;
		OAMADDR++;
	}

	public void WriteOAMDMA(byte page)
	{
		bus.FastOamDma(page, oam, ref OAMADDR);
		for (int i = 2; i < 256; i += 4) oam[i] &= 0xE3;   // the unimplemented attribute bits, as for $2004 writes
	}

	// A $2007 access while the PPU is fetching (rendering on, on a visible or pre-render line).
	//
	// The CPU and the fetch pipeline are then both driving the VRAM address bus. Hardware resolves
	// it by bumping v with a coarse-X increment AND a Y increment together, instead of PPUCTRL
	// bit 2's +1/+32 - and on a write, what reaches memory is the address's low byte rather than the
	// CPU's data. Measured against Mesen 2.1.1 on VRUN, whose screen-clear lands 32 writes on
	// scanlines 3-4 when the ending is entered from live gameplay: Mesen's v walks
	// 3000,4001,5002,6003,7004,0025,1027,... (fine Y and coarse X both advancing per write, the fine-Y
	// carry rolling into coarse Y), and the attribute bytes at 23C0-23C8 end up C0..C8, their own
	// address low bytes. Modelling it as the rendering-off path wrote the data byte into 20
	// consecutive nametable cells instead.
	//
	// Gated, deliberately, on Bus.PpuCaughtUpPerInstruction. Whether an access collides depends on
	// the exact dot it lands on, and a scheduler that batches ~24 CPU cycles between PPU catch-ups is
	// up to 72 dots off - an earlier unconditional version of this changed SMB3's golden on exactly
	// that basis. NES.RunFrame now flushes PPU_FIX after every instruction, so on its normal paths
	// the flag is set; it stays off on the experimental event scheduler, which still batches. Zelda
	// II's title needs this: its split reads $2007 twice mid-line, and without the Y increments the
	// lower section sits 2 rows low.
	private void CollideDataAccessWithRender()
	{
		IncrementX(ref v);
		IncrementY();
	}

	private void IncrementY()
	{
		if ((v & 0x7000) != 0x7000)
		{
			v += 0x1000;
		}
		else
		{
			v &= 0x8FFF;
			int y = (v & 0x03E0) >> 5;
			if (y == 29)
			{
				y = 0;
				v ^= 0x0800;
			}
			else if (y == 31)
			{
				y = 0;
			}
			else
			{
				y += 1;
			}
			v = (ushort)((v & 0xFC1F) | (y << 5));
		}
	}

	private void IncrementX(ref ushort addr)
	{
		if ((addr & 0x001F) == 31)
		{
			addr &= 0xFFE0;
			addr ^= 0x0400;
		}
		else
		{
			addr++;
		}
	}

	// hori(v) := hori(t) - coarse X (bits 0-4) and the nametable-X select (bit 10).
	private void CopyXFromTToV()
	{
		v = (ushort)((v & 0xFBE0) | (t & 0x041F));
	}

	// vert(v) := vert(t) - fine Y (bits 12-14), coarse Y (bits 5-9) and the nametable-Y select
	// (bit 11). The complement of CopyXFromTToV; hardware performs it on every dot of 280-304 of
	// the pre-render scanline. The old code approximated the whole thing with `v = t`, which also
	// overwrote the horizontal half a scanline's worth of prefetching had already advanced.
	private void CopyYFromTToV()
	{
		v = (ushort)((v & 0x041F) | (t & 0x7BE0));
	}

	// Removed eager test pattern generation; rendering occurs only when needed

	// Initialize palette RAM with reasonable defaults
	private void InitializeDefaultPalette()
	{
		// Background palette 0 (typically used for most graphics)
		paletteRAM[0x00] = 0x0F; // Universal background color (black)
		paletteRAM[0x01] = 0x00; // Dark color
		paletteRAM[0x02] = 0x10; // Medium color
		paletteRAM[0x03] = 0x30; // Light color
		
		// Background palette 1
		paletteRAM[0x04] = 0x0F;
		paletteRAM[0x05] = 0x06; // Brown
		paletteRAM[0x06] = 0x16; // Red
		paletteRAM[0x07] = 0x26; // Pink
		
		// Background palette 2
		paletteRAM[0x08] = 0x0F;
		paletteRAM[0x09] = 0x0A; // Green
		paletteRAM[0x0A] = 0x1A; // Light green
		paletteRAM[0x0B] = 0x2A; // Lighter green
		
		// Background palette 3
		paletteRAM[0x0C] = 0x0F;
		paletteRAM[0x0D] = 0x02; // Blue
		paletteRAM[0x0E] = 0x12; // Light blue
		paletteRAM[0x0F] = 0x22; // Lighter blue
		
		// Sprite palette 0
		paletteRAM[0x10] = 0x0F; // Transparent (not used)
		paletteRAM[0x11] = 0x14; // Purple
		paletteRAM[0x12] = 0x24; // Light purple
		paletteRAM[0x13] = 0x34; // Very light purple
		
		// Sprite palette 1
		paletteRAM[0x14] = 0x0F;
		paletteRAM[0x15] = 0x07; // Orange
		paletteRAM[0x16] = 0x17; // Light orange
		paletteRAM[0x17] = 0x27; // Yellow
		
		// Sprite palette 2
		paletteRAM[0x18] = 0x0F;
		paletteRAM[0x19] = 0x13; // Purple
		paletteRAM[0x1A] = 0x23; // Light purple
		paletteRAM[0x1B] = 0x33; // Very light purple
		
		// Sprite palette 3
		paletteRAM[0x1C] = 0x0F;
		paletteRAM[0x1D] = 0x15; // Magenta
		paletteRAM[0x1E] = 0x25; // Light magenta
		paletteRAM[0x1F] = 0x35; // Very light magenta
	}

	//NES 64 Color Palette
	static readonly byte[] PaletteBytes = new byte[] {
		84,84,84, 0,30,116, 8,16,144, 48,0,136,
		68,0,100, 92,0,48, 84,4,0, 60,24,0,
		32,42,0, 8,58,0, 0,64,0, 0,60,0,
		0,50,60, 0,0,0, 0,0,0, 0,0,0,
		152,150,152, 8,76,196, 48,50,236, 92,30,228,
		136,20,176, 160,20,100, 152,34,32, 120,60,0,
		84,90,0, 40,114,0, 8,124,0, 0,118,40,
		0,102,120, 0,0,0, 0,0,0, 0,0,0,
		236,238,236, 76,154,236, 120,124,236, 176,98,236,
		228,84,236, 236,88,180, 236,106,100, 212,136,32,
		160,170,0, 116,196,0, 76,208,32, 56,204,108,
		56,180,204, 60,60,60, 0,0,0, 0,0,0,
		236,238,236, 168,204,236, 188,188,236, 212,178,236,
		236,174,236, 236,174,212, 236,180,176, 228,196,144,
		204,210,120, 180,222,120, 168,226,144, 152,226,180,
		160,214,228, 160,162,160, 0,0,0, 0,0,0
	};

	// === PPUMASK colour emphasis (bits 5/6/7) ===
	//
	// The 64-colour table above, expanded to the 8 emphasis combinations the PPU's video output can
	// be in. Layout: 8 blocks of 64 rgb triples, block = ((PPUMASK >> 5) & 7), so the byte offset of
	// a colour is block*192 + index*3 - which is exactly the emphBase/greyMask pair the renderers
	// carry. Built once at type-init, so the hot loops pay one add over the old flat lookup and no
	// branch at all; the alternative, testing three mask bits and multiplying per pixel, would put
	// float work in the innermost loop of every scanline for an effect that is off almost always.
	//
	// The rule: a SET emphasis bit attenuates the OTHER two channels (bit 5 "red" darkens green and
	// blue, bit 6 "green" darkens red and blue, bit 7 "blue" darkens red and green), each affected
	// channel once, to ~74.6% - the NTSC figure from the nesdev wiki. Setting all three therefore
	// attenuates every channel and simply darkens the whole picture, which is what the game under
	// test relies on: it writes PPUMASK=$ff for its damage flash, i.e. greyscale AND all three
	// emphasis bits, and expects a desaturated, dimmed screen.
	//
	// Note this deliberately leaves PaletteBytes itself untouched and 192 bytes long: the trace
	// tooling reflects on it to invert rendered RGB back to NES palette indices.
	private static readonly byte[] EmphasisPaletteBytes = BuildEmphasisPalette();
	/// <summary><see cref="EmphasisPaletteBytes"/> as R | G &lt;&lt; 8 | B &lt;&lt; 16 | 255 &lt;&lt; 24 words (8 x 64), for <see cref="OutputPixel"/>'s single store.</summary>
	private static readonly uint[] EmphasisPaletteRgba = BuildEmphasisRgba();
	private static uint[] BuildEmphasisRgba()
	{
		var t = new uint[8 * 64];
		for (int i = 0; i < t.Length; i++) t[i] = EmphasisPaletteBytes[i * 3] | (uint)EmphasisPaletteBytes[i * 3 + 1] << 8 | (uint)EmphasisPaletteBytes[i * 3 + 2] << 16 | 0xFF000000u;
		if (!BitConverter.IsLittleEndian) for (int i = 0; i < t.Length; i++) t[i] = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(t[i]);
		return t;
	}

	private static byte[] BuildEmphasisPalette()
	{
		var table = new byte[8 * 64 * 3];
		for (int e = 0; e < 8; e++)
		{
			bool emphR = (e & 1) != 0, emphG = (e & 2) != 0, emphB = (e & 4) != 0;
			bool attenR = emphG || emphB, attenG = emphR || emphB, attenB = emphR || emphG;
			for (int i = 0; i < 64; i++)
			{
				int s = i * 3, d = e * 192 + i * 3;
				table[d + 0] = Attenuate(PaletteBytes[s + 0], attenR);
				table[d + 1] = Attenuate(PaletteBytes[s + 1], attenG);
				table[d + 2] = Attenuate(PaletteBytes[s + 2], attenB);
			}
		}
		return table;
	}

	// x0.746, rounded to nearest, in integer arithmetic so the table is bit-reproducible.
	private static byte Attenuate(byte c, bool on) => on ? (byte)((c * 746 + 500) / 1000) : c;

	public object GetState() {
		// Do NOT serialize the large framebuffer; it can be regenerated. This keeps saves small and fast.
		return new PpuSharedState {
			vram=(byte[])vram.Clone(),
			palette=(byte[])paletteRAM.Clone(),
			oam=(byte[])oam.Clone(),
			// frame omitted intentionally
			PPUCTRL=PPUCTRL,PPUMASK=PPUMASK,PPUSTATUS=PPUSTATUS,OAMADDR=OAMADDR,
			PPUSCROLLX=PPUSCROLLX,PPUSCROLLY=PPUSCROLLY,PPUDATA=PPUDATA,PPUADDR=PPUADDR,
			// PpuSharedState is shared with the frozen cores and still carries two latch fields.
			// This core has one; write it into both so a reader sees a state hardware can be in
			// (the trace tooling reports them as bit0/bit1 of a single 'w' column and expects 0 or 3).
			fineX=fineX,scrollLatch=w,addrLatch=w,v=v,t=t,
			scanline=scanline,scanlineCycle=scanlineCycle, ppuDataBuffer=ppuDataBuffer,
			staticFrameCounter=staticFrameCounter, oddFrame=oddFrame,
			fixPipeline=PackPipeline()
		};
	}
	public void SetState(object state) {
		ClearBands();   // Butchering bands' per-line overrides are not state: the loaded machine starts without the old timeline's (fuzz undo-mismatch)
		if (state is PpuSharedState s) {
			vram = (byte[])s.vram.Clone(); paletteRAM=(byte[])s.palette.Clone(); oam=(byte[])s.oam.Clone();
			// Legacy compatibility: if a frame is present and matches expected length, copy it; otherwise leave empty
			if (s.frame != null && s.frame.Length == ScreenWidth * ScreenHeight * 4) { EnsureFrameBuffer(); frameBuffer = (byte[])s.frame.Clone(); }
			// Either stored latch being set means the shared toggle was set - covers a state saved
			// by this core (which writes both) and one carried across from a core that keeps them apart.
			PPUCTRL=s.PPUCTRL;PPUMASK=s.PPUMASK;PPUSTATUS=s.PPUSTATUS;OAMADDR=s.OAMADDR;PPUSCROLLX=s.PPUSCROLLX;PPUSCROLLY=s.PPUSCROLLY;PPUDATA=s.PPUDATA;PPUADDR=s.PPUADDR;fineX=s.fineX;w=s.scrollLatch||s.addrLatch;v=s.v; t=s.t; scanline=s.scanline; scanlineCycle=s.scanlineCycle; ppuDataBuffer=s.ppuDataBuffer; staticFrameCounter=s.staticFrameCounter; oddFrame=s.oddFrame; RefreshColorMask(); DeriveMmc3ClockedLine();
			UnpackPipeline(s.fixPipeline);

			RefreshLineFlagsAfterLoad(); return; }
		if (state is System.Text.Json.JsonElement je) {
			if (je.TryGetProperty("vram", out var pVram)) { if (pVram.ValueKind==System.Text.Json.JsonValueKind.Array) { int i=0; foreach(var el in pVram.EnumerateArray()){ if(i>=vram.Length) break; vram[i++]=(byte)el.GetInt32(); } } else if (pVram.ValueKind==System.Text.Json.JsonValueKind.String) { try { var b=pVram.GetBytesFromBase64(); Array.Copy(b,vram,Math.Min(b.Length, vram.Length)); } catch {} } }
			if (je.TryGetProperty("palette", out var pPal)) { if (pPal.ValueKind==System.Text.Json.JsonValueKind.Array) { int i=0; foreach(var el in pPal.EnumerateArray()){ if(i>=paletteRAM.Length) break; paletteRAM[i++]=(byte)el.GetInt32(); } } else if (pPal.ValueKind==System.Text.Json.JsonValueKind.String) { try { var b=pPal.GetBytesFromBase64(); Array.Copy(b,paletteRAM,Math.Min(b.Length, paletteRAM.Length)); } catch {} } }
			if (je.TryGetProperty("oam", out var pOam)) { if (pOam.ValueKind==System.Text.Json.JsonValueKind.Array) { int i=0; foreach(var el in pOam.EnumerateArray()){ if(i>=oam.Length) break; oam[i++]=(byte)el.GetInt32(); } } else if (pOam.ValueKind==System.Text.Json.JsonValueKind.String) { try { var b=pOam.GetBytesFromBase64(); Array.Copy(b,oam,Math.Min(b.Length, oam.Length)); } catch {} } }
			if (je.TryGetProperty("frame", out var pFrame) && pFrame.ValueKind==System.Text.Json.JsonValueKind.Array) { EnsureFrameBuffer(); int i=0; foreach(var el in pFrame.EnumerateArray()){ if(i>=frameBuffer!.Length) break; frameBuffer![i++]=(byte)el.GetInt32(); } }
			byte GetB(string name){return je.TryGetProperty(name,out var p)?(byte)p.GetInt32():(byte)0;} ushort GetU16(string name){return je.TryGetProperty(name,out var p)?(ushort)p.GetInt32():(ushort)0;}
			PPUCTRL=GetB("PPUCTRL");PPUMASK=GetB("PPUMASK");PPUSTATUS=GetB("PPUSTATUS");OAMADDR=GetB("OAMADDR");PPUSCROLLX=GetB("PPUSCROLLX");PPUSCROLLY=GetB("PPUSCROLLY");PPUDATA=GetB("PPUDATA");PPUADDR=GetU16("PPUADDR");fineX=GetB("fineX");w=(je.TryGetProperty("scrollLatch", out var psl)&&psl.GetBoolean())||(je.TryGetProperty("addrLatch", out var pal)&&pal.GetBoolean());v=GetU16("v");t=GetU16("t");if(je.TryGetProperty("scanline",out var psl2)) scanline=psl2.GetInt32(); if(je.TryGetProperty("scanlineCycle",out var psc)) scanlineCycle=psc.GetInt32(); if(je.TryGetProperty("ppuDataBuffer", out var pdb)) ppuDataBuffer=(byte)pdb.GetInt32(); if(je.TryGetProperty("oddFrame", out var pof)) oddFrame=pof.GetBoolean(); DeriveMmc3ClockedLine();
			RefreshColorMask();
			byte[]? pipe = null; if (je.TryGetProperty("fixPipeline", out var pfp)) { if (pfp.ValueKind==System.Text.Json.JsonValueKind.String) { try { pipe = pfp.GetBytesFromBase64(); } catch {} } else if (pfp.ValueKind==System.Text.Json.JsonValueKind.Array) { pipe = new byte[pfp.GetArrayLength()]; int k=0; foreach (var el in pfp.EnumerateArray()) pipe[k++] = (byte)el.GetInt32(); } }
			UnpackPipeline(pipe);
			RefreshLineFlagsAfterLoad();
		}
	}

	// === IPpuProbe: side-effect-free observation of this core's own counters and address space ===
	//
	// These exist so external tooling (the VRUN corruption detector's late-PPU-write check, the
	// Nametable memory domain, a hex editor) can see WHERE IN THE FRAME something happened and WHAT
	// the nametables hold, without going through ReadPPURegister - which would clear $2002's vblank
	// flag, reset the address latch and shift the $2007 read buffer, i.e. change the very run being
	// measured. Nothing below mutates a single field of this core except ProbePpuBusWrite, which is
	// an explicit tooling write.
	//
	// TIMING CAVEAT, stated here rather than left for a caller to discover: NES.RunFrame executes
	// CPU instructions and only then catches the PPU up (FlushBatch), so at the instant of a CPU
	// write these counters are BEHIND the true dot by however many CPU cycles have accumulated
	// since the last flush - at most the batch threshold plus one instruction's cycles, times 3
	// dots per CPU cycle. With SpeedConfig.NtscAccurateFrameRate on (the --trace and --corrupt
	// default) that threshold is 1, so the lag is bounded by a single instruction, ~18 dots - about
	// 5% of one 341-dot scanline. Small against the 6820-dot vblank window a scanline check cares
	// about, but not zero: a write landing within ~18 dots of a scanline boundary can be attributed
	// to the previous line.
	public int ProbeScanline => scanline;
	public int ProbeDot => scanlineCycle;
	public ushort ProbeV => v;
	public byte ProbeFineX => fineX;
	public byte ProbeMask => PPUMASK;
	public byte ProbePpuBusRead(ushort address) => Read(address);
	public void ProbePpuBusWrite(ushort address, byte value) => Write(address, value);
	public byte ProbeOam(int index) => oam[index & 0xFF];
	public byte ProbeCtrl => PPUCTRL;
	public ushort ProbeT => t;
}
}
