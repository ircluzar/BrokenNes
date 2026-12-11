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
        (long peak, int stride, int kept, BugCaptureData d) Soak(long budget, int size = StateBytes, BugCaptureRing? given = null)
        {
            int taken = 0;
            var src = new BugCaptureSource("pc", () => new byte[size], "", () => 1, () => 2, p => p.FromArgb(new uint[4], 2, 2))
            {
                // a state of StateBytes, packed on a worker into the buffer the ring hands back when it fits (as the x86 PC does)
                BeginSaveState = reuse => { int n = ++taken; return () => { var b = reuse != null && reuse.Length >= size ? reuse : new byte[size]; b[0] = (byte)n; return new ArraySegment<byte>(b, 0, size); }; },
            };
            var ring = given ?? new BugCaptureRing { StateBudgetBytes = budget };
            ring.Attach(src, 44100, 60, true);
            long peak = 0;
            for (int f = 0; f < Frames; f++) { ring.Frame(PadButtons.None, PadButtons.None); if (f % 60 == 59) peak = Math.Max(peak, ring.StateBytesKept); }
            return (peak, ring.Stride, ring.StatesKept, ring.Capture());
        }

        var (peak, stride, kept, d) = Soak(Budget);
        Check("big states: the kept states stay inside the budget", peak <= Budget, $"peak {peak >> 20} MB of {StateBytes >> 20} MB states, budget {Budget >> 20} MB, {kept} kept, one every {stride} s");
        Check("big states: taken less often, not every second", stride > 1, $"stride {stride}");
        Check("big states: the capture still reaches back 30 s and starts from a state", d.Frames >= 30 * 60 && d.StartState != null && d.StartState.Length == StateBytes, $"{d.Frames} frames from {d.Start}");
        var (peak0, stride0, kept0, d0) = Soak(long.MaxValue);   // (31 or 32 kept: the last state may still be packing on its worker when counted)
        Check("NEGATIVE: without a budget the same run keeps every state (the bound can fail)", peak0 > Budget && kept0 >= 31, $"peak {peak0 >> 20} MB, {kept0} kept");
        Check("small states: one a second and 32 kept, as before", stride0 == 1 && d0.Frames >= 30 * 60 && d0.Frames <= 32 * 60, $"stride {stride0}, {d0.Frames} frames");

        // the default budget (2026-12-10): 1 GB for states up to 32 MB (every console as before), 384 MB for bigger ones (a PC with a big disk diff)
        if (Environment.GetEnvironmentVariable("BROKENNES_BUGRING_MB") is { Length: > 0 }) Console.WriteLine("SKIP  default budget checks: BROKENNES_BUGRING_MB is set");
        else
        {
            var rs = new BugCaptureRing(); var (ps, ss, ks, _) = Soak(0, 8 << 20, rs);
            Check("default, small states (8 MB): 1 GB budget, one a second, 32 kept", rs.StateBudgetBytes == BugCaptureRing.SmallStateBudget && ss == 1 && ks >= 31 && rs.StateBudgetFrom.StartsWith("default for states up to"), $"budget {rs.StateBudgetBytes >> 20} MB, stride {ss}, {ks} kept, peak {ps >> 20} MB; from: {rs.StateBudgetFrom}");
            var rb = new BugCaptureRing(); var (pb, sb, kb, db) = Soak(0, 40 << 20, rb);
            Check("default, big states (40 MB): 384 MB budget, kept states inside it, still 30 s back", rb.StateBudgetBytes == BugCaptureRing.BigStateBudget && pb <= BugCaptureRing.BigStateBudget && sb > 1 && db.Frames >= 30 * 60 && rb.StateBudgetFrom.StartsWith("default for states over"), $"budget {rb.StateBudgetBytes >> 20} MB, peak {pb >> 20} MB, {kb} kept, one every {sb} s, {db.Frames} frames; from: {rb.StateBudgetFrom}");
            Check("NEGATIVE: the old 1 GB default would have kept more than 384 MB of those states (the check can fail)", Soak(1L << 30, 40 << 20).peak > BugCaptureRing.BigStateBudget, "1 GB budget keeps more");
        }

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

        // the overlay's spill file (round 3): past its cap the written sectors live in a temporary file; the same writes on a twin that
        // never spills give the same reads, diffs (now and at journal moments), keys, whole disk, file snapshot (written while the disk
        // goes on changing) and loaded diff, byte for byte, and the memory held for sectors stays near the cap
        {
            long keepCap = DiskImage.SpillOverBytes;
            var rnd = new Random(23); var bas = new byte[48 << 20]; rnd.NextBytes(bas.AsSpan(0, 2 << 20));
            DiskImage.SpillOverBytes = 1 << 20; var sp = new DiskImage(bas, false);
            DiskImage.SpillOverBytes = 0; var ram = new DiskImage(bas, false);
            DiskImage.SpillOverBytes = 1 << 20;
            var sec = new byte[512 * 32]; var one = new byte[512]; long peakRam = 0;
            void Both(int n, int area)
            {
                for (int i = 0; i < n; i++)
                {
                    int lba = rnd.Next(0, area);
                    if (i % 7 == 0) { sp.ReadBase(lba, one); sp.Write(lba, 1, one); ram.Write(lba, 1, one); }   // back to the base
                    else { int c = rnd.Next(1, 33); rnd.NextBytes(sec.AsSpan(0, c * 512)); sp.Write(lba, c, sec.AsSpan(0, c * 512)); ram.Write(lba, c, sec.AsSpan(0, c * 512)); }
                    peakRam = Math.Max(peakRam, sp.OverlayRamBytes);
                }
            }
            byte[] D(DiskImage d) { var ms = new MemoryStream(); using (var w = new BinaryWriter(ms)) d.SaveDiff(w); return ms.ToArray(); }
            byte[]? DA(DiskImage d, long e) { var ms = new MemoryStream(); using var w = new BinaryWriter(ms); return d.SaveDiffAt(w, e) ? ms.ToArray() : null; }
            Both(3000, 90000);
            long es = sp.BeginEpoch(); ram.BeginEpoch(); byte[] dThen = D(ram);
            Both(2000, 90000);   // rewrites of spilled sectors while journaled
            bool readsSame = true; var a = new byte[512 * 64]; var b = new byte[512 * 64];
            for (int i = 0; i < 400 && readsSame; i++) { int lba = rnd.Next(0, 90000); sp.Read(lba, 64, a); ram.Read(lba, 64, b); readsSame = a.AsSpan().SequenceEqual(b); }
            byte[] dsp = D(sp), dram = D(ram); byte[]? atSp = DA(sp, es);
            Check("overlay spill: reads, diff, diff at a journal moment, key and whole disk equal the never-spilling twin's",
                readsSame && dsp.AsSpan().SequenceEqual(dram) && atSp != null && atSp.AsSpan().SequenceEqual(dThen) && sp.ContentKey() == ram.ContentKey() && sp.ToArray().AsSpan().SequenceEqual(ram.ToArray()),
                $"{sp.OverlaySectors} sectors written, {sp.SpilledSectors} in the file ({sp.SpillFileBytes >> 10} KB), {sp.OverlayRamBytes >> 10} KB in memory; twin {ram.OverlayRamBytes >> 10} KB");
            Check("overlay spill: the memory held for written sectors stays at its cap", peakRam <= DiskImage.SpillOverBytes && sp.SpilledSectors > 0, $"peak {peakRam >> 10} KB of a {DiskImage.SpillOverBytes >> 10} KB cap");
            Check("NEGATIVE: the twin holds them all in memory (the bound can fail)", ram.OverlayRamBytes > 4L * DiskImage.SpillOverBytes, $"{ram.OverlayRamBytes >> 10} KB");
            sp.KeepEpochs(0); ram.KeepEpochs(0);
            byte[] want = ram.ToArray();
            var wSp = sp.SnapshotToFile();
            Both(1500, 90000);   // slots must not be rewritten or reused under the pending snapshot
            string tmp = Path.Combine(Path.GetTempPath(), $"bugringmem_{Environment.ProcessId}_sp.img");
            wSp(tmp); byte[] got = File.ReadAllBytes(tmp); File.Delete(tmp);
            Check("overlay spill: a file snapshot is the disk at its moment while spilled sectors are rewritten", got.AsSpan().SequenceEqual(want), $"{got.Length >> 20} MB");
            Both(800, 90000);   // (writes after the snapshot reuse its waiting slots)
            var back = DiskImage.LoadDiff(new BinaryReader(new MemoryStream(D(sp))), new[] { bas });
            Check("overlay spill: its diff loads (spilling as it loads) to the same disk", back.ToArray().AsSpan().SequenceEqual(ram.ToArray()) && D(back).AsSpan().SequenceEqual(D(ram)) && back.SpilledSectors > 0,
                $"{back.OverlaySectors} sectors, {back.SpilledSectors} in its file");
            var ow = new MemoryStream(); using (var w = new BinaryWriter(ow, System.Text.Encoding.UTF8, true)) sp.WriteOverlay(w);
            var orr = new MemoryStream(); using (var w = new BinaryWriter(orr, System.Text.Encoding.UTF8, true)) ram.WriteOverlay(w);
            Check("overlay spill: the nano98 sector layer is the same bytes", ow.ToArray().AsSpan().SequenceEqual(orr.ToArray()), $"{ow.Length >> 10} KB");
            DiskImage.SpillOverBytes = keepCap;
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

            // round 3: a state's payload buffer bigger than KeepStateBuf goes with the save (a Windows 2000 state's ~290 MB was held for good)
            int keepBuf = PcSession.KeepStateBuf;
            PcSession.KeepStateBuf = int.MaxValue; pc.SaveState(); pc.BeginSaveState(null)(); long held = pc.StateBufBytes;
            PcSession.KeepStateBuf = 1 << 20; byte[] s1 = pc.SaveState(); var s2 = pc.BeginSaveState(null)(); long after = pc.StateBufBytes;
            PcSession.KeepStateBuf = keepBuf;
            Check("state buffer: a payload past the keep size is not held after the save", after == 0 && s1.Length > 0 && s2.Count > 0, $"{after >> 10} KB held (keep size 1 MB, states {s2.Count >> 10} KB)");
            Check("NEGATIVE: with a big keep size the same saves hold their buffers (the check can fail)", held > 1 << 20, $"{held >> 10} KB held");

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
        // a big hard disk image stays in its file (round 2: the 2 GB Windows 2000 image was a 2 GB array for as long as the machine ran):
        // the same disk, byte for byte, as the image read whole; its memory is the block cache; its file cannot be replaced while open
        {
            string dir = Path.Combine(Path.GetTempPath(), $"bugringmem_{Environment.ProcessId}_d"); Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "big.img"), save = Path.Combine(dir, "save.img");
            try
            {
                var rnd = new Random(21); var bytes = new byte[96 << 20];
                rnd.NextBytes(bytes.AsSpan(0, 6 << 20)); rnd.NextBytes(bytes.AsSpan(70 << 20, 3 << 20)); rnd.NextBytes(bytes.AsSpan(bytes.Length - 4096, 4096));
                bytes[510] = 0x55; bytes[511] = 0xaa; bytes[0x1c2] = 6; bytes[0x1c3] = 15; bytes[0x1c4] = 63;
                File.WriteAllBytes(path, bytes);
                long m0 = GC.GetTotalMemory(true);
                var onFile = DiskImage.OpenHdd(path);
                var big = onFile.Big;
                var buf = new byte[512 * 128]; var buf2 = new byte[512 * 128];
                for (long lba = 0; lba + 128 <= onFile.TotalSectors; lba += 128) onFile.Read(lba, 128, buf);   // the whole disk read once
                long held = GC.GetTotalMemory(true) - m0;
                Check("disk on its file: an image over 64 MB is not read into memory", big is { FileBacked: true } && held < 24 << 20 && big.CacheBytes <= 16 << 20,
                    $"{bytes.Length >> 20} MB image read end to end: {held >> 20} MB held ({(big?.CacheBytes ?? 0) >> 20} MB block cache, {big?.FileReads} blocks read)");
                Environment.SetEnvironmentVariable("X86_DISKRAM", "1");
                long m1 = GC.GetTotalMemory(true);
                var inRam = DiskImage.OpenHdd(path);
                long heldRam = GC.GetTotalMemory(true) - m1;
                Environment.SetEnvironmentVariable("X86_DISKRAM", null);
                Check("NEGATIVE: read whole (X86_DISKRAM=1) the same image is held in memory (the bound can fail)", inRam.Big == null && heldRam > 90 << 20, $"{heldRam >> 20} MB held");

                // the same writes on both: every read, the diff a state carries and the disk as a whole are the same bytes
                bool sameReads = true; var one = new byte[512];
                for (int i = 0; i < 3000; i++)
                {
                    long lba = rnd.Next(0, 3) == 0 ? rnd.Next(0, 4096) : rnd.NextInt64(0, onFile.TotalSectors - 128); int n = rnd.Next(1, 129);
                    if (i % 7 == 0) { inRam.ReadBase(lba, one); onFile.Write(lba, 1, one); inRam.Write(lba, 1, one); }   // back to the base: leaves the diff
                    else if (i % 3 == 0) { onFile.Read(lba, n, buf); inRam.Read(lba, n, buf2); sameReads &= buf.AsSpan(0, n * 512).SequenceEqual(buf2.AsSpan(0, n * 512)); }
                    else { rnd.NextBytes(buf.AsSpan(0, n * 512)); onFile.Write(lba, n, buf.AsSpan(0, n * 512)); inRam.Write(lba, n, buf.AsSpan(0, n * 512)); }
                }
                byte[] Diff(DiskImage d) { var ms = new MemoryStream(); using (var w = new BinaryWriter(ms)) d.SaveDiff(w); return ms.ToArray(); }
                byte[] diffFile = Diff(onFile), diffRam = Diff(inRam);
                Check("disk on its file: reads, the state's disk diff (base hash and sectors) and the whole disk equal the in-memory disk's",
                    sameReads && diffFile.AsSpan().SequenceEqual(diffRam) && onFile.OverlaySectors == inRam.OverlaySectors && onFile.ToArray().AsSpan().SequenceEqual(inRam.ToArray()),
                    $"{onFile.OverlaySectors} sectors written, diff {diffFile.Length >> 10} KB, base {onFile.BaseHash[..18]}...");
                rnd.NextBytes(one); inRam.Write(77, 1, one);
                Check("NEGATIVE: one more sector written on one of them and the diffs differ (the comparison can fail)", !Diff(inRam).AsSpan().SequenceEqual(diffFile), "differ");
                onFile.Write(77, 1, one);

                // states cross over: a diff saved on the file disk loads on the array base, and the other way round onto the file base (old states too: sha256 names)
                var onArray = DiskImage.LoadDiff(new BinaryReader(new MemoryStream(Diff(onFile))), new byte[]?[] { inRam.Base });
                var backOnFile = DiskImage.LoadDiff(new BinaryReader(new MemoryStream(Diff(inRam))), new byte[]?[] { null }, new[] { big });
                var legacy = new MemoryStream();
                using (var w = new BinaryWriter(legacy, System.Text.Encoding.UTF8, true))
                {   // a state from before p256: the disk named by the sha256 of the whole image
                    w.Write(false); w.Write((long)bytes.Length); w.Write("sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)));
                    w.Write(1); w.Write(9L); w.Write(1); w.Write(one);
                }
                legacy.Position = 0;
                var old = DiskImage.LoadDiff(new BinaryReader(legacy), new byte[]?[] { null }, new[] { big });
                old.Read(9, 1, buf);
                Check("disk on its file: disk diffs load across (file to array, array to file, an old sha256-named one)",
                    onArray.Big == null && onArray.ToArray().AsSpan().SequenceEqual(onFile.ToArray()) && ReferenceEquals(backOnFile.Big, big) && Diff(backOnFile).AsSpan().SequenceEqual(Diff(onFile))
                    && ReferenceEquals(old.Big, big) && buf.AsSpan(0, 512).SequenceEqual(one) && old.OverlaySectors == 1, "same disks");
                bool refused = false;
                try
                {   // (named by a hash no image here has)
                    var ms = new MemoryStream(); using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true)) { w.Write(false); w.Write((long)bytes.Length); w.Write("p256:" + new string('0', 64)); w.Write(0); }
                    ms.Position = 0; DiskImage.LoadDiff(new BinaryReader(ms), new byte[]?[] { null }, new[] { big });
                }
                catch (InvalidDataException) { refused = true; }
                Check("disk on its file: a diff made on another image of the same size is refused", refused, "InvalidDataException naming the image");

                // the save file of a big disk: read back 1 MB at a time onto the file base
                inRam.WriteFile(save);
                long a0 = GC.GetAllocatedBytesForCurrentThread();
                var loaded = new DiskImage(big!); bool took = loaded.SetContentFromFile(save);
                long alloc = GC.GetAllocatedBytesForCurrentThread() - a0 - (long)loaded.OverlaySectors * 600;
                Check("disk on its file: its save file comes back without a whole-disk array, the same disk", took && Diff(loaded).AsSpan().SequenceEqual(Diff(inRam)) && alloc < 8 << 20, $"{loaded.OverlaySectors} sectors, {alloc >> 10} KB allocated besides them");
                onFile.WriteFile(save);
                bool wholeSame = File.ReadAllBytes(save).AsSpan().SequenceEqual(inRam.ToArray());
                var snap = onFile.SnapshotToFile(); long a1 = GC.GetAllocatedBytesForCurrentThread(); snap(save); long snapAlloc = GC.GetAllocatedBytesForCurrentThread() - a1;
                Check("disk on its file: written out whole and by the periodic save, it is the in-memory disk's bytes", wholeSame && File.ReadAllBytes(save).AsSpan().SequenceEqual(inRam.ToArray()) && snapAlloc < 8 << 20, $"{new FileInfo(save).Length >> 20} MB, the periodic save allocated {snapAlloc >> 10} KB");

                // the session: the stand-in (DiskRef) gives the same game id and the same states as the image's bytes
                byte[] stub = DiskRef.ReadOrRef(path);
                var pcFile = new PcSession(stub, "big.img"); var pcRam = new PcSession(bytes, "big.img");
                var r1 = new Random(3); var r2 = new Random(3); var sec = new byte[512 * 16];
                void Run(PcSession pc, Random r, int frames) { for (int f = 0; f < frames; f++) { r.NextBytes(sec); pc.Machine.Hdd[0]!.Write(r.Next(0, 150000), 16, sec); pc.RunFrame(); } }
                Run(pcFile, r1, 40); Run(pcRam, r2, 40);
                byte[] stFile = pcFile.BeginSaveState(null)().ToArray(), stRam = pcRam.BeginSaveState(null)().ToArray();
                bool cross = true;
                try { pcRam.LoadState(stFile); pcFile.LoadState(stRam); } catch (Exception e) { cross = false; Console.WriteLine("  " + e.Message); }
                Check("disk on its file: the session by name (1 KB stand-in) has the game id and the states of the session on the image's bytes",
                    DiskRef.Is(stub) && stub.Length == 1024 && pcFile.GameId == pcRam.GameId && pcFile.BigDiskSave && stFile.AsSpan().SequenceEqual(stRam) && cross
                    && pcFile.BeginSaveState(null)().ToArray().AsSpan().SequenceEqual(pcRam.BeginSaveState(null)().ToArray()), $"id {pcFile.GameId[..12]}..., state {stFile.Length >> 10} KB");

                // the file while open: it cannot be written or replaced (the other program gets the error); closed, it can; a stale stand-in is refused
                bool locked = false, freed = false, closedSays = false, stale = false;
                try { using var wf = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); } catch (IOException) { locked = true; }
                try { File.Move(save, path, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { locked &= true; }
                locked &= File.Exists(save);
                pcFile.Dispose(); big!.Dispose();
                try { onFile.Read(5000, 1, buf); loaded.Read(100000, 8, buf); } catch (IOException e) { closedSays = e.Message.Contains(path); }
                try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1)); freed = true; } catch (IOException) { }
                try { new PcSession(stub, "big.img"); } catch (InvalidDataException e) { stale = e.Message.Contains("changed since"); }
                Check("disk on its file: open, the image cannot be written or replaced; closed, it can, a read says the file was closed, and a stand-in for the changed file is refused",
                    locked && freed && closedSays && stale, $"locked {locked}, freed {freed}, closed read says so {closedSays}, stale stand-in refused {stale}");
            }
            finally { GC.Collect(); GC.WaitForPendingFinalizers(); try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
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
        var s = new PcSession(DiskRef.ReadOrRef(hdd), Path.GetFileName(hdd), machine: opt("--machine") ?? PcMachinePreset.ClassicKey);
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
        if (DiskImage.Prof) Console.WriteLine(DiskImage.ProfReport() + $" GC pause {GC.GetTotalPauseDuration().TotalMilliseconds:F0} ms; gen0/1/2 {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}; spilled {s.Machine.Hdd[0]?.SpilledSectors ?? 0}");
        Console.WriteLine($"done: {frames} frames in {sw.Elapsed.TotalSeconds:F0} s{(ring.StateError.Length > 0 ? "; " + ring.StateError : "")}");
        return 0;
    }
}
