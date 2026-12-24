// x64 megasprint, lane L3 (runtime): the native x64 backend's RUNTIME SKELETON. Nothing in the core calls it yet (lane L2 wires
// X86_BACKEND=il|x64, default il), so every hash is as before. Native code was approved by the user on 2026-12-21 ("Yes, approve
// native x64": "M2 and later can generate and run native code, behind X86_BACKEND=x64, with IL staying the default.").
//
// Owner: lane L3. Lanes L4-L7 write their emitters in their own partial files (X64Backend.Alu.cs / .Mem.cs / .Flow.cs / .Fpu.cs) and
// only CALL what is here; what they need changed here goes to L3 as a request (C:/BrokenNes-work/x64sprint/reports/L3.md).
//
// What is in this file, top to bottom:
//   X64R / X64Cc / X64Alu / X64Sh / X64M   registers, condition codes, operand shapes
//   X64Asm          the shared encoder: one growable buffer, labels, rel32 relocations against the final address, patchable links
//   X64Map          the register map (which host register holds what) and the frame the entry stub makes
//   X64Layout       the offsets in the pinned CPU state block the entry stub loads pointer registers from (lane L1 fills it in)
//   X64Arena        the code arena: W^X (two views of one section: a writable one and an executable one; or one view whose pages are
//                   flipped RW <-> RX), FlushInstructionCache, a bump allocator with free lists
//   X64Runtime      arena + unwind tables (RtlAddFunctionTable) + entry / exit stubs + the exit-code dispatcher (Run)
//   X64Rt           the process-wide runtime, its LOUD kill switch, X86_X64DENY, counters
//   I386.X64Backend the IJitBackend (lane L2's seam): Compile / Run / Release over the above; emitters register per DEntry Kind
//   I386.X64SelfTest the tests of all of it (tools/x64rt runs them)
//
// THE FRAME. Every block runs in ONE frame, made by the entry stub and undone by the exit stub; blocks are fragments that jump to each
// other (native chaining) and to the exit stub, so a block never has a prologue of its own:
//     entry stub (rcx = state block, rdx = code address, r8 = exit record):
//         push rbx, rbp, rsi, rdi, r12, r13, r14, r15; sub rsp, 0x38      (rsp is 16-aligned after it; [rsp..rsp+31] = the shadow
//         mov [rsp+0x20], r8; mov rbx, rcx; (load the X64Layout pointers)   space of any helper a block calls)
//         jmp rdx
//     a block leaves with: eax = exit code, rdx = arg0, r8 = arg1; jmp exit stub
//     exit stub: store rdx / r8 in the exit record; add rsp, 0x38; pop ...; ret
// RULES FOR BLOCK CODE (they keep the unwind information true at every instruction, so crash dumps, debuggers and profilers see a
// real stack): never change rsp (no push / pop / sub rsp / ret in a block: the guest's stack is guest memory); a helper is called
// with `call` only (X64Asm.CallAbs64), with its arguments in rcx / rdx / r8 / r9; xmm6-xmm15 are callee-saved and NOT saved by the
// entry stub (use xmm0-xmm5); rbx and the X64Layout pointer registers are not to be overwritten.
//
// EXIT CODES. 0..15 are terminal: the dispatcher returns them as they are (the backend uses JitFn's own values there: FAIL 0, OK 1,
// JIT_DECLINE 3, JIT_END 4). 16..255 are services: the dispatcher calls the handler registered for that code in C# (no managed frame
// under a native one, no managed exception across one) and re-enters at the address the handler returns, or stops with the
// terminal code the handler put in the record.
//
// SWITCHES (all read once; none changes anything unless a caller starts the runtime, which nothing in the core does yet):
//   X86_X64ARENA=<MB>      arena size, default 64, 1..1024 (rel32 reach and the unwind table's RVAs need it under 2 GB)
//   X86_X64WX=dual|flip    dual (default): two views, any thread may install code. flip: one view, pages flipped RW <-> RX under
//                          the arena's gate: a lock that a thread also holds while it runs native code (X64Runtime.EnterGated), so
//                          no page is flipped under running code and any thread may install (lane CORE VERIFY: before, a write was
//                          allowed to the thread that STARTED the runtime, which with background compiling is not the thread that
//                          runs the code: StarCraft died with an access violation and the process hung)
//   X86_X64DENY=<list>     forms sent back to IL / the interpreter (see X64Rt.Deny); every hit is counted
//   X86_X64KILL=1          the kill switch by hand: the backend refuses to start, loudly
//   X86_X64FAIL=<stage>    test only: make the start fail at reserve | commit | map | protect | unwind | probe
//   X86_X64MXCSR=1         the entry stub saves MXCSR and loads 0x1F80, the exit stub restores it (lane L7's choice; default off)
// No silent fallback: when the arena cannot start (CFG / ACG / antivirus, not Windows x64, the kill switch) X64Rt says so LOUDLY once
// on stderr, counts it, and the backend reports Available = false with the reason; the front-end stays on IL and reports it.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86;

/// <summary>The x64 general registers, by encoding number.</summary>
internal enum X64R : byte { RAX = 0, RCX, RDX, RBX, RSP, RBP, RSI, RDI, R8, R9, R10, R11, R12, R13, R14, R15 }

/// <summary>Condition codes, by encoding number (Jcc = 0F 80+cc, SETcc = 0F 90+cc, CMOVcc = 0F 40+cc).</summary>
internal enum X64Cc : byte { O = 0, NO, B, AE, E, NE, BE, A, S, NS, P, NP, L, GE, LE, G }

/// <summary>The eight ALU operations, by their /n and opcode-row number.</summary>
internal enum X64Alu : byte { Add = 0, Or, Adc, Sbb, And, Sub, Xor, Cmp }

/// <summary>Shifts and rotates, by their /n.</summary>
internal enum X64Sh : byte { Rol = 0, Ror, Rcl, Rcr, Shl, Shr, Sal6, Sar }

/// <summary>A memory operand: [Base + Index * Scale + Disp]. Index is never RSP.</summary>
internal readonly struct X64M
{
    public readonly X64R Base, Index; public readonly byte Scale; public readonly int Disp; public readonly bool HasIndex;
    public X64M(X64R b, int disp = 0) { Base = b; Index = 0; Scale = 1; Disp = disp; HasIndex = false; }
    public X64M(X64R b, X64R index, int scale, int disp = 0)
    {
        if (index == X64R.RSP) throw new ArgumentException("x64: rsp cannot be an index");
        if (scale != 1 && scale != 2 && scale != 4 && scale != 8) throw new ArgumentException("x64: scale");
        Base = b; Index = index; Scale = (byte)scale; Disp = disp; HasIndex = true;
    }
}

/// <summary>
/// The shared encoder. Sizes are in bytes (1, 2, 4, 8). Code is position independent until <see cref="Relocate"/>: jumps and calls to
/// labels are resolved in the buffer, jumps and calls to absolute addresses (the exit stub, another block) are rel32 relocations
/// resolved against the address the arena gave. Not thread safe: one per Compile.
/// </summary>
internal sealed class X64Asm
{
    private byte[] _b = new byte[256];
    private int _n;
    private readonly List<int> _labels = new();                                   // label -> position, or -1
    private readonly List<(int At, int Label, bool Short)> _fix = new();          // rel8 / rel32 to a label
    private readonly List<(int At, long Target)> _rel = new();                    // rel32 to an absolute address
    private bool _relocated;

    public int Length => _n;
    public ReadOnlySpan<byte> Span => _b.AsSpan(0, _n);
    public void Reset() { _n = 0; _labels.Clear(); _fix.Clear(); _rel.Clear(); _relocated = false; }
    /// <summary>A point to come back to (lane core: a handler that gave up after writing some code): everything emitted, every label made
    /// and every relocation recorded after <see cref="Mark"/> is dropped by <see cref="Rewind"/>. A label made BEFORE the mark must not have
    /// been bound after it.</summary>
    public readonly record struct Mk(int N, int Labels, int Fix, int Rel);
    public Mk Mark() => new(_n, _labels.Count, _fix.Count, _rel.Count);
    public void Rewind(Mk m)
    {
        for (int i = 0; i < m.Labels; i++) if (_labels[i] > m.N) throw new InvalidOperationException("x64: rewind over a label bound after the mark");
        _n = m.N; _labels.RemoveRange(m.Labels, _labels.Count - m.Labels); _fix.RemoveRange(m.Fix, _fix.Count - m.Fix); _rel.RemoveRange(m.Rel, _rel.Count - m.Rel);
    }

    // ---- raw
    public void Byte(int v) { if (_n == _b.Length) Array.Resize(ref _b, _b.Length * 2); _b[_n++] = (byte)v; }
    public void I16(int v) { Byte(v); Byte(v >> 8); }
    public void I32(int v) { Byte(v); Byte(v >> 8); Byte(v >> 16); Byte(v >> 24); }
    public void I64(long v) { I32((int)v); I32((int)(v >> 32)); }
    /// <summary>Overwrite 4 bytes already emitted (a table slot, a length).</summary>
    public void Set32(int at, int v) => BitConverter.TryWriteBytes(_b.AsSpan(at, 4), v);
    private void Imm(int size, long v) { if (size == 1) Byte((int)v); else if (size == 2) I16((int)v); else I32((int)v); }
    private static bool Fits8(long v) => v == (sbyte)v;
    private static bool Fits32(long v) => v == (int)v;
    private static void Sz(int size) { if (size != 1 && size != 2 && size != 4 && size != 8) throw new ArgumentException("x64: operand size " + size); }

    // ---- prefix / opcode / ModRM
    private void Prefix(int size, int reg, int idx, int b, bool bare, int mand)
    {
        Sz(size);
        if (mand != 0) Byte(mand);
        if (size == 2) Byte(0x66);
        int rex = (size == 8 ? 8 : 0) | (reg >> 3 & 1) << 2 | (idx >> 3 & 1) << 1 | (b >> 3 & 1);
        if (rex != 0 || bare) Byte(0x40 | rex);
    }
    private void Opc(int opc) { if (opc > 0xFFFF) Byte(opc >> 16); if (opc > 0xFF) Byte(opc >> 8); Byte(opc); }
    private static bool Lo8(int r) => r >= 4 && r < 8;   // spl / bpl / sil / dil need a REX prefix as byte registers

    /// <summary>opcode /r with a register in rm. reg8 / rm8: that field is a BYTE register (not a /n, not a wider one).</summary>
    public void RR(int size, int opc, int reg, int rm, bool reg8 = false, bool rm8 = false, int mand = 0)
    {
        Prefix(size, reg, 0, rm, reg8 && Lo8(reg) || rm8 && Lo8(rm), mand); Opc(opc); Byte(0xC0 | (reg & 7) << 3 | rm & 7);
    }
    /// <summary>opcode /r with a memory operand.</summary>
    public void RM(int size, int opc, int reg, in X64M m, bool reg8 = false, int mand = 0)
    {
        Prefix(size, reg, m.HasIndex ? (int)m.Index : 0, (int)m.Base, reg8 && Lo8(reg), mand); Opc(opc); ModRmMem(reg, m);
    }
    private void ModRmMem(int reg, in X64M m)
    {
        int b = (int)m.Base & 7, r = (reg & 7) << 3;
        int mod = m.Disp == 0 && b != 5 ? 0 : Fits8(m.Disp) ? 1 : 2;   // (rbp / r13 as a base always carry a displacement)
        if (!m.HasIndex && b != 4) Byte(mod << 6 | r | b);
        else
        {
            int ss = m.Scale == 8 ? 3 : m.Scale == 4 ? 2 : m.Scale == 2 ? 1 : 0;
            Byte(mod << 6 | r | 4); Byte(ss << 6 | (m.HasIndex ? (int)m.Index & 7 : 4) << 3 | b);   // (rsp / r12 as a base need the SIB byte)
        }
        if (mod == 1) Byte(m.Disp); else if (mod == 2) I32(m.Disp);
    }

    // ---- the legacy byte registers (no REX prefix): 0..3 = AL CL DL BL, 4..7 = AH CH DH BH. These are the GUEST's 8-bit register numbers,
    // and with the identity map (X64Map) the host's too, so a guest 8-bit register-register form is re-encoded as it is.
    /// <summary>opcode /r, both operands legacy byte registers (reg may also be a /n).</summary>
    public void RRb(int opc, int reg, int rm) { if ((reg | rm) >> 3 != 0) throw new ArgumentException("x64: legacy byte register 0..7"); Opc(opc); Byte(0xC0 | (reg & 7) << 3 | rm & 7); }
    /// <summary>opcode /r, a legacy byte register with a memory operand that needs no REX prefix (base and index below r8), else throws.</summary>
    public void RMb(int opc, int reg, in X64M m)
    {
        if (reg >> 3 != 0 || (int)m.Base >= 8 || m.HasIndex && (int)m.Index >= 8) throw new ArgumentException("x64: a legacy byte register form cannot carry a REX prefix");
        Opc(opc); ModRmMem(reg, m);
    }
    /// <summary>xchg low, high of guest register 0..3 (AL/AH ... BL/BH): no flags.</summary>
    public void XchgLH(int r) { if (r >> 2 != 0) throw new ArgumentException("x64: register 0..3"); Byte(0x86); Byte(0xC0 | (r + 4) << 3 | r); }

    // ---- moves
    public void MovRR(int size, X64R dst, X64R src) => RR(size, size == 1 ? 0x88 : 0x89, (int)src, (int)dst, size == 1, size == 1);
    public void MovRM(int size, X64R dst, in X64M m) => RM(size, size == 1 ? 0x8A : 0x8B, (int)dst, m, size == 1);
    public void MovMR(int size, in X64M m, X64R src) => RM(size, size == 1 ? 0x88 : 0x89, (int)src, m, size == 1);
    /// <summary>mov reg, imm. Size 4 zero-extends into the 64-bit register; size 8 takes the shortest of the three encodings.</summary>
    public void MovRI(int size, X64R dst, long imm)
    {
        int d = (int)dst;
        if (size == 8)
        {
            if (imm == (uint)imm) { Prefix(4, 0, 0, d, false, 0); Byte(0xB8 | d & 7); I32((int)imm); }
            else if (Fits32(imm)) { Prefix(8, 0, 0, d, false, 0); Byte(0xC7); Byte(0xC0 | d & 7); I32((int)imm); }
            else { Prefix(8, 0, 0, d, false, 0); Byte(0xB8 | d & 7); I64(imm); }
        }
        else if (size == 1) { Prefix(1, 0, 0, d, Lo8(d), 0); Byte(0xB0 | d & 7); Byte((int)imm); }
        else { Prefix(size, 0, 0, d, false, 0); Byte(0xB8 | d & 7); Imm(size, imm); }
    }
    /// <summary>mov reg, imm64 always in the 10-byte form (a constant to patch later).</summary>
    public int MovRI64(X64R dst, long imm) { Prefix(8, 0, 0, (int)dst, false, 0); Byte(0xB8 | (int)dst & 7); int at = _n; I64(imm); return at; }
    public void MovMI(int size, in X64M m, int imm) { RM(size, size == 1 ? 0xC6 : 0xC7, 0, m); Imm(size, imm); }
    /// <summary>movzx / movsx: dst of size dsize (2, 4, 8) from a register of size ssize (1, 2).</summary>
    public void MovzxRR(int dsize, X64R dst, int ssize, X64R src) => RR(dsize, ssize == 1 ? 0x0FB6 : 0x0FB7, (int)dst, (int)src, false, ssize == 1);
    public void MovzxRM(int dsize, X64R dst, int ssize, in X64M m) => RM(dsize, ssize == 1 ? 0x0FB6 : 0x0FB7, (int)dst, m);
    public void MovsxRR(int dsize, X64R dst, int ssize, X64R src) => RR(dsize, ssize == 1 ? 0x0FBE : 0x0FBF, (int)dst, (int)src, false, ssize == 1);
    public void MovsxRM(int dsize, X64R dst, int ssize, in X64M m) => RM(dsize, ssize == 1 ? 0x0FBE : 0x0FBF, (int)dst, m);
    /// <summary>movsxd r64, r/m32.</summary>
    public void MovsxdRR(X64R dst, X64R src) => RR(8, 0x63, (int)dst, (int)src);
    public void MovsxdRM(X64R dst, in X64M m) => RM(8, 0x63, (int)dst, m);
    public void Lea(int size, X64R dst, in X64M m) => RM(size, 0x8D, (int)dst, m);
    public void XchgRR(int size, X64R a, X64R b) => RR(size, size == 1 ? 0x86 : 0x87, (int)a, (int)b, size == 1, size == 1);
    public void XchgMR(int size, in X64M m, X64R r) => RM(size, size == 1 ? 0x86 : 0x87, (int)r, m, size == 1);
    public void Bswap(int size, X64R r) { Prefix(size, 0, 0, (int)r, false, 0); Byte(0x0F); Byte(0xC8 | (int)r & 7); }
    public void CmovRR(int size, X64Cc cc, X64R dst, X64R src) => RR(size, 0x0F40 | (int)cc, (int)dst, (int)src);
    public void CmovRM(int size, X64Cc cc, X64R dst, in X64M m) => RM(size, 0x0F40 | (int)cc, (int)dst, m);
    public void SetccR(X64Cc cc, X64R r8) => RR(1, 0x0F90 | (int)cc, 0, (int)r8, false, true);
    public void SetccM(X64Cc cc, in X64M m) => RM(1, 0x0F90 | (int)cc, 0, m);

    // ---- ALU
    public void AluRR(X64Alu op, int size, X64R dst, X64R src) => RR(size, (int)op << 3 | (size == 1 ? 0 : 1), (int)src, (int)dst, size == 1, size == 1);
    public void AluRM(X64Alu op, int size, X64R dst, in X64M m) => RM(size, (int)op << 3 | (size == 1 ? 2 : 3), (int)dst, m, size == 1);
    public void AluMR(X64Alu op, int size, in X64M m, X64R src) => RM(size, (int)op << 3 | (size == 1 ? 0 : 1), (int)src, m, size == 1);
    /// <summary>op reg, imm (the immediate is sign-extended from 32 bits for size 8).</summary>
    public void AluRI(X64Alu op, int size, X64R dst, int imm)
    {
        if (size == 1) { RR(1, 0x80, (int)op, (int)dst, false, true); Byte(imm); }
        else if (Fits8(imm)) { RR(size, 0x83, (int)op, (int)dst); Byte(imm); }
        else { RR(size, 0x81, (int)op, (int)dst); Imm(size, imm); }
    }
    public void AluMI(X64Alu op, int size, in X64M m, int imm)
    {
        if (size == 1) { RM(1, 0x80, (int)op, m); Byte(imm); }
        else if (Fits8(imm)) { RM(size, 0x83, (int)op, m); Byte(imm); }
        else { RM(size, 0x81, (int)op, m); Imm(size, imm); }
    }
    public void TestRR(int size, X64R a, X64R b) => RR(size, size == 1 ? 0x84 : 0x85, (int)b, (int)a, size == 1, size == 1);
    public void TestMR(int size, in X64M m, X64R r) => RM(size, size == 1 ? 0x84 : 0x85, (int)r, m, size == 1);
    public void TestRI(int size, X64R a, int imm) { RR(size, size == 1 ? 0xF6 : 0xF7, 0, (int)a, false, size == 1); Imm(size, imm); }
    public void TestMI(int size, in X64M m, int imm) { RM(size, size == 1 ? 0xF6 : 0xF7, 0, m); Imm(size, imm); }
    /// <summary>Group 3: n = 2 NOT, 3 NEG, 4 MUL, 5 IMUL, 6 DIV, 7 IDIV (the last four on rdx:rax).</summary>
    public void Grp3R(int n, int size, X64R r) => RR(size, size == 1 ? 0xF6 : 0xF7, n, (int)r, false, size == 1);
    public void Grp3M(int n, int size, in X64M m) => RM(size, size == 1 ? 0xF6 : 0xF7, n, m);
    public void NotR(int size, X64R r) => Grp3R(2, size, r);
    public void NegR(int size, X64R r) => Grp3R(3, size, r);
    public void IncR(int size, X64R r) => RR(size, size == 1 ? 0xFE : 0xFF, 0, (int)r, false, size == 1);
    public void DecR(int size, X64R r) => RR(size, size == 1 ? 0xFE : 0xFF, 1, (int)r, false, size == 1);
    public void IncM(int size, in X64M m) => RM(size, size == 1 ? 0xFE : 0xFF, 0, m);
    public void DecM(int size, in X64M m) => RM(size, size == 1 ? 0xFE : 0xFF, 1, m);
    public void ImulRR(int size, X64R dst, X64R src) => RR(size, 0x0FAF, (int)dst, (int)src);
    public void ImulRM(int size, X64R dst, in X64M m) => RM(size, 0x0FAF, (int)dst, m);
    public void ImulRRI(int size, X64R dst, X64R src, int imm)
    {
        if (Fits8(imm)) { RR(size, 0x6B, (int)dst, (int)src); Byte(imm); } else { RR(size, 0x69, (int)dst, (int)src); Imm(size, imm); }
    }
    public void ShiftRI(X64Sh op, int size, X64R r, int count) { RR(size, size == 1 ? 0xC0 : 0xC1, (int)op, (int)r, false, size == 1); Byte(count); }
    public void ShiftRCl(X64Sh op, int size, X64R r) => RR(size, size == 1 ? 0xD2 : 0xD3, (int)op, (int)r, false, size == 1);
    public void ShiftMI(X64Sh op, int size, in X64M m, int count) { RM(size, size == 1 ? 0xC0 : 0xC1, (int)op, m); Byte(count); }
    public void ShiftMCl(X64Sh op, int size, in X64M m) => RM(size, size == 1 ? 0xD2 : 0xD3, (int)op, m);
    /// <summary>bt / bts / btr / btc r, imm8: n = 4, 5, 6, 7.</summary>
    public void BtRI(int n, int size, X64R r, int bit) { RR(size, 0x0FBA, n, (int)r); Byte(bit); }
    public void BtRR(int size, X64R r, X64R bit) => RR(size, 0x0FA3, (int)bit, (int)r);
    public void Lahf() => Byte(0x9F);
    public void Sahf() => Byte(0x9E);
    public void Clc() => Byte(0xF8);
    public void Stc() => Byte(0xF9);
    public void Cmc() => Byte(0xF5);
    public void Cdq() => Byte(0x99);
    public void Cqo() { Byte(0x48); Byte(0x99); }

    // ---- stack (the STUBS only: a block never moves rsp, see the file header)
    public void Push(X64R r) { Prefix(4, 0, 0, (int)r, false, 0); Byte(0x50 | (int)r & 7); }
    public void Pop(X64R r) { Prefix(4, 0, 0, (int)r, false, 0); Byte(0x58 | (int)r & 7); }
    public void Pushfq() => Byte(0x9C);
    public void Popfq() => Byte(0x9D);
    public void Ret() => Byte(0xC3);

    // ---- SSE (the generic forms; lane L7 builds its own on them). mand: 0, 0x66, 0xF2 or 0xF3.
    public void SseRR(int mand, int opc, int xmmDst, int xmmSrc, bool w = false) => RR(w ? 8 : 4, 0x0F00 | opc, xmmDst, xmmSrc, false, false, mand);
    public void SseRM(int mand, int opc, int xmm, in X64M m, bool w = false) => RM(w ? 8 : 4, 0x0F00 | opc, xmm, m, false, mand);
    public void Stmxcsr(in X64M m) => RM(4, 0x0FAE, 3, m);
    public void Ldmxcsr(in X64M m) => RM(4, 0x0FAE, 2, m);

    // ---- control flow
    public int NewLabel() { _labels.Add(-1); return _labels.Count - 1; }
    public void Bind(int label) { if (_labels[label] >= 0) throw new InvalidOperationException("x64: label bound twice"); _labels[label] = _n; }
    public int LabelPos(int label) => _labels[label];
    /// <summary>jmp label. <paramref name="near"/>: the caller promises it is within rel8 (checked when resolved).</summary>
    public void Jmp(int label, bool near = false)
    {
        if (near) { Byte(0xEB); _fix.Add((_n, label, true)); Byte(0); } else { Byte(0xE9); _fix.Add((_n, label, false)); I32(0); }
    }
    public void Jcc(X64Cc cc, int label, bool near = false)
    {
        if (near) { Byte(0x70 | (int)cc); _fix.Add((_n, label, true)); Byte(0); } else { Byte(0x0F); Byte(0x80 | (int)cc); _fix.Add((_n, label, false)); I32(0); }
    }
    /// <summary>jmp to an absolute address in the arena (the exit stub, another block).</summary>
    public void JmpTo(nint target) { Byte(0xE9); _rel.Add((_n, target)); I32(0); }
    public void JccTo(X64Cc cc, nint target) { Byte(0x0F); Byte(0x80 | (int)cc); _rel.Add((_n, target)); I32(0); }
    public void CallTo(nint target) { Byte(0xE8); _rel.Add((_n, target)); I32(0); }
    /// <summary>A jmp rel32 whose target is patched later (a link to another block): returns the position of its rel32 field, which is
    /// padded to a 4-byte boundary of the block so that the patch is one aligned store (X64Arena.PatchRel32).</summary>
    public int JmpLink(nint target) { while ((_n + 1 & 3) != 0) Byte(0x90); Byte(0xE9); int at = _n; _rel.Add((at, target)); I32(0); return at; }
    public void JmpR(X64R r) => RR(4, 0xFF, 4, (int)r);
    public void CallR(X64R r) => RR(4, 0xFF, 2, (int)r);
    public void JmpM(in X64M m) => RM(4, 0xFF, 4, m);
    public void CallM(in X64M m) => RM(4, 0xFF, 2, m);
    /// <summary>Call a helper anywhere in the address space (an [UnmanagedCallersOnly] method, a C runtime function): mov rax, imm64;
    /// call rax. Arguments in rcx, rdx, r8, r9; rax, rcx, rdx, r8-r11 and xmm0-xmm5 are not kept. Only from a block entered through
    /// X64Runtime.Run (not RunFast).</summary>
    public void CallAbs64(nint target) { MovRI64(X64R.RAX, target); CallR(X64R.RAX); }
    /// <summary>lea reg, [rip + label].</summary>
    public void LeaRip(X64R dst, int label) { Prefix(8, (int)dst, 0, 0, false, 0); Byte(0x8D); Byte(((int)dst & 7) << 3 | 5); _fix.Add((_n, label, false)); I32(0); }
    public void Int3() => Byte(0xCC);
    public void Ud2() { Byte(0x0F); Byte(0x0B); }
    public void Nop(int n = 1)
    {
        for (; n >= 4; n -= 4) { Byte(0x0F); Byte(0x1F); Byte(0x40); Byte(0x00); }
        if (n == 3) { Byte(0x0F); Byte(0x1F); Byte(0x00); } else if (n == 2) { Byte(0x66); Byte(0x90); } else if (n == 1) Byte(0x90);
    }
    public void Align(int to, int fill = 0xCC) { while ((_n & to - 1) != 0) Byte(fill); }

    /// <summary>Resolve the labels and the absolute targets for code that will sit at <paramref name="at"/>. Once.</summary>
    public void Relocate(nint at)
    {
        if (_relocated) throw new InvalidOperationException("x64: relocated twice");
        _relocated = true;
        foreach (var (pos, label, near) in _fix)
        {
            int to = _labels[label]; if (to < 0) throw new InvalidOperationException("x64: label not bound");
            if (near) { int d = to - (pos + 1); if (!Fits8(d)) throw new InvalidOperationException("x64: near jump out of reach"); _b[pos] = (byte)d; }
            else BitConverter.TryWriteBytes(_b.AsSpan(pos, 4), to - (pos + 4));
        }
        foreach (var (pos, target) in _rel)
        {
            long d = target - ((long)at + pos + 4); if (!Fits32(d)) throw new InvalidOperationException("x64: rel32 out of reach");
            BitConverter.TryWriteBytes(_b.AsSpan(pos, 4), (int)d);
        }
    }
}

/// <summary>
/// The register map (lane core, 2026-12-21; replaces lane L3's skeleton map): the IDENTITY map. While native code runs, the guest's
/// EAX ECX EDX EBX EBP ESI EDI live in the host's rax rcx rdx rbx rbp rsi rdi and ESP in r15d. The entry stub loads them from the pinned
/// state block (HotState.R) and the exit stub stores them back, so C# only ever sees real state. Rules every emitter keeps:
///   - bits 63..32 of a guest register's host register are ALWAYS 0: write them only with 32-bit operations (which zero the upper half)
///     or 8 / 16-bit ones (which leave it). Effective addresses can then be formed with 64-bit address registers and a 32-bit result.
///   - r14 (state), r12 (RAM), r13 (TLB tags) and rsp are never written by a block.
///   - T0..T3 (r8..r11) are dead at every instruction boundary; who may use which inside an instruction is in X64Backend.Core.cs.
///   - no push / pop / call / ret in a block (the frame rule of the file header); xmm0-xmm5 are free, xmm6-xmm15 are not saved.
/// </summary>
internal static class X64Map
{
    /// <summary>The pinned CPU state block (HotState, I386.Hot.cs). Never overwritten.</summary>
    public const X64R State = X64R.R14;
    /// <summary>Guest RAM base (HotState.Mem).</summary>
    public const X64R Mem = X64R.R12;
    /// <summary>The read-tag half of _tlbTag for the current CPL (the X-record's XTlbR, set by the dispatcher before every entry).</summary>
    public const X64R Tlb = X64R.R13;
    /// <summary>Guest ESP.</summary>
    public const X64R Esp = X64R.R15;
    /// <summary>The host register of guest register 0..7 (EAX ECX EDX EBX ESP EBP ESI EDI).</summary>
    public static readonly X64R[] Guest = { X64R.RAX, X64R.RCX, X64R.RDX, X64R.RBX, X64R.R15, X64R.RBP, X64R.RSI, X64R.RDI };
    /// <summary>Temporaries, dead at every instruction boundary.</summary>
    public const X64R T0 = X64R.R8, T1 = X64R.R9, T2 = X64R.R10, T3 = X64R.R11;
    /// <summary>What the exit stub reads: the exit code, and two arguments for the dispatcher (they are T0..T2: the guest registers are
    /// still live at an exit).</summary>
    public const X64R ExitCode = X64R.R8, ExitArg0 = X64R.R9, ExitArg1 = X64R.R10;

    /// <summary>The frame under a block (see the file header): bytes the entry stub takes below its eight pushes.</summary>
    public const int FrameSize = 0x38;
    /// <summary>[rsp + ...]: the helpers' shadow space is 0..0x1F; then the exit record's address, the saved MXCSR, and one free slot.</summary>
    public const int SlotExitRec = 0x20, SlotMxcsr = 0x28, SlotMxcsrNew = 0x2C, SlotFree = 0x30;
    public static X64M Slot(int at) => new(X64R.RSP, at);
}

/// <summary>Where things are in the pinned CPU state block (-1 = not there: the runtime's own tests run on a bare block). The entry stub
/// loads the pointer registers of X64Map and the eight guest registers from it; the exit stub stores the guest registers back.</summary>
internal sealed class X64Layout
{
    /// <summary>Offsets of the 8-byte addresses of guest RAM and of the current CPL's read-tag half of the TLB tag table.</summary>
    public int MemPtr = -1, TlbPtr = -1;
    /// <summary>Offset of the guest general registers (8 x 4 bytes, EAX first).</summary>
    public int R = -1;
    /// <summary>The entry stub saves MXCSR and loads 0x1F80 (round to nearest, every exception masked); the exit stub restores it.</summary>
    public bool PinMxcsr = Environment.GetEnvironmentVariable("X86_X64MXCSR") == "1";
    public X64M GuestReg(int n) => R < 0 ? throw new InvalidOperationException("x64: the state layout has no registers") : new X64M(X64Map.State, R + 4 * n);
#if !X64RT_ALONE   // (tools/x64rt compiles THIS file alone with X64RT_ALONE: nothing of the emitter core or of I386 is there)
    /// <summary>The layout of I386's pinned block (HotState + the X-record of X64Backend.Core.cs).</summary>
    public static X64Layout Hot() => new() { MemPtr = HotState.OfsMem, TlbPtr = I386.X64XTlbR, R = HotState.OfsR };
#endif
}

/// <summary>What a block left with: the exit stub fills Arg0 (rdx) and Arg1 (r8); the dispatcher fills Code.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct X64ExitRec { public ulong Arg0, Arg1; public int Code; }

internal enum X64Wx : byte { Dual = 0, Flip = 1 }

/// <summary>How to start an arena / a runtime. Fail is the test hook (X86_X64FAIL): the named stage reports failure.</summary>
internal sealed class X64Options
{
    public long ArenaBytes = 64L << 20;
    public X64Wx Wx = X64Wx.Dual;
    public string? Fail;
    public X64Layout Layout = new();

    public static X64Options FromEnv()
    {
        var o = new X64Options();
        if (int.TryParse(Environment.GetEnvironmentVariable("X86_X64ARENA"), out int mb)) o.ArenaBytes = (long)Math.Clamp(mb, 1, 1024) << 20;
        string? wx = Environment.GetEnvironmentVariable("X86_X64WX");
        if (wx != null) o.Wx = wx.Equals("flip", StringComparison.OrdinalIgnoreCase) ? X64Wx.Flip : X64Wx.Dual;
        o.Fail = Environment.GetEnvironmentVariable("X86_X64FAIL");
#if !X64RT_ALONE
        o.Layout = X64Layout.Hot();   // (the process-wide runtime runs blocks on I386's pinned block)
#endif
        return o;
    }
}

/// <summary>
/// The code arena. W^X: no page is ever writable and executable at once.
/// Dual: one pagefile-backed section mapped twice, a read+execute view (where code runs; all addresses handed out are in it) and a
/// read+write view (where code is written); any thread may write.
/// Flip: one read+execute view; a write flips the pages to read+write and back, so it must not happen while another thread runs code
/// in them: only the thread that made the arena may write (anything else throws).
/// Space is committed as the bump pointer grows. Freed blocks go to free lists by size (64-byte classes) and are filled with int3.
/// </summary>
internal sealed unsafe partial class X64Arena : IDisposable   // W3-S6 (partial: X64Backend.Hard.cs adds the merging free list of X86_X64FULL=flush)
{
    private const uint MEM_COMMIT = 0x1000, MEM_RESERVE = 0x2000, MEM_RELEASE = 0x8000, PAGE_READWRITE = 0x04, PAGE_EXECUTE_READ = 0x20,
        PAGE_EXECUTE_READWRITE = 0x40, SEC_RESERVE = 0x4000000, FILE_MAP_WRITE = 2, FILE_MAP_READ = 4, FILE_MAP_EXECUTE = 0x20;
    private const int CommitStep = 1 << 16, Class = 64;

    [DllImport("kernel32", SetLastError = true)] private static extern void* VirtualAlloc(void* addr, nuint size, uint type, uint protect);
    [DllImport("kernel32", SetLastError = true)] private static extern int VirtualFree(void* addr, nuint size, uint type);
    [DllImport("kernel32", SetLastError = true)] private static extern int VirtualProtect(void* addr, nuint size, uint protect, uint* old);
    [DllImport("kernel32", SetLastError = true)] private static extern nuint VirtualQuery(void* addr, void* info, nuint len);
    [DllImport("kernel32", SetLastError = true)] private static extern int FlushInstructionCache(nint process, void* addr, nuint size);
    [DllImport("kernel32")] private static extern nint GetCurrentProcess();
    [DllImport("kernel32", SetLastError = true)] private static extern nint CreateFileMappingW(nint file, void* attrs, uint protect, uint sizeHi, uint sizeLo, char* name);
    [DllImport("kernel32", SetLastError = true)] private static extern void* MapViewOfFile(nint mapping, uint access, uint offHi, uint offLo, nuint bytes);
    [DllImport("kernel32", SetLastError = true)] private static extern int UnmapViewOfFile(void* addr);
    [DllImport("kernel32", SetLastError = true)] private static extern int CloseHandle(nint h);

    private byte* _rx, _rw;        // the executable view, and the writable one (Dual; null for Flip)
    private nint _section;
    private readonly long _size;
    private long _top, _committed;
    /// <summary>Flip mode only (else null): held by a writer while pages are read+write, and by a thread while it runs code in the arena.</summary>
    public readonly object? Gate;
    private readonly Dictionary<int, Stack<int>> _free = new();
    private readonly string? _fail;
    private readonly object _lock = new();
    private bool _disposed;

    public X64Wx Wx { get; }
    public nint Base => (nint)_rx;
    public long Size => _size;
    public long Used => _top;
    public long Committed => _committed;
    public long Live, Allocs, Frees, Reused, Flushes, Flips, Patches;   // (Live: bytes in blocks not freed)
    public bool Contains(nint a) => (ulong)(a - (nint)_rx) < (ulong)_size;

    private X64Arena(long size, X64Wx wx, string? fail) { _size = size; Wx = wx; _fail = fail; Gate = wx == X64Wx.Flip ? new object() : null; }

    /// <summary>Reserve the arena. Null and <paramref name="why"/> when the system refuses (or the test hook says so): nothing is left behind.</summary>
    public static X64Arena? Create(X64Options o, out string? why)
    {
        why = null;
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        { why = $"not a Windows x64 process ({RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture})"; return null; }
        long size = o.ArenaBytes + CommitStep - 1 & ~(long)(CommitStep - 1);
        if (size <= 0 || size > 1L << 30) { why = $"arena size {o.ArenaBytes} out of range (1 MB .. 1024 MB)"; return null; }
        var a = new X64Arena(size, o.Wx, o.Fail);
        if (o.Wx == X64Wx.Flip)
        {
            a._rx = o.Fail == "reserve" ? null : (byte*)VirtualAlloc(null, (nuint)size, MEM_RESERVE, PAGE_EXECUTE_READ);
            if (a._rx == null) { why = $"VirtualAlloc reserve of {size >> 20} MB failed ({Err(o.Fail == "reserve")})"; return null; }
        }
        else
        {
            a._section = o.Fail == "reserve" ? 0 : CreateFileMappingW(-1, null, PAGE_EXECUTE_READWRITE | SEC_RESERVE, (uint)(size >> 32), (uint)size, null);
            if (a._section == 0) { why = $"CreateFileMapping of an executable {size >> 20} MB section failed ({Err(o.Fail == "reserve")})"; return null; }
            a._rx = o.Fail == "map" ? null : (byte*)MapViewOfFile(a._section, FILE_MAP_READ | FILE_MAP_EXECUTE, 0, 0, (nuint)size);
            if (a._rx == null) { why = $"MapViewOfFile of the executable view failed ({Err(o.Fail == "map")})"; a.Dispose(); return null; }
            a._rw = (byte*)MapViewOfFile(a._section, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, (nuint)size);
            if (a._rw == null) { why = $"MapViewOfFile of the writable view failed ({Err(false)})"; a.Dispose(); return null; }
        }
        return a;
    }
    private static string Err(bool injected) => injected ? "X86_X64FAIL test hook" : "error " + Marshal.GetLastPInvokeError();

    private bool Commit(long to, out string? why)
    {
        why = null;
        to = to + CommitStep - 1 & ~(long)(CommitStep - 1);
        if (to <= _committed) return true;
        if (to > _size) { why = "arena full"; return false; }
        nuint len = (nuint)(to - _committed);
        if (_fail == "commit") { why = "commit failed (X86_X64FAIL test hook)"; return false; }
        if (VirtualAlloc(_rx + _committed, len, MEM_COMMIT, PAGE_EXECUTE_READ) == null) { why = $"commit of the executable view failed (error {Marshal.GetLastPInvokeError()})"; return false; }
        if (_rw != null && VirtualAlloc(_rw + _committed, len, MEM_COMMIT, PAGE_READWRITE) == null) { why = $"commit of the writable view failed (error {Marshal.GetLastPInvokeError()})"; return false; }
        _committed = to;
        return true;
    }

    private static int Round(int bytes) => bytes + Class - 1 & ~(Class - 1);

    /// <summary>Space for <paramref name="bytes"/> of code (rounded up to 64, aligned to 64): its address in the executable view, or 0
    /// with the reason (arena full, commit refused). Any thread.</summary>
    public nint Alloc(int bytes, out string? why)
    {
        why = null;
        if (bytes <= 0) { why = "empty allocation"; return 0; }
        int n = Round(bytes);
        lock (_lock)
        {
            if (_disposed) { why = "arena disposed"; return 0; }
            if (Fit) { if (FitTake(n, out int fo)) { Reused++; Allocs++; Live += n; return (nint)(_rx + fo); } } else   // W3-S6 (X86_X64FULL=flush: merged free runs instead of the exact-size stacks)
            if (_free.TryGetValue(n, out var st) && st.Count > 0) { Reused++; Allocs++; Live += n; return (nint)(_rx + st.Pop()); }
            if (_top + n > _size) { why = "arena full"; return 0; }
            if (!Commit(_top + n, out why)) return 0;
            nint at = (nint)(_rx + _top); _top += n; Allocs++; Live += n;
            return at;
        }
    }

    /// <summary>Give a block back (the size it was asked with). It is filled with int3 first: a stale jump into it traps at once.</summary>
    public void Free(nint at, int bytes)
    {
        int n = Round(bytes);
        if (!Contains(at) || (at - (nint)_rx & Class - 1) != 0) throw new ArgumentException("x64 arena: free of an address that is not a block");
        Fill(at, n, 0xCC);
        lock (_lock)
        {
            if (Fit) { FitGive((int)(at - (nint)_rx), n); Frees++; Live -= n; return; }   // W3-S6
            if (!_free.TryGetValue(n, out var st)) _free[n] = st = new Stack<int>();
            st.Push((int)(at - (nint)_rx)); Frees++; Live -= n;
        }
    }

    private void CheckRange(nint at, int len)
    {
        if (_disposed) throw new ObjectDisposedException("x64 arena");
        long off = at - (nint)_rx;
        if (off < 0 || len < 0 || off + len > _committed) throw new ArgumentException("x64 arena: write outside the committed arena");
    }
    private byte* Open(nint at, int len)
    {
        if (_rw != null) return _rw + (at - (nint)_rx);
        Monitor.Enter(Gate!);   // (flip: until Close, no thread runs code in the arena)
        uint old; if (_fail == "protect" || VirtualProtect((void*)at, (nuint)len, PAGE_READWRITE, &old) == 0) { Monitor.Exit(Gate!); throw new InvalidOperationException($"x64 arena: VirtualProtect to read+write failed ({Err(_fail == "protect")})"); }
        Flips++;
        return (byte*)at;
    }
    private void Close(nint at, int len)
    {
        if (_rw == null)
        {
            try { uint old; if (VirtualProtect((void*)at, (nuint)len, PAGE_EXECUTE_READ, &old) == 0) throw new InvalidOperationException($"x64 arena: VirtualProtect back to read+execute failed (error {Marshal.GetLastPInvokeError()})"); FlushInstructionCache(GetCurrentProcess(), (void*)at, (nuint)len); Flushes++; }
            finally { Monitor.Exit(Gate!); }
            return;
        }
        FlushInstructionCache(GetCurrentProcess(), (void*)at, (nuint)len); Flushes++;
    }

    /// <summary>Copy code to <paramref name="at"/> (an address Alloc gave) and flush the instruction cache.</summary>
    public void Write(nint at, ReadOnlySpan<byte> code)
    {
        CheckRange(at, code.Length);
        if (code.Length == 0) return;
        byte* w = Open(at, code.Length);
        code.CopyTo(new Span<byte>(w, code.Length));
        Close(at, code.Length);
    }
    public void Fill(nint at, int len, byte v)
    {
        CheckRange(at, len);
        if (len == 0) return;
        new Span<byte>(Open(at, len), len).Fill(v);
        Close(at, len);
    }
    /// <summary>Point the rel32 field at <paramref name="site"/> (X64Asm.JmpLink: 4-byte aligned, so the store is atomic for code that
    /// runs meanwhile in Dual mode) to <paramref name="target"/>.</summary>
    public void PatchRel32(nint site, nint target)
    {
        long d = (long)target - ((long)site + 4);
        if (d != (int)d) throw new InvalidOperationException("x64 arena: link out of rel32 reach");
        CheckRange(site, 4);
        byte* w = Open(site, 4);
        if ((site & 3) == 0) Volatile.Write(ref *(int*)w, (int)d); else Unsafe.WriteUnaligned(w, (int)d);
        Close(site, 4); Patches++;
    }

    /// <summary>The page protection the system reports at an address (tests: W^X).</summary>
    public static uint ProtectOf(nint at)
    {
        byte* info = stackalloc byte[48];   // MEMORY_BASIC_INFORMATION (x64): Protect is the uint at 36
        return VirtualQuery((void*)at, info, 48) == 0 ? 0 : *(uint*)(info + 36);
    }
    /// <summary>The same byte range in the writable view (Dual), or 0 (Flip). Tests only.</summary>
    public nint WritableView(nint at) => _rw == null ? 0 : (nint)(_rw + (at - (nint)_rx));

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_section != 0)
            {
                if (_rw != null) UnmapViewOfFile(_rw);
                if (_rx != null) UnmapViewOfFile(_rx);
                CloseHandle(_section);
            }
            else if (_rx != null) VirtualFree(_rx, 0, MEM_RELEASE);
            _rx = _rw = null; _section = 0;
        }
    }
}

/// <summary>
/// One arena with its unwind tables, entry / exit stubs and the exit-code dispatcher. The core will use one per process (X64Rt.Shared);
/// tests make their own.
/// </summary>
internal sealed unsafe class X64Runtime : IDisposable
{
    [DllImport("kernel32", SetLastError = true)] private static extern byte RtlAddFunctionTable(void* table, uint count, ulong baseAddress);
    [DllImport("kernel32", SetLastError = true)] private static extern byte RtlDeleteFunctionTable(void* table);

    /// <summary>Exit codes up to this are terminal (returned by Run as they are); above it they are services with a handler.</summary>
    public const int TerminalMax = 15, CodeMax = 255;
    /// <summary>The code the start-up probe block returns.</summary>
    private const int ProbeCode = 11;

    public readonly X64Arena Arena;
    public readonly X64Layout Layout;
    /// <summary>The exit stub: a block leaves with `mov eax, code; jmp ExitStub` (X64Asm.JmpTo).</summary>
    public nint ExitStub { get; private set; }
    /// <summary>The same with the exit code in eax (right after a call to a C helper that returns it; the arguments are whatever r9 / r10 hold).</summary>
    public nint ExitStubRax { get; private set; }
    /// <summary>The entry stub and what the unwind tables cover (tests).</summary>
    public nint EnterStub { get; private set; }
    public nint BlocksBase { get; private set; }
    public bool UnwindRegistered { get; private set; }

    private delegate* unmanaged<byte*, byte*, X64ExitRec*, int> _enter;
    private delegate* unmanaged[SuppressGCTransition]<byte*, byte*, X64ExitRec*, int> _enterFast;
    private readonly nint[] _handlers = new nint[CodeMax + 1];   // delegate*<object?, byte*, X64ExitRec*, nint>
    private void* _table;

    public long Runs, ServiceExits, Installs, InstalledBytes;

    private X64Runtime(X64Arena a, X64Layout l) { Arena = a; Layout = l; }

    /// <summary>Start a runtime: the arena, the stubs, the unwind tables, and one probe block run through it. Null and the reason when
    /// any step fails (nothing is left behind). It does not log: X64Rt (the process-wide one) does, loudly.</summary>
    public static X64Runtime? Start(X64Options o, out string? why)
    {
        var arena = X64Arena.Create(o, out why);
        if (arena == null) return null;
        var rt = new X64Runtime(arena, o.Layout);
        try
        {
            if (!rt.BuildStubs(o, out why)) { rt.Dispose(); return null; }
            // the probe: an empty block must come back through the exit stub with its code and arguments
            var p = new X64Asm();
            p.MovRI(8, X64Map.ExitArg0, 0x1122334455667788); p.MovRI(8, X64Map.ExitArg1, -2); p.MovRI(4, X64Map.ExitCode, ProbeCode); p.JmpTo(rt.ExitStub);
            nint at = rt.Install(p, out why);
            if (at == 0) { why = "probe block: " + why; rt.Dispose(); return null; }
            byte* st = stackalloc byte[HotState.Size]; new Span<byte>(st, HotState.Size).Clear();   // (the stubs read and write the layout's registers and pointers)
            int rc = rt.Run(st, at, null, out var rec);
            if (o.Fail == "probe") rc = -1;
            if (rc != ProbeCode || rec.Arg0 != 0x1122334455667788 || rec.Arg1 != unchecked((ulong)-2L))
            { why = $"probe block returned {rc} / {rec.Arg0:X} / {rec.Arg1:X}, not {ProbeCode} / 1122334455667788 / FFFFFFFFFFFFFFFE{(o.Fail == "probe" ? " (X86_X64FAIL test hook)" : "")}"; rt.Dispose(); return null; }
            rt.Free(at, p.Length);
            rt.Runs = 0;
            return rt;
        }
        catch (Exception e) { why = $"{e.GetType().Name}: {e.Message}"; rt.Dispose(); return null; }
    }

    /// <summary>
    /// The arena's first bytes: the function table (two RUNTIME_FUNCTIONs), two UNWIND_INFOs, the entry stub, then the exit stub.
    /// Function 0 = the entry stub with its real prologue. Function 1 = everything from the exit stub to the end of the arena (the exit
    /// stub and every block): the same frame with a prologue of size 0, so at any instruction of any block the unwinder undoes the
    /// eight pushes and the frame; the exit stub is a normal epilogue (add rsp; pops; ret), which the unwinder recognises by its shape.
    /// </summary>
    private bool BuildStubs(X64Options o, out string? why)
    {
        const int TableAt = 0, UnwindA = 0x20, UnwindB = 0x40, EnterAt = 0x80;
        X64R[] saved = { X64R.RBX, X64R.RBP, X64R.RSI, X64R.RDI, X64R.R12, X64R.R13, X64R.R14, X64R.R15 };
        var a = new X64Asm();
        for (int i = 0; i < EnterAt; i++) a.Byte(0);
        // entry stub: rcx = state, rdx = code, r8 = exit record
        var codes = new List<(int Off, int Op)>();   // (prologue offset after the instruction, UNWIND_CODE op | info << 4)
        foreach (var r in saved) { a.Push(r); codes.Add((a.Length - EnterAt, 0 | (int)r << 4)); }                    // UWOP_PUSH_NONVOL
        a.AluRI(X64Alu.Sub, 8, X64R.RSP, X64Map.FrameSize); codes.Add((a.Length - EnterAt, 2 | (X64Map.FrameSize - 8) / 8 << 4));   // UWOP_ALLOC_SMALL
        int prolog = a.Length - EnterAt;
        a.MovMR(8, X64Map.Slot(X64Map.SlotExitRec), X64R.R8);
        a.MovRR(8, X64Map.State, X64R.RCX);
        a.MovRR(8, X64R.R11, X64R.RDX);
        var l = o.Layout;
        if (l.MemPtr >= 0) a.MovRM(8, X64Map.Mem, new X64M(X64Map.State, l.MemPtr));
        if (l.TlbPtr >= 0) a.MovRM(8, X64Map.Tlb, new X64M(X64Map.State, l.TlbPtr));
        if (l.PinMxcsr) { a.Stmxcsr(X64Map.Slot(X64Map.SlotMxcsr)); a.MovMI(4, X64Map.Slot(X64Map.SlotMxcsrNew), 0x1F80); a.Ldmxcsr(X64Map.Slot(X64Map.SlotMxcsrNew)); }
        if (l.R >= 0) for (int g = 0; g < 8; g++) a.MovRM(4, X64Map.Guest[g], l.GuestReg(g));   // the guest registers, last (rcx / rdx were the arguments)
        a.JmpR(X64R.R11);
        int enterEnd = a.Length;
        a.Int3(); a.Align(64);   // (at least one byte: function 1 begins one byte BEFORE the exit stub, because the unwinder takes a jump to a
                                 // function's own first byte for a tail call, and every block ends in a jump to the exit stub)
        // exit stub: r8d = code, r9 = arg0, r10 = arg1 (X64Map.ExitCode / ExitArg0 / ExitArg1)
        int exitAt = a.Length;
        if (l.R >= 0) for (int g = 0; g < 8; g++) a.MovMR(4, l.GuestReg(g), X64Map.Guest[g]);   // the guest registers, first
        a.MovRM(8, X64R.RCX, X64Map.Slot(X64Map.SlotExitRec));
        a.MovMR(8, new X64M(X64R.RCX, 0), X64Map.ExitArg0);
        a.MovMR(8, new X64M(X64R.RCX, 8), X64Map.ExitArg1);
        if (l.PinMxcsr) a.Ldmxcsr(X64Map.Slot(X64Map.SlotMxcsr));
        a.MovRR(4, X64R.RAX, X64Map.ExitCode);
        a.AluRI(X64Alu.Add, 8, X64R.RSP, X64Map.FrameSize);
        for (int i = saved.Length - 1; i >= 0; i--) a.Pop(saved[i]);
        a.Ret();
        int exitRaxAt = a.Length;   // the exit stub for code that comes back from a C helper with the exit code in eax
        a.MovRR(4, X64Map.ExitCode, X64R.RAX); a.Byte(0xE9); a.I32(exitAt - (a.Length + 4));
        a.Align(64);
        if (codes.Count * 2 + 4 > UnwindB - UnwindA) { why = "unwind codes do not fit"; return false; }

        byte[] img = a.Span.ToArray();
        void U32(int at, uint v) => BitConverter.TryWriteBytes(img.AsSpan(at, 4), v);
        void Unwind(int at, bool body)
        {
            img[at] = 1; img[at + 1] = (byte)(body ? 0 : prolog); img[at + 2] = (byte)codes.Count; img[at + 3] = 0;   // version 1, no flags, no frame register
            for (int i = 0; i < codes.Count; i++)   // last prologue instruction first
            { var c = codes[codes.Count - 1 - i]; img[at + 4 + 2 * i] = (byte)(body ? 0 : c.Off); img[at + 5 + 2 * i] = (byte)c.Op; }
        }
        Unwind(UnwindA, false); Unwind(UnwindB, true);
        U32(TableAt, EnterAt); U32(TableAt + 4, (uint)enterEnd); U32(TableAt + 8, UnwindA);
        U32(TableAt + 12, (uint)exitAt - 1); U32(TableAt + 16, (uint)Arena.Size); U32(TableAt + 20, UnwindB);

        nint at0 = Arena.Alloc(img.Length, out why);
        if (at0 == 0) return false;
        if (at0 != Arena.Base) { why = "the stubs are not at the arena's start"; return false; }
        Arena.Write(at0, img);
        EnterStub = at0 + EnterAt; ExitStub = at0 + exitAt; ExitStubRax = at0 + exitRaxAt; BlocksBase = ExitStub - 1;
        _enter = (delegate* unmanaged<byte*, byte*, X64ExitRec*, int>)EnterStub;
        _enterFast = (delegate* unmanaged[SuppressGCTransition]<byte*, byte*, X64ExitRec*, int>)EnterStub;
        _table = (void*)(at0 + TableAt);
        if (o.Fail == "unwind" || RtlAddFunctionTable(_table, 2, (ulong)Arena.Base) == 0)
        { _table = null; why = $"RtlAddFunctionTable refused the unwind tables ({(o.Fail == "unwind" ? "X86_X64FAIL test hook" : "error " + Marshal.GetLastPInvokeError())})"; return false; }
        UnwindRegistered = true;
        return true;
    }

    /// <summary>Put assembled code in the arena: allocate, relocate against its address, write, flush. 0 and the reason when the arena
    /// is full (the caller declines with ArenaFull). Any thread in Dual mode.</summary>
    public nint Install(X64Asm code, out string? why)
    {
        nint at = Arena.Alloc(code.Length, out why);
        if (at == 0) return 0;
        try { code.Relocate(at); Arena.Write(at, code.Span); }
        catch (Exception e) { Arena.Free(at, code.Length); why = e.Message; return 0; }
        Interlocked.Increment(ref Installs); Interlocked.Add(ref InstalledBytes, code.Length);
        return at;
    }
    public void Free(nint at, int bytes) => Arena.Free(at, bytes);

    /// <summary>Register the C# handler of a service exit code (16..255): a static method
    /// `nint Handler(object? owner, byte* state, X64ExitRec* rec)` that returns the native address to re-enter at, or 0 after putting a
    /// terminal code in rec->Code. Set before any block that uses the code runs.</summary>
    public void SetHandler(int code, delegate*<object?, byte*, X64ExitRec*, nint> handler)
    {
        if (code <= TerminalMax || code > CodeMax) throw new ArgumentOutOfRangeException(nameof(code), "x64: service exit codes are 16..255");
        _handlers[code] = (nint)handler;
    }

    /// <summary>
    /// The exit-code dispatcher: enter native code at <paramref name="entry"/> with the state block in rbx, and serve its exits until a
    /// terminal one. The thread is in preemptive mode while the native code runs (a garbage collection does not wait for it), so
    /// <paramref name="state"/> and everything the code reaches must be pinned or native memory, never a movable object.
    /// </summary>
    public int Run(byte* state, nint entry, object? owner, out X64ExitRec rec)
    {
        X64ExitRec r = default;
        Runs++;
        for (;;)
        {
            int code = Gated ? EnterGated(state, entry, &r) : _enter(state, (byte*)entry, &r);
            if ((uint)code <= TerminalMax) { r.Code = code; rec = r; return code; }
            entry = Serve(code, owner, state, &r);
            if (entry == 0) { rec = r; return r.Code; }
        }
    }
    public int Run(byte* state, nint entry, object? owner) => Run(state, entry, owner, out _);

    /// <summary>One raw entry, no dispatch (lane core's own dispatcher, X64Backend.Core.cs): the exit code as the block gave it, its two
    /// arguments in <paramref name="rec"/>. Enter: the thread is in preemptive mode meanwhile. EnterFast: no transition (the block must
    /// be bounded by the step budget and call nothing managed).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public int Enter(byte* state, nint entry, X64ExitRec* rec) => _enter(state, (byte*)entry, rec);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public int EnterFast(byte* state, nint entry, X64ExitRec* rec) => _enterFast(state, (byte*)entry, rec);
    /// <summary>X86_X64WX=flip: every entry must be EnterGated (the arena's gate is held while the code runs, so no installer flips a page under it).</summary>
    public bool Gated => Arena.Gate != null;
    [MethodImpl(MethodImplOptions.NoInlining)] public int EnterGated(byte* state, nint entry, X64ExitRec* rec) { lock (Arena.Gate!) return _enter(state, (byte*)entry, rec); }

    /// <summary>The same without the switch to preemptive mode (cheaper per entry: no transition frame). The block then runs with garbage
    /// collection held off, so it must be SHORT (bounded by the step budget) and must not call back into managed code (no
    /// [UnmanagedCallersOnly] helper: use a service exit).</summary>
    public int RunFast(byte* state, nint entry, object? owner, out X64ExitRec rec)
    {
        X64ExitRec r = default;
        Runs++;
        for (;;)
        {
            int code = Gated ? EnterGated(state, entry, &r) : _enterFast(state, (byte*)entry, &r);
            if ((uint)code <= TerminalMax) { r.Code = code; rec = r; return code; }
            entry = Serve(code, owner, state, &r);
            if (entry == 0) { rec = r; return r.Code; }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private nint Serve(int code, object? owner, byte* state, X64ExitRec* r)
    {
        nint h = (uint)code <= CodeMax ? _handlers[code] : 0;
        if (h == 0) throw new InvalidOperationException($"x64: native code left with exit code {code}, which has no handler (a backend bug)");
        ServiceExits++;
        r->Code = code;
        nint next = ((delegate*<object?, byte*, X64ExitRec*, nint>)h)(owner, state, r);
        if (next == 0 && (uint)r->Code > TerminalMax) throw new InvalidOperationException($"x64: the handler of exit code {code} stopped without a terminal code");
        return next;
    }

    public void Dispose()
    {
        if (_table != null) { RtlDeleteFunctionTable(_table); _table = null; UnwindRegistered = false; }
        Arena.Dispose();
    }
}

/// <summary>
/// The process-wide native runtime and its kill switch, the deny list, and the counters of every refusal. Nothing here runs until
/// something asks for <see cref="Shared"/> (the backend's constructor).
/// </summary>
internal static class X64Rt
{
    private static readonly object _lock = new();
    private static X64Runtime? _shared;
    private static bool _tried;
    private static string? _why;
    /// <summary>Times the kill switch fired (0 or 1 for the start; plus any later Kill).</summary>
    public static int Kills;
    /// <summary>Fallbacks the runtime itself caused, by reason (the front-end counts regions in JitBackendStats).</summary>
    private static readonly Dictionary<string, long> _counts = new();

    /// <summary>Why the backend is not available (null while it is, or before the first use).</summary>
    public static string? WhyUnavailable { get { lock (_lock) return _why; } }
    public static bool Started { get { lock (_lock) return _shared != null && _why == null; } }

    /// <summary>The shared runtime, started on first use from the environment; null when it could not start or was killed (said LOUDLY
    /// once on stderr, counted).</summary>
    public static X64Runtime? Shared
    {
        get
        {
            lock (_lock)
            {
                if (_why != null) return null;
                if (_tried) return _shared;
                _tried = true;
                if (Environment.GetEnvironmentVariable("X86_X64KILL") is string k && k != "0") { KillLocked("X86_X64KILL is set"); return null; }
                var o = X64Options.FromEnv();
                var rt = X64Runtime.Start(o, out string? why);
                if (rt == null) { KillLocked(why ?? "unknown"); return null; }
                _shared = rt;
                Console.Error.WriteLine($"x86 x64 backend: native runtime started ({o.Wx} W^X, arena {rt.Arena.Size >> 20} MB at {rt.Arena.Base:X}, unwind tables registered{(o.Layout.PinMxcsr ? ", MXCSR pinned" : "")}){(Deny.Any ? "; " + Deny.Describe() : "")}");
                return rt;
            }
        }
    }

    /// <summary>The kill switch: from now on the backend is unavailable (blocks already installed keep running: the arena stays).
    /// Said LOUDLY on stderr, every time.</summary>
    public static void Kill(string reason) { lock (_lock) KillLocked(reason); }
    private static void KillLocked(string reason)
    {
        _why ??= reason; Kills++;
        Count("kill");
        Console.Error.WriteLine("x86 x64 backend: *** KILL SWITCH *** the native backend is OFF: " + reason + ". Every region stays on the IL backend (X86_BACKEND=il behaviour); this run is NOT an x64 run.");
    }

    public static void Count(string what) { lock (_counts) { _counts.TryGetValue(what, out long n); _counts[what] = n + 1; } }
    public static long Counted(string what) { lock (_counts) return _counts.TryGetValue(what, out long n) ? n : 0; }

    // ---- the run report's lines: a REGISTRY (lane C1-core; replaces the single delegate `Extra`).
    // Before, every lane put its lines "behind whatever is there" by capturing the delegate and replacing it. Two lanes doing that (Str and
    // Fpu) ended up calling each other for ever: stack overflow in the ProcessExit report, the process never exited (reports/TRIAL.md 2.1).
    // Now a lane calls AddSummary(name, fn) and nothing else. Why no order of lanes can loop:
    //   - there is no getter: a source cannot capture another source, so the only way from one source to another is Summary();
    //   - Summary() refuses to run sources while one is running on this thread (said in the text and counted: "report-nested");
    //   - a name is in the list once: registering again (any number of times, from any thread) replaces the function in place.
    // Lines come in the order of FIRST registration (the core's constructor registers core, str, fpu: the report text is as before).
    // A source that throws is named in the report and counted (LineErrors): no line is dropped silently.
    private static readonly List<(string Name, Func<string> Fn)> _lines = new();
    [ThreadStatic] private static string? _lineNow;
    /// <summary>Report line sources that threw (each is also named in the report).</summary>
    public static long LineErrors;
    /// <summary>More lines for the run's report, under a name (a lane's). Safe to call again and again: the name is listed once.</summary>
    public static void AddSummary(string name, Func<string> fn)
    {
        ArgumentNullException.ThrowIfNull(name); ArgumentNullException.ThrowIfNull(fn);
        lock (_lines)
        {
            for (int i = 0; i < _lines.Count; i++) if (_lines[i].Name == name) { _lines[i] = (name, fn); return; }
            _lines.Add((name, fn));
        }
    }
    /// <summary>Tests only: take the list out (and put one back).</summary>
    internal static (string Name, Func<string> Fn)[] SwapLinesForTests((string Name, Func<string> Fn)[]? put)
    { lock (_lines) { var old = _lines.ToArray(); _lines.Clear(); if (put != null) _lines.AddRange(put); return old; } }
    /// <summary>One line for a run's report.</summary>
    public static string Summary()
    {
        var sb = new System.Text.StringBuilder("x86 x64 runtime: ");
        lock (_lock)
        {
            if (_why != null) sb.Append("OFF (kill switch: ").Append(_why).Append(')');
            else if (_shared == null) sb.Append("not started");
            else sb.Append($"on, {_shared.Arena.Wx}, arena {_shared.Arena.Used}/{_shared.Arena.Size} bytes used ({_shared.Arena.Live} live), {_shared.Installs} installs, {_shared.Runs} runs, {_shared.ServiceExits} service exits, {_shared.Arena.Patches} link patches");
        }
        lock (_counts) foreach (var kv in _counts.OrderBy(k => k.Key, StringComparer.Ordinal)) sb.Append($"; {kv.Key} {kv.Value}");
        if (Deny.Any) sb.Append("; ").Append(Deny.Describe());
        if (_lineNow != null) { Count("report-nested"); return sb.Append($"; (report asked for from inside line source '{_lineNow}': the lane lines are NOT repeated)").ToString(); }
        (string Name, Func<string> Fn)[] ls; lock (_lines) ls = _lines.ToArray();
        foreach (var (name, fn) in ls)
        {
            _lineNow = name;
            try { string t = fn(); if (!string.IsNullOrEmpty(t)) sb.AppendLine().Append(t); }
            catch (Exception e) { Interlocked.Increment(ref LineErrors); sb.AppendLine().Append($"x86 x64 report: line source '{name}' FAILED ({e.GetType().Name}: {e.Message}); its lines are missing"); }
            finally { _lineNow = null; }
        }
        return sb.ToString();
    }

    /// <summary>Tests only: forget the shared runtime and the kill state.</summary>
    internal static void ResetForTests() { lock (_lock) { _shared?.Dispose(); _shared = null; _tried = false; _why = null; Kills = 0; } lock (_counts) _counts.Clear(); }

    /// <summary>
    /// X86_X64DENY: forms the native backend must not emit (they go back to an IL block or an interpreter exit, counted). A list
    /// separated by commas, semicolons or spaces of:
    ///   k&lt;n&gt; or kind:&lt;n&gt;   a DEntry Kind by number (k3 = DK_ALUEG ...)
    ///   op:&lt;hex&gt;           an opcode byte (op:89), or a two-byte one (op:0FAF)
    ///   &lt;name&gt;             a form name an emitter lane asks about (Deny.Name("shl-cl")); case does not matter
    ///   all                  everything
    /// </summary>
    internal static class Deny
    {
        private static bool _all;
        private static readonly bool[] _kind = new bool[256];
        private static readonly HashSet<int> _op = new();
        private static readonly HashSet<string> _name = new(StringComparer.OrdinalIgnoreCase);
        private static readonly List<string> _bad = new();
        private static string _text = "";
        public static long Hits;
        public static readonly long[] KindHits = new long[256];

        static Deny() { Parse(Environment.GetEnvironmentVariable("X86_X64DENY")); }

        public static bool Any => _all || _text.Length != 0;

        /// <summary>(Static constructor, and tests.) Returns the tokens it did not understand; they are also in Describe().</summary>
        internal static IReadOnlyList<string> Parse(string? list)
        {
            _all = false; Array.Clear(_kind); _op.Clear(); _name.Clear(); _bad.Clear(); _text = (list ?? "").Trim();
            foreach (string t0 in _text.Split(new[] { ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string t = t0.Trim();
                if (t.Equals("all", StringComparison.OrdinalIgnoreCase)) _all = true;
                else if (t.StartsWith("kind:", StringComparison.OrdinalIgnoreCase)) { if (int.TryParse(t.AsSpan(5), out int k) && (uint)k < 256) _kind[k] = true; else _bad.Add(t); }
                else if (t.StartsWith("op:", StringComparison.OrdinalIgnoreCase)) { if (int.TryParse(t.AsSpan(3), System.Globalization.NumberStyles.HexNumber, null, out int o) && (uint)o <= 0xFFFF) _op.Add(o); else _bad.Add(t); }
                else if (t.Length > 1 && (t[0] == 'k' || t[0] == 'K') && int.TryParse(t.AsSpan(1), out int k2)) { if ((uint)k2 < 256) _kind[k2] = true; else _bad.Add(t); }
                else if (t.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.')) _name.Add(t);
                else _bad.Add(t);
            }
            if (_bad.Count != 0) Console.Error.WriteLine("x86 x64 backend: X86_X64DENY has tokens it does not understand (IGNORED): " + string.Join(" ", _bad));
            return _bad.ToArray();
        }

        /// <summary>Is this DEntry Kind denied? A hit is counted.</summary>
        public static bool Kind(int kind)
        {
            if (!_all && !_kind[kind & 255]) return false;
            Interlocked.Increment(ref Hits); Interlocked.Increment(ref KindHits[kind & 255]); return true;
        }
        /// <summary>Is this opcode (one byte, or 0Fxx) denied? A hit is counted.</summary>
        public static bool Op(int opcode) { if (!_all && !_op.Contains(opcode)) return false; Interlocked.Increment(ref Hits); return true; }
        /// <summary>Is this named form denied? A hit is counted.</summary>
        public static bool Name(string form) { if (!_all && !_name.Contains(form)) return false; Interlocked.Increment(ref Hits); return true; }

        public static string Describe() => $"X86_X64DENY=\"{_text}\" ({Interlocked.Read(ref Hits)} hits{(_bad.Count != 0 ? ", ignored tokens: " + string.Join(" ", _bad) : "")})";
    }
}

public sealed partial class I386
{
    /// <summary>
    /// The runtime's own tests (lane L3's exit: the empty-block round trip, the arena-failure path, the forced-GC stress), run by
    /// tools/x64rt. Arguments: `quick` (a short stress), `gc=&lt;seconds&gt;`, `seed=&lt;n&gt;`, `only=&lt;test name part&gt;`. Returns the
    /// number of failed checks; prints one line per test and `X64SELFTEST pass=.. fail=..` last.
    /// </summary>
    public static int X64SelfTest(string[] args) => X64Tests.RunAll(args);

    private static unsafe class X64Tests
    {
        private static int _pass, _fail;
        private static string _test = "";
        private static void Check(bool ok, string what) { if (ok) _pass++; else { _fail++; Console.WriteLine($"  FAIL [{_test}] {what}"); } }

        public static int RunAll(string[] args)
        {
            _pass = _fail = 0;
            double gcSeconds = args.Contains("quick") ? 2 : 10; int seed = 12345; string? only = null;
            foreach (string s in args)
            {
                if (s.StartsWith("gc=")) gcSeconds = double.Parse(s.AsSpan(3), System.Globalization.CultureInfo.InvariantCulture);
                if (s.StartsWith("seed=")) seed = int.Parse(s.AsSpan(5));
                if (s.StartsWith("only=")) only = s[5..];
            }
            Console.WriteLine($"x64 runtime self-test: {RuntimeInformation.OSDescription} {RuntimeInformation.ProcessArchitecture}, .NET {Environment.Version}, {Environment.ProcessorCount} threads, server GC {System.Runtime.GCSettings.IsServerGC}, seed {seed}");
            var tests = new (string Name, Action Run)[]
            {
                ("encoder-bytes", EncoderBytes),
                ("arena-dual", () => ArenaTest(X64Wx.Dual)),
                ("arena-flip", () => ArenaTest(X64Wx.Flip)),
                ("roundtrip-dual", () => RoundTrip(X64Wx.Dual)),
                ("roundtrip-flip", () => RoundTrip(X64Wx.Flip)),
                ("unwind", UnwindTest),
                ("dispatcher", DispatcherTest),
                ("links", LinkTest),
                ("encoder-exec", () => EncoderExec(seed)),
                ("mxcsr", MxcsrTest),
                ("deny", DenyTest),
                ("report-registry", ReportRegistryTest),
                ("arena-failure", ArenaFailure),
#if !X64RT_ALONE
                ("kill-switch", KillSwitchTest),
                ("backend-seam", BackendSeam),
#endif
                ("gc-stress-dual", () => GcStress(X64Wx.Dual, gcSeconds)),
                ("gc-stress-flip", () => GcStress(X64Wx.Flip, gcSeconds / 2)),
            };
            foreach (var (name, run) in tests)
            {
                if (only != null && !name.Contains(only)) continue;
                _test = name; int p0 = _pass, f0 = _fail; var sw = System.Diagnostics.Stopwatch.StartNew();
                try { run(); } catch (Exception e) { _fail++; Console.WriteLine($"  FAIL [{name}] threw {e.GetType().Name}: {e.Message}\n{e.StackTrace}"); }
                Console.WriteLine($"{(_fail == f0 ? "PASS" : "FAIL")} {name}: {_pass - p0} checks ok, {_fail - f0} failed, {sw.ElapsedMilliseconds} ms{_note}");
                _note = "";
            }
            Console.WriteLine($"X64SELFTEST pass={_pass} fail={_fail}");
            return _fail;
        }
        private static string _note = "";

        private static X64Runtime Rt(X64Wx wx, X64Layout? l = null, long bytes = 8L << 20)
        {
            var rt = X64Runtime.Start(new X64Options { Wx = wx, ArenaBytes = bytes, Layout = l ?? new X64Layout { PinMxcsr = false } }, out string? why);
            return rt ?? throw new InvalidOperationException("runtime did not start: " + why);
        }
        private static string Hex(ReadOnlySpan<byte> b) => Convert.ToHexString(b);

        // ---------------------------------------------------------------- encoder: known encodings
        private static void EncoderBytes()
        {
            void T(string want, Action<X64Asm> f) { var a = new X64Asm(); f(a); Check(Hex(a.Span) == want.Replace(" ", ""), $"{want} got {Hex(a.Span)}"); }
            T("48 89 D8", a => a.MovRR(8, X64R.RAX, X64R.RBX));
            T("45 8B 64 B5 10", a => a.MovRM(4, X64R.R12, new X64M(X64R.R13, X64R.RSI, 4, 0x10)));
            T("83 44 24 08 01", a => a.AluMI(X64Alu.Add, 4, new X64M(X64R.RSP, 8), 1));
            T("40 88 C6", a => a.MovRR(1, X64R.RSI, X64R.RAX));
            T("88 C3", a => a.MovRR(1, X64R.RBX, X64R.RAX));
            T("41 89 04 24", a => a.MovMR(4, new X64M(X64R.R12), X64R.RAX));
            T("8B 45 00", a => a.MovRM(4, X64R.RAX, new X64M(X64R.RBP)));
            T("41 8B 45 00", a => a.MovRM(4, X64R.RAX, new X64M(X64R.R13)));
            T("0F B6 43 01", a => a.MovzxRM(4, X64R.RAX, 1, new X64M(X64R.RBX, 1)));
            T("41 57", a => a.Push(X64R.R15));
            T("5B", a => a.Pop(X64R.RBX));
            T("48 83 EC 38", a => a.AluRI(X64Alu.Sub, 8, X64R.RSP, 0x38));
            T("48 B8 88 77 66 55 44 33 22 11", a => a.MovRI(8, X64R.RAX, 0x1122334455667788));
            T("B8 05 00 00 00", a => a.MovRI(4, X64R.RAX, 5));
            T("B8 05 00 00 00", a => a.MovRI(8, X64R.RAX, 5));
            T("48 C7 C0 FF FF FF FF", a => a.MovRI(8, X64R.RAX, -1));
            T("0F AF C1", a => a.ImulRR(4, X64R.RAX, X64R.RCX));
            T("C1 E0 03", a => a.ShiftRI(X64Sh.Shl, 4, X64R.RAX, 3));
            T("48 D3 FA", a => a.ShiftRCl(X64Sh.Sar, 8, X64R.RDX));
            T("0F 95 C0", a => a.SetccR(X64Cc.NE, X64R.RAX));
            T("40 0F 95 C7", a => a.SetccR(X64Cc.NE, X64R.RDI));
            T("0F 4C C2", a => a.CmovRR(4, X64Cc.L, X64R.RAX, X64R.RDX));
            T("85 C0", a => a.TestRR(4, X64R.RAX, X64R.RAX));
            T("66 81 38 34 12", a => a.AluMI(X64Alu.Cmp, 2, new X64M(X64R.RAX), 0x1234));
            T("41 0F CA", a => a.Bswap(4, X64R.R10));
            T("0F AE 54 24 28", a => a.Ldmxcsr(new X64M(X64R.RSP, 0x28)));
            T("0F AE 5C 24 28", a => a.Stmxcsr(new X64M(X64R.RSP, 0x28)));
            T("F2 0F 58 CA", a => a.SseRR(0xF2, 0x58, 1, 2));
            T("F2 44 0F 10 43 08", a => a.SseRM(0xF2, 0x10, 8, new X64M(X64R.RBX, 8)));
            T("FF E2", a => a.JmpR(X64R.RDX));
            T("41 FF D3", a => a.CallR(X64R.R11));
            T("4C 8D 1D 00 00 00 00", a => { int l = a.NewLabel(); a.LeaRip(X64R.R11, l); a.Bind(l); a.Relocate(0); });
            T("EB 01 90 C3", a => { int l = a.NewLabel(); a.Jmp(l, true); a.Nop(); a.Bind(l); a.Ret(); a.Relocate(0); });
            T("0F 85 01 00 00 00 CC C3", a => { int l = a.NewLabel(); a.Jcc(X64Cc.NE, l); a.Int3(); a.Bind(l); a.Ret(); a.Relocate(0); });
            T("E9 FB 0F 00 00", a => { a.JmpTo(0x2000); a.Relocate(0x1000); });
            T("48 8B 84 24 00 01 00 00", a => a.MovRM(8, X64R.RAX, new X64M(X64R.RSP, 0x100)));
            T("4B 8D 44 ED 00", a => a.Lea(8, X64R.RAX, new X64M(X64R.R13, X64R.R13, 8)));
            T("0F 1F 40 00 66 90", a => a.Nop(6));
        }

        // ---------------------------------------------------------------- arena: W^X, allocation, reuse
        private static void ArenaTest(X64Wx wx)
        {
            var a = X64Arena.Create(new X64Options { Wx = wx, ArenaBytes = 1 << 20 }, out string? why);
            Check(a != null, "create: " + why); if (a == null) return;
            nint p = a.Alloc(100, out why), q = a.Alloc(100, out _);
            Check(p != 0 && q == p + 128 && (p & 63) == 0, "two 100-byte blocks are 128 apart, 64-aligned");
            a.Write(p, new byte[] { 0xC3, 1, 2, 3 });
            Check(*(byte*)p == 0xC3 && *(byte*)(p + 3) == 3, "the executable view reads what was written");
            Check(X64Arena.ProtectOf(p) == 0x20, $"the code page is read+execute (0x20), got 0x{X64Arena.ProtectOf(p):X}");
            if (wx == X64Wx.Dual)
            {
                nint w = a.WritableView(p);
                Check(w != 0 && w != p && X64Arena.ProtectOf(w) == 0x04, $"the writable view is read+write (0x04), got 0x{X64Arena.ProtectOf(w):X}");
                Check(*(byte*)w == 0xC3, "the two views show the same bytes");
            }
            else Check(a.Flips >= 1, "flip mode flipped the page");
            Check(a.Flushes >= 1, "FlushInstructionCache was called");
            a.Free(p, 100);
            Check(*(byte*)p == 0xCC && *(byte*)(p + 127) == 0xCC, "a freed block is filled with int3");
            nint p2 = a.Alloc(90, out _);
            Check(p2 == p && a.Reused == 1, "a freed block is reused for the same size class");
            // fill the arena: must end with "arena full", never an exception, and every page stays read+execute
            int got = 0; while (a.Alloc(65536, out why) != 0) got++;
            Check(why == "arena full" && got >= 14, $"fills up with 'arena full' after {got} 64 KB blocks ({why})");
            Check(X64Arena.ProtectOf(a.Base + (nint)a.Size - 4096) == 0x20, "the last page is read+execute too");
            bool threw = false; try { a.Write(a.Base + (nint)a.Size, new byte[1]); } catch (ArgumentException) { threw = true; }
            Check(threw, "a write outside the arena is refused");
            if (wx == X64Wx.Flip)
            {
                Exception? ex = null; var t = new Thread(() => { try { a.Write(p2, new byte[] { 0x90 }); } catch (Exception e) { ex = e; } }); t.Start(); t.Join();
                Check(ex == null && *(byte*)p2 == 0x90 && X64Arena.ProtectOf(p2) == 0x20, "flip mode takes a write from another thread (under the gate) and the page is read+execute again");
                bool free = Monitor.TryEnter(a.Gate!); if (free) Monitor.Exit(a.Gate!);
                Check(free, "the gate is free after the write");
            }
            else
            {
                Exception? ex = null; var t = new Thread(() => { try { a.Write(p2, new byte[] { 0x90 }); } catch (Exception e) { ex = e; } }); t.Start(); t.Join();
                Check(ex == null && *(byte*)p2 == 0x90, "dual mode takes a write from another thread");
            }
            nint b = a.Base; a.Dispose();
            Check(X64Arena.ProtectOf(b) != 0x20, "after Dispose the arena is gone");
            Check(a.Alloc(16, out why) == 0 && why == "arena disposed", "Alloc after Dispose is refused");
        }

        // ---------------------------------------------------------------- the empty block round trip
        private static void RoundTrip(X64Wx wx)
        {
            using var rt = Rt(wx);
            Check(rt.UnwindRegistered, "unwind tables registered");
            byte* st = (byte*)NativeMemory.AllocZeroed(256);
            // 1. the empty block: nothing but its exit
            var a = new X64Asm(); a.MovRI(4, X64Map.ExitCode, 1); a.JmpTo(rt.ExitStub);
            nint blk = rt.Install(a, out string? why);
            Check(blk != 0, "install: " + why);
            Check(rt.Run(st, blk, null) == 1, "empty block returns its exit code (Run)");
            Check(rt.RunFast(st, blk, null, out _) == 1, "empty block returns its exit code (RunFast)");
            // 2. every terminal code, with arguments
            for (int code = 0; code <= X64Runtime.TerminalMax; code++)
            {
                var b = new X64Asm(); b.MovRI(8, X64Map.ExitArg0, 0x0102030405060708 * (code + 1)); b.MovRI(8, X64Map.ExitArg1, ~(long)code); b.MovRI(4, X64Map.ExitCode, code); b.JmpTo(rt.ExitStub);
                nint at = rt.Install(b, out _);
                int rc = rt.Run(st, at, null, out var rec);
                Check(rc == code && rec.Code == code && rec.Arg0 == (ulong)(0x0102030405060708 * (code + 1)) && rec.Arg1 == (ulong)~(long)code, $"terminal code {code} with its arguments");
                rt.Free(at, b.Length);
            }
            // 3. the state pointer arrives in rbx; a block that overwrites every callee-saved register leaves the caller intact
            var c = new X64Asm();
            c.MovRR(8, X64R.RAX, X64Map.State);                      // keep the state pointer
            c.AluMI(X64Alu.Add, 8, new X64M(X64R.RAX, 0), 1);        // state[0]++
            foreach (var r in new[] { X64R.RBX, X64R.RBP, X64R.RSI, X64R.RDI, X64R.R12, X64R.R13, X64R.R14, X64R.R15 }) c.MovRI(8, r, unchecked((long)0xDEADBEEFDEADBEEF));
            c.MovRM(8, X64Map.ExitArg0, new X64M(X64R.RAX, 0)); c.MovRI(4, X64Map.ExitCode, 2); c.JmpTo(rt.ExitStub);
            nint clob = rt.Install(c, out _);
            long sum = 0, x1 = 3, x2 = 5, x3 = 7, x4 = 11, x5 = 13, x6 = 17, x7 = 19;   // live across the calls: they sit in callee-saved registers
            const int N = 200000;
            for (int i = 0; i < N; i++)
            {
                int rc = (i & 1) == 0 ? rt.Run(st, clob, null, out var rec) : rt.RunFast(st, clob, null, out rec);
                sum += rc + (long)rec.Arg0 + x1 + x2 + x3 + x4 + x5 + x6 + x7; x1 += x7; x2 ^= x1; x3 += i; x4 -= x3; x5 ^= x4; x6 += x5; x7 ^= x6;
            }
            long want = 0, y1 = 3, y2 = 5, y3 = 7, y4 = 11, y5 = 13, y6 = 17, y7 = 19;
            for (int i = 0; i < N; i++) { want += 2 + (i + 1L) + y1 + y2 + y3 + y4 + y5 + y6 + y7; y1 += y7; y2 ^= y1; y3 += i; y4 -= y3; y5 ^= y4; y6 += y5; y7 ^= y6; }
            Check(*(long*)st == N && sum == want, $"{N} round trips through a block that overwrites every callee-saved register: state {*(long*)st}, sum {(sum == want ? "ok" : "WRONG")}");
            Check(rt.Runs >= N, "runs counted");
            NativeMemory.Free(st);
        }

        // ---------------------------------------------------------------- unwind: the system can walk out of a block
        [DllImport("kernel32")] private static extern void* RtlLookupFunctionEntry(ulong pc, ulong* imageBase, void* history);
        [DllImport("kernel32")] private static extern void RtlCaptureContext(void* context);
        [DllImport("kernel32")] private static extern void* RtlVirtualUnwind(uint handlerType, ulong imageBase, ulong pc, void* entry, void* context, void** handlerData, ulong* establisher, void* pointers);
        private static nint _uwLo, _uwHi; private static int _uwFrames, _uwInArena, _uwAfter; private static ulong _uwRspBlock, _uwRspAfter, _uwRbxAfter, _uwRbxSaved;
        /// <summary>Called from a block: walk the stack the way a debugger or an exception dispatch does (RtlLookupFunctionEntry +
        /// RtlVirtualUnwind per frame) and note where the block's frame is and how far the walk gets beyond it.</summary>
        [UnmanagedCallersOnly]
        private static int UnwindProbe()
        {
            byte* raw = stackalloc byte[1232 + 16];
            byte* ctx = (byte*)((nint)(raw + 15) & ~(nint)15);   // CONTEXT (x64): 1232 bytes, 16-aligned; Rsp at 0x98, Rbx at 0x90, Rip at 0xF8
            RtlCaptureContext(ctx);
            _uwFrames = 0; _uwInArena = -1; _uwAfter = 0;
            for (int i = 0; i < 48; i++)
            {
                ulong rip = *(ulong*)(ctx + 0xF8), image;
                if (rip == 0) break;
                void* fe = RtlLookupFunctionEntry(rip, &image, null);
                bool inArena = (nint)rip >= _uwLo && (nint)rip < _uwHi;
                if (_uwInArena >= 0 && i > _uwInArena) { if (i == _uwInArena + 1) { _uwRspAfter = *(ulong*)(ctx + 0x98); _uwRbxAfter = *(ulong*)(ctx + 0x90); } if (fe == null) break; _uwAfter++; }
                if (inArena && _uwInArena < 0) { _uwInArena = i; _uwRspBlock = *(ulong*)(ctx + 0x98); _uwRbxSaved = *(ulong*)(_uwRspBlock + X64Map.FrameSize + 7 * 8); }
                _uwFrames++;
                if (fe == null) { ulong rsp = *(ulong*)(ctx + 0x98); *(ulong*)(ctx + 0xF8) = *(ulong*)rsp; *(ulong*)(ctx + 0x98) = rsp + 8; }   // a leaf
                else { void* hd; ulong est; RtlVirtualUnwind(0, image, rip, fe, ctx, &hd, &est, null); }
            }
            return 1;
        }
        private static void UnwindTest()
        {
            using var rt = Rt(X64Wx.Dual);
            ulong ib;
            uint* e0 = (uint*)RtlLookupFunctionEntry((ulong)rt.EnterStub + 2, &ib, null);
            Check(e0 != null && ib == (ulong)rt.Arena.Base && e0[0] == (uint)(rt.EnterStub - rt.Arena.Base), "the entry stub has a function entry (its prologue)");
            var a = new X64Asm();
            for (int i = 0; i < 40; i++) a.Nop(4);
            a.CallAbs64((nint)(delegate* unmanaged<int>)&UnwindProbe);
            a.JmpTo(rt.ExitStubRax);   // (the helper's 1 is the exit code. The return address is AT a jump to the exit stub: the worst case for the unwinder)
            nint blk = rt.Install(a, out _);
            uint* e1 = (uint*)RtlLookupFunctionEntry((ulong)blk + 20, &ib, null);
            Check(e1 != null && ib == (ulong)rt.Arena.Base && e1[0] == (uint)(rt.BlocksBase - rt.Arena.Base) && e1[1] == (uint)rt.Arena.Size, "a block's address has the arena-wide function entry");
            uint* e2 = (uint*)RtlLookupFunctionEntry((ulong)(rt.Arena.Base + (nint)rt.Arena.Size - 1), &ib, null);
            Check(e2 == e1, "so does the arena's last byte");
            _uwLo = rt.Arena.Base; _uwHi = rt.Arena.Base + (nint)rt.Arena.Size;
            byte* st = stackalloc byte[64];
            Check(rt.Run(st, blk, null) == 1, "block with a helper call returns");
            Check(_uwInArena >= 0, $"the stack walk from the helper sees the block's frame ({_uwFrames} frames)");
            Check(_uwAfter >= 3, $"and walks on past it into the caller: {_uwAfter} frames with unwind data beyond the native frame");
            Check(_uwRspAfter == _uwRspBlock + X64Map.FrameSize + 8 * 8 + 8, $"unwinding the block's frame takes exactly the frame, the eight pushes and the return address off the stack ({_uwRspAfter - _uwRspBlock} bytes)");
            Check(_uwRbxAfter == _uwRbxSaved, "and restores the caller's rbx from the entry stub's first push");
            _note = $" ({_uwFrames} frames, block at #{_uwInArena}, {_uwAfter} beyond)";
            nint b = rt.Arena.Base; rt.Dispose();
            Check(RtlLookupFunctionEntry((ulong)b + 0x62, &ib, null) == null, "after Dispose the function table is gone");
        }

        // ---------------------------------------------------------------- dispatcher: service exits, handlers, unknown codes
        private static long _svcCalls;
        private static nint SvcResume(object? owner, byte* state, X64ExitRec* r) { _svcCalls++; *(long*)(state + 8) += (long)r->Arg1; return (nint)r->Arg0; }
        private static nint SvcStop(object? owner, byte* state, X64ExitRec* r) { _svcCalls++; ((long[])owner!)[0]++; r->Code = 7; return 0; }
        private static nint SvcBad(object? owner, byte* state, X64ExitRec* r) => 0;
        private static void DispatcherTest()
        {
            using var rt = Rt(X64Wx.Dual);
            rt.SetHandler(16, &SvcResume); rt.SetHandler(17, &SvcStop); rt.SetHandler(18, &SvcBad);
            byte* st = (byte*)NativeMemory.AllocZeroed(64);
            // a loop: state[0] counts down; each turn leaves with service 16 asking to resume at the loop head (rdx) with r8 = 3
            var a = new X64Asm(); int head = a.NewLabel(), done = a.NewLabel();
            a.Bind(head);
            a.AluMI(X64Alu.Sub, 8, new X64M(X64Map.State, 0), 1);
            a.Jcc(X64Cc.E, done);
            a.LeaRip(X64Map.ExitArg0, head); a.MovRI(8, X64Map.ExitArg1, 3); a.MovRI(4, X64Map.ExitCode, 16); a.JmpTo(rt.ExitStub);
            a.Bind(done); a.MovRI(4, X64Map.ExitCode, 17); a.JmpTo(rt.ExitStub);
            nint blk = rt.Install(a, out _);
            var owner = new long[1];
            *(long*)st = 1000; _svcCalls = 0;
            int rc = rt.Run(st, blk, owner, out var rec);
            Check(rc == 7 && rec.Code == 7, $"the stop handler's terminal code comes back (got {rc})");
            Check(_svcCalls == 1000 && *(long*)(st + 8) == 999 * 3 && owner[0] == 1 && rt.ServiceExits == 1000, $"999 resumes and 1 stop were served ({_svcCalls} calls, state {*(long*)(st + 8)})");
            *(long*)st = 500; *(long*)(st + 8) = 0;
            Check(rt.RunFast(st, blk, owner, out _) == 7 && *(long*)(st + 8) == 499 * 3, "the same through RunFast");
            // an exit code nobody handles, and a handler that stops without a terminal code: both are loud bugs, not silent
            var b = new X64Asm(); b.MovRI(4, X64Map.ExitCode, 99); b.JmpTo(rt.ExitStub); nint bad = rt.Install(b, out _);
            bool threw = false; try { rt.Run(st, bad, null); } catch (InvalidOperationException) { threw = true; }
            Check(threw, "an exit code without a handler throws");
            var c = new X64Asm(); c.MovRI(4, X64Map.ExitCode, 18); c.JmpTo(rt.ExitStub); nint bad2 = rt.Install(c, out _);
            threw = false; try { rt.Run(st, bad2, null); } catch (InvalidOperationException) { threw = true; }
            Check(threw, "a handler that stops without a terminal code throws");
            threw = false; try { rt.SetHandler(3, &SvcBad); } catch (ArgumentOutOfRangeException) { threw = true; }
            Check(threw, "a terminal code cannot get a handler");
            NativeMemory.Free(st);
        }

        // ---------------------------------------------------------------- native chaining: patchable links between blocks
        private static void LinkTest()
        {
            foreach (var wx in new[] { X64Wx.Dual, X64Wx.Flip })
            {
                using var rt = Rt(wx);
                byte* st = (byte*)NativeMemory.AllocZeroed(64);
                nint[] tail = new nint[3];
                for (int i = 0; i < 3; i++) { var t = new X64Asm(); t.AluMI(X64Alu.Add, 8, new X64M(X64Map.State, 0), 10 + i); t.MovRI(4, X64Map.ExitCode, 2 + i); t.JmpTo(rt.ExitStub); tail[i] = rt.Install(t, out _); }
                var a = new X64Asm(); a.AluMI(X64Alu.Add, 8, new X64M(X64Map.State, 0), 1); int site = a.JmpLink(tail[0]);
                nint head = rt.Install(a, out _);
                Check((head + site & 3) == 0, "the link's rel32 field is 4-byte aligned");
                Check(rt.Run(st, head, null) == 2 && *(long*)st == 11, $"{wx}: block chains into its first target");
                rt.Arena.PatchRel32(head + site, tail[1]);
                Check(rt.Run(st, head, null) == 3 && *(long*)st == 11 + 12, $"{wx}: after a patch it chains into the second");
                long sum = 0; for (int i = 0; i < 3000; i++) { rt.Arena.PatchRel32(head + site, tail[i % 3]); sum += rt.RunFast(st, head, null, out _); }
                Check(sum == 3000 * 3 && rt.Arena.Patches == 3001, $"{wx}: 3000 patch + run turns");
                Check(X64Arena.ProtectOf(head) == 0x20, $"{wx}: the page is read+execute after patching");
                NativeMemory.Free(st);
            }
        }

        // ---------------------------------------------------------------- encoder: run random instructions against a model
        private const int F = 16, MemAt = 17 * 8, MemLen = 512;   // the test block: 16 registers, the flags, then a scratch memory
        private const ulong FlAll = 0x8D5, FlNoAf = 0x8C5;
        private static ulong Msk(int size) => size == 8 ? ulong.MaxValue : (1UL << size * 8) - 1;
        private static ulong Put(ulong old, int size, ulong v) => size == 8 ? v : size == 4 ? (uint)v : old & ~Msk(size) | v & Msk(size);
        private static ulong Sx(ulong v, int size) => size == 1 ? (ulong)(sbyte)v : size == 2 ? (ulong)(short)v : size == 4 ? (ulong)(int)v : v;
        private static ulong Flags(ulong r, int size, bool cf, bool of, bool af)
        {
            r &= Msk(size);
            ulong f = (cf ? 1UL : 0) | (of ? 0x800UL : 0) | (af ? 0x10UL : 0) | (r == 0 ? 0x40UL : 0) | (r >> size * 8 - 1 != 0 ? 0x80UL : 0);
            if ((System.Numerics.BitOperations.PopCount((uint)(r & 0xFF)) & 1) == 0) f |= 4;
            return f;
        }
        /// <summary>The model of the eight ALU operations: the result (unchanged a for CMP) and the six arithmetic flags.</summary>
        private static (ulong R, ulong Fl) Alu(X64Alu op, int size, ulong a, ulong b, bool cin)
        {
            ulong m = Msk(size); a &= m; b &= m; int sh = size * 8 - 1; ulong c = cin ? 1UL : 0, r;
            switch (op)
            {
                case X64Alu.Add: case X64Alu.Adc:
                    if (op == X64Alu.Add) c = 0;
                    r = a + b + c & m;
                    return (r, Flags(r, size, (UInt128)a + b + c > m, ((a ^ r) & (b ^ r)) >> sh != 0, ((a ^ b ^ r) & 0x10) != 0));
                case X64Alu.Sub: case X64Alu.Sbb: case X64Alu.Cmp:
                    if (op != X64Alu.Sbb) c = 0;
                    r = a - b - c & m;
                    return (op == X64Alu.Cmp ? a : r, Flags(r, size, (UInt128)a < (UInt128)b + c, ((a ^ b) & (a ^ r)) >> sh != 0, ((a ^ b ^ r) & 0x10) != 0));
                case X64Alu.And: r = a & b; break;
                case X64Alu.Or: r = a | b; break;
                default: r = a ^ b; break;
            }
            return (r, Flags(r, size, false, false, false));
        }
        private static bool Cond(X64Cc cc, ulong fl)
        {
            bool cf = (fl & 1) != 0, pf = (fl & 4) != 0, zf = (fl & 0x40) != 0, sf = (fl & 0x80) != 0, of = (fl & 0x800) != 0;
            bool v = ((int)cc >> 1) switch { 0 => of, 1 => cf, 2 => zf, 3 => cf || zf, 4 => sf, 5 => pf, 6 => sf != of, _ => zf || sf != of };
            return ((int)cc & 1) != 0 ? !v : v;
        }

        private static void EncoderExec(int seed)
        {
            using var rt = Rt(X64Wx.Dual, bytes: 16L << 20);
            var rng = new Random(seed);
            ulong* st = (ulong*)NativeMemory.AllocZeroed(MemAt + MemLen + 64);
            ulong* want = stackalloc ulong[F + 1];
            byte* mem = (byte*)st + MemAt; byte[] wantMem = new byte[MemLen];
            int[] sizes = { 1, 2, 4, 8 };
            int cases = 0, bad = 0; var perKind = new int[24];
            X64R Reg(params X64R[] not) { for (;;) { var r = (X64R)rng.Next(16); if (r != X64R.RSP && Array.IndexOf(not, r) < 0) return r; } }
            ulong Val() => rng.Next(6) switch { 0 => 0, 1 => ulong.MaxValue, 2 => 0x8000000000000000 >> rng.Next(64), 3 => (ulong)rng.Next(256), 4 => 0x7FFFFFFFFFFFFFFFUL >> rng.Next(64), _ => (ulong)rng.NextInt64() ^ (ulong)rng.NextInt64() << 1 };
            for (int iter = 0; iter < 24000; iter++)
            {
                int kind = iter % 24, size = sizes[rng.Next(4)];
                // the pointer register: holds the test block's address, so it is not an operand
                X64R p = rng.Next(2) == 0 ? X64R.RBX : X64R.R11;
                X64R d = Reg(p), s = Reg(p);
                for (int i = 0; i < 16; i++) st[i] = Val();
                rng.NextBytes(new Span<byte>(mem, MemLen)); new Span<byte>(mem, MemLen).CopyTo(wantMem);
                bool cin = rng.Next(2) != 0;
                var op = (X64Alu)rng.Next(8); var cc = (X64Cc)rng.Next(16); var sop = new[] { X64Sh.Rol, X64Sh.Ror, X64Sh.Shl, X64Sh.Shr, X64Sh.Sar }[rng.Next(5)];
                int imm = rng.Next(3) switch { 0 => rng.Next(-128, 128), 1 => rng.Next(), _ => -rng.Next() }; if (size == 1) imm = (sbyte)imm; else if (size == 2) imm = (short)imm;
                // the memory operand: [base + index * scale + disp] somewhere inside the scratch memory
                X64R mb = Reg(p), mi = Reg(p, mb); int scale = 1 << rng.Next(4); bool hasIdx = rng.Next(3) != 0;
                int disp = rng.Next(4) switch { 0 => 0, 1 => rng.Next(-128, 128), _ => rng.Next(-100000, 100000) };
                int target = 64 + rng.Next(MemLen - 128); ulong idxVal = (ulong)rng.Next(16);
                bool usesMem = kind is 4 or 5 or 6 or 7 or 8 or 9 or 16;
                if (usesMem)
                {
                    while (d == mb || d == mi && hasIdx) d = Reg(p, mb, mi);
                    while (s == mb || s == mi && hasIdx) s = Reg(p, mb, mi);
                    st[(int)mi] = idxVal; st[(int)mb] = (ulong)((long)(mem + target) - disp - (hasIdx ? (long)idxVal * scale : 0));
                }
                var m = hasIdx ? new X64M(mb, mi, scale, disp) : new X64M(mb, disp);
                for (int i = 0; i < 16; i++) want[i] = st[i];
                ulong fl0 = cin ? 1UL : 0, flMask = 0, wfl = 0;
                ulong D = want[(int)d], S = want[(int)s];
                ulong MemRd(int sz) { ulong v = 0; for (int i = sz - 1; i >= 0; i--) v = v << 8 | wantMem[target + i]; return v; }
                void MemWr(int sz, ulong v) { for (int i = 0; i < sz; i++) wantMem[target + i] = (byte)(v >> 8 * i); }

                var a = new X64Asm();
                if (p != X64R.RBX) a.MovRR(8, p, X64R.RBX);
                for (int i = 0; i < 16; i++) if (i != 4 && i != (int)p) a.MovRM(8, (X64R)i, new X64M(p, i * 8));
                // flags in: CF as chosen (the add clears it)
                a.MovMI(4, X64Map.Slot(X64Map.SlotFree), 0); a.AluMI(X64Alu.Add, 4, X64Map.Slot(X64Map.SlotFree), 0); if (cin) a.Stc();
                switch (kind)
                {
                    case 0: a.MovRR(size, d, s); want[(int)d] = Put(D, size, S); break;
                    case 1: { long v = size == 8 ? (long)Val() : imm; a.MovRI(size, d, v); want[(int)d] = Put(D, size, (ulong)v); break; }
                    case 2: { a.AluRR(op, size, d, s); var (r, f) = Alu(op, size, D, d == s ? D : S, cin); if (op != X64Alu.Cmp) want[(int)d] = Put(D, size, r); wfl = f; flMask = op is X64Alu.And or X64Alu.Or or X64Alu.Xor ? FlNoAf : FlAll; break; }
                    case 3: { a.AluRI(op, size, d, imm); var (r, f) = Alu(op, size, D, (ulong)(long)imm, cin); if (op != X64Alu.Cmp) want[(int)d] = Put(D, size, r); wfl = f; flMask = op is X64Alu.And or X64Alu.Or or X64Alu.Xor ? FlNoAf : FlAll; break; }
                    case 4: { a.AluRM(op, size, d, m); var (r, f) = Alu(op, size, D, MemRd(size), cin); if (op != X64Alu.Cmp) want[(int)d] = Put(D, size, r); wfl = f; flMask = op is X64Alu.And or X64Alu.Or or X64Alu.Xor ? FlNoAf : FlAll; break; }
                    case 5: { a.AluMR(op, size, m, s); var (r, f) = Alu(op, size, MemRd(size), S, cin); MemWr(size, r); wfl = f; flMask = op is X64Alu.And or X64Alu.Or or X64Alu.Xor ? FlNoAf : FlAll; break; }
                    case 6: a.MovRM(size, d, m); want[(int)d] = Put(D, size, MemRd(size)); break;
                    case 7: a.MovMR(size, m, s); MemWr(size, S); break;
                    case 8: { int iv = size == 8 ? imm : imm; a.MovMI(size, m, iv); MemWr(size, (ulong)(long)iv); break; }
                    case 9: { int ls = size < 4 ? 4 : size; a.Lea(ls, d, m); want[(int)d] = Put(D, ls, (ulong)(long)(mem + target)); break; }
                    case 10: { a.TestRR(size, d, s); wfl = Alu(X64Alu.And, size, D, S, false).Fl; flMask = FlNoAf; break; }
                    case 11: { int ds = size < 2 ? 2 : size, ss = rng.Next(2) + 1; if (ss >= ds) ss = 1; bool sx = rng.Next(2) != 0;
                        if (sx) a.MovsxRR(ds, d, ss, s); else a.MovzxRR(ds, d, ss, s);
                        want[(int)d] = Put(D, ds, sx ? Sx(S & Msk(ss), ss) : S & Msk(ss)); break; }
                    case 12: { int cnt = rng.Next(1, size * 8); a.ShiftRI(sop, size, d, cnt); want[(int)d] = Put(D, size, Shift(sop, size, D, cnt)); break; }
                    case 13: { while (d == X64R.RCX) d = Reg(p); D = want[(int)d]; int cnt = (int)(want[1] & (size == 8 ? 63UL : 31)); a.ShiftRCl(sop, size, d);
                        want[(int)d] = Put(D, size, Shift(sop, size, D, cnt)); break; }
                    case 14: { int ms = size < 2 ? 2 : size; a.ImulRR(ms, d, s); want[(int)d] = Put(D, ms, (ulong)((long)Sx(D & Msk(ms), ms) * (long)Sx((d == s ? D : S) & Msk(ms), ms))); break; }
                    case 15: { a.AluRR(X64Alu.Cmp, 8, d, s); a.SetccR(cc, d); ulong f = Alu(X64Alu.Cmp, 8, D, S, false).Fl; want[(int)d] = Put(D, 1, Cond(cc, f) ? 1UL : 0); wfl = f; flMask = FlAll; break; }
                    case 16: { int cs = size < 2 ? 2 : size; X64R t = Reg(p, d, s, mb, mi); a.AluRR(X64Alu.Cmp, 8, d, s); a.CmovRM(cs, cc, t, m); ulong f = Alu(X64Alu.Cmp, 8, D, S, false).Fl;
                        ulong T = want[(int)t]; want[(int)t] = Cond(cc, f) ? Put(T, cs, MemRd(cs)) : cs == 4 ? (uint)T : T; wfl = f; flMask = FlAll; break; }
                    case 17: { int which = rng.Next(4);
                        if (which == 0) { a.NotR(size, d); want[(int)d] = Put(D, size, ~D); }
                        else if (which == 1) { a.NegR(size, d); var (r, f) = Alu(X64Alu.Sub, size, 0, D, false); want[(int)d] = Put(D, size, r); wfl = f; flMask = FlAll; }
                        else if (which == 2) { a.IncR(size, d); var (r, f) = Alu(X64Alu.Add, size, D, 1, false); want[(int)d] = Put(D, size, r); wfl = f & ~1UL | fl0; flMask = FlAll; }
                        else { a.DecR(size, d); var (r, f) = Alu(X64Alu.Sub, size, D, 1, false); want[(int)d] = Put(D, size, r); wfl = f & ~1UL | fl0; flMask = FlAll; }
                        break; }
                    case 18: { a.XchgRR(size, d, s); if (d != s) { want[(int)d] = Put(D, size, S); want[(int)s] = Put(S, size, D); } else if (size == 4) want[(int)d] = (uint)D; break; }
                    case 19: { int bs = size < 4 ? 4 : size; a.Bswap(bs, d); want[(int)d] = bs == 8 ? System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(D) : System.Buffers.Binary.BinaryPrimitives.ReverseEndianness((uint)D); break; }
                    case 20: { int cs = size < 2 ? 2 : size; a.AluRR(X64Alu.Cmp, 8, d, s); X64R t = Reg(p, d, s); a.CmovRR(cs, cc, t, s); ulong f = Alu(X64Alu.Cmp, 8, D, S, false).Fl;
                        ulong T = want[(int)t]; want[(int)t] = Cond(cc, f) ? Put(T, cs, S) : cs == 4 ? (uint)T : T; wfl = f; flMask = FlAll; break; }
                    case 21: { int ms = size < 2 ? 2 : size; a.ImulRRI(ms, d, s, imm); want[(int)d] = Put(D, ms, (ulong)((long)Sx(S & Msk(ms), ms) * imm)); break; }
                    case 22: { // a conditional jump over a mov, both lengths: the label machinery
                        bool near = rng.Next(2) != 0; int skip = a.NewLabel(); a.AluRR(X64Alu.Cmp, 8, d, s); a.Jcc(cc, skip, near); a.MovRI(8, d, 0x5555); a.Bind(skip);
                        ulong f = Alu(X64Alu.Cmp, 8, D, S, false).Fl; if (!Cond(cc, f)) want[(int)d] = 0x5555; wfl = f; flMask = FlAll; break; }
                    default: { int ts = size; a.TestRI(ts, d, imm); wfl = Alu(X64Alu.And, ts, D, (ulong)(long)imm, false).Fl; flMask = FlNoAf; break; }
                }
                a.Pushfq();
                for (int i = 0; i < 16; i++) if (i != 4 && i != (int)p) a.MovMR(8, new X64M(p, i * 8), (X64R)i);
                a.Pop(X64R.RAX); a.MovMR(8, new X64M(p, F * 8), X64R.RAX);
                a.MovRI(4, X64Map.ExitCode, 1); a.JmpTo(rt.ExitStub);
                nint blk = rt.Install(a, out string? why);
                if (blk == 0) { Check(false, "install: " + why); break; }
                rt.RunFast((byte*)st, blk, null, out _);
                rt.Free(blk, a.Length);
                want[(int)p] = st[(int)p]; want[4] = st[4];
                bool ok = true;
                for (int i = 0; i < 16; i++) ok &= st[i] == want[i];
                ok &= (st[F] & flMask) == (wfl & flMask);
                ok &= new Span<byte>(mem, MemLen).SequenceEqual(wantMem);
                cases++; perKind[kind]++;
                if (!ok && bad++ < 8)
                {
                    string diff = ""; for (int i = 0; i < 16; i++) if (st[i] != want[i]) diff += $" {(X64R)i}={st[i]:X} want {want[i]:X}";
                    Console.WriteLine($"  FAIL [encoder-exec] iter {iter} kind {kind} size {size} d={d} s={s} p={p} op={op} cc={cc} sop={sop} imm={imm:X} mem=[{mb}+{(hasIdx ? mi + "*" + scale : "-")}+{disp:X}] code {Hex(a.Span)}:{diff} flags {st[F] & flMask:X} want {wfl & flMask:X}");
                }
            }
            Check(bad == 0, $"{bad} of {cases} random instructions differ from the model");
            Check(cases == 24000, $"{cases} cases ran");
            Check(rt.Arena.Live <= 1024, $"every test block was freed (live {rt.Arena.Live})");
            _note = $" ({cases} instructions executed, 24 instruction kinds x 1000, all 15 usable registers)";
            NativeMemory.Free(st);
        }
        private static ulong Shift(X64Sh op, int size, ulong v, int cnt)
        {
            int bits = size * 8; ulong m = Msk(size); v &= m;
            switch (op)
            {
                case X64Sh.Shl: return v << cnt & m;
                case X64Sh.Shr: return v >> cnt;
                case X64Sh.Sar: return (ulong)((long)Sx(v, size) >> cnt) & m;
                case X64Sh.Rol: cnt %= bits; return cnt == 0 ? v : (v << cnt | v >> bits - cnt) & m;
                default: cnt %= bits; return cnt == 0 ? v : (v >> cnt | v << bits - cnt) & m;
            }
        }

        // ---------------------------------------------------------------- MXCSR pin (lane L7's option)
        private static void MxcsrTest()
        {
            using var rt = Rt(X64Wx.Dual, new X64Layout { PinMxcsr = true });
            uint* st = (uint*)NativeMemory.AllocZeroed(64);
            // the block stores the MXCSR it runs under, then loads a different one (round toward zero) and leaves
            var a = new X64Asm();
            a.Stmxcsr(new X64M(X64Map.State, 0)); a.MovMI(4, new X64M(X64Map.State, 4), 0x7F80); a.Ldmxcsr(new X64M(X64Map.State, 4));
            a.MovRI(4, X64Map.ExitCode, 1); a.JmpTo(rt.ExitStub);
            nint blk = rt.Install(a, out _);
            rt.Run((byte*)st, blk, null);
            Check(st[0] == 0x1F80, $"a block runs under MXCSR 1F80 (got {st[0]:X})");
            double[] v = { 0.1, 0.2 };
            Check(BitConverter.DoubleToInt64Bits(v[0] + v[1]) == 0x3FD3333333333334, "the caller's rounding mode is back after a block changed it (0.1 + 0.2 rounds to nearest)");
            // and without the pin a block sees the caller's MXCSR, whatever it is (documented: lane L7 decides)
            using var rt2 = Rt(X64Wx.Dual);
            var b = new X64Asm(); b.Stmxcsr(new X64M(X64Map.State, 8)); b.MovRI(4, X64Map.ExitCode, 1); b.JmpTo(rt2.ExitStub);
            rt2.Run((byte*)st, rt2.Install(b, out _), null);
            Check((st[2] & 0x7F80) == 0x1F80, $".NET's own MXCSR control bits are 1F80 (got {st[2]:X})");
            NativeMemory.Free(st);
        }

        // ---------------------------------------------------------------- X86_X64DENY
        private static void DenyTest()
        {
            string? env = Environment.GetEnvironmentVariable("X86_X64DENY");
            try
            {
                var bad = X64Rt.Deny.Parse("k3, kind:7;op:89 op:0FAF shl-cl  K200, op:zz kind:999 a+b");
                long h0 = X64Rt.Deny.Hits;
                Check(X64Rt.Deny.Kind(3) && X64Rt.Deny.Kind(7) && X64Rt.Deny.Kind(200) && !X64Rt.Deny.Kind(4), "kinds by number");
                Check(X64Rt.Deny.Op(0x89) && X64Rt.Deny.Op(0x0FAF) && !X64Rt.Deny.Op(0x8B), "opcodes by hex");
                Check(X64Rt.Deny.Name("SHL-CL") && !X64Rt.Deny.Name("shr-cl"), "names, case-blind");
                Check(X64Rt.Deny.Hits - h0 == 6 && X64Rt.Deny.KindHits[3] >= 1, $"every hit is counted ({X64Rt.Deny.Hits - h0})");
                Check(bad.Count == 3 && bad.Contains("op:zz") && bad.Contains("kind:999") && bad.Contains("a+b"), "bad tokens are reported, not swallowed: " + string.Join(" ", bad));
                Check(X64Rt.Deny.Any && X64Rt.Deny.Describe().Contains("ignored tokens"), "Describe names them");
                X64Rt.Deny.Parse("all");
                Check(X64Rt.Deny.Kind(1) && X64Rt.Deny.Op(0x01) && X64Rt.Deny.Name("anything"), "'all' denies everything");
                X64Rt.Deny.Parse(null);
                Check(!X64Rt.Deny.Any && !X64Rt.Deny.Kind(3) && !X64Rt.Deny.Op(0x89), "empty = nothing denied (the default)");
            }
            finally { X64Rt.Deny.Parse(env); }
        }

        // ---------------------------------------------------------------- the arena-failure path
        private static void ArenaFailure()
        {
            foreach (var wx in new[] { X64Wx.Dual, X64Wx.Flip })
                foreach (string stage in new[] { "reserve", "map", "commit", "protect", "unwind", "probe" })
                {
                    if (wx == X64Wx.Flip && stage == "map" || wx == X64Wx.Dual && stage == "protect") continue;   // (stages the mode does not have)
                    var rt = X64Runtime.Start(new X64Options { Wx = wx, Fail = stage, ArenaBytes = 1 << 20 }, out string? why);
                    Check(rt == null && !string.IsNullOrEmpty(why), $"{wx}: a failure at '{stage}' stops the start with a reason ({why})");
                    rt?.Dispose();
                }
            // sizes out of range
            var a0 = X64Arena.Create(new X64Options { ArenaBytes = 0 }, out string? w2);
            var a1 = X64Arena.Create(new X64Options { ArenaBytes = 1L << 40 }, out string? w3);
            Check(a0 == null && a1 == null && w2 != null && w3 != null, $"arena sizes out of range are refused ({w2}; {w3})");
            // no leak: 300 failed starts and 300 good start / dispose pairs leave the address space as it was
            long before = System.Diagnostics.Process.GetCurrentProcess().VirtualMemorySize64;
            for (int i = 0; i < 300; i++)
            {
                X64Runtime.Start(new X64Options { Wx = (i & 1) == 0 ? X64Wx.Dual : X64Wx.Flip, Fail = (i % 3) switch { 0 => "unwind", 1 => "probe", _ => "commit" }, ArenaBytes = 64 << 20 }, out _)?.Dispose();
                using var ok = Rt((i & 1) == 0 ? X64Wx.Dual : X64Wx.Flip, bytes: 64 << 20);
            }
            long after = System.Diagnostics.Process.GetCurrentProcess().VirtualMemorySize64;
            Check(after - before < 256L << 20, $"600 starts (300 failing) of 64 MB arenas leak no address space: {(after - before) >> 20} MB change");
            _note = $" (address space change after 600 starts: {(after - before) >> 20} MB)";
        }

#if !X64RT_ALONE   // the two tests that need the backend class (X64Backend.Core.cs): real-build mode only
        // ---------------------------------------------------------------- the kill switch: loud, counted, the backend says Unavailable
        private static void KillSwitchTest()
        {
            string? fail = Environment.GetEnvironmentVariable("X86_X64FAIL"), kill = Environment.GetEnvironmentVariable("X86_X64KILL");
            var err = Console.Error;
            try
            {
                foreach (string how in new[] { "fail-reserve", "fail-unwind", "kill-env", "kill-later" })
                {
                    X64Rt.ResetForTests();
                    Environment.SetEnvironmentVariable("X86_X64FAIL", how.StartsWith("fail-") ? how[5..] : null);
                    Environment.SetEnvironmentVariable("X86_X64KILL", how == "kill-env" ? "1" : null);
                    var sw = new StringWriter(); Console.SetError(sw);
                    var be = new X64Backend();
                    if (how == "kill-later") { Check(be.Available, "kill-later: the backend started"); X64Rt.Kill("test: verify failed"); }
                    bool compiled = be.Compile(null!, new JitRegion(), out var code, out var why, out _, out _);
                    bool compiled2 = be.Compile(null!, new JitRegion(), out _, out _, out _, out _);
                    Console.SetError(err);
                    string log = sw.ToString();
                    Check(!be.Available && be.WhyUnavailable != null, $"{how}: the backend is unavailable with a reason ({be.WhyUnavailable})");
                    Check(!compiled && !compiled2 && why == JitDecline.Unavailable && code.Native == 0, $"{how}: Compile declines with Unavailable");
                    Check(log.Contains("*** KILL SWITCH ***") && log.Contains("NOT an x64 run"), $"{how}: it is said loudly on stderr");
                    Check(log.Split("KILL SWITCH").Length - 1 == 1, $"{how}: once, not per region");
                    Check(X64Rt.Kills == 1 && X64Rt.Counted("kill") == 1 && X64Rt.Counted("decline-unavailable") == 2, $"{how}: counted (kills {X64Rt.Kills}, declines {X64Rt.Counted("decline-unavailable")})");
                    Check(X64Rt.Summary().Contains("OFF (kill switch:"), $"{how}: the run's summary says OFF: {X64Rt.Summary()}");
                }
                // and the good path: started, said once, available
                X64Rt.ResetForTests();
                Environment.SetEnvironmentVariable("X86_X64FAIL", null); Environment.SetEnvironmentVariable("X86_X64KILL", null);
                var sw2 = new StringWriter(); Console.SetError(sw2);
                var good = new X64Backend(); var good2 = new X64Backend();
                Console.SetError(err);
                Check(good.Available && good2.Available && good.WhyUnavailable == null && X64Rt.Kills == 0, "without a failure the backend is available");
                Check(sw2.ToString().Split("native runtime started").Length - 1 == 1, "the start is logged once: " + sw2.ToString().Trim());
                Check(X64Rt.Summary().Contains("x86 x64 runtime: on, "), "summary: " + X64Rt.Summary());
            }
            finally
            {
                Console.SetError(err);
                Environment.SetEnvironmentVariable("X86_X64FAIL", fail); Environment.SetEnvironmentVariable("X86_X64KILL", kill);
                X64Rt.ResetForTests();
            }
        }

        // ---------------------------------------------------------------- the seam: IJitBackend over a region
        private const byte TestKind = 250, TestKindDecline = 251, TestKindNone = 252;
        private static void BackendSeam()
        {
            using var rt = Rt(X64Wx.Dual, bytes: 16 << 20);
            long stubs = rt.Arena.Live;
            IJitBackend be = new X64Backend(rt);
            var xb = (X64Backend)be;
            X64Rt.Deny.Parse(null);   // (this test's expectations are for an empty deny list; the environment's is put back in step 2)
            Check(be.Kind == JitBackendKind.X64 && be.Name == "x64" && be.Available && be.WhyUnavailable == null && be.SizeMax > 0, "the backend's identity");
            // 1. the EMPTY region: compiles to a block with no entry; running any entry declines (counted), -1 declines quietly
            Check(be.Compile(null!, new JitRegion(), out var empty, out var why, out _, out _) && empty.Native != 0 && empty.Backend == JitBackendKind.X64 && empty.NativeInstrs == 0, $"an empty region compiles ({why})");
            Check(be.Run(null!, empty, -1) == JIT_DECLINE && xb.RunsBadEntry == 0, "entry -1 declines (the IL backend's 'compile only')");
            Check(be.Run(null!, empty, 0) == JIT_DECLINE && xb.RunsBadEntry == 1 && X64Rt.Counted("run-bad-entry") >= 1, "an entry past the end declines and is counted");
            // 2. a form without an emitter, a form whose emitter gives up, and a denied Kind: each compiles to an interpreter site (counted),
            //    never to a silent fallback, and whatever the emitter wrote before giving up is gone
            var r1 = new JitRegion { Start = 0x1000, Pas = new uint[] { 0x1000, 0x1002 }, Ins = new[] { new DEntry { Kind = TestKind, Len = 2 }, new DEntry { Kind = TestKindNone, Len = 2 } }, Lo = 0x1000, Hi = 0x1004 };
            xb.Register(TestKind, c => { c.A.AluMI(X64Alu.Add, 8, new X64M(X64Map.State, 0), 1); return true; });
            xb.Register(TestKindDecline, c => { c.A.AluMI(X64Alu.Add, 8, new X64M(X64Map.State, 0), 100); return c.Interp(X64Why.Guard); });
            long* st = (long*)xb.StateForTests();
            long n0 = X64Backend.SitesInterp[TestKindNone, (int)X64Why.NoEmitter];
            Check(be.Compile(null!, r1, out var b1, out why, out _, out _) && b1.NativeInstrs == 1 && b1.OutOfLineInstrs == 1 && X64Backend.SitesInterp[TestKindNone, (int)X64Why.NoEmitter] == n0 + 1, $"a form without an emitter is an interpreter site, counted ({why})");
            *st = 0; Check(be.Run(null!, b1, 0) == JIT_DECLINE && *st == 1, "the block runs up to it and asks for the interpreter there");
            r1.Ins[1].Kind = TestKindDecline; n0 = X64Backend.SitesInterp[TestKindDecline, (int)X64Why.Guard];
            Check(be.Compile(null!, r1, out var b2, out why, out _, out _) && b2.NativeInstrs == 1 && b2.OutOfLineInstrs == 1 && X64Backend.SitesInterp[TestKindDecline, (int)X64Why.Guard] == n0 + 1, "an emitter that gives up is an interpreter site with its reason");
            *st = 0; Check(be.Run(null!, b2, 0) == JIT_DECLINE && *st == 1, "and what it had emitted is gone");
            X64Rt.Deny.Parse("k" + TestKind); n0 = X64Backend.SitesInterp[TestKind, (int)X64Why.Denied];
            Check(be.Compile(null!, r1, out var b3, out why, out _, out _) && b3.NativeInstrs == 0 && b3.OutOfLineInstrs == 2 && X64Backend.SitesInterp[TestKind, (int)X64Why.Denied] == n0 + 1 && X64Rt.Deny.KindHits[TestKind] >= 1, "X86_X64DENY sends a Kind to the interpreter: Denied, counted");
            *st = 0; Check(be.Run(null!, b3, 0) == JIT_DECLINE && *st == 0, "and nothing of it runs natively");
            X64Rt.Deny.Parse(Environment.GetEnvironmentVariable("X86_X64DENY"));
            be.Release(null!, b1); be.Release(null!, b2); be.Release(null!, b3);
            // 3. a region of N test instructions: every instruction is an entry point (entry k runs N - k of them), then OK
            const int N = 37;
            var rn = new JitRegion { Start = 0x2000, Pas = Enumerable.Range(0, N).Select(i => (uint)(0x2000 + i)).ToArray(), Ins = Enumerable.Repeat(new DEntry { Kind = TestKind, Len = 1 }, N).ToArray(), Lo = 0x2000, Hi = 0x2000 + N };
            Check(be.Compile(null!, rn, out var blk, out why, out _, out _) && blk.NativeInstrs == N && blk.OutOfLineInstrs == 0 && blk.Size > 0, $"a region of {N} instructions compiles ({why}, {blk.Size} bytes)");
            bool all = true;
            for (int k = 0; k < N; k++) { *st = 0; int rc = be.Run(null!, blk, k); all &= rc == OK && *st == N - k; }
            Check(all, "each of its entries runs from that instruction to the end and returns OK");
            // 4. shrink: Take() gives a smaller region that compiles the same way
            var half = rn.Take(Enumerable.Range(0, N / 2).ToArray());
            Check(be.Compile(null!, half, out var blk2, out _, out _, out _) && blk2.NativeInstrs == N / 2 && blk2.Size < blk.Size, "JitRegion.Take (the shrink loop) gives a smaller block");
            *st = 0; Check(be.Run(null!, blk2, 0) == OK && *st == N / 2, "which runs");
            // 5. Release gives the space back; compile + release 20000 times does not grow the arena
            be.Compile(null!, rn, out var first, out _, out _, out _); be.Release(null!, first);
            long used0 = rt.Arena.Used, rel0 = xb.Released;
            for (int i = 0; i < 20000; i++) { be.Compile(null!, rn, out var t, out _, out _, out _); be.Release(null!, t); }
            Check(rt.Arena.Used == used0 && xb.Released == rel0 + 20000, $"20000 compile + release pairs reuse the same space (used {rt.Arena.Used} = {used0})");
            be.Release(null!, blk); be.Release(null!, blk2); be.Release(null!, empty);
            Check(rt.Arena.Live == stubs, $"after releasing everything only the stubs are live ({rt.Arena.Live} bytes)");
            // 6. compiling from worker threads at once is safe (dual mode)
            int okThreads = 0; var blocks = new System.Collections.Concurrent.ConcurrentBag<JitBlockCode>();
            var th = Enumerable.Range(0, 8).Select(tn => new Thread(() => { bool ok = true; for (int i = 0; i < 300; i++) { ok &= be.Compile(null!, rn, out var t, out _, out _, out _); blocks.Add(t); } if (ok) Interlocked.Increment(ref okThreads); })).ToArray();
            foreach (var t in th) t.Start(); foreach (var t in th) t.Join();
            all = blocks.Count == 2400 && blocks.Select(b => b.Native).Distinct().Count() == 2400;
            foreach (var b in blocks) { *st = 0; all &= be.Run(null!, b, 5) == OK && *st == N - 5; }
            Check(okThreads == 8 && all, "8 threads compiled 2400 blocks at once: all distinct, all run");
            // 7. X86_X64WX=flip: any thread installs, under the arena's gate, which the running thread holds while it is in native code (lane CORE
            //    VERIFY: the old rule 'only the thread that started the runtime' crashed StarCraft with background compiling)
            {
                using var frt = Rt(X64Wx.Flip, bytes: 1 << 20);
                var fb = new X64Backend(frt); fb.Register(TestKind, c => { c.A.Nop(); return true; });
                bool onOwner = fb.Compile(null!, rn, out var fo, out _, out _, out _), onWorker = false; JitDecline fw = JitDecline.None; JitBlockCode wo = default;
                var wt = new Thread(() => onWorker = fb.Compile(null!, rn, out wo, out fw, out _, out _)); wt.Start(); wt.Join();
                Check(onOwner && fb.Run(null!, fo, 0) == OK, "flip mode: the starting thread compiles and runs");
                Check(onWorker && fw == JitDecline.None && fb.Run(null!, wo, 0) == OK, $"flip mode: a worker thread's Compile installs too (under the gate), and its block runs ({fw})");
                // a worker installs and releases blocks as fast as it can while this thread runs one: no page is flipped under running code
                bool stop = false; long made = 0, failed = 0;
                var churn = new Thread(() => { while (!Volatile.Read(ref stop)) { if (fb.Compile(null!, rn, out var x, out _, out _, out _)) { made++; fb.Release(null!, in x); } else failed++; } }) { IsBackground = true };
                churn.Start();
                long ran = 0, badRun = 0; var fsw = System.Diagnostics.Stopwatch.StartNew();
                try { while (fsw.ElapsedMilliseconds < 400) { if (fb.Run(null!, fo, 0) != OK) badRun++; ran++; } }
                finally { Volatile.Write(ref stop, true); churn.Join(); }
                Check(badRun == 0 && ran > 100 && made > 10 && failed == 0, $"flip mode: {ran} runs while a worker made and released {made} blocks ({failed} failed, {badRun} wrong exits)");
                Check(X64Arena.ProtectOf(fo.Native) == 0x20, "and the code page is read+execute at the end");
            }
            // 8. the arena fills up: ArenaFull, not an exception
            var held = new List<JitBlockCode>(); JitDecline last = JitDecline.None;
            var bigR = new JitRegion { Start = 0x3000, Pas = Enumerable.Range(0, 2000).Select(i => (uint)(0x3000 + i)).ToArray(), Ins = Enumerable.Repeat(new DEntry { Kind = TestKind, Len = 1 }, 2000).ToArray() };
            while (be.Compile(null!, bigR, out var t, out last, out _, out _)) held.Add(t);
            Check(last == JitDecline.ArenaFull && held.Count > 10 && X64Rt.Counted("arena-full") >= 1, $"a full arena declines with ArenaFull after {held.Count} big blocks");
            foreach (var t in held) be.Release(null!, t);
        }

#endif

        // ---------------------------------------------------------------- the run report's line registry: no order of lanes can loop
        private static void ReportRegistryTest()
        {
            var saved = X64Rt.SwapLinesForTests(null);
            try
            {
                // four "lanes": two plain ones, one that throws, one that asks for the whole report from inside its own line (what the
                // old chained delegates did to each other)
                var src = new (string Name, Func<string> Fn)[]
                {
                    ("laneA", () => "line-of-A"), ("laneB", () => "line-of-B"),
                    ("laneC", () => throw new InvalidOperationException("planted")),
                    ("laneD", () => "line-of-D saw " + (X64Rt.Summary().Contains("line-of-") ? "OTHER LINES" : "no lane lines")),
                };
                int orders = 0, good = 0; string firstBad = "";
                var perm = new int[] { 0, 1, 2, 3 };
                do
                {
                    orders++;
                    X64Rt.SwapLinesForTests(null);
                    foreach (int i in perm) X64Rt.AddSummary(src[i].Name, src[i].Fn);
                    // every lane hooks again, several times, in the other order and from other threads (lane Fpu hooked again from its helpers)
                    for (int round = 0; round < 3; round++) foreach (int i in perm.Reverse()) X64Rt.AddSummary(src[i].Name, src[i].Fn);
                    var ts = Enumerable.Range(0, 4).Select(t => new Thread(() => { for (int n = 0; n < 200; n++) X64Rt.AddSummary(src[(t + n) & 3].Name, src[(t + n) & 3].Fn); })).ToArray();
                    foreach (var t in ts) t.Start(); foreach (var t in ts) t.Join();
                    string text = ""; long e0 = Interlocked.Read(ref X64Rt.LineErrors), n0 = X64Rt.Counted("report-nested");
                    var run = new Thread(() => text = X64Rt.Summary(), 128 << 10);   // (a small stack: a loop would overflow at once; it must simply end)
                    run.Start(); bool ended = run.Join(5000);
                    int Times(string s) => text.Split(s).Length - 1;
                    string[] want = perm.Select(i => src[i].Name switch { "laneA" => "line-of-A", "laneB" => "line-of-B", "laneC" => "line source 'laneC' FAILED", _ => "line-of-D saw no lane lines" }).ToArray();
                    int at = 0; bool inOrder = true; foreach (string w in want) { int j = text.IndexOf(w, at, StringComparison.Ordinal); if (j < 0) { inOrder = false; break; } at = j + w.Length; }
                    bool ok = ended && inOrder && Times("line-of-A") == 1 && Times("line-of-B") == 1 && Times("line-of-D") == 1 && Times("FAILED") == 1 && Times("NOT repeated") == 0
                        && Interlocked.Read(ref X64Rt.LineErrors) == e0 + 1 && X64Rt.Counted("report-nested") == n0 + 1 && X64Rt.SwapLinesForTests(null).Length == 4;
                    if (ok) good++; else if (firstBad.Length == 0) firstBad = $"order {string.Join(",", perm)}: ended {ended}, text: {text}";
                } while (NextPerm(perm));
                Check(orders == 24 && good == 24, $"all 24 orders of 4 lanes (each hooked 4 times + 800 times from 4 threads): the report ends, every line is there once, in the order of first registration; a lane that throws is named and counted; a lane that asks for the report from inside gets no lane lines ({good} of {orders} good) {firstBad}");
                // the old pattern itself, as far as it can still be written: "my lines behind whatever is there", by two lanes, hooked again and again
                X64Rt.SwapLinesForTests(null);
                for (int n = 0; n < 50; n++) { X64Rt.AddSummary("str", () => X64Rt.Summary() + "+str"); X64Rt.AddSummary("fpu", () => X64Rt.Summary() + "+fpu"); }
                string both = ""; var th = new Thread(() => both = X64Rt.Summary(), 128 << 10); th.Start();
                Check(th.Join(5000) && both.Split("+str").Length == 2 && both.Split("+fpu").Length == 2, "two lanes that each put the whole report in front of their own line (the wave 2 clash) end, each line once");
                X64Rt.SwapLinesForTests(null);
                Check(!X64Rt.Summary().Contains('\n'), "an empty registry adds no line");
            }
            finally { X64Rt.SwapLinesForTests(saved); }
        }
        private static bool NextPerm(int[] a)
        {
            int i = a.Length - 2; while (i >= 0 && a[i] >= a[i + 1]) i--;
            if (i < 0) return false;
            int j = a.Length - 1; while (a[j] <= a[i]) j--;
            (a[i], a[j]) = (a[j], a[i]); Array.Reverse(a, i + 1, a.Length - i - 1); return true;
        }

        // ---------------------------------------------------------------- forced garbage collections while native code runs
        private static volatile bool _gcStop; private static long _cbCalls;
        [UnmanagedCallersOnly]
        private static void GcCallback(long* st)
        {
            _cbCalls++;
            var junk = new byte[1024 + (int)(_cbCalls & 1023)]; junk[0] = 1; st[3] += junk[0];
            if ((_cbCalls & 63) == 0) GC.Collect(0, GCCollectionMode.Forced, true);
            if ((_cbCalls & 1023) == 0) GC.Collect(2, GCCollectionMode.Forced, true, true);
        }
        private static void GcStress(X64Wx wx, double seconds)
        {
            using var rt = Rt(wx);
            // the state block is a PINNED managed array (what lane L1 may choose) with managed arrays allocated around it, so a compacting
            // collection that moved it would show; a second block is native memory
            var noise = new List<byte[]>(); for (int i = 0; i < 2000; i++) noise.Add(new byte[rngSizes[i % rngSizes.Length]]);
            long[] pinned = GC.AllocateArray<long>(64, pinned: true);
            for (int i = 0; i < 2000; i++) if ((i & 1) == 0) noise[i] = null!;
            long* st = (long*)Unsafe.AsPointer(ref pinned[0]);
            long* nat = (long*)NativeMemory.AllocZeroed(512);
            st[8] = (long)nat;
            // block A (no callback; also run through RunFast): a counted loop of loads and stores over both blocks
            var a = new X64Asm(); int loop = a.NewLabel();
            a.MovRM(8, X64R.RSI, new X64M(X64Map.State, 64));        // the native block
            a.MovRI(4, X64R.RCX, 2000);
            a.Bind(loop);
            a.AluMI(X64Alu.Add, 8, new X64M(X64Map.State, 0), 1);    // st[0]++
            a.MovRM(8, X64R.RAX, new X64M(X64Map.State, 0)); a.AluMR(X64Alu.Add, 8, new X64M(X64Map.State, 8), X64R.RAX);   // st[1] += st[0]
            a.AluMR(X64Alu.Xor, 8, new X64M(X64R.RSI, 0), X64R.RAX); a.AluMI(X64Alu.Add, 8, new X64M(X64R.RSI, 8), 3);     // nat[0] ^= st[0]; nat[1] += 3
            a.AluRI(X64Alu.Sub, 4, X64R.RCX, 1); a.Jcc(X64Cc.NE, loop);
            a.MovRI(4, X64Map.ExitCode, 1); a.JmpTo(rt.ExitStub);
            nint blkA = rt.Install(a, out _);
            // block B: calls a managed helper (which allocates and forces collections) and goes on using its registers after it
            var b = new X64Asm();
            b.MovRI(8, X64R.RSI, 0x1111); b.MovRI(8, X64R.RDI, 0x2222); b.MovRI(8, X64R.RBP, 0x3333); b.MovRI(8, X64R.R12, 0x4444); b.MovRI(8, X64R.R13, 0x5555); b.MovRI(8, X64R.RBX, 0x6666); b.MovRI(8, X64R.R15, 0x7777);   // (r14 is the state pointer)
            b.MovRR(8, X64R.RCX, X64Map.State); b.CallAbs64((nint)(delegate* unmanaged<long*, void>)&GcCallback);
            b.AluRR(X64Alu.Add, 8, X64R.RSI, X64R.RDI); b.AluRR(X64Alu.Add, 8, X64R.RSI, X64R.RBP); b.AluRR(X64Alu.Add, 8, X64R.RSI, X64R.R12); b.AluRR(X64Alu.Add, 8, X64R.RSI, X64R.R13); b.AluRR(X64Alu.Add, 8, X64R.RSI, X64R.RBX); b.AluRR(X64Alu.Add, 8, X64R.RSI, X64R.R15);
            b.AluMR(X64Alu.Add, 8, new X64M(X64Map.State, 16), X64R.RSI);   // st[2] += 0x1111 + ... + 0x7777 (callee-saved registers survive the helper)
            b.AluMI(X64Alu.Add, 8, new X64M(X64Map.State, 32), 1);
            b.MovRI(4, X64Map.ExitCode, 2); b.JmpTo(rt.ExitStub);
            nint blkB = rt.Install(b, out _);
            // service exit 16 into a handler that allocates
            rt.SetHandler(16, &GcSvc);
            var c = new X64Asm(); int resume = c.NewLabel();
            c.LeaRip(X64Map.ExitArg0, resume); c.MovRI(4, X64Map.ExitCode, 16); c.JmpTo(rt.ExitStub);
            c.Bind(resume); c.AluMI(X64Alu.Add, 8, new X64M(X64Map.State, 40), 1); c.MovRI(4, X64Map.ExitCode, 3); c.JmpTo(rt.ExitStub);
            nint blkC = rt.Install(c, out _);

            _gcStop = false; _cbCalls = 0; long collections = 0, churned = 0;
            int gen2Before = GC.CollectionCount(2), gen0Before = GC.CollectionCount(0);
            var threads = new List<Thread>
            {
                new(() => { while (!_gcStop) { GC.Collect(2, GCCollectionMode.Forced, true, true); Interlocked.Increment(ref collections); Thread.Yield(); } }),   // forced compacting collections, back to back
                new(() => { while (!_gcStop) { GC.Collect(0, GCCollectionMode.Forced, false); Interlocked.Increment(ref collections); Thread.Sleep(0); } }),
            };
            for (int t = 0; t < 2; t++) threads.Add(new(() => { var keep = new object[256]; var r = new Random(t); while (!_gcStop) { keep[r.Next(256)] = new byte[r.Next(16, 20000)]; Interlocked.Increment(ref churned); } }));
            // a thread that installs and frees blocks in the arena while the main thread runs code in it (flip: through the arena's gate)
            long installs = 0;
            threads.Add(new(() => { while (!_gcStop) { var x = new X64Asm(); for (int i = 0; i < 50; i++) x.Nop(4); x.MovRI(4, X64Map.ExitCode, 1); x.JmpTo(rt.ExitStub); nint at = rt.Install(x, out _); if (at != 0) { rt.Free(at, x.Length); installs++; } } }));
            foreach (var t in threads) { t.IsBackground = true; t.Start(); }   // (background: a check that throws must not leave the process hanging on them)
            long nA = 0, nB = 0, nC = 0, bad = 0; var sw = System.Diagnostics.Stopwatch.StartNew(); _svc = 0;
            try
            {
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                for (int i = 0; i < 200; i++)
                {
                    if (rt.Run((byte*)st, blkA, null) != 1) bad++; nA++;
                    if (rt.RunFast((byte*)st, blkA, null, out _) != 1) bad++; nA++;
                    if (rt.Run((byte*)st, blkB, null) != 2) bad++; nB++;
                    if (rt.Run((byte*)st, blkC, pinned) != 3) bad++; nC++;
                    if (rt.RunFast((byte*)st, blkC, pinned, out _) != 3) bad++; nC++;
                }
                var junk = new long[100]; junk[0] = st[0];   // the managed side allocates too
            }
            }
            finally { _gcStop = true; foreach (var t in threads) t.Join(); }   // (always: lane core's report, two hung self-test processes)
            long n = nA * 2000, tri = (long)((Int128)n * (n + 1) / 2);
            Check(bad == 0, $"{bad} wrong exit codes");
            Check(st[0] == n && st[1] == tri && nat[1] == 3 * n, $"block A: {nA} runs, state exact (count {st[0]} of {n}, sum {(st[1] == tri ? "ok" : "WRONG")}, native {(nat[1] == 3 * n ? "ok" : "WRONG")})");
            long x = (n & 3) switch { 0 => n, 1 => 1, 2 => n + 1, _ => 0 };   // 1 ^ 2 ^ ... ^ n
            Check(nat[0] == x, "block A: the xor chain over the native block is exact");
            Check(st[2] == nB * (0x1111 + 0x2222 + 0x3333 + 0x4444 + 0x5555 + 0x6666 + 0x7777) && st[4] == nB && st[3] == nB && _cbCalls == nB, $"block B: {nB} helper calls, callee-saved registers intact across each");
            Check(st[5] == nC && _svc == nC, $"block C: {nC} service exits served and resumed");
            Check((long*)Unsafe.AsPointer(ref pinned[0]) == st, "the pinned state block did not move");
            int g2 = GC.CollectionCount(2) - gen2Before, g0 = GC.CollectionCount(0) - gen0Before;
            Check(g2 >= 10, $"forced collections really ran meanwhile ({g2} gen2, {g0} gen0)");
            _note = $" ({seconds:0.#} s: {nA + nB + nC} native runs, {g2} gen2 + {g0} gen0 collections, {_cbCalls} helper calls, {churned} churn allocations, {installs} concurrent installs)";
            GC.KeepAlive(noise); NativeMemory.Free(nat);
        }
        private static readonly int[] rngSizes = { 24, 100, 4000, 64, 9000, 300 };
        private static long _svc;
        private static nint GcSvc(object? owner, byte* state, X64ExitRec* r) { _svc++; var junk = new byte[256]; if ((_svc & 255) == 0) GC.Collect(1, GCCollectionMode.Forced, true); return (nint)r->Arg0 + junk[0] + (((long[])owner!).Length == 64 ? 0 : 1); }
    }
}
