using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NesEmulator.X86;

namespace BrokenNes.Workshop.X86;

/// <summary>
/// <c>--x86tierdir [--mode nojit|cold|hot] [--only NAME] [--notier] [--list]</c>: REV-COLD200, the reviewer's DIRECTED programs for lane
/// COLD200's dense tier (X86_TIER=1). Each program is hand-assembled 32-bit protected-mode code (paging on, CR0.WP on) aimed at one trap:
/// PTE dirty bit, write-protected and supervisor pages (ring 0 and ring 3), self-modifying code, segment changes and limits, the CS limit,
/// a remapped code page, accessed bits, the untagged table (addresses with the same low bits), the CMP / TEST + Jcc fold in every form the
/// tier has, a spin ended by an interrupt, stack faults and page-split stack accesses.
/// Two CPUs run each program in this process: A = the interpreter arm (SetArm("interp"): the tier is OFF for it), B = this process's
/// default core with X86_TIER=1. They run in the same batches (eight batch sizes, so a step budget ends at every place) with interrupts
/// raised at the same batch starts; after EVERY batch the architectural fields (registers, flags, segments, control registers, the clock)
/// and ALL of RAM are compared. A's end is also compared with the end the program was written for.
/// Modes: nojit = X86_NOJIT=1 (the tier runs whole stretches), cold = the JIT on and never hot (the block lookups shape the runs),
/// hot = JITHOT 4, synchronous (regions compile; the tier runs beside compiled code; X86_BACKEND from the caller).
/// Exit 0 = every program equal and ended as written, 1 = a difference, 3 = a program did not end as written (the test is wrong).
/// </summary>
internal static class X86TierDirCli
{
    private const int MemSize = 0x400000;
    private const uint Gdt = 0x1000, Idt = 0x2000, Stubs = 0x3000, Sys = 0x7000, Cnt = 0x7100, Vars = 0x7200, Tss = 0x7400, Pd = 0x10000, Pt = 0x11000,
        Stack0 = 0x7F000, Stack3 = 0x7B000, Code = 0x100000, Body = 0x101000, Data = 0x200000;
    private static uint Pte(uint lin) => Pt + (lin >> 12) * 4;

    private sealed class Bus : IX86Bus
    {
        public byte In8(int port) => 0xff; public void Out8(int port, byte v) { }
        public ushort In16(int port) => 0xffff; public void Out16(int port, ushort v) { }
        public uint In32(int port) => 0xffffffff; public void Out32(int port, uint v) { }
        public bool MapsIoMem => false;
        public byte MemRead8(uint a) => 0xff; public void MemWrite8(uint a, byte v) { }
        public ushort MemRead16(uint a) => 0xffff; public void MemWrite16(uint a, ushort v) { }
        public uint MemRead32(uint a) => 0xffffffff; public void MemWrite32(uint a, uint v) { }
        public int AckIrq() => 0x20;
    }

    private sealed class A
    {
        public readonly List<byte> B = new(); public readonly uint Org; public readonly Dictionary<string, uint> L = new();
        private readonly List<(int at, string l, int kind)> _fix = new();
        public A(uint org) { Org = org; }
        public uint Here => Org + (uint)B.Count;
        public A Db(params int[] b) { foreach (int x in b) B.Add((byte)x); return this; }
        public A D32(uint v) => Db((int)v, (int)(v >> 8), (int)(v >> 16), (int)(v >> 24));
        public A D16(uint v) => Db((int)v, (int)(v >> 8));
        public A Lbl(string n) { L[n] = Here; return this; }
        public A Rel8(string n) { _fix.Add((B.Count, n, 0)); return Db(0); }
        public A Rel32(string n) { _fix.Add((B.Count, n, 1)); return D32(0); }
        public A Abs32(string n) { _fix.Add((B.Count, n, 2)); return D32(0); }
        public A Off32(string n) { _fix.Add((B.Count, n, 3)); return D32(0); }   // (an offset in the code segment based at Code)
        public A MovRI(int r, uint imm) => Db(0xB8 | r).D32(imm);
        public A MovRAbs(int r, uint abs) => Db(0x8B, r << 3 | 5).D32(abs);
        public A MovAbsR(uint abs, int r) => Db(0x89, r << 3 | 5).D32(abs);
        public A MovAbsI(uint abs, uint imm) => Db(0xC7, 0x05).D32(abs).D32(imm);
        public A AndAbsI8(uint abs, int imm8) => Db(0x83, 0x25).D32(abs).Db(imm8);
        public A AddRR(int dst, int src) => Db(0x01, 0xC0 | src << 3 | dst);
        public A Loop(int n, string top) { MovAbsI(Vars, (uint)n); return Lbl(top); }
        public A EndLoop(string top) => Db(0xFF, 0x0D).D32(Vars).Db(0x0F, 0x85).Rel32(top);
        public A Flush() => Db(0x0F, 0x20, 0xD8, 0x0F, 0x22, 0xD8);                       // mov eax, cr3; mov cr3, eax
        public A CallAbs(uint target) { uint rel = target - (Here + 5); return Db(0xE8).D32(rel); }
        public A Hlt(string n = "end") { Lbl(n); return Db(0xF4, 0xEB, 0xFD); }
        /// <summary>iretd to ring 3 (CS 1B, SS 23, ESP Stack3, IF on, IOPL 0), then DS = ES = 23.</summary>
        public A ToRing3(string l)
        {
            Db(0x6A, 0x23).Db(0x68).D32(Stack3).Db(0x68).D32(0x202).Db(0x6A, 0x1B).Db(0x68).Abs32(l).Db(0xCF);
            Lbl(l); return MovRI(0, 0x23).Db(0x8E, 0xD8, 0x8E, 0xC0);
        }
        public void Emit(byte[] m)
        {
            foreach (var (at, l, kind) in _fix)
            {
                if (!L.TryGetValue(l, out uint to)) throw new InvalidOperationException("label " + l);
                if (kind == 0) { int d = (int)(to - (Org + (uint)at + 1)); if (d is < -128 or > 127) throw new InvalidOperationException("rel8 " + l); B[at] = (byte)d; }
                else { uint v = kind == 1 ? to - (Org + (uint)at + 4) : kind == 3 ? to - Code : to; for (int i = 0; i < 4; i++) B[at + i] = (byte)(v >> (8 * i)); }
            }
            B.CopyTo(m, (int)Org);
        }
    }

    private sealed record Test(string Name, string Expect, string What, Action<A, List<A>, List<Action<byte[], A>>> Build);

    private static void P32(byte[] m, uint a, uint v) { m[a] = (byte)v; m[a + 1] = (byte)(v >> 8); m[a + 2] = (byte)(v >> 16); m[a + 3] = (byte)(v >> 24); }
    private static void Put(byte[] m, uint a, params int[] b) { for (int i = 0; i < b.Length; i++) m[a + i] = (byte)b[i]; }

    private static (byte[] img, A body) Image(Test t)
    {
        var m = new byte[MemSize];
        var rng = new Random(12345); var buf = new byte[0x10000]; rng.NextBytes(buf); Array.Copy(buf, 0, m, Data, buf.Length);
        rng.NextBytes(buf); Array.Copy(buf, 0, m, 0x100, 0x200);   // (low memory that a flat ES reads in seg_swap)
        Put(m, Gdt + 0x08, 0xFF, 0xFF, 0, 0, 0, 0x9B, 0xCF, 0);     // flat code, ring 0
        Put(m, Gdt + 0x10, 0xFF, 0xFF, 0, 0, 0, 0x93, 0xCF, 0);     // flat data, ring 0
        Put(m, Gdt + 0x18, 0xFF, 0xFF, 0, 0, 0, 0xFB, 0xCF, 0);     // flat code, ring 3
        Put(m, Gdt + 0x20, 0xFF, 0xFF, 0, 0, 0, 0xF3, 0xCF, 0);     // flat data, ring 3
        Put(m, Gdt + 0x28, 0x67, 0, (int)(Tss & 0xff), (int)(Tss >> 8), 0, 0x89, 0, 0);   // TSS
        Put(m, Gdt + 0x30, 0xFF, 0x07, 0, 0, 0x20, 0x93, 0x40, 0);  // data, base Data, limit 7FF (bytes: inside a page, so an access over it is not also a page split)
        Put(m, Gdt + 0x38, 0xFF, 0xFF, 0, 0, 0x20, 0x93, 0xCF, 0);  // data, base Data, 4 GB
        Put(m, Gdt + 0x40, 0xFF, 0xFF, 0, 0, 0x10, 0x9B, 0x40, 0);  // code, ring 0, BASE Code, byte limit (set by the CS-limit tests)
        Put(m, Gdt + 0x48, 0xFF, 0xF7, 0, 0, 0, 0x97, 0x46, 0);     // expand-down data, limit 6F7FF, B = 1: valid from 6F800
        Put(m, Gdt + 0x50, 0xFF, 0xFF, 0, 0, 0, 0x92, 0xCF, 0);     // flat data, accessed bit clear
        Put(m, Gdt + 0x58, 0xFF, 0xFF, 0, 0, 0, 0x91, 0xCF, 0);     // flat data, read only
        for (uint n = 0; n < 256; n++)
        {
            uint stub = Stubs + n * 8, gate = Idt + n * 8;
            Put(m, gate, (int)(stub & 0xff), (int)(stub >> 8), 0x08, 0, 0, 0x8E, 0, 0);
            if (n is >= 0x20 and <= 0x27) { Put(m, stub, 0x36, 0xFF, 0x05); P32(m, stub + 3, Cnt + (n & 7) * 4); m[stub + 7] = 0xCF; }   // inc dword ss:[Cnt + ..]; iretd (SS: an interrupt taken at ring 3 right after the IRETD finds DS null)
            else Put(m, stub, 0xF4, 0xEB, 0xFD);
        }
        P32(m, Sys, 0x5f | Gdt << 16); P32(m, Sys + 4, Gdt >> 16); P32(m, Sys + 8, 0x7ff | Idt << 16); P32(m, Sys + 12, Idt >> 16);
        P32(m, Tss + 4, Stack0); P32(m, Tss + 8, 0x10);
        P32(m, Pd, Pt | 7);
        for (uint i = 0; i < 1024; i++) P32(m, Pt + i * 4, i << 12 | 7);
        var x = new A(Code);
        x.Db(0x0F, 0x01, 0x15).D32(Sys).Db(0x0F, 0x01, 0x1D).D32(Sys + 8);
        x.MovRI(0, Pd).Db(0x0F, 0x22, 0xD8, 0x0F, 0x20, 0xC0, 0x0D).D32(0x80010000).Db(0x0F, 0x22, 0xC0, 0xEB, 0x00);
        x.MovRI(0, 0x10).Db(0x8E, 0xD8, 0x8E, 0xC0, 0x8E, 0xD0, 0x8E, 0xE0, 0x8E, 0xE8).Db(0xBC).D32(Stack0);
        x.MovRI(0, 0x28).Db(0x0F, 0x00, 0xD8);
        x.Db(0xEA).D32(x.Here + 6).Db(0x08, 0x00);
        x.Db(0x68).D32(0x202).Db(0x9D);
        x.MovRI(0, 0x1234).MovRI(1, 0x77).MovRI(2, 0x9000).MovRI(3, 0x55aa).Db(0xBE).D32(0x1000).Db(0xBF).D32(0x2000);
        x.Db(0xE9).D32(Body - (x.Here + 4));
        x.Emit(m);
        var body = new A(Body); var secs = new List<A>(); var post = new List<Action<byte[], A>>();
        t.Build(body, secs, post);
        body.Emit(m); foreach (var s in secs) s.Emit(m);
        foreach (var f in post) f(m, body);
        return (m, body);
    }

    // ---------------- the programs ----------------

    private static IEnumerable<Test> Tests()
    {
        yield return new("dirty", "done", "PTE dirty bit cleared by the guest without a flush, then a store through the write tag (every store form of the tier)", (a, s, p) =>
        {
            uint pd = Pte(Data + 0x1000), ps = Pte(Stack0 - 4);
            void Acc(uint pte, int acc) { a.MovRAbs(1, pte).AddRR(acc, 1); }
            a.Loop(12, "top");
            a.MovRAbs(0, Data + 0x100).MovAbsR(Data + 0x1004, 0);
            a.AndAbsI8(pd, 0xBF).MovAbsR(Data + 0x1008, 3); Acc(pd, 6);                       // mov [m], ebx
            a.Db(0x50, 0x5A);
            a.AndAbsI8(ps, 0xBF).Db(0x53); Acc(ps, 7); a.Db(0x5B, 0x43);                      // push ebx
            a.AndAbsI8(pd, 0xBF).Db(0x88, 0x1D).D32(Data + 0x1010); Acc(pd, 6);              // mov [m], bl
            a.AndAbsI8(pd, 0xBF).Db(0x66, 0x89, 0x1D).D32(Data + 0x1014); Acc(pd, 6);        // mov [m], bx
            a.AndAbsI8(pd, 0xBF).Db(0x01, 0x1D).D32(Data + 0x1018); Acc(pd, 6);              // add [m], ebx
            a.AndAbsI8(pd, 0xBF).Db(0xFF, 0x05).D32(Data + 0x101C); Acc(pd, 6);              // inc dword [m]
            a.AndAbsI8(pd, 0xBF).Db(0x0F, 0x94, 0x05).D32(Data + 0x1020); Acc(pd, 6);        // sete [m]
            a.AndAbsI8(pd, 0xBF).Db(0x00, 0x1D).D32(Data + 0x1024); Acc(pd, 6);              // add [m], bl
            a.AndAbsI8(pd, 0xBF).Db(0x66, 0x01, 0x1D).D32(Data + 0x1028); Acc(pd, 6);        // add [m], bx
            a.AndAbsI8(pd, 0xBF).Db(0xC6, 0x05).D32(Data + 0x102C).Db(0x5A); Acc(pd, 6);     // mov byte [m], 5A
            a.AndAbsI8(pd, 0xBF).Db(0x83, 0x05).D32(Data + 0x1030).Db(0x03); Acc(pd, 6);     // add dword [m], 3
            a.AndAbsI8(pd, 0xBF).Db(0xA3).D32(Data + 0x1034); Acc(pd, 6);                    // mov [moffs], eax
            a.AndAbsI8(ps, 0xBF).Db(0xE8).Rel32("f"); Acc(ps, 7);                             // call (pushes)
            a.AndAbsI8(ps, 0xBF).Db(0x6A, 0x11); Acc(ps, 7); a.Db(0x58);                      // push imm8; pop eax
            a.AndAbsI8(ps, 0xBF).Db(0xFF, 0x35).D32(Data + 0x100); Acc(ps, 7); a.Db(0x58);    // push dword [m]
            a.EndLoop("top").Hlt();
            a.Lbl("f").Db(0x46, 0xC3);
        });
        foreach (var (nm, wr) in new (string, int[])[] { ("mov32", new[] { 0x89, 0x1D }), ("mov8", new[] { 0x88, 0x1D }), ("mov16", new[] { 0x66, 0x89, 0x1D }), ("add32", new[] { 0x01, 0x1D }), ("inc32", new[] { 0xFF, 0x05 }), ("sete", new[] { 0x0F, 0x94, 0x05 }), ("moffs", new[] { 0xA3 }) })
        {
            yield return new("wp0_" + nm, "fault14", "ring 0, CR0.WP: reads of a read-only page (a read tag exists), then a store to it must fault", (a, s, p) =>
            {
                a.AndAbsI8(Pte(Data + 0x3000), 0xFD).Flush();
                a.Loop(5, "top").MovRAbs(0, Data + 0x3000).AddRR(3, 0).MovRAbs(1, Data + 0x3004).EndLoop("top");
                a.Db(wr).D32(Data + 0x3008);
                a.Hlt();
            });
            yield return new("wp3_" + nm, "fault14", "ring 3: reads of a read-only user page, then a store to it must fault", (a, s, p) =>
            {
                a.AndAbsI8(Pte(Data + 0x3000), 0xFD).Flush().ToRing3("r3");
                a.Loop(5, "top").MovRAbs(0, Data + 0x3000).AddRR(3, 0).MovRAbs(1, Data + 0x3004).EndLoop("top");
                a.Db(wr).D32(Data + 0x3008);
                a.Hlt();
            });
        }
        yield return new("sup3_rd", "fault14", "a supervisor page read at ring 0 (supervisor tags exist), then read at ring 3: must fault", (a, s, p) =>
        {
            a.AndAbsI8(Pte(Data + 0x5000), 0xFB).Flush();
            a.Loop(5, "t0").MovRAbs(0, Data + 0x5000).AddRR(3, 0).MovAbsR(Data + 0x5010, 3).EndLoop("t0");
            a.ToRing3("r3");
            a.Loop(5, "t3").MovRAbs(0, Data + 0x2000).AddRR(3, 0).MovAbsR(Data + 0x2010, 3).EndLoop("t3");
            a.MovRAbs(0, Data + 0x5000);
            a.Hlt();
        });
        yield return new("sup3_wr", "fault14", "the same with a store at ring 3", (a, s, p) =>
        {
            a.AndAbsI8(Pte(Data + 0x5000), 0xFB).Flush();
            a.Loop(5, "t0").MovRAbs(0, Data + 0x5000).AddRR(3, 0).MovAbsR(Data + 0x5010, 3).EndLoop("t0");
            a.ToRing3("r3");
            a.Loop(5, "t3").MovRAbs(0, Data + 0x2000).AddRR(3, 0).MovAbsR(Data + 0x2010, 3).EndLoop("t3");
            a.MovAbsR(Data + 0x5010, 3);
            a.Hlt();
        });
        yield return new("r3_ok", "fault13", "ring 3 loads, stores and stack work on user pages (ends with HLT at ring 3: #GP)", (a, s, p) =>
        {
            a.Loop(4, "t0").MovRAbs(0, Data + 0x2000).MovAbsR(Data + 0x2010, 3).EndLoop("t0");
            a.ToRing3("r3");
            a.Loop(9, "t3").MovRAbs(0, Data + 0x2000).AddRR(3, 0).MovAbsR(Data + 0x2010, 3).Db(0x50, 0x53, 0x59, 0x5A).Db(0xE8).Rel32("f").EndLoop("t3");
            a.Hlt();
            a.Lbl("f").Db(0x55, 0x89, 0xE5, 0x8B, 0x45, 0x04, 0x01, 0xC6, 0xC9, 0xC3);   // push ebp; mov ebp, esp; mov eax, [ebp+4]; add esi, eax; leave; ret
        });
        yield return new("st_unmap", "fault14", "ring 3: pushes run down into a page that is not present", (a, s, p) =>
        {
            a.MovAbsI(Pte(0x79000), 0).Flush().ToRing3("r3");
            a.Db(0xBC).D32(0x7A008).Db(0x50, 0x53, 0x51, 0x52);
            a.Hlt();
        });
        yield return new("st_ro_push", "fault14", "ring 3: pops from a read-only stack page, then a push to it", (a, s, p) =>
        {
            a.AndAbsI8(Pte(0x79000), 0xFD).Flush().ToRing3("r3");
            a.Db(0xBC).D32(0x79800).Db(0x58, 0x5B, 0x59, 0x52);
            a.Hlt();
        });
        yield return new("st_ro_call", "fault14", "ring 3: pops from a read-only stack page, then a CALL", (a, s, p) =>
        {
            a.AndAbsI8(Pte(0x79000), 0xFD).Flush().ToRing3("r3");
            a.Db(0xBC).D32(0x79800).Db(0x58, 0x5B, 0x59).Db(0xE8).Rel32("f");
            a.Hlt();
            a.Lbl("f").Db(0xC3);
        });
        yield return new("st_ro_callm", "fault14", "ring 3: pops from a read-only stack page, then CALL [m] and PUSH [m]", (a, s, p) =>
        {
            a.MovAbsI(Data + 0x2100, 0).AndAbsI8(Pte(0x79000), 0xFD).Flush().ToRing3("r3");
            a.Db(0xBC).D32(0x79800).Db(0x58, 0x5B, 0x59).Db(0xFF, 0x15).D32(Data + 0x2100);
            a.Hlt();
        });
        yield return new("st_split", "fault13", "ring 3: pushes, pops, CALL and RET whose stack slot lies over a page end", (a, s, p) =>
        {
            a.ToRing3("r3");
            a.Db(0xBC).D32(0x7A002);
            a.Loop(6, "top").Db(0x50, 0x53).Db(0xE8).Rel32("f").Db(0x59, 0x5A).AddRR(6, 1).Db(0x40).EndLoop("top");
            a.Hlt();
            a.Lbl("f").Db(0x47, 0xC3);
        });
        yield return new("split", "done", "loads and stores over a page end whose two pages are NOT neighbours in RAM (each page has its tags already)", (a, s, p) =>
        {
            const uint V = 0x300000;
            a.MovAbsI(Pte(V), 0x180000 | 7).MovAbsI(Pte(V + 0x1000), 0x1C0000 | 7).Flush();
            a.Loop(9, "top");
            a.MovAbsR(V + 0x10, 3).MovAbsR(V + 0x1010, 3).MovRAbs(0, V + 0x14).MovRAbs(0, V + 0x1014);
            a.MovAbsR(V + 0xFFE, 3).MovRAbs(0, V + 0xFFD).AddRR(6, 0);                        // mov [split], ebx; mov eax, [split]
            a.Db(0x66, 0x89, 0x1D).D32(V + 0xFFF).Db(0x66, 0x8B, 0x0D).D32(V + 0xFFF).AddRR(7, 1);   // 16-bit over the end
            a.Db(0x01, 0x1D).D32(V + 0xFFD).Db(0x3B, 0x1D).D32(V + 0xFFE).Db(0x0F, 0xB7, 0x05).D32(V + 0xFFF).AddRR(6, 0);   // add [split], ebx; cmp ebx, [split]; movzx eax, word [split]
            a.Db(0xFF, 0x05).D32(V + 0xFFD).Db(0xFF, 0x35).D32(V + 0xFFE).Db(0x58).AddRR(7, 0);   // inc dword [split]; push dword [split]; pop eax
            a.Db(0x43).EndLoop("top").Hlt();
            p.Add((m, b) => { for (uint i = 0; i < 0x20; i++) { m[0x180FF0 + i] = (byte)(0x11 * i); m[0x1C0000 + i] = (byte)(0xC0 + i); m[0x181000 + i] = (byte)(0x55 + i); } });
        });
        yield return new("smc", "done", "self-modifying code: an immediate two instructions ahead, the very next instruction, and five bytes that change the instruction lengths", (a, s, p) =>
        {
            a.Loop(9, "top");
            a.Db(0xA1).D32(Vars).Db(0xA3).Abs32("p1i").Db(0x90);
            a.Lbl("p1").Db(0xBB); a.Lbl("p1i").D32(0x11111111);
            a.AddRR(6, 3);
            a.Db(0x8A, 0x0D).D32(Vars).Db(0x80, 0xE1, 0x08).Db(0x80, 0xC9, 0x42).Db(0x88, 0x0D).Abs32("p2");
            a.Lbl("p2").Db(0x42);
            a.AddRR(7, 2);
            a.Db(0xF6, 0x05).D32(Vars).Db(0x01).Db(0x74).Rel8("la");
            a.Db(0xC7, 0x05).Abs32("p3").D32(0x90904040).Db(0xC6, 0x05).Abs32("p3b").Db(0x90).Db(0xEB).Rel8("lb");
            a.Lbl("la").Db(0xC7, 0x05).Abs32("p3").D32(0x345678B8).Db(0xC6, 0x05).Abs32("p3b").Db(0x12);
            a.Lbl("lb");
            a.Lbl("p3").Db(0xB8, 0x78, 0x56, 0x34); a.Lbl("p3b").Db(0x12);
            a.AddRR(6, 0);
            a.EndLoop("top").Hlt();
        });
        yield return new("seg_swap", "done", "ES changes between a flat and a based segment between two runs of the same stretch", (a, s, p) =>
        {
            a.Loop(8, "top");
            a.MovRI(0, 0x38).Db(0x8E, 0xC0).Db(0x26, 0x8B, 0x1D).D32(0x100).AddRR(6, 3);
            a.MovRI(0, 0x10).Db(0x8E, 0xC0).Db(0x26, 0x8B, 0x1D).D32(0x100).AddRR(6, 3);
            a.Db(0x26, 0x89, 0x35).D32(0x180);
            a.MovRI(0, 0x38).Db(0x8E, 0xE0).Db(0x64, 0x89, 0x35).D32(0x184).Db(0x64, 0x03, 0x3D).D32(0x104);
            a.MovRI(0, 0x10).Db(0x8E, 0xE0).Db(0x64, 0x89, 0x35).D32(0x184).Db(0x64, 0x03, 0x3D).D32(0x104);
            a.EndLoop("top").Hlt();
        });
        foreach (var (nm, sel, ok, bad) in new (string, uint, int[], int[])[] {
            ("rd", 0x30, new[] { 0x64, 0x8B, 0x1D, 0xFC, 0x07, 0, 0 }, new[] { 0x64, 0x8B, 0x1D, 0xFD, 0x07, 0, 0 }),
            ("rd2", 0x30, new[] { 0x64, 0x8B, 0x1D, 0xFC, 0x07, 0, 0 }, new[] { 0x64, 0x3B, 0x1D, 0x00, 0x08, 0, 0 }),
            ("wr16", 0x30, new[] { 0x64, 0x66, 0x89, 0x1D, 0xFE, 0x07, 0, 0 }, new[] { 0x64, 0x66, 0x89, 0x1D, 0xFF, 0x07, 0, 0 }),
            ("wr8", 0x30, new[] { 0x64, 0x88, 0x1D, 0xFF, 0x07, 0, 0 }, new[] { 0x64, 0x88, 0x1D, 0x00, 0x08, 0, 0 }),
            ("rmw", 0x30, new[] { 0x64, 0x01, 0x1D, 0xFC, 0x07, 0, 0 }, new[] { 0x64, 0xFF, 0x05, 0xFD, 0x07, 0, 0 }),
            ("xd", 0x48, new[] { 0x64, 0x8B, 0x1D, 0x00, 0xF8, 0x06, 0 }, new[] { 0x64, 0x8B, 0x1D, 0xFD, 0xF7, 0x06, 0 }),
            ("xdw", 0x48, new[] { 0x64, 0x89, 0x1D, 0x00, 0xF8, 0x06, 0 }, new[] { 0x64, 0x89, 0x1D, 0xFF, 0xF7, 0x06, 0 }),
            ("xdb", 0x48, new[] { 0x64, 0x8A, 0x1D, 0x00, 0xF8, 0x06, 0 }, new[] { 0x64, 0x8A, 0x1D, 0xFF, 0xF7, 0x06, 0 }),
            ("null", 0x00, new[] { 0x90 }, new[] { 0x64, 0x8B, 0x1D, 0x00, 0x01, 0x20, 0 }),
            ("ro", 0x58, new[] { 0x64, 0x8B, 0x1D, 0x00, 0x01, 0x20, 0 }, new[] { 0x64, 0x89, 0x1D, 0x00, 0x01, 0x20, 0 }),
            ("ro_rmw", 0x58, new[] { 0x64, 0x3B, 0x1D, 0x00, 0x01, 0x20, 0 }, new[] { 0x64, 0x01, 0x1D, 0x00, 0x01, 0x20, 0 }) })
        {
            yield return new("seg_" + nm, "fault13", "a segment limit / type / null selector: accesses that pass, then one that must fault", (a, s, p) =>
            {
                a.MovRI(0, 0x10).Db(0x8E, 0xE0);
                a.MovAbsR(Data + 0x7F0, 3).MovRAbs(0, Data + 0x7F0).MovAbsR(Data + 0x810, 3).MovAbsR(0x6F7F0, 3).MovRAbs(0, 0x6F7F0).MovAbsR(0x6F810, 3).MovAbsR(Data + 0x110, 3);   // (read and write tags exist for every page the last access touches)
                a.Loop(4, "w").Db(0x64, 0x8B, 0x1D).D32(Data + 0x100).Db(ok.Length == 1 ? new[] { 0x90 } : new[] { 0x90, 0x90 }).EndLoop("w");   // (the stretch is decoded while FS is flat)
                a.MovRI(0, sel).Db(0x8E, 0xE0).MovRI(1, 3);
                a.Lbl("lt").Db(ok).Db(0x49, 0x75).Rel8("lt");
                a.Db(bad);
                a.Hlt();
            });
        }
        yield return new("cslim", "limx", "code runs up to the CS limit; the instruction that crosses it must fault", (a, s, p) =>
        {
            a.Db(0xEA).Off32("entry").Db(0x40, 0x00);
            a.Lbl("entry").MovRI(1, 5).Lbl("l").Db(0x40).AddRR(3, 0).Db(0x49, 0x75).Rel8("l");
            for (int i = 0; i < 40; i++) a.Db(0x40 + (i & 3));
            a.Lbl("limmov").Db(0xBA).D32(0x12345678);
            a.Hlt();
            p.Add((m, b) => { uint lim = b.L["limmov"] + 2 - Code; m[Gdt + 0x40] = (byte)lim; m[Gdt + 0x41] = (byte)(lim >> 8); m[Gdt + 0x46] = (byte)(0x40 | lim >> 16); });
        });
        yield return new("cslim_loop", "limx", "a loop whose body lies in the last bytes before the CS limit, then the crossing instruction", (a, s, p) =>
        {
            a.Db(0xEA).Off32("entry").Db(0x40, 0x00);
            a.Lbl("entry").MovRI(1, 9).Lbl("l").Db(0x40).AddRR(3, 0).Db(0x43, 0x46, 0x47, 0x01, 0xDE).Db(0x49, 0x75).Rel8("l");
            a.Lbl("limmov").Db(0xBA).D32(0x12345678);
            a.Hlt();
            p.Add((m, b) => { uint lim = b.L["limmov"] + 3 - Code; m[Gdt + 0x40] = (byte)lim; m[Gdt + 0x41] = (byte)(lim >> 8); m[Gdt + 0x46] = (byte)(0x40 | lim >> 16); });
        });
        yield return new("cslim_ret", "fault13", "RET to an address past the CS limit: #GP with ESP unchanged", (a, s, p) =>
        {
            a.Db(0xEA).Off32("entry").Db(0x40, 0x00);
            a.Lbl("entry").Loop(5, "t").Db(0xE8).Rel32("f").Db(0x40).EndLoop("t");
            a.Db(0x68).Off32("past").Db(0xC3);
            a.Lbl("f").Db(0x46, 0xC3);
            for (int i = 0; i < 48; i++) a.Db(0x90);
            a.Lbl("lim").Db(0x90); a.Lbl("past").Db(0x90);
            a.Hlt();
            p.Add((m, b) => { uint lim = b.L["lim"] - Code; m[Gdt + 0x40] = (byte)lim; m[Gdt + 0x41] = (byte)(lim >> 8); m[Gdt + 0x46] = (byte)(0x40 | lim >> 16); });
        });
        yield return new("cslim_retok", "done", "RET to the last byte inside the CS limit (a HLT there)", (a, s, p) =>
        {
            a.Db(0xEA).Off32("entry").Db(0x40, 0x00);
            a.Lbl("entry").Loop(5, "t").Db(0xE8).Rel32("f").Db(0x40).EndLoop("t");
            a.Db(0x68).Off32("end").Db(0xC3);
            a.Lbl("f").Db(0x46, 0xC3);
            for (int i = 0; i < 48; i++) a.Db(0x90);
            a.Hlt();
            p.Add((m, b) => { uint lim = b.L["end"] - Code; m[Gdt + 0x40] = (byte)lim; m[Gdt + 0x41] = (byte)(lim >> 8); m[Gdt + 0x46] = (byte)(0x40 | lim >> 16); });
        });
        yield return new("spin", "done", "CMP [m], 0 + JE back to itself (the spin skip) ended by an interrupt; then the same with a register operand that never ends before the budget", (a, s, p) =>
        {
            a.Loop(3, "top");
            a.Lbl("spin").Db(0x83, 0x3D).D32(Cnt).Db(0x00).Db(0x74).Rel8("spin");
            a.MovAbsI(Cnt, 0).Db(0x46);
            a.Db(0x31, 0xC9);                                                              // xor ecx, ecx
            a.Lbl("spin2").Db(0x39, 0x0D).D32(Cnt).Db(0x74).Rel8("spin2");                 // cmp [Cnt], ecx; je spin2
            a.MovAbsI(Cnt, 0).Db(0x47);
            a.Lbl("spin3").Db(0xF6, 0x05).D32(Cnt).Db(0xFF).Db(0x74).Rel8("spin3");        // test byte [Cnt], FF; jz spin3
            a.MovAbsI(Cnt, 0).Db(0x47);
            a.EndLoop("top").Hlt();
        });
        foreach (bool flush in new[] { true, false })
            yield return new(flush ? "remap" : "remap_noflush", "done", "one linear page mapped in turn to two physical code pages" + (flush ? " (CR3 reloaded)" : " (no flush: the stale translation is machine state too)"), (a, s, p) =>
            {
                const uint P1 = 0x180000, P2 = 0x181000, V = 0x300000;
                var c1 = new A(P1 + 0x10); c1.MovRI(0, 0x1111).AddRR(6, 0).Db(0x8B, 0x0D).D32(V + 0x80).AddRR(7, 1).Db(0xC3); s.Add(c1);
                var c2 = new A(P2 + 0x10); c2.MovRI(0, 0x2222).Db(0x29, 0xC6).Db(0x47).Db(0x89, 0x35).D32(V + 0x84).Db(0xC3); s.Add(c2);
                a.Loop(10, "top");
                a.Db(0xF6, 0x05).D32(Vars).Db(0x01).Db(0x74).Rel8("la");
                a.MovAbsI(Pte(V), P1 | 7).Db(0xEB).Rel8("lb");
                a.Lbl("la").MovAbsI(Pte(V), P2 | 7);
                a.Lbl("lb"); if (flush) a.Flush();
                a.MovRI(3, V + 0x10).Db(0xFF, 0xD3);
                a.MovRAbs(1, V + 0x20).AddRR(7, 1);
                a.CallAbs(P1 + 0x10).CallAbs(P2 + 0x10);
                a.EndLoop("top").Hlt();
                p.Add((m, b) => { P32(m, P1 + 0x20, 0xAAAA0001); P32(m, P2 + 0x20, 0xBBBB0002); });
            });
        yield return new("abit", "done", "accessed bits: a code page's PTE (cleared with and without a flush, then run), a descriptor's (cleared, then loaded)", (a, s, p) =>
        {
            const uint X = 0x1A0040; uint px = Pte(X);
            var c = new A(X); c.Db(0x46, 0x46).AddRR(6, 3).Db(0xC3); s.Add(c);
            a.Loop(6, "top");
            a.AndAbsI8(px, 0xDF).Flush().CallAbs(X).MovRAbs(1, px).AddRR(7, 1);
            a.AndAbsI8(px, 0xDF).CallAbs(X).MovRAbs(1, px).AddRR(7, 1);
            a.AndAbsI8(Pte(Data + 0x6000), 0xDF).Flush().MovRAbs(0, Data + 0x6000).MovRAbs(0, Data + 0x6004).MovRAbs(1, Pte(Data + 0x6000)).AddRR(7, 1);
            a.AndAbsI8(Pte(Data + 0x6000), 0xDF).MovRAbs(0, Data + 0x6008).MovRAbs(1, Pte(Data + 0x6000)).AddRR(7, 1);
            a.AndAbsI8(Gdt + 0x54, 0xFE).MovRI(0, 0x50).Db(0x8E, 0xC0).MovRAbs(1, Gdt + 0x54).AddRR(7, 1).Db(0x26, 0x8B, 0x0D).D32(Data + 0x100).AddRR(7, 1);
            a.EndLoop("top").Hlt();
        });
        yield return new("alias", "done", "three functions at addresses with the same low 18 bits (the tier's table has no address tag), same and different instruction lengths", (a, s, p) =>
        {
            const uint F1 = 0x110040, F2 = 0x150040, F3 = 0x190040;
            var c1 = new A(F1); c1.MovRI(0, 0x1111).AddRR(6, 0).Db(0x47).Db(0x8B, 0x0D).D32(Data + 0x100).AddRR(6, 1).Db(0xC3); s.Add(c1);
            var c2 = new A(F2); c2.Db(0x83, 0xC6, 0x07).MovRI(0, 0x2222).Db(0x29, 0xC7).Db(0x89, 0x35).D32(Data + 0x700).Db(0x40, 0xC3); s.Add(c2);
            var c3 = new A(F3); c3.MovRI(3, 0x3333).Db(0x29, 0xDE).Db(0x4F).Db(0x8B, 0x15).D32(Data + 0x104).AddRR(6, 2).Db(0xC3); s.Add(c3);
            a.Loop(12, "top").CallAbs(F1).CallAbs(F2).CallAbs(F3).CallAbs(F1).CallAbs(F1).CallAbs(F3).CallAbs(F2).CallAbs(F2).EndLoop("top").Hlt();
        });
        yield return new("pageend", "done", "straight-line code and a loop over a page end, an instruction split by it", (a, s, p) =>
        {
            const uint X = 0x1B0FC0;
            var c = new A(X);
            c.Lbl("l");
            for (int i = 0; i < 11; i++) c.MovRI(0, (uint)(0x100 + i)).AddRR(6, 0);        // 7 bytes each: the 10th starts at FFF... (one of them is split by the page end)
            c.Db(0x40, 0x43, 0x46, 0x47).AddRR(7, 3).Db(0x49, 0x75).Rel8("l").Db(0xC3); s.Add(c);
            a.Loop(5, "top").MovRI(1, 4).CallAbs(X).EndLoop("top").Hlt();
        });
        yield return new("fold", "done", "CMP / TEST + JZ / JNZ in every form the tier has (and the long forms it leaves to the interpreter), both outcomes", (a, s, p) =>
        {
            uint m = Data + 0x40;
            var forms = new List<int[]>
            {
                new[] { 0x39, 0xD8 }, new[] { 0x3B, 0xC3 }, new[] { 0x85, 0xC0 }, new[] { 0x83, 0xF8, 0x00 }, new[] { 0x81, 0xF8, 0, 0, 0, 0 }, new[] { 0x3D, 0, 0, 0, 0 },
                new[] { 0xA9, 1, 0, 0, 0 }, new[] { 0xF7, 0xC0, 1, 0, 0, 0 }, new[] { 0x84, 0xC0 }, new[] { 0xA8, 0x01 }, new[] { 0xF6, 0xC0, 0x01 },
                new[] { 0x38, 0xD8 }, new[] { 0x3A, 0xC3 }, new[] { 0x3C, 0x00 }, new[] { 0x80, 0xF8, 0x00 },
                new[] { 0x66, 0x39, 0xD8 }, new[] { 0x66, 0x3B, 0xC3 }, new[] { 0x66, 0x85, 0xC0 }, new[] { 0x66, 0x83, 0xF8, 0x00 }, new[] { 0x66, 0x3D, 0, 0 }, new[] { 0x66, 0x81, 0xF8, 0, 0 },
                new[] { 0x66, 0xA9, 1, 0 }, new[] { 0x66, 0xF7, 0xC0, 1, 0 }, new[] { 0x29, 0xD8 }, new[] { 0x21, 0xC0 }, new[] { 0x09, 0xC0 }, new[] { 0x66, 0x29, 0xD8 }, new[] { 0x28, 0xD8 },
            };
            var mforms = new List<int[]>
            {
                new[] { 0x3B, 0x1D }, new[] { 0x39, 0x1D }, new[] { 0x85, 0x05 }, new[] { 0x83, 0x3D, -1, 0x00 }, new[] { 0x81, 0x3D, -1, 0, 0, 0, 0 }, new[] { 0xF7, 0x05, -1, 1, 0, 0, 0 },
                new[] { 0xF6, 0x05, -1, 0x01 }, new[] { 0x38, 0x1D }, new[] { 0x3A, 0x1D }, new[] { 0x80, 0x3D, -1, 0x00 }, new[] { 0x84, 0x05 },
                new[] { 0x66, 0x3B, 0x1D }, new[] { 0x66, 0x39, 0x1D }, new[] { 0x66, 0x85, 0x05 }, new[] { 0x66, 0x83, 0x3D, -1, 0x00 }, new[] { 0x66, 0x81, 0x3D, -1, 0, 0 },
                new[] { 0x26, 0x3B, 0x1D }, new[] { 0x36, 0x39, 0x1D }, new[] { 0x64, 0x83, 0x3D, -1, 0x00 }, new[] { 0x2B, 0x1D }, new[] { 0x23, 0x05 },
            };
            void Form(int[] f, bool mem)
            {
                foreach (int jcc in new[] { 0x74, 0x75 })
                {
                    if (!mem) a.Db(f);
                    else { int k = Array.IndexOf(f, -1); if (k < 0) a.Db(f).D32(m); else a.Db(f.Take(k).ToArray()).D32(m).Db(f.Skip(k + 1).ToArray()); }
                    a.Db(jcc, 0x01, jcc == 0x74 ? 0x46 : 0x47);
                    a.Db(0xA1).D32(Vars).Db(0x83, 0xE0, 0x01).Db(0x31, 0xDB);   // (eax, ebx again: the SUB / AND forms write them)
                }
            }
            a.Loop(6, "top");
            a.Db(0xA1).D32(Vars).Db(0x83, 0xE0, 0x01).Db(0xA3).D32(m).Db(0x31, 0xDB);
            foreach (var f in forms) Form(f, false);
            foreach (var f in mforms) Form(f, true);
            a.Db(0x90);
            // a fold that jumps backwards, and a Jcc that is the target of a fold's own offset 0 (JZ to the next instruction)
            a.MovRI(1, 3).Lbl("b").Db(0x47, 0x49, 0x85, 0xC9, 0x75).Rel8("b");
            a.Db(0x85, 0xDB, 0x74, 0x00, 0x46);
            a.EndLoop("top").Hlt();
        });
        yield return new("mix", "done", "the tier's stack, call and move forms in one loop: PUSH / POP of ESP, RET n, LEAVE, CALL and JMP through a register and through memory, MOVZX / MOVSX, shifts, CDQ, NOT, NEG, SETcc, Jcc near", (a, s, p) =>
        {
            a.MovAbsI(Data + 0x200, 0).Db(0xC7, 0x05).D32(Data + 0x200).Abs32("g").Db(0xC7, 0x05).D32(Data + 0x204).Abs32("j1");
            a.Loop(9, "top");
            a.Db(0x54, 0x5A, 0x01, 0xD6);                                                   // push esp; pop edx; add esi, edx
            a.Db(0x54, 0x5C);                                                               // push esp; pop esp
            a.Db(0x68).D32(0x11).Db(0x6A, 0x80).Db(0xE8).Rel32("r8");                      // push 11; push -128; call r8 (ret 8)
            a.MovRI(3, 0).Db(0xBB).Abs32("g").Db(0xFF, 0xD3);                               // mov ebx, g; call ebx
            a.Db(0xFF, 0x15).D32(Data + 0x200);                                             // call [m]
            a.Db(0xFF, 0x25).D32(Data + 0x204); a.Db(0x46, 0x46);                           // jmp [m] over two incs
            a.Lbl("j1").Db(0xB9).Abs32("j2").Db(0xFF, 0xE1).Db(0x47);                       // mov ecx, j2; jmp ecx
            a.Lbl("j2").Db(0x0F, 0xB6, 0x05).D32(Data + 0x101).AddRR(6, 0);                 // movzx eax, byte [m]
            a.Db(0x0F, 0xBF, 0x05).D32(Data + 0x102).AddRR(6, 0);                           // movsx eax, word [m]
            a.Db(0x66, 0x0F, 0xBE, 0xC3).Db(0x0F, 0xB7, 0xC8).AddRR(7, 1);                  // movsx ax, bl; movzx ecx, ax
            a.Db(0xC1, 0xE0, 0x05).Db(0xD1, 0xF8).Db(0xB1, 0x21).Db(0xD3, 0xE8).Db(0xC1, 0xE0, 0x00).Db(0xC1, 0xC0, 0x07);   // shl 5; sar 1; mov cl, 33; shr cl; shl 0; rol 7
            a.Db(0x99).AddRR(7, 2).Db(0xF7, 0xD0).Db(0xF7, 0xD8).Db(0x0F, 0x92, 0xC1).Db(0x0F, 0x9F, 0x05).D32(Data + 0x210);   // cdq; not; neg; setb cl; setg [m]
            a.Db(0x85, 0xC0).Db(0x0F, 0x84).Rel32("n1").Db(0x46); a.Lbl("n1").Db(0x0F, 0x85).Rel32("n2").Db(0x47); a.Lbl("n2");
            a.Db(0xFF, 0x05).D32(Data + 0x214).Db(0xFF, 0x0D).D32(Data + 0x218).Db(0xFE, 0x05).D32(Data + 0x21C);   // inc / dec dword [m]; inc byte [m] (not in the tier)
            a.Db(0x8D, 0x44, 0x9E, 0x10).Db(0x66, 0x8D, 0x4C, 0x3B, 0x7F).AddRR(6, 0).AddRR(7, 1);                    // lea eax, [esi+ebx*4+16]; lea cx, [ebx+edi+127]
            a.Db(0x8B, 0x44, 0x24, 0x00).Db(0x89, 0x44, 0x24, 0xFC).Db(0x8B, 0x4C, 0x24, 0xFC).AddRR(6, 1);           // mov eax, [esp]; mov [esp-4], eax; mov ecx, [esp-4]
            a.EndLoop("top").Hlt();
            a.Lbl("r8").Db(0x55, 0x89, 0xE5, 0x8B, 0x45, 0x08, 0x03, 0x45, 0x0C, 0x01, 0xC7, 0xC9, 0xC2, 0x08, 0x00);   // push ebp; mov ebp, esp; mov eax, [ebp+8]; add eax, [ebp+12]; add edi, eax; leave; ret 8
            a.Lbl("g").Db(0x43, 0xC3);
        });
        // ---------------- REV-COLDI3 (review of lane COLDI3: the tier ON TOP OF X86_X64SEGPART + X86_X64GATE) ----------------
        // Each program keeps the tier at work beside native code in --mode hot: the main body is 30 to 36 unrolled copies run 3 times
        // (under the compile threshold of 4: never compiled, the tier's), and it calls small functions that run about 100 times (compiled,
        // chained, specialised on the segments they use).
        yield return new("i3_segmix", "done", "REV-COLDI3: FS / ES change between six descriptors in tier code; a native function that uses FS runs between (spec gates, per-segment sync)", (a, s, p) =>
        {
            const uint H = 0x1C0040;
            var h = new A(H); h.Db(0x64, 0x8B, 0x0D).D32(0x104).AddRR(7, 1).Db(0x64, 0x01, 0x35).D32(0x188).Db(0xFF, 0x05).D32(Data + 0x300).MovRI(2, H + 0x2000).Db(0xFF, 0xE2); s.Add(h);
            var hb = new A(H + 0x2000); hb.Db(0x26, 0x8B, 0x0D).D32(0x108).AddRR(6, 1).Db(0x64, 0x8B, 0x0D).D32(0x10C).AddRR(7, 1).Db(0xC3); s.Add(hb);   // (ES and FS: another specialisation, reached by a chain)
            uint[] sels = { 0x38, 0x10, 0x30, 0x38, 0x10, 0x50 };
            a.Loop(3, "top");
            for (int k = 0; k < 36; k++)
            {
                a.MovRI(0, sels[k % sels.Length]).Db(0x8E, 0xE0);                       // mov fs, ax
                a.Db(0x64, 0x8B, 0x1D).D32(0x100 + (uint)(k % 4) * 4).AddRR(6, 3);      // mov ebx, fs:[..]; add esi, ebx
                a.Db(0x64, 0x89, 0x35).D32(0x180);                                      // mov fs:[180], esi
                a.CallAbs(H);
                a.Db(0x64, 0x3B, 0x1D).D32(0x104).Db(0x74, 0x01, 0x47);                 // cmp ebx, fs:[104]; je +1; inc edi
                if (k % 3 == 0) a.MovRI(0, sels[(k + 1) % sels.Length]).Db(0x8E, 0xC0).Db(0x26, 0x03, 0x35).D32(0x10C);   // mov es, ax; add esi, es:[10C]
            }
            a.MovRI(0, 0x10).Db(0x8E, 0xC0);
            a.EndLoop("top").Hlt();
        });
        yield return new("i3_gdtpatch", "done", "REV-COLDI3: tier stores change a descriptor's base and clear its accessed bit; FS is loaded again only every second time; a native function uses FS", (a, s, p) =>
        {
            const uint H = 0x1C0040;
            var h = new A(H); h.Db(0x64, 0x8B, 0x0D).D32(0x104).AddRR(6, 1).Db(0x64, 0x89, 0x35).D32(0x188).Db(0xC3); s.Add(h);
            a.MovRI(0, 0x38).Db(0x8E, 0xE0);
            a.Loop(3, "top");
            for (int k = 0; k < 30; k++)
            {
                a.Db(0x80, 0x35).D32(Gdt + 0x3B).Db(0x10);                              // xor byte [gdt 38h + 3], 10h: the base moves by 1000h
                a.Db(0x80, 0x25).D32(Gdt + 0x3D).Db(0xFE);                              // and byte [gdt 38h + 5], FEh: accessed bit clear
                if (k % 2 == 0) a.MovRI(0, 0x38).Db(0x8E, 0xE0);                        // mov fs, ax (every second copy: otherwise the register keeps the old base)
                a.MovRAbs(1, Gdt + 0x3C).AddRR(7, 1);                                   // the descriptor's high half (accessed bit) into the sum
                a.MovRAbs(1, 0x10C).AddRR(7, 1).MovAbsR(0x1F0, 3);                      // (page 0 gets its read and write tags through DS: a stale flat FS would hit them)
                a.CallAbs(H);
                a.Db(0x64, 0x8B, 0x1D).D32(0x108).AddRR(6, 3);                          // mov ebx, fs:[108]; add esi, ebx
            }
            a.EndLoop("top").Hlt();
        });
        yield return new("i3_smcgate", "done", "REV-COLDI3: a tier store patches the immediate of a compiled function that is reached by a chain from another compiled function, under two FS values", (a, s, p) =>
        {
            const uint H = 0x1C0040, H2 = 0x1C2040;
            var h = new A(H); h.Db(0x64, 0x8B, 0x0D).D32(0x104).AddRR(7, 1).MovRI(2, H2).Db(0xFF, 0xE2); s.Add(h);   // mov edx, H2; jmp edx (a computed jump: two regions, a chain between them)
            var h2 = new A(H2); h2.Db(0xB9).D32(0x1000).AddRR(6, 1).Db(0x64, 0x03, 0x35).D32(0x100).Db(0xC3); s.Add(h2);
            a.Loop(3, "top");
            for (int k = 0; k < 30; k++)
            {
                a.MovRI(0, k % 2 == 0 ? 0x38u : 0x10u).Db(0x8E, 0xE0);
                if (k % 5 == 4) a.MovRI(0, (uint)(0x2000 + k)).Db(0xA3).D32(H2 + 1);    // mov [H2 + 1], eax: the hot function's immediate
                a.CallAbs(H);
                a.Db(0x8B, 0x1D).D32(H2 + 1).AddRR(7, 3);                               // mov ebx, [H2 + 1]; add edi, ebx
            }
            a.EndLoop("top").Hlt();
        });
        yield return new("i3_ptepatch", "done", "REV-COLDI3: a tier store remaps a data page (with and without a flush) that a compiled function reads and writes through FS", (a, s, p) =>
        {
            const uint H = 0x1C0040, V = 0x300000;
            var h = new A(H); h.Db(0x8B, 0x0D).D32(V + 0x20).AddRR(6, 1).Db(0x64, 0x01, 0x35).D32(V + 0x24 - Data).Db(0xFF, 0x05).D32(V + 0x28).Db(0xC3); s.Add(h);
            a.MovRI(0, 0x38).Db(0x8E, 0xE0);
            a.Loop(3, "top");
            for (int k = 0; k < 30; k++)
            {
                a.MovAbsI(Pte(V), (k % 2 == 0 ? 0x180000u : 0x181000u) | 7);            // (10 bytes: the interpreter's; the next store is the tier's)
                a.MovRI(0, (k % 3 == 0 ? 0x181000u : 0x180000u) | 7).MovAbsR(Pte(V), 0); // mov [pte], eax: the tier's store into the page table
                if (k % 4 != 3) a.Flush();
                a.CallAbs(H);
                a.MovRAbs(3, V + 0x24).AddRR(7, 3).MovRAbs(1, Pte(V)).AddRR(7, 1);      // the page's data and the PTE (accessed / dirty bits) into the sum
            }
            a.EndLoop("top").Hlt();
            p.Add((m, b) => { P32(m, 0x180020, 0xAAAA0001); P32(m, 0x181020, 0xBBBB0002); });
        });
    }

    private static long[] TierN() => (long[]?)typeof(I386).GetField("TierN", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) ?? new long[24];

    public static int Run(string[] args)
    {
        string mode = X86Arms.Arg(args, "--mode") ?? "nojit"; string? only = X86Arms.Arg(args, "--only"); bool notier = args.Contains("--notier"), verbose = args.Contains("--verbose");
        if (args.Contains("--list")) { foreach (var t in Tests()) Console.WriteLine($"{t.Name,-14} {t.Expect,-8} {t.What}"); return 0; }
        // the switches are read once, when I386 is first touched: set them before anything else
        Environment.SetEnvironmentVariable("X86_TIER", notier ? null : "1");
        Environment.SetEnvironmentVariable("X86_TIERSTAT", "1");
        if (Environment.GetEnvironmentVariable("X86_TIERHOT") == null) Environment.SetEnvironmentVariable("X86_TIERHOT", "1");
        if (mode == "nojit") Environment.SetEnvironmentVariable("X86_NOJIT", "1");
        else if (mode == "cold") { Environment.SetEnvironmentVariable("X86_NOJIT", null); Environment.SetEnvironmentVariable("X86_JITHOT", "100000000"); Environment.SetEnvironmentVariable("X86_JITSYNC", "1"); }
        else if (mode == "hot") { Environment.SetEnvironmentVariable("X86_NOJIT", null); Environment.SetEnvironmentVariable("X86_JITHOT", "4"); Environment.SetEnvironmentVariable("X86_JITSYNC", "1"); }
        else { Console.WriteLine("x86tierdir: --mode nojit | cold | hot"); return 2; }
        Console.WriteLine($"x86tierdir: mode {mode}, tier {(notier ? "OFF (control run: both CPUs without it)" : "on in CPU B")}, X86_TIERMUT={Environment.GetEnvironmentVariable("X86_TIERMUT") ?? "-"}, X86_TIERCHK={Environment.GetEnvironmentVariable("X86_TIERCHK") ?? "-"}, X86_BACKEND={Environment.GetEnvironmentVariable("X86_BACKEND") ?? "-"}");
        var model = X86Arms.Arg(args, "--model") is string mn ? CpuModel.Parse(mn) ?? throw new ArgumentException("--model " + mn) : CpuModel.PentiumII;   // REV-COLDI3
        Console.WriteLine($"x86tierdir: CPU model {model.Id}");
        int[] sizes = { 1, 2, 3, 5, 7, 13, 64, 997 };
        int nEq = 0, nDiff = 0, nWrong = 0, nRuns = 0; var bad = new List<string>();
        foreach (var t in Tests())
        {
            if (only != null && !t.Name.StartsWith(only, StringComparison.OrdinalIgnoreCase)) continue;
            var (img, body) = Image(t);
            long rec0 = TierN()[1], run0 = TierN()[0], bail0 = TierN()[9] + TierN()[10], stale0 = TierN()[8], redo0 = TierN()[18];
            string res = "EQUAL"; string endA = "";
            // (the CS-limit fetch check is X86_ACCFIX part 80, opt-in: X86_ACCFIXMASK=1AF; without it the two programs run to their HLT)
            bool limx = (Convert.ToInt32(Environment.GetEnvironmentVariable("X86_ACCFIXMASK") ?? "12F", 16) & 0x80) != 0 && Environment.GetEnvironmentVariable("X86_ACCFIX") != "0";
            string expect = t.Expect == "limx" ? (limx ? "fault13" : "done") : t.Expect;
            foreach (int size in sizes)
            {
                nRuns++;
                var ca = new I386(model, MemSize, new Bus()); var cb = new I386(model, MemSize, new Bus());
                if (!ca.SetArm("interp", out string why)) throw new InvalidOperationException(why);
                foreach (var c in new[] { ca, cb }) { Buffer.BlockCopy(img, 0, c.Mem, 0, MemSize); c.ResetPm(Code); c.Cycle = 0; c.Intr = false; c.ArmResetModel(); }
                int cap = 400000 / size + 200, irqEvery = size == 1 ? 41 : size < 10 ? 11 : 3; string? diff = null; int b = 0;
                for (; b < cap && !ca.Halt; b++)
                {
                    if (b % irqEvery == irqEvery - 1) { ca.RaiseIrq(); cb.RaiseIrq(); }
                    string? ab = null;
                    try { ca.Step(size); } catch (I386AbortException e) { ab = "A aborted: " + e.Message; }
                    try { cb.Step(size); } catch (I386AbortException e) { ab = (ab == null ? "" : ab + "; ") + "B aborted: " + e.Message; }
                    if (ab != null) { diff = ab; break; }
                    if (ca.ArmDigest() != cb.ArmDigest())
                    {
                        var fa = ca.ArmFields(); var fb = cb.ArmFields();
                        diff = "fields " + string.Join(" ", fa.Zip(fb).Where(z => z.First.value != z.Second.value).Select(z => $"{z.First.name} A={z.First.value:X} B={z.Second.value:X}"));
                        break;
                    }
                    if (!ca.Mem.AsSpan(0, MemSize).SequenceEqual(cb.Mem.AsSpan(0, MemSize)))
                    {
                        int at = 0; while (ca.Mem[at] == cb.Mem[at]) at++;
                        diff = $"RAM at {at:X8}: A={ca.Mem[at]:X2} B={cb.Mem[at]:X2} (registers equal; A eip {ca.NextIp:X8})";
                        break;
                    }
                }
                uint ip = ca.NextIp + (uint)ca.ArmFields().First(f => f.name == "CS.base").value;
                string end = !ca.Halt ? "cap" : ip == body.L.GetValueOrDefault("end", 0xffffffff) + 1 ? "done" : ip >= Stubs && ip < Stubs + 0x800 ? $"fault{(ip - Stubs) / 8}" : $"hlt@{ip:X}";
                endA = end;
                if (diff != null) { res = "DIFF"; nDiff++; string l = $"x86tierdir: {t.Name} batch size {size}: DIFFERENT after batch {b} (A eip {ca.NextIp:X8} cycle {ca.Cycle}, B eip {cb.NextIp:X8} cycle {cb.Cycle}): {diff}"; Console.WriteLine(l); bad.Add(l); }
                else if (end != expect) { if (res == "EQUAL") res = "WRONG-END"; nWrong++; string l = $"x86tierdir: {t.Name} batch size {size}: both CPUs equal but the program ended '{end}' (eip {ip:X8}, CR2 {ca.Cr2:X8}), written for '{expect}'"; Console.WriteLine(l); bad.Add(l); }
                else { nEq++; if (verbose) Console.WriteLine($"x86tierdir: {t.Name} batch size {size}: equal, end {end}, cycle {ca.Cycle}, batches {b}"); }
            }
            var n = TierN();
            Console.WriteLine($"x86tierdir: {t.Name,-14} {res,-9} end {endA,-8} tier: runs {n[0] - run0}, records {n[1] - rec0}, bails {n[9] + n[10] - bail0}, bytes changed {n[8] - stale0} (decoded again in place {n[18] - redo0})");
        }
        Console.WriteLine($"x86tierdir: RESULT mode {mode}: {nEq} of {nRuns} runs equal and ended as written, {nDiff} DIFFERENT, {nWrong} ended otherwise; tier records run in all: {TierN()[1]}");
        return nDiff > 0 ? 1 : nWrong > 0 ? 3 : 0;
    }
}
