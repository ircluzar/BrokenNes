// x64 megasprint, wave 3B, lane B2-forms: DIRECTED TEMPLATES for --x86armfuzz, for the forms the lane makes native
// (X64Backend.Forms.cs). The stock generator reaches them through one marked line ("// B2 forms hook").
//
// NOTHING CHANGES WHAT A SEED MEANS UNLESS X86_ARMFUZZ_FORMS IS SET: no random number is drawn here otherwise.
//   X86_ARMFUZZ_FORMS=1       the templates take X86_ARMFUZZ_FORMSPCT percent (default 25) of a function's items
//   X86_ARMFUZZ_FORMS=2       the same plus template 5 (POPFD) and POPFD in template 4's ring-3 loop (a different program per seed
//                             than with =1: the gates of the first three switches were run with =1)
//   X86_ARMFUZZ_FORMSONLY=n   only template n
//
// TEMPLATES: 0 CLI, an item, STI, items (the interrupts the fuzzer raises at batch starts are pending under the CLI, so STI meets a
// pending interrupt; the batch lengths are random, so STI also meets the last step of a batch); 1 the idle loop's shape: PAUSE, STI,
// NOP, NOP, CLI ... STI; 2 SHLD / SHRD r/m32, r32, imm8 with the counts that matter (0, 1, 31, 32, any); 3 MOV stores and loads of
// every size and x87 stores / loads on the device window (only with the device; else ordinary data: the slow path is then a TLB
// miss or a split); 4 a ring-3 excursion with STI / PAUSE in a loop (IOPL 3) that ends with STI at IOPL 0 (#GP) or a fault;
// 5 (FORMS=2) PUSHFD, PUSH imm32, POPFD with any IOPL / IF / AC / ID / VM / RF image (never TF, DF, NT), the result read back with
// PUSHFD / POP r and a SETcc, then the saved flags popped again (in ring 0, and in ring 3 with IOPL 0 or 3 inside template 4);
// 6 (FORMS=3, which also has 5) a flag producer, 0-2 instructions that keep the flags (also a MOV on the device window), 1-2 consumers
// (Jcc, SETcc, CMOVcc, ADC, SBB); 7 (FORMS=3) a loop of a logic producer, a device-window MOV and a consumer.

namespace BrokenNes.Workshop.X86;

internal static partial class X86ArmFuzzCli
{
    private static readonly bool FormsOn = Environment.GetEnvironmentVariable("X86_ARMFUZZ_FORMS") is string fv && fv.Length > 0 && FormsSay();
    private static readonly int FormsPct = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_FORMSPCT"), out int fp) ? fp : 25;
    private static readonly int FormsOnly = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_FORMSONLY"), out int fo) ? fo : -1;
    private static bool FormsSay()
    {
        if (Environment.GetCommandLineArgs().Contains("--child")) return true;
        Console.Error.WriteLine($"x86armfuzz: X86_ARMFUZZ_FORMS: lane B2-forms' directed templates are ON (pct {Environment.GetEnvironmentVariable("X86_ARMFUZZ_FORMSPCT") ?? "25"}, only {Environment.GetEnvironmentVariable("X86_ARMFUZZ_FORMSONLY") ?? "-"}): the seeds are NOT the stock generator's programs");
        return true;
    }

    private static readonly bool FormsPopf = Environment.GetEnvironmentVariable("X86_ARMFUZZ_FORMS") is "2" or "3";
    private static readonly bool FormsEc = Environment.GetEnvironmentVariable("X86_ARMFUZZ_FORMS") == "3";
    /// <summary>Template 6: a flag producer, up to two instructions that leave the flags alone, then one or two consumers (the batch
    /// lengths are random, so a batch also ends between them and the next run starts at the consumer: the entry stubs of the core).</summary>
    private static void FormsEcItem(Gen g, Prog p)
    {
        int a = g.DReg(), b = g.AnyReg();
        switch (g.Rnd(7))
        {
            case 0: g.Db(0x39, 0xC0 | b << 3 | a); break;                       // cmp a, b
            case 1: g.Db(0x85, 0xC0 | b << 3 | a); break;                       // test a, b
            case 2: g.Db(0x83, 0xE8 | a, g.Rnd(256)); break;                    // sub a, imm8
            case 3: g.Db(0x83, 0xC0 | a, g.Rnd(256)); break;                    // add a, imm8
            case 4: g.Db(0x83, 0xE0 | a, g.Rnd(256)); break;                    // and a, imm8
            case 5: g.Db(0x83, 0xF8 | a, g.Rnd(256)); break;                    // cmp a, imm8
            default: g.Db(0x01, 0xC0 | b << 3 | a); break;                      // add a, b
        }
        int n = g.Rnd(3);
        for (int i = 0; i < n; i++)
            switch (g.RegOnly ? g.Rnd(3) : g.Rnd(5))
            {
                case 3: g.Ins(2, FormsMem(g, p), g.AnyReg(), 0, 0x89); break;   // mov [m], r32 (the device window: the slow memory path)
                case 4: g.Ins(2, FormsMem(g, p), g.DReg(), 0, 0x8B); break;     // mov r32, [m]
                case 0: g.Db(0x89, 0xC0 | g.AnyReg() << 3 | g.DReg()); break;   // mov r, r
                case 1: { int r = g.DReg(); g.Db(0x8D, 0x40 | r << 3 | r, g.Rnd(256)); break; }   // lea r, [r + disp8]
                default: g.Db(0x90); break;
            }
        n = 1 + g.Rnd(2);
        for (int i = 0; i < n; i++)
            switch (g.Rnd(6))
            {
                case 0: case 1: g.Db(0x70 | g.Rnd(16), 0x01, 0x40 | g.DReg()); break;   // jcc +1; inc r
                case 2: g.Db(0x0F, 0x90 | g.Rnd(16), 0xC0 | g.Rnd(4)); break;           // setcc r8
                case 3: g.Db(0x0F, 0x40 | g.Rnd(16), 0xC0 | g.DReg() << 3 | g.AnyReg()); break;   // cmovcc r, r
                case 4: g.Db(0x11, 0xC0 | g.AnyReg() << 3 | g.DReg()); break;           // adc r, r
                default: g.Db(0x83, 0xD8 | g.DReg(), g.Rnd(256)); break;                // sbb r, imm8
            }
    }
    private static void FormsPopfItem(Gen g, bool ring3 = false)
    {
        uint v = (uint)g.Rnd(0x10000) << 16 | (uint)g.Rnd(0x10000);
        v &= ~0x4500u;                                                          // (no TF, DF, NT)
        if (g.One(3)) v &= ~0x200u;                                             // (IF clear more often than a coin gives)
        g.Db(0x9C).Db(0x68).D32(v).Db(0x9D);                                    // pushfd; push imm32; popfd
        if (g.One(2)) g.Db(0x0F, 0x90 | g.Rnd(16), 0xC0 | (ring3 ? 2 : g.Rnd(4)));   // setcc r8 (ring 3: dl, ECX counts the loop)
        if (g.One(2)) g.Db(0x9C, 0x58 | (ring3 ? 2 : g.DReg()));                // pushfd; pop r
        g.Db(0x9D);                                                             // popfd (the saved image)
    }

    private static MemOp FormsMem(Gen g, Prog p)
    {
        uint at = p.Dev && !g.One(4) ? 0xA0000 + (uint)g.Rnd(0x1FF0) : Data + (g.DataOff() & 0xEFF0);
        return new MemOp { Sib = -1, Mod = 0, Rm = 5, Disp = at, DispLen = 4 };
    }

    private static bool FormsItem(Gen g, Prog p)
    {
        int k = g.Rnd(4);
        if (FormsPopf && g.One(4)) k = 5;
        if (FormsEc && g.One(2)) k = g.One(3) && !g.RegOnly ? 7 : 6;
        if (g.One(60)) k = 4;                                                   // (ends the program: seldom)
        if (FormsOnly >= 0) k = FormsOnly;
        switch (k)
        {
            case 0:
            {
                g.Db(0x9C, 0xFA);                                               // pushfd; cli
                bool ro = g.RegOnly; g.RegOnly = true;
                int n = g.Rnd(4); for (int i = 0; i < n; i++) g.Simple();
                g.Db(0xFB);                                                     // sti
                n = g.Rnd(3); for (int i = 0; i < n; i++) g.Simple();
                if (g.One(3)) g.Db(0xFB, 0xFB);                                 // (STI with IF already set)
                g.RegOnly = ro;
                g.Db(0x9D);                                                     // popfd
                return true;
            }
            case 1:
            {
                g.Db(0x9C);
                int n = 1 + g.Rnd(3);
                for (int i = 0; i < n; i++)
                {
                    if (g.One(2)) g.Db(0xF3, 0x90);                             // pause
                    g.Db(0xFB); if (g.One(2)) g.Db(0x90); if (g.One(2)) g.Db(0x90);   // sti; nop; nop
                    g.Db(0xFA);                                                 // cli
                    if (g.One(3)) g.Db(0x40 | g.DReg());                        // inc r
                }
                g.Db(0x9D);
                return true;
            }
            case 2:
            {
                bool right = g.One(2);
                var m = g.One(2) ? g.PickMem() : null;
                int[] counts = { 0, 1, 1, 2, 4, 15, 16, 27, 31, 32, 33, 63, 0x81 };
                int cnt = g.One(3) ? g.Rnd(256) : counts[g.Rnd(counts.Length)];
                g.Ins(2, m, g.AnyReg(), g.DReg(), 0x0F, right ? 0xAC : 0xA4); g.Db(cnt);
                if (g.One(3)) g.Db(0x0F, 0x90 | g.Rnd(16), 0xC0 | g.Rnd(4));    // setcc r8 (the flags of the shift are read)
                return true;
            }
            case 5: FormsPopfItem(g); return true;
            case 6: FormsEcItem(g, p); return true;
            case 7:
            {   // a loop: a logic producer, a MOV on the device window (slow memory), a consumer. A batch that ends before the MOV with
                // an interrupt raised (the handler's INC rewrites the record's fields, IRETD restores the flags) starts the next run
                // at the MOV's entry copy: its slow path must not go on in the hot consumer.
                if (g.RegOnly) return false;
                int a = g.DReg(); if (a == 1) a = g.DReg(); if (a == 1) return false;   // (not ECX: the loop's counter)
                int t = (g.Avoid >> 2 & 1) == 0 ? 2 : a;                         // EDX when the generator does not need it
                g.Db(0x51, 0xB9).D32((uint)(16 + g.Rnd(48)));                    // push ecx; mov ecx, n
                uint top = g.Here;
                if (g.One(2)) g.Db(0x31, 0xC0 | a << 3 | a); else g.Db(0x85, 0xC0 | a << 3 | a);   // xor a, a / test a, a
                var m = FormsMem(g, p);
                if (g.One(2)) g.Ins(2, m, g.AnyReg(), 0, 0x89); else g.Ins(2, m, a, 0, 0x8B);   // mov [m], r32 / mov r32, [m]
                if (g.One(2)) g.Db(0x0F, 0x90 | g.Rnd(16), 0xC0 | t); else g.Db(0x70 | g.Rnd(16), 0x01, 0x40 | t);   // setcc t8 / jcc +1; inc t
                g.Db(0x49, 0x75, (int)(top - (g.Here + 3)) & 0xff);              // dec ecx; jnz top
                g.Db(0x59);                                                      // pop ecx
                return true;
            }
            case 3:
            {
                if (g.RegOnly) return false;
                int n = 1 + g.Rnd(4);
                for (int i = 0; i < n; i++)
                {
                    var m = FormsMem(g, p);
                    switch (g.Rnd(8))
                    {
                        case 0: g.Ins(2, m, g.AnyReg(), 0, 0x89); break;                         // mov [m], r32
                        case 1: g.Ins(2, m, g.DReg(), 0, 0x8B); break;                           // mov r32, [m]
                        case 2: g.Ins(1, m, g.AnyReg(), 0, 0x89); break;                         // mov [m], r16
                        case 3: g.Ins(0, m, g.Reg8(), 0, g.One(2) ? 0x88 : 0x8A); break;         // mov [m], r8 / mov r8, [m]
                        case 4: g.Db(0xD9, 0xEE); g.Ins(2, m, 3, 0, 0xD9); break;                // fldz; fstp dword [m]
                        case 5: g.Db(0xD9, 0xE8); g.Ins(2, m, 3, 0, 0xDD); break;                // fld1; fstp qword [m]
                        case 6: g.Ins(2, m, 0, 0, 0xDB); g.Db(0xDD, 0xD8); break;                // fild dword [m]; fstp st(0)
                        default: g.Db(0xD9, 0xE8); g.Ins(2, m, 3, 0, 0xDB); break;               // fld1; fistp dword [m]
                    }
                }
                return true;
            }
            default:
            {   // ring 3 and back through a fault (as lane S3's template 15, with this lane's forms in the loop)
                bool iopl3 = g.One(2);
                g.Db(0x81, 0xEC).D32(0x100).Db(0x89, 0xE3);                                   // sub esp, 100h; mov ebx, esp
                g.Db(0x8D, 0x83).D32(0x100).Db(0x36, 0x89, 0x43, 0x04);                       // lea eax, [ebx + 100h]; mov ss:[ebx + 4], eax (ESP0)
                g.Db(0x36, 0xC7, 0x43, 0x08).D32(0x10);                                       // mov dword ss:[ebx + 8], 10h (SS0)
                g.Db(0x65, 0xC7, 0x05).D32(Gdt + 0x28).D32(0x0000FFFF).Db(0x65, 0xC7, 0x05).D32(Gdt + 0x2C).D32(0x00CFFB00);   // code, DPL 3
                g.Db(0x65, 0xC7, 0x05).D32(Gdt + 0x30).D32(0x0000FFFF).Db(0x65, 0xC7, 0x05).D32(Gdt + 0x34).D32(0x00CFF300);   // data, DPL 3
                g.Db(0x89, 0xD8, 0xC1, 0xE0, 0x10, 0x83, 0xC8, 0x67).Db(0x65, 0xA3).D32(Gdt + 0x38);                           // TSS descriptor, low
                g.Db(0x89, 0xD8, 0xC1, 0xE8, 0x10, 0x89, 0xC1, 0x25).D32(0xFF).Db(0x81, 0xE1).D32(0xFF00).Db(0xC1, 0xE1, 0x10, 0x09, 0xC8, 0x0D).D32(0x8900).Db(0x65, 0xA3).D32(Gdt + 0x3C);
                g.Db(0x36, 0x66, 0xC7, 0x43, 0x70, 0x3F, 0x00).Db(0x36, 0xC7, 0x43, 0x72).D32(Gdt).Db(0x36, 0x0F, 0x01, 0x53, 0x70);   // lgdt ss:[ebx + 70h]
                g.Db(0x66, 0xB8, 0x38, 0x00, 0x0F, 0x00, 0xD8);                               // mov ax, 38h; ltr ax
                g.Db(0x9C, 0x58, 0x25).D32(~0x3000u); if (iopl3) g.Db(0x0D).D32(0x3000);      // pushfd; pop eax; IOPL = 0 / 3
                g.Db(0x6A, 0x33).Db(0x8D, 0x8B).D32(0xF0).Db(0x51, 0x50, 0x6A, 0x2B);         // push 33h; lea ecx, [ebx + F0h]; push ecx; push eax; push 2Bh
                uint r3 = g.Here + 6; g.Db(0x68).D32(r3).Db(0xCF);                            // push ring3; iretd
                g.Db(0xB9).D32((uint)(20 + g.Rnd(60)));                                       // ring3: mov ecx, n
                uint top = g.Here;
                int n = 1 + g.Rnd(4);
                for (int i = 0; i < n; i++)
                    switch (g.Rnd(FormsPopf ? 6 : 4))
                    {
                        case 4: case 5: FormsPopfItem(g, true); break;                              // popfd in ring 3 (IOPL 0: IF stays; IOPL never changes)
                        case 0: g.Db(0xF3, 0x90); break;                                      // pause
                        case 1: if (iopl3) g.Db(0xFB); else g.Db(0x42); break;                // sti (allowed with IOPL 3)
                        case 2: g.Db(0x0F, 0xAC, 0xC0 | g.Rnd(4) << 3 | 2, 1 + g.Rnd(31)); break;   // shrd edx, r, n
                        default: g.Db(0x42); break;
                    }
                g.Db(0x49, 0x75, (int)(top - (g.Here + 3)) & 0xff);                           // dec ecx; jnz top
                g.Db(0xFB, 0x42, 0xF4, 0xEB, 0xFD);                                           // sti (IOPL 0: #GP); inc edx; hlt (#GP); jmp to it
                return true;
            }
        }
    }
}
