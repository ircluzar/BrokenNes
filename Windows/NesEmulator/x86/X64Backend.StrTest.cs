// x64 megasprint, lane L5B: the string forms' own differential test (tools/x64str runs it: I386.X64StrTest).
//
// Two CPUs in one process, the same program on both: one on the interpreter (SetArm("interp"): the ground truth), one on the process
// backend (X86_BACKEND=x64, which tools/x64str sets before the emulator loads). The program is a loop over a table of operand rows
// around ONE string instruction (a form: kind x REP prefix x element size x address size x segment override); the rows put eSI / eDI /
// eCX / eAX / EFLAGS at page edges, overlaps, aliased pages, 16-bit offset wraps, segment limits, a page that is not present, a
// read-only page, the device window and a function that is compiled and called every round (stores onto code lines). Both CPUs run the
// same batches of instructions (1..40, an interrupt before one in six); after every batch the architectural digest (registers, flags,
// segments, clock, FPU ...) must be equal, at the end all of RAM and the device log.
// What the x64 arm really ran natively is printed from the backend's own counters (a test that silently ran IL would show 0 there).
//
// Nothing here runs unless the tool calls it.

using System.Text;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    /// <summary>tools/x64str: seeds=N first=S kind=movs|cmps|lods|scas|stos|all rep=0|1|2|any a16=0|1|any rows=N verbose. Returns the number of programs that differ (capped at 100), 64 = the x64 arm is not available.</summary>
    public static int X64StrTest(string[] args) => StrTests.Run(args);

    private static class StrTests
    {
        private const int MemSize = 0x200000;
        private const uint Gdt = 0x1000, Idt = 0x2000, Stubs = 0x3000, Sys = 0x7000, IrqCnt = 0x7100, RowCnt = 0x7200, Low = 0x8000, Pd = 0x12000, Pt = 0x13000,
            Code = 0x20000, Victim = 0x21000, SledAt = Victim + 0x100, SledLen = 0xC0, Rows = 0x30000, Log = 0x38000,
            Data = 0x40000, DataEnd = 0x7F000, StackTop = 0x8F000, DevWin = 0xA0000, Far = 0x100000, FarEnd = 0x1E0000, SledSrc = 0x1E0000, SledSrcEnd = 0x1F0000,
            AliasLin = 0x300000, AliasPhys = 0x50000, RoLin = 0x310000, RoPhys = 0x60000;
        private static readonly string[] Kinds = { "movs", "cmps", "lods", "scas", "stos" };
        private static readonly int[] Opc = { 0xA4, 0xA6, 0xAC, 0xAE, 0xAA };

        private sealed class Bus : IX86Bus
        {
            public bool Dev; public int Irqs;
            public readonly byte[] D = new byte[0x20000]; public long N; public ulong H = 1469598103934665603;
            public void Reset() { Array.Clear(D); N = 0; H = 1469598103934665603; Irqs = 0; }
            public byte In8(int port) => 0xff; public void Out8(int port, byte v) { }
            public ushort In16(int port) => 0xffff; public void Out16(int port, ushort v) { }
            public uint In32(int port) => 0xffffffff; public void Out32(int port, uint v) { }
            public bool MapsIoMem => Dev;
            private static int Ix(uint a) => (int)(a & 0x1ffff);
            private void Mix(uint a, uint v, int k) { N++; H = (H ^ a ^ (ulong)v << 32 ^ (ulong)k << 60) * 1099511628211; }
            public byte MemRead8(uint a) { Mix(a, 0, 1); return (byte)(D[Ix(a)] ^ (byte)N); }
            public void MemWrite8(uint a, byte v) { Mix(a, v, 2); D[Ix(a)] = v; }
            public ushort MemRead16(uint a) { Mix(a, 16, 3); return (ushort)(MemRead8(a) | MemRead8(a + 1) << 8); }
            public void MemWrite16(uint a, ushort v) { Mix(a, 16, 4); MemWrite8(a, (byte)v); MemWrite8(a + 1, (byte)(v >> 8)); }
            public uint MemRead32(uint a) { Mix(a, 32, 3); return (uint)(MemRead8(a) | MemRead8(a + 1) << 8 | MemRead8(a + 2) << 16 | MemRead8(a + 3) << 24); }
            public void MemWrite32(uint a, uint v) { Mix(a, 32, 4); MemWrite8(a, (byte)v); MemWrite8(a + 1, (byte)(v >> 8)); MemWrite8(a + 2, (byte)(v >> 16)); MemWrite8(a + 3, (byte)(v >> 24)); }
            public int AckIrq() => 0x20 + (Irqs++ & 7);
        }

        private sealed class Prog
        {
            public int Seed, Kind, Rep, N, NRows; public bool A16, Xd, Dev, Paging, Touch; public int Ovr, EsSel;
            public byte[] Img = new byte[MemSize]; public int[] Batch = Array.Empty<int>(); public bool[] Irq = Array.Empty<bool>();
            public string Form => $"{(Rep == 1 ? "rep " : Rep == 2 ? "repne " : "")}{Kinds[Kind]}{(N == 1 ? "b" : N == 2 ? "w" : "d")}{(A16 ? " a16" : "")}{(Ovr != 0 ? $" seg {Ovr:X2}" : "")}"
                + $" [{(Paging ? "paging" : "NO paging")}{(Xd ? ", expand-down flat DS" : "")}{(EsSel == 0x18 ? ", ES limited" : "")}{(Dev ? ", device" : "")}{(Touch ? "" : ", segments not touched")}]";
        }

        // ---------------------------------------------------------------------------------------------------- the generator
        /// <summary>The offsets (in the operand's segment) a row may touch: [lo, hi). wr: stores are allowed there.</summary>
        private readonly record struct Area(uint Lo, uint Hi);

        private static Prog Generate(int seed, int kindArg, int repArg, int a16Arg, int rowsArg)
        {
            var r = new Random(seed * 2654435 + 91);
            var p = new Prog { Seed = seed };
            p.Kind = kindArg >= 0 ? kindArg : r.Next(5);
            p.Rep = repArg >= 0 ? repArg : r.Next(5) switch { 0 => 0, 4 => 2, _ => 1 };
            p.N = 1 << r.Next(3);
            p.A16 = a16Arg >= 0 ? a16Arg != 0 : r.Next(5) == 0;
            p.Xd = r.Next(4) == 0; p.Dev = r.Next(3) == 0; p.Paging = r.Next(10) != 0; p.Touch = r.Next(8) != 0;
            bool usesSi = p.Kind is 0 or 1 or 2, usesDi = p.Kind != 2, write = p.Kind is 0 or 4, cmp = p.Kind is 1 or 3;
            p.Ovr = usesSi && r.Next(3) == 0 ? new[] { 0x64, 0x65, 0x26, 0x2E, 0x36 }[r.Next(5)] : 0;
            p.EsSel = r.Next(6) == 0 ? 0x18 : 0;
            var m = p.Img;
            void P32(uint a, uint v) { m[a] = (byte)v; m[a + 1] = (byte)(v >> 8); m[a + 2] = (byte)(v >> 16); m[a + 3] = (byte)(v >> 24); }
            void Put(uint a, params int[] b) { for (int i = 0; i < b.Length; i++) m[a + i] = (byte)b[i]; }

            // data: compares get a skewed two-letter alphabet (runs of equal elements of every length), the others random bytes
            void Fill(uint lo, uint hi) { for (uint a = lo; a < hi; a++) m[a] = cmp ? (byte)(r.Next(12) == 0 ? 0xAA : 0x55) : (byte)r.Next(256); }
            Fill(0, 0x1000); Fill(Low, 0x12000); Fill(Data, 0x80000); Fill(Far, FarEnd);
            byte[] sledBytes = { 0x42, 0x4A, 0x90 };
            for (uint a = SledSrc; a < SledSrcEnd; a++) m[a] = sledBytes[r.Next(3)];
            for (uint a = Victim; a < Victim + 0x1000; a++) m[a] = sledBytes[r.Next(3)];
            m[SledAt + SledLen] = 0xC3;

            // tables: GDT 08 flat code, 10 flat data, 18 base 40000 limit 2FFFF, 20 expand-down flat (valid from 6400), 28 base 40123 limit FFFFF
            Put(Gdt + 0x08, 0xFF, 0xFF, 0, 0, 0, 0x9B, 0xCF, 0); Put(Gdt + 0x10, 0xFF, 0xFF, 0, 0, 0, 0x93, 0xCF, 0);
            Put(Gdt + 0x18, 0xFF, 0xFF, 0, 0, 0x04, 0x93, 0x42, 0); Put(Gdt + 0x20, 0xFF, 0x63, 0, 0, 0, 0x97, 0x40, 0);
            Put(Gdt + 0x28, 0xFF, 0xFF, 0x23, 0x01, 0x04, 0x93, 0x4F, 0);
            for (uint n = 0; n < 256; n++)
            {
                uint stub = Stubs + n * 8, gate = Idt + n * 8;
                Put(gate, (int)(stub & 0xff), (int)(stub >> 8), 0x08, 0, 0, 0x8E, 0, 0);
                if (n is >= 0x20 and <= 0x27) { Put(stub, 0xFF, 0x05); P32(stub + 2, IrqCnt + (n & 7) * 4); m[stub + 6] = 0xCF; }   // inc dword [IrqCnt + ..]; iretd
                else Put(stub, 0xF4, 0xEB, 0xFD);                                                                                      // hlt; jmp to it
            }
            P32(Sys, 0x2f | Gdt << 16); P32(Sys + 4, Gdt >> 16); P32(Sys + 8, 0x7ff | Idt << 16); P32(Sys + 12, Idt >> 16);
            P32(Pd, Pt | 7);
            for (uint i = 0; i < 1024; i++) P32(Pt + i * 4, i < MemSize >> 12 ? i << 12 | 7 : 0);
            P32(Pt + (DataEnd >> 12) * 4, 0);                                                    // 7F000: not present
            for (uint i = 0; i < 16; i++) P32(Pt + ((AliasLin >> 12) + i) * 4, AliasPhys + (i << 12) | 7);   // 300000..30FFFF: the same RAM as 50000..5FFFF
            P32(Pt + (RoLin >> 12) * 4, RoPhys | 5);                                             // 310000: read-only (CR0.WP is set)

            // the code
            var b = new List<byte>();
            void Db(params int[] v) { foreach (int x in v) b.Add((byte)x); }
            void D32(uint v) { b.Add((byte)v); b.Add((byte)(v >> 8)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 24)); }
            uint Here() => Code + (uint)b.Count;
            uint dsel = p.Xd ? 0x20u : 0x10u, esel = p.EsSel != 0 ? (uint)p.EsSel : dsel;
            Db(0x0F, 0x01, 0x15); D32(Sys); Db(0x0F, 0x01, 0x1D); D32(Sys + 8);
            if (p.Paging) { Db(0xB8); D32(Pd); Db(0x0F, 0x22, 0xD8, 0x0F, 0x20, 0xC0, 0x0D); D32(0x80010000); Db(0x0F, 0x22, 0xC0, 0xEB, 0x00); }
            Db(0xB8); D32(0x18); Db(0x8E, 0xE0); Db(0xB8); D32(0x28); Db(0x8E, 0xE8);
            Db(0xB8); D32(dsel); Db(0x8E, 0xD8, 0x8E, 0xD0); Db(0xBC); D32(StackTop);
            Db(0xB8); D32(esel); Db(0x8E, 0xC0);
            Db(0xEA); D32(Here() + 6); Db(0x08, 0x00);
            Db(0xBB); D32(Rows); Db(0xBD); D32(Log); Db(0xBA); D32((uint)r.Next());
            p.NRows = rowsArg > 0 ? rowsArg : 12 + r.Next(28);
            Db(0xC7, 0x05); D32(RowCnt); D32((uint)p.NRows);
            uint loop = Here();
            if (p.Touch)
            {   // one plain access through every segment the string instruction uses: the region then knows them (lane L2's InsSegs does not
                // list the REP forms), so the native REP loop is what runs; without it the helper is
                Db(0x26, 0x8A, 0x05); D32(0x8000);
                if (p.Ovr is 0x64 or 0x65 or 0x2E or 0x36) { Db(p.Ovr, 0x8A, 0x05); D32(0x8000); }
            }
            Db(0x8B, 0x33, 0x8B, 0x7B, 0x04, 0x8B, 0x4B, 0x08, 0x8B, 0x43, 0x0C, 0xFF, 0x73, 0x10, 0x9D);
            int at = b.Count;
            if (p.Ovr != 0) Db(p.Ovr);
            if (p.A16) Db(0x67);
            if (p.Rep != 0) Db(p.Rep == 2 ? 0xF2 : 0xF3);
            if (p.N == 2) Db(0x66);
            Db(Opc[p.Kind] | (p.N == 1 ? 0 : 1));
            while (b.Count < at + 6) Db(0x90);
            Db(0x9C, 0x8F, 0x45, 0x10, 0x89, 0x75, 0x00, 0x89, 0x7D, 0x04, 0x89, 0x4D, 0x08, 0x89, 0x45, 0x0C);
            Db(0xE8); D32(SledAt - (Here() + 4));
            Db(0x89, 0x55, 0x14, 0x83, 0xC5, 0x18, 0x83, 0xC3, 0x14, 0xFF, 0x0D); D32(RowCnt);
            Db(0x0F, 0x85); D32(loop - (Here() + 4));
            Db(0xF4, 0xEB, 0xFD);
            b.CopyTo(m, (int)Code);

            // the rows
            int segS = p.Ovr switch { 0x64 => 1, 0x65 => 2, 0x26 => p.EsSel == 0x18 ? 1 : 0, _ => 0 };   // 0: base 0 (flat or expand-down), 1: base 40000 limit 2FFFF, 2: base 40123
            int segD = p.EsSel == 0x18 ? 1 : 0;
            uint[] alphabet = { 0x55555555, 0xAAAAAAAA, 0x55AA5555, 0x5555AA55 };
            for (int row = 0; row < p.NRows; row++)
            {
                bool last = row == p.NRows - 1, df = r.Next(4) == 0;
                int cls = r.Next(100);
                uint cnt = p.Rep == 0 ? (uint)r.Next(4) : cls < 8 ? 0u : cls < 45 ? (uint)(1 + r.Next(8)) : cls < 85 ? (uint)(9 + r.Next(300)) : (uint)(300 + r.Next(6000));
                if (p.A16) cnt = Math.Min(cnt, 0x180);
                uint span = Math.Max(cnt, 1) * (uint)p.N;
                // an area for each operand, in its segment's offsets
                Area Pick(int seg, bool wr, bool isDst)
                {
                    if (p.A16)
                    {
                        if (seg == 0) return new Area(Low, 0x10000);                    // (16-bit offsets on a base-0 segment: the low data)
                        return new Area(0, 0x10000);
                    }
                    if (seg == 1) return new Area(0x1000, 0x30000);
                    if (seg == 2) return new Area(0x1000, 0x3E000 - 0x123);
                    int k = r.Next(10);
                    if (k < 5) return new Area(Data, DataEnd);
                    if (k < 7) return new Area(Far, FarEnd);
                    if (k < 9 && p.Paging) return new Area(AliasLin, AliasLin + 0x10000);
                    return new Area(Data + 0x10000, Data + 0x20000);                     // (the RAM the alias range also shows)
                }
                uint Place(Area a)
                {   // a start so that the whole run [first, last] stays inside the area; half the time it crosses a page end at a random element
                    uint room = a.Hi - a.Lo; if (span + 8 > room) span = Math.Max((uint)p.N, room / 2 & ~3u);
                    uint lo = df ? a.Lo + span - (uint)p.N : a.Lo, hi = df ? a.Hi - (uint)p.N : a.Hi - span;   // the first element's offset range
                    uint x = lo + (uint)r.NextInt64(hi - lo + 1);
                    if (r.Next(2) == 0)
                    {
                        uint edge = (x & ~0xfffu) + 0x1000 - (uint)r.Next((int)Math.Min(span, 64u) + 4) + (uint)r.Next(4);
                        if (df) edge = (x & ~0xfffu) + (uint)r.Next((int)Math.Min(span, 64u) + 4);
                        if (edge >= lo && edge <= hi) x = edge;
                    }
                    return x;
                }
                Area aS = Pick(segS, false, false), aD = Pick(segD, write, true);
                uint si = usesSi ? Place(aS) : (uint)r.Next(), di = usesDi ? Place(aD) : (uint)r.Next();
                if (cnt > span / (uint)p.N) cnt = span / (uint)p.N;
                uint eax = cmp ? alphabet[r.Next(alphabet.Length)] : (uint)r.Next() << 1 ^ (uint)r.Next();
                int special = r.Next(100);
                if (usesSi && usesDi && special < 22 && segS == segD && !p.A16)
                {   // overlap: the destination at a small distance of the source (both directions of distance)
                    int[] ds = { 0, 1, -1, 2, -2, 3, -3, 4, -4, 5, 7, 8, -8, 16, -16, 63, 64, -64, 4095, 4096, -4096, 4097 };
                    long d = si + (long)ds[r.Next(ds.Length)];
                    uint lo = df ? aS.Lo + span - (uint)p.N : aS.Lo, hi = df ? aS.Hi - (uint)p.N : aS.Hi - span;
                    if (d >= lo && d <= hi) di = (uint)d;
                }
                else if (write && special < 40 && segD == 0 && !p.A16 && p.Paging)
                {   // onto the compiled function: [Victim, sled end) is padding and one-byte instructions; the values are one-byte instructions too
                    uint room = SledAt + SledLen - Victim;
                    uint sp = Math.Min(span, (uint)(4 + r.Next(0x100)) & ~3u); sp = Math.Max(sp, (uint)p.N); cnt = p.Rep == 0 ? cnt : sp / (uint)p.N; sp = Math.Max(cnt, 1) * (uint)p.N;
                    uint lo = df ? Victim + sp - (uint)p.N : Victim, hi = df ? Victim + room - (uint)p.N : Victim + room - sp;
                    di = lo + (uint)r.NextInt64(hi - lo + 1);
                    eax = (uint)(sledBytes[r.Next(3)] | sledBytes[r.Next(3)] << 8 | sledBytes[r.Next(3)] << 16 | sledBytes[r.Next(3)] << 24);
                    if (p.Kind == 0)
                    {
                        if (segS != 0) { di = usesDi ? Place(aD) : di; }                  // (a source segment that cannot reach the byte pool: an ordinary row)
                        else { uint slo = df ? SledSrc + sp - (uint)p.N : SledSrc, shi = df ? SledSrcEnd - (uint)p.N : SledSrcEnd - sp; si = slo + (uint)r.NextInt64(shi - slo + 1); }
                    }
                }
                else if (p.Dev && special >= 92 && !p.A16 && (usesDi ? segD == 0 : segS == 0))
                {   // the device window (every access goes to the bus, logged with its width)
                    cnt = Math.Min(cnt, 40);
                    uint w = DevWin + 0x100 + (uint)r.Next(0x1000);
                    if (usesDi) di = w; else si = w;
                }
                if (last && r.Next(3) == 0 && !p.A16)
                {   // a fault in the middle of the run (the handler halts: the program ends here on both CPUs)
                    int f = r.Next(4);
                    cnt = p.Rep == 0 ? cnt : (uint)(40 + r.Next(3000));
                    uint back = (uint)r.Next(1, 600);
                    if (f == 0 && segS == 0 && usesSi && !df) si = DataEnd - back;                           // runs into the page that is not present
                    else if (f == 1 && segD == 0 && usesDi && !df) di = DataEnd - back;
                    else if (f == 2 && write && segD == 0 && p.Paging) di = df ? RoLin + back : RoLin - back;   // a read-only page (from below, or inside it)
                    else if (segS == 1 && usesSi && !df) si = 0x30000 - back;                               // past the segment limit
                    else if (segD == 1 && usesDi && !df) di = 0x30000 - back;
                    else if (usesDi && segD == 0 && !df) di = DataEnd - back;
                }
                if (p.A16)
                {   // 16-bit addressing: only the low halves count (the upper halves are noise and must stay); some rows wrap at 64 KB
                    // (a base-0 segment wraps into page 0, which is free RAM; with the expand-down DS that is below the limit: a fault, last row only)
                    bool WrapOk(int seg) => seg != 0 || !p.Xd || last;
                    if (r.Next(5) == 0)
                    {
                        // (half of them exactly at the edge: the last element that fits, so the advance itself wraps)
                        uint Edge() => r.Next(2) == 0 ? (df ? 0u : 0x10000 - (uint)p.N) : df ? (uint)r.Next(0x40) : 0x10000 - (uint)r.Next(1, 0x40);
                        if (usesSi && WrapOk(segS)) si = Edge();
                        if (usesDi && WrapOk(segD)) di = Edge();
                    }
                    si = si & 0xffff | (uint)r.Next(0x10000) << 16; di = di & 0xffff | (uint)r.Next(0x10000) << 16;
                    if (p.Rep != 0) cnt = cnt & 0xffff | (uint)r.Next(0x10000) << 16;
                }
                uint fl = (uint)r.Next(0x1000) & 0x8D5 | 0x202 | (df ? 0x400u : 0);
                uint ra = Rows + (uint)row * 20;
                P32(ra, si); P32(ra + 4, di); P32(ra + 8, cnt); P32(ra + 12, eax); P32(ra + 16, fl);
            }

            var bl = new List<int>(); var il = new List<bool>(); int sum = 0;
            while (sum < 400000) { int k = r.Next(10), n = k == 0 ? 1 : k < 3 ? 2 + r.Next(4) : k < 8 ? 6 + r.Next(35) : 41 + r.Next(400); bl.Add(n); il.Add(r.Next(6) == 0); sum += n; }
            p.Batch = bl.ToArray(); p.Irq = il.ToArray();
            return p;
        }

        // ---------------------------------------------------------------------------------------------------- running
        private sealed class Rig
        {
            public readonly Bus Bus = new(); public I386 Cpu = null!; public string Arm = ""; public int Uses;
            public void Fresh() { Cpu = new I386(CpuModel.PentiumII, MemSize, Bus); Uses = 0; if (!Cpu.SetArm(Arm, out string why)) throw new InvalidOperationException(why); }
            public void Load(Prog p)
            {
                if (Cpu == null || Uses >= 64 || Bus.Dev != p.Dev) { Bus.Dev = p.Dev; Fresh(); }
                Uses++;
                Buffer.BlockCopy(p.Img, 0, Cpu.Mem, 0, MemSize);
                Bus.Reset();
                Cpu.ResetPm(Code); Cpu.Cycle = 0; Cpu.Intr = false; Cpu.ArmResetModel();
            }
        }

        public static int Run(string[] args)
        {
            string? Arg(string k) => args.FirstOrDefault(a => a.StartsWith(k + "=", StringComparison.OrdinalIgnoreCase))?[(k.Length + 1)..];
            if (!ArmAvailable("x64", out string why)) { Console.WriteLine($"x64str: *** arm x64 REFUSED: {why} *** nothing was compared"); return 64; }
            int seeds = int.Parse(Arg("seeds") ?? "2000"), first = int.Parse(Arg("first") ?? "1"), rows = int.Parse(Arg("rows") ?? "0");
            int kind = Arg("kind") is string ks && ks != "all" ? Array.IndexOf(Kinds, ks.ToLowerInvariant()) : -1;
            int rep = Arg("rep") is string rs && rs != "any" ? int.Parse(rs) : -1, a16 = Arg("a16") is string a1 && a1 != "any" ? int.Parse(a1) : -1;
            bool verbose = args.Contains("verbose");
            var A = new Rig { Arm = "interp" }; var B = new Rig { Arm = "x64" };
            int bad = 0; long points = 0, instr = 0, faults = 0, aborts = 0; var byForm = new SortedDictionary<string, (int n, int bad)>();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int seed = first; seed < first + seeds; seed++)
            {
                var p = Generate(seed, kind, rep, a16, rows);
                A.Load(p); B.Load(p);
                string? diff = null; int b = 0; bool aborted = false;
                for (; b < p.Batch.Length && diff == null; b++)
                {
                    string? abA = null, abB = null;
                    foreach (var g in new[] { A, B })
                    {
                        if (p.Irq[b]) g.Cpu.RaiseIrq();
                        try { g.Cpu.Step(p.Batch[b]); } catch (I386AbortException e) { if (g == A) abA = e.Message; else abB = e.Message; }
                    }
                    // (a generated store can wreck the program itself; the CPU then gives up. Both arms must give up alike, state included.)
                    if (abA != abB) diff = $"abort differs in batch {b}: interp [{abA ?? "none"}], x64 [{abB ?? "none"}]";
                    else if (abA != null) { aborts++; aborted = true; if (A.Cpu.ArmDigest() != B.Cpu.ArmDigest()) diff = $"state differs after the same abort in batch {b}: {abA}"; b = p.Batch.Length; }
                    points++;
                    if (diff != null) break;
                    if (A.Cpu.ArmDigest() != B.Cpu.ArmDigest())
                    {
                        var fa = A.Cpu.ArmFields(); var fb = B.Cpu.ArmFields(); var sb = new StringBuilder();
                        for (int i = 0; i < fa.Count; i++) if (fa[i].value != fb[i].value) sb.Append($" {fa[i].name} interp {fa[i].value:X} x64 {fb[i].value:X};");
                        diff = $"state after batch {b} ({p.Batch[b]} instructions{(p.Irq[b] ? ", irq" : "")}), row {p.NRows - (int)BitConverter.ToUInt32(A.Cpu.Mem, (int)RowCnt)} of {p.NRows}:{sb}";
                        break;
                    }
                    if (A.Cpu.Halt != B.Cpu.Halt) { diff = $"halt differs after batch {b}: interp {A.Cpu.Halt}, x64 {B.Cpu.Halt}"; break; }
                    if (A.Cpu.Halt) break;
                }
                if (diff == null)
                {
                    if (!A.Cpu.Halt && !aborted) diff = "the program did not end (cap)";
                    else
                    {
                        if (!aborted && A.Cpu.NextIp < Code) faults++;
                        if (A.Cpu.ArmMemHash(0, MemSize) != B.Cpu.ArmMemHash(0, MemSize))
                        {
                            int at = 0; while (at < MemSize && A.Cpu.Mem[at] == B.Cpu.Mem[at]) at++;
                            int n = 0; for (int i = at; i < MemSize; i++) if (A.Cpu.Mem[i] != B.Cpu.Mem[i]) n++;
                            diff = $"RAM differs at the end: first at {at:X} (interp {A.Cpu.Mem[at]:X2}, x64 {B.Cpu.Mem[at]:X2}), {n} bytes in all";
                        }
                        else if (A.Bus.H != B.Bus.H || A.Bus.N != B.Bus.N) diff = $"device accesses differ: interp {A.Bus.N} ({A.Bus.H:X}), x64 {B.Bus.N} ({B.Bus.H:X})";
                    }
                }
                instr += A.Cpu.Cycle;
                string fk = $"{(p.Rep != 0 ? "rep " : "")}{Kinds[p.Kind]}{(p.A16 ? " a16" : "")}";
                byForm.TryGetValue(fk, out var t); byForm[fk] = (t.n + 1, t.bad + (diff != null ? 1 : 0));
                if (diff != null)
                {
                    bad++;
                    if (bad <= 12 || verbose) Console.WriteLine($"x64str: DIFFERENT seed {seed}: {p.Form}\n    {diff}");
                    A.Uses = B.Uses = 1 << 20;   // (fresh CPUs after a difference)
                }
                else if (verbose) Console.WriteLine($"x64str: equal seed {seed}: {p.Form}, {b + 1} batches, end at {A.Cpu.NextIp:X}");
            }
            Console.WriteLine($"x64str: programs by form (programs / different): {string.Join(", ", byForm.Select(kv => $"{kv.Key} {kv.Value.n}/{kv.Value.bad}"))}");
            Console.WriteLine($"x64str: {points} compare points, {instr} instructions on the interpreter arm, {faults} programs ended in a fault handler, {aborts} ended in the same CPU abort on both arms, {sw.Elapsed.TotalSeconds:F1} s");
            var sbk = new StringBuilder("x64str: x64 arm, interpreter steps from native blocks for the string kinds, by reason:");
            foreach (int k in new[] { DK_STOS, DK_STR, DK_REPSTR }) for (int w = 1; w < (int)X64Why.Count; w++) if (X64Backend.RunInterp[k, w] != 0) sbk.Append($" {DkName(k)}/{(X64Why)w}={X64Backend.RunInterp[k, w]}");
            Console.WriteLine(sbk.ToString());
            Console.WriteLine(X64Backend.StrSummary());
            Console.WriteLine(X64Rt.Summary().Split('\n')[0]);
            Console.WriteLine($"x64str: RESULT {seeds - bad} of {seeds} programs equal on both arms (interp vs x64), {bad} DIFFERENT (seeds {first}..{first + seeds - 1})");
            return Math.Min(bad, 100);
        }
    }
}
