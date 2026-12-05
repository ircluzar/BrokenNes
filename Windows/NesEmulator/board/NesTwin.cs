#if NES_TWIN
using System;
using System.Collections.Generic;

namespace NesEmulator
{
/// <summary>
/// The NES-LAZY measuring tap (docs/projects/cognitive-climb, climb NES-LAZY, prerequisites P0 and P1): what one machine shows on its bus,
/// folded into six rolling hashes, and (for the bench's <c>--census</c>) counted. Compiled only where NES_TWIN is defined (Workshop; not the
/// desktop app, the plugin or Lite), and installed only by <c>--nestwin</c> and <c>--nesbench --census</c>: <see cref="Bus.Twin"/> is null
/// otherwise, and the bus pays one null test at the head of its slow read and slow write paths (the RAM page path pays nothing).
/// <para>Streams (MODEL.md section 5). R: every CPU read that misses RAM (cycle, address, value). W: every CPU write outside RAM. I: interrupt
/// entries (cycle, kind, pushed PC), DMC halts (cycle, length, address) and OAM DMAs (cycle, length, page). A: the bits of every sample the APU
/// stores, in order, and what <see cref="Bus.GetAudioSamples"/> adds for the MMC5. V: each presented frame and the CPU cycle it was presented on.
/// S: the full savestate once a frame (folded in by the driver). A and V are compared as their own ordered streams: a lazy APU makes the same
/// samples later inside the frame. P and U: event stamps (see <see cref="OnPpuEvent"/>, <see cref="OnApuEvent"/>), each its own ordered stream.</para>
/// </summary>
public sealed class NesTwinTap
{
	public const int R = 0, W = 1, I = 2, A = 3, V = 4, S = 5, P = 6, U = 7, Streams = 8;
	public static readonly string[] StreamNames = { "R", "W", "I", "A", "V", "S", "P", "U" };
	/// <summary>The three classes a difference is reported in: the bus (R, W, I, A, V: what the CPU, the speaker and the screen get), the event
	/// stamps (P, U: the dot or APU cycle on which a flag or a line changed, bus-observable only when something looks at that moment), the state (S).</summary>
	public static bool IsBus(int s) => s <= V;
	public static bool IsEvent(int s) => s == P || s == U;
	/// <summary>The hash of the last state folded into S (S is also compared frame by frame, so a difference that heals is told from one that lasts).</summary>
	public ulong LastState;
	public readonly ulong[] Hash = new ulong[Streams];
	public readonly long[] Count = new long[Streams];

	/// <summary>One logged record (only while <see cref="Log"/> is set: the replay of a frame that differed).</summary>
	public struct Record
	{
		public byte Stream; public byte Kind; public long Cycle; public int Address; public long Value; public ushort Pc; public short Line, Dot;
		public bool SameAs(in Record o) => Stream == o.Stream && Kind == o.Kind && Cycle == o.Cycle && Address == o.Address && Value == o.Value;
	}
	/// <summary>Set for the replayed frame: every record of every stream, in order, with the PC and the PPU's line and dot.</summary>
	public List<Record>? Log;
	// I-stream kinds
	public const byte KindNmi = 1, KindIrq = 2, KindBrk = 3, KindDmcHalt = 4, KindOamDma = 5, KindDmcInOamDma = 6, KindVblankSeen = 7, KindFrameStartSeen = 8;
	// P-stream kinds (stamp: the PPU's dot counter; sprite 0: line and column) and U-stream kinds (stamp: APU cycles since power-on)
	public const byte EvVblankFlag = 1, EvNmiEdge = 2, EvMmc3Clock = 3, EvSprite0Hit = 4;
	public const byte EvFrameIrq = 1, EvDmcIrq = 2, EvLengthEnd = 3;

	public NesTwinTap() { Reset(); }
	public void Reset() { for (int i = 0; i < Streams; i++) { Hash[i] = 0xCBF29CE484222325UL ^ (ulong)i; Count[i] = 0; } }

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	private void Fold(int s, ulong v) { ulong h = (Hash[s] ^ v) * 0x9E3779B97F4A7C15UL; Hash[s] = h ^ (h >> 29); }
	private void Fold3(int s, long cycle, ulong a, ulong b) { Fold(s, (ulong)cycle); Fold(s, a << 32 | b); Count[s]++; }

	private void Note(Bus bus, int stream, byte kind, long cycle, int address, long value)
	{
		var r = new Record { Stream = (byte)stream, Kind = kind, Cycle = cycle, Address = address, Value = value, Line = -1, Dot = -1 };
		if (bus.cpu is CPU_FIX c) r.Pc = c.PC;
		if (bus.ppu is IPpuProbe p) { r.Line = (short)p.ProbeScanline; r.Dot = (short)p.ProbeDot; }
		Log!.Add(r);
	}

	// ---- the bus hooks -------------------------------------------------------------------------------------------------------------------
	/// <summary>A CPU read that missed RAM, with the value read. <paramref name="nested"/>: a read made inside another access's cycle (the DMC's
	/// sample fetch, an OAM DMA's source read).</summary>
	public void OnRead(Bus bus, ushort address, byte value, bool nested)
	{
		long cycle = bus.TwinCycle;
		Fold3(R, cycle, (ulong)(address | (nested ? 0x10000 : 0)), value);
		if (Census != null) Census.Read(bus, address, value, nested);
		if (Log != null) Note(bus, R, (byte)(nested ? 1 : 0), cycle, address, value);
	}
	/// <summary>A CPU write outside RAM, before it lands.</summary>
	public void OnWrite(Bus bus, ushort address, byte value)
	{
		long cycle = bus.TwinCycle;
		Fold3(W, cycle, address, value);
		if (Census != null) Census.Write(bus, address);
		if (Log != null) Note(bus, W, 0, cycle, address, value);
	}
	/// <summary>An interrupt sequence starts (kind 1 NMI, 2 IRQ, 3 BRK) with the PC it pushes; a DMC halt of <paramref name="value"/> cycles on a
	/// read of <paramref name="address"/>; an OAM DMA of <paramref name="value"/> cycles from page <paramref name="address"/>.</summary>
	public void OnInterrupt(Bus bus, byte kind, long cycle, int address, long value)
	{
		Fold3(I, cycle, (ulong)kind << 20 | (uint)address, (ulong)value);
		if (Census != null) Census.Interrupt(bus, kind, value);
		if (Log != null) Note(bus, I, kind, cycle, address, value);
	}
	/// <summary>One sample stored by the APU (its float bits).</summary>
	public void OnAudio(Bus bus, float sample)
	{
		int bits = BitConverter.SingleToInt32Bits(sample);
		Fold(A, (uint)bits); long n = Count[A]++;
		if (Log != null) Note(bus, A, 0, n, 0, bits);
	}
	/// <summary>What the bus added to <paramref name="count"/> drained samples for the MMC5's sound.</summary>
	public void OnAudioMix(Bus bus, float add, int count)
	{
		int bits = BitConverter.SingleToInt32Bits(add);
		Fold(A, 0x4D4D4335_00000000UL | (uint)bits); Fold(A, (ulong)count); long n = Count[A];
		if (Log != null) Note(bus, A, 1, n, count, bits);
	}
	/// <summary>A frame was presented on CPU cycle <paramref name="cycle"/>.</summary>
	public void OnPresent(Bus bus, byte[] frame, long cycle)
	{
		ulong fh = HashBytes(frame);
		Fold3(V, cycle, 0, fh);
		if (Census != null) Census.CatchUp(bus, NesCensus.CuPresent);
		if (Log != null) Note(bus, V, 0, cycle, 0, (long)fh);
	}
	/// <summary>The savestate at the end of a frame, and what it does not hold (<see cref="Bus.TwinExtraState"/>): the driver calls this.</summary>
	public void OnState(Bus bus, string state, string extra)
	{
		ulong sh = HashString(state); sh = (sh ^ HashString(extra)) * 0x9E3779B97F4A7C15UL;
		LastState = sh;
		Fold(S, sh); long n = Count[S]++;
		if (Log != null) Note(bus, S, 0, n, 0, (long)sh);
	}
	/// <summary>A PPU event with its own stamp (the dot counter; for the sprite-0 hit the line, with the column as the value): the vblank flag
	/// set, an NMI edge raised (value 1: by a $2000 write), an MMC3 clock (value 1: it raised the IRQ), the sprite-0 hit flag set. In the PPU's
	/// own order: a lazy PPU makes the same events with the same stamps, later in host time.</summary>
	public void OnPpuEvent(Bus bus, byte kind, long stamp, long value)
	{
		Fold3(P, stamp, kind, (ulong)value);
		if (Log != null) Note(bus, P, kind, stamp, 0, value);
	}
	/// <summary>An APU event stamped with the APU's own cycle count: the frame IRQ flag set, the DMC IRQ flag set, length counters run out
	/// (value: the channels as a mask). In the APU's own order.</summary>
	public void OnApuEvent(Bus bus, byte kind, long stamp, long value)
	{
		Fold3(U, stamp, kind, (ulong)value);
		if (Log != null) Note(bus, U, kind, stamp, 0, value);
	}

	public static ulong HashBytes(ReadOnlySpan<byte> data)
	{
		ulong h = 0xCBF29CE484222325UL;
		var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(data);
		for (int i = 0; i < words.Length; i++) { h = (h ^ words[i]) * 0x9E3779B97F4A7C15UL; h ^= h >> 29; }
		for (int i = words.Length * 8; i < data.Length; i++) { h = (h ^ data[i]) * 0x100000001B3UL; }
		return h;
	}
	public static ulong HashString(string s) => HashBytes(System.Runtime.InteropServices.MemoryMarshal.AsBytes(s.AsSpan()));
	public static ulong HashFloats(ReadOnlySpan<float> f) => HashBytes(System.Runtime.InteropServices.MemoryMarshal.AsBytes(f));

	/// <summary>The census (<c>--nesbench --census</c>); null in a twin run.</summary>
	public NesCensus? Census;
}

/// <summary>
/// Event counts for the NES-LAZY cost model (MODEL.md section 1, profiling run C): what the CPU does to the PPU, the APU and the cartridge per
/// frame, and how long the stretches are that a lazy PPU could run in one lump. A catch-up point is a moment a lazy PPU_FIX must be level with
/// the CPU (the catch-up set of H-P1): a lump is the dots between two catch-up points that are not on the same dot.
/// </summary>
public sealed class NesCensus
{
	// PPU register accesses by register (0-7), by line phase (0 visible 0-239, 1 post-render 240, 2 vblank 241-260, 3 pre-render 261) and by
	// dot phase (0 = dots 0-255, the picture; 1 = dots 256-340, the sprite fetches and the horizontal blank)
	public readonly long[] PpuReads = new long[8 * 4 * 2], PpuWrites = new long[8 * 4 * 2];
	public long OamDmaWrites, ApuReads, ApuWrites, Status4015Reads, PadReads, PadWrites, LowMapperReads, LowMapperWrites, WramWrites, WramReads, MapperRegWrites;
	public long PrgReads, NestedReads, Nmi, Irq, Brk, DmcHalts, DmcHaltCycles, OamDmas, OamDmaCycles, DmcInOamDma;
	public long Mmc3Clocks, Mmc3Irqs, Mmc5LineHooks, NmiEdges, QuarterFrames, HalfFrames, DmcFetches, Instructions, Frames;
	// catch-up points by cause
	public const int CuPpuReg = 0, CuOamDma = 1, CuMapperWrite = 2, CuMapperRead = 3, CuNmiEdge = 4, CuMmc3Clock = 5, CuPresent = 6, CuFrameEvent = 7, CuFrameEnd = 8, CuMmc5Line = 9, CuCount = 10;
	public static readonly string[] CuNames = { "ppu_register", "oam_dma", "mapper_write", "mapper_read", "nmi_edge", "mmc3_clock", "present", "frame_event", "frame_end", "mmc5_line" };
	public readonly long[] CatchUps = new long[CuCount];      // every catch-up point
	public readonly long[] LumpStarts = new long[CuCount];    // those that end a lump of at least one dot (the forced flushes)
	public readonly long[] LumpLog2 = new long[18];           // lump sizes: bucket k holds lumps of 2^k .. 2^(k+1)-1 dots
	public readonly long[] LumpDotsLog2 = new long[18];       // and the dots those lumps cover
	public long BusAccesses;                                  // CPU bus accesses in the counted window (set by the driver)
	public long StatusReadsWithSprite0;                       // $2002 reads that returned the sprite-0 hit flag set
	public long Lumps, LumpDots, LongestLump;
	private long lastCatchUpDot = -1;
	/// <summary>Mapper writes below $8000 are part of the catch-up set only when the board decodes registers there (set by the driver).</summary>
	public bool CountWramAsMapperWrite;

	private static int Phase(Bus bus)
	{
		if (bus.ppu is not IPpuProbe p) return 0;
		int line = p.ProbeScanline, dot = p.ProbeDot;
		int lp = line < 240 ? 0 : line == 240 ? 1 : line <= 260 ? 2 : 3;
		return lp * 2 + (dot >= 256 ? 1 : 0);
	}

	public void CatchUp(Bus bus, int cause)
	{
		CatchUps[cause]++;
		if (bus.ppu is not IPpuFixTiming t) return;
		long dot = t.DotCounter;
		if (lastCatchUpDot < 0) { lastCatchUpDot = dot; return; }
		long lump = dot - lastCatchUpDot;
		if (lump <= 0) return;
		lastCatchUpDot = dot;
		LumpStarts[cause]++; Lumps++; LumpDots += lump; if (lump > LongestLump) LongestLump = lump;
		int k = 0; while ((lump >> (k + 1)) != 0 && k < LumpLog2.Length - 1) k++;
		LumpLog2[k]++; LumpDotsLog2[k] += lump;
	}

	public void Read(Bus bus, ushort address, byte value, bool nested)
	{
		if (nested) NestedReads++;
		if (address >= 0x8000) { PrgReads++; return; }
		if (address < 0x4000) { PpuReads[(address & 7) * 8 + Phase(bus)]++; if ((address & 7) == 2 && (value & 0x40) != 0) StatusReadsWithSprite0++; CatchUp(bus, CuPpuReg); return; }
		if (address == 0x4016 || address == 0x4017) { PadReads++; return; }
		if (address <= 0x4017) { ApuReads++; if (address == 0x4015) Status4015Reads++; return; }
		if (address < 0x6000) { LowMapperReads++; CatchUp(bus, CuMapperRead); return; }
		WramReads++;
	}

	public void Write(Bus bus, ushort address)
	{
		if (address < 0x4000) { PpuWrites[(address & 7) * 8 + Phase(bus)]++; CatchUp(bus, CuPpuReg); return; }
		if (address == 0x4014) { OamDmaWrites++; CatchUp(bus, CuOamDma); return; }
		if (address == 0x4016) { PadWrites++; return; }
		if (address <= 0x4017) { ApuWrites++; return; }
		if (address < 0x6000) { LowMapperWrites++; CatchUp(bus, CuMapperWrite); return; }
		if (address < 0x8000) { WramWrites++; if (CountWramAsMapperWrite) CatchUp(bus, CuMapperWrite); return; }
		MapperRegWrites++; CatchUp(bus, CuMapperWrite);
	}

	public void Interrupt(Bus bus, byte kind, long value)
	{
		switch (kind)
		{
			case NesTwinTap.KindNmi: Nmi++; break;
			case NesTwinTap.KindIrq: Irq++; break;
			case NesTwinTap.KindBrk: Brk++; break;
			case NesTwinTap.KindDmcHalt: DmcHalts++; DmcHaltCycles += value; break;
			case NesTwinTap.KindOamDma: OamDmas++; OamDmaCycles += value; break;
			case NesTwinTap.KindDmcInOamDma: DmcInOamDma++; break;
		}
	}
}
}
#endif
