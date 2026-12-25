// x64 megasprint, lane MEM (L5): the lane's own DIRECTED TESTS for X64Backend.Mem.cs (the forms and guards the random fuzzer does not
// reach: POP ESP / POP SP, a store onto a code line (self-modifying code, the block's own code and another block's), MOV Sreg in
// both directions with a specialised segment changing inside a block, PUSHF / PUSH Sreg, the 16-bit PUSHA / POPA / LEAVE / PUSH imm
// forms, and with paging off the end of RAM).
//
// Each test is a small 32-bit protected-mode program run on TWO CPUs in this process, one on the interpreter (the ground truth) and
// one on the x64 backend, in equal batches of instructions; after every batch the architectural digest (I386.ArmDigest: registers,
// EFLAGS, segments, control registers, the clock, FPU / MMX) must be equal, and at the end all of RAM. A test also says which
// counters of the backend must have moved (the form really ran natively, the guard really fired), so "equal" cannot mean "never ran".
//
// How to run it: tools/x64memtest (a 20-line host that calls I386.X64MemSelfTest by reflection, as tools/x64rt does for the runtime's
// self-test), with X86_BACKEND=x64 X86_X64COUNT=1 X86_JITSYNC=1 X86_JITHOT=16 in the environment:
//     dotnet x64memtest.dll <path>\BrokenNes.Workshop.dll [only=<name part>] [verbose]
// Exit code = failed tests (0 = all passed); 90 = the environment is not the one the test needs. With X86_X64MEMMUT=n (a planted
// error) the tests that cover it must FAIL: the report lists which.
// Nothing here runs unless that tool calls it: no switch, no cost, no change to any hash.
//
// PART 2 (fix pass after the review of lane L5, 2026-12-22). The adversarial reviewer's directed tests (REV-L5, written as an overlay
// file, never committed by the reviewer) are taken into the lane here, with their helpers (Rv*): an IDT and fault handlers, ring 3
// with a TSS, non-identity page tables, page splits, limited / expand-down / 16-bit-stack segments, 16-bit addressing, stores onto
// the running block through the stack forms and the helpers, a PTE whose dirty bit the guest clears. Each runs twice: batches of
// 1..1500 instructions and batches of 1..9. Added by the lane for the review's findings: dirty-forms (every native store form
// after the dirty bit was cleared; planted error 18), smc-push-op (PUSH r32 / PUSH r16 / PUSHA that change OPCODES of the running
// block: planted error 8 is caught through the stack forms too), pusha-alone (PUSHA / POPA in a region with no other stack use:
// native or a COUNTED exit), io-window (a bus with device memory at A0000-BFFFF: planted error 6), and a rule for every test: when
// ModRM operands were refused at compile time, the per-reason counters (MemSites / MemModrmNo) must have moved.

using System.Runtime.CompilerServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    private sealed class MtBus : IX86Bus
    {
        public long N, W; public ulong Sum; public bool Io;
        public byte In8(int port) => 0xff; public void Out8(int port, byte v) { }
        public ushort In16(int port) => 0xffff; public void Out16(int port, ushort v) { }
        public uint In32(int port) => 0xffffffff; public void Out32(int port, uint v) { }
        /// <summary>Io: the bus has device memory at A0000-BFFFF (io-window): a read gives a value made of the address and the number of
        /// bytes written so far, a write goes into Sum; all in bytes, so the width the CPU uses does not matter.</summary>
        public bool MapsIoMem => Io;
        public byte MemRead8(uint a) { N++; return Io ? (byte)(a * 7 + (uint)W * 13 + 0x5A) : (byte)0xff; }
        public void MemWrite8(uint a, byte v) { N++; W++; Sum = (Sum ^ ((ulong)a << 8 | v)) * 0x100000001B3ul; }
        public ushort MemRead16(uint a) => (ushort)(MemRead8(a) | MemRead8(a + 1) << 8); public void MemWrite16(uint a, ushort v) { MemWrite8(a, (byte)v); MemWrite8(a + 1, (byte)(v >> 8)); }
        public uint MemRead32(uint a) => (uint)(MemRead16(a) | MemRead16(a + 2) << 16); public void MemWrite32(uint a, uint v) { MemWrite16(a, (ushort)v); MemWrite16(a + 2, (ushort)(v >> 16)); }
        public int AckIrq() => 0x20;
    }

    /// <summary>Bytes with an origin (no assembler: the tests write their instructions as bytes, the comments name them).</summary>
    private sealed class MtProg
    {
        public readonly List<byte> B = new(); public readonly uint Org;
        public MtProg(uint org) { Org = org; }
        public uint Here => Org + (uint)B.Count;
        public MtProg Db(params int[] b) { foreach (int x in b) B.Add((byte)x); return this; }
        public MtProg D32(uint v) { B.Add((byte)v); B.Add((byte)(v >> 8)); B.Add((byte)(v >> 16)); B.Add((byte)(v >> 24)); return this; }
        /// <summary>sub ecx, 1; jnz top (near form).</summary>
        public MtProg Loop(uint top) { Db(0x83, 0xE9, 0x01, 0x0F, 0x85); return D32(top - (Here + 4)); }
        public MtProg Call(uint target) { Db(0xE8); return D32(target - (Here + 4)); }
    }

    // ---- CPG200 (X86_M7CPG=1 / 2): the white-box audit of the write tags, run on the x64 arm after every batch of every test
    // (X86_M7CPGAUDIT=0 turns it off, to show which planted errors the programs catch by their results alone).
    private static readonly bool CpgAuditOn = M7Cpg && Environment.GetEnvironmentVariable("X86_M7CPGAUDIT") != "0";
    /// <summary>Null, or the first write tag that is not true. Every set write tag (plain, or page | CpgCode with X86_M7CPG=2) must name
    /// the page its TLB entry holds, be writable at its level by the entry's rights and map plain RAM; a plain one must map a frame with
    /// no code-page mark and no marked code line; a marked one needs X86_M7CPG=2 and a frame that is a code page.</summary>
    internal string? CpgAudit()
    {
        if (!M7Cpg) return null;
        for (int h = 1; h < 8; h += 2)
            for (int e = 0; e < TlbSize; e++)
            {
                uint t = _tlbTag[h * TlbSize + e]; if (t == 0xffffffff) continue;
                bool user = (h & 2) != 0, hi = h >= 4, code = (t & CpgCode) != 0; uint p = t & ~CpgCode; string who = $"write tag half {h} entry {e} value {t:X8}";
                if (_tlbLpgno[e] != p) return $"{who}: the TLB entry holds page {_tlbLpgno[e]:X}";
                if (hi && p < LoPages) return $"{who}: a page under 64 KB in the 64 KB-and-up half";
                if (PteLookup[_tlbLookup[e] * 4 + (user ? 2 : 0) + 1] != 0) return $"{who}: the entry's rights do not allow a write at that level";
                uint pa = _tlbXaddr[e] ^ (p << 12);
                if (pa >= MemSize || !M8RamPg(pa)) return $"{who}: frame {pa:X8} is not plain RAM";
                if (code && !CpgKeep) return $"{who}: a marked tag without X86_M7CPG=2";
                if (code && _pgCode[pa >> 12] == 0) return $"{who}: marked, but frame {pa:X8} is not a code page";
                if (!code && _pgCode[pa >> 12] != 0) return $"{who}: frame {pa:X8} is a code page";
                if (!code) for (uint l = pa >> 6; l < (pa >> 6) + 64; l++) if (_codeMark[l] != 0) return $"{who}: frame {pa:X8} has a marked code line at {l << 6:X8}";
            }
        return null;
    }

    private const int MtMem = 0x400000;
    private const uint MtGdt = 0x1000, MtGdtr = 0x1100, MtPd = 0x20000, MtPt = 0x21000, MtCode = 0x10000, MtData = 0x30000, MtStack = 0x7F800;

    private sealed class MtCounts
    {
        public readonly long[] Native = new long[512]; public readonly long[,] Interp = new long[256, (int)X64Why.Count]; public long Helpers, Entries;
        /// <summary>Compile-time refusals of the memory services: all reasons / the ModRM operands / segment SS / a 16-bit stack.</summary>
        public long Sites, Modrm, SiteSs, Site16;
        /// <summary>CPG200 (X86_M7CPG=2,count): write-tag hits, misses on a writable code page, those that stayed native; marked tags set (both arms).</summary>
        public long WtHit, WtMiss, WtNat, CpSets;
        public long SlowSt, SlowLd;   // W3-B2: slow-memory MOVs done by helper 224 (X86_X64SLOWH) instead of an interpreter step
        public static MtCounts Now()
        {
            var c = new MtCounts();
            for (int i = 0; i < 512; i++) c.Native[i] = X64Backend.NativeDone[i];
            Array.Copy(X64Backend.RunInterp, c.Interp, c.Interp.Length); Array.Copy(X64Backend.RfDone, c.Refill, 256);
            c.Helpers = X64Backend.RunHelpers; c.Entries = X64Backend.RunEntries;
            c.WtHit = X64Backend.CpgRun[0]; c.WtMiss = X64Backend.CpgRun[1]; c.WtNat = X64Backend.CpgRun[2]; c.CpSets = CpgSets;
            c.SlowSt = X64Backend.FormsSlowRuns[0]; c.SlowLd = X64Backend.FormsSlowRuns[1];   // W3-B2
            for (int i = 0; i < (int)X64Backend.MemNo.Count; i++) c.Sites += X64Backend.MemSites[i];
            c.Modrm = X64Backend.MemModrmNo; c.SiteSs = X64Backend.MemSites[(int)X64Backend.MemNo.SegSs] + X64Backend.MemSites[(int)X64Backend.MemNo.SpecNone]; c.Site16 = X64Backend.MemSites[(int)X64Backend.MemNo.Stack16];
            return c;
        }
        public MtCounts Minus(MtCounts o)
        {
            var c = new MtCounts();
            for (int i = 0; i < 512; i++) c.Native[i] = Native[i] - o.Native[i];
            for (int i = 0; i < 256; i++) c.Refill[i] = Refill[i] - o.Refill[i];
            for (int k = 0; k < 256; k++) for (int w = 0; w < (int)X64Why.Count; w++) c.Interp[k, w] = Interp[k, w] - o.Interp[k, w];
            c.Helpers = Helpers - o.Helpers; c.Entries = Entries - o.Entries;
            c.WtHit = WtHit - o.WtHit; c.WtMiss = WtMiss - o.WtMiss; c.WtNat = WtNat - o.WtNat; c.CpSets = CpSets - o.CpSets;
            c.SlowSt = SlowSt - o.SlowSt; c.SlowLd = SlowLd - o.SlowLd;   // W3-B2
            c.Sites = Sites - o.Sites; c.Modrm = Modrm - o.Modrm; c.SiteSs = SiteSs - o.SiteSs; c.Site16 = Site16 - o.Site16;
            return c;
        }
        /// <summary>Instructions of a Kind completed natively (register and memory forms).</summary>
        public long Nat(int kind) => Native[kind] + Native[kind + 256];
        /// <summary>Instructions of a Kind that left the hot code for a reason. A refill and retry (REFILL) and, with X86_X64SLOWH, a MOV done by
        /// helper 224 (W3-B2) were stopped by the same guard, so both count here.</summary>
        public long Itp(int kind, X64Why why) => Interp[kind, (int)why] + (why == X64Why.MemSlow ? Refill[kind] + (kind == DK_MOVEG ? SlowSt : kind == DK_MOVGE ? SlowLd : 0) : 0);
        public readonly long[] Refill = new long[256];
        /// <summary>The counting rule (review of L5: MemOperand returned before the count): interpreter steps with reason MemShape on a
        /// form that is not a stack form mean ModRM operands were refused at compile time, so the per-reason count must have moved;
        /// the same for the stack forms and the counts as a whole. Null = fine.</summary>
        public string? CountRule()
        {
            long modrm = 0, stack = 0;
            for (int k = 0; k < 256; k++)
            {
                long v = Interp[k, (int)X64Why.MemShape];
                // NETGAP: CALL and RET are NOT in the rule. Lane Flow refuses them itself (EmitCall / EmitRet: "!c.FlowStack32 -> MemShape") BEFORE it asks a memory
                // service, so no per-reason count can move for them. They used to be counted here and passed only because a PUSH / POP of the same region was refused
                // by the service too. With X86_X64LIVESEG=1 and paging OFF that is not so: test "segs" has the region of its caller loop (one CALL, compiled for the
                // 16-bit stack) and the region of the subroutine apart (regions through a call, X86_SUPERB, exist with paging on only); the subroutine's
                // specialisation failed once, so it is compiled for a LIVE stack segment, where the stack size is a run-time test (MemSlow), not a refusal at
                // compile time. What must be reached there is now said by the test itself (SegsReach).
                if (k is DK_CALL or DK_RET) continue;
                if (k is DK_PUSH or DK_POP or DK_LEAVE or DK_STKOP) stack += v + Interp[k, (int)X64Why.Declined]; else modrm += v;
            }
            if (modrm > 0 && Modrm == 0) return $"{modrm} interpreter steps were ModRM operands refused at compile time (MemShape), but the per-reason count of ModRM refusals did not move";
            if (stack > 0 && Sites == 0) return $"{stack} interpreter steps were stack forms refused at compile time, but no per-reason count moved";
            return null;
        }
        /// <summary>Steps of a stack form that native code handed to the interpreter because of the STACK: refused at compile time (Declined, MemShape) or by the
        /// run-time test of a live / limited stack segment (MemSlow).</summary>
        public long StackStop(int kind) => Itp(kind, X64Why.Declined) + Itp(kind, X64Why.MemShape) + Itp(kind, X64Why.MemSlow);
        /// <summary>NETGAP, what "segs" is for in its loop D: 2,000 calls of a subroutine on a 16-bit stack, under code that was compiled for a 32-bit one or compiled
        /// anew. EVERY stack form of the subroutine (4 PUSH, 4 POP, 2 PUSHF / PUSHA / POPA forms, LEAVE, RET) and the CALL must have been stopped, one way or the
        /// other, in at least 1,900 of the 2,000 rounds (the region is hot after 16; LEAVE: 2,400 more from the #SS loop C). A build that lets one of them run
        /// natively on the wrong stack size, or a test that never gets there, does not pass.</summary>
        public string? SegsReach()
        {
            string? r = null;
            void Want(int kind, long n) { long v = StackStop(kind); if (v < n) r = (r == null ? "" : r + "; ") + $"{DkName(kind)} stopped for the 16-bit stack {v} times (want {n})"; }
            Want(DK_PUSH, 4 * 1900); Want(DK_POP, 4 * 1900); Want(DK_STKOP, 2 * 1900); Want(DK_LEAVE, 1900 + 2400); Want(DK_CALL, 1900); Want(DK_RET, 1900);
            return r ?? CountRule();
        }
    }

    /// <summary>The image: a GDT (08 code flat, 10 data flat, 18 data base 200000h limit FFFFFh), page tables that map the 4 MB one to
    /// one, the start code (LGDT, the data segments, optionally paging, ESP) and the test's body, ending in HLT.</summary>
    private static byte[] MtImage(bool paging, Action<MtProg> body, out uint hlt)
    {
        var img = new byte[MtMem];
        void W32(uint a, uint v) { img[a] = (byte)v; img[a + 1] = (byte)(v >> 8); img[a + 2] = (byte)(v >> 16); img[a + 3] = (byte)(v >> 24); }
        byte[] gdt = { 0, 0, 0, 0, 0, 0, 0, 0, 0xFF, 0xFF, 0, 0, 0, 0x9A, 0xCF, 0, 0xFF, 0xFF, 0, 0, 0, 0x92, 0xCF, 0, 0xFF, 0xFF, 0, 0, 0x20, 0x92, 0x4F, 0 };
        gdt.CopyTo(img, MtGdt);
        img[MtGdtr] = 0x1F; img[MtGdtr + 1] = 0; W32(MtGdtr + 2, MtGdt);
        W32(MtPd, MtPt | 0x67);
        for (uint i = 0; i < 1024; i++) W32(MtPt + 4 * i, i << 12 | 0x67);
        for (uint i = 0; i < 0x400; i += 4) { W32(0x100 + i, 0x01010101u * (i >> 2) + 0x11); W32(0x200100 + i, 0x00020003u * (i >> 2) + 0x7700); W32(MtData + 0x100 + i, 0xA5A50000u + i); }
        W32(MtData + 0x10, 0x18);
        W32(0x3FFFF8, 0xCAFEF00D); W32(0x3FFFFC, 0x89ABCDEF);
        var p = new MtProg(MtCode);
        p.Db(0x0F, 0x01, 0x15).D32(MtGdtr);                                   // lgdt [gdtr]
        p.Db(0xB8).D32(0x10).Db(0x8E, 0xD8, 0x8E, 0xC0, 0x8E, 0xD0, 0x8E, 0xE0, 0x8E, 0xE8);   // mov eax, 10h; mov ds / es / ss / fs / gs, ax
        if (paging) p.Db(0xB8).D32(MtPd).Db(0x0F, 0x22, 0xD8, 0x0F, 0x20, 0xC0, 0x0D).D32(0x80000000).Db(0x0F, 0x22, 0xC0, 0xEB, 0x00);   // cr3 = PD; cr0 |= PG; jmp $+2
        p.Db(0xBC).D32(MtStack);                                               // mov esp, stack
        p.Db(0x31, 0xDB, 0x31, 0xF6, 0x31, 0xFF, 0x31, 0xED);                 // xor ebx / esi / edi / ebp
        body(p);
        hlt = p.Here; p.Db(0xF4);
        p.B.CopyTo(img, (int)MtCode);
        return img;
    }

    private static int MtOne(string name, bool paging, Action<MtProg> body, Func<MtCounts, string?> expect, bool verbose)
    {
        string tag = $"{name}{(paging ? "" : " (paging off)")}";
        try
        {
            byte[] img = MtImage(paging, body, out uint hlt);
            var a = new I386(CpuModel.PentiumII, MtMem, new MtBus()); var b = new I386(CpuModel.PentiumII, MtMem, new MtBus());
            if (!a.SetArm("interp", out string why) || !b.SetArm("x64", out why)) { Console.WriteLine($"  FAIL {tag}: {why}"); return 1; }
            foreach (var c in new[] { a, b }) { Buffer.BlockCopy(img, 0, c.Mem, 0, MtMem); c.ResetPm(MtCode); c.Cycle = 0; c.Intr = false; }
            var c0 = MtCounts.Now();
            var rnd = new Random(12345 + MtSeed); long done = 0; int batch = 0;
            while (!(a.Halt && b.Halt) && done < 4_000_000)
            {
                int n = 1 + rnd.Next(1500);
                a.Step(n); b.Step(n); done += n; batch++;
                if (CpgAuditOn && b.CpgAudit() is string wa) { Console.WriteLine($"  FAIL {tag}: write-tag audit after batch {batch}: {wa}"); return 1; }
                if (a.ArmDigest() != b.ArmDigest() || a.Halt != b.Halt)
                {
                    Console.WriteLine($"  FAIL {tag}: the arms differ after batch {batch} ({done} instructions asked): interp eip {a.NextIp:X8} esp {a.R[4]:X8} eax {a.R[0]:X8} ebx {a.R[3]:X8} ecx {a.R[1]:X8} edx {a.R[2]:X8} flags {a.GetFlags():X8} cycle {a.Cycle} | x64 eip {b.NextIp:X8} esp {b.R[4]:X8} eax {b.R[0]:X8} ebx {b.R[3]:X8} ecx {b.R[1]:X8} edx {b.R[2]:X8} flags {b.GetFlags():X8} cycle {b.Cycle}");
                    return 1;
                }
            }
            if (!a.Halt || a.NextIp != hlt + 1) { Console.WriteLine($"  FAIL {tag}: the program did not reach its HLT (eip {a.NextIp:X8}, halt {a.Halt}, {done} instructions)"); return 1; }
            if (a.ArmMemHash(0, MtMem) != b.ArmMemHash(0, MtMem))
            {
                uint at = 0; while (at < MtMem && a.Mem[at] == b.Mem[at]) at++;
                Console.WriteLine($"  FAIL {tag}: RAM differs at the end, first at {at:X8} (interp {a.Mem[at]:X2}, x64 {b.Mem[at]:X2})"); return 1;
            }
            var d = MtCounts.Now().Minus(c0);
            string? miss = expect(d) ?? d.CountRule();
            if (miss != null) { Console.WriteLine($"  FAIL {tag}: equal on both arms, but the test did not reach what it is for: {miss}"); return 1; }
            Console.WriteLine($"  ok   {tag}: {batch} batches, {a.Cycle} instructions, ebx {a.R[3]:X8}; x64: {d.Entries} block entries, {d.Helpers} helper calls");
            if (verbose)
            {
                var sb = new System.Text.StringBuilder("       native:");
                for (int k = 0; k < 512; k++) if (d.Native[k] != 0) sb.Append($" {DkName(k & 255)}{(k >= 256 ? "/m" : "")}={d.Native[k]}");
                sb.Append("; interpreter steps:");
                for (int k = 0; k < 256; k++) for (int w = 1; w < (int)X64Why.Count; w++) if (d.Interp[k, w] != 0) sb.Append($" {DkName(k)}/{(X64Why)w}={d.Interp[k, w]}");
                Console.WriteLine(sb.ToString());
            }
            return 0;
        }
        catch (Exception e) { Console.WriteLine($"  FAIL {tag}: {e.GetType().Name}: {e.Message}"); return 1; }
    }

    // ---------------------------------------------------------------------------------------------- PART 2: the review's helpers
    private sealed class RvA
    {
        public readonly MtProg P; readonly Dictionary<string, uint> _l = new(); readonly List<(int pos, string name)> _f = new();
        public RvA(MtProg p) { P = p; }
        public uint Here => P.Here;
        public RvA Db(params int[] b) { P.Db(b); return this; }
        public RvA D32(uint v) { P.D32(v); return this; }
        public RvA L(string n) { _l[n] = P.Here; return this; }
        /// <summary>A 4-byte absolute address of a label (+ add), resolved by Done.</summary>
        public RvA Abs(string n, int add = 0) { _f.Add((P.B.Count, n)); P.D32((uint)add); return this; }
        public RvA Loop(uint top) { P.Loop(top); return this; }
        public uint this[string n] => _l[n];
        public void Done()
        {
            foreach (var (pos, name) in _f)
            {
                uint v = _l[name] + (uint)(P.B[pos] | P.B[pos + 1] << 8 | P.B[pos + 2] << 16 | P.B[pos + 3] << 24);
                P.B[pos] = (byte)v; P.B[pos + 1] = (byte)(v >> 8); P.B[pos + 2] = (byte)(v >> 16); P.B[pos + 3] = (byte)(v >> 24);
            }
        }
        /// <summary>mov dword [rec], label</summary>
        public RvA Rec(string n) { Db(0xC7, 0x05).D32(RvRec); return Abs(n); }
    }

    private const uint RvGdt = 0x1200, RvGdtr = 0x1110, RvIdtr = 0x1118, RvTss = 0x1400, RvIdt = 0x2000, RvCnt = 0x3000, RvCnt2 = 0x3004, RvRec = 0x3008, RvStack0 = 0x7F000, RvUStack = 0x7E000;

    private static void RvW32(byte[] img, uint a, uint v) { img[a] = (byte)v; img[a + 1] = (byte)(v >> 8); img[a + 2] = (byte)(v >> 16); img[a + 3] = (byte)(v >> 24); }
    private static void RvTables(byte[] img)
    {
        byte[] gdt = {
            0, 0, 0, 0, 0, 0, 0, 0,
            0xFF, 0xFF, 0, 0, 0, 0x9A, 0xCF, 0,      // 08 code 0 flat
            0xFF, 0xFF, 0, 0, 0, 0x92, 0xCF, 0,      // 10 data 0 flat
            0xFF, 0xFF, 0, 0, 0x20, 0x92, 0x4F, 0,   // 18 data base 200000 limit FFFFF (32-bit)
            0xFF, 0xFF, 0, 0, 0, 0xFA, 0xCF, 0,      // 20 code 3 flat
            0xFF, 0xFF, 0, 0, 0, 0xF2, 0xCF, 0,      // 28 data 3 flat
            0x67, 0, 0x00, 0x14, 0, 0x89, 0, 0,      // 30 TSS at 1400
            0xFF, 0x0F, 0, 0, 0, 0x96, 0x40, 0,      // 38 expand-down data, base 0, limit FFF, B = 1 (valid 1000..FFFFFFFF)
            0xFF, 0xFF, 0, 0, 0x20, 0x92, 0x00, 0,   // 40 data base 200000 limit FFFF, B = 0 (a 16-bit stack)
            0xFF, 0xF7, 0, 0, 0x20, 0x92, 0x4F, 0,   // 48 data base 200000 limit FF7FF (ends inside a page)
            0xFF, 0x07, 0, 0, 0, 0x96, 0x43, 0,      // 50 expand-down, base 0, limit 307FF (valid 30800..FFFFFFFF)
            0xFF, 0x07, 0, 0, 0, 0x96, 0x40, 0,      // 58 expand-down, base 0, limit 7FF (valid 800..FFFFFFFF)
        };
        gdt.CopyTo(img, RvGdt);
        img[RvGdtr] = 0x5F; img[RvGdtr + 1] = 0; RvW32(img, RvGdtr + 2, RvGdt);
        img[RvIdtr] = 0xFF; img[RvIdtr + 1] = 0x07; RvW32(img, RvIdtr + 2, RvIdt);
        RvW32(img, RvTss + 4, RvStack0); RvW32(img, RvTss + 8, 0x10);
    }
    private static void RvGate(byte[] img, int v, uint off, int type) { uint a = RvIdt + 8 * (uint)v; img[a] = (byte)off; img[a + 1] = (byte)(off >> 8); img[a + 2] = 0x08; img[a + 3] = 0; img[a + 4] = 0; img[a + 5] = (byte)type; img[a + 6] = (byte)(off >> 16); img[a + 7] = (byte)(off >> 24); }

    /// <summary>The fault handlers. Hpf: a page fault below 4 MB makes the page present / user / writable and retries (count at
    /// RvCnt); above 4 MB it recovers. Hrec (#GP, #SS, and Hpf's other case): continue at [RvRec] (count at RvCnt2; clobbers EAX).</summary>
    private static void RvHandlers(RvA a)
    {
        a.L("Hpf").Db(0x50, 0x0F, 0x20, 0xD0, 0x3D).D32(0x400000).Db(0x73, 25);     // push eax; mov eax, cr2; cmp eax, 400000h; jae Hrecp
        a.Db(0x0F, 0x01, 0x38, 0xC1, 0xE8, 0x0C);                                    // invlpg [eax]; shr eax, 12
        a.Db(0x83, 0x0C, 0x85).D32(MtPt).Db(0x07);                                   // or dword [eax * 4 + PT], 7
        a.Db(0xFF, 0x05).D32(RvCnt);                                                 // inc dword [cnt]
        a.Db(0x58, 0x83, 0xC4, 0x04, 0xCF);                                          // pop eax; add esp, 4; iretd
        a.L("Hrecp").Db(0x58);                                                       // pop eax
        a.L("Hrec").Db(0x83, 0xC4, 0x04, 0xA1).D32(RvRec).Db(0x89, 0x04, 0x24);      // add esp, 4; mov eax, [rec]; mov [esp], eax
        a.Db(0xFF, 0x05).D32(RvCnt2).Db(0xCF);                                       // inc dword [cnt2]; iretd
    }

    private static int RvOne(string name, bool paging, int fine, Action<RvA> body, Action<byte[], RvA>? patch, Func<MtCounts, string?>? expect, bool io, bool verbose, long saveAt = 0, long loadAt = 0)
    {
        string tag = $"{name}{(paging ? "" : " (paging off)")}{(fine != 0 ? $" [batches 1..{fine}]" : "")}";
        try
        {
            RvA? ra = null;
            byte[] img = MtImage(paging, p => { ra = new RvA(p); body(ra); ra.L("end"); ra.Done(); }, out uint hlt);
            RvTables(img); patch?.Invoke(img, ra!);
            var ba = new MtBus { Io = io }; var bb = new MtBus { Io = io };
            var a = new I386(CpuModel.PentiumII, MtMem, ba); var b = new I386(CpuModel.PentiumII, MtMem, bb);
            if (!a.SetArm("interp", out string why) || !b.SetArm("x64", out why)) { Console.WriteLine($"  FAIL {tag}: {why}"); return 1; }
            foreach (var c in new[] { a, b }) { Buffer.BlockCopy(img, 0, c.Mem, 0, MtMem); c.ResetPm(MtCode); c.Cycle = 0; c.Intr = false; }
            var c0 = MtCounts.Now();
            var rnd = new Random((fine != 0 ? 777 : 12345) + MtSeed); long done = 0; int batch = 0; byte[][]? wtSaved = null; bool wtLoaded = false;
            while (!(a.Halt && b.Halt) && done < 40_000_000)
            {
                int n = 1 + rnd.Next(fine != 0 ? fine : 1500);
                a.Step(n); b.Step(n); done += n; batch++;
                if (CpgAuditOn && b.CpgAudit() is string wa) { Console.WriteLine($"  FAIL {tag}: write-tag audit after batch {batch}: {wa}"); return 1; }
                if (saveAt != 0 && done >= saveAt && wtSaved == null)
                {   // CPG200 (cpg-state, from lane WTAG200): both arms save here ...
                    wtSaved = new byte[2][]; int i = 0;
                    foreach (var c in new[] { a, b }) { var ms = new MemoryStream(); using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true)) c.SaveState(w); wtSaved[i++] = ms.ToArray(); }
                }
                else if (loadAt != 0 && done >= loadAt && wtSaved != null && !wtLoaded)
                {   // ... and load it back later: the program runs that stretch again (the TLB and every tag must be gone)
                    wtLoaded = true; int i = 0;
                    foreach (var c in new[] { a, b }) { using var r = new BinaryReader(new MemoryStream(wtSaved[i++])); c.LoadState(r); }
                }
                if (a.ArmDigest() != b.ArmDigest() || a.Halt != b.Halt)
                {
                    Console.WriteLine($"  FAIL {tag}: the arms differ after batch {batch} ({done} instructions asked): interp eip {a.NextIp:X8} esp {a.R[4]:X8} eax {a.R[0]:X8} ebx {a.R[3]:X8} ecx {a.R[1]:X8} edx {a.R[2]:X8} esi {a.R[6]:X8} edi {a.R[7]:X8} ebp {a.R[5]:X8} flags {a.GetFlags():X8} cycle {a.Cycle} | x64 eip {b.NextIp:X8} esp {b.R[4]:X8} eax {b.R[0]:X8} ebx {b.R[3]:X8} ecx {b.R[1]:X8} edx {b.R[2]:X8} esi {b.R[6]:X8} edi {b.R[7]:X8} ebp {b.R[5]:X8} flags {b.GetFlags():X8} cycle {b.Cycle}");
                    return 1;
                }
            }
            string info = $"handler counts {BitConverter.ToUInt32(a.Mem, (int)RvCnt)} / {BitConverter.ToUInt32(a.Mem, (int)RvCnt2)}";
            if (!a.Halt || a.NextIp != hlt + 1) { Console.WriteLine($"  FAIL {tag}: the program did not reach its HLT (eip {a.NextIp:X8}, halt {a.Halt}, {done} instructions, esp {a.R[4]:X8} ecx {a.R[1]:X8}, {info})"); return 1; }
            var d = MtCounts.Now().Minus(c0);
            var sb = new System.Text.StringBuilder("       native:");
            for (int k = 0; k < 512; k++) if (d.Native[k] != 0) sb.Append($" {DkName(k & 255)}{(k >= 256 ? "/m" : "")}={d.Native[k]}");
            sb.Append("; interpreter steps:");
            for (int k = 0; k < 256; k++) for (int w = 0; w < (int)X64Why.Count; w++) if (d.Interp[k, w] != 0) sb.Append($" {DkName(k)}/{(X64Why)w}={d.Interp[k, w]}");
            string? bad = null;
            if (a.ArmMemHash(0, MtMem) != b.ArmMemHash(0, MtMem))
            {
                uint at = 0; while (at < MtMem && a.Mem[at] == b.Mem[at]) at++;
                int nd = 0; for (uint i = 0; i < MtMem; i++) if (a.Mem[i] != b.Mem[i]) nd++;
                bad = $"RAM differs at the end in {nd} bytes, first at {at:X8} (interp {a.Mem[at]:X2}, x64 {b.Mem[at]:X2})";
            }
            else if (ba.N != bb.N || ba.Sum != bb.Sum) bad = $"the device memory was used differently: interp {ba.N} bytes moved, writes {ba.W}, sum {ba.Sum:X16} | x64 {bb.N}, {bb.W}, {bb.Sum:X16}";
            else if (io && ba.N == 0) bad = "equal on both arms, but the test did not reach what it is for: the device memory was never used";
            else if (saveAt != 0 && !wtLoaded) bad = "equal on both arms, but the test did not reach what it is for: the state was never loaded back";
            else if ((expect?.Invoke(d) ?? d.CountRule()) is string miss) bad = $"equal on both arms, but the test did not reach what it is for: {miss}";
            if (bad != null) { Console.WriteLine($"  FAIL {tag}: {bad}"); Console.WriteLine(sb.ToString()); return 1; }
            Console.WriteLine($"  ok   {tag}: {batch} batches, {a.Cycle} cycles, ebx {a.R[3]:X8}, {info}{(io ? $", device bytes {ba.N}" : "")}; x64: {d.Entries} block entries, {d.Helpers} helper calls");
            if (verbose) Console.WriteLine(sb.ToString());
            return 0;
        }
        catch (Exception e) { Console.WriteLine($"  FAIL {tag}: {e.GetType().Name}: {e.Message}"); return 1; }
    }

    // NETGAP (the net's memtest legs): seed=N moves every test's batch lengths (0 = as always); part=I/N runs every N-th test from the I-th (I = 0..N-1),
    // so that a parent can run the list in several processes side by side. Each test has its own two CPUs: the parts do not depend on each other.
    private static int MtSeed, _mtPart, _mtParts = 1, _mtIndex;
    private static bool MtMine() => _mtIndex++ % _mtParts == _mtPart;

    /// <summary>The lane's directed tests (see the file header). Arguments: only=&lt;name part&gt;, verbose, seed=N, part=I/N. Returns the number of failed tests.</summary>
    public static int X64MemSelfTest(string[] args)
    {
        string? only = args.FirstOrDefault(x => x.StartsWith("only="))?[5..]; bool verbose = args.Contains("verbose");
        MtSeed = int.TryParse(args.FirstOrDefault(x => x.StartsWith("seed="))?[5..], out int mts) ? mts : 0; _mtIndex = 0; _mtPart = 0; _mtParts = 1;
        if (args.FirstOrDefault(x => x.StartsWith("part=")) is string mtp) { var q = mtp[5..].Split('/'); _mtPart = int.Parse(q[0]); _mtParts = Math.Max(1, int.Parse(q[1])); }
        Console.WriteLine($"x64 mem self-test (lane L5): X86_BACKEND={Environment.GetEnvironmentVariable("X86_BACKEND")} X86_X64COUNT={Environment.GetEnvironmentVariable("X86_X64COUNT")} X86_JITSYNC={Environment.GetEnvironmentVariable("X86_JITSYNC")} X86_JITHOT={Environment.GetEnvironmentVariable("X86_JITHOT")} X86_X64MEMMUT={X64Backend.MemMut} X86_X64LIVESEG={(X64Backend.LiveSegOn ? 1 : 0)} X86_X64PTED={(X64Backend.PteDirtyOn ? 1 : 0)} X86_NOSEGSPEC={Environment.GetEnvironmentVariable("X86_NOSEGSPEC")} X86_M7CPG={Environment.GetEnvironmentVariable("X86_M7CPG")} (mode {M7CpgMode}) X86_M7CPGMUT={CpgMut} X86_M7CPGAUDIT={(CpgAuditOn ? 1 : 0)}");
        if (ArmBackendEnv != "x64" || !X64Backend.CountOn || !ArmAvailable("x64", out string why0))
        {
            Console.WriteLine("x64 mem self-test: REFUSED: it needs X86_BACKEND=x64 and X86_X64COUNT=1 (and X86_JITSYNC=1 X86_JITHOT=16 so the small programs compile) and a native runtime that started");
            return 90;
        }
        int fails = 0, ran = 0;
        void T(string name, bool paging, Action<MtProg> body, Func<MtCounts, string?> expect) { if (only != null && !name.Contains(only) || !MtMine()) return; ran++; fails += MtOne(name, paging, body, expect, verbose); }
        bool live = X64Backend.LiveSegOn, nospec = Environment.GetEnvironmentVariable("X86_NOSEGSPEC") != null;
        bool cpg = Environment.GetEnvironmentVariable("X86_M7CPG") != null;   // (pages with code leave the write tags: the store misses the TLB test instead of the code-line test)
        bool memNative = (!nospec || live) && Environment.GetEnvironmentVariable("X86_X64GUARD") != "force";   // (X86_X64GUARD=force: every guard fails, nothing completes natively;    without a specialisation and without live segments no memory operand is native: then only equality is tested)

        // 1. POP ESP and POP SP (PopReg: ESP += n, then the register = the value): mutant 14
        foreach (bool pg in new[] { true, false })
            T("pop-esp", pg, p =>
            {
                p.Db(0xB9).D32(4000);                                          // mov ecx, 4000
                uint top = p.Here;
                p.Db(0x89, 0xE0, 0x83, 0xE8, 0x40);                            // mov eax, esp; sub eax, 40h
                p.Db(0x50, 0x5C);                                              // push eax; pop esp
                p.Db(0x83, 0xC4, 0x40);                                        // add esp, 40h
                p.Db(0x01, 0xE3);                                              // add ebx, esp
                p.Db(0x66, 0x50, 0x66, 0x5C);                                  // push ax; pop sp
                p.Db(0x01, 0xE3, 0x83, 0xC4, 0x40);                            // add ebx, esp; add esp, 40h
                p.Db(0x54, 0x58, 0x01, 0xC3);                                  // push esp; pop eax; add ebx, eax
                p.Db(0x66, 0x54, 0x66, 0x5A, 0x01, 0xD3);                      // push sp; pop dx; add ebx, edx
                p.Loop(top);
            }, d => !memNative || d.Nat(DK_POP) >= 12000 ? null : $"only {d.Nat(DK_POP)} POPs ran natively");

        // 2. a store onto a code line: another block's code (F's immediate) and the running block's own code (X's immediate): mutant 8
        foreach (bool pg in new[] { true, false })
            T("smc-store", pg, p =>
            {
                p.Db(0xEB, 0x06);                                              // jmp main
                uint f = p.Here; p.Db(0xB8).D32(0x11111111).Db(0xC3);         // F: mov eax, 11111111h; ret
                p.Db(0xB9).D32(6000);                                          // main: mov ecx, 6000
                uint top = p.Here;
                p.Call(f).Db(0x01, 0xC3);                                      // call F; add ebx, eax
                p.Db(0x89, 0xCA, 0x81, 0xE2).D32(0x1FF).Db(0x83, 0xFA, 0x07);  // mov edx, ecx; and edx, 1FFh; cmp edx, 7
                p.Db(0x75, 12);                                                // jne skip
                uint st1 = p.Here; p.Db(0x89, 0x0D).D32(f + 1);               // mov [F + 1], ecx
                uint st2 = p.Here; p.Db(0x89, 0x0D).D32(0);                   // mov [X + 1], ecx   (address patched below)
                uint x = p.Here; p.Db(0xBE).D32(0x22222222);                  // skip / X: mov esi, 22222222h
                uint xa = x + 1; int at = (int)(st2 + 2 - p.Org); p.B[at] = (byte)xa; p.B[at + 1] = (byte)(xa >> 8); p.B[at + 2] = (byte)(xa >> 16); p.B[at + 3] = (byte)(xa >> 24);
                p.Db(0x01, 0xF3);                                              // add ebx, esi
                p.Loop(top);
            }, d => !memNative || d.Itp(DK_MOVEG, X64Why.CodeLine) + (cpg ? d.Itp(DK_MOVEG, X64Why.MemSlow) : 0) >= 4 ? null : $"only {d.Itp(DK_MOVEG, X64Why.CodeLine)} stores were stopped by the code-line guard (X86_M7CPG moves them to MemSlow: {d.Itp(DK_MOVEG, X64Why.MemSlow)})");

        // 3. MOV r, Sreg / MOV m16, Sreg / MOV Sreg, r / MOV Sreg, m16, a specialised segment (ES) changing inside the block, PUSHF,
        //    PUSH Sreg (16 and 32-bit): mutants 10 and 11
        foreach (bool pg in new[] { true, false })
            T("mov-sreg", pg, p =>
            {
                p.Db(0xB9).D32(3000).Db(0xBE).D32(0x10).Db(0xBF).D32(0x18);   // mov ecx, 3000; mov esi, 10h; mov edi, 18h
                uint top = p.Here;
                p.Db(0xB8).D32(0xFFFFFFFF).Db(0x8C, 0xD8, 0x01, 0xC3);        // mov eax, -1; mov eax, ds; add ebx, eax
                p.Db(0xBA).D32(0xFFFFFFFF).Db(0x66, 0x8C, 0xDA, 0x01, 0xD3);  // mov edx, -1; mov dx, ds; add ebx, edx
                p.Db(0x8C, 0x1D).D32(MtData).Db(0x03, 0x1D).D32(MtData);      // mov [data], ds; add ebx, [data]
                p.Db(0x8E, 0xC7);                                              // mov es, di         (base 200000h)
                p.Db(0x26, 0xA1).D32(0x100).Db(0x01, 0xC3);                   // mov eax, es:[100h]; add ebx, eax
                p.Db(0x26, 0x89, 0x0D).D32(0x180);                            // mov es:[180h], ecx
                p.Db(0x8E, 0xC6);                                              // mov es, si         (flat again)
                p.Db(0x26, 0xA1).D32(0x100).Db(0x01, 0xC3);                   // mov eax, es:[100h]; add ebx, eax
                p.Db(0x8E, 0x25).D32(MtData + 0x10);                          // mov fs, [data + 10h]   (18h)
                p.Db(0x64, 0xA1).D32(0x104).Db(0x01, 0xC3);                   // mov eax, fs:[104h]; add ebx, eax
                p.Db(0x9C, 0x58, 0x01, 0xC3);                                  // pushfd; pop eax; add ebx, eax
                p.Db(0x1E, 0x5A, 0x01, 0xD3);                                  // push ds; pop edx; add ebx, edx
                p.Db(0x0F, 0xA0, 0x5A, 0x01, 0xD3);                            // push fs; pop edx; add ebx, edx
                p.Db(0x66, 0x1E, 0x66, 0x5A, 0x01, 0xD3);                      // push ds (16-bit); pop dx; add ebx, edx
                p.Db(0x66, 0x9C, 0x66, 0x58, 0x01, 0xC3);                      // pushf; pop ax; add ebx, eax
                p.Loop(top);
            }, d => !memNative && !nospec || d.Nat(DK_MOVSR) >= 6000 && d.Nat(DK_SRMOV) >= 6000 && d.Nat(DK_STKOP) >= 9000 ? null : $"MOV r/m, Sreg {d.Nat(DK_MOVSR)}, MOV Sreg, r/m {d.Nat(DK_SRMOV)}, PUSHF / PUSH Sreg {d.Nat(DK_STKOP)} through the backend (want 6000 / 6000 / 9000)");

        // 4. the 16-bit operand forms and the frames: PUSHAD / POPAD, PUSHA / POPA, LEAVE (32 and 16), PUSH imm (4 forms)
        foreach (bool pg in new[] { true, false })
            T("stack-forms", pg, p =>
            {
                p.Db(0xB9).D32(3000).Db(0xBD).D32(0x12345678);                // mov ecx, 3000; mov ebp, 12345678h
                uint top = p.Here;
                p.Db(0xB8).D32(0xA0A0A0A0).Db(0x01, 0xC8, 0x89, 0xC6, 0xF7, 0xD6, 0x89, 0xF7, 0x01, 0xCF);   // mov eax, A0A0A0A0h; add eax, ecx; mov esi, eax; not esi; mov edi, esi; add edi, ecx
                p.Db(0x60);                                                    // pushad
                p.Db(0x31, 0xC0, 0x31, 0xD2, 0x31, 0xF6, 0x31, 0xFF);         // xor eax / edx / esi / edi
                p.Db(0x61, 0x01, 0xC3, 0x01, 0xF3, 0x01, 0xFB);               // popad; add ebx, eax; add ebx, esi; add ebx, edi
                p.Db(0x66, 0x60);                                              // pusha (16-bit)
                p.Db(0x31, 0xC0, 0x31, 0xD2, 0x31, 0xF6, 0x31, 0xFF);         // xor eax / edx / esi / edi
                p.Db(0x66, 0x61, 0x01, 0xC3, 0x01, 0xF3, 0x01, 0xFB, 0x01, 0xE3);   // popa (16-bit); add ebx, eax / esi / edi / esp
                p.Db(0x55, 0x89, 0xE5, 0x83, 0xEC, 0x10, 0xC9, 0x01, 0xEB);   // push ebp; mov ebp, esp; sub esp, 10h; leave; add ebx, ebp
                p.Db(0x55, 0x89, 0xE5, 0x83, 0xEC, 0x08, 0x66, 0xC9, 0x83, 0xC4, 0x02, 0x01, 0xEB, 0x01, 0xE3);   // push ebp; mov ebp, esp; sub esp, 8; leave (16-bit); add esp, 2; add ebx, ebp; add ebx, esp
                p.Db(0x68).D32(0x12345678).Db(0x58, 0x01, 0xC3);              // push 12345678h; pop eax; add ebx, eax
                p.Db(0x66, 0x68, 0x34, 0x92, 0x66, 0x58, 0x01, 0xC3);         // push 9234h (16-bit); pop ax; add ebx, eax
                p.Db(0x6A, 0xFF, 0x5A, 0x01, 0xD3);                            // push -1; pop edx; add ebx, edx
                p.Db(0x66, 0x6A, 0x80, 0x66, 0x5A, 0x01, 0xD3);                // push -128 (16-bit); pop dx; add ebx, edx
                p.Loop(top);
            }, d => !memNative || d.Nat(DK_STKOP) >= 11000 && d.Nat(DK_LEAVE) >= 5500 && d.Nat(DK_PUSH) >= 17000 && d.Nat(DK_POP) >= 11000 ? null : $"PUSHA / POPA {d.Nat(DK_STKOP)}, LEAVE {d.Nat(DK_LEAVE)}, PUSH {d.Nat(DK_PUSH)}, POP {d.Nat(DK_POP)} natively (want 11000 / 5500 / 17000 / 11000)");

        // 5. paging off: the last dword of RAM (native), an access that crosses the end, accesses past the end (reads 0, a store is
        //    dropped: the interpreter's), the last byte below A0000: mutant 16
        T("ram-end", false, p =>
        {
            p.Db(0xB9).D32(3000);                                              // mov ecx, 3000
            uint top = p.Here;
            p.Db(0xA1).D32(0x3FFFFC).Db(0x01, 0xC3);                           // mov eax, [3FFFFCh]; add ebx, eax
            p.Db(0xA1).D32(0x3FFFFE).Db(0x01, 0xC3);                           // mov eax, [3FFFFEh]; add ebx, eax   (crosses the end)
            p.Db(0xA1).D32(0x480100).Db(0x01, 0xC3);                           // mov eax, [480100h]; add ebx, eax   (past the end: 0)
            p.Db(0x89, 0x0D).D32(0x480200);                                    // mov [480200h], ecx                 (dropped)
            p.Db(0xA0).D32(0x9FFFF).Db(0x01, 0xC3);                            // mov al, [9FFFFh]; add ebx, eax
            p.Loop(top);
        }, d => !memNative || d.Itp(DK_MOVGE, X64Why.MemSlow) >= 5500 && d.Itp(DK_MOVEG, X64Why.MemSlow) >= 2500 && d.Nat(DK_MOVGE) >= 5000 ? null : $"loads stopped by the RAM guard {d.Itp(DK_MOVGE, X64Why.MemSlow)} (want 5500), stores {d.Itp(DK_MOVEG, X64Why.MemSlow)} (want 2500), native loads {d.Nat(DK_MOVGE)} (want 5000)");

        // ================================================================================================ PART 2 (see the file header)
        bool pted = X64Backend.PteDirtyOn && X64Backend.MemMut != 18;
        void T2(string name, bool paging, Action<RvA> body, Action<byte[], RvA>? patch = null, Func<MtCounts, string?>? expect = null, bool io = false)
        {
            if (only != null && !name.Contains(only)) return;
            foreach (int fine in new[] { 0, 9 }) { if (!MtMine()) continue; ran++; fails += RvOne(name, paging, fine, body, patch, expect, io, verbose); }
        }

        // E. the guest clears a PTE's dirty bit without flushing the TLB, then stores to the page again
        T2("dirty-bit", true, a =>
        {
            uint pte = MtPt + 4 * (MtData >> 12);
            a.Db(0xB9).D32(3000);
            uint top = a.Here;
            a.Db(0x89, 0x0D).D32(MtData + 0x40);                               // mov [data + 40h], ecx
            a.Db(0x83, 0x25).D32(pte).Db(0xBF);                                // and dword [pte], ~40h
            a.Db(0x89, 0x0D).D32(MtData + 0x44);                               // mov [data + 44h], ecx
            a.Db(0x8B, 0x15).D32(MtData + 0x40).Db(0x01, 0xD3);                // mov edx, [data + 40h]; add ebx, edx
            a.Loop(top);
                }, null, d => !memNative || !pted || d.Itp(DK_MOVEG, X64Why.MemSlow) >= 2500 ? null : $"only {d.Itp(DK_MOVEG, X64Why.MemSlow)} stores were stopped by the dirty-bit test (want 2500)");

        // F. non-identity pages, page splits (loads, stores, PUSH, PUSHA / POPA, LEAVE, 16-bit PUSH / POP), aliases
        T2("split", true, a =>
        {
            a.Db(0xB9).D32(3000);
            uint top = a.Here;
            a.Db(0x8B, 0x15).D32(0x40FFE).Db(0x01, 0xD3);                      // mov edx, [40FFEh]; add ebx, edx   (split)
            a.Db(0x89, 0x0D).D32(0x40FFD);                                     // mov [40FFDh], ecx                 (split)
            a.Db(0x66, 0x8B, 0x15).D32(0x40FFF).Db(0x01, 0xD3);                // mov dx, [40FFFh]; add ebx, edx    (split)
            a.Db(0x8B, 0x15).D32(0x40FFC).Db(0x01, 0xD3);                      // mov edx, [40FFCh]; add ebx, edx
            a.Db(0x89, 0x0D).D32(0x41000).Db(0x8B, 0x15).D32(0x40100).Db(0x01, 0xD3);
            a.Db(0x89, 0xE6);                                                  // mov esi, esp
            a.Db(0xBC).D32(0x41002).Db(0x51, 0x5A, 0x01, 0xD3);                // mov esp, 41002h; push ecx; pop edx; add ebx, edx
            a.Db(0xBC).D32(0x41010).Db(0x60, 0x61);                            // mov esp, 41010h; pushad; popad
            a.Db(0xBC).D32(0x41000).Db(0x51, 0x5A, 0x01, 0xD3);                // mov esp, 41000h; push ecx; pop edx; add ebx, edx
            a.Db(0xBD).D32(0x40FFE).Db(0xC9, 0x01, 0xEB, 0x01, 0xE3, 0x31, 0xED);   // mov ebp, 40FFEh; leave; add ebx, ebp; add ebx, esp; xor ebp, ebp
            a.Db(0xBC).D32(0x41001).Db(0x66, 0x51, 0x66, 0x5A, 0x01, 0xD3);    // mov esp, 41001h; push cx; pop dx; add ebx, edx
            a.Db(0x89, 0xF4);                                                  // mov esp, esi
            a.Db(0x89, 0x0D).D32(0x50010).Db(0x8B, 0x15).D32(0x41010).Db(0x01, 0xD3);   // mov [50010h], ecx; mov edx, [41010h]; add ebx, edx (the same frame)
            a.Db(0x89, 0x0D).D32(0x40020).Db(0x8B, 0x15).D32(0x52020).Db(0x01, 0xD3);
            a.Loop(top);
        }, (img, a) =>
        {
            RvW32(img, MtPt + 4 * 0x40, 0x52000 | 0x67); RvW32(img, MtPt + 4 * 0x41, 0x50000 | 0x67);
            for (uint i = 0x50000; i < 0x54000; i += 4) RvW32(img, i, 0x9E3779B9u * i + 0x1234567);
            for (uint i = 0x40000; i < 0x42000; i += 4) RvW32(img, i, 0x7F4A7C15u * i + 0x89);
        });

        // A. ring 3 with a TSS: not-present, supervisor-only and read-only pages under PUSHA / PUSH / loads / stores (the handler
        //    repairs the page and retries), supervisor TLB entries that ring 3 must not use, the 4 GB wrap of ESP / EBP under
        //    PUSH / POP / LEAVE (#SS), PUSHA / POPA running into an unmapped page part-way
        T2("user-faults", true, a =>
        {
            a.Db(0x0F, 0x01, 0x15).D32(RvGdtr).Db(0x0F, 0x01, 0x1D).D32(RvIdtr);    // lgdt; lidt
            a.Db(0xB8).D32(0x30).Db(0x0F, 0x00, 0xD8);                         // mov eax, 30h; ltr ax
            a.Db(0x6A, 0x2B, 0x68).D32(RvUStack).Db(0x6A, 0x02, 0x6A, 0x23, 0x68).Abs("U").Db(0xCF);   // push 2Bh; push ustack; push 2; push 23h; push U; iretd
            RvHandlers(a);
            a.L("H31").Db(0x50);                                               // push eax
            a.Db(0x83, 0x25).D32(MtPt + 4 * 0x60).Db(0xFE);                    // and [pte 60], ~1
            a.Db(0x83, 0x25).D32(MtPt + 4 * 0x61).Db(0xFE);                    // and [pte 61], ~1
            a.Db(0x83, 0x25).D32(MtPt + 4 * 0x62).Db(0xFB);                    // and [pte 62], ~4   (supervisor only)
            a.Db(0x83, 0x25).D32(MtPt + 4 * 0x63).Db(0xFD);                    // and [pte 63], ~2   (read only)
            a.Db(0x0F, 0x20, 0xD8, 0x0F, 0x22, 0xD8);                          // mov eax, cr3; mov cr3, eax
            a.Db(0xA1).D32(0x62020);                                           // mov eax, [62020h]      (ring 0 may)
            a.Db(0x89, 0x0D).D32(0x63020);                                     // mov [63020h], ecx      (ring 0 may: WP = 0)
            a.Db(0x58, 0xCF);                                                  // pop eax; iretd
            a.L("U").Db(0xB8).D32(0x2B).Db(0x8E, 0xD8, 0x8E, 0xC0);            // mov eax, 2Bh; mov ds, ax; mov es, ax
            a.Db(0xB9).D32(1200);
            uint top = a.Here;
            a.Db(0xCD, 0x31);
            a.Db(0xBC).D32(0x61008).Db(0x60, 0x61);                            // mov esp, 61008h; pushad; popad
            a.Db(0xCD, 0x31);
            a.Db(0xBC).D32(0x60F00).Db(0x51, 0x5A, 0x01, 0xD3);                // mov esp, 60F00h; push ecx; pop edx; add ebx, edx
            a.Db(0x8B, 0x15).D32(0x62010).Db(0x01, 0xD3);                      // mov edx, [62010h]   (supervisor only)
            a.Db(0x8B, 0x15).D32(0x63010).Db(0x01, 0xD3);                      // mov edx, [63010h]   (read only: a load may)
            a.Db(0x89, 0x0D).D32(0x63010);                                     // mov [63010h], ecx   (read only)
            a.Db(0x89, 0x0D).D32(0x61800);                                     // mov [61800h], ecx   (not present)
            a.Rec("Ra").Db(0xBC).D32(2).Db(0x51);                              // mov esp, 2; push ecx           (#SS)
            a.L("Ra").Rec("Rb").Db(0xBC).D32(0xFFFFFFFE).Db(0x5A);             // mov esp, FFFFFFFEh; pop edx    (#SS)
            a.L("Rb").Rec("Rc").Db(0xBD).D32(0xFFFFFFFD).Db(0xC9);             // mov ebp, FFFFFFFDh; leave      (#SS)
            a.L("Rc").Rec("Rd").Db(0xBC).D32(0x10).Db(0x60);                   // mov esp, 10h; pushad           (#PF at FFFFFFFCh)
            a.L("Rd").Db(0x31, 0xED).Rec("Re").Db(0xBC).D32(0x3FFFF0).Db(0x61);   // xor ebp, ebp; mov esp, 3FFFF0h; popad   (#PF at 400000h)
            a.L("Re").Db(0xBC).D32(RvUStack);
            a.Db(0x51, 0x5A, 0x01, 0xD3, 0x60, 0x61, 0x55, 0x89, 0xE5, 0xC9);  // push ecx; pop edx; add ebx, edx; pushad; popad; push ebp; mov ebp, esp; leave
            a.Db(0x8B, 0x15).D32(MtData + 0x100).Db(0x01, 0xD3, 0x89, 0x0D).D32(MtData + 0x200);
            a.Loop(top);
            a.Db(0xCD, 0x30);
            a.L("H30");
        }, (img, a) => { RvGate(img, 14, a["Hpf"], 0x8E); RvGate(img, 13, a["Hrec"], 0x8E); RvGate(img, 12, a["Hrec"], 0x8E); RvGate(img, 0x30, a["H30"], 0xEE); RvGate(img, 0x31, a["H31"], 0xEE); });

        // B. segments: a limited 32-bit data segment (the last byte / word / dword and one past: #GP), an expand-down one, a limited
        //    32-bit stack segment (stack forms, [ebp] operands, LEAVE past the limit: #SS), a 16-bit stack under code compiled for a 32-bit one
        foreach (bool pg in new[] { true, false })
            T2("segs", pg, a =>
            {
                a.Db(0x0F, 0x01, 0x15).D32(RvGdtr).Db(0x0F, 0x01, 0x1D).D32(RvIdtr);
                a.Db(0xE9).D32(0);   // jmp M (patched below)
                int jpos = a.P.B.Count - 4;
                RvHandlers(a);
                a.L("S").Db(0x51, 0x5A, 0x01, 0xD3, 0x60, 0x61, 0x55, 0x89, 0xE5, 0xC9, 0x9C, 0x5A, 0x01, 0xD3, 0x66, 0x51, 0x66, 0x5A, 0x01, 0xD3, 0x6A, 0x7F, 0x5A, 0x01, 0xD3, 0xC3);
                a.L("M");
                // loop A: ES = 18h
                a.Db(0xB8).D32(0x18).Db(0x8E, 0xC0).Db(0xB9).D32(2500);
                uint topA = a.Here;
                a.Db(0x26, 0x8B, 0x15).D32(0xFFFFC).Db(0x01, 0xD3);
                a.Rec("Ra1").Db(0x26, 0x8B, 0x15).D32(0xFFFFD);
                a.L("Ra1").Db(0x66, 0x26, 0x89, 0x0D).D32(0xFFFFE);
                a.Rec("Ra2").Db(0x66, 0x26, 0x89, 0x0D).D32(0xFFFFF);
                a.L("Ra2").Db(0x26, 0x8A, 0x15).D32(0xFFFFF).Db(0x01, 0xD3);
                a.Rec("Ra3").Db(0x26, 0x8A, 0x15).D32(0x100000);
                a.L("Ra3").Db(0xBF).D32(0xFFFFFFFF).Rec("Ra4").Db(0x26, 0x8A, 0x17);
                a.L("Ra4").Db(0xBF).D32(0xFFFFFFFC).Db(0x26, 0x8B, 0x57, 0x08, 0x01, 0xD3);
                a.Db(0x26, 0x89, 0x4F, 0x0C, 0x31, 0xFF);
                a.Loop(topA);
                // loop B: ES = 38h (expand-down, valid from 1000h)
                a.Db(0xB8).D32(0x38).Db(0x8E, 0xC0).Db(0xB9).D32(2500);
                uint topB = a.Here;
                a.Db(0x26, 0x8B, 0x15).D32(0x30100).Db(0x01, 0xD3);
                a.Db(0x26, 0x89, 0x0D).D32(0x30200);
                a.Db(0x26, 0x8B, 0x15).D32(0x1000).Db(0x01, 0xD3);
                a.Rec("Rb1").Db(0x26, 0x8A, 0x15).D32(0xFFF);
                a.L("Rb1").Rec("Rb2").Db(0x26, 0x8B, 0x15).D32(0xFFE);
                a.L("Rb2").Db(0x26, 0x8B, 0x15).D32(0xFFFE).Db(0x01, 0xD3);
                a.Db(0x26, 0x8B, 0x15).D32(0x10000).Db(0x01, 0xD3);
                a.Rec("Rb3").Db(0xBF).D32(0xFFFFFFFE).Db(0x26, 0x8B, 0x17);
                a.L("Rb3").Db(0x31, 0xFF);
                a.Loop(topB);
                a.Db(0xB8).D32(0x10).Db(0x8E, 0xC0);
                // loop C: SS = 18h, ESP = 80000h
                a.Db(0xB8).D32(0x18).Db(0x8E, 0xD0).Db(0xBC).D32(0x80000).Db(0xB9).D32(2500);
                uint topC = a.Here;
                a.Db(0x51, 0x5A, 0x01, 0xD3, 0x60, 0x61, 0x66, 0x51, 0x66, 0x5A, 0x01, 0xD3);
                a.Db(0x55, 0x89, 0xE5, 0x83, 0xEC, 0x10, 0xC9);
                a.Db(0x68).D32(0x13572468).Db(0x5A, 0x01, 0xD3);
                a.Db(0xBD).D32(0x7FF00).Db(0x89, 0x4D, 0x08, 0x8B, 0x55, 0x08, 0x01, 0xD3);        // mov ebp, 7FF00h; mov [ebp + 8], ecx; mov edx, [ebp + 8]; add ebx, edx
                a.Db(0xBD).D32(0xFFFFC).Db(0x8B, 0x55, 0x00, 0x01, 0xD3);                          // mov ebp, FFFFCh; mov edx, [ebp]; add ebx, edx
                a.Rec("Rc1").Db(0x8B, 0x55, 0x01);                                                 // mov edx, [ebp + 1]   (#SS)
                a.L("Rc1").Rec("Rc2").Db(0xBD).D32(0xFFFFE).Db(0xC9);                              // mov ebp, FFFFEh; leave   (#SS)
                a.L("Rc2").Db(0xBD).D32(0xFFFFC).Db(0x89, 0xE2, 0xC9, 0x01, 0xEB, 0x01, 0xE3, 0x89, 0xD4, 0x31, 0xED);   // mov ebp, FFFFCh; mov edx, esp; leave; add ebx, ebp; add ebx, esp; mov esp, edx; xor ebp, ebp
                a.Loop(topC);
                a.Db(0xB8).D32(0x10).Db(0x8E, 0xD0).Db(0xBC).D32(MtStack);
                // loops D: the subroutine S on a 32-bit stack, on a 16-bit stack (SS = 40h), and on a 32-bit one again
                a.Db(0xB9).D32(2000); uint d1 = a.Here; a.Db(0xE8); a.D32(a["S"] - (a.Here + 4)); a.Loop(d1);
                a.Db(0xB8).D32(0x40).Db(0x8E, 0xD0).Db(0xBC).D32(0x12348000).Db(0xB9).D32(2000);
                uint d2 = a.Here; a.Db(0xE8); a.D32(a["S"] - (a.Here + 4)); a.Loop(d2);
                a.Db(0x01, 0xE3);                                                                   // add ebx, esp
                a.Db(0xB8).D32(0x10).Db(0x8E, 0xD0).Db(0xBC).D32(MtStack);
                a.Db(0xB9).D32(500); uint d3 = a.Here; a.Db(0xE8); a.D32(a["S"] - (a.Here + 4)); a.Loop(d3);
                // the jump over the handlers: relative
                uint rel = a["M"] - (a.P.Org + (uint)jpos + 4);
                a.P.B[jpos] = (byte)rel; a.P.B[jpos + 1] = (byte)(rel >> 8); a.P.B[jpos + 2] = (byte)(rel >> 16); a.P.B[jpos + 3] = (byte)(rel >> 24);
            }, (img, a) =>
            {
                RvGate(img, 13, a["Hrec"], 0x8E); RvGate(img, 12, a["Hrec"], 0x8E); RvGate(img, 14, a["Hpf"], 0x8E);
                for (uint i = 0x2F0000; i < 0x300000; i += 4) RvW32(img, i, 0x9E3779B9u * i + 77);
                for (uint i = 0x27F000; i < 0x280000; i += 4) RvW32(img, i, 0x51ED270Bu * i + 5);
            }, d => memNative ? d.SegsReach() : d.CountRule());

        // C. stores onto the RUNNING block through PUSH / PUSH r16 / MOV [m], Sreg / PUSHF / PUSHA, and a store whose LAST byte
        //    only is on a code line and changes an opcode
        foreach (bool pg in new[] { true, false })
            T2("smc-stack", pg, a =>
            {
                a.Db(0xB9).D32(3000);
                uint top = a.Here;
                a.Db(0x89, 0xE2);                                              // mov edx, esp
                a.Db(0xBC).Abs("X1", 5).Db(0x51, 0x89, 0xD4);                  // mov esp, X1 + 5; push ecx; mov esp, edx
                a.L("X1").Db(0xBE).D32(0x22222222).Db(0x01, 0xF3);             // X1: mov esi, imm; add ebx, esi
                a.Db(0xBC).Abs("X2", 3).Db(0x66, 0x51, 0x89, 0xD4);            // mov esp, X2 + 3; push cx; mov esp, edx
                a.L("X2").Db(0xBE).D32(0x33333333).Db(0x01, 0xF3);
                a.Db(0x8C, 0x1D).Abs("X3", 1);                                 // mov [X3 + 1], ds
                a.L("X3").Db(0xBE).D32(0x44444444).Db(0x01, 0xF3);
                a.Db(0xBC).Abs("X4", 5).Db(0x9C, 0x89, 0xD4);                  // mov esp, X4 + 5; pushfd; mov esp, edx
                a.L("X4").Db(0xBE).D32(0x55555555).Db(0x01, 0xF3);
                a.Db(0xBC).Abs("Y", 32).Db(0x60, 0x89, 0xD4);                  // mov esp, Y + 32; pushad; mov esp, edx
                a.Db(0xEB, 0x20).L("Y"); for (int i = 0; i < 32; i++) a.Db(0);
                a.Db(0x8B, 0x35).Abs("Y", 8).Db(0x01, 0xF3);                   // mov esi, [Y + 8]; add ebx, esi
                a.Db(0x89, 0xCF, 0x83, 0xE7, 0x01, 0xC1, 0xE7, 0x18, 0x81, 0xCF).D32(0xBE000000).Db(0x09, 0xCF);   // mov edi, ecx; and edi, 1; shl edi, 24; or edi, BE000000h; or edi, ecx
                a.Db(0x89, 0x3D).Abs("Zc", -3);                                // mov [Zc - 3], edi   (its last byte = Zc's opcode: BE or BF)
                a.Db(0xE9).D32(0); int jp = a.P.B.Count - 4;                   // jmp Zc
                for (int i = 0; i < 80; i++) a.Db(0);
                while ((a.Here & 63) != 0) a.Db(0);
                a.L("Zc").Db(0xBE).D32(0x66666666).Db(0x01, 0xF3, 0x01, 0xFB); // Zc: mov esi / edi, 66666666h; add ebx, esi; add ebx, edi
                uint rel = a["Zc"] - (a.P.Org + (uint)jp + 4);
                a.P.B[jp] = (byte)rel; a.P.B[jp + 1] = (byte)(rel >> 8); a.P.B[jp + 2] = (byte)(rel >> 16); a.P.B[jp + 3] = (byte)(rel >> 24);
                a.Loop(top);
            });

        // D. 16-bit addressing in 32-bit code (the 64 KB wrap of base + index + displacement, the SS default of BP forms), and a store
        //    through [si] = FFFEh that ends on the first code line
        foreach (bool pg in new[] { true, false })
            T2("a16", pg, a =>
            {
                a.Db(0xBD).D32(0x77770100).Db(0xBE).D32(0x55559000).Db(0xBF).D32(0x33338000).Db(0x31, 0xD2);
                a.Db(0xB9).D32(3000);
                uint top = a.Here;
                a.Db(0x67, 0x8B, 0x04, 0x01, 0xC2);                            // mov eax, [si]; add edx, eax
                a.Db(0x67, 0x8B, 0x05, 0x01, 0xC2);                            // mov eax, [di]
                a.Db(0x67, 0x8B, 0x42, 0x10, 0x01, 0xC2);                      // mov eax, [bp + si + 10h]
                a.Db(0x67, 0x8B, 0x43, 0xF0, 0x01, 0xC2);                      // mov eax, [bp + di - 10h]
                a.Db(0x67, 0x8B, 0x84, 0x00, 0x90, 0x01, 0xC2);                // mov eax, [si + 9000h]   (wraps to 2000h)
                a.Db(0x67, 0x8B, 0x46, 0x10, 0x01, 0xC2);                      // mov eax, [bp + 10h]
                a.Db(0x67, 0xA1, 0x34, 0x82, 0x01, 0xC2);                      // mov eax, [8234h]
                a.Db(0x67, 0x89, 0x0D);                                        // mov [di], ecx
                a.Db(0x67, 0x89, 0x4C, 0x08);                                  // mov [si + 8], ecx
                a.Db(0x67, 0x66, 0x89, 0x4D, 0xFF);                            // mov [di - 1], cx        (7FFFh)
                a.Db(0x67, 0x03, 0x54, 0x7F);                                  // add edx, [si + 7Fh]
                a.Db(0x67, 0x8D, 0x40, 0x7F, 0x01, 0xC2);                      // lea eax, [bx + si + 7Fh]; add edx, eax
                a.Db(0x01, 0xD3);                                              // add ebx, edx
                a.Loop(top);
                a.Db(0xBE).D32(0xFFFE).Db(0xB9).D32(600);
                uint top2 = a.Here;
                a.Db(0x67, 0x8B, 0x04, 0x01, 0xC3);                            // mov eax, [si]; add ebx, eax   (FFFEh..10001h)
                a.Db(0x67, 0x89, 0x0C);                                        // mov [si], ecx                 (ends on the first code line)
                a.Db(0x67, 0x8A, 0x44, 0x01, 0x01, 0xC3);                      // mov al, [si + 1]; add ebx, eax (FFFFh)
                a.Loop(top2);
            }, (img, a) => { for (uint i = 0x8000; i < 0xA000; i += 4) RvW32(img, i, 0x2545F491u * i + 3); for (uint i = 0x2000; i < 0x2800; i += 4) RvW32(img, i, 0x1B873593u * i + 9); for (uint i = 0x208000; i < 0x20A000; i += 4) RvW32(img, i, i); });


        // E2. the same through PUSH (lane L5's own form): the stack page's dirty bit cleared between two pushes
        T2("dirty-push", true, a =>
        {
            uint pte = MtPt + 4 * ((MtStack - 4) >> 12);
            a.Db(0xB9).D32(3000);
            uint top = a.Here;
            a.Db(0x51);                                                        // push ecx
            a.Db(0x83, 0x25).D32(pte).Db(0xBF);                                // and dword [pte], ~40h
            a.Db(0x51, 0x83, 0xC4, 0x08);                                      // push ecx; add esp, 8
            a.Loop(top);
                }, null, d => !memNative || !pted || d.Itp(DK_PUSH, X64Why.MemSlow) >= 2500 ? null : $"only {d.Itp(DK_PUSH, X64Why.MemSlow)} PUSHes were stopped by the dirty-bit test (want 2500)");

        // G. a HELPER form (MOV [m], Sreg / PUSHF / PUSH Sreg) and a native PUSHA store onto the block that is running, the block being
        //    valid at its entry (the bytes are put back before the loop closes): the rest of the block must not run from the old bytes
        foreach (bool pg in new[] { true, false })
            T2("smc-helper", pg, a =>
            {
                a.Db(0xB9).D32(2500);
                uint t1 = a.Here;
                a.Db(0x8C, 0x1D).Abs("G1", 1);                                 // mov [G1 + 1], ds
                a.L("G1").Db(0xBE).D32(0x44444444).Db(0x01, 0xF3);             // G1: mov esi, 44444444h; add ebx, esi
                a.Db(0xC7, 0x05).Abs("G1", 1).D32(0x44444444);                 // mov dword [G1 + 1], 44444444h
                a.Loop(t1);
                a.Db(0xB9).D32(2500);
                uint t2 = a.Here;
                a.Db(0x89, 0xE2, 0xBC).Abs("G2", 5).Db(0x9C, 0x89, 0xD4);      // mov edx, esp; mov esp, G2 + 5; pushfd; mov esp, edx
                a.L("G2").Db(0xBE).D32(0x55555555).Db(0x01, 0xF3);
                a.Db(0xC7, 0x05).Abs("G2", 1).D32(0x55555555);
                a.Loop(t2);
                a.Db(0xB9).D32(2500);
                uint t3 = a.Here;
                a.Db(0x89, 0xE2, 0xBC).Abs("G3", 5).Db(0x1E, 0x89, 0xD4);      // mov edx, esp; mov esp, G3 + 5; push ds; mov esp, edx
                a.L("G3").Db(0xBE).D32(0x77777777).Db(0x01, 0xF3);
                a.Db(0xC7, 0x05).Abs("G3", 1).D32(0x77777777);
                a.Loop(t3);
                a.Db(0xB9).D32(2500);
                uint t4 = a.Here;
                a.Db(0x50, 0x58);                                              // push eax; pop eax   (so that SS is one of the region's segments)
                a.Db(0xBE).D32(0x00001AEB).Db(0x89, 0xCF, 0x89, 0xE2);         // mov esi, 1AEBh; mov edi, ecx; mov edx, esp
                a.Db(0xBC).Abs("P", 32).Db(0x60, 0x89, 0xD4);                  // mov esp, P + 32; pushad; mov esp, edx
                a.Db(0xBE).L("P").D32(0x00006666);                             // mov esi, imm   (the imm = PUSHA's EDI slot)
                a.Db(0xEB, 0x1A); for (int i = 0; i < 26; i++) a.Db(0);        // jmp P + 32     (= the ESI slot: the same bytes)
                a.Db(0x01, 0xF3);                                              // add ebx, esi
                a.Db(0xC7, 0x05).Abs("P", 0).D32(0x00006666);
                for (int i = 8; i < 32; i += 4) a.Db(0xC7, 0x05).Abs("P", i).D32(0);
                a.Loop(t4);
            });

        // B2. as B, the limits INSIDE a page (with paging on the page-split test must not be what stops the access)
        foreach (bool pg in new[] { true, false })
            T2("lim-inpage", pg, a =>
            {
                a.Db(0x0F, 0x01, 0x15).D32(RvGdtr).Db(0x0F, 0x01, 0x1D).D32(RvIdtr);
                a.Db(0xE9).D32(0); int jpos = a.P.B.Count - 4;
                RvHandlers(a);
                a.L("M");
                a.Db(0xB8).D32(0x48).Db(0x8E, 0xC0).Db(0xB9).D32(2500);
                uint tA = a.Here;
                a.Db(0x26, 0x8B, 0x15).D32(0xFF7FC).Db(0x01, 0xD3);
                a.Rec("R1").Db(0x26, 0x8B, 0x15).D32(0xFF7FD);
                a.L("R1").Rec("R2").Db(0x26, 0x8A, 0x15).D32(0xFF800);
                a.L("R2").Rec("R3").Db(0x66, 0x26, 0x89, 0x0D).D32(0xFF7FF);
                a.L("R3").Db(0x66, 0x26, 0x89, 0x0D).D32(0xFF7FE).Db(0x26, 0x8A, 0x15).D32(0xFF7FF).Db(0x01, 0xD3);
                a.Db(0xBF).D32(0xFF7FA).Rec("R4").Db(0x26, 0x8B, 0x57, 0x04);
                a.L("R4").Db(0x26, 0x8B, 0x57, 0x02, 0x01, 0xD3, 0x31, 0xFF);
                a.Loop(tA);
                a.Db(0xB8).D32(0x50).Db(0x8E, 0xC0).Db(0xB9).D32(2500);
                uint tB = a.Here;
                a.Db(0x26, 0x8B, 0x15).D32(0x30800).Db(0x01, 0xD3);
                a.Rec("R5").Db(0x26, 0x8A, 0x15).D32(0x307FF);
                a.L("R5").Rec("R6").Db(0x26, 0x8B, 0x15).D32(0x307FD);
                a.L("R6").Db(0x26, 0x89, 0x0D).D32(0x30810);
                a.Loop(tB);
                a.Db(0xB8).D32(0x58).Db(0x8E, 0xC0).Db(0xB9).D32(2500);
                uint tB3 = a.Here;
                a.Db(0x26, 0x8B, 0x15).D32(0x30100).Db(0x01, 0xD3);
                a.Rec("R7").Db(0x26, 0x8A, 0x15).D32(0x7FF);
                a.L("R7").Db(0x26, 0x8A, 0x15).D32(0x800).Db(0x01, 0xD3);
                a.Db(0x26, 0x8B, 0x15).D32(0xFFFC).Db(0x01, 0xD3, 0x26, 0x8B, 0x15).D32(0x10000).Db(0x01, 0xD3);
                a.Loop(tB3);
                a.Db(0xB8).D32(0x10).Db(0x8E, 0xC0);
                a.Db(0xB8).D32(0x48).Db(0x8E, 0xD0).Db(0xBC).D32(0x80000).Db(0xB9).D32(2500);
                uint tC = a.Here;
                a.Db(0x51, 0x5A, 0x01, 0xD3, 0x60, 0x61);
                a.Db(0xBD).D32(0xFF7FC).Db(0x8B, 0x55, 0x00, 0x01, 0xD3);
                a.Rec("R8").Db(0x8B, 0x55, 0x01);
                a.L("R8").Rec("R9").Db(0xBD).D32(0xFF7FE).Db(0xC9);
                a.L("R9").Db(0xBD).D32(0xFF7FC).Db(0x89, 0xE2, 0xC9, 0x01, 0xEB, 0x89, 0xD4, 0x31, 0xED);
                a.Rec("R10").Db(0xBD).D32(0xFF7F0).Db(0x66, 0x8B, 0x55, 0x0F);
                a.L("R10").Db(0x31, 0xED);
                a.Loop(tC);
                a.Db(0xB8).D32(0x10).Db(0x8E, 0xD0).Db(0xBC).D32(MtStack);
                uint rel = a["M"] - (a.P.Org + (uint)jpos + 4);
                a.P.B[jpos] = (byte)rel; a.P.B[jpos + 1] = (byte)(rel >> 8); a.P.B[jpos + 2] = (byte)(rel >> 16); a.P.B[jpos + 3] = (byte)(rel >> 24);
            }, (img, a) =>
            {
                RvGate(img, 13, a["Hrec"], 0x8E); RvGate(img, 12, a["Hrec"], 0x8E); RvGate(img, 14, a["Hpf"], 0x8E);
                for (uint i = 0x2F0000; i < 0x300000; i += 4) RvW32(img, i, 0x9E3779B9u * i + 77);
                for (uint i = 0x27F000; i < 0x280000; i += 4) RvW32(img, i, 0x51ED270Bu * i + 5);
            });

        // G2. as G, the helper's store changes OPCODES of the running block (immediates can be "live": read from RAM by the compiled
        //     code; opcodes cannot): MOV [X], DS and PUSH DS write 10 00 = adc [eax], al over two NOPs that follow in the same block
        foreach (bool pg in new[] { true, false })
            T2("smc-helper-op", pg, a =>
            {
                a.Db(0xB8).D32(MtData + 0x301).Db(0xB9).D32(2500);
                uint t1 = a.Here;
                a.Db(0x8C, 0x1D).Abs("H1", 0);                                 // mov [H1], ds
                a.L("H1").Db(0x90, 0x90, 0x03, 0x18);                          // H1: nop; nop; add ebx, [eax]
                a.Db(0x66, 0xC7, 0x05).Abs("H1", 0).Db(0x90, 0x90);            // mov word [H1], 9090h
                a.Loop(t1);
                a.Db(0xB9).D32(2500);
                uint t3 = a.Here;
                a.Db(0x89, 0xE2, 0xBC).Abs("H3", 4).Db(0x1E, 0x89, 0xD4);      // mov edx, esp; mov esp, H3 + 4; push ds; mov esp, edx
                a.L("H3").Db(0x90, 0x90, 0x03, 0x18);
                a.Db(0x66, 0xC7, 0x05).Abs("H3", 0).Db(0x90, 0x90);
                a.Loop(t3);
            });

        // H. every native store form after the guest cleared the page's dirty bit without a flush (the review's finding; the two
        //    tests above have MOV and PUSH): ADD [m], r; MOV [m], r8 / r16; PUSHA; PUSH r16; PUSH imm; the helper store MOV [m], Sreg;
        //    and a LOAD, which must not set the bit. Planted error 18.
        T2("dirty-forms", true, a =>
        {
            uint pte = MtPt + 4 * (MtData >> 12), spte = MtPt + 4 * ((MtStack - 4) >> 12);
            void Clr(uint at) => a.Db(0x83, 0x25).D32(at).Db(0xBF);            // and dword [pte], ~40h
            a.Db(0xB9).D32(3000);
            uint top = a.Here;
            a.Db(0x89, 0x0D).D32(MtData + 0x40); Clr(pte);                     // mov [data + 40h], ecx
            a.Db(0x01, 0x0D).D32(MtData + 0x48); Clr(pte);                     // add [data + 48h], ecx
            a.Db(0x88, 0x0D).D32(MtData + 0x4C); Clr(pte);                     // mov [data + 4Ch], cl
            a.Db(0x66, 0x89, 0x0D).D32(MtData + 0x50); Clr(pte);               // mov [data + 50h], cx
            a.Db(0x8C, 0x1D).D32(MtData + 0x44); Clr(pte);                     // mov [data + 44h], ds   (helper)
            a.Db(0x8B, 0x15).D32(MtData + 0x48).Db(0x01, 0xD3);                // mov edx, [data + 48h]; add ebx, edx   (a load: the bit stays clear)
            a.Db(0x8B, 0x15).D32(pte).Db(0x01, 0xD3);                          // mov edx, [pte]; add ebx, edx          (the guest sees the bit)
            a.Db(0x51, 0x5A); Clr(spte);                                       // push ecx; pop edx
            a.Db(0x60, 0x83, 0xC4, 0x20); Clr(spte);                           // pushad; add esp, 32
            a.Db(0x66, 0x51, 0x83, 0xC4, 0x02); Clr(spte);                     // push cx; add esp, 2
            a.Db(0x68).D32(0x12345678).Db(0x83, 0xC4, 0x04);                   // push 12345678h; add esp, 4
            a.Db(0x8B, 0x15).D32(spte).Db(0x01, 0xD3); Clr(spte);              // mov edx, [stack pte]; add ebx, edx
            a.Loop(top);
        }, null, d => !memNative || !pted || d.Itp(DK_MOVEG, X64Why.MemSlow) >= 8000 && d.Itp(DK_PUSH, X64Why.MemSlow) >= 8000 && d.Itp(DK_STKOP, X64Why.MemSlow) >= 2500 ? null
            : $"stopped by the dirty-bit test: MOV stores {d.Itp(DK_MOVEG, X64Why.MemSlow)} (want 8000), PUSH {d.Itp(DK_PUSH, X64Why.MemSlow)} (want 8000), PUSHA {d.Itp(DK_STKOP, X64Why.MemSlow)} (want 2500)");

        // I. the stack forms change OPCODES of the running block (an immediate can be read live from RAM by compiled code, an opcode
        //    cannot): PUSH r32 / PUSH r16 / PUSHA write "inc ebx; inc ebx" or "inc ebx; dec ebx" over code that follows in the same
        //    block; the variant changes every 64 rounds, so the block is valid when it is entered. Planted error 8.
        foreach (bool pg in new[] { true, false })
            T2("smc-push-op", pg, a =>
            {
                void Variant() => a.Db(0x89, 0xC8, 0xC1, 0xE8, 0x06, 0x83, 0xE0, 0x01, 0xC1, 0xE0, 0x0B, 0x35).D32(0x90904343);   // mov eax, ecx; shr eax, 6; and eax, 1; shl eax, 11; xor eax, 90904343h
                a.Db(0xB9).D32(4000);
                uint t1 = a.Here;
                Variant();
                a.Db(0x89, 0xE2, 0xBC).Abs("Q1", 4).Db(0x50, 0x89, 0xD4);      // mov edx, esp; mov esp, Q1 + 4; push eax; mov esp, edx
                a.L("Q1").Db(0x43, 0x43, 0x90, 0x90);                          // Q1: inc ebx; inc ebx / dec ebx; nop; nop
                a.Loop(t1);
                a.Db(0xB9).D32(4000);
                uint t2 = a.Here;
                Variant();
                a.Db(0x89, 0xE2, 0xBC).Abs("Q2", 2).Db(0x66, 0x50, 0x89, 0xD4);   // mov edx, esp; mov esp, Q2 + 2; push ax; mov esp, edx
                a.L("Q2").Db(0x43, 0x43);
                a.Loop(t2);
                a.Db(0xB9).D32(4000);
                uint t3 = a.Here;
                a.Db(0x50, 0x58);                                              // push eax; pop eax   (SS becomes one of the region's segments)
                Variant();
                a.Db(0x89, 0xC7, 0xBE).D32(0x90901AEB).Db(0x89, 0xE2);         // mov edi, eax; mov esi, 90901AEBh; mov edx, esp
                a.Db(0xBC).Abs("Q3", 32).Db(0x60, 0x89, 0xD4);                 // mov esp, Q3 + 32; pushad; mov esp, edx
                a.L("Q3").Db(0x43, 0x43, 0x90, 0x90, 0xEB, 0x1A, 0x90, 0x90);  // Q3: the EDI slot (the variant), the ESI slot (jmp Q3 + 32)
                for (int i = 0; i < 24; i++) a.Db(0);
                a.Loop(t3);
            }, null, d => !memNative || d.Itp(DK_PUSH, X64Why.CodeLine) + (cpg && pg ? d.Itp(DK_PUSH, X64Why.MemSlow) : 0) >= 4 && d.Itp(DK_STKOP, X64Why.CodeLine) + (cpg && pg ? d.Itp(DK_STKOP, X64Why.MemSlow) : 0) >= 2 ? null
                : $"stopped by the code-line guard: PUSH {d.Itp(DK_PUSH, X64Why.CodeLine)} (want 4), PUSHA {d.Itp(DK_STKOP, X64Why.CodeLine)} (want 2); MemSlow {d.Itp(DK_PUSH, X64Why.MemSlow)} / {d.Itp(DK_STKOP, X64Why.MemSlow)}");

        // J. PUSHA / POPA in a region with no other stack use: the front-end does not list SS for DK_STKOP (InsSegs), so SS is not
        //    specialised there and the two are a COUNTED exit (MemShape, with a per-reason count), never a silent one; native once
        //    lane L2 lists SS (REQUEST) or with live segments. Either way equal.
        foreach (bool pg in new[] { true, false })
            T2("pusha-alone", pg, a =>
            {
                a.Db(0xB9).D32(3000).Db(0xB8).D32(0x1111);
                uint top = a.Here;
                a.Db(0x01, 0xC8, 0x60, 0x31, 0xC0, 0x31, 0xD2, 0x61, 0x01, 0xC3);   // add eax, ecx; pushad; xor eax, eax; xor edx, edx; popad; add ebx, eax
                a.Db(0x66, 0x60, 0x31, 0xC0, 0x66, 0x61, 0x01, 0xC3);          // pusha (16-bit); xor eax, eax; popa; add ebx, eax
                a.Loop(top);
            }, null, d =>
            {
                long nat = d.Nat(DK_STKOP), shape = d.Itp(DK_STKOP, X64Why.MemShape), slow = d.Itp(DK_STKOP, X64Why.MemSlow);
                Console.WriteLine($"       pusha-alone: PUSHA / POPA native {nat}, counted exits MemShape {shape} (compile-time refusals for SS / no specialisation: {d.SiteSs}), MemSlow {slow}");
                if (Environment.GetEnvironmentVariable("X86_X64GUARD") == "force") return null;
                if (nat + shape + slow < 11000) return $"PUSHA / POPA: native {nat} + counted {shape + slow} is less than the 11000 the compiled loop should run";
                return shape > 0 && d.SiteSs == 0 ? "PUSHA / POPA were refused for the segment, but the per-reason count did not move" : null;
            });

        // K. a bus with device memory at A0000-BFFFF (paging off: the device-window test, planted error 6; paging on: device pages
        //    get no tag): loads, stores and the stack inside the window, accesses that cross into and out of it, RAM on both sides
        foreach (bool pg in new[] { true, false })
            T2("io-window", pg, a =>
            {
                a.Db(0xB9).D32(3000);
                uint top = a.Here;
                a.Db(0xA1).D32(0xA0100).Db(0x01, 0xC3);                        // mov eax, [A0100h]; add ebx, eax    (device)
                a.Db(0x89, 0x0D).D32(0xA0200);                                 // mov [A0200h], ecx                  (device)
                a.Db(0xA1).D32(0xBFFFC).Db(0x01, 0xC3);                        // mov eax, [BFFFCh]; add ebx, eax    (the last device dword)
                a.Db(0xA1).D32(0x9FFFE).Db(0x01, 0xC3);                        // mov eax, [9FFFEh]                  (crosses into the window)
                a.Db(0xA1).D32(0xBFFFE).Db(0x01, 0xC3);                        // mov eax, [BFFFEh]                  (crosses out of it)
                a.Db(0x89, 0x0D).D32(0x9FFFD);                                 // mov [9FFFDh], ecx                  (crosses in)
                a.Db(0x89, 0x0D).D32(0x9FFF8).Db(0xA1).D32(0x9FFFC).Db(0x01, 0xC3);   // mov [9FFF8h], ecx; mov eax, [9FFFCh]   (RAM below)
                a.Db(0x89, 0x0D).D32(0xC0000).Db(0xA1).D32(0xC0000).Db(0x01, 0xC3);   // mov [C0000h], ecx; mov eax, [C0000h]   (RAM above)
                a.Db(0x00, 0x0D).D32(0xB8000);                                 // add [B8000h], cl                   (device, read and write)
                a.Db(0x89, 0xE2, 0xBC).D32(0xA0810);                           // mov edx, esp; mov esp, A0810h
                a.Db(0x51, 0x58, 0x01, 0xC3);                                  // push ecx; pop eax; add ebx, eax    (the stack in device memory)
                a.Db(0x66, 0x51, 0x66, 0x58, 0x01, 0xC3);                      // push cx; pop ax; add ebx, eax
                a.Db(0x60, 0x55, 0x89, 0xE5, 0xC9);                            // pushad; push ebp; mov ebp, esp; leave
                a.Db(0xBC).D32(0xA0002).Db(0x51);                              // mov esp, A0002h; push ecx          (crosses the window's start)
                a.Db(0x89, 0xD4);                                              // mov esp, edx
                a.Loop(top);
            }, (img, a) => { for (uint i = 0xA0000; i < 0xC0000; i += 4) RvW32(img, i, 0x3C6EF372u * i + 0x51); }, d => !memNative || d.Itp(DK_MOVGE, X64Why.MemSlow) >= 8000 && d.Itp(DK_MOVEG, X64Why.MemSlow) >= 5000 && d.Itp(DK_PUSH, X64Why.MemSlow) >= 8000 && d.Nat(DK_MOVGE) >= 5000 ? null
                : $"stopped by the device / tag test: loads {d.Itp(DK_MOVGE, X64Why.MemSlow)} (want 8000), stores {d.Itp(DK_MOVEG, X64Why.MemSlow)} (want 5000), PUSH {d.Itp(DK_PUSH, X64Why.MemSlow)} (want 8000); native loads {d.Nat(DK_MOVGE)} (want 5000)", io: true);

        // ================================================================================================ PART 4 (lane CPG200)
        // X86_M7CPG=1 / 2 (I386.cs M7Cpg2, X64Backend.Mem.cs MemAtCore / CpgCold). W1..W11 are lane WTAG200's programs (x64-WTAG200
        // 8b4d1d47, taken by hand, renamed cpg-*); C1..C4 are new: the guards of the =2 miss stub on pages that HOLD code. Every test is
        // equal on both arms with the switch off too; with X86_M7CPG=2,count a test also says what it must have reached (hits = write-tag
        // hits, "stayed native" = stores to a writable code page that the stub finished). Planted errors X86_M7CPGMUT: reports/CPG200.md.
        bool wtc = (X64Backend.Cpg2On && X64Backend.CpgCount || X64Backend.LineCount) && memNative && !X64Backend.RunsOn;
        void T4(string name, Action<RvA> body, Action<byte[], RvA>? patch = null, Func<MtCounts, string?>? expect = null, long saveAt = 0, long loadAt = 0)
        {
            if (only != null && !name.Contains(only)) return;
            foreach (int fine in new[] { 0, 9 }) { if (!MtMine()) continue; ran++; fails += RvOne(name, true, fine, body, patch, expect, false, verbose, saveAt, loadAt); }
        }
        void CallAbs(RvA a, uint target) { a.Db(0xE8); a.D32(target - (a.Here + 4)); }

        // W1. code is installed on a page while the page's write tag is set (F lies on the data page 48h and is first called after
        //     1000 stores to that page); then stores change F's immediate, and stores elsewhere on the page go on: planted errors 33, 34, 39
        T4("cpg-install", a =>
        {
            a.Db(0xB9).D32(3000);
            uint top = a.Here;
            a.Db(0x89, 0x0D).D32(0x48010);                                     // mov [48010h], ecx
            a.Db(0x8B, 0x15).D32(0x48010).Db(0x01, 0xD3);                      // mov edx, [48010h]; add ebx, edx
            a.Db(0x81, 0xF9).D32(2000).Db(0x77, 13);                           // cmp ecx, 2000; ja skip
            CallAbs(a, 0x48800); a.Db(0x01, 0xC3);                             // call F; add ebx, eax
            a.Db(0x89, 0x0D).D32(0x48801);                                     // mov [F + 1], ecx
            a.Loop(top);                                                       // skip:
        }, (img, a) => { img[0x48800] = 0xB8; RvW32(img, 0x48801, 0x11111111); img[0x48805] = 0xC3; },
        d => !memNative || d.Itp(DK_MOVEG, X64Why.CodeLine) + (cpg ? d.Itp(DK_MOVEG, X64Why.MemSlow) : 0) >= 1500 && (!wtc || d.WtHit >= 900 && d.WtNat >= 1500) ? null
            : $"stores stopped by the code-line guard {d.Itp(DK_MOVEG, X64Why.CodeLine)} (want 1500); write tag hits {d.WtHit} (want 900), misses that stayed native {d.WtNat} (want 1500)");

        // W2. the code itself is written by stores that hit the tag (page 49h has no code until F is called), then written again
        //     while it is compiled: planted errors 33, 34
        T4("cpg-written", a =>
        {
            a.Db(0xB9).D32(3000);
            uint top = a.Here;
            a.Db(0xC6, 0x05).D32(0x49800).Db(0xB8);                            // mov byte [49800h], B8h      (mov eax, imm32)
            a.Db(0x89, 0x0D).D32(0x49801);                                     // mov [49801h], ecx
            a.Db(0xC6, 0x05).D32(0x49805).Db(0xC3);                            // mov byte [49805h], C3h      (ret)
            a.Db(0x89, 0x0D).D32(0x49010);                                     // mov [49010h], ecx           (the same page, another line)
            a.Db(0x81, 0xF9).D32(2500).Db(0x77, 7);                            // cmp ecx, 2500; ja skip
            CallAbs(a, 0x49800); a.Db(0x01, 0xC3);                             // call 49800h; add ebx, eax
            a.Loop(top);
        }, null,
        d => !memNative || d.Itp(DK_MOVEG, X64Why.CodeLine) + d.Itp(DK_MOVEI, X64Why.CodeLine) + (cpg ? d.Itp(DK_MOVEG, X64Why.MemSlow) + d.Itp(DK_MOVEI, X64Why.MemSlow) : 0) >= 2000 && (!wtc || d.WtHit >= 1200) ? null
            : $"stores stopped by the code-line guard {d.Itp(DK_MOVEG, X64Why.CodeLine) + d.Itp(DK_MOVEI, X64Why.CodeLine)} (want 2000); write tag hits {d.WtHit} (want 1200)");

        // W3. two linear pages (4Ah, 4Bh) on one frame (4Ch): the code runs through 4Ah, the stores that change it go through 4Bh:
        //     planted errors 41, 33
        T4("cpg-alias", a =>
        {
            a.Db(0xB9).D32(3000);
            uint top = a.Here;
            a.Db(0x89, 0x0D).D32(0x4A010);                                     // mov [4A010h], ecx
            a.Db(0x89, 0x0D).D32(0x4B020);                                     // mov [4B020h], ecx
            a.Db(0x81, 0xF9).D32(2500).Db(0x77, 13);                           // cmp ecx, 2500; ja skip
            CallAbs(a, 0x4A800); a.Db(0x01, 0xC3);                             // call F (through 4Ah); add ebx, eax
            a.Db(0x89, 0x0D).D32(0x4B801);                                     // mov [F + 1 through 4Bh], ecx
            a.Db(0x8B, 0x15).D32(0x4A020).Db(0x01, 0xD3);                      // skip: mov edx, [4A020h]; add ebx, edx
            a.Loop(top);
        }, (img, a) =>
        {
            RvW32(img, MtPt + 4 * 0x4A, 0x4C000 | 0x67); RvW32(img, MtPt + 4 * 0x4B, 0x4C000 | 0x67);
            img[0x4C800] = 0xB8; RvW32(img, 0x4C801, 0x22222222); img[0x4C805] = 0xC3;
        }, d => !memNative || d.Itp(DK_MOVEG, X64Why.CodeLine) + (cpg ? d.Itp(DK_MOVEG, X64Why.MemSlow) : 0) >= 2000 && (!wtc || d.WtHit >= 800) ? null
            : $"stores stopped by the code-line guard {d.Itp(DK_MOVEG, X64Why.CodeLine)} (want 2000); write tag hits {d.WtHit} (want 800)");

        // W4. ring change: ring 0 stores to a supervisor-only page and (WP = 0) to a read-only page set the supervisor's tags; ring 3
        //     must still fault on both, also after it READ the read-only page (whose PTE has the dirty bit set): planted errors 36, 35
        T4("cpg-ring", a =>
        {
            a.Db(0x0F, 0x01, 0x15).D32(RvGdtr).Db(0x0F, 0x01, 0x1D).D32(RvIdtr);    // lgdt; lidt
            a.Db(0xB8).D32(0x30).Db(0x0F, 0x00, 0xD8);                         // mov eax, 30h; ltr ax
            a.Db(0x6A, 0x2B, 0x68).D32(RvUStack).Db(0x6A, 0x02, 0x6A, 0x23, 0x68).Abs("U").Db(0xCF);   // push 2Bh; push ustack; push 2; push 23h; push U; iretd
            RvHandlers(a);
            a.L("H31").Db(0x89, 0x0D).D32(0x64020);                            // mov [64020h], ecx      (ring 0 may)
            a.Db(0x89, 0x0D).D32(0x65020);                                     // mov [65020h], ecx      (ring 0 may: WP = 0)
            a.Db(0x03, 0x1D).D32(0x64020).Db(0xCF);                            // add ebx, [64020h]; iretd
            a.L("U").Db(0xB8).D32(0x2B).Db(0x8E, 0xD8, 0x8E, 0xC0);            // mov eax, 2Bh; mov ds, ax; mov es, ax
            a.Db(0xB9).D32(2000);
            uint top = a.Here;
            a.Db(0xCD, 0x31);                                                  // int 31h
            a.Rec("Ra").Db(0x89, 0x0D).D32(0x64030);                           // mov [64030h], ecx      (supervisor only: #PF)
            a.L("Ra").Db(0x8B, 0x15).D32(0x65010).Db(0x01, 0xD3);              // mov edx, [65010h]; add ebx, edx   (read only: a load may)
            a.Rec("Rb").Db(0x89, 0x0D).D32(0x65030);                           // mov [65030h], ecx      (read only: #PF)
            a.L("Rb").Db(0x89, 0x0D).D32(MtData + 0x200);                      // mov [data + 200h], ecx
            a.Db(0x03, 0x1D).D32(MtData + 0x200);                              // add ebx, [data + 200h]
            a.Loop(top);
            a.Db(0xCD, 0x30);
            a.L("H30");
        }, (img, a) =>
        {
            RvGate(img, 14, a["Hrec"], 0x8E); RvGate(img, 13, a["Hrec"], 0x8E); RvGate(img, 12, a["Hrec"], 0x8E); RvGate(img, 0x30, a["H30"], 0xEE); RvGate(img, 0x31, a["H31"], 0xEE);
            RvW32(img, MtPt + 4 * 0x64, 0x64000 | 0x63); RvW32(img, MtPt + 4 * 0x65, 0x65000 | 0x65);
        }, d => !memNative || d.Itp(DK_MOVEG, X64Why.MemSlow) >= 3500 && (!wtc || d.WtHit >= 1500) ? null
            : $"stores sent to the interpreter by the tag tests {d.Itp(DK_MOVEG, X64Why.MemSlow)} (want 3500: the two that fault); write tag hits {d.WtHit} (want 1500)");

        // W5. INVLPG under a set tag: page 4Eh moves between two frames, the store after the INVLPG must go to the new one: planted error 31
        T4("cpg-invlpg", a =>
        {
            a.Db(0xB9).D32(3000);
            uint top = a.Here;
            a.Db(0x89, 0x0D).D32(0x4E010);                                     // mov [4E010h], ecx
            a.Db(0x89, 0xC8, 0x83, 0xE0, 0x01, 0xC1, 0xE0, 0x0C, 0x05).D32(0x54067);   // mov eax, ecx; and eax, 1; shl eax, 12; add eax, 54067h
            a.Db(0xA3).D32(MtPt + 4 * 0x4E);                                   // mov [pte 4Eh], eax
            a.Db(0x0F, 0x01, 0x3D).D32(0x4E000);                               // invlpg [4E000h]
            a.Db(0x89, 0x0D).D32(0x4E020);                                     // mov [4E020h], ecx
            a.Db(0x8B, 0x15).D32(0x54020).Db(0x01, 0xD3, 0x8B, 0x15).D32(0x55020).Db(0x01, 0xD3);   // add ebx, [54020h] and [55020h] (the frames)
            a.Db(0x8B, 0x15).D32(0x54010).Db(0x01, 0xD3, 0x8B, 0x15).D32(0x55010).Db(0x01, 0xD3);
            a.Loop(top);
        }, (img, a) => RvW32(img, MtPt + 4 * 0x4E, 0x54000 | 0x67),
        d => !memNative || d.Itp(DK_MOVEG, X64Why.MemSlow) >= 2500 && (!wtc || d.WtHit >= 2500) ? null
            : $"stores after the INVLPG sent to the interpreter {d.Itp(DK_MOVEG, X64Why.MemSlow)} (want 2500); write tag hits {d.WtHit} (want 2500)");

        // W6. the same with a reload of CR3: planted error 32
        T4("cpg-cr3", a =>
        {
            a.Db(0xB9).D32(3000);
            uint top = a.Here;
            a.Db(0x89, 0x0D).D32(0x4E010);                                     // mov [4E010h], ecx
            a.Db(0x89, 0xC8, 0x83, 0xE0, 0x01, 0xC1, 0xE0, 0x0C, 0x05).D32(0x54067);   // mov eax, ecx; and eax, 1; shl eax, 12; add eax, 54067h
            a.Db(0xA3).D32(MtPt + 4 * 0x4E);                                   // mov [pte 4Eh], eax
            a.Db(0x0F, 0x20, 0xD8, 0x0F, 0x22, 0xD8);                          // mov eax, cr3; mov cr3, eax
            a.Db(0x89, 0x0D).D32(0x4E020);                                     // mov [4E020h], ecx
            a.Db(0x8B, 0x15).D32(0x54020).Db(0x01, 0xD3, 0x8B, 0x15).D32(0x55020).Db(0x01, 0xD3);
            a.Db(0x8B, 0x15).D32(0x54010).Db(0x01, 0xD3, 0x8B, 0x15).D32(0x55010).Db(0x01, 0xD3);
            a.Loop(top);
        }, (img, a) => RvW32(img, MtPt + 4 * 0x4E, 0x54000 | 0x67),
        d => !memNative || d.Itp(DK_MOVEG, X64Why.MemSlow) >= 2500 && (!wtc || d.WtHit >= 2500) ? null
            : $"stores after the CR3 load sent to the interpreter {d.Itp(DK_MOVEG, X64Why.MemSlow)} (want 2500); write tag hits {d.WtHit} (want 2500)");

        // W7. paging off and on again: the tag of page 4Eh is set, paging goes off (the same address is then frame 4Eh itself), the
        //     PTE changes, paging comes back: planted error 32
        T4("cpg-pgoff", a =>
        {
            a.Db(0xB9).D32(3000);
            uint top = a.Here;
            a.Db(0x89, 0x0D).D32(0x4E010);                                     // mov [4E010h], ecx                 (paging on)
            a.Db(0x0F, 0x20, 0xC0, 0x25).D32(0x7FFFFFFF).Db(0x0F, 0x22, 0xC0); // mov eax, cr0; and eax, 7FFFFFFFh; mov cr0, eax
            a.Db(0x89, 0x0D).D32(0x4E030);                                     // mov [4E030h], ecx                 (paging off: frame 4Eh)
            a.Db(0x89, 0xC8, 0x83, 0xE0, 0x01, 0xC1, 0xE0, 0x0C, 0x05).D32(0x54067);
            a.Db(0xA3).D32(MtPt + 4 * 0x4E);                                   // mov [pte 4Eh], eax
            a.Db(0x0F, 0x20, 0xC0, 0x0D).D32(0x80000000).Db(0x0F, 0x22, 0xC0); // mov eax, cr0; or eax, 80000000h; mov cr0, eax
            a.Db(0x89, 0x0D).D32(0x4E020);                                     // mov [4E020h], ecx                 (paging on: the new frame)
            a.Db(0x8B, 0x15).D32(0x54020).Db(0x01, 0xD3, 0x8B, 0x15).D32(0x55020).Db(0x01, 0xD3);
            a.Db(0x8B, 0x15).D32(0x54010).Db(0x01, 0xD3, 0x8B, 0x15).D32(0x55010).Db(0x01, 0xD3);
            a.Loop(top);
        }, (img, a) => RvW32(img, MtPt + 4 * 0x4E, 0x54000 | 0x67),
        d => !memNative || d.Itp(DK_MOVEG, X64Why.MemSlow) >= 1000 && (!wtc || d.WtHit >= 1000) ? null : $"stores after paging came back sent to the interpreter {d.Itp(DK_MOVEG, X64Why.MemSlow)} (want 1000; 1448 seen: the rest is interpreted with its CR0 neighbours); write tag hits {d.WtHit} (want 1000)");

        // W8. a split store: pages 56h and 57h lie on frames that are not neighbours, both tags are set, and a store crosses from one
        //     to the other (4 bytes and 2 bytes): planted error 38
        T4("cpg-split", a =>
        {
            a.Db(0xB9).D32(3000);
            uint top = a.Here;
            a.Db(0x89, 0x0D).D32(0x56010).Db(0x89, 0x0D).D32(0x57010);         // mov [56010h], ecx; mov [57010h], ecx
            a.Db(0x89, 0x0D).D32(0x56FFE);                                     // mov [56FFEh], ecx                 (split)
            a.Db(0x66, 0x89, 0x0D).D32(0x56FFF - 8);                           // mov [56FF7h], cx                  (not split)
            a.Db(0x8B, 0x15).D32(0x56FFC).Db(0x01, 0xD3, 0x8B, 0x15).D32(0x57000).Db(0x01, 0xD3);
            a.Db(0xF7, 0xD1, 0x66, 0x89, 0x0D).D32(0x56FFF).Db(0xF7, 0xD1);    // not ecx; mov [56FFFh], cx; not ecx  (split)
            a.Db(0x8B, 0x15).D32(0x58FFC).Db(0x01, 0xD3, 0x8B, 0x15).D32(0x59000).Db(0x01, 0xD3, 0x8B, 0x15).D32(0x5A000).Db(0x01, 0xD3);   // the frames
            a.Loop(top);
        }, (img, a) => { RvW32(img, MtPt + 4 * 0x56, 0x58000 | 0x67); RvW32(img, MtPt + 4 * 0x57, 0x5A000 | 0x67); },
        d => !memNative || d.Itp(DK_MOVEG, X64Why.MemSlow) >= 5500 && (!wtc || d.WtHit >= 8000) ? null
            : $"split stores sent to the interpreter {d.Itp(DK_MOVEG, X64Why.MemSlow)} (want 5500); write tag hits {d.WtHit} (want 8000)");

        // W9. the 64 KB-and-up half: ES is expand-down (valid from 800h up), a store below its limit must fault although page 0 has a
        //     tag in the all-pages half (set through DS): planted error 40
        T4("cpg-lowpage", a =>
        {
            a.Db(0x0F, 0x01, 0x15).D32(RvGdtr).Db(0x0F, 0x01, 0x1D).D32(RvIdtr);
            a.Db(0xE9).D32(0); int jpos = a.P.B.Count - 4;                     // jmp M
            RvHandlers(a);
            a.L("M").Db(0xB8).D32(0x58).Db(0x8E, 0xC0).Db(0xB9).D32(3000);     // mov eax, 58h; mov es, ax; mov ecx, 3000
            uint top = a.Here;
            a.Db(0x89, 0x0D).D32(0x400);                                       // mov [400h], ecx                   (DS: page 0)
            a.Rec("R1").Db(0x26, 0x89, 0x0D).D32(0x404);                       // mov es:[404h], ecx                (#GP: below the limit)
            a.L("R1").Db(0x26, 0x89, 0x0D).D32(0x900);                         // mov es:[900h], ecx                (valid, under 64 KB)
            a.Db(0x26, 0x89, 0x0D).D32(0x30300);                               // mov es:[30300h], ecx              (valid, tagged)
            a.Db(0x8B, 0x15).D32(0x404).Db(0x01, 0xD3, 0x8B, 0x15).D32(0x900).Db(0x01, 0xD3);
            a.Loop(top);
            a.Db(0xB8).D32(0x10).Db(0x8E, 0xC0);
            uint rel = a["M"] - (a.P.Org + (uint)jpos + 4);
            a.P.B[jpos] = (byte)rel; a.P.B[jpos + 1] = (byte)(rel >> 8); a.P.B[jpos + 2] = (byte)(rel >> 16); a.P.B[jpos + 3] = (byte)(rel >> 24);
        }, (img, a) => { RvGate(img, 13, a["Hrec"], 0x8E); RvGate(img, 12, a["Hrec"], 0x8E); RvGate(img, 14, a["Hpf"], 0x8E); },
        d => !memNative || live || d.Itp(DK_MOVEG, X64Why.MemSlow) >= 5000 && (!wtc || d.WtHit >= 5000) ? null   // (a live ES has its own limit test and uses the all-pages half)
            : $"stores under 64 KB through ES sent to the interpreter {d.Itp(DK_MOVEG, X64Why.MemSlow)} (want 5000); write tag hits {d.WtHit} (want 5000)");

        // W10. 16-bit code (a code segment with base 10000h, limit FFFFh): stores with 32-bit and 16-bit addressing, a 16-bit
        //      function on page 1Ch that is installed while the page's tag is set and then changed: planted error 33 in 16-bit code
        T4("cpg-code16", a =>
        {
            a.Db(0x0F, 0x01, 0x15).D32(RvGdtr);                                // lgdt
            a.Db(0xEA).Abs("L16", -0x10000).Db(0x60, 0x00);                    // jmp far 60h : L16
            a.L("L16").Db(0x66, 0xB9).D32(3000);                               // mov ecx, 3000
            uint top = a.Here;
            a.Db(0x67, 0x66, 0x89, 0x0D).D32(0x1C010);                         // mov [1C010h], ecx
            a.Db(0xBE, 0x00, 0x90, 0x89, 0x0C);                                // mov si, 9000h; mov [si], cx
            a.Db(0x67, 0x66, 0x03, 0x1D).D32(0x1C010);                         // add ebx, [1C010h]
            a.Db(0x66, 0x81, 0xF9).D32(2500).Db(0x77, 12);                     // cmp ecx, 2500; ja skip
            a.Db(0xE8); { uint nx = a.Here + 2 - 0x10000; uint r16 = (0xC800 - nx) & 0xFFFF; a.Db((int)(r16 & 0xFF), (int)(r16 >> 8)); }   // call F16
            a.Db(0x01, 0xC3);                                                  // add bx, ax
            a.Db(0x67, 0x89, 0x0D).D32(0x1C801);                               // mov [F16 + 1], cx
            a.Db(0x66, 0x83, 0xE9, 0x01, 0x0F, 0x85); { uint nx = a.Here + 2; uint r16 = (top - nx) & 0xFFFF; a.Db((int)(r16 & 0xFF), (int)(r16 >> 8)); }   // skip: sub ecx, 1; jnz top
            a.Db(0x66, 0xEA).Abs("E32").Db(0x08, 0x00);                        // jmp far 08h : E32
            a.L("E32");
        }, (img, a) =>
        {
            byte[] cs16 = { 0xFF, 0xFF, 0x00, 0x00, 0x01, 0x9A, 0x00, 0x00 };  // 60 code, base 10000h, limit FFFFh, 16-bit
            cs16.CopyTo(img, RvGdt + 0x60); img[RvGdtr] = 0x67;
            img[0x1C800] = 0xB8; img[0x1C801] = 0x34; img[0x1C802] = 0x12; img[0x1C803] = 0xC3;   // F16: mov ax, 1234h; ret
        });

        // W11. save a state and load it back later: at the load page 4Eh has moved to another frame and its tag is set for that
        //      frame; after the load the stores must go to the frame of the loaded page table: planted error 32
        T4("cpg-state", a =>
        {
            a.Db(0xB9).D32(3000);
            uint top = a.Here;
            a.Db(0x89, 0x0D).D32(0x4E010);                                     // mov [4E010h], ecx
            a.Db(0x81, 0xF9).D32(1500).Db(0x75, 17);                           // cmp ecx, 1500; jne skip
            a.Db(0xC7, 0x05).D32(MtPt + 4 * 0x4E).D32(0x55067);                // mov dword [pte 4Eh], 55067h
            a.Db(0x0F, 0x01, 0x3D).D32(0x4E000);                               // invlpg [4E000h]
            a.Db(0x8B, 0x15).D32(0x54010).Db(0x01, 0xD3, 0x8B, 0x15).D32(0x55010).Db(0x01, 0xD3);   // skip: add ebx, [54010h] and [55010h]
            a.Loop(top);
        }, (img, a) => RvW32(img, MtPt + 4 * 0x4E, 0x54000 | 0x67),
        d => !wtc || d.WtHit >= 3000 ? null : $"write tag hits {d.WtHit} (want 3000)", saveAt: 6000, loadAt: 18000);

        // C1. as W4, but both pages HOLD code (G on the supervisor-only page 64h, run in ring 0; F on the read-only page 65h, run in
        //     ring 3 from iteration 1000 on) and ring 0 stores twice to each: the second store finds the marked tag (stays native), ring 3
        //     must still fault on both pages, also after a load from 65h and after F was installed: planted errors 35, 36, 43
        T4("cpg-ring-code", a =>
        {
            a.Db(0x0F, 0x01, 0x15).D32(RvGdtr).Db(0x0F, 0x01, 0x1D).D32(RvIdtr);    // lgdt; lidt
            a.Db(0xB8).D32(0x30).Db(0x0F, 0x00, 0xD8);                         // mov eax, 30h; ltr ax
            a.Db(0x6A, 0x2B, 0x68).D32(RvUStack).Db(0x6A, 0x02, 0x6A, 0x23, 0x68).Abs("U").Db(0xCF);   // push 2Bh; push ustack; push 2; push 23h; push U; iretd
            RvHandlers(a);
            a.L("H31").Db(0x89, 0x0D).D32(0x64020).Db(0x89, 0x0D).D32(0x64024);   // mov [64020h], ecx; mov [64024h], ecx   (ring 0 may)
            a.Db(0x89, 0x0D).D32(0x65020).Db(0x89, 0x0D).D32(0x65024);         // mov [65020h], ecx; mov [65024h], ecx   (ring 0 may: WP = 0)
            CallAbs(a, 0x64800); a.Db(0x01, 0xC3);                             // call G; add ebx, eax
            a.Db(0x03, 0x1D).D32(0x64020).Db(0xCF);                            // add ebx, [64020h]; iretd
            a.L("U").Db(0xB8).D32(0x2B).Db(0x8E, 0xD8, 0x8E, 0xC0);            // mov eax, 2Bh; mov ds, ax; mov es, ax
            a.Db(0xB9).D32(2000);
            uint top = a.Here;
            a.Db(0x8B, 0x15).D32(0x65014).Db(0x01, 0xD3);                      // mov edx, [65014h]; add ebx, edx   (a ring-3 READ translation of 65h, then ...)
            a.Db(0xCD, 0x31);                                                  // int 31h
            a.Rec("Rc").Db(0x89, 0x0D).D32(0x65034);                           // mov [65034h], ecx      (... the first native ring-3 store after the IRET: read only, #PF)
            a.L("Rc").Rec("Ra").Db(0x89, 0x0D).D32(0x64030);                   // mov [64030h], ecx      (supervisor only: #PF)
            a.L("Ra").Db(0x8B, 0x15).D32(0x65010).Db(0x01, 0xD3);              // mov edx, [65010h]; add ebx, edx   (read only: a load may)
            a.Rec("Rb").Db(0x89, 0x0D).D32(0x65030);                           // mov [65030h], ecx      (read only: #PF)
            a.L("Rb").Db(0x89, 0x0D).D32(MtData + 0x200);                      // mov [data + 200h], ecx
            a.Db(0x03, 0x1D).D32(MtData + 0x200);                              // add ebx, [data + 200h]
            a.Db(0x81, 0xF9).D32(1000).Db(0x77, 7);                            // cmp ecx, 1000; ja skip
            CallAbs(a, 0x65800); a.Db(0x01, 0xC3);                             // call F; add ebx, eax
            a.Db(0x8B, 0x15).D32(0x64024 + 0x1000).Db(0x01, 0xD3);             // skip: mov edx, [65024h]; add ebx, edx
            a.Loop(top);
            a.Db(0xCD, 0x30);
            a.L("H30");
        }, (img, a) =>
        {
            RvGate(img, 14, a["Hrec"], 0x8E); RvGate(img, 13, a["Hrec"], 0x8E); RvGate(img, 12, a["Hrec"], 0x8E); RvGate(img, 0x30, a["H30"], 0xEE); RvGate(img, 0x31, a["H31"], 0xEE);
            RvW32(img, MtPt + 4 * 0x64, 0x64000 | 0x63); RvW32(img, MtPt + 4 * 0x65, 0x65000 | 0x65);
            img[0x64800] = 0xB8; RvW32(img, 0x64801, 0x33333333); img[0x64805] = 0xC3;
            img[0x65800] = 0xB8; RvW32(img, 0x65801, 0x44444444); img[0x65805] = 0xC3;
        }, d => !memNative || d.Itp(DK_MOVEG, X64Why.MemSlow) >= 5000 && (!wtc || d.WtNat >= 1500 && d.CpSets >= 2000) ? null
            : $"stores sent to the interpreter by the tag tests {d.Itp(DK_MOVEG, X64Why.MemSlow)} (want 5000: the three that fault); stores to a writable code page that stayed native {d.WtNat} (want 1500), marked tags set {d.CpSets} (want 2000)");

        // C2. the dirty bit on a code page: page 4Fh holds F; a store to it (stays native through the stub), the guest clears the
        //     PTE's dirty bit without a flush, the next store must go to the interpreter, which sets the bit again: planted error 37
        T4("cpg-dirty-code", a =>
        {
            uint pte = MtPt + 4 * 0x4F;
            a.Db(0xB9).D32(3000);
            uint top = a.Here;
            CallAbs(a, 0x4F800); a.Db(0x01, 0xC3);                             // call F; add ebx, eax
            a.Db(0x89, 0x0D).D32(0x4F040);                                     // mov [4F040h], ecx
            a.Db(0x83, 0x25).D32(pte).Db(0xBF);                                // and dword [pte], ~40h
            a.Db(0x89, 0x0D).D32(0x4F044);                                     // mov [4F044h], ecx
            a.Db(0x8B, 0x15).D32(pte).Db(0x01, 0xD3);                          // mov edx, [pte]; add ebx, edx
            a.Db(0x8B, 0x15).D32(0x4F040).Db(0x01, 0xD3);                      // mov edx, [4F040h]; add ebx, edx
            a.Loop(top);
        }, (img, a) => { img[0x4F800] = 0xB8; RvW32(img, 0x4F801, 0x55555555); img[0x4F805] = 0xC3; },
        d => !memNative || !pted || d.Itp(DK_MOVEG, X64Why.MemSlow) >= 2500 && (!wtc || d.WtNat >= 2500) ? null
            : $"stores stopped by the dirty-bit test {d.Itp(DK_MOVEG, X64Why.MemSlow)} (want 2500); stores to the code page that stayed native {d.WtNat} (want 2500)");

        // C3. as W8, but the first page (56h, on frame 58h) holds code: a store that crosses into page 57h (frame 5Ah, not the
        //     neighbour) must not pass on the first page's marked tag: planted error 38
        T4("cpg-split-code", a =>
        {
            a.Db(0xB9).D32(3000);
            uint top = a.Here;
            a.Db(0x81, 0xF9).D32(2500).Db(0x77, 7);                            // cmp ecx, 2500; ja skip
            CallAbs(a, 0x56800); a.Db(0x01, 0xC3);                             // call F; add ebx, eax
            a.Db(0x89, 0x0D).D32(0x56010).Db(0x89, 0x0D).D32(0x57010);         // skip: mov [56010h], ecx; mov [57010h], ecx
            a.Db(0x89, 0x0D).D32(0x56FFE);                                     // mov [56FFEh], ecx                 (split)
            a.Db(0x66, 0x89, 0x0D).D32(0x56FFF - 8);                           // mov [56FF7h], cx                  (not split)
            a.Db(0x8B, 0x15).D32(0x56FFC).Db(0x01, 0xD3, 0x8B, 0x15).D32(0x57000).Db(0x01, 0xD3);
            a.Db(0xF7, 0xD1, 0x66, 0x89, 0x0D).D32(0x56FFF).Db(0xF7, 0xD1);    // not ecx; mov [56FFFh], cx; not ecx  (split)
            a.Db(0x8B, 0x15).D32(0x58FFC).Db(0x01, 0xD3, 0x8B, 0x15).D32(0x59000).Db(0x01, 0xD3, 0x8B, 0x15).D32(0x5A000).Db(0x01, 0xD3);   // the frames
            a.Loop(top);
        }, (img, a) => { RvW32(img, MtPt + 4 * 0x56, 0x58000 | 0x67); RvW32(img, MtPt + 4 * 0x57, 0x5A000 | 0x67); img[0x58800] = 0xB8; RvW32(img, 0x58801, 0x66666666); img[0x58805] = 0xC3; },
        d => !memNative || d.Itp(DK_MOVEG, X64Why.MemSlow) >= 5500 && (!wtc || d.WtNat >= 4000) ? null
            : $"split stores sent to the interpreter {d.Itp(DK_MOVEG, X64Why.MemSlow)} (want 5500); stores to the code page that stayed native {d.WtNat} (want 4000)");

        // C4. as W9, but page 0 holds code (F at 600h): its marked tag is in the all-pages half only (set through DS); a store
        //     through the expand-down ES below its limit must still fault: planted error 40
        T4("cpg-low-code", a =>
        {
            a.Db(0x0F, 0x01, 0x15).D32(RvGdtr).Db(0x0F, 0x01, 0x1D).D32(RvIdtr);
            a.Db(0xE9).D32(0); int jpos = a.P.B.Count - 4;                     // jmp M
            RvHandlers(a);
            a.L("M").Db(0xB8).D32(0x58).Db(0x8E, 0xC0).Db(0xB9).D32(3000);     // mov eax, 58h; mov es, ax; mov ecx, 3000
            uint top = a.Here;
            a.Db(0x81, 0xF9).D32(2500).Db(0x77, 7);                            // cmp ecx, 2500; ja skip
            CallAbs(a, 0x600); a.Db(0x01, 0xC3);                               // call F; add ebx, eax
            a.Db(0x89, 0x0D).D32(0x400);                                       // skip: mov [400h], ecx             (DS: page 0)
            a.Rec("R1").Db(0x26, 0x89, 0x0D).D32(0x404);                       // mov es:[404h], ecx                (#GP: below the limit)
            a.L("R1").Db(0x26, 0x89, 0x0D).D32(0x900);                         // mov es:[900h], ecx                (valid, under 64 KB)
            a.Db(0x26, 0x89, 0x0D).D32(0x30300);                               // mov es:[30300h], ecx              (valid, tagged)
            a.Db(0x8B, 0x15).D32(0x404).Db(0x01, 0xD3, 0x8B, 0x15).D32(0x900).Db(0x01, 0xD3);
            a.Loop(top);
            a.Db(0xB8).D32(0x10).Db(0x8E, 0xC0);
            uint rel = a["M"] - (a.P.Org + (uint)jpos + 4);
            a.P.B[jpos] = (byte)rel; a.P.B[jpos + 1] = (byte)(rel >> 8); a.P.B[jpos + 2] = (byte)(rel >> 16); a.P.B[jpos + 3] = (byte)(rel >> 24);
        }, (img, a) => { RvGate(img, 13, a["Hrec"], 0x8E); RvGate(img, 12, a["Hrec"], 0x8E); RvGate(img, 14, a["Hpf"], 0x8E); img[0x600] = 0xB8; RvW32(img, 0x601, 0x77777777); img[0x605] = 0xC3; },
        d => !memNative || live || d.Itp(DK_MOVEG, X64Why.MemSlow) >= 5000 && (!wtc || d.WtNat >= 2000) ? null
            : $"stores under 64 KB through ES sent to the interpreter {d.Itp(DK_MOVEG, X64Why.MemSlow)} (want 5000); stores to the code page that stayed native {d.WtNat} (want 2000)");

        // C5. as W11, but the page holds code on both frames (F at 4E800h, another immediate on each frame): the stores stay native
        //     through the stub; after the state is loaded back they must go to the frame of the loaded page table
        T4("cpg-state-code", a =>
        {
            a.Db(0xB9).D32(3000);
            uint top = a.Here;
            CallAbs(a, 0x4E800); a.Db(0x01, 0xC3);                             // call F; add ebx, eax
            a.Db(0x89, 0x0D).D32(0x4E010);                                     // mov [4E010h], ecx
            a.Db(0x81, 0xF9).D32(1500).Db(0x75, 17);                           // cmp ecx, 1500; jne skip
            a.Db(0xC7, 0x05).D32(MtPt + 4 * 0x4E).D32(0x55067);                // mov dword [pte 4Eh], 55067h
            a.Db(0x0F, 0x01, 0x3D).D32(0x4E000);                               // invlpg [4E000h]
            a.Db(0x8B, 0x15).D32(0x54010).Db(0x01, 0xD3, 0x8B, 0x15).D32(0x55010).Db(0x01, 0xD3);   // skip: add ebx, [54010h] and [55010h]
            a.Loop(top);
        }, (img, a) => { RvW32(img, MtPt + 4 * 0x4E, 0x54000 | 0x67); img[0x54800] = 0xB8; RvW32(img, 0x54801, 0x01010101); img[0x54805] = 0xC3; img[0x55800] = 0xB8; RvW32(img, 0x55801, 0x02020202); img[0x55805] = 0xC3; },
        d => !wtc || d.WtNat >= 2500 ? null : $"stores to the code page that stayed native {d.WtNat} (want 2500)", saveAt: 9000, loadAt: 27000);

        // ================================================================================================ PART 5 (review REV-CPG200)
        // Programs of the independent review of lane CPG200 (reports/REV-CPG200.md): the guards of X86_M7CPG=1 / 2 that PART 4 leaves
        // without a program. Review planted errors X86_M7CPGMUT 44 (the stub does not test the store's last code line), 46 (CodePageNew
        // leaves the user halves), 47 (CodePageNew leaves the 64 KB-and-up halves).
        void JaOver(RvA a, Action inner) { a.Db(0x77, 0); int jp = a.P.B.Count; inner(); int dist = a.P.B.Count - jp; if (dist > 127) throw new InvalidOperationException("rev: ja too far"); a.P.B[jp - 1] = (byte)dist; }
        void JmpM(RvA a, Action handlers, out int jpos) { a.Db(0xE9).D32(0); jpos = a.P.B.Count - 4; handlers(); }
        void FixM(RvA a, int jpos) { uint rel = a["M"] - (a.P.Org + (uint)jpos + 4); a.P.B[jpos] = (byte)rel; a.P.B[jpos + 1] = (byte)(rel >> 8); a.P.B[jpos + 2] = (byte)(rel >> 16); a.P.B[jpos + 3] = (byte)(rel >> 24); }
        void Fn(byte[] img, uint at, uint imm) { img[at] = 0xB8; RvW32(img, at + 1, imm); img[at + 5] = 0xC3; }

        // V1. CR0.WP changes under a set (marked) supervisor tag: page 65h is read-only and holds code; ring 0 stores to it with
        //     WP = 0 (the second store of a pair finds the tag), then sets WP = 1: the next store must fault; WP = 0 again: it may
        T4("rev-wp-code", a =>
        {
            a.Db(0x0F, 0x01, 0x15).D32(RvGdtr).Db(0x0F, 0x01, 0x1D).D32(RvIdtr);
            JmpM(a, () => RvHandlers(a), out int jpos);
            a.L("M").Db(0xB9).D32(3000);
            uint top = a.Here;
            a.Db(0x81, 0xF9).D32(2500); JaOver(a, () => { CallAbs(a, 0x65800); a.Db(0x01, 0xC3); });   // cmp ecx, 2500; ja skip; call F; add ebx, eax
            a.Db(0x89, 0x0D).D32(0x65020).Db(0x89, 0x0D).D32(0x6502C);         // mov [65020h], ecx; mov [6502Ch], ecx   (WP = 0: ring 0 may)
            a.Db(0x0F, 0x20, 0xC0, 0x0D).D32(0x10000).Db(0x0F, 0x22, 0xC0);    // mov eax, cr0; or eax, 10000h; mov cr0, eax   (WP = 1)
            a.Rec("R1").Db(0x89, 0x0D).D32(0x65024);                           // mov [65024h], ecx                     (#PF)
            a.L("R1").Db(0x0F, 0x20, 0xC0, 0x25).D32(0xFFFEFFFF).Db(0x0F, 0x22, 0xC0);   // mov eax, cr0; and eax, ~10000h; mov cr0, eax
            a.Db(0x89, 0x0D).D32(0x65028).Db(0x89, 0x0D).D32(0x65030);         // mov [65028h], ecx; mov [65030h], ecx
            a.Db(0x03, 0x1D).D32(0x65020).Db(0x03, 0x1D).D32(0x65024).Db(0x03, 0x1D).D32(0x65028).Db(0x03, 0x1D).D32(RvCnt2);
            a.Loop(top);
            FixM(a, jpos);
        }, (img, a) =>
        {
            RvGate(img, 14, a["Hrec"], 0x8E); RvGate(img, 13, a["Hrec"], 0x8E); RvGate(img, 12, a["Hrec"], 0x8E);
            RvW32(img, MtPt + 4 * 0x65, 0x65000 | 0x65); Fn(img, 0x65800, 0x0A0A0A0A);
        }, d => !wtc || d.WtNat >= 2000 ? null : $"stores to the read-only code page that stayed native {d.WtNat} (want 2000)");

        // V2. a frame is a code page BEFORE any TLB entry of the alias exists: F runs through the identity page 55h; page 4Eh is
        //     moved onto frame 55h (first without a flush: the old entry is used on both arms; then INVLPG) and the stores through
        //     4Eh change F's immediate and another line of the frame; then 4Eh goes back to frame 54h
        T4("rev-late-alias", a =>
        {
            uint pte = MtPt + 4 * 0x4E;
            a.Db(0xB9).D32(3000);
            uint top = a.Here;
            CallAbs(a, 0x55800); a.Db(0x01, 0xC3);                             // call F; add ebx, eax
            a.Db(0x89, 0x0D).D32(0x4E010);                                     // mov [4E010h], ecx          (frame 54h)
            a.Db(0xC7, 0x05).D32(pte).D32(0x55067);                            // mov dword [pte 4Eh], 55067h
            a.Db(0x89, 0x0D).D32(0x4E014);                                     // mov [4E014h], ecx          (no flush yet: still frame 54h)
            a.Db(0x0F, 0x01, 0x3D).D32(0x4E000);                               // invlpg [4E000h]
            a.Db(0x89, 0x0D).D32(0x4E801);                                     // mov [4E801h], ecx          (frame 55h: F's immediate)
            a.Db(0x89, 0x0D).D32(0x4E018);                                     // mov [4E018h], ecx          (frame 55h, another line)
            CallAbs(a, 0x55800); a.Db(0x01, 0xC3);                             // call F; add ebx, eax
            a.Db(0xC7, 0x05).D32(pte).D32(0x54067);                            // mov dword [pte 4Eh], 54067h
            a.Db(0x0F, 0x01, 0x3D).D32(0x4E000);                               // invlpg [4E000h]
            a.Db(0x03, 0x1D).D32(0x54010).Db(0x03, 0x1D).D32(0x54014).Db(0x03, 0x1D).D32(0x55018).Db(0x03, 0x1D).D32(0x55014);
            a.Loop(top);
        }, (img, a) => { RvW32(img, MtPt + 4 * 0x4E, 0x54000 | 0x67); Fn(img, 0x55800, 0x0B0B0B0B); },
        d => !wtc || d.WtNat >= 2500 ? null : $"stores to the code frame through the late alias that stayed native {d.WtNat} (want 2500)");

        // V3. every store form on a page that holds code (F at 4F800h, G at 4F8C0h): the stack on the code page (PUSH, CALL), ADD /
        //     INC / XCHG to memory, 16-bit and 8-bit stores, STOSD; then F's immediate is changed by a PUSH and by a STOSD, and G's
        //     by a store that begins on the line BEFORE G (its first line holds no code, its last line does): planted error 44
        T4("rev-forms-code", a =>
        {
            a.Db(0xB9).D32(3000);
            uint top = a.Here;
            a.Db(0x89, 0xE6, 0xBC).D32(0x4F400);                               // mov esi, esp; mov esp, 4F400h
            a.Db(0x51, 0x53, 0x5A, 0x5A, 0x01, 0xD3);                          // push ecx; push ebx; pop edx; pop edx; add ebx, edx
            CallAbs(a, 0x4F800); a.Db(0x01, 0xC3);                             // call F; add ebx, eax
            CallAbs(a, 0x4F8C0); a.Db(0x01, 0xC3);                             // call G; add ebx, eax
            a.Db(0x01, 0x0D).D32(0x4F040).Db(0xFF, 0x05).D32(0x4F044);         // add [4F040h], ecx; inc dword [4F044h]
            a.Db(0x66, 0x89, 0x0D).D32(0x4F048).Db(0x88, 0x0D).D32(0x4F04A);   // mov [4F048h], cx; mov [4F04Ah], cl
            a.Db(0x87, 0x15).D32(0x4F04C);                                     // xchg [4F04Ch], edx
            a.Db(0xBF).D32(0x4F100).Db(0x89, 0xC8, 0xAB, 0xAB);                // mov edi, 4F100h; mov eax, ecx; stosd; stosd
            a.Db(0x81, 0xF9).D32(2000); JaOver(a, () =>
            {
                a.Db(0xBC).D32(0x4F805).Db(0x51, 0xBC).D32(0x4F400);           // mov esp, 4F805h; push ecx (F's immediate); mov esp, 4F400h
                CallAbs(a, 0x4F800); a.Db(0x01, 0xC3);
                a.Db(0xBF).D32(0x4F801).Db(0x8D, 0x04, 0x09, 0xAB);            // mov edi, F + 1; lea eax, [ecx + ecx]; stosd
                CallAbs(a, 0x4F800); a.Db(0x01, 0xC3);
                a.Db(0x89, 0xCA, 0xC1, 0xE2, 0x10, 0x81, 0xCA).D32(0xB855);    // mov edx, ecx; shl edx, 16; or edx, B855h
                a.Db(0x89, 0x15).D32(0x4F8BF);                                 // mov [4F8BFh], edx   (4F8BFh | G's B8h again, G's immediate bytes 0 and 1)
                CallAbs(a, 0x4F8C0); a.Db(0x01, 0xC3);
            });
            a.Db(0x89, 0xF4);                                                  // mov esp, esi
            a.Db(0x03, 0x1D).D32(0x4F040).Db(0x03, 0x1D).D32(0x4F044).Db(0x03, 0x1D).D32(0x4F048).Db(0x03, 0x1D).D32(0x4F04C).Db(0x03, 0x1D).D32(0x4F100).Db(0x03, 0x1D).D32(0x4F104);
            a.Loop(top);
        }, (img, a) => { Fn(img, 0x4F800, 0x0C0C0C0C); Fn(img, 0x4F8C0, 0x0D0D0D0D); },
        d => !wtc || d.WtNat >= 10000 ? null : $"stores to the code page that stayed native {d.WtNat} (want 10000)");

        // V4. the USER halves: ring 3 runs F on a user page, stores to the page (the user half's tag is set before F is compiled),
        //     ring 0 changes F's immediate, ring 3 changes it too: planted error 46
        T4("rev-user-code", a =>
        {
            a.Db(0x0F, 0x01, 0x15).D32(RvGdtr).Db(0x0F, 0x01, 0x1D).D32(RvIdtr);
            a.Db(0xB8).D32(0x30).Db(0x0F, 0x00, 0xD8);
            a.Db(0x6A, 0x2B, 0x68).D32(RvUStack).Db(0x6A, 0x02, 0x6A, 0x23, 0x68).Abs("U").Db(0xCF);
            RvHandlers(a);
            a.L("H31").Db(0x89, 0x0D).D32(0x66024).Db(0x89, 0x0D).D32(0x66801).Db(0xCF);   // mov [66024h], ecx; mov [F + 1], ecx; iretd
            a.L("U").Db(0xB8).D32(0x2B).Db(0x8E, 0xD8, 0x8E, 0xC0);
            a.Db(0xB9).D32(2000);
            uint top = a.Here;
            a.Db(0x89, 0x0D).D32(0x66020);                                     // mov [66020h], ecx
            a.Db(0x81, 0xF9).D32(1900); JaOver(a, () =>
            {
                CallAbs(a, 0x66800); a.Db(0x01, 0xC3);                         // call F; add ebx, eax
                a.Db(0xCD, 0x31);                                              // int 31h
                CallAbs(a, 0x66800); a.Db(0x01, 0xC3);
                a.Db(0x8D, 0x14, 0x49, 0x89, 0x15).D32(0x66801);               // lea edx, [ecx + ecx * 2]; mov [F + 1], edx
                CallAbs(a, 0x66800); a.Db(0x01, 0xC3);
                a.Db(0x89, 0x0D).D32(0x66028);                                 // mov [66028h], ecx
            });
            a.Db(0x03, 0x1D).D32(0x66020).Db(0x03, 0x1D).D32(0x66024).Db(0x03, 0x1D).D32(0x66028);
            a.Loop(top);
            a.Db(0xCD, 0x30);
            a.L("H30");
        }, (img, a) =>
        {
            RvGate(img, 14, a["Hrec"], 0x8E); RvGate(img, 13, a["Hrec"], 0x8E); RvGate(img, 12, a["Hrec"], 0x8E); RvGate(img, 0x30, a["H30"], 0xEE); RvGate(img, 0x31, a["H31"], 0xEE);
            Fn(img, 0x66800, 0x0E0E0E0E);
        }, d => !wtc || d.WtNat >= 1500 ? null : $"ring-3 stores to the code page that stayed native {d.WtNat} (want 1500)");

        // V5. the 64 KB-and-up halves: ES is expand-down (valid from 800h up); stores through ES to page 5Ch set that half's tag,
        //     then F is installed on the page and its immediate is changed through ES: planted error 47
        T4("rev-hi-code", a =>
        {
            a.Db(0x0F, 0x01, 0x15).D32(RvGdtr).Db(0x0F, 0x01, 0x1D).D32(RvIdtr);
            JmpM(a, () => RvHandlers(a), out int jpos);
            a.L("M").Db(0xB8).D32(0x58).Db(0x8E, 0xC0).Db(0xB9).D32(3000);     // mov eax, 58h; mov es, ax; mov ecx, 3000
            uint top = a.Here;
            a.Db(0x26, 0x89, 0x0D).D32(0x5C020);                               // mov es:[5C020h], ecx
            a.Db(0x81, 0xF9).D32(2900); JaOver(a, () =>
            {
                CallAbs(a, 0x5C800); a.Db(0x01, 0xC3);                         // call F; add ebx, eax
                a.Db(0x26, 0x89, 0x0D).D32(0x5C801);                           // mov es:[F + 1], ecx
                CallAbs(a, 0x5C800); a.Db(0x01, 0xC3);
                a.Db(0x26, 0x89, 0x0D).D32(0x5C024);                           // mov es:[5C024h], ecx
            });
            a.Db(0x03, 0x1D).D32(0x5C020).Db(0x03, 0x1D).D32(0x5C024);
            a.Loop(top);
            a.Db(0xB8).D32(0x10).Db(0x8E, 0xC0);
            FixM(a, jpos);
        }, (img, a) => { RvGate(img, 13, a["Hrec"], 0x8E); RvGate(img, 12, a["Hrec"], 0x8E); RvGate(img, 14, a["Hpf"], 0x8E); Fn(img, 0x5C800, 0x0F0F0F0F); },
        d => !wtc || live || d.WtNat >= 2500 ? null : $"stores through ES to the code page that stayed native {d.WtNat} (want 2500)");

        // V6. a segment with a base and a limit (18h: base 200000h, limit FFFFFh): stores through it to a code page (linear 248h),
        //     F's immediate changed through it, and a store past the limit that must fault
        T4("rev-limit-code", a =>
        {
            a.Db(0x0F, 0x01, 0x15).D32(RvGdtr).Db(0x0F, 0x01, 0x1D).D32(RvIdtr);
            JmpM(a, () => RvHandlers(a), out int jpos);
            a.L("M").Db(0xB8).D32(0x18).Db(0x8E, 0xC0).Db(0xB9).D32(3000);     // mov eax, 18h; mov es, ax; mov ecx, 3000
            uint top = a.Here;
            a.Db(0x26, 0x89, 0x0D).D32(0x48020);                               // mov es:[48020h], ecx      (linear 248020h)
            a.Rec("R1").Db(0x26, 0x89, 0x0D).D32(0xFFFFD);                     // mov es:[FFFFDh], ecx      (#GP: past the limit)
            a.L("R1").Db(0x81, 0xF9).D32(2900); JaOver(a, () =>
            {
                CallAbs(a, 0x248800); a.Db(0x01, 0xC3);                        // call F; add ebx, eax
                a.Db(0x26, 0x89, 0x0D).D32(0x48801);                           // mov es:[F + 1], ecx
                CallAbs(a, 0x248800); a.Db(0x01, 0xC3);
                a.Db(0x26, 0x89, 0x0D).D32(0x48024);                           // mov es:[48024h], ecx
            });
            a.Db(0x03, 0x1D).D32(0x248020).Db(0x03, 0x1D).D32(0x248024).Db(0x03, 0x1D).D32(0x2FFFFC).Db(0x03, 0x1D).D32(RvCnt2);
            a.Loop(top);
            a.Db(0xB8).D32(0x10).Db(0x8E, 0xC0);
            FixM(a, jpos);
        }, (img, a) => { RvGate(img, 13, a["Hrec"], 0x8E); RvGate(img, 12, a["Hrec"], 0x8E); RvGate(img, 14, a["Hpf"], 0x8E); Fn(img, 0x248800, 0x1A1A1A1A); },
        d => !wtc || d.WtNat >= 2500 ? null : $"stores through the limited ES to the code page that stayed native {d.WtNat} (want 2500)");

        // V8 / V9. As V4 / V5, but the store to F's immediate is NATIVE long before F is first called, so no interpreted store ever tells
        //     the compiler that the immediate changes (it would make it a live immediate and hide the error): V4 / V5 let the planted
        //     errors 46 / 47 through, these must not
        T4("rev-user-late", a =>
        {
            a.Db(0x0F, 0x01, 0x15).D32(RvGdtr).Db(0x0F, 0x01, 0x1D).D32(RvIdtr);
            a.Db(0xB8).D32(0x30).Db(0x0F, 0x00, 0xD8);
            a.Db(0x6A, 0x2B, 0x68).D32(RvUStack).Db(0x6A, 0x02, 0x6A, 0x23, 0x68).Abs("U").Db(0xCF);
            RvHandlers(a);
            a.L("U").Db(0xB8).D32(0x2B).Db(0x8E, 0xD8, 0x8E, 0xC0);
            a.Db(0xB9).D32(3000);
            uint top = a.Here;
            a.Db(0x89, 0x0D).D32(0x66801);                                     // mov [F + 1], ecx
            a.Db(0x81, 0xF9).D32(1500); JaOver(a, () => { CallAbs(a, 0x66800); a.Db(0x01, 0xC3); });   // cmp ecx, 1500; ja skip; call F; add ebx, eax
            a.Loop(top);
            a.Db(0xCD, 0x30);
            a.L("H30");
        }, (img, a) =>
        {
            RvGate(img, 14, a["Hrec"], 0x8E); RvGate(img, 13, a["Hrec"], 0x8E); RvGate(img, 12, a["Hrec"], 0x8E); RvGate(img, 0x30, a["H30"], 0xEE);
            Fn(img, 0x66800, 0x0E0E0E0E);
        });
        T4("rev-hi-late", a =>
        {
            a.Db(0x0F, 0x01, 0x15).D32(RvGdtr).Db(0x0F, 0x01, 0x1D).D32(RvIdtr);
            JmpM(a, () => RvHandlers(a), out int jpos);
            a.L("M").Db(0xB8).D32(0x58).Db(0x8E, 0xC0).Db(0xB9).D32(3000);     // mov eax, 58h; mov es, ax; mov ecx, 3000
            uint top = a.Here;
            a.Db(0x26, 0x89, 0x0D).D32(0x5C801);                               // mov es:[F + 1], ecx
            a.Db(0x81, 0xF9).D32(1500); JaOver(a, () => { CallAbs(a, 0x5C800); a.Db(0x01, 0xC3); });
            a.Loop(top);
            a.Db(0xB8).D32(0x10).Db(0x8E, 0xC0);
            FixM(a, jpos);
        }, (img, a) => { RvGate(img, 13, a["Hrec"], 0x8E); RvGate(img, 12, a["Hrec"], 0x8E); RvGate(img, 14, a["Hpf"], 0x8E); Fn(img, 0x5C800, 0x0F0F0F0F); });

        // V7. random programs (X86_REVRAND=first,count; default 1,16): four functions on four frames (90h..93h, at offset 800h), four
        //     alias pages (A0h..A3h) that move between the frames (PTE + INVLPG, sometimes a CR3 load), stores of every width to the
        //     frames through the identity pages and the aliases (lines without code, the functions' immediates, a store that begins
        //     on the line before a function, a store that crosses a page end), calls through the identity pages and the aliases.
        //     The fuzzer (--x86armfuzz) never stores to a code page with paging on; this is the review's fuzz for the switch.
        {
            string[] rr = (Environment.GetEnvironmentVariable("X86_REVRAND") ?? "1,16").Split(','); int r0 = int.Parse(rr[0]), rn = rr.Length > 1 ? int.Parse(rr[1]) : 16;
            for (int seed = r0; seed < r0 + rn; seed++)
            {
                int sd = seed;
                T4($"rev-rand-{sd}", a =>
                {
                    var g = new Random(sd); const int K = 4;
                    uint Pg(bool alias, int i) => (uint)((alias ? 0xA0 : 0x90) + i) << 12;
                    uint Off(int w) { uint o = g.Next(2) == 0 ? (uint)g.Next(0, 0x7BC) : (uint)g.Next(0x840, 0xFFC); return w == 4 && g.Next(4) != 0 ? o & ~3u : o; }
                    a.Db(0xB9).D32((uint)(200 + g.Next(200)));
                    uint top = a.Here; int nops = 12 + g.Next(28);
                    for (int n = 0; n < nops; n++)
                    {
                        int i = g.Next(K); bool al = g.Next(2) == 0; uint pg = Pg(al, i);
                        switch (g.Next(16))
                        {
                            case 0: case 1: case 2: CallAbs(a, Pg(false, i) + 0x800); a.Db(0x01, 0xC3); break;                       // call F (identity)
                            case 3: CallAbs(a, Pg(true, i) + 0x800); a.Db(0x01, 0xC3); break;                                         // call through an alias
                            case 4: case 5: a.Db(0x89, 0x0D).D32(pg + Off(4)); break;                                                 // mov [m], ecx
                            case 6: a.Db(0x66, 0x89, 0x0D).D32(pg + Off(2)); break;                                                   // mov [m], cx
                            case 7: a.Db(0x88, 0x0D).D32(pg + Off(1)); break;                                                         // mov [m], cl
                            case 8: a.Db(0x01, 0x0D).D32(pg + Off(4)); break;                                                         // add [m], ecx
                            case 9: if (g.Next(2) == 0) a.Db(0x89, 0x0D).D32(pg + 0x801); else a.Db(0x8D, 0x14, 0x49, 0x89, 0x15).D32(pg + 0x801); break;   // F's immediate
                            case 10: a.Db(0x89, 0xCA, 0xC1, 0xE2, 0x10, 0x81, 0xCA).D32(0xB800u | (uint)g.Next(256)).Db(0x89, 0x15).D32(pg + 0x7FF); break;   // the line before F .. F + 2
                            case 11: a.Db(0x03, 0x1D).D32(pg + (Off(4) & ~3u)); break;                                                // add ebx, [m]
                            case 12: case 13:
                            {   // the alias page i moves to frame j
                                int j = g.Next(K);
                                a.Db(0xC7, 0x05).D32(MtPt + 4 * (uint)(0xA0 + i)).D32(Pg(false, j) | 0x67);
                                if (g.Next(5) == 0) a.Db(0x0F, 0x20, 0xD8, 0x0F, 0x22, 0xD8); else a.Db(0x0F, 0x01, 0x3D).D32(Pg(true, i));
                                break;
                            }
                            case 14: if (i < K - 1) a.Db(0x89, 0x0D).D32(pg + 0xFFE); else a.Db(0x66, 0x89, 0x0D).D32(0xB0FFF); break;    // a store across a page end
                            default: a.Db(0x89, 0x0D).D32(0xB0000 + Off(4)); break;                                                   // the data page
                        }
                    }
                    for (int i = 0; i < K; i++) { CallAbs(a, Pg(false, i) + 0x800); a.Db(0x01, 0xC3); a.Db(0x03, 0x1D).D32(Pg(false, i) + 0x10 + 4 * (uint)i); }
                    a.Loop(top);
                }, (img, a) =>
                {
                    for (uint i = 0; i < 4; i++) { RvW32(img, MtPt + 4 * (0xA0 + i), (0x90 + i) << 12 | 0x67); Fn(img, (0x90 + i) << 12 | 0x800, 0x10101010 * (i + 1)); }
                }, d => null);
            }
        }

        // ================================================================================================ PART 6 (lane REFILL)
        // X86_X64REFILL=1 and X86_X64LINEMARK=1 (X64Backend.Refill.cs). Linear 1000000h.. are the same frames as 0.. (PDE 4 = PDE 0), so a page
        // and its twin 16 MB up share one TLB slot and throw each other out. Every test is equal on both arms with the switches off too.
        // Planted errors X86_X64REFILLMUT: reports/REFILL.md.
        bool rfOn = X64Backend.RefillOn && memNative;
        const uint Bk = 0x1000000;
        void RfImg(byte[] img, RvA a) { RvW32(img, MtPd + 16, MtPt | 0x67); RvGate(img, 14, a["Hall"], 0x8E); RvGate(img, 13, a["Hrec"], 0x8E); RvGate(img, 12, a["Hrec"], 0x8E); RvGate(img, 7, a["Hnm"], 0x8E); }
        // Hall: any page fault makes the page present / user / writable and the instruction runs again; Hnm: CLTS
        void RfHandlers(RvA a)
        {
            RvHandlers(a);
            a.L("Hall").Db(0x50, 0x0F, 0x20, 0xD0, 0x0F, 0x01, 0x38, 0x25).D32(0x3FFFFF).Db(0xC1, 0xE8, 0x0C, 0x83, 0x0C, 0x85).D32(MtPt).Db(0x07);   // push eax; mov eax, cr2; invlpg [eax]; and eax, 3FFFFFh; shr eax, 12; or dword [eax * 4 + PT], 7
            a.Db(0xFF, 0x05).D32(RvCnt).Db(0x58, 0x83, 0xC4, 0x04, 0xCF);      // inc dword [cnt]; pop eax; add esp, 4; iretd
            a.L("Hnm").Db(0x0F, 0x06, 0xFF, 0x05).D32(RvCnt2).Db(0xCF);        // clts; inc dword [cnt2]; iretd
        }
        void RfStart(RvA a, out int jpos) { a.Db(0x0F, 0x01, 0x15).D32(RvGdtr).Db(0x0F, 0x01, 0x1D).D32(RvIdtr); a.Db(0xE9).D32(0); jpos = a.P.B.Count - 4; RfHandlers(a); a.L("M"); }
        uint Pte(uint page) => MtPt + 4 * page;
        string? RfWant(MtCounts d, long n) { long r = 0; foreach (long v in d.Refill) r += v; return !rfOn || r >= n ? null : $"refills {r} (want {n})"; }

        // F1. the accessed and dirty bits: a page is read, then written, each time after its bits were cleared and its slot was taken by the twin; the PTE is
        //     summed after every step: planted errors 2, 3
        T4("rf-abits", a =>
        {
            a.Db(0xB9).D32(3000); uint top = a.Here;
            a.Db(0x83, 0x25).D32(Pte(0x70)).Db(0x9F);                          // and dword [pte 70h], ~60h
            a.Db(0x03, 0x1D).D32(Bk + 0x70010);                                // add ebx, [1070010h]       (the slot)
            a.Db(0x83, 0x25).D32(Pte(0x70)).Db(0x9F);                          // and dword [pte 70h], ~60h
            a.Db(0x03, 0x1D).D32(0x70010).Db(0x03, 0x1D).D32(Pte(0x70));       // add ebx, [70010h]; add ebx, [pte]   (A)
            a.Db(0x89, 0x0D).D32(0x70014).Db(0x03, 0x1D).D32(Pte(0x70));       // mov [70014h], ecx; add ebx, [pte]   (A, D)
            a.Loop(top);
        }, (img, a) => RvW32(img, MtPd + 16, MtPt | 0x67), d => RfWant(d, 7000));

        // F2. a page-table word is changed without a flush: the old translation goes on until the twin takes the slot, not longer and not shorter
        T4("rf-stale", a =>
        {
            a.Db(0xB9).D32(3000); uint top = a.Here;
            a.Db(0x89, 0x0D).D32(0x70010);                                     // mov [70010h], ecx
            a.Db(0x81, 0x35).D32(Pte(0x70)).D32(0x1000);                       // xor dword [pte 70h], 1000h   (the frame of 71h)
            a.Db(0x89, 0x0D).D32(0x70018).Db(0x03, 0x1D).D32(0x70010);         // mov [70018h], ecx; add ebx, [70010h]   (still the old frame)
            a.Db(0xF6, 0xC1, 0x03, 0x75, 0x06).Db(0x03, 0x1D).D32(Bk + 0x70020);   // test cl, 3; jnz +6; add ebx, [1070020h]
            a.Db(0x89, 0x0D).D32(0x7001C).Db(0x03, 0x1D).D32(0x70010);
            a.Loop(top);
        }, (img, a) => RvW32(img, MtPd + 16, MtPt | 0x67), d => RfWant(d, 1400));

        // F3. two accesses on one slot: MOVSD, PUSH [m], POP [m], CALL [m] and CMPSD whose operands are a page and its twin; between them the first page's
        //     PTE is changed without a flush, so evicting the first access's entry and walking again would show: planted error 4
        T4("rf-two", a =>
        {
            RfStart(a, out int jpos);
            a.Db(0xB9).D32(3000); uint top = a.Here;
            a.Db(0x03, 0x1D).D32(0x70010);                                     // add ebx, [70010h]          (the entry of 70h)
            a.Db(0x81, 0x35).D32(Pte(0x70)).D32(0x2000);                       // xor dword [pte 70h], 2000h (frame 72h; no flush)
            a.Db(0xBE).D32(0x70010).Db(0xBF).D32(Bk + 0x70040).Db(0xA5);       // movsd [70010h] -> [1070040h]
            a.Db(0x03, 0x1D).D32(0x70040).Db(0x03, 0x1D).D32(0x72040);
            a.Db(0x89, 0xE6, 0xBC).D32(Bk + 0x70800);                          // mov esi, esp; mov esp, 1070800h
            a.Db(0x03, 0x1D).D32(0x70010).Db(0x81, 0x35).D32(Pte(0x70)).D32(0x2000);
            a.Db(0xFF, 0x35).D32(0x70010).Db(0x5A, 0x01, 0xD3);                // push dword [70010h]; pop edx; add ebx, edx
            a.Db(0x51, 0x03, 0x1D).D32(0x70010).Db(0x8F, 0x05).D32(0x70044);   // push ecx; add ebx, [70010h]; pop dword [70044h]
            a.Db(0x03, 0x1D).D32(0x73010).Db(0xFF, 0x15).D32(0x73020).Db(0x01, 0xC3);   // add ebx, [73010h]; call [73020h]; add ebx, eax
            a.Db(0x89, 0xF4, 0x01, 0x0D).D32(0x70010);                         // mov esp, esi; add [70010h], ecx
            a.Loop(top); FixM(a, jpos);
        }, (img, a) => { RfImg(img, a); RvW32(img, 0x73020, 0x74800); Fn(img, 0x74800, 0x12345); RvW32(img, 0x70010, 0x1111); RvW32(img, 0x72010, 0x77770000); }, d => RfWant(d, 5000));

        // F4. the first access READS the page-table word the second one's walk changes (PUSH [the stack page's PTE], MOVSD from the PTE of its
        //     destination): the value is the one before the bits were set: planted error 8
        T4("rf-order", a =>
        {
            a.Db(0xB9).D32(3000); uint top = a.Here;
            a.Db(0x89, 0xE6, 0xBC).D32(0x71800);                               // mov esi, esp; mov esp, 71800h
            a.Db(0x83, 0x25).D32(Pte(0x71)).Db(0x9F, 0x0F, 0x01, 0x3D).D32(0x71000);   // and dword [pte 71h], ~60h; invlpg [71000h]
            a.Db(0xFF, 0x35).D32(Pte(0x71)).Db(0x5A, 0x01, 0xD3);              // push dword [pte 71h]; pop edx; add ebx, edx
            a.Db(0x89, 0xF4);                                                  // mov esp, esi
            a.Db(0x83, 0x25).D32(Pte(0x72)).Db(0x9F, 0x0F, 0x01, 0x3D).D32(0x72000);
            a.Db(0xBE).D32(Pte(0x72)).Db(0xBF).D32(0x72010).Db(0xA5);          // movsd [pte 72h] -> [72010h]
            a.Db(0x03, 0x1D).D32(0x72010);
            a.Db(0x03, 0x1D).D32(0x72014).Db(0x83, 0x25).D32(Pte(0x72)).Db(0xBF);   // add ebx, [72014h]; and dword [pte 72h], ~40h   (the entry stands, D clear)
            a.Db(0xBE).D32(Pte(0x72)).Db(0xBF).D32(0x72018).Db(0xA5, 0x03, 0x1D).D32(0x72018);
            a.Loop(top);
        });

        // F5. ring 3: a page of ring 0 (its accessed bit must stay clear after the fault), a read-only page (a refused store sets no dirty bit), and a page
        //     whose entry has only the other ring's tag: planted errors 1, 7
        T4("rf-ring3", a =>
        {
            a.Db(0x0F, 0x01, 0x15).D32(RvGdtr).Db(0x0F, 0x01, 0x1D).D32(RvIdtr);
            a.Db(0xB8).D32(0x30).Db(0x0F, 0x00, 0xD8);
            a.Db(0x6A, 0x2B, 0x68).D32(RvUStack).Db(0x6A, 0x02, 0x6A, 0x23, 0x68).Abs("U").Db(0xCF);
            RvHandlers(a);
            a.L("H31").Db(0x03, 0x1D).D32(0x76010).Db(0x03, 0x1D).D32(Pte(0x74)).Db(0x03, 0x1D).D32(Pte(0x75));   // add ebx, [76010h]; + pte 74h, 75h
            a.Db(0x83, 0x25).D32(Pte(0x74)).Db(0x9F, 0x83, 0x25).D32(Pte(0x75)).Db(0x9F);                          // and dword [pte], ~60h (both)
            a.Db(0x0F, 0x01, 0x3D).D32(0x74000).Db(0x0F, 0x01, 0x3D).D32(0x75000).Db(0x0F, 0x01, 0x3D).D32(0x76000).Db(0x03, 0x1D).D32(0x76014).Db(0xCF);   // invlpg; add ebx, [76014h] (ring 0's tag); iretd
            a.L("U").Db(0xB8).D32(0x2B).Db(0x8E, 0xD8, 0x8E, 0xC0).Db(0xB9).D32(2000);
            uint top = a.Here;
            a.Db(0xCD, 0x31);
            a.Rec("R1").Db(0x03, 0x1D).D32(0x74010);                           // add ebx, [74010h]   (#PF)
            a.L("R1").Rec("R2").Db(0x89, 0x0D).D32(0x75010);                   // mov [75010h], ecx   (#PF)
            a.L("R2").Db(0x03, 0x1D).D32(0x75014).Db(0x89, 0x0D).D32(0x76010).Db(0x03, 0x1D).D32(0x76018);   // add ebx, [75014h]; mov [76010h], ecx; add ebx, [76018h]
            a.Rec("R3").Db(0x89, 0x0D).D32(0x75018);                           // mov [75018h], ecx   (#PF, the entry stands)
            a.L("R3");
            a.Loop(top);
            a.Db(0xCD, 0x30);
            a.L("H30");
        }, (img, a) =>
        {
            RvGate(img, 14, a["Hrec"], 0x8E); RvGate(img, 13, a["Hrec"], 0x8E); RvGate(img, 12, a["Hrec"], 0x8E); RvGate(img, 0x30, a["H30"], 0xEE); RvGate(img, 0x31, a["H31"], 0xEE);
            RvW32(img, Pte(0x74), 0x74000 | 3); RvW32(img, Pte(0x75), 0x75000 | 5);
        }, d => RfWant(d, 5000));

        // F6. x87 and MMX: #NM comes before the access, so the walk (and its accessed bit) must not have happened; then a load through a fresh entry, a store
        //     of an empty register with the invalid exception unmasked (nothing is stored, no dirty bit), loads with a pending exception: planted error 5
        T4("rf-fpu", a =>
        {
            RfStart(a, out int jpos);
            a.Db(0xDB, 0xE3).Db(0xB9).D32(2000); uint top = a.Here;
            void Clr(uint pg) => a.Db(0x83, 0x25).D32(Pte(pg)).Db(0x9F, 0x0F, 0x01, 0x3D).D32(pg << 12);
            void Ts() => a.Db(0x0F, 0x20, 0xC0, 0x83, 0xC8, 0x08, 0x0F, 0x22, 0xC0);   // mov eax, cr0; or eax, 8; mov cr0, eax
            Clr(0x70); Ts(); a.Db(0xD9, 0x05).D32(0x70010).Db(0xDD, 0xD8);     // fld dword [70010h]; fstp st0     (#NM, then the load)
            Clr(0x70); a.Db(0xDD, 0x05).D32(0x70018).Db(0xDD, 0x1D).D32(0x71010);   // fld qword [70018h]; fstp qword [71010h]
            Clr(0x72); Ts(); a.Db(0x0F, 0x6F, 0x05).D32(0x72010).Db(0x0F, 0x7F, 0x05).D32(0x71018).Db(0x0F, 0x77);   // movq mm0, [72010h]; movq [71018h], mm0; emms
            // #NM with a handler that looks at the PTE: the bits as they are when the fault is raised
            a.Db(0x03, 0x1D).D32(0x7F00).Db(0x03, 0x1D).D32(Pte(0x70)).Db(0x03, 0x1D).D32(Pte(0x71)).Db(0x03, 0x1D).D32(Pte(0x72));
            Clr(0x73); a.Db(0xD9, 0x2D).D32(0x7F10).Db(0xD9, 0x15).D32(0x73010).Db(0x9B, 0xDB, 0xE3);   // fldcw (IE unmasked); fst dword [73010h] of an empty stack; fwait; fninit
            a.Db(0x03, 0x1D).D32(Pte(0x73)).Db(0x03, 0x1D).D32(0x71010).Db(0x03, 0x1D).D32(0x71018);
            a.Loop(top); FixM(a, jpos);
        }, (img, a) =>
        {
            RfImg(img, a); RvW32(img, 0x7F10, 0x037E); RvW32(img, 0x70010, 0x3F800000); RvW32(img, 0x7001C, 0x3FF00000);
            // Hnm for this test: add [7F00h], the three PTEs; clts; iretd
            byte[] h = { 0x50, 0xA1, 0, 0, 0, 0, 0x01, 0x05, 0x00, 0x7F, 0, 0, 0xA1, 0, 0, 0, 0, 0x01, 0x05, 0x00, 0x7F, 0, 0, 0x58, 0x0F, 0x06, 0xCF };
            h.CopyTo(img, 0x7E00); RvW32(img, 0x7E02, Pte(0x70)); RvW32(img, 0x7E0D, Pte(0x72)); RvGate(img, 7, 0x7E00, 0x8E);
        }, d => RfWant(d, 1500));

        // F7. compiled code on the page table's own line (a function in the unused PTEs 3F8h.., next to the PTE of page 3F0h) and a store refill on that line
        T4("rf-ptcode", a =>
        {
            a.Db(0xB9).D32(3000); uint top = a.Here; uint f = MtPt + 4 * 0x3F8;
            CallAbs(a, f); a.Db(0x01, 0xC3);
            a.Db(0x83, 0x25).D32(Pte(0x3F0)).Db(0x9F, 0x0F, 0x01, 0x3D).D32(0x3F0000);
            a.Db(0x03, 0x1D).D32(0x3F0010).Db(0x89, 0x0D).D32(0x3F0014).Db(0x03, 0x1D).D32(Pte(0x3F0));
            a.Loop(top);
        }, (img, a) => Fn(img, MtPt + 4 * 0x3F8, 0x31313131));

        // F8. the line mark with everything live: PUSHAD, RMW and stores of every width on a code page through a fresh entry each time (EAX and ECX must
        //     survive the shared routine), and a function on the same page rewritten now and then: planted errors 10 .. 15
        T4("rf-line", a =>
        {
            a.Db(0xB9).D32(3000); uint top = a.Here;
            CallAbs(a, 0x4F800); a.Db(0x01, 0xC3);
            a.Db(0xB8).D32(0xC0DE0001).Db(0x89, 0x0D).D32(0x4F010).Db(0x01, 0xC3);   // mov eax, C0DE0001h; mov [4F010h], ecx; add ebx, eax
            a.Db(0x0F, 0x01, 0x3D).D32(0x4F000);                               // invlpg [4F000h]
            a.Db(0x01, 0x05).D32(0x4F014).Db(0x01, 0xC3).Db(0x66, 0x89, 0x05).D32(0x4F018).Db(0x88, 0x25).D32(0x4F01A);   // add [4F014h], eax; add ebx, eax; mov [4F018h], ax; mov [4F01Ah], ah
            a.Db(0x89, 0xE6, 0xBC).D32(0x4F400).Db(0x60, 0x61, 0x51, 0x5A, 0x89, 0xF4, 0x01, 0xD3, 0x01, 0xC3);   // mov esi, esp; mov esp, 4F400h; pushad; popad; push ecx; pop edx; mov esp, esi; add ebx, edx; add ebx, eax
            a.Db(0x83, 0x25).D32(Pte(0x4F)).Db(0xBF).Db(0x89, 0x0D).D32(0x4F020).Db(0x03, 0x1D).D32(Pte(0x4F));   // and dword [pte], ~40h; mov [4F020h], ecx; add ebx, [pte]
            a.Db(0xF6, 0xC1, 0x07, 0x75, 0x06).Db(0x89, 0x0D).D32(0x4F801);    // test cl, 7; jnz +6; mov [F + 1], ecx
            a.Db(0x03, 0x1D).D32(0x4F014).Db(0x03, 0x1D).D32(0x4F018).Db(0x03, 0x1D).D32(0x4F3F0);
            a.Loop(top);
        }, (img, a) => Fn(img, 0x4F800, 0x0C0C0C0C), d => !wtc || d.WtNat >= 10000 ? null : $"stores to the code page that stayed native {d.WtNat} (want 10000)");

        // F10. the instruction fetch: a function whose load crosses into page 7Ah (its own page 79h), with the accessed bits of both code pages cleared and
        //     flushed before each call, and data that shares the slot of either page: the interpreter walks for the code first. Planted error 9
        T4("rf-fetch", a =>
        {
            a.Db(0xB9).D32(3000); uint top = a.Here;
            a.Db(0x83, 0x25).D32(Pte(0x79)).Db(0x9F, 0x83, 0x25).D32(Pte(0x7A)).Db(0x9F, 0x0F, 0x01, 0x3D).D32(0x79000).Db(0x0F, 0x01, 0x3D).D32(0x7A000);
            CallAbs(a, 0x79FF0); a.Db(0x03, 0x1D).D32(Pte(0x79)).Db(0x03, 0x1D).D32(Pte(0x7A));
            a.Db(0x83, 0x25).D32(Pte(0x79)).Db(0x9F, 0x0F, 0x01, 0x3D).D32(0x79000);
            CallAbs(a, 0x79800); a.Db(0x03, 0x1D).D32(Pte(0x79)).Db(0x03, 0x1D).D32(Pte(0x7A));
            a.Loop(top);
        }, (img, a) =>
        {
            RvW32(img, MtPd + 16, MtPt | 0x67);
            byte[] h = { 0x03, 0x1D, 0x18, 0x90, 0x07, 0x01, 0x03, 0x1D, 0x18, 0xA0, 0x07, 0x01, 0xC3 }; h.CopyTo(img, 0x79800);
            byte[] c = { 0x01, 0xCB, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x03, 0x1D, 0x10, 0xA0, 0x07, 0x01, 0xC3 }; c.CopyTo(img, 0x79FF0);   // the version that crosses: the load at 79FFDh
        }, d => RfWant(d, 1000));

        // F11. sites that stop asking: the same instructions touch device memory (long enough to stop), then RAM through an entry that is thrown out
        //      and whose accessed / dirty bits are cleared every time, then the device again: planted error 17
        void T6(string name, Action<RvA> body, Action<byte[], RvA>? patch, Func<MtCounts, string?> expect)
        {
            if (only != null && !name.Contains(only)) return;
            foreach (int fine in new[] { 0, 9 }) { ran++; fails += RvOne(name, true, fine, body, patch, expect, true, verbose); }
        }
        string? RfStopWant(long was, long n) => !rfOn || !X64Backend.RfCount || X64Backend.RfStopAt > 255 || X64Backend.RfStopped - was >= n ? null : $"tries saved by a stopped site {X64Backend.RfStopped - was} (want {n})";
        long rfs = X64Backend.RfStopped;
        T6("rf-stop", a =>
        {
            a.Db(0xDB, 0xE3).Db(0xB9).D32(4000); uint top = a.Here;
            a.Db(0xBE).D32(0xA0100).Db(0x81, 0xF9).D32(3000).Db(0x77, 0x0D, 0x81, 0xF9).D32(500).Db(0x76, 0x05, 0xBE).D32(0x70010);   // mov esi, A0100h; cmp ecx, 3000; ja use; cmp ecx, 500; jbe use; mov esi, 70010h
            a.Db(0x83, 0x25).D32(Pte(0x70)).Db(0x9F, 0x0F, 0x01, 0x3D).D32(0x70000);
            a.Db(0x03, 0x1E).Db(0x03, 0x1D).D32(Pte(0x70));                    // add ebx, [esi]; add ebx, [pte]
            a.Db(0x89, 0x4E, 0x04).Db(0x03, 0x1D).D32(Pte(0x70));              // mov [esi + 4], ecx; add ebx, [pte]
            a.Db(0x0F, 0x01, 0x3D).D32(0x70000).Db(0xFF, 0x36, 0x5A, 0x01, 0xD3);   // invlpg; push dword [esi]; pop edx; add ebx, edx
            a.Db(0x00, 0x4E, 0x08);                                            // add [esi + 8], cl
            a.Loop(top);
        }, null, d => RfStopWant(rfs, 2000));

        // F12. x87 stores (they have no descriptor): FST / FSTP through a missing entry with the page's accessed and dirty bits cleared, into the
        //      twin's slot, over a page end: planted error 18
        T4("rf-fst", a =>
        {
            a.Db(0xDB, 0xE3).Db(0xB9).D32(3000); uint top = a.Here;
            a.Db(0x89, 0x0D).D32(0x71000).Db(0xDB, 0x05).D32(0x71000);         // mov [71000h], ecx; fild dword [71000h]
            a.Db(0x83, 0x25).D32(Pte(0x70)).Db(0x9F, 0x0F, 0x01, 0x3D).D32(0x70000);
            a.Db(0xD9, 0x15).D32(0x70010).Db(0x03, 0x1D).D32(Pte(0x70));       // fst dword [70010h]; add ebx, [pte]
            a.Db(0xDD, 0x15).D32(Bk + 0x70018).Db(0xDB, 0x15).D32(0x70020);    // fst qword [1070018h]; fist dword [70020h]
            a.Db(0xDD, 0x1D).D32(0x70FFC);                                     // fstp qword [70FFCh]
            a.Db(0x03, 0x1D).D32(0x70010).Db(0x03, 0x1D).D32(0x7001C).Db(0x03, 0x1D).D32(0x70020).Db(0x03, 0x1D).D32(0x71000);
            a.Loop(top);
        }, (img, a) => RvW32(img, MtPd + 16, MtPt | 0x67));

        // F13. random (X86_RFRAND too): ESI walks through a table of 32 places (device or RAM, 32 rounds each) while entries are thrown out
        {
            string[] rr = (Environment.GetEnvironmentVariable("X86_RFRAND") ?? "1,24").Split(','); int r0 = int.Parse(rr[0]), rn = rr.Length > 1 ? int.Parse(rr[1]) : 24;
            for (int seed = r0; seed < r0 + rn; seed++)
            {
                int sd = seed;
                T6($"rf-devrand-{sd}", a =>
                {
                    RfStart(a, out int jpos); var g = new Random(sd * 104729);
                    a.Db(0xDB, 0xE3).Db(0xB9).D32((uint)(700 + g.Next(500))); uint top = a.Here; int nops = 8 + g.Next(16);
                    a.Db(0x89, 0xC8, 0xC1, 0xE8, 0x05, 0x83, 0xE0, 0x1F, 0x8B, 0x34, 0x85).D32(0x6000);   // mov eax, ecx; shr eax, 5; and eax, 31; mov esi, [eax * 4 + 6000h]
                    for (int n = 0; n < nops; n++)
                    {
                        int o = g.Next(0, 24) * 4; uint page = 0x70 + (uint)g.Next(4);
                        switch (g.Next(16))
                        {
                            case 0: case 1: a.Db(0x03, 0x5E, o); break;                                   // add ebx, [esi + o]
                            case 2: case 3: a.Db(0x89, 0x4E, o); break;                                   // mov [esi + o], ecx
                            case 4: a.Db(0x01, 0x5E, o); break;                                           // add [esi + o], ebx
                            case 5: a.Db(0x88, 0x4E, o + 1).Db(0x66, 0x89, 0x5E, o + 2); break;           // mov [esi + o + 1], cl; mov [esi + o + 2], bx
                            case 6: a.Db(0xFF, 0x76, o, 0x5A, 0x01, 0xD3); break;                         // push [esi + o]; pop edx; add ebx, edx
                            case 7: a.Db(0x51, 0x8F, 0x46, o); break;                                     // push ecx; pop [esi + o]
                            case 8: a.Db(0x56, 0xBF).D32((page << 12) + 0x40 + (uint)o).Db(0xA5, 0x5E); break;   // push esi; mov edi, RAM; movsd; pop esi
                            case 9: a.Db(0x56, 0x89, 0xF7, 0xBE).D32((page << 12) + 0x40 + (uint)o).Db(0xA5, 0x5E); break;   // push esi; mov edi, esi; mov esi, RAM; movsd; pop esi
                            case 10: a.Db(0x51, 0xDB, 0x04, 0x24, 0x59, 0xD9, 0x5E, o); break;            // push ecx; fild dword [esp]; pop ecx; fstp dword [esi + o]
                            case 11: a.Db(0xDB, 0x46, o, 0xDB, 0x5E, o); break;                           // fild dword [esi + o]; fistp dword [esi + o]
                            case 12: a.Db(0x0F, 0x6F, 0x46, o & 0x78, 0x0F, 0x7F, 0x46, 0x40, 0x0F, 0x77); break;   // movq mm0, [esi + o]; movq [esi + 40h], mm0; emms
                            case 13: a.Db(0x83, 0x25).D32(Pte(page)).Db(new[] { 0xDF, 0xBF, 0x9F, 0xFE, 0xFD }[g.Next(5)]).Db(0x0F, 0x01, 0x3D).D32(page << 12); break;   // a PTE's bits; invlpg
                            case 14: a.Db(0x0F, 0x01, 0x3E); break;                                       // invlpg [esi]
                            default: a.Db(0x03, 0x1D).D32(Pte(page)); break;                              // add ebx, [pte]
                        }
                    }
                    a.Loop(top); FixM(a, jpos);
                }, (img, a) =>
                {
                    RfImg(img, a); var g = new Random(sd);
                    for (uint i = 0; i < 32; i++) RvW32(img, 0x6000 + 4 * i, g.Next(2) == 0 ? 0xA0000u + (uint)g.Next(0, 0x1F00) * 16 : (g.Next(2) == 0 ? Bk : 0) + ((uint)(0x70 + g.Next(4)) << 12) + (uint)g.Next(0, 0xF0) * 16);
                    for (uint i = 0x70000; i < 0x74000; i += 4) RvW32(img, i, (uint)g.Next());
                }, d => null);
            }
        }

        // F9. random programs (X86_RFRAND=first,count; default 1,24): eight data pages and four stack pages reached through both banks, accesses of every
        //     shape, page-table words changed with and without a flush, faults that are repaired, #NM, WP on in every second seed
        {
            string[] rr = (Environment.GetEnvironmentVariable("X86_RFRAND") ?? "1,24").Split(','); int r0 = int.Parse(rr[0]), rn = rr.Length > 1 ? int.Parse(rr[1]) : 24;
            for (int seed = r0; seed < r0 + rn; seed++)
            {
                int sd = seed;
                T4($"rf-rand-{sd}", a =>
                {
                    RfStart(a, out int jpos); var g = new Random(sd * 7919);
                    uint At(int w) => (g.Next(2) == 0 ? Bk : 0) + ((uint)(0x70 + g.Next(4)) << 12) + ((uint)g.Next(0x20, 0x3F8) * 4 & ~(uint)(w == 8 ? 7 : 3)) + (g.Next(6) == 0 && w > 1 ? (uint)g.Next(w) : 0);
                    a.Db(0xDB, 0xE3);
                    if ((sd & 1) == 0) a.Db(0x0F, 0x20, 0xC0, 0x0D).D32(0x10000).Db(0x0F, 0x22, 0xC0);   // CR0.WP
                    a.Db(0xB9).D32((uint)(250 + g.Next(200))); uint top = a.Here; int nops = 14 + g.Next(26);
                    for (int n = 0; n < nops; n++)
                    {
                        uint page = 0x70 + (uint)g.Next(4), spg = (uint)(0x78 + g.Next(4)), stk = (g.Next(2) == 0 ? Bk : 0) + (spg << 12) + 0x800; uint sel = g.Next(3) == 0 ? spg : page;
                        switch (g.Next(26))
                        {
                            case 0: case 1: a.Db(0x03, 0x1D).D32(At(4)); break;                                                  // add ebx, [m]
                            case 2: case 3: a.Db(0x89, 0x0D).D32(At(4)); break;                                                  // mov [m], ecx
                            case 4: a.Db(0x01, 0x1D).D32(At(4)); break;                                                          // add [m], ebx
                            case 5: a.Db(0x66, 0x89, 0x0D).D32(At(2)).Db(0x0F, 0xB6, 0x15).D32(At(1)).Db(0x01, 0xD3); break;       // mov [m], cx; movzx edx, byte [m]; add ebx, edx
                            case 6: case 7: a.Db(0x89, 0xE6, 0xBC).D32(stk).Db(0xFF, 0x35).D32(g.Next(3) == 0 ? Pte(g.Next(2) == 0 ? spg : page) : At(4)).Db(0x5A, 0x01, 0xD3, 0x89, 0xF4); break;   // push [m] or [a PTE]; pop edx
                            case 8: a.Db(0x89, 0xE6, 0xBC).D32(stk).Db(0x51, 0x8F, 0x05).D32(At(4)).Db(0x89, 0xF4); break;         // push ecx; pop [m]
                            case 9: a.Db(0x89, 0xE6, 0xBC).D32(stk).Db(0xFF, 0x15).D32((g.Next(2) == 0 ? Bk : 0) + 0x7C020).Db(0x01, 0xC3, 0x89, 0xF4); break;   // call [7C020h]
                            case 10: a.Db(0xBE).D32(g.Next(3) == 0 ? Pte(page) : At(4)).Db(0xBF).D32(At(4)).Db(0xA5); break;       // movsd
                            case 11: a.Db(0xBE).D32(At(4)).Db(0xBF).D32(At(4)).Db(0xA7, 0x0F, 0x92, 0xC2, 0x0F, 0xB6, 0xD2, 0x01, 0xD3); break;   // cmpsd; setc dl; movzx edx, dl; add ebx, edx
                            case 12: a.Db(0x89, 0xCA, 0xBE).D32(At(4)).Db(0xBF).D32(At(4)).Db(0xB9).D32((uint)g.Next(1, 9)).Db(0xF3, 0xA5, 0x89, 0xD1); break;   // rep movsd
                            case 13: case 14: a.Db(0x83, 0x25).D32(Pte(sel)).Db(new[] { 0xDF, 0xBF, 0x9F }[g.Next(3)]); break;       // and [pte], ~A / ~D / ~both
                            case 15: a.Db(0x81, 0x35).D32(Pte(sel)).D32(0x1000); break;                                           // xor [pte], 1000h: the neighbour's frame
                            case 16: a.Db(0x83, 0x25).D32(Pte(page)).Db(0xFE); break;                                             // not present
                            case 17: a.Db(0x83, 0x25).D32(Pte(page)).Db(0xFD); break;                                             // read-only
                            case 18: case 19: a.Db(0x0F, 0x01, 0x3D).D32((g.Next(2) == 0 ? Bk : 0) + (sel << 12)); break;          // invlpg
                            case 20: if (g.Next(3) == 0) a.Db(0x0F, 0x20, 0xD8, 0x0F, 0x22, 0xD8); break;                          // mov eax, cr3; mov cr3, eax
                            case 21: a.Db(0xDD, 0x05).D32(At(8)).Db(0xDD, 0x1D).D32(At(8)); break;                                 // fld qword [m]; fstp qword [m]
                            case 22: a.Db(0x0F, 0x20, 0xC0, 0x83, 0xC8, 0x08, 0x0F, 0x22, 0xC0, 0xD9, 0x05).D32(At(4)).Db(0xD9, 0x1D).D32(At(4)); break;   // CR0.TS; fld dword; fstp dword
                            case 23: a.Db(0x0F, 0x6F, 0x05).D32(At(8)).Db(0x0F, 0x7F, 0x05).D32(At(8)).Db(0x0F, 0x77); break;       // movq mm0, [m]; movq [m], mm0; emms
                            case 24: a.Db(0x87, 0x15).D32(At(4)).Db(0x01, 0xD3); break;                                           // xchg [m], edx; add ebx, edx
                            default: a.Db(0x03, 0x1D).D32(Pte(sel)); break;                                                       // add ebx, [pte]
                        }
                    }
                    a.Loop(top); FixM(a, jpos);
                }, (img, a) =>
                {
                    RfImg(img, a); RvW32(img, 0x7C020, 0x7D800); Fn(img, 0x7D800, 0x5A5A0001);
                    var g = new Random(sd); for (uint i = 0x70000; i < 0x74000; i += 4) RvW32(img, i, (uint)g.Next());
                }, d => null);
            }
        }

        Console.WriteLine($"x64 mem self-test: {ran - fails} of {ran} passed, {fails} FAILED{(X64Backend.MemMut != 0 ? $" (with the planted error X86_X64MEMMUT={X64Backend.MemMut}: a failure is the expected result for the tests that cover it)" : "")}{(CpgMut != 0 ? $" (with the planted error X86_M7CPGMUT={CpgMut}: a failure is the expected result for the tests that cover it)" : "")}");
        Console.WriteLine(X64Backend.MemSummary());
        return fails;
    }
}
