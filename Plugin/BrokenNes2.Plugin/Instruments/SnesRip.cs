// SNES instrument management (2026-12-03, docs/projects/snes-instrument-management.md sections 2-3): a rip of one of a running game's samples that sounds like the game played it.
//
// Instrument Runaway's frozen copy holds the sample and, at best, the envelope of a voice that happened to play it at the freeze. A rip now also reads what the game's sound driver was heard DOING in the listening window
// (SpcRecipes.Notes over the S-DSP write log, the same one the game voices come from): every key-on of the sample with its pitch register, envelope, volumes and flags. From that:
//   - the envelope is the one the game keyed the sample with most often (Record's rule), and the rip says how many of the notes used it; the organ-like default only when the game never played the sample in the window, said in words;
//   - the root: the sample's own period (RecRoot.Estimate, YIN over the decoded BRR) gives the octave, the game's key-on pitches give the cents (RecRoot.DriverOffset: a driver keys an instrument's notes at one fraction of a
//     semitone); the preset's tuning is set so FL's key k sounds MIDI note k (as Record already does). A drum or noise has no root: C5 = $1000 as before;
//   - the volume weights (the game's most common left / right balance), echo and noise as the game mostly used them;
//   - the name: "<game> <kind> #<sample> <note>", never "Sample N".
// Pure code (no UI, no plugin): linked into FruityHost, which rips real games headless with it (`rip`).
using System.Security.Cryptography;
using BrokenNes2.Presets;
using BrokenNes2.Record;

namespace BrokenNes2.Instruments;

/// <summary>What the game was heard doing with one sample in the listening window: its key-ons' pitch registers, envelopes, balances and flags.</summary>
public sealed class SrcnUse
{
    public const int MaxPitches = 512;
    public int Srcn;
    /// <summary>Notes keyed on with this sample (all of them, even past <see cref="MaxPitches"/>).</summary>
    public int Notes;
    public readonly List<int> Pitches = new();
    /// <summary>(ADSR1 &lt;&lt; 16 | ADSR2 &lt;&lt; 8 | GAIN) -> notes keyed with it.</summary>
    public readonly Dictionary<int, int> Envelopes = new();
    /// <summary>(left + 128) &lt;&lt; 8 | (right + 128) as weights of 127 for the louder side -> notes.</summary>
    public readonly Dictionary<int, int> Balances = new();
    public int Echo, Noise, Pmod;
    /// <summary>Notes during which the driver rewrote the GAIN / ADSR registers (a software envelope: kept only as the game voices, not by a plain preset).</summary>
    public int SoftwareEnvelope;
    /// <summary>Notes the driver changed the volume of while they sounded (a software fade).</summary>
    public int SoftwareVolume;
    public double LongestSeconds;
}

/// <summary>Everything a rip decided about one sample, with the reasons in words.</summary>
public sealed record SnesRipFacts(
    int Srcn, int Origin, int LoopAddr, int LoopOffset, byte[] Brr,
    RootEstimate Yin, double RootMidi, string RootHow, double RootConfidence, int TuneCents, double DriverCents, double DriverConcentration,
    byte Adsr1, byte Adsr2, byte Gain, string EnvelopeSource, int EnvelopeUses,
    int Notes, int WeightL, int WeightR, bool Echo, bool Noise, double PlayedLo, double PlayedHi, string BrrSha1, string Identity, bool Drum)
{
    public bool HasRoot => !double.IsNaN(RootMidi);
    public string RootText => HasRoot ? $"root {RecRoot.NoteName(RootMidi)} ({RootHow})" : "no pitch (keyed: C5 plays the sample at its own rate)";
}

public static class SnesRip
{
    /// <summary>A key-on summary per sample from the notes of the listening window (<see cref="SpcRecipes.Notes"/>).</summary>
    public static Dictionary<int, SrcnUse> Summarise(IEnumerable<SpcRecipes.SpcNote> notes)
    {
        var d = new Dictionary<int, SrcnUse>();
        foreach (var n in notes)
        {
            var r = n.Recipe;
            if (r.Held) continue;                                     // (a voice already sounding when listening began: no key-on to learn from)
            if (!d.TryGetValue(r.Srcn, out var u)) d[r.Srcn] = u = new SrcnUse { Srcn = r.Srcn };
            Add(u, r, 1);
        }
        return d;
    }

    /// <summary>The same summary from the game voices alone (a project reopened in Runaway keeps its recipes, not the notes): each recipe counts its uses at its one key-on pitch.</summary>
    public static Dictionary<int, SrcnUse> FromRecipes(IEnumerable<SpcRecipe> recipes)
    {
        var d = new Dictionary<int, SrcnUse>();
        foreach (var r in recipes)
        {
            if (r.Held) continue;
            if (!d.TryGetValue(r.Srcn, out var u)) d[r.Srcn] = u = new SrcnUse { Srcn = r.Srcn };
            Add(u, r, Math.Max(1, r.Uses));
        }
        return d;
    }

    private static void Add(SrcnUse u, SpcRecipe r, int times)
    {
        u.Notes += times;
        for (int k = 0; k < times && u.Pitches.Count < SrcnUse.MaxPitches; k++) u.Pitches.Add(r.Pitch);
        int env = r.Adsr1 << 16 | r.Adsr2 << 8 | r.Gain;
        u.Envelopes[env] = u.Envelopes.GetValueOrDefault(env) + times;
        var (l, rr) = Balance(r.VolL, r.VolR);
        if ((l, rr) != (0, 0)) { int b = (l + 128) << 8 | (rr + 128); u.Balances[b] = u.Balances.GetValueOrDefault(b) + times; }
        if (r.Eon) u.Echo += times;
        if (r.Non) u.Noise += times;
        if (r.Pmon) u.Pmod += times;
        if (r.Count(SpcEv.Gain) + r.Count(SpcEv.Adsr1) + r.Count(SpcEv.Adsr2) > 0) u.SoftwareEnvelope += times;
        if (r.Count(SpcEv.VolL) + r.Count(SpcEv.VolR) > 0) u.SoftwareVolume += times;
        u.LongestSeconds = Math.Max(u.LongestSeconds, r.Seconds);
    }

    /// <summary>The left / right balance of a key-on as weights of 127 for the louder side (signs kept), as Record's.</summary>
    public static (int L, int R) Balance(int l, int r)
    {
        int m = Math.Max(Math.Abs(l), Math.Abs(r));
        if (m == 0) return (0, 0);
        return ((int)Math.Round(127.0 * l / m), (int)Math.Round(127.0 * r / m));
    }

    /// <summary>Test-only deliberate bugs (zero is the real code).</summary>
    public static int Mutant;
    public const int MutantIgnoresGame = 1, MutantRootOctaveOff = 2, MutantTuneNotBaked = 3, MutantDriverCentsIgnored = 4;

    /// <summary>Decides the rip of sample <paramref name="srcn"/> of the frozen copy: its bytes, root, tuning, envelope, balance and flags. <paramref name="use"/> is what the game was heard doing with it (null: nothing heard).
    /// Null with the reason when the copy has no well-formed sample in that slot.</summary>
    public static SnesRipFacts? Analyse(SpcSnapshot snap, int srcn, SrcnUse? use, out string? problem)
    {
        problem = null;
        if (snap.SampleAt(srcn) is not { } info || info.Blocks <= 0) { problem = $"the game's sample directory has no sample in slot {srcn}"; return null; }
        int start = info.Start, len = Math.Min(info.Blocks * 9, SpcSnapshot.AramSize - start);
        var brr = snap.Aram.AsSpan(start, len).ToArray();
        int loopOff = info.Loops ? info.Loop - start : -1;
        if (loopOff < 0 || loopOff % 9 != 0 || loopOff >= brr.Length) loopOff = -1;
        if (Mutant == MutantIgnoresGame) use = null;
        bool heard = use != null && use.Notes > 0;

        // the envelope: the game's most common for this sample, else a voice playing it at the freeze, else the default (said in words)
        byte a1, a2, g; string envSource; int envUses = 0;
        if (heard)
        {
            var top = use!.Envelopes.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First();
            a1 = (byte)(top.Key >> 16); a2 = (byte)(top.Key >> 8); g = (byte)top.Key; envUses = top.Value;
            envSource = $"the game's, used by {top.Value} of its {use.Notes} notes of this sample" + (use.Envelopes.Count > 1 ? $" ({use.Envelopes.Count - 1} other envelope{(use.Envelopes.Count == 2 ? "" : "s")} heard)" : "")
                + (use.SoftwareEnvelope > 0 ? $"; the driver changed the envelope while {use.SoftwareEnvelope} notes sounded (kept in the game voices only)" : "");
        }
        else if (Mutant != MutantIgnoresGame && snap.TryGameEnvelope(srcn, out a1, out a2, out g)) envSource = "the game's, from the voice playing it when the game froze (the game keyed no note of this sample while it was listened to)";
        else { a1 = SnesInstruments.DefaultAdsr1; a2 = SnesInstruments.DefaultAdsr2; g = SnesInstruments.DefaultGain; envSource = "a default (the game did not play this sample while it was listened to: instant attack, held until the key is released)"; }

        bool noise = heard && use!.Noise * 2 > use.Notes;
        bool echo = heard ? use!.Echo * 2 > use.Notes : snap.Dsp[0x4D] != 0;
        int wl = 127, wr = 127;
        if (heard && use!.Balances.Count > 0) { int b = use.Balances.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First().Key; wl = (b >> 8) - 128; wr = (b & 0xFF) - 128; }

        // the root: the sample's period for the octave, the game's notes for the cents
        var yin = noise ? new RootEstimate(0, 0, "a noise instrument") : RecRoot.Estimate(brr, loopOff);
        // a sample the game played as a melody (several notes across more than a few semitones) is an instrument even when its waveform's period is not clean (a sub-octave, a chorus in the loop: Cybernator's lead):
        // the period is taken at a looser clarity, as the game's own sound measures (YIN on the game's output accepts up to 0.5), rather than leaving FL's keys unrelated to the notes
        bool weak = false;
        if (!noise && !yin.Found && Mutant != MutantIgnoresGame && Melodic(use))
        {
            var loose = RecRoot.Estimate(brr, loopOff, LooseClear);
            if (loose.Found) { yin = loose; weak = true; }
        }
        bool locked = false;
        if (yin.Found && loopOff >= 0 && LoopLocked(brr, loopOff, yin.Hz) is double lockedHz) { yin = new RootEstimate(lockedHz, yin.Clarity, yin.How + ", locked to the loop"); locked = true; }
        double rootMidi = double.NaN; string how = "none"; double conf = 0, dc = 0, conc = 0; int tune = 0;
        bool drum = noise || !yin.Found;
        if (yin.Found)
        {
            double m = yin.Midi;
            if (Mutant == MutantRootOctaveOff) m -= 12;
            tune = (int)Math.Round(100 * (60 - m));
            how = (weak ? "yin-weak" : "yin") + (locked ? "+loop" : ""); conf = yin.Clarity;
            if (heard && use!.Pitches.Count > 0)
            {
                (dc, conc) = RecRoot.DriverOffset(use.Pitches, tune);
                if (conc >= 0.8 && Math.Abs(dc) >= 1 && Mutant != MutantDriverCentsIgnored) { tune += (int)Math.Round(dc); how = (weak ? "yin-weak" : "yin") + (locked ? "+loop" : "") + "+game-notes"; }
            }
            tune = Math.Clamp(tune, -SnesOverlay.MaxTuneCents, SnesOverlay.MaxTuneCents);
            rootMidi = 60 - tune / 100.0;
            if (Mutant == MutantTuneNotBaked) tune = 0;
        }
        double lo = double.NaN, hi = double.NaN;
        if (heard && use!.Pitches.Count > 0)
        {
            double baseNote = double.IsNaN(rootMidi) ? 60 : rootMidi;
            var played = use.Pitches.Where(p => p > 0).Select(p => baseNote + 12 * Math.Log2(p / 4096.0)).ToList();
            if (played.Count > 0) { lo = played.Min(); hi = played.Max(); }
        }
        string sha = Sha1Hex(brr);
        int loopRaw = info.Loop - start;                                   // (the identity reads the directory's loop pointer as IdentityOf does, whether the end block loops or not)
        if (loopRaw < 0 || loopRaw % 9 != 0 || loopRaw >= brr.Length) loopRaw = -1;
        string ident = Identity(brr, loopRaw, a1, a2, g, tune);
        return new SnesRipFacts(srcn, start, info.Loop, loopOff, brr, yin, rootMidi, how, conf, tune, dc, conc, a1, a2, g, envSource, envUses, heard ? use!.Notes : 0, wl, wr, echo, noise, lo, hi, sha, ident, drum);
    }

    /// <summary>A looping sample repeats every L samples (its loop), so its pitch is 32000 k / L for a whole number of cycles k in the loop. YIN's half-sample lags blur a short period (a 12-sample
    /// period read as 12.85 in Super Mario World's high bell: a semitone flat); the loop's own spectrum settles it: the k nearest YIN's period (within 8 %) whose harmonics (bins k, 2k, ...) hold most
    /// of the loop's energy. Null when no such k (the estimate is kept).</summary>
    public static double? LoopLocked(byte[] brr, int loopOffset, double yinHz)
    {
        int loopSamples = (brr.Length - loopOffset) / 9 * 16;
        if (loopSamples < 16 || loopSamples > 4096 || yinHz <= 0) return null;
        // the decoded loop, once settled (the decoder's filter history: the second pass round the loop)
        var pcm = RecRoot.Decode(brr, loopOffset, brr.Length / 9 * 16 + 2 * loopSamples, out bool loops);
        if (!loops || pcm.Length < 2 * loopSamples) return null;
        int at = pcm.Length - loopSamples;
        var e = new double[loopSamples / 2 + 1];
        double total = 0;
        for (int j = 1; j <= loopSamples / 2; j++)
        {
            double re = 0, im = 0;
            for (int i = 0; i < loopSamples; i++) { double a = 2 * Math.PI * j * i / loopSamples; re += pcm[at + i] * Math.Cos(a); im -= pcm[at + i] * Math.Sin(a); }
            e[j] = re * re + im * im; total += e[j];
        }
        if (total <= 0) return null;
        double cycles = loopSamples * yinHz / 32000.0;
        int k0 = (int)Math.Round(cycles);
        foreach (int k in new[] { k0, k0 + 1, k0 - 1 })
        {
            if (k < 1 || k > loopSamples / 2) continue;
            double hz = 32000.0 * k / loopSamples;
            if (Math.Abs(hz / yinHz - 1) > 0.08) continue;
            double on = 0;
            for (int j = k; j <= loopSamples / 2; j += k) on += e[j];
            if (on / total >= 0.6) return hz;
        }
        return null;
    }

    /// <summary>The clarity limit a melodic sample's period is accepted at when the strict one (<see cref="RecRoot.Clear"/>) finds none.</summary>
    public const double LooseClear = 0.5;

    /// <summary>The game played the sample as a melody: at least 3 different pitch registers spanning more than 3 semitones.</summary>
    public static bool Melodic(SrcnUse? use)
    {
        if (use == null || use.Pitches.Count < 3) return false;
        int lo = int.MaxValue, hi = 0, distinct = 0;
        var seen = new HashSet<int>();
        foreach (int p in use.Pitches) if (p > 0 && seen.Add(p)) { distinct++; lo = Math.Min(lo, p); hi = Math.Max(hi, p); }
        return distinct >= 3 && 12 * Math.Log2((double)hi / lo) > 3;
    }

    /// <summary>Puts the rip's decisions into a SNES sample instrument (envelope, tuning, weights, echo, noise; pitch modulation off, as a song instrument has none).</summary>
    public static void Apply(Instrument inst, SnesRipFacts f)
    {
        void Set(string id, int value) { var fl = inst.Field(id)!; fl.Value = fl.Clamp(value); }
        Set("env.adsr", f.Adsr1 >> 7); Set("env.ar", f.Adsr1 & 15); Set("env.dr", f.Adsr1 >> 4 & 7);
        Set("env.sl", f.Adsr2 >> 5); Set("env.sr", f.Adsr2 & 31);
        Set("gain.mode", f.Gain >> 7); Set("gain.curve", f.Gain >> 5 & 3); Set("gain.rate", f.Gain & 31);
        Set("vol.l", f.WeightL); Set("vol.r", f.WeightR);
        Set("tune.cents", f.TuneCents);
        Set("mix.echo", f.Echo ? 1 : 0); Set("mix.noise", f.Noise ? 1 : 0); Set("mix.pmod", 0);
        Set("loop.addr", f.LoopAddr);
    }

    /// <summary>A short word for what the sample is: a "drum" (no pitch), "noise", a looping "sound" or a one-shot "hit".</summary>
    public static string KindWord(SnesRipFacts f) => f.Noise ? "noise" : f.Drum ? "drum" : f.LoopOffset >= 0 ? "sound" : "hit";

    /// <summary>The draft name of a rip: the name the user gave the row in the Runaway tree, else "&lt;game&gt; &lt;kind&gt; #&lt;sample&gt; &lt;note&gt;" (the note the game played it at most, else its root).</summary>
    public static string Name(string game, SnesRipFacts f, string? userName = null)
    {
        string n;
        if (!string.IsNullOrWhiteSpace(userName)) n = userName.Trim();
        else
        {
            string title = PresetStore.GameTitle(game);
            string note = f.HasRoot ? " " + RecRoot.NoteName((int)Math.Round(double.IsNaN(f.PlayedLo) ? f.RootMidi : (f.PlayedLo + f.PlayedHi) / 2)) : "";
            n = $"{(title.Length > 0 ? title + " " : "")}{KindWord(f)} #{f.Srcn}{note}";
        }
        return n.Length > PresetFile.MaxName ? n[..PresetFile.MaxName].TrimEnd() : n;
    }

    /// <summary>The header facts of a rip (root, rip details) onto a preset.</summary>
    public static void Stamp(PresetData d, SnesRipFacts f, long frame, double listenSeconds)
    {
        d.RootMidi = f.HasRoot ? f.RootMidi : double.NaN;
        d.RootHow = f.RootHow;
        d.RootConfidence = f.RootConfidence;
        d.Rip = new PresetRip
        {
            Srcn = [f.Srcn], Aram = [f.Origin], BrrSha1 = [f.BrrSha1], Frame = frame, Driver = "unknown", ListenSeconds = listenSeconds, Notes = f.Notes,
            Envelope = f.EnvelopeSource.Length > 200 ? f.EnvelopeSource[..200] : f.EnvelopeSource, PlayedLo = f.PlayedLo, PlayedHi = f.PlayedHi, Identity = f.Identity,
        };
        var tags = d.Tags.ToList();
        tags.Add("rip");
        if (f.Drum && !tags.Contains("drum")) tags.Add("drum");
        d.Tags = tags.Distinct().Take(PresetFile.MaxTags).ToArray();
    }

    public static string Sha1Hex(ReadOnlySpan<byte> b) => Convert.ToHexString(SHA1.HashData(b)).ToLowerInvariant();

    /// <summary>"The same instrument" (design 2.4): the sample's bytes, its loop, its envelope and its tuning. Two recordings of one game instrument have it equal; a variant (another envelope or tuning) does not.</summary>
    public static string Identity(byte[] brr, int loopOffset, byte a1, byte a2, byte g, int tune)
    {
        var buf = new byte[brr.Length + 12];
        brr.CopyTo(buf, 0);
        BitConverter.GetBytes(loopOffset).CopyTo(buf, brr.Length);
        buf[brr.Length + 4] = a1; buf[brr.Length + 5] = a2; buf[brr.Length + 6] = g;
        BitConverter.GetBytes(tune).CopyTo(buf, brr.Length + 8);
        return Sha1Hex(buf);
    }

    /// <summary>The identity of any SNES sample instrument (a rip, a recording's preset, an older preset): null for another kind.</summary>
    public static string? IdentityOf(Instrument inst)
    {
        if (inst.Console != ConsoleId.Snes || inst.Kind != InstrumentKind.SnesSample || inst.Blobs.Length == 0) return null;
        var brr = inst.Blobs[0].Data;
        int loopOff = inst.Get("loop.addr") - inst.Origin;
        if (loopOff < 0 || loopOff % 9 != 0 || loopOff >= brr.Length) loopOff = -1;
        byte a1 = (byte)(inst.Get("env.adsr") << 7 | inst.Get("env.dr") << 4 | inst.Get("env.ar")), a2 = (byte)(inst.Get("env.sl") << 5 | inst.Get("env.sr")), g = (byte)(inst.Get("gain.mode") << 7 | inst.Get("gain.curve") << 5 | inst.Get("gain.rate"));
        return Identity(brr, loopOff, a1, a2, g, inst.Get("tune.cents"));
    }

    /// <summary>A whole preset made from a rip: the instrument as the game played it (the clean one and the current one are the same: no corruption), the context an engine needs, the header facts. <paramref name="snap"/> is the frozen copy.</summary>
    public static PresetData? MakePreset(SpcSnapshot snap, SnesRipFacts f, string name, string game, string sha1, long createdUnix, long frame, double listenSeconds, out string? problem)
    {
        var inst = SnesInstruments.Template(f.Srcn, f.Brr.Length);
        inst.Name = name;
        inst.Origin = f.Origin;
        inst.Blobs[0].Data = (byte[])f.Brr.Clone();
        Apply(inst, f);
        var ctx = PresetContext.Of(snap, inst);
        var packed = InstrumentCodec.Pack(inst);
        var history = new InstrumentHistory(inst).Serialize();
        string notes = $"Ripped from {(game.Length > 0 ? PresetStore.GameTitle(game) : "a SNES game")} by BrokenNes2: sample {f.Srcn} at ${f.Origin:X4}, {f.Brr.Length / 9} blocks, {(f.LoopOffset >= 0 ? $"loops from block {f.LoopOffset / 9}" : "plays once")}. "
            + $"{(f.HasRoot ? $"Root {RecRoot.NoteName(f.RootMidi)} ({f.RootHow}): FL's key plays that note (tuning {f.TuneCents:+0;-0;0} cents)" : "No pitch: C5 plays it at its own rate")}. "
            + $"Envelope: {f.EnvelopeSource}." + (f.Notes > 0 ? $" The game played it {f.Notes} times" + (double.IsNaN(f.PlayedLo) ? "." : $", from {RecRoot.NoteName((int)Math.Round(f.PlayedLo))} to {RecRoot.NoteName((int)Math.Round(f.PlayedHi))}.") : "");
        string g = game.Length > PresetFile.MaxGame ? game[..PresetFile.MaxGame] : game;
        var d = PresetMaker.Make(name, name, g, sha1.All(Uri.IsHexDigit) && sha1.Length <= 40 ? sha1 : "", notes.Length > PresetFile.MaxNotes ? notes[..PresetFile.MaxNotes] : notes, createdUnix, packed, packed, history, ctx, out problem);
        if (d == null) return null;
        Stamp(d, f, frame, listenSeconds);
        return d;
    }
}
