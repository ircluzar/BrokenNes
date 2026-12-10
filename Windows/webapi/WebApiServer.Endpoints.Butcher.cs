using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using NesEmulator;

namespace BrokenNes.Windows.WebApi
{
    public partial class WebApiServer
    {
        // Butchering mode (docs/projects/butchering-mode-plan.md, engine NesEmulator/corruption/Butcher.cs). The webmodule takes the
        // entry savestate through /api/gh and drives the engine here: its reach on the running game, its controls, named presets.
        /// <summary>The Butchering popout window (MainForm.ButcherPopout.cs): status / open / dock / exit / prompt.</summary>
        public Func<string, System.Threading.Tasks.Task<object>>? ButcherPopoutControl { get; set; }

        // The Butchering routes moved to shared code (NesEmulator/toolapi/ToolApi.Butcher.cs, mapped by WebApiServer.ToolApi.cs);
        // only the desktop popout window's routes stay here.
        private void RegisterButcherEndpoints(WebApplication app)
        {
            // GET /api/butcher/popout - is the popout window open; POST /api/butcher/popout/{open|dock|exit|prompt} - drive it as the
            // panel's Pop out button and the close prompt's answers do (desktop only; tests and screenshots).
            app.MapGet("/api/butcher/popout", async () =>
                ButcherPopoutControl == null ? Results.Ok(new { success = false, error = "not available" }) : Results.Ok(await ButcherPopoutControl("status")));
            app.MapPost("/api/butcher/popout/{action}", async (string action) =>
                ButcherPopoutControl == null ? Results.Ok(new { success = false, error = "not available" })
                : action is "open" or "dock" or "exit" or "prompt" ? Results.Ok(await ButcherPopoutControl(action))
                : Results.Ok(new { success = false, error = "action: open, dock, exit or prompt" }));
        }
    }
}
