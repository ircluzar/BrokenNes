using System;
using System.Collections.Generic;
using NesEmulator.X86;

namespace BrokenNes.Workshop.X86;

/// <summary>
/// <c>--x86pictest [--seed N] [--runs N] [--iters N] [--pichand]</c> (lane PIC200): the picture's way out of the S3 card, checked against the plain copy.
/// A machine with the S3 Trio64 whose registers and video memory are changed at random between pictures (pixels drawn, palette entries, the
/// hardware cursor's place / shape / colours, page flips, sizes, 8 / 16 / 32 bpp, text mode and back, a picture the receiver never saw, a forgotten or
/// new session buffer, a state saved and loaded); after every picture the buffer fed by <see cref="PicCopy.Receiver"/> must equal
/// 0xff000000 | Vga.Frame pixel for pixel. Every tenth picture the card's own "this line did not change" memory is checked too: the same
/// picture drawn again from nothing must be identical. Also PicCopy.Pal8 against the plain loop. Exit code 0 = all equal.
/// With X86_PICPLANT=N (test only) the exit code must be 1: that is how a planted error is shown to be caught.
/// </summary>
internal static class X86PicTestCli
{
    public static int Run(string[] args)
    {
        int seed = int.Parse(Arg(args, "--seed") ?? "1"), runs = int.Parse(Arg(args, "--runs") ?? "6"), iters = int.Parse(Arg(args, "--iters") ?? "4000");
        long bad = 0, pics = 0, partial = 0, full = 0, lines = 0, redrawBad = 0, redraws = 0, notOpaque = 0;
        var ops = new SortedDictionary<string, int>();
        for (int r = 0; r < runs; r++) One(seed + r, iters, ops, ref bad, ref pics, ref partial, ref full, ref lines, ref redrawBad, ref redraws, ref notOpaque);
        int pal8Bad = Pal8Check(seed), voodooBad = VoodooCheck(seed);
        Console.WriteLine($"x86pictest: seed {seed}, {runs} runs x {iters} pictures, X86_PICFAST {(PicCopy.Fast ? 1 : 0)}, plant {PicCopy.Plant}");
        Console.WriteLine($"  pictures compared {pics}: DIFFERENT {bad}; receiver copies: lines-only {partial} ({lines} lines), whole {full}");
        Console.WriteLine($"  card line memory: {redraws} pictures drawn again from nothing, DIFFERENT {redrawBad}; pixels not opaque in the card's picture {notOpaque}");
        Console.WriteLine($"  Pal8 against the plain loop: {(pal8Bad == 0 ? "equal" : $"DIFFERENT in {pal8Bad} cases")}");
        Console.WriteLine("  changes made: " + string.Join(", ", System.Linq.Enumerable.Select(ops, kv => $"{kv.Key} {kv.Value}")));
        Console.WriteLine($"  a Voodoo that lets go of the monitor: {(voodooBad == 0 ? "the 2D picture is back whole" : $"STALE in {voodooBad} cases")}");
        bool ok = bad == 0 && redrawBad == 0 && pal8Bad == 0 && voodooBad == 0;
        Console.WriteLine(ok ? "x86pictest: PASS" : "x86pictest: FAIL");
        return ok ? 0 : 1;
    }

    private static readonly (int w, int h)[] Sizes = { (320, 200), (320, 240), (640, 400), (400, 640), (640, 480), (800, 600), (512, 384), (1024, 768) };

    private static void One(int seed, int iters, SortedDictionary<string, int> ops, ref long bad, ref long pics, ref long partial, ref long full, ref long lines,
                            ref long redrawBad, ref long redraws, ref long notOpaque)
    {
        var rnd = new Random(seed);
        var m = new PcMachine(PcMachine.DefaultMemory, video: PcVideo.S3Trio64);
        m.PowerOn();
        for (int i = 0; i < 40; i++) m.RunFrame();   // the BIOS's own text mode
        var v = m.Vga; var s3 = m.S3!; var cr = v.Cr;
        var textCr = (byte[])cr.Clone();
        int w = 640, h = 480, bpp = 1, stride = 640, start = 0; bool text = false, r555 = false;
        void Apply()
        {
            Array.Copy(textCr, cr, 256);
            if (text) { v.Gr[6] &= 0xfe; return; }
            cr[0x31] = (byte)(0x08 | ((start / 4 >> 16) & 3) << 4); v.Gr[6] |= 1;
            cr[1] = (byte)(w / 8 - 1); cr[0x5d] = 0; cr[9] = 0;
            int hh = h - 1; cr[0x12] = (byte)hh; cr[7] = (byte)(((hh >> 8) & 1) << 1 | ((hh >> 9) & 1) << 6); cr[0x5e] = (byte)(((hh >> 10) & 1) << 1);
            int st = stride / 8; cr[0x13] = (byte)st; cr[0x51] = (byte)(((st >> 8) & 3) << 4);
            cr[0x67] = (byte)(bpp == 1 ? 0 : bpp == 2 ? (r555 ? 0x30 : 0x50) : 0xd0);
            int sa = start / 4; cr[0x0d] = (byte)sa; cr[0x0c] = (byte)(sa >> 8); cr[0x69] = (byte)((sa >> 16) & 0x1f);
        }
        void Mode()
        {
            (w, h) = Sizes[rnd.Next(Sizes.Length)]; bpp = rnd.Next(3) switch { 0 => 1, 1 => 2, _ => 4 }; r555 = rnd.Next(2) == 0;
            stride = w * bpp + (rnd.Next(4) == 0 ? 8 * rnd.Next(1, 5) : 0);
            if (stride * h > s3.VramBytes) { w = 640; h = 480; stride = w * bpp; }
            start = 0;
        }
        Apply();
        var rx = new PicCopy.Receiver(); uint[] dst = new uint[720 * 480]; byte[]? saved = null;
        var hist = new Queue<string>();
        for (int it = 0; it < iters; it++)
        {
            string op; int k = rnd.Next(1000); bool copy = true;
            if (k < 480)
            {   // pixels drawn: a few short runs, a whole line, or a block
                op = "draw";
                if (text) { for (int j = rnd.Next(1, 20); j > 0; j--) v.Ram[rnd.Next(80 * 25 * 4)] = (byte)rnd.Next(256); s3.MarkAll(); }
                else for (int j = rnd.Next(1, 4); j > 0; j--)
                {
                    int y = rnd.Next(h), n = rnd.Next(3) == 0 ? w * bpp : rnd.Next(1, 32), x = rnd.Next(w * bpp - n + 1), rows = rnd.Next(8) == 0 ? rnd.Next(1, 40) : 1;
                    for (int yy = y; yy < Math.Min(h, y + rows); yy++) { int a = start + yy * stride + x; if (a >= 0 && a + n <= s3.VramBytes) { rnd.NextBytes(v.Ram.AsSpan(a, n)); s3.MarkRange(a, n); } }
                }
            }
            else if (k < 540) { op = "palette"; v.Palette[rnd.Next(768)] = (byte)rnd.Next(64); if (rnd.Next(8) == 0) v.DacMask = (byte)(rnd.Next(2) == 0 ? 0xff : rnd.Next(256)); }
            else if (k < 660)
            {   // the hardware cursor: on / off, place, hot spot, colours, where its shape lives, the shape itself
                op = "cursor";
                switch (rnd.Next(7))
                {
                    case 0: cr[0x45] ^= 1; break;
                    case 1: { int cx = rnd.Next(-8, w + 8) & 0x7ff, cy = rnd.Next(-8, h + 8) & 0x7ff; cr[0x46] = (byte)(cx >> 8); cr[0x47] = (byte)cx; cr[0x48] = (byte)(cy >> 8); cr[0x49] = (byte)cy; break; }
                    case 2: { int cy = (cr[0x48] & 7) << 8 | cr[0x49]; cy = (cy + rnd.Next(-3, 4)) & 0x7ff; cr[0x48] = (byte)(cy >> 8); cr[0x49] = (byte)cy; break; }
                    case 3: cr[0x4e] = (byte)rnd.Next(64); cr[0x4f] = (byte)rnd.Next(64); break;
                    case 4: cr[0x4a] = (byte)rnd.Next(256); cr[0x4b] = (byte)rnd.Next(256); break;
                    case 5: { int kb = rnd.Next(s3.VramBytes / 1024 - 1); cr[0x4c] = (byte)(kb >> 8 & 0x0f); cr[0x4d] = (byte)kb; break; }
                    default: { int b = ((cr[0x4c] & 0x0f) << 8 | cr[0x4d]) * 1024; if (b + 1024 <= s3.VramBytes) { int bo = b + rnd.Next(1000); rnd.NextBytes(v.Ram.AsSpan(bo, 16)); s3.MarkRange(bo, 16); } break; }
                }
                Array.Copy(cr, 0x45, textCr, 0x45, 11);   // (kept across Apply)
            }
            else if (k < 720) { op = "page flip"; if (!text) { int room = (s3.VramBytes - stride * h) / 4; start = room > 0 ? 4 * rnd.Next(Math.Min(room, 3 * stride * h / 4 + 1)) : 0; Apply(); } }
            else if (k < 760) { op = "new size or depth"; Mode(); Apply(); }
            else if (k < 775) { op = "same pixel count, other shape"; if (!text && w % 8 == 0 && h % 8 == 0 && h * bpp * w <= s3.VramBytes) { (w, h) = (h, w); stride = w * bpp; start = 0; Apply(); } }
            else if (k < 800) { op = "text mode / back"; text = !text; Apply(); }
            else if (k < 850) { op = "picture the receiver never saw";   // drawn before the unseen picture (only that picture marks its lines), and sometimes again after it
                if (!text) { int a0 = start + rnd.Next(h) * stride; if (a0 + 8 <= s3.VramBytes) { rnd.NextBytes(v.Ram.AsSpan(a0, 8)); s3.MarkRange(a0, 8); } }
                v.Render(); if (rnd.Next(2) == 0 && !text) { int a = start + rnd.Next(h) * stride; if (a + 8 <= s3.VramBytes) { rnd.NextBytes(v.Ram.AsSpan(a, 8)); s3.MarkRange(a, 8); } } }
            else if (k < 880) { op = "session shows black and forgets"; rx.Forget(); Array.Fill(dst, 0xff000000u); copy = rnd.Next(2) == 0; if (!copy) v.Render(); }
            else if (k < 900) { op = "new session buffer"; dst = new uint[Math.Max(dst.Length, v.Width * v.Height)]; }
            else if (k < 915) { op = "card told to forget its lines"; s3.InvalidateLines(); }
            else if (k < 925) { op = "15 / 16 bit switch"; r555 = !r555; Apply(); }
            else if (k < 931) { op = "state saved"; saved = m.SaveState(); }
            else if (k < 937 && saved != null) { op = "state loaded"; m.LoadState(saved); textCr = (byte[])cr.Clone(); text = !(s3.Enhanced && (v.Gr[6] & 1) != 0); if (!text) { w = s3.Width; h = s3.Height; bpp = s3.BytesPerPixel; stride = s3.Stride; start = s3.StartByte; r555 = (cr[0x67] >> 4) == 3; } }
            else op = "nothing";
            ops[op] = ops.GetValueOrDefault(op) + 1; hist.Enqueue(op); if (hist.Count > 8) hist.Dequeue();
            if (!copy) continue;
            v.Render();
            int pw = v.Width, ph = v.Height, pn = pw * ph;
            if (dst.Length < pn) dst = new uint[pn];
            rx.Copy(m, dst, pw, ph);
            var fr = v.Frame; int firstBad = -1;
            for (int i = 0; i < pn; i++) { if ((uint)fr[i] < 0xff000000u) notOpaque++; if (dst[i] != (0xff000000u | (uint)fr[i]) && firstBad < 0) firstBad = i; }
            pics++;
            if (firstBad >= 0 && bad++ < 5) Console.WriteLine($"  DIFFERENT: seed {seed} picture {it} ({pw}x{ph}, {(text ? "text" : bpp * 8 + " bpp")}) line {firstBad / pw} x {firstBad % pw}: buffer {dst[firstBad]:X8}, card {(uint)fr[firstBad]:X8}; last changes: {string.Join(" > ", hist)}");
            if (!text && it % 10 == 9)
            {   // the card's own line memory: the same picture drawn again from nothing (the receiver then sees a gap and copies everything next time)
                var before = (int[])fr.Clone(); s3.InvalidateLines(); v.Render(); redraws++;
                if (v.Frame.Length != before.Length || !v.Frame.AsSpan().SequenceEqual(before))
                { if (redrawBad++ < 5) Console.WriteLine($"  CARD LINE MEMORY DIFFERENT: seed {seed} picture {it} ({pw}x{ph}, {bpp * 8} bpp); last changes: {string.Join(" > ", hist)}"); }
            }
        }
        partial += rx.Partials; full += rx.Fulls; lines += rx.PartialLines;
    }

    /// <summary>A still 2D picture (S3 graphics at the 3D picture's size, or a text page), a Voodoo that covers it for some frames and lets go: the first 2D
    /// picture after it must be the one drawn from nothing.</summary>
    private static int VoodooCheck(int seed)
    {
        int bad = 0; var rnd = new Random(seed);
        foreach (bool text in new[] { false, true })
        {
            var p = PcMachinePreset.Find("WIN98-P166-VOODOO"); var m = new PcMachine(p.Config, p.Cpu, p.Video); m.PowerOn();
            var v = m.Vga; var cr = v.Cr; var d3 = m.Voodoo!;
            if (!text)
            {
                rnd.NextBytes(v.Ram); cr[0x31] = 8; v.Gr[6] |= 1; cr[1] = 79; cr[0x5d] = 0; cr[9] = 0; cr[0x12] = 0xdf; cr[7] = 2; cr[0x5e] = 0; cr[0x13] = 80; cr[0x51] = 0; cr[0x67] = 0; cr[0x0c] = cr[0x0d] = 0; cr[0x69] = 0;
            }
            else for (int i = 0; i < 2000; i++) { v.Ram[i * 4] = (byte)rnd.Next(33, 127); v.Ram[i * 4 + 1] = 0x1f; }
            d3.Reg[Voodoo1.RVideoDimensions] = 639 | 480 << 16; d3.Reg[Voodoo1.RFbiInit3] = 0; d3.Reg[Voodoo1.RFbiInit1] |= 1 << 12;   // (blanked: its picture is all black)
            for (int k = 0; k < 4; k++)
            {
                d3.Reg[Voodoo1.RFbiInit0] = 1; for (int i = rnd.Next(1, 4); i > 0; i--) { v.Render(); d3.RenderInto(v); }
                d3.Reg[Voodoo1.RFbiInit0] = 0; v.Render(); var got = (int[])v.Frame.Clone(); int fc = v.FrameCount;
                v.RenderSerial += 5; v.FrameCount = fc - 1; m.S3!.InvalidateLines(); v.Render();   // the same frame number (blink phase), nothing remembered
                if (!got.AsSpan().SequenceEqual(v.Frame)) { bad++; Console.WriteLine($"  VOODOO STALE: {(text ? "text" : "S3 640x480")}, time {k + 1}"); }
            }
        }
        return bad;
    }

    private static int Pal8Check(int seed)
    {
        var rnd = new Random(seed); int bad = 0; var pal = new int[256];
        for (int t = 0; t < 400; t++)
        {
            for (int i = 0; i < 256; i++) pal[i] = rnd.Next();
            int n = t < 64 ? t : rnd.Next(1, 2000); var src = new byte[n]; rnd.NextBytes(src);
            var a = new int[n]; var b = new int[n];
            PicCopy.Pal8(src, a, pal);
            for (int i = 0; i < n; i++) b[i] = pal[src[i]];
            if (!a.AsSpan().SequenceEqual(b)) bad++;
        }
        return bad;
    }

    private static string? Arg(string[] a, string k) { int i = Array.FindIndex(a, x => x.Equals(k, StringComparison.OrdinalIgnoreCase)); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }
}
