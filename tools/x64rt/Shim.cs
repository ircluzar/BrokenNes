// The few I386 members the seam files (IJitBackend.cs, JitRegion.cs) and X64Backend.cs name, so that the runtime can be compiled and
// tested alone. Shapes copied from I386.Jit.cs / I386.Cache.cs / I386.Super.cs / I386.Exec.cs; only what is named is here.
// (Once the emitter lanes' partial files need more of I386 than this, use the real-build mode: see x64rt.csproj.)
namespace NesEmulator.X86;

public sealed partial class I386
{
    private delegate int JitFn(I386 c, int entry);
    private const int FAIL = 0, OK = 1, END = 2, JIT_DECLINE = 3, JIT_END = 4;

    private struct DEntry
    {
        public byte Kind, Len, Bits, Op, Mod, Reg, Rm, Base, Index, Scale;
        public bool O16, A16;
        public sbyte Seg, SegRaw;
        public uint Disp, Imm;
        public bool Live, Folds;
        public byte FoldNb;
        public uint FoldRel;
    }

    private sealed class SegSpec { public int Mask; public uint Spm; public uint[] Base = new uint[6], Span = new uint[6], Lo = new uint[6]; }

    private sealed class SuperInfo
    {
        public uint[] D = Array.Empty<uint>();
        public int[] CallTo = Array.Empty<int>();
        public int[][] RetTo = Array.Empty<int[]>();
        public Dictionary<uint, int> At = new();
        public SuperInfo Take(int[] at) => this;
    }
}
