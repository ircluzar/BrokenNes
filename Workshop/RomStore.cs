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
        if (string.IsNullOrEmpty(path) || Root is not { } root) return path;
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
        if (Index(root).TryGetValue(p.ToLowerInvariant(), out string? ix)) cands.Add(ix);
        else if (After(p, CorpusFolder + "/") is { } tail && Index(root).TryGetValue((CorpusFolder + "/" + tail).ToLowerInvariant(), out string? ix2)) cands.Add(ix2);
        foreach (string c in cands)
        {
            string f = c.Replace('/', '\\');
            if (File.Exists(f)) return f;
        }
        return path;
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
        return dir;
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
