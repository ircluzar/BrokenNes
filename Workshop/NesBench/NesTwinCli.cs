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
/// <c>--nestwin</c>: the bus-observable shadow twin of the NES-LAZY climb (C:/BrokenNes-work/cog/NES-LAZY/MODEL.md section 5, prerequisite P1).
/// One process, two whole machines: the reference (every switch off) and the candidate (the switches of <c>--switches</c>, or a planted bug of
/// <c>--plant</c>), same ROM, same power-on, same input, run frame by frame in lock step. No savestate is ever loaded. Each machine folds what
/// it shows on its bus into six rolling hashes (<see cref="NesTwinTap"/>); they are compared after every frame. At the first difference both
/// machines are built again from power-on, run to that frame (checked against the first pass, frame by frame), and the frame is run with every
/// record logged: the first record that differs is named with its stream, CPU cycle, address, both values, PC, line and dot.
/// <para><c>--selftest</c> is the twin's own proof: a null run (candidate = reference) must find nothing, and five planted one-line bugs must each
/// be found and named.</para>
/// Exit codes: 0 no difference (selftest: passed) | 1 a difference (selftest: failed) | 2 usage / ROM | 5 unexpected.
/// </summary>
internal static class NesTwinCli
{
    private const string Usage =
        "Usage: --nestwin --preset KEY[,KEY]|bench|holdout|all | --rom FILE [--input SCRIPT]\n" +
        "       [--frames 3600] [--switches LOOP,PRGPAGES,...] [--plant status|sprite0|length|mmc3|dmc] [--json FILE] [--presets FILE]\n" +
        "       --selftest [--preset bench] [--frames 3600]   null run + the five planted divergences on every ROM, with the pass rule\n" +
        "       --selftest-from A.json,B.json                 the pass rule over the --json results of earlier --selftest runs (ROMs split over processes)\n" +
        "  --plant NAME[:SIZE]: a deliberate one-line bug in the candidate (test only). status = $2002 reads see the PPU SIZE dots later (default 3);\n" +
        "           sprite0 = sprite 0's leftmost SIZE columns do not hit (4); length = APU length counters load SIZE too high (1);\n" +
        "           mmc3 = the IRQ counter reloads SIZE too high (1); dmc = DMC halts last SIZE cycles longer (1).";

    public static readonly string[] Plants = { "status", "sprite0", "length", "mmc3", "dmc" };
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private sealed class Side
    {
        public NES Nes = null!; public Bus Bus = null!; public NesTwinTap Tap = new();
        public string? LastState;
    }

    /// <summary>What one twin run found.</summary>
    internal sealed class Result
    {
        public string Key = "", Plant = "none", Switches = "", PlantApplied = "";
        public int Frames, FramesRun;
        public int FirstStateFrame = -1, FirstBusFrame = -1;   // first frame whose S differs / whose R, W, I, A or V differs (-1 = never)
        public string StreamsAtFirst = "";
        public long[] Counts = new long[NesTwinTap.Streams];
        public bool Reproduced = true; public string? Error;
        public string? StateDiff, FirstRecord, FirstRecordStream; public List<string> Detail = new();
        public int FirstAddress = -1; public byte FirstKindRef, FirstKindCand; public long Exercise; public string ExerciseWhat = "";
        public bool Mismatch => FirstStateFrame >= 0 || FirstBusFrame >= 0;
        public bool? RightRecord;
    }

    public static int Run(string[] args)
    {
        RomTestCli.EnsureConsole();
        string? preset = null, rom = null, input = null, jsonOut = null, presetsFile = null, switches = null, plant = null;
        int frames = 3600; bool selftest = false;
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
                    case "--json": jsonOut = args[++i]; break;
                    case "--presets": presetsFile = args[++i]; break;
                    case "--selftest": selftest = true; break;
                    case "--selftest-from": return SelfTestFrom(args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries));
                    default: Console.Error.WriteLine($"Unknown argument: {args[i]}\n{Usage}"); return 2;
                }
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or FormatException) { Console.Error.WriteLine($"Bad arguments: {ex.Message}\n{Usage}"); return 2; }
        if (plant != null && plant != "none" && Array.IndexOf(Plants, plant.Split(':')[0]) < 0) { Console.Error.WriteLine($"no plant '{plant}'\n{Usage}"); return 2; }
        if (switches != null) foreach (string s in switches.Split(',', StringSplitOptions.RemoveEmptyEntries)) if (Array.IndexOf(NesLazySwitches.Names, s) < 0) { Console.Error.WriteLine($"no switch '{s}' (have: {string.Join(", ", NesLazySwitches.Names)})"); return 2; }

        try
        {
            var jobs = new List<(string key, byte[] rom, string name, string input)>();
            if (rom != null) { string path = RomStore.Map(rom); jobs.Add((Path.GetFileNameWithoutExtension(path), File.ReadAllBytes(path), Path.GetFileName(path), input ?? "")); }
            else
                foreach (var p in NesBenchPresets.Select(NesBenchPresets.Load(presetsFile), preset ?? (selftest ? "bench" : throw new FormatException("--preset or --rom is needed"))))
                    jobs.Add((p.Key, NesBenchPresets.ReadRom(p, out string path), Path.GetFileName(path), input ?? p.Input));

            var results = new List<Result>(); bool bad = false;
            foreach (var (key, bytes, name, script) in jobs)
            {
                string full = NesBenchPresets.ExpandInput(script, frames + 600);
                if (!selftest)
                {
                    var r = Twin(key, bytes, name, full, frames, switches ?? "", plant ?? "none");
                    Print(r); results.Add(r); bad |= r.Mismatch || r.Error != null;
                }
                else
                {
                    var r0 = Twin(key, bytes, name, full, frames, "", "none"); Print(r0); results.Add(r0);
                    foreach (string pl in Plants) { var r = Twin(key, bytes, name, full, frames, "", pl); Print(r); results.Add(r); }
                }
            }
            if (selftest) bad = !SelfTestVerdict(results, jobs.Select(j => j.key).ToList());
            if (jsonOut != null) File.WriteAllText(jsonOut, JsonSerializer.Serialize(results.Select(r => new
            {
                preset = r.Key, plant = r.Plant, switches = r.Switches, plant_applied = r.PlantApplied, frames = r.Frames, frames_run = r.FramesRun,
                mismatch = r.Mismatch, first_state_frame = r.FirstStateFrame, first_bus_frame = r.FirstBusFrame, streams_at_first = r.StreamsAtFirst,
                first_record = r.FirstRecord, first_record_stream = r.FirstRecordStream, state_diff = r.StateDiff, right_record = r.RightRecord, reproduced = r.Reproduced,
                exercised = r.Exercise, exercised_what = r.ExerciseWhat, detail = r.Detail, error = r.Error,
                records = NesTwinTap.StreamNames.Select((n, i) => new { stream = n, count = r.Counts[i] }),
            }), new JsonSerializerOptions { WriteIndented = true }));
            Console.Out.Flush();
            return bad ? 1 : 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException or FormatException or InvalidOperationException) { Console.Error.WriteLine(ex.Message); return 2; }
        catch (Exception ex) { Console.Error.WriteLine(ex.ToString()); return 5; }
    }

    /// <summary>The size of a planted bug when <c>--plant NAME</c> names none (<c>--plant NAME:SIZE</c> does).</summary>
    internal static int DefaultSize(string plant) => plant switch { "status" => PlantStatusDefault, "sprite0" => PlantSprite0Default, _ => 1 };
    // 3 dots = $2002 is read one CPU cycle late; 4 columns = the hit comes 4 dots late. The 1-dot versions are real bugs too, but on most games
    // nothing on the bus ever shows them (a poll loop samples every 21 dots), so they prove less about the twin: run them with NAME:1.
    internal const int PlantStatusDefault = 3, PlantSprite0Default = 4;

    // ---- one machine ---------------------------------------------------------------------------------------------------------------------
    private static Side Build(byte[] rom, string name, string switches, string plant, out string applied)
    {
        var s = new Side();
        NesLazySwitches.NextSpec = switches;   // "" = every switch off: the reference never reads the environment
        try { s.Nes = NesBenchPresets.NewMachine(rom, name); } finally { NesLazySwitches.NextSpec = null; }
        s.Bus = s.Nes.DebugBus!;
        applied = "";
        string[] pl = plant.Split(':');
        int size = pl.Length > 1 ? int.Parse(pl[1]) : DefaultSize(pl[0]);
        switch (pl[0])
        {
            case "status": s.Bus.TwinPlantStatusDots = size; applied = $"Bus: $2002 reads see the PPU {size} dot(s) later"; break;
            case "dmc": s.Bus.TwinPlantDmcStall = size; applied = $"Bus: DMC halts last {size} cycle(s) longer"; break;
            case "sprite0": if (s.Bus.ppu is PPU_FIX p) { p.TwinPlantSprite0 = size; applied = $"PPU_FIX: sprite 0's leftmost {size} column(s) do not hit (the hit comes {size} dot(s) late)"; } break;
            case "length": if (s.Bus.ActiveAPU is APU_FIX a) { a.TwinPlantLength = size; applied = $"APU_FIX: length counters load {size} too high"; } break;
            case "mmc3": if (s.Bus.cartridge.mapper is Mapper4 m) { m.TwinPlantReload = size; applied = $"Mapper4: the IRQ counter reloads {size} too high"; } break;
        }
        s.Bus.Twin = s.Tap;
        return s;
    }

    private static void Frame(Side s, bool[] pad)
    {
        s.Nes.SetInputs(pad, null);
        s.Nes.RunFrame();
        for (float[] a = s.Bus.GetAudioSamples(); a.Length > 0; a = s.Bus.GetAudioSamples()) { }   // the drain: the MMC5 mix is hooked there
        s.LastState = s.Nes.SaveState();
        s.Tap.OnState(s.Bus, s.LastState);
    }

    private static ulong Digest(Side a, Side b)
    {
        ulong h = 0;
        for (int i = 0; i < NesTwinTap.Streams; i++) { h = NesTwinHash.Mix(h, a.Tap.Hash[i]); h = NesTwinHash.Mix(h, (ulong)a.Tap.Count[i]); h = NesTwinHash.Mix(h, b.Tap.Hash[i]); h = NesTwinHash.Mix(h, (ulong)b.Tap.Count[i]); }
        return h;
    }

    // ---- the twin run ---------------------------------------------------------------------------------------------------------------------
    internal static Result Twin(string key, byte[] rom, string name, string script, int frames, string switches, string plant)
    {
        var res = new Result { Key = key, Plant = plant, Switches = switches, Frames = frames };
        var digests = new List<ulong>(frames);
        // pass 1: hashes only
        {
            var a = Build(rom, name, "", "none", out _);
            var b = Build(rom, name, switches, plant, out res.PlantApplied);
            if (plant != "none" && res.PlantApplied.Length == 0) { res.Error = $"plant '{plant}' does not apply to this machine ({b.Bus.cartridge.mapper.GetType().Name})"; res.FramesRun = 0; return res; }
            var census = new NesCensus(); a.Tap.Census = census;   // the reference also counts: is the planted hardware used at all?
            var padA = new NesBenchPresets.Pad(script); var padB = new NesBenchPresets.Pad(script);
            for (int f = 0; f < frames; f++)
            {
                Frame(a, padA.For(f)); Frame(b, padB.For(f));
                res.FramesRun = f + 1;
                if (a.Nes.IsCrashed() || b.Nes.IsCrashed()) { res.Error = $"crashed at frame {f} (reference {a.Nes.IsCrashed()}, candidate {b.Nes.IsCrashed()})"; break; }
                digests.Add(Digest(a, b));
                bool busDiff = false; var names = new List<string>();
                for (int i = 0; i < NesTwinTap.Streams; i++)
                    if (a.Tap.Hash[i] != b.Tap.Hash[i] || a.Tap.Count[i] != b.Tap.Count[i]) { names.Add(NesTwinTap.StreamNames[i]); if (i != NesTwinTap.S) busDiff = true; }
                if (names.Count > 0 && res.FirstStateFrame < 0 && !busDiff) { res.FirstStateFrame = f; res.StreamsAtFirst = "S"; }
                if (busDiff) { res.FirstBusFrame = f; if (res.FirstStateFrame < 0) { if (names.Contains("S")) res.FirstStateFrame = f; res.StreamsAtFirst = string.Join(",", names); } else res.Detail.Add($"streams at frame {f}: {string.Join(",", names)}"); break; }
            }
            Array.Copy(a.Tap.Count, res.Counts, NesTwinTap.Streams);
            (res.Exercise, res.ExerciseWhat) = plant.Split(':')[0] switch
            {
                "status" => (Enumerable.Range(0, 8).Sum(k => census.PpuReads[2 * 8 + k]), "$2002 reads"),
                "sprite0" => (census.StatusReadsWithSprite0, "$2002 reads that saw the sprite-0 flag"),
                "length" => (census.ApuWrites, "APU register writes"),
                "mmc3" => (census.Mmc3Clocks, "MMC3 clocks"),
                "dmc" => (census.DmcFetches, "DMC fetches"),
                _ => (0L, ""),
            };
        }
        if (!res.Mismatch || res.Error != null) return res;

        // pass 2: from power-on again, to the frames that differed, with the logs
        {
            var a = Build(rom, name, "", "none", out _);
            var b = Build(rom, name, switches, plant, out _);
            var padA = new NesBenchPresets.Pad(script); var padB = new NesBenchPresets.Pad(script);
            int last = Math.Max(res.FirstStateFrame, res.FirstBusFrame);
            for (int f = 0; f <= last; f++)
            {
                bool logged = f == res.FirstBusFrame;
                if (logged) { a.Tap.Log = new List<NesTwinTap.Record>(40000); b.Tap.Log = new List<NesTwinTap.Record>(40000); }
                Frame(a, padA.For(f)); Frame(b, padB.For(f));
                if (Digest(a, b) != digests[f]) { res.Reproduced = false; res.Detail.Add($"the replay differs from the first pass at frame {f}: the machine is not deterministic, the report below is not to be trusted"); }
                if (f == res.FirstStateFrame) res.StateDiff = StateDiff(a.LastState!, b.LastState!);
                if (logged) { CompareLogs(res, a.Tap.Log!, b.Tap.Log!); a.Tap.Log = null; b.Tap.Log = null; }
            }
        }
        res.RightRecord = plant == "none" ? null : RightRecord(res);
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
                    _ => $"I cycle={r.Cycle} DMC fetch inside an OAM DMA{where}",
                };
            case NesTwinTap.A: return r.Kind == 0 ? $"A sample #{r.Cycle} bits ${(uint)r.Value:X8} ({BitConverter.Int32BitsToSingle((int)r.Value).ToString("R", Inv)}){where}" : $"A MMC5 mix after sample #{r.Cycle}: ${(uint)r.Value:X8} on {r.Address} samples";
            case NesTwinTap.V: return $"V frame presented on cycle={r.Cycle}, picture hash {(ulong)r.Value:X16}{where}";
            default: return $"S state #{r.Cycle} hash {(ulong)r.Value:X16}";
        }
    }

    private static void CompareLogs(Result res, List<NesTwinTap.Record> a, List<NesTwinTap.Record> b)
    {
        // R, W and I are one ordered story (the bus); A, V and S are each their own
        (List<NesTwinTap.Record> x, List<NesTwinTap.Record> y) Sel(Func<NesTwinTap.Record, bool> f) => (a.Where(f).ToList(), b.Where(f).ToList());
        void First(string label, List<NesTwinTap.Record> x, List<NesTwinTap.Record> y, bool main)
        {
            int n = Math.Min(x.Count, y.Count), i = 0;
            while (i < n && x[i].SameAs(y[i])) i++;
            if (i == n && x.Count == y.Count) return;
            string text = i < n ? $"record {i + 1}: reference {Rec(x[i])} | candidate {Rec(y[i])}"
                : x.Count > y.Count ? $"record {i + 1}: reference {Rec(x[i])} | candidate has no more records ({y.Count})"
                : $"record {i + 1}: reference has no more records ({x.Count}) | candidate {Rec(y[i])}";
            if (main && res.FirstRecord == null)
            {
                res.FirstRecord = text; res.FirstRecordStream = label;
                var rr = i < x.Count ? x[i] : default; var rc = i < y.Count ? y[i] : default;
                var named = i < x.Count ? rr : rc;
                res.FirstAddress = named.Address; res.FirstKindRef = i < x.Count ? (byte)(rr.Stream * 16 + rr.Kind) : (byte)255; res.FirstKindCand = i < y.Count ? (byte)(rc.Stream * 16 + rc.Kind) : (byte)255;
                // when the two sides are not even the same kind of record, the bus stream names are both of interest
                if (i < n && x[i].Stream != y[i].Stream) res.FirstRecordStream = NesTwinTap.StreamNames[x[i].Stream] + "/" + NesTwinTap.StreamNames[y[i].Stream];
                else if (i < n) res.FirstRecordStream = NesTwinTap.StreamNames[x[i].Stream];
            }
            else res.Detail.Add($"{label}: {text}");
        }
        var (bx, by) = Sel(r => r.Stream <= NesTwinTap.I); First("bus", bx, by, true);
        var (ax, ay) = Sel(r => r.Stream == NesTwinTap.A); First("A", ax, ay, res.FirstRecord == null);
        var (vx, vy) = Sel(r => r.Stream == NesTwinTap.V); First("V", vx, vy, res.FirstRecord == null);
    }

    // The planted bug's own signature: is the record (or the state field) the twin named the one the bug touches?
    private static bool RightRecord(Result r)
    {
        string st = r.StateDiff ?? "", rec = r.FirstRecord ?? "";
        int refKind = r.FirstKindRef, candKind = r.FirstKindCand;
        bool Is(int streamKind) => refKind == streamKind || candKind == streamKind;
        if (r.FirstBusFrame < 0)   // seen in the state only: the field named must be the one the bug moves
            return r.Plant.Split(':')[0] switch
            {
                "status" => st.Contains("preciseCarryDots") || st.Contains("ppu.scanlineCycle") || st.Contains("ppu.fixPipeline") || st.Contains("ppu.PPUSTATUS"),
                "sprite0" => st.Contains("ppu.PPUSTATUS"),
                "length" => st.Contains("apu.p1Len") || st.Contains("apu.p2Len") || st.Contains("apu.tLen") || st.Contains("apu.nLen"),
                "mmc3" => st.Contains("mapper.irqCounter"),
                _ => false,
            };
        switch (r.Plant.Split(':')[0])
        {
            // a $2002 read that returns another value; for status also the frame being presented on another cycle (the read moved the PPU)
            case "status": return (r.FirstRecordStream == "R" && (r.FirstAddress & 0xE007) == 0x2002) || r.FirstRecordStream == "V";
            case "sprite0": return r.FirstRecordStream == "R" && (r.FirstAddress & 0xE007) == 0x2002;
            case "length": return st.Contains("apu.p1Len") || st.Contains("apu.p2Len") || st.Contains("apu.tLen") || st.Contains("apu.nLen") || (r.FirstRecordStream == "R" && r.FirstAddress == 0x4015) || r.FirstRecordStream == "A";
            case "mmc3": return st.Contains("mapper.irqCounter") || Is(NesTwinTap.I * 16 + NesTwinTap.KindIrq);
            case "dmc": return Is(NesTwinTap.I * 16 + NesTwinTap.KindDmcHalt) || Is(NesTwinTap.I * 16 + NesTwinTap.KindDmcInOamDma) || rec.Contains("DMC halt");
        }
        return false;
    }

    // ---- which part of the state differs ---------------------------------------------------------------------------------------------------
    private static string StateDiff(string a, string b)
    {
        var found = new List<string>();
        try
        {
            using var da = JsonDocument.Parse(a); using var db = JsonDocument.Parse(b);
            DiffElement("", da.RootElement, db.RootElement, found);
        }
        catch (Exception ex) { return "state differs (not parsed: " + ex.Message + ")"; }
        return found.Count == 0 ? "state text differs, no field found" : string.Join("; ", found.Take(8)) + (found.Count > 8 ? $"; ... {found.Count - 8} more" : "");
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
    private static void Print(Result r)
    {
        string what = r.Plant != "none" ? $"plant={r.Plant}" : r.Switches.Length > 0 ? $"switches={r.Switches}" : "null (candidate = reference)";
        if (r.Error != null) { Console.WriteLine($"nestwin: {r.Key} {what}: NOT RUN / ERROR: {r.Error}"); return; }
        string counts = string.Join(" ", NesTwinTap.StreamNames.Select((n, i) => $"{n}={r.Counts[i]}"));
        if (!r.Mismatch) { Console.WriteLine($"nestwin: {r.Key} {what}: SAME over {r.FramesRun} frames ({counts}){(r.Plant != "none" ? $"   [{r.ExerciseWhat} in the run: {r.Exercise}]" : "")}"); return; }
        var sb = new StringBuilder();
        sb.Append($"nestwin: {r.Key} {what}: DIFFERENT");
        if (r.FirstStateFrame >= 0) sb.Append($", state from frame {r.FirstStateFrame}");
        if (r.FirstBusFrame >= 0) sb.Append($", bus-observable from frame {r.FirstBusFrame}"); else sb.Append($", nothing bus-observable in {r.FramesRun} frames");
        sb.Append($" (first: {r.StreamsAtFirst})");
        if (r.RightRecord != null) sb.Append(r.RightRecord == true ? "  RIGHT RECORD" : "  WRONG RECORD");
        if (!r.Reproduced) sb.Append("  NOT REPRODUCED");
        sb.AppendLine();
        if (r.PlantApplied.Length > 0) sb.AppendLine($"    planted: {r.PlantApplied}   [{r.ExerciseWhat} in the run: {r.Exercise}]");
        if (r.StateDiff != null) sb.AppendLine($"    state at frame {r.FirstStateFrame}: {r.StateDiff}");
        if (r.FirstRecord != null) sb.AppendLine($"    first differing record (frame {r.FirstBusFrame}, stream {r.FirstRecordStream}) {r.FirstRecord}");
        foreach (string d in r.Detail) sb.AppendLine("    " + d);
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
                var r = new Result
                {
                    Key = e.GetProperty("preset").GetString()!, Plant = e.GetProperty("plant").GetString()!, Frames = e.GetProperty("frames").GetInt32(), FramesRun = e.GetProperty("frames_run").GetInt32(),
                    FirstStateFrame = e.GetProperty("first_state_frame").GetInt32(), FirstBusFrame = e.GetProperty("first_bus_frame").GetInt32(), Reproduced = e.GetProperty("reproduced").GetBoolean(),
                    Exercise = e.GetProperty("exercised").GetInt64(), Error = e.GetProperty("error").ValueKind == JsonValueKind.String ? e.GetProperty("error").GetString() : null,
                    RightRecord = e.GetProperty("right_record").ValueKind is JsonValueKind.True or JsonValueKind.False ? e.GetProperty("right_record").GetBoolean() : null,
                };
                results.Add(r); if (!keys.Contains(r.Key)) keys.Add(r.Key);
            }
        }
        return SelfTestVerdict(results, keys) ? 0 : 1;
    }

    // The twin's own proof (MODEL.md section 5 "Proof that the twin can see"): the null run finds nothing on every ROM; each planted bug is
    // found and named right on at least 5 ROMs, or on every ROM whose run uses that hardware when fewer than 5 do.
    private static bool SelfTestVerdict(List<Result> results, List<string> keys)
    {
        bool ok = true;
        Console.WriteLine();
        Console.WriteLine($"nestwin selftest: {keys.Count} ROMs. Cell: frame of the first difference (s = state only, never bus-observable), '+' = right record, '!' = wrong record, same = nothing found, n/a = the plant does not apply; (n) = uses of that hardware in the reference run");
        Console.WriteLine("  " + "plant".PadRight(9) + string.Join("", keys.Select(k => k.PadRight(20))) + "result");
        var nulls = results.Where(r => r.Plant == "none").ToList();
        bool nullOk = nulls.All(r => !r.Mismatch && r.Error == null && r.FramesRun == r.Frames);
        Console.WriteLine("  " + "null".PadRight(9) + string.Join("", keys.Select(k => { var r = nulls.First(x => x.Key == k); return (r.Error != null ? "ERROR" : r.Mismatch ? $"DIFF@{Math.Max(r.FirstStateFrame, r.FirstBusFrame)}" : "same").PadRight(20); })) + (nullOk ? "PASS" : "FAIL"));
        ok &= nullOk;
        foreach (string pl in Plants)
        {
            int found = 0, onBus = 0, exercised = 0, wrong = 0; var cells = new List<string>();
            foreach (string k in keys)
            {
                var r = results.First(x => x.Key == k && x.Plant.Split(':')[0] == pl);
                string c;
                if (r.Error != null) c = "n/a";
                else
                {
                    if (r.Exercise > 0) exercised++;
                    if (!r.Mismatch) c = $"same ({r.Exercise})";
                    else
                    {
                        bool right = r.RightRecord == true && r.Reproduced;
                        if (right) { found++; if (r.FirstBusFrame >= 0) onBus++; } else wrong++;
                        c = (r.FirstBusFrame >= 0 ? r.FirstBusFrame.ToString() : "s" + r.FirstStateFrame) + (right ? "+" : "!") + $" ({r.Exercise})";
                    }
                }
                cells.Add(c.PadRight(20));
            }
            int need = Math.Min(5, exercised);
            bool pass = wrong == 0 && found >= need && onBus > 0;
            ok &= pass;
            Console.WriteLine("  " + pl.PadRight(9) + string.Join("", cells) + $"{(pass ? "PASS" : "FAIL")}: named right on {found} ({onBus} on the bus, {found - onBus} in the state only), wrong {wrong}, hardware used on {exercised} of {keys.Count}, needed {need}");
        }
        Console.WriteLine($"nestwin selftest: {(ok ? "PASS" : "FAIL")}");
        return ok;
    }
}
#endif
