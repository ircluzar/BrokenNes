using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using BrokenNes.Models;
using BrokenNes.Windows.Rendering;
using NesEmulator;
using NesEmulator.Mix;
using NesEmulator.Systems;

namespace BrokenNes.Windows
{
    /// <summary>
    /// BrokenNes 2: the console selector (NES, SNES, Game Boy, Game Boy Color), SNES and Game Boy games running through
    /// an <see cref="IConsoleSession"/> in the same emulation loop, per-console core menus (own family first, the other
    /// consoles' parts after) and per-console battery saves. The NES keeps its original path (the NES object).
    /// </summary>
    public partial class MainForm
    {
        private IConsoleSession? session;
        private byte[]? sessionRom;
        private string sessionRomName = "";
        private readonly MonoResampler sessionResampler = new();
        private readonly short[] sessionAudio = new short[65536];
        private byte[]? sessionLastSave;
        private long sessionFrames;
        private int displayWidth = NES_WIDTH, displayHeight = NES_HEIGHT;
        private ToolStripMenuItem? consoleMenu;

        private ConsoleKind SelectedConsole => Consoles.FromKey(config.SelectedConsole);

        // ------------------------------------------------------------------ cores per console
        private string SelectedCore(ConsoleKind console, CoreSlot slot)
        {
            if (console == ConsoleKind.Nes)
                return slot switch { CoreSlot.Cpu => config.SelectedCpuCore, CoreSlot.Ppu => config.SelectedPpuCore, _ => config.SelectedApuCore };
            config.ConsoleCores.TryGetValue(Consoles.Key(console), out var sel);
            string? stored = slot switch { CoreSlot.Cpu => sel?.Cpu, CoreSlot.Ppu => sel?.Ppu, _ => sel?.Apu };
            return CoreCatalog.Resolve(console, slot, stored);
        }

        /// <summary>Sets all three slots to a <see cref="CorePresets"/> preset (the core menus' "Preset" rows).</summary>
        private void ApplyCorePreset(ConsoleKind console, string preset)
        {
            var c = CorePresets.Cores(console, preset);
            if (console != ConsoleKind.Nes)
            {
                foreach (var (slot, id) in new[] { (CoreSlot.Cpu, c.Cpu), (CoreSlot.Ppu, c.Ppu), (CoreSlot.Apu, c.Apu) })
                    if (!SelectedCore(console, slot).Equals(id, StringComparison.OrdinalIgnoreCase)) SetConsoleCore(console, slot, id);
                return;
            }
            if (!config.SelectedCpuCore.Equals(c.Cpu, StringComparison.OrdinalIgnoreCase)) SetCpuCore(c.Cpu);
            if (!config.SelectedPpuCore.Equals(c.Ppu, StringComparison.OrdinalIgnoreCase)) SetPpuCore(c.Ppu);
            if (!config.SelectedApuCore.Equals(c.Apu, StringComparison.OrdinalIgnoreCase)) SetApuCore(c.Apu);
        }

        /// <summary>A SNES / Game Boy core pick: stored for that console and hot-swapped into the running game, like the
        /// NES's (the session carries memory, picture and sound state over).</summary>
        private void SetConsoleCore(ConsoleKind console, CoreSlot slot, string id)
        {
            if (session is Virtual.VirtualCartSession) { Console.WriteLine($"[WideMess Virtual] {slot} {id} refused: {Virtual.VirtualCartSession.NoMachineReason}"); return; }
            Helpers.ConfigHelper.Update(config, c =>
            {
                var key = Consoles.Key(console);
                if (!c.ConsoleCores.TryGetValue(key, out var sel)) c.ConsoleCores[key] = sel = new ConsoleCoreSelection();
                switch (slot) { case CoreSlot.Cpu: sel.Cpu = id; break; case CoreSlot.Ppu: sel.Ppu = id; break; default: sel.Apu = id; break; }
            });
            if (session != null && sessionRom != null && session.Console == console)
            {
                // Hot swap: the game keeps running on the new part (memory, picture and sound state carry over). Only a
                // swap the session cannot do in place restarts the game.
                bool swapped; string why = "";
                lock (emulationLock) { swapped = session.TrySwapCore(slot, id); if (!swapped) why = session.SwapRefusal(slot, id); }
                if (!swapped)
                {
                    // the game restarts on the new part, and the title says why (never a silent restart)
                    Console.WriteLine($"[Console] {slot} -> {id} restarts the game: {why}");
                    Diagnostics.ShutdownDiagnostics.Log($"Core swap restarts the game: {console} {slot} -> {id}: {why}");
                    StartSession(console, sessionRom, sessionRomName, currentRomPath);
                    consoleNote = $"restarted on {slot.ToString().ToUpperInvariant()} {id}: {why}";
                    UpdateConsoleTitle();
                    return;
                }
                consoleNote = "";
                if (slot != CoreSlot.Ppu) FarmPoison($"the {slot} was swapped to {id}");
                BugBreak($"the {slot} was swapped to {id}");   // (a picture chip is a view of the machine; the others change what it does)
                FarmCoresChanged(session);
                Diagnostics.ShutdownDiagnostics.Log($"Core hot-swap: {console} {slot} -> {id} ({session.Description})");
                UpdateCoresMenus();
                UpdateConsoleTitle();
            }
            else UpdateCoresMenus();
        }

        /// <summary>The picture bridge in play: a Sega session whose picture a NES chip draws, or the NES's own PPU core when it is the Master System / Genesis chip.</summary>
        private NesEmulator.Mix.IPictureBridgeInfo? BridgeOf(IConsoleSession? s) => (s as NesEmulator.Mix.IPictureBridgeInfo) ?? (s == null ? nes?.GetPictureBridge() : null);

        /// <summary>The NES bridge picture chips (SNES / Game Boy chips on a NES) need the board's cycle-precise PPU
        /// stepping, as in the mix lab; every other chip keeps the timing the user picked.</summary>
        private void ApplyBridgeTiming()
        {
            var sc = nes?.GetSpeedConfig();
            if (sc == null || nes == null) return;
            string ppu = nes.GetPpuCoreId().Replace("PPU_", "", StringComparison.OrdinalIgnoreCase);
            bool bridge = CoreCatalog.NesPpuNeedsPreciseTiming(ppu);
            sc.CpuCyclePrecisePpu = bridge;
            sc.NtscAccurateFrameRate = bridge || config.NtscAccurateFrameRate;
        }

        // ------------------------------------------------------------------ HTTP API (automation, UAT)
        private void WireConsoleApi(WebApi.WebApiServer server)
        {
            // the debugger (BrokenDev D1): the running session (the NES is _getNes), the opt-in for its control routes, and the emulation
            // lock a parked emulation thread releases
            server.GetConsoleSession = () => session;
            server.ButcherPopoutControl = ButcherPopoutControlAsync;
            server.DebuggerControlEnabled = () => config.EnableDebuggerControl;
            server.Debuggers.HostLock = emulationLock;
            server.GetConsoleStatus = () =>
            {
                var s = session; var console = s?.Console ?? SelectedConsole;
                return new WebApi.ConsoleStatus
                {
                    Console = Consoles.Key(console), ConsoleName = Consoles.DisplayName(console),
                    Game = s?.Title ?? (nes != null && !string.Equals(nes.RomName, "test.nes", StringComparison.OrdinalIgnoreCase) ? nes.RomName : null),
                    Description = s?.Description,
                    Cpu = s is Virtual.VirtualCartSession ? "none (virtual cartridge)" : console == ConsoleKind.Nes ? nes?.GetCpuCoreId() : SelectedCore(console, CoreSlot.Cpu),
                    Ppu = s is Virtual.VirtualCartSession ? "none (virtual cartridge)" : console == ConsoleKind.Nes ? nes?.GetPpuCoreId() : SelectedCore(console, CoreSlot.Ppu),
                    Apu = s is Virtual.VirtualCartSession ? "none (virtual cartridge)" : console == ConsoleKind.Nes ? nes?.GetApuCoreId() : SelectedCore(console, CoreSlot.Apu),
                    FrameWidth = s?.FrameWidth ?? (nes?.WidePicture is { HasWidePicture: true } nw ? nw.WideWidth : NES_WIDTH), FrameHeight = s?.FrameHeight ?? (nes?.WidePicture is { HasWidePicture: true } nh ? nh.WideHeight : NES_HEIGHT), Fps = currentFps,
                    // a picture that crosses a bridge says what it is and what it lost (Sega game on a NES chip, NES game on the Master System / Genesis chip)
                    PictureBridge = BridgeOf(s) is { } bi && bi.BridgeName != "none" ? bi.BridgeName : null,
                    PictureBridgeCounters = BridgeOf(s) is { } bc && bc.BridgeName != "none" ? new Dictionary<string, long>(bc.Counters.Totals) : null,
                    PictureBridgeSummary = BridgeOf(s) is { } bs && bs.BridgeName != "none" ? bs.Counters.Summary(12) : null,
                    // the machine a Sega game runs as, and what the session can do with saves and states (the reason when it cannot)
                    Region = SegaMachineOf(s)?.region, Model = SegaMachineOf(s)?.model,
                    HasBattery = s?.HasBattery, SupportsState = s?.SupportsState, StateUnsupportedReason = s != null && !s.SupportsState ? s.StateUnsupportedReason : null,
                    Note = s != null && consoleNote.Length > 0 ? consoleNote : null,
                };
            };
            server.QuickStateReason = () => quickStateReason;
            WireBugApi(server);
            WireTimeflowApi(server);
            WireAutoTasApi(server);    // AutoTAS (MainForm.AutoTas.cs)
            WireHomebrewApi(server);   // the Homebrew Library (MainForm.Homebrew.cs)
            server.GetLanShare = LanShareStatus;   // the LAN share's state (D8, MainForm.LanShare.cs): never the token
            WirePortApi(server);       // the debug port (BrokenDev D7, MainForm.DebugPort.cs)        // the bug capture (BrokenDev D6, MainForm.BugCapture.cs)
            WireN98InstallApi(server);   // nano98 install flow (MainForm.N98Install.cs)
            WireWideMessApi(server);   // WideMess milestone 6 (MainForm.WideMess.cs)
            WireWideMessTestCartApi(server);   // POST /api/widemess/testcart (MainForm.WideMessTestCart.cs)
            server.GetSegaSettings = () => new
            {
                region = NesEmulator.Sega.SegaOptions.Key(NesEmulator.Sega.SegaOptions.RegionFromKey(config.SegaRegion)),
                genesisModel = NesEmulator.Sega.SegaOptions.Key(NesEmulator.Sega.SegaOptions.GenesisModelFromKey(config.GenesisModel)),
                masterSystemModel = NesEmulator.Sega.SegaOptions.Key(NesEmulator.Sega.SegaOptions.MasterSystemModelFromKey(config.MasterSystemModel)),
                running = SegaMachineOf(session) is { } m ? new { region = m.region, model = m.model } : null,
                choices = new
                {
                    region = NesEmulator.Sega.SegaOptions.RegionChoices.Select(c => new { key = c.Key, label = c.Label }),
                    genesisModel = NesEmulator.Sega.SegaOptions.GenesisModelChoices.Select(c => new { key = c.Key, label = c.Label }),
                    masterSystemModel = NesEmulator.Sega.SegaOptions.MasterSystemModelChoices.Select(c => new { key = c.Key, label = c.Label }),
                },
            };
            server.SetSegaSettings = (region, genesisModel, masterSystemModel) => { bool ok = false; Invoke(() => ok = SetSegaOptions(region, genesisModel, masterSystemModel)); return ok; };
            server.GetConsoleFrame = () =>
            {
                var s = session;
                if (s == null)
                {
                    // the NES: its picture chip's own size when it draws wider than the NES (the WideMess widescreen chip, PPU_WMSS); otherwise the endpoint gives the NES's 256 x 240
                    if (nes?.WidePicture is not { HasWidePicture: true } wide) return null;
                    lock (emulationLock)
                    {
                        int ww = wide.WideWidth, wh = wide.WideHeight; var src = wide.WidePicture; var rgba = new byte[ww * wh * 4];
                        for (int i = 0; i < ww * wh; i++) { uint c = src[i]; rgba[i * 4] = (byte)(c >> 16); rgba[i * 4 + 1] = (byte)(c >> 8); rgba[i * 4 + 2] = (byte)c; rgba[i * 4 + 3] = 255; }
                        return (ww, wh, rgba);
                    }
                }
                lock (emulationLock)
                {
                    int w = s.FrameWidth, h = s.FrameHeight; var src = s.Frame; var rgba = new byte[w * h * 4];
                    for (int i = 0; i < w * h; i++) { uint c = src[i]; rgba[i * 4] = (byte)(c >> 16); rgba[i * 4 + 1] = (byte)(c >> 8); rgba[i * 4 + 2] = (byte)c; rgba[i * 4 + 3] = 255; }
                    return (w, h, rgba);
                }
            };
            // the Glitch Harvester on console games and the stockpile file
            server.GetConsoleGh = () => ConsoleGh;
            server.GetFarmInfo = FarmInfo;
            server.PickStockpilePath = save => PickStockpilePath(save);
            server.GetStockpileFolder = () => StockpileFolder;
            server.GetTrueDomainSizes = () => config.CorruptionTrueDomainSizes;
            server.SetTrueDomainSizes = on => { Helpers.ConfigHelper.Update(config, c => c.CorruptionTrueDomainSizes = on); RefreshMemoryDomainsRequested(); };
            server.GetConsoleDomains = () => farm.Attached ? farm.Domains() : System.Array.Empty<NesEmulator.Corruption.IMemoryDomain>();
            server.ConsoleBetweenFrames = work => { lock (emulationLock) return work(); };
            server.SelectConsole = key => Invoke(() => SwitchConsole(Consoles.FromKey(key)));
            server.GetGbLook = () => (config.GbLook, config.GbInvertBackground, config.GbInvertSprites);
            server.SetGbLook = (look, bg, obj) => Invoke(() => SetGbLook(look == null ? null : GbLook.FromKey(look), bg, obj));
            server.SelectConsoleCore = (slotName, id) =>
            {
                var slot = slotName.ToLowerInvariant() switch { "cpu" => CoreSlot.Cpu, "ppu" => CoreSlot.Ppu, _ => CoreSlot.Apu };
                var console = session?.Console ?? SelectedConsole;
                var opt = CoreCatalog.Find(console, slot, id);     // a retired id (DMGX, NES:DMGX) is its successor
                if (opt == null) return false;
                Invoke(() =>
                {
                    if (console != ConsoleKind.Nes) SetConsoleCore(console, slot, opt.Id);
                    else if (slot == CoreSlot.Cpu) SetCpuCore(opt.Id);
                    else if (slot == CoreSlot.Ppu) SetPpuCore(opt.Id);
                    else SetApuCore(opt.Id);
                });
                return true;
            };
            server.GetConsoleCoreMenus = () =>
            {
                var console = session?.Console ?? SelectedConsole;
                return new
                {
                    console = Consoles.Key(console),
                    cpu = CoreCatalog.Options(console, CoreSlot.Cpu),
                    ppu = CoreCatalog.Options(console, CoreSlot.Ppu),
                    apu = CoreCatalog.Options(console, CoreSlot.Apu),
                };
            };
        }

        // ------------------------------------------------------------------ the Legacy menu
        /// <summary>The BrokenNes 1 campaign: Deck Builder (through its home hub), and the old behaviours as opt-ins.</summary>
        private ToolStripMenuItem BuildLegacyMenu()
        {
            var legacy = new ToolStripMenuItem("&Legacy");
            legacy.DropDownItems.Add(new ToolStripMenuItem("&Deck Builder (the BrokenNes 1 campaign)", null, (s, e) =>
            {
                if (session != null) { StopSession(); LoadEmbeddedRom(allowHomeWebModule: false); }
                LoadHomeWebModule();
            }));
            legacy.DropDownItems.Add(new ToolStripSeparator());
            var bootHome = new ToolStripMenuItem("Start on the BrokenNes 1 home screen") { CheckOnClick = true };
            bootHome.Click += (s, e) => Helpers.ConfigHelper.Update(config, c => c.BootToEmulator = !bootHome.Checked);
            legacy.DropDownItems.Add(bootHome);
            legacy.DropDownOpening += (s, e) => { bootHome.Checked = !config.BootToEmulator; };
            return legacy;
        }

        // ------------------------------------------------------------------ the Console menu
        private ToolStripMenuItem BuildConsoleMenu()
        {
            consoleMenu = new ToolStripMenuItem("C&onsole");
            foreach (var k in Consoles.All)
            {
                var kind = k;
                var item = new ToolStripMenuItem(Consoles.DisplayName(kind), null, (s, e) => SwitchConsole(kind)) { Tag = kind };
                consoleMenu.DropDownItems.Add(item);
            }
            consoleMenu.DropDownItems.Add(new ToolStripSeparator());
            consoleMenu.DropDownItems.Add(BuildGbLookMenu());
            consoleMenu.DropDownItems.Add(BuildSegaMenu());
            if (Consoles.IsAvailable(ConsoleKind.Pc)) consoleMenu.DropDownItems.Add(BuildPcMachineMenu());
            consoleMenu.DropDownItems.Add(BuildWideMessMenu());   // WideMess milestone 6: the SNES games' enhancements (MainForm.WideMess.cs)
            consoleMenu.DropDownItems.Add(BuildWideMessTestCartItem());   // the WideMess test cartridge, embedded (MainForm.WideMessTestCart.cs)
            consoleMenu.DropDownOpening += (s, e) => RefreshConsoleMenu();
            RefreshConsoleMenu();
            return consoleMenu;
        }

        // ------------------------------------------------------------------ the Game Boy look
        private ToolStripMenuItem? gbLookMenu, gbInvertBgItem, gbInvertObjItem;

        /// <summary>Console > Game Boy look: the screen colours wherever a Game Boy picture is shown, and the lightness
        /// inversions for cross-console pictures (a game drawn for another console can have light and dark swapped).</summary>
        private ToolStripMenuItem BuildGbLookMenu()
        {
            gbLookMenu = new ToolStripMenuItem("Game Boy look");
            (GbPaletteChoice look, string label)[] looks =
            {
                (GbPaletteChoice.Green, "Original green (DMG)"), (GbPaletteChoice.Grey, "Greyscale"),
                (GbPaletteChoice.Pocket, "Game Boy Pocket"), (GbPaletteChoice.Color, "Game Boy Color"),
            };
            foreach (var (look, label) in looks)
            {
                var l = look;
                gbLookMenu.DropDownItems.Add(new ToolStripMenuItem(label, null, (s, e) => SetGbLook(l, null, null)) { Tag = l });
            }
            gbLookMenu.DropDownItems.Add(new ToolStripSeparator());
            gbLookMenu.DropDownItems.Add(new ToolStripMenuItem("Cross-console pictures:") { Enabled = false });
            gbInvertBgItem = new ToolStripMenuItem("Invert background lightness", null, (s, e) => SetGbLook(null, !config.GbInvertBackground, null))
            { ToolTipText = "Game Boy pictures of NES / SNES games, and NES / SNES pictures of Game Boy games: background light and dark swapped" };
            gbInvertObjItem = new ToolStripMenuItem("Invert sprite lightness", null, (s, e) => SetGbLook(null, null, !config.GbInvertSprites))
            { ToolTipText = "Game Boy pictures of NES / SNES games, and NES / SNES pictures of Game Boy games: sprite light and dark swapped" };
            gbLookMenu.DropDownItems.Add(gbInvertBgItem);
            gbLookMenu.DropDownItems.Add(gbInvertObjItem);
            gbLookMenu.DropDownOpening += (s, e) => RefreshGbLookMenu();
            return gbLookMenu;
        }

        private void RefreshGbLookMenu()
        {
            if (gbLookMenu == null) return;
            var look = GbLook.FromKey(config.GbLook);
            foreach (var item in gbLookMenu.DropDownItems.OfType<ToolStripMenuItem>())
                if (item.Tag is GbPaletteChoice p) item.Checked = p == look;
            if (gbInvertBgItem != null) gbInvertBgItem.Checked = config.GbInvertBackground;
            if (gbInvertObjItem != null) gbInvertObjItem.Checked = config.GbInvertSprites;
        }

        /// <summary>Apply the saved Game Boy look to the engine (at start-up, after the config loads). Also moves the stored picks of retired
        /// cores to their successors and writes the config back (<see cref="CoreIdMigration"/>: the big-screen Game Boy chip DMGX is now the
        /// enhanced Game Boy chip DMGS; the retired DMGXI / DMGSI also switch the sprite inversion on) - never a silent reset to the default.</summary>
        private void ApplyGbLook()
        {
            bool migrated = false, invertSprites = false;
            config.SelectedCpuCore = CoreIdMigration.Migrate(ConsoleKind.Nes, CoreSlot.Cpu, config.SelectedCpuCore, ref migrated, ref invertSprites)!;
            config.SelectedPpuCore = CoreIdMigration.Migrate(ConsoleKind.Nes, CoreSlot.Ppu, config.SelectedPpuCore, ref migrated, ref invertSprites)!;
            config.SelectedApuCore = CoreIdMigration.Migrate(ConsoleKind.Nes, CoreSlot.Apu, config.SelectedApuCore, ref migrated, ref invertSprites)!;
            foreach (var (key, sel) in config.ConsoleCores)
            {
                var console = Consoles.FromKey(key);
                sel.Cpu = CoreIdMigration.Migrate(console, CoreSlot.Cpu, sel.Cpu, ref migrated, ref invertSprites);
                sel.Ppu = CoreIdMigration.Migrate(console, CoreSlot.Ppu, sel.Ppu, ref migrated, ref invertSprites);
                sel.Apu = CoreIdMigration.Migrate(console, CoreSlot.Apu, sel.Apu, ref migrated, ref invertSprites);
            }
            if (invertSprites) config.GbInvertSprites = true;
            if (migrated)
            {
                Console.WriteLine($"[Config] retired core picks moved to their successors (PPU {config.SelectedPpuCore}{(invertSprites ? ", sprite inversion on" : "")})");
                Helpers.ConfigHelper.Save(config);
            }
            GbLook.Palette = GbLook.FromKey(config.GbLook);
            GbLook.InvertBackground = config.GbInvertBackground;
            GbLook.InvertSprites = config.GbInvertSprites;
            RefreshGbLookMenu();
        }

        /// <summary>Change the Game Boy look (null = unchanged). Green / grey / pocket and the inversions apply live; going to
        /// or from Game Boy Color changes the Game Boy model, so a game using a Game Boy picture restarts.</summary>
        private void SetGbLook(GbPaletteChoice? look, bool? invertBackground, bool? invertSprites)
        {
            bool wasColor = GbLook.Color;
            Helpers.ConfigHelper.Update(config, c =>
            {
                if (look is GbPaletteChoice l) c.GbLook = GbLook.Key(l);
                if (invertBackground is bool b) c.GbInvertBackground = b;
                if (invertSprites is bool o) c.GbInvertSprites = o;
            });
            GbLook.Palette = GbLook.FromKey(config.GbLook);
            GbLook.InvertBackground = config.GbInvertBackground;
            GbLook.InvertSprites = config.GbInvertSprites;
            RefreshGbLookMenu();
            if (wasColor == GbLook.Color) return;
            if (session != null && sessionRom != null)
            {
                if (CoreCatalog.IsGameBoyPicture(session.Console, SelectedCore(session.Console, CoreSlot.Ppu)))
                    StartSession(session.Console, sessionRom, sessionRomName, currentRomPath);
            }
            else if (nes != null && CoreCatalog.IsGameBoyPicture(ConsoleKind.Nes, config.SelectedPpuCore))
                SetPpuCore(config.SelectedPpuCore, bypassProgression: true);
        }

        private void RefreshConsoleMenu()
        {
            if (consoleMenu == null) return;
            foreach (var item in consoleMenu.DropDownItems.OfType<ToolStripMenuItem>())
                if (item.Tag is ConsoleKind k) item.Checked = k == SelectedConsole;
        }

        // ------------------------------------------------------------------ the Sega machine settings
        private ToolStripMenuItem? segaMenu;

        /// <summary>What the user chose for the Sega machines (Auto reads each from the game), as the sessions take it.</summary>
        private NesEmulator.Sega.SegaOptions SegaOptionsFromConfig() =>
            new(NesEmulator.Sega.SegaOptions.RegionFromKey(config.SegaRegion), NesEmulator.Sega.SegaOptions.GenesisModelFromKey(config.GenesisModel), NesEmulator.Sega.SegaOptions.MasterSystemModelFromKey(config.MasterSystemModel));

        /// <summary>Console > Sega machine: the video standard, the Genesis board and the Master System board. Each is "Automatic" until chosen; a change restarts a running game of the console it concerns (the boards' states include them).</summary>
        private ToolStripMenuItem BuildSegaMenu()
        {
            segaMenu = new ToolStripMenuItem("Sega machine");
            void Group(string heading, (string Key, string Label)[] choices, Func<string> current, Action<string> set)
            {
                if (segaMenu.DropDownItems.Count > 0) segaMenu.DropDownItems.Add(new ToolStripSeparator());
                segaMenu.DropDownItems.Add(new ToolStripMenuItem(heading) { Enabled = false, Font = new Font(segaMenu.Font ?? SystemFonts.MenuFont!, FontStyle.Bold) });
                foreach (var (key, label) in choices)
                {
                    string k = key;
                    segaMenu.DropDownItems.Add(new ToolStripMenuItem(label, null, (s, e) => set(k)) { Tag = (heading, k), Padding = new Padding(8, 0, 0, 0) });
                }
                segaMenu.DropDownOpening += (s, e) => { foreach (var it in segaMenu.DropDownItems.OfType<ToolStripMenuItem>()) if (it.Tag is ValueTuple<string, string> t && t.Item1 == heading) it.Checked = t.Item2 == current(); };
            }
            Group("Video standard (Master System, Genesis; the Game Gear is always 60 Hz)", NesEmulator.Sega.SegaOptions.RegionChoices, () => NesEmulator.Sega.SegaOptions.Key(NesEmulator.Sega.SegaOptions.RegionFromKey(config.SegaRegion)), k => SetSegaOptions(k, null, null));
            Group("Genesis board", NesEmulator.Sega.SegaOptions.GenesisModelChoices, () => NesEmulator.Sega.SegaOptions.Key(NesEmulator.Sega.SegaOptions.GenesisModelFromKey(config.GenesisModel)), k => SetSegaOptions(null, k, null));
            Group("Master System board", NesEmulator.Sega.SegaOptions.MasterSystemModelChoices, () => NesEmulator.Sega.SegaOptions.Key(NesEmulator.Sega.SegaOptions.MasterSystemModelFromKey(config.MasterSystemModel)), k => SetSegaOptions(null, null, k));
            return segaMenu;
        }

        /// <summary>Change the Sega machine settings (null leaves one alone; an unknown key is refused and false is returned). A running game of a console the change concerns restarts on it, and the title says why.</summary>
        private bool SetSegaOptions(string? region, string? genesisModel, string? masterSystemModel)
        {
            bool Known((string Key, string Label)[] choices, string? v) => v == null || choices.Any(c => c.Key.Equals(v, StringComparison.OrdinalIgnoreCase));
            if (!Known(NesEmulator.Sega.SegaOptions.RegionChoices, region) || !Known(NesEmulator.Sega.SegaOptions.GenesisModelChoices, genesisModel) || !Known(NesEmulator.Sega.SegaOptions.MasterSystemModelChoices, masterSystemModel)) return false;
            var before = SegaOptionsFromConfig();
            Helpers.ConfigHelper.Update(config, c =>
            {
                if (region != null) c.SegaRegion = NesEmulator.Sega.SegaOptions.Key(NesEmulator.Sega.SegaOptions.RegionFromKey(region));
                if (genesisModel != null) c.GenesisModel = NesEmulator.Sega.SegaOptions.Key(NesEmulator.Sega.SegaOptions.GenesisModelFromKey(genesisModel));
                if (masterSystemModel != null) c.MasterSystemModel = NesEmulator.Sega.SegaOptions.Key(NesEmulator.Sega.SegaOptions.MasterSystemModelFromKey(masterSystemModel));
            });
            var after = SegaOptionsFromConfig();
            if (session != null && sessionRom != null && Consoles.IsSega(session.Console))
            {
                bool concerns = session.Console switch
                {
                    ConsoleKind.Genesis => before.Region != after.Region || before.GenesisModel != after.GenesisModel,
                    ConsoleKind.MasterSystem => before.Region != after.Region || before.MasterSystemModel != after.MasterSystemModel,
                    _ => before.Region != after.Region,
                };
                if (concerns)
                {
                    StartSession(session.Console, sessionRom, sessionRomName, currentRomPath);
                    consoleNote = "restarted on the new machine settings";
                    UpdateConsoleTitle();
                }
            }
            return true;
        }

        // ------------------------------------------------------------------ the x86 machine
        private ToolStripMenuItem? pcMachineMenu;

        /// <summary>Console > x86 machine: the PC's preset (board, CPU model, video card). A change restarts a running x86 game on the new machine (a state only loads into the machine it was saved on).</summary>
        private ToolStripMenuItem BuildPcMachineMenu()
        {
            pcMachineMenu = new ToolStripMenuItem("x86 machine");
            foreach (var p in NesEmulator.X86.PcMachinePreset.All)
            {
                string k = p.Key;
                pcMachineMenu.DropDownItems.Add(new ToolStripMenuItem(p.Label, null, (s, e) => SetPcMachine(k)) { Tag = k });
            }
            pcMachineMenu.DropDownItems.Add(new ToolStripSeparator());
            // x86old lane: the MHz picker and the turbo button of the 8088 / 8086 / 286 machines (filled when the menu opens)
            var clockMenu = new ToolStripMenuItem("CPU clock") { ToolTipText = "The CPU's clock on the 8088 / 8086 / 286 machines: changes the running PC at once (no restart); saved states keep it" };
            var turboItem = new ToolStripMenuItem("Turbo", null, (s, e) => SetPcTurbo()) { ToolTipText = "The turbo button: the board's fast clock (XT 8 MHz, AT 12 MHz) or its slow one (XT 4.77, AT 8)" };
            pcMachineMenu.DropDownItems.Add(clockMenu);
            pcMachineMenu.DropDownItems.Add(turboItem);
            pcMachineMenu.DropDownItems.Add(new ToolStripSeparator());
            pcMachineMenu.DropDownItems.Add(new ToolStripMenuItem("Open the ready-made Win98 desktop on the FX 5200 (NVIDIA 45.23 driver installed)...", null, (s, e) => OpenFx5200Desktop())
            {
                ToolTipText = "Picks the GeForce FX 5200 machine and boots a Windows 98 disk that already has the NVIDIA 45.23 driver (your own Win98 copy: put Win98_FX5200.img in " + Fx5200DesktopFolder + ")"
            });
            pcMachineMenu.DropDownOpening += (s, e) =>
            {
                string cur = NesEmulator.X86.PcMachinePreset.Find(config.PcMachine).Key;
                foreach (var it in pcMachineMenu.DropDownItems.OfType<ToolStripMenuItem>()) it.Checked = (string?)it.Tag == cur;
                var cpu = PcCpuNow();
                clockMenu.DropDownItems.Clear();
                clockMenu.Enabled = cpu?.ClockSteps != null;
                turboItem.Enabled = cpu is { TurboFastHz: > 0 };
                turboItem.Text = cpu is { TurboFastHz: > 0 } ? $"Turbo ({NesEmulator.X86.CpuModel.MhzText(cpu.TurboSlowHz)} / {NesEmulator.X86.CpuModel.MhzText(cpu.TurboFastHz)} MHz)" : "Turbo";
                turboItem.Checked = cpu != null && cpu.TurboFastHz > 0 && cpu.ClockHz == cpu.TurboFastHz;
                if (cpu?.ClockSteps != null)
                    foreach (long hz in cpu.ClockSteps)
                    {
                        long h = hz;
                        clockMenu.DropDownItems.Add(new ToolStripMenuItem($"{NesEmulator.X86.CpuModel.MhzText(hz)} MHz", null, (s2, e2) => SetPcCpuClock(h)) { Checked = cpu.ClockHz == hz });
                    }
            };
            return pcMachineMenu;
        }

        /// <summary>Where the ready-made FX 5200 Windows 98 disk lives: BROKENNES_X86_DISKS, else Documents\BrokenNes\Windows 98 disks (a personal Win98 copy, never shipped).</summary>
        private static string Fx5200DesktopFolder => Environment.GetEnvironmentVariable("BROKENNES_X86_DISKS") is { Length: > 0 } f ? f
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "BrokenNes", "Windows 98 disks");
        private const string Fx5200DesktopFile = "Win98_FX5200.img";

        /// <summary>Console > x86 machine > the ready-made desktop: select the FX 5200 preset and boot the disk with the NVIDIA 45.23 driver installed (a file dialog when the disk is not in the folder).</summary>
        private void OpenFx5200Desktop()
        {
            string path = Path.Combine(Fx5200DesktopFolder, Fx5200DesktopFile);
            if (!File.Exists(path))
            {
                using var d = new OpenFileDialog { Filter = "Windows 98 disk images (*.img)|*.img|All files (*.*)|*.*", Title = $"Find {Fx5200DesktopFile} (a Windows 98 disk with the NVIDIA 45.23 driver installed)", InitialDirectory = Directory.Exists(Fx5200DesktopFolder) ? Fx5200DesktopFolder : "" };
                if (d.ShowDialog() != DialogResult.OK) return;
                path = d.FileName;
            }
            SetPcMachine("win98-p166-fx5200");
            LoadRomFile(path);
        }

        /// <summary>Choose the x86 machine preset (an unknown key is refused: false). A running x86 game restarts on it.</summary>
        private bool SetPcMachine(string key)
        {
            if (!NesEmulator.X86.PcMachinePreset.Known(key)) return false;
            string before = NesEmulator.X86.PcMachinePreset.Find(config.PcMachine).Key, after = NesEmulator.X86.PcMachinePreset.Find(key).Key;
            Helpers.ConfigHelper.Update(config, c => { if (c.PcMachine != after) c.PcCpuClockHz = 0; c.PcMachine = after; });
            if (before != after && session != null && sessionRom != null && session.Console == ConsoleKind.Pc)
            {
                StartSession(session.Console, sessionRom, sessionRomName, currentRomPath);
                consoleNote = "restarted on the new x86 machine";
                UpdateConsoleTitle();
            }
            return true;
        }

        /// <summary>The CPU model of the x86 machine: the running PC's (its clock as it runs), else the selected preset's at the picked clock.</summary>
        private NesEmulator.X86.CpuModel? PcCpuNow()
        {
            if (session is NesEmulator.X86.PcSession pc) return pc.CpuModelNow;
            var m = NesEmulator.X86.PcMachinePreset.Find(config.PcMachine).Cpu;
            return m != null && m.ClockSteps != null && config.PcCpuClockHz > 0 ? m.WithClockHz(config.PcCpuClockHz) : m;
        }

        /// <summary>Console > x86 machine > CPU clock: the running PC changes clock at once (guest time continuous); the choice is kept for the next start.</summary>
        private bool SetPcCpuClock(long hz)
        {
            var m = session is NesEmulator.X86.PcSession live ? live.CpuModelNow : NesEmulator.X86.PcMachinePreset.Find(config.PcMachine).Cpu;
            if (m?.ClockSteps == null || System.Array.IndexOf(m.ClockSteps, hz) < 0) return false;
            Helpers.ConfigHelper.Update(config, c => c.PcCpuClockHz = hz);
            if (session is NesEmulator.X86.PcSession pc) { bool ok; lock (emulationLock) ok = pc.SetCpuClock(hz); if (!ok) return false; consoleNote = $"CPU clock {NesEmulator.X86.CpuModel.MhzText(hz)} MHz"; UpdateConsoleTitle(); }
            return true;
        }

        /// <summary>Console > x86 machine > Turbo: the turbo button (slow clock <-> fast clock).</summary>
        private void SetPcTurbo()
        {
            var cpu = PcCpuNow();
            if (cpu is not { TurboFastHz: > 0 }) return;
            SetPcCpuClock(cpu.ClockHz == cpu.TurboFastHz ? cpu.TurboSlowHz : cpu.TurboFastHz);
        }

        /// <summary>The machine a Sega session runs as (region, board), read from the board itself, for the status line and the HTTP API; null for any other session.</summary>
        private static (string region, string model)? SegaMachineOf(IConsoleSession? s)
        {
            var inner = (s as NesEmulator.Mix.SegaPictureSession)?.Inner ?? s;
            return inner switch
            {
                NesEmulator.Sega.SmsSession sms => (sms.Board.Region.ToString(), sms.Model.ToString()),
                NesEmulator.Sega.MdSession md => (md.Board.Region.ToString(), md.Board.Model.ToString()),
                _ => null,
            };
        }

        /// <summary>Switch the base console. A game the new console can run (Game Boy <-> Game Boy Color) restarts on it;
        /// any other game is closed and the console waits for a ROM.</summary>
        private void SwitchConsole(ConsoleKind console)
        {
            if (console == SelectedConsole && (session != null || nes != null && console == ConsoleKind.Nes)) { RefreshConsoleMenu(); return; }
            Helpers.ConfigHelper.Update(config, c => c.SelectedConsole = Consoles.Key(console));
            RefreshConsoleMenu();
            // the game itself decides where it can go (a SNES game on the WideMess goes back to the SNES; a WideMess game cannot)
            if (session != null && sessionRom != null && session is not Virtual.VirtualCartSession && RomDetect.Runs(console, RomDetect.Detect(sessionRom, sessionRomName) ?? session.Console))
            {
                StartSession(console, sessionRom, sessionRomName, currentRomPath);
                return;
            }
            if (console == ConsoleKind.Nes)
            {
                if (session != null) { StopSession(); LoadEmbeddedRom(allowHomeWebModule: false); }
                UpdateCoresMenus();
                UpdateConsoleTitle();
                return;
            }
            // Another console, nothing to run on it yet: show the idle screen and wait for a ROM.
            StopSession();
            if (nes != null && !string.Equals(nes.RomName, "test.nes", StringComparison.OrdinalIgnoreCase)) LoadEmbeddedRom(allowHomeWebModule: false);
            UpdateCoresMenus();
            UpdateConsoleTitle();
        }

        private void UpdateConsoleTitle()
        {
            string game = session != null ? session.Title
                : nes != null && !string.Equals(nes.RomName, "test.nes", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(nes.RomName) : "";
            string console = Consoles.DisplayName(session?.Console ?? SelectedConsole);
            string note = session != null && consoleNote.Length > 0 ? $" ({consoleNote})" : "";
            Text = (game.Length > 0 ? $"BrokenNes 2 - {console} - {game}{note}{WideMessTitleNote()}" : $"BrokenNes 2 - {console} - Emulator > Load ROM") + AudioTitleNote() + TimeflowTitleNote();
        }

        /// <summary>A short remark the title carries after an event the user should know about (a core swap that restarted the game, and why); cleared by the next swap or ROM.</summary>
        private string consoleNote = "";

        // ------------------------------------------------------------------ loading a SNES / Game Boy game
        /// <summary>Everything a ROM load goes through first: unpack a .zip, find the console, and either return the bytes
        /// for the NES path or start a session. Returns null when a session took the ROM.</summary>
        private byte[]? RouteRom(ref string romName, byte[] romData, string? romPath)
        {
            byte[] rom = RomDetect.Unwrap(romData, romName, out string inner);
            var kind = RomDetect.Detect(rom, inner);
            if (kind == null) throw new InvalidDataException(RomDetect.UnrecognisedMessage(inner, rom.Length, rom));      // not a NES message from the NES loader: say what this file is not and what is played
            if (kind == ConsoleKind.Nes)
            {
                if (kind == ConsoleKind.Nes && SelectedConsole != ConsoleKind.Nes) Helpers.ConfigHelper.Update(config, c => c.SelectedConsole = "nes");
                StopSession();
                romName = inner;
                return rom;
            }
            // A Game Boy cartridge runs on the Game Boy or the Game Boy Color, whichever is selected; a Game Boy Color-only
            // cartridge goes to the Game Boy Color.
            var console = kind.Value;
            if (Consoles.IsGameBoy(console) && Consoles.IsGameBoy(SelectedConsole) && !(console == ConsoleKind.GameBoyColor && (rom[0x143] & 0xC0) == 0xC0))
                console = SelectedConsole;
            // a SNES game runs on the WideMess when the WideMess is the selected console (it is a superset of the SNES)
            if (console == ConsoleKind.Snes && SelectedConsole == ConsoleKind.WideMess && Consoles.IsAvailable(ConsoleKind.WideMess)) console = ConsoleKind.WideMess;
            StartSession(console, rom, inner, romPath ?? inner);
            if (romPath != null) config.AddRecentRom(romPath);
            return null;
        }

        private void StartSession(ConsoleKind console, byte[] rom, string romName, string? romPath)
        {
            StopEmulation();
            StopSession();
            lock (emulationLock)
            {
                SaveBatteryRamForNes(nes);
                nes = null;   // the NES idle screen / game stops; NES-only tools see "no NES" while another console runs
            }
            if (console == ConsoleKind.Pc && NesEmulator.X86.N98Seat.IsPackage(romName)) { StartN98Session(rom, romName, romPath); return; }   // (off the UI thread, with a loading screen: MainForm.N98Loading.cs)
            IConsoleSession s;
            try
            {
                s = ConsoleSessions.Create(console, rom, SelectedCore(console, CoreSlot.Cpu), SelectedCore(console, CoreSlot.Ppu),
                                           SelectedCore(console, CoreSlot.Apu), names => FindSnesFirmware(romPath, names), romName, SegaOptionsFromConfig(), config.PcMachine);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Could not start {Consoles.DisplayName(console)}: {ex.Message}", "BrokenNes 2", MessageBoxButtons.OK, MessageBoxIcon.Error);
                LoadEmbeddedRom(allowHomeWebModule: false);
                return;
            }
            FinishStartSession(console, s, rom, romName, romPath);
        }

        /// <summary>The part of starting a console session after the session exists (shared by the nano98 loading path).</summary>
        private void FinishStartSession(ConsoleKind console, IConsoleSession s, byte[] rom, string romName, string? romPath, bool start = true)
        {
            session = s; sessionRom = rom; sessionRomName = romName; sessionFrames = 0; consoleNote = s.LoadNotice.Length == 0 ? "" : s.Console is ConsoleKind.Snes or ConsoleKind.WideMess ? "homemade DSP-1: firmware not found" : s.LoadNotice;   // the Genesis says its unsupported add-on (release 3)
            BugGameLoaded(rom, romName);   // the bug capture records the new game from its power-on
            currentRomPath = romPath ?? romName;
            Helpers.ConfigHelper.Update(config, c => c.SelectedConsole = Consoles.Key(console));
            FarmAttach(s, rom, romName);        // record the game from its power-on (before the save RAM is loaded, so the farm can note it)
            if (s is NesEmulator.X86.PcSession pcClk && config.PcCpuClockHz > 0 && pcClk.CpuModelNow?.ClockSteps is { } steps && System.Array.IndexOf(steps, config.PcCpuClockHz) >= 0) pcClk.SetCpuClock(config.PcCpuClockHz);   // the clock picked in CPU clock (8088 / 286 machines)
            LoadSessionSave();
            if (s is NesEmulator.X86.PcSession { Seat: not null, SavesMismatch: true } && SessionSavePath(s) is string sp && File.Exists(sp))
            {
                string aside = sp + "." + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".old";   // never lost: set aside, the game starts fresh
                try { File.Move(sp, aside); } catch (IOException) { }
                MessageBox.Show(this, $"The saved progress of {s.Title} was made on another version of its package or of the Windows 98 seat, so it was not loaded. It was kept as:" + Environment.NewLine + aside, "BrokenNes 2", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            ApplySavedWideMessEnhancements();   // WideMess milestone 6: the enhancements kept for this SNES game (MainForm.WideMess.cs)
            RefreshConsoleMenu();
            UpdateCoresMenus();
            UpdateConsoleTitle();
            Console.WriteLine($"[Console] {s.Description}");
            if (s.LoadNotice.Length > 0) Console.WriteLine($"[Console] {s.LoadNotice}");   // the title carries it too (consoleNote): no modal, so automated loads never block
            RefreshRecentRomsMenu();
            if (s is NesEmulator.X86.PcSession { Seat: not null } seat) seat.SeatEnded += (kind, detail) => BeginInvoke(() => OnSeatEnded(seat, kind, detail));
            if (start) StartEmulation();
        }

        /// <summary>nano98: the seat's game ended. Power-off (the launcher's normal exit) goes back to the menu; a failed start or a non-zero exit
        /// code asks: restart the game, or back to the menu.</summary>
        private void OnSeatEnded(NesEmulator.X86.PcSession seat, string kind, string detail)
        {
            if (!ReferenceEquals(session, seat)) return;
            if (seat.Seat?.Id == "install") { N98InstallSeatEnded(kind, detail); return; }   // (the install wizard handles its own power-off)
            if (kind != "poweroff")
            {
                string what = kind == "fail" ? $"could not start (error {detail})" : kind == "crash" ? $"stopped responding ({detail})" : $"ended with exit code {detail}";
                var r = MessageBox.Show(this, $"{seat.Title} {what}." + Environment.NewLine + Environment.NewLine + "Restart the game? (No: back to the menu)", "BrokenNes 2", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (r == DialogResult.Yes)
                {
                    StopEmulation();
                    lock (emulationLock) seat.Reset();
                    StartEmulation();
                    return;
                }
            }
            CloseRom_Click(this, EventArgs.Empty);
        }

        private void StopSession()
        {
            if (session == null) return;
            StopEmulation();
            SaveSessionBattery(force: true);
            FarmDetach();
            session.Dispose();
            session = null; sessionRom = null; sessionLastSave = null;
        }

        private void RefreshRecentRomsMenu()
        {
            var fileMenu = MainMenuStrip?.Items.OfType<ToolStripMenuItem>().FirstOrDefault(m => m.Text == "&Emulator");
            var recentMenu = fileMenu?.DropDownItems.OfType<ToolStripMenuItem>().FirstOrDefault(m => m.Text.Contains("Recent"));
            if (recentMenu != null) UpdateRecentRomsMenu(recentMenu);
        }

        /// <summary>SNES coprocessor firmware (optional - DSP-1 has a homemade stand-in): beside the ROM, its firmware\
        /// folder, %APPDATA%\BrokenNes\Firmware, the app folder's firmware\.</summary>
        private static (string name, byte[] data)? FindSnesFirmware(string? romPath, string[] names)
        {
            var dirs = new List<string>();
            string? env = Environment.GetEnvironmentVariable("BROKENNES_SNES_FIRMWARE");
            if (!string.IsNullOrEmpty(env)) dirs.Add(env);
            if (romPath != null && Path.GetDirectoryName(Path.GetFullPath(romPath)) is { } romDir) { dirs.Add(romDir); dirs.Add(Path.Combine(romDir, "firmware")); }
            dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BrokenNes", "Firmware"));
            dirs.Add(Path.Combine(AppContext.BaseDirectory, "firmware"));
            foreach (var d in dirs) foreach (var n in names)
                {
                    string p = Path.Combine(d, n);
                    try { if (File.Exists(p)) return (p, File.ReadAllBytes(p)); } catch { }
                }
            return null;
        }

        // ------------------------------------------------------------------ battery saves
        // SNES: %APPDATA%\BrokenNes\SnesSaves\sfc<sha1>.srm (a save left in BatterySaves\ by an older player is only read).
        // Game Boy: %APPDATA%\BrokenNes\GbSaves\<sha1>.sav (with the RTC trailer; BGB/VBA-compatible).
        private static string AppDataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BrokenNes");
        /// <summary>Where the console sessions' battery saves and save states live: AppDataDir, or BROKENNES_SAVES_DIR when set (a test hook, like
        /// BROKENNES_CONFIG_DIR: a test that plays a battery game in the real app keeps the player's saves folder untouched).</summary>
        private static string SaveRoot => Environment.GetEnvironmentVariable("BROKENNES_SAVES_DIR") is { Length: > 0 } d ? d : AppDataDir;

        // Sega: SmsSaves\<sha1>.sav, GgSaves\<sha1>.sav (cartridge RAM / EEPROM), MdSaves\<sha1>.srm (SRAM / EEPROM, kept in the Genesis cartridge's own layout).
        private string? SessionSavePath(IConsoleSession s) => s.Console switch
        {
            ConsoleKind.Snes => Path.Combine(SaveRoot, "SnesSaves", s.GameId + ".srm"),
            // a SNES game on the WideMess keeps its SNES save (same id, same file); a WideMess game has its own folder
            ConsoleKind.WideMess => Path.Combine(SaveRoot, s.GameId.StartsWith("sfc", StringComparison.Ordinal) ? "SnesSaves" : "WideMessSaves", s.GameId + ".srm"),
            ConsoleKind.MasterSystem => Path.Combine(SaveRoot, "SmsSaves", s.GameId + ".sav"),
            ConsoleKind.GameGear => Path.Combine(SaveRoot, "GgSaves", s.GameId + ".sav"),
            ConsoleKind.Genesis => Path.Combine(SaveRoot, "MdSaves", s.GameId + ".srm"),
            // the x86 console: the disk image as DOS left it (its battery is the whole disk), by the original image's id
            // a nano98 seat: its saves layer (only what the game and Windows changed; nano98 PcSession.SeatSaves), apart from the game cache
            // (the install wizard's seat keeps nothing: what it installed is captured into the package)
            ConsoleKind.Pc when s is NesEmulator.X86.PcSession { Seat.Id: "install" } => N98InstallDiscardSave,
            ConsoleKind.Pc when s is NesEmulator.X86.PcSession { Seat: not null } => Path.Combine(SaveRoot, "N98Saves", s.GameId + ".n98s"),
            ConsoleKind.Pc => Path.Combine(SaveRoot, "PcDisks", s.GameId + ".img"),
            // the N64: the cartridge's EEPROM / SRAM / FlashRAM as raw bytes, sized by its type
            ConsoleKind.N64 => Path.Combine(SaveRoot, "N64Saves", s.GameId + ".sav"),
            _ => Path.Combine(SaveRoot, "GbSaves", s.GameId + ".sav"),
        };

        private void LoadSessionSave()
        {
            var s = session;
            // a Genesis cartridge with no SRAM header reports a battery only after its game has written to it, and a Master System / Game Gear game whose RAM mapping the ROM scan missed still gets its
            // save back: the file is looked for whatever the scan said, so a save made on an earlier run is loaded whenever the file exists
            if (s == null || (!s.HasBattery && s.Console is not (ConsoleKind.MasterSystem or ConsoleKind.GameGear) && !(s.Console == ConsoleKind.Genesis && File.Exists(SessionSavePath(s) ?? "")))) return;
            try
            {
                string path = SessionSavePath(s)!;
                string? from = File.Exists(path) ? path : null;
                if (from == null && s.Console == ConsoleKind.Snes)
                {
                    string legacy = Path.Combine(SaveRoot, "BatterySaves", s.GameId + ".srm");
                    if (File.Exists(legacy)) from = legacy;
                }
                if (from != null && s is NesEmulator.X86.PcSession { BigDiskSave: true } bigPc) bigPc.ImportSaveFile(from);   // (a big disk's save: compared with the image 1 MB at a time)
                else if (from != null) { var saved = File.ReadAllBytes(from); s.ImportSave(saved); farm.SetInitialBattery(s.ExportSave()); }   // (a replay from power-on has to start with the same save RAM)
            }
            catch (Exception ex) { Console.WriteLine($"[Console] save load failed: {ex.Message}"); }
            // (a big x86 disk is never held as a whole array: a 2 GB Windows 2000 disk was 2 GB here, and as much again at every periodic save)
            if (s is NesEmulator.X86.PcSession { BigDiskSave: true } big) { big.MarkDiskSaved(); sessionLastSave = null; }
            else sessionLastSave = s.ExportSave();
            if (s is NesEmulator.N64.N64ConsoleSession) LoadN64Paks();
        }

        // ---- N64 Controller Paks: N64Saves\<id>_p<port>.mpk beside the cartridge save (lane L4-saves, n64release). cor64 gives a blank pak on
        // port 1 to most games (its per-game defaults); without these files every pak save (Mario Kart ghosts, Turok, catalog games) was lost when the app closed.
        private readonly byte[]?[] n64PakLast = new byte[]?[4];
        private string N64PakPath(IConsoleSession s, int port) => Path.Combine(SaveRoot, "N64Saves", s.GameId + "_p" + (port + 1) + ".mpk");
        private void LoadN64Paks()
        {
            Array.Clear(n64PakLast);
            if (session is not NesEmulator.N64.N64ConsoleSession n) return;
            for (int port = 0; port < 4; port++)
            {
                if (n.Core.GetPak(port) != cor64.PIF.PakKind.Controller) continue;
                try
                {
                    string path = N64PakPath(n, port);
                    if (File.Exists(path)) n.ImportControllerPak(port, File.ReadAllBytes(path));
                    n64PakLast[port] = n.ExportControllerPak(port);
                }
                catch (Exception ex) { Console.WriteLine($"[Console] Controller Pak load failed: {ex.Message}"); }
            }
        }
        private void SaveN64Paks()
        {
            if (session is not NesEmulator.N64.N64ConsoleSession n || farm.SaveRamTouched) return;
            for (int port = 0; port < 4; port++)
            {
                if (n.Core.GetPak(port) != cor64.PIF.PakKind.Controller) continue;
                try
                {
                    byte[] data;
                    lock (emulationLock) data = n.ExportControllerPak(port);
                    // only what the game changed since the open (or the last write): an untouched blank pak leaves no file
                    if (n64PakLast[port] != null && data.AsSpan().SequenceEqual(n64PakLast[port])) continue;
                    string path = N64PakPath(n, port);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllBytes(path + ".tmp", data);
                    File.Move(path + ".tmp", path, overwrite: true);
                    n64PakLast[port] = data;
                }
                catch (Exception ex) { Console.WriteLine($"[Console] Controller Pak write failed: {ex.Message}"); }
            }
        }

        private Task? sessionSaveTask;
        private void WriteSessionSave(byte[] data, string path, bool force)
        {
            if (!force && sessionLastSave != null && data.AsSpan().SequenceEqual(sessionLastSave)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, path, overwrite: true);
            sessionLastSave = data;
        }

        private void SaveSessionBattery(bool force)
        {
            // Butchering mode freezes disk saves (see SaveBatteryRamForNes)
            if (session is { } bs && ((bs is NesEmulator.Mix.SegaPictureSession sps ? sps.Inner : bs) as NesEmulator.IButcherHost)?.Butcher?.Settings.Enabled == true) return;
            var s = session;
            if (s == null || !s.HasBattery) return;
            if (s is NesEmulator.N64.N64ConsoleSession) SaveN64Paks();
            if (farm.SaveRamTouched) return;     // a corruption wrote the game's save RAM, or the machine is a replayed or loaded one: never over the player's save
            if (s is NesEmulator.X86.PcSession pc)
            {   // the x86 disk (1 GB for Win98): the periodic save is built, compared and written on a worker, the shutdown save waits for it
                var pending = sessionSaveTask;
                if (pending != null && !pending.IsCompleted) { if (!force) return; pending.Wait(); }
                if (pc.BigDiskSave)
                {   // a big disk goes to its file 1 MB at a time (no whole-disk array: PcSession.BeginDiskSave)
                    string? bp = SessionSavePath(s);
                    if (bp == null) return;
                    Action<string>? write;
                    lock (emulationLock) write = pc.BeginDiskSave(force);
                    if (write == null) return;
                    void Run()
                    {
                        try { Directory.CreateDirectory(Path.GetDirectoryName(bp)!); string tmp = bp + ".tmp"; write(tmp); File.Move(tmp, bp, overwrite: true); }
                        catch (Exception ex) { Console.WriteLine($"[Console] save write failed: {ex.Message}"); }
                    }
                    if (force) Run(); else sessionSaveTask = Task.Run(Run);
                    return;
                }
                if (!force)
                {
                    Func<byte[]>? build;
                    lock (emulationLock) build = pc.ExportSaveLater();
                    if (build == null) return;
                    string? p = SessionSavePath(s);
                    if (p == null) return;
                    sessionSaveTask = Task.Run(() => { try { WriteSessionSave(build(), p!, false); } catch (Exception ex) { Console.WriteLine($"[Console] save write failed: {ex.Message}"); } });
                    return;
                }
            }
            try
            {
                byte[] data;
                lock (emulationLock) data = s.ExportSave();
                if (!force && sessionLastSave != null && data.AsSpan().SequenceEqual(sessionLastSave)) return;
                string path = SessionSavePath(s)!;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string tmp = path + ".tmp";
                File.WriteAllBytes(tmp, data);
                File.Move(tmp, path, overwrite: true);
                sessionLastSave = data;
            }
            catch (Exception ex) { Console.WriteLine($"[Console] save write failed: {ex.Message}"); }
        }

        // ------------------------------------------------------------------ one frame (emulation thread)
        // The human player's pad (keyboard and gamepad, with the d-pad protection of the player's config): see InputManager.Pad.
        private static PadButtons ToPad(InputManager? m) => m == null ? PadButtons.None : m.Pad();

        /// <summary>
        /// The twelve-button pad as one console wants it. The Master System has a Pause button and no Start (the keyboard's Return, the pad's Start, mean Pause there), and the Game Gear has a Start
        /// and no Pause (Select would raise the Z80's non-maskable interrupt, which is what the Master System's Pause is, and pause games that never asked to be). Other consoles read the pad as it is.
        /// </summary>
        internal static PadButtons ForConsole(ConsoleKind console, PadButtons b) => console switch
        {
            ConsoleKind.MasterSystem => (b & PadButtons.Start) != 0 ? b | PadButtons.Select : b,
            ConsoleKind.GameGear => b & ~PadButtons.Select,
            _ => b,
        };

        private readonly bool[] observedPad1 = new bool[WebApi.ApiInputInjector.ButtonCount], observedPad2 = new bool[WebApi.ApiInputInjector.ButtonCount];

        /// <summary>A pad as the API's button list (A, B, Select, Start, Up, Down, Left, Right, X, Y, L, R, C, Z, Mode).</summary>
        private static void PadToButtons(PadButtons p, bool[] b)
        {
            b[0] = (p & PadButtons.A) != 0; b[1] = (p & PadButtons.B) != 0; b[2] = (p & PadButtons.Select) != 0; b[3] = (p & PadButtons.Start) != 0;
            b[4] = (p & PadButtons.Up) != 0; b[5] = (p & PadButtons.Down) != 0; b[6] = (p & PadButtons.Left) != 0; b[7] = (p & PadButtons.Right) != 0;
            b[8] = (p & PadButtons.X) != 0; b[9] = (p & PadButtons.Y) != 0; b[10] = (p & PadButtons.L) != 0; b[11] = (p & PadButtons.R) != 0;
            b[12] = (p & PadButtons.C) != 0; b[13] = (p & PadButtons.Z) != 0; b[14] = (p & PadButtons.Mode) != 0;
        }

        private static PadButtons FromNesOrder(bool[] b)
        {
            PadButtons p = 0;
            if (b[0]) p |= PadButtons.A; if (b[1]) p |= PadButtons.B; if (b[2]) p |= PadButtons.Select; if (b[3]) p |= PadButtons.Start;
            if (b[4]) p |= PadButtons.Up; if (b[5]) p |= PadButtons.Down; if (b[6]) p |= PadButtons.Left; if (b[7]) p |= PadButtons.Right;
            return p;
        }

        /// <summary>Runs one frame of the SNES / Game Boy session: input, the frame, sound, the picture.</summary>
        /// <summary>BROKENNES_SLOWFRAMES=path: one line per session frame slower than 100 ms (where its time went, GC counts and pause), for the stall hunt.</summary>
        private static readonly string? SlowFrameLog = Environment.GetEnvironmentVariable("BROKENNES_SLOWFRAMES");
        private long sfLast, sfPrevEnd; private readonly long[] sfT = new long[6];
        private void SlowMark(int i) { if (SlowFrameLog != null) sfT[i] = System.Diagnostics.Stopwatch.GetTimestamp(); }
        private void SlowFrameEnd()
        {
            long end = System.Diagnostics.Stopwatch.GetTimestamp(); double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            long start = sfPrevEnd == 0 ? sfT[0] : sfPrevEnd; sfPrevEnd = end;
            if ((end - start) * f < 100) return;
            var gi = GC.GetGCMemoryInfo(GCKind.Any);
            string line = $"{DateTime.Now:HH:mm:ss.fff} frame {sessionFrames} total {(end - start) * f:F0} ms: outside {(sfT[0] - start) * f:F0} pre+lockwait {(sfT[1] - sfT[0]) * f:F0} run {(sfT[2] - sfT[1]) * f:F0} post {(sfT[3] - sfT[2]) * f:F0} audio {(sfT[4] - sfT[3]) * f:F0} copy {(end - sfT[4]) * f:F0} | gc {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} pauseTotal {GC.GetTotalPauseDuration().TotalMilliseconds:F0} last gen{gi.Generation} {gi.PauseDurations[0].TotalMilliseconds:F0} ms heap {gi.HeapSizeBytes >> 20} MB";
            try { File.AppendAllText(SlowFrameLog!, line + Environment.NewLine); } catch { }
        }

        private void RunSessionFrame(IConsoleSession s)
        {
            SlowMark(0);
            inputManager?.Poll();
            inputManager2?.Poll();
            var p1 = ToPad(inputManager); var p2 = ToPad(inputManager2);
            // Buttons held by the Web API (automation) are added, as on the NES.
            bool[] a1 = new bool[8], a2 = new bool[8];
            WebApi.ApiInputInjector.Apply(a1, a2);
            p1 |= FromNesOrder(a1) | WebApi.ApiInputInjector.ExtraButtons(0); p2 |= FromNesOrder(a2) | WebApi.ApiInputInjector.ExtraButtons(1);
            p1 = ForConsole(s.Console, p1); p2 = ForConsole(s.Console, p2);
            // GET /api/input/state reports what the game was handed (real devices merged with the injection), for the consoles as it does for the NES
            PadToButtons(p1, observedPad1); PadToButtons(p2, observedPad2);
            WebApi.ApiInputInjector.PublishObserved(observedPad1, observedPad2);
            webModuleInputManager?.Poll();

            if (s is Virtual.VirtualCartSession)
            {
                // WideMess Virtual: a web game, no machine - the farm, the debug port, Timeflow and the bug capture have nothing to hold (MainForm.WideMessVirtual.cs)
                lock (emulationLock) { s.SetPad(0, p1); s.SetPad(1, p2); s.RunFrame(); }
            }
            else
            lock (emulationLock)
            {
                FarmBeforeFrame(p1, p2);
                PortBeforeFrame(s);                 // the debug port (D7): returns at once when it is off
                TfReplayPads(ref p1, ref p2);       // Timeflow (T2): a replay hands the recorded pads
                AtPads(ref p1, ref p2);              // AutoTAS: while the TAS plays, the segment's pads
                uint ptr = FramePointer(s);         // the WideMess pointer port (spec 10): the mouse / touch / pen, or a replay's (MainForm.WmsPointer.cs)
                BugBeforeSessionFrame(s, p1, p2);   // the bug capture (D6): returns at once when it is off
                TfBeforeSessionFrame(s, p1, p2, ptr); // Timeflow (T1): returns at once unless the user switched recording on
                DrainPcMouse(s);                    // the x86 PC: the captured host mouse's motion and buttons
                DrainPcKeys(s);                     // the x86 PC: the real keyboard's keys typed since the last frame
                if (s is NesEmulator.X86.PcSession xpc) BrokenNes.Windows.WebApi.ApiPcInput.BeforeFrame(xpc);   // the x86 PC: a test's queued keyboard / mouse script (POST /api/x86/input)
                s.SetPad(0, p1); s.SetPad(1, p2);
                ApplyPointer(s, ptr);
                SlowMark(1);
                using (PerformanceProfiler.Time("Session.RunFrame")) s.RunFrame();
                SlowMark(2);
                TfAfterFrame(s);
                FarmAfterFrame();
            }
            sessionFrames++;
            if (sessionFrames % 600 == 0) using (PerformanceProfiler.Time("Session.Battery")) SaveSessionBattery(force: false);
            // an x86 PC runs with SustainedLowLatency (PcSession: no blocking full collections), under which large-object garbage (state
            // buffers let go, a loaded state's arrays) waited for a full collection that the runtime had no reason to start: GBs of working
            // set that were nobody's. A background (non-blocking) one a minute gives them back.
            if (sessionFrames % 3600 == 0 && session is NesEmulator.X86.PcSession) GC.Collect(2, GCCollectionMode.Forced, blocking: false);

            fpsFrameCount++; Interlocked.Increment(ref framesEmulated);
            if (fpsStopwatch != null && fpsStopwatch.Elapsed.TotalSeconds >= 0.5)
            {
                currentFps = fpsFrameCount / fpsStopwatch.Elapsed.TotalSeconds;
                fpsFrameCount = 0;
                fpsStopwatch.Restart();
            }

            SlowMark(3);
            if (audioManager != null)
            using (PerformanceProfiler.Time("Session.Audio"))
            {
                int n;
                while ((n = s.ReadSamples(sessionAudio)) > 0)
                {
                    var mono = sessionResampler.Convert(sessionAudio, n, s.SampleRate, config.SoundQuality);
                    if (mono.Length > 0) { audioManager.QueueSamples(mono); BugAudio(mono, mono.Length); }
                }
            }

            // The size, the picture and the buffer are read together under the lock a core swap takes: a swap between reading the size (256 x 240, a NES chip drawing the game) and reading the picture
            // (160 x 144, the console's own chip again) read past the end of the picture, threw, and the loop below treats an exception as the end of the emulation - the game stopped for good
            // (found by driving the swaps through the HTTP API: about one swap back in three).
            SlowMark(4);
            int w, h, aw; bool resize = false;
            using (PerformanceProfiler.Time("Session.Copy"))
            lock (emulationLock)
            {
                w = s.FrameWidth; h = s.FrameHeight; aw = s.DisplayWidth;
                var bb = backBuffer;
                // the aspect width is part of the size: a Genesis game in its 256-wide mode (PAL, H32) has the NES's pixel size but not its shape
                if (bb == null || bb.Width != w || bb.Height != h || displayWidth != aw) resize = true;
                else
                {
                    var src = s.Frame; var dst = bb.Bits;
                    int n = Math.Min(w * h, Math.Min(src.Length, dst.Length));
                    if (NesEmulator.X86.PicCopy.Fast) System.Runtime.InteropServices.MemoryMarshal.Cast<uint, int>(src.AsSpan(0, n)).CopyTo(dst);
                    else for (int i = 0; i < n; i++) dst[i] = (int)src[i];
                }
            }
            if (SlowFrameLog != null) SlowFrameEnd();
            if (resize)
            {
                RequestDisplaySize(w, h, aw);
                return;   // this frame is dropped while the display is rebuilt at the new size
            }
            RequestRenderFrame();
        }

        // ------------------------------------------------------------------ display size
        private int pendingResize;

        /// <summary>Rebuild the picture buffers and the renderer for a new frame size (on the UI thread).</summary>
        private void RequestDisplaySize(int w, int h, int aspectWidth)
        {
            if (Interlocked.Exchange(ref pendingResize, 1) != 0) return;
            void Apply()
            {
                try { SetDisplaySize(w, h, aspectWidth); }
                finally { Interlocked.Exchange(ref pendingResize, 0); }
            }
            if (InvokeRequired) BeginInvoke((Action)Apply); else Apply();
        }

        private void SetDisplaySize(int w, int h, int aspectWidth)
        {
            lock (emulationLock)
            {
                if (backBuffer == null || backBuffer.Width != w || backBuffer.Height != h)
                {
                    backBuffer?.Dispose(); frameBuffer?.Dispose();
                    backBuffer = new DirectBitmap(w, h);
                    frameBuffer = new DirectBitmap(w, h);
                }
            }
            displayWidth = aspectWidth; displayHeight = h;
            if (useDirectX && dxRenderer != null)
            {
                dxRenderer.Initialize(w, h);
                dxRenderer.AspectWidth = aspectWidth == w ? 0 : aspectWidth;
                if (!string.IsNullOrEmpty(config.CurrentShader)) NesShaderControl.SwitchShader(config.CurrentShader);
            }
        }

        // ------------------------------------------------------------------ a NES picture wider than the NES (the WideMess widescreen chip on the NES board, PPU_WMSS)
        /// <summary>True while the NES's picture chip has been drawing wider than 256 (the display is that wide until it is rebuilt at the NES's size).</summary>
        private bool nesWideShown;

        /// <summary>What <see cref="CopyWideNesFrame"/> returns when it copied the frame (the emulation loop then shows it).</summary>
        private static readonly byte[] WideFrameCopied = new byte[0];

        /// <summary>The wide picture into the back buffer at its own size (square pixels): <see cref="WideFrameCopied"/>, or null while the display is being rebuilt for it (the frame is dropped).</summary>
        private byte[]? CopyWideNesFrame(IWidePictureSource wide)
        {
            int w = wide.WideWidth, h = wide.WideHeight; bool resize = false;
            lock (emulationLock)
            {
                var bb = backBuffer;
                if (bb == null || bb.Width != w || bb.Height != h || displayWidth != w) resize = true;
                else
                {
                    var src = wide.WidePicture; var dst = bb.Bits;
                    int n = Math.Min(w * h, Math.Min(src.Length, dst.Length));
                    for (int i = 0; i < n; i++) dst[i] = (int)src[i];
                }
            }
            nesWideShown = true;
            if (resize) { RequestDisplaySize(w, h, w); return null; }
            return WideFrameCopied;
        }

        /// <summary>After a wide NES picture: true once the display is the NES's 256 x 240 again (until then frames are dropped and the rebuild is asked for).</summary>
        private bool NesDisplayIsBack()
        {
            var bb = backBuffer;
            if (bb != null && bb.Width == NES_WIDTH && bb.Height == NES_HEIGHT && displayWidth == NES_WIDTH) { nesWideShown = false; return true; }
            RequestDisplaySize(NES_WIDTH, NES_HEIGHT, NES_WIDTH);
            return false;
        }

        /// <summary>Back to the NES picture size when the NES runs again.</summary>
        private void EnsureNesDisplaySize()
        {
            if (backBuffer != null && backBuffer.Width == NES_WIDTH && backBuffer.Height == NES_HEIGHT && displayWidth == NES_WIDTH) return;
            SetDisplaySize(NES_WIDTH, NES_HEIGHT, NES_WIDTH);
        }

        // ------------------------------------------------------------------ core menus, per console
        /// <summary>
        /// One core menu for the selected console (the user's layout, 2026-11-01): the current core at the top, its "Enhancements" (the enhanced chips of the current chip, greyed out when it has none),
        /// then "Change core to:" with one submenu per console (its own first), each listing that console's chips once: the best ones, the engines ported from other emulators, then the rest. An enhanced chip
        /// is never a separate entry when its stock chip is on the menu: it is reached through "Enhancements".
        /// </summary>
        private void BuildCoreMenu(ToolStripMenuItem menu, CoreSlot slot, GameSave progressionSave)
        {
            menu.DropDownItems.Clear();
            if (session is Virtual.VirtualCartSession)
            {
                // a virtual cartridge has no chips to choose: one greyed-out line says why (no silent fallback to the WideMess's own cores)
                menu.DropDownItems.Add(new ToolStripMenuItem($"Virtual cartridge: no {slot} to choose") { Enabled = false, ToolTipText = Virtual.VirtualCartSession.NoMachineReason });
                return;
            }
            var console = session?.Console ?? SelectedConsole;
            string current = console == ConsoleKind.Nes
                ? (slot switch { CoreSlot.Cpu => config.SelectedCpuCore, CoreSlot.Ppu => config.SelectedPpuCore, _ => config.SelectedApuCore })
                : SelectedCore(console, slot);
            var bold = new Font(menu.Font ?? SystemFonts.MenuFont!, FontStyle.Bold);
            string card = slot switch { CoreSlot.Cpu => "cpu", CoreSlot.Ppu => "ppu", _ => "apu" };
            string currentBase = CoreCatalog.MenuBase(console, slot, current);

            bool Unlocked(string id) => console != ConsoleKind.Nes || slot switch
            {
                CoreSlot.Cpu => IsCpuCoreUnlocked(id, progressionSave),
                CoreSlot.Ppu => IsPpuCoreUnlocked(id, progressionSave),
                _ => IsApuCoreUnlocked(id, progressionSave),
            };
            string listKey = Consoles.Key(console) + "|" + slot;
            List<string> Recents() => config.CoreRecents.TryGetValue(listKey, out var r) ? r : new List<string>();
            List<string> Stars() => config.CoreStars.TryGetValue(listKey, out var s) ? s : new List<string>();
            void Select(string id)
            {
                // the "Recent" section: the cores picked from this menu, newest first (the one left is kept too, so going back is one click)
                Helpers.ConfigHelper.Update(config, c =>
                {
                    var r = c.CoreRecents.TryGetValue(listKey, out var l) ? l : new List<string>();
                    r.RemoveAll(x => x.Equals(id, StringComparison.OrdinalIgnoreCase) || x.Equals(current, StringComparison.OrdinalIgnoreCase));
                    r.Insert(0, id); r.Insert(1, current);
                    c.CoreRecents[listKey] = r.Take(6).ToList();
                });
                if (console != ConsoleKind.Nes) { SetConsoleCore(console, slot, id); return; }
                switch (slot)
                {
                    case CoreSlot.Cpu: SetCpuCore(id); break;
                    case CoreSlot.Ppu: SetPpuCore(id); break;
                    default: SetApuCore(id); break;
                }
            }
            ToolStripMenuItem Entry(CoreOption opt, string text, bool isChecked)
            {
                string id = opt.Id;
                bool unlocked = Unlocked(id);
                var item = new ToolStripMenuItem(unlocked ? text : $"{text} [Locked]", null, (s, e) => { if (!id.Equals(current, StringComparison.OrdinalIgnoreCase)) Select(id); }) { Enabled = unlocked, Checked = isChecked };
                if (console == ConsoleKind.Nes) { item.MouseEnter += (s, e) => RequestOverlayDisplayCard(card, id); item.ToolTipText = opt.Label; }
                else item.ToolTipText = CoreCatalog.Tip(console, slot, opt);
                return item;
            }
            string Short(CoreOption o) => CoreCatalog.MenuLabel(o);
            string Where(CoreOption o) { string f = CoreCatalog.MenuConsole(o); return f == Consoles.Family(console) ? "" : $"  ({(f == "Master System" ? "Master System / Game Gear" : f)})"; }

            // the current core, so it is seen at once
            var now = CoreCatalog.Find(console, slot, current);
            var head = new ToolStripMenuItem("Current: " + (now != null ? Short(now) + Where(now) : current)) { Font = bold, Enabled = false };
            if (now != null) head.ToolTipText = console != ConsoleKind.Nes ? CoreCatalog.Tip(console, slot, now) : now.Label;
            menu.DropDownItems.Add(head);

            // core presets (2026-12-20): all three slots in one click. Low-power = the NES's cheap set (BAT_NOFR / NOFR / FIX); other consoles keep their stock cores. Lite has the same rows.
            var presets = new ToolStripMenuItem("Preset");
            string cpuNow = console == ConsoleKind.Nes ? config.SelectedCpuCore : SelectedCore(console, CoreSlot.Cpu);
            string ppuNow = console == ConsoleKind.Nes ? config.SelectedPpuCore : SelectedCore(console, CoreSlot.Ppu);
            string apuNow = console == ConsoleKind.Nes ? config.SelectedApuCore : SelectedCore(console, CoreSlot.Apu);
            string? presetNow = CorePresets.Match(console, cpuNow, ppuNow, apuNow);
            foreach (var p in CorePresets.All)
            {
                string preset = p;
                var c = CorePresets.Cores(console, preset);
                bool ok = console != ConsoleKind.Nes || (IsCpuCoreUnlocked(c.Cpu, progressionSave) && IsPpuCoreUnlocked(c.Ppu, progressionSave) && IsApuCoreUnlocked(c.Apu, progressionSave));
                presets.DropDownItems.Add(new ToolStripMenuItem(ok ? preset : preset + " [Locked]", null, (s, e) => ApplyCorePreset(console, preset)) { Checked = preset == presetNow, Enabled = ok, ToolTipText = CorePresets.Tip(preset) });
            }
            menu.DropDownItems.Add(presets);

            // its enhancements: the current chip's enhanced chips (off = the stock chip), greyed out when it has none
            var enhancements = new ToolStripMenuItem("Enhancements");
            var baseOpt = CoreCatalog.Find(console, slot, currentBase);
            var variants = CoreCatalog.EnhancementsOf(console, slot, currentBase);
            if (baseOpt != null && variants.Count > 0)
            {
                enhancements.DropDownItems.Add(Entry(baseOpt, "Off (the stock chip)", current.Equals(currentBase, StringComparison.OrdinalIgnoreCase)));
                foreach (var v in variants) enhancements.DropDownItems.Add(Entry(v, Short(v) + (variants.Count > 1 ? Where(v) : ""), current.Equals(v.Id, StringComparison.OrdinalIgnoreCase)));
            }
            // the Game Boy look's two lightness inversions (also in Console > Game Boy look) belong to the picture they change: a Game Boy picture of another console's game, or another
            // console's picture of a Game Boy game. Both are off by default: the pictures are upright (Workshop --enhanced-test --only invert).
            bool gbCross = slot == CoreSlot.Ppu && (Consoles.IsGameBoy(console) ? !current.Equals("GB", StringComparison.OrdinalIgnoreCase) : CoreCatalog.IsGameBoyPicture(console, current));
            if (gbCross)
            {
                if (enhancements.DropDownItems.Count > 0) enhancements.DropDownItems.Add(new ToolStripSeparator());
                enhancements.DropDownItems.Add(new ToolStripMenuItem("Invert background lightness", null, (s, e) => { SetGbLook(null, !config.GbInvertBackground, null); UpdateCoresMenus(); }) { Checked = config.GbInvertBackground, ToolTipText = "Off by default (upright: light stays light). Light and dark of the background swapped." });
                enhancements.DropDownItems.Add(new ToolStripMenuItem("Invert sprite lightness", null, (s, e) => { SetGbLook(null, null, !config.GbInvertSprites); UpdateCoresMenus(); }) { Checked = config.GbInvertSprites, ToolTipText = "Off by default (upright: light stays light). Light and dark of the sprites swapped." });
            }
            if (enhancements.DropDownItems.Count == 0) { enhancements.Enabled = false; enhancements.Text = "Enhancements (none for this chip)"; }
            menu.DropDownItems.Add(enhancements);

            // recent and starred cores (the user's pick D, 2026-11-01): one click back to a favourite
            var known = CoreCatalog.Options(console, slot);
            CoreOption? Known(string id) => known.FirstOrDefault(o => o.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            var recents = Recents().Where(id => !id.Equals(current, StringComparison.OrdinalIgnoreCase)).Select(Known).OfType<CoreOption>().Take(4).ToList();
            var stars = Stars().Select(Known).OfType<CoreOption>().ToList();
            menu.DropDownItems.Add(new ToolStripSeparator());
            menu.DropDownItems.Add(new ToolStripMenuItem("Recent") { Enabled = false, Font = bold });
            if (recents.Count == 0) menu.DropDownItems.Add(new ToolStripMenuItem("(the cores you switch to appear here)") { Enabled = false, Padding = new Padding(8, 0, 0, 0) });
            foreach (var o in recents) { var it = Entry(o, Short(o) + Where(o), false); it.Padding = new Padding(8, 0, 0, 0); menu.DropDownItems.Add(it); }
            menu.DropDownItems.Add(new ToolStripMenuItem("Starred") { Enabled = false, Font = bold });
            foreach (var o in stars) { var it = Entry(o, Short(o) + Where(o), o.Id.Equals(current, StringComparison.OrdinalIgnoreCase)); it.Padding = new Padding(8, 0, 0, 0); menu.DropDownItems.Add(it); }
            bool starred = stars.Any(o => o.Id.Equals(current, StringComparison.OrdinalIgnoreCase));
            menu.DropDownItems.Add(new ToolStripMenuItem(starred ? "☆ Unstar the current core" : "★ Star the current core", null, (s, e) =>
            {
                Helpers.ConfigHelper.Update(config, c =>
                {
                    var l = c.CoreStars.TryGetValue(listKey, out var x) ? x : new List<string>();
                    if (l.RemoveAll(i => i.Equals(current, StringComparison.OrdinalIgnoreCase)) == 0) l.Add(current);
                    c.CoreStars[listKey] = l;
                });
                UpdateCoresMenus();
            }) { Padding = new Padding(8, 0, 0, 0) });

            // change core to: one submenu per console
            menu.DropDownItems.Add(new ToolStripSeparator());
            menu.DropDownItems.Add(new ToolStripMenuItem("Change core to:") { Enabled = false, Font = bold });
            foreach (var (name, entries) in CoreCatalog.MenuConsoles(console, slot))
            {
                string title = name == "Master System" ? "Master System / Game Gear" : name;
                var sub = new ToolStripMenuItem(title) { Checked = entries.Any(o => o.Id.Equals(currentBase, StringComparison.OrdinalIgnoreCase)) };
                var parts = new[]
                {
                    ("Best", entries.Where(o => o.Grade != CoreGrade.Other).ToList()),
                    ("Ported from other emulators", entries.Where(o => o.Grade == CoreGrade.Other && CoreCatalog.IsPorted(o.Id)).ToList()),
                    ("More", entries.Where(o => o.Grade == CoreGrade.Other && !CoreCatalog.IsPorted(o.Id)).ToList()),
                }.Where(p => p.Item2.Count > 0).ToList();
                foreach (var (heading, list) in parts)
                {
                    if (parts.Count > 1)
                    {
                        if (sub.DropDownItems.Count > 0) sub.DropDownItems.Add(new ToolStripSeparator());
                        sub.DropDownItems.Add(new ToolStripMenuItem(heading) { Enabled = false, Font = bold });
                    }
                    foreach (var opt in list)
                    {
                        if (!Unlocked(opt.Id) && !config.ShowLockedItems) continue;
                        var item = Entry(opt, Short(opt), opt.Id.Equals(currentBase, StringComparison.OrdinalIgnoreCase));
                        if (parts.Count > 1) item.Padding = new Padding(8, 0, 0, 0);
                        if (CoreCatalog.EnhancementsOf(console, slot, opt.Id).Count > 0) item.Text += "  +";
                        sub.DropDownItems.Add(item);
                    }
                }
                if (sub.DropDownItems.Count > 0) menu.DropDownItems.Add(sub);
            }
            menu.DropDownOpening -= BeginOverlayPreviewForMenu;
            menu.DropDownOpening += BeginOverlayPreviewForMenu;
            menu.DropDownClosed -= EndOverlayPreviewForMenu;
            menu.DropDownClosed += EndOverlayPreviewForMenu;
        }
    }
}
