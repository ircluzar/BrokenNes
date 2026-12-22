// x64 megasprint, lane L6 (Emit-Flow): the lane's DIRECTED TEMPLATES for --x86armfuzz (its regression tests). First written by the
// adversarial review of the lane (reports/REV-L6.md, reports/REVL6/patch.py + patch2.py) as an overlay; here they are in the tree.
// The stock generator (X86ArmFuzzCli.cs) reaches them through four marked lines ("// L6 flow hook").
//
// NOTHING CHANGES WHAT A SEED MEANS UNLESS X86_ARMFUZZ_FLOW IS SET: no random number is drawn here otherwise.
//   X86_ARMFUZZ_FLOW=1        the templates below take X86_ARMFUZZ_FLOWPCT percent (default 30) of a function's items
//   X86_ARMFUZZ_FLOWONLY=n    only template n (0..18)
//   X86_ARMFUZZ_FLOWLIM=1     CS limit 1FFFFF, and template 16: in the last round a RET to 2xxxxx (the interpreter's #GP with nothing
//                             changed; catches X86_X64FLOWMUT=retlim). Excludes FLOWFAR (the far page is past that limit).
//   X86_ARMFUZZ_FLOWFAR=1     one linear page (Far) holds a function with two versions on two physical pages; main calls it in a loop
//                             and then maps the other version and reloads CR3, every round; template 17 calls it from the functions.
//                             Catches X86_X64FLOWMUT=chaintag (a chain to another page that does not test the TLB tag keeps running
//                             the version of the old mapping). =2: the strong form (see FlowTables / FlowFarMain): the remap loop
//                             in a routine of its own, and a stale-block routine (self-modified functions called through chains:
//                             mutant chaingen) and a late-edge routine (a Jcc first taken after its block was compiled: a chain
//                             on a static edge of the same page: mutant chainip).
// The switches are read by the parent and by its children alike (environment), so both arms run the same programs.
//
// TEMPLATES: 0 LOOP on CX (67 E2) with a random upper ECX; 1 JCXZ on CX (67 E3); 2 JECXZ with 0 / 10000h / small; 3, 4 LOOPE /
// LOOPNE on ECX or CX after a flag producer; 5 JMP reg; 6 PUSH reg through FF /6 (ESP too); 7 an inline CALL + RET n (n = 0..16,
// and 8000h more: the immediate is not sign-extended); 8 JMP [esp]; 9 CALL [esp]; 10 PUSH [esp]; 11 CALL reg / CALL [reg + 40h];
// 12 CALL + RET with the stack slot split over two pages; 13 a CALL whose push lands in its own code page; 14 the immediate of a
// MOV further on rewritten every time (self-modifying); 15 PUSH target + RET; 16 (FLOWLIM) RET past the CS limit; 17 (FLOWFAR) a
// call of the far function; 18 (FLOWFAR) a jump through the far page: JMP [slot] to a stub there that jumps back.

namespace BrokenNes.Workshop.X86;

internal static partial class X86ArmFuzzCli
{
    private static readonly bool FlowOn = Environment.GetEnvironmentVariable("X86_ARMFUZZ_FLOW") is string fv && fv.Length > 0 && FlowSay();
    private static readonly int FlowPct = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_FLOWPCT"), out int fp) ? fp : 30;
    private static readonly int FlowOnly = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_FLOWONLY"), out int fo) ? fo : -1;
    private static readonly bool FlowLim = FlowOn && Environment.GetEnvironmentVariable("X86_ARMFUZZ_FLOWLIM") == "1";
    private static readonly int FlowFar = FlowOn && !FlowLim && int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_FLOWFAR"), out int ff) && ff is 1 or 2 ? ff : 0;
    private const uint FlowSaveSp = Cnt + 0xC0, FlowFarCnt = Cnt + 0xC4, FlowFarSlot = Table + 0x7F0, FlowFarJmpSlot = Table + 0x7F4, FlowFarBack = Table + 0x7F8, FlowFarAcc = Data + 0x40, FlowFarLoop = Far + 0x2000,
        FlowStale = Far + 0x3000, FlowStaleS3 = Far + 0x3800, FlowStaleS1 = Far + 0x4000, FlowStaleSlot = Table + 0x7FC, FlowLate = Far + 0x5000, FlowLateFn = Far + 0x5800;
    private static bool FlowSay()
    {
        if (Environment.GetCommandLineArgs().Contains("--child")) return true;
        Console.Error.WriteLine($"x86armfuzz: X86_ARMFUZZ_FLOW: lane Flow's directed templates are ON (pct {Environment.GetEnvironmentVariable("X86_ARMFUZZ_FLOWPCT") ?? "30"}, only {Environment.GetEnvironmentVariable("X86_ARMFUZZ_FLOWONLY") ?? "-"}, lim {Environment.GetEnvironmentVariable("X86_ARMFUZZ_FLOWLIM") ?? "0"}, far {Environment.GetEnvironmentVariable("X86_ARMFUZZ_FLOWFAR") ?? "0"}): the seeds of this run do NOT mean what they mean without it");
        return true;
    }

    /// <summary>Hook in Generate, after the tables: the CS limit of FLOWLIM, and the two versions of the far function (X at Far + 10h: inc
    /// dword [acc]; ret. Y at Far + 1010h: add dword [acc], 100h; ret), each followed at + 40h by a stub: add dword [acc], 10000h (X) /
    /// 1000000h (Y); jmp [back].</summary>
    private static void FlowTables(Prog p, Random rng)
    {
        var m = p.Img;
        void P32(uint a, uint v) { m[a] = (byte)v; m[a + 1] = (byte)(v >> 8); m[a + 2] = (byte)(v >> 16); m[a + 3] = (byte)(v >> 24); }
        ChainTables(p, rng);   // C1 chain hook (X86_ARMFUZZ_CHAIN: X86ArmFuzzCli.Chain.cs)
        if (FlowLim) { m[Gdt + 0x08] = 0xFF; m[Gdt + 0x09] = 0x01; m[Gdt + 0x0E] = 0xC0; }   // code segment 08: limit 1FF pages = 1FFFFF
        if (FlowFar == 0) return;
        for (uint v = 0; v < 2; v++)
        {
            uint a = Far + 0x10 + v * 0x1000;
            if (v == 0) { m[a] = 0xFF; m[a + 1] = 0x05; P32(a + 2, FlowFarAcc); m[a + 6] = 0xC3; }
            else { m[a] = 0x81; m[a + 1] = 0x05; P32(a + 2, FlowFarAcc); P32(a + 6, 0x100); m[a + 10] = 0xC3; }
            uint s = Far + 0x50 + v * 0x1000;
            m[s] = 0x81; m[s + 1] = 0x05; P32(s + 2, FlowFarAcc); P32(s + 6, v == 0 ? 0x10000u : 0x1000000u); m[s + 10] = 0xFF; m[s + 11] = 0x25; P32(s + 12, FlowFarBack);
        }
        P32(FlowFarSlot, Far + 0x10); P32(FlowFarJmpSlot, Far + 0x50);
        if (FlowFar != 2) return;
        // THE STRONG FORM's loop routine, on a page of its own (Far + 2000h, never remapped), so that its block uses DS and SS only, as
        // the far function does: a chain needs two blocks of the same segment specialisation, and main's block is not one (it holds
        // whatever the random items use). `flips` times: { map the other version, reload CR3; touch every page the call needs EXCEPT
        // the far page (the stack by a push, the accumulator, the slot), so that their TLB entries are back and the call is native;
        // `inner` calls of the far function }.
        var x = new Gen(rng, FlowFarLoop, p);
        int flips = 2 + x.Rnd(3), inner = 6 + x.Rnd(6); bool ind = x.One(2);
        x.Db(0xC7, 0x05).D32(FlowFarCnt + 4).D32((uint)flips);
        uint outer = x.Here;
        if (p.Paging) { x.Db(0x81, 0x35).D32(Pt + (Far >> 12) * 4).D32(0x1000); x.Db(0x0F, 0x20, 0xD8, 0x0F, 0x22, 0xD8); }   // xor dword [pte], 1000h; mov eax, cr3; mov cr3, eax
        x.Db(0xC7, 0x05).D32(FlowFarCnt).D32((uint)inner);
        x.Db(0x50, 0x58);                                                                       // push eax; pop eax
        x.Db(0x83, 0x05).D32(FlowFarAcc).Db(0x00);                                              // add dword [acc], 0
        x.Db(0xA1).D32(FlowFarSlot);                                                            // mov eax, [slot]
        uint it2 = x.Here;
        if (ind) x.Db(0xFF, 0x15).D32(FlowFarSlot); else x.Db(0xE8).D32(Far + 0x10 - (x.Here + 4));   // call [slot] / call far
        x.Db(0xFF, 0x0D).D32(FlowFarCnt); x.Db(0x75, (int)(it2 - (x.Here + 2)));
        x.Db(0xFF, 0x0D).D32(FlowFarCnt + 4); x.Db(0x0F, 0x85).D32(outer - (x.Here + 4));
        x.Db(0xC3);
        x.B.CopyTo(m, (int)FlowFarLoop); p.Funcs.Add((FlowFarLoop, x.Here, "far loop"));

        // THE STALE-BLOCK ROUTINE (page Far + 3000h; catches the mutant chaingen). Two small functions whose immediate
        // the routine rewrites, then calls 4 times: S1 on another page (Far + 4000h), called directly (a chain to another page), S3 on
        // the routine's own page, called through a slot (a chain to a computed target on the same page). The 4 calls let the
        // rewritten function be compiled again and its block entry be published; the next rewrite (a store onto its code line)
        // moves the code-write generation on, so that entry is stale when the next call comes: a chain that does not test the
        // generation runs the function's old code with the old immediate.
        void Fn(uint at, uint imm, uint acc) { m[at] = 0xB8; P32(at + 1, imm); m[at + 5] = 0x01; m[at + 6] = 0x05; P32(at + 7, acc); m[at + 11] = 0xC3; }   // mov eax, imm; add [acc], eax; ret
        Fn(FlowStaleS1, 0x1000, FlowFarAcc + 4); Fn(FlowStaleS3, 0x100000, FlowFarAcc + 8); P32(FlowStaleSlot, FlowStaleS3);
        var y = new Gen(rng, FlowStale, p);
        y.Db(0xC7, 0x05).D32(FlowFarCnt + 8).D32((uint)(6 + y.Rnd(6)));
        uint g1 = y.Here;
        y.Db(0xFF, 0x05).D32(FlowStaleS1 + 1);                                                  // inc dword [S1's immediate]
        y.Db(0xC7, 0x05).D32(FlowFarCnt + 12).D32(4);
        uint k1 = y.Here;
        y.Db(0xE8).D32(FlowStaleS1 - (y.Here + 4));                                             // call S1
        y.Db(0xFF, 0x0D).D32(FlowFarCnt + 12); y.Db(0x75, (int)(k1 - (y.Here + 2)));
        y.Db(0xFF, 0x05).D32(FlowStaleS3 + 1);                                                  // inc dword [S3's immediate]
        y.Db(0xC7, 0x05).D32(FlowFarCnt + 12).D32(4);
        uint k2 = y.Here;
        y.Db(0xFF, 0x15).D32(FlowStaleSlot);                                                    // call [slot]
        y.Db(0xFF, 0x0D).D32(FlowFarCnt + 12); y.Db(0x75, (int)(k2 - (y.Here + 2)));
        y.Db(0xFF, 0x0D).D32(FlowFarCnt + 8); y.Db(0x0F, 0x85).D32(g1 - (y.Here + 4));          // dec [count]; jnz g1
        y.Db(0xC3);
        y.B.CopyTo(m, (int)FlowStale); p.Funcs.Add((FlowStale, y.Here, "stale-block loop"));

        // THE LATE-EDGE ROUTINE (page Far + 5000h, no self-modifying code: the generation stands still; catches the mutant chainip).
        // A Jcc that is not taken while the routine's block is compiled (the count is still above 5) and taken 5 times later: its
        // target T is on the same page but not in the block (never-run code is left out of a region), so the edge is a chain to a
        // block of its own (a static edge on the same page). T uses DS and SS as the routine does, and calls a function: a chain
        // that hands over a wrong Ip pushes a wrong return address.
        { uint f5 = FlowLateFn; m[f5] = 0xFF; m[f5 + 1] = 0x05; P32(f5 + 2, FlowFarAcc + 16); m[f5 + 6] = 0xC3; }   // inc dword [acc + 16]; ret
        var z = new Gen(rng, FlowLate, p);
        z.Db(0xC7, 0x05).D32(FlowFarCnt + 16).D32((uint)(9 + z.Rnd(6)));
        uint h1 = z.Here;
        z.Db(0x50, 0x58);                                                                       // push eax; pop eax (SS: the loop's block must use DS and SS, as the block at T does, for the chain's key to match)
        z.Db(0x83, 0x3D).D32(FlowFarCnt + 16).Db(0x05);                                         // cmp dword [count], 5
        z.Db(0x0F, 0x86); int jat = z.B.Count; z.D32(0);                                        // jbe T
        uint back = z.Here;
        z.Db(0xFF, 0x0D).D32(FlowFarCnt + 16); z.Db(0x0F, 0x85).D32(h1 - (z.Here + 4));         // dec [count]; jnz h1
        z.Db(0xC3);
        uint tAt = z.Here; { uint rel = tAt - back; for (int i = 0; i < 4; i++) z.B[jat + i] = (byte)(rel >> (8 * i)); }
        z.Db(0xFF, 0x05).D32(FlowFarAcc + 12);                                                  // T: inc dword [acc + 12]
        z.Db(0xE8).D32(FlowLateFn - (z.Here + 4));                                              //    call the function
        z.Db(0xE9).D32(back - (z.Here + 4));                                                    //    jmp back
        z.B.CopyTo(m, (int)FlowLate); p.Funcs.Add((FlowLate, z.Here, "late-edge loop"));
    }

    /// <summary>
    /// Hook in Generate, at the end of main's round (before dec [rounds]; jnz top). FLOWFAR=1 (the review's form): 4 times { call
    /// far; call [slot] }, then the page maps the other version and CR3 is reloaded. FLOWFAR=2 (the strong form): a call of
    /// the loop routine FlowTables wrote. WHY THE REVIEW'S FORM IS WEAK (it catches the mutant chaintag in under 1 program of 100):
    /// (1) a CR3 reload flushes the whole TLB, so the first far call after it misses the TLB on its own push (the stack page) and is
    /// interpreted: it never reaches the chain; (2) a chain needs two blocks of the same segment specialisation, and main's block
    /// (all of main, with whatever segments its random items use) is rarely one with the far function's.
    /// </summary>
    private static void FlowFarMain(Gen x, Prog p)
    {
        ChainMain(x, p);   // C1 chain hook
        void Remap() { if (p.Paging) { x.Db(0x81, 0x35).D32(Pt + (Far >> 12) * 4).D32(0x1000); x.Db(0x0F, 0x20, 0xD8, 0x0F, 0x22, 0xD8); } }   // xor dword [pte], 1000h; mov eax, cr3; mov cr3, eax
        if (FlowFar == 1)
        {
            x.Db(0xC7, 0x05).D32(FlowFarCnt).D32(4);
            uint it = x.Here;
            x.Db(0xE8).D32(Far + 0x10 - (x.Here + 4)); x.Db(0xFF, 0x15).D32(FlowFarSlot);
            x.Db(0xFF, 0x0D).D32(FlowFarCnt); x.Db(0x75, (int)(it - (x.Here + 2)));
            Remap();
            return;
        }
        x.Db(0xE8).D32(FlowFarLoop - (x.Here + 4));                                             // the strong form: call the loop routine (FlowTables)
        x.Db(0xE8).D32(FlowStale - (x.Here + 4));                                               // the stale-block routine
        x.Db(0xE8).D32(FlowLate - (x.Here + 4));                                                // and the late-edge routine
    }

    /// <summary>Hook in Item: one directed item. False: nothing was written (the stock item follows).</summary>
    private static bool FlowItem(Gen g, Prog p, int f, int nf, uint[] fAt, bool[] fRet8)
    {
        int k = g.Rnd(FlowLim || FlowFar != 0 ? 19 : 16);
        if (FlowOnly >= 0) k = FlowOnly;
        switch (k)
        {
            case 0:
            {   // LOOP on CX (67 E2): ECX's upper half is random and must stay
                g.Db(0xB9).D32((uint)g.Rnd(0x10000) << 16 | (uint)(1 + g.Rnd(6)));
                int old = g.Avoid; bool ro = g.RegOnly; g.Avoid |= 2; g.RegOnly = true;
                int top = g.B.Count; int n = 1 + g.Rnd(3); for (int i = 0; i < n; i++) g.Simple();
                g.Avoid = old; g.RegOnly = ro;
                g.Db(0x67); g.Db(0xE2, top - (g.B.Count + 2));
                return true;
            }
            case 1:
            {   // JCXZ on CX (67 E3) with ECX != 0 but CX == 0, and the others
                g.Db(0xB9).D32((uint)(1 + g.Rnd(0xFFFF)) << 16 | (g.One(2) ? 0u : (uint)g.Rnd(3)));
                g.Db(0x67, 0xE3, 0); int q = g.B.Count; g.Simple(); Patch(g, q, false);
                return true;
            }
            case 2:
            {   // JECXZ with ECX = 0 / 10000h / small
                g.Db(0xB9).D32(g.One(2) ? 0u : g.One(2) ? 0x10000u : (uint)g.Rnd(3));
                g.Db(0xE3, 0); int q = g.B.Count; g.Simple(); Patch(g, q, false);
                return true;
            }
            case 3: case 4:
            {   // LOOPE / LOOPNE, on ECX or CX, after a flag producer (or after whatever the stretch left)
                bool cx16 = g.One(3);
                g.Db(0xB9).D32((cx16 ? (uint)g.Rnd(0x10000) << 16 : 0u) | (uint)(1 + g.Rnd(6)));
                int old = g.Avoid; bool ro = g.RegOnly; g.Avoid |= 2; g.RegOnly = true;
                int top = g.B.Count; int n = 1 + g.Rnd(3); for (int i = 0; i < n; i++) g.Simple();
                g.Avoid = old; g.RegOnly = ro;
                if (!g.One(4)) { int a = g.AnyReg(), b = g.AnyReg(); if (g.One(3)) g.Db(0x85, 0xC0 | a << 3 | b); else if (g.One(2)) g.Db(0x39, 0xC0 | a << 3 | b); else { g.Db(0x83, 0xF8 | a); g.Db(g.Rnd(4)); } }
                if (cx16) g.Db(0x67);
                g.Db(0xE0 | g.Rnd(2), top - (g.B.Count + 2));
                return true;
            }
            case 5:
            {   // JMP reg
                int r = g.Rnd(4); g.Db(0xB8 | r); int at = g.B.Count; g.D32(0); g.Db(0xFF, 0xE0 | r);
                if (g.One(2)) { int n = 1 + g.Rnd(5); for (int i = 0; i < n; i++) g.Db(g.Rnd(256)); }
                uint to = g.Here; for (int i = 0; i < 4; i++) g.B[at + i] = (byte)(to >> (8 * i));
                return true;
            }
            case 6:
            {   // PUSH reg through FF /6 (ESP too), POP
                g.Db(0xFF, 0xF0 | g.AnyReg()); g.Db(0x58 | g.DReg());
                return true;
            }
            case 7:
            {   // an inline CALL + RET n, n = 0..16 (and 8000h more: the immediate is not sign-extended)
                int n = g.Rnd(5); bool big = g.One(4);
                for (int i = 0; i < n; i++) g.Db(0x68).D32((uint)g.Rnd(100000));
                g.Db(0xE8).D32(2); g.Db(0xEB, 0x03); g.Db(0xC2).D16((uint)(4 * n) + (big ? 0x8000u : 0u));
                if (big) g.Db(0x81, 0xEC).D32(0x8000);
                return true;
            }
            case 8:
            {   // JMP [esp]
                g.Db(0x68); int at = g.B.Count; g.D32(0); g.Db(0xFF, 0x24, 0x24);
                if (g.One(2)) { int n = 1 + g.Rnd(5); for (int i = 0; i < n; i++) g.Db(g.Rnd(256)); }
                uint to = g.Here; for (int i = 0; i < 4; i++) g.B[at + i] = (byte)(to >> (8 * i));
                g.Db(0x8D, 0x64, 0x24, 0x04);
                return true;
            }
            case 9:
            {   // CALL [esp] (the target is read before the push)
                int f2 = -1; for (int t = f + 1; t < nf; t++) if (!fRet8[t] && (f2 < 0 || g.One(2))) f2 = t;
                if (f2 < 0) return false;
                g.Db(0x68).D32(fAt[f2]); g.Db(0xFF, 0x14, 0x24); g.Db(0x8D, 0x64, 0x24, 0x04);
                return true;
            }
            case 10:
            {   // PUSH [esp], POP
                g.Db(0xFF, 0x34, 0x24); g.Db(0x58 | g.DReg());
                return true;
            }
            case 11:
            {   // CALL reg (any data register) / CALL [reg + 40h]
                if (f + 1 >= nf) return false;
                int f2 = f + 1 + g.Rnd(nf - f - 1);
                if (fRet8[f2]) { g.Db(0x68).D32((uint)g.Rnd(1000)); g.Db(0x50 | g.AnyReg()); }
                int r = g.Rnd(4);
                if (g.One(2)) g.Db(0xB8 | r).D32(fAt[f2]).Db(0xFF, 0xD0 | r);
                else g.Db(0xB8 | r).D32(Table + (uint)f2 * 4 - 0x40).Db(0xFF, 0x50 | r, 0x40);
                return true;
            }
            case 12:
            {   // CALL + RET with the stack slot split over two pages (or just under the page end)
                g.Db(0x89, 0x25).D32(FlowSaveSp); g.Db(0xBC).D32(Data + 0xE000 + (uint)g.Rnd(4));
                g.Db(0xE8).D32(2); g.Db(0xEB, 0x01); g.Db(0xC3);
                g.Db(0x8B, 0x25).D32(FlowSaveSp);
                return true;
            }
            case 13:
            {   // CALL whose push lands in this function's own code page (bytes that are never run)
                g.Db(0x89, 0x25).D32(FlowSaveSp); g.Db(0xBC); int at = g.B.Count; g.D32(0);
                g.Db(0xE8).D32(0); g.Db(0x8D, 0x64, 0x24, 0x04);
                g.Db(0x8B, 0x25).D32(FlowSaveSp); g.Db(0xEB, 0x40);
                uint pad = g.Here; for (int i = 0; i < 64; i++) g.Db(0x90);
                uint sp = pad + 16 + 4 * (uint)g.Rnd(12); for (int i = 0; i < 4; i++) g.B[at + i] = (byte)(sp >> (8 * i));
                return true;
            }
            case 14:
            {   // self-modifying: the immediate of a MOV further on is written every time
                int r = 1 + g.Rnd(3);
                g.Db(0xA1).D32(Vars); g.Db(0xA3); int at = g.B.Count; g.D32(0);
                if (g.One(2)) g.Simple();
                g.Db(0xB8 | r); uint ia = g.Here; g.D32(0x11111111);
                for (int i = 0; i < 4; i++) g.B[at + i] = (byte)(ia >> (8 * i));
                return true;
            }
            case 16 when FlowLim:
            {   // the last round: RET past the CS limit (#GP, nothing changed)
                g.Db(0x83, 0x3D).D32(Vars).Db(0x01, 0x75, 6); g.Db(0x68).D32(0x200000 + (uint)g.Rnd(0x1000)); g.Db(0xC3);
                return true;
            }
            case 17 when FlowFar != 0:
            {   // a call of the far function
                if (g.One(2)) g.Db(0xE8).D32(Far + 0x10 - (g.Here + 4)); else g.Db(0xFF, 0x15).D32(FlowFarSlot);
                return true;
            }
            case 18 when FlowFar != 0:
            {   // through the far page and back: back = the next instruction; jmp [slot]
                g.Db(0xC7, 0x05).D32(FlowFarBack); int at = g.B.Count; g.D32(0); g.Db(0xFF, 0x25).D32(FlowFarJmpSlot);
                uint to = g.Here; for (int i = 0; i < 4; i++) g.B[at + i] = (byte)(to >> (8 * i));
                return true;
            }
            default:
            {   // PUSH target; RET (a return that no CALL made)
                g.Db(0x68); int at = g.B.Count; g.D32(0); g.Db(0xC3);
                if (g.One(2)) { int n = 1 + g.Rnd(5); for (int i = 0; i < n; i++) g.Db(g.Rnd(256)); }
                uint to = g.Here; for (int i = 0; i < 4; i++) g.B[at + i] = (byte)(to >> (8 * i));
                return true;
            }
        }
    }
}
