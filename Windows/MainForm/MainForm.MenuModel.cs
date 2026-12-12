using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace BrokenNes.Windows
{
    public partial class MainForm
    {
        /// <summary>
        /// Desktop handlers for shared-model items the hand-built ToolStrip menus don't have (items that came from Lite).
        /// Any model item without a handler here shows greyed "[not yet]" in the desktop menu (MenuModelBinder).
        /// </summary>
        private void RegisterMenuModelHandlers()
        {
            var h = MenuModelBinder.Handlers;
            h.Clear();
            h["emulator.homebrew-library"] = () =>
            {
                var m = WebModuleManager.DiscoverModules().FirstOrDefault(x => x.Name.Contains("Homebrew", StringComparison.OrdinalIgnoreCase) || x.FolderName.Contains("Homebrew", StringComparison.OrdinalIgnoreCase));
                if (m != null) LoadWebModule(m);
            };
            h["help.notices"] = () => OpenBesideExe("THIRD_PARTY_NOTICES.md");
            h["help.licence"] = () => OpenBesideExe("LICENSE.txt");
        }

        private static void OpenBesideExe(string file)
        {
            try
            {
                var p = Path.Combine(AppContext.BaseDirectory, file);
                if (File.Exists(p)) Process.Start(new ProcessStartInfo(p) { UseShellExecute = true });
            }
            catch (Exception ex) { Debug.WriteLine("[menu] " + ex.Message); }
        }
    }
}
