// SNES instrument management (2026-12-03): `rip`, the end-to-end check of ripping an instrument from a real SNES game (docs/projects/snes-instrument-management.md section 7, tests 1, 2, 5).
//
//   rip <game.sfc|smc> --out <scratch library> [--frames 1800] [--top 3] [--srcn a,b] [--dll plugin.dll] [--json report.json]
//
// 1. The game runs headless (the shared SNES session, the default cores) with the S-DSP write log attached, as the plugin's game session does. At the end the sound memory is frozen (as Instrument Runaway) and the
//    listening window's notes give each sample's key-on summary; the samples the game played most are RIPPED with the plugin's own code (Instruments/SnesRip.cs) into a scratch library (never a repo: game samples).
// 2. The game runs again from power-on with every voice but one muted (DebugMute; the emulation is deterministic, the log is compared), so the game's OWN playback of one note of the sample is heard alone, with its
//    S-DSP envelope (ENVX) per sample.
// 3. The preset file is read back (PresetFile.Read, PresetPlayable.Build: what a fresh FL instance does) and the same note is played: at the game's exact pitch (FL key + bend) and at the nearest FL key.
//    Compared with the game: the pitch (spectral shift: cents), the envelope (ENVX trajectory, and the level), the loop (the preset's bytes and loop pointer = the game's).
// 4. Deliberate bugs (SnesRip.Mutant): the root an octave off, the tuning not baked, the game's notes ignored (organ default), the driver's cents ignored. Each must fail a check the real rip passes (or is said not to apply).
// 5. --dll: the preset file loaded into a fresh plugin instance (hook 340, a Presets chip), played through the host mixer: pitch and level shape against the game; then the instance's project state into ANOTHER new instance:
//    the same sound. And the plugin's own rip (the game run in the DLL, Instrument Runaway, hook 1200) into a second scratch library: its root, tuning and envelope against the headless rip.
using System.Numerics;
using System.Text.Json;
using BrokenNes.Fruity;
using BrokenNes.SynthHost;
using BrokenNes2;
using BrokenNes2.Instruments;
using BrokenNes2.Presets;
using NesEmulator.Snes;
using NesEmulator.Systems;

namespace BrokenNes.FruityHost;

public sealed unsafe partial class SelfTest
{
    private sealed class SnesRun
    {
        public required SpcWriteLog Log;
        public long Now;
        public required SpcSnapshot Snap;
        public required float[] Pcm;                  // mono, 32 kHz, index = S-DSP sample number
        public required byte[][] Envx;                // per voice, per S-DSP sample
        public long Frames;
        public string Name = "";
    }

    /// <summary>Runs a SNES game from power-on for <paramref name="frames"/> frames with no input, the S-DSP write log attached, every S-DSP sample and the 8 voices' ENVX kept; <paramref name="mute"/>: DebugMute (bits = muted voices).</summary>
    private static SnesRun? RunSnes(string path, int frames, byte mute, out string info)
    {
        info = "";
        var rom = ImodelGames.LoadRom(path, out string name);
        if (rom == null) { info = "ROM not found: " + path; return null; }
        var s = ConsoleSessions.Create(ConsoleKind.Snes, rom, CoreCatalog.Default(ConsoleKind.Snes, CoreSlot.Cpu), CoreCatalog.Default(ConsoleKind.Snes, CoreSlot.Ppu), CoreCatalog.Default(ConsoleKind.Snes, CoreSlot.Apu), null, name);
        if (s is not SnesSession { Apu: APU_SFC apu }) { info = "not a SNES session with the S-DSP"; return null; }
        var log = new SpcWriteLog();
        log.Attach(apu);
        var pcm = new List<float>(frames * 540);
        var envx = Enumerable.Range(0, 8).Select(_ => new List<byte>(frames * 540)).ToArray();
        var orig = apu.Dsp.Output;
        apu.Dsp.Output = (l, r) =>
        {
            pcm.Add((l + r) / 65536f);
            for (int v = 0; v < 8; v++) envx[v].Add(apu.Dsp.Regs[v * 16 + 8]);
            orig?.Invoke(l, r);
        };
        apu.Dsp.DebugMute = mute;
        var buf = new short[1 << 16];
        for (int f = 0; f < frames; f++)
        {
            s.SetPad(0, PadButtons.None);
            s.RunFrame();
            while (s.ReadSamples(buf) > 0) { }
        }
        apu.Dsp.DebugMute = 0;
        var snap = new SpcSnapshot(apu.Aram, apu.Dsp.Regs);
        info = $"{name}: {frames} frames, {apu.SamplesProduced:N0} S-DSP samples, {log.Count:N0} chip writes";
        return new SnesRun { Log = log, Now = apu.SamplesProduced, Snap = snap, Pcm = pcm.ToArray(), Envx = envx.Select(e => e.ToArray()).ToArray(), Frames = frames, Name = name };
    }

    private const long ListenSamples = (long)(SpcRecipes.ListenWindowSeconds * 32000);

    public sealed record RipNoteScore(double ExactCents, double KeyCents, double GameHz, double PresetKeyHz, double KeyNoteMidi, double EnvxError, double LevelError, double Spectral, double Waveform, bool SoftwareEnvelope, bool SoftwareVolume);

    public static int RipCli(string[] args, Func<string, string?> O)
    {
        if (args.Length < 2) { Console.Error.WriteLine("usage: rip <game.sfc> --out <scratch library> [--frames 1800] [--top 3] [--srcn a,b] [--dll plugin.dll] [--json report.json]"); return 2; }
        string path = args[1];
        string outDir = O("--out") ?? Path.Combine(Path.GetTempPath(), "bn2_rip_" + Guid.NewGuid().ToString("N"));
        int frames = int.Parse(O("--frames") ?? "1800"), top = int.Parse(O("--top") ?? "3");
        var t = new T();
        var report = new Dictionary<string, object?>();
        var run = RunSnes(path, frames, 0, out string info);
        if (run == null) { Console.Error.WriteLine(info); return 1; }
        Console.WriteLine(info);
        var notes = SpcRecipes.Notes(run.Log, run.Now, ListenSamples, run.Snap.Dsp, out var stats, out _);
        var uses = SnesRip.Summarise(notes);
        run.Snap.Uses = uses;
        Console.WriteLine($"listened: {stats}; samples heard: " + string.Join(", ", uses.Values.OrderByDescending(u => u.Notes).Select(u => $"#{u.Srcn} x{u.Notes}")));
        List<int> pick;
        if (O("--srcn") is { } list) pick = list.Split(',').Select(int.Parse).ToList();
        else
        {
            // the samples the game played most that have a pitch (an instrument), then the most played drum
            var cands = uses.Values.OrderByDescending(u => u.Notes).ThenBy(u => u.Srcn).ToList();
            pick = new();
            foreach (var u in cands)
            {
                var f0 = SnesRip.Analyse(run.Snap, u.Srcn, u, out _);
                if (f0 == null || f0.Noise) continue;
                if (!f0.Drum && pick.Count(x => !SnesRip.Analyse(run.Snap, x, uses[x], out _)!.Drum) < top) pick.Add(u.Srcn);
            }
            var drum = cands.Select(u => SnesRip.Analyse(run.Snap, u.Srcn, u, out _)).FirstOrDefault(f => f != null && f.Drum && !f.Noise);
            if (drum != null) pick.Add(drum.Srcn);
        }
        Directory.CreateDirectory(outDir);
        var store = new PresetStore(outDir);
        var rips = new List<Dictionary<string, object?>>();
        var muted = new Dictionary<int, SnesRun>();
        foreach (int srcn in pick)
        {
            var use = uses.GetValueOrDefault(srcn);
            var f = SnesRip.Analyse(run.Snap, srcn, use, out string? why);
            if (f == null) { t.Expect(false, $"#{srcn}: {why}"); continue; }
            string name = SnesRip.Name(run.Name, f);
            var d = SnesRip.MakePreset(run.Snap, f, name, run.Name, "", 0, run.Frames, stats.WindowSeconds, out string? problem);
            if (d == null) { t.Expect(false, $"#{srcn}: {problem}"); continue; }
            var twin = store.Twin(f.Identity);
            var added = twin != null ? new StoreResult(true, "already there", twin.Id) : store.Add(d);
            t.Expect(added.Ok && added.Id != null, $"#{srcn}: the library refused the rip: {added.Message}");
            if (!added.Ok || added.Id == null) continue;
            // a second rip of the same sample is not kept twice (the identity), whatever the file name
            t.Expect(store.Twin(f.Identity)?.Id == added.Id, $"#{srcn}: the library does not find the rip by its identity");
            // what a fresh instance does: read the file, check everything, build what plays it
            var bytes = File.ReadAllBytes(store.PathOf(added.Id)!);
            var back = PresetFile.Read(bytes);
            t.Expect(back.Ok, $"#{srcn}: the rip's file does not read back: {back.Problem}");
            if (back.Data == null) continue;
            t.Expect(Math.Abs((back.Data.RootMidi is var rm && double.IsNaN(rm) ? -1 : rm) - (f.HasRoot ? f.RootMidi : -1)) < 0.001 && back.Data.Rip?.Identity == f.Identity && back.Data.Rip?.BrrSha1[0] == f.BrrSha1,
                $"#{srcn}: the header facts did not survive the file (root {back.Data.RootMidi} vs {f.RootMidi})");
            var play = PresetPlayable.Build(back.Data, out string? pw);
            t.Expect(play?.Snes != null, $"#{srcn}: the rip cannot be played: {pw}");
            if (play?.Snes == null) continue;
            // the loop: the preset's sample bytes and loop pointer are the game's
            var inst = play.Instrument;
            bool sameBytes = inst.Blobs[0].Data.AsSpan().SequenceEqual(run.Snap.Aram.AsSpan(f.Origin, f.Brr.Length)) && inst.Get("loop.addr") == run.Snap.SampleLoop(srcn) && inst.Origin == run.Snap.SampleStart(srcn);
            t.Expect(sameBytes, $"#{srcn}: the preset's sample or loop pointer is not the game's");
            var entry = new Dictionary<string, object?>
            {
                ["srcn"] = srcn, ["name"] = name, ["id"] = added.Id, ["notes_heard"] = f.Notes, ["root"] = f.HasRoot ? Math.Round(f.RootMidi, 2) : null, ["root_how"] = f.RootHow, ["tune_cents"] = f.TuneCents,
                ["driver_cents"] = Math.Round(f.DriverCents, 1), ["driver_concentration"] = Math.Round(f.DriverConcentration, 3), ["envelope"] = $"{f.Adsr1:X2} {f.Adsr2:X2} {f.Gain:X2}", ["envelope_source"] = f.EnvelopeSource,
                ["played"] = double.IsNaN(f.PlayedLo) ? null : $"{BrokenNes2.Record.RecRoot.NoteName((int)Math.Round(f.PlayedLo))}..{BrokenNes2.Record.RecRoot.NoteName((int)Math.Round(f.PlayedHi))}", ["loop_bytes_equal"] = sameBytes,
                ["drum"] = f.Drum, ["brr_sha1"] = f.BrrSha1,
            };
            Console.WriteLine($"#{srcn} \"{name}\": {f.RootText}, tuning {f.TuneCents:+0;-0;0}, envelope {f.Adsr1:X2}{f.Adsr2:X2}/{f.Gain:X2} ({f.EnvelopeSource}), {(f.LoopOffset >= 0 ? "loops" : "one-shot")}, {f.Notes} notes heard");

            // the game's own playback of one note of this sample, heard alone
            var note = notes.Where(n => n.Recipe.Srcn == srcn && !n.Recipe.Held && n.Recipe.Pitch > 0 && n.End - n.Start >= 3200)
                .OrderBy(n => (n.Recipe.Adsr1, n.Recipe.Adsr2, n.Recipe.Gain) == (f.Adsr1, f.Adsr2, f.Gain) ? 0 : 1)           // (a note keyed with the envelope the preset took)
                .ThenBy(n => (n.Recipe.Count(SpcEv.Pitch) > 0 ? 4 : 0) + (n.Recipe.Count(SpcEv.Gain) + n.Recipe.Count(SpcEv.Adsr1) + n.Recipe.Count(SpcEv.Adsr2) > 0 ? 2 : 0) + (n.Recipe.Count(SpcEv.VolL) + n.Recipe.Count(SpcEv.VolR) > 0 ? 1 : 0))
                .ThenByDescending(n => Math.Min(n.End - n.Start, 48000)).FirstOrDefault();
            if (note == null) { entry["compare"] = "no note of 0.1 s or longer in the window to compare with"; t.Warn(false, $"#{srcn}: no game note long enough to compare"); rips.Add(entry); continue; }
            if (!muted.TryGetValue(note.Voice, out var solo))
            {
                solo = RunSnes(path, frames, (byte)~(1 << note.Voice), out string si)!;
                muted[note.Voice] = solo;
                t.Expect(solo != null && solo.Log.Count == run.Log.Count && solo.Now == run.Now, $"the solo run of voice {note.Voice} is not the same run (writes {solo?.Log.Count} vs {run.Log.Count}): the emulation is not deterministic");
            }
            long nextOn = notes.Where(n => n.Voice == note.Voice && n.Start > note.Start).Select(n => n.Start).DefaultIfEmpty(long.MaxValue).Min();
            var score = CompareNote(run.Snap, play, f, note, solo, nextOn, out string detail);
            Console.WriteLine($"   game note on voice {note.Voice} at {note.Start / 32000.0:0.00} s, {(note.End - note.Start) / 32000.0:0.00} s, pitch ${note.Recipe.Pitch:X4}{(note.Recipe.Non ? " noise" : "")}{(note.Recipe.Eon ? " echo" : "")}{(note.Recipe.Pmon ? " pmod" : "")}, {note.Recipe.Events.Length} changes while sounding: {detail}");
            entry["compare"] = score;
            // the checks (design 7, tests 1 and 2)
            bool bent = note.Recipe.Count(SpcEv.Pitch) > 0;          // the driver bends every note of this sample long enough to compare (a drum's sweep): a plain preset plays one pitch (the bend lives in the game voices)
            entry["game_note_bent"] = bent;
            if (bent)
            {
                t.Warn(false, $"#{srcn}: every game note of this sample long enough to compare was bent by the driver while it sounded ({note.Recipe.Count(SpcEv.Pitch)} pitch changes): exact pitch and waveform compared for information only (exact {score.ExactCents:+0.0;-0.0} cents, waveform {score.Waveform:0.000})");
                // the note's measured pitch (YIN over the bent note: vibrato averages out) still names the key: the root must hold
                if (!f.Drum && !double.IsNaN(score.GameHz))
                    t.Expect(Math.Abs(score.KeyCents) <= 50, $"#{srcn}: at FL key {score.KeyNoteMidi:0} the preset is {score.KeyCents:+0.0;-0.0} cents from the game's (bent) note (more than half a semitone: the root is wrong)");
            }
            else if (!f.Drum)
            {
                t.Expect(Math.Abs(score.ExactCents) <= 5, $"#{srcn}: played at the game's own pitch, the preset is {score.ExactCents:+0.0;-0.0} cents from the game's note");
                t.Expect(Math.Abs(score.KeyCents) <= 50, $"#{srcn}: at FL key {score.KeyNoteMidi:0} the preset is {score.KeyCents:+0.0;-0.0} cents from the game's note (more than half a semitone: the root is wrong)");
                t.Expect(double.IsNaN(score.GameHz) || Math.Abs(1200 * Math.Log2(score.GameHz / (440 * Math.Pow(2, (score.KeyNoteMidi - 69) / 12.0)))) <= 60,
                    $"#{srcn}: the game's note measures {score.GameHz:0.0} Hz, the rip says it is {BrokenNes2.Record.RecRoot.NoteName((int)score.KeyNoteMidi)}");
            }
            else t.Expect(score.Waveform >= 0.9, $"#{srcn} (drum): played at the game's pitch the preset's waveform is not the game's (similarity {score.Waveform:0.000})");
            if (!score.SoftwareEnvelope) t.Expect(score.EnvxError <= 0.05, $"#{srcn}: the preset's envelope (ENVX) differs from the game's note by {score.EnvxError:P1} on average");
            else t.Warn(score.EnvxError <= 0.15, $"#{srcn}: the game changed this note's envelope while it sounded (software envelope); the preset's hardware envelope differs by {score.EnvxError:P1}");
            if (!f.Drum && !bent) t.Expect(score.Spectral >= 0.97, $"#{srcn}: the preset's sound at the game's pitch is not the game's (spectral similarity {score.Spectral:0.000})");

            // deliberate bugs: each must fail what the real rip passes (or be said not to apply)
            var caught = new Dictionary<string, string>();
            foreach (var (m, label) in new[] { (SnesRip.MutantRootOctaveOff, "root octave off"), (SnesRip.MutantTuneNotBaked, "tuning not baked"), (SnesRip.MutantIgnoresGame, "game notes ignored"), (SnesRip.MutantDriverCentsIgnored, "driver cents ignored") })
            {
                SnesRip.Mutant = m;
                SnesRipFacts? mf;
                try { mf = SnesRip.Analyse(run.Snap, srcn, use, out _); } finally { SnesRip.Mutant = 0; }
                if (mf == null) { caught[label] = "n/a"; continue; }
                var md = SnesRip.MakePreset(run.Snap, mf, name, run.Name, "", 0, run.Frames, stats.WindowSeconds, out _);
                var mp = md == null ? null : PresetPlayable.Build(md, out _);
                if (mp == null) { caught[label] = "n/a"; continue; }
                bool applies = m switch
                {
                    SnesRip.MutantRootOctaveOff => f.HasRoot,
                    SnesRip.MutantTuneNotBaked => f.HasRoot && Math.Abs(f.TuneCents) > 60,
                    SnesRip.MutantIgnoresGame => (mf.Adsr1, mf.Adsr2, mf.Gain) != (f.Adsr1, f.Adsr2, f.Gain) || mf.TuneCents != f.TuneCents,
                    _ => f.HasRoot && f.RootHow.Contains("game-notes") && Math.Abs(f.DriverCents) >= 10,
                };
                if (!applies) { caught[label] = "does not apply to this sample"; continue; }
                var ms = CompareNote(run.Snap, mp, mf, note, solo, nextOn, out _);
                // a bug the sample cannot show (the default envelope sounds like the game's, both hold at full level): said, not failed
                if (mf.TuneCents == f.TuneCents && Math.Abs(ms.EnvxError - score.EnvxError) < 0.01 && Math.Abs(ms.LevelError - score.LevelError) < 0.01)
                { caught[label] = $"makes no audible difference for this sample (envelope {mf.Adsr1:X2}{mf.Adsr2:X2}/{mf.Gain:X2} sounds like {f.Adsr1:X2}{f.Adsr2:X2}/{f.Gain:X2})"; continue; }
                bool keyBug = !f.Drum && !double.IsNaN(score.GameHz) && (Math.Abs(ms.KeyCents) > 50 || Math.Abs(ms.KeyCents - score.KeyCents) > 8);
                bool fails = keyBug || !f.Drum && !bent && (Math.Abs(ms.ExactCents) > 5 || ms.Spectral < 0.97)
                    || (!score.SoftwareEnvelope ? ms.EnvxError > Math.Max(0.05, score.EnvxError + 0.03) : ms.EnvxError > score.EnvxError + 0.05) || f.Drum && !bent && ms.Waveform < 0.9;
                caught[label] = fails ? $"caught (key {ms.KeyCents:+0;-0} cents, envelope {ms.EnvxError:P0})" : $"NOT caught (key {ms.KeyCents:+0;-0} cents, envelope {ms.EnvxError:P0})";
                t.Expect(fails, $"#{srcn}: the deliberate bug '{label}' was not caught: key {ms.KeyCents:+0.0} cents, exact {ms.ExactCents:+0.0}, envelope {ms.EnvxError:P1} (real: {score.KeyCents:+0.0}, {score.EnvxError:P1})");
            }
            entry["deliberate_bugs"] = caught;
            Console.WriteLine("   deliberate bugs: " + string.Join("; ", caught.Select(kv => $"{kv.Key}: {kv.Value}")));
            entry["_note"] = note;
            entry["_next"] = nextOn;
            entry["_file"] = bytes;
            rips.Add(entry);
        }

        if (O("--dll") is { } dll && rips.Count > 0)
        {
            var suite = new SelfTest(dll);
            suite.RipDll(t, path, frames, rips, muted, outDir);
        }

        foreach (var w in t.Warnings) Console.WriteLine("WARN: " + w);
        foreach (var f in t.Failures) Console.WriteLine("FAIL: " + f);
        Console.WriteLine(t.Failures.Count == 0 ? $"rip: PASS ({rips.Count} instruments, {t.Warnings.Count} warnings)" : $"rip: {t.Failures.Count} FAILED");
        report["game"] = Path.GetFileName(path);
        report["frames"] = frames;
        report["listened"] = stats.ToString();
        report["library"] = outDir;
        report["rips"] = rips.Select(r => r.Where(kv => !kv.Key.StartsWith('_')).ToDictionary(kv => kv.Key, kv => kv.Value)).ToList();
        report["failures"] = t.Failures;
        report["warnings"] = t.Warnings;
        report["info"] = t.Info;
        if (O("--json") is { } jp) File.WriteAllText(jp, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals }));
        return t.Failures.Count == 0 ? 0 : 1;
    }

    /// <summary>Plays the game's note on the preset (at the game's exact pitch, and at the nearest FL key) and compares it with the game's own playback of it (<paramref name="solo"/>: the run with only its voice heard).</summary>
    private static RipNoteScore CompareNote(SpcSnapshot snap, PresetPlayable play, SnesRipFacts f, SpcRecipes.SpcNote note, SnesRun solo, long nextOn, out string detail)
    {
        int len = (int)Math.Min(note.End - note.Start, 64000);
        int tail = (int)Math.Clamp(Math.Min(6400, nextOn - note.Start - len - 16), 0, 6400);          // the release, up to the voice's next key-on
        int a = (int)note.Start, b = (int)Math.Min(solo.Pcm.Length, note.Start + len + tail);
        var game = solo.Pcm[a..b];
        var genv = solo.Envx[note.Voice][a..Math.Min(b, solo.Envx[note.Voice].Length)];
        int tune = play.Instrument.Get("tune.cents");
        double gameCents = 1200 * Math.Log2(note.Recipe.Pitch / 4096.0);            // the game's register, as cents from $1000
        double exactFl = gameCents - tune;                                            // FL cents (from C5) that give exactly that register on this preset
        var (ex, exEnv) = RenderPreset(play, exactFl, len, tail, note.Recipe);
        int s0 = Math.Min(game.Length - 1, Math.Max(800, len / 5)), s1 = Math.Min(game.Length, Math.Max(s0 + 2048, (int)(len * 0.9)));
        if (s1 - s0 < 2048) { s0 = Math.Min(800, game.Length / 4); s1 = Math.Min(game.Length, len); }
        double gameHz = Yin(game, 32000, s0, s1);
        // the FL key of the note: from the game's own sound when it has a clear pitch (independent of the rip), else what the rip says the game played
        double keyNote = !f.Drum && !double.IsNaN(gameHz) ? 69 + 12 * Math.Log2(gameHz / 440) : f.HasRoot ? f.RootMidi + gameCents / 100.0 : 60 + gameCents / 100;
        int key = (int)Math.Round(keyNote);
        var (atKey, _) = RenderPreset(play, (key - 60) * 100.0, len, tail, note.Recipe);
        var (exCents, spec) = SpectralShift(game[s0..s1], ex[s0..Math.Min(s1, ex.Length)], 32000);
        var (keyCents, _) = SpectralShift(game[s0..s1], atKey[s0..Math.Min(s1, atKey.Length)], 32000);
        double presetHz = Yin(atKey, 32000, s0, Math.Min(s1, atKey.Length));
        double wave = WaveSimilarity(game, ex, Math.Min(len, game.Length), 64);
        // the envelope: ENVX (0..127) of the game's voice and of the preset's, sample by sample, over the note and its release
        int n = Math.Min(genv.Length, exEnv.Length);
        double err = 0;
        for (int i = 0; i < n; i++) err += Math.Abs(genv[i] - exEnv[i]);
        if (Environment.GetEnvironmentVariable("BN2_RIP_ENVDUMP") == "1")
            Console.WriteLine("   ENVX game/preset every 1600 samples: " + string.Join(" ", Enumerable.Range(0, n / 1600 + 1).Select(k => k * 1600).Where(i => i < n).Select(i => $"{genv[i]}/{exEnv[i]}")) + $"  first 40: {string.Join(",", genv.Take(40))} | {string.Join(",", exEnv.Take(40))}");
        err = n == 0 ? 1 : err / n / 127.0;
        // the level shape (10 ms windows, each side normalised to its loudest)
        double lvl = LevelShapeError(game, ex, 320);
        bool swEnv = note.Recipe.Count(SpcEv.Gain) + note.Recipe.Count(SpcEv.Adsr1) + note.Recipe.Count(SpcEv.Adsr2) > 0, swVol = note.Recipe.Count(SpcEv.VolL) + note.Recipe.Count(SpcEv.VolR) > 0;
        detail = $"exact pitch {exCents:+0.0;-0.0} cents (spectral similarity {spec:0.000}, waveform {wave:0.000}); at FL key {BrokenNes2.Record.RecRoot.NoteName(key)} {keyCents:+0.0;-0.0} cents; game {gameHz:0.0} Hz, preset at that key {presetHz:0.0} Hz; "
            + $"envelope (ENVX) off by {err:P1}{(swEnv ? " (the driver rewrote it while the note sounded)" : "")}, level shape off by {lvl:P1}{(swVol ? " (the driver changed the volume while it sounded)" : "")}";
        return new RipNoteScore(Math.Round(exCents, 2), Math.Round(keyCents, 2), Math.Round(gameHz, 2), Math.Round(presetHz, 2), key, Math.Round(err, 4), Math.Round(lvl, 4), Math.Round(spec, 4), Math.Round(wave, 4), swEnv, swVol);
    }

    /// <summary>The preset's note at FL cents <paramref name="cents"/> (from C5), held <paramref name="len"/> S-DSP samples then released for <paramref name="tail"/>: mono 32 kHz and voice 0's ENVX per sample.</summary>
    private static (float[] Pcm, byte[] Envx) RenderPreset(PresetPlayable play, double cents, int len, int tail, SpcRecipe keyOn)
    {
        var s = new SnesSampler(play.Snes!, 32000);
        int vl = Math.Max(1, Math.Max(Math.Abs(keyOn.VolL), Math.Abs(keyOn.VolR)));
        s.NoteOnCents(0, play.InstrumentValue, cents, vl, vl);
        var pcm = new float[len + tail];
        var env = new byte[len + tail];
        var one = new float[2];
        for (int i = 0; i < len + tail; i++)
        {
            if (i == len) s.NoteOff(0);
            s.Render(one, 1);
            pcm[i] = (one[0] + one[1]) / 2;
            env[i] = s.Dsp.Regs[8];
        }
        return (pcm, env);
    }

    /// <summary>The best normalised correlation of a[0..n) with b shifted by up to <paramref name="maxLag"/> samples (the key-on's few samples of delay): 1 = the same waveform.</summary>
    private static double WaveSimilarity(float[] a, float[] b, int n, int maxLag)
    {
        n = Math.Min(n, Math.Min(a.Length, b.Length) - maxLag);
        if (n < 256) return 0;
        double best = -1;
        for (int lag = -maxLag; lag <= maxLag; lag++)
        {
            double xy = 0, xx = 0, yy = 0;
            for (int i = maxLag; i < n; i++) { double x = a[i], y = b[i + lag]; xy += x * y; xx += x * x; yy += y * y; }
            if (xx > 0 && yy > 0) best = Math.Max(best, xy / Math.Sqrt(xx * yy));
        }
        return best;
    }

    private static double LevelShapeError(float[] a, float[] b, int win)
    {
        int n = Math.Min(a.Length, b.Length) / win;
        if (n < 2) return 1;
        var ea = new double[n]; var eb = new double[n];
        for (int k = 0; k < n; k++) { ea[k] = Audio.Rms(a, k * win, (k + 1) * win); eb[k] = Audio.Rms(b, k * win, (k + 1) * win); }
        double ma = ea.Max(), mb = eb.Max();
        if (ma <= 0 || mb <= 0) return 1;
        double e = 0;
        for (int k = 0; k < n; k++) e += Math.Abs(ea[k] / ma - eb[k] / mb);
        return e / n;
    }

    // ---- pitch: the shift between two sounds' spectra on a log-frequency axis (cents of b against a), and the similarity at that shift ----

    private const double SpecLoHz = 40, SpecHiHz = 10000, SpecStepCents = 2;

    private static double[] LogSpectrum(float[] x, int rate)
    {
        int n = 1;
        while (n < x.Length && n < 65536) n <<= 1;
        var c = new Complex[n];
        int m = Math.Min(x.Length, n);
        for (int i = 0; i < m; i++) c[i] = x[i] * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / Math.Max(1, m - 1)));
        Fft(c);
        int bins = (int)(1200 * Math.Log2(SpecHiHz / SpecLoHz) / SpecStepCents);
        var o = new double[bins];
        for (int k = 0; k < bins; k++)
        {
            double hz = SpecLoHz * Math.Pow(2, k * SpecStepCents / 1200), pos = hz * n / rate;
            int i0 = (int)pos;
            if (i0 + 1 >= n / 2) break;
            double fr = pos - i0;
            o[k] = Math.Sqrt((1 - fr) * c[i0].Magnitude + fr * c[i0 + 1].Magnitude);
        }
        return o;
    }

    private static (double Cents, double Similarity) SpectralShift(float[] a, float[] b, int rate)
    {
        var sa = LogSpectrum(a, rate); var sb = LogSpectrum(b, rate);
        int maxShift = (int)(1500 / SpecStepCents);
        double Corr(int s)
        {
            double xy = 0, xx = 0, yy = 0;
            for (int k = 0; k < sa.Length; k++)
            {
                int j = k + s;
                if (j < 0 || j >= sb.Length) continue;
                xy += sa[k] * sb[j]; xx += sa[k] * sa[k]; yy += sb[j] * sb[j];
            }
            return xx <= 0 || yy <= 0 ? 0 : xy / Math.Sqrt(xx * yy);
        }
        int best = 0; double bc = double.MinValue;
        for (int s = -maxShift; s <= maxShift; s++) { double c = Corr(s); if (c > bc) { bc = c; best = s; } }
        double ref_ = best;
        double cm = Corr(best - 1), cp = Corr(best + 1), den = cm - 2 * bc + cp;
        if (Math.Abs(den) > 1e-12) ref_ = best + Math.Clamp(0.5 * (cm - cp) / den, -0.5, 0.5);
        return (ref_ * SpecStepCents, bc);
    }

    /// <summary>The fundamental (Hz) of x[from..to) by YIN (the cumulative-mean-normalised difference, first dip under 0.15 or the deepest), NaN when none.</summary>
    private static double Yin(float[] x, int rate, int from, int to)
    {
        from = Math.Max(0, from); to = Math.Min(x.Length, to);
        int maxLag = Math.Min(rate / 40, (to - from) / 2), w = Math.Min(4096, to - from - maxLag);
        if (w < 256 || maxLag < 8) return double.NaN;
        var d = new double[maxLag + 1];
        for (int lag = 1; lag <= maxLag; lag++) { double s = 0; for (int i = 0; i < w; i++) { double q = x[from + i] - x[from + i + lag]; s += q * q; } d[lag] = s; }
        double run = 0; var dn = new double[maxLag + 1]; dn[0] = 1;
        for (int lag = 1; lag <= maxLag; lag++) { run += d[lag]; dn[lag] = run > 0 ? d[lag] * lag / run : 1; }
        int lo = Math.Max(2, rate / 8000), best = -1;
        double gmin = double.MaxValue; int gi = -1;
        for (int lag = lo; lag < maxLag; lag++) if (dn[lag] < gmin) { gmin = dn[lag]; gi = lag; }
        double accept = Math.Max(0.15, gmin + 0.15);
        for (int lag = lo; lag < maxLag; lag++) if (dn[lag] < accept) { while (lag + 1 < maxLag && dn[lag + 1] < dn[lag]) lag++; best = lag; break; }
        if (best < 0) best = gi;
        if (best <= lo || best >= maxLag - 1 || dn[best] > 0.5) return double.NaN;
        double aa = dn[best - 1], bb = dn[best], cc = dn[best + 1], den = aa - 2 * bb + cc;
        double r = best + (Math.Abs(den) > 1e-12 ? Math.Clamp(0.5 * (aa - cc) / den, -0.5, 0.5) : 0);
        return rate / r;
    }
}
