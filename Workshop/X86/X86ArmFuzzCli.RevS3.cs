// REVIEW of lane S3-reach (branch x64-rev-S3, never merged): the reviewer's own directed templates for --x86armfuzz.
// X86_ARMFUZZ_REVS3=1 (pct X86_ARMFUZZ_REVS3PCT, default 30; X86_ARMFUZZ_REVS3ONLY=n one template). No random number is drawn otherwise.
namespace BrokenNes.Workshop.X86;

internal static partial class X86ArmFuzzCli
{
    private static readonly bool RevOn = Environment.GetEnvironmentVariable("X86_ARMFUZZ_REVS3") is string rv && rv.Length > 0;
    private static readonly int RevPct = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_REVS3PCT"), out int rp) ? rp : 30;
    private static readonly int RevOnly = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_REVS3ONLY"), out int ro) ? ro : -1;

    /// <summary>An instruction only the interpreter runs and that keeps the arithmetic flags (so the block resumes with unknown flags).</summary>
    private static void RevSep(Gen g)
    {
        switch (g.Rnd(4))
        {
            case 0: g.Db(0x0F, 0x20, 0xC0 | g.DReg()); break;                 // mov r32, cr0
            case 1: g.Db(0x0F, 0x20, 0xD8 | g.DReg()); break;                 // mov r32, cr3
            case 2: g.Db(0x0F, 0xA0, 0x0F, 0xA1); break;                      // push fs; pop fs
            default: g.Db(0x0F, 0x01, 0xE0 | g.DReg()); break;                // smsw r32
        }
    }

    private static void RevFlagUse(Gen g)
    {
        int cc = g.Rnd(16);
        switch (g.Rnd(7))
        {
            case 0: g.Db(0x0F, 0x90 | cc, 0xC0 | g.Reg8()); break;                                   // setcc r8
            case 1: g.Db(0x0F, 0x40 | cc, 0xC0 | g.DReg() << 3 | g.AnyReg()); break;                // cmovcc
            case 2: g.Db(0x70 | cc, 0x02, 0x40 | g.DReg(), 0x40 | g.DReg()); break;                 // jcc +2; inc; inc
            case 3: g.Db(g.One(2) ? 0x11 : 0x19, 0xC0 | g.AnyReg() << 3 | g.DReg()); break;         // adc / sbb r, r
            case 4: g.Db(0x9C, 0x58 | g.DReg()); break;                                             // pushfd; pop r
            case 5: g.Db(0xD1, (g.One(2) ? 0xD0 : 0xD8) | g.DReg()); break;                         // rcl / rcr r, 1
            default: g.Db(0x0F, 0x90 | cc, 0xC0 | g.Reg8(), 0x0F, 0x90 | g.Rnd(16), 0xC0 | g.Reg8()); break;
        }
    }

    private static void RevFlagOp(Gen g)
    {
        int size = g.Size(); int r = size == 0 ? g.Reg8() : g.DReg();
        void P() { if (size == 1) g.Db(0x66); }
        int w = size == 0 ? 0 : 1;
        switch (g.Rnd(14))
        {
            case 0: P(); g.Db(0xFE | w, 0xC0 | r); break;                                              // inc
            case 1: P(); g.Db(0xFE | w, 0xC8 | r); break;                                              // dec
            case 2: P(); g.Db(0xF6 | w, 0xD8 | r); break;                                              // neg
            case 3: P(); g.Db(0xF6 | w, 0xE0 | g.AnyReg()); break;                                     // mul (eax edx: may be pointers? no: eax edx are data registers)
            case 4: P(); g.Db(0xF6 | w, 0xE8 | g.AnyReg()); break;                                     // imul 1-op
            case 5: if (size == 0) size = 2; P(); g.Db(0x0F, 0xAF, 0xC0 | g.DReg() << 3 | g.AnyReg()); break;   // imul r, r
            case 6: if (size == 0) size = 2; P(); g.Db(0x6B, 0xC0 | g.DReg() << 3 | g.AnyReg(), g.Rnd(256)); break;
            case 7: P(); g.Db(0xC0 | w, 0xE0 | r, g.Rnd(34)); break;                                   // shl r, imm
            case 8: P(); g.Db(0xC0 | w, 0xE8 | r, g.Rnd(34)); break;                                   // shr
            case 9: P(); g.Db(0xC0 | w, 0xF8 | r, g.Rnd(34)); break;                                   // sar
            case 10: P(); g.Db(0xD0 | w, (0xE0 | g.Rnd(2) << 3 | (g.One(3) ? 0x18 : 0)) | r); break;   // shl / shr / sar by 1
            case 11: P(); g.Db(new[] { 0x00, 0x10, 0x18, 0x28, 0x38, 0x20, 0x08, 0x30 }[g.Rnd(8)] | w, 0xC0 | g.AnyReg() << 3 | r); break;
            case 12: if (size == 0) size = 2; P(); g.Db(0x0F, g.One(2) ? 0xA4 : 0xAC, 0xC0 | g.AnyReg() << 3 | g.DReg(), g.Rnd(34)); break;   // shld / shrd
            default: P(); g.Db(0xD2 | w, 0xE0 | g.Rnd(2) << 3 | r); break;                             // shl / shr by cl
        }
    }

    private static readonly int[] RevMmxOps = { 0xFC, 0xFD, 0xFE, 0xF8, 0xF9, 0xFA, 0xDB, 0xDF, 0xEB, 0xEF, 0x74, 0x75, 0x76, 0x64, 0x65, 0x66, 0xD5, 0xE5, 0xF5, 0x60, 0x61, 0x62, 0x68, 0x69, 0x6A, 0x63, 0x67, 0x6B, 0xEC, 0xED, 0xE8, 0xE9, 0xDC, 0xDD, 0xD8, 0xD9, 0x6F, 0xD1, 0xD2, 0xD3, 0xE1, 0xE2, 0xF1, 0xF2, 0xF3 };

    private static bool RevItem(Gen g, Prog p)
    {
        int k = g.Rnd(12);
        if (g.One(40)) k = 12 + g.Rnd(4);          // (the templates that may end the program)
        if (p.Paging && g.One(25)) k = 16;
        if (g.One(12)) k = 17;
        if (RevOnly >= 0) k = RevOnly;
        // T1-tests: templates 12 to 15 end the program (a fault whose stub halts). 3 uses of 4 now run in the LAST ROUND of main's loop only, so
        // the rest of the program has run by then; X86_ARMFUZZ_REVS3=v1 = the review's own programs, seed for seed.
        if (k is >= 12 and <= 15 && !RevV1 && !g.One(4))
        {
            int q = LastRoundOpen(g);
            bool wrote = RevItemCore(g, p, k);
            if (!wrote) { g.B.RemoveRange(q - 13, 13); return false; }
            LastRoundClose(g, q);
            return true;
        }
        return RevItemCore(g, p, k);
    }

    private static readonly bool RevV1 = Environment.GetEnvironmentVariable("X86_ARMFUZZ_REVS3") == "v1";

    private static bool RevItemCore(Gen g, Prog p, int k)
    {
        switch (k)
        {
            case 0:
            {   // POP through 8F /0 into a register, 32 and 16 bits, and POP ESP
                if (g.One(5)) { g.Db(0x54, 0x8F, 0xC4); return true; }                    // push esp; pop esp (8F C4)
                bool o16 = g.One(3);
                g.Db(0x50 | g.AnyReg());
                if (o16) g.Db(0x66);
                g.Db(0x8F, 0xC0 | g.DReg());
                if (o16) g.Db(0x8D, 0x64, 0x24, 0x02);                                    // lea esp, [esp + 2]
                return true;
            }
            case 1:
            {   // POP into memory (any operand shape)
                var m = g.PickMem(); if (m == null) return false;
                bool o16 = g.One(3);
                g.Db(0x50 | g.AnyReg());
                g.Ins(o16 ? 1 : 2, m, 0, 0, 0x8F);
                if (o16) g.Db(0x8D, 0x64, 0x24, 0x02);
                return true;
            }
            case 2:
            {   // POP [esp + index * scale + d]
                int idx = g.DReg(); bool o16 = g.One(3);
                g.Db(0x83, 0xE0 | idx, 0x07);                                             // and idx, 7
                g.Db(0x8D, 0x64, 0x24, 0xA0);                                             // lea esp, [esp - 60h]
                g.Db(0x50 | g.AnyReg());
                if (o16) g.Db(0x66);
                g.Db(0x8F, 0x44, g.Rnd(4) << 6 | idx << 3 | 4, g.Rnd(4) * 4);
                if (o16) g.Db(0x8D, 0x64, 0x24, 0x02);
                g.Db(0x8D, 0x64, 0x24, 0x60);                                             // lea esp, [esp + 60h]
                return true;
            }
            case 3:
            {   // BSF / BSR with a memory source (often zero or one bit)
                var m = g.PickMem(); if (m == null) return false;
                int size = 1 + g.Rnd(2);
                if (g.One(2)) { g.Ins(2, m, 0, 0, 0xC7); g.D32(g.One(2) ? 0u : g.One(2) ? 0x10000u << g.Rnd(16) : 1u << g.Rnd(32)); }
                g.Ins(size, m, g.DReg(), 0, 0x0F, 0xBC | g.Rnd(2));
                RevFlagUse(g);
                return true;
            }
            case 4:
            {   // MMX with memory operands of every kind
                if (g.RegOnly) return false;
                var m = g.PickMem(); if (m == null) return false;
                int r = g.Rnd(8);
                g.Ins(2, m, r, 0, 0x0F, g.One(2) ? 0x6E : 0x6F);
                int n = 1 + g.Rnd(3);
                for (int i = 0; i < n; i++)
                {
                    var b = g.PickMem(); if (b == null) break;
                    g.Ins(2, b, g.One(3) ? g.Rnd(8) : r, 0, 0x0F, RevMmxOps[g.Rnd(RevMmxOps.Length)]);
                }
                var c = g.PickMem(); if (c == null) return true;
                g.Ins(2, c, g.One(3) ? g.Rnd(8) : r, 0, 0x0F, g.One(2) ? 0x7E : 0x7F);
                if (g.One(3)) { var d = g.PickMem(); if (d != null) g.Ins(2, d, 0, 0, 0xD9); g.Db(0xDD, 0xD8); }   // fld m32; fstp st0 (x87 after MMX without EMMS)
                if (g.One(2)) g.Db(0x0F, 0x77);
                return true;
            }
            case 5:
            {   // XCHG with memory: LOCK, every size, a pointer register as the operand, the stack
                int kind = g.Rnd(4);
                if (kind == 0)
                {
                    var m = g.PickMem(); if (m == null) return false;
                    int size = g.Size();
                    g.Db(0xF0); g.Ins(size, m, size == 0 ? g.Reg8() : g.DReg(), 0, size == 0 ? 0x86 : 0x87);
                }
                else if (kind == 1) { int pr = g.PReg(); g.Db(0x50 | pr, 0x87, 0x40 | pr << 3 | pr, g.Rnd(64), 0x58 | pr); }   // push p; xchg p, [p + d]; pop p
                else if (kind == 2) { g.Db(0x50 | g.AnyReg(), 0x87, 0x04 | g.DReg() << 3, 0x24, 0x58 | g.DReg()); }             // push r; xchg r, [esp]; pop r
                else { g.Db(0x50 | g.AnyReg(), 0x66, 0x87, 0x44 | g.DReg() << 3, 0x24, 0x02, 0x58 | g.DReg()); }                // xchg r16, [esp + 2]
                return true;
            }
            case 6:
            {   // BT family, memory with a register bit offset, any operand shape, negative offsets
                var m = g.PickMem(); if (m == null) return false;
                int size = 1 + g.Rnd(2), kk = g.Rnd(4), br = g.DReg();
                if (g.One(4)) g.Db(0xB8 | br).D32(0u - (uint)g.Rnd(300)); else g.Db(0x81, 0xE0 | br).D32(0x1FF);
                g.Ins(size, m, br, 0, 0x0F, 0xA3 | kk << 3);
                RevFlagUse(g);
                return true;
            }
            case 7:
            {   // an operation, an interpreter-only instruction that keeps the flags, a reader of the flags (the block resumes with unknown flags)
                if ((g.Avoid & 15) != 0) return false;
                if (!g.One(3))
                {   // boundary operands: the overflow / carry / auxiliary cases of INC DEC NEG IMUL MUL and the shifts are single values
                    uint[] bv = { 0, 1, 0x7F, 0x80, 0xFF, 0x7FFF, 0x8000, 0xFFFF, 0x7FFFFFFF, 0x80000000, 0xFFFFFFFF, 0x7FFF7F7F, 0x80008080, 0x7FFFFFFE, 0x80000001, 0xFFFF8000, 0xFFFFFF80, 0x0F, 0x10, 0x8000007F, 0x7FFF8000, 0x00FF00FF, 0xC0000000, 0x40000000, 2, 0xFE };
                    for (int r = 0; r < 4; r++) if (!g.One(4)) g.Db(0xB8 | r).D32(bv[g.Rnd(bv.Length)]);
                }
                if (g.One(4)) g.Simple(); else RevFlagOp(g);
                RevSep(g);
                RevFlagUse(g);
                if (g.One(3)) RevFlagUse(g);
                return true;
            }
            case 8:
            {   // CLI ... STI with an instruction after it (an interrupt raised meanwhile is taken after the instruction that follows STI)
                g.Db(0xFA);
                bool ro = g.RegOnly; g.RegOnly = true; int n = g.Rnd(3); for (int i = 0; i < n; i++) g.Simple(); g.RegOnly = ro;
                g.Db(0xFB);
                g.Db(0x40 | g.DReg()); if (g.One(2)) g.Db(0x8C, 0xC0 | g.Rnd(6) << 3 | g.DReg());
                return true;
            }
            case 9:
            {   // a 16-bit stack segment (GDT entry 28h made here) around stack instructions, then the old SS again
                if ((g.Avoid & 15) != 0 || g.RegOnly) return false;
                g.Db(0x65, 0xC7, 0x05).D32(Gdt + 0x28).D32(0x0000FFFF).Db(0x65, 0xC7, 0x05).D32(Gdt + 0x2C).D32(0x008F9300);   // data, base 0, 4 GB, B = 0
                g.Db(0x65, 0xC6, 0x05).D32(Sys).Db(0x2F).Db(0x65, 0x0F, 0x01, 0x15).D32(Sys);                                  // GDT limit 2Fh; lgdt gs:[Sys]
                g.Db(0x8C, 0xD2, 0xB8).D32(0x28).Db(0x8E, 0xD0);                                                               // mov edx, ss; mov eax, 28h; mov ss, eax
                int n = 1 + g.Rnd(4);
                for (int i = 0; i < n; i++)
                    switch (g.Rnd(7))
                    {
                        case 0: g.Db(0x50 | g.Rnd(4), 0x58 | (g.One(2) ? 0 : 1)); break;                    // push r; pop eax / ecx
                        case 1: { int sr = g.Rnd(4); g.Db(0x06 | sr << 3, 0x58 | (g.One(2) ? 0 : 1)); break; }   // push sreg; pop
                        case 2: g.Db(0x50 | g.Rnd(4), 0x8F, 0xC0 | (g.One(2) ? 0 : 1)); break;              // push r; pop (8F) r
                        case 3: g.Db(0x50 | g.Rnd(4), 0x8F, 0x05).D32(Data + (g.DataOff() & 0xEFF0)); break; // push r; pop [abs]
                        case 4: g.Db(0xE8).D32(0).Db(0x58 | (g.One(2) ? 0 : 1)); break;                     // call next; pop
                        case 5: g.Db(0x9C, 0x58 | (g.One(2) ? 0 : 1)); break;                               // pushfd; pop
                        default: g.Db(0x6A, g.Rnd(128), 0x0F, 0xA0, 0x58 | 1, 0x58 | 0); break;             // push imm8; push fs; pop ecx; pop eax
                    }
                g.Db(0x8E, 0xD2);                                                                            // mov ss, edx
                return true;
            }
            case 10:
            {   // a store into the next instruction's immediate by forms the lane makes native: POP m, MOVD / MOVQ m, MOV m16, Sreg
                if ((g.Avoid & 1) != 0 || g.RegOnly) return false;
                int kind = g.Rnd(4);
                if (kind == 0) { g.Db(0x6A, g.Rnd(128)); uint at = g.Here + 7 + 1; g.Db(0x65, 0x8F, 0x05).D32(at); g.Db(0xB8).D32(0x11223344); }                 // push imm8; pop gs:[imm of mov eax]
                else if (kind == 1) { g.Db(0x0F, 0x6E, 0xC0 | g.Rnd(4)); uint at = g.Here + 8 + 1; g.Db(0x65, 0x0F, 0x7E, 0x05).D32(at); g.Db(0xB8).D32(0x55667788); }   // movd mm0, r; movd gs:[at], mm0
                else if (kind == 2) { g.Db(0xB8).D32(0x90909090).Db(0x0F, 0x6E, 0xC8, 0x0F, 0x62, 0xC9); uint at = g.Here + 8 + 1; g.Db(0x65, 0x0F, 0x7F, 0x0D).D32(at); g.Db(0xB8).D32(0x01020304).Db(0x40, 0x40, 0x40, 0x40); }   // movq gs:[at], mm1 (8 bytes: the imm and the next instruction's first bytes stay valid: 05 imm32 rewritten partly)
                else { uint at = g.Here + 7 + 1; g.Db(0x65, 0x8C, 0x25).D32(at); g.Db(0xB8).D32(0x0BADF00D); }                                                     // mov gs:[at], fs
                g.Db(0x0F, 0x77);
                return true;
            }
            case 11:
            {   // MOV m16, Sreg and PUSH Sreg mixed with segment loads the interpreter runs (the record must follow)
                if ((g.Avoid & 1) != 0) return false;
                g.Db(0x0F, 0xA0, 0x6A, g.One(2) ? 0x10 : 0x20, 0x0F, 0xA1);                // push fs; push 10h / 20h; pop fs
                g.Db(0x8C, 0xE0 | g.DReg());                                                // mov r, fs
                if (g.One(2)) { g.Db(0x0F, 0xA0, 0x58 | g.DReg()); }                        // push fs; pop r
                var m = g.PickMem(); if (m != null) g.Ins(2, m, 4, 0, 0x8C);                // mov m16, fs
                g.Db(0x0F, 0xA1);                                                           // pop fs
                g.Db(0x8C, 0xE0 | g.DReg());
                return true;
            }
            case 12:
            {   // the trap flag set by POPFD: #DB after the instruction that follows (its stub halts: the program ends here)
                g.Db(0x9C, 0x81, 0x0C, 0x24).D32(0x100).Db(0x9D);                           // pushfd; or dword [esp], 100h; popfd
                g.Db(0x40 | g.DReg(), 0x40 | g.DReg(), 0x40 | g.DReg(), 0x90, 0xF4);
                return true;
            }
            case 13:
            {   // a fault inside one of the lane's native forms on the unmapped page (with paging: #PF, whose stub halts)
                uint a = Unmapped - (uint)(g.One(2) ? g.Rnd(8) : 0) + (uint)(g.One(3) ? 0x10 : 0);
                switch (g.Rnd(7))
                {
                    case 0: g.Db(0x50 | g.AnyReg(), 0x8F, 0x05).D32(a); break;              // push r; pop [a]
                    case 1: g.Db(0x87, 0x05 | g.DReg() << 3).D32(a); break;                 // xchg r, [a]
                    case 2: g.Db(0x0F, 0xBA, 0x2D).D32(a).Db(g.Rnd(32)); break;             // bts dword [a], imm
                    case 3: g.Db(0x0F, 0xBC, 0x05 | g.DReg() << 3).D32(a); break;           // bsf r, [a]
                    case 4: g.Db(0x0F, 0x7F, 0x05 | g.Rnd(8) << 3).D32(a); break;           // movq [a], mm
                    case 5: g.Db(0x0F, 0xFC, 0x05 | g.Rnd(8) << 3).D32(a); break;           // paddb mm, [a]
                    default: g.Db(0x8C, 0x05 | g.Rnd(6) << 3).D32(a); break;                // mov [a], sreg
                }
                g.Db(0x90);
                return true;
            }
            case 14:
            {   // a read-only page (paging only): the write of POP m / XCHG / BTS / MOVQ m / MOV m, Sreg faults after its read succeeded
                if (!p.Paging || (g.Avoid & 1) != 0) return false;
                uint pg = Data + 0xD000, pte = Pt + (pg >> 12) * 4;
                g.Db(0x65, 0x81, 0x25).D32(pte).D32(~2u).Db(0x0F, 0x20, 0xD8, 0x0F, 0x22, 0xD8);   // and dword gs:[pte], ~2; mov eax, cr3; mov cr3, eax
                uint a = pg + (uint)(g.One(3) ? 0xFFE : g.Rnd(0xFF0));
                switch (g.Rnd(5))
                {
                    case 0: g.Db(0x50 | g.AnyReg(), 0x8F, 0x05).D32(a); break;
                    case 1: g.Db(0x87, 0x05 | g.DReg() << 3).D32(a); break;
                    case 2: g.Db(0x0F, 0xBA, 0x2D).D32(a).Db(g.Rnd(32)); break;
                    case 3: g.Db(0x0F, 0x7F, 0x05 | g.Rnd(8) << 3).D32(a); break;
                    default: g.Db(0x8C, 0x05 | g.Rnd(6) << 3).D32(a); break;
                }
                g.Db(0x90);
                return true;
            }
            case 16:
            {   // (paging) on the N-th run the code page under the running block is mapped to a copy whose next MOV has another immediate;
                // MOV CR3 (the interpreter's) flushes: the block must NOT go on natively with the old code
                if (!p.Paging || g.RegOnly || (g.Avoid & 15) != 0) return false;
                uint cnt = Vars + 0xC0 + 4 * (uint)g.Rnd(16);
                g.Db(0x9C, 0x60);                                                            // pushfd; pushad
                g.Db(0xFF, 0x05).D32(cnt).Db(0x83, 0x3D).D32(cnt).Db(3 + g.Rnd(4));           // inc dword [cnt]; cmp dword [cnt], n
                int jne = g.B.Count; g.Db(0x75, 0x00);                                       // jne skip
                uint movAt = g.Here + 5 + 5 + 5 + 2 + 7 + 10 + 3 + 3;                        // the MOV EAX, imm32 below
                uint page = movAt & ~0xFFFu, spare = 0x380000 + ((page - Code) & 0x1F000);
                g.Db(0xBE).D32(page).Db(0xBF).D32(spare).Db(0xB9).D32(0x400).Db(0xF3, 0xA5); // mov esi, page; mov edi, spare; mov ecx, 400h; rep movsd
                g.Db(0xC6, 0x05).D32(spare + ((movAt + 1) & 0xFFF)).Db(0x77);                // mov byte [spare + imm's offset], 77h
                g.Db(0xC7, 0x05).D32(Pt + (page >> 12) * 4).D32(spare | 7);                  // the page table entry
                g.Db(0x0F, 0x20, 0xD8, 0x0F, 0x22, 0xD8);                                    // mov eax, cr3; mov cr3, eax
                if (g.Here != movAt) throw new InvalidOperationException("rev16 layout");
                g.Db(0xB8).D32(0x00000011);                                                  // mov eax, 11h (77h in the copy)
                g.Db(0xA3).D32(Vars + 0xA0 + 4 * (uint)g.Rnd(8));                            // mov [..], eax
                g.B[jne + 1] = (byte)(g.B.Count - (jne + 2));
                g.Db(0x61, 0x9D);                                                            // popad; popfd
                return true;
            }
            case 17:
            {   // ONE MMX instruction as the first after EMMS / FNINIT / FLD1 (TOP and the tags must become the MMX ones), then the tags are read
                if (g.RegOnly || (g.Avoid & 1) != 0) return false;
                switch (g.Rnd(4)) { case 0: g.Db(0x0F, 0x77); break; case 1: g.Db(0xDB, 0xE3); break; case 2: g.Db(0xD9, 0xE8); break; default: g.Db(0xDB, 0xE3, 0xD9, 0xE8, 0xD9, 0xEE); break; }
                int kind = g.Rnd(6);
                if (kind == 0) g.Db(0x0F, 0x71 + g.Rnd(3), 0xC0 | (g.One(2) ? 2 : 6) << 3 | g.Rnd(8), g.Rnd(70));
                else if (kind == 1) g.Db(0x0F, 0x71 + g.Rnd(2), 0xE0 | g.Rnd(8), g.Rnd(40));                      // psraw / psrad imm
                else if (kind == 2) g.Db(0x0F, RevMmxOps[g.Rnd(RevMmxOps.Length)], 0xC0 | g.Rnd(8) << 3 | g.Rnd(8));
                else if (kind == 3) { var m = g.PickMem(); if (m == null) return false; g.Ins(2, m, g.Rnd(8), 0, 0x0F, RevMmxOps[g.Rnd(RevMmxOps.Length)]); }
                else if (kind == 4) { var m = g.PickMem(); if (m == null) return false; g.Ins(2, m, g.Rnd(8), 0, 0x0F, g.One(2) ? 0x7E : 0x7F); }
                else g.Db(0x0F, g.One(2) ? 0x7E : 0x6E, 0xC0 | g.Rnd(8) << 3 | g.DReg());
                g.Db(0x83, 0xEC, 0x1C, 0xD9, 0x34, 0x24, 0x83, 0xC4, 0x1C);                                       // sub esp, 28; fnstenv [esp]; add esp, 28 (the tag word lands in the hashed stack window)
                g.Db(0xDF, 0xE0);                                                                                 // fnstsw ax (TOP)
                return true;
            }
            default:
            {   // an x87 exception left pending (unmasked divide by zero), then MMX / FWAIT: #MF only with CR0.NE (else nothing: IGNNE)
                if (g.RegOnly || (g.Avoid & 1) != 0) return false;
                if (g.One(2)) g.Db(0x0F, 0x20, 0xC0, 0x0C, 0x20, 0x0F, 0x22, 0xC0);          // mov eax, cr0; or al, 20h (NE); mov cr0, eax
                g.Db(0x6A, 0x7B, 0xD9, 0x2C, 0x24, 0x58);                                    // push 37Bh & FF.. : fldcw [esp] (zero-divide unmasked); pop eax
                g.Db(0xD9, 0xE8, 0xD9, 0xEE, 0xDE, 0xF9);                                    // fld1; fldz; fdivp
                if (g.One(2)) g.Db(0x9B); else g.Db(0x0F, g.One(2) ? 0x6E : 0xEF, 0xC0 | g.Rnd(8) << 3 | g.Rnd(4));
                g.Db(0x90, 0xDB, 0xE3);                                                      // nop; fninit
                return true;
            }
        }
    }
}
