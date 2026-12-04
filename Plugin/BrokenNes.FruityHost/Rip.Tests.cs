// SNES instrument management, phases I1 + I3: `rip-test` (no DLL). Tests 1, 2, 3, 6 of the design's section 7 and the format / export checks, each with the deliberate bug it must catch.
//   rip-test [--smw rom] [--alttp rom] [--userlib folder] [--out folder] [--no-mutants]
// The ROMs default to the copies on this PC (never committed); a missing ROM is reported as NOT RUN, never as a pass. --userlib is a COPY of a preset library (the user's is never touched: the test hashes every
// file before and after). --out receives the ripped presets (a scratch folder: game samples never go into a repository) for the DLL compatibility check (selftest --only instr-compat).
using System.Security.Cryptography;
using System.Text;
using BrokenNes2;
using BrokenNes2.Instruments;
using BrokenNes2.Presets;
using BrokenNes2.Record;

namespace BrokenNes.FruityHost;

internal static partial class RipChecks
{
    private const string DefSmw = @"C:\Users\philt\OneDrive\Documents\PROJECTS\!!! Experiments\AI SMW Hacker\smw.smc";
    private const string DefAlttp = @"C:\Users\philt\OneDrive\Documents\PROJECTS\!!! Experiments\ARC-PEL\references\Legend of Zelda, The - A Link to the Past (U) [!].sfc";

    private sealed class R
    {
        public readonly List<string> Fail = new(), Note = new();
        public void Expect(bool ok, string why) { if (!ok) Fail.Add(why); }
    }

    /// <summary>A real game's state at a rip: the snapshot, the listen window, the game.</summary>
    internal sealed record GameAt(string Name, string Sha1, int Frame, SpcSnapshot Snap, List<SpcRecipes.SpcNote> Listen);

    private static string Arg(string[] a, string k, string d) { int i = Array.IndexOf(a, k); return i >= 0 && i + 1 < a.Length ? a[i + 1] : d; }

    public static int Test(string[] args)
    {
        string smw = Arg(args, "--smw", DefSmw), alttp = Arg(args, "--alttp", DefAlttp), userlib = Arg(args, "--userlib", ""), outDir = Arg(args, "--out", "");
        bool mutants = !args.Contains("--no-mutants");
        var games = new List<GameAt>();
        foreach (var (rom, frames) in new[] { (smw, 3600), (alttp, 3600) })
        {
            using var g = RipGame.Make(rom, null);
            if (g == null) { Console.WriteLine($"NOT RUN: no ROM at {rom}"); continue; }
            g.Run(frames);
            var snap = g.Snapshot();
            var listen = g.Listen();
            snap.ListenNotes = listen;                 // what Game.CaptureSpc hands the Runaway copy in the plugin
            games.Add(new GameAt(g.Name, g.Sha1, g.Frame, snap, listen));
        }
        var checks = new (string Id, Func<R> Run, int[] Mutants)[]
        {
            ("root", () => Root(games), [PresetMutants.RipRootOctaveOff, PresetMutants.RipTuneNotBaked, PresetMutants.RipLoopSnapIgnored]),
            ("envelope", () => Envelope(games), [PresetMutants.RipRingIgnored]),
            ("ramp", Ramp, [PresetMutants.RipRampDropped]),
            ("balance", () => Balance(games), [PresetMutants.RipKeepsGamePan]),
            ("format", () => Format(games), [PresetMutants.ExtrasDropped]),
            ("export", () => Export(games), [PresetMutants.ExportLoopDropped]),
            ("readonly-root", ReadOnlyRoot, [PresetMutants.ExtraRootWritable]),
            ("dedup", () => Dedup(userlib), [PresetMutants.DedupByteIdentity]),
        };
        int bad = 0;
        foreach (var c in checks)
        {
            PresetMutants.Active = 0;
            var r = c.Run();
            Console.WriteLine($"{(r.Fail.Count == 0 ? "PASS" : "FAIL")} {c.Id}");
            foreach (var n in r.Note) Console.WriteLine("    " + n);
            foreach (var f in r.Fail.Take(8)) Console.WriteLine("    FAIL: " + f);
            if (r.Fail.Count > 0) bad++;
            if (!mutants) continue;
            foreach (int m in c.Mutants)
            {
                PresetMutants.Active = m;
                var rm = c.Run();
                PresetMutants.Active = 0;
                bool caught = rm.Fail.Count > 0;
                Console.WriteLine($"    deliberate bug {m}: {(caught ? "CAUGHT" : "NOT CAUGHT")}{(caught ? " (" + rm.Fail[0] + ")" : "")}");
                if (!caught) bad++;
            }
        }
        if (outDir.Length > 0) WriteRips(games, outDir);
        Console.WriteLine(bad == 0 ? "rip-test: all passed" : $"rip-test: {bad} problem(s)");
        return bad == 0 ? 0 : 1;
    }

    // ---- helpers ----

    /// <summary>What the Instruments tab's "Send to Presets" makes, then the rip (PresetLibrary.Add does the same in the plugin).</summary>
    internal static PresetData? Rip(GameAt g, int srcn, out RipPlan? plan, out string? why, double? userRoot = null)
    {
        plan = null;
        var inst = new SnesInstruments(g.Snap).Read(srcn);
        if (inst == null) { why = "no sample " + srcn; return null; }
        var h = new InstrumentHistory(inst);
        var d = PresetMaker.Make(inst.Name, inst.Name, g.Name, g.Sha1, "As the game had it.", PresetFixtures.Created, InstrumentCodec.Pack(h.Current), InstrumentCodec.Pack(h.Clean), h.Serialize(), PresetContext.Of(g.Snap, h.Current), out why);
        if (d == null) return null;
        plan = PresetRip.Plan(g.Snap, g.Listen, srcn, g.Name, null, userRoot, out why);
        if (plan == null) return null;
        why = PresetRip.Apply(d, plan, g.Sha1, g.Frame);
        return why == null ? d : null;
    }

    /// <summary>The preset's sound (left channel, 32 kHz) for <paramref name="frames"/> samples: one note at FL key <paramref name="key"/> (cents from C5), or at a raw pitch register.</summary>
    private static float[] Play(PresetData d, double? keyCents, int rawPitch, int frames)
    {
        var p = PresetPlayable.Build(d, out _)!;
        var s = new SnesSampler(p.Snes!, 32000);
        if (keyCents is { } c) s.NoteOnCents(0, d.Index, c, 127, 127); else s.NoteOn(0, d.Index, rawPitch, 127, 127);
        var buf = new float[512 * 2];
        var o = new float[frames];
        for (int at = 0; at < frames; at += 512) { s.Render(buf, 512); for (int i = 0; i < 512 && at + i < frames; i++) o[at + i] = buf[2 * i]; }
        return o;
    }

    /// <summary>An independent pitch estimate (not RecRoot's YIN): the autocorrelation's highest peak past its first zero, then the shortest lag whose peak is within 10 % of it, refined by a parabola. Hz, clarity.</summary>
    internal static (double Hz, double Clarity) Acf(float[] x, int from, int n, int rate = 32000)
    {
        if (from + n > x.Length) n = x.Length - from;
        int maxLag = Math.Min(rate / 40, n / 2);
        var r = new double[maxLag + 1];
        double mean = 0; for (int i = 0; i < n; i++) mean += x[from + i]; mean /= n;
        for (int lag = 0; lag <= maxLag; lag++) { double s = 0; for (int i = 0; i + lag < n; i++) s += (x[from + i] - mean) * (x[from + i + lag] - mean); r[lag] = s / (n - lag); }
        if (r[0] <= 1e-12) return (0, 0);
        int z = 1; while (z < maxLag && r[z] > 0) z++;
        int best = -1; for (int l = Math.Max(z, rate / 6000); l < maxLag; l++) if (r[l] > r[l - 1] && r[l] >= r[l + 1] && (best < 0 || r[l] > r[best])) best = l;
        if (best < 0) return (0, 0);
        int pick = best;
        for (int l = Math.Max(z, rate / 6000); l < best; l++) if (r[l] > r[l - 1] && r[l] >= r[l + 1] && r[l] >= 0.9 * r[best]) { pick = l; break; }
        double a = r[pick - 1], b = r[pick], c = r[pick + 1], den = a - 2 * b + c, lagF = pick + (Math.Abs(den) > 1e-12 ? 0.5 * (a - c) / den : 0);
        return (rate / lagF, r[pick] / r[0]);
    }

    private static double Cents(double a, double b) => 1200 * Math.Log2(a / b);

    // ---- test 1: the root key on real game notes ----

    private static R Root(List<GameAt> games)
    {
        var r = new R();
        if (games.Count == 0) { r.Fail.Add("no game ROM: NOT RUN"); return r; }
        int judged = 0, skipped = 0, looped = 0;
        foreach (var g in games)
            foreach (int srcn in g.Listen.Where(n => !n.Recipe.Held).GroupBy(n => n.Recipe.Srcn).Where(x => x.Count() >= 3).Select(x => x.Key).OrderBy(x => x))
            {
                var d = Rip(g, srcn, out var plan, out string? why);
                if (d == null || plan == null) { r.Fail.Add($"{g.Name} sample {srcn}: no rip ({why})"); continue; }
                if (plan.Drum) { r.Note.Add($"{g.Name} sample {srcn}: no clear pitch, ripped as a drum"); skipped++; continue; }
                // a looping sample sounds harmonics of 32 kHz / loop length only: on a short loop the root must sit on one (whatever the playback estimate below can judge)
                if (PresetExport.Samples(d) is [var so, ..] && so.LoopOffset >= 0 && (so.Brr.Length - so.LoopOffset) / 9 * 16 is int loopLen and >= 16 and <= 512)
                {
                    double fLoop = 32000.0 / loopLen, h = Math.Max(1, Math.Round(plan.Root.Hz / fLoop)) * fLoop, off = Cents(plan.Root.Hz, h);
                    looped++;
                    r.Expect(Math.Abs(off) <= 10, $"{g.Name} sample {srcn}: root {plan.Root.Hz:0.0} Hz is {off:+0;-0} cents from {h:0.0} Hz, the nearest harmonic of its {loopLen}-sample loop");
                }
                int pmed = plan.Pitches.OrderBy(x => x).ElementAt(plan.Pitches.Length / 2);
                int key = (int)Math.Round(plan.KeyOf(pmed));
                var at1000 = Acf(Play(d, null, 0x1000, 24000), 6000, 16000);
                var atKey = Acf(Play(d, (key - 60) * 100.0, 0, 24000), 6000, 16000);
                if (at1000.Clarity < 0.6 || atKey.Clarity < 0.6 || at1000.Hz <= 0 || atKey.Hz <= 0) { r.Note.Add($"{g.Name} sample {srcn}: the independent estimate is not clear ({at1000.Clarity:0.00}/{atKey.Clarity:0.00}): not judged"); skipped++; continue; }
                double concert = 440 * Math.Pow(2, (key - 69) / 12.0);
                // the register key K plays on the preset, against the game's own register for the note (the tuning baked so the game's notes come back on their keys)
                var pp = PresetPlayable.Build(d, out _)!;
                int reg = new SnesSampler(pp.Snes!, 32000).PitchOf(srcn, (key - 60) * 100.0);
                double c1 = Cents(atKey.Hz, concert), c2 = Cents(reg, pmed) - 100 * (key - plan.KeyOf(pmed));
                judged++;
                r.Note.Add($"{g.Name} sample {srcn}: root {RecRoot.NoteName(plan.Root.Midi)} ({plan.Root.How}), the game's median note = key {RecRoot.NoteName(key)}; played there {atKey.Hz:0.0} Hz: {c1:+0;-0} cents from concert pitch, {c2:+0;-0} cents of register error");
                r.Expect(Math.Abs(c1) <= 50, $"{g.Name} sample {srcn}: key {key} plays {atKey.Hz:0.0} Hz, {c1:+0;-0} cents from its concert pitch {concert:0.0} Hz");
                r.Expect(Math.Abs(c2) <= 50, $"{g.Name} sample {srcn}: key {key} plays register ${reg:X4}, {c2:+0;-0} cents off the game's ${pmed:X4} moved to the key");
            }
        r.Expect(judged >= 3, $"only {judged} pitched samples could be judged ({skipped} skipped)");
        r.Note.Add($"{looped} short-loop samples checked against their loop's harmonics");
        return r;
    }

    // ---- test 2: the envelope from the listen window ----

    private static R Envelope(List<GameAt> games)
    {
        var r = new R();
        if (games.Count == 0) { r.Fail.Add("no game ROM: NOT RUN"); return r; }
        int notAtFreeze = 0, judged = 0;
        foreach (var g in games)
        {
            foreach (var grp in g.Listen.Where(n => !n.Recipe.Held).GroupBy(n => n.Recipe.Srcn))
            {
                var counts = grp.GroupBy(n => (n.Recipe.Adsr1, n.Recipe.Adsr2, n.Recipe.Gain)).Select(x => (x.Key, N: x.Count())).ToList();
                int top = counts.Max(x => x.N);
                var d = Rip(g, grp.Key, out var plan, out string? why);
                if (d == null) { r.Fail.Add($"{g.Name} sample {grp.Key}: {why}"); continue; }
                var c = InstrumentCodec.Unpack(d.Clean, out _)!;
                var env = (c.Get("env.adsr") << 7 | c.Get("env.dr") << 4 | c.Get("env.ar"), c.Get("env.sl") << 5 | c.Get("env.sr"), c.Get("gain.mode") << 7 | c.Get("gain.curve") << 5 | c.Get("gain.rate"));
                bool atFreeze = g.Snap.TryGameEnvelope(grp.Key, out _, out _, out _);
                if (!atFreeze) notAtFreeze++;
                judged++;
                r.Expect(counts.Any(x => x.N == top && x.Key == env), $"{g.Name} sample {grp.Key}: the preset's envelope {env.Item1:X2}/{env.Item2:X2}/{env.Item3:X2} is not the window's most common ({string.Join(", ", counts.Where(x => x.N == top).Select(x => $"{x.Key.Adsr1:X2}/{x.Key.Adsr2:X2}/{x.Key.Gain:X2} x{x.N}"))}){(atFreeze ? "" : ", and no voice held it at the freeze")}");
                r.Expect(plan!.EnvFromRing && plan.EnvSource.Contains($"of the {grp.Count()} note"), $"{g.Name} sample {grp.Key}: the dialog line does not say where the envelope came from ('{plan.EnvSource}')");
            }
            // a sample the game did not play in the window and no voice held: the default, said in words
            foreach (var info in g.Snap.Instruments().Where(i => !g.Listen.Any(n => n.Recipe.Srcn == i.Slot) && !g.Snap.TryGameEnvelope(i.Slot, out _, out _, out _)).Take(2))
            {
                var d = Rip(g, info.Slot, out var plan, out _);
                if (d == null) continue;
                r.Expect(plan!.EnvDefault && plan.EnvSource.Contains("did not play"), $"{g.Name} sample {info.Slot} never played: the dialog should say the envelope is a default ('{plan.EnvSource}')");
            }
        }
        r.Note.Add($"{judged} samples judged, {notAtFreeze} of them held by no voice when the game froze (the freeze alone gives those the organ default)");
        r.Expect(notAtFreeze >= 1, "no sample in the window was silent at the freeze: the ring is not shown to matter");
        return r;
    }

    // ---- test 3: a software GAIN ramp (synthetic: no game on this PC ramps GAIN in the windows scanned) ----

    /// <summary>The made-up ramp game (voice 0 keyed in GAIN mode at direct $7F, a software fade to $14 over one second, held, key-off at 1.6 s) and its rip: a one-zone v6 preset.</summary>
    internal static (PresetData? D, RipPlan? Plan, string? Why, SpcSnapshot Snap, byte[] Regs, List<(long T, byte Reg, byte Val)> Writes, int Srcn) RampRip()
    {
        var snap = ImodelData.SnesWithSamples();
        var info = snap.Instruments().FirstOrDefault(i => i.Loops);
        if (info.Blocks == 0) return (null, null, "the made-up sound memory has no looping sample", snap, [], [], -1);
        int srcn = info.Slot;
        var writes = new List<(long T, byte Reg, byte Val)> { (100, 0x00, 0x60), (100, 0x01, 0x60), (100, 0x02, 0x00), (100, 0x03, 0x10), (100, 0x04, (byte)srcn), (100, 0x05, 0x00), (100, 0x07, 0x7F), (1000, 0x4C, 0x01) };
        for (int k = 1; k <= 62; k++) writes.Add((1000 + k * 512, 0x07, (byte)Math.Round(127 - (127 - 20) * k / 62.0)));
        long koff = 1000 + (long)(1.6 * 32000);
        writes.Add((koff, 0x5C, 0x01));
        long end = koff + 32000;
        var log = new SpcWriteLog();
        var regs = (byte[])snap.Dsp.Clone();
        regs[0x4C] = 0; regs[0x5C] = 0; regs[0x6C] = 0x20; for (int v = 0; v < 8; v++) regs[v * 16 + 8] = 0;
        log.Begin(regs);
        foreach (var (t, reg, val) in writes) log.OnWrite(reg, val, t);
        var now = (byte[])regs.Clone(); foreach (var (_, reg, val) in writes) now[reg] = val; now[0x08] = 0;
        var notes = SpcRecipes.Notes(log, end, (long)(20 * 32000), now, out _, out _);
        var g = new GameAt("Made-up ramp game.sfc", new string('0', 40), 0, new SpcSnapshot((byte[])snap.Aram.Clone(), regs), notes);
        var d = Rip(g, srcn, out var plan, out string? why);
        return (d, plan, why, snap, regs, writes, srcn);
    }

    private static R Ramp()
    {
        var r = new R();
        var (d, plan, why, snap, regs, writes, srcn) = RampRip();
        if (d == null) { r.Fail.Add("no rip: " + why); return r; }
        r.Note.Add(plan!.RampNote.Length > 0 ? plan.RampNote : "(no ramp found)");

        // the game's real level: the same writes on an S-DSP, ENVX every 533 samples (one frame)
        var dsp = new NesEmulator.Snes.DSP_SFC((byte[])snap.Aram.Clone());
        for (int i = 0; i < 128; i++) dsp.Write(i, regs[i]);
        var truth = new List<double>();
        int wi = 0; var sorted = writes.OrderBy(w => w.T).ToList();
        for (long t = 0; t < 1000 + 32000; t++)
        {
            while (wi < sorted.Count && sorted[wi].T <= t) { dsp.Write(sorted[wi].Reg, sorted[wi].Val); wi++; }
            dsp.RunSample();
            if (t >= 1000 && (t - 1000) % 533 == 0) truth.Add(dsp.Regs[0x08]);
        }
        // the preset: one note as the plugin plays it (a zone note when the preset has zones), ENVX every 533 samples
        var p = PresetPlayable.Build(d, out _)!;
        var s = new SnesSampler(p.Snes!, 32000);
        if (p.Zones is { } zs) s.NoteOnZone(0, zs.Zones[0], zs.Zones[0].RootPitch, zs.VolL, zs.VolR, zs.TickSamples);
        else s.NoteOnCents(0, srcn, 0, 127, 127);
        var got = new List<double>();
        var buf = new float[533 * 2];
        for (int f = 0; f < truth.Count; f++) { got.Add(s.Envx(0)); s.Render(buf, 533); }
        double pt = truth.Max(), pg = got.Max();
        double worst = 0; int at = 0;
        for (int f = 2; f < truth.Count; f++) { double e = Math.Abs(truth[f] / pt - got[f] / Math.Max(1, pg)); if (e > worst) { worst = e; at = f; } }
        r.Note.Add($"rendered level vs the game's over the first second: worst {worst * 100:0.0} % (frame {at})");
        r.Expect(worst <= 0.05, $"the preset's level differs from the game's by {worst * 100:0.0} % at frame {at} (game {truth[at]}, preset {got[at]})");
        r.Expect(p.Zones != null && PresetNote.Describe(d).Contains("key zone"), "the ramp did not become the preset's envelope");
        return r;
    }

    // ---- test 5 (the pure half): the new fields, their mirror, and blobs beside zones ----

    // ---- the balance (2026-12-03, the user: "centre them, i can pan in fl") ----

    /// <summary>Every rip is CENTRED: equal left / right weights at the louder side's level, positive both; the game's own most common balance (counted here from the listen window, apart from the rip) is in
    /// the rip details. Through Send to Presets (PresetRip.Apply over the Instruments tab's copy), the direct rip (SnesRip.MakePreset) and the file; plus a sample the game was not heard with whose copy is panned
    /// and phase-inverted (40 / -100: centred at 100 / 100, the details keep 40 / -100). Needs at least one sample the game pans, else it proved nothing.</summary>
    private static R Balance(List<GameAt> games)
    {
        var r = new R();
        if (games.Count == 0) { r.Fail.Add("no game ROM: NOT RUN"); return r; }
        int judged = 0, panned = 0;
        foreach (var g in games)
            foreach (var grp in g.Listen.Where(n => !n.Recipe.Held).GroupBy(n => n.Recipe.Srcn).OrderBy(x => x.Key))
            {
                int srcn = grp.Key;
                var heard = grp.Select(n => SnesRip.Balance(n.Recipe.VolL, n.Recipe.VolR)).Where(b => b != (0, 0)).GroupBy(b => b).OrderByDescending(x => x.Count()).ThenBy(x => ((x.Key.L + 128) << 8) | (x.Key.R + 128))
                    .Select(x => ((int L, int R)?)x.Key).FirstOrDefault() ?? (127, 127);
                int louder = Math.Min(127, Math.Max(Math.Abs(heard.L), Math.Abs(heard.R)));
                var d = Rip(g, srcn, out var plan, out string? why);
                if (d == null || plan == null) continue;          // (a slot that is not a well-formed sample: the root check reports those)
                judged++;
                if (heard.L != heard.R || heard.L < 0) panned++;
                var inst = InstrumentCodec.Unpack(d.Instrument, out _)!;
                r.Expect(inst.Get("vol.l") == louder && inst.Get("vol.r") == louder, $"{g.Name} #{srcn} (Send to Presets): balance {inst.Get("vol.l")}/{inst.Get("vol.r")}, centred at the louder side is {louder}/{louder} (the game's {heard.L}/{heard.R})");
                r.Expect(d.Rip?.GameVol is [var gl, var gr] && (gl, gr) == heard, $"{g.Name} #{srcn}: the rip details keep the game's balance as [{string.Join(", ", d.Rip?.GameVol ?? [])}], the game's is {heard.L}/{heard.R}");
                r.Expect(plan.Balance.StartsWith("centred", StringComparison.Ordinal) && plan.Balance.Contains($"game: {heard.L}/{heard.R}"), $"{g.Name} #{srcn}: the rip dialog says the balance is '{plan.Balance}'");
                var md = SnesRip.MakePreset(g.Snap, plan.Facts, plan.Name, g.Name, g.Sha1, PresetFixtures.Created, g.Frame, 30, out why);
                var mi = md == null ? null : InstrumentCodec.Unpack(md.Instrument, out _);
                r.Expect(mi != null && mi.Get("vol.l") == louder && mi.Get("vol.r") == louder && md!.Rip?.GameVol is [var ml, var mr] && (ml, mr) == heard,
                    $"{g.Name} #{srcn} (direct rip): balance {mi?.Get("vol.l")}/{mi?.Get("vol.r")}, game [{string.Join(", ", md?.Rip?.GameVol ?? [])}], expected {louder}/{louder} and {heard.L}/{heard.R}");
                // the software ramp's zone block is centred too (its own weights)
                if (PresetNote.ZonesOf(d) is { } zs) r.Expect(zs.VolL == zs.VolR && zs.VolL >= 0, $"{g.Name} #{srcn}: the ramp's zone weights {zs.VolL}/{zs.VolR} are not centred");
                if ((heard.L != heard.R || heard.L < 0) && r.Note.Count < 12) r.Note.Add($"{g.Name} #{srcn}: the game's {heard.L}/{heard.R} -> {inst.Get("vol.l")}/{inst.Get("vol.r")}");
            }
        // not heard: the Instruments tab's copy of a panned, phase-inverted voice; the rip centres it on its magnitude
        var g0 = games[0];
        int slot = g0.Snap.Instruments().First().Slot;
        var ci = new SnesInstruments(g0.Snap).Read(slot);
        if (ci == null) r.Fail.Add("no sample to try the unheard balance on");
        else
        {
            ci.Field("vol.l")!.Value = 40; ci.Field("vol.r")!.Value = -100;
            var h = new InstrumentHistory(ci);
            var d = PresetMaker.Make(ci.Name, ci.Name, g0.Name, g0.Sha1, "", PresetFixtures.Created, InstrumentCodec.Pack(h.Current), InstrumentCodec.Pack(h.Clean), h.Serialize(), PresetContext.Of(g0.Snap, h.Current), out string? why);
            var f = SnesRip.Analyse(g0.Snap, slot, null, out why);
            string? problem = d == null || f == null ? why : PresetRip.Apply(d, RipPlan.From(f, g0.Name, "unheard", 30), g0.Sha1, g0.Frame);
            var ui = d == null ? null : InstrumentCodec.Unpack(d.Instrument, out _);
            r.Expect(problem == null && ui != null && ui.Get("vol.l") == 100 && ui.Get("vol.r") == 100 && d!.Rip?.GameVol is [40, -100],
                $"a sample the game was not heard with, its copy at 40 / -100: rip balance {ui?.Get("vol.l")}/{ui?.Get("vol.r")}, game [{string.Join(", ", d?.Rip?.GameVol ?? [])}], expected 100/100 and 40/-100 ({problem})");
            // the user's own left / right edit in the Instruments tab wins over the centring, and the dialog / notes say the preset's real balance (not "centred")
            var h3 = new InstrumentHistory(ci);
            h3.Do(new InstrumentOp(OpKind.Set, "vol.l", 90, 0, 0, 0, null));
            h3.Do(new InstrumentOp(OpKind.Set, "vol.r", 20, 0, 0, 0, null));
            var d3 = PresetMaker.Make(ci.Name, ci.Name, g0.Name, g0.Sha1, "", PresetFixtures.Created, InstrumentCodec.Pack(h3.Current), InstrumentCodec.Pack(h3.Clean), h3.Serialize(), PresetContext.Of(g0.Snap, h3.Current), out why);
            var p3 = f == null ? null : RipPlan.From(f, g0.Name, "user pan", 30);
            string? problem3 = d3 == null || p3 == null ? why : PresetRip.Apply(d3, p3, g0.Sha1, g0.Frame);
            var u3 = d3 == null ? null : InstrumentCodec.Unpack(d3.Instrument, out _);
            r.Expect(problem3 == null && u3 != null && u3.Get("vol.l") == 90 && u3.Get("vol.r") == 20 && p3!.Balance.StartsWith("90/20 (game: 40/-100)", StringComparison.Ordinal) && d3!.Notes.Contains("Balance: 90/20 (game: 40/-100)."),
                $"the user's own pan 90/20 over a 40/-100 copy: preset {u3?.Get("vol.l")}/{u3?.Get("vol.r")}, dialog '{p3?.Balance}' ({problem3})");
        }
        // heard with a surround (negative, phase-inverted) volume: no game on this PC was heard doing it, so the first heard sample's summary is given one (-127 / 64, the louder side inverted)
        var gs = games.FirstOrDefault(x => x.Listen.Any(n => !n.Recipe.Held));
        if (gs != null)
        {
            var uses = SnesRip.Summarise(gs.Listen);
            var su = uses.Values.Where(u => u.Balances.Count > 0).OrderBy(u => u.Srcn).Select(u => (SrcnUse?)u).FirstOrDefault(u => SnesRip.Analyse(gs.Snap, u!.Srcn, u, out _) != null);
            if (su == null) r.Fail.Add("no heard sample to try a surround volume on");
            else
            {
                su.Balances.Clear(); su.Balances[(-127 + 128) << 8 | (64 + 128)] = su.Notes;
                var sf = SnesRip.Analyse(gs.Snap, su.Srcn, su, out string? swhy);
                r.Expect(sf != null && sf.WeightsHeard && (sf.WeightL, sf.WeightR) == (127, 127) && (sf.GameL, sf.GameR) == (-127, 64),
                    $"{gs.Name} #{su.Srcn} heard at -127 / 64 (surround): weights {sf?.WeightL}/{sf?.WeightR}, game {sf?.GameL}/{sf?.GameR}, expected 127/127 and -127/64 ({swhy})");
                var sd = sf == null ? null : SnesRip.MakePreset(gs.Snap, sf, "surround", gs.Name, gs.Sha1, PresetFixtures.Created, gs.Frame, 30, out swhy);
                var si = sd == null ? null : InstrumentCodec.Unpack(sd.Instrument, out _);
                r.Expect(si != null && si.Get("vol.l") == 127 && si.Get("vol.r") == 127 && sd!.Rip?.GameVol is [-127, 64] && PresetFile.TryWrite(sd, out _) is { } sb && PresetFile.Read(sb).Data?.Rip?.GameVol is [-127, 64],
                    $"{gs.Name} #{su.Srcn} surround (direct rip): balance {si?.Get("vol.l")}/{si?.Get("vol.r")}, game [{string.Join(", ", sd?.Rip?.GameVol ?? [])}] ({swhy})");
                r.Expect(SnesRip.Centre(-128, 0) == (127, 127) && SnesRip.Centre(0, 0) == (0, 0) && SnesRip.Centre(-40, -90) == (90, 90), "SnesRip.Centre: -128 / 0, 0 / 0 or -40 / -90 not centred on the magnitude");
                if (sf != null) r.Note.Add($"surround (heard -127/64, made up on {gs.Name} #{su.Srcn}) -> {sf.WeightL}/{sf.WeightR}");
            }
        }
        r.Note.Add($"{judged} samples ripped, {panned} of them panned by the game, all centred at the louder side's level");
        r.Expect(panned > 0, "no sample the game pans: the balance check proved nothing");
        return r;
    }

    private static R Format(List<GameAt> games)
    {
        var r = new R();
        var snap = ImodelData.SnesWithSamples();
        var g = games.FirstOrDefault() ?? new GameAt("Made-up.sfc", new string('0', 40), 0, snap, []);
        int srcn = g.Listen.GroupBy(n => n.Recipe.Srcn).OrderByDescending(x => x.Count()).Select(x => x.Key).DefaultIfEmpty(g.Snap.Instruments().First().Slot).First();
        var d = Rip(g, srcn, out _, out string? why);
        if (d == null) { r.Fail.Add("no rip: " + why); return r; }
        d.UserTags = ["piano", "album-candidate"]; d.Favourite = true; d.Rating = 4;
        // zones + recipes + a captured note together
        var recipes = SpcRecipes.Derive(new SpcWriteLog(), 0, 0, g.Snap.Dsp, out _);
        var withAll = d.Copy();
        var rec = new SpcRecipe { Srcn = srcn, Adsr1 = 0xFF, Adsr2 = 0xE0, Gain = 0x7F, VolL = 100, VolR = 100, Pitch = 0x1000, Uses = 1, LengthSamples = 3200 };
        PresetNote.Attach(withAll, [rec], srcn);
        var z = new SnesZones { Zones = [new SnesZone { KeyLo = 0, KeyHi = 127, Srcn = srcn, RootPitch = 0x1000, Vol = 64, EnvY = [64], EnvX = [0], Sus = 0 }] };
        PresetNote.AttachZones(withAll, z);
        var bytes = PresetFile.TryWrite(withAll, out string? wp);
        if (bytes == null) { r.Fail.Add("cannot write: " + wp); return r; }
        var back = PresetFile.Read(bytes);
        r.Expect(back.Ok, "the new preset does not read back: " + back.Problem);
        if (back.Data is { } b)
        {
            r.Expect(b.Root != null && Math.Abs(b.Root.Midi - d.Root!.Midi) < 0.002 && b.Root.How == d.Root.How, "the root did not survive");
            r.Expect(b.Rip != null && b.Rip.BrrSha1.Length == 1 && b.Rip.BrrSha1[0] == SnesRip.Sha1Hex(InstrumentCodec.Unpack(b.Instrument, out _)!.Blobs[0].Data) && b.Rip.Aram.Length == 1, "the rip details / the BRR's SHA-1 (the album's pin) did not survive");
            r.Expect(b.UserTags.SequenceEqual(d.UserTags) && b.Favourite && b.Rating == 4, "the user tags / library notes did not survive");
            r.Expect(b.Rip != null && b.Rip.GameVol.Length == 2 && b.Rip.GameVol.SequenceEqual(d.Rip!.GameVol), "the game's balance (rip.gameVol) did not survive");
            r.Expect(PresetNote.ZonesOf(b) != null && PresetNote.SnesList(b) is { Length: 1 }, "zones and recipes do not live together (NOTE v6 + GRC1)");
            r.Expect(PresetFile.TryWrite(b, out _)!.AsSpan().SequenceEqual(bytes), "read -> write is not byte for byte");
        }
        // an older plugin's rename: it rewrites the header without the new fields and keeps unknown blobs: the fields come back from XMD1
        var old = OldRewrite(bytes, "Renamed by an older plugin");
        var ob = PresetFile.Read(old);
        r.Expect(ob.Ok && ob.Data!.Name == "Renamed by an older plugin" && ob.Data.Root != null && ob.Data.UserTags.Length == 2 && ob.Data.Rip != null, $"after an older plugin's rename the new fields are lost ({ob.Problem ?? "root " + (ob.Data?.Root != null) + ", tags " + ob.Data?.UserTags.Length})");
        // a preset with none of it writes exactly what the format wrote before (no XMD1, no new header keys)
        var plain = PresetFixtures.Make(PresetFixtures.Synthetic().First(s => s.Name == "snes-samples"), PresetFixtures.Instruments(PresetFixtures.Synthetic().First(s => s.Name == "snes-samples"))[0], 0, 1);
        var pb = PresetFile.TryWrite(plain, out _)!;
        string head = Encoding.UTF8.GetString(pb, 12, BitConverter.ToInt32(pb, 8));
        r.Expect(!head.Contains("\"root\"") && !head.Contains("userTags") && IndexOf(pb, "XMD1") < 0, "a preset without the new fields carries them anyway");
        r.Note.Add($"new preset {bytes.Length:N0} bytes: header + INS1/CLN1/HIS1/CTX1/NOTE v6 + GRC1 + XMD1");
        return r;
    }

    internal static int IndexOf(byte[] b, string tag) { var t = Encoding.ASCII.GetBytes(tag); for (int i = 0; i + 4 <= b.Length; i++) if (b.AsSpan(i, 4).SequenceEqual(t)) return i; return -1; }

    /// <summary>What a plugin made before 2026-12-03 does on a rename: the header written again from the fields it knows, every blob kept, the checksum again.</summary>
    internal static byte[] OldRewrite(byte[] file, string newName)
    {
        int hl = BitConverter.ToInt32(file, 8);
        var json = System.Text.Json.Nodes.JsonNode.Parse(file.AsSpan(12, hl))!.AsObject();
        foreach (var k in new[] { "root", "rip", "userTags", "library" }) json.Remove(k);
        json["name"] = newName;
        var head = Encoding.UTF8.GetBytes(json.ToJsonString());
        var o = new List<byte>();
        o.AddRange(file.AsSpan(0, 8).ToArray()); o.AddRange(BitConverter.GetBytes(head.Length)); o.AddRange(head);
        o.AddRange(file.AsSpan(12 + hl, file.Length - 4 - 12 - hl).ToArray());
        var arr = o.ToArray();
        return [.. arr, .. BitConverter.GetBytes(InstrumentCrc.Of(arr))];
    }

    // ---- the export: .bn2preset / .wav / .brr ----

    private static R Export(List<GameAt> games)
    {
        var r = new R();
        var g = games.FirstOrDefault();
        if (g == null) { r.Fail.Add("no game ROM: NOT RUN"); return r; }
        var pick = g.Listen.GroupBy(n => n.Recipe.Srcn).Select(x => x.Key).FirstOrDefault(s => g.Snap.Instruments().Any(i => i.Slot == s && i.Loops));
        var d = Rip(g, pick, out var plan, out string? why);
        if (d == null) { r.Fail.Add("no rip: " + why); return r; }
        var file = PresetFile.TryWrite(d, out _)!;
        string dir = Path.Combine(Path.GetTempPath(), "bn2-export-" + Guid.NewGuid().ToString("N"));
        var (files, problem) = PresetExport.WriteAll(d, file, dir, d.Name);
        r.Expect(problem == null && files.Count == 4, $"export wrote {files.Count} files ({problem})");
        if (files.Count < 4) return r;
        r.Expect(File.ReadAllBytes(files[0]).AsSpan().SequenceEqual(file), "the exported .bn2preset is not the preset byte for byte");
        var inst = InstrumentCodec.Unpack(d.Instrument, out _)!;
        r.Expect(File.ReadAllBytes(files[2]).AsSpan().SequenceEqual(inst.Blobs[0].Data), "the .brr is not the game's bytes");
        var wav = File.ReadAllBytes(files[1]);
        int sm = IndexOf(wav, "smpl"), da = IndexOf(wav, "data");
        r.Expect(sm > 0 && da > 0 && BitConverter.ToInt32(wav, 24) == 32000, "the .wav has no smpl chunk or is not 32 kHz");
        if (sm > 0 && da > 0)
        {
            int unity = BitConverter.ToInt32(wav, sm + 8 + 12), loops = BitConverter.ToInt32(wav, sm + 8 + 28);
            int loopOff = PresetPrint.LoopOffset(inst.Blobs[0].Data, inst.Origin, inst.Get("loop.addr"));
            r.Expect(unity == (int)Math.Floor(plan!.Root.Midi + 1e-9), $"the .wav's unity note {unity} is not the root {plan.Root.Midi:0.00}");
            r.Expect(loops == 1 && BitConverter.ToInt32(wav, sm + 8 + 36 + 8) == loopOff / 9 * 16, $"the .wav's loop is not the sample's (loops {loops})");
            // the PCM is the S-DSP's decode: the same samples Runaway plays at $1000 (RecRoot.Decode, the bit-exact decoder Record checks)
            var pcm = RecRoot.Decode(inst.Blobs[0].Data, loopOff, inst.Blobs[0].Data.Length / 9 * 16, out _);
            r.Expect(BitConverter.ToInt32(wav, da + 4) == pcm.Length * 2 && Enumerable.Range(0, pcm.Length).All(i => BitConverter.ToInt16(wav, da + 8 + 2 * i) == pcm[i]), "the .wav's samples are not the decoded BRR");
        }
        var info = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(files[3])).RootElement;
        r.Expect(info.GetProperty("loops").GetBoolean() && info.GetProperty("brrSha1").GetString() == d.Rip!.BrrSha1[0], "the .brr.json does not describe the loop or the BRR's SHA-1");
        // a second export of the same name does not overwrite the first set
        var (again, p2) = PresetExport.WriteAll(d, file, dir, d.Name);
        r.Expect(p2 == null && again.Count == 4 && again.All(f => !files.Contains(f)), "a second export overwrote the first");
        r.Note.Add($"exported {string.Join(", ", files.Select(Path.GetFileName))}");
        try { Directory.Delete(dir, true); } catch (IOException) { }
        return r;
    }

    // ---- section 4: an extra root is read-only ----

    private static R ReadOnlyRoot()
    {
        var r = new R();
        string dir = Path.Combine(Path.GetTempPath(), "bn2-roroot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var src = PresetFixtures.Synthetic().First(s => s.Name == "snes-samples");
        var d = PresetFixtures.Make(src, PresetFixtures.Instruments(src)[0], 0, 1, "Album piano");
        new PresetStore(dir).Add(d);
        string Hash() => string.Join(",", Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Order().Select(f => Path.GetFileName(f) + ":" + Convert.ToHexString(SHA1.HashData(File.ReadAllBytes(f)))));
        string before = Hash();
        var ro = new PresetStore(dir, readOnly: true);
        ro.Refresh(true);
        string id = ro.Entries[0].Id;
        r.Expect(ro.Entries.Count == 1 && ro.Load(id, out _).Ok, "the read-only root does not list or load its preset");
        r.Expect(!ro.Rename(id, "x").Ok && !ro.Delete(id).Ok && !ro.SetUserTags(id, ["t"]).Ok && !ro.Add(d).Ok, "a read-only root accepted a write");
        r.Expect(Hash() == before, "the read-only root's files changed");
        try { Directory.Delete(dir, true); } catch (IOException) { }
        return r;
    }

    // ---- test 6: duplicates on a copy of a real library ----

    private static R Dedup(string folder)
    {
        var r = new R();
        if (folder.Length == 0 || !Directory.Exists(folder)) { r.Note.Add("NOT RUN on a real library (no --userlib copy); the made-up one only"); }
        // made-up: the same sample twice with another name and time (same), once with another envelope (variant), and another sample
        string dir = Path.Combine(Path.GetTempPath(), "bn2-dedup-" + Guid.NewGuid().ToString("N"));
        var st = new PresetStore(dir);
        var src = PresetFixtures.Synthetic().First(s => s.Name == "snes-samples");
        var inst = PresetFixtures.Instruments(src);
        var a = PresetFixtures.Make(src, inst[0], 0, 1, "Piano"); st.Add(a);
        var a2 = a.Copy(); a2.Name = "Piano again"; a2.CreatedUnix += 100; st.Add(a2);
        var v = PresetFixtures.Make(src, inst[0], 2, 7, "Piano corrupted"); st.Add(v);
        st.Add(PresetFixtures.Make(src, inst[1], 0, 1, "Other"));
        st.Refresh(true);
        var groups = st.Duplicates();
        bool sampleSame = v.Instrument.AsSpan().SequenceEqual(a.Instrument) || PresetPrint.Samples(v).SequenceEqual(PresetPrint.Samples(a));
        r.Expect(groups.Count == 1 && groups[0].Duplicates.Length == 1 && groups[0].Keep.Name == "Piano" && groups[0].Variants.Length == (sampleSame ? 1 : 0), $"made-up library: {groups.Count} groups ({string.Join("; ", groups.Select(x => $"{x.Keep.Name}: {x.Duplicates.Length} same, {x.Variants.Length} variants"))})");
        try { Directory.Delete(dir, true); } catch (IOException) { }
        if (folder.Length == 0 || !Directory.Exists(folder)) return r;

        string Hash() => string.Join(",", Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order().Select(f => Path.GetFileName(f) + ":" + Convert.ToHexString(SHA1.HashData(File.ReadAllBytes(f)))));
        string before = Hash();
        var lib = new PresetStore(folder, readOnly: true);
        lib.Refresh(true);
        int files = lib.Entries.Count, distinct = lib.DistinctInstruments(), sets = lib.DistinctInstruments(samplesOnly: true);
        r.Note.Add($"{distinct} distinct instruments = {sets} sample sets + variants; {lib.Entries.Count(e => e.SampleKey.Length == 0)} presets are not SNES samples (counted one each)");
        var dg = lib.Duplicates();
        r.Note.Add($"real library copy: {files} files, {dg.Count} groups with duplicates ({dg.Sum(x => x.Duplicates.Length)} same, {dg.Sum(x => x.Variants.Length)} variants)");
        foreach (var x in dg.Take(6)) r.Note.Add($"  keep \"{x.Keep.Name}\": same {string.Join(", ", x.Duplicates.Select(e => "\"" + e.Name + "\""))}{(x.Variants.Length > 0 ? "; variants " + string.Join(", ", x.Variants.Select(e => "\"" + e.Name + "\"")) : "")}");
        r.Expect(distinct == 19, $"the real library copy should hold 19 distinct instruments (the design's survey), found {distinct}");
        r.Expect(Hash() == before, "the library copy changed");
        return r;
    }

    // ---- the ripped presets, for the DLL check (scratch only) ----

    private static void WriteRips(List<GameAt> games, string dir)
    {
        Directory.CreateDirectory(dir);
        int n = 0;
        foreach (var g in games)
            foreach (int srcn in g.Listen.GroupBy(x => x.Recipe.Srcn).Where(x => x.Count() >= 3).Select(x => x.Key).Take(3))
            {
                var d = Rip(g, srcn, out _, out _);
                if (d == null) continue;
                d.UserTags = ["rip-test"];
                var b = PresetFile.TryWrite(d, out _);
                if (b != null) { File.WriteAllBytes(Path.Combine(dir, $"{PresetStore.SafeFileName(d.Name)} s{srcn}.bn2preset"), b); n++; }
            }
        Console.WriteLine($"wrote {n} ripped presets to {dir}");
    }
}
