// Intel 80386 / 80486 core: the pinned hot-state block (x64 megasprint lane L1, 2026-12-21). Written for BrokenNes (not part of the tiny386 port).
//
// The state every execution arm touches on its hot path (the interpreter, the IL JIT, and later the native x64 backend) lives in ONE pinned
// allocation with a fixed layout, so native code can reach it from one base pointer with constant displacements, and the garbage collector
// never moves it:
//
//   [HotState header, 256 bytes][_tlbTag: 8 * TlbSize uint][_codeMark: (memSize >> 6) + 2 bytes][_pgGen: (memSize >> 12) + 2 uint]
//
// The header holds the eight registers, EFLAGS + the lazy-flag fields and _memEpoch inline, and the base pointers of the three tables and of
// RAM. RAM itself (Mem) stays a byte[] because 234 places in 36 files outside this core use it as one (devices, BIOS, tools); it is
// allocated on the pinned object heap, so its address is as fixed as the block's, and the header carries it (HotState.Mem).
// The block is a pinned managed HotState[] (pinned object heap: no finalizer, nothing to free, lives exactly as long as the CPU object):
// element 0 is the header, the elements after it are the tables' storage. It is an array of the header struct, not raw bytes, so that
// RyuJIT sees every access (from C# through GetArrayDataReference, from the IL JIT through ldelema) as an array-element field with a known
// offset: stores to one field do not make it reload the block's address or forget the other fields (measured: with a raw pointer the
// interpreter was 5-6% slower, CORAL 2026-12-21). Its address is 8-byte aligned.
//
// The interpreter and the IL JIT read and write the same memory through the accessors below (same names as the old fields), so there is
// no switch: the layout is the only form, and it is guest-identical by construction (nothing but where the bytes live changed).

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86;

/// <summary>The fixed layout of the pinned hot-state header. Offsets are a contract with compiled code (IL and native): never reorder,
/// only append inside the reserved space, and bump <see cref="Version"/> when anything is added.</summary>
[StructLayout(LayoutKind.Explicit, Size = Size)]
public unsafe struct HotState
{
    public const int Size = 256, Version = 1;
    public const int OfsR = 0, OfsFlags = 32, OfsCcOp = 36, OfsCcDst = 40, OfsCcDst2 = 44, OfsCcSrc1 = 48, OfsCcSrc2 = 52, OfsCcMask = 56,
        OfsMemEpoch = 60, OfsMem = 64, OfsTlbTag = 72, OfsCodeMark = 80, OfsPgGen = 88, OfsMemSize = 96, OfsTlbSize = 100,
        OfsCodeMarkLen = 104, OfsPgGenLen = 108, OfsVersion = 112, OfsBlockSize = 116;
    /// <summary>The tables follow the header in the same allocation: _tlbTag is always at this displacement from the block's base.</summary>
    public const int OfsTlbTagInline = Size;

    [FieldOffset(OfsR)] public fixed uint R[8];             // EAX ECX EDX EBX ESP EBP ESI EDI
    [FieldOffset(OfsFlags)] public uint Flags;              // EFLAGS (the arithmetic flags may be lazy)
    [FieldOffset(OfsCcOp)] public int CcOp;
    [FieldOffset(OfsCcDst)] public uint CcDst;
    [FieldOffset(OfsCcDst2)] public uint CcDst2;
    [FieldOffset(OfsCcSrc1)] public uint CcSrc1;
    [FieldOffset(OfsCcSrc2)] public uint CcSrc2;
    [FieldOffset(OfsCcMask)] public uint CcMask;
    [FieldOffset(OfsMemEpoch)] public uint MemEpoch;
    [FieldOffset(OfsMem)] public byte* Mem;                 // RAM (pinned byte[]; MemSize + 16 bytes)
    [FieldOffset(OfsTlbTag)] public uint* TlbTag;           // = block + OfsTlbTagInline; 8 * TlbSize entries
    [FieldOffset(OfsCodeMark)] public byte* CodeMark;       // per 64-byte line of RAM
    [FieldOffset(OfsPgGen)] public uint* PgGen;             // per 4 KB page of RAM
    [FieldOffset(OfsMemSize)] public uint MemSize;
    [FieldOffset(OfsTlbSize)] public int TlbSize;
    [FieldOffset(OfsCodeMarkLen)] public int CodeMarkLen;
    [FieldOffset(OfsPgGenLen)] public int PgGenLen;
    [FieldOffset(OfsVersion)] public int LayoutVersion;
    [FieldOffset(OfsBlockSize)] public int BlockSize;       // header + tables, bytes
    // 120..255: reserved (later lanes: Ip / NextIp / Cycle / steps / exit record). Zero.
}

public sealed unsafe partial class I386
{
    /// <summary>The pinned block (pinned object heap: never moved, freed with the CPU object): [0] = the header, [1..] = the tables' storage.</summary>
    private readonly HotState[] _hot;
    /// <summary>The same block as a fixed address (= &amp;_hot[0]): what native code takes; C# goes through <see cref="Hot"/>.</summary>
    private readonly HotState* _hs;
    /// <summary>How CoreCLR lays out a HotState[] (method table, length, elements): reading element 0 as a FIELD of this shape costs what a field of
    /// the CPU object cost before the block was pinned (no bounds test, no separate null test, and RyuJIT tracks each header field on its own).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private sealed class HotRaw { public nuint Length; public HotState Data; }
    /// <summary>True when this runtime's arrays have that shape (checked once, on a real array; false on Mono / WebAssembly: the portable form is used).</summary>
    private static readonly bool HotRawOk = HotRawCheck();
    private static bool HotRawCheck()
    {
        var a = new HotState[2];
        return Unsafe.AreSame(ref Unsafe.As<HotRaw>(a).Data, ref MemoryMarshal.GetArrayDataReference(a)) && (int)Unsafe.As<HotRaw>(a).Length == 2;
    }
    /// <summary>The header (element 0 of the pinned array).</summary>
    private ref HotState Hot
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get { if (HotRawOk) return ref Unsafe.As<HotRaw>(_hot).Data; return ref MemoryMarshal.GetArrayDataReference(_hot); }
    }
    // The tables inside the block (copies of the header's pointers: one load from `this`, no bounds test).
    /// <summary>The compiled code's TLB hit test (I386.Jit.cs Xlat): [(user * 2 + write) * TlbSize + entry] = the entry's page number once a translation
    /// at that privilege (and a write: its dirty bit set) passed, else FFFFFFFF; cleared with the entry.
    /// [4 * TlbSize + the same]: the same tags for pages at 64 KB and up only (X86_M7LO, stage M7-3: the compiled code's test for an expand-down
    /// segment with base 0 whose limit is under 64 KB, as Win98's SS / DS; an access below 64 KB misses and is limit-checked in the slow path).</summary>
    private readonly uint* _tlbTag;
    private readonly byte* _codeMark;   // per 64-byte line of RAM: 1 = a compiled block's bytes are there
    private readonly uint* _pgGen;      // per 4 KB page: the code write generation
    private readonly int _codeMarkLen, _pgGenLen;

    /// <summary>EAX ECX EDX EBX ESP EBP ESI EDI (in the pinned block).</summary>
    public Span<uint> R { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => MemoryMarshal.CreateSpan(ref Unsafe.As<HotState, uint>(ref Hot), 8); }
    /// <summary>EFLAGS, but the arithmetic flags may be lazy: read them with GetFlags().</summary>
    public ref uint Flags { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ref Hot.Flags; }
    // ---- lazy flags ----
    private ref int _ccOp { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ref Hot.CcOp; }
    private ref uint _ccDst { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ref Hot.CcDst; }
    private ref uint _ccDst2 { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ref Hot.CcDst2; }
    private ref uint _ccSrc1 { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ref Hot.CcSrc1; }
    private ref uint _ccSrc2 { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ref Hot.CcSrc2; }
    private ref uint _ccMask { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ref Hot.CcMask; }
    private ref uint _memEpoch { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ref Hot.MemEpoch; }

    /// <summary>The pinned hot-state block's address (fixed for the life of this CPU): what a native backend takes as its context pointer.</summary>
    public nint HotBlock => (nint)_hs;
    /// <summary>RAM's fixed address (the pinned <see cref="Mem"/> array's first byte).</summary>
    public nint HotMem => (nint)_hs->Mem;

    /// <summary>Allocates RAM and the hot block (constructor only).</summary>
    private static HotState[] HotAlloc(int memSize, out byte[] mem, out HotState* hs)
    {
        if (sizeof(HotState) != HotState.Size) throw new InvalidOperationException("HotState layout");
        mem = GC.AllocateArray<byte>(memSize + 16, pinned: true);
        int cmLen = (memSize >> 6) + 2, pgLen = (memSize >> 12) + 2;
        int tagBytes = 8 * TlbSize * sizeof(uint);
        int cmOfs = HotState.Size + tagBytes, pgOfs = (cmOfs + cmLen + 63) & ~63, total = pgOfs + pgLen * sizeof(uint);
        var pin = GC.AllocateArray<HotState>((total + HotState.Size - 1) / HotState.Size, pinned: true);
        byte* b = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(pin));
        hs = (HotState*)b;
        hs->Mem = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(mem));
        hs->TlbTag = (uint*)(b + HotState.OfsTlbTagInline);
        hs->CodeMark = b + cmOfs;
        hs->PgGen = (uint*)(b + pgOfs);
        hs->MemSize = (uint)memSize; hs->TlbSize = TlbSize; hs->CodeMarkLen = cmLen; hs->PgGenLen = pgLen;
        hs->LayoutVersion = HotState.Version; hs->BlockSize = total;
        return pin;
    }

    /// <summary>The block's layout as text (tools; <c>--x86hot</c> style self-checks): header offsets and this CPU's table displacements.</summary>
    public string HotLayout() =>
        $"hot v{_hs->LayoutVersion}: block {_hs->BlockSize} B; R +{HotState.OfsR}, Flags +{HotState.OfsFlags}, cc +{HotState.OfsCcOp}..+{HotState.OfsCcMask}, " +
        $"memEpoch +{HotState.OfsMemEpoch}, tlbTag +{(byte*)_hs->TlbTag - (byte*)_hs} ({8 * _hs->TlbSize} u32), codeMark +{_hs->CodeMark - (byte*)_hs} ({_hs->CodeMarkLen} B), " +
        $"pgGen +{(byte*)_hs->PgGen - (byte*)_hs} ({_hs->PgGenLen} u32), Mem {(_hs->Mem == (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(Mem)) ? "pinned" : "MOVED")} ({_hs->MemSize} B)";
}
