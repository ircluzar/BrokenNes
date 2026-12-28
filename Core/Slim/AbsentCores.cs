// The shared board code names some cores and bridges in type tests ("is the picture chip PPU_BFR?") and in calls on them. The slim library does not compile those
// files; these empty types keep the shared code compiling as it is. None can be created (abstract, no core interface, so CoreRegistry never lists one): every such test
// is simply false. The full library never sees this file.
#pragma warning disable CS0067, CS0649
using System;

namespace NesEmulator
{
#if !BNSLIM_CPU_LOW
    public abstract class CPU_LOW { public bool InlineInterruptChecks; public abstract int ServicePendingInterrupts(); }
#endif
#if !BNSLIM_CPU_SPD
    public abstract class CPU_SPD
    {
        public abstract (ulong iterations, ulong bursts) GetIdleLoopSkipStats();
        public abstract System.Collections.Generic.List<(ushort pc, uint taken, uint total, float ratio)> SnapshotHotBranches(float minRatio, uint minTotal);
        public abstract void IdleLoopMaybeWriteTouch(ushort address);
        public bool InIdleLoop => false;
    }
#endif
#if !BNSLIM_CPU_BAT_NOFR
    public interface IBatchedCpu { }
#endif
#if !BNSLIM_PPU_SPD
    public abstract class PPU_SPD { }
#endif
#if !BNSLIM_PPU_LOW
    public abstract class PPU_LOW { }
#endif
#if !BNSLIM_PPU_FMC
    public abstract class PPU_FMC { }
#endif
    public abstract class PPU_BFR { }
    public abstract class PPU_CUBE { }
    public abstract class PPU_CUBEX { }
    public abstract class PPU_EIL { }
    public abstract class PPU_LQ { }
    public abstract class PPU_ULQ { }
    public abstract class PPU_EXE { }
    public abstract class PPU_IMG
    {
        public abstract void SetImagineTarget(ImagineTargetConfig config, Action<ImagineCaptureData> captured);
        public abstract void ClearImagineTarget();
        public abstract void ResetFrameCaptures();
    }
    public class ImagineTargetConfig { public bool Enabled { get; set; } }
    public class ImagineCaptureData { public ushort PC, SP; public byte A, X, Y, P; }

    public abstract class APU_QN { public abstract void SetRegion(bool pal); public abstract void SetNonlinearMixing(bool enabled); }
    public abstract class NoteEventApu
    {
        public readonly struct NesNoteEvent { public string Channel => ""; public int Program => 0; public int MidiNote => 0; public int Velocity => 0; public bool On => false; }
        public event Action<NesNoteEvent>? NoteEvent;
        public bool SoundFontMode { get; set; }
        public abstract void Reset();
    }
    public abstract class APU_WF : NoteEventApu { }
    public abstract class APU_MNES : NoteEventApu { public bool IsSoundFontSynthAvailable => false; public bool IsNativeSoundFontActive => false; public string SoundFontStatus => ""; }
}

namespace NesEmulator.Mix
{
    using NesEmulator.Gb;

    internal static class EnhancedChips { public static bool IsRoute(string? id) => false; }
    internal abstract class GbLineCapture { public abstract void Clear(); }
    internal readonly record struct BridgeFrame(uint[] Argb, int Width, int Height);
    internal abstract class GbToNes { public object? Enhanced => null; public abstract BridgeFrame Render(BOARD_GB board, GbLineCapture cap); }
    internal abstract class GbToSnes { public abstract uint[] Render(BOARD_GB board, GbLineCapture cap); }
    internal abstract class WmsWideChip { public string SidesSummary => ""; }
}

#if !BNSLIM_GB_PPU_PGB
namespace NesEmulator.Gb
{
    internal interface IGbForeignView { uint[] Screen { get; } void Detach(); }
}
#endif

namespace NesEmulator.Snes { public abstract class APU_SFC { } internal static class WmsFile { public static bool HasMagic(byte[] rom) => false; } }

namespace NesEmulator.Sega
{
    public abstract class MdSoundUnit { }
    public interface ISmsSound { }
    public sealed class SegaOptions { }
    internal static class SegaRomFormat { public static NesEmulator.Systems.ConsoleKind? Detect(byte[] rom, string fileName) => null; }
}

namespace NesEmulator.X86
{
    internal static class PcDisks { public static bool IsDosProgram(byte[] rom, string fileName) => false; }
    internal static class VgaPictures { public static readonly (string, string)[] Chips = Array.Empty<(string, string)>(); }
    internal static class PcSound
    {
        public static readonly (string, string)[] AdlibEngineLabels = Array.Empty<(string, string)>();
        public static (string, string, string)[] CardOptions() => Array.Empty<(string, string, string)>();
    }
}
