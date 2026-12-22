// x64 megasprint: lane FPU's file (stub and worked example by lane core, 2026-12-21). Owner from now on: lane Fpu.
// THE CONTRACT is at the top of X64Backend.Core.cs: read it first (7: helpers). Reference: the interpreter's x87 (I386.Fpu.cs, on
// SoftFloat-style 80-bit values: host x87 / SSE results are NOT bit-equal in general, so every native form needs its own proof), the
// fast paths of I386.FpuJit.cs, and the IL case DK_FPU.
//
// HANDLER SIGNATURE:  private static bool EmitXxx(Ctx c)   registered in RegisterFpu with Register(DK_XXX, EmitXxx).
// HELPER SIGNATURE:   private static int HXxx(I386 cpu, BlockInfo b, int k, ref long cyc)   registered with RegisterHelper(id, &HXxx);
//                     ids 160..223 are this lane's. Returns HOk / HFail / HLeave.
//
// THIS LANE'S KINDS (* = worked example below):
//   DK_FPU (34) * D8..DF (Op = the low 3 bits of the opcode, Reg / Rm / Mod of the ModRM byte): every form, through the helper
//   DK_MMX (38)   MMX / SSE forms the decoder knows

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    private sealed unsafe partial class X64Backend
    {
        private const int HidFpu = 160;

        partial void RegisterFpu()
        {
            RegisterHelper(HidFpu, &HFpu);
            Register(DK_FPU, EmitFpu);
        }

        /// <summary>WORKED EXAMPLE: every x87 instruction through one helper (the block is left and entered again around it; no
        /// interpreter decode, and the block goes on after it). Native forms replace this one by one.</summary>
        private static bool EmitFpu(Ctx c)
        {
            c.FlagsTouched();        // (FCOMI / FNSTSW AX + SAHF ...: the helper may change the flags and the registers)
            c.Helper(HidFpu);
            return true;
        }

        /// <summary>The IL's DK_FPU case without its fast paths: the #NM refund, JPrep, JFpu; a store may have written to this code.</summary>
        private static int HFpu(I386 cpu, BlockInfo b, int k, ref long cyc)
        {
            var e = b.Ins(k);
            bool mem = e.Mod != 3;
            int op = e.Op;
            if (mem) cyc -= cpu.JFpuNmRefund();
            cpu.JPrep(b.Ip(cpu, k), b.NextIp(cpu, k), b.Pa(k) + e.Len, e.O16, e.A16, mem ? e.Seg : e.SegRaw, e.Mod, e.Reg, e.Rm, mem ? HelperEa(cpu, e) : 0);
            if (!cpu.JFpu(op)) return HFail;
            bool load = op is 0 or 2 or 4 or 6 || (op == 1 && e.Reg is 0 or 4 or 5) || (op == 3 && e.Reg is 0 or 5) || (op == 5 && e.Reg is 0 or 4)
                || (op == 7 && e.Reg is 0 or 4 or 5);
            if (mem && !load) return b.CodeSame(cpu) ? HOk : HLeave;
            return HOk;
        }
    }
}
