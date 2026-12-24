// x64 megasprint, lane C1-core: DIRECTED ROUTINES FOR THE CHAIN GUARDS of X86_X64CHAIN (lane Flow's native block-to-block chaining).
// Lane Flow's own templates catch the planted mutants chainip (a static chain hands over Ip + 1) and chainkey (a computed chain
// without the key test) in 5% and 1 to 11% of programs. The routines below are built so that each mutant is reached, and shows, in
// (nearly) every program:
//   X86_ARMFUZZ_CHAIN=1   (needs X86_ARMFUZZ_FLOW=1 X86_ARMFUZZ_FLOWFAR=2: the two hook lines are in lane Flow's FlowTables / FlowFarMain)
// NOTHING CHANGES WHAT A SEED MEANS UNLESS IT IS SET, and no random number is drawn here at all (the routines are the same in every
// program; only their pages differ with the program's segment kind, see below).
//
// WHY LANE FLOW'S LATE-EDGE ROUTINE IS THIN (measured on the wave 2 join, seeds 1..24: static chains ARE taken in 23 of 24 programs,
// 22 to 559 each, and the mutant shows in none of them). A chained block runs with a wrong Ip delta (XIpD + 1), and that shows only
// when the block USES its Ip before a computed exit puts it right: a CALL's return address, an exit with a relative target, an
// interpreter step. Most static chains of a random program are CALLs into a small function that ends in RET (a computed exit: the
// delta is made anew), so nothing shows. And the late-edge target T of lane Flow's routine ends in `jmp back`: when T gets hot its
// region runs on into the loop it came from, so the loop's own Jcc to T becomes an edge INSIDE a region (no chain).
//
// THE ROUTINES (each block uses DS and SS only, so that all of them have one segment specialisation: a chain needs that; their pages
// are Far + 10000h.. for flat segments and Far + 20000h.. for the expand-down ones, so that a fuzz child, which keeps one CPU for many
// programs, never runs one block address under two specialisations: a block that fails its segment check once is compiled without
// any, and then its CALLs and RETs are interpreter steps that never reach the chain code):
//   A  late edge:   h1: push eax; pop eax; cmp [n], 5; jbe T; back: dec [n]; jnz h1; ret        T: call X; jmp [slot -> back]
//      T is not run while the loop's block is compiled, so the Jcc is a static edge to a block of its own on the same page; T ends in
//      a COMPUTED jump, so its region ends there and the loop never becomes part of it. T's CALL pushes a return address made from
//      the block's Ip delta; X adds the return address it finds on the stack into the data: a chain that hands over Ip + 1 shows
//      in the data and returns into the middle of an instruction.
//   B  call chain:  k1: call F; dec [n]; jnz k1; ret        F: inc [acc]; call X; ret           (F: a static chain when F is not in the caller's region)
//   K  key:         q1: call [slot -> FB]; call [slot -> FA]; dec [n]; jnz q1; ret
//      FA (same page as the loop): add dword [acc], 1; ret.   FB (4 pages on, at FA xor 4001h): add dword [acc], 10000h; ret.
//      FA and FB have the SAME slot in the chain table (FlowHash: (pa xor pa >> 14) and 3FFFh), so each call finds the other
//      function's entry there: a key miss, the dispatcher enters the right block and publishes it over the other. A chain that does
//      not test the key runs the other function: the sum in [acc] differs. (Checked for every program against the REAL hash,
//      I386.X64ChainSlot = lane Flow's X64Backend.FlowHash: ChainTables throws when FA and FB no longer share a slot, for example
//      after a change of FlowHash or of the table's size. No copy of the hash is kept here.)

namespace BrokenNes.Workshop.X86;

internal static partial class X86ArmFuzzCli
{
    private static readonly bool ChainOn = Environment.GetEnvironmentVariable("X86_ARMFUZZ_CHAIN") == "1" && ChainSay();
    // (The loop counters are in the data page, above 64 KB: with the expand-down segments an access below 64 KB is an interpreter step,
    // after which the block's Jcc has no flag knowledge and is interpreted too: no chain. Measured: seeds 2 and 18 of the first version.)
    private const uint ChainCnt = Data + 0xA0, ChainAcc = Data + 0x80, ChainSlotA = Table + 0x7C0, ChainSlotB = Table + 0x7C4, ChainSlotBack = Table + 0x7C8;
    private static uint ChainBase(Prog p) => Far + (p.Xd ? 0x20000u : 0x10000u);
    private static int ChainHash(uint pa) => NesEmulator.X86.I386.X64ChainSlot(pa);   // (the real X64Backend.FlowHash: the routine K needs two addresses with one slot)
    private static bool ChainSay()
    {
        bool flow = Environment.GetEnvironmentVariable("X86_ARMFUZZ_FLOW") is string f && f.Length > 0 && Environment.GetEnvironmentVariable("X86_ARMFUZZ_FLOWFAR") == "2" && Environment.GetEnvironmentVariable("X86_ARMFUZZ_FLOWLIM") != "1";
        if (!flow) { Console.Error.WriteLine("x86armfuzz: X86_ARMFUZZ_CHAIN=1 REFUSED: it needs X86_ARMFUZZ_FLOW=1 X86_ARMFUZZ_FLOWFAR=2 (and no X86_ARMFUZZ_FLOWLIM); the chain routines are NOT in the programs"); return false; }
        if (!Environment.GetCommandLineArgs().Contains("--child")) Console.Error.WriteLine("x86armfuzz: X86_ARMFUZZ_CHAIN=1: lane C1-core's chain-guard routines are in every program (mutants chainip, chainkey); the seeds mean other programs than without it");
        return true;
    }

    /// <summary>Hook in FlowTables (lane Flow's file): writes the routines and their slots. No random number is drawn.</summary>
    private static void ChainTables(Prog p, Random rng)
    {
        if (!ChainOn) return;
        var m = p.Img;
        void P32(uint a, uint v) { m[a] = (byte)v; m[a + 1] = (byte)(v >> 8); m[a + 2] = (byte)(v >> 16); m[a + 3] = (byte)(v >> 24); }
        uint b = ChainBase(p), xAt = b + 0x800, fAt = b + 0x600, faAt = b + 0x1800, fbAt = faAt ^ 0x4001;
        if (ChainHash(faAt) != ChainHash(fbAt) || (fbAt >> 12) == (faAt >> 12)) throw new InvalidOperationException($"x86armfuzz chain routine K: FA {faAt:X8} (slot {ChainHash(faAt)}) and FB {fbAt:X8} (slot {ChainHash(fbAt)}) do not share a chain-table slot, or are on one page: X64Backend.FlowHash changed; pick FB anew in X86ArmFuzzCli.Chain.cs");

        // X: mov eax, [esp]; add [acc], eax; ret
        var x = new Gen(rng, xAt, p);
        x.Db(0x8B, 0x04, 0x24).Db(0x01, 0x05).D32(ChainAcc).Db(0xC3);
        x.B.CopyTo(m, (int)xAt); p.Funcs.Add((xAt, x.Here, "chain X"));

        // A: the late edge
        var a = new Gen(rng, b, p);
        a.Db(0xC7, 0x05).D32(ChainCnt).D32(12);
        uint h1 = a.Here;
        a.Db(0x50, 0x58);
        a.Db(0x83, 0x3D).D32(ChainCnt).Db(0x05);
        a.Db(0x0F, 0x86); int jat = a.B.Count; a.D32(0);
        uint back = a.Here;
        a.Db(0xFF, 0x0D).D32(ChainCnt); a.Db(0x0F, 0x85).D32(h1 - (a.Here + 4));
        a.Db(0xC3);
        for (int i = 0; i < 24; i++) a.Db(0xCC);                                   // (never run: keeps T off the loop's code lines)
        uint tAt = a.Here; { uint rel = tAt - back; for (int i = 0; i < 4; i++) a.B[jat + i] = (byte)(rel >> (8 * i)); }
        a.Db(0xE8).D32(xAt - (a.Here + 4));                                        // T: call X
        a.Db(0xFF, 0x25).D32(ChainSlotBack);                                       //    jmp [slot -> back]
        a.B.CopyTo(m, (int)b); p.Funcs.Add((b, a.Here, "chain A (late edge)"));
        P32(ChainSlotBack, back);

        // B: the call chain
        var f = new Gen(rng, fAt, p);
        f.Db(0xFF, 0x05).D32(ChainAcc + 4);                                          // F: inc [acc + 4]
        f.Db(0xE8).D32(xAt - (f.Here + 4));                                          //    call X
        f.Db(0xC3);
        f.B.CopyTo(m, (int)fAt); p.Funcs.Add((fAt, f.Here, "chain F"));
        var k = new Gen(rng, b + 0x400, p);
        k.Db(0xC7, 0x05).D32(ChainCnt + 4).D32(8);
        uint k1 = k.Here;
        k.Db(0xE8).D32(fAt - (k.Here + 4));
        k.Db(0xFF, 0x0D).D32(ChainCnt + 4); k.Db(0x75, (int)(k1 - (k.Here + 2)));
        k.Db(0xC3);
        k.B.CopyTo(m, (int)(b + 0x400)); p.Funcs.Add((b + 0x400, k.Here, "chain B (call chain)"));

        // K: two functions with one chain-table slot
        var fa = new Gen(rng, faAt, p); fa.Db(0x83, 0x05).D32(ChainAcc + 8).Db(0x01).Db(0xC3);
        fa.B.CopyTo(m, (int)faAt); p.Funcs.Add((faAt, fa.Here, "chain FA"));
        var fb = new Gen(rng, fbAt, p); fb.Db(0x81, 0x05).D32(ChainAcc + 8).D32(0x10000).Db(0xC3);
        fb.B.CopyTo(m, (int)fbAt); p.Funcs.Add((fbAt, fb.Here, "chain FB"));
        P32(ChainSlotA, faAt); P32(ChainSlotB, fbAt);
        var q = new Gen(rng, b + 0x1000, p);
        q.Db(0xC7, 0x05).D32(ChainCnt + 8).D32(10);
        uint q1 = q.Here;
        q.Db(0xFF, 0x15).D32(ChainSlotB);
        q.Db(0xFF, 0x15).D32(ChainSlotA);
        q.Db(0xFF, 0x0D).D32(ChainCnt + 8); q.Db(0x75, (int)(q1 - (q.Here + 2)));
        q.Db(0xC3);
        q.B.CopyTo(m, (int)(b + 0x1000)); p.Funcs.Add((b + 0x1000, q.Here, "chain K (key)"));
    }

    /// <summary>Hook in FlowFarMain (lane Flow's file), at the end of main's round: a call of each routine.</summary>
    private static void ChainMain(Gen x, Prog p)
    {
        if (!ChainOn) return;
        uint b = ChainBase(p);
        x.Db(0xE8).D32(b - (x.Here + 4));
        x.Db(0xE8).D32(b + 0x400 - (x.Here + 4));
        x.Db(0xE8).D32(b + 0x1000 - (x.Here + 4));
    }
}
