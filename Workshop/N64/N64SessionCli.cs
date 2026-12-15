// [brokennes_int2] Workshop CLI for the N64 console; lands at Workshop/N64/N64SessionCli.cs (battery.ps1 4c runs it).
// --n64session rom [--frames N (default 1000: SM64 is black from power-on until about frame 700)] [--ppu MADCAT|PRDP]: ROM detection, N frames, the picture, a save state round trip
// (the frames after a load give the same pictures and sound as the first time), the battery, and the honest refusals. Exit 0 = all passed.

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NesEmulator.Systems;
using NesEmulator.N64;

namespace BrokenNes.Workshop.N64;

internal static class N64SessionCli
{
    private static string? Arg(string[] a, string k) { int i = Array.IndexOf(a, k); return i > 0 && i + 1 < a.Length ? a[i + 1] : null; }

    public static int Run(string[] args)
    {
        string path = args.Length > 1 ? args[1] : throw new ArgumentException("--n64session rom");
        int frames = Arg(args, "--frames") is string fr ? int.Parse(fr) : 1000;
        N64Host.Register();
        int fail = 0;
        void Check(bool ok, string what) { Console.WriteLine($"  {(ok ? "PASS" : "FAIL")} {what}"); if (!ok) fail++; }
        var data = File.ReadAllBytes(path);
        string name = Path.GetFileName(path);
        Check(RomDetect.Detect(data, name) == ConsoleKind.N64, $"{name} is detected as the Nintendo 64");
        Check(Consoles.FromKey("n64") == ConsoleKind.N64 && Consoles.Key(ConsoleKind.N64) == "n64", "key n64");
        string ppu = Arg(args, "--ppu") ?? CoreCatalog.Default(ConsoleKind.N64, CoreSlot.Ppu);
        using var s = new N64ConsoleSession(data, name, ppu, CoreCatalog.Default(ConsoleKind.N64, CoreSlot.Apu));
        Console.WriteLine($"  session: {s.Title} | {s.Description}, {s.FramesPerSecond:F2} fps, save {s.SaveType}");
        Check(s.GameId == Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant(), "GameId is the ROM's SHA-1");

        var buf = new short[16384];
        // Pictures and sound are hashed as two streams: after a load cor64 can hand a frame's samples out one ReadSamples
        // call later (same samples, same order), so a per-frame interleaved hash would differ where the machine does not.
        string Hash(int n, bool run)
        {
            using var hv = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            using var ha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            long samples = 0;
            void Drain() { int k; while ((k = s.ReadSamples(buf)) > 0) { samples += k; ha.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(buf.AsSpan(0, k))); } }
            for (int f = 0; f < n; f++)
            {
                s.SetPad(0, (f / 30 % 2) == 0 ? PadButtons.Start : PadButtons.A);   // a fixed input script
                s.RunFrame();
                Drain();
                hv.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(s.Frame.AsSpan(0, s.FrameWidth * s.FrameHeight)));
            }
            s.RunFrame(); Drain();   // one more frame, so samples handed out late are in both hashes
            return Convert.ToHexString(hv.GetHashAndReset())[..8] + Convert.ToHexString(ha.GetHashAndReset())[..8] + "/" + samples;
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Hash(frames, true);
        Console.WriteLine($"  {frames} frames in {sw.Elapsed.TotalSeconds:F1} s ({frames / sw.Elapsed.TotalSeconds:F1} fps); picture {s.FrameWidth}x{s.FrameHeight} shown {s.DisplayWidth} wide, {s.SampleRate} Hz");
        Check(s.Frame.Take(s.FrameWidth * s.FrameHeight).Distinct().Count() > 1, "the picture is not blank");

        Check(s.SupportsState, "save states supported");
        var st = s.SaveState();
        while (s.ReadSamples(buf) > 0) { }   // sound from before the snapshot (taking it flushes the AI) is not in it; cor64's SessionProbe check does the same
        Check(ConsoleStateFile.Peek(st).Console == ConsoleKind.N64, $"the state is an N64 ConsoleStateFile ({st.Length:N0} bytes)");
        string h1 = Hash(120, true);
        s.LoadState(st);
        string h2 = Hash(120, true);
        Check(h1 == h2, $"120 frames after a load are the same ({h1} / {h2})");
        bool refused = false;
        try { var bad = (byte[])st.Clone(); bad[bad.Length / 2] ^= 0xFF; s.LoadState(bad); } catch (InvalidDataException) { refused = true; }
        Check(refused, "a damaged state is refused with InvalidDataException");

        var save = s.ExportSave();
        Check(s.HasBattery && save != null && save.Length > 0, $"battery export ({save?.Length ?? 0} bytes)");
        s.ImportSave(save!);
        Check(s.ExportSave().SequenceEqual(save!), "battery import round trip");

        Check(!s.TrySwapCore(CoreSlot.Cpu, "COR64_X") && s.SwapRefusal(CoreSlot.Cpu, "COR64_X").Length > 0, $"CPU swap refused: {s.SwapRefusal(CoreSlot.Cpu, "COR64_X")}");
        Check(!s.TrySwapCore(CoreSlot.Ppu, "VGA"), $"another console's chip refused: {s.SwapRefusal(CoreSlot.Ppu, "VGA")}");
        // [n64_x64_only 2026-12-10] the engine: the x64 emitter on an x64 PC (the IL reference engine only under COR64_X64=0); on another host
        // (simulated here) the N64 is not offered, its ROM is still recognised and opening it says "N64 needs an x64 PC", no silent IL fallback
        bool il = Environment.GetEnvironmentVariable("COR64_X64") == "0";
        Check(cor64.Mips.R4300I.Interpreter.s_X64 == !il && Consoles.N64Engine == (il ? "IL reference engine (COR64_X64=0, developer switch)" : "x64 emitter"), $"engine: {Consoles.N64Engine}");
        string? why = Consoles.N64UnavailableWhy;
        Consoles.N64UnavailableWhy = "N64 needs an x64 PC (simulated)";
        string refusal = ""; try { ConsoleSessions.Create(ConsoleKind.N64, data, "", "", "", fileName: name); } catch (NotSupportedException e) { refusal = e.Message; }
        Check(!Consoles.IsAvailable(ConsoleKind.N64) && !Consoles.All.Contains(ConsoleKind.N64) && RomDetect.Detect(data, name) == ConsoleKind.N64 && refusal.StartsWith("N64 needs an x64 PC"),
            $"not x64: N64 not offered, its ROM still recognised, opening it says: {refusal}");
        Consoles.N64UnavailableWhy = why;
        Check(Consoles.IsAvailable(ConsoleKind.N64), "NEGATIVE: on this x64 PC it is offered again (the check can fail)");
        // [n64_l6 2026-12-15] unsupported peripherals are said, never silent: the Lite path (core lookup while the N64 is not offered) does not throw first
        Consoles.N64UnavailableWhy = "N64 needs an x64 PC (simulated)";
        string liteCore = ""; try { liteCore = CoreCatalog.Resolve(ConsoleKind.N64, CoreSlot.Cpu, null); } catch (Exception e) { liteCore = "threw " + e.GetType().Name; }
        Consoles.N64UnavailableWhy = why;
        Check(!liteCore.StartsWith("threw"), $"Lite path: the N64 core lookup works while the N64 is not offered ({liteCore}), so the x64 refusal is what is said");
        Check(s.LoadNotice == cor64.PIF.UnsupportedPeripherals.For(cor64.IO.SaveDb.GameCode(data), s.Core.Title, Environment.GetEnvironmentVariable("COR64_PIF_PAK")), $"this game's load notice: \"{s.LoadNotice}\"");
        Check(cor64.PIF.UnsupportedPeripherals.For("NPGE", "hey you, pikachu", null).Contains("Voice Recognition Unit")
            && cor64.PIF.UnsupportedPeripherals.For("ND6J", "", null).Contains("VRU"), "VRU games (Hey You Pikachu NPGE, Densha de Go 64 ND6J) are told");
        Check(cor64.PIF.UnsupportedPeripherals.For("NPOE", "POKEMON STADIUM", null).Contains("Transfer Pak") && cor64.PIF.UnsupportedPeripherals.For("NM8E", "MarioTennis", "none").Contains("Transfer Pak"),
            "Transfer Pak games (Pokemon Stadium, Mario Tennis) are told");
        Check(cor64.PIF.UnsupportedPeripherals.For("NPOE", "POKEMON STADIUM", "transfer").Length == 0 == cor64.PIF.TransferPak.Enabled, "COR64_PIF_PAK=transfer: the Transfer Pak is the user's choice, nothing is said");
        Check(cor64.PIF.UnsupportedPeripherals.For("NXXJ", "TETRIS 64", null).Contains("Bio Sensor"), "Bio Sensor (Tetris 64) is told");
        Check(cor64.PIF.UnsupportedPeripherals.For("NSME", "SUPER MARIO 64", null).Length == 0 && cor64.PIF.UnsupportedPeripherals.For("NFZE", "F-ZERO X", null).Length == 0,
            "NEGATIVE: SM64 and F-Zero X (only probes for the 64DD) say nothing");
        Check(RomDetect.UnsupportedN64Hardware(1000, "MarioArtist.ndd")?.Contains("64DD") == true && RomDetect.UnsupportedN64Hardware(0x3DEC800, "disk.bin")?.Contains("Mouse") == true
            && RomDetect.UnrecognisedMessage("x.ndd", 1000, new byte[1000]).StartsWith("Unsupported: this is a Nintendo 64DD disk") && RomDetect.UnsupportedN64Hardware(data.Length, name) == null,
            "a 64DD disk (.ndd or its image size) is refused with the 64DD / Mouse message; this cartridge is not");
        Console.WriteLine(fail == 0 ? "  n64session: ok" : $"  n64session: {fail} FAILED");
        return fail == 0 ? 0 : 1;
    }
}
