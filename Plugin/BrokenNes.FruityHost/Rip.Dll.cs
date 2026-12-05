// SNES instrument management (2026-12-03): the plugin DLL's half of `rip` (Rip.Checks.cs). A ripped preset reopened in a fresh FL instance plays the game's note; the instance's project state reopens in ANOTHER new instance
// with the same sound; and the plugin's own rip (the game run in the DLL, Instrument Runaway on, hook 1200 = the Runaway tree's "Save as preset") decides what the headless rip decided.
using BrokenNes.SynthHost;
using BrokenNes2;
using BrokenNes2.Instruments;
using BrokenNes2.Presets;

namespace BrokenNes.FruityHost;

public sealed unsafe partial class SelfTest
{
    private const int HkRip = 1200, HkRipText = 1201, HkRipId = 1202, HkRipTune = 1203, HkRipRoot = 1204, HkRipEnv = 1205, HkRipMutant = 1206, HkRipUses = 1207, HkRipUseCount = 1208;
    private const int ConsoleSnes = 2;

    private void RipDll(T t, string romPath, int frames, List<Dictionary<string, object?>> rips, Dictionary<int, SnesRun> muted, string outDir, Func<int, int>? pad = null)
    {
        // ---- 1. reopened in a fresh instance (a Presets chip, no ROM): the game's note, through the host's mixer
        foreach (var r in rips)
        {
            if (r.GetValueOrDefault("_file") is not byte[] file || r.GetValueOrDefault("_note") is not SpcRecipes.SpcNote note) continue;
            int srcn = (int)r["srcn"]!;
            var data = PresetFile.Read(file).Data!;
            var play = PresetPlayable.Build(data, out _)!;
            int tune = play.Instrument.Get("tune.cents");
            double exactKey = 60 + (1200 * Math.Log2(note.Recipe.Pitch / 4096.0) - tune) / 100.0;
            var solo = muted[note.Voice];
            int len = SoundingLength(solo, note);
            double seconds = len / 32000.0;
            float[] a1, a2;
            byte[] state;
            int start;
            using (var p = NewOn(3, ConsoleSnes, 32000))
            {
                int lr = PLoad(p, file, out string text);
                t.Expect(lr == 0 && p.Test(HkPMode) == 1 && p.Test(HkPState) == 1, $"dll #{srcn}: the ripped preset did not load into a fresh instance: {lr} '{text}'");
                if (lr != 0) continue;
                var m = new Mixer { SampleRate = 32000 };
                a1 = Mono(m.Run(p, One(exactKey, 0, seconds, 0.9)));
                start = m.Log[0].StartSample;
                state = p.SaveState();
            }
            using (var q = lib.Create())
            {
                q.Dispatcher(BrokenNes.Fruity.Fpd.SetSampleRate, 0, 32000);
                q.LoadState(state);
                t.Expect(q.Test(HkPState) == 1, $"dll #{srcn}: the project state did not bring the preset into another new instance");
                var m2 = new Mixer { SampleRate = 32000 };
                a2 = Mono(m2.Run(q, One(exactKey, 0, seconds, 0.9)));
            }
            var game = solo.Pcm[(int)note.Start..(int)Math.Min(solo.Pcm.Length, note.Start + len)];
            int s0 = Math.Max(800, len / 5), s1 = Math.Max(s0 + 2048, (int)(len * 0.9));
            var dllNote = a1.Length > start + s1 ? a1[(start + s0)..(start + s1)] : a1;
            var (cents, sim) = SpectralShift(game[s0..Math.Min(s1, game.Length)], dllNote, 32000);
            double lvl = LevelShapeError(game, a1[start..Math.Min(a1.Length, start + len)], 320);
            double diff = 0;
            for (int i = 0; i < Math.Min(a1.Length, a2.Length); i++) diff = Math.Max(diff, Math.Abs(a1[i] - a2[i]));
            // the DLL must sound like the headless rip did against the same game note (a bent or drum note is compared for information there: the same here)
            var hs = r.GetValueOrDefault("compare") as RipNoteScore;
            bool plain = r.GetValueOrDefault("game_note_bent") is false && r.GetValueOrDefault("drum") is false && r.GetValueOrDefault("spectral_for_information") is false;
            if (plain) t.Expect(Math.Abs(cents) <= 5 && sim >= 0.95, $"dll #{srcn}: reopened in a fresh instance, the game's note plays {cents:+0.0;-0.0} cents off (similarity {sim:0.000})");
            bool bentNote = r.GetValueOrDefault("game_note_bent") is true;          // (against a bent game note the spectrum is information only: a few samples' start offset moves it; the cents still agree)
            if (hs != null) t.Expect(Math.Abs(cents - hs.ExactCents) <= 1 && (bentNote || Math.Abs(sim - hs.Spectral) <= 0.03), $"dll #{srcn}: reopened in a fresh instance it sounds unlike the headless rip ({cents:+0.0;-0.0} cents, similarity {sim:0.000}; headless {hs.ExactCents:+0.0;-0.0}, {hs.Spectral:0.000})");
            t.Expect(a1.Length == a2.Length && diff < 1e-5, $"dll #{srcn}: the project reopened in another instance sounds different (max difference {diff:0.000000})");
            r["dll_reload"] = new Dictionary<string, object> { ["cents"] = Math.Round(cents, 2), ["similarity"] = Math.Round(sim, 4), ["level_shape_error"] = Math.Round(lvl, 4), ["project_reopen_max_diff"] = diff };
            Console.WriteLine($"   dll #{srcn}: fresh instance plays the game's note {cents:+0.0;-0.0} cents off (similarity {sim:0.000}, level shape {lvl:P1}); the project reopened elsewhere: max difference {diff:0.0000000}");
        }

        // ---- 2. the plugin's own rip: the game in the DLL, Instrument Runaway, the tree's Save as preset (hook 1200), into a second scratch library
        string dllLib = outDir.TrimEnd('/', '\\') + "_dll";
        Directory.CreateDirectory(dllLib);
        string? before = Environment.GetEnvironmentVariable("BROKENNES_PRESETS_DIR");
        Environment.SetEnvironmentVariable("BROKENNES_PRESETS_DIR", dllLib);
        using (var h = lib.Create()) h.Test(120, 0, 1);              // (the editor does not run the games: the test counts frames)
        try
        {
            using var g = SegaGame(romPath, ConsoleSnes, "SNES", 32000);
            if (pad == null) { for (int done = 0; done < frames; done += 300) g.Test(HkRun, 0, Math.Min(300, frames - done)); }
            else
            {
                // the same scripted play as the headless run: the pad is set at each frame where the script changes it (hook 44), the frames between run in one go
                int done = 0;
                while (done < frames)
                {
                    int bits = pad(done), next = done + 1;
                    while (next < frames && pad(next) == bits && next - done < 300) next++;
                    g.Test(44, 0, bits); g.Test(HkRun, 0, next - done); done = next;
                }
                g.Test(44, 0, 0);
            }
            g.Test(HkRunaway, 0, 1);
            t.Expect(g.Test(48) == 1, "dll rip: the SNES game did not enter Instrument Runaway");
            t.Expect(g.Test(HkRipUseCount) > 0, $"dll rip: the frozen game has no key-on summary ({g.Test(HkRipUseCount)})");
            foreach (var r in rips)
            {
                int srcn = (int)r["srcn"]!;
                long rr = g.Test(HkRip, 0, srcn);
                string text = DllText(g, HkRipText), id = DllText(g, HkRipId);
                t.Expect(rr == 0 && id.Length > 0, $"dll rip #{srcn}: refused: {text}");
                if (rr != 0) continue;
                long root = g.Test(HkRipRoot), env = g.Test(HkRipEnv), tune = g.Test(HkRipTune);
                int wantTune = (int)r["tune_cents"]!;
                string wantEnv = (string)r["envelope"]!;
                string gotEnv = $"{env >> 16 & 0xFF:X2} {env >> 8 & 0xFF:X2} {env & 0xFF:X2}";
                t.Expect(Math.Abs(tune - wantTune) <= 2 && gotEnv == wantEnv, $"dll rip #{srcn}: the plugin's rip has tuning {tune} and envelope {gotEnv}, the headless rip {wantTune} and {wantEnv}");
                var file = Path.Combine(dllLib, id.Replace('/', Path.DirectorySeparatorChar));
                var back = File.Exists(file) ? PresetFile.Read(File.ReadAllBytes(file)) : new PresetRead(null, "no file");
                t.Expect(back.Ok && back.Data!.Rip != null && back.Data.Rip.BrrSha1[0] == (string)r["brr_sha1"]!, $"dll rip #{srcn}: the library file {id} is not the same sample: {back.Problem}");
                // centred (2026-12-03): the plugin's rip has equal weights at the louder side's level, the game's balance in the rip details, as the headless rip
                if (back.Ok && back.Data!.Rip != null && r.GetValueOrDefault("_game_balance") is ValueTuple<int, int> gb && InstrumentCodec.Unpack(back.Data.Instrument, out _) is { } bi)
                {
                    int louder = Math.Min(127, Math.Max(Math.Abs(gb.Item1), Math.Abs(gb.Item2)));
                    t.Expect(bi.Get("vol.l") == louder && bi.Get("vol.r") == louder && back.Data.Rip.GameVol is [var gl, var gr] && (gl, gr) == gb,
                        $"dll rip #{srcn}: the plugin's rip has balance {bi.Get("vol.l")}/{bi.Get("vol.r")} and game balance [{string.Join(", ", back.Data.Rip.GameVol)}], expected {louder}/{louder} and {gb.Item1}/{gb.Item2}");
                }
                // a second Save as preset of the same row writes nothing new
                long again = g.Test(HkRip, 0, srcn);
                string text2 = DllText(g, HkRipText);
                t.Expect(again == 0 && text2.StartsWith("Already in the library", StringComparison.Ordinal) && DllText(g, HkRipId) == id, $"dll rip #{srcn}: ripping it twice was not caught as the same instrument: {text2}");
                r["dll_rip"] = new Dictionary<string, object> { ["id"] = id, ["tune_cents"] = tune, ["root_midi"] = root / 1000.0, ["envelope"] = gotEnv, ["message"] = text };
                Console.WriteLine($"   dll rip #{srcn}: {text}");
            }
            t.Expect(Directory.GetFiles(dllLib, "*.bn2preset", SearchOption.AllDirectories).Length == rips.Count, "dll rip: the second library does not hold exactly one file per ripped sample");
        }
        finally
        {
            Environment.SetEnvironmentVariable("BROKENNES_PRESETS_DIR", before);
            using var h = lib.Create(); h.Test(120, 0, 0);
        }
    }
}
