using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace BrokenNes.Windows.WebApi
{
    public sealed class HomebrewPlayBody { public string? Id { get; set; } public string? Path { get; set; } }

    public partial class WebApiServer
    {
        /// <summary>The desktop's recent ROM paths (File > Recent ROMs), for the library's "My ROMs" shelf.</summary>
        public Func<IReadOnlyList<string>>? HomebrewRecentRoms { get; set; }
        /// <summary>Removes one path from the recent list (the shelf's Remove button; the file itself is never touched).</summary>
        public Action<string>? HomebrewForgetRecent { get; set; }
        /// <summary>Shows File > Open (the shelf's Import button). Returns true when a ROM was opened.</summary>
        public Func<bool>? HomebrewOpenDialog { get; set; }

        /// <summary>The library folder the build fills from Homebrew/ and the rom store (Homebrew/Homebrew.targets).</summary>
        public static string HomebrewLibraryDir => Path.Combine(AppContext.BaseDirectory, "Webmodules", "RomManager", "library");

        /// <summary>Every build in the manifest: schema 2 nests them series[] -> games[] -> builds[]; schema 1 had a flat games[].</summary>
        internal static IEnumerable<JsonElement> HomebrewBuilds(JsonElement root)
        {
            if (root.TryGetProperty("series", out var series))
            {
                foreach (var s in series.EnumerateArray())
                    foreach (var g in s.GetProperty("games").EnumerateArray())
                        foreach (var b in g.GetProperty("builds").EnumerateArray()) yield return b;
            }
            else if (root.TryGetProperty("games", out var flat))
                foreach (var b in flat.EnumerateArray()) yield return b;
        }

        /// <summary>The manifest's game entry for an id, with its file's full path (null when unknown).</summary>
        internal static (string path, string mode)? ResolveHomebrew(string id)
        {
            var manifest = Path.Combine(HomebrewLibraryDir, "library.json");
            if (!File.Exists(manifest) || string.IsNullOrWhiteSpace(id)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
            foreach (var g in HomebrewBuilds(doc.RootElement))
            {
                if (!string.Equals(g.GetProperty("id").GetString(), id, StringComparison.Ordinal)) continue;
                if (!g.TryGetProperty("file", out var f) || f.GetString() is not string file) return null; // a planned build has no file
                var mode = g.TryGetProperty("desktop", out var d) ? d.GetString() ?? "rom" : "rom";
                // the id and file come from our own manifest, never from the request: no path from the page is opened
                return (Path.Combine(HomebrewLibraryDir, id, file), mode);
            }
            return null;
        }

        /// <summary>
        /// The Homebrew Library webmodule (Webmodules/RomManager). GET /api/homebrew/status (which games' files are in this build, the recent ROMs);
        /// POST /api/homebrew/play {id}: a cartridge or DOS disk opens in the emulator, a Windows game starts as its own program;
        /// POST /api/homebrew/open-recent {path} (only a path that IS in the recent list); POST /api/homebrew/forget {path}; POST /api/homebrew/import (File > Open).
        /// </summary>
        private void RegisterHomebrewEndpoints(WebApplication app)
        {
            List<string> Recent() => (HomebrewRecentRoms?.Invoke() ?? Array.Empty<string>())
                .Where(p => !p.StartsWith(HomebrewLibraryDir, StringComparison.OrdinalIgnoreCase)).ToList();

            app.MapGet("/api/homebrew/status", () =>
            {
                var present = new Dictionary<string, bool>();
                try
                {
                    var manifest = Path.Combine(HomebrewLibraryDir, "library.json");
                    if (File.Exists(manifest))
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
                        foreach (var g in HomebrewBuilds(doc.RootElement))
                        {
                            var id = g.GetProperty("id").GetString() ?? "";
                            present[id] = g.TryGetProperty("file", out var f) && File.Exists(Path.Combine(HomebrewLibraryDir, id, f.GetString() ?? ""));
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException) { }
                var recent = Recent().Select(p => new { path = p, name = Path.GetFileName(p), exists = File.Exists(p), size = File.Exists(p) ? new FileInfo(p).Length : 0 });
                return Results.Ok(new { success = true, present, recent });
            });

            app.MapPost("/api/homebrew/play", async (HttpContext ctx) =>
            {
                var body = await ctx.Request.ReadFromJsonAsync<HomebrewPlayBody>();
                var r = ResolveHomebrew(body?.Id ?? "");
                if (r == null) return Results.BadRequest(new { success = false, error = "Unknown game" });
                var (path, mode) = r.Value;
                if (!File.Exists(path)) return Results.BadRequest(new { success = false, error = "This build does not include the game's files" });
                if (mode == "exe")
                {
                    // a Win32 build of the author's own game: it runs on this Windows PC as its own program, from its own folder
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path)! });
                    return Results.Ok(new { success = true, mode });
                }
                if (_loadRomFromPath == null) return Results.BadRequest(new { success = false, error = "ROM loading not available" });
                bool ok = await OnUiAsync(() => Task.FromResult(_loadRomFromPath(path)));
                return Results.Ok(new { success = ok, mode });
            });

            app.MapPost("/api/homebrew/open-recent", async (HttpContext ctx) =>
            {
                var body = await ctx.Request.ReadFromJsonAsync<HomebrewPlayBody>();
                var p = Recent().FirstOrDefault(x => string.Equals(x, body?.Path, StringComparison.OrdinalIgnoreCase));
                if (p == null || _loadRomFromPath == null) return Results.BadRequest(new { success = false, error = "Not a recent ROM" });
                bool ok = await OnUiAsync(() => Task.FromResult(_loadRomFromPath(p)));
                return Results.Ok(new { success = ok });
            });

            app.MapPost("/api/homebrew/forget", async (HttpContext ctx) =>
            {
                var body = await ctx.Request.ReadFromJsonAsync<HomebrewPlayBody>();
                if (HomebrewForgetRecent == null || string.IsNullOrWhiteSpace(body?.Path)) return Results.BadRequest(new { success = false });
                await OnUiAsync(() => { HomebrewForgetRecent(body.Path!); return Task.FromResult(true); });
                return Results.Ok(new { success = true });
            });

            app.MapPost("/api/homebrew/import", async () =>
            {
                if (HomebrewOpenDialog == null) return Results.BadRequest(new { success = false, error = "not wired" });
                bool ok = await OnUiAsync(() => Task.FromResult(HomebrewOpenDialog()));
                return Results.Ok(new { success = ok });
            });
        }
    }
}
