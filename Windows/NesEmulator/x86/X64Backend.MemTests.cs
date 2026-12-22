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

using System.Runtime.CompilerServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    private sealed class MtBus : IX86Bus
    {
        public long N;
        public byte In8(int port) => 0xff; public void Out8(int port, byte v) { }
        public ushort In16(int port) => 0xffff; public void Out16(int port, ushort v) { }
        public uint In32(int port) => 0xffffffff; public void Out32(int port, uint v) { }
        public bool MapsIoMem => false;
        public byte MemRead8(uint a) { N++; return 0xff; } public void MemWrite8(uint a, byte v) { N++; }
        public ushort MemRead16(uint a) { N++; return 0xffff; } public void MemWrite16(uint a, ushort v) { N++; }
        public uint MemRead32(uint a) { N++; return 0xffffffff; } public void MemWrite32(uint a, uint v) { N++; }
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

    private const int MtMem = 0x400000;
    private const uint MtGdt = 0x1000, MtGdtr = 0x1100, MtPd = 0x20000, MtPt = 0x21000, MtCode = 0x10000, MtData = 0x30000, MtStack = 0x7F800;

    private sealed class MtCounts
    {
        public readonly long[] Native = new long[512]; public readonly long[,] Interp = new long[256, (int)X64Why.Count]; public long Helpers, Entries;
        public static MtCounts Now()
        {
            var c = new MtCounts();
            for (int i = 0; i < 512; i++) c.Native[i] = X64Backend.NativeDone[i];
            Array.Copy(X64Backend.RunInterp, c.Interp, c.Interp.Length);
            c.Helpers = X64Backend.RunHelpers; c.Entries = X64Backend.RunEntries;
            return c;
        }
        public MtCounts Minus(MtCounts o)
        {
            var c = new MtCounts();
            for (int i = 0; i < 512; i++) c.Native[i] = Native[i] - o.Native[i];
            for (int k = 0; k < 256; k++) for (int w = 0; w < (int)X64Why.Count; w++) c.Interp[k, w] = Interp[k, w] - o.Interp[k, w];
            c.Helpers = Helpers - o.Helpers; c.Entries = Entries - o.Entries;
            return c;
        }
        /// <summary>Instructions of a Kind completed natively (register and memory forms).</summary>
        public long Nat(int kind) => Native[kind] + Native[kind + 256];
        public long Itp(int kind, X64Why why) => Interp[kind, (int)why];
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
            var rnd = new Random(12345); long done = 0; int batch = 0;
            while (!(a.Halt && b.Halt) && done < 4_000_000)
            {
                int n = 1 + rnd.Next(1500);
                a.Step(n); b.Step(n); done += n; batch++;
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
            string? miss = expect(d);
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

    /// <summary>The lane's directed tests (see the file header). Arguments: only=&lt;name part&gt;, verbose. Returns the number of failed tests.</summary>
    public static int X64MemSelfTest(string[] args)
    {
        string? only = args.FirstOrDefault(x => x.StartsWith("only="))?[5..]; bool verbose = args.Contains("verbose");
        Console.WriteLine($"x64 mem self-test (lane L5): X86_BACKEND={Environment.GetEnvironmentVariable("X86_BACKEND")} X86_X64COUNT={Environment.GetEnvironmentVariable("X86_X64COUNT")} X86_JITSYNC={Environment.GetEnvironmentVariable("X86_JITSYNC")} X86_JITHOT={Environment.GetEnvironmentVariable("X86_JITHOT")} X86_X64MEMMUT={X64Backend.MemMut} X86_X64LIVESEG={(X64Backend.LiveSegOn ? 1 : 0)} X86_NOSEGSPEC={Environment.GetEnvironmentVariable("X86_NOSEGSPEC")}");
        if (ArmBackendEnv != "x64" || !X64Backend.CountOn || !ArmAvailable("x64", out string why0))
        {
            Console.WriteLine("x64 mem self-test: REFUSED: it needs X86_BACKEND=x64 and X86_X64COUNT=1 (and X86_JITSYNC=1 X86_JITHOT=16 so the small programs compile) and a native runtime that started");
            return 90;
        }
        int fails = 0, ran = 0;
        void T(string name, bool paging, Action<MtProg> body, Func<MtCounts, string?> expect) { if (only != null && !name.Contains(only)) return; ran++; fails += MtOne(name, paging, body, expect, verbose); }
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

        Console.WriteLine($"x64 mem self-test: {ran - fails} of {ran} passed, {fails} FAILED{(X64Backend.MemMut != 0 ? $" (with the planted error X86_X64MEMMUT={X64Backend.MemMut}: a failure is the expected result for the tests that cover it)" : "")}");
        Console.WriteLine(X64Backend.MemSummary());
        return fails;
    }
}
