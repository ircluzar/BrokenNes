using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using NesEmulator.X86;

namespace BrokenNes.Workshop.X86;

/// <summary>
/// <c>--x86oracle --machine M [--apu A] --hdd C [--hdd2 D] [--cd ISO] [--mem MB] [--cpu C] [--video V] [--voodoo] --loadstate ST [--instr N] [--chunk K] [--memevery E] [--log FILE] [--mutant]</c>:
/// the lockstep differential oracle (x86wall lane "oracle"). Two whole PCs are built from the same state: A runs the normal core
/// (compiled blocks), B is <see cref="I386.InterpretOnly"/>. They advance in lockstep chunks of K machine-clock instructions; after every chunk the
/// architectural state (registers, materialised EFLAGS, segments, CR0/2/3, cycle, exception) is compared, and every E chunks a hash of all of RAM
/// plus the VGA picture. On the first difference both are rewound to the last equal checkpoint and the chunk is halved (the board's batch with it)
/// down to single instructions: the report names the guest EIP, the instruction bytes and the fields that differ. Exit 0 = no divergence.
/// Today's use: a JIT regression net on recorded game states (corpus = the x86bench states). Later: the same harness with an x64 arm as A.
/// --mutant: a sanity arm, A flips one bit of EBX at instruction ~N/2, so the bisector must find it (proves the net catches what it should).
/// </summary>
internal static class X86OracleCli
{
    private static string? Arg(string[] a, string n) { int i = Array.IndexOf(a, n); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }

    private static PcMachine Build(string[] args, byte[] state, bool interp)
    {
        var cfg = Arg(args, "--machine") is string mp ? PcConfig.Preset(mp) : PcConfig.Default;
        if (Arg(args, "--mem") is string mem) cfg = cfg with { MemoryMB = int.Parse(mem) };   // (as --x86boot: the x86bench presets need --mem / --cpu / --video / --voodoo)
        if (args.Contains("--voodoo")) cfg = cfg with { Voodoo = true };
        var preset = Arg(args, "--machine") is string mk && PcMachinePreset.Known(mk) ? PcMachinePreset.Find(mk) : null;
        var model = Arg(args, "--cpu") is string cs ? CpuModel.Parse(cs) ?? throw new ArgumentException($"no CPU model {cs}") : preset?.Cpu;
        var video = Arg(args, "--video") is string vs ? (vs.ToLowerInvariant() switch { "s3" or "s3trio64" => PcVideo.S3Trio64, "virge" or "s3virge" => PcVideo.S3Virge, "geforce" or "nv10" => PcVideo.GeForce256, "fx5200" or "nv34" => PcVideo.GeForceFx5200, _ => PcVideo.Vga }) : preset?.Video ?? PcVideo.Vga;
        var m = cfg == PcConfig.Default ? new PcMachine(PcMachine.DefaultMemory, model, video) : new PcMachine(cfg, model, video);
        if (Arg(args, "--apu") is string apu) PcSound.Apply(m, apu);
        if (Arg(args, "--hdd") is string h) m.Hdd[0] = DiskImage.OpenHdd(h);
        if (Arg(args, "--hdd2") is string h2) m.Hdd[1] = DiskImage.OpenHdd(h2);
        if (Arg(args, "--cd") is string cd) m.Cd = CdImage.Open(cd);
        if (interp) m.Cpu.InterpretOnly();
        m.PowerOn();
        m.LoadState(state);
        return m;
    }

    private static ulong Fnv(ulong h, uint v) { for (int i = 0; i < 4; i++) { h ^= (byte)(v >> (8 * i)); h *= 1099511628211UL; } return h; }
    private static unsafe ulong MemHash(byte[] mem, uint size)
    {
        ulong h = 14695981039346656037UL;
        fixed (byte* p = mem) { ulong* q = (ulong*)p; long n = size / 8; for (long i = 0; i < n; i++) { h ^= q[i]; h *= 1099511628211UL; h ^= h >> 29; } }
        return h;
    }

    /// <summary>Architectural fields, name + value (lazy flags materialised: the two arms may keep them lazy differently).</summary>
    private static List<(string, ulong)> Arch(PcMachine m)
    {
        var c = m.Cpu; var l = new List<(string, ulong)>(48);
        string[] rn = { "EAX", "ECX", "EDX", "EBX", "ESP", "EBP", "ESI", "EDI" };
        for (int i = 0; i < 8; i++) l.Add((rn[i], c.R[i]));
        l.Add(("EIP", c.Ip)); l.Add(("EFLAGS", c.GetFlags() & c.FlagsMask)); l.Add(("CPL", (ulong)c.Cpl)); l.Add(("HALT", c.Halt ? 1UL : 0));
        for (int i = 0; i < 8; i++) { l.Add(($"SEL{i}", c.SegSel[i])); l.Add(($"BASE{i}", c.SegBase[i])); l.Add(($"LIM{i}", c.SegLimit[i])); l.Add(($"SFL{i}", c.SegFlags[i])); }
        l.Add(("CR0", c.Cr0)); l.Add(("CR2", c.Cr2)); l.Add(("CR3", c.Cr3)); l.Add(("CYCLE", (ulong)c.Cycle)); l.Add(("CLOCK", (ulong)m.Clock));
        return l;
    }
    private static ulong ArchHash(PcMachine m) { ulong h = 14695981039346656037UL; foreach (var (_, v) in Arch(m)) { h = Fnv(h, (uint)v); h = Fnv(h, (uint)(v >> 32)); } return h; }
    private static ulong FullHash(PcMachine m) => ArchHash(m) ^ MemHash(m.Cpu.Mem, m.Cpu.MemSize) * 31 ^ VHash(m);

    /// <summary>Linear -> physical through CR3 (2-level, 4 KB + CR4.PSE 4 MB pages); 0xffffffff = not present / outside RAM.</summary>
    private static uint Phys(I386 c, ulong lin)
    {
        uint l = (uint)lin; if ((c.Cr0 & 0x80000000u) == 0) return l < c.MemSize ? l : 0xffffffffu;
        uint pda = (c.Cr3 & 0xfffff000u) + (l >> 22) * 4; if (pda + 4 > c.MemSize) return 0xffffffffu;
        uint pde = BitConverter.ToUInt32(c.Mem, (int)pda); if ((pde & 1) == 0) return 0xffffffffu;
        uint p;
        if ((pde & 0x80) != 0 && (c.Cr4 & 0x10) != 0) p = (pde & 0xffc00000u) | (l & 0x3fffff);
        else { uint pta = (pde & 0xfffff000u) + ((l >> 12) & 0x3ff) * 4; if (pta + 4 > c.MemSize) return 0xffffffffu; uint pte = BitConverter.ToUInt32(c.Mem, (int)pta); if ((pte & 1) == 0) return 0xffffffffu; p = (pte & 0xfffff000u) | (l & 0xfff); }
        return p < c.MemSize ? p : 0xffffffffu;
    }

    /// <summary>JIT coverage of arm A since the given base: compiled-block instructions / all instructions (needs X86_JITSTAT for the counted wrapper).</summary>
    private static string Cov(PcMachine a, long cy0, long ji0, out double pct)
    {
        long cy = a.Cpu.Cycle - cy0, ji = a.Cpu.JitInstrsTotal - ji0; pct = 100.0 * ji / Math.Max(1, cy);
        return I386.JitStats ? $"jit-coverage {pct:F1}% ({ji} of {cy} instr compiled; A: jit-runs {a.Cpu.JitRuns} step1 {a.Cpu.Step1Calls} step1-jit {a.Cpu.Step1Jit} compiled {a.Cpu.JitCompiled} invalid {a.Cpu.JitInvalid} declines {a.Cpu.JitDeclines})" : "jit-coverage n/a (set X86_JITSTAT=1)";
    }

    private static ulong VHash(PcMachine m) => MemHash(m.Vga.Ram, (uint)m.Vga.Ram.Length);

    public static int Run(string[] args)
    {
        string st = Arg(args, "--loadstate") ?? throw new ArgumentException("--x86oracle needs --loadstate");
        long total = long.Parse(Arg(args, "--instr") ?? "200000000"); int chunk = int.Parse(Arg(args, "--chunk") ?? "65536"), memEvery = int.Parse(Arg(args, "--memevery") ?? "16");
        bool mutant = args.Contains("--mutant");
        var log = Arg(args, "--log") is string lp ? new StreamWriter(lp) { AutoFlush = true } : null;
        void Say(string s) { Console.WriteLine("x86oracle: " + s); log?.WriteLine(s); }
        byte[] state = File.ReadAllBytes(st);
        var sw = Stopwatch.StartNew();
        var a = Build(args, state, false); var b = Build(args, state, true);
        Say($"state {Path.GetFileName(st)} {state.Length >> 20} MB, clock {a.Clock}, chunk {chunk}, total {total}, mutant {mutant}");
        if (FullHash(a) != FullHash(b)) { Say("FAIL: the two machines differ right after the load"); return 2; }
        long start = a.Clock, mutAt = start + total / 2; bool mutDone = false;
        byte[] ckpt = a.SaveState(); long ckClock = a.Clock; int n = 0; long checks = 0;
        long cy0 = a.Cpu.Cycle, ji0 = a.Cpu.JitInstrsTotal, cyW = cy0, jiW = ji0; double minWin = 101;
        Say($"env JITSTAT {(I386.JitStats ? 1 : 0)} JITHOT {Environment.GetEnvironmentVariable("X86_JITHOT") ?? "default"} JITSYNC {Environment.GetEnvironmentVariable("X86_JITSYNC") ?? "-"} JITCACHE {Environment.GetEnvironmentVariable("X86_JITCACHE") ?? "-"}");
        void Mut(PcMachine m) { if (mutant && !mutDone && m.Clock >= mutAt) { m.Cpu.R[3] ^= 0x100; mutDone = true; } }
        while (a.Clock - start < total)
        {
            a.RunClock(chunk); Mut(a); b.RunClock(chunk); n++;
            bool full = n % memEvery == 0; checks++;
            bool eq = ArchHash(a) == ArchHash(b) && (!full || FullHash(a) == FullHash(b));
            if (!eq) return Bisect(args, ckpt, ckClock, a, b, chunk, Say, sw, mutant ? mutAt : -1);
            if (full) { ckpt = a.SaveState(); ckClock = a.Clock; }
            if (n % 512 == 0)
            {
                string w = Cov(a, cyW, jiW, out double wp); if (n > 512) minWin = Math.Min(minWin, wp); cyW = a.Cpu.Cycle; jiW = a.Cpu.JitInstrsTotal;
                Say($"progress {a.Clock - start} instr, {sw.Elapsed.TotalSeconds:F0} s, equal | window {w}");
            }
            if (a.Stopped != null || b.Stopped != null) { Say($"stopped: A {a.Stopped} B {b.Stopped}"); break; }
        }
        Say($"COVERAGE whole run {Cov(a, cy0, ji0, out _)}; lowest window after the first {(minWin > 100 ? "n/a" : minWin.ToString("F1") + "%")}");
        if (I386.JitStats) Say(a.Cpu.JitPipeStat());
        Say($"PASS {a.Clock - start} instructions, {checks} checks, {sw.Elapsed.TotalSeconds:F1} s ({(a.Clock - start) / sw.Elapsed.TotalSeconds / 1e6:F2} M instr/s for the pair)");
        return mutant ? 3 : 0;   // a mutant run that never diverges is a broken net
    }

    private static int Bisect(string[] args, byte[] ckpt, long ckClock, PcMachine a0, PcMachine b0, int chunk, Action<string> Say, Stopwatch sw, long mutAt)
    {
        Say($"DIVERGENCE within chunk ending at clock {a0.Clock} (checkpoint {ckClock}); bisecting");
        // rewind both from the checkpoint and walk at a step K, K halving; the board's batch follows K so devices interleave the same on both arms
        long lo = ckClock; int k = chunk;
        PcMachine? a = null, b = null;
        while (true)
        {
            k = Math.Max(1, k / 8);
            a = Build(args, ckpt, false); b = Build(args, ckpt, true);
            a.Batch = b.Batch = Math.Min(a.Batch, k);
            while (a.Clock < lo) { long d = lo - a.Clock; a.RunClock(d); b.RunClock(d); }
            bool found = false; long guard = 0;
            byte[] last = a.SaveState(); long lastClock = a.Clock;
            while (guard++ < 1L << 30)
            {
                byte[] here = a.SaveState(); long hereClock = a.Clock;
                a.RunClock(k); if (mutAt >= 0 && a.Clock >= mutAt && hereClock < mutAt) a.Cpu.R[3] ^= 0x100; b.RunClock(k);
                if (FullHash(a) != FullHash(b)) { found = true; last = here; lastClock = hereClock; break; }
                if (a.Stopped != null) break;
            }
            if (!found) { Say($"  step {k}: no divergence when replayed (timing-dependent / nondeterministic: batch {a.Batch} changed the interleave)"); return 4; }
            Say($"  step {k}: diverges after clock {lastClock}");
            ckpt = last; lo = lastClock;
            if (k == 1) break;
        }
        // report: one instruction from lastClock on both
        a = Build(args, ckpt, false); b = Build(args, ckpt, true);
        var c = a.Cpu; uint ip = c.Ip; ulong lin = c.SegBase[1] + ip;
        string bytes = string.Join(" ", Enumerable.Range(0, 12).Select(i => { uint p = Phys(c, lin + (ulong)i); return p != 0xffffffffu ? c.Mem[p].ToString("X2") : "??"; }));
        a.Batch = b.Batch = 1; a.RunClock(1); if (mutAt >= 0 && a.Clock >= mutAt) a.Cpu.R[3] ^= 0x100; b.RunClock(1);
        var fa = Arch(a); var fb = Arch(b);
        Say($"FIRST DIVERGENT INSTRUCTION at clock {a.Clock - 1} -> EIP {ip:X8} (CS base {c.SegBase[1]:X8}, bytes {bytes}, through CR3 {c.Cr3:X8}, phys {Phys(c, lin):X8})");
        for (int i = 0; i < fa.Count; i++) if (fa[i].Item2 != fb[i].Item2) Say($"  {fa[i].Item1}: JIT {fa[i].Item2:X} interp {fb[i].Item2:X}");
        var ma = a.Cpu.Mem; var mb = b.Cpu.Mem; int shown = 0;
        for (uint p = 0; p < a.Cpu.MemSize && shown < 16; p++) if (ma[p] != mb[p]) { Say($"  MEM {p:X8}: JIT {ma[p]:X2} interp {mb[p]:X2}"); shown++; }
        if (VHash(a) != VHash(b)) Say("  VGA picture differs");
        Say($"bisect done in {sw.Elapsed.TotalSeconds:F1} s");
        return 1;
    }
}
