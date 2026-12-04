// GeForce FX (NV30-NV34): the Rankine 3D class (0x0397 / 0x0497 / 0x0697), executed synchronously.
// Method numbers from envytools rnndb graph/nv30-40_3d.xml. This file holds the state and the parts that need no shader ISA:
// render targets + clear, the vertex program memory (instruction + constant uploads), the fragment program pointer and the draw
// boundary (BEGIN_END). Vertex / fragment program execution (the Rankine VP / FP ISAs) comes in a later milestone.
using System;
using System.Collections.Generic;
using System.IO;

namespace NesEmulator.X86;

public sealed partial class NvGeForce
{
    // the vertex program memory: 544 instructions of 4 words (NV30 VP RAM), 256 vec4 constants (raw float bits)
    private readonly uint[] _vpInst = new uint[544 * 4];
    private readonly uint[] _vpConst = new uint[256 * 4];
    private int _vpUpInst, _vpUpWord, _vpUpConst, _vpUpConstWord;
    public long RankineClears, RankinePrims, VpInstUploads, VpConstUploads;   // diagnostics
    private bool _rankineDrawNoted;
    private long _queryBase;

    private static bool IsRankine(int cls) => cls is 0x397 or 0x497 or 0x697;

    private void Rankine(uint inst, int mthd, uint data)
    {
        switch (mthd)
        {
            case 0x1d94: RankineClear(inst, data); return;
            case 0x1438 when (data & 1) != 0 && !NoZClear1438:                              // (undocumented: the 45.23 D3D depth clear) - CLEAR_DEPTH_VALUE
            {                                                                               // over the CLEAR rect 0x1D98 / 0x1D9C (first | last << 16)
                uint ch = G(inst, 0x1d98), cv = G(inst, 0x1d9c);
                RankineClear(inst, 3, (int)(ch & 0xffff), (int)(cv & 0xffff), (int)(ch >> 16) - (int)(ch & 0xffff) + 1, (int)(cv >> 16) - (int)(cv & 0xffff) + 1);
                return;
            }
            case 0x1e9c: _vpUpInst = (int)data; _vpUpWord = 0; if (GpuTiming) GMisc(GpuProgClk); return;                 // VP_UPLOAD_FROM_ID
            case >= 0xb80 and <= 0xb8c:                                                 // VP_UPLOAD_INST[4]
                if (_vpUpInst < 544) _vpInst[_vpUpInst * 4 + ((mthd - 0xb80) >> 2)] = data;
                VpInstUploads++;
                if (mthd == 0xb8c) _vpUpInst++;
                return;
            case 0x1efc: _vpUpConst = (int)data; return;                               // VP_UPLOAD_CONST_ID
            case >= 0x1f00 and < 0x1f40:                                                // VP_UPLOAD_CONST[4] (x,y,z,w)
            {
                int w = ((mthd - 0x1f00) >> 2) & 3;
                if (_vpUpConst < 256) _vpConst[_vpUpConst * 4 + w] = data;
                VpConstUploads++;
                if (w == 3) _vpUpConst++;
                return;
            }
            case 0x130 when Environment.GetEnvironmentVariable("X86_NVFLIPINTR") is string fi:   // experiment: FLIP_WAIT raises PGRAPH INTR bit N (BUFFER_NOTIFY = 16)
            {
                int bit = int.Parse(fi);
                _reg[0x400100] = Reg(0x400100) | (1u << bit); _reg[0x400108] = Reg(0x400108) | 1;
                _reg[0x400704] = ((uint)ActiveChid << 20) | 0x130; _reg[0x400708] = data; UpdateIrq();
                OpLog?.Invoke($"rankine flip-wait intr bit {bit}");
                return;
            }
            case 0x324: _rankineMaskSeen = true; return;
            case 0x1d70:                                                                // FENCE_VALUE: written to DMA_FENCE + FENCE_OFFSET
            {
                uint fd = G(inst, 0x1a4 | 0x8000);
                if (GpuTiming) GMisc(GpuNotifyClk);
                if (fd != 0) DmaWrite32(fd, G(inst, 0x1d6c), data);
                if (OpLog != null) { var (fv, fa) = fd != 0 ? DmaAddr(fd, G(inst, 0x1d6c)) : (false, 0u); OpLog($"rankine fence {data:X} obj {fd:X} -> {(fv ? "vram" : "sys")} {fa:X}"); }
                return;
            }
            case 0x1800:                                                                // QUERY_GET: a 16-byte report at DMA_QUERY + offset
            {
                uint qd = G(inst, 0x1a8 | 0x8000);
                if (GpuTiming) GMisc(GpuNotifyClk);
                if (qd == 0) return;
                if (data >> 24 == 1) _mt?.Join("query");   // (the pixel count of every draw before it)
                uint off = data & 0xffffff; long ns = TimeNs(0);
                DmaWrite32(qd, off, (uint)ns); DmaWrite32(qd, off + 4, (uint)(ns >> 32));
                DmaWrite32(qd, off + 8, (uint)(data >> 24 == 1 ? Math.Min(RankinePixels - _queryBase, uint.MaxValue) : 0));
                DmaWrite32(qd, off + 12, 0);
                return;
            }
            case 0x17c8: _mt?.Join("query"); _queryBase = RankinePixels; return;                           // (query counter reset)
            // the viewport is VP constant memory too (as Kelvin's XFCTX VPSCL / VPOFF): SCALE -> c118, TRANSLATE -> c119; the driver's
            // programs compute screen-space positions with them (oPos = v0 * c118 + c119 for pre-transformed D3D vertices)
            case >= 0xa20 and < 0xa30: _vpConst[119 * 4 + ((mthd - 0xa20) >> 2)] = data; return;
            case >= 0xa30 and < 0xa40: _vpConst[118 * 4 + ((mthd - 0xa30) >> 2)] = data; return;
        }
        if (mthd == 0x1808 && data != 0)
        {
            RankinePrims++;
            if (!_rankineDrawNoted && OpLog != null) { _rankineDrawNoted = true; OpLog($"rankine first draw prim {data} vp start {G(inst, 0x1ea0)} fp {G(inst, 0x8e4):X} engine {G(inst, 0x1e94):X}"); }
            LoadFp(inst);
        }
        RankineDrawMethod(inst, mthd, data);
    }

    /// <summary>CLEAR_BUFFERS: fill the colour target (CLEAR_COLOR_VALUE, A8R8G8B8, with the R/G/B/A mask) and the zeta target
    /// (CLEAR_DEPTH_VALUE, stencil in the low byte for Z24S8) over the render target rectangle (RT_HORIZ / RT_VERT).</summary>
    private static readonly bool NoZClear1438 = Environment.GetEnvironmentVariable("X86_NVNO1438") == "1";

    private void RankineClear(uint inst, uint what)
    {
        uint hz = G(inst, 0x200), vt = G(inst, 0x204);
        RankineClear(inst, what, (int)(hz & 0xffff), (int)(vt & 0xffff), (int)(hz >> 16), (int)(vt >> 16));
    }

    private void RankineClear(uint inst, uint what, int x0, int y0, int w, int h)
    {
        RankineClears++;
        uint rtf = G(inst, 0x208), pitches = G(inst, 0x20c);
        if (w <= 0 || h <= 0 || (long)w * h > 4 << 20) return;
        int cfmt = (int)(rtf & 0x1f), zfmt = (int)(rtf >> 5) & 7;
        if (GpuTiming) { long px = (long)w * h; GFill(px, px * (((what & 0xf0) != 0 ? (cfmt == 3 ? 2 : cfmt == 9 ? 1 : 4) : 0) + ((what & 3) != 0 ? (zfmt == 1 ? 2 : 4) : 0)), 0, true); }
        OpLog?.Invoke($"rankine clear {what:X} rect {x0},{y0} {w}x{h} fmt {rtf:X} col {G(inst, 0x210):X} z {G(inst, 0x214):X} pitch {pitches:X} value {G(inst, 0x1d90):X8}/{G(inst, 0x1d8c):X8}");
        var c = new ClrRec { What = what, X0 = x0, Y0 = y0, W = w, H = h };
        if ((what & 0xf0) != 0)
        {
            int bpp = cfmt == 3 ? 2 : cfmt == 9 ? 1 : 4;
            uint dma = G(inst, 0x194 | 0x8000), off = G(inst, 0x210);
            c.B = (dma != 0 ? DmaAddr(dma, off).addr : off) & VramMask;
            c.Pitch = (int)(pitches & 0xffff); c.Bpp = bpp;
            uint cv = G(inst, 0x1d90);
            c.V = bpp == 2 ? ((cv >> 8) & 0xf800) | ((cv >> 5) & 0x07e0) | ((cv >> 3) & 0x1f) : bpp == 1 ? cv & 0xff : cv;
            uint mask = 0;   // which bytes of a 32-bit pixel the R/G/B/A bits keep
            if ((what & 0x10) != 0) mask |= 0x00ff0000; if ((what & 0x20) != 0) mask |= 0x0000ff00;
            if ((what & 0x40) != 0) mask |= 0x000000ff; if ((what & 0x80) != 0) mask |= 0xff000000;
            c.Mask = mask;
        }
        if ((what & 3) != 0)
        {
            c.Z16 = zfmt == 1;
            uint dma = G(inst, 0x198 | 0x8000), off = G(inst, 0x214);
            c.Zb = (dma != 0 ? DmaAddr(dma, off).addr : off) & VramMask;
            c.ZPitch = (int)(pitches >> 16);
            c.Zv = G(inst, 0x1d8c);
        }
        if (Mt is { } mt && OpLog == null && MtClear(mt, inst, ref c)) return;
        _mt?.Join("clear");
        ClearPix(ref c, y0, y0 + h - 1);
    }

    /// <summary>CLEAR_BUFFERS set up: the colour and zeta fills.</summary>
    private struct ClrRec { public uint What; public int X0, Y0, W, H, Bpp, Pitch, ZPitch; public uint B, V, Mask, Zb, Zv; public bool Z16; }

    /// <summary>The clear's rows ya..yb (the producer: all of them; a raster worker: its bands): colour first, then zeta, as before.</summary>
    private void ClearPix(ref ClrRec c, int ya, int yb)
    {
        uint what = c.What; int x0 = c.X0, w = c.W;
        if ((what & 0xf0) != 0)
        {
            int bpp = c.Bpp, pitch = c.Pitch; uint b = c.B, v = c.V, mask = c.Mask;
            for (int y = ya; y <= yb; y++)
                for (int x = x0; x < x0 + w; x++)
                {
                    uint a = (uint)(b + y * pitch + x * bpp) & VramMask;
                    if (bpp == 4 && a <= VramBytes - 4)
                    {
                        uint old = BitConverter.ToUInt32(_v.Ram, (int)a);
                        BitConverter.TryWriteBytes(_v.Ram.AsSpan((int)a), (old & ~mask) | (v & mask));
                    }
                    else if (bpp == 2) { _v.Ram[a] = (byte)v; _v.Ram[(a + 1) & VramMask] = (byte)(v >> 8); }
                    else if (bpp == 1) _v.Ram[a] = (byte)v;
                }
        }
        if ((what & 3) != 0)
        {
            bool z16 = c.Z16; uint b = c.Zb, zv = c.Zv; int pitch = c.ZPitch;
            for (int y = ya; y <= yb; y++)
                for (int x = x0; x < x0 + w; x++)
                {
                    uint a = (uint)(b + y * pitch + x * (z16 ? 2 : 4)) & VramMask;
                    if (z16) { _v.Ram[a] = (byte)zv; _v.Ram[(a + 1) & VramMask] = (byte)(zv >> 8); }
                    else if (a <= VramBytes - 4)
                    {
                        uint old = BitConverter.ToUInt32(_v.Ram, (int)a);
                        uint keep = ((what & 1) != 0 ? 0 : 0xffffff00u) | ((what & 2) != 0 ? 0 : 0xffu);
                        BitConverter.TryWriteBytes(_v.Ram.AsSpan((int)a), (old & keep) | (zv & ~keep));
                    }
                }
        }
    }

    private void SaveRankine(BinaryWriter w)
    {
        foreach (var x in _vpInst) w.Write(x);
        foreach (var x in _vpConst) w.Write(x);
        w.Write(_vpUpInst); w.Write(_vpUpConst);
        w.Write(0x31525441);   // "ATR1": the current vertex attributes (VTX_ATTR_4F) - the driver sets the constant diffuse colour once
        foreach (var x in _attrCur) w.Write(x);
        w.Write(_rankineMaskSeen);
    }

    private void LoadRankine(BinaryReader r)
    {
        for (int i = 0; i < _vpInst.Length; i++) _vpInst[i] = r.ReadUInt32();
        for (int i = 0; i < _vpConst.Length; i++) _vpConst[i] = r.ReadUInt32();
        _vpUpInst = r.ReadInt32(); _vpUpConst = r.ReadInt32();
        if (r.BaseStream.Position + 4 <= r.BaseStream.Length && r.ReadInt32() == 0x31525441)
        {
            for (int i = 0; i < _attrCur.Length; i++) _attrCur[i] = r.ReadSingle();
            _rankineMaskSeen = r.ReadBoolean();
        }
        else if (StateAttrWhite) { _attrCur[12] = _attrCur[13] = _attrCur[14] = 1; }   // (older states: assume the D3D default white diffuse)
    }
    private static readonly bool StateAttrWhite = Environment.GetEnvironmentVariable("X86_NVOLDSTATECOL") != "0";
}
