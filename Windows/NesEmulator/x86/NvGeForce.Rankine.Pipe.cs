// GeForce FX (NV30-NV34) Rankine pipeline: vertex fetch, the vertex program (VP) interpreter, primitive assembly, the rasterizer and the
// fragment program (FP) interpreter, all synchronous and in float. Instruction encodings: Mesa nouveau nv30 (nv30_vertprog.h, nvfx_shader.h,
// MIT, read as reference only: geforce\dl\mesa); state registers: envytools rnndb graph/nv30-40_3d.xml.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86;

public sealed partial class NvGeForce
{
    // ---------------- vertex input ----------------
    private readonly float[] _attrCur = InitAttrs();                 // VTX_ATTR_4F: the current value of each of the 16 attributes
    private readonly List<uint> _inline = new();                      // VERTEX_DATA words of the open BEGIN_END
    private readonly List<int> _elems = new();                        // vertex indices / array vertices of the open BEGIN_END (-1 = none)
    private int _rPrim;
    public long RankineTris, RankinePixels;                           // diagnostics

    private static float[] InitAttrs() { var a = new float[64]; for (int i = 0; i < 16; i++) a[i * 4 + 3] = 1; if (Environment.GetEnvironmentVariable("X86_NVCOLWHITE") == "1") { a[12] = a[13] = a[14] = 1; } return a; }

    private static float F32(uint u) => BitConverter.Int32BitsToSingle((int)u);

    /// <summary>Methods of the vertex / draw path (called from Rankine()). True when handled.</summary>
    private bool RankineDrawMethod(uint inst, int mthd, uint data)
    {
        switch (mthd)
        {
            case 0x1808:
                if (data != 0) { _rPrim = (int)data; _inline.Clear(); _elems.Clear(); _immN = 0; if (_imm.Count > 1 << 16) _imm.RemoveRange(1 << 16, _imm.Count - (1 << 16)); TrimPools(); }
                else { RankineFlush(inst); _rPrim = 0; }
                return true;
            case 0x1818: _inline.Add(data); return true;
            case 0x39c:                                                     // (undocumented, seen in the 45.23 D3D path between inline vertices:
                if (_rPrim != 0)                                            //  repeat the vertex n back from the last one; 0 = the last)
                {
                    int per = 0;
                    for (int i = 0; i < 16; i++) { uint f = G(inst, 0x1740 + i * 4); per += AttrWords((int)(f & 15), (int)(f >> 4) & 15); }
                    int src = _inline.Count - per * ((int)data + 1);
                    if (per > 0 && src >= 0 && _inline.Count % per == 0) for (int k = 0; k < per; k++) _inline.Add(_inline[src + k]);
                }
                return true;
            case 0x1814:                                                    // VB_VERTEX_BATCH: start + (count - 1) << 24
            { int s = (int)(data & 0xffffff), n = (int)(data >> 24) + 1; for (int i = 0; i < n; i++) _elems.Add(s + i); return true; }
            case 0x180c: _elems.Add((int)(data & 0xffff)); _elems.Add((int)(data >> 16)); return true;
            case 0x1810: _elems.Add((int)data); return true;
            case 0x1824:                                                    // VB_INDEX_BATCH: indices from the index buffer
            {
                int s = (int)(data & 0xffffff), n = (int)(data >> 24) + 1;
                uint fmt = G(inst, 0x1820), off = G(inst, 0x181c);
                uint dma = G(inst, ((fmt & 1) != 0 ? 0x1a0 : 0x19c) | 0x8000);
                bool u16 = ((fmt >> 4) & 15) == 1;
                for (int i = 0; i < n; i++)
                {
                    uint a = off + (uint)(s + i) * (u16 ? 2u : 4u);
                    uint w = DmaRead32Any(dma, a & ~3u);
                    _elems.Add(u16 ? (int)((w >> (int)((a & 2) * 8)) & 0xffff) : (int)w);
                }
                return true;
            }
        }
        if (mthd is >= 0x1c00 and < 0x1d00) { int i = (mthd - 0x1c00) >> 2; _attrCur[i] = F32(data); if (i == 3) ImmEmit(); return true; }   // VTX_ATTR_4F[16]
        // immediate mode (the OpenGL ICD's glVertex/glTexCoord/...): writing attribute 0's last component emits a vertex
        if (mthd is >= 0x1500 and < 0x1600)
        {   // VTX_ATTR_3F[16] (stride 16)
            int a = (mthd - 0x1500) >> 4, c = ((mthd - 0x1500) >> 2) & 3; if (c > 2) return true;
            _attrCur[a * 4 + c] = F32(data); if (c == 2) { _attrCur[a * 4 + 3] = 1; if (a == 0) ImmEmit(); }
            return true;
        }
        if (mthd is >= 0x1880 and < 0x1900)
        {   // VTX_ATTR_2F[16] (stride 8)
            int a = (mthd - 0x1880) >> 3, c = ((mthd - 0x1880) >> 2) & 1;
            _attrCur[a * 4 + c] = F32(data); if (c == 1) { _attrCur[a * 4 + 2] = 0; _attrCur[a * 4 + 3] = 1; if (a == 0) ImmEmit(); }
            return true;
        }
        if (mthd is >= 0x1e40 and < 0x1e80)
        {   // VTX_ATTR_1F[16]
            int a = (mthd - 0x1e40) >> 2; _attrCur[a * 4] = F32(data); _attrCur[a * 4 + 1] = 0; _attrCur[a * 4 + 2] = 0; _attrCur[a * 4 + 3] = 1;
            if (a == 0) ImmEmit();
            return true;
        }
        if (mthd is >= 0x1940 and < 0x1980)
        {   // VTX_ATTR_4UB[16]: R in the low byte
            int a = (mthd - 0x1940) >> 2;
            for (int c = 0; c < 4; c++) _attrCur[a * 4 + c] = ((data >> (8 * c)) & 0xff) / 255f;
            if (a == 0) ImmEmit();
            return true;
        }
        if (mthd is >= 0x1900 and < 0x1940)
        {   // VTX_ATTR_2I[16]: two shorts
            int a = (mthd - 0x1900) >> 2;
            _attrCur[a * 4] = (short)(data & 0xffff); _attrCur[a * 4 + 1] = (short)(data >> 16); _attrCur[a * 4 + 2] = 0; _attrCur[a * 4 + 3] = 1;
            if (a == 0) ImmEmit();
            return true;
        }
        if (mthd is >= 0x1980 and < 0x1a00)
        {   // VTX_ATTR_4I[16]: four shorts, stride 8
            int a = (mthd - 0x1980) >> 3, h = ((mthd - 0x1980) >> 2) & 1;
            _attrCur[a * 4 + h * 2] = (short)(data & 0xffff); _attrCur[a * 4 + h * 2 + 1] = (short)(data >> 16);
            if (h == 1 && a == 0) ImmEmit();
            return true;
        }
        return false;
    }

    private static int AttrWords(int type, int size) => size == 0 ? 0 : type switch { 2 => size, 0 or 4 or 7 => 1, _ => (size + 1) / 2 };

    // the words of one attribute: from the inline VERTEX_DATA (InlineWords) or a vertex buffer (DmaWords, read through the DMA object at
    // each call, in the same order as before: a read can reach a BAR); structs, so decoding allocates nothing
    private interface IAttrWords { uint Word(int k); }
    private readonly struct InlineWords : IAttrWords { private readonly List<uint> _l; private readonly int _b; public InlineWords(List<uint> l, int b) { _l = l; _b = b; } public uint Word(int k) => _l[_b + k]; }
    private readonly struct DmaWords : IAttrWords { private readonly NvGeForce _g; private readonly uint _dma, _a; public DmaWords(NvGeForce g, uint dma, uint a) { _g = g; _dma = dma; _a = a; } public uint Word(int k) => _g.DmaReadU32(_dma, _a + (uint)k * 4); }

    private static void DecodeAttr<TW>(int type, int size, in TW src, float[] dst, int o) where TW : struct, IAttrWords
    {
        dst[o] = 0; dst[o + 1] = 0; dst[o + 2] = 0; dst[o + 3] = 1;
        switch (type)
        {
            case 2: for (int c = 0; c < size && c < 4; c++) dst[o + c] = F32(src.Word(c)); break;
            case 0:                                                           // B8G8R8A8 UNORM: x = R (byte 2), y = G, z = B, w = A
            { uint w = src.Word(0); dst[o] = ((w >> 16) & 0xff) / 255f; dst[o + 1] = ((w >> 8) & 0xff) / 255f; dst[o + 2] = (w & 0xff) / 255f; dst[o + 3] = (w >> 24) / 255f; break; }
            case 4: case 7:
            { uint w = src.Word(0); for (int c = 0; c < size && c < 4; c++) { float b = (w >> (8 * c)) & 0xff; dst[o + c] = type == 4 ? b / 255f : b; } break; }
            default:                                                          // 16-bit: SNORM (1), half float (3), SSCALED (5)
                for (int c = 0; c < size && c < 4; c++)
                {
                    uint w = src.Word(c >> 1); short s = (short)(w >> (16 * (c & 1)));
                    dst[o + c] = type == 1 ? Math.Max(-1f, s / 32767f) : type == 3 ? (float)BitConverter.Int16BitsToHalf(s) : s;
                }
                break;
        }
    }

    /// <summary>The attributes (16 x vec4) of each vertex of the open BEGIN_END.</summary>
    // immediate-mode vertices of the open BEGIN_END: the first _immN arrays of a pool that is kept across BEGIN_ENDs (no allocation per vertex;
    // the arrays are only read, inside RankineFlush, before the next BEGIN overwrites them)
    private readonly List<float[]> _imm = new();
    private int _immN;
    private void ImmEmit()
    {
        if (_rPrim == 0 || _immN >= 1 << 20) return;
        if (_immN == _imm.Count) _imm.Add(new float[64]);
        _attrCur.AsSpan().CopyTo(_imm[_immN++]);
    }

    private float[] VinSlot(int i)
    {
        var p = _rs.Vin;
        if (i == p.Count) p.Add(new float[64]);
        var v = p[i]; Array.Copy(_attrCur, v, 64);
        return v;
    }

    private readonly (int type, int size, int stride)[] _vfmt = new (int, int, int)[16];

    /// <summary>The vertices of the open BEGIN_END: list[0..count) (pooled arrays, valid until the next draw).</summary>
    private int RankineVertices(uint inst, out List<float[]> list)
    {
        if (_immN > 0) { list = _imm; return _immN; }
        list = _rs.Vin; int nres = 0;
        var fmt = _vfmt;
        int perVtx = 0;
        for (int i = 0; i < 16; i++)
        {
            uint f = G(inst, 0x1740 + i * 4);
            fmt[i] = ((int)(f & 15), (int)(f >> 4) & 15, (int)(f >> 8) & 0xff);
            perVtx += AttrWords(fmt[i].type, fmt[i].size);
        }
        if (_inline.Count > 0 && perVtx > 0)
        {
            for (int b = 0; b + perVtx <= _inline.Count && nres < 1 << 20; b += perVtx)
            {
                var v = VinSlot(nres); int o = b;
                for (int i = 0; i < 16; i++)
                {
                    int n = AttrWords(fmt[i].type, fmt[i].size); if (n == 0) continue;
                    DecodeAttr(fmt[i].type, fmt[i].size, new InlineWords(_inline, o), v, i * 4); o += n;
                }
                nres++;
            }
            return nres;
        }
        foreach (int e in _elems)
        {
            var v = VinSlot(nres);
            for (int i = 0; i < 16; i++)
            {
                if (fmt[i].size == 0) continue;
                uint vb = G(inst, 0x1680 + i * 4);
                uint dma = G(inst, ((vb & 0x80000000) != 0 ? 0x1a0 : 0x19c) | 0x8000);
                uint a = (vb & 0x0fffffff) + (uint)(e * fmt[i].stride);
                DecodeAttr(fmt[i].type, fmt[i].size, new DmaWords(this, dma, a), v, i * 4);
            }
            nres++;
            if (nres >= 1 << 20) break;
        }
        return nres;
    }

    private uint DmaReadU32(uint dma, uint a)
    {
        if ((a & 3) == 0) return DmaRead32Any(dma, a);
        ulong lo = DmaRead32Any(dma, a & ~3u), hi = DmaRead32Any(dma, (a & ~3u) + 4);
        return (uint)((hi << 32 | lo) >> (int)((a & 3) * 8));
    }

    // ---------------- the vertex program ----------------
    private readonly float[] _vt = new float[32 * 4];    // temps
    private readonly float[] _vs = new float[3 * 4];     // the three sources of an instruction
    private readonly float[] _vr = new float[4], _vsr = new float[4];
    private readonly float[] _vcc = new float[4];        // condition register
    private readonly int[] _va = new int[8];             // address registers A0, A1 (xyzw)

    private static readonly int[] VpMaskBit = { 8, 4, 2, 1 };   // VP write masks: x = 8 ... w = 1

    /// <summary>Runs the vertex program on one vertex: in = 16 x vec4 attributes, out = 16 x vec4 results (0 POS, 3 COL0, 4 COL1, 5 FOGC, 8+ TC).</summary>
    private void RunVp(uint inst, float[] vin, float[] vout)
    {
        Array.Clear(_vt); Array.Clear(_va); Array.Clear(_vcc);
        for (int i = 0; i < 64; i++) vout[i] = 0;
        vout[3 * 4 + 3] = vout[4 * 4 + 3] = 1;
        int pc = (int)G(inst, 0x1ea0);
        var stack = _rs.VpStack; stack.Clear();
        for (int steps = 0; steps < 4096 && pc is >= 0 and < 544; steps++)
        {
            int b = pc * 4;
            uint h0 = _vpInst[b], h1 = _vpInst[b + 1], h2 = _vpInst[b + 2], h3 = _vpInst[b + 3];
            int vop = (int)(h1 >> 23) & 31, sop = (int)((h0 & 1) << 4 | h1 >> 28);
            int input = (int)(h1 >> 9) & 15, cidx = (int)(h1 >> 14) & 0xff;
            int asel = (h0 & (1u << 24)) != 0 ? 1 : 0, aswz = (int)(h0 >> 1) & 3;
            if ((h3 & 2) != 0) cidx += _va[asel * 4 + aswz];
            uint s0 = (h1 & 0x1ff) << 6 | h2 >> 26, s1 = (h2 >> 11) & 0x7fff, s2 = (h2 & 0x7ff) << 4 | h3 >> 28;
            int inIdx = input + ((h0 & (1u << 27)) != 0 ? _va[asel * 4 + aswz] : 0);
            VpSrc(s0, (h0 & (1u << 21)) != 0, vin, inIdx, cidx, 0);
            VpSrc(s1, (h0 & (1u << 22)) != 0, vin, inIdx, cidx, 1);
            VpSrc(s2, (h0 & (1u << 23)) != 0, vin, inIdx, cidx, 2);
            bool pass = true;
            if ((h0 & (1u << 14)) != 0)
            {
                int cond = (int)(h0 >> 11) & 7; pass = false;
                for (int c = 0; c < 4; c++) if (CondTest(cond, _vcc[(int)(h0 >> (9 - 2 * c)) & 3])) pass = true;   // (per component for writes; any for branches)
            }
            bool last = (h3 & 1) != 0;
            // scalar flow control
            if (sop is 0x09 or 0x0b or 0x0c)
            {
                int target = (int)(h2 >> 2) & 0x1ff;
                if (pass)
                {
                    if (sop == 0x09) { pc = target; continue; }
                    if (sop == 0x0b) { stack.Push(pc + 1); pc = target; continue; }
                    if (stack.Count == 0) return; pc = stack.Pop(); continue;
                }
                if (last) return; pc++; continue;
            }
            // vector op
            float[] a = _vs; float r0 = 0, r1 = 0, r2 = 0, r3 = 0;
            bool vecW = vop != 0;
            switch (vop)
            {
                case 0x01: r0 = a[0]; r1 = a[1]; r2 = a[2]; r3 = a[3]; break;                                        // MOV
                case 0x02: r0 = a[0] * a[4]; r1 = a[1] * a[5]; r2 = a[2] * a[6]; r3 = a[3] * a[7]; break;            // MUL
                case 0x03: r0 = a[0] + a[8]; r1 = a[1] + a[9]; r2 = a[2] + a[10]; r3 = a[3] + a[11]; break;          // ADD (src0 + src2)
                case 0x04: r0 = a[0] * a[4] + a[8]; r1 = a[1] * a[5] + a[9]; r2 = a[2] * a[6] + a[10]; r3 = a[3] * a[7] + a[11]; break;   // MAD
                case 0x05: r0 = r1 = r2 = r3 = a[0] * a[4] + a[1] * a[5] + a[2] * a[6]; break;                       // DP3
                case 0x06: r0 = r1 = r2 = r3 = a[0] * a[4] + a[1] * a[5] + a[2] * a[6] + a[7]; break;                // DPH
                case 0x07: r0 = r1 = r2 = r3 = a[0] * a[4] + a[1] * a[5] + a[2] * a[6] + a[3] * a[7]; break;         // DP4
                case 0x08: r0 = 1; r1 = a[1] * a[5]; r2 = a[2]; r3 = a[7]; break;                                    // DST
                case 0x09: r0 = MathF.Min(a[0], a[4]); r1 = MathF.Min(a[1], a[5]); r2 = MathF.Min(a[2], a[6]); r3 = MathF.Min(a[3], a[7]); break;
                case 0x0a: r0 = MathF.Max(a[0], a[4]); r1 = MathF.Max(a[1], a[5]); r2 = MathF.Max(a[2], a[6]); r3 = MathF.Max(a[3], a[7]); break;
                case 0x0b: r0 = a[0] < a[4] ? 1 : 0; r1 = a[1] < a[5] ? 1 : 0; r2 = a[2] < a[6] ? 1 : 0; r3 = a[3] < a[7] ? 1 : 0; break;   // SLT
                case 0x0c: r0 = a[0] >= a[4] ? 1 : 0; r1 = a[1] >= a[5] ? 1 : 0; r2 = a[2] >= a[6] ? 1 : 0; r3 = a[3] >= a[7] ? 1 : 0; break; // SGE
                case 0x0d:                                                                                            // ARL: the address register
                    for (int c = 0; c < 4; c++) _va[asel * 4 + c] = (int)MathF.Floor(a[c]);
                    vecW = false; break;
                case 0x0e: r0 = a[0] - MathF.Floor(a[0]); r1 = a[1] - MathF.Floor(a[1]); r2 = a[2] - MathF.Floor(a[2]); r3 = a[3] - MathF.Floor(a[3]); break;   // FRC
                case 0x0f: r0 = MathF.Floor(a[0]); r1 = MathF.Floor(a[1]); r2 = MathF.Floor(a[2]); r3 = MathF.Floor(a[3]); break;   // FLR
                case 0x10: r0 = a[0] == a[4] ? 1 : 0; r1 = a[1] == a[5] ? 1 : 0; r2 = a[2] == a[6] ? 1 : 0; r3 = a[3] == a[7] ? 1 : 0; break;
                case 0x11: break;                                                                                     // SFL
                case 0x12: r0 = a[0] > a[4] ? 1 : 0; r1 = a[1] > a[5] ? 1 : 0; r2 = a[2] > a[6] ? 1 : 0; r3 = a[3] > a[7] ? 1 : 0; break;
                case 0x13: r0 = a[0] <= a[4] ? 1 : 0; r1 = a[1] <= a[5] ? 1 : 0; r2 = a[2] <= a[6] ? 1 : 0; r3 = a[3] <= a[7] ? 1 : 0; break;
                case 0x14: r0 = a[0] != a[4] ? 1 : 0; r1 = a[1] != a[5] ? 1 : 0; r2 = a[2] != a[6] ? 1 : 0; r3 = a[3] != a[7] ? 1 : 0; break;
                case 0x15: r0 = r1 = r2 = r3 = 1; break;                                                              // STR
                case 0x16: r0 = MathF.Sign(a[0]); r1 = MathF.Sign(a[1]); r2 = MathF.Sign(a[2]); r3 = MathF.Sign(a[3]); break;   // SSG
                default: vecW = false; break;
            }
            _vr[0] = r0; _vr[1] = r1; _vr[2] = r2; _vr[3] = r3;
            // scalar op (on src2.x of its swizzle)
            float x = a[8]; float sr = 0; bool scaW = sop != 0;
            switch (sop)
            {
                case 0x01: sr = x; break;                                                                         // (MOV: the whole swizzled src2, below)
                case 0x02: sr = 1 / x; break;
                case 0x03: sr = Math.Clamp(1 / x, -1.884467e19f, 1.884467e19f); if (MathF.Abs(sr) < 5.42101e-20f) sr = MathF.CopySign(5.42101e-20f, sr); break;
                case 0x04: sr = 1 / MathF.Sqrt(MathF.Abs(x)); break;
                case 0x05: case 0x0e: sr = MathF.Pow(2, x); break;
                case 0x06: case 0x0d: sr = MathF.Log2(MathF.Abs(x)); break;
                case 0x07:                                                                                             // LIT: a whole vector
                {
                    float d = a[8], s = a[9], p = Math.Clamp(a[11], -128f, 128f);
                    _vsr[0] = 1; _vsr[1] = MathF.Max(0, d); _vsr[2] = d > 0 ? MathF.Pow(MathF.Max(0, s), p) : 0; _vsr[3] = 1;
                    break;
                }
                case 0x0f: sr = MathF.Sin(x); break;
                case 0x10: sr = MathF.Cos(x); break;
                default: scaW = false; break;
            }
            if (sop != 0x07) { _vsr[0] = _vsr[1] = _vsr[2] = _vsr[3] = sr; }
            if (sop == 0x01) { _vsr[0] = a[8]; _vsr[1] = a[9]; _vsr[2] = a[10]; _vsr[3] = a[11]; }
            if (sop == 0x05) { _vsr[0] = MathF.Pow(2, MathF.Floor(x)); _vsr[1] = x - MathF.Floor(x); _vsr[2] = MathF.Pow(2, x); _vsr[3] = 1; }
            if (sop == 0x06) { float ax = MathF.Abs(x); float e = ax == 0 ? -float.MaxValue : MathF.Floor(MathF.Log2(ax)); _vsr[0] = e; _vsr[1] = ax == 0 ? 1 : ax / MathF.Pow(2, e); _vsr[2] = ax == 0 ? -float.MaxValue : MathF.Log2(ax); _vsr[3] = 1; }
            // writes
            int tid = (int)(h0 >> 16) & 0x1f, oid = (int)(h3 >> 2) & 0x1f;
            int vtm = (int)(h3 >> 20) & 15, vom = (int)(h3 >> 12) & 15, stm = (int)(h3 >> 24) & 15, som = (int)(h3 >> 16) & 15;
            // one output index for both units: when the scalar unit takes it, the vector result goes to the position (the 45.23
            // compiler pairs "dp4 oPos.c" with "mov oTn" this way); a scalar temp write without a temp index goes to R1. Both inferred from the 45.23 programs (3DMark03), not documented.
            int vod = scaW && som != 0 && vecW && vom != 0 ? 0 : oid;
            int stid = tid != 0x1f ? tid : 1;   // (no temp index: the 45.23 programs read the scalar result back from R1 - "rsq r1.w" patterns in GT1/GT2)
            for (int c = 0; c < 4; c++)
            {
                bool cp = (h0 & (1u << 14)) == 0 || CondTest((int)(h0 >> 11) & 7, _vcc[(int)(h0 >> (9 - 2 * c)) & 3]);
                if (!cp) continue;
                int bit = VpMaskBit[c];
                if (vecW)
                {
                    if ((vtm & bit) != 0 && tid != 0x1f) _vt[(tid & 31) * 4 + c] = _vr[c];
                    if ((vom & bit) != 0 && vod < 16) vout[vod * 4 + c] = _vr[c];
                    if ((h0 & (1u << 15)) != 0) _vcc[c] = _vr[c];
                }
                if (scaW)
                {
                    if ((stm & bit) != 0 && stid != 0x1f) _vt[(stid & 31) * 4 + c] = _vsr[c];
                    if ((som & bit) != 0 && oid < 16) vout[oid * 4 + c] = _vsr[c];
                    if ((h0 & (1u << 15)) != 0 && !vecW) _vcc[c] = _vsr[c];
                }
            }
            if (_vpTrace) OpLog!($"rankine vptrace #{_dtIdx + 1} pc {pc} vop {vop:X} sop {sop:X} src ({a[0]:G5},{a[1]:G5},{a[2]:G5},{a[3]:G5}) ({a[4]:G5},{a[5]:G5},{a[6]:G5},{a[7]:G5}) ({a[8]:G5},{a[9]:G5},{a[10]:G5},{a[11]:G5}) -> v ({_vr[0]:G5},{_vr[1]:G5},{_vr[2]:G5},{_vr[3]:G5}) s {_vsr[0]:G5} tid {tid} oid {oid} vtm {vtm:X} vom {vom:X} stm {stm:X} som {som:X} s0 {s0:X} s1 {s1:X} s2 {s2:X} cidx {cidx} in {input}");
            if (last) return;
            pc++;
        }
    }
    private bool _vpTrace;
    private static readonly long[]? VpTrace = Environment.GetEnvironmentVariable("X86_NVVPTRACE")?.Split(',').Select(long.Parse).ToArray();   // (with X86_NVDRAWTRACE: vertex 0's program, instruction by instruction, for draws #A..#B)

    private void VpSrc(uint sr, bool abs, float[] vin, int input, int cidx, int pos)
    {
        int type = (int)(sr & 3), o = pos * 4;
        float[] src; int bo;
        switch (type)
        {
            case 1: src = _vt; bo = (int)((sr >> 2) & 15) * 4; break;
            case 2: src = vin; bo = (input & 15) * 4; break;
            case 3:
            {
                int ci = Math.Clamp(cidx, 0, 255);
                for (int c = 0; c < 4; c++) _cbuf[c] = F32(_vpConst[ci * 4 + c]);
                src = _cbuf; bo = 0; break;
            }
            default: src = vin; bo = 0; break;                                    // (type 0: v0 - the 45.23 programs read the position this way beside another input)
        }
        int sx = (int)(sr >> 12) & 3, sy = (int)(sr >> 10) & 3, sz = (int)(sr >> 8) & 3, sw = (int)(sr >> 6) & 3;
        float x = src[bo + sx], y = src[bo + sy], z = src[bo + sz], w = src[bo + sw];
        if (abs) { x = MathF.Abs(x); y = MathF.Abs(y); z = MathF.Abs(z); w = MathF.Abs(w); }
        if ((sr & (1u << 14)) != 0) { x = -x; y = -y; z = -z; w = -w; }
        _vs[o] = x; _vs[o + 1] = y; _vs[o + 2] = z; _vs[o + 3] = w;
    }
    private readonly float[] _cbuf = new float[4];

    private static bool CondTest(int cond, float v) => cond switch
    {
        0 => false, 1 => v < 0, 2 => v == 0, 3 => v <= 0, 4 => v > 0, 5 => v != 0, 6 => v >= 0, _ => true,
    };

    // ---------------- primitive assembly ----------------
    private static readonly bool RkwRhw = Environment.GetEnvironmentVariable("X86_RKW") == "rhw";
    /// <summary>The fixed-function transform (ENGINE without the VP bit): clip = PROJECTION x (MODELVIEW x v0), both row-major at 0x680 / 0x480;
    /// screen = clip / w x VIEWPORT_SCALE + VIEWPORT_TRANSLATE (the same screen-space result the driver's own programs produce);
    /// colours / fog pass through (no lighting yet); texture coordinates through TEX_MATRIX n (0x6C0 + 64 n) when TEX_MATRIX_ENABLE n.</summary>
    private void FixedFunction(uint inst, float[] vin, float[] vout)
    {
        for (int i = 0; i < 64; i++) vout[i] = 0;
        float x = vin[0], y = vin[1], z = vin[2], w = vin[3];
        float[] mv = RMatInto(inst, 0x480, _rs.Mv), pj = RMatInto(inst, 0x680, _rs.Pj);
        // the 45.23 driver loads the composite world-view-projection into PROJECTION (MODELVIEW is the lighting/eye matrix): clip = P x v
        // (DotProduct3 SDK sample: MV z' = 2 - z, P w = 2 - z; P x MV x v put the quad behind the eye). X86_NVFFMV=1: clip = P x MV x v
        float ex = x, ey = y, ez = z, ew = w;
        if (FfUseMv) { ex = mv[0] * x + mv[1] * y + mv[2] * z + mv[3] * w; ey = mv[4] * x + mv[5] * y + mv[6] * z + mv[7] * w;
              ez = mv[8] * x + mv[9] * y + mv[10] * z + mv[11] * w; ew = mv[12] * x + mv[13] * y + mv[14] * z + mv[15] * w; }
        float cx = pj[0] * ex + pj[1] * ey + pj[2] * ez + pj[3] * ew, cy = pj[4] * ex + pj[5] * ey + pj[6] * ez + pj[7] * ew,
              cz = pj[8] * ex + pj[9] * ey + pj[10] * ez + pj[11] * ew, cw = pj[12] * ex + pj[13] * ey + pj[14] * ez + pj[15] * ew;
        if (cw == 0) cw = 1e-6f;
        float iw = 1 / cw;
        vout[0] = cx * iw * F32(G(inst, 0xa30)) + F32(G(inst, 0xa20));
        vout[1] = cy * iw * F32(G(inst, 0xa34)) + F32(G(inst, 0xa24));
        vout[2] = cz * iw * F32(G(inst, 0xa38)) + F32(G(inst, 0xa28));
        vout[3] = cw;
        for (int c = 0; c < 4; c++) { vout[12 + c] = vin[12 + c]; vout[16 + c] = vin[16 + c]; vout[20 + c] = vin[20 + c]; }
        if (G(inst, 0x36c) != 0 && !FfNoFog)
        {   // fixed-function fog: source (FOG_COORD_DIST 0x8C8: 0 = the vertex fog attribute, else eye distance ~ clip w), then the
            // NV10-style equation k0 + k1 f + k2 f^2 (FOG_EQUATION_* 0x8D0-0x8D8) by FOG_MODE 0x8CC (GL enums) -> the factor in FOGC.x
            uint src = G(inst, 0x8c8), mode = G(inst, 0x8cc);
            float k0 = F32(G(inst, 0x8d0)), k1 = F32(G(inst, 0x8d4)), k2 = F32(G(inst, 0x8d8));
            float fc = src == 0 ? vin[20] : MathF.Abs(cw);
            float ff = FogEq(mode, k0, k1, k2, fc);
            vout[20] = Math.Clamp(ff, 0, 1);
            if (!_ffFogLogged && OpLog != null) { _ffFogLogged = true; OpLog($"rankine fffog src {src:X} mode {mode:X} k {k0} {k1} {k2} fc {fc} -> {vout[20]}"); }
        }
        bool eyeDone = false;
        for (int t = 0; t < 8; t++)
        {
            int si = (8 + t) * 4;
            float s0 = vin[si], s1 = vin[si + 1], s2 = vin[si + 2], s3 = vin[si + 3];
            if (!NoTexGen && t < 4 && (G(inst, 0x400 + t * 16) | G(inst, 0x404 + t * 16) | G(inst, 0x408 + t * 16) | G(inst, 0x40c + t * 16)) != 0)
            {   // TEX_GEN_MODE (0x400 + 16 t + 4 c, GL enums; nouveau nv30-40_3d.xml) with the planes at 0xE00 + 64 t + 16 c (S, T, R, Q:
                // inferred from the 45.23 driver, which writes identity S/T/R planes there next to EYE_LINEAR for D3D's
                // TCI_CAMERASPACEPOSITION: Far Cry's terrain sends no texture coordinates at all). Eye position = MODELVIEW x v.
                if (!eyeDone)
                {
                    eyeDone = true;
                    _tgEye[0] = mv[0] * x + mv[1] * y + mv[2] * z + mv[3] * w; _tgEye[1] = mv[4] * x + mv[5] * y + mv[6] * z + mv[7] * w;
                    _tgEye[2] = mv[8] * x + mv[9] * y + mv[10] * z + mv[11] * w; _tgEye[3] = mv[12] * x + mv[13] * y + mv[14] * z + mv[15] * w;
                }
                for (int c = 0; c < 4; c++)
                {
                    uint mode = G(inst, 0x400 + t * 16 + c * 4);
                    if (mode == 0) continue;
                    int pb = 0xe00 + t * 64 + c * 16;
                    float p0 = F32(G(inst, pb)), p1 = F32(G(inst, pb + 4)), p2 = F32(G(inst, pb + 8)), p3 = F32(G(inst, pb + 12));
                    float g = mode switch
                    {
                        0x2400 => p0 * _tgEye[0] + p1 * _tgEye[1] + p2 * _tgEye[2] + p3 * _tgEye[3],   // EYE_LINEAR
                        0x2401 => p0 * x + p1 * y + p2 * z + p3 * w,                                    // OBJECT_LINEAR (same planes: inferred)
                        _ => c switch { 0 => s0, 1 => s1, 2 => s2, _ => s3 },                          // (sphere / normal / reflection map: not yet)
                    };
                    if (mode is not (0x2400 or 0x2401) && !_tgLogged && OpLog != null) { _tgLogged = true; OpLog($"rankine texgen mode {mode:X} unit {t} comp {c} not done"); }
                    switch (c) { case 0: s0 = g; break; case 1: s1 = g; break; case 2: s2 = g; break; default: s3 = g; break; }
                }
            }
            if (G(inst, 0x240 + t * 4) != 0)
            {
                float[] tm = RMatInto(inst, 0x6c0 + t * 64, _rs.Tm);
                for (int r = 0; r < 4; r++) vout[si + r] = tm[r * 4] * s0 + tm[r * 4 + 1] * s1 + tm[r * 4 + 2] * s2 + tm[r * 4 + 3] * s3;
            }
            else { vout[si] = s0; vout[si + 1] = s1; vout[si + 2] = s2; vout[si + 3] = s3; }
        }
    }
    private readonly float[] _tgEye = new float[4];
    private bool _tgLogged;
    private static readonly bool NoTexGen = Environment.GetEnvironmentVariable("X86_NVNOTEXGEN") == "1";   // old: no fixed-function texgen

    private bool _ffFogLogged;
    private static readonly bool DsdtUnsignedFilter = Environment.GetEnvironmentVariable("X86_NVDSDTOLD") == "1";
    /// <summary>DSDT8 (signed du, dv) sampled with the bilinear weights applied to the signed values: filtering the raw bytes as unsigned
    /// turned -1 / +1 neighbours into -128 (BumpEarth speckle).</summary>
    private (float, float) DsdtSample(in Tex t, float u, float v)
    {
        if (DsdtUnsignedFilter || !t.Lin) { uint c = SampleLevel(t, 0, u, v, t.Lin); return ((sbyte)(c & 0xff) / 127f, (sbyte)((c >> 8) & 0xff) / 127f); }
        float fu = (t.Rect ? u : u * t.W) - 0.5f, fv = (t.Rect ? v : v * t.H) - 0.5f;
        int x0 = (int)MathF.Floor(fu), y0 = (int)MathF.Floor(fv); float ax = fu - x0, ay = fv - y0;
        float du = 0, dv = 0;
        for (int k = 0; k < 4; k++)
        {
            int dx = k & 1, dy = k >> 1; float wgt = (dx == 1 ? ax : 1 - ax) * (dy == 1 ? ay : 1 - ay);
            uint c = Texel(t, 0, t.W, t.H, x0 + dx, y0 + dy);
            du += wgt * (sbyte)(c & 0xff) / 127f; dv += wgt * (sbyte)((c >> 8) & 0xff) / 127f;
        }
        return (du, dv);
    }
    private static float FogEq(uint mode, float k0, float k1, float k2, float fc) => mode switch
    {
        0x2601 or 0x804 => k0 + k1 * fc + k2 * fc * fc - 1,                       // LINEAR, LINEAR_ABS (Kelvin enums: 0x802 EXP_ABS, 0x803 EXP2_ABS)
        0x0801 or 0x0803 => MathF.Exp(-MathF.Pow(k1 / -0.21f * fc, 2)),
        _ => MathF.Exp(k1 / 0.09f * MathF.Abs(fc)),
    };
    private static readonly bool VpRawFog = Environment.GetEnvironmentVariable("X86_NVVPRAWFOG") == "1";   // old: a vertex program's FOGC used as the factor as is
    private static readonly bool FfNoFog = Environment.GetEnvironmentVariable("X86_NVFFNOFOG") == "1";   // old: no fixed-function fog factor

    private float[] RMat(uint inst, int b) => RMatInto(inst, b, new float[16]);

    private float[] RMatInto(uint inst, int b, float[] m)
    {
        Array.Clear(m); bool any = false;
        for (int i = 0; i < 16; i++) { uint u = G(inst, b + i * 4); m[FfTranspose ? (i & 3) * 4 + (i >> 2) : i] = F32(u); any |= u != 0; }
        if (!any) m[0] = m[5] = m[10] = m[15] = 1;
        return m;
    }

    private sealed class RVert { public float X, Y, Z, Iw; public readonly float[] Var = new float[16 * 4]; }   // screen x, y, depth, 1/w; VP outputs

    private static readonly bool ScreenVp = Environment.GetEnvironmentVariable("X86_NVSCREENVP") == "1";   // old behaviour: VP positions always screen space
    private static readonly bool DrawTrace = Environment.GetEnvironmentVariable("X86_NVDRAWTRACE") == "1";
    // diagnostics (with X86_NVDRAWTRACE=1): X86_NVDRAWSHOT=DIR,FROM,TO[,MINPIX] writes the 640x480 colour buffer as a BMP after each traced draw
    // #FROM..#TO that wrote at least MINPIX pixels (default 1)
    private static readonly string[]? DrawShot = Environment.GetEnvironmentVariable("X86_NVDRAWSHOT")?.Split(',');
    private static readonly long DrawShotFrom = DrawShot is { Length: > 1 } ? long.Parse(DrawShot[1]) : 0, DrawShotTo = DrawShot is { Length: > 2 } ? long.Parse(DrawShot[2]) : long.MaxValue,
        DrawShotMinPix = DrawShot is { Length: > 3 } ? long.Parse(DrawShot[3]) : 1;
    private long _dtIdx;
    private static readonly long[]? VtxDump = Environment.GetEnvironmentVariable("X86_NVVTXDUMP")?.Split(',').Select(long.Parse).ToArray();   // (with X86_NVDRAWTRACE: every vertex of draws #A..#B)
    private void DumpRt(uint cb, int pitch, string name)
    {
        const int w = 640, h = 480;
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                uint c = BitConverter.ToUInt32(_v.Ram, (int)((cb + (uint)(y * pitch + x * 4)) & VramMask));
                int o = ((h - 1 - y) * w + x) * 4;
                px[o] = (byte)c; px[o + 1] = (byte)(c >> 8); px[o + 2] = (byte)(c >> 16); px[o + 3] = 255;
            }
        System.IO.Directory.CreateDirectory(DrawShot![0]);
        using var f = System.IO.File.Create(System.IO.Path.Combine(DrawShot![0], name + ".bmp"));
        using var bw = new System.IO.BinaryWriter(f);
        bw.Write((ushort)0x4d42); bw.Write(54 + px.Length); bw.Write(0); bw.Write(54);
        bw.Write(40); bw.Write(w); bw.Write(h); bw.Write((ushort)1); bw.Write((ushort)32); bw.Write(0); bw.Write(px.Length); bw.Write(2835); bw.Write(2835); bw.Write(0); bw.Write(0);
        bw.Write(px);
    }
    private long _dtLastPix;
    private bool[] _passTc = new bool[4];
    private static readonly bool NoPassTc = Environment.GetEnvironmentVariable("X86_NVNOPASSTC") == "1";
    private readonly long[] _dc = new long[10];   // draw-trace reject counters: tri, clipAll, area, cull, bbox, st, z, fp, at, w
    private static readonly int[] DtProbe = ParseProbe(Environment.GetEnvironmentVariable("X86_NVPROBE"));   // X86_NVPROBE=x,y (default 320,240)
    private static int[] ParseProbe(string? s) { try { var a = s!.Split(','); return new[] { int.Parse(a[0]), int.Parse(a[1]) }; } catch { return new[] { 320, 240 }; } }
    private static readonly bool FfTranspose = Environment.GetEnvironmentVariable("X86_NVFFT") == "1";
    private static readonly bool FfUseMv = Environment.GetEnvironmentVariable("X86_NVFFMV") == "1";
    private static readonly bool ProgDump = Environment.GetEnvironmentVariable("X86_NVPROGDUMP") == "1";
    private static readonly bool DrawFull = Environment.GetEnvironmentVariable("X86_NVDRAWFULL") == "1";   // (with X86_NVPROGDUMP: the draw line for every draw, not once per state key)
    private readonly HashSet<int> _seenVp = new();
    private readonly HashSet<uint> _seenFp = new();
    private readonly HashSet<string> _seenDraw = new();

    private void RankineFlush(uint inst)
    {
        if (PcProbe.On || PcProbe.Planted)
        {   // (PcProbe.cs: a draw's vertex side - fetch, T&L, clip, setup, batch - timed as a whole)
            if (_rPrim == 0) return;
            long t0 = PcProbe.On ? System.Diagnostics.Stopwatch.GetTimestamp() : 0; int d = PcProbe.Depth; PcProbe.Depth = 2;
            try { if (PcProbe.PlantFlush != 0) PcProbe.Burn(PcProbe.PlantFlush); RankineFlushBody(inst); }
            finally { PcProbe.Depth = d; }
            if (PcProbe.On) { PcProbe.FlushTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0; PcProbe.Flushes++; }
            return;
        }
        RankineFlushBody(inst);
    }

    private void RankineFlushBody(uint inst)
    {
        if (_rPrim == 0) return;
        if (NoRaster) return;   // (X86_NVNORASTER: no vertex fetch either - it only reads memory)
        int nv = RankineVertices(inst, out var vin);
        if (nv == 0) return;
        if (GpuTiming) GDrawBegin(nv, RVtxClk(inst));
        _rs.RtValid = false; _rs.ClipN = 0;   // (the CPU may have changed PRAMIN / VRAM since the last draw)
        float tx = F32(G(inst, 0xa20)), ty = F32(G(inst, 0xa24)), tz = F32(G(inst, 0xa28));
        float sx = F32(G(inst, 0xa30)), sy = F32(G(inst, 0xa34)), sz = F32(G(inst, 0xa38));
        var vs = _rs.Vs;
        while (vs.Count < nv) vs.Add(new RVert());
        bool clipSpace = (G(inst, 0x1e94) & 0x102) == 2 && !ScreenVp;
        _clipZ = clipSpace; _clipZ0 = F32(G(inst, 0xa28));
        var vout = _rs.Vout;
        for (int i = 0; i < nv; i++)
        {
            if ((G(inst, 0x1e94) & 2) != 0)
            {
                _vpTrace = VpTrace != null && i == 0 && OpLog != null && _dtIdx + 1 >= VpTrace[0] && _dtIdx + 1 <= VpTrace[1];
                RunVp(inst, vin[i], vout);
                _vpTrace = false;
                if (G(inst, 0x36c) != 0 && !VpRawFog)
                {   // the fog unit sits after the vertex program too: the program's FOGC.x is the fog coordinate, and the hardware still
                    // applies FOG_MODE / FOG_EQUATION to it (the D3D9 driver sets LINEAR_ABS, k = 2, -1: factor = 1 - |oFog|; Far Cry's
                    // water writes no oFog, so it stays unfogged instead of turning into the fog colour)
                    uint mode = G(inst, 0x8cc);
                    float k0 = F32(G(inst, 0x8d0)), k1 = F32(G(inst, 0x8d4)), k2 = F32(G(inst, 0x8d8));
                    float fc = mode == 0x804 ? MathF.Abs(vout[20]) : vout[20];
                    vout[20] = Math.Clamp(FogEq(mode, k0, k1, k2, fc), 0, 1);
                }
            }
            else FixedFunction(inst, vin[i], vout);
            var v = vs[i];
            Array.Copy(vout, v.Var, 64);
            // Kelvin-style: the program's position is already in screen space (x, y in pixels, z in depth units); w is the clip w,
            // used for perspective-correct varyings only (X86_RKW=rhw: read it as 1/w instead)
            float w = vout[3]; if (w == 0 || float.IsNaN(w)) w = 1;
            if (clipSpace)
            {   // ENGINE bit 8 clear: the program's position is in clip space; the hardware divides by w and applies VIEWPORT_SCALE/TRANSLATE
                float iw = 1 / w;
                v.X = vout[0] * iw * sx + tx; v.Y = vout[1] * iw * sy + ty; v.Z = vout[2] * iw * sz + tz; v.Iw = iw;
            }
            else { v.X = vout[0]; v.Y = vout[1]; v.Z = vout[2]; v.Iw = RkwRhw ? w : 1 / w; }
        }
        if (OpLog != null && ProgDump)
        {
            uint eng = G(inst, 0x1e94);
            int vps = (int)G(inst, 0x1ea0);
            if ((eng & 2) != 0 && _seenVp.Add(vps))
            {
                var sb = new System.Text.StringBuilder();
                for (int pc = vps; pc < 544; pc++) { for (int k = 0; k < 4; k++) sb.Append(_vpInst[pc * 4 + k].ToString("X8")).Append(' '); if ((_vpInst[pc * 4 + 3] & 1) != 0) break; }
                OpLog($"rankine vpdump {vps}: {sb}");
            }
            uint fpa = G(inst, 0x8e4);
            if (_seenFp.Add(fpa))
                OpLog($"rankine fpdump {fpa:X}: {string.Join(" ", Array.ConvertAll(_fp, f => $"{f.W0:X8} {f.W1:X8} {f.W2:X8} {f.W3:X8}" + (f.HasConst ? $" [{f.C0} {f.C1} {f.C2} {f.C3}]" : "")))}");
            if (_seenDraw.Add($"{eng:X}_{vps}_{fpa:X}_{G(inst, 0x8fc):X}_{G(inst, 0x904):X}") || DrawFull)
            {
                var i0 = vin[0]; var o0 = vs[0];
                var sb = new System.Text.StringBuilder();
                for (int ai = 0; ai < 16; ai++) { uint vf = G(inst, 0x1740 + ai * 4); if ((vf & 0xf0) != 0) sb.Append($" a{ai}=({i0[ai * 4]:G4},{i0[ai * 4 + 1]:G4},{i0[ai * 4 + 2]:G4},{i0[ai * 4 + 3]:G4})"); }
                sb.Append(" ->");
                for (int oi = 0; oi < 16; oi++) if (o0.Var[oi * 4] != 0 || o0.Var[oi * 4 + 1] != 0 || o0.Var[oi * 4 + 2] != 0) sb.Append($" o{oi}=({o0.Var[oi * 4]:G4},{o0.Var[oi * 4 + 1]:G4},{o0.Var[oi * 4 + 2]:G4},{o0.Var[oi * 4 + 3]:G4})");
                if ((eng & 2) == 0) OpLog($"rankine ffmat mv {string.Join(",", RMat(inst, 0x480).Select(v => v.ToString("G4")))} pj {string.Join(",", RMat(inst, 0x680).Select(v => v.ToString("G4")))} vp {F32(G(inst, 0xa30))},{F32(G(inst, 0xa34))},{F32(G(inst, 0xa38))} / {F32(G(inst, 0xa20))},{F32(G(inst, 0xa24))},{F32(G(inst, 0xa28))}");
                OpLog($"rankine draw eng {eng:X} rc {G(inst, 0x8fc):X}/{G(inst, 0x900):X}/{G(inst, 0x904):X}/{G(inst, 0x910):X}/{G(inst, 0x914):X} s1 {G(inst, 0x920):X}/{G(inst, 0x924):X}/{G(inst, 0x930):X}/{G(inst, 0x934):X} fin {G(inst, 0x8f4):X}/{G(inst, 0x8f8):X} kc {G(inst, 0x8ec):X}/{G(inst, 0x8f0):X} k0 {G(inst, 0x908):X}/{G(inst, 0x90c):X} k1 {G(inst, 0x928):X}/{G(inst, 0x92c):X} fog {G(inst, 0x36c)} {G(inst, 0x370):X} fsrc {G(inst, 0x8c8):X} fmode {G(inst, 0x8cc):X} fk {F32(G(inst, 0x8d0))},{F32(G(inst, 0x8d4))},{F32(G(inst, 0x8d8))} fpc {G(inst, 0x1d60):X} vp {vps} fp {fpa:X} prim {_rPrim} n {nv} zt {G(inst, 0xa74)} zf {G(inst, 0xa6c):X} blend {G(inst, 0x310)} {G(inst, 0x314):X}/{G(inst, 0x318):X} at {G(inst, 0x304)} cull {G(inst, 0x183c)} tex0 {RTexInfo(inst, 0)} tex1 {RTexInfo(inst, 1)} tex2 {RTexInfo(inst, 2)} cube2 {(G(inst, 0x1a44) & 4) != 0} tex3 {RTexInfo(inst, 3)}{sb}");
            }
        }
        if (RankinePrims < 4 && OpLog != null)
        {
            var v0 = vs[0];
            var i0 = vin[0];
            var sb2 = new System.Text.StringBuilder();
            for (int ai = 0; ai < 16; ai++) { uint vf = G(inst, 0x1740 + ai * 4); if ((vf & 0xf0) != 0) sb2.Append($" a{ai}[{vf:X} @{G(inst, 0x1680 + ai * 4):X}]=({i0[ai * 4]:G4},{i0[ai * 4 + 1]:G4},{i0[ai * 4 + 2]:G4},{i0[ai * 4 + 3]:G4})"); }
            OpLog($"rankine attrs{sb2} vpstart {G(inst, 0x1ea0)} vpinst@start {_vpInst[G(inst, 0x1ea0) * 4]:X8} {_vpInst[G(inst, 0x1ea0) * 4 + 1]:X8} {_vpInst[G(inst, 0x1ea0) * 4 + 2]:X8} {_vpInst[G(inst, 0x1ea0) * 4 + 3]:X8}");
            OpLog($"rankine in v0 ({i0[0]},{i0[1]},{i0[2]},{i0[3]}) v3 ({i0[12]:F2},{i0[13]:F2},{i0[14]:F2},{i0[15]:F2}) inline {_inline.Count} elems {_elems.Count} fmt0 {G(inst, 0x1740):X} c118 ({F32(_vpConst[472])},{F32(_vpConst[473])},{F32(_vpConst[474])},{F32(_vpConst[475])}) c119 ({F32(_vpConst[476])},{F32(_vpConst[477])},{F32(_vpConst[478])},{F32(_vpConst[479])})");
            OpLog($"rankine prim {_rPrim} verts {nv} v0 scr ({v0.X:F1},{v0.Y:F1},{v0.Z:F1}) iw {v0.Iw:G3} col0 ({v0.Var[12]:F2},{v0.Var[13]:F2},{v0.Var[14]:F2},{v0.Var[15]:F2}) tc0 ({v0.Var[32]:F2},{v0.Var[33]:F2}) vp {G(inst, 0x1ea0)} vt {tx},{ty},{tz} vsc {sx},{sy},{sz}");
        }
        Array.Clear(_passTc);
        foreach (var f in _fp)
        {   // MOV H<t>, f[tc<t>]: unit t passes its coordinate through instead of sampling
            uint op = (f.W0 >> 24) & 0x3f; int dst = (int)((f.W0 >> 1) & 63), inp = (int)((f.W0 >> 13) & 15);
            if (op == 1 && (f.W0 & 0x80) != 0 && dst < 4 && (f.W1 & 3) == 1 && inp == 4 + dst) _passTc[dst] = true;
        }
        int n = nv;
        switch (_rPrim)
        {
            case 5: for (int i = 0; i + 2 < n; i += 3) RTri(inst, vs[i], vs[i + 1], vs[i + 2]); break;                   // TRIANGLES
            case 6: for (int i = 0; i + 2 < n; i++) if ((i & 1) == 0) RTri(inst, vs[i], vs[i + 1], vs[i + 2]); else RTri(inst, vs[i + 1], vs[i], vs[i + 2]); break;
            case 7: case 10: for (int i = 1; i + 1 < n; i++) RTri(inst, vs[0], vs[i], vs[i + 1]); break;                // FAN, POLYGON
            case 8: for (int i = 0; i + 3 < n; i += 4) { RTri(inst, vs[i], vs[i + 1], vs[i + 2]); RTri(inst, vs[i], vs[i + 2], vs[i + 3]); } break;
            case 9: for (int i = 0; i + 3 < n; i += 2) { RTri(inst, vs[i], vs[i + 1], vs[i + 3]); RTri(inst, vs[i], vs[i + 3], vs[i + 2]); } break;
            case 1: for (int i = 0; i < n; i++) RPoint(inst, vs[i]); break;                                                       // POINTS
            case 2: for (int i = 0; i + 1 < n; i += 2) RLine(inst, vs[i], vs[i + 1]); break;                           // LINES
            case 3: for (int i = 0; i < n; i++) RLine(inst, vs[i], vs[(i + 1) % n]); break;                             // LINE_LOOP
            case 4: for (int i = 0; i + 1 < n; i++) RLine(inst, vs[i], vs[i + 1]); break;                               // LINE_STRIP
            default: break;
        }
        if (GpuTiming) GDrawEnd();
        _mt?.PublishOpen();
        if (DrawTrace && OpLog != null)
        {   // X86_NVDRAWTRACE=1: every draw in order, with the pixels it wrote and the colour at the screen centre after it
            uint cdma = G(inst, 0x194 | 0x8000);
            uint cb = (cdma != 0 ? DmaAddr(cdma, G(inst, 0x210)).addr : G(inst, 0x210)) & VramMask;
            int cp = (int)(G(inst, 0x20c) & 0xffff);
            uint probe = (uint)(cb + DtProbe[1] * cp + DtProbe[0] * 4) & VramMask;
            _dtIdx++;
            if (VtxDump != null && _dtIdx >= VtxDump[0] && _dtIdx <= VtxDump[1])
                for (int i = 0; i < nv; i++)
                    OpLog($"rankine vtx #{_dtIdx} {i} in ({vin[i][0]:G5},{vin[i][1]:G5},{vin[i][2]:G5},{vin[i][3]:G5}) tc0in ({vin[i][32]:G4},{vin[i][33]:G4},{vin[i][34]:G4},{vin[i][35]:G4}) -> scr ({vs[i].X:G5},{vs[i].Y:G5},{vs[i].Z:G6}) w {1 / vs[i].Iw:G5} col0 ({vs[i].Var[12]:G3},{vs[i].Var[13]:G3},{vs[i].Var[14]:G3},{vs[i].Var[15]:G3}) fog {vs[i].Var[20]:G4} tc0 ({vs[i].Var[32]:G4},{vs[i].Var[33]:G4},{vs[i].Var[34]:G4},{vs[i].Var[35]:G4}) tc1 ({vs[i].Var[36]:G4},{vs[i].Var[37]:G4},{vs[i].Var[38]:G4},{vs[i].Var[39]:G4})");
            if (DrawShot != null && _dtIdx >= DrawShotFrom && _dtIdx <= DrawShotTo && RankinePixels - _dtLastPix >= DrawShotMinPix) DumpRt(cb, cp, $"d{_dtIdx:D6}");
            OpLog($"rankine dt #{_dtIdx} eng {G(inst, 0x1e94):X} fp {G(inst, 0x8e4):X} rt {G(inst, 0x210):X} prim {_rPrim} n {nv} pix {RankinePixels - _dtLastPix} blend {G(inst, 0x310)} {G(inst, 0x314):X}/{G(inst, 0x318):X} eq {G(inst, 0x320):X} zt {G(inst, 0xa74)} zf {G(inst, 0xa6c):X} st {G(inst, 0x328)} cmask {G(inst, 0x324):X} centre {BitConverter.ToUInt32(_v.Ram, (int)probe):X8} cb {cb:X} rej {string.Join("/", _dc)} vp {G(inst, 0x1ea0)} v0 ({vs[0].X:F0},{vs[0].Y:F0},{vs[0].Z:G3},{vs[0].Iw:G3})");
            _dtLastPix = RankinePixels; Array.Clear(_dc);
        }
        if (RankinePrims < 12 && OpLog != null)
            OpLog($"rankine after prim {_rPrim}: tris {RankineTris} pixels {RankinePixels} rt {G(inst, 0x210):X} fmt {G(inst, 0x208):X} pitch {G(inst, 0x20c):X} hz {G(inst, 0x200):X} vt {G(inst, 0x204):X} scis {G(inst, 0x8c0):X}/{G(inst, 0x8c4):X} zt {G(inst, 0xa74)} zf {G(inst, 0xa6c):X} cull {G(inst, 0x183c)}/{G(inst, 0x1830):X} fp {_fp.Length} ops {string.Join(",", Array.ConvertAll(_fp, f => ((f.W0 >> 24) & 0x3f).ToString("X")))} blend {G(inst, 0x310)} cmask {G(inst, 0x324):X} pcrtc {PcrtcStart:X} | tex0 {RTexInfo(inst, 0)}");
    }

    // ---------------- the rasterizer + fragment program ----------------
    private struct FpInsn { public uint W0, W1, W2, W3; public float C0, C1, C2, C3; public bool HasConst; }
    private FpInsn[] _fp = Array.Empty<FpInsn>();
    private int _fpFinMask = 0xfff;

    private void LoadFp(uint inst)
    {
        uint p = G(inst, 0x8e4);
        uint dma = G(inst, ((p & 2) != 0 ? 0x188 : 0x184) | 0x8000);
        uint off = p & ~3u;
        var list = _rs.FpBuf; int nf = 0;
        static uint Sw(uint w) => w;   // (the NVIDIA driver uploads native-order words; Mesa halfword-swaps its own uploads)
        for (int i = 0; i < 512; i++)
        {
            var f = new FpInsn { W0 = Sw(DmaRead32Any(dma, off)), W1 = Sw(DmaRead32Any(dma, off + 4)), W2 = Sw(DmaRead32Any(dma, off + 8)), W3 = Sw(DmaRead32Any(dma, off + 12)) };
            off += 16;
            bool usesConst = ((f.W1 & 3) == 2) || ((f.W2 & 3) == 2) || ((f.W3 & 3) == 2);
            if (usesConst)
            {
                f.HasConst = true;
                f.C0 = F32(Sw(DmaRead32Any(dma, off))); f.C1 = F32(Sw(DmaRead32Any(dma, off + 4))); f.C2 = F32(Sw(DmaRead32Any(dma, off + 8))); f.C3 = F32(Sw(DmaRead32Any(dma, off + 12)));
                off += 16;
            }
            list[nf++] = f;
            if ((f.W0 & 1) != 0) break;
        }
        _fpFinMask = 0;   // the FP inputs the program reads (FpSrc type 1: f[input], clamped to 11)
        for (int i = 0; i < nf; i++) { ref var q = ref list[i]; if ((q.W1 & 3) == 1 || (q.W2 & 3) == 1 || (q.W3 & 3) == 1) _fpFinMask |= 1 << Math.Min((int)(q.W0 >> 13) & 15, 11); }
        _fp = _rs.FpByLen[nf] ??= new FpInsn[nf];   // (one array per program length: _fp.Length is the program length)
        Array.Copy(list, _fp, nf);
        // programs that hand the combiners packed values (pack opcodes into R0/R1: the PS 1.x path) are not modelled: their FP output is
        // used directly; the others feed H0-H3 to the combiners
        _fpPacks = Array.Exists(_fp, f => ((f.W0 >> 24) & 0x3f) is 0x13 or 0x24 or 0x27 or 0x29 or 0x2e or 0x2f);
        _fpFetchOnly = _fpPacks && !Array.Exists(_fp, f => ((f.W0 >> 24) & 0x3f) is 0x13 or 0x24 or 0x27 or 0x29 or 0x2f)
                       && Array.FindAll(_fp, f => ((f.W0 >> 24) & 0x3f) == 0x2e && ((f.W0 >> 17) & 15) >= 4).Length > 0;   // (fetches from units 4+: GT4 terrain; GT3's stay on 0-3)
        FpJitLoad();
        if (RasterWorkers > 0) _fpUndef = FpReadsUndefined(_fp);
        if (RankinePrims < 3 && OpLog != null)
        {
            uint o2 = p & ~3u; var sb = new System.Text.StringBuilder();
            for (int i = 0; i < 16; i++) sb.Append(DmaRead32Any(dma, o2 + (uint)i * 4).ToString("X8")).Append(' ');
            var (fv, fa) = DmaAddr(dma, o2);
            OpLog($"rankine fp at {p:X} dma {dma:X} -> {(fv ? "vram" : "sys")} {fa:X}: {sb}");
        }
    }

    private readonly float[] _fr = new float[64 * 4];     // R0-R63 (FP32) - the half registers H0-H127 share them (H2n, H2n+1 = R n's lower / upper half: approximated as R)
    private readonly float[] _fh = new float[64 * 4];
    private readonly float[] _fin = new float[12 * 4];    // inputs: WPOS, COL0, COL1, FOGC, TC0-7
    private readonly float[] _fs = new float[12];
    private readonly float[] _fcc = new float[4];
    private static readonly bool PackNative = Environment.GetEnvironmentVariable("X86_NVPKNATIVE") == "1";
    private static readonly bool ZEqLoose = Environment.GetEnvironmentVariable("X86_NVZEQ") == "1";
    private static readonly bool PackRaw = Environment.GetEnvironmentVariable("X86_NVPKRAW") == "1";
    private static readonly string? PkModeEnv = Environment.GetEnvironmentVariable("X86_NVPKMODE");
    // routing of the pack/fetch results into the combiners: mode 2 (fetch -> texture n of its unit field) for programs made only of
    // 0x2E fetches (GT4 terrain), the slot map (X86_NVPKMAP) for programs with raw packs / projective fetches (GT2's PS 1.x lighting);
    // X86_NVPKMODE=1 / 2 forces one
    private bool PkMode2 => PkModeEnv == "2" || (PkModeEnv != "1" && _fpFetchOnly);
    private bool _fpFetchOnly;
    private static readonly bool Pk45Old = Environment.GetEnvironmentVariable("X86_NVPK45") == "old";   // old: units 4/5 -> primary/secondary
    private readonly float[] _pkReg = new float[16 * 4]; private int _pkSet;
    private readonly System.Text.StringBuilder _rcTrace = new();
    private bool _fpHalfOut, _fpPacks; private int _pkDiag;
    private readonly float[] _pk = new float[8 * 4];   // packed slots R0.xyzw, R1.xyzw (unpacked vec4 each)
    private static readonly HashSet<int> PackUnsigned = new((Environment.GetEnvironmentVariable("X86_NVPKUNS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => Convert.ToInt32(x, 16)));
    private static readonly int[] PkMap = (Environment.GetEnvironmentVariable("X86_NVPKMAP") ?? "1,3,2,-1,0,4,13,-1").Split(',').Select(int.Parse).ToArray();

    // per-pixel scratch (no heap allocation per pixel / instruction / combiner stage)
    private readonly float[] _fres = new float[4], _fpv = new float[4];
    private readonly Vec4[] _rcRegA = new Vec4[16], _rcRegB = new Vec4[16];

    private bool RunFp(uint inst, int px, int py)
    {
        var j = _fpJit;
        if (j == null || OpLog != null) return RunFpRef(inst, px, py);
        if (ShaderJitDiff) return RunFpDiff(j, inst, px, py);
        if (_fpPacks) { Array.Clear(_pk); _pkSet = 0; }
        bool ok = j.Fn(this, inst, _fin, _rs.FpConst, _fr, _fh);
        _fpHalfOut = j.HalfOut;
        return ok;
    }

    /// <summary>The fragment program interpreter (the reference for the compiled form, NvGeForce.ShaderJit.cs).</summary>
    private bool RunFpRef(uint inst, int px, int py)
    {
        Array.Clear(_fcc); _fpHalfOut = false;
        Array.Clear(_fr, 0, 16); Array.Clear(_fh, 0, 32); if (_fpPacks) { Array.Clear(_pk); _pkSet = 0; }
        _fr[0] = _fr[1] = _fr[2] = 0; _fr[3] = 1; _fh[0] = _fh[1] = _fh[2] = 0; _fh[3] = 1;
        for (int k = 0; k < _fp.Length; k++)
        {
            ref var f = ref _fp[k];
            int op = (int)(f.W0 >> 24) & 0x3f;
            int input = (int)(f.W0 >> 13) & 15;
            FpSrc(f.W1, (f.W1 & (1u << 29)) != 0, input, f, 0);
            FpSrc(f.W2, (f.W2 & (1u << 18)) != 0, input, f, 1);
            FpSrc(f.W3, (f.W3 & (1u << 18)) != 0, input, f, 2);
            float[] a = _fs; float r0 = 0, r1 = 0, r2 = 0, r3 = 0;
            switch (op)
            {
                case 0x00: break;
                case 0x01: r0 = a[0]; r1 = a[1]; r2 = a[2]; r3 = a[3]; break;
                case 0x02: r0 = a[0] * a[4]; r1 = a[1] * a[5]; r2 = a[2] * a[6]; r3 = a[3] * a[7]; break;
                case 0x03: r0 = a[0] + a[4]; r1 = a[1] + a[5]; r2 = a[2] + a[6]; r3 = a[3] + a[7]; break;
                case 0x04: r0 = a[0] * a[4] + a[8]; r1 = a[1] * a[5] + a[9]; r2 = a[2] * a[6] + a[10]; r3 = a[3] * a[7] + a[11]; break;
                case 0x05: r0 = r1 = r2 = r3 = a[0] * a[4] + a[1] * a[5] + a[2] * a[6]; break;
                case 0x06: r0 = r1 = r2 = r3 = a[0] * a[4] + a[1] * a[5] + a[2] * a[6] + a[3] * a[7]; break;
                case 0x07: r0 = 1; r1 = a[1] * a[5]; r2 = a[2]; r3 = a[7]; break;
                case 0x08: r0 = MathF.Min(a[0], a[4]); r1 = MathF.Min(a[1], a[5]); r2 = MathF.Min(a[2], a[6]); r3 = MathF.Min(a[3], a[7]); break;
                case 0x09: r0 = MathF.Max(a[0], a[4]); r1 = MathF.Max(a[1], a[5]); r2 = MathF.Max(a[2], a[6]); r3 = MathF.Max(a[3], a[7]); break;
                case 0x0a: r0 = a[0] < a[4] ? 1 : 0; r1 = a[1] < a[5] ? 1 : 0; r2 = a[2] < a[6] ? 1 : 0; r3 = a[3] < a[7] ? 1 : 0; break;
                case 0x0b: r0 = a[0] >= a[4] ? 1 : 0; r1 = a[1] >= a[5] ? 1 : 0; r2 = a[2] >= a[6] ? 1 : 0; r3 = a[3] >= a[7] ? 1 : 0; break;
                case 0x0c: r0 = a[0] <= a[4] ? 1 : 0; r1 = a[1] <= a[5] ? 1 : 0; r2 = a[2] <= a[6] ? 1 : 0; r3 = a[3] <= a[7] ? 1 : 0; break;
                case 0x0d: r0 = a[0] > a[4] ? 1 : 0; r1 = a[1] > a[5] ? 1 : 0; r2 = a[2] > a[6] ? 1 : 0; r3 = a[3] > a[7] ? 1 : 0; break;
                case 0x0e: r0 = a[0] != a[4] ? 1 : 0; r1 = a[1] != a[5] ? 1 : 0; r2 = a[2] != a[6] ? 1 : 0; r3 = a[3] != a[7] ? 1 : 0; break;
                case 0x0f: r0 = a[0] == a[4] ? 1 : 0; r1 = a[1] == a[5] ? 1 : 0; r2 = a[2] == a[6] ? 1 : 0; r3 = a[3] == a[7] ? 1 : 0; break;
                case 0x10: r0 = a[0] - MathF.Floor(a[0]); r1 = a[1] - MathF.Floor(a[1]); r2 = a[2] - MathF.Floor(a[2]); r3 = a[3] - MathF.Floor(a[3]); break;
                case 0x11: r0 = MathF.Floor(a[0]); r1 = MathF.Floor(a[1]); r2 = MathF.Floor(a[2]); r3 = MathF.Floor(a[3]); break;
                case 0x12:                                                                                           // KIL (when the condition passes)
                {
                    int cond = (int)(f.W1 >> 18) & 7;
                    bool kill = cond == 7;
                    if (!kill) for (int c = 0; c < 4; c++) if (CondTest(cond, _fcc[(int)(f.W1 >> (21 + 2 * c)) & 3])) kill = true;
                    if (kill) return false;
                    continue;
                }
                case 0x17: case 0x18: case 0x19: case 0x31:                                                         // TEX, TXP, TXD, TXB
                {
                    float u = a[0], v = a[1];
                    if (op == 0x18 && a[3] != 0) { u /= a[3]; v /= a[3]; }
                    float rr = a[2]; if (op == 0x18 && a[3] != 0) rr /= a[3];
                    int tu = (int)(f.W0 >> 17) & 15;
                    if (_rtex[tu].Fmt == 0x28) { (r0, r1) = DsdtSample(_rtex[tu], u, v); r2 = 0; r3 = 1; break; }   // DSDT8: signed du, dv (filtered as signed)
                    RTexF(inst, tu, u, v, rr, op == 0x31 ? a[3] : 0, _ftx);
                    r0 = _ftx[0]; r1 = _ftx[1]; r2 = _ftx[2]; r3 = _ftx[3];
                    break;
                }
                case 0x33:                                                                                           // (the 45.23 FF BUMPENVMAP): sample the unit at
                case 0x34 when !NoBeml:                                                                              // src0.xy + 2x2 matrix (src2 = m00 m01 m10 m11) x src1.xy
                {                                                                                                    // (0x34: BUMPENVMAPLUMINANCE, Far Cry's water - inferred: same
                    float du = a[4], dv = a[5];                                                                      //  operands; the driver does the luminance in the combiners)
                    float bu = a[0] + a[8] * du + a[10] * dv, bv = a[1] + a[9] * du + a[11] * dv;
                    RTexF(inst, (int)(f.W0 >> 17) & 15, bu, bv, 0, 0, _ftx);
                    r0 = _ftx[0]; r1 = _ftx[1]; r2 = _ftx[2]; r3 = _ftx[3];
                    break;
                }
                case 0x1a: r0 = r1 = r2 = r3 = 1 / a[0]; break;
                case 0x1b: r0 = r1 = r2 = r3 = 1 / MathF.Sqrt(MathF.Abs(a[0])); break;
                case 0x1c: r0 = r1 = r2 = r3 = MathF.Pow(2, a[0]); break;
                case 0x1d: r0 = r1 = r2 = r3 = MathF.Log2(a[0]); break;
                case 0x1e: { float d = a[0], s = a[1], p = Math.Clamp(a[3], -128f, 128f); r0 = 1; r1 = MathF.Max(0, d); r2 = d > 0 ? MathF.Pow(MathF.Max(0, s), p) : 0; r3 = 1; break; }
                case 0x1f: r0 = a[0] * a[4] + (1 - a[0]) * a[8]; r1 = a[1] * a[5] + (1 - a[1]) * a[9]; r2 = a[2] * a[6] + (1 - a[2]) * a[10]; r3 = a[3] * a[7] + (1 - a[3]) * a[11]; break;   // LRP
                case 0x20: r0 = r1 = r2 = r3 = 1; break;
                case 0x21: break;
                case 0x22: r0 = r1 = r2 = r3 = MathF.Cos(a[0]); break;
                case 0x23: r0 = r1 = r2 = r3 = MathF.Sin(a[0]); break;
                case 0x26: r0 = r1 = r2 = r3 = MathF.Pow(a[0], a[4]); break;
                case 0x2e: case 0x2f: case 0x27: case 0x13:                                                         // packs (PK4B-like): 4 x 8 bits into one
                {                                                                                                    // component; kept unpacked for the combiners
                    int pm = (int)(f.W0 >> 9) & 15, pd = (int)(f.W0 >> 1) & 63;
                    bool uns = op == 0x27 || (op != 0x13 && PackUnsigned.Contains(op));
                    float[] pv = a;
                    if ((op == 0x2e || op == 0x2f) && !PackRaw)
                    {   // texture fetch through unit (bits 17-20) - 0x2F projective - packed to 8 bits per channel for the combiners
                        float pu = a[0], pvv = a[1], pr = a[2];
                        if (op == 0x2f && a[3] != 0) { pu /= a[3]; pvv /= a[3]; pr /= a[3]; }
                        uint tc = RTex(inst, (int)(f.W0 >> 17) & 15, pu, pvv, pr, 0);
                        pv = _fpv; pv[0] = ((tc >> 16) & 0xff) / 255f; pv[1] = ((tc >> 8) & 0xff) / 255f; pv[2] = (tc & 0xff) / 255f; pv[3] = (tc >> 24) / 255f;
                        uns = true;
                    }
                    for (int c = 0; c < 4; c++)
                        if ((pm & (1 << c)) != 0 && pd < 2)
                            for (int kk = 0; kk < 4; kk++) { float v = pv[kk]; _pk[(pd * 4 + c) * 4 + kk] = uns ? Math.Clamp(v, 0, 1) : Math.Clamp(v, -1, 1); }
                    if (PkMode2)
                    {   // mode 2: a fetch (0x2E/0x2F) lands in combiner register = its unit field (0-3 texture n, 4 primary, 5 secondary);
                        // a plain pack (0x27) lands by its slot (R0.y tex1, R0.z tex2, R0.w / R1.z tex3, R1.x primary, R1.y secondary)
                        int tgt;
                        if (op is 0x2e or 0x2f) { int un = (int)(f.W0 >> 17) & 15; tgt = un <= 3 ? 8 + un : un == 4 ? (Pk45Old ? 4 : 12) : un == 5 ? (Pk45Old ? 5 : 13) : -1; }   // PS 1.4 r0-r5 = tex0-3, spare0, spare1
                        else
                        {
                            int c0 = pm switch { 1 => 0, 2 => 1, 4 => 2, 8 => 3, _ => 0 }, sl = pd * 4 + c0;
                            tgt = sl switch { 0 => 8, 1 => 9, 2 => 10, 3 => 11, 4 => 4, 5 => 5, 6 => 11, _ => 13 };
                        }
                        if (tgt >= 0) for (int kk = 0; kk < 4; kk++) { float v = pv[kk]; _pkReg[tgt * 4 + kk] = uns ? Math.Clamp(v, 0, 1) : Math.Clamp(v, -1, 1); }
                        if (tgt >= 0) _pkSet |= 1 << tgt;
                    }
                    if ((f.W0 & 1) != 0) goto fpEnd;
                    continue;
                }
                case 0x3a: r0 = a[0] / a[4]; r1 = a[1] / a[4]; r2 = a[2] / a[4]; r3 = a[3] / a[4]; break;           // DIV
                case 0x15: case 0x16: r0 = r1 = r2 = r3 = 0; break;                                                  // DDX / DDY (0: per pixel only)
                default: r0 = a[0]; r1 = a[1]; r2 = a[2]; r3 = a[3]; break;
            }
            int scale = (int)(f.W2 >> 28) & 7;
            if (scale != 0) { float m = scale switch { 1 => 2, 2 => 4, 3 => 8, 5 => 0.5f, 6 => 0.25f, 7 => 0.125f, _ => 1 }; r0 *= m; r1 *= m; r2 *= m; r3 *= m; }
            if ((f.W0 & 0x80000000) != 0) { r0 = Math.Clamp(r0, 0, 1); r1 = Math.Clamp(r1, 0, 1); r2 = Math.Clamp(r2, 0, 1); r3 = Math.Clamp(r3, 0, 1); }
            int prec = (int)(f.W0 >> 22) & 3;
            if (prec == 2) { r0 = Math.Clamp(r0, -2, 2); r1 = Math.Clamp(r1, -2, 2); r2 = Math.Clamp(r2, -2, 2); r3 = Math.Clamp(r3, -2, 2); }   // FX12
            int mask = (int)(f.W0 >> 9) & 15;
            bool half = (f.W0 & 0x80) != 0;
            int di = (int)(f.W0 >> 1) & 63;
            bool none = (f.W0 & (1u << 30)) != 0 && false;   // (NV40 only)
            float[] res = _fres; res[0] = r0; res[1] = r1; res[2] = r2; res[3] = r3;
            int cnd = (int)(f.W1 >> 18) & 7;
            for (int c = 0; c < 4; c++)
            {
                if ((mask & (1 << c)) == 0) continue;
                if (cnd != 7 && !CondTest(cnd, _fcc[(int)(f.W1 >> (21 + 2 * c)) & 3])) continue;
                if (!none)
                {   // (R n and H 2n share storage on the hardware: kept as equal values here so R0 / H0 outputs both reach the combiners)
                    if (half) { _fh[(di & 63) * 4 + c] = res[c]; if ((di & 1) == 0) _fr[(di >> 1) * 4 + c] = res[c]; }
                    else { _fr[(di & 63) * 4 + c] = res[c]; if (di < 32) _fh[di * 2 * 4 + c] = res[c]; }
                }
                if ((f.W0 & 0x100) != 0) _fcc[c] = res[c];
            }
            if (half && di == 0) _fpHalfOut = true;
            if (!half && di == 0) _fpHalfOut = false;
            if ((f.W0 & 1) != 0) break;
        }
        fpEnd:
        return true;
    }

    private void FpSrc(uint w, bool abs, int input, in FpInsn f, int pos)
    {
        int type = (int)(w & 3), o = pos * 4;
        float x, y, z, ww;
        float[] s; int b;
        if (type == 2) { _cbuf[0] = f.C0; _cbuf[1] = f.C1; _cbuf[2] = f.C2; _cbuf[3] = f.C3; s = _cbuf; b = 0; }
        else if (type == 1) { s = _fin; b = Math.Min(input, 11) * 4; }
        else { int idx = (int)(w >> 2) & 63; bool h = (w & 0x100) != 0; s = h ? _fh : _fr; b = idx * 4; }
        x = s[b + ((int)(w >> 9) & 3)]; y = s[b + ((int)(w >> 11) & 3)]; z = s[b + ((int)(w >> 13) & 3)]; ww = s[b + ((int)(w >> 15) & 3)];
        if (abs) { x = MathF.Abs(x); y = MathF.Abs(y); z = MathF.Abs(z); ww = MathF.Abs(ww); }
        if ((w & (1u << 17)) != 0) { x = -x; y = -y; z = -z; ww = -ww; }
        _fs[o] = x; _fs[o + 1] = y; _fs[o + 2] = z; _fs[o + 3] = ww;
    }

    /// <summary>A Rankine texture unit as the shared texel decoder's Tex (formats are the NV10 ones on the NV30-NV34).</summary>
    private Tex RTexUnit(uint inst, int u)
    {
        var t = new Tex();
        uint en = G(inst, 0x1a0c + u * 32);
        if ((en & 0x40000000) == 0) return t;
        uint f = G(inst, 0x1a04 + u * 32);
        t.Dma = G(inst, ((f & 2) != 0 ? 0x188 : 0x184) | 0x8000);
        t.Fmt = (int)(f >> 8) & 0xff;
        t.Rect = t.Fmt is >= 0x10 and <= 0x13 or 0x1b or 0x1d or 0x1e or 0x20;
        if (t.Fmt == 0x1b) t.Fmt = 0x13;
        if (t.Rect) { uint sz = G(inst, 0x1a18 + u * 32); t.W = (int)(sz >> 16); t.H = (int)(sz & 0xffff); t.Pitch = (int)(G(inst, 0x1a10 + u * 32) >> 16); }
        else { t.W = 1 << (int)((f >> 20) & 15); t.H = 1 << (int)((f >> 24) & 15); }
        uint wr = G(inst, 0x1a08 + u * 32);
        t.WrapS = (int)(wr & 0xff); t.WrapT = (int)(wr >> 8) & 15;
        t.Base = G(inst, 0x1a00 + u * 32);
        uint flt = G(inst, 0x1a14 + u * 32);
        t.MagF = (int)(flt >> 24) & 15; t.MinF = (int)(flt >> 16) & 15;
        t.Lin = t.MagF == 2;
        // TEX_FORMAT bits 16-19 = the mipmap level count (the 45.23 driver: 6 for a 32x32 chain); the levels are packed in memory whether
        // or not the min filter uses them (cube faces follow one another by the whole chain)
        int cnt = (int)(f >> 16) & 15;
        t.Levels = !t.Rect && cnt > 1 ? cnt : 1;
        t.Mip = t.Levels > 1 && t.MinF >= 3;
        if (t.Fmt == 0xb) { uint p = G(inst, 0x1840 + u * 4); t.Pal = p & ~0x3fu; t.PalDma = G(inst, ((p & 2) != 0 ? 0x188 : 0x184) | 0x8000); }   // TEX_PALETTE_OFFSET (A8R8G8B8 entries)
        t.Ok = t.W > 0 && t.H > 0 && t.Dma != 0;
        t.Bpp = TexBpp(t.Fmt);
        if (!NoTexSwz)
        {   // nouveau nv30-40_3d.xml: TEX_FILTER bits 28-31 = SIGNED_ALPHA / RED / GREEN / BLUE; TEX_SWIZZLE bits 0-15 = S0 (zero / one / S1) and
            // S1 (W / Z / Y / X) per output x, y, z, w (0xAAE4 = identity). Far Cry's water bump map (X8L8V8U8) uses both: 0xAA6C swaps R and B
            // so du, dv, L arrive as x, y, z, with du and dv signed.
            t.Sgn = flt >> 28;
            uint sw = G(inst, 0x1a10 + u * 32) & 0xffff;
            t.Swz = sw is 0xaae4 or 0 ? 0 : sw;
        }
        return t;
    }

    private readonly float[] _ftx = new float[4];
    private static readonly bool NoBeml = Environment.GetEnvironmentVariable("X86_NVNOBEML") == "1";   // old: FP opcode 0x34 copied its first operand
    private static readonly bool NoTexSwz = Environment.GetEnvironmentVariable("X86_NVNOTEXSWZ") == "1";   // old: TEX_SWIZZLE and the signed channels ignored

    /// <summary>A texture sample as floats r, g, b, a (into o[0..3]) with the unit's signed channels and swizzle applied (the plain
    /// /255 decode of RTex when the unit has neither). Signed channels are filtered as signed values (the DSDT8 lesson).</summary>
    private void RTexF(uint inst, int unit, float u, float v, float r, float bias, float[] o)
    {
        ref var t = ref _rtex[unit & 15];
        if (!t.Ok || (t.Sgn == 0 && t.Swz == 0) || _rcube[unit & 15])
        {
            uint c = RTex(inst, unit, u, v, r, bias);
            float[] d = Div255; o[0] = d[(c >> 16) & 0xff]; o[1] = d[(c >> 8) & 0xff]; o[2] = d[c & 0xff]; o[3] = d[c >> 24];   // (= x / 255f, a table: t002)
        }
        else if (t.Sgn == 0 || !t.Lin)
        {
            uint c = t.Sgn == 0 ? SampleLevel(t, 0, u, v, t.Lin) : Texel(t, 0, t.W, t.H, (int)MathF.Floor(t.Rect ? u : u * t.W), (int)MathF.Floor(t.Rect ? v : v * t.H));
            o[0] = 0; o[1] = 0; o[2] = 0; o[3] = 0; TexAcc(c, t.Sgn, 1, o);
        }
        else
        {
            float fu = (t.Rect ? u : u * t.W) - 0.5f, fv = (t.Rect ? v : v * t.H) - 0.5f;
            int x0 = (int)MathF.Floor(fu), y0 = (int)MathF.Floor(fv); float ax = fu - x0, ay = fv - y0;
            o[0] = 0; o[1] = 0; o[2] = 0; o[3] = 0;
            TexAcc(Texel(t, 0, t.W, t.H, x0, y0), t.Sgn, (1 - ax) * (1 - ay), o); TexAcc(Texel(t, 0, t.W, t.H, x0 + 1, y0), t.Sgn, ax * (1 - ay), o);
            TexAcc(Texel(t, 0, t.W, t.H, x0, y0 + 1), t.Sgn, (1 - ax) * ay, o); TexAcc(Texel(t, 0, t.W, t.H, x0 + 1, y0 + 1), t.Sgn, ax * ay, o);
        }
        if (t.Swz != 0 && t.Ok)
        {
            float x = o[0], y = o[1], z = o[2], w = o[3];
            for (int k = 0; k < 4; k++)
            {
                uint s0 = (t.Swz >> (14 - 2 * k)) & 3, s1 = (t.Swz >> (6 - 2 * k)) & 3;
                o[k] = s0 == 0 ? 0 : s0 == 1 ? 1 : s1 switch { 3 => x, 2 => y, 1 => z, _ => w };
            }
        }
    }

    /// <summary>Div255[i] = i / 255f exactly (the division done once; Q2-10 t002).</summary>
    private static readonly float[] Div255 = MakeDiv255();
    private static float[] MakeDiv255() { var d = new float[256]; for (int i = 0; i < 256; i++) d[i] = i / 255f; return d; }

    /// <summary>o += wgt x the ARGB texel as r, g, b, a floats, the channels in sgn (bit 0 A, 1 R, 2 G, 3 B) as signed bytes.</summary>
    private static void TexAcc(uint c, uint sgn, float wgt, float[] o)
    {
        static float Ch(uint b, bool s) => s ? MathF.Max(-1, (sbyte)(byte)b / 127f) : b / 255f;
        o[0] += wgt * Ch((c >> 16) & 0xff, (sgn & 2) != 0); o[1] += wgt * Ch((c >> 8) & 0xff, (sgn & 4) != 0);
        o[2] += wgt * Ch(c & 0xff, (sgn & 8) != 0); o[3] += wgt * Ch(c >> 24, (sgn & 1) != 0);
    }

    private Tex[] _rtex = new Tex[16];   // (not readonly: a raster context points it at its batch, NvGeForce.RasterMt.cs)

    private bool[] _rcube = new bool[16];

    // diagnostics: X86_NVTEXDUMP=DIR writes each texture the rasterizer samples (once per base/format/size) as a BMP, through Texel()
    private static readonly string? TexDumpDir = Environment.GetEnvironmentVariable("X86_NVTEXDUMP");
    private readonly HashSet<string> _dumped = new();
    private void DumpTex(in Tex t)
    {
        string key = $"{t.Base:X}_{t.Fmt:X}_{t.W}x{t.H}";
        if (_dumped.Count > 64 || !_dumped.Add(key)) return;
        int w = Math.Min(t.W, 1024), h = Math.Min(t.H, 1024);
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
        {
            uint c = Texel(t, x, y); int o = ((h - 1 - y) * w + x) * 4;
            px[o] = (byte)c; px[o + 1] = (byte)(c >> 8); px[o + 2] = (byte)(c >> 16); px[o + 3] = 255;
        }
        using var f = System.IO.File.Create(System.IO.Path.Combine(TexDumpDir!, key + ".bmp"));
        using var bw = new System.IO.BinaryWriter(f);
        bw.Write((ushort)0x4d42); bw.Write(54 + px.Length); bw.Write(0); bw.Write(54);
        bw.Write(40); bw.Write(w); bw.Write(h); bw.Write((ushort)1); bw.Write((ushort)32); bw.Write(0); bw.Write(px.Length); bw.Write(2835); bw.Write(2835); bw.Write(0); bw.Write(0);
        bw.Write(px);
    }

    private string RTexInfo(uint inst, int u)
    {
        var t = RTexUnit(inst, u);
        if (!t.Ok) return $"off (en {G(inst, 0x1a0c + u * 32):X})";
        var (vr, ad) = DmaAddr(t.Dma, t.Base);
        return $"fmt {t.Fmt:X} {t.W}x{t.H} rect {t.Rect} base {t.Base:X} {(vr ? "vram" : "sys")} {ad:X} f {G(inst, 0x1a04 + u * 32):X} wrap {G(inst, 0x1a08 + u * 32):X} filt {G(inst, 0x1a14 + u * 32):X} swz {G(inst, 0x1a10 + u * 32):X} t00 {Texel(t, 0, 0):X8} tmid {Texel(t, t.W / 2, t.H / 2):X8}";
    }

    private uint RTex(uint inst, int unit, float u, float v, float r, float bias)
    {
        ref var t = ref _rtex[unit & 15];
        if (!t.Ok) return 0xff000000;
        if (!_rcube[unit & 15]) return SampleLevel(t, 0, u, v, t.Lin);
        // a cube map: the face from the major axis (+X, -X, +Y, -Y, +Z, -Z), each face a full (mip) chain after the previous one
        float ax = MathF.Abs(u), ay = MathF.Abs(v), az = MathF.Abs(r);
        int face; float sc, tc, ma;
        if (ax >= ay && ax >= az) { face = u >= 0 ? 0 : 1; ma = ax; sc = u >= 0 ? -r : r; tc = -v; }
        else if (ay >= az) { face = v >= 0 ? 2 : 3; ma = ay; sc = u; tc = v >= 0 ? r : -r; }
        else { face = r >= 0 ? 4 : 5; ma = az; sc = r >= 0 ? u : -u; tc = -v; }
        if (ma == 0) return 0xff000000;
        float fu = (sc / ma + 1) * 0.5f, fv = (tc / ma + 1) * 0.5f;
        uint faceBytes = 0; int w = t.W, h = t.H;
        for (int l = 0; l < t.Levels; l++) { faceBytes += LevelBytes(t.Fmt, w, h); w = Math.Max(1, w >> 1); h = Math.Max(1, h >> 1); }
        faceBytes = (faceBytes + CubeAlign - 1) & ~(CubeAlign - 1);   // (faces 256-byte aligned: GT1 32x32 X8R8G8B8 faces 0x1600 apart)
        var tf = t; tf.Base = t.Base + (uint)face * faceBytes; tf.Addr = t.Addr + (uint)face * faceBytes; tf.WrapS = tf.WrapT = 3;
        return SampleLevel(tf, 0, fu, fv, tf.Lin);
    }

    private RVert Moved(RVert v, float dx, float dy)
    {
        var r = ClipVert(); r.X = v.X + dx; r.Y = v.Y + dy; r.Z = v.Z; r.Iw = v.Iw;
        Array.Copy(v.Var, r.Var, 64);
        return r;
    }
    private static readonly float[] SpriteU = { 0, 1, 1, 0 }, SpriteV = { 0, 0, 1, 1 };

    /// <summary>A point: a screen-aligned square of the point size (output 6 .x, or POINT_SIZE), texcoords 0..1 across it when point
    /// sprites are on (0x1EE8 POINT_SPRITE).</summary>
    private void RPoint(uint inst, RVert v)
    {
        float size = v.Var[6 * 4] > 0 ? v.Var[6 * 4] : F32(G(inst, 0x1ee0));
        if (!(size > 0)) size = 1;
        float h = Math.Clamp(size, 1, 256) * 0.5f;
        bool sprite = (G(inst, 0x1ee8) & 1) != 0;
        int mark = _rs.ClipN;   // (the pooled corner vertices are free again once the two triangles are drawn)
        RVert q0 = Moved(v, -h, -h), q1 = Moved(v, h, -h), q2 = Moved(v, h, h), q3 = Moved(v, -h, h);
        if (sprite)
            for (int k = 0; k < 4; k++)
            {
                var qk = k == 0 ? q0 : k == 1 ? q1 : k == 2 ? q2 : q3;
                for (int t = 0; t < 8; t++) { qk.Var[(8 + t) * 4] = SpriteU[k]; qk.Var[(8 + t) * 4 + 1] = SpriteV[k]; }
            }
        _noCullR = true;
        try { RTri(inst, q0, q1, q2); RTri(inst, q0, q2, q3); } finally { _noCullR = false; _rs.ClipN = mark; }
    }

    /// <summary>A line: a one-pixel-wide quad along it.</summary>
    private void RLine(uint inst, RVert a, RVert b)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y;
        float len = MathF.Sqrt(dx * dx + dy * dy); if (len == 0) return;
        float nx = -dy / len * 0.5f, ny = dx / len * 0.5f;
        _noCullR = true;
        int mark = _rs.ClipN;
        try
        {
            var a0 = Moved(a, nx, ny); var a1 = Moved(a, -nx, -ny); var b0 = Moved(b, nx, ny); var b1 = Moved(b, -nx, -ny);
            RTri(inst, a0, b0, b1); RTri(inst, a0, b1, a1);
        }
        finally { _noCullR = false; _rs.ClipN = mark; }
    }
    private bool _noCullR;

    /// <summary>Near-plane clipping: a triangle with a vertex at w <= 0 is clipped against w >= eps in clip space (x*w, y*w, z*w, w; the
    /// screen positions are the projected ones), varyings linear in clip space, and the pieces drawn.</summary>
    private void RTri(uint inst, RVert a, RVert b, RVert c)
    {
        _dc[0]++;
        bool inW = a.Iw > 0 && b.Iw > 0 && c.Iw > 0;
        const float Gb = 8192;   // guard band: screen x/y beyond it (tiny positive w near the eye) overflow the int bbox and the edge maths
        static bool InGb(RVert v) => v.X >= -Gb && v.X <= Gb && v.Y >= -Gb && v.Y <= Gb;
        bool gbOk = NoGuardClip || (InGb(a) && InGb(b) && InGb(c));
        if (inW && gbOk && (!_clipZ || (a.Z >= _clipZ0 && b.Z >= _clipZ0 && c.Z >= _clipZ0))) { RTriIn(inst, a, b, c); return; }
        // homogeneous clipping (screen x, y, z times w are linear in clip space): w >= eps, and for clip-space programs the D3D near
        // plane (depth >= the viewport's z translate); varyings linear in clip space
        int mark = _rs.ClipN;
        try { RTriClip(inst, a, b, c, gbOk); } finally { _rs.ClipN = mark; }
    }

    private void RTriClip(uint inst, RVert a, RVert b, RVert c, bool gbOk)
    {
        const float Gb = 8192;
        const float eps = 1e-5f;
        static float W(RVert v) => v.Iw == 0 ? -1 : 1 / v.Iw;
        var poly = _rs.PolyA; poly.Clear(); poly.Add(a); poly.Add(b); poly.Add(c);
        var outp = _rs.PolyB;
        for (int plane = 0; plane < 6; plane++)
        {
            if (plane == 1 && !_clipZ) continue;
            if (plane >= 2 && gbOk) break;
            float D(RVert v) { float w = W(v); return plane switch { 0 => w - eps, 1 => (v.Z - _clipZ0) * w, 2 => (v.X + Gb) * w, 3 => (Gb - v.X) * w, 4 => (v.Y + Gb) * w, _ => (Gb - v.Y) * w }; }
            outp.Clear();
            for (int i = 0; i < poly.Count; i++)
            {
                RVert p = poly[i], q = poly[(i + 1) % poly.Count];
                float dp = D(p), dq = D(q);
                bool pin = dp >= 0, qin = dq >= 0;
                if (pin) outp.Add(p);
                if (pin != qin)
                {
                    float t = dp / (dp - dq);
                    float wp = W(p), wq = W(q);
                    var r = ClipVert();
                    float cxp = p.X * wp, cyp = p.Y * wp, czp = p.Z * wp, cxq = q.X * wq, cyq = q.Y * wq, czq = q.Z * wq;
                    float w = wp + (wq - wp) * t;
                    if (w <= 0) w = eps;
                    r.X = (cxp + (cxq - cxp) * t) / w; r.Y = (cyp + (cyq - cyp) * t) / w; r.Z = (czp + (czq - czp) * t) / w; r.Iw = 1 / w;
                    for (int k = 0; k < 64; k++) r.Var[k] = p.Var[k] + (q.Var[k] - p.Var[k]) * t;
                    outp.Add(r);
                }
            }
            (poly, outp) = (outp, poly);
            if (poly.Count < 3) { _dc[1]++; return; }
        }
        for (int i = 1; i + 1 < poly.Count; i++) RTriIn(inst, poly[0], poly[i], poly[i + 1]);
    }
    private bool _clipZ; private float _clipZ0; private int _zDiag;
    private static readonly bool NoGuardClip = Environment.GetEnvironmentVariable("X86_NVNOGB") == "1";   // old: no guard-band clipping

    /// <summary>X86_NVNORASTER=1: count 3D triangles but draw no pixels. Guest timing does not depend on host speed, so a long benchmark
    /// (3DMark2000/2001 SE) reaches its score many times faster; the 2D/GDI score screens still draw. Pictures of 3D scenes are blank.</summary>
    internal static readonly bool NoRaster = Environment.GetEnvironmentVariable("X86_NVNORASTER") == "1";

    private void RtSnap(uint inst)
    {
        ref var s = ref _rs.Rt;
        _rs.RtValid = true; _rs.RtInst = inst; _rtEpoch++;
        uint rtf = G(inst, 0x208), pitches = G(inst, 0x20c);
        s.Rtf = rtf; s.Cfmt = (int)(rtf & 0x1f); s.Cbpp = s.Cfmt == 3 ? 2 : s.Cfmt == 9 ? 1 : 4;
        s.Z16 = ((rtf >> 5) & 7) == 1;
        uint cdma = G(inst, 0x194 | 0x8000), zdma = G(inst, 0x198 | 0x8000);
        s.Cbase = (cdma != 0 ? DmaAddr(cdma, G(inst, 0x210)).addr : G(inst, 0x210)) & VramMask;
        s.Zbase = (zdma != 0 ? DmaAddr(zdma, G(inst, 0x214)).addr : G(inst, 0x214)) & VramMask;
        s.Cpitch = (int)(pitches & 0xffff); s.Zpitch = (int)(pitches >> 16);
        uint hz = G(inst, 0x200), vt = G(inst, 0x204);
        s.Rx0 = (int)(hz & 0xffff); s.Rw = (int)(hz >> 16); s.Ry0 = (int)(vt & 0xffff); s.Rh = (int)(vt >> 16);
        s.Sh = G(inst, 0x8c0); s.Sv = G(inst, 0x8c4);
        s.Zt = G(inst, 0xa74) != 0; s.Zw = G(inst, 0xa70) != 0;
        s.Zf = G(inst, 0xa6c);
        if (ZEqLoose && s.Zf == 0x202) s.Zf = 0x203;
        s.At = G(inst, 0x304) != 0; s.Af = G(inst, 0x308); s.Aref = (G(inst, 0x30c) & 0xff) / 255f;
        s.Blend = G(inst, 0x310) != 0;
        s.Bs = G(inst, 0x314); s.Bd = G(inst, 0x318); s.Beq = G(inst, 0x320); s.Bcol = G(inst, 0x31c);
        uint cmask = G(inst, 0x324);
        if (cmask == 0 && !_rankineMaskSeen) cmask = 0x01010101;
        s.Keep = ((cmask & 0xff) == 0 ? 0xffu : 0) | ((cmask & 0xff00) == 0 ? 0xff00u : 0) | ((cmask & 0xff0000) == 0 ? 0xff0000u : 0) | ((cmask & 0xff000000) == 0 ? 0xff000000u : 0);
        // VP on, FP off (ENGINE 0x106: CPU test 2): the combiners read the units directly, projective (experiment X86_NVRC=1: register
        // combiners when ENGINE bit 0 is clear - the 45.23 driver draws with the FP then too, so off by default)
        s.UseRc = RcOn ? (G(inst, 0x1e94) & 1) == 0 : !RcOffNoFp && (G(inst, 0x1e94) & 3) == 2;
        s.Cull = G(inst, 0x183c); s.CullFace = G(inst, 0x1830); s.FrontWind = G(inst, 0x1834);
        s.St2 = G(inst, 0x348) != 0;
        for (int k = 0; k < 8; k++) { _rs.StF[k] = G(inst, 0x328 + k * 4); _rs.StB[k] = G(inst, 0x348 + k * 4); }
        for (int u = 0; u < 16; u++) { _rtex[u] = RTexUnit(inst, u); _rcube[u] = (G(inst, 0x1a04 + u * 32) & 4) != 0; TexResolve(ref _rtex[u], true); }
        if (GpuTiming) RFragCost(s);
    }

    private void RTriIn(uint inst, RVert a, RVert b, RVert c)
    {
        float area = (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y);
        if (area == 0 || float.IsNaN(area)) { _dc[2]++; return; }
        // the draw's state (G() cannot change during a draw; retaken after a triangle that could write into PRAMIN)
        if (!_rs.RtValid || _rs.RtInst != inst) RtSnap(inst);
        ref readonly var s = ref _rs.Rt;
        if (s.Cull != 0 && !_noCullR)
        {
            bool ccw = area < 0;                                       // (y grows downward on the screen)
            bool front = s.FrontWind == 0x900 ? !ccw : ccw;
            uint cf = s.CullFace;
            if (cf == 0x408 || (cf == 0x405 && !front) || (cf == 0x404 && front)) { _dc[3]++; if (GpuTiming) _dCull++; return; }
        }
        RankineTris++;
        if (NoRaster) return;
        // the target
        int cbpp = s.Cbpp;
        bool z16 = s.Z16;
        uint cbase = s.Cbase, zbase = s.Zbase;
        int cpitch = s.Cpitch, zpitch = s.Zpitch;
        int rx0 = s.Rx0, rw = s.Rw, ry0 = s.Ry0, rh = s.Rh;
        uint sh = s.Sh, sv = s.Sv;
        int cx0 = Math.Max(rx0, (int)(sh & 0xffff)), cx1 = Math.Min(rx0 + rw, (int)(sh & 0xffff) + (int)(sh >> 16));
        int cy0 = Math.Max(ry0, (int)(sv & 0xffff)), cy1 = Math.Min(ry0 + rh, (int)(sv & 0xffff) + (int)(sv >> 16));
        if (sh == 0 && sv == 0) { cx0 = rx0; cx1 = rx0 + rw; cy0 = ry0; cy1 = ry0 + rh; }
        int x0 = Math.Max(cx0, (int)MathF.Floor(MathF.Min(a.X, MathF.Min(b.X, c.X)))), x1 = Math.Min(cx1 - 1, (int)MathF.Ceiling(MathF.Max(a.X, MathF.Max(b.X, c.X))));
        int y0 = Math.Max(cy0, (int)MathF.Floor(MathF.Min(a.Y, MathF.Min(b.Y, c.Y)))), y1 = Math.Min(cy1 - 1, (int)MathF.Ceiling(MathF.Max(a.Y, MathF.Max(b.Y, c.Y))));
        if (GpuTiming) GTri(Covered(area, x0, x1, y0, y1), _rFragClkQ8, 4, _rFragBytesQ8);   // (counted on this thread before any worker sees it)
        if (x1 < x0 || y1 < y0 || (long)(x1 - x0 + 1) * (y1 - y0 + 1) > 4 << 20) { _dc[4]++; return; }
        int zbpp = z16 ? 2 : 4;
        // the texture DMA objects stay resolved unless this triangle's writes can reach PRAMIN: then per-texel lookups, and a new snapshot next time
        bool ramin = WritesReachRamin(cbase, cpitch, cbpp, zbase, zpitch, zbpp, x1, y1);
        if (ramin)
        {
            for (int u = 0; u < 16; u++) { _rtex[u].Fast = false; _rtex[u].PalFast = false; }
            _rs.RtValid = false;
        }
        if (TexDumpDir != null) for (int u = 0; u < 4; u++) if (_rtex[u].Ok) DumpTex(_rtex[u]);
        // stencil (Z24S8 only: the low byte of the zeta word); two-sided when STENCIL_ENABLE(1) is set
        bool frontFace = (area < 0) == (s.FrontWind != 0x900);
        uint[] sk = (!frontFace && s.St2) ? _rs.StB : _rs.StF;
        var q = new RSet { X0 = x0, X1 = x1, Y0 = y0, Y1 = y1 };
        q.St = !z16 && zpitch > 0 && sk[0] != 0 && !NoStencil;
        q.SWm = sk[1] & 0xff; q.SFn = sk[2]; q.SRef = sk[3] & 0xff; q.SMsk = sk[4] & 0xff;
        q.SOpF = sk[5]; q.SOpZf = sk[6]; q.SOpZp = sk[7];
        bool useRc = s.UseRc;
        // the interpolated inputs anything reads: the FP's own (useRc: none), the combiners' COL0 / COL1 / FOGC, and TC0-3 when the
        // combiners sample the units themselves; every one when diagnostics are on
        bool rcRuns = useRc || FpRcEnv != "0";
        q.FinMask = OpLog != null ? 0xffe : ((useRc ? 0 : _fpFinMask) | (rcRuns ? 0b1110 : 0) | (rcRuns && (useRc || (_fpPacks && PackNative)) ? 0xf0 : 0)) & 0xffe;
        q.Inv = 1 / area;
        if (Mt is { } mt) { MtRankineTri(mt, inst, a, b, c, ref q, ramin); return; }
        if (PcProbe.NoPix) return;   // (X86_NVNOPIX: the ceiling test, PcProbe.cs)
        RPix(inst, a, b, c, ref q, y0, y1);
    }

    private static readonly bool VecSkip = Environment.GetEnvironmentVariable("X86_NVNOVECSKIP") != "1" && Vector.IsHardwareAccelerated;
#if !BROKENNES_LITE
    private static readonly Vector<float> VecOff = MakeVecOff();
#endif
#if !BROKENNES_LITE
    private static Vector<float> MakeVecOff() { var o = new float[Vector<float>.Count]; for (int i = 0; i < o.Length; i++) o[i] = i + 0.5f; return new Vector<float>(o); }
#endif
    /// <summary>The pixels of a set-up Rankine triangle in rows ya..yb (the draw state in _rs.Rt and the per-draw fields; called by the
    /// producer for the whole bbox, or by a raster worker for its bands).</summary>
    private void RPix(uint inst, RVert a, RVert b, RVert c, ref RSet q, int ya, int yb)
    {
        if (PcProbe.NoPixLoops) return;   // (X86_NVNOPIX=2: the ceiling test, PcProbe.cs)
        ref readonly var s = ref _rs.Rt;
        int cfmt = s.Cfmt, cbpp = s.Cbpp;
        bool z16 = s.Z16;
        uint cbase = s.Cbase, zbase = s.Zbase;
        int cpitch = s.Cpitch, zpitch = s.Zpitch;
        int x0 = q.X0, x1 = q.X1;
        bool zt = s.Zt, zw = s.Zw;
        uint zf = s.Zf;
        bool at = s.At; uint af = s.Af; float aref = s.Aref;
        bool blend = s.Blend;
        uint bs = s.Bs, bd = s.Bd, beq = s.Beq, bcol = s.Bcol;
        byte[]? btab = blend ? BlendTable(bs, bd, beq) : null;   // (s13: channel-local blend modes as a table of Blend's own results)
        uint keep = s.Keep;
        float zmax = z16 ? 65535f : 16777215f;
        int zbpp = z16 ? 2 : 4;
        bool st = q.St;
        uint sWm = q.SWm, sFn = q.SFn, sRef = q.SRef, sMsk = q.SMsk;
        uint sOpF = q.SOpF, sOpZf = q.SOpZf, sOpZp = q.SOpZp;
        bool useRc = s.UseRc;
        bool zTest = zt && zpitch > 0, zWrite = zt && zw && zpitch > 0;
        float aX = a.X, aY = a.Y, bX = b.X, bY = b.Y, cX = c.X, cY = c.Y, aZ = a.Z, bZ = b.Z, cZ = c.Z, aW = a.Iw, bW = b.Iw, cW = c.Iw;
        float[] av = a.Var, bv = b.Var, cv = c.Var;
        byte[] ram = _v.Ram;
        uint vmask = VramMask; long vlast = VramBytes - 4;
        int finMask = q.FinMask;
        float inv = q.Inv;
        // s13: whole runs of VN pixels whose edge weights all fail are skipped with one vector test (the same float operations
        // as the scalar test below, lane by lane; a run with any pixel that might be inside goes through the scalar loop as before)
        int vn = Vector<float>.Count; bool vskip = VecSkip && vn >= 4 && x1 - x0 + 1 >= vn;
#if !BROKENNES_LITE
        Vector<float> vaX = new(aX), vbX = new(bX), vcX = new(cX), vinv = new(inv), vone = new(1f), vzero = Vector<float>.Zero, voff = VecOff;
#endif
        for (int y = ya; y <= yb; y++)
        {
            float py = y + 0.5f;
#if !BROKENNES_LITE
            Vector<float> vaY = new(aY - py), vbY = new(bY - py), vcY = new(cY - py);
#endif
            int chk = x0;
            for (int x = x0; x <= x1; x++)
            {
#if !BROKENNES_LITE   // Lite: Mono's WASM AOT (LLVM 19) emits bitcode emcc rejects ("Invalid record") for this Vector<T> block; Lite runs the scalar test only
                if (vskip && x == chk)
                {
                    chk = x + vn;
                    if (x + vn - 1 <= x1)
                    {
                        var vpx = new Vector<float>((float)x) + voff;
                        var v0 = ((vbX - vpx) * vcY - (vcX - vpx) * vbY) * vinv;
                        var v1 = ((vcX - vpx) * vaY - (vaX - vpx) * vcY) * vinv;
                        var v2 = vone - v0 - v1;
                        if (Vector.EqualsAll(Vector.LessThan(v0, vzero) | Vector.LessThan(v1, vzero) | Vector.LessThan(v2, vzero), new Vector<int>(-1))) { x += vn - 1; continue; }
                    }
                }
#endif
                float px = x + 0.5f;
                float w0 = ((bX - px) * (cY - py) - (cX - px) * (bY - py)) * inv;
                float w1 = ((cX - px) * (aY - py) - (aX - px) * (cY - py)) * inv;
                float w2 = 1 - w0 - w1;
                if (w0 < 0 || w1 < 0 || w2 < 0) continue;
                float z = aZ * w0 + bZ * w1 + cZ * w2;
                uint za = (uint)(zbase + y * zpitch + x * zbpp) & vmask;
                uint zi = (uint)Math.Clamp(z * zmax, 0, zmax);   // (z from the program is 0..1: D3D depth)
                uint sOld = st ? (uint)ram[za] : 0u;
                if (st && !Cmp(sFn, sRef & sMsk, sOld & sMsk)) { _dc[5]++; StencilOp(za, sOld, sOpF, sRef, sWm); continue; }
                if (zTest)
                {
                    uint zold = z16 ? (uint)(ram[za] | ram[(za + 1) & vmask] << 8) : (za <= vlast ? BitConverter.ToUInt32(ram, (int)za) >> 8 : 0);
                    if (!Cmp(zf, zi, zold)) { _dc[6]++; if (st) StencilOp(za, sOld, sOpZf, sRef, sWm); continue; }
                }
                if (st) StencilOp(za, sOld, sOpZp, sRef, sWm);
                // varyings, perspective correct
                float q0 = w0 * aW, q1 = w1 * bW, q2 = w2 * cW, qs = 1 / (q0 + q1 + q2);
                if (!float.IsFinite(qs)) { _dc[9]++; continue; }
                q0 *= qs; q1 *= qs; q2 *= qs;
                _fin[0] = px; _fin[1] = py; _fin[2] = z; _fin[3] = aW * w0 + bW * w1 + cW * w2;
                LerpAll(av, bv, cv, q0, q1, q2, finMask);
                if (_pixDiag < 12 && OpLog != null && ((x ^ y) & 127) == 0) { _pixDiag++; OpLog($"rankine px {x},{y} tc0 ({_fin[16]:F3},{_fin[17]:F3},{_fin[18]:F3},{_fin[19]:F3}) col0 ({_fin[4]:F2},{_fin[5]:F2},{_fin[6]:F2}) verts tc ({a.Var[32]:F2},{a.Var[33]:F2}) ({b.Var[32]:F2},{b.Var[33]:F2}) ({c.Var[32]:F2},{c.Var[33]:F2})"); }
                if (useRc)
                {
                    RunRc(inst, false);
                    if (_pkDiag < 40 && OpLog != null && DiagFp != 0 && G(inst, 0x8e4) == DiagFp && ((x ^ y) & 31) == 0) RcnDiag(inst, x, y);
                }
                else
                {
                    if (!RunFp(inst, x, y)) { _dc[7]++; continue; }
                    if (FpRcEnv != "0") RunRc(inst, !(_fpPacks && PackNative));   // (ENGINE bit 0 clear - loading-screen 2D draws, CPU test 2: FP output as is)
                    // the NV30 pipe: the FP's H0-H3 feed the register combiners as "textures" 0-3
                    if (_pkDiag < 40 && OpLog != null && (DiagFp != 0 ? G(inst, 0x8e4) == DiagFp : _fpPacks) && ((x ^ y) & 31) == 0) PkDiag(inst, x, y);
                }
                var o = _fpHalfOut ? _fh : _fr;
                float cr = Math.Clamp(o[0], 0, 1), cg = Math.Clamp(o[1], 0, 1), cb = Math.Clamp(o[2], 0, 1), ca = Math.Clamp(o[3], 0, 1);
                if (at && !Cmp(af, (uint)(ca * 255 + 0.5f), (uint)(aref * 255 + 0.5f))) { _dc[8]++; continue; }
                uint ca8 = (uint)(ca * 255 + 0.5f) << 24 | (uint)(cr * 255 + 0.5f) << 16 | (uint)(cg * 255 + 0.5f) << 8 | (uint)(cb * 255 + 0.5f);
                uint caddr = (uint)(cbase + y * cpitch + x * cbpp) & vmask;
                uint dst = cbpp == 4 ? (caddr <= vlast ? BitConverter.ToUInt32(ram, (int)caddr) : 0)
                         : cbpp == 2 ? C565((uint)(ram[caddr] | ram[(caddr + 1) & vmask] << 8)) : ram[caddr] * 0x010101u;
                uint outc = btab != null ? BlendT(btab, ca8, dst) : blend ? Blend(ca8, dst, bs, bd, beq, bcol) : ca8;
                outc = (outc & ~keep) | (dst & keep);
                if (cbpp == 4 && caddr <= vlast) BitConverter.TryWriteBytes(ram.AsSpan((int)caddr), cfmt == 5 ? outc | 0xff000000 : outc);
                else if (cbpp == 2) { uint p = ((outc >> 8) & 0xf800) | ((outc >> 5) & 0x07e0) | ((outc >> 3) & 0x1f); ram[caddr] = (byte)p; ram[(caddr + 1) & vmask] = (byte)(p >> 8); }
                else if (cbpp == 1) ram[caddr] = (byte)outc;
                if (zWrite)
                {
                    if (z16) { ram[za] = (byte)zi; ram[(za + 1) & vmask] = (byte)(zi >> 8); }
                    else if (za <= vlast) BitConverter.TryWriteBytes(ram.AsSpan((int)za), zi << 8 | (BitConverter.ToUInt32(ram, (int)za) & 0xff));
                }
                RankinePixels++;
            }
        }
    }

    /// <summary>_fin[1..11] (COL0, COL1, FOGC, TC0-7) = the vertices' outputs 3, 4, 5, 8-15 at the perspective weights q0..q2, for the
    /// inputs in mask (bit n = _fin vec4 n; the others keep stale values nobody reads).</summary>
    private void LerpAll(float[] av, float[] bv, float[] cv, float q0, float q1, float q2, int mask)
    {
        if (av.Length < 64 || bv.Length < 64 || cv.Length < 64 || _fin.Length < 48) throw new IndexOutOfRangeException();
        ref float f = ref MemoryMarshal.GetArrayDataReference(_fin);
        ref float ra = ref MemoryMarshal.GetArrayDataReference(av), rb = ref MemoryMarshal.GetArrayDataReference(bv), rc = ref MemoryMarshal.GetArrayDataReference(cv);
        for (int m = mask & 0xffe; m != 0; m &= m - 1)
        {
            int s = BitOperations.TrailingZeroCount(m), d = s * 4, o = (s <= 3 ? s + 2 : s + 4) * 4;
            for (int k = 0; k < 4; k++) Unsafe.Add(ref f, d + k) = Unsafe.Add(ref ra, o + k) * q0 + Unsafe.Add(ref rb, o + k) * q1 + Unsafe.Add(ref rc, o + k) * q2;
        }
    }

    private void RcnDiag(uint inst, int x, int y)
    {
        _pkDiag++;
        OpLog!($"rankine rcn {x},{y} tc1 ({_fin[20]:F3},{_fin[21]:F3},{_fin[22]:F3},{_fin[23]:F3}) tex1 {RTexInfo(inst, 1).Split(' ')[1]} col0 ({_fin[4]:F2},{_fin[5]:F2},{_fin[6]:F2}) -> ({_fr[0]:F2},{_fr[1]:F2},{_fr[2]:F2},{_fr[3]:F2}){_rcTrace}");
    }

    private void PkDiag(uint inst, int x, int y)
    {
        _pkDiag++;
        if (_pkDiag == 1) OpLog!($"rankine rcregs {string.Join(" ", Enumerable.Range(0, 72).Select(i => G(inst, 0x8e0 + i * 4).ToString("X")))}");
        OpLog!($"rankine pk {x},{y} fp {G(inst, 0x8e4):X} H0 ({_fh[0]:F2},{_fh[1]:F2},{_fh[2]:F2},{_fh[3]:F2}) H1 ({_fh[4]:F2},{_fh[5]:F2},{_fh[6]:F2}) H2 ({_fh[8]:F2},{_fh[9]:F2},{_fh[10]:F2}) H3 ({_fh[12]:F2},{_fh[13]:F2},{_fh[14]:F2}) tc1 ({_fin[20]:F3},{_fin[21]:F3},{_fin[22]:F3},{_fin[23]:F3}) c58 ({F32(_vpConst[232]):G4},{F32(_vpConst[233]):G4},{F32(_vpConst[234]):G4}) tc4 ({_fin[32]:F2},{_fin[33]:F2},{_fin[34]:F2}) tc5 ({_fin[36]:F2},{_fin[37]:F2},{_fin[38]:F2}) pk {string.Join(" ", Enumerable.Range(0, 8).Select(i => $"[{_pk[i * 4]:F2},{_pk[i * 4 + 1]:F2},{_pk[i * 4 + 2]:F2},{_pk[i * 4 + 3]:F2}]"))} col0 ({_fin[4]:F2},{_fin[5]:F2},{_fin[6]:F2},{_fin[7]:F2}) -> ({_fr[0]:F2},{_fr[1]:F2},{_fr[2]:F2},{_fr[3]:F2}){_rcTrace}");
    }
    private bool _rankineMaskSeen;
    private int _pixDiag;

    private static readonly bool RcOn = Environment.GetEnvironmentVariable("X86_NVRC") == "1";
    private static readonly bool RcOffNoFp = Environment.GetEnvironmentVariable("X86_NVRC") == "0";

    /// <summary>The register combiner path (ENGINE without the FP bit; envytools nv30-40_3d RC_*): textures 0-3 sampled at their
    /// (projected) coordinates, up to 8 general stages (RC_IN/OUT at 0x900 + 32 n, per-stage constants when RC_ENABLE says so), then
    /// the final combiner (0x8F4 / 0x8F8). Same register encoding as Celsius / Kelvin. Result in R0.</summary>
    private static readonly uint RcStageMask0 = Convert.ToUInt32(Environment.GetEnvironmentVariable("X86_NVRCSTAGE0") ?? "1100F000", 16);   // (bit 24: the D3D9 fixed-function passes (Far Cry) set it with no 12-19 bits and leave the global
    private static readonly uint RcStageMask1 = Convert.ToUInt32(Environment.GetEnvironmentVariable("X86_NVRCSTAGE1") ?? "110F0000", 16);   //  constants 0x8EC/0x8F0 at 0, TFACTOR only in the per-stage ones: the sky drew black without it)
    private static readonly bool Sp0Zero = Environment.GetEnvironmentVariable("X86_NVSP0ZERO") != "0";   // (spare0 alpha starts at 0 for the FP-fed combiners: GT2 lights)
    private static readonly bool FpRcUns = Environment.GetEnvironmentVariable("X86_NVFPRCUNS") == "1";
    private static readonly uint DiagFp = Convert.ToUInt32(Environment.GetEnvironmentVariable("X86_NVDIAGFP") ?? "0", 16);
    private static readonly uint CubeAlign = Convert.ToUInt32(Environment.GetEnvironmentVariable("X86_NVCUBEALIGN") ?? "256");
    private static readonly string? FpRcEnv = Environment.GetEnvironmentVariable("X86_NVFPRC");   // default: every FP feeds the combiners (the NV30 pipe); 0 = FP output only   // experiment, off by default: GT1 gains lighting but GT2's PS 1.x passes go wrong

    // the combiner state of the draw (RC_ENABLE, constants, fog, the 8 stages, the final combiner), taken from the graphics state once and
    // retaken whenever any method has been written since (_gVer) or another object draws: the pixel loop reads fields, not G()
    private uint _rcsInst; private long _rcsVer = -1;
    private uint _rcsEn, _rcsFogc, _rcsF0, _rcsF1; private bool _rcsFog; private Vec4 _rcsC0, _rcsC1;
    private uint[] _rcsInA = new uint[8], _rcsInC = new uint[8], _rcsOutA = new uint[8], _rcsOutC = new uint[8];
    private Vec4[] _rcsK0 = new Vec4[8], _rcsK1 = new Vec4[8];

    private void RcSnap(uint inst)
    {
        _rcsInst = inst; _rcsVer = _gVer;
        _rcsEn = G(inst, 0x8fc);
        _rcsC0 = Vec4.FromArgb(G(inst, 0x8ec)); _rcsC1 = Vec4.FromArgb(G(inst, 0x8f0));
        _rcsFogc = G(inst, 0x370); _rcsFog = G(inst, 0x36c) != 0;
        for (int s = 0; s < 8; s++)
        {
            int o = 0x900 + s * 32;
            _rcsInA[s] = G(inst, o); _rcsInC[s] = G(inst, o + 4); _rcsOutA[s] = G(inst, o + 0x10); _rcsOutC[s] = G(inst, o + 0x14);
            _rcsK0[s] = Vec4.FromArgb(G(inst, o + 8)); _rcsK1[s] = Vec4.FromArgb(G(inst, o + 12));
        }
        _rcsF0 = G(inst, 0x8f4); _rcsF1 = G(inst, 0x8f8);
        RcJitSnap();
    }

    private void RunRc(uint inst, bool fromFp)
    {
        if (inst != _rcsInst || _gVer != _rcsVer) RcSnap(inst);
        if (fromFp && !_fpPacks && RcFpJitFn(_fpHalfOut) is { } ff)
        {   // compiled setup + combiners
            if (ShaderJitDiff) RcFpDiff(ff, inst);
            else ff(_fin, _fr, _fh, _rcsK, _fr);
            _fpHalfOut = false;
            return;
        }
        var reg = _rcRegA; Array.Clear(reg);
        reg[1] = _rcsC0; reg[2] = _rcsC1;
        uint fogc = _rcsFogc;
        float fogf = _rcsFog ? Math.Clamp(_fin[12], 0, 1) : 1;
        reg[3] = new Vec4((fogc & 0xff) / 255f, ((fogc >> 8) & 0xff) / 255f, ((fogc >> 16) & 0xff) / 255f, fogf);   // (FOG_COLOR is R in the low byte)
        reg[4] = new Vec4(Math.Clamp(_fin[4], 0, 1), Math.Clamp(_fin[5], 0, 1), Math.Clamp(_fin[6], 0, 1), Math.Clamp(_fin[7], 0, 1));
        reg[5] = new Vec4(Math.Clamp(_fin[8], 0, 1), Math.Clamp(_fin[9], 0, 1), Math.Clamp(_fin[10], 0, 1), Math.Clamp(_fin[11], 0, 1));
        for (int t = 0; t < 4; t++)
        {
            if (fromFp)
            {
                var h = _fpHalfOut || t > 0 ? _fh : _fr;
                if (t == 0 && !_fpHalfOut) h = _fr;
                static float C1(float v) => float.IsNaN(v) ? 0 : Math.Clamp(v, FpRcUns ? 0 : -1, 1);
                reg[8 + t] = new Vec4(C1(h[t * 4]), C1(h[t * 4 + 1]), C1(h[t * 4 + 2]), C1(h[t * 4 + 3]));
                continue;
            }
            int b = (4 + t) * 4;
            if (_passTc[t] && !NoPassTc)
            {   // the FP copies the texture coordinate itself into H<t> (PS 1.x texcoord / D3D TEXCOORDINDEX pass-through: CPU test 2 light falloff)
                reg[8 + t] = new Vec4(Math.Clamp(_fin[b], 0, 1), Math.Clamp(_fin[b + 1], 0, 1), Math.Clamp(_fin[b + 2], 0, 1), Math.Clamp(_fin[b + 3], 0, 1));
                continue;
            }
            if (!_rtex[t].Ok) { reg[8 + t] = new Vec4(0, 0, 0, 1); continue; }
            float q = _fin[b + 3]; float u = _fin[b], v = _fin[b + 1], r = _fin[b + 2];
            if (q != 0 && q != 1) { u /= q; v /= q; r /= q; }
            if (_rtex[t].Sgn != 0 || _rtex[t].Swz != 0) { RTexF(inst, t, u, v, r, 0, _ftx); reg[8 + t] = new Vec4(_ftx[0], _ftx[1], _ftx[2], _ftx[3]); }
            else reg[8 + t] = Vec4.FromArgb(RTex(inst, t, u, v, r, 0));
        }
        reg[12] = new Vec4(0, 0, 0, reg[8].W);
        if (fromFp && _fpPacks && PkMode2)
        {
            for (int r = 0; r < 16; r++) if ((_pkSet & (1 << r)) != 0) reg[r] = new Vec4(_pkReg[r * 4], _pkReg[r * 4 + 1], _pkReg[r * 4 + 2], _pkReg[r * 4 + 3]);
            if ((_pkSet & (1 << 12)) == 0) reg[12] = new Vec4(0, 0, 0, Sp0Zero ? 0 : reg[8].W);
        }
        else if (fromFp && _fpPacks)
        {
            for (int i = 0; i < 8; i++)
            {
                int m = PkMap[i]; if (m < 0) continue;
                int r = m <= 3 ? 8 + m : m;
                reg[r] = new Vec4(_pk[i * 4], _pk[i * 4 + 1], _pk[i * 4 + 2], _pk[i * 4 + 3]);
            }
            reg[12] = new Vec4(0, 0, 0, Sp0Zero ? 0 : reg[8].W);
        }
        if (RcJitFn(!(fromFp && _fpPacks)) is { } fn)
        {
            if (ShaderJitDiff) RcDiff(fn, reg, _rcsK, r => { RcStagesRef(r); return new Vec4(_fr[0], _fr[1], _fr[2], _fr[3]); }, "rankine");
            else fn(reg, _rcsK, _fr);
            _fpHalfOut = false;
            return;
        }
        RcStagesRef(reg);
    }

    /// <summary>The combiner stages + final combiner on the prepared registers (the interpreter: the reference for the compiled form).</summary>
    private void RcStagesRef(Vec4[] reg)
    {
        var spare = _rcRegB;
        uint en = _rcsEn;
        int n = Math.Clamp((int)(en & 15), 1, 8);
        _rcTrace.Clear();
        for (int s = 0; s < n; s++)
        {
            uint inA = _rcsInA[s], inC = _rcsInC[s], outA = _rcsOutA[s], outC = _rcsOutC[s];
            if ((en & RcStageMask0) != 0) reg[1] = _rcsK0[s];   // per-stage constants (envytools: bits 12-15 / 16-19, "maybe";
            if ((en & RcStageMask1) != 0) reg[2] = _rcsK1[s];   //  the 45.23 driver's PS 1.x passes set bit 28)
            Vec4 A = In(reg, inC >> 24, false), B = In(reg, inC >> 16, false), C = In(reg, inC >> 8, false), D = In(reg, inC, false);
            Vec4 ab = (outC & 0x2000) != 0 ? Dot(A, B) : new Vec4(A.X * B.X, A.Y * B.Y, A.Z * B.Z, 0);
            Vec4 cd = (outC & 0x1000) != 0 ? Dot(C, D) : new Vec4(C.X * D.X, C.Y * D.Y, C.Z * D.Z, 0);
            Vec4 sum = (outC & 0x4000) != 0 ? (reg[12].W >= 0.5f ? cd : ab) : new Vec4(ab.X + cd.X, ab.Y + cd.Y, ab.Z + cd.Z, 0);
            float aA = InA(reg, inA >> 24), aB = InA(reg, inA >> 16), aC = InA(reg, inA >> 8), aD = InA(reg, inA);
            float aab = aA * aB, acd = aC * aD, asum = (outA & 0x4000) != 0 ? (reg[12].W >= 0.5f ? acd : aab) : aab + acd;
            var nr = spare; Array.Copy(reg, nr, 16);   // (stage outputs written to the copy: every input reads the old registers)
            WriteOut(nr, (int)(outC >> 4) & 15, Scale(ab, outC), true); WriteOut(nr, (int)outC & 15, Scale(cd, outC), true); WriteOut(nr, (int)(outC >> 8) & 15, Scale(sum, outC), true);
            WriteOutA(nr, (int)(outA >> 4) & 15, ScaleA(aab, outA)); WriteOutA(nr, (int)outA & 15, ScaleA(acd, outA)); WriteOutA(nr, (int)(outA >> 8) & 15, ScaleA(asum, outA));
            spare = reg; reg = nr;
            if (_pkDiag < 40 && OpLog != null) _rcTrace.Append($" s{s}[t0 {reg[8].X:F2},{reg[8].Y:F2},{reg[8].Z:F2},{reg[8].W:F2} t1 {reg[9].X:F2},{reg[9].W:F2} t3 {reg[11].X:F2} p {reg[4].X:F2} sp0 {reg[12].X:F2},{reg[12].W:F2} c0 {reg[1].Z:F2}]");
        }
        reg[1] = _rcsC0; reg[2] = _rcsC1;
        uint f0 = _rcsF0, f1 = _rcsF1;
        var E = In(reg, f1 >> 24, true); var Fv = In(reg, f1 >> 16, true);
        reg[15] = new Vec4(E.X * Fv.X, E.Y * Fv.Y, E.Z * Fv.Z, 0);
        reg[14] = new Vec4(reg[12].X + reg[5].X, reg[12].Y + reg[5].Y, reg[12].Z + reg[5].Z, 0);
        if ((f1 & 0x80) != 0) reg[14] = new Vec4(Math.Min(reg[14].X, 1), Math.Min(reg[14].Y, 1), Math.Min(reg[14].Z, 1), 0);
        Vec4 fa = In(reg, f0 >> 24, true), fb = In(reg, f0 >> 16, true), fc = In(reg, f0 >> 8, true), fd = In(reg, f0, true);
        _fr[0] = fa.X * fb.X + (1 - fa.X) * fc.X + fd.X; _fr[1] = fa.Y * fb.Y + (1 - fa.Y) * fc.Y + fd.Y;
        _fr[2] = fa.Z * fb.Z + (1 - fa.Z) * fc.Z + fd.Z; _fr[3] = InA(reg, f1 >> 8, true);
        _fpHalfOut = false;
    }

    private static readonly bool NoStencil = Environment.GetEnvironmentVariable("X86_NVNOSTENCIL") == "1";

    private void StencilOp(uint za, uint old, uint op, uint sref, uint wm)
    {
        uint n = op switch
        {
            0 => 0, 0x150a => ~old & 0xff, 0x1e01 => sref, 0x1e02 => Math.Min(old + 1, 255), 0x1e03 => old == 0 ? 0 : old - 1,
            0x8507 => (old + 1) & 0xff, 0x8508 => (old - 1) & 0xff, _ => old,
        };
        _v.Ram[za] = (byte)((old & ~wm) | (n & wm));
    }

    private static bool Cmp(uint func, uint v, uint r) => func switch
    {
        0x200 => false, 0x201 => v < r, 0x202 => v == r, 0x203 => v <= r, 0x204 => v > r, 0x205 => v != r, 0x206 => v >= r, _ => true,
    };

    // s13: a blend mode whose factors read only the channel itself (ZERO, ONE, SRC/DST_COLOR and their inverses for R, G, B; any
    // non-constant factor for A, where SRC/DST_ALPHA are the channel) gives each output byte as a function of the source and
    // destination bytes alone: Blend's own results for all 65536 pairs, once per mode (colour channels at [0, 64K), alpha after).
    private static readonly bool NoBlendTable = Environment.GetEnvironmentVariable("X86_NVNOBLENDTAB") == "1";
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(uint, uint, uint), byte[]> BlendTabs = new();
    private static bool BlendLocal(uint f) { uint c = f & 0xffff, a = f >> 16; return c is not (>= 0x302 and <= 0x305) and not 0x308 and not (>= 0x8001 and <= 0x8004) && a is not (>= 0x8001 and <= 0x8004); }
    private static byte[]? BlendTable(uint fs, uint fd, uint eq)
    {
        if (NoBlendTable || !BlendLocal(fs) || !BlendLocal(fd)) return null;
        return BlendTabs.GetOrAdd((fs, fd, eq), key =>
        {
            var t = new byte[131072];
            for (uint sv = 0; sv < 256; sv++)
                for (uint dv = 0; dv < 256; dv++)
                {
                    t[sv << 8 | dv] = (byte)Blend(sv, dv, key.Item1, key.Item2, key.Item3, 0);
                    t[65536 + (sv << 8 | dv)] = (byte)(Blend(sv << 24, dv << 24, key.Item1, key.Item2, key.Item3, 0) >> 24);
                }
            return t;
        });
    }
    private static uint BlendT(byte[] t, uint s, uint d)
    {
        if (t.Length != 131072) throw new IndexOutOfRangeException();
        ref byte b = ref MemoryMarshal.GetArrayDataReference(t);
        return Unsafe.Add(ref b, (int)((s & 0xff) << 8 | (d & 0xff))) | (uint)Unsafe.Add(ref b, (int)((s & 0xff00) | ((d >> 8) & 0xff))) << 8
             | (uint)Unsafe.Add(ref b, (int)(((s >> 8) & 0xff00) | ((d >> 16) & 0xff))) << 16 | (uint)Unsafe.Add(ref b, 65536 + (int)(((s >> 16) & 0xff00) | (d >> 24))) << 24;
    }
    private static uint Blend(uint s, uint d, uint fs, uint fd, uint eq, uint k)
    {
        uint r = 0;
        for (int sh = 0; sh < 32; sh += 8)
        {
            bool alpha = sh == 24;
            float sc = ((s >> sh) & 0xff) / 255f, dc = ((d >> sh) & 0xff) / 255f;
            float sa = (s >> 24) / 255f, da = (d >> 24) / 255f, kc = ((k >> sh) & 0xff) / 255f, ka = (k >> 24) / 255f;
            float F(uint f) => (alpha ? f >> 16 : f & 0xffff) switch
            {
                0 => 0, 1 => 1, 0x300 => sc, 0x301 => 1 - sc, 0x302 => sa, 0x303 => 1 - sa, 0x304 => da, 0x305 => 1 - da,
                0x306 => dc, 0x307 => 1 - dc, 0x308 => alpha ? 1 : MathF.Min(sa, 1 - da), 0x8001 => kc, 0x8002 => 1 - kc, 0x8003 => ka, 0x8004 => 1 - ka, _ => 1,
            };
            float o = (eq & 0xffff) switch
            {
                0x800a => sc * F(fs) - dc * F(fd), 0x800b => dc * F(fd) - sc * F(fs), 0x8007 => MathF.Min(sc, dc), 0x8008 => MathF.Max(sc, dc),
                _ => sc * F(fs) + dc * F(fd),
            };
            r |= (uint)(Math.Clamp(o, 0, 1) * 255 + 0.5f) << sh;
        }
        return r;
    }
}
