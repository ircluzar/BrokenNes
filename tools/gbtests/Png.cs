using System.IO.Compression;

namespace GbTests;

/// <summary>Minimal PNG reader (no System.Drawing: this tool also runs on plain net10.0). Non-interlaced, 1-16 bit, every colour type. Returns 0xRRGGBB.</summary>
internal static class Png
{
    public static (int W, int H, uint[] Rgb) Load(string path)
    {
        byte[] f = File.ReadAllBytes(path);
        if (f.Length < 8 || f[0] != 0x89 || f[1] != 'P') throw new InvalidDataException("not a PNG: " + path);
        int p = 8, w = 0, h = 0, depth = 0, ctype = 0, interlace = 0;
        uint[] pal = [];
        using var idat = new MemoryStream();
        while (p + 8 <= f.Length)
        {
            int len = f[p] << 24 | f[p + 1] << 16 | f[p + 2] << 8 | f[p + 3];
            string type = System.Text.Encoding.ASCII.GetString(f, p + 4, 4);
            int d = p + 8;
            if (type == "IHDR")
            {
                w = f[d] << 24 | f[d + 1] << 16 | f[d + 2] << 8 | f[d + 3];
                h = f[d + 4] << 24 | f[d + 5] << 16 | f[d + 6] << 8 | f[d + 7];
                depth = f[d + 8]; ctype = f[d + 9]; interlace = f[d + 12];
            }
            else if (type == "PLTE")
            {
                pal = new uint[len / 3];
                for (int i = 0; i < pal.Length; i++) pal[i] = (uint)(f[d + i * 3] << 16 | f[d + i * 3 + 1] << 8 | f[d + i * 3 + 2]);
            }
            else if (type == "IDAT") idat.Write(f, d, len);
            else if (type == "IEND") break;
            p = d + len + 4;
        }
        if (interlace != 0) throw new InvalidDataException("interlaced PNG not supported: " + path);
        int channels = ctype switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => throw new InvalidDataException("colour type " + ctype) };
        int bpp = Math.Max(1, channels * depth / 8), stride = (w * channels * depth + 7) / 8;
        idat.Position = 0;
        using var z = new ZLibStream(idat, CompressionMode.Decompress);
        byte[] raw = new byte[(stride + 1) * h];
        int got = 0;
        while (got < raw.Length) { int n = z.Read(raw, got, raw.Length - got); if (n <= 0) break; got += n; }
        if (got < raw.Length) throw new InvalidDataException("short PNG data: " + path);
        byte[] cur = new byte[stride], prev = new byte[stride];
        var px = new uint[w * h];
        for (int y = 0; y < h; y++)
        {
            int o = y * (stride + 1);
            int ft = raw[o];
            for (int i = 0; i < stride; i++)
            {
                int x = raw[o + 1 + i], a = i >= bpp ? cur[i - bpp] : 0, b = prev[i], c = i >= bpp ? prev[i - bpp] : 0;
                cur[i] = (byte)(ft switch
                {
                    0 => x, 1 => x + a, 2 => x + b, 3 => x + (a + b) / 2,
                    4 => x + Paeth(a, b, c),
                    _ => throw new InvalidDataException("filter " + ft),
                });
            }
            for (int xp = 0; xp < w; xp++)
            {
                uint rgb;
                if (depth == 8 || depth == 16)
                {
                    int s = depth / 8, i = xp * channels * s;
                    rgb = ctype switch
                    {
                        0 or 4 => (uint)(cur[i] << 16 | cur[i] << 8 | cur[i]),
                        3 => pal[cur[i]],
                        _ => (uint)(cur[i] << 16 | cur[i + s] << 8 | cur[i + 2 * s]),
                    };
                }
                else
                {
                    int bit = xp * depth, v = cur[bit >> 3] >> (8 - depth - (bit & 7)) & ((1 << depth) - 1);
                    if (ctype == 3) rgb = pal[v];
                    else { int g = v * 255 / ((1 << depth) - 1); rgb = (uint)(g << 16 | g << 8 | g); }
                }
                px[y * w + xp] = rgb;
            }
            (cur, prev) = (prev, cur);
        }
        return (w, h, px);
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    /// <summary>Write 0xRRGGBB pixels as an 8-bit RGB PNG (for the --shots pictures of failing cases).</summary>
    public static void Save(string path, int w, int h, uint[] rgb)
    {
        using var fs = File.Create(path);
        fs.Write(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10 });
        void Chunk(string type, byte[] data)
        {
            byte[] t = System.Text.Encoding.ASCII.GetBytes(type);
            fs.Write(new[] { (byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length });
            fs.Write(t); fs.Write(data);
            uint crc = Crc(t, data);
            fs.Write(new[] { (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc });
        }
        Chunk("IHDR", new byte[] { (byte)(w >> 24), (byte)(w >> 16), (byte)(w >> 8), (byte)w, (byte)(h >> 24), (byte)(h >> 16), (byte)(h >> 8), (byte)h, 8, 2, 0, 0, 0 });
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            for (int y = 0; y < h; y++)
            {
                z.WriteByte(0);
                for (int x = 0; x < w; x++) { uint c = rgb[y * w + x]; z.WriteByte((byte)(c >> 16)); z.WriteByte((byte)(c >> 8)); z.WriteByte((byte)c); }
            }
        Chunk("IDAT", ms.ToArray());
        Chunk("IEND", Array.Empty<byte>());
    }

    private static readonly uint[] CrcTable = MakeCrc();
    private static uint[] MakeCrc()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++) { uint c = n; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; t[n] = c; }
        return t;
    }
    private static uint Crc(byte[] a, byte[] b)
    {
        uint c = 0xFFFFFFFF;
        foreach (byte x in a) c = CrcTable[(c ^ x) & 0xFF] ^ (c >> 8);
        foreach (byte x in b) c = CrcTable[(c ^ x) & 0xFF] ^ (c >> 8);
        return ~c;
    }
}
