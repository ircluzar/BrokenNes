using NesEmulator.Gb;

/// <summary>
/// --rtc-selftest [--rom &lt;MBC3+RTC cart&gt;]: the MBC3 clock outside the test ROMs (release round 1, 2026-12-12).
/// 1. .sav footer: export -> import with the saved time moved back = the clock moved on by that much while "the app was closed"
///    (48-byte BGB / VBA-M footer, 64-bit time; the 44-byte 32-bit-time variant also loads).
/// 2. With --rom: a real cart (Pokemon Gold / Silver / Crystal) runs, the battery file round-trips with the clock, and a
///    savestate taken mid-run, reloaded in a NEW board, continues frame-identical to the original.
/// Exit 0 = all pass.
/// </summary>
internal static class RtcSelfTest
{
    public static int Run(string? romPath)
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

        // --- 1. the footer and time while closed
        var rtc = new GbRtc();
        rtc.Write(12, 0);                    // running
        rtc.Write(8, 10); rtc.Write(9, 20); rtc.Write(10, 5); rtc.Write(11, 3);
        long now = 1_800_000_000;
        var t = rtc.ExportTrailer(now);
        Check(t.Length == 48, "footer is 48 bytes");
        var r2 = new GbRtc();
        r2.ImportTrailer(t, 0, now + 2 * 86400 + 3600 + 61);   // closed for 2 days 1 h 1 min 1 s
        r2.Latch();
        Check(r2.Read(8) == 11 && r2.Read(9) == 21 && r2.Read(10) == 6 && r2.Read(11) == 5, $"time passed while closed (got d{r2.Read(11)} {r2.Read(10)}:{r2.Read(9)}:{r2.Read(8)}, want d5 6:21:11)");
        var t44 = t.AsSpan(0, 44).ToArray(); BitConverter.GetBytes((uint)now).CopyTo(t44, 40);
        var r3 = new GbRtc(); r3.ImportTrailer(t44, 0, now + 30); r3.Latch();
        Check(r3.Read(8) == 40, $"44-byte footer (32-bit time) loads and advances (sec {r3.Read(8)}, want 40)");
        var halted = new GbRtc(); halted.Write(8, 7); halted.Write(12, 0x40);
        var r4 = new GbRtc(); r4.ImportTrailer(halted.ExportTrailer(now), 0, now + 1000); r4.Latch();
        Check(r4.Read(8) == 7 && (r4.Read(12) & 0x40) != 0, "a halted clock does not move while closed");

        // --- 2. a real cart
        if (romPath != null)
        {
            var rom = File.ReadAllBytes(romPath);
            var b = new BOARD_GB(GbCartridge.Load(rom), GbModel.Cgb);
            Check(b.Cart.HasRtc && b.Cart.HasBattery, $"{Path.GetFileName(romPath)}: {b.Cart.MapperName}, battery + RTC");
            for (int i = 0; i < 600; i++) b.RunFrame();
            var sav = b.ExportSave();
            Check(sav.Length == b.Cart.Ram.Length + 48, $"battery file = RAM {b.Cart.Ram.Length} + 48-byte clock footer ({sav.Length})");
            var b2 = new BOARD_GB(GbCartridge.Load(rom), GbModel.Cgb);
            b2.ImportSave(sav);
            Check(b2.ExportSave().AsSpan(0, b.Cart.Ram.Length).SequenceEqual(sav.AsSpan(0, b.Cart.Ram.Length)), "battery RAM round-trips into a fresh board");
            var st = b.SaveState();
            for (int i = 0; i < 300; i++) b.RunFrame();
            var after = b.SaveState();
            var b3 = new BOARD_GB(GbCartridge.Load(rom), GbModel.Cgb);
            b3.LoadState(st);
            for (int i = 0; i < 300; i++) b3.RunFrame();
            Check(b3.SaveState().AsSpan().SequenceEqual(after), "savestate (clock included) reloaded in a new board runs 300 frames identically");
            Check(b.Cart.Rtc != null && ClockState(b.Cart.Rtc).SequenceEqual(ClockState(b3.Cart.Rtc!)), "clock state equal after the reload");
        }
        Console.WriteLine(fails == 0 ? "RTC SELFTEST PASS" : $"RTC SELFTEST FAIL ({fails})");
        return fails == 0 ? 0 : 1;
    }

    private static byte[] ClockState(GbRtc r) { var ms = new MemoryStream(); r.SaveState(new BinaryWriter(ms)); return ms.ToArray(); }
}
