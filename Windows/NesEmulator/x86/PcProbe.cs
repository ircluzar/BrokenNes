// PcProbe: the producer / raster cost model's coarse counters (X86-Q2-10 model phase, 2026-12-04). Diagnostics only, never part of a state.
//
// X86_PRODPROBE=1 : wall ticks at LOW-frequency sites only (a pusher run, a draw's vertex side, a raster wait, a raster batch on a
//                   worker, the devices between two CPU batches, the frame's picture), plus counts. No timestamp per guest instruction,
//                   per compiled block or per pixel (X86_TIMEPROBE takes 2-3 per block run and costs about 5 ms a frame on StarCraft).
//                   X86_PROBEWIN=A-B (default 20-120): Workshop --x86boot prints the windows 0-A and A-B.
// X86_PROBEPLANT=site:ns[,site:ns] : the planted control. A busy wait of ns nanoseconds at every pass through a site
//                   (pusher | flush | worker | cpu = once per CPU batch | render). Works with the probe on or off: the probe must
//                   report the planted time in that site's bucket, and the frame time shows what a cost at that site is worth.
// X86_NVNOPIX=1   : ceiling test. The producer does everything (vertex fetch, T&L, clip, setup, batches, syncs); the pixel loops and
//                   clears do not run. The picture is wrong on purpose. (X86_NVNORASTER=1 also skips the vertex side.)
//                   =2: the workers also do their per-batch and per-triangle work; only the pixel loops themselves return at once.
// All three are static readonly switches: off, the hooks are dead branches the runtime drops.
using System;
using System.Diagnostics;
using System.Threading;

namespace NesEmulator.X86;

public static class PcProbe
{
    public static readonly bool On = Environment.GetEnvironmentVariable("X86_PRODPROBE") == "1";
    public static readonly bool NoPix = Environment.GetEnvironmentVariable("X86_NVNOPIX") == "1";
    /// <summary>X86_NVNOPIX=2: the workers take every batch (state load, band walk, one call per triangle and band) but the pixel loop returns at once.</summary>
    public static readonly bool NoPixLoops = Environment.GetEnvironmentVariable("X86_NVNOPIX") == "2";
    private static readonly string? PlantEnv = Environment.GetEnvironmentVariable("X86_PROBEPLANT");
    public static readonly long PlantPusher = Plant("pusher"), PlantFlush = Plant("flush"), PlantWorker = Plant("worker"), PlantCpu = Plant("cpu"), PlantRender = Plant("render");
    public static readonly bool Planted = (PlantPusher | PlantFlush | PlantWorker | PlantCpu | PlantRender) != 0;
    private static long Plant(string site)
    {
        if (string.IsNullOrEmpty(PlantEnv)) return 0;
        foreach (var p in PlantEnv.Split(',')) { var kv = p.Split(':'); if (kv.Length == 2 && kv[0].Trim() == site) return (long)(double.Parse(kv[1], System.Globalization.CultureInfo.InvariantCulture) * Stopwatch.Frequency / 1e9); }
        return 0;
    }
    /// <summary>The planted control: burns this many Stopwatch ticks on the calling thread.</summary>
    public static void Burn(long ticks) { long end = Stopwatch.GetTimestamp() + ticks; while (Stopwatch.GetTimestamp() < end) { } }

    /// <summary>X86_NVSCANSYNC=notext (1): no wait for the message-text probe's bytes at a frame end; =none (2): no frame-end wait at all.
    /// Ceiling tests: the picture can differ (unfinished draws on screen).</summary>
    public static readonly int ScanSync = Environment.GetEnvironmentVariable("X86_NVSCANSYNC") switch { "notext" => 1, "none" => 2, _ => 0 };
    // ---- frame ends (ScanoutSync, producer): batches in flight and the prefix of them the frame end really needs ----
    public static long ScanFrames, ScanBusy, ScanNeedAny, ScanBacklog, ScanNeedText, ScanNeedScan, ScanPix, ScanPixText, ScanPixScan;
    // ---- X86_2DPROBE=1: the 2D card and the sound (offthread2d, 2026-12-11): what could leave the CPU thread ----
    public static readonly bool On2D = Environment.GetEnvironmentVariable("X86_2DPROBE") == "1";
    /// <summary>X86_2DSKIP=render[,session]: ceiling test, the S3 picture conversion / the session's per-frame work is not done at all.</summary>
    public static readonly bool SkipRender = (Environment.GetEnvironmentVariable("X86_2DSKIP") ?? "").Contains("render");
    public static long EngCmds, EngTicks, EngPix, EngData, EngDataTicks, LfbBulk, LfbBulkBytes, LfbReads, MixTicks, MixRuns, RLines, RTicks;
    private static long[]? _2d0; private static int _2dK;
    public static string? Mark2D(int k, long lfbWrites, bool last)
    {
        if (!On2D || !(k == 0 || k == 600 || last)) return null;
        var a = new[] { Stopwatch.GetTimestamp(), EngCmds, EngTicks, EngPix, EngData, EngDataTicks, LfbBulk, LfbBulkBytes, LfbReads, MixTicks, MixRuns, RLines, RTicks, lfbWrites };
        var b = _2d0; int k0 = _2dK; _2d0 = a; _2dK = k;
        if (b == null || k == k0) return null;
        double n = k - k0, t = 1000.0 / Stopwatch.Frequency / n; double D(int i) => a[i] - b[i];
        return FormattableString.Invariant($"2dprobe frames {k0}-{k}: per frame: wall {D(0) * t:F3} ms; S3 engine commands {D(1) / n:F1} = {D(2) * t:F4} ms, {D(3) / n:F0} pixels; CPU data writes {D(4) / n:F1} = {D(5) * t:F4} ms; LFB writes {D(13) / n:F0}, bulk spans {D(6) / n:F0} of {D(7) / n:F0} bytes, LFB reads {D(8) / n:F0}; sound ticks {D(10) / n:F1} = {D(9) * t:F4} ms; picture {D(12) * t:F4} ms, {D(11) / n:F0} lines drawn");
    }
    // ---- producer thread only (plain longs) ----
    public static long PusherTicks, PusherRuns, FlushTicks, Flushes, DevTicks, CardTicks, CpuBatches, RenderTicks, Renders;
    public static long Bar0User, Bar0Other, Bar0Reads, Bar1Reads, Bar1Writes;
    public static int Depth;                                  // 0 outside the pusher, 1 in the pusher, 2 in a draw's vertex side
    public static readonly long[] WaitTicks = new long[3], Waits = new long[3];   // raster waits by Depth
    // ---- per raster worker (each slot written by one thread; padded) ----
    public const int Pad = 16;
    public static readonly long[] WorkerTicks = new long[17 * Pad], WorkerBatches = new long[17 * Pad];

    private static long[]? _s0, _sA;
    private static readonly (int A, int B) Win = ParseWin(Environment.GetEnvironmentVariable("X86_PROBEWIN"));
    private static (int, int) ParseWin(string? s) { var p = (s ?? "20-120").Split('-'); return (int.Parse(p[0]), int.Parse(p[1])); }

    private static long[] Snap(long words, long methods, long tris, long published, long instr)
    {
        using var pr = Process.GetCurrentProcess();
        var a = new long[40 + 32];
        a[0] = Stopwatch.GetTimestamp(); a[1] = PusherTicks; a[2] = PusherRuns; a[3] = FlushTicks; a[4] = Flushes; a[5] = DevTicks; a[6] = CardTicks; a[7] = CpuBatches;
        a[8] = RenderTicks; a[9] = Renders; a[10] = Bar0User; a[11] = Bar0Other; a[12] = Bar0Reads; a[13] = Bar1Reads; a[14] = Bar1Writes;
        for (int i = 0; i < 3; i++) { a[15 + i] = WaitTicks[i]; a[18 + i] = Waits[i]; }
        a[21] = words; a[22] = methods; a[23] = tris; a[24] = published; a[25] = instr;
        a[26] = (long)(pr.TotalProcessorTime.TotalMilliseconds * 1000); a[27] = (long)(GC.GetTotalPauseDuration().TotalMilliseconds * 1000);
        a[28] = GC.GetTotalAllocatedBytes(); a[29] = GC.CollectionCount(0); a[30] = GC.CollectionCount(1); a[31] = GC.CollectionCount(2);
        a[32] = ScanFrames; a[33] = ScanBusy; a[34] = ScanBacklog; a[35] = ScanNeedText; a[36] = ScanNeedScan; a[37] = ScanPix; a[38] = ScanPixText; a[39] = ScanPixScan;
        for (int w = 0; w < 16; w++) { a[40 + w] = Volatile.Read(ref WorkerTicks[w * Pad]); a[56 + w] = Volatile.Read(ref WorkerBatches[w * Pad]); }
        return a;
    }

    /// <summary>Called by the frame loop BEFORE frame k runs (k = frames run so far) and once after the last (last = true).
    /// Returns a line to print at a window bound, else null. Outside every frame's timed span.</summary>
    public static string? Mark(int k, long words, long methods, long tris, long published, long instr, bool last)
    {
        if (!On) return null;
        if (k == 0 && _s0 == null) { _s0 = Snap(words, methods, tris, published, instr); return null; }
        if (_s0 == null) return null;
        if (k == Win.A && _sA == null) { _sA = Snap(words, methods, tris, published, instr); return Line(0, k, _s0, _sA); }
        if (_sA != null && _sB == null && (k == Win.B || last)) { _sB = Snap(words, methods, tris, published, instr); return Line(Win.A, k, _sA, _sB); }
        if (last && _sA == null) return Line(0, k, _s0, Snap(words, methods, tris, published, instr));
        return null;
    }
    private static long[]? _sB;

    private static string Line(int f0, int f1, long[] a, long[] b)
    {
        int n = Math.Max(1, f1 - f0); string win = $"{f0}-{f1}";
        double tf = 1000.0 / Stopwatch.Frequency / n;                    // ticks -> ms per frame
        double D(int i) => b[i] - a[i];
        var sb = new System.Text.StringBuilder();
        sb.Append($"prodprobe frames {win} ({n} frames): per frame: wall {D(0) * tf:F2} ms; ");
        sb.Append($"pusher {D(1) * tf:F2} ms in {D(2) / n:F0} runs (of it draws' vertex side {D(3) * tf:F2} ms in {D(4) / n:F0} draws); ");
        sb.Append($"raster waits outside the pusher {D(15) * tf:F2} ms / {D(18) / n:F1}, in the pusher {D(16) * tf:F2} ms / {D(19) / n:F1}, in a draw {D(17) * tf:F2} ms / {D(20) / n:F1}; ");
        sb.Append($"devices between CPU batches {D(5) * tf:F2} ms (sound card {D(6) * tf:F2} ms) over {D(7) / n:F0} CPU batches of 1024 instructions; picture {D(8) * tf:F2} ms; ");
        sb.Append($"BAR0 writes USER {D(10) / n:F0} other {D(11) / n:F0} reads {D(12) / n:F0}; BAR1 reads {D(13) / n:F0} writes {D(14) / n:F0}; ");
        sb.Append($"push words {D(21) / n:F0} methods {D(22) / n:F0} tris {D(23) / n:F0} raster batches {D(24) / n:F0}; clock {D(25) / n:F0}; ");
        sb.Append($"process CPU {D(26) / 1000 / n:F2} ms; GC pause {D(27) / 1000 / n:F2} ms, allocated {D(28) / 1048576 / n:F2} MB, gen0/1/2 {D(29)}/{D(30)}/{D(31)}; workers (ms busy / batches):");
        for (int w = 0; w < 16; w++) if (b[56 + w] - a[56 + w] != 0) sb.Append($" w{w} {D(40 + w) * tf:F2}/{D(56 + w) / n:F0}");
        sb.Append($"; frame ends {D(32)} with batches in flight {D(33)}: in flight {D(34) / n:F0} batches a frame, needed first for the text probe {D(35) / n:F0}, for scanout {D(36) / n:F0}; by pixel estimate: in flight {D(37) / n:F0}, text probe {D(38) / n:F0}, scanout {D(39) / n:F0}");
        return sb.ToString();
    }
}
