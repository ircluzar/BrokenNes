// The frame's picture on its way out: the pixel loops between the video card and the desktop, written for speed (offthread2d, 2026-12-11).
// Measured first (X86_2DPROBE + X86_SESSIONWORK, warm frames): the plain element loops cost 2-3% of a Win98 game's frame per full copy, more than
// the S3's drawing engine, the sound card's mixing or the AdLib. They are copies, so they are made cheap where they are instead of moved to a thread.
// X86_PICFAST=1 turns the fast loops on; 0 keeps the old ones. The pixels are the same either way.
using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86;

public static class PicCopy
{
    public static readonly bool Fast = Environment.GetEnvironmentVariable("X86_PICFAST") == "1";

    /// <summary>dst[i] = 0xff000000 | src[i] for the first n pixels.</summary>
    public static void Opaque(int[] src, uint[] dst, int n)
    {
        var s = MemoryMarshal.Cast<int, uint>(src.AsSpan(0, n)); var d = dst.AsSpan(0, n);
        int v = Vector<uint>.Count, i = 0;
        ref uint s0 = ref MemoryMarshal.GetReference(s); ref uint d0 = ref MemoryMarshal.GetReference(d);
        var a = new Vector<uint>(0xff000000u);
        for (; i <= n - v; i += v) (Vector.LoadUnsafe(ref s0, (nuint)i) | a).StoreUnsafe(ref d0, (nuint)i);
        for (; i < n; i++) d[i] = 0xff000000u | s[i];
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
            Unsafe.Add(ref o, 6) = Unsafe.Add(ref p, (int)(byte)(b >> 48)); Unsafe.Add(ref o, 7) = Unsafe.Add(ref p, (int)(b >> 56));
        }
        for (; i < n; i++) dst[i] = pal[src[i]];
    }
}
