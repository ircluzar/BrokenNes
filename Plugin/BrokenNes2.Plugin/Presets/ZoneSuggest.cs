// SNES instrument library (2026-12-05, docs/projects/snes-instrument-management.md 3.2): the KEY-ZONE SUGGESTER and the zoned rip.
//
// The user's pick (2026-12-05 interview): key zones "Auto, editable" = suggested from what the game played, split points draggable in the rip dialog before saving.
//
//   ZoneSuggest.Suggest: from the listening window's notes, the samples a game plays AS ONE INSTRUMENT with the ripped one: played on a voice that also played it, keyed with the same envelope, melodic (a root or at
//     least 2 distinct pitches: a drum keyed at one pitch is not a zone), in their own memory (not over the ripped sample's bytes) and over a key range that does not overlap another accepted one. Ordered by the
//     median key they were played at; each split sits halfway between the lower sample's highest played key and the upper one's lowest; the outer zones run to keys 0 and 127.
//   ZonePlan: the suggestion the rip dialog's key strip shows and edits: MoveSplit (drag a split point), Assign (give a zone another of the candidate samples), Remove (a zone's keys go to its neighbour).
//   ZoneSuggest.Build: a zoned preset (NOTE version 6, the format the album and every plugin since 2026-11-29 already play; an older plugin plays the instrument's own sample: the plain-instrument fallback). The
//     ripped sample is the instrument's own (zone without bytes); every other zone carries its BRR bytes at the game's address. Per zone: the pitch register at key 60 from that sample's own rip (its tuning baked:
//     FL key k sounds note k), and the game's hardware envelope (ADSR / GAIN) as 1 ms envelope nodes simulated from the S-DSP rules (DspEnv), or the software ramp the rip measured.
// Deliberate bugs (Mutant, for FruityHost zones-test / rip --zones): 1 splits at the lower zone's LOWEST played key, 2 the zone pitch ignores the sample's tuning, 3 the zone envelope is dropped (flat full level).
using BrokenNes2.Instruments;

namespace BrokenNes2.Presets;

/// <summary>The rip dialog's answer when the library already holds the same sample (the user's pick of 2026-12-05: "Detect and ask").</summary>
public enum RipDup { Ask, UseExisting, NewVariant }

/// <summary>One key range of a suggested zoned instrument.</summary>
public sealed class ZoneSpan
{
    public int Srcn, Lo, Hi, Notes;
    /// <summary>The range of keys (fractional, under this sample's own rip) the game played the sample at, and the median.</summary>
    public double PlayedLo = double.NaN, PlayedHi = double.NaN, Median = double.NaN;
    public ZoneSpan Clone() => (ZoneSpan)MemberwiseClone();
}

/// <summary>A suggested (and user-edited) key split: zones in key order, covering 0..127 without gaps.</summary>
public sealed class ZonePlan
{
    public int Primary;
    public List<ZoneSpan> Spans = new();
    /// <summary>Samples the user can assign to a zone (the ripped one first, then every other melodic sample heard on its voices).</summary>
    public int[] Candidates = [];
    public bool Zoned => Spans.Count > 1;

    public ZonePlan Clone() => new() { Primary = Primary, Spans = Spans.Select(s => s.Clone()).ToList(), Candidates = (int[])Candidates.Clone() };

    /// <summary>"#8 0-59 | #9 60-127" (what the dialog's key strip shows, for the self-test).</summary>
    public string Text => string.Join(" | ", Spans.Select(s => $"#{s.Srcn} {s.Lo}-{s.Hi}"));

    /// <summary>Moves the split between zone <paramref name="i"/> and <paramref name="i"/>+1 so zone i ends at <paramref name="key"/>; each zone keeps at least one key. Null when done, else why not.</summary>
    public string? MoveSplit(int i, int key)
    {
        if (i < 0 || i + 1 >= Spans.Count) return "there is no split there";
        var a = Spans[i]; var b = Spans[i + 1];
        key = Math.Clamp(key, a.Lo, b.Hi - 1);
        a.Hi = key; b.Lo = key + 1;
        return null;
    }

    /// <summary>Gives zone <paramref name="i"/> sample <paramref name="srcn"/> (one of <see cref="Candidates"/>).</summary>
    public string? Assign(int i, int srcn)
    {
        if (i < 0 || i >= Spans.Count) return "there is no such zone";
        if (!Candidates.Contains(srcn)) return $"sample {srcn} was not heard as part of this instrument";
        Spans[i].Srcn = srcn;
        return null;
    }

    /// <summary>Removes zone <paramref name="i"/>: its keys go to the zone below (the one above for the lowest). The ripped sample's own zone stays while it is the only one left of it.</summary>
    public string? Remove(int i)
    {
        if (i < 0 || i >= Spans.Count || Spans.Count == 1) return "the last zone cannot be removed";
        var s = Spans[i];
        if (s.Srcn == Primary && Spans.Count(x => x.Srcn == Primary) == 1) return "the ripped sample's own zone stays";
        if (i > 0) Spans[i - 1].Hi = s.Hi; else Spans[1].Lo = s.Lo;
        Spans.RemoveAt(i);
        return null;
    }

    /// <summary>The zone index that plays key <paramref name="key"/>.</summary>
    public int ZoneOf(int key) { for (int i = 0; i < Spans.Count; i++) if (key >= Spans[i].Lo && key <= Spans[i].Hi) return i; return -1; }
}

public static class ZoneSuggest
{
    public static int Mutant;
    public const int MutantSplitAtLowest = 1, MutantPitchIgnoresTuning = 2, MutantEnvelopeDropped = 3;

    /// <summary>Every sample's rip from a frozen copy and its listening window (memoised): what Suggest and Build ask for.</summary>
    public static Func<int, SnesRipFacts?> FactsOf(SpcSnapshot snap)
    {
        var uses = SnesRip.UsesOf(snap);
        var memo = new Dictionary<int, SnesRipFacts?>();
        return k => memo.TryGetValue(k, out var f) ? f : memo[k] = SnesRip.Analyse(snap, k, uses != null && uses.TryGetValue(k, out var u) ? u : null, out _);
    }

    /// <summary>The suggestion for the frozen copy's own listening window.</summary>
    public static ZonePlan Suggest(SpcSnapshot snap, int primary) => Suggest(primary, snap.ListenNotes, FactsOf(snap));

    /// <summary>How often a voice went straight from one of the two samples to the other (the next note within 2 s): a part that crosses its instrument's split does it again and again.</summary>
    public const int MinSwitches = 2;

    private static int Switches(List<SpcRecipes.SpcNote> keyed, int a, int b)
    {
        int n = 0;
        foreach (var g in keyed.Where(x => x.Recipe.Srcn == a || x.Recipe.Srcn == b).GroupBy(x => x.Voice))
        {
            SpcRecipes.SpcNote? prev = null;
            foreach (var x in g.OrderBy(x => x.Start))
            {
                if (prev != null && prev.Recipe.Srcn != x.Recipe.Srcn && x.Start - prev.Start <= 64000) n++;
                prev = x;
            }
        }
        return n;
    }

    private static int EnvKey(SpcRecipe r) => (r.Adsr1 << 16) | (r.Adsr2 << 8) | r.Gain;

    /// <summary>The suggestion for a rip of <paramref name="primary"/>: one zone (0..127, the ripped sample) when the game played nothing with it as one instrument. <paramref name="facts"/>: a sample's rip (null when it has none).</summary>
    public static ZonePlan Suggest(int primary, IReadOnlyList<SpcRecipes.SpcNote> notes, Func<int, SnesRipFacts?> facts)
    {
        var plan = new ZonePlan { Primary = primary };
        var pf = facts(primary);
        var keyed = notes.Where(n => !n.Recipe.Held && n.Recipe.Pitch > 0).ToList();
        var mine = keyed.Where(n => n.Recipe.Srcn == primary).ToList();
        var self = Span(primary, mine, pf);
        plan.Spans.Add(self);
        plan.Candidates = [primary];
        if (pf == null || mine.Count == 0) { self.Lo = 0; self.Hi = 127; return plan; }
        var voices = mine.Select(n => n.Voice).ToHashSet();
        int env = mine.GroupBy(n => EnvKey(n.Recipe)).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key;
        var accepted = new List<(ZoneSpan S, int Origin, int End)> { (self, pf.Origin, pf.Origin + pf.Brr.Length) };
        var cands = new List<int>();
        foreach (var g in keyed.Where(n => n.Recipe.Srcn != primary && voices.Contains(n.Voice)).GroupBy(n => n.Recipe.Srcn).OrderByDescending(g => g.Count()).ThenBy(g => g.Key))
        {
            var f = facts(g.Key);
            if (f == null || f.Noise) continue;
            var list = g.ToList();
            if (!f.HasRoot && list.Select(n => n.Recipe.Pitch).Distinct().Count() < 2) continue;           // a drum keyed at one pitch: not a key zone
            cands.Add(g.Key);
            int cenv = list.GroupBy(n => EnvKey(n.Recipe)).OrderByDescending(x => x.Count()).ThenBy(x => x.Key).First().Key;
            if (cenv != env) continue;                                                                          // another instrument the same voice plays
            int o = f.Origin, e = f.Origin + f.Brr.Length;
            if (accepted.Any(a => o < a.End && a.Origin < e)) continue;                                         // shares bytes with a zone already in (two slots on one sample)
            if (Mutant != MutantSplitAtLowest && Switches(keyed, primary, g.Key) < MinSwitches) continue;       // not one musical part: the voice moved from one instrument to the other once (a new song or section)
            var s = Span(g.Key, list, f);
            if (accepted.Any(a => !(s.Lo > a.S.Hi || s.Hi < a.S.Lo))) continue;                                 // played over keys another zone plays
            if (accepted.Count >= SnesZones.MaxZones) break;
            accepted.Add((s, o, e));
        }
        plan.Candidates = [primary, .. cands];
        plan.Spans = accepted.Select(a => a.S).OrderBy(s => s.Median).ToList();
        // the splits: halfway between neighbours (the spans' Lo / Hi are the rounded played keys here)
        for (int i = 0; i + 1 < plan.Spans.Count; i++)
        {
            var a = plan.Spans[i]; var b = plan.Spans[i + 1];
            int split = Mutant == MutantSplitAtLowest ? a.Lo : (a.Hi + b.Lo) / 2;
            a.Hi = split; b.Lo = split + 1;
        }
        plan.Spans[0].Lo = 0; plan.Spans[^1].Hi = 127;
        for (int i = 1; i < plan.Spans.Count; i++) plan.Spans[i].Lo = Math.Max(plan.Spans[i].Lo, plan.Spans[i - 1].Hi + 1);
        return plan;
    }

    /// <summary>A sample's played keys under its own rip: Lo / Hi = the rounded extremes (made into zone bounds by Suggest).</summary>
    private static ZoneSpan Span(int srcn, List<SpcRecipes.SpcNote> list, SnesRipFacts? f)
    {
        var s = new ZoneSpan { Srcn = srcn, Notes = list.Count };
        if (f == null || list.Count == 0) { s.Lo = 0; s.Hi = 127; return s; }
        var keys = list.Select(n => f.KeyOf(n.Recipe.Pitch)).Order().ToList();
        s.PlayedLo = keys[0]; s.PlayedHi = keys[^1]; s.Median = keys[keys.Count / 2];
        s.Lo = Math.Clamp((int)Math.Round(s.PlayedLo), 0, 127); s.Hi = Math.Clamp((int)Math.Round(s.PlayedHi), 0, 127);
        return s;
    }

    /// <summary>The pitch register at FL key 60 of a zone playing a sample ripped as <paramref name="f"/>: its tuning baked in (the same as the plain rip's).</summary>
    public static int RootPitch(SnesRipFacts f) => Mutant == MutantPitchIgnoresTuning ? 4096 : Math.Clamp((int)Math.Round(4096 * Math.Pow(2, f.TuneCents / 1200.0)), 1, 0x3FFFFF);

    /// <summary>Makes <paramref name="d"/> (a SNES sample preset of the plan's ripped sample, PresetRip.Apply done) a zoned preset of <paramref name="plan"/>. Nothing changes for a one-zone plan whose sample is the
    /// instrument's own. Null when done, else why not.</summary>
    public static string? Build(PresetData d, ZonePlan plan, Func<int, SnesRipFacts?> facts)
    {
        if (!plan.Zoned && plan.Spans[0].Srcn == plan.Primary) return null;
        var inst = InstrumentCodec.Unpack(d.Instrument, out string? why);
        if (inst == null) return "the instrument is " + why;
        int main = inst.Index;
        var existing = PresetNote.ZonesOf(d);                                                     // (a software ramp the rip found: its envelope is the ripped sample's)
        var zones = new List<SnesZone>();
        var srcns = new List<int>(); var arams = new List<int>(); var shas = new List<string>();
        foreach (var s in plan.Spans)
        {
            var f = facts(s.Srcn);
            if (f == null) return $"sample {s.Srcn} cannot be ripped";
            var z = new SnesZone { KeyLo = s.Lo, KeyHi = s.Hi, Srcn = s.Srcn, RootPitch = RootPitch(f), Vol = 64, RelY = [64, 0], RelX = [0, 8] };
            if (s.Srcn == main && existing?.Zones.FirstOrDefault() is { } ramp && Mutant != MutantEnvelopeDropped) { z.EnvX = ramp.EnvX; z.EnvY = ramp.EnvY; z.Sus = ramp.Sus; z.RelX = ramp.RelX; z.RelY = ramp.RelY; }
            else
            {
                var (x, y) = Mutant == MutantEnvelopeDropped ? (new[] { 0 }, new byte[] { 64 }) : DspEnv.Nodes(f.Adsr1, f.Adsr2, f.Gain);
                z.EnvX = x; z.EnvY = y; z.Sus = x.Length - 1;
            }
            if (s.Srcn != main) { z.Brr = (byte[])f.Brr.Clone(); z.Origin = f.Origin; z.Loop = f.LoopAddr; }
            zones.Add(z);
            if (!srcns.Contains(s.Srcn)) { srcns.Add(s.Srcn); arams.Add(f.Origin); shas.Add(f.BrrSha1); }
        }
        int vl = Math.Clamp(inst.Get("vol.l") / 2, -128, 127), vr = Math.Clamp(inst.Get("vol.r") / 2, -128, 127);
        var zs = new SnesZones { Mono = false, Curve = SnesZones.CurveLinear, VolL = vl, VolR = vr, TickMilliHz = 1_000_000, Zones = zones.ToArray() };
        // the zones must fit the audio RAM with the instrument's own sample (as the player will place them)
        var probe = new byte[SpcSnapshot.AramSize];
        int dir = d.Context.Length > 0x5D ? d.Context[0x5D] * 0x100 : 0;
        if (zs.Place(probe, dir, main, inst.Origin, inst.Blobs[0].Data.Length) is { } bad) return "the zones do not fit: " + bad;
        PresetNote.AttachZones(d, zs);
        if (d.Rip != null) { d.Rip.Srcn = srcns.ToArray(); d.Rip.Aram = arams.ToArray(); d.Rip.BrrSha1 = shas.ToArray(); }
        var tags = d.Tags.ToList();
        if (zs.Zones.Length > 1 && !tags.Contains("zones")) tags.Add("zones");
        d.Tags = tags.Distinct().Take(PresetFile.MaxTags).ToArray();
        string line = $"Key zones: {plan.Text}.";
        string notes = d.Notes.Length > 0 ? d.Notes + " " + line : line;
        d.Notes = notes.Length > PresetFile.MaxNotes ? notes[..PresetFile.MaxNotes] : notes;
        return PresetFile.Validate(d);
    }
}

/// <summary>The library's duplicate question (2026-12-05, the user's pick "Detect and ask"), one definition for the rip dialog and FruityHost `rip --dup`: the entry with the same samples AND sound (an identical
/// sample + envelope + root + zones), else one with the same samples only (a variant), by PresetPrint's keys (BRR bytes + loop hashed).</summary>
public static class LibraryDup
{
    public static (StoreEntry? Same, StoreEntry? Variant) Find(IEnumerable<StoreEntry> entries, PresetData d)
    {
        if (PresetMutants.On(PresetMutants.DupNotAsked)) return (null, null);
        string sk = PresetPrint.SampleKey(d), so = PresetPrint.SoundKey(d);
        if (sk.Length == 0) return (null, null);
        var all = entries.Where(e => e.Problem == null && e.SampleKey == sk).ToList();
        return (all.FirstOrDefault(e => e.SoundKey == so), all.FirstOrDefault(e => e.SoundKey != so));
    }

    /// <summary>A rip saved as a new variant beside a library preset with the same sample carries the user tag "variant".</summary>
    public static void MarkVariant(PresetData d)
    {
        var tg = d.UserTags.ToList();
        if (!tg.Contains("variant", StringComparer.OrdinalIgnoreCase)) tg.Add("variant");
        d.UserTags = tg.Take(PresetFile.MaxTags).ToArray();
    }
}

/// <summary>The S-DSP's hardware envelope (ADSR, or GAIN when ADSR is off) as the voice runs it, for a key held down, and as 1 ms envelope nodes for a zone.</summary>
public static class DspEnv
{
    private static readonly int[] Period = [0, 2048, 1536, 1280, 1024, 768, 640, 512, 384, 320, 256, 192, 160, 128, 96, 80, 64, 48, 40, 32, 24, 20, 16, 12, 10, 8, 6, 5, 4, 3, 2, 1];

    /// <summary>The envelope level (0..2047) every 32 samples (1 ms) for <paramref name="ms"/> ms of a held key.</summary>
    public static int[] Curve(byte adsr1, byte adsr2, byte gain, int ms)
    {
        var o = new int[ms];
        int env = 0, mode = 0;                     // 0 attack, 1 decay, 2 sustain
        long n = 0;
        for (int t = 0; t < ms; t++)
        {
            for (int k = 0; k < 32; k++, n++)
            {
                if ((adsr1 & 0x80) != 0)
                {
                    int rate = mode == 0 ? (adsr1 & 15) * 2 + 1 : mode == 1 ? ((adsr1 >> 4) & 7) * 2 + 16 : adsr2 & 31;
                    if (mode == 1 && (env >> 8) == (adsr2 >> 5)) { mode = 2; rate = adsr2 & 31; }
                    if (rate == 0 || n % Period[rate] != 0) continue;
                    if (mode == 0) { env += rate == 31 ? 1024 : 32; if (env >= 0x7E0) { env = Math.Min(env, 0x7FF); mode = 1; } }
                    else env -= ((env - 1) >> 8) + 1;
                }
                else if ((gain & 0x80) == 0) env = (gain & 0x7F) << 4;
                else
                {
                    int rate = gain & 31;
                    if (rate == 0 || n % Period[rate] != 0) continue;
                    switch ((gain >> 5) & 3)
                    {
                        case 0: env -= 32; break;
                        case 1: env -= ((env - 1) >> 8) + 1; break;
                        case 2: env += 32; break;
                        default: env += env < 0x600 ? 32 : 8; break;
                    }
                }
                env = Math.Clamp(env, 0, 0x7FF);
            }
            o[t] = env;
        }
        return o;
    }

    /// <summary>The envelope as zone nodes (1 ms ticks, at most 24, value 0..64 whose SNESMOD GAIN at full volume is nearest the level): up to 4 s or until it settles; the last node is the sustain node.</summary>
    public static (int[] X, byte[] Y) Nodes(byte adsr1, byte adsr2, byte gain)
    {
        const int Ms = 4000;
        var c = Curve(adsr1, adsr2, gain, Ms);
        int end = Ms - 1;
        while (end > 0 && c[end - 1] == c[end]) end--;            // the curve settled (held, or silent): nodes up to there
        var pts = new List<(int X, double Y)>();
        int last = -1;
        for (int t = 0; t <= end; t++)
        {
            int v = EnvValue(c[t]);
            if (v != last || t == end) { pts.Add((t, v)); last = v; }
        }
        // a step between two values is the old level until one tick before: keep the curve's shape, then thin to 24 nodes by the least-change removal (as the software ramp)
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
        return (pts.Select(p => p.X).ToArray(), pts.Select(p => (byte)p.Y).ToArray());
    }

    private static readonly int[] valueOf = Enumerable.Range(0, 128).Select(level =>
    {
        int best = 0, err = int.MaxValue;
        for (int e = 0; e <= 64; e++) { int d = Math.Abs(SnesZones.Gain(64, e) - level); if (d < err) { err = d; best = e; } }
        return best;
    }).ToArray();

    /// <summary>The zone envelope value (0..64) for an S-DSP level (0..2047).</summary>
    public static int EnvValue(int level) => valueOf[Math.Clamp(level >> 4, 0, 127)];
}
