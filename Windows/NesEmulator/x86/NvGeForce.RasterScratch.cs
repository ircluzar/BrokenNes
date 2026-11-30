// GeForce FX / GeForce 256: the reusable scratch of the vertex path and the rasterizers (x86 3D speed plan step s05: no heap allocation
// per vertex, triangle or draw), plus the per-draw caches of the Rankine triangle state and the texture fast path.
//
// For the threaded raster (s07): everything in RasterScratch is per raster context. The vertex-side pools (Vin, Vs, Vout, the
// matrices, VpStack, FpBuf) belong to the thread that runs the FIFO; the raster-side ones (ClipPool, PolyA/PolyB, the RTriIn state cache
// RtState*, and the per-pixel arrays still in NvGeForce: _fin, _fr, _fh, _fs, _fcc, _pk, _pkReg, _fres, _fpv, _rcRegA/B, _cbRegA/B,
// _cbuf, _rtex, _rcube) need one copy per worker thread. The swizzle tables (SwzTabs) are static, immutable once built, and shared.
using System;
using System.Collections.Generic;
using System.Numerics;

namespace NesEmulator.X86;

public sealed partial class NvGeForce
{
    private sealed class RasterScratch
    {
        // ---- vertex path (FIFO thread) ----
        public readonly List<float[]> Vin = new();                       // RankineVertices: fetched attribute sets (pooled)
        public readonly List<RVert> Vs = new();                          // RankineFlush: the transformed vertices (pooled)
        public readonly float[] Vout = new float[64];                    // RunVp / FixedFunction output
        public readonly float[] Mv = new float[16], Pj = new float[16], Tm = new float[16];   // FixedFunction matrices
        public readonly float[] CMat = new float[16];                    // Celsius Transform matrix
        public readonly Stack<int> VpStack = new();                      // RunVp call stack
        public readonly FpInsn[] FpBuf = new FpInsn[512];                // LoadFp
        public readonly FpInsn[]?[] FpByLen = new FpInsn[]?[513];        // LoadFp: the program array, one per length
        public float[] FpConst = new float[512 * 4];            // LoadFp: the program's inline constants for the compiled form (per raster context)
        // ---- raster path (one per raster thread) ----
        public readonly List<RVert> ClipPool = new(); public int ClipN;  // RTri: vertices made by clipping / points / lines (reset per flush)
        public List<RVert> PolyA = new(), PolyB = new();                 // RTri: the clip polygon, double-buffered
        // RTriIn per-draw state: valid for one RankineFlush while no triangle wrote into PRAMIN (DMA objects); G() cannot change during a draw
        public bool RtValid; public uint RtInst;
        public RtState Rt;
        public readonly uint[] StF = new uint[8], StB = new uint[8];   // stencil blocks 0x328 (front) / 0x348 (back): enable, write mask, func, ref, mask, 3 ops
    }

    /// <summary>The Rankine triangle state of a draw (all from G() and the DMA objects of the targets).</summary>
    private struct RtState
    {
        public uint Rtf; public int Cfmt, Cbpp; public bool Z16;
        public uint Cbase, Zbase; public int Cpitch, Zpitch;
        public int Rx0, Rw, Ry0, Rh; public uint Sh, Sv;
        public bool Zt, Zw; public uint Zf;
        public bool At; public uint Af; public float Aref;
        public bool Blend; public uint Bs, Bd, Beq, Bcol;
        public uint Keep;
        public bool UseRc;
        public uint Cull, CullFace, FrontWind;
        public bool St2;                                                 // STENCIL_ENABLE(1): two-sided
    }

    private readonly RasterScratch _rs = new();

    /// <summary>Keeps the pools of one huge draw from staying allocated (as _imm: at most 64 K entries kept).</summary>
    private void TrimPools()
    {
        const int Keep = 1 << 16;
        if (_rs.Vin.Count > Keep) _rs.Vin.RemoveRange(Keep, _rs.Vin.Count - Keep);
        if (_rs.Vs.Count > Keep) _rs.Vs.RemoveRange(Keep, _rs.Vs.Count - Keep);
        if (_rs.ClipPool.Count > Keep) _rs.ClipPool.RemoveRange(Keep, _rs.ClipPool.Count - Keep);
    }

    private RVert ClipVert()
    {
        var p = _rs.ClipPool;
        if (_rs.ClipN == p.Count) p.Add(new RVert());
        return p[_rs.ClipN++];
    }

    // ---------------- texture fast path ----------------

    private static readonly bool NoTexFast = Environment.GetEnvironmentVariable("X86_NVTEXSLOW") == "1";   // old per-texel DMA lookups

    /// <summary>Resolves a texture unit's DMA objects once (instead of per texel): a linear VRAM object turns into one VRAM address for
    /// the texture (Addr = page + adjust + Base) and one for the palette. Texels are still read from VRAM live. Valid while PRAMIN does
    /// not change: the rasterizers resolve per draw / triangle and drop to the slow path when a triangle writes into PRAMIN.</summary>
    private void TexResolve(ref Tex t, bool allow)
    {
        t.Fast = t.PalFast = false;
        if (!t.Ok || !allow || NoTexFast) return;
        if (DmaLinear(t.Dma, out bool vr, out uint adj) && vr) { t.Fast = true; t.Addr = adj + t.Base; }
        if (t.Fmt == 0xb && DmaLinear(t.PalDma, out bool pvr, out uint padj) && pvr) { t.PalFast = true; t.PalAddr = padj + t.Pal; }
    }

    /// <summary>True when a triangle's colour or zeta writes (up to row y1, column x1) can reach PRAMIN (the top 1 MB of VRAM) or wrap.</summary>
    private bool WritesReachRamin(uint cbase, int cpitch, int cbpp, uint zbase, int zpitch, int zbpp, int x1, int y1)
    {
        long lim = RaminBase - 4;
        long chi = cbase + (long)y1 * cpitch + (long)x1 * cbpp;
        if (chi > lim) return true;
        if (zpitch != 0 && zbase + (long)y1 * zpitch + (long)x1 * zbpp > lim) return true;
        return false;
    }

    // swizzled (Morton) offsets: Swz(x, y, w, h) == SwzX[x] | SwzY[y] for a power-of-two w x h level (the bits of x and y never share a position)
    private static readonly uint[]?[] SwzTabX = new uint[]?[16 * 16], SwzTabY = new uint[]?[16 * 16];

    private static bool SwzTables(int w, int h, out uint[] tx, out uint[] ty)
    {
        tx = ty = null!;
        if (w <= 0 || h <= 0 || (w & (w - 1)) != 0 || (h & (h - 1)) != 0 || w > 1 << 15 || h > 1 << 15) return false;
        int k = BitOperations.Log2((uint)w) * 16 + BitOperations.Log2((uint)h);
        var x = SwzTabX[k]; var y = SwzTabY[k];
        if (x == null || y == null)
        {
            x = new uint[w]; y = new uint[h];
            for (int i = 0; i < w; i++) x[i] = Swz(i, 0, w, h);
            for (int i = 0; i < h; i++) y[i] = Swz(0, i, w, h);
            System.Threading.Volatile.Write(ref SwzTabY[k], y); System.Threading.Volatile.Write(ref SwzTabX[k], x);   // (raster workers share the tables)
        }
        tx = x; ty = y;
        return true;
    }
}
