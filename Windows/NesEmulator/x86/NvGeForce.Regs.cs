// GeForce BAR0 register store: what a SortedDictionary<uint, uint> held, as 4 KB pages of 32-bit words (BAR0 is 16 MB) plus a "was written"
// bit per word, so the pusher's and the method path's register reads are an array load instead of a tree walk. A key that does not fit
// (unaligned, or past BAR0) goes to a sorted fallback. The save state lists exactly the keys written, in key order, as before.
using System.Collections.Generic;

namespace NesEmulator.X86;

public sealed partial class NvGeForce
{
    private sealed class RegStore
    {
        private sealed class Page { public readonly uint[] V = new uint[1024]; public readonly ulong[] Set = new ulong[16]; }
        private readonly Page?[] _pages = new Page?[Bar0Size >> 12];
        private readonly SortedDictionary<uint, uint> _odd = new();
        public int Count { get; private set; }

        private static bool Fits(uint a) => (a & 3) == 0 && a < Bar0Size;

        public uint Get(uint a)
        {
            if (Fits(a)) { var p = _pages[a >> 12]; return p == null ? 0 : p.V[(a & 0xfff) >> 2]; }
            return _odd.TryGetValue(a, out var v) ? v : 0;
        }

        public uint this[uint a]
        {
            get => Get(a);
            set
            {
                if (!Fits(a)) { if (!_odd.ContainsKey(a)) Count++; _odd[a] = value; return; }
                var p = _pages[a >> 12] ??= new Page();
                int i = (int)(a & 0xfff) >> 2;
                p.V[i] = value;
                ref ulong b = ref p.Set[i >> 6]; ulong bit = 1ul << (i & 63);
                if ((b & bit) == 0) { b |= bit; Count++; }
            }
        }

        public void Clear() { System.Array.Clear(_pages); _odd.Clear(); Count = 0; }

        /// <summary>Every written key and value in key order.</summary>
        public List<KeyValuePair<uint, uint>> Entries()
        {
            var l = new List<KeyValuePair<uint, uint>>(Count);
            for (int pi = 0; pi < _pages.Length; pi++)
            {
                var p = _pages[pi]; if (p == null) continue;
                for (int w = 0; w < p.Set.Length; w++)
                    for (ulong b = p.Set[w]; b != 0; b &= b - 1)
                    {
                        int i = w * 64 + System.Numerics.BitOperations.TrailingZeroCount(b);
                        l.Add(new((uint)pi << 12 | (uint)(i << 2), p.V[i]));
                    }
            }
            if (_odd.Count != 0) { l.AddRange(_odd); l.Sort((x, y) => x.Key.CompareTo(y.Key)); }
            return l;
        }
    }
}
