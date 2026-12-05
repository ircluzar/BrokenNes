// SNES instrument management (2026-12-03): `rip`, the end-to-end check of ripping an instrument from a real SNES game (docs/projects/snes-instrument-management.md section 7, tests 1, 2, 5).
//
//   rip <game.sfc|smc> --out <scratch library> [--frames 1800] [--top 3] [--srcn a,b] [--dll plugin.dll] [--json report.json] [--dup use|variant] [--zones] [--pad "frame:Buttons,..."]
//   --dup (2026-12-05, the library's "Detect and ask"): a rip whose sample (BRR + loop hashed) is already in the library is reported as a duplicate ("same" = same sample and sound, "variant" = same sample, other sound);
//         use (default) keeps the library's one and writes nothing, variant writes the rip beside it tagged "variant".
//   --zones: the key-zone suggester (Presets/ZoneSuggest.cs) on every ripped sample; a suggestion of 2+ samples is saved as a zoned preset "<name> (zones)" and checked: it reads back and plays as zones, every
//         game note of its samples lands in its own sample's zone, at its key the zone writes the game's pitch register (5 cents).
//   rip <game.sfc|smc> --survey   (every sample heard, and per voice the samples it played and their key ranges: looking for a key-split instrument)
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
    private static SnesRun? RunSnes(string path, int frames, byte mute, out string info, Func<int, int>? pad = null)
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
            s.SetPad(0, pad == null ? PadButtons.None : (PadButtons)pad(f));
            s.RunFrame();
            while (s.ReadSamples(buf) > 0) { }
        }
        apu.Dsp.DebugMute = 0;
        var snap = new SpcSnapshot(apu.Aram, apu.Dsp.Regs);
        info = $"{name}: {frames} frames, {apu.SamplesProduced:N0} S-DSP samples, {log.Count:N0} chip writes";
        return new SnesRun { Log = log, Now = apu.SamplesProduced, Snap = snap, Pcm = pcm.ToArray(), Envx = envx.Select(e => e.ToArray()).ToArray(), Frames = frames, Name = name };
    }

    private const long ListenSamples = (long)(SpcRecipes.ListenWindowSeconds * 32000);

    public sealed record RipNoteScore(double ExactCents, double KeyCents, double GameHz, double PresetKeyHz, double KeyNoteMidi, double EnvxError, double LevelError, double Spectral, double Waveform, bool SoftwareEnvelope, bool SoftwareVolume, double AttackError);

    public static int RipCli(string[] args, Func<string, string?> O)
    {
        if (args.Length < 2) { Console.Error.WriteLine("usage: rip <game.sfc> --out <scratch library> [--frames 1800] [--top 3] [--srcn a,b] [--dll plugin.dll] [--json report.json]"); return 2; }
        string path = args[1];
        string outDir = O("--out") ?? Path.Combine(Path.GetTempPath(), "bn2_rip_" + Guid.NewGuid().ToString("N"));
        int frames = int.Parse(O("--frames") ?? "1800"), top = int.Parse(O("--top") ?? "3");
        string dupMode = O("--dup") ?? "use";
        string? padScript = O("--pad"); var pad = padScript != null ? InjectRun.Pad(padScript) : null;   // --pad "frame:Buttons,...": scripted play to reach later music (2026-12-05)
        if (dupMode is not ("use" or "variant")) { Console.Error.WriteLine("--dup takes use or variant"); return 2; }
        var duplicates = new List<Dictionary<string, object?>>();
        var zoned = new List<Dictionary<string, object?>>();
        var t = new T();
        var report = new Dictionary<string, object?>();
        var run = RunSnes(path, frames, 0, out string info, pad);
        if (run == null) { Console.Error.WriteLine(info); return 1; }
        Console.WriteLine(info);
        var notes = SpcRecipes.Notes(run.Log, run.Now, ListenSamples, run.Snap.Dsp, out var stats, out _);
        var uses = SnesRip.Summarise(notes);
        run.Snap.Uses = uses;
        Console.WriteLine($"listened: {stats}; samples heard: " + string.Join(", ", uses.Values.OrderByDescending(u => u.Notes).Select(u => $"#{u.Srcn} x{u.Notes}")));
        if (args.Contains("--survey"))
        {
            // every sample heard: its root, the absolute range the game played it over, its envelope and the voices that played it (looking for a game instrument split over several samples by key)
            foreach (var u in uses.Values.OrderBy(u => u.Srcn))
            {
                var f = SnesRip.Analyse(run.Snap, u.Srcn, u, out string? why);
                var voices = string.Join("", notes.Where(n => n.Recipe.Srcn == u.Srcn && !n.Recipe.Held).Select(n => n.Voice).Distinct().OrderBy(v => v));
                if (f == null)
                {
                    int st = run.Snap.SampleStart(u.Srcn), lp = run.Snap.SampleLoop(u.Srcn), a = st, k = 0;
                    var hdr = new List<string>();
                    while (k++ < 400 && a + 9 <= 0x10000) { byte h = run.Snap.Aram[a]; if (k <= 6 || (h & 1) != 0) hdr.Add($"{a:X4}:{h:X2}"); if ((h & 1) != 0) break; a += 9; }
                    Console.WriteLine($"   #{u.Srcn} dir ${run.Snap.DirectoryBase:X4}: start ${st:X4} loop ${lp:X4} (loop-start {lp - st}, /9 rem {(lp - st) % 9}); blocks seen {k}; headers {string.Join(" ", hdr)}");
                }
                Console.WriteLine(f == null ? $"#{u.Srcn}: {why}" : $"#{u.Srcn,-3} {SnesRip.KindWord(f),-5} {(f.HasRoot ? BrokenNes2.Record.RecRoot.NoteName(f.RootMidi) : "-"),-14} played {(double.IsNaN(f.PlayedLo) ? "-" : $"{f.PlayedLo:0.0}..{f.PlayedHi:0.0}"),-12} env {f.Adsr1:X2}{f.Adsr2:X2}/{f.Gain:X2} notes {u.Notes,4} voices {voices} pitches {u.Pitches.Distinct().Count()}");
            }
            // per voice: the samples it played and the absolute range of each (a part that changes sample with the key = a key-zoned instrument)
            var facts = uses.Keys.ToDictionary(k => k, k => SnesRip.Analyse(run.Snap, k, uses[k], out _));
            for (int v = 0; v < 8; v++)
            {
                var per = notes.Where(n => n.Voice == v && !n.Recipe.Held && n.Recipe.Pitch > 0 && facts.GetValueOrDefault(n.Recipe.Srcn) is { HasRoot: true })
                    .GroupBy(n => n.Recipe.Srcn).Select(g => (Srcn: g.Key, Keys: g.Select(n => facts[g.Key]!.RootMidi + 12 * Math.Log2(n.Recipe.Pitch / 4096.0)).ToList(), Env: g.Select(n => (n.Recipe.Adsr1 << 16) | (n.Recipe.Adsr2 << 8) | n.Recipe.Gain).GroupBy(e => e).OrderByDescending(e => e.Count()).First().Key)).OrderBy(x => x.Keys.Min()).ToList();
                if (per.Count > 1) Console.WriteLine($"voice {v}: " + string.Join(" | ", per.Select(x => $"#{x.Srcn} {x.Keys.Min():0.0}..{x.Keys.Max():0.0} x{x.Keys.Count} env {x.Env:X6}")));
            }
            return 0;
        }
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
            // (2026-12-05, the rip gate) an envelope that never makes a sound: the preset is still written (the gate, tools/instrlib/rip_gate.py, moves it to rejected/), but the rip says so
            string? silent = SilentEnvelope(f.Adsr1, f.Adsr2, f.Gain);
            if (silent != null) { t.Expect(false, $"#{srcn}: silent envelope {f.Adsr1:X2} {f.Adsr2:X2} {f.Gain:X2} ({silent}): a glitch slot, not an instrument"); Console.WriteLine($"#{srcn}: SILENT envelope {f.Adsr1:X2} {f.Adsr2:X2} {f.Gain:X2}: {silent}"); }
            var d = SnesRip.MakePreset(run.Snap, f, name, run.Name, "", 0, run.Frames, stats.WindowSeconds, out string? problem);
            if (d == null) { t.Expect(false, $"#{srcn}: {problem}"); continue; }
            var (added, reusedVariant) = AddWithDup(store, d, dupMode, srcn, name, duplicates);
            t.Expect(added.Ok && added.Id != null, $"#{srcn}: the library refused the rip: {added.Message}");
            if (!added.Ok || added.Id == null) continue;
            // a second rip of the same sample is not kept twice (the library's one duplicate definition: same samples, same sound), whatever the file name
            if (!reusedVariant) t.Expect(store.Twin(d) != null, $"#{srcn}: the library does not find the rip as the same instrument");
            // what a fresh instance does: read the file, check everything, build what plays it (a reused variant is another sound: the rip's own bytes are checked)
            var bytes = reusedVariant ? PresetFile.TryWrite(d, out _)! : File.ReadAllBytes(store.PathOf(added.Id)!);
            var back = PresetFile.Read(bytes);
            t.Expect(back.Ok, $"#{srcn}: the rip's file does not read back: {back.Problem}");
            if (back.Data == null) continue;
            t.Expect(back.Data.Root is { } br && (f.HasRoot ? br.HasPitch && Math.Abs(br.Midi - f.RootMidi) < 0.001 : !br.HasPitch) && back.Data.Rip?.BrrSha1[0] == f.BrrSha1 && back.Data.Rip.Srcn[0] == srcn && back.Data.Rip.Aram[0] == f.Origin,
                $"#{srcn}: the header facts did not survive the file (root {back.Data.Root?.Midi} {back.Data.Root?.How} vs {f.RootMidi})");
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
                ["drum"] = f.Drum, ["brr_sha1"] = f.BrrSha1, ["silent_envelope"] = silent,
            };
            Console.WriteLine($"#{srcn} \"{name}\": {f.RootText}, tuning {f.TuneCents:+0;-0;0}, envelope {f.Adsr1:X2}{f.Adsr2:X2}/{f.Gain:X2} ({f.EnvelopeSource}), {(f.LoopOffset >= 0 ? "loops" : "one-shot")}, {f.Notes} notes heard");

            // the balance: the preset is CENTRED at the louder side's level (2026-12-03, the user: "centre them, i can pan in fl"); the game's most common balance for this sample (counted here from the notes,
            // apart from the rip) is kept in the rip details for reference
            var bal = notes.Where(n => n.Recipe.Srcn == srcn && !n.Recipe.Held).Select(n => SnesRip.Balance(n.Recipe.VolL, n.Recipe.VolR)).Where(b => b != (0, 0))
                .GroupBy(b => b).OrderByDescending(g => g.Count()).ThenBy(g => ((g.Key.L + 128) << 8) | (g.Key.R + 128)).Select(g => ((int L, int R)?)g.Key).FirstOrDefault();
            var heardBal = bal ?? (127, 127);
            int louder = Math.Min(127, Math.Max(Math.Abs(heardBal.L), Math.Abs(heardBal.R)));
            var wantBal = (louder, louder);
            t.Expect((inst.Get("vol.l"), inst.Get("vol.r")) == wantBal, $"#{srcn}: the preset's balance {inst.Get("vol.l")}/{inst.Get("vol.r")} is not centred at the louder side's level {louder}/{louder} (the game's most common: {heardBal.L}/{heardBal.R})");
            t.Expect(back.Data.Rip?.GameVol is [var gvl, var gvr] && (gvl, gvr) == heardBal, $"#{srcn}: the rip details keep the game's balance as [{string.Join(", ", back.Data.Rip?.GameVol ?? [])}], the game's most common is {heardBal.L}/{heardBal.R}");
            entry["balance"] = $"{inst.Get("vol.l")}/{inst.Get("vol.r")}";
            entry["game_balance"] = $"{heardBal.L}/{heardBal.R}";
            entry["_game_balance"] = heardBal;
            Console.WriteLine($"   balance {inst.Get("vol.l")}/{inst.Get("vol.r")} (centred; the game's {heardBal.L}/{heardBal.R}, kept in the rip details)");
            // the game's own playback of one note of this sample, heard alone
            var note = notes.Where(n => n.Recipe.Srcn == srcn && !n.Recipe.Held && n.Recipe.Pitch > 0 && n.End - n.Start >= 3200)
                .OrderBy(n => (n.Recipe.Adsr1, n.Recipe.Adsr2, n.Recipe.Gain) == (f.Adsr1, f.Adsr2, f.Gain) ? 0 : 1)           // (a note keyed with the envelope the preset took)
                .ThenBy(n => (n.Recipe.Count(SpcEv.Pitch) > 0 ? 4 : 0) + (n.Recipe.Count(SpcEv.Gain) + n.Recipe.Count(SpcEv.Adsr1) + n.Recipe.Count(SpcEv.Adsr2) > 0 ? 2 : 0) + (n.Recipe.Count(SpcEv.VolL) + n.Recipe.Count(SpcEv.VolR) > 0 ? 1 : 0))
                .ThenBy(n => n.Recipe.Eon && !QuietBefore(run, n) ? 1 : 0)              // (an echoed note right after the voice's previous one carries that one's echo in the game's solo: a lone note compares cleanly)
                .ThenByDescending(n => Math.Min(n.End - n.Start, 48000)).FirstOrDefault();
            if (note == null) { entry["compare"] = "no note of 0.1 s or longer in the window to compare with"; t.Warn(false, $"#{srcn}: no game note long enough to compare"); rips.Add(entry); continue; }
            if (!muted.TryGetValue(note.Voice, out var solo))
            {
                solo = RunSnes(path, frames, (byte)~(1 << note.Voice), out string si, pad)!;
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
            if (!score.SoftwareEnvelope) t.Expect(score.EnvxError <= 0.05 && score.AttackError <= 0.05, $"#{srcn}: the preset's envelope (ENVX) differs from the game's note by {score.EnvxError:P1} on average, {score.AttackError:P1} over the first 0.1 s");
            else t.Warn(score.EnvxError <= 0.15, $"#{srcn}: the game changed this note's envelope while it sounded (software envelope); the preset's hardware envelope differs by {score.EnvxError:P1}");
            // echo: on when the game keyed most of this sample's notes with echo (counted here)
            var keyed = notes.Where(n => n.Recipe.Srcn == srcn && !n.Recipe.Held).ToList();
            bool heardEcho = keyed.Count(n => n.Recipe.Eon) * 2 > keyed.Count;
            t.Expect((inst.Get("mix.echo") == 1) == heardEcho, $"#{srcn}: the preset's echo is {(inst.Get("mix.echo") == 1 ? "on" : "off")}, the game keyed {keyed.Count(n => n.Recipe.Eon)} of {keyed.Count} notes with echo");
            // the spectrum is compared for information when the game's solo holds more than the note: the echo of the voice's previous notes (no lone note of this sample in the window), or the driver's own volume /
            // envelope moves (a tremolo puts sidebands in the game's spectrum that a held preset note has not); the waveform, sample against sample at the game's pitch, must still be the game's
            bool echoed = note.Recipe.Eon && !QuietBefore(run, note);
            bool spectralInfo = echoed || score.SoftwareVolume || score.SoftwareEnvelope;
            entry["game_note_echoed"] = echoed;
            entry["spectral_for_information"] = spectralInfo;
            if (!f.Drum && !bent && !spectralInfo) t.Expect(score.Spectral >= 0.97, $"#{srcn}: the preset's sound at the game's pitch is not the game's (spectral similarity {score.Spectral:0.000})");
            else if (!f.Drum && !bent)
            {
                t.Warn(score.Spectral >= 0.97, $"#{srcn}: the game's note carries {(echoed ? "the echo of the voice's previous note" : "the driver's own volume / envelope moves")}: spectral similarity {score.Spectral:0.000} for information");
                t.Expect(score.Spectral >= 0.97 || score.Waveform >= 0.95, $"#{srcn}: played at the game's pitch the preset is not the game's sound (spectral similarity {score.Spectral:0.000}, waveform {score.Waveform:0.000})");
            }

            // deliberate bugs: each must fail what the real rip passes (or be said not to apply)
            var caught = new Dictionary<string, string>();
            foreach (var (m, label) in new[] { (SnesRip.MutantRootOctaveOff, "root octave off"), (SnesRip.MutantTuneNotBaked, "tuning not baked"), (SnesRip.MutantIgnoresGame, "game notes ignored"), (SnesRip.MutantDriverCentsIgnored, "driver cents ignored"), (SnesRip.MutantKeepsGamePan, "keeps game pan") })
            {
                SnesRip.Mutant = m;
                SnesRipFacts? mf;
                PresetData? md;
                try { mf = SnesRip.Analyse(run.Snap, srcn, use, out _); md = mf == null ? null : SnesRip.MakePreset(run.Snap, mf, name, run.Name, "", 0, run.Frames, stats.WindowSeconds, out _); } finally { SnesRip.Mutant = 0; }
                if (mf == null) { caught[label] = "n/a"; continue; }
                if (m == SnesRip.MutantKeepsGamePan)
                {
                    // the pan is not heard by the mono note comparison: judged on the preset's weights, as the real rip's balance check
                    if (heardBal.L == heardBal.R && heardBal.L >= 0) { caught[label] = $"does not apply to this sample (the game plays it centred, {heardBal.L}/{heardBal.R})"; continue; }
                    var mi = md == null ? null : InstrumentCodec.Unpack(md.Instrument, out _);
                    bool panCaught = mi == null || (mi.Get("vol.l"), mi.Get("vol.r")) != wantBal;
                    caught[label] = panCaught ? $"caught (balance {mi?.Get("vol.l")}/{mi?.Get("vol.r")}, centred is {louder}/{louder})" : "NOT caught";
                    t.Expect(panCaught, $"#{srcn}: the deliberate bug '{label}' was not caught: the preset's balance {mi?.Get("vol.l")}/{mi?.Get("vol.r")} passes as centred");
                    continue;
                }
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
                var ms = CompareNote(run.Snap, mp, mf, note, solo, nextOn, out _, f.Drum ? null : score.KeyNoteMidi);     // (the FL key the game's note IS, from its sound: a mutant that lost the root is played at that key too)
                // a bug the sample cannot show (the default envelope sounds like the game's, both hold at full level): said, not failed
                if (SameAtKey(play, mp, score.KeyNoteMidi, note)) { caught[label] = $"makes no difference for this sample: at FL key {BrokenNes2.Record.RecRoot.NoteName((int)score.KeyNoteMidi)} it renders the same samples as the real rip"; continue; }
                if (Math.Abs(mf.TuneCents - f.TuneCents) <= 5 && Math.Abs(ms.EnvxError - score.EnvxError) < 0.01 && Math.Abs(ms.LevelError - score.LevelError) < 0.01)
                { caught[label] = $"makes no audible difference for this sample (envelope {mf.Adsr1:X2}{mf.Adsr2:X2}/{mf.Gain:X2} sounds like {f.Adsr1:X2}{f.Adsr2:X2}/{f.Gain:X2}, tuning {mf.TuneCents - f.TuneCents:+0;-0;0} cents)"; continue; }
                bool balBug = (mf.WeightL, mf.WeightR) != wantBal || mf.Echo != heardEcho;
                bool attBug = !score.SoftwareEnvelope && ms.AttackError > Math.Max(0.05, score.AttackError + 0.03);
                bool keyBug = !f.Drum && !double.IsNaN(score.GameHz) && (Math.Abs(ms.KeyCents) > 50 || Math.Abs(ms.KeyCents - score.KeyCents) > 8);
                bool fails = keyBug || balBug || attBug || !f.Drum && !bent && (Math.Abs(ms.ExactCents) > 5 || !spectralInfo && ms.Spectral < 0.97 || spectralInfo && ms.Spectral < 0.97 && ms.Waveform < 0.95)
                    || (!score.SoftwareEnvelope ? ms.EnvxError > Math.Max(0.05, score.EnvxError + 0.03) : ms.EnvxError > score.EnvxError + 0.05) || f.Drum && !bent && ms.Waveform < 0.9;
                caught[label] = fails ? $"caught (key {ms.KeyCents:+0;-0} cents, envelope {ms.EnvxError:P0}, attack {ms.AttackError:P0}{(balBug ? $", balance {mf.WeightL}/{mf.WeightR} echo {(mf.Echo ? "on" : "off")}" : "")})" : $"NOT caught (key {ms.KeyCents:+0;-0} cents, envelope {ms.EnvxError:P0})";
                t.Expect(fails, $"#{srcn}: the deliberate bug '{label}' was not caught: key {ms.KeyCents:+0.0} cents, exact {ms.ExactCents:+0.0}, envelope {ms.EnvxError:P1} (real: {score.KeyCents:+0.0}, {score.EnvxError:P1})");
            }
            entry["deliberate_bugs"] = caught;
            Console.WriteLine("   deliberate bugs: " + string.Join("; ", caught.Select(kv => $"{kv.Key}: {kv.Value}")));
            entry["_note"] = note;
            entry["_next"] = nextOn;
            entry["_file"] = bytes;
            rips.Add(entry);
        }

        if (args.Contains("--zones"))
        {
            var facts = ZoneSuggest.FactsOf(run.Snap);
            foreach (int srcn in pick)
            {
                var plan = ZoneSuggest.Suggest(srcn, notes, facts);
                if (!plan.Zoned) { Console.WriteLine($"#{srcn}: zones: one sample (nothing played with it as one instrument)"); continue; }
                var f = facts(srcn);
                if (f == null) continue;
                string name = SnesRip.Name(run.Name, f) + " (zones)";
                var d = SnesRip.MakePreset(run.Snap, f, name, run.Name, "", 0, run.Frames, stats.WindowSeconds, out string? problem);
                problem ??= d == null ? "no preset" : ZoneSuggest.Build(d, plan, facts);
                t.Expect(problem == null, $"#{srcn}: the zoned rip ({plan.Text}) failed: {problem}");
                if (problem != null || d == null) continue;
                var (added, _) = AddWithDup(store, d, dupMode, srcn, name, duplicates);
                t.Expect(added.Ok, $"#{srcn}: the library refused the zoned rip: {added.Message}");
                var bytes = PresetFile.TryWrite(d, out _)!;
                var back = PresetFile.Read(bytes).Data;
                var zp = back == null ? null : PresetPlayable.Build(back, out _);
                t.Expect(zp?.Zones != null && zp.Zones.Zones.Length == plan.Spans.Count, $"#{srcn}: the zoned rip does not play as {plan.Spans.Count} zones");
                if (zp?.Zones == null) continue;
                int land = 0, total = 0; double worst = 0;
                foreach (var n in notes.Where(n => !n.Recipe.Held && n.Recipe.Pitch > 0 && plan.Spans.Any(s => s.Srcn == n.Recipe.Srcn) && (n.Recipe.Srcn == srcn || notes.Any(m => m.Voice == n.Voice && m.Recipe.Srcn == srcn))))
                {
                    double key = facts(n.Recipe.Srcn)!.KeyOf(n.Recipe.Pitch);
                    int k = (int)Math.Round(key);
                    if (k is < 0 or > 127) continue;
                    var z = zp.Zones.Zones[zp.Zones.Pick(k)];
                    total++;
                    if (z.Srcn != n.Recipe.Srcn) continue;
                    land++;
                    worst = Math.Max(worst, Math.Abs(1200 * Math.Log2(z.RootPitch * Math.Pow(2, (key - 60) / 12) / n.Recipe.Pitch)));
                }
                t.Expect(land == total, $"#{srcn}: {total - land} of {total} game notes land in another sample's zone ({plan.Text})");
                t.Expect(worst <= 5, $"#{srcn}: a zone plays a game note {worst:0.0} cents from the game's pitch register");
                Console.WriteLine($"#{srcn}: zones {plan.Text}: {land}/{total} game notes in their own zone, worst pitch {worst:0.0} cents -> \"{name}\"");
                zoned.Add(new() { ["srcn"] = srcn, ["name"] = name, ["zones"] = plan.Text, ["notes_in_own_zone"] = land, ["notes"] = total, ["worst_cents"] = Math.Round(worst, 2), ["id"] = added.Id });
            }
        }

        if (O("--dll") is { } dll && rips.Count > 0)
        {
            var suite = new SelfTest(dll);
            suite.RipDll(t, path, frames, rips, muted, outDir, pad);
        }

        foreach (var w in t.Warnings) Console.WriteLine("WARN: " + w);
        foreach (var f in t.Failures) Console.WriteLine("FAIL: " + f);
        // nothing ripped (the game keyed no sample in the window: a silent intro, a game waiting for a button) is NOT a pass: it proved nothing
        bool nothing = t.Failures.Count == 0 && rips.Count == 0;
        Console.WriteLine(nothing ? "rip: NOT RUN (no sample was ripped: the game keyed none in the listening window; try more --frames)" : t.Failures.Count == 0 ? $"rip: PASS ({rips.Count} instruments, {t.Warnings.Count} warnings)" : $"rip: {t.Failures.Count} FAILED");
        report["game"] = Path.GetFileName(path);
        report["frames"] = frames;
        report["listened"] = stats.ToString();
        report["library"] = outDir;
        report["duplicates"] = duplicates;
        report["zoned"] = zoned;
        if (duplicates.Count > 0) Console.WriteLine($"duplicates: {duplicates.Count} ({string.Join("; ", duplicates.Select(x => $"#{x["srcn"]} {x["kind"]} of \"{x["existing"]}\": {x["action"]}"))})");
        report["rips"] = rips.Select(r => r.Where(kv => !kv.Key.StartsWith('_')).ToDictionary(kv => kv.Key, kv => kv.Value)).ToList();
        report["failures"] = t.Failures;
        report["warnings"] = t.Warnings;
        report["info"] = t.Info;
        if (O("--json") is { } jp) File.WriteAllText(jp, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals }));
        return nothing ? 2 : t.Failures.Count == 0 ? 0 : 1;
    }

    /// <summary>Adds a rip under the duplicate rule (--dup): returns what the library holds for it and whether that is a reused VARIANT (another sound than the rip's).</summary>
    private static (StoreResult Added, bool ReusedVariant) AddWithDup(PresetStore store, PresetData d, string dupMode, int srcn, string name, List<Dictionary<string, object?>> duplicates)
    {
        store.Refresh(force: true);
        var (same, variant) = LibraryDup.Find(store.Entries, d);
        var have = same ?? variant;
        if (have == null) return (store.Add(d), false);
        string kind = same != null ? "same" : "variant";
        StoreResult r;
        if (dupMode == "variant") { LibraryDup.MarkVariant(d); r = store.Add(d); }
        else r = new StoreResult(true, "already in the library", have.Id);
        duplicates.Add(new() { ["srcn"] = srcn, ["name"] = name, ["kind"] = kind, ["existing"] = have.Name, ["existing_id"] = have.Id, ["action"] = dupMode == "variant" ? "saved as a new variant" : "used the existing one" });
        return (r, dupMode == "use" && same == null);
    }

    /// <summary>True when two presets play FL key <paramref name="key"/> (the game note's length, then its release) to the same samples (within 1e-6): a deliberate bug that changes nothing audible.</summary>
    private static bool SameAtKey(PresetPlayable a, PresetPlayable b, double key, SpcRecipes.SpcNote note)
    {
        int len = (int)Math.Min(note.End - note.Start, 64000);
        var (x, _) = RenderPreset(a, (Math.Round(key) - 60) * 100.0, len, 3200, note.Recipe);
        var (y, _) = RenderPreset(b, (Math.Round(key) - 60) * 100.0, len, 3200, note.Recipe);
        for (int i = 0; i < x.Length; i++) if (Math.Abs(x[i] - y[i]) > 1e-6) return false;
        return true;
    }

    /// <summary>True when the note's voice was silent (ENVX 0) for the 0.2 s before it in the run: an echoed note then carries no echo of the voice's previous notes.</summary>
    private static bool QuietBefore(SnesRun run, SpcRecipes.SpcNote n)
    {
        var ev = run.Envx[n.Voice];
        int a = (int)n.Start;
        if (a < 6400 || a > ev.Length) return false;
        for (int i = a - 6400; i < a; i++) if (ev[i] != 0) return false;
        return true;
    }

    /// <summary>How long (S-DSP samples, at most 64000) the game's note really sounds: a driver that ends its notes with GAIN 0 (a software key-off, Cybernator's) leaves the voice keyed but silent until its
    /// next key-on, and comparing that silence (or its echo) with a held preset note measures nothing; the note is cut where the game's ENVX falls back to 0 after the attack (when that leaves 0.1 s or more).</summary>
    private static int SoundingLength(SnesRun solo, SpcRecipes.SpcNote note)
    {
        int len = (int)Math.Min(note.End - note.Start, 64000);
        var ev = solo.Envx[note.Voice];
        int a0 = (int)note.Start, i = 0;
        while (i < len && i < 256 && a0 + i < ev.Length && ev[a0 + i] == 0) i++;          // (the key-on's few samples of delay)
        while (i < len && a0 + i < ev.Length && ev[a0 + i] != 0) i++;
        return i >= 3200 && i < len ? i : len;
    }

    /// <summary>Plays the game's note on the preset (at the game's exact pitch, and at the nearest FL key) and compares it with the game's own playback of it (<paramref name="solo"/>: the run with only its voice heard).</summary>
    private static RipNoteScore CompareNote(SpcSnapshot snap, PresetPlayable play, SnesRipFacts f, SpcRecipes.SpcNote note, SnesRun solo, long nextOn, out string detail, double? forceKey = null)
    {
        int len = SoundingLength(solo, note);
        int tail = (int)Math.Clamp(Math.Min(6400, nextOn - note.Start - len - 16), 0, 6400);          // the release, up to the voice's next key-on
        if (note.End - note.Start > 64000) tail = 0;                                                    // (a note longer than the 2 s compared is still held by the game there: no release to compare)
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
        if (forceKey is double ak) keyNote = ak;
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
        // the attack: the same over the note's first 0.1 s alone (an averaged 2 s note hides a 25 ms attack that is not the game's)
        int na = Math.Min(n, 3200);
        double att = 0;
        for (int i = 0; i < na; i++) att += Math.Abs(genv[i] - exEnv[i]);
        att = na == 0 ? 1 : att / na / 127.0;
        // the level shape (10 ms windows, each side normalised to its loudest)
        double lvl = LevelShapeError(game, ex, 320);
        bool swEnv = note.Recipe.Count(SpcEv.Gain) + note.Recipe.Count(SpcEv.Adsr1) + note.Recipe.Count(SpcEv.Adsr2) > 0, swVol = note.Recipe.Count(SpcEv.VolL) + note.Recipe.Count(SpcEv.VolR) > 0;
        detail = $"exact pitch {exCents:+0.0;-0.0} cents (spectral similarity {spec:0.000}, waveform {wave:0.000}); at FL key {BrokenNes2.Record.RecRoot.NoteName(key)} {keyCents:+0.0;-0.0} cents; game {gameHz:0.0} Hz, preset at that key {presetHz:0.0} Hz; "
            + $"envelope (ENVX) off by {err:P1}{(swEnv ? " (the driver rewrote it while the note sounded)" : "")}, level shape off by {lvl:P1}{(swVol ? " (the driver changed the volume while it sounded)" : "")}";
        return new RipNoteScore(Math.Round(exCents, 2), Math.Round(keyCents, 2), Math.Round(gameHz, 2), Math.Round(presetHz, 2), key, Math.Round(err, 4), Math.Round(lvl, 4), Math.Round(spec, 4), Math.Round(wave, 4), swEnv, swVol, Math.Round(att, 4));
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

    /// <summary>Why an S-DSP envelope (ADSR1, ADSR2, GAIN) is silent after a key-on, or null when it sounds: ADSR off with a direct GAIN of 0 (the "00 00 00" glitch slots), a decreasing GAIN curve
    /// (it starts from 0 at key-on and can only stay there), an increasing curve with rate 0 (never moves), or a direct level under 1/64 of full.</summary>
    internal static string? SilentEnvelope(int adsr1, int adsr2, int gain)
    {
        if ((adsr1 & 0x80) != 0) return null;                              // ADSR: the attack always rises (rate 0 takes 4 s, still a sound)
        if ((gain & 0x80) == 0) return (gain & 0x7F) == 0 ? "GAIN direct level 0" : (gain & 0x7F) < 2 ? $"GAIN direct level {gain & 0x7F}/127" : null;
        int curve = gain >> 5 & 3, rate = gain & 31;
        if (curve < 2) return "a decreasing GAIN curve from silence";
        return rate == 0 ? "an increasing GAIN curve with rate 0 (never rises)" : null;
    }
}
