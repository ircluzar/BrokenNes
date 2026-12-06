// Console templates, phase 6 (SNES_Album_dev docs/console-templates-plan.md): `FruityHost flp-test --only templates [--bless]`.
//   templates  every template FL project in BrokenDev/tools/music/flp/songs/Templates/<song>/<song>.<console>.flp (11 songs x nes, gb, gbc, gg, sms, md, dos, snes; the 5 album
//              songs' .snes.flp are the album projects with ripped samples and stay out of git) goes through its console's back end in process, no toolchain:
//                nes  flp-export vrunnes: the music-test ROM        gb / gbc  flp-export vocgb: the ROM        gg  flp-export vocgg: the ROM        sms  flp-export ctwsms: the ROM
//                md   flp-backend md: the MNES MIDI (what sf2it reads)   snes  flp-backend snes: the MNES MIDI   dos  flp-vocdos-adlib: the Vaults DOS AdLib song (.opl)
//              plus the fence summary. Each output is built twice (must be byte-identical: deterministic) and its sha256 compared with goldens.json beside the songs.
//              --bless rewrites goldens.json from this run (only after a deliberate back-end change; say why in the commit).
// The game ROMs that need a toolchain (album ROMs, the md / dos game builds) are checked by UAT/templates-stage.ps1, which skips them with a reason when the toolchain is missing.
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using BrokenNes2.Music.Flp;

namespace BrokenNes.FruityHost;

internal static class FlpTemplateChecks
{
    internal static bool Bless;
    internal static string Dir() => Environment.GetEnvironmentVariable("BROKENNES_TEMPLATES") is { Length: > 0 } e ? e
        : Path.Combine(MidiFixtures.RepoRoot(), @"BrokenDev\tools\music\flp\songs\Templates");
    internal static readonly string[] Consoles = ["nes", "gb", "gbc", "gg", "sms", "md", "dos", "snes"];

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    /// <summary>The console's back-end output for one template (the bytes a build would embed) and its fence summary.</summary>
    internal static (byte[]? Bytes, string Fence, string Why) Export(string console, string flp)
    {
        var model = FlpSong.Read(File.ReadAllBytes(flp));
        string name = Path.GetFileNameWithoutExtension(flp);
        switch (console)
        {
            case "nes":
                {
                    var v = VrunNesBackend.Build(model, name); var t = MidiChecks.BundledTemplate();
                    var b = BrokenNes2.Music.SongConvert.Convert(v.Midi, out var why, t.Region, triangleAtKey: true);
                    return (b == null ? null : t.Patch(b.Channels, b.Facts.LoopFrames, name), $"{v.Caveats.Count} caveat(s)", why ?? "");
                }
            case "gb":
            case "gbc":
                {
                    var v = VocGbBackend.Build(model, name); var (t, m) = FlpVocChecks.Template();
                    return (VocGbBackend.Patch(t, m, v, out var why), FlpFence.Summary(v.Fence), why ?? "");
                }
            case "gg":
                {
                    var v = VocGgBackend.Build(model, name); string rp = FlpVocChecks.RepoFile(@"Plugin\BrokenNes2.Plugin\Resources\flpvocgg.gg");
                    return (VocGgBackend.Patch(File.ReadAllBytes(rp), File.ReadAllText(Path.ChangeExtension(rp, ".txt")), v, out var why), FlpFence.Summary(v.Fence), why ?? "");
                }
            case "sms":
                {
                    var v = CtwSmsBackend.Build(model, name); var (t, m) = FlpSmsChecks.Template();
                    return (CtwSmsBackend.Patch(t, m, v, out var why), FlpFence.Summary(v.Fence), why ?? "");
                }
            case "md":
            case "snes":
                {
                    var s = SuperVrunBackend.Build(model, name, console == "md" ? SvEngine.Md : SvEngine.Snes);
                    return (s.Midi, s.Fence.Text().Split('\n')[0].Trim(), "");
                }
            case "dos":
                {
                    var adl = AdlibBackend.BuildVaults(model, name);
                    return adl == null ? (null, "", "no PC console instance") : (adl.Blob, adl.Fence.Text().Split('\n')[0].Trim(), "");
                }
        }
        return (null, "", "unknown console " + console);
    }

    internal static void Run(ImodelReport r)
    {
        string dir = Dir();
        if (!Directory.Exists(dir)) { r.Warn("NOT RUN: no template songs at " + dir); return; }
        string gp = Path.Combine(dir, "goldens.json");
        JsonObject? gold = File.Exists(gp) ? JsonNode.Parse(File.ReadAllText(gp))?["exports"] as JsonObject : null;
        if (gold == null && !Bless) { r.Expect(false, "no goldens.json in " + dir + " (run flp-test --only templates --bless once)"); return; }
        var fresh = new JsonObject();
        int n = 0;
        foreach (var sd in Directory.GetDirectories(dir).OrderBy(x => x, StringComparer.Ordinal))
        {
            string song = Path.GetFileName(sd);
            foreach (var c in Consoles)
            {
                string flp = Path.Combine(sd, $"{song}.{c}.flp");
                if (!File.Exists(flp)) continue;
                string key = $"{song}.{c}";
                var a = Export(c, flp); var b = Export(c, flp);
                r.Expect(a.Bytes != null, $"{key}: the back end wrote nothing ({a.Why})");
                if (a.Bytes == null) continue;
                r.Expect(b.Bytes != null && a.Bytes.AsSpan().SequenceEqual(b.Bytes), $"{key}: two exports differ (not deterministic)");
                string sha = Sha(a.Bytes);
                fresh[key] = new JsonObject { ["sha256"] = sha, ["bytes"] = a.Bytes.Length, ["fence"] = a.Fence };
                n++;
                if (Bless) continue;
                if (gold![key] is not JsonObject g) { r.Expect(false, $"{key}: not in goldens.json (new template? --bless)"); continue; }
                r.Expect((string?)g["sha256"] == sha, $"{key}: export sha256 {sha[..12]} != golden {((string?)g["sha256"] ?? "")[..Math.Min(12, ((string?)g["sha256"] ?? "").Length)]} ({a.Bytes.Length} bytes, golden {g["bytes"]})");
                r.Expect((string?)g["fence"] == a.Fence, $"{key}: fence \"{a.Fence}\" != golden \"{g["fence"]}\"");
            }
        }
        if (!Bless) foreach (var k in gold!.Select(p => p.Key)) r.Expect(fresh.ContainsKey(k), $"{k}: golden without a template project");
        r.Note($"{n} template exports (song x console), each built twice");
        if (Bless)
        {
            JsonNode root = File.Exists(gp) ? JsonNode.Parse(File.ReadAllText(gp))! : new JsonObject();
            root["about"] = "Console templates (SNES_Album_dev docs/console-templates-plan.md phase 6): per <song>.<console> the sha256 of the back end's output (nes/gb/gbc/gg/sms: the music-test ROM; md/snes: the MNES MIDI; dos: the Vaults AdLib .opl) and the fence summary. Checked by FruityHost flp-test --only templates; rows under 'toolchain' are checked by UAT/templates-stage.ps1.";
            root["exports"] = fresh;
            File.WriteAllText(gp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
            r.Note("blessed: wrote " + gp);
        }
    }
}
