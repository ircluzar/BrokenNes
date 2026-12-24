// T1-tests (the standard test net): the directed templates of the review of lane S2-flags (X86_ARMFUZZ_REVS2=1; the review's own name X86_REVGEN=1 still works): flag stretches entered in the middle from other code with another flag state
// Moved here unchanged from the review's overlay C:/BrokenNes-work/x64sprint/REV-S2/ovr (never committed), X86ArmFuzzCli.cs (the method names carry the review's name so that the reviews' templates can live side by side).
using System;
using System.Collections.Generic;
using System.Linq;

namespace BrokenNes.Workshop.X86;

internal static partial class X86ArmFuzzCli
{
    // ---- REV-S2 (review build only, X86_REVGEN=1): flag stretches entered in the middle from other code with another flag state
    private static readonly bool RevS2Gen = (Environment.GetEnvironmentVariable("X86_ARMFUZZ_REVS2") ?? Environment.GetEnvironmentVariable("X86_REVGEN")) == "1";
    private static void RevS2Producer(Gen g, bool memOk)
    {
        int a = g.AnyReg(), b = g.AnyReg(), d = g.DReg();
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
    private static void RevS2Transparent(Gen g)
    {
        int d = g.DReg(), s = g.AnyReg();
        switch (g.Rnd(9))
        {
            case 0: g.Db(0x8B, 0xC0 | d << 3 | s); break;                       // mov d, s
            case 1: g.Db(0x8D, 0x44 | d << 3, g.Rnd(4) << 6 | (g.Rnd(4)) << 3 | g.Rnd(4), g.Rnd(256)); break;   // lea d, [r + r * n + disp8]
            case 2: g.Db(0xB8 | d).D32(g.Imm(2)); break;                        // mov d, imm
            case 3: g.Db(0x50 | s, 0x58 | d); break;                            // push s; pop d
            case 4: g.Db(0x87, 0xC0 | d << 3 | g.DReg()); break;                // xchg
            case 5: g.Db(0x0F, 0xB6 | g.Rnd(2) << 3 | g.Rnd(2), 0xC0 | d << 3 | (s & 3)); break;   // movzx / movsx
            case 6: g.Db(0x0F, 0x40 | g.Rnd(16), 0xC0 | d << 3 | s); break;     // cmovcc d, s
            case 7: g.Db(0x0F, 0x90 | g.Rnd(16), 0xC0 | (d & 3)); break;        // setcc d8
            default: g.Db(0x8B, 0x05 | d << 3).D32(Data + g.DataOff()); break;  // mov d, [mem]
        }
    }
    private static void RevS2Consumer(Gen g)
    {
        int d = g.DReg();
        switch (g.Rnd(8))
        {
            case 0: g.Db(0x0F, 0x90 | g.Rnd(16), 0x05).D32(Data + g.DataOff()); break;   // setcc [mem]
            case 1: g.Db(0x70 | g.Rnd(16), 6).Db(0xFF, 0x05).D32(Data + (uint)g.Rnd(0xE000)); break;   // jcc over inc dword [mem]
            case 2: g.Db(0x0F, 0x40 | g.Rnd(16), 0xC0 | d << 3 | g.AnyReg()); break;     // cmovcc
            case 3: g.Db(0x40 | g.Rnd(2) << 3 | d); break;                               // inc / dec (keeps CF)
            case 4: g.Db(0x11, 0xC0 | g.AnyReg() << 3 | d); break;                       // adc
            case 5: g.Db(0x0F, 0x80 | g.Rnd(16)).D32(6).Db(0xFF, 0x0D).D32(Data + (uint)g.Rnd(0xE000)); break;   // jcc near over dec dword [mem]
            case 6: g.Db(0x0F, 0x90 | g.Rnd(16), 0xC0 | (d & 3)); break;                 // setcc d8
            default: break;
        }
        g.Db(0x9C, 0x8F, 0x05).D32(Data + (uint)g.Rnd(0xE000));                          // pushfd; pop dword [mem]: every flag is seen
    }
    private static bool RevS2Item(Gen g, ref int loopVar)
    {
        if (loopVar >= 58) return false;
        uint slot = Table + 0x100 + (uint)g.Rnd(0x100) * 4, v = Vars + (uint)loopVar++ * 4;
        g.Db(0xC7, 0x05).D32(slot); int at = g.B.Count; g.D32(0);                          // mov [slot], M
        RevS2Producer(g, true);
        int nt = g.Rnd(3); for (int i = 0; i < nt; i++) RevS2Transparent(g);
        if (g.One(3)) RevS2Producer(g, true);                                                // (a dead producer before it)
        uint to = g.Here; for (int i = 0; i < 4; i++) g.B[at + i] = (byte)(to >> (8 * i));
        int nc = 1 + g.Rnd(2); for (int i = 0; i < nc; i++) RevS2Consumer(g);
        g.Db(0x83, 0x35).D32(v).Db(0x01);                                                  // xor dword [v], 1
        g.Db(0x74, 0); int q = g.B.Count;                                                  // jz skip
        RevS2Producer(g, false);
        if (g.One(2)) RevS2Transparent(g);
        g.Db(0xFF, 0x25).D32(slot);                                                        // jmp [slot]: into the middle, with other flags
        Patch(g, q, false);
        return true;
    }
}
