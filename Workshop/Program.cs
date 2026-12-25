using System;
#if !WORKSHOP_CLI
using System.Windows.Forms;
#endif

namespace BrokenNes.Workshop;

internal static class Program
{
    /// <summary>
    /// Two entry points sharing the exact same linked cores: an interactive WinForms debug UI
    /// (default), and a headless mode for scripted/automated accuracy runs (--headless ...).
    /// Deliberately one executable, not two projects - see HeadlessRunner for why.
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        NesEmulator.Systems.Consoles.WideMessEnabled = true;   // the WideMess console (docs/projects/widemess-spec.md): Workshop's runners and tests offer it
        // BROKENNES_MD_SLOTSET="boot=790000;...": the Genesis experiment settings of --md-run --slot-set for every Workshop command (--romtest included), so a
        // T1 run can be repeated with one (release3 L1: the power-on phase of Genplus-gx). Test tool only; the app never reads it.
        if (Environment.GetEnvironmentVariable("BROKENNES_MD_SLOTSET") is { Length: > 0 } mdSlots) Sega.MdRunCli.ApplySlotSet(mdSlots);
        if (args.Length > 0 && args[0].Equals("--headless", StringComparison.OrdinalIgnoreCase))
        {
            return HeadlessRunner.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--accuracycoin", StringComparison.OrdinalIgnoreCase))
        {
            return AccuracyCoinCli.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--playmovie", StringComparison.OrdinalIgnoreCase))
        {
            return TasCli.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--selfplay", StringComparison.OrdinalIgnoreCase))
        {
            return SelfPlayCli.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--verify-selfplay-movie", StringComparison.OrdinalIgnoreCase))
        {
            return MovieVerifyCli.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--diag-savestate-roundtrip", StringComparison.OrdinalIgnoreCase))
        {
            return SaveStateRoundtripDiagCli.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--benchmark", StringComparison.OrdinalIgnoreCase))
        {
            return BenchmarkCli.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--romtest", StringComparison.OrdinalIgnoreCase))
        {
            return RomTestCli.Run(args);
        }
        // NES-LAZY climb: the bench leg and the shadow twin (Workshop/NesBench)
        if (args.Length > 0 && args[0].Equals("--nesbench", StringComparison.OrdinalIgnoreCase)) return NesBench.NesBenchCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--nesauthor", StringComparison.OrdinalIgnoreCase)) return NesBench.NesAuthorCli.Run(args);
#if NES_TWIN
        if (args.Length > 0 && args[0].Equals("--nestwin", StringComparison.OrdinalIgnoreCase)) return NesBench.NesTwinCli.Run(args);
#else
        if (args.Length > 0 && args[0].Equals("--nestwin", StringComparison.OrdinalIgnoreCase)) { Console.Error.WriteLine("--nestwin is not in this build (-p:NesTwin=false: the timed flavour)."); return 2; }
#endif
        if (args.Length > 0 && args[0].Equals("--butcher-soundcheck", StringComparison.OrdinalIgnoreCase)) return ButcherCli.SoundCheck(args);
        if (args.Length > 0 && args[0].Equals("--snestest", StringComparison.OrdinalIgnoreCase))
        {
            return SnesTestCli.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--mixlab", StringComparison.OrdinalIgnoreCase))
        {
            return MixLab.MixLabCli.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--sega-test", StringComparison.OrdinalIgnoreCase)) return Sega.SegaFoundationTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--sega-chips-test", StringComparison.OrdinalIgnoreCase)) return Sega.SegaChipsTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--z80test", StringComparison.OrdinalIgnoreCase)) return Sega.Z80TestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--gate-probes", StringComparison.OrdinalIgnoreCase)) return GateProbes.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86test", StringComparison.OrdinalIgnoreCase)) return X86.X86TestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x87jitdiff", StringComparison.OrdinalIgnoreCase)) return X86.X87JitDiff.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86cpu", StringComparison.OrdinalIgnoreCase)) return X86.X86CpuCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86oracle", StringComparison.OrdinalIgnoreCase)) return X86.X86OracleCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86superb", StringComparison.OrdinalIgnoreCase)) return X86.X86SuperbCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86armfuzz", StringComparison.OrdinalIgnoreCase)) return X86.X86ArmFuzzCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86tierdir", StringComparison.OrdinalIgnoreCase)) return X86.X86TierDirCli.Run(args);   // REV-COLD200 / REV-COLDI3: directed programs for X86_TIER
        if (args.Length > 0 && args[0].Equals("--x86net", StringComparison.OrdinalIgnoreCase)) return X86.X86ArmFuzzCli.RunNet(args);   // T1-tests: the standard test net (quick | full)
        if (args.Length > 0 && args[0].Equals("--x64memtest", StringComparison.OrdinalIgnoreCase)) return NesEmulator.X86.I386.X64MemSelfTest(args[1..]);   // NETGAP: lane MEM's directed tests in this exe (the net's memtest legs; tools/x64memtest runs the same). Needs X86_BACKEND=x64 X86_X64COUNT=1 X86_JITSYNC=1 X86_JITHOT=16; exit code = failed tests
        if (args.Length > 0 && args[0].Equals("--x86link", StringComparison.OrdinalIgnoreCase)) return X86.X86LinkCli.Run(args);   // W3-S4-link
        if (args.Length > 0 && args[0].Equals("--x86tier", StringComparison.OrdinalIgnoreCase)) return X86.X86TierCli.Run(args);   // COLDI3 (directed tests of X86_TIER)
        if (args.Length > 0 && args[0].Equals("--x86p6", StringComparison.OrdinalIgnoreCase)) return X86.X86P6Cli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86strict", StringComparison.OrdinalIgnoreCase)) return X86.X86StrictCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86sse", StringComparison.OrdinalIgnoreCase)) return X86.X86SseCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86dev", StringComparison.OrdinalIgnoreCase)) return X86.X86DevCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86bench", StringComparison.OrdinalIgnoreCase)) return X86.X86BenchCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86speed", StringComparison.OrdinalIgnoreCase)) return X86.X86SpeedCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--n64session", StringComparison.OrdinalIgnoreCase)) return N64.N64SessionCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86session", StringComparison.OrdinalIgnoreCase)) return X86.X86SessionCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86bugring", StringComparison.OrdinalIgnoreCase)) return X86.X86BugRingCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86bugrt", StringComparison.OrdinalIgnoreCase)) return Bugs.PcBugRoundTrip.Run(args);
        if (args.Length > 0 && args[0].Equals("--bugringmem", StringComparison.OrdinalIgnoreCase)) return Bugs.BugRingMemCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86opl", StringComparison.OrdinalIgnoreCase)) return X86.X86OplCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86engines", StringComparison.OrdinalIgnoreCase)) return X86.X86EnginesCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86cards", StringComparison.OrdinalIgnoreCase)) return X86.X86CardsCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86fdc", StringComparison.OrdinalIgnoreCase)) return X86.X86FdcCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86video", StringComparison.OrdinalIgnoreCase)) return X86.X86VideoCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86pictest", StringComparison.OrdinalIgnoreCase)) return X86.X86PicTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86picsame", StringComparison.OrdinalIgnoreCase)) return X86.X86PicSameCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86disk", StringComparison.OrdinalIgnoreCase)) return X86.X86BootCli.Disk(args);
        if (args.Length > 0 && args[0].Equals("--x86boot", StringComparison.OrdinalIgnoreCase)) return X86.X86BootCli.Boot(args);
        if (args.Length > 1 && args[0].Equals("--mp4check", StringComparison.OrdinalIgnoreCase))   // --mp4check FILE [--grab S,S,..] [--grabprefix P] [--wavout W]: read an MP4 back (frames, timing, audio, PNG grabs)
        {
            string? A(string n) { int i = Array.IndexOf(args, n); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
            var g = (A("--grab") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => double.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            Console.WriteLine(Movies.Mp4Writer.Check(args[1], g, A("--grabprefix") ?? System.IO.Path.ChangeExtension(args[1], null), A("--wavout"))); return 0;
        }
        if (args.Length > 0 && args[0].Equals("--x86nettest", StringComparison.OrdinalIgnoreCase)) return X86.X86NetTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86sst", StringComparison.OrdinalIgnoreCase)) return X86.X86SstCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86t386", StringComparison.OrdinalIgnoreCase)) return X86.X86T386Cli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86ide", StringComparison.OrdinalIgnoreCase)) return X86.X86IdeCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86voodoo", StringComparison.OrdinalIgnoreCase)) return X86.X86VoodooCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--n98seat", StringComparison.OrdinalIgnoreCase)) return X86.N98SeatCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--bigdisktest", StringComparison.OrdinalIgnoreCase)) return X86.BigDiskTest.Run(args);   // the > 2 GB disk round trip
        if (args.Length > 0 && args[0].Equals("--diskhashtest", StringComparison.OrdinalIgnoreCase)) return X86.DiskHashTest.Run(args);   // the cached identities of a big disk image
        if (args.Length > 1 && args[0].Equals("--n98prebuild", StringComparison.OrdinalIgnoreCase))   // --n98prebuild PKG...: the app's background warm-state build, headless
        { foreach (var p in args[1..]) Console.WriteLine($"n98prebuild: {p}: {(NesEmulator.X86.N98WarmPrebuild.BuildOne(p) ? "warm state made" : "nothing to do")}"); return 0; }
        if (args.Length > 0 && args[0].Equals("--n98install", StringComparison.OrdinalIgnoreCase)) return X86.N98InstallCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86lan", StringComparison.OrdinalIgnoreCase)) return X86.X86LanCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--x86pci", StringComparison.OrdinalIgnoreCase)) return X86.X86PciCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--m68ktest", StringComparison.OrdinalIgnoreCase)) return Sega.M68kTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--md-run", StringComparison.OrdinalIgnoreCase)) return Sega.MdRunCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--md-sweep", StringComparison.OrdinalIgnoreCase)) return Sega.MdSweepCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--md-oracle", StringComparison.OrdinalIgnoreCase)) return Sega.MdOracleCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--md-cart-test", StringComparison.OrdinalIgnoreCase)) return Sega.MdCartTest.Run(args);
        if (args.Length > 0 && args[0].Equals("--md-state-test", StringComparison.OrdinalIgnoreCase)) return Sega.MdStateTest.Run(args);
        if (args.Length > 0 && args[0].Equals("--snes-state-test", StringComparison.OrdinalIgnoreCase)) return SnesStateTest.Run(args);
        if (args.Length > 0 && args[0].Equals("--snes-timing-test", StringComparison.OrdinalIgnoreCase)) return SnesTimingTest.Run(args);
        if (args.Length > 0 && args[0].Equals("--state-audit", StringComparison.OrdinalIgnoreCase)) return StateAuditCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--alloc-probe", StringComparison.OrdinalIgnoreCase)) return AllocProbeCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--md-save-test", StringComparison.OrdinalIgnoreCase)) return Sega.MdSaveTest.Run(args);
        if (args.Length > 0 && args[0].Equals("--md-restart-test", StringComparison.OrdinalIgnoreCase)) return Sega.MdRestartTest.Run(args);
        if (args.Length > 0 && args[0].Equals("--nes-save-test", StringComparison.OrdinalIgnoreCase)) return NesSaveTest.Run(args);
        if (args.Length > 0 && args[0].Equals("--md-render", StringComparison.OrdinalIgnoreCase)) return Sega.MdRenderCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--img-diff", StringComparison.OrdinalIgnoreCase)) return Sega.ImgDiffCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--md-find", StringComparison.OrdinalIgnoreCase)) return Sega.MdFindCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--md-scenes", StringComparison.OrdinalIgnoreCase)) return Sega.MdSceneCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--md-census", StringComparison.OrdinalIgnoreCase)) return Sega.MdCensusCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--md-pic-test", StringComparison.OrdinalIgnoreCase)) return Sega.MdPictureTest.Run(args);
        if (args.Length > 0 && args[0].Equals("--md-golden", StringComparison.OrdinalIgnoreCase)) return Sega.MdGoldenCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--sega-bench", StringComparison.OrdinalIgnoreCase)) return Sega.SegaBenchCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--md-test", StringComparison.OrdinalIgnoreCase)) return Sega.MdBoardTest.Run(args);
        if (args.Length > 0 && args[0].Equals("--sega-contracts-test", StringComparison.OrdinalIgnoreCase)) return Sega.SegaContractsTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--sega-oracle-test", StringComparison.OrdinalIgnoreCase)) return Sega.SegaOracleTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--sega-bridge-test", StringComparison.OrdinalIgnoreCase)) return Sega.SegaBridgeTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--picture-bridge", StringComparison.OrdinalIgnoreCase)) return Sega.PictureBridgeCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--picture-bridge-test", StringComparison.OrdinalIgnoreCase)) return Sega.PictureBridgeTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--bridge-sweep", StringComparison.OrdinalIgnoreCase)) return Sega.BridgeSweepCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--bridge-sweep-one", StringComparison.OrdinalIgnoreCase)) return Sega.BridgeSweepCli.RunOne(args);
        if (args.Length > 0 && args[0].Equals("--cpu-wall-test", StringComparison.OrdinalIgnoreCase)) return Sega.CpuWallTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--session-test", StringComparison.OrdinalIgnoreCase)) return Sega.SessionTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--debug-test", StringComparison.OrdinalIgnoreCase)) return Debug.DebugTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--debug", StringComparison.OrdinalIgnoreCase)) return Debug.DebugRunCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--movie", StringComparison.OrdinalIgnoreCase)) return Movies.MovieCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--tas", StringComparison.OrdinalIgnoreCase)) return Tas.TasCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--movie-test", StringComparison.OrdinalIgnoreCase)) return Movies.MovieTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--determinism-test", StringComparison.OrdinalIgnoreCase)) return Movies.DeterminismTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--bug", StringComparison.OrdinalIgnoreCase)) return Bugs.BugCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--bug-test", StringComparison.OrdinalIgnoreCase)) return Bugs.BugTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--timeflow", StringComparison.OrdinalIgnoreCase)) return Timeflow.TimeflowCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--timeflow-test", StringComparison.OrdinalIgnoreCase)) return Timeflow.TimeflowTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--checks", StringComparison.OrdinalIgnoreCase)) return Debug.CheckRunCli.Run(args, profileOnly: false);
        if (args.Length > 0 && args[0].Equals("--profile", StringComparison.OrdinalIgnoreCase)) return Debug.CheckRunCli.Run(args, profileOnly: true);
        if (args.Length > 0 && args[0].Equals("--check-test", StringComparison.OrdinalIgnoreCase)) return Debug.CheckTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--port-test", StringComparison.OrdinalIgnoreCase)) return Debug.PortTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--port", StringComparison.OrdinalIgnoreCase)) return Debug.PortRunCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--wms-pack", StringComparison.OrdinalIgnoreCase)) return WideMessCli.Pack(args);
        if (args.Length > 0 && args[0].Equals("--wms-test", StringComparison.OrdinalIgnoreCase)) return WideMessCli.Test(args);
        if (args.Length > 0 && args[0].Equals("--wms-shot", StringComparison.OrdinalIgnoreCase)) return WideMessCli.Shot(args);
        if (args.Length > 0 && args[0].Equals("--wms-sheet", StringComparison.OrdinalIgnoreCase)) return WideMessCli.Sheet(args);
        if (args.Length > 0 && args[0].Equals("--wms-enhance-sheet", StringComparison.OrdinalIgnoreCase)) return WideMessCli.EnhanceSheet(args);
        if (args.Length > 0 && args[0].Equals("--wms-enhance-film", StringComparison.OrdinalIgnoreCase)) return WideMessCli.EnhanceFilm(args);
        if (args.Length > 0 && args[0].Equals("--wms-enhance-test", StringComparison.OrdinalIgnoreCase)) return WideMessCli.EnhanceTest(args);
        if (args.Length > 0 && args[0].Equals("--wms-testcart", StringComparison.OrdinalIgnoreCase)) return WideMessCli.TestCartTest(args);
        if (args.Length > 0 && args[0].Equals("--wms-testcart-shots", StringComparison.OrdinalIgnoreCase)) return WideMessCli.TestCartShots(args);
        if (args.Length > 0 && args[0].Equals("--wms-fast-probe", StringComparison.OrdinalIgnoreCase)) return WideMessCli.FastProbe(args);
        if (args.Length > 0 && args[0].Equals("--wms-side-truth", StringComparison.OrdinalIgnoreCase)) return WideMessCli.SideTruth(args);
        if (args.Length > 0 && args[0].Equals("--wms-level-probe", StringComparison.OrdinalIgnoreCase)) return WideMessCli.LevelProbe(args);
        if (args.Length > 0 && args[0].Equals("--wms-run", StringComparison.OrdinalIgnoreCase)) return WideMessCli.RunGame(args);
        if (args.Length > 0 && args[0].Equals("--swap-matrix-test", StringComparison.OrdinalIgnoreCase)) return Sega.SwapMatrixTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--md-bridge-scenes", StringComparison.OrdinalIgnoreCase)) return Sega.MdBridgeScenesCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--md-patches", StringComparison.OrdinalIgnoreCase)) return Sega.MdPatchCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--sega-stems-test", StringComparison.OrdinalIgnoreCase)) return Sega.SegaStemsTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--ym-oracle-test", StringComparison.OrdinalIgnoreCase)) return Sega.YmOracleTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--ym-render", StringComparison.OrdinalIgnoreCase)) return Sega.YmRenderCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--sms-render", StringComparison.OrdinalIgnoreCase)) return Sega.SmsRenderCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--apu-fuzz", StringComparison.OrdinalIgnoreCase)) return Sega.ForeignApuFuzzCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--apu-channels", StringComparison.OrdinalIgnoreCase)) return Sega.ApuChannelsCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--extract-instrument", StringComparison.OrdinalIgnoreCase)) return ExtractInstrumentCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--apu-sweep", StringComparison.OrdinalIgnoreCase)) return Sega.ApuSweepCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--md-sound-bench", StringComparison.OrdinalIgnoreCase)) return Sega.MdSoundBenchCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--sms-run", StringComparison.OrdinalIgnoreCase)) return Sega.SmsRunCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--smstest", StringComparison.OrdinalIgnoreCase)) return Sega.SmsTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--sms-sweep", StringComparison.OrdinalIgnoreCase)) return Sega.SmsSweepCli.Run(args);
        if (args.Length > 0 && (args[0].Equals("--fm-oracle-test", StringComparison.OrdinalIgnoreCase) || args[0].Equals("--fm-dump", StringComparison.OrdinalIgnoreCase))) return Sega.FmOracleTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--brokendev", StringComparison.OrdinalIgnoreCase)) return BrokenDevCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--corrupt-test", StringComparison.OrdinalIgnoreCase)) return Corruption.CorruptCli.Test(args);
        if (args.Length > 0 && args[0].Equals("--corrupt-apply", StringComparison.OrdinalIgnoreCase)) return Corruption.CorruptCli.Apply(args);
        if (args.Length > 0 && args[0].Equals("--runaway-lab", StringComparison.OrdinalIgnoreCase)) return Corruption.RunawayLab.Run(args);
        if (args.Length > 0 && args[0].Equals("--runaway-test", StringComparison.OrdinalIgnoreCase)) return Corruption.RunawayChecks.Run(args);
        if (args.Length > 0 && args[0].Equals("--input-test", StringComparison.OrdinalIgnoreCase))
#if WORKSHOP_CLI
            { Console.Error.WriteLine("This mode opens a window; it is not available in the Linux CLI build (Workshop/Cli)."); return 2; }
#else
            return InputTestCli.Run(args);
#endif

        if (args.Length > 0 && args[0].Equals("--console-catalog", StringComparison.OrdinalIgnoreCase)) return ConsoleRunCli.Catalog(args);
        if (args.Length > 0 && args[0].Equals("--console-run", StringComparison.OrdinalIgnoreCase)) return ConsoleRunCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--enhanced-shots", StringComparison.OrdinalIgnoreCase)) return EnhancedCores.EnhancedShotsCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--enhanced-test", StringComparison.OrdinalIgnoreCase)) return EnhancedCores.EnhancedCoresTestCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--wms-guest-sheet", StringComparison.OrdinalIgnoreCase)) return EnhancedCores.WideMessGuestSheet.Run(args);
        if (args.Length > 0 && args[0].Equals("--nested-cert", StringComparison.OrdinalIgnoreCase)) return NestedCertCli.Run(args);
        if (args.Length > 0 && args[0].Equals("--snesrun", StringComparison.OrdinalIgnoreCase))
        {
            return SnesRunCli.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--dsp1-lab", StringComparison.OrdinalIgnoreCase))
        {
            return Dsp1LabCli.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--snesbench", StringComparison.OrdinalIgnoreCase))
        {
            return SnesBenchCli.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--snes", StringComparison.OrdinalIgnoreCase))
        {
#if WORKSHOP_CLI
            { Console.Error.WriteLine("This mode opens a window; it is not available in the Linux CLI build (Workshop/Cli)."); return 2; }
#else
            return SnesPlayerForm.Run(args);
#endif
        }
        if (args.Length > 0 && args[0].Equals("--trace", StringComparison.OrdinalIgnoreCase))
        {
            return TraceCli.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--apu-audio", StringComparison.OrdinalIgnoreCase))
        {
            return ApuAudioCli.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--corrupt", StringComparison.OrdinalIgnoreCase))
        {
            return VrunCorruptCli.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--irqtrace", StringComparison.OrdinalIgnoreCase))
        {
            return IrqTraceCli.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--compare-dumps", StringComparison.OrdinalIgnoreCase))
        {
            return DumpCompareCli.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--index-tas-library", StringComparison.OrdinalIgnoreCase))
        {
            return IndexTasLibraryCli.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--tas-baseline-batch", StringComparison.OrdinalIgnoreCase))
        {
            return TasBaselineBatchCli.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--gbtest", StringComparison.OrdinalIgnoreCase))
        {
            return Gb.GbTestCli.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--gbrun", StringComparison.OrdinalIgnoreCase))
        {
            return Gb.GbRunCli.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--gbsweep", StringComparison.OrdinalIgnoreCase))
        {
            return Gb.GbSweepCli.Run(args);
        }
        if (args.Length > 0 && args[0].Equals("--gb", StringComparison.OrdinalIgnoreCase))
        {
#if WORKSHOP_CLI
            { Console.Error.WriteLine("This mode opens a window; it is not available in the Linux CLI build (Workshop/Cli)."); return 2; }
#else
            return Gb.GbPlayerForm.Run(args);
#endif
        }

#if WORKSHOP_CLI
        Console.Error.WriteLine("No mode given. The Linux CLI build (Workshop/Cli) has no window; pass a --mode (see Workshop/README.md).");
        return 2;
#else
        ApplicationConfiguration.Initialize();

        // A debug tool that silently vanishes on a crash defeats its own purpose - show the
        // exception instead of letting WinForms' default handler just close the window.
        Application.ThreadException += (_, e) =>
            MessageBox.Show(e.Exception.ToString(), "Workshop crashed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            MessageBox.Show(e.ExceptionObject?.ToString() ?? "(no details)", "Workshop crashed", MessageBoxButtons.OK, MessageBoxIcon.Error);

        Application.Run(new WorkshopForm());
        return 0;
#endif
    }
}
