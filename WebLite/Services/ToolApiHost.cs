using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.JSInterop;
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
            };

            _lite.MapGet("/api/health", () => ToolResults.Ok(new { success = true, status = "healthy", host = "lite" }));
            _lite.MapGet("/api/timejump/validate-rom", () =>
            {
                bool loaded = emu.Controller.nes != null || emu.SessionActive;
                return ToolResults.Ok(new { success = true, valid = loaded, romName = emu.Controller.CurrentRomName });
            });
            _lite.MapGet("/api/emulator/current-rom", () => ToolResults.Ok(new { success = true, path = emu.Controller.CurrentRomName, name = emu.Controller.CurrentRomName }));
            _lite.MapPost("/api/ui/show-menu", () => ToolResults.Ok(new { success = true }));
            _lite.MapPost("/api/ui/hide-menu", () => ToolResults.Ok(new { success = true }));
            _lite.MapPost("/api/navigation/go-to-emulator", async () =>
            {
                if (CloseOverlay != null) await CloseOverlay();
                return ToolResults.Ok(new { success = true });
            });
        }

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
