// A disk base larger than one .NET array (nano98 large game drives, user 2026-11-22: "large FAT32 game drive, e.g. 8 GB"). Written for BrokenNes.

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace NesEmulator.X86;

/// <summary>
/// The read-only base of a <see cref="DiskImage"/> that may exceed 2 GB: 64 MB chunks, a null chunk is all zeros (a fresh FAT32 game drive
/// costs only the clusters in use). Named by the same p256 hash a byte[] base of the same bytes gets (sha256 over the sha256 of each 16 MB
/// piece), so a state's disk diff names it the usual way. Disks of 2 GB or less keep the byte[] base (no change for any existing disk).
/// </summary>
public sealed class DiskBigBase : IDisposable
{
    public const int ChunkBytes = 64 << 20;
    private const int Piece = 16 << 20;
    public readonly long Length;
    private readonly byte[]?[] _chunks;
    private string? _hash;
    private static readonly byte[] Zero = new byte[DiskImage.SectorSize];

    public DiskBigBase(long length)
    {
        if (length <= 0 || length % DiskImage.SectorSize != 0) throw new ArgumentException("a disk is a whole number of 512-byte sectors");
        Length = length;
        _chunks = new byte[(length + ChunkBytes - 1) / ChunkBytes][];
    }

    /// <summary>Base content set while building (before the disk is used): writes into the chunks, allocating them on the first non-zero byte.</summary>
    public void Fill(long offset, ReadOnlySpan<byte> data)
    {
        if (_hash != null) throw new InvalidOperationException("a disk base is read-only once named");
        while (data.Length > 0)
        {
            int ci = (int)(offset / ChunkBytes), co = (int)(offset % ChunkBytes), n = Math.Min(data.Length, ChunkBytes - co);
            var part = data[..n];
            if (_chunks[ci] != null || part.IndexOfAnyExcept((byte)0) >= 0)
            {
                var c = _chunks[ci] ??= new byte[(int)Math.Min(ChunkBytes, Length - (long)ci * ChunkBytes)];
                part.CopyTo(c.AsSpan(co));
            }
            offset += n; data = data[n..];
        }
    }

    /// <summary>One sector of the base (a view into its chunk, or zeros; of a file-backed base: this thread's one-sector buffer, good
    /// until the thread's next call).</summary>
    public ReadOnlySpan<byte> Sector(long s)
    {
        if (_file != null) { var b = _tsec ??= new byte[DiskImage.SectorSize]; Read(s * DiskImage.SectorSize, b); return b; }
        long off = s * DiskImage.SectorSize;
        var c = _chunks[off / ChunkBytes];
        return c == null ? Zero : c.AsSpan((int)(off % ChunkBytes), DiskImage.SectorSize);
    }

    public int ChunkCount => _chunks.Length;
    /// <summary>Chunk i's bytes, or null when it is all zeros.</summary>
    public byte[]? ChunkAt(int i) => _chunks[i];

    /// <summary>Bytes in use (allocated chunks): what the base really costs in memory.</summary>
    public long Allocated { get { long n = 0; foreach (var c in _chunks) if (c != null) n += c.Length; return n; } }

    /// <summary>p256 of the whole content (the same value <see cref="DiskImage.HashOf"/> gives a byte[] of these bytes).</summary>
    public string Hash => _hash ??= ComputeHash();

    /// <summary>A trusted hash from the image's own header (N98D): the base is not hashed again (X86_N98D_VERIFY=1 checks it).</summary>
    public void SeedHash(string hash)
    {
        if (Environment.GetEnvironmentVariable("X86_N98D_VERIFY") == "1" && ComputeHash() != hash) throw new InvalidDataException($"N98D content does not match its hash {hash}");
        _hash = hash;
    }

    private string ComputeHash()
    {
        int n = (int)((Length + Piece - 1) / Piece);
        var parts = new byte[Math.Max(1, n) * 32];
        if (_file != null)
        {   // from the file, a few pieces at a time (each worker its own 16 MB buffer)
            System.Threading.Tasks.Parallel.For(0, n, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 4) }, () => new byte[Piece], (i, _, buf) =>
            {
                long off = (long)i * Piece; int len = (int)Math.Min(Piece, Length - off);
                ReadDirect(off, buf.AsSpan(0, len));
                SHA256.HashData(buf.AsSpan(0, len), parts.AsSpan(i * 32, 32));
                return buf;
            }, _ => { });
            string fh = "p256:" + Convert.ToHexString(SHA256.HashData(parts));
            _hash = fh; WriteSidecar();
            return fh;
        }
        System.Threading.Tasks.Parallel.For(0, n, i =>
        {
            long off = (long)i * Piece; int len = (int)Math.Min(Piece, Length - off);
            var c = _chunks[off / ChunkBytes];
            if (c == null) SHA256.HashData(new byte[len], parts.AsSpan(i * 32, 32));
            else SHA256.HashData(c.AsSpan((int)(off % ChunkBytes), len), parts.AsSpan(i * 32, 32));
        });
        return "p256:" + Convert.ToHexString(SHA256.HashData(parts));
    }

    /// <summary>Reads a raw image file of any size (zero chunks stay unallocated).</summary>
    public static DiskBigBase FromFile(string path)
    {
        using var f = File.OpenRead(path);
        return FromStream(f, f.Length);
    }

    public static DiskBigBase FromStream(Stream s, long length)
    {
        var b = new DiskBigBase(length);
        var buf = new byte[4 << 20]; long off = 0;
        while (off < length)
        {
            int want = (int)Math.Min(buf.Length, length - off), got = 0;
            while (got < want) { int r = s.Read(buf, got, want - got); if (r <= 0) throw new EndOfStreamException(); got += r; }
            b.Fill(off, buf.AsSpan(0, want)); off += want;
        }
        return b;
    }

    // ================= a base read from its file on demand (hard disk images over DiskImage.FileBackedOver) =================
    // A 2 GB Windows 2000 disk image was one 2 GB array for as long as the machine ran (user, 2026-12-07: "windows 2000 taking 22gb of ram
    // is ridiculous"). Such a base now stays in its file: sectors are read when the machine asks, through a small block cache (the host's
    // own file cache does the rest), the identity hashes are made from the file (and kept in IMAGE.p256). The file is open for as long as
    // the base lives, shared for reading only: nothing can write, replace or delete it meanwhile (the other program gets the sharing
    // error), so the base cannot change under the machine. A read that fails (the drive went away) is an IOException naming the file.

    private readonly Microsoft.Win32.SafeHandles.SafeFileHandle? _file;
    /// <summary>The image file of a file-backed base (null: the base is in memory).</summary>
    public string? FilePath { get; }
    public bool FileBacked => _file != null;
    /// <summary>The file's last-write time (UTC ticks) when it was opened.</summary>
    public long FileTicks { get; }
    [ThreadStatic] private static byte[]? _tsec;

    public const int BlockBytes = 64 << 10;
    /// <summary>The block cache of a file-backed base, in MB (X86_DISKCACHE_MB, 1..1024; 16 by default).</summary>
    public static int CacheMb = int.TryParse(Environment.GetEnvironmentVariable("X86_DISKCACHE_MB"), out int cm) ? Math.Clamp(cm, 1, 1024) : 16;
    private readonly object _io = new();
    private byte[]? _cache; private long[]? _slotBlock; private bool[]? _slotRef; private Dictionary<long, int>? _map; private int _hand, _used, _slots;
    /// <summary>Blocks read from the file / found in the cache so far (tests, the memory log).</summary>
    public long FileReads, CacheHits;
    /// <summary>The memory a file-backed base holds: its block cache.</summary>
    public long CacheBytes => _cache?.LongLength ?? 0;

    private DiskBigBase(string path, Microsoft.Win32.SafeHandles.SafeFileHandle file, long length, long ticks)
    {
        Length = length; _chunks = Array.Empty<byte[]?>(); _file = file; FilePath = path; FileTicks = ticks;
        _slots = (int)Math.Max(4, Math.Min((long)CacheMb << 20, Math.Max(length, BlockBytes)) / BlockBytes);
    }

    /// <summary>Opens a raw image file as a file-backed base. The errors name the file: missing, in use for writing by another program,
    /// not a whole number of sectors.</summary>
    public static DiskBigBase OpenFile(string path)
    {
        path = Path.GetFullPath(path);
        Microsoft.Win32.SafeHandles.SafeFileHandle h;
        try { h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess); }
        catch (FileNotFoundException) { throw; }
        catch (IOException e) { throw new IOException($"the disk image {path} cannot be opened for reading (another program has it open for writing, or it is being replaced): {e.Message}", e); }
        try
        {
            long len = RandomAccess.GetLength(h);
            if (len <= 0 || len % DiskImage.SectorSize != 0) throw new InvalidDataException($"{path}: an x86 disk image is a whole number of 512-byte sectors ({len:N0} bytes)");
            var b = new DiskBigBase(path, h, len, File.GetLastWriteTimeUtc(path).Ticks);
            b.ReadSidecar();
            return b;
        }
        catch { h.Dispose(); throw; }
    }

    /// <summary>Closes the file of a file-backed base (the machine that used it is gone). Reading it afterwards is an error.</summary>
    public void Dispose() { _file?.Dispose(); }

    /// <summary>Reads straight from the file (no cache: whole-disk passes such as hashing and saving; any thread).</summary>
    public void ReadDirect(long offset, Span<byte> dst)
    {
        if (_file == null) { Read(offset, dst); return; }
        if (offset < 0 || offset + dst.Length > Length) throw new ArgumentOutOfRangeException(nameof(offset));
        try
        {
            while (dst.Length > 0)
            {
                int got = RandomAccess.Read(_file, dst, offset);
                if (got <= 0) throw new IOException($"the disk image {FilePath} ended at {offset:N0} of {Length:N0} bytes (it changed while open)");
                offset += got; dst = dst[got..];
            }
        }
        catch (ObjectDisposedException) { throw new IOException($"the disk image {FilePath} was closed (its machine ended) and is read again"); }
        catch (IOException e) when (e.Message.IndexOf(FilePath!, StringComparison.Ordinal) < 0) { throw new IOException($"the disk image {FilePath} could not be read at {offset:N0}: {e.Message}", e); }
    }

    /// <summary>Any part of the base (zeros where a memory base has no chunk; a file-backed base through its block cache). Any thread.</summary>
    public void Read(long offset, Span<byte> dst)
    {
        if (offset < 0 || offset + dst.Length > Length) throw new ArgumentOutOfRangeException(nameof(offset));
        if (_file == null)
        {
            while (dst.Length > 0)
            {
                int ci = (int)(offset / ChunkBytes), co = (int)(offset % ChunkBytes), n = Math.Min(dst.Length, ChunkBytes - co);
                var c = _chunks[ci];
                if (c == null) dst[..n].Clear(); else c.AsSpan(co, n).CopyTo(dst);
                offset += n; dst = dst[n..];
            }
            return;
        }
        lock (_io)
        {
            _cache ??= NewCache();
            while (dst.Length > 0)
            {
                long block = offset / BlockBytes; int bo = (int)(offset % BlockBytes), n = Math.Min(dst.Length, BlockBytes - bo);
                int slot = SlotOf(block);
                _cache.AsSpan(slot * BlockBytes + bo, n).CopyTo(dst);
                offset += n; dst = dst[n..];
            }
        }
    }

    private byte[] NewCache()
    {
        _slotBlock = new long[_slots]; _slotRef = new bool[_slots]; _map = new Dictionary<long, int>(_slots);
        return GC.AllocateUninitializedArray<byte>(_slots * BlockBytes);
    }

    // (under _io) the cache slot holding a block, read from the file when it is not there: second-chance replacement
    private int SlotOf(long block)
    {
        if (_map!.TryGetValue(block, out int s)) { _slotRef![s] = true; CacheHits++; return s; }
        if (_used < _slots) s = _used++;
        else
        {
            while (_slotRef![_hand]) { _slotRef[_hand] = false; _hand = (_hand + 1) % _slots; }
            s = _hand; _hand = (_hand + 1) % _slots;
            _map.Remove(_slotBlock![s]);
        }
        long off = block * BlockBytes; int len = (int)Math.Min(BlockBytes, Length - off);
        try { ReadDirect(off, _cache.AsSpan(s * BlockBytes, len)); }
        catch { _slotBlock![s] = -1; _slotRef![s] = false; _map.Remove(-1); if (s == _used - 1) _used--; throw; }
        FileReads++;
        _slotBlock![s] = block; _slotRef![s] = true; _map[block] = s;
        return s;
    }

    /// <summary>The whole base as one array (2 GB or less): for the paths that still want the disk as an array.</summary>
    public byte[] ToArray()
    {
        if (Length > Array.MaxLength) throw new NotSupportedException("a disk larger than 2 GB has no single-array form: read it by sectors");
        var a = new byte[Length];
        const int step = 4 << 20;
        for (long off = 0; off < Length; off += step) ReadDirect(off, a.AsSpan((int)off, (int)Math.Min(step, Length - off)));
        return a;
    }

    // ---- the older identities, made from the content when a state or a save first asks ----
    private string? _legacy, _sha1;
    private string StreamHash(HashAlgorithmName alg)
    {
        using var h = IncrementalHash.CreateHash(alg);
        var buf = new byte[1 << 20];
        for (long off = 0; off < Length; off += buf.Length) { int n = (int)Math.Min(buf.Length, Length - off); ReadDirect(off, buf.AsSpan(0, n)); h.AppendData(buf, 0, n); }
        return Convert.ToHexString(h.GetHashAndReset());
    }
    /// <summary>"sha256:HEX" of the whole content (states saved before p256 name their disks by it).</summary>
    public string LegacyHash { get { lock (_idLock) return _legacy ??= "sha256:" + StreamHash(HashAlgorithmName.SHA256); } }
    /// <summary>SHA-1 of the whole content, lower-case hex (the x86 session's game id: its save file and its states are named by it).</summary>
    public string Sha1 { get { lock (_idLock) { if (_sha1 == null) { _sha1 = StreamHash(HashAlgorithmName.SHA1).ToLowerInvariant(); WriteSidecar(); } return _sha1; } } }
    private readonly object _idLock = new();
    /// <summary>The hash in the form <paramref name="like"/> is written in ("p256:" now, "sha256:" in older states).</summary>
    public string HashLike(string like) => like.StartsWith("sha256:", StringComparison.Ordinal) ? LegacyHash : Hash;

    // ---- IMAGE.p256 (DiskImage.ReadImageFile's sidecar; a sixth line carries the SHA-1): trusted when the size, the time and the sampled check match ----
    private const string SidecarMagic = "brokennes-p256-cache v1";
    private string SampleHash()
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int edge = (int)Math.Min(65536, Length); var buf = new byte[65536];
        ReadDirect(0, buf.AsSpan(0, edge)); h.AppendData(buf, 0, edge);
        ReadDirect(Length - edge, buf.AsSpan(0, edge)); h.AppendData(buf, 0, edge);
        for (int i = 0; i < 64; i++) { long off = (Length - 4096) * i / 63; ReadDirect(off, buf.AsSpan(0, 4096)); h.AppendData(buf, 0, 4096); }
        return Convert.ToHexString(h.GetHashAndReset());
    }
    private void ReadSidecar()
    {
        if (Length < 4 << 20 || Environment.GetEnvironmentVariable("X86_NOHASHCACHE") == "1") return;
        try
        {
            string side = FilePath + ".p256";
            if (!File.Exists(side)) return;
            var l = File.ReadAllLines(side);
            if (l.Length < 5 || l[0] != SidecarMagic || l[1] != Length.ToString() || l[2] != FileTicks.ToString() || !l[4].StartsWith("p256:", StringComparison.Ordinal) || l[3] != SampleHash()) return;
            _hash = l[4];
            if (l.Length >= 6 && l[5].StartsWith("sha1:", StringComparison.Ordinal) && l[5].Length == 45) _sha1 = l[5][5..];
            if (Environment.GetEnvironmentVariable("X86_HASHCACHE_LOG") == "1") Console.WriteLine($"diskimage: base hash from {side}");
        }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
    private void WriteSidecar()
    {
        if (_file == null || _hash == null || Length < 4 << 20 || Environment.GetEnvironmentVariable("X86_NOHASHCACHE") == "1") return;
        try
        {
            if (X86Library.IsInLibrary(FilePath!)) return;   // (the asset library is read-only: its sidecars are written by its own copy tool)
            string side = FilePath + ".p256", tmp = side + ".tmp" + Environment.ProcessId;
            var lines = new List<string> { SidecarMagic, Length.ToString(), FileTicks.ToString(), SampleHash(), _hash };
            if (_sha1 != null) lines.Add("sha1:" + _sha1);
            File.WriteAllLines(tmp, lines);
            File.Move(tmp, side, true);
        }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ---- identity: big bases alive in this process, found by hash when a state names one ----
    private static readonly object _lock = new();
    private static readonly List<WeakReference<DiskBigBase>> _known = new();
    internal static void Register(DiskBigBase b) { lock (_lock) { _known.RemoveAll(w => !w.TryGetTarget(out _)); _known.Add(new WeakReference<DiskBigBase>(b)); } }
    /// <summary>Finds a big base for a state's disk diff: the candidates first (the disks in the machine), then every big base alive, then the resolver.</summary>
    public static Func<string, long, DiskBigBase?>? Resolver;
    internal static DiskBigBase? Find(string hash, long length, IEnumerable<DiskBigBase?> candidates)
    {
        foreach (var c in candidates) if (c != null && c.Length == length && c.HashLike(hash) == hash) return c;
        List<DiskBigBase> alive = new();
        lock (_lock) foreach (var w in _known) if (w.TryGetTarget(out var a) && a.Length == length) alive.Add(a);
        foreach (var a in alive) if (a.HashLike(hash) == hash) return a;
        var r = Resolver?.Invoke(hash, length);
        return r != null && r.Length == length && r.HashLike(hash) == hash ? r : null;
    }
}
