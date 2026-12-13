using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NesEmulator.Mix;
using NesEmulator.Systems;

namespace BrokenNes.Workshop.Sega;

/// <summary>
/// <c>--md-restart-test [--games 1-20] [--at N] [--window N] [--dir D]</c>: Genesis save states (and battery images) survive a restart of the program. Phase "save" plays each roster game through the app's
/// factory (<c>ConsoleSessions.Create</c>) with the sweep's pad to frame N, writes the state and the battery image to files the way the apps do, plays on for a window and writes what it saw (picture hash per frame,
/// audio hash). It then starts this program again (a new process: nothing in memory carries over) in phase "load", which makes a fresh session, runs a frame, loads the file, plays the same window with the same pad and
/// must see the same pictures and sound; a battery image read back from its file must export the same bytes. <c>--poison load</c>: the load phase skips LoadState (the check must fail).
/// </summary>
internal static class MdRestartTest
{
    private static int pass, fail;
    private static void Check(string name, bool ok, string detail = "")
    {
        if (ok) pass++; else fail++;
        Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {name}{(detail == "" ? "" : "  (" + detail + ")")}");
    }

    private static IConsoleSession Make(MdRoster.Game g, byte[] rom) => ConsoleSessions.Create(ConsoleKind.Genesis, rom, "M68K", "MD", "MD", null, g.File);

    private static string Hash(IConsoleSession s) =>
        Convert.ToHexString(SHA1.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(s.Frame.AsSpan(0, s.FrameWidth * s.FrameHeight))))[..16];

    private static (List<string> pics, string audio) Play(IConsoleSession s, int from, int frames)
    {
        var pics = new List<string>(); var buf = new short[16384]; var au = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        for (int f = from; f < from + frames; f++)
        {
            s.SetPad(0, MdSweepCli.PadAt("default", f)); s.RunFrame(); pics.Add(Hash(s));
            int n; while ((n = s.ReadSamples(buf)) > 0) au.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(buf.AsSpan(0, n)));
        }
        return (pics, Convert.ToHexString(au.GetHashAndReset())[..16]);
    }

    public static int Run(string[] args)
    {
        pass = fail = 0;
        string phase = M68kTestCli.Arg(args, "--phase") ?? "save";
        int at = int.Parse(M68kTestCli.Arg(args, "--at") ?? "900"), window = int.Parse(M68kTestCli.Arg(args, "--window") ?? "120");
        string spec = M68kTestCli.Arg(args, "--games") ?? "all";
        string poison = M68kTestCli.Arg(args, "--poison") ?? "";
        string dir = M68kTestCli.Arg(args, "--dir") ?? Path.Combine(Path.GetTempPath(), "mdrestart-" + Guid.NewGuid().ToString("N"));
        var games = MdRoster.Parse(spec).ToList();
        Console.WriteLine($"Genesis save states across a restart, phase {phase} (pid {Environment.ProcessId}, {games.Count} games, state at frame {at}, window {window}, {dir})");
        if (phase == "save")
        {
            Directory.CreateDirectory(dir);
            foreach (var g in games)
            {
                if (!g.Exists) { Check($"{g.Number} {g.Short}: ROM present", false, g.Path); continue; }
                var rom = g.Load(); var a = Make(g, rom);
                if (!a.SupportsState) { Check($"{g.Number} {g.Short}: session supports states", false, a.StateUnsupportedReason); continue; }
                Play(a, 0, at);
                File.WriteAllBytes(Path.Combine(dir, $"{g.Number}.state"), a.SaveState());
                if (a.HasBattery) File.WriteAllBytes(Path.Combine(dir, $"{g.Number}.srm"), a.ExportSave());
                var (pics, audio) = Play(a, at, window);
                File.WriteAllLines(Path.Combine(dir, $"{g.Number}.expect"), new[] { audio }.Concat(pics));
                Console.WriteLine($"  saved {g.Number} {g.Short}: state {new FileInfo(Path.Combine(dir, $"{g.Number}.state")).Length} bytes{(a.HasBattery ? ", battery " + a.ExportSave().Length + " bytes" : "")}");
                a.Dispose();
            }
            // the restart: this program again, a new process
            string exe = Environment.ProcessPath!;
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) psi.ArgumentList.Add(typeof(MdRestartTest).Assembly.Location);
            foreach (var x in new[] { "--md-restart-test", "--phase", "load", "--dir", dir, "--games", spec, "--at", at.ToString(), "--window", window.ToString(), "--poison", poison }) psi.ArgumentList.Add(x);
            using var p = Process.Start(psi)!; p.WaitForExit();
            Check($"the restarted process (pid {p.Id}) passed every load check", p.ExitCode == 0, $"exit {p.ExitCode}");
            if (M68kTestCli.Arg(args, "--dir") == null) try { Directory.Delete(dir, true); } catch { }
        }
        else
        {
            foreach (var g in games)
            {
                string sf = Path.Combine(dir, $"{g.Number}.state");
                if (!File.Exists(sf)) continue;
                var rom = g.Load(); var b = Make(g, rom);
                b.SetPad(0, default); b.RunFrame();                     // a session that has run before the load
                if (poison != "load") b.LoadState(File.ReadAllBytes(sf));
                var exp = File.ReadAllLines(Path.Combine(dir, $"{g.Number}.expect"));
                var (pics, audio) = Play(b, at, window);
                int first = Enumerable.Range(0, window).FirstOrDefault(i => pics[i] != exp[i + 1], -1);
                Check($"{g.Number} {g.Short}: after the restart the loaded state plays the same {window} frames and sound", first < 0 && audio == exp[0], first < 0 ? (audio == exp[0] ? "" : "audio differs") : $"first different frame {at + first}");
                string bf = Path.Combine(dir, $"{g.Number}.srm");
                if (File.Exists(bf))
                {
                    var img = File.ReadAllBytes(bf); var c = Make(g, rom); c.ImportSave(img);
                    Check($"{g.Number} {g.Short}: the battery file read back in the new process exports the same {img.Length} bytes", c.HasBattery && c.ExportSave().AsSpan().SequenceEqual(img));
                }
            }
        }
        Console.WriteLine($"== {pass} passed, {fail} failed");
        return fail == 0 ? 0 : 1;
    }
}
