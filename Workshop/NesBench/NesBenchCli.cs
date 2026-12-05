using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using NesEmulator;

namespace BrokenNes.Workshop.NesBench;

/// <summary>
/// <c>--nesbench</c>: the NES-LAZY bench leg (C:/BrokenNes-work/cog/NES-LAZY/MODEL.md section 3, prerequisite P0). One ROM, FIX/FIX/FIX, the
/// preset's scripted input, 600 warm-up frames then 3,000 measured ones; the stopwatch is around <c>RunFrame</c> only (the input, the audio drain
/// and the hashes are outside it). Prints the timing rig's line (tools/cogrig "Runner contract": <c>COGRIG v1 key= ms= clock= units= hash= work=</c>)
/// and the hashes of the last frame, the last frame's audio, the end state and every measured frame.
/// <para><c>--census</c> counts what the cost model needs over the measured window (not a timed run).</para>
/// Exit codes: 0 ran | 1 the emulator crashed | 2 usage, ROM not there, sha256 differs | 3 a core did not apply | 5 unexpected.
/// </summary>
internal static class NesBenchCli
{
    private const string Usage =
        "Usage: --nesbench --preset KEY | --rom FILE [--input SCRIPT]   (KEY: smb1 mm2 contra kirby cv3 vrun4 vrun30; holdout: smb3 smb1r zelda2 toads batman)\n" +
        "       [--warm 600] [--frames 3000] [--preroll N] [--census] [--json FILE] [--png-at F,F --png-dir DIR] [--ram HEX,HEX] [--presets FILE]\n" +
        "       --preroll: frames from power-on before the window (default: the preset's). --png-at counts window frames (600 = the last warm-up frame).\n" +
        "       [--ab SWITCH]   two child legs, without and with NESLAZY_<SWITCH>=1: both times and whether the hashes agree (a quick look, not a verdict)\n" +
        "       [--list]        the presets\n" +
        "  The timing rig's variables COGRIG_WARM_UNITS / COGRIG_TIMED_UNITS / COGRIG_HEAD_UNITS / COGRIG_PRESET are the defaults when set.\n" +
        "  Timing is refused on a holdout preset (the hashes are still printed) unless --holdout-timing is given (merge time only).";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
#if NES_TWIN
    private const string TwinHooks = "in";    // one null test at the head of the bus's slow read and slow write paths
#else
    private const string TwinHooks = "out";   // built with -p:NesTwin=false: the timed flavour
#endif

    private static int EnvInt(string name, int fallback) => int.TryParse(Environment.GetEnvironmentVariable(name), out int v) && v > 0 ? v : fallback;

    public static int Run(string[] args)
    {
        RomTestCli.EnsureConsole();
        string? preset = Environment.GetEnvironmentVariable("COGRIG_PRESET") is { Length: > 0 } ep ? ep : null, rom = null, input = null, jsonOut = null, presetsFile = null, ab = null, pngDir = ".";
        var pngAt = new HashSet<int>();
        bool census = false, list = false, holdoutTiming = false; int warm = -1, timed = -1, preroll = -1;
        var ramAt = new List<int>();
        try
        {
            for (int i = 1; i < args.Length; i++)
                switch (args[i])
                {
                    case "--preset": preset = args[++i]; break;
                    case "--rom": rom = args[++i]; break;
                    case "--input": input = RomTestCli.InputArg(args[++i]); break;
                    case "--warm": warm = int.Parse(args[++i]); break;
                    case "--frames": timed = int.Parse(args[++i]); break;
                    case "--preroll": preroll = int.Parse(args[++i]); break;
                    case "--ram": ramAt = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => Convert.ToInt32(x, 16)).ToList(); break;
                    case "--census": census = true; break;
                    case "--json": jsonOut = args[++i]; break;
                    case "--presets": presetsFile = args[++i]; break;
                    case "--png-at": pngAt = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToHashSet(); break;
                    case "--png-dir": pngDir = args[++i]; break;
                    case "--ab": ab = args[++i].ToUpperInvariant(); break;
                    case "--list": list = true; break;
                    case "--holdout-timing": holdoutTiming = true; break;
                    default: Console.Error.WriteLine($"Unknown argument: {args[i]}\n{Usage}"); return 2;
                }
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or FormatException) { Console.Error.WriteLine($"Bad arguments: {ex.Message}\n{Usage}"); return 2; }

        try
        {
            var presets = NesBenchPresets.Load(presetsFile);
            if (list)
            {
                foreach (var p in presets) Console.WriteLine($"{p.Key,-9} {p.Set,-7} mapper {p.Mapper,-3} preroll {p.Preroll,-5} play from {p.PlayFrom,-5} {Path.GetFileName(p.Rom)}\n        {p.Note}");
                return 0;
            }
            if (warm < 0) warm = EnvInt("COGRIG_WARM_UNITS", NesBenchPresets.Warm);
            if (timed < 0) timed = EnvInt("COGRIG_TIMED_UNITS", NesBenchPresets.Timed);
            int head = Math.Min(timed, EnvInt("COGRIG_HEAD_UNITS", Math.Max(1, timed / 10)));
            if (ab != null) return RunAb(args, ab);

            byte[] romBytes; string romPath, key; bool holdout = false; NesBenchPreset? pre = null;
            if (preset != null)
            {
                pre = NesBenchPresets.Select(presets, preset).Single();
                romBytes = NesBenchPresets.ReadRom(pre, out romPath);
                input ??= pre.Input; key = pre.Key; holdout = pre.Set != "bench";
                if (preroll < 0) preroll = pre.Preroll;
            }
            else if (rom != null) { romPath = RomStore.Map(rom); romBytes = File.ReadAllBytes(romPath); key = Path.GetFileNameWithoutExtension(romPath).Replace(' ', '_'); }
            else { Console.Error.WriteLine(Usage); return 2; }
#if !NES_TWIN
            if (census) { Console.Error.WriteLine("--census needs the tap: this build has it compiled out (-p:NesTwin=false)."); return 2; }
#endif
            if (preroll < 0) preroll = 0;
            int total = warm + timed;
            var pad = new NesBenchPresets.Pad(NesBenchPresets.ExpandInput(input ?? "", preroll + total + 600));
            NES nes;
            try { nes = NesBenchPresets.NewMachine(romBytes, Path.GetFileName(romPath)); }
            catch (InvalidOperationException ex) { Console.Error.WriteLine(ex.Message); return 3; }
            var bus = nes.DebugBus!;
            Console.WriteLine($"nesbench: preset={key} rom=\"{Path.GetFileName(romPath)}\" mapper={bus.cartridge.mapper.GetType().Name} cores={nes.GetCpuCoreId()}/{nes.GetPpuCoreId()}/{nes.GetApuCoreId()} preroll={preroll} warm={warm} timed={timed} twin_hooks={TwinHooks} switches=[{bus.Lazy.Describe()}] switch_flavour={NesLazySwitches.Flavour}{(census ? " CENSUS (not a timed run)" : "")}");

            const int Blocks = 10;
            bool plant = BrokenNes.CogRig.CogPlant.Active;   // static readonly behind it: one predictable test per frame when off
            long[] blockTicks = new long[Blocks]; int[] blockFrames = new int[Blocks];
            long warmTicks = 0, timedTicks = 0, headTicks = 0, cycles0 = 0;
            ulong rolling = 0xCBF29CE484222325UL, frameHash = 0, audioHash = 0;
            TimeSpan cpu0 = default; int[] gc0 = new int[3];
            float[] audioBuf = new float[8192]; int audioCount;   // drained without allocating (IAPU.ReadSamples): no garbage in the measured window
            var proc = Process.GetCurrentProcess();
#if NES_TWIN
            NesTwinTap? tap = null; var counter = new InstructionCounter();
#endif
            // f counts the window (0 = first warm-up frame); the script and the machine count from power-on (f + preroll)
            for (int f = -preroll; f < total; f++)
            {
                if (f == warm)
                {
                    // a clean heap at the boundary: nothing the title screen or the tiered JIT left behind is collected inside the measured window
                    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                    cycles0 = nes.DebugCpuCycle; proc.Refresh(); cpu0 = proc.TotalProcessorTime;
                    BrokenNes.CogRig.CogPlant.ResetClock();   // the plant's stopwatch covers the measured window only
                    for (int g = 0; g < 3; g++) gc0[g] = GC.CollectionCount(g);
#if NES_TWIN
                    if (census)
                    {
                        tap = new NesTwinTap { Census = new NesCensus { CountWramAsMapperWrite = bus.cartridge.mapper is Mapper5 } };
                        bus.Twin = tap; nes.DebugHook = counter;
                        var i0 = bus.GetInstrumentation(); tap.Census.BusAccesses = -(i0.Reads + i0.Writes);
                    }
#endif
                }
                nes.SetInputs(pad.For(f + preroll), null);
                long t0 = Stopwatch.GetTimestamp();
                nes.RunFrame();
                if (plant) BrokenNes.CogRig.CogPlant.Burn();   // the timing rig's planted work (COGRIG_PLANT=1): inside the frame's timed span, changes no state
                long dt = Stopwatch.GetTimestamp() - t0;
                if (nes.IsCrashed()) { Console.Error.WriteLine($"crashed at frame {f}: {nes.GetCrashInfo()}"); return 1; }
                // outside the stopwatch: the frame's audio and the hashes
                audioCount = 0;
                for (int got; audioCount < audioBuf.Length && (got = bus.ActiveAPU.ReadSamples(audioBuf.AsSpan(audioCount))) > 0;) audioCount += got;
                float expansion = bus.GetExpansionAudioSample();   // what the bus would add for the MMC5 at this drain
                if (f < 0) { }
                else if (f < warm) warmTicks += dt;
                else
                {
                    int m = f - warm;
                    timedTicks += dt; if (m < head) headTicks += dt;
                    int b = (int)((long)m * Blocks / timed); blockTicks[b] += dt; blockFrames[b]++;
                    frameHash = NesTwinHash.Bytes(nes.GetFrameBuffer());
                    audioHash = NesTwinHash.Mix(NesTwinHash.Floats(audioBuf.AsSpan(0, audioCount)), (uint)BitConverter.SingleToInt32Bits(expansion));
                    rolling = NesTwinHash.Mix(NesTwinHash.Mix(rolling, frameHash), audioHash);
#if NES_TWIN
                    tap?.Census?.CatchUp(bus, NesCensus.CuFrameEnd);
#endif
                }
                if (pngAt.Contains(f + 1))
                {
                    Directory.CreateDirectory(pngDir); MixLab.MixLabCli.SaveRgba(nes.GetFrameBuffer(), 256, 240, Path.Combine(pngDir, $"{key}_f{f + 1:D5}.png"));
                    if (ramAt.Count > 0) Console.WriteLine($"nesbench: ram at window frame {f + 1}: " + string.Join(" ", ramAt.Select(a => $"${a:X4}={bus.PeekRam(a):X2}")));
                }
            }
            proc.Refresh(); double cpuMs = (proc.TotalProcessorTime - cpu0).TotalMilliseconds;
            long work = nes.DebugCpuCycle - cycles0;
#if NES_TWIN
            if (census) { bus.Twin = null; nes.DebugHook = null; }
#endif
            ulong stateHash = NesTwinHash.Text(nes.SaveState());
            double ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
            double wallMs = ms(timedTicks);
            bool showTime = !census && (!holdout || holdoutTiming);

            if (showTime)
            {
                for (int b = 0; b < Blocks; b++)
                    if (blockFrames[b] > 0) Console.WriteLine(string.Create(Inv, $"nesbench: block {b + 1,2}/{Blocks} frames {warm + (long)b * timed / Blocks}-{warm + (long)(b + 1) * timed / Blocks - 1} ms_per_frame={ms(blockTicks[b]) / blockFrames[b]:F4}"));
                Console.WriteLine(string.Create(Inv, $"nesbench: ms_per_frame={wallMs / timed:F4} (wall, RunFrame only) warm_ms_per_frame={ms(warmTicks) / Math.Max(1, warm):F4} head_ms_per_frame={ms(headTicks) / head:F4} process_cpu_ms_per_frame={cpuMs / timed:F4}"));
            }
            else Console.WriteLine(census ? "nesbench: timing withheld (census run: the tap and the instruction hook are installed)" : "nesbench: timing withheld (holdout preset: exactness only until merge time)");
            ulong legHash = NesTwinHash.Mix(rolling, stateHash);   // what voids a leg: every measured picture, every measured frame's audio, and the end state
            Console.WriteLine($"nesbench: frame_hash={frameHash:X16} audio_hash={audioHash:X16} state_hash={stateHash:X16} rolling_hash={rolling:X16} leg_hash={legHash:X16} cpu_cycles={work}");
            string gc = $"{GC.CollectionCount(0) - gc0[0]}/{GC.CollectionCount(1) - gc0[1]}/{GC.CollectionCount(2) - gc0[2]}";
            if (showTime)
                Console.WriteLine(string.Create(Inv, $"COGRIG v1 key={key} ms={wallMs:F3} clock=wall units={timed} hash={legHash:X16} work={work} cpu_ms={cpuMs:F3} wall_ms={wallMs:F3} warm_ms={ms(warmTicks):F3} head_ms={ms(headTicks):F3}{(plant ? string.Create(Inv, $" plant_ms={BrokenNes.CogRig.CogPlant.PlantMs:F3}") : "")} gc={gc}"));
            if (BrokenNes.CogRig.CogPlant.NullSwitch) Console.WriteLine("nesbench: cogrig_null 1");   // proof that the true-null switch was read

            object? censusObj = null;
#if NES_TWIN
            if (census) { var i1 = bus.GetInstrumentation(); tap!.Census!.BusAccesses += i1.Reads + i1.Writes; tap.Census.Instructions = counter.Count; tap.Census.Frames = timed; censusObj = CensusReport(tap.Census, key); }
#endif
            if (jsonOut != null)
            {
                var doc = new Dictionary<string, object?>
                {
                    ["preset"] = key, ["rom"] = Path.GetFileName(romPath), ["set"] = pre?.Set ?? "", ["mapper"] = bus.cartridge.mapper.GetType().Name,
                    ["warm"] = warm, ["timed"] = timed, ["twin_hooks"] = TwinHooks, ["switches"] = bus.Lazy.Describe(), ["host"] = Environment.MachineName,
                    ["frame_hash"] = frameHash.ToString("X16"), ["audio_hash"] = audioHash.ToString("X16"), ["state_hash"] = stateHash.ToString("X16"), ["rolling_hash"] = rolling.ToString("X16"), ["leg_hash"] = legHash.ToString("X16"), ["preroll"] = preroll,
                    ["cpu_cycles"] = work, ["ms_per_frame"] = showTime ? wallMs / timed : null, ["process_cpu_ms_per_frame"] = showTime ? cpuMs / timed : null,
                    ["block_ms_per_frame"] = showTime ? Enumerable.Range(0, Blocks).Select(b => blockFrames[b] > 0 ? ms(blockTicks[b]) / blockFrames[b] : 0).ToArray() : null,
                    ["gc"] = gc, ["census"] = censusObj,
                };
                File.WriteAllText(jsonOut, JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true }));
            }
            Console.Out.Flush();
            return 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException or FormatException) { Console.Error.WriteLine(ex.Message); return 2; }
        catch (Cartridge.UnsupportedMapperException ume) { Console.Error.WriteLine($"Unsupported mapper {ume.MapperId} ({ume.MapperName})."); return 2; }
        catch (Exception ex) { Console.Error.WriteLine(ex.ToString()); return 5; }
    }

    // --ab SWITCH: the same leg twice as child processes, A without the switch and B with NESLAZY_<SWITCH>=1. A look for the implementer only:
    // two legs on a shared PC are not a measurement (the timing rig is: tools/cogrig).
    private static int RunAb(string[] args, string sw)
    {
        if (Array.IndexOf(NesLazySwitches.Names, sw) < 0) { Console.Error.WriteLine($"no switch '{sw}' (have: {string.Join(", ", NesLazySwitches.Names)})"); return 2; }
        var pass = new List<string>();
        for (int i = 0; i < args.Length; i++) { if (args[i] == "--ab") { i++; continue; } pass.Add(args[i]); }
        string exe = Environment.ProcessPath!;
        var lines = new string?[2];
        for (int arm = 0; arm < 2; arm++)
        {
            var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, UseShellExecute = false };
            foreach (string a in pass) psi.ArgumentList.Add(a);
            psi.Environment["NESLAZY_" + sw] = arm == 1 ? "1" : "0";
            using var p = Process.Start(psi)!;
            string outp = p.StandardOutput.ReadToEnd(); p.WaitForExit();
            lines[arm] = outp.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("COGRIG v1 "));
            Console.WriteLine($"nesbench --ab: arm {(arm == 0 ? "A (off)" : $"B ({sw})")} rc={p.ExitCode} {lines[arm] ?? "(no result line)"}");
            if (p.ExitCode != 0 || lines[arm] == null) return p.ExitCode != 0 ? p.ExitCode : 5;
        }
        string Field(string line, string name) => line.Split(' ').First(x => x.StartsWith(name + "="))[(name.Length + 1)..];
        double a0 = double.Parse(Field(lines[0]!, "ms"), Inv), b0 = double.Parse(Field(lines[1]!, "ms"), Inv);
        bool same = Field(lines[0]!, "hash") == Field(lines[1]!, "hash") && Field(lines[0]!, "work") == Field(lines[1]!, "work");
        Console.WriteLine(string.Create(Inv, $"nesbench --ab: {sw} B/A = {b0 / a0:F4} (one leg each on this PC: NOT a verdict), hashes {(same ? "IDENTICAL" : "DIFFER")}"));
        return same ? 0 : 1;
    }

#if NES_TWIN
    private sealed class InstructionCounter : INesInstructionHook { public long Count; public void BeforeInstruction(long cpuCycle) => Count++; }

    private static readonly string[] LinePhases = { "visible", "postrender", "vblank", "prerender" };

    private static object CensusReport(NesCensus c, string key)
    {
        double n = Math.Max(1, c.Frames);
        double F(long v) => Math.Round(v / n, 3);
        var regs = new Dictionary<string, object>();
        var sb = new StringBuilder();
        sb.AppendLine(string.Create(Inv, $"census {key}: per frame over {c.Frames} frames"));
        sb.AppendLine(string.Create(Inv, $"  instructions {F(c.Instructions)}  non-RAM reads: PRG {F(c.PrgReads)} (of them inside another cycle: {F(c.NestedReads)})  WRAM reads {F(c.WramReads)}  WRAM writes {F(c.WramWrites)}"));
        long ppuR = c.PpuReads.Sum(), ppuW = c.PpuWrites.Sum();
        sb.AppendLine(string.Create(Inv, $"  PPU register reads {F(ppuR)}  writes {F(ppuW)}   (by register; line phase visible/postrender/vblank/prerender, each as dots 0-255 + dots 256-340)"));
        for (int r = 0; r < 8; r++)
        {
            long rr = 0, ww = 0; for (int k = 0; k < 8; k++) { rr += c.PpuReads[r * 8 + k]; ww += c.PpuWrites[r * 8 + k]; }
            if (rr + ww == 0) continue;
            string Cells(long[] a) => string.Join(" / ", Enumerable.Range(0, 4).Select(lp => string.Create(Inv, $"{F(a[r * 8 + lp * 2])}+{F(a[r * 8 + lp * 2 + 1])}")));
            if (rr > 0) sb.AppendLine(string.Create(Inv, $"    $200{r} reads  {F(rr),9}   {Cells(c.PpuReads)}"));
            if (ww > 0) sb.AppendLine(string.Create(Inv, $"    $200{r} writes {F(ww),9}   {Cells(c.PpuWrites)}"));
            var byPhase = new Dictionary<string, object>();
            for (int lp = 0; lp < 4; lp++) byPhase[LinePhases[lp]] = new { reads_dot0_255 = F(c.PpuReads[r * 8 + lp * 2]), reads_dot256_340 = F(c.PpuReads[r * 8 + lp * 2 + 1]), writes_dot0_255 = F(c.PpuWrites[r * 8 + lp * 2]), writes_dot256_340 = F(c.PpuWrites[r * 8 + lp * 2 + 1]) };
            regs[$"$200{r}"] = new { reads = F(rr), writes = F(ww), by_phase = byPhase };
        }
        sb.AppendLine(string.Create(Inv, $"  $4014 writes {F(c.OamDmaWrites)}  OAM DMAs run {F(c.OamDmas)} ({F(c.OamDmaCycles)} cycles)  $4000-$4017: APU writes {F(c.ApuWrites)}, $4015 reads {F(c.Status4015Reads)}, other APU reads {F(c.ApuReads - c.Status4015Reads)}, pad reads {F(c.PadReads)}, pad strobes {F(c.PadWrites)}"));
        sb.AppendLine(string.Create(Inv, $"  mapper: register writes $8000+ {F(c.MapperRegWrites)}  $4020-$5FFF writes {F(c.LowMapperWrites)} reads {F(c.LowMapperReads)}  MMC3 clocks {F(c.Mmc3Clocks)} (IRQs raised {F(c.Mmc3Irqs)})  MMC5 line hooks {F(c.Mmc5LineHooks)}"));
        sb.AppendLine(string.Create(Inv, $"  interrupts taken: NMI {F(c.Nmi)}  IRQ {F(c.Irq)}  BRK {F(c.Brk)}   NMI edges raised {F(c.NmiEdges)}"));
        sb.AppendLine(string.Create(Inv, $"  DMC: fetches {F(c.DmcFetches)}  halts on a read {F(c.DmcHalts)} ({F(c.DmcHaltCycles)} cycles)  fetches inside an OAM DMA {F(c.DmcInOamDma)}   frame sequencer: quarter {F(c.QuarterFrames)} half {F(c.HalfFrames)}"));
        var cu = new Dictionary<string, object>();
        sb.AppendLine("  lazy-PPU catch-up points (H-P1 catch-up set), per frame: all / those that end a lump of 1 dot or more");
        for (int k = 0; k < NesCensus.CuCount; k++)
        {
            cu[NesCensus.CuNames[k]] = new { points = F(c.CatchUps[k]), forced_flushes = F(c.LumpStarts[k]) };
            if (c.CatchUps[k] > 0) sb.AppendLine(string.Create(Inv, $"    {NesCensus.CuNames[k],-13} {F(c.CatchUps[k]),9} / {F(c.LumpStarts[k]),9}"));
        }
        double meanLump = c.Lumps > 0 ? (double)c.LumpDots / c.Lumps : 0;
        sb.AppendLine(string.Create(Inv, $"    forced flushes {F(c.Lumps)} per frame, mean lump {meanLump:F1} dots, longest {c.LongestLump} dots; eager today: {F(c.BusAccesses)} bus accesses per frame (one PPU step each)"));
        sb.Append("    lump sizes (dots: share of lumps, share of dots):");
        var hist = new List<object>();
        for (int k = 0; k < c.LumpLog2.Length; k++)
        {
            if (c.LumpLog2[k] == 0) continue;
            hist.Add(new { from_dots = 1 << k, to_dots = (1 << (k + 1)) - 1, per_frame = F(c.LumpLog2[k]), dots_per_frame = F(c.LumpDotsLog2[k]) });
            sb.Append(string.Create(Inv, $" {1 << k}-{(1 << (k + 1)) - 1}: {100.0 * c.LumpLog2[k] / Math.Max(1, c.Lumps):F1}%, {100.0 * c.LumpDotsLog2[k] / Math.Max(1, c.LumpDots):F1}%;"));
        }
        Console.WriteLine(sb.ToString());
        return new
        {
            frames = c.Frames, per_frame = new
            {
                instructions = F(c.Instructions), bus_accesses = F(c.BusAccesses), prg_reads = F(c.PrgReads), nested_reads = F(c.NestedReads), wram_reads = F(c.WramReads), wram_writes = F(c.WramWrites),
                ppu_register_reads = F(ppuR), ppu_register_writes = F(ppuW), ppu_registers = regs,
                oam_dma_writes = F(c.OamDmaWrites), oam_dmas = F(c.OamDmas), oam_dma_cycles = F(c.OamDmaCycles),
                apu_writes = F(c.ApuWrites), status_4015_reads = F(c.Status4015Reads), pad_reads = F(c.PadReads), pad_strobes = F(c.PadWrites),
                mapper_register_writes = F(c.MapperRegWrites), low_mapper_writes = F(c.LowMapperWrites), low_mapper_reads = F(c.LowMapperReads),
                mmc3_clocks = F(c.Mmc3Clocks), mmc3_irqs = F(c.Mmc3Irqs), mmc5_line_hooks = F(c.Mmc5LineHooks),
                nmi = F(c.Nmi), irq = F(c.Irq), brk = F(c.Brk), nmi_edges = F(c.NmiEdges),
                dmc_fetches = F(c.DmcFetches), dmc_halts = F(c.DmcHalts), dmc_halt_cycles = F(c.DmcHaltCycles), dmc_in_oam_dma = F(c.DmcInOamDma),
                quarter_frames = F(c.QuarterFrames), half_frames = F(c.HalfFrames),
                catch_up = cu, forced_flushes = F(c.Lumps), mean_lump_dots = Math.Round(meanLump, 2), longest_lump_dots = c.LongestLump, lump_histogram = hist,
            },
        };
    }
#endif
}

/// <summary>The bench's hashes (64-bit multiply-xor over whole words): stable across runs, processes and machines.</summary>
internal static class NesTwinHash
{
    public static ulong Mix(ulong h, ulong v) { h = (h ^ v) * 0x9E3779B97F4A7C15UL; return h ^ (h >> 29); }
    public static ulong Bytes(ReadOnlySpan<byte> data)
    {
        ulong h = 0xCBF29CE484222325UL;
        var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(data);
        for (int i = 0; i < words.Length; i++) h = Mix(h, words[i]);
        for (int i = words.Length * 8; i < data.Length; i++) h = (h ^ data[i]) * 0x100000001B3UL;
        return h;
    }
    public static ulong Floats(ReadOnlySpan<float> f) => Bytes(System.Runtime.InteropServices.MemoryMarshal.AsBytes(f));
    public static ulong Text(string s) => Bytes(System.Runtime.InteropServices.MemoryMarshal.AsBytes(s.AsSpan()));
}
