using System;
using System.Linq;
using System.Windows.Forms;

namespace BrokenNes.Windows
{
    public partial class MainForm
    {
        /// <summary>The Homebrew Library webmodule's "My ROMs" shelf: the recent ROMs, removing one, and File > Open (WebApiServer.Endpoints.Homebrew.cs).</summary>
        private void WireHomebrewApi(WebApi.WebApiServer server)
        {
            server.HomebrewRecentRoms = () => config?.RecentRoms.ToList() ?? new();
            server.HomebrewForgetRecent = path =>
            {
                if (config == null) return;
                config.RecentRoms.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
                config.Save();
                if (recentRomsMenu != null) UpdateRecentRomsMenu(recentRomsMenu);
            };
            server.HomebrewOpenDialog = () =>
            {
                using var d = new OpenFileDialog { Filter = RomDialogFilter(), Title = "Add a ROM to My ROMs (it opens now; the console follows the ROM)" };
                if (d.ShowDialog(this) != DialogResult.OK) return false;
                LoadRomFile(d.FileName);
                return true;
            };
        }
    }
}
