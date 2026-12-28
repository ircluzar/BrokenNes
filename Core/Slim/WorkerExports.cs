using System;
using System.Linq;
using System.Runtime.InteropServices.JavaScript;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NesEmulator.Systems;

namespace NesEmulator.Slim;

/// <summary>
/// The slim library's calls for JavaScript (docs/slim-library.md): one machine, driven from a Web Worker. No page, canvas, audio device, timer or thread: the host asks for a frame and
/// copies the picture and the sound out of WebAssembly memory. A call that can fail returns false (or null) and <see cref="Error"/> says why, in words; it never throws into JavaScript and never puts
/// another core in the place of the one asked for.
/// </summary>
public static partial class WorkerExports
{
    private static NES? nes;
    private static IConsoleSession? session;
    private static string error = "";
    private static readonly bool[] nesPad1 = new bool[8], nesPad2 = new bool[8];

    // the sound of the last frame: 32-bit float, interleaved. Pinned: JavaScript reads it by address.
    private static readonly float[] sound = GC.AllocateUninitializedArray<float>(16384, pinned: true);
    private static readonly short[] sound16 = new short[16384];
    private static int soundLength;
    // the Game Boy's picture, pinned while its array stays the same
    private static System.Runtime.InteropServices.GCHandle picturePin;
    private static uint[]? pinned;

    private static bool Fail(string why) { error = why; return false; }
    private static bool Try(Action a) { try { a(); error = ""; return true; } catch (Exception e) { return Fail(e.Message.Length > 0 ? e.Message : e.GetType().Name); } }
    private const string NoGame = "no game is loaded";
    private static bool Loaded => nes != null || session != null;

    /// <summary>Why the last call that failed did; empty after one that worked.</summary>
    [JSExport] public static string Error() => error;

    /// <summary>The cores this build holds for "nes", "gb" or "gbc", as JSON: {"cpu":["FIX","SPD"],"ppu":[...],"apu":[...]}.</summary>
    [JSExport]
    public static string Cores(string console)
    {
        string json = "";
        Try(() =>
        {
            var k = Kind(console);
            string L(CoreSlot s) => "[" + string.Join(",", SlimLibrary.CoreIds(k, s).Select(i => "\"" + i + "\"")) + "]";
            json = $"{{\"cpu\":{L(CoreSlot.Cpu)},\"ppu\":{L(CoreSlot.Ppu)},\"apu\":{L(CoreSlot.Apu)}}}";
        });
        return json;
    }

    private static ConsoleKind Kind(string console) => console?.ToLowerInvariant() switch
    {
        "nes" => ConsoleKind.Nes, "gb" => ConsoleKind.GameBoy, "gbc" => ConsoleKind.GameBoyColor,
        _ => throw new ArgumentException($"unknown console '{console}': this library runs nes, gb and gbc"),
    };

    /// <summary>Starts a game on the named cores, from power-on. console: "nes", "gb" or "gbc". An empty core id is the console's default (FIX; GB). The game before it is gone only when this one started.</summary>
    [JSExport]
    public static bool Load(string console, byte[] rom, string cpu, string ppu, string apu) => Try(() =>
    {
        var k = Kind(console);
        cpu = Pick(k, CoreSlot.Cpu, cpu); ppu = Pick(k, CoreSlot.Ppu, ppu); apu = Pick(k, CoreSlot.Apu, apu);
        if (k == ConsoleKind.Nes)
        {
            if (rom.Length < 16 || rom[0] != 'N' || rom[1] != 'E' || rom[2] != 'S' || rom[3] != 0x1A) throw new ArgumentException("this is not a NES ROM (no iNES header)");
            var n = new NES();
            n.LoadROM(rom);
            if (n.IsCrashed()) throw new NotSupportedException(n.UnsupportedMapperMessage ?? n.GetCrashInfo());
            Apply(n, cpu, ppu, apu);
            nes?.ReleaseFrameBufferPin();
            nes = n; session = null;
        }
        else
        {
            var s = ConsoleSessions.Create(k, rom, cpu, ppu, apu);
            nes?.ReleaseFrameBufferPin();
            session = s; nes = null;
        }
        soundLength = 0;
    });

    private static string Pick(ConsoleKind k, CoreSlot slot, string id)
    {
        if (string.IsNullOrEmpty(id)) id = CoreCatalog.Default(k, slot);
        SlimLibrary.Require(k, slot, id);
        return id;
    }

    private static void Apply(NES n, string cpu, string ppu, string apu)
    {
        if (!n.SetCpuCore(cpu)) throw new InvalidOperationException($"the CPU core {cpu} did not start");
        if (!n.SetPpuCore(ppu)) throw new InvalidOperationException($"the PPU core {ppu} did not start");
        if (!n.SetApuCore(apu)) throw new InvalidOperationException($"the APU core {apu} did not start");
    }

    /// <summary>Changes the cores while the game runs. All three are checked before the first is changed; an empty id is the default.</summary>
    [JSExport]
    public static bool SetCores(string cpu, string ppu, string apu) => Try(() =>
    {
        if (!Loaded) throw new InvalidOperationException(NoGame);
        var k = nes != null ? ConsoleKind.Nes : session!.Console;
        cpu = Pick(k, CoreSlot.Cpu, cpu); ppu = Pick(k, CoreSlot.Ppu, ppu); apu = Pick(k, CoreSlot.Apu, apu);
        if (nes != null) { Apply(nes, cpu, ppu, apu); return; }
        foreach (var (slot, id) in new[] { (CoreSlot.Cpu, cpu), (CoreSlot.Ppu, ppu), (CoreSlot.Apu, apu) })
            if (!session!.TrySwapCore(slot, id)) throw new InvalidOperationException(session.SwapRefusal(slot, id));
    });

    /// <summary>What is running, for a status line; empty with no game.</summary>
    [JSExport] public static string Description() => nes != null ? $"NES | {nes.GetCpuCoreId()} | {nes.GetPpuCoreId()} | {nes.GetApuCoreId()}" : session?.Description ?? "";

    /// <summary>One controller (0 or 1), the bits of <see cref="PadButtons"/>: 1 Up, 2 Down, 4 Left, 8 Right, 16 A, 32 B, 1024 Start, 2048 Select. Held until the next call.</summary>
    [JSExport]
    public static void SetPad(int player, int buttons)
    {
        var b = (PadButtons)buttons;
        if (nes == null) { session?.SetPad(player, b); return; }
        if (player is not (0 or 1)) return;
        var p = player == 0 ? nesPad1 : nesPad2;
        p[0] = (b & PadButtons.A) != 0; p[1] = (b & PadButtons.B) != 0; p[2] = (b & PadButtons.Select) != 0; p[3] = (b & PadButtons.Start) != 0;
        p[4] = (b & PadButtons.Up) != 0; p[5] = (b & PadButtons.Down) != 0; p[6] = (b & PadButtons.Left) != 0; p[7] = (b & PadButtons.Right) != 0;
        if (player == 0) nes.SetInput(p); else nes.SetInputs(nesPad1, p);
    }

    /// <summary>Runs one frame. False when the game crashed the machine (a jam opcode) or none is loaded.</summary>
    [JSExport]
    public static bool RunFrame()
    {
        try
        {
            if (nes != null)
            {
                nes.RunFrame();
                soundLength = nes.ActiveApu!.ReadSamples(sound);
                if (nes.IsCrashed()) return Fail(nes.GetCrashInfo());
            }
            else if (session != null)
            {
                session.RunFrame();
                int n = session.ReadSamples(sound16);
                for (int i = 0; i < n; i++) sound[i] = sound16[i] * (1f / 32768f);
                soundLength = n;
            }
            else return Fail(NoGame);
            error = "";
            return true;
        }
        catch (Exception e) { soundLength = 0; return Fail(e.Message); }
    }

    // ---- the picture and the sound of the last frame, by address in WebAssembly memory. Ask again after every frame: an array can move to a new address, and the memory itself can grow.

    /// <summary>Where the picture is (<see cref="PictureLength"/> bytes, rows from the top); 0 with no game.</summary>
    [JSExport]
    public static int PictureAddress()
    {
        if (nes != null) return nes.GetFrameBufferAddress(out _);
        if (session == null) return 0;
        var f = session.Frame;
        if (!ReferenceEquals(f, pinned))
        {
            if (picturePin.IsAllocated) picturePin.Free();
            picturePin = System.Runtime.InteropServices.GCHandle.Alloc(f, System.Runtime.InteropServices.GCHandleType.Pinned); pinned = f;
        }
        return (int)picturePin.AddrOfPinnedObject();
    }
    [JSExport] public static int PictureWidth() => nes != null ? 256 : session?.FrameWidth ?? 0;
    [JSExport] public static int PictureHeight() => nes != null ? 240 : session?.FrameHeight ?? 0;
    [JSExport] public static int PictureLength() => PictureWidth() * PictureHeight() * 4;
    /// <summary>The order of a pixel's four bytes in memory: "rgba" (NES) or "bgra" (Game Boy).</summary>
    [JSExport] public static string PictureFormat() => nes != null ? "rgba" : "bgra";

    /// <summary>Where the sound is: <see cref="SoundLength"/> 32-bit floats, interleaved when <see cref="SoundChannels"/> is 2.</summary>
    [JSExport] public static unsafe int SoundAddress() { fixed (float* p = sound) return (int)p; }
    [JSExport] public static int SoundLength() => soundLength;
    [JSExport] public static int SoundChannels() => nes != null ? 1 : 2;
    [JSExport] public static int SoundRate() => nes != null ? nes.GetAudioSampleRate() : session?.SampleRate ?? 0;
    /// <summary>Frames a second the console makes (NES 60.0988, Game Boy 59.7275).</summary>
    [JSExport] public static double FramesPerSecond() => nes != null ? 39375000.0 / 11 * 6 / 4 / (341 * 262 - 0.5) : session?.FramesPerSecond ?? 0;

    /// <summary>The reset button.</summary>
    [JSExport] public static bool Reset() => Try(() => { if (!Loaded) throw new InvalidOperationException(NoGame); if (nes != null) nes.Reset(); else session!.Reset(); });

    // ---- save states: between frames; for the same game, on cores this build holds

    /// <summary>The whole machine; null on failure. The ROM is not in it.</summary>
    [JSExport]
    public static byte[]? SaveState()
    {
        byte[]? s = null;
        Try(() =>
        {
            if (!Loaded) throw new InvalidOperationException(NoGame);
            s = nes != null ? Encoding.UTF8.GetBytes(nes.SaveState()) : session!.SaveState();
            if (s.Length == 0) { s = null; throw new InvalidOperationException("the machine gave no state"); }
        });
        return s;
    }

    /// <summary>Puts a state back. Refused, with the machine left as it was, for another game, a damaged state or a core this build does not hold.
    /// The NES also changes to the cores the state was made on; the Game Boy asks for the same ones.</summary>
    [JSExport]
    public static bool LoadState(byte[] state) => Try(() =>
    {
        if (!Loaded) throw new InvalidOperationException(NoGame);
        if (nes == null) { session!.LoadState(state); return; }
        string json = Encoding.UTF8.GetString(state), cpu, ppu, apu, hash;
        try
        {
            using var doc = JsonDocument.Parse(json);
            string S(string name) => doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            cpu = S("cpuCoreId"); ppu = S("ppuCoreId"); apu = S("apuCoreId"); hash = S("romHash");
            if (S("cpu").Length == 0 || S("ppu").Length == 0) throw new JsonException();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { throw new System.IO.InvalidDataException("this is not a NES save state, or it is damaged"); }
        if (hash.Length > 0 && !hash.Equals(Convert.ToHexString(SHA256.HashData(nes.RomFile!)), StringComparison.OrdinalIgnoreCase)) throw new System.IO.InvalidDataException("this save state belongs to another game");
        SlimLibrary.RequireNes(cpu, ppu, apu);
        nes.LoadState(json);
    });

    // ---- the cartridge's own save (battery memory)

    [JSExport] public static bool HasBattery() => nes != null ? nes.HasBatteryFlag : session?.HasBattery ?? false;

    /// <summary>The cartridge's save memory; null when it has none (no error) or on failure.</summary>
    [JSExport]
    public static byte[]? ExportSave()
    {
        byte[]? s = null;
        Try(() =>
        {
            if (!HasBattery()) return;
            if (nes == null) { s = session!.ExportSave(); return; }
            if (nes.HasMapperBatteryMemory) { s = nes.ExportMapperBatteryMemory(); return; }   // a board that saves in its own flash (mapper 30)
            s = new byte[nes.GetPrgRamSize()];
            for (int i = 0; i < s.Length; i++) s[i] = nes.PeekPrgRam(i);
        });
        return s;
    }

    /// <summary>Puts a cartridge's save back: right after <see cref="Load"/>, before the first frame.</summary>
    [JSExport]
    public static bool ImportSave(byte[] data) => Try(() =>
    {
        if (!Loaded) throw new InvalidOperationException(NoGame);
        if (!HasBattery()) throw new InvalidOperationException("this cartridge has no battery");
        if (nes == null) { session!.ImportSave(data); return; }
        if (nes.HasMapperBatteryMemory)
        {
            var r = nes.ImportMapperBatteryMemory(data);
            if (r != NonVolatileImportResult.Applied) throw new System.IO.InvalidDataException($"the cartridge did not take this save ({r})");
            return;
        }
        if (data.Length != nes.GetPrgRamSize()) throw new System.IO.InvalidDataException($"this save is {data.Length} bytes; the cartridge has {nes.GetPrgRamSize()}");
        for (int i = 0; i < data.Length; i++) nes.PokePrgRam(i, data[i]);
    });
}
