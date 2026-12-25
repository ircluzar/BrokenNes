// REVIEW (REV-B2, adversarial review of lane B2-forms): directed templates the lane's own did not have. Written by the review
// (branch x64-REV-B2, f0156c75) and taken into the lane by its fix pass, with the bus's two review devices (X86ArmFuzzCli.cs,
// marked REV-B2): the interrupt raised by a write to A1FF8, and X86_ARMFUZZ_REVCLK=1 = every device access sees the CPU's clock
// (what PcMachine.Clock gives a memory-mapped device; the gate of FIX 1). The seeds mean what they meant in the review.
//   X86_ARMFUZZ_REVB2=2   the same plus template 8 (fix pass, FIX 3; other programs per seed than =1): SHLD / SHRD and lane S3's
//                         decoder-only forms with a SIB byte that has no index and scale 1-3 (the interpreter's on every model)
//   X86_ARMFUZZ_REVB2=1   on (X86_ARMFUZZ_REVB2PCT percent of the items, default 25; X86_ARMFUZZ_REVB2ONLY=n one template)
// The bus raises the CPU's interrupt line when the guest writes device address A1FF8 (a device that raises its IRQ in the middle of
// a batch: the stock fuzzer raises interrupts at batch starts only).
// 0 CLI, device write that raises the IRQ, STI (the window);  1 the same closed by POPFD;  2 POPFD of an image with IF set after the
// raise;  3 the raise with IF open;  4 the idle loop's shape with a raise in every turn;  5 POPFD from other stacks (device window,
// a page split);  6 (late, ends the program) faults at the last byte: POPFD / SHLD / SHRD / MOV / x87 stores over the end of a
// mapped page into one that is not present;  7 x87 and MOV forms of every kind on the device window (the slow-memory helper).
// (Taken by lane CLK as RvB*, because lane S3's review has the names Rev*; FORMS7 adds template 8 = X86_ARMFUZZ_REVB2=2.)
namespace BrokenNes.Workshop.X86;

internal static partial class X86ArmFuzzCli
{
    private static readonly bool RvBOn = Environment.GetEnvironmentVariable("X86_ARMFUZZ_REVB2") is "1" or "2";
    private static readonly bool RvBSib = Environment.GetEnvironmentVariable("X86_ARMFUZZ_REVB2") == "2";
    private static readonly int RvBPct = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_REVB2PCT"), out int rp) ? rp : 25;
    private static readonly int RvBOnly = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_REVB2ONLY"), out int ro) ? ro : -1;
    private const uint RvBIrqAt = 0xA1FF8, RvBSave = Data + 0xEFF8;

    private static void RvBRaise(Gen g)
    {
        switch (g.Rnd(6))
        {
            case 0: case 1: g.Db(0x89, 0x05 | g.AnyReg() << 3).D32(RvBIrqAt); break;        // mov [irq], r32
            case 2: g.Db(0x88, 0x05 | g.AnyReg() << 3).D32(RvBIrqAt); break;                // mov [irq], r8
            case 3: g.Db(0xD9, 0xEE, 0xD9, 0x1D).D32(RvBIrqAt); break;                      // fldz; fstp dword [irq]
            case 4: g.Db(0xA3).D32(RvBIrqAt); break;                                        // mov [irq], eax
            default: g.Db(0x64, 0x89, 0x05 | g.AnyReg() << 3).D32(RvBIrqAt); break;         // mov fs:[irq], r32
        }
    }
    private static void RvBSimples(Gen g, int max)
    {
        bool ro = g.RegOnly; g.RegOnly = true;
        int n = g.Rnd(max + 1); for (int i = 0; i < n; i++) g.Simple();
        g.RegOnly = ro;
    }

    private static bool RvBItem(Gen g, Prog p)
    {
        int k = g.Rnd(RvBSib ? 9 : 8);
        if (k == 6 && !g.One(6)) k = g.Rnd(6);                                              // (6 ends the program: seldom)
        if (RvBOnly >= 0) k = RvBOnly;
        if (g.RegOnly) return false;
        switch (k)
        {
            case 0:
                if (!p.Dev) return false;
                g.Db(0x9C, 0xFA); RvBSimples(g, 2); RvBRaise(g); RvBSimples(g, 2);
                if (g.One(4)) g.Db(0xF3, 0x90);
                g.Db(0xFB); RvBSimples(g, 3); if (g.One(3)) g.Db(0xFB);
                g.Db(0x9D);
                return true;
            case 1:
                if (!p.Dev) return false;
                g.Db(0x9C, 0xFA); RvBSimples(g, 2); RvBRaise(g); RvBSimples(g, 2); g.Db(0x9D); RvBSimples(g, 2);
                return true;
            case 2:
            {
                if (!p.Dev) return false;
                uint v = (uint)g.Rnd(0x10000) << 16 | (uint)g.Rnd(0x10000);
                v &= ~0x4500u; if (!g.One(4)) v |= 0x200;
                g.Db(0x9C, 0x68).D32(v).Db(0xFA); RvBRaise(g); RvBSimples(g, 1); g.Db(0x9D); RvBSimples(g, 2); g.Db(0x9D);
                return true;
            }
            case 3:
                if (!p.Dev) return false;
                RvBRaise(g); RvBSimples(g, 3); if (g.One(2)) g.Db(0xFB);
                return true;
            case 4:
            {
                if (!p.Dev) return false;
                g.Db(0x9C, 0x51, 0xB9).D32((uint)(8 + g.Rnd(40)));                          // pushfd; push ecx; mov ecx, n
                uint top = g.Here;
                g.Db(0xFA); if (!g.One(4)) RvBRaise(g);
                if (g.One(2)) g.Db(0xF3, 0x90);
                g.Db(0xFB); if (g.One(2)) g.Db(0x90); if (g.One(2)) g.Db(0x90);
                if (g.One(3)) g.Db(0xFA);
                g.Db(0x49, 0x75, (int)(top - (g.Here + 3)) & 0xff);                          // dec ecx; jnz top
                g.Db(0x59, 0x9D);
                return true;
            }
            case 5:
            {
                uint x; bool dev = p.Dev && g.One(2);
                if (dev) x = 0xA0000 + (uint)g.Rnd(0x1F00);
                else x = Data + (uint)(1 + g.Rnd(12)) * 0x1000 + 0xFFD + (uint)g.Rnd(3);    // the dword splits over two pages
                uint v = (uint)g.Rnd(0x10000) << 16 | (uint)g.Rnd(0x10000); v &= ~0x4500u;
                g.Db(0x9C);
                g.Db(0xC7, 0x05).D32(x).D32(v);                                             // mov dword [x], image
                g.Db(0x89, 0x25).D32(RvBSave).Db(0xBC).D32(x).Db(0x9D);                     // mov [save], esp; mov esp, x; popfd
                if (g.One(2)) g.Db(0x0F, 0x90 | g.Rnd(16), 0xC0 | g.DReg());                // setcc r8
                g.Db(0x8B, 0x25).D32(RvBSave).Db(0x9D);                                     // mov esp, [save]; popfd
                return true;
            }
            case 6:
            {
                if (!p.Paging) return false;
                var f = new Gen(g.R, 0, p);
                uint e = Unmapped - 1 - (uint)g.Rnd(3);
                switch (g.Rnd(8))
                {
                    case 0: case 1: f.Db(0xBC).D32(e).Db(0x9D); break;                                              // mov esp, e; popfd
                    case 2: f.Db(0x0F, 0xA4, 0x05 | g.AnyReg() << 3).D32(e).Db(1 + g.Rnd(31)); break;               // shld [e], r, n
                    case 3: f.Db(0x0F, 0xAC, 0x05 | g.AnyReg() << 3).D32(e).Db(1 + g.Rnd(31)); break;               // shrd [e], r, n
                    case 4: f.Db(0x89, 0x05 | g.AnyReg() << 3).D32(e); break;                                       // mov [e], r32
                    case 5: f.Db(0x8B, 0x05 | g.DReg() << 3).D32(e); break;                                         // mov r32, [e]
                    case 6: f.Db(0xD9, 0xE8, 0xDD, 0x1D).D32(Unmapped - 1 - (uint)g.Rnd(7)); break;                 // fld1; fstp qword [..]
                    default: f.Db(0xD9, 0xE8, 0xDB, 0x1D).D32(e); break;                                            // fld1; fistp dword [e]
                }
                g.Db(0x83, 0x3D).D32(Vars).Db(0x01, 0x75, f.B.Count);                                               // cmp dword [rounds], 1; jne over
                foreach (byte b in f.B) g.B.Add(b);
                return true;
            }
            case 8:
            {   // a SIB byte with no index (index field 4) and scale 1-3: [base], and on an i386 with X86_ACCFIX part 100 [base << scale]
                int n = 1 + g.Rnd(3);
                g.Db(0x53, 0xBB).D32(Data + 0x2000 + (uint)g.Rnd(0x400) * 4);                // push ebx; mov ebx, data
                for (int i = 0; i < n; i++)
                {
                    int sib = (g.One(6) ? 0 : 1 + g.Rnd(3)) << 6 | 4 << 3 | 3, r = g.AnyReg() << 3;
                    int mod = g.Rnd(3); int mr = mod << 6 | r | 4;
                    if (g.One(6)) g.Db(0x65);                                                // gs: (base 0; FS has the data base, so the address would leave its limit)
                    int j = g.Rnd(9);
                    switch (j)
                    {
                        case 0: case 1: g.Db(0x0F, 0xA4, mr, sib); break;                    // shld [..], r, n
                        case 2: case 3: g.Db(0x0F, 0xAC, mr, sib); break;                    // shrd [..], r, n
                        case 4: g.Db(0x87, mod << 6 | g.DReg() << 3 | 4, sib); break;        // xchg [..], r32
                        case 5: g.Db(0x86, mod << 6 | g.Rnd(4) << 3 | 4, sib); break;        // xchg [..], r8 (no BT with a register offset: it leaves the segment)
                        case 6: g.Db(0x0F, 0xBA, mod << 6 | (4 + g.Rnd(4)) << 3 | 4, sib); break;   // bt / bts / btr / btc [..], n
                        case 7: g.Db(0x0F, g.One(2) ? 0xBC : 0xBD, mod << 6 | g.DReg() << 3 | 4, sib); break;   // bsf / bsr r, [..]
                        default: g.Db(g.One(2) ? 0x89 : 0x8B, mod << 6 | g.DReg() << 3 | 4, sib); break;        // mov (the decode cache's own rule)
                    }
                    if (mod == 1) g.Db(g.Rnd(0x40)); else if (mod == 2) g.D32((uint)g.Rnd(0x400));
                    if (j < 4) g.Db(1 + g.Rnd(31)); else if (j == 6) g.Db(g.Rnd(32));
                    if (g.One(3)) g.Db(0x0F, 0x90 | g.Rnd(16), 0xC0 | g.Rnd(3));             // setcc al / cl / dl
                }
                g.Db(0x5B);                                                                  // pop ebx
                return true;
            }
            default:
            {
                if (!p.Dev) return false;
                int n = 1 + g.Rnd(3);
                for (int i = 0; i < n; i++)
                {
                    uint at = 0xA0000 + (uint)g.Rnd(0x1F00);
                    int j = g.Rnd(14);
                    if (g.One(5)) g.Db(0x64);                                                                       // fs:
                    switch (j)
                    {
                        case 0: g.Db(0xD9, 0xE8); g.Db(0xD8 | (g.One(2) ? 4 : 0), g.Rnd(8) << 3 | 5).D32(at); g.Db(0xDD, 0xD8); break;   // fld1; f<op> m32 / m64; fstp st0
                        case 1: g.Db(g.One(2) ? 0xD9 : 0xDD, 0x05).D32(at); g.Db(0xDD, 0xD8); break;                 // fld m32 / m64
                        case 2: g.Db(0xD9, 0xE8); g.Db(g.One(2) ? 0xD9 : 0xDD, (2 + g.Rnd(2)) << 3 | 5).D32(at); if (g.One(2)) g.Db(0xDD, 0xD8); break;   // fst / fstp m32 / m64
                        case 3: g.Db(0xDB, 0x05).D32(at); g.Db(0xDD, 0xD8); break;                                   // fild m32
                        case 4: g.Db(0xD9, 0xE8); g.Db(0xDB, (2 + g.Rnd(2)) << 3 | 5).D32(at); break;                // fist / fistp m32
                        case 5: g.Db(0xDF, 0x05).D32(at); g.Db(0xDD, 0xD8); break;                                   // fild m16
                        case 6: g.Db(0xD9, 0xE8); g.Db(0xDF, (2 + g.Rnd(2)) << 3 | 5).D32(at); break;                // fist / fistp m16
                        case 7: g.Db(0xDF, 0x2D).D32(at); g.Db(0xDF, 0x3D).D32(at + 8); break;                       // fild m64; fistp m64
                        case 8: g.Db(0xD9, 0xE8); g.Db(0xDB, 0x3D).D32(at); g.Db(0xDB, 0x2D).D32(at); g.Db(0xDD, 0xD8); break;   // fld1; fstp m80; fld m80; fstp st0
                        case 9: g.Db(0xD9, 0xE8); g.Db(0xDA | (g.One(2) ? 4 : 0), g.Rnd(8) << 3 | 5).D32(at); g.Db(0xDD, 0xD8); break;   // fi<op> m32 / m16
                        case 10: g.Db(g.One(2) ? 0xD9 : 0xDD, 0x3D).D32(at); break;                                  // fnstcw / fnstsw m16
                        case 11: g.Db((g.Avoid & 1) == 0 ? 0xA0 | g.Rnd(4) : 0xA2 | g.Rnd(2)).D32(at); break;                                               // mov al / eax, moffs and back
                        case 12: g.Db(0x66, 0x89 | (g.One(2) ? 2 : 0), 0x05 | g.DReg() << 3).D32(at); break;         // mov [m], r16 / mov r16, [m]
                        default: g.Db(0x88 | g.Rnd(4), 0x05 | g.DReg() << 3).D32(at); break;                         // mov, any direction and size, AL..BL / EAX..EBX
                    }
                }
                return true;
            }
        }
    }
}
