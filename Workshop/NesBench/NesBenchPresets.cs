using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NesEmulator;

namespace BrokenNes.Workshop.NesBench;

/// <summary>
/// The NES-LAZY bench presets (tools/nesbench/presets.json, embedded in Workshop): the 7 bench ROMs and the 5 holdout ROMs of
/// C:/BrokenNes-work/cog/NES-LAZY/MODEL.md section 3, each with its sha256 and the input script that takes it into play. ROMs are named as the
/// tests name them and found through <see cref="RomStore"/> (the local store; the NAS is never read). Shared by <c>--nesbench</c> and <c>--nestwin</c>.
/// </summary>
internal sealed class NesBenchPreset
{
    public string Key = "", Set = "", Rom = "", Sha256 = "", Input = "", Note = "";
    public int Mapper, PlayFrom;
    /// <summary>Frames run from power-on before the window (warm-up + measured) starts: not timed, not hashed. The input script counts from power-on.</summary>
    public int Preroll;
    /// <summary>Probe presets: the frames a twin run of this ROM needs (0 = the caller's).</summary>
    public int TwinFrames;
}

internal static class NesBenchPresets
{
    public static int Warm = 600, Timed = 3000;
    /// <summary>A preset whose <c>rom</c> is <c>builtin:KEY</c> names a probe ROM of <see cref="NesProbeRom"/> (built in memory, no file).</summary>
    public const string Builtin = "builtin:";

    public static List<NesBenchPreset> Load(string? file)
    {
        string json;
        if (file != null) json = File.ReadAllText(file);
        else
        {
            using var s = typeof(NesBenchPresets).Assembly.GetManifestResourceStream("nesbench.presets.json") ?? throw new InvalidOperationException("presets are not embedded in this build");
            using var r = new StreamReader(s, Encoding.UTF8);
            json = r.ReadToEnd();
        }
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("warm", out var w)) Warm = w.GetInt32();
        if (root.TryGetProperty("timed", out var t)) Timed = t.GetInt32();
        var list = new List<NesBenchPreset>();
        foreach (var p in root.GetProperty("presets").EnumerateArray())
        {
            string S(string n) => p.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            int N(string n) => p.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
            list.Add(new NesBenchPreset { Key = S("key"), Set = S("set"), Rom = S("rom"), Sha256 = S("sha256"), Input = S("input"), Note = S("note"), Mapper = N("mapper"), PlayFrom = N("play_from"), Preroll = N("preroll"), TwinFrames = N("twin_frames") });
        }
        return list;
    }

    /// <summary>"all", "twelve" (bench + holdout), "bench", "holdout", "probe" or a comma list of keys -> the presets, in file order.</summary>
    public static List<NesBenchPreset> Select(List<NesBenchPreset> all, string what)
    {
        if (what.Equals("all", StringComparison.OrdinalIgnoreCase)) return all;
        if (what.Equals("twelve", StringComparison.OrdinalIgnoreCase)) return all.Where(p => p.Set is "bench" or "holdout").ToList();
        if (what.Equals("bench", StringComparison.OrdinalIgnoreCase) || what.Equals("holdout", StringComparison.OrdinalIgnoreCase) || what.Equals("probe", StringComparison.OrdinalIgnoreCase))
            return all.Where(p => p.Set.Equals(what, StringComparison.OrdinalIgnoreCase)).ToList();
        var keys = what.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var sel = new List<NesBenchPreset>();
        foreach (string k in keys) sel.Add(all.FirstOrDefault(p => p.Key.Equals(k, StringComparison.OrdinalIgnoreCase)) ?? throw new FormatException($"no preset '{k}' (have: {string.Join(", ", all.Select(p => p.Key))})"));
        return sel;
    }

    /// <summary>The preset's ROM bytes from the local store, checked against its sha256. Throws with the reason when it is not there or differs.</summary>
    public static byte[] ReadRom(NesBenchPreset p, out string path)
    {
        byte[] bytes;
        if (p.Rom.StartsWith(Builtin, StringComparison.OrdinalIgnoreCase)) { path = p.Rom; bytes = NesProbeRom.Build(p.Rom[Builtin.Length..]); }   // a probe ROM built in memory
        else
        {
            path = RomStore.Map(p.Rom);
            if (!File.Exists(path)) throw new FileNotFoundException(RomStore.Why(path));
            bytes = File.ReadAllBytes(path);
        }
        string sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (p.Sha256.Length > 0 && sha != p.Sha256.ToLowerInvariant()) throw new InvalidDataException($"sha256 of {Path.GetFileName(path)} is {sha}, the preset '{p.Key}' names {p.Sha256}");
        return bytes;
    }

    /// <summary>"head; loop FROM PERIOD: off:Buttons,..." -> the plain --romtest script for a run of <paramref name="frames"/> frames.</summary>
    public static string ExpandInput(string input, int frames)
    {
        int semi = input.IndexOf(';');
        if (semi < 0) return input;
        string head = input[..semi].Trim().Trim(',');
        string loop = input[(semi + 1)..].Trim();
        int colon = loop.IndexOf(':');
        string[] hdr = loop[..colon].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (hdr.Length != 3 || hdr[0] != "loop") throw new FormatException($"bad loop header '{loop[..colon]}' (expected: loop FROM PERIOD)");
        int from = int.Parse(hdr[1]), period = int.Parse(hdr[2]);
        if (period <= 0) throw new FormatException("loop period must be positive");
        var steps = loop[(colon + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => { int c = s.IndexOf(':'); return (off: int.Parse(s[..c]), buttons: s[(c + 1)..]); }).ToArray();
        var sb = new StringBuilder(head);
        for (int f = from; f < frames; f += period)
            foreach (var (off, buttons) in steps) { if (sb.Length > 0) sb.Append(','); sb.Append(f + off).Append(':').Append(buttons); }
        return sb.ToString();
    }

    /// <summary>A machine at power-on with the bench's cores (FIX/FIX/FIX). Throws when a core does not apply.</summary>
    public static NES NewMachine(byte[] rom, string romName, string cpu = "FIX", string ppu = "FIX", string apu = "FIX")
    {
        var nes = new NES { RomName = romName };
        nes.LoadROM(rom);
        foreach (var c in new[] { RomTestCli.ApplyCore("CPU", cpu, nes.SetCpuCore, nes.GetCpuCoreId), RomTestCli.ApplyCore("PPU", ppu, nes.SetPpuCore, nes.GetPpuCoreId), RomTestCli.ApplyCore("APU", apu, nes.SetApuCore, nes.GetApuCoreId) })
            if (!c.Applied) throw new InvalidOperationException($"{c.Kind} core {c.Requested} did not apply (effective {c.Effective})");
        return nes;
    }

    /// <summary>The scripted pad of player 1 for frame <paramref name="frame"/> (same rule as --romtest: a step holds from its frame on).</summary>
    public sealed class Pad
    {
        private readonly List<RomTestCli.InputStep> steps; private int next; private bool[] held = new bool[8];
        public Pad(string script) { steps = RomTestCli.ParseInputScript(script); }
        public bool[] For(int frame) { while (next < steps.Count && steps[next].Frame <= frame) held = (bool[])steps[next++].Held.Clone(); return held; }
    }
}
