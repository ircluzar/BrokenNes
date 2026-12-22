// x64 megasprint wave 3A, lane S4-link (2026-12-22): LINKING AND ENTRIES. Makes a block entry cheap and rare, on top of lane L6's
// table-driven chaining (X64Backend.Flow.cs, X86_X64CHAIN). Everything here is behind its own default-off switch (X86_X64LINK...),
// hash-identical when off. Hooks in other files are marked "// W3-S4-link" and listed in reports/S4-link.md.
//
// Tool: Workshop --x86link (Workshop/X86/X86LinkCli.cs): `bench` (ns per dispatcher entry / chain / step / helper on tiny guest loops)
// and `test` (directed unlinking tests: code writes, page remaps, CR0 / CR3, segment changes).

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    /// <summary>Lane S4-link's counters for the tools (process-wide, as the backend's): [0] dispatcher entries, [1] leaves, [2] interpreter
    /// steps from blocks, [3] helper calls, [4] chains on static edges, [5] chains on computed targets, [6] block entries published.</summary>
    public static long[] LinkStats() => X64Backend.LinkStatsNow();

    private sealed unsafe partial class X64Backend
    {
        internal static long[] LinkStatsNow() => new[] { RunEntries, RunLeaves, RunSteps, RunHelpers, FlowCnt[6], FlowCnt[7], FlowChainPublished };
    }
}
