using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.JSInterop;
using NesEmulator;
using NesEmulator.ToolApi;

namespace BrokenNes.Services
{
    /// <summary>
    /// BrokenNes Lite's side of the in-browser webapi transport (Windows/Webmodules/shared/webapi.js): the desktop tool pages
    /// (Glitch Harvester / RTC, Corruption Slop, Butchering Mode), linked unchanged into wwwroot/Webmodules, call
    /// window.brokenNesLiteTools.call(verb, path, query, body) - wwwroot/lib/liteTools.js - which lands here and runs the SAME shared
    /// endpoint handlers the desktop HTTP server maps (NesEmulator/toolapi). A few desktop routes the pages lean on (navigation,
    /// menus, ROM validation) have Lite answers below; anything else answers 501 { notAvailableInLite: true } and the page hides it.
    /// </summary>
    public sealed class ToolApiHost
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        private readonly Emulator _emu;
        private readonly ToolRouter _lite = new();
        public ToolApi Api { get; }
        /// <summary>Closes the tool overlay (the page's "back to the emulator").</summary>
        public Func<Task>? CloseOverlay { get; set; }
        /// <summary>Raised after a call that may have changed what the Lite page shows (corruption, a loaded state).</summary>
        public Action? Changed { get; set; }

        public ToolApiHost(Emulator emu)
        {
            _emu = emu;
            Api = new ToolApi
            {
                _getNes = () => emu.Controller.nes,
                _getCorruptor = () => emu.Corruptor,
                _setCrashBehavior = b => emu.SetCrashBehavior(b),
                GetConsoleSession = () => emu.ActiveSession,
                GetTrueDomainSizes = () => false,
                GetConsoleGh = () => emu.ConsoleGh,          // the Glitch Harvester on SNES / Game Boy / Sega games (Emulator.LiteFarm.cs)
                GetFarmInfo = () => emu.FarmInfo(),
                GetStockpileFolder = () => "",
            };
            MapSlopRoutes(emu);
            MapMemoryRoutes(emu);

            _lite.MapGet("/api/health", () => ToolResults.Ok(new { success = true, status = "healthy", host = "lite" }));
            _lite.MapGet("/api/timejump/validate-rom", () =>
            {
                bool loaded = emu.Controller.nes != null || emu.SessionActive;
                return ToolResults.Ok(new { success = true, valid = loaded, romName = emu.Controller.CurrentRomName });
            });
            _lite.MapGet("/api/emulator/current-rom", () =>
            {
                // the idle screen (test.nes under the background + null provider) is "no ROM", like the desktop's isTestRom
                bool idle = string.IsNullOrEmpty(emu.Controller.CurrentRomName) || string.Equals(emu.Controller.CurrentRomName, "test.nes", StringComparison.OrdinalIgnoreCase);
                return ToolResults.Ok(new { success = true, path = emu.Controller.CurrentRomName, name = emu.Controller.CurrentRomName, isTestRom = idle, romLoaded = !idle });
            });
            _lite.MapPost("/api/ui/show-menu", () => ToolResults.Ok(new { success = true }));
            _lite.MapPost("/api/ui/hide-menu", () => ToolResults.Ok(new { success = true }));
            _lite.MapPost("/api/navigation/go-to-emulator", async () =>
            {
                if (CloseOverlay != null) await CloseOverlay();
                return ToolResults.Ok(new { success = true });
            });
        }

        // ---- Corruption Slop's intermission (desktop: WebApiServer.Endpoints.Emulator.cs). Lite has no background pictures (the list is empty, so
        // Slop skips that step); the null-provider static, the story page ROM and the reload of the game are the same. On a console session the
        // intermission answers why not (Slop logs it and keeps slopping).
        private string? slopRom;
        private void MapSlopRoutes(Emulator emu)
        {
            object? NotOnSession() => emu.SessionActive ? new { success = false, error = "the intermission swaps the NES game: it does not run on a console session in Lite" } : null;
            _lite.MapPost("/api/emulator/close-rom", () =>
            {
                if (NotOnSession() is { } no) return ToolResults.BadRequest(no);
                slopRom = emu.Controller.CurrentRomName;
                emu.Controller.nes?.EnableStatic(true);   // the null provider's picture: what a closed ROM shows on the desktop
                return ToolResults.Ok(new { success = true });
            });
            _lite.MapGet("/api/emulator/backgrounds", () => ToolResults.Ok(new { success = true, backgrounds = Array.Empty<string>() }));
            _lite.MapPost("/api/emulator/background", () => ToolResults.Ok(new { success = false, error = "Lite has no background pictures" }));
            _lite.MapGet("/api/emulator/null-providers", () => ToolResults.Ok(new { success = true, providers = NesEmulator.NullProviders.NullProviderRegistry.GetAvailableProviders().ToArray() }));
            _lite.MapPost("/api/emulator/null-provider", async (ToolContext c) =>
            {
                var f = await c.Request.ReadFromJsonAsync<NameBody>();
                if (string.IsNullOrWhiteSpace(f?.Name) || emu.Controller.nes == null) return ToolResults.BadRequest(new { success = false, error = "Invalid request" });
                emu.Controller.nes.SetNullProvider(f!.Name!);
                return ToolResults.Ok(new { success = true, name = f.Name });
            });
            _lite.MapPost("/api/emulator/load-builtin-rom", async (ToolContext c) =>
            {
                if (NotOnSession() is { } no) return ToolResults.BadRequest(no);
                var f = await c.Request.ReadFromJsonAsync<FileBody>();
                if (string.IsNullOrWhiteSpace(f?.Filename)) return ToolResults.BadRequest(new { success = false, error = "Invalid request" });
                emu.Controller.nes?.EnableStatic(false);
                bool ok = await emu.JsLoadBuiltInRom(f!.Filename!);
                return ok ? ToolResults.Ok(new { success = true, filename = f.Filename }) : ToolResults.BadRequest(new { success = false, error = $"'{f.Filename}' is not in this build" });
            });
            _lite.MapPost("/api/emulator/load-rom", async (ToolContext c) =>
            {
                var f = await c.Request.ReadFromJsonAsync<PathBody>();
                string? path = string.IsNullOrWhiteSpace(f?.Path) ? slopRom : f!.Path;
                if (string.IsNullOrWhiteSpace(path)) return ToolResults.BadRequest(new { success = false, error = "Invalid request" });
                emu.Controller.nes?.EnableStatic(false);
                await emu.LoadRomEntryPublic(path!);
                return ToolResults.Ok(new { success = true, path });
            });
        }
        private sealed class NameBody { public string? Name { get; set; } }
        private sealed class FileBody { public string? Filename { get; set; } public bool PreserveShader { get; set; } }
        private sealed class PathBody { public string? Path { get; set; } }

        // ---- the Hex Editor's /api/memory routes (desktop: WebApiServer.Endpoints.Memory.cs): the running game's memories, NES or console, the
        // shapes the desktop answers. One thread: no frame runs while these do.
        private void MapMemoryRoutes(Emulator emu)
        {
            IReadOnlyList<NesEmulator.Corruption.IMemoryDomain>? Session(out string console)
            {
                console = "nes";
                var s = emu.ActiveSession;
                if (s == null) return null;
                console = NesEmulator.Systems.Consoles.Key(s.Console);
                return NesEmulator.Corruption.MachineDomains.For(s);
            }
            ToolResult NoDomain(IReadOnlyList<NesEmulator.Corruption.IMemoryDomain> d, string? name) =>
                ToolResults.BadRequest(new { success = false, error = $"no memory called '{name}' (it has: {string.Join(", ", d.Select(x => x.Id))})" });
            int Int(ToolContext c, string k) => int.TryParse(c.Request.QueryValue(k), out int v) ? v : 0;

            _lite.MapGet("/api/memory/domains", () =>
            {
                if (Session(out string console) is { } cd)
                    return ToolResults.Ok(new { success = true, console, domains = cd.Select(d => new { name = d.Id, size = d.Size, description = d.Label, kind = d.Kind.ToString().ToLowerInvariant(), writable = d.Writable, unavailable = d.Unavailable }) });
                var nes = emu.Controller.nes;
                if (nes == null) return ToolResults.BadRequest(new { success = false, error = "Emulator not initialized" });
                return ToolResults.Ok(new { success = true, domains = nes.GetAvailableMemoryDomains().Select(d => new { name = d.Name, size = d.Size, description = d.Description }) });
            });
            _lite.MapGet("/api/memory/domain/{domainName}/size", (string name) =>
            {
                if (Session(out _) is { } cd) return NesEmulator.Corruption.MachineDomains.Find(cd, name) is { } dm ? ToolResults.Ok(new { success = true, domain = dm.Id, size = dm.Size }) : NoDomain(cd, name);
                var nes = emu.Controller.nes;
                if (nes == null) return ToolResults.BadRequest(new { success = false, error = "Emulator not initialized" });
                try { return ToolResults.Ok(new { success = true, domain = name, size = nes.GetMemoryDomainSize(name) }); }
                catch (Exception ex) { return ToolResults.BadRequest(new { success = false, error = ex.Message }); }
            });
            _lite.MapGet("/api/memory/peek", (ToolContext c) =>
            {
                string domain = c.Request.QueryValue("domain") ?? ""; int address = Int(c, "address");
                if (Session(out _) is { } cd)
                {
                    var dm = NesEmulator.Corruption.MachineDomains.Find(cd, domain);
                    if (dm == null) return NoDomain(cd, domain);
                    if (dm.Unavailable != null || address < 0 || address >= dm.Size) return ToolResults.BadRequest(new { success = false, error = dm.Unavailable ?? $"'{dm.Id}' is {dm.Size:N0} bytes long" });
                    return ToolResults.Ok(new { success = true, domain = dm.Id, address, value = (int)dm.Peek(address) });
                }
                var nes = emu.Controller.nes;
                if (nes == null) return ToolResults.BadRequest(new { success = false, error = "Emulator not initialized" });
                try { return ToolResults.Ok(new { success = true, domain, address, value = nes.PeekMemory(domain, address) }); }
                catch (Exception ex) { return ToolResults.BadRequest(new { success = false, error = ex.Message }); }
            });
            _lite.MapGet("/api/memory/peek-range", (ToolContext c) =>
            {
                string domain = (c.Request.QueryValue("domain") ?? "").Trim(); int address = Int(c, "address"), length = Int(c, "length");
                if (Session(out _) is { } cd)
                {
                    var dm = NesEmulator.Corruption.MachineDomains.Find(cd, domain);
                    if (dm == null) return NoDomain(cd, domain);
                    if (dm.Unavailable != null || address < 0 || address >= dm.Size || length < 1) return ToolResults.BadRequest(new { success = false, error = dm.Unavailable ?? $"'{dm.Id}' is {dm.Size:N0} bytes long" });
                    int n = Math.Min(Math.Min(length, 65536), dm.Size - address);
                    return ToolResults.Ok(new { success = true, domain = dm.Id, address, length = n, data = Enumerable.Range(address, n).Select(x => (int)dm.Peek(x)).ToArray() });
                }
                var nes = emu.Controller.nes;
                if (nes == null) return ToolResults.BadRequest(new { success = false, error = "Emulator not initialized" });
                try { return ToolResults.Ok(new { success = true, domain, address, length, data = nes.PeekMemoryRange(domain, address, length).Select(b => (int)b).ToArray() }); }
                catch (Exception ex) { return ToolResults.BadRequest(new { success = false, error = ex.Message }); }
            });
            _lite.MapPost("/api/memory/poke", async (ToolContext c) =>
            {
                var f = await c.Request.ReadFromJsonAsync<PokeBody>();
                if (f == null) return ToolResults.BadRequest(new { success = false, error = "Invalid request" });
                string domain = (f.Domain ?? "").Trim();
                if (Session(out _) is { } cd)
                {
                    var dm = NesEmulator.Corruption.MachineDomains.Find(cd, domain);
                    if (dm == null) return NoDomain(cd, domain);
                    if (dm.Unavailable != null || !dm.Writable || f.Address < 0 || f.Address >= dm.Size) return ToolResults.BadRequest(new { success = false, error = dm.Unavailable ?? (!dm.Writable ? $"'{dm.Id}' is read only" : $"'{dm.Id}' is {dm.Size:N0} bytes long") });
                    int b0 = dm.Peek(f.Address); dm.Poke(f.Address, (byte)f.Value); int a0 = dm.Peek(f.Address);
                    return ToolResults.Ok(new { success = true, domain = dm.Id, address = f.Address, value = f.Value, beforeValue = b0, afterValue = a0, verified = a0 == f.Value });
                }
                var nes = emu.Controller.nes;
                if (nes == null) return ToolResults.BadRequest(new { success = false, error = "Emulator not initialized" });
                try
                {
                    var before = nes.PeekMemory(domain, f.Address); nes.PokeMemory(domain, f.Address, (byte)f.Value); var after = nes.PeekMemory(domain, f.Address);
                    return ToolResults.Ok(new { success = true, domain, address = f.Address, value = f.Value, beforeValue = before, afterValue = after, verified = after == f.Value });
                }
                catch (Exception ex) { return ToolResults.BadRequest(new { success = false, error = ex.Message }); }
            });
            _lite.MapPost("/api/memory/poke-range", async (ToolContext c) =>
            {
                var f = await c.Request.ReadFromJsonAsync<PokeRangeBody>();
                if (f?.Data == null) return ToolResults.BadRequest(new { success = false, error = "Invalid request" });
                string domain = (f.Domain ?? "").Trim();
                if (Session(out _) is { } cd)
                {
                    var dm = NesEmulator.Corruption.MachineDomains.Find(cd, domain);
                    if (dm == null) return NoDomain(cd, domain);
                    if (dm.Unavailable != null || !dm.Writable) return ToolResults.BadRequest(new { success = false, error = dm.Unavailable ?? $"'{dm.Id}' is read only" });
                    int w = 0;
                    for (int i = 0; i < f.Data.Length && f.Address + i < dm.Size; i++, w++) dm.Poke(f.Address + i, (byte)f.Data[i]);
                    return ToolResults.Ok(new { success = true, domain = dm.Id, address = f.Address, length = w });
                }
                var nes = emu.Controller.nes;
                if (nes == null) return ToolResults.BadRequest(new { success = false, error = "Emulator not initialized" });
                try
                {
                    for (int i = 0; i < f.Data.Length; i++) nes.PokeMemory(domain, f.Address + i, (byte)f.Data[i]);
                    return ToolResults.Ok(new { success = true, domain, address = f.Address, length = f.Data.Length });
                }
                catch (Exception ex) { return ToolResults.BadRequest(new { success = false, error = ex.Message }); }
            });
        }
        private sealed class PokeBody { public string? Domain { get; set; } public int Address { get; set; } public int Value { get; set; } }
        private sealed class PokeRangeBody { public string? Domain { get; set; } public int Address { get; set; } public int[]? Data { get; set; } }

        [JSInvokable("Call")]
        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicMethods, typeof(ToolApiHost))]
        public async Task<string> Call(string verb, string path, string? query, string? body)
        {
            int status; object? value;
            try
            {
                var q = ParseQuery(query);
                var route = Api.Router.Find(verb, path, out var rv) ?? _lite.Find(verb, path, out rv);
                if (route == null)
                {
                    status = 501;
                    value = new { success = false, notAvailableInLite = true, error = $"{verb} {path} is not available in Lite" };
                }
                else
                {
                    var r = await route.Handler(new ToolContext(new StringToolRequest(body, q)), rv);
                    status = r.Status; value = r.Value;
                    if (!string.Equals(verb, "GET", StringComparison.OrdinalIgnoreCase)) Changed?.Invoke();
                }
            }
            catch (Exception ex)
            {
                status = 500; value = new { success = false, error = ex.Message };
            }
            return JsonSerializer.Serialize(new { status, body = JsonSerializer.Serialize(value, Json) }, Json);
        }

        private const string ButcherRoot = "/bnlite";
        private static bool _butcherLoaded;
        private static IJSRuntime? _js;

        /// <summary>
        /// Butchering Mode's files in the browser: the built-in presets come from the linked webmodule (wwwroot/Webmodules/ButcheringMode/
        /// builtins) into the in-memory file system; the user's own presets and tags (the files the shared handlers write under
        /// /bnlite/Butchering) are kept in localStorage and put back at start, so a saved board survives a reload.
        /// </summary>
        public static async Task LoadButcherDataAsync(IJSRuntime js, System.Net.Http.HttpClient http)
        {
            if (_butcherLoaded) return;
            _butcherLoaded = true;
            _js = js;
            string builtins = System.IO.Path.Combine(ButcherRoot, "builtins");
            string data = System.IO.Path.Combine(ButcherRoot, "Butchering");
            System.IO.Directory.CreateDirectory(builtins);
            System.IO.Directory.CreateDirectory(data);
            foreach (var console in new[] { "nes", "gb", "gg", "sms", "md", "snes" })
            {
                try { System.IO.File.WriteAllText(System.IO.Path.Combine(builtins, console + ".json"), await http.GetStringAsync($"Webmodules/ButcheringMode/builtins/{console}.json")); }
                catch { /* that console has no built-ins in this build */ }
            }
            try
            {
                var saved = await js.InvokeAsync<Dictionary<string, string>>("brokenNesLiteTools.loadFiles", "butcher");
                foreach (var kv in saved ?? new())
                    if (System.IO.Path.GetFileName(kv.Key) == kv.Key) System.IO.File.WriteAllText(System.IO.Path.Combine(data, kv.Key), kv.Value);
            }
            catch { }
            ToolApi.ButcherBuiltinsDir = builtins;
            ToolApi.ButcherDataRoot = ButcherRoot;
            ToolApi.ButcherDataSaved = SaveButcherData;
        }

        private static void SaveButcherData()
        {
            if (_js == null) return;
            var files = new Dictionary<string, string>();
            foreach (var p in System.IO.Directory.EnumerateFiles(System.IO.Path.Combine(ButcherRoot, "Butchering"), "*.json"))
                files[System.IO.Path.GetFileName(p)] = System.IO.File.ReadAllText(p);
            _ = _js.InvokeVoidAsync("brokenNesLiteTools.saveFiles", "butcher", files).AsTask();
        }

        [JSInvokable("OverlayClosed")]
        public void OverlayClosed() => Changed?.Invoke();

        private static Dictionary<string, string> ParseQuery(string? query)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(query)) return d;
            foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                string k = Uri.UnescapeDataString(eq < 0 ? part : part[..eq]), v = eq < 0 ? "" : Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
                d[k] = v;
            }
            return d;
        }
    }
}
