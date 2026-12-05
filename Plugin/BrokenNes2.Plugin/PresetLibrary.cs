// Round 6 (presets): the preset library behind the Presets tab (Ui/Contracts.cs: IPresetLibrary), over the folder library (Presets/PresetStore.cs) and the preset the editor's instance holds. One library for the whole process, registered through the UiBoot seam in this file.
//
// Where the files are: %APPDATA%\BrokenNes\Presets (subfolders are categories; a new preset goes in the folder of the game it was ripped from). The environment variable BROKENNES_PRESETS_DIR names another folder (tests, a portable setup); it is read every time, so a test can point
// the library at a scratch folder and back. No preset ships with the product, and a preset ripped from a game holds the game's samples: it stays on the user's computer (git ignores the extension).
//
// "Load" and "Audition" act on the instance whose editor is handling the event (PresetHost.Current). The preset an instance holds that the library has no file for (the library file was moved or deleted, or the project came from another computer) is listed too, as "in this FL project".
using BrokenNes2.Instruments;
using BrokenNes2.Presets;

namespace BrokenNes2.Ui;

internal static partial class UiBoot
{
    static partial void RegisterPresetLibrary() => UiServices.Presets = PresetLibrary.Instance;
}

internal sealed class PresetLibrary : IPresetLibrary, IPresetCapture, IPresetRip, IPresetLibraryMore
{
    public static readonly PresetLibrary Instance = new();
    public const string ProjectPrefix = "project:";

    /// <summary>The library's folder: BROKENNES_PRESETS_DIR, else %APPDATA%\BrokenNes\Presets.</summary>
    public static string FolderPath()
    {
        string? env = Environment.GetEnvironmentVariable("BROKENNES_PRESETS_DIR");
        return !string.IsNullOrWhiteSpace(env) ? env : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BrokenNes", "Presets");
    }

    /// <summary>Section 4: extra read-only folders. BROKENNES_PRESETS_EXTRA (folders separated by ';', tests) and the plugin setting "PresetRoots" (the Presets tab's Folders button), both read every time.</summary>
    public static List<string> ExtraRootPaths()
    {
        var list = new List<string>();
        foreach (var src in new[] { Environment.GetEnvironmentVariable("BROKENNES_PRESETS_EXTRA"), Prefs.Get("PresetRoots") })
            foreach (var part in (src ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (!list.Contains(part, StringComparer.OrdinalIgnoreCase) && !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(part)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(FolderPath())), StringComparison.OrdinalIgnoreCase)) list.Add(part);
        return list;
    }

    private readonly List<PresetStore> extras = new();
    private string extrasKey = "";

    private List<PresetStore> Extras
    {
        get
        {
            var paths = ExtraRootPaths();
            string key = string.Join(";", paths);
            if (key != extrasKey) { extras.Clear(); foreach (var pth in paths) { var ps = new PresetStore(pth, readOnly: true); ps.Refresh(force: true); extras.Add(ps); } extrasKey = key; folderChanges++; }
            return extras;
        }
    }

    /// <summary>The store an id belongs to and the id inside it: "@N/..." is extra root N, anything else the main library.</summary>
    private (PresetStore St, string Id) At(string id)
    {
        if (id.Length > 2 && id[0] == '@')
        {
            int slash = id.IndexOf('/');
            if (slash > 1 && int.TryParse(id.AsSpan(1, slash - 1), out int n) && n >= 0 && n < Extras.Count) return (Extras[n], id[(slash + 1)..]);
        }
        return (Store, id);
    }

    private PresetStore? store;
    private string? storeFolder;
    private long folderChanges;

    private PresetStore Store
    {
        get
        {
            string folder = FolderPath();
            if (store == null || !string.Equals(storeFolder, folder, StringComparison.OrdinalIgnoreCase)) { store = new PresetStore(folder); storeFolder = folder; folderChanges++; }
            return store;
        }
    }

    public string? Unavailable => null;

    public long Version
    {
        get
        {
            var s = Store;
            s.Refresh();
            long ex = 0; foreach (var x in Extras) { x.Refresh(); ex = ex * 31 + x.Version; }
            var lp = PresetHost.Current?.Preset;
            return unchecked(s.Version * 1_000_003L + ex * 7L + folderChanges * 7919L + (lp == null ? 0 : PresetFile.Checksum(lp.File) + 1));      // moves with the folder, and with the preset the editor's instance holds
        }
    }

    /// <summary>Looks at the folder again now; returns how many presets (files) it lists.</summary>
    public int Rescan() { Store.Refresh(force: true); foreach (var x in Extras) x.Refresh(force: true); return Store.Entries.Count; }

    private bool InLibrary(LoadedPreset lp)
    {
        uint crc = PresetFile.Checksum(lp.File);
        return Store.Entries.Any(e => e.Problem == null && e.Crc == crc && e.Size == lp.File.Length);
    }

    private static string ProjectId(LoadedPreset lp) => ProjectPrefix + PresetFile.Checksum(lp.File).ToString("X8");

    // ---- listing ----

    public IReadOnlyList<PresetSummary> Search(string text, string? console)
    {
        var rows = new List<PresetSummary>();
        var lp = PresetHost.Current?.Preset;
        if (lp != null && !InLibrary(lp))
        {
            string c = PresetFile.ConsoleName(lp.Data.Console);
            var words = (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool hit = (console == null || console == c) && words.All(w => lp.Data.Name.Contains(w, StringComparison.OrdinalIgnoreCase) || lp.Data.SourceGame.Contains(w, StringComparison.OrdinalIgnoreCase) || lp.Data.Tags.Any(t => t.Contains(w, StringComparison.OrdinalIgnoreCase)) || c.Contains(w, StringComparison.OrdinalIgnoreCase));
            if (hit) rows.Add(new PresetSummary(ProjectId(lp), lp.Data.Name, c, "This project", "kept in this FL project only; the library has no file for it"));
        }
        foreach (var e in Store.Search(text ?? "", console)) rows.Add(new PresetSummary(e.Id, e.Name, e.ConsoleName, e.Category, e.Detail));
        for (int n = 0; n < Extras.Count; n++)
            foreach (var e in Extras[n].Search(text ?? "", console)) rows.Add(new PresetSummary($"@{n}/{e.Id}", e.Name, e.ConsoleName, Path.GetFileName(Path.TrimEndingDirectorySeparator(Extras[n].Root)) + " (read-only) / " + e.Category, e.Detail));
        return rows;
    }

    public PresetDetails? Details(string id)
    {
        if (id.StartsWith(ProjectPrefix, StringComparison.Ordinal))
        {
            var lp = PresetHost.Current?.Preset;
            if (lp == null || ProjectId(lp) != id) return null;
            var d = lp.Data;
            return new PresetDetails(id, d.Name, PresetFile.ConsoleName(d.Console), "This project", d.SourceGame, d.SourceSha1, d.Tags, d.Notes, d.FieldCount, d.BlobCount, d.HasNoteBehaviour, "this project");
        }
        var (st, rid) = At(id);
        var e = st.Entries.FirstOrDefault(x => x.Id == rid);
        if (e == null) return null;
        if (e.Problem != null) return new PresetDetails(id, e.Name, "?", e.Category, "", "", [], "This file cannot be opened: " + e.Problem + ". It is listed so that it is not hidden; delete it, or replace it with a good copy.", 0, 0, false, "library");
        return new PresetDetails(id, e.Name, e.ConsoleName, e.Category, e.Game, e.Sha1, e.Tags, (e.RootText.Length > 0 ? "Root " + e.RootText + ". " : "") + e.Notes, e.Fields, e.Blobs, e.HasNoteBehaviour, st.ReadOnly ? "a read-only folder: " + st.Root : "library");
    }

    // ---- actions ----

    public ActionResult Add(PresetDraft draft)
    {
        if (draft.Payload is not InstrumentPayload pl) return ActionResult.Refused("This instrument was not packaged by the instrument model; it cannot be kept as a preset.");
        var host = PresetHost.Current;
        string sha = host?.Emulator?.SourceGameSha1() ?? "";
        string instrumentName = draft.Name.EndsWith(" (corrupted)", StringComparison.Ordinal) ? draft.Name[..^12] : draft.Name;
        var d = PresetMaker.Make(draft.Name.Trim(), instrumentName, draft.SourceGame, sha, draft.Notes, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), pl.Packed, pl.CleanPacked, pl.HistoryBytes, pl.Context, out string? problem);
        if (d == null) return ActionResult.Refused("This instrument cannot be kept as a preset: " + problem);
        if (host?.Emulator?.Snapshot is { } frozen)
        {
            PresetNote.Attach(d, frozen.Recipes, d.Index);       // (the game voices of this sample: what the driver was heard doing with it, Presets/PresetNote.cs)
            // 2026-12-03: the rip's root, envelope and software ramp from the listening window (the one planner, Instruments/SnesRip.cs); the name the user typed stays
            if (d.Console == ConsoleId.Snes && d.Kind == InstrumentKind.SnesSample && PresetRip.Plan(frozen, frozen.ListenNotes, d.Index, d.SourceGame, null, null, out _) is { } plan)
            {
                plan.Name = d.Name;
                PresetRip.Apply(d, plan, sha, host!.Emulator!.FramesRun);
            }
        }
        var r = Store.Add(d);
        Store.Refresh(force: true);
        return r.Ok ? ActionResult.Done(r.Message + ". Open the Presets tab to rename it or play it with no ROM.") : ActionResult.Refused(r.Message);
    }

    // ---- SNES rips (SNES instrument management, 2026-12-03: Instruments/SnesRip.cs) ----

    /// <summary>Rips sample <paramref name="srcn"/> of the frozen SNES game on <paramref name="emu"/> into the library: the game's envelope (from its notes in the listening window), a musical root baked into the tuning, the game's
    /// balance and flags, the header facts (root, rip, the sample's SHA-1). <paramref name="userName"/>: a name (the Runaway tree's), else the rip's own. The same instrument already in the library is not written twice:
    /// the answer says where it is (<paramref name="id"/> = that file).</summary>
    internal ActionResult Rip(Emulator emu, int srcn, string? userName, out string? id)
    {
        id = null;
        if (emu.Snapshot is not { } snap) return ActionResult.Refused("Switch Instrument Runaway on in a SNES game first: a rip takes a sample from the frozen game.");
        var uses = SnesRip.UsesOf(snap);
        var f = SnesRip.Analyse(snap, srcn, uses != null && uses.TryGetValue(srcn, out var u) ? u : null, out string? why);
        if (f == null) return ActionResult.Refused("Cannot rip: " + why + ".");
        string game = emu.RomPath is { } p ? Path.GetFileName(p) : emu.RomDisplayName;
        if (string.IsNullOrWhiteSpace(userName))
        {
            if (snap.SampleAt(srcn) is { } info && info.Blocks > 0) userName = emu.RunawayName(RunawayKey.Snes(snap, info));        // (the name the user gave the row in the Runaway tree, kept in the project)
        }
        string name = SnesRip.Name(game, f, userName);
        var d = SnesRip.MakePreset(snap, f, name, game, emu.SourceGameSha1() ?? "", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), emu.FramesRun, snap.ListenSeconds, out string? problem);
        if (d == null) return ActionResult.Refused("This sample cannot be kept as a preset: " + problem);
        if (snap.Recipes.Length > 0) PresetNote.Attach(d, snap.Recipes, d.Index);       // (the game voices of this sample, as Send to Presets always kept them)
        LastRipFacts = f;
        var twin = Store.Twin(d);
        if (twin != null) { id = twin.Id; return ActionResult.Done($"Already in the library as \"{twin.Name}\" ({twin.Id}): the same sample, loop, envelope and tuning. Nothing new was written."); }
        var variants = Store.Variants(d);
        var r = Store.Add(d);
        Store.Refresh(force: true);
        id = r.Id;
        if (!r.Ok) return ActionResult.Refused(r.Message);
        string more = $" {f.RootText}; envelope: {f.EnvelopeSource}.";
        if (variants.Count > 0) more += $" The library has {variants.Count} other preset{(variants.Count == 1 ? "" : "s")} of the same sample with another envelope or tuning (\"{variants[0].Name}\").";
        return ActionResult.Done(r.Message + "." + more);
    }

    /// <summary>What the last rip decided (tests and the Runaway tree's message).</summary>
    internal SnesRipFacts? LastRipFacts { get; private set; }

    // ---- instrument extraction in ROM mode (Emulator.Extract.cs) ----

    public string? CaptureLabel
    {
        get
        {
            var host = PresetHost.Current;
            if (host?.Emulator is not { } emu || emu.ExtractConsole is not { } console) return null;
            if (emu.ExtractWaiting) return "Waiting for a note ... (click to cancel)";
            return "Capture next note: " + BrokenNes2.Extract.CapturedNote.ChannelName(console, CaptureChannel(console, host.RequestedChannel));
        }
    }

    /// <summary>The capture channel the Emulator tab's Channel (or Voice) names: NES / Game Boy 0-3; Sega the PSG's four on 0-3, FM 1-9 (Voice) on 4-12, the Genesis DAC on 10;
    /// SNES the S-DSP voice: Channel 1-4 are voices 1-4, Voice FM 1-8 voices 1-8.</summary>
    internal static int CaptureChannel(ConsoleId console, int requested)
    {
        int count = BrokenNes2.Extract.ExtractChips.ChannelCount(console);
        if (console is ConsoleId.Nes or ConsoleId.GameBoy) return Math.Clamp(requested, 0, 3);
        if (console == ConsoleId.Snes) return Math.Clamp(requested >= Ch.Fm1 ? requested - Ch.Fm1 : requested, 0, 7);
        if (requested == Ch.Dac && console == ConsoleId.Genesis) return BrokenNes2.Extract.ExtractChips.GenDac;
        if (requested >= Ch.Fm1 && requested <= Ch.Fm9) return Math.Clamp(BrokenNes2.Extract.ExtractChips.Fm1 + requested - Ch.Fm1, 0, console == ConsoleId.Genesis ? BrokenNes2.Extract.ExtractChips.GenDac - 1 : count - 1);
        return Math.Clamp(requested, 0, 3);
    }

    public bool CaptureWaiting => PresetHost.Current?.Emulator?.ExtractWaiting == true;

    public ActionResult Capture()
    {
        var host = PresetHost.Current;
        if (host?.Emulator is not { } emu) return ActionResult.Refused("No FL instance is attached to this window.");
        if (emu.ExtractWaiting) { emu.CancelExtract(); return ActionResult.Done("Capture cancelled."); }
        string? why = emu.StartExtract(CaptureChannel(emu.ExtractConsole ?? ConsoleId.Nes, host.RequestedChannel));
        return why == null ? ActionResult.Done("Play the game: the channel's next note is captured when it ends (the Channel on the Emulator tab picks the channel).") : ActionResult.Refused("Cannot capture: " + why + ".");
    }

    public ActionResult? CapturePoll()
    {
        var host = PresetHost.Current;
        if (host?.Emulator is not { } emu) return null;
        var (n, failed) = emu.TakeExtracted();
        if (failed != null) return ActionResult.Refused("Nothing captured: " + failed + ".");
        if (n == null) return null;
        var d = BrokenNes2.Extract.CapturePreset.Make(n, "", emu.ExtractGameName, emu.SourceGameSha1() ?? "", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), out string? problem);
        if (d == null) return ActionResult.Refused("The note could not be made a preset: " + problem);
        var r = Store.Add(d);
        Store.Refresh(force: true);
        return r.Ok ? ActionResult.Done($"Captured {n.Describe()}: {r.Message}.") : ActionResult.Refused(r.Message);
    }

    public ActionResult Load(string id)
    {
        var host = PresetHost.Current;
        if (host == null) return ActionResult.Refused("No FL instance is attached to this window.");
        if (id.StartsWith(ProjectPrefix, StringComparison.Ordinal))
            return host.Preset != null && ProjectId(host.Preset) == id ? host.LoadPresetFile(host.Preset.File, host.Preset.LibraryId) : ActionResult.Refused("That preset is not in this project any more.");
        var (lst, lid) = At(id);
        var r = lst.Load(lid, out var bytes);
        if (r.Data == null || bytes == null) return ActionResult.Refused("Cannot load: " + r.Problem);
        return host.LoadPresetFile(PresetMutants.On(PresetMutants.LoadsWrongBytes) ? bytes.AsSpan(0, bytes.Length - 1).ToArray() : bytes, id);
    }

    public ActionResult Rename(string id, string newName)
    {
        if (id.StartsWith(ProjectPrefix, StringComparison.Ordinal)) return ActionResult.Refused("This copy lives in the FL project only. Export it, import the file, and rename that one.");
        var host = PresetHost.Current;
        bool held = host?.Preset?.LibraryId == id;               // the instance plays this very file: it follows the rename, so that the library and the project do not end up with two spellings of one preset
        var (rst, rid) = At(id);
        var r = rst.Rename(rid, newName);
        if (!r.Ok) return ActionResult.Refused(r.Message);
        if (held && r.Id != null)
        {
            var again = rst.Load(r.Id, out var bytes);
            if (again.Data != null && bytes != null && host!.AdoptPreset(bytes, r.Id, out _) != null)
                return ActionResult.Done(r.Message + ". (This instance keeps the preset under its old name: the renamed file could not be loaded into it.)");
        }
        return ActionResult.Done(r.Message);
    }

    public ActionResult Delete(string id)
    {
        if (id.StartsWith(ProjectPrefix, StringComparison.Ordinal))
        {
            var host = PresetHost.Current;
            if (host?.Preset == null || ProjectId(host.Preset) != id) return ActionResult.Refused("That preset is not in this project any more.");
            string name = host.Preset.Data.Name;
            host.ClearPreset();
            return ActionResult.Done($"\"{name}\" is no longer kept in this project; this instance plays nothing until a preset is loaded.");
        }
        var (dst, did) = At(id);
        var r = dst.Delete(did);
        return r.Ok ? ActionResult.Done(r.Message) : ActionResult.Refused(r.Message);
    }

    public ActionResult Export(string id, string path)
    {
        if (id.StartsWith(ProjectPrefix, StringComparison.Ordinal))
        {
            var lp = PresetHost.Current?.Preset;
            if (lp == null || ProjectId(lp) != id) return ActionResult.Refused("That preset is not in this project any more.");
            var pr = PresetStore.ExportBytes(lp.File, path, lp.Data.Name);
            return pr.Ok ? ActionResult.Done(pr.Message) : ActionResult.Refused(pr.Message);
        }
        var (est, eid) = At(id);
        var r = est.Export(eid, path);
        return r.Ok ? ActionResult.Done(r.Message) : ActionResult.Refused(r.Message);
    }

    public ActionResult Import(string path)
    {
        var r = Store.Import(path);
        Store.Refresh(force: true);
        return r.Ok ? ActionResult.Done(r.Message) : ActionResult.Refused(r.Message);
    }

    public ActionResult Audition(string id)
    {
        var host = PresetHost.Current;
        if (host == null) return ActionResult.Refused("No FL instance is attached to this window: there is nothing to play through.");
        PresetData? data;
        if (id.StartsWith(ProjectPrefix, StringComparison.Ordinal))
        {
            if (host.Preset == null || ProjectId(host.Preset) != id) return ActionResult.Refused("That preset is not in this project any more.");
            data = host.Preset.Data;
        }
        else
        {
            var (ast, aid) = At(id);
            var r = ast.Load(aid, out _);
            if (r.Data == null) return ActionResult.Refused("Cannot play: " + r.Problem);
            data = r.Data;
        }
        var play = PresetPlayable.Build(data, out string? why);
        if (play == null) return ActionResult.Refused("Cannot play: " + why);
        return host.StartAudition(play);
    }

    // ---- SNES instrument management (2026-12-03): the rip dialog (IPresetRip) ----

    /// <summary>The draft made a preset and ripped: the root (moved by <paramref name="octaves"/>), the envelope from the listen window, the name from the tree or the rip.</summary>
    private PresetData? RipOf(PresetDraft draft, int octaves, out RipPlan? plan, out string? problem) => RipOf(draft, octaves, null, out plan, out problem);

    private PresetData? RipOf(PresetDraft draft, int octaves, ZonePlan? zones, out RipPlan? plan, out string? problem)
    {
        plan = null;
        var host = PresetHost.Current;
        if (draft.Payload is not InstrumentPayload pl || pl.Console != ConsoleId.Snes) { problem = "not a SNES sample"; return null; }
        if (host?.Emulator?.Snapshot is not { } snap) { problem = "no frozen SNES game"; return null; }
        string sha = host.Emulator.SourceGameSha1() ?? "";
        var d = PresetMaker.Make(draft.Name.Trim().Length > 0 ? draft.Name.Trim() : "rip", draft.Name, draft.SourceGame, sha, draft.Notes, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), pl.Packed, pl.CleanPacked, pl.HistoryBytes, pl.Context, out problem);
        if (d == null) return null;
        PresetNote.Attach(d, snap.Recipes, d.Index);
        plan = PresetRip.Plan(snap, snap.ListenNotes, d.Index, draft.SourceGame, draft.Name, null, out problem);
        if (plan == null) return null;
        if (octaves != 0 && !plan.Drum) plan = PresetRip.Plan(snap, snap.ListenNotes, d.Index, draft.SourceGame, draft.Name, plan.Root.Midi + 12 * octaves, out problem);
        if (plan == null) return null;
        LastRipFacts = plan.Facts;
        problem = PresetRip.Apply(d, plan, sha, host.Emulator.FramesRun);
        if (problem == null && zones != null && zones.Primary == d.Index) problem = ZoneSuggest.Build(d, zones, ZoneSuggest.FactsOf(snap));
        return problem == null ? d : null;
    }

    public ZonePlan? SuggestZones(PresetDraft draft)
    {
        if (draft.Payload is not InstrumentPayload pl || pl.Console != ConsoleId.Snes) return null;
        if (PresetHost.Current?.Emulator?.Snapshot is not { } snap) return null;
        var inst = InstrumentCodec.Unpack(pl.Packed, out _);
        if (inst == null) return null;
        var plan = ZoneSuggest.Suggest(snap, inst.Index);
        if (PresetMutants.On(PresetMutants.ZonesNotSuggested)) plan = new ZonePlan { Primary = inst.Index, Spans = [new ZoneSpan { Srcn = inst.Index, Lo = 0, Hi = 127 }], Candidates = [inst.Index] };
        return plan;
    }

    /// <summary>The question to ask when the library holds the same samples (2026-12-05: "Detect and ask"), "" when it does not.</summary>
    private string DupQuestion(PresetData d)
    {
        var (same, variant) = Twin(d);
        return same != null ? $"Already in the library as \"{same.Name}\" (same sample and sound): use it, or save this as a new variant?"
            : variant != null ? $"The same sample is in the library as \"{variant.Name}\" (another envelope, root or zones): use it, or save this as a new variant?" : "";
    }

    public string DuplicateOf(PresetDraft draft, int octaves, ZonePlan? zones)
    {
        var d = RipOf(draft, octaves, zones, out _, out _);
        return d == null ? "" : DupQuestion(d);
    }

    /// <summary>The library entry with the same samples and sound as <paramref name="d"/> (section 2.4), or one with the same samples only (a variant), or null.</summary>
    private (StoreEntry? Same, StoreEntry? Variant) Twin(PresetData d)
    {
        if (PresetPrint.SampleKey(d).Length == 0) return (null, null);
        Store.Refresh(force: true);                    // (files moved or deleted outside the plugin since the last listing)
        foreach (var x in Extras) x.Refresh(force: true);
        var (same, variant) = LibraryDup.Find(Store.Entries.Concat(Extras.SelectMany(x => x.Entries)), d);
        return PresetMutants.On(PresetMutants.DupNotAsked) ? (null, null) : (same, variant);
    }

    public RipPreview? PreviewRip(PresetDraft draft, int octaves)
    {
        var d = RipOf(draft, octaves, out var plan, out _);
        if (d == null || plan == null) return null;
        var (same, variant) = Twin(d);
        string dup = same != null ? $"Already in the library as \"{same.Name}\" ({same.Category}): Save keeps a second copy." : variant != null ? $"The same sample is in the library as \"{variant.Name}\" with another envelope or root: this one is a variant." : "";
        string root = plan.Drum ? "no clear pitch: a drum (plays at its own rate on C5)" : $"{BrokenNes2.Record.RecRoot.NoteName(plan.Root.Midi)}  ({RootWords(plan.Root.How)}{(octaves != 0 ? $", moved {octaves:+0;-0} octave{(Math.Abs(octaves) == 1 ? "" : "s")}" : "")})";
        return new RipPreview($"Rip of sample {plan.Srcn} from {(plan.Game.Length > 0 ? plan.Game : "the game")}", plan.Name, root, plan.EnvSource, dup, string.Join(" ", plan.Lines),
            PresetStore.CategoryFolder(draft.SourceGame), string.Join(", ", d.Tags.Where(t => t is "drum")), plan.Balance);
    }

    /// <summary>How a root was found, in words for the dialog.</summary>
    private static string RootWords(string how) => how == "user" ? "set here"
        : (how.StartsWith("yin-weak", StringComparison.Ordinal) ? "the sample's pitch, taken loosely: the game played it as a melody" : "the sample's pitch")
          + (how.Contains("+loop", StringComparison.Ordinal) ? ", on its loop's harmonics" : "") + (how.Contains("+game-notes", StringComparison.Ordinal) ? ", cents from the game's notes" : "");

    public ActionResult AuditionRip(PresetDraft draft, int octaves)
    {
        var host = PresetHost.Current;
        if (host == null) return ActionResult.Refused("No FL instance is attached to this window.");
        var d = RipOf(draft, octaves, out var plan, out string? why);
        if (d == null || plan == null) return ActionResult.Refused("Cannot play: " + why);
        var play = PresetPlayable.Build(d, out why);
        if (play == null) return ActionResult.Refused("Cannot play: " + why);
        return host.StartAuditionAt(play, plan.Drum ? 60 : (int)Math.Round(plan.Root.Midi));
    }

    public ActionResult AddRip(PresetDraft draft, string name, string folder, string tags, int octaves, bool loadHere) => AddRip(draft, name, folder, tags, octaves, loadHere, null, RipDup.NewVariant);

    public ActionResult AddRip(PresetDraft draft, string name, string folder, string tags, int octaves, bool loadHere, ZonePlan? zones, RipDup dup)
    {
        var d = RipOf(draft, octaves, zones, out _, out string? why);
        if (d == null) return ActionResult.Refused("This instrument cannot be kept as a preset: " + why);
        name = (name ?? "").Trim();
        if (name.Length == 0) return ActionResult.Refused("A preset needs a name.");
        d.Name = name.Length > PresetFile.MaxName ? name[..PresetFile.MaxName] : name;
        d.UserTags = SplitTags(tags);
        if (dup != RipDup.NewVariant)
        {
            var (same, variant) = Twin(d);
            var have = same ?? variant;
            if (have != null)
            {
                if (dup == RipDup.Ask) return ActionResult.Refused(DupQuestion(d));
                // "Use existing": nothing is written; the library's one is loaded here when asked
                int xi = Extras.FindIndex(x => x.Entries.Contains(have));
                string id = xi >= 0 ? $"@{xi}/{have.Id}" : have.Id;
                if (loadHere && PresetHost.Current is { } h0)
                {
                    var (st, rid) = At(id);
                    var file = st.PathOf(rid) is { } path && File.Exists(path) ? File.ReadAllBytes(path) : null;
                    if (file == null) return ActionResult.Refused($"\"{have.Name}\" is in the library but its file cannot be read.");
                    var lr0 = h0.LoadPresetFile(file, id);
                    return lr0.Ok ? ActionResult.Done($"Kept the library's \"{have.Name}\" (nothing new written); this instance plays it now.") : ActionResult.Refused($"\"{have.Name}\" could not be loaded here: " + lr0.Message);
                }
                return ActionResult.Done($"Kept the library's \"{have.Name}\": nothing new was written.");
            }
        }
        if (dup == RipDup.NewVariant && Twin(d) is var (s2, v2) && (s2 ?? v2) != null) LibraryDup.MarkVariant(d);
        var bytes = PresetFile.TryWrite(d, out why);
        if (bytes == null) return ActionResult.Refused("This instrument cannot be kept as a preset: " + why);
        var r = Store.AddIn(bytes, d, string.IsNullOrWhiteSpace(folder) ? PresetStore.CategoryFolder(d.SourceGame) : folder);
        Store.Refresh(force: true);
        if (!r.Ok) return ActionResult.Refused(r.Message);
        if (loadHere && PresetHost.Current is { } host && r.Id != null)
        {
            var lr = host.LoadPresetFile(bytes, r.Id);
            return lr.Ok ? ActionResult.Done(r.Message + "; this instance plays it now.") : ActionResult.Refused(r.Message + ", but it could not be loaded here: " + lr.Message);
        }
        return ActionResult.Done(r.Message + ". Open the Presets tab to play it with no ROM.");
    }

    private static string[] SplitTags(string tags) => (tags ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(t => t.Length > PresetFile.MaxTagLength ? t[..PresetFile.MaxTagLength] : t).Take(PresetFile.MaxTags).ToArray();

    // ---- section 4 (IPresetLibraryMore) ----

    public string TagsOf(string id)
    {
        if (id.StartsWith(ProjectPrefix, StringComparison.Ordinal)) return PresetHost.Current?.Preset is { } lp ? string.Join(", ", lp.Data.UserTags) : "";
        var (st, rid) = At(id);
        return st.Entries.FirstOrDefault(e => e.Id == rid) is { } e ? string.Join(", ", e.UserTags) : "";
    }

    public ActionResult SetTags(string id, string tags)
    {
        if (id.StartsWith(ProjectPrefix, StringComparison.Ordinal)) return ActionResult.Refused("This copy lives in the FL project only. Export it, import the file, and tag that one.");
        var (st, rid) = At(id);
        var r = st.SetUserTags(rid, SplitTags(tags));
        return r.Ok ? ActionResult.Done(r.Message) : ActionResult.Refused(r.Message);
    }

    public ActionResult AuditionAt(string id, int key)
    {
        var host = PresetHost.Current;
        if (host == null) return ActionResult.Refused("No FL instance is attached to this window: there is nothing to play through.");
        PresetData? data;
        if (id.StartsWith(ProjectPrefix, StringComparison.Ordinal)) data = host.Preset?.Data;
        else { var (st, rid) = At(id); data = st.Load(rid, out _).Data; }
        if (data == null) return ActionResult.Refused("Cannot play: the preset cannot be read.");
        var play = PresetPlayable.Build(data, out string? why);
        return play == null ? ActionResult.Refused("Cannot play: " + why) : host.StartAuditionAt(play, Math.Clamp(key, 0, 127));
    }

    public IReadOnlyList<PresetSummary> Duplicates(string text, string? console)
    {
        var rows = new List<PresetSummary>();
        var stores = new List<(PresetStore St, string Prefix)> { (Store, "") };
        for (int n = 0; n < Extras.Count; n++) stores.Add((Extras[n], $"@{n}/"));
        // groups across every root: by the samples' fingerprints
        var all = stores.SelectMany(x => x.St.Entries.Where(e => e.Problem == null && e.SampleKey.Length > 0).Select(e => (E: e, Id: x.Prefix + e.Id))).ToList();
        var words = (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var g in all.GroupBy(x => PresetMutants.On(PresetMutants.DedupByteIdentity) ? x.E.Crc.ToString("X8") : x.E.SampleKey))
        {
            var list = g.OrderBy(x => x.E.Name.Length).ThenBy(x => x.E.Name, StringComparer.OrdinalIgnoreCase).ToList();
            if (list.Count < 2) continue;
            if (console != null && list[0].E.ConsoleName != console) continue;
            if (!words.All(w => list.Any(x => x.E.Name.Contains(w, StringComparison.OrdinalIgnoreCase) || x.E.Game.Contains(w, StringComparison.OrdinalIgnoreCase)))) continue;
            var keep = list[0].E;
            rows.Add(new PresetSummary(list[0].Id, keep.Name, keep.ConsoleName, "keep", $"{list.Count - 1} more with the same sample"));
            foreach (var x in list.Skip(1)) rows.Add(new PresetSummary(x.Id, x.E.Name, x.E.ConsoleName, x.E.SoundKey == keep.SoundKey ? "same as above" : "variant", x.E.Category));
        }
        return rows;
    }

    public bool IsReadOnly(string id) => !id.StartsWith(ProjectPrefix, StringComparison.Ordinal) && At(id).St.ReadOnly;

    public ActionResult CopyIntoLibrary(string id)
    {
        var (st, rid) = At(id);
        if (!st.ReadOnly) return ActionResult.Refused("That preset is in your library already.");
        string? path = st.PathOf(rid);
        if (path == null) return ActionResult.Refused("That is not a preset of the library.");
        var r = Store.Import(path);
        Store.Refresh(force: true);
        return r.Ok ? ActionResult.Done(r.Message) : ActionResult.Refused(r.Message);
    }

    private (PresetData? D, byte[]? File, string? Why) Read(string id)
    {
        if (id.StartsWith(ProjectPrefix, StringComparison.Ordinal))
        {
            var lp = PresetHost.Current?.Preset;
            return lp == null || ProjectId(lp) != id ? (null, null, "That preset is not in this project any more.") : (lp.Data, lp.File, null);
        }
        var (st, rid) = At(id);
        var r = st.Load(rid, out var bytes);
        return (r.Data, bytes, r.Problem);
    }

    public ActionResult ExportAll(string id, string pathOfPreset)
    {
        if (string.IsNullOrWhiteSpace(pathOfPreset)) return ActionResult.Refused("No file was chosen.");
        var (d, file, why) = Read(id);
        if (d == null || file == null) return ActionResult.Refused("Cannot export: " + why);
        string folder = Path.GetDirectoryName(Path.GetFullPath(pathOfPreset)) ?? ".";
        string stem = Path.GetFileName(pathOfPreset);
        if (stem.EndsWith(PresetFile.Extension, StringComparison.OrdinalIgnoreCase)) stem = stem[..^PresetFile.Extension.Length];
        var (files, problem) = PresetExport.WriteAll(d, file, folder, stem);
        if (problem != null) return ActionResult.Refused("Could not export: " + problem);
        return ActionResult.Done($"Exported {string.Join(", ", files.Select(Path.GetFileName))} to {folder}" + (files.Count == 1 ? " (a .wav and .brr only for SNES samples)" : ""));
    }

    public string[]? FilesForDrag(string id, out string? why)
    {
        var (d, file, w) = Read(id);
        why = w;
        if (d == null || file == null) return null;
        string dir = Path.Combine(Path.GetTempPath(), "BrokenNes2 drag", Guid.NewGuid().ToString("N")[..8]);
        var (files, problem) = PresetExport.WriteAll(d, file, dir, d.Name);
        why = problem;
        return problem == null ? files.ToArray() : null;
    }

    public ActionResult Dropped(string path)
    {
        var host = PresetHost.Current;
        if (host == null) return ActionResult.Refused("No FL instance is attached to this window.");
        if (PresetMutants.On(PresetMutants.DropIgnored)) return ActionResult.Done("");
        if (!path.EndsWith(PresetFile.Extension, StringComparison.OrdinalIgnoreCase)) return ActionResult.Refused($"{Path.GetFileName(path)} is not a BrokenNes2 preset (.bn2preset).");
        byte[] bytes;
        try { var fi = new FileInfo(path); if (!fi.Exists || fi.Length > PresetFile.MaxFileBytes) return ActionResult.Refused("That file cannot be a preset."); bytes = File.ReadAllBytes(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ActionResult.Refused("Cannot read that file: " + e.Message); }
        var rd = PresetFile.Read(bytes);
        if (rd.Data == null) return ActionResult.Refused($"{Path.GetFileName(path)} is not a usable preset: {rd.Problem}");
        var imp = Store.Import(path);                                   // (refuses the same preset twice: then the library has it already)
        Store.Refresh(force: true);
        string? id = imp.Id;
        var lr = host.LoadPresetFile(bytes, id);
        if (!lr.Ok) return lr;
        return ActionResult.Done($"Loaded \"{rd.Data.Name}\" into this instance; " + (imp.Ok ? "added to your library." : imp.Id != null ? "your library has it already." : "not added to the library: " + imp.Message));
    }

    public IReadOnlyList<string> ExtraRoots => ExtraRootPaths();

    public ActionResult ToggleExtraRoot(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return ActionResult.Refused("That folder does not exist.");
        var list = (Prefs.Get("PresetRoots") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        string full = Path.GetFullPath(folder);
        if (string.Equals(full.TrimEnd('\\'), Path.GetFullPath(FolderPath()).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return ActionResult.Refused("That is your library's own folder.");
        bool had = list.RemoveAll(x => string.Equals(Path.GetFullPath(x), full, StringComparison.OrdinalIgnoreCase)) > 0;
        if (!had) list.Add(full);
        Prefs.Set("PresetRoots", string.Join(";", list));
        return ActionResult.Done(had ? $"{full} is no longer shown." : $"{full} is shown as a read-only folder of the library in every project.");
    }
}
