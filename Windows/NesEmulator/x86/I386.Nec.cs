// NEC V20 / V30 (uPD70108 / uPD70116): what they run differently from an Intel 8088 / 8086 + the 80186 set (x86more lane, 2026-12-10).
// Written for BrokenNes from NEC's V20 / V30 user's manual descriptions; behaviour the detection programs test is the point:
//   AAD / AAM (CVTDB / CVTBD) always use base 10 (the immediate byte is fetched and ignored), D6 is not SALC but a second XLAT (TRANS),
//   MUL / IMUL leave ZF alone (Intel's 8086 sets it from the result), 63-67 never #UD (64 / 65 = REPC / REPNC prefixes run here as
//   no-ops, 66 / 67 = FPO2 coprocessor escapes: ModR/M decoded, nothing runs).
// The NEC 0F group: TEST1 / CLR1 / SET1 / NOT1 (0F 10-1F), ADD4S / SUB4S / CMP4S (0F 20 / 22 / 26), ROL4 / ROR4 (0F 28 / 2A),
// INS / EXT bit fields (0F 31 / 33 / 39 / 3B), BRKEM (0F FF). Not modelled: the 8080 emulation mode (BRKEM runs as BRK = INT n,
// RETEM / CALLN do not exist), so a program that really enters 8080 mode will not run its 8080 code.

using System.Runtime.CompilerServices;

namespace NesEmulator.X86;

public sealed partial class I386
{
    private int NecOp(uint b1)
    {
        switch (b1)
        {
            case 0x0f: return NecOp0F();
            case 0x54: return K(Push(16, (Unsafe.Add(ref _h.R0, 4) - 2) & 0xffff));   // PUSH SP pushes the decremented SP (as the 8086)
            case 0x63: case 0x66: case 0x67: return K(DecodeModrm());   // undefined / FPO2: no #UD on a V-series
            case 0x64: case 0x65: case 0xf1: return OK;                  // REPNC / REPC (no string op follows them in real code), F1: a LOCK alias
            case 0xd4: case 0xd5:
            {
                if (!Fetch8(out _)) return FAIL;   // NEC: the base is always 10, whatever the immediate says
                if (_opCost != null) Cycle += _opCost[b1];
                uint res;
                if (b1 == 0xd4) { uint al = L8(0); res = al % 10; S8(4, al / 10); S8(0, res); }
                else { res = (L8(0) + L8(4) * 10) & 0xff; S8(0, res); S8(4, 0); }
                _h.Flags &= ~(OF | AF | CF);
                _h.CcDst = Sext8(res); _h.CcMask = ZF | SF | PF;
                return OK;
            }
            case 0xd6:   // not SALC: a second TRANS (XLAT); ExecOne charges _opCost[0xd7] itself
                return ExecOne(0xd7);
            default: return K(DecodeModrm());   // D8-DF: ESC (FPO1), no coprocessor
        }
    }

    /// <summary>MUL / IMUL on a V20 / V30: CF = OF = the upper half is significant; ZF is left as it was (the NEC-vs-Intel test).</summary>
    private bool NecMul(int bits, uint v)
    {
        uint zf = (uint)GetZF();
        uint lo, hi; bool big;
        if (_reg == 4)
        {
            if (bits == 8) { uint r = L8(0) * (v & 0xff); S16(0, r); lo = r & 0xff; hi = r >> 8; big = hi != 0; }
            else { uint r = L16(0) * (v & 0xffff); S16(0, r); S16(2, r >> 16); lo = r & 0xffff; hi = r >> 16; big = hi != 0; }
        }
        else
        {
            if (bits == 8) { int r = (sbyte)L8(0) * (sbyte)v; S16(0, (uint)r); lo = (uint)r & 0xff; big = r != (sbyte)r; }
            else { int r = (short)L16(0) * (short)v; S16(0, (uint)r); S16(2, (uint)r >> 16); lo = (uint)r & 0xffff; big = r != (short)r; }
        }
        RefreshFlags(); _h.CcMask = 0;
        uint sb = bits == 8 ? 0x80u : 0x8000u;
        _h.Flags = SetBit(_h.Flags, big, CF); _h.Flags = SetBit(_h.Flags, big, OF);
        _h.Flags = SetBit(_h.Flags, (lo & sb) != 0, SF); _h.Flags = SetBit(_h.Flags, zf != 0, ZF);
        _h.Flags = SetBit(_h.Flags, (System.Numerics.BitOperations.PopCount(lo & 0xff) & 1) == 0, PF);
        return true;
    }

    private int NecOp0F()
    {
        if (!Fetch8(out uint op)) return FAIL;
        if (_opCost != null) Cycle += _opCost[0x0f];
        switch (op)
        {
            case >= 0x10 and <= 0x1f:
            {   // TEST1 / CLR1 / SET1 / NOT1 r/m, CL (10-17) or imm3 / imm4 (18-1F)
                int bits = (op & 1) != 0 ? 16 : 8;
                if (!DecodeModrm()) return FAIL;
                uint bit;
                if (op >= 0x18) { if (!Fetch8(out bit)) return FAIL; } else bit = L8(1);
                bit &= (uint)(bits - 1);
                int kind = (int)(op >> 1) & 3;   // 0 TEST1, 1 CLR1, 2 SET1, 3 NOT1
                if (!TranslateE(bits, kind == 0 ? 1 : 3)) return FAIL;
                uint x = ReadE(bits), m = 1u << (int)bit;
                if (kind == 0)
                {
                    RefreshFlags(); _h.CcMask = 0;
                    _h.Flags = SetBit(_h.Flags, false, CF); _h.Flags = SetBit(_h.Flags, false, OF); _h.Flags = SetBit(_h.Flags, (x & m) == 0, ZF);
                    return OK;
                }
                WriteE(bits, kind == 1 ? x & ~m : kind == 2 ? x | m : x ^ m);
                return OK;
            }
            case 0x20: case 0x22: case 0x26: return K(Nec4S(op));
            case 0x28: case 0x2a:
            {   // ROL4 / ROR4 r/m8: a 3-nibble rotate through AL's low nibble
                if (!DecodeModrm() || !TranslateE(8, 3)) return FAIL;
                uint x = ReadE(8), al = L8(0);
                if (op == 0x28) { uint t = (x << 4) | (al & 0xf); S8(0, (al & 0xf0) | ((t >> 8) & 0xf)); WriteE(8, t & 0xff); }
                else { uint t = ((al & 0xf) << 4) | (x >> 4); S8(0, (al & 0xf0) | (x & 0xf)); WriteE(8, t & 0xff); }
                return OK;
            }
            case 0x31: case 0x33: case 0x39: case 0x3b:
            {   // INS / EXT: a bit field of (length & 15) + 1 bits at bit offset (r/m reg8 & 15) of the word at ES:DI (INS) / DS:SI (EXT)
                if (!DecodeModrm()) return FAIL;
                uint len;
                if (op >= 0x39) { if (!Fetch8(out len)) return FAIL; } else len = L8(_reg);
                int ofsReg = _rm;   // (register forms; a memory ModR/M names the register in its r/m field all the same)
                int ofs = (int)(L8(ofsReg) & 15), n = (int)(len & 15) + 1;
                bool ins = op is 0x31 or 0x39;
                int seg = ins ? SEG_ES : (_curSeg == -1 ? SEG_DS : _curSeg);
                int pi = ins ? 7 : 6;
                uint p = L16(pi);
                if (!CpuLoad(16, seg, p, out uint w0) || !CpuLoad(16, seg, (p + 2) & 0xffff, out uint w1)) return FAIL;
                ulong field = w0 | ((ulong)w1 << 16), mask = ((1ul << n) - 1) << ofs;
                if (ins)
                {
                    field = (field & ~mask) | (((ulong)L16(0) << ofs) & mask);
                    if (!CpuStore(16, seg, p, (uint)field & 0xffff)) return FAIL;
                    if (ofs + n > 16 && !CpuStore(16, seg, (p + 2) & 0xffff, (uint)(field >> 16) & 0xffff)) return FAIL;
                }
                else S16(0, (uint)((field & mask) >> ofs));
                int end = ofs + n;
                S8(ofsReg, (uint)(end & 15));
                if (end > 15) S16(pi, p + 2);
                return OK;
            }
            case 0xff:   // BRKEM imm8: the 8080 mode is not modelled; runs as BRK imm8 (INT n)
                if (!Fetch8(out uint v)) return FAIL;
                return K(Int(v));
            default: return OK;   // undefined NEC 0F opcodes: a two-byte no-op
        }
    }

    /// <summary>ADD4S / SUB4S / CMP4S: packed BCD strings of CL digits, DS:SI (source) with ES:DI (destination); SI / DI / CL are left alone.
    /// CF = the final carry / borrow, ZF = every result byte zero.</summary>
    private bool Nec4S(uint op)
    {
        int count = (int)(L8(1) + 1) / 2;
        int seg = _curSeg == -1 ? SEG_DS : _curSeg;
        uint si = L16(6), di = L16(7), carry = 0; bool zero = true;
        for (int i = 0; i < count; i++)
        {
            if (!CpuLoad(8, seg, (si + (uint)i) & 0xffff, out uint s) || !CpuLoad(8, SEG_ES, (di + (uint)i) & 0xffff, out uint d)) return false;
            int v1 = (int)((s >> 4) * 10 + (s & 0xf)), v2 = (int)((d >> 4) * 10 + (d & 0xf)), r;
            if (op == 0x20) { r = v1 + v2 + (int)carry; carry = r > 99 ? 1u : 0u; r %= 100; }
            else { int sub = v1 + (int)carry; if (v2 < sub) { v2 += 100; carry = 1; } else carry = 0; r = v2 - sub; }
            uint b = (uint)(((r / 10) << 4) | (r % 10));
            if (b != 0) zero = false;
            if (op != 0x26 && !CpuStore(8, SEG_ES, (di + (uint)i) & 0xffff, b)) return false;
            Cycle += count > 0 && _opCost != null ? 1 : 0;
        }
        RefreshFlags(); _h.CcMask = 0;
        _h.Flags = SetBit(_h.Flags, carry != 0, CF); _h.Flags = SetBit(_h.Flags, zero, ZF);
        return true;
    }
}
