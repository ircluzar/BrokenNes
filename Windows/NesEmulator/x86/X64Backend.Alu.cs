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
            Register(DK_INC, EmitIncDec); Register(DK_DEC, EmitIncDec);
            Register(DK_MOVX, EmitMovx);
            Register(DK_MOVEI, EmitMovEI);
            Register(DK_CBW, EmitCbw);
            Register(DK_SETCC, EmitSetcc);
            Register(DK_CMOV, EmitCmov);
            Register(DK_XCHG, EmitXchg);
            if (AluGrp5) Register(DK_GRP5, EmitGrp5IncDecOnly);
        }

        // ------------------------------------------------------------------------------------------------ lane Alu's switches
        /// <summary>X86_X64ALUMUT=name[,name]: PLANTED MUTANTS of this lane's handlers (default: none). Each name makes one family emit a
        /// near miss (inc as dec, a dropped carry ...): a proof that the fuzzer sees that family. Never set outside a mutant run; said on stderr.</summary>
        private static readonly HashSet<string>? AluMut = ParseAluMut(Environment.GetEnvironmentVariable("X86_X64ALUMUT"));
        private static HashSet<string>? ParseAluMut(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var h = new HashSet<string>(s.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
            Console.Error.WriteLine($"x86 x64 backend: X86_X64ALUMUT=\"{s}\": lane Alu emits PLANTED MUTANTS for these families (results are WRONG on purpose)");
            return h;
        }
        private static bool AMut(string name) => AluMut != null && AluMut.Contains(name);
        /// <summary>X86_X64ALUGRP5=1 (bring-up only, default off): this lane registers DK_GRP5 itself, INC / DEC E native through
        /// EmitIncDecE and every other /n interpreted. For proving EmitIncDecE until lane Flow's GRP5 handler calls it; with the switch
        /// on AND a Flow handler for DK_GRP5 the backend refuses to start (two emitters), so it is never silently one or the other.</summary>
        private static readonly bool AluGrp5 = Environment.GetEnvironmentVariable("X86_X64ALUGRP5") == "1";
        private static bool EmitGrp5IncDecOnly(Ctx c) => c.E.Reg <= 1 ? EmitIncDecE(c) : c.Interp(X64Why.NoEmitter);

        private const uint IncMask = PF | AF | ZF | SF | OF;

        // ------------------------------------------------------------------------------------------------ the carry
        /// <summary>
        /// The lazy part of GetCF() at run time, for a record the core does not know: dst (not T2) = CF, 0 or 1, when CcMask has CF.
        /// SUB / SBB / ADD / ADC from the operands, NEG from CcDst, SHL / SHR / SAR from CcDst2, the logic operations and BSF / BSR 0;
        /// IMUL / MUL / SHLD / SHRD: the guard fails (X64Why.Flags: the interpreter runs the instruction). Ends by falling through
        /// with dst complete. Clobbers T2 and the host flags.
        /// </summary>
        private static void AluLazyCF(Ctx c, X64R dst)
        {
            var a = c.A; X64R t2 = Ctx.T2;
            X64M op = St(HotState.OfsCcOp), d = St(HotState.OfsCcDst), d2 = St(HotState.OfsCcDst2), s1 = St(HotState.OfsCcSrc1), s2 = St(HotState.OfsCcSrc2);
            int n1 = a.NewLabel(), n2 = a.NewLabel(), n3 = a.NewLabel(), n4 = a.NewLabel(), n5 = a.NewLabel(), ext = a.NewLabel(), done = a.NewLabel();
            a.MovRM(4, t2, op);
            a.AluRI(X64Alu.Cmp, 4, t2, (int)Cc.SUB); a.Jcc(X64Cc.NE, n1, true);
            a.MovRM(4, t2, s1); a.AluRM(X64Alu.Cmp, 4, t2, s2); a.SetccR(X64Cc.B, dst); a.Jmp(ext);                 // SUB: Src1 < Src2
            a.Bind(n1);
            a.AluRI(X64Alu.Cmp, 4, t2, (int)Cc.ADD); a.Jcc(X64Cc.NE, n2, true);
            a.MovRM(4, t2, d); a.AluRM(X64Alu.Cmp, 4, t2, s2); a.SetccR(X64Cc.B, dst); a.Jmp(ext);                  // ADD: Dst < Src2
            a.Bind(n2);
            a.AluRI(X64Alu.Cmp, 4, t2, (int)Cc.BSF); a.Jcc(X64Cc.B, n3, true);
            a.AluRR(X64Alu.Xor, 4, dst, dst); a.Jmp(done);                                                          // BSF BSR AND OR XOR: 0
            a.Bind(n3);
            a.AluRI(X64Alu.Cmp, 4, t2, (int)Cc.SBB); a.Jcc(X64Cc.NE, n4, true);
            a.MovRM(4, t2, s1); a.AluRM(X64Alu.Cmp, 4, t2, s2); a.SetccR(X64Cc.BE, dst); a.Jmp(ext);                // SBB: Src1 <= Src2
            a.Bind(n4);
            a.AluRI(X64Alu.Cmp, 4, t2, (int)Cc.ADC); a.Jcc(X64Cc.NE, n5, true);
            a.MovRM(4, t2, d); a.AluRM(X64Alu.Cmp, 4, t2, s2); a.SetccR(X64Cc.BE, dst); a.Jmp(ext);                 // ADC: Dst <= Src2
            a.Bind(n5);
            int n6 = a.NewLabel();
            a.AluRI(X64Alu.Sub, 4, t2, (int)Cc.NEG8); a.AluRI(X64Alu.Cmp, 4, t2, 2); a.Jcc(X64Cc.A, n6, true);
            a.AluMI(X64Alu.Cmp, 4, d, 0); a.SetccR(X64Cc.NE, dst); a.Jmp(ext);                                      // NEG: Dst != 0
            a.Bind(n6);
            a.AluRI(X64Alu.Sub, 4, t2, (int)Cc.SAR - (int)Cc.NEG8); a.AluRI(X64Alu.Cmp, 4, t2, 2);                  // SAR SHL SHR: Dst2 & 1
            c.GuardJcc(X64Cc.A, X64Why.Flags);                                                                      // IMUL MUL SHLD SHRD (INC / DEC never have CF lazy)
            a.MovRM(4, dst, d2); a.AluRI(X64Alu.And, 4, dst, 1); a.Jmp(done);
            a.Bind(ext);
            a.MovzxRR(4, dst, 1, dst);
            a.Bind(done);
        }

        /// <summary>dst (T0 or T1) = the guest's CF, 0 or 1, as GetCF(). A guard: before the first guest-visible write. The core's own
        /// c.LoadCF when it knows the producer (it then also protects the entries in between); else at run time, with more producers
        /// than c.LoadCF knows (ADC / SBB chains, NEG, the shifts). Clobbers T2 and the host flags.</summary>
        private static void AluLoadCF(Ctx c, X64R dst)
        {
            if (dst == Ctx.T2) throw new ArgumentException("x64 alu: the carry's register is not T2");
            if (!CondDyn && c.Known != Ctx.Kn.None) { c.LoadCF(dst); return; }
            var a = c.A; int lazy = a.NewLabel(), done = a.NewLabel();
            a.TestMI(4, St(HotState.OfsCcMask), (int)CF); a.Jcc(X64Cc.NE, lazy, true);
            a.MovRM(4, dst, St(HotState.OfsFlags)); a.AluRI(X64Alu.And, 4, dst, 1); a.Jmp(done);
            a.Bind(lazy);
            AluLazyCF(c, dst);
            a.Bind(done);
        }

        /// <summary>What INC / DEC do to the carry (IncDec: cf = GetCF(); Flags = SetBit(Flags, cf, CF), the mask then drops CF): CF is
        /// made concrete in Flags when it is lazy; when it is not, Flags already holds it. A guard: before the first guest-visible
        /// write. Clobbers T0, T2 and the host flags.</summary>
        private static void AluCarryToFlags(Ctx c)
        {
            var a = c.A; X64M fl = St(HotState.OfsFlags);
            if (!CondDyn && c.Known != Ctx.Kn.None)
            {
                if (c.Known == Ctx.Kn.Logic && !AMut("cf")) { c.LoadCF(Ctx.T0); a.AluMI(X64Alu.And, 4, fl, unchecked((int)~CF)); return; }   // (LoadCF: the core must know its knowledge was used)
                c.LoadCF(Ctx.T0);
                a.AluMI(X64Alu.And, 4, fl, unchecked((int)~CF)); if (!AMut("cf")) a.AluMR(X64Alu.Or, 4, fl, Ctx.T0);
                return;
            }
            int skip = a.NewLabel();
            a.TestMI(4, St(HotState.OfsCcMask), (int)CF); a.Jcc(X64Cc.E, skip);
            AluLazyCF(c, Ctx.T0);
            a.AluMI(X64Alu.And, 4, fl, unchecked((int)~CF)); if (!AMut("cf")) a.AluMR(X64Alu.Or, 4, fl, Ctx.T0);
            a.Bind(skip);
        }

        // ------------------------------------------------------------------------------------------------ INC / DEC
        /// <summary>INC / DEC r16 / r32 (40+r / 48+r). IncDecReg: CF kept (concrete), CcDst = Sext(x +- 1), CcOp = INC16 / INC32 /
        /// DEC16 / DEC32, CcMask = PF AF ZF SF OF. No memory; the only guard is the carry's.</summary>
        private static bool EmitIncDec(Ctx c)
        {
            var e = c.E; var a = c.A; int bits = e.O16 ? 16 : 32; bool dec = e.Kind == DK_DEC; var r = Ctx.G(e.Op);
            AluCarryToFlags(c);
            if (dec ^ AMut("incdec")) a.DecR(bits / 8, r); else a.IncR(bits / 8, r);
            c.FlagDst(bits, r);
            c.FlagOp(dec ? (bits == 16 ? Cc.DEC16 : Cc.DEC32) : (bits == 16 ? Cc.INC16 : Cc.INC32), IncMask, bits);
            return true;
        }

        /// <summary>
        /// INC / DEC E (FE /0 /1, FF /0 /1: DK_GRP5 with Reg 0 or 1), 8 / 16 / 32 bits, a register or memory. The interpreter's
        /// IncDec(bits, dec) after TranslateE(bits, 3). DK_GRP5 is lane Flow's Kind: its handler calls this for Reg &lt;= 1
        /// (`if (c.E.Reg &lt;= 1) return EmitIncDecE(c);`); returns what a handler returns.
        /// </summary>
        internal static bool EmitIncDecE(Ctx c)
        {
            var e = c.E; var a = c.A; int bits = e.Bits, sz = bits / 8; bool dec = e.Reg == 1;
            if (e.Reg > 1) return c.Interp();
            Cc op = dec ? (bits == 8 ? Cc.DEC8 : bits == 16 ? Cc.DEC16 : Cc.DEC32) : (bits == 8 ? Cc.INC8 : bits == 16 ? Cc.INC16 : Cc.INC32);
            bool down = dec ^ AMut("incdec");
            if (c.Mem)
            {
                if (!c.MemOperand(sz, true, out var m)) return c.Interp(c.MemWhy);
                AluCarryToFlags(c);
                if (sz == 4) a.MovRM(4, Ctx.T1, m); else a.MovzxRM(4, Ctx.T1, sz, m);
                if (down) a.DecR(4, Ctx.T1); else a.IncR(4, Ctx.T1);
                a.MovMR(sz, m, Ctx.T1);
                c.FlagDst(bits, Ctx.T1);
            }
            else
            {
                AluCarryToFlags(c);
                if (sz == 1 && e.Rm >= 4)
                {
                    c.LoadG(8, Ctx.T1, e.Rm);
                    if (down) a.DecR(4, Ctx.T1); else a.IncR(4, Ctx.T1);
                    c.StoreG(8, e.Rm, Ctx.T1);
                    c.FlagDst(8, Ctx.T1);
                }
                else
                {
                    if (down) a.DecR(sz, Ctx.G(e.Rm)); else a.IncR(sz, Ctx.G(e.Rm));
                    c.FlagDst(bits, Ctx.G(e.Rm));
                }
            }
            c.FlagOp(op, IncMask, bits);
            return true;
        }

        // ------------------------------------------------------------------------------------------------ MOVZX / MOVSX, MOV E, imm, CBW
        /// <summary>MOVZX / MOVSX G, E (0F B6 / B7 / BE / BF): Bits = the SOURCE's width, Op 1 = sign-extend; the destination is the
        /// operand-size register (16-bit: the rest of it stays, as SReg). No flags.</summary>
        private static bool EmitMovx(Ctx c)
        {
            var e = c.E; var a = c.A; int ss = e.Bits / 8, ds = e.O16 ? 2 : 4; bool sx = e.Op == 1 ^ AMut("movx");
            var d = Ctx.G(e.Reg);
            if (c.Mem)
            {
                if (!c.MemOperand(ss, false, out var m)) return c.Interp(c.MemWhy);
                if (sx) a.MovsxRM(ds, d, ss, m); else a.MovzxRM(ds, d, ss, m);
                return true;
            }
            if (ss == 1 && e.Rm >= 4)
            {   // AH CH DH BH as the source: the host's own form without a REX prefix, unless the destination is ESP (r15)
                if (e.Reg == 4)
                {
                    c.LoadG(8, Ctx.T0, e.Rm);
                    if (sx) a.MovsxRR(4, Ctx.T0, 1, Ctx.T0);
                    c.StoreG(ds * 8, e.Reg, Ctx.T0);
                }
                else { if (ds == 2) a.Byte(0x66); a.RRb(sx ? 0x0FBE : 0x0FB6, e.Reg, e.Rm); }
                return true;
            }
            if (sx) a.MovsxRR(ds, d, ss, Ctx.G(e.Rm)); else a.MovzxRR(ds, d, ss, Ctx.G(e.Rm));
            return true;
        }

        /// <summary>MOV E, imm (C6 / C7; the /n is not looked at, as the interpreter without X86_ACCFIX's #UD rule, which the decoder
        /// keeps out of the cache). No flags.</summary>
        private static bool EmitMovEI(Ctx c)
        {
            var e = c.E; var a = c.A; int sz = e.Bits / 8; uint imm = AMut("movei") ? e.Imm ^ 1 : e.Imm;
            if (c.Mem)
            {
                if (!c.MemOperand(sz, true, out var m)) return c.Interp(c.MemWhy);
                a.MovMI(sz, m, unchecked((int)imm));
                return true;
            }
            if (sz == 1) { a.Byte(0xB0 | e.Rm & 7); a.Byte((int)imm); }   // (the guest's byte register number is the host's legacy one)
            else if (sz == 2) a.MovRI(2, Ctx.G(e.Rm), (ushort)imm);
            else a.MovRI(4, Ctx.G(e.Rm), imm);
            return true;
        }

        /// <summary>CBW / CWDE (Op 0) and CWD / CDQ (Op 1): Step1 cases 98 / 99. No flags, no memory.</summary>
        private static bool EmitCbw(Ctx c)
        {
            var e = c.E; var a = c.A;
            if (e.Op == 0)
            {
                if (AMut("cbw")) { if (e.O16) a.MovzxRR(2, X64R.RAX, 1, X64R.RAX); else a.MovzxRR(4, X64R.RAX, 2, X64R.RAX); return true; }
                if (e.O16) a.MovsxRR(2, X64R.RAX, 1, X64R.RAX);   // AX = Sext8(AL)
                else a.MovsxRR(4, X64R.RAX, 2, X64R.RAX);         // EAX = Sext16(AX)
            }
            else
            {
                if (e.O16) a.Byte(0x66);                          // cwd: DX = the sign of AX (the rest of EDX stays); cdq: EDX = the sign of EAX
                a.Cdq();
            }
            return true;
        }

        // ------------------------------------------------------------------------------------------------ SETcc, CMOVcc, XCHG
        /// <summary>SETcc Eb (0F 90+cc): WriteE(8, Cond ? 1 : 0). The memory guards, then the condition (a guard too), then the write.</summary>
        private static bool EmitSetcc(Ctx c)
        {
            var e = c.E; var a = c.A; int cc = e.Op & 15;
            X64M m = default;
            if (c.Mem && !c.MemOperand(1, true, out m)) return c.Interp(c.MemWhy);
            if (!c.Cond(cc, out var h)) return c.Interp(X64Why.Flags);
            if (AMut("setcc")) h = (X64Cc)((int)h ^ 1);
            if (c.Mem) a.SetccM(h, m);
            else if (e.Rm < 4) a.SetccR(h, Ctx.G(e.Rm));
            else a.RRb(0x0F90 | (int)h, 0, e.Rm);                 // AH CH DH BH
            return true;
        }

        /// <summary>CMOVcc G, E (0F 40+cc, P6): the source is read (its guards run) whatever the condition; the register is written
        /// only when it holds (a 32-bit host cmov that does not move still zeroes the upper half, which is 0 already).</summary>
        private static bool EmitCmov(Ctx c)
        {
            var e = c.E; var a = c.A; int sz = e.Bits / 8, cc = e.Op & 15;
            X64M m = default;
            if (c.Mem && !c.MemOperand(sz, false, out m)) return c.Interp(c.MemWhy);
            if (!c.Cond(cc, out var h)) return c.Interp(X64Why.Flags);
            if (AMut("cmov")) h = (X64Cc)((int)h ^ 1);
            if (c.Mem) a.CmovRM(sz, h, Ctx.G(e.Reg), m); else a.CmovRR(sz, h, Ctx.G(e.Reg), Ctx.G(e.Rm));
            return true;
        }

        /// <summary>XCHG G, E (86 / 87) and XCHG eAX, r (91..97: Reg 0, Rm = r, Mod 3). Registers: one host xchg. Memory (decoded only
        /// with X86_XCHGMEM): the register gets E, E gets the old register, after the guards (no host xchg with memory: it locks).</summary>
        private static bool EmitXchg(Ctx c)
        {
            var e = c.E; var a = c.A; int sz = e.Bits / 8; bool mut = AMut("xchg");
            if (!c.Mem)
            {
                if (mut) { if (sz == 1) a.RRb(0x88, e.Reg, e.Rm); else a.MovRR(sz, Ctx.G(e.Rm), Ctx.G(e.Reg)); return true; }
                if (sz == 1) a.RRb(0x86, e.Reg, e.Rm); else a.XchgRR(sz, Ctx.G(e.Reg), Ctx.G(e.Rm));
                return true;
            }
            if (sz == 1 && e.Reg >= 4)
            {
                c.LoadG(8, Ctx.T0, e.Reg);
                if (!c.MemOperand(1, true, out var m8)) return c.Interp(c.MemWhy);
                a.MovzxRM(4, Ctx.T1, 1, m8);
                a.MovMR(1, m8, Ctx.T0);
                if (!mut) c.StoreG(8, e.Reg, Ctx.T1);
                return true;
            }
            if (!c.MemOperand(sz, true, out var m)) return c.Interp(c.MemWhy);
            a.MovRM(sz, Ctx.T0, m);
            a.MovMR(sz, m, Ctx.G(e.Reg));
            if (!mut) a.MovRR(sz, Ctx.G(e.Reg), Ctx.T0);
            return true;
        }

        // ------------------------------------------------------------------------------------------------ ADC / SBB
        /// <summary>
        /// ADC / SBB in every operand form. Alu case 2 / 3: cf = GetCF(); CcSrc1 = Sext(a), CcSrc2 = Sext(b), CcDst = Sext(Src1 +- Src2
        /// +- cf), CcOp = cf != 0 ? ADC : ADD (SBB : SUB), CcMask = ALL. Order: the memory guards, the carry (a guard), then the writes.
        /// </summary>
        private static bool EmitAdcSbb(Ctx c, int op)
        {
            var e = c.E; var a = c.A; int bits = e.Bits, sz = bits / 8;
            bool mem = e.Kind != DK_ALUAI && c.Mem;
            bool toE = e.Kind is DK_ALUEG or DK_GRP1;
            X64M m = default;
            if (mem && !c.MemOperand(sz, toE, out m)) return c.Interp(c.MemWhy);
            AluLoadCF(c, Ctx.T0);                                                                     // T0 = cf
            void LoadE(X64R t) { if (!mem) c.LoadG(bits, t, e.Rm); else if (sz == 4) a.MovRM(4, t, m); else a.MovzxRM(4, t, sz, m); }
            switch (e.Kind) { case DK_ALUEG or DK_GRP1: LoadE(Ctx.T1); break; case DK_ALUGE: c.LoadG(bits, Ctx.T1, e.Reg); break; default: c.LoadG(bits, Ctx.T1, 0); break; }
            c.FlagSrc1(bits, Ctx.T1);                                                                 // (clobbers T2: b is loaded after it)
            switch (e.Kind) { case DK_ALUEG: c.LoadG(bits, Ctx.T2, e.Reg); break; case DK_ALUGE: LoadE(Ctx.T2); break; default: a.MovRI(4, Ctx.T2, e.Imm); break; }
            c.FlagSrc2(bits, Ctx.T2);                                                                 // (T2 = Sext(b) after it: the same low bits)
            if (AMut("adc")) a.Clc(); else a.BtRI(4, 4, Ctx.T0, 0);                                   // host CF = cf
            a.AluRR(op == 2 ? X64Alu.Adc : X64Alu.Sbb, 4, Ctx.T1, Ctx.T2);
            c.FlagDst(bits, Ctx.T1);
            a.AluRI(X64Alu.Xor, 4, Ctx.T0, 1);                                                        // CcOp: ADC = 0, ADD = 1 (1 - cf); SBB = 2, SUB = 3 (3 - cf)
            if (op == 3) a.AluRI(X64Alu.Add, 4, Ctx.T0, 2);
            a.MovMR(4, St(HotState.OfsCcOp), Ctx.T0); a.MovMI(4, St(HotState.OfsCcMask), unchecked((int)ALL));
            c.FlagsTouched();
            if (e.Kind == DK_ALUGE) c.StoreG(bits, e.Reg, Ctx.T1);
            else if (e.Kind == DK_ALUAI) c.StoreG(bits, 0, Ctx.T1);
            else if (mem) a.MovMR(sz, m, Ctx.T1);
            else c.StoreG(bits, e.Rm, Ctx.T1);
            return true;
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
            if (!e.O16 && e.Reg != e.Base && e.Reg != e.Index && !c.Denied("lea-direct")) { c.Ea(Ctx.G(e.Reg)); return true; }   // straight into the register (it is not one of the address's own)
            c.Ea(Ctx.T0);
            c.StoreG(e.O16 ? 16 : 32, e.Reg, Ctx.T0);
            return true;
        }

        /// <summary>
        /// ADD / OR / AND / SUB / XOR / CMP / TEST in every operand form (E,G / G,E / eAX,imm / E,imm), 8 / 16 / 32 bits, registers and
        /// memory; ADC / SBB go to EmitAdcSbb. The interpreter's Alu(op, bits, a, b): ADD / SUB / CMP store CcSrc1 = Sext(a), CcSrc2 =
        /// Sext(b), CcDst = Sext(result), CcOp, CcMask = ALL; the logic operations store CcDst, CcOp and CcMask = LOGIC only. CMP / TEST
        /// then fold a taken JZ / JNZ.
        /// THE DIRECT FORM (default): the host operation, sized, on the guest's own host register (no temporaries for registers and
        /// immediates), the record's operand fields stored from the operands before it and CcDst from the result after it. A memory
        /// destination goes through T0 (load, operate, store back after the guards). Forms with AH / CH / DH / BH as a register operand
        /// take EmitAluGeneral (lane core's worked example: everything through T0 / T1), as does X86_X64DENY=alu-direct.
        /// </summary>
        private static bool EmitAlu(Ctx c)
        {
            var e = c.E; var a = c.A; int bits = e.Bits, sz = bits / 8;
            int op = e.Kind switch { DK_GRP1 => e.Reg, DK_TESTEG or DK_G3TEST => 8, _ => e.Op };   // 8 = TEST (AND without the result)
            if (op is 2 or 3) return EmitAdcSbb(c, op);
            bool mem = e.Kind != DK_ALUAI && c.Mem;
            bool imm = e.Kind is DK_ALUAI or DK_GRP1 or DK_G3TEST;
            bool destE = e.Kind is DK_ALUEG or DK_GRP1 or DK_TESTEG or DK_G3TEST;                   // the first operand is E
            bool hiA = sz == 1 && (destE ? !mem && e.Rm >= 4 : e.Kind == DK_ALUGE && e.Reg >= 4);
            bool hiB = sz == 1 && !imm && (destE ? e.Reg >= 4 : !mem && e.Rm >= 4);
            if (hiA || hiB && !(destE && mem) || c.Denied("alu-direct")) return EmitAluGeneral(c, op);
            uint ic = bits == 8 ? (uint)(sbyte)e.Imm : bits == 16 ? (uint)(short)e.Imm : e.Imm;     // Sext(bits, imm)
            bool arith = op is 0 or 5 or 7, keep = op < 7;
            X64Alu hop = op switch { 0 => X64Alu.Add, 1 => X64Alu.Or, 5 or 7 => X64Alu.Sub, 6 => X64Alu.Xor, _ => X64Alu.And };
            if (AMut("alu") && op == 0) hop = X64Alu.Sub;
            Cc cc = op switch { 0 => Cc.ADD, 1 => Cc.OR, 5 or 7 => Cc.SUB, 6 => Cc.XOR, _ => Cc.AND };
            uint mask = arith ? ALL : LOGIC;
            if (destE && mem)
            {   // E is memory: the guards, load, the record's operands, operate, CcDst, store back (CMP / TEST: no store)
                if (!c.MemOperand(sz, keep, out var m)) return c.Interp(c.MemWhy);
                X64R s = default;
                if (!imm) { if (hiB) { c.LoadG(8, Ctx.T1, e.Reg); s = Ctx.T1; } else s = Ctx.G(e.Reg); }
                if (sz == 4) a.MovRM(4, Ctx.T0, m); else a.MovzxRM(4, Ctx.T0, sz, m);
                if (arith) { c.FlagSrc1(bits, Ctx.T0); if (imm) c.FlagSrc2(ic); else c.FlagSrc2(bits, s); }
                if (imm) a.AluRI(hop, 4, Ctx.T0, unchecked((int)e.Imm)); else a.AluRR(hop, 4, Ctx.T0, s);   // (32-bit: only the low `bits` of the result are used)
                c.FlagDst(bits, Ctx.T0); c.FlagOp(cc, mask, bits);
                if (keep) a.MovMR(sz, m, Ctx.T0); else c.Fold();
                return true;
            }
            {   // the first operand is a register
                X64R d = e.Kind == DK_ALUGE ? Ctx.G(e.Reg) : e.Kind == DK_ALUAI ? X64R.RAX : Ctx.G(e.Rm);
                X64R s = default; X64M ms = default; bool fromMem = false;
                if (mem)
                {   // (only ALU G, E here)
                    if (!c.MemOperand(sz, false, out ms)) return c.Interp(c.MemWhy);
                    if (arith) { if (sz == 4) a.MovRM(4, Ctx.T0, ms); else a.MovzxRM(4, Ctx.T0, sz, ms); s = Ctx.T0; }   // (its value is the record's CcSrc2)
                    else fromMem = true;
                }
                else if (!imm) s = e.Kind == DK_ALUGE ? Ctx.G(e.Rm) : Ctx.G(e.Reg);
                if (arith) { c.FlagSrc1(bits, d); if (imm) c.FlagSrc2(ic); else c.FlagSrc2(bits, s); }
                if (keep)
                {
                    if (imm) a.AluRI(hop, sz, d, unchecked((int)e.Imm)); else if (fromMem) a.AluRM(hop, sz, d, ms); else a.AluRR(hop, sz, d, s);
                    c.FlagDst(bits, d); c.FlagOp(cc, mask, bits);
                }
                else
                {   // CMP / TEST: the result only in T1
                    a.MovRR(4, Ctx.T1, d);
                    if (imm) a.AluRI(hop, 4, Ctx.T1, unchecked((int)e.Imm)); else a.AluRR(hop, 4, Ctx.T1, s);
                    c.FlagDst(bits, Ctx.T1); c.FlagOp(cc, mask, bits);
                    c.Fold();
                }
                return true;
            }
        }

        /// <summary>The general form of EmitAlu (lane core's worked example): operands through T0 / T1, any register (AH..BH too).</summary>
        private static bool EmitAluGeneral(Ctx c, int op)
        {
            var e = c.E; var a = c.A; int bits = e.Bits, sz = bits / 8;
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
