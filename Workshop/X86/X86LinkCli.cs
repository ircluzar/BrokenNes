// x64 megasprint wave 3A, lane S4-link: --x86link, the lane's tool.
//
//   --x86link bench --arm il|x64|interp [--only name] [--calls N]
//        Tiny guest loops (32-bit flat, paging on) that do ONE kind of block-to-block event per iteration; prints ns per iteration
//        and the backend's dispatcher entries per iteration. The cost of one dispatcher entry + exit = (ns of the cross-page loop -
//        ns of the same loop inside one region) / entries per iteration. One process per arm (the back end is a process-wide choice).
//   --x86link test --arm interp,x64 [--only name] [--seeds N]
//        Directed UNLINKING tests: every way a link between two blocks can become wrong (code writes into the target, into the
//        source, a page remapped under a far target with CR3 reloaded or INVLPG, paging switched off and on, CS / DS with another
//        base, a far function that changes between calls). Each program runs on both arms with the same random batch lengths and
//        interrupts; one line per program = the hash of the architectural state, RAM windows and bus at every batch end.
//        Lines must be IDENTICAL (X86Arms.Pair). Switches of the build under test come from the environment (X86_X64CHAIN ...).
//
// The programs are written here as bytes; nothing is drawn from the stock arm fuzz, so a seed here means the same for ever
// (LinkGen below is the version; bump it when a program changes).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using NesEmulator.X86;

namespace BrokenNes.Workshop.X86;

internal static class X86LinkCli
{
    private const int LinkGen = 10;   // 10 = join W7: + the programs of lane SEGLOAD (k1-seg, sl-*, rsl-*) and the join's own j7-* at the end. 9 = join W6 with PEFIX2: 8 = join W6: 6 (the join x64-w3) + the programs of lane B1-dos, GATE200, REV-W4, REV-W5, REV-HUNT200 and PEFIX2 at the end (join 5 and lane NET200 had both called their different lists 7); the older programs and their seeds are unchanged
    private const int MemSize = 0x400000;
    private const uint Gdt = 0x1000, Idt = 0x2000, Stubs = 0x3000, Sys = 0x7000, Cnt = 0x7100, Pd = 0x10000, Pt = 0x11000, StackTop = 0x7F000,
        Code = 0x100000, FarA = 0x140000, FarB = 0x141000, FarC = 0x142000, FarD = 0x143000, Data = 0x200000, Slot = 0x201000, Lin = 0x300000;

    private sealed class Bus : IX86Bus
    {
        public int Irqs;
        public byte In8(int port) => 0xff; public void Out8(int port, byte v) { }
        public ushort In16(int port) => 0xffff; public void Out16(int port, ushort v) { }
        public uint In32(int port) => 0xffffffff; public void Out32(int port, uint v) { }
        public bool MapsIoMem => false;
        public byte MemRead8(uint a) => 0xff; public void MemWrite8(uint a, byte v) { }
        public ushort MemRead16(uint a) => 0xffff; public void MemWrite16(uint a, ushort v) { }
        public uint MemRead32(uint a) => 0xffffffff; public void MemWrite32(uint a, uint v) { }
        public int AckIrq() => 0x20 + (Irqs++ & 7);
    }

    /// <summary>A byte writer at a guest address.</summary>
    private sealed class Asm
    {
        public readonly byte[] M; public uint At;
        public Asm(byte[] m, uint at) { M = m; At = at; }
        public Asm B(params int[] b) { foreach (int x in b) M[At++] = (byte)x; return this; }
        public Asm D(uint v) { M[At++] = (byte)v; M[At++] = (byte)(v >> 8); M[At++] = (byte)(v >> 16); M[At++] = (byte)(v >> 24); return this; }
        public Asm Jmp(uint to) { B(0xE9); return D(to - (At + 4)); }
        public Asm Call(uint to) { B(0xE8); return D(to - (At + 4)); }
        public Asm Jnz(uint to) { B(0x0F, 0x85); return D(to - (At + 4)); }
        public Asm Jz(uint to) { B(0x0F, 0x84); return D(to - (At + 4)); }
        public Asm MovEaxImm(uint v) { B(0xB8); return D(v); }
        public Asm MovMemImm(uint a, uint v) { B(0xC7, 0x05); D(a); return D(v); }
        public Asm IncMem(uint a) { B(0xFF, 0x05); return D(a); }
        public Asm DecMem(uint a) { B(0xFF, 0x0D); return D(a); }
        public Asm AddMemImm(uint a, uint v) { B(0x81, 0x05); D(a); return D(v); }
        public Asm XorMemImm(uint a, uint v) { B(0x81, 0x35); D(a); return D(v); }
        public Asm CallMem(uint a) { B(0xFF, 0x15); return D(a); }
        public Asm JmpMem(uint a) { B(0xFF, 0x25); return D(a); }
        public Asm ReloadCr3() => B(0x0F, 0x20, 0xD8, 0x0F, 0x22, 0xD8);
        public Asm Invlpg(uint la) { B(0x0F, 0x01, 0x3D); return D(la); }
        public Asm AndMemImm(uint a, uint v) { B(0x81, 0x25); D(a); return D(v); }   // REV-S4
        public Asm OrMemImm(uint a, uint v) { B(0x81, 0x0D); D(a); return D(v); }    // REV-S4
    }

    private static void Put8(byte[] m, uint a, params uint[] b) { for (int i = 0; i < b.Length; i++) m[a + i] = (byte)b[i]; }   // REV-S4
    private static void SetGate(byte[] m, int n, uint h, uint fl) { Put8(m, Idt + (uint)n * 8, h & 0xff, h >> 8 & 0xff, 0x08, 0, 0, fl, h >> 16 & 0xff, h >> 24); }   // REV-S4
    private static void P32(byte[] m, uint a, uint v) { m[a] = (byte)v; m[a + 1] = (byte)(v >> 8); m[a + 2] = (byte)(v >> 16); m[a + 3] = (byte)(v >> 24); }

    /// <summary>The common image: GDT (08 flat code, 10 flat data, 18 data based at Data, 28 code based at 1000h, 30 data based at 1000h),
    /// IDT (interrupts 20..27 count and return, everything else halts), identity page tables for the first 4 MB. Returns the writer
    /// at main, after the mode setup (paging on unless <paramref name="paging"/> is false).</summary>
    private static Asm Image(byte[] m, bool paging = true)
    {
        void Put(uint a, params int[] b) { for (int i = 0; i < b.Length; i++) m[a + i] = (byte)b[i]; }
        Put(Gdt + 0x08, 0xFF, 0xFF, 0, 0, 0, 0x9B, 0xCF, 0); Put(Gdt + 0x10, 0xFF, 0xFF, 0, 0, 0, 0x93, 0xCF, 0);
        Put(Gdt + 0x18, 0xFF, 0xFF, 0, 0, 0x20, 0x93, 0x4F, 0);
        Put(Gdt + 0x28, 0xFF, 0xFF, 0x00, 0x10, 0, 0x9B, 0xCF, 0); Put(Gdt + 0x30, 0xFF, 0xFF, 0x00, 0x10, 0, 0x93, 0xCF, 0);
        for (uint n = 0; n < 256; n++)
        {
            uint stub = Stubs + n * 8, gate = Idt + n * 8;
            Put(gate, (int)(stub & 0xff), (int)(stub >> 8), 0x08, 0, 0, 0x8E, 0, 0);
            if (n is >= 0x20 and <= 0x27) { Put(stub, 0xFF, 0x05); P32(m, stub + 2, Cnt + (n & 0x1f) * 4); m[stub + 6] = 0xCF; }
            else Put(stub, 0xF4, 0xEB, 0xFD);
        }
        P32(m, Sys, 0x37 | Gdt << 16); P32(m, Sys + 4, Gdt >> 16); P32(m, Sys + 8, 0x7ff | Idt << 16); P32(m, Sys + 12, Idt >> 16);
        P32(m, Pd, Pt | 7);
        for (uint i = 0; i < 1024; i++) P32(m, Pt + i * 4, i << 12 | 7);
        var x = new Asm(m, Code);
        x.B(0x0F, 0x01, 0x15).D(Sys).B(0x0F, 0x01, 0x1D).D(Sys + 8);
        if (paging) x.MovEaxImm(Pd).B(0x0F, 0x22, 0xD8, 0x0F, 0x20, 0xC0, 0x0D).D(0x80010000).B(0x0F, 0x22, 0xC0, 0xEB, 0x00);
        x.MovEaxImm(0x10).B(0x8E, 0xD8, 0x8E, 0xC0, 0x8E, 0xD0, 0x8E, 0xE0, 0x8E, 0xE8).B(0xBC).D(StackTop);
        x.B(0xEA).D(x.At + 6).B(0x08, 0x00);
        x.B(0x68).D(0x202).B(0x9D);                                                        // IF on
        x.B(0x31, 0xC0, 0x31, 0xDB, 0x31, 0xD2, 0x31, 0xF6, 0x31, 0xFF, 0x31, 0xED);      // eax ebx edx esi edi ebp = 0
        return x;
    }

    private static I386 NewCpu(string arm, Bus bus)
    {
        var cpu = new I386(Environment.GetEnvironmentVariable("RSL_MODEL") switch { "386" => CpuModel.I386DXFpu, "386sx" => CpuModel.I386SX, "486" => CpuModel.I486DX, "p5" => CpuModel.PentiumMmx, _ => CpuModel.PentiumII }, MemSize, bus);   // (RSL_MODEL: REV-SEGLOAD)
        if (!cpu.SetArm(arm, out string why)) throw new InvalidOperationException(why);
        return cpu;
    }

    public static int Run(string[] args)
    {
        string mode = args.Length > 1 ? args[1].ToLowerInvariant() : "";
        if (mode == "bench") return Bench(args);
        if (mode == "test") return Test(args);
        if (mode == "gatetest")   // GATE200 (S200 row 3): the directed test of the spec gates, X86_X64GATE=1
        {
            int grc = X86Arms.Apply("x86link", "x64", 2, false); if (grc != 0) return grc;
            return I386.GateSelfTest(args.Length > 2 && long.TryParse(args[2], out long gsteps) ? gsteps : 3000000);
        }
        if (mode == "segldtest")   // lane K1: the directed test of X86_X64SEGLOAD, [steps] [seed]
        {
            int krc = X86Arms.Apply("x86link", "x64", 2, false); if (krc != 0) return krc;
            krc = I386.SegLdSelfTest(args.Length > 2 && long.TryParse(args[2], out long ks) ? ks : 3000000, args.Length > 3 && int.TryParse(args[3], out int kd) ? kd : 0);
            Console.WriteLine($"x86link: VERDICT {(krc == 0 ? "PASS" : "FAIL")} segldtest"); return krc;   // (the line the suite reads)
        }
        if (mode is "runfasttest" or "segparttest")   // Join W5 (REV-RUN200 issue 2): the directed tests of X86_X64RUNFAST / X86_X64SEGPART, [steps] [seed]. They were a side effect of a game run and could end with exit code 0 and no verdict
        {
            int src = X86Arms.Apply("x86link", "x64", 2, false); if (src != 0) return src;
            long steps = args.Length > 2 && long.TryParse(args[2], out long ss) ? ss : 3000000; int seed = args.Length > 3 && int.TryParse(args[3], out int sd) ? sd : 0;
            return mode == "runfasttest" ? I386.RunFastSelfTest(steps, seed) : I386.SegPartSelfTest(steps, seed);
        }
        Console.Error.WriteLine("--x86link bench --arm il|x64|interp [--only name] [--calls N]   |   --x86link test --arm interp,x64 [--only name] [--seeds N]");
        return 2;
    }

    // ================================================================================================================ bench
    private static readonly (string Name, string What)[] BenchNames =
    {
        ("inreg", "2 JMPs to the next instruction (inside one region): the baseline of xjmp"),
        ("xjmp", "JMP to another page and JMP back: 2 static cross-page edges"),
        ("incall", "CALL + RET of a function on the same page"),
        ("xcall", "CALL + RET of a function on another page: 1 static edge, 1 computed"),
        ("xcallm", "CALL [mem] + RET of a function on another page: 2 computed edges"),
        ("xjmpm", "JMP [mem] to another page and JMP [mem] back: 2 computed edges"),
        ("xcall4", "4 CALLs of one far function from 4 sites (the RET has 4 targets)"),
        ("xcalld", "CALL far f1, which CALLs far f2 (depth 2): 2 static, 2 computed edges"),
        ("step", "one SHLD (a decoder-only form: an interpreter step from the block)"),
        ("helper", "one MOVQ mm0, mm1 (a C# helper call from the block)"),
        ("plain", "8 register instructions, nothing else: the cost of straight native code"),
        // lane K1: segment loads. The function is Win98's BFF76A3C: mov gs,[m]; mov eax,gs:[0]; sub edx,edx; mov gs,edx; ret (2 loads). A name + "0" is the same loop without the loads.
        ("tib0", "K1: call f; f = mov eax,[m]; sub edx,edx; ret: the baseline of tib"),
        ("tib", "K1: call BFF76A3C with one selector: 2 loads"),
        ("mix0", "K1: the baseline of mixsc / mixao (index step added)"),
        ("mixsc", "K1: selectors from a 1024-entry list, 35% accessed bit clear, conflicts for a miss rate of 0.78% of all loads"),
        ("mixao", "K1: the same with 75% accessed bit clear and 3.32% misses"),
        ("mixx0", "K1: mix0 with two interpreter steps (STR), the baseline of mixscx / mixaox"),
        ("mixscx", "K1: mixsc with an interpreter step after EACH load: every load is folded into the CPU's registers on its own"),
        ("mixaox", "K1: mixao likewise"),
        ("mixar", "K1: as mixao with 10.35% misses: what the routine really meets in AoE (the table hits, the descriptor page's supervisor tag is gone)"),
        ("mixarx", "K1: mixar with an interpreter step after each load"),
        ("mixc0", "K1: mix0, then 48 KB of guest memory read (the L1 cache is emptied)"),
        ("mixscc", "K1: mixsc likewise"),
        ("mixd0", "K1: mix0, then 384 KB of guest memory read (the L2 cache too)"),
        ("mixscd", "K1: mixsc likewise"),
        ("es0", "K1: mov eax,es:[m]: the baseline of es"),
        ("es", "K1: mov es,edx (the value it has); mov eax,es:[m]: a register the region is specialised for, 1 load"),
    };

    private static byte[] BenchImage(string name)
    {
        var m = new byte[MemSize];
        var x = Image(m);
        x.B(0xB9).D(0x7FFFFFFF);                                                          // mov ecx, 7FFFFFFFh
        if (SegBenchHas(name)) SegBenchInit(name, m, x);
        x.B(0xEB, 0x00);
        uint top = x.At;
        var fa = new Asm(m, FarA + 0x10); var fb = new Asm(m, FarB + 0x10);
        switch (name)
        {
            case "inreg": x.Jmp(x.At + 5); x.Jmp(x.At + 5); break;
            case "xjmp": { x.Jmp(fa.At); uint back = x.At; fa.Jmp(back); break; }
            case "incall": { uint f = Code + 0x800; x.Call(f); m[f] = 0xC3; break; }
            case "xcall": x.Call(fa.At); fa.B(0xC3); break;
            case "xcallm": P32(m, Slot, fa.At); x.CallMem(Slot); fa.B(0xC3); break;
            case "xjmpm": { P32(m, Slot, fa.At); x.JmpMem(Slot); P32(m, Slot + 4, x.At); fa.JmpMem(Slot + 4); break; }
            case "xcall4": for (int i = 0; i < 4; i++) { x.Call(FarA + 0x10); x.B(0x40); } fa.B(0xC3); break;
            case "xcalld": x.Call(fa.At); fa.Call(fb.At); fa.B(0xC3); fb.B(0xC3); break;
            case "step": x.B(0x0F, 0xA4, 0xD8, 0x01); break;                               // shld eax, ebx, 1
            case "helper": x.B(0x0F, 0x6F, 0xC1); break;                                   // movq mm0, mm1
            case "plain": x.B(0x40, 0x01, 0xC3, 0x31, 0xDA, 0x8D, 0x34, 0x18, 0x29, 0xF7, 0x09, 0xFD, 0x21, 0xC5, 0x47); break;   // inc eax; add ebx,eax; xor edx,ebx; lea esi,[eax+ebx]; sub edi,esi; or ebp,edi; and ebp,eax; inc edi
            case "tib0" or "tib" or "mix0" or "mixsc" or "mixao" or "mixx0" or "mixscx" or "mixaox" or "mixar" or "mixarx" or "mixc0" or "mixscc" or "mixd0" or "mixscd" or "es0" or "es": SegBench(name, m, x, fa); break;
            default: throw new ArgumentException("bench: no program " + name);
        }
        x.B(0x49);                                                                         // dec ecx
        x.Jnz(top);
        x.B(0xF4, 0xEB, 0xFD);
        return m;
    }

    // ---- lane K1: the segment-load programs
    private const uint Ldt = 0x8000, SelList = 0x220000, Sweep = 0x280000;
    private static bool SegBenchHas(string n) => n.StartsWith("tib") || n.StartsWith("mix") || n is "es" or "es0";
    /// <summary>A GDT of 512 entries and an LDT of 256 (selector 38h, loaded), 20 usual selectors (two thirds in the LDT), one pair that
    /// shares a line of the replay table, and the list the loop walks.</summary>
    private static void SegBenchInit(string name, byte[] m, Asm x)
    {
        bool ao = name.StartsWith("mixa"); var rng = new Random(77);
        P32(m, Sys, 0xfff | Gdt << 16);
        uint seg = 0;
        uint Put(bool ldt, int n)
        {
            uint at = (ldt ? Ldt : Gdt) + (uint)n * 8, bas = Data + 0x1000 + seg++ * 0x100; int acc = rng.NextDouble() < (ao ? 0.75 : 0.35) ? 0xF2 : 0xF3;
            P32(m, at, 0xfff | bas << 16); P32(m, at + 4, bas >> 16 & 0xff | (uint)acc << 8 | 0x40u << 16 | bas & 0xff000000);
            return (uint)n << 3 | (ldt ? 4u : 0) | 3;
        }
        P32(m, Gdt + 0x38, 0x7ff | Ldt << 16); P32(m, Gdt + 0x3C, Ldt >> 16 | 0x82u << 8);
        var usual = new uint[20]; for (int i = 0; i < 20; i++) usual[i] = Put(i % 3 != 0, 10 + i);
        uint ca = Put(true, 5), cb = Put(true, 68);                                        // (5 and 68: line 5 of 64)
        for (int i = 0; i < 1024; i++) P32(m, SelList + (uint)i * 4, usual[name == "tib" ? 0 : rng.Next(20)]);
        int conf = name.StartsWith("mixar") ? 212 : ao ? 68 : name.StartsWith("mixsc") ? 16 : 0;
        for (int i = 0; i < conf; i++) P32(m, SelList + (uint)(i * 1024 / conf) * 4, i % 2 == 0 ? ca : cb);
        x.B(0xB8).D(0x38).B(0x0F, 0x00, 0xD0);                                              // mov eax, 38h; lldt ax
        x.B(0x31, 0xF6, 0x31, 0xD2, 0x8E, 0xEA);                                             // esi = 0; edx = 0; gs = 0
    }
    private static void SegBench(string name, byte[] m, Asm x, Asm f)
    {
        bool load = !name.EndsWith('0'), step = name is "mixx0" or "mixscx" or "mixaox" or "mixarx"; int sweep = name is "mixc0" or "mixscc" ? 48 << 10 : name is "mixd0" or "mixscd" ? 384 << 10 : 0;
        if (name.StartsWith("es"))
        {
            if (load) x.B(0xBA).D(0x10).B(0x8E, 0xC2); else x.B(0xBA).D(0x10);               // mov edx, 10h; [mov es, edx]
            x.B(0x26, 0xA1).D(Data); return;
        }
        x.Call(f.At);
        if (name.StartsWith("mix")) x.B(0x46, 0x81, 0xE6).D(0x3FF);                          // inc esi; and esi, 3FFh
        if (load) f.B(0x8E, 0x2C, 0xB5).D(SelList).B(0x65, 0xA1).D(0); else f.B(0xA1).D(Data);   // mov gs,[list + esi*4]; mov eax,gs:[0]   |   mov eax,[m]
        if (step) f.B(0x0F, 0x00, 0xCB);                                                      // str ebx
        f.B(0x29, 0xD2); if (load) f.B(0x8E, 0xEA);                                           // sub edx, edx; mov gs, edx
        if (step) f.B(0x0F, 0x00, 0xCB);
        f.B(0xC3);
        if (sweep != 0) { x.B(0x31, 0xFF, 0xEB, 0x00); uint l = x.At; x.B(0x03, 0x9F).D(Sweep).B(0x83, 0xC7, 0x40, 0x81, 0xFF).D((uint)sweep).B(0x0F, 0x82).D(l - (x.At + 4)); }   // edi = 0; l: add ebx,[edi + sweep]; add edi, 64; cmp edi, n; jb l
    }

    private static int Bench(string[] args)
    {
        var arms = X86Arms.Parse(args, "x64");
        if (arms.Length != 1) throw new ArgumentException("--x86link bench takes one arm");
        int rc = X86Arms.Apply("x86link", arms[0], 2, false); if (rc != 0) return rc;
        string? only = X86Arms.Arg(args, "--only");
        int calls = int.Parse(X86Arms.Arg(args, "--calls") ?? "400"), reps = int.Parse(X86Arms.Arg(args, "--reps") ?? "5");
        Console.WriteLine($"x86link bench gen {LinkGen} arm {arms[0]} calls {calls} x Step(100000), best of {reps}; env: " + string.Join(" ", new[] { "X86_X64CHAIN", "X86_X64LINK", "X86_X64COUNT", "X86_X64DENY" }.Select(k => k + "=" + (Environment.GetEnvironmentVariable(k) ?? "-"))));
        if (arms[0] == "x64" && (only == null || only.Split(',').Contains("stub"))) Console.WriteLine("bench stub    " + I386.LinkStubBench(20000000));
        foreach (var (name, what) in BenchNames)
        {
            if (only != null && !only.Split(',').Contains(name)) continue;
            var bus = new Bus(); var cpu = NewCpu(arms[0], bus);
            var img = BenchImage(name);
            Buffer.BlockCopy(img, 0, cpu.Mem, 0, MemSize);
            cpu.ResetPm(Code); cpu.Cycle = 0;
            for (int i = 0; i < 60; i++) cpu.Step(100000);                                 // warm up: compile, publish, link
            double best = double.MaxValue; double epi = 0, ipi = 0, lpi = 0, spi = 0, hpi = 0; string sg = "";
            for (int r = 0; r < reps; r++)
            {
                uint c0 = cpu.R[1]; long cy0 = cpu.Cycle; var s0 = arms[0] == "x64" ? I386.LinkStats() : new long[8];
                var g0 = arms[0] == "x64" ? I386.SegLdStats() : new long[5];
                long t0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < calls; i++) cpu.Step(100000);
                double ns = (Stopwatch.GetTimestamp() - t0) * 1e9 / Stopwatch.Frequency;
                var s1 = arms[0] == "x64" ? I386.LinkStats() : new long[8];
                double iters = c0 - cpu.R[1];
                if (iters <= 0 || cpu.Halt) { Console.WriteLine($"bench {name}: the loop did not run (halt {cpu.Halt}, eip {cpu.NextIp:X8})"); best = -1; break; }
                if (ns / iters < best) { best = ns / iters; epi = (s1[0] - s0[0]) / iters; lpi = (s1[1] - s0[1]) / iters; spi = (s1[2] - s0[2]) / iters; hpi = (s1[3] - s0[3]) / iters; ipi = (cpu.Cycle - cy0) / iters; if (arms[0] == "x64" && SegBenchHas(name)) { var g1 = I386.SegLdStats(); sg = $" segload per iter: misses {(g1[1] - g0[1]) / iters:F4} folds {(g1[3] - g0[3]) / iters:F3} gs {cpu.SegSel[5]:X}"; } }
            }
            Console.WriteLine($"bench {name,-7} {best,8:F2} ns/iter  {ipi,5:F2} instr/iter  entries/iter {epi:F3} leaves {lpi:F3} steps {spi:F3} helpers {hpi:F3}{sg}   ({what})");
        }
        return 0;
    }

    // ================================================================================================================ test
    private sealed class Prog { public string Name = ""; public byte[] Img = Array.Empty<byte>(); public uint Hlt; }

    private static readonly string[] TestNames = { "remap", "remapjmp", "invlpg", "smc-target", "smc-source", "smc-far", "pgoff", "csbase", "dsbase", "retflip", "ptwrite",
        "stepmix", "stepsmc", "steppage", "popds", "specmix", "foldout", "fallpage", "c16", "pgmix",
        "rv-collide", "rv-ss16", "rv-intn", "rv-pfmid", "rv-lds", "rv-cslim", "rv-ring3", "rv-invself", "rv-cr3self", "rv-cslim2",   // REV-S4 (the review's programs, taken in the fix pass)
        "ssflip",
        "tab-cs", "tab-ring", "tab-seg", "tab-fp",
        "cslim", "cslimhot", "shdsr", "rvlim", "rvops", "rvtop", "rvnopg", "skipon", "gate-ro", "gate-spm", "rg-base", "rg-lim", "rg-ed", "rg-null", "rg-inl", "rg-smc", "rg-remap", "rg-pgoff", "rg-ptea", "rg-ss",
        "w4-desc", "w4-limmix", "w4-shd16",
        // REV-W5, the review of join 5. KNOWN: r5-mode differs on --arm interp,il (seeds 2, 5, 8, ...: an expand-down segment read after CR0.PE is switched off; a separate il defect, x64 is right)
        "r5-limspec", "r5-mode", "r5-modeed", "r5-spec3",
        "h-aba", "h-aba16",   // REV-HUNT200: a test of live reads only with the background compiler (X86_ARMFUZZ_BG=1)   // (last: REV-W4, the review of join 4)   // (join W4: lane B1-dos and its review; after the W3 programs, whose places and seeds stay)   // W3 fix pass (review REV-W3, issue 1): an interpreter step changes what lane S3's record holds; tab-cs / tab-ring: and its next instruction is in ANOTHER block
        // lanes PE200 / PEFIX2 and their reviews: they need X86_JITEDGE=1 and X86_X64ABAFIX=1 on the x64 arm (without: pf-aba, rvpf-*, pf-find differ)
        "pe-loop", "pe-end", "pe-jcc", "pe-lim",
        "rvpe-remap", "rvpe-invlpg", "rvpe-ptwrite", "rvpe-pgoff", "rvpe-smc", "rvpe-stale", "rvpe-mix", "rvpe-spin", "rvpe-abit", "rvpe-desc", "rvpe-tf", "rvpe-c16", "rvpe-limfall", "pf-aba", "rvpf-soup", "rvpf-soup9f", "rvpf-9f", "rvpf-alias", "pf-find",
        "k1-seg", "sl-mov", "sl-pop", "sl-far", "sl-walk", "sl-ring3", "sl-ss", "rsl-pe", "rsl-soup", "rsl-soup2", "rsl-edge",
        "j7-share", "j7-ssstk", "j7-ssnext", "j7-soup" };   // lane K1 / SEGLOAD (X86_X64SEGLOAD=1), always the last list
        //   // REV-PE200 (the review's programs)   // PE200 (X86_JITEDGE: code in the last 16 bytes of a page), after the others   // (join W4: lane B1-dos and its review; after the W3 programs, whose places and seeds stay)   // W3 fix pass (review REV-W3, issue 1): an interpreter step changes what lane S3's record holds; tab-cs / tab-ring: and its next instruction is in ANOTHER block
    /// <summary>Join W7: lane SEGLOAD's programs and the join's (the net's link leg seg runs them with short batches).</summary>
    internal const string SegPrograms = "k1-seg,sl-mov,sl-pop,sl-far,sl-walk,sl-ring3,sl-ss,rsl-pe,rsl-soup,rsl-soup2,rsl-edge,j7-share,j7-ssstk,j7-ssnext,j7-soup";
    /// <summary>NETGAP: the page-end programs (the net's link legs af / bf run them under X86_ACCFIXMASK=AF / BF).</summary>
    internal const string PageEndPrograms = "pe-loop,pe-end,pe-jcc,pe-lim,rvpe-remap,rvpe-invlpg,rvpe-ptwrite,rvpe-pgoff,rvpe-smc,rvpe-stale,rvpe-mix,rvpe-spin,rvpe-abit,rvpe-desc,rvpe-tf,rvpe-c16,rvpe-limfall";
    /// <summary>W3 fix pass: programs that are only a test when S4 re-dispatched a step to another block (X86_X64LINK with step and run).</summary>
    private static readonly string[] TabNames = { "tab-cs", "tab-ring" };

    /// <summary>
    /// One directed program. Every one has the same frame: a loop of <c>rounds</c> rounds; a round runs an inner loop of
    /// <c>inner</c> iterations of a hot edge (hot enough to be compiled, published and linked in the first round), then changes what
    /// the edge's target IS, then runs the edge again at once. The variants are drawn from the seed: the kind of edge (CALL rel,
    /// CALL [mem], JMP [mem] / JMP rel there and back), the counts, padding that moves the code over page offsets.
    /// The result of every target is added into [Data] so that running a stale target shows in RAM at the next compare point.
    /// </summary>
    private static Prog Make(string name, int seed)
    {
        var rng = new Random(seed * 7919 + name.Length * 31 + name[0]);
        string name0 = name; bool rvEdge = false;   // REV-PE200: rvpe-remap / -invlpg / -ptwrite / -pgoff / -smc are the old programs with the far function in the last 16 bytes of its page
        bool rvLimFall = name == "rvpe-limfall"; if (rvLimFall) name = "cslim";   // REV-PE200: cslim with a function whose first instruction ends ON the page's last byte (3 of 4) or crosses it (1 of 4) and whose RET / JMP is the first byte of the next page: native code falls off the page end under a CS limit
        if (name is "rvpe-remap" or "rvpe-invlpg" or "rvpe-ptwrite" or "rvpe-pgoff" or "rvpe-smc") { name = name == "rvpe-smc" ? "smc-far" : name.Substring(5); rvEdge = true; }
        var m = new byte[MemSize];
        var p = new Prog { Name = name0, Img = m };
        const uint Acc = Data, Rounds = Data + 0x10, Inner = Data + 0x14, Back = Slot + 8, Tmp = Data + 0x20;
        int rounds = 4 + rng.Next(4), inner = 5 + rng.Next(8), kind = rng.Next(4);
        uint pad = (uint)rng.Next(0x40);
        var x = Image(m);
        for (uint i = 0; i < pad; i++) x.B(0x90);

        // the far function, version X at physical FarA + off, version Y at physical FarB + off (same page offset)
        uint off = 0x10 + (uint)rng.Next(0xE00);
        void Far(uint at, uint add, bool jmpBack)
        {
            var f = new Asm(m, at);
            f.AddMemImm(Acc, add);
            if (jmpBack) f.JmpMem(Back); else f.B(0xC3);
        }
        // one use of the edge to linear address `to` (kind: 0 CALL rel, 1 CALL [mem], 2 JMP [mem] with JMP [mem] back, 3 JMP rel with JMP [mem] back)
        void Edge(Asm a, uint to)
        {
            if (kind == 0) a.Call(to);
            else if (kind == 1) { a.MovMemImm(Slot, to); a.CallMem(Slot); }
            else { a.MovMemImm(Back, a.At + 10 + (kind == 2 ? 10u + 6u : 5u)); if (kind == 2) { a.MovMemImm(Slot, to); a.JmpMem(Slot); } else a.Jmp(to); }
        }
        bool jb = kind >= 2;
        if (rvEdge) off = 0xFF0 + (jb ? 0u : (uint)rng.Next(6));   // REV-PE200 (ADD [Acc], imm32 + RET = 11 bytes; + JMP [Back] = 16 bytes: ends on the page's last byte)
        // the inner loop: `inner` uses of the edge to `to`
        void Loop(Asm a, uint to)
        {
            a.MovMemImm(Inner, (uint)inner);
            a.B(0xEB, 0x00);
            uint it = a.At;
            Edge(a, to);
            a.B(0x40);                                                                     // inc eax
            a.DecMem(Inner); a.Jnz(it);
        }

        x.MovMemImm(Rounds, (uint)rounds);
        x.B(0xEB, 0x00);
        uint top = x.At;
        switch (name)
        {
            case "remap": case "remapjmp": case "invlpg": case "ptwrite":
            {   // linear page Lin maps FarA, then FarB, in turn. remap: PTE flip + CR3 reload; invlpg: PTE flip + INVLPG; ptwrite: the
                // PTE is flipped and NOT flushed for the first half of the next loop (the stale translation must go on being used,
                // as on hardware and in the interpreter), then flushed.
                if (name == "remapjmp") { kind = 2 + rng.Next(2); jb = true; }
                P32(m, Pt + (Lin >> 12) * 4, FarA | 7);
                Far(FarA + off, 1, jb); Far(FarB + off, 0x100, jb);
                Loop(x, Lin + off);
                x.XorMemImm(Pt + (Lin >> 12) * 4, FarA ^ FarB);
                if (name == "ptwrite") Loop(x, Lin + off);
                if (name == "invlpg") x.Invlpg(Lin + off); else x.ReloadCr3();
                Loop(x, Lin + off);
                break;
            }
            case "smc-target": case "smc-far":
            {   // the target's own bytes are rewritten (the immediate of its ADD) between two uses. smc-target: the function is on the
                // loop's page; smc-far: on another page.
                uint f = name == "smc-far" ? FarA + off : (x.At & ~0xfffu) + 0xC00 + (uint)rng.Next(0x100);
                Far(f, 1, jb);
                Loop(x, f);
                x.AddMemImm(f + 6, 0x01000100);                                            // the ADD's immediate (81 05 a32 i32: at + 6)
                Loop(x, f);
                break;
            }
            case "smc-source":
            {   // the SOURCE of the edge is rewritten: the CALL / JMP displacement moves between two far functions after every pass
                // of the inner loop (two passes a round)
                kind = rng.Next(2) == 0 ? 0 : 3; jb = kind == 3;
                Far(FarA + off, 1, jb); Far(FarB + off, 0x100, jb);
                x.MovMemImm(Tmp, 2);
                x.B(0xEB, 0x00);
                uint again = x.At;
                x.MovMemImm(Inner, (uint)inner);
                x.B(0xEB, 0x00);
                uint it = x.At;
                if (jb) x.MovMemImm(Back, x.At + 10 + 5);
                uint site = x.At;
                if (kind == 0) x.Call(FarA + off); else x.Jmp(FarA + off);
                x.B(0x40);
                x.DecMem(Inner); x.Jnz(it);
                x.XorMemImm(site + 1, (FarA + off - (site + 5)) ^ (FarB + off - (site + 5)));
                x.DecMem(Tmp); x.Jnz(again);
                break;
            }
            case "pgoff":
            {   // paging off and on: with paging, linear Lin is physical FarA; without, linear Lin is physical Lin (another function)
                P32(m, Pt + (Lin >> 12) * 4, FarA | 7);
                Far(FarA + off, 1, jb); Far(Lin + off, 0x100, jb);
                Loop(x, Lin + off);
                x.B(0x0F, 0x20, 0xC0, 0x25).D(0x7FFFFFFF).B(0x0F, 0x22, 0xC0);             // mov eax, cr0; and eax, 7FFFFFFFh; mov cr0, eax
                Loop(x, Lin + off);
                x.B(0x0F, 0x20, 0xC0, 0x0D).D(0x80000000).B(0x0F, 0x22, 0xC0);             // paging on again
                break;
            }
            case "csbase":
            {   // the loop runs under CS 08 (base 0) and under CS 28 (base 1000h) in turn: the same Ip is another linear address, so
                // the same CALL rel reaches FarA + off under one and FarB + off under the other. The loop itself exists twice
                // (physical page P and P + 1000h, same bytes) so that it runs under both.
                kind = rng.Next(2) == 0 ? 0 : 1; jb = false;
                Far(FarA + off, 1, false); Far(FarB + off, 0x100, false);
                uint lp = Code + 0x4000 + (uint)rng.Next(0x800);
                var l = new Asm(m, lp);
                Loop(l, FarA + off);
                l.B(0xCB);                                                                 // retf
                Array.Copy(m, lp, m, lp + 0x1000, l.At - lp);
                x.B(0x9A).D(lp).B(0x08, 0x00);                                             // call 08:lp
                x.B(0x9A).D(lp).B(0x28, 0x00);                                             // call 28:lp  (linear lp + 1000h; its CALL reaches FarB + off)
                break;
            }
            case "dsbase":
            {   // the far function reads through DS; DS is 10 (base 0) and 30 (base 1000h) in turn. [Tmp] under base 0 and under base
                // 1000h are two different dwords.
                P32(m, Tmp, 3); P32(m, Tmp + 0x1000, 0x500);
                var f = new Asm(m, FarA + off);
                f.B(0x8B, 0x15).D(Tmp);                                                    // mov edx, [Tmp]
                f.B(0x36, 0x01, 0x15).D(Acc);                                              // add ss:[Acc], edx
                if (jb) f.B(0x36).JmpMem(Back); else f.B(0xC3);
                void LoopSs(uint to)
                {   // as Loop, with every memory operand through SS (DS is the thing under test)
                    x.B(0x36).MovMemImm(Inner, (uint)inner);
                    x.B(0xEB, 0x00);
                    uint it = x.At;
                    if (kind == 0) x.Call(to);
                    else if (kind == 1) { x.B(0x36).MovMemImm(Slot, to); x.B(0x36).CallMem(Slot); }
                    else { x.B(0x36).MovMemImm(Back, x.At + 10 + 5); x.Jmp(to); }
                    x.B(0x40);
                    x.B(0x36).DecMem(Inner); x.Jnz(it);
                }
                if (kind == 2) kind = 3;
                jb = kind == 3;
                // (the far function was written before kind settled: write it again)
                f = new Asm(m, FarA + off); f.B(0x8B, 0x15).D(Tmp); f.B(0x36, 0x01, 0x15).D(Acc); if (jb) f.B(0x36).JmpMem(Back); else f.B(0xC3);
                LoopSs(FarA + off);
                x.MovEaxImm(0x30).B(0x8E, 0xD8);                                           // ds = 30
                LoopSs(FarA + off);
                x.MovEaxImm(0x10).B(0x8E, 0xD8);                                           // ds = 10
                x.B(0x36).DecMem(Rounds); x.Jnz(top);
                p.Hlt = x.At; x.B(0xF4, 0xEB, 0xFD);
                return p;
            }
            case "retflip":
            {   // one far function returns to two callers in turn, then its return address is replaced on the stack (a RET to a place
                // no CALL came from), every round
                jb = false; kind = 0;
                var f = new Asm(m, FarA + off);
                f.AddMemImm(Acc, 1); f.B(0xC3);
                var g = new Asm(m, FarB + off);                                            // g: replaces its return address by `other`, returns there
                g.AddMemImm(Acc, 0x100); g.B(0xC7, 0x04, 0x24); uint fix = g.At; g.D(0); g.B(0xC3);
                Loop(x, FarA + off);
                x.Call(FarA + off); x.B(0x43);                                             // a second caller; inc ebx
                x.Call(FarB + off);
                x.B(0x42, 0x42);                                                           // skipped: inc edx; inc edx
                P32(m, fix, x.At);
                x.B(0x46);                                                                 // inc esi (the place g returns to)
                break;
            }
            case "stepmix":
            {   // interpreter steps (SHLD, BSWAP, XADD: decoder-only forms) between native instructions, a taken and a not-taken Jcc
                // after one, and a CALL of a far function after one: the budget and the clock at every batch end
                Far(FarA + off, 1, false);
                x.MovMemImm(Inner, (uint)inner * 3);
                x.B(0xEB, 0x00);
                uint it = x.At;
                x.B(0x43);                                                                 // inc ebx
                x.B(0x0F, 0xA4, 0xD8, 0x03);                                               // shld eax, ebx, 3     (step)
                x.B(0x01, 0xC2);                                                           // add edx, eax
                x.B(0x0F, 0xCA);                                                           // bswap edx            (step)
                x.B(0x0F, 0xC1, 0x1D).D(Tmp);                                              // xadd [Tmp], ebx      (step, writes memory)
                x.B(0xF6, 0xC3, 0x01);                                                     // test bl, 1
                x.B(0x0F, 0xA4, 0xD8, 0x01);                                               // shld eax, ebx, 1     (step; changes the flags)
                x.B(0x72, 0x02);                                                           // jc +2
                x.B(0x46, 0x46);                                                           // inc esi; inc esi
                x.B(0x0F, 0xCE);                                                           // bswap esi            (step)
                x.Call(FarA + off);
                x.B(0x01, 0x35).D(Acc);                                                    // add [Acc], esi
                x.DecMem(Inner); x.Jnz(it);
                break;
            }
            case "stepsmc":
            {   // an interpreter step (BTC m32, imm8) rewrites the immediate of the instruction right after it, every time
                x.MovMemImm(Inner, (uint)inner * 2);
                x.B(0xEB, 0x00);
                uint it = x.At;
                x.B(0x40);
                uint btc = x.At;
                x.B(0x0F, 0xBA, 0x3D).D(btc + 8 + 6).B(rng.Next(32));                      // btc dword [imm of the ADD below], n
                x.AddMemImm(Acc, 0x00010001);
                x.DecMem(Inner); x.Jnz(it);
                break;
            }
            case "steppage":
            {   // the loop runs at linear Lin (physical FarC, then FarD: the same bytes but for one immediate). Inside the loop the
                // page is remapped and CR3 reloaded (an interpreter step): the instruction right after the reload comes from the
                // other physical page.
                P32(m, Pt + (Lin >> 12) * 4, FarC | 7);
                var l = new Asm(m, FarC + off % 0x800);
                uint lin0 = Lin + off % 0x800;
                // (written at its physical place; every address inside is absolute or relative within the page)
                l.MovMemImm(Inner, (uint)inner);
                l.B(0xEB, 0x00);
                uint lit = l.At;
                l.B(0x40);
                l.XorMemImm(Pt + (Lin >> 12) * 4, FarC ^ FarD);
                l.ReloadCr3();
                uint immAt = l.At + 6;
                l.AddMemImm(Acc, 1);
                l.B(0x43);
                l.DecMem(Inner); l.Jnz(lit);
                l.JmpMem(Back);
                Array.Copy(m, FarC, m, FarD, 0x1000);
                P32(m, immAt - FarC + FarD, 0x100);
                x.MovMemImm(Back, x.At + 10 + 5);
                x.Jmp(lin0);
                // (an odd number of flips leaves the page on the other version for the next round: both orders are run)
                break;
            }
            case "popds":
            {   // as dsbase, but DS is loaded by POP DS (an interpreter step) and the very next instruction reads through DS
                P32(m, Tmp, 3); P32(m, Tmp + 0x1000, 0x500);
                x.B(0x36).MovMemImm(Inner, (uint)inner * 2);
                x.B(0xEB, 0x00);
                uint it = x.At;
                x.B(0x6A, 0x30, 0x1F);                                                     // push 30h; pop ds
                x.B(0x8B, 0x15).D(Tmp);                                                    // mov edx, [Tmp]       (base 1000h)
                x.B(0x36, 0x01, 0x15).D(Acc);                                              // add ss:[Acc], edx
                x.B(0x6A, 0x10, 0x1F);                                                     // push 10h; pop ds
                x.B(0x8B, 0x15).D(Tmp);                                                    // mov edx, [Tmp]       (base 0)
                x.B(0x36, 0x01, 0x15).D(Acc);
                x.B(0x36).DecMem(Inner); x.Jnz(it);
                break;
            }
            case "specmix":
            {   // edges between blocks with DIFFERENT segment sets: main uses DS and SS, f1 only registers (no segment), f2 FS and
                // ES; FS is loaded with another base between two uses (MOV Sreg)
                P32(m, Tmp, 7); P32(m, Tmp + 0x1000, 0x900);
                var f1 = new Asm(m, FarA + off); f1.B(0x40, 0x01, 0xC3, 0xC3);             // inc eax; add ebx, eax; ret
                var f2 = new Asm(m, FarB + off); f2.B(0x64, 0x8B, 0x15).D(Tmp); f2.B(0x26, 0x01, 0x15).D(Acc); f2.B(0xC3);   // mov edx, fs:[Tmp]; add es:[Acc], edx; ret
                x.MovMemImm(Inner, (uint)inner);
                x.B(0xEB, 0x00);
                uint it = x.At;
                x.Call(FarA + off); x.Call(FarB + off);
                x.B(0x01, 0x1D).D(Acc + 4);                                                // add [Acc + 4], ebx
                x.DecMem(Inner); x.Jnz(it);
                x.MovEaxImm(0x30).B(0x8E, 0xE0);                                           // fs = 30 (base 1000h)
                x.MovMemImm(Inner, (uint)inner);
                x.B(0xEB, 0x00);
                uint it2 = x.At;
                x.Call(FarB + off); x.Call(FarA + off);
                x.DecMem(Inner); x.Jnz(it2);
                x.MovEaxImm(0x10).B(0x8E, 0xE0);                                           // fs = 10
                break;
            }
            case "fallpage":
            {   // an edge over a page end: code on linear page Lin - 1000h (physical FarC) jumps (JMP rel32) to linear Lin = physical
                // FarA, then FarB. Physical FarD = FarC + 1000h (what a chain by PHYSICAL address would reach) holds a third
                // version, run through its own address so that it is a block too.
                P32(m, Pt + (Lin >> 12) * 4, FarA | 7); P32(m, Pt + ((Lin - 0x1000) >> 12) * 4, FarC | 7);
                new Asm(m, FarC + 0xF00).AddMemImm(Acc, 1).B(0xE9).D(Lin - (Lin - 0x1000 + 0xF00 + 10 + 5));
                foreach (var (at, add) in new[] { (FarA, 0x10u), (FarB, 0x1000u), (FarD, 0x100000u) }) { var t = new Asm(m, at); t.AddMemImm(Acc, add); t.JmpMem(Back); }
                void L2(uint to)
                {
                    x.MovMemImm(Inner, (uint)inner);
                    x.B(0xEB, 0x00);
                    uint it = x.At;
                    x.MovMemImm(Back, x.At + 10 + 5);
                    x.Jmp(to);
                    x.B(0x40);
                    x.DecMem(Inner); x.Jnz(it);
                }
                L2(Lin - 0x100); L2(FarD);
                x.XorMemImm(Pt + (Lin >> 12) * 4, FarA ^ FarB);
                if (rng.Next(2) == 0) x.Invlpg(Lin); else x.ReloadCr3();
                L2(Lin - 0x100);
                break;
            }
            case "pgmix":
            {   // the same physical code runs with paging on and off. Its data operand is linear Lin + 40h: with paging physical
                // Data + 40h, without physical Lin + 40h. A block compiled for one mode and run in the other writes to the wrong place.
                P32(m, Pt + (Lin >> 12) * 4, Data | 7);
                uint f = rng.Next(2) == 0 ? FarA + off : (x.At & ~0xfffu) + 0xC00 + (uint)rng.Next(0x100);
                var t = new Asm(m, f);
                t.AddMemImm(Lin + 0x40, 1);
                if (jb) t.JmpMem(Back); else t.B(0xC3);
                Loop(x, f);
                x.B(0x0F, 0x20, 0xC0, 0x25).D(0x7FFFFFFF).B(0x0F, 0x22, 0xC0);             // paging off
                Loop(x, f);
                x.B(0x0F, 0x20, 0xC0, 0x0D).D(0x80000000).B(0x0F, 0x22, 0xC0);             // paging on again
                break;
            }
            case "c16":
            {   // a far transfer (an interpreter step inside a block) into a 16-BIT code segment (GDT 20: base FarA) whose first
                // instruction is at the physical address of a hot 32-bit block. The bytes there are two programs: as 32-bit code
                // "mov eax, 02EB1111h; jmp tail" (tail: add [Acc], 1; jmp [Back]); as 16-bit code "mov ax, 1111h; jmp +2;
                // jmp 0008:ret". A link that takes the 32-bit block for the 16-bit target runs the wrong one.
                byte[] d16 = { 0xFF, 0xFF, 0x00, 0x00, 0x14, 0x9B, 0x8F, 0x00 };
                Array.Copy(d16, 0, m, Gdt + 0x20, 8);
                uint f = FarA + off;
                var t = new Asm(m, f);
                t.B(0xB8, 0x11, 0x11, 0xEB, 0x02);
                t.B(0xEB, 0x0A);
                uint retAt = t.At + 2;
                t.B(0x66, 0xEA).D(0).B(0x08, 0x00);
                t.B(0x90, 0x90);
                t.AddMemImm(Acc, 1); t.JmpMem(Back);
                x.MovMemImm(Inner, (uint)inner);
                x.B(0xEB, 0x00);
                uint it = x.At;
                x.MovMemImm(Back, x.At + 10 + 5);
                x.Jmp(f);
                x.B(0x01, 0x05).D(Acc);                                                    // add [Acc], eax
                x.DecMem(Inner); x.Jnz(it);
                if (rng.Next(2) == 0) x.B(0xEA).D(off).B(0x20, 0x00);                      // jmp 0020:off
                else { x.B(0x6A, 0x20); x.B(0x68).D(off); x.B(0xCB); }                     // push 20h; push off; retf
                P32(m, retAt, x.At);
                x.B(0x01, 0x05).D(Acc);
                break;
            }
            case "foldout":
            {   // edges lane Flow's native chain does not take: a folded CMP + JZ / JNZ rel8 out of the region's page run, and a
                // fall-through into code that is first reached by a jump (so it is a block of its own); the target of the fold is
                // rewritten between two uses
                uint f = (x.At & ~0xfffu) + 0xD00 + (uint)rng.Next(0x80);
                var t = new Asm(m, f);
                t.AddMemImm(Acc, 1); t.JmpMem(Back);
                for (int pass = 0; pass < 2; pass++)
                {
                    x.MovMemImm(Inner, (uint)inner);
                    x.B(0xEB, 0x00);
                    uint it = x.At;
                    x.B(0x40);
                    x.MovMemImm(Back, x.At + 10 + 3 + 2 + 5 + 5);
                    x.B(0x83, 0xF8, 0x00);                                                 // cmp eax, 0
                    x.B(0x75, 0x05);                                                       // jnz +5 (folded into the CMP by the interpreter)
                    x.Jmp(x.At + 5);
                    x.Jmp(f);
                    x.DecMem(Inner); x.Jnz(it);
                    if (pass == 0) x.AddMemImm(f + 6, 0x01000100);
                }
                break;
            }
            // ================================================================= REV-S4 (adversarial review of lane S4-link): directed programs
            case "rv-collide":
            {   // two hot far functions whose entries fall into the SAME slot of lane Flow's chain table (FlowHash), called in turn, with
                // interpreter steps inside them and between the calls; then one of them is rewritten
                uint o = (0x40 + (uint)rng.Next(0xD00)) & ~1u;
                uint f1 = FarA + o, f2 = FarA + 0x4000 + (o ^ 1);
                if (((f1 ^ f1 >> 14) & 0x3fff) != ((f2 ^ f2 >> 14) & 0x3fff)) throw new InvalidOperationException("rv-collide: the two entries do not collide");
                var a1 = new Asm(m, f1); a1.AddMemImm(Acc, 1).B(0x0F, 0xA4, 0xD8, 0x01).B(0x01, 0x05).D(Acc + 4); if (jb) a1.JmpMem(Back); else a1.B(0xC3);
                var a2 = new Asm(m, f2); a2.AddMemImm(Acc, 0x100).B(0x0F, 0xCA); if (jb) a2.JmpMem(Back); else a2.B(0xC3);
                for (int pass = 0; pass < 2; pass++)
                {
                    x.MovMemImm(Inner, (uint)inner * 2);
                    x.B(0xEB, 0x00);
                    uint it = x.At;
                    Edge(x, f1); Edge(x, f2);
                    x.B(0x0F, 0xA4, 0xD8, 0x03);                                           // shld eax, ebx, 3 (step)
                    Edge(x, f1);
                    x.B(0x43);
                    x.DecMem(Inner); x.Jnz(it);
                    if (pass == 0) x.AddMemImm(f2 + 6, 0x01000100);
                }
                break;
            }
            case "rv-ss16":
            {   // the stack segment changes between a 32-bit one and a 16-bit one with the SAME base and limit (only SpMask differs),
                // by LSS (an interpreter step inside the block); the very next instructions push, call and pop
                Put8(m, Gdt + 0x38, 0xFF, 0xFF, 0, 0, 0, 0x93, 0x8F, 0);
                P32(m, Sys, 0x5F | Gdt << 16);
                const uint P16 = Data + 0x40, P32a = Data + 0x48;
                P32(m, P16, 0x0030F000); m[P16 + 4] = 0x38;   // (ESP 0030F000h: as a 32-bit pointer it is RAM too, so a push through the wrong stack size lands in RAM, elsewhere)
                P32(m, P32a, StackTop); m[P32a + 4] = 0x10;   // (fix pass: this line was swallowed by the comment above in the review build, so the second LSS loaded a null SS and the program ended in the #GP stub)
                Far(FarA + off, 1, false);
                x.MovMemImm(Inner, (uint)inner * 2);
                x.B(0xEB, 0x00);
                uint it = x.At;
                x.AddMemImm(0x30EF00, 1);                                                  // (the page under ESP-as-32-bit is in the TLB with its tags)
                x.B(0x0F, 0xB2, 0x25).D(P16);                                              // lss esp, [P16]
                x.B(0x50);                                                                 // push eax
                x.Call(FarA + off);
                x.B(0x5A);                                                                 // pop edx
                x.B(0x01, 0x15).D(Acc + 4);                                                // add [Acc + 4], edx
                x.B(0x0F, 0xB2, 0x25).D(P32a);                                             // lss esp, [P32a]
                x.B(0x53);                                                                 // push ebx
                x.Call(FarA + off);
                x.B(0x5A);
                x.B(0x01, 0x15).D(Acc + 8);
                x.B(0x40, 0x43, 0x43);
                x.DecMem(Inner); x.Jnz(it);
                break;
            }
            case "rv-intn":
            {   // INT n inside the hot loop (a step that goes elsewhere; the handler ends in IRET, a step that comes back), and
                // CLI / STI / POPF (steps that fall through; STI opens the interrupt window one instruction later)
                uint hd = Code + 0x6000 + (uint)rng.Next(0x800);
                new Asm(m, hd).IncMem(Cnt + 0x40).AddMemImm(Acc + 8, 3).B(0xCF);
                SetGate(m, 0x30, hd, 0x8E);
                x.MovMemImm(Inner, (uint)inner * 3);
                x.B(0xEB, 0x00);
                uint it = x.At;
                x.B(0x40);
                x.B(0xCD, 0x30);                                                           // int 30h
                x.B(0x01, 0x05).D(Acc);                                                    // add [Acc], eax
                x.B(0xFA);                                                                 // cli
                x.B(0x43);
                x.B(0xFB);                                                                 // sti
                x.B(0x42);
                x.B(0x9C, 0x9D);                                                           // pushfd; popfd
                x.B(0x01, 0x1D).D(Acc + 4);                                                // add [Acc + 4], ebx
                x.DecMem(Inner); x.Jnz(it);
                break;
            }
            case "rv-pfmid":
            {   // page faults in the middle of a run: from a native store right after a step that was resumed in the block, and from
                // a step; the handler makes the page present and returns to the faulting instruction
                const uint PL = Lin + 0x2000, PP = Data + 0x2000; uint pte = Pt + (PL >> 12) * 4;
                P32(m, pte, PP | 7);
                uint hd = Code + 0x7000 + (uint)rng.Next(0x800);
                new Asm(m, hd).IncMem(Cnt + 0x44).MovMemImm(pte, PP | 7).B(0x83, 0xC4, 0x04).B(0xCF);
                SetGate(m, 14, hd, 0x8E);
                x.MovMemImm(Inner, (uint)inner * 2);
                x.B(0xEB, 0x00);
                uint it = x.At;
                x.AndMemImm(pte, ~1u); x.Invlpg(PL);
                x.B(0x40);
                x.B(0x0F, 0xA4, 0xD8, 0x01);                                               // shld eax, ebx, 1 (step)
                x.AddMemImm(PL + 0x10, 5);                                                 // (#PF from native code)
                x.B(0x43);
                x.AndMemImm(pte, ~1u); x.Invlpg(PL);
                x.B(0x42);
                x.B(0x0F, 0xC1, 0x1D).D(PL + 0x20);                                        // xadd [PL + 20h], ebx (#PF from a step)
                x.B(0x01, 0x05).D(Acc);
                x.B(0x8B, 0x0D).D(PL + 0x10); x.B(0x01, 0x0D).D(Acc + 4);                  // mov ecx, [PL + 10h]; add [Acc + 4], ecx
                x.DecMem(Inner); x.Jnz(it);
                break;
            }
            case "rv-lds":
            {   // DS changes base by LDS (an interpreter step inside the block); the very next instruction reads through DS
                P32(m, Tmp, 3); P32(m, Tmp + 0x1000, 0x500);
                const uint PA = Data + 0x60, PB = Data + 0x68;
                P32(m, PA, 0x11111111); m[PA + 4] = 0x30; P32(m, PB, 0x01010101); m[PB + 4] = 0x10;
                x.B(0x36).MovMemImm(Inner, (uint)inner * 2);
                x.B(0xEB, 0x00);
                uint it = x.At;
                x.B(0x36, 0xC5, 0x15).D(PA);                                               // lds edx, ss:[PA]
                x.B(0x8B, 0x0D).D(Tmp);                                                    // mov ecx, [Tmp]
                x.B(0x36, 0x01, 0x0D).D(Acc);                                              // add ss:[Acc], ecx
                x.B(0x36, 0x01, 0x15).D(Acc + 4);                                          // add ss:[Acc + 4], edx
                x.B(0x36, 0xC5, 0x15).D(PB);                                               // lds edx, ss:[PB]
                x.B(0x8B, 0x0D).D(Tmp);
                x.B(0x36, 0x01, 0x0D).D(Acc);
                x.B(0x36).DecMem(Inner); x.Jnz(it);
                break;
            }
            case "rv-cslim":
            {   // a far JMP to the very next instruction (a step whose next instruction IS the block's next one) under a CS with the
                // same base and a limit that ends inside the block: the instruction past the limit must #GP
                uint r0 = 0x90000 + 0x100 + (uint)rng.Next(0xC00);
                const uint Sw = Data + 0x70;
                uint g = Code + 0x7800 + (uint)rng.Next(0x400);
                var l = new Asm(m, r0);
                l.MovMemImm(Inner, (uint)inner * 2);
                l.B(0xEB, 0x00);
                uint it = l.At;
                l.B(0x40);
                l.B(0xFF, 0x2D).D(Sw);                                                     // jmp far [Sw]: to the next instruction, under CS 08 or CS 58
                P32(m, Sw, l.At); m[Sw + 4] = 0x08;
                l.B(0x43);
                l.AddMemImm(Acc, 1);
                uint lim = l.At - 1;
                l.B(0x42);                                                                 // inc edx (past the limit under CS 58)
                l.AddMemImm(Acc + 4, 0x10);
                l.B(0xEA).D(l.At + 6).B(0x08, 0x00);                                       // jmp 0008:next
                l.DecMem(Inner); l.Jnz(it);
                l.JmpMem(Back);
                Put8(m, Gdt + 0x58, lim & 0xff, lim >> 8 & 0xff, 0, 0, 0, 0x9B, 0x40 | (lim >> 16 & 0xf), 0);
                P32(m, Sys, 0x5F | Gdt << 16);
                var gh = new Asm(m, g);
                gh.IncMem(Cnt + 0x48).B(0x83, 0xC4, 0x04).B(0xC7, 0x04, 0x24); uint fixRec = gh.At; gh.D(0); gh.B(0xC7, 0x44, 0x24, 0x04).D(8).B(0xCF);
                SetGate(m, 13, g, 0x8E);
                x.B(0x66, 0xC7, 0x05).D(Sw + 4).B(0x08, 0x00);                             // mov word [Sw + 4], 8
                x.MovMemImm(Back, x.At + 10 + 5); x.Jmp(r0);
                x.B(0x66, 0xC7, 0x05).D(Sw + 4).B(0x58, 0x00);                             // mov word [Sw + 4], 58h
                x.MovMemImm(Back, x.At + 10 + 5); x.Jmp(r0);
                x.B(0x46);                                                                 // inc esi: only when no #GP came
                P32(m, fixRec, x.At);
                x.B(0xBC).D(StackTop);                                                     // rec: mov esp, StackTop
                x.B(0x47);
                break;
            }
            case "rv-ring3":
            {   // ring 3 and ring 0 in turn (INT with a stack switch, IRET), over a page that is supervisor-only: ring 0 reads it
                // natively (the read tag of CPL 0), ring 3 must fault on it every time
                const uint Tss = 0x6000, UStack = 0x7C000, SaveEsp = Data + 0x78, PL = Lin + 0x3000; uint pte = Pt + (PL >> 12) * 4;
                Put8(m, Gdt + 0x40, 0xFF, 0xFF, 0, 0, 0, 0xFA, 0xCF, 0); Put8(m, Gdt + 0x48, 0xFF, 0xFF, 0, 0, 0, 0xF2, 0xCF, 0);
                Put8(m, Gdt + 0x50, 0x67, 0x00, Tss & 0xff, Tss >> 8 & 0xff, Tss >> 16 & 0xff, 0x89, 0x00, 0x00);
                P32(m, Sys, 0x5F | Gdt << 16);
                P32(m, Tss + 4, 0x7E800); P32(m, Tss + 8, 0x10);
                uint ue = Code + 0x8000 + (uint)rng.Next(0x800), h30 = Code + 0x9000 + (uint)rng.Next(0x800), h31 = Code + 0xA000 + (uint)rng.Next(0x800), h14 = Code + 0xB000 + (uint)rng.Next(0x800);
                SetGate(m, 0x30, h30, 0xEE); SetGate(m, 0x31, h31, 0xEE); SetGate(m, 14, h14, 0x8E);
                var u = new Asm(m, ue);
                u.MovEaxImm(0x4B).B(0x8E, 0xD8, 0x8E, 0xC0);
                u.MovMemImm(Inner, (uint)inner);
                u.B(0xEB, 0x00);
                uint uit = u.At;
                u.AddMemImm(PL + 0x10, 1);
                u.B(0x0F, 0xA4, 0xD8, 0x01);
                u.B(0x8B, 0x15).D(PL + 0x14);
                u.B(0x01, 0x15).D(Acc);
                u.B(0xCD, 0x30);
                u.B(0x43);
                u.DecMem(Inner); u.Jnz(uit);
                u.B(0xCD, 0x31);
                new Asm(m, h30).AndMemImm(pte, ~4u).Invlpg(PL).AddMemImm(PL + 0x14, 0x10).B(0x8B, 0x0D).D(PL + 0x10).B(0x01, 0x0D).D(Acc + 8).B(0xCF);
                new Asm(m, h14).IncMem(Cnt + 0x44).OrMemImm(pte, 4).Invlpg(PL).B(0x83, 0xC4, 0x04).B(0xCF);
                var a31 = new Asm(m, h31);
                a31.B(0x8B, 0x25).D(SaveEsp).MovEaxImm(0x10).B(0x8E, 0xD8, 0x8E, 0xC0); uint fixCont = a31.At + 1; a31.Jmp(0);
                x.B(0xC6, 0x05).D(Gdt + 0x55).B(0x89);
                x.MovEaxImm(0x50).B(0x0F, 0x00, 0xD8);                                     // ltr ax
                x.AndMemImm(pte, ~4u).Invlpg(PL);
                x.B(0x89, 0x25).D(SaveEsp);                                                // mov [SaveEsp], esp
                x.B(0x6A, 0x4B).B(0x68).D(UStack).B(0x68).D(0x202).B(0x6A, 0x43).B(0x68).D(ue).B(0xCF);
                P32(m, fixCont, x.At - (fixCont + 4));
                x.B(0x68).D(0x202).B(0x9D);                                                // cont: IF on again
                break;
            }
            case "rv-invself": case "rv-cr3self":
            {   // as steppage, with INVLPG of the loop's own page in place of the CR3 reload (rv-invself), or with the CR3 reload and
                // a REGISTER instruction right after it (rv-cr3self: steppage's ADD [mem] misses the emptied TLB, so the
                // interpreter runs it from the new page whatever the block does)
                P32(m, Pt + (Lin >> 12) * 4, FarC | 7);
                var l = new Asm(m, FarC + off % 0x800);
                uint lin0 = Lin + off % 0x800;
                l.MovMemImm(Inner, (uint)inner);
                l.B(0xEB, 0x00);
                uint lit = l.At;
                l.B(0x40);
                l.XorMemImm(Pt + (Lin >> 12) * 4, FarC ^ FarD);
                uint immAt;
                if (name == "rv-invself") { l.Invlpg(Lin); immAt = l.At + 6; l.AddMemImm(Acc, 1); }
                else { l.ReloadCr3(); immAt = l.At + 2; l.B(0x81, 0xC6).D(1); }              // add esi, 1 / add esi, 100h
                l.B(0x43);
                l.DecMem(Inner); l.Jnz(lit);
                l.JmpMem(Back);
                Array.Copy(m, FarC, m, FarD, 0x1000);
                P32(m, immAt - FarC + FarD, 0x100);
                x.MovMemImm(Back, x.At + 10 + 5);
                x.Jmp(lin0);
                x.B(0x01, 0x35).D(Acc + 12);                                               // add [Acc + 12], esi
                break;
            }
            case "rv-cslim2":
            {   // code that runs natively under a CS whose limit is under 4 GB (its page ends at the limit) jumps to a hot block
                // past the limit: the fetch there must #GP (a chain or a table lookup would run the block)
                uint r1 = 0x93000 + 0x40 + (uint)rng.Next(0xE00), t = 0x95000 + 0x40 + (uint)rng.Next(0xE00);
                const uint Sw1 = Data + 0x80, Sw2 = Data + 0x88;
                uint g = Code + 0x7800 + (uint)rng.Next(0x400);
                new Asm(m, r1).B(0x40).AddMemImm(Acc, 1).Jmp(t);
                new Asm(m, t).AddMemImm(Acc + 4, 0x10).B(0xFF, 0x2D).D(Sw2);
                Put8(m, Gdt + 0x60, 0xFF, 0x3F, 0, 0, 0, 0x9B, 0x49, 0);                   // code, base 0, limit 93FFFh
                P32(m, Sys, 0x67 | Gdt << 16);
                var gh = new Asm(m, g);
                gh.IncMem(Cnt + 0x48).B(0x83, 0xC4, 0x04).B(0xC7, 0x04, 0x24); uint fixRec = gh.At; gh.D(0); gh.B(0xC7, 0x44, 0x24, 0x04).D(8).B(0xCF);
                SetGate(m, 13, g, 0x8E);
                P32(m, Sw1, r1); m[Sw1 + 4] = 0x08; m[Sw2 + 4] = 0x08;
                x.B(0x66, 0xC7, 0x05).D(Sw1 + 4).B(0x08, 0x00);                            // mov word [Sw1 + 4], 8
                x.MovMemImm(Inner, (uint)inner * 2);
                x.B(0xEB, 0x00);
                uint it = x.At;
                x.MovMemImm(Sw2, x.At + 10 + 6);
                x.B(0xFF, 0x2D).D(Sw1);                                                    // jmp far [Sw1] -> r1 -> t -> back here
                x.B(0x43);
                x.DecMem(Inner); x.Jnz(it);
                x.B(0x66, 0xC7, 0x05).D(Sw1 + 4).B(0x60, 0x00);                            // mov word [Sw1 + 4], 60h
                x.MovMemImm(Sw2, x.At + 10 + 6);
                x.B(0xFF, 0x2D).D(Sw1);                                                    // r1 under CS 60; its JMP t must #GP
                x.B(0x46);                                                                 // inc esi: only when no #GP came
                P32(m, fixRec, x.At);
                x.B(0xBC).D(StackTop);
                x.B(0x47);
                break;
            }
            case "ssflip":
            {   // fix pass (the review's planted defect "the stack mask is not refreshed after a step" was caught by 1 of 40 seeds):
                // ONE LSS site whose pointer names a 32-bit stack segment in one round and a 16-bit one (same base and limit) in the
                // next. The code after the LSS becomes hot, compiled and published under the 32-bit stack; in the next round the same
                // LSS (an interpreter step) loads the 16-bit one, and the block that follows must not go on as it is: its PUSH / POP /
                // CALL would use ESP where the CPU uses SP (ESP 0031F008h: 31F004h under the 32-bit stack, 0F004h under the 16-bit one)
                Put8(m, Gdt + 0x38, 0xFF, 0xFF, 0, 0, 0, 0x93, 0x8F, 0);
                P32(m, Sys, 0x67 | Gdt << 16);
                const uint PS = Data + 0x90;
                P32(m, PS, 0x0031F008); m[PS + 4] = 0x10;
                Far(FarA + off, 1, jb);
                x.MovMemImm(Inner, (uint)inner * 2);
                x.B(0xEB, 0x00);
                uint it = x.At;
                x.B(0x0F, 0xB2, 0x25).D(PS);                                               // lss esp, [PS]
                x.B(0x50);                                                                 // push eax
                x.B(0x5A);                                                                 // pop edx
                x.B(0x01, 0x15).D(Acc + 4);                                                // add [Acc + 4], edx
                x.B(0x53);                                                                 // push ebx (stays on the stack)
                x.B(0x8B, 0x0D).D(0x31F004); x.B(0x01, 0x0D).D(Acc + 8);                   // mov ecx, [31F004h]; add [Acc + 8], ecx
                x.B(0x8B, 0x0D).D(0x00F004); x.B(0x01, 0x0D).D(Acc + 12);                  // mov ecx, [0F004h]; add [Acc + 12], ecx
                Edge(x, FarA + off);
                x.B(0x40, 0x43, 0x43);
                x.DecMem(Inner); x.Jnz(it);
                x.B(0x80, 0x35).D(PS + 4).B(0x28);                                         // xor byte [PS + 4], 28h: selector 10h <-> 38h
                break;
            }
            case "sl-mov": case "sl-pop": case "sl-far": case "sl-walk": case "sl-ring3": case "sl-ss": case "j7-share": case "j7-ssstk": case "j7-ssnext":
            {   // lane SEGLOAD: one segment register loaded in a hot loop from a list of eight selectors, by MOV Sreg, POP Sreg (32 / 16 bits) or Lxx
                // (32 / 16 bits, also LSS ESP). Descriptors in an LDT at linear 230000h: two bases, a limit that cuts the use, read-only, expand-down,
                // not present, execute-only code, one past the limit, and null; sl-ss: a 32-bit, a 16-bit and a limited flat stack, and those that
                // fault. After the load: MOV r, Sreg, a read and a write through it, the same in a function on another page. Then, by the seed, a descriptor is
                // rewritten, the page whose TLB slot is the LDT's (linear 1230000h) is read, the LDT's PTE is moved to a second copy (no INVLPG:
                // the old translation goes on until the slot is taken), or its accessed bit is cleared. sl-walk: always the last three. sl-ring3: all at CPL 3.
                // Every fault adds its number, error code and address to the sums and goes on at the loop's tail.
                // join W7 (SEGLOAD x REFILL x FORMS7), ring 0 and 3: j7-share: the selector / the far pointer lies in linear page 1230000h, whose TLB slot is the
                // LDT page's (and its frame is the LDT's); j7-ssstk: MOV SS / POP SS / LSS, then PUSH / POP at once on a stack page that has just been thrown out;
                // j7-ssnext: MOV SS and then POPF, STI, IN AL / OUT 43h or a second MOV SS as the very next instruction. In all of them a page is thrown out by reading
                // linear 2000000h + page (never written through), and then the accessed and dirty bits of the stack's, the LDT's and the directory's entries are cleared.
                const uint LdtL = 0x230000, LdtB = 0x232000, Tab = Data + 0x180, Ptr = Data + 0x1C0, Resume = Data + 0x1D0, LowA = 0x480, Tss = 0x6000, UStack = 0x33F000, KStack = 0x31F008;
                bool j7 = name.StartsWith("j7-"), r3 = name == "sl-ring3" || j7 && rng.Next(2) == 0 || !j7 && name != "sl-ss" && rng.Next(4) == 0, w16 = rng.Next(3) == 0; int form = name switch { "sl-mov" => 0, "sl-pop" => 1, "sl-far" => 2, _ => rng.Next(3) };
                int sr = name is "sl-ss" or "j7-ssstk" or "j7-ssnext" ? 2 : new[] { 0, 3, 4, 5, 2 }[rng.Next(5)], ovr = new[] { 0x26, 0x2E, 0x36, 0x3E, 0x64, 0x65 }[sr];
                int dpl = r3 ? 0x60 : 0; uint rpl = r3 ? 3u : 0, stk = r3 ? UStack : KStack;
                uint[] Dsc(uint lim, uint bas, int acc, int fl) => new[] { lim & 0xffff | bas << 16, bas >> 16 & 0xff | (uint)(acc | dpl) << 8 | lim & 0xf0000 | (uint)fl << 20 | bas & 0xff000000 };
                void L(int i, uint[] d) { P32(m, LdtL + (uint)i * 8, d[0]); P32(m, LdtL + (uint)i * 8 + 4, d[1]); P32(m, LdtB + (uint)i * 8, d[0] ^ (i is 1 or 2 ? 0x01000000u : 0)); P32(m, LdtB + (uint)i * 8 + 4, d[1]); }
                L(1, Dsc(0xfffff, Data, 0x92 + rng.Next(2), 0xC)); L(2, Dsc(0xfffff, Data + 0x100, 0x93, 0xC)); L(3, Dsc(LowA + 1, Data, 0x93, 0x4)); L(4, Dsc(0xfffff, Data, 0x91, 0xC));
                L(5, Dsc(rng.Next(2) == 0 ? 0u : 0xfffu, Data, 0x97, 0x4)); L(6, Dsc(0xfffff, Data, 0x13, 0xC)); L(7, Dsc(0xfffff, Data, 0x99, 0xC));
                L(8, Dsc(0xfffff, 0, 0x93, 0xC)); L(9, Dsc(0xfffff, 0, 0x93, 0x8)); L(10, Dsc(0x3ff, 0, 0x93, 0xC)); L(11, Dsc(0xfffff, 0, 0x13, 0xC));   // stacks: 32-bit, 16-bit, 4 MB, not present
                uint Sel(int i) => (uint)i << 3 | 4 | rpl;
                Put8(m, Gdt + 0x38, 0xFF, 0x00, LdtL & 0xff, LdtL >> 8 & 0xff, LdtL >> 16 & 0xff, 0x82, 0, 0);
                Put8(m, Gdt + 0x40, 0xFF, 0xFF, 0, 0, 0, 0xFA, 0xCF, 0); Put8(m, Gdt + 0x48, 0xFF, 0xFF, 0, 0, 0, 0xF3, 0xCF, 0);
                Put8(m, Gdt + 0x50, 0x67, 0x00, Tss & 0xff, Tss >> 8 & 0xff, Tss >> 16 & 0xff, 0x89, 0x00, 0x00);
                P32(m, Sys, 0x67 | Gdt << 16); P32(m, Tss + 4, 0x7E800); P32(m, Tss + 8, 0x10);
                P32(m, Pd + 16, Pt | 7);                                                    // linear 1000000h..: the same pages, other TLB tags
                int nGood = sr == 2 && !j7 ? 3 : 2; bool faults = name != "sl-walk" && rng.Next(3) != 0; if (j7 && sr == 2 && !r3) faults = false;   // (ring 0 handlers on a 16-bit stack would fault for ever)
                for (uint i = 0; i < 8; i++)
                {
                    int g = rng.Next(nGood); uint v = Sel(sr == 2 ? 8 + g : 1 + g);
                    if (faults && rng.Next(4) == 0) v = rng.Next(7) switch { 0 => (uint)rng.Next(4) & ~3u | rpl, 1 => Sel(sr == 2 ? 4 : 3), 2 => Sel(4), 3 => Sel(sr == 2 ? 11 : 5), 4 => Sel(sr == 2 ? 11 : 6), 5 => Sel(7), _ => Sel(0x20) };
                    P32(m, Tab + i * 4, v);
                }
                for (uint i = 0; i < 4; i++) { P32(m, LowA + i * 4, 0x1000 + (uint)rng.Next(0x100)); P32(m, Data + LowA + i * 4, 0x220000 + (uint)rng.Next(0x100)); P32(m, Data + 0x100 + LowA + i * 4, 0x4400000 + (uint)rng.Next(0x100)); }
                if (j7) { P32(m, Pd + 32, Pt | 7); for (uint i = 0; i < 32; i++) m[LdtL + 0x800 + i] = m[LdtB + 0x800 + i] = m[Tab + i]; }
                uint TabM = j7 ? 0x1000000 + LdtL + 0x800 : Tab, PtrM = j7 ? 0x1000000 + LdtL + 0x880 : Ptr;
                for (uint n = 0x20; n < 0x28; n++) { uint st = Stubs + n * 8; m[st] = 0x36; m[st + 1] = 0xFF; m[st + 2] = 0x05; P32(m, st + 3, Cnt + (n & 0x1f) * 4); m[st + 7] = 0xCF; }   // the interrupt stubs through SS (DS may be null)
                foreach (int n in new[] { 11, 12, 13, 14 })
                {   // the fault handlers (through SS)
                    uint at = Code + 0x9000 + (uint)(n - 11) * 0x80; var hx = new Asm(m, at); SetGate(m, n, at, 0x8E);
                    hx.B(0x50, 0x8B, 0x44, 0x24, 0x04).B(0x36, 0x01, 0x05).D(Acc + 4);          // push eax; mov eax, [esp + 4]; add ss:[Acc + 4], eax (the error code)
                    hx.B(0x8B, 0x44, 0x24, 0x08).B(0x36, 0x01, 0x05).D(Acc + 8);               // the address
                    hx.B(0x36, 0x81, 0x05).D(Acc + 12).D((uint)n << 16 | 1);                   // the number, and a count
                    hx.B(0x36, 0xA1).D(Resume).B(0x89, 0x44, 0x24, 0x08).B(0x58, 0x83, 0xC4, 0x04, 0xCF);   // mov eax, ss:[Resume]; mov [esp + 8], eax; pop eax; add esp, 4; iretd
                }
                uint h31 = Code + 0x9400, lp = FarC + 0x40 + (uint)rng.Next(0x700); var l = new Asm(m, lp);
                x.B(0xB8).D(0x38).B(0x0F, 0x00, 0xD0);                                     // lldt
                if (r3) { x.B(0xC6, 0x05).D(Gdt + 0x55).B(0x89); x.MovEaxImm(0x50).B(0x0F, 0x00, 0xD8); SetGate(m, 0x31, h31, 0xEE); }
                x.B(0xBC).D(KStack).B(0x31, 0xC0);
                x.MovMemImm(Inner, (uint)inner * 6 + 3);
                if (r3) x.B(0x89, 0x25).D(Data + 0x1D4).B(0x6A, 0x4B).B(0x68).D(UStack).B(0x68).D(0x3202).B(0x6A, 0x43).B(0x68).D(lp).B(0xCF); else x.Jmp(lp);
                uint cont = x.At;
                // the loop
                l.B(0xBD).D(stk).B(0x16, 0x1F);                                            // mov ebp, stk; push ss; pop ds
                uint it = l.At;
                l.B(0x89, 0xEC).B(0x8B, 0x0D).D(Inner).B(0x83, 0xE1, 0x07).B(0x8B, 0x14, 0x8D).D(Tab);   // mov esp, ebp; mov ecx, [Inner]; and ecx, 7; mov edx, [Tab + ecx * 4]
                bool toMem = rng.Next(2) == 0; int dst = sr == 2 && rng.Next(2) == 0 ? 4 : 3;   // Lxx into EBX or ESP
                int nx = !j7 ? -1 : name == "j7-ssnext" ? 1 + rng.Next(5) : name == "j7-ssstk" ? rng.Next(2) * 6 : rng.Next(3) switch { 0 => 3, 1 => 6, _ => -1 }; uint fl = 0;
                if (j7)
                {
                    uint sp0 = stk - 8, sp1 = sp0 & 0xffff;
                    if (nx == 1) { fl = 0x3202u | (uint)rng.Next(0x1000) & 0x8D5; if (rng.Next(3) == 0) fl &= ~0x200u; foreach (uint q in new[] { sp0, sp0 + 4, sp1, sp1 + 4 }) l.MovMemImm(q, fl); }   // (what POPF takes)
                    l.B(0x8D, 0x65, 0xFC);                                                   // lea esp, [ebp - 4]
                    l.B(0xF6, 0xC1, new[] { 1, 2, 3 }[rng.Next(3)], 0x0F, 0x85).D(0); uint j0 = l.At;   // test cl, n; jnz over
                    foreach (uint q in new[] { sp0, sp1, LdtL }) if (q != LdtL || rng.Next(2) == 0)
                    {
                        l.B(0x03, 0x35).D(0x2000000 + (q & ~0xfffu));                        // add esi, [the page's other address]: its slot is taken
                        if (rng.Next(3) != 0) l.AndMemImm(Pt + (q >> 12) * 4, rng.Next(2) == 0 ? ~0x60u : ~0x40u);
                    }
                    if (rng.Next(3) == 0) l.AndMemImm(Pd + (rng.Next(2) == 0 ? 0u : 16u), ~0x20u);
                    P32(m, j0 - 4, l.At - j0);
                    if (nx == 2) l.B(0xFA); else if (nx == 4) l.B(0x31, 0xC0);              // cli | xor eax, eax
                }
                if (form == 0) { if (w16) l.B(0x66); if (toMem) l.B(0x8E, 0x04 | sr << 3, 0x8D).D(TabM); else l.B(0x8E, 0xC2 | sr << 3); }
                else if (form == 1)
                {
                    if (w16) l.B(0x66); l.B(0x52);                                         // push edx / dx
                    if (w16) l.B(0x66); if (sr is 4 or 5) l.B(0x0F, sr == 4 ? 0xA1 : 0xA9); else l.B(0x07 | sr << 3);
                }
                else
                {
                    if (dst == 4) l.B(0x8D, 0x75, 0xF8).B(0x89, 0x35).D(PtrM); else l.B(0x89, 0x3D).D(PtrM);   // lea esi, [ebp - 8]; mov [Ptr], esi | mov [Ptr], edi
                    l.B(0x66, 0x89, 0x15).D(PtrM + (w16 ? 2u : 4u));                         // mov [Ptr + n], dx
                    if (w16) l.B(0x66); if (sr is 0 or 3) l.B(sr == 0 ? 0xC4 : 0xC5); else l.B(0x0F, sr == 2 ? 0xB2 : sr == 4 ? 0xB4 : 0xB5);
                    l.B(0x05 | dst << 3).D(PtrM);
                }
                switch (nx)
                {   // join W7: the next instruction
                    case 0: l.B(0x57, 0x5E).B(0x36, 0x01, 0x35).D(Acc + 0x44); break;        // push edi; pop esi; add ss:[..], esi
                    case 1: l.B(0x9D, 0x9C, 0x58).B(0x36, 0x01, 0x05).D(Acc + 0x44); if ((fl & 0x200) == 0) l.B(0xFB); break;   // popfd; pushfd; pop eax; add ss:[..], eax; sti
                    case 2: l.B(0xFB, 0x57, 0x5E); break;                                    // sti; push edi; pop esi
                    case 3: l.B(0xE4, 0x40).B(0x36, 0x01, 0x05).D(Acc + 0x44); break;        // in al, 40h; add ss:[..], eax
                    case 4: l.B(0xE6, 0x43, 0xE4, 0x40, 0x57, 0x5E); break;                  // out 43h, al; in al, 40h; push edi; pop esi
                    case 6: l.B(ovr, 0xFF, 0x35).D(LowA).B(0x5E).B(0x36, 0x01, 0x35).D(Acc + 0x44); break;   // push Sreg:[LowA]; pop esi; add ss:[..], esi: its second access may not evict: the try is REFUSED, the interpreter needs the folded registers
                    case 5: l.B(0x8E, 0xD2, 0x57, 0x5E); break;                              // mov ss, dx; push edi; pop esi
                }
                l.B(0x47).B(0x8C, 0xC0 | sr << 3).B(0x36, 0x01, 0x05).D(Acc);               // inc edi; mov eax, Sreg; add ss:[Acc], eax
                l.B(0x36, 0x01, 0x1D).D(Acc + 0x30);                                       // add ss:[Acc + 30h], ebx
                l.B(ovr, 0x03, 0x05).D(LowA).B(0x36, 0x01, 0x05).D(Acc + 0x34);            // add eax, Sreg:[LowA]; add ss:[Acc + 34h], eax
                if (rng.Next(2) == 0) l.B(ovr, 0x01, 0x3D).D(LowA + 4);                    // add Sreg:[LowA + 4], edi
                if (sr == 2) l.B(0x57, 0x5E).B(0x36, 0x01, 0x35).D(Acc + 0x38);             // push edi; pop esi; add [..], esi
                bool far = rng.Next(3) != 0; if (far) l.Call(FarA + off);
                P32(m, Resume, l.At);
                if (j7) l.B(0xFB);
                l.B(0x89, 0xEC, 0x16, 0x1F);                                               // tail: mov esp, ebp; push ss; pop ds
                int ev = name is "sl-walk" or "j7-share" ? 2 + rng.Next(3) : rng.Next(5); uint pte = Pt + (LdtL >> 12) * 4;
                l.B(0xF6, 0xC1, (byte)(rng.Next(2) == 0 ? 3 : 1), 0x75, 0x00); uint jz = l.At;   // test cl, n; jnz over
                if (ev == 1) l.B(0x80, 0x35).D(LdtL + 8 + (rng.Next(2) == 0 ? 3u : 5u)).B(0x01);   // xor byte [descriptor 1 + 3 / + 5], 1
                if (ev == 3) l.XorMemImm(pte, LdtL ^ LdtB);
                if (ev == 4) l.AndMemImm(pte, ~0x20u);
                m[jz - 1] = (byte)(l.At - jz);
                if (ev >= 2) l.B(0xF6, 0xC1, 0x02, 0x75, 0x06).B(0x03, 0x35).D(0x1000000 + LdtL);   // test cl, 2; jnz over; add esi, [the page in the LDT's slot]
                l.DecMem(Inner); l.Jnz(it);
                if (r3) l.B(0xCD, 0x31); else l.Jmp(cont);
                new Asm(m, h31).B(0x36, 0x8B, 0x25).D(Data + 0x1D4).MovEaxImm(0x10).B(0x8E, 0xD8, 0x8E, 0xC0).Jmp(cont);
                var ff = new Asm(m, FarA + off);
                ff.B(ovr, 0x8B, 0x05).D(LowA + 8).B(0x36, 0x01, 0x05).D(Acc + 0x3C).B(0xC3);   // mov eax, Sreg:[LowA + 8]; add ss:[Acc + 3Ch], eax; ret
                x.MovEaxImm(0x10).B(0x8E, 0xD8, 0x8E, 0xC0, 0x8E, 0xD0, 0x8E, 0xE0, 0x8E, 0xE8, 0xBC).D(StackTop).B(0x68).D(0x202).B(0x9D);
                break;
            }
            case "rsl-edge":
            {   // REV-SEGLOAD: 0 / 1 a descriptor that lies on two pages which are not neighbours in RAM, its second half rewritten; 2 / 3 a far pointer whose selector is on the next page
                // (again not a neighbour); 4 / 5 the far pointer's selector is past the segment's limit in the last pass (#GP: the program ends in the handler)
                int v = rng.Next(6), sr = new[] { 0, 5 }[rng.Next(2)], ovr = sr == 0 ? 0x26 : 0x65; const uint LowA = 0x480, L1 = 0x230FC4, P2 = 0x232000, Fsd = Data + 0xF0, Pp = 0x23AFFC;
                void Ds(uint at, uint lim, uint bas, int acc, int fl) { var d = new uint[] { lim & 0xffff | bas << 16, bas >> 16 & 0xff | (uint)acc << 8 | lim & 0xf0000 | (uint)fl << 20 | bas & 0xff000000 }; for (uint b = 0; b < 8; b++) { uint la = at + b; m[la >> 12 == 0x231 ? la - 0x231000 + P2 : la] = (byte)(d[b >> 2] >> (int)(b & 3) * 8); } }
                P32(m, Pt + 0x231 * 4, P2 | 7); P32(m, Pt + 0x23B * 4, 0x23D000 | 7);
                Put8(m, Gdt + 0x38, 0xFF, 0x00, L1 & 0xff, L1 >> 8 & 0xff, L1 >> 16 & 0xff, 0x82, 0, 0); P32(m, Sys, 0x4F | Gdt << 16);
                Ds(Gdt + 0x40, 0xfffff, 0, 0x93, 0xC); 
                for (uint i = 1; i < 12; i++) Ds(L1 + i * 8, 0xfffff, Data + (i & 1) * 0x100, 0x93, 0xC);
                P32(m, Data + LowA, 0x1000); P32(m, Data + 0x100 + LowA, 0x220000); P32(m, Data + 0x10000 + LowA, 0x3000000); P32(m, Data + 0x10100 + LowA, 0x5000000);
                P32(m, Pp, 0x1111); P32(m, 0x23D000, 0x0C); P32(m, 0x23B000, 0x14); P32(m, Data + 0x1C4, 0x2222); P32(m, Data + 0x1C8, 0x0C); m[Data + 0x1C2] = 0;
                Ds(Gdt + 0x48, 0x201, 0, 0x93, 0xC);                                       // limit 201FFFh
                P32(m, 0x201FFC, 0x3333); P32(m, 0x202000, 0x0C); P32(m, Fsd, 0x40);
                x.B(0xB8).D(0x38).B(0x0F, 0x00, 0xD0).B(0xB8).D(0x40).B(0x8E, 0xE0);         // lldt; fs = flat
                x.MovMemImm(Inner, (uint)inner * 6); x.B(0xB9).D(0x3C).B(0xEB, 0x00);
                uint it = x.At;
                if (v < 2) x.B(0x8E, 0xC1 | sr << 3);
                else { x.B(0x64); if (sr == 0) x.B(0xC4); else x.B(0x0F, 0xB5); x.B(0x1D).D(v < 4 ? Pp : 0x201FFC); x.B(0x01, 0x1D).D(Acc + 8); }   // lxs ebx, fs:[..]
                x.B(ovr, 0x8B, 0x15).D(LowA).B(0x01, 0x15).D(Acc);
                x.B(0xF6, 0x05).D(Inner).B(0x03, 0x75, 0x07);                                // test byte [Inner], 3; jnz over
                if (v < 2) x.B(0x80, 0x35).D(0x231000).B(0x01); else x.B(0x80, 0x35).D(0x231000 + 0x40).B(0x01);
                if (v >= 4) x.B(0x83, 0x3D).D(Rounds).B(0x01, 0x75, 0x05).B(0xB8).D(0x48).B(0x8E, 0xE0);   // in the last round fs = the limited segment (eax = 48h only then)
                x.B(0xB8).D(0x40);
                x.DecMem(Inner); x.Jnz(it);
                break;
            }
            case "rsl-pe":
            {   // REV-SEGLOAD: MOV Sreg in one block with CR0.PE set and clear in turn, paging on all the time (a real CPU refuses that with #GP; the il does a real-mode load)
                int sr = new[] { 0, 4, 5 }[rng.Next(3)], ovr = sr == 0 ? 0x26 : sr == 4 ? 0x64 : 0x65; const uint LowA = 0x480;
                P32(m, LowA, 0x1000); P32(m, 0x100 + LowA, 0x220000);
                const uint G2 = 0x234000; for (uint i = 0; i < 0x38; i++) m[G2 + i] = m[Gdt + i];   // (the GDT above 64 KB: the remembered walk is kept only there)
                P32(m, Data + 0xE0, 0x37 | (G2 & 0xffff) << 16); P32(m, Data + 0xE4, G2 >> 16); x.B(0x0F, 0x01, 0x15).D(Data + 0xE0);
                x.B(0xFA).MovMemImm(Inner, (uint)inner * 8); x.B(0xB9).D(0x10).B(0xEB, 0x00);
                uint it = x.At;
                x.B(0x8E, 0xC1 | sr << 3).B(ovr, 0x8B, 0x15).D(LowA).B(0x01, 0x15).D(Acc);   // mov Sreg, ecx; mov edx, Sreg:[LowA]; add [Acc], edx
                x.B(0xF6, 0x05).D(Inner).B(0x03, 0x75, 0x09).B(0x0F, 0x20, 0xC0, 0x83, 0xF0, 0x01, 0x0F, 0x22, 0xC0);   // test byte [Inner], 3; jnz over; cr0 ^= PE
                x.DecMem(Inner); x.Jnz(it);
                x.B(0x0F, 0x20, 0xC0, 0x83, 0xC8, 0x01, 0x0F, 0x22, 0xC0).B(0x8E, 0xC1 | sr << 3, 0xFB);   // PE on
                break;
            }
            case "rsl-soup": case "rsl-soup2": case "j7-soup":
            {   // REV-SEGLOAD: a hot loop of 10..26 random pieces: loads of every register by every form, uses of every kind, and everything that changes what a
                // selector means between two loads: descriptor writes (straight and through another linear address), LLDT, LGDT, PTE / PDE edits with and
                // without a flush, CR3, CR0.WP, the page that shares the TLB slot. rsl-soup2: also bad selectors (a fault goes on at the tail).
                bool bad = name == "rsl-soup2", j7 = name == "j7-soup"; if (j7) bad = rng.Next(2) == 0; const uint Gdt2 = 0x234000, L1 = 0x230000, L2 = 0x233000, LB = 0x232000, Tab = 0x208000, P32T = 0x208400, P16T = 0x208800, LSel = 0x208C00, Sys2 = 0x208C10, Env = 0x208C40, Resume = 0x208C80, LowA = 0x480, KStack = 0x31F008;
                uint o1 = new[] { 0u, 0u, 0xF80u, 0xFC4u }[rng.Next(4)], o2 = rng.Next(2) == 0 ? 0u : 0x40u;
                void Ds(uint at, uint lim, uint bas, int acc, int fl) { P32(m, at, lim & 0xffff | bas << 16); P32(m, at + 4, bas >> 16 & 0xff | (uint)acc << 8 | lim & 0xf0000 | (uint)fl << 20 | bas & 0xff000000); }
                for (uint i = 0; i < 0x38; i++) m[Gdt2 + i] = m[Gdt + i];
                foreach (uint g in new[] { Gdt, Gdt2 })
                {
                    Ds(g + 0x38, 0x7F, L1 + o1, 0x82, 0); Ds(g + 0x40, 0x7F, L2 + o2, 0x82, 0);
                    for (uint i = 0; i < 4; i++) Ds(g + 0x50 + i * 8, 0xfffff, Data + 0x100 * (uint)rng.Next(8), 0x92 + rng.Next(2), 0xC);
                    Ds(g + 0x70, 0xfffff, 0, 0x93, 0xC); Ds(g + 0x78, 0x3ff, 0, 0x92, 0xC); Ds(g + 0x80, 0, 0, 0x97, 0xC);   // stacks: flat, 4 MB, expand-down above 0FFFh
                }
                P32(m, Sys, 0x8F | Gdt << 16); P32(m, Sys2, 0x8F | (Gdt2 & 0xffff) << 16); P32(m, Sys2 + 4, Gdt2 >> 16);
                for (uint i = 0; i < 16; i++) foreach (uint l in new[] { L1 + o1, L2 + o2 })
                {
                    if (i == 9) Ds(l + i * 8, 0, Data, 0x97, 0xC); else if (i == 10) Ds(l + i * 8, 0xfffff, Data, 0x91, 0xC); else if (i == 11) Ds(l + i * 8, 0xfffff, Data, 0x12, 0xC); else if (i == 12) Ds(l + i * 8, 0x483, Data, 0x93, 0x4);
                    else Ds(l + i * 8, 0xfffff, Data + 0x100 * (uint)rng.Next(8), 0x92 + rng.Next(2), 0xC);
                }
                for (uint i = 0; i < 0x1000; i++) m[LB + i] = m[L1 + i];                    // another copy of LDT 1's first page: other bases
                for (uint i = 0; i < 0x1000; i++) if ((i & 7) == ((o1 + 3) & 7)) m[LB + i] ^= 1;
                P32(m, Pd + 16, Pt | 7);                                                    // linear 1000000h.. = the same pages, other TLB tags in the same slots
                P32(m, LSel, 0x38);
                uint Sel() => bad && rng.Next(12) == 0 ? new uint[] { 0, 10 * 8 | 4, 11 * 8 | 4, 12 * 8 | 4, 0x84, 0x38, 3 }[rng.Next(7)] : rng.Next(3) == 0 ? 0x50 + 8 * (uint)rng.Next(4) : (uint)(1 + rng.Next(8)) << 3 | 4;
                uint SSel() => new uint[] { 0x10, 0x70, 0x78, 0x80 }[rng.Next(4)];
                for (uint i = 0; i < 64; i++) { P32(m, Tab + i * 4, i >= 56 ? SSel() : Sel()); uint s0 = i >= 56 ? SSel() : Sel(); P32(m, P32T + i * 8, i * 0x101); P32(m, P32T + i * 8 + 4, s0); P32(m, P16T + i * 8, i * 0x11 | s0 << 16); }
                if (j7)
                {   // join W7 (SEGLOAD x REFILL x FORMS7): + pieces 30..37 below; selectors and far pointers in the LDT's own frame, read at linear 1230800h (the LDT page's TLB slot)
                    P32(m, Pd + 32, Pt | 7);
                    for (uint i = 0; i < 8; i++) foreach (uint l in new[] { L1, LB }) { uint s0 = Sel(); P32(m, l + 0x800 + i * 4, s0); P32(m, l + 0x840 + i * 8, i * 0x111); P32(m, l + 0x844 + i * 8, s0); }
                }
                for (uint i = 0; i < 0x1000; i += 4) P32(m, Data + 0x400 + i, (uint)rng.Next() & 0x3FFFFFFF);
                for (uint n = 0x20; n < 0x28; n++) { uint st = Stubs + n * 8; m[st] = 0x36; m[st + 1] = 0xFF; m[st + 2] = 0x05; P32(m, st + 3, Cnt + (n & 0x1f) * 4); m[st + 7] = 0xCF; }
                foreach (int n in new[] { 11, 12, 13, 14 })
                {
                    uint at = Code + 0x9000 + (uint)(n - 11) * 0x80; var hx = new Asm(m, at); SetGate(m, n, at, 0x8E);
                    hx.B(0x50, 0x8B, 0x44, 0x24, 0x04).B(0x36, 0x01, 0x05).D(Acc + 4).B(0x8B, 0x44, 0x24, 0x08).B(0x36, 0x01, 0x05).D(Acc + 8).B(0x36, 0x81, 0x05).D(Acc + 12).D((uint)n << 16 | 1);
                    hx.B(0x36, 0xA1).D(Resume).B(0x89, 0x44, 0x24, 0x08).B(0x58, 0x83, 0xC4, 0x04, 0xCF);
                }
                int[] ov = { 0x26, 0x2E, 0x36, 0x3E, 0x64, 0x65 }, ds = { 0, 3, 4, 5 };
                x.B(0xBC).D(KStack).B(0xB8).D(0x38).B(0x0F, 0x00, 0xD0).B(0xBD).D(KStack);   // esp; lldt; mov ebp, KStack
                foreach (int s in ds) x.B(0xB8).D(0x0C).B(0x8E, 0xC0 | s << 3);
                x.B(0x36).MovMemImm(Inner, (uint)inner * 7 + 3); x.B(0xEB, 0x00);
                uint it = x.At;
                x.B(0x36, 0x8B, 0x0D).D(Inner).B(0x83, 0xE1, 0x07);                          // mov ecx, ss:[Inner]; and ecx, 7
                bool far = false; var ffb = new Asm(m, FarA + off); int np = 10 + rng.Next(17);
                void Load(Asm a)
                {
                    bool ss = rng.Next(7) == 0; int s = ss ? 2 : ds[rng.Next(4)], form = rng.Next(5); uint row = ss ? 7u : (uint)rng.Next(7); bool w16 = rng.Next(4) == 0;
                    if (form == 0) a.B(0x36, 0x8E, 0x04 | s << 3, 0x8D).D(Tab + row * 32);
                    else if (form == 1) a.B(0x36, 0x8B, 0x14, 0x8D).D(Tab + row * 32).B(0x8E, 0xC2 | s << 3);
                    else if (form == 2) { a.B(0x36, 0x8B, 0x14, 0x8D).D(Tab + row * 32); if (w16) a.B(0x66); a.B(0x52); if (w16) a.B(0x66); if (s >= 4) a.B(0x0F, s == 4 ? 0xA1 : 0xA9); else a.B(0x07 | s << 3); }
                    else { int r = new[] { 0, 3, 6, 7 }[rng.Next(4)]; a.B(0x36); if (w16) a.B(0x66); if (s is 0 or 3) a.B(s == 0 ? 0xC4 : 0xC5); else a.B(0x0F, s == 2 ? 0xB2 : s == 4 ? 0xB4 : 0xB5); a.B(0x04 | r << 3, 0xCD).D((w16 ? P16T : P32T) + row * 64); }
                }
                void Piece(Asm a, bool top2)
                {
                    int s = ds[rng.Next(4)], s2 = ds[rng.Next(4)]; uint o = LowA + (uint)rng.Next(16) * 4, de = L1 + o1 + (uint)(1 + rng.Next(8)) * 8, pte = Pt + ((L1 + (uint)rng.Next(2) * 0x1000) >> 12) * 4;
                    switch (j7 && rng.Next(3) == 0 ? 30 + rng.Next(9) : rng.Next(top2 ? 30 : 20))
                    {
                        case <= 7: Load(a); break;
                        case 8: a.B(ov[s], 0x03, 0x1D).D(o); break;                           // add ebx, s:[o]
                        case 9: a.B(ov[s], 0x01, 0x3D).D(o); break;                           // add s:[o], edi
                        case 10: a.B(0x8C, 0xC0 | s << 3, 0x01, 0xC3); break;                 // mov eax, s; add ebx, eax
                        case 11: if (s >= 4) a.B(0x0F, s == 4 ? 0xA0 : 0xA8); else a.B(0x06 | s << 3); a.B(0x58, 0x66, 0x01, 0xC7); break;   // push s; pop eax; add di, ax
                        case 12: a.B(ov[s], 0xD9, 0x05).D(o).B(ov[s2], 0xD9, 0x1D).D(o ^ 0x20).B(0x36, 0xD9, 0x35).D(Env).B(0x36, 0x03, 0x1D).D(Env + 0x18).B(0xDB, 0xE3); break;   // fld; fstp; fnstenv; add ebx, FDS; fninit
                        case 13: a.B(0x51, 0x56, 0x57, 0xBE).D(LowA).B(0xBF).D(LowA + 0x40).B(0xB9).D(5).B(0xFC).B(rng.Next(2) == 0 ? new[] { 0xF3, 0xA5 } : new[] { 0xF3, 0xA4 }).B(ov[s], 0xA5).B(0x5F, 0x5E, 0x59); break;   // rep movs; movsd from s:
                        case 14: a.B(0x57, 0xBF).D(LowA + 0x20).B(0x89, 0xD8, 0xAB, 0xAE).B(0x9C, 0x58, 0x25).D(0x8D5).B(0x01, 0xC3, 0x5F); break;   // stosd; scasb; pushf; pop eax; and; add ebx, eax
                        case 15: a.B(0x01, 0xFB); Load(a); a.B(0x83, 0xD3, 0x00, 0x0F, 0x90, 0xC2, 0x0F, 0xB6, 0xD2, 0x01, 0xD7); break;   // add ebx, edi; LOAD; adc ebx, 0; seto dl; movzx edx, dl; add edi, edx
                        case 16: a.B(0x39, 0xFB); Load(a); a.B(0x72, 0x01, 0x47); break;      // cmp ebx, edi; LOAD; jb +1; inc edi
                        case 17: a.B(0x0F, 0x00, 0xCA); break;                                // str edx
                        case 18: a.B(0x36, 0x80, 0x35).D((rng.Next(2) == 0 ? 0x1000000u : 0) + de + (rng.Next(3) == 0 ? 5u : 3u)).B(0x01); break;   // xor byte [descriptor + 3 / 5], 1, straight or through the other linear address
                        case 19: a.B(0x36, 0x03, 0x35).D(0x1000000 + new[] { L1, L1 + 0x1000, Gdt2 }[rng.Next(3)]); break;   // the page in the same TLB slot
                        case 20: a.B(0x36, 0x80, 0x35).D(LSel).B(0x78).B(0x36, 0x0F, 0x00, 0x15).D(LSel); break;   // the other LDT
                        case 21: a.B(0x36, 0x0F, 0x01, 0x15).D(rng.Next(2) == 0 ? Sys : Sys2); break;   // lgdt
                        case 22: a.B(0x36).XorMemImm(Pt + (L1 >> 12) * 4, L1 ^ LB); break;    // LDT 1's page moves, no flush
                        case 23: a.B(0x36).XorMemImm(Pt + (L1 >> 12) * 4, L1 ^ LB); a.B(0x36).Invlpg(L1); break;
                        case 24: a.B(0x36).AndMemImm(pte, ~0x20u); break;
                        case 25: a.B(0x36).AndMemImm(pte, ~0x20u); a.B(0x36).Invlpg(L1); break;
                        case 26: a.ReloadCr3(); break;
                        case 27: a.B(0x0F, 0x20, 0xC0, 0x35).D(0x10000).B(0x0F, 0x22, 0xC0); break;   // CR0.WP
                        case 28: a.B(0x36).XorMemImm(pte, rng.Next(2) == 0 ? 2u : 4u); break;
                        case 30: a.B(0x36, 0x03, 0x35).D(0x231E000 + (uint)rng.Next(2) * 0x1000).B(0xBA).D(rng.Next(2) == 0 ? 0x10u : 0x70u).B(0x8E, 0xD2, 0x53, 0x5F); break;   // the stack page is thrown out; mov ss, dx; push ebx; pop edi
                        case 31: if (!top2) goto case 30; a.B(0xBA).D(0x70).B(0x8E, 0xD2, 0xBC).D(0x1230F00).B(0x53, 0x5F, 0x89, 0xEC); break;   // the stack in the LDT page's slot: mov ss, dx; mov esp, ..; push ebx; pop edi; mov esp, ebp
                        case 32: a.B(0x36, 0x8E, 0x04 | s << 3, 0x8D).D(0x1000000 + L1 + 0x800); break;   // mov Sreg, ss:[1230800h + ecx * 4]
                        case 33: a.B(0x36); if (s is 0 or 3) a.B(s == 0 ? 0xC4 : 0xC5); else a.B(0x0F, s == 4 ? 0xB4 : 0xB5); a.B(0x1C, 0xCD).D(0x1000000 + L1 + 0x840); break;   // lxs ebx, ss:[1230840h + ecx * 8]
                        case 34: a.B(0x36, 0x03, 0x35).D(0x231F000).B(0x36).AndMemImm(Pt + 0x31F * 4, rng.Next(2) == 0 ? ~0x60u : ~0x40u); a.B(0xBA).D(0x10).B(0x8E, 0xD2, 0x53, 0x5F); break;   // thrown out, A / D clear, mov ss, dx; push; pop
                        case 35: a.B(0xBA).D(0x10).B(0xFA, 0x8E, 0xD2, 0xFB, 0x53, 0x5F); break;   // cli; mov ss, dx; sti; push ebx; pop edi
                        case 36: a.B(0xBA).D(0x10).B(0x68).D(0x202u | (uint)rng.Next(0x1000) & 0x8D5).B(0x8E, 0xD2, 0x9D, 0x83, 0xD3, 0x00); break;   // push flags; mov ss, dx; popfd; adc ebx, 0
                        case 38: a.B(0x36, 0x03, 0x35).D(0x231F000); Load(a); a.B(ov[s], 0xFF, 0x35).D(o).B(0x5F); break;   // the stack page is thrown out; LOAD; push s:[o] (a refused try); pop edi
                        case 37: a.B(0xBA).D(0x10).B(0x8E, 0xD2, 0xE4, 0x40, 0x01, 0xC3); break;   // mov ss, dx; in al, 40h; add ebx, eax
                        default: a.B(0x36).AndMemImm(Pd, ~0x20u); break;
                    }
                }
                for (int i = 0, rare = 0; i < np; i++)
                {
                    if (!far && rng.Next(6) == 0) { far = true; for (int j = 0; j < 5; j++) Piece(ffb, false); ffb.B(0xC3); x.Call(FarA + off); continue; }
                    if (rare < (j7 ? 6 : 3) && rng.Next(3) == 0) { x.B(0xF6, 0xC1, rng.Next(2) == 0 ? 3 : 1, 0x0F, 0x85).D(0); uint j0 = x.At; Piece(x, true); P32(m, j0 - 4, x.At - j0); rare++; } else Piece(x, false);
                }
                P32(m, Resume, x.At);
                x.B(0x89, 0xEC).B(0x36, 0x01, 0x1D).D(Acc).B(0x36, 0x01, 0x35).D(Acc + 0x18);   // tail: mov esp, ebp; sums
                x.B(0x36).DecMem(Inner); x.Jnz(it);
                x.B(0x36, 0x0F, 0x01, 0x15).D(Sys).B(0x36).OrMemImm(Pt + (L1 >> 12) * 4, 2); x.B(0x36).OrMemImm(Pt + (L2 >> 12) * 4, 2); x.B(0x36).MovMemImm(LSel, 0x38);
                x.MovEaxImm(0x10).B(0x8E, 0xD8, 0x8E, 0xC0, 0x8E, 0xD0, 0x8E, 0xE0, 0x8E, 0xE8, 0xBC).D(StackTop).B(0x68).D(0x202).B(0x9D);
                break;
            }
            case "k1-seg":
            {   // lane K1: ES / FS / GS by MOV Sreg in turn 10h / 18h / null; a read through it, an x87 load through it and FNSTENV (the operand's selector),
                // MOV r, Sreg, and in some seeds the descriptor of 18h is rewritten between loads (its base, or its accessed bit)
                const uint SelW = Data + 0x94, LowA = 0x480, Env = Data + 0xB0;
                int form = rng.Next(4), sr = new[] { 0, 4, 5 }[rng.Next(3)], ovr = sr == 0 ? 0x26 : sr == 4 ? 0x64 : 0x65;
                P32(m, SelW, 0x10); P32(m, LowA, 0x3F800000 + (uint)rng.Next(0x100)); P32(m, Data + LowA, 0x40000000 + (uint)rng.Next(0x100)); P32(m, Data + 0x100 + LowA, 0x40400000 + (uint)rng.Next(0x100));
                x.MovMemImm(Inner, (uint)inner * 4); x.B(0xEB, 0x00);
                uint it = x.At;
                x.B(0x8B, 0x0D).D(SelW).B(0x8E, 0xC1 | sr << 3);                           // mov ecx, [SelW]; mov Sreg, ecx
                if (form != 1) x.B(ovr, 0xD9, 0x05).D(LowA).B(0xDD, 0xD8, 0xD9, 0x35).D(Env).B(0x8B, 0x15).D(Env + 0x18).B(0x01, 0x15).D(Acc + 4);   // fld dword Sreg:[LowA]; fstp st0; fnstenv [Env]; add [Acc + 4], its operand selector
                x.B(ovr, 0x8B, 0x0D).D(LowA).B(0x01, 0x0D).D(Acc + 8);                     // mov ecx, Sreg:[LowA]; add [Acc + 8], ecx
                x.B(0x8C, 0xC2 | sr << 3).B(0x01, 0x15).D(Acc);                             // mov edx, Sreg; add [Acc], edx
                if (form >= 2) x.B(0x80, 0x35).D(Gdt + 0x18 + (form == 2 ? 3u : 5u)).B(0x01);   // xor byte [descriptor 18h + 3 / + 5], 1: base bit 8 / accessed
                if (rng.Next(2) == 0) x.B(0x31, 0xC9, 0x8E, 0xC1 | sr << 3);                // xor ecx, ecx; mov Sreg, ecx: null
                x.B(0x80, 0x35).D(SelW).B(0x08);                                           // 10h <-> 18h
                x.DecMem(Inner); x.Jnz(it);
                break;
            }
            case "tab-seg": case "tab-cs": case "tab-fp": case "tab-ring":
            {   // W3 fix pass (review REV-W3: its planted defect 5, no S3 record sync after S4's resume through the TABLE, was caught
                // by no program here). A hot loop in which an instruction the interpreter runs (a step of the block) changes
                // something lane S3's record holds (segment bases and selectors, the CPL, the "x87 cannot fault" bits), and the
                // code that runs next reads the record natively at once.
                //   tab-cs:   TABLE. A far JMP / RETF / far CALL / IRETD goes to another page under another CS (60h: flat as 08h;
                //             28h: base 1000h), and a far JMP comes back: MOV r, CS, PUSH CS and a read through CS on both sides.
                //   tab-ring: TABLE. IRETD to ring 3 (CS, SS, the CPL change; DS / ES / FS / GS become null), there MOV r, Sreg and
                //             CLI (#GP at CPL 3 with IOPL 0: the handler counts and skips it; or IOPL 3 and STI), INT 31h back to ring 0, MOV r, CS.
                //   tab-seg:  the same block. ES / FS / GS get selector 10h (base 0) and 18h (base Data) in turn, by POP Sreg,
                //             Lxx r, [m] or MOV Sreg, r (a helper: the seam after a helper); then MOV r, Sreg, a read and a write
                //             through the segment, PUSH Sreg.
                //   tab-fp:   the same block. FLDENV loads a status word with a pending unmasked exception in every other
                //             iteration (CR0.NE on); then FWAIT and / or MOVQ must raise #MF (the handler counts, FNCLEX, IRETD).
                // (Only a step that changes the record AND leaves its block can show a missing sync on the table path: after a step
                // that returns to Exec1 the next entry syncs anyway. Instructions in a page's last 16 bytes are in no block.)
                const uint SelW = Data + 0x94, Sw = Data + 0x98, Sw2 = Data + 0xA0, LowA = 0x480, Env = Data + 0xB0, SaveEsp = Data + 0x78, Tss = 0x6000, UStack = 0x7C000;
                int form = rng.Next(name == "tab-cs" ? 4 : 3), sr = new[] { 0, 4, 5 }[rng.Next(3)];   // ES / FS / GS
                int ovr = sr == 0 ? 0x26 : sr == 4 ? 0x64 : 0x65;
                uint alt = rng.Next(2) == 0 ? 0x60u : 0x28u, altBase = alt == 0x28 ? 0x1000u : 0;
                Put8(m, Gdt + 0x40, 0xFF, 0xFF, 0, 0, 0, 0xFA, 0xCF, 0); Put8(m, Gdt + 0x48, 0xFF, 0xFF, 0, 0, 0, 0xF2, 0xCF, 0);   // ring 3: flat code, flat data
                Put8(m, Gdt + 0x50, 0x67, 0x00, Tss & 0xff, Tss >> 8 & 0xff, Tss >> 16 & 0xff, 0x89, 0x00, 0x00);
                Put8(m, Gdt + 0x60, 0xFF, 0xFF, 0, 0, 0, 0x9B, 0xCF, 0);                   // 60h: flat code, as 08h
                P32(m, Sys, 0x67 | Gdt << 16);
                P32(m, Tss + 4, 0x7E800); P32(m, Tss + 8, 0x10);
                P32(m, SelW, 0x10);
                P32(m, LowA, 0x1111 + (uint)rng.Next(0x100)); P32(m, Data + LowA, 0x220000 + (uint)rng.Next(0x100)); P32(m, 0x1000 + LowA, 0x330000 + (uint)rng.Next(0x100));
                P32(m, Env, 0x037F); P32(m, Env + 4, 0); P32(m, Env + 8, 0xFFFF);          // control word (all masked), status word, tags (all empty)
                uint h16 = Code + 0x7000 + (uint)rng.Next(0x400), h31 = Code + 0x9000 + (uint)rng.Next(0x400), h13 = Code + 0xA000 + (uint)rng.Next(0x400);
                new Asm(m, h16).IncMem(Cnt + 0x54).B(0xDB, 0xE2, 0xCF);                    // #MF: count; fnclex; iretd
                new Asm(m, h13).IncMem(Cnt + 0x58).B(0x83, 0xC4, 0x04, 0xFF, 0x04, 0x24, 0xCF);   // #GP: count; add esp, 4; inc dword [esp] (skip the CLI); iretd
                uint lp = FarC + 0x40 + (uint)rng.Next(0x700), tp = FarD + 0x40 + (uint)rng.Next(0x700);
                // tab-cs, one seed in three: CS 28h, and the far target's Ip (its address - 1000h) IS the Ip of an instruction of the loop's own block, on
                // the same page: a resume that looks the next Ip up in the block it left (lane S3's X86_X64RESUME=2 did, without testing the address:
                // found here in the fix pass, 20 of 4000 seeds before this line made it one in three) runs the loop's code in place of the far target
                if (name == "tab-cs" && rng.Next(3) == 0) { alt = 0x28; altBase = 0x1000; tp = lp + 0x1000 + (rng.Next(2) == 0 ? 0u : 6u); }
                var l = new Asm(m, lp); var t = new Asm(m, tp);
                uint it = lp;
                l.B(0x8B, 0x35).D(Acc + 4).B(0x01, 0xC6, 0x31, 0xF7, 0x40);                // mov esi, [Acc + 4]; add esi, eax; xor edi, esi; inc eax
                for (int i = rng.Next(3); i > 0; i--) l.B(0x47);                           // inc edi
                if (name == "tab-seg")
                {
                    if (form == 0) { l.B(0xFF, 0x35).D(SelW); if (sr == 0) l.B(0x07); else l.B(0x0F, sr == 4 ? 0xA1 : 0xA9); }                 // push dword [SelW]; pop Sreg
                    else if (form == 1) { if (sr == 0) l.B(0xC4, 0x1D); else l.B(0x0F, sr == 4 ? 0xB4 : 0xB5, 0x1D); l.D(SelW - 4); }          // les / lfs / lgs ebx, [SelW - 4]
                    else l.B(0x8B, 0x0D).D(SelW).B(0x8E, 0xC1 | sr << 3);                                                                       // mov ecx, [SelW]; mov Sreg, ecx
                    l.B(0x8C, 0xC2 | sr << 3).B(0x01, 0x15).D(Acc + 4);                     // mov edx, Sreg; add [Acc + 4], edx
                    l.B(ovr, 0x8B, 0x0D).D(LowA).B(0x01, 0x0D).D(Acc + 8);                 // mov ecx, Sreg:[LowA]; add [Acc + 8], ecx
                    l.B(ovr, 0x01, 0x05).D(LowA + 4);                                      // add Sreg:[LowA + 4], eax
                    if (sr == 0) l.B(0x06); else l.B(0x0F, sr == 4 ? 0xA0 : 0xA8);         // push Sreg
                    l.B(0x5E).B(0x01, 0x35).D(Acc + 12);                                   // pop esi; add [Acc + 12], esi
                    l.B(0x80, 0x35).D(SelW).B(0x08);                                       // xor byte [SelW], 8: 10h <-> 18h
                }
                else if (name == "tab-fp")
                {
                    SetGate(m, 16, h16, 0x8E);
                    x.B(0x0F, 0x20, 0xC0, 0x83, 0xC8, 0x20, 0x0F, 0x22, 0xC0, 0x31, 0xC0);  // mov eax, cr0; or eax, 20h (NE); mov cr0, eax; xor eax, eax
                    l.B(0xD9, 0x25).D(Env);                                                // fldenv [Env]
                    if (form != 2) l.B(0x9B);                                              // fwait
                    l.B(0x42);                                                             // inc edx
                    if (form != 0) l.B(0x0F, 0x6F, 0xC1);                                  // movq mm0, mm1
                    l.B(0x01, 0x15).D(Acc + 4);                                            // add [Acc + 4], edx
                    l.B(0x80, 0x35).D(Env + 4).B(0x84).B(0x80, 0x35).D(Env).B(0x04);       // xor byte [Env + 4], 84h (ES + ZE); xor byte [Env], 4 (ZM unmasked with it)
                }
                else if (name == "tab-cs")
                {
                    P32(m, Sw, tp - altBase); P32(m, Sw + 4, alt);
                    if (form == 0) l.B(0xFF, 0x2D).D(Sw);                                                                                       // jmp far [Sw]
                    else if (form == 1) l.B(0xFF, 0x35).D(Sw + 4).B(0xFF, 0x35).D(Sw).B(0xCB);                                                  // push dword [Sw + 4]; push dword [Sw]; retf
                    else if (form == 2) l.B(0xFF, 0x1D).D(Sw);                                                                                  // call far [Sw]
                    else l.B(0x9C).B(0xFF, 0x35).D(Sw + 4).B(0xFF, 0x35).D(Sw).B(0xCF);                                                         // pushfd; push dword [Sw + 4]; push dword [Sw]; iretd
                    P32(m, Sw2, l.At); P32(m, Sw2 + 4, 0x08);
                    if (form == 2) t.B(0x83, 0xC4, 0x08);                                  // (the far CALL's return address) add esp, 8
                    t.B(0x8C, 0xCA).B(0x01, 0x15).D(Acc + 4);                              // mov edx, cs; add [Acc + 4], edx
                    t.B(0x0E, 0x59).B(0x01, 0x0D).D(Acc + 8);                              // push cs; pop ecx; add [Acc + 8], ecx
                    t.B(0x2E, 0x8B, 0x35).D(LowA).B(0x01, 0x35).D(Acc + 12);               // mov esi, cs:[LowA]; add [Acc + 12], esi
                    t.B(0x43);                                                             // inc ebx
                    t.B(0xFF, 0x2D).D(Sw2);                                                // jmp far [Sw2]: back under CS 08h
                    l.B(0x8C, 0xCA).B(0x01, 0x15).D(Data + 0xC0);                             // mov edx, cs; add [Data + C0h], edx
                    l.B(0x2E, 0x8B, 0x35).D(LowA).B(0x01, 0x35).D(Data + 0xC4);               // mov esi, cs:[LowA]; add [Data + C4h], esi
                }
                else
                {
                    SetGate(m, 0x31, h31, 0xEE); SetGate(m, 13, h13, 0x8E);
                    x.B(0xC6, 0x05).D(Gdt + 0x55).B(0x89);                                 // (the TSS: not busy)
                    x.MovEaxImm(0x50).B(0x0F, 0x00, 0xD8);                                 // ltr ax
                    l.B(0x89, 0x25).D(SaveEsp);                                            // mov [SaveEsp], esp
                    l.B(0x6A, 0x4B).B(0x68).D(UStack).B(0x68).D(form == 2 ? 0x3002u : 0x002u).B(0x6A, 0x43).B(0x68).D(tp).B(0xCF);   // push ss3, esp3, eflags, cs3, eip3; iretd
                    // (IF off on the way in: DS is null in ring 3 until it is loaded, and the interrupt stubs use DS. form 2: IOPL 3, so ring 3 may STI after that)
                    uint cont = l.At;
                    t.B(0x8C, 0xC2, 0x8C, 0xD9, 0x8C, 0xCE, 0x8C, 0xD7);                    // mov edx, es; mov ecx, ds; mov esi, cs; mov edi, ss
                    if (form == 1) t.B(0x0F, 0xA8, 0x5B);                                  // push gs; pop ebx
                    t.MovEaxImm(0x4B).B(0x8E, 0xD8, 0x8E, 0xC0);                           // ds = es = the ring 3 data segment
                    if (form == 2) t.B(0xFB);                                              // sti (interrupts in ring 3: a stack switch)
                    t.B(0x01, 0x15).D(Acc + 4).B(0x01, 0x0D).D(Acc + 8).B(0x01, 0x35).D(Acc + 12).B(0x01, 0x3D).D(Data + 0xC0);
                    if (form != 2) t.B(0xFA);                                              // cli: #GP at CPL 3 (IOPL 0)
                    t.B(0x43);                                                             // inc ebx
                    t.B(0xCD, 0x31);                                                       // int 31h
                    var hh = new Asm(m, h31);
                    hh.B(0x8C, 0xCA).B(0x01, 0x15).D(Data + 0xC4);                            // mov edx, cs; add [Data + C4h], edx
                    hh.B(0x8B, 0x25).D(SaveEsp).MovEaxImm(0x10).B(0x8E, 0xD8, 0x8E, 0xC0).Jmp(cont);
                    l.B(0x68).D(0x202).B(0x9D);                                            // cont: IF on again
                }
                l.B(0x40);                                                                 // inc eax
                l.DecMem(Inner); l.Jnz(it);
                l.JmpMem(Back);
                x.MovMemImm(Inner, (uint)inner * 8);
                x.MovMemImm(Back, x.At + 10 + 5);
                x.Jmp(it);
                x.B(0x01, 0x05).D(Acc);                                                    // add [Acc], eax
                break;
            }
            case "cslim": case "cslimhot": case "shdsr": case "pe-lim":
            {   // W3B-B1-dos. The loop and its far function run under CS 08 (flat, 4 GB) and under CS 38 (base cb, a byte-granular
                // limit) in turn: the same physical code, compiled, published and chained under the flat segment first. The limit
                // is drawn from the seed: inside the function's first instruction, before its RET, before the function, exactly at
                // the end of the function's page, or pages beyond. Where the limit cuts the function the interpreter raises #GP
                // (handler 13: add 10000h to [Acc], restore ESP, go on in main); a chain or link taken without the limit test runs
                // the function through. Edge kinds: CALL rel + RET (a computed chain back) or JMP rel there and back (static chains).
                // cslimhot: the limited segment runs the loop FIRST in every round (its blocks are compiled under the limit).
                const uint Hnd = 0x7400, SaveEsp = Data + 0x30, Resume = Data + 0x34;
                bool jmp = rng.Next(2) == 0, same = rng.Next(4) == 0;
                uint cb = Code + (rng.Next(2) == 0 ? 0u : 0x10u * (uint)rng.Next(0x100));
                uint lp = Code + 0x4000 + (uint)rng.Next(0x700);
                uint f = same ? (lp & ~0xfffu) + 0xC00 + (uint)rng.Next(0x300) : FarA + off;
                if (name == "pe-lim") f = FarA + 0xFF0 + (uint)rng.Next(jmp ? 2 : 6);   // PE200: the function lies in the last 16 bytes of its page (its RET may be the page's last byte); the limits below then cut it there
                if (rvLimFall) f = FarA + 0xFF6 + (rng.Next(4) == 0 ? 2u : 0u);   // REV-PE200
                uint fI = f - cb;
                uint pageEnd = (f | 0xfff) - cb;
                uint lim = rng.Next(7) switch { 0 => fI + 3, 1 => fI + 9, 2 => fI - 1, 3 => pageEnd, 4 => pageEnd + 0x2000, 5 => pageEnd - 1, _ => pageEnd + 1 };
                byte[] d = { (byte)lim, (byte)(lim >> 8), (byte)cb, (byte)(cb >> 8), (byte)(cb >> 16), 0x9B, (byte)(0x40 | lim >> 16 & 15), (byte)(cb >> 24) };
                Array.Copy(d, 0, m, Gdt + 0x38, 8);
                P32(m, Sys, 0x3f | Gdt << 16);                                             // (the GDT limit covers selector 38)
                var hd = new Asm(m, Hnd);
                hd.AddMemImm(Acc, 0x10000).B(0x8B, 0x25).D(SaveEsp).B(0x68).D(0x202).B(0x9D).B(0x6A, 0x08).B(0xFF, 0x35).D(Resume).B(0xCB);
                P32(m, Idt + 13 * 8, (Hnd & 0xffff) | 0x08 << 16); P32(m, Idt + 13 * 8 + 4, 0x8E00 | Hnd & 0xffff0000);
                var l = new Asm(m, lp);
                l.MovMemImm(Inner, (uint)inner);
                l.B(0xEB, 0x00);
                uint it = l.At;
                var t = new Asm(m, f);
                t.AddMemImm(Acc, 1);
                if (jmp) { l.Jmp(f); t.Jmp(l.At); } else { l.Call(f); t.B(0xC3); }
                l.B(0x40);                                                                 // inc eax
                if (name == "shdsr")
                {   // W3B-B1-dos (X86_X64DOS=sr, shd): SHLD / SHRD r32, r32, imm8 with drawn counts, their flags read three ways
                    // (PUSHFD, ADC, JNC), and MOV r32 / r16, Sreg of CS (08 or 38 by phase), DS, SS.
                    int c1 = rng.Next(3) == 0 ? 1 : 1 + rng.Next(31), c2 = rng.Next(3) == 0 ? 1 : 1 + rng.Next(31), c3 = 1 + rng.Next(31);
                    l.B(0xA1).D(Acc).B(0x8B, 0x15).D(Inner);                               // mov eax, [Acc]; mov edx, [Inner]
                    l.B(0x69, 0xF0).D(0x9E3779B1);                                         // imul esi, eax, 9E3779B1h
                    l.B(0x0F, 0xA4, 0xC2, (byte)c1);                                       // shld edx, eax, c1
                    l.B(0x9C, 0x59).B(0x01, 0x0D).D(Acc).B(0x01, 0x15).D(Acc);             // pushfd; pop ecx; add [Acc], ecx; add [Acc], edx
                    l.B(0x0F, 0xAC, 0xD0, (byte)c2);                                       // shrd eax, edx, c2
                    l.B(0x11, 0x05).D(Acc);                                                // adc [Acc], eax
                    l.B(0x0F, 0xAC, 0xF3, (byte)c3);                                       // shrd ebx, esi, c3
                    l.B(0x73, 0x06).B(0x01, 0x1D).D(Acc);                                  // jnc +6; add [Acc], ebx
                    l.B(0x0F, 0xA4, 0xDB, (byte)c3);                                       // shld ebx, ebx, c3
                    l.B(0x9C, 0x59).B(0x01, 0x0D).D(Acc).B(0x01, 0x1D).D(Acc);             // pushfd; pop ecx; add [Acc], ecx; add [Acc], ebx
                    l.B(0x8C, 0xCB).B(0x01, 0x1D).D(Acc);                                  // mov ebx, cs; add [Acc], ebx
                    l.B(0x66, 0x8C, 0xD9).B(0x01, 0x0D).D(Acc);                            // mov cx, ds; add [Acc], ecx
                    l.B(0x8C, 0xD2).B(0x01, 0x15).D(Acc);                                  // mov edx, ss; add [Acc], edx
                }
                l.DecMem(Inner); l.Jnz(it);
                l.B(0xCB);                                                                 // retf
                x.B(0x89, 0x25).D(SaveEsp);                                                // mov [SaveEsp], esp
                for (int ph = 0; ph < 2; ph++)
                {
                    bool limited = (ph == 1) != (name == "cslimhot");   // (shdsr: as cslim)
                    x.MovMemImm(Resume, x.At + 10 + 7);
                    if (limited) x.B(0x9A).D(lp - cb).B(0x38, 0x00); else x.B(0x9A).D(lp).B(0x08, 0x00);
                }
                break;
            }
            case "skipon":
            {   // W3B-B1-dos fix pass (review finding 1). CS 38 = base 0 with a limit under 4 GB that covers everything: the same Ip
                // under both segments. The loop leaves the limited CS with JMP FAR 08:next (an interpreter step that lands on the
                // block's own next instruction: lane S4-link resumes the run and turns chaining ON), calls the function (a chain into
                // its entry; an interpreter step inside it ends the run's native stretch IN the chained block), and goes back with
                // JMP FAR [ptr] (08 or 38 by phase). With X86_X64DOS=skip and no lim, a run that began under CS 38 took skip's early
                // out; its first chain after the far jump is into the entry that was the last chained entry of the flat phase.
                const uint Hnd = 0x7400, SaveEsp = Data + 0x30, Resume = Data + 0x34, Ptr = Data + 0x38;
                bool jmp = rng.Next(2) == 0, same = rng.Next(3) == 0;
                uint lp = Code + 0x4000 + (uint)rng.Next(0x700);
                uint f = same ? (lp & ~0xfffu) + 0xC00 + (uint)rng.Next(0x300) : FarA + off;
                byte[] d = { 0xFE, 0xFF, 0, 0, 0, 0x9B, 0xCF, 0 };                         // base 0, limit FFFFEFFFh (page-granular)
                Array.Copy(d, 0, m, Gdt + 0x38, 8);
                P32(m, Sys, 0x3f | Gdt << 16);
                var hd = new Asm(m, Hnd);
                hd.AddMemImm(Acc, 0x10000).B(0x8B, 0x25).D(SaveEsp).B(0x68).D(0x202).B(0x9D).B(0x6A, 0x08).B(0xFF, 0x35).D(Resume).B(0xCB);
                P32(m, Idt + 13 * 8, (Hnd & 0xffff) | 0x08 << 16); P32(m, Idt + 13 * 8 + 4, 0x8E00 | Hnd & 0xffff0000);
                var l = new Asm(m, lp);
                l.MovMemImm(Inner, (uint)inner);
                l.B(0xEB, 0x00);
                uint it = l.At;
                if (rng.Next(4) != 0) l.B(0xEA).D(l.At + 7).B(0x08, 0x00);                 // jmp far 08:next
                l.B(0x40);                                                                 // inc eax
                var t = new Asm(m, f);
                t.AddMemImm(Acc, 1);
                int stepIn = rng.Next(3);
                if (stepIn != 0) t.B(0xB1, (byte)rng.Next(40)).B(0x0F, 0xA5, 0xC2).B(0x01, 0x15).D(Acc);   // mov cl, n; shld edx, eax, cl (the interpreter's); add [Acc], edx
                if (stepIn == 2) t.B(0x40);
                if (jmp) { l.Jmp(f); t.Jmp(l.At); } else { l.Call(f); t.B(0xC3); }
                if (rng.Next(3) == 0) l.B(0x0F, 0xA5, 0xC2).B(0x01, 0x15).D(Acc);          // (a step in the loop too)
                l.B(0xFF, 0x2D).D(Ptr);                                                    // jmp far [Ptr]
                P32(m, Ptr, l.At);
                l.B(0x40);
                l.DecMem(Inner); l.Jnz(it);
                l.B(0xCB);                                                                 // retf
                x.B(0x89, 0x25).D(SaveEsp);                                                // mov [SaveEsp], esp
                int order = rng.Next(16);
                for (int ph = 0; ph < 4; ph++)
                {
                    bool limited = ph == 0 ? false : ph == 1 ? true : (order >> ph & 1) != 0;
                    x.MovMemImm(Ptr + 4, limited ? 0x38u : 0x08u);
                    x.MovMemImm(Resume, x.At + 10 + 7);
                    x.B(0x9A).D(lp).B((byte)(limited ? 0x38 : 0x08), 0x00);
                }
                break;
            }
            case "rvlim": case "rvtop": case "rvnopg":
            {   // REV-B1 (adversarial review of lane B1-dos): limit edges at every byte of the loop and the function, a wrapping or
                // unaligned CS base (also page-granular limits), CR3 reload / INVLPG while running under (or past) the limit, far
                // jumps between two selectors of the same base with different limits, CLI / STI / POPFD around the edge, a function
                // on a page the fetch cache never holds (A1000h), a function that runs over a page end.
                const uint Hnd = 0x7400, SaveEsp = Data + 0x30, Resume = Data + 0x34;
                int v = rng.Next(6);
                bool jmp = rng.Next(2) == 0, same = rng.Next(3) == 0 && v < 4;
                uint lp = Code + 0x4000 + (uint)rng.Next(0x700);
                uint cb = rng.Next(6) switch { 0 => 0u, 1 => 0xFFF00000u + (uint)rng.Next(0x1000), 2 => 0x00110000u + (uint)rng.Next(0x1000), 3 => Code, _ => Code + (uint)rng.Next(0x1000) };
                if (name == "rvtop") { cb = (lp & ~0xfffu) + 0x1000 + (uint)(rng.Next(3) == 0 ? 0 : rng.Next(0x1000)); same = rng.Next(4) != 0 && v < 4; }   // the loop's page is the last (or last but one) page of the Ip space
                if (name == "rvnopg") x.B(0x0F, 0x20, 0xC0, 0x25).D(0x7FFFFFFF).B(0x0F, 0x22, 0xC0);   // paging off
                uint f = same ? (lp & ~0xfffu) + 0xC00 + (uint)rng.Next(0x300) : v == 4 ? 0xA1000 + off : v == 5 ? FarA + 0xFD0 + (uint)rng.Next(0x20) : FarA + off;
                var l = new Asm(m, lp);
                l.MovMemImm(Inner, (uint)inner);
                l.B(0xEB, 0x00);
                uint it = l.At;
                if (v == 3) l.B(0xFA, 0x40, 0xFB);                                         // cli; inc eax; sti
                if (v == 2) { l.B(0xEA).D(l.At + 6 - cb).B(0x40, 0x00); }                  // jmp far 40:next
                uint back;
                if (jmp) { l.Jmp(f); back = l.At; } else { l.Call(f); back = l.At; }
                if (v == 2) { l.B(0xEA).D(l.At + 6 - cb).B(0x38, 0x00); }                  // jmp far 38:next
                if (v == 3) l.B(0x9C, 0x9D);                                               // pushfd; popfd
                l.B(0x40);                                                                 // inc eax
                if (v == 1 && rng.Next(2) == 0) { l.B(0x50); l.ReloadCr3(); l.B(0x58); }
                l.DecMem(Inner); l.Jnz(it);
                l.B(0xCB);                                                                 // retf
                uint lEnd = l.At;
                var t = new Asm(m, f);
                if (v == 1) { int w = rng.Next(3); if (w == 0) { t.B(0x50); t.ReloadCr3(); t.B(0x58); } else if (w == 1) t.Invlpg(f); else t.Invlpg(lp); }
                t.AddMemImm(Acc, 1);
                if (v == 5) { uint to = (f | 0xfff) + 1 + (uint)rng.Next(8) - 4; while (t.At < to) t.B(0x90); t.AddMemImm(Acc, 0x100); }
                for (int i = rng.Next(4); i > 0; i--) t.B(0x90);
                if (jmp) t.Jmp(back); else t.B(0xC3);
                uint tEnd = t.At;
                uint Lim()
                {
                    uint L = rng.Next(9) switch
                    {
                        0 or 1 => f - cb + (uint)rng.Next((int)(tEnd - f) + 4) - 2,
                        2 => lp - cb + (uint)rng.Next((int)(lEnd - lp) + 4) - 2,
                        3 => back - cb + (uint)rng.Next(3) - 1,
                        4 => (f | 0xfff) - cb + (uint)rng.Next(3) - 1,
                        5 => (lp | 0xfff) - cb + (uint)rng.Next(3) - 1,
                        6 => (tEnd | 0xfff) - cb + (uint)rng.Next(3) - 1,
                        7 => (f | 0xfff) - cb + 0x1000u * (uint)(1 + rng.Next(3)),
                        _ => Math.Max(f, lEnd) - cb + (uint)rng.Next(0x40),
                    };
                    return L;
                }
                void Desc(uint at, uint L)
                {
                    uint raw; int g;
                    if (L <= 0xFFFFF) { raw = L; g = 0x40; }
                    else { uint k = L >> 12; if ((L & 0xfff) != 0xfff && k > 0 && rng.Next(2) == 0) k--; raw = k; g = 0xC0; }
                    byte[] d = { (byte)raw, (byte)(raw >> 8), (byte)cb, (byte)(cb >> 8), (byte)(cb >> 16), 0x9B, (byte)(g | (int)(raw >> 16 & 15)), (byte)(cb >> 24) };
                    Array.Copy(d, 0, m, at, 8);
                }
                Desc(Gdt + 0x38, Lim()); Desc(Gdt + 0x40, Lim());
                P32(m, Sys, 0x47 | Gdt << 16);
                var hd = new Asm(m, Hnd);
                hd.AddMemImm(Acc, 0x10000).B(0x8B, 0x25).D(SaveEsp).B(0x68).D(0x202).B(0x9D).B(0x6A, 0x08).B(0xFF, 0x35).D(Resume).B(0xCB);
                P32(m, Idt + 13 * 8, (Hnd & 0xffff) | 0x08 << 16); P32(m, Idt + 13 * 8 + 4, 0x8E00 | Hnd & 0xffff0000);
                P32(m, Idt + 14 * 8, (Hnd & 0xffff) | 0x08 << 16); P32(m, Idt + 14 * 8 + 4, 0x8E00 | Hnd & 0xffff0000);
                x.B(0x89, 0x25).D(SaveEsp);                                                // mov [SaveEsp], esp
                int order = 1 + rng.Next(7);
                for (int ph = 0; ph < 3; ph++)
                {
                    bool limited = (order >> ph & 1) != 0 || v == 2;
                    x.MovMemImm(Resume, x.At + 10 + 7);
                    if (limited) x.B(0x9A).D(lp - cb).B(v == 2 && (order >> ph & 1) == 0 ? 0x40 : 0x38, 0x00); else x.B(0x9A).D(lp).B(0x08, 0x00);
                }
                break;
            }
            case "rvops":
            {   // REV-B1: SHLD / SHRD in every form (imm r32,r32 with every register pair and count 0..255; 16-bit; by CL; memory)
                // and MOV r / m, Sreg (every segment register, 16 and 32 bits), each followed by one reader of the flags.
                int[] sels = { 0x10, 0x18, 0x30, 0x00 };
                x.MovEaxImm((uint)sels[rng.Next(4)]).B(0x8E, 0xE0); x.MovEaxImm((uint)sels[rng.Next(4)]).B(0x8E, 0xE8);
                x.MovMemImm(Inner, (uint)inner);
                x.B(0xEB, 0x00);
                uint it = x.At;
                x.B(0xA1).D(Acc).B(0x69, 0xF0).D(0x9E3779B1).B(0x69, 0xF8).D(0x85EBCA6B).B(0x8B, 0x15).D(Inner).B(0x69, 0xDE).D(0xC2B2AE35).B(0x89, 0xFD, 0x31, 0xDD);
                int[] rms = { 0, 1, 2, 3, 5, 6, 7 }; int[] cnts = { 0, 1, 1, 2, 15, 16, 17, 30, 31, 31, 32, 33, 63, 255 };
                for (int n = 6 + rng.Next(8); n > 0; n--)
                {
                    int ty = rng.Next(11), rm = rms[rng.Next(7)], rg = rng.Next(8), b1 = rng.Next(2) == 0 ? 0xA4 : 0xAC;
                    int cnt = rng.Next(3) == 0 ? rng.Next(256) : cnts[rng.Next(cnts.Length)];
                    if (ty <= 5) x.B(0x0F, b1, 0xC0 | rg << 3 | rm, cnt);
                    else if (ty == 6) x.B(0x66, 0x0F, b1, 0xC0 | rg << 3 | rm, cnt);
                    else if (ty == 7) x.B(0xB1, cnt, 0x0F, b1 + 1, 0xC0 | rg << 3 | rm);
                    else if (ty == 8) x.B(0x0F, b1, 0x05 | rg << 3).D(Data + 0x40).B(cnt);
                    else
                    {
                        int sr = rng.Next(6), w = rng.Next(4);
                        if (w == 0) x.B(0x66, 0x8C, 0xC0 | sr << 3 | rm); else if (w == 1) x.B(0x8C, 0x05 | sr << 3).D(Data + 0x44); else x.B(0x8C, 0xC0 | sr << 3 | rm);
                    }
                    int cc = rng.Next(16);
                    switch (rng.Next(8))
                    {
                        case 0: x.B(0x9C, 0x59, 0x01, 0x0D).D(Acc); break;                           // pushfd; pop ecx; add [Acc], ecx
                        case 1: x.B(0x70 + cc, 0x06, 0x01, 0x1D).D(Acc); break;                      // jcc +6; add [Acc], ebx
                        case 2: x.B(0x0F, 0x90 + cc, 0xC1, 0x0F, 0xB6, 0xC9, 0x01, 0x0D).D(Acc); break; // setcc cl; movzx ecx, cl; add [Acc], ecx
                        case 3: x.B(0x11, 0x05).D(Acc); break;                                       // adc [Acc], eax
                        case 4: x.B(0x0F, 0x40 + cc, 0xCE, 0x01, 0x0D).D(Acc); break;                // cmovcc ecx, esi; add [Acc], ecx
                        case 5: x.B(0x43, 0x9C, 0x59, 0x01, 0x0D).D(Acc); break;                     // inc ebx; pushfd; pop ecx; add [Acc], ecx
                        case 6: x.B(0x9F, 0x01, 0x05).D(Acc); break;                                 // lahf; add [Acc], eax
                        default: break;
                    }
                    x.B(0x01, 0x05 | rm << 3).D(Acc);                                                // add [Acc], rm
                }
                x.DecMem(Inner); x.Jnz(it);
                break;
            }
            case "gate-ro":
            {   // GATE200: main JMPs to t1, t1 JMPs through memory (a computed target: never one region with it; t1 uses DS only) to t2 on another page, which reads and WRITES
                // through FS. Round 1: FS = 10h (flat, writable): t2 becomes hot, specialised on FS, and published. Then FS = 38h: the
                // same base and limit, READ-ONLY. In round 2 the write through FS is a #GP (the image's handler halts). A chain t1 -> t2
                // that does not test "FS is usable for a write" (planted error X86_X64GATEMUT=ok) runs t2's native store instead.
                Put8(m, Gdt + 0x38, 0xFF, 0xFF, 0, 0, 0, 0x91, 0xCF, 0);
                P32(m, Sys, 0x67 | Gdt << 16);
                P32(m, Tmp, 5);
                var t1 = new Asm(m, FarA + off); var t2 = new Asm(m, FarB + off);
                x.MovMemImm(Inner, (uint)inner * 2);
                x.B(0xEB, 0x00);
                uint it = x.At;
                x.Jmp(FarA + off);                                                         // (the first byte of t1: t1.At is past its code by now)
                uint back = x.At;
                P32(m, Slot, t2.At);
                t1.B(0x40); t1.JmpMem(Slot);                                               // inc eax; jmp [Slot] (= t2)
                t2.B(0x64, 0x8B, 0x15).D(Tmp); t2.B(0x64, 0x01, 0x15).D(Acc); t2.Jmp(back);   // mov edx, fs:[Tmp]; add fs:[Acc], edx; jmp back
                x.B(0x43);                                                                 // inc ebx
                x.DecMem(Inner); x.Jnz(it);
                x.B(0x89, 0xC6).MovEaxImm(0x38).B(0x8E, 0xE0, 0x89, 0xF0);                  // mov esi, eax; mov eax, 38h; mov fs, ax; mov eax, esi
                break;
            }
            case "gate-spm":
            {   // GATE200: as ssflip, but the stack user is t2, reached by a chain from t1 (registers only: no specialisation). ONE LSS
                // site loads a 32-bit stack segment in one round and a 16-bit one (same base and limit) in the next. t2 is compiled
                // and published under the 32-bit stack. Under the 16-bit one a chain t1 -> t2 that does not test the stack size
                // (planted error X86_X64GATEMUT=spm) pushes through ESP (31F004h) where the CPU pushes through SP (0F004h).
                Put8(m, Gdt + 0x38, 0xFF, 0xFF, 0, 0, 0, 0x93, 0x8F, 0);
                P32(m, Sys, 0x67 | Gdt << 16);
                const uint PS2 = Data + 0x90;
                P32(m, PS2, 0x0031F008); m[PS2 + 4] = 0x10;
                var t1 = new Asm(m, FarA + off); var t2 = new Asm(m, FarB + off);
                x.MovMemImm(Inner, (uint)inner * 2);
                x.B(0xEB, 0x00);
                uint it = x.At;
                x.B(0x0F, 0xB2, 0x25).D(PS2);                                              // lss esp, [PS2]
                x.Jmp(FarA + off);                                                         // (the first byte of t1: t1.At is past its code by now)
                uint back = x.At;
                t1.B(0x40); t1.Jmp(t2.At);                                                 // inc eax; jmp t2
                t2.B(0x50, 0x5A, 0x53); t2.Jmp(back);                                      // push eax; pop edx; push ebx (stays on the stack); jmp back
                x.B(0x01, 0x15).D(Acc + 4);                                                // add [Acc + 4], edx
                x.B(0x8B, 0x0D).D(0x31F004); x.B(0x01, 0x0D).D(Acc + 8);                   // mov ecx, [31F004h]; add [Acc + 8], ecx
                x.B(0x8B, 0x0D).D(0x00F004); x.B(0x01, 0x0D).D(Acc + 12);                  // mov ecx, [0F004h]; add [Acc + 12], ecx
                x.B(0x43, 0x43);                                                           // inc ebx; inc ebx
                x.DecMem(Inner); x.Jnz(it);
                x.B(0x80, 0x35).D(PS2 + 4).B(0x28);                                        // xor byte [PS2 + 4], 28h: selector 10h <-> 38h
                break;
            }
            case "rg-base": case "rg-lim": case "rg-ed": case "rg-null": case "rg-inl": case "rg-smc": case "rg-remap": case "rg-pgoff": case "rg-ptea": case "rg-ss":
            {   // REV-GATE200 (review of S200 row 3, X86_X64GATE). One frame, ten traps. main -> t1 (DS only) -> t2a (DS + FS) -> t2b (FS + ES)
                // -> main, every edge a COMPUTED jump (JMP [mem]: never merged into one region), so t1 -> t2a and t2a -> t2b are chains
                // between blocks of different segment specialisations. Every 4th iteration of the inner loop ONE thing changes:
                //   rg-base  FS 10h <-> 30h (base 1000h)            rg-lim  FS 10h <-> 38h (limit 1FFFFFh: the reads fault, #GP)
                //   rg-ed    FS 10h <-> 40h (expand-down: #GP)      rg-null FS 10h <-> 0 (#GP)
                //   rg-inl   one of the four, and the FS load is INSIDE t1 (a helper in the very native run that then chains)
                //   rg-smc   t2a's own immediate is rewritten       rg-remap t2a's linear page maps FarB <-> FarD (CR3 reload)
                //   rg-pgoff paging off <-> on (linear Lin is physical Lin without paging: a third t2a)
                //   rg-ptea  the accessed bit of t2a's PTE is cleared (CR3 reload); main adds the PTE into the sums
                //   rg-ss    t1 loads SS with a 32-bit / a 16-bit stack segment (same base and limit) right before its jump; t2a pushes
                // The #GP handler counts and skips the 7-byte faulting load, so a run goes on and every later use is compared too.
                Put8(m, Gdt + 0x38, 0xFF, 0x01, 0, 0, 0, 0x92, 0xC0, 0);                    // data, base 0, limit 1FFFFFh, not yet accessed
                Put8(m, Gdt + 0x40, 0xFF, 0x02, 0, 0, 0, 0x97, 0xC0, 0);                    // expand-down data, base 0, valid above 2FFFFFh
                Put8(m, Gdt + 0x48, 0xFF, 0xFF, 0, 0, 0, 0x93, 0x8F, 0);                    // 16-bit stack, base 0, limit 4 GB
                P32(m, Sys, 0x67 | Gdt << 16);
                var gp = new Asm(m, Code + 0x9000);
                gp.B(0x83, 0x05).D(Acc + 8).B(0x01).B(0x83, 0xC4, 0x04).B(0x83, 0x04, 0x24, 0x07).B(0xCF);   // add dword [Acc + 8], 1; add esp, 4; add dword [esp], 7; iretd
                SetGate(m, 13, Code + 0x9000, 0x8E);
                uint sel2 = name switch { "rg-base" => 0x30u, "rg-lim" => 0x38u, "rg-ed" => 0x40u, "rg-null" => 0u, "rg-inl" => new uint[] { 0x30, 0x38, 0x40, 0 }[rng.Next(4)], _ => 0x10u };
                bool fsProg = sel2 != 0x10, inl = name == "rg-inl" || fsProg && rng.Next(3) == 0;
                bool viaLin = name is "rg-remap" or "rg-pgoff" or "rg-ptea";
                const uint S1 = Slot + 0x40, S2 = Slot + 0x44, S3 = Slot + 0x48, SelV = Data + 0x40, PS2 = Data + 0x90, Sum = Data + 0x50;   // (Acc + 16 / + 20 are the loop counters)
                uint pte = Pt + (Lin >> 12) * 4;
                P32(m, Tmp, 5); P32(m, Tmp + 8, 9); P32(m, Tmp + 0x1000, 0x900); P32(m, Tmp + 0x1008, 0x70000);
                P32(m, SelV, fsProg ? sel2 : 0x10);                                         // (the first iteration toggles: FS = 10h for the first four, then the other one)
                uint offB = 0x10 + (uint)rng.Next(0xE00);
                uint t2aPhys = FarB + off, t2bAt = FarC + offB, t2aLin = viaLin ? Lin + off : t2aPhys;
                if (viaLin) P32(m, pte, FarB | 7);
                P32(m, S1, t2aLin); P32(m, S2, t2bAt);
                var t1 = new Asm(m, FarA + off);
                t1.B(0x8B, 0x0D).D(Tmp + 4);                                               // mov ecx, [Tmp + 4]
                if (inl) { t1.B(0x8B, 0x35).D(SelV); t1.B(0x8E, 0xE6); }                   // mov esi, [SelV]; mov fs, si
                if (name == "rg-ss") t1.B(0x8E, 0x15).D(SelV);                             // mov ss, [SelV]
                t1.B(0x40); t1.JmpMem(S1);                                                 // inc eax; jmp [S1] (= t2a)
                uint immAt = 0;
                void T2a(uint at, uint add)
                {
                    var a = new Asm(m, at);
                    a.B(0xBA).D(0x01000000);                                               // mov edx, 1000000h
                    a.B(0x64, 0x8B, 0x15).D(Tmp);                                          // mov edx, fs:[Tmp]   (7 bytes)
                    a.B(0x01, 0x15).D(Acc);                                                // add [Acc], edx
                    if (at == t2aPhys) immAt = a.At + 2;
                    a.B(0x81, 0xC3).D(add);                                                // add ebx, imm32
                    if (name == "rg-ss") a.B(0x50, 0x5A, 0x53, 0x5F);                      // push eax; pop edx; push ebx; pop edi
                    a.JmpMem(S2);
                }
                T2a(t2aPhys, 1);
                if (viaLin) { T2a(FarD + off, 0x100); if (name == "rg-pgoff") T2a(Lin + off, 0x10000); }
                var t2b = new Asm(m, t2bAt);
                t2b.B(0xBE).D(0x02000000);                                                 // mov esi, 2000000h
                t2b.B(0x64, 0x8B, 0x35).D(Tmp + 8);                                        // mov esi, fs:[Tmp + 8]   (7 bytes)
                t2b.B(0x26, 0x01, 0x35).D(Acc + 4);                                        // add es:[Acc + 4], esi
                t2b.JmpMem(S3);
                if (name == "rg-ss") { P32(m, PS2, 0x0031F008); m[PS2 + 4] = 0x10; x.B(0x0F, 0xB2, 0x25).D(PS2); x.MovMemImm(SelV, 0x48); }   // lss esp, [PS2]
                x.MovMemImm(Inner, (uint)inner * 4);
                x.B(0xEB, 0x00);
                uint it = x.At;
                x.B(0x8B, 0x0D).D(Inner).B(0xF6, 0xC1, 0x03).B(0x75, 0x00);                // mov ecx, [Inner]; test cl, 3; jnz skip
                uint jnzAt = x.At;
                if (fsProg) { x.XorMemImm(SelV, 0x10 ^ sel2); if (!inl) { x.B(0x8B, 0x35).D(SelV); x.B(0x8E, 0xE6); } }
                else if (name == "rg-ss") x.XorMemImm(SelV, 0x10 ^ 0x48);
                else if (name == "rg-smc") x.XorMemImm(immAt, 0x0101);
                else if (name == "rg-remap") { x.XorMemImm(pte, FarB ^ FarD); x.ReloadCr3(); }
                else if (name == "rg-ptea") { x.AndMemImm(pte, ~0x20u); x.ReloadCr3(); }
                else if (name == "rg-pgoff") x.B(0x0F, 0x20, 0xC0, 0x35).D(0x80000000).B(0x0F, 0x22, 0xC0);   // mov eax, cr0; xor eax, 80000000h; mov cr0, eax
                m[jnzAt - 1] = (byte)(x.At - jnzAt);
                x.Jmp(FarA + off);                                                         // (the first byte of t1: t1.At is past its code by now)
                uint back = x.At;
                P32(m, S3, back);
                x.B(0x01, 0x1D).D(Sum);                                                    // add [Sum], ebx
                if (name == "rg-ss") { x.B(0x8B, 0x0D).D(0x31F004); x.B(0x01, 0x0D).D(Sum + 4); x.B(0x8B, 0x0D).D(0x00F004); x.B(0x01, 0x0D).D(Sum + 8); }
                if (name == "rg-ptea") { x.B(0x8B, 0x0D).D(pte); x.B(0x01, 0x0D).D(Acc + 12); }
                x.DecMem(Inner); x.Jnz(it);
                break;
            }
            case "w4-desc":
            {   // REV-W4 (X86_X64SEGPART): ONE field of a segment register changes while its selector stays: the descriptor of selector 58h is
                // rewritten in the loop (limit alone, read-only, expand-down, base alone, accessed bit, limit - 1, D bit), or the selector
                // alternates with the null selector, and the register is loaded again by POP Sreg (a step), Lxx (a step) or MOV Sreg (a
                // helper). Then a read and a write through it in the same block and in a function on another page (a chain / a link into
                // a region that may be specialised for the segment), and a read through a second segment register that never changes.
                // #GP: the handler counts and skips the 7-byte instruction.
                const uint Img = Data + 0x100, PtrV = Data + 0x120, SelW = Data + 0x94;
                int v = rng.Next(9); uint LowA = v == 8 ? 0xF0480u : 0x480u;   // (8: the low word of the limit alone: F0482h, and the accesses are at its end)
                int  form = rng.Next(3), sr = new[] { 0, 4, 5 }[rng.Next(3)], sr2 = sr == 0 ? 4 : sr == 4 ? 5 : 0;
                int ovr = sr == 0 ? 0x26 : sr == 4 ? 0x64 : 0x65, ovr2 = sr2 == 0 ? 0x26 : sr2 == 4 ? 0x64 : 0x65;
                bool every = rng.Next(2) == 0;
                P32(m, Sys, 0x67 | Gdt << 16);
                uint[] da = { 0xFF, 0xFF, 0x00, 0x00, 0x20, 0x93, 0x4F, 0x00 };
                uint[] db = (uint[])da.Clone();
                switch (v)
                {
                    case 0: db[0] = 0x82; db[1] = 0x04; db[6] = 0x40; break;               // limit 482h: a dword at 480h is past it
                    case 1: db[5] = 0x91; break;                                           // read-only
                    case 2: db[5] = 0x97; break;                                           // expand-down
                    case 3: db[4] = 0x00; break;                                           // base 0
                    case 4: db[5] = 0x92; break;                                           // accessed bit clear
                    case 5: db[0] = 0xFE; break;                                           // limit FFFFEh
                    case 6: break;                                                         // (the selector alternates with null)
                    case 8: db[0] = 0x82; db[1] = 0x04; break;                             // limit F0482h: the limit ALONE (flags, base, selector as they were)
                    default: db[6] = 0x0F; break;                                          // D bit clear
                }
                Put8(m, Img, da); Put8(m, Img + 8, db); Put8(m, Gdt + 0x58, da);
                P32(m, PtrV, Img); P32(m, SelW, 0x58);
                P32(m, LowA, 0x1111 + (uint)rng.Next(0x100)); P32(m, Data + LowA, 0x220000 + (uint)rng.Next(0x100)); P32(m, Data + LowA + 8, 0x440000 + (uint)rng.Next(0x100)); P32(m, LowA + 8, 0x5500 + (uint)rng.Next(0x100));
                uint h13 = Code + 0xA000 + (uint)rng.Next(0x400);
                new Asm(m, h13).IncMem(Cnt + 0x58).B(0x83, 0xC4, 0x04, 0x83, 0x04, 0x24, 0x07, 0xCF);   // #GP: count; add esp, 4; add dword [esp], 7; iretd
                SetGate(m, 13, h13, 0x8E);
                x.MovEaxImm(0x18).B(0x8E, 0xC0 | sr2 << 3).MovEaxImm(0x58).B(0x8E, 0xC0 | sr << 3).B(0x31, 0xC0);   // sr2 = 18h (base Data), sr = 58h; eax = 0
                uint lp = FarC + 0x40 + (uint)rng.Next(0x700), tp = FarD + 0x40 + (uint)rng.Next(0x700);
                var l = new Asm(m, lp); var t = new Asm(m, tp);
                uint it = lp;
                l.B(0x8B, 0x35).D(PtrV);                                                   // mov esi, [PtrV]
                l.B(0x8B, 0x0E).B(0x89, 0x0D).D(Gdt + 0x58);                               // mov ecx, [esi]; mov [Gdt + 58h], ecx
                l.B(0x8B, 0x4E, 0x04).B(0x89, 0x0D).D(Gdt + 0x5C);                         // mov ecx, [esi + 4]; mov [Gdt + 5Ch], ecx
                if (!every) l.B(0xF6, 0x05).D(Inner).B(0x01).B(0x74, 10);                  // test byte [Inner], 1; jz +10
                if (v == 6) l.XorMemImm(SelW, 0x58); else l.XorMemImm(PtrV, 8);            // the other image / the other selector next time
                if (form == 0) { l.B(0xFF, 0x35).D(SelW); if (sr == 0) l.B(0x07); else l.B(0x0F, sr == 4 ? 0xA1 : 0xA9); }
                else if (form == 1) { if (sr == 0) l.B(0xC4, 0x1D); else l.B(0x0F, sr == 4 ? 0xB4 : 0xB5, 0x1D); l.D(SelW - 4); }
                else l.B(0x8B, 0x0D).D(SelW).B(0x8E, 0xC1 | sr << 3);
                l.B(0x8C, 0xC2 | sr << 3).B(0x01, 0x15).D(Acc + 4);                        // mov edx, Sreg; add [Acc + 4], edx
                l.B(ovr, 0x8B, 0x0D).D(LowA).B(0x01, 0x0D).D(Acc + 8);                     // mov ecx, Sreg:[LowA]; add [Acc + 8], ecx
                l.B(ovr, 0x01, 0x05).D(LowA + 4);                                          // add Sreg:[LowA + 4], eax
                l.B(ovr2, 0x8B, 0x15).D(LowA).B(0x01, 0x15).D(Acc + 12);                   // mov edx, Sreg2:[LowA]; add [Acc + 12], edx
                l.Call(tp);
                t.B(ovr, 0x8B, 0x0D).D(LowA + 8).B(0x01, 0x0D).D(Data + 0xC0);             // mov ecx, Sreg:[LowA + 8]; add [Data + C0h], ecx
                t.B(ovr, 0x01, 0x05).D(LowA + 12);                                         // add Sreg:[LowA + 12], eax
                t.B(ovr2, 0x01, 0x05).D(LowA + 16);                                        // add Sreg2:[LowA + 16], eax
                t.B(0x47, 0xC3);                                                           // inc edi; ret
                l.B(0x40);                                                                 // inc eax
                l.DecMem(Inner); l.Jnz(it);
                l.JmpMem(Back);
                x.MovMemImm(Inner, (uint)inner * 8);
                x.MovMemImm(Back, x.At + 10 + 5);
                x.Jmp(it);
                x.B(0x01, 0x05).D(Acc);                                                    // add [Acc], eax
                break;
            }
            case "w4-limmix":
            {   // REV-W4 (X86_X64DOS=lim with the rest of BEST4): the loop and its far function run under CS 08 (flat) and CS 38 (a
                // limit under 4 GB) in drawn order, and between two uses of the chained edge the loop does a drawn set of: clear the
                // accessed / dirty bits of the function's PTE (with INVLPG, a CR3 reload, or no flush) and add the PTE to the sum;
                // remap the function's linear page to another physical page (another function) with a flush; write into the
                // function's code (its immediate); write into an instruction later in the loop's own block; REP MOVSB with a drawn
                // count (the clock inside a native run that chains); SHLD + PUSHFD + MOV r, CS.
                const uint Hnd = 0x7400, SaveEsp = Data + 0x30, Resume = Data + 0x34, LinN = 0x150000;
                int ev = rng.Next(128), flush = rng.Next(3);
                bool remap = (ev & 1) != 0;
                uint cb = Code + (rng.Next(2) == 0 ? 0u : 0x10u * (uint)rng.Next(0x100));
                uint lp = Code + 0x4000 + (uint)rng.Next(0x700);
                uint f = (remap ? LinN : FarA) + off, pte = Pt + (f >> 12) * 4;
                if (remap) P32(m, Pt + (LinN >> 12) * 4, FarA | 7);
                new Asm(m, FarA + off).AddMemImm(Acc, 1).B(0xC3); new Asm(m, FarB + off).AddMemImm(Acc, 0x100).B(0xC3);
                uint fI = f - cb, pageEnd = (f | 0xfff) - cb;
                uint lim = rng.Next(7) switch { 0 => fI + 3, 1 => fI + 10, 2 => pageEnd, 3 => pageEnd + 0x2000, 4 => pageEnd - 1, 5 => fI - 1, _ => pageEnd + 1 };
                byte[] d = { (byte)lim, (byte)(lim >> 8), (byte)cb, (byte)(cb >> 8), (byte)(cb >> 16), 0x9B, (byte)(0x40 | lim >> 16 & 15), (byte)(cb >> 24) };
                Array.Copy(d, 0, m, Gdt + 0x38, 8);
                P32(m, Sys, 0x3f | Gdt << 16);
                var hd = new Asm(m, Hnd);
                hd.AddMemImm(Acc, 0x10000).B(0x8B, 0x25).D(SaveEsp).B(0x68).D(0x202).B(0x9D).B(0x6A, 0x08).B(0xFF, 0x35).D(Resume).B(0xCB);
                P32(m, Idt + 13 * 8, (Hnd & 0xffff) | 0x08 << 16); P32(m, Idt + 13 * 8 + 4, 0x8E00 | Hnd & 0xffff0000);
                var l = new Asm(m, lp);
                l.MovMemImm(Inner, (uint)inner);
                l.B(0xEB, 0x00);
                uint it = l.At;
                if ((ev & 2) != 0)
                {
                    l.B(0x8B, 0x0D).D(pte).B(0x01, 0x0D).D(Acc + 4).AndMemImm(pte, ~0x60u);   // mov ecx, [pte]; add [Acc + 4], ecx; and dword [pte], ~60h
                    if (flush == 1) l.Invlpg(f); else if (flush == 2) l.ReloadCr3();
                }
                if (remap) { l.XorMemImm(pte, FarA ^ FarB); if (flush == 1) l.ReloadCr3(); else l.Invlpg(f); }
                if ((ev & 4) != 0) l.XorMemImm(FarA + off + 6, 0x30000);                   // the function's immediate (physical page FarA)
                l.Call(f);
                l.B(0x40);                                                                 // inc eax
                if ((ev & 8) != 0) l.B(0xBE).D(Data + 0x400).B(0xBF).D(Data + 0x800).B(0xB9).D(1 + (uint)rng.Next(300)).B(0xF3, 0xA4).B(0xFF, 0x05).D(Data + 0x400);   // rep movsb; inc dword [Data + 400h]
                if ((ev & 16) != 0) l.B(0x0F, 0xA4, 0xC2, (byte)(1 + rng.Next(31))).B(0x9C, 0x59).B(0x01, 0x0D).D(Acc + 8).B(0x8C, 0xCB).B(0x01, 0x1D).D(Acc + 8);   // shld edx, eax, c; pushfd; pop ecx; add [Acc + 8], ecx; mov ebx, cs; add [Acc + 8], ebx
                if ((ev & 32) != 0) { uint at = l.At; l.B(0xFF, 0x05).D(at + 7).B(0xBA).D((uint)rng.Next(0x1000)).B(0x01, 0x15).D(Acc + 12); }   // inc dword [the next instruction's immediate]; mov edx, imm; add [Acc + 12], edx
                if ((ev & 64) != 0) l.B(0xFA, 0x9C, 0x59, 0xFB).B(0x01, 0x0D).D(Acc + 8);   // cli; pushfd; pop ecx; sti; add [Acc + 8], ecx
                l.DecMem(Inner); l.Jnz(it);
                l.B(0xCB);                                                                 // retf
                x.B(0x89, 0x25).D(SaveEsp);                                                // mov [SaveEsp], esp
                int order = rng.Next(8);
                for (int ph = 0; ph < 3; ph++)
                {
                    bool limited = (order >> ph & 1) != 0 || ph == 1 && order == 0;
                    x.MovMemImm(Resume, x.At + 10 + 7);
                    if (limited) x.B(0x9A).D(lp - cb).B(0x38, 0x00); else x.B(0x9A).D(lp).B(0x08, 0x00);
                }
                break;
            }
            case "w4-shd16":
            {   // REV-W4 (X86_X64DOS=shd / sr in a 16-BIT code segment; native only with X86_X64C16=1, which needs X86_X64CHAIN off): a
                // hot loop under CS 20h (base FarA, D = 0): SHLD ax, bx, c1; PUSHF; POP cx; SHRD bx, ax, c2; ADC; MOV si, DS. The high
                // words of EAX / EBX / ESI must stay; the 16-bit shifts take their bits from the 16-bit registers.
                byte[] d16 = { 0xFF, 0xFF, 0x00, 0x00, 0x14, 0x9B, 0x8F, 0x00 };
                Array.Copy(d16, 0, m, Gdt + 0x20, 8);
                int c1 = 1 + rng.Next(15), c2 = 1 + rng.Next(15); bool srm = rng.Next(2) == 0;
                var t = new Asm(m, FarA + off);
                uint it16 = t.At;
                t.B(0x0F, 0xA4, 0xD8, c1);                                                 // shld ax, bx, c1
                t.B(0x9C, 0x59, 0x01, 0xCA);                                               // pushf; pop cx; add dx, cx
                t.B(0x0F, 0xAC, 0xC3, c2);                                                 // shrd bx, ax, c2
                t.B(0x11, 0xC2);                                                           // adc dx, ax
                if (srm) t.B(0x8C, 0xDE, 0x01, 0xF2);                                      // mov si, ds; add dx, si
                t.B(0x40, 0x4F);                                                           // inc ax; dec di
                t.B(0x75, (int)(it16 - (t.At + 2)) & 0xff);                                // jnz it16
                uint retAt = t.At + 2;
                t.B(0x66, 0xEA).D(0).B(0x08, 0x00);                                        // jmp far 0008:ret (32-bit offset)
                x.B(0xBF).D((uint)inner * 8);                                              // mov edi, n
                x.B(0xA1).D(Acc).B(0x69, 0xD8).D(0x9E3779B1).B(0x81, 0xC3).D(0x12345678 + (uint)seed);   // mov eax, [Acc]; imul ebx, eax, K; add ebx, imm
                x.B(0xBE).D(0xCAFE0000);                                                   // mov esi, CAFE0000h
                x.B(0xEA).D(off).B(0x20, 0x00);                                            // jmp far 0020:off
                P32(m, retAt, x.At);
                x.B(0x01, 0x05).D(Acc).B(0x01, 0x1D).D(Acc + 4).B(0x01, 0x15).D(Acc + 8).B(0x01, 0x35).D(Acc + 12);
                break;
            }
            case "r5-limspec":
            {   // REV-W5: the seam GATE x lim x RUNFAST. t1 (DS) -> t2a (DS + FS) -> t2b (FS + ES) -> main, every edge a computed jump on another page. Every 4th
                // iteration the frame goes on under the other CS (08 flat / 38 with a limit in, at or past t2b's page); FS alternates (10h / 30h) on its own beat.
                // A jump past the limit is #GP at t2b: the handler counts, takes main's stack and returns to main under CS 08.
                const uint S1 = Slot + 0x40, S2 = Slot + 0x44, S3 = Slot + 0x48, SaveEsp = Data + 0x30, Sum = Data + 0x50, Hnd = 0x7400;
                uint offB = 0x10 + (uint)rng.Next(0xE00), t1 = FarA + off, t2a = FarB + off, t2b = FarC + offB, pe = t2b | 0xfff;
                if (t2b < t2a || t2b < Code) throw new InvalidOperationException("r5-limspec: layout");
                uint lim = (rng.Next(7) switch { 0 => pe, 1 => pe - 1, 2 => t2b + 3, 3 => pe + 0x1000, 4 => t2b - 1, 5 => t2b + 40, _ => pe - 16 }) - Code;   // (both CS have base Code)
                Put8(m, Gdt + 0x38, lim & 0xff, lim >> 8 & 0xff, 0, 0, 0x10, 0x9B, 0x40 | lim >> 16 & 15, 0);
                Put8(m, Gdt + 0x40, 0xFF, 0xFF, 0, 0, 0x10, 0x9B, 0xCF, 0);
                P32(m, Sys, 0x47 | Gdt << 16);
                P32(m, Tmp, 5); P32(m, Tmp + 8, 9); P32(m, Tmp + 0x1000, 0x900); P32(m, Tmp + 0x1008, 0x70000);
                P32(m, S1, t2a - Code); P32(m, S2, t2b - Code); int fb = rng.Next(3), cb2 = rng.Next(2);
                new Asm(m, t1).B(0x8B, 0x0D).D(Tmp + 4).B(0x40).JmpMem(S1);
                new Asm(m, t2a).B(0x64, 0x8B, 0x15).D(Tmp).B(0x01, 0x15).D(Acc).JmpMem(S2);
                new Asm(m, t2b).B(0x64, 0x8B, 0x35).D(Tmp + 8).B(0x26, 0x01, 0x35).D(Acc + 4).JmpMem(S3);
                var hd = new Asm(m, Hnd); hd.AddMemImm(Acc + 8, 1).B(0x8B, 0x25).D(SaveEsp).B(0x68).D(0x202).B(0x9D).B(0x6A, 0x40).B(0xFF, 0x35).D(S3).B(0xCB);
                SetGate(m, 13, Hnd, 0x8E);
                x.B(0x89, 0x25).D(SaveEsp);
                x.MovMemImm(Inner, (uint)inner * 8); x.B(0xEA).D(x.At + 6 - Code).B(0x40, 0x00);
                uint it = x.At;
                x.B(0xF6, 0x05).D(Inner).B(1 << fb).B(0x75, 0x07).B(0xB9).D(0x10).B(0xEB, 0x05).B(0xB9).D(0x30).B(0x8E, 0xE1);   // test [Inner], bit; jnz; ecx = 10h / 30h; mov fs, cx
                x.B(0xF6, 0x05).D(Inner).B(4 << cb2).B(0x75, 0x07);                        // test [Inner], bit; jnz: CS 08
                x.B(0xEA).D(t1 - Code).B(0x38, 0x00);                                             // jmp far 38:t1 (7 bytes)
                x.B(0xEA).D(t1 - Code).B(0x40, 0x00);
                P32(m, S3, x.At - Code);
                x.B(0x01, 0x1D).D(Sum); x.B(0x8C, 0xC9, 0x01, 0x0D).D(Sum + 4);            // mov ecx, cs; add [Sum + 4], ecx
                x.DecMem(Inner); x.Jnz(it);
                x.B(0xEA).D(x.At + 6).B(0x08, 0x00);
                break;
            }
            case "r5-mode": case "r5-modeed":
            {   // REV-W5: CR0.PE changes with NO segment load (SegGen stands still): the record's mode key. Paging off, interrupts off while PE = 0. FS = flat, read-only,
                // or expand-down (read above its limit: legal in both modes for the interpreter). r5-modeed: expand-down read BELOW the limit with PE = 0 (interpreter: #GP
                // through the real-mode vector, which halts).
                const uint S1 = Slot + 0x40, S2 = Slot + 0x44, S3 = Slot + 0x48;
                bool ed = name == "r5-modeed"; int v = ed ? 2 : seed % 3;
                Put8(m, Gdt + 0x38, 0xFF, 0xFF, 0, 0, 0, 0x91, 0xCF, 0);                   // flat read-only
                Put8(m, Gdt + 0x40, 0xFF, 0x02, 0, 0, 0, 0x97, 0xC0, 0);                   // expand-down, valid above 2FFFFFh
                P32(m, Sys, 0x47 | Gdt << 16);
                if (ed) { P32(m, Idt + 13 * 4, 0x7400); m[0x7400] = 0xF4; }
                uint a0 = v == 2 && !ed ? 0x310000u : Tmp; P32(m, a0, 7); P32(m, a0 + 8, 0x300);
                uint offB = 0x10 + (uint)rng.Next(0xE00);
                P32(m, S1, FarB + off); P32(m, S2, FarC + offB);
                new Asm(m, FarA + off).B(0x8B, 0x0D).D(Acc + 4).B(0x40).JmpMem(S1);
                new Asm(m, FarB + off).B(0x64, 0x8B, 0x15).D(a0).B(0x01, 0x15).D(Acc).JmpMem(S2);
                new Asm(m, FarC + offB).B(0x64, 0x8B, 0x35).D(a0 + 8).B(0x26, 0x01, 0x35).D(Acc + 4).JmpMem(S3);
                x.B(0x0F, 0x20, 0xC0, 0x25).D(0x7fffffff).B(0x0F, 0x22, 0xC0, 0xEB, 0x00);  // paging off
                x.MovEaxImm(v == 0 || ed ? 0x10u : v == 1 ? 0x38u : 0x40u).B(0x8E, 0xE0, 0x31, 0xC0);
                x.MovMemImm(Inner, (uint)inner * 8); x.B(0xEB, 0x00);
                uint it = x.At;
                x.B(0xF6, 0x05).D(Inner).B(0x03).B(0x75, 0x00); uint jn = x.At;
                x.B(0xFA, 0x0F, 0x20, 0xC1, 0x83, 0xF1, 0x01, 0x0F, 0x22, 0xC1, 0xF6, 0xC1, 0x01, 0x74, 0x01, 0xFB);   // cli; mov ecx, cr0; xor ecx, 1; mov cr0, ecx; test cl, 1; jz +1; sti
                m[jn - 1] = (byte)(x.At - jn);
                x.Jmp(FarA + off);
                P32(m, S3, x.At);
                x.DecMem(Inner); x.Jnz(it);
                if (ed)
                {   // everything is hot with FS flat; now FS = 40h (expand-down) with PE = 1, PE off, the same reads: below the limit, #GP for the interpreter
                    x.B(0x0F, 0x20, 0xC1, 0x83, 0xC9, 0x01, 0x0F, 0x22, 0xC1).MovEaxImm(0x40).B(0x8E, 0xE0, 0xFA, 0x83, 0xE1, 0xFE, 0x0F, 0x22, 0xC1);
                    P32(m, S3 + 8, x.At + 16); x.B(0x8B, 0x0D).D(S3 + 8).B(0x89, 0x0D).D(S3); x.B(0x90).Jmp(FarA + off); if (x.At != BitConverter.ToUInt32(m, (int)S3 + 8)) P32(m, S3 + 8, x.At);
                    x.MovMemImm(S3, BitConverter.ToUInt32(m, (int)S3));
                }
                x.B(0x0F, 0x20, 0xC1, 0x83, 0xC9, 0x01, 0x0F, 0x22, 0xC1, 0xFB);           // PE on, sti
                x.B(0x0F, 0x20, 0xC1, 0x81, 0xC9).D(0x80000000).B(0x0F, 0x22, 0xC1, 0xEB, 0x00);
                break;
            }
            case "r5-spec3":
            {   // REV-W5: the same frame with THREE things on their own beats: FS (10h / 30h), the 16-bit / 32-bit stack mask (SS 10h / 48h) and FS's descriptor flags
                // alone (read-only / writable at 58h) -- the selector load is a helper in t1, the native run that then chains through gates; t2a pushes and reads FS,
                // t2b writes through FS (#GP when read-only: counted, the 7-byte store skipped).
                const uint S1 = Slot + 0x40, S2 = Slot + 0x44, S3 = Slot + 0x48, SelF = Data + 0x40, SelS = Data + 0x44, PS2 = Data + 0x90;
                Put8(m, Gdt + 0x48, 0xFF, 0xFF, 0, 0, 0, 0x93, 0x8F, 0);                   // 16-bit stack
                Put8(m, Gdt + 0x58, 0xFF, 0xFF, 0, 0, 0, 0x93, 0xCF, 0);
                P32(m, Sys, 0x5f | Gdt << 16);
                uint h13 = Code + 0x9000; new Asm(m, h13).B(0x83, 0x05).D(Acc + 8).B(0x01).B(0x83, 0xC4, 0x04).B(0x83, 0x04, 0x24, 0x07).B(0xCF);
                SetGate(m, 13, h13, 0x8E);
                uint offB = 0x10 + (uint)rng.Next(0xE00); int b0 = rng.Next(4), b1 = rng.Next(4), b2 = rng.Next(4);
                P32(m, Tmp, 5); P32(m, Tmp + 0x1000, 0x900); P32(m, SelF, 0x58); P32(m, SelS, 0x10);
                P32(m, S1, FarB + off); P32(m, S2, FarC + offB);
                new Asm(m, FarA + off).B(0x8B, 0x35).D(SelF).B(0x8E, 0xE6).B(0x8E, 0x15).D(SelS).B(0x40).JmpMem(S1);
                new Asm(m, FarB + off).B(0x64, 0x8B, 0x15).D(Tmp).B(0x01, 0x15).D(Acc).B(0x50, 0x5A, 0x53, 0x5F).JmpMem(S2);   // mov edx, fs:[Tmp]; add; push eax; pop edx; push ebx; pop edi
                new Asm(m, FarC + offB).B(0x64, 0x01, 0x05).D(Tmp + 0x10).JmpMem(S3);      // add fs:[Tmp + 10h], eax (7 bytes)
                P32(m, PS2, 0x0031F008); m[PS2 + 4] = 0x10; x.B(0x0F, 0xB2, 0x25).D(PS2);  // lss esp: both stack masks point at the same bytes or not (31F008 / F008)
                x.MovMemImm(Inner, (uint)inner * 16); x.B(0xEB, 0x00);
                uint it = x.At;
                void Beat(int bit, uint a, uint v) { x.B(0xF6, 0x05).D(Inner).B((2 << bit) - 1).B(0x75, 10); x.XorMemImm(a, v); }   // every 2^(bit+1) iterations
                Beat(b0, SelF, 0x58 ^ 0x30); if (seed % 2 == 0) Beat(b1, SelS, 0x10 ^ 0x48); else Beat(b2, Gdt + 0x5C, 0x200);   // (the W bit of descriptor 58h)
                x.Jmp(FarA + off);
                P32(m, S3, x.At);
                x.DecMem(Inner); x.Jnz(it);
                x.B(0xFA).MovEaxImm(0x10).B(0x8E, 0xD0, 0xBC).D(StackTop).B(0xFB);
                break;
            }
            case "h-aba": case "h-aba16":
            {   // REV-HUNT200: code that is A, then B, then A again, for thousands of rounds, while the BACKGROUND compiler works (X86_ARMFUZZ_BG=1). A region
                // built from A is compiled at a moment when RAM often holds B and installed when it holds A again: a compiler that reads RAM keeps
                // B's clock or B's SHLD / SHRD operands for good. Every slot is 4 bytes in both forms, so only the content changes, never the shape
                // of the region. No poison switch needed. h-aba16: the same routine in a 16-bit code segment (the Win98 case). With
                // X86_JITSYNC the program is only a self-modifying-code test.
                bool c16 = name == "h-aba16"; int n = 4 + rng.Next(9); var bodyA = new byte[n * 4]; var bodyB = new byte[n * 4];
                byte[] Slot4() => rng.Next(9) switch
                {
                    0 => new byte[] { 0x0F, 0xA4, 0xD0, (byte)(1 + rng.Next(15)) },        // shld eax, edx, c
                    1 => new byte[] { 0x0F, 0xAC, 0xC2, (byte)(1 + rng.Next(15)) },        // shrd edx, eax, c
                    2 => new byte[] { 0x0F, 0xA4, 0xC5, (byte)(1 + rng.Next(15)) },        // shld ebp, eax, c
                    3 => new byte[] { 0x0F, 0xAF, 0xC2, 0x40 },                            // imul eax, edx; inc eax
                    4 => new byte[] { 0xF7, 0xE2, 0x40, 0x90 },                            // mul edx; inc eax; nop
                    5 => new byte[] { 0x01, 0xD0, 0xD1, 0xC2 },                            // add eax, edx; rol edx, 1
                    6 => new byte[] { 0x03, 0x07, 0x11, 0xC2 },                            // add eax, [edi] / [bx]; adc edx, eax
                    7 => new byte[] { 0x0F, 0xB6, 0xEA, 0x42 },                            // movzx ebp, dl; inc edx
                    _ => new byte[] { 0x87, 0xD5, 0xF9, 0x90 },                            // xchg ebp, edx; stc; nop
                };
                for (int i = 0; i < n; i++) { Slot4().CopyTo(bodyA, i * 4); (rng.Next(3) == 0 ? bodyA[(i * 4)..(i * 4 + 4)] : Slot4()).CopyTo(bodyB, i * 4); }
                uint r0 = FarA + (off & ~3u);
                Array.Copy(bodyA, 0, m, r0, n * 4);
                var t = new Asm(m, r0 + (uint)n * 4);
                if (c16) t.B(0x66, 0xCB); else t.B(0xC3);
                byte[] d16 = { 0xFF, 0xFF, 0x00, 0x00, 0x14, 0x9B, 0x8F, 0x00 };           // GDT 20h: base FarA, D = 0
                Array.Copy(d16, 0, m, Gdt + 0x20, 8);
                P32(m, top - 6, 6000);                                                     // rounds
                void CallR() { if (c16) x.B(0x9A).D(r0 - FarA).B(0x20, 0x00); else x.Call(r0); x.B(0x01, 0x05).D(Acc).B(0x01, 0x15).D(Acc + 4).B(0x01, 0x2D).D(Acc + 8); }
                void Flip() { for (int i = 0; i < n; i++) { uint a = BitConverter.ToUInt32(bodyA, i * 4) ^ BitConverter.ToUInt32(bodyB, i * 4); if (a != 0) x.XorMemImm(r0 + (uint)i * 4, a); } }
                x.B(0xBF).D(Data + 0x40);                                                  // mov edi, Data + 40h
                CallR(); Flip();
                int mid = rng.Next(3); if (mid == 1) CallR(); else if (mid == 2) { x.B(0xB9).D((uint)(1 + rng.Next(40))); uint w = x.At; x.B(0x49).Jnz(w); }   // B runs too / RAM holds B for a while / neither
                Flip();
                break;
            }
            case "pe-loop":
            {   // PE200. A function that lies wholly in the last 16 bytes of its page (after 0 to 11 bytes of INC EDX before it), with
                // a counted loop in it: mov ecx, n; L: inc eax; dec ecx; test ecx, ecx; jnz L; ret. The interpreter runs every one of
                // these on its slow fetch path, where TEST + JNZ does not fold. X86_JITEDGE=1 compiles them: the same steps and clock.
                // Planted error X86_JITEDGEMUT=2 folds the JNZ (one step and one clock unit short per taken jump).
                kind = rng.Next(2); jb = false;
                int pre = rng.Next(12), slack = rng.Next(3), n = 2 + rng.Next(5);
                var f = new Asm(m, FarA + 0x1000 - 12 - (uint)pre - (uint)slack);
                uint f0 = f.At;
                for (int i = 0; i < pre; i++) f.B(0x42);
                f.B(0xB9).D((uint)n).B(0x40, 0x49, 0x85, 0xC9, 0x75, 0xFA, 0xC3);
                Loop(x, f0);
                x.B(0x01, 0x05).D(Acc + 4).B(0x01, 0x15).D(Acc + 8);                       // add [Acc + 4], eax; add [Acc + 8], edx
                break;
            }
            case "pe-end":
            {   // PE200. Linear page Lin maps FarA. v0: the function's RET is the LAST BYTE of the page and the next linear page is
                // not present: nothing may touch it. v1: the function's last instruction (MOV EDX, imm32) CROSSES the page end; the
                // next linear page maps FarC, which is not the next physical page (FarB holds another immediate), and in the last
                // round it is unmapped: the interpreter then raises #PF on the fetch (the image's handler halts). A walk that takes
                // the crossing instruction (planted error X86_JITEDGEMUT=1) reads the immediate from FarB and never faults.
                kind = rng.Next(2); jb = false;
                int v = rng.Next(2), pre = rng.Next(8);
                uint pteN = Pt + ((Lin >> 12) + 1) * 4;
                P32(m, Pt + (Lin >> 12) * 4, FarA | 7);
                const uint Left = Data + 0x40;
                if (v == 0)
                {
                    P32(m, pteN, 0);
                    var f = new Asm(m, FarA + 0x1000 - 12 - (uint)pre);
                    uint f0 = f.At - FarA + Lin;
                    for (int i = 0; i < pre; i++) f.B(0x42);
                    f.AddMemImm(Acc, 3).B(0x40, 0xC3);                                     // add [Acc], 3; inc eax; ret (the page's last byte)
                    Loop(x, f0);
                }
                else
                {
                    P32(m, pteN, FarC | 7);
                    int c = 1 + rng.Next(4);                                               // bytes of the MOV that are inside the page
                    var f = new Asm(m, FarA + 0x1000 - 7 - (uint)c - (uint)pre);
                    uint f0 = f.At - FarA + Lin;
                    for (int i = 0; i < pre; i++) f.B(0x42);
                    f.B(0x40, 0x83, 0xFB, 0x00, 0x74, 0x01, 0xC3);                         // inc eax; cmp ebx, 0; jz X; ret   (ebx is 0: always X)
                    byte[] mov = { 0xBA, 0x11, 0x22, 0x33, 0x44 }, bad = { 0xBA, 0xEE, 0xEE, 0xEE, 0xEE };
                    for (int i = 0; i < 5; i++) { if (i < c) m[FarA + 0x1000 - c + i] = mov[i]; else { m[FarC + i - c] = mov[i]; m[FarB + i - c] = bad[i]; } }
                    foreach (uint pgb in new[] { FarC, FarB }) { var t = new Asm(m, pgb + 5 - (uint)c); t.B(0x01, 0x15).D(Acc + 8).B(0xC3); }   // add [Acc + 8], edx; ret
                    P32(m, Left, (uint)rounds);
                    Loop(x, f0);
                    x.DecMem(Left); x.B(0x83, 0x3D).D(Left).B(0x01, 0x75, 16);             // dec [Left]; cmp dword [Left], 1; jnz +16
                    x.MovMemImm(pteN, 0); x.ReloadCr3();                                   // before the last round: the next linear page is gone
                }
                x.B(0x01, 0x05).D(Acc + 4).B(0x01, 0x15).D(Acc + 12);                      // add [Acc + 4], eax; add [Acc + 12], edx
                break;
            }
            case "pe-jcc":
            {   // PE200. TEST EBX, 2 ends exactly at the end of linear page Lin (FarA); the JNZ after it is the first byte of the next
                // linear page (FarC). The next PHYSICAL page (FarB) starts with a JZ instead. The interpreter runs the TEST on its
                // slow path (no fold) and then the JNZ of FarC. A fold that reads the bytes after the TEST from physical memory
                // (planted error X86_JITEDGEMUT=2) takes FarB's JZ.
                kind = rng.Next(2); jb = false;
                int pre = rng.Next(9);
                P32(m, Pt + (Lin >> 12) * 4, FarA | 7); P32(m, Pt + ((Lin >> 12) + 1) * 4, FarC | 7);
                var f = new Asm(m, FarA + 0x1000 - 7 - (uint)pre);
                uint f0 = f.At - FarA + Lin;
                for (int i = 0; i < pre; i++) f.B(0x42);
                f.B(0x43, 0xF7, 0xC3).D(2);                                                // inc ebx; test ebx, 2
                var g = new Asm(m, FarC); g.B(0x75, 0x03, 0x83, 0xC6, 0x05, 0x01, 0x35).D(Acc + 8).B(0xC3);   // jnz +3; add esi, 5; add [Acc + 8], esi; ret
                var h2 = new Asm(m, FarB); h2.B(0x74, 0x03, 0x83, 0xC6, 0x05, 0x01, 0x35).D(Acc + 8).B(0xC3);  // (physical neighbour: JZ)
                Loop(x, f0);
                x.B(0x01, 0x05).D(Acc + 4).B(0x01, 0x15).D(Acc + 12);                      // add [Acc + 4], eax; add [Acc + 12], edx
                break;
            }
            case "rvpe-stale":
            {   // REV-PE200, issue 1. The cached fetch page and the TLB disagree about linear page Lin (as in ptwrite: a PTE written and
                // not flushed): W, running on Lin (frame FarA), points Lin's PTE at FarB, pushes Lin's TLB entry out (a read at
                // Lin + 01000000h: the same TLB slot) and reads Lin again (the TLB now says FarB), then JMP ECX to the page-end
                // function at Lin + eo. The interpreter fetches it from the cached fetch page: FarA's function (+1). A table lookup
                // that takes the physical address from the TLB runs FarB's (+100h), which is hot and published through Lin + 1000h.
                kind = rng.Next(2); jb = false;
                uint pteL = Pt + (Lin >> 12) * 4;
                P32(m, Pd + 4 * 4, Pt | 7);
                P32(m, pteL, FarA | 0x67); P32(m, pteL + 4, FarB | 0x67);
                bool ctl = rng.Next(4) == 0; uint eoC = 0xC00 + (uint)rng.Next(0x300), eoE = 0xFF0 + (uint)rng.Next(6);
                if (Environment.GetEnvironmentVariable("X86_RVPE_STALE") is string rvs) ctl = rvs == "ctl";   // (ctl: every seed is the control; edge: none is)
                uint eo = ctl ? eoC : eoE;   // (1 in 4: the control, a function 16+ bytes before the page end)
                new Asm(m, FarA + eo).AddMemImm(Acc, 1).B(0xC3);
                new Asm(m, FarB + eo).AddMemImm(Acc, 0x100).B(0xC3);
                uint wo = 0x400 + (uint)rng.Next(0x700);
                new Asm(m, FarA + wo).B(0x89, 0x16, 0x8B, 0x07, 0x8B, 0x45, 0x00, 0xFF, 0xE1);   // mov [esi], edx; mov eax, [edi]; mov eax, [ebp]; jmp ecx
                m[FarA + 0x200] = 0xC3;
                Loop(x, Lin + 0x1000 + eo);
                x.MovMemImm(Inner, (uint)inner); x.B(0xEB, 0x00);
                uint it = x.At;
                x.B(0xBE).D(pteL).B(0xBA).D(FarA | 0x67).B(0xBF).D(0x01000000 + Lin).B(0xBD).D(Lin).B(0xB9).D(Lin + 0x200);
                x.Call(Lin + wo);
                x.DecMem(Inner); x.Jnz(it);
                x.B(0xBE).D(pteL).B(0xBA).D(FarB | 0x67).B(0xBF).D(0x01000000 + Lin).B(0xBD).D(Lin).B(0xB9).D(Lin + eo);
                x.Call(Lin + wo);
                x.MovMemImm(pteL, FarA | 0x67); x.ReloadCr3();
                break;
            }
            case "pf-aba":
            {   // PEFIX: rvpe-stale's changed TLB entry, but the code leaves page Lin for another page (FarD: JMP EBX) and comes back to
                // Lin + t: the interpreter now takes Lin from the TLB (FarB). The function there leaves native code in its middle
                // (CLI / STI); its second half must still be FarB's.
                kind = rng.Next(2); jb = false;
                uint pteL = Pt + (Lin >> 12) * 4, t = 0x500 + (uint)rng.Next(0xA00), wo = 0x300 + (uint)rng.Next(0x100), bo = 0x100 + (uint)rng.Next(0xD00);
                P32(m, Pd + 4 * 4, Pt | 7);
                P32(m, pteL, FarA | 0x67); P32(m, pteL + 4, FarB | 0x67);
                new Asm(m, FarA + t).AddMemImm(Acc, 1).B(0xFA, 0xFB).AddMemImm(Acc, 0x20000).B(0xFA, 0xFB, 0xC3);
                new Asm(m, FarB + t).AddMemImm(Acc, 0x100).B(0xFA, 0xFB).AddMemImm(Acc, 0x10000).B(0xFA, 0xFB, 0xC3);
                new Asm(m, FarA + wo).B(0x89, 0x16, 0x8B, 0x07, 0x8B, 0x45, 0x00, 0xFF, 0xE1);   // mov [esi], edx; mov eax, [edi]; mov eax, [ebp]; jmp ecx
                new Asm(m, FarD + bo).B(0xFF, 0xE3);                                           // jmp ebx
                m[FarA + 0x200] = 0xC3;
                x.B(0xBB).D(Lin + 0x1000 + t);
                Loop(x, FarD + bo);                                                            // FarB's function and the JMP EBX are hot and published
                x.B(0xBB).D(Lin + 0x200);
                x.MovMemImm(Inner, (uint)inner); x.B(0xEB, 0x00);
                uint it = x.At;
                x.B(0xBE).D(pteL).B(0xBA).D(FarA | 0x67).B(0xBF).D(0x01000000 + Lin).B(0xBD).D(Lin).B(0xB9).D(FarD + bo);
                x.Call(Lin + wo);
                x.DecMem(Inner); x.Jnz(it);
                x.B(0xBE).D(pteL).B(0xBA).D(FarB | 0x67).B(0xBF).D(0x01000000 + Lin).B(0xBD).D(Lin).B(0xB9).D(FarD + bo).B(0xBB).D(Lin + t);
                x.Call(Lin + wo);
                x.MovMemImm(pteL, FarA | 0x67); x.ReloadCr3();
                break;
            }
            case "rvpe-mix":
            {   // REV-PE200. One of nine small functions, slid over the end of linear page Lin (FarA) byte by byte: k bytes of it are
                // inside the page, the rest on the next linear page (FarC). The physical neighbour FarB is all HLT. So across seeds
                // every instruction boundary is the page end once, every instruction crosses it once, and every form is in the last
                // 16 bytes: LOOP, near Jcc, REP STOS / MOVS, CALL with its return site at or after the page end, CMP / TEST + Jcc
                // on both sides of the 16-byte line, prefixes, out-of-line forms (SHLD, CLI, STI, PUSHFD), a store into the
                // function's own later instruction, JMP reg to a target in the last 16 bytes.
                kind = rng.Next(2); jb = false;
                P32(m, Pt + (Lin >> 12) * 4, FarA | 7); P32(m, Pt + ((Lin >> 12) + 1) * 4, FarC | 7);
                for (uint i = 0; i < 0x1000; i++) m[FarB + i] = 0xF4;
                int v = rng.Next(9), n = 3 + rng.Next(40);
                new Asm(m, FarD + 0x80).B(0x42, 0xC3);                                     // G: inc edx; ret
                byte[] Body(uint b0)
                {
                    var c = new List<byte>();
                    void E(params int[] b) { foreach (int q in b) c.Add((byte)q); }
                    void E4(uint q) { c.Add((byte)q); c.Add((byte)(q >> 8)); c.Add((byte)(q >> 16)); c.Add((byte)(q >> 24)); }
                    void CallG() { E(0xE8); E4(FarD + 0x80 - (b0 + (uint)c.Count + 4)); }
                    switch (v)
                    {
                        case 0: E(0xB9); E4((uint)n); E(0x01, 0xC8, 0xE2, 0xFC, 0xC3); break;                                  // mov ecx, n; L: add eax, ecx; loop L; ret
                        case 1: E(0xB9); E4((uint)n); E(0x01, 0xC8, 0x49, 0x0F, 0x85); E4(unchecked((uint)-9)); E(0xC3); break;   // ...; dec ecx; jnz near L; ret
                        case 2:
                            E(0xBF); E4(Data + 0x100); E(0xB9); E4((uint)n); E(0xB0, 0x5A, 0xF3, 0xAA);                         // mov edi, D; mov ecx, n; mov al, 5Ah; rep stosb
                            E(0xBE); E4(Data + 0x100); E(0xBF); E4(Data + 0x180); E(0xB9); E4((uint)n); E(0xF3, 0xA4);          // mov esi, D; mov edi, D + 80h; mov ecx, n; rep movsb
                            E(0x03, 0x05); E4(Data + 0x180); E(0xC3); break;                                                    // add eax, [D + 80h]; ret
                        case 3: E(0x40); CallG(); E(0x40); CallG(); E(0x01, 0x15); E4(Acc + 8); CallG(); E(0xC3); break;        // inc eax; call G; inc eax; call G; add [Acc + 8], edx; call G; ret
                        case 4: E(0xB9); E4((uint)n); E(0x49, 0xF7, 0xC1); E4(1); E(0x74, 0x01, 0x40, 0x83, 0xF9, 0x00, 0x75, 0xF1, 0xC3); break;   // mov ecx, n; L: dec ecx; test ecx, 1; jz +1; inc eax; cmp ecx, 0; jnz L; ret
                        case 5:
                            E(0x66, 0x05, 0x34, 0x12, 0x9C, 0x5A, 0x01, 0x15); E4(Acc + 8);                                     // add ax, 1234h; pushfd; pop edx; add [Acc + 8], edx
                            E(0x0F, 0xA4, 0xD8, 0x03, 0xFA, 0x43, 0xFB, 0x0F, 0xB6, 0xC8, 0x8D, 0x44, 0x08, 0x05);              // shld eax, ebx, 3; cli; inc ebx; sti; movzx ecx, al; lea eax, [eax + ecx + 5]
                            E(0x87, 0xD9, 0xF7, 0xE1, 0x0F, 0xAF, 0xC3, 0xC3); break;                                           // xchg ecx, ebx; mul ecx; imul eax, ebx; ret
                        case 6:
                        {   // mov ecx, n; L: inc dword [imm of the ADD]; add eax, imm32; dec ecx; jnz L; ret
                            E(0xB9); E4((uint)n); E(0xFF, 0x05); E4(b0 + 12); E(0x05); E4(0x1000); E(0x49, 0x75, 0xF2, 0xC3); break;
                        }
                        case 7: E(0xBA); E4(b0 + 8); E(0xFF, 0xE2, 0xF4, 0x40, 0xC3); break;                                    // mov edx, L2; jmp edx; hlt; L2: inc eax; ret
                        default: E(0xB9); E4((uint)n); E(0xBA); E4(b0 + 10); E(0x01, 0xC8, 0x49, 0x74, 0x02, 0xFF, 0xE2, 0xC3); break;   // mov ecx, n; mov edx, L; L: add eax, ecx; dec ecx; jz +2; jmp edx; ret
                    }
                    return c.ToArray();
                }
                int len = Body(0).Length;
                int k = 1 + rng.Next(len + 14);
                if (Environment.GetEnvironmentVariable("X86_RVPE_SAY") == "1") Console.Error.WriteLine($"rvpe-mix seed {seed}: form {v}, n {n}, length {len}, {k} bytes inside the page");
                uint f0 = Lin + 0x1000 - (uint)k;
                byte[] code = Body(f0);
                for (int i = 0; i < len; i++) { uint la = f0 + (uint)i; m[la < Lin + 0x1000 ? FarA + (la - Lin) : FarC + (la - Lin - 0x1000)] = code[i]; }
                Loop(x, f0);
                x.B(0x01, 0x05).D(Acc + 4).B(0x01, 0x15).D(Acc + 12).B(0x01, 0x0D).D(Data + 0x50).B(0x01, 0x1D).D(Data + 0x54);   // add [Acc + 4], eax; add [Acc + 12], edx; add [Data + 50h], ecx; add [Data + 54h], ebx
                break;
            }
            case "rvpe-spin":
            {   // REV-PE200. A spin (CMP dword [Cnt], 0; JZ back to the CMP) at the end of a page, waiting for an interrupt (every
                // IRQ counts into [Cnt]). 16+ bytes before the page end the interpreter folds the JZ and skips the spin; inside the
                // last 16 bytes it does neither: every pass is two steps.
                kind = 0; jb = false;
                for (int g = 0x21; g <= 0x27; g++) SetGate(m, g, Stubs + 0x20 * 8, 0x8E);
                int slack = rng.Next(14), pre = rng.Next(4);
                var f = new Asm(m, FarA + 0x1000 - (uint)slack - (uint)pre - 10);
                uint f0 = f.At;
                for (int i = 0; i < pre; i++) f.B(0x42);
                f.B(0x83, 0x3D).D(Cnt).B(0x00, 0x74, 0xF7, 0xC3);
                x.MovMemImm(Cnt, 0);
                x.Call(f0);
                x.B(0x01, 0x15).D(Acc + 8).IncMem(Acc);
                break;
            }
            case "rvpe-abit":
            {   // REV-PE200. The accessed bit of the code page's PTE: cleared and flushed (CR3 reload or INVLPG), then the page is
                // entered at a function in its last 16 bytes: the fetch's page walk sets it again. Then cleared and NOT flushed: it
                // stays clear. The PTE is read into [Acc + 8] / [Acc + 12].
                kind = rng.Next(2); jb = false;
                uint pteL = Pt + (Lin >> 12) * 4; P32(m, pteL, FarA | 7);
                uint eo = 0xFF0 + (uint)rng.Next(6);
                new Asm(m, FarA + eo).AddMemImm(Acc, 1).B(0xC3);
                x.AndMemImm(pteL, ~0x60u);
                if (rng.Next(2) == 0) x.ReloadCr3(); else x.Invlpg(Lin);
                Loop(x, Lin + eo);
                x.B(0xA1).D(pteL).B(0x01, 0x05).D(Acc + 8);
                x.AndMemImm(pteL, ~0x60u);
                Loop(x, Lin + eo);
                x.B(0xA1).D(pteL).B(0x01, 0x05).D(Acc + 12);
                break;
            }
            case "rvpe-desc":
            {   // REV-PE200. The accessed bit of a code descriptor: CALL FAR through GDT 40 (flat code, accessed bit cleared before
                // every call) to a function in the last 16 bytes of its page that ends in RETF. The descriptor's type byte is read
                // into [Acc + 8] after every call.
                Put8(m, Gdt + 0x40, 0xFF, 0xFF, 0, 0, 0, 0x9A, 0xCF, 0); P32(m, Sys, 0x47 | Gdt << 16);
                uint eo = 0xFF0 + (uint)rng.Next(6);
                new Asm(m, FarA + eo).AddMemImm(Acc, 1).B(0xCB);
                P32(m, Slot + 0x10, FarA + eo); m[Slot + 0x14] = 0x40; m[Slot + 0x15] = 0;
                x.MovMemImm(Inner, (uint)inner); x.B(0xEB, 0x00);
                uint it = x.At;
                x.B(0x80, 0x25).D(Gdt + 0x45).B(0xFE);
                x.B(0xFF, 0x1D).D(Slot + 0x10);
                x.B(0x0F, 0xB6, 0x05).D(Gdt + 0x45).B(0x01, 0x05).D(Acc + 8);
                x.DecMem(Inner); x.Jnz(it);
                break;
            }
            case "rvpe-tf":
            {   // REV-PE200. Single step (TF) over a function in the last 16 bytes of its page, after it ran hot without TF.
                // Handler 1 counts into [Cnt + 60h] and returns.
                const uint Hnd1 = 0x7400;
                new Asm(m, Hnd1).IncMem(Cnt + 0x60).B(0xCF); SetGate(m, 1, Hnd1, 0x8E);
                int slack = rng.Next(4);
                var f = new Asm(m, FarA + 0x1000 - (uint)slack - 12);
                uint f0 = f.At;
                f.B(0x40, 0x01, 0xC3, 0x83, 0xFB, 0x00, 0x74, 0x01, 0x42, 0x85, 0xC0, 0xC3);   // inc eax; add ebx, eax; cmp ebx, 0; jz +1; inc edx; test eax, eax; ret
                kind = 0; jb = false;
                Loop(x, f0);
                x.MovMemImm(Inner, (uint)inner); x.B(0xEB, 0x00);
                uint it = x.At;
                x.B(0x9C, 0x81, 0x0C, 0x24).D(0x100).B(0x9D);                              // pushfd; or dword [esp], 100h; popfd
                x.Call(f0);
                x.B(0x9C, 0x81, 0x24, 0x24).D(~0x100u).B(0x9D);                            // pushfd; and dword [esp], ~100h; popfd
                x.DecMem(Inner); x.Jnz(it);
                x.B(0x01, 0x05).D(Acc + 4).B(0x01, 0x15).D(Acc + 12).B(0x01, 0x1D).D(Data + 0x54);
                break;
            }
            case "rvpe-c16":
            {   // REV-PE200. 16-bit code (GDT 48: base FarA + 1000h - 10000h, limit FFFFh) in the last bytes of the segment, which
                // are the last bytes of physical page FarA. v0: it ends in JMP SHORT at FFFE: Ip wraps to d. v1: its last
                // instruction ends at FFFF and falls through: whatever the interpreter does at Ip 10000h (#GP: handler 13 adds
                // 10000h to [Acc]; or a wrap to offset 0). Both ways come back to 32-bit code through JMP 0008:ret.
                const uint Hnd = 0x7400, SaveEsp = Data + 0x30;
                uint cb = FarA + 0x1000 - 0x10000;
                Put8(m, Gdt + 0x48, 0xFF, 0xFF, cb & 0xff, cb >> 8 & 0xff, cb >> 16 & 0xff, 0x9B, 0x00, cb >> 24); P32(m, Sys, 0x4f | Gdt << 16);
                int v = rng.Next(2), k = 2 + rng.Next(13); uint d = 0x10 + (uint)rng.Next(0x40);
                var f = new Asm(m, FarA + 0x1000 - (uint)k);
                for (int i = 0; i < k - 2; i++) f.B(0x40 + (i & 3));                      // inc ax / cx / dx / bx
                if (v == 0) f.B(0xEB, (int)d); else f.B(0x40, 0x43);
                x.B(0x89, 0x25).D(SaveEsp);
                x.MovMemImm(Inner, (uint)inner); x.B(0xEB, 0x00);
                uint it = x.At;
                x.B(0xEA).D(0x10000 - (uint)k).B(0x48, 0x00);
                uint ret = x.At;
                x.B(0x40);
                x.DecMem(Inner); x.Jnz(it);
                x.B(0x01, 0x05).D(Acc + 4).B(0x01, 0x15).D(Acc + 12).B(0x01, 0x1D).D(Data + 0x54);
                foreach (uint at in new[] { cb + d, cb }) new Asm(m, at).B(0x66, 0xEA).D(ret).B(0x08, 0x00);
                var hd = new Asm(m, Hnd);
                hd.AddMemImm(Acc, 0x10000).B(0x8B, 0x25).D(SaveEsp).B(0x68).D(0x202).B(0x9D).B(0x6A, 0x08).B(0x68).D(ret).B(0xCB);
                SetGate(m, 13, Hnd, 0x8E);
                break;
            }
            case "rvpf-soup": case "rvpf-soup9f":
            {   // REV-PEFIX. Random walks over the state "which physical page is linear page L: in the cached fetch page, in the TLB, in the PTE".
                // Four linear pages (Lin ..) are mapped to any of the frames; every frame holds the same small stubs at the same offsets, each
                // with its own constant in an order-sensitive hash (edi = 5 edi + K). A stub takes its operands and the next address from a
                // script (esi). Stubs: plain, leaving native code in the middle (CLI / STI), dword write (PTE or a stub's constant), read,
                // INVLPG, CR3 reload, "write a PTE, push the TLB entry out, read it again", and one in the last 16 bytes of the page (nine
                // forms; one falls off the page end). -soup9f: one frame is 9F000h, whose last 16 bytes Peek8 never caches (InIoMem(pa + 16)).
                bool f9 = name == "rvpf-soup9f"; kind = 0; jb = false;
                uint[] fr = f9 ? new[] { FarA, FarB, 0x9F000u } : new[] { FarA, FarB, FarC, FarD };
                const uint Scr = Data + 0x1000;
                P32(m, Pd + 4 * 4, Pt | 7);
                uint PteOf(int pg) => Pt + ((Lin >> 12) + (uint)pg) * 4;
                int np = 2 + rng.Next(3);
                for (int i = 0; i < np; i++) P32(m, PteOf(i), fr[rng.Next(fr.Length)] | 0x67);
                P32(m, PteOf(np), fr[0] | 0x67);
                int endForm = rng.Next(9);
                int[] ty = { 0, 0, 0, 1, 1, 2, 3, 4, 5, 6, 6, 7 };                         // the types of the stubs before the page end
                uint[] at = new uint[ty.Length + 1];
                for (int i = 1; i < ty.Length; i++) at[i] = (uint)(i * 0x100 + rng.Next(0xC0));
                at[^1] = endForm switch { 0 => 0xFF0u + (uint)rng.Next(5), 1 => 0xFF0u + (uint)rng.Next(2), 2 => 0xFF9, 3 => 0xFF0u + (uint)rng.Next(2), 4 => 0xFE8, 5 => 0xFF0u + (uint)rng.Next(2), 6 => 0xFF0u + (uint)rng.Next(7), 7 => 0xFF7, _ => 0xFF0u + (uint)rng.Next(2) };
                int endTy = endForm switch { 0 => 0, 1 => 1, 2 => 10, 3 => 2, 4 => 8, 5 => 3, 6 => 9, 7 => 11, _ => 4 };
                int TyOf(int i) => i < ty.Length ? ty[i] : endTy;
                var immAt = new List<uint>();
                foreach (uint f in fr)
                    for (int i = 0; i < at.Length; i++)
                    {
                        var a = new Asm(m, f + at[i]); int t = TyOf(i);
                        void K() { a.B(0x8D, 0xBC, 0xBF); immAt.Add(a.At); a.D((uint)rng.Next()); }   // lea edi, [edi + 4 edi + K]
                        void Go() { a.B(0xAD, 0xFF, 0xE0); }                                    // lodsd; jmp eax
                        void W3() { a.B(0x89, 0x11, 0x8B, 0x03, 0x8B, 0x45, 0x00); }            // mov [ecx], edx; mov eax, [ebx]; mov eax, [ebp]
                        switch (t)
                        {
                            case 0: K(); Go(); break;
                            case 1: K(); a.B(0xFA, 0xFB, 0x83, 0xC7, rng.Next(1, 127)); Go(); break;
                            case 2: K(); a.B(0xAD, 0x93, 0xAD, 0x89, 0x03); Go(); break;         // write [op1] = op2
                            case 3: K(); a.B(0xAD, 0x8B, 0x00); Go(); break;                     // read [op1]
                            case 4: K(); a.B(0xAD, 0x0F, 0x01, 0x38); Go(); break;               // invlpg [op1]
                            case 5: K(); a.B(0x0F, 0x20, 0xD8, 0x0F, 0x22, 0xD8); K(); Go(); break;
                            case 6: K(); a.B(0xAD, 0x91, 0xAD, 0x92, 0xAD, 0x93, 0xAD, 0x95); W3(); K(); Go(); break;   // ecx edx ebx ebp from the script, then W3
                            case 7: K(); a.B(0xAD, 0x91, 0xAD, 0x92, 0xAD, 0x93, 0xAD, 0x95); Go(); break;              // the registers only (W3 is done by form 6 of the page end)
                            case 8: K(); K(); Go(); break;                                       // starts before the last 16 bytes, runs into them
                            case 9: W3(); Go(); break;                                           // 10 bytes: the W3 itself in the last 16 bytes
                            case 10: K(); break;                                                 // ends on the page's last byte: falls onto the next linear page
                            default: a.B(0xFA, 0xFB); K(); break;                                // CLI, STI, then the same
                        }
                    }
                var sc = new List<uint>(); int steps = 16 + rng.Next(40), cur = 0;
                int regPg = 0; bool regs = false;
                void Ops(int t)
                {
                    int pg = rng.Next(3) == 0 ? rng.Next(np) : cur;                              // most changes hit the page the code runs on
                    uint fv = fr[rng.Next(fr.Length)] | 0x67, l = Lin + (uint)pg * 0x1000;
                    switch (t)
                    {
                        case 2: if (rng.Next(3) == 0) { sc.Add(immAt[rng.Next(immAt.Count)]); sc.Add((uint)rng.Next()); } else { sc.Add(PteOf(pg)); sc.Add(fv); } break;
                        case 3: sc.Add(l + (rng.Next(2) == 0 ? 0x01000000u : 0u) + (uint)rng.Next(0x3f0) * 4); break;
                        case 4: sc.Add(l + (uint)rng.Next(0x1000)); break;
                        case 6: case 7: sc.Add(PteOf(pg)); sc.Add(fv); sc.Add(l + 0x01000000); sc.Add(l); regs = true; regPg = pg; break;
                    }
                }
                P32(m, Data + 0x900, 0);
                for (int i = 0; i < steps; i++)
                {
                    int s = rng.Next(3) == 0 ? at.Length - 1 : rng.Next(at.Length), pg = rng.Next(3) == 0 ? cur : rng.Next(np);
                    if (TyOf(s) == 9 && !regs) s = 9;                                            // (form 9 needs the registers: ty[9] is a 6)
                    cur = pg; sc.Add(Lin + (uint)pg * 0x1000 + at[s]); Ops(TyOf(s));
                    if (TyOf(s) >= 10) cur = Math.Min(pg + 1, np - 1);
                }
                _ = regPg;
                x.MovMemImm(Inner, (uint)inner); x.B(0xEB, 0x00);
                uint it = x.At;
                x.B(0xBE).D(Scr).B(0xAD, 0xFF, 0xE0);                                            // mov esi, script; lodsd; jmp eax
                sc.Add(x.At);
                for (int i = 0; i < sc.Count; i++) P32(m, Scr + (uint)i * 4, sc[i]);
                x.B(0x01, 0x3D).D(Acc).B(0x31, 0x35).D(Acc + 4);
                x.DecMem(Inner); x.Jnz(it);
                break;
            }
            case "rvpf-9f":
            {   // REV-PEFIX, issue 1. Physical page 9F000h: Peek8 caches it as the fetch page from its first 4080 bytes, never from its last 16
                // (InIoMem(pa + 16)). A function in those 16 bytes, entered from page Lin, writes Lin's PTE (FarB), pushes Lin's TLB entry out,
                // reads Lin again, and jumps back to Lin + t: the interpreter still has Lin / FarA as its cached fetch page (+1).
                // Native code that chained through 9F's block takes Lin from the TLB (FarB, +100h).
                kind = 0; jb = false;
                uint pteL = Pt + (Lin >> 12) * 4, t = 0x500 + (uint)rng.Next(0x600), wo = 0x300 + (uint)rng.Next(0x100), lo = 0x100 + (uint)rng.Next(0xC00), eo = 0xFF0 + (uint)rng.Next(7), F9 = Lin + 0x2000;
                P32(m, Pd + 4 * 4, Pt | 7);
                P32(m, pteL, FarA | 0x67); P32(m, pteL + 4, FarB | 0x67); P32(m, pteL + 8, 0x9F000 | 0x67);
                new Asm(m, FarA + t).AddMemImm(Acc, 1).B(0xC3); new Asm(m, FarB + t).AddMemImm(Acc, 0x100).B(0xC3);
                new Asm(m, FarA + wo).B(0xFF, 0xE1);                                             // jmp ecx
                new Asm(m, 0x9F000 + lo).B(0xFF, 0xE1);                                          // jmp ecx (caches 9F as the fetch page)
                new Asm(m, 0x9F000 + eo).B(0x89, 0x16, 0x8B, 0x07, 0x8B, 0x45, 0x00, 0xFF, 0xE3);   // mov [esi], edx; mov eax, [edi]; mov eax, [ebp]; jmp ebx
                void Regs(uint fr2, uint to) => x.B(0xBE).D(pteL).B(0xBA).D(fr2 | 0x67).B(0xBF).D(0x01000000 + Lin).B(0xBD).D(Lin).B(0xB9).D(F9 + eo).B(0xBB).D(to);
                Regs(FarA, Lin + 0x1000 + t); Loop(x, F9 + lo);                                  // 9F's page-end function and FarB's function are hot
                Regs(FarA, Lin + t); Loop(x, F9 + lo);                                           // FarA's too
                Regs(FarA, Lin + t); Loop(x, Lin + wo);                                          // and the way in from Lin
                Regs(FarB, Lin + t); x.Call(Lin + wo);
                x.MovMemImm(pteL, FarA | 0x67); x.ReloadCr3();
                break;
            }
            case "rvpf-alias":
            {   // REV-PEFIX, issue 2. One frame (FarA) at two linear pages, L1 and L2: a block of it is ONE table entry (keyed by the physical address).
                // P at L1 writes L1's PTE (FarB), pushes L1's TLB entry out (an interpreter step: the exit notes P, fetch page L1 / FarA) and reads
                // L1 again. Then a chain through FarD to P at L2 (harmless operands, all native), then a jump to L1 + t, code that never ran:
                // native code leaves. The exit sees the same entry P and keeps the fetch page L1 / FarA (+1); the interpreter, which cached
                // L2 in between, takes L1 from the TLB: FarB (+100h).
                kind = 0; jb = false;
                uint L1 = Lin, L2 = Lin + 0x1000, ptB = Pt + (Lin >> 12) * 4;
                uint po = 0x100 + (uint)rng.Next(0x700), t = 0x900 + (uint)rng.Next(0x500), qo = 0x100 + (uint)rng.Next(0xD00);
                P32(m, Pd + 4 * 4, Pt | 7); P32(m, ptB, FarA | 0x67); P32(m, ptB + 4, FarA | 0x67);
                new Asm(m, FarA + po).B(0xAD, 0x91, 0xAD, 0x92, 0xAD, 0x93, 0xAD, 0x95, 0x89, 0x11, 0x8B, 0x03, 0x8B, 0x45, 0x00, 0xAD, 0xFF, 0xE0);   // ecx edx ebx ebp from the script; mov [ecx], edx; mov eax, [ebx]; mov eax, [ebp]; lodsd; jmp eax
                for (uint r = 0; r < 8; r++) { new Asm(m, FarA + t + r * 0x20).AddMemImm(Acc, 1).B(0xAD, 0xFF, 0xE0); new Asm(m, FarB + t + r * 0x20).AddMemImm(Acc, 0x100).B(0xAD, 0xFF, 0xE0); }
                new Asm(m, FarD + qo).B(0xAD, 0xFF, 0xE0);
                uint sp = Data + 0x1000;
                x.B(0xA1).D(Rounds).B(0xC1, 0xE0, 0x05, 0x05).D(L1 + t).B(0xA3).D(Data + 0x900);   // the cold target of this round: L1 + t + 20h * Rounds
                void Pass(uint fr2, int n2, bool cold)
                {
                    uint s0 = sp; void S(params uint[] v) { foreach (uint q in v) { P32(m, sp, q); sp += 4; } }
                    void Harm() => S(Data + 0x800, 0, Data + 0x800, Data + 0x800);
                    x.MovMemImm(Inner, (uint)n2); x.B(0xEB, 0x00);
                    uint it = x.At; x.B(0xBE).D(s0).B(0xAD, 0xFF, 0xE0);
                    S(FarD + qo, L1 + po, ptB, fr2 | 0x67, 0x01000000 + L1, L1, FarD + qo, L2 + po); Harm();
                    if (cold) S(0);                                                              // (the cold target: written by main)
                    S(x.At);
                    x.DecMem(Inner); x.Jnz(it);
                }
                Pass(FarA, inner, false);
                {   // the slot of the cold target in the second script is filled at run time
                    uint s1 = sp, slotAt = s1 + 12 * 4;
                    x.B(0xA1).D(Data + 0x900).B(0xA3).D(slotAt);
                    Pass(FarB, 1, true);
                }
                x.MovMemImm(ptB, FarA | 0x67); x.ReloadCr3();
                break;
            }
            case "pf-find":
            {   // PEFIX2 (planted error X86_X64ABAMUT=4: LinkFind does not note the linear side). As rvpf-alias (frame FarA at L1 and L2, so P is one table entry),
                // but P@L2 is reached by a far return out of P@L1 (an interpreter step, then LinkFind): the entry stays the same and only the noted XIpD tells
                // L1 from L2. L1's PTE was written before (FarB; the TLB still holds FarA). Then P@L2 -> FarD -> P@L1 with no exit; P@L1 pushes L1's TLB entry out and
                // reads L1 again with two MOV ES, [mem]: HELPER exits, which do not fetch (an interpreter step would set the fetch page right by itself), and
                // jumps to cold code on L1. The interpreter still has L1 / FarA cached (+1); an exit that takes L1 for noted keeps L2 as the fetch page, and L1
                // comes from the TLB: FarB (+100h). P's fourth script word says how it goes on: 0 JMP ECX, 1 PUSH CS / PUSH ECX / RETF, 80000000h the two reads, JMP ECX.
                kind = 0; jb = false;
                uint L1 = Lin, L2 = Lin + 0x1000, ptB = Pt + (Lin >> 12) * 4;
                uint po = 0x100 + (uint)rng.Next(0x700), t = 0x900 + (uint)rng.Next(0x500), qo = 0x100 + (uint)rng.Next(0xD00);
                P32(m, Pd + 4 * 4, Pt | 7); P32(m, ptB, FarA | 0x67); P32(m, ptB + 4, FarA | 0x67);
                foreach (uint f in new[] { FarA, FarB }) new Asm(m, f + po).B(0xAD, 0x93, 0xAD, 0x95, 0xAD, 0x91, 0xAD, 0x0B, 0xC0, 0x74, 0x0A, 0x78, 0x03, 0x0E, 0x51, 0xCB, 0x8E, 0x03, 0x8E, 0x45, 0x00, 0xFF, 0xE1);
                for (uint r = 0; r < 8; r++) { new Asm(m, FarA + t + r * 0x20).AddMemImm(Acc, 1).B(0xAD, 0xFF, 0xE0); new Asm(m, FarB + t + r * 0x20).AddMemImm(Acc, 0x100).B(0xAD, 0xFF, 0xE0); }
                new Asm(m, FarD + qo).B(0xAD, 0xFF, 0xE0); new Asm(m, FarD + qo + 0x40).B(0xAD, 0x91, 0xAD, 0x89, 0x01, 0xAD, 0xFF, 0xE0);   // (+40h: write [op1] = op2)
                uint sp = Data + 0x1000;
                x.B(0xA1).D(Rounds).B(0xC1, 0xE0, 0x05, 0x05).D(L1 + t).B(0xA3).D(Data + 0x900);   // the cold target of this round: L1 + t + 20h * Rounds
                void Pass(uint fr2, int n2, bool cold)
                {
                    uint s0 = sp; void S(params uint[] v) { foreach (uint q in v) { P32(m, sp, q); sp += 4; } }
                    void P(uint to, uint how) => S(Data + 0x800, Data + 0x800, to, how);
                    x.MovMemImm(Inner, (uint)n2); x.B(0xEB, 0x00);
                    uint it = x.At; x.B(0xBE).D(s0).B(0xAD, 0xFF, 0xE0);
                    S(FarD + qo + 0x40, ptB, fr2 | 0x67, L1 + po); P(L2 + po, 1); P(FarD + qo, 0); S(L1 + po, 0x01000000 + L1, L1);
                    if (cold) S(0, 0x80000000, x.At); else S(x.At, 0x80000000);                  // (cold: word 15 is written by main)
                    x.DecMem(Inner); x.Jnz(it);
                }
                Pass(FarA, inner, false);
                uint slotAt = sp + 15 * 4;
                x.B(0xA1).D(Data + 0x900).B(0xA3).D(slotAt);
                Pass(FarB, 1, true);
                x.MovMemImm(ptB, FarA | 0x67); x.ReloadCr3();
                break;
            }
            default: throw new ArgumentException("test: no program " + name);
        }
        x.DecMem(Rounds); x.Jnz(top);
        p.Hlt = x.At; x.B(0xF4, 0xEB, 0xFD);
        return p;
    }

    private static readonly bool RevShort = Environment.GetEnvironmentVariable("X86_REVSHORT") == "1";   // REV-S4
    private static ulong Mix(ulong h, ulong v) { h ^= v; h *= 1099511628211UL; return h ^ h >> 29; }

    // REV-W4: X86_REVW4TRACE=<dir> + X86_REVW4SEEDS=<seed,seed>: one line per compare point of those seeds (the parts of the hash apart), per arm
    private static readonly string? RevTrace = Environment.GetEnvironmentVariable("X86_REVW4TRACE");
    private static readonly HashSet<int> RevTraceSeeds = new((Environment.GetEnvironmentVariable("X86_REVW4SEEDS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse));
    private static string _revArm = "";
    private static readonly (uint Lo, uint Hi)[] RevParts = { (0, 0x1000), (0x1000, 0x3000), (0x3000, 0x10000), (0x10000, 0x12000), (0x12000, 0x7E000), (0x7E000, 0x100000), (0x100000, 0x140000), (0x140000, 0x200000), (0x200000, 0x202000), (0x202000, 0x400000) };

    private static readonly bool BgWait = Environment.GetEnvironmentVariable("X86_ARMFUZZ_BGWAIT") == "1" && Environment.GetEnvironmentVariable("X86_ARMFUZZ_BG") == "1";
    private static string RunProg(I386 cpu, Bus bus, Prog p, int seed, out long instr)
    {
        StreamWriter? tr = RevTrace != null && RevTraceSeeds.Contains(seed) ? new StreamWriter(Path.Combine(RevTrace, $"{_revArm}_{p.Name}_{seed}.txt")) : null;
        var rng = new Random(seed * 104729 + 3);
        Buffer.BlockCopy(p.Img, 0, cpu.Mem, 0, MemSize);
        bus.Irqs = 0;
        cpu.ResetPm(Code); cpu.Cycle = 0; cpu.Intr = false; cpu.ArmResetModel();
        ulong h = 14695981039346656037UL; int points = 0; string end = "cap";
        for (int b = 0; b < 4000; b++)
        {
            int k = rng.Next(10), n = k == 0 ? 1 : k == 1 ? 2 + rng.Next(4) : k < 4 ? 6 + rng.Next(35) : k < 7 ? 41 + rng.Next(260) : 301 + rng.Next(1700);
            if (RevShort && rng.Next(3) != 0) n = 1 + rng.Next(4);   // REV-S4: X86_REVSHORT=1: two batches of three are 1 to 4 instructions long
            if (rng.Next(8) == 0) cpu.RaiseIrq();
            try { cpu.Step(n); }
            catch (I386AbortException e) { end = "abort " + e.Message; break; }
            h = Mix(h, Mix(Mix(cpu.ArmDigest(), cpu.ArmMemHash(Data, Data + 0x2000)), cpu.ArmMemHash(0x7E000, 0x80000) ^ cpu.ArmMemHash(Cnt, Cnt + 0x100)));
            points++;
            if (BgWait && (seed & 3) == 0 && (b is 3 or 9 or 27) && _revArm != "interp") cpu.JitFlush();   // NETGAP: the net's "bg" set-up: one seed in 4 waits for the background compiler after three of its batches, so native code runs in every run, on a loaded PC too (not after every batch: on a PC at 100% that alone was taken for a hang)
            tr?.WriteLine($"{b} n {n} cyc {cpu.Cycle} nip {cpu.NextIp:X8} dig {cpu.ArmDigest():X16} " + string.Join(" ", RevParts.Select(q => $"{q.Lo:X}:{cpu.ArmMemHash(q.Lo, q.Hi):X8}")) + " pd " + BitConverter.ToUInt32(cpu.Mem, (int)Pd).ToString("X") + " pte " + string.Join(",", Enumerable.Range(0, 1024).Where(i => (BitConverter.ToUInt32(cpu.Mem, (int)Pt + i * 4) & 0xfff) != 7).Select(i => $"{i:X}={BitConverter.ToUInt32(cpu.Mem, (int)Pt + i * 4):X}")) + " d400 " + BitConverter.ToUInt32(cpu.Mem, (int)Data + 4).ToString("X") + "," + BitConverter.ToUInt32(cpu.Mem, (int)Data + 8).ToString("X") + "," + BitConverter.ToUInt32(cpu.Mem, (int)Data + 12).ToString("X"));
            if (cpu.Halt) { end = cpu.NextIp == p.Hlt + 1 ? "done" : $"hlt@{cpu.NextIp:X}"; break; }
        }
        h = Mix(h, cpu.ArmMemHash(0, MemSize));
        tr?.Dispose();
        instr = cpu.Cycle;
        uint acc = BitConverter.ToUInt32(cpu.Mem, (int)Data);
        return $"{p.Name} {seed} points {points} instr {cpu.Cycle} end {end} acc {acc:X8} {h:X16}";
    }

    private static int Test(string[] args)
    {
        var arms = X86Arms.Parse(args, "interp,x64");
        // PEFIX: with the default 64 MB arena a run of all programs fills it (4,400 programs, nothing is freed); from there every new region is compiled by
        // il and the last programs of the list test x64 hardly at all (rvpe-stale with planted error 5: 8 of 60 seeds differed instead of 60).
        if (Environment.GetEnvironmentVariable("X86_X64ARENA") == null) { Environment.SetEnvironmentVariable("X86_X64ARENA", "1024"); if (arms.Length == 2) Console.WriteLine("x86link: X86_X64ARENA not set: 1024 MB for this test (the default 64 MB fills up in a run of all programs)"); }
        if (arms.Length == 2) return X86Arms.Pair("x86link", args, arms, 2, false);
        int rc = X86Arms.Apply("x86link", arms[0], 2, false); if (rc != 0) return rc;
        string outPath = X86Arms.Arg(args, "--armout") ?? throw new ArgumentException("--x86link test with one arm needs --armout");
        string? only = X86Arms.Arg(args, "--only");
        int seeds = int.Parse(X86Arms.Arg(args, "--seeds") ?? "40"), first = int.Parse(X86Arms.Arg(args, "--first") ?? "1");
        bool fresh = args.Contains("--fresh");
        using var w = new StreamWriter(outPath) { AutoFlush = true };   // NET200: every line at once, so that a parent can see a child that hangs (--stall)
        var bus = new Bus(); I386? cpu = null; int uses = 0; long total = 0; int notDone = 0;
        _revArm = arms[0];
        // NET200, planted errors in the TEST TOOL ITSELF (never in use; "--x86net" must FAIL its link leg under each):
        //   X86_LINK_HANGTEST=name:seed   every arm but the interpreter never returns from that program (the parent's --stall must kill it)
        //   X86_LINK_INVTEST=1            the x64 arm reports its run as INVALID
        string? hangTest = arms[0] != "interp" ? Environment.GetEnvironmentVariable("X86_LINK_HANGTEST") : null;
        bool x64 = arms[0] == "x64"; var never = new List<string>(); var full = new List<string>(); var noTab = new List<string>();
        foreach (string name in TestNames)
        {
            if (only != null && !only.Split(',').Contains(name)) continue;
            var s0 = x64 ? I386.LinkStats() : new long[16]; long pins = 0;
            for (int s = first; s < first + seeds; s++)
            {
                if (cpu == null || fresh || uses >= 64) { cpu = NewCpu(arms[0], bus); uses = 0; }
                uses++;
                if (hangTest == name + ":" + s) System.Threading.Thread.Sleep(System.Threading.Timeout.Infinite);
                string line = RunProg(cpu, bus, Make(name, s), s, out long ins);
                total += ins; pins += ins; if (!line.Contains(" end done ")) notDone++;
                w.WriteLine(line);
            }
            if (x64)
            {   // fix pass (review REV-S4 2.4): what of this program ran natively, so that a program that never compiles cannot pass silently
                var s1 = I386.LinkStats(); long D(int i) => s1[i] - s0[i];
                w.WriteLine($"#prog {name}: instr {pins}, x64 entries {D(0)}, leaves {D(1)}, interpreter steps from blocks {D(2)}, entries published {D(6)}, steps resumed in the block {D(7)}, re-dispatched {D(8)}, 'fetch page or address' stops {D(10)}"
                    + (Environment.GetEnvironmentVariable("X86_X64COUNT") == "1" ? $", native instructions {D(9)} = {(pins == 0 ? 0 : 100.0 * D(9) / pins):F1}% of all" : ""));
                if (D(0) == 0) never.Add(name);
                if (D(15) != 0) full.Add($"{name} ({D(15)})");
                if (Array.IndexOf(TabNames, name) >= 0)
                {   // W3 fix pass: these programs test the seam only when a step was re-dispatched to another block
                    w.WriteLine($"#prog {name}: steps re-dispatched to ANOTHER block {D(13)}");
                    if (s1[14] != 0 && D(13) == 0) noTab.Add(name);
                }
            }
        }
        if (x64 && Environment.GetEnvironmentVariable("X86_LINK_INVTEST") == "1") w.WriteLine($"{X86Arms.InvalidTag}arm x64: X86_LINK_INVTEST=1 (a planted error of the test tool: the net must fail this leg)");
        if (never.Count > 0) w.WriteLine($"{X86Arms.InvalidTag}arm x64: NO native block ran in program(s) {string.Join(", ", never)}: those lines compare the interpreter with itself");
        // (join W6: not under X86_X64FULL=flush: there a full arena is what is tested, and what does not fit is interpreted until the flush, never il)
        if (full.Count > 0 && Environment.GetEnvironmentVariable("X86_X64FULL") != "flush") w.WriteLine($"{X86Arms.InvalidTag}arm x64: THE CODE ARENA WAS FULL (X86_X64ARENA): regions compiled by il instead of x64 in program(s) {string.Join(", ", full)}: raise X86_X64ARENA or run fewer programs in one process");
        if (noTab.Count > 0) w.WriteLine($"{X86Arms.InvalidTag}arm x64: X86_X64LINK has step and run, and NO step was re-dispatched to another block in program(s) {string.Join(", ", noTab)}: the table resume after a step is not tested");
        var st = arms[0] == "x64" ? I386.LinkStats() : new long[8];
        if (Environment.GetEnvironmentVariable("X86_LINK_SUM") is { Length: > 0 } sumTo) File.WriteAllText(sumTo + "_" + arms[0] + ".txt", I386.BackendSummary());   // (join W7: the back end's report of the programs' process)
        w.WriteLine($"#stat arm {arms[0]} gen {LinkGen} instr {total} programs not ended by main's HLT {notDone}; x64 entries {st[0]} leaves {st[1]} steps {st[2]} helpers {st[3]} published {st[6]}");
        return 0;
    }
}
