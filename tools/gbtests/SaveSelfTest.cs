using System.Security.Cryptography;
using System.Text.Json;
using NesEmulator.Gb;

/// <summary>
/// --save-selftest --rom &lt;cart&gt; --dir &lt;work dir&gt; --phase write|read (release round 2, 2026-12-12): the battery save and the
/// savestate of ANY cart survive a restart (the --rtc-selftest --rom pattern, generalised; the two phases run as two processes).
/// write: boot (model from the header), play a fixed input schedule for 900 frames, write game.sav (battery carts), pattern.sav
///        (the whole cart RAM filled with a known pattern) and game.state, then play 300 more frames and record the state hash.
/// read (a NEW process): game.sav and pattern.sav load into fresh boards and export unchanged (RAM; the clock footer is checked
///        by --rtc-selftest); a fresh board boots 600 frames on game.sav without an exception; game.state loads into a fresh
///        board and the same 300 frames end in the identical state (clock included).
/// Exit 0 = all pass.
/// </summary>
internal static class SaveSelfTest
{
    const int WarmFrames = 900, AfterFrames = 300;

    // Start taps (title screens) and A taps (menus / text), the same at a given frame number in both phases.
    static GbButtons Pad(int f) => (f % 120) switch { >= 0 and < 6 when f >= 240 => GbButtons.Start, >= 60 and < 66 when f >= 240 => GbButtons.A, _ => 0 };

    static BOARD_GB NewBoard(byte[] rom)
    {
        var cart = GbCartridge.Load(rom);
        return new BOARD_GB(cart, (rom[0x143] & 0x80) != 0 ? GbModel.Cgb : GbModel.Dmg);
    }

    static void Run(BOARD_GB b, ref int f, int n) { for (int i = 0; i < n; i++, f++) { b.Buttons = Pad(f); b.RunFrame(); } }

    static string Sha(byte[] d) => Convert.ToHexString(SHA1.HashData(d));

    public static int Run(string romPath, string dir, string phase)
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        var rom = File.ReadAllBytes(romPath);
        Directory.CreateDirectory(dir);
        string P(string n) => Path.Combine(dir, n);
        var b = NewBoard(rom);
        int ramLen = b.Cart.Ram.Length;
        Console.WriteLine($"{Path.GetFileName(romPath)}: {b.Cart.MapperName}, RAM {ramLen}, battery {b.Cart.HasBattery}, RTC {b.Cart.HasRtc}, phase {phase}");
        if (phase == "write")
        {
            int f = 0;
            Run(b, ref f, WarmFrames);
            if (b.Cart.HasBattery && ramLen > 0)
            {
                var sav = b.ExportSave();
                File.WriteAllBytes(P("game.sav"), sav);
                var pat = (byte[])sav.Clone();
                for (int i = 0; i < ramLen; i++) pat[i] = (byte)(i * 131 + (i >> 8) * 7 + 0x5A);
                File.WriteAllBytes(P("pattern.sav"), pat);
                Console.WriteLine($"INFO game wrote {sav.AsSpan(0, ramLen).ToArray().Count(x => x != 0 && x != 0xFF)} non-blank RAM bytes by frame {WarmFrames}");
            }
            File.WriteAllBytes(P("game.state"), b.SaveState());
            Run(b, ref f, AfterFrames);
            File.WriteAllText(P("expect.json"), JsonSerializer.Serialize(new { frame = WarmFrames, after = Sha(b.SaveState()) }));
            Console.WriteLine("WRITE DONE");
            return 0;
        }
        var exp = JsonDocument.Parse(File.ReadAllText(P("expect.json"))).RootElement;
        if (b.Cart.HasBattery && ramLen > 0)
        {
            foreach (var name in new[] { "game.sav", "pattern.sav" })
            {
                var sav = File.ReadAllBytes(P(name));
                var nb = NewBoard(rom);
                nb.ImportSave(sav);
                Check(nb.ExportSave().AsSpan(0, ramLen).SequenceEqual(sav.AsSpan(0, ramLen)), $"{name}: battery RAM ({ramLen} bytes) round-trips across the restart");
            }
            var boot = NewBoard(rom); boot.ImportSave(File.ReadAllBytes(P("game.sav")));
            try { int g = 0; Run(boot, ref g, 600); Check(true, "boots 600 frames on its own battery file"); }
            catch (Exception e) { Check(false, "boot on its battery file threw " + e.GetType().Name + ": " + e.Message); }
        }
        else Console.WriteLine("INFO no battery RAM: battery check not applicable");
        var s = NewBoard(rom);
        s.LoadState(File.ReadAllBytes(P("game.state")));
        int fr = exp.GetProperty("frame").GetInt32();
        Run(s, ref fr, AfterFrames);
        Check(Sha(s.SaveState()) == exp.GetProperty("after").GetString(), $"savestate reloaded after the restart runs {AfterFrames} frames identically");
        Console.WriteLine(fails == 0 ? "SAVE SELFTEST PASS" : $"SAVE SELFTEST FAIL ({fails})");
        return fails == 0 ? 0 : 1;
    }
}
