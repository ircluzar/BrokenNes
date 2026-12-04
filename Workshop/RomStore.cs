using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

/// <summary>
/// The local ROM store: one lookup for every test and tool that names a ROM by the path it had on the NAS.
/// <para>The store is a folder outside the repository (<c>BROKENNES_ROMSTORE</c>, default <c>C:\BrokenNes-work\romstore</c>; its README.txt
/// and REMAP.md describe it): <c>&lt;console&gt;\</c> holds the games the tests name, <c>lib\&lt;console&gt;\</c> a full mirror of each
/// 8/16-bit library, <c>user\&lt;path below T:\&gt;</c> the user's own games, <c>sms\_stable</c> the old <c>sega_roms\sms</c>, and the
/// store itself has the layout of the old <c>sega_roster</c> (<c>sms\</c>, <c>gg\</c>, <c>md\</c> with the roster names).</para>
/// <para><see cref="Map"/> gives the store's copy of a file when the store has it and the path as written when it does not: the old path
/// stays the fallback, never the only source. Same rules as <c>UAT\lib\RomStore.ps1</c>. This file is also compiled into the
/// tools\butcher-* programs (linked). ROMs are never in git.</para>
/// </summary>
internal static class RomStore
{
    // NAS library folder -> the store's console folder (longest prefixes first)
    private static readonly (string Nas, string Console)[] Libraries =
    {
        ("X:/EMULATION/Nintendo Entertainment System", "nes"),
        ("X:/EMULATION/Super Nintendo/Super Nintendo (U)", "snes"),
        ("X:/EMULATION/Super Nintendo", "snes"),
        ("X:/EMULATION/GameBoy Color", "gbc"),
        ("X:/EMULATION/GameBoy", "gb"),
        ("X:/EMULATION/Sega Master System", "sms"),
        ("X:/EMULATION/Sega Game Gear", "gg"),
        ("X:/EMULATION/Sega Genesis", "md"),
    };

    // A folder of one console's games, set by hand, wins over the store for that console's library folder (see Dir).
    // (BROKENNES_SMS_ROMS is NOT one of these: it has long meant a roster folder with sms\ and gg\ inside. See Roster.)
    private static readonly Dictionary<string, string> ConsoleVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        ["nes"] = "BROKENNES_NES_ROMS", ["snes"] = "BROKENNES_SNES_ROMS", ["gb"] = "BROKENNES_GB_ROMS", ["gbc"] = "BROKENNES_GBC_ROMS",
        ["gg"] = "BROKENNES_GG_ROMS", ["md"] = "BROKENNES_MD_ROMS",
    };

    // the NES corpus: build output of SubProjects\65-o-borked (untracked; a git worktree has none). Its games are in the store's nes\ and lib\nes\.
    private const string CorpusFolder = "SubProjects/65-o-borked/bin/Debug/net8.0/roms";
    private const string DefaultRoot = @"C:\BrokenNes-work\romstore";
    private static Dictionary<string, string>? _index;
    private static readonly object Gate = new();

    /// <summary>The store's folder, or null when there is none on this machine (every lookup then returns the path as written).</summary>
    public static string? Root
    {
        get
        {
            string r = Environment.GetEnvironmentVariable("BROKENNES_ROMSTORE") is { Length: > 0 } e ? e : DefaultRoot;
            return Directory.Exists(r) ? r.Replace('/', '\\').TrimEnd('\\') : null;
        }
    }

    /// <summary>A ROM file as a test names it -> the store's copy when there is one, else the path unchanged.</summary>
    public static string Map(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        if (Root is not { } root) return Guard(path);
        string p = path.Replace('\\', '/');
        var cands = new List<string>(4);
        foreach (var (nas, con) in Libraries)
        {
            if (p.Length > nas.Length + 1 && p.StartsWith(nas + "/", StringComparison.OrdinalIgnoreCase))
            {
                string rel = p[(nas.Length + 1)..];
                if (Environment.GetEnvironmentVariable(ConsoleVariables.GetValueOrDefault(con, "-")) is { Length: > 0 } own) cands.Add(Path.Combine(own, rel));
                cands.Add(Path.Combine(root, con, rel));
                cands.Add(Path.Combine(root, "lib", con, rel));
                break;
            }
        }
        if (After(p, CorpusFolder + "/") is { } corpus) { cands.Add(Path.Combine(root, "nes", corpus)); cands.Add(Path.Combine(root, "lib", "nes", corpus)); }
        if (After(p, "sega_roms/sms/") is { } stable) cands.Add(Path.Combine(root, "sms", "_stable", stable));
        if (After(p, "sega_roster/") is { } roster) cands.Add(Path.Combine(root, roster));
        if (p.Length > 3 && p.StartsWith("T:/", StringComparison.OrdinalIgnoreCase)) cands.Add(Path.Combine(root, "user", p[3..]));
        // BrokenDev's output folder under a local BROKENDEV_HOME (C:\BrokenDev\env\out\...): today's build there wins; when it is not built
        // here, the store's snapshot of the same output (user\BrokenDev\env\out\...)
        else if (After(p, "BrokenDev/env/out/") is { } envOut && !File.Exists(path)) cands.Add(Path.Combine(root, "user", "BrokenDev", "env", "out", envOut));
        if (Index(root).TryGetValue(p.ToLowerInvariant(), out string? ix)) cands.Add(ix);
        else if (After(p, CorpusFolder + "/") is { } tail && Index(root).TryGetValue((CorpusFolder + "/" + tail).ToLowerInvariant(), out string? ix2)) cands.Add(ix2);
        foreach (string c in cands)
        {
            string f = c.Replace('/', '\\');
            if (File.Exists(f)) return f;
        }
        return Guard(path);
    }

    /// <summary>The folder a path that the store does not hold is turned into (it never exists): <c>&lt;store&gt;\NOT-IN-LOCAL-STORE\&lt;name&gt;</c>.</summary>
    public const string MissFolder = "NOT-IN-LOCAL-STORE";
    private static readonly HashSet<string> Told = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True for a path on the NAS (X:, T:, P: or \\STORAGE): the tests may not read it.</summary>
    public static bool OnNas(string? path) =>
        path is { Length: >= 2 } && ((path[1] == ':' && "XTPxtp".IndexOf(path[0]) >= 0) || path.Replace('/', '\\').StartsWith(@"\\STORAGE\", StringComparison.OrdinalIgnoreCase));

    /// <summary>True when BROKENNES_ALLOW_NAS=1: a name the store lacks is then read from the NAS path as written (the old behaviour).</summary>
    public static bool AllowNas => Environment.GetEnvironmentVariable("BROKENNES_ALLOW_NAS") == "1";

    /// <summary>True for a path <see cref="Map"/> or <see cref="Dir"/> gave back because the store lacks the file and the path as written is on the NAS.</summary>
    public static bool IsMiss(string? path) => path != null && path.Replace('/', '\\').Contains("\\" + MissFolder + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>The reason to print for a ROM that is not there: "ROM not in local store: name" for a miss, else "not on this machine (path)".</summary>
    public static string Why(string? path) => IsMiss(path) ? $"ROM not in local store: {Path.GetFileName(path)} (BROKENNES_ALLOW_NAS=1 reads the NAS)" : $"not on this machine ({path})";

    // The NAS fallback is explicit, never silent: a path the store lacks that is on X:/T:/P: is NOT read. One line says so (once a name) and the
    // caller gets a path that does not exist, so its own "ROM not there" branch reports a skip / NOT RUN. BROKENNES_ALLOW_NAS=1 gives the path as written.
    private static string Guard(string path)
    {
        if (!OnNas(path) || AllowNas) return path;
        string name = Path.GetFileName(path.Replace('\\', '/').TrimEnd('/'));
        lock (Told) if (Told.Add(path)) Console.Error.WriteLine($"ROM not in local store: {name}   (named as {path}; skipped, the NAS is not read: BROKENNES_ALLOW_NAS=1 allows it)");
        return Path.Combine(Root ?? DefaultRoot, MissFolder, name);
    }

    /// <summary>A NAS library FOLDER -> that console's variable (BROKENNES_MD_ROMS and the like) when set, else the store's mirror of the folder
    /// (<c>lib\&lt;console&gt;</c>: every file, original names), else <c>&lt;console&gt;</c>, else unchanged. <c>sega_roster</c> -> the store,
    /// <c>sega_roms\sms</c> -> <c>sms\_stable</c>, <c>T:\x</c> -> <c>user\x</c>.</summary>
    public static string Dir(string dir)
    {
        if (string.IsNullOrEmpty(dir)) return dir;
        string p = dir.Replace('\\', '/').TrimEnd('/');
        var cands = new List<string>(3);
        string? root = Root;
        foreach (var (nas, con) in Libraries)
        {
            if (!p.Equals(nas, StringComparison.OrdinalIgnoreCase)) continue;
            if (Environment.GetEnvironmentVariable(ConsoleVariables.GetValueOrDefault(con, "-")) is { Length: > 0 } own) return own;
            if (root != null) { cands.Add(Path.Combine(root, "lib", con)); cands.Add(Path.Combine(root, con)); }
            break;
        }
        if (root != null)
        {
            if (p.EndsWith("/sega_roster", StringComparison.OrdinalIgnoreCase)) cands.Add(root);
            if (p.EndsWith("/sega_roms/sms", StringComparison.OrdinalIgnoreCase)) cands.Add(Path.Combine(root, "sms", "_stable"));
            if (p.Length > 3 && p.StartsWith("T:/", StringComparison.OrdinalIgnoreCase)) cands.Add(Path.Combine(root, "user", p[3..]));
        }
        foreach (string c in cands) if (Directory.Exists(c)) return c.Replace('/', '\\');
        return Guard(dir);
    }

    /// <summary>The NES corpus folder a tool was given: itself when it is there (a fuzz seed picks by position in it), else the store's
    /// mirror of the NES library (<c>lib\nes</c>), else unchanged.</summary>
    public static string Corpus(string dir)
    {
        if (Directory.Exists(dir) || Root is not { } root) return dir;
        foreach (string c in new[] { Path.Combine(root, "lib", "nes"), Path.Combine(root, "nes") }) if (Directory.Exists(c)) return c;
        return dir;
    }

    /// <summary>The Sega roster folder (<c>sms\</c>, <c>gg\</c>, <c>md\</c> inside, roster file names): the store itself, or null without a store.
    /// The fallback of <c>--roms</c> / BROKENNES_SMS_ROMS / BROKENNES_SEGA_ROMS.</summary>
    public static string? Roster => Root is { } r && Directory.Exists(Path.Combine(r, "sms")) ? r : null;

    // ------------------------------------------------------------------------------------------------ a ROM with its symbols
    // BrokenDev's output folder of a game (out\<project>\<rom>) -> the game's own live workspace and its build output there (the manifests'
    // build.outputs in BrokenDev\projects\<project>\project.json). A build writes the ROM and its symbol files side by side.
    private static readonly (string Out, string Workspace, string Build)[] LocalBuilds =
    {
        ("vrun-nes/vrun_game.nes", "VRUN_Nes_Dev", @"sys0\simulations\VRUN\build\vrun_game.nes"),
        ("supervrun/supervrun.sfc", "SuperVRUN_dev", @"snes-dev\supervrun\build\supervrun.sfc"),
        ("vrun-voc/vrun_voc.gbc", "VRUN_VOC_dev", @"build\vrun_voc.gbc"),
    };

    /// <summary>
    /// A game ROM together with symbol files OF THE SAME BUILD (<paramref name="exts"/>: ".mlb", ".sym", ".noi"; every one that is there).
    /// <para>1. the ROM as <see cref="Map"/> gives it, when symbol files sit beside it (the store, once the symbols are copied in; or a path
    /// given by hand). 2. else, for a BrokenDev game (<c>...\BrokenDev\env\out\&lt;project&gt;\&lt;rom&gt;</c>), the game's own build output on this
    /// machine (its live workspace: BROKENDEV_LIVE_&lt;NAME&gt;, or the folder of that name beside the repository): ROM AND symbols both from
    /// that folder, and only when they were written within <see cref="SameBuildMinutes"/> minutes of each other. 3. else the mapped ROM with
    /// NO symbols and <c>Why</c> = "symbols not in the local store": the caller reports NOT RUN, it never passes with an empty list.</para>
    /// A symbol file is never taken from another folder than its ROM's, and never from the NAS.
    /// </summary>
    public static (string Rom, List<string> Symbols, string Why) WithSymbols(string rom, params string[] exts)
    {
        string mapped = IsMiss(rom) ? rom : Map(rom);
        var beside = Beside(mapped, exts);
        if (beside.Count > 0) return (mapped, beside, "");
        string p = rom.Replace('\\', '/');
        int at = p.IndexOf("/env/out/", StringComparison.OrdinalIgnoreCase);
        string rel = at >= 0 ? p[(at + 9)..] : "";
        string note = "";
        foreach (var (o, ws, build) in LocalBuilds)
        {
            if (!rel.Equals(o, StringComparison.OrdinalIgnoreCase)) continue;
            if (LiveWorkspace(ws) is not { } w) { note = $"; no live workspace {ws} on this machine"; break; }
            string local = Path.Combine(w, build);
            var syms = File.Exists(local) ? Beside(local, exts) : new List<string>();
            if (syms.Count == 0) { note = $"; no build output with symbols in {Path.GetDirectoryName(local)}"; break; }
            DateTime t = File.GetLastWriteTimeUtc(local);
            if (syms.Find(s => Math.Abs((File.GetLastWriteTimeUtc(s) - t).TotalMinutes) > SameBuildMinutes) is { } stale)
            { note = $"; {local} and {Path.GetFileName(stale)} were not written by the same build (more than {SameBuildMinutes} minutes apart)"; break; }
            lock (Told) if (Told.Add("pair:" + local))
                Console.WriteLine($"  (ROM + symbols of one build, from the game's own build output: {local} + {string.Join(", ", syms.ConvertAll(s => Path.GetFileName(s)!))}; the store has no symbols beside {Path.GetFileName(mapped)})");
            return (local, syms, "");
        }
        return (mapped, new List<string>(), $"symbols not in the local store ({string.Join(" / ", Array.ConvertAll(exts, e => Path.GetFileName(Path.ChangeExtension(mapped, e))))} beside {mapped}){note}");
    }

    /// <summary>ROM and symbol files of one build are written together: further apart than this, the pair is refused.</summary>
    public const int SameBuildMinutes = 15;

    private static List<string> Beside(string rom, string[] exts)
    {
        var l = new List<string>();
        if (IsMiss(rom) || (OnNas(rom) && !AllowNas) || !File.Exists(rom)) return l;
        foreach (string e in exts) { string s = Path.ChangeExtension(rom, e); if (File.Exists(s)) l.Add(s); }
        return l;
    }

    // a game's live workspace, as BrokenDev\lib\Common.ps1 finds it: BROKENDEV_LIVE_<NAME>, else the folder of that name beside the repository
    // or beside one of its parents; from a git worktree, beside the main checkout too. Never on the NAS.
    private static string? LiveWorkspace(string name)
    {
        string envName = "BROKENDEV_LIVE_" + System.Text.RegularExpressions.Regex.Replace(name.ToUpperInvariant(), "[^A-Z0-9]", "_");
        if (Environment.GetEnvironmentVariable(envName) is { Length: > 0 } e) return Directory.Exists(e) && !OnNas(e) ? e : null;
        var starts = new List<string>();
        foreach (string from in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        for (var d = new DirectoryInfo(from); d != null; d = d.Parent)
        {
            string git = Path.Combine(d.FullName, ".git");
            if (File.Exists(git))
            {   // a worktree: ".git" is a file "gitdir: <main checkout>/.git/worktrees/<name>"
                try
                {
                    string line = File.ReadAllText(git).Trim();
                    int i = line.Replace('\\', '/').IndexOf("/.git/worktrees/", StringComparison.OrdinalIgnoreCase);
                    if (line.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase) && i > 7) starts.Add(line[7..i].Trim());
                }
                catch (IOException) { }
            }
            if (File.Exists(git) || Directory.Exists(git)) { starts.Add(d.FullName); break; }
        }
        foreach (string s in starts)
            for (var d = new DirectoryInfo(s).Parent; d != null; d = d.Parent)
            {
                string c = Path.Combine(d.FullName, name);
                if (Directory.Exists(c) && !OnNas(c)) return c;
            }
        return null;
    }

    private static string? After(string p, string marker)
    {
        int i = p.IndexOf("/" + marker, StringComparison.OrdinalIgnoreCase);
        if (i >= 0) return p[(i + 1 + marker.Length)..] is { Length: > 0 } rest ? rest : null;
        return p.StartsWith(marker, StringComparison.OrdinalIgnoreCase) && p.Length > marker.Length ? p[marker.Length..] : null;
    }

    // index.json: original_path / also_original[] -> store_path (entries indexed in place are not in the store: left out)
    private static Dictionary<string, string> Index(string root)
    {
        lock (Gate)
        {
            if (_index != null) return _index;
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                string f = Path.Combine(root, "index.json");
                if (File.Exists(f))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(f));
                    foreach (var e in doc.RootElement.EnumerateArray())
                    {
                        if (e.TryGetProperty("in_place", out var ip) && ip.ValueKind == JsonValueKind.True) continue;
                        if (!e.TryGetProperty("store_path", out var spE) || spE.ValueKind != JsonValueKind.String) continue;
                        // the index was written for the default location: re-root it when BROKENNES_ROMSTORE points elsewhere
                        string sp = spE.GetString()!.Replace('/', '\\');
                        if (sp.StartsWith(DefaultRoot + "\\", StringComparison.OrdinalIgnoreCase)) sp = Path.Combine(root, sp[(DefaultRoot.Length + 1)..]);
                        void Add(JsonElement n)
                        {
                            if (n.ValueKind != JsonValueKind.String) return;
                            map.TryAdd(n.GetString()!.Replace('\\', '/').ToLowerInvariant(), sp);
                        }
                        if (e.TryGetProperty("original_path", out var op)) Add(op);
                        if (e.TryGetProperty("also_original", out var ao) && ao.ValueKind == JsonValueKind.Array) foreach (var n in ao.EnumerateArray()) Add(n);
                    }
                }
            }
            catch (Exception ex) { Console.Error.WriteLine($"RomStore: index.json could not be read ({ex.Message}); only the folder rules apply"); }
            return _index = map;
        }
    }
}
