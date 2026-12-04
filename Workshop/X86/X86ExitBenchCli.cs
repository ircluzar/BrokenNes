using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using NesEmulator.X86;

namespace BrokenNes.Workshop.X86;

/// <summary>
/// <c>--x86bench --exits [--m millions] [--nopaging] [--k targets] [--only v,v]</c>: the cost of one transfer between compiled blocks
/// (cognitive climb X86-JIT, measurement M0: the model's E). Bare i386 core, flat 32-bit protected mode, paging on (identity map), batches
/// of 1024 steps as the PC runs them. Guest loops that differ only in how the middle of the loop is reached: inline, CALL + RET on the same
/// page, CALL + RET on another page, JMP there and back on another page, CALL through a table to K functions on K pages. Each loop runs at
/// four iteration counts; the cost per iteration is the slope of wall time over iterations (the intercept takes the warm-up, the compile
/// and the process noise), and a transfer costs (slope - slope of the inline twin) / 2. No timestamp is taken inside the run.
/// The linking switches are read at start-up: run the process once per arm (default, X86_NOLINK=1, X86_PAGELINK=1).
/// </summary>
internal static class X86ExitBenchCli
{
    private const uint Start = 0x20000, Loop = 0x21000, Far = 0x400000, Pd = 0x8000, Table = 0xA0000;
    private sealed class Asm
    {
        public readonly List<byte> B = new(); public readonly uint Org;
        public Asm(uint org) { Org = org; }
        public uint Here => Org + (uint)B.Count;
        public Asm Db(params byte[] b) { B.AddRange(b); return this; }
        public Asm D32(uint v) { B.AddRange(BitConverter.GetBytes(v)); return this; }
        public Asm Call(uint to) { Db(0xE8); return D32(to - (Here + 4)); }
        public Asm Jmp(uint to) { Db(0xE9); return D32(to - (Here + 4)); }
        public Asm Jnz(uint to) { Db(0x0F, 0x85); return D32(to - (Here + 4)); }
        public void Put(I386 cpu) => B.ToArray().CopyTo(cpu.Mem, Org);
    }
    private static readonly byte[] Body = { 0x8B, 0x06, 0x01, 0xD8, 0x89, 0x46, 0x04 };   // mov eax,[esi]; add eax,ebx; mov [esi+4],eax
    private static readonly byte[] Fb = { 0x01, 0xC3, 0x31, 0xD0 };                       // add ebx,eax; xor eax,edx

    private static readonly string[] Names = { "inline", "inline+stack", "call-same-page", "call-other-page", "jmp-other-page", "icallK-inline", "icallK-other-pages" };
    private static readonly int[] Twin = { -1, -1, 1, 1, 0, -1, 5 };

    private static void Build(I386 cpu, int v, uint iters, bool paging, int k)
    {
        Array.Clear(cpu.Mem, 0, 0x30000);
        if (paging)
        {
            int tables = cpu.Mem.Length >> 22;
            for (int i = 0; i < tables; i++)
            {
                BitConverter.GetBytes((uint)(Pd + 0x1000 + i * 0x1000) | 0x67u).CopyTo(cpu.Mem, Pd + i * 4);
                for (int j = 0; j < 1024; j++) BitConverter.GetBytes(((uint)(i * 1024 + j) << 12) | 0x67u).CopyTo(cpu.Mem, Pd + 0x1000 + i * 0x1000 + j * 4);
            }
        }
        var s = new Asm(Start);
        if (paging) s.Db(0xB8).D32(Pd).Db(0x0F, 0x22, 0xD8, 0x0F, 0x20, 0xC0, 0x0D).D32(0x80000000).Db(0x0F, 0x22, 0xC0, 0xEB, 0x00);
        s.Db(0xBC).D32(0x80000).Db(0xBE).D32(0x90000).Db(0xBF).D32(Table).Db(0xBB).D32(0x1234567).Db(0xBA).D32(0x55).Db(0xB9).D32(iters).Jmp(Loop);
        s.Put(cpu);
        var a = new Asm(Loop);
        switch (v)
        {
            case 0: a.Db(Body).Db(Fb).Db(0x49).Jnz(Loop).Db(0xF4); break;
            case 1: a.Db(Body).Db(0x50).Db(Fb).Db(0x5A).Db(0x49).Jnz(Loop).Db(0xF4); break;   // push eax ... pop edx: the stack work a CALL + RET keeps
            case 2:
            case 3:
            {
                uint f = v == 2 ? Loop + 0x80 : Far;
                a.Db(Body).Call(f).Db(0x49).Jnz(Loop).Db(0xF4);
                new Asm(f).Db(Fb).Db(0xC3).Put(cpu);
                break;
            }
            case 4:
            {
                a.Db(Body).Jmp(Far);
                uint back = a.Here;
                a.Db(0x49).Jnz(Loop).Db(0xF4);
                new Asm(Far).Db(Fb).Jmp(back).Put(cpu);
                break;
            }
            case 5:   // mov eax,ecx; and eax,k-1; mov eax,[edi+eax*4]; push eax; add ebx,eax; pop edx
                a.Db(0x89, 0xC8, 0x25).D32((uint)k - 1).Db(0x8B, 0x04, 0x87, 0x50, 0x01, 0xC3, 0x5A, 0x49).Jnz(Loop).Db(0xF4); break;
            case 6:   // mov eax,ecx; and eax,k-1; call [edi+eax*4]; F_i: add ebx,eax; ret
                a.Db(0x89, 0xC8, 0x25).D32((uint)k - 1).Db(0xFF, 0x14, 0x87, 0x49).Jnz(Loop).Db(0xF4);
                for (int i = 0; i < k; i++) new Asm(Far + (uint)i * 0x1000 + (uint)(i * 37 % 97) * 16).Db(0x01, 0xC3, 0xC3).Put(cpu);
                break;
        }
        for (int i = 0; i < k; i++) BitConverter.GetBytes(Far + (uint)i * 0x1000 + (uint)(i * 37 % 97) * 16).CopyTo(cpu.Mem, Table + i * 4);
        a.Put(cpu);
    }

    public static int Run(string[] args)
    {
        double m = 16; int k = 256; bool paging = Array.IndexOf(args, "--nopaging") < 0; HashSet<int>? only = null;
        for (int i = 0; i + 1 < args.Length; i++)
        {
            if (args[i] == "--m") m = double.Parse(args[i + 1], System.Globalization.CultureInfo.InvariantCulture);
            if (args[i] == "--k") k = int.Parse(args[i + 1]);
            if (args[i] == "--only") only = args[i + 1].Split(',').Select(int.Parse).ToHashSet();
        }
        if (k < 1 || (k & (k - 1)) != 0 || k > 4096) { Console.Error.WriteLine("--k: a power of two up to 4096"); return 2; }
        var cpu = new I386(4, 32 * 1024 * 1024, new X86TestCli.TestBus());
        string arm = string.Join(" ", new[] { "X86_NOLINK", "X86_PAGELINK", "X86_NOJIT", "X86_JITSYNC", "X86_JITCENSUS", "X86_JITSTAT", "X86_TIMEPROBE", "X86_NOSEQSKIP", "X86_NOSEGMEMO" }
            .Where(e => Environment.GetEnvironmentVariable(e) != null).Select(e => e + "=" + Environment.GetEnvironmentVariable(e)));
        Console.WriteLine($"exitbench: arm [{(arm.Length == 0 ? "default" : arm)}] paging {(paging ? "on" : "off")} k {k} max iterations {m} M, batch 1024");
        uint[] counts = { (uint)(m * 125000), (uint)(m * 250000), (uint)(m * 500000), (uint)(m * 1000000) };
        var slope = new double[Names.Length]; var icpt = new double[Names.Length]; var r2 = new double[Names.Length];
        for (int v = 0; v < Names.Length; v++)
        {
            slope[v] = double.NaN;
            if (only != null && !only.Contains(v)) continue;
            // warm-up: the .NET JIT's own tiers and the guest regions compiled (background threads: give them time, then run once more);
            // without it the compile wait lands in the first timed point only and bends the slope
            Time(cpu, v, v == 6 ? (uint)Math.Max(2000000, k * 20000) : 2000000, paging, k, out _, out _);
            System.Threading.Thread.Sleep(400);
            Time(cpu, v, 1000000, paging, k, out _, out _);
            System.Threading.Thread.Sleep(100);
            var xs = new List<double>(); var ys = new List<double>();
            string cen = "";
            foreach (uint n in counts)
            {
                double ns = Time(cpu, v, n, paging, k, out long instr, out long[]? cd);
                xs.Add(n); ys.Add(ns);
                if (cd != null && n == counts[^1]) cen = $" | census per iteration: Exec1 steps {(double)cd[0] / n:F3} block entries from Exec1 {(double)cd[1] / n:F3} fetch-page misses {(double)cd[10] / n:F3} TLB refills {(double)cd[8] / n:F3}";
                Console.WriteLine($"exitbench: {Names[v],-20} n {n,10} {ns / 1e6,10:F2} ms  {ns / n,8:F2} ns/iter  {(double)instr / n:F1} instr/iter");
            }
            double mx = xs.Average(), my = ys.Average();
            double sxy = 0, sxx = 0, syy = 0; for (int i = 0; i < xs.Count; i++) { sxy += (xs[i] - mx) * (ys[i] - my); sxx += (xs[i] - mx) * (xs[i] - mx); syy += (ys[i] - my) * (ys[i] - my); }
            slope[v] = sxy / sxx; icpt[v] = my - slope[v] * mx; r2[v] = sxy * sxy / (sxx * syy);
            Console.WriteLine($"exitbench: {Names[v],-20} slope {slope[v]:F3} ns/iter  intercept {icpt[v] / 1e6:F2} ms  r2 {r2[v]:F5}{cen}");
        }
        for (int v = 0; v < Names.Length; v++)
        {
            if (Twin[v] < 0 || double.IsNaN(slope[v]) || double.IsNaN(slope[Twin[v]])) continue;
            Console.WriteLine($"exitbench: RESULT {Names[v]} - {Names[Twin[v]]} = {slope[v] - slope[Twin[v]]:F3} ns per iteration = {(slope[v] - slope[Twin[v]]) / 2:F3} ns per transfer (2 transfers per iteration)");
        }
        return 0;
    }

    private static double Time(I386 cpu, int v, uint n, bool paging, int k, out long instr, out long[]? census)
    {
        cpu.ResetPm(Start);
        Build(cpu, v, n, paging, k);
        cpu.Cycle = 0;
        // (the set-up instructions and the region compile fall into the intercept)
        long[]? c0 = I386.Census ? cpu.CensusSnapshot() : null;
        long t0 = Stopwatch.GetTimestamp();
        while (!cpu.Halt) cpu.Step(1024);
        long t1 = Stopwatch.GetTimestamp();
        instr = cpu.Cycle;
        census = null;
        if (c0 != null) { var c1 = cpu.CensusSnapshot(); census = new long[16]; for (int i = 0; i < 16; i++) census[i] = c1[i] - c0[i]; }
        return (t1 - t0) * 1e9 / Stopwatch.Frequency;
    }
}
