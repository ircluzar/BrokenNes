using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using Microsoft.JSInterop;

namespace BrokenNes
{
    // The cheaper Lite frame loop (2026-12-20, lane lite-lowpower; off unless switched on: ?loop=fast or localStorage bn_fastLoop=1).
    // The normal loop is one invokeMethodAsync('FrameTick') a frame: a Task, a promise, the payload serialised to JSON (the picture and sound
    // bytes go by the interop's byte-array side channel and are copied again into JS arrays). The fast loop calls one synchronous [JSExport]
    // instead: the frame is run and its picture / sound are copied into two pinned buffers the page reads in place from the wasm heap.
    // Same emulation (FrameTick's own code runs), only the crossing changes.
    public partial class Emulator
    {
        private static Emulator? fastLoopOwner;
        private static byte[] fastFb = GC.AllocateArray<byte>(512 * 480 * 4, pinned: true);
        private static float[] fastPcm = GC.AllocateArray<float>(8192, pinned: true);
        private static int fastW, fastH, fastAw, fastSr, fastSamples;

        /// <summary>Arms the fast loop on this emulator; returns 1.</summary>
        [JSInvokable] public int ArmFastLoop() { fastLoopOwner = this; return 1; }

        internal static int FastTick()
        {
            var e = fastLoopOwner;
            if (e == null) return -1;
            var p = e.FrameTick().Result;   // completes synchronously (Task.FromResult)
            int flags = 0;
            var fb = p.Framebuffer;
            if (fb != null)
            {
                if (fb.Length > fastFb.Length) fastFb = GC.AllocateArray<byte>(fb.Length, pinned: true);
                Buffer.BlockCopy(fb, 0, fastFb, 0, fb.Length);
                fastW = p.Width ?? 256; fastH = p.Height ?? 240; fastAw = p.DisplayWidth ?? fastW;
                flags |= 1;
            }
            int n = 0;
            if (p.Audio is { Length: > 0 } a) { n = a.Length; Ensure(n); Array.Copy(a, fastPcm, n); }
            else if (p.AudioBytes is { Length: >= 4 } b) { n = b.Length >> 2; Ensure(n); Buffer.BlockCopy(b, 0, fastPcm, 0, n << 2); }
            fastSamples = n; fastSr = p.SampleRate;
            if (n > 0) flags |= 2;
            return flags;
        }

        private static void Ensure(int n) { if (n > fastPcm.Length) fastPcm = GC.AllocateArray<float>(Math.Max(n, fastPcm.Length * 2), pinned: true); }

        // the frame's numbers, read by the page right after FastTick: picture address, w, h, shown width, sound address, samples, rate
        internal static unsafe int FastInfo(int i) => i switch
        {
            0 => (int)(nint)Marshal.UnsafeAddrOfPinnedArrayElement(fastFb, 0),
            1 => fastW, 2 => fastH, 3 => fastAw,
            4 => (int)(nint)Marshal.UnsafeAddrOfPinnedArrayElement(fastPcm, 0),
            5 => fastSamples, 6 => fastSr,
            _ => 0,
        };
    }

    public static partial class LiteFastLoop
    {
        [JSExport] public static int Tick() => Emulator.FastTick();
        [JSExport] public static int Info(int i) => Emulator.FastInfo(i);
    }
}
