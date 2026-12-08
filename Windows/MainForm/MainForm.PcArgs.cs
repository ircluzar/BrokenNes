using System;
using System.IO;
using System.Linq;

namespace BrokenNes.Windows
{
    public partial class MainForm
    {
        /// <summary>Desktop command line for the x86 PC: --pc-hdd IMAGE [--pc-machine KEY] [--pc-cd ISO] [--pc-loadstate STATE.bin].
        /// Opens the disk on that machine (this run only: the saved machine choice is not changed), with the CD in, then loads the
        /// x86boot state (Workshop --x86boot --savestate) and runs. Returns false when the arguments do not ask for it.</summary>
        public bool OpenPcFromArgs(string[] args)
        {
            static string? Arg(string[] a, string k) { int i = Array.FindIndex(a, x => x.Equals(k, StringComparison.OrdinalIgnoreCase)); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }
            if (Arg(args, "--pc-hdd") is not string hdd) return false;
            if (Arg(args, "--pc-machine") is string key)
            {
                if (!NesEmulator.X86.PcMachinePreset.Known(key)) { Console.WriteLine($"[pc-args] unknown machine {key}"); return false; }
                config.PcMachine = NesEmulator.X86.PcMachinePreset.Find(key).Key;   // (in memory only, not saved)
            }
            if (Arg(args, "--pc-cd") is string cd) Environment.SetEnvironmentVariable("BROKENNES_X86_CD", Path.GetFullPath(cd));
            LoadRomFile(Path.GetFullPath(hdd));
            if (Arg(args, "--pc-loadstate") is string st)
            {
                if (session is not NesEmulator.X86.PcSession pc) { Console.WriteLine("[pc-args] no x86 session to load the state into"); return false; }
                byte[] bytes = File.ReadAllBytes(st);
                StopEmulation();
                lock (emulationLock)
                {
                    try { pc.LoadState(bytes); }                                     // a desktop state file
                    catch (InvalidDataException) { pc.LoadMachineState(bytes); }     // a bare x86boot --savestate
                }
                // the state file, the machine's undo copy and the load's own arrays (2-3 GB for a 600 MB state) go now, the large-object heap packed once
                bytes = null!;
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect();
                StartEmulation();
                Console.WriteLine($"[pc-args] loaded {st} on {config.PcMachine}");
            }
            return true;
        }
    }
}
