using System;
using System.Security.Cryptography;
using System.Linq;
using System.Text;
using System.Reflection;
using System.Threading.Tasks;
using NesEmulator.NullProviders;

namespace NesEmulator
{
	public class NES : IButcherHost
	{
		private Cartridge? cartridge;
		private Bus? bus;
		private bool forceStatic = false; // when true, use null provider instead of PPU output
		private INullProvider? currentNullProvider; // null provider for test ROM/no ROM scenarios
		private string selectedNullProviderName = PreferredNullProvider; // name of the selected null provider
		/// <summary>The null provider a new NES starts with (Lite sets it from its Config > Null Providers choice; the desktop calls SetNullProvider).</summary>
		public const string RandomNullProviderName = NullProviderRegistry.RandomName;
		public static string PreferredNullProvider { get; set; } = NullProviderRegistry.RandomName;
		private int staticFrameCounter = 0; // shared frame counter for null providers
		
		// --- Atomic savestate snapshot mechanism ---
		// Request flag: when set, next RunFrame() will capture state at frame boundary
		private volatile bool _snapshotRequested = false;
		// Staging area for captured snapshot (cleared after callback completes)
		private string? _pendingSnapshot = null;
		// Optional callback invoked when snapshot is ready (runs on emulation thread)
		private Action<string>? _snapshotCallback = null;
		// --- Fixed-point frame timing ---
		// Replaces prior double-based fractional cycle accounting. We model CPU cycles per frame as:
		//   CpuFrequencyInt = BaseCyclesPerFrame * 60 + ExtraCyclesNumerator
		// Each frame: target = BaseCyclesPerFrame plus one extra cycle on ExtraCyclesNumerator of 60 frames
		// (Exact ratio 1789773 / 60 = 29829 + 33/60; simplifies to 29829 + 11/20).
		// We also carry instruction overshoot (cycles executed beyond frame target) to the next frame.
		// Fields are persisted for savestates (see NesState.extraCycleAcc / overshootCarry for new integers).
		private int extraCycleAccumulator = 0; // 0..ExtraCyclesDenominator-1 scaled accumulator
		private int overshootCarry = 0; // cycles executed beyond prior frame's target, subtract from next target
	// cycleRemainder field removed (backward-compat handled via saved state mapping only)
		private const double CpuFrequency = 1789773.0; // NTSC CPU frequency (double kept for benchmarks)
		private const int CpuFrequencyInt = 1789773; // integer form for fixed-point arithmetic
		private const int TargetFpsInt = 60;
		private const int BaseCyclesPerFrame = CpuFrequencyInt / TargetFpsInt; // 29829
		private const int ExtraCyclesNumerator = CpuFrequencyInt % TargetFpsInt; // 33
		private const int ExtraCyclesDenominator = TargetFpsInt; // 60

		// === Opt-in NTSC-accurate (FCEUX-parity) frame timing - see Bus.SpeedConfig.NtscAccurateFrameRate ===
		// 89342 PPU dots/frame normally, 89341 every other frame (unconditional toggle - matches the
		// FCEUX build this targets parity with, which does not gate the skip on rendering being
		// enabled; see project_fceux_movie_parity memory). ntscDotBudget is the cumulative dot count
		// the session should have reached by the end of the current frame; globalCpuCycle*3 is always
		// the cumulative dot count actually stepped (every CPU cycle this emulator runs feeds the PPU
		// exactly 3 dots via FlushBatch). 89342 and 89341 both leave a remainder mod 3, so the two
		// cumulative sums can't be kept exactly equal through CPU-cycle stepping alone - the leftover
		// 0-2 dots are trued up with a direct, targeted bus.ppu.Step() call after the main loop, the
		// one deliberate place in this emulator where the PPU is stepped independently of a CPU cycle.
		private long ntscDotBudget = 0;
		private bool ntscFrameParityToggle = false;
		// Whether the NTSC correction was on last frame, so RunFrame can spot it being switched ON
		// mid-session and re-anchor ntscDotBudget instead of inheriting an unpayable deficit.
		// Starts false: a machine that runs with the correction on from frame 0 re-baselines to
		// globalCpuCycle * 3 == 0, which is exactly the initial budget, so nothing changes for it.
		private bool ntscWasEnabled = false;

		// === Opt-in cycle-accurate CPU->PPU interleave - see SpeedConfig.CpuCyclePrecisePpu ===
		// Cycles the precise window has already given the PPU/APU beyond what the CPU actually
		// executed, carried across instructions so an instruction whose modelled bus accounted for
		// MORE accesses than its cycle count cannot leave the PPU permanently running ahead. Lives
		// on the frame driver rather than in RunFrame because a frame boundary must not reset it:
		// the debt is against the master clock, not against a frame.
		private int precisePpuDebt = 0;

		public NES() { }
		public string RomName { get; set; } = string.Empty; // optional UI label propagated into savestates
		public string RomPath { get; set; } = string.Empty; // optional full path to ROM file
		private bool crashed = false; private string crashInfo = string.Empty; private CrashKind crashKind = CrashKind.Generic;
		private enum CrashKind { Generic, UnsupportedMapper }
		public enum CrashBehavior { RedScreen, IgnoreErrors, ImagineFix }
		private CrashBehavior crashBehavior = CrashBehavior.RedScreen;
		public void SetCrashBehavior(CrashBehavior behavior) { crashBehavior = behavior; if (behavior == CrashBehavior.IgnoreErrors && crashKind != CrashKind.UnsupportedMapper) { crashed = false; crashInfo = string.Empty; if (bus?.cpu != null) bus.cpu.IgnoreInvalidOpcodes = true; } else if (bus?.cpu != null) { bus.cpu.IgnoreInvalidOpcodes = false; } }

		// Host callback: when Imagine Fix is enabled and a crash or freeze is detected,
		// NES will invoke this action with the current PC. The host can run the Imagine
		// pipeline to predict bytes and patch PRG ROM.
		public Action<ushort>? ImagineShot { get; set; }

		// === Targeted Imagine Support ===
		private readonly System.Collections.Generic.List<ImagineCaptureData> _imagineCaptureBuffer = new System.Collections.Generic.List<ImagineCaptureData>(262);
		private ImagineTargetConfig? _imagineTargetConfig;
		private readonly Random _imagineCaptureRng = new Random();
		public ImagineCaptureData? LastImagineCapture { get; private set; }
		public Action<ushort, ImagineCaptureData>? ImagineTargetedShot { get; set; }
		public ImagineTargetConfig? ImagineTargetConfig
		{
			get => _imagineTargetConfig;
			set
			{
				_imagineTargetConfig = value;
				if (_imagineTargetConfig == null) LastImagineCapture = null;
				ApplyImagineTargetConfig();
			}
		}
		
		/// <summary>
		/// Request an atomic snapshot at the next frame boundary. This is the recommended way
		/// to capture savestates passively in the background without causing desync or hitching.
		/// The snapshot will be captured at the start of the next RunFrame() call when all
		/// subsystems are synchronized, then delivered via the callback.
		/// </summary>
		/// <param name="callback">Called with the savestate JSON when ready (on emulation thread)</param>
		public void RequestAtomicSnapshot(Action<string> callback)
		{
			_snapshotCallback = callback;
			_snapshotRequested = true;
		}
		
		/// <summary>
		/// Check if a snapshot is pending delivery. Useful for polling-based consumers.
		/// Call GetPendingSnapshot() to retrieve and clear the staged snapshot.
		/// </summary>
		public bool HasPendingSnapshot() => _pendingSnapshot != null;
		
		/// <summary>
		/// Retrieve and clear a pending snapshot captured at frame boundary.
		/// Returns null if no snapshot is ready. Use with RequestAtomicSnapshot(null)
		/// for polling-based usage instead of callback-based.
		/// </summary>
		public string? GetPendingSnapshot()
		{
			var result = _pendingSnapshot;
			_pendingSnapshot = null;
			return result;
		}

		/// <summary>
		/// Await an atomic snapshot captured at the next frame boundary.
		/// Returns null if the snapshot did not arrive within the timeout.
		/// </summary>
		public async Task<string?> CaptureAtomicSnapshotAsync(int timeoutMs = 2000)
		{
			var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
			try
			{
				RequestAtomicSnapshot(snapshot =>
				{
					try { tcs.TrySetResult(snapshot); }
					catch { tcs.TrySetResult(null); }
				});
			}
			catch (Exception ex)
			{
				tcs.TrySetException(ex);
			}

			if (timeoutMs <= 0)
				return await tcs.Task.ConfigureAwait(false);

			// A paused machine runs no RunFrame, so the request would never be served (entering Butchering mode or taking a
			// Glitch Harvester base state on a paused game failed). Stopped between frames, it is at a frame boundary already:
			// when no frame has run for a quarter of a second, the request is withdrawn and the state taken directly.
			long framesAtRequest = framesExecutedTotal;
			var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
			var idleFrom = DateTime.UtcNow;
			while (!tcs.Task.IsCompleted && DateTime.UtcNow < deadline)
			{
				await Task.WhenAny(tcs.Task, Task.Delay(50)).ConfigureAwait(false);
				if (tcs.Task.IsCompleted) break;
				if (framesExecutedTotal != framesAtRequest) { framesAtRequest = framesExecutedTotal; idleFrom = DateTime.UtcNow; continue; }
				if ((DateTime.UtcNow - idleFrom).TotalMilliseconds >= 250)
				{
					_snapshotRequested = false; _snapshotCallback = null;
					if (tcs.Task.IsCompleted) break;   // served at the last moment after all
					try { return SaveState(); } catch { return null; }
				}
			}
			if (!tcs.Task.IsCompleted) return null;
			return await tcs.Task.ConfigureAwait(false);
		}

		/// <summary>
		/// Synchronous helper for atomic snapshot capture. Returns null on timeout or error.
		/// </summary>
		public string? CaptureAtomicSnapshot(int timeoutMs = 2000)
		{
			// In the browser (BrokenNes Lite) there is one thread and the caller already runs between frames (the rAF tick is not
			// inside RunFrame), so blocking on the next frame boundary would deadlock: the state now IS the frame-boundary state.
			if (OperatingSystem.IsBrowser()) { try { return SaveState(); } catch { return null; } }
			try { return CaptureAtomicSnapshotAsync(timeoutMs).GetAwaiter().GetResult(); }
			catch { return null; }
		}

		public void ApplyImagineTargetConfig()
		{
			if (bus?.ppu is PPU_IMG imgPpu)
			{
				if (_imagineTargetConfig != null && _imagineTargetConfig.Enabled)
				{
					imgPpu.SetImagineTarget(_imagineTargetConfig, (captureData) =>
					{
						try
						{
							var regs = bus!.cpu!.GetRegisters();
							captureData.PC = regs.PC;
							captureData.A = regs.A;
							captureData.X = regs.X;
							captureData.Y = regs.Y;
							captureData.P = regs.P;
							captureData.SP = regs.SP;
							_imagineCaptureBuffer.Add(captureData);
						}
						catch { }
					});
				}
				else
				{
					imgPpu.ClearImagineTarget();
				}
			}
		}

		private ImagineCaptureData SelectCaptureFromBuffer(System.Collections.Generic.List<ImagineCaptureData> captures)
		{
			if (captures.Count == 1) return captures[0];
			int index = _imagineCaptureRng.Next(captures.Count);
			return captures[index];
		}

		// Controls whether Imagine Fix will keep retrying during a freeze at intervals
		private bool stubbornFixEnabled = false;
		public void SetStubbornFixEnabled(bool enabled) { stubbornFixEnabled = enabled; }

		// Simple freeze (CPU lock) detector: if PC stays identical across many frames,
		// trigger a one-shot Imagine attempt to try to "unstick" flow.
		private ushort _lastPcForFreeze;
		private int _samePcFrames;
		private int _freezeThresholdFrames = 60; // ~1s at 60 FPS
		private bool _freezeShotArmed = true; // re-arms when PC moves
		// Enhanced freeze heuristics: track per-frame PC window and write activity
		private ushort _framePcMin;
		private ushort _framePcMax;
		private int _framePcSamples;
		private int _tinyWindowFrames;
		private int _freezeWindowThresholdFrames = 45; // slightly earlier than same-PC detection
		private const int PcWindowBytesThreshold = 16; // consider tiny if PC stays within 16 bytes
		private const int MinPcSamplesPerFrame = 4; // require a few samples to trust the window
		private const int LowWriteThreshold = 4; // few writes suggests stall
		// Imagine Fix: allow periodic retries during a persistent freeze instead of one-shot
		private int _freezeRetryCooldownFrames = 30; // try again every ~0.5s while stuck
		private int _framesSinceLastFreezeShot = int.MaxValue;
		// Optional: observe CPU idle-loop signal (available on CPU_SPD)
		private bool _frameIdleLoopSeen;
		private int _idleLoopStuckFrames;
		private const int IdleLoopStuckThresholdFrames = 45;

		// --- Visual test helpers ---
		public void EnableStatic(bool on=true) { forceStatic = on; }
		public bool IsStaticEnabled() => forceStatic;
		
		// --- Null provider management ---
		public void SetNullProvider(string providerName)
		{
			selectedNullProviderName = providerName;
			currentNullProvider = NullProviderRegistry.GetProvider(providerName);
		}
		
		public string GetCurrentNullProviderName() => selectedNullProviderName;
		
		public static System.Collections.Generic.IEnumerable<string> GetAvailableNullProviders()
		{
			return NullProviderRegistry.GetAvailableProviders();
		}

		// --- Public crash state helpers (for UI/debug) ---
		public bool IsCrashed() => crashed;
		public string GetCrashInfo() => crashInfo;
		/// <summary>"Unsupported mapper N (name)." when the last LoadROM refused the cartridge's mapper (the red screen stays: Ignore Errors does not lift it, there is no game to run), else null.</summary>
		public string? UnsupportedMapperMessage => crashed && crashKind == CrashKind.UnsupportedMapper ? crashInfo.Replace(" is not supported", "").Replace("Mapper ", "Unsupported mapper ") + "." : null;
		public void ForceCrash(string reason = "Forced crash") {
			crashed = true; crashInfo = reason; crashKind = CrashKind.Generic; RenderCrashScreen();
		}

		// NOTE: In NativeAOT/WebAssembly, System.Text.Json cannot generate serializers at runtime.
		// To stay AOT-friendly, we capture each sub-system state as a
		// pre-serialized JSON string instead of a raw object graph. The SetState() methods for
		// subsystems already accept JsonElement, so on load we parse these strings back into
		// JsonDocuments and hand root elements off without requiring polymorphic serialization.
		private class NesState {
			public double cycleRemainder; // retained for backward compatibility.
			public int extraCycleAcc; // new: accumulator for fractional cycles (0..ExtraCyclesDenominator-1)
			public int overshootCarry; // new: instruction overshoot carry to next frame
			// The frame driver's master clock. Without it a loaded machine restarts its cycle count, its
			// NTSC dot budget and the half-dot parity toggle from wherever it happens to be, and every
			// frame after the load is a cycle or so different from the one that was saved.
			public bool hasFrameClock;
			public long globalCpuCycle; public long ntscDotBudget; public bool ntscFrameParityToggle; public bool ntscWasEnabled; public int precisePpuDebt; public int preciseCarryDots; public bool dmcDmaPending;
			public byte[] ram = Array.Empty<byte>();
			/// <summary>The PPU's live render target, deflated + base64: the frame in progress at the save point already has its top rows, so without them the first frame
			/// presented after a load mixes in whatever was on screen before the load (empty in older states: the load then behaves as before).</summary>
			public string liveFrame = string.Empty;
			/// <summary>The completed frame on show at the save point (same packing; empty when none was presented yet).</summary>
			public string shownFrame = string.Empty;
			/// <summary>The cartridge's nametable mirroring (-1 in older states). MMC3 and others only set it on a register write, so without it a load kept the mirroring of the moment before.</summary>
			public int mirroring = -1;
			public string cpu = string.Empty; public string ppu = string.Empty; public string apu = string.Empty; public string mapper = string.Empty; public byte[] prgRAM=Array.Empty<byte>(); public byte[] chrRAM=Array.Empty<byte>();
			public byte controllerState; public byte controllerShift; public bool controllerStrobe; // input
			// Bus-level state that lives outside any CPU/PPU/APU core's own GetState() - previously
			// silently dropped by every SaveState()/LoadState() round trip (see project_tas_ml_
			// integration memory for how the resulting transient post-reload desync was found).
			public byte openBus;
			public int pendingCpuStallCycles;
			public byte[] romData = Array.Empty<byte>(); // full iNES ROM image (header+PRG+CHR) for auto-ROM restoration
			public string romHash = string.Empty; // SHA256 of romData for quick comparison
			public string romName = string.Empty; // optional metadata for UI labeling
			public string romPath = string.Empty; // optional path to support auto-reload
			public int apuCore; // 0=Modern,1=Jank,2=QuickNes (integer, kept for backward compat if ever needed)
			public int cpuCore; // 0=FMC (future cores enumerate)
			public string cpuCoreId = string.Empty; public string ppuCoreId = string.Empty; public string apuCoreId = string.Empty; // reflection suffixes
		}

		private static string ComputeHash(byte[] data) {
			using var sha = SHA256.Create();
			return string.Concat(sha.ComputeHash(data).Select(b=>b.ToString("x2")));
		}

		// Compute a stable Game identity for the currently loaded cartridge.
		// - Game ID: sha1(PRG || CHR), lower-case hex, prefixed with "nes_" for namespace clarity.
		// - Header signature: sha1(iNES 16-byte header), lower-case hex, prefixed with "ines_".
		// If no cartridge is loaded, returns empty strings.
		public (string GameId, string HeaderSignature) ComputeGameIdentity()
		{
			try
			{
				if (cartridge == null) return (string.Empty, string.Empty);
				// sha1 over PRG+CHR only (exclude trainer and header to avoid variability)
				using var sha1 = System.Security.Cryptography.SHA1.Create();
				var prg = cartridge.prgROM ?? Array.Empty<byte>();
				var chr = cartridge.chrROM ?? Array.Empty<byte>();
				// Feed PRG then CHR
				if (prg.Length > 0) sha1.TransformBlock(prg, 0, prg.Length, null, 0);
				sha1.TransformFinalBlock(chr, 0, chr.Length);
				var hash = sha1.Hash ?? Array.Empty<byte>();
				var prgChrSha1 = string.Concat(hash.Select(b => b.ToString("x2")));
				string gameId = "nes_" + prgChrSha1;
				// Header signature: sha1 of first 16 bytes (iNES header)
				string headerSig = string.Empty;
				try
				{
					var rom = cartridge.rom ?? Array.Empty<byte>();
					if (rom.Length >= 16)
					{
						var hdr = new byte[16];
						Buffer.BlockCopy(rom, 0, hdr, 0, 16);
						using var sha1h = System.Security.Cryptography.SHA1.Create();
						var h = sha1h.ComputeHash(hdr);
						headerSig = "ines_" + string.Concat(h.Select(b => b.ToString("x2")));
					}
				}
				catch { headerSig = string.Empty; }
				return (gameId, headerSig);
			}
			catch { return (string.Empty, string.Empty); }
		}

		// MD5 of PRG+CHR only (no header/trainer) - the same convention FCEUX's internal
		// GameInfo->MD5 uses, and what FM2's romChecksum key is meant to hold. Kept separate
		// from ComputeGameIdentity() (SHA1, prefixed/formatted for BrokenNes's own save
		// system) since movie-file compatibility specifically needs raw MD5 bytes.
		public byte[] ComputeRomMd5()
		{
			if (cartridge == null) return Array.Empty<byte>();
			using var md5 = System.Security.Cryptography.MD5.Create();
			var prg = cartridge.prgROM ?? Array.Empty<byte>();
			var chr = cartridge.chrROM ?? Array.Empty<byte>();
			if (prg.Length > 0) md5.TransformBlock(prg, 0, prg.Length, null, 0);
			md5.TransformFinalBlock(chr, 0, chr.Length);
			return md5.Hash ?? Array.Empty<byte>();
		}

		// === UI Core Hot-Swap Helpers (CPU / PPU) ===
		public object GetCpuState() => bus?.cpu.GetState() ?? new object();
		public void SetCpuState(object state) { try { bus?.cpu.SetState(state); } catch { } }
		public object GetPpuState() => bus?.ppu.GetState() ?? new object();
		public void SetPpuState(object state) { try { bus?.ppu.SetState(state); } catch { } }
		// Diagnostic: current mapper state (bank selections, IRQ counter, etc.) - useful for tools
		// investigating bank-switching/timing bugs without needing a mapper-specific debug UI.
		public object GetMapperState() => cartridge?.mapper?.GetMapperState() ?? new object();
#if BROKENNES_SLIM   // refuses, by name, a core the slim library does not hold (the setters below return false for one)
		public void SetCpuCore(Bus.CpuCore core) { NesEmulator.Systems.SlimLibrary.Require(NesEmulator.Systems.ConsoleKind.Nes, NesEmulator.Systems.CoreSlot.Cpu, core.ToString()); bus?.SetCpuCore(core); }
		public void SetPpuCore(Bus.PpuCore core) { NesEmulator.Systems.SlimLibrary.Require(NesEmulator.Systems.ConsoleKind.Nes, NesEmulator.Systems.CoreSlot.Ppu, core.ToString()); SetPpuCore(core.ToString()); }
#else
		public void SetCpuCore(Bus.CpuCore core) { try { bus?.SetCpuCore(core); } catch { } }
		public void SetPpuCore(Bus.PpuCore core) { try { bus?.SetPpuCore(core); } catch { } }
#endif
		// Generic reflection-based core selection (suffix id strings)
		public bool SetCpuCore(string suffixId) { return bus!=null && bus.SetCpuCoreById(suffixId); }
#if BROKENNES_SLIM
		private long busStartCycle;   // the CPU clock when this game's board was made (the clock runs on from game to game)
		public bool SetPpuCore(string suffixId) { if (bus != null && globalCpuCycle != busStartCycle) bus.firstPpuChoice = false; return bus!=null && bus.SetPpuCoreById(suffixId); }
#else
		public bool SetPpuCore(string suffixId) { return bus!=null && bus.SetPpuCoreById(suffixId); }
#endif
		public bool SetApuCore(string suffixId)
		{
			if (bus == null) return false;
			var currentIsSoundFontCore = bus.ActiveAPU is NesEmulator.APU_WF || bus.ActiveAPU is NesEmulator.APU_MNES;
			var currentCoreId = bus.ActiveAPU?.GetType().Name ?? string.Empty;
			var currentSuffix = CoreRegistry.ExtractSuffix(currentCoreId, "APU_");
			if (currentIsSoundFontCore && !string.Equals(currentSuffix, suffixId, StringComparison.OrdinalIgnoreCase))
			{
				try { FlushSoundFont(); } catch { }
			}
			return bus.SetApuCoreById(suffixId);
		}
		public System.Collections.Generic.IReadOnlyList<string> GetCpuCoreIds() => bus?.GetCpuCoreIds() ?? System.Array.Empty<string>();
		public System.Collections.Generic.IReadOnlyList<string> GetPpuCoreIds() => bus?.GetPpuCoreIds() ?? System.Array.Empty<string>();

		// === Idle Loop Skip Controls (benchmark convenience) ===
		public void EnableCpuIdleLoopSkip(bool enable, int? maxIterations = null)
		{
			if (bus == null) return;
			bus.SpeedConfig.CpuIdleLoopSkip = enable;
			if (maxIterations.HasValue && maxIterations.Value > 0) bus.SpeedConfig.CpuIdleLoopSkipMaxIterations = maxIterations.Value;
		}
		public (bool detect, bool skip, int maxIterations, int span) GetCpuIdleLoopConfig()
		{
			if (bus == null) return (false,false,0,0);
			var sc = bus.SpeedConfig; return (sc.CpuIdleLoopDetect, sc.CpuIdleLoopSkip, sc.CpuIdleLoopSkipMaxIterations, sc.CpuIdleLoopMaxSpanBytes);
		}
		public (ulong iterations, ulong bursts) GetCpuIdleLoopSkipStats()
		{
			if (bus?.cpu is CPU_SPD spd) return spd.GetIdleLoopSkipStats();
			return (0,0);
		}
		public System.Collections.Generic.List<(ushort pc, uint taken, uint total, float ratio)> GetHotBranches(float minRatio=0.8f, uint minTotal=32)
		{
			if (bus?.cpu is CPU_SPD spd) return spd.SnapshotHotBranches(minRatio, minTotal);
			return new System.Collections.Generic.List<(ushort,uint,uint,float)>();
		}
		public System.Collections.Generic.IReadOnlyList<string> GetApuCoreIds() => bus?.GetApuCoreIds() ?? System.Array.Empty<string>();

		/// <summary>Sets the bus's APU register latch $4000-$4013 / $4015 from <paramref name="writes"/> (last write wins); the key registers ($4003, $4007, $400B, $400F)
		/// that are not among them are marked unwritten, so a later core swap does not key a channel that was silent. $4017 keeps its latch.</summary>
		private void RebuildApuLatch(System.Collections.Generic.List<(ushort addr, byte value)> writes)
		{
			if (bus == null) return;
			var regs = new byte[0x18]; uint written = bus.CopyApuLatch(regs);
			foreach (int key in new[] { 0x03, 0x07, 0x0B, 0x0F }) written &= ~(1u << key);
			foreach (var (a, v) in writes) { int i = a - 0x4000; if (i < 0 || i >= 0x17) continue; regs[i] = v; written |= 1u << i; }
			bus.SetApuLatch(regs, written);
		}

		public string SaveState()
		{
			// Verbose diagnostic logging (DEBUG only) - stripped in Release
			var startTimestamp = DateTime.UtcNow;
			#if DIAG_LOG
			void Log(string msg) { try { Console.WriteLine($"[SaveStateDiag] {{DateTime.UtcNow:O}} {msg}"); } catch {} }
			#else
			void Log(string msg) { }
			#endif
			Log("Begin SaveState() invocation");
			if (bus == null || cartridge == null) { Log("Aborting: bus or cartridge is null"); return string.Empty; }
			#if DIAG_LOG
			var regsDbg = (bus.cpu as ICPU)?.GetRegisters();
			Log($"Initial CPU regs PC={(regsDbg?.PC ?? 0):X4} A={(regsDbg?.A ?? 0):X2} X={(regsDbg?.X ?? 0):X2} Y={(regsDbg?.Y ?? 0):X2} SP={(regsDbg?.SP ?? 0):X4} P={(regsDbg?.P ?? 0):X2}");
			#endif
			string cpuJson = string.Empty, ppuJson = string.Empty, apuJson = string.Empty, mapperJson = string.Empty;
			try { Log("Serializing CPU state - start"); cpuJson = PlainSerialize(bus.cpu.GetState()); Log($"Serializing CPU state - done length={cpuJson.Length}"); } catch (Exception ex) { Log("CPU state serialization FAILED: "+ex.GetType().Name+" "+ex.Message); }
			try { Log("Serializing PPU state - start"); ppuJson = PlainSerialize(bus.ppu.GetState()); Log($"Serializing PPU state - done length={ppuJson.Length}"); } catch (Exception ex) { Log("PPU state serialization FAILED: "+ex.GetType().Name+" "+ex.Message); }
			try { Log("Serializing APU state - start"); apuJson = SaveApuAsLoaded(bus.ActiveAPU); Log($"Serializing APU state - done length={apuJson.Length}"); } catch (Exception ex) { Log("APU state serialization FAILED: "+ex.GetType().Name+" "+ex.Message); }
			try { Log("Serializing Mapper state - start"); mapperJson = PlainSerialize(cartridge.mapper.GetMapperState()); Log($"Serializing Mapper state - done length={mapperJson.Length}"); } catch (Exception ex) { Log("Mapper state serialization FAILED: "+ex.GetType().Name+" "+ex.Message); }
			NesState? st = null;
			try {
				Log("Cloning raw memory regions");
				var ramClone = (byte[])bus.ram.Clone();
				var prgClone = (byte[])cartridge.prgRAM.Clone();
				var chrClone = (byte[])cartridge.chrRAM.Clone();
				// var romClone = (byte[])cartridge.rom.Clone(); 
				Log($"Sizes ram={ramClone.Length} prgRAM={prgClone.Length} chrRAM={chrClone.Length} rom=0 (Excluded)");
				st = new NesState {
					cycleRemainder = overshootCarry, // store overshoot for older loaders
					extraCycleAcc = extraCycleAccumulator,
					overshootCarry = overshootCarry,
					hasFrameClock = true,
					globalCpuCycle = globalCpuCycle, ntscDotBudget = ntscDotBudget, ntscFrameParityToggle = ntscFrameParityToggle,
					ntscWasEnabled = ntscWasEnabled, precisePpuDebt = precisePpuDebt, preciseCarryDots = bus?.PreciseCarryDots ?? 0, dmcDmaPending = bus?.DmcDmaPending ?? false,
					ram = ramClone,
					cpu = cpuJson,
					ppu = ppuJson,
					apu = apuJson,
					mapper = mapperJson,
					prgRAM = prgClone,
					chrRAM = chrClone,
					romData = Array.Empty<byte>(), // Exclude ROM to save space
					romName = RomName,
					romPath = RomPath,
					liveFrame = PackFrame(bus.ppu?.GetFrameBuffer()),
					shownFrame = presentedValid ? PackFrame(presentedFrame) : string.Empty,
					mirroring = (int)cartridge.mirroringMode,
					controllerState = bus.input.DebugGetRawState(),
					controllerShift = bus.input.DebugGetShift(),
					controllerStrobe = bus.input.DebugGetStrobe(),
					openBus = bus.GetOpenBus(),
					pendingCpuStallCycles = bus.PendingCpuStallCycles,
					apuCore = (int)bus.GetActiveApuCore(),
					cpuCore = (int)bus.GetActiveCpuCore(),
					cpuCoreId = bus.cpu.GetType().Name,
					ppuCoreId = bus.ppu.GetType().Name,
					apuCoreId = bus.ActiveAPU.GetType().Name
				};
				Log("NesState object constructed");
			} catch (Exception ex) { Log("NesState construction FAILED: "+ex.GetType().Name+" "+ex.Message); }
			try { if (st != null) { st.romHash = cartridge.rom.Length > 0 ? ComputeHash(cartridge.rom) : string.Empty; Log("ROM hash computed length="+ (st.romHash?.Length ?? 0)); } } catch (Exception ex) { Log("ROM hash FAILED: "+ex.GetType().Name+" "+ex.Message); }
			string json = string.Empty;
			try { Log("Serializing NesState root - start"); json = PlainSerialize(st!); Log($"Serializing NesState root - done length={json.Length}"); } catch (Exception ex) { Log("Root serialization FAILED: "+ex.GetType().Name+" "+ex.Message); }
			// A state taken between power-on (or a reset) and the first frame still owes the 6502's reset sequence (the 8 cycles the
			// first frame runs before its first opcode fetch, FIX cores). Without this a loaded power-on state skipped them: its first
			// frame's instructions fell 8 cycles earlier and the frame ended a cycle off (overshootCarry, the cycle count), so a
			// Timeflow replay from frame 0 went off at the keyframe 60 (found by T3). Written only while pending, so every other state
			// is byte for byte what it was, and an older state (which never has it) loads as before: not pending.
			if (resetSequencePending && json.Length > 1 && json[0] == '{') json = "{\"resetSequencePending\":true," + json.Substring(1);
			var elapsed = DateTime.UtcNow - startTimestamp; Log("SaveState() complete in "+elapsed.TotalMilliseconds.ToString("F2")+" ms");
			return json;
		}

		public static string GetSavedRomName(string stateJson)
		{
			try { using var doc = System.Text.Json.JsonDocument.Parse(stateJson); if (doc.RootElement.TryGetProperty("romName", out var rn) && rn.ValueKind==System.Text.Json.JsonValueKind.String) return rn.GetString()??string.Empty; } catch {} return string.Empty;
		}

		public static string GetSavedRomPath(string stateJson)
		{
			try { using var doc = System.Text.Json.JsonDocument.Parse(stateJson); if (doc.RootElement.TryGetProperty("romPath", out var rn) && rn.ValueKind==System.Text.Json.JsonValueKind.String) return rn.GetString()??string.Empty; } catch {} return string.Empty;
		}

		// Minimal reflection-based serializer supporting primitive fields and primitive arrays.
		// Produces stable JSON without relying on System.Text.Json for AOT-problematic types.
		private static string PackFrame(byte[]? frame)
		{
			if (frame == null || frame.Length == 0) return string.Empty;
			using var ms = new System.IO.MemoryStream();
			using (var z = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionLevel.Fastest, true)) z.Write(frame, 0, frame.Length);
			return Convert.ToBase64String(ms.ToArray());
		}
		private static bool UnpackFrame(string packed, byte[] into)
		{
			using var z = new System.IO.Compression.DeflateStream(new System.IO.MemoryStream(Convert.FromBase64String(packed)), System.IO.Compression.CompressionMode.Decompress);
			var tmp = new byte[into.Length + 1]; int n = 0, got;
			while (n < tmp.Length && (got = z.Read(tmp, n, tmp.Length - n)) > 0) n += got;
			if (n != into.Length) return false;   // only a frame of the same size as this core's target
			Buffer.BlockCopy(tmp, 0, into, 0, n);
			return true;
		}

		/// <summary>The APU's state as a load leaves it: LoadState drops the queued audio (<see cref="IAPU.ClearAudioBuffers"/>: ring cursors, resampler
		/// queues, and on some cores the output filters), so the state is written with that already done, from an exact stash that is put back
		/// afterwards (the live sound is untouched). Without it save -> load -> save differed on every core in the queue bookkeeping (bfuzz
		/// load-save-not-idempotent).</summary>
		private static string SaveApuAsLoaded(IAPU apu)
		{
			Action restore;
			try { restore = EngineState.Stash(apu); }
			catch (Exception e) { Console.Error.WriteLine($"[SaveState] APU stash failed ({e.GetType().Name}: {e.Message}); state written with the live audio queue"); return PlainSerialize(apu.GetState()); }
			try { apu.ClearAudioBuffers(); return PlainSerialize(apu.GetState()); }
			finally { restore(); }
		}

		private static string PlainSerialize(object? obj)
		{
			if (obj == null) return "null";
			if (obj is string s) return '"' + Escape(s) + '"';
			if (obj is byte b) return b.ToString();
			if (obj is sbyte sb) return sb.ToString();
			if (obj is short sh) return sh.ToString();
			if (obj is ushort ush) return ush.ToString();
			if (obj is int i) return i.ToString();
			if (obj is uint ui) return ui.ToString();
			if (obj is long l) return l.ToString();
			if (obj is ulong ul) return ul.ToString();
			if (obj is bool bo) return bo ? "true" : "false";
			if (obj is double d) return d.ToString(System.Globalization.CultureInfo.InvariantCulture);
			if (obj is float f) return f.ToString(System.Globalization.CultureInfo.InvariantCulture);
			if (obj is byte[] ba) {
				// Use Base64 for large arrays to save space (savestates), while keeping small arrays as lists 
				// to maintain compatibility with Mappers that parse register arrays as JSON arrays.
				// Threshold 64 ensures NES RAM (2KB), PRG RAM (8KB), CHR RAM (8KB) and Mapper5 ExRAM (1KB) use Base64.
				if (ba.Length > 64) return '"' + System.Convert.ToBase64String(ba) + '"';
				var sbArr = new StringBuilder(); sbArr.Append('['); for (int k=0;k<ba.Length;k++){ if(k>0) sbArr.Append(','); sbArr.Append(ba[k]); } sbArr.Append(']'); return sbArr.ToString(); 
			}
			if (obj is int[] ia) { var sbArr = new StringBuilder(); sbArr.Append('['); for (int k=0;k<ia.Length;k++){ if(k>0) sbArr.Append(','); sbArr.Append(ia[k]); } sbArr.Append(']'); return sbArr.ToString(); }
			// Generic primitive array support
			if (obj is System.Collections.IEnumerable enumerable && obj.GetType().IsArray)
			{
				var sbArr = new StringBuilder(); sbArr.Append('['); bool first=true; foreach (var el in enumerable) { if(!first) sbArr.Append(','); first=false; sbArr.Append(PlainSerialize(el)); } sbArr.Append(']'); return sbArr.ToString();
			}
			var type = obj.GetType();
			// Limit to class/struct with only primitive/array fields
			// Limit to public instance fields only (AOT: accessing non-public via reflection can trigger dynamic method generation).
			var fields = type.GetFields(BindingFlags.Instance|BindingFlags.Public);
			var sbObj = new StringBuilder(); sbObj.Append('{'); bool firstMember=true;
			foreach (var fi in fields)
			{
				if (fi.IsStatic) continue; var val = fi.GetValue(obj);
				if(!firstMember) sbObj.Append(','); firstMember=false;
				sbObj.Append('"').Append(Escape(fi.Name)).Append('"').Append(':').Append(PlainSerialize(val));
			}
			// Also include eligible public properties (primitive, string, primitive arrays) with both getter and setter
			try {
				var props = type.GetProperties(BindingFlags.Instance|BindingFlags.Public);
				foreach (var pi in props)
				{
					if (!pi.CanRead || !pi.CanWrite) continue; // require read/write to restore later
					var pt = pi.PropertyType;
					bool include = false;
					if (pt.IsPrimitive || pt == typeof(string)) include = true;
					else if (pt.IsArray) {
						var et = pt.GetElementType();
						if (et != null && (et.IsPrimitive || et == typeof(string))) include = true;
					}
					if (!include) continue;
					object? val;
					try { val = pi.GetValue(obj); } catch { continue; }
					if(!firstMember) sbObj.Append(','); firstMember=false;
					sbObj.Append('"').Append(Escape(pi.Name)).Append('"').Append(':').Append(PlainSerialize(val));
				}
			} catch { /* ignore reflection issues; keep serializer robust */ }
			sbObj.Append('}'); return sbObj.ToString();
			static string Escape(string raw) => raw.Replace("\\","\\\\").Replace("\"","\\\"");
		}

		/// <summary>Called after a state was loaded (null unless a host listens: the apps' bug capture, BrokenDev D6, starts its history again there).</summary>
		public Action? StateLoaded;

		public void LoadState(string json)
		{
			if (string.IsNullOrWhiteSpace(json)) return;
			Butcher?.RequestReset();   // a loaded state starts the Butchering corruption over (docs/projects/butchering-replay-research.md)
			// Keep showing the last good picture (rather than a half-drawn one) until the loaded machine
			// has drawn a whole frame - see NotePpuProgress.
			lastClockScanline = -1; awaitingFrameStart = true;
			presentedThisRun = false;   // a run that returned early (Butchering clock stall) left it set: the loaded machine skipped its first UpdateFrameBuffer (fuzz undo-mismatch, BFR / EXE)
			resetSequencePending = false; // the state carries its own timing
			NesState? st = null;
			bool loadedFixedPointTiming = false;
			bool loadedResetPending = false;
			try {
				using var doc = System.Text.Json.JsonDocument.Parse(json);
				var root = doc.RootElement;
				st = new NesState();
				if (root.TryGetProperty("cycleRemainder", out var cr)) st.cycleRemainder = cr.GetDouble();
				loadedResetPending = root.TryGetProperty("resetSequencePending", out var rsp) && rsp.ValueKind == System.Text.Json.JsonValueKind.True;
				// These two were always written by SaveState but never read back, so every load reset the
				// fractional-cycle accumulator to 0: frames after a load ran up to a cycle long or short,
				// and a savestate only round-tripped cleanly on frames where it happened to be 0 already
				// (every 60th frame in default mode).
				bool hasFixedPointTiming = root.TryGetProperty("extraCycleAcc", out var eca);
				if (hasFixedPointTiming) st.extraCycleAcc = eca.GetInt32();
				if (root.TryGetProperty("overshootCarry", out var osc)) { st.overshootCarry = osc.GetInt32(); hasFixedPointTiming = true; }
				if (root.TryGetProperty("hasFrameClock", out var hfc) && hfc.GetBoolean())
				{
					st.hasFrameClock = true;
					if (root.TryGetProperty("globalCpuCycle", out var gcc)) st.globalCpuCycle = gcc.GetInt64();
					if (root.TryGetProperty("ntscDotBudget", out var ndb)) st.ntscDotBudget = ndb.GetInt64();
					if (root.TryGetProperty("ntscFrameParityToggle", out var nfp)) st.ntscFrameParityToggle = nfp.GetBoolean();
					if (root.TryGetProperty("ntscWasEnabled", out var nwe)) st.ntscWasEnabled = nwe.GetBoolean();
					if (root.TryGetProperty("precisePpuDebt", out var ppd)) st.precisePpuDebt = ppd.GetInt32();
				if (root.TryGetProperty("preciseCarryDots", out var pcd)) st.preciseCarryDots = pcd.GetInt32();
				if (root.TryGetProperty("dmcDmaPending", out var ddp)) st.dmcDmaPending = ddp.GetBoolean();
				}
				loadedFixedPointTiming = hasFixedPointTiming;
				if (root.TryGetProperty("ram", out var ramEl)) {
					if (ramEl.ValueKind==System.Text.Json.JsonValueKind.Array) { var arr=ramEl; int len=arr.GetArrayLength(); st.ram=new byte[len]; int idx=0; foreach(var v in arr.EnumerateArray()){ if(idx>=len) break; st.ram[idx++]=(byte)v.GetByte(); } }
					else if (ramEl.ValueKind==System.Text.Json.JsonValueKind.String) { try { st.ram = ramEl.GetBytesFromBase64(); } catch { st.ram=Array.Empty<byte>(); } }
				}
				if (root.TryGetProperty("cpu", out var cpuEl) && cpuEl.ValueKind==System.Text.Json.JsonValueKind.String) st.cpu = cpuEl.GetString() ?? string.Empty;
				if (root.TryGetProperty("ppu", out var ppuEl) && ppuEl.ValueKind==System.Text.Json.JsonValueKind.String) st.ppu = ppuEl.GetString() ?? string.Empty;
				if (root.TryGetProperty("apu", out var apuEl) && apuEl.ValueKind==System.Text.Json.JsonValueKind.String) st.apu = apuEl.GetString() ?? string.Empty;
				if (root.TryGetProperty("mapper", out var mapEl) && mapEl.ValueKind==System.Text.Json.JsonValueKind.String) st.mapper = mapEl.GetString() ?? string.Empty;
				if (root.TryGetProperty("prgRAM", out var prgEl)) {
					if (prgEl.ValueKind==System.Text.Json.JsonValueKind.Array) { int len=prgEl.GetArrayLength(); st.prgRAM=new byte[len]; int i=0; foreach(var v in prgEl.EnumerateArray()){ if(i>=len) break; st.prgRAM[i++]=(byte)v.GetByte(); } }
					else if (prgEl.ValueKind==System.Text.Json.JsonValueKind.String) { try { st.prgRAM = prgEl.GetBytesFromBase64(); } catch { st.prgRAM=Array.Empty<byte>(); } }
				}
				if (root.TryGetProperty("chrRAM", out var chrEl)) {
					if (chrEl.ValueKind==System.Text.Json.JsonValueKind.Array) { int len=chrEl.GetArrayLength(); st.chrRAM=new byte[len]; int i=0; foreach(var v in chrEl.EnumerateArray()){ if(i>=len) break; st.chrRAM[i++]=(byte)v.GetByte(); } }
					else if (chrEl.ValueKind==System.Text.Json.JsonValueKind.String) { try { st.chrRAM = chrEl.GetBytesFromBase64(); } catch { st.chrRAM=Array.Empty<byte>(); } }
				}
				if (root.TryGetProperty("controllerState", out var csEl)) st.controllerState = (byte)csEl.GetByte();
				if (root.TryGetProperty("controllerShift", out var cshEl)) st.controllerShift = (byte)cshEl.GetByte();
				if (root.TryGetProperty("controllerStrobe", out var cstEl)) st.controllerStrobe = cstEl.GetBoolean();
				if (root.TryGetProperty("openBus", out var obEl)) st.openBus = (byte)obEl.GetByte();
				if (root.TryGetProperty("pendingCpuStallCycles", out var pscEl)) st.pendingCpuStallCycles = pscEl.GetInt32();
				if (root.TryGetProperty("romData", out var romEl)) {
					if (romEl.ValueKind==System.Text.Json.JsonValueKind.Array){ int len=romEl.GetArrayLength(); st.romData=new byte[len]; int i=0; foreach(var v in romEl.EnumerateArray()){ if(i>=len) break; st.romData[i++]=(byte)v.GetByte(); } }
					else if (romEl.ValueKind==System.Text.Json.JsonValueKind.String){ try { st.romData = romEl.GetBytesFromBase64(); } catch { st.romData=Array.Empty<byte>(); } }
				}
				if (root.TryGetProperty("romHash", out var rhEl) && rhEl.ValueKind==System.Text.Json.JsonValueKind.String) st.romHash = rhEl.GetString() ?? string.Empty;
				if (root.TryGetProperty("romName", out var rnM) && rnM.ValueKind==System.Text.Json.JsonValueKind.String) st.romName = rnM.GetString() ?? string.Empty;
				if (root.TryGetProperty("romPath", out var rnP) && rnP.ValueKind==System.Text.Json.JsonValueKind.String) st.romPath = rnP.GetString() ?? string.Empty;
				if (root.TryGetProperty("liveFrame", out var lfP) && lfP.ValueKind==System.Text.Json.JsonValueKind.String) st.liveFrame = lfP.GetString() ?? string.Empty;
				if (root.TryGetProperty("shownFrame", out var sfP) && sfP.ValueKind==System.Text.Json.JsonValueKind.String) st.shownFrame = sfP.GetString() ?? string.Empty;
				if (root.TryGetProperty("mirroring", out var mrP) && mrP.ValueKind==System.Text.Json.JsonValueKind.Number) st.mirroring = mrP.GetInt32();
				if (root.TryGetProperty("apuCore", out var apcEl)) st.apuCore = apcEl.GetInt32();
				if (root.TryGetProperty("cpuCore", out var cpcEl)) st.cpuCore = cpcEl.GetInt32();
				if (root.TryGetProperty("cpuCoreId", out var ccidEl) && ccidEl.ValueKind==System.Text.Json.JsonValueKind.String) st.cpuCoreId = ccidEl.GetString() ?? string.Empty;
				if (root.TryGetProperty("ppuCoreId", out var ppidEl) && ppidEl.ValueKind==System.Text.Json.JsonValueKind.String) st.ppuCoreId = ppidEl.GetString() ?? string.Empty;
				if (root.TryGetProperty("apuCoreId", out var apidEl) && apidEl.ValueKind==System.Text.Json.JsonValueKind.String) st.apuCoreId = apidEl.GetString() ?? string.Empty;
			} catch { st=null; }
			if (st == null) return;
#if BROKENNES_SLIM
			NesEmulator.Systems.SlimLibrary.RequireNes(st.cpuCoreId, st.ppuCoreId, st.apuCoreId);   // a state made on a core this build does not hold is refused by name, not loaded into another core
#endif
			// If ROM data was saved and either no cartridge loaded or ROM differs, rebuild cartridge+bus
			bool needNewCartridge = false;
			if (st.romData != null && st.romData.Length >= 16) {
				if (cartridge == null) needNewCartridge = true;
				else {
					// quick compare by length + maybe hash if provided
					if (cartridge.rom.Length != st.romData.Length) needNewCartridge = true;
					else if (!string.IsNullOrEmpty(st.romHash)) {
						var currentHash = ComputeHash(cartridge.rom);
						if (!string.Equals(currentHash, st.romHash, StringComparison.OrdinalIgnoreCase)) needNewCartridge = true;
					}
				}
			}
			if (needNewCartridge) {
				try {
					if (st.romData == null || st.romData.Length == 0) return; // cannot rebuild without ROM bytes
					cartridge = new Cartridge(st.romData);
					bus = new Bus(cartridge);
#if BROKENNES_SLIM
				busStartCycle = globalCpuCycle;
#endif
					bus.cpu.Reset(); // establish baseline then overwrite with state
				} catch { return; }
			}
			if (bus == null || cartridge == null) return; // still cannot proceed
			resetSequencePending = loadedResetPending; // a power-on / reset state still owes its reset sequence (see SaveState)
			// Always refresh ROM-backed domains from the ROM image to ensure clean PRG/CHR at load
			try { cartridge.RefreshRomDomainsFromRom(); } catch { }
			// Restore fixed-point timing accumulators (fallback to double if new ints absent)
			if (loadedFixedPointTiming || st.extraCycleAcc != 0 || st.overshootCarry != 0)
			{
				extraCycleAccumulator = st.extraCycleAcc;
				overshootCarry = st.overshootCarry;
			}
			else
			{
				// State: interpret positive cycleRemainder as overshoot carry
				overshootCarry = st.cycleRemainder > 0 ? (int)st.cycleRemainder : 0;
				extraCycleAccumulator = 0;
			}
			if (st.hasFrameClock)
			{
				globalCpuCycle = st.globalCpuCycle;
				ntscDotBudget = st.ntscDotBudget; ntscFrameParityToggle = st.ntscFrameParityToggle; ntscWasEnabled = st.ntscWasEnabled;
				precisePpuDebt = st.precisePpuDebt;
				if (bus != null) bus.PreciseCarryDots = st.preciseCarryDots; // dots a late write already ran for the next access
				if (bus != null) bus.DmcDmaPending = st.dmcDmaPending; // a DMC fetch requested at a frame's last access halts at the next read
				// The event scheduler's next-event cycles are relative to the old clock; restoring an
				// earlier cycle count must not leave them stranded in the future.
				nextPpuEventCycle = nextApuEventCycle = nextFrameBoundaryCycle = globalCpuCycle;
			}
			if (st.ram != null && st.ram.Length == bus.ram.Length) Array.Copy(st.ram, bus.ram, st.ram.Length);
			bus.SetOpenBus(st.openBus);
			bus.PendingCpuStallCycles = st.pendingCpuStallCycles;
			// the mirroring first: a mapper that derives it from its registers sets it again just below; one that only sets it on a write (MMC3) keeps this
			if (st.mirroring >= 0 && Enum.IsDefined(typeof(Mirroring), st.mirroring)) { try { cartridge.SetMirroring((Mirroring)st.mirroring); } catch { } }
			// Restore mapper first so CPU/PPU memory fetches align when we set their internals
			if (!string.IsNullOrEmpty(st.mapper)) { try { using var md = System.Text.Json.JsonDocument.Parse(st.mapper); cartridge.mapper.SetMapperState(md.RootElement); } catch { } }
			// A savestate load has just (possibly) rolled the cartridge's flash back to an older
			// state. Block battery autosaves until the game writes flash again, so the rollback
			// cannot be committed over a newer real save. See SuppressBatteryAutosave above.
			SuppressBatteryAutosaveUntilNextFlashWrite();
			if (st.prgRAM.Length == cartridge.prgRAM.Length) Array.Copy(st.prgRAM, cartridge.prgRAM, st.prgRAM.Length);
			if (st.chrRAM.Length == cartridge.chrRAM.Length) Array.Copy(st.chrRAM, cartridge.chrRAM, st.chrRAM.Length);
			// Finally restore CPU/PPU/APU internal state
			// Restore CPU core selection (prefer reflection id if present)
			try {
				if (!string.IsNullOrEmpty(st.cpuCoreId))
				{
					var suffix = CoreRegistry.ExtractSuffix(st.cpuCoreId, "CPU_");
					if(!bus.SetCpuCoreById(suffix)) bus.SetCpuCore((Bus.CpuCore)st.cpuCore);
				}
				else bus.SetCpuCore((Bus.CpuCore)st.cpuCore);
			} catch { }
			try { if (!string.IsNullOrEmpty(st.cpu)) { using var cd = System.Text.Json.JsonDocument.Parse(st.cpu); bus.cpu.SetState(cd.RootElement); } } catch { }
			// Restore PPU core selection (prefer reflection id if present)
			try {
				if (!string.IsNullOrEmpty(st.ppuCoreId)) {
					var suffix = CoreRegistry.ExtractSuffix(st.ppuCoreId, "PPU_");
					if(!bus.SetPpuCoreById(suffix)) bus.SetPpuCore(Bus.PpuCore.CUBE);
				} else {
					// prefer FMC if present (user base preference), else fallback priority
					var preferred = new[]{"FMC","CUBE","NGTV","BFR","FIX"};
					bool set=false; foreach(var id in preferred){ if(bus.SetPpuCoreById(id)){ set=true; break; } }
					if(!set) bus.SetPpuCore(Bus.PpuCore.FMC);
				}
			} catch { }
			try { if (!string.IsNullOrEmpty(st.ppu)) { using var pd = System.Text.Json.JsonDocument.Parse(st.ppu); bus.ppu.SetState(pd.RootElement); } } catch { }
			try { bus.ppu?.ClearBuffers(); } catch { }
			// Restore APU selection before applying APU-specific state (prefer reflection id)
			try {
				if (!string.IsNullOrEmpty(st.apuCoreId))
				{
					var suffix = CoreRegistry.ExtractSuffix(st.apuCoreId, "APU_");
					if(!bus.SetApuCoreById(suffix)) {
						var core = (Bus.ApuCore)st.apuCore; bus.SetApuCore(core);
					}
				}
				else {
					var core = (Bus.ApuCore)st.apuCore; bus.SetApuCore(core);
				}
			} catch {
				// Back-compat: if no apuCoreId nor apuCore usable, attempt to infer from boolean if present
				try {
					using var doc2 = System.Text.Json.JsonDocument.Parse(json);
					if (doc2.RootElement.TryGetProperty("famicloneMode", out var fmEl))
					{
						bool fm = fmEl.GetBoolean();
						bus.SetApuCore(fm ? Bus.ApuCore.Jank : Bus.ApuCore.Modern);
					}
				} catch { }
			}
			try { if (!string.IsNullOrEmpty(st.apu)) { using var ad = System.Text.Json.JsonDocument.Parse(st.apu); bus.ActiveAPU.SetState(ad.RootElement); } } catch { }
			// The bus's register latch (what a live APU core swap replays into the incoming core) is not in the state: left as it was, a swap after
			// the load replayed the registers of the moment before it (a $4015 = 0 written after the save silenced the game for good on the next swap,
			// found by Workshop --apu-sweep). Rebuilt here from the restored APU: its registers as writes, the key registers only for channels still sounding.
			try { if ((bus.ActiveAPU as APU_FIX ?? (bus.ActiveAPU as IFrontedApu)?.Front as APU_FIX) is { } fixFamily) RebuildApuLatch(fixFamily.SoundRegisterReplay()); } catch { }
			// Drop any queued audio/pacing so playback restarts cleanly after state load
			try { bus.ActiveAPU?.ClearAudioBuffers(); } catch { }
			// Restore controller
			bus.input.DebugSetState(st.controllerState, st.controllerShift, st.controllerStrobe);
			Butcher?.NoteStateLoaded();
			crashed = false; crashInfo = string.Empty; crashKind = CrashKind.Generic;   // the loaded machine had not crashed: a state is how a crash (a bent CPU running into a bad opcode) is undone
			try
			{
				// last: a core's SetState may have reallocated its target. With the frame in progress restored, the loaded machine's
				// next frame is exactly the original's, so it is presented as usual (waiting for a whole frame showed the old picture
				// one frame too long: the Krion Conquest reload drift).
				// Only the NES's own picture chips: a bridged one (another console's chip) redraws from its own machine after a load,
				// so it keeps waiting for a whole frame (fuzz seed 313102, ppu=WMSS). A foreign CPU (seed 313194, cpu=SNES ppu=FIX) waits too.
				if (st.liveFrame.Length > 0 && bus.ppu != null && UnpackFrame(st.liveFrame, bus.ppu.GetFrameBuffer()) && bus.ppu is PPU_FIX && bus.cpu is CPU_FIX) awaitingFrameStart = false;
			} catch { }
			try
			{
				if (st.shownFrame.Length > 0 && bus.ppu != null)
				{
					var live = bus.ppu.GetFrameBuffer();
					if (presentedFrame == null || presentedFrame.Length != live.Length) presentedFrame = new byte[live.Length];
					UnpackFrame(st.shownFrame, presentedFrame); presentedValid = true;
				}
				else if (st.liveFrame.Length > 0) presentedValid = false;   // the state had nothing on show yet: neither does the reloaded machine
			} catch { }
			if (bus.Lazy.PrgPages) bus.RefreshPrgPages();   // NESLAZY_PRGPAGES: the loaded bank registers
			if (bus != null) bus.ChrMapSeq++;   // NES-LAZY t005: the PPU's CHR / nametable page table is rebuilt for the loaded mapper
			StateLoaded?.Invoke();
			#if DIAG_LOG
			try {
				var activeCpuId = bus.cpu?.GetType().Name ?? "";
				var activePpuId = bus.ppu?.GetType().Name ?? "";
				var activeApuId = bus.ActiveAPU?.GetType().Name ?? "";
				Console.WriteLine($"[LoadState] SavedCoreIds CPU={st.cpuCoreId} PPU={st.ppuCoreId} APU={st.apuCoreId} | Active CPU={activeCpuId} PPU={activePpuId} APU={activeApuId}");
			} catch {}
			#endif
			#if DIAG_LOG
			var regsDbg2 = (bus.cpu as ICPU)?.GetRegisters();
			Console.WriteLine($"[LoadState] Restored PC={(regsDbg2?.PC ?? 0):X4} A={(regsDbg2?.A ?? 0):X2} X={(regsDbg2?.X ?? 0):X2} Y={(regsDbg2?.Y ?? 0):X2} SP={(regsDbg2?.SP ?? 0):X4} status={(regsDbg2?.P ?? 0):X2}");
			#endif
		}

		/// <summary>The ROM file the last <see cref="LoadROM"/> was given (the same array, not a copy), and how many loads this NES has had: the apps'
		/// bug capture (BrokenDev D6) keeps the ROM in its bundle and starts its history again at each load.</summary>
		public byte[]? RomFile { get; private set; }
		public int RomLoads { get; private set; }

		public void LoadROM(byte[] romData)
		{
			RomFile = romData; RomLoads++;
			InvalidatePresentedFrame();
			try {
				// Preserve the APU core suffix so we don't
				// collapse custom selections (e.g., SPD, WF, MNES) back to FMC when a new game loads.
				string prevApuTypeName = bus?.ActiveAPU?.GetType().Name ?? string.Empty; // e.g. "APU_SPD"
				string prevApuSuffix = string.Empty;
				if (!string.IsNullOrEmpty(prevApuTypeName)) {
					try { prevApuSuffix = CoreRegistry.ExtractSuffix(prevApuTypeName, "APU_"); } catch { prevApuSuffix = string.Empty; }
				}
				// Also capture enum bucket as fallback (Modern/Jank/QuickNes)
				var prevApuEnum = bus?.GetActiveApuCore() ?? Bus.ApuCore.Jank;
				cartridge = new Cartridge(romData);
				bus = new Bus(cartridge);
#if BROKENNES_SLIM
				busStartCycle = globalCpuCycle;
#endif
				if (string.IsNullOrEmpty(RomName)) RomName = "(ROM)"; // fallback label if UI doesn't set
				// Perform hard reset (recreates core triad and clears latches)
				bus.HardResetAPUs();
				// Attempt to restore the suffix first; if unavailable fall back to enum bucket
				bool restored = false;
				if (!string.IsNullOrEmpty(prevApuSuffix)) {
					try { restored = bus.SetApuCoreById(prevApuSuffix); } catch { restored = false; }
				}
				if (!restored) {
					try { bus.SetApuCore(prevApuEnum); } catch { }
				}
				try { bus.ppu?.ClearBuffers(); } catch { }
				bus.cpu.Reset();
				resetSequencePending = true;
				// Apply current crash behavior to fresh CPU instance
				bus.cpu.IgnoreInvalidOpcodes = crashBehavior == CrashBehavior.IgnoreErrors;
				crashed = false; crashInfo = string.Empty; crashKind = CrashKind.Generic;
			}
			catch (Cartridge.UnsupportedMapperException ume) {
				// Force crash screen even if ignoring errors
				crashed = true;
				crashInfo = $"Mapper {ume.MapperId} ({ume.MapperName}) is not supported";
				crashKind = CrashKind.UnsupportedMapper;
				RenderCrashScreen();
			}
		}

		// ===================================================================== Butchering mode (corruption/Butcher.cs)
		/// <summary>Null = Butchering mode never used on this NES. Set through <see cref="ApplyButcher"/>.</summary>
		public Butcher? Butcher { get; private set; }
    private bool butcherRush;   // Butchering mode's clock rush: the frame being run twice

		/// <summary>Takes the panel's controls. The hooks attach at the next frame start and detach once nothing is on.</summary>
		public void ApplyButcher(ButcherSettings settings)
		{
			var b = Butcher ?? new Butcher();
			b.Apply(settings, cartridge?.ChrChipSize ?? 0);
			Butcher = b;
		}

		/// <summary>What this cartridge and these cores let Butchering mode reach (the panel greys out the rest).</summary>
		public ButcherReach GetButcherReach()
		{
			var ppu = bus?.ppu;
			bool cart = cartridge?.mapper != null && cartridge.ChrChipSize > 0 && cartridge.mapper.TryPpuToChrIndex(0, out _);
			bool dma = ppu != null && ppu is not PPU_EXE && ppu is not PPU_IMG;
			return new ButcherReach(
				PpuCore: ppu?.CoreName ?? "",
				ConsolePins: ppu is PPU_FIX or PPU_BFR or PPU_CUBE or PPU_CUBEX or PPU_EIL or PPU_FMC or PPU_LOW or PPU_LQ or PPU_SPD or PPU_ULQ,
				ConsolePinsPartial: ppu is PPU_EIL or PPU_SPD,
				CartPins: cart,
				CartAddressLines: cartridge != null ? NesEmulator.Butcher.AddressLinesFor(cartridge.ChrChipSize) : 0,
				ChrIsRam: cartridge != null && cartridge.chrBanks == 0,
				Mapper: cartridge?.mapperID ?? -1,
				SpritesDma: dma,
				Sprites2004: ppu is not null and not PPU_EXE and not PPU_IMG,
				Sound: bus != null,
				Bands: ppu is not null and not PPU_EXE and not PPU_IMG,
				Ram: bus?.ram != null)
			{ CpuPins = true, Cic = true, VramRot = (cartridge != null && cartridge.chrBanks == 0) || ppu is PPU_FIX, BandKinds = ppu is PPU_FIX ? new[] { "shift", "slip", "patternSwap", "nametableSwap", "bgOff", "spritesOff", "spriteHeight", "bend" }
				: new[] { "patternSwap", "bgOff", "spritesOff", "spriteHeight" } };   // the other cores do not fetch line by line where a bend band could land
		}

		private void ButcherFrame()
		{
			var b = Butcher;
			if (b != null)
			{
				b.AttachRam(bus!.ram);
				b.GhostNmiLine = () => bus.cpu.RequestNMI(); b.HoldIrqLine = l => bus.cpu.RequestIRQ(l); b.IrqLineInState = true;
				b.AttachVram(cartridge != null && cartridge.chrBanks == 0 && cartridge.chrRAM.Length > 0 ? cartridge.chrRAM : (bus.ppu as PPU_FIX)?.ButcherVram);
				b.FrameStart(bus!.ButcherApuWrite);
			}
			if (b == null || b.Idle) { bus!.ButcherMaskRam(false); bus!.Butcher = null; if (cartridge != null) cartridge.Butcher = null; return; }
			bus!.Butcher = b;
			bus.ButcherMaskRam(b.RamBusFaults != null);
			if (cartridge != null) { cartridge.Butcher = b.Cart != null ? b : null; if (bus.cartridge != null && !ReferenceEquals(bus.cartridge, cartridge)) bus.cartridge.Butcher = cartridge.Butcher; }
		}

		public void RunFrame()
		{
			if (bus == null || crashed) return;
			if (Butcher != null || bus.Butcher != null) ButcherFrame(); if (Butcher?.TakeReset() == true) Reset(); if (Butcher is { ClockStallNow: true }) return; if (Butcher is { ClockRushNow: true } && !butcherRush) { butcherRush = true; try { RunFrame(); } finally { butcherRush = false; } }

			// --- Targeted Imagine: reset per-frame capture buffer and apply target configuration ---
			if (bus.ppu is PPU_IMG imgPpu)
			{
				ApplyImagineTargetConfig();
				if (_imagineTargetConfig != null && _imagineTargetConfig.Enabled)
				{
					imgPpu.ResetFrameCaptures();
					_imagineCaptureBuffer.Clear();
				}
			}
			
			// --- Atomic snapshot capture at frame boundary (before any CPU cycles execute) ---
			if (_snapshotRequested)
			{
				_snapshotRequested = false;
				try
				{
					// All subsystems are at frame boundary - safe to capture atomically
					string snapshot = SaveState();
					if (_snapshotCallback != null)
					{
						_snapshotCallback(snapshot);
						_snapshotCallback = null; // one-shot callback
					}
					else
					{
						_pendingSnapshot = snapshot; // stage for polling retrieval
					}
				}
				catch (Exception ex)
				{
					Console.WriteLine($"[NES] Atomic snapshot failed: {ex.Message}");
					_snapshotCallback = null;
				}
			}
			
			framesExecutedTotal++;
			// Snapshot PC at frame start for simple freeze detection
			ushort frameStartPc = 0; try { frameStartPc = bus!.cpu!.GetRegisters().PC; } catch { frameStartPc = 0; }
			// Prep enhanced freeze sampling when ImagineFix is enabled
			if (crashBehavior == CrashBehavior.ImagineFix)
			{
				try { bus!.ResetInstrumentation(); } catch { }
				_framePcMin = 0xFFFF; _framePcMax = 0x0000; _framePcSamples = 0; _frameIdleLoopSeen = false;
			}
			// Compute target cycles for this frame using integer fixed-point method.
			// Base cycles plus an extra cycle on frames where accumulator crosses denominator.
			int targetCycles;
			if (bus!.SpeedConfig.NtscAccurateFrameRate)
			{
				// Re-baseline the budget whenever the correction is switched ON mid-session.
				//
				// ntscDotBudget only advances inside this branch, but globalCpuCycle advances on
				// every frame regardless, and nothing ever reconciled the two. Run with the
				// correction off for a while and globalCpuCycle races ahead of a budget that has
				// been standing still; switch it back on and
				//     targetCycles = ntscDotBudget / 3 - globalCpuCycle
				// comes out NEGATIVE, so no CPU cycles execute at all. The machine then appears
				// frozen - the framebuffer is bit-identical frame after frame - until the debt
				// drains at one frame per frame. Measured: ~120 frames with it off bought 119
				// frozen frames afterwards, so ten minutes off would mean a ten-minute freeze.
				//
				// Anchoring the budget to where the machine actually is makes the correction safe
				// to toggle in both directions at any time. This is a no-op for anything that has
				// the flag on from frame 0 - globalCpuCycle is 0 there, which is already the
				// field's initial value - so traces, TAS replay and the golden suite are untouched.
				if (!ntscWasEnabled) ntscDotBudget = globalCpuCycle * 3;
				ntscWasEnabled = true;
				ntscDotBudget += ntscFrameParityToggle ? 89341 : 89342;
				ntscFrameParityToggle = !ntscFrameParityToggle;
				targetCycles = (int)(ntscDotBudget / 3 - globalCpuCycle);
			}
			else
			{
				// Falling edge. The budget stops advancing here while globalCpuCycle does not, so
				// the next rising edge MUST re-anchor - see the re-baseline above.
				ntscWasEnabled = false;
				targetCycles = BaseCyclesPerFrame;
				extraCycleAccumulator += ExtraCyclesNumerator; // accumulate fractional part (33 per frame)
				if (extraCycleAccumulator >= ExtraCyclesDenominator) { targetCycles++; extraCycleAccumulator -= ExtraCyclesDenominator; }
			}
			// Apply any overshoot carry from last frame (can reduce target this frame)
			if (overshootCarry > 0) {
				if (overshootCarry >= targetCycles) {
					// Edge case: overshoot larger than base frame; clamp to leave minimum work
					overshootCarry -= targetCycles;
					return; // skip running CPU this frame; leftover overshoot still pending
				}
				targetCycles -= overshootCarry; overshootCarry = 0;
			}
			int executed = 0; // cycles executed this frame (relative)
			var dbg = DebugHook; // the debugger (Windows/NesEmulator/debug): null when none is armed, one test per instruction
			long frameEndCycle = globalCpuCycle + targetCycles; // absolute cycle where this frame ends
			nextFrameBoundaryCycle = frameEndCycle; // update per-frame boundary
			bus!.PpuCaughtUpPerInstruction = false; // set below by the paths that guarantee it
			bus!.PreciseSteppingActive = false;
			bus!.MarkInstructionStart(-1); // unknown until a path below marks each instruction (the event scheduler never does)
			if (EnableEventScheduler)
			{
				// --- Event-driven path (Feature flag gated) ---
				// Ensure first PPU event is scheduled (scanline end) if not already or stale
				if (nextPpuEventCycle <= globalCpuCycle) ScheduleNextPpuScanline();
				if (nextApuEventCycle <= globalCpuCycle) ScheduleNextApuEvent();
				// Disable inline interrupt polling to rely on boundary servicing
				try { (bus!.cpu as CPU_LOW)!.InlineInterruptChecks = false; } catch {}
				try {
					while (globalCpuCycle < frameEndCycle)
					{
						long next = frameEndCycle;
						if (nextPpuEventCycle > globalCpuCycle && nextPpuEventCycle < next) next = nextPpuEventCycle;
						if (nextApuEventCycle > globalCpuCycle && nextApuEventCycle < next) next = nextApuEventCycle;
						if (nextIrqCycle > globalCpuCycle && nextIrqCycle < next) next = nextIrqCycle;
						long remaining = next - globalCpuCycle;
						int batchCpu = 0;
						// Execute instructions until we reach or exceed the next event boundary
						while (batchCpu < remaining)
						{
							dbg?.BeforeInstruction(globalCpuCycle + batchCpu);
							int cpuCycles = bus!.cpu.ExecuteInstruction();
							batchCpu += cpuCycles;
							executed += cpuCycles;
							// Safety: prevent huge single batches if a very long instruction sequence occurs (unlikely)
							if (batchCpu >= ConfigMaxEventLoopInstructionBurstCycles) break;
						}
						// Service pending interrupts at boundary (adds their cycles to batch before flush)
							int irqCycles = (bus!.cpu as CPU_LOW)!.ServicePendingInterrupts();
						if (irqCycles > 0) { batchCpu += irqCycles; executed += irqCycles; }
						FlushBatch(batchCpu);
						// Process PPU scanline event if reached
						if (globalCpuCycle >= nextPpuEventCycle) ScheduleNextPpuScanline();
						if (globalCpuCycle >= nextApuEventCycle) ScheduleNextApuEvent();
						if (globalCpuCycle >= nextIrqCycle) { nextIrqCycle = long.MaxValue; } // simple one-shot until real scheduling
					}
				}
				catch (Exception ex) when (ex.GetType().Name == "CpuCrashException") { HandleCpuCrash(ex); return; }
			}
			else
			{
				// --- Batch heuristic path (current default) ---
				int batchCpu = 0;
				if (nextPpuEventCycle < globalCpuCycle) nextPpuEventCycle = globalCpuCycle; // keep monotonic (placeholder)
				try {
					// Under NtscAccurateFrameRate, flush after every single instruction instead of
					// batching ~24 cycles between PPU/APU catch-ups. Originally tried as a blunt
					// stand-in for a narrower "catch up only on a $2002/$2004 register read" fix (that
					// needs NES.cs's batch-cycle counter exposed to Bus.cs, plumbing that doesn't exist
					// yet) hypothesized to close SMB1's frame-177 WORLD-1-1-banner desync - see
					// project_fceux_movie_parity memory. Verified it does NOT: the frame-177 RAM
					// divergence onset (diff=193 bytes) is bit-for-bit unchanged with this on, so
					// stale-PPU-read-on-batch-boundary is not SMB1's actual root cause. Kept anyway
					// because it independently and reproducibly fixes a real crash: Joe & Mac (3149M.fm2)
					// hits an illegal JAM opcode at frame 326 under default batching and completes all
					// 23471 frames clean with this on. ~415fps throughput measured (Joe & Mac, full
					// movie) - comfortably above real-time, opt-in only for movie replay/export.
					//
					// PPU_FIX gets the same per-instruction flush unconditionally. It is the accuracy
					// core, and batching up to ~24 cycles leaves both halves of a raster effect late:
					// the PPU raises an IRQ or sprite-0 hit up to 72 dots after hardware, and the
					// handler's register writes then land that much late too. Zelda II's title split
					// ended up past the dot-256 Y increment (lower half 3 rows low), and catching up
					// only on register access is not enough on its own - SMB3's MMC3 IRQ is still
					// noticed a batch late, which put its status-bar split on the wrong line. Every
					// other PPU core keeps the batched timing its goldens were recorded against.
					// A batched CPU (CPU_BAT_*: a whole scanline per ExecuteInstruction) must be flushed in one lump,
					// or the precise window would catch the PPU up on every bus access and erase its timing.
					bool batchedCpu = bus!.cpu is IBatchedCpu;
					bool perInstruction = !batchedCpu && (bus!.SpeedConfig.NtscAccurateFrameRate || bus!.ppu is IPpuFixTiming);
					int dynamicThreshold = perInstruction || batchedCpu ? 1 : ConfigBatchCycleThreshold;
					int adaptiveAccumulator = 0;
					// Null unless the active APU can predict its DMC fetches (only APU_FIX does),
					// which is what keeps every other core on the untouched batched path.
					var dmcSchedulable = batchedCpu ? null : bus!.GetDmcSchedulable();
					// Cycle-accurate CPU->PPU interleave; see SpeedConfig.CpuCyclePrecisePpu. Opt-in for
					// every other PPU core; always on for PPU_FIX, the accuracy core, whose per-dot
					// renderer only pays off if a register write lands on the right dot. Catching the
					// PPU up once per instruction instead put writes at the instruction's START - up
					// to ~20 dots early - and certification against Mesen showed it: Kirby and Metroid
					// matched in precise timing but not in default. Costs 15-21% over per-instruction.
					// Hoisted out of the loop because it cannot change mid-frame and this is the
					// hot loop: with it off the only cost is this one local read.
					bool precisePpu = !batchedCpu && (bus!.SpeedConfig.CpuCyclePrecisePpu || bus!.ppu is IPpuFixTiming);
					bus!.PpuCaughtUpPerInstruction = perInstruction || precisePpu;
					bus!.PreciseSteppingActive = precisePpu;
					// The 6502 spends 8 cycles on its reset sequence before the first opcode fetch, and the
					// PPU and APU run through them. Skipping them left PPU_FIX a whole cycle (3 dots) out of
					// phase with Mesen 2.1.1 for the rest of the run - after games re-sync on vblank the
					// remainder shifted every raster split and interrupt landing. FIX cores only.
					if (resetSequencePending)
					{
						resetSequencePending = false;
						if (bus!.cpu is CPU_FIX && bus!.ppu is IPpuFixTiming) FlushBatch(ResetSequenceCycles);
					}
					// NES-LAZY t001 (NESLAZY_LOOP, off by default): the per-instruction FlushBatch(0) reduced to what it does when nothing is owed.
					CPU_FIX? lazyFixCpu = precisePpu && bus!.Lazy.Loop && bus!.ZeroFlushIsTrivial ? (CPU_FIX)bus!.cpu! : null;
					// VR sprint (NESLAZY_PPUDEBT): the same loop with the PPU's dots owed; it returns when the frame is done or the machine is no longer one the debt is exact for.
					if (lazyFixCpu != null && dbg == null) RunLazyInstructions(frameEndCycle, ref executed);
					while (globalCpuCycle < frameEndCycle)
					{
						for (int i = 0; i < ConfigMaxInstructionsPerBatch && globalCpuCycle < frameEndCycle; i++)
						{
							if (precisePpu)
							{
								// Every instruction runs inside the precise window, so PPU and APU
								// advance one CPU cycle per bus access DURING the instruction rather
								// than in one lump after it. This is the same machinery the DMC
								// predictive split below uses; the difference is only that it is
								// armed unconditionally, which makes the DMC prediction redundant.
								dbg?.BeforeInstruction(globalCpuCycle);
								bus!.MarkInstructionStart(globalCpuCycle);
								if (InstructionTracer.Enabled && bus!.ppu is IPpuFixTiming tracedPpu) { InstructionTracer.NotePpuPosition(tracedPpu.ProbeScanline, tracedPpu.ProbeDot); InstructionTracer.NotePpuScroll(tracedPpu.ProbeV, tracedPpu.ProbeFineX); }
								bus!.BeginPreciseWindow();
								int preciseInstrCycles = bus!.cpu!.ExecuteInstruction();
								var (accessCycles, stallCycles) = bus!.EndPreciseWindow();
								globalCpuCycle += accessCycles + stallCycles;
								// Cycles the instruction spent that no bus access accounted for.
								// CPU_FIX does not touch the bus on literally every cycle (an
								// implied 2-cycle op fetches once where hardware fetches twice), so
								// this is normally positive and gets flushed to keep the aggregate
								// budget exact. It can also go NEGATIVE - a modelled dummy access
								// can outnumber the opcode's cycle count - and simply dropping that
								// case would let the PPU run permanently ahead of the CPU, one or
								// two cycles per occurrence, which is the very error this mode
								// exists to remove. So an overshoot is carried as a debt and paid
								// out of the next instructions' flushes instead.
								int owed = preciseInstrCycles - accessCycles;
								if (owed > 0 && precisePpuDebt > 0)
								{
									int pay = owed < precisePpuDebt ? owed : precisePpuDebt;
									precisePpuDebt -= pay; owed -= pay;
								}
								else if (owed < 0) { precisePpuDebt += -owed; owed = 0; }
								// Run those cycles one by one as the dummy reads they are (a pending DMC DMA
								// halts on one - see Bus.RunInstructionTail), then flush only pending stalls.
								if (owed > 0) { globalCpuCycle += bus!.RunInstructionTail(owed); owed = 0; }
								// Called even for owed == 0: FlushBatch is also what drains a
								// pending OAM DMA stall, and deferring that to the next instruction
								// that happens to owe a cycle would put the 513-cycle stall in the
								// wrong place.
								if (lazyFixCpu != null && bus!.PendingCpuStallCycles == 0 && crashBehavior != CrashBehavior.ImagineFix)
								{
									// FlushBatch(0) here would be: no stall, PPU_FIX.Step(0) (its held-MMC3 release test only), APU_FIX.Step(0) (returns),
									// MMC5Audio.Step(0) (empty loop), no clocked mapper, the counter, NotePpuProgress, globalCpuCycle += 0.
									if (lazyFixCpu.Mmc3IrqHeld && bus!.cartridge.mapper is Mapper4 { IrqLine: false }) lazyFixCpu.ReleaseMmc3Irq();
									bus!.CountBatchFlush();
									NotePpuProgress();
								}
								else FlushBatch(owed);
								globalCpuCycle += bus!.RunPendingOamDma();
								// Deliberately the instruction's own cycle count, exactly as the
								// batched path below does - NOT the globalCpuCycle delta, which also
								// contains DMA stall cycles. `executed` feeds overshootCarry, which
								// shortens the next frame; counting stalls here made every frame
								// with an OAM DMA end a few cycles early and walked the RunFrame
								// boundary out of the pre-render line and into scanline 0, which
								// silently re-indexes every frame the trace harness samples.
								executed += preciseInstrCycles;
								continue;
							}
							// Predictive DMA split: the APU is `batchCpu` cycles behind the CPU, so a
							// fetch reported as `untilDma` cycles away is already in the CPU's past once
							// untilDma <= batchCpu. Catch the APU up to exactly that point and run the
							// next instruction cycle-by-cycle, so the fetch's bus read and stall land on
							// their real cycle instead of at the next batch boundary. Cheap because it
							// only triggers when a fetch is genuinely within reach - see Bus.PreciseTick.
							if (dmcSchedulable != null)
							{
								int untilDma = dmcSchedulable.CyclesUntilDmcFetch();
								if (untilDma <= batchCpu + MaxInstructionCycles)
								{
									if (batchCpu > 0) { FlushBatch(batchCpu); batchCpu = 0; adaptiveAccumulator = 0; }
									dbg?.BeforeInstruction(globalCpuCycle);
									bus!.MarkInstructionStart(globalCpuCycle);
									bus!.BeginPreciseWindow();
									int preciseCycles = bus!.cpu!.ExecuteInstruction();
									var (accessCycles, stallCycles) = bus!.EndPreciseWindow();
									// The window already advanced PPU/APU by accessCycles + stallCycles,
									// so globalCpuCycle (which FlushBatch keeps level with them) owes the
									// same. CPU_FIX doesn't touch the bus on literally every cycle
									// (implied 2-cycle ops fetch once), so flush whatever the instruction
									// spent beyond its accesses to keep the aggregate budget exact.
									globalCpuCycle += accessCycles + stallCycles;
									int residual = preciseCycles - accessCycles;
									if (residual > 0) FlushBatch(residual);
									// Stall cycles are real elapsed time the CPU spent halted, so they
									// count against the frame budget on top of the instruction's own.
									executed += preciseCycles + stallCycles;
									continue;
								}
							}
							dbg?.BeforeInstruction(globalCpuCycle + batchCpu);
							bus!.MarkInstructionStart(globalCpuCycle + batchCpu); // batchCpu = cycles already run but not yet flushed
							int cpuCycles = bus!.cpu!.ExecuteInstruction();
							executed += cpuCycles;
							batchCpu += cpuCycles;
							adaptiveAccumulator += cpuCycles;
							if (batchCpu >= dynamicThreshold)
							{
								FlushBatch(batchCpu);
								batchCpu = 0;
								if (bus.SpeedConfig.CpuAdaptiveBatching && !perInstruction && !batchedCpu)
								{
									// Simple proportional adjustment: if actual batch overshoots target, reduce threshold; if undershoots, increase.
									int target = bus!.SpeedConfig.CpuAdaptiveBatchTargetCycles;
									if (adaptiveAccumulator > 0)
									{
										if (adaptiveAccumulator > target + 4 && dynamicThreshold > bus.SpeedConfig.CpuAdaptiveBatchMinCycles) dynamicThreshold -= 2;
										else if (adaptiveAccumulator < target - 4 && dynamicThreshold < bus.SpeedConfig.CpuAdaptiveBatchMaxCycles) dynamicThreshold += 2;
									}
									adaptiveAccumulator = 0;
								}
							}
						}
						if (batchCpu > 0 && (globalCpuCycle + batchCpu >= frameEndCycle || (frameEndCycle - (globalCpuCycle + batchCpu)) <= ConfigMinRemainingFlushGuard))
						{
							FlushBatch(batchCpu);
							batchCpu = 0;
						}
					}
				}
				catch (Exception ex) when (ex.GetType().Name == "CpuCrashException") { HandleCpuCrash(ex); return; }
			}
			// (Exceptions already handled within each scheduling branch)
			// If we executed beyond the frame target (shouldn't with frameEndCycle guard) track overshoot for compatibility
			if (executed > targetCycles) overshootCarry = executed - targetCycles; else overshootCarry = 0;
			// True up the PPU's absolute dot position against ntscDotBudget - see the field's doc
			// comment for why this remainder (always 0-2 dots) can't be absorbed by CPU-cycle
			// stepping alone. A negative delta (CPU overshoot pushed globalCpuCycle*3 past budget)
			// needs no action - it isn't undoable, and the next frame's strictly-increasing budget
			// naturally reconciles against the also-strictly-increasing globalCpuCycle*3.
			// Not for PPU_FIX: it drops the odd-frame pre-render dot itself, so it gets its frame
			// length right at exactly 3 dots per CPU cycle. Stepping it here as well would push it
			// ahead of the CPU by the remainder every frame, never to be credited back, and vblank
			// would land at a wandering CPU cycle (measured against Mesen as NMI-to-NMI periods
			// jittering +/-2 cycles, which reshuffles any RNG stirred in an idle loop - Lifeforce).
			if (bus!.SpeedConfig.NtscAccurateFrameRate && !crashed && bus!.ppu is not IPpuFixTiming)
			{
				long dotDelta = ntscDotBudget - globalCpuCycle * 3;
				if (dotDelta > 0) bus!.ppu!.Step((int)dotDelta);
			}
			// The true-up above can itself carry the PPU over the end of the picture.
			NotePpuProgress();
			// Always update frame buffer (no frameskip) for smoother perceived motion - unless a
			// completed frame was already finished and presented during this run (see NotePpuProgress).
			if (!crashed && !presentedThisRun) bus!.ppu!.UpdateFrameBuffer();
			presentedThisRun = false;
			InstructionTracer.OnFrameComplete();

			// === Targeted Imagine: apply captures if any were collected ===
			if (_imagineTargetConfig != null && _imagineTargetConfig.Enabled && _imagineCaptureBuffer.Count > 0 && ImagineTargetedShot != null)
			{
				var selectedCapture = SelectCaptureFromBuffer(_imagineCaptureBuffer);
				LastImagineCapture = selectedCapture;
				try { ImagineTargetedShot(selectedCapture.PC, selectedCapture); } catch { }
				_imagineCaptureBuffer.Clear();
			}

			// Freeze detection (Imagine Fix mode only)
			if (crashBehavior == CrashBehavior.ImagineFix && !crashed)
			{
				ushort frameEndPc = 0; try { frameEndPc = bus!.cpu!.GetRegisters().PC; } catch { }
				// Heuristic A: exact same PC across frames
				bool samePcThisFrame = (frameEndPc == frameStartPc && frameEndPc != 0);
				if (samePcThisFrame) { _samePcFrames++; }
				else { _samePcFrames = 0; _lastPcForFreeze = frameEndPc; _freezeShotArmed = true; _framesSinceLastFreezeShot = int.MaxValue; }

				// Heuristic B: tiny PC window within the frame + very low write activity or idle-loop flag
				bool tinyWindowThisFrame = false, lowWritesThisFrame = false;
				try {
					int window = (_framePcMax >= _framePcMin) ? (_framePcMax - _framePcMin) : int.MaxValue;
					tinyWindowThisFrame = (_framePcSamples >= MinPcSamplesPerFrame) && (window <= PcWindowBytesThreshold);
					var instr = bus!.GetInstrumentation();
					lowWritesThisFrame = instr.Writes <= LowWriteThreshold;
				} catch { }
				bool windowFreezeThisFrame = tinyWindowThisFrame && (lowWritesThisFrame || _frameIdleLoopSeen);
				if (windowFreezeThisFrame) _tinyWindowFrames++; else _tinyWindowFrames = 0;

				bool trigger = (_samePcFrames >= _freezeThresholdFrames) || (_tinyWindowFrames >= _freezeWindowThresholdFrames) || (_frameIdleLoopSeen && _idleLoopStuckFrames >= IdleLoopStuckThresholdFrames);
				// Allow stubborn retries: when enabled, fire on cooldown while still frozen; otherwise one-shot until progress.
				bool canFire = _freezeShotArmed || (stubbornFixEnabled && _framesSinceLastFreezeShot >= _freezeRetryCooldownFrames);
				if (trigger && canFire)
				{
					_freezeShotArmed = false; // disarm one-shot; cooldown path will handle periodic retries when enabled
					if (stubbornFixEnabled) _framesSinceLastFreezeShot = 0;
					try { ImagineShot?.Invoke(frameEndPc); } catch { }
				}
				// Track idle-loop persistence across frames
				_idleLoopStuckFrames = _frameIdleLoopSeen ? (_idleLoopStuckFrames + 1) : 0;
				// Advance cooldown counter each frame (only relevant when stubborn is enabled)
				if (stubbornFixEnabled && _framesSinceLastFreezeShot < int.MaxValue) _framesSinceLastFreezeShot++;
			}
		}

		// --- Batch scheduler configuration ---
		// Maximum instructions to execute before forcing a flush even if cycle threshold not reached.
		private const int ConfigMaxInstructionsPerBatch = 32;
		// Cycle threshold: once accumulated CPU cycles exceed this, we flush to PPU/APU.
		private const int ConfigBatchCycleThreshold = 24; // allows combining several short (2-3 cycle) ops
		// Worst-case cycles a single 6502 instruction (or interrupt sequence) can take. Used as the
		// look-ahead margin for the precise-DMA window: a fetch this close could land inside the
		// instruction we're about to run, so that instruction has to run cycle-by-cycle.
		private const int MaxInstructionCycles = 8;
		// If remaining cycles to frame end are below this guard after a loop, flush leftover to keep timing bounded.
		private const int ConfigMinRemainingFlushGuard = 16;
		// Limit for a single event-loop CPU instruction burst to avoid extremely large batches when events are sparse.
		private const int ConfigMaxEventLoopInstructionBurstCycles = 1024; // conservative; tuned later
		// Global absolute CPU cycle counter (monotonic across frames) for upcoming event scheduler.
		private long globalCpuCycle = 0;
		// Event scheduler fields (will be populated by PPU/APU once they provide event times)
		private long nextPpuEventCycle = 0;
		private long nextApuEventCycle = 0;
		private long nextIrqCycle = long.MaxValue;
		private long nextFrameBoundaryCycle = 0;
		// Feature flag to toggle event loop
		public bool EnableEventScheduler { get; set; } = false;
		// PPU scanline scheduling pattern (114,114,113) CPU cycles approximates 341 PPU cycles per scanline (341/3=113.667)
		private static readonly int[] PpuScanlineCpuPattern = new int[]{114,114,113};
		private int ppuScanlinePatternIndex = 0;
		private void ScheduleNextPpuScanline()
		{
			int delta = PpuScanlineCpuPattern[ppuScanlinePatternIndex];
			ppuScanlinePatternIndex++; if (ppuScanlinePatternIndex >= PpuScanlineCpuPattern.Length) ppuScanlinePatternIndex = 0;
			nextPpuEventCycle = globalCpuCycle + delta;
		}

		// APU event scheduling (placeholder granularity: every 1 CPU cycle batch up to small quantum)
		// Future: expose fine-grained events (frame sequencer, DMC IRQ) from active APU core.
		private const int ApuEventQuantum = 64; // re-schedule APU mixing/check every 64 CPU cycles
		private void ScheduleNextApuEvent()
		{
			long target = globalCpuCycle + ApuEventQuantum;
			if (target <= globalCpuCycle) target = globalCpuCycle + 1;
			nextApuEventCycle = target;
		}
		// Consolidated flush helper so later event-based stepping can reuse it
		// === Presenting only completed frames ===
		// RunFrame spends a CPU-cycle budget, not a PPU frame: in default timing it is 29829.55
		// cycles against hardware's 29780.5, so where it stops drifts ~147 dots (~0.43 lines) a frame
		// through the picture. The PPU writes its framebuffer a row at a time, so the buffer at that
		// moment was the top of the new frame on the bottom of the previous one - a tear that walks
		// down the screen whenever anything scrolls (measured on Zelda II and SMB3). So the frame is
		// copied out when the PPU finishes its last visible row (the line counter crossing into 240)
		// and that copy is what GetFrameBuffer hands every consumer. Presentation only: no emulation
		// timing changes. In NTSC-accurate timing RunFrame already stops at line 0, dot 0 plus at
		// most one instruction - before row 0 is redrawn at dot 341 - so the copy equals the live
		// buffer there and traces are byte-identical.
		private byte[]? presentedFrame;
		private bool presentedValid;
		private bool presentedThisRun;
		private int lastClockScanline = -1;
		private IPPU? presentClockOwner;

		/// <summary>The precise instruction loop of <see cref="RunFrame"/> on a bus that owes the PPU its dots (Bus, PPUDEBT). Every step is the eager loop's; what
		/// it leaves out does nothing here (no debugger, no tracer, no pending stall). The debt is run and the mode left around every callback and at every way out,
		/// a crash included, so nothing outside ever sees a PPU that is behind.</summary>
		private void RunLazyInstructions(long frameEndCycle, ref int executed)
		{
			if (globalCpuCycle >= frameEndCycle || InstructionTracer.Enabled || crashBehavior == CrashBehavior.ImagineFix || !bus!.TryBeginLazyPpu()) return;
			var b = bus!; var cpu = (CPU_FIX)b.cpu!; var mmc3 = b.cartridge.mapper as Mapper4;
			bool note = true;   // the first instruction always reports (the PPU may be another one than last frame's)
			try
			{
				while (globalCpuCycle < frameEndCycle)
				{
					b.BeginLazyInstruction(globalCpuCycle);
					int cycles = cpu.ExecuteInstruction();
					b.EndLazyInstruction(out int accessCycles, out int stallCycles);
					globalCpuCycle += accessCycles + stallCycles;
					int owed = cycles - accessCycles;
					if (owed != 0)
					{
						if (owed > 0 && precisePpuDebt > 0)
						{
							int pay = owed < precisePpuDebt ? owed : precisePpuDebt;
							precisePpuDebt -= pay; owed -= pay;
						}
						else if (owed < 0) { precisePpuDebt += -owed; owed = 0; }
						if (owed > 0) globalCpuCycle += b.RunInstructionTail(owed);
					}
					bool stall = b.PendingCpuStallCycles != 0;
					if (!stall)
					{
						if (mmc3 != null && cpu.Mmc3IrqHeld && !mmc3.IrqLine) cpu.ReleaseMmc3Irq();
						b.CountBatchFlush();
						int sl = b.LazyPpuLine;
						note |= sl < 240 ? lastClockScanline >= 240 : lastClockScanline < (sl > 240 ? 241 : 240);
					}
					if (stall || note)
					{
						b.EndLazyPpu();
						if (stall) FlushBatch(0); else NotePpuProgress();
						note = false;
						globalCpuCycle += bus!.RunPendingOamDma();
						executed += cycles;
						// a callback may have changed anything (a state load, a core, the debugger): decide again
						if (InstructionTracer.Enabled || crashBehavior == CrashBehavior.ImagineFix || !bus!.TryBeginLazyPpu()) return;
						b = bus!; cpu = (CPU_FIX)b.cpu!; mmc3 = b.cartridge.mapper as Mapper4;
						continue;
					}
					globalCpuCycle += b.RunPendingOamDma();
					executed += cycles;
				}
			}
			finally { b.EndLazyPpu(); }
		}

		// Called after every PPU catch-up. The check only has to land somewhere between the end of
		// row 239 and the start of row 0's redraw - about 7500 dots - so once per flush is plenty.
		private void NotePpuProgress()
		{
			var ppu = bus?.ppu;
			if (ppu is not IPpuFrameClock clock) return;
			if (!ReferenceEquals(ppu, presentClockOwner)) { presentClockOwner = ppu; lastClockScanline = -1; }
			int sl = clock.ProbeScanline;
			// After a savestate load the frame in progress is missing every row drawn before the
			// load point (the render target is not in a savestate), so the first frame is only
			// presented once the PPU has started one from its top row.
			if (awaitingFrameStart && lastClockScanline >= 240 && sl < 240) awaitingFrameStart = false;
			if (sl >= 240 && lastClockScanline >= 0 && lastClockScanline < 240)
			{
				if (!awaitingFrameStart) PresentCompletedFrame(ppu);
				PpuEnteredPostRender?.Invoke();
			}
			if (sl >= 241 && lastClockScanline >= 0 && lastClockScanline < 241) PpuEnteredVblank?.Invoke();
			if (sl < 240 && lastClockScanline >= 240) PpuEnteredFrameStart?.Invoke();
#if NES_TWIN
			// the twin's I stream: the CPU cycle on which the machine saw the PPU enter vblank and start a frame (the two events above)
			if (bus!.Twin is { } twE)
			{
				if (sl >= 241 && lastClockScanline >= 0 && lastClockScanline < 241) twE.OnInterrupt(bus, NesTwinTap.KindVblankSeen, globalCpuCycle, 0, 0);
				if (sl < 240 && lastClockScanline >= 240) twE.OnInterrupt(bus, NesTwinTap.KindFrameStartSeen, globalCpuCycle, 0, 0);
			}
			// the census: the three frame events (scripted input is latched there, so a lazy PPU must be level with the CPU at each)
			if (bus!.Twin?.Census is { } cnE && lastClockScanline >= 0)
			{
				if (sl >= 240 && lastClockScanline < 240) cnE.CatchUp(bus, NesCensus.CuFrameEvent);
				if (sl >= 241 && lastClockScanline < 241) cnE.CatchUp(bus, NesCensus.CuFrameEvent);
				if (sl < 240 && lastClockScanline >= 240) cnE.CatchUp(bus, NesCensus.CuFrameEvent);
			}
#endif
			lastClockScanline = sl;
		}
		/// <summary>Raised when the PPU crosses from the visible lines into line 240 - where Mesen 2.1.1 ends a
		/// frame. Test harnesses latch scripted input here to switch it at the same point Mesen does.</summary>
		public event Action? PpuEnteredPostRender;
		/// <summary>Raised when the PPU crosses into line 241 (vblank). The --input-latch line241 harness mode.</summary>
		public event Action? PpuEnteredVblank;
		/// <summary>Raised at the first PPU catch-up on line 0 (pre-render -> visible): Mesen 2.1.1's state-trace sample
		/// point. The --sample line0 harness mode records there, since RunFrame's fixed dot budget drifts against the
		/// PPU's own frame whenever rendering is off (no odd-frame skipped dot).</summary>
		public event Action? PpuEnteredFrameStart;
		private bool awaitingFrameStart;

		private void PresentCompletedFrame(IPPU ppu)
		{
			// UpdateFrameBuffer is where a core finishes a frame's image (PPU_EXE's echo, the no-ROM
			// test pattern), so it belongs to the frame being presented, not to RunFrame's return.
			ppu.UpdateFrameBuffer();
			presentedThisRun = true;
			var live = ppu.GetFrameBuffer();
			if (presentedFrame == null || presentedFrame.Length != live.Length) presentedFrame = new byte[live.Length];
			Buffer.BlockCopy(live, 0, presentedFrame, 0, live.Length);
#if NES_TWIN
			bus!.Twin?.OnPresent(bus, presentedFrame, globalCpuCycle);   // the NES-LAZY tap's V stream (null unless --nestwin / --nesbench --census)
#endif
			if (Butcher is { PaletteActive: true } bp) bp.ApplyPaletteRgba(presentedFrame);   // Butchering mode's palette: the presented copy only
			if (Butcher is { VideoFxActive: true } bv) bv.ApplyVideoRgba(presentedFrame, 256, presentedFrame.Length / 1024);   // and the video signal
			presentedValid = true;
		}

		// After a ROM load or savestate load the PPU's position jumps; until it next completes a
		// frame, fall back to the live buffer exactly as before.
		private void InvalidatePresentedFrame() { presentedValid = false; lastClockScanline = -1; awaitingFrameStart = false; }

		private void FlushBatch(int cpuCycles)
		{
			// Advance subsystems for accumulated cycles; incorporate any pending stall cycles (e.g., fast OAM DMA) as pure CPU delay.
			int stall = bus!.ConsumePendingCpuStallCycles();
			int total = cpuCycles + stall;
			bus!.ppu!.Step(total * 3);
			bus!.StepAPU(total);
			bus!.CountBatchFlush();
			NotePpuProgress();
			globalCpuCycle += total;
			// Enhanced freeze detector sampling (ImagineFix only): record PC at batch boundaries
			if (crashBehavior == CrashBehavior.ImagineFix)
			{
				try {
					var regs = bus!.cpu!.GetRegisters();
					ushort pc = regs.PC;
					if (_framePcSamples == 0) { _framePcMin = pc; _framePcMax = pc; }
					else { if (pc < _framePcMin) _framePcMin = pc; if (pc > _framePcMax) _framePcMax = pc; }
					_framePcSamples++;
					// Observe idle loop flag when available
					if (!_frameIdleLoopSeen && bus.cpu is CPU_SPD spd && spd.InIdleLoop) _frameIdleLoopSeen = true;
				} catch { }
			}
		}
	private void HandleCpuCrash(Exception ex)
		{
			if (crashBehavior == CrashBehavior.IgnoreErrors)
			{
				try { bus!.cpu!.AddToPC(1); } catch {}
				return;
			}
			if (crashBehavior == CrashBehavior.ImagineFix)
			{
				// Request an Imagine shot at current PC and retry execution at the same PC
				// so the CPU re-fetches the first byte after the patch is applied.
				ushort pcNow = 0; try { var regs = bus!.cpu!.GetRegisters(); pcNow = regs.PC; ImagineShot?.Invoke(pcNow); } catch { }
				// Behavior depends on Stubborn mode: when OFF, act like IgnoreErrors (advance PC)
				// while still requesting an Imagine attempt. When ON, keep PC to re-fetch post-patch.
				if (!stubbornFixEnabled)
				{
					try { bus!.cpu!.AddToPC(1); } catch { }
				}
				// Do not enter crashed state; continue running
				return;
			}
			crashed = true;
			var regsCrash = bus!.cpu!.GetRegisters();
			crashInfo = ex.Message + " PC=" + regsCrash.PC.ToString("X4");
			RenderCrashScreen();
		}

		/// <summary>
		/// One frame of a NES whose program is nothing but the picture sink's idle loop (<c>JMP $C000</c>, three cycles a turn): what <see cref="RunFrame"/> would have done, with the CPU not run. The cycle budget, the
		/// overshoot carry, the dot budget and the PPU's progress through the frame are accounted exactly as <see cref="RunFrame"/> does for a loop of three-cycle instructions that touch no register; the PPU is stepped in
		/// chunks of at most a scanline (so the entry into the post-render lines is seen and the finished frame presented as it always was) and the APU is not stepped, because nothing hears it and the CPU that
		/// would have read it does not run. Used only by <c>NesPictureSink</c> (the picture bridges), whose output is bit for bit the same (checked by the speed suite's goldens).
		/// </summary>
		internal void RunIdleFrame()
		{
			if (bus == null || crashed) return;
			framesExecutedTotal++;
			int targetCycles;
			if (bus!.SpeedConfig.NtscAccurateFrameRate)
			{
				if (!ntscWasEnabled) ntscDotBudget = globalCpuCycle * 3;
				ntscWasEnabled = true;
				ntscDotBudget += ntscFrameParityToggle ? 89341 : 89342;
				ntscFrameParityToggle = !ntscFrameParityToggle;
				targetCycles = (int)(ntscDotBudget / 3 - globalCpuCycle);
			}
			else
			{
				ntscWasEnabled = false;
				targetCycles = BaseCyclesPerFrame;
				extraCycleAccumulator += ExtraCyclesNumerator;
				if (extraCycleAccumulator >= ExtraCyclesDenominator) { targetCycles++; extraCycleAccumulator -= ExtraCyclesDenominator; }
			}
			if (overshootCarry > 0)
			{
				if (overshootCarry >= targetCycles) { overshootCarry -= targetCycles; return; }
				targetCycles -= overshootCarry; overshootCarry = 0;
			}
			nextFrameBoundaryCycle = globalCpuCycle + targetCycles;
			bool batchedCpu = bus.cpu is IBatchedCpu;
			bool perInstruction = !batchedCpu && (bus.SpeedConfig.NtscAccurateFrameRate || bus.ppu is IPpuFixTiming);
			bool precisePpu = !batchedCpu && (bus.SpeedConfig.CpuCyclePrecisePpu || bus.ppu is IPpuFixTiming);
			bus.PpuCaughtUpPerInstruction = perInstruction || precisePpu;
			bus.PreciseSteppingActive = precisePpu;
			bus.MarkInstructionStart(-1);
			// the loop runs whole three-cycle instructions until the frame's cycles are spent
			int executed = targetCycles > 0 ? (targetCycles + 2) / 3 * 3 : 0;
			for (int left = executed; left > 0;)
			{
				int chunk = left < 114 ? left : 114;   // 114 = 38 instructions, a little over a scanline's 113.67 cycles
				bus.ppu!.Step(chunk * 3);
				globalCpuCycle += chunk;
				NotePpuProgress();
				left -= chunk;
			}
			if (executed > targetCycles) overshootCarry = executed - targetCycles; else overshootCarry = 0;
			if (bus.SpeedConfig.NtscAccurateFrameRate && !crashed && bus.ppu is not IPpuFixTiming)
			{
				long dotDelta = ntscDotBudget - globalCpuCycle * 3;
				if (dotDelta > 0) bus.ppu!.Step((int)dotDelta);
			}
			NotePpuProgress();
			if (!crashed && !presentedThisRun) bus.ppu!.UpdateFrameBuffer();
			presentedThisRun = false;
		}

		/// <summary>
		/// For the picture sink's idle NES: steps the PPU, a scanline at a time and with nothing else running, from where it stands in the vertical blank (lines 241 to 261) through one whole picture (lines 0 to 239, presented
		/// as it always is when the PPU crosses line 240) to the vertical blank again. The sink then programs the PPU in the blank, so the picture it asks for is drawn whole from its first line: one frame of PPU work
		/// where the sink used to run two (the first only latched the new state, drawing the old picture's lower part). A PPU that is not in the blank when this is called (the sink's first frame) is first brought to it.
		/// </summary>
		internal void RunIdleToVblank()
		{
			if (bus == null || crashed) return;
			if (bus.ppu is not IPpuFrameClock clock) { RunIdleFrame(); RunIdleFrame(); return; }
			PrepareIdleStepping();
			if (!InBlank(clock)) AlignIdleToVblank();
			bool seenVisible = false;
			for (int guard = 0; guard < 600; guard++)
			{
				bus.ppu!.Step(342);              // 114 CPU cycles: a little over a scanline's 341 dots
				globalCpuCycle += 114;
				NotePpuProgress();
				int sl = clock.ProbeScanline;
				if (sl <= 239) seenVisible = true;
				else if (seenVisible && sl >= 241 && sl <= 260) break;
			}
			if (!crashed && !presentedThisRun) bus.ppu!.UpdateFrameBuffer();
			presentedThisRun = false;
		}

		/// <summary>Steps the idle NES's PPU on, a scanline at a time, until it is in the vertical blank (the sink calls this once before it programs the PPU for the first time).</summary>
		internal void AlignIdleToVblank()
		{
			if (bus == null || crashed || bus.ppu is not IPpuFrameClock clock) return;
			PrepareIdleStepping();
			for (int g = 0; g < 600 && !InBlank(clock); g++) { bus.ppu!.Step(342); globalCpuCycle += 114; NotePpuProgress(); }
			presentedThisRun = false;
		}

		private static bool InBlank(IPpuFrameClock clock) { int s = clock.ProbeScanline; return s >= 241 && s <= 260; }

		private void PrepareIdleStepping()
		{
			// the two flags RunFrame sets before its loop, from the same conditions
			bool batchedCpu = bus!.cpu is IBatchedCpu;
			bool precisePpu = !batchedCpu && (bus!.SpeedConfig.CpuCyclePrecisePpu || bus.ppu is IPpuFixTiming);
			bus.PpuCaughtUpPerInstruction = !batchedCpu && (bus.SpeedConfig.NtscAccurateFrameRate || bus.ppu is IPpuFixTiming || precisePpu);
			bus.PreciseSteppingActive = precisePpu;
			bus.MarkInstructionStart(-1);
		}

		// === Debugger (Windows/NesEmulator/debug) ===
		/// <summary>The debugger's per-instruction hook: null unless a breakpoint, watch, step or trace is armed (RunFrame then pays one null test per instruction).</summary>
		public INesInstructionHook? DebugHook;
		/// <summary>The bus and cartridge, for the debugger (registers, side-effect-free memory, the watch tap). Null before a ROM is loaded.</summary>
		public Bus? DebugBus => bus;
		/// <summary>The CPU cycle count at the start of the instruction running now (the debug port's timers, D7; read only).</summary>
		public long DebugCpuCycle => globalCpuCycle;
		public Cartridge? DebugCartridge => cartridge;
		/// <summary>RunFrame calls since the NES was made (the frame a RunFrame is running is FramesExecuted - 1).</summary>
		public long FramesExecuted => framesExecutedTotal;

		// Allow caller to rapidly run multiple frames (used for fast-forward / warm-up)
		public void RunFrames(int frames)
		{
			for (int i = 0; i < frames; i++) RunFrame();
		}

		// Single-instruction step for interactive debugging (Workshop's "Step Instruction").
		// Deliberately does NOT replicate RunFrame()'s event-scheduling optimizations
		// (nextPpuEventCycle/nextIrqCycle bookkeeping, which exist to batch many
		// instructions efficiently) - for one instruction at a time those are unnecessary,
		// and FlushBatch already advances PPU/APU by the correct cycle count regardless.
		// Reuses FlushBatch exactly as its own comment anticipates ("Consolidated flush
		// helper so later event-based stepping can reuse it").
		public int StepInstruction()
		{
			if (bus == null || crashed) return 0;
			try
			{
				DebugHook?.BeforeInstruction(globalCpuCycle);
				int cpuCycles = bus.cpu!.ExecuteInstruction();
				FlushBatch(cpuCycles);
				return cpuCycles;
			}
			catch (Exception ex) when (ex.GetType().Name == "CpuCrashException")
			{
				HandleCpuCrash(ex);
				return 0;
			}
		}

		// Exposes Bus.SpeedConfig's accuracy-for-speed shortcuts (approximate OAM DMA
		// timing, idle-loop skip, blank-scanline skip, adaptive batching, ...) so a caller
		// can force them off before an accuracy-sensitive run. These apply identically
		// under every CPU/PPU/APU core combination; without a way to disable them,
		// failures get misattributed to whichever core happened to be selected.
		public SpeedConfig? GetSpeedConfig() => bus?.SpeedConfig;

		// === Instrumentation & Benchmarks ===
		private long framesExecutedTotal = 0;
		public record BenchResult(string Name, int Iterations, double MsTotal, double MsPerIter, long CpuReads, long CpuWrites, long ApuCycles, long OamDmaWrites, long BatchFlushes)
		{
			public double AvgBatchSize => BatchFlushes > 0 ? (double)ApuCycles / BatchFlushes : 0.0; // APU cycles == CPU cycles stepped in batches
		}
		public IReadOnlyList<BenchResult> RunBenchmarks(int weight = 1)
		{
			if (weight <= 0) weight = 1; // clamp
			var list = new System.Collections.Generic.List<BenchResult>();
			if (bus == null) return list;
			// Helper local function
			BenchResult Run(string name, System.Action body, int iters)
			{
				bus!.ResetInstrumentation();
				var sw = System.Diagnostics.Stopwatch.StartNew();
				for (int i=0;i<iters;i++) body();
				sw.Stop();
				var instr = bus!.GetInstrumentation();
				return new BenchResult(name, iters, sw.Elapsed.TotalMilliseconds, sw.Elapsed.TotalMilliseconds/iters, instr.Reads, instr.Writes, instr.ApuSteps, instr.OamDmaWrites, instr.BatchFlushes);
			}
			try {
				// 1. Run N frames baseline (uses current ROM & state)
				int frameIters = 120 * weight;
				list.Add( Run($"Frame({frameIters})", () => RunFrame(), frameIters) );
				// 2. CPU instruction burst (simulate by executing slices until ~target instructions)
		    if (bus?.cpu != null)
				{
					int targetInstr = 10_000 * weight;
					list.Add( Run($"Instr({targetInstr/1000}k)", () => {
			    int executed=0; while (executed < targetInstr) { int cyc = bus!.cpu!.ExecuteInstruction(); executed += cyc; bus!.ppu!.Step(cyc*3); bus!.StepAPU(cyc); }
					}, 10)); // keep iterations constant for stable averaging
				}
				// 3. Audio pacing: approximate N seconds (weight seconds)
				list.Add( Run($"Audio({weight}s est)", () => {
					long targetCycles=(long)CpuFrequency * weight; long done=0; while(done<targetCycles){ int c=bus!.cpu!.ExecuteInstruction(); done+=c; bus!.ppu!.Step(c*3); bus!.StepAPU(c);} }, 1));
			}
			catch { }
			return list;
		}
		public string FormatBenchmarksForDisplay(IReadOnlyList<BenchResult> results)
		{
			var sb = new System.Text.StringBuilder();
			sb.AppendLine("Benchmark Results");
			sb.AppendLine("Target Cat\tIter\tTot(ms)\tPer(ms)\tReads\tWrites\tAPU Cyc\tOAM DMA\tBatches\tAvgBatch");
			foreach (var r in results)
			{
				sb.AppendLine($"{r.Name}\t{r.Iterations}\t{r.MsTotal:F2}\t{r.MsPerIter:F3}\t{r.CpuReads}\t{r.CpuWrites}\t{r.ApuCycles}\t{r.OamDmaWrites}\t{r.BatchFlushes}\t{r.AvgBatchSize:F1}");
			}
			return sb.ToString();
		}

		public byte[] GetFrameBuffer()
		{
			if (crashed) return crashFrameBuffer;
			if (forceStatic && bus?.ppu != null) {
				// Use null provider instead of PPU's GenerateStaticFrame
				if (currentNullProvider == null)
				{
					currentNullProvider = NullProviderRegistry.GetProvider(selectedNullProviderName);
				}
				
				var frameBuffer = bus.ppu.GetFrameBuffer();
				currentNullProvider.GenerateFrame(frameBuffer, staticFrameCounter);
				staticFrameCounter++;
				return frameBuffer;
			}
			if (bus?.ppu != null) return presentedValid && presentedFrame != null ? presentedFrame : bus.ppu!.GetFrameBuffer();
			return new byte[256 * 240 * 4];
		}

		/// <summary>
		/// The PPU's live render target - what GetFrameBuffer returned before completed-frame
		/// presentation. Machine-state fingerprints (FrameWitness, savestate round trips, self-play
		/// verification) want this: the presented copy is derived presentation, and it is not part
		/// of a savestate, so a reloaded machine would disagree with a continuous one for a frame
		/// for reasons that have nothing to do with emulation.
		/// </summary>
		public byte[] GetRenderTargetFrameBuffer()
		{
			if (crashed) return crashFrameBuffer;
			return bus?.ppu?.GetFrameBuffer() ?? new byte[256 * 240 * 4];
		}

		// --- Zero-copy framebuffer support (HotPot: Zero/Low-Copy Framebuffer Transfer) ---
		// We pin the underlying managed byte[] used as the active PPU framebuffer and expose
		// its linear memory address (offset) to JS so WebGL can upload via tex(Sub)Image2D
		// directly from WASM memory without marshalling a fresh array each frame.
		// The pin is refreshed automatically if the PPU reallocates (e.g. after savestate load
		// or ClearBuffers()). Call ReleaseFrameBufferPin() during teardown to avoid leaks.
		private System.Runtime.InteropServices.GCHandle _fbHandle;
		private bool _fbPinned = false;
		private byte[]? _fbPinnedArray;

		public int GetFrameBufferAddress(out int length)
		{
			var fb = GetFrameBuffer();
			length = fb.Length;
			if (!_fbPinned || !ReferenceEquals(fb, _fbPinnedArray))
			{
				// Re-pin new framebuffer instance
				if (_fbPinned)
				{
					try { _fbHandle.Free(); } catch { }
					_fbPinned = false; _fbPinnedArray = null;
				}
				_fbHandle = System.Runtime.InteropServices.GCHandle.Alloc(fb, System.Runtime.InteropServices.GCHandleType.Pinned);
				_fbPinnedArray = fb; _fbPinned = true;
			}
			unsafe {
				var addr = _fbHandle.AddrOfPinnedObject();
				// In WASM the pointer comfortably fits in 32 bits; return as int (JS Number exact for 32 bits)
				return (int)addr;
			}
		}

		public void ReleaseFrameBufferPin()
		{
			if (_fbPinned)
			{
				try { _fbHandle.Free(); } catch { }
				_fbPinned = false; _fbPinnedArray = null;
			}
		}

		private byte[] crashFrameBuffer = new byte[256*240*4];
		private void RenderCrashScreen() {
			for (int i=0;i<256*240;i++) { crashFrameBuffer[i*4+0]=200; crashFrameBuffer[i*4+1]=0; crashFrameBuffer[i*4+2]=0; crashFrameBuffer[i*4+3]=255; }
			if (crashKind == CrashKind.UnsupportedMapper) {
				DrawTextOnCrash("UNSUPPORTED MAPPER", 8, 8);
				DrawTextOnCrash(crashInfo, 8, 20);
				DrawTextOnCrash("Cannot run this ROM", 8, 32);
			} else {
				DrawTextOnCrash("CRASHED", 8, 8);
				DrawTextOnCrash(crashInfo, 8, 20);
				DrawTextOnCrash("Switch to 'Ignore' to continue", 8, 32);
			}
		}
		private void DrawTextOnCrash(string text, int x, int y) {
			// Simple 3x5 font upscale to 6x10 for readability
			int w=256;
			// Bitmap font for ASCII 32..95 (subset) using 5 rows of 3 bits (packed into bytes)
			// We'll synthesize characters procedurally for simplicity (A-Z, 0-9, space, punctuation fallback)
			foreach (char raw in text) {
				char c = char.ToUpperInvariant(raw);
				for (int dy=0; dy<10; dy++) {
					for (int dx=0; dx<6; dx++) {
						bool on = CrashFontPixel(c, dx/2, dy/2); // map 6x10 -> 3x5
						if (!on) continue;
						int px = x+dx; int py=y+dy; if (px>=0 && px<w && py>=0 && py<240) { int idx=(py*w+px)*4; crashFrameBuffer[idx]=255; crashFrameBuffer[idx+1]=255; crashFrameBuffer[idx+2]=255; }
					}
				}
				x += 7; // advance
			}
		}
		private bool CrashFontPixel(char c, int x, int y) {
			// 3x5 pattern; crude definitions
			// Use switch for key chars, default diagonal pattern
			if (x<0||x>2||y<0||y>4) return false;
			switch (c) {
				case 'A': return (y==0&&x>0)||(y>0&&(x==0||x==2))||y==2;
				case 'B': return x==0|| (y==0||y==2||y==4)&&x<2 || (x==2&& y!=0 && y!=2 && y!=4);
				case 'C': return (y==0||y==4)&&x>0 || (x==0 && y>0 && y<4);
				case 'D': return x==0 || (x==2 && y>0 && y<4) || (y==0||y==4)&&x<2;
				case 'E': return x==0 || y==0 || y==2 || y==4;
				case 'F': return x==0 || y==0 || y==2;
				case 'G': return (y==0||y==4)&&x>0 || (x==0&&y>0&&y<4) || (y==2&&x==2) || (x==2&&y>2&&y<4);
				case 'H': return x==0||x==2||y==2;
				case 'I': return y==0||y==4||x==1;
				case 'N': return x==0||x==2|| (x==1&&y==1)|| (x==1&&y==3);
				case 'O': return (y==0||y==4)&&x>0 || (x==0||x==2)&&y>0&&y<4;
				case 'P': return x==0|| (y==0||y==2)&&x<2 || (x==2&&y==1);
				case 'R': return x==0|| (y==0||y==2)&&x<2 || (x==2&&y==1) || (x==1&&y==3) || (x==2&&y==4);
				case 'S': return (y==0||y==2||y==4)&&x>0 || (x==0&&y>0&&y<2) || (x==2&&y>2&&y<4);
				case 'T': return y==0 || x==1;
				case 'U': return (x==0||x==2)&&y<4 || (y==4&&x>0);
				case 'V': return (x==0||x==2)&&y<3 || (x==1&&y>=3);
				case '0': return (y==0||y==4)&&x>0 || (x==0||x==2)&&y>0&&y<4;
				case '1': return x==1 || (y==4&&x!=0);
				case '2': return (y==0||y==2||y==4)&&x>0 || (x==2&&y==1) || (x==0&&y>2&&y<4);
				case '3': return (y==0||y==2||y==4)&&x>0 || (x==2&&y==1) || (x==2&&y==3);
				case '4': return (x==2&&y<3) || (y==2) || (x==0&&y<2);
				case '5': return (y==0||y==2||y==4)&&x<2 || (x==0&&y<2) || (x==2&&y>2&&y<4);
				case '6': return (y==0||y==2||y==4)&&x>0 || (x==0&&y>0&&y<4) || (x==2&&y>2&&y<4);
				case '7': return y==0 || x==2 && y>0;
				case '8': return (y==0||y==2||y==4)&&x>0 || (x==0||x==2)&&y>0&&y<4;
				case '9': return (y==0||y==2)&&x>0 || (x==0&&y>0&&y<2) || (x==2&&y>0&&y<4) || (y==4&&x<2);
				case ' ': return false;
				case '-': return y==2;
				case ':': return (y==1||y==3)&&x==1;
				default: return (x==y) || (x==2-y); // X pattern fallback
			}
		}

		public void SetInput(bool[] buttons)
		{
			bus?.input.SetInput(ButcherPad(buttons));
		}

		// Butchering mode's controller lines (player 1). NES order: A, B, Select, Start, Up, Down, Left, Right.
		private static readonly int[] NesPadBits = { 4, 5, 11, 10, 0, 1, 2, 3 };
		private bool[] ButcherPad(bool[] b)
		{
			if (Butcher is not { PadActive: true } bp || b == null || b.Length < 8) return b!;
			ushort bits = 0; for (int i = 0; i < 8; i++) if (b[i]) bits |= (ushort)(1 << NesPadBits[i]);
			bits = bp.FilterPad(bits, Butcher.PadNes);
			var o = (bool[])b.Clone(); for (int i = 0; i < 8; i++) o[i] = (bits & (1 << NesPadBits[i])) != 0;
			return o;
		}

		// Soft reset (CPU reset vector, not a full ROM reload) - needed to honor a TAS movie's
		// in-band reset command (the FM2 input log's per-frame "c" bitfield, bit 0).
		public void Reset() { bus?.cpu?.Reset(); resetSequencePending = true; }
		private const int ResetSequenceCycles = 8;
		private bool resetSequencePending; // set by power-on/reset, consumed by the first frame (cleared by a savestate load)

		// === Bulk-dump support (TAS/self-play extraction, mirroring the source project's
		// per-frame RAM+register+PPU-state trace format) ===
		public byte GetP1RawInputState() => bus?.input.DebugGetRawState() ?? (byte)0;
		public byte GetP2RawInputState() => bus?.input2.DebugGetRawState() ?? (byte)0;
		public byte GetOpenBusValue() => bus?.GetOpenBus() ?? (byte)0;
		public int ConsumeP1ReadCount() => bus?.input.ConsumeReadCount() ?? 0;
		public int ConsumeP2ReadCount() => bus?.input2.ConsumeReadCount() ?? 0;

		// New: set both player inputs at once
		public void SetInputs(bool[]? p1, bool[]? p2)
		{
			if (bus == null) return;
			if (p1 != null) bus.input.SetInput(ButcherPad(p1));
			if (p2 != null) bus.input2.SetInput(p2);
		}

		// Get audio buffer from APU
		public float[] GetAudioBuffer()
		{
			if (bus != null)
			{
				// Soft-flush policy: if backlog exceeds ~6k samples (~136ms @44.1kHz), drop oldest to recover.
				int queued = bus.GetQueuedSamples();
				const int backlogSoftCap = 6144;
				if (queued > backlogSoftCap)
				{
					int toDrop = queued - backlogSoftCap;
					// Drain in a single allocation instead of multiple 2k chunks to reduce GC pressure.
					_ = bus.GetAudioSamples(toDrop);
				}
				var audio = bus.GetAudioSamples(2048);
				if (Butcher is { DacActive: true } bd) bd.DacFloats(audio);   // Butchering mode's DAC pins / wobble
				return audio;
			}
			return Silent2048;
		}

		private static readonly float[] Silent2048 = new float[2048];

		public int GetQueuedAudioSamples() => bus?.GetQueuedSamples() ?? 0;
		public int GetAudioSampleRate() => bus?.GetAudioSampleRate() ?? 44100;

		// ===== SoundFont / Note Event Mode (APU_WF & APU_MNES) =====
		private bool soundFontEnabled = false;
		private Delegate? noteSub; // retains delegate reference for unsubscribe
		// Track which APU instance we're currently wired to, so switches between WF/MNES properly detach/rebind
		private object? soundFontBoundApu;

		private void EmitAllNoteOffFor(object? apu)
		{
			try
			{
				if (apu is NesEmulator.APU_WF wf)
				{
					var mi = typeof(NesEmulator.APU_WF).GetMethod("EmitAllNoteOff", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
					mi?.Invoke(wf, null);
				}
				else if (apu is NesEmulator.APU_MNES mn)
				{
					var mi = typeof(NesEmulator.APU_MNES).GetMethod("EmitAllNoteOff", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
					mi?.Invoke(mn, null);
				}
			}
			catch { }
		}

		private void DetachSoundFontBinding(object? apu)
		{
			try
			{
				if (apu is NesEmulator.APU_WF wf)
				{
					try { wf.SoundFontMode = false; } catch { }
					if (noteSub is Action<NesEmulator.APU_WF.NesNoteEvent> d1) { try { wf.NoteEvent -= d1; } catch { } }
				}
				else if (apu is NesEmulator.APU_MNES mn)
				{
					try { mn.SoundFontMode = false; } catch { }
					if (noteSub is Action<NesEmulator.APU_MNES.NesNoteEvent> d2) { try { mn.NoteEvent -= d2; } catch { } }
				}
			}
			catch { }
		}
		private void EmitAllNoteOffInternal()
		{
			try
			{
				if (bus?.ActiveAPU is NesEmulator.APU_WF wf)
				{
					// use reflection to invoke EmitAllNoteOff (private) if needed
					var mi = typeof(NesEmulator.APU_WF).GetMethod("EmitAllNoteOff", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
					mi?.Invoke(wf, null);
				}
				else if (bus?.ActiveAPU is NesEmulator.APU_MNES mn)
				{
					var mi = typeof(NesEmulator.APU_MNES).GetMethod("EmitAllNoteOff", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
					mi?.Invoke(mn, null);
				}
			}
			catch { }
		}
		public void FlushSoundFont()
		{
			object? currentApu = bus?.ActiveAPU is NesEmulator.APU_WF or NesEmulator.APU_MNES ? bus.ActiveAPU : null;
			EmitAllNoteOffFor(soundFontBoundApu);
			DetachSoundFontBinding(soundFontBoundApu);
			if (currentApu != null && !ReferenceEquals(currentApu, soundFontBoundApu))
			{
				EmitAllNoteOffFor(currentApu);
				DetachSoundFontBinding(currentApu);
			}
			noteSub = null; soundFontBoundApu = null; soundFontEnabled = false;
		}
		public bool EnableSoundFontMode(bool enable, System.Action<string,int,int,int,bool,int>? noteCallback = null)
		{
			var active = bus?.ActiveAPU;
			if (active is not NesEmulator.APU_WF && active is not NesEmulator.APU_MNES)
			{
				// No soundfont-capable APU active: ensure we are fully detached
				if (soundFontEnabled || soundFontBoundApu != null) FlushSoundFont();
				return false;
			}
			if (enable)
			{
				// If already enabled and bound to this exact APU instance, nothing to do
				if (soundFontEnabled && ReferenceEquals(soundFontBoundApu, active)) return true;
				// If we were bound to a different APU, detach cleanly first
				if (soundFontBoundApu != null && !ReferenceEquals(soundFontBoundApu, active))
				{
					EmitAllNoteOffFor(soundFontBoundApu);
					DetachSoundFontBinding(soundFontBoundApu);
					noteSub = null; soundFontBoundApu = null;
				}
				// Attach to the currently active APU
				if (active is NesEmulator.APU_WF wf)
				{
					wf.SoundFontMode = true;
					Action<NesEmulator.APU_WF.NesNoteEvent> del = (ev)=>{ try { noteCallback?.Invoke(ev.Channel, ev.Program, ev.MidiNote, ev.Velocity, ev.On, 0); } catch { } };
					wf.NoteEvent += del; noteSub = del; soundFontBoundApu = wf; soundFontEnabled = true; return true;
				}
				if (active is NesEmulator.APU_MNES mn)
				{
					if (!mn.IsSoundFontSynthAvailable)
					{
						var msg = $"MNES SF2 backend unavailable. {mn.SoundFontStatus}";
						try { Console.Error.WriteLine(msg); } catch { }
						throw new InvalidOperationException(msg);
					}
					mn.SoundFontMode = true;
					Action<NesEmulator.APU_MNES.NesNoteEvent> del2 = (ev)=>{ try { noteCallback?.Invoke(ev.Channel, ev.Program, ev.MidiNote, ev.Velocity, ev.On, 0); } catch { } };
					mn.NoteEvent += del2; noteSub = del2; soundFontBoundApu = mn; soundFontEnabled = true; return true;
				}
				// Should not reach here, but be safe
				soundFontEnabled = false; soundFontBoundApu = null; noteSub = null; return false;
			}
			else
			{
				// Disabling: emit note-off and detach from whichever APU we were bound to
				EmitAllNoteOffFor(soundFontBoundApu);
				DetachSoundFontBinding(soundFontBoundApu);
				noteSub = null; soundFontBoundApu = null; soundFontEnabled = false; return false;
			}
		}

		// --- APU core selection (Modern/Jank/QN) ---
		public enum ApuCore { Modern=0, Jank=1, QuickNes=2 }
		public void SetApuCore(ApuCore core)
		{
			if (bus==null) return;
#if BROKENNES_SLIM
			NesEmulator.Systems.SlimLibrary.Require(NesEmulator.Systems.ConsoleKind.Nes, NesEmulator.Systems.CoreSlot.Apu, core switch { ApuCore.Modern => "FIX", ApuCore.QuickNes => "QN", _ => "FMC" });
#endif
			var currentIsSoundFontCore = bus.ActiveAPU is NesEmulator.APU_WF || bus.ActiveAPU is NesEmulator.APU_MNES;
			if (currentIsSoundFontCore)
			{
				try { FlushSoundFont(); } catch { }
			}
			bus.SetApuCore((Bus.ApuCore)core);
		}
		public ApuCore GetApuCore() { if (bus==null) return ApuCore.Jank; return (ApuCore)bus.GetActiveApuCore(); }

		// Debug helper: quick snapshot of CPU registers
		public (ushort PC, byte A, byte X, byte Y, byte P, ushort SP) GetCpuRegs()
		{
			if (bus?.cpu == null) return (0,0,0,0,0,0);
			var r = bus.cpu.GetRegisters();
			return (r.PC, r.A, r.X, r.Y, r.P, r.SP);
		}

		/// <summary>
		/// The active APU core's cross-emulator state probe, or null if that core does not implement
		/// one. Used by the differential tracer (Workshop --trace --apu-trace) to compare the sound
		/// hardware against Mesen; returning null rather than a zero-filled snapshot is deliberate,
		/// so a core with no coverage is reported as uncovered instead of looking silently correct.
		/// </summary>
		public IApuStateProbe? GetApuStateProbe() => bus?.ActiveAPU as IApuStateProbe;

		// New helpers: expose active core identifiers for UI (suffixes FMC/FIX etc.)
		public string GetCpuCoreId() => bus?.cpu?.GetType().Name ?? string.Empty;
		public string GetPpuCoreId() => bus?.ppu?.GetType().Name ?? string.Empty;
		/// <summary>The picture chip when it draws wider than the NES (the WideMess widescreen chip, PPU_WMSS): an app that can show a wider picture shows <see cref="IWidePictureSource.WidePicture"/>; null otherwise.</summary>
		public IWidePictureSource? WidePicture => bus?.ppu as IWidePictureSource;
		/// <summary>The picture bridge the PPU core is, when it hands its picture to another console's chip (PPU_SMS, PPU_MD): its counters and the two pictures a fidelity measurement compares. Null for every other core.</summary>
		public NesEmulator.Mix.IPictureBridgeInfo? GetPictureBridge() => bus?.ppu as NesEmulator.Mix.IPictureBridgeInfo;
		public string GetApuCoreId() => bus?.ActiveAPU?.GetType().Name ?? string.Empty;
		public bool IsApuNoteEventModeActive()
		{
			try
			{
				if (bus?.ActiveAPU is NesEmulator.APU_WF wf)
				{
					return wf.SoundFontMode;
				}

				if (bus?.ActiveAPU is NesEmulator.APU_MNES mn)
				{
					return mn.SoundFontMode;
				}
			}
			catch { }

			return false;
		}

		/// <summary>
		/// Silences any active MIDI/SF2 notes on the currently active APU.
		/// Only acts on WF and MNES cores; all other cores are unaffected.
		/// Safe to call at any time (pause, stop, load, reset, deckbuilder navigate).
		/// </summary>
		public void SilenceMidiApu()
		{
			try
			{
				if (bus?.ActiveAPU is NesEmulator.APU_WF wf) { wf.Reset(); return; }
				if (bus?.ActiveAPU is NesEmulator.APU_MNES mn) { mn.Reset(); }
			}
			catch { }
		}

		public string GetApuSoundFontStatus()
		{
			try
			{
				if (bus?.ActiveAPU is NesEmulator.APU_MNES mn)
				{
					var active = mn.IsNativeSoundFontActive ? "active" : "inactive";
					return $"MNES native SF2 {active}. {mn.SoundFontStatus}";
				}

				if (bus?.ActiveAPU is NesEmulator.APU_WF wf)
				{
					return $"WF note-event mode {(wf.SoundFontMode ? "active" : "inactive")}.";
				}
			}
			catch { }

			return "No SoundFont-capable APU active.";
		}

		// APU channel enable/disable control
		public void SetApuChannelEnableMask(int channelMask)
		{
			// SetEnabledChannels is part of IAPU: a direct call (it used to go through reflection,
			// which trimming / Native AOT cannot follow).
			bus?.ActiveAPU?.SetEnabledChannels(channelMask);
		}

		/// <summary>The APU core currently producing sound (null before a ROM is loaded). Plugin hosts
		/// drain it directly with <see cref="IAPU.ReadSamples"/> instead of <see cref="GetAudioBuffer"/>,
		/// which drops samples above a backlog and allocates.</summary>
		public IAPU? ActiveApu => bus?.ActiveAPU;

		/// <summary>Plugin hosts: called for every CPU write to the APU registers ($4000-$4017) with <see cref="ApuClock"/> at that moment
		/// (set after the ROM is loaded).</summary>
		public System.Action<ushort, byte, long>? ApuWriteTap { get => bus?.ApuWriteTap; set { if (bus != null) bus.ApuWriteTap = value!; } }
		/// <summary>APU cycles stepped since the ROM loaded.</summary>
		public long ApuClock => bus?.ApuClock ?? 0;
		/// <summary>The last value the ROM wrote to each APU register ($4000-$4017); returns the mask of registers written.</summary>
		public uint CopyApuLatch(byte[] regs) => bus?.CopyApuLatch(regs) ?? 0;
		/// <summary>Puts the APU register latch back (see <see cref="Bus.SetApuLatch"/>).</summary>
		public void SetApuLatch(byte[] regs, uint written) => bus?.SetApuLatch(regs, written);

		// Lightweight RAM digest (sum of first 64 and last 64 bytes) to observe changes without hashing entire array repeatedly
		public string GetStateDigest()
		{
			if (bus == null) return "NO BUS";
			var (pc,a,x,y,p,sp) = GetCpuRegs();
			int sumStart=0,sumEnd=0;
			for (int i=0;i<64 && i<bus.ram.Length;i++) sumStart+=bus.ram[i];
			for (int i=0;i<64 && i<bus.ram.Length;i++) sumEnd+=bus.ram[bus.ram.Length-1-i];
			return $"PC={pc:X4} A={a:X2} X={x:X2} Y={y:X2} P={p:X2} SP={sp:X4} RS={sumStart:X4}/{sumEnd:X4}";
		}

		// === Public memory access helpers (for UI / tooling) ===
		public byte PeekCpu(ushort addr) => bus?.PeekByte(addr) ?? (byte)0;
		public void PokeCpu(ushort addr, byte val) { bus?.PokeByte(addr, val); }
		public byte PeekSystemRam(int index) => bus?.PeekRam(index) ?? (byte)0;
		public void PokeSystemRam(int index, byte val) { bus?.PokeRam(index, val); }
		public byte PeekPrg(int index) => cartridge != null ? cartridge.PeekPrg(index) : (byte)0;
		public void PokePrg(int index, byte val) { cartridge?.PokePrg(index, val); }
		public int GetPrgRomSize() => cartridge?.PrgRomSize ?? 0;
		public int GetPrgRamSize() => cartridge?.PrgRamSize ?? 0;
		public int GetChrSize() => cartridge != null ? (cartridge.ChrRomSize > 0 ? cartridge.ChrRomSize : cartridge.ChrRamSize) : 0;
		// Mapper-aware CPU($8000-$FFFF) -> PRG ROM index. Returns false if not resolvable to PRG.
		public bool TryCpuToPrgIndex(ushort cpuAddr, out int prgIndex)
		{
			prgIndex = -1;
			if (cartridge?.mapper == null) return false;
			return cartridge.mapper.TryCpuToPrgIndex(cpuAddr, out prgIndex);
		}
		public byte PeekPrgRam(int index) => cartridge != null ? cartridge.PeekPrgRam(index) : (byte)0;
		public void PokePrgRam(int index, byte val) { cartridge?.PokePrgRam(index, val); }
		// The iNES header's battery flag: the cartridge keeps its save memory across power-off.
		public bool HasBatteryFlag => cartridge != null && cartridge.hasBattery;

		// === Mapper-side battery-backed storage (see IMapper.ExportNonVolatileMemory) ===
		//
		// A second, independent save medium alongside PRG-RAM, for boards that keep their save data
		// somewhere the $6000-$7FFF window cannot see. Today that means UNROM-512's self-flashing
		// variant, where "saving" means the game reprograms its own PRG flash chip.
		//
		// Gated on the iNES battery flag as well as the mapper's own answer, so that a board which
		// merely CAN be built with flash does not start persisting on a cartridge that was pressed
		// without a battery - matching hardware, where an unbatteried cart forgets on power-off.
		public bool HasMapperBatteryMemory
			=> cartridge != null && cartridge.hasBattery && cartridge.mapper != null && cartridge.mapper.HasNonVolatileMemory;

		// Returns null when there is nothing to persist, so callers can skip writing a file entirely
		// rather than leaving a stub behind for a game that has never saved.
		public byte[]? ExportMapperBatteryMemory()
			=> HasMapperBatteryMemory ? cartridge!.mapper.ExportNonVolatileMemory() : null;

		// Returns what actually happened, because "did not load" must not be mistaken for "loaded and
		// empty": the caller's next autosave would otherwise write this cartridge's blank flash over
		// the very file it just failed to read. A non-Applied result therefore also arms
		// SuppressBatteryAutosave here, so even a caller that ignores the return value cannot destroy
		// the file - it has to opt back in by clearing the flag, or wait for the game to save again.
		public NonVolatileImportResult ImportMapperBatteryMemory(byte[] data)
		{
			if (data == null || data.Length == 0) return NonVolatileImportResult.Rejected;
			if (!HasMapperBatteryMemory) return NonVolatileImportResult.Rejected;
			var result = cartridge!.mapper.ImportNonVolatileMemory(data);
			if (result != NonVolatileImportResult.Applied) SuppressBatteryAutosaveUntilNextFlashWrite();
			else ClearBatteryAutosaveSuppression();
			return result;
		}

		// === Battery autosave suppression ===
		//
		// WHY THIS EXISTS: the mapper's flash contents are part of the savestate (deliberately - see
		// the comment on Mapper30.GetMapperState), so loading an older savestate ROLLS THE FLASH BACK
		// to whatever it held when that state was taken. That is right for emulation and ruinous for
		// persistence, because the battery layer's next autosave would commit the rollback to disk,
		// discarding every in-game save the player made after the savestate. Observed in practice: an
		// 8232-byte .flash.sav becoming 4128 bytes.
		//
		// The fix is not to drop the flash from savestates - the differential-trace tooling depends on
		// sectorWriteCount surviving a save/load - but to let the persistence layer know that memory
		// and disk have deliberately diverged. While SuppressBatteryAutosave is true, the in-memory
		// flash does NOT represent the player's on-disk save and must not be written out.
		//
		// It clears itself the moment the running game performs a genuine flash write, because from
		// then on the flash is the game's own current intent and a save the player just made in-game
		// has to reach the disk. That is polled off IMapper.NonVolatileWriteGeneration rather than
		// pushed, so nothing in the per-cycle write path has to know about the persistence layer.
		private ulong _batteryAutosaveSuppressGeneration;
		private bool _batteryAutosaveSuppressed;

		public bool SuppressBatteryAutosave
			=> _batteryAutosaveSuppressed
			   && cartridge?.mapper != null
			   && cartridge.mapper.NonVolatileWriteGeneration == _batteryAutosaveSuppressGeneration;

		// Arms the flag against the mapper's CURRENT write generation. No-op for a cartridge with no
		// mapper-side save medium, where there is nothing to protect.
		public void SuppressBatteryAutosaveUntilNextFlashWrite()
		{
			if (!HasMapperBatteryMemory) { _batteryAutosaveSuppressed = false; return; }
			_batteryAutosaveSuppressGeneration = cartridge!.mapper.NonVolatileWriteGeneration;
			_batteryAutosaveSuppressed = true;
		}

		// For the deliberate override: the user asking to write the save out anyway, or a fresh ROM
		// load that has re-synced memory with disk.
		public void ClearBatteryAutosaveSuppression() { _batteryAutosaveSuppressed = false; }
		public byte PeekChr(int index) => cartridge != null ? cartridge.PeekChr(index) : (byte)0;
		public void PokeChr(int index, byte val) { cartridge?.PokeChr(index, val); }

		// === Nametable (CIRAM) domain ===
		//
		// The $2000-$2FFF view of the PPU bus, i.e. the four logical nametables AS THE RENDERER SEES
		// THEM - mirroring already applied - rather than the raw 2KB of CIRAM. Both views have a
		// use and they are NOT interchangeable: PpuSharedState.vram (what the trace's ntbhash
		// hashes) is the physical 2KB, but a tool asking "what tile is drawn at screen cell (3,7)"
		// wants $2000 + 7*32 + 3, and which half of CIRAM that lands in depends on the cartridge's
		// current mirroring - which mapper 30 can change at runtime. Exposing only the raw 2KB
		// would push that mapping onto every caller and get it wrong the first time the game
		// switched mirroring. This matches Mesen's nesPpuMemory addressing, which is what the
		// VRUN project's own corruption_detector.lua reads.
		//
		// Returns 0 when the active PPU core does not implement IPpuProbe; GetNametableSize()
		// reports 0 in that case so a caller can tell "unsupported" from "reads as zero".
		public int GetNametableSize() => (bus?.ppu is IPpuProbe) ? 0x1000 : 0;
		public byte PeekNametable(int index)
		{
			if (index < 0 || index >= 0x1000) return 0;
			return bus?.ppu is IPpuProbe p ? p.ProbePpuBusRead((ushort)(0x2000 + index)) : (byte)0;
		}
		public void PokeNametable(int index, byte val)
		{
			if (index < 0 || index >= 0x1000) return;
			if (bus?.ppu is IPpuProbe p) p.ProbePpuBusWrite((ushort)(0x2000 + index), val);
		}
		/// <summary>Side-effect-free read of the whole PPU address space ($0000-$3FFF): pattern
		/// tables through the mapper, nametables through the current mirroring, palette at $3F00.
		/// Unlike a $2007 read this touches no latch, buffer or flag.</summary>
		public byte PeekPpuBus(ushort address) => bus?.ppu is IPpuProbe p ? p.ProbePpuBusRead(address) : (byte)0;
		public void PokePpuBus(ushort address, byte val) { if (bus?.ppu is IPpuProbe p) p.ProbePpuBusWrite(address, val); }
		/// <summary>Live PPU scanline/dot/mask, or (-1,-1,0) if the active core has no dot-accurate
		/// counter to report. Same caveats as IPpuProbe - read its doc comment before gating on it.</summary>
		public (int Scanline, int Dot, byte Mask) GetPpuTiming()
			=> bus?.ppu is IPpuProbe p ? (p.ProbeScanline, p.ProbeDot, p.ProbeMask) : (-1, -1, (byte)0);

		/// <summary>Attach (or detach, with null) an observer called on every CPU write that reaches
		/// a PPU register. See Bus.PpuRegisterWriteObserver for the full contract - in particular
		/// that scanline/dot are -1 on PPU cores without IPpuProbe, and that they lag the true dot
		/// by up to one CPU instruction.</summary>
		public void SetPpuRegisterWriteObserver(Bus.PpuRegisterWriteHandler? observer)
		{
			if (bus != null) bus.PpuRegisterWriteObserver = observer;
		}

		// Audio system not yet implemented - would require APU (Audio Processing Unit)
		// The APU generates square waves, triangle waves, noise, and DMC audio channels
		// This is a complex subsystem that would handle:
		// - Square wave channels with envelope, sweep, and length counter
		// - Triangle wave channel 
		// - Noise channel for percussion/sound effects
		// - DMC (Delta Modulation Channel) for sample playback
	}
}
