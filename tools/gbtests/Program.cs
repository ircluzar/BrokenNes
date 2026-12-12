using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NesEmulator.Gb;

namespace GbTests;

/// <summary>
/// gbtests: sweep a Game Boy / Game Boy Color test ROM collection through the stock BrokenNes GB core, headless.
///   gbtests --roms &lt;collection root&gt; --out &lt;dir&gt; [--rules rules.json] [--filter regex] [--list file] [--jobs N] [--inventory] [--shots]
/// What is a test, which models it applies to and how it says pass / fail is data: rules.json (see README.md).
/// Output: results.jsonl (one line per case, excluded ROM and control), roms.jsonl (one line per ROM), summary.json, summary.md.
/// Exit code: 0 the sweep ran (whatever the ROMs said), 2 usage / IO, 3 a planted control gave the wrong answer.
/// </summary>
internal static class Program
{
    private sealed class Case
    {
        public string Rom = "", Suite = "", Model = "", Sub = "", Detector = "", RomPath = "", Exit = "frames";
        public int Frames, Opcode = 0x40, Audio = -1;
        public bool Strict, GambatteColours, ImageFallback, RevSensitive;
        public string? Hex, Ref;
        public List<(int From, int To, GbButtons B)> Input = new();
        public byte[]? RomBytes;            // controls: a ROM built in memory
        public string Control = "";         // controls: "must-pass" / "must-fail"
        public bool MutateRef;              // controls: compare against the reference picture with its colours inverted
    }

    private sealed record Outcome(string Verdict, string Evidence, int Frames);
    private sealed record Excluded(string Rom, string Suite, string Reason, string RomPath);

    private static JsonNode rules = null!;
    private static string root = "", shotsDir = "";

    private static int Main(string[] args)
    {
        string Opt(string name, string def)
        {
            int i = Array.FindIndex(args, a => a.Equals("--" + name, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : def;
        }
        bool Flag(string name) => args.Any(a => a.Equals("--" + name, StringComparison.OrdinalIgnoreCase));

        if (Flag("save-selftest")) return SaveSelfTest.Run(Opt("rom", ""), Opt("dir", ""), Opt("phase", "write"));
        if (Flag("rtc-selftest")) { string r = Opt("rom", ""); return RtcSelfTest.Run(r == "" ? null : r); }
        root = Opt("roms", "");
        string outDir = Opt("out", "");
        if (root == "" || outDir == "" || !Directory.Exists(root))
        {
            Console.Error.WriteLine("usage: gbtests --roms <collection root> --out <dir> [--rules rules.json] [--filter regex] [--list file] [--jobs N] [--inventory] [--shots]");
            return 2;
        }
        root = Path.GetFullPath(root);
        string rulesPath = Opt("rules", Path.Combine(AppContext.BaseDirectory, "rules.json"));
        rules = JsonNode.Parse(File.ReadAllText(rulesPath))!;
        int jobs = int.Parse(Opt("jobs", "1"));
        Regex? filter = Opt("filter", "") is { Length: > 0 } f ? new Regex(f, RegexOptions.IgnoreCase) : null;
        HashSet<string>? list = Opt("list", "") is { Length: > 0 } lf
            ? File.ReadAllLines(lf).Select(l => l.Trim().Replace('\\', '/')).Where(l => l != "").ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        Directory.CreateDirectory(outDir);
        if (Flag("shots")) Directory.CreateDirectory(shotsDir = Path.Combine(outDir, "shots"));   // the frame of every failing picture case

        // ------------------------------------------------------------ inventory: every ROM file is classified by the rules
        var cases = new List<Case>();
        var excluded = new List<Excluded>();
        var unclaimed = new List<string>();
        var allRoms = Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(p => p.EndsWith(".gb", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".gbc", StringComparison.OrdinalIgnoreCase))
            .Select(p => Path.GetRelativePath(root, p).Replace('\\', '/')).OrderBy(p => p, StringComparer.Ordinal).ToList();
        foreach (string rel in allRoms)
        {
            if (filter != null && !filter.IsMatch(rel)) continue;
            if (list != null && !list.Contains(rel)) continue;
            if (!Classify(rel, cases, excluded)) unclaimed.Add(rel);
        }
        Console.Error.WriteLine($"inventory: {allRoms.Count} ROM files under {root}; selected {cases.Select(c => c.Rom).Distinct().Count() + excluded.Count + unclaimed.Count}: " +
                                $"{cases.Select(c => c.Rom).Distinct().Count()} in ({cases.Count} cases), {excluded.Count} excluded by rule, {unclaimed.Count} claimed by no suite");

        var sha = new ConcurrentDictionary<string, string>();
        string Sha(string path) => sha.GetOrAdd(path, p => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))).ToLowerInvariant());

        var lines = new List<string>();
        if (Flag("inventory"))
        {
            foreach (var c in cases) lines.Add(J(new JsonObject { ["rom"] = c.Rom, ["sha256"] = Sha(c.RomPath), ["suite"] = c.Suite, ["model"] = c.Model, ["sub"] = c.Sub, ["detector"] = c.Detector, ["expect"] = Expect(c) }));
            foreach (var e in excluded) lines.Add(J(new JsonObject { ["rom"] = e.Rom, ["sha256"] = Sha(e.RomPath), ["suite"] = e.Suite, ["model"] = "-", ["verdict"] = "excluded", ["evidence"] = e.Reason }));
            foreach (var u in unclaimed) lines.Add(J(new JsonObject { ["rom"] = u, ["suite"] = "-", ["model"] = "-", ["verdict"] = "excluded", ["evidence"] = "no suite in rules.json claims this path" }));
            File.WriteAllLines(Path.Combine(outDir, "inventory.jsonl"), lines);
            return 0;
        }

        // ------------------------------------------------------------ planted controls, part 1: ROMs built in memory
        var controlLines = new List<string>();
        bool controlsOk = true;
        void Control(Case c)
        {
            var o = Run(c);
            bool ok = o.Verdict == c.Control switch { "must-pass" => "pass", "must-timeout" => "timeout", _ => "fail" };
            controlsOk &= ok;
            controlLines.Add(J(new JsonObject
            {
                ["rom"] = c.Rom, ["sha256"] = c.RomBytes != null ? Convert.ToHexString(SHA256.HashData(c.RomBytes)).ToLowerInvariant() : Sha(c.RomPath),
                ["suite"] = "control", ["model"] = c.Model, ["sub"] = c.Sub, ["detector"] = c.Detector, ["expect"] = Expect(c) + (c.MutateRef ? " (reference colours inverted)" : ""),
                ["verdict"] = o.Verdict, ["evidence"] = o.Evidence, ["control"] = c.Control, ["control_ok"] = ok,
            }));
            Console.Error.WriteLine($"control {(ok ? "ok  " : "WRONG")} {c.Control,-9} {c.Rom,-44} -> {o.Verdict}: {o.Evidence}");
        }
        foreach (var c in SyntheticControls()) Control(c);

        // ------------------------------------------------------------ the sweep
        var outcomes = new Outcome[cases.Count];
        var sw = Stopwatch.StartNew();
        int done = 0;
        Parallel.For(0, cases.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, jobs) }, i =>
        {
            Outcome o;
            try { o = Run(cases[i]); }
            catch (Exception ex) { o = new Outcome("crash", ex.GetType().Name + ": " + ex.Message, 0); }
            outcomes[i] = o;
            Sha(cases[i].RomPath);
            int d = Interlocked.Increment(ref done);
            if (d % 250 == 0) Console.Error.WriteLine($"  {d}/{cases.Count} cases, {sw.Elapsed.TotalSeconds:F0}s");
        });
        Console.Error.WriteLine($"sweep: {cases.Count} cases in {sw.Elapsed.TotalSeconds:F1}s, {jobs} job(s)");

        // ------------------------------------------------------------ planted controls, part 2: wrong expectations on cases that passed
        // For each expectation-based detector, the first passing cases are run again with a deliberately wrong expectation: they must say FAIL.
        foreach (var kind in new[] { "hex", "audio", "gambatte-png", "image" })
        {
            int planted = 0;
            for (int i = 0; i < cases.Count && planted < 3; i++)
            {
                var c = cases[i];
                if (outcomes[i].Verdict != "pass") continue;
                Case? m = kind switch
                {
                    "hex" when c.Hex != null => With(c, x => x.Hex = c.Hex![..^1] + "0123456789ABCDEF"[(Convert.ToInt32(c.Hex[^1..], 16) + 1) & 15]),
                    "audio" when c.Audio >= 0 => With(c, x => x.Audio = 1 - c.Audio),
                    "gambatte-png" when c.Detector == "gambatte" && c.Ref != null => With(c, x => x.MutateRef = true),
                    "image" when c.Detector == "image" && c.Ref != null => With(c, x => x.MutateRef = true),
                    _ => null,
                };
                if (m == null) continue;
                m.Control = "must-fail";
                Control(m);
                planted++;
            }
        }

        // A long expectation with only its LAST digit wrong must fail: proves the whole row is compared, not a prefix.
        {
            int planted = 0;
            for (int i = 0; i < cases.Count && planted < 2; i++)
            {
                var c = cases[i];
                if (outcomes[i].Verdict != "pass" || c.Hex == null || c.Hex.Length < 16) continue;
                var m = With(c, x => x.Hex = c.Hex[..^1] + "0123456789ABCDEF"[(Convert.ToInt32(c.Hex[^1..], 16) + 1) & 15]);
                m.Control = "must-fail";
                Control(m);
                planted++;
            }
        }

        // ------------------------------------------------------------ write
        lines.AddRange(controlLines);
        var perRom = new Dictionary<string, List<int>>();
        for (int i = 0; i < cases.Count; i++)
        {
            var c = cases[i]; var o = outcomes[i];
            var j = new JsonObject
            {
                ["rom"] = c.Rom, ["sha256"] = Sha(c.RomPath), ["suite"] = c.Suite, ["model"] = c.Model, ["sub"] = c.Sub, ["detector"] = c.Detector,
                ["expect"] = Expect(c), ["verdict"] = o.Verdict, ["evidence"] = o.Evidence, ["frames"] = o.Frames,
            };
            if (c.RevSensitive) j["rev_sensitive"] = true;
            lines.Add(J(j));
            if (!perRom.TryGetValue(c.Rom, out var l)) perRom[c.Rom] = l = new List<int>();
            l.Add(i);
        }
        foreach (var e in excluded) lines.Add(J(new JsonObject { ["rom"] = e.Rom, ["sha256"] = Sha(e.RomPath), ["suite"] = e.Suite, ["model"] = "-", ["verdict"] = "excluded", ["evidence"] = e.Reason }));
        foreach (var u in unclaimed) lines.Add(J(new JsonObject { ["rom"] = u, ["sha256"] = Sha(Path.Combine(root, u)), ["suite"] = "-", ["model"] = "-", ["verdict"] = "excluded", ["evidence"] = "no suite in rules.json claims this path" }));
        File.WriteAllLines(Path.Combine(outDir, "results.jsonl"), lines);

        // one line per ROM: pass only when every case passed; otherwise the worst of its cases
        static int Rank(string v) => v switch { "pass" => 0, "fail" => 1, "timeout" => 2, _ => 3 };
        var romLines = new List<string>();
        var suiteStats = new SortedDictionary<string, int[]>();   // in, pass, fail, timeout, crash, excluded, cases, casePass
        int[] Stat(string s) { if (!suiteStats.TryGetValue(s, out var a)) suiteStats[s] = a = new int[8]; return a; }
        foreach (var (rom, idx) in perRom.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            string worst = idx.Select(i => outcomes[i].Verdict).OrderByDescending(Rank).First();
            var c0 = cases[idx[0]];
            romLines.Add(J(new JsonObject
            {
                ["rom"] = rom, ["sha256"] = Sha(c0.RomPath), ["suite"] = c0.Suite, ["verdict"] = worst,
                ["cases"] = new JsonArray(idx.Select(i => (JsonNode)new JsonObject { ["model"] = cases[i].Model, ["sub"] = cases[i].Sub, ["verdict"] = outcomes[i].Verdict, ["evidence"] = outcomes[i].Evidence }).ToArray()),
            }));
            var st = Stat(c0.Suite);
            st[0]++; st[1 + Rank(worst)]++;
            st[6] += idx.Count; st[7] += idx.Count(i => outcomes[i].Verdict == "pass");
        }
        foreach (var e in excluded) { Stat(e.Suite)[5]++; romLines.Add(J(new JsonObject { ["rom"] = e.Rom, ["sha256"] = Sha(e.RomPath), ["suite"] = e.Suite, ["verdict"] = "excluded", ["reason"] = e.Reason })); }
        File.WriteAllLines(Path.Combine(outDir, "roms.jsonl"), romLines);

        // identical files (same sha256) are counted once in the "unique" numbers; the headline keeps one unit per ROM file
        var bySha = perRom.GroupBy(k => Sha(cases[k.Value[0]].RomPath)).ToList();
        int uniqueIn = bySha.Count, uniquePass = bySha.Count(g => g.All(k => k.Value.All(i => outcomes[i].Verdict == "pass")));
        var dupNames = bySha.Where(g => g.Count() > 1).Select(g => string.Join(" = ", g.Select(k => k.Key).OrderBy(x => x, StringComparer.Ordinal))).OrderBy(x => x, StringComparer.Ordinal).ToList();

        var tot = new int[8];
        var sj = new JsonObject();
        var md = new StringBuilder();
        md.AppendLine("| suite | ROM files | excluded by rule | in (N) | pass | fail | timeout | crash | cases | cases pass |");
        md.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var (s, a) in suiteStats)
        {
            for (int i = 0; i < 8; i++) tot[i] += a[i];
            sj[s] = new JsonObject { ["rom_files"] = a[0] + a[5], ["excluded"] = a[5], ["in"] = a[0], ["pass"] = a[1], ["fail"] = a[2], ["timeout"] = a[3], ["crash"] = a[4], ["cases"] = a[6], ["cases_pass"] = a[7] };
            md.AppendLine($"| {s} | {a[0] + a[5]} | {a[5]} | {a[0]} | {a[1]} | {a[2]} | {a[3]} | {a[4]} | {a[6]} | {a[7]} |");
        }
        md.AppendLine($"| **total** | {tot[0] + tot[5] + unclaimed.Count} | {tot[5] + unclaimed.Count} | {tot[0]} | {tot[1]} | {tot[2]} | {tot[3]} | {tot[4]} | {tot[6]} | {tot[7]} |");
        var summary = new JsonObject
        {
            ["roms_root"] = root, ["rom_files"] = tot[0] + tot[5] + unclaimed.Count, ["denominator"] = tot[0], ["pass"] = tot[1], ["fail"] = tot[2], ["timeout"] = tot[3], ["crash"] = tot[4],
            ["excluded"] = tot[5] + unclaimed.Count, ["unclaimed"] = unclaimed.Count, ["cases"] = tot[6], ["cases_pass"] = tot[7],
            ["unique_files"] = uniqueIn, ["unique_pass"] = uniquePass, ["identical_files"] = new JsonArray(dupNames.Select(d => (JsonNode)d).ToArray()),
            ["controls"] = controlLines.Count, ["controls_ok"] = controlsOk, ["seconds"] = Math.Round(sw.Elapsed.TotalSeconds, 1), ["jobs"] = jobs, ["suites"] = sj,
        };
        File.WriteAllText(Path.Combine(outDir, "summary.json"), summary.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.WriteAllText(Path.Combine(outDir, "summary.md"), md.ToString());
        Console.WriteLine(md.ToString());
        Console.WriteLine($"PASS {tot[1]} of {tot[0]} ROMs in the denominator ({tot[5] + unclaimed.Count} of {tot[0] + tot[5] + unclaimed.Count} files excluded by rule); controls {(controlsOk ? "ok" : "WRONG")} ({controlLines.Count})");
        Console.WriteLine($"identical files counted once: PASS {uniquePass} of {uniqueIn} ({dupNames.Count} groups of files with the same sha256)");
        return controlsOk ? 0 : 3;
    }

    private static string J(JsonObject o) => o.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static Case With(Case c, Action<Case> change)
    {
        var m = new Case
        {
            Rom = c.Rom, Suite = c.Suite, Model = c.Model, Sub = c.Sub, Detector = c.Detector, RomPath = c.RomPath, Exit = c.Exit, Frames = c.Frames, Opcode = c.Opcode,
            Audio = c.Audio, Strict = c.Strict, GambatteColours = c.GambatteColours, ImageFallback = c.ImageFallback, Hex = c.Hex, Ref = c.Ref, Input = c.Input, RomBytes = c.RomBytes,
        };
        change(m);
        return m;
    }

    private static string Expect(Case c) =>
        c.Hex != null ? "screen hex " + c.Hex : c.Audio >= 0 ? "audio " + c.Audio :
        c.Detector == "fib" ? $"Fibonacci registers at opcode ${c.Opcode:X2}" : c.Detector == "ff82" ? "$FF82 = $01" :
        c.Detector == "blargg" ? "'Passed' (serial / $A000)" + (c.ImageFallback && c.Ref != null ? " or picture " + Path.GetFileName(c.Ref) : "") :
        c.Ref != null ? "picture " + Path.GetFileName(c.Ref) : "?";

    // =========================================================================================== rules -> cases
    private static readonly Regex MooneyeTag = new(@"^(?:dmg[0ABC]*|mgb|sgb2|sgb|cgb[0A-E]*|agb|ags|G|S|C|A)+$", RegexOptions.Compiled);
    private static readonly Regex MooneyeTok = new(@"dmg[0ABC]*|mgb|sgb2|sgb|cgb[0A-E]*|agb|ags|G|S|C|A", RegexOptions.Compiled);

    /// <summary>False when no suite claims the path.</summary>
    private static bool Classify(string rel, List<Case> cases, List<Excluded> excluded)
    {
        string dmgRev = rules["emulated_models"]!["dmg"]!["revision_target"]!.GetValue<string>();
        string cgbRev = rules["emulated_models"]!["cgb"]!["revision_target"]!.GetValue<string>();
        foreach (var suite in rules["suites"]!.AsArray())
        {
            string sroot = suite!["root"]!.GetValue<string>() + "/";
            if (!rel.StartsWith(sroot, StringComparison.Ordinal)) continue;
            string id = suite["id"]!.GetValue<string>();
            string sub = rel[sroot.Length..];
            string full = Path.Combine(root, rel);
            string stem = Path.GetFileNameWithoutExtension(rel);
            foreach (var rule in suite["rules"]!.AsArray())
            {
                if (!Regex.IsMatch(sub, rule!["match"]!.GetValue<string>())) continue;
                string? excl = rule["exclude"]?.GetValue<string>();
                if (rule["detector"] == null) { excluded.Add(new Excluded(rel, id, excl ?? "excluded", full)); return true; }
                if (rule["exclude_unless_bytes"] is JsonArray needles)
                {
                    byte[] data = File.ReadAllBytes(full);
                    if (!needles.Any(n => data.AsSpan().IndexOf(Convert.FromHexString(n!.GetValue<string>())) >= 0)) { excluded.Add(new Excluded(rel, id, excl!, full)); return true; }
                }
                string detector = rule["detector"]!.GetValue<string>();
                int frames = rule["frames"]?.GetValue<int>() ?? (int)((rule["seconds"]?.GetValue<double>() ?? 10) * 60);
                Case New(string model, string subName = "") => new()
                {
                    Rom = rel, Suite = id, Model = model, Sub = subName, Detector = detector, RomPath = full, Frames = frames,
                    Exit = rule["exit"]?.GetValue<string>() ?? "frames", Opcode = Convert.ToInt32(rule["opcode"]?.GetValue<string>() ?? "40", 16),
                    Strict = rule["strict"]?.GetValue<bool>() ?? false, ImageFallback = rule["image_fallback"]?.GetValue<bool>() ?? false,
                    Input = ParseInput(rule["input"]),
                };
                var made = new List<Case>();
                string why = excl ?? "no emulated model applies";

                if (rule["subtests"] is JsonArray subs)
                {
                    foreach (var m in rule["models"]!.AsArray())
                        foreach (var st in subs)
                        {
                            var c = New(m!.GetValue<string>(), st!["name"]!.GetValue<string>());
                            c.Frames = st["frames"]!.GetValue<int>(); c.Input = ParseInput(st["input"]);
                            c.Ref = Path.Combine(Path.GetDirectoryName(full)!, st["ref"]!.GetValue<string>().Replace("{model}", c.Model));
                            if (File.Exists(c.Ref)) made.Add(c);
                        }
                }
                else if (rule["models"] is JsonArray fixedModels)
                {
                    var refs = detector == "image" || rule["image_fallback"] != null ? FindRefs(full, rule) : new();
                    foreach (var m in fixedModels) { var c = New(m!.GetValue<string>()); refs.TryGetValue(c.Model, out c.Ref); made.Add(c); }
                }
                else switch (rule["models"]!.GetValue<string>())
                {
                    case "refs":
                        foreach (var (model, png) in FindRefs(full, rule).OrderBy(k => k.Key == "dmg" ? 0 : 1)) { var c = New(model); c.Ref = png; made.Add(c); }
                        if (made.Count == 0 && excl == null) why = "no reference picture for an emulated model in the collection";
                        break;
                    case "mooneye":
                    {
                        int dash = stem.LastIndexOf('-');
                        string tag = dash >= 0 && MooneyeTag.IsMatch(stem[(dash + 1)..]) ? stem[(dash + 1)..] : "";
                        bool dmg = tag == "", cgb = tag == "";
                        foreach (Match t in MooneyeTok.Matches(tag))
                        {
                            string v = t.Value;
                            if (v == "G" || v.StartsWith("dmg") && (v.Length == 3 || v[3..].Contains(dmgRev))) dmg = true;
                            if (v == "C" || v.StartsWith("cgb") && (v.Length == 3 || v[3..].Contains(cgbRev))) cgb = true;
                        }
                        if (dmg) made.Add(New("dmg"));
                        if (cgb) made.Add(New("cgb"));
                        why = $"model tag '-{tag}' names no emulated model (emulated: DMG rev {dmgRev}, CGB rev {cgbRev})";
                        break;
                    }
                    case "samesuite":
                    {
                        var m = Regex.Match(stem, @"-(cgb[0A-E]+|A)$");
                        if (!m.Success) { var c = New("cgb"); c.RevSensitive = sub.StartsWith("apu/"); made.Add(c); }
                        else if (m.Groups[1].Value.StartsWith("cgb") && m.Groups[1].Value[3..].Contains(cgbRev)) made.Add(New("cgb"));
                        why = $"model tag '{m.Value}' names no emulated model (emulated: CGB rev {cgbRev})";
                        break;
                    }
                    case "age":
                    {
                        var toks = stem.Split('-').Select(t => Regex.Match(t, @"^(dmg|cgb|ncm)([0A-E]+)$")).Where(m => m.Success).ToList();
                        if (toks.Any(t => t.Groups[1].Value == "dmg" && t.Groups[2].Value.Contains(dmgRev))) made.Add(New("dmg"));
                        if (toks.Any(t => t.Groups[1].Value != "dmg" && t.Groups[2].Value.Contains(cgbRev))) made.Add(New("cgb"));
                        why = toks.Count == 0 ? "no model tag in the file name" : $"model tags name no emulated model (emulated: DMG rev {dmgRev}, CGB rev {cgbRev})";
                        break;
                    }
                    case "gambatte":
                    {
                        string dir = Path.GetDirectoryName(full)!;
                        foreach (string model in new[] { "dmg", "cgb" })
                        {
                            string me = model == "dmg" ? "dmg08" : "cgb04c";
                            // hex digits in either case: three disable_display_regs ROMs carry lower-case digits in their names
                            var m = Regex.Match(stem, @"dmg08_cgb04c_out(audio[01]|[0-9A-Fa-f]+)");
                            if (!m.Success) m = Regex.Match(stem, me + @"_out(audio[01]|[0-9A-Fa-f]+)");
                            var c = New(model);
                            c.Frames = 15; c.GambatteColours = true;
                            if (m.Success)
                            {
                                string v = m.Groups[1].Value;
                                if (v.StartsWith("audio")) c.Audio = v[5] - '0'; else c.Hex = v.ToUpperInvariant();
                                made.Add(c);
                                continue;
                            }
                            foreach (string suffix in new[] { "_dmg08_cgb04c.png", "_" + me + ".png" })
                            {
                                string png = Path.Combine(dir, stem + suffix);
                                if (File.Exists(png)) { c.Ref = png; made.Add(c); break; }
                            }
                        }
                        break;
                    }
                    default: throw new InvalidDataException("unknown models scheme in rules.json: " + rule["models"]);
                }

                if (made.Count == 0) excluded.Add(new Excluded(rel, id, why, full));
                else cases.AddRange(made);
                return true;
            }
            excluded.Add(new Excluded(rel, id, "no rule of the suite matches this file", full));
            return true;
        }
        return false;
    }

    private static List<(int, int, GbButtons)> ParseInput(JsonNode? n)
    {
        var l = new List<(int, int, GbButtons)>();
        if (n is JsonArray a)
            foreach (var e in a) l.Add((e![0]!.GetValue<int>(), e[1]!.GetValue<int>(), Enum.Parse<GbButtons>(e[2]!.GetValue<string>())));
        return l;
    }

    /// <summary>Reference pictures beside a ROM: files named &lt;rom stem&gt;&lt;model suffix&gt;.png ('-' and '_' are the same in the stem).</summary>
    private static Dictionary<string, string> FindRefs(string romPath, JsonNode rule)
    {
        var found = new Dictionary<string, string>();
        string dir = Path.GetDirectoryName(romPath)!, stem = Path.GetFileNameWithoutExtension(romPath);
        string Norm(string s) => s.Replace('-', '_');
        var patterns = (rule["refs"] ?? rules["std_refs"])!.AsArray();
        string[] plain = rule["plain_ref_models"] is JsonArray p ? p.Select(x => x!.GetValue<string>()).ToArray() : Array.Empty<string>();
        foreach (string png in Directory.EnumerateFiles(dir, "*.png").OrderBy(x => x, StringComparer.Ordinal))
        {
            string ps = Path.GetFileNameWithoutExtension(png);
            if (!Norm(ps).StartsWith(Norm(stem), StringComparison.Ordinal)) continue;
            string rem = ps[stem.Length..];
            if (rem == "") { foreach (string m in plain) found.TryAdd(m, png); continue; }
            foreach (var pat in patterns)
            {
                if (!Regex.IsMatch(rem, "^(?:" + pat!["re"]!.GetValue<string>() + ")$")) continue;
                foreach (var m in pat["models"]!.AsArray()) found.TryAdd(m!.GetValue<string>(), png);
                break;
            }
        }
        return found;
    }

    // =========================================================================================== running one case
    /// <summary>Counts the base-clock T-cycles the board hands the sound chip: the emulated time, whatever the LCD or the CPU speed is doing.</summary>
    private sealed class CountingApu(APU_GB inner) : IGbApu
    {
        public readonly APU_GB Inner = inner;
        public long T;
        public string CoreName => Inner.CoreName;
        public void ResetPostBoot() => Inner.ResetPostBoot();
        public void Tick(int tCycles) { T += tCycles; Inner.Tick(tCycles); }
        public void FrameSequencerStep() => Inner.FrameSequencerStep();
        public void FrameSequencerRise() => Inner.FrameSequencerRise();
        public void DivLevel(bool high) => Inner.DivLevel(high);
        public byte ReadRegister(int reg) => Inner.ReadRegister(reg);
        public void WriteRegister(int reg, byte v) => Inner.WriteRegister(reg, v);
        public byte ReadPcm(int reg) => Inner.ReadPcm(reg);
        public int SampleRate => Inner.SampleRate;
        public int ReadSamples(short[] buffer) => Inner.ReadSamples(buffer);
        public void SaveState(BinaryWriter w) => Inner.SaveState(w);
        public void LoadState(BinaryReader r) => Inner.LoadState(r);
    }

    private const long FrameClocks = 70224;

    private static Outcome Run(Case c)
    {
        byte[] rom = c.RomBytes ?? File.ReadAllBytes(c.RomPath);
        var model = c.Model == "cgb" ? GbModel.Cgb : GbModel.Dmg;
        CountingApu apu = null!;
        var board = new BOARD_GB(GbCartridge.Load(rom), model, m => apu = new CountingApu(new APU_GB(m)));
        int frame = 0;

        void Frame()
        {
            GbButtons b = 0;
            foreach (var (from, to, btn) in c.Input) if (frame >= from && frame < to) b |= btn;
            if (b != board.Buttons)
            {
                // A pad change lands on a different scanline every time, as a thumb does (tellinglys fails a pad that always changes on the same line).
                int line = (frame * 53 + 29) % PPU_GB.Height;
                long f0 = board.FrameCount;
                for (int guard = 0; board.Ppu.LY != line && board.FrameCount == f0 && guard < 200_000; guard++) board.StepInstruction();
                board.Buttons = b; board.UpdateJoypadIrq();
                if (board.FrameCount != f0) { frame++; return; }
            }
            board.RunFrame();
            frame++;
        }

        switch (c.Detector)
        {
            case "gambatte":
            {
                // The suite's runner: exactly 15 frames of clocks from the post-boot state; the sound verdict looks at the last frame's samples.
                var buf = new short[16384];
                var last = new List<short>();
                bool inLast = false;
                long steps = 0;
                while (apu.T < 15 * FrameClocks)
                {
                    board.StepInstruction();
                    if (!inLast && apu.T >= 14 * FrameClocks) { while (apu.ReadSamples(buf) > 0) { } inLast = true; }
                    else if ((++steps & 0x3FF) == 0) { int n; while ((n = apu.ReadSamples(buf)) > 0) if (inLast) last.AddRange(buf.AsSpan(0, n)); }
                    if (steps > 40_000_000) return new Outcome("crash", "the emulated clock stopped advancing", 0);
                }
                { int n; while ((n = apu.ReadSamples(buf)) > 0) last.AddRange(buf.AsSpan(0, n)); }
                if (c.Audio >= 0)
                {
                    // APU_GB's output went through its capacitor high-pass (out = in - cap; cap' = in - out*k), so in[n+1] - in[n] = out[n+1] - k*out[n]:
                    // the chip's own (pre-filter) output is constant exactly when that difference stays at rounding size.
                    float k = (float)typeof(APU_GB).GetField("hpFactor", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(apu.Inner)!;
                    double maxd = 0;
                    for (int i = 2; i < last.Count; i++) maxd = Math.Max(maxd, Math.Abs(last[i] - k * last[i - 2]));
                    int got = maxd > 8 ? 1 : 0;
                    return new Outcome(got == c.Audio ? "pass" : "fail", $"audio {got} (largest pre-filter step {maxd:F1} of 16-bit, {last.Count / 2} samples, threshold 8)", 15);
                }
                if (c.Hex != null)
                {
                    var unknown = new StringBuilder();
                    string got = ReadHexRow(board, model, c.Hex.Length, unknown);
                    return new Outcome(got == c.Hex ? "pass" : "fail", $"screen reads {got}" + (got == c.Hex ? "" : $", expected {c.Hex}" + (unknown.Length > 0 ? $" ('?' = not a glyph of the runner's font:{unknown})" : "")), 15);
                }
                return CompareImage(board, model, c, 15);
            }

            case "fib":
            {
                Outcome? verdict = null;
                string other = "";
                board.InstructionHook = pc =>
                {
                    if (verdict != null || board.Peek(pc) != c.Opcode) return;
                    var r = board.Cpu;
                    string regs = $"B,C,D,E,H,L = {r.B:X2},{r.C:X2},{r.D:X2},{r.E:X2},{r.H:X2},{r.L:X2}";
                    if (r.B == 3 && r.C == 5 && r.D == 8 && r.E == 13 && r.H == 21 && r.L == 34) verdict = new Outcome("pass", "Fibonacci registers", frame);
                    else if (c.Strict || c.Opcode != 0x40 || r.B == 0x42 && r.C == 0x42 && r.D == 0x42 && r.E == 0x42 && r.H == 0x42 && r.L == 0x42) verdict = new Outcome("fail", "exit opcode with " + regs, frame);
                    else other = "; exit opcode seen with " + regs;
                };
                while (verdict == null && frame < c.Frames)
                {
                    Frame();
                    if (verdict == null && board.Cpu.Locked) return new Outcome("fail", $"CPU locked up at ${board.Cpu.PC:X4} (undefined opcode) without the exit signal{other}", frame);
                }
                return verdict ?? new Outcome("timeout", $"no exit opcode ${c.Opcode:X2} in {c.Frames} frames, PC=${board.Cpu.PC:X4}{other}", frame);
            }

            case "ff82":
            {
                while (frame < c.Frames)
                {
                    Frame();
                    byte v = board.Peek(0xFF82);
                    if (v == 0x01) return new Outcome("pass", $"$FF82=01 (actual {board.Peek(0xFF80):X2}, expected {board.Peek(0xFF81):X2})", frame);
                    if (v == 0xFF) return new Outcome("fail", $"$FF82=FF (actual {board.Peek(0xFF80):X2}, expected {board.Peek(0xFF81):X2})", frame);
                }
                return new Outcome("timeout", $"$FF82={board.Peek(0xFF82):X2} after {c.Frames} frames (actual {board.Peek(0xFF80):X2}, expected {board.Peek(0xFF81):X2}), PC=${board.Cpu.PC:X4}", frame);
            }

            case "blargg":
            {
                while (frame < c.Frames)
                {
                    Frame();
                    if (board.Cpu.Locked) return new Outcome("fail", $"CPU locked up at ${board.Cpu.PC:X4}", frame);
                    if (Blargg(board, frame) is { } v) return v;
                }
                if (c.ImageFallback && c.Ref != null) return CompareImage(board, model, c, frame);
                string serial = OneLine(board.SerialOut.ToString());
                return new Outcome("timeout", "no result text in " + c.Frames + " frames: " + (serial != "" ? serial : "(no serial output)"), frame);
            }

            case "image":
            {
                if (c.Exit == "ldbb")
                {
                    bool hit = false;
                    board.InstructionHook = pc => { if (!hit && board.Peek(pc) == 0x40) hit = true; };
                    while (!hit && frame < c.Frames) Frame();
                    if (!hit) return new Outcome("timeout", $"no LD B,B in {c.Frames} frames, PC=${board.Cpu.PC:X4}", frame);
                    Frame(); Frame();   // let the picture the test announced be drawn completely
                }
                else while (frame < c.Frames) Frame();
                return CompareImage(board, model, c, frame);
            }
        }
        throw new InvalidDataException("unknown detector " + c.Detector);
    }

    private static Outcome? Blargg(BOARD_GB board, int frame)
    {
        string serial = board.SerialOut.ToString();
        if (serial.Contains("Passed")) return new Outcome("pass", "serial: " + OneLine(serial), frame);
        if (serial.Contains("Failed")) return new Outcome("fail", "serial: " + OneLine(serial), frame);
        if (board.Peek(0xA001) == 0xDE && board.Peek(0xA002) == 0xB0 && board.Peek(0xA003) == 0x61)
        {
            byte status = board.Peek(0xA000);
            if (status != 0x80)
            {
                var sb = new StringBuilder();
                for (ushort a = 0xA004; a < 0xB000; a++) { byte ch = board.Peek(a); if (ch == 0) break; sb.Append((char)ch); }
                return new Outcome(status == 0 ? "pass" : "fail", $"$A000 code {status}: {OneLine(sb.ToString())}", frame);
            }
        }
        return null;
    }

    private static string OneLine(string s)
    {
        s = string.Join(" | ", s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return s.Length <= 200 ? s : s[..200] + "...";
    }

    // ---- gambatte: the runner's 8x8 hex font (test/testrunner.cpp), one byte per row, bit 7 = left pixel, 1 = black
    private static readonly byte[][] Font =
    {
        new byte[] { 0x00, 0x7F, 0x41, 0x41, 0x41, 0x41, 0x41, 0x7F }, new byte[] { 0x00, 0x08, 0x08, 0x08, 0x08, 0x08, 0x08, 0x08 },
        new byte[] { 0x00, 0x7F, 0x01, 0x01, 0x7F, 0x40, 0x40, 0x7F }, new byte[] { 0x00, 0x7F, 0x01, 0x01, 0x3F, 0x01, 0x01, 0x7F },
        new byte[] { 0x00, 0x41, 0x41, 0x41, 0x7F, 0x01, 0x01, 0x01 }, new byte[] { 0x00, 0x7F, 0x40, 0x40, 0x7E, 0x01, 0x01, 0x7E },
        new byte[] { 0x00, 0x7F, 0x40, 0x40, 0x7F, 0x41, 0x41, 0x7F }, new byte[] { 0x00, 0x7F, 0x01, 0x02, 0x04, 0x08, 0x10, 0x10 },
        new byte[] { 0x00, 0x3E, 0x41, 0x41, 0x3E, 0x41, 0x41, 0x3E }, new byte[] { 0x00, 0x7F, 0x41, 0x41, 0x7F, 0x01, 0x01, 0x7F },
        new byte[] { 0x00, 0x08, 0x22, 0x41, 0x7F, 0x41, 0x41, 0x41 }, new byte[] { 0x00, 0x7E, 0x41, 0x41, 0x7E, 0x41, 0x41, 0x7E },
        new byte[] { 0x00, 0x3E, 0x41, 0x40, 0x40, 0x40, 0x41, 0x3E }, new byte[] { 0x00, 0x7E, 0x41, 0x41, 0x41, 0x41, 0x41, 0x7E },
        new byte[] { 0x00, 0x7F, 0x40, 0x40, 0x7F, 0x40, 0x40, 0x7F }, new byte[] { 0x00, 0x7F, 0x40, 0x40, 0x7F, 0x40, 0x40, 0x40 },
    };

    /// <summary>gambatte's CGB colour formula on a (X&lt;&lt;3 | X&gt;&gt;2) frame buffer colour, masked to the 5 bits its runner compares.</summary>
    private static uint GambatteRgb(uint argb)
    {
        int r = (int)(argb >> 19 & 31), g = (int)(argb >> 11 & 31), b = (int)(argb >> 3 & 31);
        int rr = (r * 13 + g * 2 + b) / 2, gg = (g * 3 + b) * 2, bb = (r * 3 + g * 2 + b * 11) / 2;
        return (uint)(rr << 16 | gg << 8 | bb) & 0xF8F8F8;
    }

    /// <summary>The frame as the gambatte runner sees it: 0xF8F8F8-masked colours (DMG shades are 00 / 55 / AA / FF).</summary>
    private static uint GambattePixel(BOARD_GB board, GbModel model, int i) =>
        model == GbModel.Dmg ? board.Ppu.FrameBuffer[i] & 0xF8F8F8 : GambatteRgb(board.Ppu.FrameBuffer[i]);

    private static string ReadHexRow(BOARD_GB board, GbModel model, int tiles, StringBuilder? unknown = null)
    {
        var sb = new StringBuilder();
        for (int t = 0; t < tiles; t++)
        {
            char ch = '?';
            for (int g = 0; g < 16 && ch == '?'; g++)
            {
                bool ok = true;
                for (int y = 0; y < 8 && ok; y++)
                    for (int x = 0; x < 8 && ok; x++)
                        ok = GambattePixel(board, model, y * PPU_GB.Width + t * 8 + x) == ((Font[g][y] >> (7 - x) & 1) != 0 ? 0x000000u : 0xF8F8F8u);
                if (ok) ch = "0123456789ABCDEF"[g];
            }
            sb.Append(ch);
            if (ch == '?' && unknown != null)
            {
                // a pure black-on-white tile that is no glyph: give its rows, so a wrong font table would show at once
                var rows = new byte[8];
                bool pure = true;
                for (int y = 0; y < 8; y++)
                    for (int x = 0; x < 8; x++)
                    {
                        uint px = GambattePixel(board, model, y * PPU_GB.Width + t * 8 + x);
                        if (px == 0) rows[y] |= (byte)(0x80 >> x); else if (px != 0xF8F8F8) pure = false;
                    }
                unknown.Append(pure ? $" tile{t}={Convert.ToHexString(rows)}" : $" tile{t}=colours");
            }
        }
        return sb.ToString();
    }

    private static int Shade(int r, int g, int b) => 3 - (int)Math.Round((r * 0.3 + g * 0.59 + b * 0.11) / 255.0 * 3);

    private static Outcome CompareImage(BOARD_GB board, GbModel model, Case c, int frame)
    {
        if (c.Ref == null || !File.Exists(c.Ref)) return new Outcome("crash", "reference picture missing", frame);
        var (w, h, px) = Png.Load(c.Ref);
        if (w != PPU_GB.Width || h != PPU_GB.Height) return new Outcome("crash", $"reference picture is {w}x{h}", frame);
        int bad = 0, fx = -1, fy = -1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                uint e = c.MutateRef ? ~px[i] & 0xFFFFFF : px[i];
                bool match;
                if (c.GambatteColours) match = GambattePixel(board, model, i) == (e & 0xF8F8F8);
                else if (model == GbModel.Dmg)
                {
                    int er = (int)(e >> 16 & 0xFF), eg = (int)(e >> 8 & 0xFF), eb = (int)(e & 0xFF);
                    uint g = board.Ppu.FrameBuffer[i];   // what the screen shows (grey DMG palette FF / AA / 55 / 00), compared as one of the four shades
                    match = Shade((int)(g >> 16 & 0xFF), (int)(g >> 8 & 0xFF), (int)(g & 0xFF)) == Shade(er, eg, eb);
                }
                else
                {
                    uint g = board.Ppu.FrameBuffer[i];
                    match = Math.Abs((int)(g >> 16 & 0xFF) - (int)(e >> 16 & 0xFF)) <= 8 && Math.Abs((int)(g >> 8 & 0xFF) - (int)(e >> 8 & 0xFF)) <= 8 && Math.Abs((int)(g & 0xFF) - (int)(e & 0xFF)) <= 8;
                }
                if (!match && bad++ == 0) { fx = x; fy = y; }
            }
        string name = Path.GetFileName(c.Ref);
        if (bad != 0 && shotsDir != "" && c.Control == "")
            Png.Save(Path.Combine(shotsDir, c.Rom.Replace('/', '~') + "." + c.Model + (c.Sub != "" ? "." + c.Sub : "") + ".png"), w, h, board.Ppu.FrameBuffer.Select(u => u & 0xFFFFFF).ToArray());
        return bad == 0 ? new Outcome("pass", "frame equals " + name, frame) : new Outcome("fail", $"{bad} pixels differ from {name} (first at {fx},{fy})", frame);
    }

    // =========================================================================================== planted controls
    private static byte[] Synth(bool cgb, params byte[] code)
    {
        var rom = new byte[0x8000];
        rom[0x100] = 0x00; rom[0x101] = 0xC3; rom[0x102] = 0x50; rom[0x103] = 0x01;   // NOP; JP $0150
        if (cgb) rom[0x143] = 0x80;
        code.CopyTo(rom, 0x150);
        return rom;
    }

    private static IEnumerable<Case> SyntheticControls()
    {
        byte[] Regs(byte b, byte c, byte d, byte e, byte h, byte l, byte exit) => new byte[] { 0x06, b, 0x0E, c, 0x16, d, 0x1E, e, 0x26, h, 0x2E, l, exit, 0x18, 0xFE };
        foreach (byte op in new byte[] { 0x40, 0xED })
        {
            yield return new Case { Rom = $"(built in memory) fibonacci registers, opcode ${op:X2}", Model = "dmg", Detector = "fib", Opcode = op, Strict = op == 0x40, Frames = 60, Control = "must-pass", RomBytes = Synth(false, Regs(3, 5, 8, 13, 21, 34, op)) };
            yield return new Case { Rom = $"(built in memory) $42 registers, opcode ${op:X2}", Model = "dmg", Detector = "fib", Opcode = op, Strict = op == 0x40, Frames = 60, Control = "must-fail", RomBytes = Synth(false, Regs(0x42, 0x42, 0x42, 0x42, 0x42, 0x42, op)) };
        }
        yield return new Case { Rom = "(built in memory) Fibonacci registers but one wrong (strict)", Model = "cgb", Detector = "fib", Strict = true, Frames = 60, Control = "must-fail", RomBytes = Synth(true, Regs(3, 5, 8, 13, 21, 35, 0x40)) };
        yield return new Case { Rom = "(built in memory) stores $01 to $FF82", Model = "dmg", Detector = "ff82", Frames = 30, Control = "must-pass", RomBytes = Synth(false, 0x3E, 0x01, 0xE0, 0x82, 0x18, 0xFE) };
        yield return new Case { Rom = "(built in memory) stores $FF to $FF82", Model = "dmg", Detector = "ff82", Frames = 30, Control = "must-fail", RomBytes = Synth(false, 0x3E, 0xFF, 0xE0, 0x82, 0x18, 0xFE) };
        byte[] Serial(string text)
        {
            var code = new List<byte>();
            foreach (char ch in text)
                code.AddRange(new byte[] { 0x3E, (byte)ch, 0xE0, 0x01, 0x3E, 0x81, 0xE0, 0x02, 0x01, 0x00, 0x08, 0x0B, 0x78, 0xB1, 0x20, 0xFB });   // send, then wait BC=$0800 loops
            code.AddRange(new byte[] { 0x18, 0xFE });
            return code.ToArray();
        }
        yield return new Case { Rom = "(built in memory) prints 'Passed' on the serial port", Model = "dmg", Detector = "blargg", Frames = 300, Control = "must-pass", RomBytes = Synth(false, Serial("Passed\n")) };
        yield return new Case { Rom = "(built in memory) prints 'Failed' on the serial port", Model = "dmg", Detector = "blargg", Frames = 300, Control = "must-fail", RomBytes = Synth(false, Serial("Failed\n")) };
        // blargg's other channel: signature DE B0 61 at $A001 and a status byte at $A000 in cartridge RAM (0 = passed, other = failed, $80 = running)
        byte[] A000(byte status)
        {
            var rom = Synth(false, 0x3E, 0x0A, 0xEA, 0x00, 0x00,                       // enable cartridge RAM
                0x3E, 0xDE, 0xEA, 0x01, 0xA0, 0x3E, 0xB0, 0xEA, 0x02, 0xA0, 0x3E, 0x61, 0xEA, 0x03, 0xA0,
                0xAF, 0xEA, 0x04, 0xA0, 0x3E, status, 0xEA, 0x00, 0xA0, 0x18, 0xFE);
            rom[0x147] = 0x03; rom[0x149] = 0x02;                                      // MBC1 + RAM + battery, 8 KiB
            return rom;
        }
        yield return new Case { Rom = "(built in memory) $A000 signature with status 0", Model = "dmg", Detector = "blargg", Frames = 60, Control = "must-pass", RomBytes = A000(0) };
        yield return new Case { Rom = "(built in memory) $A000 signature with status 1", Model = "dmg", Detector = "blargg", Frames = 60, Control = "must-fail", RomBytes = A000(1) };
        // A ROM that does nothing (JR -2) must end as TIMEOUT under every exit-signal detector, never as a pass.
        yield return new Case { Rom = "(built in memory) does nothing, Fibonacci detector", Model = "dmg", Detector = "fib", Frames = 60, Control = "must-timeout", RomBytes = Synth(false, 0x18, 0xFE) };
        yield return new Case { Rom = "(built in memory) does nothing, $FF82 detector", Model = "dmg", Detector = "ff82", Frames = 30, Control = "must-timeout", RomBytes = Synth(false, 0x18, 0xFE) };
        yield return new Case { Rom = "(built in memory) does nothing, blargg detector", Model = "dmg", Detector = "blargg", Frames = 60, Control = "must-timeout", RomBytes = Synth(false, 0x18, 0xFE) };
        yield return new Case { Rom = "(built in memory) does nothing, picture at LD B,B", Model = "dmg", Detector = "image", Exit = "ldbb", Frames = 60, Control = "must-timeout", RomBytes = Synth(false, 0x18, 0xFE) };
        // ... and under the gambatte hex detector it must FAIL (a blank tile is no glyph).
        yield return new Case { Rom = "(built in memory) does nothing, gambatte hex 0", Model = "dmg", Detector = "gambatte", Frames = 15, Hex = "0", GambatteColours = true, Control = "must-fail", RomBytes = Synth(false, 0x18, 0xFE) };
        // An LCD switch-on starts the picture from scratch, whatever the speed history: 400 STAT reads after it must be the same before
        // and after a detour through the other speed. Single speed: the detour switches the LCD on in double speed (the double-speed
        // calibration of PPU_GB.DsLcdOnGrid once leaked out of it). Double speed: the detour goes through single speed and back.
        byte[] LcdOnTwice(bool atDouble, byte scx)
        {
            var c = new List<byte> { 0xF3 };
            void Ldh(byte reg, byte v) => c.AddRange(new byte[] { 0x3E, v, 0xE0, reg });
            void Wait() => c.AddRange(new byte[] { 0x01, 0x00, 0x08, 0x0B, 0x78, 0xB1, 0x20, 0xFB });
            void Switch() { Ldh(0x00, 0x30); Ldh(0x4D, 1); c.AddRange(new byte[] { 0x10, 0x00 }); }
            void Sample(byte page)
            {
                Wait(); c.AddRange(new byte[] { 0x21, 0x00, page }); Ldh(0x40, 0x91);
                for (int i = 0; i < 400; i++) c.AddRange(new byte[] { 0xF0, 0x41, 0x22 });
                Ldh(0x40, 0x11);
            }
            Ldh(0xFF, 0); Ldh(0x43, scx); Ldh(0x40, 0x11);
            if (atDouble) Switch();
            Sample(0xC0);
            if (atDouble) { Switch(); Switch(); }
            else { Switch(); Ldh(0x40, 0x91); Wait(); Ldh(0x40, 0x11); Switch(); }
            Sample(0xC4);
            c.AddRange(new byte[] { 0x21, 0x00, 0xC0, 0x11, 0x00, 0xC4, 0x01, 0x90, 0x01,
                0x1A, 0xBE, 0x20, 0x16, 0x23, 0x13, 0x0B, 0x78, 0xB1, 0x20, 0xF5 });                    // compare 400 bytes; JR NZ to the second set
            c.AddRange(Regs(3, 5, 8, 13, 21, 34, 0x40)); c.AddRange(Regs(0x42, 0x42, 0x42, 0x42, 0x42, 0x42, 0x40));
            return Synth(true, c.ToArray());
        }
        foreach (bool dbl in new[] { false, true })
            foreach (byte scx in new byte[] { 0, 4 })
                yield return new Case { Rom = $"(built in memory) LCD on in {(dbl ? "double" : "single")} speed, STAT same after a speed detour, SCX {scx}", Model = "cgb", Detector = "fib", Opcode = 0x40, Strict = true, Frames = 120, Control = "must-pass", RomBytes = LcdOnTwice(dbl, scx) };
    }
}
