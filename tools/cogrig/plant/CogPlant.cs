// cogrig planted work and true-null switch (RIG-TIMING, certification steps C2 and C4).
//
// Linked into Workshop (BrokenNes.Workshop.csproj) since 2026-12-04: Workshop/X86/X86BootCli.cs Frame() calls
// CogPlant.Burn() once per frame INSIDE the frame's timed span, and --framelog then writes a 7th column (the ms
// the plant burned inside that frame) plus "plant_ms <total>" on its "# end" line. tools/cogrig/runners/x86.py
// sums the column over the timed window and prints plant_ms= on its COGRIG v1 line.
// cor64 (SessionProbe) does not link it yet.
//
//   COGRIG_PLANT=1 COGRIG_PLANT_ITERS=N   Burn() runs a register-only xorshift loop of N iterations per frame.
//                                         Without COGRIG_PLANT=1 the plant is off whatever COGRIG_PLANT_ITERS says:
//                                         the frame loop tests one static readonly bool, the framelog keeps its
//                                         6 columns, and frame hashes, instruction counts and output are unchanged.
//   COGRIG_NULL=1                         read once and does nothing: the true null switch (an A/B that must show
//                                         no effect). The framelog's "# end" line says "cogrig_null 1" (proof it was read).
//
// All are read once into static readonly fields, so the JIT sees constants after tiering.
//
// Cross-build null: `dotnet publish -p:CogRigDead=1` defines COGRIG_DEAD and compiles DeadMethod below, which
// nothing calls: a second build whose exe/dll bytes differ and whose behaviour must not.
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace BrokenNes.CogRig
{
    public static class CogPlant
    {
        static readonly long Iters = Environment.GetEnvironmentVariable("COGRIG_PLANT") == "1" ? ReadLong("COGRIG_PLANT_ITERS") : 0;
        static readonly bool Null = Environment.GetEnvironmentVariable("COGRIG_NULL") == "1";
        static readonly bool On = Iters > 0;
        static long _ticks;
        static ulong _sink = 0x9E3779B97F4A7C15UL;

        public static bool Active => On;
        public static bool NullSwitch => Null;

        /// <summary>Milliseconds spent in Burn() so far (the stopwatch sum the certificate's truth is computed from).</summary>
        public static double PlantMs => _ticks * 1000.0 / Stopwatch.Frequency;

        /// <summary>Call at the start of the timed span to drop what warm-up frames burned.</summary>
        public static void ResetClock() => _ticks = 0;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Burn()
        {
            if (Iters <= 0) return;
            long t0 = Stopwatch.GetTimestamp();
            ulong x = _sink;
            for (long i = 0; i < Iters; i++)
            {
                x ^= x << 13;
                x ^= x >> 7;
                x ^= x << 17;
            }
            _sink = x;
            _ticks += Stopwatch.GetTimestamp() - t0;
        }

#if COGRIG_DEAD
        /// <summary>Never called (the cross-build null of the timing rig): only its presence changes the build.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static ulong DeadMethod(ulong seed, int rounds)
        {
            ulong x = seed | 1;
            for (int i = 0; i < rounds; i++)
            {
                x = x * 6364136223846793005UL + 1442695040888963407UL;
                x ^= x >> 29;
            }
            return x ^ _sink;
        }
#endif

        static long ReadLong(string name)
        {
            string? s = Environment.GetEnvironmentVariable(name);
            return long.TryParse(s, out long v) && v > 0 ? v : 0;
        }
    }
}
