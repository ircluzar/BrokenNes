// SNES instrument management (2026-12-03, the user's addition to the design): a preset leaves the plugin as three files the user can take anywhere.
//   <name>.bn2preset  the preset itself, byte for byte;
//   <name>.wav        the sample at its root key: a SNES sample at pitch $1000 plays at its own rate, so this is the BRR decoded exactly as the S-DSP decodes it (RecRoot.Decode), 32 kHz mono 16-bit, one pass,
//                     with a `smpl` chunk: the root as the unity note + pitch fraction, and the loop (start, end) when the sample loops. No envelope (the preset's envelope is the preset's, not the sample's);
//   <name>.brr        the raw BRR bytes as the game had them (9-byte blocks), and <name>.brr.json beside it: the loop (offset in bytes, block, sample), the root, the tuning and the envelope bytes.
// A zoned preset adds one .wav / .brr pair per zone that brings its own sample ("<name> zone N"). Pure: no UI, no dialog; the editor picks the folder and the base name.
using System.Text;
using System.Text.Json;
using BrokenNes2.Instruments;
using BrokenNes2.Record;

namespace BrokenNes2.Presets;

public static class PresetExport
{
    public const int Rate = 32000;

    /// <summary>One sample of a preset: its BRR bytes, loop offset (-1 none), the root (FL key at pitch $1000), the label for the file name.</summary>
    public sealed record SampleOut(byte[] Brr, int LoopOffset, double RootMidi, string Suffix, int Tune, int Adsr1, int Adsr2, int Gain);

    /// <summary>The samples a SNES preset holds (its own, then the zones that bring their own bytes); empty for other consoles.</summary>
    public static List<SampleOut> Samples(PresetData d)
    {
        var list = new List<SampleOut>();
        if (d.Console != ConsoleId.Snes) return list;
        var inst = InstrumentCodec.Unpack(d.Instrument, out _);
        if (inst == null || inst.Blobs.Length == 0 || inst.Blobs[0].Data.Length < 9) return list;
        int tune = inst.Get("tune.cents");
        double root = d.Root is { How: not "none" } r ? r.Midi : 60 - tune / 100.0;
        int a1 = inst.Get("env.adsr") << 7 | inst.Get("env.dr") << 4 | inst.Get("env.ar"), a2 = inst.Get("env.sl") << 5 | inst.Get("env.sr"), g = inst.Get("gain.mode") << 7 | inst.Get("gain.curve") << 5 | inst.Get("gain.rate");
        var brr = inst.Blobs[0].Data;
        list.Add(new SampleOut(brr, PresetPrint.LoopOffset(brr, inst.Origin, inst.Get("loop.addr")), root, "", tune, a1, a2, g));
        if (PresetNote.ZonesOf(d) is { } zs)
        {
            int n = 1;
            foreach (var z in zs.Zones)
            {
                if (z.Brr.Length < 9) continue;
                double zr = 60 - 12 * Math.Log2(Math.Max(1, z.RootPitch) / 4096.0);
                list.Add(new SampleOut(z.Brr, PresetPrint.LoopOffset(z.Brr, z.Origin, z.Loop), zr, $" zone {n++}", (int)Math.Round(100 * (60 - zr)), -1, -1, -1));
            }
        }
        return list;
    }

    /// <summary>The sample decoded at its root key (its own rate), one pass (the loop is in the smpl chunk).</summary>
    public static short[] Pcm(SampleOut s) => RecRoot.Decode(s.Brr, s.LoopOffset, s.Brr.Length / 9 * 16, out _);

    /// <summary>A 32 kHz mono 16-bit WAV of the sample with a smpl chunk (unity note, pitch fraction, the loop when it loops).</summary>
    public static byte[] Wav(SampleOut s)
    {
        var pcm = Pcm(s);
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        bool loop = s.LoopOffset >= 0 && !PresetMutants.On(PresetMutants.ExportLoopDropped);
        int smplLen = 36 + (loop ? 24 : 0);
        int dataLen = pcm.Length * 2;
        w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(4 + (8 + 16) + (8 + smplLen) + (8 + dataLen)); w.Write(Encoding.ASCII.GetBytes("WAVE"));
        w.Write(Encoding.ASCII.GetBytes("fmt ")); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16);
        // smpl: manufacturer, product, period (ns), unity note, pitch fraction, SMPTE format/offset, loop count, sampler data, then the loops
        double root = Math.Clamp(s.RootMidi, 0, 127);
        int unity = (int)Math.Floor(root + 1e-9);
        uint frac = (uint)Math.Clamp(Math.Round((root - unity) * 4294967296.0), 0, uint.MaxValue);
        w.Write(Encoding.ASCII.GetBytes("smpl")); w.Write(smplLen);
        w.Write(0); w.Write(0); w.Write(1_000_000_000 / Rate); w.Write(unity); w.Write(frac); w.Write(0); w.Write(0); w.Write(loop ? 1 : 0); w.Write(0);
        if (loop) { w.Write(0); w.Write(0); w.Write(s.LoopOffset / 9 * 16); w.Write(pcm.Length - 1); w.Write(0); w.Write(0); }
        w.Write(Encoding.ASCII.GetBytes("data")); w.Write(dataLen);
        foreach (var v in pcm) w.Write(v);
        return ms.ToArray();
    }

    /// <summary>The sidecar of a .brr: what the raw bytes do not say.</summary>
    public static byte[] BrrInfo(SampleOut s, PresetData d)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("format", "brokennes-brr");
            w.WriteNumber("version", 1);
            w.WriteString("preset", d.Name);
            w.WriteString("game", d.SourceGame);
            w.WriteNumber("bytes", s.Brr.Length);
            w.WriteNumber("blocks", s.Brr.Length / 9);
            w.WriteNumber("samples", s.Brr.Length / 9 * 16);
            w.WriteBoolean("loops", s.LoopOffset >= 0);
            if (s.LoopOffset >= 0) { w.WriteNumber("loopOffsetBytes", s.LoopOffset); w.WriteNumber("loopBlock", s.LoopOffset / 9); w.WriteNumber("loopSample", s.LoopOffset / 9 * 16); }
            w.WriteNumber("rateAtPitch1000", Rate);
            w.WriteNumber("rootMidi", Math.Round(s.RootMidi, 3));
            w.WriteString("rootName", RecRoot.NoteName(s.RootMidi));
            w.WriteString("rootHow", d.Root?.How ?? "tuning");
            w.WriteNumber("tuneCents", s.Tune);
            w.WriteString("pitchAtKey60", $"${Math.Clamp((int)Math.Round(4096 * Math.Pow(2, s.Tune / 1200.0)), 1, 0x3FFFFF):X4}");
            if (s.Adsr1 >= 0) { w.WriteString("adsr1", $"${s.Adsr1:X2}"); w.WriteString("adsr2", $"${s.Adsr2:X2}"); w.WriteString("gain", $"${s.Gain:X2}"); }
            w.WriteString("brrSha1", BrokenNes2.Instruments.SnesRip.Sha1Hex(s.Brr));          // (the SHA-1 of the bytes: the pin the album's "instruments" map checks, as the header's rip.brrSha1)
            w.WriteString("fingerprint", PresetPrint.Of(s.Brr, s.LoopOffset));              // (bytes + loop: the library's duplicate key)
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    /// <summary>Writes the preset's files into <paramref name="folder"/> under <paramref name="baseName"/> (made safe; a taken name gets " (2)" for the whole set). Returns the paths written, or the reason nothing was.</summary>
    public static (List<string> Files, string? Problem) WriteAll(PresetData d, byte[] presetFile, string folder, string baseName)
    {
        var files = new List<string>();
        try
        {
            Directory.CreateDirectory(folder);
            string stem = PresetStore.SafeFileName(baseName);
            var samples = Samples(d);
            string Name(string s, int n) => (n == 1 ? stem : $"{stem} ({n})") + s;
            int pick = 1;
            for (; pick < 1000; pick++)
            {
                var names = new List<string> { Name(PresetFile.Extension, pick) };
                foreach (var s in samples) { names.Add(Name(s.Suffix + ".wav", pick)); names.Add(Name(s.Suffix + ".brr", pick)); names.Add(Name(s.Suffix + ".brr.json", pick)); }
                if (!names.Any(x => File.Exists(Path.Combine(folder, x)))) break;
            }
            void Put(string name, byte[] bytes) { string path = Path.Combine(folder, name); string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N"); File.WriteAllBytes(tmp, bytes); File.Move(tmp, path, overwrite: false); files.Add(path); }
            Put(Name(PresetFile.Extension, pick), presetFile);
            foreach (var s in samples)
            {
                Put(Name(s.Suffix + ".wav", pick), Wav(s));
                Put(Name(s.Suffix + ".brr", pick), s.Brr);
                Put(Name(s.Suffix + ".brr.json", pick), BrrInfo(s, d));
            }
            return (files, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return (files, e.Message); }
    }
}
