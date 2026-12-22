// Intel 80386 / 80486 core: save states and the board hooks. Written for BrokenNes (not part of the tiny386 port).

using System;
using System.Runtime.CompilerServices;
using System.IO;

namespace NesEmulator.X86;

public sealed partial class I386
{
    /// <summary>Ends the current <see cref="Step"/> batch after the instruction now running (the BIOS uses it to wait for a key).</summary>
    public void EndBatch() => _steps = 1;

    /// <summary>The architectural state, the lazy flags and memory. The TLB and the fetch cache are rebuilt, not saved.</summary>
    public void SaveState(BinaryWriter w)
    {
        foreach (var r in R) w.Write(r);
        w.Write(Ip); w.Write(NextIp); w.Write(_h.Flags); w.Write(Cpl); w.Write(Code16); w.Write(SpMask); w.Write(Halt);
        for (int i = 0; i < 8; i++) { w.Write(SegSel[i]); w.Write(SegBase[i]); w.Write(SegLimit[i]); w.Write(SegFlags[i]); }
        w.Write(IdtBase); w.Write(IdtLimit); w.Write(GdtBase); w.Write(GdtLimit);
        w.Write(Cr0); w.Write(Cr2); w.Write(Cr3);
        foreach (var d in Dr) w.Write(d);
        w.Write(Cycle); w.Write(Excno); w.Write(Excerr); w.Write(Intr);
        w.Write(_h.CcOp); w.Write(_h.CcDst); w.Write(_h.CcDst2); w.Write(_h.CcSrc1); w.Write(_h.CcSrc2); w.Write(_h.CcMask);
        w.Write(MemSize);
        w.Write(Mem, 0, (int)MemSize);
        if (!_legacy) SaveModelState(w);
    }

    public void LoadState(BinaryReader r)
    {
        for (int i = 0; i < 8; i++) Unsafe.Add(ref _h.R0, i) = r.ReadUInt32();
        Ip = r.ReadUInt32(); NextIp = r.ReadUInt32(); _h.Flags = r.ReadUInt32(); Cpl = r.ReadInt32(); Code16 = r.ReadBoolean(); SpMask = r.ReadUInt32(); Halt = r.ReadBoolean();
        SegGen++;
        for (int i = 0; i < 8; i++) { SegSel[i] = r.ReadUInt32(); SegBase[i] = r.ReadUInt32(); SegLimit[i] = r.ReadUInt32(); SegFlags[i] = r.ReadUInt32(); }
        IdtBase = r.ReadUInt32(); IdtLimit = r.ReadUInt32(); GdtBase = r.ReadUInt32(); GdtLimit = r.ReadUInt32();
        Cr0 = r.ReadUInt32(); Cr2 = r.ReadUInt32(); Cr3 = r.ReadUInt32();
        for (int i = 0; i < 8; i++) Dr[i] = r.ReadUInt32();
        Cycle = r.ReadInt64(); Excno = r.ReadInt32(); Excerr = r.ReadUInt32(); Intr = r.ReadBoolean();
        _h.CcOp = r.ReadInt32(); _h.CcDst = r.ReadUInt32(); _h.CcDst2 = r.ReadUInt32(); _h.CcSrc1 = r.ReadUInt32(); _h.CcSrc2 = r.ReadUInt32(); _h.CcMask = r.ReadUInt32();
        uint size = r.ReadUInt32();
        // a state from a smaller machine loads into more memory (the rest zeroed; the guest sees it after its next reboot)
        if (size > MemSize) throw new InvalidDataException($"state has {size} bytes of memory, this machine {MemSize}");
        if (r.Read(Mem, 0, (int)size) != size) throw new EndOfStreamException();
        if (size < MemSize) Array.Clear(Mem, (int)size, (int)(MemSize - size));
        if (!_legacy) LoadModelState(r);
        _h.MemEpoch++; _gwGen++;
        TlbClear();
        if (JitAdapt) JaStateLoaded();   // COV-L11 hook (I386.JitAdapt.cs)
        _ifLaddr = ulong.MaxValue; _ifPaddr = 0; _ifLim = true;
    }
}
