// The compiled code's fast x87 path (x86 3D speed plan s10). A common ESC instruction in a compiled block calls one of these instead of
// JPrep + JFpu: no decode state is stored, and a memory operand is read / written straight in RAM. Each one first checks, without any
// side effect, that the instruction cannot fault (no CR0.EM / TS, no pending x87 exception, the operand inside its segment, on one page that
// the TLB already allows at this CPL, plain RAM). If anything is unusual it returns false having changed nothing, and the compiled code
// runs the ordinary helper. Past those checks it does what FpuBody / FpuMem / FpuReg do, with the same FPU model code, so the guest sees
// exactly what the interpreter does. X86_NOFPUFAST turns it off (A/B).

using System;
using System.Runtime.CompilerServices;

namespace NesEmulator.X86;

public sealed partial class I386
{
    private static readonly bool NoFpuFast = Environment.GetEnvironmentVariable("X86_NOFPUFAST") != null;
    /// <summary>JITSTAT: x87 instructions the fast path ran / handed back to the ordinary helper.</summary>
    public long FpuFastRan, FpuFastBack;

    /// <summary>Does the fast path take this memory form (ESC <paramref name="esc"/>, ModR/M reg <paramref name="reg"/>)? (compile time)</summary>
    private static bool FxMemForm(int esc, int reg) => esc switch
    {
        0 or 2 or 4 or 6 => true,                        // arithmetic / compare with m32real, m32int, m64real, m16int
        1 => reg is 0 or 2 or 3 or 5 or 7,               // FLD / FST / FSTP m32, FLDCW, FNSTCW
        3 => reg is 0 or 2 or 3,                         // FILD / FIST / FISTP m32
        5 => reg is 0 or 2 or 3 or 7,                    // FLD / FST / FSTP m64, FNSTSW m16
        7 => reg is 0 or 2 or 3 or 5 or 7,               // FILD / FIST / FISTP m16, FILD / FISTP m64
        _ => false,
    };
    private static int FxMemSize(int esc, int reg) => esc switch
    {
        0 or 2 => 4, 4 => 8, 6 => 2,
        1 => reg is 5 or 7 ? 2 : 4,
        3 => 4,
        5 => reg == 7 ? 2 : 8,
        _ => reg is 5 or 7 ? 8 : 2,
    };
    private static bool FxMemStore(int esc, int reg) => esc switch
    {
        1 => reg is 2 or 3 or 7, 3 => reg is 2 or 3, 5 => reg is 2 or 3 or 7, 7 => reg is 2 or 3 or 7, _ => false,
    };

    /// <summary>Does the fast path take this register form? Only the forms FpuReg runs without #UD whatever the stack holds. (compile time)</summary>
    private bool FxRegForm(int esc, int reg, int i) => esc switch
    {
        0 or 4 => true,
        6 => reg != 3 || i == 1,
        1 => reg switch { 0 or 1 or 3 or 6 or 7 => true, 2 => i == 0, 4 => i is 0 or 1 or 4 or 5, 5 => i != 7, _ => false },
        2 => (_has686 && reg < 4) || (reg == 5 && i == 1),
        3 => (_has686 && reg is < 4 or 5 or 6) || (reg == 4 && i <= 4),
        5 => reg <= 5,
        7 => reg <= 3 || (reg == 4 && i == 0) || (_has686 && reg is 5 or 6),
        _ => false,
    };

    /// <summary>The physical address of a data access the interpreter's Translate would let through with nothing to do but what the inline
    /// TLB path skips too (a TLB hit allowed at this CPL; a write's dirty bit set already), on one page; FFFFFFFF otherwise (no side effect).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint FxPa(int seg, uint ea, int size, bool write)
    {
        uint f = SegFlags[seg], lim = SegLimit[seg], last = ea + (uint)(size - 1);
        if ((Cr0 & 1) != 0 && lim == 0 && (SegSel[seg] & ~3u) == 0) return 0xffffffff;   // (SegCheck: a null selector)
        if ((f & 0xc) != 0x4) { if (ea > lim || last > lim || last < ea) return 0xffffffff; }   // (LimitOk)
        else { uint top = (f & SEG_B_BIT) != 0 ? 0xffffffff : 0xffff; if (ea <= lim || last > top || last < ea) return 0xffffffff; }
        if ((f & 0x10) != 0) { bool code = (f & 8) != 0, rw = (f & 2) != 0; if (write ? (code || !rw) : (code && !rw)) return 0xffffffff; }   // (TypeOk)
        uint la = SegBase[seg] + ea;
        if ((Cr0 & CR0_PG) == 0) return la;
        if ((la & 0xfff) > 4096 - size) return 0xffffffff;
        uint lp = la >> 12; int e = TlbIdx(lp);
        if (_tlbTag[(Cpl == 3 ? 2 * TlbSize : 0) + (write ? TlbSize : 0) + e] != lp) return 0xffffffff;
        return _tlbXaddr[e] ^ la;
    }

    /// <summary>A memory-operand ESC instruction (FxMemForm): code = ESC &lt;&lt; 3 | reg, modrm its ModR/M byte, ea the offset (16-bit
    /// addressing: already masked), ip0 its Ip. False = not taken, nothing changed (the caller runs JPrep + JFpu).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool JFxMem(int code, int modrm, int seg, bool a16, uint ip0, uint ea)
    { if (Census) CenH(CH_FXMEM);
        if ((Cr0 & 0xc) != 0 || (_fsw & FSW_ES) != 0) { if (JitStats) FpuFastBack++; return false; }
        int esc = code >> 3, reg = code & 7;
        int size = FxMemSize(esc, reg);
        if (size == 8 && a16 && ea > 0xfff8) { if (JitStats) FpuFastBack++; return false; }   // (the interpreter's two 4-byte pieces: the second wraps)
        uint pa = FxPa(seg, ea, size, FxMemStore(esc, reg));
        if (pa == 0xffffffff || !IsRam(pa) || (size == 8 && !IsRam(pa + 4))) { if (JitStats) FpuFastBack++; return false; }
        if (JitStats) { FpuFastRan++; FpuOps[128 | code]++; }
        // FpuBody: the instruction / operand pointers, except for the control instructions (FLDCW, FNSTCW, FNSTSW)
        if (code is (1 << 3 | 5) or (1 << 3 | 7) or (5 << 3 | 7)) { }
        else { _fip = ip0; _fcs = SegSel[SEG_CS]; _fop = (uint)(esc << 8 | modrm); _fdp = ea; _fds = SegSel[seg]; }
        switch (code)
        {
            case 0 << 3 | 0: case 0 << 3 | 1: case 0 << 3 | 2: case 0 << 3 | 3: case 0 << 3 | 4: case 0 << 3 | 5: case 0 << 3 | 6: case 0 << 3 | 7:
                FxArith(reg, BitConverter.Int32BitsToSingle((int)U32(pa))); return true;
            case 2 << 3 | 0: case 2 << 3 | 1: case 2 << 3 | 2: case 2 << 3 | 3: case 2 << 3 | 4: case 2 << 3 | 5: case 2 << 3 | 6: case 2 << 3 | 7:
                FxArith(reg, (float)(int)U32(pa)); return true;   // (as FpuMem: its "esc == 0 ? float : int" makes the m32int a float, 24 bits)
            case 4 << 3 | 0: case 4 << 3 | 1: case 4 << 3 | 2: case 4 << 3 | 3: case 4 << 3 | 4: case 4 << 3 | 5: case 4 << 3 | 6: case 4 << 3 | 7:
                FxArith(reg, BitConverter.Int64BitsToDouble((long)(U32(pa) | (ulong)U32(pa + 4) << 32))); return true;
            case 6 << 3 | 0: case 6 << 3 | 1: case 6 << 3 | 2: case 6 << 3 | 3: case 6 << 3 | 4: case 6 << 3 | 5: case 6 << 3 | 6: case 6 << 3 | 7:
                FxArith(reg, (short)U16(pa)); return true;
            case 1 << 3 | 0: FPush(BitConverter.Int32BitsToSingle((int)U32(pa))); return true;                          // FLD m32
            case 1 << 3 | 2: case 1 << 3 | 3:                                                                           // FST / FSTP m32
                if (!FStVal32(out uint bits)) return true;
                US32(pa, bits); if (reg == 3) FPop(); return true;
            case 1 << 3 | 5: _fcw = U16(pa) | 0x40; FRecheck(); return true;                                           // FLDCW
            case 1 << 3 | 7: US16(pa, _fcw); return true;                                                               // FNSTCW
            case 3 << 3 | 0: { LongToExt((int)U32(pa), out ulong m, out ushort se); FPushRaw(m, se); return true; }    // FILD m32
            case 3 << 3 | 2: case 3 << 3 | 3:                                                                           // FIST / FISTP m32
                if (!FIntVal(32, out long v32)) return true;
                US32(pa, (uint)v32); if (reg == 3) FPop(); return true;
            case 5 << 3 | 0: FPush(BitConverter.Int64BitsToDouble((long)(U32(pa) | (ulong)U32(pa + 4) << 32))); return true;   // FLD m64
            case 5 << 3 | 2: case 5 << 3 | 3:                                                                           // FST / FSTP m64
                if (!FStVal64(out ulong q)) return true;
                US32(pa, (uint)q); US32(pa + 4, (uint)(q >> 32)); if (reg == 3) FPop(); return true;
            case 5 << 3 | 7: US16(pa, FpuStatus); return true;                                                          // FNSTSW m16
            case 7 << 3 | 0: { LongToExt((short)U16(pa), out ulong m, out ushort se); FPushRaw(m, se); return true; }  // FILD m16
            case 7 << 3 | 2: case 7 << 3 | 3:                                                                           // FIST / FISTP m16
                if (!FIntVal(16, out long v16)) return true;
                US16(pa, (uint)v16); if (reg == 3) FPop(); return true;
            case 7 << 3 | 5: { LongToExt((long)(U32(pa) | (ulong)U32(pa + 4) << 32), out ulong m, out ushort se); FPushRaw(m, se); return true; }   // FILD m64
            default:                                                                                                    // 7 << 3 | 7: FISTP m64
                if (!FIntVal(64, out long v64)) return true;
                US32(pa, (uint)v64); US32(pa + 4, (uint)((ulong)v64 >> 32)); FPop(); return true;
        }
    }

    /// <summary>FpuMem's arithmetic / compare with a memory operand b (D8 / DA / DC / DE).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void FxArith(int reg, double b)
    {
        if (reg == 2 || reg == 3)
        {
            if (FUnder(0)) FCompareEmpty(); else FCompare(St(0), b, false);
            if (reg == 3) FPop();
            return;
        }
        if (FUnder(0)) { SetIndef(0); return; }
        if (FArith(reg, St(0), b, out double r)) SetSt(0, r);
    }

    /// <summary>A register-form ESC instruction (FxRegForm): code = ESC &lt;&lt; 6 | reg &lt;&lt; 3 | rm. False = not taken, nothing changed.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool JFxReg(int code, uint ip0)
    { if (Census) CenH(CH_FXREG);
        if ((Cr0 & 0xc) != 0 || (_fsw & FSW_ES) != 0) { if (JitStats) FpuFastBack++; return false; }
        int esc = code >> 6, reg = code >> 3 & 7, i = code & 7;
        if (JitStats) { FpuFastRan++; FpuOps[128 | 64 | esc << 3 | reg]++; }
        if ((esc is 3 or 7) && reg == 4) { }   // (FNSTSW AX, FNINIT, FNCLEX ...: no instruction pointer)
        else { _fip = ip0; _fcs = SegSel[SEG_CS]; _fop = (uint)(esc << 8 | 0xc0 | reg << 3 | i); }
        FpuReg(esc, reg, i);
        return true;
    }
}
