// Every member hosts may rely on (docs/slim-library.md, "The stable calls"), called by name and checked. Do not "fix" this file to follow a rename: a rename here breaks the hosts.
using NesEmulator;
using NesEmulator.Systems;

if (args.Length == 2 && args[0] == "--write-roms") { Directory.CreateDirectory(args[1]); File.WriteAllBytes(Path.Combine(args[1], "tiny.nes"), TinyRoms.Nes()); File.WriteAllBytes(Path.Combine(args[1], "tiny.gb"), TinyRoms.GameBoy()); return 0; }

int checks = 0, failed = 0;
void Check(bool ok, string what) { checks++; if (!ok) { failed++; Console.WriteLine("FAIL " + what); } }
void Refuses<T>(Action a, string says, string what) where T : Exception
{
    try { a(); Check(false, what + ": not refused"); }
    catch (T e) { Check(e.Message.Contains(says, StringComparison.OrdinalIgnoreCase), $"{what}: refused with '{e.Message}'"); }
}
static ulong Hash(ReadOnlySpan<byte> d) { ulong h = 14695981039346656037; foreach (byte b in d) h = (h ^ b) * 1099511628211; return h; }

// ---- names and numbers
Check((int)ConsoleKind.Nes == 0 && (int)ConsoleKind.GameBoy == 2 && (int)ConsoleKind.GameBoyColor == 3, "ConsoleKind values");
Check((int)CoreSlot.Cpu == 0 && (int)CoreSlot.Ppu == 1 && (int)CoreSlot.Apu == 2, "CoreSlot values");
Check(((int)PadButtons.Up, (int)PadButtons.Down, (int)PadButtons.Left, (int)PadButtons.Right, (int)PadButtons.A, (int)PadButtons.B, (int)PadButtons.Start, (int)PadButtons.Select) == (1, 2, 4, 8, 16, 32, 1024, 2048), "PadButtons values");
foreach (var k in new[] { ConsoleKind.GameBoy, ConsoleKind.GameBoyColor })
    foreach (var s in new[] { CoreSlot.Cpu, CoreSlot.Ppu, CoreSlot.Apu }) Check(CoreCatalog.Default(k, s) == "GB", $"CoreCatalog.Default({k}, {s})");
foreach (var s in new[] { CoreSlot.Cpu, CoreSlot.Ppu, CoreSlot.Apu }) Check(CoreCatalog.Default(ConsoleKind.Nes, s) == "FIX", $"CoreCatalog.Default(Nes, {s})");
Type[] classes =
{
    typeof(CPU_FIX), typeof(PPU_FIX), typeof(APU_FIX),
#if !SLIM   // in the slim library these are there only when BrokenNesSlimCores names them
    typeof(CPU_LOW), typeof(PPU_LOW), typeof(APU_LOW), typeof(CPU_BAT_NOFR), typeof(PPU_NOFR), typeof(APU_NOFR),
#endif
    typeof(CPU_SPD), typeof(PPU_SPD), typeof(APU_SPD),
};

// ---- the NES
NES Start(string cpu, string ppu, string apu)
{
    var n = new NES();
    n.LoadROM(TinyRoms.Nes());
    Check(!n.IsCrashed(), "NES.LoadROM: " + n.GetCrashInfo());
    bool c = n.SetCpuCore(cpu), p = n.SetPpuCore(ppu), a = n.SetApuCore(apu);
    Check(c && p && a, $"NES.Set*Core {cpu}/{ppu}/{apu}: {c} {p} {a}");
    return n;
}
var pcm = new float[16384];
(ulong picture, double loud, int samples) Play(NES n, int frames, bool a)
{
    ulong h = 0; double loud = 0; int total = 0;
    var pad = new bool[8]; pad[0] = a;
    for (int f = 0; f < frames; f++)
    {
        n.SetInput(pad);
        n.RunFrame();
        byte[] fb = n.GetFrameBuffer();
        Check(fb.Length == 256 * 240 * 4, "NES.GetFrameBuffer length");
        int got = n.ActiveApu!.ReadSamples(pcm.AsSpan());
        for (int i = 0; i < got; i++) loud += Math.Abs(pcm[i]);
        total += got; h = h * 31 + Hash(fb);
    }
    return (h, loud, total);
}
foreach (var set in classes.Select(t => t.Name).Where(t => t.StartsWith("CPU_")).Select(t => t[4..]))
{
    string plain = set.Replace("BAT_", "");
    var n = Start(set, plain, plain);
    Check(n.GetCpuCoreId() == "CPU_" + set && n.GetPpuCoreId() == "PPU_" + plain && n.GetApuCoreId() == "APU_" + plain, $"core ids after choosing {set}");
    Check(n.ActiveApu!.GetSampleRate() is >= 8000 and <= 96000, "IAPU.GetSampleRate");
    Play(n, 30, false);
    var quiet = Play(n, 20, false); var held = Play(n, 20, true);
    Check(quiet.picture != held.picture, $"{set}: button A changes the picture");
    Check(quiet.loud > 0 && quiet.samples > 0, $"{set}: the note sounds");
    Check(!n.IsCrashed() && n.GetCrashInfo().Length == 0, $"{set}: IsCrashed / GetCrashInfo");
    if (set != "FIX") continue;
    string state = n.SaveState();
    Check(state.StartsWith("{") && state.Contains("\"cpuCoreId\":\"CPU_FIX\""), "NES.SaveState");
    var one = Play(n, 30, true); string end = n.SaveState();
    n.LoadState(state); Play(n, 1, false);
    n.LoadState(state); var two = Play(n, 30, true);
    Check(n.SaveState() == end, "NES.LoadState: the same frames give the same state"); Check(one.samples > 0 && two.samples > 0, "sound after NES.LoadState");
    Check(!n.SetCpuCore("NOPE") && !n.SetPpuCore("NOPE") && !n.SetApuCore("NOPE") && n.GetCpuCoreId() == "CPU_FIX", "an unknown core id returns false and changes nothing");
#if SLIM
    Check(!n.SetApuCore("NOFR") && !n.SetCpuCore("BAT_NOFR") && !n.SetPpuCore("NOFR") && !n.SetPpuCore("BFR") && !n.SetApuCore("WF"), "cores left out return false");
    Check(n.GetApuCoreIds().SequenceEqual(new[] { "FIX", "SPD" }) && n.GetCpuCoreIds().SequenceEqual(new[] { "FIX", "SPD" }) && n.GetPpuCoreIds().SequenceEqual(new[] { "FIX", "SPD" }), "only the built cores are listed: " + string.Join(",", n.GetPpuCoreIds()));
    Refuses<NotSupportedException>(() => n.LoadState(state.Replace("APU_FIX", "APU_NOFR")), "'NOFR' is not in this build", "a state made on a core left out");
    Refuses<NotSupportedException>(() => n.SetPpuCore(Bus.PpuCore.CUBE), "'CUBE' is not in this build", "NES.SetPpuCore(enum) of a core left out");
#endif
}
{
    var bad = TinyRoms.Nes(); bad[6] = 0xF0; bad[7] = 0xE0;   // mapper 239
    var n = new NES(); n.LoadROM(bad);
    Check(n.IsCrashed() && n.GetCrashInfo().Contains("not supported"), "an unsupported mapper: IsCrashed and GetCrashInfo say so");
}

{
    // the memory the first chosen picture core starts with is part of every save state, so it has to be the same in both libraries: 2 KB of video memory (also on a four-screen cartridge) and this palette
    var four = TinyRoms.Nes(); four[6] |= 8;
    var n = new NES();
    for (int game = 0; game < 2; game++)
    {
        n.LoadROM(four); n.SetCpuCore("SPD"); n.SetPpuCore("SPD"); n.SetApuCore("SPD");
        using var doc = System.Text.Json.JsonDocument.Parse(n.SaveState());
        using var ppu = System.Text.Json.JsonDocument.Parse(doc.RootElement.GetProperty("ppu").GetString()!);
        Check(ppu.RootElement.GetProperty("vram").GetBytesFromBase64().Length == 2048, $"game {game}: the video memory SPD starts with is 2 KB, is {ppu.RootElement.GetProperty("vram").GetBytesFromBase64().Length}");
        Check(ppu.RootElement.GetProperty("palette").ToString().Contains("15,20,36,52") || ppu.RootElement.GetProperty("palette").ToString().Contains("15, 20, 36, 52"), $"game {game}: the palette SPD starts with: {ppu.RootElement.GetProperty("palette")}");
        n.RunFrame(); n.RunFrame();
    }
}

// ---- the Game Boy
foreach (var k in new[] { ConsoleKind.GameBoy, ConsoleKind.GameBoyColor })
{
    IConsoleSession s = ConsoleSessions.Create(k, TinyRoms.GameBoy(), CoreCatalog.Default(k, CoreSlot.Cpu), CoreCatalog.Default(k, CoreSlot.Ppu), CoreCatalog.Default(k, CoreSlot.Apu));
    Check(s is GbSession, "ConsoleSessions.Create gives a GbSession");
    Check(new GbSession(TinyRoms.GameBoy(), k, "GB", "GB", "GB").Console == k, "new GbSession(rom, console, cpu, ppu, apu)");
    var buf = new short[16384];
    (ulong h, long loud) Run(int frames, PadButtons b)
    {
        ulong h = 0; long loud = 0;
        for (int f = 0; f < frames; f++)
        {
            s.SetPad(0, b); s.RunFrame();
            uint[] px = s.Frame;
            Check(s.FrameWidth == 160 && s.FrameHeight == 144 && px.Length >= 160 * 144, "IConsoleSession.Frame, FrameWidth, FrameHeight");
            h = h * 31 + Hash(System.Runtime.InteropServices.MemoryMarshal.AsBytes(px.AsSpan(0, s.FrameWidth * s.FrameHeight)));
            int n = s.ReadSamples(buf); for (int i = 0; i < n; i++) loud += Math.Abs((int)buf[i]);
        }
        return (h, loud);
    }
    Run(10, 0);
    var quiet = Run(10, 0); var held = Run(10, PadButtons.A);
    Check(quiet.h != held.h, $"{k}: button A changes the picture"); Check(quiet.loud + held.loud > 0, $"{k}: the note sounds");
    Check(s.SampleRate is >= 8000 and <= 192000, "IConsoleSession.SampleRate"); Check(Math.Abs(s.FramesPerSecond - 59.7275) < 0.01, "IConsoleSession.FramesPerSecond");
    byte[] state = s.SaveState();
    var one = Run(20, PadButtons.A); s.LoadState(state); var two = Run(20, PadButtons.A);
    Check(one.h == two.h, $"{k}: SaveState / LoadState: the same frames again");
    Refuses<InvalidDataException>(() => s.LoadState(new byte[] { 1, 2, 3 }), "", "a damaged Game Boy state");
#if SLIM
    Refuses<NotSupportedException>(() => ConsoleSessions.Create(k, TinyRoms.GameBoy(), "GB", "GB", "VBA"), "'VBA' is not in this build", "a Game Boy sound core left out");
    Refuses<NotSupportedException>(() => ConsoleSessions.Create(k, TinyRoms.GameBoy(), "GB", "NES:FIX", "GB"), "'NES:FIX' is not in this build", "a picture bridge left out");
    Refuses<NotSupportedException>(() => ConsoleSessions.Create(k, TinyRoms.GameBoy(), "65816", "GB", "GB"), "'65816' is not in this build", "a CPU bridge left out");
    Check(!s.TrySwapCore(CoreSlot.Apu, "GBS"), "TrySwapCore to a core left out returns false");
#endif
}
#if SLIM
Refuses<NotSupportedException>(() => ConsoleSessions.Create(ConsoleKind.Snes, new byte[65536], "SFC", "SFC", "SFC"), "SNES is not in this build", "a console left out");
Refuses<NotSupportedException>(() => CoreCatalog.Default(ConsoleKind.Snes, CoreSlot.Cpu), "SNES is not in this build", "CoreCatalog of a console left out");
Check(Consoles.All.SequenceEqual(new[] { ConsoleKind.Nes, ConsoleKind.GameBoy, ConsoleKind.GameBoyColor }), "Consoles.All");
#endif
#if SLIM
const string Library = "slim";
#else
const string Library = "full";
#endif
Console.WriteLine($"{(failed == 0 ? "PASS" : "FAILED")}: {checks} checks, {failed} failed ({Library} library)");
return failed == 0 ? 0 : 1;
