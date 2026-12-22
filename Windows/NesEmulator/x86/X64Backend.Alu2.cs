// x64 megasprint: lane ALU2's file (stub and worked example by lane core, 2026-12-21). Owner from now on: lane Alu2.
// THE CONTRACT is at the top of X64Backend.Core.cs: read it first. Reference: the interpreter (I386.Exec.cs: Grp2 / DGrp2_8 / _16 / _32,
// Grp3Body, the IMUL forms, FlagOp ...). NOTE (lane L9): the IL emitter is NOT the reference for byte shifts by 16 / 24.
//
// HANDLER SIGNATURE:  private static bool EmitXxx(Ctx c)   registered in RegisterAlu2 with Register(DK_XXX, EmitXxx).
//
// THIS LANE'S KINDS (* = worked example below):
//   DK_GRP2   (7)    shifts and rotates C0 / C1 / D0 / D1 / D2 / D3 (Reg = ROL ROR RCL RCR SHL SHR SAL SAR; Op & 3: 0 = imm8 (Imm), 1 = by 1, else CL)
//   DK_GRP3   (10) * F6 / F7 /2 NOT (worked example), /3 NEG, /4 MUL, /5 IMUL, /6 DIV, /7 IDIV (the divides fault: guards first, or a helper)
//   DK_IMUL   (26)   IMUL G, E / IMUL G, E, imm
//   DK_FLAGOP (36)   CLC STC CMC CLD STD CLI STI SAHF LAHF ... (Op = the opcode; CLI / FWAIT may fault)
//   and whatever else the decoder classifies for this lane later (bit tests, SHLD / SHRD, BSWAP ...: today those are DK_INTERP forms).
// A count of 0 changes nothing at all (no flags); a rotate changes only CF / OF; see Grp2 for each record.

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    private sealed unsafe partial class X64Backend
    {
        partial void RegisterAlu2()
        {
            Register(DK_GRP3, EmitGrp3);
        }

        /// <summary>WORKED EXAMPLE: NOT E (F6 / F7 /2): E = ~E, no flags. Grp3Body case 2: TranslateE for writing, then the write.</summary>
        private static bool EmitGrp3(Ctx c)
        {
            var e = c.E; var a = c.A; int bits = e.Bits, sz = bits / 8;
            if (e.Reg != 2) return c.Interp();
            if (c.Mem)
            {
                if (!c.MemOperand(sz, true, out var m)) return c.Interp(c.MemWhy);
                a.Grp3M(2, sz, m);                                            // not [m]: read and write in one host instruction, after the guards
                return true;
            }
            if (sz == 1 && e.Rm >= 4) { c.LoadG(8, Ctx.T0, e.Rm); a.NotR(4, Ctx.T0); c.StoreG(8, e.Rm, Ctx.T0); }
            else a.NotR(sz, Ctx.G(e.Rm));
            return true;
        }
    }
}
