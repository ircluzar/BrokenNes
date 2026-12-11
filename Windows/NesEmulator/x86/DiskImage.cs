using System.Linq;
// A raw disk image (floppy or hard disk) for the x86 console's BIOS (INT 13h), IDE and floppy controller. Written for BrokenNes.

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace NesEmulator.X86;

/// <summary>
/// A sector image with a CHS geometry, copy-on-write: the BASE image is never written (it is shared, read-only, and named by its
/// SHA-256), every sector the machine writes lands in the OVERLAY. A savestate carries only the overlay plus the base's hash
/// (<see cref="SaveDiff"/>), so a state of a 1 GB Windows disk is the few MB that changed, and it reloads onto exactly the disk it saw.
/// A sector written back to its base content leaves the overlay (the diff stays minimal and canonical).
/// </summary>
public sealed class DiskImage
{
    public const int SectorSize = 512;
    /// <summary>The read-only base image (never modified by the machine).</summary>
    public readonly byte[] Base;
    /// <summary>The base of a disk larger than one array (nano98 large game drives); then <see cref="Base"/> is empty.</summary>
    public readonly DiskBigBase? Big;
    public readonly int Cylinders, Heads, Sectors;
    public readonly bool IsFloppy;
    /// <summary>Set by every write (the desktop's battery export clears it).</summary>
    public bool Dirty;
    private readonly Dictionary<long, byte[]> _overlay = new();
    public long Length => Big?.Length ?? Base.LongLength;
    public long TotalSectors => Length / SectorSize;
    private ReadOnlySpan<byte> BaseSector(long s) => Big != null ? Big.Sector(s) : Base.AsSpan((int)(s * SectorSize), SectorSize);
    /// <summary>Bytes of the base (emulation thread: a file-backed base through its block cache).</summary>
    private void BaseRead(long offset, Span<byte> dst) { if (Big != null) Big.Read(offset, dst); else Base.AsSpan((int)offset, dst.Length).CopyTo(dst); }
    /// <summary>Bytes of the base for a whole-disk pass (any thread; a file-backed base straight from its file).</summary>
    private void BaseReadDirect(long offset, Span<byte> dst) { if (Big != null) Big.ReadDirect(offset, dst); else Base.AsSpan((int)offset, dst.Length).CopyTo(dst); }

    /// <summary>A raw hard disk image file larger than this is not read into memory: its base stays in the file (<see cref="DiskBigBase.OpenFile"/>).
    /// Floppies, FreeDOS disks, nano98 seats and packages and N98D containers are below it or not raw files: unchanged.</summary>
    public const long FileBackedOver = 64L << 20;
    /// <summary>X86_DISKRAM=1: every disk image whole in memory, as before 2026-12-07 (A/B tests).</summary>
    public static bool FileBackedOff => Environment.GetEnvironmentVariable("X86_DISKRAM") == "1";
    /// <summary>True when <paramref name="path"/> is a raw image that <see cref="OpenHdd"/> keeps in its file.</summary>
    public static bool WantsFile(string path)
    {
        if (FileBackedOff) return false;
        try { var fi = new FileInfo(path); return fi.Exists && fi.Length > FileBackedOver && fi.Length % SectorSize == 0 && !IsSparse(path); }
        catch (IOException) { return false; } catch (UnauthorizedAccessException) { return false; }
    }
    /// <summary>A hard disk from an image file: in memory as before when it is small or an N98D container, else on its file (read on demand,
    /// the file open and shared for reading until <see cref="DiskBigBase.Dispose"/> or the base is collected).</summary>
    public static DiskImage OpenHdd(string path) => WantsFile(path) ? new DiskImage(DiskBigBase.OpenFile(path)) : new DiskImage(ReadImageFile(path), false);
    /// <summary>The number of sectors that differ from the base.</summary>
    public int OverlaySectors => _overlay.Count + _spilled.Count;

    // ================= the overlay's spill file (2026-12-10, RAM round 3) =================
    // A Windows 2000 install writes 600 MB to 1.9 GB of sectors: all of them were 512-byte arrays in memory. Past SpillOverBytes of written
    // sectors in memory, the oldest-written half moves to a temporary file (deleted when the disk is collected or the process ends) and is
    // read from there; the disk's content, its diff, its states and its hashes are byte-for-byte what they were (only where the bytes live changes).
    // A slot of the file is rewritten in place when no file snapshot is being written; while one is, freed slots wait (the snapshot reads them).
    /// <summary>Written sectors kept in memory before the overlay spills to its file (bytes; X86_OVERLAY_RAM_MB overrides, 0 = never spill).</summary>
    public static long SpillOverBytes = Environment.GetEnvironmentVariable("X86_OVERLAY_RAM_MB") is { Length: > 0 } mb && long.TryParse(mb, out long m) ? m << 20 : 256L << 20;
    private readonly long _spillCap = SpillOverBytes;           // (taken when the disk is made)
    private readonly Dictionary<long, long> _spilled = new();   // sector -> slot of the spill file
    // The file is mapped into memory in segments of SegSlots slots (each its own temporary file, deleted when its handles are collected or the
    // process ends): a sector read from it is a copy, not a call to the system. (2026-12-10 spillprof: one ReadFile a sector cost ~85 us on an
    // i3 fleet PC; a Win2k soak made 274k of them on the emulation thread and 967k in its disk saves: the 6-7% the spill cost.)
    private const int SegShift = 17, SegSlots = 1 << SegShift;  // 64 MB a segment
    private sealed class SpillSeg
    {
        public readonly System.IO.MemoryMappedFiles.MemoryMappedFile Map;
        public readonly System.IO.MemoryMappedFiles.MemoryMappedViewAccessor View;
        public SpillSeg(string path)
        {
            var fs = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1, FileOptions.DeleteOnClose);
            fs.SetLength((long)SegSlots * SectorSize);
            Map = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(fs, null, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.ReadWrite,
                HandleInheritability.None, false);
            View = Map.CreateViewAccessor(0, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.ReadWrite);
        }
    }
    private SpillSeg[] _segs = Array.Empty<SpillSeg>();         // (replaced, never changed, when it grows: a snapshot's copy stays whole)
    private string? _spillPath;
    private static void SegRead(SpillSeg[] segs, long slot, Span<byte> dst) =>
        segs[slot >> SegShift].View.SafeMemoryMappedViewHandle.ReadSpan((ulong)(segs[slot >> SegShift].View.PointerOffset + (slot & (SegSlots - 1)) * SectorSize), dst[..SectorSize]);
    private void SlotWrite(long slot, ReadOnlySpan<byte> src)
    {
        while (slot >> SegShift >= _segs.Length)
        {
            var g = new SpillSeg($"{_spillPath}.{_segs.Length}");
            var n = new SpillSeg[_segs.Length + 1]; _segs.CopyTo(n, 0); n[^1] = g; _segs = n;
        }
        var v = _segs[slot >> SegShift].View;
        v.SafeMemoryMappedViewHandle.WriteSpan((ulong)(v.PointerOffset + (slot & (SegSlots - 1)) * SectorSize), src[..SectorSize]);
    }
    private long _spillSlots;                                   // slots the file has
    private readonly Stack<long> _freeSlots = new();
    private readonly List<long> _waitSlots = new();             // freed while a snapshot was being written
    /// <summary>Sectors now in the spill file.</summary>
    public int SpilledSectors => _spilled.Count;
    /// <summary>Bytes of the spill file (its slots, used or free).</summary>
    public long SpillFileBytes => _spillSlots * SectorSize;
    /// <summary>Bytes of written sectors held in memory.</summary>
    public long OverlayRamBytes => (long)_overlay.Count * SectorSize;

    // (diagnostic, X86_SPILL_PROF=1: calls and Stopwatch ticks of the spill paths; [0] slot reads, [1] spill-outs, [2] snapshot slot reads, [3] SaveDiff, [4] SaveDiffAt)
    public static readonly bool Prof = Environment.GetEnvironmentVariable("X86_SPILL_PROF") == "1";
    public static readonly long[] ProfCalls = new long[5], ProfTicks = new long[5];
    private static void P(int i, long t0) { System.Threading.Interlocked.Increment(ref ProfCalls[i]); System.Threading.Interlocked.Add(ref ProfTicks[i], System.Diagnostics.Stopwatch.GetTimestamp() - t0); }
    public static string ProfReport()
    {
        string[] n = { "slot reads", "spill-outs", "snapshot slot reads", "SaveDiff", "SaveDiffAt" }; var sb = new System.Text.StringBuilder("spillprof:");
        for (int i = 0; i < n.Length; i++) sb.Append($" {n[i]} {ProfCalls[i]} calls {ProfTicks[i] * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F0} ms;");
        return sb.ToString();
    }
    private void ReadSlot(long slot, Span<byte> dst)
    {
        if (!Prof) { SegRead(_segs, slot, dst); return; }
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); SegRead(_segs, slot, dst); P(0, t0);
    }
    private byte[] SlotArray(long slot) { var a = new byte[SectorSize]; ReadSlot(slot, a); return a; }
    private void FreeSlot(long slot) { if (System.Threading.Volatile.Read(ref _snapshots) > 0) _waitSlots.Add(slot); else _freeSlots.Push(slot); }

    /// <summary>The written sector's bytes (in memory or in the spill file); false when the sector is the base's.</summary>
    private bool TryCopySector(long s, Span<byte> dst)
    {
        if (_overlay.TryGetValue(s, out var a)) { a.CopyTo(dst); return true; }
        if (_spilled.TryGetValue(s, out long slot)) { ReadSlot(slot, dst); return true; }
        return false;
    }
    /// <summary>The written sector as an array (an in-memory one is the overlay's own: do not change it).</summary>
    private byte[] SectorArray(long s) => _overlay.TryGetValue(s, out var a) ? a : SlotArray(_spilled[s]);
    private bool HasSector(long s) => _overlay.ContainsKey(s) || _spilled.ContainsKey(s);
    /// <summary>Every written sector, sorted.</summary>
    private long[] SortedKeys()
    {
        var k = new long[_overlay.Count + _spilled.Count];
        _overlay.Keys.CopyTo(k, 0); _spilled.Keys.CopyTo(k, _overlay.Count);
        Array.Sort(k); return k;
    }

    /// <summary>Sets a written sector to this array (taken by reference), then spills when memory holds too many.</summary>
    private void PutArray(long s, byte[] d)
    {
        if (_spilled.Remove(s, out long slot)) FreeSlot(slot);
        _overlay[s] = d;
        MaybeSpill();
    }

    /// <summary>Forgets every written sector (the file's slots become free).</summary>
    private void ClearOverlay()
    {
        _overlay.Clear();
        foreach (long slot in _spilled.Values) FreeSlot(slot);
        _spilled.Clear();
    }

    private void MaybeSpill()
    {
        long cap = _spillCap;
        if (cap <= 0 || (long)_overlay.Count * SectorSize <= cap) return;
        long p0 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_spillPath == null)
        {
            string dir = Environment.GetEnvironmentVariable("X86_OVERLAY_DIR") is { Length: > 0 } od ? od : Path.Combine(Path.GetTempPath(), "brokennes-overlay");
            Directory.CreateDirectory(dir);
            _spillPath = Path.Combine(dir, $"ov_{Environment.ProcessId}_{Guid.NewGuid():N}.bin");
        }
        if (System.Threading.Volatile.Read(ref _snapshots) == 0 && _waitSlots.Count > 0) { foreach (long w in _waitSlots) _freeSlots.Push(w); _waitSlots.Clear(); }
        // the oldest-written half (a Dictionary that only grows enumerates in insertion order; after removals, near enough), written in runs
        int move = _overlay.Count - (int)(cap / SectorSize / 2);
        var go = new List<long>(move);
        foreach (long s in _overlay.Keys) { if (go.Count == move) break; go.Add(s); }
        foreach (long s in go)
        {
            long slot = _freeSlots.Count > 0 ? _freeSlots.Pop() : _spillSlots++;
            SlotWrite(slot, _overlay[s]);
            _spilled[s] = slot;
            _overlay.Remove(s);
        }
        _overlay.TrimExcess();
        if (Prof) P(1, p0);
    }

    /// <param name="data">The base image: kept by reference and never written (callers that change their array afterwards must pass a copy).</param>
    public DiskImage(byte[] data, bool floppy)
    {
        Base = data; IsFloppy = floppy;
        Register(data);
        if (floppy)
        {
            (Cylinders, Heads, Sectors) = data.Length switch
            {
                368640 => (40, 2, 9), 737280 => (80, 2, 9), 1228800 => (80, 2, 15), 2949120 => (80, 2, 36), _ => (80, 2, 18),
            };
            return;
        }
        // a hard disk: the geometry its first partition's end CHS says (what the partitioning tool used), else 16 x 63
        int heads = 16, spt = 63;
        if (data.Length >= 512 && data[510] == 0x55 && data[511] == 0xaa && data[0x1c2] != 0)
        {
            int eh = data[0x1c3], es = data[0x1c4] & 0x3f;
            if (es > 0 && eh > 0) { heads = eh + 1; spt = es; }
        }
        Heads = heads; Sectors = spt;
        Cylinders = (int)Math.Min(1024, Math.Max(1, data.Length / 512 / (heads * spt)));
    }

    /// <summary>A hard disk on a big (chunked) base: the same copy-on-write disk, for sizes past one array.</summary>
    public DiskImage(DiskBigBase big)
    {
        Base = Array.Empty<byte>(); Big = big; IsFloppy = false;
        DiskBigBase.Register(big);
        var mbr = big.Sector(0);
        int heads = 16, spt = 63;
        if (mbr[510] == 0x55 && mbr[511] == 0xaa && mbr[0x1c2] != 0)
        {
            int eh = mbr[0x1c3], es = mbr[0x1c4] & 0x3f;
            if (es > 0 && eh > 0) { heads = eh + 1; spt = es; }
        }
        Heads = heads; Sectors = spt;
        Cylinders = (int)Math.Min(1024, Math.Max(1, big.Length / 512 / (heads * spt)));
    }

    /// <summary>A disk on <paramref name="baseImage"/> whose content is <paramref name="full"/> (same length): the overlay is their difference.</summary>
    public static DiskImage FromFull(byte[]? baseImage, byte[] full, bool floppy)
    {
        if (baseImage == null || ReferenceEquals(baseImage, full) || baseImage.Length != full.Length) return new DiskImage(full, floppy);
        var d = new DiskImage(baseImage, floppy);
        d.SetContent(full);
        d.Dirty = false;
        return d;
    }

    /// <summary>Called on every read (nano98's warm-boot check: which D: sectors Windows read before the game drive went in).</summary>
    public Action<long, int>? ReadHook;

    public bool Read(long lba, int count, Span<byte> dst)
    {
        if (lba < 0 || count < 0 || lba + count > TotalSectors) return false;
        ReadHook?.Invoke(lba, count);
        if (_overlay.Count == 0 && _spilled.Count == 0) { BaseRead(lba * SectorSize, dst[..(count * SectorSize)]); return true; }
        for (int i = 0; i < count;)
        {
            if (TryCopySector(lba + i, dst.Slice(i * SectorSize, SectorSize))) { i++; continue; }
            int j = i + 1;   // a run of sectors the machine never changed: one read of the base
            while (j < count && !HasSector(lba + j)) j++;
            BaseRead((lba + i) * SectorSize, dst.Slice(i * SectorSize, (j - i) * SectorSize));
            i = j;
        }
        return true;
    }

    /// <summary>The whole disk as the machine sees it into a raw image file, without one big array (any size; zero areas of a big base are not written).</summary>
    public void WriteFile(string path)
    {
        using var f = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        f.SetLength(Length);
        if (Big is { FileBacked: true })
        {
            var buf = new byte[1 << 20];
            for (long off = 0; off < Length; off += buf.Length) { int n = (int)Math.Min(buf.Length, Length - off); Big.ReadDirect(off, buf.AsSpan(0, n)); f.Write(buf, 0, n); }
        }
        else if (Big != null)
            for (int i = 0; i < Big.ChunkCount; i++) { if (Big.ChunkAt(i) is { } c) { f.Position = (long)i * DiskBigBase.ChunkBytes; f.Write(c); } }
        else f.Write(Base);
        var one = new byte[SectorSize];
        foreach (long s in SortedKeys()) { TryCopySector(s, one); f.Position = s * SectorSize; f.Write(one); }
    }

    /// <summary>One sector of the base (what the disk held before any write).</summary>
    public void ReadBase(long s, Span<byte> dst) => BaseSector(s).CopyTo(dst);

    public bool Write(long lba, int count, ReadOnlySpan<byte> src)
    {
        if (lba < 0 || count < 0 || lba + count > TotalSectors) return false;
        for (int i = 0; i < count; i++) PutSector(lba + i, src.Slice(i * SectorSize, SectorSize));
        Dirty = true;
        return true;
    }

    private void PutSector(long s, ReadOnlySpan<byte> data)
    {
        bool has = _overlay.TryGetValue(s, out var sec);
        long slot = -1; bool spilled = !has && _spilled.TryGetValue(s, out slot);
        if (_epochs.Count > 0)
        {   // journaled: the sector as it was goes to the journal, and its array is never changed in place
            if (spilled) { sec = SlotArray(slot); if (data.SequenceEqual(sec)) return; }
            else if (has ? data.SequenceEqual(sec) : data.SequenceEqual(BaseSector(s))) return;
            Journal(s, sec); has = false;
        }
        if (data.SequenceEqual(BaseSector(s))) { _overlay.Remove(s); if (spilled) { _spilled.Remove(s); FreeSlot(slot); } return; }
        if (spilled)
        {   // a sector in the spill file comes back to memory when rewritten (its slot is freed): the sectors Windows keeps rewriting (the
            // pagefile, the registry) stay in memory, and the file holds the ones written once (a slot rewritten in place cost a syscall a write)
            PutArray(s, data[..SectorSize].ToArray()); return;
        }
        // (while a file snapshot is being written, a sector's array is replaced, never changed: the snapshot holds the old one)
        if (!has || System.Threading.Volatile.Read(ref _snapshots) > 0) { sec = new byte[SectorSize]; data.CopyTo(sec); PutArray(s, sec); return; }
        data.CopyTo(sec);
    }

    // ================= the journal: the disk as it was at an earlier moment =================
    // The bug capture keeps a state a second for 30 s. A state with the whole disk diff in it (600 MB to 1.9 GB on a Windows 2000 disk) made
    // 32 of them 20-30 GB; its states now leave the disks out (PcMachine.SaveStateLean) and name a moment of this journal instead: from
    // BeginEpoch on, the first change of a sector keeps what it held (its array, or that it was the base's), so the diff as it was at
    // that moment can be written later (SaveDiffAt: the same bytes SaveDiff wrote then). It costs the sectors REwritten since the oldest
    // moment kept (new sectors cost a table entry), with a cap: past JournalCap the oldest moments are dropped (SaveDiffAt says so).

    private static long _epochSeq;
    private readonly List<(long id, Dictionary<long, byte[]?> prev)> _epochs = new();
    private long _journalBytes;
    /// <summary>The most the journal keeps of rewritten sectors (bytes); past it the oldest moments go.</summary>
    public static long JournalCap = 256L << 20;
    public long JournalBytes => _journalBytes;
    public int Epochs => _epochs.Count;

    /// <summary>Names this moment (an id unique in the process): <see cref="SaveDiffAt"/> can write the disk's diff as it is now, until the moment is dropped.</summary>
    public long BeginEpoch()
    {
        long id = System.Threading.Interlocked.Increment(ref _epochSeq);
        _epochs.Add((id, new Dictionary<long, byte[]?>()));
        return id;
    }

    /// <summary>Keeps the newest <paramref name="n"/> moments (0: the journal stops).</summary>
    public void KeepEpochs(int n) { while (_epochs.Count > Math.Max(0, n)) DropOldestEpoch(); }

    private void DropOldestEpoch()
    {
        foreach (var v in _epochs[0].prev.Values) if (v != null) _journalBytes -= SectorSize;
        _epochs.RemoveAt(0);
    }

    private void Journal(long s, byte[]? old)
    {
        var cur = _epochs[^1].prev;
        if (!cur.TryAdd(s, old)) return;
        if (old != null) _journalBytes += SectorSize;
        while (_journalBytes > JournalCap && _epochs.Count > 0) DropOldestEpoch();
    }

    /// <summary><see cref="SaveDiff"/> as it would have written at <see cref="BeginEpoch"/>'s moment <paramref name="epoch"/> (the same bytes).
    /// False, nothing written, when that moment is no longer kept (dropped, past the cap, or the disk's content was replaced since).</summary>
    public bool SaveDiffAt(BinaryWriter w, long epoch)
    {
        if (!Prof) return SaveDiffAtCore(w, epoch);
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); bool r = SaveDiffAtCore(w, epoch); P(4, t0); return r;
    }
    private bool SaveDiffAtCore(BinaryWriter w, long epoch)
    {
        int at = _epochs.FindIndex(e => e.id == epoch);
        if (at < 0) return false;
        // what every sector changed since then held at that moment: its oldest journal entry from that moment on
        var then = new Dictionary<long, byte[]?>();
        for (int i = at; i < _epochs.Count; i++) foreach (var (s, old) in _epochs[i].prev) then.TryAdd(s, old);
        var keys = new List<long>(_overlay.Count + _spilled.Count + then.Count);
        foreach (long s in _overlay.Keys) if (!then.ContainsKey(s)) keys.Add(s);
        foreach (long s in _spilled.Keys) if (!then.ContainsKey(s)) keys.Add(s);
        foreach (var (s, old) in then) if (old != null) keys.Add(s);
        keys.Sort();
        int count = keys.Count;
        w.Write(IsFloppy); w.Write(Length); w.Write(Big != null ? Big.Hash : BaseHash);
        int runs = 0;
        for (int i = 0; i < count; i++) if (i == 0 || keys[i] != keys[i - 1] + 1) runs++;
        w.Write(runs);
        for (int i = 0; i < count;)
        {
            int j = i + 1;
            while (j < count && keys[j] == keys[j - 1] + 1) j++;
            w.Write(keys[i]); w.Write(j - i);
            for (int k = i; k < j; k++) w.Write(then.TryGetValue(keys[k], out var o) ? o! : SectorArray(keys[k]));
            i = j;
        }
        return true;
    }

    private int _snapshots;   // file snapshots not yet written

    /// <summary>
    /// The disk as it is now into a raw image file, written later (on another thread) without any whole-disk array: only the list of the
    /// written sectors is taken here (16 bytes a sector; their arrays are shared, and writes that come while the file is being written
    /// replace them instead of changing them), the file is the base and those sectors, 1 MB at a time. The desktop's periodic save of a
    /// 2 GB Windows disk was three whole-disk arrays (the last save, the new one, the copies of the written sectors): 4-6 GB.
    /// The returned function must be run once.
    /// </summary>
    public Action<string> SnapshotToFile()
    {
        // (a spilled sector is taken as its slot: while the snapshot is pending, slots are neither rewritten nor reused)
        var secs = new (long s, byte[]? d, long slot)[_overlay.Count + _spilled.Count]; int n = 0;
        foreach (var (s, sec) in _overlay) secs[n++] = (s, sec, -1);
        foreach (var (s, slot) in _spilled) secs[n++] = (s, null, slot);
        var segs = _segs;
        System.Threading.Interlocked.Increment(ref _snapshots);
        return path =>
        {
            try
            {
                Array.Sort(secs, (a, b) => a.s.CompareTo(b.s));
                using var f = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
                var buf = new byte[1 << 20]; int k = 0; long total = Length;
                for (long off = 0; off < total; off += buf.Length)
                {
                    int len = (int)Math.Min(buf.Length, total - off);
                    BaseReadDirect(off, buf.AsSpan(0, len));
                    long end = (off + len) / SectorSize;
                    for (; k < secs.Length && secs[k].s < end; k++)
                    {
                        var at = buf.AsSpan((int)(secs[k].s * SectorSize - off), SectorSize);
                        if (secs[k].d is { } d) d.CopyTo(at);
                        else { long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); SegRead(segs, secs[k].slot, at); if (Prof) P(2, t0); }
                    }
                    f.Write(buf, 0, len);
                }
            }
            finally { System.Threading.Interlocked.Decrement(ref _snapshots); }
        };
    }

    /// <summary>The whole disk as the machine sees it (a new array).</summary>
    /// <summary>A key for the disk's content relative to its base: the base length + a hash of the changed sectors (nano98 resume snapshots).</summary>
    public string ContentKey()
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        h.AppendData(BitConverter.GetBytes(Length));
        foreach (var s in SortedKeys()) { h.AppendData(BitConverter.GetBytes(s)); h.AppendData(SectorArray(s)); }
        return Convert.ToHexString(h.GetHashAndReset());
    }

    /// <summary>The changed sectors as (sector, 512 bytes) records, sorted (nano98's saves layer).</summary>
    public void WriteOverlay(BinaryWriter w)
    {
        w.Write(OverlaySectors);
        foreach (var s in SortedKeys()) { w.Write(s); w.Write(SectorArray(s)); }
    }
    /// <summary>Replaces the changed sectors with the ones <see cref="WriteOverlay"/> wrote.</summary>
    public void ReadOverlay(BinaryReader r)
    {
        ClearOverlay(); KeepEpochs(0);
        for (int n = r.ReadInt32(); n > 0; n--) { long s = r.ReadInt64(); var d = r.ReadBytes(SectorSize); if (s >= 0 && s < TotalSectors) PutArray(s, d); }
        Dirty = false;
    }

    public byte[] ToArray()
    {
        var a = Big != null ? Big.ToArray() : (byte[])Base.Clone();
        foreach (var (s, sec) in _overlay) sec.CopyTo(a, s * SectorSize);
        foreach (var (s, slot) in _spilled) ReadSlot(slot, a.AsSpan((int)(s * SectorSize), SectorSize));
        return a;
    }

    /// <summary>The disk as it is now, built later (on another thread): only the written sectors are copied here (cheap), the whole image is built when the function runs.</summary>
    public Func<byte[]> Snapshot()
    {
        if (Length > Array.MaxLength) throw new NotSupportedException("a disk larger than 2 GB has no single-array form: read it by sectors");
        var secs = new List<(long s, byte[] d)>(_overlay.Count);
        foreach (var (s, sec) in _overlay) secs.Add((s, (byte[])sec.Clone()));
        foreach (var (s, slot) in _spilled) secs.Add((s, SlotArray(slot)));
        var b = Base; var big = Big;
        return () => { var a = big != null ? big.ToArray() : (byte[])b.Clone(); foreach (var (s, sec) in secs) sec.CopyTo(a, s * SectorSize); return a; };
    }

    /// <summary>Makes the disk read as <paramref name="full"/> (same length as the base): the overlay becomes their difference.</summary>
    public void SetContent(byte[] full)
    {
        if (full.LongLength != Length) throw new ArgumentException($"a disk content of {full.Length} bytes on a {Length}-byte base");
        ClearOverlay(); KeepEpochs(0);
        var buf = new byte[1 << 20];
        for (long off = 0; off < Length; off += buf.Length)
        {
            int n = (int)Math.Min(buf.Length, Length - off);
            BaseReadDirect(off, buf.AsSpan(0, n));
            SetBlock(off, buf.AsSpan(0, n), full.AsSpan((int)off, n));
        }
        Dirty = true;
    }

    // the sectors of one block that differ from the base go to the overlay
    private void SetBlock(long off, ReadOnlySpan<byte> bas, ReadOnlySpan<byte> full)
    {
        if (bas.SequenceEqual(full)) return;
        for (int i = 0; i < full.Length; i += SectorSize)
        {
            var f = full.Slice(i, SectorSize);
            if (!f.SequenceEqual(bas.Slice(i, SectorSize))) PutArray((off + i) / SectorSize, f.ToArray());
        }
    }

    /// <summary><see cref="SetContent"/> from a raw image file of the base's length, 1 MB at a time (a big disk's save file: never a whole-disk
    /// array). False, the disk unchanged, when the file is another length.</summary>
    public bool SetContentFromFile(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        if (f.Length != Length) return false;
        // (the old sectors are set aside, their slots kept, until the new content is in: a failed read puts them back)
        var keep = _overlay.ToArray(); var keepSpilled = _spilled.ToArray();
        _overlay.Clear(); _spilled.Clear();
        try
        {
            var buf = new byte[1 << 20]; var fb = new byte[1 << 20];
            for (long off = 0; off < Length; off += buf.Length)
            {
                int n = (int)Math.Min(buf.Length, Length - off);
                BaseReadDirect(off, buf.AsSpan(0, n));
                f.ReadExactly(fb, 0, n);
                SetBlock(off, buf.AsSpan(0, n), fb.AsSpan(0, n));
            }
        }
        catch { ClearOverlay(); foreach (var (k, v) in keep) _overlay[k] = v; foreach (var (k, v) in keepSpilled) _spilled[k] = v; throw; }
        foreach (var (_, slot) in keepSpilled) FreeSlot(slot);
        KeepEpochs(0);
        Dirty = true;
        return true;
    }

    /// <summary><see cref="FromFull(byte[], byte[], bool)"/> on the base of the disk now in the drive, whatever its kind (an array, chunks, a file).</summary>
    public static DiskImage FromFull(DiskImage? old, byte[] full, bool floppy)
    {
        if (old?.Big != null && old.Length == full.LongLength) { var d = new DiskImage(old.Big); d.SetContent(full); d.Dirty = false; return d; }
        return FromFull(old?.Base, full, floppy);
    }

    // ================= base identity =================

    private static readonly object _lock = new();
    private static readonly List<WeakReference<byte[]>> _known = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], Task<string>> _hashes = new();

    /// <summary>Finds a base image by hash when no disk in the machine has it (the desktop / tools may point it at a folder of images).</summary>
    public static Func<string, long, byte[]?>? BaseResolver;

    /// <summary>The base's identity: "p256:HEX" = SHA-256 over the SHA-256s of its 16 MB pieces, hashed in parallel (a 1 GB image: ~0.5 s on 12
    /// threads; the plain SHA-256 of it took ~4.5 s on this i7-8700 without SHA instructions, and a state load waited for both disks, ~10 s).
    /// Hashed once per base array, when a state first needs it (the old whole-image hash from the moment the disk is made, as before). States saved before carry "sha256:HEX"
    /// (the whole image): <see cref="FindBase"/> still matches those, computing that hash only when one is asked for.</summary>
    public string BaseHash => Big?.Hash ?? HashOf(Base);

    private const int HashPiece = 16 << 20;
    private static Task<string> HashTask(byte[] image)
    {
        lock (_lock) return _hashes.GetValue(image, a => Task.Run(() => { string h = PieceHash(a); WriteSidecar(a, h); return h; }));
    }

    // ---- cached base identity (nano98, 2026-11-21): IMAGE.p256 next to a disk file, so a cold state load skips hashing GBs ----
    // The sidecar holds the file's size, last-write time (UTC ticks), a sampled check (SHA-256 over 64 spread 4 KB pieces + the first and last
    // 64 KB of the bytes actually read) and the p256. It is trusted only when all three match the image just read; any mismatch -> the normal
    // full p256 (when a state first needs it), which then rewrites the sidecar. Unwritable folders just mean no cache.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], string> _sidecarPath = new();
    private const string SidecarMagic = "brokennes-p256-cache v1";

    /// <summary>Reads a disk image file; a valid IMAGE.p256 sidecar seeds its base hash (no hashing at state load), else the sidecar is written once the hash is made.</summary>
    public static byte[] ReadImageFile(string path)
    {
        if (IsSparse(path)) return ReadSparse(path);
        var fi = new FileInfo(path);
        long size = fi.Length, ticks = fi.LastWriteTimeUtc.Ticks;
        byte[] image = File.ReadAllBytes(path);
        if (image.Length < 4 << 20 || Environment.GetEnvironmentVariable("X86_NOHASHCACHE") == "1") return image;
        string side = path + ".p256";
        lock (_lock) _sidecarPath.AddOrUpdate(image, side);
        try
        {
            if (File.Exists(side))
            {
                var l = File.ReadAllLines(side);
                if (l.Length >= 5 && l[0] == SidecarMagic && l[1] == size.ToString() && l[2] == ticks.ToString() && image.LongLength == size
                    && l[3] == SampleHash(image) && l[4].StartsWith("p256:", StringComparison.Ordinal)
                    && new FileInfo(path) is var fi2 && fi2.Length == size && fi2.LastWriteTimeUtc.Ticks == ticks)
                {
                    lock (_lock) { _hashes.AddOrUpdate(image, Task.FromResult(l[4])); _sidecarPath.Remove(image); }
                    if (Environment.GetEnvironmentVariable("X86_HASHCACHE_LOG") == "1") Console.WriteLine($"diskimage: base hash from {side}");
                }
            }
        }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
        return image;
    }

    // ---- N98D sparse container (tools/nano98/pkg/sparse.py): only the non-zero sectors, deflated; the guest sees the whole disk ----
    /// <summary>True when the file is an N98D container (magic "N98D").</summary>
    public static bool IsSparse(string path)
    {
        try { using var f = File.OpenRead(path); Span<byte> m = stackalloc byte[4]; return f.Read(m) == 4 && m.SequenceEqual("N98D"u8); }
        catch (IOException) { return false; } catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>The disk an N98D holds, expanded (zero-filled between its chunks). Its identity hash comes from the header (written by sparse.py
    /// from the raw image) unless X86_N98D_VERIFY=1, which re-hashes and refuses a mismatch.</summary>
    public static byte[] ReadSparse(string path) { using var f = File.OpenRead(path); return ReadSparse(f, path); }
    public static byte[] ReadSparse(Stream s, string name)
    {
        using var r = new BinaryReader(s, System.Text.Encoding.ASCII, true);
        if (r.ReadUInt32() != 0x4438394E) throw new InvalidDataException($"{name}: not an N98D disk");
        if (r.ReadInt32() != 1) throw new InvalidDataException($"{name}: N98D version this build does not know");
        long len = r.ReadInt64();
        if (len <= 0 || len % SectorSize != 0 || len > int.MaxValue) throw new InvalidDataException($"{name}: bad N98D length {len}");
        string hash = System.Text.Encoding.ASCII.GetString(r.ReadBytes(r.ReadByte()));
        var img = new byte[len];
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            long first = r.ReadInt64(); int count = r.ReadInt32(), clen = r.ReadInt32();
            if (first < 0 || count <= 0 || (first + count) * SectorSize > len || clen < 0) throw new InvalidDataException($"{name}: N98D chunk outside its disk");
            using var z = new System.IO.Compression.ZLibStream(new MemoryStream(r.ReadBytes(clen)), System.IO.Compression.CompressionMode.Decompress);
            var dst = img.AsSpan(checked((int)(first * SectorSize)), count * SectorSize);
            while (dst.Length > 0) { int got = z.Read(dst); if (got <= 0) throw new InvalidDataException($"{name}: N98D chunk truncated"); dst = dst[got..]; }
        }
        if (Environment.GetEnvironmentVariable("X86_N98D_VERIFY") == "1" && PieceHash(img) != hash) throw new InvalidDataException($"{name}: N98D content does not match its hash {hash}");
        if (hash.StartsWith("p256:", StringComparison.Ordinal)) lock (_lock) _hashes.AddOrUpdate(img, Task.FromResult(hash));
        return img;
    }

    /// <summary>An N98D disk of any size into a chunked base (nano98 large game drives); zero runs stay unallocated.</summary>
    public static DiskBigBase ReadSparseBig(Stream s, string name)
    {
        using var r = new BinaryReader(s, System.Text.Encoding.ASCII, true);
        if (r.ReadUInt32() != 0x4438394E) throw new InvalidDataException($"{name}: not an N98D disk");
        if (r.ReadInt32() != 1) throw new InvalidDataException($"{name}: N98D version this build does not know");
        long len = r.ReadInt64();
        if (len <= 0 || len % SectorSize != 0) throw new InvalidDataException($"{name}: bad N98D length {len}");
        string hash = System.Text.Encoding.ASCII.GetString(r.ReadBytes(r.ReadByte()));
        var big = new DiskBigBase(len); var buf = new byte[1 << 20];
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            long first = r.ReadInt64(); int count = r.ReadInt32(), clen = r.ReadInt32();
            if (first < 0 || count <= 0 || (first + count) * SectorSize > len || clen < 0) throw new InvalidDataException($"{name}: N98D chunk outside its disk");
            using var z = new System.IO.Compression.ZLibStream(new MemoryStream(r.ReadBytes(clen)), System.IO.Compression.CompressionMode.Decompress);
            long off = first * SectorSize, left = (long)count * SectorSize;
            while (left > 0)
            {
                int want = (int)Math.Min(buf.Length, left), got = 0;
                while (got < want) { int g = z.Read(buf, got, want - got); if (g <= 0) throw new InvalidDataException($"{name}: N98D chunk truncated"); got += g; }
                big.Fill(off, buf.AsSpan(0, want)); off += want; left -= want;
            }
        }
        if (hash.StartsWith("p256:", StringComparison.Ordinal)) big.SeedHash(hash);
        return big;
    }

    /// <summary>The disk size an N98D header names (without reading the disk).</summary>
    public static long SparseLength(Stream s)
    {
        var h = new byte[16]; int got = 0; while (got < 16) { int g = s.Read(h, got, 16 - got); if (g <= 0) break; got += g; }
        return got == 16 && BitConverter.ToUInt32(h, 0) == 0x4438394E ? BitConverter.ToInt64(h, 8) : -1;
    }

    private static string SampleHash(byte[] a)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int edge = (int)Math.Min(65536, a.LongLength);
        h.AppendData(a, 0, edge); h.AppendData(a, a.Length - edge, edge);
        for (int i = 0; i < 64; i++) { long off = (a.LongLength - 4096) * i / 63; h.AppendData(a, (int)off, 4096); }
        return Convert.ToHexString(h.GetHashAndReset());
    }

    private static void WriteSidecar(byte[] image, string hash)
    {
        string? side; lock (_lock) if (!_sidecarPath.TryGetValue(image, out side)) return;
        try
        {
            string path = side[..^5]; var fi = new FileInfo(path);
            if (X86Library.IsInLibrary(path)) return;   // (the asset library is read-only: its sidecars are written by its own copy tool)
            if (!fi.Exists || fi.Length != image.LongLength) return;
            string tmp = side + ".tmp" + Environment.ProcessId;
            File.WriteAllLines(tmp, new[] { SidecarMagic, fi.Length.ToString(), fi.LastWriteTimeUtc.Ticks.ToString(), SampleHash(image), hash });
            File.Move(tmp, side, true);
        }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string PieceHash(byte[] a)
    {
        int n = (int)((a.LongLength + HashPiece - 1) / HashPiece);
        var parts = new byte[Math.Max(1, n) * 32];
        System.Threading.Tasks.Parallel.For(0, n, i =>
        {
            long off = (long)i * HashPiece; int len = (int)Math.Min(HashPiece, a.LongLength - off);
            SHA256.HashData(a.AsSpan((int)off, len), parts.AsSpan(i * 32, 32));
        });
        return "p256:" + Convert.ToHexString(SHA256.HashData(parts));
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], Task<string>> _legacy = new();
    private static Task<string> LegacyTask(byte[] image)
    {
        lock (_lock) return _legacy.GetValue(image, a => Task.Run(() => "sha256:" + Convert.ToHexString(SHA256.HashData(a))));
    }
    private static string LegacyHashOf(byte[] image) => LegacyTask(image).GetAwaiter().GetResult();

    public static string HashOf(byte[] image) => HashTask(image).GetAwaiter().GetResult();
    /// <summary>Gives an array its identity hash from a trusted cache (nano98's composed seat drives: base + package layer, hash cached beside the layer).</summary>
    public static void SeedHash(byte[] image, string hash) { lock (_lock) _hashes.AddOrUpdate(image, Task.FromResult(hash)); }
    /// <summary>Gives an array its whole-image "sha256:" identity (older states name disks by it) from a trusted catalogue (the asset library).</summary>
    public static void SeedLegacyHash(byte[] image, string hash) { lock (_lock) _legacy.AddOrUpdate(image, Task.FromResult(hash)); }

    /// <summary>The image's hash in the form <paramref name="like"/> is written in ("p256:" now, "sha256:" in older states).</summary>
    private static string HashLike(byte[] image, string like) => like.StartsWith("sha256:", StringComparison.Ordinal) ? LegacyHashOf(image) : HashOf(image);

    private static void Register(byte[] image)
    {
        lock (_lock)
        {
            _known.RemoveAll(w => !w.TryGetTarget(out _));
            foreach (var w in _known) if (w.TryGetTarget(out var a) && ReferenceEquals(a, image)) return;
            _known.Add(new WeakReference<byte[]>(image));
        }
        // the whole-image sha256 starts now, one thread per image, as it always did (a state saved before p256 names the disk by it, and
        // its load must be no slower than before); the parallel p256 is made when a state first needs it (~1 s)
        bool seeded; lock (_lock) seeded = _hashes.TryGetValue(image, out _);
        if (image.Length >= 4 << 20 && !seeded) LegacyTask(image);   // (an image whose p256 came from a trusted header / cache is never named by the old hash)
    }

    /// <summary>A base with this hash and length: the candidates first (the disks in the machine now), then every base still alive, then <see cref="BaseResolver"/>.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], object> _ids = new();
    private static long _nextId;
    /// <summary>"obj:N": this very array, for a state that never leaves the process (LoadState's undo copy).</summary>
    private static string ObjectKey(byte[] a) { lock (_lock) return "obj:" + ((long)_ids.GetValue(a, _ => Interlocked.Increment(ref _nextId))); }

    public static byte[]? FindBase(string hash, long length, IEnumerable<byte[]?> candidates)
    {
        if (hash.StartsWith("obj:", StringComparison.Ordinal))
        {
            foreach (var c in candidates) if (c != null && c.Length == length && ObjectKey(c) == hash) return c;
            lock (_lock) foreach (var w in _known) if (w.TryGetTarget(out var a) && a.Length == length && _ids.TryGetValue(a, out var id) && "obj:" + (long)id == hash) return a;
            return null;
        }
        foreach (var c in candidates) if (c != null && c.Length == length && HashLike(c, hash) == hash) return c;
        List<byte[]> alive = new();
        lock (_lock) foreach (var w in _known) if (w.TryGetTarget(out var a) && a.Length == length) alive.Add(a);
        foreach (var a in alive) if (HashLike(a, hash) == hash) return a;
        var r = BaseResolver?.Invoke(hash, length);
        return r != null && r.Length == length && HashLike(r, hash) == hash ? r : null;
    }

    // ================= the diff in a savestate =================

    /// <summary>Writes floppy flag, base length + hash, then the overlay as runs of consecutive sectors in LBA order (canonical: the same disk writes the same bytes).</summary>
    private long[] _keys = Array.Empty<long>();
    public void SaveDiff(BinaryWriter w, bool byObject = false)
    {
        if (!Prof) { SaveDiffCore(w, byObject); return; }
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); SaveDiffCore(w, byObject); P(3, t0);
    }
    private void SaveDiffCore(BinaryWriter w, bool byObject)
    {
        w.Write(IsFloppy); w.Write(Length); w.Write(Big != null ? Big.Hash : byObject ? ObjectKey(Base) : BaseHash);
        // the sorted sector list in a buffer kept with the disk (a Win98 disk has ~80k changed sectors: a new 640 KB list per state was
        // large-object garbage a second under the bug capture, never collected between rare gen-2 GCs: the soak's creep)
        int count = _overlay.Count + _spilled.Count;
        if (_keys.Length < count) _keys = new long[count + count / 4 + 1024];
        _overlay.Keys.CopyTo(_keys, 0); _spilled.Keys.CopyTo(_keys, _overlay.Count);
        var keys = _keys.AsSpan(0, count);
        keys.Sort();
        int runs = 0; byte[]? one = null;
        for (int i = 0; i < count; i++) if (i == 0 || keys[i] != keys[i - 1] + 1) runs++;
        w.Write(runs);
        for (int i = 0; i < count;)
        {
            int j = i + 1;
            while (j < count && keys[j] == keys[j - 1] + 1) j++;
            w.Write(keys[i]); w.Write(j - i);
            for (int k = i; k < j; k++)
            {
                if (_overlay.TryGetValue(keys[k], out var a)) w.Write(a);
                else { one ??= new byte[SectorSize]; ReadSlot(_spilled[keys[k]], one); w.Write(one); }
            }
            i = j;
        }
    }

    /// <summary>Reads a <see cref="SaveDiff"/>; the base is looked up by hash (<see cref="FindBase"/>). A missing base is an error naming it, never a guess.</summary>
    public static DiskImage LoadDiff(BinaryReader r, IEnumerable<byte[]?> candidates, IEnumerable<DiskBigBase?>? bigCandidates = null)
    {
        bool floppy = r.ReadBoolean(); long len = r.ReadInt64(); string hash = r.ReadString();
        DiskImage d;
        if (len > Array.MaxLength || (!floppy && bigCandidates != null && bigCandidates.Any(c => c != null && c.Length == len)))
        {
            // (a chunked or file-backed base of this length is in the machine; an "obj:" name is this process's array, looked up below)
            var bb = hash.StartsWith("obj:", StringComparison.Ordinal) ? null : DiskBigBase.Find(hash, len, bigCandidates ?? Array.Empty<DiskBigBase?>());
            var ab = bb == null && len <= Array.MaxLength ? FindBase(hash, len, candidates) : null;
            if (bb == null && ab == null) throw new InvalidDataException($"this x86 state needs the hard disk image it was saved on ({len:N0} bytes, {hash}); open the machine with that image first");
            d = bb != null ? new DiskImage(bb) : new DiskImage(ab!, floppy);
        }
        else
        {
            var b = FindBase(hash, len, candidates)
                ?? throw new InvalidDataException($"this x86 state needs the {(floppy ? "floppy" : "hard disk")} image it was saved on ({len:N0} bytes, {hash}); open the machine with that image first");
            d = new DiskImage(b, floppy);
        }
        int runs = r.ReadInt32();
        for (int i = 0; i < runs; i++)
        {
            long start = r.ReadInt64(); int n = r.ReadInt32();
            if (start < 0 || n < 0 || start + n > d.TotalSectors) throw new InvalidDataException("a disk diff run outside its disk");
            for (int k = 0; k < n; k++) d.PutArray(start + k, r.ReadBytes(SectorSize));
        }
        return d;
    }
}
