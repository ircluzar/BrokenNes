// The few I386 members the seam files (IJitBackend.cs, JitRegion.cs) and X64Backend.cs name, so that the runtime can be compiled and
// tested alone. Shapes copied from I386.Jit.cs / I386.Cache.cs / I386.Super.cs / I386.Exec.cs; only what is named is here.
// (The emitter core and the lane files are not compiled here any more: see x64rt.csproj. HotState.Size is the size of the bare
// state block the start probe clears; the real one is I386.Hot.cs and the real-build mode checks the real layout.)
namespace NesEmulator.X86;

internal static class HotState { public const int Size = 256; }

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

// Join W4: lane S6-hard's merging allocator (X86_X64FULL=flush) lives in X64Backend.Hard.cs, which this stand-alone build does not compile.
// The runtime file names three of its members; here they are off (the exact-size stacks, as with X86_X64FULL unset). The merging allocator
// is tested in the real-build mode ("- <dll>") and by lane S6-hard's own tests.
internal sealed unsafe partial class X64Arena
{
    internal const bool Fit = false;
    private static bool FitTake(int n, out int off) { off = -1; return false; }
    private static void FitGive(int off, int n) { }
}
