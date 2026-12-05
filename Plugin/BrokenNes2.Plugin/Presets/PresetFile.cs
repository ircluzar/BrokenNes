// Round 6 (presets): the preset file, `*.bn2preset`. A pure library: no UI, no plugin, no clock, no file system. The same data always gives the same bytes, and anything that is not a good preset file is refused with a reason.
//
// A preset is ONE instrument ripped from a game (clean or corrupted), with everything needed to play it again without the game: the instrument as it is now, the clean one, the history of corruptions with the seeds that made them (so the corruption can be replayed),
// the facts a preset engine needs besides the instrument (Context), and a reserved block for the learned note behaviour the Runaway work is deciding. NEVER the ROM: the source game is a name and a SHA-1 for reference only.
//
//   offset  size  meaning
//   0       4     "BN2P"
//   4       2     format version (u16, 1)
//   6       2     flags (u16, 0: any other value is a feature this version does not know, and the file is refused)
//   8       4     header length N (u32)
//   12      N     the header: UTF-8 JSON (name, tags, notes, console, kind, index, source game and SHA-1, created, counts)
//   12+N    2     blob count (u16)
//           each  4-byte tag, u32 length, the bytes:  INS1 the instrument as it is now (InstrumentCodec) | CLN1 the clean instrument | HIS1 the history (InstrumentHistory.Serialize) |
//                 CTX1 the context (PresetContext) | NOTE the note behaviour (u16 version, then data; version 0 = empty, written by this version)
//   end     4     CRC-32 (zip polynomial) of everything before it
//
// Limits (a damaged or hostile file must not make the reader allocate or loop): the file at most 4 MiB, the header 64 KiB, a blob 2 MiB, 16 blobs. Unknown blob tags are kept and written back as they were (a newer minor addition survives a rename).
using System.Text;
using System.Text.Json;
using BrokenNes2.Instruments;

namespace BrokenNes2.Presets;

/// <summary>Everything a preset holds. Plain data: <see cref="PresetFile.Write"/> and <see cref="PresetFile.Read"/> turn it into bytes and back.</summary>
public sealed class PresetData
{
    public string Name = "", Notes = "", SourceGame = "", SourceSha1 = "", InstrumentName = "";
    public string[] Tags = [];
    public ConsoleId Console;
    public InstrumentKind Kind;
    /// <summary>The instrument's number in the snapshot it was ripped from (the SNES sample slot, the Sega picker index, the Game Boy / NES channel).</summary>
    public int Index;
    /// <summary>Seconds since 1970-01-01 UTC the preset was made (given by the caller: the library never reads a clock).</summary>
    public long CreatedUnix;
    /// <summary>How many corruption steps led from the clean instrument to this one (information; the history is the truth).</summary>
    public int Steps;
    /// <summary>The instrument as it is now (<see cref="InstrumentCodec.Pack"/>).</summary>
    public byte[] Instrument = [];
    /// <summary>The instrument as the game had it.</summary>
    public byte[] Clean = [];
    /// <summary>The operations, seeds included, from the clean instrument to this one (<see cref="InstrumentHistory.Serialize"/>).</summary>
    public byte[] History = [];
    /// <summary>What an engine needs besides the instrument: see <see cref="PresetContext"/>.</summary>
    public byte[] Context = [];
    /// <summary>The reserved block for the learned note behaviour. Version 0 = empty (what this version writes). A later version keeps its own bytes here; this one preserves them and does not play them.</summary>
    public int NoteVersion;
    public byte[] NoteBehaviour = [];
    /// <summary>Blobs this version does not know (tag, bytes), written back as they were.</summary>
    public List<(uint Tag, byte[] Data)> Unknown = new();

    // ---- SNES instrument management (2026-12-03, docs/projects/snes-instrument-management.md section 2): optional, a reader made before ignores them ----
    /// <summary>The musical root: the MIDI note (fractional) the instrument's sample plays at pitch $1000, its frequency there, how it was found ("yin", "game-notes", "user", "none") and how sure (0..1). Null: not known (an older preset).</summary>
    public PresetRoot? Root;
    /// <summary>Where a rip came from (game, frame, samples, their BRR fingerprints). Null: not a rip of this kind.</summary>
    public PresetRipInfo? Rip;
    /// <summary>The user's own tags (the automatic ones are <see cref="Tags"/>). Search covers both.</summary>
    public string[] UserTags = [];
    /// <summary>The library's notes about the file: favourite and a 0..5 rating.</summary>
    public bool Favourite;
    public int Rating;
    /// <summary>GRC1: the game's recipes (SpcRecipe.Write bytes) when the NOTE block is taken by something else (zones); empty: none.</summary>
    public byte[] GameRecipes = [];
    /// <summary>CAP1: a captured note (u16 NOTE version 4 or 5, then its bytes) when the NOTE block is taken by something else; empty: none.</summary>
    public byte[] CapturedNote = [];

    // derived by Read / Validate (not stored)
    public int FieldCount, BlobCount;

    public bool Corrupted => Steps > 0;
    public bool HasNoteBehaviour => NoteVersion != 0 || NoteBehaviour.Length > 0 || GameRecipes.Length > 0 || CapturedNote.Length > 0;

    public PresetData Copy() => new()
    {
        Name = Name, Notes = Notes, SourceGame = SourceGame, SourceSha1 = SourceSha1, InstrumentName = InstrumentName, Tags = (string[])Tags.Clone(), Console = Console, Kind = Kind, Index = Index, CreatedUnix = CreatedUnix, Steps = Steps,
        Instrument = Instrument, Clean = Clean, History = History, Context = Context, NoteVersion = NoteVersion, NoteBehaviour = NoteBehaviour, Unknown = new(Unknown), FieldCount = FieldCount, BlobCount = BlobCount,
        Root = Root, Rip = Rip?.Copy(), UserTags = (string[])UserTags.Clone(), Favourite = Favourite, Rating = Rating, GameRecipes = GameRecipes, CapturedNote = CapturedNote,
    };
}

/// <summary>What a failed read says: the reason, in words fit for the user.</summary>
public readonly record struct PresetRead(PresetData? Data, string? Problem)
{
    public bool Ok => Data != null;
}

/// <summary>A preset's musical root (section 2.2 of the design): <see cref="Midi"/> is the FL key (C5 = 60, fractional) the sample sounds at pitch register $1000, <see cref="Hz"/> its frequency there.
/// The preset's tuning is set so that FL key K plays concert pitch K; the root only says where the sample is played at its own rate.</summary>
/// <see cref="How"/>: "yin" (the sample's own period), "yin-weak" (found only at a looser clarity, for a sample the game played as a melody), "+loop" (locked to the loop's harmonics), "+game-notes" (cents from the
/// game's key-ons), "user" (set in the rip dialog), "none" (a drum or noise: no pitch, C5 plays the sample at its own rate; <see cref="Midi"/> is then 60).</summary>
public sealed record PresetRoot(double Midi, double Hz, string How, double Confidence)
{
    public bool HasPitch => How != "none";
}

/// <summary>Where a rip came from (header "rip", section 2.1): the game, the frame it was frozen at, the samples (SRCN), their audio-RAM addresses, the SHA-1 of each sample's BRR bytes (from its start to its end block: the
/// pin the album's "instruments" map checks), the driver, how long the game was listened to, how many of its notes used the sample, where the envelope came from and the range the game played it over (sounding MIDI notes).</summary>
public sealed class PresetRipInfo
{
    public string Game = "", RomSha1 = "", Driver = "unknown", Envelope = "";
    public long Frame;
    public int[] Srcn = [], Aram = [];
    public string[] BrrSha1 = [];
    public double ListenSeconds;
    public int Notes;
    public double PlayedLo = double.NaN, PlayedHi = double.NaN;
    /// <summary>The game's own left / right balance of the sample ([left, right], weights of 127 for the louder side, signs kept), for reference only: a rip is saved centred (2026-12-03). Empty = not known
    /// (a preset ripped before; not written then, so an older preset's bytes never change).</summary>
    public int[] GameVol = [];

    public PresetRipInfo Copy() => new() { Game = Game, RomSha1 = RomSha1, Driver = Driver, Envelope = Envelope, Frame = Frame, Srcn = (int[])Srcn.Clone(), Aram = (int[])Aram.Clone(), BrrSha1 = (string[])BrrSha1.Clone(), ListenSeconds = ListenSeconds, Notes = Notes, PlayedLo = PlayedLo, PlayedHi = PlayedHi, GameVol = (int[])GameVol.Clone() };
}

public static class PresetFile
{
    public const string Extension = ".bn2preset";
    public const int FormatVersion = 1;
    public const int MaxFileBytes = 4 << 20, MaxHeaderBytes = 64 << 10, MaxBlobBytes = 2 << 20, MaxBlobs = 16;
    public const int MaxName = 80, MaxNotes = 4000, MaxTags = 24, MaxTagLength = 32, MaxGame = 260, MaxSha1 = 40;

    private const uint Magic = 0x50324E42;                       // "BN2P"
    public const uint TagInstrument = 0x31534E49, TagClean = 0x314E4C43, TagHistory = 0x31534948, TagContext = 0x31585443, TagNote = 0x45544F4E;   // INS1, CLN1, HIS1, CTX1, NOTE
    /// <summary>GRC1 (the game's recipes) and CAP1 (a captured note), 2026-12-03: optional blobs beside NOTE, so recipes, a captured note and key zones can live in one preset. A reader made before keeps them byte for byte.</summary>
    public const uint TagRecipes = 0x31435247, TagCaptured = 0x31504143, TagExtras = 0x31444D58;   // GRC1, CAP1, XMD1

    public static readonly string[] ConsoleNames = ["NES", "GB", "SNES", "SMS", "MD"];      // the short names the Presets tab filters by (ConsoleId order)

    public static string ConsoleName(ConsoleId c) => (int)c < ConsoleNames.Length ? ConsoleNames[(int)c] : "?";

    public static bool TryConsole(string name, out ConsoleId console)
    {
        for (int i = 0; i < ConsoleNames.Length; i++) if (ConsoleNames[i] == name) { console = (ConsoleId)i; return true; }
        console = default;
        return false;
    }

    // ---- writing ----

    /// <summary>The bytes of a preset. Fails (with the reason) when a part is too big for the format or the instrument parts are not what the header says; never produces a file this code would refuse to read.</summary>
    public static byte[]? TryWrite(PresetData d, out string? problem)
    {
        problem = Check(d) ?? Validate(d);                           // (Validate fills the counts the header carries)
        if (problem != null) return null;
        var header = HeaderJson(d);
        if (header.Length > MaxHeaderBytes) { problem = "the header is too long"; return null; }
        var blobs = new List<(uint Tag, byte[] Data)>
        {
            (TagInstrument, d.Instrument), (TagClean, d.Clean), (TagHistory, d.History), (TagContext, d.Context),
            (TagNote, NoteBlob(d)),
        };
        if (d.GameRecipes.Length > 0) blobs.Add((TagRecipes, d.GameRecipes));
        if (d.CapturedNote.Length > 0) blobs.Add((TagCaptured, d.CapturedNote));
        if (HasExtras(d) && !PresetMutants.On(PresetMutants.ExtrasDropped)) blobs.Add((TagExtras, ExtrasBlob(d)));
        foreach (var u in d.Unknown.OrderBy(x => x.Tag)) blobs.Add(u);
        foreach (var b in blobs) if (b.Data.Length > MaxBlobBytes) { problem = $"a part of the preset is {b.Data.Length:N0} bytes, over the limit of {MaxBlobBytes:N0}"; return null; }
        if (blobs.Count > MaxBlobs) { problem = "too many parts"; return null; }
        long total = 12 + header.Length + 2 + 4 + blobs.Sum(b => 8L + b.Data.Length);
        if (total > MaxFileBytes) { problem = $"the preset would be {total:N0} bytes, over the limit of {MaxFileBytes:N0}"; return null; }

        var o = new byte[total];
        int p = 0;
        void U16(int v) { o[p++] = (byte)v; o[p++] = (byte)(v >> 8); }
        void U32(uint v) { o[p++] = (byte)v; o[p++] = (byte)(v >> 8); o[p++] = (byte)(v >> 16); o[p++] = (byte)(v >> 24); }
        U32(Magic); U16(PresetMutants.On(PresetMutants.FormatBumped) ? FormatVersion + 1 : FormatVersion); U16(0); U32((uint)header.Length);
        header.CopyTo(o, p); p += header.Length;
        U16(blobs.Count);
        foreach (var b in blobs) { U32(b.Tag); U32((uint)b.Data.Length); b.Data.CopyTo(o, p); p += b.Data.Length; }
        U32(InstrumentCrc.Of(o.AsSpan(0, p)));
        return o;
    }

    private static byte[] NoteBlob(PresetData d)
    {
        var b = new byte[2 + d.NoteBehaviour.Length];
        b[0] = (byte)d.NoteVersion; b[1] = (byte)(d.NoteVersion >> 8);
        d.NoteBehaviour.CopyTo(b, 2);
        return b;
    }

    /// <summary>Whether the data can be written: limits on the texts, a console and kind that agree, a context that fits the console. (Deeper checks are <see cref="Validate"/>'s.)</summary>
    private static string? Check(PresetData d)
    {
        if (d.Name.Length == 0) return "the preset has no name";
        if (d.Name.Length > MaxName) return $"the name is longer than {MaxName} characters";
        if (d.Notes.Length > MaxNotes) return $"the notes are longer than {MaxNotes} characters";
        if (d.SourceGame.Length > MaxGame) return "the source game's name is too long";
        if (d.SourceSha1.Length > MaxSha1 || d.SourceSha1.Any(ch => !Uri.IsHexDigit(ch))) return "the source SHA-1 is not hexadecimal";
        if (d.Tags.Length > MaxTags || d.Tags.Any(t => t.Length == 0 || t.Length > MaxTagLength)) return "too many tags, or a tag that is empty or too long";
        if (HasControl(d.Name) || HasControl(d.SourceGame) || HasControl(d.InstrumentName) || d.Tags.Any(HasControl)) return "a text holds a control character";
        if ((int)d.Console >= ConsoleNames.Length) return "unknown console";
        if (d.NoteVersion is < 0 or > 0xFFFF) return "bad note-behaviour version";
        if (d.UserTags.Length > MaxTags || d.UserTags.Any(t => t.Length == 0 || t.Length > MaxTagLength || HasControl(t))) return "too many user tags, or one that is empty, too long or holds a control character";
        if (d.Rating is < 0 or > 5) return "a rating outside 0 to 5";
        if (d.Root is { } r && (!double.IsFinite(r.Midi) || r.Midi is < -60 or > 200 || !double.IsFinite(r.Hz) || r.Hz < 0 || r.Hz > 1e6 || r.How.Length is 0 or > 32 || HasControl(r.How) || !double.IsFinite(r.Confidence) || r.Confidence is < 0 or > 1)) return "the root key is out of range";
        if (d.Rip is { } rip && (rip.Game.Length > MaxGame || rip.RomSha1.Length > MaxSha1 || rip.RomSha1.Any(ch => !Uri.IsHexDigit(ch)) || rip.Srcn.Length > 64 || rip.Aram.Length > 64 || rip.BrrSha1.Length > 64
            || rip.Srcn.Any(x => x is < 0 or > 255) || rip.Aram.Any(x => x is < 0 or > 0xFFFF) || rip.BrrSha1.Any(x => x.Length != 40 || x.Any(ch => !Uri.IsHexDigit(ch))) || rip.Driver.Length > 40 || HasControl(rip.Driver) || HasControl(rip.Game)
            || rip.Envelope.Length > 200 || HasControl(rip.Envelope) || rip.Frame < 0 || !double.IsFinite(rip.ListenSeconds) || rip.ListenSeconds < 0 || rip.Notes < 0
            || rip.GameVol.Length is not (0 or 2) || rip.GameVol.Any(x => x is < -128 or > 127))) return "the rip details are out of range";
        return null;
    }

    private static bool HasControl(string s) { foreach (char c in s) if (c < 32 || c == 127) return true; return false; }

    /// <summary>The optional fields of 2026-12-03, written only when there is something to say (an older preset's bytes do not change when it is rewritten).</summary>
    private static void WriteExtras(Utf8JsonWriter w, PresetData d)
    {
        // optional (2026-12-03): written only when there is something to say, so an older preset's bytes do not change when it is rewritten
        bool extras = !PresetMutants.On(PresetMutants.ExtrasDropped);
        if (extras && d.Root is { } r)
        {
            w.WriteStartObject("root");
            w.WriteNumber("midi", Math.Round(r.Midi, 3)); w.WriteNumber("hz", Math.Round(r.Hz, 3)); w.WriteString("how", r.How); w.WriteNumber("confidence", Math.Round(r.Confidence, 3));
            w.WriteEndObject();
        }
        if (extras && d.Rip is { } rip)
        {
            w.WriteStartObject("rip");
            w.WriteString("game", rip.Game); w.WriteString("romSha1", rip.RomSha1.ToLowerInvariant()); w.WriteNumber("frame", rip.Frame);
            w.WriteStartArray("srcn"); foreach (var x in rip.Srcn) w.WriteNumberValue(x); w.WriteEndArray();
            w.WriteStartArray("aram"); foreach (var x in rip.Aram) w.WriteNumberValue(x); w.WriteEndArray();
            w.WriteStartArray("brrSha1"); foreach (var x in rip.BrrSha1) w.WriteStringValue(x.ToLowerInvariant()); w.WriteEndArray();
            w.WriteString("driver", rip.Driver); w.WriteNumber("listenSeconds", Math.Round(rip.ListenSeconds, 2)); w.WriteNumber("notes", rip.Notes);
            if (rip.Envelope.Length > 0) w.WriteString("envelope", rip.Envelope);
            if (double.IsFinite(rip.PlayedLo) && double.IsFinite(rip.PlayedHi)) { w.WriteNumber("playedLo", Math.Round(rip.PlayedLo, 2)); w.WriteNumber("playedHi", Math.Round(rip.PlayedHi, 2)); }
            if (rip.GameVol.Length == 2) { w.WriteStartArray("gameVol"); foreach (var x in rip.GameVol) w.WriteNumberValue(x); w.WriteEndArray(); }       // (2026-12-03: only a centred rip has it)
            w.WriteEndObject();
        }
        if (extras && d.UserTags.Length > 0) { w.WriteStartArray("userTags"); foreach (var t in d.UserTags) w.WriteStringValue(t); w.WriteEndArray(); }
        if (d.Favourite || d.Rating != 0) { w.WriteStartObject("library"); w.WriteBoolean("favourite", d.Favourite); w.WriteNumber("rating", d.Rating); w.WriteEndObject(); }
    }

    /// <summary>Whether the preset has any of the optional fields.</summary>
    public static bool HasExtras(PresetData d) => d.Root != null || d.Rip != null || d.UserTags.Length > 0 || d.Favourite || d.Rating != 0;

    /// <summary>XMD1: the same optional fields as their own JSON blob. A plugin made before them rewrites the header without them (a rename) but keeps unknown blobs byte for byte, so the fields survive
    /// and come back from here when the header lost them.</summary>
    private static byte[] ExtrasBlob(PresetData d)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) { w.WriteStartObject(); WriteExtras(w, d); w.WriteEndObject(); }
        return ms.ToArray();
    }

    private static byte[] HeaderJson(PresetData d)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteNumber("format", FormatVersion);
            w.WriteString("app", "BrokenNes2");
            w.WriteString("name", d.Name);
            w.WriteStartArray("tags");
            foreach (var t in d.Tags) w.WriteStringValue(t);
            w.WriteEndArray();
            w.WriteString("notes", d.Notes);
            w.WriteString("console", ConsoleName(d.Console));
            w.WriteString("kind", d.Kind.ToString());
            w.WriteNumber("kindId", (int)d.Kind);
            w.WriteNumber("index", d.Index);
            w.WriteString("instrument", d.InstrumentName);
            w.WriteString("game", d.SourceGame);
            w.WriteString("sha1", d.SourceSha1.ToLowerInvariant());
            w.WriteNumber("created", d.CreatedUnix);
            w.WriteNumber("fields", d.FieldCount);
            w.WriteNumber("blobs", d.BlobCount);
            w.WriteNumber("steps", d.Steps);
            w.WriteNumber("noteBehaviour", d.NoteVersion);
            WriteExtras(w, d);
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    // ---- reading ----

    /// <summary>Reads the container and the header and checks the checksum, without unpacking the instruments (what a library scan needs). Use <see cref="Read"/> to get a preset that is safe to play.</summary>
    public static PresetRead ReadShallow(byte[] b)
    {
        if (b.Length > MaxFileBytes) return Fail($"too big ({b.Length:N0} bytes; a preset is at most {MaxFileBytes:N0})");
        if (b.Length < 4 || U32(b, 0) != Magic) return Fail(b.Length == 0 ? "empty" : "not a BrokenNes2 preset file");
        if (b.Length < 12 + 2 + 4) return Fail("cut short");
        int version = b[4] | b[5] << 8;
        if (version > FormatVersion) return Fail($"made by a newer BrokenNes2 (preset format {version}, this one reads up to {FormatVersion})");
        if (version < FormatVersion) return Fail($"an unknown preset format ({version})");
        if ((b[6] | b[7] << 8) != 0) return Fail("it uses a feature this version of BrokenNes2 does not know");
        uint crc = U32(b, b.Length - 4);
        if (crc != InstrumentCrc.Of(b.AsSpan(0, b.Length - 4)) && !PresetMutants.On(PresetMutants.CrcNotChecked)) return Fail("damaged (the checksum does not match)");
        long hl = U32(b, 8);
        if (hl > MaxHeaderBytes || 12 + hl + 2 + 4 > b.Length) return Fail("damaged (the header's length)");
        var d = new PresetData();
        string? hp = ParseHeader(b.AsSpan(12, (int)hl), d);
        if (hp != null) return Fail("damaged (" + hp + ")");
        int p = 12 + (int)hl, end = b.Length - 4;
        int count = b[p] | b[p + 1] << 8; p += 2;
        if (count > MaxBlobs) return Fail("damaged (too many parts)");
        var seen = new HashSet<uint>();
        byte[]? extras = null;
        for (int i = 0; i < count; i++)
        {
            if (p + 8 > end) return Fail("cut short");
            uint tag = U32(b, p); long len = U32(b, p + 4); p += 8;
            if (len > MaxBlobBytes || p + len > end) return Fail("damaged (a part's length)");
            if (!seen.Add(tag)) return Fail("damaged (a part appears twice)");
            var data = b.AsSpan(p, (int)len).ToArray();
            p += (int)len;
            switch (tag)
            {
                case TagInstrument: d.Instrument = data; break;
                case TagClean: d.Clean = data; break;
                case TagHistory: d.History = data; break;
                case TagContext: d.Context = data; break;
                case TagNote:
                    if (data.Length < 2) return Fail("damaged (the note-behaviour part)");
                    d.NoteVersion = data[0] | data[1] << 8;
                    d.NoteBehaviour = data.AsSpan(2).ToArray();
                    if (d.NoteVersion == 0 && d.NoteBehaviour.Length != 0) return Fail("damaged (an empty note-behaviour part holds data)");
                    break;
                case TagRecipes: if (data.Length == 0) return Fail("damaged (an empty recipes part)"); d.GameRecipes = data; break;
                case TagCaptured: if (data.Length < 3) return Fail("damaged (the captured-note part)"); d.CapturedNote = data; break;
                case TagExtras: extras = data; break;
                default: d.Unknown.Add((tag, data)); break;
            }
        }
        if (p != end) return Fail("damaged (bytes after the last part)");
        if (extras != null && !HasExtras(d))
        {
            // the header lost the optional fields (an older plugin rewrote it): they come back from XMD1
            try
            {
                using var doc = JsonDocument.Parse(extras, new JsonDocumentOptions { MaxDepth = 4 });
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return Fail("damaged (the extra details part is not an object)");
                if (ParseExtras(doc.RootElement, d) is { } ep) return Fail("damaged (the extra details part: " + ep + ")");
            }
            catch (JsonException) { return Fail("damaged (the extra details part is not JSON)"); }
        }
        if (d.Instrument.Length == 0 || d.Clean.Length == 0 || d.History.Length == 0 || d.Context.Length == 0 && d.Console != ConsoleId.Nes) return Fail("damaged (a part is missing)");
        return new PresetRead(d, null);
    }

    /// <summary>Reads a preset and checks everything: the container, the header, the instrument (and the clean one) against its codec and schema, the history against the instrument, the context against the console. A preset that comes out of here is safe to play.</summary>
    public static PresetRead Read(byte[] b)
    {
        var r = ReadShallow(b);
        if (r.Data == null) return r;
        string? problem = Validate(r.Data);
        return problem == null ? r : Fail(problem);
    }

    /// <summary>The deep checks, run on the data of a shallow read (or on data built in memory). Fills <see cref="PresetData.FieldCount"/> and <see cref="PresetData.BlobCount"/>. Null when good, else the reason.</summary>
    public static string? Validate(PresetData d)
    {
        var inst = InstrumentCodec.Unpack(d.Instrument, out string? p1);
        if (inst == null) return "its instrument is " + p1;
        var clean = InstrumentCodec.Unpack(d.Clean, out string? p2);
        if (clean == null) return "its clean instrument is " + p2;
        if (inst.Console != d.Console || inst.Kind != d.Kind || inst.Index != d.Index) return "damaged (the header does not describe the instrument)";
        if (clean.Console != inst.Console || clean.Kind != inst.Kind || clean.Index != inst.Index) return "damaged (the clean instrument is another instrument)";
        var h = InstrumentHistory.Deserialize(d.History, out string? p3);
        if (h == null) return "its history is " + p3;
        if (!h.Clean.SameValues(clean)) return "damaged (the history starts from another instrument than the clean one)";
        if (!h.Current.SameValues(inst) && !PresetMutants.On(PresetMutants.HistoryNotChecked)) return "damaged (the history does not lead to the instrument)";
        string? c = PresetContext.Check(d.Console, d.Context);
        if (c != null) return "its context is " + c;
        string? nb = PresetNote.Check(d);
        if (nb != null) return nb;
        d.FieldCount = inst.Fields.Length;
        d.BlobCount = inst.Blobs.Length;
        d.Steps = h.Operations.Take(h.Cursor).Count(o => o.Kind is not (OpKind.Lock or OpKind.Unlock));
        return null;
    }

    private static PresetRead Fail(string why) => new(null, why);

    private static uint U32(byte[] b, int p) => (uint)(b[p] | b[p + 1] << 8 | b[p + 2] << 16 | b[p + 3] << 24);

    private static string? ParseHeader(ReadOnlySpan<byte> json, PresetData d)
    {
        try
        {
            using var doc = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 4, AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return "the header is not an object";
            if (!Int(root, "format", out int format) || format != FormatVersion) return "the header's format";
            if (!Str(root, "name", MaxName, out d.Name) || d.Name.Length == 0) return "the name";
            if (!Str(root, "notes", MaxNotes, out d.Notes)) return "the notes";
            if (!Str(root, "game", MaxGame, out d.SourceGame)) return "the source game";
            if (!Str(root, "sha1", MaxSha1, out d.SourceSha1) || d.SourceSha1.Any(ch => !Uri.IsHexDigit(ch))) return "the source SHA-1";
            if (!Str(root, "instrument", MaxName, out d.InstrumentName)) return "the instrument's name";
            if (!Str(root, "console", 8, out string console) || !TryConsole(console, out d.Console)) return "the console";
            if (!Int(root, "kindId", out int kind) || kind is < 0 or > 255) return "the instrument kind";
            d.Kind = (InstrumentKind)kind;
            if (!Int(root, "index", out d.Index)) return "the instrument number";
            if (!root.TryGetProperty("created", out var cr) || cr.ValueKind != JsonValueKind.Number || !cr.TryGetInt64(out d.CreatedUnix) || d.CreatedUnix < 0) return "the creation time";
            if (!Int(root, "fields", out d.FieldCount) || !Int(root, "blobs", out d.BlobCount) || !Int(root, "steps", out d.Steps)) return "the counts";
            if (!Int(root, "noteBehaviour", out d.NoteVersion) || d.NoteVersion is < 0 or > 0xFFFF) return "the note-behaviour version";
            if (!root.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Array || tags.GetArrayLength() > MaxTags) return "the tags";
            var list = new List<string>();
            foreach (var t in tags.EnumerateArray())
            {
                if (t.ValueKind != JsonValueKind.String) return "a tag";
                string s = t.GetString() ?? "";
                if (s.Length == 0 || s.Length > MaxTagLength) return "a tag";
                list.Add(s);
            }
            d.Tags = list.ToArray();
            return ParseExtras(root, d);
        }
        catch (JsonException e) { return "the header is not JSON: " + e.Message; }
    }

    /// <summary>The optional fields of 2026-12-03 (root, rip, userTags, library). Absent = not known; present and wrong = damaged. The reader also takes the two shapes the parallel first builds wrote (a root without
    /// "midi" for a drum, "hz" left out; rip "aram" as "$hex" strings, "listenFrames", no "game"), so no preset made by either is refused.</summary>
    private static string? ParseExtras(JsonElement root, PresetData d)
    {
        static bool Num(JsonElement o, string name, out double v) { v = 0; return o.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out v) && double.IsFinite(v); }
        static bool Bad(JsonElement o, string name, JsonValueKind kind) => o.TryGetProperty(name, out var e) && e.ValueKind != kind;
        if (root.TryGetProperty("root", out var r))
        {
            if (r.ValueKind != JsonValueKind.Object || !Str(r, "how", 32, out string how) || how.Length == 0 || Bad(r, "midi", JsonValueKind.Number) || Bad(r, "hz", JsonValueKind.Number) || Bad(r, "confidence", JsonValueKind.Number)) return "the root key";
            bool hasMidi = Num(r, "midi", out double midi);
            if (!hasMidi && how != "none") return "the root key";
            if (!hasMidi) midi = 60;
            if (!Num(r, "hz", out double hz)) hz = how == "none" ? 0 : 440 * Math.Pow(2, (midi - 69) / 12.0);
            Num(r, "confidence", out double conf);
            d.Root = new PresetRoot(midi, hz, how, Math.Clamp(conf, 0, 1));
        }
        if (root.TryGetProperty("rip", out var rp))
        {
            if (rp.ValueKind != JsonValueKind.Object) return "the rip details";
            var rip = new PresetRipInfo();
            foreach (var (name, max) in new[] { ("game", MaxGame), ("romSha1", MaxSha1), ("driver", 40), ("envelope", 200) })
                if (rp.TryGetProperty(name, out _) && !Str(rp, name, max, out _)) return "the rip details";
            Str(rp, "game", MaxGame, out rip.Game); Str(rp, "romSha1", MaxSha1, out rip.RomSha1); Str(rp, "envelope", 200, out rip.Envelope);
            if (Str(rp, "driver", 40, out string drv)) rip.Driver = drv;
            if (rp.TryGetProperty("frame", out var fr) && !fr.TryGetInt64(out rip.Frame)) return "the rip details";
            if (Bad(rp, "notes", JsonValueKind.Number) || rp.TryGetProperty("notes", out var nn) && !nn.TryGetInt32(out rip.Notes)) return "the rip details";
            if (Num(rp, "listenSeconds", out double ls)) rip.ListenSeconds = ls;
            else if (Int(rp, "listenFrames", out int lf)) rip.ListenSeconds = lf / 60.0;
            if (Num(rp, "playedLo", out double lo) && Num(rp, "playedHi", out double hi)) { rip.PlayedLo = lo; rip.PlayedHi = hi; }
            int[]? srcn = rp.TryGetProperty("srcn", out _) ? IntArray(rp, "srcn") : [];
            string[]? brr = rp.TryGetProperty("brrSha1", out _) ? StrArray(rp, "brrSha1", 40) : [];
            int[]? aram = rp.TryGetProperty("aram", out _) ? AddressArray(rp, "aram") : [];
            if (srcn == null || aram == null || brr == null) return "the rip details";
            int[]? gameVol = rp.TryGetProperty("gameVol", out _) ? IntArray(rp, "gameVol") : [];
            if (gameVol == null || gameVol.Length is not (0 or 2) || gameVol.Any(x => x is < -128 or > 127)) return "the rip details";
            rip.GameVol = gameVol;
            rip.Srcn = srcn; rip.Aram = aram; rip.BrrSha1 = brr;
            d.Rip = rip;
        }
        if (root.TryGetProperty("userTags", out _))
        {
            var ut = StrArray(root, "userTags", MaxTagLength);
            if (ut == null || ut.Length > MaxTags || ut.Any(t => t.Length == 0)) return "the user tags";
            d.UserTags = ut;
        }
        if (root.TryGetProperty("library", out var lib))
        {
            if (lib.ValueKind != JsonValueKind.Object || !lib.TryGetProperty("favourite", out var fav) || fav.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || !Int(lib, "rating", out d.Rating)) return "the library notes";
            d.Favourite = fav.GetBoolean();
        }
        return null;
    }

    private static int[]? IntArray(JsonElement o, string name)
    {
        if (!o.TryGetProperty(name, out var a) || a.ValueKind != JsonValueKind.Array || a.GetArrayLength() > 64) return null;
        var l = new List<int>();
        foreach (var e in a.EnumerateArray()) { if (e.ValueKind != JsonValueKind.Number || !e.TryGetInt32(out int v)) return null; l.Add(v); }
        return l.ToArray();
    }

    /// <summary>Audio-RAM addresses: numbers, or "$1A2B" / "1A2B" strings (the shape one first build wrote).</summary>
    private static int[]? AddressArray(JsonElement o, string name)
    {
        if (!o.TryGetProperty(name, out var a) || a.ValueKind != JsonValueKind.Array || a.GetArrayLength() > 64) return null;
        var l = new List<int>();
        foreach (var e in a.EnumerateArray())
        {
            if (e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out int v)) { l.Add(v); continue; }
            string s = e.ValueKind == JsonValueKind.String ? (e.GetString() ?? "").TrimStart('$') : "";
            if (s.Length is 0 or > 4 || !int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out int h)) return null;
            l.Add(h);
        }
        return l.ToArray();
    }

    private static string[]? StrArray(JsonElement o, string name, int max)
    {
        if (!o.TryGetProperty(name, out var a) || a.ValueKind != JsonValueKind.Array || a.GetArrayLength() > 64) return null;
        var l = new List<string>();
        foreach (var e in a.EnumerateArray()) { if (e.ValueKind != JsonValueKind.String) return null; string s = e.GetString() ?? ""; if (s.Length > max) return null; l.Add(s); }
        return l.ToArray();
    }

    private static bool Int(JsonElement o, string name, out int v)
    {
        v = 0;
        return o.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out v);
    }

    private static bool Str(JsonElement o, string name, int max, out string v)
    {
        v = "";
        if (!o.TryGetProperty(name, out var e) || e.ValueKind != JsonValueKind.String) return false;
        string s = e.GetString() ?? "";
        if (s.Length > max) return false;
        v = s;
        return true;
    }

    /// <summary>The checksum a file ends with (also the cheapest "is this the same preset" test).</summary>
    public static uint Checksum(byte[] file) => file.Length >= 4 ? U32(file, file.Length - 4) : 0;
}

/// <summary>Turns what the Instruments tab hands over (the packed instrument, the clean one, the history, the context) into a preset.</summary>
public static class PresetMaker
{
    /// <summary>The words an instrument kind is tagged with.</summary>
    public static string KindTag(InstrumentKind k) => k switch
    {
        InstrumentKind.SnesSample => "sample", InstrumentKind.OpnPatch => "fm patch", InstrumentKind.OpnDac => "dac", InstrumentKind.PsgTones => "psg tones", InstrumentKind.PsgNoise => "psg noise",
        InstrumentKind.OpllUser => "fm user", InstrumentKind.OpllRom => "fm rom", InstrumentKind.GbPulse1 or InstrumentKind.GbPulse2 or InstrumentKind.NesPulse1 or InstrumentKind.NesPulse2 => "pulse",
        InstrumentKind.GbWave => "wave", InstrumentKind.GbNoise or InstrumentKind.NesNoise => "noise", InstrumentKind.NesTriangle => "triangle", InstrumentKind.NesDmc => "dmc", _ => "instrument",
    };

    /// <summary>Null with the reason when the parts are not a good instrument; otherwise a preset (not yet written: <see cref="PresetFile.TryWrite"/> checks the rest). Tags default to the console, the kind and clean or corrupted.</summary>
    public static PresetData? Make(string name, string instrumentName, string sourceGame, string sourceSha1, string notes, long createdUnix, byte[] packedNow, byte[] packedClean, byte[] history, byte[] context, out string? problem, string[]? tags = null)
    {
        var inst = InstrumentCodec.Unpack(packedNow, out string? p1);
        if (inst == null) { problem = "the instrument is " + p1; return null; }
        var h = InstrumentHistory.Deserialize(history, out string? p2);
        if (h == null) { problem = "the history is " + p2; return null; }
        int steps = h.Operations.Take(h.Cursor).Count(o => o.Kind is not (OpKind.Lock or OpKind.Unlock));
        var d = new PresetData
        {
            Name = name.Trim(), InstrumentName = instrumentName, SourceGame = sourceGame, SourceSha1 = sourceSha1.ToLowerInvariant(), Notes = notes, CreatedUnix = createdUnix,
            Console = inst.Console, Kind = inst.Kind, Index = inst.Index, Steps = steps, Instrument = packedNow, Clean = packedClean, History = history, Context = context,
            Tags = tags ?? [PresetFile.ConsoleName(inst.Console).ToLowerInvariant(), KindTag(inst.Kind), steps > 0 ? "corrupted" : "clean"],
        };
        problem = null;
        return d;
    }
}

/// <summary>Test-only switches that inject a deliberate bug into the preset library, so a verifier can be shown able to fail. Zero (the default) is the real code; nothing sets it outside the self-test.</summary>
internal static class PresetMutants
{
    public static int Active;
    public const int CrcNotChecked = 1, HistoryNotChecked = 2, LibraryOverwrites = 3, SectionCrcNotChecked = 4, LoadsWrongBytes = 5, ImportSkipsValidation = 6, SnesEnvelopeDropped = 7, SnesTuningDropped = 8, GenesisPatchIndexOff = 9,
        GbDutyDropped = 10, ProjectKeepsNothing = 11, ExportWritesWrong = 12, SearchIgnoresTags = 13, RenameKeepsOldName = 14, DeleteKeepsFile = 15,
        NoteNotChecked = 16, NoteRecipesDropped = 17, VoiceIgnored = 18,
        // SNES instrument management (2026-12-03): the rip, the library and the export
        RipRingIgnored = 19, RipRootOctaveOff = 20, RipTuneNotBaked = 21, RipRampDropped = 22, DedupByteIdentity = 23, ExtraRootWritable = 24, ExportLoopDropped = 25, DropIgnored = 26, ExtrasDropped = 27, FormatBumped = 28,
        RipLoopSnapIgnored = 29, RipKeepsGamePan = 30,
        // the instrument library (2026-12-05): the rip dialog saves without asking about a duplicate; the dialog suggests one zone whatever the game played; the dialog saves the suggestion, not the user's dragged splits
        DupNotAsked = 31, ZonesNotSuggested = 32, ZoneEditsDropped = 33;
    public static bool On(int m) => Active == m;
}
