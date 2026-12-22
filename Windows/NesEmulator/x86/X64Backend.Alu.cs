// x64 megasprint: lane ALU's file (stubs and worked examples by lane core, 2026-12-21). Owner from now on: lane Alu.
// THE CONTRACT is at the top of X64Backend.Core.cs: read it first. The reference for every form is the interpreter (I386.Exec.cs:
// Alu, AluEGCore, IncDecReg ...); the IL emitter's cases (I386.Jit.cs, `case DK_xxx`) show what the fields of a DEntry mean per Kind.
//
// HANDLER SIGNATURE:  private static bool EmitXxx(Ctx c)   registered in RegisterAlu with Register(DK_XXX, EmitXxx).
//
// THIS LANE'S KINDS (DEntry.Kind; * = has a worked example below that runs natively today):
//   DK_MOVEG  (1)  * MOV E, G   88 / 89          Reg = source register, Rm / memory = destination
//   DK_MOVGE  (2)  * MOV G, E   8A / 8B          Reg = destination
//   DK_ALUEG  (3)  * ALU E, G   00..39 (Op = 0..7: ADD OR ADC SBB AND SUB XOR CMP)   * all but ADC / SBB
//   DK_ALUGE  (4)  * ALU G, E
//   DK_ALUAI  (5)  * ALU eAX, imm
//   DK_GRP1   (6)  * ALU E, imm (80 / 81 / 83; the operation is Reg, the immediate Imm)
//   DK_TESTEG (8)  * TEST E, G
//   DK_G3TEST (9)  * TEST E, imm (F6 / F7 /0, /1)
//   DK_MOVEI  (11)   MOV E, imm
//   DK_LEA    (12) * LEA G, M
//   DK_MOVRI  (13) * MOV r, imm (Op = the register; Live: the immediate is read from guest RAM at run time)
//   DK_INC    (14)   INC r16 / r32 (Op = the register)     c.LoadCF: these keep CF
//   DK_DEC    (15)   DEC r16 / r32
//   DK_MOVX   (23)   MOVZX / MOVSX
//   DK_CBW    (24)   CBW / CWDE / CWD / CDQ
//   DK_SETCC  (25)   SETcc E                               c.Cond
//   DK_XCHG   (35)   XCHG
//   DK_CMOV   (39)   CMOVcc G, E                           c.Cond
// A form of a Kind that the handler does not do: `return c.Interp();` (counted). Bits = e.Bits (8 / 16 / 32).
//
// The worked examples are written for clarity, not speed: operands go through T0 / T1 and the whole flag record is stored. Faster
// forms (the host operation straight on the guest's host register, immediates folded, the record stored from the operands) are this
// lane's work; what must stay is the result: registers, memory and the lazy-flag record exactly as the interpreter's Alu leaves them.

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    private sealed unsafe partial class X64Backend
    {
        partial void RegisterAlu()
        {
            Register(DK_MOVRI, EmitMovRI);
            Register(DK_MOVEG, EmitMovEG);
            Register(DK_MOVGE, EmitMovGE);
            Register(DK_LEA, EmitLea);
            Register(DK_ALUEG, EmitAlu); Register(DK_ALUGE, EmitAlu); Register(DK_ALUAI, EmitAlu); Register(DK_GRP1, EmitAlu);
            Register(DK_TESTEG, EmitAlu); Register(DK_G3TEST, EmitAlu);
        }

        /// <summary>MOV r, imm (B0+r / B8+r). No memory, no flags, cannot fail.</summary>
        private static bool EmitMovRI(Ctx c)
        {
            var e = c.E; var a = c.A; int r = e.Op;
            if (e.Live)
            {   // (live immediate, I386.Jit.cs JitLiveImm: the 4 bytes are read from guest RAM when the instruction runs, as the interpreter fetches them)
                a.MovRM(4, Ctx.G(r), new X64M(X64Map.Mem, checked((int)(c.Pa + e.Len - 4))));
                return true;
            }
            if (e.Bits == 32) a.MovRI(4, Ctx.G(r), e.Imm);
            else if (e.Bits == 16) a.MovRI(2, Ctx.G(r), (ushort)e.Imm);
            else { a.Byte(0xB0 | r & 7); a.Byte((int)e.Imm); }   // mov r8, imm8 with the guest's own register number (4..7 = AH CH DH BH)
            return true;
        }

        /// <summary>MOV E, G. Register form: one host mov. Memory form: A STORE through the shared service (contract 4).</summary>
        private static bool EmitMovEG(Ctx c)
        {
            var e = c.E; var a = c.A; int sz = e.Bits / 8;
            if (!c.Mem)
            {
                if (sz == 1) a.RRb(0x88, e.Reg, e.Rm); else a.MovRR(sz, Ctx.G(e.Rm), Ctx.G(e.Reg));
                return true;
            }
            X64R src = Ctx.G(e.Reg);
            if (sz == 1 && e.Reg >= 4) { c.LoadG(8, Ctx.T0, e.Reg); src = Ctx.T0; }   // AH..BH cannot be in an instruction with a REX prefix: through T0 (T0 lives across MemOperand)
            if (!c.MemOperand(sz, true, out var m)) return c.Interp(c.MemWhy);         // the guards; nothing was written before them
            a.MovMR(sz, m, src);
            return true;
        }

        /// <summary>MOV G, E. Memory form: A LOAD through the shared service.</summary>
        private static bool EmitMovGE(Ctx c)
        {
            var e = c.E; var a = c.A; int sz = e.Bits / 8;
            if (!c.Mem)
            {
                if (sz == 1) a.RRb(0x8A, e.Reg, e.Rm); else a.MovRR(sz, Ctx.G(e.Reg), Ctx.G(e.Rm));
                return true;
            }
            if (!c.MemOperand(sz, false, out var m)) return c.Interp(c.MemWhy);
            if (sz == 1 && e.Reg >= 4) { a.MovzxRM(4, Ctx.T0, 1, m); c.StoreG(8, e.Reg, Ctx.T0); }
            else a.MovRM(sz, Ctx.G(e.Reg), m);
            return true;
        }

        /// <summary>LEA G, M: the effective address (no segment, no memory access, no flags).</summary>
        private static bool EmitLea(Ctx c)
        {
            var e = c.E;
            if (e.Mod == 3) return c.Interp();
            c.Ea(Ctx.T0);
            c.StoreG(e.O16 ? 16 : 32, e.Reg, Ctx.T0);
            return true;
        }

        /// <summary>
        /// ADD / OR / AND / SUB / XOR / CMP / TEST in every operand form (E,G / G,E / eAX,imm / E,imm), 8 / 16 / 32 bits, registers and
        /// memory. The interpreter's Alu(op, bits, a, b): ADD / SUB / CMP store CcSrc1 = Sext(a), CcSrc2 = Sext(b), CcDst = Sext(result),
        /// CcOp, CcMask = ALL; the logic operations store CcDst, CcOp and CcMask = LOGIC only. CMP / TEST then fold a taken JZ / JNZ.
        /// ADC / SBB need the carry (c.LoadCF) and the interpreter's ADC-or-ADD record: not in this example -> interpreted.
        /// </summary>
        private static bool EmitAlu(Ctx c)
        {
            var e = c.E; var a = c.A; int bits = e.Bits, sz = bits / 8;
            int op = e.Kind switch { DK_GRP1 => e.Reg, DK_TESTEG or DK_G3TEST => 8, _ => e.Op };   // 8 = TEST (AND without the result)
            if (op is 2 or 3) return c.Interp();
            bool mem = e.Kind != DK_ALUAI && c.Mem;
            bool toE = e.Kind is DK_ALUEG or DK_GRP1 && op < 7;                                     // the result goes to E
            X64M m = default;
            // 1. the guards: the memory operand (for writing when the result goes to it)
            if (mem && !c.MemOperand(sz, toE, out m)) return c.Interp(c.MemWhy);
            // 2. a -> T0, b -> T1 (zero-extended; LoadG knows the high-byte registers)
            void LoadE(X64R t) { if (!mem) c.LoadG(bits, t, e.Rm); else if (sz == 4) a.MovRM(4, t, m); else a.MovzxRM(4, t, sz, m); }
            switch (e.Kind)
            {
                case DK_ALUEG or DK_TESTEG: LoadE(Ctx.T0); c.LoadG(bits, Ctx.T1, e.Reg); break;
                case DK_GRP1 or DK_G3TEST: LoadE(Ctx.T0); a.MovRI(4, Ctx.T1, e.Imm); break;
                case DK_ALUGE: c.LoadG(bits, Ctx.T0, e.Reg); LoadE(Ctx.T1); break;
                default: c.LoadG(bits, Ctx.T0, 0); a.MovRI(4, Ctx.T1, e.Imm); break;               // DK_ALUAI
            }
            // 3. the record and the result (T0)
            switch (op)
            {
                case 0: c.FlagSrc1(bits, Ctx.T0); c.FlagSrc2(bits, Ctx.T1); a.AluRR(X64Alu.Add, 4, Ctx.T0, Ctx.T1); c.FlagDst(bits, Ctx.T0); c.FlagOp(Cc.ADD, ALL, bits); break;
                case 5 or 7: c.FlagSrc1(bits, Ctx.T0); c.FlagSrc2(bits, Ctx.T1); a.AluRR(X64Alu.Sub, 4, Ctx.T0, Ctx.T1); c.FlagDst(bits, Ctx.T0); c.FlagOp(Cc.SUB, ALL, bits); break;
                case 1: a.AluRR(X64Alu.Or, 4, Ctx.T0, Ctx.T1); c.FlagDst(bits, Ctx.T0); c.FlagOp(Cc.OR, LOGIC, bits); break;
                case 6: a.AluRR(X64Alu.Xor, 4, Ctx.T0, Ctx.T1); c.FlagDst(bits, Ctx.T0); c.FlagOp(Cc.XOR, LOGIC, bits); break;
                default: a.AluRR(X64Alu.And, 4, Ctx.T0, Ctx.T1); c.FlagDst(bits, Ctx.T0); c.FlagOp(Cc.AND, LOGIC, bits); break;   // AND, TEST
            }
            // 4. the destination, or the fold
            if (op >= 7) { c.Fold(); return true; }
            if (e.Kind == DK_ALUGE) c.StoreG(bits, e.Reg, Ctx.T0);
            else if (e.Kind == DK_ALUAI) c.StoreG(bits, 0, Ctx.T0);
            else if (mem) a.MovMR(sz, m, Ctx.T0);
            else c.StoreG(bits, e.Rm, Ctx.T0);
            return true;
        }
    }
}
