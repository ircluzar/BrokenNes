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
//  10 a segment register loaded in the stretch, then ONE load / store through it at an address held in a register: inside the limit in every
//     round but the last, past it in the last (#GP)                                             -> X86_X64MEMMUT=17 with X86_X64LIVESEG=1
//     (NET200: the first version put the whole thing in the last round, so the load ran once, in the interpreter, and never as native code)
//  11 NET200: a far JMP / RETF / far CALL / IRETD to a code segment with ANOTHER BASE (selector 50h, base 180000h), MOV r, CS, a read
//     through CS, PUSH CS there, a far JMP back; in 1 use of 2 the far target's Ip IS the Ip of the instruction after the far transfer
//     (the collision of the X86_X64RESUME=2 defect that --x86link test tab-cs found)             -> X86_X64REACHMUT=32, X86_X64W3MUT 1 / 5
//  12 NET200: IRETD to ring 3 (CS 5Bh, SS 63h; DS / ES / FS / GS become null), MOV r, Sreg there, DS loaded, STI with IOPL 3, and INT 40h
//     back to ring 0 (a DPL-3 gate; the segments restored). With paging, 1 use in 2: a page is made supervisor-only and read from ring 0
//     in every round, and read from ring 3 in the LAST round only (#PF)                         -> X86_X64REACHMUT=126 (the review of S3's 126), X86_X64LINKMUT=step-tlbr
//   X86_ARMFUZZ_T1SKIP=k   template k is never used (template 0 takes its place): the net's il legs skip 2 (see X86ArmFuzzCli.Net.cs)
using System;

namespace BrokenNes.Workshop.X86;

internal static partial class X86ArmFuzzCli
{
    private static readonly bool T1On = Environment.GetEnvironmentVariable("X86_ARMFUZZ_T1") is string t1v && t1v.Length > 0 && t1v != "0";
    private static readonly int T1Pct = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_T1PCT"), out int t1p) ? t1p : 12;
    private static readonly int T1Only = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_T1ONLY"), out int t1o) ? t1o : -1;
    private static readonly int T1Skip = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_T1SKIP"), out int t1s) ? t1s : -1;
    private const int T1Count = 13;

    /// <summary>NET200: the descriptors, the TSS, the gate and the handler templates 11 and 12 need (written into the image once; the GDT limit grows to 7Fh).
    /// 50h code, base 180000h; 58h ring-3 flat code; 60h ring-3 flat data; 68h TSS at 27F000h (ESP0 27E800h, SS0 10h); vector 40h: a DPL-3 interrupt gate
    /// to a handler that takes ESP from [27F100h] and jumps to [27F104h] (both read through CS: DS may be null or a ring-3 segment there).</summary>
    private const uint T1Cb = 0x180000, T1Tss = 0x27F000, T1Stk0 = 0x27E800, T1Stk3 = 0x27D800, T1SaveEsp = 0x27F100, T1Cont = 0x27F104, T1Hnd = 0x27F200;
    private static void T1Tables(Prog p)
    {
        var m = p.Img;
        void Put(uint a, params int[] b) { for (int i = 0; i < b.Length; i++) m[a + i] = (byte)b[i]; }
        Put(Gdt + 0x50, 0xFF, 0xFF, 0x00, 0x00, 0x18, 0x9B, 0xCF, 0x00);
        Put(Gdt + 0x58, 0xFF, 0xFF, 0, 0, 0, 0xFA, 0xCF, 0); Put(Gdt + 0x60, 0xFF, 0xFF, 0, 0, 0, 0xF2, 0xCF, 0);
        Put(Gdt + 0x68, 0x67, 0x00, 0x00, 0xF0, 0x27, 0x89, 0x00, 0x00);
        m[Sys] = 0x7F; m[Sys + 1] = 0;
        Put(T1Tss + 4, 0x00, 0xE8, 0x27, 0x00, 0x10, 0x00, 0x00, 0x00);
        Put(Idt + 0x40 * 8, 0x00, 0xF2, 0x08, 0x00, 0x00, 0xEE, 0x27, 0x00);
        Put(T1Hnd, 0x2E, 0x8B, 0x25, 0x00, 0xF1, 0x27, 0x00, 0x2E, 0xFF, 0x25, 0x04, 0xF1, 0x27, 0x00);   // mov esp, cs:[SaveEsp]; jmp cs:[Cont]
    }

    private static bool T1Item(Gen g, Prog p)
    {
        if (g.RegOnly || g.B.Count > 0x680) return false;
        int k = T1Only >= 0 ? T1Only : g.Rnd(T1Count);
        if (k == T1Skip) k = 0;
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
                bool fs = g.One(2); int sr = fs ? 4 : 5, pre = fs ? 0x64 : 0x65; bool store = g.One(3);
                g.Db(0xB8 | r).D32(0x18).Db(0x8E, 0xC0 | sr << 3 | r);                         // mov r, 18h; mov fs / gs, r (base Data, limit FFFFF)
                g.Db(0xB8 | r).D32((uint)g.Rnd(0xE000));                                       // mov r, an offset inside the limit
                g.Db(0x83, 0x3D).D32(Vars).Db(0x01, 0x75, 0x05);                               // cmp dword [rounds], 1; jne +5
                g.Db(0xB8 | r).D32(0xFFFFD + (uint)g.Rnd(0x40));                               // last round: mov r, an offset over / past the limit
                if (store) g.Db(pre, 0x89, r << 3 | r); else g.Db(pre, 0x8B, r << 3 | r);      // mov sreg:[r], r / mov r, sreg:[r]: the SAME instruction every round; #GP in the last
                g.Db(0x89, 0x05 | r << 3).D32(v);                                              // mov [v], r
                g.Db(0xB8 | r).D32(fs ? 0x18u : 0x10u).Db(0x8E, 0xC0 | sr << 3 | r);           // the old selector back
                return true;
            }
            case 11:
            {
                const uint LowA = 0x80040;                                                     // cs:[LowA]: 80040h under the flat CS, 200040h (Data + 40h) under CS 50h
                int form = g.Rnd(4); bool hit = g.One(2);
                T1Tables(p);
                g.Db(0xC7, 0x05).D32(s); int offAt = g.B.Count; g.D32(0);                      // mov dword [s], the target's Ip
                g.Db(0xC7, 0x05).D32(s + 4).D32(0x50);                                         // mov dword [s + 4], 50h
                if (form == 0) g.Db(0xFF, 0x2D).D32(s);                                        // jmp far [s]
                else if (form == 1) g.Db(0xFF, 0x35).D32(s + 4).Db(0xFF, 0x35).D32(s).Db(0xCB);   // push dword [s + 4]; push dword [s]; retf
                else if (form == 2) g.Db(0xFF, 0x1D).D32(s);                                   // call far [s]
                else g.Db(0x9C).Db(0xFF, 0x35).D32(s + 4).Db(0xFF, 0x35).D32(s).Db(0xCF);      // pushfd; push dword [s + 4]; push dword [s]; iretd
                uint back = g.Here;                                                            // the instruction after the far transfer: its Ip under CS 08 = its address
                uint tIp = hit ? back : back + 0x800 + (uint)g.Rnd(0x100), tLin = tIp + T1Cb; // hit: under CS 50h the target has the SAME Ip as "back", at another address
                for (int i = 0; i < 4; i++) g.B[offAt + i] = (byte)(tIp >> (8 * i));
                var t = new Gen(g.R, tLin, p);
                if (form == 2) t.Db(0x83, 0xC4, 0x08);                                         // (the far CALL's return address) add esp, 8
                t.Db(0x8C, 0xC8 | r).Db(0x01, 0x05 | r << 3).D32(v);                           // mov r, cs; add [v], r
                t.Db(0x2E, 0x8B, 0x05 | r << 3).D32(LowA).Db(0x31, 0x05 | r << 3).D32(v + 4);  // mov r, cs:[LowA]; xor [v + 4], r
                if (g.One(2)) t.Db(0x0E, 0x58 | r).Db(0x01, 0x05 | r << 3).D32(v + 4);         // push cs; pop r; add [v + 4], r
                t.Db(0xEA).D32(back).Db(0x08, 0x00);                                           // jmp far 08:back
                if (p.T1Far.Exists(x => tLin < x.b && x.a < tLin + (uint)t.B.Count)) { g.B.RemoveRange(offAt - 6, g.B.Count - (offAt - 6)); goto case 0; }   // (another use's target is there)
                p.T1Far.Add((tLin, tLin + (uint)t.B.Count)); t.B.CopyTo(p.Img, (int)tLin);
                g.Db(0x8C, 0xC8 | r).Db(0x01, 0x05 | r << 3).D32(v);                           // back: mov r, cs; add [v], r
                g.Db(0x2E, 0x8B, 0x05 | r << 3).D32(LowA).Db(0x31, 0x05 | r << 3).D32(v + 4);  // mov r, cs:[LowA]; xor [v + 4], r
                return true;
            }
            case 12:
            {
                bool iopl3 = g.One(2), ldDs = !g.One(4), sup = p.Paging && g.One(2);
                uint dsel = p.Xd ? 0x20u : 0x10u;
                uint pg = (Data >> 12) + 9 + (uint)g.Rnd(5), aSup = (pg << 12) + ((uint)g.Rnd(0xFF0) & ~3u), aUser = Data + 0xE000 + (uint)g.Rnd(0x100) * 4;
                T1Tables(p);
                g.Db(0x89, 0x25).D32(T1SaveEsp);                                               // mov [SaveEsp], esp
                g.Db(0xC7, 0x05).D32(T1Cont); int contAt = g.B.Count; g.D32(0);                // mov dword [Cont], cont
                g.Db(0x65, 0xC6, 0x05).D32(Gdt + 0x6D).Db(0x89);                               // mov byte gs:[the TSS descriptor's type], 89h (not busy; GS is flat, DS may be expand-down)
                g.Db(0xB8 | r).D32(0x68).Db(0x0F, 0x00, 0xD8 | r);                             // mov r, 68h; ltr r16
                // NET200: half of the programs enter ring 3 with DS / ES / FS / GS = 63h already (DPL 3: the IRETD does not make them null), so the segments a
                // block assumes are the same before and after the IRETD and the block can RESUME natively in ring 3 (the review of S3's planted error 126:
                // the resume keeps ring 0's TLB record, and the supervisor page below is then read from ring 3 without a fault)
                bool keep = g.One(2);
                if (sup) g.Db(0x83, 0x25).D32(Pt + pg * 4).Db(0xFB).Db(0x0F, 0x01, 0x3D).D32(aSup).Db(0x8B, 0x05 | r << 3).D32(aSup);   // and dword [pte], ~4 (supervisor only); invlpg; a ring-0 load (the supervisor side knows the page)
                if (keep) g.Db(0xB8 | r).D32(0x63).Db(0x8E, 0xD8 | r, 0x8E, 0xC0 | r, 0x8E, 0xE0 | r, 0x8E, 0xE8 | r);   // mov r, 63h; mov ds / es / fs / gs, r
                // NET200: "back" (a quarter): the IRETD's target is an EARLIER instruction of the same straight line, which ring 0 has just run: the block that
                // holds the IRETD holds its target too, so the back end's resume at a jump's target goes on natively in ring 3 in the SAME block entry
                // (what error 126 needs: the privilege level changes between a block's entry and its resume). The line reads a page through SS in both
                // rings; in the last round it is the supervisor page: fine in ring 0 (and now in the supervisor side of the TLB), #PF in ring 3.
                bool back = keep && !p.Xd && sup && g.One(2);
                if (back)
                {
                    uint ub = g.Here;
                    g.Db(0xB8 | r).D32(aUser).Db(0x36, 0x83, 0x3D).D32(Vars).Db(0x01, 0x75, 0x05).Db(0xB8 | r).D32(aSup);   // mov r, user address; cmp dword ss:[rounds], 1; jne +5; mov r, the supervisor page
                    g.Db(0x36, 0x8B, r << 3 | r).Db(0x36, 0x31, 0x05 | r << 3).D32(v + 4);       // mov r, ss:[r]; xor ss:[v + 4], r
                    g.Db(0x8C, 0xC8 | r).Db(0xF7, 0xC0 | r).D32(3).Db(0x75, 20);                 // mov r, cs; test r, 3; jnz ring3 (over the 20 bytes of the frame and the IRETD)
                    g.Db(0x6A, 0x63).Db(0x68).D32(T1Stk3).Db(0x68).D32(iopl3 ? 0x3002u : 0x002u).Db(0x6A, 0x5B).Db(0x68).D32(ub).Db(0xCF);
                    sup = false;                                                               // (the read is done: not again below)
                }
                else
                {
                g.Db(0x6A, 0x63).Db(0x68).D32(T1Stk3).Db(0x68).D32(iopl3 ? 0x3002u : 0x002u).Db(0x6A, 0x5B).Db(0x68); int uAt = g.B.Count; g.D32(0); g.Db(0xCF);   // push ss3, esp3, eflags (IF off), cs3, eip3; iretd
                uint u = g.Here; for (int i = 0; i < 4; i++) g.B[uAt + i] = (byte)(u >> (8 * i));
                }
                // ---- ring 3 (SS is the only data segment that is valid at first)
                g.Db(0x8C, 0xC8 | r).Db(0x36, 0x01, 0x05 | r << 3).D32(v);                     // mov r, cs; add ss:[v], r
                g.Db(0x8C, 0xD8 | r).Db(0x36, 0x01, 0x05 | r << 3).D32(v + 4);                 // mov r, ds (null); add ss:[v + 4], r
                if (ldDs) g.Db(0xB8 | r).D32(0x63).Db(0x8E, 0xD8 | r, 0x8E, 0xC0 | r).Db(0x01, 0x05 | r << 3).D32(v);   // mov r, 63h; mov ds, r; mov es, r; add [v], r
                if (iopl3 && ldDs) g.Db(0xFB);                                                 // sti (IOPL 3: allowed; an interrupt in ring 3 switches to the ring-0 stack)
                if (sup)
                {
                    g.Db(0xB8 | r).D32(aUser);                                                 // mov r, a user page's address
                    g.Db(0x36, 0x83, 0x3D).D32(Vars).Db(0x01, 0x75, 0x05);                     // cmp dword ss:[rounds], 1; jne +5
                    g.Db(0xB8 | r).D32(aSup);                                                  // last round: the supervisor page
                    g.Db(0x36, 0x8B, r << 3 | r);                                              // mov r, ss:[r]: #PF from ring 3 in the last round (the same instruction every round)
                    g.Db(0x36, 0x31, 0x05 | r << 3).D32(v + 4);                                // xor ss:[v + 4], r
                }
                g.Db(0x8C, 0xD0 | r).Db(0x36, 0x31, 0x05 | r << 3).D32(v + 4);                 // mov r, ss; xor ss:[v + 4], r
                g.Db(0xCD, 0x40);                                                              // int 40h: back to ring 0 (the handler restores ESP and jumps to cont)
                uint cont = g.Here; for (int i = 0; i < 4; i++) g.B[contAt + i] = (byte)(cont >> (8 * i));
                g.Db(0xB8 | r).D32(dsel).Db(0x8E, 0xD8 | r, 0x8E, 0xC0 | r, 0x8E, 0xD0 | r);   // ds = es = ss = the program's data selector
                g.Db(0x8C, 0xC8 | r).Db(0x01, 0x05 | r << 3).D32(v);                           // mov r, cs; add [v], r
                g.Db(0xB8 | r).D32(0x18).Db(0x8E, 0xE0 | r).Db(0xB8 | r).D32(0x10).Db(0x8E, 0xE8 | r);   // fs = 18h, gs = 10h (ring 3 made them null)
                g.Db(0x68).D32(((uint)g.Rnd(0x1000) & 0xCD5) | 0x202).Db(0x9D);                // push flags (IF on: the gate cleared it); popfd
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
