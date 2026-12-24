// 3dfx Voodoo Graphics: the native triangle's pixels drawn on one ordered worker thread (x86 trickle-down plan, step B2, 2026-12-03).
// The guest CPU writes the triangle command; Triangle() takes the NativeTri snapshot (Voodoo1.Fast.cs) and queues it instead of drawing it.
// One worker draws the queue in order, so the framebuffer gets the same writes in the same order as the synchronous path.
// Everything that reads or changes what a queued triangle uses waits for the queue first (Sync):
//   the picture (RenderInto), LFB reads and writes, fastfill, palette / NCC lookup rebuilds, the fog table,
//   the pixel counters (nopCMD clear, stats reads, the Pixels property), the memory layout (fbiInit1/2), Save / Load / Reset.
// Texture memory writes do not wait: while triangles are queued, the word is queued behind them and stored in order by the worker.
// Status polls, swaps and plain register writes do not wait: they do not touch the framebuffer or the snapshot's arrays.
// The Enhanced card (a shadow pass per triangle) and the old closure path stay synchronous.
// X86_VDOTHREADS=0 turns the worker off (draw on the CPU thread). Frames and states are identical either way.
// The worker is its own background thread (not the thread pool: the JIT compiler's pool work could delay it by the pool's injection time).
// It spins briefly when the queue runs dry, then parks; after 2 s with no triangles it exits, so an idle or dropped machine holds no thread.

using System;
using System.Threading;

namespace NesEmulator.X86;

public sealed partial class Voodoo1
{
    /// <summary>X86_VDOTHREADS: 0 = draw triangles on the CPU thread; anything else (default 1) = one ordered raster worker.</summary>
    internal static readonly int RasterThreads = int.TryParse(Environment.GetEnvironmentVariable("X86_VDOTHREADS"), out int n) ? Math.Max(0, n) : 1;

    private bool Deferred => RasterThreads > 0 && _sfb == null;

    private struct Job { public NativeTri T; public Raster3D.Vertex A, B, C; public int TexP; public uint TexData; public bool TexStore;
        public int CLo, CHi, ALo, AHi; }   // framebuffer bytes the job may write: colour [CLo, CHi), aux [ALo, AHi) (empty when lo >= hi)
    private const int QSize = 4096, QMask = QSize - 1;
    private Job[]? _q;
    private long _qHead, _qTail;   // produced / drawn (the worker owns _qTail, the CPU thread owns _qHead)
    private int _wState;   // WNone: no thread, WRunning: drawing or spinning, WSleeping: parked on _wake
    private const int WNone = 0, WRunning = 1, WSleeping = 2, IdleExitMs = 2000;
    private readonly ManualResetEventSlim _wake = new(false);
    private volatile Exception? _wErr;
    private const int IdleSpins = 4000;   // ~100-200 us of spinning before the worker parks

    /// <summary>A free queue slot for the next triangle (waits while the queue is full). Publish it with <see cref="PublishJob"/>.</summary>
    private ref NativeTri ReserveJob(Raster3D.Vertex a, Raster3D.Vertex b, Raster3D.Vertex c)
    {
        ref var j = ref Reserve();
        j.TexStore = false; j.A = a; j.B = b; j.C = c;
        j.CLo = 0; j.CHi = FbBytes; j.ALo = j.AHi = 0;   // (narrowed by SetWriteRange once the snapshot is filled)
        return ref j.T;
    }

    /// <summary>The bytes a queued triangle can write, from its clip rectangle (no clip: the whole framebuffer). Lets the picture skip waiting for triangles that cannot touch the front buffer.</summary>
    private void SetWriteRange(ref NativeTri t)
    {
        ref var j = ref _q![_qHead & QMask];
        if (!t.Clip) { j.CLo = 0; j.CHi = FbBytes; j.ALo = 0; j.AHi = t.AuxWrite ? FbBytes : 0; return; }
        int rp2 = t.RowPixels * 2;
        int top = Math.Max(0, t.ClipT), bottom = t.ClipB - 1, left = Math.Max(0, t.ClipL), right = t.ClipR - 1;
        if (bottom < top || right < left) { j.CLo = j.CHi = j.ALo = j.AHi = 0; return; }
        long oMin = (long)top * rp2 + left * 2L, oMax = (long)bottom * rp2 + right * 2L + 2;
        j.CLo = (int)Math.Min(FbBytes, t.Dest + oMin); j.CHi = t.RgbWrite || t.Blend ? (int)Math.Min(FbBytes, t.Dest + oMax) : j.CLo;
        if (t.AuxWrite && t.DepthBase >= 0) { j.ALo = (int)Math.Min(FbBytes, t.DepthBase + oMin); j.AHi = (int)Math.Min(FbBytes, t.DepthBase + oMax); }
        else j.ALo = j.AHi = 0;
    }

    /// <summary>Waits until no queued triangle can still write a byte in [lo, hi) (RenderInto: the front buffer rows it shows).</summary>
    private void SyncRange(int lo, int hi, [System.Runtime.CompilerServices.CallerMemberName] string who = "")
    {
        if (_q == null) return;
        long tail = Volatile.Read(ref _qTail), last = -1;
        for (long i = _qHead - 1; i >= tail; i--)
        {
            ref var j = ref _q[i & QMask];
            if (j.TexStore) continue;
            if ((j.CLo < hi && lo < j.CHi) || (j.ALo < hi && lo < j.AHi)) { last = i; break; }
        }
        if (last < 0) { if (DiagSync) Count(who + " (skipped)", 0, 0); ThrowIfFailed(); return; }
        WaitTail(last + 1, who);
    }

    /// <summary>A texture memory word, stored in order behind the queued triangles (they may still read the old texels).</summary>
    private void QueueTexStore(int p, uint data)
    {
        ref var j = ref Reserve();
        j.TexStore = true; j.TexP = p; j.TexData = data;
        PublishJob();
    }

    private ref Job Reserve()
    {
        _q ??= new Job[QSize];
        long head = _qHead;
        if (head - Volatile.Read(ref _qTail) >= QSize)
        {
            long t0 = DiagSync || FrameLogOn ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            if (WaitPark) ParkUntil(head - QSize + 1);   // W3B-B1-dos (X86_VDOWAIT=park)
            else
            {
                var sw = new SpinWait();
                while (head - Volatile.Read(ref _qTail) >= QSize && _wErr == null) sw.SpinOnce(-1);
            }
            if (FrameLogOn) _flFull += System.Diagnostics.Stopwatch.GetTimestamp() - t0;   // QV200 (X86_VDOFRAMELOG)
            if (DiagSync) Count("queue full", 1, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
            ThrowIfFailed();
        }
        return ref _q[head & QMask];
    }

    private void PublishJob()
    {
        Volatile.Write(ref _qHead, _qHead + 1);
        // full fences: pair with the worker's Exchange(state, Sleeping) + head re-read, so a triangle is never left behind a sleeping worker
        int st = Interlocked.CompareExchange(ref _wState, WRunning, WSleeping);
        if (st == WSleeping) _wake.Set();
        else if (st == WNone && Interlocked.CompareExchange(ref _wState, WRunning, WNone) == WNone)
            new Thread(WorkerLoop) { IsBackground = true, Name = "Voodoo raster" }.Start();
    }

    private void WorkerLoop()
    {
        try
        {
            var q = _q!;
            long tail = Volatile.Read(ref _qTail);
            for (;;)
            {
                if (tail == Volatile.Read(ref _qHead))
                {
                    for (int i = 0; i < IdleSpins && tail == Volatile.Read(ref _qHead); i++) Thread.SpinWait(8);
                    if (tail != Volatile.Read(ref _qHead)) continue;
                    _wake.Reset();
                    Interlocked.Exchange(ref _wState, WSleeping);
                    if (tail != Volatile.Read(ref _qHead))
                    {
                        // work arrived: take the running state back (or the producer already did and set the event)
                        Interlocked.CompareExchange(ref _wState, WRunning, WSleeping);
                        continue;
                    }
                    if (_wake.Wait(IdleExitMs)) continue;   // the producer moved us to Running
                    if (Interlocked.CompareExchange(ref _wState, WNone, WSleeping) == WSleeping) return;
                    continue;   // woken right at the timeout
                }
                ref var j = ref q[tail & QMask];
                if (j.TexStore) { StoreTex(j.TexP, j.TexData); Volatile.Write(ref _qTail, ++tail); if (WaitPark) ParkSignal(tail); continue; }
                var k = new NativeSink { V = this, T = j.T };
                long b0 = FrameLogOn ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;   // QV200 (X86_VDOFRAMELOG)
                _pixels += Raster3D.Triangle(j.A, j.B, j.C, ref k);
                if (FrameLogOn) Volatile.Write(ref _flBusy, _flBusy + System.Diagnostics.Stopwatch.GetTimestamp() - b0);
                Reg[RFbiPixelsIn] += k.T.PixelsIn;
                Reg[RFbiPixelsOut] += k.T.PixelsOut;
                j.T = default;   // (drops the slot's array references)
                Volatile.Write(ref _qTail, ++tail);   // release: the pixels and counters above are visible to whoever sees the new tail
                if (WaitPark) ParkSignal(tail);   // W3B-B1-dos (X86_VDOWAIT=park)
            }
        }
        catch (Exception ex)
        {
            _wErr = ex;
            Interlocked.Exchange(ref _wState, WNone);
            if (WaitPark) _drawn.Set();   // W3B-B1-dos (a parked waiter sees the failure at once)
        }
    }

    /// <summary>Waits until every queued triangle is drawn (no-op on the synchronous path). Rethrows a raster worker failure.</summary>
    public void Sync([System.Runtime.CompilerServices.CallerMemberName] string who = "")
    {
        if (_q == null) return;
        WaitTail(_qHead, who);
    }

    private void WaitTail(long target, string who)
    {
        long tail = Volatile.Read(ref _qTail);
        if (tail >= target) { if (DiagSync) Count(who, 0, 0); ThrowIfFailed(); return; }
        long t0 = DiagSync || FrameLogOn ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        if (WaitPark) ParkUntil(target);   // W3B-B1-dos (X86_VDOWAIT=park)
        else
        {
            var sw = new SpinWait();
            while (Volatile.Read(ref _qTail) < target && _wErr == null) sw.SpinOnce(-1);
        }
        if (FrameLogOn) FrameLogWait(who, target - tail, System.Diagnostics.Stopwatch.GetTimestamp() - t0);   // QV200 (X86_VDOFRAMELOG)
        if (DiagSync) Count(who, target - tail, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
        ThrowIfFailed();
    }

    // ---- W3B-B1-dos (x64 megasprint wave 3B, lane B1-dos; reports/B1-dos.md section 4): X86_VDOWAIT=park. Default: nothing below runs.
    // The CPU thread waits for the worker with SpinWait.SpinOnce(-1): it never blocks, it yields in a loop. On a PC with few cores the
    // waiter then shares a core (its second hardware thread) with the worker for the whole wait, and the longer the CPU thread waits
    // (a faster CPU back end = more waiting: the scene is bound by the raster), the slower the worker draws. With park the waiter
    // spins for a short time (PAUSE only), then blocks on an event the worker sets when it passes the waiter's target. What is drawn
    // and when the CPU thread goes on (tail >= target) are the same: frames and states are identical either way.
    internal static readonly bool WaitPark = Environment.GetEnvironmentVariable("X86_VDOWAIT") == "park";
    private static readonly int ParkSpins = int.TryParse(Environment.GetEnvironmentVariable("X86_VDOWAITSPINS"), out int ps) ? Math.Max(0, ps) : 1500;
    private long _waitFor;   // 0 = nobody is parked; else the tail the CPU thread waits for
    private readonly ManualResetEventSlim _drawn = new(false, 0);

    private void ParkUntil(long target)
    {
        for (int i = 0; i < ParkSpins && Volatile.Read(ref _qTail) < target && _wErr == null; i++) Thread.SpinWait(8);
        while (Volatile.Read(ref _qTail) < target && _wErr == null)
        {
            _drawn.Reset();
            Interlocked.Exchange(ref _waitFor, target);                      // (full fence: pairs with ParkSignal's)
            if (Volatile.Read(ref _qTail) < target && _wErr == null) _drawn.Wait(100);
            Interlocked.Exchange(ref _waitFor, 0);
        }
    }

    /// <summary>The worker, after it moved the tail: wake the CPU thread when it is parked for a tail we have reached.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private void ParkSignal(long tail)
    {
        Interlocked.MemoryBarrier();                                         // (the tail's store before the read of _waitFor)
        long w = Volatile.Read(ref _waitFor);
        if (w != 0 && tail >= w) _drawn.Set();
    }

    // ---- QV200 (x64 megasprint, reports/QV200.md): X86_VDOFRAMELOG=FILE, a diagnostic. Default: nothing below runs and no file is made.
    // One line per machine frame (TickFrame): host ms since the first frame, jobs queued in the frame, jobs still queued at the frame
    // boundary, swaps, then the CPU thread's waits for the raster worker in the frame by cause (ms and how often), the jobs the picture
    // waited for, and the worker's drawing time in the frame. Pictures, sound and states are not touched.
    private static readonly string? FrameLogPath = Environment.GetEnvironmentVariable("X86_VDOFRAMELOG");
    internal static readonly bool FrameLogOn = !string.IsNullOrEmpty(FrameLogPath);
    private System.IO.StreamWriter? _flOut;
    private long _flT0, _flHead, _flBusy, _flBusyLast, _flFull, _flRender, _flFill, _flLfb, _flOther, _flRenderJobs;
    private int _flN, _flSwaps, _flRenderN, _flFillN, _flLfbN, _flOtherN;

    private void FrameLogWait(string who, long pending, long ticks)
    {
        if (who == nameof(RenderInto)) { _flRender += ticks; _flRenderN++; _flRenderJobs += pending; }
        else if (who == "Fastfill") { _flFill += ticks; _flFillN++; }
        else if (who == "LfbRead" || who == "LfbWrite") { _flLfb += ticks; _flLfbN++; }
        else { _flOther += ticks; _flOtherN++; }
    }

    private void FrameLogTick()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_flOut == null)
        {
            _flOut = new System.IO.StreamWriter(FrameLogPath!) { AutoFlush = false };
            _flOut.WriteLine("# frame t_ms jobs pending swaps render_ms render_n render_jobs fastfill_ms fastfill_n lfb_ms lfb_n full_ms other_ms other_n worker_ms");
            _flT0 = now; var o = _flOut; AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { o.Flush(); } catch { } };
        }
        double k = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        long busy = Volatile.Read(ref _flBusy), pend = _q == null ? 0 : _qHead - Volatile.Read(ref _qTail);
        _flOut.WriteLine(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{_flN++} {(now - _flT0) * k:F3} {_qHead - _flHead} {pend} {_flSwaps} {_flRender * k:F3} {_flRenderN} {_flRenderJobs} {_flFill * k:F3} {_flFillN} {_flLfb * k:F3} {_flLfbN} {_flFull * k:F3} {_flOther * k:F3} {_flOtherN} {(busy - _flBusyLast) * k:F3}"));
        _flHead = _qHead; _flBusyLast = busy; _flSwaps = 0; _flRenderN = _flFillN = _flLfbN = _flOtherN = 0; _flRender = _flFill = _flLfb = _flFull = _flOther = _flRenderJobs = 0;
    }

    private static void Count(string who, long pending, long ticks)
    {
        lock (SyncStats)
        {
            SyncStats.TryGetValue(who, out var c);
            c.calls++; if (pending > 0) { c.waits++; c.pending += pending; c.ticks += ticks; }
            SyncStats[who] = c;
        }
    }

    private void ThrowIfFailed()
    {
        var e = _wErr;
        if (e != null) throw new InvalidOperationException("Voodoo raster worker failed: " + e.Message, e);
    }

    private static readonly bool DiagSync = Environment.GetEnvironmentVariable("X86_VDOSYNCLOG") == "1";
    private static readonly System.Collections.Generic.Dictionary<string, (long calls, long waits, long pending, long ticks)> SyncStats = new();
    private static readonly int DiagHook = Hook();
    private static int Hook() { if (DiagSync) AppDomain.CurrentDomain.ProcessExit += (_, _) => { foreach (var kv in SyncStats) Console.Error.WriteLine($"vdosync {kv.Key}: calls {kv.Value.calls} waits {kv.Value.waits} pending {kv.Value.pending} wait {kv.Value.ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F0} ms"); }; return 0; }
    /// <summary>True while triangles are queued (a texture store must then queue behind them).</summary>
    private bool Pending => _q != null && Volatile.Read(ref _qTail) != _qHead;

    private uint SyncedReg(int reg) { Sync(); return Reg[reg]; }
}
