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
    /// the folder holds report.txt (version, Windows, the game name + ROM SHA-1, console and cores), screenshot.png, a save state, this run's diagnostics log, the newest earlier
    /// diagnostics logs (a crash leaves its log there) and, when the 30-second history is on and a game runs, a bug capture.
    /// The player is told to post it on ReportDestination (the RTC Discord). Folder: %LOCALAPPDATA%\BrokenNes\reports\&lt;time&gt; (BROKENNES_SAVES_DIR moves it beside the test's saves).
    /// </summary>
    public partial class MainForm
    {
        /// <summary>Where players are told to report (release 1: the RTC Discord, no invite link yet). Change this one string when a better integration exists.</summary>
        internal const string ReportDestination = "the RTC Discord";

        private void AddReportProblemMenu(ToolStripMenuItem helpMenu)
        {
            var item = new ToolStripMenuItem("&Report a Problem...", null, async (_, _) =>
            {
                var (dir, msg) = await BuildProblemReportAsync("");
                if (dir == null) { MessageBox.Show(this, msg, "Report a Problem"); return; }
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true }); } catch { }
                MessageBox.Show(this, msg, "Report a Problem");
            });
            item.ToolTipText = "Puts version, game checksum, logs, a save state and a screenshot in a folder for you to post on " + ReportDestination + "; nothing is sent automatically";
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
                string gameName = session != null ? session.Title : game;
                string checksum = RomChecksum(currentRomPath);

                // the moment: a screenshot and a save state of the running game (the ROM itself is never copied)
                string shot = "none", state = "none";
                if (nes != null || session != null)
                {
                    try
                    {
                        System.Drawing.Bitmap? bmp;
                        lock (emulationLock) bmp = GetScreenshot();
                        if (bmp != null) using (bmp) { bmp.Save(Path.Combine(dir, "screenshot.png"), System.Drawing.Imaging.ImageFormat.Png); shot = "screenshot.png"; }
                    }
                    catch (Exception ex) { shot = "failed: " + ex.Message; }
                    try
                    {
                        if (session != null)
                        {
                            if (!session.SupportsState) state = "not supported: " + session.StateUnsupportedReason;
                            else
                            {
                                byte[] bytes;
                                lock (emulationLock) bytes = session.SaveState();
                                File.WriteAllBytes(Path.Combine(dir, "state.bnstate"), bytes);
                                state = "state.bnstate";
                            }
                        }
                        else
                        {
                            string? json = await CaptureStateNowAsync();
                            if (string.IsNullOrEmpty(json)) state = "failed: the snapshot timed out";
                            else { File.WriteAllText(Path.Combine(dir, "state.json"), ExtendStateWithUISettings(json)); state = "state.json"; }
                        }
                    }
                    catch (Exception ex) { state = "failed: " + ex.Message; }
                }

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
                sb.AppendLine($"game: {gameName}");
                sb.AppendLine($"game file: {game}");
                sb.AppendLine($"game checksum: {checksum}");
                sb.AppendLine($"screenshot: {shot}");
                sb.AppendLine($"save state: {state}");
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
                return (dir, $"The report is in:\n{dir}\n\nNothing was sent. Write what went wrong in report.txt, zip this folder and post it on {ReportDestination}.");
            }
            catch (Exception ex)
            {
                return (null, "The report could not be made: " + ex.Message);
            }
        }

        /// <summary>SHA-1 of the game file, so a report names the exact dump without carrying the ROM. Big images (PC disks) give only their size.</summary>
        private static string RomChecksum(string? path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return "(no file)";
                var fi = new FileInfo(path);
                if (fi.Length > 64L * 1024 * 1024) return $"(not hashed: {fi.Length / (1024 * 1024)} MB)";
                byte[] data = File.ReadAllBytes(path);
                string sha1 = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(data)).ToLowerInvariant();
                return $"sha1 {sha1}, {fi.Length} bytes";
            }
            catch (Exception ex) { return "(could not read: " + ex.Message + ")"; }
        }
    }
}
