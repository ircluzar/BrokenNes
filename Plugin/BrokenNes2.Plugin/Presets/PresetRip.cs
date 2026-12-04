// SNES instrument management (2026-12-03, docs/projects/snes-instrument-management.md sections 2-4): the preset side of a rip.
//   - PresetPrint: a sample's fingerprint (its BRR bytes + loop offset) and what else makes the sound: THE one duplicate definition (section 2.4) for the library's Dups filter, the rip dialog's duplicate line,
//     the test hook's "already in the library" and the distinct-instrument count;
//   - RipPlan: what the rip dialog shows and saves, made from the one planner's decisions (Instruments/SnesRip.cs Analyse);
//   - PresetRip.Apply: THE one way a rip's decisions get into a preset (the envelope, tuning and CENTRED weights into the CLEAN instrument, the game's own balance into the header's rip details for reference with the user's edits replayed on top, the header's root / rip / tags,
//     a software GAIN ramp as the NOTE block with the recipes moved beside it as GRC1), for a preset the Instruments tab made and for one made from nothing (SnesRip.MakePreset).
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

    /// <summary>The library's sample key of a preset: its samples' fingerprints in order, joined ("" for a preset that is not a SNES sample one). Equal keys = the same samples.</summary>
    public static string SampleKey(PresetData d) => string.Join("+", Samples(d).Order());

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

/// <summary>What a rip found and will do, for the rip dialog and the preset: the planner's decisions (<see cref="Facts"/>) with the draft name, the root as the header stores it and the lines in words.</summary>
public sealed class RipPlan
{
    public required SnesRipFacts Facts;
    public int Srcn => Facts.Srcn;
    public string Name = "", Game = "", Kind = "";
    public PresetRoot Root = new(60, 0, "none", 0);
    /// <summary>The tuning baked in (cents): FL key K plays concert pitch K.</summary>
    public int Tune => Facts.TuneCents;
    public byte Adsr1 => Facts.Adsr1;
    public byte Adsr2 => Facts.Adsr2;
    public byte Gain => Facts.Gain;
    public string EnvSource => Facts.EnvelopeSource;
    /// <summary>The envelope is the game's, from the listening window (else the freeze's voice or the default).</summary>
    public bool EnvFromRing => Facts.Heard;
    public bool EnvDefault => Facts.EnvDefault;
    public int EnvUses => Facts.EnvelopeUses;
    public int Notes => Facts.Notes;
    /// <summary>The game's key-on pitch registers for this sample in the window (the median is what the root check plays).</summary>
    public int[] Pitches => Facts.Pitches;
    /// <summary>A software GAIN ramp the driver wrote, as a one-zone preset (NOTE version 6); null when there is none.</summary>
    public SnesZones? Ramp => Facts.Ramp;
    public string RampNote => Facts.RampNote;
    public double ListenSeconds;
    public bool Drum => Root.How == "none";
    /// <summary>The preset's balance in words once applied: "centred (game: L/R)" (every new rip is centred; the game's balance is for reference).</summary>
    public string Balance = "";
    public IReadOnlyList<string> Lines => Facts.Lines;

    /// <summary>The key-on pitch register's FL key under this rip's tuning (fractional).</summary>
    public double KeyOf(int pitch) => Facts.KeyOf(pitch);

    /// <summary>The plan of a planner decision: <paramref name="name"/> is the preset's draft name, <paramref name="listenSeconds"/> the window (0: the default).</summary>
    public static RipPlan From(SnesRipFacts f, string game, string name, double listenSeconds) => new()
    {
        Facts = f, Name = name, Game = PresetStore.GameTitle(game), Kind = SnesRip.KindWord(f),
        Root = f.HasRoot ? new PresetRoot(f.RootMidi, 440 * Math.Pow(2, (f.RootMidi - 69) / 12.0), f.RootHow, Math.Clamp(f.RootConfidence, 0, 1)) : new PresetRoot(60, 0, "none", 0),
        ListenSeconds = listenSeconds > 0 ? listenSeconds : SpcRecipes.ListenWindowSeconds,
    };
}

public static class PresetRip
{
    /// <summary>Plans the rip of sample <paramref name="srcn"/> of <paramref name="snap"/> (SnesRip.Analyse) with the notes the listening window heard: <paramref name="listen"/> (null or the snapshot's own: the snapshot's
    /// summary; empty after a reopen: the game voices). <paramref name="treeName"/>: the Runaway tree's name for the sample, the draft name when it is the user's. <paramref name="userRoot"/>: the dialog's root (FL key).</summary>
    public static RipPlan? Plan(SpcSnapshot snap, IReadOnlyList<SpcRecipes.SpcNote>? listen, int srcn, string game, string? treeName, double? userRoot, out string? problem)
    {
        var uses = listen == null || listen.Count == 0 || ReferenceEquals(listen, snap.ListenNotes) ? SnesRip.UsesOf(snap) : SnesRip.Summarise(listen);
        var f = SnesRip.Analyse(snap, srcn, uses != null && uses.TryGetValue(srcn, out var u) ? u : null, out problem, userRoot);
        if (f == null) return null;
        return RipPlan.From(f, game, SnesRip.Name(game, f, treeName), snap.ListenSeconds);
    }

    /// <summary>Applies a plan to a SNES sample preset (one the Instruments tab made of the same sample, or SnesRip.MakePreset's): the envelope, the tuning and the game's weights go into the CLEAN instrument (what the
    /// game had), the user's own edits replay on top (so an envelope or tuning the user set wins); the header gets the root, the rip details, the tags and the name; a software ramp becomes the NOTE block (version 6),
    /// recipes move beside it (GRC1). Null when done, else the reason.</summary>
    public static string? Apply(PresetData d, RipPlan p, string romSha1, long frame)
    {
        if (d.Console != ConsoleId.Snes || d.Kind != InstrumentKind.SnesSample) return "only a SNES sample can be ripped this way";
        var hist = InstrumentHistory.Deserialize(d.History, out string? why);
        if (hist == null) return "the history is " + why;
        var f = p.Facts;
        var clean = hist.Clean.Clone();
        // the game's balance (what it was heard with, else what the instrument had from the game's state): the rip details keep it, the preset is centred (2026-12-03: "centre them, i can pan in fl")
        var (gl, gr) = f.WeightsHeard ? (f.GameL, f.GameR) : (clean.Get("vol.l"), clean.Get("vol.r"));
        SnesRip.Apply(clean, f);
        var h2 = new InstrumentHistory(clean);
        foreach (var op in hist.Operations.Take(hist.Cursor)) h2.Do(op);
        int cl = h2.Current.Get("vol.l"), cr = h2.Current.Get("vol.r");          // (what the preset plays: a left / right edit the user made in the Instruments tab wins, and the notes say so)
        d.Clean = InstrumentCodec.Pack(h2.Clean);
        d.Instrument = InstrumentCodec.Pack(h2.Current);
        d.History = h2.Serialize();
        d.Name = p.Name;
        d.Root = p.Root;
        var tags = d.Tags.ToList();
        if (p.Drum && !tags.Contains("drum")) tags.Add("drum");
        if (!tags.Contains("rip")) tags.Add("rip");
        d.Tags = tags.Distinct().Take(PresetFile.MaxTags).ToArray();
        if (p.Ramp != null) PresetNote.AttachZones(d, p.Ramp);
        string game = d.SourceGame.Length > 0 ? PresetStore.GameTitle(d.SourceGame) : p.Game;
        string sha = romSha1.Length <= PresetFile.MaxSha1 && romSha1.All(Uri.IsHexDigit) ? romSha1.ToLowerInvariant() : "";
        d.Rip = new PresetRipInfo
        {
            Game = game.Length > PresetFile.MaxGame ? game[..PresetFile.MaxGame] : game, RomSha1 = sha, Frame = Math.Max(0, frame), Srcn = [f.Srcn], Aram = [f.Origin], BrrSha1 = [f.BrrSha1], Driver = "unknown",
            ListenSeconds = p.ListenSeconds, Notes = f.Notes, Envelope = f.EnvelopeSource.Length > 200 ? f.EnvelopeSource[..200] : f.EnvelopeSource, PlayedLo = f.PlayedLo, PlayedHi = f.PlayedHi,
            GameVol = [Math.Clamp(gl, -128, 127), Math.Clamp(gr, -128, 127)],
        };
        p.Balance = BalanceText(cl, cr, gl, gr);
        var lines = new List<string> { p.Drum ? "No pitch: a drum, C5 plays it at its own rate." : $"Root {RecRoot.NoteName(p.Root.Midi)} ({p.Root.How}): FL's key plays that note (tuning {p.Tune:+0;-0;0} cents).", "Envelope: " + p.EnvSource + "." };
        if (f.Notes > 0) lines.Add($"The game played it {f.Notes} time{(f.Notes == 1 ? "" : "s")}" + (double.IsNaN(f.PlayedLo) ? "." : $", from {RecRoot.NoteName((int)Math.Round(f.PlayedLo))} to {RecRoot.NoteName((int)Math.Round(f.PlayedHi))}."));
        lines.Add("Balance: " + p.Balance + ".");
        lines.AddRange(p.Lines);
        string notes = (d.Notes.Length > 0 ? d.Notes + " " : "") + string.Join(" ", lines);
        d.Notes = notes.Length > PresetFile.MaxNotes ? notes[..PresetFile.MaxNotes] : notes;
        return PresetFile.Validate(d);
    }

    /// <summary>The balance in words for the dialog and the notes: "centred (game: 127/0)", or the preset's weights as they are when they are not centred (the user's own left / right edit from the Instruments tab, which wins; a deliberate bug).</summary>
    public static string BalanceText(int l, int r, int gameL, int gameR) => (l == r && l >= 0 ? "centred" : $"{l}/{r}") + $" (game: {gameL}/{gameR})";
}
