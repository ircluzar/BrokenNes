// x64 megasprint: lane STR's file (stub and worked example by lane core, 2026-12-21). Owner from now on: lane Str.
// THE CONTRACT is at the top of X64Backend.Core.cs: read it first. Reference: the interpreter's string functions (I386.Exec.cs: Stos,
// Movs, Cmps, Lods, Scas and their REP loops, including how a REP form counts the clock and the step budget and where it can be
// interrupted); the IL cases DK_STOS / DK_STR / DK_REPSTR show the inline forms that exist today.
//
// HANDLER SIGNATURE:  private static bool EmitXxx(Ctx c)   registered in RegisterStr with Register(DK_XXX, EmitXxx).
//
// THIS LANE'S KINDS (* = worked example below):
//   DK_STOS   (29) * STOSB / STOSW / STOSD without REP
//   DK_STR    (32)   MOVS / CMPS / LODS / SCAS without REP
//   DK_REPSTR (33)   the REP forms
// Memory: c.MemAt(T3, seg, bytes, write, out m) with the offset in T3 (contract 4). Two operands (MOVS): the first MemAt's T3 is the
// physical address of the first operand; keep what you need of it in T0 or a spill slot (XSpill) before the second MemAt.
// A REP form that does more than one element per entry must keep the interpreter's clock and budget accounting: ask lane core for an
// edge service rather than writing XCycle / XSteps yourself.

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    private sealed unsafe partial class X64Backend
    {
        partial void RegisterStr()
        {
            Register(DK_STOS, EmitStos);
        }

        /// <summary>
        /// WORKED EXAMPLE: STOS with a 32-bit address size: [ES:EDI] = AL / AX / EAX; EDI += DF ? -n : n. No flags. The guards (MemAt)
        /// come before the store and the EDI update. A 16-bit address size is interpreted.
        /// </summary>
        private static bool EmitStos(Ctx c)
        {
            var e = c.E; var a = c.A; int n = e.Bits / 8;
            if (e.A16) return c.Interp();
            a.MovRR(4, Ctx.T3, X64R.RDI);
            if (!c.MemAt(Ctx.T3, SEG_ES, n, true, out var m)) return c.Interp(c.MemWhy);
            a.MovMR(n, m, X64R.RAX);
            a.MovRI(4, Ctx.T0, n); a.MovRI(4, Ctx.T1, unchecked((uint)-n));
            a.TestMI(4, Ctx.FlagMem(HotState.OfsFlags), (int)DF);
            a.CmovRR(4, X64Cc.NE, Ctx.T0, Ctx.T1);
            a.AluRR(X64Alu.Add, 4, X64R.RDI, Ctx.T0);
            return true;
        }
    }
}
