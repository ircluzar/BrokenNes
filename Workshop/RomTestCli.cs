using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using NesEmulator;

namespace BrokenNes.Workshop;

/// <summary>
/// Headless "does this ROM actually run?" smoke test - the CI-style gate that was previously only
/// possible by hand-writing a throwaway console project against the linked cores (which is exactly
/// how the mapper-30 UNROM-512 homebrew was validated; see project_mapper30 memory). Same shape as
/// the other CLIs here: dispatched from Program.cs on argv[0], no WinForms, no audio device.
///
/// Usage:
///   --romtest --rom &lt;path.nes&gt; [--cpu FIX] [--ppu FMC] [--apu FMC] [--frames N]
///             [--input "60:Right,90:Right+A,120:"] [--json] [--out result.json]
///
/// Exit codes (chosen to match BenchmarkCli so a script can treat them uniformly):
///   0 ran clean | 1 emulator crashed | 2 usage/IO error | 3 a requested core did not apply
///   4 unsupported mapper | 5 unexpected exception
/// </summary>
internal static class RomTestCli
{
    private const string Usage =
        "Usage: --romtest --rom <path.nes> [--cpu ID] [--ppu ID] [--apu ID] [--frames N]\n" +
        "                 [--input \"frame:Buttons,frame:Buttons,...\"] [--json] [--out result.json]\n" +
        "                 [--ntsc-frame-timing on|off] [--power-on-ram fceux|zeros|ones]\n" +
        "  --power-on-ram: work RAM before the first frame: BrokenNes' own FCEUX pattern (default), or all zeros / all ones (a program that reads RAM it never wrote).\n" +
        "  --ntsc-frame-timing: emulate NTSC's true 29780.5 CPU cycles/frame instead of the\n" +
        "                  exact-60fps 29829.55 default. Off unless asked for, so golden hashes\n" +
        "                  stay comparable with the baseline they were captured against.\n" +
        "  --input script: comma-separated frame:buttons steps, buttons joined by '+'.\n" +
        "                  Empty button list releases everything. Held set applies to player 1\n" +
        "                  from that frame until the next step. Buttons: A,B,Select,Start,Up,Down,Left,Right.\n" +
        "                  Example: \"60:Right,90:Right+A,120:\"";

    public static int Run(string[] args)
    {
        EnsureConsole(); // do this first so usage/IO errors are visible too, not just the report

        string? romPath = null, cpu = null, ppu = null, apu = null, outPath = null, inputScript = null;
        bool latch240 = false, latch241 = false;
        int frames = 600;
        HashSet<int> pngAt = new(); string pngDir = "."; int stateAt = -1;   // picture proofs (--png-at f1,f2 --png-dir d) and the save/load check (--state-at f)
        bool json = false, audioHash = false;   // --audio-hash: FNV-1a64 over every APU sample of the run (RIG-GATE t104: NES sound mutants)
        bool ntscFrameTiming = false;
        string powerOnRam = "fceux";   // BrokenNes' own fill (the FCEUX pattern); zeros / ones only on request, for programs that read RAM they never wrote

        try
        {
            for (int i = 1; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--rom": romPath = args[++i]; break;
                    case "--cpu": cpu = args[++i]; break;
                    case "--ppu": ppu = args[++i]; break;
                    case "--apu": apu = args[++i]; break;
                    case "--frames": frames = int.Parse(args[++i]); break;
                    case "--input": inputScript = InputArg(args[++i]); break;
                    case "--input-latch": { var lm = args[++i].ToLowerInvariant(); if (lm == "line240") latch240 = true; else if (lm == "line241") { latch240 = true; latch241 = true; } else if (lm != "frame") throw new FormatException($"--input-latch expects frame|line240|line241, got '{lm}'"); break; }
                    case "--out": outPath = args[++i]; break;
                    case "--json": json = true; break;
                    case "--audio-hash": audioHash = true; break;
                    case "--png-at": pngAt = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToHashSet(); break;
                    case "--png-dir": pngDir = args[++i]; break;
                    case "--state-at": stateAt = int.Parse(args[++i]); break;
                    case "--ntsc-frame-timing": ntscFrameTiming = ParseOnOff(args[++i]); break;
                    case "--butcher": case "--butcher-at": i++; break;   // read by ButcherCli.Parse
                    case "--power-on-ram": powerOnRam = args[++i].ToLowerInvariant(); if (powerOnRam is not ("fceux" or "zeros" or "ones")) throw new FormatException($"expected fceux|zeros|ones, got '{powerOnRam}'"); break;
                    default:
                        Console.Error.WriteLine($"Unknown argument: {args[i]}\n{Usage}");
                        return 2;
                }
            }
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or FormatException)
        {
            Console.Error.WriteLine($"Bad arguments: {ex.Message}\n{Usage}");
            return 2;
        }

        if (romPath == null) { Console.Error.WriteLine(Usage); return 2; }
        if (frames < 0) { Console.Error.WriteLine("--frames must be >= 0"); return 2; }

        List<InputStep> script;
        try { script = ParseInputScript(inputScript); }
        catch (FormatException fe) { Console.Error.WriteLine($"Bad --input script: {fe.Message}\n{Usage}"); return 2; }

        byte[] romBytes;
        try { romBytes = File.ReadAllBytes(romPath); }
        catch (Exception ex) { Console.Error.WriteLine($"Failed to read ROM: {ex.Message}"); return 2; }

        try
        {
            var nes = new NES { RomName = Path.GetFileName(romPath) };
            nes.LoadROM(romBytes);

            // Applied to THIS instance's SpeedConfig only - no global default moves, so a suite run
            // that does not ask for it stays bit-comparable with the captured goldens.
            if (ntscFrameTiming)
            {
                var speed = nes.GetSpeedConfig();
                if (speed != null) speed.NtscAccurateFrameRate = true;
            }

            // "Applied" is deliberately two questions, not one: SetXCore() returning true only says
            // the id resolved, so we also read the live core back. A silently-ignored core swap is
            // precisely the failure this tool exists to catch (the FIX-lock check).
            var cpuApply = ApplyCore("CPU", cpu, nes.SetCpuCore, nes.GetCpuCoreId);
            var ppuApply = ApplyCore("PPU", ppu, nes.SetPpuCore, nes.GetPpuCoreId);
            var apuApply = ApplyCore("APU", apu, nes.SetApuCore, nes.GetApuCoreId);
            if (powerOnRam != "fceux") for (int ri = 0; ri < 2048; ri++) nes.PokeSystemRam(ri, powerOnRam == "ones" ? (byte)0xFF : (byte)0x00);

            var report = new RomTestReport
            {
                Rom = Path.GetFileName(romPath),
                RomBytes = romBytes.Length,
                RequestedFrames = frames,
                Cpu = cpuApply, Ppu = ppuApply, Apu = apuApply,
                InputSteps = script.Select(s => new InputStepReport
                {
                    Frame = s.Frame,
                    Buttons = s.Names.Count == 0 ? "(release all)" : string.Join("+", s.Names),
                }).ToList(),
            };

            if (!cpuApply.Applied || !ppuApply.Applied || !apuApply.Applied)
            {
                report.Result = "core-not-applied";
                Emit(report, json, outPath);
                return 3;
            }

            if (nes.IsCrashed())
            {
                report.Result = "crashed";
                report.CrashFrame = -1; // crashed before a single frame was stepped
                report.CrashInfo = nes.GetCrashInfo();
                Emit(report, json, outPath);
                return 1;
            }

            string? stateBlob = null;
            var held = new bool[8];
            int nextStep = 0;
            int framesRun = 0;
            int crashFrame = -1;
            ulong audioBits = 0xCBF29CE484222325UL; long audioSamples = 0;   // FNV-1a64 offset basis written in hex: the decimal literal is ctl-gross's anchor and must stay unique
            var (butcher, butcherAt) = ButcherCli.Parse(args);
            // --input-latch line240: frame F's input takes effect when the PPU enters line 240 of frame F (crossings
            // counted from power-on) - the point Mesen 2's script sets the pad (its inputPolled event). Same rule as --trace.
            if (latch240)
            {
                int ppuFramesSeen = 0;
                nes.SetInputs(held, null);
                Action latch = () =>
                {
                    int frameEnding = ppuFramesSeen++;
                    bool changed = false;
                    while (nextStep < script.Count && script[nextStep].Frame <= frameEnding) { held = (bool[])script[nextStep].Held.Clone(); nextStep++; changed = true; }
                    if (changed) nes.SetInputs(held, null);
                };
                if (latch241) nes.PpuEnteredVblank += latch; else nes.PpuEnteredPostRender += latch;
            }
            for (int f = 0; f < frames; f++)
            {
                if (butcher != null && f == butcherAt) nes.ApplyButcher(butcher);
                // Steps are pre-sorted; a while (not if) so several steps on the same frame - or a
                // step landing on a frame we happen to be at - all resolve before this frame runs.
                while (!latch240 && nextStep < script.Count && script[nextStep].Frame <= f)
                {
                    held = (bool[])script[nextStep].Held.Clone();
                    nextStep++;
                }
                if (!latch240) nes.SetInputs(held, null);

                nes.RunFrame();
                framesRun++;
                if (audioHash) { foreach (var smp in nes.GetAudioBuffer()) { audioBits = (audioBits ^ (uint)BitConverter.SingleToInt32Bits(smp)) * 1099511628211UL; audioSamples++; } }
                if (nes.IsCrashed()) { crashFrame = f; break; }
                if (pngAt.Contains(f + 1)) { Directory.CreateDirectory(pngDir); BrokenNes.Workshop.MixLab.MixLabCli.SaveRgba(nes.GetFrameBuffer(), 256, 240, Path.Combine(pngDir, $"{Path.GetFileNameWithoutExtension(romPath)}_{ppu}_f{f + 1:D5}.png")); }
                if (f + 1 == stateAt) stateBlob = nes.SaveState();
            }
            if (stateBlob != null && crashFrame < 0)
            {
                // Save/load check: the end picture, then reload the state taken at --state-at and run the same frames again.
                string endHash = Fnv1a64(nes.GetFrameBuffer());
                nes.LoadState(stateBlob);
                for (int f = stateAt; f < frames; f++)
                {
                    int k = 0; bool[] h2 = new bool[8];
                    for (; k < script.Count && script[k].Frame <= f; k++) h2 = (bool[])script[k].Held.Clone();
                    nes.SetInputs(h2, null); nes.RunFrame();
                }
                string again = Fnv1a64(nes.GetFrameBuffer());
                Console.WriteLine($"STATE-CHECK {(again == endHash ? "SAME" : "DIFFERENT")} end {endHash} after-reload {again}");
            }

            report.FramesRun = framesRun;

            var fb = nes.GetFrameBuffer();
            report.FrameBufferBytes = fb.Length;
            report.FrameBufferHash = Fnv1a64(fb);
            report.DistinctColors = CountDistinctColors(fb);
            if (audioHash) { report.AudioHash = audioBits.ToString("X16"); report.AudioSamples = audioSamples; }

            if (crashFrame >= 0)
            {
                report.Result = "crashed";
                report.CrashFrame = crashFrame;
                report.CrashInfo = nes.GetCrashInfo();
                Emit(report, json, outPath);
                return 1;
            }

            report.Result = "ok";
            Emit(report, json, outPath);
            return 0;
        }
        catch (Cartridge.UnsupportedMapperException ume)
        {
            Console.Error.WriteLine($"Unsupported mapper {ume.MapperId} ({ume.MapperName}).");
            return 4;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            return 5;
        }
    }

    // ---- core application ----------------------------------------------------

    // internal, not private: TraceCli reuses this verbatim so --trace and --romtest agree on what
    // "the requested core actually applied" means. A second copy would be free to drift.
    internal static CoreApplyReport ApplyCore(string kind, string? requested, Func<string, bool> set, Func<string> get)
    {
        if (requested == null)
            return new CoreApplyReport { Kind = kind, Requested = null, Accepted = true, Effective = get(), Applied = true };

        bool accepted = set(requested);
        string effective = get();
        // GetXCoreId() returns the live core's type name ("CPU_FIX"), not the bare suffix ("FIX").
        bool matches = effective.Equals(requested, StringComparison.OrdinalIgnoreCase)
                    || effective.EndsWith("_" + requested, StringComparison.OrdinalIgnoreCase);
        return new CoreApplyReport
        {
            Kind = kind, Requested = requested, Accepted = accepted,
            Effective = effective, Applied = accepted && matches,
        };
    }

    // ---- input script --------------------------------------------------------

    internal readonly struct InputStep
    {
        public InputStep(int frame, bool[] held, List<string> names) { Frame = frame; Held = held; Names = names; }
        public int Frame { get; }
        public bool[] Held { get; }
        public List<string> Names { get; }
    }

    // Index order fixed by NesEmulator.Input.SetInput (Windows/NesEmulator/board/Input.cs:13):
    // 0=A 1=B 2=Select 3=Start 4=Up 5=Down 6=Left 7=Right. NES.SetInputs() passes the array
    // through unremapped.
    private static readonly Dictionary<string, int> ButtonIndex = new(StringComparer.OrdinalIgnoreCase)
    {
        ["A"] = 0, ["B"] = 1, ["Select"] = 2, ["Start"] = 3,
        ["Up"] = 4, ["Down"] = 5, ["Left"] = 6, ["Right"] = 7,
    };

    // internal, not private: --trace must apply an input script with byte-identical semantics to
    // --romtest, so there is exactly one parser and exactly one definition of "held from this frame
    // inclusive". Writing a second one is the classic way a differential test silently lies.
    private static bool ParseOnOff(string v) => v.ToLowerInvariant() switch
    {
        "on" or "true" or "1" or "yes" => true,
        "off" or "false" or "0" or "no" => false,
        _ => throw new FormatException($"expected on|off, got '{v}'"),
    };

    /// <summary>"--input @FILE": the script is read from FILE (a 40-minute script is ~55k characters, over Windows' 32767-character
    /// command line). Anything else is the script itself.</summary>
    internal static string? InputArg(string? v) =>
        v is { Length: > 1 } && v[0] == '@' && File.Exists(v[1..]) ? File.ReadAllText(v[1..]).Trim() : v;

    internal static List<InputStep> ParseInputScript(string? script)
    {
        var steps = new List<InputStep>();
        if (string.IsNullOrWhiteSpace(script)) return steps;
        // "@file": the script is read from that file (a 10-minute script is longer than a Windows command line may be)
        if (script.StartsWith('@')) script = File.ReadAllText(script[1..]).Trim();

        foreach (var rawStep in script.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var step = rawStep.Trim();
            if (step.Length == 0) continue;

            int colon = step.IndexOf(':');
            if (colon < 0) throw new FormatException($"step '{step}' has no ':' (expected frame:buttons)");
            if (!int.TryParse(step[..colon].Trim(), out int frame) || frame < 0)
                throw new FormatException($"step '{step}' has a bad frame number");

            var held = new bool[8];
            var names = new List<string>();
            foreach (var rawBtn in step[(colon + 1)..].Split('+', StringSplitOptions.RemoveEmptyEntries))
            {
                var btn = rawBtn.Trim();
                if (btn.Length == 0) continue;
                if (!ButtonIndex.TryGetValue(btn, out int idx))
                    throw new FormatException($"unknown button '{btn}' (valid: {string.Join(", ", ButtonIndex.Keys)})");
                held[idx] = true;
                names.Add(btn);
            }
            steps.Add(new InputStep(frame, held, names));
        }

        // Stable sort by frame so the runner can walk the list with a single cursor.
        return steps.OrderBy(s => s.Frame).ToList();
    }

    // ---- framebuffer signals -------------------------------------------------

    // FNV-1a 64: stable across runs, processes and machines (unlike string/array GetHashCode,
    // which is randomized per-process), so two separate invocations' hashes are comparable.
    private static string Fnv1a64(byte[] data)
    {
        ulong h = 14695981039346656037UL;
        foreach (byte b in data) { h ^= b; h *= 1099511628211UL; }
        return h.ToString("X16");
    }

    // Framebuffer is RGBA bytes; alpha is ignored. Bounded by the 64-entry NES palette in practice,
    // so an uncapped HashSet is cheap. 1 == a flat single-color screen (nothing rendered).
    private static int CountDistinctColors(byte[] fb)
    {
        var seen = new HashSet<int>();
        for (int i = 0; i + 3 < fb.Length; i += 4)
            seen.Add((fb[i] << 16) | (fb[i + 1] << 8) | fb[i + 2]);
        return seen.Count;
    }

    // ---- output --------------------------------------------------------------

    private static void Emit(RomTestReport report, bool json, string? outPath)
    {
        string text = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        if (outPath != null)
        {
            try { File.WriteAllText(outPath, text); }
            catch (Exception ex) { Console.Error.WriteLine($"Failed to write --out file: {ex.Message}"); }
        }
        Console.WriteLine(json ? text : Humanize(report));
        Console.Out.Flush();
    }

    // Workshop is a WinExe (it has to be - it's a WinForms app), so a bare interactive run has no
    // stdout handle at all and Console.WriteLine goes nowhere. Piped/redirected runs are fine and
    // must NOT be touched, so only borrow the parent's console when there is genuinely no stdout.
    //
    // Note Console.IsOutputRedirected cannot make this call: with a null handle GetFileType()
    // reports FILE_TYPE_UNKNOWN, which .NET reads as "redirected" - the exact case we need to fix.
    private const int StdOutputHandle = -11;
    private const int AttachParentProcess = -1;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(IntPtr hFile);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    internal static void EnsureConsole()
    {
        try
        {
            IntPtr h = GetStdHandle(StdOutputHandle);
            bool haveRealStdout = h != IntPtr.Zero && h != new IntPtr(-1) && GetFileType(h) != 0; // 0 = FILE_TYPE_UNKNOWN
            if (haveRealStdout) return;
            if (!AttachConsole(AttachParentProcess)) return;
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
            Console.SetError(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });
        }
        catch { /* best-effort only - --out and the exit code stay authoritative */ }
    }

    private static string Humanize(RomTestReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"ROM        : {r.Rom} ({r.RomBytes} bytes)");
        foreach (var c in new[] { r.Cpu, r.Ppu, r.Apu })
        {
            if (c == null) continue;
            string req = c.Requested ?? "(default)";
            sb.AppendLine($"{c.Kind,-11}: requested={req} accepted={c.Accepted} effective={c.Effective} applied={c.Applied}");
        }
        if (r.InputSteps.Count > 0)
        {
            sb.AppendLine($"Input      : {r.InputSteps.Count} step(s)");
            foreach (var s in r.InputSteps) sb.AppendLine($"             frame {s.Frame} -> {s.Buttons}");
        }
        else sb.AppendLine("Input      : (none)");
        sb.AppendLine($"Frames     : ran {r.FramesRun} of {r.RequestedFrames}");
        sb.AppendLine($"Framebuffer: {r.FrameBufferBytes} bytes, hash={r.FrameBufferHash}, distinct colors={r.DistinctColors}");
        if (r.Result == "crashed")
            sb.AppendLine($"RESULT     : CRASHED at frame {r.CrashFrame}: {r.CrashInfo}");
        else if (r.Result == "core-not-applied")
            sb.AppendLine("RESULT     : FAILED - a requested core did not apply (see 'applied=False' above)");
        else
            sb.AppendLine("RESULT     : OK - no crash");
        return sb.ToString().TrimEnd();
    }

    // ---- report shape --------------------------------------------------------

    private sealed class RomTestReport
    {
        public string Rom { get; set; } = "";
        public int RomBytes { get; set; }
        public CoreApplyReport? Cpu { get; set; }
        public CoreApplyReport? Ppu { get; set; }
        public CoreApplyReport? Apu { get; set; }
        public List<InputStepReport> InputSteps { get; set; } = new();
        public int RequestedFrames { get; set; }
        public int FramesRun { get; set; }
        public int FrameBufferBytes { get; set; }
        public string FrameBufferHash { get; set; } = "";
        public int DistinctColors { get; set; }
        public string? AudioHash { get; set; }
        public long? AudioSamples { get; set; }
        public string Result { get; set; } = "";
        public int? CrashFrame { get; set; }
        public string? CrashInfo { get; set; }
    }

    internal sealed class CoreApplyReport
    {
        public string Kind { get; set; } = "";
        public string? Requested { get; set; }
        public bool Accepted { get; set; }
        public string Effective { get; set; } = "";
        public bool Applied { get; set; }
    }

    private sealed class InputStepReport
    {
        public int Frame { get; set; }
        public string Buttons { get; set; } = "";
    }
}
