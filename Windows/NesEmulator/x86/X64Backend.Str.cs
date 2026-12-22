// x64 megasprint: lane STR's file (L5B, 2026-12-22; first version and the STOS example by lane core). Owner: lane Str.
// THE CONTRACT is at the top of X64Backend.Core.cs. Reference: the interpreter's string functions (I386.Exec.cs: Stos, Movs, Cmps,
// Lods, Scas, their REP loops and the chunk fast paths MovsChunk / StosChunk / CmpChunk).
//
// KINDS
//   DK_STOS   (29)  STOSB / STOSW / STOSD without REP
//   DK_STR    (32)  MOVS (Op 0) / CMPS (1) / LODS (2) / SCAS (3) without REP; Seg = the source segment (DS or the override)
//   DK_REPSTR (33)  the REP forms: Op = the opcode byte (A4..A7, AA..AF), Reg = 1 (F3) / 2 (F2), Seg = the override or -1
//
// WHAT THE INTERPRETER DOES, AND WHAT THAT ALLOWS
//   - One element: translate the source (read), translate the destination (write), load, store, advance eSI / eDI by +-n (DF) in the
//     ADDRESS size (16-bit: only SI / DI change, the upper halves stay), CMPS / SCAS: SetSub(bits, a, b) (a = the source / the
//     accumulator, b = [ES:eDI]). A fault changes nothing of that element.
//   - REP: the WHOLE instruction is one step of the budget and one clock charge (no interrupt point inside); eCX in the address size;
//     eCX = 0: nothing at all happens (the flag record stays). The chunk fast paths are only shortcuts: every path leaves exactly what
//     the element loop leaves, and the element loop is "forward / backward, element by element, on physical memory".
//   - RepCharge (clock per iteration: 8086 / 286 tables, 386SX bus cycles) is the one thing that counts iterations: a CPU that has it
//     never gets the native loop (the helper runs the interpreter's own loop for it).
//   So a native REP may do any number of elements, leave the registers (and the flag record of the last compare) as "between two
//   iterations", and hand the rest to the interpreter through c.Restart: the interpreter continues from eCX and counts the one
//   instruction. Every guard of an element (c.MemAt: limit, TLB tag, page split, plain RAM, code lines) is therefore taken with the
//   state between two iterations.
//
// THE NATIVE REP LOOP (EmitRep)
//     top:    eCX == 0 -> done
//             guards of one element (c.MemAt for the source, then for the destination)
//             DF = 0 and both segments are flat (or Win98's expand-down flat) in this region:
//                 k = min(eCX, elements to the end of the page of either operand, 16-bit addressing: to offset 10000h)
//                 k >= 2, and for a store no code line under the k elements: THE BULK STEP on the host
//                 (rep movs / rep stos / repe, repne cmps / scas with rsi, rdi, rcx saved around it; LODS: the last element), -> top
//     single: one element (either direction), -> top (CMPS / SCAS: or done on the stop condition)
//     done:
//   The tag hit of the first element's page covers the whole page (same linear page, plain RAM, and for the expand-down flat
//   segments the 64 KB-and-up tag set), so the bulk step needs no more guards. The host's rep movs is the element loop exactly
//   (forward, overlap included), on [RAM + physical address].
//
// THE HELPER (HRep, id 96): the IL's DK_REPSTR case (JPrep, JRepStr, JCodeSame) through the core's helper service. Used when the
//   native loop cannot be (a segment of the form is not specialised in this region: lane L2's InsSegs does not list DK_REPSTR, see
//   REQUESTS in reports/L5B.md; paging off; a CPU with RepCharge) and with X86_X64STR=helper.
//
// SWITCHES (all default off, read only when the x64 backend exists)
//   X86_X64STR=helper   every REP form through the helper (no native loop)
//   X86_X64STR=nofast   native REP loops without the bulk step (element by element)
//   X86_X64STR=interp   every string form interpreted (as before this lane, minus core's STOS example)
//   X86_X64STRCOUNT=1   run-time counts per form (native instructions, bulk steps and their elements, single elements, helper calls)
//   X86_X64STRMUT=name  a PLANTED ERROR for the tests (see StrMut): the differential tools must catch each one
//   X86_X64DENY names   stos movs cmps lods scas rep-movs rep-stos rep-lods rep-cmps rep-scas rep-native (contract 8)

using System.Runtime.InteropServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    private sealed unsafe partial class X64Backend
    {
        private const int HidRep = 96;
        private const int SMovs = 0, SCmps = 1, SLods = 2, SScas = 3, SStos = 4;
        private static readonly string[] StrNames = { "movs", "cmps", "lods", "scas", "stos" };

        /// <summary>X86_X64STR: "" (native + helper), helper, nofast, interp.</summary>
        private static readonly string StrMode = (Environment.GetEnvironmentVariable("X86_X64STR") ?? "").Trim().ToLowerInvariant();
        /// <summary>X86_X64STRMUT: a planted error (tests only). Names: movs-dir (MOVS ignores DF), movs-bulk (the bulk copy leaves
        /// its last element), stos-di (eDI one element short after a bulk fill), cmps-rec (the record's operands exchanged), scas-stop
        /// (the bulk compare stops on the opposite condition), lods-last (the bulk LODS takes the element after the last),
        /// rep-codemark (no code-line test under a bulk store), rep-a16 (no 64 KB bound of a 16-bit bulk step), cmps-bulk-last (the
        /// record of a bulk compare from the element after the last), stos-a16 (STOS with a 16-bit address advances EDI).</summary>
        private static readonly string StrMut = (Environment.GetEnvironmentVariable("X86_X64STRMUT") ?? "").Trim().ToLowerInvariant();
        internal static readonly string[] StrMutNames = { "movs-dir", "movs-bulk", "stos-di", "cmps-rec", "scas-stop", "lods-last", "rep-codemark", "rep-a16", "cmps-bulk-last", "stos-a16" };
        private static readonly bool StrCountOn = Environment.GetEnvironmentVariable("X86_X64STRCOUNT") == "1";
        // counters: [kind * 8 + j]; j: 0 native instructions without REP, 1 native REP instructions completed, 2 bulk steps, 3 bulk elements,
        // 4 single elements of REP loops
        private static readonly long* StrCnt = (long*)NativeMemory.AllocZeroed(64 * sizeof(long));
        private static readonly long[] StrHelperCalls = new long[5], StrHelperFails = new long[5], StrHelperLeaves = new long[5];
        // compile time: [kind, j]; j: 0 native without REP, 1 native REP loop, 2 REP through the helper, 3 interpreted
        private static readonly long[,] StrSites = new long[5, 4];
        private static int _strHooked;

        partial void RegisterStr()
        {
            RegisterHelper(HidRep, &HRep);
            Register(DK_STOS, EmitStos);
            Register(DK_STR, EmitStr);
            Register(DK_REPSTR, EmitRep);
            if (StrMode.Length != 0) Console.Error.WriteLine($"x86 x64 backend: X86_X64STR=\"{StrMode}\" (string forms: {(StrMode is "helper" or "nofast" or "interp" ? "as asked" : "NOT UNDERSTOOD, IGNORED")})");
            if (StrMut.Length != 0) Console.Error.WriteLine($"x86 x64 backend: X86_X64STRMUT=\"{StrMut}\": A PLANTED ERROR IS ACTIVE IN THE STRING FORMS (tests only){(Array.IndexOf(StrMutNames, StrMut) < 0 ? " - NAME NOT KNOWN, NOTHING PLANTED" : "")}");
        }

        /// <summary>The lane's lines in the run report (after the core's own).</summary>
        private static void StrHook()
        {
            if (Interlocked.Exchange(ref _strHooked, 1) != 0) return;
            var prev = X64Rt.Extra;
            X64Rt.Extra = () => (prev != null ? prev() + "\n" : "") + StrSummary();
        }

        internal static string StrSummary()
        {
            var sb = new System.Text.StringBuilder("x86 x64 string forms compiled (native / native REP loop / REP helper / interpreted):");
            for (int k = 0; k < 5; k++) sb.Append($" {StrNames[k]}={Interlocked.Read(ref StrSites[k, 0])}/{Interlocked.Read(ref StrSites[k, 1])}/{Interlocked.Read(ref StrSites[k, 2])}/{Interlocked.Read(ref StrSites[k, 3])}");
            sb.Append("; REP helper calls (faults, leaves):");
            for (int k = 0; k < 5; k++) sb.Append($" {StrNames[k]}={StrHelperCalls[k]} ({StrHelperFails[k]}, {StrHelperLeaves[k]})");
            if (StrCountOn)
            {
                sb.Append("\nx86 x64 string forms run (X86_X64STRCOUNT; without REP / REP completed natively / bulk steps / bulk elements / single elements):");
                for (int k = 0; k < 5; k++) sb.Append($" {StrNames[k]}={StrCnt[k * 8]}/{StrCnt[k * 8 + 1]}/{StrCnt[k * 8 + 2]}/{StrCnt[k * 8 + 3]}/{StrCnt[k * 8 + 4]}");
            }
            return sb.ToString();
        }

        // ------------------------------------------------------------------------------------------------ small pieces
        private static X64M Spill(int i) => St(XSpill + 8 * i);
        private static X64M Ram(X64R pa) => new(X64Map.Mem, pa, 1);
        private static int Log2(int n) => n == 4 ? 2 : n == 2 ? 1 : 0;

        /// <summary>X86_X64STRCOUNT: counter j of this kind += 1 (or += the 32-bit value in `by`). Uses T2; changes the host flags.</summary>
        private static void Cnt(Ctx c, int kind, int j, X64R by = X64R.RSP)
        {
            if (!StrCountOn) return;
            c.A.MovRI64(Ctx.T2, (long)(StrCnt + kind * 8 + j));
            if (by == X64R.RSP) c.A.IncM(8, new X64M(Ctx.T2)); else c.A.AluMR(X64Alu.Add, 8, new X64M(Ctx.T2), by);
        }

        /// <summary>T3 = the offset in guest register reg (6 eSI, 7 eDI) in the address size. 16-bit addressing: an element that would
        /// run past offset FFFF is left to the interpreter (a guard; nothing is written before it).</summary>
        private static void Ofs(Ctx c, int reg, bool a16, int n)
        {
            var a = c.A;
            if (!a16) { a.MovRR(4, Ctx.T3, Ctx.G(reg)); return; }
            a.MovzxRR(4, Ctx.T3, 2, Ctx.G(reg));
            if (n > 1) { a.AluRI(X64Alu.Cmp, 4, Ctx.T3, 0x10000 - n); c.GuardJcc(X64Cc.A, X64Why.Guard); }
        }

        /// <summary>dst = DF ? -n : n (the interpreter's Dir). Uses tmp; changes the host flags.</summary>
        private static void Dir(Ctx c, X64R dst, X64R tmp, int n)
        {
            var a = c.A;
            a.MovRI(4, dst, n); a.MovRI(4, tmp, unchecked((uint)-n));
            a.TestMI(4, Ctx.FlagMem(HotState.OfsFlags), (int)DF);
            a.CmovRR(4, X64Cc.NE, dst, tmp);
        }

        /// <summary>The interpreter's Adv(reg, dir): the register in the address size += by (16-bit: the upper half stays).</summary>
        private static void Adv(Ctx c, int reg, bool a16, X64R by) => c.A.AluRR(X64Alu.Add, a16 ? 2 : 4, Ctx.G(reg), by);

        /// <summary>dst = the element at physical address pa, zero-extended.</summary>
        private static void LoadZx(Ctx c, X64R dst, X64R pa, int n)
        {
            if (n == 4) c.A.MovRM(4, dst, Ram(pa)); else c.A.MovzxRM(4, dst, n, Ram(pa));
        }

        /// <summary>The interpreter's SetSub(bits, a, b): CcSrc1 = Sext(a), CcSrc2 = Sext(b), CcDst = Sext(a - b), SUB, every flag lazy.
        /// ra / rb keep their values; tmp and T2 are used.</summary>
        private static void Rec(Ctx c, int bits, X64R ra, X64R rb, X64R tmp)
        {
            if (StrMut == "cmps-rec") (ra, rb) = (rb, ra);
            c.FlagSrc1(bits, ra); c.FlagSrc2(bits, rb);
            c.A.MovRR(4, tmp, ra); c.A.AluRR(X64Alu.Sub, 4, tmp, rb);
            c.FlagDst(bits, tmp); c.FlagOp(Cc.SUB, ALL, bits);
        }

        private static bool StrInterp(Ctx c, int kind, X64Why why) { Interlocked.Increment(ref StrSites[kind, 3]); return c.Interp(why); }

        // ------------------------------------------------------------------------------------------------ without REP
        /// <summary>
        /// STOS: [ES:eDI] = AL / AX / EAX; eDI += DF ? -n : n (address size). No flags. The guards (MemAt) come before the store and
        /// the eDI update.
        /// </summary>
        private static bool EmitStos(Ctx c)
        {
            var e = c.E; var a = c.A; int n = e.Bits / 8;
            StrHook();
            if (StrMode == "interp" || c.Denied("stos")) return StrInterp(c, SStos, X64Why.Denied);
            if (!c.MemCan(SEG_ES)) return StrInterp(c, SStos, c.MemWhy);
            Ofs(c, 7, e.A16, n);
            if (!c.MemAt(Ctx.T3, SEG_ES, n, true, out var m)) return StrInterp(c, SStos, c.MemWhy);
            a.MovMR(n, m, X64R.RAX);
            Dir(c, Ctx.T0, Ctx.T1, n);
            Adv(c, 7, e.A16 && StrMut != "stos-a16", Ctx.T0);
            Cnt(c, SStos, 0);
            Interlocked.Increment(ref StrSites[SStos, 0]);
            return true;
        }

        /// <summary>
        /// MOVS / CMPS / LODS / SCAS without REP (the interpreter's Movs / Cmps / Lods / Scas with _rep 0). Both operands' guards first
        /// (the source, then the destination: the interpreter's order of translation, and a fault changes nothing either way).
        /// </summary>
        private static bool EmitStr(Ctx c)
        {
            var e = c.E; var a = c.A; int bits = e.Bits, n = bits / 8; bool a16 = e.A16;
            int kind = e.Op;                                           // 0 MOVS, 1 CMPS, 2 LODS, 3 SCAS
            if ((uint)kind > 3) return c.Interp();
            StrHook();
            bool usesSi = kind != SScas, usesDi = kind != SLods;
            int segS = e.Seg < 0 ? SEG_DS : e.Seg;
            if (StrMode == "interp" || c.Denied(StrNames[kind])) return StrInterp(c, kind, X64Why.Denied);
            if (usesSi && !c.MemCan(segS) || usesDi && !c.MemCan(SEG_ES)) return StrInterp(c, kind, c.MemWhy);
            if (usesSi)
            {
                Ofs(c, 6, a16, n);
                if (!c.MemAt(Ctx.T3, segS, n, false, out _)) return StrInterp(c, kind, c.MemWhy);
                if (usesDi) a.MovRR(4, Ctx.T0, Ctx.T3);                // the source's physical address lives in T0 across the second MemAt
            }
            if (usesDi)
            {
                Ofs(c, 7, a16, n);
                if (!c.MemAt(Ctx.T3, SEG_ES, n, kind == SMovs, out _)) return StrInterp(c, kind, c.MemWhy);
            }
            switch (kind)
            {
                case SMovs:
                    a.MovRM(n, Ctx.T1, Ram(Ctx.T0)); a.MovMR(n, Ram(Ctx.T3), Ctx.T1);
                    Dir(c, Ctx.T0, Ctx.T1, n);
                    if (StrMut == "movs-dir") a.MovRI(4, Ctx.T0, n);
                    Adv(c, 6, a16, Ctx.T0); Adv(c, 7, a16, Ctx.T0);
                    break;
                case SLods:
                    a.MovRM(n, X64R.RAX, Ram(Ctx.T3));                 // SReg(bits, 0, v): AL / AX keep the rest of EAX; 32: the whole register
                    Dir(c, Ctx.T0, Ctx.T1, n);
                    Adv(c, 6, a16, Ctx.T0);
                    break;
                case SCmps:
                    LoadZx(c, Ctx.T1, Ctx.T3, n); LoadZx(c, Ctx.T0, Ctx.T0, n);   // b = [ES:eDI], a = [seg:eSI]
                    Dir(c, Ctx.T2, Ctx.T3, n);
                    Adv(c, 6, a16, Ctx.T2); Adv(c, 7, a16, Ctx.T2);
                    Rec(c, bits, Ctx.T0, Ctx.T1, Ctx.T3);
                    break;
                default:                                               // SCAS: a = AL / AX / EAX, b = [ES:eDI]
                    LoadZx(c, Ctx.T1, Ctx.T3, n); c.LoadG(bits, Ctx.T0, 0);
                    Dir(c, Ctx.T2, Ctx.T3, n);
                    Adv(c, 7, a16, Ctx.T2);
                    Rec(c, bits, Ctx.T0, Ctx.T1, Ctx.T3);
                    break;
            }
            Cnt(c, kind, 0);
            Interlocked.Increment(ref StrSites[kind, 0]);
            return true;
        }

        // ------------------------------------------------------------------------------------------------ REP
        /// <summary>Is [seg : ...] in this region a segment whose whole page is valid once one element of it passed c.MemAt? (flat, or
        /// Win98's expand-down flat: the same two classes X64Backend.Mem.cs tests without an explicit limit test). Anything else: the
        /// native loop goes element by element (every element has its own limit test in c.MemAt).</summary>
        private static bool PageWide(Ctx c, int seg)
        {
            var sp = c.R.Spec;
            if (!c.R.Pg || sp == null || (uint)seg >= 6 || (sp.Mask >> seg & 1) == 0) return false;
            uint bs = sp.Base[seg], span = sp.Span[seg], lo = sp.Lo[seg];
            bool flat = lo == 0 && span == 0xffffffffu && (bs & 0xfff) == 0;
            bool hi = M7Lo && !M7LoMut && bs == 0 && lo != 0 && lo <= LoPages << 12 && lo + span == 0xffffffffu;
            return flat || hi;
        }

        /// <summary>The REP forms: the native loop of the file header, or the helper.</summary>
        private static bool EmitRep(Ctx c)
        {
            var e = c.E; var a = c.A;
            int opc = e.Op, bits = e.Bits, n = bits / 8, rep = e.Reg; bool a16 = e.A16;
            int kind = opc switch { 0xa4 or 0xa5 => SMovs, 0xa6 or 0xa7 => SCmps, 0xaa or 0xab => SStos, 0xac or 0xad => SLods, 0xae or 0xaf => SScas, _ => -1 };
            if (kind < 0 || rep is not (1 or 2)) return c.Interp();
            StrHook();
            bool usesSi = kind is SMovs or SCmps or SLods, usesDi = kind != SLods, cmp = kind is SCmps or SScas, write = kind is SMovs or SStos;
            int segS = e.Seg < 0 ? SEG_DS : e.Seg;
            if (c.Cpu == null) return c.Interp();
            if (StrMode == "interp" || c.Denied("rep-" + StrNames[kind])) return StrInterp(c, kind, X64Why.Denied);
            bool native = StrMode != "helper" && c.Cpu._repCost16 == null && !c.Cpu._sx
                && (!usesSi || c.MemCan(segS)) && (!usesDi || c.MemCan(SEG_ES)) && !c.Denied("rep-native");
            if (!native)
            {
                if (cmp) c.FlagsTouched();
                c.Helper(HidRep);
                Interlocked.Increment(ref StrSites[kind, 2]);
                return true;
            }
            bool fast = StrMode != "nofast" && (!usesSi || PageWide(c, segS)) && (!usesDi || PageWide(c, SEG_ES));
            int asz = a16 ? 2 : 4, lg = Log2(n);
            int top = a.NewLabel(), done = a.NewLabel(), single = a.NewLabel();

            a.Bind(top);
            a.TestRR(asz, X64R.RCX, X64R.RCX); a.Jcc(X64Cc.E, done);
            // the guards of one element; the state here is "between two iterations" (or the instruction's start).
            // After them: two operands: T0 = the source's physical address, T3 = the destination's; one operand: T3.
            if (usesSi)
            {
                Ofs(c, 6, a16, n);
                if (!c.MemAt(Ctx.T3, segS, n, false, out _)) return StrInterp(c, kind, c.MemWhy);
                if (usesDi) a.MovRR(4, Ctx.T0, Ctx.T3);
            }
            if (usesDi)
            {
                Ofs(c, 7, a16, n);
                if (!c.MemAt(Ctx.T3, SEG_ES, n, write, out _)) return StrInterp(c, kind, c.MemWhy);
            }
            if (fast)
            {
                a.TestMI(4, Ctx.FlagMem(HotState.OfsFlags), (int)DF); a.Jcc(X64Cc.NE, single);
                // T1 = k = min(eCX, elements to the page end of both operands, 16-bit addressing: to offset 10000h)
                a.MovRR(4, Ctx.T1, Ctx.T3); a.AluRI(X64Alu.And, 4, Ctx.T1, 4095);
                if (usesSi && usesDi)
                {
                    a.MovRR(4, Ctx.T2, Ctx.T0); a.AluRI(X64Alu.And, 4, Ctx.T2, 4095);
                    a.AluRR(X64Alu.Cmp, 4, Ctx.T1, Ctx.T2); a.CmovRR(4, X64Cc.B, Ctx.T1, Ctx.T2);      // the larger page offset
                }
                a.NegR(4, Ctx.T1); a.AluRI(X64Alu.Add, 4, Ctx.T1, 4096);
                if (lg != 0) a.ShiftRI(X64Sh.Shr, 4, Ctx.T1, lg);
                if (a16)
                {
                    void Room16(int reg)
                    {
                        a.MovzxRR(4, Ctx.T2, 2, Ctx.G(reg)); a.NegR(4, Ctx.T2); a.AluRI(X64Alu.Add, 4, Ctx.T2, 0x10000);
                        if (lg != 0) a.ShiftRI(X64Sh.Shr, 4, Ctx.T2, lg);
                        a.AluRR(X64Alu.Cmp, 4, Ctx.T1, Ctx.T2); a.CmovRR(4, X64Cc.A, Ctx.T1, Ctx.T2);
                    }
                    if (StrMut != "rep-a16") { if (usesSi) Room16(6); if (usesDi) Room16(7); }
                    a.MovzxRR(4, Ctx.T2, 2, X64R.RCX);
                    a.AluRR(X64Alu.Cmp, 4, Ctx.T1, Ctx.T2); a.CmovRR(4, X64Cc.A, Ctx.T1, Ctx.T2);
                }
                else { a.AluRR(X64Alu.Cmp, 4, Ctx.T1, X64R.RCX); a.CmovRR(4, X64Cc.A, Ctx.T1, X64R.RCX); }
                a.AluRI(X64Alu.Cmp, 4, Ctx.T1, 2); a.Jcc(X64Cc.B, single);
                if (write && StrMut != "rep-codemark")
                {   // no compiled code on any line under the k elements (the first element's lines passed c.MemAt already): else element
                    // by element, and the element on the marked line restarts in the interpreter (which stores it and calls CodeWrite)
                    int cl = a.NewLabel(), bad = a.NewLabel(), clean = a.NewLabel();
                    if (kind == SMovs) a.MovMR(8, Spill(0), Ctx.T0);
                    a.MovRR(4, Ctx.T0, Ctx.T3); a.ShiftRI(X64Sh.Shr, 4, Ctx.T0, 6);
                    a.Lea(4, Ctx.T2, new X64M(Ctx.T3, Ctx.T1, n, -1)); a.ShiftRI(X64Sh.Shr, 4, Ctx.T2, 6);
                    a.AluRM(X64Alu.Add, 8, Ctx.T0, St(HotState.OfsCodeMark)); a.AluRM(X64Alu.Add, 8, Ctx.T2, St(HotState.OfsCodeMark));
                    a.Bind(cl);
                    a.AluMI(X64Alu.Cmp, 1, new X64M(Ctx.T0), 0); a.Jcc(X64Cc.NE, bad);
                    a.IncR(8, Ctx.T0); a.AluRR(X64Alu.Cmp, 8, Ctx.T0, Ctx.T2); a.Jcc(X64Cc.BE, cl);
                    if (kind == SMovs) a.MovRM(8, Ctx.T0, Spill(0));
                    a.Jmp(clean);
                    a.Bind(bad);
                    if (kind == SMovs) a.MovRM(8, Ctx.T0, Spill(0));
                    a.Jmp(single);
                    a.Bind(clean);
                }
                Cnt(c, kind, 2);
                // rsi / rdi / rcx are guest ESI / EDI / ECX: saved around the host's string instruction (nothing can leave the block in between)
                void Save(bool si) { if (si) a.MovMR(8, Spill(1), X64R.RSI); if (usesDi) a.MovMR(8, Spill(2), X64R.RDI); a.MovMR(8, Spill(3), X64R.RCX); }
                void Restore(bool si) { if (si) a.MovRM(8, X64R.RSI, Spill(1)); if (usesDi) a.MovRM(8, X64R.RDI, Spill(2)); a.MovRM(8, X64R.RCX, Spill(3)); }
                void HostRep(int prefix, int op8) { if (n == 2) a.Byte(0x66); a.Byte(prefix); a.Byte(n == 1 ? op8 : op8 + 1); }
                // eSI / eDI += k * n, eCX -= k (k in T1; T2 is used)
                void Step(bool si, bool di)
                {
                    a.MovRR(4, Ctx.T2, Ctx.T1); if (lg != 0) a.ShiftRI(X64Sh.Shl, 4, Ctx.T2, lg);
                    if (si) Adv(c, 6, a16, Ctx.T2);
                    if (di) Adv(c, 7, a16, Ctx.T2);
                    a.AluRR(X64Alu.Sub, asz, X64R.RCX, Ctx.T1);
                }
                switch (kind)
                {
                    case SMovs:
                        Cnt(c, kind, 3, Ctx.T1);
                        Save(true);
                        a.Lea(8, X64R.RSI, Ram(Ctx.T0)); a.Lea(8, X64R.RDI, Ram(Ctx.T3)); a.MovRR(4, X64R.RCX, Ctx.T1);
                        if (StrMut == "movs-bulk") a.DecR(4, X64R.RCX);
                        HostRep(0xF3, 0xA4);
                        Restore(true);
                        Step(true, true);
                        a.Jmp(top);
                        break;
                    case SStos:
                        Cnt(c, kind, 3, Ctx.T1);
                        Save(false);
                        a.Lea(8, X64R.RDI, Ram(Ctx.T3)); a.MovRR(4, X64R.RCX, Ctx.T1);
                        HostRep(0xF3, 0xAA);                           // (the value is AL / AX / EAX: guest EAX is rax)
                        Restore(false);
                        Step(false, true);
                        if (StrMut == "stos-di") a.AluRI(X64Alu.Sub, asz, X64R.RDI, n);
                        a.Jmp(top);
                        break;
                    case SLods:
                        Cnt(c, kind, 3, Ctx.T1);
                        // every one of the k elements is readable (the same page): the accumulator ends as the last one
                        a.MovRR(4, Ctx.T2, Ctx.T1); if (lg != 0) a.ShiftRI(X64Sh.Shl, 4, Ctx.T2, lg);
                        if (StrMut != "lods-last") a.AluRI(X64Alu.Sub, 4, Ctx.T2, n);
                        a.AluRR(X64Alu.Add, 8, Ctx.T2, Ctx.T3);
                        a.MovRM(n, X64R.RAX, Ram(Ctx.T2));
                        Step(true, false);
                        a.Jmp(top);
                        break;
                    default:                                           // CMPS / SCAS: the host's own repe / repne over the k elements
                    {
                        bool si = kind == SCmps;
                        Save(si);
                        if (si) a.Lea(8, X64R.RSI, Ram(Ctx.T0));
                        a.Lea(8, X64R.RDI, Ram(Ctx.T3)); a.MovRR(4, X64R.RCX, Ctx.T1);
                        HostRep(((rep == 2) ^ (StrMut == "scas-stop")) ? 0xF2 : 0xF3, si ? 0xA6 : 0xAE);
                        a.AluRR(X64Alu.Sub, 4, Ctx.T1, X64R.RCX);      // the elements compared (1..k); the last pair is just behind rsi / rdi
                        if (si) { if (n == 4) a.MovRM(4, Ctx.T0, new X64M(X64R.RSI, -n)); else a.MovzxRM(4, Ctx.T0, n, new X64M(X64R.RSI, -n)); }
                        int back = StrMut == "cmps-bulk-last" ? 0 : -n;
                        if (n == 4) a.MovRM(4, Ctx.T3, new X64M(X64R.RDI, back)); else a.MovzxRM(4, Ctx.T3, n, new X64M(X64R.RDI, back));
                        Restore(si);
                        Cnt(c, kind, 3, Ctx.T1);
                        Step(si, true);
                        if (!si) c.LoadG(bits, Ctx.T0, 0);
                        Rec(c, bits, Ctx.T0, Ctx.T3, Ctx.T1);
                        a.AluRR(X64Alu.Cmp, 4, Ctx.T0, Ctx.T3);        // (zero-extended elements: equal or not)
                        a.Jcc(rep == 2 ? X64Cc.E : X64Cc.NE, done);    // REPNE stops at a match, REPE at a difference
                        a.Jmp(top);
                        break;
                    }
                }
            }
            // one element, either direction (the interpreter's element loop)
            a.Bind(single);
            Cnt(c, kind, 4);
            switch (kind)
            {
                case SMovs:
                    a.MovRM(n, Ctx.T1, Ram(Ctx.T0)); a.MovMR(n, Ram(Ctx.T3), Ctx.T1);
                    Dir(c, Ctx.T0, Ctx.T1, n);
                    Adv(c, 6, a16, Ctx.T0); Adv(c, 7, a16, Ctx.T0);
                    a.DecR(asz, X64R.RCX);
                    a.Jmp(top);
                    break;
                case SStos:
                    a.MovMR(n, Ram(Ctx.T3), X64R.RAX);
                    Dir(c, Ctx.T0, Ctx.T1, n);
                    Adv(c, 7, a16, Ctx.T0);
                    a.DecR(asz, X64R.RCX);
                    a.Jmp(top);
                    break;
                case SLods:
                    a.MovRM(n, X64R.RAX, Ram(Ctx.T3));
                    Dir(c, Ctx.T0, Ctx.T1, n);
                    Adv(c, 6, a16, Ctx.T0);
                    a.DecR(asz, X64R.RCX);
                    a.Jmp(top);
                    break;
                default:
                    LoadZx(c, Ctx.T1, Ctx.T3, n);
                    if (kind == SCmps) LoadZx(c, Ctx.T0, Ctx.T0, n); else c.LoadG(bits, Ctx.T0, 0);
                    Dir(c, Ctx.T2, Ctx.T3, n);
                    if (kind == SCmps) Adv(c, 6, a16, Ctx.T2);
                    Adv(c, 7, a16, Ctx.T2);
                    a.DecR(asz, X64R.RCX);
                    Rec(c, bits, Ctx.T0, Ctx.T1, Ctx.T3);
                    a.AluRR(X64Alu.Cmp, 4, Ctx.T0, Ctx.T1);
                    a.Jcc(rep == 2 ? X64Cc.E : X64Cc.NE, done);
                    a.Jmp(top);
                    break;
            }
            a.Bind(done);
            Cnt(c, kind, 1);
            if (cmp) c.FlagsTouched();                                 // (eCX = 0 at the start leaves the record as it was: nothing is known after a REP compare)
            Interlocked.Increment(ref StrSites[kind, 1]);
            return true;
        }

        /// <summary>The IL's DK_REPSTR case: JPrep, the interpreter's own REP loop (it charges the iterations to the clock), a fault ends
        /// the block, and a MOVS / STOS that wrote this block's code leaves after the instruction.</summary>
        private static int HRep(I386 cpu, BlockInfo b, int k, ref long cyc)
        {
            var e = b.Ins(k);
            int kind = e.Op switch { 0xa4 or 0xa5 => SMovs, 0xa6 or 0xa7 => SCmps, 0xaa or 0xab => SStos, 0xac or 0xad => SLods, _ => SScas };
            StrHelperCalls[kind]++;
            cpu.JPrep(b.Ip(cpu, k), b.NextIp(cpu, k), b.Pa(k) + e.Len, e.O16, e.A16, e.SegRaw, e.Mod, e.Reg, e.Rm, 0);
            bool ok = cpu.JRepStr(e.Op, e.Bits, e.Reg, cyc);
            cyc = cpu.Cycle;                                           // (with the iterations past the first, also after a fault: as the IL)
            if (!ok) { StrHelperFails[kind]++; return HFail; }
            if (kind is SMovs or SStos && !b.CodeSame(cpu)) { StrHelperLeaves[kind]++; return HLeave; }
            return HOk;
        }
    }
}
