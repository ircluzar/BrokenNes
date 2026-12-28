#if NES_TWIN
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using NesEmulator;

namespace BrokenNes.Workshop.NesBench;

/// <summary>
/// <c>--nestwin</c>: the shadow twin of the NES-LAZY climb (C:/BrokenNes-work/cog/NES-LAZY/MODEL.md section 5, prerequisite P1).
/// One process, two whole machines: the reference (every switch off) and the candidate (the switches of <c>--switches</c>, or a planted bug of
/// <c>--plant</c>), same ROM, same power-on, same input, run frame by frame in lock step. Each machine folds what it does into eight streams
/// (<see cref="NesTwinTap"/>), compared after every frame, in three classes:
/// <list type="bullet">
/// <item>the bus (R, W, I, A, V): every CPU read and write outside RAM, interrupts, DMC halts, OAM DMAs, the cycle the machine saw vblank and
/// the frame start, every audio sample, every presented picture;</item>
/// <item>event stamps (P, U): the dot or APU cycle on which the vblank flag, an NMI edge, an MMC3 clock, the sprite-0 hit, the frame IRQ, the
/// DMC IRQ or a length counter's end happened. Stronger than the bus: seen whether or not the game looks at that moment;</item>
/// <item>the state (S): the savestate plus what it does not hold (MMC5 sound, the PPU's unserialised latches), frame by frame.</item>
/// </list>
/// Both machines log every record of the frame they are in, so the first record that differs is named from the run itself (stream, CPU cycle,
/// address, both values, PC, line and dot): nothing is rebuilt and no savestate is loaded to find it.
/// <para>Taking the state (and draining the audio) every frame makes every frame end a point where a lazy core must be level, which can hide a
/// debt carried over a frame end. So a real check is run twice, <c>--state-every 1</c> and <c>--state-every 0</c> (the default is both), and
/// <c>--reload-every N</c> adds a save + load of BOTH machines every N frames (stale pointers or debt after a state load).</para>
/// <para><c>--selftest</c> is the twin's own proof: null runs must find nothing, and every planted bug must be found on every ROM where it
/// changed what the machine did. <c>--mmc5fuzz</c> is the differential test of the MMC5's sound (ticket t002), which no game ROM exercises.</para>
/// Exit codes: 0 no difference (selftest: passed) | 1 a difference (selftest: failed) | 2 usage / ROM | 5 unexpected.
/// </summary>
internal static class NesTwinCli
{
    private const string Usage =
        "Usage: --nestwin --preset KEY[,KEY]|bench|holdout|twelve|probe|all | --rom FILE [--input SCRIPT]\n" +
        "       [--frames 3600]          frames after the preset's pre-roll (the pre-roll is run and compared too)\n" +
        "       [--switches LOOP,PRGPAGES,...] [--plant NAME[:SIZE]] [--json FILE] [--presets FILE]\n" +
        "       [--state-every 1,0]      S every N frames; 0 = never (no state save in the run). A list runs each (default: 1,0; with --plant: 1)\n" +
        "       [--drain-every 1]        the audio drain every N frames (0 = never: A and U are then compared as streams, not frame by frame)\n" +
        "       [--reload-every N]       both machines save and load their state every N frames\n" +
        "       --selftest [--preset bench] [--frames 3600] [--plants a,b,..]   null runs + every planted divergence on every ROM, with the pass rule\n" +
        "       --selftest-from A.json,B.json     the pass rule over the --json results of earlier --selftest runs (ROMs split over processes)\n" +
        "       --mmc5fuzz [--preset cv3] [--seed 1] [--ops 200000] [--switches MMC5DEBT | --plant mmc5skip|mmc5frame|mmc5mix]   MMC5 sound, register level\n" +
        "       --write-probe KEY FILE   write a built-in probe ROM (frameirq) to a file\n" +
        "       --list-plants";

    private sealed record PlantDef(string Name, int Default, string Origin, string What);
    // Origin: builder (run 4 builder's five), model (MODEL.md section 5 "Proof that the twin can see"), skeptic (run 4 skeptic's)
    private static readonly PlantDef[] PlantDefs =
    {
        new("status", 3, "builder", "$2002 reads see the PPU N dots later"),
        new("sprite0", 4, "builder", "sprite 0's leftmost N columns do not hit (the hit comes N dots late)"),
        new("length", 1, "builder", "APU length counters load N too high"),
        new("mmc3", 1, "builder", "the MMC3 IRQ counter reloads N too high"),
        new("dmc", 1, "builder", "DMC halts last N cycles longer"),
        new("preread", 1, "model", "PreDotsRead 1 -> 1 + N: every read sees the PPU N dots later"),
        new("nmi", 1, "model", "the vblank flag and its NMI come N dots late"),
        new("irqlate", 1, "model", "the APU frame IRQ flag is set one cycle late"),
        new("flip", 100000, "model", "the low bit of audio sample number N is flipped"),
        new("m3dot", 1, "model", "MMC3 is clocked N dots early (dot 260)"),
        new("openbus", 1, "skeptic", "PRG reads do not refresh the open-bus latch"),
        new("ppuwrite", 1, "skeptic", "PPU register writes land N dots early"),
        new("muted", 1, "skeptic", "pulse timers stand still while their channel is silent"),
        new("mmc5skip", 1, "skeptic", "the MMC5's sound is never stepped"),
        new("mmc5frame", 1, "fuzz", "the MMC5 sound's frame counter reloads N cycles late (--mmc5fuzz only)"),
        new("ppuhorizon", 1, "vr", "the PPU debt finds its events N dots late: vblank, NMI, MMC3 clocks (needs --switches APUDEBT,MMC5DEBT,LOOP,PPUDEBT)"),
        new("pixel", 1, "vr", "the last pixel of every tile run of 32 on line 100 is drawn as the backdrop (needs --switches ...PPUDEBT,PPURUN)"),
        new("apuhorizon", 1, "t004", "the APU debt runs N cycles past its horizon: frame events and DMC fetches N cycles late (needs --switches APUDEBT)"),
        new("mmc5mix", 1, "fuzz", "the MMC5 level mixed into the samples Bus.GetAudioSamples returns is one drain old (--mmc5fuzz only)"),
    };
    public static readonly string[] Plants = PlantDefs.Where(p => p.Origin != "fuzz" && p.Origin != "t004" && p.Origin != "vr").Select(p => p.Name).ToArray();
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private sealed class Side
    {
        public NES Nes = null!; public Bus Bus = null!; public NesTwinTap Tap = new() { Log = new List<NesTwinTap.Record>(48000) };
        public string? LastState, LastExtra; public bool StateTaken;
        public long SyncDots, SyncApu, SyncCpu;   // what the frame-end drain and the state save advanced this machine by (a level machine: 0)
    }

    /// <summary>What one twin run found.</summary>
    internal sealed class Result
    {
        public string Key = "", Plant = "none", Switches = "", PlantApplied = "";
        public int Frames, Preroll, FramesRun, StateEvery = 1, DrainEvery = 1, ReloadEvery;
        public int FirstStateFrame = -1, LastStateFrame = -1, StateFrames, FirstEventFrame = -1, FirstBusFrame = -1;   // -1 = never
        public string BusStreams = "", EventStreams = "";
        public long[] Counts = new long[NesTwinTap.Streams];
        public long Fired, SyncDots, SyncApu, SyncCpu; public string? Error;
        /// <summary>Only the candidate crashed (in frame <see cref="FirstBusFrame"/>): a difference, with the record where the two runs part.</summary>
        public string? CandidateCrash; public bool CrashOnly;
        public string? StateDiff, BusRecord, EventRecord; public List<string> Detail = new();
        public bool? RightBus, RightEvent, RightState;
        public bool Mismatch => FirstStateFrame >= 0 || FirstEventFrame >= 0 || FirstBusFrame >= 0;
        public bool Wrong => RightBus == false || RightEvent == false || RightState == false;
    }

    public static int Run(string[] args)
    {
        RomTestCli.EnsureConsole();
        string? preset = null, rom = null, input = null, jsonOut = null, presetsFile = null, switches = null, plant = null, stateEvery = null, plantList = null;
        int frames = 3600, drainEvery = 1, reloadEvery = 0, seed = 1, ops = 200000; bool selftest = false, fuzz = false;
        try
        {
            for (int i = 1; i < args.Length; i++)
                switch (args[i])
                {
                    case "--preset": preset = args[++i]; break;
                    case "--rom": rom = args[++i]; break;
                    case "--input": input = RomTestCli.InputArg(args[++i]); break;
                    case "--frames": frames = int.Parse(args[++i]); break;
                    case "--switches": switches = args[++i].ToUpperInvariant(); break;
                    case "--plant": plant = args[++i].ToLowerInvariant(); break;
                    case "--plants": plantList = args[++i].ToLowerInvariant(); break;
                    case "--state-every": stateEvery = args[++i]; break;
                    case "--drain-every": drainEvery = int.Parse(args[++i]); break;
                    case "--reload-every": reloadEvery = int.Parse(args[++i]); break;
                    case "--json": jsonOut = args[++i]; break;
                    case "--presets": presetsFile = args[++i]; break;
                    case "--selftest": selftest = true; break;
                    case "--mmc5fuzz": fuzz = true; break;
                    case "--seed": seed = int.Parse(args[++i]); break;
                    case "--ops": ops = int.Parse(args[++i]); break;
                    case "--selftest-from": return SelfTestFrom(args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries));
                    case "--write-probe": { string key = args[++i], file = args[++i]; byte[] bytes = NesProbeRom.Build(key); File.WriteAllBytes(file, bytes); Console.WriteLine($"{key}: {bytes.Length} bytes, sha256 {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant()} -> {file}"); return 0; }
                    case "--list-plants": foreach (var p in PlantDefs) Console.WriteLine($"{p.Name,-10} default {p.Default,-7} {p.Origin,-8} {p.What}"); return 0;
                    default: Console.Error.WriteLine($"Unknown argument: {args[i]}\n{Usage}"); return 2;
                }
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or FormatException) { Console.Error.WriteLine($"Bad arguments: {ex.Message}\n{Usage}"); return 2; }
        if (plant != null && plant != "none" && PlantDefs.All(p => p.Name != plant.Split(':')[0])) { Console.Error.WriteLine($"no plant '{plant}' (--list-plants)\n{Usage}"); return 2; }
        if (switches != null) foreach (string s in switches.Split(',', StringSplitOptions.RemoveEmptyEntries)) if (Array.IndexOf(NesLazySwitches.Names, s) < 0) { Console.Error.WriteLine($"no switch '{s}' (have: {string.Join(", ", NesLazySwitches.Names)})"); return 2; }
        string[] selfPlants = plantList != null ? plantList.Split(',', StringSplitOptions.RemoveEmptyEntries) : Plants;
        foreach (string p in selfPlants) if (Array.IndexOf(Plants, p.Split(':')[0]) < 0) { Console.Error.WriteLine($"no plant '{p}' (--list-plants)"); return 2; }

        try
        {
            if (fuzz) return Mmc5Fuzz(presetsFile, preset ?? "cv3", switches ?? "", plant ?? "none", seed, ops);
            var jobs = new List<(string key, byte[] rom, string name, string input, int preroll, int frames)>();
            if (rom != null) { string path = RomStore.Map(rom); jobs.Add((Path.GetFileNameWithoutExtension(path), File.ReadAllBytes(path), Path.GetFileName(path), input ?? "", 0, frames)); }
            else
                foreach (var p in NesBenchPresets.Select(NesBenchPresets.Load(presetsFile), preset ?? (selftest ? "bench" : throw new FormatException("--preset or --rom is needed"))))
                    jobs.Add((p.Key, NesBenchPresets.ReadRom(p, out string path), Path.GetFileName(path), input ?? p.Input, p.Preroll, p.TwinFrames > 0 && p.Set == "probe" ? p.TwinFrames : frames));
            int[] modes = (stateEvery ?? (plant != null && plant != "none" ? "1" : "1,0")).Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();

            var results = new List<Result>(); bool bad = false;
            foreach (var (key, bytes, name, script, preroll, n) in jobs)
            {
                string full = NesBenchPresets.ExpandInput(script, preroll + n + 600);
                if (!selftest)
                    foreach (int se in modes)
                    {
                        var r = Twin(key, bytes, name, full, preroll, n, switches ?? "", plant ?? "none", se, drainEvery, reloadEvery);
                        Print(r); results.Add(r); bad |= r.Mismatch || r.Error != null;
                    }
                else
                {
                    // the null runs: with the state every frame, with no state at all, and with both machines reloaded every 300 frames
                    // and with no state and no drain at all (A and U compared as streams)
                    foreach (var (se, re, de) in new[] { (1, 0, drainEvery), (0, 0, drainEvery), (1, 300, drainEvery), (0, 0, 0) }) { var r0 = Twin(key, bytes, name, full, preroll, n, "", "none", se, de, re); Print(r0); results.Add(r0); }
                    foreach (string pl in selfPlants) { var r = Twin(key, bytes, name, full, preroll, n, "", pl, 1, drainEvery, 0); Print(r); results.Add(r); }
                }
            }
            if (selftest) bad = !SelfTestVerdict(results, jobs.Select(j => j.key).ToList());
            if (jsonOut != null) File.WriteAllText(jsonOut, JsonSerializer.Serialize(results.Select(r => new
            {
                preset = r.Key, plant = r.Plant, switches = r.Switches, plant_applied = r.PlantApplied, frames = r.Frames, preroll = r.Preroll, frames_run = r.FramesRun,
                state_every = r.StateEvery, drain_every = r.DrainEvery, reload_every = r.ReloadEvery, mismatch = r.Mismatch, fired = r.Fired,
                first_bus_frame = r.FirstBusFrame, first_event_frame = r.FirstEventFrame, first_state_frame = r.FirstStateFrame, last_state_frame = r.LastStateFrame, state_frames = r.StateFrames,
                bus_streams = r.BusStreams, event_streams = r.EventStreams, bus_record = r.BusRecord, event_record = r.EventRecord, state_diff = r.StateDiff,
                right_bus = r.RightBus, right_event = r.RightEvent, right_state = r.RightState,
                sync_dots = r.SyncDots, sync_apu_cycles = r.SyncApu, sync_cpu_cycles = r.SyncCpu, detail = r.Detail, error = r.Error, candidate_crash = r.CandidateCrash,
                records = NesTwinTap.StreamNames.Select((nm, i) => new { stream = nm, count = r.Counts[i] }),
            }), new JsonSerializerOptions { WriteIndented = true }));
            Console.Out.Flush();
            return bad ? 1 : 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException or FormatException or InvalidOperationException) { Console.Error.WriteLine(ex.Message); return 2; }
        catch (Exception ex) { Console.Error.WriteLine(ex.ToString()); return 5; }
    }

    /// <summary>The size of a planted bug when <c>--plant NAME</c> names none (<c>--plant NAME:SIZE</c> does).</summary>
    internal static int DefaultSize(string plant) => PlantDefs.First(p => p.Name == plant).Default;

    // ---- one machine ---------------------------------------------------------------------------------------------------------------------
    private static Side Build(byte[] rom, string name, string switches, string plant, out string applied, bool tap = true)
    {
        var s = new Side();
        NesLazySwitches.NextSpec = switches;   // "" = every switch off: the reference never reads the environment
        try { s.Nes = NesBenchPresets.NewMachine(rom, name); } finally { NesLazySwitches.NextSpec = null; }
        s.Bus = s.Nes.DebugBus!;
        applied = "";
        if (plant != "none")
        {
            string[] pl = plant.Split(':');
            int size = pl.Length > 1 ? int.Parse(pl[1]) : DefaultSize(pl[0]);
            var ppu = s.Bus.ppu as PPU_FIX; var apu = s.Bus.ActiveAPU as APU_FIX;
            switch (pl[0])
            {
                case "status": s.Bus.TwinPlantStatusDots = size; applied = $"Bus: $2002 reads see the PPU {size} dot(s) later"; break;
                case "dmc": s.Bus.TwinPlantDmcStall = size; applied = $"Bus: DMC halts last {size} cycle(s) longer"; break;
                case "sprite0": if (ppu != null) { ppu.TwinPlantSprite0 = size; applied = $"PPU_FIX: sprite 0's leftmost {size} column(s) do not hit (the hit comes {size} dot(s) late)"; } break;
                case "length": if (apu != null) { apu.TwinPlantLength = size; applied = $"APU_FIX: length counters load {size} too high"; } break;
                case "mmc3": if (s.Bus.cartridge.mapper is Mapper4 m) { m.TwinPlantReload = size; applied = $"Mapper4: the IRQ counter reloads {size} too high"; } break;
                case "preread": s.Bus.TwinPlantPreRead = size; applied = $"Bus: PreDotsRead 1 -> {1 + size} (every read sees the PPU {size} dot(s) later)"; break;
                case "nmi": if (ppu != null) { ppu.TwinPlantNmiDots = size; applied = $"PPU_FIX: the vblank flag and its NMI at 241:{1 + size}"; } break;
                case "irqlate": if (apu != null) { apu.TwinPlantIrqLate = 1; applied = "APU_FIX: the frame IRQ flag is set 1 cycle late"; } break;
                case "flip": if (apu != null) { apu.TwinPlantFlipAt = size; applied = $"APU_FIX: the low bit of audio sample #{size} is flipped"; } break;
                case "m3dot": if (ppu != null && s.Bus.cartridge.mapper is Mapper4) { ppu.TwinPlantM3Early = size; applied = $"PPU_FIX: MMC3 clocked on dot {261 - size}"; } break;
                case "openbus": s.Bus.TwinPlantOpenBus = 1; applied = "Bus: PRG reads do not refresh the open-bus latch"; break;
                case "ppuwrite": s.Bus.TwinPlantPpuWriteDots = size; applied = $"Bus: PPU register writes land {size} dot(s) early"; break;
                case "muted": if (apu != null) { apu.TwinPlantMuted = 1; applied = "APU_FIX: pulse timers stand still while their channel is silent"; } break;
                case "ppuhorizon": if (s.Bus.Lazy.PpuDebt) { s.Bus.TwinPlantPpuHorizon = size; applied = $"Bus: the PPU debt runs {size} dot(s) past its events"; } break;
                case "pixel": if (s.Bus.Lazy.PpuRun) { s.Bus.TwinPlantPixel = size; applied = "PPU_FIX: one pixel wrong on line 100"; } break;
                case "apuhorizon": if (s.Bus.Lazy.ApuDebt) { s.Bus.TwinPlantApuHorizon = size; applied = $"Bus: the APU debt runs {size} cycle(s) past its horizon"; } break;
                case "mmc5skip": s.Bus.TwinPlantMmc5Skip = 1; applied = "Bus: the MMC5's sound is never stepped"; break;
                case "mmc5frame": s.Bus.TwinPlantMmc5Frame = size; applied = $"MMC5Audio: the frame counter reloads {size} cycle(s) late"; break;
                case "mmc5mix": s.Bus.TwinPlantMmc5Mix = 1; applied = "Bus: the MMC5 level mixed into the drained samples is one drain old"; break;
            }
        }
        if (tap) s.Bus.Twin = s.Tap;
        return s;
    }

    private static (long dots, long apu, long cpu) Clock(Side s) => (s.Bus.ppu is IPpuFixTiming t ? t.DotCounter : 0, s.Bus.ApuClock, s.Nes.DebugCpuCycle);

    private static void Frame(Side s, bool[] pad, int f, int stateEvery, int drainEvery, int reloadEvery)
    {
        s.Tap.Log!.Clear();
        s.Nes.SetInputs(pad, null);
        s.Nes.RunFrame();
        var c0 = Clock(s);
        if (drainEvery > 0 && f % drainEvery == drainEvery - 1)
            for (float[] a = s.Bus.GetAudioSamples(); a.Length > 0; a = s.Bus.GetAudioSamples()) { }   // the drain: the MMC5 mix is hooked there
        s.StateTaken = stateEvery > 0 && f % stateEvery == stateEvery - 1;
        if (s.StateTaken)
        {
            s.LastState = s.Nes.SaveState(); s.LastExtra = s.Bus.TwinExtraState();
            s.Tap.OnState(s.Bus, s.LastState, s.LastExtra);
        }
        var c1 = Clock(s);
        s.SyncDots += c1.dots - c0.dots; s.SyncApu += c1.apu - c0.apu; s.SyncCpu += c1.cpu - c0.cpu;
        if (reloadEvery > 0 && f % reloadEvery == reloadEvery - 1)
        {
            var before = s.Bus;
            s.Nes.LoadState(s.Nes.SaveState());
            if (!ReferenceEquals(before, s.Nes.DebugBus) || s.Bus.Twin != s.Tap) throw new InvalidOperationException("the state load replaced the machine's bus: the tap is gone");
        }
    }

    // ---- the twin run ---------------------------------------------------------------------------------------------------------------------
    internal static Result Twin(string key, byte[] rom, string name, string script, int preroll, int frames, string switches, string plant, int stateEvery, int drainEvery, int reloadEvery)
    {
        int total = preroll + frames;
        var res = new Result { Key = key, Plant = plant, Switches = switches, Frames = total, Preroll = preroll, StateEvery = stateEvery, DrainEvery = drainEvery, ReloadEvery = reloadEvery };
        var a = Build(rom, name, "", "none", out _);
        var b = Build(rom, name, switches, plant, out res.PlantApplied);
        if (plant != "none" && res.PlantApplied.Length == 0) { res.Error = $"plant '{plant}' does not apply to this machine ({b.Bus.cartridge.mapper.GetType().Name})"; return res; }
        var padA = new NesBenchPresets.Pad(script); var padB = new NesBenchPresets.Pad(script);
        bool isPlant = plant != "none";
        // With no drain a lazy APU may carry its debt over a frame end: it makes the same samples and the same events, some of them a frame later.
        // So A and U are then compared as streams (record against record, whatever frame each machine made it in), not by their per-frame
        // hashes and counts; the run's end levels both machines (a state save) and nothing may be left over.
        var lag = drainEvery == 0 ? new StreamLag() : null;
        for (int f = 0; f < total; f++)
        {
            Frame(a, padA.For(f), f, stateEvery, drainEvery, reloadEvery); Frame(b, padB.For(f), f, stateEvery, drainEvery, reloadEvery);
            res.FramesRun = f + 1;
            // The reference crashed: nothing can be judged. Only the candidate crashed: that is a difference; this frame is compared like any
            // other, so the record where the two runs part is named.
            if (a.Nes.IsCrashed()) { res.Error = $"the reference crashed at frame {f}: {a.Nes.GetCrashInfo()} (candidate crashed: {b.Nes.IsCrashed()})"; break; }
            if (b.Nes.IsCrashed()) res.CandidateCrash = $"the candidate crashed in frame {f}: {b.Nes.GetCrashInfo()}";
            var busNames = new List<string>(); var evNames = new List<string>();
            for (int i = 0; i < NesTwinTap.Streams; i++)
                if (i != NesTwinTap.S && !(lag != null && i is NesTwinTap.A or NesTwinTap.U) && (a.Tap.Hash[i] != b.Tap.Hash[i] || a.Tap.Count[i] != b.Tap.Count[i])) (NesTwinTap.IsBus(i) ? busNames : evNames).Add(NesTwinTap.StreamNames[i]);
            if (lag != null)
            {
                lag.Take(a.Tap.Log!, b.Tap.Log!);
                if (lag.Diff[0] != null) busNames.Add("A");
                if (lag.Diff[1] != null) evNames.Add("U");
            }
            // the state: this frame's own (not a rolling hash), so a difference that heals shows as a short one
            if (a.StateTaken && a.Tap.LastState != b.Tap.LastState)
            {
                if (res.FirstStateFrame < 0) { res.FirstStateFrame = f; res.StateDiff = StateDiff(a.LastState!, b.LastState!, a.LastExtra!, b.LastExtra!); }
                res.LastStateFrame = f; res.StateFrames++;
            }
            if (evNames.Count > 0 && res.FirstEventFrame < 0)
            {
                res.FirstEventFrame = f; res.EventStreams = string.Join(",", evNames);
                res.EventRecord = FirstDifference(a.Tap.Log!, b.Tap.Log!, r => lag != null ? r.Stream == NesTwinTap.P : NesTwinTap.IsEvent(r.Stream), true, out _, out _) ?? lag?.Diff[1];
            }
            if (busNames.Count > 0)
            {
                res.FirstBusFrame = f; res.BusStreams = string.Join(",", busNames);
                CompareBus(res, a.Tap.Log!, b.Tap.Log!, lag);
                break;
            }
            if (res.CandidateCrash != null)
            {   // crashed with every record of the frame equal so far (the crash itself is the first difference)
                res.FirstBusFrame = f; res.BusStreams = "crash"; res.BusRecord = res.CandidateCrash + "; no record differs before it"; res.CrashOnly = true;
                break;
            }
            // a real check stops at the first difference of any class; a planted bug runs on, to see whether the bus ever shows it
            if (!isPlant && res.Mismatch) break;
        }
        if (lag != null && res.Error == null && res.FirstBusFrame < 0 && res.FramesRun == total)
        {
            // the end of a run with no drain: level both machines (the state save is a sync point of every lazy stage), then the streams must be equal to the last record
            a.Tap.Log!.Clear(); b.Tap.Log!.Clear();
            a.Nes.SaveState(); a.Bus.TwinExtraState(); b.Nes.SaveState(); b.Bus.TwinExtraState();
            lag.Take(a.Tap.Log!, b.Tap.Log!); lag.End();
            if (lag.Diff[1] != null && res.FirstEventFrame < 0) { res.FirstEventFrame = total - 1; res.EventStreams = "U"; res.EventRecord = lag.Diff[1]; }
            if (lag.Diff[0] != null) { res.FirstBusFrame = total - 1; res.BusStreams = "A"; res.BusRecord = lag.Diff[0]; busRef = lag.Ref[0]; busCand = lag.Cand[0]; }
        }
        Array.Copy(a.Tap.Count, res.Counts, NesTwinTap.Streams);
        res.Fired = b.Bus.TwinFired + (b.Bus.cartridge.mapper is Mapper4 m4 ? m4.TwinFired : 0);
        res.SyncDots = b.SyncDots; res.SyncApu = b.SyncApu; res.SyncCpu = b.SyncCpu;
        if (isPlant) Judge(res);
        return res;
    }

    private static string Rec(in NesTwinTap.Record r)
    {
        string where = r.Line >= 0 ? $" pc=${r.Pc:X4} line={r.Line} dot={r.Dot}" : $" pc=${r.Pc:X4}";
        switch (r.Stream)
        {
            case NesTwinTap.R: return $"R cycle={r.Cycle} read ${r.Address:X4} = ${r.Value:X2}{(r.Kind != 0 ? " (inside another access: DMC fetch or DMA source)" : "")}{where}";
            case NesTwinTap.W: return $"W cycle={r.Cycle} write ${r.Address:X4} = ${r.Value:X2}{where}";
            case NesTwinTap.I:
                return r.Kind switch
                {
                    NesTwinTap.KindNmi => $"I cycle={r.Cycle} NMI entry, pushes PC ${r.Address:X4}{where}",
                    NesTwinTap.KindIrq => $"I cycle={r.Cycle} IRQ entry, pushes PC ${r.Address:X4}{where}",
                    NesTwinTap.KindBrk => $"I cycle={r.Cycle} BRK entry, pushes PC ${r.Address:X4}{where}",
                    NesTwinTap.KindDmcHalt => $"I cycle={r.Cycle} DMC halt of {r.Value} cycles on the read of {(r.Address > 0xFFFF ? "a dummy cycle" : $"${r.Address:X4}")}{where}",
                    NesTwinTap.KindOamDma => $"I cycle={r.Cycle} OAM DMA of {r.Value} cycles from page ${r.Address:X2}{where}",
                    NesTwinTap.KindVblankSeen => $"I cycle={r.Cycle} the machine saw the PPU enter vblank{where}",
                    NesTwinTap.KindFrameStartSeen => $"I cycle={r.Cycle} the machine saw the PPU start a frame{where}",
                    _ => $"I cycle={r.Cycle} DMC fetch inside an OAM DMA{where}",
                };
            case NesTwinTap.A: return r.Kind == 0 ? $"A sample #{r.Cycle} bits ${(uint)r.Value:X8} ({BitConverter.Int32BitsToSingle((int)r.Value).ToString("R", Inv)}){where}" : $"A MMC5 mix after sample #{r.Cycle}: ${(uint)r.Value:X8} on {r.Address} samples";
            case NesTwinTap.V: return $"V frame presented on cycle={r.Cycle}, picture hash {(ulong)r.Value:X16}{where}";
            case NesTwinTap.P:
                return r.Kind switch
                {
                    NesTwinTap.EvVblankFlag => $"P vblank flag set on dot {r.Cycle}{where}",
                    NesTwinTap.EvNmiEdge => $"P NMI edge on dot {r.Cycle}{(r.Value != 0 ? " (by a $2000 write)" : "")}{where}",
                    NesTwinTap.EvMmc3Clock => $"P MMC3 clocked on dot {r.Cycle}{(r.Value != 0 ? ", IRQ raised" : "")}{where}",
                    _ => $"P sprite-0 hit set on line {r.Cycle}, column {r.Value}{where}",
                };
            case NesTwinTap.U:
                return r.Kind switch
                {
                    NesTwinTap.EvFrameIrq => $"U frame IRQ flag set on APU cycle {r.Cycle}{where}",
                    NesTwinTap.EvDmcIrq => $"U DMC IRQ flag set on APU cycle {r.Cycle}{where}",
                    _ => $"U length counter(s) ran out on APU cycle {r.Cycle}, channel mask {r.Value}{where}",
                };
            default: return $"S state #{r.Cycle} hash {(ulong)r.Value:X16}";
        }
    }

    // The first record of the frame's logs that differs, among those <paramref name="pick"/> selects. perStream: each stream is its own ordered
    // story (A, V, P, U); else the selected records are one story (R, W and I: the bus in time order).
    private static string? FirstDifference(List<NesTwinTap.Record> a, List<NesTwinTap.Record> b, Func<NesTwinTap.Record, bool> pick, bool perStream, out NesTwinTap.Record? refRec, out NesTwinTap.Record? candRec)
    {
        refRec = candRec = null;
        var groups = perStream ? a.Concat(b).Where(pick).Select(r => (int)r.Stream).Distinct().OrderBy(s => s).Select(s => (Func<NesTwinTap.Record, bool>)(r => r.Stream == s)).ToList() : new List<Func<NesTwinTap.Record, bool>> { pick };
        foreach (var g in groups)
        {
            var x = a.Where(g).ToList(); var y = b.Where(g).ToList();
            int n = Math.Min(x.Count, y.Count), i = 0;
            while (i < n && x[i].SameAs(y[i])) i++;
            if (i == n && x.Count == y.Count) continue;
            if (i < x.Count) refRec = x[i];
            if (i < y.Count) candRec = y[i];
            return i < n ? $"record {i + 1}: reference {Rec(x[i])} | candidate {Rec(y[i])}"
                : x.Count > y.Count ? $"record {i + 1}: reference {Rec(x[i])} | candidate has no more records in this frame ({y.Count})"
                : $"record {i + 1}: reference has no more records in this frame ({x.Count}) | candidate {Rec(y[i])}";
        }
        return null;
    }

    private static NesTwinTap.Record? busRef, busCand;   // the bus record named last (for Judge; one run at a time)
    private static void CompareBus(Result res, List<NesTwinTap.Record> a, List<NesTwinTap.Record> b, StreamLag? lag)
    {
        // R, W and I are one ordered story (the bus); A and V are each their own
        res.BusRecord = FirstDifference(a, b, r => r.Stream <= NesTwinTap.I, false, out busRef, out busCand);
        string? av = FirstDifference(a, b, r => r.Stream == NesTwinTap.V || (lag == null && r.Stream == NesTwinTap.A), true, out var ar, out var ac);
        if (av == null && lag?.Diff[0] != null) { av = lag.Diff[0]; ar = lag.Ref[0]; ac = lag.Cand[0]; }   // A as a stream (no drain)
        if (res.BusRecord == null) { res.BusRecord = av; busRef = ar; busCand = ac; }
        else if (av != null) res.Detail.Add("also: " + av);
    }

    /// <summary>A and U compared as streams (<c>--drain-every 0</c>): each machine's records wait until the other has made its own; equal
    /// heads leave together, the first unequal pair is the difference. What one machine has not made yet is a debt, not a difference,
    /// until the run's end (<see cref="End"/>).</summary>
    private sealed class StreamLag
    {
        private static readonly int[] Which = { NesTwinTap.A, NesTwinTap.U };
        private readonly Queue<NesTwinTap.Record>[] qa = { new(), new() }, qb = { new(), new() };
        private readonly long[] matched = new long[2];
        public readonly string?[] Diff = new string?[2]; public readonly NesTwinTap.Record?[] Ref = new NesTwinTap.Record?[2], Cand = new NesTwinTap.Record?[2];
        public long MaxLag;   // the most records one machine was ahead of the other after a frame
        public void Take(List<NesTwinTap.Record> a, List<NesTwinTap.Record> b)
        {
            for (int k = 0; k < 2; k++)
            {
                if (Diff[k] != null) continue;
                foreach (var r in a) if (r.Stream == Which[k]) qa[k].Enqueue(r);
                foreach (var r in b) if (r.Stream == Which[k]) qb[k].Enqueue(r);
                while (qa[k].Count > 0 && qb[k].Count > 0)
                {
                    var x = qa[k].Peek(); var y = qb[k].Peek();
                    if (!x.SameAs(y)) { Diff[k] = $"record {matched[k] + 1} of the stream: reference {Rec(x)} | candidate {Rec(y)}"; Ref[k] = x; Cand[k] = y; break; }
                    qa[k].Dequeue(); qb[k].Dequeue(); matched[k]++;
                }
                MaxLag = Math.Max(MaxLag, Math.Max(qa[k].Count, qb[k].Count));
            }
        }
        public void End()
        {
            for (int k = 0; k < 2; k++)
            {
                if (Diff[k] != null || (qa[k].Count == 0 && qb[k].Count == 0)) continue;
                if (qa[k].Count > 0) { Ref[k] = qa[k].Peek(); Diff[k] = $"record {matched[k] + 1} of the stream: reference {Rec(qa[k].Peek())} | the candidate never made it ({qa[k].Count} record(s) short at the run's end, after both machines were levelled)"; }
                else { Cand[k] = qb[k].Peek(); Diff[k] = $"record {matched[k] + 1} of the stream: the reference has no more records | candidate {Rec(qb[k].Peek())} ({qb[k].Count} more at the run's end, after both machines were levelled)"; }
            }
        }
    }

    // The planted bug's own signature: is the record (and the state field) the twin named one the bug touches?
    private static void Judge(Result r)
    {
        string plant = r.Plant.Split(':')[0], st = r.StateDiff ?? "", ev = r.EventRecord ?? "";
        bool Any(string s, params string[] keys) => keys.Any(k => s.Contains(k, StringComparison.OrdinalIgnoreCase));
        if (r.FirstStateFrame >= 0)
            r.RightState = plant switch
            {
                "length" => Any(st, "apu"),
                "irqlate" => Any(st, "apu", "cpu", "irq"),
                "muted" => Any(st, "apu"),
                "mmc3" or "m3dot" => Any(st, "mapper", "mmc3ClockedLine", "cpu", "ppu", "irq"),
                "flip" => false,   // one sample's bit is in no state
                "mmc5skip" => Any(st, "mmc5audio"),
                _ => true,         // the plants that move the PPU or the bus against the CPU reach every part of the state
            };
        if (r.FirstEventFrame >= 0)
            r.RightEvent = plant switch
            {
                "sprite0" => Any(ev, "sprite-0"),
                "nmi" => Any(ev, "vblank flag", "NMI edge"),
                "irqlate" => Any(ev, "frame IRQ"),
                "length" => Any(ev, "length counter", "frame IRQ", "DMC IRQ"),
                "mmc3" or "m3dot" => Any(ev, "MMC3"),
                "status" or "preread" or "ppuwrite" or "dmc" or "openbus" or "apuhorizon" => true,   // these move the CPU against the PPU or the APU: any stamp can be the first
                _ => false,   // flip, muted, mmc5skip touch no event
            };
        if (r.FirstBusFrame >= 0 && !r.CrashOnly)   // a crash with no differing record: found, nothing to judge
        {
            // The two machines can name different records at the first difference (a record one side has earlier): either may be the right one.
            var rr = busRef; var rc = busCand;
            bool Kind(byte k) => (rr is { Stream: NesTwinTap.I } x && x.Kind == k) || (rc is { Stream: NesTwinTap.I } y && y.Kind == k);
            bool Right(int stream, int addr)
            {
            bool ppuReg = stream == NesTwinTap.R && addr >= 0x2000 && addr < 0x4000;
            return plant switch
            {
                "status" => (stream == NesTwinTap.R && (addr & 0xE007) == 0x2002) || stream == NesTwinTap.V || stream == NesTwinTap.I,
                "sprite0" => stream == NesTwinTap.R && (addr & 0xE007) == 0x2002,
                "length" => (stream == NesTwinTap.R && addr == 0x4015) || stream == NesTwinTap.A,
                "mmc3" or "m3dot" => Kind(NesTwinTap.KindIrq) || stream == NesTwinTap.V || stream == NesTwinTap.R || stream == NesTwinTap.W,
                "dmc" => Kind(NesTwinTap.KindDmcHalt) || Kind(NesTwinTap.KindDmcInOamDma) || Kind(NesTwinTap.KindOamDma),
                "preread" => ppuReg || stream == NesTwinTap.I || stream == NesTwinTap.V,
                "nmi" => Kind(NesTwinTap.KindNmi) || Kind(NesTwinTap.KindVblankSeen) || ppuReg || stream == NesTwinTap.V,
                "irqlate" => (stream == NesTwinTap.R && addr == 0x4015) || Kind(NesTwinTap.KindIrq),
                "flip" or "muted" => stream == NesTwinTap.A,
                "openbus" => stream == NesTwinTap.R,
                "mmc5skip" => stream == NesTwinTap.A || (stream == NesTwinTap.R && addr >= 0x5000 && addr <= 0x5015),
                _ => true,
            };
            }
            r.RightBus = (rr is { } ra && Right(ra.Stream, ra.Address)) || (rc is { } rb && Right(rb.Stream, rb.Address));
        }
    }

    // ---- which part of the state differs ---------------------------------------------------------------------------------------------------
    private static string StateDiff(string a, string b, string extraA, string extraB)
    {
        var found = new List<string>();
        if (a != b)
            try
            {
                using var da = JsonDocument.Parse(a); using var db = JsonDocument.Parse(b);
                DiffElement("", da.RootElement, db.RootElement, found);
                if (found.Count == 0) found.Add("state text differs, no field found");
            }
            catch (Exception ex) { found.Add("state differs (not parsed: " + ex.Message + ")"); }
        if (extraA != extraB)
        {   // "group{k=v k=v} group{...}": name the fields
            string[] x = extraA.Split(' '), y = extraB.Split(' '); string group = "";
            for (int i = 0, shown = 0; i < Math.Min(x.Length, y.Length) && shown < 6; i++)
            {
                int brace = x[i].IndexOf('{'); if (brace > 0) group = x[i][..brace];
                if (x[i] != y[i]) { found.Add($"not in the savestate: {group} {x[i].TrimEnd('}', ']')} vs {y[i].TrimEnd('}', ']')}"); shown++; }
            }
        }
        return found.Count == 0 ? "?" : string.Join("; ", found.Take(8)) + (found.Count > 8 ? $"; ... {found.Count - 8} more" : "");
    }

    private static void DiffElement(string path, JsonElement a, JsonElement b, List<string> found)
    {
        if (found.Count > 40) return;
        if (a.ValueKind != b.ValueKind) { found.Add($"{path}: kind {a.ValueKind} vs {b.ValueKind}"); return; }
        switch (a.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in a.EnumerateObject())
                {
                    string sub = path.Length == 0 ? p.Name : path + "." + p.Name;
                    if (!b.TryGetProperty(p.Name, out var q)) { found.Add($"{sub}: only in the reference"); continue; }
                    DiffElement(sub, p.Value, q, found);
                }
                foreach (var q in b.EnumerateObject()) if (!a.TryGetProperty(q.Name, out _)) found.Add($"{(path.Length == 0 ? q.Name : path + "." + q.Name)}: only in the candidate");
                break;
            case JsonValueKind.Array:
                {
                    int n = Math.Min(a.GetArrayLength(), b.GetArrayLength()), shown = 0;
                    if (a.GetArrayLength() != b.GetArrayLength()) found.Add($"{path}: length {a.GetArrayLength()} vs {b.GetArrayLength()}");
                    for (int i = 0; i < n && shown < 3; i++) { int before = found.Count; DiffElement($"{path}[{i}]", a[i], b[i], found); if (found.Count > before) shown++; }
                    break;
                }
            case JsonValueKind.String:
                {
                    string x = a.GetString()!, y = b.GetString()!;
                    if (x == y) return;
                    // the cores' own states are JSON text inside the state: look inside
                    if (x.Length > 1 && x[0] == '{' && y.Length > 1 && y[0] == '{')
                    {
                        try { using var dx = JsonDocument.Parse(x); using var dy = JsonDocument.Parse(y); int before = found.Count; DiffElement(path, dx.RootElement, dy.RootElement, found); if (found.Count > before) return; } catch { }
                    }
                    if (x.Length > 48 || y.Length > 48) { int i = 0, n = Math.Min(x.Length, y.Length); while (i < n && x[i] == y[i]) i++; found.Add($"{path}: differs from character {i} (lengths {x.Length} / {y.Length})"); }
                    else found.Add($"{path}: \"{x}\" vs \"{y}\"");
                    break;
                }
            default:
                if (a.GetRawText() != b.GetRawText()) found.Add($"{path}: {a.GetRawText()} vs {b.GetRawText()}");
                break;
        }
    }

    // ---- output --------------------------------------------------------------------------------------------------------------------------
    private static string Mode(Result r) => $"state every {(r.StateEvery == 0 ? "never" : r.StateEvery.ToString())}" + (r.DrainEvery != 1 ? $", drain every {(r.DrainEvery == 0 ? "never" : r.DrainEvery.ToString())}" : "") + (r.ReloadEvery > 0 ? $", reload every {r.ReloadEvery}" : "");

    private static void Print(Result r)
    {
        string what = r.Plant != "none" ? $"plant={r.Plant}" : r.Switches.Length > 0 ? $"switches={r.Switches}" : "null (candidate = reference)";
        what += $" [{Mode(r)}]";
        if (r.Error != null) { Console.WriteLine($"nestwin: {r.Key} {what}: NOT RUN / ERROR: {r.Error}"); Console.Out.Flush(); return; }
        string counts = string.Join(" ", NesTwinTap.StreamNames.Select((n, i) => $"{n}={r.Counts[i]}"));
        string sync = $"frame-end drain + state save advanced the candidate by {r.SyncDots} dots, {r.SyncApu} APU cycles, {r.SyncCpu} CPU cycles";
        string fired = r.Plant != "none" ? $"   [the plant changed the machine {r.Fired} time(s)]" : "";
        if (!r.Mismatch) { Console.WriteLine($"nestwin: {r.Key} {what}: SAME over {r.FramesRun} frames (pre-roll {r.Preroll}) ({counts}); {sync}{fired}"); Console.Out.Flush(); return; }
        var sb = new StringBuilder();
        sb.Append($"nestwin: {r.Key} {what}: DIFFERENT");
        sb.Append(r.FirstBusFrame >= 0 ? $", on the bus from frame {r.FirstBusFrame} ({r.BusStreams})" : $", nothing on the bus in {r.FramesRun} frames");
        if (r.FirstEventFrame >= 0) sb.Append($", event stamps from frame {r.FirstEventFrame} ({r.EventStreams})");
        if (r.FirstStateFrame >= 0) sb.Append($", state from frame {r.FirstStateFrame} ({r.StateFrames} frame(s), last {r.LastStateFrame})");
        if (r.Plant != "none") sb.Append(r.Wrong ? "  WRONG RECORD" : "  RIGHT RECORD");
        sb.AppendLine();
        if (r.PlantApplied.Length > 0) sb.AppendLine($"    planted: {r.PlantApplied}{fired}");
        if (r.CandidateCrash != null && !r.CrashOnly) sb.AppendLine($"    {r.CandidateCrash}");
        if (r.BusRecord != null) sb.AppendLine($"    bus, frame {r.FirstBusFrame}: {r.BusRecord}");
        if (r.EventRecord != null) sb.AppendLine($"    event, frame {r.FirstEventFrame}: {r.EventRecord}");
        if (r.StateDiff != null) sb.AppendLine($"    state, frame {r.FirstStateFrame}: {r.StateDiff}");
        foreach (string d in r.Detail) sb.AppendLine("    " + d);
        sb.AppendLine($"    {sync}");
        Console.Write(sb.ToString()); Console.Out.Flush();
    }

    private static int SelfTestFrom(string[] files)
    {
        var results = new List<Result>(); var keys = new List<string>();
        foreach (string f in files)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(f));
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                bool? B(string n) => e.GetProperty(n).ValueKind is JsonValueKind.True or JsonValueKind.False ? e.GetProperty(n).GetBoolean() : null;
                var r = new Result
                {
                    Key = e.GetProperty("preset").GetString()!, Plant = e.GetProperty("plant").GetString()!, Frames = e.GetProperty("frames").GetInt32(), FramesRun = e.GetProperty("frames_run").GetInt32(),
                    StateEvery = e.GetProperty("state_every").GetInt32(), ReloadEvery = e.GetProperty("reload_every").GetInt32(), Fired = e.GetProperty("fired").GetInt64(),
                    DrainEvery = e.TryGetProperty("drain_every", out var de) ? de.GetInt32() : 1,
                    CandidateCrash = e.TryGetProperty("candidate_crash", out var cc) && cc.ValueKind == JsonValueKind.String ? cc.GetString() : null,
                    FirstStateFrame = e.GetProperty("first_state_frame").GetInt32(), FirstEventFrame = e.GetProperty("first_event_frame").GetInt32(), FirstBusFrame = e.GetProperty("first_bus_frame").GetInt32(),
                    StateFrames = e.GetProperty("state_frames").GetInt32(), RightBus = B("right_bus"), RightEvent = B("right_event"), RightState = B("right_state"),
                    Error = e.GetProperty("error").ValueKind == JsonValueKind.String ? e.GetProperty("error").GetString() : null,
                };
                results.Add(r); if (!keys.Contains(r.Key)) keys.Add(r.Key);
            }
        }
        return SelfTestVerdict(results, keys) ? 0 : 1;
    }

    // The twin's own proof. Null runs (state every frame, no state, reload every 300): nothing on any ROM. Each planted bug: found, and named
    // right, on EVERY ROM where it changed what the machine did (fired > 0); a ROM where it never fired does not use that hardware. The three
    // classes are counted apart, and MODEL.md's own bar (the right first record on the bus on at least 5 of the ROMs) is reported per plant.
    private static bool SelfTestVerdict(List<Result> results, List<string> keys)
    {
        bool ok = true; const int W = 22;
        Console.WriteLine();
        Console.WriteLine($"nestwin selftest: {keys.Count} ROMs. Cell: bFRAME = first frame the bus shows it, eFRAME = first frame an event stamp shows it, sFRAME = first frame the state shows it; '!' = a wrong record was named;");
        Console.WriteLine("  same = nothing found although the plant fired (a MISS); unused = the plant never changed the machine on this ROM (0 fired); n/a = the plant does not apply to this board; (n) = times the plant fired");
        Console.WriteLine("  crash bFRAME = only the candidate crashed, in that frame (found, counted on the bus). Null rows: null = state every frame; null-S = no state; null+load = reload every 300; null-S-D = no state, no drain (A and U as streams)");
        Console.WriteLine("  " + "plant".PadRight(10) + string.Join("", keys.Select(k => k.PadRight(W))) + "result");
        var nulls = results.Where(r => r.Plant == "none").ToList();
        foreach (var grp in nulls.GroupBy(r => (r.StateEvery, r.ReloadEvery, r.DrainEvery == 0)))
        {
            bool nullOk = keys.All(k => grp.Any(r => r.Key == k)) && grp.All(r => !r.Mismatch && r.Error == null && r.FramesRun == r.Frames);
            string label = grp.Key.ReloadEvery > 0 ? "null+load" : grp.Key.Item3 ? "null-S-D" : grp.Key.StateEvery == 0 ? "null-S" : "null";
            Console.WriteLine("  " + label.PadRight(10) + string.Join("", keys.Select(k => { var r = grp.FirstOrDefault(x => x.Key == k); return (r == null ? "not run" : r.Error != null ? "ERROR" : r.Mismatch ? $"DIFF@{new[] { r.FirstBusFrame, r.FirstEventFrame, r.FirstStateFrame }.Where(x => x >= 0).Min()}" : $"same {r.FramesRun}").PadRight(W); })) + (nullOk ? "PASS" : "FAIL"));
            ok &= nullOk;
        }
        if (nulls.Count == 0) { Console.WriteLine("  no null run"); ok = false; }
        foreach (var def in PlantDefs)
        {
            var mine = results.Where(x => x.Plant.Split(':')[0] == def.Name).ToList();
            if (mine.Count == 0) continue;
            int bus = 0, ev = 0, stateOnly = 0, missed = 0, unused = 0, wrong = 0, na = 0; var cells = new List<string>();
            foreach (string k in keys)
            {
                var r = mine.FirstOrDefault(x => x.Key == k);
                string c;
                if (r == null) c = "not run";
                else if (r.Error != null) { c = "n/a"; na++; }
                else if (!r.Mismatch) { if (r.Fired > 0) { c = $"same ({r.Fired})"; missed++; } else { c = "unused"; unused++; } }
                else
                {
                    if (r.Wrong) wrong++;
                    if (r.FirstBusFrame >= 0) bus++; else if (r.FirstEventFrame >= 0) ev++; else stateOnly++;
                    c = string.Join(" ", new[] { r.FirstBusFrame >= 0 ? (r.CandidateCrash != null ? "crash b" : "b") + r.FirstBusFrame : null, r.FirstEventFrame >= 0 ? "e" + r.FirstEventFrame : null, r.FirstStateFrame >= 0 ? "s" + r.FirstStateFrame : null }.Where(x => x != null)) + (r.Wrong ? "!" : "") + $" ({r.Fired})";
                }
                cells.Add(c.PadRight(W));
            }
            bool pass = wrong == 0 && missed == 0 && bus + ev + stateOnly > 0;
            ok &= pass;
            int used = bus + ev + stateOnly + missed;
            Console.WriteLine("  " + def.Name.PadRight(10) + string.Join("", cells) + $"{(pass ? "PASS" : "FAIL")}: used on {used} of {keys.Count}; on the bus {bus}, by event stamp only {ev}, in the state only {stateOnly}, missed {missed}, wrong {wrong}{(na > 0 ? $", n/a {na}" : "")}{(unused > 0 ? $", unused {unused}" : "")}"
                + (def.Origin == "model" ? $"   [MODEL bar, right record on the bus on >= {Math.Min(5, keys.Count)}: {(bus >= Math.Min(5, keys.Count) ? "met" : $"NOT met ({bus})")}]" : ""));
        }
        Console.WriteLine($"nestwin selftest: {(ok ? "PASS" : "FAIL")} (pass = the null runs find nothing; every plant is found, with no wrong record, on every ROM where it fired)");
        return ok;
    }

    // ---- MMC5 sound, register level (ticket t002) ------------------------------------------------------------------------------------------
    // No ROM in the store plays the MMC5's sound, so a game run proves nothing about it. Here two machines (reference: switches off; candidate:
    // --switches or a plant) get the same random stream of $5000-$5015 writes, $5010 / $5015 reads, PRG reads at $8000-$BFFF (the PCM read
    // mode's trigger), APU steps of random length, audio taps, audio drains and state looks, and every value that comes back is compared. The
    // state look (Bus.TwinExtraState) is rare on purpose: a core with debt must be level when it answers, so looking after every step would
    // hide a debt bug. The audio drain is Bus.GetAudioSamples, the call the app's sound makes: the samples it returns carry the MMC5's level
    // mixed in by the bus, and that mix is a catch-up point of its own (the tap, Bus.GetExpansionAudioSample, is another path).
    private static int Mmc5Fuzz(string? presetsFile, string preset, string switches, string plant, int seed, int ops)
    {
        var p = NesBenchPresets.Select(NesBenchPresets.Load(presetsFile), preset).Single();
        byte[] rom = NesBenchPresets.ReadRom(p, out string path);
        var a = Build(rom, Path.GetFileName(path), "", "none", out _, tap: false);
        var b = Build(rom, Path.GetFileName(path), switches, plant, out string applied, tap: false);
        if (a.Bus.cartridge.mapper is not Mapper5) { Console.Error.WriteLine($"--mmc5fuzz needs an MMC5 ROM; '{p.Key}' is {a.Bus.cartridge.mapper.GetType().Name}"); return 2; }
        if (plant != "none" && applied.Length == 0) { Console.Error.WriteLine($"plant '{plant}' does not apply"); return 2; }
        Console.WriteLine($"nestwin mmc5fuzz: {Path.GetFileName(path)} seed={seed} ops={ops} candidate: {(plant != "none" ? applied : switches.Length > 0 ? "switches " + switches : "the reference again (null)")}");
        var rng = new Random(seed);
        ushort[] regs = { 0x5000, 0x5001, 0x5002, 0x5003, 0x5004, 0x5005, 0x5006, 0x5007, 0x5010, 0x5011, 0x5015 };
        long writes = 0, reads = 0, steps = 0, cycles = 0, taps = 0, looks = 0, drains = 0, drained = 0, mixed = 0;
        for (int n = 0; n < ops; n++)
        {
            int k = rng.Next(100); string what; string va, vb;
            if (k < 30)
            {
                ushort addr = regs[rng.Next(regs.Length)]; byte v = (byte)rng.Next(256);
                if (addr == 0x5015 && rng.Next(4) != 0) v |= 3;   // keep the channels on most of the time
                a.Bus.Write(addr, v); b.Bus.Write(addr, v); writes++;
                continue;
            }
            if (k < 42) { ushort addr = rng.Next(2) == 0 ? (ushort)0x5015 : (ushort)0x5010; what = $"read ${addr:X4}"; va = a.Bus.Read(addr).ToString("X2"); vb = b.Bus.Read(addr).ToString("X2"); reads++; }
            else if (k < 47) { ushort addr = (ushort)(0x8000 + rng.Next(0x4000)); what = $"read ${addr:X4} (PRG)"; va = a.Bus.Read(addr).ToString("X2"); vb = b.Bus.Read(addr).ToString("X2"); reads++; }
            else if (k < 85)
            {
                int c = rng.Next(100) switch { < 55 => 1 + rng.Next(40), < 85 => 100 + rng.Next(1900), < 95 => 7400 + rng.Next(120), _ => 1 };
                a.Bus.StepAPU(c); b.Bus.StepAPU(c); steps++; cycles += c;
                continue;
            }
            else if (k < 92) { what = "audio tap"; va = BitConverter.SingleToInt32Bits(a.Bus.GetExpansionAudioSample()).ToString("X8"); vb = BitConverter.SingleToInt32Bits(b.Bus.GetExpansionAudioSample()).ToString("X8"); taps++; }
            else if (k < 97)
            {
                // the drain: every sample Bus.GetAudioSamples returns (the APU's own samples + the MMC5 level the bus mixes in), bit for bit
                what = "audio drain (Bus.GetAudioSamples)";
                float pure = a.Bus.GetExpansionAudioSample() == 0f ? 0f : 1f;   // the reference's own level, only to count the drains that mixed something in
                float[] sa = a.Bus.GetAudioSamples(), sb = b.Bus.GetAudioSamples(); drains++; drained += sa.Length; if (pure != 0f && sa.Length > 0) mixed++;
                int at = -1; for (int i = 0; i < Math.Min(sa.Length, sb.Length); i++) if (BitConverter.SingleToInt32Bits(sa[i]) != BitConverter.SingleToInt32Bits(sb[i])) { at = i; break; }
                va = at >= 0 ? $"sample {at} of {sa.Length} = {BitConverter.SingleToInt32Bits(sa[at]):X8} ({sa[at].ToString("R", Inv)})" : $"{sa.Length} samples";
                vb = at >= 0 ? $"sample {at} of {sb.Length} = {BitConverter.SingleToInt32Bits(sb[at]):X8} ({sb[at].ToString("R", Inv)})" : $"{sb.Length} samples";
            }
            else { what = "state look"; va = a.Bus.TwinExtraState(); vb = b.Bus.TwinExtraState(); looks++; }
            if (va != vb)
            {
                Console.WriteLine($"nestwin mmc5fuzz: DIFFERENT at op {n} ({what}) after {writes} writes, {steps} steps ({cycles} cycles): reference {va} | candidate {vb}");
                return 1;
            }
        }
        string ea = a.Bus.TwinExtraState(), eb = b.Bus.TwinExtraState();
        if (ea != eb) { Console.WriteLine($"nestwin mmc5fuzz: DIFFERENT at the end (state): reference {ea} | candidate {eb}"); return 1; }
        Console.WriteLine($"nestwin mmc5fuzz: SAME over {ops} ops ({writes} writes, {reads} reads, {steps} steps = {cycles} cycles, {taps} audio taps, {drains} audio drains = {drained} samples ({mixed} drains with the MMC5 sounding), {looks} state looks)");
        return 0;
    }
}
#endif
