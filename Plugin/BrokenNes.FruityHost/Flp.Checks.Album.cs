// The SNES album's FL projects as the shared reader's test set (docs/projects/snes-instrument-management.md, phase F1): `FruityHost flp-test --only album-notes,album-fl2026,reader-automation`.
//   album-notes        the 22 FL 10 sources (SNES_Album_dev source\incmprhnsbl) and their BrokenNes2 projects (release\flp\<name>_bn2.flp, _B): the reader places what the album's own
//                      FL 10 path placed (tools/flp/flp2mid.py: its map.json per rack note counts and tempo map, its MIDI notes, CC 7 and pitch bend per MT-32 part); the last
//                      channel keeps its own plugin (not the mixer's Edison); the five FL 10 playlists the old item-size guess misread (stn, tmpl, sphr, hs, brk) are among them
//   album-fl2026       the user's FL 2026 save of drn (release\flp\drn_bn2.flp + backups drn_bn2.user_*.flp): FL 26, the notes of the FL 10 source note for note, the tempo map, the
//                      channel knobs as CC 7 / CC 10, a readable BrokenNes2 preset (PRS1) on every part that plays; the events the reader does not interpret are listed (notes)
//   reader-automation  a project written here (FL 26 layout): two tempo steps and a ramp, volume / pan / pitch clips, a layer, a 55-item FL 10 style playlist
// The album folder: BROKENNES_ALBUM, else SNES_Album_dev beside the repository, else the user's PROJECTS folder; NOT RUN when it is not there. Read only.
using System.Text;
using System.Text.Json;
using BrokenNes2.Music.Flp;
using Vrun.Audio;

namespace BrokenNes.FruityHost;

internal static class FlpAlbumChecks
{
    internal static string? AlbumDir()
    {
        foreach (var d in new[]
        {
            Environment.GetEnvironmentVariable("BROKENNES_ALBUM"),
            Path.Combine(Path.GetDirectoryName(MidiFixtures.RepoRoot()) ?? "", "SNES_Album_dev"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @"OneDrive\Documents\PROJECTS\SNES_Album_dev"),
        })
            if (!string.IsNullOrEmpty(d) && Directory.Exists(Path.Combine(d, @"source\incmprhnsbl\mid"))) return d;
        return null;
    }

    private static bool NoAlbum(ImodelReport r, out string dir)
    {
        dir = AlbumDir() ?? "";
        if (dir != "") return false;
        r.Warn("NOT RUN: no SNES_Album_dev (set BROKENNES_ALBUM)");
        return true;
    }

    private sealed record Track(string Name, string Source, JsonElement Map);

    private static List<Track> Tracks(string album)
    {
        var src = Path.Combine(album, @"source\incmprhnsbl");
        var o = new List<Track>();
        foreach (var f in Directory.GetFiles(src, "*.flp").OrderBy(x => x, StringComparer.Ordinal))
        {
            string name = Path.GetFileNameWithoutExtension(f); name = name[(name.IndexOf(". ", StringComparison.Ordinal) + 2)..];
            var mp = Path.Combine(src, "mid", name + ".map.json");
            if (File.Exists(mp)) o.Add(new Track(name, f, JsonDocument.Parse(File.ReadAllBytes(mp)).RootElement.Clone()));
        }
        return o;
    }

    private static string Key(FlpNote n) => $"{n.Start},{n.End},{n.Key},{n.Fine},{n.Velocity},{n.Pan},{n.Colour},{(n.Slide ? 1 : 0)},{n.Pattern}";
    private static int Vel(int v) => Math.Max(1, Math.Min(127, (int)Math.Round(v * 127 / 128.0, MidpointRounding.ToEven)));

    /// <summary>The album MIDI's notes, CC 7 and bends per MIDI channel (0-based), at the file's ticks.</summary>
    private static (Dictionary<int, List<(int S, int E, int K, int V)>> Notes, Dictionary<int, List<(int T, int V)>> Cc7, Dictionary<int, List<(int T, int V)>> Bend, int Tpq) ReadMid(string path)
    {
        var m = MidiFile.Parse(File.ReadAllBytes(path));
        var notes = new Dictionary<int, List<(int, int, int, int)>>(); var cc7 = new Dictionary<int, List<(int, int)>>(); var bend = new Dictionary<int, List<(int, int)>>();
        foreach (var tr in m.Tracks)
        {
            int t = 0; var open = new Dictionary<(int, int), List<(int, int)>>();
            foreach (var e in tr)
            {
                t += e.DeltaTime;
                if (e.Status == MidiFile.Meta || e.Status >= 0xF0) continue;
                int ch = e.Channel;
                if (e.Command == MidiFile.NoteOn && e.Data2 > 0) { if (!open.TryGetValue((ch, e.Data1), out var l)) open[(ch, e.Data1)] = l = new(); l.Add((t, e.Data2)); }
                else if (e.Command == MidiFile.NoteOff || (e.Command == MidiFile.NoteOn && e.Data2 == 0))
                {
                    if (open.TryGetValue((ch, e.Data1), out var l) && l.Count > 0)
                    {
                        var (s, v) = l[0]; l.RemoveAt(0);
                        if (!notes.TryGetValue(ch, out var nl)) notes[ch] = nl = new();
                        nl.Add((s, t, e.Data1, v));
                    }
                }
                else if (e.Command == MidiFile.ControlChange && e.Data1 == 7) { if (!cc7.TryGetValue(ch, out var l)) cc7[ch] = l = new(); l.Add((t, e.Data2)); }
                else if (e.Command == MidiFile.PitchBend) { if (!bend.TryGetValue(ch, out var l)) bend[ch] = l = new(); l.Add((t, (e.Data1 | e.Data2 << 7) - 8192)); }
            }
        }
        return (notes, cc7, bend, m.TicksPerQuarter);
    }

    private static List<(int T, int V)> Dedup(IEnumerable<(int T, int V)> l)
    {
        var o = new List<(int, int)>();
        foreach (var x in l) if (o.Count == 0 || o[^1].Item2 != x.V) o.Add(x);
        return o;
    }

    // ---- album-notes ----

    public static void Notes(ImodelReport r)
    {
        if (NoAlbum(r, out var album)) return;
        var tracks = Tracks(album);
        r.Expect(tracks.Count == 22, $"{tracks.Count} album tracks with a map.json (22 expected)");
        var rel = Path.Combine(album, @"release\flp");
        int files = 0, exact = 0;
        foreach (var t in tracks)
        {
            var src = FlpSong.Read(File.ReadAllBytes(t.Source));
            var byRack = src.Instruments.ToDictionary(i => i.Rack);
            // per rack counts (flp2mid counts each layer child's notes), the tempo map, the plugin of every MIDI Out channel (the last one was the mixer's Edison)
            var bad = new List<string>();
            foreach (var c in t.Map.GetProperty("channels").EnumerateArray())
            {
                int rack = c.GetProperty("rack").GetInt32(), want = c.GetProperty("notes").GetInt32();
                int got = byRack.TryGetValue(rack, out var ins) ? ins.Notes.Count : -1;
                if (got != want) bad.Add($"rack {rack} {got}/{want}");
                if (ins == null || ins.Plugin != "MIDI Out") bad.Add($"rack {rack} plugin \"{ins?.Plugin}\"");
            }
            var tm = t.Map.GetProperty("tempo_map").EnumerateArray().Select(x => (x[0].GetInt32(), (int)Math.Round(x[1].GetDouble() * 1000))).ToList();
            if (!tm.SequenceEqual(src.TempoMap)) bad.Add($"tempo {string.Join(" ", src.TempoMap)} (album {string.Join(" ", tm)})");
            r.Expect(bad.Count == 0, $"{t.Name} (FL 10 source): {string.Join("; ", bad.Take(6))}");

            // the album MIDI (one tempo: same ticks): every MT-32 / rhythm part's notes and CC 7, bends
            var mid = ReadMid(Path.Combine(album, @"source\incmprhnsbl\mid", t.Name + ".mid"));
            if (tm.Count == 1 && mid.Tpq == src.Ppq)
            {
                foreach (var c in t.Map.GetProperty("channels").EnumerateArray())
                {
                    string kind = c.GetProperty("kind").GetString()!;
                    int rack = c.GetProperty("rack").GetInt32(), och = c.GetProperty("out_ch").GetInt32() - 1;
                    if (kind == "nes" || c.GetProperty("notes").GetInt32() == 0) continue;
                    var ins = byRack[rack];
                    // starts and ends apart: a MIDI file cannot say which note-off ends which of two overlapping notes of one key
                    var ml = mid.Notes.TryGetValue(och, out var l) ? l : new();
                    var mine = ins.Notes.Select(n => $"on {n.Start},{n.Key},{Vel(n.Velocity)}").Concat(ins.Notes.Select(n => $"off {n.End},{n.Key}")).OrderBy(x => x, StringComparer.Ordinal).ToList();
                    var theirs = ml.Select(n => $"on {n.S},{n.K},{n.V}").Concat(ml.Select(n => $"off {n.E},{n.K}")).OrderBy(x => x, StringComparer.Ordinal).ToList();
                    r.Expect(mine.SequenceEqual(theirs), $"{t.Name} rack {rack} ({kind}, out ch {och + 1}): {ins.Notes.Count} notes, the album MIDI {ml.Count}; first difference {mine.Except(theirs).FirstOrDefault()} / {theirs.Except(mine).FirstOrDefault()}");
                    var c7 = Dedup(mid.Cc7.TryGetValue(och, out var x7) ? x7.OrderBy(v => v.T) : []);
                    r.Expect(c7.SequenceEqual(ins.Controls!.Cc7), $"{t.Name} rack {rack}: CC 7 {string.Join(" ", ins.Controls!.Cc7.Take(8))} vs the album MIDI {string.Join(" ", c7.Take(8))}");
                    var bd = Dedup(mid.Bend.TryGetValue(och, out var xb) ? xb.OrderBy(v => v.T) : []);
                    r.Expect(bd.SequenceEqual(ins.Controls!.Bend), $"{t.Name} rack {rack}: bends {ins.Controls!.Bend.Count} vs the album MIDI {bd.Count}: {string.Join(" ", ins.Controls!.Bend.Take(5))} / {string.Join(" ", bd.Take(5))}");
                    exact++;
                }
            }

            // the BrokenNes2 projects: the same notes and tempo, every part a BrokenNes2 instance
            foreach (var var in new[] { "", "_B" })
            {
                var f = Path.Combine(rel, $"{t.Name}_bn2{var}.flp");
                if (!File.Exists(f)) { r.Note($"{t.Name}_bn2{var}.flp: not in this checkout (local only)"); continue; }
                files++;
                var g = FlpSong.Read(File.ReadAllBytes(f));
                var gb = g.Instruments.ToDictionary(i => i.Rack);
                var diff = new List<string>();
                foreach (var c in t.Map.GetProperty("channels").EnumerateArray())
                {
                    int rack = c.GetProperty("rack").GetInt32();
                    if (!gb.TryGetValue(rack, out var gi) || gi.Bn2 == null) { diff.Add($"rack {rack} is \"{gi?.Plugin}\", not BrokenNes2"); continue; }
                    if (c.GetProperty("notes").GetInt32() > 0 && gi.Bn2.Preset is not { Ok: true }) diff.Add($"rack {rack}: no usable preset");
                }
                // the user's FL 2026 save (drn) re-stored one clip's length: its note ends are album-fl2026's (every other field is compared here)
                Func<FlpNote, string> key = g.FlVersion.StartsWith("26.") ? n => Key(n with { End = 0 }) : Key;
                foreach (var i in src.Instruments)
                    if (!gb.TryGetValue(i.Rack, out var gi) || !i.Notes.Select(key).SequenceEqual(gi.Notes.Select(key))) diff.Add($"rack {i.Rack} notes {gb.GetValueOrDefault(i.Rack)?.Notes.Count}/{i.Notes.Count}");
                if (!g.TempoMap.SequenceEqual(src.TempoMap)) diff.Add("tempo map");
                r.Expect(diff.Count == 0, $"{Path.GetFileName(f)} vs its FL 10 source: {string.Join("; ", diff.Take(6))}");
            }
        }
        r.Note($"{tracks.Count} FL 10 sources, {files} BrokenNes2 projects; {exact} MT-32 parts note for note + CC 7 + bends against the album MIDI");
    }

    // ---- album-fl2026 ----

    public static void Fl2026(ImodelReport r)
    {
        if (NoAlbum(r, out var album)) return;
        var rel = Path.Combine(album, @"release\flp");
        var t = Tracks(album).First(x => x.Name == "drn");
        var src = FlpSong.Read(File.ReadAllBytes(t.Source));
        var report = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(rel, "drn_bn2.report.json"))).RootElement;
        var presetOf = report.GetProperty("parts").EnumerateArray().ToDictionary(p => p.GetProperty("rack").GetInt32(), p => Path.GetFileNameWithoutExtension(p.GetProperty("preset").GetString()!.Replace('\\', '/')));
        var files = new[] { "drn_bn2.flp" }.Concat(Directory.GetFiles(rel, "drn_bn2.user_*.flp").Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal)).ToList();
        foreach (var name in files)
        {
            var bytes = File.ReadAllBytes(Path.Combine(rel, name!));
            var s = FlpSong.Read(bytes);
            r.Expect(s.FlVersion.StartsWith("26."), $"{name}: FL {s.FlVersion}, not an FL 2026 save");
            r.Expect(s.TempoMap.SequenceEqual([(0, 56000), (2448, 107000)]), $"{name}: tempo map {string.Join(" ", s.TempoMap)} (56 BPM, then 107 from tick 2448)");
            r.Expect(s.Caveats.All(c => c.StartsWith("layer channel 2 ")), $"{name}: caveats {string.Join(" | ", s.Caveats)}");
            var lines = new List<string>();
            var ends = new List<string>();
            foreach (var i in s.Instruments)
            {
                var si = src.Instruments.First(x => x.Rack == i.Rack);
                // every field but the end the same; an end may differ only where FL 2026 rewrote a playlist clip's length (FL 10 cut the note at the clip's end, FL 2026's clip is longer)
                static string NoEnd(FlpNote n) => Key(n with { End = 0 });
                r.Expect(i.Notes.Select(NoEnd).SequenceEqual(si.Notes.Select(NoEnd)), $"{name} rack {i.Rack} \"{i.Name}\": {i.Notes.Count} notes, the FL 10 source {si.Notes.Count}");
                if (i.Notes.Count == si.Notes.Count)
                    for (int k = 0; k < i.Notes.Count; k++) if (i.Notes[k].End != si.Notes[k].End) ends.Add($"rack {i.Rack} note at {i.Notes[k].Start} key {i.Notes[k].Key}: ends {i.Notes[k].End} (FL 10 {si.Notes[k].End})");
                if (i.Bn2 == null) continue;
                int vol = i.Levels![1], pan = i.Levels[0];
                r.Expect(i.Controls!.Cc7.SequenceEqual([(0, (int)Math.Floor(vol / 12800.0 * 127 + 0.5))]) && i.Controls.Cc10.SequenceEqual([(0, (int)Math.Floor(pan / 12800.0 * 127 + 0.5))]),
                    $"{name} rack {i.Rack}: knobs {vol}/{pan} -> CC 7 {string.Join(" ", i.Controls.Cc7)} CC 10 {string.Join(" ", i.Controls.Cc10)}");
                string? pname = null;
                if (i.Bn2.Preset is { Ok: true } pr) pname = JsonDocument.Parse(pr.Header).RootElement.TryGetProperty("name", out var pn) ? pn.GetString() : null;
                if (i.Notes.Count > 0)
                    r.Expect(pname != null && presetOf.TryGetValue(i.Rack, out var want) && want == string.Concat(pname.Select(ch => char.IsLetterOrDigit(ch) || " .-()".Contains(ch) ? ch : '_')),
                        $"{name} rack {i.Rack}: preset \"{pname}\" (the report's {presetOf.GetValueOrDefault(i.Rack)})");
                lines.Add($"{i.Rack} {i.Name}: {i.Notes.Count} notes (FL 10 {si.Notes.Count}), volume {vol} = {vol * 100.0 / 12800:0.#}% = CC 7 {i.Controls.Cc7[0].Value}, pan {pan}, preset \"{pname ?? "-"}\"");
            }
            r.Expect(ends.SequenceEqual(["rack 0 note at 8536 key 58: ends 8593 (FL 10 8592)"]), $"{name}: note ends off the FL 10 source: {string.Join("; ", ends)}");
            if (name == "drn_bn2.flp")
            {
                var clip10 = FlpPlaylistLen(File.ReadAllBytes(t.Source), 2448); var clip26 = FlpPlaylistLen(bytes, 2448);
                r.Note($"{name}: {string.Join("; ", ends)}: FL 2026 stored the pattern clip at tick 2448 {clip26} ticks long (FL 10: {clip10}), so that note is no longer cut at the clip's end");
            }
            // the user's MT-32 mix: every MT-32 channel near 60 % (knob 7680), the MIDINES ones at FL's default 10000 (78 %)
            var mt = s.Instruments.Where(i => i.Name.StartsWith("MT32")).ToList();
            r.Expect(mt.Count == 9 && mt.All(i => i.Levels![1] is >= 7600 and <= 7800), $"{name}: MT-32 knobs {string.Join(",", mt.Select(i => i.Levels![1]))} (the user's ~60 %)");
            r.Expect(s.Instruments.Where(i => i.Rack <= 5 && i.Bn2 != null).All(i => i.Levels![1] == 10000), $"{name}: a MIDINES knob off 10000");
            if (name == "drn_bn2.flp") { r.Note($"{name} (FL {s.FlVersion}): tempo {string.Join(" ", s.TempoMap)}"); foreach (var l in lines) r.Note("  " + l); }
            if (name == "drn_bn2.flp") foreach (var l in Unread(bytes)) r.Note("  not read: " + l);
        }
    }

    /// <summary>The length of the first pattern clip at a playlist position (the raw reader's items).</summary>
    private static int FlpPlaylistLen(byte[] b, int pos) => PlaylistLen(b, pos);
    private static int PlaylistLen(byte[] b, int pos)
    {
        int p = 8 + BitConverter.ToInt32(b, 4) + 8, end = Math.Min(b.Length, p + BitConverter.ToInt32(b, p - 4));
        string ver = "";
        while (p < end)
        {
            int id = b[p++], size = 0;
            if (id < 64) size = 1; else if (id < 128) size = 2;
            else if (id < 192) { size = 4; if (id == 172 && b[p + 4] < 0xC0) size = b[p + 3] >= 0xC0 ? 3 : b[p + 5] >= 0xC0 ? 5 : 4; }
            else { int sh = 0; for (; ; ) { int c = b[p++]; size += (c & 127) << sh; sh += 7; if ((c & 128) == 0) break; } }
            if (id == 199) ver = Encoding.Latin1.GetString(b, p, size).TrimEnd('\0');
            if (id == 233)
            {
                var d = b.AsSpan(p, size).ToArray(); int z = FlpSong.PlaylistItemSize(d, ver);
                for (int k = 0; k + z <= d.Length; k += z) if (BitConverter.ToInt32(d, k) == pos && BitConverter.ToUInt16(d, k + 6) > BitConverter.ToUInt16(d, k + 4)) return BitConverter.ToInt32(d, k + 8);
            }
            p += size;
        }
        return -1;
    }

    /// <summary>The events of a project the reader does not interpret, by where they sit (project / channel / pattern / arrangement / mixer), with counts.</summary>
    internal static List<string> Unread(byte[] b)
    {
        int[] read = [64, 21, 65, 99, 235, 236, 156, 66, 93, 199, 194, 201, 203, 213, 219, 241, 223, 224, 233, 192, 94, 234, 227];
        int p = 8 + BitConverter.ToInt32(b, 4) + 8, end = Math.Min(b.Length, p + BitConverter.ToInt32(b, p - 4));
        string where = "project";
        var count = new SortedDictionary<string, (int N, int Bytes)>(StringComparer.Ordinal);
        while (p < end)
        {
            int id = b[p++], size = 0;
            if (id < 64) size = 1; else if (id < 128) size = 2;
            else if (id < 192) { size = 4; if (id == 172 && b[p + 4] < 0xC0) size = b[p + 3] >= 0xC0 ? 3 : b[p + 5] >= 0xC0 ? 5 : 4; }
            else { int sh = 0; for (; ; ) { int c = b[p++]; size += (c & 127) << sh; sh += 7; if ((c & 128) == 0) break; } }
            if (id == 64) where = "channel"; else if (id == 65) where = "pattern"; else if (id == 99 || id == 233) where = "arrangement"; else if (id == 236) where = "mixer";
            if (!read.Contains(id)) { var k = $"{where} {id}"; var v = count.GetValueOrDefault(k); count[k] = (v.N + 1, v.Bytes + size); }
            p += size;
        }
        return count.Select(kv => $"{kv.Key} x{kv.Value.N}" + (kv.Value.Bytes > kv.Value.N * 4 ? $" ({kv.Value.Bytes} bytes)" : "")).ToList();
    }

    // ---- reader-automation (synthetic) ----

    private static byte[] Ev(int id, long v) => id < 64 ? [(byte)id, (byte)v] : id < 128 ? [(byte)id, (byte)v, (byte)(v >> 8)] : [(byte)id, (byte)v, (byte)(v >> 8), (byte)(v >> 16), (byte)(v >> 24)];
    private static byte[] Data(int id, byte[] d)
    {
        var o = new List<byte> { (byte)id };
        int n = d.Length;
        do { o.Add((byte)((n & 127) | (n > 127 ? 128 : 0))); n >>= 7; } while (n > 0);
        o.AddRange(d);
        return o.ToArray();
    }
    private static byte[] Auto((double Beat, double Value)[] pts)
    {
        var o = new List<byte>(); o.AddRange(BitConverter.GetBytes(1)); o.AddRange(BitConverter.GetBytes(64)); o.Add(0); o.AddRange(BitConverter.GetBytes(0)); o.AddRange(BitConverter.GetBytes(0));
        o.AddRange(BitConverter.GetBytes(pts.Length));
        foreach (var (bt, v) in pts) { o.AddRange(BitConverter.GetBytes(bt)); o.AddRange(BitConverter.GetBytes(v)); o.AddRange(BitConverter.GetBytes(0f)); o.AddRange(BitConverter.GetBytes(0)); }
        return o.ToArray();
    }
    private static byte[] Link(int channel, uint target)
    {
        var d = new byte[20]; BitConverter.GetBytes((ushort)channel).CopyTo(d, 2); BitConverter.GetBytes(target).CopyTo(d, 8); return d;
    }

    /// <summary>An FL 26 style project: rack 0 "Lead" (sampler), 1 "Bass", 2 "Both" = a layer of 0 and 1, 3..6 automation clips (tempo, Lead volume, Lead pan, Bass pitch);
    /// pattern 1 (two notes on the layer, one on Lead) placed `copies` times one bar apart, then the four clips. With fl10: version 10.0.9, 32-byte items, no 99.</summary>
    internal static byte[] AutomationProject(int copies = 1, bool fl10 = false)
    {
        const int ppq = 96, bar = 4 * ppq;
        var e = new List<byte>();
        e.AddRange(Data(199, Encoding.Latin1.GetBytes((fl10 ? "10.0.9" : "26.1.0.5530") + "\0")));
        if (fl10) e.AddRange(Ev(66, 100)); else e.AddRange(Ev(156, 100000));
        e.AddRange(Ev(65, 1));
        var notes = new List<byte>();
        foreach (var (pos, ch, key) in new[] { (0, 2, 60), (96, 2, 64), (48, 0, 72) })
        {
            var nb = new byte[24]; BitConverter.GetBytes((uint)pos).CopyTo(nb, 0); BitConverter.GetBytes((ushort)0x4000).CopyTo(nb, 4); BitConverter.GetBytes((ushort)ch).CopyTo(nb, 6);
            BitConverter.GetBytes((uint)48).CopyTo(nb, 8); BitConverter.GetBytes((ushort)key).CopyTo(nb, 12); nb[16] = 120; nb[18] = 64; nb[20] = 64; nb[21] = 100; nb[22] = 128; nb[23] = 128;
            notes.AddRange(nb);
        }
        e.AddRange(Data(224, notes.ToArray()));
        byte[] Name(string s) => fl10 ? Encoding.Latin1.GetBytes(s + "\0") : Encoding.Unicode.GetBytes(s + "\0");
        byte[] Lv(int pan, int vol) { var d = new byte[24]; BitConverter.GetBytes(pan).CopyTo(d, 0); BitConverter.GetBytes(vol).CopyTo(d, 4); BitConverter.GetBytes(256).CopyTo(d, 12); return d; }
        var racks = new (string Name, int Type, int[] Layer, (double, double)[]? Pts, int Vol)[]
        {
            ("Lead", 0, [], null, 7680), ("Bass", 0, [], null, 10000), ("Both", 3, [0, 1], null, 10000),
            ("Tempo", 5, [], [(0, 0.25), (4, 0.25), (0, 0.5), (4, 0.5), (4, 0.75)], 10000),
            ("LeadVol", 5, [], [(0, 1.0), (2, 0.5)], 10000), ("LeadPan", 5, [], [(0, 0.0), (1, 1.0)], 10000), ("BassPitch", 5, [], [(0, 0.5), (1, 0.75), (1, 0.25)], 10000),
        };
        e.AddRange(Data(227, Link(3, FlpSong.TempoTarget))); e.AddRange(Data(227, Link(4, 0u << 16 | 0))); e.AddRange(Data(227, Link(5, 0u << 16 | 1))); e.AddRange(Data(227, Link(6, 1u << 16 | 4)));
        for (int i = 0; i < racks.Length; i++)
        {
            e.AddRange(Ev(64, i)); e.AddRange(Ev(21, racks[i].Type)); e.AddRange(Data(201, Name(i < 2 ? "Plucked!" : "")));
            e.AddRange(Data(fl10 ? 192 : 203, Name(racks[i].Name)));
            foreach (int k in racks[i].Layer) e.AddRange(Ev(94, k));
            e.AddRange(Data(219, Lv(6400, racks[i].Vol)));
            if (racks[i].Pts is { } pts) e.AddRange(Data(234, Auto(pts)));
        }
        int size = fl10 ? 32 : 88;
        var items = new List<(int Pos, int Idx, int Len)>();
        for (int k = 0; k < copies; k++) items.Add((k * bar, 20480 + 1, bar));
        items.Add((0, 3, 4 * bar)); items.Add((0, 4, 4 * bar)); items.Add((0, 5, 4 * bar)); items.Add((0, 6, 4 * bar));
        var pl = new byte[size * items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            int o = size * i;
            BitConverter.GetBytes((uint)items[i].Pos).CopyTo(pl, o); BitConverter.GetBytes((ushort)20480).CopyTo(pl, o + 4); BitConverter.GetBytes((ushort)items[i].Idx).CopyTo(pl, o + 6);
            BitConverter.GetBytes((uint)items[i].Len).CopyTo(pl, o + 8); BitConverter.GetBytes((ushort)(499 - (i % 20))).CopyTo(pl, o + 12); BitConverter.GetBytes((ushort)64).CopyTo(pl, o + 18);
            BitConverter.GetBytes(-1).CopyTo(pl, o + 24); BitConverter.GetBytes(-1).CopyTo(pl, o + 28);
        }
        if (!fl10) { e.AddRange(Ev(99, 0)); e.AddRange(Data(241, Name("Arrangement"))); }
        e.AddRange(Data(233, pl));
        // the mixer: an Edison in an insert slot right after the playlist (as the album's template)
        e.AddRange(Data(236, new byte[12])); e.AddRange(Data(201, Name("Edison"))); e.AddRange(Data(213, new byte[16]));
        var head = new List<byte>(); head.AddRange("FLhd"u8.ToArray()); head.AddRange(BitConverter.GetBytes(6)); head.AddRange(new byte[] { 0, 0, (byte)racks.Length, 0, ppq, 0 });
        head.AddRange("FLdt"u8.ToArray()); head.AddRange(BitConverter.GetBytes(e.Count)); head.AddRange(e);
        return head.ToArray();
    }

    public static void Automation(ImodelReport r)
    {
        foreach (bool fl10 in new[] { false, true })
            foreach (int copies in fl10 ? new[] { 51, 11, 26 } : new[] { 1, 18 })     // FL 10: 55, 15 and 30 items (55 x 32 = 20 x 88; 15 x 32 = 8 x 60): the old guess read them as 88 / 60
            {
                string tag = $"{(fl10 ? "FL 10" : "FL 26")}, {copies + 4} playlist items";
                var s = FlpSong.Read(AutomationProject(copies, fl10));
                var lead = s.Instruments[0]; var bass = s.Instruments[1]; var both = s.Instruments[2];
                r.Expect(lead.Name == "Lead" && lead.Plugin == "Plucked!" && s.Instruments[6].Plugin == "", $"{tag}: names / plugins {string.Join(",", s.Instruments.Select(i => i.Name + "/" + i.Plugin))} (the last channel took the mixer's Edison?)");
                r.Expect(both.Notes.Count == 0 && both.Layer.SequenceEqual([0, 1]) && lead.Notes.Count == 3 * copies && bass.Notes.Count == 2 * copies,
                    $"{tag}: layer notes: Lead {lead.Notes.Count} (want {3 * copies}), Bass {bass.Notes.Count} (want {2 * copies}), the layer {both.Notes.Count} (want 0)");
                r.Expect(lead.Notes.Count > 0 && lead.Notes.Max(n => n.Start) == (copies - 1) * 384 + 96, $"{tag}: the last clip's notes at {(lead.Notes.Count > 0 ? lead.Notes.Max(n => n.Start) : -1)}");
                // tempo: 90 BPM, a step to 120 at beat 4, a ramp from beat 8 (120) to beat 12 (150) sampled each 1/4 beat
                var tm = s.TempoMap;
                bool ramp = tm.Count == 2 + 16 && tm[0] == (0, 90000) && tm[1] == (384, 120000) && tm[^1] == (1152, 150000)
                    && Enumerable.Range(2, 16).All(k => tm[k].Tick == 768 + 24 * (k - 1) && tm[k].Milli == (int)Math.Floor((120 + 30.0 * (k - 1) / 16) * 1000 + 0.5));
                r.Expect(ramp, $"{tag}: tempo map {string.Join(" ", tm)}");
                r.Expect(s.Automation.Select(a => a.Target).SequenceEqual(["tempo", "volume", "pan", "pitch"]) && s.Automation.All(a => a.Clips == 1), $"{tag}: automation {string.Join(" ", s.Automation)}");
                // Lead: knob 7680 = CC 7 76 at tick 0, then the volume clip 1.0 -> 0.5 over 2 beats (127 .. 64); pan knob 64 then 0 -> 127 over a beat
                var c7 = lead.Controls!.Cc7;
                r.Expect(c7[0] == (0, 76) && c7[1] == (0, 127) && c7[^1] == (192, 64) && c7.Count == 2 + 32, $"{tag}: Lead CC 7 {string.Join(" ", c7.Take(4))} .. {c7[^1]} ({c7.Count})");
                var c10 = lead.Controls.Cc10;
                r.Expect(c10[0] == (0, 64) && c10[1] == (0, 0) && c10[^1] == (96, 127) && c10.Count == 2 + 16, $"{tag}: Lead CC 10 {string.Join(" ", c10.Take(3))} .. {c10[^1]} ({c10.Count})");
                var bd = bass.Controls!.Bend;
                r.Expect(bd[0] == (0, 0) && bd.Contains((96, 4096)) && bd[^1] == (192, -4096) && bass.Controls.Cc7.SequenceEqual([(0, 99)]), $"{tag}: Bass bend {string.Join(" ", bd.Take(3))} .. {bd[^1]}, CC 7 {string.Join(" ", bass.Controls.Cc7)}");
                r.Expect(FlpSong.Json(s) == FlpSong.Json(FlpSong.Read(AutomationProject(copies, fl10))), $"{tag}: the model's text is not stable");
            }
        // the twin: the JS reader writes the same model for the synthetic project
        var tmp = Path.Combine(Path.GetTempPath(), $"flp-automation-{Environment.ProcessId}.flp");
        foreach (bool fl10 in new[] { false, true })
        {
            File.WriteAllBytes(tmp, AutomationProject(fl10 ? 51 : 1, fl10));
            var js = FlpChecks.JsJson(tmp, out var why);
            if (js == null) r.Warn($"the JS twin not run: {why}");
            else r.Expect(js == FlpSong.Json(FlpSong.Read(File.ReadAllBytes(tmp))), $"{(fl10 ? "FL 10" : "FL 26")} synthetic: the JS reader's model differs from the C# one");
        }
        File.Delete(tmp);
    }
}
