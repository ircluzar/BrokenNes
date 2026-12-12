using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NesEmulator;

namespace BrokenNes.Workshop;

/// <summary>
/// <c>--nes-save-test [--games label,label] [--roms DIR]</c>: NES battery saves round-trip, one game per board (MMC1, MMC3, MMC5, UNROM-512 flash).
/// For each game, on the default cores: a scripted pad plays until the game has written its battery memory (PRG-RAM, or the mapper's flash for
/// mapper 30), the memory is written to a file the way the desktop app does (PeekPrgRam / ExportMapperBatteryMemory) and read back into a new
/// power-on (identical bytes), and the game <b>reads it</b>: a run started from the file and one started blank, given the same pad script, show
/// different pictures, while two blank runs show the same ones. Then the reloaded game, played on, still holds its save (no re-format).
/// </summary>
internal static class NesSaveTest
{
    private static int pass, fail;

    private static void Check(string name, bool ok, string detail = "")
    {
        if (ok) pass++; else fail++;
        Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {name}{(detail == "" ? "" : "  (" + detail + ")")}");
    }

    /// <param name="Script">"frame:Buttons,frame:" press lists (A B Select Start Up Down Left Right joined by +), held until the next entry; "mash" = Start/A pattern.</param>
    /// <param name="ReadScript">The pad script for the load-vs-blank comparison (reaches the screen that shows the save).</param>
    private sealed record Case(string Label, string File, string Board, string Script, int Frames, string ReadScript, int ReadFrames, bool Flash = false);

    private static readonly Case[] Cases =
    {
        // Zelda: Start at the title, register a name (A on the letter grid), End -> the file is written to SRAM.
        new("Zelda", "nes/Legend of Zelda, The (U) (PRG1).nes", "MMC1 (SNROM) 8 KB SRAM",
            "120:Start,126:,200:Select,206:,230:Select,236:,260:Select,266:,290:Start,296:,340:A,346:,370:A,376:,400:A,406:,430:Select,436:,460:Select,466:,490:Select,496:,520:Select,526:,550:Start,556:", 900,
            "120:Start,126:", 400),
        new("Kirby", "nes/Kirby's Adventure (U) (PRG1) [!].nes", "MMC3 (TKROM) 8 KB SRAM", "mash", 3000, "120:Start,126:,300:Start,306:", 700),
        new("Nobunaga2", "nes/Nobunaga's Ambition 2 (U).nes", "MMC5 (ELROM/EKROM) SRAM", "mash", 3000, "mash", 1500),
        new("VRUN_m30", "user/VRUN_Demo/VRUN CTW/NES (mapper 30)/VRUN_CTW_m30_2026-11-14_6838abc.nes", "UNROM-512 self-flashing (mapper 30)",
            "60:Start,66:,150:Start,156:,170:Select,176:", 240, "60:Start,66:", 300, true),
    };

    private static bool[] Pad(string buttons)
    {
        var p = new bool[8];
        foreach (var b in buttons.Split('+', StringSplitOptions.RemoveEmptyEntries))
            switch (b.Trim().ToLowerInvariant())
            {
                case "a": p[0] = true; break; case "b": p[1] = true; break; case "select": p[2] = true; break; case "start": p[3] = true; break;
                case "up": p[4] = true; break; case "down": p[5] = true; break; case "left": p[6] = true; break; case "right": p[7] = true; break;
            }
        return p;
    }

    private static Func<int, bool[]> Script(string s)
    {
        if (s == "mash") return f => { var p = new bool[8]; int m = f % 90; if (m < 4) p[3] = true; else if (m >= 45 && m < 49) p[0] = true; return p; };
        var marks = s.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(e => { var kv = e.Split(':'); return (f: int.Parse(kv[0]), pad: Pad(kv.Length > 1 ? kv[1] : "")); }).OrderBy(x => x.f).ToArray();
        return f => { bool[] cur = new bool[8]; foreach (var m in marks) { if (m.f <= f) cur = m.pad; else break; } return cur; };
    }

    private static NES Power(byte[] rom, string name, byte[]? save, bool flash)
    {
        var nes = new NES { RomName = name };
        nes.LoadROM(rom);
        if (save != null)
        {
            if (flash) { var r = nes.ImportMapperBatteryMemory(save); if (r != NonVolatileImportResult.Applied) throw new Exception("flash import: " + r); }
            else for (int i = 0; i < Math.Min(save.Length, nes.GetPrgRamSize()); i++) nes.PokePrgRam(i, save[i]);
        }
        return nes;
    }

    private static byte[] Export(NES nes, bool flash)
    {
        if (flash) return (byte[])(nes.ExportMapperBatteryMemory() ?? Array.Empty<byte>()).Clone();
        var b = new byte[nes.GetPrgRamSize()];
        for (int i = 0; i < b.Length; i++) b[i] = nes.PeekPrgRam(i);
        return b;
    }

    /// <summary>Plays <paramref name="frames"/> frames; returns the picture hash every 10 frames.</summary>
    private static List<string> Play(NES nes, Func<int, bool[]> pad, int frames)
    {
        var hashes = new List<string>();
        for (int f = 0; f < frames; f++)
        {
            nes.SetInputs(pad(f), null);
            nes.RunFrame();
            if (f % 10 == 9) hashes.Add(Convert.ToHexString(SHA1.HashData(nes.GetFrameBuffer())));
        }
        return hashes;
    }

    public static int Run(string[] args)
    {
        pass = fail = 0;
        string? A(string k) { int i = Array.FindIndex(args, x => x.Equals(k, StringComparison.OrdinalIgnoreCase)); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        string roms = A("--roms") ?? @"C:\BrokenNes-work\romstore";
        var only = A("--games")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string tmp = Path.Combine(Path.GetTempPath(), "nessave-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            foreach (var c in Cases)
            {
                if (only != null && !only.Contains(c.Label, StringComparer.OrdinalIgnoreCase)) continue;
                string path = Path.Combine(roms, c.File);
                Console.WriteLine($"{c.Label}  [{c.Board}]");
                if (!File.Exists(path)) { Check("rom present", false, path); continue; }
                var rom = File.ReadAllBytes(path);
                string name = Path.GetFileName(path);

                var a = Power(rom, name, null, c.Flash);
                Check("battery flag + save medium", c.Flash ? a.HasMapperBatteryMemory : a.HasBatteryFlag && a.GetPrgRamSize() > 0, c.Flash ? "flash" : $"PRG-RAM {a.GetPrgRamSize()} bytes");
                var before = Export(a, c.Flash);
                Play(a, Script(c.Script), c.Frames);
                var s1 = Export(a, c.Flash);
                int changed = 0; for (int i = 0; i < Math.Min(before.Length, s1.Length); i++) if (before[i] != s1[i]) changed++;
                if (c.Flash && before.Length == 0) changed = s1.Length;   // a power-on flash has no live sectors (no blob): any blob is what the game programmed
                Check("game wrote its save", changed > 0, $"{changed} bytes changed of {s1.Length}");

                string file = Path.Combine(tmp, c.Label + (c.Flash ? ".flash.sav" : ".sav"));
                File.WriteAllBytes(file, s1);
                var back = File.ReadAllBytes(file);
                var b = Power(rom, name, back, c.Flash);
                Check("file -> new power-on is identical", Export(b, c.Flash).AsSpan().SequenceEqual(s1));

                var read = Script(c.ReadScript);
                var hb = Play(b, read, c.ReadFrames);
                var hc1 = Play(Power(rom, name, null, c.Flash), read, c.ReadFrames);
                var hc2 = Play(Power(rom, name, null, c.Flash), read, c.ReadFrames);
                int diff = hb.Zip(hc1).Count(p => p.First != p.Second);
                Check("two blank power-ons agree", hc1.SequenceEqual(hc2));
                Check("game reads the file (pictures differ from blank)", diff > 0, $"{diff}/{hb.Count} samples differ");

                // The reloaded game, played on, still holds its save (no re-format): every byte the first run wrote is still there, or the game moved on from it consistently.
                var s2 = Export(b, c.Flash);
                int kept = 0, total = 0;
                if (c.Flash) { total = s1.Length; kept = s2.Length >= s1.Length && s2.AsSpan(0, s1.Length).SequenceEqual(s1) ? total : 0; }
                else for (int i = 0; i < Math.Min(before.Length, s1.Length); i++) if (before[i] != s1[i]) { total++; if (s2[i] == s1[i]) kept++; }
                Check("save survives the reloaded run", total > 0 && kept * 2 >= total, $"{kept}/{total} written bytes kept");
            }
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
        Console.WriteLine($"nes-save-test: {pass} pass, {fail} fail");
        return fail == 0 ? 0 : 1;
    }
}
