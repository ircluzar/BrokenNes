// x64 megasprint: lane MEM's file (lane L5; first version by lane core, 2026-12-21). Owner: lane Mem (nobody else edits it).
//
// Two things live here:
//   A. THE SHARED LOAD / STORE SERVICES every lane uses (Ctx.Ea / Ctx.MemOperand / Ctx.MemAt / Ctx.MemCan). Their SIGNATURES and their
//      documented register use are part of the core contract (X64Backend.Core.cs, contract 4): the bodies are improved here, a signature
//      changes only through lane core.
//   B. Lane Mem's own forms: PUSH / POP / LEAVE / the stack forms (DK_STKOP) / MOV Sreg (DK_MOVSR, DK_SRMOV).
//
// A. WHAT THE SERVICES DO (every "no" below is a counted interpreter step, never a guess; X64Why in brackets)
//   Compile time (false, c.MemWhy = MemShape; the reasons are counted apart in MemSites and printed with X86_X64COUNT=1):
//   - the segment must be specialised in this region (JitRegion.Spec has its base / span / lo as constants; the dispatcher checks they
//     still hold before every entry). A region without a specialisation (its check failed once: _segSpecOff), a segment that is not
//     usable for writing (JSegOk: a null selector, read-only data, a code segment) or one the front-end did not list (InsSegs):
//     interpreted. The run-time segment values are in managed arrays native code cannot reach: REQUEST to lane core in the report.
//   - paging on: only with the default TLB switches (X86_M8RAM and X86_M8SPL on, X86_TLBHASH off).
//   - a CPU with fewer than 32 address lines (386SX: _amask): the interpreter masks the physical address, native code does not.
//   - a segment whose span is smaller than the access (bytes - 1 &gt; span): the one-compare limit test would wrap.
//   Run time (the guard fails -&gt; c.Restart: the interpreter runs the instruction, raises its faults, walks the page tables):
//   - limit [MemSlow]: a flat segment (lo 0, span 4 GB, base on a page boundary) needs no test with paging on: an access past it also
//     splits the last page of the 4 GB, which the tag test refuses. Win98's expand-down flat segments (base 0, valid from lo &lt;= 64 KB to
//     the top, X86_M7LO) use the second tag set (pages at 64 KB and up only). Any other specialised segment, and every segment with
//     paging off except base 0 / flat, gets the interpreter's LimitOk as one compare: (ea - lo) &gt; span - (bytes - 1).
//   - paging on, the TLB test [MemSlow] is the IL emitter's (I386.Jit.cs Xlat, the M8RAM + M8SPL form): tag[slot of the first byte's
//     page] == page of the LAST byte. A hit means: translation allowed at this CPL (a write: the dirty bit is already set), no page
//     split, plain RAM (no device page, nothing past MemSize). A READ hit has no side effect and the bytes are at
//     Mem[_tlbXaddr[slot] ^ la]. A miss, a split access, a device page: the interpreter.
//   - paging on, a WRITE hit has ONE side effect in the interpreter: TranslateLpgno sets the PTE's dirty bit on EVERY write
//     translation (Mem[_tlbPpte[slot]] |= 40h), also when the TLB entry is cached. The write tag only says the bit was set when the
//     tag was made: a guest that clears the bit in the page table without flushing the TLB and stores again gets it back in the
//     interpreter, and did not in native code (review of lane L5, 2026-12-22: 1 byte of RAM differed). So a native store also tests
//     the PTE's dirty bit [MemSlow] (X86_X64PTED, default on): clear -> restart, the interpreter does the store and sets it. With
//     the bit set the interpreter's OR changes nothing, so the native store is exact. (The interpreter also calls CodeWr1 on the
//     PTE's line: that only drops compiled code, which is not guest state.) X86_X64PTED=0 is the form before the fix, which is
//     what the IL backend's write tags still do (the IL differs from the interpreter there: see the lane report, DECISIONS).
//   - paging off [MemSlow]: the whole access inside plain RAM: la + bytes - 1 &lt; MemSize, and outside A0000-BFFFF when that is device
//     memory (JitRegion.IoMem). (The interpreter tests the first byte only and reads on; the edge cases are its own.)
//   - a write also tests the code marks of the first and last byte's 64-byte lines [CodeLine] (CodeWr): a marked line -&gt; restart, the
//     interpreter does the store and CodeWrite. A native store therefore never changes compiled code. With X86_M7CPG=1 a write tag is
//     never set for a page that ever held code, so the test is left out with paging on (as the IL's StMem).
//   Sizes: 1..64 bytes (one or two code lines, one page). The operand is [RAM + T3].
//
// B. THE FORMS (reference: Push / PopReg / Leave / Pusha / Popa / PushF / PushSeg / LoadSegChecked in I386.Exec.cs and I386.cs)
//   native:  PUSH r / imm and POP r, 16 and 32-bit operand, on a 32-bit stack; LEAVE (both operand sizes) on a 32-bit stack;
//            PUSHA / POPA (both operand sizes) on a 32-bit stack.
//   helper (the interpreter's own function in C#, the block goes on after it; counted as helper calls):
//            PUSHF, PUSH Sreg (DK_STKOP); MOV Ew, Sw (DK_MOVSR); MOV Sw, Ew for DS / ES / FS / GS (DK_SRMOV).
//   interpreted, counted:
//            every stack form on a 16-bit stack (SpMask FFFF) [Declined]: no test in the lane's set runs 32-bit code on a 16-bit stack
//            natively (armfuzz has 32-bit stacks only, SST is 16-bit code, which the backend declines), so it is not proven;
//            ENTER, POP Ev, POPF, POP Sreg, MOV SS: the front-end's DK_INTERP forms [InterpForm] (no DEntry Kind: REQUEST to lane L2).
//   PUSHA / POPA caveat: the front-end's InsSegs does not list SS for DK_STKOP, so in a region with no PUSH / POP / CALL / RET /
//   LEAVE / SS operand SS is not specialised and PUSHA / POPA are a counted exit there (MemShape, SegSs); native with
//   X86_X64LIVESEG once the dispatcher syncs. REQUEST to lane L2 in the report (a one-line patch).
//   Switches (X86_X64DENY names, contract 8): pop, push16, leave, pusha, popa, stkop, movsr, srmov, mem-pgoff (the paging-off path),
//   mem-limit (segments that need the explicit limit test). X86_X64PTED=0: no dirty-bit test under a native store (see above).

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    private sealed unsafe partial class X64Backend
    {
        /// <summary>The native TLB test needs the default TLB switches (see the file header). Paging off needs none of them.</summary>
        internal static readonly bool MemNativeOk = M8Ram && M8Spl;

        /// <summary>Why a memory operand could not be native at compile time (the parts of X64Why.MemShape), per process. Printed at the
        /// end of a run with X86_X64COUNT=1.</summary>
        internal enum MemNo { SpecNone = 0, SegEs, SegCs, SegSs, SegDs, SegFs, SegGs, TlbMode, AddrMask, Span, Size, DenyPgOff, DenyLimit, Stack16, Count }
        internal static readonly long[] MemSites = new long[(int)MemNo.Count];
        /// <summary>Compile-time counts of the services' shapes: [0] paging on / flat, [1] paging on / 64 KB-and-up tags, [2] paging on /
        /// explicit limit, [3] paging off, [4] a live segment (X86_X64LIVESEG); + 5 for a write.</summary>
        internal static readonly long[] MemShapes = new long[10];
        /// <summary>Of MemSites: the refusals of a ModRM operand (MemOperand); the rest are stack forms and MemAt / MemCan callers.</summary>
        internal static long MemModrmNo;

        // ---- the PTE dirty bit under a native store (see the file header). _tlbPpte (the physical address of each TLB slot's PTE)
        // is a managed array that lives as long as its CPU: it is pinned once per CPU and its address is a constant in that CPU's
        // code (a block runs only on the CPU it was compiled for: Ctx.Cpu, contract "what is fixed for its life may be read").
        internal static readonly bool PteDirtyOn = Environment.GetEnvironmentVariable("X86_X64PTED") != "0";
        private sealed class PtePin { public GCHandle H; ~PtePin() { if (H.IsAllocated) H.Free(); } }
        private static readonly ConditionalWeakTable<I386, PtePin> _ptePins = new();
        private static nint PtePtr(I386 cpu) => _ptePins.GetValue(cpu, c => new PtePin { H = GCHandle.Alloc(c._tlbPpte, GCHandleType.Pinned) }).H.AddrOfPinnedObject();
        /// <summary>Compile-time count of native store operands that carry the dirty-bit test.</summary>
        internal static long PteDirtySites;
        /// <summary>X86_X64COUNT only (lane C1-core): how many times native code RAN the dirty-bit test (native memory: blocks increment it).</summary>
        internal static readonly long* PteDirtyRun = (long*)NativeMemory.AllocZeroed(sizeof(long));

        // ---- CPG200 (X86_M7CPG=2, default off; I386.cs M7Cpg2 / CpgTagSet / CodePageNew; reports/CPG200.md): with X86_M7CPG a store's
        // write-tag hit says "no code on this page" and the code-line tests are left out (as =1). With =2 a store that misses the tag
        // goes to an out-of-line stub (CpgCold): if the slot holds page | CpgCode (write allowed at this level, the page holds code) the
        // stub translates, tests the dirty bit and the code lines and comes back; else the interpreter, as with =1.
        internal static readonly bool Cpg2On = M7Cpg2;
        /// <summary>X86_M7CPG=2,count: [0] write-tag hits, [1] misses that found the marked tag (a writable code page), [2] of them stayed native (native memory).</summary>
        internal static readonly bool CpgCount = M7Cpg2 && (Environment.GetEnvironmentVariable("X86_M7CPG") ?? "").Contains("count");
        internal static readonly long* CpgRun = (long*)NativeMemory.AllocZeroed(3 * sizeof(long));
        internal static long CpgSites; private static int _cpgExitHook;
        internal static string CpgSummary() => !M7Cpg ? "" :
            $"; X86_M7CPG={M7CpgMode}" + (!M7Cpg2 ? "" : $": {(GuardForce || RunsOn ? "NO MISS STUBS (X86_X64GUARD=force or X86_X64RUNS is set: compiled as X86_M7CPG=1), " : "")}{Interlocked.Read(ref CpgSites)} store sites with a miss stub, pages that became code pages {CpgPages}, write tags marked by them {CpgMarks}, marked tags set {CpgSets}" +
            (CpgCount ? $", hits {CpgRun[0]}, misses on a writable code page {CpgRun[1]} (stayed native {CpgRun[2]}, to the interpreter by a marked code line or a clear dirty bit {CpgRun[1] - CpgRun[2]})" : "")) + (CpgMut != 0 ? $", PLANTED ERROR {CpgMut}" : "");

        // ---- live segments (X86_X64LIVESEG=1, default off): a segment that is NOT specialised in the region (the region has no
        // specialisation at all after its check failed once, or the segment was not usable when the region was built) is tested at
        // run time against a per-CPU record of what the IL's JSegLoad computes: usable for writing / for reading, base, span, lo, and
        // the stack mask. The record is native memory; its address is in the X-record at +152 (XSeg). It is filled by MemSegSync,
        // which THE DISPATCHER must call before every entry and after every helper (lane core's file: REQUEST in the report, with the
        // two lines). Until it does, XSeg stays 0 and every live operand restarts in the interpreter (exact, counted as MemSlow).
        internal const int XSeg = 152;
        internal const int SrOk = 0, SrRd = 4, SrSpm = 8, SrGen = 12, SrMode = 16, SrValid = 20, SrBase = 24, SrSpan = 48, SrLo = 72, SrSize = 96;
        internal static readonly bool LiveSegOn = Environment.GetEnvironmentVariable("X86_X64LIVESEG") == "1";
        private sealed class SegRec { public nint P; ~SegRec() { if (P != 0) NativeMemory.Free((void*)P); } }
        private static readonly ConditionalWeakTable<I386, SegRec> _segRecs = new();
        /// <summary>Calls of MemSegSync / the ones that had to recompute the record.</summary>
        internal static long SegSyncs, SegSyncFills;

        // ---- S200 row 2 step A0 (X86_X64SEGPART=1, default off; =check: test mode): when only SegGen moved (PE and VM as they were),
        // MemSegSync recomputes only the segments whose register really changed, and LinkSpecOk (lane Link) forgets only the
        // specialisations that use one of them. Exact because everything the record holds for segment s (JSegOk, JSegRdOk, SegBase,
        // JSegSpan, JSegLo) is a function of that segment's selector, base, limit and flags, plus PE and VM, which are in the key
        // (and X86_NOEXPANDDOWN / X86_NORDSEG, fixed for the process): the IL prologue's own per-segment memo (JSegLoad, X86_NOSEGMEMO2)
        // rests on the same fact. The record keeps a copy of the four inputs per segment after lane S3's fields (SpIn).
        // =check: after every partial sync the whole record is computed again and compared; after every remembered LinkSpecOk "yes"
        // the full test runs too. A difference is counted and printed (LOUD), and the full values win.
        internal static readonly int SegPart = SegPartSay();
        private static int SegPartSay()
        {
            string? v = Environment.GetEnvironmentVariable("X86_X64SEGPART");
            if (v is null or "" or "0") return 0;
            if (v is not ("1" or "check")) throw new InvalidOperationException($"X86_X64SEGPART: unknown value '{v}' (1, check)");
            Console.Error.WriteLine($"x86 x64 backend: X86_X64SEGPART={v}: per-segment record sync and per-segment LinkSpecOk memo (S200 row 2 step A0){(v == "check" ? "; CHECK MODE: every partial result is compared with the full one (slower)" : "")}");
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.Error.WriteLine(SegPartSummary());
            return v == "check" ? 2 : 1;
        }
        internal const int SpIn = SxSize, SpSize = SxSize + 96;
        /// <summary>Partial syncs / segments they recomputed / check compares / check differences (record, LinkSpecOk memo).</summary>
        internal static long SegSyncParts, SegSyncSegs, SegPartChecks, SegPartBad, SegPartLinkParts, SegPartLinkKept, SegPartLinkChecks, SegPartLinkBad;
        internal static string SegPartSummary() => $"x86 x64 segpart (X86_X64SEGPART={(SegPart == 2 ? "check" : "1")}): record syncs {SegSyncs}, full recomputes {SegSyncFills}, partial syncs {SegSyncParts} with {SegSyncSegs} segments recomputed ({(SegSyncParts > 0 ? (double)SegSyncSegs / SegSyncParts : 0):F3} each); LinkSpecOk: memo kept in part {SegPartLinkParts} times ({SegPartLinkKept} remembered specialisations kept), full segment tests {LinkN[LnSpecFull]}; check mode: record compares {SegPartChecks}, DIFFERENCES {SegPartBad}; memo compares {SegPartLinkChecks}, DIFFERENCES {SegPartLinkBad}";
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void MemSegOne(I386 cpu, byte* r, int s, ref uint ok, ref uint rd)
        {
            uint bit = 1u << s; ok &= ~bit; rd &= ~bit;
            if (cpu.JSegOk(s)) { ok |= bit; rd |= bit; }
            else if (cpu.JSegRdOk(s)) rd |= bit;
            *(uint*)(r + SrBase + 4 * s) = cpu.SegBase[s]; *(uint*)(r + SrSpan + 4 * s) = cpu.JSegSpan(s); *(uint*)(r + SrLo + 4 * s) = cpu.JSegLo(s);
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void MemSegPartCheck(I386 cpu, byte* r, uint ok, uint rd)
        {
            SegPartChecks++;
            byte* t = stackalloc byte[SrSize]; uint ok2 = 0, rd2 = 0;
            for (int s = 0; s < 6; s++) MemSegOne(cpu, t, s, ref ok2, ref rd2);
            bool same = ok == ok2 && rd == rd2 && new ReadOnlySpan<byte>(r + SrBase, 72).SequenceEqual(new ReadOnlySpan<byte>(t + SrBase, 72));
            if (same) return;
            if (SegPartBad++ < 8) Console.Error.WriteLine($"*** x86 x64 segpart CHECK: the partial record DIFFERS from the full one (ok {ok:X2} / {ok2:X2}, rd {rd:X2} / {rd2:X2}, SegGen {cpu.SegGen}): the full values are taken ***");
            Unsafe.CopyBlockUnaligned(r + SrBase, t + SrBase, 72); *(uint*)(r + SrOk) = ok2; *(uint*)(r + SrRd) = rd2;
        }

        /// <summary>The CPU's segment record is made current (see above). For the dispatcher: before a native entry, and after a helper
        /// that returned HOk. Cheap when nothing changed (SegGen, PE, VM: the IL's JSegLoad memo key).</summary>
        internal static void MemSegSync(I386 cpu, byte* h)
        {
            byte* r = *(byte**)(h + XSeg);
            if (r == null)
            {
                var rec = _segRecs.GetValue(cpu, _ => new SegRec { P = (nint)NativeMemory.AllocZeroed((nuint)(SegLdOn ? SlSize + 64 : SySize)) }   /* W3-S3: SxSize = SrSize + lane S3's fields; P200: + the per-segment inputs (SpIn); W3-B2: + lane B2's two fields (SyCpl, SyIntr); SEGLOAD: + its part, which starts from SySize */);
                r = (byte*)(SegLdOn ? rec.P + 63 & ~63 : rec.P); *(nint*)(h + XSeg) = (nint)r;   // SEGLOAD: longer, 64-byte aligned
                if (SegLdOn) SegLdInit(cpu, r);
            }
            SegSyncs++;
            *(uint*)(r + SrSpm) = cpu._spm;
            uint mode = ((cpu._h.Flags >> 16) & 2) | (cpu.Cr0 & 1);
            if (*(uint*)(r + SrValid) != 0 && *(uint*)(r + SrGen) == cpu.SegGen && *(uint*)(r + SrMode) == mode) return;
            SegSyncFills++;
            long t0p = T0Probe ? T0Now() : 0;   // P200 T0: the recompute alone
            uint ok = 0, rd = 0;
            if (SegPart != 0)
            {   // S200 row 2 step A0 (see SegPart)
                uint[] sel = cpu.SegSel, bas = cpu.SegBase, lim = cpu.SegLimit, fl = cpu.SegFlags;
                bool part = *(uint*)(r + SrValid) != 0 && *(uint*)(r + SrMode) == mode;
                if (part) { ok = *(uint*)(r + SrOk); rd = *(uint*)(r + SrRd); SegSyncParts++; SegSyncFills--; }
                for (int s = 0; s < 6; s++)
                {
                    uint* q = (uint*)(r + SpIn + 16 * s);
                    if (part && q[0] == sel[s] && q[1] == bas[s] && (q[2] == lim[s] || MemMut == 19) && q[3] == fl[s]) continue;
                    q[0] = sel[s]; q[1] = bas[s]; q[2] = lim[s]; q[3] = fl[s];
                    if (part) SegSyncSegs++;
                    if (part && MemMut == 20) { uint o1 = ok, r1 = rd; MemSegOne(cpu, r, s, ref ok, ref rd); ok |= o1; rd |= r1; }   // (planted: a segment never loses a bit)
                    else MemSegOne(cpu, r, s, ref ok, ref rd);
                }
                if (part && SegPart == 2) { *(uint*)(r + SrOk) = ok; *(uint*)(r + SrRd) = rd; MemSegPartCheck(cpu, r, ok, rd); ok = *(uint*)(r + SrOk); rd = *(uint*)(r + SrRd); }
            }
            else
            for (int s = 0; s < 6; s++)
            {
                if (cpu.JSegOk(s)) { ok |= 1u << s; rd |= 1u << s; }
                else if (cpu.JSegRdOk(s)) rd |= 1u << s;
                *(uint*)(r + SrBase + 4 * s) = cpu.SegBase[s]; *(uint*)(r + SrSpan + 4 * s) = cpu.JSegSpan(s); *(uint*)(r + SrLo + 4 * s) = cpu.JSegLo(s);
            }
            *(uint*)(r + SrOk) = ok; *(uint*)(r + SrRd) = rd; *(uint*)(r + SrGen) = cpu.SegGen; *(uint*)(r + SrMode) = mode; *(uint*)(r + SrValid) = 1;
            if (T0Probe) { T0SegT[T0Cur] += T0Now() - t0p; T0SegC[T0Cur]++; }
        }

        // ---- P200 codegen probes (X86_X64MEMPROBE=a,b,..., diagnostics, default off; with paging on only). Every one is exact: guards
        // that already pass are emitted again, or counters in the probe's own native memory are updated; no guest state, no exit changes.
        //   xl2   the read translation's 9 instructions twice, on the address's own dependency chain (the second XOR with the table
        //         word gives the linear address back, then the real sequence follows): what all translation work costs at most
        //   xl2f  the same, off the chain (the table word is loaded and dropped): the part that is not latency
        //   sg2   the store guards twice (PTE dirty bit: 4 instructions; the code-line marks: 9)
        //   pg    count only: per base register, how often an access is on the page of the previous access through that register
        internal static readonly string MemProbe = MemProbeSay();
        internal static readonly bool MpXl2 = MpHas("xl2"), MpXl2f = MpHas("xl2f"), MpSg2 = MpHas("sg2"), MpPg = MpHas("pg");
        private static bool MpHas(string t) => Array.IndexOf(MemProbe.Split(','), t) >= 0;
        internal const int MpClasses = 12, MpLast = 0, MpTot = 128, MpHit = MpTot + 2 * MpClasses * 8;
        internal static readonly byte* MpStat = (byte*)NativeMemory.AllocZeroed(1024);
        private static string MemProbeSay()
        {
            string v = Environment.GetEnvironmentVariable("X86_X64MEMPROBE") ?? "";
            if (v == "") return v;
            foreach (string t in v.Split(',')) if (t is not ("xl2" or "xl2f" or "sg2" or "pg")) throw new InvalidOperationException($"X86_X64MEMPROBE: unknown probe '{t}' (xl2, xl2f, sg2, pg)");
            Console.Error.WriteLine($"x86 x64 backend: X86_X64MEMPROBE={v}: P200 codegen probes in every native memory operand (diagnostics: this run is SLOWER, its hashes are unchanged)");
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.Error.WriteLine(MemProbeSummary());
            return v;
        }
        internal static string MemProbeSummary()
        {
            var sb = new System.Text.StringBuilder($"x86 x64 memprobe ({MemProbe}): operand sites with xl2 {Interlocked.Read(ref MpSites[0])}, xl2f {Interlocked.Read(ref MpSites[1])}, sg2 {Interlocked.Read(ref MpSites[2])}, pg {Interlocked.Read(ref MpSites[3])}");
            if (!MpPg) return sb.ToString();
            string[] nm = { "eax", "ecx", "edx", "ebx", "esp", "ebp", "esi", "edi", "indexed", "absolute", "stack-form", "other" };
            long[] sum = new long[4];
            for (int c = 0; c < MpClasses; c++)
            {
                long rt = *(long*)(MpStat + MpTot + 16 * c), wt = *(long*)(MpStat + MpTot + 16 * c + 8), rh = *(long*)(MpStat + MpHit + 16 * c), wh = *(long*)(MpStat + MpHit + 16 * c + 8);
                sum[0] += rt; sum[1] += wt; sum[2] += rh; sum[3] += wh;
                if (rt + wt == 0) continue;
                sb.AppendLine(); sb.Append($"x86 x64 memprobe pg  {nm[c]}: reads {rt} same-page {rh} ({(rt > 0 ? 100.0 * rh / rt : 0):F2}%), writes {wt} same-page {wh} ({(wt > 0 ? 100.0 * wh / wt : 0):F2}%)");
            }
            sb.AppendLine(); sb.Append($"x86 x64 memprobe pg  ALL: reads {sum[0]} same-page {sum[2]} ({(sum[0] > 0 ? 100.0 * sum[2] / sum[0] : 0):F2}%), writes {sum[1]} same-page {sum[3]} ({(sum[1] > 0 ? 100.0 * sum[3] / sum[1] : 0):F2}%) (stack-form shares ESP's last page; paging-on operands only; a block left in the middle of an instruction and run again by the interpreter is counted as it ran natively)");
            return sb.ToString();
        }
        internal static readonly long[] MpSites = new long[4];

        private static int _memExitHook;
        /// <summary>X86_X64MEMMUT=n (TEST ONLY, default 0 = none): one planted error in this file's code, to show that the lane's tests
        /// catch it (the report lists them). 1 POP into the neighbouring register, 2 PUSH r16 stores 4 bytes, 3 LEAVE leaves ESP one
        /// short, 4 PUSHA stores EDI and ESI swapped, 5 POPA loads the ESP image too, 6 paging off: no device-window test, 7 no limit
        /// test, 8 no code-line test under a store, 9 a write tests the read tags, 10 MOV Sreg does not leave a block whose segment
        /// changed, 11 MOV r32, Sreg keeps the register's high word, 12 the tag is compared with the FIRST byte's page (a split access
        /// passes), 13 PUSH ESP stores the new ESP, 14 POP ESP adds 4 after the load, 15 PUSH imm stores imm + 1, 16 paging off: no
        /// end-of-RAM test, 17 live segments: no limit test, 18 no PTE dirty-bit test under a store (= X86_X64PTED=0), 19 X86_X64SEGPART: a
        /// segment whose limit alone changed is not recomputed, 20 X86_X64SEGPART: a recomputed segment keeps its old usable bits.</summary>
        internal static readonly int MemMut = int.TryParse(Environment.GetEnvironmentVariable("X86_X64MEMMUT"), out int mm) ? mm : 0;

        private static void MemCountNo(MemNo why)
        {
            Interlocked.Increment(ref MemSites[(int)why]);
            if (CountOn && Interlocked.Exchange(ref _memExitHook, 1) == 0) AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.Error.WriteLine(MemSummary());
        }

        /// <summary>One line: the compile-time reasons behind MemShape and the shapes of the native operands.</summary>
        internal static string MemSummary()
        {
            var sb = new System.Text.StringBuilder("x86 x64 mem: operands refused at compile time (MemShape) by reason:");
            bool any = false;
            for (int i = 0; i < (int)MemNo.Count; i++) { long v = Interlocked.Read(ref MemSites[i]); if (v != 0) { sb.Append($" {(MemNo)i}={v}"); any = true; } }
            if (!any) sb.Append(" none");
            sb.Append($" (ModRM operands {Interlocked.Read(ref MemModrmNo)} of them)");
            sb.Append($"; PTE dirty-bit test (X86_X64PTED): {(PteDirtyOn ? "on" : "OFF")}, {Interlocked.Read(ref PteDirtySites)} store sites{(CountOn ? $", the test ran {*PteDirtyRun} times" : "")}");
            sb.Append(CpgSummary());
            sb.Append($"; native operands by shape (read/write): flat {Interlocked.Read(ref MemShapes[0])}/{Interlocked.Read(ref MemShapes[5])}, hi-tags {Interlocked.Read(ref MemShapes[1])}/{Interlocked.Read(ref MemShapes[6])}, limit-test {Interlocked.Read(ref MemShapes[2])}/{Interlocked.Read(ref MemShapes[7])}, paging-off {Interlocked.Read(ref MemShapes[3])}/{Interlocked.Read(ref MemShapes[8])}, live-segment {Interlocked.Read(ref MemShapes[4])}/{Interlocked.Read(ref MemShapes[9])}");
            if (LiveSegOn) sb.Append($"; X86_X64LIVESEG: record syncs {SegSyncs} (recomputed {SegSyncFills}){(SegSyncs == 0 ? " - THE DISPATCHER DOES NOT SYNC: every live operand restarts in the interpreter" : "")}");
            return sb.ToString();
        }

        internal sealed partial class Ctx
        {
            /// <summary>dst = the effective address of this instruction's ModRM memory operand (the IL's `ea`): Disp + base + (index &lt;&lt; scale),
            /// 32-bit wrap, 16-bit addressing masked to FFFF; + `add` (a constant folded in, 32-bit addressing only). Changes the host flags
            /// only in the index-without-base form. dst: a temporary (T3 for MemAt).</summary>
            public void Ea(X64R dst, uint add = 0)
            {
                var e = E;
                int disp = unchecked((int)(e.Disp + (e.A16 ? 0 : add)));
                bool b = e.Base < 8, x = e.Index < 8;
                if (b && x) A.Lea(4, dst, new X64M(G(e.Base), G(e.Index), 1 << e.Scale, disp));
                else if (b) A.Lea(4, dst, new X64M(G(e.Base), disp));
                else if (x && e.Scale == 0) A.Lea(4, dst, new X64M(G(e.Index), disp));
                else if (x) { A.MovRR(4, dst, G(e.Index)); A.ShiftRI(X64Sh.Shl, 4, dst, e.Scale); if (disp != 0) A.AluRI(X64Alu.Add, 4, dst, disp); }
                else A.MovRI(4, dst, (uint)disp);
                if (e.A16) { A.MovzxRR(4, dst, 2, dst); if (add != 0) A.AluRI(X64Alu.Add, 4, dst, unchecked((int)add)); }
            }

            /// <summary>
            /// This instruction's ModRM memory operand of `bytes` (1..64; 1, 2, 4, 8 are the usual ones), for reading or (write = true)
            /// reading and writing. True: the guards are emitted (failure -> c.Restart) and <paramref name="m"/> = [RAM + T3] is the operand;
            /// T3 = its physical address until the handler ends. False: `return c.Interp(c.MemWhy)`. Clobbers T1, T2, T3 and the host flags;
            /// T0 and every guest register are untouched. Call it before the instruction's first guest-visible write.
            /// </summary>
            public bool MemOperand(int bytes, bool write, out X64M m)
            {
                m = default;
                if (!Mem) throw new InvalidOperationException("x64: MemOperand on an instruction without a memory operand");
                int no = MemNoOf(E.Seg, out _);
                if (no >= 0) { if (MemNoCount(no)) Interlocked.Increment(ref MemModrmNo); return false; }   // (counted here: MemAt is not reached)
                Ea(T3);
                _mpCls = E.Index < 8 ? 8 : E.Base < 8 ? E.Base : 9;   // P200 probe pg (a field nobody else reads)
                return MemAt(T3, E.Seg, bytes, write, out m);
            }

            /// <summary>Can [seg : ...] be a native operand in this region at all? (compile time; sets MemWhy. A "no" is counted by its
            /// reason, once per instruction and reason: the caller sends the instruction to the interpreter without reaching MemAt.)</summary>
            public bool MemCan(int seg) { int no = MemNoOf(seg, out _); if (no >= 0) MemNoCount(no); return no < 0; }

            private int _memNoK = -1; private long _memNoSeen;
            /// <summary>Counts a compile-time refusal by reason, once per instruction and reason (MemCan and MemAt may both be asked).
            /// True: counted now.</summary>
            private bool MemNoCount(int no)
            {
                if (_memNoK != K) { _memNoK = K; _memNoSeen = 0; }
                if ((_memNoSeen >> no & 1) != 0) return false;
                _memNoSeen |= 1L << no; MemCountNo((MemNo)no);
                return true;
            }

            /// <summary>-1, or why [seg : ...] cannot be native in this region. live: through the run-time segment record (X86_X64LIVESEG).</summary>
            private int MemNoOf(int seg, out bool live)
            {
                MemWhy = X64Why.MemShape; live = false;
                var sp = R.Spec;
                if ((uint)seg >= 6) return (int)MemNo.SegEs + Math.Clamp(seg, 0, 5);
                if (R.Pg && !MemNativeOk) return (int)MemNo.TlbMode;
                if (Cpu != null && Cpu._amask != 0xffffffffu) return (int)MemNo.AddrMask;
                if (sp != null && (sp.Mask >> seg & 1) != 0) return -1;
                if (LiveSegOn) { live = true; return -1; }
                return sp == null ? (int)MemNo.SpecNone : (int)MemNo.SegEs + seg;
            }

            /// <summary>
            /// [SS : ea] for a stack form (PUSH, POP, CALL, RET, LEAVE ...) on a 32-bit stack: ea (T3) = the offset, which needs no mask.
            /// As MemAt, plus the stack-size test: a region specialised for a 16-bit stack says no (MemWhy = Declined: not proven, see
            /// the file header); with a live SS the mask is tested at run time. False: `return c.Interp(c.MemWhy)`.
            /// </summary>
            public bool MemStack(X64R ea, int bytes, bool write, out X64M m)
            {
                m = default;
                var sp = R.Spec;
                if (sp != null && sp.Spm != 0xffffffffu) { MemNoCount((int)MemNo.Stack16); MemWhy = X64Why.Declined; return false; }
                _mpCls = 10;   // P200 probe pg
                return MemAtCore(ea, SEG_SS, bytes, write, true, out m);
            }

            /// <summary>
            /// [seg : ea] for an offset that is already in `ea` (which must be T3; it becomes the physical address). Otherwise as MemOperand.
            /// For the stack: ea = (ESP + n) &amp; SpMask (the mask is Spec.Spm; with FFFFFFFF no masking is needed).
            /// </summary>
            public bool MemAt(X64R ea, int seg, int bytes, bool write, out X64M m) => MemAtCore(ea, seg, bytes, write, false, out m);

            private int _mpCls = 11;
            private bool MemAtCore(X64R ea, int seg, int bytes, bool write, bool stack, out X64M m)
            {
                m = default;
                int mpCls = _mpCls; _mpCls = 11; bool rf2 = RfSecond();   // (lane REFILL: the instruction's second access?)
                if (ea != T3) throw new ArgumentException("x64: MemAt's offset register is T3");
                if (bytes < 1 || bytes > 64) throw new ArgumentException("x64: MemAt bytes (1..64)");
                int no = MemNoOf(seg, out bool live);
                if (no >= 0) { MemNoCount(no); return false; }
                var sp = R.Spec; int cpJoin = -1;
                uint bs = live ? 0 : sp!.Base[seg], span = live ? 0 : sp!.Span[seg], lo = live ? 0 : sp!.Lo[seg];
                if (!live && span < (uint)(bytes - 1)) { MemNoCount((int)MemNo.Span); return false; }       // (the one-compare limit test would wrap)
                bool pg = R.Pg;
                bool flat = !live && lo == 0 && span == 0xffffffffu && (pg ? (bs & 0xfff) == 0 : bs == 0);     // (paging off: nothing but the RAM test catches the 4 GB wrap, and only with base 0)
                bool hi = !live && pg && M7Lo && !M7LoMut && bs == 0 && lo != 0 && lo <= LoPages << 12 && lo + span == 0xffffffffu;
                if (!pg)
                {
                    if (R.MemSize < 0x100000 || R.MemSize > 0x80000000u) { MemNoCount((int)MemNo.Size); return false; }
                    if (Denied("mem-pgoff")) { MemNoCount((int)MemNo.DenyPgOff); MemWhy = X64Why.Denied; return false; }
                }
                if (!live && !flat && !hi && Denied("mem-limit")) { MemNoCount((int)MemNo.DenyLimit); MemWhy = X64Why.Denied; return false; }
                Interlocked.Increment(ref MemShapes[(live ? 4 : !pg ? 3 : flat ? 0 : hi ? 1 : 2) + (write ? 5 : 0)]);
                if (live)
                {   // the segment as it is NOW, from the CPU's record (MemSegSync): no record, not usable for this access (JSegOk / JSegRdOk),
                    // a 16-bit stack, or past the limit -> the interpreter
                    A.MovRM(8, T1, St(XSeg)); A.TestRR(8, T1, T1);
                    GuardJcc(X64Cc.E, X64Why.MemSlow);
                    A.TestMI(4, new X64M(T1, write ? SrOk : SrRd), 1 << seg);
                    GuardJcc(X64Cc.E, X64Why.MemSlow);
                    if (stack) { A.AluMI(X64Alu.Cmp, 4, new X64M(T1, SrSpm), -1); GuardJcc(X64Cc.NE, X64Why.MemSlow); }
                    // LimitOk as (ea - lo) + (bytes - 1) <= span, the add without a carry (a span smaller than the access fails here too)
                    A.MovRR(4, T2, ea); A.AluRM(X64Alu.Sub, 4, T2, new X64M(T1, SrLo + 4 * seg));
                    if (bytes > 1) { A.AluRI(X64Alu.Add, 4, T2, bytes - 1); GuardJcc(X64Cc.B, X64Why.MemSlow); }
                    if (MemMut != 17) { A.AluRM(X64Alu.Cmp, 4, T2, new X64M(T1, SrSpan + 4 * seg)); GuardJcc(X64Cc.A, X64Why.MemSlow); }
                    A.AluRM(X64Alu.Add, 4, ea, new X64M(T1, SrBase + 4 * seg));                       // la
                }
                else if (!flat && !hi && MemMut != 7)
                {   // the interpreter's limit test (LimitOk), as the IL's LimitCheckNow: (ea - lo) > span - (bytes - 1) -> the interpreter raises it
                    X64R t = ea;
                    if (lo != 0) { A.Lea(4, T2, new X64M(ea, unchecked((int)(0u - lo)))); t = T2; }
                    A.AluRI(X64Alu.Cmp, 4, t, unchecked((int)(span - (uint)(bytes - 1))));
                    GuardJcc(X64Cc.A, X64Why.MemSlow);
                }
                if (bs != 0) A.AluRI(X64Alu.Add, 4, ea, unchecked((int)bs));                       // la (32-bit wrap, as the interpreter's uint)
                if (pg)
                {
                    int tagDisp = ((write && MemMut != 9 ? 1 : 0) + (hi ? 4 : 0)) * TlbSize * 4;                     // [(user * 2 + write) * TlbSize + slot]; + 4 * TlbSize: 64 KB and up
                    if (MpPg)
                    {   // P200 probe pg: same page as the previous access through this base register? (ea = the linear address here)
                        Interlocked.Increment(ref MpSites[3]);
                        int li = mpCls == 10 ? 4 : mpCls, ci = 16 * mpCls + (write ? 8 : 0);
                        A.MovRI64(T2, (long)(nint)MpStat);
                        A.MovRR(4, T1, ea); A.ShiftRI(X64Sh.Shr, 4, T1, 12); A.AluRI(X64Alu.Add, 4, T1, 1);   // (page + 1: the zeroed block never matches page 0)
                        A.AluRM(X64Alu.Cmp, 4, T1, new X64M(T2, MpLast + 4 * li)); A.MovMR(4, new X64M(T2, MpLast + 4 * li), T1);
                        A.SetccR(X64Cc.E, T1); A.MovzxRR(4, T1, 1, T1);
                        A.AluMR(X64Alu.Add, 8, new X64M(T2, MpHit + ci), T1); A.AluMI(X64Alu.Add, 8, new X64M(T2, MpTot + ci), 1);
                    }
                    if (MpXl2 || MpXl2f)
                    {   // P200 probe xl2 / xl2f: the translation once more before the real one (same guard; ea is the linear address again after it)
                        Interlocked.Increment(ref MpSites[MpXl2 ? 0 : 1]);
                        A.MovRR(4, T2, ea); A.ShiftRI(X64Sh.Shr, 4, T2, 12);
                        if (bytes > 1 && MemMut != 12) { A.Lea(4, T1, new X64M(ea, bytes - 1)); A.ShiftRI(X64Sh.Shr, 4, T1, 12); }
                        else A.MovRR(4, T1, T2);
                        A.AluRI(X64Alu.And, 4, T2, TlbSize - 1);
                        A.AluRM(X64Alu.Cmp, 4, T1, new X64M(X64Map.Tlb, T2, 4, tagDisp));
                        GuardJcc(X64Cc.NE, X64Why.MemSlow);
                        A.MovRM(8, T1, St(XTlbX));
                        if (MpXl2) { A.AluRM(X64Alu.Xor, 4, ea, new X64M(T1, T2, 4)); A.AluRM(X64Alu.Xor, 4, ea, new X64M(T1, T2, 4)); }
                        else A.MovRM(4, T1, new X64M(T1, T2, 4));
                    }
                    A.MovRR(4, T2, ea); A.ShiftRI(X64Sh.Shr, 4, T2, 12);                              // the first byte's page
                    if (bytes > 1 && MemMut != 12) { A.Lea(4, T1, new X64M(ea, bytes - 1)); A.ShiftRI(X64Sh.Shr, 4, T1, 12); }   // the last byte's page (32-bit wrap)
                    else A.MovRR(4, T1, T2);
                    A.AluRI(X64Alu.And, 4, T2, TlbSize - 1);                                          // the slot
                    A.AluRM(X64Alu.Cmp, 4, T1, new X64M(X64Map.Tlb, T2, 4, tagDisp));
                    if (write && Cpg2On && MemMut != 9 && !GuardForce && !RunsOn)
                    {   // (not with X86_X64GUARD=force: nothing may complete natively; not with the per-run clock X86_X64RUNS: its cold-stub
                        // rules were never proven for a stub that comes back. Both then compile exactly as X86_M7CPG=1, and CpgSummary says so)   // CPG200 (X86_M7CPG=2): a miss goes out of line (CpgCold) with ea = the linear address, T1 = the last byte's page,
                        // T2 = the slot; the stub comes back to cpJoin with ea = the physical address and every test of a store passed
                        Interlocked.Increment(ref CpgSites);
                        int miss = A.NewLabel(), join = cpJoin = A.NewLabel(), rs = Restart(X64Why.MemSlow), rc = Restart(X64Why.CodeLine), k = K;
                        nint ptes = PteDirtyOn && MemMut != 18 && Cpu != null ? PtePtr(Cpu) : 0; int missDisp = (1 + (hi && CpgMut != 40 ? 4 : 0)) * TlbSize * 4;
                        A.Jcc(X64Cc.NE, miss);
                        if (CpgCount && Interlocked.Exchange(ref _cpgExitHook, 1) == 0) AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.Error.WriteLine("x86 x64 cpg" + CpgSummary());
                        if (CpgCount) { A.MovRI64(T1, (long)CpgRun); A.IncM(8, new X64M(T1)); }   // (T1 is loaded again below)
                        _cpgCold.Add((k, rs, () =>
                        {
                            A.Bind(miss);
                            if (CpgMut == 38) { A.MovRR(4, T1, ea); A.ShiftRI(X64Sh.Shr, 4, T1, 12); }   // (planted error 38, TEST ONLY: the first byte's page)
                            A.AluRI(X64Alu.Or, 4, T1, unchecked((int)CpgCode));
                            A.AluRM(X64Alu.Cmp, 4, T1, new X64M(X64Map.Tlb, T2, 4, missDisp));           // the marked write tag: write allowed here, the page holds code
                            A.Jcc(X64Cc.NE, rs);
                            A.MovRM(8, T1, St(XTlbX));
                            A.AluRM(X64Alu.Xor, 4, ea, new X64M(T1, T2, 4));                             // the physical address
                            if (ptes != 0 && CpgMut != 37)
                            {   // the PTE's dirty bit, as on the hit path
                                A.MovRI(8, T1, ptes);
                                A.MovRM(4, T1, new X64M(T1, T2, 4));
                                A.TestMI(1, new X64M(X64Map.Mem, T1, 1), 0x40);
                                A.Jcc(X64Cc.E, rs);
                            }
                            if (CpgCount) { A.MovRI64(T1, (long)(CpgRun + 1)); A.IncM(8, new X64M(T1)); }
                            if (MemMut != 8 && CpgMut != 39)
                            {   // no compiled code on the lines the store touches: else the interpreter does it, with CodeWrite
                                A.MovRM(8, T1, St(HotState.OfsCodeMark));
                                A.MovRR(4, T2, ea); A.ShiftRI(X64Sh.Shr, 4, T2, 6);
                                A.AluMI(X64Alu.Cmp, 1, new X64M(T1, T2, 1), 0);
                                A.Jcc(X64Cc.NE, rc);
                                if (bytes > 1 && CpgMut != 44)   // (REV-CPG200 planted error 44, TEST ONLY: the store's last code line is not tested)
                                {
                                    A.Lea(4, T2, new X64M(ea, bytes - 1)); A.ShiftRI(X64Sh.Shr, 4, T2, 6);
                                    A.AluMI(X64Alu.Cmp, 1, new X64M(T1, T2, 1), 0);
                                    A.Jcc(X64Cc.NE, rc);
                                }
                            }
                            if (CpgCount) { A.MovRI64(T1, (long)(CpgRun + 2)); A.IncM(8, new X64M(T1)); }
                            A.Jmp(join);
                        }));
                    }
                    else
                    cpJoin = RfMiss(bytes, write, hi, rf2);   // lane REFILL (both switches off: GuardJcc(NE, MemSlow) and -1)
                    A.MovRM(8, T1, St(XTlbX));
                    A.AluRM(X64Alu.Xor, 4, ea, new X64M(T1, T2, 4));                                  // the physical address (upper half 0)
                    for (int mp = MpSg2 ? 0 : 1; mp < 2; mp++)   // (P200 probe sg2: twice; T2 = the slot both times)
                    if (write && PteDirtyOn && MemMut != 18 && Cpu != null)
                    {   // the PTE's dirty bit is still set (the interpreter sets it on every write translation): else the interpreter.
                        // T2 = the slot; the PTE is inside RAM (TlbRefill reads it through PRead32Safe)
                        Interlocked.Increment(ref PteDirtySites);
                        if (CountOn) { A.MovRI64(T1, (long)PteDirtyRun); A.IncM(8, new X64M(T1)); }   // (lane C1-core: T1 is loaded again below; the host flags are the test's own)
                        A.MovRI(8, T1, PtePtr(Cpu));
                        A.MovRM(4, T1, new X64M(T1, T2, 4));                                            // _tlbPpte[slot] (zero-extended)
                        A.TestMI(1, new X64M(X64Map.Mem, T1, 1), 0x40);
                        GuardJcc(X64Cc.E, X64Why.MemSlow);
                        if (mp == 0) { Interlocked.Decrement(ref PteDirtySites); Interlocked.Increment(ref MpSites[2]); }   // (T1 is loaded again; T2 is not touched)
                    }
                }
                else
                {   // paging off: la is the physical address. The whole access in plain RAM, else the interpreter (device memory, the
                    // ROM hole, past the end of RAM, the edges)
                    if (MemMut != 16)
                    {
                        A.AluRI(X64Alu.Cmp, 4, ea, unchecked((int)(R.MemSize - (uint)(bytes - 1))));
                        GuardJcc(X64Cc.AE, X64Why.MemSlow);
                    }
                    if (R.IoMem && MemMut != 6)
                    {   // no byte in A0000-BFFFF: la - (A0000 - (bytes - 1)) < 20000 + (bytes - 1) -> the interpreter
                        A.Lea(4, T2, new X64M(ea, unchecked((int)(0u - (0xa0000u - (uint)(bytes - 1))))));
                        A.AluRI(X64Alu.Cmp, 4, T2, 0x20000 + (bytes - 1));
                        GuardJcc(X64Cc.B, X64Why.MemSlow);
                    }
                }
                for (int mp = MpSg2 && pg ? 0 : 1; mp < 2; mp++)   // (P200 probe sg2: twice; both tests only read)
                if (write && !(pg && M7Cpg) && MemMut != 8)
                {   // no compiled code on the lines the store touches (CodeWr): else the interpreter does it, with CodeWrite
                    // (X86_M7CPG with paging on: a page that ever held code has no write tag, so the hit already says so)
                    A.MovRM(8, T1, St(HotState.OfsCodeMark));
                    A.MovRR(4, T2, ea); A.ShiftRI(X64Sh.Shr, 4, T2, 6);
                    A.AluMI(X64Alu.Cmp, 1, new X64M(T1, T2, 1), 0);
                    GuardJcc(X64Cc.NE, X64Why.CodeLine);
                    if (bytes > 1)
                    {
                        A.Lea(4, T2, new X64M(ea, bytes - 1)); A.ShiftRI(X64Sh.Shr, 4, T2, 6);
                        A.AluMI(X64Alu.Cmp, 1, new X64M(T1, T2, 1), 0);
                        GuardJcc(X64Cc.NE, X64Why.CodeLine);
                    }
                }
                if (cpJoin >= 0) A.Bind(cpJoin);   // CPG200: the miss stub comes back here
                m = new X64M(X64Map.Mem, ea, 1);
                return true;
            }

            // CPG200 (X86_M7CPG=2): the miss stubs of this region's store sites, emitted after the block's cold stubs (one line in
            // X64Backend.Core.cs EmitRegion). A site whose instruction was given up after MemAt (its code rewound, its labels and
            // restart labels dropped) is left out: the instruction no longer has that restart label.
            private readonly List<(int K, int Rs, Action Emit)> _cpgCold = new();
            internal void CpgCold()
            {
                foreach (var d in _cpgCold) if (_restart.TryGetValue((d.K, X64Why.MemSlow), out int l) && l == d.Rs) d.Emit();
                _cpgCold.Clear();
            }
        }

        // ------------------------------------------------------------------------------------------------ lane Mem's own forms
        // Kinds: DK_PUSH (16), DK_POP (17), DK_LEAVE (28), DK_STKOP (37), DK_MOVSR (30), DK_SRMOV (31).
        // Reference: Push / PopReg / Leave / Pusha / Popa / PushF / PushSeg in I386.Exec.cs; the IL forms in I386.Jit.cs (case DK_PUSH ...).
        private const int HidStk = 64, HidMovSr = 65, HidSrMov = 66;

        partial void RegisterMem()
        {
            RegisterHelper(HidStk, &HStk); RegisterHelper(HidMovSr, &HMovSr); RegisterHelper(HidSrMov, &HSrMov); RegisterHelper(HidSegLd, &HSegLd);
            Register(DK_PUSH, EmitPush);
            Register(DK_POP, EmitPop);
            Register(DK_LEAVE, EmitLeave);
            Register(DK_STKOP, EmitStkOp);
            Register(DK_MOVSR, DosCfg.Sr && !(SegLdOn && SegLdMut != 11) ? DosEmitMovSr : EmitMovSr);   /* K1: part sr reads the SegSel array, which a native segment load leaves behind until the fold */   // W3B-B1-dos (X86_X64DOS=sr)
            Register(DK_SRMOV, EmitSrMov);
        }

        /// <summary>
        /// PUSH r / PUSH imm (Op 8), 16 or 32-bit operand. The interpreter's Push(bits, v): la = SS : (ESP - n) &amp; SpMask; translate for
        /// writing (a fault changes nothing); ESP -= n; store. Native: the guards (MemAt) come first, then the store, then ESP, which is
        /// the same result because nothing can fail after the guards. (PUSH ESP stores the old value: ESP is not changed yet.)
        /// </summary>
        private static bool EmitPush(Ctx c)
        {
            var e = c.E; var a = c.A; int n = e.O16 ? 2 : 4;
            if (e.O16 && c.Denied("push16")) return c.Interp(X64Why.Denied);
            a.Lea(4, Ctx.T3, new X64M(X64Map.Esp, -n));
            if (!c.MemStack(Ctx.T3, n, true, out var m)) return c.Interp(c.MemWhy);
            if (MemMut == 13 && e.Op == 4) a.Lea(4, X64Map.Esp, new X64M(X64Map.Esp, -n));
            if (e.Op == 8) a.MovMI(n, m, unchecked(n == 2 ? (short)e.Imm : (int)e.Imm) + (MemMut == 15 ? 1 : 0)); else a.MovMR(MemMut == 2 ? 4 : n, m, Ctx.G(e.Op));
            if (!(MemMut == 13 && e.Op == 4)) a.Lea(4, X64Map.Esp, new X64M(X64Map.Esp, -n));
            return true;
        }

        /// <summary>
        /// POP r, 16 or 32-bit operand. The interpreter's PopReg(bits, reg): translate SS : ESP &amp; SpMask for reading; v = load;
        /// ESP += n; SReg(bits, reg, v) (so POP ESP ends with the loaded value, and POP SP with ESP + 2 in the high word).
        /// </summary>
        private static bool EmitPop(Ctx c)
        {
            var e = c.E; var a = c.A; int n = e.O16 ? 2 : 4;
            if (c.Denied("pop")) return c.Interp(X64Why.Denied);
            a.MovRR(4, Ctx.T3, X64Map.Esp);
            if (!c.MemStack(Ctx.T3, n, false, out var m)) return c.Interp(c.MemWhy);
            a.MovRM(n, Ctx.T0, m);                                   // (16 bits: the rest of T0 is not used)
            if (!(MemMut == 14 && e.Op == 4)) a.Lea(4, X64Map.Esp, new X64M(X64Map.Esp, n));
            a.MovRR(n, Ctx.G(MemMut == 1 ? e.Op ^ 1 : e.Op), Ctx.T0);   // (16 bits: the upper half of the register stays, as SReg)
            if (MemMut == 14 && e.Op == 4) a.Lea(4, X64Map.Esp, new X64M(X64Map.Esp, n));
            return true;
        }

        /// <summary>
        /// LEAVE. The interpreter's Leave: translate SS : EBP &amp; SpMask for reading (operand size bytes); ESP = EBP + n (through
        /// SetSp); EBP (or BP) = the loaded value.
        /// </summary>
        private static bool EmitLeave(Ctx c)
        {
            var e = c.E; var a = c.A; int n = e.O16 ? 2 : 4;
            if (c.Denied("leave")) return c.Interp(X64Why.Denied);
            a.MovRR(4, Ctx.T3, X64R.RBP);
            if (!c.MemStack(Ctx.T3, n, false, out var m)) return c.Interp(c.MemWhy);
            a.MovRM(n, Ctx.T0, m);
            a.Lea(4, X64Map.Esp, new X64M(X64R.RBP, MemMut == 3 ? n - 1 : n));
            a.MovRR(n, X64R.RBP, Ctx.T0);
            return true;
        }

        /// <summary>
        /// DK_STKOP: PUSHA (60) and POPA (61) natively on a 32-bit stack; PUSHF (9C) and PUSH Sreg (06 0E 16 1E, 0F A0 / A8 as F0 / F8)
        /// through the helper (the interpreter's PushF / PushSeg).
        ///  PUSHA (Pusha): eight write translations at ESP - n .. ESP - 8n (a fault changes nothing), then the stores (register i at
        ///   ESP - n * (i + 1); the old ESP for register 4), then ESP -= 8n. Native: one guard over the 8n bytes (one page, no code
        ///   line), which is stricter than the eight translations and has no side effect.
        ///  POPA (Popa): seven read translations (the ESP image is skipped), the loads into register 7 - i from ESP + n * i, ESP += 8n.
        ///   (The 386's high-word quirk is for a 16-bit stack only, which is not native.)
        /// </summary>
        private static bool EmitStkOp(Ctx c)
        {
            var e = c.E; var a = c.A; int op = e.Op, n = e.O16 ? 2 : 4;
            if (op is 0x60 or 0x61)
            {
                if (c.Denied(op == 0x60 ? "pusha" : "popa")) return c.Interp(X64Why.Denied);
                if (op == 0x60)
                {
                    a.Lea(4, Ctx.T3, new X64M(X64Map.Esp, -8 * n));
                    if (!c.MemStack(Ctx.T3, 8 * n, true, out var m)) return c.Interp(c.MemWhy);
                    for (int i = 0; i < 8; i++) a.MovMR(n, new X64M(X64Map.Mem, Ctx.T3, 1, (7 - i) * n), Ctx.G(MemMut == 4 && i >= 6 ? 13 - i : i));   // (register 4: ESP is not changed yet)
                    a.Lea(4, X64Map.Esp, new X64M(X64Map.Esp, -8 * n));
                }
                else
                {
                    a.MovRR(4, Ctx.T3, X64Map.Esp);
                    if (!c.MemStack(Ctx.T3, 8 * n, false, out var m)) return c.Interp(c.MemWhy);
                    for (int i = 0; i < 8; i++) { if (i == 3 && MemMut != 5) continue; a.MovRM(n, Ctx.G(7 - i), new X64M(X64Map.Mem, Ctx.T3, 1, i * n)); }   // (16 bits: the upper halves stay)
                    a.Lea(4, X64Map.Esp, new X64M(X64Map.Esp, 8 * n));
                }
                return true;
            }
            if (c.Cpu == null || c.Cpu._old) return c.Interp();
            if (c.Denied("stkop")) return c.Interp(X64Why.Denied);
            { int rr = ReachPushSeg(c); if (rr != 0) return rr == 1; }   // W3-S3 (X86_X64SEL: PUSH Sreg natively)
            if (op == 0x9c) c.FlagsTouched();   // (PushF: RefreshFlags, CcMask = 0)
            c.Helper(HidStk);
            return true;
        }

        /// <summary>PUSHF / PUSH Sreg: the IL's DK_STKOP case (JPrep, JStk = the interpreter's PushF / PushSeg); the store may have
        /// written to this code.</summary>
        private static int HStk(I386 cpu, BlockInfo b, int k, ref long cyc)
        {
            var e = b.Ins(k);
            cpu.JPrep(b.Ip(cpu, k), b.NextIp(cpu, k), b.Pa(k) + e.Len, e.O16, e.A16, e.SegRaw, e.Mod, e.Reg, e.Rm, 0);
            if (!cpu.JStk(e.Op)) return HFail;
            return b.CodeSame(cpu) ? HOk : HLeave;
        }

        /// <summary>MOV Ew, Sw: the selector to a register (zero-extended to the operand size) or to memory (16 bits), through the
        /// helper: the selectors are in a managed array native code cannot reach (REQUEST to lane core in the report).</summary>
        private static bool EmitMovSr(Ctx c)
        {
            if (c.Cpu == null || c.Cpu._old) return c.Interp();   // (8086 / 286: other Sreg rules in the interpreter; they have no 32-bit code anyway)
            if (c.Denied("movsr")) return c.Interp(X64Why.Denied);
            { int rr = ReachMovSr(c); if (rr != 0) return rr == 1; }   // W3-S3 (X86_X64SEL: MOV r/m, Sreg natively)
            c.Helper(HidMovSr);
            return true;
        }

        /// <summary>The interpreter's case 8C (386 and later): SReg(V, rm, SegSel[reg] &amp; FFFF), or TranslateE(16, write) + Store16.</summary>
        private static int HMovSr(I386 cpu, BlockInfo b, int k, ref long cyc)
        {
            var e = b.Ins(k);
            if (e.Mod == 3) { cpu.SReg(MemMut == 11 ? 16 : e.Bits, e.Rm, cpu.SegSel[e.Reg] & 0xffff); return HOk; }
            cpu.JPrep(b.Ip(cpu, k), b.NextIp(cpu, k), b.Pa(k) + e.Len, e.O16, e.A16, e.Seg, e.Mod, e.Reg, e.Rm, HelperEa(cpu, e));
            if (!cpu.TranslateE(16, 2)) return HFail;
            cpu.Store16(ref cpu._meml, cpu.SegSel[e.Reg]);
            return b.CodeSame(cpu) ? HOk : HLeave;
        }

        /// <summary>MOV Sw, Ew for DS / ES / FS / GS (the decoder sends CS / SS to the interpreter): through the helper.</summary>
        private static bool EmitSrMov(Ctx c)
        {
            if (c.Cpu == null || c.Cpu._old) return c.Interp();
            if (c.E.Reg is SEG_CS or SEG_SS || c.E.Reg > 5) return c.Interp();
            if (c.Denied("srmov")) return c.Interp(X64Why.Denied);
            if (SegLdOn && c.SegLdSite()) return true;   // K1 (X86_X64SEGLOAD)
            c.Helper(HidSrMov);
            return true;
        }

        /// <summary>The interpreter's case 8E (386 and later, not CS / SS): TranslateE(16, read); LoadSegChecked(reg, ReadE(16)). When the
        /// segment is one this region has specialised and it no longer has the very same values, the block is left after the instruction
        /// (as the IL's JSSameLive test); the native code uses no other segment.</summary>
        private static int HSrMov(I386 cpu, BlockInfo b, int k, ref long cyc)
        {
            var e = b.Ins(k);
            bool mem = e.Mod != 3;
            cpu.JPrep(b.Ip(cpu, k), b.NextIp(cpu, k), b.Pa(k) + e.Len, e.O16, e.A16, mem ? e.Seg : e.SegRaw, e.Mod, e.Reg, e.Rm, mem ? HelperEa(cpu, e) : 0);
            if (!cpu.TranslateE(16, 1)) return HFail;
            if (!cpu.LoadSegChecked(e.Reg, cpu.ReadE(16))) return HFail;
            var sp = b.Spec;
            if (MemMut != 10 && sp != null && (sp.Mask >> e.Reg & 1) != 0 && !cpu.JSSameLive(e.Reg, sp.Base[e.Reg], sp.Span[e.Reg], sp.Lo[e.Reg])) return HLeave;
            return HOk;
        }
    }
}
