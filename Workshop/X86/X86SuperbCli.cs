using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using NesEmulator.X86;

namespace BrokenNes.Workshop.X86;

/// <summary>
/// <c>--x86superb [--seeds N] [--first S] [--batches B] [--arms TEXT]</c>: the exactness fuzz of the cross-page superblocks (X86_SUPERB, ticket X86-JIT M1).
/// Each seed builds a random 32-bit paged guest: ~24 functions on ~14 code pages that CALL, jump and RET across pages (nested calls, RET n,
/// tail jumps, cross-page Jcc, returns to a changed address), with loops, memory operands that split over pages, and CMP + Jcc folds. Guest services (INT) unmap and
/// write-protect data, stack and code pages (the page-fault handler maps them again and retries), swap a code page for a twin with other constants,
/// and patch code; the guest also stores into code from inside a region, keeps its stack on a code page, and (ring 0) calls past the CS limit.
/// Two cores run it in lockstep, one compiled (compile threshold 4, synchronous), one interpreting only; the batch length is random (1 step
/// to 1024) with random interrupts, and after EVERY batch the whole saved state (registers, flags, lazy flags, segments, CR2, exception,
/// clock, all of memory) must be equal. The run is made in child processes: superblocks on (sync), on (background compiler, random install),
/// off; and the hot lists of X86_AHEAD across save states. Exit 0 = all equal and the superblocks were really used.
/// </summary>
internal static class X86SuperbCli
{
    private const int Mem = 0x200000;
    private const uint Pd = 0x8000, Pt = 0x9000, Idt = 0x6000, Gdt = 0x7000, Tss = 0x7400, Hnd = 0x10000, Vars = 0x18000, KStack = 0x1C000,
        Code = 0x40000, Twin = 0x80000, Data = 0xC0000, Main = 0x30000, Stack = 0x38000;
    private const int CodePages = 14, DataPages = 12;

    /// <summary>X86_SUPERDEV=1 (WALL item 1, the device-page twin arm): two data pages are mapped under paging onto device memory, one in the VGA
    /// window (0xA0000) and one in the high LFB range (0xE0000000). The device keeps its own bytes and counts every access; a read returns its
    /// byte mixed with the access count, so a JIT that drops, repeats, reorders or splits a device access differently from the interpreter shows.</summary>
    private static readonly bool Dev = Environment.GetEnvironmentVariable("X86_SUPERDEV") == "1";
    // r7: width logging is the DEFAULT of the device twin (catches split 32-bit accesses, planted faults 3/13); X86_SUPERDEVW=0 = the old byte-only device
    private static readonly bool DevW = Dev && Environment.GetEnvironmentVariable("X86_SUPERDEVW") != "0";
    private sealed class Bus : IX86Bus
    {
        public byte In8(int port) => 0xff; public void Out8(int port, byte v) { }
        public ushort In16(int port) => 0xffff; public void Out16(int port, ushort v) { }
        public uint In32(int port) => 0xffffffff; public void Out32(int port, uint v) { }
        public bool MapsIoMem => Dev;
        public readonly byte[] D = new byte[0x2000]; public long N; public ulong H = 1469598103934665603;
        private int Ix(uint a) => (a >= 0xe0000000 ? 0x1000 : 0) + (int)(a & 0xfff);
        private void Mix(uint a, uint v, int k) { N++; H = (H ^ a ^ (ulong)v << 32 ^ (ulong)k << 60) * 1099511628211; }
        public byte MemRead8(uint a) { Mix(a, 0, 1); return (byte)(D[Ix(a)] ^ (byte)N); }
        public void MemWrite8(uint a, byte v) { Mix(a, v, 2); D[Ix(a)] = v; }
        // width logging (r4 twinfault, default since r7; X86_SUPERDEVW=0 turns it off): the device also logs the WIDTH of each bus call (a real card sees one 32-bit cycle, not two 16-bit ones),
        // so a compiled access split or merged differently from the interpreter shows too (without it, widths fold into the same byte stream)
        public ushort MemRead16(uint a) { if (DevW) Mix(a, 16, 3); return (ushort)(MemRead8(a) | MemRead8(a + 1) << 8); }
        public void MemWrite16(uint a, ushort v) { if (DevW) Mix(a, 16, 4); MemWrite8(a, (byte)v); MemWrite8(a + 1, (byte)(v >> 8)); }
        public uint MemRead32(uint a) { if (DevW) Mix(a, 32, 3); return (uint)(DevW ? MemRead8(a) | MemRead8(a + 1) << 8 | MemRead8(a + 2) << 16 | MemRead8(a + 3) << 24 : MemRead16(a) | MemRead16(a + 2) << 16); }
        public void MemWrite32(uint a, uint v) { if (DevW) { Mix(a, 32, 4); MemWrite8(a, (byte)v); MemWrite8(a + 1, (byte)(v >> 8)); MemWrite8(a + 2, (byte)(v >> 16)); MemWrite8(a + 3, (byte)(v >> 24)); return; } MemWrite16(a, (ushort)v); MemWrite16(a + 2, (ushort)(v >> 16)); }
        public int AckIrq() => 0x20;
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<I386, Bus> Buses = new();
    private static I386 NewCpu(Bus? bus = null) { bus ??= new Bus(); var c = new I386(CpuModel.PentiumMmx, Mem, bus); Buses.Add(c, bus); return c; }
    internal static long DevAccesses;

    private sealed class Asm
    {
        public readonly List<byte> B = new(); public readonly uint Org;
        public Asm(uint org) { Org = org; }
        public uint Here => Org + (uint)B.Count;
        public Asm Db(params int[] b) { foreach (int x in b) B.Add((byte)x); return this; }
        public Asm D32(uint v) { B.AddRange(BitConverter.GetBytes(v)); return this; }
        public Asm Call(uint to) { Db(0xE8); return D32(to - (Here + 4)); }
        public Asm Jmp(uint to) { Db(0xE9); return D32(to - (Here + 4)); }
        public Asm Jcc(int c, uint to) { Db(0x0F, 0x80 | c); return D32(to - (Here + 4)); }
        public void Put(byte[] m) => B.ToArray().CopyTo(m, (int)Org);
    }

    public static int Run(string[] args)
    {
        string? Opt(string n) { int i = Array.IndexOf(args, n); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        int seeds = int.Parse(Opt("--seeds") ?? "60"), first = int.Parse(Opt("--first") ?? "0"), batches = int.Parse(Opt("--batches") ?? "3000");
        if (Array.IndexOf(args, "--child") >= 0) return Child(first, seeds, batches);
        string ah = Path.Combine(Path.GetTempPath(), "bn-x86ahead-" + Guid.NewGuid().ToString("N")[..8]);
        var arms = new (string name, (string, string)[] env)[]
        {
            ("superb at once, sync", new[] { ("X86_SUPERB", "1"), ("X86_SUPERTIER", "0"), ("X86_JITSYNC", "1"), ("X86_JITHOT", "4") }),
            ("superb tier-up, sync", new[] { ("X86_SUPERB", "1"), ("X86_SUPERTIER", "1"), ("X86_SUPERBUSY", "0"), ("X86_SUPERHOT", "1"), ("X86_JITSYNC", "1"), ("X86_JITHOT", "4") }),
            ("superb tier-up, async", new[] { ("X86_SUPERB", "1"), ("X86_SUPERTIER", "1"), ("X86_SUPERBUSY", "0"), ("X86_SUPERHOT", "1"), ("X86_SUPERPEND", "4"), ("X86_JITDELAY", "3"), ("X86_JITHOT", "4") }),
            ("superb sync max400, cut to 9 KB of IL", new[] { ("X86_SUPERB", "1"), ("X86_SUPERTIER", "0"), ("X86_JITSYNC", "1"), ("X86_JITHOT", "2"), ("X86_SUPERBMAX", "400"), ("X86_JITILMAX", "9000") }),
            ("off", new[] { ("X86_SUPERB", "0"), ("X86_JITSYNC", "1"), ("X86_JITHOT", "4") }),
            // the hot lists beside save states (X86_AHEAD, I386.Ahead.cs): every quarter of the run goes on in a fresh core, from the state and its list
            ("ahead superb sync", new[] { ("X86_SUPERB", "1"), ("X86_JITSYNC", "1"), ("X86_JITHOT", "4"), ("X86_AHEAD", ah) }),
            ("ahead superb async", new[] { ("X86_SUPERB", "1"), ("X86_JITDELAY", "3"), ("X86_JITHOT", "4"), ("X86_AHEAD", ah) }),
            ("ahead wait", new[] { ("X86_SUPERB", "0"), ("X86_JITHOT", "4"), ("X86_AHEADWAIT", "50"), ("X86_AHEAD", ah) }),
        };
        int bad = 0;
        string only = Opt("--arms") ?? "";   // (only the arms whose name holds this text)
        foreach (var (name, env) in arms.Where(x => x.name.Contains(only)))
        {
            string exe = Environment.ProcessPath!;
            var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) psi.ArgumentList.Add(typeof(X86SuperbCli).Assembly.Location);
            foreach (var a in new[] { "--x86superb", "--child", "--seeds", seeds.ToString(), "--first", first.ToString(), "--batches", batches.ToString() }) psi.ArgumentList.Add(a);
            foreach (var k in new[] { "X86_NOJIT", "X86_JITSYNC", "X86_JITDELAY", "X86_SUPERBMAX", "X86_AHEAD", "X86_AHEADWAIT", "X86_AHEADRO", "X86_SUPERTIER", "X86_SUPERHOT", "X86_SUPERPEND", "X86_JITILMAX", "X86_SUPERBUSY" }) psi.Environment.Remove(k);
            foreach (var (k, v) in env) psi.Environment[k] = v;
            using var p = Process.Start(psi)!;
            string o = p.StandardOutput.ReadToEnd(); p.WaitForExit();
            foreach (var l in o.Split('\n')) if (l.Contains("DIFF") || l.StartsWith("superbfuzz:")) Console.WriteLine($"[{name}] {l.Trim()}");
            if (p.ExitCode != 0) bad++;
        }
        if (Directory.Exists(ah)) { foreach (var f in Directory.GetFiles(ah, "*.xah")) File.Delete(f); Directory.Delete(ah); }
        Console.WriteLine(bad == 0 ? "x86superb: OK" : $"x86superb: {bad} ARM(S) FAILED");
        return bad == 0 ? 0 : 1;
    }

    private static int Child(int first, int seeds, int batches)
    {
        int bad = 0; long limRounds = 0, regions = 0, calls = 0, rets = 0, pages = 0, compiled = 0, inval = 0, instr = 0; var svc = new long[8];
        for (int s = first; s < first + seeds; s++)
        {
            var (ok, cpu) = Case(s, batches);
            if (!ok) bad++;
            regions += cpu.SuperRegions; calls += cpu.SuperCalls; rets += cpu.SuperRets; pages += cpu.SuperPages; compiled += cpu.JitCompiled; inval += cpu.JitInvalid; instr += cpu.Cycle;
            for (int i = 0; i < 8; i++) svc[i] += BitConverter.ToUInt32(cpu.Mem, (int)Vars + 4 * i);
            limRounds += BitConverter.ToUInt32(cpu.Mem, (int)Vars + 0x64);
        }
        Console.WriteLine($"superbfuzz: seeds {first}..{first + seeds - 1} batches {batches} each, bad {bad}; clock {instr}, regions compiled {compiled}, superblocks {regions} (pages {pages}, calls {calls}, return edges {rets}), invalidated {inval}; guest events: page faults {svc[0]}, unmaps {svc[1]}, twin swaps {svc[2]}, write-protects {svc[3]}, patches {svc[4]}, irqs {svc[5]}, #GP {svc[6]}, data-limit #GP {svc[7]}, CS-limit rounds {limRounds}");
        bool on = Environment.GetEnvironmentVariable("X86_SUPERB") == "1";
        if (on && (regions == 0 || calls == 0 || rets == 0)) { Console.WriteLine("superbfuzz: DIFF no superblock was made"); bad++; }
        if (Ahead) { Console.WriteLine($"superbfuzz: hot lists: {AhStat.loads} loads, {AhStat.posted} regions compiled ahead, {AhStat.late} at a later visit, {AhStat.waiting} without their bytes at the load"); if (AhStat.posted == 0) { Console.WriteLine("superbfuzz: DIFF no region was compiled ahead"); bad++; } }
        if (Dev) { Console.WriteLine($"superbfuzz: device pages on, device accesses {DevAccesses}"); if (DevAccesses == 0) { Console.WriteLine("superbfuzz: DIFF no device access"); bad++; } }
        return bad == 0 ? 0 : 1;
    }
    private static readonly bool Ahead = Environment.GetEnvironmentVariable("X86_AHEAD") is { Length: > 0 };
    private static (long loads, long posted, long late, long waiting) AhStat;
    /// <summary>The same machine in a new core, from its saved state (both cores: a load drops the TLB).</summary>
    private static I386 Reload(I386 from, byte[] buf, int len, bool interp)
    {
        var c = NewCpu(Buses.TryGetValue(from, out var fb) ? fb : null); if (interp) c.InterpretOnly();
        using (var r = new BinaryReader(new MemoryStream(buf, 0, len))) c.LoadState(r);
        if (interp) return c;
        from.AheadSaved(); I386.AheadFlush(); c.AheadLoaded();
        AhStat.loads++; AhStat.posted += c.AhPosted; AhStat.waiting += c.AhNotYet; AhStat.late += from.AhLate;
        return c;
    }

    private static (bool ok, I386 cpu) Case(int seed, int batches)
    {
        var a = NewCpu(); var b = NewCpu();
        b.InterpretOnly();
        var rng = new Random(7000 + seed);
        Build(rng, seed, a); 
        Array.Copy(a.Mem, b.Mem, Mem); b.MemTouched(); a.MemTouched();
        a.ResetPm(Main); b.ResetPm(Main);
        byte[] sa = new byte[Mem + 4096], sb = new byte[Mem + 4096];
        int style = rng.Next(4);
        for (int n = 0; n < batches; n++)
        {
            int len = style == 0 || rng.Next(6) == 0 ? 1 + rng.Next(6) : style == 1 ? 1 + rng.Next(80) : rng.Next(3) == 0 ? 1 + rng.Next(80) : 1024;
            if (rng.Next(20) == 0) { a.RaiseIrq(); b.RaiseIrq(); }
            string? ea = null, eb = null;
            try { a.Step(len); } catch (Exception e) { ea = e.GetType().Name + " " + e.Message; }
            try { b.Step(len); } catch (Exception e) { eb = e.GetType().Name + " " + e.Message; }
            int la = Save(a, sa), lb = Save(b, sb);
            Buses.TryGetValue(a, out var ba); Buses.TryGetValue(b, out var bb);
            bool devDiff = Dev && (ba!.N != bb!.N || ba.H != bb.H);
            if (ea != eb || la != lb || devDiff || !sa.AsSpan(0, la).SequenceEqual(sb.AsSpan(0, lb)))
            {
                Console.WriteLine($"DIFF seed {seed} batch {n} len {len}: {ea} | {eb} ip {a.Ip:X8}/{b.Ip:X8} next {a.NextIp:X8}/{b.NextIp:X8} clock {a.Cycle}/{b.Cycle} cr2 {a.Cr2:X8}/{b.Cr2:X8} exc {a.Excno}/{b.Excno} regs {string.Join(",", a.R.ToArray().Select(x => x.ToString("X8")))} / {string.Join(",", b.R.ToArray().Select(x => x.ToString("X8")))} mem {FirstDiff(a.Mem, b.Mem):X}");
                if (devDiff) Console.WriteLine($"DIFF seed {seed} batch {n}: device accesses {ba!.N}/{bb!.N} hash {ba.H:X16}/{bb.H:X16}");
                return (false, a);
            }
            if (ea != null || a.Halt) { Console.WriteLine($"DIFF seed {seed} batch {n}: the guest stopped ({ea ?? "halt"}) ip {a.Ip:X8}"); return (false, a); }
            if (Ahead && n % (batches / 4) == batches / 4 - 1 && n + 1 < batches) { a = Reload(a, sa, la, false); b = Reload(b, sb, lb, true); }
        }
        if (Dev && Buses.TryGetValue(a, out var bd)) DevAccesses += bd.N;
        return (true, a);
    }
    private static int FirstDiff(byte[] x, byte[] y) { for (int i = 0; i < x.Length; i++) if (x[i] != y[i]) return i; return -1; }
    private static int Save(I386 c, byte[] to) { using var ms = new MemoryStream(to); using var w = new BinaryWriter(ms); c.SaveState(w); w.Flush(); return (int)ms.Position; }

    // ---------------- the guest ----------------

    private static void Build(Random rng, int seed, I386 cpu)
    {
        byte[] m = cpu.Mem;
        bool quiet = seed % 2 == 1, ring3 = seed % 3 == 1, stackOnCode = seed % 4 == 2, limit = !ring3 && seed % 5 == 0;
        // (M7) data-segment limits like Win98's: an expand-down DS whose limit lies inside the data pages (a #GP flattens DS, the code reloads it)
        // and an expand-down SS; ring 0 seeds only, not with the CS-limit rounds (they own #GP). X86_SUPERDLIM=0 turns it off, =1 on every such seed.
        string? dlEnv = Environment.GetEnvironmentVariable("X86_SUPERDLIM");
        dlLow = false;
        bool dlim = !ring3 && !limit && dlEnv != "0" && (dlEnv == "1" || seed % 3 != 1 && seed % 2 == 0);
        void P32(uint at, uint v) => BitConverter.GetBytes(v).CopyTo(m, (int)at);
        // identity map; user pages everywhere (the handlers are entered through gates)
        P32(Pd, Pt | 7);
        for (uint i = 0; i < Mem >> 12; i++) P32(Pt + i * 4, i << 12 | 7);
        // the code pages are run at linear 0x400000 + ..., in a shuffled physical order (a superblock must not take physical for linear distance)
        P32(Pd + 4, (Pt + 0x1000) | 7);
        var phys = Enumerable.Range(0, CodePages).OrderBy(_ => rng.Next()).ToArray();
        uint PhysOf(uint lin) { int pg = (int)((lin - 0x400000) >> 12); return Code + (uint)phys[pg] * 0x1000 + (lin & 0xfff); }
        for (uint i = 0; i < CodePages; i++) P32(Pt + 0x1000 + i * 4, Code + (uint)phys[i] * 0x1000 | 7);
        // GDT: 08 code0, 10 data0, 18 code3, 20 data3, 28 TSS, 30 code0 with a limit that ends inside the code pages
        void Desc(int i, uint bas, uint lim, int acc, int fl) { P32(Gdt + (uint)i * 8, lim & 0xffff | bas << 16); P32(Gdt + (uint)i * 8 + 4, bas >> 16 & 0xff | (uint)acc << 8 | lim & 0xf0000 | (uint)fl << 20 | bas & 0xff000000); }
        Desc(1, 0, 0xfffff, 0x9b, 0xc); Desc(2, 0, 0xfffff, 0x93, 0xc); Desc(3, 0, 0xfffff, 0xfb, 0xc); Desc(4, 0, 0xfffff, 0xf3, 0xc); Desc(5, Tss, 0x67, 0x89, 0);
        uint limPage = 0x400 + (uint)rng.Next(6, CodePages);
        Desc(6, 0, limit ? limPage - 1 : 0xfffff, 0x9b, 0xc);
        if (dlim)
        {   // 38: expand-down DS (byte or page granular), valid above a limit inside the data pages; 40: expand-down SS, valid above 0x1000
            // (or, as Win98's: valid from under 64 KB up, the code also reads / writes the free bytes around that limit at B000-FFFF)
            bool gran = rng.Next(3) == 0; dlLow = !gran && rng.Next(2) == 0;
            dlLo = 0xB100 + (uint)rng.Next(0x4e00);
            uint dl = gran ? (Data >> 12) + (uint)rng.Next(1, 7) : dlLow ? dlLo - 1 : Data + (uint)rng.Next(0x800, 0x6000);
            Desc(7, 0, dl, 0x97, gran ? 0xc : 0x4);
            Desc(8, 0, rng.Next(2) == 0 ? 0x1000u : 0x0u, 0x97, 0x4);
        }
        P32(Tss + 4, KStack); P32(Tss + 8, 0x10);
        int csel = ring3 ? 0x1b : 0x30, dsel = ring3 ? 0x23 : 0x10;
        // handlers
        int stkPg = stackOnCode ? rng.Next(6) : -1;
        var h = new Asm(Hnd);
        var gates = new Dictionary<int, uint>();
        void Gate(int v) => gates[v] = h.Here;
        void IncVar(int i) => h.Db(0xFF, 0x05).D32(Vars + 4 * (uint)i);
        void Flush() => h.Db(0x0F, 0x20, 0xD8, 0x0F, 0x22, 0xD8);   // mov eax,cr3; mov cr3,eax
        Gate(0x0e);   // #PF: count, map the page read/write again, retry. (the page table entry of CR2: identity part or the code part)
        h.Db(0x60); IncVar(0); h.Db(0x0F, 0x20, 0xD0, 0xC1, 0xE8, 0x0C, 0x83, 0x0C, 0x85).D32(Pt).Db(0x07);   // pushad; inc; mov eax,cr2; shr eax,12; or dword [Pt+eax*4],7
        Flush(); h.Db(0x61, 0x83, 0xC4, 0x04, 0xCF);
        Gate(0x80);   // unmap one data page (or a stack page in ring 3)
        h.Db(0x60); IncVar(1); h.Db(0xA1).D32(Vars + 4).Db(0xB9).D32(DataPages).Db(0x31, 0xD2, 0xF7, 0xF1);   // edx = n % DataPages
        h.Db(0x83, 0x24, 0x95).D32(Pt + (Data >> 12) * 4).Db(0xFE);                                             // and dword [..+edx*4], ~1
        if (ring3 && !stackOnCode) h.Db(0x83, 0x25).D32(Pt + ((Stack - 0x1000) >> 12) * 4).Db(0xFE);
        bool codeUnmap = rng.Next(2) == 0;
        if (codeUnmap)
        {   // and a code page (the running one too): not present, or in ring 3 sometimes supervisor only; the next fetch there faults
            h.Db(0xA1).D32(Vars + 4).Db(0xB9).D32(CodePages).Db(0x31, 0xD2, 0xF7, 0xF1, 0x83, 0xFA, stkPg, 0x74, 0x08);
            h.Db(0x83, 0x24, 0x95).D32(Pt + 0x1000).Db(ring3 && rng.Next(2) == 0 ? 0xFB : 0xFE);
        }
        if (codeUnmap || rng.Next(2) == 0) Flush(); else { h.Db(0xC1, 0xE2, 0x0C, 0x0F, 0x01, 0xBA).D32(Data); if (ring3 && !stackOnCode) h.Db(0x0F, 0x01, 0x3D).D32(Stack - 0x1000); }   // invlpg [edx+Data]
        h.Db(0x61, 0xCF);
        uint swapPg; do swapPg = (uint)rng.Next(CodePages); while (swapPg == stkPg); uint swapPte = Pt + 0x1000 + swapPg * 4, xor = (Code ^ Twin);
        Gate(0x81);   // the code page's twin (other constants, same shape) takes its place / gives it back
        h.Db(0x60); IncVar(2); h.Db(0x81, 0x35).D32(swapPte).D32(xor); if (rng.Next(2) == 0) Flush(); else h.Db(0x0F, 0x01, 0x3D).D32(0x400000 + swapPg * 0x1000); h.Db(0x61, 0xCF);
        Gate(0x82);   // write-protect a data page (CR0.WP is set)
        h.Db(0x60); IncVar(3); h.Db(0xA1).D32(Vars + 12).Db(0xB9).D32(DataPages).Db(0x31, 0xD2, 0xF7, 0xF1).Db(0x83, 0x24, 0x95).D32(Pt + (Data >> 12) * 4).Db(0xFD); Flush(); h.Db(0x61, 0xCF);
        Gate(0x83); uint patchFix = h.Here + 1 + 6 + 2;   // patch an immediate through the identity map
        h.Db(0x60); IncVar(4); h.Db(0x83, 0x05).D32(0).Db(0x11, 0x61, 0xCF);
        Gate(0x20); IncVar(5); h.Db(0xCF);
        if (dlim)
        {   // #GP from the expand-down DS: flat DS first (the handler's own stores), count, drop the error code, retry
            Gate(0x0d); h.Db(0x50, 0xB8).D32(0x10).Db(0x8E, 0xD8, 0x58); IncVar(7); h.Db(0x83, 0xC4, 0x04, 0xCF);
        }
        else { Gate(0x0d);   // #GP at a call target past the CS limit (ring 0: no stack switch): act as the target's RET. [esp] err eip cs eflags ret
        IncVar(6); h.Db(0x83, 0xC4, 0x0C, 0x9D, 0x8F, 0x05).D32(Vars + 0x60).Db(0x6A, 0x30, 0xFF, 0x35).D32(Vars + 0x60).Db(0xCB); }   // (back to the limited CS)
        // IDT
        foreach (var (v, at) in gates) { P32(Idt + (uint)v * 8, at & 0xffff | 0x08u << 16); P32(Idt + (uint)v * 8 + 4, at & 0xffff0000 | 0xEE00); }

        // ---- functions: a list, each at a linear address; function i only calls j > i
        int nf = 20 + rng.Next(8);
        var at2 = new uint[nf]; var retn = new int[nf];
        var used = new int[CodePages];
        var order = new int[nf];
        for (int i = 0; i < nf; i++)
        {
            int pg; do pg = rng.Next(CodePages); while (used[pg] >= (pg == stkPg ? 1 : 3));
            at2[i] = 0x400000 + (uint)pg * 0x1000 + 0x80 + (uint)used[pg]++ * 0x500 + (uint)rng.Next(64);
            if (pg == stkPg) at2[i] = 0x400000 + (uint)pg * 0x1000 + 0xA90 + (uint)rng.Next(48);   // (the stack grows down from here, on this function's first code line)
            retn[i] = !limit && rng.Next(4) == 0 ? 4 * (1 + rng.Next(2)) : 0;
        }
        var imms = new List<uint>();   // linear addresses of imm32 fields that may be patched
        var bodies = new List<(uint lin, byte[] code)>();
        for (int i = nf - 1; i >= 0; i--) Function(i);
        void Function(int i)
        {
            var f = new Asm(at2[i]);
            int budget = 0x300;
            if (rng.Next(2) == 0) f.Db(0x55, 0x89, 0xE5);   // push ebp; mov ebp,esp
            bool frame = f.B.Count > 0;
            bool pinned = rng.Next(2) == 0; if (pinned) f.Db(0x56);
            int calls = 0, ops = 4 + rng.Next(14), loops = 0;
            bool loop = rng.Next(3) == 0; uint top = 0;
            if (loop) { f.Db(0x6A, 2 + rng.Next(4)); top = f.Here; }
            for (int k = 0; k < ops && f.B.Count < budget - 120; k++)
            {
                int c = rng.Next(20);
                if (c < 5 && i + 1 < nf && calls < (loop ? 2 : 3)) { calls++; CallOp(f, i + 1 + rng.Next(nf - i - 1)); }
                else if (c == 5 && (!quiet || rng.Next(8) == 0)) { f.Db(0xCD, rng.Next(8) switch { 0 => 0x81, 1 => 0x82, 2 => 0x83, _ => 0x80 }); }
                else if (c == 6 && imms.Count > 0 && rng.Next(quiet ? 24 : 3) == 0) f.Db(0x83, 0x05).D32(imms[rng.Next(imms.Count)]).Db(rng.Next(3) == 0 ? 0 : 1);   // add dword [code imm], 0 / 1
                else if (c == 8 && rng.Next(quiet ? 12 : 4) == 0)
                {   // the code right ahead is patched: add dword [the imm32 below], 1 or 0x11; ...; alu r,imm32
                    f.Db(0x83, 0x05); int at = f.B.Count; f.D32(0).Db(rng.Next(2) == 0 ? 1 : 0x11);
                    if (rng.Next(2) == 0) Plain(f);
                    f.Db(0x81, 0xC0 | rng.Next(8) << 3 | rng.Next(4)); uint im = f.Here; f.D32((uint)rng.Next(5000));
                    for (int q = 0; q < 4; q++) f.B[at + q] = (byte)(im >> (8 * q));
                }
                else if (c == 7)
                {   // Jcc to a stub on another page that jumps back
                    int pg = rng.Next(CodePages); uint sAt = 0x400000 + (uint)pg * 0x1000;
                    if (stubN[pg] >= 4 || limit && 0x400 + pg >= limPage) { Plain(f); continue; }
                    sAt += 0xFE0 - (uint)(++stubN[pg]) * 0x28;   // (the top of the page, under the 16-byte rim)
                    if (rng.Next(3) == 0) { f.Db(0x39, 0xC0 | rng.Next(4) << 3 | rng.Next(4)); int cc = 4 + rng.Next(2); if (rng.Next(2) == 0) { f.Db(0x70 | cc, 5).Jmp(sAt); } else f.Jcc(cc, sAt); }
                    else if (rng.Next(3) == 0) f.Jmp(sAt); else f.Jcc(rng.Next(16), sAt);
                    Asm st; int ni = imms.Count;
                    do { imms.RemoveRange(ni, imms.Count - ni); st = new Asm(sAt); Plain(st); } while (st.B.Count > 0x22);
                    st.Jmp(f.Here); bodies.Add((sAt, st.B.ToArray()));
                }
                else Plain(f);
            }
            if (loop) { f.Db(0xFF, 0x0C, 0x24); int d = (int)(top - (f.Here + 2)); if (d >= -128) f.Db(0x75, d); else f.Jcc(5, top); f.Db(0x59); }
            if (pinned) f.Db(0x5E);
            if (frame) { if (rng.Next(2) == 0) f.Db(0xC9); else f.Db(0x5D); }
            // the end: RET / RET n, or a tail jump to a function that pops as much
            int tail = -1; if (rng.Next(5) == 0) for (int j = i + 1; j < nf; j++) if (retn[j] == retn[i]) { tail = j; break; }
            if (tail >= 0) f.Jmp(at2[tail]);
            else if (retn[i] != 0) f.Db(0xC2, retn[i], 0); else f.Db(0xC3);
            if (f.B.Count > 0x440) throw new InvalidOperationException("function too long");
            bodies.Add((at2[i], f.B.ToArray()));
        }
        uint limA = 0x400010, limB = 0x400010 + (CodePages - 1) * 0x1000;
        if (limit)
        {   // the CS limit for certain: a function on the first page that calls one on the last page (always past the limit), in every round of the loop
            bodies.Add((limB, new byte[] { 0x42, 0xC3 }));   // inc edx; ret
            var f = new Asm(limA); f.Call(limB).Db(0x01, 0xD0).Call(limB).Db(0x31, 0xD0, 0xC3); bodies.Add((limA, f.B.ToArray()));   // call; add eax,edx; call; xor eax,edx; ret
        }
        void CallOp(Asm f, int j)
        {
            for (int p = 0; p < retn[j] / 4; p++) f.Db(0x50 + rng.Next(4));
            int w = rng.Next(12);
            if (w == 0) { f.Db(0xB9).D32(at2[j]).Db(0xFF, 0xD1); }   // mov ecx,f; call ecx
            else if (w == 1)
            {   // a return address that is not the CALL's: push <after>; jmp f
                f.Db(0x68).D32(f.Here + 4 + 5).Jmp(at2[j]);
            }
            else f.Call(at2[j]);
        }
        // a plain instruction (or a short group): EAX ECX EDX EBX free, ESI / EDI data pointers (EDI restored), EBP ESP kept
        void Plain(Asm f)
        {
            int r = rng.Next(4), s = rng.Next(4);
            if (dlim && rng.Next(10) == 0) { f.Db(0x50, 0xB8).D32(0x38).Db(0x8E, 0xD8, 0x58); return; }   // push eax; mov eax,38; mov ds,ax; pop eax
            if (dlLow && rng.Next(5) == 0)
            {   // an absolute access near the low limit: mov r,[d] / mov [d],r / mov [d],r8 / mov [d],r16 / movzx r,byte [d]
                uint d = (uint)Math.Clamp((int)dlLo - 8 + rng.Next(-0x40, 0x48), 0xB000, 0xFFF0); int w = rng.Next(5);
                if (w == 0) f.Db(0x8B, 0x05 | r << 3).D32(d); else if (w == 1) f.Db(0x89, 0x05 | r << 3).D32(d); else if (w == 2) f.Db(0x88, 0x05 | r << 3).D32(d);
                else if (w == 3) f.Db(0x66, 0x89, 0x05 | r << 3).D32(d); else f.Db(0x0F, 0xB6, 0x05 | r << 3).D32(d);
                return;
            }
            uint Off() => (uint)(rng.Next(4) == 0 ? rng.Next(DataPages - 2) * 0x1000 + 0xffd + rng.Next(6) : rng.Next((DataPages - 1) * 0x1000));
            // (X86_SUPERDEV, r6 twin-x87: 16-bit reads, so a compiled 16-bit device read with its bytes swapped, TWINMUT 4, shows; the plain fuzz never had one)
            if (Dev && rng.Next(8) == 0) { if (rng.Next(2) == 0) f.Db(0x66, 0x8B, 0x86 | r << 3).D32(Off()); else f.Db(0x0F, 0xB7, 0x86 | r << 3).D32(Off()); return; }   // mov r16,[esi+d] / movzx r,word [esi+d]
            switch (rng.Next(22))
            {
                case 0: case 1: f.Db(rng.Next(8) << 3 | 1, 0xC0 | s << 3 | r); break;                       // alu r,s
                case 2: case 3: f.Db(0x8B, 0x86 | r << 3).D32(Off()); break;                                // mov r,[esi+d]
                case 4: case 5: f.Db(0x89, 0x86 | r << 3).D32(Off()); break;                                // mov [esi+d],r
                case 6: f.Db(0x88, 0x86 | r << 3).D32(Off()); break;                                        // mov [esi+d],r8
                case 7: f.Db(rng.Next(8) << 3 | 1, 0x86 | r << 3).D32(Off()); break;                        // alu [esi+d],r
                case 8: f.Db(rng.Next(8) << 3 | 3, 0x86 | r << 3).D32(Off()); break;                        // alu r,[esi+d]
                case 9: f.Db(0xB8 | r); if (f.B.Count >= 0) imms.Add(f.Here); f.D32((uint)rng.Next()); break; // mov r,imm32 (patchable)
                case 10: f.Db(0x81, 0xC0 | rng.Next(8) << 3 | r); imms.Add(f.Here); f.D32((uint)rng.Next(5000)); break;
                case 11: f.Db(0x50 | r); Plain(f); f.Db(0x58 | s); break;
                case 12: f.Db(0xC1, 0xC0 | (rng.Next(2) == 0 ? 4 : rng.Next(2) == 0 ? 5 : 7) << 3 | r, rng.Next(32)); break;
                case 13: f.Db(0x40 | rng.Next(2) << 3 | r); break;
                case 14: { f.Db(0x39, 0xC0 | s << 3 | r); int at = f.B.Count; f.Db(0x74 | rng.Next(2), 0); int q = f.B.Count; Plain(f); f.B[at + 1] = (byte)(f.B.Count - q); break; }   // cmp + jz/jnz (folded)
                case 15: { int at = f.B.Count; f.Db(0x70 | rng.Next(16), 0); int q = f.B.Count; Plain(f); f.B[at + 1] = (byte)(f.B.Count - q); break; }
                case 16: f.Db(0x0F, 0xAF, 0xC0 | r << 3 | s); break;
                case 17: f.Db(0x0F, 0xB6, 0x86 | r << 3).D32(Off()); break;
                case 18: f.Db(0x0F, 0x90 | rng.Next(16), 0xC0 | r); break;
                case 19: f.Db(0xFF, 0x86 | rng.Next(2) << 3).D32(Off()); break;                             // inc / dec dword [esi+d]
                case 20: f.Db(0x57, 0x81, 0xC7).D32(Off()).Db(rng.Next(2) == 0 ? 0xAB : 0xA5, 0x5F, 0xBE).D32(Data); break;   // push edi; add edi,d; stosd / movsd; pop edi; mov esi,Data
                case 21: f.Db(0xFF, 0xB6).D32(Off()).Db(0x58 | r); break;                                   // push [esi+d]; pop r
            }
        }
        foreach (var (lin, code) in bodies) for (int i = 0; i < code.Length; i++) m[PhysOf(lin + (uint)i)] = code[i];
        Array.Copy(m, Code, m, Twin, CodePages * 0x1000);
        foreach (uint im in imms.Distinct().Where(x => bodies.Any(b => x >= b.lin && x < b.lin + (uint)b.code.Length))) { uint q = PhysOf(im) + (Twin - Code); BitConverter.GetBytes(BitConverter.ToUInt32(m, (int)q) + 0x1001).CopyTo(m, (int)q); }
        imms.RemoveAll(x => x >= 0x400000 + CodePages * 0x1000);
        uint pf = imms.Count > 0 ? imms[rng.Next(imms.Count)] : 0x400000 + 4;
        h.Put(m);
        P32(patchFix, PhysOf(pf));
        for (uint i = 0; i < DataPages * 0x1000 / 4; i++) P32(Data + i * 4, (uint)rng.Next());
        if (Dev) { P32(Pt + ((Data >> 12) + DataPages - 3) * 4, 0xA0000 | 7); P32(Pt + ((Data >> 12) + DataPages - 2) * 4, 0xE0000000 | 7); }   // (X86_SUPERDEV: the PTE address is kept by every service, they only flip bits)

        // ---- start: tables, paging + WP, then the loop in the test's ring: call random functions, an unmap now and then
        uint sp = stackOnCode ? 0x400000 + (uint)stkPg * 0x1000 + 0xA90 : Stack - (uint)rng.Next(3) * 4;   // (its line is marked when that function compiles)
        P32(Vars + 0x40, 0x7ff | Idt << 16); P32(Vars + 0x44, Idt >> 16);
        P32(Vars + 0x48, 0x4f | Gdt << 16); P32(Vars + 0x4c, Gdt >> 16);
        var x = new Asm(Main);
        x.Db(0x0F, 0x01, 0x1D).D32(Vars + 0x40).Db(0x0F, 0x01, 0x15).D32(Vars + 0x48);
        x.Db(0xB8).D32(Pd).Db(0x0F, 0x22, 0xD8, 0x0F, 0x20, 0xC0, 0x0D).D32(0x80010000).Db(0x0F, 0x22, 0xC0, 0xEB, 0x00);
        x.Db(0x66, 0xB8, 0x28, 0x00, 0x0F, 0x00, 0xD8);   // ltr 28
        foreach (int op in new[] { 0xD8, 0xC0, 0xE0, 0xE8 }) x.Db(0xB8).D32((uint)dsel).Db(0x8E, op);
        uint user = Main + 0x200;
        if (ring3) x.Db(0xBC).D32(KStack).Db(0x68).D32(0x23).Db(0x68).D32(sp).Db(0x68).D32(0x202).Db(0x68).D32((uint)csel).Db(0x68).D32(user).Db(0xCF);
        else { x.Db(0xB8).D32(dlim ? 0x40u : 0x10u).Db(0x8E, 0xD0, 0xBC).D32(sp).Db(0xFB, 0xEA).D32(user).Db(csel, 0); }
        x.Put(m);
        var u = new Asm(user);
        u.Db(0xBE).D32(Data).Db(0xBF).D32(Data).Db(0xB8).D32(1).Db(0xBB).D32(2).Db(0xB9).D32(3).Db(0xBA).D32(4).Db(0xBD).D32(Data + 0x100);
        uint l0 = u.Here;
        for (int k = 0; k < 10; k++)
        {
            int j = rng.Next(Math.Min(nf, 8));
            u.Db(0xBE).D32(Data); if (dlim && rng.Next(2) == 0) u.Db(0xB8).D32(0x38).Db(0x8E, 0xD8); CallOp(u, j);
            if (rng.Next(quiet ? 12 : 4) == 0) u.Db(0xCD, 0x80 + rng.Next(4));
        }
        if (limit)
        {   // not in round 0; round 1 under the flat CS (A's region is compiled with B in it), round 2 under the limited CS, and so on
            u.Db(0xF6, 0x05).D32(Vars + 0x64).Db(0x03, 0x74, 20);
            for (int k = 0; k < 4; k++) u.Call(limA);
        }
        if (limit)
        {   // the limited CS and the flat one in turns (what is past the limit compiles under the flat one): inc [n]; test byte [n],1; jz +7; jmp 08:l0; jmp 30:l0
            u.Db(0xFF, 0x05).D32(Vars + 0x64).Db(0xF6, 0x05).D32(Vars + 0x64).Db(0x01, 0x74, 0x07, 0xEA).D32(l0).Db(0x08, 0x00, 0xEA).D32(l0).Db(0x30, 0x00);
        }
        else u.Jmp(l0);
        u.Put(m);
        Array.Clear(stubN);
    }
    private static readonly int[] stubN = new int[CodePages];
    [ThreadStatic] private static bool dlLow; [ThreadStatic] private static uint dlLo;
}
