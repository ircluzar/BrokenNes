using System;
using System.Collections.Generic;
using System.Linq;

namespace NesEmulator.Systems;

/// <summary>
/// What the slim library (BrokenNesSlim=true, docs/slim-library.md) holds, and the words for what it does not. Everything that picks a core goes through here or through
/// <see cref="CoreRegistry"/>, so a core that was not compiled in is refused by name and never replaced by another one.
/// </summary>
public static class SlimLibrary
{
    private static readonly string[] GbCpu =
    {
        "GB", "GB-HALF", "GB-2X", "GB-NESCLOCK", "GB-SNESCLOCK",
#if BNSLIM_GB_CPU_GNUB
        "GB-GNUB",
#endif
    };
    private static readonly string[] GbPpu =
    {
        "GB",
#if BNSLIM_GB_PPU_SB01
        "SB01",
#endif
#if BNSLIM_GB_PPU_PGB
        "PGB",
#endif
    };
    private static readonly string[] GbApu =
    {
        "GB",
#if BNSLIM_GB_APU_GNUB
        "GNUB",
#endif
#if BNSLIM_GB_APU_VBA
        "VBA",
#endif
#if BNSLIM_GB_APU_MGB
        "MGB",
#endif
    };

    public static bool HasConsole(ConsoleKind k) => k is ConsoleKind.Nes or ConsoleKind.GameBoy or ConsoleKind.GameBoyColor;

    public static string NoConsole(ConsoleKind k) => $"the {Consoles.DisplayName(k)} is not in this build: the slim library holds the NES and the Game Boy only (build the full library for the others)";

    /// <summary>The core ids this build holds for a console's slot.</summary>
    public static IReadOnlyList<string> CoreIds(ConsoleKind console, CoreSlot slot)
    {
        if (console == ConsoleKind.Nes) return slot switch { CoreSlot.Cpu => CoreRegistry.CpuIds, CoreSlot.Ppu => CoreRegistry.PpuIds, _ => CoreRegistry.ApuIds };
        if (!HasConsole(console)) return Array.Empty<string>();
        return slot switch { CoreSlot.Cpu => GbCpu, CoreSlot.Ppu => GbPpu, _ => GbApu };
    }

    public static bool HasCore(ConsoleKind console, CoreSlot slot, string? id) => id != null && CoreIds(console, slot).Contains(id, StringComparer.OrdinalIgnoreCase);

    public static string NoCore(ConsoleKind console, CoreSlot slot, string? id) =>
        $"the {Consoles.DisplayName(console)} {slot.ToString().ToUpperInvariant()} core '{id}' is not in this build; it holds: {string.Join(", ", CoreIds(console, slot))} (name more with BrokenNesSlimCores when building)";

    internal static List<CoreOption> OnlyBuilt(ConsoleKind console, CoreSlot slot, List<CoreOption> all)
    {
        if (!HasConsole(console)) throw new NotSupportedException(NoConsole(console));
        return all.Where(o => HasCore(console, slot, o.Id)).ToList();
    }

    internal static void RequireGameBoy(string cpu, string ppu, string apu)
    {
        Require(ConsoleKind.GameBoy, CoreSlot.Cpu, cpu); Require(ConsoleKind.GameBoy, CoreSlot.Ppu, ppu); Require(ConsoleKind.GameBoy, CoreSlot.Apu, apu);
    }

    // The full library's board starts on PPU_FMC and hands its state to the core that is chosen, so every game starts with that core's palette memory. Without PPU_FMC the first core gets the same
    // bytes here: a game then runs picture for picture and state for state as in the full library.
    private static readonly byte[] FmcPalette =
    {
        0x0F, 0x00, 0x10, 0x30, 0x0F, 0x06, 0x16, 0x26, 0x0F, 0x0A, 0x1A, 0x2A, 0x0F, 0x02, 0x12, 0x22,
        0x0F, 0x14, 0x24, 0x34, 0x0F, 0x07, 0x17, 0x27, 0x0F, 0x13, 0x23, 0x33, 0x0F, 0x15, 0x25, 0x35,
    };
    internal static void PowerOnPalette(IPPU ppu)
    {
        if (ppu.GetState() is not PpuSharedState s) return;
        s.palette = (byte[])FmcPalette.Clone();
        ppu.SetState(s);
    }

    /// <summary>The start state's video memory as PPU_FMC hands it to the first chosen core: 2 KB. PPU_FIX makes it 4 KB on a four-screen cartridge, and another core would keep that size.</summary>
    internal static void PowerOnMemory(object state) { if (state is PpuSharedState { vram.Length: > 2048 } s) s.vram = new byte[2048]; }

    /// <summary>The cores a NES save state names (type names such as CPU_FIX; empty in a state older than them).</summary>
    public static void RequireNes(string cpu, string ppu, string apu)
    {
        static string Id(string type, string prefix) => type.Length == 0 ? "(not named: a very old state)" : CoreRegistry.ExtractSuffix(type, prefix);
        Require(ConsoleKind.Nes, CoreSlot.Cpu, Id(cpu, "CPU_")); Require(ConsoleKind.Nes, CoreSlot.Ppu, CoreRegistry.MigratePpuId(Id(ppu, "PPU_"))); Require(ConsoleKind.Nes, CoreSlot.Apu, Id(apu, "APU_"));
    }

    /// <summary>Throws, naming the core and what the build holds, when the core is not in it.</summary>
    public static void Require(ConsoleKind console, CoreSlot slot, string? id)
    {
        if (!HasCore(console, slot, id)) throw new NotSupportedException(NoCore(console, slot, id));
    }
}
