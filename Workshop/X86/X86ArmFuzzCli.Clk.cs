// Lane CLK (x64 megasprint): the clock-visible device of --x86armfuzz and directed templates that reach the device window from every
// kind of compiled code (X86_CLKFIX, I386.Jit.cs / X64Backend.Core.cs).
//   X86_ARMFUZZ_CLK=1     the fuzz device sees the CPU's clock: every device read's VALUE and every device access's LOG entry mix in
//                         cpu.Cycle (what PcMachine.Clock gives the VGA status the NV / S3 register mirrors read, and CGA snow).
//                         (X86_ARMFUZZ_REVCLK=1, the review's name for the same device, is taken too.)
//   X86_ARMFUZZ_CLKT=1    the templates (X86_ARMFUZZ_CLKTPCT percent of the items, default 25; X86_ARMFUZZ_CLKTONLY=n one template):
//     0 the STACK in the device window: PUSH r / imm / Sreg / [mem], PUSHFD, PUSHAD, CALL (its return address), POP r32, LEAVE-free
//       (interrupts are held off: a frame read back from the device is not what was pushed);
//     1 string instructions on the device: MOVS / STOS / LODS / CMPS / SCAS, 8 / 16 / 32 bits, plain and REP / REPNE, both directions;
//     2 the out-of-line groups on the device: MUL / IMUL / NEG / NOT / TEST (F6 / F7), shifts and rotates by 1 / CL / imm, INC / DEC /
//       PUSH [mem] (FE / FF), IMUL r, [mem] (, imm), BT / BTS / BTR / BTC, SETcc, CMOVcc, XCHG, XADD, CMPXCHG, MOVZX / MOVSX, SHLD / SHRD, POP [mem];
//     3 MMX on the device: MOVD / MOVQ both ways, a packed op with a device operand, EMMS.
namespace BrokenNes.Workshop.X86;

internal static partial class X86ArmFuzzCli
{
    private static readonly bool ClkTOn = Environment.GetEnvironmentVariable("X86_ARMFUZZ_CLKT") == "1";
    private static readonly int ClkTPct = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_CLKTPCT"), out int cp) ? cp : 25;
    private static readonly int ClkTOnly = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_CLKTONLY"), out int co) ? co : -1;

    private static uint ClkDev(Gen g) => 0xA0000 + (uint)g.Rnd(0x1F00);

    private static bool ClkItem(Gen g, Prog p)
    {
        if (g.RegOnly || !p.Dev) return false;
        int k = ClkTOnly >= 0 ? ClkTOnly : g.Rnd(4);
        switch (k)
        {
            case 0:
            {
                g.Db(0x9C, 0xFA);                                                           // pushfd; cli
                g.Db(0x89, 0x25).D32(RvBSave).Db(0xBC).D32(0xA0100 + (uint)g.Rnd(0x1E00) & ~3u | (g.One(4) ? (uint)g.Rnd(4) : 0));   // mov [save], esp; mov esp, device
                int n = 1 + g.Rnd(5);
                for (int i = 0; i < n; i++)
                {
                    switch (g.Rnd(12))
                    {
                        case 0: case 1: g.Db(0x50 | g.AnyReg()); break;                     // push r32
                        case 2: g.Db(0x66, 0x50 | g.AnyReg()); break;                       // push r16
                        case 3: g.Db(0x68).D32((uint)g.Rnd(0x10000) << 16 | (uint)g.Rnd(0x10000)); break;   // push imm32
                        case 4: g.Db(0x6A, g.Rnd(256)); break;                              // push imm8
                        case 5: g.Db(0x9C); break;                                          // pushfd
                        case 6: g.Db(0x60); break;                                          // pushad
                        case 7: g.Db(g.One(2) ? 0x06 : g.One(2) ? 0x1E : g.One(2) ? 0x0E : 0x16); break;   // push es / ds / cs / ss
                        case 8: g.Db(0x0F, g.One(2) ? 0xA0 : 0xA8); break;                  // push fs / gs
                        case 9: g.Db(0xE8).D32(0); break;                                   // call next (the return address goes to the device)
                        case 10: g.Db(0xFF, 0x35).D32(g.One(2) ? ClkDev(g) : Data + (uint)g.Rnd(0xE000)); break;   // push dword [device / RAM]
                        default: g.Db(0x58 | g.DReg()); break;                              // pop r32 (a device read)
                    }
                    if (g.One(3)) RvBSimples(g, 1);
                }
                g.Db(0x8B, 0x25).D32(RvBSave).Db(0x9D);                                     // mov esp, [save]; popfd
                return true;
            }
            case 1:
            {
                g.Db(0x56, 0x57, 0x51);                                                     // push esi; push edi; push ecx
                bool sdev = g.One(2), ddev = !sdev || g.One(2), std = g.One(5);
                uint s = sdev ? 0x100 + ClkDev(g) % 0x1D00 + 0xA0000 : Data + 0x100 + (uint)g.Rnd(0xD000), d = ddev ? 0x100 + ClkDev(g) % 0x1D00 + 0xA0000 : Data + 0x100 + (uint)g.Rnd(0xD000);
                g.Db(0xBE).D32(s).Db(0xBF).D32(d).Db(std ? 0xFD : 0xFC);                    // mov esi, s; mov edi, d; std / cld
                int n = 1 + g.Rnd(3);
                for (int i = 0; i < n; i++)
                {
                    int rep = g.Rnd(3);                                                     // 0 none, 1 REP / REPE, 2 REPNE
                    if (rep != 0) g.Db(0xB9).D32((uint)g.Rnd(g.One(4) ? 40 : 6));          // mov ecx, count (0 too)
                    int op = g.Rnd(5) switch { 0 => 0xA4, 1 => 0xAA, 2 => 0xAC, 3 => 0xA6, _ => 0xAE };
                    if (op == 0xAC && (g.Avoid & 1) != 0) op = 0xAA;                        // (LODS writes EAX)
                    int sz = g.Rnd(3);
                    if (rep == 1) g.Db(0xF3); else if (rep == 2) g.Db(0xF2);
                    if (sz == 1) g.Db(0x66);
                    g.Db(op | (sz == 0 ? 0 : 1));
                }
                g.Db(0xFC, 0x59, 0x5F, 0x5E);                                               // cld; pop ecx; pop edi; pop esi
                return true;
            }
            case 2:
            {
                int n = 1 + g.Rnd(3);
                for (int i = 0; i < n; i++)
                {
                    uint at = ClkDev(g); int w = g.One(3) ? 0 : 1, r = g.DReg(), j = g.Rnd(16);
                    if (j == 0 && (g.Avoid & 5) != 0) j = 1;                                // (MUL / IMUL write EAX and EDX)
                    if (j == 15)
                    {   // push r32; pop dword [m]
                        g.Db(0x50 | g.AnyReg()); if (g.One(6)) g.Db(0x64); g.Db(0x8F, 0x05).D32(at);
                        continue;
                    }
                    if (g.One(6)) g.Db(0x64);                                               // fs:
                    bool o16 = w == 1 && g.One(4); if (o16) g.Db(0x66);
                    switch (j)
                    {
                        case 0: g.Db(0xF6 | w, (4 + g.Rnd(2)) << 3 | 5).D32(at); break;                                                 // mul / imul [m]
                        case 1: g.Db(0xF6 | w, (2 + g.Rnd(2)) << 3 | 5).D32(at); break;                                                 // not / neg [m]
                        case 2: g.Db(0xF6 | w, 0x05).D32(at); if (w == 0) g.Db(g.Rnd(256)); else if (o16) g.D16((uint)g.Rnd(0x10000)); else g.D32((uint)g.Rnd(0x10000) * 0x10001u); break;   // test [m], imm
                        case 3: { int sh = g.Rnd(8); if (sh == 6) sh = 4; g.Db(0xD0 | w, sh << 3 | 5).D32(at); break; }                  // shift / rotate [m], 1
                        case 4: { int sh = g.Rnd(8); if (sh == 6) sh = 4; g.Db(0xD2 | w, sh << 3 | 5).D32(at); break; }                  // ... by CL
                        case 5: { int sh = g.Rnd(8); if (sh == 6) sh = 4; g.Db(0xC0 | w, sh << 3 | 5).D32(at).Db(g.Rnd(34)); break; }    // ... by imm8
                        case 6: g.Db(0xFE | w, g.Rnd(2) << 3 | 5).D32(at); break;                                                       // inc / dec [m]
                        case 7: g.Db(0x0F, 0xAF, r << 3 | 5).D32(at); break;                                                            // imul r, [m]
                        case 8: g.Db(0x69, r << 3 | 5).D32(at); if (o16) g.D16((uint)g.Rnd(0x10000)); else g.D32((uint)g.Rnd(0x10000) * 0x3001u); break;   // imul r, [m], imm
                        case 9: g.Db(0x0F, 0xBA, (4 + g.Rnd(4)) << 3 | 5).D32(at).Db(g.Rnd(32)); break;                                 // bt / bts / btr / btc [m], imm8
                        case 10: g.Db(0x0F, 0x90 | g.Rnd(16), 0x05).D32(at); break;                                                     // setcc [m]
                        case 11: g.Db(0x0F, 0x40 | g.Rnd(16), r << 3 | 5).D32(at); break;                                               // cmovcc r, [m]
                        case 12: if (g.One(2)) g.Db(0x86 | w, r << 3 | 5); else g.Db(0x0F, 0xC0 | w, r << 3 | 5); g.D32(at); break;       // xchg / xadd [m], r
                        case 13: g.Db(0x0F, g.One(2) ? 0xB6 | g.Rnd(2) : 0xBE | g.Rnd(2), r << 3 | 5).D32(at); break;                    // movzx / movsx r, [m8 / m16]
                        default: g.Db(0x0F, g.One(2) ? 0xA4 : 0xAC, g.AnyReg() << 3 | 5).D32(at).Db(g.Rnd(33)); break;                  // shld / shrd [m], r, imm8
                    }
                }
                return true;
            }
            default:
            {
                int n = 1 + g.Rnd(3);
                for (int i = 0; i < n; i++)
                {
                    uint at = ClkDev(g); int mm = g.Rnd(8);
                    switch (g.Rnd(5))
                    {
                        case 0: g.Db(0x0F, 0x6F, mm << 3 | 5).D32(at); break;                                                           // movq mm, [m]
                        case 1: g.Db(0x0F, 0x7F, mm << 3 | 5).D32(at); break;                                                           // movq [m], mm
                        case 2: g.Db(0x0F, g.One(2) ? 0x6E : 0x7E, mm << 3 | 5).D32(at); break;                                         // movd mm, [m] / movd [m], mm
                        case 3: g.Db(0x0F, 0xFC | g.Rnd(3), mm << 3 | 5).D32(at); break;                                                // paddb / w / d mm, [m]
                        default: g.Db(0x0F, 0xEF, mm << 3 | 5).D32(at); break;                                                          // pxor mm, [m]
                    }
                }
                g.Db(0x0F, 0x77);                                                           // emms
                return true;
            }
        }
    }
}
