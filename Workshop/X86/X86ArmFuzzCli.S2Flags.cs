// x64 megasprint, wave 3A, lane S2-flags, fix pass (2026-12-22): directed templates for the deferred flag record (X86_X64FLAGS).
// X86_ARMFUZZ_FLAGS=1 turns them on (default off: no random number is drawn, every stock program is unchanged).
// X86_ARMFUZZ_FLAGSPCT=N (default 25): the share of a function's items that come from here.
//
// Why: the stock generator never ENTERS a deferred flag stretch from other code (found by the lane's review, whose template `A`
// below is; the review's switch was X86_REVGEN). What each template is for:
//   A  producer, transparent instructions, then consumers; the consumers are entered a second time through an indirect jump from
//      other code that left OTHER flags (a foreign arrival in the middle of a stretch: the entry stub, the continuation token).
//   B  INC / DEC of a register at the signed boundary of its width, then a consumer of OF / SF (the redone INC / DEC of S2Cond).
//   C  a straight stretch whose producer, transparent instruction and consumer take ANY memory shape of the generator (fs / gs,
//      16-bit addressing, the device window): shapes the back end refuses become interpreter sites inside a deferred stretch.
//   schedule: many 1 .. 5 instruction batches and an interrupt before 1 batch in 3: a batch ends between a failed guard's interpreter
//      step and the next instruction, and the interrupt handler (inc dword [..]; iretd) changes the record before the stretch goes on.
using System;
using System.Collections.Generic;

namespace BrokenNes.Workshop.X86;

internal static partial class X86ArmFuzzCli
{
    private static readonly bool S2fOn = Environment.GetEnvironmentVariable("X86_ARMFUZZ_FLAGS") == "1" && S2fSay();
    private static readonly int S2fPct = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_FLAGSPCT"), out int sp) ? Math.Clamp(sp, 1, 100) : 25;
    private static bool S2fSay() { Console.Error.WriteLine("x86armfuzz: X86_ARMFUZZ_FLAGS=1: lane S2-flags' directed flag-stretch templates and the dense batch / interrupt schedule are ON (the programs are NOT the stock ones)"); return true; }

    private static readonly uint[] S2fEdge = { 0x7FFFFFFF, 0x80000000, 0x7FFFFFFE, 0x80000001, 0xFFFFFFFF, 0, 1, 0x7FFF, 0x8000, 0xFFFF7FFF, 0x12348000, 0xFFFF, 0x10000, 0x7FFE, 0x8001 };

    private static void S2fProducer(Gen g, bool memOk, bool anyMem = false)
    {
        int a = g.AnyReg(), b = g.AnyReg(), d = g.DReg();
        if (anyMem && g.One(2) && g.PickMem() is MemOp m)
        {   // any memory shape of the generator
            switch (g.Rnd(6))
            {
                case 0: g.Ins(2, m, a, 0, 0x3B); break;                              // cmp a, [m]
                case 1: g.Ins(2, m, a, 0, 0x39); break;                              // cmp [m], a
                case 2: g.Ins(2, m, d, 0, 0x03); break;                              // add d, [m]
                case 3: g.Ins(2, m, a, 0, 0x85); break;                              // test [m], a
                case 4: g.Ins(2, m, d, 0, new[] { 0x23, 0x0B, 0x33, 0x2B }[g.Rnd(4)]); break;   // and / or / xor / sub d, [m]
                default: g.Ins(g.Rnd(2) + 1, m, 7, 0, 0x83).Db(g.Rnd(256)); break;   // cmp word / dword [m], imm8
            }
            return;
        }
        switch (g.Rnd(memOk ? 14 : 10))
        {
            case 0: g.Db(0x39, 0xC0 | b << 3 | a); break;                       // cmp a, b
            case 1: g.Db(0x83, 0xF8 | a, g.Rnd(256)); break;                    // cmp a, imm8
            case 2: g.Db(0x29, 0xC0 | b << 3 | d); break;                       // sub d, b
            case 3: g.Db(0x01, 0xC0 | b << 3 | d); break;                       // add d, b
            case 4: g.Db(0x85, 0xC0 | b << 3 | a); break;                       // test a, b
            case 5: g.Db(new[] { 0x21, 0x09, 0x31 }[g.Rnd(3)], 0xC0 | b << 3 | d); break;   // and / or / xor d, b
            case 6: g.Db(0x40 | g.Rnd(2) << 3 | d); break;                      // inc / dec d
            case 7: g.Db(0x66, 0x39, 0xC0 | b << 3 | a); break;                 // cmp a16, b16
            case 8: g.Db(0x81, 0xC0 | d).D32(g.Imm(2)); break;                  // add d, imm32
            case 9: g.Db(0x38, 0xC0 | (b & 3) << 3 | (a & 3)); break;           // cmp a8, b8 (low bytes)
            case 10: g.Db(0x3B, 0x05 | a << 3).D32(Data + g.DataOff()); break;  // cmp a, [mem]
            case 11: g.Db(0x39, 0x05 | a << 3).D32(Data + g.DataOff()); break;  // cmp [mem], a
            case 12: g.Db(0x03, 0x05 | d << 3).D32(Data + g.DataOff()); break;  // add d, [mem]
            default: g.Db(0x85, 0x05 | a << 3).D32(Data + g.DataOff()); break;  // test [mem], a
        }
    }

    private static void S2fTransparent(Gen g, bool anyMem = false)
    {
        int d = g.DReg(), s = g.AnyReg();
        if (anyMem && g.One(2) && g.PickMem() is MemOp m)
        {
            switch (g.Rnd(4))
            {
                case 0: g.Ins(2, m, d, 0, 0x8B); break;                              // mov d, [m]
                case 1: g.Ins(2, m, s, 0, 0x89); break;                              // mov [m], s
                case 2: g.Ins(2, m, d, 0, 0x0F, 0xB6 | g.Rnd(2) << 3 | g.Rnd(2)); break;   // movzx / movsx d, byte / word [m]
                default: g.Ins(2, m, 0, 0, 0xC7).D32(g.Imm(2)); break;               // mov dword [m], imm32
            }
            return;
        }
        switch (g.Rnd(9))
        {
            case 0: g.Db(0x8B, 0xC0 | d << 3 | s); break;                       // mov d, s
            case 1: g.Db(0x8D, 0x44 | d << 3, g.Rnd(4) << 6 | g.Rnd(4) << 3 | g.Rnd(4), g.Rnd(256)); break;   // lea d, [r + r * n + disp8]
            case 2: g.Db(0xB8 | d).D32(g.Imm(2)); break;                        // mov d, imm
            case 3: g.Db(0x50 | s, 0x58 | d); break;                            // push s; pop d
            case 4: g.Db(0x87, 0xC0 | d << 3 | g.DReg()); break;                // xchg
            case 5: g.Db(0x0F, 0xB6 | g.Rnd(2) << 3 | g.Rnd(2), 0xC0 | d << 3 | (s & 3)); break;   // movzx / movsx
            case 6: g.Db(0x0F, 0x40 | g.Rnd(16), 0xC0 | d << 3 | s); break;     // cmovcc d, s
            case 7: g.Db(0x0F, 0x90 | g.Rnd(16), 0xC0 | (d & 3)); break;        // setcc d8
            default: g.Db(0x8B, 0x05 | d << 3).D32(Data + g.DataOff()); break;  // mov d, [mem]
        }
    }

    /// <summary>cc &lt; 0: any condition.</summary>
    private static void S2fConsumer(Gen g, int cc = -1, bool anyMem = false)
    {
        int d = g.DReg(); int C() => cc >= 0 ? cc : g.Rnd(16);
        if (anyMem && g.One(2) && g.PickMem() is MemOp m)
        {
            if (g.One(2)) g.Ins(2, m, 0, 0, 0x0F, 0x90 | C());                       // setcc [m]
            else g.Ins(2, m, d, 0, 0x0F, 0x40 | C());                                // cmovcc d, [m]
        }
        else switch (g.Rnd(8))
        {
            case 0: g.Db(0x0F, 0x90 | C(), 0x05).D32(Data + g.DataOff()); break;   // setcc [mem]
            case 1: g.Db(0x70 | C(), 6).Db(0xFF, 0x05).D32(Data + (uint)g.Rnd(0xE000)); break;   // jcc over inc dword [mem]
            case 2: g.Db(0x0F, 0x40 | C(), 0xC0 | d << 3 | g.AnyReg()); break;     // cmovcc
            case 3: g.Db(0x40 | g.Rnd(2) << 3 | d); break;                         // inc / dec (keeps CF)
            case 4: g.Db(0x11, 0xC0 | g.AnyReg() << 3 | d); break;                 // adc
            case 5: g.Db(0x0F, 0x80 | C()).D32(6).Db(0xFF, 0x0D).D32(Data + (uint)g.Rnd(0xE000)); break;   // jcc near over dec dword [mem]
            case 6: g.Db(0x0F, 0x90 | C(), 0xC0 | (d & 3)); break;                 // setcc d8
            default: break;
        }
        g.Db(0x9C, 0x8F, 0x05).D32(Data + (uint)g.Rnd(0xE000));                    // pushfd; pop dword [mem]: every flag is seen
    }

    /// <summary>One directed item instead of a stock one (false: a stock item follows; nothing was emitted).</summary>
    private static bool S2fItem(Gen g, ref int loopVar)
    {
        if (g.RegOnly || g.Rnd(100) >= S2fPct) return false;
        int which = g.Rnd(10);
        if (which < 5)
        {   // A: the consumers are entered again from other code, with other flags
            if (loopVar >= 58) return false;
            uint slot = Table + 0x100 + (uint)g.Rnd(0x100) * 4, v = Vars + (uint)loopVar++ * 4;
            g.Db(0xC7, 0x05).D32(slot); int at = g.B.Count; g.D32(0);                          // mov [slot], M
            S2fProducer(g, true);
            int nt = g.Rnd(3); for (int i = 0; i < nt; i++) S2fTransparent(g);
            if (g.One(3)) S2fProducer(g, true);                                                // (a dead producer before it)
            uint to = g.Here; for (int i = 0; i < 4; i++) g.B[at + i] = (byte)(to >> (8 * i));
            int nc = 1 + g.Rnd(2); for (int i = 0; i < nc; i++) S2fConsumer(g);
            g.Db(0x83, 0x35).D32(v).Db(0x01);                                                  // xor dword [v], 1
            g.Db(0x74, 0); int q = g.B.Count;                                                  // jz skip
            S2fProducer(g, false);
            if (g.One(2)) S2fTransparent(g);
            g.Db(0xFF, 0x25).D32(slot);                                                        // jmp [slot]: into the middle, with other flags
            Patch(g, q, false);
            return true;
        }
        if (which < 7)
        {   // B: INC / DEC at the signed boundary, then OF / SF / ZF consumers
            int d = g.DReg();
            if (g.One(2)) S2fProducer(g, true);                                                // (a carry for the INC / DEC to keep)
            g.Db(0xB8 | d).D32(S2fEdge[g.Rnd(S2fEdge.Length)]);                                // mov d, edge
            if (g.One(3)) g.Db(0x66);
            g.Db(0x40 | g.Rnd(2) << 3 | d);                                                    // inc / dec d (16 or 32 bits)
            if (g.One(3)) S2fTransparent(g);
            int[] ccs = { 0, 1, 12, 13, 14, 15, 8, 9, 2, 3, 6, 7 };
            int n = 1 + g.Rnd(2); for (int i = 0; i < n; i++) S2fConsumer(g, ccs[g.Rnd(g.One(4) ? ccs.Length : 6)]);
            return true;
        }
        {   // C: any memory shape inside a stretch
            S2fProducer(g, true, true);
            int nt = 1 + g.Rnd(2); for (int i = 0; i < nt; i++) S2fTransparent(g, true);
            int nc = 1 + g.Rnd(2); for (int i = 0; i < nc; i++) S2fConsumer(g, -1, true);
            return true;
        }
    }

    /// <summary>X86_ARMFUZZ_NOARENAFULL=1: a fuzz child of arm x64 whose native arena filled up fails (rc 66). Its later regions were
    /// compiled by the IL back end (a logged, counted fallback), so its lines are a mix of x64 and il and not an x64 result. Found by the
    /// lane's review: hot-entry regions (X86_X64FLAGSHEAD) fill the default 64 MB arena inside one long child. Use X86_X64ARENA=512.</summary>
    private static int S2fStrict(int rc, string arm)
    {
        if (rc != 0 || arm != "x64" || Environment.GetEnvironmentVariable("X86_ARMFUZZ_NOARENAFULL") != "1") return rc;
        var m = System.Text.RegularExpressions.Regex.Match(NesEmulator.X86.I386.BackendSummary(), @"; arena-full (\d+)");
        if (!m.Success || m.Groups[1].Value == "0") return rc;
        Console.Error.WriteLine($"x86armfuzz: *** INVALID as an x64 result: the native arena filled up, {m.Groups[1].Value} regions FELL BACK to il (arena-full). Rerun with a larger X86_X64ARENA ***");
        return RcArenaFull;
    }
    private const int RcArenaFull = 66;

    /// <summary>The batch schedule of a directed run: short batches and many interrupts (the same for every arm).</summary>
    private static void S2fSchedule(Random rng, List<int> bl, List<bool> il)
    {
        bl.Clear(); il.Clear(); int sum = 0;
        while (sum < 40000)
        {
            int k = rng.Next(10), n = k < 3 ? 1 : k < 6 ? 2 + rng.Next(4) : k < 8 ? 6 + rng.Next(35) : 41 + rng.Next(260);
            bl.Add(n); il.Add(rng.Next(3) == 0); sum += n;
        }
    }
}
