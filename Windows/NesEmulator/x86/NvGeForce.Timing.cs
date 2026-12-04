// GeForce FX 5200 / GeForce 256: the GPU timing model (docs/projects/x86-gpu-timing.md, step s11 of x86-3d-speed-plan.md).
//
// Off (the old behaviour, every state saved before 2026-12-03): the pusher runs inside the guest's PUT store and the card finishes every
// command at once. On: a PUT store only queues work. NvGeForce.GpuAdvance runs at every CPU batch boundary (PcMachine.RunBatch) and
// executes push buffer words while the GPU timeline (_gClk, in GPU core clocks) has not passed guest time. Each word costs 1 clock, plus
// bus time when the push buffer is in system memory, plus what its method did: a draw costs C_draw + max(vertex, setup, fragment,
// memory), a clear or a 2D copy its bytes over the memory bandwidth. Completions (GET, notifiers, fences, queries, flips) therefore land
// when the GPU gets there; status registers report busy until then.
//
// Deterministic: integer math only, counts taken on the producer thread before any raster worker sees the triangle (identical for 1..N
// drawing threads); guest time comes from the machine clock at batch boundaries only (never read inside an MMIO access: JIT parity).
// The switch travels in the NV state blob as the append-only "GTIM" tail; off writes no tail, so an off state is byte for byte what it
// was, and a state without the tail loads with timing off.
//
// Cost table v1 (frozen at the first merge; tuning adds a table): FX 5200 128-bit 250 MHz (default), FX 5200 64-bit, GeForce 256 DDR
// 120 MHz. Bus: AGP by default (user decision 2026-11-29 "Add AGP, make it default"): AGP 8x on the FX, AGP 4x on the GeForce 256; PCI
// is a profile option. The board's straps stay PCI (the guest sees no change): the bus only sets the model's system-memory fetch rate.

using System;
using System.IO;
using System.Runtime.InteropServices;

namespace NesEmulator.X86;

/// <summary>One GPU cost profile of a cost table (all fractions 8.8 fixed point, "Q8").</summary>
public readonly record struct GpuCost(string Name, int MHz, int BpcQ8, int ClearBpcQ8, int KzQ8, int KtQ8, int CDraw, int SetupClk, int CullClk, int AgpQ8, int PciQ8, bool Nv10);

public static class GpuCostTable
{
    /// <summary>Table 1 (docs/projects/x86-gpu-timing.md section 2.3; AGP rates: 8x 2.13 GB/s and 4x 1.07 GB/s raw at 75% efficiency).</summary>
    public static readonly GpuCost[] V1 =
    {
        new("fx128", 250, 5504, 6554, 90, 141, 40, 2, 1, 1638, 102, false),   // FX 5200 128-bit 250/400: 21.5 B/clk, clears 25.6; AGP 8x 6.4 B/clk, PCI 0.4
        new("fx64", 250, 2289, 2714, 90, 141, 40, 2, 1, 1638, 102, false),    // FX 5200 64-bit 250/333 (profile)
        new("gf256", 120, 8602, 10240, 256, 256, 40, 8, 2, 1707, 213, true),  // GeForce 256 DDR: 33.6 B/clk, clears 40; AGP 4x 6.67 B/clk, PCI 0.83
    };
    public const int Latest = 1;
    public static GpuCost[] Table(int n) => n switch { 1 => V1, _ => throw new InvalidDataException($"unknown GPU cost table {n}") };
    public static int ProfileId(string s) => s.ToLowerInvariant() switch { "fx128" or "fx" => 0, "fx64" => 1, "gf256" or "geforce" => 2, _ => throw new ArgumentException($"unknown GPU profile {s} (fx128, fx64, gf256)") };
}

public sealed partial class NvGeForce
{
    /// <summary>The GPU timing switch (a machine property, not PcConfig: old states must still load into new machines). Set before power
    /// on; a loaded state overrides it (no GTIM tail = off).</summary>
    public bool GpuTiming;
    public int GpuTable = GpuCostTable.Latest, GpuProfile = -1, GpuScaleQ8 = 256;
    /// <summary>0 = AGP (the default), 1 = PCI.</summary>
    public int GpuBus;
    private GpuCost _gc;

    private long _gClk, _gLastClk, _gLastNs, _gFracQ8, _gTimerLast;
    private long _gCostQ8;        // what the method being executed costs (clocks Q8), charged after the word
    private bool _gPending;       // some channel may have push buffer words left (set by a PUT store, recomputed at each boundary)
    private readonly int[] _chCount = new int[32], _chMethod = new int[32], _chSubc = new int[32];
    private readonly bool[] _chNonInc = new bool[32];
    /// <summary>Diagnostics (not in the state): clocks charged per kind, draws, covered fragments, boundaries that ran work.</summary>
    public long GBusyPush, GBusyDraw, GBusyClear, GBus2D, GDraws, GFrags, GRuns, GSwitches;

    private const int GpuSwitchClk = 50, GpuProgClk = 20, GpuNotifyClk = 8;

    public static int ParseGpuProfile(string s) => GpuCostTable.ProfileId(s);

    /// <summary>The profile that fits the chip when none was chosen (FX 5200 128-bit / GeForce 256 DDR).</summary>
    private void GpuSetup()
    {
        if (GpuProfile < 0) GpuProfile = Nv34 ? 0 : 2;
        var t = GpuCostTable.Table(GpuTable);
        if (GpuProfile >= t.Length) throw new InvalidDataException($"GPU profile {GpuProfile} not in table {GpuTable}");
        _gc = t[GpuProfile];
        if (_gc.Nv10 != !Nv34) throw new InvalidDataException($"GPU profile {_gc.Name} does not fit the {CardName}");
    }

    private void ResetTiming()
    {
        _gClk = _gLastClk = _gLastNs = _gFracQ8 = _gCostQ8 = 0; _gTimerLast = long.MinValue; _gPending = false;
        _vpLenFor = -1;   // (the VP length cache: a reset or a loaded state can hold another program at the same start)
        Array.Clear(_chCount); Array.Clear(_chMethod); Array.Clear(_chSubc); Array.Clear(_chNonInc);
        if (GpuTiming) GpuSetup();
    }

    /// <summary>Turns timing on for a running machine (X86_NVTIMING_FORCE: tests on states saved with it off). PTIMER keeps going from
    /// the value the guest last saw (no jump); queued work starts at the next boundary.</summary>
    public void ForceTimingOn(long nowNs)
    {
        if (GpuTiming) return;
        long before = TimeNs(_timerReads);
        GpuTiming = true; ResetTiming();
        _gLastNs = nowNs; _gLastClk = _gClk = (long)((Int128)nowNs * _gc.MHz / 1000);
        long after = TimeNs(_timerReads), nb = TimeBase + (before - after);
        _reg[0x009404] = (uint)nb; _reg[0x009414] = (uint)((ulong)nb >> 32);
        _gPending = true;
    }

    /// <summary>A PUT store / a register write that can restart the pusher: synchronous when timing is off, queued when on.</summary>
    private void Kick() { if (GpuTiming) _gPending = true; else RunPusher(); }

    /// <summary>The GPU is busy (status registers): work queued and not stalled on the driver, or the last command's cost not yet paid.</summary>
    public bool GpuBusy => _gClk > _gLastClk || (_gPending && !Stalled);
    /// <summary>The guest time (ns) at which the GPU timeline is free again (the HLT sleep cap).</summary>
    public long GpuFreeNs => _gc.MHz == 0 ? 0 : (_gClk * 1000 + _gc.MHz - 1) / _gc.MHz;
    public bool GpuWaiting => GpuTiming && _gPending && !Stalled;

    /// <summary>A batch boundary at guest time <paramref name="nowNs"/>: PTIMER moves, and the queued push buffer words run while the
    /// GPU timeline has not passed now.</summary>
    public void GpuAdvance(long nowNs)
    {
        // PTIMER (H7): the boundary's guest time + 1 ns per read since; ALARM_0 checked at every boundary
        uint lo0 = (uint)TimeNs(0);
        _gLastNs = nowNs; _timerReads = 0;
        uint lo1 = (uint)TimeNs(0), alarm = Reg(0x009420);
        if (lo1 != lo0 && (unchecked(alarm - lo0) < unchecked(lo1 - lo0) || alarm == lo1)) { _reg[0x009100] = Reg(0x009100) | 1; UpdateIrq(); }
        long nowClk = (long)((Int128)nowNs * _gc.MHz / 1000);
        if (_gClk < _gLastClk) _gClk = _gLastClk;   // an idle GPU starts at the previous boundary, never earlier
        if (_gPending && _gClk <= nowClk) GpuRun(nowClk);
        _gLastClk = nowClk;
    }

    /// <summary>Runs queued words while _gClk &lt;= limit (long.MaxValue: everything, the PIO drain).</summary>
    private void GpuRun(long limit)
    {
        GRuns++;
        bool any = false, sys = PushSys();
        while (_gClk <= limit)
        {
            if (PushOne()) { any = true; Charge(256 + (sys ? 4L * 256 * 256 / BusQ8 : 0), ref GBusyPush); continue; }
            if (Stalled || !NextChannel()) break;
            GSwitches++; sys = PushSys();
            Charge(GpuSwitchClk * 256L, ref GBusyPush);
        }
        _gPending = AnyQueued();
        if (any) RasterKick();
    }

    private int BusQ8 => GpuBus == 1 ? _gc.PciQ8 : _gc.AgpQ8;

    private void Charge(long baseQ8, ref long kind)
    {
        long q = baseQ8 + _gCostQ8; _gCostQ8 = 0;
        if (GpuScaleQ8 != 256) q = q * GpuScaleQ8 >> 8;
        kind += baseQ8;   // (the method's own cost is counted by its kind: GBusyDraw / GBusyClear / GBus2D)
        _gFracQ8 += q; _gClk += _gFracQ8 >> 8; _gFracQ8 &= 255;
    }

    // the active channel's push buffer DMA object targets system memory (bus time per word)
    private bool PushSys() { uint inst = (Reg(0x00322c) & 0xffff) << 4; int target = (int)(Ramin32(inst) >> 16) & 3; return !(target == 0 || target == 1); }

    /// <summary>One push buffer word of the active channel (the same decoding as RunPusherBody). False: nothing to run.</summary>
    private bool PushOne()
    {
        if ((Reg(0x003204) & 0x100) == 0 || (Reg(0x003220) & 1) == 0 || (Reg(0x003200) & 1) == 0) return false;
        if (Stalled) return false;
        uint get = Reg(0x003244), put = Reg(0x003240);
        if (get == put) return false;
        uint inst = (Reg(0x00322c) & 0xffff) << 4;
        uint w = DmaRead32(inst, get); get += 4; PushWords++;
        _reg[0x003244] = get;
        if (_dmaCount > 0)
        {
            Method(ActiveChid, _dmaSubc, _dmaMethod, w);
            if (!_dmaNonInc) _dmaMethod += 4;
            _dmaCount--;
            return true;
        }
        if ((w & 0xe0000003) == 0x20000000) { OpLog?.Invoke($"push jump {get - 4:X} -> {w & 0x1ffffffc:X}"); _reg[0x003244] = w & 0x1ffffffc; return true; }   // jump
        if ((w & 0xa0030003) != 0) { _reg[0x003228] = w; OpLog?.Invoke($"push unknown word {w:X8} at {get - 4:X}"); return true; }
        _dmaCount = (int)(w >> 18) & 0x7ff; _dmaSubc = (int)(w >> 13) & 7; _dmaMethod = (int)(w & 0x1ffc); _dmaNonInc = (w & 0x40000000) != 0;
        return true;
    }

    private uint RamfcPut(int ch) => Ramin32(RamfcBase + (uint)ch * RamfcStride);
    private uint RamfcGet(int ch) => Ramin32(RamfcBase + (uint)ch * RamfcStride + 4);

    /// <summary>H9: the active channel is empty (or not pushing): switch to the next DMA channel (round robin) with words queued.</summary>
    private bool NextChannel()
    {
        int act = ActiveChid;
        for (int k = 1; k < 32; k++)
        {
            int ch = (act + k) & 31;
            if (!DmaMode(ch) || RamfcPut(ch) == RamfcGet(ch)) continue;
            SwitchTo(ch);
            return true;
        }
        return false;
    }

    private bool AnyQueued()
    {
        if (DmaMode(ActiveChid) && Reg(0x003244) != Reg(0x003240)) return true;
        int act = ActiveChid;
        for (int ch = 0; ch < 32; ch++) if (ch != act && DmaMode(ch) && RamfcPut(ch) != RamfcGet(ch)) return true;
        return false;
    }

    // per-channel push decoder state across switches (H9; DMA_STATE on the real card)
    private void SaveDecoder(int ch) { _chCount[ch] = _dmaCount; _chMethod[ch] = _dmaMethod; _chSubc[ch] = _dmaSubc; _chNonInc[ch] = _dmaNonInc; }
    private void LoadDecoder(int ch) { _dmaCount = _chCount[ch]; _dmaMethod = _chMethod[ch]; _dmaSubc = _chSubc[ch]; _dmaNonInc = _chNonInc[ch]; }

    // ================= costs (charged by the method that ran) =================

    /// <summary>Per draw: counts of the BEGIN_END being drawn (reset by GDrawBegin, charged by GDrawEnd).</summary>
    private long _dTris, _dCull, _dFragClkQ8, _dBytesQ8, _dVerts; private int _dVtxClk;
    // the per-fragment costs of the current Rankine draw state (taken in RtSnap)
    private int _rFragClkQ8, _rFragBytesQ8;
    private int _vpLenFor = -1; private long _vpLenUploads = -1; private int _vpLen;

    private void GDrawBegin(int verts, int vtxClk) { _dTris = _dCull = _dFragClkQ8 = _dBytesQ8 = 0; _dVerts = verts; _dVtxClk = vtxClk; }

    private void GDrawEnd()
    {
        var c = _gc;
        long v = _dVerts * _dVtxClk * 256, s = (_dTris * c.SetupClk + _dCull * c.CullClk) * 256, f = _dFragClkQ8, m = _dBytesQ8 * 256 / c.BpcQ8;
        long q = c.CDraw * 256L + Math.Max(Math.Max(v, s), Math.Max(f, m));
        _gCostQ8 += q; GBusyDraw += q; GDraws++;
    }

    /// <summary>A triangle that reached setup with <paramref name="covered"/> fragments (before the Z test).</summary>
    private void GTri(long covered, int fragClkQ8, int pipes, int bytesQ8)
    {
        _dTris++; GFrags += covered;
        _dFragClkQ8 += covered * fragClkQ8 / pipes;
        _dBytesQ8 += covered * bytesQ8;
    }

    /// <summary>Covered fragments of a triangle: its area, at most its clipped bounding box (integer, from the snapped setup values).</summary>
    private static long Covered(float area, int x0, int x1, int y0, int y1)
    {
        long box = x1 < x0 || y1 < y0 ? 0 : (long)(x1 - x0 + 1) * (y1 - y0 + 1);
        float half = MathF.Abs(area) * 0.5f;
        long a = half >= box ? box : (long)half;
        return a;
    }

    /// <summary>Clear / 2D: <paramref name="px"/> pixels written (the fill rate floor: 8 per clock on the FX, 4 on the GF256) and
    /// <paramref name="vramBytes"/> / <paramref name="sysBytes"/> moved.</summary>
    private void GFill(long px, long vramBytes, long sysBytes, bool clear)
    {
        var c = _gc;
        long fill = px * 256 / (c.Nv10 ? 4 : 8), mem = vramBytes * 256 * 256 / c.ClearBpcQ8, bus = sysBytes * 256 * 256 / BusQ8;
        long q = c.CDraw * 256L + Math.Max(fill, Math.Max(mem, bus));
        _gCostQ8 += q;
        if (clear) GBusyClear += q; else GBus2D += q;
    }

    private void GMisc(int clk) => _gCostQ8 += clk * 256L;

    /// <summary>NV34 vertex clocks: max(2, ceil(VP length / 2)); the fixed-function path counts as an 18-instruction program.</summary>
    private int RVtxClk(uint inst)
    {
        if ((G(inst, 0x1e94) & 2) == 0) return 9;
        int vps = (int)G(inst, 0x1ea0);
        if (vps != _vpLenFor || VpInstUploads != _vpLenUploads)
        {
            int n = 0;
            for (int pc = Math.Clamp(vps, 0, 543); pc < 544; pc++) { n++; if ((_vpInst[pc * 4 + 3] & 1) != 0) break; }
            _vpLen = n; _vpLenFor = vps; _vpLenUploads = VpInstUploads;
        }
        return Math.Max(2, (_vpLen + 1) / 2);
    }

    /// <summary>The Rankine draw state's per-fragment cost (RtSnap): core clocks Q8 and memory bytes Q8.</summary>
    private void RFragCost(in RtState s)
    {
        int t = 0;
        for (int u = 0; u < 16; u++) if (_rtex[u].Ok) t++;
        var c = _gc;
        int clk = s.UseRc ? Math.Max(Math.Max(t, 1), 1) : Math.Max(t, Math.Max(1, _fp.Length));
        _rFragClkQ8 = clk * 256 * (s.UseRc ? 1 : 2);   // (the FP path runs as 2 pipes: x2 here, / 4 pipes in GTri)
        int cb = s.Cbpp, zb = s.Z16 ? 2 : 4;
        _rFragBytesQ8 = cb * 256 + (s.Blend ? cb * 256 : 0) + zb * c.KzQ8 * ((s.Zt ? 1 : 0) + (s.Zw ? 1 : 0)) + t * 4 * c.KtQ8;
    }

    // ================= the GTIM tail of the NV state blob =================

    private void SaveTiming(BinaryWriter w)
    {
        w.Write(0x4d495447);   // "GTIM"
        w.Write(1);            // version
        var ms = new MemoryStream();
        using (var b = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            b.Write(GpuTable); b.Write(GpuProfile); b.Write(GpuBus); b.Write(GpuScaleQ8);
            b.Write(_gClk); b.Write(_gLastClk); b.Write(_gLastNs); b.Write(_gFracQ8); b.Write(_gTimerLast); b.Write(_gPending);
            for (int i = 0; i < 32; i++) { b.Write(_chCount[i]); b.Write(_chMethod[i]); b.Write(_chSubc[i]); b.Write(_chNonInc[i]); }
            b.Write(_notifyPend); b.Write(_queryBase);
            // the open BEGIN_END (Rankine) and immediate vertices (Celsius): a deferred pusher can stop between any two words
            b.Write(_rPrim);
            b.Write(_inline.Count); foreach (var x in _inline) b.Write(x);
            b.Write(_elems.Count); foreach (var x in _elems) b.Write(x);
            b.Write(_immN); for (int i = 0; i < _immN; i++) foreach (var f in _imm[i]) b.Write(f);
            b.Write(_cVerts.Count); foreach (var v in _cVerts) { var cv = v; b.Write(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref cv, 1))); }
            { var cc = _cCur; b.Write(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref cc, 1))); }
        }
        w.Write((int)ms.Length); w.Write(ms.GetBuffer(), 0, (int)ms.Length);
    }

    /// <summary>After everything an older state can hold: the GTIM tail (timing on), or nothing (off).</summary>
    private void LoadTiming(BinaryReader r)
    {
        GpuTiming = false;
        _vpLenFor = -1;   // (the VP length cache is keyed by VpInstUploads, which a load does not move: an in-process load could reuse a stale length)
        if (r.BaseStream.Position + 4 > r.BaseStream.Length || r.ReadInt32() != 0x4d495447) { ResetTiming(); return; }
        int ver = r.ReadInt32(); int len = r.ReadInt32();
        byte[] body = r.ReadBytes(len);
        if (ver != 1) throw new InvalidDataException($"GPU timing state version {ver} is not known");
        using var b = new BinaryReader(new MemoryStream(body));
        GpuTable = b.ReadInt32(); GpuProfile = b.ReadInt32(); GpuBus = b.ReadInt32(); GpuScaleQ8 = b.ReadInt32();
        GpuTiming = true; GpuSetup();
        _gClk = b.ReadInt64(); _gLastClk = b.ReadInt64(); _gLastNs = b.ReadInt64(); _gFracQ8 = b.ReadInt64(); _gTimerLast = b.ReadInt64(); _gPending = b.ReadBoolean();
        _gCostQ8 = 0;
        for (int i = 0; i < 32; i++) { _chCount[i] = b.ReadInt32(); _chMethod[i] = b.ReadInt32(); _chSubc[i] = b.ReadInt32(); _chNonInc[i] = b.ReadBoolean(); }
        _notifyPend = b.ReadBoolean(); _queryBase = b.ReadInt64();
        _rPrim = b.ReadInt32();
        _inline.Clear(); int n = b.ReadInt32(); for (int i = 0; i < n; i++) _inline.Add(b.ReadUInt32());
        _elems.Clear(); n = b.ReadInt32(); for (int i = 0; i < n; i++) _elems.Add(b.ReadInt32());
        _immN = b.ReadInt32();
        for (int i = 0; i < _immN; i++) { if (i == _imm.Count) _imm.Add(new float[64]); var a = _imm[i]; for (int k = 0; k < 64; k++) a[k] = b.ReadSingle(); }
        _cVerts.Clear(); n = b.ReadInt32();
        int sz = System.Runtime.CompilerServices.Unsafe.SizeOf<CVert>();
        for (int i = 0; i < n; i++) _cVerts.Add(MemoryMarshal.Read<CVert>(b.ReadBytes(sz)));
        _cCur = MemoryMarshal.Read<CVert>(b.ReadBytes(sz));
    }

    /// <summary>One line for logs and result records (R13): the switch and its parameters.</summary>
    public string GpuTimingInfo => GpuTiming ? $"on (table {GpuTable}, profile {_gc.Name}, bus {(GpuBus == 1 ? "pci" : "agp")}, scale {GpuScaleQ8 * 100 / 256}%)" : "off";

    public string GpuTimingStats() => $"gpu: {GpuTimingInfo}; busy push {GBusyPush >> 8} draw {GBusyDraw >> 8} clear {GBusyClear >> 8} 2d {GBus2D >> 8} clk; draws {GDraws}, frags {GFrags}, runs {GRuns}, switches {GSwitches}, gpu clk {_gClk}, guest clk {_gLastClk}";
}
