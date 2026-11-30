// P1 "zoned presets" (2026-11-29, the SNES album's FL projects): a SNES preset that plays like a SNESMOD instrument.
//
// The user's album (SNES_Album_dev, docs/drn_flp_recipe.md) is a SNES ROM whose songs SNESMOD plays: per note it picks one of several samples by key (an MT-32 program has two, a MIDINES pulse one per loop
// length), runs the IT volume envelope in software (a direct GAIN write every tick: attack, hold, decay to the sustain node while the key is down, the rest of the envelope after the note-off), scales it by
// the note's volume (the IT volume column, which the converter set from the velocity: squared for the MT-32, linear for the NES pulses, not at all for the triangle), and a MIDINES part plays one note at a
// time. A preset with NOTE version 6 carries all of that, so an FL channel holding it plays the ROM's own registers:
//
//   NOTE version 6 = u8 format (1), u8 flags (bit 0 mono: the newest held note wins), u8 velocity curve (0 linear, 1 square, 2 none), i8 VOL left, i8 VOL right (the voice volume at full velocity: SNESMOD's
//   centre pan is 63 / 64), u32 tick rate in millihertz (SNESMOD's tick: 69565 for 69.565 Hz), u8 zone count (1..32), then per zone:
//     u8 key low, u8 key high (FL keys, C5 = 60, inclusive), u8 SRCN, u32 pitch register at key 60 (above $3FFF for a sample made for low keys: the register is clamped after the note's transposition), u8 volume (1..64, SNESMOD's IT volume at full velocity), u8 node count (1..25) + nodes (u8 value 0..64,
//     u16 tick), u8 sustain node (255 none), u8 release node count (0..25) + nodes (u8 value, u16 tick from the note-off; the curve from a level of 64), u16 sample address, u16 loop address, u32 BRR length + the BRR bytes (length 0: the preset's own instrument sample, whose slot must be the SRCN)
//
// The envelope as SNESMOD plays it (measured on the album ROM's S-DSP writes: 49,216 GAIN writes, 99.9% exact, the rest 1 apart): the value at tick n is the nodes' linear interpolation, E = floor(4 x value)
// at most 255, and GAIN = ((((min(255, 4 x vol) x E) >> 8) x 255 >> 8) x 255 >> 8) >> 1 (Channel_ProcessAudio: the fadeout and the module volume at 255). Held at the sustain node's tick while the key is down;
// from the note-off the release: the release nodes (else the nodes after the sustain node), scaled to the level the note had then (what mt32it bakes into its note-length variants, which the ROM
// plays for most notes: the held curve to the note's length, then the soundfont's release from that level).
//
// A plugin made before this version keeps the block byte for byte and plays the preset's instrument sample (one zone, its plain envelope): less exact, never broken (PresetNote.Describe).
namespace BrokenNes2.Presets;

/// <summary>One key range of a zoned SNES preset: which sample, its pitch at C5, its volume and its envelope.</summary>
public sealed class SnesZone
{
    public int KeyLo, KeyHi, Srcn, RootPitch, Vol;
    public byte[] EnvY = [];
    public int[] EnvX = [];
    /// <summary>The sustain node (held while the key is down), -1 none.</summary>
    public int Sus = -1;
    /// <summary>The release from the note-off (value 0..64 from a level of 64, ticks from the note-off); empty: the envelope's nodes after the sustain node.</summary>
    public byte[] RelY = [];
    public int[] RelX = [];
    public int Origin, Loop;
    /// <summary>The sample's BRR bytes; empty: the preset's own instrument sample.</summary>
    public byte[] Brr = [];

    public int LastTick => EnvX.Length == 0 ? 0 : EnvX[^1];

    /// <summary>The envelope's value (0..64) at tick <paramref name="n"/>: linear between the nodes, the last node's value after it.</summary>
    public double Env(int n)
    {
        if (EnvX.Length == 0) return 64;
        if (n <= EnvX[0]) return EnvY[0];
        for (int i = 1; i < EnvX.Length; i++)
            if (n < EnvX[i]) return EnvY[i - 1] + (EnvY[i] - EnvY[i - 1]) * (double)(n - EnvX[i - 1]) / (EnvX[i] - EnvX[i - 1]);
        return EnvY[^1];
    }

    /// <summary>The release curve's value (0..64, from 64) <paramref name="n"/> ticks after the note-off.</summary>
    public double Rel(int n)
    {
        if (n <= RelX[0]) return RelY[0];
        for (int i = 1; i < RelX.Length; i++)
            if (n < RelX[i]) return RelY[i - 1] + (RelY[i] - RelY[i - 1]) * (double)(n - RelX[i - 1]) / (RelX[i] - RelX[i - 1]);
        return RelY[^1];
    }

    /// <summary>The GAIN register SNESMOD writes at tick <paramref name="n"/> (direct mode, 0..127).</summary>
    public int GainAt(int n) => SnesZones.Gain(Vol, Env(n));
}

public sealed class SnesZones
{
    public const int Format = 1, MaxZones = 32, MaxNodes = 25;
    public const int CurveLinear = 0, CurveSquare = 1, CurveNone = 2;
    public bool Mono;
    public int Curve;
    public int VolL = 63, VolR = 64;
    public int TickMilliHz = 69565;
    public SnesZone[] Zones = [];

    /// <summary>S-DSP samples (32 kHz) per driver tick.</summary>
    public double TickSamples => 32000.0 * 1000.0 / TickMilliHz;

    /// <summary>SNESMOD's GAIN for volume <paramref name="vol"/> (1..64) and envelope value <paramref name="env"/> (0..64).</summary>
    public static int Gain(int vol, double env)
    {
        int e = Math.Clamp((int)Math.Floor(env * 4), 0, 255);
        int y = Math.Min(255, 4 * vol);
        y = (y * e) >> 8;
        y = (y * 255) >> 8;
        y = (y * 255) >> 8;
        return y >> 1;
    }

    /// <summary>The level factor (0..1) of FL's voice volume (FPV_GetVelocity = velocity / 128) through this preset's curve.</summary>
    public double Level(double flVol)
    {
        double x = Math.Clamp(flVol * 128.0 / 127.0, 0, 1);
        return Curve switch { CurveSquare => x * x, CurveNone => 1.0, _ => x };
    }

    /// <summary>The zone index for FL key <paramref name="key"/>: the zone whose range holds it, else the nearest range.</summary>
    public int Pick(int key)
    {
        int best = 0, bd = int.MaxValue;
        for (int i = 0; i < Zones.Length; i++)
        {
            var z = Zones[i];
            if (key >= z.KeyLo && key <= z.KeyHi) return i;
            int d = key < z.KeyLo ? z.KeyLo - key : key - z.KeyHi;
            if (d < bd) { bd = d; best = i; }
        }
        return best;
    }

    public byte[] Write()
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((byte)Format); w.Write((byte)(Mono ? 1 : 0)); w.Write((byte)Curve); w.Write((sbyte)VolL); w.Write((sbyte)VolR); w.Write((uint)TickMilliHz);
        w.Write((byte)Zones.Length);
        foreach (var z in Zones)
        {
            w.Write((byte)z.KeyLo); w.Write((byte)z.KeyHi); w.Write((byte)z.Srcn); w.Write((uint)z.RootPitch); w.Write((byte)z.Vol);
            w.Write((byte)z.EnvX.Length);
            for (int i = 0; i < z.EnvX.Length; i++) { w.Write(z.EnvY[i]); w.Write((ushort)z.EnvX[i]); }
            w.Write((byte)(z.Sus < 0 ? 255 : z.Sus));
            w.Write((byte)z.RelX.Length);
            for (int i = 0; i < z.RelX.Length; i++) { w.Write(z.RelY[i]); w.Write((ushort)z.RelX[i]); }
            w.Write((ushort)z.Origin); w.Write((ushort)z.Loop);
            w.Write((uint)z.Brr.Length); w.Write(z.Brr);
        }
        return ms.ToArray();
    }

    /// <summary>Reads the block; null with the reason for anything that is not a well-formed zone list (every count and range checked).</summary>
    public static SnesZones? Read(byte[] b, out string? why)
    {
        why = null;
        try
        {
            using var r = new BinaryReader(new MemoryStream(b));
            if (r.ReadByte() != Format) { why = "an unknown zone format"; return null; }
            var zs = new SnesZones();
            int flags = r.ReadByte();
            if ((flags & ~1) != 0) { why = "unknown zone flags"; return null; }
            zs.Mono = (flags & 1) != 0;
            zs.Curve = r.ReadByte();
            if (zs.Curve > CurveNone) { why = "an unknown velocity curve"; return null; }
            zs.VolL = r.ReadSByte(); zs.VolR = r.ReadSByte();
            zs.TickMilliHz = (int)r.ReadUInt32();
            if (zs.TickMilliHz is < 1000 or > 1_000_000) { why = "a driver tick out of range"; return null; }
            int n = r.ReadByte();
            if (n is < 1 or > MaxZones) { why = "a zone count out of range"; return null; }
            zs.Zones = new SnesZone[n];
            for (int i = 0; i < n; i++)
            {
                var z = new SnesZone { KeyLo = r.ReadByte(), KeyHi = r.ReadByte(), Srcn = r.ReadByte(), RootPitch = (int)Math.Min(r.ReadUInt32(), int.MaxValue), Vol = r.ReadByte() };
                if (z.KeyLo > 127 || z.KeyHi > 127 || z.KeyLo > z.KeyHi) { why = "a key range out of order"; return null; }
                if (z.RootPitch is < 1 or > 0x3FFFFF) { why = "a pitch register out of range"; return null; }
                if (z.Vol is < 1 or > 64) { why = "a zone volume out of range"; return null; }
                int nodes = r.ReadByte();
                if (nodes is < 1 or > MaxNodes) { why = "an envelope node count out of range"; return null; }
                z.EnvY = new byte[nodes]; z.EnvX = new int[nodes];
                for (int k = 0; k < nodes; k++)
                {
                    z.EnvY[k] = r.ReadByte(); z.EnvX[k] = r.ReadUInt16();
                    if (z.EnvY[k] > 64 || (k > 0 && z.EnvX[k] <= z.EnvX[k - 1])) { why = "an envelope out of order"; return null; }
                }
                int sus = r.ReadByte();
                z.Sus = sus == 255 ? -1 : sus;
                if (z.Sus >= nodes) { why = "a sustain node outside the envelope"; return null; }
                int rel = r.ReadByte();
                if (rel > MaxNodes) { why = "a release node count out of range"; return null; }
                z.RelY = new byte[rel]; z.RelX = new int[rel];
                for (int k = 0; k < rel; k++)
                {
                    z.RelY[k] = r.ReadByte(); z.RelX[k] = r.ReadUInt16();
                    if (z.RelY[k] > 64 || (k > 0 && z.RelX[k] <= z.RelX[k - 1])) { why = "a release out of order"; return null; }
                }
                z.Origin = r.ReadUInt16(); z.Loop = r.ReadUInt16();
                uint len = r.ReadUInt32();
                if (len > 65536 || len % 9 != 0) { why = "a zone sample that is not whole BRR blocks"; return null; }
                z.Brr = r.ReadBytes((int)len);
                if (z.Brr.Length != len) { why = "a cut-short zone sample"; return null; }
                if (len > 0 && z.Origin + len > 0x10000) { why = "a zone sample outside audio RAM"; return null; }
                zs.Zones[i] = z;
            }
            if (r.BaseStream.Position != b.Length) { why = "bytes after the zones"; return null; }
            return zs;
        }
        catch (EndOfStreamException) { why = "cut short"; return null; }
    }

    /// <summary>Puts each zone's sample and directory entry into a preset's audio RAM (<paramref name="mainOrigin"/> / <paramref name="mainLength"/>: the instrument's own sample, already there).
    /// Null when it fits, else why not (a sample or entry over another one, a zone without bytes whose slot is not the instrument's).</summary>
    public string? Place(byte[] aram, int dir, int mainSlot, int mainOrigin, int mainLength)
    {
        var used = new List<(int Lo, int Hi)> { (mainOrigin, mainOrigin + mainLength), (dir + mainSlot * 4, dir + mainSlot * 4 + 4) };
        bool Overlaps(int lo, int hi) { foreach (var (a, b) in used) if (lo < b && a < hi) return true; return false; }
        var slots = new HashSet<int> { mainSlot };
        foreach (var z in Zones)
        {
            if (z.Brr.Length == 0)
            {
                if (z.Srcn != mainSlot) return $"zone {z.KeyLo}-{z.KeyHi} has no sample and its slot is not the instrument's";
                continue;
            }
            if (z.Srcn == mainSlot) return $"zone {z.KeyLo}-{z.KeyHi} brings a sample for the instrument's own slot";
            if (!slots.Add(z.Srcn)) continue;            // (two zones that share one sample: the first one placed it)
            int entry = dir + z.Srcn * 4;
            if (entry + 4 > 0x10000) return "a zone's directory entry is outside audio RAM";
            if (Overlaps(z.Origin, z.Origin + z.Brr.Length)) return $"zone {z.KeyLo}-{z.KeyHi}'s sample sits over another sample or entry";
            used.Add((z.Origin, z.Origin + z.Brr.Length));
            if (Overlaps(entry, entry + 4)) return $"zone {z.KeyLo}-{z.KeyHi}'s directory entry sits over a sample";
            used.Add((entry, entry + 4));
            Array.Copy(z.Brr, 0, aram, z.Origin, z.Brr.Length);
            aram[entry] = (byte)z.Origin; aram[entry + 1] = (byte)(z.Origin >> 8); aram[entry + 2] = (byte)z.Loop; aram[entry + 3] = (byte)(z.Loop >> 8);
        }
        return null;
    }
}
