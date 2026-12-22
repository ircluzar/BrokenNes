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

    /// <summary>--compare old: the fields the oracle compared before lane ORC2 (kept to show what the wide list adds; it folds the lazy flags INTO both machines).</summary>
    private static bool _old, _strict;
    private static List<(string, ulong)> ArchOld(PcMachine m)
    {
        var c = m.Cpu; var l = new List<(string, ulong)>(48);
        string[] rn = { "EAX", "ECX", "EDX", "EBX", "ESP", "EBP", "ESI", "EDI" };
        for (int i = 0; i < 8; i++) l.Add((rn[i], c.R[i]));
        l.Add(("EIP", c.Ip)); l.Add(("EFLAGS", c.GetFlags() & c.FlagsMask)); l.Add(("CPL", (ulong)c.Cpl)); l.Add(("HALT", c.Halt ? 1UL : 0));
        for (int i = 0; i < 8; i++) { l.Add(($"SEL{i}", c.SegSel[i])); l.Add(($"BASE{i}", c.SegBase[i])); l.Add(($"LIM{i}", c.SegLimit[i])); l.Add(($"SFL{i}", c.SegFlags[i])); }
        l.Add(("CR0", c.Cr0)); l.Add(("CR2", c.Cr2)); l.Add(("CR3", c.Cr3)); l.Add(("CYCLE", (ulong)c.Cycle)); l.Add(("CLOCK", (ulong)m.Clock));
        return l;
    }

    /// <summary>The CPU fields compared after every chunk (lane ORC2: I386.OracleFields = every field of the CPU's save block by name, the x87 / MMX /
    /// SSE registers, control words, CR4, DR and MSRs included; lazy flags folded in WITHOUT touching either machine) + the machine clock.</summary>
    private static List<(string, ulong)> Arch(PcMachine m)
    {
        if (_old) return ArchOld(m);
        var l = m.Cpu.OracleFields(); l.Add(("CLOCK", (ulong)m.Clock));
        // --strictflags (default off): HOW the flags are kept too. Rule R1 compares the flags a guest can read now; but the interpreter's AF
        // after a logic op / shift is the AF bit of the stored word as of the last fold (--foldtest shows it), so two arms that keep the same
        // flags lazy in different ways can come apart later. With this the stored word and the lazy mask must be the same as well.
        if (_strict) { l.Add(("EFLAGS.stored", m.Cpu.OracleStoredFlags)); l.Add(("EFLAGS.lazymask", m.Cpu.OracleLazyMask)); }
        return l;
    }

    // ---------------- the whole machine through its save state (lane ORC2) ----------------

    /// <summary>Where the device blocks start in a save state: "PC83" + version (8), the CPU's fixed block, the RAM size, RAM, the model block.
    /// Checked against the real bytes at every start: a layout this tool does not know is refused, never guessed.</summary>
    private static int DevOfs(PcMachine m, byte[] st, out string? bad)
    {
        var c = m.Cpu; bad = null;
        long at = 8 + I386.OracleCpuFixed;
        if (st.Length < at + 4 || BitConverter.ToUInt32(st, (int)at) != c.MemSize) { bad = $"the RAM size field is not at byte {at} of the save state (the CPU's save block changed: update I386.OracleFields and OracleCpuFixed)"; return -1; }
        if (BitConverter.ToUInt32(st, 8) != c.R[0] || BitConverter.ToInt64(st, 8 + 242) != c.Cycle) { bad = "EAX / CYCLE are not where the CPU's save block had them"; return -1; }
        at += 4 + c.MemSize; byte[] model = c.ArmModel();
        if (st.Length < at + model.Length || !st.AsSpan((int)at, model.Length).SequenceEqual(model)) { bad = $"the model block is not at byte {at} of the save state"; return -1; }
        return checked((int)(at + model.Length));
    }

    /// <summary>--foldtest N [--foldarm il] [--foldmax M] (lane ORC2): does the machine depend on WHEN its lazy flags are folded into EFLAGS? Two machines
    /// from the same state, stepped one clock unit at a time for N units; machine A folds its flags (GetFlags) after every step, machine B never
    /// does (its flags are read with PeekFlags, which changes nothing). Both are the interpreter unless --foldarm il (A = the il arm). Every
    /// first difference of a kind (opcode bytes) is printed with the flags before and after on both; A is then set equal to B again. rc 0 = none.</summary>
    private static int FoldTest(string[] args, byte[] state, long n, Action<string> Say)
    {
        bool il = Arg(args, "--foldarm") == "il"; int max = int.Parse(Arg(args, "--foldmax") ?? "12");
        var a = Build(args, state, !il); var b = Build(args, state, true); a.Batch = b.Batch = 1;
        Say($"FOLD TEST: {n} clock units one at a time, A ({a.Cpu.ArmName}) folds its lazy flags after every step, B ({b.Cpu.ArmName}) never");
        var kinds = new Dictionary<string, int>(); long diffs = 0, steps = 0; var sw = Stopwatch.StartNew();
        for (long i = 0; i < n; i++, steps++)
        {
            var c = b.Cpu; uint ip = c.NextIp; ulong lin = c.SegBase[1] + ip; uint f0 = c.PeekFlags() & c.FlagsMask;
            string bytes = string.Join(" ", Enumerable.Range(0, 8).Select(j => { uint p = Phys(c, lin + (ulong)j); return p != 0xffffffffu ? c.Mem[p].ToString("X2") : "??"; }));
            a.RunClock(1); b.RunClock(1);
            uint fa = a.Cpu.GetFlags() & a.Cpu.FlagsMask, fb = b.Cpu.PeekFlags() & b.Cpu.FlagsMask;
            bool same = fa == fb && a.Cpu.NextIp == b.Cpu.NextIp && a.Cpu.Cycle == b.Cpu.Cycle;
            for (int r = 0; r < 8 && same; r++) same = a.Cpu.R[r] == b.Cpu.R[r];
            if (same && (i & 0xffff) == 0xffff) same = ArchHash(a) == ArchHash(b);   // (every field now and then; flags, registers, EIP and the cycle count after every step)
            if ((i & 0xfffff) == 0xfffff) Say($"  fold test: {i + 1} steps, {diffs} differences so far, {sw.Elapsed.TotalSeconds:F0} s");
            if (same) continue;
            diffs++;
            if (diffs > 400) { Say("  fold test: 400 differences: stopping early"); break; }
            string kind = bytes.Substring(0, 5);
            kinds.TryGetValue(kind, out int kc); kinds[kind] = kc + 1;
            if (kc == 0 && kinds.Count <= max)
            {
                var fA = Arch(a); var fB = Arch(b); var names = new List<string>();
                for (int j = 0; j < Math.Min(fA.Count, fB.Count); j++) if (fA[j].Item2 != fB[j].Item2) names.Add($"{fA[j].Item1}({fA[j].Item2:X}/{fB[j].Item2:X})");
                Say($"FOLD DIFFERENCE after step {i} (clock {b.Clock}): instruction at EIP {ip:X8} bytes {bytes}: EFLAGS before {f0:X}, after: A (folded every step) {fa:X}, B (never folded) {fb:X}, xor {fa ^ fb:X}; fields {string.Join(" ", names)}");
            }
            a.LoadState(b.SaveState()); a.Batch = 1;
        }
        Say($"FOLD TEST {(diffs == 0 ? "PASS" : "DIFFERENCES")}: {steps} steps, {diffs} steps after which the two machines differed, {kinds.Count} kinds by the first two opcode bytes: {string.Join(", ", kinds.OrderByDescending(k => k.Value).Take(24).Select(k => $"{k.Key} x{k.Value}"))}; {sw.Elapsed.TotalSeconds:F0} s");
        return diffs == 0 ? 0 : 1;
    }

    /// <summary>One number for a save state by rule R4 (trace mode): the header, the CPU's fixed block with the lazy-flag bytes masked, every byte from the device blocks on.</summary>
    private static ulong StateHash(byte[] s, int devOfs)
    {
        ulong h = 14695981039346656037UL;
        for (int i = 0; i < 8 + I386.OracleCpuFixed; i++)
        {
            int c = i - 8;
            if (c >= I386.OracleCpuFlagsAt && c < I386.OracleCpuFlagsAt + 4) continue;
            if (c >= I386.OracleCpuLazyAt && c < I386.OracleCpuLazyAt + I386.OracleCpuLazyLen) continue;
            h ^= s[i]; h *= 1099511628211UL;
        }
        h = I386.ArmHash(s, devOfs, s.Length - devOfs, h);
        return h ^ (ulong)s.Length;
    }

    /// <summary>Two save states by rule R4: whole = byte for byte the same; else the header, the CPU's fixed block with the lazy-flag bytes masked and
    /// every byte from the device blocks on must be the same (RAM and the model block have their own hashes and fields).</summary>
    private static bool StateEq(byte[] sa, byte[] sb, int devOfs, out bool whole, out string why)
    {
        why = ""; whole = sa.AsSpan().SequenceEqual(sb);
        if (whole) return true;
        if (!sa.AsSpan(0, 8).SequenceEqual(sb.AsSpan(0, 8))) { why = "save state header differs"; return false; }
        int f = 8, n = I386.OracleCpuFixed;
        for (int i = 0; i < n; i++)
        {
            if (i >= I386.OracleCpuFlagsAt && i < I386.OracleCpuFlagsAt + 4) continue;
            if (i >= I386.OracleCpuLazyAt && i < I386.OracleCpuLazyAt + I386.OracleCpuLazyLen) continue;
            if (sa[f + i] != sb[f + i]) { why = $"CPU save block byte {i} differs"; return false; }
        }
        var da = sa.AsSpan(devOfs); var db = sb.AsSpan(devOfs);
        if (da.SequenceEqual(db)) return true;
        int first = -1, cnt = 0, lim = Math.Min(da.Length, db.Length), last = -1;
        for (int i = 0; i < lim; i++) if (da[i] != db[i]) { if (first < 0) first = i; last = i; cnt++; }
        why = $"DEVICE STATE differs: save state lengths {sa.Length} / {sb.Length}, {cnt} bytes differ after the CPU block, first at device byte {first} (state byte {devOfs + first}), last at {last}"
            + (first >= 0 ? $"; A {Convert.ToHexString(da.Slice(first, Math.Min(16, lim - first)))} B {Convert.ToHexString(db.Slice(first, Math.Min(16, lim - first)))}" : "");
        return false;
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

    // ---------------- planted errors (lane ORC2) ----------------

    private const string MutKinds = "ebx (the old one: EBX bit 8 between two chunks) | alu | flag | x87 | store | x87any (ST(0) one float ulp, --x87bit, no condition on the next instruction) | x87exp | x87cw | x87top | x87tag | x87dc (the double cache, rule R2) | mmx | segld | segov | seglim (each made by ONE compiled block at its --mutn'th run) | codemark (a compiled immediate rewritten without the code-write mark) | codemark-ctl (the same with the mark: must PASS) | dev (a CMOS RAM byte: device state only) | state:NAME (NAME = one of I386.OracleStateMutants, between two chunks)";
    private static string? MutKind(string[] args)
    {
        int i = Array.IndexOf(args, "--mutant"); if (i < 0) return null;
        return i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[i + 1].ToLowerInvariant() : "ebx";
    }

    private sealed class Mutant
    {
        public string Kind = "ebx"; public long At; public bool Done, Armed, Said; public I386.OracleMut Blk = new(); public long EditClock = -1, DoneClock = -1; public int Tries = 1, Dead; public long SaidChunk = -1;
        public long RunsBefore; public int MadeBefore; public bool Nothing; public long[] WhyBefore = new long[8]; public HashSet<uint> DeadBlocks = new();
        public string WhyAll() { var t = new I386.OracleMut(); for (int i = 0; i < 8; i++) t.Why[i] = WhyBefore[i] + Blk.Why[i]; return t.WhyText(); }   // runs seen / errors made by the attempts already retired; a state error this CPU model has no field for
        public bool InBlock => Array.IndexOf(I386.OracleBlockMutants, Kind) >= 0;
        public bool CodeMark => Kind is "codemark" or "codemark-ctl";
        public bool Boundary => !InBlock && !CodeMark;
    }

    private static bool MutBoundary(Mutant mu, PcMachine a)
    {
        if (mu.Kind == "ebx") { a.Cpu.R[3] ^= 0x100; return true; }
        if (mu.Kind == "dev") { a.Cmos.Ram[0x7e] ^= 1; return true; }
        return mu.Kind.StartsWith("state:") && a.Cpu.OracleMutState(mu.Kind.Substring(6));
    }
    private static void MutEdit(Mutant mu, PcMachine a, PcMachine b)
    {
        a.Cpu.OracleStaleCode(mu.Blk, marked: mu.Kind == "codemark-ctl");   // machine A: without the mark (the planted error), or with it (the control)
        b.Cpu.OracleStaleCode(mu.Blk, marked: true);                         // machine B: the guest's RAM changes the same way, properly marked
    }

    /// <summary>After both machines ran a chunk (first pass) or a step (replay): make / arm / report the planted error.</summary>
    private static void MutStep(Mutant? mu, PcMachine a, PcMachine b, Action<string>? Say, bool replay)
    {
        if (mu == null) return;
        if (mu.Boundary)
        {
            if (!mu.Done && a.Clock >= mu.At)
            {
                mu.Done = true; bool ok = MutBoundary(mu, a); if (!ok) mu.Nothing = true;
                if (!replay) { mu.DoneClock = a.Clock; Say?.Invoke(ok ? $"mutant {mu.Kind}: made on machine A between two chunks at clock {a.Clock}" : $"mutant {mu.Kind}: this CPU model has no such state: NOTHING was changed"); }
            }
            return;
        }
        if (replay)
        {
            if (mu.CodeMark && !mu.Done && mu.EditClock >= 0 && a.Clock >= mu.EditClock) { mu.Done = true; MutEdit(mu, a, b); }
            // (in-block error, and the replay reached its cycle without a run of the block ending there, e.g. through interpreted steps: made here)
            if (mu.InBlock && mu.Blk.Fires > 0 && !mu.Blk.Fired && a.Cpu.Cycle >= mu.Blk.FirstExitCycle) a.Cpu.OracleMutReplay(mu.Blk);
            return;
        }
        if (!mu.Armed && a.Clock >= mu.At)
        {
            mu.Armed = true; mu.Blk.Kind = mu.CodeMark ? "codemark" : mu.Kind;
            int n = a.Cpu.OracleMutArm(mu.Blk);
            Say?.Invoke($"mutant {mu.Kind}: armed at clock {a.Clock}: {n} compiled blocks of machine A ({a.Cpu.ArmName}) wrapped; the first block that reaches run {mu.Blk.N} and meets the condition makes the error, once");
            return;
        }
        if (!mu.Armed || mu.Said) return;
        if (!(mu.InBlock ? mu.Blk.Fired : mu.Blk.BlockAddrs.Length != 0)) { a.Cpu.OracleMutArm(mu.Blk); return; }   // (not made yet: the blocks compiled since get their wrapper too)
        if (mu.InBlock && mu.Blk.Fired)
        {
            mu.Said = true; mu.DoneClock = a.Clock; a.Cpu.OracleMutDisarm(mu.Blk, keepTarget: true);
            Say?.Invoke($"mutant {mu.Kind}: MADE inside the chunk ending at clock {a.Clock} by block {mu.Blk.BlockStart:X8} ({mu.Blk.BlockAddrs.Length} instructions, {(mu.Blk.BlockNative ? "x64 native" : "il")}) at its run {mu.Blk.RunAtFire}: entered at cycle {mu.Blk.EntryCycle} IP {mu.Blk.EntryIp:X8}, left at cycle {mu.Blk.ExitCycle} next EIP {mu.Blk.ExitIp:X8}; {mu.Blk.What}");
        }
        else if (mu.CodeMark && mu.Blk.BlockAddrs.Length != 0)
        {
            mu.Said = true;
            if (!a.Cpu.OracleStalePick(mu.Blk)) { Say?.Invoke($"mutant {mu.Kind}: block {mu.Blk.BlockStart:X8} has no immediate left to rewrite: NOTHING was changed"); a.Cpu.OracleMutDisarm(mu.Blk, false); return; }
            byte was = a.Cpu.Mem[mu.Blk.EditAddr];
            MutEdit(mu, a, b); mu.EditClock = mu.DoneClock = a.Clock; mu.Done = true;
            a.Cpu.OracleMutDisarm(mu.Blk, keepTarget: false);
            Say?.Invoke($"mutant {mu.Kind}: at clock {a.Clock} the immediate of the instruction at RAM {mu.Blk.EditInstr:X8} (opcode {a.Cpu.Mem[mu.Blk.EditInstr]:X2}) in compiled block {mu.Blk.BlockStart:X8} ({mu.Blk.BlockAddrs.Length} instructions; picked at its run {mu.Blk.RunAtFire} since armed, a run that entered it at this instruction) was rewritten on BOTH machines: RAM {mu.Blk.EditAddr:X8} {was:X2} -> {a.Cpu.Mem[mu.Blk.EditAddr]:X2}; machine A {(mu.Kind == "codemark" ? "WITHOUT the code-write mark (its compiled block is stale)" : "with the code-write mark (control)")}");
        }
    }

    /// <summary>A replay starts from a checkpoint: put the planted error back into its "not made yet" state (or, for a checkpoint taken after a
    /// code rewrite, make machine A's block stale again: the load made every block compare its bytes).</summary>
    private static bool MutReplayStart(Mutant? mu, PcMachine a, long ckClock, Action<string> Say)
    {
        if (mu == null) return true;
        if (mu.Boundary) { mu.Done = mu.DoneClock >= 0 && ckClock >= mu.DoneClock; return true; }
        if (mu.CodeMark)
        {
            if (mu.EditClock < 0) return true;
            mu.Done = ckClock >= mu.EditClock;
            if (mu.Done && mu.Kind == "codemark" && !a.Cpu.OracleRestale(mu.Blk)) { Say("  the stale block is no longer installed on machine A: this replay cannot make the error again"); return false; }
            return true;
        }
        if (!mu.Blk.Fired && mu.Blk.Fires == 0) return true;
        if (!a.Cpu.OracleMutRearm(mu.Blk)) { Say($"  block {mu.Blk.BlockStart:X8} lost its wrapper (compiled again): this replay cannot make the error again"); return false; }
        return true;
    }

    public static int Run(string[] args)
    {
        string st = Arg(args, "--loadstate") ?? throw new ArgumentException("--x86oracle needs --loadstate");
        long total = long.Parse(Arg(args, "--instr") ?? "200000000"); string? mutKind = MutKind(args); bool mutant = mutKind != null;
        // --x87 (and every x87 / MMX planted error): compare every 4096 clock units unless --chunk says otherwise. Measured (review REV-ORC2, and
        // this lane's fix pass): a one-float-ulp error in ST(0) is overwritten before a compare point 65536 units apart sees it.
        bool x87Mode = args.Contains("--x87") || (mutKind != null && (I386.OracleX87Kind(mutKind) || mutKind == "mmx"));
        int chunk = int.Parse(Arg(args, "--chunk") ?? (x87Mode ? "4096" : "65536"));
        // (the full check - all RAM, VGA memory, both save states - stays about 1M clock units apart by default, whatever the chunk: 16 chunks of 65536)
        int memEvery = int.Parse(Arg(args, "--memevery") ?? Math.Max(16, 1048576 / Math.Max(1, chunk)).ToString());
        _old = (Arg(args, "--compare") ?? "wide") == "old"; _strict = args.Contains("--strictflags");
        if (mutant && mutKind != "ebx" && !(Array.IndexOf(I386.OracleBlockMutants, mutKind) >= 0 || mutKind is "codemark" or "codemark-ctl" or "dev") && !(mutKind!.StartsWith("state:") && I386.OracleStateMutants.Contains(mutKind.Substring(6))))
        { Console.WriteLine($"x86oracle: --mutant {mutKind} REFUSED: not one of {MutKinds}; state names: {string.Join(" ", I386.OracleStateMutants)}"); return 2; }
        // --arm A,B (x64 megasprint lane L9; default il,interp = the lockstep below, unchanged): any two of interp | il | x64.
        // One arm interp: in-process lockstep, A = the other arm (X86_BACKEND is set to it; x64 is REFUSED, exit 64, until L2/L3 land).
        // il vs x64, a same-arm determinism run, or --trace: each arm runs ALONE in a child process and writes one digest per chunk; the two
        // traces are compared, and the first differing chunk is replayed per instruction on both (TraceChild / TracePair below).
        bool armGiven = Arg(args, "--arm") != null;
        var arms = X86Arms.Parse(args, "il,interp");
        if (Arg(args, "--armout") != null) return TraceChild(args, arms[0], st, total, chunk, memEvery, mutant);
        if (arms.Length == 1) throw new ArgumentException("--x86oracle --arm needs two arms (A,B)");
        // --hot N (as --x86t386 / --x86armfuzz): compile after N visits and at once (X86_JITHOT=N, X86_JITSYNC=1), so a short run is compiled code
        // and the same on every run. The two-children modes drop an inherited X86_JITHOT / X86_JITSYNC (X86Arms.Env): there --hot is the only way.
        if (Arg(args, "--hot") is string hs && int.Parse(hs) > 0) { Environment.SetEnvironmentVariable("X86_JITHOT", hs); Environment.SetEnvironmentVariable("X86_JITSYNC", "1"); }
        if (armGiven)
        {
            if (args.Contains("--trace") || arms[0] == arms[1] || (arms[0] != "interp" && arms[1] != "interp"))
            {
                if (mutant && mutKind != "ebx") { Console.WriteLine($"x86oracle: --mutant {mutKind} REFUSED in trace mode (one process per arm): only ebx there; the planted errors inside compiled code need the lockstep, --arm X,interp"); return 2; }
                return TracePair(args, arms);
            }
            if (arms[0] == "interp") (arms[0], arms[1]) = (arms[1], arms[0]);
            Environment.SetEnvironmentVariable("X86_BACKEND", arms[0]); Environment.SetEnvironmentVariable("X86_NOJIT", null);
            if (!I386.ArmAvailable(arms[0], out string armWhy)) return X86Arms.Refuse("x86oracle", armWhy);
        }
        else { if (X86Arms.EnvArm("x86oracle") is not string ea) return X86Arms.RcRefused; arms[0] = ea; arms[1] = "interp"; }   // (no --arm: A is what X86_BACKEND really gives)
        var bc0 = I386.ArmBackendNow();
        var log = Arg(args, "--log") is string lp ? new StreamWriter(lp) { AutoFlush = true } : null;
        void Say(string s) { Console.WriteLine("x86oracle: " + s); log?.WriteLine(s); }
        byte[] state = File.ReadAllBytes(st);
        var sw = Stopwatch.StartNew();
        if (Arg(args, "--foldtest") is string ft) return FoldTest(args, state, long.Parse(ft), Say);
        var a = Build(args, state, false); var b = Build(args, state, true);
        Say($"state {Path.GetFileName(st)} {state.Length >> 20} MB, clock {a.Clock}, chunk {chunk}, total {total}, mutant {(mutant ? mutKind : "none")}, arms A {a.Cpu.ArmName} vs B {b.Cpu.ArmName}");
        if (armGiven && a.Cpu.ArmName != arms[0]) return X86Arms.Refuse("x86oracle", $"arm {arms[0]} REFUSED: machine A runs {a.Cpu.ArmName}");
        arms[0] = a.Cpu.ArmName;   // (no --arm: whatever the environment really gives, X86_NOJIT included)
        bool armSay = armGiven || Environment.GetEnvironmentVariable("X86_BACKEND") != null;   // (without either the tool prints what it always did)
        // what machine A really ran natively / on il after a fallback, printed next to every verdict (the divergence report too)
        var (rx0, ri0) = a.Cpu.ArmRunInstrs(); long cyA0 = a.Cpu.Cycle;
        int ArmVerdict(int rc)
        {
            if (!armSay) return rc;
            var (rx, ri) = a.Cpu.ArmRunInstrs();
            return X86Arms.SayNotes("x86oracle", arms[0], X86Arms.Notes(arms[0], bc0, rx < 0 ? -1 : rx - rx0, ri < 0 ? -1 : ri - ri0, a.Cpu.Cycle - cyA0, out _), rc, s => { Console.WriteLine(s); log?.WriteLine(s); });
        }
        // what is compared (lane ORC2): printed at every start, so nothing is left out silently
        int devOfs = -1; bool stateCmp = !_old && !args.Contains("--nostatecmp");
        if (_old) Say("COMPARED (--compare old, the list before lane ORC2): EAX..EDI, IP, EFLAGS (folded INTO both machines), CPL, HALT, 8 segment caches, CR0 CR2 CR3, CYCLE, CLOCK after every chunk; all RAM + VGA memory every --memevery chunks. NOT compared: x87 / MMX / SSE, CR4, DR, MSRs, IDT / GDT, devices");
        else
        {
            Say($"COMPARED after every chunk ({chunk} clock units asked{(x87Mode && Arg(args, "--chunk") == null ? ": the x87 default" : "")}; the board runs whole batches, so the real spacing is measured and printed below): {Arch(a).Count} fields:");
            foreach (string l in a.Cpu.OracleComparedText().Split('\n')) Say("  " + l);
            Say("  machine: CLOCK (CPU cycles + idle time)");
            if (_strict) Say("  --strictflags: the stored EFLAGS word (not folded) and the lazy-flag mask as well: the two arms must keep their flags the same way");
            Say($"COMPARED every {memEvery} chunks: all RAM ({a.Cpu.MemSize >> 20} MB) and the VGA / SVGA memory, by hash" + (stateCmp ? "; the two machines' whole SAVE STATES (rule R4): every device block and the disks' changed sectors byte for byte" : "; save states NOT compared (--nostatecmp)"));
            foreach (string r in I386.OracleRules) if (stateCmp || !r.StartsWith("R4")) Say("  rule " + r);
        }
        if (stateCmp)
        {
            byte[] s0 = a.SaveState();
            devOfs = DevOfs(a, s0, out string? bad);
            if (bad != null) { Say("FAIL: " + bad + ": refusing to compare save states by guesswork"); return 2; }
            if (!StateEq(s0, b.SaveState(), devOfs, out _, out string w0)) { Say("FAIL: the two machines' save states differ right after the load: " + w0); return 2; }
            Say($"save state layout checked: {s0.Length} bytes, device blocks from byte {devOfs} ({s0.Length - devOfs} bytes)");
        }
        if (FullHash(a) != FullHash(b)) { Say("FAIL: the two machines differ right after the load"); return 2; }
        long start = a.Clock;
        Mutant? mu = mutant ? new Mutant { Kind = mutKind!, At = start + long.Parse(Arg(args, "--mutat") ?? (total / 2).ToString()) } : null;
        if (mu != null) { mu.Blk.N = int.Parse(Arg(args, "--mutn") ?? (mutKind != null && (I386.OracleX87Kind(mutKind) || mutKind == "mmx") ? "20" : "200")); mu.Blk.Bit = int.Parse(Arg(args, "--mutbit") ?? "20"); mu.Blk.FpBit = int.Parse(Arg(args, "--x87bit") ?? "40"); }
        // a chunk under the board's batch: the batch is lowered to it on BOTH machines (a batch is the least the board runs), and said
        int batchDef = a.Batch; if (chunk < batchDef) a.Batch = b.Batch = Math.Max(1, chunk);
        byte[] ckpt = a.SaveState(); long ckClock = a.Clock; int n = 0; long checks = 0, stateChecks = 0, stateWhole = 0; int batch0 = a.Batch;
        long prevClock = a.Clock, maxStep = 0; bool spacingSaid = false;
        string Spacing() => n == 0 ? "n/a" : $"mean {(double)(a.Clock - start) / n:F0}, largest {maxStep} clock units over {n} compare points (asked {chunk}, board batch {batch0}{(batch0 != batchDef ? $", lowered from {batchDef}" : "")})";
        if (chunk > 4096 && !a.Cpu.OracleLegacy) Say("NOTE x87: at this spacing a one-float-ulp error in an x87 register is proven to vanish before a compare point (overwritten; 21 of 21 attempts in the review); for x87 / MMX emitter work use --x87 (= --chunk 4096)");
        long cy0 = a.Cpu.Cycle, ji0 = a.Cpu.JitInstrsTotal, cyW = cy0, jiW = ji0; double minWin = 101;
        int survive = int.Parse(Arg(args, "--survive") ?? "0"), survived = 0, devSeen = -1; bool diffSeen = false;
        int mutTries = int.Parse(Arg(args, "--muttries") ?? "8");
        Say($"env JITSTAT {(I386.JitStats ? 1 : 0)} JITHOT {Environment.GetEnvironmentVariable("X86_JITHOT") ?? "default"} JITSYNC {Environment.GetEnvironmentVariable("X86_JITSYNC") ?? "-"} JITCACHE {Environment.GetEnvironmentVariable("X86_JITCACHE") ?? "-"}");
        while (a.Clock - start < total)
        {
            a.RunClock(chunk); b.RunClock(chunk); n++;
            maxStep = Math.Max(maxStep, a.Clock - prevClock); prevClock = a.Clock;
            if (!spacingSaid && n == 256) { spacingSaid = true; Say($"REAL COMPARE SPACING so far: {Spacing()}"); }
            MutStep(mu, a, b, Say, false);
            bool full = n % memEvery == 0; checks++;
            bool eq = ArchHash(a) == ArchHash(b) && (!full || FullHash(a) == FullHash(b));
            bool devOnly = false; byte[]? sa = null;
            if (eq && full && stateCmp)
            {
                sa = a.SaveState(); stateChecks++;
                if (!StateEq(sa, b.SaveState(), devOfs, out bool whole, out string why)) { eq = false; devOnly = true; Say($"SAVE STATES differ at clock {a.Clock} (every CPU field, RAM and VGA memory equal): {why}"); }
                else if (whole) stateWhole++;
            }
            if (!eq)
            {
                var fa = Arch(a); var fb = Arch(b); var names = new List<string>();
                for (int i = 0; i < Math.Min(fa.Count, fb.Count); i++) if (fa[i].Item2 != fb[i].Item2) names.Add(names.Count < 6 ? $"{fa[i].Item1}({fa[i].Item2:X}/{fb[i].Item2:X})" : fa[i].Item1);
                bool ramDiff = MemHash(a.Cpu.Mem, a.Cpu.MemSize) != MemHash(b.Cpu.Mem, b.Cpu.MemSize);
                if (!spacingSaid) { spacingSaid = true; Say($"REAL COMPARE SPACING so far: {Spacing()}"); }
                Say($"DIFFERENCE SEEN at the compare point at clock {a.Clock} ({(full ? "full check" : "field check")}): fields {(names.Count == 0 ? "none" : string.Join(" ", names.Take(24)) + (names.Count > 24 ? $" (+{names.Count - 24})" : ""))}{(full || ramDiff ? $"; RAM {(ramDiff ? "differs" : "equal")}" : "")}{(devOnly ? "; device state differs" : "")}");
                if (mu != null && mu.InBlock && mu.Blk.Fires > 0) Say($"  the planted error was made at cycle {mu.Blk.ExitCycle}; seen {a.Cpu.Cycle - mu.Blk.ExitCycle} instructions later");
                if (mu != null && mu.InBlock && mu.Blk.Fires == 0) Say("  NOTE: the planted error had NOT been made yet: this difference is not the mutant's");
                // --survive N (with --mutant): do not stop at the first compare point that sees the difference; list what differs at the next N
                // compare points too (does the error grow, stay, or vanish?), then bisect from the last equal checkpoint as usual
                if (mu != null && survive > 0 && survived < survive) { survived++; if (!devOnly) devSeen = -1; else devSeen = devOfs; diffSeen = true; continue; }
                ArmVerdict(1);
                return Bisect(args, ckpt, ckClock, a, b, chunk, memEvery, Say, sw, mu, devOnly ? devOfs : -1, batch0, arms);
            }
            if (diffSeen)
            {
                Say($"EQUAL AGAIN at the compare point at clock {a.Clock} ({(full ? "full check: every field, RAM, VGA memory, save states" : "field check: RAM not compared here")})");
                if (++survived > survive) { ArmVerdict(1); return Bisect(args, ckpt, ckClock, a, b, chunk, memEvery, Say, sw, mu, devSeen, batch0, arms); }
                continue;
            }
            if (mu != null && mu.Said && mu.SaidChunk < 0) mu.SaidChunk = n;
            if (full && mu != null && mu.Said && (mu.InBlock || mu.Kind == "codemark") && mu.Tries < mutTries && (mu.InBlock || n - mu.SaidChunk >= 2 * memEvery))
            {   // an error that left no trace: both machines are equal in every compared thing (fields, RAM, VGA memory, save states) AFTER it
                // was made (codemark: for 2 full rounds of checks, then the stale block gets its mark). It is said, counted, and a new one is armed.
                mu.Dead++; mu.Tries++;
                Say($"mutant {mu.Kind}: attempt {mu.Dead} LEFT NO TRACE: at the full check at clock {a.Clock} both machines are equal again in every field, all RAM, the VGA memory{(stateCmp ? " and the save states" : "")} ({(mu.InBlock ? "the wrong value was overwritten before anything kept it" : "the stale instruction did not run again, or its result was overwritten")}); arming attempt {mu.Tries} of at most {mutTries}, to be made by another block");
                a.Cpu.OracleMutRetire(mu.Blk);
                mu.RunsBefore += mu.Blk.RunsSeen; for (int i = 0; i < 8; i++) mu.WhyBefore[i] += mu.Blk.Why[i];
                if (mu.InBlock && mu.Blk.Fires > 0) mu.DeadBlocks.Add(mu.Blk.BlockStart); if (mu.Blk.Fires > 0 || mu.EditClock >= 0) mu.MadeBefore++;
                mu.Blk = new I386.OracleMut { N = mu.Blk.N, Bit = mu.Blk.Bit, FpBit = mu.Blk.FpBit, Skip = mu.DeadBlocks };
                mu.Armed = mu.Said = mu.Done = false; mu.EditClock = mu.DoneClock = -1; mu.SaidChunk = -1; mu.At = a.Clock;
            }
            if (full) { ckpt = sa ?? a.SaveState(); ckClock = a.Clock; }
            if (n % 512 == 0)
            {
                string w = Cov(a, cyW, jiW, out double wp); if (n > 512) minWin = Math.Min(minWin, wp); cyW = a.Cpu.Cycle; jiW = a.Cpu.JitInstrsTotal;
                Say($"progress {a.Clock - start} instr, {sw.Elapsed.TotalSeconds:F0} s, equal | window {w}");
            }
            if (a.Stopped != null || b.Stopped != null) { Say($"stopped: A {a.Stopped} B {b.Stopped}"); break; }
        }
        if (diffSeen) { ArmVerdict(1); return Bisect(args, ckpt, ckClock, a, b, chunk, memEvery, Say, sw, mu, devSeen, batch0, arms); }
        Say($"COVERAGE whole run {Cov(a, cy0, ji0, out _)}; lowest window after the first {(minWin > 100 ? "n/a" : minWin.ToString("F1") + "%")}");
        if (I386.JitStats) Say(a.Cpu.JitPipeStat());
        if (stateCmp) Say($"SAVE STATES compared {stateChecks} times: byte for byte the same {stateWhole}, the same by rule R4 (only lazy-flag bytes differ) {stateChecks - stateWhole}");
        Say($"REAL COMPARE SPACING: {Spacing()}");
        Say($"PASS {a.Clock - start} instructions, {checks} checks, {sw.Elapsed.TotalSeconds:F1} s ({(a.Clock - start) / sw.Elapsed.TotalSeconds / 1e6:F2} M instr/s for the pair)");
        if (mu == null) return ArmVerdict(0);   // 65: arm A did not really run its backend
        if (mu.Kind == "state:foldflags")
        {
            Say("CONTROL state:foldflags: folding the lazy flags into EFLAGS on machine A once, between two chunks, made no difference that a compare point of THIS run saw. NOT a proof that the machine does not depend on when flags are folded: --foldtest shows it does (AF after a logic op or shift)");
            return ArmVerdict(0);
        }
        if (mu.Kind == "codemark-ctl")
        {
            if (mu.EditClock < 0) { Say("CONTROL codemark-ctl: no block was rewritten (none reached --mutn runs with an immediate): NOT a control result"); return 3; }
            Say("CONTROL codemark-ctl PASS: the same rewrite WITH the code-write mark makes no difference, so the codemark mutant is caught because of the missing mark alone");
            return ArmVerdict(0);
        }
        Say(mu.InBlock ? (mu.Blk.Fires > 0 ? $"MUTANT {mu.Kind} NOT CAUGHT: the error was made (block {mu.Blk.BlockStart:X8}, cycle {mu.Blk.ExitCycle}) and no compare point saw a difference: a broken net, or an error with no effect ({mu.Tries} attempt(s), {mu.Dead} of them proven to have left no trace)"
                : mu.MadeBefore > 0 ? $"MUTANT {mu.Kind} NOT CAUGHT: made {mu.MadeBefore} time(s), each PROVEN to have left no trace (every field, RAM, VGA memory and save state equal at the next full check); the last attempt was {(mu.Armed ? "armed and not made" : "not armed")}: {mu.Blk.RunsSeen} runs seen in it, {mu.RunsBefore + mu.Blk.RunsSeen} in all {mu.Tries} attempts; runs that did not make it: {mu.WhyAll()}"
                : $"MUTANT {mu.Kind} NOT MADE: {(mu.Armed ? $"{mu.Blk.Wrapped} blocks wrapped, {mu.RunsBefore + mu.Blk.RunsSeen} runs {(I386.OracleX87Kind(mu.Kind) ? "of blocks with x87 opcodes " : mu.Kind == "mmx" ? "of blocks with MMX opcodes " : "")}seen since armed, none made the error (--mutn {mu.Blk.N} is per block); why not, by run: {mu.WhyAll()}" : "never armed")}")
            : mu.CodeMark ? (mu.EditClock >= 0 ? $"MUTANT codemark NOT CAUGHT: the stale block {mu.Blk.BlockStart:X8} made no difference (it may never have run that instruction again; {mu.Tries} attempt(s), {mu.Dead} retired after 2 rounds of full checks)" : "MUTANT codemark NOT MADE: no block reached --mutn runs with an immediate")
            : mu.Nothing ? $"MUTANT {mu.Kind} NOT MADE: this CPU model has no such state, nothing was changed (NOT a result about the comparator)"
            : mu.Kind == "state:tlb" ? "CONTROL state:tlb PASS: flushing machine A's TLB between two chunks (rule R3: not machine state) made no difference"
            : $"MUTANT {mu.Kind} NOT CAUGHT: a broken net");
        if (mu.Kind == "state:tlb") return ArmVerdict(0);
        return 3;   // a mutant run that never diverges is a broken net
    }

    // ---------------- any two arms, each alone in its own process (lane L9) ----------------

    /// <summary>One arm alone: a line per chunk (clock, architectural hash, and every --memevery chunks the RAM + picture hash).
    /// --finefrom N: chunks before N run silently, then --finecount single instructions, a line each (index, clock, EIP, hash) and, with
    /// --fineat I, every architectural field before and after instruction I. --mutant: flips a bit of EBX halfway (the parent gives it to arm A only).</summary>
    private static int TraceChild(string[] args, string arm, string st, long total, int chunk, int memEvery, bool mutant)
    {
        int arc = X86Arms.Apply("x86oracle", arm, int.Parse(Arg(args, "--hot") ?? "0"), Environment.GetEnvironmentVariable("X86_JITSTAT") != null); if (arc != 0) return arc;
        foreach (var kv in (Arg(args, "--armenv") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)) { var p = kv.Split('=', 2); Environment.SetEnvironmentVariable(p[0], p.Length > 1 ? p[1] : "1"); }
        var bc0 = I386.ArmBackendNow();
        var m = Build(args, File.ReadAllBytes(st), arm == "interp");
        var (rx0, ri0) = m.Cpu.ArmRunInstrs(); long cyA0 = m.Cpu.Cycle;
        if (m.Cpu.ArmName != arm) return X86Arms.Refuse("x86oracle", $"arm {arm} REFUSED: the machine runs {m.Cpu.ArmName}");
        long fineFrom = long.Parse(Arg(args, "--finefrom") ?? "-1"), fineAt = long.Parse(Arg(args, "--fineat") ?? "-1"); int fineCount = int.Parse(Arg(args, "--finecount") ?? chunk.ToString());
        using var w = new StreamWriter(Arg(args, "--armout")!);
        // (lane ORC2) the device state too, by rule R4, as one hash on every full line; a save block layout this tool does not know: said, not guessed
        int tdev = -1;
        if (!_old && !args.Contains("--nostatecmp") && fineFrom < 0) { tdev = DevOfs(m, m.SaveState(), out string? bad); if (bad != null) { w.WriteLine("# save states NOT compared: " + bad); tdev = -1; } }
        long start = m.Clock, mutAt = start + total / 2; bool mutDone = false; long n = 0;
        void Mut() { if (mutant && !mutDone && m.Clock >= mutAt) { m.Cpu.R[3] ^= 0x100; mutDone = true; } }
        while (m.Clock - start < total && m.Stopped == null)
        {
            if (n == fineFrom)
            {
                m.Batch = 1;
                for (int i = 0; i < fineCount && m.Stopped == null; i++)
                {
                    if (i == fineAt) foreach (var (name, v) in Arch(m)) w.WriteLine($"before {name} {v:X}");
                    uint ip = m.Cpu.NextIp; ulong lin = m.Cpu.SegBase[1] + ip;   // (the instruction about to run: Ip is the one that ran last)
                    if (i == fineAt) w.WriteLine($"bytes {string.Join(" ", Enumerable.Range(0, 12).Select(k => { uint p = Phys(m.Cpu, lin + (ulong)k); return p != 0xffffffffu ? m.Cpu.Mem[p].ToString("X2") : "??"; }))} phys {Phys(m.Cpu, lin):X8} cr3 {m.Cpu.Cr3:X8}");
                    m.RunClock(1); Mut();
                    if (i == fineAt) { foreach (var (name, v) in Arch(m)) w.WriteLine($"after {name} {v:X}"); w.WriteLine($"after RAM+VGA {MemHash(m.Cpu.Mem, m.Cpu.MemSize) ^ VHash(m):X16}"); }
                    else if (fineAt < 0) w.WriteLine($"i {i} clock {m.Clock} eip {ip:X8} arch {ArchHash(m):X16}" + (i % 4096 == 4095 || i == fineCount - 1 ? $" full {FullHash(m):X16}" : ""));
                }
                break;
            }
            m.RunClock(chunk); Mut(); n++;
            if (fineFrom < 0) w.WriteLine($"chunk {n} clock {m.Clock} arch {ArchHash(m):X16}" + (n % memEvery == 0 ? $" full {FullHash(m):X16}" + (tdev >= 0 ? $" state {StateHash(m.SaveState(), tdev):X16}" : "") : ""));
        }
        if (fineFrom < 0)
        {
            w.WriteLine($"end clock {m.Clock} full {FullHash(m):X16} stopped {m.Stopped ?? "-"}");
            w.WriteLine($"# arm {m.Cpu.ArmName}: {m.Clock - start} instructions, compiled regions {m.Cpu.JitCompiled}, {(I386.JitStats ? Cov(m, cyA0, 0, out _) : "coverage n/a (X86_JITSTAT)")}, declines {m.Cpu.JitDeclines}");
            var (rx, ri) = m.Cpu.ArmRunInstrs();
            foreach (var nl in X86Arms.Notes(arm, bc0, rx < 0 ? -1 : rx - rx0, ri < 0 ? -1 : ri - ri0, m.Cpu.Cycle - cyA0, out _)) w.WriteLine(nl);
        }
        return 0;
    }

    private static int TracePair(string[] args, string[] arms)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"x86oracle_{Environment.ProcessId}"); Directory.CreateDirectory(dir);
        try
        {
            var pass = new List<string>(); bool mutant = false;
            for (int i = 0; i < args.Length; i++) { if (args[i] is "--arm" or "--log") { i++; continue; } if (args[i] == "--mutant") { mutant = true; if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) i++; continue; } if (args[i] == "--trace") continue; pass.Add(args[i]); }
            X86Arms.ChildResult[] Both(string tag, params string[] extra)
            {
                var r = new X86Arms.ChildResult[2];
                System.Threading.Tasks.Parallel.For(0, 2, i => r[i] = X86Arms.RunChild(arms[i], pass.Concat(extra).Concat(new[] { "--arm", arms[i], "--armout", Path.Combine(dir, $"{tag}{i}.txt") }).Concat(i == 0 && mutant ? new[] { "--mutant" } : Array.Empty<string>()), int.Parse(Arg(args, "--hot") ?? "0"), Environment.GetEnvironmentVariable("X86_JITSTAT") != null));
                return r;
            }
            var res = Both("t");
            for (int i = 0; i < 2; i++)
            {
                if (res[i].Rc == X86Arms.RcRefused) { Console.WriteLine(res[i].Out.Trim()); Console.WriteLine($"x86oracle: ARMS {arms[0]} vs {arms[1]}: REFUSED (arm {arms[i]} cannot run in this build); nothing was compared"); return X86Arms.RcRefused; }
                if (res[i].Rc != 0) { Console.WriteLine($"x86oracle: arm {arms[i]} failed rc {res[i].Rc}: {res[i].Out}"); return 2; }
            }
            var ta = File.ReadAllLines(Path.Combine(dir, "t0.txt")); var tb = File.ReadAllLines(Path.Combine(dir, "t1.txt"));
            int rc = X86Arms.Compare("x86oracle", arms, ta, tb);
            if (rc == 0) { Console.WriteLine($"x86oracle: {(mutant ? "MUTANT NOT CAUGHT (a broken net)" : "PASS")} trace mode, {ta.Length} lines per arm"); return mutant ? 3 : 0; }
            if (rc == X86Arms.RcInvalid) { Console.WriteLine($"x86oracle: the traces are identical but an arm did not run its backend: NOT a pass for {arms[0]} vs {arms[1]}"); return rc; }
            // the first chunk that differs, replayed per instruction on both arms
            var ca = ta.Where(l => l.StartsWith("chunk ")).ToArray(); var cb = tb.Where(l => l.StartsWith("chunk ")).ToArray();
            int first = 0; while (first < Math.Min(ca.Length, cb.Length) && ca[first] == cb[first]) first++;
            int from = first; while (from > 0 && !ca[from - 1].Contains(" full ")) from--;   // RAM is only hashed every --memevery chunks: start at the last chunk known equal in full
            // (the replay length is the REAL clock distance of those chunks: a chunk is whole board batches and can be longer than --chunk)
            static long ClockOf(string l) { var t = l.Split(' '); return long.Parse(t[3]); }
            int chunk = int.Parse(Arg(args, "--chunk") ?? "65536");
            long c1 = ClockOf(first < ca.Length ? ca[first] : ca[^1]), c0 = from > 0 ? ClockOf(ca[from - 1]) : c1 - (long)(first + 1) * chunk - chunk;
            if (first < cb.Length) c1 = Math.Max(c1, ClockOf(cb[first]));
            int count = (int)Math.Min(int.MaxValue, Math.Max((long)(first - from + 1) * chunk, c1 - c0 + 1));
            Console.WriteLine($"x86oracle: first differing chunk {first + 1}; replaying chunks {from + 1}..{first + 1} per instruction ({count} instructions) on both arms");
            res = Both("f", "--finefrom", from.ToString(), "--finecount", count.ToString());
            var fa = File.ReadAllLines(Path.Combine(dir, "f0.txt")); var fb = File.ReadAllLines(Path.Combine(dir, "f1.txt"));
            int k = 0; while (k < Math.Min(fa.Length, fb.Length) && fa[k] == fb[k]) k++;
            if (k >= Math.Min(fa.Length, fb.Length)) { Console.WriteLine("x86oracle: no divergence when replayed per instruction (it depends on the batch length / block boundaries: rerun with a smaller --chunk)"); return 4; }
            Console.WriteLine($"x86oracle: FIRST DIVERGENT INSTRUCTION index {k} of the replay\n    {arms[0],-6} {fa[k]}\n    {arms[1],-6} {fb[k]}");
            res = Both("d", "--finefrom", from.ToString(), "--finecount", count.ToString(), "--fineat", k.ToString());
            var da = File.ReadAllLines(Path.Combine(dir, "d0.txt")); var db = File.ReadAllLines(Path.Combine(dir, "d1.txt"));
            foreach (var l in da.Where(l => l.StartsWith("bytes"))) Console.WriteLine("    " + l);
            for (int i = 0; i < Math.Min(da.Length, db.Length); i++) if (da[i] != db[i]) Console.WriteLine($"    {arms[0]}: {da[i]}   |   {arms[1]}: {db[i]}");
            return 1;
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    /// <summary>Find the first instruction after which the two machines differ. WARM (the default): both machines are reloaded IN PLACE from the last
    /// equal checkpoint, so machine A keeps its compiled blocks (they compare their bytes once after the load) and a difference made by compiled code
    /// comes back; the step K is divided by 8 down to 1, the board's batch with it so devices interleave the same on both. If the warm replay shows
    /// no difference, the old COLD replay (two fresh machines per level) is tried. devOfs >= 0: the difference is in device state only, so every step
    /// also compares the save states.</summary>
    private static int Bisect(string[] args, byte[] ckpt, long ckClock, PcMachine a, PcMachine b, int chunk, int memEvery, Action<string> Say, Stopwatch sw, Mutant? mu, int devOfs, int batch0, string[] arms)
    {
        long seenClock = a.Clock;
        Say($"DIVERGENCE within the chunks ending at clock {a.Clock} (last equal checkpoint {ckClock}, {seenClock - ckClock} clock units before); bisecting");
        bool cold = args.Contains("--coldbisect") && (mu == null || mu.Boundary);
        byte[] ck0 = ckpt; long ckClock0 = ckClock;
        bool Differ(PcMachine x, PcMachine y) => FullHash(x) != FullHash(y) || (devOfs >= 0 && !StateEq(x.SaveState(), y.SaveState(), devOfs, out _, out _));
        for (int pass = 0; pass < 2; pass++)
        {
            ckpt = ck0; ckClock = ckClock0;
            Say(cold ? "  cold replay: two fresh machines per level (machine A starts with no compiled block)" : "  warm replay: both machines reloaded in place (machine A keeps its compiled blocks)");
            void Reload(byte[] s) { if (cold) { a = Build(args, s, false); b = Build(args, s, true); } else { a.LoadState(s); b.LoadState(s); } }
            // (the replay window is the REAL clock distance from the checkpoint to the compare point that saw the difference, with slack; the nominal
            // chunk * memevery is too short when the board's batches make the chunks longer than asked: review REV-ORC2 item 3)
            // LEVEL 0 (warm, CPU fields): the same steps as the run itself (same chunk, same batch), so a planted error is made again at the same
            // cycle and the difference comes back at the same compare point; only the fields are compared, nothing is saved. Then once more up to
            // the last step that was equal: if RAM, VGA memory and the picture are equal there too, THAT is the checkpoint and the levels below
            // look inside one chunk only. (A coarse first step loses a small error that is overwritten within the step: an x87 register one ulp
            // off was "NOT REPRODUCED" at step 16384 while the run itself, at chunk 256, had seen it.)
            long win = -1;
            if (!cold && devOfs < 0)
            {
                Reload(ckpt); a.Batch = b.Batch = batch0;
                if (MutReplayStart(mu, a, ckClock, Say))
                {
                    long lastEq = -1, endAt = seenClock + 2L * chunk; bool hit = false;
                    while (a.Clock < endAt && a.Stopped == null)
                    {
                        long here = a.Clock;
                        a.RunClock(chunk); b.RunClock(chunk); MutStep(mu, a, b, null, true);
                        if (ArchHash(a) != ArchHash(b)) { hit = true; lastEq = here; break; }
                    }
                    long hitClock = a.Clock;
                    if (!hit) Say($"  level 0 (the run's own steps of {chunk}, fields only): no field difference up to clock {a.Clock}; bisecting the whole window");
                    else if (lastEq > ckClock)
                    {
                        Reload(ckpt); a.Batch = b.Batch = batch0;
                        if (MutReplayStart(mu, a, ckClock, Say))
                        {
                            while (a.Clock < lastEq && a.Stopped == null) { a.RunClock(chunk); b.RunClock(chunk); MutStep(mu, a, b, null, true); }
                            if (a.Clock == lastEq && !Differ(a, b))
                            {
                                ckpt = a.SaveState(); ckClock = lastEq; win = Math.Max(4L * chunk, (hitClock - lastEq) * 2);
                                Say($"  level 0 (the run's own steps of {chunk}): everything equal at clock {lastEq}, fields differ {hitClock - lastEq} clock units later; bisecting inside that step");
                            }
                            else Say($"  level 0: fields first differ after clock {lastEq}, but RAM / VGA memory already differ there (the error is older than its first field difference); bisecting the whole window");
                        }
                    }
                    else Say($"  level 0: fields differ in the first step after the checkpoint ({hitClock - lastEq} clock units)");
                    if (hit && lastEq == ckClock) win = Math.Max(4L * chunk, (hitClock - lastEq) * 2);
                }
            }
            bool noReplay = false; long lastReal = 0;
            int k = chunk; bool ok = true, anyFound = false; long limit = win > 0 ? win : Math.Max((long)chunk * (memEvery + 2) * 2, (seenClock - ckClock) * 2 + 4L * chunk); int coarse = 0;
            // (every step saves a state and hashes all RAM: the first level takes at most about 512 steps over the window, whatever the chunk)
            while ((long)k / 8 * 512 < limit && k < (1 << 24)) k *= 8;
            while (ok)
            {
                int kPrev = k;
                k = Math.Max(1, k / 8);
                Reload(ckpt);
                a.Batch = b.Batch = Math.Min(batch0, k);
                if (!MutReplayStart(mu, a, ckClock, Say))
                {   // (a level above already found the window: that result stands, as a window)
                    if (anyFound) { coarse = kPrev; noReplay = true; Say($"  NARROWED TO the {lastReal} clock units after clock {ckClock} (step {kPrev}), not to one instruction: the replay that found this window used the error up (a stale block is dropped once a marked write reaches it, and a reload in place cannot bring a dropped block back)"); break; }
                    ok = false; break;
                }
                bool found = false; long from = a.Clock;
                byte[] last = ckpt; long lastClock = ckClock;
                while (a.Clock - from < limit)
                {
                    byte[] here = a.SaveState(); long hereClock = a.Clock;
                    a.RunClock(k); b.RunClock(k); MutStep(mu, a, b, null, true);
                    if (Differ(a, b)) { found = true; last = here; lastClock = hereClock; break; }
                    if (a.Stopped != null) break;
                }
                if (!found)
                {
                    Say($"  step {k}: no divergence when replayed for {a.Clock - from} clock units (window {limit}, batch {a.Batch})");
                    // a finer step that does not show it (the batch length changes what runs compiled): the report is made at the last step that did
                    if (anyFound) { coarse = kPrev; Say($"  NARROWED TO {kPrev} clock units after clock {ckClock}, not to one instruction"); break; }
                    ok = false; break;
                }
                Say($"  step {k}: diverges after clock {lastClock} (this step really ran {a.Clock - lastClock} clock units)");
                ckpt = last; ckClock = lastClock; anyFound = true; lastReal = a.Clock - lastClock;
                limit = Math.Max((long)k * 4, (a.Clock - lastClock) * 2);   // (the next level looks inside this step only, by its REAL length, with slack)
                if (k == 1) break;
            }
            if (!ok)
            {
                if (!cold && (mu == null || mu.Boundary) && pass == 0) { cold = true; continue; }
                if (mu != null && mu.CodeMark && mu.Blk.StaleNone > 0) Say($"  codemark: in {mu.Blk.StaleNone} replay(s) machine A had NO compiled block with the rewritten instruction at the rewrite (the reload at the checkpoint dropped it: the code was not in RAM yet, or not the same), so the replay made no error");
                Say("NOT REPRODUCED when replayed (it depends on the batch length, on background compiling, or on compiled blocks that a replay does not have): rerun with X86_JITSYNC=1 and a smaller --chunk");
                a.Batch = b.Batch = batch0;
                return 4;
            }
            // report: one instruction from the last equal point on both
            int rk = coarse > 0 ? coarse : 1;
            // (narrowed to a window only: the instructions machine B runs in it, to place the window against the block)
            var winPhys = new List<uint>();
            if (coarse > 0)
            {
                Reload(ckpt); b.Batch = 1; long b0 = b.Clock;
                while (b.Clock - b0 < (noReplay ? lastReal : coarse) && winPhys.Count < 16384) { winPhys.Add(Phys(b.Cpu, b.Cpu.SegBase[1] + b.Cpu.NextIp)); long bc = b.Clock; b.RunClock(1); if (b.Clock == bc) break; }
            }
            if (noReplay && mu != null)
            {
                int hit = winPhys.Count(x => x != 0xffffffffu && mu.Blk.InBlock(x)); bool ed = mu.CodeMark && winPhys.Contains(mu.Blk.EditInstr);
                Say($"FIRST DIVERGENT WINDOW: the {lastReal} clock units after clock {ckClock} ({winPhys.Count} instructions on {arms[1]}); not replayed once more, so no field list");
                Say($"bisect done in {sw.Elapsed.TotalSeconds:F1} s");
                a.Batch = b.Batch = batch0;
                Say($"MUTANT {mu.Kind} CAUGHT; BISECTED TO THE BLOCK: {(hit > 0 ? "YES (to a window)" : "NO")}: {hit} of the {winPhys.Count} instructions of the first divergent window are instructions of block {mu.Blk.BlockStart:X8} ({mu.Blk.BlockAddrs.Length} instructions){(mu.CodeMark ? (ed ? "; the rewritten instruction runs in the window" : "; the rewritten instruction does not run in the window") : "")}");
                return hit > 0 ? 1 : 5;
            }
            Reload(ckpt); a.Batch = b.Batch = Math.Min(batch0, rk);
            if (!MutReplayStart(mu, a, ckClock, Say)) return 4;
            var c = a.Cpu; uint ip = c.NextIp; ulong lin = c.SegBase[1] + ip; uint phys = Phys(c, lin);
            string bytes = string.Join(" ", Enumerable.Range(0, 12).Select(i => { uint p = Phys(c, lin + (ulong)i); return p != 0xffffffffu ? c.Mem[p].ToString("X2") : "??"; }));
            long clk0 = a.Clock; var pa = Arch(a);
            a.RunClock(rk); b.RunClock(rk); MutStep(mu, a, b, null, true);
            var fa = Arch(a); var fb = Arch(b);
            Say($"{(coarse > 0 ? $"FIRST DIVERGENT WINDOW ({coarse} clock units, {winPhys.Count} instructions on {arms[1]}) starts" : "FIRST DIVERGENT INSTRUCTION")} at clock {clk0} -> EIP {ip:X8} (CS base {c.SegBase[1]:X8}, bytes {bytes}, through CR3 {c.Cr3:X8}, phys {phys:X8})");
            int nd = 0;
            for (int i = 0; i < Math.Min(fa.Count, fb.Count); i++) if (fa[i].Item2 != fb[i].Item2) { nd++; Say($"  {fa[i].Item1}: {arms[0]} {fa[i].Item2:X} {arms[1]} {fb[i].Item2:X} (before: {(i < pa.Count ? pa[i].Item2.ToString("X") : "?")})"); }
            var ma = a.Cpu.Mem; var mb = b.Cpu.Mem; int shown = 0;
            for (uint p = 0; p < a.Cpu.MemSize && shown < 16; p++) if (ma[p] != mb[p]) { Say($"  MEM {p:X8}: {arms[0]} {ma[p]:X2} {arms[1]} {mb[p]:X2}"); shown++; }
            if (VHash(a) != VHash(b)) Say("  VGA picture differs");
            if (devOfs >= 0 && !StateEq(a.SaveState(), b.SaveState(), devOfs, out _, out string dw)) Say("  " + dw);
            if (nd == 0 && shown == 0 && devOfs < 0 && VHash(a) == VHash(b)) Say("  (no field, RAM byte or VGA byte differs after this one instruction replayed alone)");
            Say($"bisect done in {sw.Elapsed.TotalSeconds:F1} s");
            a.Batch = b.Batch = batch0;
            if (mu == null) return 1;
            if (mu.Nothing) { Say($"NOTE: mutant {mu.Kind} changed NOTHING (this CPU model has no such state): the difference above is not the mutant's"); return 1; }
            if (mu.InBlock || mu.Kind == "codemark")
            {
                bool inBlk = phys != 0xffffffffu && mu.Blk.InBlock(phys);
                if (coarse > 0)
                {
                    int hit = winPhys.Count(x => x != 0xffffffffu && mu.Blk.InBlock(x));
                    Say($"MUTANT {mu.Kind} CAUGHT; BISECTED TO THE BLOCK: {(hit > 0 ? "YES (to a window)" : "NO")}: {hit} of the {winPhys.Count} instructions of the first divergent window ({coarse} clock units) are instructions of block {mu.Blk.BlockStart:X8} ({mu.Blk.BlockAddrs.Length} instructions)");
                    return hit > 0 ? 1 : 5;
                }
                string exact = mu.Kind == "codemark" ? (phys == mu.Blk.EditInstr ? " (the rewritten instruction itself)" : $" (the rewritten instruction is at {mu.Blk.EditInstr:X8})") : "";
                Say($"MUTANT {mu.Kind} CAUGHT; BISECTED TO THE BLOCK: {(inBlk ? "YES" : "NO")}: the first divergent instruction (RAM {phys:X8}) is {(inBlk ? "" : "NOT ")}one of the {mu.Blk.BlockAddrs.Length} instructions of block {mu.Blk.BlockStart:X8}{exact}");
                return inBlk ? 1 : 5;
            }
            bool ctl = mu.Kind is "codemark-ctl" or "state:foldflags" or "state:tlb";
            Say(ctl ? $"CONTROL {mu.Kind} FAILED: it must make no difference" : $"MUTANT {mu.Kind} CAUGHT (made between two chunks at clock {mu.DoneClock}; first divergent instruction above = the step at which the replay makes it)");
            return ctl ? 6 : 1;
        }
        return 4;
    }
}
