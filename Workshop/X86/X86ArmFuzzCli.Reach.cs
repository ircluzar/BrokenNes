// x64 megasprint, wave 3a, lane S3-reach: DIRECTED TEMPLATES for --x86armfuzz, for the forms the lane makes native and the stock
// generator does not write (or writes only in one shape). The stock generator reaches them through one marked line ("// S3 reach hook").
//
// NOTHING CHANGES WHAT A SEED MEANS UNLESS X86_ARMFUZZ_REACH IS SET: no random number is drawn here otherwise.
//   X86_ARMFUZZ_REACH=1       the templates take X86_ARMFUZZ_REACHPCT percent (default 25) of a function's items
//   X86_ARMFUZZ_REACHONLY=n   only template n
//   X86_ARMFUZZ_REACH=v1      the lane's programs as its report ran them (see the T1-tests note above ReachItem)
// The switches are read by the parent and by its children alike (environment), so both arms run the same programs.
//
// TEMPLATES: 0 FWAIT; 1 PUSHFD, CLI, an item, POPFD; 2 MOV r32 / r16, Sreg; 3 MOV m16, Sreg; 4 PUSH Sreg (all six, with and without
// 66h) + POP reg; 5 BSF / BSR with a source that is often zero; 6 POP Ev into the stack itself (the address uses ESP after the pop),
// 32 and 16-bit; 7 XCHG reg, mem in every size; 8 BT / BTS / BTR / BTC reg, reg and r/m, imm8; 9 BSWAP; 10 an MMX pair around EMMS;
// 11 SAHF / LAHF; 12 SHLD / SHRD; 13 CMPXCHG / XADD; 14 CR0.TS on, then FWAIT / MMX (#NM: ends the program); 15 a ring-3 excursion
// (TSS and ring-3 segments made in place) with CLI / FWAIT / MOV r, Sreg / PUSH Sreg / MMX in a loop, ended by a fault; 16 a store into the
// next instruction's immediate; 17 FS changed by POP FS around reads through FS.

namespace BrokenNes.Workshop.X86;

internal static partial class X86ArmFuzzCli
{
    private static readonly bool ReachOn = Environment.GetEnvironmentVariable("X86_ARMFUZZ_REACH") is string rv && rv.Length > 0 && ReachSay();
    private static readonly int ReachPct = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_REACHPCT"), out int rp) ? rp : 25;
    private static readonly int ReachOnly = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_REACHONLY"), out int ro) ? ro : -1;
    private static bool ReachSay()
    {
        if (Environment.GetCommandLineArgs().Contains("--child")) return true;
        Console.Error.WriteLine($"x86armfuzz: X86_ARMFUZZ_REACH: lane S3-reach's directed templates are ON (pct {Environment.GetEnvironmentVariable("X86_ARMFUZZ_REACHPCT") ?? "25"}, only {Environment.GetEnvironmentVariable("X86_ARMFUZZ_REACHONLY") ?? "-"}): the seeds are NOT the stock generator's programs");
        return true;
    }

    // T1-tests (the standard test net): with these templates only 91 of 300 programs reached main's HLT (review of S3, issue 4). Three causes, fixed
    // here unless X86_ARMFUZZ_REACH=v1 (the lane's own programs, seed for seed, to replay a seed its report names):
    //  - template 6, 16-bit: the stack was left 4 bytes off ("sub esp, 2" where "add esp, 2" is due), so the function's RET went to the pushed
    //    register's value: 1 program in 9 ran wild (#PF at EIP 0, #UD inside the GDT, ...);
    //  - template 9: 66h + BSWAP is #UD on this CPU: it ended the program the first time it ran (1 program in 6);
    //  - templates 14 and 15 end the program by design (#NM, ring-3 #GP): they did so in whichever round came first.
    // Now 6 is balanced, and the faulting forms run in the LAST ROUND of main's loop in 3 uses of 4 (the stock generator's Probe does the
    // same), so the rest of the program has run, compiled, by then; 1 use in 4 keeps the old shape (a fault in the first round).
    private static readonly bool ReachV1 = Environment.GetEnvironmentVariable("X86_ARMFUZZ_REACH") == "v1";

    private static bool ReachItem(Gen g, Prog p)
    {
        int k = g.Rnd(14); if (g.One(8)) k = 16 + g.Rnd(2);
        if (g.One(60)) k = 14 + g.Rnd(2);   // (the two templates that end the program: seldom)
        if (ReachOnly >= 0) k = ReachOnly;
        switch (k)
        {
            case 0: g.Db(0x9B); return true;
            case 1:
            {
                g.Db(0x9C, 0xFA);
                bool ro = g.RegOnly; g.RegOnly = true; if (g.One(2)) g.Simple(); g.RegOnly = ro;
                g.Db(0x9D);
                return true;
            }
            case 2:
            {
                if (g.One(3)) g.Db(0x66);
                g.Db(0x8C, 0xC0 | g.Rnd(6) << 3 | g.DReg());
                return true;
            }
            case 3:
            {
                var m = g.PickMem(); if (m == null) return false;
                g.Ins(2, m, g.Rnd(6), 0, 0x8C);
                return true;
            }
            case 4:
            {
                bool o16 = g.One(3); int sr = g.Rnd(6);
                if (o16) g.Db(0x66);
                if (sr < 4) g.Db(0x06 | sr << 3); else g.Db(0x0F, sr == 4 ? 0xA0 : 0xA8);
                if (o16) g.Db(0x66);
                g.Db(0x58 | g.DReg());
                return true;
            }
            case 5:
            {
                int size = 1 + g.Rnd(2), dst = g.DReg(), src = g.DReg();
                if (g.One(2)) g.Db(0x31, 0xC0 | src << 3 | src);          // xor src, src
                else if (g.One(2)) g.Db(0x83, 0xE0 | src, 1 << g.Rnd(7));   // and src, bit
                if (size == 1) g.Db(0x66);
                g.Db(0x0F, 0xBC | g.Rnd(2), 0xC0 | dst << 3 | src);
                return true;
            }
            case 6:
            {
                bool o16 = g.One(3);
                g.Db(0x83, 0xEC, 12);                                       // sub esp, 12
                g.Db(0x50 | g.AnyReg());                                    // push r32
                if (o16) g.Db(0x66);
                int d = g.Rnd(3) * 4;
                if (g.One(2)) g.Db(0x8F, 0x44, 0x24, d); else if (g.One(2)) g.Db(0x8F, 0x04, 0x24); else g.Db(0x8F, 0x84, 0x24).D32((uint)d);
                if (o16) g.Db(0x83, ReachV1 ? 0xEC : 0xC4, 2);              // (the 16-bit pop took 2 bytes: add esp, 2; "v1": the lane's sub esp, 2, which leaves the stack 4 bytes off)
                for (int i = 0; i < 3; i++) g.Db(0x58 | g.DReg());
                return true;
            }
            case 7:
            {
                var m = g.PickMem(); if (m == null) return false;
                int size = g.Size();
                g.Ins(size, m, size == 0 ? g.Reg8() : g.DReg(), 0, size == 0 ? 0x86 : 0x87);
                return true;
            }
            case 8:
            {
                int size = 1 + g.Rnd(2), kk = g.Rnd(4);
                if (g.One(3) && !g.RegOnly)
                {   // BT.. m, r: the bit offset moves the address (signed, in operand-size units); the offset is kept small
                    int br = g.DReg();
                    if (g.One(3)) g.Db(0xB8 | br).D32(0u - (uint)g.Rnd(200)); else g.Db(0x81, 0xE0 | br).D32(0xFF);   // mov r, -n / and r, FFh
                    var bm = new MemOp { Sib = -1, Mod = 0, Rm = 5, Disp = Data + 0x100 + (uint)g.Rnd(0xE000), DispLen = 4 };
                    if (g.One(4)) g.Db(0xF0);                                                     // (LOCK: allowed for BTS / BTR / BTC on memory)
                    g.Ins(size, bm, br, 0, 0x0F, 0xA3 | (g.B[^1] == 0xF0 && kk == 0 ? 1 : kk) << 3);
                    return true;
                }
                if (g.One(2)) g.Ins(size, null, g.AnyReg(), kk == 0 ? g.AnyReg() : g.DReg(), 0x0F, 0xA3 | kk << 3);
                else { var m = g.One(2) ? g.PickMem() : null; g.Ins(size, m, 4 + kk, kk == 0 ? g.AnyReg() : g.DReg(), 0x0F, 0xBA); g.Db(g.Rnd(256)); }
                return true;
            }
            case 9:
            {
                if (!g.One(4)) { g.Db(0x0F, 0xC8 | g.DReg()); return true; }
                int q9 = ReachV1 || g.One(4) ? -1 : LastRoundOpen(g);       // (66h + BSWAP: #UD here, its stub halts)
                g.Db(0x66, 0x0F, 0xC8 | g.DReg());
                if (q9 >= 0) LastRoundClose(g, q9);
                return true;
            }
            case 10:
            {
                if (g.RegOnly) return false;
                g.Db(0x0F, 0x6E, 0xC0 | g.Rnd(8) << 3 | g.AnyReg());       // movd mm, r32
                g.Db(0x0F, 0x6E, 0xC0 | g.Rnd(8) << 3 | g.AnyReg());
                int[] ops = { 0xFC, 0xFD, 0xFE, 0xF8, 0xF9, 0xFA, 0xDB, 0xDF, 0xEB, 0xEF, 0x74, 0x75, 0x76, 0x64, 0x65, 0x66, 0xD5, 0xE5, 0xF5, 0x60, 0x61, 0x62, 0x68, 0x69, 0x6A, 0x63, 0x67, 0x6B, 0xEC, 0xED, 0xE8, 0xE9, 0xDC, 0xDD, 0xD8, 0xD9, 0x6F, 0x7F, 0xD1, 0xD2, 0xD3, 0xE1, 0xE2, 0xF1, 0xF2, 0xF3 };
                int n = 1 + g.Rnd(4);
                for (int i = 0; i < n; i++) g.Db(0x0F, ops[g.Rnd(ops.Length)], 0xC0 | g.Rnd(8) << 3 | g.Rnd(8));
                if (g.One(2)) g.Db(0x0F, 0x71 + g.Rnd(3), 0xC0 | (g.One(2) ? 2 : 6) << 3 | g.Rnd(8), g.Rnd(70));
                g.Db(0x0F, 0x7E, 0xC0 | g.Rnd(8) << 3 | g.DReg());         // movd r32, mm
                if (g.One(2)) g.Db(0x0F, 0x77);                             // emms
                return true;
            }
            case 11: if ((g.Avoid & 1) != 0) return false; g.Db(g.One(2) ? 0x9E : 0x9F); return true;
            case 12:
            {
                if ((g.Avoid & 2) != 0) return false;
                int size = 1 + g.Rnd(2); bool right = g.One(2), cl = g.One(2);
                var m = g.One(3) ? g.PickMem() : null;
                g.Ins(size, m, g.AnyReg(), g.DReg(), 0x0F, (right ? 0xAC : 0xA4) | (cl ? 1 : 0)); if (!cl) g.Db(g.Rnd(40));
                return true;
            }
            case 14:
            {   // CR0.TS (and MP) on, then FWAIT or an MMX instruction: #NM, whose stub halts (the program ends here)
                int q14 = ReachV1 || g.One(4) ? -1 : LastRoundOpen(g);
                g.Db(0x0F, 0x20, 0xC0, 0x0C, g.One(4) ? 0x08 : 0x0A, 0x0F, 0x22, 0xC0);   // mov eax, cr0; or al, TS (| MP); mov cr0, eax
                if (g.One(2)) g.Db(0x9B); else g.Db(0x0F, g.One(2) ? 0x6E : 0xEF, 0xC0 | g.Rnd(8) << 3 | g.Rnd(8));
                g.Db(0x90, 0xF4);
                if (q14 >= 0) LastRoundClose(g, q14);
                return true;
            }
            case 15:
            {   // ring 3 and back through a fault: a TSS and ring-3 segments are made here (GDT entries 28 / 30 / 38), IRETD goes to
                // ring 3 with IOPL 0 or 3, a loop of CLI / FWAIT / MOV r, Sreg / PUSH Sreg runs there, HLT faults (#GP: the stub halts)
                bool iopl3 = g.One(2);
                int q15 = ReachV1 || g.One(4) ? -1 : LastRoundOpen(g);
                g.Db(0x81, 0xEC).D32(0x100).Db(0x89, 0xE3);                                   // sub esp, 100h; mov ebx, esp
                g.Db(0x8D, 0x83).D32(0x100).Db(0x36, 0x89, 0x43, 0x04);                       // lea eax, [ebx + 100h]; mov ss:[ebx + 4], eax (ESP0)
                g.Db(0x36, 0xC7, 0x43, 0x08).D32(0x10);                                       // mov dword ss:[ebx + 8], 10h (SS0)
                g.Db(0x65, 0xC7, 0x05).D32(Gdt + 0x28).D32(0x0000FFFF).Db(0x65, 0xC7, 0x05).D32(Gdt + 0x2C).D32(0x00CFFB00);   // code, DPL 3
                g.Db(0x65, 0xC7, 0x05).D32(Gdt + 0x30).D32(0x0000FFFF).Db(0x65, 0xC7, 0x05).D32(Gdt + 0x34).D32(0x00CFF300);   // data, DPL 3
                g.Db(0x89, 0xD8, 0xC1, 0xE0, 0x10, 0x83, 0xC8, 0x67).Db(0x65, 0xA3).D32(Gdt + 0x38);                           // TSS descriptor, low: base << 16 | 67h
                g.Db(0x89, 0xD8, 0xC1, 0xE8, 0x10, 0x89, 0xC1, 0x25).D32(0xFF).Db(0x81, 0xE1).D32(0xFF00).Db(0xC1, 0xE1, 0x10, 0x09, 0xC8, 0x0D).D32(0x8900).Db(0x65, 0xA3).D32(Gdt + 0x3C);
                g.Db(0x36, 0x66, 0xC7, 0x43, 0x70, 0x3F, 0x00).Db(0x36, 0xC7, 0x43, 0x72).D32(Gdt).Db(0x36, 0x0F, 0x01, 0x53, 0x70);   // lgdt ss:[ebx + 70h] (limit 3Fh)
                g.Db(0x66, 0xB8, 0x38, 0x00, 0x0F, 0x00, 0xD8);                               // mov ax, 38h; ltr ax
                g.Db(0x9C, 0x58, 0x25).D32(~0x3000u); if (iopl3) g.Db(0x0D).D32(0x3000);      // pushfd; pop eax; IOPL = 0 / 3
                g.Db(0x6A, 0x33).Db(0x8D, 0x8B).D32(0xF0).Db(0x51, 0x50, 0x6A, 0x2B);         // push 33h; lea ecx, [ebx + F0h]; push ecx; push eax; push 2Bh
                uint r3 = g.Here + 6; g.Db(0x68).D32(r3).Db(0xCF);                                      // push ring3; iretd
                g.Db(0xB9).D32((uint)(20 + g.Rnd(60)));                                       // ring3: mov ecx, n
                uint top = g.Here;
                int n = 1 + g.Rnd(4);
                for (int i = 0; i < n; i++)
                    switch (g.Rnd(5))
                    {
                        case 0: g.Db(0x9B); break;
                        case 1: g.Db(0x8C, 0xC0 | g.Rnd(6) << 3 | 2); break;                 // mov edx, sreg
                        case 2: { int sr = g.Rnd(4); g.Db(0x06 | sr << 3, 0x5A); break; }    // push sreg; pop edx
                        case 3: g.Db(0x0F, 0xEF, 0xC0 | g.Rnd(8) << 3 | g.Rnd(8)); break;    // pxor
                        default: g.Db(0x42); break;
                    }
                if (iopl3) g.Db(0xFA);                                                        // cli (allowed with IOPL 3)
                g.Db(0x49, 0x75, (int)(top - (g.Here + 3)) & 0xff);                           // dec ecx; jnz top
                g.Db(0xFA, 0x42, 0xF4, 0xEB, 0xFD);                                           // cli (IOPL 0: #GP); inc edx; hlt (#GP); jmp to it
                if (q15 >= 0) LastRoundClose(g, q15);
                return true;
            }
            case 16:
            {   // a store into the instruction after it (an immediate byte), through GS (flat): the store leaves native code (a compiled
                // line), the interpreter does it, and the block must NOT go on natively with the old immediate
                int kind = g.Rnd(3);
                if (kind == 1 && (g.Avoid & 8) != 0) kind = 0;
                uint at = g.Here + (kind == 2 ? 9u : 7u) + 2;                                   // the imm8 of the ADD below
                if (kind == 0) g.Db(0x65, 0xFE, 0x05).D32(at);                                  // inc byte gs:[at]
                else if (kind == 1) g.Db(0x65, 0x86, 0x1D).D32(at);                             // xchg gs:[at], bl
                else g.Db(0x65, 0x0F, 0xBA, 0x3D).D32(at).Db(g.Rnd(8));                         // btc dword gs:[at], imm8
                g.Db(0x83, 0xC0 | g.DReg(), 0x11);                                              // add r, 11h (the byte that changes)
                return true;
            }
            case 17:
            {   // FS changes under the block through instructions the interpreter runs (POP FS, LFS), then a read through FS, then back
                if ((g.Avoid & 1) != 0) return false;
                uint d = Low16 + (uint)g.Rnd(0x800);
                g.Db(0x0F, 0xA0, 0x6A, g.One(2) ? 0x10 : 0x20, 0x0F, 0xA1);                    // push fs; push 10h / 20h; pop fs
                g.Db(0x64, 0x8B, 0x05).D32(d);                                                  // mov eax, fs:[d]
                if (g.One(2)) g.Db(0x64, 0x03, 0x05).D32(d + 4);                                // add eax, fs:[d + 4]
                g.Db(0x0F, 0xA1);                                                               // pop fs
                g.Db(0x64, 0x33, 0x05).D32(g.DataOff() & 0xEFF0);                               // xor eax, fs:[..] (FS = 18h again)
                return true;
            }
            default:
            {
                if ((g.Avoid & 1) != 0) return false;
                int size = g.Size(); var m = g.One(2) ? g.PickMem() : null;
                g.Ins(size, m, size == 0 ? g.Reg8() : g.DReg(), size == 0 ? g.Reg8() : g.DReg(), 0x0F, (g.One(2) ? 0xC0 : 0xB0) | (size == 0 ? 0 : 1));
                return true;
            }
        }
    }
}
