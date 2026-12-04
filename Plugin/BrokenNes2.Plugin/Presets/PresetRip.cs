// SNES instrument management, phase I1 (2026-12-03, docs/projects/snes-instrument-management.md sections 2 and 3): ripping a game's instrument with what the game was heard doing with it.
//
// A rip used to see one frozen moment: the envelope was the one of a DSP voice that happened to play the sample at the freeze (else an organ-like default), and the preset played the sample's $1000 rate at C5
// (an SMW note at 881 Hz came out as key 52.8, 28 semitones off). Now the rip also reads the LISTEN WINDOW: every key-on of the last 20 s the S-DSP write log saw (SpcRecipes.Notes over the same log Instrument
// Runaway already keeps: nothing new runs on the emulation side). From it, per sample (SRCN):
//   - the envelope: the most common (ADSR1, ADSR2, GAIN) of its key-ons, "used by N of M notes"; the freeze's voice only when the window has none; the organ default only when neither, said in words;
//   - the root: YIN on the decoded sample (RecRoot.Estimate), the cents from the game's own key-on pitches when they sit on a semitone grid (RecRoot.DriverOffset), and the octave kept so the game's notes
//     land on musical keys; a sample with no clear pitch is a drum (tuning 0, plays at C5 as before);
//   - a software GAIN ramp (a driver that writes direct GAIN values while the note sounds): kept as a one-zone NOTE version 6 preset whose IT-style nodes are the ramp, measured from the log;
//   - the weights and echo: the most common.
// The tuning is baked so FL key K plays concert pitch K (Record's rule, RecTranscribe): tune = 100 x (60 - root). Everything here is pure (no UI, no plugin, no clock): FruityHost's `rip-test` runs it on real games.
using System.Security.Cryptography;
using BrokenNes2.Instruments;
using BrokenNes2.Record;

namespace BrokenNes2.Presets;

/// <summary>A sample's identity for de-duplication (section 2.4): SHA-1 of its BRR bytes (to its end block) followed by the loop offset in bytes as a u16 (0xFFFF when it does not loop).</summary>
public static class PresetPrint
{
    public static string Of(ReadOnlySpan<byte> brr, int loopOffset)
    {
        var buf = new byte[brr.Length + 2];
        brr.CopyTo(buf);
        int lo = loopOffset < 0 || loopOffset >= brr.Length ? 0xFFFF : loopOffset;
        buf[^2] = (byte)lo; buf[^1] = (byte)(lo >> 8);
        return Convert.ToHexString(SHA1.HashData(buf)).ToLowerInvariant();
    }

    /// <summary>The fingerprints of a SNES preset's samples: its instrument's own sample, then each zone that brings its own bytes. Empty for other consoles or a preset that cannot be unpacked.</summary>
    public static string[] Samples(PresetData d)
    {
        if (d.Console != ConsoleId.Snes) return [];
        var inst = InstrumentCodec.Unpack(d.Instrument, out _);
        if (inst == null || inst.Blobs.Length == 0) return [];
        var brr = inst.Blobs[0].Data;
        var list = new List<string> { Of(brr, LoopOffset(brr, inst.Origin, inst.Get("loop.addr"))) };
        if (PresetNote.ZonesOf(d) is { } zs)
            foreach (var z in zs.Zones) if (z.Brr.Length > 0) list.Add(Of(z.Brr, LoopOffset(z.Brr, z.Origin, z.Loop)));
        return list.Distinct().ToArray();
    }

    /// <summary>The loop offset in bytes when the sample loops and the pointer lands on one of its blocks, else -1.</summary>
    public static int LoopOffset(ReadOnlySpan<byte> brr, int origin, int loopAddr)
    {
        if (brr.Length < 9 || (brr[^9] & 3) != 3) return -1;
        int off = loopAddr - origin;
        return off >= 0 && off < brr.Length && off % 9 == 0 ? off : -1;
    }

    /// <summary>What makes two presets with the same samples the same instrument (and not a variant): the envelope, the tuning, the weights and the note block. Two presets with an equal sample key and an equal
    /// sound key are duplicates; an equal sample key alone means variants.</summary>
    public static string SoundKey(PresetData d)
    {
        var inst = InstrumentCodec.Unpack(d.Instrument, out _);
        if (inst == null) return "";
        var parts = inst.Fields.Where(f => f.Id != "loop.addr").Select(f => f.Id + "=" + f.Value);
        string note = d.NoteVersion == PresetNote.SnesZoned ? Convert.ToHexString(SHA1.HashData(ZonesWithoutSamples(d))) : d.NoteVersion.ToString();
        return string.Join(",", parts) + "|" + note;
    }

    private static byte[] ZonesWithoutSamples(PresetData d)
    {
        if (PresetNote.ZonesOf(d) is not { } zs) return d.NoteBehaviour;
        foreach (var z in zs.Zones) z.Brr = [];
        return zs.Write();
    }
}

/// <summary>What a rip found and will do: the draft name, the root, the envelope and where it came from, the software ramp, in words for the dialog.</summary>
public sealed class RipPlan
{
    public int Srcn;
    public string Name = "", Game = "", Kind = "";
    public PresetRoot Root = new(60, 0, "none", 0);
    /// <summary>The tuning baked in (cents): FL key K plays concert pitch K.</summary>
    public int Tune;
    public byte Adsr1, Adsr2, Gain;
    public string EnvSource = "";
    public bool EnvFromRing, EnvDefault;
    public int EnvUses, Notes;
    public int WeightL = 127, WeightR = 127;
    public bool WeightsFromRing;
    public bool? Echo;
    /// <summary>The game's key-on pitch registers for this sample in the window (the median is what test 1 plays).</summary>
    public int[] Pitches = [];
    /// <summary>A software GAIN ramp the driver wrote, as a one-zone preset (NOTE version 6); null when there is none.</summary>
    public SnesZones? Ramp;
    public string RampNote = "";
    public double ListenSeconds;
    public bool Drum => Root.How == "none";
    public List<string> Lines = new();

    /// <summary>The key-on pitch register's FL key under this rip's tuning (fractional).</summary>
    public double KeyOf(int pitch) => pitch <= 0 ? 0 : 60 + (1200 * Math.Log2(pitch / 4096.0) - Tune) / 100.0;
}

public static class PresetRip
{
    public const double ListenSeconds = 20;
    /// <summary>A one-shot at most this long is a drum for naming (the Runaway tree's rule).</summary>
    public const int DrumMs = 400;
    /// <summary>The lowest and highest FL keys a game's played notes are expected on; an estimate that puts the median outside moves by octaves (YIN's classic failure is one octave).</summary>
    public const int LowKey = 24, HighKey = 108;

    /// <summary>Plans the rip of sample <paramref name="srcn"/> of <paramref name="snap"/>, with the notes the listen window heard (null or empty: nothing heard). <paramref name="treeName"/>: the Runaway tree's name for the
    /// sample (RNM1), the draft name when there is one. <paramref name="userRoot"/>: the dialog's root (FL key), overriding the estimate.</summary>
    public static RipPlan? Plan(SpcSnapshot snap, IReadOnlyList<SpcRecipes.SpcNote>? listen, int srcn, string game, string? treeName, double? userRoot, out string? problem)
    {
        problem = null;
        var info = snap.Instruments().FirstOrDefault(i => i.Slot == srcn);
        if (info.Blocks <= 0 || info.Start + info.Blocks * 9 > SpcSnapshot.AramSize) { problem = $"the sound memory has no sample in slot {srcn}"; return null; }
        var brr = snap.Aram.AsSpan(info.Start, info.Blocks * 9).ToArray();
        int loopOff = info.Loops ? PresetPrint.LoopOffset(brr, info.Start, info.Loop) : -1;
        var p = new RipPlan { Srcn = srcn, Game = PresetStore.GameTitle(game) };
        if (PresetMutants.On(PresetMutants.RipRingIgnored)) listen = null;
        var notes = (listen ?? []).Where(n => n.Recipe.Srcn == srcn && !n.Recipe.Held).ToList();
        p.Notes = notes.Count;
        p.ListenSeconds = ListenSeconds;
        p.Pitches = notes.Select(n => n.Recipe.Pitch).Where(x => x > 0).ToArray();

        // ---- envelope ----
        if (notes.Count > 0)
        {
            var g = notes.GroupBy(n => (n.Recipe.Adsr1, n.Recipe.Adsr2, n.Recipe.Gain)).OrderByDescending(x => x.Count()).ThenBy(x => x.Key.Adsr1).ThenBy(x => x.Key.Adsr2).ThenBy(x => x.Key.Gain).First();
            (p.Adsr1, p.Adsr2, p.Gain) = ((byte)g.Key.Adsr1, (byte)g.Key.Adsr2, (byte)g.Key.Gain);
            p.EnvUses = g.Count(); p.EnvFromRing = true;
            p.EnvSource = $"the game's own: used by {p.EnvUses} of the {notes.Count} note{(notes.Count == 1 ? "" : "s")} it played with this sample in the last {ListenSeconds:0} s";
            var w = notes.Select(n => Balance(n.Recipe.VolL, n.Recipe.VolR)).Where(b => b != (0, 0)).GroupBy(b => b).OrderByDescending(x => x.Count()).Select(x => x.Key).DefaultIfEmpty((127, 127)).First();
            (p.WeightL, p.WeightR) = w; p.WeightsFromRing = true;
            p.Echo = notes.Count(n => n.Recipe.Eon) * 2 > notes.Count;
        }
        else if (snap.TryGameEnvelope(srcn, out byte a1, out byte a2, out byte gg))
        {
            (p.Adsr1, p.Adsr2, p.Gain) = (a1, a2, gg);
            p.EnvSource = $"the game's voice that held this sample when it froze (the game did not key it in the last {ListenSeconds:0} s)";
        }
        else
        {
            (p.Adsr1, p.Adsr2, p.Gain) = (SnesInstruments.DefaultAdsr1, SnesInstruments.DefaultAdsr2, SnesInstruments.DefaultGain);
            p.EnvDefault = true;
            p.EnvSource = $"the game did not play this sample in the last {ListenSeconds:0} s: the envelope is a default (instant attack, held until key-off)";
        }

        // ---- root ----
        var est = RecRoot.Estimate(brr, loopOff);
        if (userRoot is { } ur)
        {
            p.Root = new PresetRoot(ur, 440 * Math.Pow(2, (ur - 69) / 12.0), "user", 1);
        }
        else if (!est.Found)
        {
            p.Root = new PresetRoot(60, 0, "none", 0);
            p.Lines.Add($"No clear pitch ({est.How}): kept as a drum, the sample plays at its own rate on C5.");
        }
        else
        {
            double root = est.Midi;
            // a looping sample repeats every loop length, so what it sounds is made of harmonics of 32 kHz / loop length: on a short loop the half-sample estimate can land between two
            // harmonics (Super Mario World's sample 2: 2556 Hz on a 48-sample loop whose harmonics are 2667 and 2000), which ripped it a semitone flat. Snap to the nearest harmonic.
            if (loopOff >= 0 && !PresetMutants.On(PresetMutants.RipLoopSnapIgnored))
            {
                int loopSamples = (brr.Length - loopOff) / 9 * 16;
                if (loopSamples >= 16)
                {
                    double fLoop = 32000.0 / loopSamples, snapped = Math.Max(1, Math.Round(est.Hz / fLoop)) * fLoop;
                    if (Math.Abs(1200 * Math.Log2(snapped / est.Hz)) >= 1)
                    {
                        root = 69 + 12 * Math.Log2(snapped / 440.0);
                        if (Math.Abs(1200 * Math.Log2(snapped / est.Hz)) >= 25) p.Lines.Add($"The pitch estimate {est.Hz:0.0} Hz was moved to {snapped:0.0} Hz, the nearest harmonic of the {loopSamples}-sample loop.");
                    }
                }
            }
            string how = "yin";
            double conf = est.Clarity;
            int tune0 = (int)Math.Round(100 * (60 - root));
            if (p.Pitches.Length >= 3)
            {
                var (dc, concentration) = RecRoot.DriverOffset(p.Pitches, tune0);
                // one or two distinct pitch registers always "concentrate": they say nothing about the driver's tuning (Super Mario World's sample 8, six notes on one register, was pulled 26 cents off its loop)
                if (p.Pitches.Distinct().Count() < 3) concentration = 0;
                if (concentration >= 0.8 && Math.Abs(dc) >= 1) { root -= dc / 100.0; how = "game-notes"; conf = Math.Min(1, conf * concentration + 0.05); }
                else if (concentration >= 0.8) how = "game-notes";
                // the octave: the game's notes should land on musical keys
                int shifted = 0;
                for (int i = 0; i < 4; i++)
                {
                    double med = Median(p.Pitches.Select(x => 60 + (1200 * Math.Log2(x / 4096.0) - 100 * (60 - root)) / 100.0));
                    if (med < LowKey) { root += 12; shifted++; } else if (med > HighKey) { root -= 12; shifted--; } else break;
                }
                if (shifted != 0) p.Lines.Add($"The sample's pitch estimate was moved {Math.Abs(shifted)} octave{(Math.Abs(shifted) == 1 ? "" : "s")} {(shifted > 0 ? "up" : "down")} so that the game's notes land on playable keys.");
            }
            if (PresetMutants.On(PresetMutants.RipRootOctaveOff)) root -= 12;
            p.Root = new PresetRoot(root, 440 * Math.Pow(2, (root - 69) / 12.0), how, Math.Clamp(conf, 0, 1));
        }
        p.Tune = p.Drum || PresetMutants.On(PresetMutants.RipTuneNotBaked) ? 0 : Math.Clamp((int)Math.Round(100 * (60 - p.Root.Midi)), -SnesOverlay.MaxTuneCents, SnesOverlay.MaxTuneCents);
        if (!p.Drum && Math.Abs(100 * (60 - p.Root.Midi)) > SnesOverlay.MaxTuneCents) p.Lines.Add($"The root is more than {SnesOverlay.MaxTuneCents / 1200} octaves from C5: the tuning is capped.");

        // ---- the software GAIN ramp ----
        if (!PresetMutants.On(PresetMutants.RipRampDropped)) p.Ramp = Ramp(notes, p, srcn, info.Start, info.Loop, out p.RampNote);
        if (p.RampNote.Length > 0) p.Lines.Add(p.RampNote);

        // ---- the name ----
        double ms = info.Blocks * 16 / 32.0;
        p.Kind = p.Drum || (!info.Loops && ms <= DrumMs) ? "drum" : p.Pitches.Length > 0 && Median(p.Pitches.Select(x => p.KeyOf(x))) < 48 || p.Root.Midi < 48 ? "bass" : info.Loops ? "lead" : "pluck";
        string note = p.Drum ? "" : " " + RecRoot.NoteName((int)Math.Round(p.Root.Midi));
        p.Name = !string.IsNullOrWhiteSpace(treeName) && !treeName.StartsWith("Sample ", StringComparison.Ordinal) ? treeName.Trim() : $"{(p.Game.Length > 0 ? p.Game : "SNES")} {p.Kind}{note}";
        if (p.Name.Length > PresetFile.MaxName) p.Name = p.Name[..PresetFile.MaxName].TrimEnd();
        return p;
    }

    private static double Median(IEnumerable<double> xs) { var l = xs.OrderBy(x => x).ToList(); return l.Count == 0 ? 0 : l[l.Count / 2]; }

    private static (int, int) Balance(int l, int r)
    {
        int m = Math.Max(Math.Abs(l), Math.Abs(r));
        return m == 0 ? (0, 0) : ((int)Math.Round(127.0 * l / m), (int)Math.Round(127.0 * r / m));
    }

    /// <summary>The direct GAIN level (0..127) the S-DSP holds for a GAIN byte in direct mode, else -1 (a hardware curve).</summary>
    private static int Direct(int gain) => (gain & 0x80) == 0 ? gain & 0x7F : -1;

    /// <summary>A driver that keys a sample in GAIN mode and then writes direct GAIN values while it sounds (a software fade) is kept as one zone whose envelope nodes are those writes (1 ms ticks, at most 25 nodes).</summary>
    private static SnesZones? Ramp(List<SpcRecipes.SpcNote> notes, RipPlan p, int srcn, int origin, int loop, out string note)
    {
        note = "";
        var ramped = notes.Where(n => (n.Recipe.Adsr1 & 0x80) == 0 && n.Recipe.Events.Count(e => e.Kind == SpcEv.Gain) >= 3).ToList();
        if (ramped.Count == 0) return null;
        var pick = ramped.OrderByDescending(n => n.Recipe.Events.Count(e => e.Kind == SpcEv.Gain)).ThenByDescending(n => n.Recipe.LengthSamples).First();
        var r = pick.Recipe;
        if (Direct(r.Gain) < 0 || r.Events.Any(e => e.Kind == SpcEv.Gain && Direct(e.Value) < 0 && (!r.KeyedOff || e.T < r.LengthSamples)))
        {
            note = "The driver ramps GAIN in hardware-curve mode while the note sounds: kept as its first value (a curve ramp is not measured yet).";
            return null;
        }
        // the level over time (1 ms ticks), a step at each write, up to the key-off (or the note's end)
        int endT = r.LengthSamples;
        var steps = new List<(int Tick, double Level)> { (0, Direct(r.Gain)) };
        foreach (var e in r.Events)
        {
            if (e.Kind != SpcEv.Gain || e.T >= endT) continue;
            int t = e.T / 32;
            if (t >= 65000) break;
            if (steps[^1].Tick == t) steps[^1] = (t, Direct(e.Value)); else steps.Add((t, Direct(e.Value)));
        }
        // to nodes: a step becomes a pair of nodes (the old level until one tick before, the new at the tick), then thinned to at most 24 by dropping the node whose removal changes the curve least
        var pts = new List<(int X, double Y)>();
        for (int i = 0; i < steps.Count; i++)
        {
            if (i > 0 && steps[i].Tick - 1 > pts[^1].X) pts.Add((steps[i].Tick - 1, steps[i - 1].Level));
            if (pts.Count > 0 && pts[^1].X == steps[i].Tick) pts[^1] = (steps[i].Tick, steps[i].Level); else pts.Add((steps[i].Tick, steps[i].Level));
        }
        while (pts.Count > SnesZones.MaxNodes - 1)
        {
            int best = 1; double err = double.MaxValue;
            for (int i = 1; i < pts.Count - 1; i++)
            {
                var (x0, y0) = pts[i - 1]; var (x1, y1) = pts[i]; var (x2, y2) = pts[i + 1];
                double yi = y0 + (y2 - y0) * (x1 - x0) / Math.Max(1.0, x2 - x0);
                double e = Math.Abs(yi - y1) * Math.Min(x2 - x0, 200);
                if (e < err) { err = e; best = i; }
            }
            pts.RemoveAt(best);
        }
        var z = new SnesZone
        {
            KeyLo = 0, KeyHi = 127, Srcn = srcn, RootPitch = Math.Clamp((int)Math.Round(4096 * Math.Pow(2, p.Tune / 1200.0)), 1, 0x3FFFFF), Vol = 64,
            EnvX = pts.Select(q => q.X).ToArray(), EnvY = pts.Select(q => (byte)EnvFor(q.Y)).ToArray(), Sus = pts.Count - 1,
            RelY = [64, 0], RelX = [0, 8], Origin = origin, Loop = loop,
        };
        note = $"The game fades this instrument in software (direct GAIN writes while the note sounds): its ramp is kept as the preset's envelope, {pts.Count} points over {pts[^1].X / 1000.0:0.00} s.";
        return new SnesZones { Mono = false, Curve = SnesZones.CurveLinear, VolL = Math.Clamp(p.WeightL / 2, -128, 127), VolR = Math.Clamp(p.WeightR / 2, -128, 127), TickMilliHz = 1_000_000, Zones = [z] };
    }

    /// <summary>The envelope value (0..64) whose SNESMOD GAIN at full volume is nearest the direct GAIN level <paramref name="level"/>.</summary>
    private static int EnvFor(double level)
    {
        int best = 0; double err = double.MaxValue;
        for (int e = 0; e <= 64; e++) { double d = Math.Abs(SnesZones.Gain(64, e) - level); if (d < err) { err = d; best = e; } }
        return best;
    }

    /// <summary>Applies a plan to a preset the Instruments tab made of the same sample: the envelope, the tuning and the weights go into the CLEAN instrument (what the game had), the user's own edits replay on top
    /// (so an envelope or tuning the user set wins); the header gets the root, the rip details and the name; a software ramp becomes the NOTE block (version 6), recipes move beside it (GRC1).</summary>
    public static string? Apply(PresetData d, RipPlan p, string romSha1, long frame, string aramAddr)
    {
        if (d.Console != ConsoleId.Snes || d.Kind != InstrumentKind.SnesSample) return "only a SNES sample can be ripped this way";
        var hist = InstrumentHistory.Deserialize(d.History, out string? why);
        if (hist == null) return "the history is " + why;
        var clean = hist.Clean.Clone();
        void Set(string id, int v) { var f = clean.Field(id)!; f.Value = f.Clamp(v); }
        Set("env.adsr", p.Adsr1 >> 7); Set("env.ar", p.Adsr1 & 15); Set("env.dr", p.Adsr1 >> 4 & 7);
        Set("env.sl", p.Adsr2 >> 5); Set("env.sr", p.Adsr2 & 31);
        Set("gain.mode", p.Gain >> 7); Set("gain.curve", p.Gain >> 5 & 3); Set("gain.rate", p.Gain & 31);
        Set("tune.cents", p.Tune);
        if (p.WeightsFromRing) { Set("vol.l", p.WeightL); Set("vol.r", p.WeightR); }
        if (p.Echo is { } echo) Set("mix.echo", echo ? 1 : 0);
        var h2 = new InstrumentHistory(clean);
        foreach (var op in hist.Operations.Take(hist.Cursor)) h2.Do(op);
        d.Clean = InstrumentCodec.Pack(h2.Clean);
        d.Instrument = InstrumentCodec.Pack(h2.Current);
        d.History = h2.Serialize();
        d.Name = p.Name;
        d.Root = p.Root;
        var tags = d.Tags.ToList();
        if (p.Drum && !tags.Contains("drum")) tags.Add("drum");
        if (!tags.Contains("rip")) tags.Add("rip");
        d.Tags = tags.Take(PresetFile.MaxTags).ToArray();
        if (p.Ramp != null) PresetNote.AttachZones(d, p.Ramp);
        d.Rip = new PresetRipInfo(PresetStore.GameTitle(d.SourceGame), romSha1, frame, [p.Srcn], [aramAddr], PresetPrint.Samples(d), "unknown", (int)Math.Round(p.ListenSeconds * 60));
        var lines = new List<string> { $"Root {RecRoot.NoteName(p.Root.Midi)} ({p.Root.How}){(p.Drum ? ", a drum" : $", tuning {p.Tune:+0;-0;0} cents so each key plays its own note")}.", "Envelope: " + p.EnvSource + "." };
        lines.AddRange(p.Lines);
        string notes = (d.Notes.Length > 0 ? d.Notes + " " : "") + string.Join(" ", lines);
        d.Notes = notes.Length > PresetFile.MaxNotes ? notes[..PresetFile.MaxNotes] : notes;
        return PresetFile.Validate(d);
    }
}
