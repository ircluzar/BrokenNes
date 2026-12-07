using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NesEmulator.X86;

namespace BrokenNes.Workshop.X86;

/// <summary>
/// <c>--x86strict [--json FILE] [--only id,id]</c>: the X86-STRICT probe cells (docs/projects/cognitive-climb, climb X86-STRICT).
/// Each cell is a few hand-assembled instructions on a bare CPU (no machine, no BIOS) and one rule from the Intel SDM that an
/// NT-class system (Windows 2000 / XP, Linux, debuggers) may rely on: the debug registers and #DB, single step, #DF and shutdown,
/// task-switch faults, privilege checks, fault restart, x87 precision and rounding control. A cell prints PASS or FAIL with what the
/// core did. "control" cells are rules the core already follows: they must pass, or the probe itself is broken.
/// The exit code is 0 unless a control cell fails (the other cells are a census, not a gate, until the climb reaches its summit).
/// Real mode cells: CS = DS = ES = SS = 1000h, SP = FFF0h, code at 1000:0000; vector n (0-31) -> MOV AL,n / OUT 80h,AL / HLT.
/// Protected mode cells: flat 32-bit ring 0 from ResetPm, code at 10000h, a GDT at 800h, an IDT at 1000h, TSSs at 2000h / 3000h.
/// </summary>
public static class X86StrictCli
{
    private sealed class Bus : IX86Bus
    {
        public int LastVec = -1;
        public byte In8(int port) => 0xff;
        public ushort In16(int port) => 0xffff;
        public uint In32(int port) => 0xffffffff;
        public void Out8(int port, byte v) { if (port == 0x80 && LastVec < 0) LastVec = v; }
        public void Out16(int port, ushort v) => Out8(port, (byte)v);
        public void Out32(int port, uint v) => Out8(port, (byte)v);
        public bool MapsIoMem => false;
        public byte MemRead8(uint a) => 0;
        public void MemWrite8(uint a, byte v) { }
        public ushort MemRead16(uint a) => 0;
        public void MemWrite16(uint a, ushort v) { }
        public uint MemRead32(uint a) => 0;
        public void MemWrite32(uint a, uint v) { }
        public int AckIrq() => 8;
    }

    /// <summary>One run: the CPU after it, the first vector whose real-mode stub ran (-1 none), the exceptions raised in order, a core abort.</summary>
    private sealed class Ran
    {
        public I386 C = null!;
        public int Vec = -1;
        public List<(int no, uint err)> Exc = new();
        public string? Abort;
        public bool Halted;
        public int FirstExc => Exc.Count > 0 ? Exc[0].no : -1;
        public string Seen => $"vector {(Vec < 0 ? "none" : Vec.ToString())}, exceptions [{string.Join(" ", Exc.Take(6).Select(e => "#" + e.no))}]{(Abort != null ? ", CORE ABORT (" + Abort + ")" : "")}{(Halted ? "" : ", did not halt")}";
    }

    private const uint CodeLin = 0x10000;
    /// <summary>--nt: the cells run on the NT-strict P3 (CpuModel.PentiumIIINt) instead of the Pentium II baseline.</summary>
    private static CpuModel Model = CpuModel.PentiumII;
    /// <summary>--mutants: the strict mutant id the next cell runs with (I386.StrictMutant).</summary>
    private static int Mutant;
    private static byte[] Cat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
    private static byte[] B(params byte[] b) => b;
    private static byte[] D(uint v) => new[] { (byte)v, (byte)(v >> 8), (byte)(v >> 16), (byte)(v >> 24) };
    private static void Put32(I386 c, uint a, uint v) { c.Mem[a] = (byte)v; c.Mem[a + 1] = (byte)(v >> 8); c.Mem[a + 2] = (byte)(v >> 16); c.Mem[a + 3] = (byte)(v >> 24); }
    private static uint Get32(I386 c, uint a) => BitConverter.ToUInt32(c.Mem, (int)a);
    private static uint Get16(I386 c, uint a) => BitConverter.ToUInt16(c.Mem, (int)a);

    private static (I386 c, Bus bus) MakeReal()
    {
        var bus = new Bus();
        var c = new I386(Model, 2 * 1024 * 1024, bus) { StrictMutant = Mutant };
        for (int n = 0; n < 32; n++)
        {
            uint stub = 0x600 + (uint)n * 8;
            c.Mem[n * 4] = (byte)stub; c.Mem[n * 4 + 1] = (byte)(stub >> 8);
            c.Mem[stub] = 0xb0; c.Mem[stub + 1] = (byte)n; c.Mem[stub + 2] = 0xe6; c.Mem[stub + 3] = 0x80; c.Mem[stub + 4] = 0xf4;
        }
        c.Reset();
        c.SetCsIp(0x1000, 0);
        foreach (int s in new[] { I386.SEG_DS, I386.SEG_ES, I386.SEG_SS }) c.LoadSeg(s, 0x1000);
        c.R[4] = 0xfff0;
        return (c, bus);
    }

    private static Ran Go(I386 c, Bus bus, byte[] code, int max = 20_000)
    {
        var r = new Ran { C = c };
        Array.Copy(code, 0, c.Mem, CodeLin, code.Length);
        c.Mem[CodeLin + code.Length] = 0xf4;
        c.ExceptionLog = (n, e) => r.Exc.Add((n, e));
        try { for (int i = 0; i < max && !c.Halt; i++) c.Step(1); }
        catch (I386AbortException e) { r.Abort = e.Message.Replace("i386 abort: ", ""); }
        catch (Exception e) { r.Abort = e.GetType().Name; }
        r.Vec = bus.LastVec; r.Halted = c.Halt;
        return r;
    }

    private static Ran Real(byte[] code, Action<I386>? setup = null)
    {
        var (c, bus) = MakeReal();
        setup?.Invoke(c);
        return Go(c, bus, code);
    }

    // ---- protected mode: GDT 800h (08 code, 10 data, 18 TSS A, 20 TSS B, 28 TSS B with a short limit), IDT 1000h, TSS A 2000h, TSS B 3000h
    private static void Desc(I386 c, uint sel, uint bas, uint limit, uint access, uint flags)
    {
        uint a = 0x800 + (sel & ~7u);
        Put32(c, a, (limit & 0xffff) | (bas << 16));
        Put32(c, a + 4, ((bas >> 16) & 0xff) | (access << 8) | (limit & 0xf0000) | (flags << 20) | (bas & 0xff000000));
    }
    private static void Gate(I386 c, int vec, uint off, bool present = true)
    {
        uint a = 0x1000 + (uint)vec * 8;
        Put32(c, a, (off & 0xffff) | (0x08u << 16));
        Put32(c, a + 4, (off & 0xffff0000) | (present ? 0x8e00u : 0x0e00u));
    }
    private static (I386 c, Bus bus) MakePm()
    {
        var bus = new Bus();
        var c = new I386(Model, 2 * 1024 * 1024, bus) { StrictMutant = Mutant };
        c.ResetPm(CodeLin);
        Desc(c, 0x08, 0, 0xfffff, 0x9a, 0xc);
        Desc(c, 0x10, 0, 0xfffff, 0x92, 0xc);
        Desc(c, 0x18, 0x2000, 0x67, 0x89, 0);
        Desc(c, 0x20, 0x3000, 0x67, 0x89, 0);
        Desc(c, 0x28, 0x3000, 0x20, 0x89, 0);
        c.GdtBase = 0x800; c.GdtLimit = 0x2f;
        c.IdtBase = 0x1000; c.IdtLimit = 0x7ff;
        c.R[4] = 0x9000;
        // TSS B: a ready task at 10100h (MOV EBX, CAFE0001h; HLT)
        Put32(c, 0x3000 + 0x1c, 0); Put32(c, 0x3000 + 0x20, CodeLin + 0x100); Put32(c, 0x3000 + 0x24, 2); Put32(c, 0x3000 + 0x38, 0x8000);
        Put32(c, 0x3000 + 0x48, 0x10); Put32(c, 0x3000 + 0x4c, 0x08); Put32(c, 0x3000 + 0x50, 0x10); Put32(c, 0x3000 + 0x54, 0x10); Put32(c, 0x3000 + 0x58, 0x10); Put32(c, 0x3000 + 0x5c, 0x10);
        Array.Copy(Cat(B(0xbb), D(0xcafe0001), B(0xf4)), 0, c.Mem, CodeLin + 0x100, 6);
        // the exception landing pad at 10200h: MOV EBX, EEEE0000h + (set by the gate's own stub); every used vector gets its own stub at 10200h + 16 n
        for (int n = 0; n < 20; n++) Array.Copy(Cat(B(0xbb), D(0xeeee0000 | (uint)n), B(0xf4)), 0, c.Mem, CodeLin + 0x200 + n * 16, 6);
        return (c, bus);
    }
    private static Ran Pm(byte[] code, Action<I386>? setup = null)
    {
        var (c, bus) = MakePm();
        setup?.Invoke(c);
        return Go(c, bus, code);
    }
    private static readonly byte[] Ltr18 = Cat(B(0xb8), D(0x18), B(0x0f, 0x00, 0xd8));   // MOV EAX,18h; LTR AX
    private static byte[] JmpFar(uint sel) => Cat(B(0xea), D(0), B((byte)sel, 0));

    private sealed record Cell(string Id, string Group, bool Control, string Rule, Func<(bool pass, string seen)> Run, string? Mut = null);

    /// <summary>Gates 0-19 to the landing pads (EBX = EEEE00nn; HLT).</summary>
    private static void Gates(I386 c) { for (int n = 0; n < 20; n++) Gate(c, n, CodeLin + 0x200 + (uint)n * 16); }

    /// <summary>Paging on: page directory 4000h, one page table 5000h identity-mapping 0-4 MB (present, writable, user), except page
    /// 20000h (read-only) and page 21000h (not present). CR0.WP on.</summary>
    private static void Paging(I386 c)
    {
        Put32(c, 0x4000, 0x5000 | 7);
        for (uint p = 0; p < 1024; p++) Put32(c, 0x5000 + p * 4, (p << 12) | 7);
        Put32(c, 0x5000 + 0x20 * 4, 0x20000 | 5);
        Put32(c, 0x5000 + 0x21 * 4, 0);
        c.Cr3 = 0x4000; c.Cr0 |= 0x80010000;
    }

    /// <summary>FNINIT; FLDCW [200h]; FLD1; FLD qword [210h] (3.0); FDIVP; then <paramref name="tail"/>.</summary>
    private static Ran Third(ushort cw, byte[] tail) => Real(Cat(B(0xdb, 0xe3, 0xd9, 0x2e, 0x00, 0x02, 0xd9, 0xe8, 0xdd, 0x06, 0x10, 0x02, 0xde, 0xf9), tail), c =>
    {
        c.Mem[CodeLin + 0x200] = (byte)cw; c.Mem[CodeLin + 0x201] = (byte)(cw >> 8);
        BitConverter.GetBytes(3.0).CopyTo(c.Mem, CodeLin + 0x210);
    });

    private static List<Cell> Cells() => new()
    {
        // ---------------- debug: single step, INT1, the debug registers ----------------
        new("dbg.tf", "debug", false, "EFLAGS.TF set by POPF: #DB after the next instruction, pushed IP = the one after it", () =>
        {
            var r = Real(B(0x9c, 0x58, 0x0d, 0x00, 0x01, 0x50, 0x9d, 0x90, 0x90));
            uint ip = Get16(r.C, 0x10000 + (r.C.R[4] & 0xffff));
            return (r.Vec == 1 && ip == 8, r.Seen + $", pushed IP {ip:x}");
        }),
        new("dbg.icebp", "debug", false, "opcode F1 (INT1 / ICEBP): #DB", () => { var r = Real(B(0xf1)); return (r.Vec == 1, r.Seen); }),
        new("dbg.exec", "debug", false, "DR0 + DR7.L0 execute breakpoint: #DB before the instruction, DR6.B0 set", () =>
        {
            var r = Real(Cat(B(0x66, 0xb8), D(CodeLin + 19), B(0x0f, 0x23, 0xc0), B(0x66, 0xb8), D(1), B(0x0f, 0x23, 0xf8), B(0x90), B(0x90)));
            uint ip = Get16(r.C, 0x10000 + (r.C.R[4] & 0xffff));
            return (r.Vec == 1 && ip == 19 && (r.C.Dr[6] & 1) != 0, r.Seen + $", pushed IP {ip:x}, DR6 {r.C.Dr[6]:x}");
        }),
        new("dbg.data", "debug", false, "DR0 + DR7 write breakpoint (RW0 = 01): #DB after the store", () =>
        {
            var r = Real(Cat(B(0x66, 0xb8), D(CodeLin + 0x300), B(0x0f, 0x23, 0xc0), B(0x66, 0xb8), D(0x00010001), B(0x0f, 0x23, 0xf8), B(0xa2, 0x00, 0x03), B(0x90)));
            return (r.Vec == 1, r.Seen);
        }),
        new("dbg.dr6bits", "debug", false, "DR6 reads FFFF0FF0h and DR7 reads 400h after writing 0 (fixed bits)", () =>
        {
            var r = Real(B(0x66, 0x31, 0xc0, 0x0f, 0x23, 0xf0, 0x0f, 0x21, 0xf3, 0x0f, 0x23, 0xf8, 0x0f, 0x21, 0xf9));
            return (r.C.R[3] == 0xffff0ff0 && r.C.R[1] == 0x400, r.Seen + $", DR6 {r.C.R[3]:x8} DR7 {r.C.R[1]:x8}");
        }),
        new("dbg.dr4de", "debug", false, "CR4.DE = 1: MOV from DR4 is #UD", () =>
        {
            var r = Real(Cat(B(0x66, 0xb8), D(8), B(0x0f, 0x22, 0xe0), B(0x0f, 0x21, 0xe0)));
            return (r.Vec == 6, r.Seen);
        }),
        new("dbg.gd", "debug", false, "DR7.GD = 1: the next MOV DR is #DB (the debugger's guard)", () =>
        {
            var r = Real(Cat(B(0x66, 0xb8), D(0x2000), B(0x0f, 0x23, 0xf8), B(0x0f, 0x21, 0xc0)));
            return (r.Vec == 1, r.Seen);
        }),
        new("dbg.cpl3", "debug", false, "MOV from a debug register at CPL 3: #GP(0)", () =>
        {
            var r = Pm(Cat(B(0x0f, 0x21, 0xc0), B(0xbb), D(0x12345678)), c => c.Cpl = 3);
            return (r.FirstExc == 13 && r.C.R[3] != 0x12345678, r.Seen + $", EBX {r.C.R[3]:x}");
        }),
        new("dbg.tss_t", "debug", false, "task switch into a TSS with the T bit: #DB before its first instruction", () =>
        {
            var r = Pm(Cat(Ltr18, JmpFar(0x20)), c => { for (int n = 0; n < 20; n++) Gate(c, n, CodeLin + 0x200 + (uint)n * 16); c.Mem[0x3000 + 0x64] = 1; });
            return (r.C.R[3] == 0xeeee0001, r.Seen + $", EBX {r.C.R[3]:x}");
        }),

        // ---------------- exceptions: delivery faults, shutdown ----------------
        new("exc.pm_ud", "exceptions", true, "control: #UD through a 32-bit interrupt gate", () =>
        {
            var r = Pm(B(0x0f, 0x0b), c => { for (int n = 0; n < 20; n++) Gate(c, n, CodeLin + 0x200 + (uint)n * 16); });
            return (r.C.R[3] == 0xeeee0006 && r.Abort == null, r.Seen + $", EBX {r.C.R[3]:x}");
        }),
        new("exc.df", "exceptions", false, "#NP while delivering #GP (gates 13 and 11 not present): #DF through gate 8", () =>
        {
            var r = Pm(Cat(B(0xb8), D(0x30), B(0x8e, 0xe0)), c =>   // MOV FS, AX with a selector past the GDT limit: #GP; gates 13 and 11 are not present
            {
                for (int n = 0; n < 20; n++) Gate(c, n, CodeLin + 0x200 + (uint)n * 16);
                Gate(c, 13, CodeLin + 0x200 + 13 * 16, false); Gate(c, 11, CodeLin + 0x200 + 11 * 16, false);
            });
            return (r.C.R[3] == 0xeeee0008 && r.Abort == null, r.Seen + $", EBX {r.C.R[3]:x}");
        }),
        new("exc.triple", "exceptions", false, "a fault while delivering #DF: shutdown (the machine resets), never a host exception", () =>
        {
            var r = Pm(B(0x0f, 0x0b), c => { c.IdtLimit = 0; });
            return (r.Abort == null, r.Seen);
        }),
        new("exc.rm_idtlimit", "exceptions", false, "real mode, INT 20h past the IDT limit (23h): #GP, itself past the limit: #DF (vector 8)", () =>
        {
            var r = Real(B(0x0f, 0x01, 0x1e, 0x00, 0x04, 0xcd, 0x20), c => { c.Mem[CodeLin + 0x400] = 0x23; });
            return (r.Vec == 8, r.Seen);
        }),

        // ---------------- fetch / decode ----------------
        new("fetch.cslimit", "fetch", false, "real mode: execution running past CS:FFFFh is #GP (no wrap to 0)", () =>
        {
            var r = Real(B(0xea, 0xff, 0xff, 0x00, 0x10), c => { c.Mem[0x1ffff] = 0x90; });
            return (r.Vec == 13, r.Seen);
        }),
        new("fetch.len15", "fetch", false, "an instruction longer than 15 bytes (15 prefixes + NOP): #GP", () =>
        {
            var r = Real(Cat(Enumerable.Repeat((byte)0x66, 15).ToArray(), B(0x90)));
            return (r.Vec == 13, r.Seen);
        }),

        // ---------------- fault restart ----------------
        new("restart.popad", "restart", false, "POPAD faulting on its 4th read (#SS): no register changed", () =>
        {
            var r = Real(Cat(B(0x66, 0xbf), D(0x11111111), B(0x66, 0x61)), c => { c.R[4] = 0xfff2; for (uint a = 0x1fff2; a < 0x20000; a++) c.Mem[a] = 0xaa; });
            return (r.Vec == 12 && r.C.R[7] == 0x11111111, r.Seen + $", EDI {r.C.R[7]:x8}");
        }),
        new("restart.movs", "restart", true, "control: REP MOVSW faulting on its 2nd store (#GP): CX, SI, DI at that iteration", () =>
        {
            var r = Real(B(0xb9, 0x04, 0x00, 0xbe, 0x00, 0x05, 0xbf, 0xfd, 0xff, 0xf3, 0xa5));
            return (r.Vec == 13 && (r.C.R[1] & 0xffff) == 3 && (r.C.R[7] & 0xffff) == 0xffff && (r.C.R[6] & 0xffff) == 0x502, r.Seen + $", CX {r.C.R[1] & 0xffff:x} SI {r.C.R[6] & 0xffff:x} DI {r.C.R[7] & 0xffff:x}");
        }),

        // ---------------- control registers, privilege ----------------
        new("cr.pg_nope", "control", false, "MOV CR0 with PG = 1 and PE = 0: #GP(0)", () =>
        {
            var r = Real(Cat(B(0x0f, 0x20, 0xc0), B(0x66, 0x0d), D(0x80000000), B(0x0f, 0x22, 0xc0)));
            return (r.Vec == 13, r.Seen);
        }),
        new("cr.cr0_cpl3", "control", true, "control: MOV CR0 at CPL 3 is #GP(0)", () =>
        {
            var r = Pm(Cat(B(0x0f, 0x20, 0xc0), B(0x0f, 0x22, 0xc0), B(0xbb), D(0x12345678)), c => c.Cpl = 3);
            return (r.FirstExc == 13 && r.C.R[3] != 0x12345678, r.Seen);
        }),
        new("cr.cr4_p2bits", "control", false, "fidelity: CR4.VME | PSE | PGE (bits a real Pentium II has) are accepted", () =>
        {
            var r = Real(Cat(B(0x66, 0xb8), D(0x91), B(0x0f, 0x22, 0xe0)));
            return (r.Vec < 0 && r.Exc.Count == 0, r.Seen);
        }),
        new("priv.ac", "control", false, "CR0.AM + EFLAGS.AC at CPL 3: an unaligned dword read is #AC", () =>
        {
            var r = Pm(Cat(B(0xa1), D(CodeLin + 0x201), B(0xbb), D(0x12345678)), c => { c.Cpl = 3; c.Cr0 |= 0x40000; c.Flags |= 0x40000; });
            return (r.FirstExc == 17, r.Seen);
        }),

        // ---------------- task switches ----------------
        new("task.jmp", "tasks", true, "control: JMP to an available 32-bit TSS switches tasks (TR, busy bits, CR0.TS, the new EIP)", () =>
        {
            var r = Pm(Cat(Ltr18, JmpFar(0x20)));
            bool busyNew = (r.C.Mem[0x800 + 0x20 + 5] & 2) != 0, busyOld = (r.C.Mem[0x800 + 0x18 + 5] & 2) != 0;
            return (r.C.R[3] == 0xcafe0001 && r.C.SegSel[I386.SEG_TR] == 0x20 && busyNew && !busyOld && (r.C.Cr0 & 8) != 0 && r.Abort == null, r.Seen + $", EBX {r.C.R[3]:x} TR {r.C.SegSel[I386.SEG_TR]:x} busy new/old {busyNew}/{busyOld}");
        }),
        new("task.ltr_busy", "tasks", false, "LTR marks the TSS descriptor busy (type 9 -> B)", () =>
        {
            var r = Pm(Ltr18);
            return ((r.C.Mem[0x800 + 0x18 + 5] & 2) != 0, r.Seen + $", access byte {r.C.Mem[0x800 + 0x18 + 5]:x2}");
        }),
        new("task.ltr_type", "tasks", false, "LTR with a data segment selector: #GP(selector)", () =>
        {
            var r = Pm(Cat(B(0xb8), D(0x10), B(0x0f, 0x00, 0xd8), B(0xbb), D(0x12345678)), c => { for (int n = 0; n < 20; n++) Gate(c, n, CodeLin + 0x200 + (uint)n * 16); });
            return (r.FirstExc == 13 && r.Exc[0].err == 0x10, r.Seen);
        }),
        new("seg.accessed", "tasks", false, "loading DS sets the descriptor's accessed bit in the GDT", () =>
        {
            var r = Pm(Cat(B(0xb8), D(0x10), B(0x8e, 0xd8)));
            return ((r.C.Mem[0x800 + 0x10 + 5] & 1) != 0, r.Seen + $", access byte {r.C.Mem[0x800 + 0x10 + 5]:x2}");
        }),
        new("task.busy", "tasks", false, "JMP to a busy TSS (the current one): #GP(selector)", () =>
        {
            var r = Pm(Cat(Ltr18, JmpFar(0x18)));
            return (r.FirstExc == 13 && r.Exc[0].err == 0x18, r.Seen);
        }),
        new("task.limit", "tasks", false, "JMP to a TSS whose limit is under 67h: #TS(selector)", () =>
        {
            var r = Pm(Cat(Ltr18, JmpFar(0x28)));
            return (r.FirstExc == 10 && r.Exc[0].err == 0x28, r.Seen);
        }),

        // ---------------- x87 ----------------
        new("x87.pc24", "x87", false, "precision control 24 bits: 1 / 3 = 3FD5555560000000h as a double", () =>
        {
            var r = Third(0x007f, B(0xdd, 0x1e, 0x20, 0x02));
            ulong v = BitConverter.ToUInt64(r.C.Mem, (int)CodeLin + 0x220);
            return (v == 0x3FD5555560000000UL, r.Seen + $", got {v:x16}");
        }),
        new("x87.pc64", "x87", false, "precision control 64 bits: 1 / 3 keeps a 64-bit significand (AAAAAAAAAAAAAAABh)", () =>
        {
            var r = Third(0x037f, B(0xdb, 0x3e, 0x30, 0x02));
            ulong v = BitConverter.ToUInt64(r.C.Mem, (int)CodeLin + 0x230);
            return (v == 0xAAAAAAAAAAAAAAABUL, r.Seen + $", got {v:x16}");
        }),
        new("x87.rcup", "x87", false, "rounding control up (53 bits): 1 / 3 = 3FD5555555555556h", () =>
        {
            var r = Third(0x0a7f, B(0xdd, 0x1e, 0x20, 0x02));
            ulong v = BitConverter.ToUInt64(r.C.Mem, (int)CodeLin + 0x220);
            return (v == 0x3FD5555555555556UL, r.Seen + $", got {v:x16}");
        }),
        new("x87.pe", "x87", false, "1 / 3 sets the precision flag (FSW.PE)", () =>
        {
            var r = Third(0x037f, B(0xdd, 0x3e, 0x40, 0x02));
            uint sw = Get16(r.C, CodeLin + 0x240);
            return ((sw & 0x20) != 0, r.Seen + $", FSW {sw:x4}");
        }),
        new("x87.de", "x87", false, "FLD of a denormal double sets the denormal flag (FSW.DE)", () =>
        {
            var r = Real(B(0xdb, 0xe3, 0xdd, 0x06, 0x10, 0x02, 0xdd, 0x3e, 0x40, 0x02), c => BitConverter.GetBytes(1UL).CopyTo(c.Mem, CodeLin + 0x210));
            uint sw = Get16(r.C, CodeLin + 0x240);
            return ((sw & 0x02) != 0, r.Seen + $", FSW {sw:x4}");
        }),
        new("x87.stack", "x87", true, "control: FLD onto a full stack sets IE + SF + C1 (stack overflow)", () =>
        {
            var r = Real(Cat(B(0xdb, 0xe3), Enumerable.Repeat(B(0xd9, 0xe8), 9).SelectMany(x => x).ToArray(), B(0xdd, 0x3e, 0x40, 0x02)));
            uint sw = Get16(r.C, CodeLin + 0x240);
            return ((sw & 0x241) == 0x241, r.Seen + $", FSW {sw:x4}");
        }),

        // ---------------- W1: NT strictness (error codes, #DF task gate, RF, TSC, CPUID) ----------------
        new("exc.pf_err_w", "errcodes", false, "#PF on a write to a read-only page with CR0.WP at CPL 0: error code 3 (P | W), CR2 = the address", () =>
        {
            var r = Pm(Cat(B(0xa3), D(0x20004)), c => { Gates(c); Paging(c); });
            return (r.FirstExc == 14 && r.Exc[0].err == 3 && r.C.Cr2 == 0x20004 && r.C.R[3] == 0xeeee000e, r.Seen + $", err {(r.Exc.Count > 0 ? r.Exc[0].err : 0):x} CR2 {r.C.Cr2:x}");
        }, "pf_err_nowrite"),
        new("exc.pf_err_u", "errcodes", false, "#PF on a user read of a not-present page: error code 4 (U, not P)", () =>
        {
            var r = Pm(Cat(B(0xa1), D(0x21000)), c => { Gates(c); Paging(c); c.Cpl = 3; });
            return (r.FirstExc == 14 && r.Exc[0].err == 4 && r.C.Cr2 == 0x21000, r.Seen + $", err {(r.Exc.Count > 0 ? r.Exc[0].err : 0):x} CR2 {r.C.Cr2:x}");
        }, "pf_err_nouser"),
        new("exc.gp_err", "errcodes", false, "MOV DS with a selector past the GDT limit: #GP(selector)", () =>
        {
            var r = Pm(Cat(B(0xb8), D(0x48), B(0x8e, 0xd8)), Gates);
            return (r.FirstExc == 13 && r.Exc[0].err == 0x48 && r.C.R[3] == 0xeeee000d, r.Seen + $", err {(r.Exc.Count > 0 ? r.Exc[0].err : 0):x}");
        }, "segerr_zero"),
        new("exc.np_err", "errcodes", false, "MOV DS with a not-present data descriptor: #NP(selector)", () =>
        {
            var r = Pm(Cat(B(0xb8), D(0x30), B(0x8e, 0xd8)), c => { Gates(c); Desc(c, 0x30, 0, 0xfffff, 0x12, 0xc); c.GdtLimit = 0x3f; });
            return (r.FirstExc == 11 && r.Exc[0].err == 0x30 && r.C.R[3] == 0xeeee000b, r.Seen + $", err {(r.Exc.Count > 0 ? r.Exc[0].err : 0):x}");
        }, "segerr_zero"),
        new("exc.ss_err", "errcodes", false, "MOV SS with a not-present stack descriptor: #SS(selector)", () =>
        {
            var r = Pm(Cat(B(0xb8), D(0x38), B(0x8e, 0xd0)), c => { Gates(c); Desc(c, 0x38, 0, 0xfffff, 0x12, 0xc); c.GdtLimit = 0x3f; });
            return (r.FirstExc == 12 && r.Exc[0].err == 0x38 && r.C.R[3] == 0xeeee000c, r.Seen + $", err {(r.Exc.Count > 0 ? r.Exc[0].err : 0):x}");
        }, "segerr_zero"),
        new("exc.df_err", "exceptions", false, "#DF pushes error code 0 and the faulting EIP; #GP / #NP pair as in exc.df", () =>
        {
            var r = Pm(Cat(B(0xb8), D(0x30), B(0x8e, 0xe0)), c => { Gates(c); Gate(c, 13, 0, false); Gate(c, 11, 0, false); });
            uint esp = r.C.R[4];
            return (r.C.R[3] == 0xeeee0008 && Get32(r.C, esp) == 0 && Get32(r.C, esp + 4) == CodeLin + 5, r.Seen + $", [esp] {Get32(r.C, esp):x} [esp+4] {Get32(r.C, esp + 4):x}");
        }, "df_err_one"),
        new("exc.df_taskgate", "exceptions", false, "NT's #DF: gate 8 is a task gate (TSS B): the double fault runs in its own task", () =>
        {
            var r = Pm(Cat(Ltr18, B(0xb8), D(0x30), B(0x8e, 0xe0)), c =>
            {
                Gates(c); Gate(c, 13, 0, false); Gate(c, 11, 0, false);
                Put32(c, 0x1000 + 8 * 8, 0x20u << 16); Put32(c, 0x1000 + 8 * 8 + 4, 0x8500);
            });
            return (r.C.R[3] == 0xcafe0001 && r.C.SegSel[I386.SEG_TR] == 0x20 && r.Abort == null, r.Seen + $", EBX {r.C.R[3]:x} TR {r.C.SegSel[I386.SEG_TR]:x}");
        }, "no_df"),
        new("exc.restore", "exceptions", false, "a delivery that faults leaves no trace: CPL 3 #UD into a ring-0 gate whose TSS stack (SS0 = a 4 KB segment, ESP0 = 10h) faults; #SS twice -> #DF -> shutdown, ESP / SS still the ring-3 ones", () =>
        {
            uint ss0 = 0;
            var r = Pm(B(0x0f, 0x0b), c =>
            {
                Gates(c); Desc(c, 0x38, 0, 0xfff, 0x92, 0x4); c.GdtLimit = 0x3f;
                c.SegSel[I386.SEG_TR] = 0x18; c.SegBase[I386.SEG_TR] = 0x2000; c.SegLimit[I386.SEG_TR] = 0x67; c.SegFlags[I386.SEG_TR] = 0x89;
                Put32(c, 0x2004, 0x10); Put32(c, 0x2008, 0x38);
                c.Cpl = 3; ss0 = c.SegSel[I386.SEG_SS];
            });
            return (r.C.InShutdown && r.C.R[4] == 0x9000 && r.C.SegSel[I386.SEG_SS] == ss0, r.Seen + $", shutdown {r.C.InShutdown}, ESP {r.C.R[4]:x} SS {r.C.SegSel[I386.SEG_SS]:x}");
        }, "no_restore"),
        new("dbg.rf", "debug", false, "execute breakpoint, handler sets RF in the pushed EFLAGS and IRETs: the instruction runs once, one #DB", () =>
        {
            // MOV EAX, target; MOV DR0, EAX; MOV EAX, 1; MOV DR7, EAX; target: NOP; MOV EBX, 5555h; HLT. Gate 1 -> 10400h: OR dword [ESP+8], 10000h; IRETD
            var code = Cat(B(0xb8), D(CodeLin + 16), B(0x0f, 0x23, 0xc0), B(0xb8), D(1), B(0x0f, 0x23, 0xf8), B(0x90), B(0xbb), D(0x5555));
            var r = Pm(code, c => { Gates(c); Gate(c, 1, CodeLin + 0x400); Array.Copy(B(0x81, 0x4c, 0x24, 0x08, 0x00, 0x00, 0x01, 0x00, 0xcf), 0, c.Mem, CodeLin + 0x400, 9); });
            int dbs = r.Exc.Count(e => e.no == 1);
            return (r.C.R[3] == 0x5555 && dbs == 1, r.Seen + $", EBX {r.C.R[3]:x}, #DB x{dbs}");
        }, "no_rf"),
        new("dbg.tf_int", "debug", false, "TF set, then INT 5: no single-step trap after INT n (the handler starts with TF clear)", () =>
        {
            var r = Real(B(0x9c, 0x58, 0x0d, 0x00, 0x01, 0x50, 0x9d, 0xcd, 0x05));
            return (r.Vec == 5, r.Seen);
        }, "tf_after_int"),
        new("tsc.tsd", "tsc", false, "CR4.TSD at CPL 3: RDTSC is #GP(0)", () =>
        {
            var r = Pm(Cat(B(0x0f, 0x31), B(0xbb), D(0x12345678)), c => { Gates(c); c.Cr4 |= 4; c.Cpl = 3; });
            return (r.FirstExc == 13 && r.Exc[0].err == 0 && r.C.R[3] != 0x12345678, r.Seen);
        }, "no_tsd"),
        new("tsc.cpl0", "tsc", false, "CR4.TSD at CPL 0: RDTSC runs; two reads 3 instructions apart increase", () =>
        {
            var r = Pm(Cat(B(0x0f, 0x31), B(0x89, 0xc6), B(0x90), B(0x0f, 0x31), B(0x29, 0xf0)), c => { Gates(c); c.Cr4 |= 4; });
            return (r.Exc.Count == 0 && (int)r.C.R[0] > 0, r.Seen + $", delta {(int)r.C.R[0]}");
        }, "tsc_frozen"),
        new("cpuid.p3", "cpuid", false, "the NT machine's CPUID: GenuineIntel, max leaf 2, family 6 model 8, EDX TSC + DE + CX8 + SEP + CMOV + FXSR + SSE", () =>
        {
            var r = Real(Cat(B(0x66, 0x31, 0xc0, 0x0f, 0xa2, 0x66, 0x89, 0xc6, 0x66, 0x89, 0xdf), B(0x66, 0xb8), D(1), B(0x0f, 0xa2)));
            uint need = 0x4 | 0x10 | 0x100 | 0x800 | 0x8000 | 0x1000000 | 0x2000000;
            return (r.C.R[6] == 2 && r.C.R[7] == 0x756e6547 && (r.C.R[0] & 0xff0) == 0x680 && (r.C.R[2] & need) == need, r.Seen + $", max {r.C.R[6]} sig {r.C.R[0]:x} edx {r.C.R[2]:x}");
        }, "cpuid_p2"),
    };

    private static readonly Dictionary<string, string> OldMut = new()
    {
        ["dbg.tf"] = "no_tf", ["dbg.icebp"] = "no_icebp", ["dbg.exec"] = "no_execbp", ["dbg.data"] = "no_databp", ["dbg.dr6bits"] = "no_dr6bits",
        ["dbg.dr4de"] = "no_dr4de", ["dbg.gd"] = "no_gd", ["dbg.cpl3"] = "no_drcpl", ["dbg.tss_t"] = "no_tbit", ["exc.df"] = "no_df",
        ["exc.triple"] = "no_shutdown", ["exc.rm_idtlimit"] = "no_rm_idtlimit", ["task.ltr_busy"] = "no_ltrbusy", ["task.ltr_type"] = "no_ltrtype",
        ["task.busy"] = "no_tsbusy", ["task.limit"] = "no_tslimit", ["cr.pg_nope"] = "no_pgpe", ["seg.accessed"] = "no_accessed",
    };

    public static int Run(string[] args)
    {
        string? json = null, only = null;
        if (args.Contains("--nt")) Model = CpuModel.PentiumIIINt;
        if (args.Contains("--mutants")) return RunMutants(args);
        for (int i = 1; i < args.Length - 1; i++) { if (args[i] == "--json") json = args[i + 1]; if (args[i] == "--only") only = args[i + 1]; }
        var pick = only?.Split(',').ToHashSet();
        var rows = new List<string>(); int pass = 0, total = 0, ctlFail = 0, ctl = 0;
        foreach (var cell in Cells())
        {
            if (pick != null && !pick.Contains(cell.Id)) continue;
            bool ok; string seen;
            try { (ok, seen) = cell.Run(); } catch (Exception e) { ok = false; seen = "probe threw " + e.GetType().Name + ": " + e.Message; }
            if (cell.Control) { ctl++; if (!ok) ctlFail++; } else { total++; if (ok) pass++; }
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {(cell.Control ? "ctl " : "    ")}{cell.Id,-16} {cell.Rule}  ||  {seen}");
            rows.Add($"  {{\"id\": \"{cell.Id}\", \"group\": \"{cell.Group}\", \"control\": {(cell.Control ? "true" : "false")}, \"pass\": {(ok ? "true" : "false")}, \"rule\": \"{cell.Rule.Replace("\"", "'")}\", \"seen\": \"{seen.Replace("\\", "/").Replace("\"", "'")}\"}}");
        }
        Console.WriteLine($"x86strict: {pass} of {total} strict cells pass; controls {ctl - ctlFail} of {ctl}");
        if (json != null) File.WriteAllText(json, "{\"pass\": " + pass + ", \"total\": " + total + ", \"controls\": " + ctl + ", \"controlFails\": " + ctlFail + ", \"cells\": [\n" + string.Join(",\n", rows) + "\n]}\n");
        return ctlFail == 0 ? 0 : 1;
    }

    /// <summary>--nt --mutants: every strict cell that passes clean must FAIL with its own mutant (I386.StrictMutant). Exit 1 if a mutant survives.</summary>
    private static int RunMutants(string[] args)
    {
        int killed = 0, total = 0, survived = 0;
        foreach (var cell in Cells())
        {
            string? mut = cell.Mut ?? (OldMut.TryGetValue(cell.Id, out var m) ? m : null);
            if (mut == null) continue;
            Mutant = 0;
            bool clean; try { clean = cell.Run().pass; } catch { clean = false; }
            if (!clean) { Console.WriteLine($"SKIP {cell.Id,-16} fails clean (no mutant test)"); continue; }
            Mutant = Array.IndexOf(I386.StrictMutants, mut);
            bool ok; string seen;
            try { (ok, seen) = cell.Run(); } catch (Exception e) { ok = false; seen = "threw " + e.GetType().Name; }
            Mutant = 0;
            total++;
            if (!ok) killed++; else survived++;
            Console.WriteLine($"{(ok ? "SURVIVED" : "KILLED  ")} {cell.Id,-16} mutant {mut,-16} ||  {seen}");
        }
        Console.WriteLine($"x86strict mutants: {killed} of {total} killed, {survived} survived");
        return survived == 0 ? 0 : 1;
    }
}
