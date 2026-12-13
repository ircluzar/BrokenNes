using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BrokenNes.Windows
{
    /// <summary>
    /// Configuration model for the BrokenNes emulator
    /// </summary>
    public class EmulatorConfig
    {
        /// <summary>
        /// List of recently opened ROM file paths
        /// </summary>
        [JsonPropertyName("recentRoms")]
        public List<string> RecentRoms { get; set; } = new List<string>();
        
        /// <summary>
        /// Maximum number of recent ROMs to track
        /// </summary>
        [JsonPropertyName("maxRecentRoms")]
        public int MaxRecentRoms { get; set; } = 10;
        
        /// <summary>
        /// Whether to use DirectX rendering
        /// </summary>
        [JsonPropertyName("useDirectX")]
        public bool UseDirectX { get; set; } = true;
        
        /// <summary>
        /// Whether shaders are enabled
        /// </summary>
        [JsonPropertyName("shadersEnabled")]
        public bool ShadersEnabled { get; set; } = true;
        
        /// <summary>
        /// Last selected shader
        /// </summary>
        [JsonPropertyName("currentShader")]
        public string? CurrentShader { get; set; } = "PX";
        
        /// <summary>
        /// Shader strength multiplier
        /// </summary>
        [JsonPropertyName("shaderStrength")]
        public float ShaderStrength { get; set; } = 1.0f;
        
        /// <summary>
        /// Selected CPU core (defaults to FIX, the accuracy-certified family)
        /// </summary>
        [JsonPropertyName("selectedCpuCore")]
        public string SelectedCpuCore { get; set; } = "FIX";
        
        /// <summary>
        /// Selected PPU core (defaults to FIX, the accuracy-certified family)
        /// </summary>
        [JsonPropertyName("selectedPpuCore")]
        public string SelectedPpuCore { get; set; } = "FIX";
        
        /// <summary>
        /// Selected APU core (defaults to FIX, the accuracy-certified family)
        /// </summary>
        [JsonPropertyName("selectedApuCore")]
        public string SelectedApuCore { get; set; } = "FIX";
        
        // Image configuration
        /// <summary>
        /// Force pixel perfect rendering
        /// </summary>
        [JsonPropertyName("forcePixelPerfect")]
        public bool ForcePixelPerfect { get; set; } = false;
        
        /// <summary>
        /// Force native aspect ratio
        /// </summary>
        [JsonPropertyName("forceNativeAspectRatio")]
        public bool ForceNativeAspectRatio { get; set; } = false;
        
        /// <summary>
        /// Use nearest neighbor scaling
        /// </summary>
        [JsonPropertyName("scalingNearestNeighbor")]
        public bool ScalingNearestNeighbor { get; set; } = true;
        
        /// <summary>
        /// Window zoom level (1, 2, or 4)
        /// </summary>
        [JsonPropertyName("windowZoom")]
        public int WindowZoom { get; set; } = 2;
        
        // Sound configuration
        /// <summary>
        /// Enabled sound channels (bitflags: 0=Square1, 1=Square2, 2=Triangle, 3=Noise, 4=DMC)
        /// </summary>
        [JsonPropertyName("enabledChannels")]
        public int EnabledChannels { get; set; } = 0x1F; // All channels enabled by default
        
        /// <summary>
        /// Sound quality/sample rate (22050, 44100, 48000)
        /// </summary>
        [JsonPropertyName("soundQuality")]
        public int SoundQuality { get; set; } = 44100;
        
        /// <summary>
        /// Sound buffer size in samples (affects latency)
        /// </summary>
        [JsonPropertyName("soundBuffer")]
        public int SoundBuffer { get; set; } = 2048;

        /// <summary>
        /// Emulation output volume in percent (0-100), from the menu bar's volume button
        /// </summary>
        [JsonPropertyName("emulationVolume")]
        public int EmulationVolume { get; set; } = 100;

        /// <summary>
        /// Emulation output muted (keeps <see cref="EmulationVolume"/> for when it is unmuted)
        /// </summary>
        [JsonPropertyName("emulationMuted")]
        public bool EmulationMuted { get; set; }

        /// <summary>
        /// "Remove high-pitched": the cross-console sound bridges mute notes above <see cref="HighPitchCeilingNote"/>
        /// </summary>
        [JsonPropertyName("removeHighPitched")]
        public bool RemoveHighPitched { get; set; }

        /// <summary>
        /// Highest note that still plays when <see cref="RemoveHighPitched"/> is on, as a MIDI note number (108 = C8, 4186 Hz)
        /// </summary>
        [JsonPropertyName("highPitchCeilingNote")]
        public int HighPitchCeilingNote { get; set; } = 108;

        /// <summary>
        /// The FM patch the Genesis sound chips (the NES APU core "MD") play the NES pulses with: an index into the built-in bank (0 is a synth brass, the last is the PSG square).
        /// </summary>
        [JsonPropertyName("genesisFmPatch")]
        public int GenesisFmPatch { get; set; } = 0;

        /// <summary>
        /// The YM2413 instrument the Master System FM chip (the NES APU core "SMSFM") plays the NES pulses with: an index into the instrument bank (0 to 14 the chip's own, 15 to 20 designed here, the last the PSG square).
        /// </summary>
        [JsonPropertyName("smsFmPatch")]
        public int SmsFmPatch { get; set; } = 0;

        /// <summary>
        /// Sega machine settings (Console menu): the video standard ("auto", "ntsc", "pal"), the Genesis board ("auto", "1", "2", "3") and the Master System board ("auto", "markiii", "sms1", "sms2"). Auto reads them from the game.
        /// </summary>
        /// <summary>
        /// The Glitch Harvester / RTC's NES memory domains: false (the default, what the corruptor has always done) sizes PRG ROM, PRG RAM and CHR by probing them for non-zero bytes, which on most cartridges gives a size far
        /// smaller than the memory (a blast then lands in the first few hundred bytes); true uses each memory's real size. Console games always use real sizes. A stockpile entry records which model its writes were drawn from.
        /// </summary>
        [JsonPropertyName("corruptionTrueDomainSizes")]
        public bool CorruptionTrueDomainSizes { get; set; } = false;

        [JsonPropertyName("segaRegion")]
        public string SegaRegion { get; set; } = "auto";

        [JsonPropertyName("genesisModel")]
        public string GenesisModel { get; set; } = "auto";

        [JsonPropertyName("masterSystemModel")]
        public string MasterSystemModel { get; set; } = "auto";
        /// <summary>The x86 PC's machine preset (NesEmulator.X86.PcMachinePreset key): "classic" is the console as it always was.</summary>
        public string PcMachine { get; set; } = "classic";
        /// <summary>The x86 CPU clock in Hz picked in Console > x86 machine > CPU clock (8088 / 8086 / 286 machines; 0 = the preset's own clock).
        /// Cleared when the machine preset changes.</summary>
        public long PcCpuClockHz { get; set; }

        /// <summary>
        /// The Game Boy look: green (original DMG), grey, pocket, or color (Game Boy pictures run as a GBC)
        /// </summary>
        [JsonPropertyName("gbLook")]
        public string GbLook { get; set; } = "green";

        /// <summary>
        /// Cross-console pictures to / from the Game Boy: background lightness inverted
        /// </summary>
        [JsonPropertyName("gbInvertBackground")]
        public bool GbInvertBackground { get; set; }

        /// <summary>
        /// Cross-console pictures to / from the Game Boy: sprite lightness inverted
        /// </summary>
        [JsonPropertyName("gbInvertSprites")]
        public bool GbInvertSprites { get; set; }
        
        /// <summary>
        /// Run emulation as fast as possible (no speed limit)
        /// </summary>
        [JsonPropertyName("noSpeedLimit")]
        public bool NoSpeedLimit { get; set; } = false;
        
        /// <summary>
        /// Emulate NTSC's true frame length (89341.5 PPU dots = 29780.5 CPU cycles) instead of the
        /// exact-60fps simplification (29829.55). The ~49-cycle-per-frame surplus is invisible in
        /// ordinary play but it hands a frame-budget-critical game cycles real hardware would not,
        /// which can mask the very overruns such a game is written to avoid. Off by default because
        /// AccuracyCoin, the benchmarks and the existing savestate tooling are all tuned against the
        /// exact-60 baseline - see Bus.SpeedConfig.NtscAccurateFrameRate for the full reasoning.
        /// </summary>
        [JsonPropertyName("ntscAccurateFrameRate")]
        public bool NtscAccurateFrameRate { get; set; } = false;

        /// <summary>
        /// Display FPS counter on screen
        /// </summary>
        [JsonPropertyName("showFps")]
        public bool ShowFps { get; set; } = false;
        
        /// <summary>
        /// Enable V-Sync (DirectX only)
        /// </summary>
        [JsonPropertyName("enableVSync")]
        public bool EnableVSync { get; set; } = false;
        
        /// <summary>
        /// Enable performance profiling/telemetry
        /// </summary>
        [JsonPropertyName("profilingEnabled")]
        public bool ProfilingEnabled { get; set; } = false;
        
        /// <summary>
        /// Auto-scramble cores for testing (randomly swaps one core every 420ms)
        /// </summary>
        [JsonPropertyName("autoScrambleCores")]
        public bool AutoScrambleCores { get; set; } = false;
        
        /// <summary>
        /// Crash behavior when the emulator encounters an error (RedScreen, IgnoreErrors, ImagineFix)
        /// </summary>
        [JsonPropertyName("crashBehavior")]
        public string CrashBehavior { get; set; } = "IgnoreErrors";
        
        /// <summary>
        /// Show the Windows console window
        /// </summary>
        [JsonPropertyName("showConsole")]
        public bool ShowConsole { get; set; } = false;
        
        /// <summary>
        /// Boot directly to emulator mode instead of loading the Home webmodule (the BrokenNes 1 campaign hub).
        /// BrokenNes 2: the emulator is the default; the Deck Builder campaign is reached from the Legacy menu.
        /// </summary>
        [JsonPropertyName("bootToEmulator")]
        public bool BootToEmulator { get; set; } = true;

        /// <summary>BrokenNes 2: the console the emulator runs ("nes", "snes", "gb", "gbc").</summary>
        [JsonPropertyName("selectedConsole")]
        public string SelectedConsole { get; set; } = "nes";

        /// <summary>BrokenNes 2: the CPU/PPU/APU picked for each non-NES console (the NES keeps SelectedCpuCore etc.).</summary>
        [JsonPropertyName("consoleCores")]
        public Dictionary<string, ConsoleCoreSelection> ConsoleCores { get; set; } = new();

        /// <summary>The core menus' "Recent" section: the last cores picked from a core menu, newest first, per console and slot (key "nes|Apu").</summary>
        [JsonPropertyName("coreRecents")]
        public Dictionary<string, List<string>> CoreRecents { get; set; } = new();

        /// <summary>The core menus' "Starred" section: the cores starred from a core menu, per console and slot (key "nes|Apu").</summary>
        [JsonPropertyName("coreStars")]
        public Dictionary<string, List<string>> CoreStars { get; set; } = new();

        /// <summary>WideMess milestone 6: the enhancements chosen for each SNES game on the WideMess console, by the game's image SHA-1 (docs/projects/widemess-spec.md 6.3). Applied when the game starts again.</summary>
        [JsonPropertyName("wideMessEnhancements")]
        public Dictionary<string, WideMessEnhanceChoice> WideMessEnhancements { get; set; } = new();

        /// <summary>Set once the BrokenNes 1 -> 2 settings migration has run (emulator-first boot).</summary>
        [JsonPropertyName("brokenNes2Migrated")]
        public bool BrokenNes2Migrated { get; set; } = true;

        /// <summary>BrokenDev, the developer-only devkit module (BrokenDev/ in the repository): off by default. The environment variable BROKENNES_DEV=1
        /// switches it on as well; <c>BrokenNes.Dev.BrokenDevGate</c> is the one place that decides. When off, the app shows nothing of it.</summary>
        [JsonPropertyName("brokenDevEnabled")]
        public bool BrokenDevEnabled { get; set; } = false;

        /// <summary>
        /// Show the Webmodules menu in the menu bar
        /// </summary>
        [JsonPropertyName("showWebmodulesMenu")]
        public bool ShowWebmodulesMenu { get; set; } = false;

        /// <summary>
        /// Show locked menu entries instead of hiding them
        /// </summary>
        [JsonPropertyName("showLockedItems")]
        public bool ShowLockedItems { get; set; } = false;

        /// <summary>
        /// Continue accepting keyboard input when emulator window is not focused
        /// </summary>
        [JsonPropertyName("acceptBackgroundInput")]
        public bool AcceptBackgroundInput { get; set; } = false;

        /// <summary>
        /// Allow webmodules to trigger quick savestate shortcuts for debugging
        /// </summary>
        [JsonPropertyName("enableWebmoduleSavestateDebugShortcuts")]
        public bool EnableWebmoduleSavestateDebugShortcuts { get; set; } = false;

        /// <summary>
        /// Lets the HTTP API control the debugger (attach, breakpoints, pause, step, run to, write registers, trace files). Off by default:
        /// the debugger's state is always readable (GET /api/debug/...), controlling it is opted into (BrokenDev's live MCP sessions ask
        /// the user first; tests use a scratch config with this on).
        /// </summary>
        [JsonPropertyName("enableDebuggerControl")]
        public bool EnableDebuggerControl { get; set; } = false;

        /// <summary>
        /// Keep the last 30 s of the running game for the bug capture (F9, Emulator > Capture Bug; BrokenDev D6). On by default (the plan: the
        /// app always keeps them); off, nothing is recorded and the frame loop is as it was.
        /// </summary>
        [JsonPropertyName("bugCaptureEnabled")]
        public bool BugCaptureEnabled { get; set; } = true;

        /// <summary>
        /// Listen to the BrokenDev debug port (D7: a homebrew dev build's prints, asserts, markers and timers; Emulator > Debug Port). Off by
        /// default: off, nothing is attached and the machine is exactly as without it.
        /// </summary>
        [JsonPropertyName("debugPortEnabled")]
        public bool DebugPortEnabled { get; set; } = false;

        /// <summary>With the debug port on, a failed assert pauses the game (the message and the place in the title bar and the log).</summary>
        /// <summary>
        /// Share the read-only debug pages on the LAN from the start (BrokenDev D8; Emulator > Debug Windows > Share Read-Only Pages on the LAN). Off by
        /// default. The menu switches the share for this run only and never writes this; the token is new every time and never saved.
        /// </summary>
        [JsonPropertyName("debugPagesLan")]
        public bool DebugPagesLan { get; set; } = false;

        [JsonPropertyName("debugPortPauseOnAssert")]
        public bool DebugPortPauseOnAssert { get; set; } = true;
        
        // Controller configuration - NEW SYSTEM
        /// <summary>
        /// Player controller configurations (supports multiple players with keyboard and XInput)
        /// </summary>
        [JsonPropertyName("playerControllers")]
        public List<PlayerControllerConfig> PlayerControllers { get; set; } = new List<PlayerControllerConfig>
        {
            PlayerControllerConfig.CreateDefaultPlayer1()
        };

        // Controller configuration - LEGACY (kept for backwards compatibility)
        /// <summary>
        /// Player 1 Controller key bindings (LEGACY - use PlayerControllers instead)
        /// </summary>
        [JsonPropertyName("p1KeyA")]
        public string P1KeyA { get; set; } = "X";
        
        [JsonPropertyName("p1KeyB")]
        public string P1KeyB { get; set; } = "Z";
        
        [JsonPropertyName("p1KeySelect")]
        public string P1KeySelect { get; set; } = "Space";
        
        [JsonPropertyName("p1KeyStart")]
        public string P1KeyStart { get; set; } = "Return";
        
        [JsonPropertyName("p1KeyUp")]
        public string P1KeyUp { get; set; } = "Up";
        
        [JsonPropertyName("p1KeyDown")]
        public string P1KeyDown { get; set; } = "Down";
        
        [JsonPropertyName("p1KeyLeft")]
        public string P1KeyLeft { get; set; } = "Left";
        
        [JsonPropertyName("p1KeyRight")]
        public string P1KeyRight { get; set; } = "Right";

        /// <summary>
        /// Get or create player controller config for a specific player number
        /// </summary>
        public PlayerControllerConfig GetPlayerController(int playerNumber)
        {
            var controller = PlayerControllers.FirstOrDefault(p => p.PlayerNumber == playerNumber);
            if (controller == null)
            {
                controller = playerNumber == 1 
                    ? PlayerControllerConfig.CreateDefaultPlayer1() 
                    : PlayerControllerConfig.CreateDefaultGamepad(playerNumber);
                controller.PlayerNumber = playerNumber;
                PlayerControllers.Add(controller);
            }
            return controller;
        }

        /// <summary>
        /// Migrate legacy keyboard bindings to new system
        /// </summary>
        public void MigrateLegacyBindings()
        {
            if (PlayerControllers.Count == 0 || PlayerControllers[0].PlayerNumber != 1)
            {
                var p1 = GetPlayerController(1);
                p1.A = ButtonBinding.FromKey(P1KeyA);
                p1.B = ButtonBinding.FromKey(P1KeyB);
                p1.Select = ButtonBinding.FromKey(P1KeySelect);
                p1.Start = ButtonBinding.FromKey(P1KeyStart);
                p1.Up = ButtonBinding.FromKey(P1KeyUp);
                p1.Down = ButtonBinding.FromKey(P1KeyDown);
                p1.Left = ButtonBinding.FromKey(P1KeyLeft);
                p1.Right = ButtonBinding.FromKey(P1KeyRight);
            }
        }

        /// <summary>True once the one-time Z/X -> X/Z default migration has run for this config (see Load).</summary>
        [JsonPropertyName("p1BindingDefaultsNormalized")]
        public bool P1BindingDefaultsNormalized { get; set; }

        public bool NormalizePlayer1DefaultKeyboardBindings()
        {
            var changed = false;

            if (HasLegacyDefaultKeyboardBindings())
            {
                P1KeyA = "X";
                P1KeyB = "Z";
                changed = true;
            }

            var player1 = PlayerControllers.FirstOrDefault(p => p.PlayerNumber == 1);
            if (player1 != null && HasOldDefaultPlayer1Bindings(player1))
            {
                player1.A = ButtonBinding.FromKey("X");
                player1.B = ButtonBinding.FromKey("Z");
                changed = true;
            }

            return changed;
        }

        private bool HasLegacyDefaultKeyboardBindings()
        {
            return string.Equals(P1KeyA, "Z", StringComparison.OrdinalIgnoreCase)
                && string.Equals(P1KeyB, "X", StringComparison.OrdinalIgnoreCase)
                && string.Equals(P1KeySelect, "Space", StringComparison.OrdinalIgnoreCase)
                && string.Equals(P1KeyStart, "Return", StringComparison.OrdinalIgnoreCase)
                && string.Equals(P1KeyUp, "Up", StringComparison.OrdinalIgnoreCase)
                && string.Equals(P1KeyDown, "Down", StringComparison.OrdinalIgnoreCase)
                && string.Equals(P1KeyLeft, "Left", StringComparison.OrdinalIgnoreCase)
                && string.Equals(P1KeyRight, "Right", StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasOldDefaultPlayer1Bindings(PlayerControllerConfig player)
        {
            return player.DeviceType == InputDeviceType.Keyboard
                && HasKeyboardBinding(player.A, "Z")
                && HasKeyboardBinding(player.B, "X")
                && HasKeyboardBinding(player.Select, "Space")
                && HasKeyboardBinding(player.Start, "Return")
                && HasKeyboardBinding(player.Up, "Up")
                && HasKeyboardBinding(player.Down, "Down")
                && HasKeyboardBinding(player.Left, "Left")
                && HasKeyboardBinding(player.Right, "Right")
                && HasKeyboardBinding(player.X, "A")
                && HasKeyboardBinding(player.Y, "S");
        }

        private static bool HasKeyboardBinding(ButtonBinding? binding, string expectedKey)
        {
            return binding?.GamepadButton == null
                && string.Equals(binding?.Key, expectedKey, StringComparison.OrdinalIgnoreCase);
        }
        
        // Background configuration
        /// <summary>
        /// Selected background renderer (Wave, Bubble, Gradient, None)
        /// </summary>
        [JsonPropertyName("selectedBackground")]
        public string SelectedBackground { get; set; } = "Random";
        
        /// <summary>
        /// Render scanlines on the background for a more authentic look
        /// </summary>
        [JsonPropertyName("renderScanlines")]
        public bool RenderScanlines { get; set; } = true;
        
        /// <summary>
        /// Render a shadow/glow behind the emulator viewport
        /// </summary>
        [JsonPropertyName("renderViewportShadow")]
        public bool RenderViewportShadow { get; set; } = true;
        
        /// <summary>
        /// Selected null provider (TV Static, Rainbow Plasma, etc) - used when test ROM is loaded
        /// </summary>
        [JsonPropertyName("selectedNullProvider")]
        public string SelectedNullProvider { get; set; } = "Random";

        /// <summary>2026-12-12: the old defaults (Static null provider, Gradient background) were moved to Random once.</summary>
        [JsonPropertyName("idleRandomMigrated")]
        public bool IdleRandomMigrated { get; set; }
        
        /// <summary>
        /// Hide the menu bar when in full screen mode
        /// </summary>
        [JsonPropertyName("hideMenuBarInFullscreen")]
        public bool HideMenuBarInFullscreen { get; set; } = true;

        /// <summary>
        /// Which core-default migration this config has been through. Absent (null) in configs written
        /// before FIX became the default; those still on the old FMC/FMC/FMC default move to FIX once.
        /// </summary>
        [JsonPropertyName("coreDefaultsVersion")]
        public int? CoreDefaultsVersion { get; set; }
        public const int CurrentCoreDefaultsVersion = 1;

        /// <summary>
        /// One-time move off the old FMC default: FIX is the family the game certification campaign
        /// fixes and verifies against Mesen (FMC still hangs Zelda II's pause menu, for one). Only an
        /// untouched FMC/FMC/FMC selection is moved - any other combination was a deliberate choice.
        /// </summary>
        private bool MigrateCoreDefaults()
        {
            if (CoreDefaultsVersion >= CurrentCoreDefaultsVersion) return false;
            if (SelectedCpuCore == "FMC" && SelectedPpuCore == "FMC" && SelectedApuCore == "FMC")
            {
                SelectedCpuCore = SelectedPpuCore = SelectedApuCore = "FIX";
            }
            CoreDefaultsVersion = CurrentCoreDefaultsVersion;
            return true;
        }
        
        // BROKENNES_CONFIG_DIR (a test hook, also read by BrokenNes.Dev.BrokenDevGate) moves config.json to another folder, so a test can run the
        // app with its own settings without reading or rewriting the user's. Everything else under %APPDATA%\BrokenNes is unaffected.
        private static readonly string ConfigDirectory = Environment.GetEnvironmentVariable("BROKENNES_CONFIG_DIR") is { Length: > 0 } cfgDir
            ? cfgDir
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "BrokenNes");
        private static readonly string ConfigFilePath = Path.Combine(ConfigDirectory, "config.json");
        
        /// <summary>
        /// Load configuration from config.json
        /// </summary>
        public static EmulatorConfig Load()
        {
            try
            {
                if (File.Exists(ConfigFilePath))
                {
                    string json = File.ReadAllText(ConfigFilePath);
                    var config = JsonSerializer.Deserialize<EmulatorConfig>(json);
                    if (config != null)
                    {
                        // Migrate legacy bindings if needed
                        config.MigrateLegacyBindings();
                        // The old-default -> new-default key swap runs ONCE per config: a player who later binds A=Z, B=X on purpose keeps it (release 1 ux lane).
                        var bindingsChanged = false;
                        if (!config.P1BindingDefaultsNormalized)
                        {
                            config.NormalizePlayer1DefaultKeyboardBindings();
                            config.P1BindingDefaultsNormalized = true;
                            bindingsChanged = true;
                        }
                        var coreDefaultsChanged = config.MigrateCoreDefaults();
                        // BrokenNes 1 -> 2: the emulator becomes the start screen (the campaign moves to the Legacy menu).
                        // A config written by BrokenNes 1 has no brokenNes2Migrated field, which reads as false here.
                        if (!json.Contains("\"brokenNes2Migrated\""))
                        {
                            config.BootToEmulator = true;
                            config.BrokenNes2Migrated = true;
                            coreDefaultsChanged = true;
                        }
                        var shaderConfigChanged = false;

                        // Shaders are always-on; keep persisted configs aligned.
                        if (!config.ShadersEnabled)
                        {
                            config.ShadersEnabled = true;
                            shaderConfigChanged = true;
                        }

                        if (string.IsNullOrWhiteSpace(config.CurrentShader))
                        {
                            config.CurrentShader = "PX";
                            shaderConfigChanged = true;
                        }
                        
                        // Validate that recent ROMs still exist
                        config.RecentRoms = config.RecentRoms
                            .Where(File.Exists)
                            .Take(config.MaxRecentRoms)
                            .ToList();

                        if (bindingsChanged || shaderConfigChanged || coreDefaultsChanged)
                        {
                            config.Save();
                        }

                        return config;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error loading config: {ex.Message}");
            }
            
            return new EmulatorConfig { CoreDefaultsVersion = CurrentCoreDefaultsVersion, P1BindingDefaultsNormalized = true };
        }
        
        /// <summary>
        /// Save configuration to config.json
        /// </summary>
        public void Save()
        {
            try
            {
                Directory.CreateDirectory(ConfigDirectory);
                
                var options = new JsonSerializerOptions
                {
                    WriteIndented = true
                };
                
                string json = JsonSerializer.Serialize(this, options);
                File.WriteAllText(ConfigFilePath, json);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error saving config: {ex.Message}");
            }
        }
        
        /// <summary>
        /// Add a ROM to the recent list
        /// </summary>
        public void AddRecentRom(string romPath)
        {
            if (!File.Exists(romPath))
                return;
            
            // Remove if already in list
            RecentRoms.Remove(romPath);
            
            // Add to front of list
            RecentRoms.Insert(0, romPath);
            
            // Trim to max size
            if (RecentRoms.Count > MaxRecentRoms)
            {
                RecentRoms = RecentRoms.Take(MaxRecentRoms).ToList();
            }
            
            Save();
        }
        
        /// <summary>
        /// Clear all recent ROMs
        /// </summary>
        public void ClearRecentRoms()
        {
            RecentRoms.Clear();
            Save();
        }
    }

    /// <summary>WideMess milestone 6: the enhancements switched on for one SNES game on the WideMess console.</summary>
    public class WideMessEnhanceChoice
    {
        [JsonPropertyName("widescreen")] public bool Widescreen { get; set; }
        [JsonPropertyName("noFlicker")] public bool NoFlicker { get; set; }
        [JsonPropertyName("betterSound")] public bool BetterSound { get; set; }
    }

    /// <summary>BrokenNes 2: the cores picked for one console.</summary>
    public class ConsoleCoreSelection
    {
        [JsonPropertyName("cpu")] public string? Cpu { get; set; }
        [JsonPropertyName("ppu")] public string? Ppu { get; set; }
        [JsonPropertyName("apu")] public string? Apu { get; set; }
    }
}
