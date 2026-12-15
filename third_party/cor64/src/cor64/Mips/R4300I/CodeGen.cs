using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace cor64.Mips.R4300I
{
    // [l5b PAGEGEN] COR64_R3_PAGEGEN=1: a write generation per 4 KB page of RDRAM. Every RDRAM writer bumps the pages it
    // writes: the native and IL inline stores, the memory controller (RdpGuard.Write, every CPU store that leaves the
    // inline paths), PI/SI/SP DMA (RdpGuard.WriteDma), and a whole-RAM bump for state loads and RAM imports. A native
    // block's chain entry then compares its 1-2 page gens with the gens it last validated at (a per-block slot) instead
    // of comparing all its code words; on a gen mismatch it compares the words as before and, if they match, records the
    // current gens. So a write nobody tracked can only make a block run stale code if it hits a page with no tracked
    // write since that block's last full validation. COR64_R3_PAGEGEN=2 (shadow): the gens are kept, every entry still
    // compares the words, and an entry whose gens matched but whose words did not is counted (PGSHADOW at exit; must be 0).
    public static unsafe class CodeGen
    {
        public static readonly int Mode = int.TryParse(Environment.GetEnvironmentVariable("COR64_R3_PAGEGEN"), out var m) ? m : 0;
        public static bool On => Mode != 0;
        public const int Pages = 0x800000 >> 12;
        public static readonly ulong* Gen = (ulong*)NativeMemory.AllocZeroed((nuint)(Pages + 8) * 8);
        // [0] shadow disagreements, [1] gen hits, [2] gen misses (full compare ran), [3] full compare failed
        public static readonly long* Cnt = (long*)NativeMemory.AllocZeroed(64);
        static CodeGen()
        {
            if (Mode != 0) AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.Error.WriteLine($"PGSHADOW mode={Mode} disagree={Cnt[0]} hits={Cnt[1]} misses={Cnt[2]} stale={Cnt[3]}");
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(uint phys, uint len) { if (Mode != 0 && phys < 0x800000) Bump(phys, len); }
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Bump(uint phys, uint len)
        {
            if (len == 0) return;
            ulong end = Math.Min((ulong)phys + len - 1, 0x7FFFFFUL);
            for (ulong p = phys >> 12; p <= end >> 12; p++) Gen[p]++;
        }
        public static void BumpAll() { if (Mode != 0) for (int i = 0; i < Pages; i++) Gen[i]++; }
    }
}
