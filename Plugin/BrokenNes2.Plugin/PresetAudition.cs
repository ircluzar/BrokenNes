// Round 6 (presets): "Audition" in the Presets tab. Plays the preset once, a middle C held for a second and a half and its release, on a private engine built for the purpose (the same samplers a preset is played with), mixed into the output of the instance whose editor
// asked. It touches nothing of that instance: not its game, not its chip, not its preset. The engine is built on the editor's thread; the audio thread only renders it (no allocation).
using BrokenNes2.Instruments;
using BrokenNes2.Presets;

namespace BrokenNes2;

internal sealed class PresetAudition
{
    public const double HoldSeconds = 1.5, TailSeconds = 1.0, Velocity = 0.8;
    private const int Chunk = 64;
    private const double MiddleCHz = 261.6256;

    private readonly PresetPlayable play;
    private readonly SnesSampler? snes;
    private readonly SegaSampler? sega;
    private readonly GbSampler? gb;
    private readonly NesPresetPlayer? nes;
    private readonly int instrument, first;
    private readonly long holdFrames, totalFrames;
    private readonly float[] stereo = new float[Chunk * 2], mono = new float[Chunk];
    private long frames;
    private bool started, released;

    /// <summary>The audition's engine, or null with the reason this preset cannot be auditioned.</summary>
    public static PresetAudition? Create(PresetPlayable p, int rate, out string? why)
    {
        why = p.CannotPlay;
        return why != null ? null : new PresetAudition(p, rate);
    }

    /// <summary>SNES instrument management (2026-12-03): the audition at any FL key (cents from C5). SNES plays it through the preset's tuning (the key's own note) and its zones when it has them; the other consoles move middle C.</summary>
    public static PresetAudition? CreateAt(PresetPlayable p, int rate, double keyCents, out string? why)
    {
        var a = Create(p, rate, out why);
        if (a != null) a.keyCents = keyCents;
        return a;
    }

    private double? keyCents;

    /// <summary>Layout B's Runaway tree: a game voice (a SNES <see cref="SpcRecipe"/> or a Sega <see cref="GenRecipe"/>) auditioned the way FL's notes play it, on its own engine over the frozen snapshot.</summary>
    public static PresetAudition? CreateRecipe(PresetPlayable p, int rate, object recipe, out string? why)
    {
        var a = Create(p, rate, out why);
        if (a != null) { a.spcRecipe = recipe as SpcRecipe; a.genRecipe = recipe as GenRecipe; }
        return a;
    }

    private SpcRecipe? spcRecipe;
    private GenRecipe? genRecipe;
    private int recipeSlot;

    private PresetAudition(PresetPlayable p, int rate)
    {
        play = p;
        holdFrames = (long)(HoldSeconds * rate);
        totalFrames = holdFrames + (long)(TailSeconds * rate);
        switch (p.Console)
        {
            case ConsoleId.Snes: snes = new SnesSampler(p.Snes!, rate); instrument = p.InstrumentValue; break;
            case ConsoleId.GameBoy: gb = new GbSampler(p.Gb!, rate); break;
            case ConsoleId.Nes: nes = new NesPresetPlayer(p.Instrument, rate, false, p.Captured); break;
            default:
                sega = p.Sega!.Kind switch { SegaSnapshot.KindOpn => new OpnSampler(p.Sega, rate), SegaSnapshot.KindOpll => new OpllSampler(p.Sega, rate), _ => (SegaSampler)new PsgSampler(p.Sega, rate) };
                instrument = p.Sega.Resolve(p.InstrumentValue);
                first = p.Sega.SlotBase(instrument);
                break;
        }
    }

    private void Start()
    {
        started = true;
        if (snes != null && spcRecipe != null) snes.NoteOnRecipe(0, spcRecipe, SnesSampler.PitchFor(0, spcRecipe.Pitch), (int)Math.Round(127 * Velocity));
        else if (sega != null && genRecipe != null) sega.NoteOnRecipe(recipeSlot = genRecipe.IsFm ? 0 : play.Sega!.SlotBase(play.Sega.PsgInstrument + (genRecipe.Kind == GenRecipe.KindPsgNoise ? 1 : 0)), genRecipe, MiddleCHz, Velocity);
        else if (snes != null && keyCents is { } kc && play.Zones is { } zs)
        {
            var z = zs.Zones[zs.Pick((int)Math.Round(60 + kc / 100))];
            snes.NoteOnZone(0, z, Math.Clamp((int)Math.Round(z.RootPitch * Math.Pow(2, kc / 1200)), 1, 0x3FFF), zs.VolL, zs.VolR, zs.TickSamples);
        }
        else if (snes != null && keyCents is { } kc2) snes.NoteOnCents(0, instrument, kc2, (int)Math.Round(127 * Velocity), (int)Math.Round(127 * Velocity));
        else if (snes != null) snes.NoteOn(0, instrument, SnesSampler.PitchFor(0), (int)Math.Round(127 * Velocity), (int)Math.Round(127 * Velocity));
        else if (sega != null) sega.NoteOn(first, instrument, MiddleCHz * Math.Pow(2, (keyCents ?? 0) / 1200), Velocity);
        else if (gb != null) gb.NoteOn(play.GbChannel, MiddleCHz * Math.Pow(2, (keyCents ?? 0) / 1200), (int)Math.Round(15 * Velocity), -1, play.GbNoiseShort);
    }

    private void Release()
    {
        released = true;
        if (snes != null && snes.ZoneActive(0)) snes.ReleaseZone(0);
        else if (snes != null) snes.NoteOff(0);
        else if (sega != null) sega.NoteOff(genRecipe != null ? recipeSlot : first);
        else if (gb != null) gb.NoteOff(play.GbChannel);
    }

    /// <summary>Adds the next <paramref name="length"/> frames of the audition into interleaved stereo <paramref name="dest"/>; false when it has finished.</summary>
    public unsafe bool AddTo(float* dest, int length, float gain)
    {
        for (int done = 0; done < length; done += Chunk)
        {
            if (frames >= totalFrames) return false;
            int n = Math.Min(Chunk, length - done);
            if (!started) Start();
            if (!released && frames >= holdFrames) Release();
            if (nes != null)
            {
                nes.Update(!released, frames == 0, 0);
                nes.Render(mono.AsSpan(0, n));
                for (int i = 0; i < n; i++) { stereo[i * 2] = mono[i] * (float)Velocity; stereo[i * 2 + 1] = mono[i] * (float)Velocity; }
            }
            else if (snes != null) snes.Render(stereo.AsSpan(0, n * 2), n);
            else if (gb != null) gb.Render(stereo.AsSpan(0, n * 2), n);
            else sega!.Render(stereo.AsSpan(0, n * 2), n);
            for (int i = 0; i < n * 2; i++) dest[done * 2 + i] += stereo[i] * gain;
            frames += n;
        }
        return frames < totalFrames;
    }
}
