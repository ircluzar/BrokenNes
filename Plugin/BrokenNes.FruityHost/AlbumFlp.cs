// P3 (2026-11-29, the SNES album's FL projects: SNES_Album_dev docs/drn_flp_recipe.md): the tooling that turns an album track into a BrokenNes2 FL project, through the REAL plugin DLL.
//
//   zoned-preset <spec.json> <out.bn2preset>              a SNES preset with key zones (NOTE version 6, Presets/PresetZones.cs) from the album's samples, envelopes and levels
//   bn2-states   <plugin.dll> <spec.json> <out dir>       one host session: every instance of a song made, placed, given its preset (hook 340) and parameters, and saved (event 213 of the .flp)
//   fl-play      <plugin.dll> <song.json> <out.wav> [--solo r,r] [--rate 32000] [--dsplog dir]
//                                                         the saved states loaded into a rack and the song played the way FL does (Capture.FlHost.cs: FL's dispatcher calls, one FL tick at a time,
//                                                         the pitch above the channel's root, velocity / 128), with its tempo map; the instances' outputs summed (no FL channel volume or pan: the plugin's
//                                                         own output); --dsplog writes each instance's S-DSP writes (the replay probe, hooks 654 / 655) as rack<NN>.dsp (i64 sample, i32 code)
//
// The spec files are written by SNES_Album_dev/tools/flp/make_bn2_flp.py.
using System.Runtime.InteropServices;
using System.Text.Json;
using BrokenNes.Fruity;
using BrokenNes2;
using BrokenNes2.Instruments;
using BrokenNes2.Presets;

namespace BrokenNes.FruityHost;

internal static unsafe class AlbumFlp
{
    public static int ZonedPreset(string specPath, string outPath)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(specPath));
        var j = doc.RootElement;
        var zs = new SnesZones
        {
            Mono = j.GetProperty("mono").GetBoolean(),
            Curve = j.GetProperty("curve").GetInt32(),
            VolL = j.GetProperty("volL").GetInt32(),
            VolR = j.GetProperty("volR").GetInt32(),
            TickMilliHz = j.GetProperty("tickMilliHz").GetInt32(),
        };
        int primary = j.GetProperty("primary").GetInt32();
        var zones = new List<SnesZone>();
        byte[] mainBrr = [];
        int k = 0;
        foreach (var z in j.GetProperty("zones").EnumerateArray())
        {
            var env = z.GetProperty("env").EnumerateArray().Select(n => (Y: n[0].GetInt32(), X: n[1].GetInt32())).ToArray();
            var brr = Convert.FromHexString(z.GetProperty("brr").GetString()!);
            var rel = z.TryGetProperty("release", out var rl) ? rl.EnumerateArray().Select(n => (Y: n[0].GetInt32(), X: n[1].GetInt32())).ToArray() : [];
            var zone = new SnesZone
            {
                KeyLo = z.GetProperty("keyLo").GetInt32(), KeyHi = z.GetProperty("keyHi").GetInt32(), Srcn = z.GetProperty("srcn").GetInt32(),
                RootPitch = z.GetProperty("rootPitch").GetInt32(), Vol = z.GetProperty("vol").GetInt32(),
                EnvY = env.Select(n => (byte)n.Y).ToArray(), EnvX = env.Select(n => n.X).ToArray(), Sus = z.GetProperty("sus").GetInt32(),
                RelY = rel.Select(n => (byte)n.Y).ToArray(), RelX = rel.Select(n => n.X).ToArray(),
                Origin = z.GetProperty("origin").GetInt32(), Loop = z.GetProperty("loop").GetInt32(),
                Brr = k == primary ? [] : brr,
            };
            if (k == primary) mainBrr = brr;
            zones.Add(zone);
            k++;
        }
        zs.Zones = zones.ToArray();
        var pz = zs.Zones[primary];
        foreach (var z in zs.Zones) if (z.Srcn == pz.Srcn) z.Brr = [];           // (another key range of the instrument's own sample: the instrument carries its bytes)
        int dir = j.GetProperty("dir").GetInt32();

        // the instrument: the primary zone's sample, tuned so that key 60 plays its pitch register; its envelope a direct GAIN at the zone's sustain level (what a plugin made before version 6 plays)
        var inst = SnesInstruments.Template(pz.Srcn, mainBrr.Length);
        string name = j.GetProperty("name").GetString()!;
        inst.Name = name.Length > PresetFile.MaxName ? name[..PresetFile.MaxName] : name;
        inst.Origin = pz.Origin;
        inst.Blobs[0].Data = mainBrr;
        void Set(string id, int value) { var f = inst.Field(id)!; f.Value = f.Clamp(value); }
        int g = pz.GainAt(pz.Sus >= 0 ? pz.EnvX[pz.Sus] : 1);
        Set("env.adsr", 0); Set("env.ar", 0); Set("env.dr", 0); Set("env.sl", 0); Set("env.sr", 0);
        Set("gain.mode", 0); Set("gain.curve", g >> 5); Set("gain.rate", g & 31);
        Set("vol.l", 127); Set("vol.r", 127);
        Set("tune.cents", (int)Math.Round(1200 * Math.Log2(pz.RootPitch / 4096.0)));
        // "echo" (2026-11-30, the album's MT-32 reverb): the ROM's S-DSP echo as the ROM sets it (EDL, ESA, EFB, FIR, the EVOL registers the driver wrote), every zone voice
        // sending to it; without it the preset is dry, as before
        bool echo = j.TryGetProperty("echo", out var ej) && ej.ValueKind == JsonValueKind.Object;
        Set("mix.echo", echo ? 1 : 0); Set("mix.noise", 0); Set("mix.pmod", 0);
        Set("loop.addr", pz.Loop);
        var regs = new byte[SpcSnapshot.DspSize];
        regs[0x5D] = (byte)dir; regs[0x0C] = 127; regs[0x1C] = 127; regs[0x6C] = 0x20;          // DIR, master volume, FLG: echo writes off (the album's ROM: echo off, master volume 127)
        if (echo)
        {
            int edl = ej.GetProperty("edl").GetInt32(), esa = ej.GetProperty("esa").GetInt32();
            var fir = ej.GetProperty("fir").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            var evol = ej.GetProperty("evol").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            if (edl is < 1 or > 15 || esa is < 0 or > 255 || esa * 256 + edl * 2048 > 0x10000 || fir.Length != 8 || evol.Length != 2) { Console.Error.WriteLine("echo: edl 1-15, esa a page, fir 8 taps, evol [l, r]"); return 1; }
            foreach (var z in zs.Zones)
                if (z.Origin < esa * 256 + edl * 2048 && esa * 256 < z.Origin + Math.Max(z.Brr.Length, z == pz ? mainBrr.Length : 0)) { Console.Error.WriteLine($"echo: the buffer ${esa * 256:X4}+{edl * 2048} overlaps zone {z.KeyLo}-{z.KeyHi}'s sample"); return 1; }
            regs[0x7D] = (byte)edl; regs[0x6D] = (byte)esa; regs[0x0D] = (byte)(sbyte)ej.GetProperty("efb").GetInt32();
            for (int t = 0; t < 8; t++) regs[0x0F + 16 * t] = (byte)(sbyte)fir[t];
            regs[0x2C] = (byte)(sbyte)evol[0]; regs[0x3C] = (byte)(sbyte)evol[1];
            regs[0x4D] = 0xFF;                                                                    // every voice of the instance sends (the plugin keys its zone voices on any DSP voice)
            regs[0x6C] = 0x00;                                                                    // FLG: echo writes on
        }
        var packed = InstrumentCodec.Pack(inst);
        var history = new InstrumentHistory(inst).Serialize();
        var tags = j.TryGetProperty("tags", out var tg) ? tg.EnumerateArray().Select(t => t.GetString()!).ToArray() : ["snes", "sample"];
        string notes = j.TryGetProperty("notes", out var nt) ? nt.GetString()! : "";
        string game = j.TryGetProperty("game", out var gm) ? gm.GetString()! : "";
        var d = PresetMaker.Make(inst.Name, j.TryGetProperty("instrumentName", out var inm) ? inm.GetString()! : inst.Name, game, "", notes.Length > PresetFile.MaxNotes ? notes[..PresetFile.MaxNotes] : notes,
            j.TryGetProperty("created", out var cr) ? cr.GetInt64() : 0, packed, packed, history, regs, out string? problem, tags);
        if (d == null) { Console.Error.WriteLine("preset refused: " + problem); return 1; }
        PresetNote.AttachZones(d, zs);
        var bytes = PresetFile.TryWrite(d, out problem);
        if (bytes == null) { Console.Error.WriteLine("preset not written: " + problem); return 1; }
        // read back as the plugin will: the file, the note block, the playable snapshot with every zone placed
        var back = PresetFile.Read(bytes);
        if (back.Data == null) { Console.Error.WriteLine("written preset does not read back: " + back.Problem); return 1; }
        var play = PresetPlayable.Build(back.Data, out string? why);
        if (play?.Zones == null) { Console.Error.WriteLine("written preset does not play: " + (why ?? "no zones")); return 1; }
        File.WriteAllBytes(outPath, bytes);
        Console.WriteLine($"wrote {outPath} ({bytes.Length} bytes, {zs.Zones.Length} zones: {PresetPlayable.Describe(back.Data)})");
        return 0;
    }

    private static int ChipIndex(PluginInstance p, string chip)
    {
        for (int i = 0; ; i++)
        {
            var n = p.GetName(Fpn.ParamValue, 0, i);
            if (n is "?" or "") throw new ArgumentException($"no chip {chip}");
            if (n == chip) return i;
        }
    }

    private static string HookText(PluginInstance p, int hook)
    {
        var c = new char[1000];
        fixed (char* cp = c) { long n = p.Test(hook, 1000, (nint)cp); return n < 0 ? "" : new string(c, 0, (int)Math.Min(n, 1000)); }
    }

    private static readonly Dictionary<string, int> ParamIds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Core"] = 0, ["Volume"] = 1, ["Pan"] = 2, ["Coarse"] = 3, ["Fine"] = 4, ["Duty"] = 5, ["Channel"] = 6, ["NoiseMode"] = 7, ["Mode"] = 8, ["Emulator"] = 9, ["Console"] = 10, ["Instrument"] = 11, ["Voice"] = 12, ["Recipe"] = 13,
    };

    public static int States(string dll, string specPath, string outDir)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(specPath));
        var j = doc.RootElement;
        var lib = new PluginLibrary(dll);
        Directory.CreateDirectory(outDir);
        var made = new List<(string Name, PluginInstance P, JsonElement Spec)>();
        string chip = j.GetProperty("chip").GetString()!;
        int fail = 0;
        foreach (var e in j.GetProperty("instances").EnumerateArray())
        {
            var p = lib.Create();
            made.Add((e.GetProperty("name").GetString()!, p, e));
        }
        int chipIndex = ChipIndex(made[0].P, chip);
        var report = new List<object>();
        foreach (var (name, p, e) in made)
        {
            p.SetParam(9, e.TryGetProperty("emulator", out var em) ? em.GetInt32() : 1);
            p.SetParam(8, 0);                                   // Direct mode
            p.SetParam(0, chipIndex);
            string result = "";
            if (e.TryGetProperty("preset", out var pr) && pr.ValueKind == JsonValueKind.String)
            {
                var file = File.ReadAllBytes(pr.GetString()!);
                long r;
                fixed (byte* b = file) r = p.Test(340, file.Length, (nint)b);
                result = HookText(p, 341);
                if (r != 0) { Console.Error.WriteLine($"{name}: preset refused: {result}"); fail++; }
            }
            if (e.TryGetProperty("params", out var ps))
                foreach (var kv in ps.EnumerateObject()) p.SetParam(ParamIds[kv.Name], kv.Value.GetInt32());
            report.Add(new { name, result });
        }
        foreach (var (name, p, e) in made)
        {
            var st = p.SaveState();
            File.WriteAllBytes(Path.Combine(outDir, name + ".state"), st);
            string chipName = p.GetName(Fpn.ParamValue, 0, p.GetParam(0));
            string summary = HookText(p, 353);
            long playable = p.Test(342);
            Console.WriteLine($"{name}: {st.Length} bytes, chip {chipName}, mode {p.GetParam(8)}, emulator {p.GetParam(9)}, preset {(playable == 1 ? summary : playable == 0 ? "none" : "CANNOT PLAY")}");
        }
        foreach (var (_, p, _) in made) p.Dispose();
        return fail == 0 ? 0 : 1;
    }

    /// <summary>state-check &lt;dll&gt; &lt;order: i,j,k...&gt; &lt;state&gt;...: the states loaded into fresh instances of one host session in that order (FL never promises one), each saved again;
    /// one JSON line per state: chip, mode, emulator, console, preset summary, whether it plays, whether the re-saved bytes equal the loaded ones.</summary>
    public static int StateCheck(string dll, string order, string[] files)
    {
        var lib = new PluginLibrary(dll);
        var idx = order.Split(',').Select(int.Parse).ToArray();
        var made = new List<(int I, PluginInstance P, byte[] S)>();
        using var run = new FlRun { Rate = 32000 };
        var song = new FlSong();
        foreach (int i in idx)
        {
            var p = lib.Create();
            run.Create(p, song);
            var st = File.ReadAllBytes(files[i]);
            p.LoadState(st);
            made.Add((i, p, st));
        }
        foreach (var (i, p, st) in made.OrderBy(m => m.I))
        {
            p.Idle();
            var again = p.SaveState();
            var o = new
            {
                state = Path.GetFileName(files[i]),
                chip = p.GetName(Fpn.ParamValue, 0, p.GetParam(0)),
                mode = p.GetParam(8), emulator = p.GetParam(9), console = p.GetParam(10), volume = p.GetParam(1), pan = p.GetParam(2),
                preset = p.Test(342) == 1 ? HookText(p, 353) : p.Test(342) == 0 ? "" : "CANNOT PLAY",
                note = HookText(p, 345),
                same = again.AsSpan().SequenceEqual(st),
                bytes = st.Length, resaved = again.Length,
            };
            Console.WriteLine(JsonSerializer.Serialize(o));
        }
        foreach (var (_, p, _) in made) p.Dispose();
        return 0;
    }

    // ---- zones-test: the zone engine (Presets/PresetZones.cs + SnesSampler's zone voices), no DLL, with its deliberate bugs ----

    private static List<string> ZoneChecks()
    {
        var fails = new List<string>();
        void Expect(bool ok, string what) { if (!ok) fails.Add(what); }
        // SNESMOD's GAIN, as measured on the album ROM's S-DSP writes (volume, envelope 64 -> GAIN)
        foreach (var (v, g) in new[] { (16, 30), (9, 16), (21, 40), (8, 14), (2, 2), (13, 24), (64, 126) })
            Expect(SnesZones.Gain(v, 64) == g, $"gain: volume {v} gives {SnesZones.Gain(v, 64)}, the ROM wrote {g}");
        Expect(SnesZones.Gain(21, 64 - 6 * 9 / 34.0) == 39, "gain: volume 21 at envelope 62.4 is not the ROM's 39");
        var zs = new SnesZones
        {
            Mono = true, Curve = SnesZones.CurveSquare,
            Zones =
            [
                new SnesZone { KeyLo = 0, KeyHi = 47, Srcn = 0, RootPitch = 0x1000, Vol = 16, EnvY = [64, 0], EnvX = [0, 1], Sus = 0, RelY = [64, 0], RelX = [0, 1] },
                new SnesZone { KeyLo = 48, KeyHi = 59, Srcn = 0, RootPitch = 0x1000, Vol = 21, EnvY = [0, 64, 64, 39], EnvX = [0, 1, 21, 83], Sus = 3, RelY = [64, 26, 0], RelX = [0, 11, 17] },
                new SnesZone { KeyLo = 60, KeyHi = 127, Srcn = 0, RootPitch = 0x1000, Vol = 21, EnvY = [0, 64, 64, 39], EnvX = [0, 1, 21, 83], Sus = 3 },
            ],
        };
        Expect(zs.Pick(47) == 0 && zs.Pick(48) == 1 && zs.Pick(59) == 1 && zs.Pick(60) == 2 && zs.Pick(127) == 2, "pick: the boundary keys go to the wrong zones");
        Expect(Math.Abs(zs.Level(100 / 128.0) - Math.Pow(100 / 127.0, 2)) < 1e-9, "level: the square curve");
        var bytes = zs.Write();
        var back = SnesZones.Read(bytes, out _);
        Expect(back != null && back.Write().AsSpan().SequenceEqual(bytes), "block: write -> read -> write is not the same bytes");
        var cut = bytes.AsSpan(0, bytes.Length - 3).ToArray();
        Expect(SnesZones.Read(cut, out var w1) == null && w1 != null, "block: a cut-short block is accepted");

        // the engine: a one-block looping sample at $1000, directory at $0200
        var aram = new byte[0x10000];
        aram[0x1000] = 0xB3; for (int i = 1; i < 9; i++) aram[0x1000 + i] = 0x77;
        aram[0x200] = 0x00; aram[0x201] = 0x10; aram[0x202] = 0x00; aram[0x203] = 0x10;
        var regs = new byte[SpcSnapshot.DspSize]; regs[0x5D] = 2; regs[0x0C] = 127; regs[0x1C] = 127; regs[0x6C] = 0x20;
        List<(long T, int G)> Play(SnesZone z, int releaseTick, int ticks, out bool activeAtEnd)
        {
            var s = new SnesSampler(new SpcSnapshot(aram, regs), 32000);
            var log = new List<(long, int)>();
            s.Dsp.WriteTap = (a, v) => { if (a == 7) log.Add((s.SamplesRun, v)); };
            var buf = new float[64];
            s.NoteOnZone(0, z, 0x1000, 63, 64, zs.TickSamples);
            log.Insert(0, (0, z.GainAt(0)));
            double tick = zs.TickSamples;
            bool released = false;
            for (long n = 0; n < ticks * tick; n += 32)
            {
                if (!released && n >= releaseTick * tick + 40) { s.ReleaseZone(0); released = true; }      // (just after a driver tick: the note-off's level is the tick's)
                s.Render(buf, 32);
            }
            activeAtEnd = s.ZoneActive(0);
            return log;
        }
        int At(List<(long T, int G)> log, double t) { int g = log[0].G; foreach (var (tt, gg) in log) { if (tt > t) break; g = gg; } return g; }
        double T = zs.TickSamples;
        var a1 = Play(zs.Zones[0], 20, 24, out bool act1);
        Expect(Enumerable.Range(0, 20).All(k => At(a1, k * T + T / 2) == 30), "MIDINES zone: the sustain level is not held while the key is down");
        Expect(At(a1, 22.5 * T) == 0 && !act1, "MIDINES zone: the voice does not end one tick after the note-off");
        var z1 = zs.Zones[1];
        var a2 = Play(z1, 30, 50, out bool act2);
        Expect(At(a2, 0.5 * T) == 0 && At(a2, 1.5 * T) == 40, "piano zone: the attack (0, then 40 a tick later) is not the ROM's");
        for (int k = 1; k < 30; k++) Expect(At(a2, k * T + T / 2) == SnesZones.Gain(21, z1.Env(k)), $"piano zone: tick {k} of the held curve");
        double lvl = z1.Env(30) / 64.0;
        for (int k = 1; k < 17; k++)
        {
            int want = SnesZones.Gain(21, lvl * z1.Rel(k)), got = At(a2, (30 + k) * T + T / 2);
            if (want != got) { Expect(false, $"piano zone: release tick {k}: {got}, the release from the note-off's level is {want}"); break; }
        }
        Expect(!act2, "piano zone: the voice is still busy after its release ended");
        var a3 = Play(zs.Zones[2], 1000, 100, out _);
        Expect(At(a3, 95.5 * T) == SnesZones.Gain(21, 39), "held zone: the sustain node is not held");
        return fails;
    }

    public static int ZonesTest()
    {
        int bad = 0;
        SnesSampler.ZoneMutant = 0;
        var f0 = ZoneChecks();
        Console.WriteLine(f0.Count == 0 ? "PASS  zones: GAIN law, key ranges, block, held curve, sustain, release from the note-off's level, voice ends" : "FAIL  zones: " + string.Join("; ", f0));
        if (f0.Count > 0) bad++;
        foreach (var (m, what) in new[] { (1, "the release starts from full level"), (2, "the sustain node is not held"), (3, "the driver tick is twice as long") })
        {
            SnesSampler.ZoneMutant = m;
            var f = ZoneChecks();
            SnesSampler.ZoneMutant = 0;
            Console.WriteLine(f.Count > 0 ? $"  caught  [{what}]: {f.Count} failing, e.g. {f[0]}" : $"  MISSED  [{what}]");
            if (f.Count == 0) bad++;
        }
        return bad == 0 ? 0 : 1;
    }

    // ---- fl-play ----

    private sealed class Note { public int Rack, Start, Len, Key, Vel; }

    public static int Play(string dll, string songPath, string outWav, string? solo, int rate, string? dspDir)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(songPath));
        var j = doc.RootElement;
        int ppq = j.GetProperty("ppq").GetInt32(), end = j.GetProperty("end").GetInt32();
        var tempo = j.GetProperty("tempo").EnumerateArray().Select(t => (Tick: t[0].GetInt32(), Bpm: t[1].GetDouble())).OrderBy(t => t.Tick).ToArray();
        var soloSet = solo?.Split(',').Select(int.Parse).ToHashSet();
        var lib = new PluginLibrary(dll);
        var rack = new List<(int Rack, int Root, PluginInstance P)>();
        var order = j.GetProperty("racks").EnumerateArray().ToList();
        if (j.TryGetProperty("loadOrder", out var lo)) order = lo.EnumerateArray().Select(i => order[i.GetInt32()]).ToList();
        using var run = new FlRun { Rate = rate };
        var song = new FlSong { Bpm = tempo[0].Bpm, Ppq = ppq };
        foreach (var r in order)
        {
            var p = lib.Create();
            run.Create(p, song);
            p.LoadState(File.ReadAllBytes(r.GetProperty("state").GetString()!));
            if (dspDir != null) p.Test(654, 0, 4_000_000);
            rack.Add((r.GetProperty("rack").GetInt32(), r.TryGetProperty("root", out var rt) ? rt.GetInt32() : 60, p));
        }
        var byRack = rack.ToDictionary(x => x.Rack);
        var notes = j.GetProperty("notes").EnumerateArray().Select(n => new Note { Rack = n[0].GetInt32(), Start = n[1].GetInt32(), Len = n[2].GetInt32(), Key = n[3].GetInt32(), Vel = n[4].GetInt32() })
            .Where(n => byRack.ContainsKey(n.Rack) && (soloSet == null || soloSet.Contains(n.Rack))).OrderBy(n => n.Start).ToList();

        double Spt(int tick) { double bpm = tempo[0].Bpm; foreach (var t in tempo) if (t.Tick <= tick) bpm = t.Bpm; return rate * 60.0 / (bpm * ppq); }
        nint Bits(double v) => (nint)(uint)BitConverter.SingleToInt32Bits((float)v);
        foreach (var (_, _, p) in rack) p.Dispatcher(Fpd.SetSamplesPerTick, 0, Bits(Spt(0)));
        foreach (var (_, _, p) in rack) p.Dispatcher(13, 0, 0);
        foreach (var (_, _, p) in rack) p.Dispatcher(Fpd.SetPlaying, 0, 1);
        foreach (var (_, _, p) in rack) p.ProcessEvent(Fpe.Tempo, BitConverter.SingleToInt32Bits((float)tempo[0].Bpm), (int)Math.Round(Spt(0)));

        var mix = new List<float>(rate * 2 * 200);
        var buf = new float[16384 * 2];
        var active = new List<(Note N, SimVoice V, PluginInstance P)>();
        int next = 0;
        double pos = 0;
        long sample = 0;
        int tail = (int)Math.Ceiling(4.0 * rate / Spt(end));       // 4 s after the end for the releases
        double lastSpt = Spt(0);
        fixed (float* b = buf)
        {
            for (int k = 0; k < end + tail; k++)
            {
                double spt = Spt(k);
                if (spt != lastSpt)
                {
                    lastSpt = spt;
                    foreach (var (_, _, p) in rack) { p.Dispatcher(Fpd.SetSamplesPerTick, 0, Bits(spt)); p.ProcessEvent(Fpe.Tempo, BitConverter.SingleToInt32Bits((float)(rate * 60.0 / (spt * ppq))), (int)Math.Round(spt)); }
                }
                if (k == end) foreach (var (_, _, p) in rack) p.Dispatcher(Fpd.SetPlaying, 0, 0);
                foreach (var (_, _, p) in rack) p.NewTick();
                for (int i = active.Count - 1; i >= 0; i--)
                {
                    var (n, v, p) = active[i];
                    if (n.Start + n.Len > k && k < end) continue;
                    p.Host.ReleaseFromMixer(v);
                    active.RemoveAt(i);
                }
                while (k < end && next < notes.Count && notes[next].Start <= k)
                {
                    var n = notes[next++];
                    var (_, root, p) = byRack[n.Rack];
                    var v = p.Host.NewVoice(n.Rack, n.Vel / 128f);
                    v.Params->FinalLevels.Pitch = (n.Key - root) * 100f;
                    v.Params->FinalLevels.Vol = n.Vel / 128f;
                    v.Params->InitLevels = v.Params->FinalLevels;
                    v.Handle = p.TriggerVoice(v.Params, v.Tag);
                    active.Add((n, v, p));
                }
                double newPos = pos + spt;
                int len = (int)(Math.Floor(newPos) - Math.Floor(pos));
                pos = newPos;
                int baseIdx = mix.Count;
                for (int i = 0; i < len * 2; i++) mix.Add(0);
                foreach (var (r, _, p) in rack)
                {
                    p.GenRender(b, len);
                    for (int i = 0; i < len * 2; i++) mix[baseIdx + i] += b[i];
                }
                sample += len;
            }
        }
        foreach (var (n, v, p) in active) p.Host.ReleaseFromMixer(v);
        Audio.WriteWav(outWav, mix.ToArray(), 2, rate);
        if (dspDir != null)
        {
            Directory.CreateDirectory(dspDir);
            foreach (var (r, _, p) in rack)
            {
                long count = p.Test(655, 0, 0);
                if (count <= 0) continue;
                var raw = new byte[count * 12];
                fixed (byte* rb = raw) p.Test(655, (nint)count, (nint)rb);
                File.WriteAllBytes(Path.Combine(dspDir, $"rack{r:00}.dsp"), raw);
                long lost = p.Test(665);
                if (lost > 0) Console.Error.WriteLine($"rack {r}: {lost} DSP writes lost (probe full)");
            }
        }
        double peak = 0; foreach (var x in mix) peak = Math.Max(peak, Math.Abs(x));
        Console.WriteLine($"wrote {outWav}: {sample / (double)rate:0.00} s, {notes.Count} notes, {rack.Count} instances, peak {peak:0.000}");
        foreach (var (_, _, p) in rack) p.Dispose();
        return 0;
    }
}
