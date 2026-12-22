// Intel 80386 / 80486 core: the pinned hot state (x64 megasprint lane L1, 2026-12-21). Written for BrokenNes (not part of the tiny386 port).
//
// The state every execution arm touches on its hot path (the interpreter, the IL JIT, and later the native x64 backend) lives in pinned
// memory with a fixed layout, so native code can reach it from ONE base pointer (I386.HotBlock) with constant displacements, and the
// garbage collector never moves it:
//
//   the header   HotState, 256 bytes: the eight registers at +0, EFLAGS + the lazy-flag fields, _memEpoch, then the base pointers of the
//                tables and of RAM, and their sizes
//   the tables   one pinned array: [_tlbTag: 8 * TlbSize uint][_codeMark: (memSize >> 6) + 2 bytes][_pgGen: (memSize >> 12) + 2 uint]
//   RAM          Mem, a pinned byte[] (it stays a byte[]: 234 places in 36 files outside this core use it as one)
//
// WHY THE HEADER IS AN OBJECT WITH FIELDS (measured on CORAL, 2026-12-21, StarCraft / Age of Empires 2000 frames, N = 10 interleaved):
// the interpreter reads these fields in thousands of places inside two very large methods (ExecOne / ExecTwo). Reached through a raw
// pointer or through accessor properties, RyuJIT ran out of inlining room there (30 helpers such as Alu, Cond, Load, Store, SReg were no
// longer inlined) and reloaded the block's address after every store: the interpreter was 5-7% slower, StarCraft 1.7% slower overall.
// As plain fields of a pinned object (`_h.CcDst`) the machine code is what it was when they were fields of the CPU object, plus one load
// of `_h` per method. The object is pinned with a GCHandle for the life of the CPU (freed by the finalizer).
//
// Code in this core reads the header as `_h.X` and a register as `Unsafe.Add(ref _h.R0, i)` (no call for RyuJIT to inline). The old names
// (R, Flags, _ccOp ... _memEpoch) remain as accessors for code outside the hot paths and outside the core. There is no switch: the layout
// is the only form, and it is guest-identical by construction (nothing but where the bytes live changed).

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86;

/// <summary>The pinned hot-state header. Its field offsets are a contract with compiled code (IL and native): never reorder, only add
/// inside the reserved space, and bump <see cref="Version"/> when anything is added. Native code gets the address of <see cref="R0"/>
/// (= offset 0) from <see cref="I386.HotBlock"/>.</summary>
[StructLayout(LayoutKind.Explicit, Size = Size)]
public sealed unsafe class HotState
{
    public const int Size = 256, Version = 1;
    public const int OfsR = 0, OfsFlags = 32, OfsCcOp = 36, OfsCcDst = 40, OfsCcDst2 = 44, OfsCcSrc1 = 48, OfsCcSrc2 = 52, OfsCcMask = 56,
        OfsMemEpoch = 60, OfsMem = 64, OfsTlbTag = 72, OfsCodeMark = 80, OfsPgGen = 88, OfsMemSize = 96, OfsTlbSize = 100,
        OfsCodeMarkLen = 104, OfsPgGenLen = 108, OfsVersion = 112;

    // EAX ECX EDX EBX ESP EBP ESI EDI: eight consecutive uints (register i = Unsafe.Add(ref R0, i))
    [FieldOffset(0)] public uint R0;
    [FieldOffset(4)] public uint R1;
    [FieldOffset(8)] public uint R2;
    [FieldOffset(12)] public uint R3;
    [FieldOffset(16)] public uint R4;
    [FieldOffset(20)] public uint R5;
    [FieldOffset(24)] public uint R6;
    [FieldOffset(28)] public uint R7;
    [FieldOffset(OfsFlags)] public uint Flags;              // EFLAGS (the arithmetic flags may be lazy: read them with GetFlags())
    [FieldOffset(OfsCcOp)] public int CcOp;                 // the lazy flags
    [FieldOffset(OfsCcDst)] public uint CcDst;
    [FieldOffset(OfsCcDst2)] public uint CcDst2;
    [FieldOffset(OfsCcSrc1)] public uint CcSrc1;
    [FieldOffset(OfsCcSrc2)] public uint CcSrc2;
    [FieldOffset(OfsCcMask)] public uint CcMask;
    [FieldOffset(OfsMemEpoch)] public uint MemEpoch;        // bumped on every write to RAM from outside the CPU
    [FieldOffset(OfsMem)] public nint Mem;                  // RAM (the pinned byte[]; MemSize + 16 bytes)
    [FieldOffset(OfsTlbTag)] public nint TlbTag;            // 8 * TlbSize uint
    [FieldOffset(OfsCodeMark)] public nint CodeMark;        // per 64-byte line of RAM, CodeMarkLen bytes
    [FieldOffset(OfsPgGen)] public nint PgGen;              // per 4 KB page of RAM, PgGenLen uint
    [FieldOffset(OfsMemSize)] public uint MemSize;
    [FieldOffset(OfsTlbSize)] public int TlbSize;
    [FieldOffset(OfsCodeMarkLen)] public int CodeMarkLen;
    [FieldOffset(OfsPgGenLen)] public int PgGenLen;
    [FieldOffset(OfsVersion)] public int LayoutVersion;
    // 116..255: reserved (later lanes: Ip / NextIp / Cycle / steps / exit record). Zero.
    [FieldOffset(Size - 4)] private uint _end;
}

public sealed unsafe partial class I386
{
    /// <summary>The pinned hot-state header (I386.Hot.cs): registers, EFLAGS, the lazy flags, _memEpoch, the tables' and RAM's addresses.</summary>
    private readonly HotState _h;
    private GCHandle _hPin;
    /// <summary>The header's fixed address (= the address of register 0).</summary>
    private readonly nint _hAddr;
    /// <summary>Keeps the tables' pinned storage alive.</summary>
    private readonly byte[] _hotTab;
    // The tables (fixed addresses, copies of the header's pointers: one load from `this`, no bounds test).
    /// <summary>The compiled code's TLB hit test (I386.Jit.cs Xlat): [(user * 2 + write) * TlbSize + entry] = the entry's page number once a translation
    /// at that privilege (and a write: its dirty bit set) passed, else FFFFFFFF; cleared with the entry.
    /// [4 * TlbSize + the same]: the same tags for pages at 64 KB and up only (X86_M7LO, stage M7-3: the compiled code's test for an expand-down
    /// segment with base 0 whose limit is under 64 KB, as Win98's SS / DS; an access below 64 KB misses and is limit-checked in the slow path).</summary>
    private readonly uint* _tlbTag;
    private readonly byte* _codeMark;   // per 64-byte line of RAM: 1 = a compiled block's bytes are there
    private readonly uint* _pgGen;      // per 4 KB page: the code write generation
    private readonly int _codeMarkLen, _pgGenLen;

    // ---- the old names, for code outside the hot paths (inside the core: _h.X and Unsafe.Add(ref _h.R0, i)) ----
    /// <summary>EAX ECX EDX EBX ESP EBP ESI EDI (in the pinned header).</summary>
    public Span<uint> R { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => MemoryMarshal.CreateSpan(ref _h.R0, 8); }
    /// <summary>EFLAGS, but the arithmetic flags may be lazy: read them with GetFlags().</summary>
    public ref uint Flags { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ref _h.Flags; }
    private ref int _ccOp { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ref _h.CcOp; }
    private ref uint _ccDst { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ref _h.CcDst; }
    private ref uint _ccDst2 { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ref _h.CcDst2; }
    private ref uint _ccSrc1 { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ref _h.CcSrc1; }
    private ref uint _ccSrc2 { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ref _h.CcSrc2; }
    private ref uint _ccMask { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ref _h.CcMask; }
    private ref uint _memEpoch { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ref _h.MemEpoch; }

    /// <summary>The pinned header's address (fixed for the life of this CPU; layout: <see cref="HotState"/>): a native backend's context pointer.</summary>
    public nint HotBlock => _hAddr;
    /// <summary>RAM's fixed address (the pinned <see cref="Mem"/> array's first byte).</summary>
    public nint HotMem => _h.Mem;

    /// <summary>Allocates RAM, the tables and the header, all pinned (constructor only).</summary>
    private static HotState HotAlloc(int memSize, out byte[] mem, out byte[] tab, out GCHandle pin, out nint addr)
    {
        mem = GC.AllocateArray<byte>(memSize + 16, pinned: true);
        int cmLen = (memSize >> 6) + 2, pgLen = (memSize >> 12) + 2;
        int tagBytes = 8 * TlbSize * sizeof(uint);
        int pgOfs = (tagBytes + cmLen + 63) & ~63, total = pgOfs + pgLen * sizeof(uint);
        tab = GC.AllocateArray<byte>(total + 64, pinned: true);
        byte* b = (byte*)(((nuint)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(tab)) + 63) & ~(nuint)63);   // 64-byte aligned
        var h = new HotState();
        pin = GCHandle.Alloc(h, GCHandleType.Pinned);
        addr = pin.AddrOfPinnedObject();
        if (addr != (nint)Unsafe.AsPointer(ref h.R0)) throw new InvalidOperationException("HotState layout: register 0 is not at the pinned address");
        if ((nint)Unsafe.AsPointer(ref h.Flags) - addr != HotState.OfsFlags || (nint)Unsafe.AsPointer(ref h.LayoutVersion) - addr != HotState.OfsVersion)
            throw new InvalidOperationException("HotState layout: the runtime did not keep the explicit offsets");
        h.Mem = (nint)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(mem));
        h.TlbTag = (nint)b; h.CodeMark = (nint)(b + tagBytes); h.PgGen = (nint)(b + pgOfs);
        h.MemSize = (uint)memSize; h.TlbSize = TlbSize; h.CodeMarkLen = cmLen; h.PgGenLen = pgLen; h.LayoutVersion = HotState.Version;
        return h;
    }

    ~I386() { if (_hPin.IsAllocated) _hPin.Free(); }

    /// <summary>The pinned layout as text (tools): header offsets and this CPU's table sizes.</summary>
    public string HotLayout() =>
        $"hot v{_h.LayoutVersion}: header {HotState.Size} B pinned; R +{HotState.OfsR}, Flags +{HotState.OfsFlags}, cc +{HotState.OfsCcOp}..+{HotState.OfsCcMask}, memEpoch +{HotState.OfsMemEpoch}, " +
        $"pointers Mem +{HotState.OfsMem} TlbTag +{HotState.OfsTlbTag} CodeMark +{HotState.OfsCodeMark} PgGen +{HotState.OfsPgGen}; tlbTag {8 * _h.TlbSize} u32, codeMark {_h.CodeMarkLen} B, pgGen {_h.PgGenLen} u32, " +
        $"Mem {(_h.Mem == (nint)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(Mem)) ? "pinned" : "MOVED")} ({_h.MemSize} B)";
}
