using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace BrokenNes.Windows
{
    /// <summary>
    /// Help > Report a Problem (release 1): gathers what a report needs into one local folder and opens it. Nothing is sent anywhere:
    /// the folder holds report.txt (version, Windows, the game, console and cores), this run's diagnostics log, the newest earlier
    /// diagnostics logs (a crash leaves its log there) and, when the 30-second history is on and a game runs, a bug capture.
    /// Folder: %LOCALAPPDATA%\BrokenNes\reports\&lt;time&gt; (BROKENNES_SAVES_DIR moves it beside the test's saves).
    /// </summary>
    public partial class MainForm
    {
        private void AddReportProblemMenu(ToolStripMenuItem helpMenu)
        {
            var item = new ToolStripMenuItem("&Report a Problem...", null, async (_, _) =>
            {
                var (dir, msg) = await BuildProblemReportAsync("");
                if (dir == null) { MessageBox.Show(this, msg, "Report a Problem"); return; }
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true }); } catch { }
                MessageBox.Show(this, msg, "Report a Problem");
            });
            item.ToolTipText = "Puts version, logs and (if on) the last 30 s of play in a folder for you to send; nothing is sent automatically";
            helpMenu.DropDownItems.Insert(0, item);
        }

        private static string ReportsRoot =>
            Environment.GetEnvironmentVariable("BROKENNES_SAVES_DIR") is { Length: > 0 } d
                ? Path.Combine(d, "reports")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BrokenNes", "reports");

        /// <summary>Builds the report folder. Returns (folder or null, a message for the user).</summary>
        internal async Task<(string? dir, string message)> BuildProblemReportAsync(string note)
        {
            try
            {
                string dir = Path.Combine(ReportsRoot, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                Directory.CreateDirectory(dir);
                var asm = typeof(MainForm).Assembly;
                string version = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                    .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion
                    ?? asm.GetName().Version?.ToString() ?? "unknown";
                string console = session != null ? session.Console.ToString() : nes != null ? "NES" : "none";
                string cores = session != null ? SessionCores(session.Console) : nes != null ? NesEmulator.Debugging.Capture.BugCaptureSource.NesCores(nes) : "";
                string game = string.IsNullOrEmpty(currentRomPath) ? "(none)" : Path.GetFileName(currentRomPath);

                string? capture = null, captureWhy = null;
                if (config.BugCaptureEnabled && (nes != null || session != null))
                {
                    var (path, message, _) = await CaptureBugAsync("Report a Problem: " + note, showDialogs: false);
                    capture = path; captureWhy = path == null ? message : null;
                }
                else captureWhy = config.BugCaptureEnabled ? "no game running" : "the 30-second history is off (Emulator menu)";

                var sb = new StringBuilder();
                sb.AppendLine("BrokenNes problem report");
                sb.AppendLine($"time: {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
                sb.AppendLine($"version: {version}");
                sb.AppendLine($"windows: {Environment.OSVersion.VersionString} ({(Environment.Is64BitOperatingSystem ? "64" : "32")}-bit), .NET {Environment.Version}, {Environment.ProcessorCount} logical CPUs");
                sb.AppendLine($"console: {console}");
                sb.AppendLine($"game file: {game}");
                sb.AppendLine($"cores: {cores}");
                sb.AppendLine($"bug capture (last 30 s): {capture ?? "none: " + captureWhy}");
                sb.AppendLine();
                sb.AppendLine("what went wrong:");
                sb.AppendLine(string.IsNullOrWhiteSpace(note) ? "(write it here: what you did, what you expected, what happened)" : note);
                File.WriteAllText(Path.Combine(dir, "report.txt"), sb.ToString());

                // logs: this run's diagnostics log and the three newest earlier ones (a crash's log is among them)
                var logDir = Diagnostics.ShutdownDiagnostics.LogPath is { } lp ? Path.GetDirectoryName(lp) : null;
                if (logDir != null && Directory.Exists(logDir))
                {
                    foreach (var f in new DirectoryInfo(logDir).GetFiles("*.log").OrderByDescending(f => f.LastWriteTimeUtc).Take(4))
                    {
                        try
                        {
                            using var src = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                            using var dst = File.Create(Path.Combine(dir, f.Name));
                            src.CopyTo(dst);
                        }
                        catch { }
                    }
                }
                return (dir, $"The report is in:\n{dir}\n\nNothing was sent. Write what went wrong in report.txt, then attach this folder (zip it) to your report.");
            }
            catch (Exception ex)
            {
                return (null, "The report could not be made: " + ex.Message);
            }
        }
    }
}
