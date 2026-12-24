// x64 megasprint, lane COLDI3: --x86tier, the directed tests of the dense tier (X86_TIER=1, I386.Tier.cs, lane COLD200).
//
//   --x86tier test [--arm il|x64] [--hot N] [--seeds N] [--first N] [--only name]
//
// The two holes lane COLD200's report left open (planted errors no tool there could see):
//   pte-dirty   (planted error 4, "no dirty-bit write"): the guest writes a page (the TLB entry gets its write tag, the PTE its
//               dirty bit), CLEARS the dirty bit in the PTE and does NOT flush the TLB, writes the page again and reads the PTE.
//               The interpreter's translation sets the bit again at every write; a record that skips it leaves the bit clear.
//   ro-ring3    (planted error 7, "a write takes the read tag"): ring 3 reads a present, user, READ-ONLY page (the user read tag is
//               set) and then writes it. Every write is a #PF (error code 7); a record that takes the read tag stores through.
//   ro-wp0      the same in ring 0 with CR0.WP set (the supervisor tags).
// The write is drawn from the seed out of every store form the tier has (WriteForm below).
//
// One process, two CPUs: the reference is a CPU bound to the interpreter (the tier is off on it, with its logged line), the other
// runs the tier on EVERYTHING (X86_TIERHOT=1 and a compile threshold that is never reached, unless --hot says otherwise). Both get
// the same batch lengths and interrupts; architectural state, RAM windows and the page table are hashed at every batch end, all of
// RAM at the end. Besides the compare each program has an absolute expectation, so a reference that is wrong is seen too.
// Exit 0 = PASS, 1 = a difference or a missed expectation, 2 = the test did not test (the tier ran no record).
//
// The programs are written here as bytes (TierGen is the version; bump it when a program changes).

using System;
using System.Collections.Generic;
using System.Linq;
using NesEmulator.X86;

namespace BrokenNes.Workshop.X86;

internal static class X86TierCli
{
    private const int TierGen = 1;
    private const int MemSize = 0x400000;
    private const uint Gdt = 0x1000, Idt = 0x2000, Stubs = 0x3000, Tss = 0x6000, Sys = 0x7000, Cnt = 0x7100, Pd = 0x10000, Pt = 0x11000, StackTop = 0x7F000,
        UStack = 0x7C000, Code = 0x100000, Data = 0x200000, PL = 0x303000, PtePL = Pt + (PL >> 12) * 4,
        Acc = Data, Rounds = Data + 0x10, Inner = Data + 0x14, SaveEsp = Data + 0x78, PfCount = Cnt + 0x44;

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

    private sealed class Asm
    {
        public readonly byte[] M; public uint At;
        public Asm(byte[] m, uint at) { M = m; At = at; }
        public Asm B(params int[] b) { foreach (int x in b) M[At++] = (byte)x; return this; }
        public Asm D(uint v) { M[At++] = (byte)v; M[At++] = (byte)(v >> 8); M[At++] = (byte)(v >> 16); M[At++] = (byte)(v >> 24); return this; }
        public Asm Jmp(uint to) { B(0xE9); return D(to - (At + 4)); }
        public Asm Jnz(uint to) { B(0x0F, 0x85); return D(to - (At + 4)); }
        public Asm MovEaxImm(uint v) { B(0xB8); return D(v); }
        public Asm MovMemImm(uint a, uint v) { B(0xC7, 0x05); D(a); return D(v); }
        public Asm IncMem(uint a) { B(0xFF, 0x05); return D(a); }
        public Asm DecMem(uint a) { B(0xFF, 0x0D); return D(a); }
        public Asm AndMemImm(uint a, uint v) { B(0x81, 0x25); D(a); return D(v); }
    }

    private static void Put8(byte[] m, uint a, params uint[] b) { for (int i = 0; i < b.Length; i++) m[a + i] = (byte)b[i]; }
    private static void SetGate(byte[] m, int n, uint h, uint fl) { Put8(m, Idt + (uint)n * 8, h & 0xff, h >> 8 & 0xff, 0x08, 0, 0, fl, h >> 16 & 0xff, h >> 24); }
    private static void P32(byte[] m, uint a, uint v) { m[a] = (byte)v; m[a + 1] = (byte)(v >> 8); m[a + 2] = (byte)(v >> 16); m[a + 3] = (byte)(v >> 24); }

    /// <summary>The common image (the link test's): GDT (08 flat code, 10 flat data, 40 / 48 the same for ring 3, 50 a TSS), IDT
    /// (interrupts 20..27 count and return, everything else halts), identity page tables for the first 4 MB (user, writable),
    /// paging and CR0.WP on, IF on, the registers cleared. Returns the writer at main.</summary>
    private static Asm Image(byte[] m)
    {
        Put8(m, Gdt + 0x08, 0xFF, 0xFF, 0, 0, 0, 0x9B, 0xCF, 0); Put8(m, Gdt + 0x10, 0xFF, 0xFF, 0, 0, 0, 0x93, 0xCF, 0);
        Put8(m, Gdt + 0x40, 0xFF, 0xFF, 0, 0, 0, 0xFA, 0xCF, 0); Put8(m, Gdt + 0x48, 0xFF, 0xFF, 0, 0, 0, 0xF2, 0xCF, 0);
        Put8(m, Gdt + 0x50, 0x67, 0x00, Tss & 0xff, Tss >> 8 & 0xff, Tss >> 16 & 0xff, 0x89, 0x00, 0x00);
        P32(m, Tss + 4, 0x7E800); P32(m, Tss + 8, 0x10);
        for (uint n = 0; n < 256; n++)
        {
            uint stub = Stubs + n * 8;
            SetGate(m, (int)n, stub, 0x8E);
            if (n is >= 0x20 and <= 0x27) { Put8(m, stub, 0xFF, 0x05); P32(m, stub + 2, Cnt + (n & 0x1f) * 4); m[stub + 6] = 0xCF; }
            else Put8(m, stub, 0xF4, 0xEB, 0xFD);
        }
        P32(m, Sys, 0x5F | Gdt << 16); P32(m, Sys + 4, Gdt >> 16); P32(m, Sys + 8, 0x7ff | Idt << 16); P32(m, Sys + 12, Idt >> 16);
        P32(m, Pd, Pt | 7);
        for (uint i = 0; i < 1024; i++) P32(m, Pt + i * 4, i << 12 | 7);
        var x = new Asm(m, Code);
        x.B(0x0F, 0x01, 0x15).D(Sys).B(0x0F, 0x01, 0x1D).D(Sys + 8);
        x.MovEaxImm(Pd).B(0x0F, 0x22, 0xD8, 0x0F, 0x20, 0xC0, 0x0D).D(0x80010000).B(0x0F, 0x22, 0xC0, 0xEB, 0x00);
        x.MovEaxImm(0x10).B(0x8E, 0xD8, 0x8E, 0xC0, 0x8E, 0xD0, 0x8E, 0xE0, 0x8E, 0xE8).B(0xBC).D(StackTop);
        x.B(0xEA).D(x.At + 6).B(0x08, 0x00);
        x.B(0x68).D(0x202).B(0x9D);                                                        // IF on
        x.B(0x31, 0xC0, 0x31, 0xDB, 0x31, 0xD2, 0x31, 0xF6, 0x31, 0xFF, 0x31, 0xED);      // eax ebx edx esi edi ebp = 0
        return x;
    }

    private static readonly string[] FormNames = { "mov [m],eax", "mov dword [m],imm", "add [m],eax", "mov [m],al", "inc dword [m]", "add dword [m],imm", "mov byte [m],imm",
        "mov [m],ax (66)", "add byte [m],imm", "sete [m]", "mov [edi],eax", "mov [edi+esi*4+8],eax", "xor [m],al", "and word [m],imm (66)", "push eax (esp in the page)", "call (esp in the page)" };
    private const int FormPush = 14, FormCall = 15;

    /// <summary>One store into the page at <paramref name="a"/>, in one of the tier's store forms. Returns the length of the storing
    /// instruction itself (what a #PF handler must skip).</summary>
    private static uint WriteForm(Asm x, int form, uint a)
    {
        switch (form)
        {
            case 0: x.B(0x89, 0x05).D(a); return 6;
            case 1: x.B(0xC7, 0x05).D(a).D(0x13572468); return 10;
            case 2: x.B(0x01, 0x05).D(a); return 6;
            case 3: x.B(0x88, 0x05).D(a); return 6;
            case 4: x.B(0xFF, 0x05).D(a); return 6;
            case 5: x.B(0x81, 0x05).D(a).D(0x01020304); return 10;
            case 6: x.B(0xC6, 0x05).D(a).B(0x5A); return 7;
            case 7: x.B(0x66, 0x89, 0x05).D(a); return 7;
            case 8: x.B(0x80, 0x05).D(a).B(0x11); return 7;
            case 9: x.B(0x0F, 0x94, 0x05).D(a); return 7;
            case 10: x.B(0xBF).D(a).B(0x89, 0x07); return 2;                               // mov edi, a; mov [edi], eax
            case 11: x.B(0xBF).D(a - 8).B(0x56, 0x31, 0xF6).B(0x89, 0x44, 0xB7, 0x08).B(0x5E); return 4;   // mov edi, a-8; push esi; xor esi,esi; mov [edi+esi*4+8], eax; pop esi  (the handler skips 4: the POP still runs)
            case 12: x.B(0x30, 0x05).D(a); return 6;
            case 13: x.B(0x66, 0x81, 0x25).D(a).B(0xF0, 0x0F); return 9;
            case FormPush: x.B(0x89, 0xE6).B(0xBC).D(a + 0x400).B(0x50).B(0x89, 0xF4); return 1;   // mov esi, esp; mov esp, a+400h; push eax; mov esp, esi
            case FormCall:
            {   // mov esi, esp; mov esp, a+400h; call f; (f:) mov esp, esi    (the CALL's push is the store; a handler skips the CALL: 5)
                x.B(0x89, 0xE6).B(0xBC).D(a + 0x400).B(0xE8).D(0).B(0x89, 0xF4); return 5;
            }
            default: throw new ArgumentException("form " + form);
        }
    }

    private sealed class Prog { public string Name = "", Form = ""; public byte[] Img = Array.Empty<byte>(); public uint Hlt; public Func<byte[], string?> Expect = _ => null; }

    private static readonly string[] TestNames = { "pte-dirty", "ro-ring3", "ro-wp0" };

    private static Prog Make(string name, int seed)
    {
        var rng = new Random(seed * 7919 + name.Length * 31 + name[0]);
        var m = new byte[MemSize];
        var p = new Prog { Name = name, Img = m };
        int rounds = 6 + rng.Next(30);
        uint pad = (uint)rng.Next(0x40), off = (uint)rng.Next(0x380) & ~3u;
        var x = Image(m);
        for (uint i = 0; i < pad; i++) x.B(0x90);
        for (uint i = 0; i < 0x1000; i += 4) P32(m, PL + i, 0xA5000000 | i * 0x10001);
        switch (name)
        {
            case "pte-dirty":
            {
                // ring 0. A round: a store into the page (round 1: the TLB refill; the entry gets its write tag and the PTE its dirty
                // bit), AND [pte], ~40h with NO flush, the store under test, then the PTE's dirty bit is added into [Acc].
                // The interpreter's TranslateLpgno sets the bit again at the second store, so [Acc] = rounds * 40h.
                int form = (seed - 1) % FormNames.Length; p.Form = FormNames[form];
                x.MovMemImm(Rounds, (uint)rounds);
                x.B(0xEB, 0x00);
                uint top = x.At;
                x.B(0x89, 0x05).D(PL + 0x20 + off);                                        // mov [PL + 20h + off], eax
                x.B(0xFA);                                                                 // cli: no interrupt between the clear and the read (an IRQ's own pushes are on another page, but keep the window closed)
                x.AndMemImm(PtePL, ~0x40u);                                                // the guest clears D and does not flush
                WriteForm(x, form, PL + off);
                x.B(0x8B, 0x0D).D(PtePL);                                                  // mov ecx, [pte]
                x.B(0xFB);                                                                 // sti
                x.B(0x83, 0xE1, 0x40);                                                     // and ecx, 40h
                x.B(0x01, 0x0D).D(Acc);                                                    // add [Acc], ecx
                x.B(0x40);                                                                 // inc eax
                x.DecMem(Rounds); x.Jnz(top);
                uint want = (uint)rounds * 0x40;
                p.Expect = mem => BitConverter.ToUInt32(mem, (int)Acc) == want ? null : $"[Acc] = {BitConverter.ToUInt32(mem, (int)Acc):X} and not {want:X}: the PTE's dirty bit was not set again in {(want - BitConverter.ToUInt32(mem, (int)Acc)) / 0x40} of {rounds} rounds";
                break;
            }
            case "ro-ring3": case "ro-wp0":
            {
                // The page is present, user, READ-ONLY. A round: a read of it (the read tag of this privilege is set), then the store
                // under test: a #PF every time. The handler counts it, skips the storing instruction and returns.
                bool ring3 = name == "ro-ring3";
                int nf = ring3 ? FormNames.Length : FormPush;                              // ring 0: no push forms (a fault on the stack is a double fault)
                int form = (seed - 1) % nf; p.Form = FormNames[form];
                P32(m, PtePL, PL | 5);
                uint ue = Code + 0x8000 + (uint)rng.Next(0x800), h14 = Code + 0xB000 + (uint)rng.Next(0x800), h31 = Code + 0xA000 + (uint)rng.Next(0x800);
                var u = ring3 ? new Asm(m, ue) : x;
                if (ring3) u.MovEaxImm(0x4B).B(0x8E, 0xD8, 0x8E, 0xC0);
                u.MovMemImm(Inner, (uint)rounds);
                u.B(0xEB, 0x00);
                uint uit = u.At;
                u.B(0x8B, 0x15).D(PL + 0x14 + off);                                        // mov edx, [PL + 14h + off]
                u.B(0x01, 0x15).D(Acc);                                                    // add [Acc], edx
                uint skip = WriteForm(u, form, PL + off);
                u.B(0x43);                                                                 // inc ebx
                u.DecMem(Inner); u.Jnz(uit);
                var h = new Asm(m, h14);
                h.IncMem(PfCount).B(0x83, 0xC4, 0x04).B(0x81, 0x04, 0x24).D(skip).B(0xCF);  // inc [PfCount]; add esp, 4; add dword [esp], skip; iret
                SetGate(m, 14, h14, 0x8E);
                if (ring3)
                {
                    u.B(0xCD, 0x31);
                    SetGate(m, 0x31, h31, 0xEE);
                    var a31 = new Asm(m, h31);
                    a31.B(0x8B, 0x25).D(SaveEsp).MovEaxImm(0x10).B(0x8E, 0xD8, 0x8E, 0xC0); uint fixCont = a31.At + 1; a31.Jmp(0);
                    x.MovEaxImm(0x50).B(0x0F, 0x00, 0xD8);                                 // ltr ax
                    x.B(0x89, 0x25).D(SaveEsp);                                            // mov [SaveEsp], esp
                    x.B(0x6A, 0x4B).B(0x68).D(UStack).B(0x68).D(0x202).B(0x6A, 0x43).B(0x68).D(ue).B(0xCF);
                    P32(m, fixCont, x.At - (fixCont + 4));
                    x.B(0x68).D(0x202).B(0x9D);                                            // cont: IF on again
                }
                var page = new byte[0x1000]; Buffer.BlockCopy(m, (int)PL, page, 0, 0x1000);
                p.Expect = mem =>
                {
                    uint pf = BitConverter.ToUInt32(mem, (int)PfCount);
                    if (pf != (uint)rounds) return $"{pf} page faults and not {rounds}: {rounds - (int)pf} stores into the read-only page did not fault";
                    for (int i = 0; i < 0x1000; i++) if (mem[PL + i] != page[i]) return $"the read-only page changed at {PL + i:X}";
                    if ((mem[PtePL] & 0x40) != 0) return "the read-only page's PTE has its dirty bit set";
                    return null;
                };
                break;
            }
            default: throw new ArgumentException("test: no program " + name);
        }
        p.Hlt = x.At; x.B(0xF4, 0xEB, 0xFD);
        return p;
    }

    private static ulong Mix(ulong h, ulong v) { h ^= v; h *= 1099511628211UL; return h ^ h >> 29; }

    private static string RunProg(I386 cpu, Bus bus, Prog p, int seed, out string? miss)
    {
        var rng = new Random(seed * 104729 + 3);
        Buffer.BlockCopy(p.Img, 0, cpu.Mem, 0, MemSize);
        bus.Irqs = 0;
        cpu.ResetPm(Code); cpu.Cycle = 0; cpu.Intr = false; cpu.ArmResetModel();
        ulong h = 14695981039346656037UL; int points = 0; string end = "cap";
        for (int b = 0; b < 4000; b++)
        {
            int k = rng.Next(10), n = k == 0 ? 1 : k == 1 ? 2 + rng.Next(4) : k < 4 ? 6 + rng.Next(35) : k < 7 ? 41 + rng.Next(260) : 301 + rng.Next(1700);
            if (rng.Next(8) == 0) cpu.RaiseIrq();
            try { cpu.Step(n); }
            catch (I386AbortException e) { end = "abort " + e.Message; break; }
            h = Mix(h, Mix(Mix(cpu.ArmDigest(), cpu.ArmMemHash(Data, Data + 0x2000)), cpu.ArmMemHash(0x7B000, 0x80000) ^ cpu.ArmMemHash(Cnt, Cnt + 0x100)));
            h = Mix(h, cpu.ArmMemHash(PL, PL + 0x1000) ^ cpu.ArmMemHash(Pd, Pt + 0x1000));
            points++;
            if (cpu.Halt) { end = cpu.NextIp == p.Hlt + 1 ? "done" : $"hlt@{cpu.NextIp:X}"; break; }
        }
        h = Mix(h, cpu.ArmMemHash(0, MemSize));
        miss = end != "done" ? "the program did not reach main's HLT: " + end : p.Expect(cpu.Mem);
        return $"points {points} instr {cpu.Cycle} end {end} acc {BitConverter.ToUInt32(cpu.Mem, (int)Acc):X8} pf {BitConverter.ToUInt32(cpu.Mem, (int)PfCount)} pte {BitConverter.ToUInt32(cpu.Mem, (int)PtePL):X8} {h:X16}";
    }

    public static int Run(string[] args)
    {
        if (args.Length < 2 || !args[1].Equals("test", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("--x86tier test [--arm il|x64] [--hot N] [--seeds N] [--first N] [--only name[,name]]   (planted errors: X86_TIERMUT=n)");
            return 2;
        }
        string arm = (X86Arms.Arg(args, "--arm") ?? "x64").ToLowerInvariant();
        if (arm != "il" && arm != "x64") { Console.Error.WriteLine("--x86tier test: --arm il or x64 (the interpreter is the reference)"); return 2; }
        int hot = int.Parse(X86Arms.Arg(args, "--hot") ?? "1000000000");
        // this process: the tier on, on everything; must be set before anything touches I386
        Environment.SetEnvironmentVariable("X86_TIER", "1");
        Environment.SetEnvironmentVariable("X86_TIERSTAT", "1");
        if (Environment.GetEnvironmentVariable("X86_TIERHOT") == null) Environment.SetEnvironmentVariable("X86_TIERHOT", "1");
        int rc = X86Arms.Apply("x86tier", arm, hot, false); if (rc != 0) return rc;
        string? only = X86Arms.Arg(args, "--only");
        int seeds = int.Parse(X86Arms.Arg(args, "--seeds") ?? "48"), first = int.Parse(X86Arms.Arg(args, "--first") ?? "1");
        Console.WriteLine($"x86tier test gen {TierGen}: reference = interpreter, under test = arm {arm} with X86_TIER=1 (compile threshold {hot}); env: "
            + string.Join(" ", new[] { "X86_TIERHOT", "X86_TIERMUT", "X86_TIERCHK", "X86_TIERPFX", "X86_TIERREDO", "X86_TIERBITS", "X86_PTEDCACHE" }.Select(k => k + "=" + (Environment.GetEnvironmentVariable(k) ?? "-"))));
        var bus = new Bus();
        int bad = 0, lines = 0, refBad = 0; var notTested = new List<string>(); var failForms = new SortedDictionary<string, SortedSet<string>>();
        foreach (string name in TestNames)
        {
            if (only != null && !only.Split(',').Contains(name)) continue;
            long rec0 = I386.TierStats()[1]; int progBad = 0;
            for (int s = first; s < first + seeds; s++)
            {
                var pr = Make(name, s);
                var refCpu = new I386(CpuModel.PentiumII, MemSize, bus); if (!refCpu.SetArm("interp", out string why)) throw new InvalidOperationException(why);
                var cpu = new I386(CpuModel.PentiumII, MemSize, bus); if (!cpu.SetArm(arm, out why)) throw new InvalidOperationException(why);
                string lr = RunProg(refCpu, bus, pr, s, out string? missR);
                string lt = RunProg(cpu, bus, pr, s, out string? missT);
                lines++;
                if (missR != null) { refBad++; Console.WriteLine($"REFERENCE UNEXPECTED {name} seed {s} form '{pr.Form}': {missR}\n   interp: {lr}"); }
                if (lr != lt || missT != null)
                {
                    bad++; progBad++;
                    if (!failForms.TryGetValue(name, out var set)) failForms[name] = set = new SortedSet<string>();
                    set.Add(pr.Form);
                    if (progBad <= 4) Console.WriteLine($"DIFFERENT {name} seed {s} form '{pr.Form}'{(missT != null ? ": " + missT : "")}\n   interp: {lr}\n   tier  : {lt}");
                }
            }
            long rec = I386.TierStats()[1] - rec0;
            Console.WriteLine($"x86tier: {name}: {seeds} seeds, {progBad} different, tier records run {rec}");
            if (rec == 0) notTested.Add(name);
        }
        foreach (var (name, set) in failForms) Console.WriteLine($"x86tier: {name}: store forms with a difference ({set.Count}): {string.Join("; ", set)}");
        if (notTested.Count > 0) { Console.WriteLine($"x86tier: INVALID: the tier ran NO record in {string.Join(", ", notTested)}: nothing was tested (exit 2)"); return 2; }
        bool pass = bad == 0 && refBad == 0;
        Console.WriteLine($"x86tier test: {(pass ? "PASS" : "FAIL")}: {lines} program runs, {bad} different from the interpreter or off their expectation, {refBad} where the interpreter itself missed the expectation");
        return pass ? 0 : 1;
    }
}
