// SNES instrument management, phase I1 (docs/projects/snes-instrument-management.md, sections 3 and 7): ripping a game's instrument with what the game was heard doing with it.
// `rip-scan <rom> [frames] [pad script]`: runs a SNES game headless with the S-DSP write log on, then lists per sample (SRCN) the key-ons of the last 20 s: envelopes, pitches, and whether the driver ramps GAIN or the volume in software.
using BrokenNes2;
using NesEmulator;
using NesEmulator.Systems;

namespace BrokenNes.FruityHost;

internal static partial class RipChecks
{
    /// <summary>A SNES game run headless with the plugin's own S-DSP write log on it (the log Game.cs keeps for Instrument Runaway), and each voice's ENVX read every frame (the game's real level, for test 3).</summary>
    internal sealed class RipGame : IDisposable
    {
        public IConsoleSession S = null!;
        public NesEmulator.Snes.APU_SFC Spc = null!;
        public SpcWriteLog Log = new();
        public string Name = "", Sha1 = "";
        public int Frame;
        public Func<int, int> Pad = _ => 0;
        /// <summary>Per frame: the 32 kHz sample count after it and each voice's ENVX / OUTX register.</summary>
        public List<(long Sample, byte[] Envx)> Levels = new();

        public static RipGame? Make(string path, string? script)
        {
            var rom = ImodelGames.LoadRom(path, out string name);
            if (rom == null) return null;
            var g = new RipGame { Name = name, Sha1 = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(rom)).ToLowerInvariant(), Pad = script != null ? InjectRun.Pad(script) : _ => 0 };
            g.S = InjectRun.Create(ConsoleKind.Snes, rom, name);
            g.Spc = (NesEmulator.Snes.APU_SFC)((SnesSession)g.S).Apu;
            g.Log.Attach(g.Spc);
            return g;
        }

        public void Run(int frames, bool levels = false)
        {
            var buf = new short[1 << 16];
            for (int f = 0; f < frames; f++)
            {
                S.SetPad(0, (PadButtons)Pad(Frame));
                S.RunFrame();
                while (S.ReadSamples(buf) > 0) { }
                Frame++;
                if (levels)
                {
                    var e = new byte[8];
                    for (int v = 0; v < 8; v++) e[v] = Spc.Dsp.Regs[v * 16 + 8];
                    Levels.Add((Spc.SamplesProduced, e));
                }
            }
        }

        public SpcSnapshot Snapshot() => new(Spc.Aram, Spc.Dsp.Regs);

        public List<SpcRecipes.SpcNote> Listen(double seconds = 20) => SpcRecipes.Notes(Log, Spc.SamplesProduced, (long)(seconds * 32000), Spc.Dsp.Regs, out _, out _);

        public void Dispose() => S.Dispose();
    }

    public static int Scan(string[] args)
    {
        using var g = RipGame.Make(args[1], args.Length > 3 ? args[3] : null);
        if (g == null) { Console.WriteLine("cannot load " + args[1]); return 2; }
        int frames = args.Length > 2 ? int.Parse(args[2]) : 3600;
        g.Run(frames);
        var notes = g.Listen();
        Console.WriteLine($"{g.Name}: {frames} frames, {notes.Count} notes in the last 20 s");
        foreach (var grp in notes.GroupBy(n => n.Recipe.Srcn).OrderBy(x => x.Key))
        {
            var envs = grp.GroupBy(n => (n.Recipe.Adsr1, n.Recipe.Adsr2, n.Recipe.Gain)).OrderByDescending(x => x.Count()).Select(x => $"{x.Key.Adsr1:X2}/{x.Key.Adsr2:X2}/{x.Key.Gain:X2}x{x.Count()}");
            int gainEv = grp.Sum(n => n.Recipe.Count(SpcEv.Gain)), volEv = grp.Sum(n => n.Recipe.Count(SpcEv.VolL)), env = grp.Sum(n => n.Recipe.Count(SpcEv.Adsr1) + n.Recipe.Count(SpcEv.Adsr2));
            var p = grp.Select(n => n.Recipe.Pitch).OrderBy(x => x).ToList();
            Console.WriteLine($"  srcn {grp.Key,3}: {grp.Count(),4} notes, voices {string.Join("", grp.Select(n => n.Voice).Distinct().OrderBy(x => x))}, env {string.Join(" ", envs.Take(3))}, pitch {p[0]:X4}..{p[^1]:X4} med {p[p.Count / 2]:X4}, gain-ev {gainEv}, vol-ev {volEv}, adsr-ev {env}, len med {grp.Select(n => n.End - n.Start).OrderBy(x => x).ElementAt(grp.Count() / 2) / 32}ms");
        }
        return 0;
    }
}
