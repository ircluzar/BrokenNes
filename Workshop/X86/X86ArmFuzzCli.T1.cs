// T1-tests (the standard test net): directed templates for the planted errors that NO lane's and no review's generator caught at the
// quick level (reports/T1-tests.md, section 4): X86_ARMFUZZ_T1=1 (default off: no random number is drawn, the stock generator is unchanged).
//   X86_ARMFUZZ_T1PCT=n    share of the items that are one of these (default 12)      X86_ARMFUZZ_T1ONLY=k   template k only
//   0 POP ESP / POP SP (the pop that loads the stack pointer itself)                            -> X86_X64MEMMUT=14
//   1 MOV GS / FS with another base, a load through it in the same stretch, the old one back    -> X86_X64MEMMUT=10
//   2 the PTE of a data page gets its dirty bit cleared (no TLB flush), then a store to the page -> X86_X64MEMMUT=18
//   3 last round: a data page made read-only (PTE.W = 0, INVLPG), two loads, then a store (#PF with CR0.WP) -> X86_X64MEMMUT=9
//   4 paging off: a load and a store past the end of RAM                                        -> X86_X64MEMMUT=16
//   5 FIADD / FISUB / FIMUL / FIDIV m32int with an integer of more than 24 bits                 -> X86_X64FPUMUT=7
//   6 FILD m64 / FLD m80 of a mantissa that is an exact tie for a double, FSTP m64              -> X86_X64FPUMUT=2
//   7 FLD of n + 0.5, FISTP m16 / m32 / m64 or FRNDINT (a tie: to even)                         -> X86_X64FPUMUT=3
//   8 NEG of a value whose low nibble is 8 (AF from bit 3 alone), a Jcc / SETcc / ADC, then PUSHFD / LAHF / DAS / AAS -> the review of S3's X86_X64REVMUT=116
//   9 a LOOPZ / LOOPNZ / LOOP loop whose body sets ZF in a known way (always, never, at the k-th turn) -> X86_X64FLOWMUT=loopz (caught by one old seed only)
//  10 last round: a segment register loaded in the stretch, then a load past that segment's limit (#GP) -> X86_X64MEMMUT=17 with X86_X64LIVESEG=1
using System;

namespace BrokenNes.Workshop.X86;

internal static partial class X86ArmFuzzCli
{
    private static readonly bool T1On = Environment.GetEnvironmentVariable("X86_ARMFUZZ_T1") is string t1v && t1v.Length > 0 && t1v != "0";
    private static readonly int T1Pct = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_T1PCT"), out int t1p) ? t1p : 12;
    private static readonly int T1Only = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_T1ONLY"), out int t1o) ? t1o : -1;
    private const int T1Count = 11;

    private static bool T1Item(Gen g, Prog p)
    {
        if (g.RegOnly || g.B.Count > 0x680) return false;
        int k = T1Only >= 0 ? T1Only : g.Rnd(T1Count);
        uint s = Data + 0xE000 + (uint)g.Rnd(0x40) * 16;      // 16 bytes of scratch
        uint v = Data + 0xE400 + (uint)g.Rnd(0x80) * 8;       // 8 bytes of result (inside the compared window)
        int r = g.DReg();
        if (k == 2 && !p.Paging) k = 0;
        if (k == 3 && !p.Paging) k = 1;
        if (k == 4 && p.Paging) k = 7;
        switch (k)
        {
            case 0:
                g.Db(0x89, 0x25).D32(s);                                                       // mov [s], esp
                switch (g.Rnd(4))
                {
                    case 0: g.Db(0x54, 0x5C); break;                                           // push esp; pop esp
                    case 1: g.Db(0x66, 0x54, 0x66, 0x5C); break;                               // push sp; pop sp
                    case 2: g.Db(0x8B, 0xC4 | r << 3).Db(0x83, 0xE8 | r, 0x10 + g.Rnd(4) * 4).Db(0x50 | r, 0x5C); break;   // mov r, esp; sub r, n; push r; pop esp
                    default: g.Db(0x54, 0x54, 0x5C); break;                                    // push esp; push esp; pop esp (ESP = the first push's ESP)
                }
                g.Db(0x89, 0x25).D32(v);                                                       // mov [v], esp
                if (g.One(2)) g.Db(0x50 | g.AnyReg(), 0x58 | r);                               // push x; pop r (the stack is used where it now is)
                g.Db(0x8B, 0x25).D32(s);                                                       // mov esp, [s]
                return true;
            case 1:
            {
                bool fs = g.One(2); int sr = fs ? 4 : 5, pre = fs ? 0x64 : 0x65;               // FS is 18 (based at Data), GS is 10 (flat)
                uint off = (uint)g.Rnd(0xE000);
                g.Db(0xB8 | r).D32(fs ? 0x10u : 0x18u).Db(0x8E, 0xC0 | sr << 3 | r);           // mov r, sel; mov sreg, r
                g.Db(pre, 0x8B, 0x05 | r << 3).D32(fs ? Data + off : off);                     // mov r, sreg:[..] (the same linear address either way: Data + off)
                if (g.One(2)) g.Db(pre, 0x89, 0x05 | r << 3).D32((fs ? Data : 0) + 0xE400 + (uint)g.Rnd(0x80) * 8 + 4);   // mov sreg:[v'], r
                g.Db(0x89, 0x05 | r << 3).D32(v);                                              // mov [v], r
                g.Db(0xB8 | r).D32(fs ? 0x18u : 0x10u).Db(0x8E, 0xC0 | sr << 3 | r);           // the old selector back
                g.Db(pre, 0x8B, 0x05 | r << 3).D32(fs ? off : Data + off);                     // and a load through it again
                g.Db(0x31, 0x05 | r << 3).D32(v + 4);                                          // xor [v + 4], r
                return true;
            }
            case 2:
            {
                uint pg = (Data >> 12) + 9 + (uint)g.Rnd(5), a = (pg << 12) + (uint)g.Rnd(0xFF0);
                g.Db(0x83, 0x25).D32(Pt + pg * 4).Db(0xBF);                                    // and dword [pte], ~40h (dirty off; the TLB is NOT flushed)
                if (g.One(3)) g.Db(0x8B, 0x05 | r << 3).D32(a ^ 0x10);                         // a load of the page first
                switch (g.Rnd(3))
                {
                    case 0: g.Db(0x89, 0x05 | r << 3).D32(a); break;                           // mov [a], r
                    case 1: g.Db(0xFF, 0x05).D32(a); break;                                    // inc dword [a]
                    default: g.Db(0x88, 0x05 | r << 3).D32(a); break;                          // mov [a], r8
                }
                g.Db(0x8B, 0x05 | r << 3).D32(Pt + pg * 4).Db(0x89, 0x05 | r << 3).D32(v);     // mov r, [pte]; mov [v], r
                return true;
            }
            case 3:
            {
                uint pg = (Data >> 12) + 9 + (uint)g.Rnd(5), a = (pg << 12) + 0x10 + (uint)g.Rnd(0xFE0);
                var f = new Gen(g.R, 0, p);
                f.Db(0x83, 0x25).D32(Pt + pg * 4).Db(0xFD);                                    // and dword [pte], ~2 (read-only)
                f.Db(0x0F, 0x01, 0x3D).D32(a);                                                 // invlpg [a]
                f.Db(0x8B, 0x05 | r << 3).D32(a).Db(0x8B, 0x05 | r << 3).D32(a ^ 4);           // two loads (the read side knows the page)
                f.Db(0x89, 0x05 | r << 3).D32(a ^ 8);                                          // the store: #PF (CR0.WP is on)
                f.Db(0x89, 0x05 | r << 3).D32(v);
                g.Db(0x83, 0x3D).D32(Vars).Db(0x01, 0x75, f.B.Count);                          // cmp dword [rounds], 1; jne over
                foreach (byte b in f.B) g.B.Add(b);
                return true;
            }
            case 4:
            {
                uint a = (uint)MemSize + (uint)g.Rnd(0x1000) * 4;
                g.Db(0x8B, 0x05 | r << 3).D32(a).Db(0x89, 0x05 | r << 3).D32(v);               // mov r, [past the end of RAM]; mov [v], r
                if (g.One(2)) g.Db(0x89, 0x05 | r << 3).D32(a + 0x40).Db(0x8B, 0x05 | r << 3).D32(a + 0x40).Db(0x31, 0x05 | r << 3).D32(v + 4);   // a store there, read back
                return true;
            }
            case 5:
            {
                uint n = 0x01000001u + ((uint)g.Rnd(0x3F000000) | 1); if (g.One(2)) n = (uint)-(int)n;
                g.Db(0xC7, 0x05).D32(s).D32(n);                                                // mov dword [s], n
                g.Db(0xD9, g.One(2) ? 0xE8 : 0xEE);                                            // fld1 / fldz
                g.Db(0xDA, 0x05 | new[] { 0, 1, 4, 5, 6 }[g.Rnd(5)] << 3).D32(s);              // fiadd / fimul / fisub / fisubr / fidiv dword [s]
                g.Db(0xDD, 0x1D).D32(v);                                                       // fstp qword [v]
                return true;
            }
            case 6:
            {
                // bit 62 is the top bit: the 53 kept bits end at bit 10, the lost ones are bits 9..0; 200h = exactly half
                uint lo = ((uint)g.R.NextInt64(0x100000000) & ~0x7FFu) | (uint)g.Rnd(2) << 10 | new[] { 0x200u, 0x200u, 0x1FFu, 0x201u, 0u }[g.Rnd(5)];
                uint hi = 0x40000000u | (uint)g.Rnd(0x40000000);
                if (g.One(2))
                {
                    g.Db(0xC7, 0x05).D32(s).D32(lo).Db(0xC7, 0x05).D32(s + 4).D32(hi);
                    g.Db(0xDF, 0x2D).D32(s);                                                   // fild qword [s]
                }
                else
                {
                    g.Db(0xC7, 0x05).D32(s).D32(lo << 1).Db(0xC7, 0x05).D32(s + 4).D32(hi << 1 | lo >> 31 | 0x80000000u);
                    g.Db(0x66, 0xC7, 0x05).D32(s + 8).D16((uint)(0x3FFF - 30 + g.Rnd(60)) | (uint)g.Rnd(2) << 15);
                    g.Db(0xDB, 0x2D).D32(s);                                                   // fld tbyte [s]
                }
                if (g.One(3)) g.Db(0xD9, 0xE0);                                                // fchs
                g.Db(0xDD, 0x1D).D32(v);                                                       // fstp qword [v]
                return true;
            }
            case 8:
            {
                int sz = g.Rnd(3); uint x = ((uint)g.R.NextInt64(0x100000000) & ~0xFu) | (g.One(4) ? (uint)g.Rnd(16) : 8u);
                g.Db(0xB8 | r).D32(x);                                                         // mov r, x (low nibble 8: NEG leaves 8, AF comes from bit 3 alone)
                if (sz == 0) g.Db(0xF6, 0xD8 | r); else if (sz == 1) g.Db(0x66, 0xF7, 0xD8 | r); else g.Db(0xF7, 0xD8 | r);   // neg r8 / r16 / r32
                switch (g.Rnd(4))
                {   // a reader of the other flags first (it asks for the flags of the NEG)
                    case 0: g.Db(0x70 | g.Rnd(16), 0x00); break;                               // jcc +0
                    case 1: g.Db(0x0F, 0x90 | g.Rnd(16), 0x05).D32(v + 4); break;              // setcc [v + 4]
                    case 2: g.Db(0x83, 0x15).D32(v + 4).Db(0x00); break;                       // adc dword [v + 4], 0
                    default: break;
                }
                switch (g.Rnd((g.Avoid & 1) == 0 ? 4 : 1))
                {
                    case 0: g.Db(0x9C, 0x8F, 0x05).D32(v); break;                              // pushfd; pop dword [v]
                    case 1: g.Db(0x9F, 0xA3).D32(v); break;                                    // lahf; mov [v], eax
                    case 2: g.Db(0x2F, 0xA3).D32(v); break;                                    // das; mov [v], eax
                    default: g.Db(0x3F, 0xA3).D32(v); break;                                   // aas; mov [v], eax
                }
                return true;
            }
            case 9:
            {
                if ((g.Avoid & 2) != 0) goto case 0;                                           // (ECX is in use here)
                g.Db(0xC7, 0x05).D32(v).D32(0);                                                // mov dword [v], 0
                g.Db(0xB9).D32((uint)(2 + g.Rnd(7)));                                          // mov ecx, n
                int top = g.B.Count;
                g.Db(0xFF, 0x05).D32(v);                                                       // L: inc dword [v]
                switch (g.Rnd(4))
                {
                    case 0: g.Db(0x39, 0xC0 | r << 3 | r); break;                              // cmp r, r (ZF = 1)
                    case 1: g.Db(0x85, 0xE4); break;                                           // test esp, esp (ZF = 0)
                    case 2: g.Db(0x83, 0x3D).D32(v).Db(1 + g.Rnd(4)); break;                   // cmp dword [v], k (ZF = 1 at the k-th turn)
                    default: g.Db(0xF6, 0x05).D32(v).Db(1); break;                             // test byte [v], 1 (ZF alternates)
                }
                g.Db(new[] { 0xE1, 0xE1, 0xE0, 0xE0, 0xE2 }[g.Rnd(5)]); g.Db(top - (g.B.Count + 1));   // loopz / loopnz / loop L
                g.Db(0x89, 0x0D).D32(v + 4);                                                   // mov [v + 4], ecx
                return true;
            }
            case 10:
            {
                bool fs = g.One(2); int sr = fs ? 4 : 5, pre = fs ? 0x64 : 0x65;
                var f = new Gen(g.R, 0, p);
                f.Db(0xB8 | r).D32(0x18).Db(0x8E, 0xC0 | sr << 3 | r);                         // mov r, 18h; mov fs / gs, r (base Data, limit FFFFF)
                f.Db(pre, 0x8B, 0x05 | r << 3).D32((uint)g.Rnd(0xE000));                       // a load inside the limit
                f.Db(pre, 0x8B, 0x05 | r << 3).D32(0xFFFFD + (uint)g.Rnd(0x40));               // a load over / past the limit: #GP
                f.Db(0x89, 0x05 | r << 3).D32(v);
                f.Db(0xB8 | r).D32(fs ? 0x18u : 0x10u).Db(0x8E, 0xC0 | sr << 3 | r);           // (not reached)
                g.Db(0x83, 0x3D).D32(Vars).Db(0x01, 0x75, f.B.Count);                          // cmp dword [rounds], 1; jne over
                foreach (byte b in f.B) g.B.Add(b);
                return true;
            }
            default:
            {
                float x = (g.One(4) ? g.Rnd(0x100000) : g.Rnd(64)) + 0.5f; if (g.One(2)) x = -x;
                g.Db(0xC7, 0x05).D32(s).D32(BitConverter.SingleToUInt32Bits(x)).Db(0xD9, 0x05).D32(s);   // mov dword [s], x; fld dword [s]
                switch (g.Rnd(4))
                {
                    case 0: g.Db(0xDB, 0x1D).D32(v); break;                                    // fistp dword [v]
                    case 1: g.Db(0xDF, 0x1D).D32(v); break;                                    // fistp word [v]
                    case 2: g.Db(0xDF, 0x3D).D32(v); break;                                    // fistp qword [v]
                    default: g.Db(0xD9, 0xFC).Db(0xDD, 0x1D).D32(v); break;                    // frndint; fstp qword [v]
                }
                return true;
            }
        }
    }
}
