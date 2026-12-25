using System;
using System.Collections.Generic;
using System.Linq;
using NesEmulator.X86;

namespace BrokenNes.Workshop.X86;

// FUZZ16 (lane NETGAP): X86_ARMFUZZ_F16=1 makes --x86armfuzz generate programs of 16-BIT PROTECTED-MODE code and of the traffic between 16- and 32-bit code, as
// Windows 98 has it, in place of the flat 32-bit programs. It is the precondition for a native 16-bit path of the x64 back end: such a path must be compared with
// the interpreter and il on these programs first. (=2: the same without the probes that fault on purpose: every fault counter must then stay 0.)
//
// A program: a main loop at ring 0 (3 - 6 rounds) and 5 - 9 functions, each with its own fixed context: code size (D = 0 / 1), ring (0 / 3), stack size it runs on
// (B = 0 / 1), return frame (16- / 32-bit), near or far, 0 - 4 parameters, perhaps a call gate. The code lives in two segments with bases that are not 0; every
// segment exists as a 16- and as a 32-bit descriptor at both rings, each in the GDT or in the LDT, half of them with the accessed bit clear.
// One program in 4 is FLAT: 32-bit code and stacks have base 0 and 4 GB as in Win98 (all far frames and gates are then 32-bit); else offsets fit 16 bits
// everywhere and every mixture of frame sizes occurs.
//   transfers  CALL near / far (direct, through memory), RET / RETF n, JMP far, PUSH + RETF as a jump, all with 66 as needed; call gates 16 / 32 with parameter copy
//              from ring 3 to 0 and at the same ring; RETF and IRET 16 / 32 to ring 3; INT n through 16- and 32-bit gates; interrupts at batch starts at any level
//   segments   MOV Sreg / POP Sreg / LDS LES LFS LGS LSS, null selectors, GDT / LDT, accessed bit cleared again by the program and set by the next load, read-only,
//              code (readable) and expand-down data segments, DPL 0 data that a return to ring 3 must null; LAR LSL VERR VERW ARPL SLDT STR SMSW SGDT SIDT
//   stacks     B = 0 and B = 1, changed in the middle of a function (MOV SS, LSS)
//   code       integer instructions in 8 / 16 / 32 bits, 16- and 32-bit addressing with every 16-bit base form, segment overrides, 66 / 67, ENTER / LEAVE, PUSHA / POPA,
//              PUSHF / POPF, LOOP / JCXZ by CX and ECX, string instructions with REP, a few x87 loads and stores
//   model      a Pentium II; one program in 3 with CpuModel.Strict (the NT machine's rules): only there does a segment load write the accessed bit
//   probes     faults on purpose in one round (not present, limit, null, privilege, wrong stack selector, wrong code selector, page, #UD, #DE); the handler counts them
//              and goes on with the next round, so the code after a fault runs too
// NOT covered: real mode, virtual-8086 mode, task switches and task gates, conforming code, 286 TSS, turning protection or paging on / off in the middle, rings 1 and
// 2, SYSENTER, self-modifying 16-bit code, MMX and x87 arithmetic in 16-bit code, an instruction or a data item that itself lies over the 64 KB wrap (jumps over it are covered), single step / debug registers, device memory
// from 16-bit code, SP wrapping at 0 of a 16-bit stack.
// KNOWN (found by this generator, not repaired by lane NETGAP): --arm x64,interp with X86_X64C16=1 and a resume after an interpreter step (X86_X64RESUME, X86_X64REACH or
// X86_X64LINK with step) differs in 14% of the programs (seed 200001): both resume tests take the block for 32-bit code (reports/NETGAP.md). The net's f16 leg on arm x64
// has no resume, on arm x64sw chaining sends 16-bit code to il: both are clean.
// KNOWN, --arm il,interp (and any arm that hands 16-bit code to il): 1 program in 10,000 (seed 303069): after a far CALL / JMP whose target OFFSET equals the offset
// of the next instruction, but under another CS base, compiled il code goes on in the OLD segment (I386.Jit.cs JStill does not test the CS base).
internal static partial class X86ArmFuzzCli
{
    private static readonly int F16On = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_F16"), out int f16v) ? f16v : 0;
    private const int F16Version = 2;
    private const uint F16Ldt = 0x4000, F16Tss = 0x5000, F16Rec = 0x3900, F16H16 = 0xE00;
    private const int S_66 = 29, S_67 = 30, S_SEL = 31, S_WC = 32, S_DB = 33, S_ACC = 34, S_SEGLD = 35;

    private sealed class Fn16 { public int I, D, Ring, Sk, Ro, Seg, Par, Gate, GateSz; public bool Far; public uint At; public int GateSel; }

    private sealed class G16
    {
        public Gen G = null!; public readonly Prog P; public readonly Random R; public readonly bool Flat; public readonly byte[] M;
        public int D, Ring, Sk, Seg; public bool Frame, Conv; public int Valid;   // Valid: bits ES 1, FS 2, GS 4 readable + writable; << 4: readable only
        public Fn16[] F = Array.Empty<Fn16>(); public int Self = -1; public int Slot; public int Depth; public uint RoundSlot; public int Rounds;
        public readonly uint[] SegBase = new uint[2]; public readonly int[,,] CSel = new int[2, 2, 2];   // [segment, D, ring != 0]
        public readonly int[,] SSel = new int[2, 2]; public int DA, DB, DC, RO, XD, P0, NP, TI, Sk0;
        public readonly List<int> AccSel = new(); private int _g = 0x28, _l = 0;
        public G16(Prog p, Random r, bool flat) { P = p; R = r; Flat = flat; M = p.Img; }

        public int Alloc(uint bas, uint limit, int access, bool big, bool gran, bool gdt = false)
        {
            bool ldt = !gdt && R.Next(2) == 0; if (ldt && _l == 0) _l = 8;
            int sel = ldt ? _l | 4 : _g; uint a = ldt ? F16Ldt + (uint)_l : Gdt + (uint)_g; if (ldt) _l += 8; else _g += 8;
            if ((access & 0x10) != 0 && R.Next(2) == 0) access &= ~1; // accessed bit clear
            M[a] = (byte)limit; M[a + 1] = (byte)(limit >> 8); M[a + 2] = (byte)bas; M[a + 3] = (byte)(bas >> 8); M[a + 4] = (byte)(bas >> 16); M[a + 5] = (byte)access;
            M[a + 6] = (byte)(limit >> 16 & 15 | (big ? 0x40u : 0) | (gran ? 0x80u : 0)); M[a + 7] = (byte)(bas >> 24);
            if ((access & 0x10) != 0) { P.Sites.Add((S_DB, a + 6)); P.Sites.Add((S_ACC, a + 5)); }
            return sel | (access >> 5 & 3);
        }
        public int AllocGate(int type, int dpl, int sel, uint off, int wc)
        {
            bool ldt = R.Next(2) == 0; if (ldt && _l == 0) _l = 8; int s = ldt ? _l | 4 : _g; uint a = ldt ? F16Ldt + (uint)_l : Gdt + (uint)_g; if (ldt) _l += 8; else _g += 8;
            PutGate(a, type, dpl, sel, off, wc); if (wc > 0) P.Sites.Add((S_WC, a + 4)); return s | dpl;
        }
        public void PutGate(uint a, int type, int dpl, int sel, uint off, int wc)
        { M[a] = (byte)off; M[a + 1] = (byte)(off >> 8); M[a + 2] = (byte)sel; M[a + 3] = (byte)(sel >> 8); M[a + 4] = (byte)wc; M[a + 5] = (byte)(0x80 | dpl << 5 | type); M[a + 6] = (byte)(off >> 16); M[a + 7] = (byte)(off >> 24); }
        public int GdtEnd => _g; public int LdtEnd => _l;

        // ---- encoding in the current code size
        public bool One(int n) => R.Next(n) == 0;
        public uint CodeBase(int seg, int d) => Flat && d == 1 ? 0 : SegBase[seg];
        public void P66(int size) { if (size != 0 && (size == 2) != (D == 1)) { G.Site(S_66, G.B.Count); G.Db(0x66); } }   // size: 0 = 8, 1 = 16, 2 = 32 bits
        public void P67(int a32) { if (a32 != D) { G.Site(S_67, G.B.Count); G.Db(0x67); } }
        public void Imm(int size, uint v) { G.Site(S_IMM, G.B.Count); if (size == 0) G.Db((int)v); else if (size == 1) G.D16(v); else G.D32(v); }
        public void Off(int size, uint v) { if (size == 1) G.D16(v); else G.D32(v); }
        public void MovR(int size, int r, uint v) { P66(size); G.Db((size == 0 ? 0xB0 : 0xB8) | r); Imm(size, v); }
        /// <summary>opcode with a memory operand at a plain displacement of segment prefix seg (0 = DS), 32-bit addressing.</summary>
        public void Abs(int size, int seg, uint off, int reg, params int[] opc)
        {
            bool a32 = off > 0xffff || One(2); if (seg != 0) G.Db(seg); P67(a32 ? 1 : 0); P66(size); G.Db(opc);
            if (a32) { G.Db(reg << 3 | 5); G.D32(off); } else { G.Db(reg << 3 | 6); G.D16(off); }
        }
        public uint SlotAt(uint n) => (Flat && Sk == 1 ? 0x7E000u : 0xE000u) + n;
        public uint Far16(uint lin, int seg, int d) => lin - CodeBase(seg, d);

        // ---- operands
        private static readonly int[] PfxOf = { 0x26, 0x64, 0x65 };
        public int PickSeg(bool write, out bool plainOnly)
        {   // a valid ES / FS / GS, or 0 = DS
            plainOnly = false; if (!One(3)) return 0;
            int i = R.Next(3); if ((Valid >> i & 1) != 0) { plainOnly = true; return PfxOf[i]; }
            if (!write && (Valid >> (4 + i) & 1) != 0) { plainOnly = true; return PfxOf[i]; }
            if (!write && One(3)) { plainOnly = true; return 0x2E; }
            return 0;
        }
        /// <summary>An instruction with a memory operand inside the data (or the frame, or the code segment when it only reads).</summary>
        public void Mem(int size, bool write, int reg, params int[] opc)
        {
            int seg = PickSeg(write, out bool plain), k = R.Next(10); bool frame = seg == 0 && Frame && k == 9, cs = seg == 0x2E;
            uint off = One(5) ? (uint)(1 + R.Next(13)) * 0x1000 + 0xffd + (uint)R.Next(6) : 0x1000 + (uint)R.Next(0xDFF0);
            bool a32 = One(2); if (cs && Flat && D == 1) { a32 = true; off += SegBase[Seg]; }
            int idx = -1;
            if (a32 && k == 8 && !cs) { idx = R.Next(4); P66(2); G.Db(0x83, 0xE0 | idx, 0x7F); }   // and idx, 7Fh
            if (seg != 0) G.Db(seg); P67(a32 ? 1 : 0); P66(size); G.OpAt = G.B.Count; G.Db(opc); G.MrAt = G.B.Count; reg = (reg & 7) << 3;
            if (frame)
            {   // [bp - n]: the frame's 20h bytes
                int d8 = -(4 + R.Next(28)); if (a32) G.Db(0x45 | reg, d8); else if (Flat) { G.Db(a32 ? 0x05 | reg : 0x06 | reg); Off(1, off); G.Site(S_DISP, G.B.Count - 2); } else G.Db(0x46 | reg, d8);
                return;
            }
            if (cs || k < 3) { G.Db(reg | (a32 ? 5 : 6)); G.Site(S_DISP, G.B.Count); Off(a32 ? 2 : 1, off); return; }
            if (a32)
            {
                int b = 6 + R.Next(2);
                if (idx >= 0) { G.Db(0x44 | reg, R.Next(4) << 6 | idx << 3 | b, R.Next(256)); G.Site(S_DISP, G.B.Count - 1); return; }
                if (k < 6) { G.Db(0x40 | reg | b, R.Next(256)); G.Site(S_DISP, G.B.Count - 1); } else { G.Db(0x80 | reg | b); G.Site(S_DISP, G.B.Count); G.D32((uint)(R.Next(0x1800) - 0xC00)); }
                return;
            }
            int rm = plain ? 4 + R.Next(2) : new[] { 0, 1, 4, 5, 7 }[R.Next(5)];
            if (k < 5) G.Db(reg | rm); else if (k < 8) { G.Db(0x40 | reg | rm, R.Next(256)); G.Site(S_DISP, G.B.Count - 1); } else { G.Db(0x80 | reg | rm); G.Site(S_DISP, G.B.Count); G.D16((uint)(R.Next(0x1800) - 0xC00)); }
        }
        public void RegOp(int size, int reg, int rm, params int[] opc) { P66(size); G.OpAt = G.B.Count; G.Db(opc); G.MrAt = G.B.Count; G.Db(0xC0 | (reg & 7) << 3 | rm & 7); }
        public int Size() { int k = R.Next(8); return k < 2 ? 0 : k < 5 ? 1 : 2; }
        public int WReg(int size) => size == 0 ? R.Next(8) : R.Next(4);

        public void Alu()
        {
            int size = Size(), w = size == 0 ? 0 : 1; bool mem = One(2);
            switch (R.Next(17))
            {
                case 0: case 1: case 2: { int op = R.Next(8), dir = R.Next(2); if (mem) { Mem(size, dir == 0 && op != 7, WReg(size), op << 3 | dir << 1 | w); } else { RegOp(size, WReg(size), WReg(size), op << 3 | dir << 1 | w); G.Site(S_RR, G.MrAt); } G.Site(S_ALU, G.OpAt); break; }
                case 3: { int op = R.Next(8); bool s8 = size != 0 && One(2); int o = size == 0 ? 0x80 : s8 ? 0x83 : 0x81; if (mem) Mem(size, op != 7, op, o); else RegOp(size, op, WReg(size), o); G.Site(S_GRP1, G.MrAt); Imm(s8 ? 0 : size, G.Imm(size)); break; }
                case 4: case 5: case 6: { int dir = R.Next(2); if (mem) Mem(size, dir == 0, WReg(size), 0x88 | dir << 1 | w); else { RegOp(size, WReg(size), WReg(size), 0x88 | dir << 1 | w); G.Site(S_DIR, G.OpAt); } break; }
                case 7: MovR(size, WReg(size), G.Imm(size)); break;
                case 8: { int s = 1 + R.Next(2), o = (One(2) ? 0xB6 : 0xBE) | R.Next(2); if (mem) Mem(s, false, R.Next(4), 0x0F, o); else RegOp(s, R.Next(4), R.Next(4), 0x0F, o); G.Site(S_MOVX, G.OpAt + 1); break; }
                case 9: { int s = 1 + R.Next(2), a32 = R.Next(2); P67(a32); P66(s); if (a32 == 1) G.Db(0x8D, 0x44 | R.Next(4) << 3, R.Next(4) << 6 | R.Next(4) << 3 | R.Next(4), R.Next(256)); else G.Db(0x8D, 0x40 | R.Next(4) << 3 | R.Next(8), R.Next(256)); break; }
                case 10: { int s = 1 + R.Next(2); if (One(2)) { P66(s); G.Site(S_INCDEC, G.B.Count); G.Db(0x40 | R.Next(2) << 3 | R.Next(4)); } else Mem(size, true, R.Next(2), size == 0 ? 0xFE : 0xFF); break; }
                case 11: { int op = R.Next(8), k = R.Next(3), o = (k == 0 ? 0xD0 : k == 1 ? 0xD2 : 0xC0) | w; if (mem) Mem(size, true, op, o); else RegOp(size, op, WReg(size), o); G.Site(S_SHIFT, G.MrAt); if (k == 2) G.Db(R.Next(33)); break; }
                case 12: { int op = 2 + R.Next(4); if (mem) Mem(size, op < 4, op, 0xF6 | w); else RegOp(size, op, WReg(size), 0xF6 | w); G.Site(S_GRP3, G.MrAt); break; }
                case 13: { int cc = R.Next(16); if (One(2)) { RegOp(0, 0, R.Next(8), 0x0F, 0x90 | cc); G.Site(S_SETCC, G.OpAt + 1); } else { int s = 1 + R.Next(2); RegOp(s, R.Next(4), R.Next(4), 0x0F, 0x40 | cc); G.Site(S_CMOV, G.OpAt + 1); } break; }
                case 14: { int s = 1 + R.Next(2), k = R.Next(4); if (mem) Mem(s, k != 0, 4 + k, 0x0F, 0xBA); else RegOp(s, 4 + k, R.Next(4), 0x0F, 0xBA); G.Site(S_BT, G.MrAt); G.Db(R.Next(32)); break; }
                case 15: { if (mem) Mem(size, true, WReg(size), 0x86 | w); else if (One(2)) { if (size != 0 && One(2)) { P66(size); G.Db(0x90 | 1 + R.Next(3)); } else RegOp(size, WReg(size), WReg(size), 0x86 | w); } else { int s = 1 + R.Next(2); P66(s); G.Site(S_CDQ, G.B.Count); G.Db(0x98 | R.Next(2)); } break; }
                default: { if (One(3)) { Mem(0, false, 0, 0xD9); Mem(0, true, 3, One(2) ? 0xD9 : 0xDD); } else G.Db(new[] { 0xF8, 0xF9, 0xF5, 0x9F, 0x9E, 0xD6, 0x90 }[R.Next(7)]); break; }   // fld m32, fstp m32 / m64 | flag operations
            }
        }

        // ---- segment loads. what: 0 any, else the register (ES 0, FS 4, GS 5; DS 3 gets DA / DB only)
        public void LoadSeg(int reg, int sel)
        {
            int k = R.Next(4), s = 1 + R.Next(2);
            if (k == 0 && reg != 2)
            {   // through memory: a far pointer in the data; LES r, [m] ...
                uint at = 0x9000 + (uint)R.Next(0x1000); int sz = 1 + R.Next(2); uint val = sz == 1 ? (uint)R.Next(0x10000) : (uint)R.Next();
                Abs(1, 0, at + (sz == 1 ? 2u : 4u), 0, 0xC7); G.Site(S_SEL, G.B.Count); G.D16((uint)sel);
                if (One(2)) { Abs(1, 0, at, 0, 0xC7); G.D16(val); }
                int r = R.Next(4); G.Site(S_SEGLD, G.B.Count);
                if (reg == 0) Abs(sz, 0, at, r, 0xC4); else if (reg == 3) Abs(sz, 0, at, r, 0xC5); else Abs(sz, 0, at, r, 0x0F, reg == 4 ? 0xB4 : 0xB5);
            }
            else if (k == 1 && reg != 2)
            {   // PUSH imm; POP Sreg (16 or 32 bits)
                P66(s); G.Db(0x68); G.Site(S_SEL, G.B.Count); Off(s, (uint)sel); P66(s); if (reg == 0) G.Db(0x07); else if (reg == 3) G.Db(0x1F); else G.Db(0x0F, reg == 4 ? 0xA1 : 0xA9);
            }
            else if (k == 2 && reg != 2)
            {   // MOV Sreg, m16
                uint at = 0x9000 + (uint)R.Next(0x1000); Abs(1, 0, at, 0, 0xC7); G.Site(S_SEL, G.B.Count); G.D16((uint)sel); Abs(D == 1 ? 2 : 1, 0, at, reg, 0x8E);
            }
            else { int r = R.Next(4); P66(s); G.Db(0xB8 | r); G.Site(S_SEL, G.B.Count); Off(s, (uint)sel); if (One(3)) G.Db(0x66); G.Db(0x8E, 0xC0 | reg << 3 | r); }
        }
        public void SegItem()
        {
            int which = R.Next(3), reg = which == 0 ? 0 : 3 + which, k = R.Next(12); int v = 0, sel;
            if (k < 4) { sel = One(2) ? DA : DB; v = 1; }
            else if (k < 5) { sel = DC; v = 1; }
            else if (k < 6) { sel = XD; v = 1; }
            else if (k < 7) { sel = RO; v = 16; }
            else if (k < 8) { sel = CSel[R.Next(2), R.Next(2), Ring == 0 ? R.Next(2) : 1]; v = 0; }
            else if (k < 9 && Ring == 0) { sel = P0; v = 1; }
            else if (k < 11) { sel = R.Next(4); v = 0; }   // null, any RPL
            else { LoadSeg(3, One(2) ? DA : DB); return; }
            LoadSeg(reg, sel); Valid = Valid & ~(0x11 << which) | v << which;
            if (One(3) && Ring == 0 && AccSel.Count > 0) ClearAcc(sel);
        }
        /// <summary>Ring 0: the accessed bit of a descriptor cleared in the table (through FS = the flat system segment), then loaded again.</summary>
        public void ClearAcc(int sel)
        {
            if ((sel & ~3) == 0) return; uint a = ((sel & 4) != 0 ? F16Ldt : Gdt) + (uint)(sel & ~7) + 5;
            int r = R.Next(4); MovR(1, r, 0x10); G.Db(0x8E, 0xE0 | r); Abs(0, 0x64, a, 4, 0x80); G.Db(0xFE); Valid &= ~0x22;   // and byte fs:[a], FEh
            LoadSeg(5, sel); Valid &= ~0x44;
        }
        public void SelInfo()
        {
            int[] all = { DA, DB, DC, XD, RO, P0, NP, TI, 0, 3, SSel[0, 0], SSel[1, 1], CSel[0, 0, 0], CSel[1, 1, 1], 0x10, 0x08, 0xFFF8, F.Length > 0 && F[0].GateSel != 0 ? F[0].GateSel : 0x48 };
            int r = R.Next(4), s = 1 + R.Next(2), k = R.Next(8);
            if (k < 5) { MovR(s, r, (uint)all[R.Next(all.Length)]); }
            if (k == 0) RegOp(s, R.Next(4), r, 0x0F, 0x02); else if (k == 1) RegOp(s, R.Next(4), r, 0x0F, 0x03); else if (k == 2) G.Db(0x0F, 0x00, 0xE0 | r); else if (k == 3) G.Db(0x0F, 0x00, 0xE8 | r); else if (k == 4) G.Db(0x63, 0xC0 | R.Next(4) << 3 | r);
            else if (k == 5) RegOp(s, R.Next(2), r, 0x0F, 0x00); else if (k == 6) RegOp(s, 4, r, 0x0F, 0x01); else Abs(D == 1 ? 2 : 1, 0, 0x9000 + (uint)R.Next(0x1000), R.Next(2), 0x0F, 0x01);
        }

        // ---- the stack
        public void StackItem()
        {
            int s = 1 + R.Next(2);
            switch (R.Next(9))
            {
                case 0: P66(s); G.Site(S_PUSHPOP, G.B.Count); G.Db(0x50 | R.Next(8)); P66(s); G.Site(S_PUSHPOP, G.B.Count); G.Db(0x58 | R.Next(4)); break;
                case 1: P66(s); G.Db(0x6A, R.Next(256)); Alu1(); P66(s); G.Db(0x58 | R.Next(4)); break;
                case 2: P66(s); G.Db(0x60); Alu(); P66(s); G.Db(0x61); break;                                                  // PUSHA .. POPA
                case 3: P66(s); G.Db(0x9C); if (One(2)) { P66(s); G.Db(0x58 | R.Next(4)); } else { Alu1(); P66(s); G.Db(0x9D); } break;
                case 4: P66(s); G.Db(0x68); Off(s, (uint)R.Next(0x1000) & 0xCD5 | 0x202); P66(s); G.Db(0x9D); break;           // POPF
                case 5: Mem(s, false, 6, 0xFF); Mem(s, true, 0, 0x8F); break;                                                  // PUSH m, POP m
                case 6: { int[] ps = { 0x06, 0x0E, 0x16, 0x1E }; P66(s); G.Db(ps[R.Next(4)]); P66(s); G.Db(0x58 | R.Next(4)); break; }
                case 7: P66(s); G.Db(0x50); P66(s); G.Db(0x51); Alu1(); if (Sk == 0 || !Flat && One(2)) { P66(1); G.Db(0x83, 0xC4, s * 4); } else { P66(2); G.Db(0x83, 0xC4, s * 4); } break;   // ADD SP / ESP, n
                default:
                    if (Flat) goto case 0;
                    { P66(2); G.Db(0x55); P66(s); G.Db(0xC8); G.D16((uint)(4 + R.Next(6) * 4)); G.Db(R.Next(3)); Alu1(); P66(s); G.Db(0xC9); P66(2); G.Db(0x5D); } break;   // push ebp; ENTER n, level; LEAVE; pop ebp
            }
        }
        private void Alu1() { int s = Size(); RegOp(s, WReg(s), WReg(s), R.Next(8) << 3 | (s == 0 ? 0 : 1)); }

        public void StringItem()
        {
            if ((Valid & 1) == 0) { LoadSeg(0, One(2) ? DA : DB); Valid = Valid & ~0x10 | 1; }
            int size = Size(), w = size == 0 ? 0 : 1, a32 = R.Next(2); int[] ops = { 0xA4, 0xA6, 0xAA, 0xAC, 0xAE }; int op = ops[R.Next(5)]; bool rep = !One(3), std = One(8);
            if (std) G.Db(0xFD); if (rep) MovR(a32 == 1 || One(2) ? 2 : 1, 1, (uint)(One(6) ? R.Next(300) : R.Next(24))); int seg = One(4) && (Valid & 0x66) != 0 && op is 0xA4 or 0xAC && (Valid & 2) != 0 ? 0x64 : 0;
            if (seg != 0) G.Db(seg); P67(a32); P66(size); if (rep) G.Site(S_REP, G.B.Count); if (rep) G.Db(One(4) && op is 0xA6 or 0xAE ? 0xF2 : 0xF3); G.Site(S_STR, G.B.Count); G.Db(op | w); if (std) G.Db(0xFC);
        }

        // ---- transfers
        private void PushParams(Fn16 f, int sz) { for (int i = 0; i < f.Par; i++) { if (One(2)) { P66(sz); G.Db(0x68); Off(sz, (uint)R.Next()); } else { P66(sz); G.Db(0x50 | R.Next(8)); } } }
        private void FarPtr(int ro, uint off, int sel, int opDirect, int regInd)
        {   // CALL / JMP far, frame size ro (1 = 16, 2 = 32): direct, or through memory
            if (One(3))
            {
                uint at = 0x9000 + (uint)R.Next(0x1000); Abs(ro, 0, at, 0, 0xC7); Off(ro, off); Abs(1, 0, at + (ro == 1 ? 2u : 4u), 0, 0xC7); G.Site(S_SEL, G.B.Count); G.D16((uint)sel); Abs(ro, 0, at, regInd, 0xFF);
            }
            else { P66(ro); G.Db(opDirect); Off(ro, off); G.Site(S_SEL, G.B.Count); G.D16((uint)sel); }
        }
        public void CallItem()
        {
            var c = F.Where(f => f.I > Self && (f.Ring == Ring || f.Gate != 0 && Ring == 3) && (f.Far || f.Seg == Seg && f.D == D && f.Ring == Ring)).ToList();
            if (c.Count == 0) { Alu(); return; }
            var t = c[R.Next(c.Count)]; bool gate = t.Gate != 0 && (t.Ring != Ring || One(2));
            bool sw = t.Ring == Ring && t.Sk != Sk; if (sw && Conv) { Alu(); return; }
            int sk = Sk; if (sw) SwitchStack();
            PushParams(t, t.Ro);
            if (!t.Far && One(3))
            {   // CALL near through a register or memory
                uint o = Far16(t.At, t.Seg, t.D); if (One(2)) { int r = R.Next(4); MovR(t.Ro, r, o); P66(t.Ro); G.Db(0xFF, 0xD0 | r); } else { uint at = 0x9000 + (uint)R.Next(0x1000); Abs(t.Ro, 0, at, 0, 0xC7); Off(t.Ro, o); Abs(t.Ro, 0, at, 2, 0xFF); }
            }
            else if (!t.Far) { P66(t.Ro); G.Db(0xE8); uint next = G.Here + (t.Ro == 1 ? 2u : 4u); Off(t.Ro, t.At - next); }
            else if (gate) FarPtr(One(2) || Flat ? (Flat ? 2 : t.Ro) : 3 - t.Ro, (uint)R.Next(0x10000), t.GateSel & ~3 | (One(2) ? Ring : 0), 0x9A, 3);
            else FarPtr(t.Ro, Far16(t.At, t.Seg, t.D), CSel[t.Seg, t.D, t.Ring == 0 ? 0 : 1], 0x9A, 3);
            Valid = 0; if (sw) { SwitchStack(); if (Sk != sk) throw new InvalidOperationException(); }
        }
        /// <summary>The same stack memory through the descriptor of the other size.</summary>
        public void SwitchStack()
        {
            int to = 1 - Sk, sel = SSel[to, Ring == 0 ? 0 : 1], r = R.Next(4);
            if (Flat)
            {   // base 70000h <-> base 0
                if (to == 0) { MovR(1, r, (uint)sel); G.Site(S_SEGLD, G.B.Count); G.Db(0x8E, 0xD0 | r); P66(2); G.Db(0x0F, 0xB7, 0xE4); }                       // mov ss, r; movzx esp, sp
                else { int q = (r + 1) & 3; P66(2); G.Db(0x0F, 0xB7, 0xC4 | q << 3); P66(2); G.Db(0x81, 0xC0 | q); G.D32(0x70000); MovR(1, r, (uint)sel); G.Site(S_SEGLD, G.B.Count); G.Db(0x8E, 0xD0 | r); P66(2); G.Db(0x89, 0xC4 | q << 3); }
            }
            else if (One(3)) { P66(2); G.Db(0x89, 0xE0 | r); P66(2); G.Db(0x68); G.Site(S_SEL, G.B.Count); G.D32((uint)sel); P66(2); G.Db(0x50 | r); G.Db(0x36); P67(1); P66(2); G.Db(0x0F, 0xB2, 0x24, 0x24); }   // mov r, esp; push sel; push r; lss esp, ss:[esp]
            else { MovR(1, r, (uint)sel); G.Site(S_SEGLD, G.B.Count); G.Db(0x8E, 0xD0 | r); }
            Sk = to; Conv = !Conv; if (Flat) Frame = false;
        }
        /// <summary>A far jump to the next instruction through another descriptor of the same code: the other code size, or the same one from the other table entry.</summary>
        public void FlipCode(int d)
        {
            int sel = CSel[Seg, d, Ring == 0 ? 0 : 1], ro = Flat ? 2 : 1 + R.Next(2);
            if (One(3))
            {   // push cs'; push ip'; retf
                P66(ro); G.Db(0x68); G.Site(S_SEL, G.B.Count); Off(ro, (uint)sel); P66(ro); G.Db(0x68); int at = G.B.Count; Off(ro, 0); P66(ro); G.Db(0xCB); Fix(at, ro, Far16(G.Here, Seg, d));
            }
            else { P66(ro); G.Db(0xEA); int at = G.B.Count; Off(ro, 0); G.Site(S_SEL, G.B.Count); G.D16((uint)sel); Fix(at, ro, Far16(G.Here, Seg, d)); }
            D = d;
        }
        public void Fix(int at, int ro, uint v) { for (int i = 0; i < ro * 2; i++) G.B[at + i] = (byte)(v >> (8 * i)); }

        public int JccNear(int cc) { int s = Flat && D == 1 ? 2 : 1 + R.Next(2); P66(s); G.Db(0x0F, 0x80 | cc); G.Site(S_JCC, G.B.Count - 1); Off(s, 0); return G.B.Count << 2 | s; }
        public void Land(int q) { int s = q & 3, at = q >> 2; Fix(at - s * 2, s, (uint)(G.B.Count - at)); }

        public void Item()
        {
            int k = R.Next(100), v = Valid;
            if (k < 34) Alu();
            else if (k < 46) StackItem();
            else if (k < 60) SegItem();
            else if (k < 65) SelInfo();
            else if (k < 71) StringItem();
            else if (k < 82) CallItem();
            else if (k < 86 && Depth < 2) { Depth++; int d0 = D; FlipCode(One(4) ? D : 1 - D); int n = 1 + R.Next(5); while (n-- > 0) Item(); FlipCode(d0); Depth--; }
            else if (k < 89 && Depth < 2 && !Conv) { Depth++; bool fr = Frame; SwitchStack(); int n = 1 + R.Next(4); while (n-- > 0) Item(); SwitchStack(); Frame = fr; Depth--; }
            else if (k < 93 && Depth < 3) { Depth++; int q = JccNear(R.Next(16)), n = 1 + R.Next(3); while (n-- > 0) Item(); Land(q); Valid &= v; Depth--; }
            else if (k < 95 && Depth < 2 && Slot < 60)
            {   // a counted loop in memory
                Depth++; uint sl = 4u * (uint)++Slot; Abs(2, 0x36, SlotAt(sl), 0, 0xC7); G.D32((uint)(3 + R.Next(12))); Valid = 0; uint top = G.Here; int n = 1 + R.Next(4); while (n-- > 0) Item(); Valid = 0;
                Abs(2, 0x36, SlotAt(sl), 1, 0xFF); int s = Flat && D == 1 ? 2 : 1 + R.Next(2); P66(s); G.Db(0x0F, 0x85); Off(s, top - (G.Here + (s == 1 ? 2u : 4u))); Depth--;
            }
            else if (k < 97)
            {   // LOOP / LOOPE / LOOPNE / JCXZ by CX or ECX (at a counter that is small in both)
                MovR(2, 1, (uint)(1 + R.Next(20))); uint top = G.Here; Alu1K(); P67(R.Next(2)); G.Site(S_LOOP, G.B.Count); G.Db(0xE0 + R.Next(3)); G.Db((int)(top - (G.Here + 1))); P67(R.Next(2)); G.Db(0xE3, 0x02, 0x40, 0x48);
            }
            else if (k < 98) JmpInd(); else if (k < 99) G.Db(0xCD, 0x30 + R.Next(4));                                                              // INT 30h - 33h (gate DPL 3)
            else if (Ring == 0) { G.Db(0xFA); Alu(); G.Db(0xFB); } else Alu();
            if (F16On == 1 && ProbeOn && One(26)) Probe16();
        }
        /// <summary>JMP near through a register or memory, over a few bytes that never run.</summary>
        private void JmpInd()
        {
            int s = Flat && D == 1 ? 2 : 1 + R.Next(2), at; int r = R.Next(4);
            if (One(2)) { P66(s); G.Db(0xB8 | r); at = G.B.Count; Off(s, 0); P66(s); G.Db(0xFF, 0xE0 | r); }
            else { uint m = 0x9000 + (uint)R.Next(0x1000); Abs(s, 0, m, 0, 0xC7); at = G.B.Count; Off(s, 0); Abs(s, 0, m, 4, 0xFF); }
            for (int i = R.Next(5); i > 0; i--) G.Db(0xF4);
            Fix(at, s, Far16(G.Here, Seg, D));
        }
        private void Alu1K() { int s = 1 + R.Next(2); int d = new[] { 0, 2, 3 }[R.Next(3)]; RegOp(s, R.Next(4), d, R.Next(7) << 3 | 1); }
        public bool ProbeOn;

        private void Probe16()
        {
            Abs(2, 0x36, SlotAt(0), 7, 0x83); G.Db(1 + R.Next(Rounds)); int q = JccNear(5); int r = R.Next(4);   // cmp dword ss:[rounds], n; jne over
            switch (R.Next(13))
            {
                case 0: LoadSeg(new[] { 0, 4, 5 }[R.Next(3)], NP); break;                                          // #NP
                case 1: LoadSeg(new[] { 0, 3, 4, 5 }[R.Next(4)], 0xFFF8 | R.Next(8)); break;                           // #GP: outside the table
                case 2: LoadSeg(0, R.Next(4)); Abs(Size() is int s0 && s0 == 0 ? 0 : s0, 0x26, 0x2000, 0, s0 == 0 ? 0x8A : 0x8B); break;   // through a null ES
                case 3: { LoadSeg(5, TI); int s = 1 + R.Next(2); uint lim = 0x1233; Abs(s, 0x65, lim - (uint)(One(2) ? 0 : s == 1 ? 1 : 3) + 0, R.Next(4), One(2) ? 0x8B : 0x89); break; }   // at / over the limit 1233h
                case 4: if (Ring == 3) G.Db(new[] { 0xFA, 0xF4, 0xFB }[R.Next(3)]); else G.Db(0x0F, 0x0B); break;
                case 5: MovR(1, r, (uint)new[] { RO, DA ^ 3, 0, NP, CSel[0, 0, 0] }[R.Next(5)]); G.Db(0x8E, 0xD0 | r); break;   // a wrong SS
                case 6: FarPtr(Flat ? 2 : 1 + R.Next(2), 0x1234, new[] { DA, 0, 0xFFF8, NP, SSel[0, 0] }[R.Next(5)], One(2) ? 0x9A : 0xEA, One(2) ? 3 : 5); break;   // a wrong CS
                case 7: if (P.Paging && Ring == 0) { MovR(1, r, 0x10); G.Db(0x8E, 0xE8 | r); Abs(1 + R.Next(2), 0x65, Unmapped + (uint)R.Next(0x1000), 0, One(2) ? 0x8B : 0x89); } else G.Db(0x0F, 0x0B); break;   // #PF
                case 8: G.Db(0x30, 0xC9, 0xF6, 0xF1); break;                                                           // xor cl, cl; div cl
                case 9: G.Db(0x2E); P67(1); P66(1); G.Db(0xC7, 0x05); G.D32(Flat && D == 1 ? SegBase[Seg] : 0); G.D16(1); break;     // a write through CS
                case 10: { int s = Flat ? 2 : 1 + R.Next(2); P66(s); G.Db(0x68); Off(s, (uint)new[] { DA, 0, 0xFFF8 }[R.Next(3)]); P66(s); G.Db(0x6A, 0x10); P66(s); G.Db(One(2) ? 0xCB : 0xCF); break; }   // RETF / IRET to a wrong CS
                case 11: if (Ring == 3) { MovR(1, r, (uint)One0(P0, SSel[0, 0], 0x10)); G.Db(0x8E, 0xD8 | r); } else LoadSeg(0, F16TssSel); break;   // DS = DPL 0 from ring 3 | a system descriptor
                default: LoadSeg(0, RO); Abs(1, 0x26, 0x3000, 0, 0xC7); G.D16(7); break;                                     // a write to read-only data
            }
            Land(q); Valid = 0;
        }
        private int One0(params int[] a) => a[R.Next(a.Length)];
        public int F16TssSel;

        public void SetPointers() { MovR(2, 6, 0x2000 + (uint)R.Next(0x6000)); MovR(2, 7, 0x2000 + (uint)R.Next(0x6000)); }
    }

    private static Prog Generate16(int seed)
    {
        var rng = new Random(seed * 1664525 + 1013904223);
        var p = new Prog { Seed = seed, Img = new byte[MemSize], Paging = rng.Next(4) != 0, Dev = false, Strict = rng.Next(3) == 0 };
        var m = p.Img; var x = new G16(p, rng, rng.Next(4) == 0); bool flat = x.Flat;
        void P32(uint a, uint v) { m[a] = (byte)v; m[a + 1] = (byte)(v >> 8); m[a + 2] = (byte)(v >> 16); m[a + 3] = (byte)(v >> 24); }
        void Put(uint a, params int[] b) { for (int i = 0; i < b.Length; i++) m[a + i] = (byte)b[i]; }
        var buf = new byte[0x10000]; rng.NextBytes(buf); Array.Copy(buf, 0, m, Data, buf.Length);
        P32(Pd, Pt | 7); for (uint i = 0; i < 1024; i++) P32(Pt + i * 4, i << 12 | 7); P32(Pt + (Unmapped >> 12) * 4, 0);

        // descriptors: 08 flat code, 10 flat data (both ring 0, always), the rest at random places of the two tables
        Put(Gdt + 8, 0xFF, 0xFF, 0, 0, 0, 0x9B, 0xCF, 0); Put(Gdt + 0x10, 0xFF, 0xFF, 0, 0, 0, 0x93, 0xCF, 0);
        Put(Gdt + 0x18, 0xFF, 0x0F, (int)(F16Ldt & 0xff), (int)(F16Ldt >> 8), 0, 0x82, 0, 0); Put(Gdt + 0x20, 0x67, 0, (int)(F16Tss & 0xff), (int)(F16Tss >> 8), 0, 0x89, 0, 0);
        x.F16TssSel = 0x20; x.SegBase[0] = 0x110000 + (uint)rng.Next(0x200) * (rng.Next(3) == 0 ? 1u : 16u); x.SegBase[1] = 0x130000 + (uint)rng.Next(0x200) * 16;
        for (int s = 0; s < 2; s++) for (int d = 0; d < 2; d++) for (int r = 0; r < 2; r++)
            x.CSel[s, d, r] = flat && d == 1 ? x.Alloc(0, 0xFFFFF, r == 0 ? 0x9B : 0xFB, true, true) : x.Alloc(x.SegBase[s], 0xFFFF, r == 0 ? 0x9B : 0xFB, d == 1, false);
        for (int r = 0; r < 2; r++)
        {
            x.SSel[0, r] = x.Alloc(0x70000, 0xFFFF, r == 0 ? 0x93 : 0xF3, false, false);
            x.SSel[1, r] = flat ? x.Alloc(0, 0xFFFFF, r == 0 ? 0x93 : 0xF3, true, true) : x.Alloc(0x70000, 0xFFFF, r == 0 ? 0x93 : 0xF3, true, false);
        }
        x.DA = x.Alloc(Data, 0x1FFFF, 0xF3, true, false); x.DB = x.Alloc(Data + 0x123 + (uint)rng.Next(0x200), 0x1FFFF, 0xF3, false, false); x.DC = x.Alloc(Data + 0x100, 0x1FFFF, 0xF3, rng.Next(2) == 0, false);
        x.RO = x.Alloc(Data, 0x1FFFF, 0xF1, true, false); x.XD = x.Alloc(Data, 0xFFF, 0xF7, true, false); x.P0 = x.Alloc(Data + 0x40, 0x1FFFF, 0x93, true, false);
        x.NP = x.Alloc(Data, 0xFFFF, 0x73, true, false); x.TI = x.Alloc(Data + 0x800, 0x1233, 0xF3, false, false); x.AccSel.Add(x.DA);
        x.Sk0 = rng.Next(2); uint esp0 = 0xEE00 + (x.Sk0 == 1 && flat ? 0x70000u : 0);
        P32(F16Tss + 4, esp0); P32(F16Tss + 8, (uint)x.SSel[x.Sk0, 0]); P32(F16Tss + 0x64, 0x680000);

        // interrupt gates: every vector to its stub (push n; jmp recover); 20h - 27h, 30h - 33h to counting handlers of either size
        for (uint n = 0; n < 256; n++)
        {
            uint stub = Stubs + (n & 0x7f) * 8; x.PutGate(Idt + n * 8, 0xE, 0, 8, stub, 0);
            if (n < 128) { Put(stub, 0x6A, (int)(n & 0x3f), 0xE9); P32(stub + 3, F16Rec - (stub + 7)); }
        }
        uint h32 = 0x3C00, h16 = x.SegBase[0] + F16H16;   // handlers: 32 bytes each
        for (uint i = 0; i < 12; i++)
        {
            uint n = i < 8 ? 0x20 + i : 0x30 + i - 8, cnt = Cnt + n * 4; bool g16 = !flat && rng.Next(2) == 0; int dpl = i < 8 ? 0 : 3, ty = rng.Next(2);
            Put(h32 + i * 32, 0x1E, 0x50, 0xB8, 0x10, 0, 0, 0, 0x8E, 0xD8, 0xFF, 0x05); P32(h32 + i * 32 + 11, cnt); Put(h32 + i * 32 + 15, 0x58, 0x1F, 0xCF);                                         // push ds; push eax; mov eax, 10h; mov ds, ax; inc dword [cnt]; pop eax; pop ds; iretd
            Put(h16 + i * 32, 0x1E, 0x50, 0xB8, 0x10, 0, 0x8E, 0xD8, 0x67, 0x66, 0xFF, 0x05); P32(h16 + i * 32 + 11, cnt); Put(h16 + i * 32 + 15, 0x58, 0x1F, 0xCF);                                  // the same in 16 bits
            if (g16) x.PutGate(Idt + n * 8, 6 + ty, dpl, x.CSel[0, 0, 0], F16H16 + i * 32, 0); else x.PutGate(Idt + n * 8, 0xE + ty, dpl, 8, h32 + i * 32, 0);
        }

        // the functions, last first
        int nf = 5 + rng.Next(5); x.ProbeOn = rng.Next(2) == 0; x.Rounds = 3 + rng.Next(4); x.F = new Fn16[nf + 1];
        for (int i = 0; i < nf; i++)
        {
            var f = new Fn16 { I = i, D = rng.Next(5) < 3 ? 0 : 1, Ring = rng.Next(2) * 3, Sk = rng.Next(2), Seg = rng.Next(2), Far = rng.Next(4) != 0, Ro = 1 + rng.Next(2) };
            if (flat) f.Ro = f.Far ? 2 : f.D + 1;
            f.Par = rng.Next(5);
            if (f.Far && f.Ring == 0 && rng.Next(3) != 0) { f.Gate = f.Ro == 1 ? 4 : 12; f.Sk = x.Sk0; }
            x.F[i] = f;
        }
        {   // the last one: 16-bit code whose jumps go over the end of the segment, forward (FFxx to 00xx) and back
            int ws = rng.Next(2); var f = x.F[nf] = new Fn16 { I = nf, D = 0, Ring = rng.Next(2) * 3, Sk = rng.Next(2), Seg = ws, Far = true, Ro = flat ? 2 : 1 + rng.Next(2), At = x.SegBase[ws] + 0xFFC0 + (uint)rng.Next(8) };
            var a = new Gen(rng, f.At, p); a.Db(0xB9).D16((uint)(2 + rng.Next(20))); uint top = a.Here; int n = 1 + rng.Next(4); while (n-- > 0) a.Db(new[] { 0x40, 0x43, 0x4A }[rng.Next(3)]);   // mov cx, n; top: inc ax / inc bx / dec dx
            uint to = 0x10 + (uint)rng.Next(0x10); int jk = rng.Next(3);
            if (jk == 0) { a.Db(0xE9); a.D16(to - (a.Here + 2 - x.SegBase[ws])); } else if (jk == 1) { a.Db(0xEB); a.Db((int)(to + 0x10000 - (a.Here + 1 - x.SegBase[ws]))); } else { a.Db(0x09, 0xC9, 0x0F, 0x85); a.D16(to - (a.Here + 2 - x.SegBase[ws])); a.Db(0xF4); }
            a.B.CopyTo(m, (int)f.At); p.Funcs.Add((f.At, a.Here, $"wrap ring{f.Ring} far"));
            var b = new Gen(rng, x.SegBase[ws] + to, p); b.Db(0x01, 0xD8, 0x49, 0x0F, 0x85); b.D16(top - (b.Here + 2)); if (f.Ro == 2) b.Db(0x66); b.Db(0xCB);                     // add ax, bx; dec cx; jnz top (back over offset 0); retf
            b.B.CopyTo(m, (int)b.Org); p.Funcs.Add((b.Org, b.Here, "wrap, second half"));
        }
        foreach (var f in x.F) if (f.Gate != 0) f.GateSel = 0;
        var cur = new uint[] { x.SegBase[0] + 0x1000 + (uint)rng.Next(0x100), x.SegBase[1] + 0x100 + (uint)rng.Next(0x100) };
        void Prologue(bool fl)
        {
            x.P66(2); x.G.Db(0x55); if (x.Sk == 0) { x.P66(2); x.G.Db(0x0F, 0xB7, 0xEC); } else { x.P66(2); x.G.Db(0x89, 0xE5); }   // push ebp; movzx ebp, sp | mov ebp, esp
            x.P66(x.Sk + 1); x.G.Db(0x83, 0xEC, 0x20); x.Frame = true;                                                    // sub (e)sp, 20h
        }
        void Epilogue() { x.P66(x.Sk + 1); x.G.Db(0x89, 0xEC); x.P66(2); x.G.Db(0x5D); x.Frame = false; }                          // mov (e)sp, (e)bp; pop ebp
        for (int i = nf - 1; i >= 0; i--)
        {
            var f = x.F[i]; uint at = cur[f.Seg]; if (rng.Next(4) == 0) at = (at & ~0xfffu) + 0x1000 + 0xF80 + (uint)rng.Next(0x70);   // straddles a page
            f.At = at; var g = new Gen(rng, at, p); x.G = g; x.D = f.D; x.Ring = f.Ring; x.Sk = f.Sk; x.Seg = f.Seg; x.Self = i; x.Valid = 0; x.Conv = false; x.Depth = 0;
            if (f.Gate != 0) f.GateSel = x.AllocGate(f.Gate, 3, x.CSel[f.Seg, f.D, 0], x.Far16(at, f.Seg, f.D), f.Par);
            bool fr = rng.Next(4) != 0; if (fr) Prologue(true); x.SetPointers();
            int items = 4 + rng.Next(16); for (int k = 0; k < items && g.B.Count < 0x900; k++) x.Item();
            if (fr) Epilogue();
            x.P66(f.Ro); if (f.Far) { if (f.Par > 0) { g.Db(0xCA); g.Site(S_RETIMM, g.B.Count); g.D16((uint)(f.Par * f.Ro * 2)); } else g.Db(0xCB); } else if (f.Par > 0) { g.Db(0xC2); g.Site(S_RETIMM, g.B.Count); g.D16((uint)(f.Par * f.Ro * 2)); } else g.Db(0xC3);
            g.B.CopyTo(m, (int)at); cur[f.Seg] = g.Here + 1 + (uint)rng.Next(0x100); p.Funcs.Add((at, g.Here, $"f{i} d{(f.D + 1) * 16} ring{f.Ring} ss{(f.Sk + 1) * 16} frame{f.Ro * 16} {(f.Far ? "far" : "near")} par{f.Par}{(f.Gate != 0 ? " gate" : "")}"));
        }

        // main (ring 0) in segment 0 or 1
        int md = rng.Next(2), ms = rng.Next(2), msk = rng.Next(2), mseg = ms; uint mAt = cur[ms] + 0x40, mEsp = 0xFFF0 + (msk == 1 && flat ? 0x70000u : 0);
        var mg = new Gen(rng, mAt, p); x.G = mg; x.D = md; x.Ring = 0; x.Sk = msk; x.Seg = ms; x.Self = -1; x.Valid = 0; x.Conv = false; x.Depth = 0; x.Frame = false;
        x.Abs(2, 0x36, x.SlotAt(0), 0, 0xC7); mg.D32((uint)x.Rounds); mg.Db(0xFB);   // (sti only here: a 16-bit gate cannot return into the flat start code above 64 KB)
        uint mTop = mg.Here; x.SetPointers(); int mi = 3 + rng.Next(5);
        for (int k = 0; k < mi; k++)
        {
            if (rng.Next(2) == 0) { x.Item(); continue; }
            // to ring 3 by RETF or IRET, some code there, back through a gate
            int d3 = rng.Next(2), k3 = rng.Next(2), ro = flat ? 2 : 1 + rng.Next(2), back = rng.Next(3); bool iret = rng.Next(2) == 0; uint esp3 = 0xF7F0 + (k3 == 1 && flat ? 0x70000u : 0);
            void PushI(uint v, bool sel) { x.P66(ro); mg.Db(0x68); if (sel) mg.Site(S_SEL, mg.B.Count); x.Off(ro, v); }
            PushI((uint)x.SSel[k3, 1], true); PushI(esp3, false); if (iret) PushI((uint)rng.Next(0x1000) & 0xCD5 | 0x202, false); PushI((uint)x.CSel[ms, d3, 1], true);
            x.P66(ro); mg.Db(0x68); int fx = mg.B.Count; x.Off(ro, 0); x.P66(ro); mg.Db(iret ? 0xCF : 0xCB); x.Fix(fx, ro, x.Far16(mg.Here, ms, d3));
            x.D = d3; x.Ring = 3; x.Sk = k3; x.Valid = 0; int n3 = 2 + rng.Next(8); while (n3-- > 0 && mg.B.Count < 0xC00) x.Item();
            int gt = flat || rng.Next(2) == 0 ? 12 : 4;
            uint cont;
            if (back == 0)
            {   // INT 34h + k. (The NOP: when the gate leads to the very next instruction and a batch ends there, il leaves the field IP at the INT, the interpreter at the
                // handler. IP is written again before anything reads it: harmless, but the digest sees it. Without the NOP: generator 1, seed 9.)
                mg.Db(0xCD, 0x34 + k); mg.Db(0x90); cont = mg.Here; x.PutGate(Idt + (0x34u + (uint)k) * 8, gt == 4 ? 7 : 0xF, 3, x.CSel[ms, md, 0], x.Far16(cont, ms, md), 0);
            }
            else
            {
                int gs = x.AllocGate(gt, 3, x.CSel[ms, md, 0], 0, 0); bool jmpOk = false;
                x.P66(flat ? 2 : 1 + rng.Next(2)); int sz = (mg.B.Count > 0 && mg.B[^1] == 0x66 ? 1 - x.D : x.D) + 1; mg.Db(jmpOk ? 0xEA : 0x9A); x.Off(sz, 0); mg.D16((uint)gs); cont = mg.Here;
                uint ga = ((gs & 4) != 0 ? F16Ldt : Gdt) + (uint)(gs & ~7); x.PutGate(ga, gt, 3, x.CSel[ms, md, 0], x.Far16(cont, ms, md), 0);
            }
            x.D = md; x.Ring = 0; x.Sk = msk; x.Valid = 0;
            x.MovR(1, 0, (uint)x.SSel[msk, 0]); mg.Db(0x8E, 0xD0); x.MovR(2, 4, mEsp); x.SetPointers();
        }
        uint mEnd = mg.Here; mg.Db(0xFB);
        x.Abs(2, 0x36, x.SlotAt(0), 1, 0xFF); { int s = flat && md == 1 ? 2 : 1 + rng.Next(2); x.P66(s); mg.Db(0x0F, 0x85); x.Off(s, mTop - (mg.Here + (s == 1 ? 2u : 4u))); }
        mg.Db(0xFA); x.P66(2); mg.Db(0xEA); int hAt = mg.B.Count; mg.D32(0); mg.D16(8);

        // the flat start code, the recovery (a fault: count it, main's stack and segments again, main's end of round) and the end
        var z = new Gen(rng, Code, p);
        z.Db(0x0F, 0x01, 0x15).D32(Sys).Db(0x0F, 0x01, 0x1D).D32(Sys + 8);
        if (p.Paging) z.Db(0xB8).D32(Pd).Db(0x0F, 0x22, 0xD8, 0x0F, 0x20, 0xC0, 0x0D).D32(0x80010000).Db(0x0F, 0x22, 0xC0, 0xEB, 0x00);
        z.Db(0xEA).D32(z.Here + 6).D16(8); z.Db(0xB8).D32(0x18).Db(0x0F, 0x00, 0xD0, 0xB8).D32(0x20).Db(0x0F, 0x00, 0xD8);           // jmp 08:next; lldt; ltr
        void Enter(Gen g, uint to, uint fl)
        {
            g.Db(0xB8).D32((uint)x.DA).Db(0x8E, 0xD8, 0x31, 0xC9, 0x8E, 0xC1, 0x8E, 0xE1, 0x8E, 0xE9, 0xB8).D32((uint)x.SSel[msk, 0]).Db(0x8E, 0xD0, 0xBC).D32(mEsp).Db(0xBD).D32(mEsp - 0x100);   // ds; es = fs = gs = 0; ss:esp, ebp in the stack
            g.Db(0x68).D32(fl).Db(0x9D, 0xEA).D32(to - x.CodeBase(ms, md)).D16((uint)x.CSel[ms, md, 0]);
        }
        for (int r = 0; r < 4; r++) z.Db(0xB8 | r).D32((uint)rng.NextInt64(0x100000000));
        Enter(z, mAt, 2); p.MainHlt = z.Here; z.Db(0xF4, 0xEB, 0xFD); z.B.CopyTo(m, (int)Code); p.Funcs.Add((Code, z.Here, "start"));
        var rec = new Gen(rng, F16Rec, p); rec.Db(0x58, 0xB9).D32(0x10).Db(0x8E, 0xD9, 0xFF, 0x04, 0x85).D32(Cnt); Enter(rec, mEnd, 2); rec.B.CopyTo(m, (int)F16Rec);   // pop eax; mov ds, 10h; inc dword [Cnt + eax * 4]
        x.Fix(hAt, 2, p.MainHlt); mg.B.CopyTo(m, (int)mAt); p.Funcs.Add((mAt, mg.Here, $"main d{(md + 1) * 16} ss{(msk + 1) * 16}{(flat ? " FLAT" : "")}"));
        if (cur[0] - x.SegBase[0] > 0xF000 || cur[1] - x.SegBase[1] > 0xF000 || mg.Here - x.SegBase[ms] > 0xFF00 || rec.Here > 0x3C00 || x.GdtEnd > 0x400) throw new InvalidOperationException("F16 program too long");
        P32(Sys, (uint)x.GdtEnd - 1 | Gdt << 16); P32(Sys + 4, Gdt >> 16); P32(Sys + 8, 0x7ff | Idt << 16); P32(Sys + 12, Idt >> 16);
        _ = mseg;

        var bl = new List<int>(); var il = new List<bool>(); int sum = 0;
        while (sum < 40000)
        {
            int k = rng.Next(10), n = k == 0 ? 1 : k == 1 ? 2 + rng.Next(4) : k < 4 ? 6 + rng.Next(35) : k < 7 ? 41 + rng.Next(260) : 301 + rng.Next(1700);
            bl.Add(n); il.Add(rng.Next(4) == 0); sum += n;
        }
        p.Batch = bl.ToArray(); p.Irq = il.ToArray();
        return p;
    }

    /// <summary>--x86armfuzz --f16reach [--first S] [--seeds N]: what the programs of X86_ARMFUZZ_F16 really do, measured on the interpreter one instruction at a time
    /// (one pass, no interrupts lost). Exit 1 when a kind of event the template is for is missing, or, with X86_ARMFUZZ_F16=2, when any fault was taken.</summary>
    private static int F16Reach(string[] args)
    {
        int first = int.Parse(Arg(args, "--first") ?? "1"), seeds = int.Parse(Arg(args, "--seeds") ?? "300"); var c = new SortedDictionary<string, long>(StringComparer.Ordinal); var ends = new SortedDictionary<string, int>();
        void N(string k) { c.TryGetValue(k, out long v); c[k] = v + 1; }
        var rig = new Rig { Arm = "interp" }; var faults = new long[64]; int faulty = 0; var fl = new List<string>();
        for (int s = first; s < first + seeds; s++)
        {
            var p = Generate16(s); rig.Fresh(false, p.Strict); var cpu = rig.Cpu; Buffer.BlockCopy(p.Img, 0, cpu.Mem, 0, MemSize); rig.Bus.Reset(); cpu.ResetPm(Code); cpu.Cycle = 0; cpu.ArmResetModel(); string end = "cap"; int left = 0, b = 0;
            var hist = new Queue<string>(); int fAt = 0;
            try
            {
                for (int i = 0; i < 60000; i++)
                {
                    if (left == 0) { left = p.Batch[b % p.Batch.Length]; if (p.Irq[b % p.Batch.Length]) cpu.RaiseIrq(); b++; }
                    left--;
                    bool c16 = cpu.Code16; int cpl = cpu.Cpl; uint ssm = cpu.SpMask, lin = cpu.SegBase[1] + cpu.NextIp; uint q = lin & (MemSize - 1); int op = -1, nx = 0; bool p66 = false, p67 = false;
                    for (int k = 0; k < 6; k++) { int o = cpu.Mem[q + k]; if (o == 0x66) p66 = true; else if (o == 0x67) p67 = true; else if (o is not (0x26 or 0x2E or 0x36 or 0x64 or 0x65 or 0xF2 or 0xF3)) { op = o; nx = cpu.Mem[q + k + 1]; break; } }
                    uint es = cpu.SegSel[0], fs = cpu.SegSel[4], gs = cpu.SegSel[5]; ulong acc = 0; for (uint a = Gdt + 0x2D; a < Gdt + 0x200; a += 8) acc += cpu.Mem[a] & 1u; for (uint a = F16Ldt + 0xD; a < F16Ldt + 0x200; a += 8) acc += cpu.Mem[a] & 1u;
                    cpu.Step(1);
                    if (cpu.Halt) { end = cpu.NextIp == p.MainHlt + 1 ? "done" : $"hlt@{cpu.NextIp:X}"; break; }
                    string cs = c16 ? "16" : "32"; N($"code{cs} ring{cpl} ss{(ssm == 0xffff ? 16 : 32)}"); if (p66) N($"prefix 66 in {cs}-bit code"); if (p67) N($"prefix 67 in {cs}-bit code");
                    string to = $"{cs}->{(cpu.Code16 ? 16 : 32)} ring {cpl}->{cpu.Cpl}{(p66 ? " (66)" : "")}"; bool ff = op == 0xFF && (nx >> 3 & 7) is 3 or 5;
                    bool stub = cpu.SegBase[1] == 0 && cpu.NextIp >= Stubs && cpu.NextIp < Stubs + 0x400;
                    if (stub) { uint v = (cpu.NextIp - Stubs) / 8 & 63; faults[v]++; if (fAt++ < 1) { faulty++; if (fl.Count < 12) fl.Add($"seed {s} vector {v} at {lin:X} op {op:X2} {nx:X2} err {cpu.Excerr:X} ({p.Funcs.Where(f => lin >= f.at && lin < f.end).Select(f => f.name).FirstOrDefault() ?? "?"}) after {string.Join(" ", hist.TakeLast(int.Parse(Arg(args, "--hist") ?? "3")))}"); } }
                    else if (op == 0x9A || ff && (nx >> 3 & 7) == 3) N("CALL far " + to); else if (op is 0xCA or 0xCB) N("RETF " + to); else if (op == 0xCF) N("IRET " + to); else if (op == 0xEA) N("JMP far " + to); else if (op == 0xCD) N("INT " + to);
                    else if (cpu.Code16 != c16 || cpu.Cpl != cpl) N("interrupt " + to);
                    if (op is 0xE9 or 0xEB or 0x0F && c16 && !stub && Math.Abs((int)(cpu.NextIp - (lin - cpu.SegBase[1]))) > 0xF000 && cpu.SegBase[1] != 0) N("16-bit jump over the 64 KB wrap");
                    if (cpu.SpMask != ssm) N($"stack {(ssm == 0xffff ? "16->32" : "32->16")} by {(op == 0x8E ? "MOV SS" : op == 0x0F && nx == 0xB2 ? "LSS" : "a transfer")}");
                    if ((op == 0x8E || op is 0x07 or 0x1F or 0xC4 or 0xC5 || op == 0x0F && nx is 0xA1 or 0xA9 or 0xB4 or 0xB5) && !stub) N($"segment load in {cs}-bit code");
                    if (!stub && (es != 0 && cpu.SegSel[0] < 4 || fs != 0 && cpu.SegSel[4] < 4 || gs != 0 && cpu.SegSel[5] < 4)) N(cpu.Cpl > cpl ? "DPL 0 segment nulled by a return to ring 3" : "null selector loaded");
                    ulong ac2 = 0; for (uint a = Gdt + 0x2D; a < Gdt + 0x200; a += 8) ac2 += cpu.Mem[a] & 1u; for (uint a = F16Ldt + 0xD; a < F16Ldt + 0x200; a += 8) ac2 += cpu.Mem[a] & 1u; if (ac2 > acc) N("accessed bit set by a load"); if (ac2 < acc) N("accessed bit cleared by the program");
                    if (op != 0) hist.Enqueue($"{lin:X}:{op:X2}{nx:X2}{(c16 ? "w" : "d")}{cpl}"); if (hist.Count > 40) hist.Dequeue();
                }
            }
            catch (I386AbortException e) { end = "abort " + e.Message; }
            ends.TryGetValue(end, out int en); ends[end] = en + 1;
        }
        foreach (var (k, v) in c) Console.WriteLine($"  {v,9}  {k}");
        Console.WriteLine($"x86armfuzz f16reach: {seeds} programs from {first}, F16 generator {F16Version}; ends: {string.Join(", ", ends.OrderByDescending(e => e.Value).Take(8).Select(e => $"{e.Key} {e.Value}"))}; faults by vector: {string.Join(" ", faults.Select((v, i) => (v, i)).Where(t => t.v > 0).Select(t => $"{t.i}:{t.v}"))} in {faulty} programs");
        foreach (var l in fl) Console.WriteLine("  first fault: " + l);
        string[] want = { "CALL far 16->32 ring 0->0", "CALL far 32->16 ring 0->0", "CALL far 16->32 ring 3->3", "CALL far 32->16 ring 3->3", "CALL far 16->16 ring 3->0", "CALL far 16->32 ring 3->0", "CALL far 32->16 ring 3->0", "CALL far 32->32 ring 3->0", "RETF 16->16 ring 0->3", "RETF 16->32 ring 0->3",
            "RETF 32->16 ring 0->3", "RETF 32->32 ring 0->3", "IRET 16->16 ring 0->3", "IRET 16->32 ring 0->3", "IRET 32->16 ring 0->3", "IRET 32->32 ring 0->3", "RETF 16->32 ring 0->0", "RETF 32->16 ring 0->0", "JMP far 16->32", "JMP far 32->16", "INT 16->32 ring 3->0", "INT 16->16 ring 3->0", "stack 16->32 by MOV SS", "stack 32->16 by MOV SS", "stack 16->32 by LSS", "stack 32->16 by LSS",
            "stack 16->32 by a transfer", "stack 32->16 by a transfer", "null selector loaded", "DPL 0 segment nulled", "accessed bit set", "accessed bit cleared", "prefix 66 in 16", "prefix 66 in 32", "prefix 67 in 16", "prefix 67 in 32", "code16 ring3 ss32", "code32 ring3 ss16", "code16 ring0 ss32", "code32 ring0 ss16", "16-bit jump over" };
        var miss = want.Where(k => !c.Any(e => e.Key.StartsWith(k))).ToList(); bool bad = miss.Count > 0 || F16On == 2 && faulty > 0 || ends.Any(e => e.Key != "done" && e.Key != "cap");
        Console.WriteLine(miss.Count > 0 ? "NOT REACHED: " + string.Join(" | ", miss) : $"all {want.Length} wanted events reached"); return bad ? 1 : 0;
    }
}
