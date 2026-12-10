// [brokennes_int2] Registers the N64 with BrokenNes's ConsoleSessions (registration.patch adds the hooks). Lands at
// Windows/NesEmulator/n64/N64Host.cs. Only the hosts that reference cor64 call it (desktop, Workshop, BrokenDev MCP).

using NesEmulator.Systems;
using cor64.Cores;

namespace NesEmulator.N64;

public static class N64Host
{
    /// <summary>Offers the N64: ROM detection, menus and ConsoleSessions.Create. Safe to call more than once.</summary>
    public static void Register()
    {
        // [n64_x64_only, decided 2026-12-10] the N64 runs on the x64 emitter only: offered on x64 Windows PCs. Elsewhere the console says
        // "N64 needs an x64 PC" instead of falling back silently to the slow portable IL engine. That IL engine stays the exact reference,
        // reachable only by the developer switch COR64_X64=0 (any host; the gate's IL pass uses it).
        bool ilReference = Environment.GetEnvironmentVariable("COR64_X64") == "0";
        Consoles.N64UnavailableWhy = cor64.Mips.X64.ExecMem.Supported || ilReference ? null
            : $"N64 needs an x64 PC (Windows on x64); this one is {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}";
        Consoles.N64Engine = ilReference ? "IL reference engine (COR64_X64=0, developer switch)" : "x64 emitter";
        ConsoleSessions.N64Factory = (rom, fileName, ppu, apu) => new N64ConsoleSession(rom, fileName, ppu, apu);
        ConsoleSessions.N64PpuAvailable = id => N64Cores.IsAvailable(N64Slot.Ppu, id);
        Consoles.N64Enabled = true;
    }

    /// <summary>The cor64 debug target (named memory domains, registers, disassembly, symbols) for a running N64 session.</summary>
    public static cor64.Debug.N64DebugTarget DebugTarget(N64ConsoleSession s, ulong romSize) => new(s.Core, romSize);
}
