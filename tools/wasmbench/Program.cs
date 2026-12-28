using System.Diagnostics;
using System.Runtime.InteropServices.JavaScript;
using System.Security.Cryptography;
using System.Text;
using NesEmulator;
using NesEmulator.Systems;

// The bench: what a worker host does each frame (pad, run a frame, take the picture and the sound), timed inside the machine; hashes taken outside the timed part.
public static partial class Bench
{
    public static void Main() { }

    private static NES? nes;
    private static IConsoleSession? gb;
    private static short[] pcm = new short[16384];
    private static float[] pcmF = new float[16384];
    private static readonly bool[] pad = new bool[8];
    private static ulong pictureHash, soundHash;
    private static long soundCount;

    /// <summary>Starts a game. console: nes, gb or gbc. cores: "FIX/FIX/FIX" (cpu/ppu/apu), or "stock" for the Game Boy's own.</summary>
    [JSExport]
    public static string Load(byte[] rom, string console, string cores)
    {
        nes = null; gb = null; pictureHash = soundHash = 14695981039346656037UL; soundCount = 0;
        if (console == "nes")
        {
            var c = cores.Split('/');
            var n = new NES();
            n.LoadROM(rom);
            if (n.IsCrashed()) throw new InvalidOperationException(n.GetCrashInfo());
            if (!n.SetCpuCore(c[0])) throw new InvalidOperationException("no CPU core " + c[0]);
            if (!n.SetPpuCore(c[1])) throw new InvalidOperationException("no PPU core " + c[1]);
            if (!n.SetApuCore(c[2])) throw new InvalidOperationException("no APU core " + c[2]);
            nes = n;
            return $"nes {n.GetCpuCoreId()} {n.GetPpuCoreId()} {n.GetApuCoreId()}";
        }
        var kind = console == "gb" ? ConsoleKind.GameBoy : ConsoleKind.GameBoyColor;
        string Id(CoreSlot s, int i) => cores == "stock" ? CoreCatalog.Default(kind, s) : cores.Split('/')[i];
        gb = ConsoleSessions.Create(kind, rom, Id(CoreSlot.Cpu, 0), Id(CoreSlot.Ppu, 1), Id(CoreSlot.Apu, 2));
        return gb.Description;
    }

    /// <summary>Runs one frame per pad entry (bits: 1 A, 2 B, 4 Select, 8 Start, 16 Up, 32 Down, 64 Left, 128 Right). Returns ms per frame, then the bytes allocated per frame, then the GC count of the run.</summary>
    [JSExport]
    public static double[] Run(int[] pads, bool hash)
    {
        int n = pads.Length;
        var r = new double[n * 2 + 1];
        int gcs = GC.CollectionCount(0);
        double tick = 1000.0 / Stopwatch.Frequency;
        for (int f = 0; f < n; f++)
        {
            int p = pads[f];
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long t0 = Stopwatch.GetTimestamp();
            int got; ReadOnlySpan<byte> picture;
            if (nes != null)
            {
                for (int i = 0; i < 8; i++) pad[i] = (p >> i & 1) != 0;
                nes.SetInput(pad);
                nes.RunFrame();
                got = nes.ActiveApu!.ReadSamples(pcmF);
                picture = nes.GetFrameBuffer();
            }
            else
            {
                gb!.SetPad(0, Buttons(p));
                gb.RunFrame();
                got = gb.ReadSamples(pcm);
                picture = System.Runtime.InteropServices.MemoryMarshal.AsBytes(gb.Frame.AsSpan(0, gb.FrameWidth * gb.FrameHeight));
            }
            long t1 = Stopwatch.GetTimestamp();
            long a1 = GC.GetAllocatedBytesForCurrentThread();
            r[f] = (t1 - t0) * tick; r[n + f] = a1 - a0;
            if (nes != null && nes.IsCrashed()) throw new InvalidOperationException($"crashed at frame {f}: {nes.GetCrashInfo()}");
            if (hash)
            {
                pictureHash = Mix(pictureHash, picture);
                soundHash = Mix(soundHash, nes != null ? System.Runtime.InteropServices.MemoryMarshal.AsBytes(pcmF.AsSpan(0, got)) : System.Runtime.InteropServices.MemoryMarshal.AsBytes(pcm.AsSpan(0, got)));
                soundCount += got;
            }
        }
        r[2 * n] = GC.CollectionCount(0) - gcs;
        return r;
    }

    /// <summary>"picture sound samples" so far.</summary>
    [JSExport]
    public static string Hashes() => $"{pictureHash:x16} {soundHash:x16} {soundCount}";

    /// <summary>SHA-256 of the save state now (the Game Boy's: its payload, before the container's compression).</summary>
    [JSExport]
    public static string StateHash() => Convert.ToHexString(SHA256.HashData(State())).ToLowerInvariant();

    /// <summary>The save state itself, as hashed (to find what differs).</summary>
    [JSExport] public static byte[] StateBytes() => State();

    private static byte[] kept = Array.Empty<byte>();
    private static byte[] State() => nes != null ? Encoding.UTF8.GetBytes(nes.SaveState()) : ((GbSession)gb!).SaveStatePayload();
    [JSExport] public static int KeepState() { kept = nes != null ? Encoding.UTF8.GetBytes(nes.SaveState()) : gb!.SaveState(); return kept.Length; }
    /// <summary>Loads the kept state and starts the picture and sound hashes over.</summary>
    [JSExport] public static void LoadKept() { if (nes != null) nes.LoadState(Encoding.UTF8.GetString(kept)); else gb!.LoadState(kept); RestartHashes(); }
    [JSExport] public static void RestartHashes() { pictureHash = soundHash = 14695981039346656037UL; soundCount = 0; }

    /// <summary>The picture now, as a binary PPM (to see where the script is in the game).</summary>
    [JSExport]
    public static byte[] Picture()
    {
        int w = nes != null ? 256 : gb!.FrameWidth, h = nes != null ? 240 : gb!.FrameHeight;
        var head = Encoding.ASCII.GetBytes($"P6 {w} {h} 255\n"); var o = new byte[head.Length + w * h * 3]; head.CopyTo(o, 0);
        for (int i = 0, d = head.Length; i < w * h; i++)
        {
            if (nes != null) { var fb = nes.GetFrameBuffer(); o[d++] = fb[i * 4]; o[d++] = fb[i * 4 + 1]; o[d++] = fb[i * 4 + 2]; }
            else { uint c = gb!.Frame[i]; o[d++] = (byte)(c >> 16); o[d++] = (byte)(c >> 8); o[d++] = (byte)c; }
        }
        return o;
    }

    private static PadButtons Buttons(int p)
    {
        PadButtons b = 0;
        if ((p & 1) != 0) b |= PadButtons.A; if ((p & 2) != 0) b |= PadButtons.B; if ((p & 4) != 0) b |= PadButtons.Select; if ((p & 8) != 0) b |= PadButtons.Start;
        if ((p & 16) != 0) b |= PadButtons.Up; if ((p & 32) != 0) b |= PadButtons.Down; if ((p & 64) != 0) b |= PadButtons.Left; if ((p & 128) != 0) b |= PadButtons.Right;
        return b;
    }

    // 64-bit multiply-rotate over 8 bytes at a time: every byte and its place count; not cryptographic
    private static ulong Mix(ulong h, ReadOnlySpan<byte> d)
    {
        h = (h ^ (ulong)d.Length) * 1099511628211UL;
        var w = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(d);
        foreach (ulong v in w) { h = (h ^ v) * 0x9E3779B97F4A7C15UL; h ^= h >> 32; }
        foreach (byte v in d[(w.Length * 8)..]) h = (h ^ v) * 1099511628211UL;
        return h;
    }
}
