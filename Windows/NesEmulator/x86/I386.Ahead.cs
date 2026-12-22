using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace NesEmulator.X86;

/// <summary>
/// X86_AHEAD=1 (or a directory; off by default): compile ahead after a state load (ticket M10). A save state holds no compiled code, so the
/// first seconds after a load interpret code that was hot for minutes, until each region has been reached JitHot times and compiled.
/// With the switch on, a small list of the hot regions is kept BESIDE the state (never in it: the state's bytes are what they were), in a
/// file named after the CPU state and a sample of memory: %LOCALAPPDATA%\BrokenNes\x86-ahead (or the directory given).
/// A list holds addresses, modes, segment constants and a hash of the guest bytes, never code. After a load each entry is decoded again from
/// the memory of now, checked against its hash, and posted to the same background compiler, the hottest first; a block installs and runs under
/// the same checks as any other (JitDrain, JitSame, the prologue's segment test). So a wrong, old or damaged list costs compile time only:
/// the moment compiled code takes over changes, as it does with any background compile, never what the guest does.
/// An entry whose bytes are not in memory yet waits: the first visit to its start address with the right bytes posts it.
/// A list is written when a state is saved (the blocks hot now, newest weighted most) and twice after a load, about 300 and 1300 frames in (the
/// blocks really used then). Heat = how often a batch began while the block was the last one entered (one sample per CPU batch).
/// X86_AHEADWAIT=ms: at a load the CPU's thread helps the compiler for at most that long before the machine runs (0 = never waits).
/// X86_AHEADMAX=n: at most n regions of a list. X86_AHEADRO=1: lists are read, never written. X86_AHEADLEARN=n: batches before a learned list is written (again at 4 n).
/// </summary>
public sealed partial class I386
{
    private static readonly string? AhDir = AheadDir();
    private static bool AhOn => AhDir != null && JitOn;   // (a property: JitOn is set by another file of this class, maybe after this one)
    private static readonly int AhWaitMs = int.TryParse(Environment.GetEnvironmentVariable("X86_AHEADWAIT"), out int aw) ? Math.Clamp(aw, 0, 10000) : 0;
    private static readonly int AhMax = int.TryParse(Environment.GetEnvironmentVariable("X86_AHEADMAX"), out int am) ? Math.Max(0, am) : 4096;
    private static readonly bool AhReadOnly = Environment.GetEnvironmentVariable("X86_AHEADRO") == "1";
    private static readonly int AhLearn = int.TryParse(Environment.GetEnvironmentVariable("X86_AHEADLEARN"), out int al) ? Math.Max(1, al) : 1 << 18;
    private static readonly bool AhLog = Environment.GetEnvironmentVariable("X86_AHEADLOG") == "1";
    private const int AhMagic = 0x32484158, AhKeepFiles = 256, AhHalfLife = 1 << 18;   // "XAH2"
    private static string? AheadDir()
    {
        string? v = Environment.GetEnvironmentVariable("X86_AHEAD");
        if (string.IsNullOrEmpty(v) || v == "0") return null;
        return v == "1" ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BrokenNes", "x86-ahead") : v;
    }

    /// <summary>What a region was compiled from, as a list keeps it (no bytes: their hash).</summary>
    private sealed class AhRec
    {
        public uint Start; public uint[] Pas = Array.Empty<uint>(); public bool[] Live = Array.Empty<bool>();
        public bool C16, Pg; public ulong Hash; public SegSpec? Spec; public double Heat;
        public uint[]? D;   // a cross-page superblock (I386.Super.cs): SuperInfo.D; its calls and returns are found again from the instructions
    }

    private sealed class AhTask { public volatile bool Cancel; }
    private readonly Dictionary<ulong, AhTask> _ahQueued = new();   // the list's regions posted since the load, by key (the CPU's thread)
    /// <summary>The CPU asks for this region itself now: the list's copy is not compiled too (unless it just was).</summary>
    private void AhTake(ulong key) { if (_ahQueued.Remove(key, out var t)) { t.Cancel = true; AhTaken++; } }

    private double _ahWeight = 1; private long _ahBatches;
    private ulong _ahKey; private long _ahLearnAt = -1;
    private Dictionary<uint, List<AhRec>>? _ahWaiting;   // by start address: their bytes were not in memory at the load
    private List<AhRec>? _ahList;                        // the list of the state loaded last
    public int AhListed, AhPosted, AhAlready, AhNotYet, AhLate, AhLearned, AhTaken;
    private double _ahLoadMs; private int _ahPostedByCpu;
    private static readonly object AhFiles = new();
    public string AheadStat() => !AhOn ? "ahead: off" : $"ahead: listed {AhListed} posted at load {AhPosted} (compiled already {AhAlready}) bytes not there {AhNotYet}, posted at a later visit {AhLate}, asked for by the CPU first {AhTaken} | load {_ahLoadMs:F1} ms, regions the CPU thread compiled {_ahPostedByCpu} | lists written with {AhLearned} regions";

    /// <summary>One sample per batch.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AhSample()
    {
        if (_jitCur?.Ah is { } r) r.Heat += _ahWeight;
        if ((++_ahBatches & (AhHalfLife - 1)) == 0)
        {
            _ahWeight *= 2;
            if (_ahWeight > 1e200) { foreach (var c in AhCodes()) c.Ah!.Heat /= _ahWeight; _ahWeight = 1; }
        }
        if (_ahBatches == _ahLearnAt) { _ahLearnAt = _ahBatches == AhLearn ? 4L * AhLearn : -1; AhWrite(_ahKey, true); }
    }
    private IEnumerable<JitCode> AhCodes() => _jitCodes.Values.SelectMany(v => v).Where(c => c?.Ah != null && !c.SpecFail);

    private static AhRec AhRecord(uint[] pas, DEntry[] ins, bool c16, bool pg, SegSpec? spec, JitCode code, SuperInfo? sup) =>
        new() { Start = code.Start, Pas = pas, Live = Array.ConvertAll(ins, e => e.Live), C16 = c16, Pg = pg, Spec = spec, Hash = AhHash(code.Bytes), D = sup?.D };
    private static ulong AhHash(ReadOnlySpan<byte> b)
    {
        ulong h = 14695981039346656037UL;
        foreach (byte x in b) h = (h ^ x) * 1099511628211UL;
        return h;
    }

    /// <summary>The state's name: its registers, its clock and 8 bytes of every 512 of its memory. Two states with one name would only share a
    /// list, and every entry is checked against memory anyway.</summary>
    private ulong AhStateKey()
    {
        ulong h = 14695981039346656037UL;
        void Add(ulong v) { h = (h ^ v) * 0x9E3779B97F4A7C15UL; h ^= h >> 29; }
        foreach (uint r in R) Add(r);
        Add(Ip); Add(_h.Flags); Add(Cr0); Add(Cr3); Add((ulong)Cycle); Add(MemSize); Add(SuperB ? 1u : 0u);   // (lists of the two region shapes stay apart)
        var m = MemoryMarshal.Cast<byte, ulong>(Mem.AsSpan(0, (int)MemSize));
        for (int i = 0; i < m.Length; i += 64) Add(m[i]);
        return h;
    }

    /// <summary>A state was saved at this moment (PcMachine.SaveState; not the undo copies, not the bug capture's lean ones).</summary>
    public void AheadSaved() { if (AhOn && !AhReadOnly) AhWrite(AhStateKey(), false); }

    /// <summary>A state was loaded: post its list.</summary>
    public void AheadLoaded()
    {
        if (!AhOn) return;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        _ahKey = AhStateKey(); _ahWaiting = null; _ahQueued.Clear(); _ahWeight = 1; _ahBatches = 0; _ahLearnAt = AhReadOnly ? -1 : AhLearn;
        foreach (var c in AhCodes()) c.Ah!.Heat = 0;
        _ahList = AhRead(_ahKey);
        AhListed = _ahList?.Count ?? 0;
        if (_ahList != null)
        {
            // the compiler takes the newest first: the hottest goes in last (and whatever the CPU asks for itself goes before all of these)
            for (int i = Math.Min(_ahList.Count, AhMax) - 1; i >= 0; i--)
            {
                var r = _ahList[i];
                switch (AhPost(r))
                {
                    case 1: AhPosted++; break;
                    case 2: AhAlready++; break;
                    case 0:
                        AhNotYet++;
                        _ahWaiting ??= new();
                        if (!_ahWaiting.TryGetValue(r.Start, out var l)) _ahWaiting[r.Start] = l = new();
                        l.Add(r);
                        break;
                }
            }
            if (AhWaitMs > 0)
            {
                long end = t0 + AhWaitMs * System.Diagnostics.Stopwatch.Frequency / 1000;
                while (_jitPending > 0 && System.Diagnostics.Stopwatch.GetTimestamp() < end)
                {
                    if (JitWorker.HelpOne()) _ahPostedByCpu++; else Thread.Sleep(1);
                    JitDrain();
                }
            }
        }
        _ahLoadMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    }

    /// <summary>An address just got a new entry: is it the start of a listed region whose bytes were missing at the load?</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AhVisited(uint paddr)
    {
        if (!_ahWaiting!.TryGetValue(paddr, out var l)) return;
        for (int i = 0; i < l.Count; i++)
        {
            if (l[i].C16 != _c16 || l[i].Pg != ((Cr0 & CR0_PG) != 0) || AhPost(l[i]) == 0) continue;
            AhLate++; l.RemoveAt(i);
            if (l.Count == 0) _ahWaiting.Remove(paddr);
            if (_ahWaiting.Count == 0) _ahWaiting = null;
            return;
        }
    }

    /// <summary>1 = posted, 2 = that code is here already, 0 = memory does not hold its bytes now, -1 = not a region this CPU can make.</summary>
    private int AhPost(AhRec r)
    {   // (the decoder takes the code size from _c16, the mode of the code running: here the mode the region belongs to)
        bool c0 = _c16; _c16 = r.C16;
        int rc = AhPost1(r);
        _c16 = c0;
        return rc;
    }
    private int AhPost1(AhRec r)
    {
        var pas = r.Pas; uint start = r.Start;
        if (r.D != null && (!SuperB || !r.Pg || r.C16 || UsePend || JcOn)) return -1;
        foreach (uint p in pas) if (p + 32 >= MemSize || r.D == null && p >> 12 != start >> 12 || (p & 0xfff) >= 4096 - 16 || !IsRam(p)) return -1;
        var ins = new DEntry[pas.Length]; bool any = false;
        var ranges = new List<(uint a, uint b)>();
        for (int k = 0; k < pas.Length; k++)
        {   // (decoded again, the same way JitCompile does)
            ref var e = ref ins[k];
            DcDecode(ref e, pas[k]);
            if (e.Kind == DK_SLOW) return 0;
            if (e.Kind != DK_INTERP) any = true;
            uint end = pas[k] + e.Len, b = end;
            if (r.Live[k]) { if (e.Kind != DK_MOVRI || e.Bits != 32 || e.Len < 5) return 0; e.Live = true; }
            if (JitFoldsAt(e, end)) { e.Folds = true; e.FoldNb = (byte)U8(end); e.FoldRel = Sext8(U8(end + 1)); b += 2; }
            if (e.Live) b -= 4;
            if (ranges.Count > 0 && pas[k] <= ranges[^1].b) ranges[^1] = (ranges[^1].a, Math.Max(ranges[^1].b, b));
            else ranges.Add((pas[k], b));
        }
        if (!any) return 0;
        int nb = 0; foreach (var (a, b) in ranges) nb += (int)(b - a);
        var bytes = new byte[nb]; nb = 0;
        foreach (var (a, b) in ranges) { Mem.AsSpan((int)a, (int)(b - a)).CopyTo(bytes.AsSpan(nb)); nb += (int)(b - a); }
        if (AhHash(bytes) != r.Hash) return 0;
        bool c16 = r.C16, pg = r.Pg, ioMem = _ioMem; uint memSize = MemSize;
        if (AhLog) Console.Error.WriteLine($"ahead: {start:X8} c16 {c16} pg {pg} {Convert.ToHexString(bytes)}");
        ulong key = start | (c16 ? 1UL << 32 : 0) | (pg ? 1UL << 33 : 0);
        if (JitFindVariant(key) is { } have) { JitRegister(have); return 2; }
        var spec = NoSegSpec || NoSegLoad || _segSpecOff.Contains(key) ? null : r.Spec;
        SuperInfo? sup = null;
        if (r.D != null)
        {   // (every direct CALL whose target is in the region is followed: the guards at run time are the same as ever)
            var found = new List<(uint pa, DEntry e)>(pas.Length); var dOf = new Dictionary<uint, uint>(); var calls = new List<(uint, uint, uint)>(); var at = new HashSet<uint>();
            for (int k = 0; k < pas.Length; k++) { found.Add((pas[k], ins[k])); dOf[pas[k] >> 12] = r.D[k]; at.Add(pas[k] + r.D[k]); }
            for (int k = 0; k < pas.Length; k++)
            {
                uint end = pas[k] + ins[k].Len + r.D[k];
                if (ins[k].Kind == DK_CALL && !ins[k].O16 && at.Contains(end + ins[k].Imm)) calls.Add((pas[k], end + ins[k].Imm, end));
            }
            sup = SuperLink(found, dOf, calls);
        }
        var code = new JitCode
        {
            Start = start, Count = pas.Length, C16 = c16, Pg = pg, Bytes = bytes, Addrs = pas,
            RunAt = ranges.Select(x => (int)x.a).ToArray(), RunLen = ranges.Select(x => (int)(x.b - x.a)).ToArray(),
            Ah = new AhRec { Pas = pas, Start = start, Live = r.Live, C16 = c16, Pg = pg, Hash = r.Hash, Spec = spec, D = r.D },
        };
        JitStamp(code);
        uint lo = ranges[0].a, hi = ranges[^1].b;
        if (!JitAsync)
        {
            try { code.Fn = EmitFit(code, pas, pas, ins, lo, hi, c16, memSize, ioMem, pg, spec, null, sup); code.Fn(this, -1); } catch (Exception) { return -1; }
            JitInstall(code, key);
            return 1;
        }
        // (its addresses do not wait for it: they go on counting, so code that gets hot before its turn here is asked for as always, in front of
        // the list; JitCompile then takes this one out of the queue)
        var task = new AhTask();
        _ahQueued[key] = task;
        _jitPending++; JitHotUpdate(); JitPosted++; JitInstrCompiled += pas.Length; _jitSeenKeys.Add(key);
        JitWorker.Post(this, start, () =>
        {
            if (task.Cancel) { code.Addrs = Array.Empty<uint>(); _jitDone.Enqueue((code, key, false)); return; }   // (no code, no addresses: JitDrain only counts it off)
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try { code.Fn = EmitFit(code, pas, pas, ins, lo, hi, c16, memSize, ioMem, pg, spec, null, sup); code.Fn(this, -1); }
            catch (Exception ex) { code.Fn = null!; code.Addrs = Array.Empty<uint>(); if (JitStats) Console.Error.WriteLine($"ahead: {start:X8} failed: {ex.GetType().Name} {ex.Message}"); }
            Interlocked.Add(ref JitEmitTicks, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
            _jitDone.Enqueue((code, key, false));
        });
        return 1;
    }

    // ---- the files ----

    private static int _ahWriting;
    /// <summary>Tests: wait until the lists queued for writing are on disk.</summary>
    public static void AheadFlush() { while (Volatile.Read(ref _ahWriting) > 0) Thread.Sleep(1); }
    private static string AhPath(ulong key) => Path.Combine(AhDir!, key.ToString("X16") + ".xah");

    private void AhWrite(ulong key, bool learned)
    {
        // hottest first; a learned list keeps what the state's own list had and this run did not touch, behind it and at half its heat
        var hot = AhCodes().Where(c => c.Ah!.Heat > 0).Select(c => (r: c.Ah!, h: c.Ah!.Heat / _ahWeight)).ToList();
        if (learned && _ahList != null)
        {
            var have = new HashSet<(uint, ulong, bool, bool)>(hot.Select(x => (x.r.Start, x.r.Hash, x.r.C16, x.r.Pg)));
            hot.AddRange(_ahList.Where(r => r.Heat >= 2 && !have.Contains((r.Start, r.Hash, r.C16, r.Pg))).Select(r => (r, r.Heat / 2)));
        }
        if (hot.Count == 0) return;
        hot.Sort((x, y) => y.h.CompareTo(x.h));
        if (hot.Count > AhMax) hot.RemoveRange(AhMax, hot.Count - AhMax);
        AhLearned = hot.Count;
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true))
        {
            w.Write(AhMagic); w.Write(hot.Count);
            foreach (var (r, h) in hot)
            {
                w.Write(r.Start); w.Write((ushort)r.Pas.Length); w.Write((byte)((r.C16 ? 1 : 0) | (r.Pg ? 2 : 0) | (r.Spec != null ? 4 : 0) | (r.D != null ? 8 : 0)));
                w.Write(r.Hash); w.Write((float)h);
                if (r.D != null)
                {   // a superblock's pages: the physical page and its D, from its first instruction on
                    int pgs = 1; for (int k = 1; k < r.Pas.Length; k++) if (r.Pas[k] >> 12 != r.Pas[k - 1] >> 12) pgs++;
                    w.Write((byte)pgs);
                    for (int k = 0; k < r.Pas.Length; k++) if (k == 0 || r.Pas[k] >> 12 != r.Pas[k - 1] >> 12) { w.Write((ushort)k); w.Write(r.Pas[k] >> 12); w.Write(r.D[k]); }
                }
                for (int k = 0; k < r.Pas.Length; k++) w.Write((ushort)((r.Pas[k] & 0xfff) | (r.Live[k] ? 0x8000u : 0)));
                if (r.Spec is { } s) { w.Write((byte)s.Mask); w.Write(s.Spm); for (int i = 0; i < 6; i++) if ((s.Mask >> i & 1) != 0) { w.Write(s.Base[i]); w.Write(s.Span[i]); w.Write(s.Lo[i]); } }
            }
            w.Flush();
            ulong sum = AhHash(ms.GetBuffer().AsSpan(0, (int)ms.Length));
            w.Write(sum);
        }
        Interlocked.Increment(ref _ahWriting);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (AhFiles)
                try
                {
                    Directory.CreateDirectory(AhDir!);
                    string p = AhPath(key), tmp = p + "." + Environment.ProcessId + ".tmp";
                    using (var fs = File.Create(tmp)) fs.Write(ms.GetBuffer(), 0, (int)ms.Length);
                    File.Move(tmp, p, true);
                    var all = new DirectoryInfo(AhDir!).GetFiles("*.xah");
                    if (all.Length > AhKeepFiles) foreach (var f in all.OrderByDescending(f => f.LastWriteTimeUtc).Skip(AhKeepFiles)) f.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"ahead: list not written: {ex.Message}"); }
                finally { Interlocked.Decrement(ref _ahWriting); }
        });
    }

    private static List<AhRec>? AhRead(ulong key)
    {
        try
        {
            string p = AhPath(key);
            if (!File.Exists(p)) return null;
            var b = File.ReadAllBytes(p);
            if (b.Length < 16 || BitConverter.ToInt32(b) != AhMagic || BitConverter.ToUInt64(b, b.Length - 8) != AhHash(b.AsSpan(0, b.Length - 8))) { Console.Error.WriteLine($"ahead: {Path.GetFileName(p)} is damaged: not used"); return null; }
            using var r = new BinaryReader(new MemoryStream(b, 4, b.Length - 12));
            int n = r.ReadInt32(); var l = new List<AhRec>(Math.Min(n, AhMax));
            for (int i = 0; i < n; i++)
            {
                uint start = r.ReadUInt32(); int c = r.ReadUInt16(); int fl = r.ReadByte();
                if (c == 0) return null;
                var a = new AhRec { Start = start, C16 = (fl & 1) != 0, Pg = (fl & 2) != 0, Hash = r.ReadUInt64(), Heat = r.ReadSingle(), Pas = new uint[c], Live = new bool[c] };
                (int k, uint pg, uint d)[]? pgt = null; int at = 0;
                if ((fl & 8) != 0)
                {
                    pgt = new (int, uint, uint)[r.ReadByte()];
                    for (int j = 0; j < pgt.Length; j++) pgt[j] = (r.ReadUInt16(), r.ReadUInt32(), r.ReadUInt32());
                    if (pgt.Length == 0 || pgt[0].k != 0) return null;
                    a.D = new uint[c];
                }
                bool inside = false;
                for (int k = 0; k < c; k++)
                {
                    uint v = r.ReadUInt16(), page = start >> 12;
                    if (pgt != null) { if (at + 1 < pgt.Length && pgt[at + 1].k == k) at++; page = pgt[at].pg; a.D![k] = pgt[at].d; }
                    a.Pas[k] = page << 12 | (v & 0xfff); a.Live[k] = (v & 0x8000) != 0;
                    if (k > 0 && a.Pas[k] <= a.Pas[k - 1]) return null;
                    inside |= a.Pas[k] == start;
                }
                if (!inside) return null;
                if ((fl & 4) != 0)
                {
                    var s = a.Spec = new SegSpec { Mask = r.ReadByte() & 63, Spm = r.ReadUInt32() };
                    for (int j = 0; j < 6; j++) if ((s.Mask >> j & 1) != 0) { s.Base[j] = r.ReadUInt32(); s.Span[j] = r.ReadUInt32(); s.Lo[j] = r.ReadUInt32(); }
                }
                l.Add(a);
            }
            return l;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"ahead: list not read: {ex.Message}"); return null; }
    }
}
