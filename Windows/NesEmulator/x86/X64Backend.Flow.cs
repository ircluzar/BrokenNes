// x64 megasprint: lane FLOW's file (stub and worked examples by lane core, 2026-12-21). Owner from now on: lane Flow.
// THE CONTRACT is at the top of X64Backend.Core.cs: read it first (6: control flow). Reference: Step1's Jcc / JMP / CALL / RET / LOOP
// cases; the IL cases DK_JCC / DK_JMP / DK_CALL / DK_RET / DK_GRP5 and its Continue (what may stay inside a region).
//
// HANDLER SIGNATURE:  private static bool EmitXxx(Ctx c)   registered in RegisterFlow with Register(DK_XXX, EmitXxx).
//
// THIS LANE'S KINDS (* = worked example below):
//   DK_JCC  (18) * Jcc rel8 / rel32 (Op = the opcode: its low 4 bits are the condition; Imm = the displacement from the next instruction)
//                  Op >= 0xE0: LOOPNE / LOOPE / LOOP / JCXZ (count register by the ADDRESS size): not in the example
//   DK_JMP  (19) * JMP rel8 / rel32
//   DK_CALL (20)   CALL rel (pushes the return Ip: c.LoadIp(reg, c.NextRel), then a store through c.MemAt on SS)
//   DK_RET  (21)   RET / RET imm (c.LeaveDyn with the popped Ip)
//   DK_GRP5 (27)   FF /2 CALL Ev, /4 JMP Ev, /6 PUSH Ev (and FE / FF INC / DEC Ev)
// The core's edge services do the clock, the step budget and the in-region / leave decision (c.Branch, c.JumpTo, c.LeaveDyn,
// c.LeaveAfter). MarkJoinsFlow lets this lane add in-region targets (c.MarkJoin(pa)) before anything is emitted; the core already
// marks the targets of every DK_JCC / DK_JMP and of every folded JZ / JNZ. Native block-to-block chaining is this lane's later work,
// together with lane core (the dispatcher) and lane L2 (unlink on invalidation).

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    private sealed unsafe partial class X64Backend
    {
        partial void RegisterFlow()
        {
            Register(DK_JCC, EmitJcc);
            Register(DK_JMP, EmitJmp);
        }

        partial void MarkJoinsFlow(Ctx c) { }

        /// <summary>WORKED EXAMPLE: Jcc rel. The condition through c.Cond (contract 5), the edge through c.Branch.</summary>
        private static bool EmitJcc(Ctx c)
        {
            var e = c.E;
            if (e.Op >= 0xe0 || e.O16) return c.Interp();                       // LOOPcc / JCXZ; a 16-bit Ip in 32-bit code
            if (!c.Cond(e.Op & 15, out X64Cc taken)) return c.Interp(X64Why.Flags);
            c.Branch(taken, c.Pe + e.Imm);                                      // taken: the clock, the budget, then the target; else falls through
            return true;
        }

        /// <summary>WORKED EXAMPLE: JMP rel.</summary>
        private static bool EmitJmp(Ctx c)
        {
            if (c.E.O16) return c.Interp();
            c.JumpTo(c.Pe + c.E.Imm);
            return true;
        }
    }
}
