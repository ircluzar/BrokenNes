// T1-tests (the standard test net): the directed templates of the review of lane S1-clock (X86_ARMFUZZ_REVS1 = bits; the review's own name REVS1 still works)
// Moved here unchanged from branch x64-rev-S1 5585648e, X86ArmFuzzCli.cs (the method names carry the review's name so that the reviews' templates can live side by side).
using System;
using System.Collections.Generic;
using System.Linq;

namespace BrokenNes.Workshop.X86;

internal static partial class X86ArmFuzzCli
{
    // ---------------- REV-S1 (adversarial review of lane S1-clock): directed templates, env REVS1 = bits ----------------
    // 1 spin loops (CMP + JZ / JNZ to itself, ended by an IRQ handler), 2 long straight-line stretches (over the run cap),
    // 4 self-modifying code inside a stretch, 8 segment / paging changes inside a stretch, 16 CLI / STI / PUSHF / POPF / HLT.
    internal static readonly int RevS1 = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_REVS1") ?? Environment.GetEnvironmentVariable("REVS1"), out int rv) ? rv : 0;
    /// <summary>T1-tests: with the net's name (X86_ARMFUZZ_REVS1) two things that made these programs stop early are fixed: a template's own "sti; hlt"
    /// waits for the next interrupt (it ended the program: 49% of them), and a pass has 120000 instructions for the spin loops. With the
    /// review's own name (REVS1) the programs are the review's, seed for seed.</summary>
    internal static readonly bool RevS1Fix = Environment.GetEnvironmentVariable("X86_ARMFUZZ_REVS1") != null;
    private const uint SpinCnt = Cnt + 0x60;
    private static bool RevS1Item(Gen g)
    {
        var bits = new List<int>(); for (int b = 0; b < 5; b++) if ((RevS1 >> b & 1) != 0) bits.Add(b);
        if (bits.Count == 0) return false;
        bool ro = g.RegOnly; int n;
        switch (bits[g.Rnd(bits.Count)])
        {
            case 0:
                n = g.Rnd(3); g.RegOnly = true; for (int i = 0; i < n; i++) g.Simple(); g.RegOnly = ro;   // (the run before the spin: extra clock to carry)
                switch (g.Rnd(6))
                {
                    case 0: g.Db(0xA1).D32(SpinCnt).Db(0x39, 0x05).D32(SpinCnt).Db(0x74, 0xF8); break;                    // mov eax,[c]; L: cmp [c],eax; jz L
                    case 1: g.Db(0xA1).D32(SpinCnt).Db(0x3B, 0x05).D32(SpinCnt).Db(0x74, 0xF8); break;                    // L: cmp eax,[c]; jz L
                    case 2: g.Db(0xA1).D32(SpinCnt).Db(0x40).Db(0x39, 0x05).D32(SpinCnt).Db(0x75, 0xF8); break;           // inc eax; L: cmp [c],eax; jnz L
                    case 3: g.Db(0xA0).D32(SpinCnt).Db(0x38, 0x05).D32(SpinCnt).Db(0x74, 0xF8); break;                    // mov al,[c]; L: cmp [c],al; jz L
                    case 4: g.Db(0xC7, 0x05).D32(SpinCnt).D32(5).Db(0x83, 0x3D).D32(SpinCnt).Db(0x05, 0x74, 0xF7); break; // mov [c],5; L: cmp dword [c],5; jz L
                    default: g.Db(0xA1).D32(SpinCnt).Db(0x8B, 0xD8).Db(0x33, 0x1D).D32(SpinCnt).Db(0xA1).D32(SpinCnt).Db(0x3B, 0x05).D32(SpinCnt).Db(0x74, 0xF8); break;   // (other work first) then L: cmp eax,[c]; jz L
                }
                if (g.One(2)) g.Simple();
                return true;
            case 1:
                n = 104 + g.Rnd(140); g.RegOnly = true; for (int i = 0; i < n && g.B.Count < 0x680; i++) g.Simple(); g.RegOnly = ro;
                return true;
            case 2:
            {
                if (g.One(2))
                {   // forward: the store changes the immediate of an instruction that comes a little later in the same stretch
                    g.Db(0xC6, 0x05); int at = g.B.Count; g.D32(0).Db(g.Rnd(256));
                    n = g.Rnd(3); g.RegOnly = true; for (int i = 0; i < n; i++) g.Simple(); g.RegOnly = ro;
                    g.Db(0xB0 | g.Reg8(), g.Rnd(256)); uint imm = g.Here - 1; for (int i = 0; i < 4; i++) g.B[at + i] = (byte)(imm >> (8 * i));
                }
                else
                {   // backward: an instruction already run in this stretch gets a new immediate for the next call (add [imm], cl: it keeps changing)
                    g.Db(0xB0 | g.Reg8(), g.Rnd(256)); uint imm = g.Here - 1;
                    n = g.Rnd(3); g.RegOnly = true; for (int i = 0; i < n; i++) g.Simple(); g.RegOnly = ro;
                    if (g.One(2)) g.Db(0xC6, 0x05).D32(imm).Db(g.Rnd(256)); else g.Db(0x00, 0x0D).D32(imm);
                }
                return true;
            }
            case 3:
                switch (g.Rnd(5))
                {
                    case 0: g.Db(0x0F, 0x20, 0xD8, 0x0F, 0x22, 0xD8); break;                                             // mov eax,cr3; mov cr3,eax
                    case 1: g.Db(0x8C, 0xD8, 0x8E, 0xC0); break;                                                         // mov eax,ds; mov es,eax
                    case 2: g.Db(0x8C, 0xE0, 0x8E, 0xE0); break;                                                         // mov eax,fs; mov fs,eax
                    case 3: g.Db(0xB8).D32(0x10).Db(0x8E, 0xE0).Db(0x64, 0xA1).D32(Data + g.DataOff()).Db(0xB8).D32(0x18).Db(0x8E, 0xE0); break;   // fs = flat, a read through it, fs back
                    default: g.Db(0x0F, 0x01, 0x3D).D32(Data + g.DataOff()); break;                                      // invlpg
                }
                if (g.One(2)) g.Simple();
                return true;
            default:
                switch (g.Rnd(4))
                {
                    case 0: g.Db(0xFA); n = 1 + g.Rnd(4); for (int i = 0; i < n; i++) g.Simple(); g.Db(0xFB); break;     // cli ... sti
                    case 1: g.Db(0x9C); g.RegOnly = true; n = g.Rnd(3); for (int i = 0; i < n; i++) g.Simple(); g.RegOnly = ro; g.Db(0x9D); break;   // pushfd ... popfd
                    case 2: g.Db(0x9C, 0xFA); n = 1 + g.Rnd(3); g.RegOnly = true; for (int i = 0; i < n; i++) g.Simple(); g.RegOnly = ro; g.Db(0x9D); break;   // pushfd; cli ... popfd (IF back)
                    default: g.Db(0xFB, 0xF4); break;                                                                    // sti; hlt (an IRQ ends it)
                }
                g.Simple();
                return true;
        }
    }
}
