// GeForce 256: PFIFO (the command path). Channels submit through USER (BAR0 800000 + chid * 64 KB): PIO method writes, or in DMA mode
// the PUT pointer (+40h) of a push buffer described by a DMA object in PRAMIN. The pusher runs synchronously at the PUT write (the
// FIFO never fills, GET == PUT when the write returns: deterministic, the Voodoo/ViRGE rule). Methods go to PGRAPH through the object
// bound to each subchannel (method 0: a handle looked up in RAMHT). Layouts from envytools rnndb + the driver's own register log.
//
// Push buffer words (NV04-NV10): 001ccccc ... jump (bits 28:2 = new GET) when bits 31:29 = 001; otherwise a method header:
// count bits 28:18, subchannel bits 15:13, method bits 12:2, bit 30 = non-increasing method.

using System;
using System.Collections.Generic;
using System.IO;

namespace NesEmulator.X86;

public sealed partial class NvGeForce
{
    /// <summary>System memory (physical) for push buffers / DMA objects that target PCI memory.</summary>
    public Func<uint, uint>? SysRead32;
    public Action<uint, uint>? SysWrite32;

    // the push buffer decoder (the active channel's, as CACHE1 holds it)
    private int _dmaCount, _dmaMethod, _dmaSubc;
    private bool _dmaNonInc;
    private readonly uint[] _subcObj = new uint[256];   // PRAMIN instance (bytes) of the object bound to each channel's subchannels (chid * 8 + subc): part of the channel context
    private readonly int[] _subcEng = new int[256];      // its engine (RAMHT context bits 17:16): 0 = software (the driver's ISR runs it), 1 = PGRAPH
    public long Methods, PushWords;                   // diagnostics
    public uint TracePut = 0xffffffff; public bool PutHit;   // diagnostics: x86boot --nvtrace
    /// <summary>Diagnostics: every method executed (chid, subc, class, method, data).</summary>
    public Action<int, int, int, int, uint>? MethodLog;

    private void ResetFifo() { ResetDecode(); Array.Clear(_subcObj); Array.Clear(_subcEng); }
    private void ResetDecode() { _dmaCount = _dmaMethod = _dmaSubc = 0; _dmaNonInc = false; }
    private int Sc(int subc) => ActiveChid * 8 + subc;

    /// <summary>CACHE1 holds a method the driver must run (a software object's): the pusher waits until its ISR took it (GET == PUT).</summary>
    // software methods queued in CACHE1 and not yet read by the driver's ISR (its DATA register read = taken); kept in the register store (3FF0h) so it is in the state
    private uint SwPending { get => Reg(0x003ff0); set => _reg[0x003ff0] = value; }
    /// <summary>Diagnostics: the PFIFO state in one line (active channel, push enables, GET/PUT of every channel that has a RAMFC entry, stall reasons).</summary>
    public string FifoDump()
    {
        var sb = new System.Text.StringBuilder($"active ch{ActiveChid} push0 {Reg(0x003200):X} push1 {Reg(0x003204):X} dmapush {Reg(0x003220):X} pfifo-intr {Reg(0x002100):X}/{Reg(0x002140):X} sw {SwPending} pgraph-intr {Reg(0x400100):X}/{Reg(0x400140):X} dmastate {Reg(0x003228):X}");
        for (int ch = 0; ch < 32; ch++)
        {
            uint put = UserRead((uint)ch << 16 | 0x40), get = UserRead((uint)ch << 16 | 0x44);
            if (put != 0 || get != 0) sb.Append($" | ch{ch} put {put:X} get {get:X}");
        }
        return sb.ToString();
    }

    private bool Stalled => (Reg(0x002100) & 1) != 0 || SwPending != 0;   // (CACHE1 GET/PUT are the driver's to move while it holds the channel)

    // a 32-bit word: the 4 bytes stay in order (only the word index is reversed)
    public uint Ramin32(uint off) { int a = RaminVram(off & ~3u); if (_mt is { RaminHot: true } p) p.Sync(a, a + 4, false, "ramin-r"); return BitConverter.ToUInt32(_v.Ram, a); }
    public void RaminW32(uint off, uint v) { int a = RaminVram(off & ~3u); VSync(a, a + 4, true, "ramin"); BitConverter.TryWriteBytes(_v.Ram.AsSpan(a), v); }
    private uint Vram32(uint a) { a &= VramMask; VSync(a, a + 4, false, "vram32"); return a <= VramBytes - 4 ? BitConverter.ToUInt32(_v.Ram, (int)a) : 0; }
    private void VramW32(uint a, uint v) { a &= VramMask; VSync(a, a + 4, true, "vramw32"); if (a <= VramBytes - 4) BitConverter.TryWriteBytes(_v.Ram.AsSpan((int)a), v); }

    // ================= DMA objects =================

    /// <summary>The address an offset into a DMA object resolves to: (target VRAM?, address).</summary>
    public (bool vram, uint addr) DmaAddr(uint inst, uint off)
    {
        uint w0 = Ramin32(inst);
        off += w0 >> 20;                                   // adjust: the low 12 bits of the start
        bool linear = (w0 & 0x2000) != 0;
        uint page = linear ? Ramin32(inst + 8) & ~0xfffu : Ramin32(inst + 8 + (off >> 12) * 4) & ~0xfffu;
        uint a = linear ? page + off : page + (off & 0xfff);
        int target = (int)(w0 >> 16) & 3;
        return (target == 0 || target == 1, a);
    }

    /// <summary>A linear DMA object: DmaAddr(inst, off) == (vram, adj + off) for every offset (the rasterizers' texture fast path).</summary>
    private bool DmaLinear(uint inst, out bool vram, out uint adj)
    {
        uint w0 = Ramin32(inst);
        int target = (int)(w0 >> 16) & 3;
        vram = target == 0 || target == 1;
        if ((w0 & 0x2000) == 0) { adj = 0; return false; }
        adj = (Ramin32(inst + 8) & ~0xfffu) + (w0 >> 20);
        return true;
    }

    public uint DmaRead32(uint inst, uint off) { var (vr, a) = DmaAddr(inst, off); return vr ? Vram32(a) : SysRead32?.Invoke(a) ?? 0; }
    public void DmaWrite32(uint inst, uint off, uint v) { var (vr, a) = DmaAddr(inst, off); if (vr) VramW32(a, v); else SysWrite32?.Invoke(a, v); }

    // ================= USER =================

    private int ActiveChid => (int)(Reg(0x003204) & 0x1f);
    private bool DmaMode(int chid) => (Reg(0x002504) & (1u << chid)) != 0;
    private uint RamfcBase => (Reg(0x002214) & 0x1fe) << 8;   // RAMFC (one context per channel)
    /// <summary>RAMFC entry size: 32 bytes on the NV10, 64 on the NV34 (the driver sets bit 16 of 0x2214 then: semaphore + subroutine state).</summary>
    private uint RamfcStride => TwoHeads && (Reg(0x002214) & 0x10000) != 0 ? 64u : 32u;

    private uint UserRead(uint a)
    {
        int chid = (int)(a >> 16) & 0x1f; uint o = a & 0x1fff;
        bool act = chid == ActiveChid;
        return o switch
        {
            0x10 => 0x7c,                                                       // PIO: free bytes
            0x40 => act ? Reg(0x003240) : Ramin32(RamfcBase + (uint)chid * RamfcStride),   // DMA PUT
            0x44 => act ? Reg(0x003244) : Ramin32(RamfcBase + (uint)chid * RamfcStride + 4), // DMA GET
            0x48 => act ? Reg(0x003248) : Ramin32(RamfcBase + (uint)chid * RamfcStride + 8), // REF
            _ => 0,
        };
    }

    private void UserWrite(uint a, uint v)
    {
        int chid = (int)(a >> 16) & 0x1f; uint o = a & 0x1fff; int subc = (int)(a >> 13) & 7;
        if (DmaMode(chid))
        {
            if (o != 0x40) return;
            if (v == TracePut) PutHit = true;
            if (GpuTiming)
            {   // timing on: the PUT store only queues; GpuAdvance runs the words at the batch boundaries (H1, H9: no switch here)
                if (chid == ActiveChid) _reg[0x003240] = v & 0x1ffffffc; else RaminW32(RamfcBase + (uint)chid * RamfcStride, v & 0x1ffffffc);
                _gPending = true;
                return;
            }
            if (chid != ActiveChid) SwitchTo(chid);
            _reg[0x003240] = v & 0x1ffffffc;
            RunPusher();
            return;
        }
        if (GpuTiming)
        {   // PIO with timing on: the queued DMA work runs first (CACHE1 order), then the method, both charged
            if (_gPending) GpuRun(long.MaxValue);
            if (_gClk < _gLastClk) _gClk = _gLastClk;
            if (chid != ActiveChid) SwitchTo(chid);
            Method(chid, subc, (int)o, v);
            Charge(256, ref GBusyPush);
            return;
        }
        if (chid != ActiveChid) SwitchTo(chid);
        Method(chid, subc, (int)o, v);                                          // PIO
    }

    /// <summary>A channel switch: CACHE1's DMA state goes back to the old channel's RAMFC, the new one's comes in.</summary>
    private void SwitchTo(int chid)
    {
        int old = ActiveChid; uint ob = RamfcBase + (uint)old * RamfcStride, nb = RamfcBase + (uint)chid * RamfcStride;
        RaminW32(ob, Reg(0x003240)); RaminW32(ob + 4, Reg(0x003244)); RaminW32(ob + 8, Reg(0x003248)); RaminW32(ob + 12, Reg(0x00322c));
        _reg[0x003240] = Ramin32(nb); _reg[0x003244] = Ramin32(nb + 4); _reg[0x003248] = Ramin32(nb + 8); _reg[0x00322c] = Ramin32(nb + 12);
        _reg[0x003204] = (Reg(0x003204) & ~0x1fu) | (uint)chid | (DmaMode(chid) ? 0x100u : 0);
        if (DmaMode(chid)) _reg[0x003220] = Reg(0x003220) | 1;   // a DMA channel switched in pushes (hardware restores DMA_PUSH with the context)
        if (GpuTiming) { SaveDecoder(old); LoadDecoder(chid); }   // (timing on: a switch can come between a header and its data)
        else ResetDecode();
    }

    // ================= the DMA pusher =================

    private bool _inPusher;
    private int _pushDiag, _hdrDiag;   // diagnostics: push reads that land in low system memory (logged, first 20)

    private void RunPusher()
    {
        if (_inPusher) return;
        if ((Reg(0x003204) & 0x100) == 0 || (Reg(0x003220) & 1) == 0 || (Reg(0x003200) & 1) == 0) return;   // not DMA mode / pusher off / push access off
        if (PcMachine.TimeProbe) { long t0 = System.Diagnostics.Stopwatch.GetTimestamp(), a0 = GC.GetAllocatedBytesForCurrentThread(); _inPusher = true; try { RunPusherBody(); } finally { _inPusher = false; } PusherTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0; PusherAlloc += GC.GetAllocatedBytesForCurrentThread() - a0; PusherRuns++; return; }
        if (PcProbe.On || PcProbe.Planted) { RunPusherProbed(); return; }
        _inPusher = true;
        try { RunPusherBody(); }
        finally { _inPusher = false; }
        RasterKick();
    }
    /// <summary>X86_PRODPROBE / X86_PROBEPLANT (PcProbe.cs): one pusher run, timed as a whole (two timestamps per PUT store).</summary>
    private void RunPusherProbed()
    {
        long t0 = PcProbe.On ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        _inPusher = true; PcProbe.Depth = 1;
        try { if (PcProbe.PlantPusher != 0) PcProbe.Burn(PcProbe.PlantPusher); RunPusherBody(); }
        finally { _inPusher = false; PcProbe.Depth = 0; }
        if (PcProbe.On) { PcProbe.PusherTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0; PcProbe.PusherRuns++; }
        RasterKick();
    }
    /// <summary>X86_TIMEPROBE: wall ticks inside the pusher and its runs.</summary>
    public long PusherTicks, PusherRuns, PusherAlloc;

    private void RunPusherBody()
    {
        {
            uint inst = (Reg(0x00322c) & 0xffff) << 4;
            uint get = Reg(0x003244), put = Reg(0x003240);
            int guard = 0;
            while (get != put && guard++ < 4_000_000)
            {
                if (Stalled) break;
                if (OpLog != null && _pushDiag < 20) { var (dv, da) = DmaAddr(inst, get); if (!dv && da < 0x100000) { _pushDiag++; OpLog($"pushdiag ch{ActiveChid} inst {inst:X} get {get:X} put {put:X} -> sys {da:X} w0 {Ramin32(inst):X8} lim {Ramin32(inst + 4):X8} pte0 {Ramin32(inst + 8):X8} pteN {Ramin32(inst + 8 + ((get + (Ramin32(inst) >> 20)) >> 12) * 4):X8}"); } }
                uint w = DmaRead32(inst, get); get += 4; PushWords++;
                if (_dmaCount > 0)
                {
                    _reg[0x003244] = get;
                    Method(ActiveChid, _dmaSubc, _dmaMethod, w);
                    if (!_dmaNonInc) _dmaMethod += 4;
                    _dmaCount--;
                    continue;
                }
                if ((w & 0xe0000003) == 0x20000000) { OpLog?.Invoke($"push jump {get - 4:X} -> {w & 0x1ffffffc:X} (put {put:X}, inst {inst:X}, limit {Ramin32(inst + 4):X})"); get = w & 0x1ffffffc; continue; }   // jump
                if ((w & 0xa0030003) != 0) { _reg[0x003228] = w; OpLog?.Invoke($"push unknown word {w:X8} at {get - 4:X}"); continue; }              // not a header we know: skip it (logged in DMA_STATE)
                _dmaCount = (int)(w >> 18) & 0x7ff; _dmaSubc = (int)(w >> 13) & 7; _dmaMethod = (int)(w & 0x1ffc); _dmaNonInc = (w & 0x40000000) != 0;
                if (_dmaMethod == 0x39c && OpLog != null && _hdrDiag++ < 8) OpLog($"push header {w:X8} at {get - 4:X} prev {DmaRead32(inst, get - 8):X8} next {DmaRead32(inst, get):X8} {DmaRead32(inst, get + 4):X8}");
            }
            _reg[0x003244] = get;
        }
    }

    // ================= method dispatch =================

    /// <summary>The PRAMIN instance of the object with this handle (RAMHT, searched whole: the hash only speeds a lookup up).</summary>
    private uint RamhtLookup(uint handle, int chid)
    {
        uint ctx = RamhtContext(handle, chid);
        return ctx == 0 ? 0 : (ctx & 0xffff) << 4;
    }

    private uint RamhtContext(uint handle, int chid)
    {
        uint cfg = Reg(0x002210), b = (cfg & 0x1f0) << 8, size = 0x1000u << (int)((cfg >> 16) & 3);
        for (uint o = 0; o < size; o += 8)
        {
            if (Ramin32(b + o) != handle) continue;
            uint ctx = Ramin32(b + o + 4);
            if ((ctx & 0x80000000) == 0 && ctx == 0) continue;
            if (((ctx >> 24) & 0x1f) != chid) continue;
            return ctx | 0x80000000;
        }
        return 0;
    }

    public int ClassOf(int subc) => (int)(Ramin32(_subcObj[Sc(subc)]) & 0xfff);

    private void Method(int chid, int subc, int mthd, uint data)
    {
        Methods++;
        if (mthd == 0)
        {
            uint ctx = RamhtContext(data, chid);
            _subcObj[Sc(subc)] = (ctx & 0xffff) << 4; _subcEng[Sc(subc)] = (int)(ctx >> 16) & 3;
            MethodLog?.Invoke(chid, subc, ClassOf(subc), 0, data);
            if (_subcEng[Sc(subc)] == 0) SoftwareMethod(subc, 0, data);   // the driver tracks its own objects' binds too
            return;
        }
        if (mthd == 0x50) { _reg[0x003248] = data; return; }                    // REF_CNT
        if (mthd < 0x100) { MethodLog?.Invoke(chid, subc, -1, mthd, data); return; }
        int sc = Sc(subc);
        if (_subcEng[sc] == 0) { MethodLog?.Invoke(chid, subc, -2, mthd, data); SoftwareMethod(subc, mthd, data); return; }
        uint obj = _subcObj[sc];
        int cls = (int)(Ramin32(obj) & 0xfff);   // ClassOf(subc)
        MethodLog?.Invoke(chid, subc, cls, mthd, data);
        Graph(subc, obj, Alias(cls), mthd, data);
    }

    /// <summary>A method for a software object: into CACHE1 (METHOD/DATA at 3800h + 8 x entry), PFIFO CACHE_ERROR raised; the pusher
    /// stops until the driver's ISR has taken it (it advances CACHE1 GET, clears the interrupt and turns pulling back on).</summary>
    private void SoftwareMethod(int subc, int mthd, uint data)
    {
        uint put = Reg(0x003210) & 0x7c;   // (CACHE1 has 32 entries: the ISR wraps GET at 0x80)
        _reg[0x003800 + put * 2] = (uint)(subc << 13) | (uint)mthd;
        _reg[0x003804 + put * 2] = data;
        _reg[0x003210] = (put + 4) & 0x7c;
        SwPending++;
        _reg[0x002100] = Reg(0x002100) | 1;      // CACHE_ERROR
        _reg[0x003250] = Reg(0x003250) | 0x100;  // PULL0: hash failed (no engine took it)
        UpdateIrq();
    }

    /// <summary>Diagnostics: the DMA objects in PRAMIN whose window holds this address, and the handles that name them.</summary>
    public IEnumerable<string> FindDma(uint phys)
    {
        uint cfg = Reg(0x002210), hb = (cfg & 0x1f0) << 8, hs = 0x1000u << (int)((cfg >> 16) & 3);
        for (uint i = 0; i < 0x100000; i += 16)
        {
            uint w0 = Ramin32(i); int cls = (int)(w0 & 0xfff);
            if (cls is not (2 or 3 or 0x3d)) continue;
            uint lim = Ramin32(i + 4); var (vr, a) = DmaAddr(i, 0);
            if (phys < a || phys > a + lim) continue;
            var names = new List<string>();
            for (uint o = 0; o < hs; o += 8) { uint c = Ramin32(hb + o + 4); if ((c & 0xffff) << 4 == i && (c & 0x80000000) != 0) names.Add($"{Ramin32(hb + o):X8}/ch{(c >> 24) & 0x1f}"); }
            yield return $"dma inst {i:X5} class {cls:X2} {(vr ? "vram" : "sys")} base {a:X8} limit {lim:X} offset {phys - a:X} handles {string.Join(",", names)}";
        }
    }

    private void SaveFifo(BinaryWriter w)
    {
        w.Write(_dmaCount); w.Write(_dmaMethod); w.Write(_dmaSubc); w.Write(_dmaNonInc);
        foreach (var o in _subcObj) w.Write(o);
        foreach (var e in _subcEng) w.Write(e);
        SaveGraph(w);
    }

    private void LoadFifo(BinaryReader r, int ver)
    {
        _dmaCount = r.ReadInt32(); _dmaMethod = r.ReadInt32(); _dmaSubc = r.ReadInt32(); _dmaNonInc = r.ReadBoolean();
        Array.Clear(_subcObj); Array.Clear(_subcEng);
        int n = ver >= 5 ? 256 : 8, o = ver >= 5 ? 0 : ActiveChid * 8;   // (a version 4 state kept one channel's: the active one)
        for (int i = 0; i < n; i++) _subcObj[o + i] = r.ReadUInt32();
        for (int i = 0; i < n; i++) _subcEng[o + i] = r.ReadInt32();
        LoadGraph(r, ver);
    }
}
