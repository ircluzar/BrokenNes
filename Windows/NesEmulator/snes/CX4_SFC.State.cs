using System.IO;

namespace NesEmulator.Snes;

/// <summary>The Cx4's save state (after bsnes v063 chip/cx4/serialization.cpp): its 3 KB RAM, the register page, the work registers and the wireframe / vector scratch values.</summary>
public sealed partial class CX4_SFC
{
    private const byte StateVersion = 1;

    public void SaveState(BinaryWriter w)
    {
        SnesStateIo.Begin(w, StateVersion);
        SnesStateIo.Put(w, ram); SnesStateIo.Put(w, reg);
        w.Write(r0); w.Write(r1); w.Write(r2); w.Write(r3); w.Write(r4); w.Write(r5);
        w.Write(C4WFXVal); w.Write(C4WFYVal); w.Write(C4WFZVal); w.Write(C4WFX2Val); w.Write(C4WFY2Val); w.Write(C4WFDist); w.Write(C4WFScale);
        w.Write(C41FXVal); w.Write(C41FYVal); w.Write(C41FAngleRes); w.Write(C41FDist); w.Write(C41FDistVal);
        w.Write(Commands);
    }

    public void LoadState(BinaryReader r)
    {
        SnesStateIo.Expect(r, StateVersion, "Cx4");
        SnesStateIo.Get(r, ram); SnesStateIo.Get(r, reg);
        r0 = r.ReadUInt32(); r1 = r.ReadUInt32(); r2 = r.ReadUInt32(); r3 = r.ReadUInt32(); r4 = r.ReadUInt32(); r5 = r.ReadUInt32();
        C4WFXVal = r.ReadInt16(); C4WFYVal = r.ReadInt16(); C4WFZVal = r.ReadInt16(); C4WFX2Val = r.ReadInt16(); C4WFY2Val = r.ReadInt16(); C4WFDist = r.ReadInt16(); C4WFScale = r.ReadInt16();
        C41FXVal = r.ReadInt16(); C41FYVal = r.ReadInt16(); C41FAngleRes = r.ReadInt16(); C41FDist = r.ReadInt16(); C41FDistVal = r.ReadInt16();
        Commands = r.ReadInt64();
    }
}
