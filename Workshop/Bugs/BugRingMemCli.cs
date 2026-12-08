using System;
using System.Diagnostics;
using System.IO;
using NesEmulator.Debugging.Capture;
using NesEmulator.Systems;
using NesEmulator.X86;

namespace BrokenNes.Workshop.Bugs;

/// <summary>
/// <c>--bugringmem</c>: the bug capture ring's memory bound (the desktop app grew to 29 GB running Windows 2000: the ring kept 32 states of
/// 600 MB and more each, a PC state carrying its whole disk diff). No game data needed: a made-up machine whose states are big for a small
/// budget; the kept states must stay inside the budget, the capture must still reach back 30 s, and the same run without a budget must
/// break the bound (the check can fail). Exit 0 when all hold.
/// <para><c>--bugringmem --pc HDD --machine KEY [--cd ISO] [--loadstate STATE] [--frames N] [--budget-mb N] [--cap-mb N]</c>: the measurement:
/// a real PC session with the ring attached as the desktop attaches it; one line every 5 s (working set, managed heap, states kept).
/// Stops by itself past --cap-mb of working set.</para>
/// </summary>
internal static class BugRingMemCli
{
    public static int Run(string[] args)
    {
        string? Opt(string k) { int i = Array.FindIndex(args, a => a.Equals(k, StringComparison.OrdinalIgnoreCase)); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        if (Opt("--pc") is string hdd) return Pc(hdd, Opt);
        int fails = 0;
        void Check(string what, bool ok, string detail) { Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}: {detail}"); if (!ok) fails++; }

        const int StateBytes = 8 << 20; const long Budget = 64L << 20; const int Frames = 6000;
        (long peak, int stride, int kept, BugCaptureData d) Soak(long budget)
        {
            int taken = 0;
            var src = new BugCaptureSource("pc", () => new byte[StateBytes], "", () => 1, () => 2, p => p.FromArgb(new uint[4], 2, 2))
            {
                // a state of StateBytes, packed on a worker into the buffer the ring hands back when it fits (as the x86 PC does)
                BeginSaveState = reuse => { int n = ++taken; return () => { var b = reuse != null && reuse.Length >= StateBytes ? reuse : new byte[StateBytes]; b[0] = (byte)n; return new ArraySegment<byte>(b, 0, StateBytes); }; },
            };
            var ring = new BugCaptureRing { StateBudgetBytes = budget };
            ring.Attach(src, 44100, 60, true);
            long peak = 0;
            for (int f = 0; f < Frames; f++) { ring.Frame(PadButtons.None, PadButtons.None); if (f % 60 == 59) peak = Math.Max(peak, ring.StateBytesKept); }
            return (peak, ring.Stride, ring.StatesKept, ring.Capture());
        }

        var (peak, stride, kept, d) = Soak(Budget);
        Check("big states: the kept states stay inside the budget", peak <= Budget, $"peak {peak >> 20} MB of {StateBytes >> 20} MB states, budget {Budget >> 20} MB, {kept} kept, one every {stride} s");
        Check("big states: taken less often, not every second", stride > 1, $"stride {stride}");
        Check("big states: the capture still reaches back 30 s and starts from a state", d.Frames >= 30 * 60 && d.StartState != null && d.StartState.Length == StateBytes, $"{d.Frames} frames from {d.Start}");
        var (peak0, stride0, kept0, d0) = Soak(long.MaxValue);
        Check("NEGATIVE: without a budget the same run keeps every state (the bound can fail)", peak0 > Budget && kept0 >= 32, $"peak {peak0 >> 20} MB, {kept0} kept");
        Check("small states: one a second and 32 kept, as before", stride0 == 1 && d0.Frames >= 30 * 60 && d0.Frames <= 32 * 60, $"stride {stride0}, {d0.Frames} frames");

        // the big disk's save: the file is the disk as it was when the snapshot was taken (writes made while it is written do not reach it),
        // and writing it allocates no whole-disk array
        {
            var rnd = new Random(7); var bas = new byte[96 << 20]; rnd.NextBytes(bas.AsSpan(0, 4 << 20));
            var disk = new DiskImage(bas, false); var sec = new byte[512 * 64];
            for (int i = 0; i < 2000; i++) { rnd.NextBytes(sec); disk.Write(rnd.Next(0, (int)disk.TotalSectors - 64), 64, sec); }
            byte[] want = disk.ToArray();
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            var write = disk.SnapshotToFile();
            for (int i = 0; i < 500; i++) { rnd.NextBytes(sec); disk.Write(rnd.Next(0, (int)disk.TotalSectors - 64), 64, sec); }   // (the machine goes on writing)
            string tmp = Path.Combine(Path.GetTempPath(), $"bugringmem_{Environment.ProcessId}.img");
            long a1 = GC.GetAllocatedBytesForCurrentThread();
            write(tmp);
            long alloc = GC.GetAllocatedBytesForCurrentThread() - a1;
            byte[] got = File.ReadAllBytes(tmp); File.Delete(tmp);
            Check("disk save: the file is the disk as it was at the snapshot", got.AsSpan().SequenceEqual(want), $"{got.Length >> 20} MB, {disk.OverlaySectors} sectors written");
            Check("NEGATIVE: the disk moved on after the snapshot (the file check can fail)", !disk.ToArray().AsSpan().SequenceEqual(want), "later writes are in the disk, not in the file");
            Check("disk save: written without a whole-disk array", alloc < 8 << 20, $"{alloc >> 10} KB allocated writing a {bas.Length >> 20} MB disk");
            rnd.NextBytes(sec); disk.Write(5, 64, sec);
            var w2 = disk.SnapshotToFile(); w2(tmp); bool same = File.ReadAllBytes(tmp).AsSpan().SequenceEqual(disk.ToArray()); File.Delete(tmp);
            Check("disk save: the next save holds the later writes", same, "equal to the disk");
        }

        // the disk journal: the diff as it was at an earlier moment, byte for byte, while the disk goes on changing (new sectors, rewrites,
        // sectors written back to the base's content)
        {
            var rnd = new Random(11); var bas = new byte[8 << 20]; rnd.NextBytes(bas.AsSpan(0, 1 << 20));
            var disk = new DiskImage(bas, false); var sec = new byte[512 * 8]; var one = new byte[512];
            void Stir(int n)
            {
                for (int i = 0; i < n; i++)
                {
                    int lba = rnd.Next(0, 2048);   // (a small area: many rewrites)
                    if (i % 5 == 0) { disk.ReadBase(lba, one); disk.Write(lba, 1, one); }   // back to the base: leaves the diff
                    else { rnd.NextBytes(sec); disk.Write(lba, 8, sec); }
                }
            }
            byte[] Diff() { var ms = new MemoryStream(); using (var w = new BinaryWriter(ms)) disk.SaveDiff(w); return ms.ToArray(); }
            byte[]? DiffAt(long e) { var ms = new MemoryStream(); using var w = new BinaryWriter(ms); return disk.SaveDiffAt(w, e) ? ms.ToArray() : null; }
            Stir(300);
            var moments = new System.Collections.Generic.List<(long id, byte[] diff)>();
            for (int k = 0; k < 6; k++) { moments.Add((disk.BeginEpoch(), Diff())); Stir(200); }
            bool all = true; foreach (var (id, diff) in moments) { var got = DiffAt(id); all &= got != null && got.AsSpan().SequenceEqual(diff); }
            Check("disk journal: the diff of every kept moment is the one saved then", all, $"{moments.Count} moments, {disk.JournalBytes >> 10} KB of rewritten sectors kept");
            Check("NEGATIVE: the disk moved on since (the comparison can fail)", !Diff().AsSpan().SequenceEqual(moments[0].diff), "the diff now is another");
            disk.KeepEpochs(2);
            Check("disk journal: dropped moments are refused, the kept ones still exact", DiffAt(moments[0].id) == null && DiffAt(moments[3].id) == null && DiffAt(moments[4].id)!.AsSpan().SequenceEqual(moments[4].diff) && DiffAt(moments[5].id)!.AsSpan().SequenceEqual(moments[5].diff), $"{disk.Epochs} kept");
            long cap = DiskImage.JournalCap; DiskImage.JournalCap = 64 << 10;
            long e1 = disk.BeginEpoch(); Stir(2000);
            DiskImage.JournalCap = cap;
            Check("disk journal: past its cap the oldest moments go (bounded), and say so", disk.JournalBytes <= 64 << 10 && DiffAt(e1) == null, $"{disk.JournalBytes >> 10} KB kept of a 64 KB cap");
            disk.KeepEpochs(0);
            Check("disk journal: stopped, it holds nothing", disk.JournalBytes == 0 && disk.Epochs == 0, "0 bytes");
        }

        // the lean state (no disks) made whole later is the full state of its moment, byte for byte: a PC on a blank disk (no game data),
        // its disk written from outside between frames
        {
            var img = new byte[32 << 20]; img[510] = 0x55; img[511] = 0xaa; img[0x1c2] = 6; img[0x1c3] = 15; img[0x1c4] = 63;
            var pc = new PcSession(img, "blank.img");
            var rnd = new Random(5); var sec = new byte[512 * 16];
            void Run(int frames) { for (int f = 0; f < frames; f++) { rnd.NextBytes(sec); pc.Machine.Hdd[0]!.Write(rnd.Next(0, 4000), 16, sec); pc.RunFrame(); } }
            Run(30);
            byte[] full = pc.BeginSaveState(null)().ToArray();
            byte[] lean = pc.BeginLeanState(null)().ToArray();
            Run(30);
            byte[]? whole = pc.CompleteState(lean);
            Check("lean state: made whole 30 frames later, it is the full state of its moment", whole != null && whole.AsSpan().SequenceEqual(full), $"lean {lean.Length >> 10} KB, full {full.Length >> 10} KB");
            Check("NEGATIVE: the full state now is another (the comparison can fail)", !pc.BeginSaveState(null)().ToArray().AsSpan().SequenceEqual(full), "the machine and its disk moved on");
            pc.Machine.KeepDiskEpochs(0);
            Check("lean state: refused once its moment is dropped", pc.CompleteState(lean) == null, "null");

            // a bare machine state loaded into a fresh session (the desktop's --pc-loadstate): the sound carries on from the state's
            // present; drawn from the fresh machine's time 0 it was every sample of the state's guest time at once (1 GB for a few hours)
            Run(120);
            var raw = new MemoryStream(); pc.Machine.SaveState(raw);
            var pc2 = new PcSession(img, "blank.img");
            pc2.RunFrame();
            pc2.LoadMachineState(raw.ToArray());
            pc2.RunFrame();
            int pending = pc2.Machine.Speaker.Pending;
            Check("bare state load: the speaker draws one frame of sound after it, not the state's whole past", pending <= 44100 / 5, $"{pending} samples waiting after one frame (over 2 s of guest time in the state)");
        }
        Console.WriteLine(fails == 0 ? "bugringmem: OK" : $"bugringmem: {fails} FAILED");
        return fails == 0 ? 0 : 1;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void LoadStateFile(PcSession s, string path) { var b = File.ReadAllBytes(path); try { s.LoadState(b); } catch (InvalidDataException) { s.LoadMachineState(b); } }

    private static int Pc(string hdd, Func<string, string?> opt)
    {
        int frames = int.Parse(opt("--frames") ?? "6000"); long cap = long.Parse(opt("--cap-mb") ?? "8000");
        if (opt("--cd") is string cd) Environment.SetEnvironmentVariable("BROKENNES_X86_CD", Path.GetFullPath(cd));
        var s = new PcSession(File.ReadAllBytes(hdd), Path.GetFileName(hdd), machine: opt("--machine") ?? PcMachinePreset.ClassicKey);
        if (opt("--loadstate") is string st) LoadStateFile(s, st);   // (in its own method: the file's bytes are not kept alive by this one's frame)
        var ring = new BugCaptureRing();
        if (opt("--budget-mb") is string bm) ring.StateBudgetBytes = bm == "none" ? long.MaxValue : long.Parse(bm) << 20;
        if (opt("--no-ring") == null && Array.IndexOf(Environment.GetCommandLineArgs(), "--no-ring") < 0) ring.Attach(BugCaptureSource.For(s), 44100, s.FramesPerSecond, false);
        var sw = Stopwatch.StartNew(); double next = 0;
        bool live = Array.IndexOf(Environment.GetCommandLineArgs(), "--live") >= 0;   // (diagnostic: a full collection at every line, and what is left)
        int liveEvery = int.Parse(opt("--live-every") ?? "0"), lines = 0;               // (or at every Nth line: a soak's live size without changing its course much)
        double every = double.Parse(opt("--every") ?? "5", System.Globalization.CultureInfo.InvariantCulture), wall = double.Parse(opt("--wallsec") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
        // --disk-save DIR: the desktop's periodic save of the disk (every 600 frames when it changed, written on a worker)
        string? saveDir = opt("--disk-save"); System.Threading.Tasks.Task? saving = null; int saves = 0;
        if (saveDir != null) { Directory.CreateDirectory(saveDir); s.MarkDiskSaved(); }
        Console.WriteLine("t_s,frame,ws_mb,private_mb,managed_mb,states_kept,states_mb,last_state_mb,stride,gc_committed_mb,loh_mb,fragmented_mb,gen2_count,disk_sectors_written,gen0_count,gen1_count,allocated_total_mb,jit_blocks_compiled,disk_journal_mb,disk_journal_moments,disk_saves,states_lost");
        for (int f = 0; f < frames && (wall <= 0 || sw.Elapsed.TotalSeconds < wall); f++)
        {
            ring.Frame(PadButtons.None, PadButtons.None);
            s.RunFrame();
            if (saveDir != null && f % 600 == 599 && (saving == null || saving.IsCompleted) && s.BeginDiskSave(false) is { } write)
            {
                saves++;
                saving = System.Threading.Tasks.Task.Run(() => { string t = Path.Combine(saveDir, "disk.tmp"); write(t); File.Move(t, Path.Combine(saveDir, "disk.img"), true); });
            }
            if (sw.Elapsed.TotalSeconds < next) continue;
            next += every; lines++;
            var p = Process.GetCurrentProcess();
            var gi = GC.GetGCMemoryInfo();
            Console.WriteLine($"{sw.Elapsed.TotalSeconds:F0},{f},{p.WorkingSet64 >> 20},{p.PrivateMemorySize64 >> 20},{GC.GetTotalMemory(false) >> 20},{ring.StatesKept},{ring.StateBytesKept >> 20},{ring.LastStateBytes >> 20},{ring.Stride},{gi.TotalCommittedBytes >> 20},{gi.GenerationInfo[3].SizeAfterBytes >> 20},{gi.FragmentedBytes >> 20},{GC.CollectionCount(2)},{s.Machine.Hdd[0]?.OverlaySectors ?? 0},{GC.CollectionCount(0)},{GC.CollectionCount(1)},{GC.GetTotalAllocatedBytes() >> 20},{s.Machine.Cpu.JitCompiled},{(s.Machine.Hdd[0]?.JournalBytes ?? 0) >> 20},{s.Machine.Hdd[0]?.Epochs ?? 0},{saves},{ring.StatesLost}");
            if (live || (liveEvery > 0 && lines % liveEvery == 0)) { GC.Collect(); Console.WriteLine($"  live after a full collection: {GC.GetTotalMemory(true) >> 20} MB"); }
            if (p.WorkingSet64 >> 20 > cap) { Console.WriteLine($"CAP: working set past {cap} MB at frame {f}, stopped"); return 2; }
        }
        saving?.Wait();
        if (ring.Attached) { var d = ring.Capture(); Console.WriteLine($"capture at the end: {d.Frames} frames from {d.Start}, start state {(d.StartState?.Length ?? 0) >> 20} MB{(d.NoMovieWhy is { Length: > 0 } nm ? "; " + nm : "")}"); }
        Console.WriteLine($"done: {frames} frames in {sw.Elapsed.TotalSeconds:F0} s{(ring.StateError.Length > 0 ? "; " + ring.StateError : "")}");
        return 0;
    }
}
