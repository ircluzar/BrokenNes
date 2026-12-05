// SNES instrument library (2026-12-05, docs/projects/snes-instrument-management.md 3.2 + 2.4): `lib-test [--no-mutants]`, no DLL, no ROM.
//
//   zones       the key-zone suggester on a made-up listening window (voice 0 plays sample 1 low and sample 2 high with one envelope, crossing back and forth; sample 0 on the same voice with another envelope; a
//               one-pitch drum with the same envelope): the suggestion is samples 1 + 2, every game note lands in its own sample's zone, the plan edits (drag a split, assign, remove) keep 0..127 covered.
//   zone-build  the zoned preset (NOTE v6): written and read back, playable, the companion zone carries the game's bytes, each game note's pitch register = the zone's at that key, and the zone envelope
//               rendered by the plugin's own sampler = the game's hardware ADSR on a real S-DSP (ENVX); a plugin that cannot read the zones (an older one, simulated) plays the plain instrument.
//   dedup       the duplicate question: the same rip again = "same", another envelope = "variant", another sample = none; "Use existing" writes nothing, "Save as new variant" writes one tagged variant.
// Deliberate bugs: ZoneSuggest.Mutant 1 (split at the lowest key), 2 (zone pitch ignores the tuning), 3 (zone envelope dropped); PresetMutants.DupNotAsked.
using BrokenNes2;
using BrokenNes2.Instruments;
using BrokenNes2.Presets;

namespace BrokenNes.FruityHost;

internal static class LibChecks
{
    private sealed class R
    {
        public readonly List<string> Fail = new(), Note = new();
        public void Expect(bool ok, string why) { if (!ok) Fail.Add(why); }
    }

    public static int Test(string[] args)
    {
        bool mutants = !args.Contains("--no-mutants");
        var checks = new (string Id, Func<R> Run, (string What, Action On)[] Mutants)[]
        {
            ("zones", Zones, [("split at the lowest key", () => ZoneSuggest.Mutant = ZoneSuggest.MutantSplitAtLowest)]),
            ("zone-build", ZoneBuild, [("zone pitch ignores the tuning", () => ZoneSuggest.Mutant = ZoneSuggest.MutantPitchIgnoresTuning), ("zone envelope dropped", () => ZoneSuggest.Mutant = ZoneSuggest.MutantEnvelopeDropped)]),
            ("dedup", Dedup, [("duplicates not asked", () => PresetMutants.Active = PresetMutants.DupNotAsked)]),
        };
        int bad = 0;
        foreach (var c in checks)
        {
            Reset();
            var r = c.Run();
            Console.WriteLine($"{(r.Fail.Count == 0 ? "PASS" : "FAIL")} {c.Id}");
            foreach (var n in r.Note) Console.WriteLine("    " + n);
            foreach (var f in r.Fail.Take(8)) Console.WriteLine("    FAIL: " + f);
            if (r.Fail.Count > 0) bad++;
            if (!mutants) continue;
            foreach (var (what, on) in c.Mutants)
            {
                on();
                R rm;
                try { rm = c.Run(); } finally { Reset(); }
                bool caught = rm.Fail.Count > 0;
                Console.WriteLine($"    deliberate bug '{what}': {(caught ? "CAUGHT (" + rm.Fail[0] + ")" : "NOT CAUGHT")}");
                if (!caught) bad++;
            }
        }
        Console.WriteLine(bad == 0 ? "lib-test: all passed" : $"lib-test: {bad} problem(s)");
        return bad == 0 ? 0 : 1;
    }

    private static void Reset() { ZoneSuggest.Mutant = 0; PresetMutants.Active = 0; }

    // ---- the made-up game ----

    internal const byte EnvA1 = 0xCA, EnvA2 = 0x6E, EnvGain = 0x00;            // ADSR: attack 10, decay 4, sustain level 3, sustain rate 14 (a decaying instrument: an envelope drop shows)

    private static SpcRecipe Rec(int srcn, int pitch, byte a1, byte a2) => new() { Srcn = srcn, Adsr1 = a1, Adsr2 = a2, Gain = EnvGain, VolL = 100, VolR = 60, Pitch = pitch, LengthSamples = 12000, KeyedOff = true, Uses = 1 };

    /// <summary>The made-up sound memory (ImodelData's three samples) and a listening window: voice 0 alternates sample 1 (keys 45..53) and sample 2 (keys 64..74) with one envelope, all 37 cents sharp
    /// (a driver offset: the zones' tuning is not 0); sample 0 on voice 0 with another envelope; voice 1 plays sample 0 at one pitch.</summary>
    internal static SpcSnapshot Game(out List<SpcRecipes.SpcNote> notes)
    {
        var snap = ImodelData.SnesWithSamples();
        notes = new();
        int P(double key) => (int)Math.Round(4096 * Math.Pow(2, (key - 60 + 0.37) / 12));
        long t = 0;
        int[] low = [45, 47, 48, 50, 52, 53], high = [64, 65, 67, 69, 71, 72, 74];
        for (int rep = 0; rep < 4; rep++)
            for (int i = 0; i < 7; i++)
            {
                notes.Add(new SpcRecipes.SpcNote(0, t, t + 12000, true, Rec(1, P(low[i % low.Length]), EnvA1, EnvA2))); t += 16000;
                notes.Add(new SpcRecipes.SpcNote(0, t, t + 12000, true, Rec(2, P(high[i]), EnvA1, EnvA2))); t += 16000;
            }
        for (int i = 0; i < 6; i++) { notes.Add(new SpcRecipes.SpcNote(0, t, t + 12000, true, Rec(0, P(60 + i), 0xFF, 0xE0))); t += 16000; }
        for (int i = 0; i < 6; i++) notes.Add(new SpcRecipes.SpcNote(1, i * 20000, i * 20000 + 8000, true, Rec(0, 0x1000, EnvA1, EnvA2)));
        notes = notes.OrderBy(n => n.Start).ToList();
        snap.ListenNotes = notes;
        snap.ListenSeconds = t / 32000.0;
        return snap;
    }

    private static R Zones()
    {
        var r = new R();
        var snap = Game(out var notes);
        var facts = ZoneSuggest.FactsOf(snap);
        foreach (int s in new[] { 0, 1, 2 }) { var f = facts(s); r.Note.Add(f == null ? $"#{s}: no rip" : $"#{s}: {f.RootText}, tuning {f.TuneCents:+0;-0;0}, played {f.PlayedLo:0.0}..{f.PlayedHi:0.0}"); }
        var plan = ZoneSuggest.Suggest(snap, 1);
        r.Note.Add("suggested: " + plan.Text + $" (candidates {string.Join(",", plan.Candidates)})");
        r.Expect(plan.Spans.Select(s => s.Srcn).Order().SequenceEqual([1, 2]), $"the suggestion is {plan.Text}, expected samples 1 and 2 (sample 0 has another envelope)");
        r.Expect(plan.Spans.Count > 0 && plan.Spans[0].Lo == 0 && plan.Spans[^1].Hi == 127 && plan.Spans.Zip(plan.Spans.Skip(1)).All(p => p.Second.Lo == p.First.Hi + 1), $"the zones do not cover 0..127 without gaps: {plan.Text}");
        int wrong = 0, total = 0;
        foreach (var n in notes.Where(n => n.Voice == 0 && (n.Recipe.Srcn == 1 || n.Recipe.Srcn == 2)))
        {
            int key = (int)Math.Round(facts(n.Recipe.Srcn)!.KeyOf(n.Recipe.Pitch));
            int zi = plan.ZoneOf(key);
            total++;
            if (zi < 0 || plan.Spans[zi].Srcn != n.Recipe.Srcn) { if (wrong++ == 0) r.Fail.Add($"the game's note of sample {n.Recipe.Srcn} at key {key} lands in the zone of sample {(zi < 0 ? -1 : plan.Spans[zi].Srcn)} ({plan.Text})"); }
        }
        r.Note.Add($"{total - wrong} of {total} game notes land in their own sample's zone");
        // the plan's edits: drag the split, assign, remove; every edit keeps 0..127 covered
        var e = plan.Clone();
        if (e.Spans.Count == 2)
        {
            r.Expect(e.MoveSplit(0, 58) == null && e.Spans[0].Hi == 58 && e.Spans[1].Lo == 59, $"dragging the split to 58 gave {e.Text}");
            e.MoveSplit(0, 200);
            r.Expect(e.Spans[1].Lo == 127 && e.Spans[1].Hi == 127, $"a split dragged past the end leaves the upper zone {e.Spans[1].Lo}-{e.Spans[1].Hi}, expected one key");
            r.Expect(e.Assign(1, 99) != null, "a sample never heard on the instrument's voice (99) could be assigned");
            e = plan.Clone();
            r.Expect(e.Remove(e.Spans.FindIndex(s => s.Srcn == 1)) != null, "the ripped sample's own zone could be removed");
            r.Expect(e.Remove(e.Spans.FindIndex(s => s.Srcn == 2)) == null && e.Spans.Count == 1 && e.Spans[0].Lo == 0 && e.Spans[0].Hi == 127, $"removing sample 2's zone gave {e.Text}");
        }
        // a sample played alone: one zone 0..127
        var solo = ZoneSuggest.Suggest(snap, 0);
        r.Expect(!solo.Zoned && solo.Spans[0].Lo == 0 && solo.Spans[0].Hi == 127 && solo.Spans[0].Srcn == 0, $"sample 0 (no companion with its envelope) is suggested as {solo.Text}");
        return r;
    }

    /// <summary>The rip of sample 1 as the Instruments tab makes it, made a zoned preset of the suggestion.</summary>
    internal static PresetData? ZonedRip(out ZonePlan plan, out string? why)
    {
        var snap = Game(out var notes);
        plan = ZoneSuggest.Suggest(snap, 1);
        var g = new RipChecks.GameAt("Made-up zones game.sfc", new string('0', 40), 0, snap, notes);
        var d = RipChecks.Rip(g, 1, out _, out why);
        if (d == null) return null;
        why = ZoneSuggest.Build(d, plan, ZoneSuggest.FactsOf(snap));
        return why == null ? d : null;
    }

    private static R ZoneBuild()
    {
        var r = new R();
        var d = ZonedRip(out var plan, out string? why);
        if (d == null) { r.Fail.Add("no zoned rip: " + why); return r; }
        var snap = Game(out var notes);
        var facts = ZoneSuggest.FactsOf(snap);
        var bytes = PresetFile.TryWrite(d, out why);
        r.Expect(bytes != null, "the zoned rip cannot be written: " + why);
        if (bytes == null) return r;
        var back = PresetFile.Read(bytes);
        r.Expect(back.Ok && back.Data != null, "the zoned rip does not read back: " + back.Problem);
        if (back.Data == null) return r;
        var p = PresetPlayable.Build(back.Data, out why);
        r.Expect(p?.Snes != null && p.Zones != null && p.Zones.Zones.Length == plan.Spans.Count, $"the zoned rip does not play as {plan.Spans.Count} zones: {why}");
        if (p?.Zones == null) return r;
        r.Expect(back.Data.Rip?.Srcn.Order().SequenceEqual(plan.Spans.Select(s => s.Srcn).Distinct().Order()) == true && back.Data.Rip.BrrSha1.Length == back.Data.Rip.Srcn.Length, "the rip details do not list every zone's sample and its hash");
        var other = p.Zones.Zones.First(z => z.Srcn != 1);
        var of = facts(other.Srcn)!;
        r.Expect(other.Brr.AsSpan().SequenceEqual(snap.Aram.AsSpan(of.Origin, of.Brr.Length)) && other.Origin == of.Origin && other.Loop == of.LoopAddr, $"zone #{other.Srcn} does not carry the game's bytes and loop");
        // every game note: the zone that plays it, at its own key, writes the game's pitch register
        double worst = 0; int notesChecked = 0;
        foreach (var n in notes.Where(n => n.Voice == 0 && (n.Recipe.Srcn == 1 || n.Recipe.Srcn == 2)))
        {
            double key = facts(n.Recipe.Srcn)!.KeyOf(n.Recipe.Pitch);
            var z = p.Zones.Zones[p.Zones.Pick((int)Math.Round(key))];
            double reg = z.RootPitch * Math.Pow(2, (key - 60) / 12);
            worst = Math.Max(worst, Math.Abs(1200 * Math.Log2(reg / n.Recipe.Pitch)));
            notesChecked++;
        }
        r.Note.Add($"{notesChecked} game notes: worst pitch {worst:0.0} cents from the game's register");
        r.Expect(worst <= 5, $"a zone plays a game note {worst:0.0} cents from the game's pitch register");
        // the zone envelope: the plugin's sampler playing the zone vs a real S-DSP keyed with the game's ADSR (ENVX, every 533 samples, 1.5 s)
        var z0 = p.Zones.Zones.First(z => z.Srcn == 2);                  // (the looping sample: the one-shot ends before its envelope shows)
        var dsp = new NesEmulator.Snes.DSP_SFC((byte[])p.Snes!.Aram.Clone());
        var regs = (byte[])p.Snes.Dsp.Clone();
        for (int i = 0; i < 128; i++) dsp.Write(i, regs[i]);
        dsp.Write(0x4C, 0); dsp.Write(0x5C, 0); dsp.Write(0x6C, 0x20);
        dsp.Write(0x00, 0x7F); dsp.Write(0x01, 0x7F); dsp.Write(0x02, 0x00); dsp.Write(0x03, 0x10); dsp.Write(0x04, 2); dsp.Write(0x05, EnvA1); dsp.Write(0x06, EnvA2); dsp.Write(0x07, EnvGain);
        var truth = new List<double>();
        for (long t = 0; t < 1000; t++) dsp.RunSample();
        dsp.Write(0x4C, 1);
        for (long t = 0; t < 48000; t++) { dsp.RunSample(); if (t % 533 == 0) truth.Add(dsp.Regs[0x08]); }
        var s = new BrokenNes2.SnesSampler(p.Snes!, 32000);
        s.NoteOnZone(0, z0, z0.RootPitch, p.Zones.VolL, p.Zones.VolR, p.Zones.TickSamples);
        var got = new List<double>();
        var buf = new float[533 * 2];
        for (int f = 0; f < truth.Count; f++) { got.Add(s.Envx(0)); s.Render(buf, 533); }
        double wErr = 0; int at = 0;
        for (int f = 2; f < truth.Count; f++) { double e = Math.Abs(truth[f] - got[f]) / 127.0; if (e > wErr) { wErr = e; at = f; } }
        r.Expect(truth.Max() > 20 && got.Max() > 20, $"the envelope comparison heard nothing (game peak {truth.Max()}, zone peak {got.Max()})");
        r.Note.Add($"zone envelope vs the S-DSP's ADSR {EnvA1:X2}{EnvA2:X2} over 1.5 s: worst {wErr * 100:0.0} % (frame {at}: game {truth[at]}, zone {got[at]})");
        r.Expect(wErr <= 0.06, $"the zone's envelope differs from the game's hardware ADSR by {wErr * 100:0.0} % at frame {at} (game ENVX {truth[at]}, zone {got[at]})");
        // an older plugin: NOTE v6 unknown to it = the plain instrument plays (simulated by an unknown note version)
        var old = PresetFile.Read(bytes).Data!;
        old.NoteVersion = 99;
        var po = PresetPlayable.Build(old, out why);
        r.Expect(po?.Snes != null && po.Zones == null, "with the zones unreadable the preset does not play as the plain instrument: " + why);
        r.Expect(PresetNote.Describe(back.Data).Contains("key zone"), $"the preset does not describe its zones: '{PresetNote.Describe(back.Data)}'");
        return r;
    }

    private static R Dedup()
    {
        var r = new R();
        string dir = Path.Combine(Path.GetTempPath(), "bn2_libdup_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var snap = Game(out var notes);
            var g = new RipChecks.GameAt("Made-up zones game.sfc", new string('0', 40), 0, snap, notes);
            var store = new PresetStore(dir);
            var a = RipChecks.Rip(g, 1, out _, out string? why);
            if (a == null) { r.Fail.Add("no rip: " + why); return r; }
            r.Expect(LibraryDup.Find(store.Entries, a) == (null, null), "an empty library has a duplicate");
            r.Expect(store.Add(a).Ok, "the first rip was not added");
            store.Refresh(force: true);
            var again = RipChecks.Rip(g, 1, out _, out _)!;
            again.Name = "another name";
            var (same, variant) = LibraryDup.Find(store.Entries, again);
            r.Expect(same != null, "the same rip again (another name) is not found as the same sample and sound");
            // another envelope: a variant
            var env = RipChecks.Rip(g, 2, out _, out _, userRoot: 50)!;          // (the user moved the root: another tuning, the same sample)
            r.Expect(store.Add(RipChecks.Rip(g, 2, out _, out _)!).Ok, "sample 2's rip was not added");
            store.Refresh(force: true);
            var (s2, v2) = LibraryDup.Find(store.Entries, env);
            r.Expect(s2 == null && v2 != null, $"the same sample with another envelope is not a variant (same {s2?.Name}, variant {v2?.Name})");
            // another sample: nothing
            var b = RipChecks.Rip(g, 0, out _, out _)!;
            r.Expect(LibraryDup.Find(store.Entries, b) == (null, null), "another sample is called a duplicate");
            // the answers: "Use existing" writes nothing (the caller keeps the entry), "Save as new variant" writes one tagged variant
            int before = Directory.EnumerateFiles(dir, "*.bn2preset", SearchOption.AllDirectories).Count();
            LibraryDup.MarkVariant(env);
            var added = store.Add(env);
            r.Expect(added.Ok, "the variant was not added: " + added.Message);
            store.Refresh(force: true);
            int after = Directory.EnumerateFiles(dir, "*.bn2preset", SearchOption.AllDirectories).Count();
            r.Expect(after == before + 1 && store.Entries.Any(e => e.UserTags.Contains("variant")), $"Save as new variant: {before} -> {after} files, tagged {store.Entries.Count(e => e.UserTags.Contains("variant"))}");
            // a zoned rip of the same primary is a variant of the plain one (its samples differ: the key holds every zone's)
            var zoned = ZonedRip(out _, out _);
            if (zoned != null) r.Expect(PresetPrint.SampleKey(zoned) != PresetPrint.SampleKey(a), "a zoned rip has the same sample key as the plain rip of its first sample");
            r.Note.Add($"same: \"{same?.Name}\", variant of the envelope edit: \"{v2?.Name}\", {after} files at the end");
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        return r;
    }
}
