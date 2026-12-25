// x64 megasprint, adversarial review of lane RUN200 (reports/REV-RUN200.md): DIRECTED TEMPLATES for --x86armfuzz that make Run's
// segment-specialisation test say "no" in real guest code (the lane's games and the stock fuzz say "no" 23 / 15 / 0 times per 2000 frames).
//
// NOTHING CHANGES WHAT A SEED MEANS UNLESS X86_ARMFUZZ_REVRUN IS SET: no random number is drawn here otherwise.
//   X86_ARMFUZZ_REVRUN=1       the templates take X86_ARMFUZZ_REVRUNPCT percent (default 20) of a function's items
//   X86_ARMFUZZ_REVRUNONLY=n   only template n
// GDT entries added (limit 67h): 48 flat data with limit 3FFFFF (another span), 50 flat READ-ONLY data (not "usable" for a block that
// stores: the ok bit), 58 data with base 1000h (another base), 60 flat code with limit 3FFFFF (chaining off: the CS limit),
// 68 flat data whose accessed bit is still clear (the first load writes the descriptor), 70 flat data with limit 207FFF (the callee's
// data above Data + 8000h is past it: #GP in the interpreter, a wrong span test runs it), 78 flat data with a 16-bit stack (B clear).
// TEMPLATES (a LATER function is called, so the same compiled blocks run with the usual segments and with these):
//   0 DS = 48 around a call; 1 DS = 50 around a call; 2 DS = 58 around a call; 3 DS = the other of 10 / 20 (expand-down: lo);
//   4 DS and ES changed around a call; 5 CS = 60 (far jump) around a call; 6 DS = 68 around a call; 7 SS reloaded with the same
//   kind of descriptor (48, B bit as before) around a call; 8 ES alone = 50 / 58 around a call (string stores);
//   9 DS = 70 around a call (limit inside the data); 10 SS = 78 around a call (16-bit stack: the stack mask).

namespace BrokenNes.Workshop.X86;

internal static partial class X86ArmFuzzCli
{
    private static readonly bool RevRunOn = Environment.GetEnvironmentVariable("X86_ARMFUZZ_REVRUN") is string rv && rv.Length > 0 && RevRunSay();
    private static readonly int RevRunPct = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_REVRUNPCT"), out int rp) ? rp : 20;
    private static readonly int RevRunOnly = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_REVRUNONLY"), out int ro) ? ro : -1;
    private static bool RevRunSay()
    {
        if (Environment.GetCommandLineArgs().Contains("--child")) return true;
        Console.Error.WriteLine($"x86armfuzz: X86_ARMFUZZ_REVRUN: the RUN200 review's directed templates are ON (pct {Environment.GetEnvironmentVariable("X86_ARMFUZZ_REVRUNPCT") ?? "20"}, only {Environment.GetEnvironmentVariable("X86_ARMFUZZ_REVRUNONLY") ?? "-"}): the seeds are NOT the stock generator's programs");
        return true;
    }

    /// <summary>Hook in Generate, after the tables: the five descriptors and the GDT limit.</summary>
    private static void RevRunTables(Prog p)
    {
        var m = p.Img;
        void Put(uint a, params int[] b) { for (int i = 0; i < b.Length; i++) m[a + i] = (byte)b[i]; }
        Put(Gdt + 0x48, 0xFF, 0x03, 0, 0, 0, 0x93, 0xC0, 0);
        Put(Gdt + 0x50, 0xFF, 0xFF, 0, 0, 0, 0x91, 0xCF, 0);
        Put(Gdt + 0x58, 0xFF, 0xFF, 0x00, 0x10, 0, 0x93, 0xCF, 0);
        Put(Gdt + 0x60, 0xFF, 0x03, 0, 0, 0, 0x9B, 0xC0, 0);
        Put(Gdt + 0x68, 0xFF, 0xFF, 0, 0, 0, 0x92, 0xCF, 0);
        Put(Gdt + 0x70, 0x07, 0x02, 0, 0, 0, 0x93, 0xC0, 0);
        Put(Gdt + 0x78, 0xFF, 0xFF, 0, 0, 0, 0x93, 0x8F, 0);
        m[Sys] = 0x7F;   // GDT limit (was 27h)
    }

    private static bool RevRunItem(Gen g, Prog p, int f, int nf, uint[] fAt, bool[] fRet8)
    {
        if (f + 1 >= nf) return false;
        int callee = f + 1 + g.Rnd(nf - f - 1);
        int k = g.Rnd(11);
        if (k == 2 && !g.One(3)) k = 0;   // (another base sends the callee's data elsewhere: seldom)
        if (RevRunOnly >= 0) k = RevRunOnly;
        switch (k)
        {
            case 0: case 1: case 2: case 3: case 6: case 9:
            {
                int sel = k == 0 ? 0x48 : k == 1 ? 0x50 : k == 2 ? 0x58 : k == 6 ? 0x68 : k == 9 ? 0x70 : p.Xd ? 0x10 : 0x20;
                g.Db(0x1E, 0x6A, sel, 0x1F);            // push ds; push sel; pop ds
                Call(g, callee, fAt, fRet8);
                g.Db(0x1F);                             // pop ds
                return true;
            }
            case 4:
            {
                int sel = g.One(2) ? 0x48 : p.Xd ? 0x10 : 0x20, sel2 = g.One(2) ? 0x48 : 0x68;
                g.Db(0x1E, 0x06, 0x6A, sel, 0x1F, 0x6A, sel2, 0x07);   // push ds; push es; push sel; pop ds; push sel2; pop es
                Call(g, callee, fAt, fRet8);
                g.Db(0x07, 0x1F);                       // pop es; pop ds
                return true;
            }
            case 5:
            {
                g.Db(0xEA).D32(g.Here + 6).Db(0x60, 0x00);   // jmp 60:next
                Call(g, callee, fAt, fRet8);
                g.Db(0xEA).D32(g.Here + 6).Db(0x08, 0x00);   // jmp 08:next
                return true;
            }
            case 7:
            {
                if (p.Xd) return false;                  // (SS is expand-down there: 48 would move the stack's limits; left alone)
                g.Db(0x16, 0x6A, 0x48, 0x17);            // push ss; push 48h; pop ss (the next instruction runs before any interrupt)
                g.Db(0x90);
                Call(g, callee, fAt, fRet8);
                g.Db(0x17, 0x90);                        // pop ss
                return true;
            }
            case 10:
            {
                g.Db(0x6A, 0x78, 0x17, 0x90);            // push 78h; pop ss; nop (from here the stack pointer is SP)
                Call(g, callee, fAt, fRet8);
                g.Db(0x6A, p.Xd ? 0x20 : 0x10, 0x17, 0x90);   // push the usual selector; pop ss; nop (pushed and popped through SP: balanced)
                return true;
            }
            default:
            {
                int sel = g.One(2) ? 0x50 : 0x58;
                g.Db(0x06, 0x6A, sel, 0x07);             // push es; push sel; pop es
                Call(g, callee, fAt, fRet8);
                g.Db(0x07);                              // pop es
                return true;
            }
        }
    }
}
