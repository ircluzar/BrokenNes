// SNES instrument management (2026-12-03, docs/projects/snes-instrument-management.md), through a plugin DLL:
//   instr-compat  test 5: presets written in the NEW format (root, rip details, the user's tags, the XMD1 mirror, a one-zone software-GAIN envelope; plus real rips from a scratch folder named
//                 by BROKENNES_INSTR_RIPS, never from the repository) load into the DLL under test, play, and survive a project save -> load -> save byte for byte. Run it against an OLDER
//                 DLL (the 11-30 build the user has installed) to prove the format is backward compatible. Deliberate bug: the host writes the files with the format number bumped
//                 (a breaking change): the older reader must refuse them, and the check must notice.
//   instr         instr-compat, then test 7 and the Presets tab's second row on THIS build: an extra read-only folder (BROKENNES_PRESETS_EXTRA) is listed and cannot be renamed or deleted,
//                 a .bn2preset dropped on the instance (hook 360, the call WM_DROPFILES makes) loads and lands in the library once, the duplicates filter groups the copy with its original,
//                 Tags... writes the user's tags into the file, Export all... writes .bn2preset + .wav + .brr + .brr.json, Drag out carries all four. Deliberate bugs in the DLL (hook 350):
//                 DropIgnored and ExtraRootWritable. Scratch folders only: the user's %APPDATA% library is never touched.
using BrokenNes.Fruity;
using BrokenNes.SynthHost;
using BrokenNes2;
using BrokenNes2.Instruments;
using BrokenNes2.Presets;

namespace BrokenNes.FruityHost;

public sealed unsafe partial class SelfTest
{
    private const int HkIDrop = 360, HkIText = 361, HkIRows = 362, HkIReadOnlyId = 363, HkIProtect = 364;
    private const int UiTagsEdit = 1700, UiExportAll = 1703, UiDragFiles = 1704, UiDupFilter = 1709;

    /// <summary>The new-format presets of test 5: (what, file bytes).</summary>
    private static List<(string What, byte[] File)> NewFormatPresets()
    {
        var list = new List<(string, byte[])>();
        var snes = PresetFixtures.Synthetic().First(s => s.Name == "snes-samples");
        var d = PresetFixtures.Make(snes, PresetFixtures.Instruments(snes)[1], 0, 5, "Root and tags");
        d.Root = new PresetRoot(64.37, 440 * Math.Pow(2, (64.37 - 69) / 12), "yin", 0.93);
        d.Rip = new PresetRipInfo { Game = snes.Game, RomSha1 = snes.Sha1, Frame = 1234, Srcn = [d.Index], Aram = [0x4000], BrrSha1 = [new string('a', 40)], ListenSeconds = 30, Notes = 12, Envelope = "the game's own", PlayedLo = 60.5, PlayedHi = 72 };
        d.UserTags = ["brass", "warm"];
        d.Favourite = true; d.Rating = 4;
        list.Add(("root, rip, tags, library + XMD1", PresetFile.TryWrite(d, out string? why) ?? throw new InvalidOperationException(why)));
        var ramp = RipChecks.RampRip();
        if (ramp.D != null)
        {
            ramp.D.UserTags = ["ramp"];
            list.Add(("a rip with a one-zone software-GAIN envelope (NOTE v6) + GRC1", PresetFile.TryWrite(ramp.D, out why) ?? throw new InvalidOperationException(why)));
        }
        // 2026-12-05: a zoned rip (the key-zone suggester's two samples, NOTE v6 with a companion sample's bytes): an older DLL must still load and play it
        if (LibChecks.ZonedRip(out _, out why) is { } zd) { zd.UserTags = ["zones"]; list.Add(("a zoned rip (two samples, NOTE v6 + the second sample's bytes)", PresetFile.TryWrite(zd, out why) ?? throw new InvalidOperationException(why))); }
        string? dir = Environment.GetEnvironmentVariable("BROKENNES_INSTR_RIPS");
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            foreach (var f in Directory.EnumerateFiles(dir, "*.bn2preset").Order().Take(12)) list.Add(("real rip " + Path.GetFileName(f), File.ReadAllBytes(f)));
        return list;
    }

    /// <summary>BROKENNES_INSTR_LIBS: folders (';') of COPIES of real libraries (the user's, the album's), every preset in them, for "an older DLL and this one hold and play them the same".</summary>
    private static List<(string What, byte[] File)> LibraryCopies()
    {
        var list = new List<(string, byte[])>();
        foreach (var dir in (Environment.GetEnvironmentVariable("BROKENNES_INSTR_LIBS") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (Directory.Exists(dir))
                foreach (var f in Directory.EnumerateFiles(dir, "*.bn2preset", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                    list.Add(("library " + Path.GetFileName(dir.TrimEnd('/', '\\')) + "/" + Path.GetRelativePath(dir, f).Replace('\\', '/'), File.ReadAllBytes(f)));
        return list;
    }

    private void InstrCompat(T t)
    {
        var files = NewFormatPresets();
        int real = files.Count(f => f.What.StartsWith("real rip"));
        t.Note($"{files.Count} new-format presets ({real} real rips{(real == 0 ? ": set BROKENNES_INSTR_RIPS to a scratch folder of rips to include some" : "")}) on {Path.GetFileName(dllPath)}");
        InstrCompatOn(t, files);
        var libs = LibraryCopies();
        if (libs.Count > 0)
        {
            // the real libraries: what the DLL holds (checksum) and plays (a hash of the samples) per file, written to BROKENNES_INSTR_REPORT so two DLLs' runs can be compared line for line
            var tl = new T();
            var report = new List<string>();
            InstrCompatOn(tl, libs, report);
            t.Failures.AddRange(tl.Failures);
            t.Note($"{libs.Count} presets from the library copies: {libs.Count - tl.Failures.Count} without a problem");
            if (Environment.GetEnvironmentVariable("BROKENNES_INSTR_REPORT") is { Length: > 0 } rp) File.WriteAllLines(rp, report);
        }

        // the deliberate bug: the same presets written with the format number bumped (a change an older plugin cannot read) must not pass
        var tt = new T();
        PresetMutants.Active = PresetMutants.FormatBumped;
        List<(string, byte[])> bumped;
        try { bumped = NewFormatPresets(); }
        finally { PresetMutants.Active = 0; }
        try { InstrCompatOn(tt, bumped); } catch (Exception e) { tt.Failures.Add("exception " + e.Message); }
        t.Expect(tt.Failures.Count > 0, "the compatibility check did not notice presets with a bumped format number: it cannot fail on a breaking change");
        if (tt.Failures.Count > 0) t.Note($"deliberate bug 'format number bumped' caught: {Trim(tt.Failures[0])}");
    }

    private void InstrCompatOn(T t, List<(string What, byte[] File)> files, List<string>? report = null)
    {
        foreach (var (what, file) in files)
        {
            var rd = PresetFile.Read(file);
            string name = rd.Data?.Name ?? "?";
            byte[] saved; long crc; float[] played;
            using (var p = NewOn(2, 0))
            {
                int r = PLoad(p, file, out string text);
                t.Expect(r == 0 && p.Test(HkPState) == 1, $"{what}: the DLL refused it ({r}, state {p.Test(HkPState)}): {text}");
                if (r != 0) continue;
                crc = p.Test(HkPCrc);
                t.Expect(crc == (nint)PresetFile.Checksum(file), $"{what}: the DLL holds other bytes than the file (checksum {crc:X} vs {PresetFile.Checksum(file):X})");
                string held = p.Test(HkPName) < 0 ? "" : DllText(p, HkPName);
                t.Expect(held == name, $"{what}: the DLL reads the name as '{held}', the file says '{name}'");
                played = PlayScript(p);
                t.Expect(ImodelData.Rms(played) > 1e-4, $"{what}: silent on the DLL (rms {ImodelData.Rms(played):0.000000})");
                saved = p.SaveState();
                if (report != null)
                {
                    var pcm = new byte[played.Length * 4];
                    Buffer.BlockCopy(played, 0, pcm, 0, pcm.Length);
                    report.Add($"{what}	{crc:X8}	{Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(pcm))[..16]}");
                }
            }
            using (var q = lib.Create())
            {
                q.Dispatcher(Fpd.SetSampleRate, 0, 44100);
                q.LoadState(saved);
                t.Expect(q.Test(HkPState) == 1 && q.Test(HkPCrc) == crc, $"{what}: the reopened project holds preset {q.Test(HkPState)}, checksum {q.Test(HkPCrc):X} (expected {crc:X})");
                t.Expect(SamePcm(PlayScript(q), played), $"{what}: the reopened project sounds different");
                var again = q.SaveState();
                t.Expect(again.AsSpan().SequenceEqual(saved), $"{what}: save -> load -> save is not byte-stable ({saved.Length} and {again.Length} bytes)");
            }
        }
    }

    private void Instr(T t)
    {
        InstrCompat(t);
        string? oldDir = Environment.GetEnvironmentVariable("BROKENNES_PRESETS_DIR"), oldExtra = Environment.GetEnvironmentVariable("BROKENNES_PRESETS_EXTRA");
        string scratch = Path.Combine(Path.GetTempPath(), "bn2_instr_" + Guid.NewGuid().ToString("N"));
        string libDir = Path.Combine(scratch, "lib"), extraDir = Path.Combine(scratch, "shared"), outDir = Path.Combine(scratch, "export");
        Directory.CreateDirectory(libDir); Directory.CreateDirectory(extraDir); Directory.CreateDirectory(outDir);
        Environment.SetEnvironmentVariable("BROKENNES_PRESETS_DIR", libDir);
        Environment.SetEnvironmentVariable("BROKENNES_PRESETS_EXTRA", extraDir);
        try
        {
            var presets = NewFormatPresets().Where(f => !f.What.StartsWith("real rip")).ToList();
            for (int i = 0; i < presets.Count; i++) File.WriteAllBytes(Path.Combine(extraDir, $"shared {i}.bn2preset"), presets[i].File);
            InstrOnSta(t, tt => InstrLibrary(tt, libDir, extraDir, outDir, presets.Count));
            foreach (var f in Directory.EnumerateFiles(libDir, "*", SearchOption.AllDirectories)) File.Delete(f);
            InstrOnSta(t, tt => InstrRipUi(tt, libDir, mutate: false));
            // the deliberate bug: Send to Presets on a SNES sample opens the plain name field (UiMutate.RipDialogOff, editor hook 499)
            {
                foreach (var f in Directory.EnumerateFiles(libDir, "*", SearchOption.AllDirectories)) File.Delete(f);
                var tt = new T();
                InstrOnSta(tt, x => InstrRipUi(x, libDir, mutate: true));
                t.Expect(tt.Failures.Count > 0, "the rip dialog check did not notice the deliberate bug 'no rip dialog'");
                if (tt.Failures.Count > 0) t.Note($"deliberate bug 'no rip dialog' caught: {Trim(tt.Failures[0])}");
            }
            // the instrument library (2026-12-05): the key strip (suggested zones, a dragged split saved) and the duplicate question (Use existing / Save as new variant), with their deliberate bugs
            foreach (var f in Directory.EnumerateFiles(libDir, "*", SearchOption.AllDirectories)) File.Delete(f);
            foreach (var f in Directory.EnumerateFiles(extraDir, "*", SearchOption.AllDirectories)) File.Delete(f);      // (the shared folder holds a zoned rip of the same game: it would be the duplicate)
            InstrOnSta(t, tt => InstrZoneUi(tt, libDir));
            foreach (var (id, what) in new (int, string)[] { (PresetMutants.ZonesNotSuggested, "the dialog suggests one zone"), (PresetMutants.ZoneEditsDropped, "a dragged split is not saved"), (PresetMutants.DupNotAsked, "a duplicate is saved without asking") })
            {
                foreach (var f in Directory.EnumerateFiles(libDir, "*", SearchOption.AllDirectories)) File.Delete(f);
                var tt = new T();
                using (var probe = lib.Create()) probe.Test(HkPMutant, 0, id);
                try { InstrOnSta(tt, x => InstrZoneUi(x, libDir)); }
                finally { using var probe = lib.Create(); probe.Test(HkPMutant, 0, 0); }
                t.Expect(tt.Failures.Count > 0, $"the key strip / duplicate check did not notice the deliberate bug '{what}'");
                if (tt.Failures.Count > 0) t.Note($"deliberate bug '{what}' caught: {Trim(tt.Failures[0])}");
            }
            foreach (var (id, what) in new (int, string)[] { (PresetMutants.DropIgnored, "a dropped preset is ignored"), (PresetMutants.ExtraRootWritable, "a read-only folder can be renamed in and deleted from") })
            {
                foreach (var f in Directory.EnumerateFiles(libDir, "*", SearchOption.AllDirectories)) File.Delete(f);
                foreach (var f in Directory.EnumerateFiles(outDir)) File.Delete(f);
                for (int i = 0; i < presets.Count; i++) File.WriteAllBytes(Path.Combine(extraDir, $"shared {i}.bn2preset"), presets[i].File);
                var tt = new T();
                using (var probe = lib.Create()) probe.Test(HkPMutant, 0, id);
                try { InstrOnSta(tt, x => InstrLibrary(x, libDir, extraDir, outDir, presets.Count)); }
                finally { using var probe = lib.Create(); probe.Test(HkPMutant, 0, 0); }
                t.Expect(tt.Failures.Count > 0, $"the library check did not notice the deliberate bug '{what}'");
                if (tt.Failures.Count > 0) t.Note($"deliberate bug '{what}' caught: {Trim(tt.Failures[0])}");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("BROKENNES_PRESETS_DIR", oldDir);
            Environment.SetEnvironmentVariable("BROKENNES_PRESETS_EXTRA", oldExtra);
            try { Directory.Delete(scratch, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private const int UiMutRipDialogOff = 1 << 28, UiTreeSaveAs = 1800, UiRipOctUp = 1504, UiRipSave = 1506, UiRipVariantId = 1590;

    /// <summary>The Runaway tree's "Save as preset" and the rip dialog with real clicks: a SNES game frozen with its made-up sound memory, a sample row picked in the Game view's tree,
    /// Save as preset opens the Instruments view with the rip dialog (title, root, envelope), + oct moves the root, Save writes a preset whose rip details and root are filled.</summary>
    private void InstrRipUi(T t, string libDir, bool mutate)
    {
        string sfc = Path.Combine(Path.GetTempPath(), $"bn2_{Guid.NewGuid():N}.sfc");
        File.WriteAllBytes(sfc, MakeSnesRom());
        try
        {
            using var a = OpenModelTab(2, sfc, "");
            var pa = a.P;
            UiFreeze(a);
            InstallSnes(pa, ImodelData.SnesWithSamples());
            if (mutate) pa.Test(499, 0, UiMutRipDialogOff);
            UiTabTo(t, a, UiTab0, "Game");
            Win32Host.Pump(100);
            int items = (int)pa.Test(895, 4);
            bool opened = false;
            string tried = "";
            for (int it = 0; it < items && !opened; it++)
            {
                if (pa.Test(400) != 0) { UiTabTo(t, a, UiTab0, "Game"); Win32Host.Pump(60); }
                long row = pa.Test(898, it);
                if (row < 0) continue;
                UiClick(t, a, LyTreeRow + (int)row, $"tree item {it}");
                Win32Host.Pump(30);
                var r = UiRect(a, UiTreeSaveAs);
                if (r == null) { t.Expect(false, "the tree has no Save as preset button for a SNES game"); return; }
                UiClick(t, a, UiTreeSaveAs, "Save as preset");
                Win32Host.Pump(150);
                opened = pa.Test(400) == 1 && pa.Test(420, 12) == 1;
                tried += $" item {it}: view {pa.Test(400)}, asking {pa.Test(420, 12)}, '{UiText(pa, 3)}';";
            }
            t.Expect(opened, $"Save as preset on the tree's rows never opened the Instruments view with a name being asked for ({items} items:{tried})");
            if (!opened) return;
            string rip = UiText(pa, 20);
            t.Expect(pa.Test(420, 13) == 1 && rip.StartsWith("Rip of sample"), $"the rip dialog is not shown (ripping {pa.Test(420, 13)}, '{rip}')");
            if (pa.Test(420, 13) != 1) return;
            // 2026-12-03: every rip is centred; the dialog says so with the game's balance for information
            string bal = rip.Split('|').ElementAtOrDefault(4) ?? "";
            t.Expect(bal.StartsWith("centred (game: ", StringComparison.Ordinal), $"the rip dialog's balance reads '{bal}', expected \"centred (game: L/R)\"");
            Win32Host.Text(a.Hwnd, "Tree rip");                 // (the name field has the keyboard, its text selected)
            string before = rip.Split('|')[1];
            UiClick(t, a, UiRipOctUp, "+ oct");
            Win32Host.Pump(30);
            string after = UiText(pa, 20).Split('|').ElementAtOrDefault(1) ?? "";
            t.Expect(after != before || before.Contains("drum"), $"+ oct left the root as it was: '{before}' -> '{after}'");
            UiClick(t, a, UiRipSave, "Save");
            Win32Host.Pump(50);
            // (2026-12-05: the read-only folder holds a rip of the same sample: the dialog asks; this check keeps the new one)
            if (UiText(pa, 22).Length > 0 && UiRect(a, UiRipVariantId) != null) { UiClick(t, a, UiRipVariantId, "Save as new variant"); Win32Host.Pump(50); }
            var files = Directory.EnumerateFiles(libDir, "*.bn2preset", SearchOption.AllDirectories).ToList();
            var d = files.Count == 1 ? PresetFile.Read(File.ReadAllBytes(files[0])).Data : null;
            t.Expect(d != null && d.Name == "Tree rip" && d.Rip != null && Path.GetFileName(sfc).StartsWith(d.Rip.Game) && d.Rip.Game.Length > 0 && d.Root != null && d.Tags.Contains("rip") && pa.Test(420, 13) == 0,
                $"Save: {files.Count} files, name '{d?.Name}', rip '{d?.Rip?.Game}', root {d?.Root?.Midi:0.0} ({d?.Root?.How}), tags [{string.Join(", ", d?.Tags ?? [])}], dialog {pa.Test(420, 13)}: '{UiText(pa, 3)}'");
            var di = d == null ? null : BrokenNes2.Instruments.InstrumentCodec.Unpack(d.Instrument, out _);
            t.Expect(di != null && di.Get("vol.l") == di.Get("vol.r") && di.Get("vol.l") >= 0 && d!.Rip?.GameVol.Length == 2, $"Save: the rip is not centred (balance {di?.Get("vol.l")}/{di?.Get("vol.r")}, game [{string.Join(", ", d?.Rip?.GameVol ?? [])}])");
        }
        finally
        {
            try { File.Delete(sfc); } catch (IOException) { }
        }
    }

    private const int UiRipCancel = 1508, UiRipUseExisting = 1509, UiRipSplit = 1510, UiRipZone = 1550, UiRipVariant = 1590, HkListen = 313;

    /// <summary>Opens the rip dialog (the tree's Save as preset) on a sample of the made-up zones game (LibChecks.Game: voice 0 plays samples 1 and 2 as one instrument), cancelling the dialog on other samples.</summary>
    private bool OpenZoneRip(T t, UiCtx a, out string title)
    {
        var pa = a.P;
        title = "";
        UiTabTo(t, a, UiTab0, "Game");
        Win32Host.Pump(100);
        int items = (int)pa.Test(895, 4);
        for (int it = 0; it < items; it++)
        {
            if (pa.Test(400) != 0) { UiTabTo(t, a, UiTab0, "Game"); Win32Host.Pump(60); }
            long row = pa.Test(898, it);
            if (row < 0) continue;
            UiClick(t, a, LyTreeRow + (int)row, $"tree item {it}");
            Win32Host.Pump(30);
            if (UiRect(a, UiTreeSaveAs) == null) continue;
            UiClick(t, a, UiTreeSaveAs, "Save as preset");
            Win32Host.Pump(150);
            if (pa.Test(400) != 1 || pa.Test(420, 13) != 1) continue;
            title = UiText(pa, 20).Split('|')[0];
            if (title.StartsWith("Rip of sample 1 ") || title.StartsWith("Rip of sample 2 ")) return true;
            UiClick(t, a, UiRipCancel, "Cancel");
            Win32Host.Pump(30);
        }
        return false;
    }

    /// <summary>The key strip and the duplicate question with real clicks and a real drag: the suggestion shows samples 1 and 2; the split dragged to key 60 is what Save writes (a zoned preset, NOTE v6);
    /// the same rip again asks, "Use existing" writes nothing, "Save as new variant" writes a second file tagged variant.</summary>
    private void InstrZoneUi(T t, string libDir)
    {
        string sfc = Path.Combine(Path.GetTempPath(), $"bn2_{Guid.NewGuid():N}.sfc");
        File.WriteAllBytes(sfc, MakeSnesRom());
        try
        {
            using var a = OpenModelTab(2, sfc, "");
            var pa = a.P;
            UiFreeze(a);
            InstallSnes(pa, ImodelData.SnesWithSamples());
            LibChecks.Game(out var notes);
            var ints = notes.SelectMany(n => new[] { n.Voice, (int)n.Start, (int)n.End, n.Recipe.Srcn, n.Recipe.Pitch, n.Recipe.Adsr1, n.Recipe.Adsr2, n.Recipe.Gain }).ToArray();
            fixed (int* ip = ints) t.Expect(pa.Test(HkListen, ints.Length, (nint)ip) == 0, "the made-up listening window was not taken");
            List<string> Files() => Directory.EnumerateFiles(libDir, "*.bn2preset", SearchOption.AllDirectories).ToList();

            // 1. the suggestion, a dragged split, Save
            if (!OpenZoneRip(t, a, out string title)) { t.Expect(false, "the rip dialog never opened on sample 1 or 2 of the made-up zones game"); return; }
            string zones = UiText(pa, 21);
            t.Note($"{title}: key strip '{zones}'");
            t.Expect(zones.Contains("#1 ") && zones.Contains("#2 ") && zones.Count(ch => ch == '|') == 1, $"the key strip shows '{zones}', expected samples 1 and 2 (the game played them as one instrument)");
            var z0 = UiRect(a, UiRipZone); var z1 = UiRect(a, UiRipZone + 1); var sp = UiRect(a, UiRipSplit);
            if (z0 == null || z1 == null || sp == null) { t.Expect(false, "the key strip has no zones or split handle on screen"); return; }
            int sx = z0.Value.X, sw = z1.Value.X + z1.Value.W - sx;
            int tx = sx + (int)Math.Round(61 * sw / 128.0), ty = sp.Value.Y + sp.Value.H / 2;
            Win32Host.Drag(a.Hwnd, sp.Value.X + sp.Value.W / 2, ty, tx, ty);
            Win32Host.Pump(30);
            string moved = UiText(pa, 21);
            t.Expect(moved.Contains(" 0-60 |") && moved.Contains("| #") && moved.EndsWith(" 61-127"), $"dragging the split to key 60 shows '{moved}'");
            UiClick(t, a, UiRipSave, "Save");
            Win32Host.Pump(50);
            var files = Files();
            var d = files.Count == 1 ? PresetFile.Read(File.ReadAllBytes(files[0])).Data : null;
            var zs = d == null ? null : PresetNote.ZonesOf(d);
            t.Expect(zs != null && zs.Zones.Length == 2 && zs.Zones[0].KeyHi == 60 && zs.Zones[1].KeyLo == 61 && pa.Test(420, 13) == 0,
                $"Save: {files.Count} files, zones [{(zs == null ? "none" : string.Join(" | ", zs.Zones.Select(z => $"#{z.Srcn} {z.KeyLo}-{z.KeyHi}")))}], dialog {pa.Test(420, 13)}: '{UiText(pa, 3)}'");

            // 2. the same rip again (the split moved the same way): the question, then Use existing writes nothing
            if (!OpenZoneRip(t, a, out _)) { t.Expect(false, "the rip dialog did not open a second time"); return; }
            sp = UiRect(a, UiRipSplit);
            if (sp != null) Win32Host.Drag(a.Hwnd, sp.Value.X + sp.Value.W / 2, ty, tx, ty);
            Win32Host.Pump(30);
            UiClick(t, a, UiRipSave, "Save (again)");
            Win32Host.Pump(50);
            string ask = UiText(pa, 22);
            t.Expect(ask.Contains("Already in the library") && UiRect(a, UiRipUseExisting) != null && UiRect(a, UiRipVariant) != null && Files().Count == 1,
                $"Save of the same rip: question '{ask}', Use existing {(UiRect(a, UiRipUseExisting) != null ? "shown" : "missing")}, {Files().Count} files");
            if (UiRect(a, UiRipUseExisting) != null)
            {
                UiClick(t, a, UiRipUseExisting, "Use existing");
                Win32Host.Pump(50);
                t.Expect(Files().Count == 1 && pa.Test(420, 13) == 0, $"Use existing: {Files().Count} files, dialog {pa.Test(420, 13)}: '{UiText(pa, 3)}'");
            }

            // 3. once more: Save as new variant writes a second file, tagged variant
            if (!OpenZoneRip(t, a, out _)) { t.Expect(false, "the rip dialog did not open a third time"); return; }
            sp = UiRect(a, UiRipSplit);
            if (sp != null) Win32Host.Drag(a.Hwnd, sp.Value.X + sp.Value.W / 2, ty, tx, ty);
            Win32Host.Pump(30);
            UiClick(t, a, UiRipSave, "Save (third)");
            Win32Host.Pump(50);
            if (UiRect(a, UiRipVariant) == null) { t.Expect(false, $"the third Save did not ask ('{UiText(pa, 22)}', {Files().Count} files)"); return; }
            UiClick(t, a, UiRipVariant, "Save as new variant");
            Win32Host.Pump(50);
            files = Files();
            var tagged = files.Select(f => PresetFile.Read(File.ReadAllBytes(f)).Data).Count(x => x != null && x.UserTags.Contains("variant"));
            t.Expect(files.Count == 2 && tagged == 1 && pa.Test(420, 13) == 0, $"Save as new variant: {files.Count} files, {tagged} tagged variant, dialog {pa.Test(420, 13)}: '{UiText(pa, 3)}'");
        }
        finally
        {
            try { File.Delete(sfc); } catch (IOException) { }
        }
    }

    /// <summary>The library checks on a single-threaded apartment thread, as FL's UI thread is (the drag out needs OLE; on the multithreaded main thread the plugin refuses it, rightly).</summary>
    private static void InstrOnSta(T t, Action<T> body)
    {
        var th = new Thread(() => { try { body(t); } catch (Exception e) { t.Failures.Add($"exception {e.GetType().Name}: {e.Message} @ {e.StackTrace?.Split((char)10).FirstOrDefault()?.Trim()}"); } }) { Name = "instr (STA, like FL's UI thread)" };
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
        th.Join();
    }

    private static string HookText(PluginInstance p, int hook)
    {
        var c = new char[600];
        fixed (char* cp = c) { long n = p.Test(hook, c.Length, (nint)cp); return n < 0 ? "" : new string(c, 0, (int)Math.Min(n, c.Length)); }
    }

    private void InstrLibrary(T t, string libDir, string extraDir, string outDir, int shared)
    {
        var before = Directory.EnumerateFiles(extraDir).ToDictionary(f => f, File.ReadAllBytes);
        using (var p = NewOn(2, 0))
        {
            // the read-only folder is listed beside the (empty) library, and refuses a rename and a delete
            t.Expect(p.Test(HkIRows, 0) == shared && p.Test(HkIRows, 1) == shared, $"rows: {p.Test(HkIRows, 0)} in all, {p.Test(HkIRows, 1)} read-only (expected {shared} and {shared})");
            long prot = p.Test(HkIProtect);
            t.Expect(prot == 1, $"rename + delete in the read-only folder: {(prot == 1 ? "refused" : prot == 0 ? "went through" : "no read-only row")}: {HookText(p, HkIText)}");
            t.Expect(before.All(kv => File.Exists(kv.Key) && File.ReadAllBytes(kv.Key).AsSpan().SequenceEqual(kv.Value)) && Directory.EnumerateFiles(extraDir).Count() == before.Count, "the read-only folder's files changed");

            // a dropped preset: loaded here, copied into the library once
            string first = before.Keys.Order().First();
            long r;
            fixed (char* s = first) r = p.Test(HkIDrop, 0, (nint)s);
            t.Expect(r == 0 && p.Test(HkPState) == 1 && p.Test(HkPCrc) == (nint)PresetFile.Checksum(before[first]), $"the drop: {r}, preset {p.Test(HkPState)}: {HookText(p, HkIText)}");
            t.Expect(PresetFiles(libDir) == 1, $"after the drop the library holds {PresetFiles(libDir)} files (expected 1)");
            fixed (char* s = first) r = p.Test(HkIDrop, 0, (nint)s);
            t.Expect(r == 0 && PresetFiles(libDir) == 1 && HookText(p, HkIText).Contains("already"), $"the second drop of the same file: {r}, {PresetFiles(libDir)} files, '{HookText(p, HkIText)}'");
            string junk = Path.Combine(outDir, "not a preset.txt");
            File.WriteAllText(junk, "hello");
            fixed (char* s = junk) r = p.Test(HkIDrop, 0, (nint)s);
            t.Expect(r == 1, $"a dropped text file was not refused: '{HookText(p, HkIText)}'");
            File.Delete(junk);
            // the copy and its original are the same instrument: the duplicates filter shows both
            t.Expect(p.Test(HkIRows, 2) >= 2, $"the duplicates filter shows {p.Test(HkIRows, 2)} rows after a copy of a read-only preset came into the library");
        }

        // the Presets tab's second row, with real mouse and key messages
        using var c = OpenPlainEditor(3, 0);
        var pe = c.P;
        UiTabTo(t, c, UiTab2, "Presets");
        Win32Host.Pump(100);
        int all = (int)pe.Test(421, 0);
        UiClick(t, c, UiDupFilter, "Dups");
        Win32Host.Pump(30);
        int dups = (int)pe.Test(421, 0);
        t.Expect(all == shared + 1 && dups >= 2 && dups < all + 1, $"the tab lists {all} presets ({shared + 1} expected), {dups} with Dups on");
        UiClick(t, c, UiDupFilter, "Dups off");
        Win32Host.Pump(30);
        // the library's own row (ids of the read-only folders start with '@')
        int row = -1;
        for (int i = 0; i < Math.Min(all, 10); i++)
        {
            UiClick(t, c, UiPresetList + i, $"row {i}");
            Win32Host.Pump(20);
            if (!UiText(pe, 7).StartsWith('@')) { row = i; break; }
        }
        t.Expect(row >= 0, "no row of the library's own in the tab");
        if (row < 0) return;
        UiClick(t, c, UiTagsEdit, "Tags...");
        Win32Host.Pump(20);
        Win32Host.Key(c.Hwnd, 0x23);                       // End: after the tags it shows
        Win32Host.Text(c.Hwnd, ", bright");
        Win32Host.Char(c.Hwnd, '\r');
        Win32Host.Pump(30);
        var libFile = Directory.EnumerateFiles(libDir, "*.bn2preset", SearchOption.AllDirectories).FirstOrDefault();
        var tagged = libFile == null ? null : PresetFile.Read(File.ReadAllBytes(libFile)).Data;
        t.Expect(tagged != null && tagged.UserTags.Contains("bright") && tagged.UserTags.Contains("brass"), $"Tags... then ', bright' and Enter: the file's tags are [{string.Join(", ", tagged?.UserTags ?? [])}]: '{UiText(pe, 5)}'");

        // Export all...: the preset, the .wav, the .brr and its sidecar, under the name picked
        string target = Path.Combine(outDir, "my export.bn2preset");
        fixed (char* s = target) pe.Test(414, 0, (nint)s);
        UiClick(t, c, UiExportAll, "Export all...");
        Win32Host.Pump(30);
        var made = Directory.EnumerateFiles(outDir).Select(Path.GetFileName).Order().ToList();
        t.Expect(made.Contains("my export.bn2preset") && made.Contains("my export.wav") && made.Contains("my export.brr") && made.Contains("my export.brr.json"), $"Export all wrote [{string.Join(", ", made)}]: '{UiText(pe, 5)}'");
        if (File.Exists(Path.Combine(outDir, "my export.wav")))
        {
            var wav = File.ReadAllBytes(Path.Combine(outDir, "my export.wav"));
            t.Expect(RipChecks.IndexOf(wav, "smpl") > 0 && RipChecks.IndexOf(wav, "data") > 0, "the exported .wav has no smpl chunk");
        }

        // Drag out: the drag data carries the four files (the modal loop is skipped: editor hook 672)
        pe.Test(EdRDragTest, 0, 1);
        try
        {
            UiClick(t, c, UiDragFiles, "Drag out");
            Win32Host.Pump(30);
            string carried = EdText(pe, EdRDrag, 1);
            var names = carried.Split('|', StringSplitOptions.RemoveEmptyEntries).Select(Path.GetExtension).ToList();
            t.Expect(names.Count == 4 && names.Contains(".bn2preset") && names.Contains(".wav") && names.Contains(".json") && names.Contains(".brr"), $"Drag out carried [{carried}]: '{UiText(pe, 5)}'");
        }
        finally { pe.Test(EdRDragTest, 0, 0); }
    }
}
