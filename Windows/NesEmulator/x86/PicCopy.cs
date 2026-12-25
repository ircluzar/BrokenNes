// The frame's picture on its way out: the pixel loops between the video card and the desktop, written for speed (offthread2d, 2026-12-11).
// Measured first (X86_2DPROBE + X86_SESSIONWORK, warm frames): the plain element loops cost 2-3% of a Win98 game's frame per full copy, more than
// the S3's drawing engine, the sound card's mixing or the AdLib. They are copies, so they are made cheap where they are instead of moved to a thread.
// On by default since 2026-12-25; X86_PICFAST=0 restores the old loops. The pixels are the same either way.
using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86;

public static class PicCopy
{
    public static readonly bool Fast = Environment.GetEnvironmentVariable("X86_PICFAST") != "0";
    /// <summary>TEST ONLY (lane PIC200): X86_PICPLANT=N plants one error in the fast copy, to prove that the picture checks catch it. 0 = none.
    /// 1 changes nothing by design (DrawnAll means every line is marked). 6 does: before the first picture the card's frame is all zero, so the opaque guard is needed.
    /// 1 the receiver ignores DrawnAll; 2 ignores a missed picture; 3 Forget does nothing; 4 drops the last line of each drawn run; 5 ignores the
    /// 3D card; 6 copies without the opaque alpha; 7 Pal8 takes pixel 7 of each 8 from pixel 6; 8 ignores a new buffer or size;
    /// 9 (S3Trio64) the hardware cursor's lines are not marked as drawn; 10 (Vga) the 2D picture is not told that a 3D card wrote over it.</summary>
    public static readonly int Plant = int.TryParse(Environment.GetEnvironmentVariable("X86_PICPLANT"), out int pl) ? pl : 0;

    /// <summary>dst[i] = 0xff000000 | src[i] for every pixel.</summary>
    private static void Opaque(ReadOnlySpan<int> src, Span<uint> dst)
    {
        int n = src.Length; var s = MemoryMarshal.Cast<int, uint>(src); var d = dst[..n];
        int v = Vector<uint>.Count, i = 0;
        ref uint s0 = ref MemoryMarshal.GetReference(s); ref uint d0 = ref MemoryMarshal.GetReference(d);
        var a = new Vector<uint>(Plant == 6 ? 0u : 0xff000000u);
        for (; i <= n - v; i += v) (Vector.LoadUnsafe(ref s0, (nuint)i) | a).StoreUnsafe(ref d0, (nuint)i);
        for (; i < n; i++) d[i] = 0xff000000u | s[i];
    }

    /// <summary>One receiver of the card's picture (the session's own copy): while the S3 draws frame after frame into the same buffer, only the lines it
    /// drew since the last copy are copied; any other case (another path drew, a frame was missed, a new size or buffer, a state load) copies it all.</summary>
    public sealed class Receiver
    {
        private long _serial = -10; private int[]? _src; private uint[]? _dst; private int _w, _h;
        /// <summary>Counted for the checks (X86_SESSIONHASH prints them): copies of drawn lines only, copies of the whole picture, lines copied by the first kind.</summary>
        public long Partials, Fulls, PartialLines;
        /// <summary>The receiver's buffer was written by something else: the next copy is a full one.</summary>
        public void Forget() { if (Plant != 3) _serial = -10; }
        public void Copy(PcMachine m, uint[] dst, int w, int h)
        {
            var v = m.Vga; var src = v.Frame; long serial = v.RenderSerial;
            if (Plant != 0 ? PlantedPartial(m, src, dst, w, h, serial)
                : m.S3 is { } s3 && m.Voodoo == null && s3.DrawnSerial == serial && !s3.DrawnAll && s3.Drawn.Length >= h
                && _serial == serial - 1 && _src == src && _dst == dst && _w == w && _h == h)
            {
                var d = m.S3!.Drawn; Partials++;
                for (int y = 0; y < h; y++)
                {
                    if (!d[y]) continue;
                    int y0 = y; while (y < h && d[y]) y++;
                    int y1 = Plant == 4 && y - y0 > 1 ? y - 1 : y; PartialLines += y - y0;
                    Opaque(src.AsSpan(y0 * w, (y1 - y0) * w), dst.AsSpan(y0 * w, (y1 - y0) * w));
                }
            }
            else { Fulls++; Opaque(src.AsSpan(0, w * h), dst.AsSpan(0, w * h)); }
            _serial = serial; _src = src; _dst = dst; _w = w; _h = h;
        }
        /// <summary>TEST ONLY: the partial-copy test with one of its conditions left out (X86_PICPLANT 1, 2, 5, 8). Memory safety is kept: the
        /// lines copied always lie inside both buffers.</summary>
        private bool PlantedPartial(PcMachine m, int[] src, uint[] dst, int w, int h, long serial)
            => m.S3 is { } s3 && (m.Voodoo == null || Plant == 5) && s3.DrawnSerial == serial && (!s3.DrawnAll || Plant == 1) && s3.Drawn.Length >= h
               && (_serial == serial - 1 || (Plant == 2 && _serial >= 0)) && ((_src == src && _dst == dst && _w == w && _h == h) || (Plant == 8 && _dst != null))
               && src.Length >= w * h && dst.Length >= w * h;
    }

    /// <summary>dst[i] = pal[src[i]] (an 8 bpp line through its 256-entry palette).</summary>
    public static void Pal8(ReadOnlySpan<byte> src, Span<int> dst, int[] pal)
    {
        int n = src.Length, i = 0;
        if (dst.Length < n || pal.Length < 256) throw new ArgumentException("Pal8");
        ref byte s = ref MemoryMarshal.GetReference(src); ref int d = ref MemoryMarshal.GetReference(dst); ref int p = ref MemoryMarshal.GetArrayDataReference(pal);
        for (; i <= n - 8; i += 8)
        {
            ulong b = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref s, i));
            ref int o = ref Unsafe.Add(ref d, i);
            o = Unsafe.Add(ref p, (int)(byte)b); Unsafe.Add(ref o, 1) = Unsafe.Add(ref p, (int)(byte)(b >> 8));
            Unsafe.Add(ref o, 2) = Unsafe.Add(ref p, (int)(byte)(b >> 16)); Unsafe.Add(ref o, 3) = Unsafe.Add(ref p, (int)(byte)(b >> 24));
            Unsafe.Add(ref o, 4) = Unsafe.Add(ref p, (int)(byte)(b >> 32)); Unsafe.Add(ref o, 5) = Unsafe.Add(ref p, (int)(byte)(b >> 40));
            Unsafe.Add(ref o, 6) = Unsafe.Add(ref p, (int)(byte)(b >> 48)); Unsafe.Add(ref o, 7) = Unsafe.Add(ref p, Plant == 7 ? (int)(byte)(b >> 48) : (int)(b >> 56));
        }
        for (; i < n; i++) dst[i] = pal[src[i]];
    }
}
