// Intel 80386 core: execution arms for the differential tools (x64 megasprint lane L9; our own addition).
//
// An ARM is one way of running the same guest code: "interp" (Exec1 only, the ground truth), "il" (the IL block compiler, the second oracle)
// and "x64" (the native backend of lanes L2-L7). The tools (--x86armfuzz, --x86sst, --x86t386, --x86oracle) compare any two of them.
// This file holds only: which arms this build can run, the per-CPU arm choice, and the ARCHITECTURAL digest the tools compare
// (registers, EFLAGS with the lazy flags folded in, segments, control registers, clock, FPU / MMX / SSE, memory), with the lazy-flag fields
// left out on purpose: two arms may keep the flags lazy differently and still be exact.
// Nothing here runs unless a tool calls it: no switch, no cost, no change to any hash.
//
// L2 / L3: when X86_BACKEND=x64 really compiles and runs native code, make ArmAvailable("x64") return true (and, if the backend can be
// chosen per CPU, do it in SetArm). Until then the x64 arm REFUSES LOUDLY: a tool asked for x64 never silently runs IL instead.

using System;
using System.Collections.Generic;
using System.IO;

namespace NesEmulator.X86;

public sealed partial class I386
{
    public static readonly string[] ArmNames = { "interp", "il", "x64" };

    /// <summary>Tools asked for an arm this build cannot run (counted: no silent fallback).</summary>
    public static long ArmRefusals;

    /// <summary>What X86_BACKEND asks for in this process ("il" when unset). The IL compiler ignores it today; the tools set it for their children
    /// so the same command lines keep working when L2 lands.</summary>
    public static string ArmBackendEnv => (Environment.GetEnvironmentVariable("X86_BACKEND") ?? "il").ToLowerInvariant();

    /// <summary>Can this build run that arm at all? x64: not until the L2 seam and the L3 runtime land (then they edit this one function).</summary>
    public static bool ArmAvailable(string arm, out string why)
    {
        why = "";
        switch (arm)
        {
            case "interp": return true;
            case "il":
                if (JitOn) return true;
                why = "arm il REFUSED: the block compiler is off in this process (X86_NOJIT is set, or the runtime cannot compile dynamic code)";
                break;
            case "x64":
                if (BackendX64Ready(out why)) return true;   // (lane L2 seam: X86_BACKEND=x64 and the native runtime started; regions x64 declines run on il, counted: BackendSummary())
                break;
            default:
                why = $"arm {arm} REFUSED: not one of interp | il | x64";
                break;
        }
        System.Threading.Interlocked.Increment(ref ArmRefusals);
        return false;
    }

    /// <summary>The arm this CPU runs: "interp" after <see cref="InterpretOnly"/> (or with the compiler off), else the process backend.
    /// "x64" ONLY when the native backend really is this process's backend (ArmAvailable's own test): X86_BACKEND=x64 on a build or a process that
    /// cannot run native code is an il run and is named il (L9 fix pass 1: it used to be named after the environment variable alone).</summary>
    public string ArmName => _interp || !JitOn ? "interp" : ArmBackendEnv == "x64" && BackendX64Ready(out _) ? "x64" : "il";

    /// <summary>For a tool run WITHOUT --arm: the compiled arm the environment asks for ("il", or "x64" with X86_BACKEND=x64). False, with the refusal
    /// text, when X86_BACKEND names a backend this process does not run: the tool must then refuse (exit 64), not run il under another name.</summary>
    public static bool ArmFromEnv(out string arm, out string why)
    {
        string env = ArmBackendEnv; arm = env == "x64" ? "x64" : "il";
        if (env == "il") { why = ""; return true; }
        if (env == "x64") return ArmAvailable("x64", out why);
        why = $"X86_BACKEND=\"{env}\" REFUSED: not one of il | x64; NOT running il under that name";
        System.Threading.Interlocked.Increment(ref ArmRefusals);
        return false;
    }

    /// <summary>What the backends of this PROCESS compiled (all CPUs; lane L2's counters, the ones BackendSummary prints): regions and guest
    /// instructions per backend, the x64 regions' native / out-of-line instructions, the regions x64 declined (they run on il), native block entries.</summary>
    public readonly record struct ArmBackendCounts(long IlRegions, long X64Regions, long IlInstrs, long X64Instrs, long X64Native, long X64OutOfLine,
        long FellBackRegions, long FellBackInstrs, long FellBackInterp, long NativeRuns, long StubBlocks)
    {
        public static ArmBackendCounts operator -(ArmBackendCounts a, ArmBackendCounts b) => new(a.IlRegions - b.IlRegions, a.X64Regions - b.X64Regions, a.IlInstrs - b.IlInstrs,
            a.X64Instrs - b.X64Instrs, a.X64Native - b.X64Native, a.X64OutOfLine - b.X64OutOfLine, a.FellBackRegions - b.FellBackRegions, a.FellBackInstrs - b.FellBackInstrs,
            a.FellBackInterp - b.FellBackInterp, a.NativeRuns - b.NativeRuns, a.StubBlocks - b.StubBlocks);
        public static ArmBackendCounts operator +(ArmBackendCounts a, ArmBackendCounts b) => new(a.IlRegions + b.IlRegions, a.X64Regions + b.X64Regions, a.IlInstrs + b.IlInstrs,
            a.X64Instrs + b.X64Instrs, a.X64Native + b.X64Native, a.X64OutOfLine + b.X64OutOfLine, a.FellBackRegions + b.FellBackRegions, a.FellBackInstrs + b.FellBackInstrs,
            a.FellBackInterp + b.FellBackInterp, a.NativeRuns + b.NativeRuns, a.StubBlocks + b.StubBlocks);
        /// <summary>One line of "k v" pairs (the tools' children write it, the parents add the shards up).</summary>
        public string Wire() => $"ilreg {IlRegions} x64reg {X64Regions} ilins {IlInstrs} x64ins {X64Instrs} x64nat {X64Native} x64ool {X64OutOfLine} fbreg {FellBackRegions} fbins {FellBackInstrs} fbinterp {FellBackInterp} natruns {NativeRuns} stub {StubBlocks}";
        public static ArmBackendCounts FromWire(string line)
        {
            var t = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            long G(string k) { int i = Array.IndexOf(t, k); return i >= 0 && i + 1 < t.Length && long.TryParse(t[i + 1], out long v) ? v : 0; }
            return new(G("ilreg"), G("x64reg"), G("ilins"), G("x64ins"), G("x64nat"), G("x64ool"), G("fbreg"), G("fbins"), G("fbinterp"), G("natruns"), G("stub"));
        }
    }

    public static ArmBackendCounts ArmBackendNow() => new(
        System.Threading.Interlocked.Read(ref JitBackendStats.Compiled[(int)JitBackendKind.Il]), System.Threading.Interlocked.Read(ref JitBackendStats.Compiled[(int)JitBackendKind.X64]),
        System.Threading.Interlocked.Read(ref BackendInstrsIl), System.Threading.Interlocked.Read(ref BackendInstrsX64),
        System.Threading.Interlocked.Read(ref BackendInstrsX64Native), System.Threading.Interlocked.Read(ref BackendInstrsX64OutOfLine),
        System.Threading.Interlocked.Read(ref JitBackendStats.Fallbacks[(int)JitFallback.Il]), System.Threading.Interlocked.Read(ref BackendInstrsFellBack),
        System.Threading.Interlocked.Read(ref JitBackendStats.Fallbacks[(int)JitFallback.Interp]), X64BlockRuns, System.Threading.Interlocked.Read(ref X64StubBlocks));

    /// <summary>Native block entries of this process so far (a tool reads it before and after one test to know that test entered native code).</summary>
    public static long ArmNativeRuns => X64BlockRuns;

    /// <summary>Guest instructions THIS CPU ran inside x64 regions / inside il regions (needs X86_JITSTAT, else -1, -1). The x64 number still holds the
    /// out-of-line instructions of those regions (a native region leaving to a helper): ArmBackendCounts.X64OutOfLine says how many forms those are.</summary>
    public (long x64, long il) ArmRunInstrs()
    {
        if (!JitStats) return (-1, -1);
        long x = 0, i = 0;
        foreach (var b in _jitAll) { if (b.Native) x += b.Instrs; else i += b.Instrs; }
        return (x, i);
    }

    /// <summary>The line a tool prints next to an arm's verdict. For the x64 arm: the native share and the fallbacks, and <paramref name="invalid"/> =
    /// why the run is NOT an x64 result (no region compiled by x64, no native instruction in them, or none of it ever ran), else null.
    /// runX64 / runIl: instructions run in x64 / il regions (-1 unknown), cycles: all instructions the arm ran.</summary>
    public static string ArmBackendNote(string arm, in ArmBackendCounts c, long runX64, long runIl, long cycles, out string? invalid)
    {
        invalid = null;
        if (arm == "interp") return "arm interp: interpreter only";
        string run = runX64 < 0 ? "instructions run: not counted (needs X86_JITSTAT, or this tool counts per test instead)" : arm == "x64"
            ? $"instructions run: {runX64} in x64 regions ({100.0 * runX64 / Math.Max(1, cycles):F1}%), {runIl} in il FALLBACK regions ({100.0 * runIl / Math.Max(1, cycles):F1}%), {Math.Max(0, cycles - runX64 - runIl)} interpreted ({100.0 * Math.Max(0, cycles - runX64 - runIl) / Math.Max(1, cycles):F1}%), of {cycles}"
            : $"instructions run: {runIl} compiled ({100.0 * runIl / Math.Max(1, cycles):F1}%), {Math.Max(0, cycles - runIl - runX64)} interpreted, of {cycles}";
        if (arm != "x64")
        {
            if (c.X64Regions != 0 || runX64 > 0) invalid = $"arm il ran {c.X64Regions} x64 regions ({runX64} instructions): NOT an il result";
            else if (runIl == 0 && cycles > 0) invalid = c.IlRegions == 0 ? "no region was compiled (interpreter only)" : $"{c.IlRegions} regions were compiled but no instruction ran in them (interpreter only: with background compiling on a busy PC use --hot N, which compiles at once)";
            return $"arm il: regions compiled {c.IlRegions}; {run}";
        }
        long all = c.IlRegions + c.X64Regions, ins = c.IlInstrs + c.X64Instrs;
        if (c.X64Regions == 0) invalid = all == 0 ? "no region was compiled at all (interpreter only)" : $"all {c.IlRegions} compiled regions FELL BACK to il";
        else if (c.X64Native == 0) invalid = $"{c.X64Regions} regions have native entries but none of their instructions is native{(c.StubBlocks != 0 ? " (X86_X64STUB=1 seam test)" : "")}: the interpreter ran the guest code";
        else if (c.NativeRuns == 0 || runX64 == 0) invalid = "x64 regions were compiled but none was ever entered (with background compiling on a busy PC use --hot N, which compiles at once)";
        return $"arm x64: regions x64 {c.X64Regions}, FELL BACK to il {c.FellBackRegions} ({c.FellBackInstrs} instructions), to interp {c.FellBackInterp}; x64 share of regions {(all == 0 ? 0 : 100.0 * c.X64Regions / all):F2}%; compiled instructions: {c.X64Native} native, {c.X64OutOfLine} out of line in x64 regions, {c.IlInstrs} il; really native share {(ins == 0 ? 0 : 100.0 * c.X64Native / ins):F2}%; native block runs {c.NativeRuns}; {run}";
    }

    /// <summary>Choose this CPU's arm (before it runs anything). interp is per CPU; il / x64 are the process backend, so the other one is refused
    /// (run it in its own process: the tools do).</summary>
    public bool SetArm(string arm, out string why)
    {
        if (!ArmAvailable(arm, out why)) return false;
        if (arm == "interp") { _interp = true; return true; }
        if (_interp) { why = $"arm {arm} REFUSED: this CPU model never compiles (pre-386 / 386SX) or was already set to interp"; System.Threading.Interlocked.Increment(ref ArmRefusals); return false; }
        string env = ArmBackendEnv == "x64" && BackendX64Ready(out _) ? "x64" : "il";
        if (arm != env) { why = $"arm {arm} REFUSED: this process runs backend {env} (X86_BACKEND); il and x64 cannot share a process yet, compare them through child processes"; System.Threading.Interlocked.Increment(ref ArmRefusals); return false; }
        return true;
    }

    private MemoryStream? _armMs;
    private byte[] ArmModelBytes()
    {
        if (_legacy) return Array.Empty<byte>();
        var ms = _armMs ??= new MemoryStream(1024);
        ms.SetLength(0);
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true)) SaveModelState(w);
        return ms.ToArray();
    }

    /// <summary>The architectural fields by name (no memory), the lazy flags folded in without touching them. MODEL = CR4, TSC offset, MSRs, the
    /// FPU / MMX registers and control words, the P6 system registers, SSE: the save state's model block, hashed (ArmModelDiff lists the bytes).</summary>
    public List<(string name, ulong value)> ArmFields()
    {
        var l = new List<(string, ulong)>(72);
        string[] rn = { "EAX", "ECX", "EDX", "EBX", "ESP", "EBP", "ESI", "EDI" };
        for (int i = 0; i < 8; i++) l.Add((rn[i], R[i]));
        l.Add(("EIP", NextIp)); l.Add(("IP", Ip)); l.Add(("EFLAGS", PeekFlags() & FlagsMask)); l.Add(("CPL", (ulong)Cpl)); l.Add(("CODE16", Code16 ? 1UL : 0));
        l.Add(("SPMASK", SpMask)); l.Add(("HALT", Halt ? 1UL : 0)); l.Add(("INTR", Intr ? 1UL : 0));
        string[] sn = { "ES", "CS", "SS", "DS", "FS", "GS", "LDT", "TR" };
        for (int i = 0; i < 8; i++) { l.Add((sn[i] + ".sel", SegSel[i])); l.Add((sn[i] + ".base", SegBase[i])); l.Add((sn[i] + ".limit", SegLimit[i])); l.Add((sn[i] + ".flags", SegFlags[i])); }
        l.Add(("IDT.base", IdtBase)); l.Add(("IDT.limit", IdtLimit)); l.Add(("GDT.base", GdtBase)); l.Add(("GDT.limit", GdtLimit));
        l.Add(("CR0", Cr0)); l.Add(("CR2", Cr2)); l.Add(("CR3", Cr3));
        for (int i = 0; i < 8; i++) l.Add(($"DR{i}", Dr[i]));
        l.Add(("CYCLE", (ulong)Cycle)); l.Add(("EXCNO", (ulong)(uint)Excno)); l.Add(("EXCERR", Excerr));
        l.Add(("MODEL", ArmHash(ArmModelBytes(), 0, -1, 14695981039346656037UL)));
        return l;
    }

    /// <summary>The model block's bytes (for a byte-by-byte report when the MODEL field differs).</summary>
    public byte[] ArmModel() => ArmModelBytes();

    /// <summary>One number for everything ArmFields lists.</summary>
    public ulong ArmDigest()
    {
        ulong h = 14695981039346656037UL;
        foreach (var (_, v) in ArmFields()) { h ^= v; h *= 1099511628211UL; h ^= h >> 29; }
        return h;
    }

    /// <summary>Hash of physical RAM [lo, hi) (8 bytes a step; hi is clamped to the RAM size).</summary>
    public ulong ArmMemHash(uint lo, uint hi) => ArmHash(Mem, (int)Math.Min(lo, MemSize), (int)(Math.Min(hi, MemSize) - Math.Min(lo, MemSize)), 14695981039346656037UL);

    public static unsafe ulong ArmHash(byte[] b, int at, int n, ulong h)
    {
        if (n < 0) n = b.Length - at;
        fixed (byte* p0 = b)
        {
            byte* p = p0 + at; int q = n / 8;
            for (int i = 0; i < q; i++) { h ^= ((ulong*)p)[i]; h *= 1099511628211UL; h ^= h >> 29; }
            for (int i = q * 8; i < n; i++) { h ^= p[i]; h *= 1099511628211UL; }
        }
        return h;
    }

    /// <summary>Tests: what a reset leaves as it was and the digest sees (the FPU registers' contents, the TSC offset), set to the power-on
    /// values, so a test's result never depends on what the CPU ran before it.</summary>
    public void ArmResetModel()
    {
        if (_legacy) return;
        Array.Clear(_fm); Array.Clear(_fe); _tscOffset = 0;
    }

    /// <summary>Planted comparator mutants for state the tools cannot reach from outside (--x86armfuzz state mutants): 0 = one bit of FPU physical
    /// register 0's significand, 1 = FPU status C3, 2 = FPU control rounding bit (changes later results), 3 = one bit of XMM0 (models with SSE).</summary>
    public void ArmMutateModel(int what)
    {
        switch (what)
        {
            case 0: _fm[0] ^= 1; break;
            case 1: _fsw ^= 0x4000; break;
            case 2: _fcw ^= 0x400; break;
            case 3: _xmm[0] ^= 1; break;
        }
    }

    /// <summary>The raw lazy-flag fields (only for an arm pair that promises to keep them the same: --strict-lazy).</summary>
    public ulong ArmLazyDigest()
    {
        ulong h = 14695981039346656037UL;
        foreach (uint v in new[] { (uint)_ccOp, _ccDst, _ccDst2, _ccSrc1, _ccSrc2, _ccMask, Flags }) { h ^= v; h *= 1099511628211UL; h ^= h >> 29; }
        return h;
    }
}
