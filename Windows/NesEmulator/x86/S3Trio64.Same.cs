// The S3's picture drawn only where something changed (x64 sprint, lane PICSAME, 2026-12-25). X86_PICSAME=1; default off = RenderNow as before.
//
// 64% of StarCraft's and 91% of Age of Empires' pictures equal the one before, yet RenderNow compares every shown byte with its copy of the last
// picture and draws the 64 cursor lines again. Here every write to video memory marks its 256-byte block, and a picture looks only at marked lines.
// Who marks: the CPU's writes (linear, banked, REP spans: all through this class, compiled code included, it has no path of its own to video
// memory), the drawing engine, the ViRGE's engine; the plain VGA paths and the BIOS services say "anything" (MarkAll). A wrong picture is drawn from nothing when the
// frame buffer, the frame count, size, depth, pitch, start or palette is not the last picture's, after a state load, and after a Voodoo.
// The guest cannot see any of this: video memory, registers and timing are the same with the switch on and off.
//
// X86_PICSAME=check: draws the whole picture from video memory as well, every time, and reports each line that differs (stderr; totals at the end).
// X86_PICSAMEPLANT=N (TEST ONLY) leaves one source of change out: 1 linear writes, 2 banked writes, 3 VGA-path writes, 4 REP spans, 5 engine pixels,
//   6 engine row copies, 7 engine row fills, 8 ViRGE 2D, 9 BIOS services, 10 palette, 11 cursor registers, 12 cursor image, 13 start address and pitch, 14 the second block of a
//   write over a block edge, 15 state load, 16 the last byte of a row copy's "already equal" test, 17 ViRGE triangles, 18 a picture drawn by another path in between, 19 the 15 / 16-bit switch.

using System;
using System.Threading;

namespace NesEmulator.X86;

public sealed partial class S3Trio64
{
    private static readonly string SameEnv = Environment.GetEnvironmentVariable("X86_PICSAME") ?? "";
    public static readonly bool SameCheck = SameEnv == "check", Same = SameEnv == "1" || SameCheck;
    public static readonly int SamePlant = int.TryParse(Environment.GetEnvironmentVariable("X86_PICSAMEPLANT"), out int sp) ? sp : 0;

    private byte[] _mark = Array.Empty<byte>();   // one byte per 256 bytes of video memory: written since the last picture
    private bool _markAll = true;
    private (int w, int h, int stride, int bpp, bool r555, int start) _sameSig;
    private readonly byte[] _curRegs = new byte[11], _curImg = new byte[1024];

    /// <summary>Video memory was written, somewhere: the next picture compares every line.</summary>
    public void MarkAll() => _markAll = true;
    /// <summary>Video memory [o, o + n) is written (all of it inside the memory, n > 0).</summary>
    public void MarkRange(int o, int n)
    {
        var m = _mark; if (m.Length == 0) return;   // (before the first picture: _markAll)
        int a = o >> 8, b = (o + n - 1) >> 8;
        m[a] = 1; if (b == a) return;
        if (SamePlant == 14) return;
        m.AsSpan(a + 1, b - a).Fill(1);
    }
    private void MarkBank(int o) { if (SamePlant != 2) MarkRange(o, 1); }
    private void MarkLfb(int o, int n) { if (SamePlant != 1) MarkRange(o, Math.Min(n, VramBytes - o)); }
    private bool Marked(int o, int n) => _mark.AsSpan(o >> 8, ((o + n - 1) >> 8) - (o >> 8) + 1).ContainsAnyExcept((byte)0);

    private void RenderSame()
    {
        int w = Width, h = Height, stride = Stride, bpp = BytesPerPixel;
        _v.Ensure(w, h);
        w = _v.Width; h = _v.Height;
        var fr = _v.Frame; var ram = _v.Ram; var cr = _v.Cr;
        int start = StartByte, lineBytes = w * bpp;
        if (bpp == 1) for (int i = 0; i < 256; i++) _pal[i] = _v.Dac(i & _v.DacMask);
        bool r555k = DispiOn ? Dispi[3] == 15 : (cr[0x67] >> 4) == 0x3;
        var sig = (w, h, stride, bpp, r555k, start);
        if (SamePlant == 13) { sig.stride = 0; sig.start = 0; } else if (SamePlant == 19) sig.r555k = false;
        bool valid = _shadowFrame == fr && (_shadowSerial == _v.RenderSerial - 1 || SamePlant == 18) && sig == _sameSig && _shadow.Length == lineBytes * h
                     && (bpp != 1 || SamePlant == 10 || _pal.AsSpan().SequenceEqual(_shadowPal));
        if (_mark.Length == 0) { _mark = new byte[(VramBytes + 255) >> 8]; _markAll = true; }
        if (!valid && _shadow.Length != lineBytes * h) _shadow = new byte[lineBytes * h];
        _shadowFrame = fr; _sameSig = sig;
        if (bpp == 1) _pal.CopyTo(_shadowPal, 0);
        _shadowSerial = _v.RenderSerial;
        if (Drawn.Length < h) Drawn = new bool[h];
        Array.Clear(Drawn); DrawnSerial = _v.RenderSerial; DrawnAll = !valid;
        bool all = _markAll;

        // the hardware cursor: drawn again (with every line it covers or covered) when its registers, its image or a line under it changed
        bool curOn = (cr[0x45] & 1) != 0, curDirty = !valid;
        int cTop = -1, cBot = -1;
        if (curOn) { int cy = (cr[0x48] & 7) << 8 | cr[0x49]; cTop = cy - (cr[0x4f] & 63); cBot = cTop + 64; }
        if (!cr.AsSpan(0x45, 11).SequenceEqual(_curRegs)) { if (SamePlant != 11) curDirty = true; cr.AsSpan(0x45, 11).CopyTo(_curRegs); }
        if (curOn)
        {
            int ia = ((cr[0x4c] & 0x0f) << 8 | cr[0x4d]) * 1024, il = Math.Min(1024, VramBytes - ia);
            if (il > 0 && (curDirty || all || Marked(ia, il)))
            {
                var img = ram.AsSpan(ia, il);
                if (!img.SequenceEqual(_curImg.AsSpan(0, il))) { if (SamePlant != 12) curDirty = true; img.CopyTo(_curImg); }
            }
            if (!curDirty)
                for (int y = Math.Max(0, cTop); y < cBot && y < h; y++)
                {
                    int src = start + y * stride;
                    if (src < 0 || src + lineBytes > VramBytes || !(all || Marked(src, lineBytes))) continue;
                    if (!ram.AsSpan(src, lineBytes).SequenceEqual(_shadow.AsSpan(y * lineBytes, lineBytes))) { curDirty = true; break; }
                }
        }

        bool look = !valid || curDirty || all;
        if (!look)
        {   // one look at the blocks of the whole shown range first
            long a = Math.Clamp((long)start, 0, VramBytes), b = Math.Clamp((long)start + (long)(h - 1) * stride + lineBytes, 0, VramBytes);
            look = start < 0 || b > a && Marked((int)a, (int)(b - a));
        }
        if (look)
        {
            for (int y = 0; y < h; y++)
            {
                int src = start + y * stride, o = y * w;
                bool cursorLine = curDirty && ((y >= cTop && y < cBot) || (y >= _curTop && y < _curBot));
                if (src < 0 || src + lineBytes > VramBytes)
                {
                    if (valid && !cursorLine) continue;   // (black, and it was)
                    Drawn[y] = true; Array.Fill(fr, unchecked((int)0xff000000), o, w); continue;
                }
                if (valid && !cursorLine && !all && !Marked(src, lineBytes)) continue;
                var line = ram.AsSpan(src, lineBytes); var sh = _shadow.AsSpan(y * lineBytes, lineBytes);
                if (valid && !cursorLine && line.SequenceEqual(sh)) continue;
                Drawn[y] = true;
                if (PcProbe.On2D) PcProbe.RLines++;
                line.CopyTo(sh);
                DrawLine(bpp, r555k, ram, src, line, fr, o, w);
            }
            if (curDirty) DrawCursor(fr, w, h, bpp);
        }
        _curTop = cTop; _curBot = cBot;
        Array.Clear(_mark); _markAll = false;
        if (SameCheck) CheckSame(fr, w, h, stride, bpp, start, r555k, look);
    }

    // ---- X86_PICSAME=check ----
    private int[] _chk = Array.Empty<int>();
    /// <summary>Check mode, all machines of the process: pictures checked, of them called unchanged as a whole, lines called unchanged, lines that differ from a full drawing.</summary>
    public static long ChkPics, ChkStill, ChkLines, ChkBad, ChkUnder;
    private static int _chkHook;
    private void CheckSame(int[] fr, int w, int h, int stride, int bpp, int start, bool r555k, bool looked)
    {
        if (Interlocked.Exchange(ref _chkHook, 1) == 0) AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.Error.WriteLine(CheckLine());
        if (_v.Overlay != null) { Interlocked.Increment(ref ChkUnder); return; }   // a 3D card shows its own picture and writes over this one; when it stops, everything is drawn again (Vga.Render)
        if (_chk.Length != w * h) _chk = new int[w * h];
        var ram = _v.Ram; int lineBytes = w * bpp;
        for (int y = 0; y < h; y++)
        {
            int src = start + y * stride;
            if (src < 0 || src + lineBytes > VramBytes) Array.Fill(_chk, unchecked((int)0xff000000), y * w, w);
            else DrawLine(bpp, r555k, ram, src, ram.AsSpan(src, lineBytes), _chk, y * w, w);
        }
        DrawCursor(_chk, w, h, bpp);
        bool any = false; long still = 0, bad = 0;
        for (int y = 0; y < h; y++)
        {
            if (Drawn[y]) any = true; else still++;
            if (_chk.AsSpan(y * w, w).SequenceEqual(fr.AsSpan(y * w, w))) continue;
            if (Interlocked.Read(ref ChkBad) + bad++ < 20) Console.Error.WriteLine($"picsame check: DIFFERENT frame {_v.FrameCount} line {y} of {w}x{h}x{bpp * 8} start {start:X}, {(Drawn[y] ? "drawn" : "called unchanged")}, lines {(looked ? "looked at" : "not looked at")}");
        }
        Interlocked.Increment(ref ChkPics); if (!any) Interlocked.Increment(ref ChkStill);
        Interlocked.Add(ref ChkLines, still); Interlocked.Add(ref ChkBad, bad);
    }
    public static string CheckLine() => $"picsame check: {ChkPics} pictures drawn twice, {ChkStill} of them called unchanged; {ChkLines} lines called unchanged; lines DIFFERENT {ChkBad}; not compared because a 3D card covers them {ChkUnder}; plant {SamePlant}";
}
