using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NesEmulator;

namespace BrokenNes.Workshop.NesBench;

/// <summary>
/// <c>--nesauthor</c>: writes the input script of a bench preset by search (NES-LAZY P0; how the smb1, smb3, smb1r and mm2 scripts of
/// tools/nesbench/presets.json were made). The player must stay alive and keep moving through a level for the whole bench window, at a set
/// pace (pixels per frame), so that the window is play with scrolling, enemies and sound and never a level-end tally or a game-over screen.
/// <para>From the state the head script reaches at <c>--from</c>, play is cut into segments. For each segment the candidates (a direction, with
/// the jump button off, held, pressed halfway or tapped) are tried in order of preference from a savestate: one is taken when the player is
/// still alive after the segment and a look-ahead, and (when behind the pace) has gained ground. When none lives, the search steps back
/// and bans the choice that led there. The finished script is then replayed from power-on with no savestate, and that replay is what is
/// reported (savestates are a search aid only).</para>
/// Game knowledge is on the command line, never here: <c>--progress</c> (RAM bytes, most significant first), <c>--dead</c> (any true = dead),
/// <c>--alive</c> (all true = in play; while not, the segment is played with no buttons).
/// </summary>
internal static class NesAuthorCli
{
    private const string Usage =
        "Usage: --nesauthor --preset KEY | --rom FILE  --head SCRIPT --from F0 --to F1 --progress HEX[,HEX..] --dead COND[,COND..] [--alive COND,..]\n" +
        "       [--pace 0.9] [--seg 24] [--look 48] [--gain 6] [--hold B] [--mash B:8] [--right Right] [--left Left] [--jump A] [--out FILE]\n" +
        "  COND: ADDR=VAL | ADDR!VAL | ADDR<VAL | ADDR>VAL (hex). --mash BTN:PERIOD presses BTN for the first half of every PERIOD frames.";

    private sealed class Cond { public int Addr, Val; public char Op; public bool True(Bus b) { int v = b.PeekRam(Addr); return Op switch { '=' => v == Val, '!' => v != Val, '<' => v < Val, _ => v > Val }; } }
    private static List<Cond> Conds(string s) => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(t =>
    {
        int i = t.IndexOfAny(new[] { '=', '!', '<', '>' }); if (i < 0) throw new FormatException($"bad condition '{t}'");
        return new Cond { Addr = Convert.ToInt32(t[..i], 16), Op = t[i], Val = Convert.ToInt32(t[(i + 1)..], 16) };
    }).ToList();

    private static readonly string[] Names = { "A", "B", "Select", "Start", "Up", "Down", "Left", "Right" };
    private static int Btn(string n) { int i = Array.FindIndex(Names, x => x.Equals(n, StringComparison.OrdinalIgnoreCase)); return i >= 0 ? i : throw new FormatException($"no button '{n}'"); }
    private static string Text(bool[] p) => string.Join("+", Enumerable.Range(0, 8).Where(i => p[i]).Select(i => Names[i]));

    private enum AMode { Off, On, PressMid, Tap, PressEarly, PressLate }
    private readonly record struct Cand(int Dir, AMode A);   // Dir: 1 right, 0 none, -1 left

    private static bool Held(AMode a) => a is AMode.On or AMode.PressMid or AMode.PressEarly or AMode.PressLate;

    public static int Run(string[] args)
    {
        RomTestCli.EnsureConsole();
        string? preset = null, rom = null, head = "", outFile = null, progress = null, dead = null, alive = null, hold = null, mash = null;
        int from = -1, to = -1, seg = 24, look = 48, gain = 6; double pace = 0.9; int right = 7, left = 6, jump = 0;
        try
        {
            for (int i = 1; i < args.Length; i++)
                switch (args[i])
                {
                    case "--preset": preset = args[++i]; break;
                    case "--rom": rom = args[++i]; break;
                    case "--head": head = RomTestCli.InputArg(args[++i]); break;
                    case "--from": from = int.Parse(args[++i]); break;
                    case "--to": to = int.Parse(args[++i]); break;
                    case "--progress": progress = args[++i]; break;
                    case "--dead": dead = args[++i]; break;
                    case "--alive": alive = args[++i]; break;
                    case "--pace": pace = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
                    case "--seg": seg = int.Parse(args[++i]); break;
                    case "--look": look = int.Parse(args[++i]); break;
                    case "--gain": gain = int.Parse(args[++i]); break;
                    case "--hold": hold = args[++i]; break;
                    case "--mash": mash = args[++i]; break;
                    case "--right": right = Btn(args[++i]); break;
                    case "--left": left = Btn(args[++i]); break;
                    case "--jump": jump = Btn(args[++i]); break;
                    case "--out": outFile = args[++i]; break;
                    default: Console.Error.WriteLine($"Unknown argument: {args[i]}\n{Usage}"); return 2;
                }
            if (from < 0 || to <= from || progress == null || dead == null || (preset == null && rom == null)) { Console.Error.WriteLine(Usage); return 2; }
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or FormatException) { Console.Error.WriteLine($"Bad arguments: {ex.Message}\n{Usage}"); return 2; }

        try
        {
            byte[] bytes; string path;
            if (preset != null) bytes = NesBenchPresets.ReadRom(NesBenchPresets.Select(NesBenchPresets.Load(null), preset).Single(), out path);
            else { path = RomStore.Map(rom!); bytes = File.ReadAllBytes(path); }
            int[] prog = progress.Split(',').Select(x => Convert.ToInt32(x, 16)).ToArray();
            var deadC = Conds(dead); var aliveC = alive != null ? Conds(alive) : new List<Cond>();
            int holdBtn = hold != null ? Btn(hold) : -1, mashBtn = -1, mashPeriod = 8;
            if (mash != null) { string[] m = mash.Split(':'); mashBtn = Btn(m[0]); if (m.Length > 1) mashPeriod = int.Parse(m[1]); }

            var nes = NesBenchPresets.NewMachine(bytes, Path.GetFileName(path)); var bus = nes.DebugBus!;
            long Progress() { long v = 0; foreach (int a in prog) v = v * 256 + bus.PeekRam(a); return v; }
            bool Dead() => deadC.Any(c => c.True(bus));
            bool Alive() => aliveC.All(c => c.True(bus));
            bool[] PadOf(Cand c, int off, int frame, bool aPrev)
            {
                var p = new bool[8];
                if (c.Dir > 0) p[right] = true; else if (c.Dir < 0) p[left] = true;
                p[jump] = c.A switch { AMode.Off => false, AMode.On => true, AMode.PressMid => off >= seg / 2, AMode.PressEarly => off >= seg / 4, AMode.PressLate => off >= seg * 3 / 4, _ => off >= 2 && off < 10 };
                if (holdBtn >= 0) p[holdBtn] = true;
                if (mashBtn >= 0 && frame % mashPeriod < mashPeriod / 2) p[mashBtn] = true;
                return p;
            }
            bool Step(bool[] pad) { nes.SetInputs(pad, null); nes.RunFrame(); return !nes.IsCrashed() && !Dead(); }

            // the head, from power-on
            var headPad = new NesBenchPresets.Pad(NesBenchPresets.ExpandInput(head ?? "", from));
            for (int f = 0; f < from; f++) { nes.SetInputs(headPad.For(f), null); nes.RunFrame(); }
            long p0 = Progress();
            Console.WriteLine($"nesauthor: {Path.GetFileName(path)} at frame {from}: progress {p0}, alive {Alive()}, dead {Dead()}");

            var chosen = new List<(int frame, Cand c, bool idle)>();
            var stack = new List<(int frame, string state, HashSet<Cand> banned, bool aHeld)>();
            string baseState = nes.SaveState(); bool aHeld = false; int frame = from; var banned = new HashSet<Cand>(); int backtracks = 0, trials = 0;
            var behindOrder = new[] { new Cand(1, AMode.Off), new Cand(1, AMode.On), new Cand(1, AMode.PressMid), new Cand(1, AMode.PressEarly), new Cand(1, AMode.PressLate), new Cand(1, AMode.Tap), new Cand(0, AMode.Off), new Cand(0, AMode.PressMid), new Cand(-1, AMode.Off), new Cand(-1, AMode.PressMid), new Cand(0, AMode.On), new Cand(-1, AMode.On) };
            var aheadOrder = new[] { new Cand(0, AMode.Off), new Cand(0, AMode.Tap), new Cand(-1, AMode.Off), new Cand(1, AMode.Off), new Cand(1, AMode.On), new Cand(1, AMode.PressMid), new Cand(-1, AMode.PressMid), new Cand(0, AMode.On), new Cand(-1, AMode.On) };
            while (frame < to)
            {
                nes.LoadState(baseState);
                long start = Progress();
                if (!Alive())
                {   // not in play (a transition): no buttons
                    var idle = new Cand(0, AMode.Off); bool ok = true;
                    for (int o = 0; o < seg && ok; o++) ok = Step(PadOf(idle, o, frame + o, aHeld));
                    if (ok) { chosen.Add((frame, idle, true)); stack.Add((frame, baseState, banned, aHeld)); baseState = nes.SaveState(); banned = new HashSet<Cand>(); aHeld = false; frame += seg; continue; }
                }
                bool behind = start < p0 + pace * (frame - from);
                Cand? pick = null; string? pickState = null;
                foreach (var c in behind ? behindOrder : aheadOrder)
                {
                    if (banned.Contains(c)) continue;
                    trials++;
                    nes.LoadState(baseState);
                    bool ok = true;
                    for (int o = 0; o < seg && ok; o++) ok = Step(PadOf(c, o, frame + o, aHeld));
                    if (!ok) continue;
                    string segEnd = nes.SaveState(); bool aEnd = Held(c.A); bool segGain = Progress() - start >= 3;
                    bool needGain = behind && c.Dir > 0, accept = false;
                    for (int v = 0; v < 4 && !accept; v++)
                    {
                        if (v > 0) nes.LoadState(segEnd);
                        bool live = true;
                        for (int o = 0; o < look && live; o++)
                        {
                            var p = new bool[8];
                            switch (v)
                            {
                                case 0: if (c.Dir > 0) p[right] = true; else if (c.Dir < 0) p[left] = true; p[jump] = aEnd && o < 16; break;
                                case 1: break;
                                case 2: p[right] = true; p[jump] = o >= 2 && o < 32; break;
                                default: if (c.Dir > 0) p[right] = true; else if (c.Dir < 0) p[left] = true; break;
                            }
                            if (holdBtn >= 0) p[holdBtn] = true;
                            live = Step(p);
                        }
                        // when ground must be gained, only the candidate's own continuation (0: as it ends, 3: jump released) counts: a jump made in the look-ahead proves nothing about this segment
                        // (or the segment itself gained ground, and then any way of living on will do)
                        if (live && (!needGain || segGain || (v is 0 or 3 && Progress() - start >= gain))) accept = true;
                    }
                    if (accept) { pick = c; pickState = segEnd; break; }
                }
                if (pick is { } pc)
                {
                    chosen.Add((frame, pc, false)); stack.Add((frame, baseState, banned, aHeld));
                    baseState = pickState!; banned = new HashSet<Cand>(); aHeld = Held(pc.A); frame += seg;
                    if (chosen.Count % 10 == 0) { nes.LoadState(baseState); Console.WriteLine($"nesauthor: frame {frame} progress {Progress()} (target {p0 + pace * (frame - from):F0}) backtracks {backtracks} trials {trials}"); }
                    continue;
                }
                // nothing lives from here: step back and ban the choice that led here
                if (stack.Count == 0 || ++backtracks > 400) { Console.Error.WriteLine($"nesauthor: no way on from frame {frame} ({backtracks} backtracks)"); break; }
                var top = stack[^1]; stack.RemoveAt(stack.Count - 1);
                var bad = chosen[^1]; chosen.RemoveAt(chosen.Count - 1);
                frame = top.frame; baseState = top.state; banned = top.banned; aHeld = top.aHeld;
                if (bad.idle) { Console.Error.WriteLine($"nesauthor: dead inside a transition at frame {frame}"); break; }
                banned.Add(bad.c);
            }

            // the script: the head, then one step per change of the pad
            var sb = new StringBuilder((head ?? "").Trim().Trim(','));
            string last = "?"; bool aH = false;
            foreach (var (f0, c, _) in chosen)
            {
                for (int o = 0; o < seg; o++)
                {
                    string t = Text(PadOf(c, o, f0 + o, aH));
                    if (t != last) { if (sb.Length > 0) sb.Append(','); sb.Append(f0 + o).Append(':').Append(t); last = t; }
                }
                aH = Held(c.A);
            }
            if (sb.Length > 0) sb.Append(','); sb.Append(frame).Append(':');
            string script = sb.ToString();

            // the proof: from power-on, no savestate
            var check = NesBenchPresets.NewMachine(bytes, Path.GetFileName(path)); var cb = check.DebugBus!; var pad2 = new NesBenchPresets.Pad(script);
            int diedAt = -1; long endProg = 0; int notAlive = 0;
            for (int f = 0; f < frame; f++)
            {
                check.SetInputs(pad2.For(f), null); check.RunFrame();
                if (f >= from)
                {
                    if (diedAt < 0 && deadC.Any(c => c.True(cb))) diedAt = f;
                    if (!aliveC.All(c => c.True(cb))) notAlive++;
                    if ((f - from) % 600 == 599) { long v = 0; foreach (int a in prog) v = v * 256 + cb.PeekRam(a); Console.WriteLine($"nesauthor: replay frame {f + 1}: progress {v}"); }
                }
            }
            foreach (int a in prog) endProg = endProg * 256 + cb.PeekRam(a);
            Console.WriteLine($"nesauthor: replay from power-on to frame {frame}: {(diedAt < 0 ? "ALIVE throughout" : $"DEAD at frame {diedAt}")}, progress {p0} -> {endProg}, frames not in play {notAlive}, backtracks {backtracks}, trials {trials}");
            if (outFile != null) File.WriteAllText(outFile, script);
            Console.WriteLine($"nesauthor: script ({script.Length} characters){(outFile != null ? " -> " + outFile : "")}");
            if (outFile == null) Console.WriteLine(script);
            return diedAt < 0 && frame >= to ? 0 : 1;
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException or FormatException) { Console.Error.WriteLine(ex.Message); return 2; }
        catch (Exception ex) { Console.Error.WriteLine(ex.ToString()); return 5; }
    }
}
