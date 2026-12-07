using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace BrokenNes.Windows
{
    internal static class Program
    {
        [DllImport("kernel32.dll")]
        static extern bool AllocConsole();
        
        [DllImport("kernel32.dll")]
        static extern bool FreeConsole();
        
        [DllImport("kernel32.dll")]
        static extern IntPtr GetConsoleWindow();
        
        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        
        private const int SW_HIDE = 0;
        private const int SW_SHOW = 5;
        
        /// <summary>
        /// Set console window visibility
        /// </summary>
        public static void SetConsoleVisibility(bool visible)
        {
            IntPtr consoleWindow = GetConsoleWindow();
            if (consoleWindow != IntPtr.Zero)
            {
                ShowWindow(consoleWindow, visible ? SW_SHOW : SW_HIDE);
            }
        }
        
        /// <summary>
        ///  The main entry point for the application.
        /// </summary>
        [STAThread]
        static int Main(string[] args)
        {
            NesEmulator.Systems.Consoles.WideMessEnabled = true;   // the WideMess console (docs/projects/widemess-spec.md): the desktop app offers it; Lite and the plugin do from its milestone 7
            NesEmulator.Systems.Consoles.X86Enabled = true;        // the x86 console (P3, docs/projects/next-pool-plans.md): a DOS PC booting a disk image; the desktop app only
            NesEmulator.X86.X86Library.Install();                   // an x86 state whose disks are not open finds them in the asset library by hash (BROKENNES_LIBRARY; no catalogue = no change)
            NesEmulator.N64.N64Host.Register();          // the Nintendo 64 (cor64, cer64plus)

            // `--install-vst`: put the FL Studio plugin where FL finds it and stop. No console, no diagnostics, no emulator.
            if (args.Any(a => a.Equals("--install-vst", StringComparison.OrdinalIgnoreCase)))
                return BrokenNes.Windows.Synth.InstallVstFlow.RunCommand(args);

            // `--wmv-check <cartridge.wmv>`: boot a WideMess virtual cartridge offscreen and check it (Windows/Virtual/VirtualCartCheck.cs); no window, no config
            if (BrokenNes.Windows.Virtual.VirtualCartCheck.IsRequested(args))
                return BrokenNes.Windows.Virtual.VirtualCartCheck.Run(args);

            // `--synth`: BrokenNes 2 as a standalone synthesizer (the FL Studio plugin hosted in a window of its own), not the emulator
            if (BrokenNes.Windows.Synth.SynthMode.IsRequested(args))
                return BrokenNes.Windows.Synth.SynthMode.Run(args);

            // Forensics first, before anything else can die. See ShutdownDiagnostics for why this
            // has to write to a flushed file rather than the console: the bug being hunted is a
            // *clean* exit, which leaves no dump, no WER report and no event-log entry behind.
            BrokenNes.Windows.Diagnostics.ShutdownDiagnostics.Install();

            // Allocate a console for debug output
            AllocConsole();
            Console.WriteLine("BrokenNes Windows Starting...");
            
            // Load config and apply console visibility
            var config = BrokenNes.Windows.EmulatorConfig.Load();
            SetConsoleVisibility(config.ShowConsole);
            
            try
            {
                Application.SetHighDpiMode(HighDpiMode.SystemAware);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                
                // Add global exception handler
                Application.ThreadException += (sender, e) =>
                {
                    BrokenNes.Windows.Diagnostics.ShutdownDiagnostics.Log($"Program.ThreadException: {e.Exception}");
                    Console.WriteLine($"Thread Exception: {e.Exception}");
                    MessageBox.Show($"Application Error:\n\n{e.Exception.Message}\n\nStack Trace:\n{e.Exception.StackTrace}",
                        "Fatal Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                };
                
                AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
                {
                    var ex = e.ExceptionObject as Exception;
                    Console.WriteLine($"Unhandled Exception: {ex}");
                    MessageBox.Show($"Fatal Error:\n\n{ex?.Message ?? e.ExceptionObject?.ToString()}\n\nStack Trace:\n{ex?.StackTrace}",
                        "Fatal Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                };
                
                Console.WriteLine("Creating MainForm...");
                var mainForm = new MainForm();
                // `--n98pack`: open Tools & Activities > nano98 Packaging (dev) as soon as the window is up
                if (args.Any(a => a.Equals("--n98pack", StringComparison.OrdinalIgnoreCase)))
                    mainForm.Shown += (_, _) => mainForm.OpenN98Packaging();
                // `--pc-hdd IMAGE [--pc-machine KEY] [--pc-cd ISO] [--pc-loadstate STATE]`: open an x86 disk (and state) as soon as the window is up
                if (args.Any(a => a.Equals("--pc-hdd", StringComparison.OrdinalIgnoreCase)))
                    mainForm.Shown += (_, _) => mainForm.BeginInvoke(() => mainForm.OpenPcFromArgs(args));
                Application.Run(mainForm);
                BrokenNes.Windows.Diagnostics.ShutdownDiagnostics.Log("Application.Run returned - message loop ended, Main is about to exit normally.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Main Exception: {ex}");
                MessageBox.Show($"Failed to start application:\n\n{ex.Message}\n\nStack Trace:\n{ex.StackTrace}\n\nInner Exception:\n{ex.InnerException}",
                    "Startup Error", MessageBoxButtons.OK, MessageBoxIcon.Error);

                Console.WriteLine("Press any key to exit...");
                Console.ReadKey();

                return 1;
            }

            return 0;

        }
    }
}
