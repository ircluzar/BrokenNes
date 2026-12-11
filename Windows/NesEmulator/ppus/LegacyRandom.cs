namespace NesEmulator;

/// <summary>
/// The exact number stream of <c>new System.Random(seed)</c> (.NET's seeded, Knuth subtractive generator), with a state that a savestate
/// can carry. A gimmick core that drew from System.Random could not save where its stream was, so a reloaded state replayed a different
/// pattern (fuzz IDEM replay: PPU_LQ / PPU_ULQ DRAM-skip lines). Same seed, same numbers as before: pictures and goldens do not change.
/// </summary>
public sealed class LegacyRandom
{
    private readonly int[] seedArray = new int[56];
    private int inext, inextp;

    public LegacyRandom(int seed)
    {
        int subtraction = seed == int.MinValue ? int.MaxValue : System.Math.Abs(seed);
        int mj = 161803398 - subtraction;
        seedArray[55] = mj;
        int mk = 1;
        int ii = 0;
        for (int i = 1; i < 55; i++)
        {
            if ((ii += 21) >= 55) ii -= 55;
            seedArray[ii] = mk;
            mk = mj - mk;
            if (mk < 0) mk += int.MaxValue;
            mj = seedArray[ii];
        }
        for (int k = 1; k < 5; k++)
            for (int i = 1; i < 56; i++)
            {
                int n = i + 30;
                if (n >= 55) n -= 55;
                seedArray[i] -= seedArray[1 + n];
                if (seedArray[i] < 0) seedArray[i] += int.MaxValue;
            }
        inextp = 21;
    }

    private int InternalSample()
    {
        int locINext = inext, locINextp = inextp;
        if (++locINext >= 56) locINext = 1;
        if (++locINextp >= 56) locINextp = 1;
        int retVal = seedArray[locINext] - seedArray[locINextp];
        if (retVal == int.MaxValue) retVal--;
        if (retVal < 0) retVal += int.MaxValue;
        seedArray[locINext] = retVal;
        inext = locINext; inextp = locINextp;
        return retVal;
    }

    public double NextDouble() => InternalSample() * (1.0 / int.MaxValue);

    /// <summary>58 ints: the 56-entry table, then the two cursors.</summary>
    public int[] Save() { var s = new int[58]; System.Array.Copy(seedArray, s, 56); s[56] = inext; s[57] = inextp; return s; }
    public void Load(int[]? s) { if (s == null || s.Length != 58) return; System.Array.Copy(s, seedArray, 56); inext = s[56]; inextp = s[57]; }
}
