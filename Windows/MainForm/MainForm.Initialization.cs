using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using System.Threading.Tasks;
using BrokenNes;
using BrokenNes.CorruptorModels;
using NesEmulator;
using NesEmulator.Shaders;
using BrokenNes.Windows.Rendering;
using BrokenNes.Windows.WebApi;
using PngPayloadEmbedding;
using System.Text;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Web.WebView2.Core;

namespace BrokenNes.Windows
{
    public partial class MainForm
    {
        /// <summary>
        /// Null while the local Web API is healthy; otherwise the reason the last start attempt
        /// failed. The API staying down is non-fatal, but it must never silently look like success.
        /// </summary>
        private string? webApiStartFailure;

        public MainForm()
        {
            try
            {
                Console.WriteLine("MainForm constructor starting...");
                InitializeComponent();
                Console.WriteLine("InitializeComponent completed");
                
                // Load config first so settings are available for emulator initialization
                LoadConfig();
                Console.WriteLine("LoadConfig completed");
            
            // Apply profiling configuration
            PerformanceProfiler.Enabled = config.ProfilingEnabled;
            
                // Setup key mappings after config is loaded
                SetupKeyMapping();
                Console.WriteLine("SetupKeyMapping completed");
                
                // Finally initialize and start emulator
                InitializeEmulator();
                Console.WriteLine("InitializeEmulator completed");
                
                Console.WriteLine("MainForm constructor completed successfully");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"MainForm constructor exception: {ex}");
                MessageBox.Show($"Error initializing MainForm:\n\n{ex.Message}\n\nStack Trace:\n{ex.StackTrace}",
                    "Initialization Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                throw;
            }
        }


        private void InitializeComponent()
        {
            this.Text = "BrokenNes 2";
            Console.WriteLine("BrokenNes 2 - Windows");
            this.ClientSize = new Size(1280, 720);
            this.MinimumSize = new Size(1280, 720);
            this.StartPosition = FormStartPosition.CenterScreen;
            this.KeyPreview = true;
            this.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
            this.AllowDrop = true;
            this.DragEnter += MainForm_DragEnter;
            this.DragDrop += MainForm_DragDrop;
            this.Resize += MainForm_Resize;
            this.Activated += (_, _) => isMainWindowFocused = true;
            this.Deactivate += (_, _) => isMainWindowFocused = false;
            InstallPcKeyboard();   // the x86 PC's real keyboard (MainForm.X86Keyboard.cs): idle unless an x86 session runs
            
            // Create menu bar
            var menuStrip = new MenuStrip { ShowItemToolTips = true };     // a MenuStrip shows no item tooltips unless asked: the core menus carry one each (what the part is and what it costs)

            // Emulator menu (merged File and Emulation)
            var emulatorMenu = new ToolStripMenuItem("&Emulator");
            
            var loadRomItem = new ToolStripMenuItem("&Load Rom...", null, LoadRom_Click);
            loadRomItem.ShortcutKeys = Keys.Control | Keys.O;
            emulatorMenu.DropDownItems.Add(loadRomItem);
            if (NesEmulator.Systems.Consoles.IsAvailable(NesEmulator.Systems.ConsoleKind.Pc))
                emulatorMenu.DropDownItems.Add(new ToolStripMenuItem("Open game &package (.n98)...", null, OpenN98_Click));   // nano98: a Windows 98 game, booted straight into the game
            if (NesEmulator.Systems.Consoles.IsAvailable(NesEmulator.Systems.ConsoleKind.Pc))
                emulatorMenu.DropDownItems.Add(new ToolStripMenuItem("&Install a Windows game...", null, (_, _) => OpenN98InstallWizard()));   // nano98: your game disc -> a .n98 (MainForm.N98Install.cs)
            if (NesEmulator.Systems.Consoles.IsAvailable(NesEmulator.Systems.ConsoleKind.Pc))
            {
                var games = new ToolStripMenuItem("Windows 98 &games");   // nano98: recent packages + the packages folder
                games.DropDownItems.Add(new ToolStripMenuItem("(none)") { Enabled = false });
                games.DropDownOpening += (_, _) => FillN98Menu(games);
                emulatorMenu.DropDownItems.Add(games);
            }
            
            var closeRomItem = new ToolStripMenuItem("&Close Rom", null, CloseRom_Click);
            emulatorMenu.DropDownItems.Add(closeRomItem);
            
            emulatorMenu.DropDownItems.Add(new ToolStripSeparator());
            
            recentRomsMenu = new ToolStripMenuItem("Recent &Roms");
            emulatorMenu.DropDownItems.Add(recentRomsMenu);
            // Recent ROMs menu will be populated after LoadConfig() is called
            
            emulatorMenu.DropDownItems.Add(new ToolStripSeparator());
            
            var pauseResumeItem = new ToolStripMenuItem("&Pause/Resume", null, PauseResume_Click);
            emulatorMenu.DropDownItems.Add(pauseResumeItem);
            
            var resetItem = new ToolStripMenuItem("&Reset Emulator", null, ResetEmulator_Click);
            resetItem.ShortcutKeys = Keys.Control | Keys.R;
            emulatorMenu.DropDownItems.Add(resetItem);
            
            emulatorMenu.DropDownItems.Add(new ToolStripSeparator());
            
            var quickLoadItem = new ToolStripMenuItem("Quick Load State", null, QuickLoadState_Click);
            quickLoadItem.ShortcutKeys = Keys.F5;
            emulatorMenu.DropDownItems.Add(quickLoadItem);
            
            var quickSaveItem = new ToolStripMenuItem("Quick Save State", null, QuickSaveState_Click);
            quickSaveItem.ShortcutKeys = Keys.F7;
            emulatorMenu.DropDownItems.Add(quickSaveItem);
            
            emulatorMenu.DropDownItems.Add(new ToolStripSeparator());
            
            var loadStateItem = new ToolStripMenuItem("Load State...", null, LoadStateFromFile_Click);
            loadStateItem.ShortcutKeys = Keys.Control | Keys.Shift | Keys.L;
            emulatorMenu.DropDownItems.Add(loadStateItem);
            
            var saveStateItem = new ToolStripMenuItem("Save State...", null, SaveStateToFile_Click);
            saveStateItem.ShortcutKeys = Keys.Control | Keys.Shift | Keys.S;
            emulatorMenu.DropDownItems.Add(saveStateItem);
            // WideMess Virtual: a web game has no machine state - the state items are greyed out with the reason (MainForm.WideMessVirtual.cs)
            emulatorMenu.DropDownOpening += (_, _) =>
            {
                bool virt = session is Virtual.VirtualCartSession;
                foreach (var it in new[] { quickLoadItem, quickSaveItem, loadStateItem, saveStateItem })
                {
                    it.Enabled = !virt;
                    it.ToolTipText = virt ? Virtual.VirtualCartSession.NoMachineReason : null;
                }
            };

            emulatorMenu.DropDownItems.Add(new ToolStripSeparator());

            var screenshotItem = new ToolStripMenuItem("Take Screenshot", null, TakeScreenshot_Click);
            screenshotItem.ShortcutKeys = Keys.F12;
            emulatorMenu.DropDownItems.Add(screenshotItem);
            AddBugCaptureMenu(emulatorMenu);
            AddDebugPortMenu(emulatorMenu);   // the BrokenDev debug port (D7): homebrew prints, asserts, timers
            AddDebugWindowsMenu(emulatorMenu);   // the BrokenDev debug windows (D8): debugger, memory, ...
            AddExtractMenu(emulatorMenu);        // instrument extraction: a channel's next note as a BrokenNes2 preset

            var openFolderItem = new ToolStripMenuItem("Open Emulator Folder", null, OpenEmulatorFolder_Click);
            emulatorMenu.DropDownItems.Add(openFolderItem);
            
            emulatorMenu.DropDownItems.Add(new ToolStripSeparator());
            
            var exitItem = new ToolStripMenuItem("E&xit", null, (s, e) =>
            {
                // This is the ONLY clean-exit path in the whole app (nothing else calls
                // Application.Exit / Environment.Exit / Form.Close), so if the process ever ends
                // with exit code 0 and no exception, it came through here. Record the stack before
                // the message loop is torn down.
                Diagnostics.ShutdownDiagnostics.LogWithStack("Emulator > Exit menu item invoked -> Application.Exit()");
                Application.Exit();
            });
            exitItem.ShortcutKeys = Keys.Alt | Keys.F4;
            emulatorMenu.DropDownItems.Add(exitItem);
            
            menuStrip.Items.Add(emulatorMenu);
            
            // Config menu
            configMenu = new ToolStripMenuItem("&Config");
            
            // Display submenu
            var displayMenu = new ToolStripMenuItem("&Display");
            
            var pixelPerfectItem = new ToolStripMenuItem("Force Pixel Perfect", null, TogglePixelPerfect_Click);
            pixelPerfectItem.CheckOnClick = true;
            displayMenu.DropDownItems.Add(pixelPerfectItem);
            
            var nativeAspectItem = new ToolStripMenuItem("Force Native Aspect Ratio", null, ToggleNativeAspect_Click);
            nativeAspectItem.CheckOnClick = true;
            displayMenu.DropDownItems.Add(nativeAspectItem);
            
            var nearestNeighborItem = new ToolStripMenuItem("Scaling Nearest Neighbor", null, ToggleNearestNeighbor_Click);
            nearestNeighborItem.CheckOnClick = true;
            displayMenu.DropDownItems.Add(nearestNeighborItem);
            
            displayMenu.DropDownItems.Add(new ToolStripSeparator());
            
            var zoom1xItem = new ToolStripMenuItem("Resize Zoom 1x", null, (s, e) => SetWindowZoom(1));
            displayMenu.DropDownItems.Add(zoom1xItem);
            
            var zoom2xItem = new ToolStripMenuItem("Resize Zoom 2x", null, (s, e) => SetWindowZoom(2));
            displayMenu.DropDownItems.Add(zoom2xItem);
            
            var zoom4xItem = new ToolStripMenuItem("Resize Zoom 4x", null, (s, e) => SetWindowZoom(4));
            displayMenu.DropDownItems.Add(zoom4xItem);
            
            displayMenu.DropDownItems.Add(new ToolStripSeparator());
            
            var fullScreenItem = new ToolStripMenuItem("Full Screen", null, (s, e) => ToggleFullscreen());
            fullScreenItem.ShortcutKeys = Keys.Alt | Keys.Enter;
            displayMenu.DropDownItems.Add(fullScreenItem);
            
            var hideMenuBarItem = new ToolStripMenuItem("Hide Menu Bar in Full Screen", null, ToggleHideMenuBar_Click);
            hideMenuBarItem.CheckOnClick = true;
            displayMenu.DropDownItems.Add(hideMenuBarItem);
            
            // VSync option (DirectX only)
            if (useDirectX)
            {
                var vsyncItem = new ToolStripMenuItem("V-Sync", null, ToggleVSync_Click);
                vsyncItem.CheckOnClick = true;
                displayMenu.DropDownItems.Add(vsyncItem);
            }
            
            configMenu.DropDownItems.Add(displayMenu);
            
            // Sound submenu
            var soundMenu = new ToolStripMenuItem("&Sound");
            
            // Sound channels submenu
            var channelsMenu = new ToolStripMenuItem("Sound Channels");
            
            var square1Item = new ToolStripMenuItem("Square 1", null, (s, e) => ToggleSoundChannel(0));
            square1Item.CheckOnClick = true;
            channelsMenu.DropDownItems.Add(square1Item);
            
            var square2Item = new ToolStripMenuItem("Square 2", null, (s, e) => ToggleSoundChannel(1));
            square2Item.CheckOnClick = true;
            channelsMenu.DropDownItems.Add(square2Item);
            
            var triangleItem = new ToolStripMenuItem("Triangle", null, (s, e) => ToggleSoundChannel(2));
            triangleItem.CheckOnClick = true;
            channelsMenu.DropDownItems.Add(triangleItem);
            
            var noiseItem = new ToolStripMenuItem("Noise", null, (s, e) => ToggleSoundChannel(3));
            noiseItem.CheckOnClick = true;
            channelsMenu.DropDownItems.Add(noiseItem);
            
            var dmcItem = new ToolStripMenuItem("DMC", null, (s, e) => ToggleSoundChannel(4));
            dmcItem.CheckOnClick = true;
            channelsMenu.DropDownItems.Add(dmcItem);
            
            soundMenu.DropDownItems.Add(channelsMenu);
            
            // Sound quality submenu
            var qualityMenu = new ToolStripMenuItem("Sound Quality (Affects CPU Speed)");
            
            var quality22050Item = new ToolStripMenuItem("22050 Hz (Low)", null, (s, e) => SetSoundQuality(22050));
            qualityMenu.DropDownItems.Add(quality22050Item);
            
            var quality44100Item = new ToolStripMenuItem("44100 Hz (Standard)", null, (s, e) => SetSoundQuality(44100));
            qualityMenu.DropDownItems.Add(quality44100Item);
            
            var quality48000Item = new ToolStripMenuItem("48000 Hz (High)", null, (s, e) => SetSoundQuality(48000));
            qualityMenu.DropDownItems.Add(quality48000Item);
            
            soundMenu.DropDownItems.Add(qualityMenu);
            
            // Sound buffer submenu
            var bufferMenu = new ToolStripMenuItem("Sound Buffer");
            
            var buffer512Item = new ToolStripMenuItem("512 samples (Lowest Latency)", null, (s, e) => SetSoundBuffer(512));
            bufferMenu.DropDownItems.Add(buffer512Item);
            
            var buffer1024Item = new ToolStripMenuItem("1024 samples (Low Latency)", null, (s, e) => SetSoundBuffer(1024));
            bufferMenu.DropDownItems.Add(buffer1024Item);
            
            var buffer2048Item = new ToolStripMenuItem("2048 samples (Normal)", null, (s, e) => SetSoundBuffer(2048));
            bufferMenu.DropDownItems.Add(buffer2048Item);
            
            var buffer4096Item = new ToolStripMenuItem("4096 samples (Stable)", null, (s, e) => SetSoundBuffer(4096));
            bufferMenu.DropDownItems.Add(buffer4096Item);
            
            soundMenu.DropDownItems.Add(bufferMenu);
            
            configMenu.DropDownItems.Add(soundMenu);
            
            // Controllers submenu
            var controllersMenu = new ToolStripMenuItem("&Controllers");
            
            var player1Menu = new ToolStripMenuItem("Player 1 Configuration...", null, (s, e) => OpenControllerConfig(1));
            controllersMenu.DropDownItems.Add(player1Menu);
            
            var player2Menu = new ToolStripMenuItem("Player 2 Configuration...", null, (s, e) => OpenControllerConfig(2));
            controllersMenu.DropDownItems.Add(player2Menu);

            controllersMenu.DropDownItems.Add(new ToolStripSeparator());

            var acceptBackgroundInputItem = new ToolStripMenuItem("Accept Background Input", null, ToggleAcceptBackgroundInput_Click);
            acceptBackgroundInputItem.CheckOnClick = true;
            controllersMenu.DropDownItems.Add(acceptBackgroundInputItem);
            
            configMenu.DropDownItems.Add(controllersMenu);
            
            // Background submenu - automatically populated via reflection
            backgroundMenu = new ToolStripMenuItem("&Backgrounds");
            RebuildBackgroundMenu();
            backgroundMenu.DropDownOpening += (s, e) => RebuildBackgroundMenu();
            
            configMenu.DropDownItems.Add(backgroundMenu);
            
            // Null Provider submenu - automatically populated via reflection
            nullProviderMenu = new ToolStripMenuItem("&Null Providers (Test ROM)");
            RebuildNullProviderMenu();
            nullProviderMenu.DropDownOpening += (s, e) => RebuildNullProviderMenu();
            
            configMenu.DropDownItems.Add(nullProviderMenu);
            
            // Visual effects for backgrounds
            var backgroundEffectsMenu = new ToolStripMenuItem("Background &Effects");
            
            var scanlinesItem = new ToolStripMenuItem("Render Scanlines", null, ToggleScanlines_Click);
            scanlinesItem.CheckOnClick = true;
            backgroundEffectsMenu.DropDownItems.Add(scanlinesItem);
            
            var shadowItem = new ToolStripMenuItem("Render Viewport Shadow", null, ToggleViewportShadow_Click);
            shadowItem.CheckOnClick = true;
            backgroundEffectsMenu.DropDownItems.Add(shadowItem);
            
            configMenu.DropDownItems.Add(backgroundEffectsMenu);
            
            // Emulation Speed submenu
            var emulationSpeedMenu = new ToolStripMenuItem("Emulation &Speed");
            
            var noSpeedLimitItem = new ToolStripMenuItem("No Speed Limit", null, ToggleNoSpeedLimit_Click);
            noSpeedLimitItem.CheckOnClick = true;
            emulationSpeedMenu.DropDownItems.Add(noSpeedLimitItem);
            
            var speedControlItem = new ToolStripMenuItem("Speed Control...", null, OpenSpeedControl_Click);
            emulationSpeedMenu.DropDownItems.Add(speedControlItem);

            emulationSpeedMenu.DropDownItems.Add(new ToolStripSeparator());
            var ntscAccurateItem = new ToolStripMenuItem("NTSC-Accurate Frame Timing", null, ToggleNtscAccurateFrameRate_Click);
            ntscAccurateItem.CheckOnClick = true;
            ntscAccurateItem.ToolTipText = "Emulate NTSC's true 60.0988fps frame length (29780.5 CPU cycles) "
                + "instead of an exact 60.000fps (29829.55). More accurate; off by default because the "
                + "benchmarks and AccuracyCoin are calibrated against the exact-60 baseline.";
            emulationSpeedMenu.DropDownItems.Add(ntscAccurateItem);
            
            configMenu.DropDownItems.Add(emulationSpeedMenu);
            
            // Emulator Behaviors submenu
            var emulatorBehaviorsMenu = new ToolStripMenuItem("Emulator &Behaviors");
            
            var bootToEmulatorItem = new ToolStripMenuItem("Boot to Emulator", null, ToggleBootToEmulator_Click);
            bootToEmulatorItem.CheckOnClick = true;
            emulatorBehaviorsMenu.DropDownItems.Add(bootToEmulatorItem);
            
            // Crash Behavior submenu (moved here)
            var crashBehaviorMenu = new ToolStripMenuItem("C&rash Behavior");
            
            var redScreenItem = new ToolStripMenuItem("Red Screen", null, (s, e) => SetCrashBehavior("RedScreen"));
            redScreenItem.Tag = "RedScreen";
            crashBehaviorMenu.DropDownItems.Add(redScreenItem);
            
            var ignoreErrorsItem = new ToolStripMenuItem("Ignore Errors", null, (s, e) => SetCrashBehavior("IgnoreErrors"));
            ignoreErrorsItem.Tag = "IgnoreErrors";
            crashBehaviorMenu.DropDownItems.Add(ignoreErrorsItem);
            
            var imagineFixItem = new ToolStripMenuItem("Imagine Fix", null, (s, e) => SetCrashBehavior("ImagineFix"));
            imagineFixItem.Tag = "ImagineFix";
            crashBehaviorMenu.DropDownItems.Add(imagineFixItem);
            crashBehaviorMenu.DropDownOpening += (s, e) => UpdateConfigMenus();
            
            emulatorBehaviorsMenu.DropDownItems.Add(crashBehaviorMenu);
            
            var showFpsItem = new ToolStripMenuItem("Show FPS and Input", null, ToggleShowFps_Click);
            showFpsItem.CheckOnClick = true;
            emulatorBehaviorsMenu.DropDownItems.Add(showFpsItem);
            
            configMenu.DropDownItems.Add(emulatorBehaviorsMenu);

            configMenu.DropDownItems.Add(BuildSynthesizerMenu());

            // Debug Tools submenu
            var debugToolsMenu = new ToolStripMenuItem("&Debug Tools");
            
            var startProfilingItem = new ToolStripMenuItem("Start Profiling Performance", null, ToggleProfiling_Click);
            startProfilingItem.CheckOnClick = true;
            debugToolsMenu.DropDownItems.Add(startProfilingItem);
            
            var autoScrambleItem = new ToolStripMenuItem("Auto-Scramble Cores (Testing)", null, ToggleAutoScrambleCores_Click);
            autoScrambleItem.CheckOnClick = true;
            debugToolsMenu.DropDownItems.Add(autoScrambleItem);
            
            var showConsoleItem = new ToolStripMenuItem("Show Console", null, ToggleShowConsole_Click);
            showConsoleItem.CheckOnClick = true;
            debugToolsMenu.DropDownItems.Add(showConsoleItem);
            
            var showWebmodulesMenuItem = new ToolStripMenuItem("Show Webmodules Menu", null, ToggleShowWebmodulesMenu_Click);
            showWebmodulesMenuItem.CheckOnClick = true;
            debugToolsMenu.DropDownItems.Add(showWebmodulesMenuItem);

            var webmoduleSavestateShortcutsItem = new ToolStripMenuItem("Enable webmodule O/P savestate shortcuts", null, ToggleWebmoduleSavestateDebugShortcuts_Click);
            webmoduleSavestateShortcutsItem.CheckOnClick = true;
            debugToolsMenu.DropDownItems.Add(webmoduleSavestateShortcutsItem);
            
            configMenu.DropDownItems.Add(debugToolsMenu);
            
            menuStrip.Items.Add(configMenu);

            // Tools & Activities menu
            toolsMenu = new ToolStripMenuItem("&Tools && Activities");
            RebuildToolsMenu();
            
            menuStrip.Items.Add(toolsMenu);
            
            // Handle menu opening to dynamically add exit option for current tool/activity
            toolsMenu.DropDownOpening += (s, e) =>
            {
                RebuildToolsMenu();
            };
            
            // Webmodules menu for view modes
            webModulesMenu = new ToolStripMenuItem("&Webmodules");
            RebuildWebModulesMenu();
            webModulesMenu.DropDownOpening += (s, e) => RebuildWebModulesMenu();
            
            menuStrip.Items.Add(webModulesMenu);
            
            // Core selection menus: SHADER, APU, CPU, PPU
            shaderMenu = new ToolStripMenuItem("&SHADER");
            menuStrip.Items.Add(shaderMenu);

            apuMenu = new ToolStripMenuItem("&APU");
            menuStrip.Items.Add(apuMenu);

            cpuMenu = new ToolStripMenuItem("&CPU");
            menuStrip.Items.Add(cpuMenu);

            ppuMenu = new ToolStripMenuItem("&PPU");
            menuStrip.Items.Add(ppuMenu);
            
            // Help menu
            var helpMenu = new ToolStripMenuItem("&Help");
            
            var aboutItem = new ToolStripMenuItem("&About", null, About_Click);
            helpMenu.DropDownItems.Add(aboutItem);
            AddReportProblemMenu(helpMenu);
            
            menuStrip.Items.Add(helpMenu);

            // BrokenNes 2: the emulator comes first. Console picks NES / SNES / Game Boy / Game Boy Color, and the core
            // menus follow it; the BrokenNes 1 campaign (Deck Builder) moves to Legacy.
            var legacyMenu = BuildLegacyMenu();
            var consoleMenuItem = BuildConsoleMenu();
            menuStrip.Items.Clear();
            menuStrip.Items.AddRange(new ToolStripItem[] { emulatorMenu, consoleMenuItem, cpuMenu, ppuMenu, apuMenu, shaderMenu, configMenu, toolsMenu, webModulesMenu, legacyMenu, helpMenu, BuildVolumeMenu(menuStrip) });
            // BrokenDev (developer-only): present only when switched on, so the menu bar of a normal install is unchanged.
            if (BuildBrokenDevMenu() is { } brokenDevMenu) menuStrip.Items.Insert(menuStrip.Items.IndexOf(helpMenu), brokenDevMenu);
            
            AddTimeflowMark(menuStrip);   // Timeflow's REC mark (shown only while recording)
            // the shared menu tree (Lite renders the same one): name every item by its model id, add the model's items the desktop lacks (greyed)
            RegisterMenuModelHandlers();
            MenuModelBinder.Bind(menuStrip);
            WebApi.WebApiServer.MenuDump = () => MenuModelBinder.Dump(menuStrip);
            this.MainMenuStrip = menuStrip;
            this.Controls.Add(menuStrip);

            // Diagnostics: the silent-process-death investigation needs to know exactly when the
            // MenuStrip takes the keyboard, because a keystroke that reaches an open dropdown is
            // interpreted as a mnemonic (and "E&xit" answers to a bare "x") instead of as gameplay
            // input. Cheap to leave in - these events fire only on real menu interaction.
            menuStrip.MenuActivate += (_, _) =>
                Diagnostics.ShutdownDiagnostics.Log("MenuStrip.MenuActivate - the menu bar now owns the keyboard");
            menuStrip.MenuDeactivate += (_, _) =>
                Diagnostics.ShutdownDiagnostics.Log("MenuStrip.MenuDeactivate - keyboard released back to the app");
            foreach (ToolStripItem topLevel in menuStrip.Items)
            {
                if (topLevel is ToolStripMenuItem tsmi)
                {
                    var name = tsmi.Text;
                    tsmi.DropDownOpened += (_, _) =>
                        Diagnostics.ShutdownDiagnostics.Log($"Menu dropdown OPENED: '{name}'");
                    tsmi.DropDownClosed += (_, _) =>
                        Diagnostics.ShutdownDiagnostics.Log($"Menu dropdown closed: '{name}'");
                }
            }

            if (Diagnostics.ShutdownDiagnostics.VerboseInput)
            {
                Application.AddMessageFilter(new Diagnostics.InputTraceFilter(this));
                Diagnostics.ShutdownDiagnostics.Log("InputTraceFilter installed (BROKENNES_DIAG set)");
            }


            // Create display panel - positioned below menu bar
            displayPanel = new Panel
            {
                BackColor = Color.Black,
                Location = new Point(0, menuStrip.Height),
                Size = new Size(this.ClientSize.Width, this.ClientSize.Height - menuStrip.Height)
            };
            
            // Add double-click handler for fullscreen toggle (fallback if DirectX not used)
            displayPanel.DoubleClick += (s, e) => ToggleFullscreen();
            
            this.Controls.Add(displayPanel);
            
            // Initialize WebView2
            try
            {
                // Reuse existing WebView2 instance whenever possible
                if (webView != null && !webView.IsDisposed)
                {
                    // Ensure it is in the controls collection
                    if (!this.Controls.Contains(webView))
                    {
                        this.Controls.Add(webView);
                    }
                }
                else
                {
                    // If we have a reference but it's disposed or null, create a new one
                    // Note: If webView was not null, we are replacing the reference. 
                    // The previous object is either disposed (per check) or we should ensure we don't leak.
                    
                    // Explicitly null out old reference if it existed (though we know it's unusable)
                    if (webView != null)
                    {
                         webView.Dispose(); // Safety dispose
                         webView = null;
                    }

                    webView = Helpers.WebViewHelper.CreateWebView(this);
                    
                    // Initialize WebView2 asynchronously on UI thread (don't await to avoid blocking constructor)
                    _ = InitializeWebView2Async();
                }
            }
            catch (Exception ex)
            {
                // Advisory only - non-blocking so startup cannot be gated on a dialog.
                ShowAdvisoryWarning($"Failed to initialize WebView2: {ex.Message}", "Warning");
            }

            // Create DirectX renderer for hardware-accelerated rendering
            try
            {
                dxRenderer = new NesDirectXRenderer
                {
                    Dock = DockStyle.Fill,
                    BackColor = Color.Black
                };
                
                // Add double-click handler for fullscreen toggle
                dxRenderer.DoubleClick += (s, e) => { if (!PointerGameRunning && !pcMouseCaptured) ToggleFullscreen(); };   // a WideMess game's pointer owns the picture's clicks
                HookWmsPointer(dxRenderer);
                HookPcMouse(dxRenderer);      // the x86 PC's PS/2 mouse (MainForm.X86Mouse.cs)   // the WideMess pointer port (MainForm.WmsPointer.cs)
                
                displayPanel.Controls.Add(dxRenderer);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to initialize DirectX renderer: {ex.Message}\nFalling back to software rendering.", 
                    "Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                useDirectX = false;
            }
            
            // Handle keyboard input
            this.KeyDown += MainForm_KeyDown;
            this.KeyUp += MainForm_KeyUp;
        }

        /// <summary>
        /// Set BROKENNES_NO_DIALOGS=1 to suppress advisory pop-ups entirely (unattended/automated
        /// runs). The warning text is still written to the console either way.
        /// </summary>
        private static bool SuppressAdvisoryDialogs
        {
            get
            {
                var value = Environment.GetEnvironmentVariable("BROKENNES_NO_DIALOGS");
                return !string.IsNullOrEmpty(value)
                    && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));
            }
        }

        /// <summary>
        /// Shows an advisory warning WITHOUT blocking startup or the WinForms message loop.
        ///
        /// These warnings (no audio device, DirectX unavailable, WebView2 unavailable) are purely
        /// informational - the emulator runs fine without those subsystems. Showing them as modal
        /// MessageBoxes on the UI thread during construction froze the whole process behind them,
        /// including the local Web API control surface, until a human clicked OK. On a machine with
        /// no audio device that happened on every single launch, which made unattended startup
        /// impossible. The message is still shown to the user; it just runs on its own STA thread
        /// so the main thread never waits for it.
        /// </summary>
        private static void ShowAdvisoryWarning(string message, string caption)
        {
            Console.WriteLine($"[Advisory] {caption}: {message.Replace('\r', ' ').Replace('\n', ' ')}");

            if (SuppressAdvisoryDialogs)
            {
                return;
            }

            try
            {
                var thread = new Thread(() =>
                {
                    try
                    {
                        MessageBox.Show(message, caption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[Advisory] Dialog '{caption}' failed to display: {ex.Message}");
                    }
                })
                {
                    IsBackground = true,
                    Name = "Advisory Dialog"
                };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Advisory] Could not display '{caption}': {ex.Message}");
            }
        }

        private void InitializeEmulator()
        {
            // Start the local Web API FIRST, before anything that can put a dialog on screen or
            // otherwise stall the UI thread. The API is the process's control surface: an
            // automated harness has to be able to reach /api/health to bootstrap itself, and it
            // cannot click "OK" on an advisory box. Nothing below this line is a prerequisite for
            // the API - it handles a null NES and can be told to load a ROM.
            _ = EnsureWebApiServerRunningAsync();

            // Initialize the framebuffers (double buffering)
            frameBuffer = new DirectBitmap(NES_WIDTH, NES_HEIGHT);
            backBuffer = new DirectBitmap(NES_WIDTH, NES_HEIGHT);
            
            // Initialize DirectX renderer if available
            if (useDirectX && dxRenderer != null)
            {
                EnsureUnlockedProgressionSelections();

                // Apply VSync setting from config
                dxRenderer.EnableVSync = config.EnableVSync;
                
                try
                {
                    dxRenderer.Initialize(NES_WIDTH, NES_HEIGHT);
                    NesShaderControl.Initialize(dxRenderer);
                    
                    // Apply background setting from config
                    dxRenderer.SetBackground(config.SelectedBackground);
                    
                    // Apply background effects from config
                    dxRenderer.RenderScanlines = config.RenderScanlines;
                    dxRenderer.RenderViewportShadow = config.RenderViewportShadow;
                }
                catch (Exception ex)
                {
                    // Advisory only - non-blocking so the API/control surface stays reachable.
                    ShowAdvisoryWarning($"DirectX initialization failed: {ex.Message}\nFalling back to software rendering.",
                        "Warning");
                    useDirectX = false;
                }
            }
            
            // Initialize audio manager
            try
            {
                // No playback device is not an error: the manager runs silently and opens one when it appears (the title says so meanwhile).
                audioManager = new AudioManager(sampleRate: config.SoundQuality, channels: 1);
                WatchAudioDevice(audioManager);
                Console.WriteLine("AudioManager initialized successfully");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to initialize audio: {ex.Message}");
                // Advisory only - a machine with no audio device must still be able to boot
                // unattended, so this must never block the UI thread or the Web API.
                ShowAdvisoryWarning($"Audio initialization failed: {ex.Message}\n\nThe emulator will run without sound.",
                    "Audio Warning");
            }
            
            // Initialize high-level audio engine for music and SFX
            try
            {
                audioEngine = new AudioEngine();
                Console.WriteLine("AudioEngine initialized successfully");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to initialize audio engine: {ex.Message}");
            }
            
            // Initialize auto-scramble timer
            autoScrambleTimer = new System.Windows.Forms.Timer();
            autoScrambleTimer.Interval = 200; // 200ms (5 times per second)
            autoScrambleTimer.Tick += AutoScrambleTimer_Tick;
            
            // Start auto-scramble if enabled in config
            if (config.AutoScrambleCores)
            {
                autoScrambleTimer.Start();
            }
            
            // (The Web API server was already started at the top of this method, before any
            // subsystem that can raise a dialog.)

            // Load the default embedded ROM (but don't load Home yet - wait for WebView2)
            LoadEmbeddedRom(allowHomeWebModule: false);
            
            // If we need to load Home, do it after WebView2 is ready
            if (!config.BootToEmulator)
            {
                _ = LoadHomeWhenReadyAsync();
            }
        }
        
        private async Task LoadHomeWhenReadyAsync()
        {
            // Wait for WebView2 to be ready (up to 5 seconds)
            Console.WriteLine("[LoadHomeWhenReady] Waiting for WebView2 to initialize...");
            for (int i = 0; i < 50; i++) // 50 * 100ms = 5 seconds max
            {
                if (isWebViewInitialized || isWebViewInitializationFailed) break;
                await Task.Delay(100);
            }
            
            if (isWebViewInitialized)
            {
                // Also give the Web API a moment to bind, so the first page load already sees
                // THIS instance's window.BROKENNES_API_BASE rather than the legacy default
                // (which, with several instances running, would belong to a different process).
                for (int i = 0; i < 50; i++) // up to 5 seconds
                {
                    if (webApiServer?.IsRunning == true || webApiStartFailure != null) break;
                    await Task.Delay(100);
                }

                Console.WriteLine("[LoadHomeWhenReady] WebView2 ready, loading Home...");
                LoadHomeWebModule();
            }
            else if (isWebViewInitializationFailed)
            {
                Console.WriteLine("[LoadHomeWhenReady] WebView2 initialization failed; skipping Home auto-load.");
            }
            else
            {
                Console.WriteLine("[LoadHomeWhenReady] WebView2 failed to initialize in time");
                ShowAdvisoryWarning("WebView2 initialization took too long. You can manually switch to web modes from the menu.",
                    "Initialization Timeout");
            }
        }

        private void SetupKeyMapping()
        {
            keyMap.Clear();
            
            Console.WriteLine("Setting up key mappings from config:");
            
            // Get or create Player 1 controller config
            var p1Config = config.GetPlayerController(1);
            
            // Use new config system
            if (inputManager == null)
            {
                inputManager = new InputManager(SharpDX.XInput.UserIndex.One);
            }
            inputManager.SetKeyboardFocusProvider(() => config.AcceptBackgroundInput || isMainWindowFocused);
            inputManager.KeyboardToPad = KeyboardToPadNow;
            inputManager.SetPlayerConfig(p1Config);
            
            Console.WriteLine($"Player 1 controller configured:");
            Console.WriteLine($"  A: {p1Config.A.DisplayName}");
            Console.WriteLine($"  B: {p1Config.B.DisplayName}");
            Console.WriteLine($"  Select: {p1Config.Select.DisplayName}");
            Console.WriteLine($"  Start: {p1Config.Start.DisplayName}");
            Console.WriteLine($"  Up: {p1Config.Up.DisplayName}");
            Console.WriteLine($"  Down: {p1Config.Down.DisplayName}");
            Console.WriteLine($"  Left: {p1Config.Left.DisplayName}");
            Console.WriteLine($"  Right: {p1Config.Right.DisplayName}");
            
            // Get or create Player 2 controller config
            var p2Config = config.GetPlayerController(2);
            
            if (inputManager2 == null)
            {
                inputManager2 = new InputManager(SharpDX.XInput.UserIndex.Two);
            }
            inputManager2.SetKeyboardFocusProvider(() => config.AcceptBackgroundInput || isMainWindowFocused);
            inputManager2.KeyboardToPad = KeyboardToPadNow;
            inputManager2.SetPlayerConfig(p2Config);
            
            Console.WriteLine($"Player 2 controller configured:");
            Console.WriteLine($"  A: {p2Config.A.DisplayName}");
            Console.WriteLine($"  B: {p2Config.B.DisplayName}");
            Console.WriteLine($"  Select: {p2Config.Select.DisplayName}");
            Console.WriteLine($"  Start: {p2Config.Start.DisplayName}");
            Console.WriteLine($"  Up: {p2Config.Up.DisplayName}");
            Console.WriteLine($"  Down: {p2Config.Down.DisplayName}");
            Console.WriteLine($"  Left: {p2Config.Left.DisplayName}");
            Console.WriteLine($"  Right: {p2Config.Right.DisplayName}");
            
            // Initialize webmodule input manager (X/Y buttons)
            // Use Player 1 config for webmodule buttons
            if (webModuleInputManager == null)
            {
                webModuleInputManager = new WebModuleInputManager();
            }
            webModuleInputManager.SetKeyboardFocusProvider(() => config.AcceptBackgroundInput || isMainWindowFocused);
            
            webModuleInputManager.SetPlayerConfig(p1Config);
            Console.WriteLine($"Webmodule input (X/Y) configured:");
            Console.WriteLine($"  X: {p1Config.X.DisplayName}");
            Console.WriteLine($"  Y: {p1Config.Y.DisplayName}");
            
            // Wire up button events to WebAPI
            webModuleInputManager.OnButtonPressed += (button) =>
            {
                webApiServer?.NotifyButtonPressed(button);
            };
            
            webModuleInputManager.OnButtonReleased += (button) =>
            {
                webApiServer?.NotifyButtonReleased(button);
            };
        }

        private void InitializeImagineEngine()
        {
            if (nes == null) return;
            imagineEngine = new ImagineEngine(nes, corruptor);
            corruptor.EmulatorHooks = imagineEngine;
            ApplyCrashBehavior();
        }

        private async Task EnsureWebApiServerRunningAsync()
        {
            await webApiServerLock.WaitAsync();
            try
            {
                if (webApiServer == null)
                {
                    // Pass functions that return the current NES and Corruptor instances
                    // Also pass webView and SwitchViewMode for navigation support
                    webApiServer = new WebApiServer(
                        () => nes,
                        () => corruptor,
                        () => imagineEngine,
                        SetCrashBehavior,
                        () => webView,
                        (mode, skipNav) => SwitchViewMode(mode, skipNavigation: skipNav),
                        this,  // Pass the main form as UI control for thread marshalling
                        CloseAllMenus,  // Pass the close menus handler
                        ToggleFullscreen,  // Pass the fullscreen toggle handler
                        () => audioEngine,  // Pass the audio engine
                        (filename, preserveShader) => LoadBuiltInRomAsync(filename, preserveShader),  // Pass the ROM loader
                        ResumeEmulationIfPaused,  // Pass the resume emulation handler
                        PauseEmulationIfRunning,  // Pass the pause emulation handler
                        HideContinueButton,  // Pass the continue button hide handler
                        () => achievementsEngine,  // Pass the achievements engine
                        engine => achievementsEngine = engine,  // Allow WebAPI to initialize achievements
                        HideMenu,  // Pass the hide menu handler
                        ShowMenu,  // Pass the show menu handler
                        ResetGame,  // Pass the reset game handler
                        () => BrokenNes.Windows.Rendering.NesDirectXRenderer.GetAvailableBackgrounds(),  // Available backgrounds
                        SetBackground,  // Set background handler
                        () => NesEmulator.NES.GetAvailableNullProviders(),  // Available null providers
                        SetNullProvider,  // Set null provider handler
                        coreId => SetCpuCore(coreId),  // Set CPU core handler
                        coreId => SetPpuCore(coreId),  // Set PPU core handler
                        coreId => SetApuCore(coreId),  // Set APU core handler
                        shaderId => SetShaderById(shaderId),  // Set shader handler
                        coreId => SetCpuCore(coreId, bypassProgression: true),  // Override CPU core handler
                        coreId => SetPpuCore(coreId, bypassProgression: true),  // Override PPU core handler
                        coreId => SetApuCore(coreId, bypassProgression: true),  // Override APU core handler
                        shaderId => SetShaderById(shaderId, bypassProgression: true),  // Override shader handler
                        CloseRomFromApi,  // Close ROM handler
                        LoadRomKeyFromApiAsync,  // Load ROM by browser storage key
                        LoadRomBytesFromApi,  // Load ROM from direct base64 payload
                        SaveContinueStateFromApi,  // Save persistent continue checkpoint
                        LoadContinueStateFromApi,  // Restore persistent continue checkpoint
                        QuickSaveStateFromApi,  // Quick save (F7 equivalent)
                        QuickLoadStateFromApi,  // Quick load (F5 equivalent)
                        () => nes?.RomPath ?? (session != null ? currentRomPath : null),  // Current ROM path (a console session's too)
                        () => nes?.RomName ?? (session != null ? sessionRomName : null),  // Current ROM name
                        LoadRomFromApi,  // Load ROM by path
                        RefreshProgressionUi,  // Refresh progression-gated WinForms menus/state
                        OpenControllerConfig  // Open player controller config window
                    );
                }
                if (windowShown) webApiServer.MarkUiReady();   // created after OnShown (normally it is created first, in the constructor)

                if (!webApiServer.IsRunning)
                {
                    WireConsoleApi(webApiServer);
                    WireVolumeApi(webApiServer);
                    await webApiServer.StartAsync();

                    if (webApiServer.IsRunning)
                    {
                        webApiStartFailure = null;
                        if (config.DebugPagesLan) _ = SetLanShareAsync(true);   // the read-only debug pages on the LAN from the start (D8; off by default)
                        Console.WriteLine($"Web API server started successfully on {webApiServer.BaseUrl} (https port {webApiServer.HttpsPort})"
                            + (webApiServer.UsingFallbackPorts
                                ? " - preferred ports were taken, this instance is using OS-assigned ports"
                                : string.Empty));
                    }
                    else
                    {
                        // StartAsync returned without throwing but did not bind. Should not happen,
                        // but never let it masquerade as success.
                        webApiStartFailure = webApiServer.LastStartError ?? "Web API server did not bind";
                        Console.WriteLine($"Web API server did NOT start: {webApiStartFailure}");
                    }
                }

                // Tell any live WebView2 which endpoint belongs to THIS process. Safe to call
                // repeatedly; it is a no-op until WebView2 has finished initializing.
                ApplyWebApiBaseToWebViews();
            }
            catch (Exception ex)
            {
                webApiStartFailure = webApiServer?.LastStartError ?? ex.Message;
                Console.WriteLine($"Failed to start Web API server: {ex.Message}");
                // Non-fatal to the user (the API is optional), but it is now observable to code
                // via webApiStartFailure / WebApiServer.LastStartError instead of being swallowed.
            }
            finally
            {
                webApiServerLock.Release();
            }
        }

        /// <summary>
        /// Pushes this process's API base URL into the WebView2 (injected as
        /// window.BROKENNES_API_BASE) once the server's real ports are known.
        /// </summary>
        private void ApplyWebApiBaseToWebViews()
        {
            try
            {
                if (IsHandleCreated && InvokeRequired)
                {
                    BeginInvoke(new Action(ApplyWebApiBaseToWebViews));
                    return;
                }

                _ = Helpers.WebViewHelper.RefreshApiBaseAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MainForm] Could not push API base URL to WebView2: {ex.Message}");
            }
        }

        private async Task InitializeWebView2Async()
        {
            try
            {
                isWebViewInitializationFailed = false;
                isWebViewInitialized = await Helpers.WebViewHelper.InitializeWebViewAsync(webView, showErrorDialog: false);
                isWebViewInitializationFailed = !isWebViewInitialized;
                if (isWebViewInitialized)
                {
                    Console.WriteLine("[MainForm] WebView2 is now ready for use");
                    if (webView != null) HookWebViewNewWindows(webView);
                }
                else
                {
                    ShowAdvisoryWarning("Failed to initialize WebView2. Web modules will remain unavailable for this session.",
                        "WebView2 Error");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MainForm] WebView2 initialization failed: {ex.Message}");
                isWebViewInitialized = false;
                isWebViewInitializationFailed = true;
                ShowAdvisoryWarning($"Failed to initialize WebView2: {ex.Message}", "WebView2 Error");
            }
        }
    }
}
