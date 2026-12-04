// cogrig planted work and true-null switch (RIG-TIMING, certification steps C2 and C4).
//
// NOT LINKED INTO ANY PROJECT YET (2026-12-04). To use it, a bench host (Workshop --x86boot frame loop,
// cor64 SessionProbe, ...) adds this file to its project, calls CogPlant.Burn() once per frame INSIDE its timed
// span, and prints CogPlant.PlantMs as plant_ms= on its COGRIG v1 line.
//
//   COGRIG_PLANT_ITERS=N   Burn() runs a register-only xorshift loop of N iterations (0 or unset: nothing).
//   COGRIG_NULL=1          read once and does nothing: the true null switch (an A/B that must show no effect).
//
// Both are read once into static readonly fields, so the JIT sees constants after tiering.
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace BrokenNes.CogRig
{
    public static class CogPlant
    {
        static readonly long Iters = ReadLong("COGRIG_PLANT_ITERS");
        static readonly bool Null = Environment.GetEnvironmentVariable("COGRIG_NULL") == "1";
        static long _ticks;
        static ulong _sink = 0x9E3779B97F4A7C15UL;

        public static bool Active => Iters > 0;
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

        static long ReadLong(string name)
        {
            string s = Environment.GetEnvironmentVariable(name);
            return long.TryParse(s, out long v) && v > 0 ? v : 0;
        }
    }
}
