using NesEmulator.Plugin;
using NesEmulator.Snes;

namespace BrokenNes2;

/// <summary>
/// A private S-DSP over a working copy of a <see cref="SpcSnapshot"/>: eight voices that play the game's own samples, driven by FL notes (no
/// SPC700 program runs). Each instance owns one, so instances never have to agree on timing. The DSP makes 32 kHz stereo, resampled to the host rate.
/// </summary>
internal sealed class SnesSampler
{
    private const int KonReg = 0x4C, KoffReg = 0x5C;
    private readonly SpcSnapshot snap;
    private readonly DSP_SFC dsp;
    private readonly StreamResampler left = new(), right = new();
    private readonly float[] tmpL, tmpR;
    private readonly float[] one = new float[1];
    private byte koff = 0xFF, pendingKon;
    // instrument edits (SpcSnapshot.Overlay, null for a game's own sound memory: then none of this runs): the overlay entry each DSP voice plays, and the voice masks the edits' echo / noise / pitch-modulation flags set
    private readonly int[] voiceOverlay = [-1, -1, -1, -1, -1, -1, -1, -1];
    private byte eonMask, nonMask, pmonMask;
    private readonly byte defaultEon, flgBase;     // the echo bits plain instruments use; the game's FLG (echo-write flag and noise rate)

    // a voice playing a recipe: its macro walks forward one DSP sample at a time (no allocation: the state lives in these eight objects)
    private sealed class Macro
    {
        public SpcRecipe? R;
        public int Next, BasePitch, Cents, Level, VolL, VolR;
        public long Age;
        public double Scale;
    }
    private readonly Macro[] macros = Enumerable.Range(0, 8).Select(_ => new Macro()).ToArray();
    private int macroActive;

    // a voice playing a zone of a zoned preset (NOTE version 6, Presets/PresetZones.cs): SNESMOD's software envelope, one GAIN write per driver tick, held at the sustain node while the key is down
    private sealed class ZoneVoice
    {
        public Presets.SnesZone? Z;
        public int N, LastGain, RelN;
        public bool Held;
        public double Acc, Tick, RelScale;
    }
    /// <summary>Deliberate bugs for FruityHost zones-test (0 = the real code): 1 the release starts from full level, 2 the sustain node is not held, 3 the driver tick is twice as long.</summary>
    internal static int ZoneMutant;
    private readonly ZoneVoice[] zoneVoices = Enumerable.Range(0, 8).Select(_ => new ZoneVoice()).ToArray();
    private int zoneActive;

    public SnesSampler(SpcSnapshot snapshot, int hostRate, int maxBlock = 4096)
    {
        snap = snapshot;
        var aram = (byte[])snapshot.Aram.Clone();
        dsp = new DSP_SFC(aram);
        dsp.Output = Push;
        tmpL = new float[maxBlock]; tmpR = new float[maxBlock];
        left.SetRates(32000, hostRate); right.SetRates(32000, hostRate);

        // the game's DSP state, without anything sounding: no key-on, nothing muted, no noise or pitch modulation
        for (int i = 0; i < SpcSnapshot.DspSize; i++) dsp.Write(i, snapshot.Dsp[i]);
        flgBase = (byte)(snapshot.Dsp[0x6C] & 0x3F);
        dsp.Write(0x6C, flgBase);                                      // FLG: soft reset and mute off, echo-write flag and noise rate as the game had them
        if (snapshot.Dsp[0x0C] == 0 && snapshot.Dsp[0x1C] == 0) { dsp.Write(0x0C, 0x60); dsp.Write(0x1C, 0x60); }
        dsp.Write(0x2D, 0); dsp.Write(0x3D, 0);                        // PMON, NON
        defaultEon = (byte)(snapshot.Dsp[0x4D] != 0 ? 0xFF : 0);
        eonMask = defaultEon;
        dsp.Write(0x4D, eonMask);                                      // echo on every voice if the game used it on any
        for (int v = 0; v < 8; v++) { dsp.Write(v * 16, 0); dsp.Write(v * 16 + 1, 0); }
        dsp.Write(KoffReg, 0xFF);
        dsp.Write(KonReg, 0);
    }

    private void Push(short l, short r)
    {
        one[0] = l * (1f / 32768f); left.Write(one);
        one[0] = r * (1f / 32768f); right.Write(one);
    }

    private static int PitchReg(double semitoneFromRoot) =>
        Math.Clamp((int)Math.Round(0x1000 * Math.Pow(2.0, semitoneFromRoot / 12.0)), 1, 0x3FFF);

    /// <summary>The DSP pitch register for a note: $1000 plays the sample at its own rate, at the root key (C5 = 60).</summary>
    public static int PitchFor(double cents) => PitchReg(cents / 100.0);

    /// <summary>The DSP pitch register for a note of a recipe: the pitch the game keyed the note on with is the root key (C5), and FL's pitch moves it from there.</summary>
    public static int PitchFor(double cents, int rootPitch) => Math.Clamp((int)Math.Round(rootPitch * Math.Pow(2.0, cents / 1200.0)), 1, 0x3FFF);

    /// <summary>The DSP pitch register for FL's pitch on a sample tuned by <paramref name="tuneCents"/> (an edit's or a preset's tuning): the tuning is added to the cents and the register rounded ONCE,
    /// so every register value can be reached by some note and bend (round 8: a recording's notes replay the game's pitch register exactly). With no tuning it is <see cref="PitchFor(double)"/>.</summary>
    public static int PitchForTuned(double cents, int tuneCents) => tuneCents == 0 ? PitchFor(cents) : PitchReg((cents + tuneCents) / 100.0);

    /// <summary>The register a plain note of sample <paramref name="srcn"/> plays at for FL's pitch <paramref name="cents"/> on this snapshot (its tuning, if an edit or a preset gives it one, applied as <see cref="PitchForTuned"/> does).</summary>
    public int PitchOf(int srcn, double cents)
    {
        var ov = snap.Overlay;
        int oi = ov?.IndexOf(srcn) ?? -1;
        return oi >= 0 && (ov!.At(oi).Flags & Instruments.SnesOverlay.HasTune) != 0 ? PitchForTuned(cents, ov.At(oi).Tune) : PitchFor(cents);
    }

    /// <summary>A plain note from FL's pitch in cents (what the plugin plays): the sample's tuning is applied before the register is rounded (<see cref="PitchForTuned"/>), its volume weights and flags as in <see cref="NoteOn"/>.</summary>
    public void NoteOnCents(int voice, int srcn, double cents, int volL, int volR) => NoteOnCore(voice, srcn, PitchOf(srcn, cents), volL, volR, tuned: true);

    /// <summary>A held plain note's new pitch (FL's cents) and level, as <see cref="NoteOnCents"/> plays them.</summary>
    public void UpdateCents(int voice, int srcn, double cents, int volL, int volR)
    {
        if (macros[voice].R != null) { UpdateRecipe(voice, PitchFor(cents, macros[voice].R!.Pitch), volL); return; }
        UpdateCore(voice, PitchOf(srcn, cents), volL, volR, tuned: true);
    }

    /// <summary>S-DSP samples this sampler has run (the clock of <see cref="Dsp"/>'s writes, for the round-8 replay probe).</summary>
    internal long SamplesRun { get; private set; }

    /// <summary>The sampler's own S-DSP (tests read its writes through <c>Dsp.WriteTap</c>).</summary>
    internal DSP_SFC Dsp => dsp;

    public void NoteOn(int voice, int srcn, int pitch, int volL, int volR) => NoteOnCore(voice, srcn, pitch, volL, volR, tuned: false);

    private void NoteOnCore(int voice, int srcn, int pitch, int volL, int volR, bool tuned)
    {
        EndMacro(voice);
        EndZone(voice);
        var ov = snap.Overlay;
        if (ov != null)
        {
            // the sample's edited tuning, volume weights and flags (its edited envelope comes through SpcSnapshot.TryEnvelope below)
            int oi = ov.IndexOf(srcn);
            voiceOverlay[voice] = oi;
            ApplyMix(voice, ov, oi);
            if (oi >= 0) { if (!tuned) pitch = ov.AdjustPitch(oi, pitch); volL = ov.AdjustVolume(oi, volL, false); volR = ov.AdjustVolume(oi, volR, true); }
        }
        else SetFlags(voice, false, defaultEon != 0);               // a plain note on a voice that played a recipe: the plain flags again
        int r = voice * 16;
        dsp.Write(r, (byte)Math.Clamp(volL, -128, 127));
        dsp.Write(r + 1, (byte)Math.Clamp(volR, -128, 127));
        dsp.Write(r + 2, (byte)(pitch & 0xFF));
        dsp.Write(r + 3, (byte)((pitch >> 8) & 0x3F));
        dsp.Write(r + 4, (byte)srcn);
        // the game's own envelope for this instrument when one of its voices has it, else an organ-like one (instant attack, holds until key-off)
        if (snap.TryEnvelope(srcn, out byte a1, out byte a2, out byte g)) { dsp.Write(r + 5, a1); dsp.Write(r + 6, a2); dsp.Write(r + 7, g); }
        else { dsp.Write(r + 5, 0xFF); dsp.Write(r + 6, 0xE0); dsp.Write(r + 7, 0x7F); }
        koff &= (byte)~(1 << voice);
        dsp.Write(KoffReg, koff);
        pendingKon |= (byte)(1 << voice);
    }

    /// <summary>Sets this DSP voice's bits in the echo, noise and pitch-modulation registers: the defaults (echo as the game used it, no noise, no modulation) or the sample's edited flags.</summary>
    private void ApplyMix(int voice, Instruments.SnesOverlay ov, int oi)
    {
        bool echo = snap.Dsp[0x4D] != 0, noise = false, pmod = false;
        if (oi >= 0 && (ov.At(oi).Flags & Instruments.SnesOverlay.HasMix) != 0)
        {
            byte m = ov.At(oi).Mix;
            echo = (m & Instruments.SnesOverlay.MixEcho) != 0; noise = (m & Instruments.SnesOverlay.MixNoise) != 0; pmod = (m & Instruments.SnesOverlay.MixPmod) != 0;
        }
        byte bit = (byte)(1 << voice);
        eonMask = echo ? (byte)(eonMask | bit) : (byte)(eonMask & ~bit);
        nonMask = noise ? (byte)(nonMask | bit) : (byte)(nonMask & ~bit);
        pmonMask = pmod ? (byte)(pmonMask | bit) : (byte)(pmonMask & ~bit);
        dsp.Write(0x4D, eonMask); dsp.Write(0x3D, nonMask); dsp.Write(0x2D, pmonMask);
    }

    public void Update(int voice, int pitch, int volL, int volR)
    {
        if (macros[voice].R != null) { UpdateRecipe(voice, pitch, volL); return; }
        UpdateCore(voice, pitch, volL, volR, tuned: false);
    }

    private void UpdateCore(int voice, int pitch, int volL, int volR, bool tuned)
    {
        var ov = snap.Overlay;
        if (ov != null && voiceOverlay[voice] >= 0)
        {
            int oi = voiceOverlay[voice];
            if (!tuned) pitch = ov.AdjustPitch(oi, pitch);
            volL = ov.AdjustVolume(oi, volL, false); volR = ov.AdjustVolume(oi, volR, true);
        }
        int r = voice * 16;
        dsp.Write(r, (byte)Math.Clamp(volL, -128, 127));
        dsp.Write(r + 1, (byte)Math.Clamp(volR, -128, 127));
        dsp.Write(r + 2, (byte)(pitch & 0xFF));
        dsp.Write(r + 3, (byte)((pitch >> 8) & 0x3F));
    }

    public void NoteOff(int voice)
    {
        EndMacro(voice);
        EndZone(voice);
        koff |= (byte)(1 << voice);
        dsp.Write(KoffReg, koff);
        pendingKon &= (byte)~(1 << voice);
    }

    // ---- recipes: a voice that plays what the game's driver did ----

    private void SetFlags(int voice, bool noise, bool echo)
    {
        byte bit = (byte)(1 << voice);
        byte n = (byte)(noise ? nonMask | bit : nonMask & ~bit), e = (byte)(echo ? eonMask | bit : eonMask & ~bit);
        if (n != nonMask) { nonMask = n; dsp.Write(0x3D, n); }
        if (e != eonMask) { eonMask = e; dsp.Write(0x4D, e); }
        byte pm = (byte)(pmonMask & ~bit);                         // pitch modulation needs the neighbouring voice's output: a recipe voice does not replay it
        if (pm != pmonMask) { pmonMask = pm; dsp.Write(0x2D, pm); }
    }

    private void EndMacro(int voice)
    {
        var m = macros[voice];
        if (m.R == null) return;
        m.R = null;
        macroActive--;
    }

    private void WritePitch(int voice, Macro m)
    {
        int p = (int)Math.Clamp(Math.Round(m.BasePitch * Math.Pow(2.0, m.Cents / 1200.0)), 1, 0x3FFF);
        int r = voice * 16;
        dsp.Write(r + 2, (byte)(p & 0xFF));
        dsp.Write(r + 3, (byte)((p >> 8) & 0x3F));
    }

    private void WriteVolume(int voice, Macro m)
    {
        int r = voice * 16;
        dsp.Write(r, (byte)Math.Clamp((int)Math.Round(m.VolL * m.Scale), -128, 127));
        dsp.Write(r + 1, (byte)Math.Clamp((int)Math.Round(m.VolR * m.Scale), -128, 127));
    }

    /// <summary>Starts a voice on a recipe: the key-on settings the game's driver used, then its macro, with <paramref name="pitch"/> (the register value of the FL note, the recipe's own pitch being the root key) and
    /// <paramref name="level"/> (0 to 127, FL's velocity) applied on top. The recipe's loudest moment is as loud as a plain instrument at the same level.</summary>
    public void NoteOnRecipe(int voice, SpcRecipe recipe, int pitch, int level)
    {
        EndZone(voice);
        var m = macros[voice];
        if (m.R == null) macroActive++;
        m.R = recipe; m.Next = 0; m.Age = 0; m.BasePitch = pitch; m.Cents = 0; m.Level = level;
        m.Scale = level / 127.0 * 127.0 / recipe.PeakVolume;
        m.VolL = recipe.VolL; m.VolR = recipe.VolR;
        SetFlags(voice, recipe.Non, recipe.Eon);
        if (recipe.Non) dsp.Write(0x6C, (byte)((flgBase & 0xE0) | recipe.NoiseRate));        // the noise rate is one setting for all voices: the newest noise note's
        int r = voice * 16;
        WriteVolume(voice, m);
        WritePitch(voice, m);
        dsp.Write(r + 4, (byte)recipe.Srcn);
        dsp.Write(r + 5, (byte)recipe.Adsr1); dsp.Write(r + 6, (byte)recipe.Adsr2); dsp.Write(r + 7, (byte)recipe.Gain);
        koff &= (byte)~(1 << voice);
        dsp.Write(KoffReg, koff);
        pendingKon |= (byte)(1 << voice);
    }

    private void UpdateRecipe(int voice, int pitch, int level)
    {
        var m = macros[voice];
        m.BasePitch = pitch; m.Level = level;
        m.Scale = level / 127.0 * 127.0 / m.R!.PeakVolume;
        WritePitch(voice, m);
        WriteVolume(voice, m);
    }

    /// <summary>One DSP sample's worth of macro time: the changes whose time has come are written to the voice.</summary>
    private void TickMacros()
    {
        if (macroActive == 0) return;
        for (int v = 0; v < 8; v++)
        {
            var m = macros[v];
            var r = m.R;
            if (r == null) continue;
            var ev = r.Events;
            while (m.Next < ev.Length && ev[m.Next].T <= m.Age)
            {
                var e = ev[m.Next++];
                int reg = v * 16;
                switch (e.Kind)
                {
                    case SpcEv.Pitch: m.Cents = e.Value; WritePitch(v, m); break;
                    case SpcEv.VolL: m.VolL = e.Value; WriteVolume(v, m); break;
                    case SpcEv.VolR: m.VolR = e.Value; WriteVolume(v, m); break;
                    case SpcEv.Adsr1: dsp.Write(reg + 5, (byte)e.Value); break;
                    case SpcEv.Adsr2: dsp.Write(reg + 6, (byte)e.Value); break;
                    case SpcEv.Gain: dsp.Write(reg + 7, (byte)e.Value); break;
                    case SpcEv.Srcn: dsp.Write(reg + 4, (byte)e.Value); break;
                    case SpcEv.Flags: SetFlags(v, (e.Value & 1) != 0, (e.Value & 2) != 0); break;
                }
            }
            m.Age++;
        }
    }

    // ---- zones: a voice that plays like a SNESMOD instrument ----

    private void EndZone(int voice)
    {
        var z = zoneVoices[voice];
        if (z.Z == null) return;
        z.Z = null;
        zoneActive--;
    }

    /// <summary>Starts a voice on a zone: its sample, GAIN mode with the envelope's first value, <paramref name="pitch"/> (the register) and the voice volume; then one GAIN write per driver tick
    /// (<paramref name="tickSamples"/> S-DSP samples).</summary>
    public void NoteOnZone(int voice, Presets.SnesZone zone, int pitch, int volL, int volR, double tickSamples)
    {
        EndMacro(voice);
        var z = zoneVoices[voice];
        if (z.Z == null) zoneActive++;
        z.Z = zone; z.N = 0; z.Held = true; z.Acc = 0; z.Tick = ZoneMutant == 3 ? tickSamples * 2 : tickSamples;
        SetFlags(voice, false, ZoneEcho(zone));
        int r = voice * 16;
        dsp.Write(r, (byte)Math.Clamp(volL, -128, 127));
        dsp.Write(r + 1, (byte)Math.Clamp(volR, -128, 127));
        dsp.Write(r + 2, (byte)(pitch & 0xFF));
        dsp.Write(r + 3, (byte)((pitch >> 8) & 0x3F));
        dsp.Write(r + 4, (byte)zone.Srcn);
        dsp.Write(r + 5, 0);                                        // ADSR1 bit 7 clear: the GAIN register drives the envelope, as SNESMOD does
        dsp.Write(r + 6, 0);
        z.LastGain = zone.GainAt(0);
        dsp.Write(r + 7, (byte)z.LastGain);
        koff &= (byte)~(1 << voice);
        dsp.Write(KoffReg, koff);
        pendingKon |= (byte)(1 << voice);
    }

    /// <summary>The echo flag of a zone's voice: the preset's echo as its DSP context sets it (EON non-zero: the zone voices send to the preset's echo, as an album
    /// ROM's MT-32 voices do), unless the zone's sample carries an edited mix. A zoned preset made before 2026-11-30 has EON 0 in its context: no echo, as before.</summary>
    private bool ZoneEcho(Presets.SnesZone zone)
    {
        var ov = snap.Overlay;
        int oi = ov?.IndexOf(zone.Srcn) ?? -1;
        if (oi >= 0 && (ov!.At(oi).Flags & Instruments.SnesOverlay.HasMix) != 0) return (ov.At(oi).Mix & Instruments.SnesOverlay.MixEcho) != 0;
        return defaultEon != 0;
    }

    /// <summary>A held zone note's new pitch register and voice volume.</summary>
    public void UpdateZone(int voice, int pitch, int volL, int volR)
    {
        if (zoneVoices[voice].Z == null) return;
        int r = voice * 16;
        dsp.Write(r, (byte)Math.Clamp(volL, -128, 127));
        dsp.Write(r + 1, (byte)Math.Clamp(volR, -128, 127));
        dsp.Write(r + 2, (byte)(pitch & 0xFF));
        dsp.Write(r + 3, (byte)((pitch >> 8) & 0x3F));
    }

    /// <summary>The key of a zone note went up: from the level the note has now, the level falls along the envelope's release (the nodes after the sustain node, scaled to the level at the
    /// note-off: as mt32it's note-length variants bake it, and as an SF2 / MT-32 voice releases), and the voice ends when the release has ended at 0. An envelope without a sustain node goes on
    /// as it is; one that has ended above 0 is keyed off at once.</summary>
    public void ReleaseZone(int voice)
    {
        var z = zoneVoices[voice];
        var zone = z.Z;
        if (zone == null || !z.Held) return;
        z.Held = false;
        if (zone.RelX.Length > 0)
        {
            z.RelN = 0;
            z.RelScale = ZoneMutant == 1 ? 1.0 : zone.Env(z.N) / 64.0;
            if (z.RelScale <= 0) NoteOff(voice);
            return;
        }
        if (zone.Sus >= 0)
        {
            double atSus = zone.EnvY[zone.Sus];
            z.RelN = 0;
            z.RelScale = atSus > 0 ? zone.Env(z.N) / atSus : 0;
            if (z.RelScale <= 0 || zone.Sus == zone.EnvX.Length - 1) { NoteOff(voice); return; }
            return;
        }
        if (z.N >= zone.LastTick && zone.EnvY[^1] != 0) NoteOff(voice);
    }

    /// <summary>Whether a voice still plays a zone note (held or in its release).</summary>
    public bool ZoneActive(int voice) => zoneVoices[voice].Z != null;

    /// <summary>The GAIN register a zone voice wrote last (tests).</summary>
    internal int ZoneGain(int voice) => zoneVoices[voice].LastGain;

    private void TickZones()
    {
        if (zoneActive == 0) return;
        for (int v = 0; v < 8; v++)
        {
            var z = zoneVoices[v];
            var zone = z.Z;
            if (zone == null) continue;
            z.Acc += 1;
            if (z.Acc < z.Tick) continue;
            z.Acc -= z.Tick;
            if (!z.Held && zone.RelX.Length > 0)
            {
                int rn = ++z.RelN;
                int gr = Presets.SnesZones.Gain(zone.Vol, z.RelScale * zone.Rel(rn));
                if (gr != z.LastGain) { z.LastGain = gr; dsp.Write(v * 16 + 7, (byte)gr); }
                if (rn >= zone.RelX[^1]) { if (zone.RelY[^1] == 0) { EndZone(v); koff |= (byte)(1 << v); dsp.Write(KoffReg, koff); } else NoteOff(v); }
                continue;
            }
            if (!z.Held && zone.Sus >= 0)
            {
                // the release: the nodes after the sustain node, scaled to the level at the note-off
                int rn = ++z.RelN, xs = zone.EnvX[zone.Sus];
                int gr = Presets.SnesZones.Gain(zone.Vol, z.RelScale * zone.Env(xs + rn));
                if (gr != z.LastGain) { z.LastGain = gr; dsp.Write(v * 16 + 7, (byte)gr); }
                if (xs + rn >= zone.LastTick) { if (zone.EnvY[^1] == 0) { EndZone(v); koff |= (byte)(1 << v); dsp.Write(KoffReg, koff); } else NoteOff(v); }
                continue;
            }
            int n = z.N + 1;
            if (z.Held && zone.Sus >= 0 && n > zone.EnvX[zone.Sus] && ZoneMutant != 2) n = zone.EnvX[zone.Sus];
            z.N = n;
            int g = zone.GainAt(n);
            if (g != z.LastGain) { z.LastGain = g; dsp.Write(v * 16 + 7, (byte)g); }
            if (n >= zone.LastTick && (!z.Held || zone.Sus < 0))
            {
                if (zone.EnvY[^1] == 0) { EndZone(v); koff |= (byte)(1 << v); dsp.Write(KoffReg, koff); }      // the envelope ended at 0: the voice is free (silent already)
                else if (!z.Held) NoteOff(v);
            }
        }
    }

    /// <summary>Tests (SNES instrument management, rip-test): the ENVX register (the envelope's level, 0..127) of DSP voice <paramref name="voice"/>.</summary>
    public int Envx(int voice) => dsp.Regs[(voice & 7) * 16 + 8];

    /// <summary>Makes the key-ons of this block take effect (the DSP keeps one pending key-on register).</summary>
    public void FlushKon()
    {
        if (pendingKon != 0) { dsp.Write(KonReg, pendingKon); pendingKon = 0; }
    }

    /// <summary>Fills <paramref name="dest"/> with <paramref name="frames"/> interleaved stereo frames at the host rate.</summary>
    public void Render(Span<float> dest, int frames)
    {
        FlushKon();
        while (left.Available < frames) { TickMacros(); TickZones(); dsp.RunSample(); SamplesRun++; }
        left.Read(tmpL.AsSpan(0, frames));
        right.Read(tmpR.AsSpan(0, frames));
        for (int i = 0; i < frames; i++) { dest[i * 2] = tmpL[i]; dest[i * 2 + 1] = tmpR[i]; }
    }
}
