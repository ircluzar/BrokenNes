// 3dfx Voodoo Graphics: the native triangle's pixel loop without the per-triangle closure (x86 trickle-down plan, step B1, 2026-12-03).
// Same arithmetic as Voodoo1.Render.cs (the MAME port) line for line; what changed is where the inputs live:
//  - every value the pixel loop reads is snapshotted once per triangle into a NativeTri struct (registers, clip, texture layout,
//    texel lookup, fog table, chroma range): no closure fields, no Reg[] / _tex reads per pixel (the 3D line's s04 "flat state +
//    per-draw snapshot");
//  - the pixel counters (fbiPixelsIn / fbiPixelsOut) count in locals and land in Reg[] once per span (nothing reads them in between);
//  - the scan converter calls a struct sink (generic, no delegate);
//  - wfloat / depth / clamped colour are computed only where some stage reads them (all pure functions).
// X86_VDOOLD=1 runs the old closure path (the reference) for A/B and picture diffs. Frames and states are identical either way.
//   license of the ported pipeline: BSD-3-Clause; copyright-holders: Aaron Giles (see THIRD_PARTY_NOTICES.md).

using System;
using System.Runtime.CompilerServices;

namespace NesEmulator.X86;

public static partial class Raster3D
{
    /// <summary>A scanline consumer for <see cref="Triangle{TSink}"/> (a struct: the call is direct, no delegate).</summary>
    public interface ISpanSink { void Span(int y, int startx, int stopx); }

    private struct ActionSink : ISpanSink
    {
        public Action<int, int, int> A;
        public void Span(int y, int startx, int stopx) => A(y, startx, stopx);
    }

    /// <summary>Calls <paramref name="span"/>(y, startx, stopx) for every scanline of the triangle, top to bottom (pixel centres at +0.5).</summary>
    public static int Triangle(Vertex a, Vertex b, Vertex c, Action<int, int, int> span)
    {
        var s = new ActionSink { A = span };
        return Triangle(a, b, c, ref s);
    }

    /// <summary>The scan converter (MAME poly.h, float, no clipping) with a struct sink.</summary>
    public static int Triangle<TSink>(Vertex a, Vertex b, Vertex c, ref TSink span) where TSink : struct, ISpanSink
    {
        Vertex v1 = a, v2 = b, v3 = c;
        if (v2.Y < v1.Y) (v1, v2) = (v2, v1);
        if (v3.Y < v2.Y) { (v2, v3) = (v3, v2); if (v2.Y < v1.Y) (v1, v2) = (v2, v1); }
        int y1 = RoundCoordinate(v1.Y), y3 = RoundCoordinate(v3.Y);
        y1 = Math.Max(y1, -4096); y3 = Math.Min(y3, 4096);
        if (y3 - y1 <= 0) return 0;
        float d12 = v2.Y == v1.Y ? 0f : (v2.X - v1.X) / (v2.Y - v1.Y);
        float d13 = v3.Y == v1.Y ? 0f : (v3.X - v1.X) / (v3.Y - v1.Y);
        float d23 = v3.Y == v2.Y ? 0f : (v3.X - v2.X) / (v3.Y - v2.Y);
        int pixels = 0;
        for (int y = y1; y < y3; y++)
        {
            float fy = y + 0.5f;
            float sx = v1.X + (fy - v1.Y) * d13;
            float ex = fy < v2.Y ? v1.X + (fy - v1.Y) * d12 : v2.X + (fy - v2.Y) * d23;
            int isx = RoundCoordinate(sx), iex = RoundCoordinate(ex);
            if (isx > iex) (isx, iex) = (iex, isx);
            if (isx >= iex) continue;
            pixels += iex - isx;
            span.Span(y, isx, iex);
        }
        return pixels;
    }
}

public sealed partial class Voodoo1
{
    /// <summary>X86_VDOOLD=1: the native triangle runs the original closure pixel loop (reference for A/B and diffs).</summary>
    internal static readonly bool OldPixelLoop = Environment.GetEnvironmentVariable("X86_VDOOLD") == "1";

    [InlineArray(9)] private struct LodOffsets { private uint _e; }

    /// <summary>Everything one native triangle's pixel loop reads, taken when the triangle starts.</summary>
    private struct NativeTri
    {
        // frame buffer
        public byte[] Fb; public int FbMask, Dest, DepthBase, RowPixels, YOrigin;
        // modes
        public uint Fbz, Cp, Am, Fog, TMode;
        public bool FlipY, Clip, StippleOn, DepthTest, DepthFromZa, TexOn, SendConfig, AlphaTest, FogOn, Blend, RgbWrite, AuxWrite, AlphaToAux;
        public bool NeedW, NeedDepth;
        public int DepthFunc, AlphaFunc, AlphaRef;
        public int ClipL, ClipR, ClipT, ClipB;
        public uint Stipple;
        // colours
        public uint Color0, Color1, Key, FogColor, Za, ChromaRange;
        // iterators (start + gradients)
        public int Ax, Ay, StartR, StartG, StartB, StartA, StartZ;
        public int DrDx, DgDx, DbDx, DaDx, DzDx, DrDy, DgDy, DbDy, DaDy, DzDy;
        public long StartW, DwDx, DwDy;
        public long S0, T0, W0, DsDx, DtDx, DwDx0, DsDy, DtDy, DwDy0;
        public int LodBase0;
        // texture (snapshot of _tex)
        public uint[] Lookup; public int TexFmt, WMask, HMask, DetailScale, LodMin, LodMax, LodBias, LodMask, DetailMax, DetailBias;
        public LodOffsets LodOffset;
        public byte[] Tex;
        // fog table
        public byte[] FogBlend, FogDelta;
        // counters (added to Reg[] by the caller after the triangle)
        public uint PixelsIn, PixelsOut;
    }

    private struct NativeSink : Raster3D.ISpanSink
    {
        public Voodoo1 V;
        public NativeTri T;
        public void Span(int y, int startx, int stopx) => V.SpanNative(ref T, y, startx, stopx);
    }

    /// <summary>The native (guest frame buffer) pass of Triangle() after the start-register adjustment: same pixels as the closure path.</summary>
    private void TriangleFast(int dest, int ax, int ay, int startr, int startg, int startb, int starta, int startz, long startw,
                              int drdx, int dgdx, int dbdx, int dadx, int dzdx, int drdy, int dgdy, int dbdy, int dady, int dzdy, long dwdx, long dwdy,
                              uint fbz, uint cp, bool texOn, bool sendConfig, uint tmode, long s0, long t0, long w0,
                              long ds0dx, long dt0dx, long dw0dx, long ds0dy, long dt0dy, long dw0dy, int lodbase0,
                              Raster3D.Vertex va, Raster3D.Vertex vb, Raster3D.Vertex vc)
    {
        var k = new NativeSink { V = this };
        ref var t = ref k.T;
        bool defer = Deferred;
        if (defer) t = ref ReserveJob(va, vb, vc);
        t.PixelsIn = t.PixelsOut = 0;
        t.Fb = _tgt; t.FbMask = _tgtMask; t.Dest = dest; t.DepthBase = _auxOffs; t.RowPixels = _rowPixels; t.YOrigin = YOrigin;
        uint am = Reg[RAlphaMode], fog = Reg[RFogMode];
        t.Fbz = fbz; t.Cp = cp; t.Am = am; t.Fog = fog; t.TMode = tmode;
        t.FlipY = (fbz & (1 << 17)) != 0; t.Clip = (fbz & 1) != 0; t.StippleOn = (fbz & 4) != 0;
        t.DepthTest = (fbz & 16) != 0; t.DepthFunc = (int)(fbz >> 5) & 7; t.DepthFromZa = (fbz & (1 << 20)) != 0;
        t.TexOn = texOn; t.SendConfig = sendConfig;
        t.AlphaTest = (am & 1) != 0; t.AlphaFunc = (int)(am >> 1) & 7; t.AlphaRef = (int)(am >> 24);
        t.FogOn = (fog & 1) != 0; t.Blend = (am & 16) != 0;
        t.RgbWrite = (fbz & (1 << 9)) != 0; t.AuxWrite = (fbz & (1 << 10)) != 0; t.AlphaToAux = (fbz & (1 << 18)) != 0;
        // the depth value feeds the depth test and the aux write; wfloat feeds the depth value (W buffer) and fog mode 0
        t.NeedDepth = t.DepthTest || (t.AuxWrite && !t.AlphaToAux);
        t.NeedW = t.NeedDepth || (t.FogOn && (fog & (1 << 5)) == 0 && ((fog >> 3) & 3) == 0);
        t.ClipL = (int)((Reg[RClipLeftRight] >> 16) & 0x3ff); t.ClipR = (int)(Reg[RClipLeftRight] & 0x3ff);
        t.ClipT = (int)((Reg[RClipLowYHighY] >> 16) & 0x3ff); t.ClipB = (int)(Reg[RClipLowYHighY] & 0x3ff);
        t.Stipple = Reg[RStipple];
        t.Color0 = Reg[RColor0]; t.Color1 = Reg[RColor1]; t.Key = Reg[RChromaKey]; t.FogColor = Reg[RFogColor]; t.Za = Reg[RZaColor]; t.ChromaRange = Reg[RChromaRange];
        t.Ax = ax; t.Ay = ay; t.StartR = startr; t.StartG = startg; t.StartB = startb; t.StartA = starta; t.StartZ = startz; t.StartW = startw;
        t.DrDx = drdx; t.DgDx = dgdx; t.DbDx = dbdx; t.DaDx = dadx; t.DzDx = dzdx; t.DrDy = drdy; t.DgDy = dgdy; t.DbDy = dbdy; t.DaDy = dady; t.DzDy = dzdy;
        t.DwDx = dwdx; t.DwDy = dwdy;
        t.S0 = s0; t.T0 = t0; t.W0 = w0; t.DsDx = ds0dx; t.DtDx = dt0dx; t.DwDx0 = dw0dx; t.DsDy = ds0dy; t.DtDy = dt0dy; t.DwDy0 = dw0dy; t.LodBase0 = lodbase0;
        var tx = _tex;
        t.Lookup = tx.Lookup; t.TexFmt = (int)(tmode >> 8) & 0xf; t.WMask = tx.WMask; t.HMask = tx.HMask; t.DetailScale = tx.DetailScale;
        t.LodMin = tx.LodMin; t.LodMax = tx.LodMax; t.LodBias = tx.LodBias; t.LodMask = tx.LodMask; t.DetailMax = tx.DetailMax; t.DetailBias = tx.DetailBias;
        for (int i = 0; i < 9; i++) t.LodOffset[i] = tx.LodOffset[i];
        t.Tex = Tex; t.FogBlend = _fogBlend; t.FogDelta = _fogDelta;
        if (defer) { SetWriteRange(ref t); PublishJob(); return; }
        _pixels += Raster3D.Triangle(va, vb, vc, ref k);
        Reg[RFbiPixelsIn] += t.PixelsIn;
        Reg[RFbiPixelsOut] += t.PixelsOut;
    }

    private void SpanNative(ref NativeTri t, int y, int startx, int stopx)
    {
        uint fbz = t.Fbz, cp = t.Cp;
        int scry = t.FlipY ? t.YOrigin - y : y;
        if (t.Clip)
        {
            if (scry < t.ClipT || scry >= t.ClipB) return;
            if (startx >= t.ClipR) return;
            if (stopx > t.ClipR) stopx = t.ClipR;
            if (startx < t.ClipL) startx = t.ClipL;
        }
        if (scry < 0) return;
        int rowOff = scry * t.RowPixels * 2;
        int dx = startx - (t.Ax >> 4), dy = y - (t.Ay >> 4);
        var it = new Rgba((t.StartA + dy * t.DaDy + dx * t.DaDx) << 8, (t.StartR + dy * t.DrDy + dx * t.DrDx) << 8, (t.StartG + dy * t.DgDy + dx * t.DgDx) << 8, (t.StartB + dy * t.DbDy + dx * t.DbDx) << 8);
        var itd = new Rgba(t.DaDx << 8, t.DrDx << 8, t.DgDx << 8, t.DbDx << 8);
        int iterz = t.StartZ + dy * t.DzDy + dx * t.DzDx, dzdx = t.DzDx;
        long iterw = (t.StartW + dy * t.DwDy + dx * t.DwDx) << 16, iterwd = t.DwDx << 16;
        double iters0 = 0, itert0 = 0, iterw0 = 0, ds = t.DsDx, dt = t.DtDx, dw = t.DwDx0;
        bool texOn = t.TexOn;
        if (texOn)
        {
            iters0 = t.S0 + dy * t.DsDy + dx * t.DsDx;
            itert0 = t.T0 + dy * t.DtDy + dx * t.DtDx;
            iterw0 = t.W0 + dy * t.DwDy0 + dx * t.DwDx0;
        }
        var dither = new Dither(scry, fbz);
        byte[] fb = t.Fb; int fbm = t.FbMask & ~1;
        int dest = t.Dest, depthBase = t.DepthBase;
        bool stippleOn = t.StippleOn, depthTest = t.DepthTest, needW = t.NeedW, needDepth = t.NeedDepth, sendConfig = t.SendConfig;
        bool alphaTest = t.AlphaTest, fogOn = t.FogOn, blend = t.Blend, rgbWrite = t.RgbWrite, auxWrite = t.AuxWrite, alphaToAux = t.AlphaToAux;
        int depthFunc = t.DepthFunc, alphaFunc = t.AlphaFunc, alphaRef = t.AlphaRef;
        uint pin = 0, pout = 0;
        for (int x = startx; x < stopx; x++)
        {
            do
            {
                pin++;
                if (stippleOn && !Stipple(fbz, x, scry, ref t.Stipple)) break;
                int o = rowOff + x * 2;
                if (x < 0 || o < 0) break;
                int destOff = dest + o + 1 < FbBytes ? dest + o : -1;
                int depthOff = depthBase >= 0 && depthBase + o + 1 < FbBytes ? depthBase + o : -1;
                int wfloat = needW ? WFloat(iterw) : 0;
                int depthval = needDepth ? DepthValN(fbz, cp, wfloat, iterz, t.Za) : 0;
                if (depthTest && depthOff >= 0)
                {
                    int dp = depthOff & fbm;
                    if (!Raster3D.Compare(depthFunc, t.DepthFromZa ? (ushort)t.Za : depthval, fb[dp] | fb[dp + 1] << 8)) break;
                }
                Rgba texel = default;
                if (texOn)
                {
                    if (!sendConfig)
                    {
                        int lod0 = t.LodBase0;
                        var t0x = FetchTexelN(ref t, dither, x, iters0, itert0, iterw0, ref lod0);
                        texel = CombineTextureN(ref t, t0x, texel, lod0);
                    }
                    else texel = Rgba.From(0x11);
                }
                var color = ClampedArgb(it, cp);
                if (!CombineColorN(ref t, ref color, cp, fbz, texel, iterz, iterw)) break;
                if (alphaTest && !Raster3D.Compare(alphaFunc, color.A, alphaRef)) break;
                var prefog = color;
                if (fogOn) FogN(ref t, ref color, fbz, cp, wfloat, iterz, iterw, it);
                if (blend && destOff >= 0)
                {
                    int dp = destOff & fbm;
                    AlphaBlendN(ref t, ref color, fbz, x, dither, fb[dp] | fb[dp + 1] << 8, depthOff, prefog);
                }
                if (rgbWrite && destOff >= 0) { int v = dither.Pixel(x, color.R, color.G, color.B), dp = destOff & fbm; fb[dp] = (byte)v; fb[dp + 1] = (byte)(v >> 8); }
                if (auxWrite && depthOff >= 0) { int v = !alphaToAux ? depthval : color.A, dp = depthOff & fbm; fb[dp] = (byte)v; fb[dp + 1] = (byte)(v >> 8); }
                pout++;
            } while (false);
            it.Add(itd);
            iterz += dzdx;
            iterw += iterwd;
            if (texOn) { iters0 += ds; itert0 += dt; iterw0 += dw; }
        }
        t.PixelsIn += pin; t.PixelsOut += pout;
    }

    private static int DepthValN(uint fbz, uint cp, int wfloat, int iterz, uint za)
    {
        int r;
        if ((fbz & (1 << 3)) != 0)
        {
            if ((fbz & (1 << 21)) == 0) r = wfloat;
            else if ((iterz & 0xf0000000) != 0) r = 0;
            else if ((iterz & 0x0ffff000) == 0) r = 0xffff;
            else { int exp = Raster3D.CountLeadingZeros32((uint)iterz) - 4; return ((exp << 12) | ((iterz >> (15 - exp)) ^ 0x1fff)) + 1; }
        }
        else r = ClampedZ(iterz, cp);
        if ((fbz & (1 << 16)) != 0) r = Math.Clamp(r + (short)za, 0, 0xffff);
        return r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint TexelN(ref NativeTri t, uint texbase, int s, int tt)
    {
        var lk = t.Lookup; var tex = t.Tex;
        if (t.TexFmt < 8) return lk[tex[(texbase + (uint)(tt + s)) & TexMask]];
        int p = (int)((texbase + 2 * (uint)(tt + s)) & TexMask) & ~1;
        int texel = tex[p] | tex[p + 1] << 8;
        if (t.TexFmt >= 10 && t.TexFmt <= 12) return lk[texel];
        return (lk[texel & 0xff] & 0xffffff) | (uint)(texel & 0xff00) << 16;
    }

    private static Rgba FetchTexelN(ref NativeTri tx, in Dither dither, int x, double iters, double itert, double iterw, ref int lod)
    {
        uint tmode = tx.TMode;
        int s, t;
        if ((tmode & 1) != 0)
        {
            double recip = 256.0 / iterw;
            s = (int)(iters * recip);
            t = (int)(itert * recip);
            lod -= Raster3D.FastLog2(iterw, 32);
        }
        else
        {
            s = (int)(iters * (1.0 / (1 << 24)));
            t = (int)(itert * (1.0 / (1 << 24)));
        }
        if ((tmode & 8) != 0 && iterw < 0) s = t = 0;
        lod += tx.LodBias;
        if ((tmode & 16) != 0) lod += dither.Raw4x4(x) << 4;
        lod = Math.Min(Math.Max(lod, tx.LodMin), tx.LodMax);
        int ilod = lod >> 8;
        ilod += (~tx.LodMask >> ilod) & 1;
        ilod = Math.Min(ilod, (tx.LodMask & 0x100) != 0 ? 8 : 7);
        uint texbase = tx.LodOffset[ilod];
        int smax = tx.WMask >> ilod, tmax = tx.HMask >> ilod;
        bool clampS = (tmode & 0x40) != 0, clampT = (tmode & 0x80) != 0;
        if ((lod == tx.LodMin && (tmode & 4) == 0) || (lod != tx.LodMin && (tmode & 2) == 0))
        {
            ilod += 8;
            s >>= ilod; t >>= ilod;
            if (clampS) s = Math.Clamp(s, 0, smax);
            if (clampT) t = Math.Clamp(t, 0, tmax);
            s &= smax; t &= tmax; t *= smax + 1;
            return Rgba.From(TexelN(ref tx, texbase, s, t));
        }
        s >>= ilod; t >>= ilod;
        s -= 0x80; t -= 0x80;
        int sfrac = s & BilinearMask, tfrac = t & BilinearMask;
        s >>= 8; t >>= 8;
        int s1 = s + 1, t1 = t + 1;
        if (clampS) { if (s < 0) s = s1 = 0; else if (s >= smax) s = s1 = smax; }
        s &= smax; s1 &= smax;
        if (clampT) { if (t < 0) t = t1 = 0; else if (t >= tmax) t = t1 = tmax; }
        t &= tmax; t1 &= tmax;
        t *= smax + 1; t1 *= smax + 1;
        return Rgba.Bilinear(TexelN(ref tx, texbase, s, t), TexelN(ref tx, texbase, s1, t), TexelN(ref tx, texbase, s, t1), TexelN(ref tx, texbase, s1, t1), sfrac, tfrac);
    }

    private static Rgba CombineTextureN(ref NativeTri tx, in Rgba cLocal, in Rgba cOther, int lod)
    {
        uint tm = tx.TMode;
        Rgba blend = (tm & (1 << 12)) != 0 ? default : cOther;
        blend.A = (tm & (1 << 21)) != 0 ? 0 : cOther.A;
        bool subC = (tm & (1 << 13)) != 0, subA = (tm & (1 << 22)) != 0;
        if (subC || subA)
        {
            Rgba sub = subC ? cLocal : default;
            sub.A = subA ? cLocal.A : 0;
            blend.Sub(sub);
        }
        Rgba f = default;
        switch ((tm >> 14) & 7)
        {
            case 1: f = cLocal; break;
            case 2: f = cOther.SelectAlpha(); break;
            case 3: f = cLocal.SelectAlpha(); break;
            case 4: if (tx.DetailBias > lod) { int v = Math.Min((byte)(((tx.DetailBias - lod) << tx.DetailScale) >> 8), tx.DetailMax); f.SetAll(v); } break;
            case 5: f.SetAll(lod & 0xff); break;
        }
        switch ((tm >> 23) & 7)
        {
            case 1: case 3: f.A = cLocal.A; break;
            case 2: f.A = cOther.A; break;
            case 4: f.A = tx.DetailBias > lod ? Math.Min((byte)(((tx.DetailBias - lod) << tx.DetailScale) >> 8), tx.DetailMax) : 0; break;
            case 5: f.A = lod & 0xff; break;
            default: f.A = 0; break;
        }
        if ((tm & (1 << 17)) == 0) f.Xor(0, 0xff, 0xff, 0xff);
        if ((tm & (1 << 26)) == 0) f.Xor(0xff, 0, 0, 0);
        f.AddImm(1);
        Rgba add = ((tm >> 18) & 3) switch { 1 => cLocal, 2 => cLocal.SelectAlpha(), _ => default };
        add.A = (tm & (3u << 27)) != 0 ? cLocal.A : 0;
        blend.ScaleAddClamp(f, add);
        if ((tm & (1 << 20)) != 0) blend.Xor(0, 0xff, 0xff, 0xff);
        if ((tm & (1 << 29)) != 0) blend.Xor(0xff, 0, 0, 0);
        return blend;
    }

    private static bool ChromaOkN(in Rgba c, uint key, uint range)
    {
        uint col = c.ToArgb();
        if ((range & (1 << 28)) == 0) return ((col ^ key) & 0xffffff) != 0;
        int res = (((int)(col & 0xff) >= (int)(key & 0xff) && (col & 0xff) <= (range & 0xff)) ? 1 : 0) ^ (int)((range >> 24) & 1);
        res <<= 1;
        res |= (((col >> 8) & 0xff) >= ((key >> 8) & 0xff) && ((col >> 8) & 0xff) <= ((range >> 8) & 0xff)) ? 1 : 0; res ^= (int)((range >> 25) & 1);
        res <<= 1;
        res |= (((col >> 16) & 0xff) >= ((key >> 16) & 0xff) && ((col >> 16) & 0xff) <= ((range >> 16) & 0xff)) ? 1 : 0; res ^= (int)((range >> 26) & 1);
        return (range & (1 << 27)) != 0 ? res == 0 : res != 7;
    }

    private static bool CombineColorN(ref NativeTri t, ref Rgba color, uint cp, uint fbz, in Rgba texel, int iterz, long iterw)
    {
        uint color0 = t.Color0, color1 = t.Color1;
        Rgba cOther = (cp & 3) switch { 0 => color, 1 => texel, 2 => Rgba.From(color1), _ => default };
        if ((fbz & 2) != 0 && !ChromaOkN(cOther, t.Key, t.ChromaRange)) return false;
        cOther.A = ((cp >> 2) & 3) switch { 0 => color.A, 1 => texel.A, 2 => (int)(color1 >> 24), _ => 0 };
        if ((fbz & (1 << 13)) != 0 && (cOther.A & 1) == 0) return false;
        Rgba cLocal;
        if ((cp & (1 << 7)) == 0) cLocal = (cp & (1 << 4)) == 0 ? color : Rgba.From(color0);
        else cLocal = (texel.A & 0x80) == 0 ? color : Rgba.From(color0);
        cLocal.A = ((cp >> 5) & 3) switch { 0 => color.A, 1 => (int)(color0 >> 24), 2 => (byte)(ClampedZ(iterz, cp) >> 8), _ => (byte)ClampedW(iterw, cp) };
        Rgba blend = (cp & (1 << 8)) != 0 ? default : cOther;
        blend.A = (cp & (1 << 17)) != 0 ? 0 : cOther.A;
        bool subC = (cp & (1 << 9)) != 0, subA = (cp & (1 << 18)) != 0;
        if (subC || subA)
        {
            Rgba sub = subC ? cLocal : default;
            sub.A = subA ? cLocal.A : 0;
            blend.Sub(sub);
        }
        Rgba f = ((cp >> 10) & 7) switch { 1 => cLocal, 2 => cOther.SelectAlpha(), 3 => cLocal.SelectAlpha(), 4 => texel.SelectAlpha(), 5 => texel, _ => default };
        f.A = ((cp >> 19) & 7) switch { 1 or 3 => cLocal.A, 2 => cOther.A, 4 => texel.A, _ => 0 };
        if ((cp & (1 << 13)) == 0) f.Xor(0, 0xff, 0xff, 0xff);
        if ((cp & (1 << 22)) == 0) f.Xor(0xff, 0, 0, 0);
        Rgba add = ((cp >> 14) & 3) switch { 1 => cLocal, 2 => cLocal.SelectAlpha(), _ => default };
        add.A = (cp & (3u << 23)) != 0 ? cLocal.A : 0;
        f.AddImm(1);
        blend.ScaleAddClamp(f, add);
        if ((cp & (1 << 25)) != 0) blend.Xor(0xff, 0, 0, 0);
        if ((cp & (1 << 16)) != 0) blend.Xor(0, 0xff, 0xff, 0xff);
        color = blend;
        return true;
    }

    private static void FogN(ref NativeTri t, ref Rgba color, uint fbz, uint cp, int wfloat, int iterz, long iterw, in Rgba iterargb)
    {
        uint fog = t.Fog;
        Rgba fc = Rgba.From(t.FogColor);
        if ((fog & (1 << 5)) != 0)
        {
            if ((fog & 4) == 0) { fc.Add(color); fc.Clamp8(); }
        }
        else
        {
            int blend = 0;
            if ((fog & 2) != 0) fc.Zero();
            if ((fog & 4) == 0) fc.Sub(color);
            switch ((fog >> 3) & 3)
            {
                case 0:
                {
                    int fd = wfloat;
                    if ((fbz & (1 << 16)) != 0) fd = Math.Clamp(fd + (short)t.Za, 0, 0xffff);
                    int delta = t.FogDelta[fd >> 10];
                    int dv = (delta & 0xff) * ((fd >> 2) & 0xff);   // Voodoo 1: full delta mask
                    dv >>= 6;
                    dv >>= 4;
                    blend = t.FogBlend[fd >> 10] + dv;
                    break;
                }
                case 1: blend = iterargb.A; break;
                case 2: blend = ClampedZ(iterz, cp) >> 8; break;
                case 3: blend = ClampedW(iterw, cp); break;
            }
            blend++;
            fc.ScaleImmClamp((short)blend);
            if ((fog & 4) == 0) { fc.Add(color); fc.Clamp8(); }
        }
        fc.A = color.A;
        color = fc;
    }

    private static void AlphaBlendN(ref NativeTri t, ref Rgba color, uint fbz, int x, in Dither dither, int dpix, int depthOff, in Rgba prefog)
    {
        uint am = t.Am;
        Rgba dst = Rgba.From(Rgb565[dpix]);
        int da = 0xff;
        if ((fbz & (1 << 18)) != 0) { if (depthOff >= 0) { int dp = depthOff & t.FbMask & ~1; da = t.Fb[dp] | t.Fb[dp + 1] << 8; } else da = 0; dst.A = da; }
        if ((fbz & (1 << 19)) != 0) { int d = dither.Subtract(x); dst.R += d; dst.G += d >> 1; dst.B += d; }
        int sa = color.A, ta;
        Rgba ss = default;
        switch ((am >> 8) & 15)
        {
            case 1: ss.SetAll(sa + 1); break;
            case 2: ss = dst; ss.AddImm(1); break;
            case 3: ss.SetAll(da + 1); break;
            case 4: ss.SetAll(256); break;
            case 5: ss.SetAll(0x100 - sa); break;
            case 6: ss.SetAll(0x100); ss.Sub(dst); break;
            case 7: ss.SetAll(0x100 - da); break;
            case 15: ta = 0x100 - da; if (sa < ta) ta = sa; ss.SetAll(ta + 1); break;
        }
        ss.A = ((am >> 16) & 15) == 4 ? 256 : 0;
        Rgba ds = default;
        switch ((am >> 12) & 15)
        {
            case 1: ds.SetAll(sa + 1); break;
            case 2: ds = color; ds.AddImm(1); break;
            case 3: ds.SetAll(da + 1); break;
            case 4: ds.SetAll(256); break;
            case 5: ds.SetAll(0x100 - sa); break;
            case 6: ds.SetAll(0x100); ds.Sub(color); break;
            case 7: ds.SetAll(0x100 - da); break;
            case 15: ds = prefog; ds.AddImm(1); break;
        }
        ds.A = ((am >> 20) & 15) == 4 ? 256 : 0;
        color.Scale2AddClamp(ss, dst, ds);
    }
}
