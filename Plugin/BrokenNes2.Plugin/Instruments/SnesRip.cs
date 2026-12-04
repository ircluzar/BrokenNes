// SNES instrument management (2026-12-03, docs/projects/snes-instrument-management.md sections 2-3): a rip of one of a running game's samples that sounds like the game played it.
// THE one rip planner: the Runaway tree's "Save as preset" (through the rip dialog), the Instruments tab's "Send to Presets", the plugin's test hook 1200 and FruityHost's `rip` / `rip-test` all decide here.
//
// Instrument Runaway's frozen copy holds the sample and, at best, the envelope of a voice that happened to play it at the freeze. A rip also reads what the game's sound driver was heard DOING in the listening window
// (SpcRecipes.Notes over the S-DSP write log, the same one the game voices come from; SpcSnapshot.ListenNotes / Uses): every key-on of the sample with its pitch register, envelope, volumes, flags and register writes. From that:
//   - the envelope is the one the game keyed the sample with most often (Record's rule), and the rip says how many of the notes used it; else the voice holding it at the freeze; the organ-like default only when neither,
//     said in words;
//   - the root: the sample's own period (RecRoot.Estimate, YIN over the decoded BRR; a sample the game played as a melody is accepted at a looser clarity), locked to the loop (a looping sample sounds only harmonics of
//     32 kHz / loop length: LoopLocked by the loop's spectrum, else the nearest harmonic for a short loop), the cents from the game's key-on pitches when there are at least 3 distinct ones (RecRoot.DriverOffset), and
//     the octave kept so the game's median note lands on a playable key (24..120: Super Mario World's high bell really is played around key 108, so 108 was too low a ceiling); the preset's tuning is set so FL's key k sounds MIDI note k (as Record already does). A drum or noise has no root: C5 = $1000 as before;
//   - a software direct-GAIN ramp (a driver that writes direct GAIN values while the note sounds) is kept as a one-zone NOTE version 6 envelope measured from the log;
//   - the volume weights: CENTRED (the user's decision of 2026-12-03, "centre them, i can pan in fl"): equal left / right at the louder side's level, positive both (a surround / negative volume is centred on its
//     magnitude, the phase inversion left out); the game's own most common balance goes into the rip details (header rip.gameVol) for reference only. Echo and noise as the game mostly used them;
//   - the name: the user's (the Runaway tree's) else "<game> <kind> #<sample> <note>".
// Pure code (no UI, no plugin): linked into FruityHost (which rips real games headless with it: `rip`, `rip-test`), the desktop app and the Workshop.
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
    /// <summary>Notes during which the driver rewrote the GAIN / ADSR registers (a software envelope).</summary>
    public int SoftwareEnvelope;
    /// <summary>Notes the driver changed the volume of while they sounded (a software fade).</summary>
    public int SoftwareVolume;
    public double LongestSeconds;
    /// <summary>The note that shows a software GAIN ramp best (keyed in GAIN mode, the most GAIN writes while it sounded, then the longest), null when none has 3 or more.</summary>
    public SpcRecipe? Ramp;
    public int RampWrites;
}

/// <summary>Everything a rip decided about one sample, with the reasons in words.</summary>
public sealed record SnesRipFacts(
    int Srcn, int Origin, int LoopAddr, int LoopOffset, byte[] Brr,
    RootEstimate Yin, double RootMidi, string RootHow, double RootConfidence, int TuneCents, double DriverCents, double DriverConcentration,
    byte Adsr1, byte Adsr2, byte Gain, string EnvelopeSource, int EnvelopeUses,
    int Notes, int WeightL, int WeightR, bool Echo, bool Noise, double PlayedLo, double PlayedHi, string BrrSha1, bool Drum)
{
    public bool HasRoot => !double.IsNaN(RootMidi);
    public string RootText => HasRoot ? $"root {RecRoot.NoteName(RootMidi)} ({RootHow})" : "no pitch (keyed: C5 plays the sample at its own rate)";
    /// <summary>The game keyed this sample in the listening window (the envelope, weights, echo and noise are the game's).</summary>
    public bool Heard { get; init; }
    /// <summary>The envelope is the organ-like default (neither the window nor a voice at the freeze had one).</summary>
    public bool EnvDefault { get; init; }
    /// <summary>The game was heard with a balance (WeightL / WeightR are then that balance centred, else 127 / 127).</summary>
    public bool WeightsHeard { get; init; }
    /// <summary>The game's most common balance for this sample (weights of 127 for the louder side, signs kept), for reference only: the preset's own weights are centred (<see cref="SnesRip.Centre"/>).
    /// 127 / 127 when the game was not heard with a balance.</summary>
    public int GameL { get; init; } = 127;
    public int GameR { get; init; } = 127;
    /// <summary>The game's key-on pitch registers for this sample (at most <see cref="SrcnUse.MaxPitches"/>).</summary>
    public int[] Pitches { get; init; } = [];
    /// <summary>A software GAIN ramp the driver wrote, as a one-zone preset (NOTE version 6); null when there is none.</summary>
    public SnesZones? Ramp { get; init; }
    public string RampNote { get; init; } = "";
    /// <summary>What else the rip did, in words (an octave moved, a harmonic snapped, a capped tuning, the ramp).</summary>
    public string[] Lines { get; init; } = [];

    /// <summary>The key-on pitch register's FL key under this rip's tuning (fractional).</summary>
    public double KeyOf(int pitch) => pitch <= 0 ? 0 : 60 + (1200 * Math.Log2(pitch / 4096.0) - TuneCents) / 100.0;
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

    /// <summary>What a frozen copy says the game did: the listening window's summary, else (a reopened project) the game voices', else null.</summary>
    public static IReadOnlyDictionary<int, SrcnUse>? UsesOf(SpcSnapshot snap) => snap.Uses ?? (snap.Recipes.Length > 0 ? FromRecipes(snap.Recipes) : null);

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
        int gainWrites = r.Count(SpcEv.Gain);
        if (gainWrites + r.Count(SpcEv.Adsr1) + r.Count(SpcEv.Adsr2) > 0) u.SoftwareEnvelope += times;
        if (r.Count(SpcEv.VolL) + r.Count(SpcEv.VolR) > 0) u.SoftwareVolume += times;
        u.LongestSeconds = Math.Max(u.LongestSeconds, r.Seconds);
        if ((r.Adsr1 & 0x80) == 0 && gainWrites >= 3 && (gainWrites > u.RampWrites || gainWrites == u.RampWrites && r.LengthSamples > (u.Ramp?.LengthSamples ?? 0))) { u.Ramp = r; u.RampWrites = gainWrites; }
    }

    /// <summary>The left / right balance of a key-on as weights of 127 for the louder side (signs kept), as Record's.</summary>
    public static (int L, int R) Balance(int l, int r)
    {
        int m = Math.Max(Math.Abs(l), Math.Abs(r));
        if (m == 0) return (0, 0);
        return ((int)Math.Round(127.0 * l / m), (int)Math.Round(127.0 * r / m));
    }

    /// <summary>A balance centred (2026-12-03, the user: "centre them, i can pan in fl"): both sides at the louder side's magnitude, positive (a surround / negative volume loses its phase inversion), at most 127.</summary>
    public static (int L, int R) Centre(int l, int r)
    {
        int m = Math.Min(127, Math.Max(Math.Abs(l), Math.Abs(r)));
        return (m, m);
    }

    /// <summary>Test-only deliberate bugs (zero is the real code). The preset checks' numbers (PresetMutants 19-22, 29) switch the same bugs on.</summary>
    public static int Mutant;
    public const int MutantIgnoresGame = 1, MutantRootOctaveOff = 2, MutantTuneNotBaked = 3, MutantDriverCentsIgnored = 4, MutantRampDropped = 5, MutantLoopIgnored = 6, MutantKeepsGamePan = 7;

    private static bool Bug(int m) => Mutant == m || m switch
    {
        MutantIgnoresGame => PresetMutants.On(PresetMutants.RipRingIgnored),
        MutantRootOctaveOff => PresetMutants.On(PresetMutants.RipRootOctaveOff),
        MutantTuneNotBaked => PresetMutants.On(PresetMutants.RipTuneNotBaked),
        MutantRampDropped => PresetMutants.On(PresetMutants.RipRampDropped),
        MutantLoopIgnored => PresetMutants.On(PresetMutants.RipLoopSnapIgnored),
        MutantKeepsGamePan => PresetMutants.On(PresetMutants.RipKeepsGamePan),
        _ => false,
    };

    /// <summary>The lowest and highest FL keys a game's played notes are expected on; an estimate that puts their median outside moves by octaves (YIN's classic failure is one octave).</summary>
    public const int LowKey = 24, HighKey = 120;
    /// <summary>A short loop (at most this many samples) snaps a root its spectrum could not lock to the nearest of its harmonics.</summary>
    public const int SnapLoopMax = 512;

    /// <summary>Decides the rip of sample <paramref name="srcn"/> of the frozen copy: its bytes, root, tuning, envelope, balance, flags and software ramp. <paramref name="use"/> is what the game was heard doing with it
    /// (null: nothing heard). <paramref name="userRoot"/>: the rip dialog's root (FL key), overriding the estimate. Null with the reason when the copy has no well-formed sample in that slot.</summary>
    public static SnesRipFacts? Analyse(SpcSnapshot snap, int srcn, SrcnUse? use, out string? problem, double? userRoot = null)
    {
        problem = null;
        if (snap.SampleAt(srcn) is not { } info || info.Blocks <= 0) { problem = $"the game's sample directory has no sample in slot {srcn}"; return null; }
        int start = info.Start, len = Math.Min(info.Blocks * 9, SpcSnapshot.AramSize - start);
        var brr = snap.Aram.AsSpan(start, len).ToArray();
        int loopOff = info.Loops ? info.Loop - start : -1;
        if (loopOff < 0 || loopOff % 9 != 0 || loopOff >= brr.Length) loopOff = -1;
        bool ignore = Bug(MutantIgnoresGame);
        if (ignore) use = null;
        bool heard = use != null && use.Notes > 0;
        var lines = new List<string>();

        // the envelope: the game's most common for this sample, else a voice playing it at the freeze, else the default (said in words)
        byte a1, a2, g; string envSource; int envUses = 0; bool envDefault = false;
        if (heard)
        {
            var top = use!.Envelopes.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First();
            a1 = (byte)(top.Key >> 16); a2 = (byte)(top.Key >> 8); g = (byte)top.Key; envUses = top.Value;
            envSource = $"the game's own: used by {top.Value} of the {use.Notes} note{(use.Notes == 1 ? "" : "s")} it played with this sample while it was listened to" + (use.Envelopes.Count > 1 ? $" ({use.Envelopes.Count - 1} other envelope{(use.Envelopes.Count == 2 ? "" : "s")} heard)" : "")
                + (use.SoftwareEnvelope > 0 && use.Ramp == null ? $"; the driver changed the envelope while {use.SoftwareEnvelope} notes sounded (kept in the game voices only)" : "");
        }
        else if (!ignore && snap.TryGameEnvelope(srcn, out a1, out a2, out g)) envSource = "the game's, from the voice playing it when the game froze (the game keyed no note of this sample while it was listened to)";
        else { a1 = SnesInstruments.DefaultAdsr1; a2 = SnesInstruments.DefaultAdsr2; g = SnesInstruments.DefaultGain; envDefault = true; envSource = "a default (the game did not play this sample while it was listened to: instant attack, held until the key is released)"; }

        bool noise = heard && use!.Noise * 2 > use.Notes;
        bool echo = heard ? use!.Echo * 2 > use.Notes : snap.Dsp[0x4D] != 0;
        int wl = 127, wr = 127;
        bool weightsHeard = heard && use!.Balances.Count > 0;
        if (weightsHeard) { int b = use!.Balances.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First().Key; wl = (b >> 8) - 128; wr = (b & 0xFF) - 128; }
        int gameL = wl, gameR = wr;                                   // (the game's balance: the rip details keep it for reference)
        if (!Bug(MutantKeepsGamePan)) (wl, wr) = Centre(wl, wr);     // the preset is centred: the user pans in FL
        var pitches = heard ? use!.Pitches.Where(p => p > 0).ToArray() : [];

        // the root: the sample's period for the octave, the loop's harmonics, the game's notes for the cents and the octave
        var yin = noise ? new RootEstimate(0, 0, "a noise instrument") : RecRoot.Estimate(brr, loopOff);
        double rootMidi = double.NaN; string how = "none"; double conf = 0, dc = 0, conc = 0; int tune = 0;
        bool drum;
        if (userRoot is { } ur && !noise)
        {
            rootMidi = ur; how = "user"; conf = 1; drum = false;
            tune = (int)Math.Round(100 * (60 - rootMidi));
        }
        else
        {
            // a sample the game played as a melody (several notes across more than a few semitones) is an instrument even when its waveform's period is not clean (a sub-octave, a chorus in the loop: Cybernator's lead):
            // the period is taken at a looser clarity, as the game's own sound measures (YIN on the game's output accepts up to 0.5), rather than leaving FL's keys unrelated to the notes
            bool weak = false;
            if (!noise && !yin.Found && !ignore && Melodic(use))
            {
                var loose = RecRoot.Estimate(brr, loopOff, LooseClear);
                if (loose.Found) { yin = loose; weak = true; }
            }
            // a looping sample sounds only harmonics of 32 kHz / loop length: lock to the loop's spectrum (SMW's high bell, read as 12.85 samples a period, a semitone flat), else snap a short loop to its nearest harmonic
            // (SMW's sample 2: 2556 Hz on a 48-sample loop whose harmonics are 2667 and 2000)
            bool locked = false;
            if (yin.Found && loopOff >= 0 && !Bug(MutantLoopIgnored))
            {
                if (LoopLocked(brr, loopOff, yin.Hz) is double lockedHz) { yin = new RootEstimate(lockedHz, yin.Clarity, yin.How + ", locked to the loop"); locked = true; }
                else if (SnapToLoop(brr, loopOff, yin.Hz) is double snapped)
                {
                    if (Math.Abs(1200 * Math.Log2(snapped / yin.Hz)) >= 25) lines.Add($"The pitch estimate {yin.Hz:0.0} Hz was moved to {snapped:0.0} Hz, the nearest harmonic of the {(brr.Length - loopOff) / 9 * 16}-sample loop.");
                    yin = new RootEstimate(snapped, yin.Clarity, yin.How + ", snapped to the loop"); locked = true;
                }
            }
            drum = noise || !yin.Found;
            if (yin.Found)
            {
                tune = (int)Math.Round(100 * (60 - yin.Midi));
                string baseHow = (weak ? "yin-weak" : "yin") + (locked ? "+loop" : "");
                how = baseHow; conf = yin.Clarity;
                if (pitches.Length > 0)
                {
                    (dc, conc) = RecRoot.DriverOffset(pitches, tune);
                    // one or two distinct pitch registers always "concentrate": they say nothing about the driver's tuning (Super Mario World's sample 8, six notes on one register, was pulled 26 cents off its loop)
                    if (pitches.Distinct().Count() < 3) conc = 0;
                    if (conc >= 0.8 && Math.Abs(dc) >= 1 && Mutant != MutantDriverCentsIgnored) { tune += (int)Math.Round(dc); how = baseHow + "+game-notes"; }
                    // the octave: the game's notes should land on playable keys
                    if (pitches.Length >= 3 && !ignore)
                    {
                        int shifted = 0;
                        for (int i = 0; i < 4; i++)
                        {
                            double med = Median(pitches.Select(p => 60 + (1200 * Math.Log2(p / 4096.0) - tune) / 100.0));
                            if (med < LowKey) { tune -= 1200; shifted++; } else if (med > HighKey) { tune += 1200; shifted--; } else break;
                        }
                        if (shifted != 0) lines.Add($"The sample's pitch estimate was moved {Math.Abs(shifted)} octave{(Math.Abs(shifted) == 1 ? "" : "s")} {(shifted > 0 ? "up" : "down")} so that the game's notes land on playable keys.");
                    }
                }
                rootMidi = 60 - tune / 100.0;
            }
            else lines.Add($"No clear pitch ({yin.How}): kept as a drum, the sample plays at its own rate on C5.");
        }
        if (!double.IsNaN(rootMidi))
        {
            if (Bug(MutantRootOctaveOff)) { rootMidi -= 12; tune += 1200; }
            if (Math.Abs(tune) > SnesOverlay.MaxTuneCents) lines.Add($"The root is more than {SnesOverlay.MaxTuneCents / 1200} octaves from C5: the tuning is capped.");
            tune = Math.Clamp(tune, -SnesOverlay.MaxTuneCents, SnesOverlay.MaxTuneCents);
            if (how != "user") rootMidi = 60 - tune / 100.0;
            if (Bug(MutantTuneNotBaked)) tune = 0;
        }
        double lo = double.NaN, hi = double.NaN;
        if (pitches.Length > 0)
        {
            double baseNote = double.IsNaN(rootMidi) ? 60 : rootMidi;
            var played = pitches.Select(p => baseNote + 12 * Math.Log2(p / 4096.0)).ToList();
            lo = played.Min(); hi = played.Max();
        }

        // the software GAIN ramp
        SnesZones? ramp = null; string rampNote = "";
        if (heard && use!.Ramp is { } rr && !Bug(MutantRampDropped)) ramp = BuildRamp(rr, srcn, tune, wl, wr, start, info.Loop, out rampNote);
        if (rampNote.Length > 0) lines.Add(rampNote);

        return new SnesRipFacts(srcn, start, info.Loop, loopOff, brr, yin, rootMidi, how, conf, tune, dc, conc, a1, a2, g, envSource, envUses, heard ? use!.Notes : 0, wl, wr, echo, noise, lo, hi, Sha1Hex(brr), drum)
        {
            Heard = heard, EnvDefault = envDefault, WeightsHeard = weightsHeard, GameL = gameL, GameR = gameR, Pitches = pitches, Ramp = ramp, RampNote = rampNote, Lines = lines.ToArray(),
        };
    }

    private static double Median(IEnumerable<double> xs) { var l = xs.OrderBy(x => x).ToList(); return l.Count == 0 ? 0 : l[l.Count / 2]; }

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

    /// <summary>The nearest harmonic of a short loop (at most <see cref="SnapLoopMax"/> samples) when it is a cent or more from the estimate: what a loop whose spectrum does not settle the cycle count still sounds.
    /// Null for a longer loop (its harmonics are too close to move a root by) or when the estimate is already on one.</summary>
    public static double? SnapToLoop(byte[] brr, int loopOffset, double hz)
    {
        int loopSamples = (brr.Length - loopOffset) / 9 * 16;
        if (loopSamples < 16 || loopSamples > SnapLoopMax || hz <= 0) return null;
        double fLoop = 32000.0 / loopSamples, snapped = Math.Max(1, Math.Round(hz / fLoop)) * fLoop;
        return Math.Abs(1200 * Math.Log2(snapped / hz)) >= 1 ? snapped : null;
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

    /// <summary>The direct GAIN level (0..127) the S-DSP holds for a GAIN byte in direct mode, else -1 (a hardware curve).</summary>
    private static int Direct(int gain) => (gain & 0x80) == 0 ? gain & 0x7F : -1;

    /// <summary>A driver that keys a sample in GAIN mode and then writes direct GAIN values while it sounds (a software fade) is kept as one zone whose envelope nodes are those writes (1 ms ticks, at most 24 nodes,
    /// release [64, 0] over 8 ticks). Null (with the reason in <paramref name="note"/>) for a hardware-curve ramp.</summary>
    private static SnesZones? BuildRamp(SpcRecipe r, int srcn, int tune, int wl, int wr, int origin, int loop, out string note)
    {
        note = "";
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
            KeyLo = 0, KeyHi = 127, Srcn = srcn, RootPitch = Math.Clamp((int)Math.Round(4096 * Math.Pow(2, tune / 1200.0)), 1, 0x3FFFFF), Vol = 64,
            EnvX = pts.Select(q => q.X).ToArray(), EnvY = pts.Select(q => (byte)EnvFor(q.Y)).ToArray(), Sus = pts.Count - 1,
            RelY = [64, 0], RelX = [0, 8], Origin = origin, Loop = loop,
        };
        note = $"The game fades this instrument in software (direct GAIN writes while the note sounds): its ramp is kept as the preset's envelope, {pts.Count} points over {pts[^1].X / 1000.0:0.00} s.";
        return new SnesZones { Mono = false, Curve = SnesZones.CurveLinear, VolL = Math.Clamp(wl / 2, -128, 127), VolR = Math.Clamp(wr / 2, -128, 127), TickMilliHz = 1_000_000, Zones = [z] };
    }

    /// <summary>The envelope value (0..64) whose SNESMOD GAIN at full volume is nearest the direct GAIN level <paramref name="level"/>.</summary>
    private static int EnvFor(double level)
    {
        int best = 0; double err = double.MaxValue;
        for (int e = 0; e <= 64; e++) { double d = Math.Abs(SnesZones.Gain(64, e) - level); if (d < err) { err = d; best = e; } }
        return best;
    }

    /// <summary>Puts the rip's decisions into a SNES sample instrument: the envelope and the tuning always; the weights (centred), echo and noise as the game was heard with the sample; else the instrument keeps
    /// its own echo and noise (the Instruments tab's copy of the game's state, or <see cref="MakePreset"/>'s defaults) and its own weights CENTRED (<see cref="Centre"/>: every new rip is centred).</summary>
    public static void Apply(Instrument inst, SnesRipFacts f)
    {
        void Set(string id, int value) { var fl = inst.Field(id)!; fl.Value = fl.Clamp(value); }
        Set("env.adsr", f.Adsr1 >> 7); Set("env.ar", f.Adsr1 & 15); Set("env.dr", f.Adsr1 >> 4 & 7);
        Set("env.sl", f.Adsr2 >> 5); Set("env.sr", f.Adsr2 & 31);
        Set("gain.mode", f.Gain >> 7); Set("gain.curve", f.Gain >> 5 & 3); Set("gain.rate", f.Gain & 31);
        Set("tune.cents", f.TuneCents);
        if (f.WeightsHeard) { Set("vol.l", f.WeightL); Set("vol.r", f.WeightR); }
        else if (!Bug(MutantKeepsGamePan)) { var (l, r) = Centre(inst.Get("vol.l"), inst.Get("vol.r")); Set("vol.l", l); Set("vol.r", r); }
        if (f.Heard) { Set("mix.echo", f.Echo ? 1 : 0); Set("mix.noise", f.Noise ? 1 : 0); }
    }

    /// <summary>A short word for what the sample is: a "drum" (no pitch), "noise", a looping "sound" or a one-shot "hit".</summary>
    public static string KindWord(SnesRipFacts f) => f.Noise ? "noise" : f.Drum ? "drum" : f.LoopOffset >= 0 ? "sound" : "hit";

    /// <summary>The draft name of a rip: the name the user gave the row in the Runaway tree (a default "Sample N" is not one), else "&lt;game&gt; &lt;kind&gt; #&lt;sample&gt; &lt;note&gt;" (the middle of the range the game
    /// played it over, else its root).</summary>
    public static string Name(string game, SnesRipFacts f, string? userName = null)
    {
        string n;
        if (!string.IsNullOrWhiteSpace(userName) && !userName.TrimStart().StartsWith("Sample ", StringComparison.Ordinal)) n = userName.Trim();
        else
        {
            string title = PresetStore.GameTitle(game);
            string note = f.HasRoot ? " " + RecRoot.NoteName((int)Math.Round(double.IsNaN(f.PlayedLo) ? f.RootMidi : (f.PlayedLo + f.PlayedHi) / 2)) : "";
            n = $"{(title.Length > 0 ? title + " " : "")}{KindWord(f)} #{f.Srcn}{note}";
        }
        return n.Length > PresetFile.MaxName ? n[..PresetFile.MaxName].TrimEnd() : n;
    }

    public static string Sha1Hex(ReadOnlySpan<byte> b) => Convert.ToHexString(SHA1.HashData(b)).ToLowerInvariant();

    /// <summary>A whole preset made from a rip with no Instruments-tab copy behind it (the test hook, FruityHost): the sample as the game played it (the clean one and the current one are the same: no corruption),
    /// the weights / echo / noise the game used (127 / 127, the echo register, no noise when it was not heard), then <see cref="PresetRip.Apply"/> as for every rip. <paramref name="snap"/> is the frozen copy.</summary>
    public static PresetData? MakePreset(SpcSnapshot snap, SnesRipFacts f, string name, string game, string sha1, long createdUnix, long frame, double listenSeconds, out string? problem)
    {
        var inst = SnesInstruments.Template(f.Srcn, f.Brr.Length);
        inst.Name = name;
        inst.Origin = f.Origin;
        inst.Blobs[0].Data = (byte[])f.Brr.Clone();
        void Set(string id, int value) { var fl = inst.Field(id)!; fl.Value = fl.Clamp(value); }
        Set("vol.l", f.WeightL); Set("vol.r", f.WeightR); Set("mix.echo", f.Echo ? 1 : 0); Set("mix.noise", f.Noise ? 1 : 0); Set("mix.pmod", 0); Set("loop.addr", f.LoopAddr);
        Apply(inst, f);
        var ctx = PresetContext.Of(snap, inst);
        var packed = InstrumentCodec.Pack(inst);
        var history = new InstrumentHistory(inst).Serialize();
        string notes = $"Ripped from {(game.Length > 0 ? PresetStore.GameTitle(game) : "a SNES game")} by BrokenNes2: sample {f.Srcn} at ${f.Origin:X4}, {f.Brr.Length / 9} blocks, {(f.LoopOffset >= 0 ? $"loops from block {f.LoopOffset / 9}" : "plays once")}.";
        string g = game.Length > PresetFile.MaxGame ? game[..PresetFile.MaxGame] : game;
        string sha = sha1.All(Uri.IsHexDigit) && sha1.Length <= 40 ? sha1 : "";
        var d = PresetMaker.Make(name, name, g, sha, notes, createdUnix, packed, packed, history, ctx, out problem);
        if (d == null) return null;
        problem = PresetRip.Apply(d, RipPlan.From(f, game, name, listenSeconds), sha, frame);
        return problem == null ? d : null;
    }
}
