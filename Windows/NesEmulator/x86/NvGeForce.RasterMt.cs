// GeForce FX / GeForce 256: the threaded, deferred raster (x86 3D speed plan step s07; design + sync-point audit in
// docs/projects/x86-s07-threaded-raster.md, deviations listed there in section 4).
//
// The emulation thread (the producer) runs every method as before, including the triangle setup (cull, bbox, the triangle counters,
// RtSnap / RcSnap / CbSnap, the texture DMA resolve). Instead of the pixel loops it appends each triangle to a raster batch: the draw
// state copied once per batch, the setup record and the vertices copied per triangle. N worker threads run every published batch in
// order; worker w only draws the rows y with ((y >> BandShift) % N) == w, so every colour / zeta / stencil byte sees one thread and the
// serial read-modify-write order, and the pixels are bit-identical to the synchronous path (each pixel is a function of the draw
// state, its x / y, its own old bytes and texels; cross-pixel register state is checked at LoadFp, see FpReadsUndefined).
//
// A worker's pixel state is a raster context: a second NvGeForce built by the private constructor below. It shares the VGA (video
// memory) and nothing else; it has no graphics state, so G() reads nothing there and every value the pixel code needs comes from the
// batch. Workers only touch the video memory inside the batch footprint (colour + zeta writes, texture + palette reads).
//
// Anything on the producer that reads or writes video memory first calls VSync (or joins): the BAR1 aperture, the A0000 bank window,
// PRAMIN writes, Vram32 / VramW32 / DmaRead8 / DmaWrite8 (push buffers, vertices, fences, notifiers, reports), the 2D engine, clears,
// occlusion queries, scanout (Vga.Render), BIOS video services, save / load states, Reset. Draws that cannot be proved independent
// (writes that can reach PRAMIN or wrap, textures not on the VRAM fast path, a target that aliases itself or its textures, programs that
// read registers before writing them, diagnostics) run on the producer as before, after a full join.
//
// X86_NVTHREADS: unset / 0 / auto = clamp(ProcessorCount - 2, 1, 4) workers; 1 = the synchronous path (no worker, no batch: main's
// code); N = N workers (max 16); d1 = one deferred worker that draws every row (tests deferral without bands).
// Test knobs: X86_NVJOINSTRESS=permille[:seed] (random full joins at every sync point and publish, random worker pauses), X86_NVBAND=shift
// (band height 1 << shift rows, default 4), X86_NVBATCHCAP=n (triangles per batch, default 1024), X86_NVRASTORDER=reverse (each worker
// draws its bands bottom-up), X86_NVSYNCLOG=1 (join counts and wait time by reason at exit).
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace NesEmulator.X86;

/// <summary>A raster worker failed: rethrown on the emulation thread at the next join (no silent fallback).</summary>
public sealed class NvRasterException : Exception
{
    public NvRasterException(string m, Exception inner) : base(m, inner) { }
}

public sealed partial class NvGeForce
{
    // ---------------- configuration ----------------
    private static readonly string? MtEnv = Environment.GetEnvironmentVariable("X86_NVTHREADS");
    /// <summary>Raster workers (0 = synchronous).</summary>
    internal static readonly int RasterWorkers = ParseWorkers(MtEnv);
    private static int ParseWorkers(string? s)
    {
        s = s?.Trim().ToLowerInvariant();
        if (s == "d1") return 1;
        int n;
        if (string.IsNullOrEmpty(s) || s == "auto" || s == "0") n = Math.Clamp(Environment.ProcessorCount - 2, 1, 4);
        else if (!int.TryParse(s, out n)) throw new ArgumentException($"X86_NVTHREADS={s}: a number, auto or d1");
        n = Math.Clamp(n, 1, 16);
        return n == 1 ? 0 : n;
    }
    private static readonly int MtBandShift = int.TryParse(Environment.GetEnvironmentVariable("X86_NVBAND"), out int bs) ? Math.Clamp(bs, 0, 10) : 4;
    private static readonly int MtBatchCap = int.TryParse(Environment.GetEnvironmentVariable("X86_NVBATCHCAP"), out int bc) ? Math.Clamp(bc, 1, 1 << 20) : 1024;
    private static readonly bool MtReverse = Environment.GetEnvironmentVariable("X86_NVRASTORDER") == "reverse";
    private static readonly (int Pm, int Seed) MtStressCfg = ParseStress(Environment.GetEnvironmentVariable("X86_NVJOINSTRESS"));
    private static readonly int MtStressPm = MtStressCfg.Pm, MtStressSeed = MtStressCfg.Seed;
    private static (int, int) ParseStress(string? st)
    {
        if (string.IsNullOrEmpty(st)) return (0, 1);
        var p = st.Split(':');
        return (Math.Clamp(int.Parse(p[0]), 0, 1000), p.Length > 1 ? int.Parse(p[1]) : 1);
    }
    private static readonly bool MtSyncLog = Environment.GetEnvironmentVariable("X86_NVSYNCLOG") == "1";
    private static int _mtLogHooked;

    // ---------------- the raster context (a worker's copy of the pixel state) ----------------
    private readonly NvGeForce? _rasterOwner;
    private NvGeForce(NvGeForce owner)
    {
        _v = owner._v; Chip = owner.Chip; VramBytes = owner.VramBytes; VramMask = owner.VramMask; Aperture = null!; _rasterOwner = owner;
    }

    private RPool? _mt; private bool _mtChecked;
    /// <summary>The worker pool, made at the first draw when threads are on and no diagnostics that need the serial order are.</summary>
    private RPool? Mt
    {
        get
        {
            if (_mtChecked) return _mt;
            _mtChecked = true;
            if (RasterWorkers > 0 && _rasterOwner == null && OpLog == null && TexDumpDir == null && !DrawTrace && !NoRaster)
                _mt = new RPool(this, MtEnv?.Trim().ToLowerInvariant() == "d1" ? 1 : RasterWorkers);
            return _mt;
        }
    }

    /// <summary>The guest gets the CPU back (end of a pusher run): sleeping workers take what is queued.</summary>
    private void RasterKick() { var p = _mt; if (p != null && p.Busy) p.Wake(); }

    /// <summary>True while raster batches may still be running.</summary>
    public bool RasterBusy => _mt is { Busy: true };

    /// <summary>Waits until every queued raster batch has drawn (no-op when nothing is queued).</summary>
    public void RasterJoin(string reason = "ext") { _mt?.Join(reason); }
    /// <summary>Diagnostics (PcProbe.cs): raster batches published, and triangles drawn on the emulation thread after a join.</summary>
    public long RasterPublished => _mt?.Published ?? 0;
    public long RasterSyncTris => _mt?.SyncTris ?? 0;

    /// <summary>The producer reads (write = false) or writes VRAM bytes [lo, hi): waits for the batches that touch them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void VSync(long lo, long hi, bool write, string reason)
    {
        var p = _mt;
        if (p != null && p.Busy) p.Sync(lo, hi, write, reason);
    }

    // ---------------- batches ----------------
    private struct WReg { public long Lo, Hi; public long Base; public int Pitch; }
    private struct RRange { public long Lo, Hi; }

    /// <summary>The Rankine triangle setup the pixel loop needs (besides the draw state _rs.Rt).</summary>
    private struct RSet
    {
        public int X0, X1, Y0, Y1; public float Inv; public int FinMask;
        public bool St; public uint SWm, SFn, SRef, SMsk, SOpF, SOpZf, SOpZp;
        public RVert A, B, C;
    }

    private sealed class RBatch
    {
        public int Kind;           // 0 Rankine, 1 Celsius
        public uint Inst; public long Key; public long Seq;
        // ---- Rankine draw state ----
        public RtState Rt;
        public Tex[] RTex = new Tex[16]; public bool[] RCube = new bool[16]; public bool[] PassTc = new bool[4];
        public readonly Dictionary<int, FpInsn[]> FpByLen = new();
        public FpInsn[] Fp = Array.Empty<FpInsn>(); public float[] FpConst = new float[64];
        public int FpFinMask; public bool FpPacks, FpFetchOnly; public FpJit? FpJit;
        public uint RcsEn, RcsFogc, RcsF0, RcsF1; public bool RcsFog; public Vec4 RcsC0, RcsC1;
        public uint[] RcsInA = new uint[8], RcsInC = new uint[8], RcsOutA = new uint[8], RcsOutC = new uint[8];
        public Vec4[] RcsK0 = new Vec4[8], RcsK1 = new Vec4[8]; public float[] RcsK = new float[76];
        public RcFn? RcsFnZ, RcsFnN; public bool RcsFnZt, RcsFnNt; public RcFpFn? RcsFnF0, RcsFnF1; public bool RcsFnFt0, RcsFnFt1;
        public RSet[] RT = new RSet[8]; public int NR;
        public readonly List<RVert> VPool = new(); public int NV;
        // ---- Celsius draw state ----
        public Vec4 CbsC0, CbsC1, CbsBc; public uint CbsF0, CbsF1, CbsSf, CbsDf, CbsEq;
        public uint[] CbsInA = new uint[2], CbsInC = new uint[2], CbsOutA = new uint[2], CbsOutC = new uint[2];
        public float[] CbsK = new float[72]; public RcFn? CbsFn; public bool CbsFnT;
        public CSet[] CT = new CSet[4]; public int NC;
        public uint CTex0, CTex1; public bool CTexSet;
        public ClrRec Clr;                                 // kind 2: a clear (NC = 1); kind 3: a 2D fill (X0 / W / Y0 / H / V)
        public Surf Fill;
        // ---- footprint ----
        public bool AllSync; public long PixEst;
        public WReg Col, Zeta; public bool HasCol, HasZeta;
        public readonly List<RRange> Reads = new();
        public readonly List<long> Deps = new();
        public int Count => Kind == 0 ? NR : NC;   // (Celsius: triangles; clear: 1)

        public void Reset(int kind, uint inst, long key, long seq)
        {
            Kind = kind; Inst = inst; Key = key; Seq = seq;
            // (a slot keeps what its biggest batch needed: trimmed, so 4096 slots of rare big draws do not keep gigabytes)
            if (VPool.Count > 192) VPool.RemoveRange(192, VPool.Count - 192);
            if (RT.Length > 256) RT = new RSet[64];
            if (CT.Length > 256) CT = new CSet[16];
            NR = NC = NV = 0; AllSync = false; PixEst = 0; HasCol = HasZeta = false; Reads.Clear(); Deps.Clear(); CTexSet = false;
        }

        public RVert CopyVert(RVert v, int mask)
        {
            if (NV == VPool.Count) VPool.Add(new RVert());
            var r = VPool[NV++];
            r.X = v.X; r.Y = v.Y; r.Z = v.Z; r.Iw = v.Iw;
            for (int m = mask & 0xffe; m != 0; m &= m - 1)
            {
                int s = System.Numerics.BitOperations.TrailingZeroCount(m), o = (s <= 3 ? s + 2 : s + 4) * 4;
                r.Var[o] = v.Var[o]; r.Var[o + 1] = v.Var[o + 1]; r.Var[o + 2] = v.Var[o + 2]; r.Var[o + 3] = v.Var[o + 3];
            }
            return r;
        }

        public void AddRead(long lo, long hi) { foreach (var r in Reads) if (r.Lo == lo && r.Hi == hi) return; Reads.Add(new RRange { Lo = lo, Hi = hi }); }

        public bool ReadsOverlap(long lo, long hi) { foreach (var r in Reads) if (r.Lo < hi && lo < r.Hi) return true; return false; }
    }

    // ---------------- footprints ----------------
    private static int NextPow2(int v) => v <= 1 ? 1 : (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)v);

    /// <summary>The VRAM bytes a texture unit's texel and palette reads can touch (an over-estimate; the whole VRAM when it could wrap).
    /// False when the unit reads outside the VRAM fast path (system memory / paged DMA objects): such draws run synchronously.</summary>
    private bool TexFoot(in Tex t, bool cube, RBatch b)
    {
        if (!t.Ok) return true;
        if (!t.Fast || (t.Fmt == 0xb && !t.PalFast)) return false;
        long size;
        int bpp = t.Bpp != 0 ? t.Bpp : TexBpp(t.Fmt);
        if (t.Rect) size = (long)Math.Max(1, t.H) * Math.Max(t.Pitch, t.W * bpp);
        else
        {
            long pow = 0, real = 0; int w = t.W, h = t.H;
            for (int l = 0; l < Math.Max(1, t.Levels); l++)
            {
                pow += LevelBytes(t.Fmt, NextPow2(w), NextPow2(h)); real += LevelBytes(t.Fmt, w, h);
                w = Math.Max(1, w >> 1); h = Math.Max(1, h >> 1);
            }
            size = pow;
            if (cube) { long face = (real + CubeAlign - 1) & ~(long)(CubeAlign - 1); size = 6 * face + pow; }
        }
        size += 16;
        long lo = t.Addr, hi = lo + size;
        if (hi > VramBytes) { lo = 0; hi = VramBytes; }
        b.AddRead(lo, hi);
        if (t.Fmt == 0xb)
        {
            long pl = t.PalAddr, ph = pl + 256 * 4 + 8;
            if (ph > VramBytes) { pl = 0; ph = VramBytes; }
            b.AddRead(pl, ph);
        }
        return true;
    }

    /// <summary>One triangle's colour / zeta rows into the batch (false: it cannot be drawn by the bands: aliasing, wrap, feedback).</summary>
    private bool AddTriWrites(RBatch b, long cbase, int cpitch, int cbpp, long zbase, int zpitch, int zbpp, bool zuse, int x1, int y0, int y1, bool ramin)
    {
        long lim = VramBytes - 4;
        if (cpitch < (long)(x1 + 1) * cbpp) return false;
        long cl = cbase + (long)y0 * cpitch, ch = cbase + (long)y1 * cpitch + (long)(x1 + 1) * cbpp;
        if (ch > lim) return false;
        long zl = 0, zh = 0;
        if (zuse)
        {
            if (zpitch < (long)(x1 + 1) * zbpp) return false;
            zl = zbase + (long)y0 * zpitch; zh = zbase + (long)y1 * zpitch + (long)(x1 + 1) * zbpp;
            if (zh > lim) return false;
        }
        // the batch's colour and zeta ranges with this triangle (one layout per batch)
        if (b.HasCol && (b.Col.Base != cbase || b.Col.Pitch != cpitch)) return false;
        if (zuse && b.HasZeta && (b.Zeta.Base != zbase || b.Zeta.Pitch != zpitch)) return false;
        long ncl = b.HasCol ? Math.Min(b.Col.Lo, cl) : cl, nch = b.HasCol ? Math.Max(b.Col.Hi, ch) : ch;
        bool hz = b.HasZeta || zuse;
        long nzl = zuse ? (b.HasZeta ? Math.Min(b.Zeta.Lo, zl) : zl) : b.Zeta.Lo, nzh = zuse ? (b.HasZeta ? Math.Max(b.Zeta.Hi, zh) : zh) : b.Zeta.Hi;
        if (hz && ncl < nzh && nzl < nch) return false;                       // colour and zeta share bytes
        if (b.ReadsOverlap(ncl, nch) || (hz && b.ReadsOverlap(nzl, nzh))) return false;   // the draw samples its own target
        if (ramin) foreach (long d in b.Deps) if ((d < ch && cl < d + 4) || (zuse && d < zh && zl < d + 4)) return false;   // a DMA object word the draw reads
        b.Col = new WReg { Lo = ncl, Hi = nch, Base = cbase, Pitch = cpitch }; b.HasCol = true;
        if (hz) { b.Zeta = new WReg { Lo = nzl, Hi = nzh, Base = zuse ? zbase : b.Zeta.Base, Pitch = zuse ? zpitch : b.Zeta.Pitch }; b.HasZeta = true; }
        return true;
    }

    // ---------------- Rankine: batch state ----------------
    private long _rtEpoch;

    private void MtFillRankine(RBatch b, uint inst)
    {
        b.Rt = _rs.Rt;
        Array.Copy(_rtex, b.RTex, 16); Array.Copy(_rcube, b.RCube, 16); Array.Copy(_passTc, b.PassTc, 4);
        int nf = _fp.Length;
        if (!b.FpByLen.TryGetValue(nf, out var fp)) b.FpByLen[nf] = fp = new FpInsn[nf];
        Array.Copy(_fp, fp, nf); b.Fp = fp;
        if (b.FpConst.Length < nf * 4) b.FpConst = new float[Math.Max(nf * 4, b.FpConst.Length * 2)];
        Array.Copy(_rs.FpConst, b.FpConst, nf * 4);
        b.FpFinMask = _fpFinMask; b.FpPacks = _fpPacks; b.FpFetchOnly = _fpFetchOnly; b.FpJit = _fpJit;
        if (inst != _rcsInst || _gVer != _rcsVer) RcSnap(inst);
        b.RcsEn = _rcsEn; b.RcsFogc = _rcsFogc; b.RcsF0 = _rcsF0; b.RcsF1 = _rcsF1; b.RcsFog = _rcsFog; b.RcsC0 = _rcsC0; b.RcsC1 = _rcsC1;
        Array.Copy(_rcsInA, b.RcsInA, 8); Array.Copy(_rcsInC, b.RcsInC, 8); Array.Copy(_rcsOutA, b.RcsOutA, 8); Array.Copy(_rcsOutC, b.RcsOutC, 8);
        Array.Copy(_rcsK0, b.RcsK0, 8); Array.Copy(_rcsK1, b.RcsK1, 8); Array.Copy(_rcsK, b.RcsK, _rcsK.Length);
        b.RcsFnZ = _rcsFnZ; b.RcsFnN = _rcsFnN; b.RcsFnZt = _rcsFnZt; b.RcsFnNt = _rcsFnNt;
        b.RcsFnF0 = _rcsFnF[0]; b.RcsFnF1 = _rcsFnF[1]; b.RcsFnFt0 = _rcsFnFt[0]; b.RcsFnFt1 = _rcsFnFt[1];
    }

    /// <summary>A raster context takes a Rankine batch's draw state (references: the batch is not changed while it is in flight).</summary>
    private void MtLoadRankine(RBatch b)
    {
        _rs.Rt = b.Rt; _rtex = b.RTex; _rcube = b.RCube; _passTc = b.PassTc;
        _fp = b.Fp; _rs.FpConst = b.FpConst; _fpFinMask = b.FpFinMask; _fpPacks = b.FpPacks; _fpFetchOnly = b.FpFetchOnly; _fpJit = b.FpJit;
        _rcsInst = b.Inst; _rcsVer = _gVer;
        _rcsEn = b.RcsEn; _rcsFogc = b.RcsFogc; _rcsF0 = b.RcsF0; _rcsF1 = b.RcsF1; _rcsFog = b.RcsFog; _rcsC0 = b.RcsC0; _rcsC1 = b.RcsC1;
        _rcsInA = b.RcsInA; _rcsInC = b.RcsInC; _rcsOutA = b.RcsOutA; _rcsOutC = b.RcsOutC; _rcsK0 = b.RcsK0; _rcsK1 = b.RcsK1; _rcsK = b.RcsK;
        _rcsFnZ = b.RcsFnZ; _rcsFnN = b.RcsFnN; _rcsFnZt = b.RcsFnZt; _rcsFnNt = b.RcsFnNt;
        _rcsFnF[0] = b.RcsFnF0; _rcsFnF[1] = b.RcsFnF1; _rcsFnFt[0] = b.RcsFnFt0; _rcsFnFt[1] = b.RcsFnFt1;
    }

    /// <summary>The threaded path of RTriIn after the setup: queue the triangle, or draw it here after a full join.</summary>
    private void MtRankineTri(RPool p, uint inst, RVert a, RVert b, RVert c, ref RSet q, bool ramin)
    {
        p.Tris++;
        if (OpLog == null)
        {
            var bt = p.Open(0, inst, _rtEpoch, out bool fresh);
            if (fresh)
            {
                MtFillRankine(bt, inst);
                if (ramin) for (int u = 0; u < 16; u++) if (bt.RTex[u].Ok) TexResolve(ref bt.RTex[u], true);   // (as the RtSnap before this triangle had them)
                MtFootRankine(bt, inst);
            }
            ref readonly var s = ref _rs.Rt;
            int zbpp = s.Z16 ? 2 : 4;
            bool zuse = s.Zpitch > 0 && (s.Zt || q.St);
            p.LastWhy = bt.AllSync ? (_fpUndef && !s.UseRc ? "tri-fpundef" : "tri-tex") : "tri-stress";
            if (!bt.AllSync && !p.Stress() && (p.LastWhy = "tri-writes") != null
                && AddTriWrites(bt, s.Cbase, s.Cpitch, s.Cbpp, s.Zbase, s.Zpitch, zbpp, zuse, q.X1, q.Y0, q.Y1, ramin))
            {
                if (ramin)
                {   // writes into the top MB that miss every DMA object word this draw reads: the RtSnap the next triangle would take gives the same
                    // state, so the snapshot stays (the textures back on the fast path, as RtSnap resolves them)
                    for (int u = 0; u < 16; u++) if (_rtex[u].Ok) TexResolve(ref _rtex[u], true);
                    _rs.RtValid = true;
                }
                if (bt.NR == bt.RT.Length) Array.Resize(ref bt.RT, bt.NR * 2);
                q.A = bt.CopyVert(a, q.FinMask); q.B = bt.CopyVert(b, q.FinMask); q.C = bt.CopyVert(c, q.FinMask);
                bt.RT[bt.NR++] = q; bt.PixEst += (long)(q.X1 - q.X0 + 1) * (q.Y1 - q.Y0 + 1);
                if (bt.NR >= MtBatchCap) p.PublishOpen();
                return;
            }
        }
        p.SyncTris++;
        p.Join(OpLog != null ? "tri-log" : ramin ? p.LastWhy + "-ramin" : p.LastWhy);
        if (PcProbe.NoPix) return;   // (X86_NVNOPIX: the ceiling test, PcProbe.cs)
        RPix(inst, a, b, c, ref q, q.Y0, q.Y1);
    }

    /// <summary>A fresh Rankine batch's footprint: every unit the draw can sample, and the DMA object words the draw's snapshot reads.</summary>
    private void MtFootRankine(RBatch b, uint inst)
    {
        bool ok = true;
        for (int u = 0; u < 16; u++)
        {
            ok &= TexFoot(b.RTex[u], b.RCube[u], b);
            if (b.RTex[u].Ok) { DepDma(b, b.RTex[u].Dma, 0); if (b.RTex[u].Fmt == 0xb) DepDma(b, b.RTex[u].PalDma, 0); }
        }
        DepDma(b, G(inst, 0x194 | 0x8000), G(inst, 0x210)); DepDma(b, G(inst, 0x198 | 0x8000), G(inst, 0x214));
        if (!b.Rt.UseRc && _fpUndef) ok = false;
        b.AllSync = !ok;
    }

    /// <summary>The PRAMIN words DmaAddr(obj, off) / DmaLinear(obj) read, as VRAM addresses (a draw whose writes reach the top MB must miss them).</summary>
    private void DepDma(RBatch b, uint obj, uint off)
    {
        if (obj == 0) return;
        int w0 = RaminVram(obj & ~3u); b.Deps.Add(w0);
        uint v0 = BitConverter.ToUInt32(_v.Ram, w0);
        b.Deps.Add(RaminVram(((v0 & 0x2000) != 0 ? obj + 8 : obj + 8 + ((off + (v0 >> 20)) >> 12) * 4) & ~3u));
        if ((v0 & 0x2000) == 0) b.Deps.Add(RaminVram((obj + 8) & ~3u));   // (DmaLinear reads it too)
    }

    // ---------------- Celsius: batch state ----------------
    private void MtFillCelsius(RBatch b)
    {
        b.CbsC0 = _cbsC0; b.CbsC1 = _cbsC1; b.CbsBc = _cbsBc; b.CbsF0 = _cbsF0; b.CbsF1 = _cbsF1; b.CbsSf = _cbsSf; b.CbsDf = _cbsDf; b.CbsEq = _cbsEq;
        Array.Copy(_cbsInA, b.CbsInA, 2); Array.Copy(_cbsInC, b.CbsInC, 2); Array.Copy(_cbsOutA, b.CbsOutA, 2); Array.Copy(_cbsOutC, b.CbsOutC, 2);
        Array.Copy(_cbsK, b.CbsK, _cbsK.Length); b.CbsFn = _cbsFn; b.CbsFnT = _cbsFnT;
    }

    private void MtLoadCelsius(RBatch b)
    {
        _cbsInst = b.Inst; _cbsVer = _gVer;
        _cbsC0 = b.CbsC0; _cbsC1 = b.CbsC1; _cbsBc = b.CbsBc; _cbsF0 = b.CbsF0; _cbsF1 = b.CbsF1; _cbsSf = b.CbsSf; _cbsDf = b.CbsDf; _cbsEq = b.CbsEq;
        _cbsInA = b.CbsInA; _cbsInC = b.CbsInC; _cbsOutA = b.CbsOutA; _cbsOutC = b.CbsOutC; _cbsK = b.CbsK; _cbsFn = b.CbsFn; _cbsFnT = b.CbsFnT;
    }

    private void MtCelsiusTri(RPool p, uint inst, ref CSet s, bool ramin)
    {
        p.Tris++;
        if (OpLog == null)
        {
            var t0 = s.T0; var t1 = s.T1;
            if (ramin) { TexResolve(ref t0, true); TexResolve(ref t1, true); }   // (the fast path, valid while the writes miss the DMA objects: checked below)
            if (inst != _cbsInst || _gVer != _cbsVer) CbSnap(inst);
            var bt = p.Open(1, inst, _cbsVer, out bool fresh);
            if (!fresh && (!bt.CTexSet || bt.CTex0 != TexKey(t0) || bt.CTex1 != TexKey(t1))) { p.PublishOpen(); bt = p.Open(1, inst, _cbsVer, out fresh); }
            if (fresh)
            {
                MtFillCelsius(bt);
                bt.AllSync = !TexFoot(t0, false, bt) | !TexFoot(t1, false, bt);
                bt.CTex0 = TexKey(t0); bt.CTex1 = TexKey(t1); bt.CTexSet = true;
                if (t0.Ok) { DepDma(bt, t0.Dma, 0); if (t0.Fmt == 0xb) DepDma(bt, t0.PalDma, 0); }
                if (t1.Ok) { DepDma(bt, t1.Dma, 0); if (t1.Fmt == 0xb) DepDma(bt, t1.PalDma, 0); }
                DepDma(bt, G(inst, 0x194 | 0x8000), G(inst, 0x210)); DepDma(bt, G(inst, 0x198 | 0x8000), G(inst, 0x214));
            }
            bool zuse = s.Zpitch != 0 && (s.ZTest || s.ZWrite || s.STest);
            p.LastWhy = bt.AllSync ? "tri-tex" : "tri-stress";
            if (!bt.AllSync && !p.Stress() && (p.LastWhy = "tri-writes") != null
                && AddTriWrites(bt, s.Cbase, s.Cpitch, s.Cbpp, s.Zbase, s.Zpitch, s.Z16 ? 2 : 4, zuse, s.MaxX, s.MinY, s.MaxY, ramin))
            {
                if (bt.NC == bt.CT.Length) Array.Resize(ref bt.CT, bt.NC * 2);
                ref var d = ref bt.CT[bt.NC++];
                d = s; d.T0 = t0; d.T1 = t1; bt.PixEst += (long)(s.MaxX - s.MinX + 1) * (s.MaxY - s.MinY + 1);
                if (bt.NC >= MtBatchCap) p.PublishOpen();
                return;
            }
        }
        p.SyncTris++;
        p.Join(OpLog != null ? "tri-log" : ramin ? p.LastWhy + "-ramin" : p.LastWhy);
        CPix(inst, ref s, s.MinY, s.MaxY);
    }

    // ---------------- clears ----------------
    private long _clrKey;

    /// <summary>A Rankine clear as a batch of its own (false: it cannot be drawn by the bands; the caller joins and clears).</summary>
    private bool MtClear(RPool p, uint inst, ref ClrRec c)
    {
        if (p.Stress() || c.X0 < 0 || c.Y0 < 0) return false;
        bool col = (c.What & 0xf0) != 0, zeta = (c.What & 3) != 0;
        if (!col && !zeta) return true;
        var bt = p.Open(2, inst, --_clrKey, out _);
        int x1 = c.X0 + c.W - 1, y1 = c.Y0 + c.H - 1, zbpp = c.Z16 ? 2 : 4;
        bool ok = col ? AddTriWrites(bt, c.B, c.Pitch, c.Bpp, c.Zb, c.ZPitch, zbpp, zeta, x1, c.Y0, y1, false)
                      : AddTriWrites(bt, c.Zb, c.ZPitch, zbpp, 0, 0, 0, false, x1, c.Y0, y1, false);   // (zeta only: tracked as the batch's one target)
        if (!ok) { bt.NC = 0; p.PublishOpen(); return false; }   // (empty: dropped)
        bt.Clr = c; bt.NC = 1; bt.PixEst = (long)c.W * c.H;
        p.PublishOpen();
        return true;
    }

    /// <summary>A 2D SRCCOPY rectangle fill (GDI) as a batch of its own, behind the in-flight draws (false: the caller syncs and fills).</summary>
    private bool MtFill(RPool p, uint inst, in Surf d, int xs, int xe, int ys, int ye, uint col)
    {
        if (p.Stress() || xs < 0 || ys < 0) return false;
        var bt = p.Open(3, inst, --_clrKey, out _);
        if (!AddTriWrites(bt, d.Base, d.Pitch, d.Bpp, 0, 0, 0, false, xe - 1, ys, ye - 1, false)) { p.PublishOpen(); return false; }   // (empty: dropped)
        bt.Fill = d; bt.Clr = new ClrRec { X0 = xs, W = xe - xs, Y0 = ys, H = ye - ys, V = col }; bt.NC = 1; bt.PixEst = (long)(xe - xs) * (ye - ys);
        p.PublishOpen();
        return true;
    }

    // a texture's identity for the Celsius batch key (a batch keeps one footprint)
    private static uint TexKey(in Tex t) => !t.Ok ? 0 : (t.Addr * 2654435761u) ^ (uint)t.Fmt ^ (uint)(t.W << 8) ^ (uint)(t.H << 20) ^ (uint)t.Levels * 97u ^ (t.PalAddr * 40503u) ^ (t.Fast ? 1u : 0) ^ (uint)t.Pitch * 7919u;

    // ---------------- R1: fragment programs that read a register before writing it ----------------
    private bool _fpUndef;
    private readonly bool[] _fpDefR = new bool[256], _fpDefH = new bool[256];

    /// <summary>True when the program can read an R / H register component that is not written earlier in the same pixel (and not
    /// cleared per pixel: R0-R3, H0-H7): its value would be the previous pixel's in this context, which depends on the scan order.</summary>
    private bool FpReadsUndefined(FpInsn[] fp)
    {
        var dr = _fpDefR; var dh = _fpDefH;
        for (int i = 0; i < 256; i++) { dr[i] = i < 16; dh[i] = i < 32; }
        foreach (var f in fp)
        {
            int op = (int)(f.W0 >> 24) & 0x3f;
            for (int k = 0; k < 3; k++)
            {
                uint w = k == 0 ? f.W1 : k == 1 ? f.W2 : f.W3;
                if ((w & 3) is 1 or 2) continue;   // (input / constant; types 0 and 3 read a register, as in FpSrc and the compiled Src)
                int idx = (int)(w >> 2) & 63; var d = (w & 0x100) != 0 ? dh : dr;
                for (int c = 0; c < 4; c++) if (!d[idx * 4 + ((int)(w >> (9 + 2 * c)) & 3)]) return true;
            }
            if (op == 0x12) continue;                                               // KIL: no destination
            if (op is 0x2e or 0x2f or 0x27 or 0x13) { if ((f.W0 & 1) != 0) break; continue; }   // packs: into the pack slots, not registers
            int mask = (int)(f.W0 >> 9) & 15, cnd = (int)(f.W1 >> 18) & 7, di = (int)(f.W0 >> 1) & 63;
            bool half = (f.W0 & 0x80) != 0;
            if (cnd == 7)
                for (int c = 0; c < 4; c++)
                {
                    if ((mask & (1 << c)) == 0) continue;
                    if (half) { dh[di * 4 + c] = true; if ((di & 1) == 0) dr[(di >> 1) * 4 + c] = true; }
                    else { dr[di * 4 + c] = true; if (di < 32) dh[di * 2 * 4 + c] = true; }
                }
            if ((f.W0 & 1) != 0) break;
        }
        return false;
    }

    /// <summary>A set of byte ranges kept sorted and disjoint (overlapping or touching ranges merge): O(log n) overlap test.</summary>
    private sealed class Ivs
    {
        private long[] _lo = new long[64], _hi = new long[64]; private int _n;
        public void Clear() => _n = 0;
        private int First(long a) { int l = 0, h = _n; while (l < h) { int m = (l + h) >> 1; if (_hi[m] < a) l = m + 1; else h = m; } return l; }   // first with hi >= a
        public bool Overlaps(long a, long b) { int i = First(a); if (i < _n && _hi[i] == a) i++; return i < _n && _lo[i] < b; }
        public void Add(long a, long b)
        {
            int i = First(a), j = i; long na = a, nb = b;
            while (j < _n && _lo[j] <= nb) { if (_lo[j] < na) na = _lo[j]; if (_hi[j] > nb) nb = _hi[j]; j++; }
            if (j - i == 1 && _lo[i] == na && _hi[i] == nb) return;
            int d = 1 - (j - i);
            if (_n + d > _lo.Length) { Array.Resize(ref _lo, _lo.Length * 2); Array.Resize(ref _hi, _hi.Length * 2); }
            if (d != 0) { Array.Copy(_lo, j, _lo, j + d, _n - j); Array.Copy(_hi, j, _hi, j + d, _n - j); }
            _lo[i] = na; _hi[i] = nb; _n += d;
        }
    }

    // ---------------- the pool ----------------
    private sealed class RPool
    {
        private const int Pad = 16, SpinIters = 64, IdleMs = 2000;
        private static readonly int Ring = int.TryParse(Environment.GetEnvironmentVariable("X86_NVRING"), out int rg) ? Math.Clamp(rg, 2, 1 << 16) : 4096;
        private readonly NvGeForce _o;
        public readonly int N;
        private readonly NvGeForce[] _ctx;
        private readonly RBatch?[] _ring = new RBatch?[Ring];   // (X86_NVRING: batches in flight at most, default 4096)
        private long _tail;                                  // batches published
        private readonly long[] _done;                       // per worker (padded): batches it has finished
        private readonly int[] _sleep;
        private readonly ManualResetEventSlim[] _wake;
        private readonly bool[] _alive;
        private readonly object _lk = new();
        private readonly ManualResetEventSlim _doneEv = new(false);
        private int _pw;                                     // the producer waits on _doneEv
        private long _pwTarget;                              // ... until every worker has done this many
        private Exception? _err;
        public bool Busy;                                    // (producer only) batches published and maybe not finished
        public bool RaminHot;                                // in-flight writes reach the top MB (PRAMIN): the producer's PRAMIN reads sync too
        private RBatch? _open;
        private readonly List<WReg> _iw = new();             // in-flight writes / reads (producer only)
        private readonly Ivs _ir = new();
        private uint _rng;
        public long Tris, SyncTris, Published;
        public string LastWhy = "tri";

        public RPool(NvGeForce owner, int n)
        {
            _o = owner; N = n;
            _ctx = new NvGeForce[n]; _done = new long[n * Pad]; _sleep = new int[n * Pad]; _wake = new ManualResetEventSlim[n]; _alive = new bool[n];
            for (int w = 0; w < n; w++) { _ctx[w] = new NvGeForce(owner); _wake[w] = new ManualResetEventSlim(false); }
            _rng = (uint)(MtStressSeed * 2654435761u) | 1;
            lock (Pools) Pools.Add(new WeakReference<RPool>(this));
            if (MtSyncLog && Interlocked.Exchange(ref _mtLogHooked, 1) == 0) AppDomain.CurrentDomain.ProcessExit += (_, _) => PrintLog();
        }

        // ---- stress ----
        private uint Rand() { _rng ^= _rng << 13; _rng ^= _rng >> 17; _rng ^= _rng << 5; return _rng; }
        /// <summary>X86_NVJOINSTRESS: true with the given probability (the caller then joins / draws synchronously).</summary>
        public bool Stress() => MtStressPm != 0 && Rand() % 1000 < MtStressPm;

        private long MinDone()
        {
            long m = long.MaxValue;
            for (int w = 0; w < N; w++) { long d = Volatile.Read(ref _done[w * Pad]); if (d < m) m = d; }
            return m;
        }

        /// <summary>The batch being filled, when it has this kind / object / key; else a new one (the old one published).</summary>
        public RBatch Open(int kind, uint inst, long key, out bool fresh)
        {
            var b = _open;
            if (b != null && b.Kind == kind && b.Inst == inst && b.Key == key) { fresh = false; return b; }
            PublishOpen();
            long seq = _tail;
            if (seq - Ring + 1 > 0) WaitDone(seq - Ring + 1, "ring");   // the slot's last batch has drawn everywhere
            b = _ring[seq % Ring] ??= new RBatch();
            b.Reset(kind, inst, key, seq);
            _open = b; fresh = true;
            return b;
        }

        public void PublishOpen()
        {
            var b = _open;
            if (b == null) return;
            _open = null;
            if (b.Count == 0) return;
            if (Busy && (Conflicts(b) || Stress())) JoinPublished("conflict");
            AddInflight(b);
            Published++;
            Interlocked.Exchange(ref _tail, _tail + 1);   // (awake workers take it at once)
            EnsureAlive(false);
            _pendPix += b.PixEst;
            if (_pendPix >= WakePix) Wake();             // sleeping workers only for enough work (a wake costs more than a small batch)
            Busy = true;
        }

        private long _pendPix;
        private static readonly long WakePix = long.TryParse(Environment.GetEnvironmentVariable("X86_NVWAKEPIX"), out long wp) ? wp : 8192;

        /// <summary>Wakes the sleeping workers (the producer, after publishing enough work, or before it waits).</summary>
        public void Wake()
        {
            _pendPix = 0;
            for (int w = 0; w < N; w++) if (Volatile.Read(ref _sleep[w * Pad]) != 0 && Interlocked.CompareExchange(ref _sleep[w * Pad], 0, 1) == 1) _wake[w].Set();
        }

        /// <summary>Starts the worker threads that are not running (they end after IdleMs without work). locked: always take the lock.</summary>
        private void EnsureAlive(bool locked)
        {
            if (!locked) { bool all = true; for (int w = 0; w < N; w++) all &= Volatile.Read(ref _alive[w]); if (all) return; }
            lock (_lk)
                for (int w = 0; w < N; w++)
                    if (!_alive[w])
                    {
                        Volatile.Write(ref _alive[w], true); int ww = w;
                        new Thread(() => Worker(ww)) { IsBackground = true, Name = "nvraster-" + w }.Start();
                    }
        }

        private bool Conflicts(RBatch b)
        {
            foreach (var r in b.Reads) foreach (var q in _iw) if (q.Lo < r.Hi && r.Lo < q.Hi) return true;
            for (int k = 0; k < 2; k++)
            {
                if (k == 0 ? !b.HasCol : !b.HasZeta) continue;
                var x = k == 0 ? b.Col : b.Zeta;
                if (_ir.Overlaps(x.Lo, x.Hi)) return true;
                foreach (var q in _iw) if (q.Lo < x.Hi && x.Lo < q.Hi && (q.Base != x.Base || q.Pitch != x.Pitch)) return true;
            }
            return false;
        }

        private void AddInflight(RBatch b)
        {
            for (int k = 0; k < 2; k++)
            {
                if (k == 0 ? !b.HasCol : !b.HasZeta) continue;
                var x = k == 0 ? b.Col : b.Zeta;
                int i = _iw.FindIndex(q => q.Base == x.Base && q.Pitch == x.Pitch);
                if (i >= 0) { var q = _iw[i]; q.Lo = Math.Min(q.Lo, x.Lo); q.Hi = Math.Max(q.Hi, x.Hi); _iw[i] = q; }
                else _iw.Add(x);
                if (x.Hi > _o.RaminBase - 4) RaminHot = true;
            }
            foreach (var r in b.Reads) _ir.Add(r.Lo, r.Hi);
        }

        /// <summary>VSync's slow part: everything done, or a wait when the bytes overlap in-flight writes (or, for a write, reads).</summary>
        public void Sync(long lo, long hi, bool write, string reason)
        {
            if (MinDone() >= _tail) { Busy = false; RaminHot = false; _iw.Clear(); _ir.Clear(); return; }
            if (hi > _o.VramBytes || lo < 0) { lo = 0; hi = _o.VramBytes; }   // (an access that wraps the VRAM mask)
            bool hit = Stress();
            if (!hit) foreach (var q in _iw) if (q.Lo < hi && lo < q.Hi) { hit = true; break; }
            if (!hit && write && _ir.Overlaps(lo, hi)) hit = true;
            if (hit) JoinPublished(reason);
        }

        /// <summary>X86_PRODPROBE (PcProbe.cs), at a frame end before the scanout syncs: the batches still in flight, and how many of them
        /// (a prefix: the workers take batches in order) write bytes the message-text probe [0, 8000) or scanout [lo, hi) + the cursor read.</summary>
        public void ProbeBacklog(long lo, long hi, long cur)
        {
            long d = MinDone(), t = _tail;
            PcProbe.ScanFrames++;
            if (d >= t) return;
            long needText = d, needScan = d, acc = 0, pixText = 0, pixScan = 0;
            for (long s = d; s < t; s++)
            {
                var b = _ring[s % Ring]!; acc += b.PixEst;
                if (Hits(b, 0, 8000)) { needText = s + 1; pixText = acc; }
                if (Hits(b, lo, hi) || (cur >= 0 && Hits(b, cur, cur + 2048))) { needScan = s + 1; pixScan = acc; }
            }
            PcProbe.ScanBusy++; PcProbe.ScanBacklog += t - d; PcProbe.ScanNeedText += needText - d; PcProbe.ScanNeedScan += needScan - d;
            PcProbe.ScanPix += acc; PcProbe.ScanPixText += pixText; PcProbe.ScanPixScan += pixScan;
            if (needText > d || needScan > d) PcProbe.ScanNeedAny++;
        }
        private static bool Hits(RBatch b, long lo, long hi) => (b.HasCol && b.Col.Lo < hi && lo < b.Col.Hi) || (b.HasZeta && b.Zeta.Lo < hi && lo < b.Zeta.Hi);

        /// <summary>Full join: the open batch published, every batch drawn, the workers' pixel counts folded in, a worker error rethrown.</summary>
        public void Join(string reason)
        {
            PublishOpen();
            JoinPublished(reason);
        }

        private void JoinPublished(string reason)
        {
            if (MtSyncLog && !Busy) Note(reason + "(idle)", 0);
            if (Busy)
            {
                WaitDone(_tail, reason);
                Busy = false; RaminHot = false; _iw.Clear(); _ir.Clear();
            }
            foreach (var c in _ctx)
            {
                if (c.RankinePixels != 0) { _o.RankinePixels += c.RankinePixels; c.RankinePixels = 0; }
                if (c.Pixels3D != 0) { _o.Pixels3D += c.Pixels3D; c.Pixels3D = 0; }
            }
            var e = Volatile.Read(ref _err);
            if (e != null) { _err = null; throw new NvRasterException($"[nvraster] a raster worker failed: {e.Message}", e); }
        }

        private void WaitDone(long target, string reason)
        {
            if (MinDone() >= target) return;
            long t0 = MtSyncLog || PcProbe.On ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            Wake();
            var sw = new SpinWait();
            for (int i = 0; i < SpinIters * 4 && MinDone() < target; i++) sw.SpinOnce(-1);
            Volatile.Write(ref _pwTarget, target);
            while (MinDone() < target)
            {
                _doneEv.Reset();
                Interlocked.Exchange(ref _pw, 1);
                if (MinDone() >= target) break;
                EnsureAlive(true); Wake();
                _doneEv.Wait(20);
            }
            Interlocked.Exchange(ref _pw, 0);
            if (MtSyncLog) Note(reason, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
            if (PcProbe.On) { int pd = PcProbe.Depth; PcProbe.WaitTicks[pd] += System.Diagnostics.Stopwatch.GetTimestamp() - t0; PcProbe.Waits[pd]++; }
        }

        // ---- the workers ----
        private void Worker(int w)
        {
            var ctx = _ctx[w];
            long my = Volatile.Read(ref _done[w * Pad]);
            uint rng = (uint)(MtStressSeed * 7919 + w * 104729) | 1;
            while (true)
            {
                if (my < Volatile.Read(ref _tail))
                {
                    var b = _ring[my % Ring]!;
                    if (Volatile.Read(ref _err) == null)
                    {
                        try
                        {
                            if (MtStressPm != 0) { rng ^= rng << 13; rng ^= rng >> 17; rng ^= rng << 5; if (rng % 1000 < MtStressPm) { if ((rng & 0x100) != 0) Thread.Sleep(0); else Thread.SpinWait((int)(rng >> 20) & 4095); } }
                            if (PcProbe.On || PcProbe.Planted)
                            {   // (PcProbe.cs: this worker's time in the batch; each worker writes only its own padded slot)
                                long t0 = PcProbe.On ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                                if (PcProbe.PlantWorker != 0) PcProbe.Burn(PcProbe.PlantWorker);
                                Run(ctx, b, w);
                                if (PcProbe.On) { PcProbe.WorkerTicks[w * PcProbe.Pad] += System.Diagnostics.Stopwatch.GetTimestamp() - t0; PcProbe.WorkerBatches[w * PcProbe.Pad]++; }
                            }
                            else Run(ctx, b, w);
                        }
                        catch (Exception e) { Interlocked.CompareExchange(ref _err, new InvalidOperationException($"batch {b.Seq} ({(b.Kind == 0 ? "Rankine" : b.Kind == 1 ? "Celsius" : b.Kind == 2 ? "clear" : "2D fill")}, worker {w}): {e.GetType().Name}: {e.Message}", e), null); }
                    }
                    my++;
                    Interlocked.Exchange(ref _done[w * Pad], my);
                    if (Volatile.Read(ref _pw) != 0 && my >= Volatile.Read(ref _pwTarget)) _doneEv.Set();
                    continue;
                }
                bool got = false;
                for (int i = 0; i < SpinIters; i++) { if (Volatile.Read(ref _tail) > my) { got = true; break; } Thread.SpinWait(30); }
                if (got) continue;
                _wake[w].Reset();
                Interlocked.Exchange(ref _sleep[w * Pad], 1);
                if (Volatile.Read(ref _tail) > my) { Interlocked.Exchange(ref _sleep[w * Pad], 0); continue; }
                bool woke = _wake[w].Wait(IdleMs);
                Interlocked.Exchange(ref _sleep[w * Pad], 0);
                if (!woke)
                    lock (_lk)
                        if (Volatile.Read(ref _tail) == my) { Volatile.Write(ref _alive[w], false); return; }   // idle: the thread ends (started again by the next publish)
            }
        }

        private void Run(NvGeForce ctx, RBatch b, int w)
        {
            if (PcProbe.NoPix) return;   // (X86_NVNOPIX: the ceiling test - the batch counts as drawn)
            int sh = MtBandShift, n = N;
            if (b.Kind == 0)
            {
                ctx.MtLoadRankine(b);
                for (int i = 0; i < b.NR; i++)
                {
                    ref var q = ref b.RT[i];
                    Bands(q.Y0, q.Y1, w, n, sh, out int first, out int last);
                    if (first > last) continue;
                    if (!MtReverse) { for (int bb = first; bb <= last; bb += n) ctx.RPix(b.Inst, q.A, q.B, q.C, ref q, Math.Max(q.Y0, bb << sh), Math.Min(q.Y1, ((bb + 1) << sh) - 1)); }
                    else for (int bb = last - ((last - first) % n); bb >= first; bb -= n) ctx.RPix(b.Inst, q.A, q.B, q.C, ref q, Math.Max(q.Y0, bb << sh), Math.Min(q.Y1, ((bb + 1) << sh) - 1));
                }
            }
            else if (b.Kind == 3)
            {
                ref var c = ref b.Clr;
                Bands(c.Y0, c.Y0 + c.H - 1, w, n, sh, out int first, out int last);
                for (int bb = first; bb <= last; bb += n) ctx.FillRows(b.Fill, c.X0, c.X0 + c.W, Math.Max(c.Y0, bb << sh), Math.Min(c.Y0 + c.H, (bb + 1) << sh), c.V);
            }
            else if (b.Kind == 2)
            {
                ref var c = ref b.Clr;
                Bands(c.Y0, c.Y0 + c.H - 1, w, n, sh, out int first, out int last);
                for (int bb = first; bb <= last; bb += n) ctx.ClearPix(ref c, Math.Max(c.Y0, bb << sh), Math.Min(c.Y0 + c.H - 1, ((bb + 1) << sh) - 1));
            }
            else
            {
                ctx.MtLoadCelsius(b);
                for (int i = 0; i < b.NC; i++)
                {
                    ref var s = ref b.CT[i];
                    Bands(s.MinY, s.MaxY, w, n, sh, out int first, out int last);
                    if (first > last) continue;
                    if (!MtReverse) { for (int bb = first; bb <= last; bb += n) ctx.CPix(b.Inst, ref s, Math.Max(s.MinY, bb << sh), Math.Min(s.MaxY, ((bb + 1) << sh) - 1)); }
                    else for (int bb = last - ((last - first) % n); bb >= first; bb -= n) ctx.CPix(b.Inst, ref s, Math.Max(s.MinY, bb << sh), Math.Min(s.MaxY, ((bb + 1) << sh) - 1));
                }
            }
        }

        /// <summary>The first and last band of rows y0..y1 that worker w owns (first > last: none).</summary>
        private static void Bands(int y0, int y1, int w, int n, int sh, out int first, out int last)
        {
            int b0 = y0 >> sh, b1 = y1 >> sh;
            first = b0 + ((w - b0 % n) % n + n) % n;
            last = b1;
        }

        // ---- X86_NVSYNCLOG ----
        private static readonly List<WeakReference<RPool>> Pools = new();
        private static readonly Dictionary<string, (long n, long ticks)> Log = new();
        private static void Note(string reason, long ticks) { lock (Log) { Log.TryGetValue(reason, out var v); Log[reason] = (v.n + 1, v.ticks + ticks); } }
        public static void PrintLog()
        {
            long tris = 0, sync = 0, pub = 0;
            lock (Pools) foreach (var wr in Pools) if (wr.TryGetTarget(out var p)) { tris += p.Tris; sync += p.SyncTris; pub += p.Published; }
            var sb = new System.Text.StringBuilder($"[nvraster] workers {RasterWorkers} batches {pub} tris {tris} synchronous tris {sync}; waits:");
            lock (Log) foreach (var (k, v) in Log) sb.Append($" {k} {v.n}x {v.ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F0}ms");
            Console.Error.WriteLine(sb.ToString());
        }
    }
}
