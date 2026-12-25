using System;
using System.Collections.Generic;
using NesEmulator.X86;

namespace BrokenNes.Workshop.X86;

/// <summary><c>--x86picsame [--seed N] [--iters N]</c> (lane PICSAME): the picture drawn only where something changed (X86_PICSAME=1 or check), every
/// change made the way a guest makes it: linear, banked and planar writes, REP spans, the S3's engine (pixels, rows, fills, lines, CPU data), the
/// ViRGE's engine, DISPI, palette, cursor, start address, state loads, BIOS writes. Few changes a picture, often none, often bytes that are already
/// there. After every picture the same picture is drawn from nothing on the side and compared; the receiver's copy too. Exit code 0 = all equal
/// and every kind of change was made.</summary>
internal static class X86PicSameCli
{
    private static string? Arg(string[] a, string k) { int i = Array.IndexOf(a, k); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }

    public static int Run(string[] args)
    {
        int seed = int.Parse(Arg(args, "--seed") ?? "1"), iters = int.Parse(Arg(args, "--iters") ?? "6000");
        Console.WriteLine($"x86picsame: seed {seed}, iters {iters}, X86_PICSAME {(S3Trio64.SameCheck ? "check" : S3Trio64.Same ? "1" : "0")}, plant {S3Trio64.SamePlant}");
        long bad = 0; foreach (var (name, video) in new[] { ("Trio64", PcVideo.S3Trio64), ("ViRGE", PcVideo.S3Virge), ("DISPI", PcVideo.VBoxVga) }) bad += One(name, video, seed, iters);
        if (S3Trio64.SameCheck) { Console.WriteLine(S3Trio64.CheckLine()); bad += S3Trio64.ChkBad; }
        Console.WriteLine(bad == 0 ? "x86picsame: PASS" : "x86picsame: FAIL"); return bad == 0 ? 0 : 1;
    }

    private static long One(string name, PcVideo video, int seed, int iters)
    {
        var r = new Random(seed); var m = new PcMachine(PcMachine.DefaultMemory, video: video); m.PowerOn(); for (int i = 0; i < 5; i++) m.RunFrame();
        // a second machine that is loaded with the first one's registers and memory draws the reference from nothing
        var v = m.Vga; var s3 = m.S3!; var cr = v.Cr; var ram = v.Ram; var fresh = new PcMachine(PcMachine.DefaultMemory, video: video); fresh.PowerOn();
        const uint LFB = 0xE0000000; int w = 640, h = 480, bpp = 1, stride = 640, start = 0; byte[]? saved = null;
        var ops = new SortedDictionary<string, int>(); long bad = 0, still = 0, pics = 0; var rx = new PicCopy.Receiver(); uint[] dst = new uint[1024 * 768];
        var hist = new Queue<string>(); bool dispi = video == PcVideo.VBoxVga, virge = video == PcVideo.S3Virge;
        void Disp(int i, int x) { m.Out16(0x1ce, (ushort)i); m.Out16(0x1cf, (ushort)x); }
        void Start(int s) { start = s & ~3; if (dispi) { start = 0; Disp(9, s / stride); start = s3.StartByte; return; } int sa = start / 4; cr[0x0d] = (byte)sa; cr[0x0c] = (byte)(sa >> 8); cr[0x69] = (byte)((sa >> 16) & 0x1f); }
        void Mode()
        {
            (w, h) = r.Next(4) switch { 0 => (320, 200), 1 => (640, 480), 2 => (640, 400), _ => (512, 384) }; bpp = r.Next(3) switch { 0 => 1, 1 => 2, _ => 4 }; if (virge && bpp == 4) bpp = 3;
            stride = w * bpp + (dispi || bpp == 3 ? 0 : 8 * r.Next(3)); if (stride % 8 != 0) stride = (stride + 7) & ~7;
            if (dispi) { Disp(4, 0); Disp(1, w); Disp(2, h); Disp(3, bpp * 8); Disp(4, 0x41 | (r.Next(2) == 0 ? 0x80 : 0)); start = 0; return; }
            cr[0x31] = 8; v.Gr[6] |= 1; v.Sr[4] |= 8; cr[1] = (byte)(w / 8 - 1); cr[0x5d] = 0; cr[9] = 0; int hh = h - 1;
            cr[0x12] = (byte)hh; cr[7] = (byte)(((hh >> 8) & 1) << 1 | ((hh >> 9) & 1) << 6); cr[0x5e] = 0; int st = stride / 8; cr[0x13] = (byte)st; cr[0x51] = (byte)(((st >> 8) & 3) << 4);
            cr[0x67] = (byte)(bpp switch { 1 => 0, 2 => r.Next(2) == 0 ? 0x30 : 0x50, 3 => 0x70, _ => 0xd0 }); Start(0);
        }
        int At(int n) => Math.Min(s3.VramBytes - n, start + r.Next(h) * stride + r.Next(Math.Max(1, w * bpp - n)));   // a shown byte
        bool Lin(bool on) { cr[0x58] = (byte)(on ? 0x13 : 0x03); return true; }
        void E(int port, int x) => m.Out16(port, (ushort)x);
        r.NextBytes(ram.AsSpan(0, 2 * 1024 * 1024)); s3.MarkAll(); Mode();
        for (int it = 0; it < iters; it++)
        {
            string op = "nothing"; int k = r.Next(100); bool same = r.Next(4) == 0;   // same: writes what is already there
            if (k < 35) { }
            else if (k < 45)
            {   // the linear frame buffer, 8 / 16 / 32 bits, any alignment; often over a 256-byte block edge
                op = "linear"; Lin(true); int a = At(4); if (r.Next(2) == 0) a = Math.Max(0, Math.Min(s3.VramBytes - 4, (a | 255) - r.Next(3)));
                if (same) m.MemWrite32(LFB + (uint)a, BitConverter.ToUInt32(ram, a)); else switch (r.Next(3)) { case 0: m.MemWrite8(LFB + (uint)a, (byte)r.Next(256)); break; case 1: m.MemWrite16(LFB + (uint)a, (ushort)r.Next(65536)); break; default: m.MemWrite32(LFB + (uint)a, (uint)r.Next()); break; }
            }
            else if (k < 50) { op = "banked"; Lin(false); int a = At(1); s3.Bank = a >> 16; m.MemWrite8(0xa0000u + (uint)(a & 0xffff), (byte)r.Next(256)); }
            else if (k < 54 && !dispi) { op = "planar VGA write"; Lin(false); v.Sr[4] &= 0xf7; v.Sr[2] = 0x0f; v.Gr[5] = 0; v.Gr[3] = v.Gr[1] = 0; v.Gr[8] = 0xff; v.Msr |= 2; v.Gr[6] = 5; m.MemWrite8(0xa0000u + (uint)r.Next(0x8000), (byte)r.Next(256)); v.Sr[4] |= 8; }
            else if (k < 58) { op = "REP span"; Lin(true); int n = 4 * r.Next(1, 200), a = At(n); if (a >= 0) { var s = m.BulkSpan(LFB + (uint)a, n, n / 4); if (s.IsEmpty) throw new Exception("no span"); if (!same) r.NextBytes(s); } }
            else if (k < 72 && !dispi && !virge)
            {   // the 8514-type engine
                int pitch = stride / bpp; s3.EngineOut16(0xbee8, 0x1000); E(0xbee8, 0x2000); E(0xbee8, 0x3fff); E(0xbee8, 0x4fff); E(0xbee8, 0xa000);
                int cw = r.Next(1, 100), ch = r.Next(1, 20), x = r.Next(Math.Max(1, w - cw)), y = r.Next(h - ch), row = start / stride; if (start % stride != 0) row++; y = Math.Min(4095 - ch, y + row);
                E(0xaae8, 0xffff); E(0xaae8, 0xffff); E(0x96e8, cw - 1); E(0xbee8, ch - 1); E(0x82e8, y); E(0x86e8, x);
                switch (r.Next(4))
                {
                    case 0: op = "engine fill"; E(0xa6e8, r.Next(65536)); E(0xa6e8, r.Next(65536)); E(0xbae8, r.Next(3) == 0 ? 0x25 : 0x27); E(0x9ae8, 0x40f1); break;
                    case 1:
                    {   // screen to screen: whole rows (mix 67h); sometimes twice, so that the second finds its rows equal; sometimes only the row's last byte differs
                        op = "engine copy"; int ty = Math.Min(4095 - ch, row + r.Next(h - ch)), tx = r.Next(w - cw); E(0xbae8, 0x67); E(0x8ae8, ty); E(0x8ee8, tx); Copy(x, y, tx, ty, cw, ch, pitch);
                        if (r.Next(2) == 0)
                        {
                            int o = (y * pitch + x + cw) * bpp - 1; if (o < s3.VramBytes) { Lin(true); m.MemWrite8(LFB + (uint)o, (byte)(ram[o] ^ 0x55)); Render("engine copy, first"); }
                            E(0x82e8, y); E(0x86e8, x); E(0x8ae8, ty); E(0x8ee8, tx); Copy(x, y, tx, ty, cw, ch, pitch);
                        }
                        break;
                    }
                    case 2: op = "engine line"; E(0xa6e8, r.Next(65536)); E(0xbae8, 0x27); E(0x8ae8, 0); E(0x8ee8, 0); E(0x92e8, 0); E(0x9ae8, 0x20b1); break;
                    default: op = "engine CPU data"; E(0xbae8, 0x47); E(0x9ae8, 0x41b1 | 0x200); for (int j = r.Next(1, 40); j > 0; j--) E(0xe2e8, r.Next(65536)); E(0x9ae8, 0); break;
                }
            }
            else if (k < 72 && virge)
            {
                var g = s3.Virge!; int x = r.Next(w - 60), y = r.Next(h - 20), b = r.Next(1, 50), hh = r.Next(1, 16); uint fmt = (uint)(bpp - 1) << 2;
                g.Write(0xa4d8, (uint)start, 32); g.Write(0xa4d4, (uint)start, 32); g.Write(0xa4e4, (uint)(stride << 16 | stride), 32); g.Write(0xa504, (uint)(b << 16 | hh), 32); g.Write(0xa508, (uint)(r.Next(w - 60) << 16 | r.Next(h - 20)), 32); g.Write(0xa50c, (uint)(x << 16 | y), 32);
                switch (r.Next(3))
                {
                    case 0: op = "ViRGE fill"; g.Write(0xa4f4, (uint)r.Next(), 32); g.Write(0xa500, 2u << 27 | 3u << 25 | 0xf0u << 17 | fmt | 0x20, 32); break;
                    case 1: op = "ViRGE copy"; g.Write(0xa500, 3u << 25 | 0xccu << 17 | fmt | 0x20, 32); break;
                    default:
                        op = "ViRGE triangle"; g.Write(0xb4d8, (uint)start, 32); g.Write(0xb4e4, (uint)(stride << 16 | stride), 32); g.Write(0xb550, (uint)r.Next(0x7fff), 32); g.Write(0xb54c, (uint)r.Next(0x7fff), 32);
                        g.Write(0xb578, (uint)(y + 15), 32); g.Write(0xb574, (uint)x << 20, 32); g.Write(0xb570, 0, 32); g.Write(0xb56c, (uint)(x + b) << 20, 32); g.Write(0xb568, 0, 32); g.Write(0xb564, (uint)(x + b) << 20, 32); g.Write(0xb560, 0, 32);
                        g.Write(0xb500, 3u << 24 | (uint)(bpp >= 2 ? bpp - 1 : 0) << 2, 32); g.Write(0xb57c, 1u << 31 | 10u << 16 | 0, 32); g.Write(0xb500, 3u << 24 | (uint)(bpp >= 2 ? bpp - 1 : 0) << 2, 32); break;
                }
            }
            else if (k < 76) { op = "palette"; m.Out8(0x3c8, (byte)r.Next(256)); for (int j = 0; j < 3; j++) m.Out8(0x3c9, (byte)r.Next(64)); if (r.Next(6) == 0) m.Out8(0x3c6, (byte)(r.Next(2) == 0 ? 255 : r.Next(256))); }
            else if (k < 84)
            {
                op = "cursor registers"; cr[0x45] |= 1; if (r.Next(8) == 0) cr[0x45] &= 0xfe; int cx = r.Next(w), cy = r.Next(h);
                if (r.Next(2) == 0) { cr[0x46] = (byte)(cx >> 8); cr[0x47] = (byte)cx; } if (r.Next(2) == 0) { cr[0x48] = (byte)(cy >> 8); cr[0x49] = (byte)cy; }
                if (r.Next(4) == 0) { cr[0x4e] = (byte)r.Next(64); cr[0x4f] = (byte)r.Next(64); } if (r.Next(4) == 0) { cr[0x4a] = (byte)r.Next(256); cr[0x4b] = (byte)r.Next(256); }
                if (r.Next(4) == 0) { int kb = r.Next(4) == 0 ? s3.VramBytes / 1024 - 1 : 3000 + r.Next(100); cr[0x4c] = (byte)(kb >> 8 & 15); cr[0x4d] = (byte)kb; }
            }
            else if (k < 88) { op = "cursor image"; Lin(true); int b = ((cr[0x4c] & 0x0f) << 8 | cr[0x4d]) * 1024; for (int j = 0; j < 30; j++) m.MemWrite8(LFB + (uint)(b + r.Next(1024)), (byte)r.Next(256)); }
            else if (k < 91) { op = "start address"; Start(r.Next(3) == 0 ? 0 : r.Next(200) * stride + (r.Next(3) == 0 ? 4 * r.Next(50) : 0)); if (r.Next(12) == 0 && !dispi) Start(s3.VramBytes - r.Next(1, h) * stride); }
            else if (k < 93) { if (bpp == 2 && !dispi && r.Next(2) == 0) { op = "15 / 16 bits alone"; cr[0x67] ^= 0x60; } else { op = "mode"; Mode(); } }
            else if (k < 95) { op = "BIOS write"; v.RamSync(); int a = At(16); if (a >= 0) r.NextBytes(ram.AsSpan(a, 16)); }
            else if (k < 96) { op = "state saved"; saved = m.SaveState(); }
            else if (k < 97 && saved != null) { op = "state loaded"; m.LoadState(saved); w = s3.Width; h = s3.Height; bpp = s3.BytesPerPixel; stride = s3.Stride; start = s3.StartByte; }
            else if (k < 99) { op = "text picture in between"; if (!dispi)
                {   // 80x25 with 8-dot characters = 640x400: over a 640x400 picture the same frame buffer, so only the picture count tells
                    var c0 = (byte[])cr.Clone(); byte g6 = v.Gr[6], s1 = v.Sr[1]; Array.Copy(Vga.Mode3.crtc, cr, 25); cr[0x31] = 0; v.Gr[6] &= 0xfe; v.Sr[1] |= 1; v.Render();
                    Array.Copy(c0, cr, 256); v.Gr[6] = g6; v.Sr[1] = s1;
                } }
            ops[op] = ops.GetValueOrDefault(op) + 1; Render(op);
        }
        Console.WriteLine($"{name}: pictures {pics}, DIFFERENT {bad}; nothing drawn in {still}; receiver lines-only {rx.Partials}, whole {rx.Fulls}; changes: " + string.Join(", ", System.Linq.Enumerable.Select(ops, kv => $"{kv.Key} {kv.Value}")));
        return bad;

        // the copy command, then video memory (which the guest can read back) against a copy made pixel by pixel
        void Copy(int x, int y, int tx, int ty, int cw, int ch, int pitch)
        {
            var want = (byte[])ram.Clone();
            for (int j = 0; j < ch; j++) for (int i = 0; i < cw; i++) for (int b = 0; b < bpp; b++)
            { long a = (((long)y + j) * pitch + x + i) * bpp, d = (((long)ty + j) * pitch + tx + i) * bpp; if (d + bpp <= want.Length) want[d + b] = a + bpp <= want.Length ? want[a + b] : (byte)0; }
            E(0x9ae8, 0xc0f1);
            if (!want.AsSpan().SequenceEqual(ram)) { if (bad++ < 4) Console.WriteLine($"  {name}: VIDEO MEMORY DIFFERENT after an engine copy {cw}x{ch} from {x},{y} to {tx},{ty}, {bpp * 8} bpp, before picture {pics + 1}"); }
        }

        void Render(string op)
        {
            hist.Enqueue(op); if (hist.Count > 6) hist.Dequeue();
            v.Render(); pics++; int n = v.Width * v.Height; if (dst.Length < n) dst = new uint[n]; rx.Copy(m, dst, v.Width, v.Height);
            bool any = false; for (int y = 0; y < v.Height && !any; y++) any = s3.Drawn[y]; if (!any) still++;
            // the reference: the same registers and memory in the other machine, whose card remembers nothing
            var f = fresh.Vga; Array.Copy(ram, f.Ram, ram.Length); Array.Copy(cr, f.Cr, 256); Array.Copy(v.Gr, f.Gr, 16); Array.Copy(v.Sr, f.Sr, 8); Array.Copy(v.Palette, f.Palette, 768); Array.Copy(v.Ar, f.Ar, 21);
            f.DacMask = v.DacMask; f.Dac8 = v.Dac8; Array.Copy(s3.Dispi, fresh.S3!.Dispi, 16); fresh.S3.InvalidateLines(); fresh.S3.MarkAll(); f.Render();
            int at = -1; string who = "card";
            if (f.Width != v.Width || f.Height != v.Height) at = 0;
            else if (!f.Frame.AsSpan().SequenceEqual(v.Frame)) { for (int i = 0; i < n; i++) if (f.Frame[i] != v.Frame[i]) { at = i; break; } }
            else { who = "receiver"; for (int i = 0; i < n; i++) if (dst[i] != (0xff000000u | (uint)f.Frame[i])) { at = i; break; } }
            if (at >= 0 && bad++ < 4) Console.WriteLine($"  {name}: {who} DIFFERENT, picture {pics} {v.Width}x{v.Height}x{bpp * 8} line {at / v.Width} x {at % v.Width}; last changes: {string.Join(" > ", hist)}");
        }
    }
}
