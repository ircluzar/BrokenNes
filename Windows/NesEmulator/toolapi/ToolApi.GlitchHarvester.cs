using System;
using BrokenNes;
using NesEmulator;
using NesEmulator.Systems;
using BrokenNes.Windows.WebApi;
using System.Linq;
using System.Threading.Tasks;

namespace NesEmulator.ToolApi
{
    public sealed partial class ToolApi
    {
        /// <summary>
        /// Register Glitch Harvester (GH) API endpoints
        /// </summary>
        private void RegisterGlitchHarvesterEndpoints(ToolRouter app)
        {
            // GET /api/gh/base-states - Get all base states
            app.MapGet("/api/gh/base-states", () =>
            {
                var corruptor = _getCorruptor();
                if (corruptor == null)
                {
                    return ToolResults.BadRequest(new { success = false, error = "Corruptor not initialized" });
                }

                try
                {
                    var gh = corruptor.GlitchHarvester;
                    var baseStates = gh.GetAllBaseStates();
                    
                    return ToolResults.Ok(new
                    {
                        success = true,
                        selectedId = gh.SelectedBaseId,
                        baseStates = baseStates.Select(b => new
                        {
                            b.Id,
                            b.Name,
                            b.Created,
                            anchor = b.Anchor?.Kind.ToString().ToLowerInvariant() ?? "state", console = b.Game?.Console, game = b.Game?.Title
                        })
                    });
                }
                catch (Exception ex)
                {
                    return ToolResults.BadRequest(new { success = false, error = ex.Message });
                }
            });

            // POST /api/gh/base-state - Add a new base state
            app.MapPost("/api/gh/base-state", async (ToolContext context) =>
            {
                var nes = _getNes();
                var corruptor = _getCorruptor();
                var consoleGh = ConsoleGhHost();
                if ((nes == null && consoleGh == null) || corruptor == null)
                {
                    return ToolResults.BadRequest(new { success = false, error = "Emulator or corruptor not initialized" });
                }

                try
                {
                    var form = await context.Request.ReadFromJsonAsync<AddBaseStateRequest>();
                    var name = form?.Name;
                    
                    var gh = corruptor.GlitchHarvester;
                    // a console game (SNES, Game Boy, Master System, Game Gear, Genesis) takes its position as a saved state or a replay from power-on; the NES as its saved state
                    var baseState = consoleGh != null ? gh.AddBaseState(consoleGh, name) : await gh.AddBaseStateAsync(nes!, name);
                    
                    return ToolResults.Ok(new
                    {
                        success = true,
                        baseState = new
                        {
                            baseState.Id,
                            baseState.Name,
                            baseState.Created,
                            anchor = baseState.Anchor?.Kind.ToString().ToLowerInvariant() ?? "state"
                        }
                    });
                }
                catch (Exception ex)
                {
                    return ToolResults.BadRequest(new { success = false, error = ex.Message });
                }
            });

            // GET /api/gh/base-state/{id} - Get selected base state ID
            app.MapGet("/api/gh/selected-base", () =>
            {
                var corruptor = _getCorruptor();
                if (corruptor == null)
                {
                    return ToolResults.BadRequest(new { success = false, error = "Corruptor not initialized" });
                }

                var gh = corruptor.GlitchHarvester;
                return ToolResults.Ok(new
                {
                    success = true,
                    selectedId = gh.SelectedBaseId
                });
            });

            // POST /api/gh/select-base - Set selected base state
            app.MapPost("/api/gh/select-base", async (ToolContext context) =>
            {
                var corruptor = _getCorruptor();
                if (corruptor == null)
                {
                    return ToolResults.BadRequest(new { success = false, error = "Corruptor not initialized" });
                }

                try
                {
                    var form = await context.Request.ReadFromJsonAsync<SelectBaseRequest>();
                    if (form == null || string.IsNullOrEmpty(form.Id))
                    {
                        return ToolResults.BadRequest(new { success = false, error = "Invalid request" });
                    }

                    var gh = corruptor.GlitchHarvester;
                    gh.SelectBaseState(form.Id);
                    
                    return ToolResults.Ok(new
                    {
                        success = true,
                        selectedId = gh.SelectedBaseId
                    });
                }
                catch (Exception ex)
                {
                    return ToolResults.BadRequest(new { success = false, error = ex.Message });
                }
            });

            // POST /api/gh/load-base - Load base state (by ID or currently selected)
            app.MapPost("/api/gh/load-base", async (ToolContext context) =>
            {
                var nes = _getNes();
                var corruptor = _getCorruptor();
                var consoleGh = ConsoleGhHost();
                if ((nes == null && consoleGh == null) || corruptor == null)
                {
                    return ToolResults.BadRequest(new { success = false, error = "Emulator or corruptor not initialized" });
                }

                try
                {
                    var gh = corruptor.GlitchHarvester;
                    
                    // Try to read request body for optional ID
                    var form = await context.Request.ReadFromJsonAsync<LoadBaseRequest>();
                    
                    if (consoleGh != null)
                    {
                        string id = form != null && !string.IsNullOrEmpty(form.Id) ? form.Id : gh.SelectedBaseId;
                        var started = gh.LoadBase(consoleGh, id);
                        if (!started.Ok) return ToolResults.BadRequest(new { success = false, error = started.Message });
                        return ToolResults.Ok(new { success = true, message = started.Message, warnings = started.Warnings });
                    }
                    if (form != null && !string.IsNullOrEmpty(form.Id))
                    {
                        // Load specific base state by ID
                        gh.LoadBaseState(nes!, form.Id);
                    }
                    else
                    {
                        // Load currently selected base state (backward compatibility)
                        gh.LoadSelectedBase(nes!);
                    }
                    
                    return ToolResults.Ok(new
                    {
                        success = true,
                        message = "Base state loaded"
                    });
                }
                catch (Exception ex)
                {
                    return ToolResults.BadRequest(new { success = false, error = ex.Message });
                }
            });

            // DELETE /api/gh/base-state/{id} - Delete a base state
            app.MapDelete("/api/gh/base-state/{id}", (string id) =>
            {
                var corruptor = _getCorruptor();
                if (corruptor == null)
                {
                    return ToolResults.BadRequest(new { success = false, error = "Corruptor not initialized" });
                }

                try
                {
                    var gh = corruptor.GlitchHarvester;
                    gh.DeleteBaseState(id);
                    
                    return ToolResults.Ok(new
                    {
                        success = true,
                        message = "Base state deleted"
                    });
                }
                catch (Exception ex)
                {
                    return ToolResults.BadRequest(new { success = false, error = ex.Message });
                }
            });

            // GET /api/gh/load-on-operation - Get load on operation setting
            app.MapGet("/api/gh/load-on-operation", () =>
            {
                var corruptor = _getCorruptor();
                if (corruptor == null)
                {
                    return ToolResults.BadRequest(new { success = false, error = "Corruptor not initialized" });
                }

                var gh = corruptor.GlitchHarvester;
                return ToolResults.Ok(new
                {
                    success = true,
                    loadOnOperation = gh.LoadOnOperation
                });
            });

            // POST /api/gh/load-on-operation - Set load on operation setting
            app.MapPost("/api/gh/load-on-operation", async (ToolContext context) =>
            {
                var corruptor = _getCorruptor();
                if (corruptor == null)
                {
                    return ToolResults.BadRequest(new { success = false, error = "Corruptor not initialized" });
                }

                try
                {
                    var form = await context.Request.ReadFromJsonAsync<LoadOnOperationRequest>();
                    if (form == null)
                    {
                        return ToolResults.BadRequest(new { success = false, error = "Invalid request" });
                    }

                    var gh = corruptor.GlitchHarvester;
                    gh.LoadOnOperation = form.Enabled;
                    
                    return ToolResults.Ok(new
                    {
                        success = true,
                        loadOnOperation = gh.LoadOnOperation
                    });
                }
                catch (Exception ex)
                {
                    return ToolResults.BadRequest(new { success = false, error = ex.Message });
                }
            });

            // POST /api/gh/corrupt-and-stash - Corrupt and add to stash
            app.MapPost("/api/gh/corrupt-and-stash", (ToolContext context) =>
            {
                var nes = _getNes();
                var corruptor = _getCorruptor();
                var consoleGh = ConsoleGhHost();
                if ((nes == null && consoleGh == null) || corruptor == null)
                {
                    return ToolResults.BadRequest(new { success = false, error = "Emulator or corruptor not initialized" });
                }

                try
                {
                    var gh = corruptor.GlitchHarvester;
                    
                    // Try to read the request body for optional base state ID
                    CorruptAndStashRequest? form = null;
                    try
                    {
                        form = context.Request.ReadFromJsonAsync<CorruptAndStashRequest>().Result;
                    }
                    catch { /* Ignore parse errors */ }
                    
                    // Use the provided base state ID if available, otherwise use the selected one
                    var entry = consoleGh != null ? gh.CorruptAndStash(consoleGh, form?.Id) : (form?.Id != null) ? gh.CorruptAndStash(nes!, form.Id) : gh.CorruptAndStash(nes!);
                    
                    return ToolResults.Ok(new
                    {
                        success = true,
                        entry = new
                        {
                            entry.Id,
                            entry.Name,
                            entry.BaseStateId,
                            entry.Created,
                            writeCount = entry.Writes.Count,
                            summary = SummaryOf(entry), anchor = AnchorKindOf(entry)
                        }
                    });
                }
                catch (Exception ex)
                {
                    return ToolResults.BadRequest(new { success = false, error = ex.Message });
                }
            });

            // GET /api/gh/stash - Get all stash entries
            app.MapGet("/api/gh/stash", () =>
            {
                var corruptor = _getCorruptor();
                if (corruptor == null)
                {
                    return ToolResults.BadRequest(new { success = false, error = "Corruptor not initialized" });
                }

                try
                {
                    var gh = corruptor.GlitchHarvester;
                    var stash = gh.GetStash();
                    
                    return ToolResults.Ok(new
                    {
                        success = true,
                        stash = stash.Select(e => new
                        {
                            e.Id,
                            e.Name,
                            e.BaseStateId,
                            e.Created,
                            writeCount = e.Writes.Count,
                            summary = SummaryOf(e), anchor = AnchorKindOf(e), console = e.Game?.Console, game = e.Game?.Title, description = e.Description
                        })
                    });
                }
                catch (Exception ex)
                {
                    return ToolResults.BadRequest(new { success = false, error = ex.Message });
                }
            });

            // POST /api/gh/stash/{id}/replay - Replay a stash entry
            app.MapPost("/api/gh/stash/{id}/replay", (string id) =>
            {
                var nes = _getNes();
                var corruptor = _getCorruptor();
                var consoleGh = ConsoleGhHost();
                if ((nes == null && consoleGh == null) || corruptor == null)
                {
                    return ToolResults.BadRequest(new { success = false, error = "Emulator or corruptor not initialized" });
                }

                try
                {
                    var gh = corruptor.GlitchHarvester;
                    if (consoleGh != null)
                    {
                        var entry = gh.GetStashEntry(id) ?? throw new ArgumentException($"Stash entry with ID '{id}' not found");
                        var started = gh.ReplayEntry(consoleGh, entry);
                        if (!started.Ok) return ToolResults.BadRequest(new { success = false, error = started.Message });
                        return ToolResults.Ok(new { success = true, message = started.Message, warnings = started.Warnings });
                    }
                    gh.ReplayStashEntry(nes!, id);
                    
                    return ToolResults.Ok(new
                    {
                        success = true,
                        message = "Stash entry replayed"
                    });
                }
                catch (Exception ex)
                {
                    return ToolResults.BadRequest(new { success = false, error = ex.Message });
                }
            });

            // POST /api/gh/stash/{id}/promote - Promote stash entry to stockpile
            app.MapPost("/api/gh/stash/{id}/promote", (string id) =>
            {
                var corruptor = _getCorruptor();
                if (corruptor == null)
                {
                    return ToolResults.BadRequest(new { success = false, error = "Corruptor not initialized" });
                }

                try
                {
                    var gh = corruptor.GlitchHarvester;
                    var entry = gh.PromoteToStockpile(id);
                    
                    return ToolResults.Ok(new
                    {
                        success = true,
                        entry = new
                        {
                            entry.Id,
                            entry.Name,
                            entry.Created
                        }
                    });
                }
                catch (Exception ex)
                {
                    return ToolResults.BadRequest(new { success = false, error = ex.Message });
                }
            });

            // DELETE /api/gh/stash/{id} - Delete a stash entry
            app.MapDelete("/api/gh/stash/{id}", (string id) =>
            {
                var corruptor = _getCorruptor();
                if (corruptor == null)
                {
                    return ToolResults.BadRequest(new { success = false, error = "Corruptor not initialized" });
                }

                try
                {
                    var gh = corruptor.GlitchHarvester;
                    gh.DeleteStashEntry(id);
                    
                    return ToolResults.Ok(new
                    {
                        success = true,
                        message = "Stash entry deleted"
                    });
                }
                catch (Exception ex)
                {
                    return ToolResults.BadRequest(new { success = false, error = ex.Message });
                }
            });

            // DELETE /api/gh/stash - Clear all stash entries
            app.MapDelete("/api/gh/stash", () =>
            {
                var corruptor = _getCorruptor();
                if (corruptor == null)
                {
                    return ToolResults.BadRequest(new { success = false, error = "Corruptor not initialized" });
                }

                try
                {
                    var gh = corruptor.GlitchHarvester;
                    gh.ClearStash();
                    
                    return ToolResults.Ok(new
                    {
                        success = true,
                        message = "Stash cleared"
                    });
                }
                catch (Exception ex)
                {
                    return ToolResults.BadRequest(new { success = false, error = ex.Message });
                }
            });

            // GET /api/gh/stockpile - Get all stockpile entries
            app.MapGet("/api/gh/stockpile", () =>
            {
                var corruptor = _getCorruptor();
                if (corruptor == null)
                {
                    return ToolResults.BadRequest(new { success = false, error = "Corruptor not initialized" });
                }

                try
                {
                    var gh = corruptor.GlitchHarvester;
                    var stockpile = gh.GetStockpile();
                    
                    return ToolResults.Ok(new
                    {
                        success = true,
                        stockpile = stockpile.Select(e => new
                        {
                            e.Id,
                            e.Name,
                            e.BaseStateId,
                            e.Created,
                            writeCount = e.Writes.Count,
                            summary = SummaryOf(e), anchor = AnchorKindOf(e), console = e.Game?.Console, game = e.Game?.Title, description = e.Description, legacy = e.Legacy
                        })
                    });
                }
                catch (Exception ex)
                {
                    return ToolResults.BadRequest(new { success = false, error = ex.Message });
                }
            });

            // POST /api/gh/stockpile/{id}/replay - Replay a stockpile entry
            app.MapPost("/api/gh/stockpile/{id}/replay", (string id, ToolContext context) =>
            {
                var nes = _getNes();
                var corruptor = _getCorruptor();
                var consoleGh = ConsoleGhHost();
                if ((nes == null && consoleGh == null) || corruptor == null)
                {
                    return ToolResults.BadRequest(new { success = false, error = "Emulator or corruptor not initialized" });
                }

                try
                {
                    var gh = corruptor.GlitchHarvester;
                    if (consoleGh != null)
                    {
                        var entry = gh.GetStockpileEntry(id) ?? throw new ArgumentException($"Stockpile entry with ID '{id}' not found");
                        var started = gh.ReplayEntry(consoleGh, entry, allowOtherGame: AllowOtherGame(context));
                        if (!started.Ok) return ToolResults.BadRequest(new { success = false, error = started.Message });
                        return ToolResults.Ok(new { success = true, message = started.Message, warnings = started.Warnings });
                    }
                    gh.ReplayStockpileEntry(nes!, id);
                    
                    return ToolResults.Ok(new
                    {
                        success = true,
                        message = "Stockpile entry replayed"
                    });
                }
                catch (Exception ex)
                {
                    return ToolResults.BadRequest(new { success = false, error = ex.Message });
                }
            });

            // PUT /api/gh/stockpile/{id}/rename - Rename a stockpile entry
            app.MapPut("/api/gh/stockpile/{id}/rename", async (string id, ToolContext context) =>
            {
                var corruptor = _getCorruptor();
                if (corruptor == null)
                {
                    return ToolResults.BadRequest(new { success = false, error = "Corruptor not initialized" });
                }

                try
                {
                    var form = await context.Request.ReadFromJsonAsync<RenameRequest>();
                    if (form == null || string.IsNullOrWhiteSpace(form.Name))
                    {
                        return ToolResults.BadRequest(new { success = false, error = "Invalid request" });
                    }

                    var gh = corruptor.GlitchHarvester;
                    gh.RenameStockpileEntry(id, form.Name);
                    if (form.Description != null) gh.DescribeStockpileEntry(id, form.Description);
                    
                    return ToolResults.Ok(new
                    {
                        success = true,
                        message = "Stockpile entry renamed"
                    });
                }
                catch (Exception ex)
                {
                    return ToolResults.BadRequest(new { success = false, error = ex.Message });
                }
            });

            // DELETE /api/gh/stockpile/{id} - Delete a stockpile entry
            app.MapDelete("/api/gh/stockpile/{id}", (string id) =>
            {
                var corruptor = _getCorruptor();
                if (corruptor == null)
                {
                    return ToolResults.BadRequest(new { success = false, error = "Corruptor not initialized" });
                }

                try
                {
                    var gh = corruptor.GlitchHarvester;
                    gh.DeleteStockpileEntry(id);
                    
                    return ToolResults.Ok(new
                    {
                        success = true,
                        message = "Stockpile entry deleted"
                    });
                }
                catch (Exception ex)
                {
                    return ToolResults.BadRequest(new { success = false, error = ex.Message });
                }
            });

            // GET /api/gh/stockpile/export - Export stockpile as JSON
            app.MapGet("/api/gh/stockpile/export", () =>
            {
                var corruptor = _getCorruptor();
                if (corruptor == null)
                {
                    return ToolResults.BadRequest(new { success = false, error = "Corruptor not initialized" });
                }

                try
                {
                    var gh = corruptor.GlitchHarvester;
                    var json = gh.ExportStockpile();
                    
                    return ToolResults.Ok(new
                    {
                        success = true,
                        json = json
                    });
                }
                catch (Exception ex)
                {
                    return ToolResults.BadRequest(new { success = false, error = ex.Message });
                }
            });

            // POST /api/gh/stockpile/import - Import stockpile from JSON
            app.MapPost("/api/gh/stockpile/import", async (ToolContext context) =>
            {
                var corruptor = _getCorruptor();
                if (corruptor == null)
                {
                    return ToolResults.BadRequest(new { success = false, error = "Corruptor not initialized" });
                }

                try
                {
                    var form = await context.Request.ReadFromJsonAsync<ImportRequest>();
                    if (form == null || string.IsNullOrWhiteSpace(form.Json))
                    {
                        return ToolResults.BadRequest(new { success = false, error = "Invalid request" });
                    }

                    var gh = corruptor.GlitchHarvester;
                    var result = gh.ImportStockpile(form.Json);
                    return ToolResults.Ok(new
                    {
                        success = true,
                        message = "Stockpile imported: " + result.Summary,
                        imported = result.Added,
                        refusals = result.Refusals,
                        warnings = result.Warnings
                    });
                }
                catch (Exception ex)
                {
                    return ToolResults.BadRequest(new { success = false, error = ex.Message });
                }
            });
        }
    }
}
