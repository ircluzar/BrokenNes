using SnesOverlay = BrokenNes2.Instruments.SnesOverlay;

namespace BrokenNes2;

/// <summary>
/// A copy of a SNES game's sound memory taken when Instrument Runaway starts: the 64 KB of audio RAM (where the game's BRR samples, its sample
/// directory and its echo buffer live) and the 128 S-DSP registers. Immutable once made; every instance plays from its own working copy.
/// </summary>
public sealed class SpcSnapshot
{
    public const int AramSize = 0x10000, DspSize = 128;
    public readonly byte[] Aram = new byte[AramSize];
    public readonly byte[] Dsp = new byte[DspSize];

    /// <summary>Per-sample settings added by an instrument edit (envelope, tuning, volumes, flags, "pinned" samples): null for a game's own sound memory, which then plays exactly as it always did. See <see cref="SnesOverlay"/>.</summary>
    public readonly SnesOverlay? Overlay;

    public SpcSnapshot(byte[] aram, byte[] dsp, SnesOverlay? overlay = null)
    {
        Array.Copy(aram, Aram, Math.Min(aram.Length, AramSize));
        Array.Copy(dsp, Dsp, Math.Min(dsp.Length, DspSize));
        Overlay = overlay;
        Instruments();      // (the list of samples is worked out now, on the thread that makes the snapshot: the first note on the audio thread must not have to)
    }

    /// <summary>What the game's sound driver was heard doing with its instruments just before the capture (see <see cref="SpcRecipe"/>); empty when nothing was listened to. Set once, by the capture, before the snapshot is handed out. A copy made by <see cref="WithOverlay"/> keeps them.</summary>
    public SpcRecipe[] Recipes { get => recipes; set { recipes = value ?? []; instruments = null; } }
    private SpcRecipe[] recipes = [];
    /// <summary>A line for the window: what the listening found (or why it found nothing).</summary>
    public string ListenNote { get; set; } = "";
    /// <summary>SNES instrument management (2026-12-03): every note the S-DSP write log saw in the listening window before the freeze (<see cref="SpcRecipes.ListenWindowSeconds"/>, the same window the game voices
    /// come from): what a rip reads the envelope, root, balance and a software GAIN ramp from (<see cref="Instruments.SnesRip"/>). Not saved with the project; empty after a reopen (a rip then reads the game voices).</summary>
    public IReadOnlyList<SpcRecipes.SpcNote> ListenNotes { get => listenNotes; set { listenNotes = value ?? []; instruments = null; uses = null; } }
    private IReadOnlyList<SpcRecipes.SpcNote> listenNotes = [];
    /// <summary>The key-on summary per sample of <see cref="ListenNotes"/> (made once, on first use); a test may set its own. Null when nothing was listened to.</summary>
    public IReadOnlyDictionary<int, Instruments.SrcnUse>? Uses { get => uses ??= listenNotes.Count > 0 ? global::BrokenNes2.Instruments.SnesRip.Summarise(listenNotes) : null; set => uses = value; }
    private IReadOnlyDictionary<int, Instruments.SrcnUse>? uses;
    /// <summary>The seconds the listening window covered (0: not listened to).</summary>
    public double ListenSeconds { get; set; }

    /// <summary>A copy with another overlay (null removes it); the sound memory is copied.</summary>
    public SpcSnapshot WithOverlay(SnesOverlay? overlay) => new(Aram, Dsp, overlay) { Recipes = Recipes, ListenNote = ListenNote, ListenNotes = ListenNotes, Uses = uses, ListenSeconds = ListenSeconds };

    /// <summary>Where the game's sample directory is (the DSP's DIR register is the page): 4 bytes per sample, start and loop address.</summary>
    public int DirectoryBase => Dsp[0x5D] * 0x100;

    public int SampleStart(int srcn) => Entry(srcn, 0);
    public int SampleLoop(int srcn) => Entry(srcn, 2);

    private int Entry(int srcn, int offset)
    {
        int a = (DirectoryBase + (srcn & 0xFF) * 4 + offset) & 0xFFFF;
        return Aram[a] | (Aram[(a + 1) & 0xFFFF] << 8);
    }

    /// <summary>One instrument found in the game's sample table: its slot, where its BRR data starts and loops, its length in 9-byte blocks (16 samples
    /// each, so half a millisecond), whether it loops, and whether one of the game's eight voices is playing it right now.</summary>
    public readonly record struct SampleInfo(int Slot, int Start, int Loop, int Blocks, bool Loops, bool Sounding)
    {
        public double Milliseconds => Blocks * 0.5;
    }

    private SampleInfo[]? instruments;

    /// <summary>The instruments the game has loaded, read from its sample table: from the first slot that holds a well-formed sample, on, until a slot
    /// that does not. "Well-formed" means a chain of BRR blocks (range 12 or less) that ends with an end block, and a loop point on a block boundary
    /// inside it. It is a good guess, not a certainty: a table is only 4-byte entries, and other data can look like a sample.</summary>
    public IReadOnlyList<SampleInfo> Instruments()
    {
        if (instruments != null) return instruments;
        var list = new List<SampleInfo>();
        for (int slot = 0; slot < 256; slot++)
        {
            int blocks; bool loops;
            // a sample the user edited is "pinned": listed and playable as long as it is there, even when the edit broke its BRR (a header out of range, no end block): the DSP plays whatever is there
            if (Overlay != null && Overlay.IsPinned(slot) && SampleStart(slot) + Overlay.At(Overlay.IndexOf(slot)).Blocks * 9 <= AramSize) { blocks = Overlay.At(Overlay.IndexOf(slot)).Blocks; loops = PinnedLoops(slot, blocks); }
            else if (!TryParse(slot, out blocks, out loops)) { if (list.Count > 0) break; else continue; }
            bool sounding = false;
            for (int v = 0; v < 8; v++) if (Dsp[v * 16 + 4] == slot && Dsp[v * 16 + 8] != 0) sounding = true;
            list.Add(new SampleInfo(slot, SampleStart(slot), SampleLoop(slot), blocks, loops, sounding));
        }
        // 2026-12-03: a sample the game was heard playing (a voice holds it, a recipe or the listen window keyed it) is listed even past a gap in the directory (A Link to the Past's 10 and 13 were not)
        var heard = new SortedSet<int>();
        for (int v = 0; v < 8; v++) if (Dsp[v * 16 + 8] != 0 || (Dsp[0x4C] >> v & 1) != 0) heard.Add(Dsp[v * 16 + 4]);
        foreach (var r in Recipes) heard.Add(r.Srcn & 0xFF);
        foreach (var n in listenNotes) heard.Add(n.Recipe.Srcn & 0xFF);
        foreach (int slot in heard)
        {
            if (list.Any(i => i.Slot == slot) || !TryParseHeard(slot, out int blocks, out bool loops)) continue;
            bool sounding = false;
            for (int v = 0; v < 8; v++) if (Dsp[v * 16 + 4] == slot && Dsp[v * 16 + 8] != 0) sounding = true;
            list.Add(new SampleInfo(slot, SampleStart(slot), SampleLoop(slot), blocks, loops, sounding));
        }
        list.Sort((a, b) => a.Slot.CompareTo(b.Slot));
        return instruments = list.ToArray();
    }

    /// <summary>Whether a pinned sample loops: its last block's header has both the loop and the end flag.</summary>
    private bool PinnedLoops(int srcn, int blocks)
    {
        int last = SampleStart(srcn) + (blocks - 1) * 9;
        return last >= 0 && last < AramSize && (Aram[last] & 3) == 3;
    }

    private bool TryParse(int srcn, out int blocks, out bool loops)
    {
        blocks = 0; loops = false;
        int start = SampleStart(srcn);
        if (start < 0x0100 || start + 9 > 0xFFC0 || DirectoryBase + (srcn & 0xFF) * 4 + 3 >= AramSize) return false;
        int a = start;
        while (blocks < 4096 && a + 9 <= 0xFFC0)
        {
            byte h = Aram[a];
            if ((h >> 4) > 12) return false;
            blocks++;
            if ((h & 1) != 0)
            {
                loops = (h & 2) != 0;
                if (!loops) return true;
                int loopAt = SampleLoop(srcn);
                return loopAt >= start && loopAt <= a && (loopAt - start) % 9 == 0;
            }
            a += 9;
        }
        return false;
    }

    /// <summary>The sample in one directory slot when it is well-formed (the rule of <see cref="Instruments"/>), whether or not the list reaches it: the list stops at the first slot that is not a sample, but a game can key
    /// a sample past such a gap (A Link to the Past), or one with a block of shift 13-15, which the list's rule takes for garbage (Super Buster Bros.' most played sample; the S-DSP plays such blocks as 0 / -2048). Null when the slot holds no well-formed sample. (SNES instrument management, 2026-12-03: a rip of a sample the game played.)</summary>
    public SampleInfo? SampleAt(int srcn)
    {
        foreach (var i in Instruments()) if (i.Slot == srcn) return i;
        if (srcn is < 0 or > 255 || !TryParseHeard(srcn, out int blocks, out bool loops)) return null;
        bool sounding = false;
        for (int v = 0; v < 8; v++) if (Dsp[v * 16 + 4] == srcn && Dsp[v * 16 + 8] != 0) sounding = true;
        return new SampleInfo(srcn, SampleStart(srcn), SampleLoop(srcn), blocks, loops, sounding);
    }

    /// <summary>The looser reading for a sample the game was heard playing: any range nibble (the S-DSP plays 13-15 too), and a loop pointer outside the sample (the DSP jumps there) counts as a sample that loops elsewhere.</summary>
    private bool TryParseHeard(int srcn, out int blocks, out bool loops)
    {
        if (TryParse(srcn, out blocks, out loops)) return true;
        blocks = 0; loops = false;
        int start = SampleStart(srcn);
        if (start < 0x0100 || start + 9 > 0xFFC0 || DirectoryBase + (srcn & 0xFF) * 4 + 3 >= AramSize) return false;
        for (int a = start; blocks < 4096 && a + 9 <= 0xFFC0; a += 9)
        {
            blocks++;
            if ((Aram[a] & 1) != 0) { loops = (Aram[a] & 2) != 0; return true; }
        }
        blocks = 0;
        return false;
    }

    /// <summary>A slot that holds a sample (one of <see cref="Instruments"/>).</summary>
    public bool HasSample(int srcn)
    {
        // plain loops over the cached array: this is called from the audio thread (every note, every block), where a LINQ closure or an interface enumerator would allocate
        Instruments();
        var list = instruments!;
        for (int k = 0; k < list.Length; k++) if (list[k].Slot == srcn) return true;
        return false;
    }

    /// <summary>The instrument an instance with this slot setting plays: the slot itself when the game has a sample there, otherwise the one the game
    /// was playing when it froze, otherwise the first one found. (A new instance starts on slot 0, which many games do not use.)</summary>
    public int Resolve(int srcn)
    {
        Instruments();
        var list = instruments!;
        if (list.Length == 0 || HasSample(srcn)) return srcn;
        for (int k = 0; k < list.Length; k++) if (list[k].Sounding) return list[k].Slot;
        return list[0].Slot;
    }

    /// <summary>The envelope the game has set on a voice playing this sample number (ADSR1, ADSR2, GAIN), if one of its eight voices has it.</summary>
    public bool TryEnvelope(int srcn, out byte adsr1, out byte adsr2, out byte gain)
    {
        // an envelope the user set on this sample wins over the game's
        if (Overlay != null)
        {
            int oi = Overlay.IndexOf(srcn);
            if (oi >= 0 && (Overlay.At(oi).Flags & SnesOverlay.HasEnv) != 0)
            {
                adsr1 = Overlay.At(oi).Adsr1; adsr2 = Overlay.At(oi).Adsr2; gain = Overlay.At(oi).Gain;
                return true;
            }
        }
        return TryGameEnvelope(srcn, out adsr1, out adsr2, out gain);
    }

    /// <summary>Whether a sample is well-formed by the rule the sampler's list uses (see <see cref="Instruments"/>), and how long it is.</summary>
    public bool WellFormed(int srcn, out int blocks, out bool loops) => TryParse(srcn, out blocks, out loops);

    /// <summary>The envelope of a game voice that used the sample, ignoring any edit.</summary>
    public bool TryGameEnvelope(int srcn, out byte adsr1, out byte adsr2, out byte gain)
    {
        // a voice counts only if the game has set an envelope on it (ADSR on, or a gain): the all-zero registers of a voice it never used would
        // silence the instrument. A voice that is sounding right now (envelope above zero) is preferred.
        int best = -1;
        for (int v = 0; v < 8; v++)
        {
            int r = v * 16;
            if (Dsp[r + 4] != srcn || !HasSample(srcn)) continue;
            if ((Dsp[r + 5] & 0x80) == 0 && Dsp[r + 7] == 0) continue;
            if (best < 0 || (Dsp[r + 8] != 0 && Dsp[best * 16 + 8] == 0)) best = v;
        }
        if (best >= 0)
        {
            adsr1 = Dsp[best * 16 + 5]; adsr2 = Dsp[best * 16 + 6]; gain = Dsp[best * 16 + 7];
            return true;
        }
        adsr1 = adsr2 = gain = 0;
        return false;
    }

    /// <summary>A snapshot with one looping square-wave sample (sample number 0, 2 kHz at pitch $1000), for tests.</summary>
    public static SpcSnapshot TestSample()
    {
        var aram = new byte[AramSize];
        var dsp = new byte[DspSize];
        dsp[0x5D] = 0x01;                                            // directory at $0100
        aram[0x100] = 0x00; aram[0x101] = 0x02; aram[0x102] = 0x00; aram[0x103] = 0x02;   // sample 0 starts and loops at $0200
        aram[0x200] = 0x93;                                          // BRR block: range 9, filter 0, loop + end
        for (int i = 0; i < 4; i++) aram[0x201 + i] = 0x77;          // eight samples high ...
        for (int i = 4; i < 8; i++) aram[0x201 + i] = 0x99;          // ... eight samples low: 16 samples per cycle
        dsp[0x0C] = dsp[0x1C] = 0x7F;                                // master volume
        dsp[0x6C] = 0x20;                                            // echo writes off
        return new SpcSnapshot(aram, dsp);
    }

    /// <summary>Layout B's Runaway tree check: slot 0 the looping square of <see cref="TestSample"/> (a Sample), slot 1 the same bytes at another address (a duplicate: folded into slot 0),
    /// slot 2 a 10-block one-shot (5 ms: a Drum), slot 3 a 1000-block one-shot (500 ms: a Sound effect).</summary>
    public static SpcSnapshot TreeTestSample()
    {
        var s = TestSample();
        var aram = s.Aram;
        void Dir(int slot, int start, int loop) { int a = 0x100 + slot * 4; aram[a] = (byte)start; aram[a + 1] = (byte)(start >> 8); aram[a + 2] = (byte)loop; aram[a + 3] = (byte)(loop >> 8); }
        Dir(1, 0x0300, 0x0300);
        Array.Copy(aram, 0x200, aram, 0x300, 9);
        void OneShot(int slot, int start, int blocks, int seed)
        {
            Dir(slot, start, start);
            uint x = (uint)seed;
            for (int b = 0; b < blocks; b++)
            {
                aram[start + b * 9] = (byte)(b == blocks - 1 ? 0x91 : 0x90);       // range 9, filter 0; the last block ends the sample, no loop
                for (int k = 1; k < 9; k++) { x = x * 1103515245 + 12345; aram[start + b * 9 + k] = (byte)(x >> 16); }
            }
        }
        OneShot(2, 0x0400, 10, 7);
        OneShot(3, 0x1000, 1000, 11);
        return new SpcSnapshot(aram, s.Dsp);         // (a new snapshot: the sample list is worked out in the constructor)
    }

    // ---- saved with the project: [aram][dsp] ----
    public byte[] ToBytes()
    {
        var b = new byte[AramSize + DspSize];
        Aram.CopyTo(b, 0);
        Dsp.CopyTo(b, AramSize);
        return b;
    }

    public static SpcSnapshot? FromBytes(byte[] b) => b.Length == AramSize + DspSize ? new SpcSnapshot(b.AsSpan(0, AramSize).ToArray(), b.AsSpan(AramSize).ToArray()) : null;
}
