// Intel 80386 / 80486 core: cross-page superblocks for the block compiler (our own addition, not in tiny386; ticket X86-JIT M1).
//
// X86_SUPERB (default ON since 2026-12-12 at the user's word, X86_SUPERB=0 turns it off; certification A/B still owed; uncertified i3 x10 2026-12-11: warm AoE -3.8%, StarCraft -7.3%, cold and boot neutral, C:/BrokenNes-work/cog/X86-JIT/MODEL.md 8b): a compiled region (I386.Jit.cs) also goes on through direct CALLs into their target, through near jumps onto another
// page, and through the RETs that return to a CALL of the same region. The CALL still pushes, the RET still pops (and its address is compared
// with the region's return sites), every instruction still has its own budget test, clock and faults: only the trip out of the compiled code,
// through Exec1's fetch, and into the next block is left out. 32-bit code with paging on only.
//
// Changing page inside a region does what Peek8 does at that fetch: the TLB must already hold a translation of the target's linear page that
// allows a read at this CPL (no page walk, no fault), it must still be the physical page the region was compiled from, and the CS limit must
// allow the fetch; then the fetch page (_ifLaddr / _ifXaddr) moves on. Anything else leaves the region with the target in NextIp, and Exec1
// fetches it as always. So while instruction k runs, the cached fetch page is k's own page, as everywhere else in the compiler.
//
// The code-change test: a region on several pages cannot compare a store with one address range. A store that hits a marked code line
// (StMem's own test) sets a local; after the instruction the region's bytes are compared (JCodeSame) and it leaves when they changed.

using System.Runtime.CompilerServices;

namespace NesEmulator.X86;

public sealed partial class I386
{
    private static readonly bool SuperB = Environment.GetEnvironmentVariable("X86_SUPERB") != "0";
    /// <summary>X86_SUPERBMAX: the most instructions in a region that follows calls.</summary>
    private static readonly int SuperMax = int.TryParse(Environment.GetEnvironmentVariable("X86_SUPERBMAX"), out int sm) ? Math.Clamp(sm, 8, 400) : 128;
    /// <summary>Superblock statistics: regions built as superblocks, the pages / followed calls / return edges in them.</summary>
    public long SuperRegions, SuperPages, SuperCalls, SuperRets;
    public string SuperStat() => $"superb: regions {SuperRegions} of {JitPosted} pages {SuperPages} calls {SuperCalls} ret-edges {SuperRets} max-il {SuperMaxIl} cut {JitShrunk}" + (SuperTier ? $" asks {SuperAsks} none {SuperNone} dropped {SuperDropped}" : "");
    public static int SuperMaxIl;

    /// <summary>Tests: this core never runs compiled code (the reference of a lockstep run in one process).</summary>
    public void InterpretOnly() => _interp = true;

    /// <summary>What a region that spans calls / pages adds to its instruction list (all by instruction index, after the sort by address).</summary>
    private sealed class SuperInfo
    {
        public uint[] D = Array.Empty<uint>();        // the instruction's Ip - the region start's Ip = its physical address + D
        public int[] CallTo = Array.Empty<int>();     // a followed CALL: the instruction it goes to, else -1
        public int[][] RetTo = Array.Empty<int[]>();  // a RET: the return sites in the region it may go back to
        public Dictionary<uint, int> At = new();      // Ip offset -> instruction
        /// <summary>The same region with only these instructions (their old indices, in order).</summary>
        public SuperInfo Take(int[] at)
        {
            var to = new Dictionary<int, int>(); for (int i = 0; i < at.Length; i++) to[at[i]] = i;
            var s = new SuperInfo { D = Array.ConvertAll(at, k => D[k]), CallTo = Array.ConvertAll(at, k => CallTo[k] >= 0 && to.TryGetValue(CallTo[k], out int j) ? j : -1),
                RetTo = Array.ConvertAll(at, k => RetTo[k].Where(to.ContainsKey).Select(x => to[x]).ToArray()) };
            foreach (var (ip, k) in At) if (to.TryGetValue(k, out int j)) s.At[ip] = j;
            return s;
        }
    }

    /// <summary>The physical address of linear address <paramref name="la"/> if the next fetch there would hit the TLB and cache its page
    /// (Peek8, without a page walk or a fault), else FFFFFFFF.</summary>
    private uint SuperPhys(uint la)
    {
        uint lp = la >> 12; int e = TlbIdx(lp);
        if (_tlbLpgno[e] != lp || PteLookup[_tlbLookup[e] * 4 + (Cpl == 3 ? 2 : 0)] != 0) return 0xffffffff;
        uint pa = _tlbXaddr[e] ^ la;
        if (MemSize <= 4096 || pa >= MemSize - 4096 || InIoMem(pa) || InIoMem(pa + 16)) return 0xffffffff;
        return pa;
    }

    /// <summary>Changing page in a superblock when the read tag is not set (the page was only ever fetched from): set it when the TLB entry allows a read.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool JCross(uint la)
    {
        if (SuperPhys(la) == 0xffffffff) return false;
        _tlbTag[(Cpl == 3 ? 2 * TlbSize : 0) + TlbIdx(la >> 12)] = la >> 12;
        return true;
    }

    /// <summary>Is a call / jump target worth a place in this region: it has compiled code, waits for it, or is well on the way to it.</summary>
    private bool SuperWarm(uint pa)
    {
        int ji = JitIndex(pa);
        ref var e = ref _je[ji];
        return e.Used && e.Start == pa && !e.Failed && (_jcd[ji] != null || e.Pending || e.Visits >= JitHot / 4);
    }

    /// <summary>The region of <paramref name="start"/> (at offset <paramref name="ip"/> of CS, its page in the TLB) with its calls and cross-page jumps followed. Fills <paramref name="found"/>
    /// as JitCompile's own walk does; null when nothing was followed (a plain region: compiled as always).</summary>
    private SuperInfo? SuperGather(uint start, uint ip, bool pg, List<(uint pa, DEntry e)> found, ref bool anyCompiled)
    {
        uint lin0 = SegBase[SEG_CS] + ip;
        var dOf = new Dictionary<uint, uint> { [start >> 12] = 0u - start };   // physical page -> D
        var seen = _jcSeen; var fall = _jcFall;
        var todo = new Queue<uint>(); todo.Enqueue(start);
        var edges = new Queue<(uint from, uint to, bool call)>();   // from: the instruction's physical address; to: the target's Ip offset
        var calls = new List<(uint pa, uint to, uint ret)>();
        int crossed = 0;
        for (;;)
        {
            while (todo.Count > 0 && found.Count < SuperMax)
            {
                uint pa = todo.Dequeue();
                if (!seen.Add(pa)) continue;
                if (JitSeenOnly && pa != start && !JitSeen(pa, pg) && !(JitSeqSkip && fall.Contains(pa))) { if (JitStats) JitUnseenCut++; continue; }
                if ((pa & 0xfff) >= 4096 - 16 || pa + 32 >= MemSize) continue;
                uint d = dOf[pa >> 12];
                var e = new DEntry();
                DcDecode(ref e, pa);
                if (e.Kind == DK_SLOW) continue;
                uint end = pa + e.Len;
                if (e.Kind == DK_MOVRI && e.Bits == 32 && e.Len >= 5 && JitLiveImm(end - 4)) { e.Live = true; JitLiveImms++; }
                if (JitFoldsAt(e, end)) { e.Folds = true; e.FoldNb = (byte)U8(end); e.FoldRel = Sext8(U8(end + 1)); }
                found.Add((pa, e)); if (e.Kind != DK_INTERP) anyCompiled = true;
                void Near(uint to)
                {   // (physical addresses go on only inside the page)
                    if (to >> 12 == pa >> 12) todo.Enqueue(to); else edges.Enqueue((pa, to + d, false));
                }
                if (e.Kind is not (DK_JMP or DK_CALL or DK_RET) && !(e.Kind == DK_INTERP && e.Op == 1))
                {
                    if (end >> 12 == pa >> 12) { todo.Enqueue(end); if (JitSeqJcc || e.Kind != DK_JCC && !e.Folds) fall.Add(end); }
                }
                if (e.Kind is DK_JMP or DK_JCC) Near(end + e.Imm);
                if (e.Folds) Near(end + 2 + e.FoldRel);
                if (e.Kind == DK_CALL && !e.O16) edges.Enqueue((pa, end + d + e.Imm, true));
            }
            if (edges.Count == 0 || found.Count >= SuperMax) break;
            var (from, to2, call) = edges.Dequeue();
            uint tp = SuperPhys(lin0 + to2);
            if (tp == 0xffffffff || (tp & 0xfff) >= 4096 - 16 || !JitSeen(tp, pg) || !SuperWarm(tp)) continue;
            if (dOf.TryGetValue(tp >> 12, out uint dt)) { if (dt != to2 - tp) continue; }   // (one physical page at two linear addresses: only the first)
            else { if (dOf.Count >= 16) continue; dOf[tp >> 12] = to2 - tp; }
            crossed++;
            todo.Enqueue(tp);
            if (!call) continue;
            var ce = found.Find(x => x.pa == from).e;
            uint ret = from + ce.Len;
            calls.Add((from, to2, ret + dOf[from >> 12]));
            if (ret >> 12 == from >> 12) todo.Enqueue(ret);
        }
        if (crossed == 0) return null;
        JitOrder(found);
        found.Sort((x, y) => x.pa.CompareTo(y.pa));
        return SuperLink(found, dOf, calls);
    }

    /// <summary>The second half of it, from the instructions by address, their pages' D and the followed CALLs: where each CALL goes and each RET may return.</summary>
    private SuperInfo SuperLink(List<(uint pa, DEntry e)> found, Dictionary<uint, uint> dOf, List<(uint pa, uint to, uint ret)> calls)
    {
        int n = found.Count;
        var si = new SuperInfo { D = new uint[n], CallTo = new int[n], RetTo = new int[n][] };
        var rets = new List<int>?[n];
        for (int k = 0; k < n; k++) { si.D[k] = dOf[found[k].pa >> 12]; si.CallTo[k] = -1; si.At[found[k].pa + si.D[k]] = k; }
        var pages = new HashSet<uint>(); foreach (var f in found) pages.Add(f.pa >> 12);
        var retOf = new Dictionary<int, uint>();
        foreach (var (pa, to, ret) in calls)
            if (si.At.TryGetValue(to, out int j) && si.At.TryGetValue(pa + dOf[pa >> 12], out int k)) { si.CallTo[k] = j; retOf[k] = ret; SuperCalls++; }
        // the RETs each followed call can come back through: walk its target without going into further calls (over them, to their return sites)
        var mark = new int[n]; int stamp = 0; var st = new Stack<int>();
        foreach (var (k, ret) in retOf)
        {
            if (!si.At.TryGetValue(ret, out int rj)) continue;
            stamp++; st.Push(si.CallTo[k]);
            while (st.Count > 0)
            {
                int i = st.Pop();
                if (mark[i] == stamp) continue;
                mark[i] = stamp;
                var e = found[i].e; uint vo = found[i].pa + si.D[i], end = vo + e.Len;
                void Go(uint v) { if (si.At.TryGetValue(v, out int x)) st.Push(x); }
                if (e.Kind == DK_RET)
                {
                    var l = rets[i] ??= new List<int>();
                    if (!e.O16 && l.Count < 4 && !l.Contains(rj)) { l.Add(rj); SuperRets++; }
                    continue;
                }
                if (e.Kind == DK_CALL) { if (retOf.TryGetValue(i, out uint r2)) Go(r2); continue; }
                if (e.Kind != DK_JMP && !(e.Kind == DK_INTERP && e.Op == 1)) Go(end);
                if (e.Kind is DK_JMP or DK_JCC) Go(end + e.Imm);
                if (e.Folds) Go(end + 2 + e.FoldRel);
            }
        }
        for (int k = 0; k < n; k++) si.RetTo[k] = rets[k]?.ToArray() ?? Array.Empty<int>();
        SuperRegions++; SuperPages += pages.Count;
        return si;
    }

    // ---- tier-up: a normal block first, the superblock only for what is proven hot, on the background compiler's spare time
    /// <summary>X86_SUPERTIER=1 (opt-in, the first step of a background optimiser; it did NOT win, DIAMOND 2026-12-11 interleaved x5: AoE warm -0.4% vs off
    /// where at-once gave -4.0%, cold +3.5% AoE / +3.7% Win98 boot; with X86_SUPERBUSY=4 warm -3.7% / -7.0% but cold +1.3..2.8%): a region is compiled as without X86_SUPERB; the block that runs at the end of a batch gets a tick (a sample in proportion to the
    /// instructions it runs, nothing is counted at its entry); with X86_SUPERHOT ticks the superblock from its start is compiled, at most
    /// X86_SUPERPEND at a time and only when no normal region waits. The block keeps running until the superblock takes its place.</summary>
    private static readonly bool SuperTier = SuperB && Environment.GetEnvironmentVariable("X86_SUPERTIER") == "1";
    private static readonly int SuperHot = int.TryParse(Environment.GetEnvironmentVariable("X86_SUPERHOT"), out int sh) ? Math.Max(1, sh) : 64;
    /// <summary>X86_SUPERBUSY: a region asked for while fewer regions than this wait for the background compiler is gathered as a superblock at once
    /// (no normal block first); with the compiler this far behind (a boot, a game's first seconds) it is a normal one, which tiers up later.
    /// 0: always tier up.</summary>
    private static readonly int SuperBusy = int.TryParse(Environment.GetEnvironmentVariable("X86_SUPERBUSY"), out int sbz) ? Math.Max(0, sbz) : 4;
    private static readonly int SuperPendMax = int.TryParse(Environment.GetEnvironmentVariable("X86_SUPERPEND"), out int spn) ? Math.Max(1, spn) : 1;
    private int _superPend;
    public long SuperAsks, SuperNone, SuperDropped;

    /// <summary>Between two batches: a tick for the block that ran last.</summary>
    private void SuperSample()
    {
        var c = _jitCur;
        if (c == null || c.Super || c.Want || !c.Pg || c.C16) return;
        if (++c.Heat >= SuperHot << c.Asked && c.Asked < 4) c.Want = true;
    }

    /// <summary>The CPU is about to run block <paramref name="code"/> from its instruction <paramref name="k"/> (Ip) and the block has earned a superblock: ask for it.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void SuperAsk(JitCode code, int k)
    {
        code.Want = false;
        if (_superPend >= SuperPendMax) { code.Heat -= 1 + code.Heat / 8; return; }   // (the compiler has one: again a few ticks later, so the hottest comes first)
        code.Heat = 0; code.Asked++; SuperAsks++;
        if (!JitSame(code)) return;
        uint start = code.Start, ip = Ip - (code.Addrs[k] - start);   // (a normal block is on one page)
        var found = _jcFound; found.Clear(); _jcSeen.Clear(); _jcFall.Clear();
        bool any = false;
        var sup = SuperGather(start, ip, code.Pg, found, ref any);
        if (sup == null || !any) { SuperNone++; return; }
        JitBuild(start, start | 1UL << 33, code.Pg, found, sup, true);
    }
}
