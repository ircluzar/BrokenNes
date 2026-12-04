using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BrokenNes.Workshop.Bugs;
using BrokenNes.Workshop.Movies;
using NesEmulator.Debugging;
using NesEmulator.Debugging.Capture;
using NesEmulator.Debugging.Checks;
using NesEmulator.Debugging.Movies;
using NesEmulator.Debugging.Port;
using NesEmulator.Systems;
using static BrokenNes.Workshop.Debug.PortTestCli;

namespace BrokenNes.Workshop.Debug;

/// <summary>
/// The debug port's events in the other tools (D7): the hardware checks (an assert is a <c>port.assert</c> finding no manifest can accept),
/// the profile (the named timers), a movie (markers as <c>m</c> lines, checked on replay), the divergence finder (the last marker before the
/// difference), a bug capture (markers in its movie, every event in bug.json) and the debugger (an assert parks it with the message). Each
/// with a negative control.
/// </summary>
internal static class PortToolsTest
{
    public static void Run(string dir)
    {
        Checks(dir);
        Movies(dir);
        Bugs(dir);
        Debugger(dir);
    }

    private static void Checks(string dir)
    {
        foreach (var console in new[] { "nes", "snes", "gb" })
        {
            string C = console.ToUpperInvariant();
            var (h, _) = Open(dir, console, attach: false);
            using (h)
            {
                var checks = CheckRun.Attach(h.Dbg, new CheckOptions());
                h.RunPlain(20);
                checks.Finish();
                var asserts = checks.Findings.Where(f => f.Rule == AcceptedFinding.PortAssertRule).ToList();
                Check($"{C} checks: the assert is a port.assert finding at its function, once", asserts.Count == 1 && asserts[0].Place == "do_assert" && asserts[0].Count == 1 && asserts[0].Detail.Contains("frame counter < 3"),
                      string.Join(" | ", asserts.Select(f => f.ToString())));
                var acceptAll = new AcceptedFinding { Rule = "*", At = "*", Reason = "everything" };
                var acceptPort = new AcceptedFinding { Rule = "port.*", At = "*", Reason = "asserts" };
                Check($"{C} checks: no accepted entry matches a port.assert (not even '*')", asserts.Count == 1 && !acceptAll.Matches(asserts[0]) && !acceptPort.Matches(asserts[0]), "rule '*' and 'port.*' both refuse it");
                var p = CheckRun.Summarize(checks);
                var work = p.Timers.FirstOrDefault(t => t.Name == PortTestRoms.WorkTimer);
                Check($"{C} profile: the named timers are in the profile", work != null && work.Calls >= 18 && (console != "nes" || work.Worst == PortTestRoms.NesWorkCycles)
                      && CheckRun.ProfileText(p).Any(l => l.Contains("timer " + PortTestRoms.WorkTimer)) && CheckRun.ProfileJson(p)["timers"]!.AsArray().Count == (console == "gb" ? 1 : 2),
                      work == null ? "no timer" : $"{work.Calls} calls, worst {work.Worst} {p.Unit}; {p.PortCounts}");
                Check($"{C} checks: the port is detached when the run finishes", checks.Port is { Attached: false }, "");
            }
            var (hn, _) = Open(dir, console, real: false, attach: false);
            using (hn)
            {
                var checks = CheckRun.Attach(hn.Dbg, new CheckOptions());
                hn.RunPlain(20);
                checks.Finish();
                var p = CheckRun.Summarize(checks);
                Check($"{C} checks: the negative control has no port.assert and no timers", !checks.Findings.Any(f => f.Rule.StartsWith("port.")) && p.Timers.Count == 0, $"{checks.Findings.Count} findings");
            }
            var (ho, _) = Open(dir, console, attach: false);
            using (ho)
            {
                var checks = CheckRun.Attach(ho.Dbg, new CheckOptions { DebugPort = false });
                ho.RunPlain(20);
                checks.Finish();
                Check($"{C} checks: with the port off (CheckOptions.DebugPort false) nothing is heard", !checks.Findings.Any(f => f.Rule.StartsWith("port.")) && checks.Port == null && CheckRun.Summarize(checks).Timers.Count == 0, "");
            }
        }
    }

    private static void Movies(string dir)
    {
        foreach (var console in new[] { "nes", "snes", "gb" })
        {
            string C = console.ToUpperInvariant();
            var (rom, name, _, sym, _) = Rom(dir, console);
            string romPath = DebugTestRoms.Write(dir, "mv_" + name, rom);
            Movie mv;
            using (var m = MovieMachine.Open(romPath, null, "", "fceux", false, true, new[] { sym }))
                mv = MoviePlayer.Record(m, "", "", 12, 4, Array.Empty<(string, string)>(), "test");
            string text = mv.ToText();
            var back = Movie.Parse(text);
            Check($"{C} movie: the port's markers are recorded as 'm' lines at their frames", back.Marks.Count == 2 && back.Marks[0].Text == PortTestRoms.StartMark && back.Marks[1].Text == PortTestRoms.FiveMark && text.Contains("\nm " + back.Marks[1].Frame + " " + PortTestRoms.FiveMark),
                  string.Join(" | ", back.Marks.Select(k => $"{k.Frame} {k.Text}")));
            using (var m = MovieMachine.OpenFor(back, romPath, true, new[] { sym }))
            {
                var r = MoviePlayer.Play(back, m);
                Check($"{C} movie: a replay gives the same markers at the same frames", r.InSync && r.MarksNote != null && r.MarksNote.Contains("same frames") && r.Marks.SequenceEqual(back.Marks), r.MarksNote ?? "no note");
            }
            // negative control: a recording whose second marker is a frame late is reported
            var moved = Movie.Parse(text);
            var k1 = moved.Marks[1]; moved.Marks[1] = new MovieMark(k1.Frame + 1, k1.Text);
            using (var m = MovieMachine.OpenFor(moved, romPath, true, new[] { sym }))
            {
                var r = MoviePlayer.Play(moved, m);
                Check($"{C} movie: the negative control (a marker a frame late in the file) is reported", r.MarksNote != null && r.MarksNote.StartsWith("marker 2 differs"), r.MarksNote ?? "no note");
            }
        }
        // the divergence finder names the last marker before the difference: the NES test ROM against a build whose fifth-frame marker is gone
        var (ra, _, _, syma, _) = Rom(dir, "nes");
        var (rb, _, _) = PortTestRoms.Nes(0x401C, noFiveMark: true);
        string pa = DebugTestRoms.Write(dir, "div_a.nes", ra), pb = DebugTestRoms.Write(dir, "div_b.nes", rb);
        Movie dm;
        using (var m = MovieMachine.Open(pa, null, "", "fceux", false, true)) dm = MoviePlayer.Record(m, "", "", 12, 4, Array.Empty<(string, string)>(), "a");
        var j = MovieDiverge.Run(dm, new DivergeSide(pa, new() { syma }, null, null, "a"), new DivergeSide(pb, new() { syma }, null, null, "b"), 12);
        Check("NES diverge: the report names the last marker each build gave, and the first marker they disagree on", (bool?)j["diverged"] == true && (long?)j["frame"] == 4
              && ((string?)j["lastMarker"]?["a"])?.Contains("'five frames' at frame 4") == true && ((string?)j["lastMarker"]?["b"])?.Contains("'start' at frame 0") == true
              && ((string?)j["markersDiffer"])?.StartsWith("marker 2") == true,
              $"frame {j["frame"]}; last marker a {j["lastMarker"]?["a"]}, b {j["lastMarker"]?["b"]}; {j["markersDiffer"]}");
    }

    private static void Bugs(string dir)
    {
        foreach (var console in new[] { "nes", "gb" })
        {
            string C = console.ToUpperInvariant();
            var (rom, name, _, _, _) = Rom(dir, console);
            string romPath = DebugTestRoms.Write(dir, "bug_" + name, rom);
            var d = BugCli.Make(romPath, null, "", 90, "", "", out var meta);
            var files = BugBundle.Files(d, meta);
            using var info = JsonDocument.Parse(files[BugBundle.InfoFile]);
            var port = info.RootElement.GetProperty("debugPort").EnumerateArray().ToList();
            string movie = Encoding.UTF8.GetString(files[BugBundle.MovieFile]);
            var mv = Movie.Parse(movie);
            Check($"{C} bug capture: bug.json has the port's events, the movie its markers", port.Any(e => e.GetProperty("kind").GetString() == "assert") && port.Count(e => e.GetProperty("kind").GetString() == "marker") == 2
                  && mv.Marks.Count == 2 && mv.Marks[1].Text == PortTestRoms.FiveMark,
                  $"{port.Count} events ({string.Join(", ", port.GroupBy(e => e.GetProperty("kind").GetString()).Select(g => $"{g.Count()} {g.Key}"))}); movie markers {string.Join(" | ", mv.Marks.Select(k => $"{k.Frame} {k.Text}"))}");
            var (rn, nn, _, _, _) = Rom(dir, console, real: false);
            string negPath = DebugTestRoms.Write(dir, "bugneg_" + nn, rn);
            var dn = BugCli.Make(negPath, null, "", 90, "", "", out var metaN);
            Check($"{C} bug capture: the negative control has no port events", dn.Notes.Count == 0, $"{dn.Notes.Count} notes");
        }
    }

    private static void Debugger(string dir)
    {
        foreach (var console in new[] { "nes", "snes", "gb" })
        {
            string C = console.ToUpperInvariant();
            var (h, port) = Open(dir, console);
            using (h)
            {
                port.BreakOnAssert = true;
                var o = h.Runner.Run(10);
                var b = h.Dbg.LastBreak;
                Check($"{C} debugger: an assert parks the debugger with the message and the place", o == RunOutcome.Break && b?.Reason == "assert" && b.Text.Contains("frame counter < 3") && b.Text.Contains("do_assert"), $"{o}: {b?.Text}");
                var o2 = h.Runner.Run(5);
                Check($"{C} debugger: it runs on after the assert", o2 == RunOutcome.Frames, o2.ToString());
                port.Detach();
            }
            var (hn, pn) = Open(dir, console);
            using (hn)
            {
                var o = hn.Runner.Run(10);
                Check($"{C} debugger: with BreakOnAssert off the assert is only recorded (the negative control)", o == RunOutcome.Frames && pn.Asserts.Count == 1, $"{o}, {pn.Asserts.Count} assert(s)");
                pn.Detach();
            }
        }
    }

    /// <summary>The real games: the Game Boy hello world's dev build speaks (BrokenDev's build of vrun-voc); games that do not use the port
    /// (VRUN, Super VRUN, the WideMess sample's release build) say nothing: no false events. A game not on this machine is NOT RUN.</summary>
    public static void Games(string dir)
    {
        void Run(string name, string path, string? sym, ConsoleKind? kind, int frames, string input, Action<DebugPort> check)
        {
            if (RomStore.IsMiss(path) || (RomStore.OnNas(path) && !RomStore.AllowNas)) { NotRun(name, RomStore.IsMiss(path) ? RomStore.Why(path) : $"ROM not in local store: {Path.GetFileName(path)} ({path} is on the NAS, which is not read; BROKENNES_ALLOW_NAS=1 allows it)"); return; }
            if (!File.Exists(path)) { NotRun(name, $"{path} is not on this machine"); return; }
            // symbols that were asked for and are not there: NOT RUN (never a run that quietly has no symbols)
            if (sym != null && (sym.Length == 0 || !File.Exists(sym))) { NotRun(name, $"symbols not in the local store ({(sym.Length == 0 ? "the build's symbol file beside " + path : sym)})"); return; }
            if (kind == ConsoleKind.WideMess) NesEmulator.Systems.Consoles.WideMessEnabled = true;
            byte[] rom = RomDetect.Unwrap(File.ReadAllBytes(path), Path.GetFileName(path), out string inner);
            using var g = CheckedGame.Open(rom, inner, kind);
            if (sym != null && File.Exists(sym)) g.Dbg.Symbols.Load(sym, g.Family);
            using var port = new DebugPort(g.Host.Machine, g.Dbg);
            port.Attach();
            g.Run(frames, CheckedGame.ParseInput(input));
            check(port);
        }
        string home = Environment.GetEnvironmentVariable("BROKENDEV_HOME") is { Length: > 0 } eh ? eh : @"T:\BrokenDev\env";
        // the hello world is frozen at V0 (the game repo's commit f828fbe, built once by BrokenDev\tests\voc-v0.ps1): the live game moves on
        string v0 = Path.Combine(home, "out", "vrun-voc-v0");
        // the ROM and its .noi from the SAME build (RomStore.WithSymbols): beside the ROM under BROKENDEV_HOME when it is built here, else the
        // store's copy with the symbol file beside it. The store has the ROM only until its .noi is copied in: Run then says NOT RUN.
        var (v0Rom, v0Syms, _) = RomStore.WithSymbols(Path.Combine(v0, "vrun_voc.gbc"), ".noi");
        string v0Noi = v0Syms.Count > 0 ? v0Syms[0] : "";
        if (!RomStore.IsMiss(v0Rom) && !File.Exists(v0Rom)) NotRun("the Game Boy hello world's dev build", $"{v0}\\vrun_voc.gbc is not built here (powershell -File BrokenDev\\tests\\voc-v0.ps1)");
        else Run("the Game Boy hello world's dev build", v0Rom, v0Noi, null, 400, "120:Right,180:,200:A,206:", p =>
        {
            var prints = p.Events.Where(e => e.Kind == PortEventKind.Print).Select(e => e.Text).ToList();
            var t = p.Timer("move_player");
            Check("VOC dev build: its prints, markers and the move_player timer, no assert, no error", prints.Contains("boot 1") && p.Markers.Select(m => m.Text).SequenceEqual(new[] { "started", "beep" })
                  && t is { Calls: > 300 } && p.Asserts.Count == 0 && p.Count(PortEventKind.Error) == 0 && p.Events.First(e => e.Text == "boot 1").PcSymbol?.StartsWith("_count_boot") == true,
                  $"{string.Join(" | ", p.Events.Select(e => e.Text))}; move_player {t?.Calls} calls, worst {t?.Worst}");
        });
        // the user's Game Boy game as it is today (BrokenDev's build of vrun-voc): its port says what the shipped manifest's first verify
        // scenario expects (expect.port: markers, prints, timers), with the scenario's own pad script; it follows the manifest as the game moves on
        string live = Path.Combine(home, "out", "vrun-voc", "vrun_voc.gbc"), manifest = FindUp("BrokenDev\\projects\\vrun-voc\\project.json");
        // (BrokenDev's DEV build under BROKENDEV_HOME, port compiled in, with the .noi beside it: not the store's snapshot and not the game
        // workspace's own build folder, which may hold a release build. Not built here, or a home on the NAS: NOT RUN.)
        string liveNoi = Path.ChangeExtension(live, ".noi");
        if (RomStore.OnNas(live) && !RomStore.AllowNas) NotRun("the Game Boy game's dev build (vrun-voc)", $"BROKENDEV_HOME is not set and its default ({home}) is on the NAS, which is not read");
        else if (!File.Exists(live)) NotRun("the Game Boy game's dev build (vrun-voc)", $"{live} is not built here (BrokenDev\\brokendev.ps1 build vrun-voc)");
        else if (!File.Exists(manifest)) NotRun("the Game Boy game's dev build (vrun-voc)", "BrokenDev\\projects\\vrun-voc\\project.json not found from the current folder");
        else
        {
            var sc = JsonNode.Parse(File.ReadAllText(manifest))!["verify"]!["scenarios"]![0]!;
            var ep = sc["expect"]?["port"];
            string[] Strs(string k) => ep?[k] is JsonArray a ? a.Select(n => (string)n!).ToArray() : Array.Empty<string>();
            string[] markers = Strs("markers"), prints = Strs("prints"), timers = Strs("timers");
            bool Meets(DebugPort p)
            {
                var got = p.Events.Where(e => e.Kind == PortEventKind.Print).Select(e => e.Text).ToHashSet();
                var gotMarkers = p.Markers.Select(m => m.Text).ToHashSet();
                return ep != null && markers.All(gotMarkers.Contains) && prints.All(got.Contains) && timers.All(n => p.Timer(n) is { Calls: > 0 }) && p.Asserts.Count == 0 && p.Count(PortEventKind.Error) == 0;
            }
            string Said(DebugPort p) => $"expects markers [{string.Join(", ", markers)}] prints [{string.Join(" | ", prints)}] timers [{string.Join(", ", timers)}]; got {string.Join(" | ", p.Events.Take(12).Select(e => e.Text))}; timers {string.Join(", ", timers.Select(n => $"{n} {p.Timer(n)?.Calls ?? 0}"))}";
            int frames = (int)sc["frames"]!; string input = (string?)sc["input"] ?? "";
            Run("the Game Boy game's dev build (vrun-voc)", live, liveNoi, null, frames, input, p =>
                Check("VOC (the live game): the port says what its manifest expects (markers, prints, timers), no assert, no error", Meets(p), Said(p)));
            // the negative control: another game's port (the frozen V0 hello world) does not meet the live game's expectations
            Run("the Game Boy game's expectations on the V0 hello world", v0Rom, v0Noi, null, frames, input, p =>
                Check("NEGATIVE: VOC: the V0 hello world's port does not meet the live game's manifest", !Meets(p), Said(p)));
        }
        Run("VRUN (does not use the port)", @"C:\Users\philt\OneDrive\Documents\PROJECTS\VRUN_Nes_Dev\builds\2026-10-23_poweron\vrun_game.nes", null, null, 900, "120:Start,132:,400:Right", p =>
            Check("VRUN: a game that does not use the port hears nothing (no false events)", p.EventCount == 0 && p.Writes == 0, $"{p.EventCount} events, {p.Writes} writes"));
        Run("Super VRUN (does not use the port)", RomStore.Map(@"T:\BrokenDev\env\out\supervrun\supervrun.sfc"), null, null, 900, "120:Start,132:", p =>
            Check("Super VRUN: a game that does not use the port hears nothing (no false events)", p.EventCount == 0 && p.Writes == 0, $"{p.EventCount} events, {p.Writes} writes"));
        string sample = FindUp("WideMess\\testroms\\bin\\devkit_sample.wms");
        Run("the WideMess sample's release build", sample, null, ConsoleKind.WideMess, 600, "30:Right+B", p =>
            Check("WideMess sample, release build (the committed devkit_sample.wms): its compiled-away calls send nothing", p.EventCount == 0 && p.Writes == 0, $"{p.EventCount} events, {p.Writes} writes"));
    }

    private static string FindUp(string rel)
    {
        for (var d = new DirectoryInfo(Environment.CurrentDirectory); d != null; d = d.Parent)
        {
            string p = Path.Combine(d.FullName, rel);
            if (File.Exists(p)) return p;
        }
        return rel;
    }
}
