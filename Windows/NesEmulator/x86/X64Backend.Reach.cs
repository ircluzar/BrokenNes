// x64 megasprint, wave 3a, lane S3-reach (2026-12-22): KEEP INSTRUCTIONS INSIDE NATIVE CODE.
// Owner: lane S3-reach. Everything of the lane is in this file; the hooks in shared files are marked "// W3-S3" (list: reports/S3-reach.md).
//
// 1. Counters (X86_X64COUNT=1 only): which instructions leave a native block, by opcode for the decoder-only forms (DK_INTERP), by
//    "at a block's entry or not" for every Kind and reason, and helper calls by helper id. One line at the end of the run's report.
// 2. Lane L5's live segments (X86_X64LIVESEG=1) get their dispatcher lines (the hooks in X64Backend.Core.cs Run).
// (more below as the lane goes on)

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    private sealed unsafe partial class X64Backend
    {
        // ---------------------------------------------------------------------------------------------------------------- counters
        /// <summary>Run time, X86_X64COUNT only: DK_INTERP steps by opcode: [b] one-byte, [256 + b2] 0F b2; [512 + 8 * g + reg] the groups
        /// (g: 0 = 8F, 1 = 0F BA, 2 = 0F 01, 3 = 0F 00, 4 = 0F C7, 5 = C6 / C7, 6 = FE / FF); [576 + b] with a 16-bit operand prefix.</summary>
        internal static readonly long[] ReachOps = new long[1024];
        /// <summary>[kind, why]: the steps that were the FIRST thing a run did (the block was entered at an interpreter site or an entry stub).</summary>
        internal static readonly long[,] ReachAtEntry = new long[256, (int)X64Why.Count];
        internal static readonly long[] ReachHelpers = new long[256];

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void ReachStep(I386 cpu, BlockInfo bi, int k, int w, bool atEntry)
        {
            var e = bi.R.Ins[k];
            if (atEntry && (uint)w < (uint)X64Why.Count) ReachAtEntry[e.Kind, w]++;
            if (e.Kind != DK_INTERP) return;
            uint pa = bi.R.Pas[k]; int p = 0; uint b; bool o16 = false;
            do { b = cpu.U8(pa + (uint)p++); if (b == 0x66) o16 = true; } while (IsPrefix[b] && p < 5);
            int ix;
            if (b == 0x0f)
            {
                uint b2 = cpu.U8(pa + (uint)p++); uint reg = cpu.U8(pa + (uint)p) >> 3 & 7;
                ix = b2 == 0xba ? 512 + 8 + (int)reg : b2 == 0x01 ? 512 + 16 + (int)reg : b2 == 0x00 ? 512 + 24 + (int)reg : b2 == 0xc7 ? 512 + 32 + (int)reg : 256 + (int)b2;
            }
            else
            {
                uint reg = cpu.U8(pa + (uint)p) >> 3 & 7;
                ix = b == 0x8f ? 512 + (int)reg : b is 0xc6 or 0xc7 ? 512 + 40 + (int)reg : b is 0xfe or 0xff ? 512 + 48 + (int)reg : (int)b;
            }
            ReachOps[ix]++;
            if (o16) ReachOps[576 + (int)(b & 0xff)]++;
        }

        private static string ReachOpName(int ix)
        {
            if (ix < 256) return ix.ToString("X2");
            if (ix < 512) return "0F" + (ix - 256).ToString("X2");
            if (ix < 576) { int g = ix - 512 >> 3, r = ix & 7; return new[] { "8F", "0FBA", "0F01", "0F00", "0FC7", "C6/C7", "FE/FF", "?" }[g] + "/" + r; }
            return "o16:" + (ix - 576).ToString("X2");
        }

        /// <summary>The lane's lines of the run report (X86_X64COUNT=1; "" otherwise). Starts with a line break.</summary>
        internal static string ReachSummary()
        {
            if (!CountOn) return "";
            var sb = new System.Text.StringBuilder();
            sb.AppendLine();
            sb.Append($"x86 x64 reach (S3): switches liveseg={(LiveSegOn ? 1 : 0)} forms={(ReachOn ? 1 : 0)}; decoder-only steps by opcode:");
            var ops = new List<(long N, string T)>();
            for (int i = 0; i < ReachOps.Length; i++) if (ReachOps[i] > 0) ops.Add((ReachOps[i], $" {ReachOpName(i)}={ReachOps[i]}"));
            foreach (var s in ops.OrderByDescending(x => x.N).Take(60)) sb.Append(s.T);
            if (ops.Count == 0) sb.Append(" none");
            sb.Append("; steps at a run's entry by kind and reason:");
            var at = new List<(long N, string T)>();
            for (int k = 0; k < 256; k++) for (int w = 1; w < (int)X64Why.Count; w++) { long v = ReachAtEntry[k, w]; if (v > 0) at.Add((v, $" {DkName(k)}/{(X64Why)w}={v}")); }
            foreach (var s in at.OrderByDescending(x => x.N).Take(24)) sb.Append(s.T);
            if (at.Count == 0) sb.Append(" none");
            sb.Append("; helper calls by id:");
            bool any = false;
            for (int i = 0; i < 256; i++) if (ReachHelpers[i] > 0) { sb.Append($" h{i}={ReachHelpers[i]}"); any = true; }
            if (!any) sb.Append(" none");
            return sb.ToString();
        }

        // ---------------------------------------------------------------------------------------------------------------- forms
        /// <summary>X86_X64FORMS=1 (default off): the decoder-only forms this file knows are emitted natively.</summary>
        internal static readonly bool ReachOn = Environment.GetEnvironmentVariable("X86_X64FORMS") == "1";

        partial void RegisterReach()
        {
        }
    }
}
