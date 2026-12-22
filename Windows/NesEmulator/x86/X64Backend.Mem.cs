// x64 megasprint: lane MEM's file (first version by lane core, 2026-12-21). Owner from now on: lane Mem (nobody else edits it).
//
// Two things live here:
//   A. THE SHARED LOAD / STORE SERVICES every lane uses (Ctx.Ea / Ctx.MemOperand / Ctx.MemAt). Their SIGNATURES and their documented
//      register use are part of the core contract (X64Backend.Core.cs, contract 4): improve the bodies freely, change a signature only
//      through lane core.
//   B. Lane Mem's own forms: PUSH / POP / LEAVE / the stack forms (DK_STKOP) / MOV Sreg (DK_MOVSR, DK_SRMOV).
//
// What the first version of the services does (correct and simple; every "not yet" below is a counted interpreter step, never a guess):
//   - paging ON only (JitRegion.Pg) and only with the default TLB switches (X86_M8RAM and X86_M8SPL on, X86_TLBHASH off). Paging off,
//     or another TLB mode: false / X64Why.MemShape (the instruction is interpreted).
//   - the segment must be specialised in this region (JitRegion.Spec has its base / span / lo as constants; the dispatcher checks they
//     still hold before every entry). Not specialised: false / MemShape.
//   - limit: a flat segment (lo 0, span 4 GB, base on a page boundary) needs no test: an access past it also splits the last page, which
//     the tag test refuses. Win98's expand-down flat segments (base 0, valid from lo &lt;= 64 KB to the top, X86_M7LO) use the second tag set
//     (pages at 64 KB and up only). Any other specialised segment gets the IL's explicit test `(ea - lo) &gt; span - (bytes - 1)`.
//   - the TLB test is the IL emitter's (I386.Jit.cs Xlat, the M8RAM + M8SPL form): tag[slot of the first byte's page] == page of the LAST
//     byte. A hit means: translation allowed at this CPL (a write: the dirty bit is already set), no page split, plain RAM. So a hit has
//     no side effect and the bytes are at Mem[_tlbXaddr[slot] ^ la].
//   - a write also tests the code marks of the first and last byte's 64-byte lines (CodeWr): a marked line -> restart, the interpreter
//     does the store and CodeWrite. A native store therefore never changes compiled code.
//   Every failure jumps to c.Restart (MemSlow / CodeLine): the interpreter runs the instruction, raises its faults, walks the page tables.
//
// TO DO for lane Mem (in rough order of value): the paging-off path (a RAM range test, as the IL's IfRam); non-specialised segments
// (the _js* memo values would have to be in the X-record); keeping XTlbX in a register or folding the xaddr into the tag line; a
// native slow path for a tag miss with the page in the TLB; PUSH / POP / LEAVE / PUSHA forms; 16-bit stacks (SpMask FFFF).

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    private sealed unsafe partial class X64Backend
    {
        /// <summary>The native memory test needs the default TLB switches (see the file header).</summary>
        internal static readonly bool MemNativeOk = M8Ram && M8Spl;

        internal sealed partial class Ctx
        {
            /// <summary>dst = the effective address of this instruction's ModRM memory operand (the IL's `ea`): Disp + base + (index &lt;&lt; scale),
            /// 32-bit wrap, 16-bit addressing masked to FFFF; + `add` (a constant folded in, 32-bit addressing only). Changes the host flags
            /// only in the index-without-base form. dst: a temporary (T3 for MemAt).</summary>
            public void Ea(X64R dst, uint add = 0)
            {
                var e = E;
                int disp = unchecked((int)(e.Disp + (e.A16 ? 0 : add)));
                bool b = e.Base < 8, x = e.Index < 8;
                if (b && x) A.Lea(4, dst, new X64M(G(e.Base), G(e.Index), 1 << e.Scale, disp));
                else if (b) A.Lea(4, dst, new X64M(G(e.Base), disp));
                else if (x && e.Scale == 0) A.Lea(4, dst, new X64M(G(e.Index), disp));
                else if (x) { A.MovRR(4, dst, G(e.Index)); A.ShiftRI(X64Sh.Shl, 4, dst, e.Scale); if (disp != 0) A.AluRI(X64Alu.Add, 4, dst, disp); }
                else A.MovRI(4, dst, (uint)disp);
                if (e.A16) { A.MovzxRR(4, dst, 2, dst); if (add != 0) A.AluRI(X64Alu.Add, 4, dst, unchecked((int)add)); }
            }

            /// <summary>
            /// This instruction's ModRM memory operand of `bytes` (1, 2, 4, 8), for reading or (write = true) reading and writing.
            /// True: the guards are emitted (failure -> c.Restart) and <paramref name="m"/> = [RAM + T3] is the operand; T3 = its physical
            /// address until the handler ends. False: `return c.Interp(c.MemWhy)`. Clobbers T1, T2, T3 and the host flags; T0 and every
            /// guest register are untouched. Call it before the instruction's first guest-visible write.
            /// </summary>
            public bool MemOperand(int bytes, bool write, out X64M m)
            {
                m = default;
                if (!Mem) throw new InvalidOperationException("x64: MemOperand on an instruction without a memory operand");
                if (!MemCan(E.Seg)) return false;
                Ea(T3);
                return MemAt(T3, E.Seg, bytes, write, out m);
            }

            /// <summary>Can [seg : ...] be a native operand in this region at all? (compile time; sets MemWhy)</summary>
            public bool MemCan(int seg)
            {
                MemWhy = X64Why.MemShape;
                var sp = R.Spec;
                return R.Pg && MemNativeOk && (uint)seg < 6 && sp != null && (sp.Mask >> seg & 1) != 0;
            }

            /// <summary>
            /// [seg : ea] for an offset that is already in `ea` (which must be T3; it becomes the physical address). Otherwise as MemOperand.
            /// For the stack: ea = (ESP + n) &amp; SpMask (the mask is Spec.Spm; with FFFFFFFF no masking is needed).
            /// </summary>
            public bool MemAt(X64R ea, int seg, int bytes, bool write, out X64M m)
            {
                m = default;
                if (ea != T3) throw new ArgumentException("x64: MemAt's offset register is T3");
                if (bytes is not (1 or 2 or 4 or 8)) throw new ArgumentException("x64: MemAt bytes");
                if (!MemCan(seg)) return false;
                var sp = R.Spec!;
                uint bs = sp.Base[seg], span = sp.Span[seg], lo = sp.Lo[seg];
                bool flat = lo == 0 && span == 0xffffffffu && (bs & 0xfff) == 0;
                bool hi = M7Lo && !M7LoMut && bs == 0 && lo != 0 && lo <= LoPages << 12 && lo + span == 0xffffffffu;
                if (!flat && !hi)
                {   // the interpreter's limit test (LimitOk), as the IL's LimitCheckNow: (ea - lo) > span - (bytes - 1) -> the interpreter raises it
                    A.MovRR(4, T2, ea);
                    if (lo != 0) A.AluRI(X64Alu.Sub, 4, T2, unchecked((int)lo));
                    A.AluRI(X64Alu.Cmp, 4, T2, unchecked((int)(span - (uint)(bytes - 1))));
                    GuardJcc(X64Cc.A, X64Why.MemSlow);
                }
                if (bs != 0) A.AluRI(X64Alu.Add, 4, ea, unchecked((int)bs));                       // la
                int tagDisp = ((write ? 1 : 0) + (hi ? 4 : 0)) * TlbSize * 4;                         // [(user * 2 + write) * TlbSize + slot]; + 4 * TlbSize: 64 KB and up
                A.MovRR(4, T2, ea); A.ShiftRI(X64Sh.Shr, 4, T2, 12);                                  // the first byte's page
                if (bytes > 1) { A.Lea(4, T1, new X64M(ea, bytes - 1)); A.ShiftRI(X64Sh.Shr, 4, T1, 12); }   // the last byte's page (32-bit wrap)
                else A.MovRR(4, T1, T2);
                A.AluRI(X64Alu.And, 4, T2, TlbSize - 1);                                              // the slot
                A.AluRM(X64Alu.Cmp, 4, T1, new X64M(X64Map.Tlb, T2, 4, tagDisp));
                GuardJcc(X64Cc.NE, X64Why.MemSlow);
                A.MovRM(8, T1, St(XTlbX));
                A.AluRM(X64Alu.Xor, 4, ea, new X64M(T1, T2, 4));                                      // the physical address (upper half 0)
                if (write)
                {   // no compiled code on the lines the store touches (CodeWr): else the interpreter does it, with CodeWrite
                    A.MovRM(8, T1, St(HotState.OfsCodeMark));
                    A.MovRR(4, T2, ea); A.ShiftRI(X64Sh.Shr, 4, T2, 6);
                    A.AluMI(X64Alu.Cmp, 1, new X64M(T1, T2, 1), 0);
                    GuardJcc(X64Cc.NE, X64Why.CodeLine);
                    if (bytes > 1)
                    {
                        A.Lea(4, T2, new X64M(ea, bytes - 1)); A.ShiftRI(X64Sh.Shr, 4, T2, 6);
                        A.AluMI(X64Alu.Cmp, 1, new X64M(T1, T2, 1), 0);
                        GuardJcc(X64Cc.NE, X64Why.CodeLine);
                    }
                }
                m = new X64M(X64Map.Mem, ea, 1);
                return true;
            }
        }

        // ------------------------------------------------------------------------------------------------ lane Mem's own forms
        // Kinds: DK_PUSH (16), DK_POP (17), DK_LEAVE (28), DK_STKOP (37), DK_MOVSR (30), DK_SRMOV (31).
        // Reference: Push / PopReg / SetSp in I386.Exec.cs; the IL forms in I386.Jit.cs (case DK_PUSH ...).
        partial void RegisterMem()
        {
            Register(DK_PUSH, EmitPush);
        }

        /// <summary>
        /// WORKED EXAMPLE: PUSH r32 / PUSH imm (Op 8) on a 32-bit stack. The interpreter's Push(32, v): la = SS : (ESP - 4) &amp; SpMask;
        /// translate for writing (a fault changes nothing); ESP -= 4; store. Native: the guards (MemAt) come first, then the store, then
        /// ESP, which is the same result because nothing can fail after the guards. Everything else (16-bit operand, a 16-bit stack,
        /// SS not specialised) is interpreted.
        /// </summary>
        private static bool EmitPush(Ctx c)
        {
            var e = c.E; var a = c.A;
            if (e.O16 || c.Spec == null || c.Spec.Spm != 0xffffffffu) return c.Interp();
            a.Lea(4, Ctx.T3, new X64M(X64Map.Esp, -4));
            if (!c.MemAt(Ctx.T3, SEG_SS, 4, true, out var m)) return c.Interp(c.MemWhy);
            if (e.Op == 8) a.MovMI(4, m, unchecked((int)e.Imm)); else a.MovMR(4, m, Ctx.G(e.Op));   // (PUSH ESP stores the old ESP: r15 is not changed yet)
            a.Lea(4, X64Map.Esp, new X64M(X64Map.Esp, -4));
            return true;
        }
    }
}
