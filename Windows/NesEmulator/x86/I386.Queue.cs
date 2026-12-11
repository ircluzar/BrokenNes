// The pre-386 instruction prefetch queue (lane x86queue, 2026-12-10): 8088 / V20 4 bytes, 8086 / V30 / 286 6 bytes.
// What it is for: self-modifying-code queue tests (TOPBENCH, CHKCPU-style) write the bytes just after the running instruction; on the real
// chip those bytes are already in the queue, so the OLD bytes run. The test counts how many old bytes ran = the queue length, which is the
// only way software tells an 8088 from an 8086 and a V20 from a V30.
// Model ("full queue"): while an instruction runs, the queue holds the Q bytes after it, as they were before the instruction ran. Writes
// into those bytes reach memory (data reads see them) but the queued old bytes are what executes next. A control transfer (taken jump,
// call, return, INT, IRET, a fault, an interrupt between instructions, POP CS / MOV CS on the 8086) empties the queue.
// The refill timing (Intel: fetch when 1 / 2 bytes are free; NEC: its own bus-cycle rules) is not modelled: the queue is always full,
// which is what the long instructions the tests use (REP STOS, MUL, DIV) give on every one of these chips.
// Not used by any 386+ model (_pq is null there: Exec1 takes the same path as before, the 386+ machines stay bit-exact).
// Not saved in a state: a state load starts with an empty queue (memory always holds the true bytes between instructions).

namespace NesEmulator.X86;

public sealed partial class I386
{
    private const int PQ_SPAN = 16;          // longest instruction considered (prefixes included) before the queue
    private readonly int _pqLen;             // 4 or 6 (0 = no queue model)
    private readonly byte[]? _pq;            // the queued bytes for linear [_pqA, _pqA + _pqN)
    private readonly byte[] _pqSnap = new byte[PQ_SPAN + 8], _pqNew = new byte[8];
    private uint _pqA = uint.MaxValue;
    private int _pqN;
    /// <summary>Instructions that ran at least one queued byte that memory no longer held (tests / diagnostics; not saved).</summary>
    public long PqStaleRuns;
    /// <summary>The modelled prefetch queue length in bytes (0 on 386+ models).</summary>
    public int PrefetchQueueLength => _pqLen;

    private int PqStep1(bool jit)
    {
        uint L = SegBase[SEG_CS] + NextIp;
        int q = _pqLen;
        // only plain RAM below the video window (code anywhere else runs as before, queue empty)
        if (L >= 0xa0000 - PQ_SPAN - 8 || L + PQ_SPAN + 8 >= MemSize) { _pqN = 0; _pqA = uint.MaxValue; return Step1(jit); }
        if (_pqA != L) _pqN = 0;
        var mem = Mem; var pq = _pq!;
        int swapped = 0;
        for (int i = 0; i < _pqN; i++)
        {
            byte m = mem[L + i];
            if (m != pq[i]) { _pqNew[i] = m; mem[L + i] = pq[i]; swapped |= 1 << i; }
        }
        if (swapped != 0) PqStaleRuns++;
        var snap = _pqSnap;
        for (int j = 0; j < PQ_SPAN + q; j++) snap[j] = mem[L + (uint)j];
        uint cs0 = SegBase[SEG_CS];
        int r = Step1(jit);
        if (swapped != 0)
            for (int i = 0; i < _pqN; i++)
                if ((swapped >> i & 1) != 0 && mem[L + i] == pq[i]) mem[L + i] = _pqNew[i];   // (written again by this instruction: keep that)
        uint N = SegBase[SEG_CS] + NextIp;
        int d = (int)(N - L);
        if (r != OK || SegBase[SEG_CS] != cs0 || d <= 0 || d > PQ_SPAN || PqTransfer(snap, d)) { _pqN = 0; _pqA = uint.MaxValue; return r; }
        int n = Math.Min(q, PQ_SPAN + q - d);
        for (int k = 0; k < n; k++) pq[k] = snap[d + k];
        _pqA = N; _pqN = n;
        return r;
    }

    /// <summary>Did the instruction in <paramref name="s"/> (its bytes before it ran) transfer control? <paramref name="d"/> = how far
    /// the next instruction is. Unconditional transfers always flush; a conditional one flushes when it went somewhere else than the next
    /// instruction (a taken branch of displacement 0 is not told apart from a not-taken one).</summary>
    private bool PqTransfer(byte[] s, int d)
    {
        int p = 0;
        while (p < PQ_SPAN - 1 && s[p] is 0x26 or 0x2e or 0x36 or 0x3e or 0xf0 or 0xf2 or 0xf3) p++;
        byte op = s[p];
        bool intelOld = _is8086 && !_isNec;
        switch (op)
        {
            case >= 0x70 and <= 0x7f: case >= 0xe0 and <= 0xe3: return d != p + 2;
            case >= 0x60 and <= 0x6f when intelOld: return d != p + 2;    // 8086 aliases of Jcc
            case 0xce: return d != p + 1;                                   // INTO
            case 0xe8: case 0xe9: case 0xea: case 0xeb: case 0x9a:
            case 0xc2: case 0xc3: case 0xca: case 0xcb: case 0xcc: case 0xcd: case 0xcf:
                return true;
            case 0xc0: case 0xc1: case 0xc8: case 0xc9: return intelOld;    // 8086 aliases of RET / RETF
            case 0x0f: return intelOld || _isNec && s[p + 1] == 0xff;       // POP CS (8086), BRKEM (NEC)
            case 0x8e: return _is8086 && (s[p + 1] >> 3 & 3) == 1;          // MOV CS (2-bit Sreg field)
            case 0xff: { int reg = s[p + 1] >> 3 & 7; return reg is >= 2 and <= 5; }
            default: return false;
        }
    }
}
