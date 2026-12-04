// Round 6 (presets): the learned note behaviour a preset can carry. The preset file reserves a block for it (NOTE: a u16 version, then the bytes; version 0 = empty). What the `runaway` work learns from a corrupted SNES game is a RECIPE per way the
// game's driver keyed an instrument (SpcRecipe: the key-on settings and the timed changes it made while the note sounded). A SNES preset keeps the recipes of ITS sample, so that played with no ROM it can sound the way the game played it, not only as the plain sample:
//
//   NOTE version 1  = the recipes of the preset's sample, in the saved form of the SPR1 section (SpcRecipe.Write / SpcRecipe.Read: versioned, every count and range checked)
//   NOTE version 2  = reserved for a Genesis game's recipes (GenRecipe), NOT written yet (see docs/projects/round6-presets.md: they are keyed to a channel's patch as it was at the key-on, not to an instrument of the picker)
//
// A version this code does not know is kept byte for byte (a rename or an export loses nothing) and not played; the Presets tab says "the game's note behaviour" is in it.
// Only the recipes that play on the preset alone are kept: the ones that key this sample (SRCN) and never switch the voice to another sample (a preset holds one sample; the others are not in it).
using BrokenNes2.Instruments;

namespace BrokenNes2.Presets;

public static class PresetNote
{
    public const int SnesRecipes = 1;
    /// <summary>Version 3 (round 8, record-nes): a NES track recorded from a game. Its bytes: u8 format (1), u8 flags (0). The preset plays FL's notes the way Direct mode does (velocity x controller 7 is the
    /// chip's volume register, constant volume, no sweep, the pitch through NesDirect) with the preset's duty or noise mode, so a recording's notes write the game's registers back.</summary>
    public const int NesTrack = 3;
    /// <summary>Version 4 (instrument extraction): one note captured from a game's channel (Extract.CapturedNote: the register snapshot at the key-on and the level / period / duty of every frame
    /// until the key-off). NES and Game Boy presets. See docs/projects/flp-music-pipeline.md, "Instrument extraction".</summary>
    public const int Captured = 4;
    /// <summary>Version 5 (2026-11-12): a note captured from a SNES, Master System / Game Gear or Genesis channel (CapturedNote format 2: a longer key-on block, more channels, levels to 255).
    /// A separate version so that a plugin made before it keeps the block untouched and plays the plain instrument (version 4's reader would call the wider note damaged).</summary>
    public const int CapturedWide = 5;
    /// <summary>Version 6 (2026-11-29, P1 "zoned presets"): a SNES preset that plays like a SNESMOD instrument: key zones (a sample each), the driver's software envelope with its release after the note-off,
    /// a velocity curve and a mono switch (<see cref="SnesZones"/>, Presets/PresetZones.cs). A plugin made before it plays the instrument's own sample.</summary>
    public const int SnesZoned = 6;

    /// <summary>Puts <paramref name="zones"/> in a SNES preset's block as version 6.</summary>
    public static void AttachZones(PresetData d, SnesZones zones)
    {
        if (d.Console != ConsoleId.Snes) return;
        MoveAside(d);
        d.NoteVersion = SnesZoned;
        d.NoteBehaviour = zones.Write();
    }

    /// <summary>2026-12-03: recipes (version 1) or a captured note (4, 5) that hold the NOTE block move to their own blobs (GRC1, CAP1) before something else takes the block, so a preset can carry all of them.</summary>
    public static void MoveAside(PresetData d)
    {
        if (d.NoteVersion == SnesRecipes && d.GameRecipes.Length == 0) d.GameRecipes = d.NoteBehaviour;
        else if ((d.NoteVersion == Captured || d.NoteVersion == CapturedWide) && d.CapturedNote.Length == 0) d.CapturedNote = [(byte)d.NoteVersion, (byte)(d.NoteVersion >> 8), .. d.NoteBehaviour];
        else if (d.NoteVersion is SnesRecipes or Captured or CapturedWide) return;
        else return;
        d.NoteVersion = 0; d.NoteBehaviour = [];
    }

    /// <summary>The zones a SNES preset carries (version 6), or null.</summary>
    public static SnesZones? ZonesOf(PresetData d) => d.NoteVersion == SnesZoned && d.Console == ConsoleId.Snes ? SnesZones.Read(d.NoteBehaviour, out _) : null;

    public static void AttachCaptured(PresetData d, BrokenNes2.Extract.CapturedNote n)
    {
        d.NoteVersion = n.Wide ? CapturedWide : Captured;
        d.NoteBehaviour = n.Wide ? BrokenNes2.Extract.ExtractChips.Slim(n).ToBytes() : n.ToBytes();      // (a sample in the key-on block is in the instrument already: not kept twice)
    }

    /// <summary>The captured note a version-4 preset carries, or null.</summary>
    public static BrokenNes2.Extract.CapturedNote? CapturedOf(PresetData d)
    {
        if (d.NoteVersion is not (Captured or CapturedWide) && d.CapturedNote.Length >= 3)
        {
            int v = d.CapturedNote[0] | d.CapturedNote[1] << 8;
            var side = new PresetData { Console = d.Console, Index = d.Index, NoteVersion = v, NoteBehaviour = d.CapturedNote.AsSpan(2).ToArray() };
            return CapturedIn(side);
        }
        return CapturedIn(d);
    }

    private static BrokenNes2.Extract.CapturedNote? CapturedIn(PresetData d) =>
        (d.NoteVersion == Captured || d.NoteVersion == CapturedWide) && BrokenNes2.Extract.CapturedNote.FromBytes(d.NoteBehaviour) is { } n && n.Console == d.Console
        && n.Wide == (d.NoteVersion == CapturedWide) && (n.Wide || n.Channel == d.Index) ? n : null;     // (a wide note's channel is a chip voice, not the instrument's number: a SNES sample slot, a Sega picker index)

    /// <summary>Marks a NES preset (not the DMC) as a recorded track (version 3).</summary>
    public static void AttachNesTrack(PresetData d)
    {
        if (d.Console != ConsoleId.Nes) return;
        d.NoteVersion = NesTrack;
        d.NoteBehaviour = [1, 0];
    }

    /// <summary>Whether a preset carries the recorded-track behaviour this code plays (version 3, format 1, a NES pulse, triangle or noise).</summary>
    public static bool IsNesTrack(PresetData d) => d.NoteVersion == NesTrack && d.Console == ConsoleId.Nes && d.NoteBehaviour.Length == 2 && d.NoteBehaviour[0] == 1 && d.NoteBehaviour[1] == 0;

    /// <summary>Whether a recipe plays on a preset of sample <paramref name="slot"/> alone: it keys that sample and every sample change in its macro is to that sample.</summary>
    public static bool PlaysOn(SpcRecipe r, int slot)
    {
        if (r.Srcn != slot) return false;
        foreach (var e in r.Events) if (e.Kind == SpcEv.Srcn && e.Value != slot) return false;
        return true;
    }

    /// <summary>The recipes of <paramref name="all"/> that play on sample <paramref name="slot"/> alone, at most <see cref="SpcRecipe.MaxRecipes"/>.</summary>
    public static SpcRecipe[] ForSample(IEnumerable<SpcRecipe> all, int slot) => all.Where(r => !r.Silent && PlaysOn(r, slot)).Take(SpcRecipe.MaxRecipes).ToArray();

    /// <summary>Puts <paramref name="recipes"/> (those of sample <paramref name="slot"/>) in <paramref name="d"/>'s reserved block as version 1; nothing changes when there are none.</summary>
    public static void Attach(PresetData d, IEnumerable<SpcRecipe> recipes, int slot)
    {
        if (PresetMutants.On(PresetMutants.NoteRecipesDropped)) return;
        var list = ForSample(recipes, slot);
        if (list.Length == 0 || d.Console != ConsoleId.Snes) return;
        if (d.NoteVersion != 0 && d.NoteVersion != SnesRecipes) { d.GameRecipes = SpcRecipe.Write(list); return; }      // (the block holds zones or a captured note: the recipes go beside it, GRC1)
        d.NoteVersion = SnesRecipes;
        d.NoteBehaviour = SpcRecipe.Write(list);
    }

    /// <summary>The recipes a SNES preset carries (version 1), or null when it carries none this code plays (no block, another version, or bytes that are not a recipe list).</summary>
    public static SpcRecipe[]? SnesList(PresetData d) =>
        d.Console != ConsoleId.Snes ? null
        : d.NoteVersion == SnesRecipes ? SpcRecipe.Read(d.NoteBehaviour) is { Length: > 0 } list ? list : null
        : d.GameRecipes.Length > 0 && SpcRecipe.Read(d.GameRecipes) is { Length: > 0 } side ? side : null;

    /// <summary>Null when the block is something this version understands completely or does not know at all; the reason when it is version 1 and wrong.</summary>
    public static string? Check(PresetData d)
    {
        if (d.NoteVersion == SnesRecipes)
        {
            if (d.Console != ConsoleId.Snes) return "damaged (SNES note behaviour in a preset of another console)";
            var list = SpcRecipe.Read(d.NoteBehaviour);
            if (list == null || list.Length == 0) return "damaged (the game's note behaviour is not a recipe list)";
            if (list.Any(r => !PlaysOn(r, d.Index) && !PresetMutants.On(PresetMutants.NoteNotChecked))) return "damaged (the note behaviour is for another sample)";
        }
        if (d.GameRecipes.Length > 0)
        {
            if (d.Console != ConsoleId.Snes) return "damaged (SNES recipes in a preset of another console)";
            var list = SpcRecipe.Read(d.GameRecipes);
            if (list == null || list.Length == 0) return "damaged (the game's recipes part is not a recipe list)";
            if (list.Any(r => !PlaysOn(r, d.Index) && !PresetMutants.On(PresetMutants.NoteNotChecked))) return "damaged (the recipes part is for another sample)";
        }
        if (d.CapturedNote.Length > 0)
        {
            int v = d.CapturedNote.Length >= 2 ? d.CapturedNote[0] | d.CapturedNote[1] << 8 : 0;
            if (v is not (Captured or CapturedWide)) return "damaged (the captured-note part's version)";
            var side = new PresetData { Console = d.Console, Index = d.Index, NoteVersion = v, NoteBehaviour = d.CapturedNote.AsSpan(2).ToArray() };
            if (CapturedIn(side) == null) return "damaged (the captured-note part)";
        }
        if (d.NoteVersion == NesTrack)
        {
            if (d.Console != ConsoleId.Nes) return "damaged (a NES track's note behaviour in a preset of another console)";
            if (d.NoteBehaviour.Length != 2 || d.NoteBehaviour[0] != 1 || d.NoteBehaviour[1] != 0) return "damaged (a NES track's note behaviour)";
            if (d.Kind == InstrumentKind.NesDmc) return "damaged (a NES track's note behaviour on a DMC instrument)";
        }
        if ((d.NoteVersion == Captured || d.NoteVersion == CapturedWide) && CapturedOf(d) == null) return "damaged (the captured envelope)";
        if (d.NoteVersion == SnesZoned)
        {
            if (d.Console != ConsoleId.Snes) return "damaged (SNES key zones in a preset of another console)";
            if (SnesZones.Read(d.NoteBehaviour, out string? why) == null) return $"damaged (the key zones: {why})";
        }
        return null;
    }

    public static string Describe(PresetData d) => DescribeNote(d) is var main && (d.GameRecipes.Length > 0 || d.CapturedNote.Length > 0)
        ? string.Join(", ", new[] { main, d.GameRecipes.Length > 0 && SnesList(d) is { } gl ? $"{gl.Length} game voice{(gl.Length == 1 ? "" : "s")}" : "", d.CapturedNote.Length > 0 && CapturedOf(d) is { } c ? $"the game's envelope ({c.Frames} frames)" : "" }.Where(x => x.Length > 0))
        : main;

    private static string DescribeNote(PresetData d) => d.NoteVersion == 0 ? "" : SnesList(d) is { } l ? $"{l.Length} game voice{(l.Length == 1 ? "" : "s")}" : IsNesTrack(d) ? "a recorded track (volume from the notes)" : CapturedOf(d) is { } cn ? $"the game's envelope ({cn.Frames} frames)" : ZonesOf(d) is { } zn ? $"{zn.Zones.Length} key zone{(zn.Zones.Length == 1 ? "" : "s")}, the driver's envelopes{(zn.Mono ? ", one note at a time" : "")}" : "note behaviour this version cannot play";
}
