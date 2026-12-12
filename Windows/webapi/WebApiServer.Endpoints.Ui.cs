using System;
using System.Windows.Forms;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace BrokenNes.Windows.WebApi
{
    public partial class WebApiServer
    {
        /// <summary>
        /// Register UI Control API endpoints
        /// </summary>
        /// <summary>Set by MainForm: the live menu bar against the shared menu model (MenuModelBinder.Dump).</summary>
        public static Func<object>? MenuDump;

        private void RegisterUIEndpoints(WebApplication app)
        {
            // GET /api/menu - the menu bar as a tree, each item with its shared-model id, plus the drift against the model
            // (unmatched = desktop items the model lacks, missing = model items the desktop shows neither live nor greyed)
            app.MapGet("/api/menu", () =>
            {
                var dump = MenuDump;
                if (dump == null) return Results.BadRequest(new { success = false, error = "menu not built yet" });
                try
                {
                    object? r = null;
                    if (_uiControl != null && _uiControl.InvokeRequired) _uiControl.Invoke(() => { r = dump(); });
                    else r = dump();
                    return Results.Ok(r);
                }
                catch (Exception ex) { return Results.BadRequest(new { success = false, error = ex.Message }); }
            });

            // POST /api/ui/close-menus - Close all open menus
            app.MapPost("/api/ui/close-menus", () =>
            {
                if (_closeAllMenus == null)
                {
                    return Results.BadRequest(new { success = false, error = "Close menus handler not available" });
                }

                try
                {
                    // Invoke on UI thread if we have a control reference
                    if (_uiControl != null && _uiControl.InvokeRequired)
                    {
                        _uiControl.Invoke(_closeAllMenus);
                    }
                    else
                    {
                        _closeAllMenus();
                    }

                    return Results.Ok(new { success = true });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new
                    {
                        success = false,
                        error = ex.Message
                    });
                }
            });
            
            // POST /api/ui/toggle-fullscreen - Toggle fullscreen mode
            app.MapPost("/api/ui/toggle-fullscreen", () =>
            {
                if (_toggleFullscreen == null)
                {
                    return Results.BadRequest(new { success = false, error = "Toggle fullscreen handler not available" });
                }

                try
                {
                    // Invoke on UI thread if we have a control reference
                    if (_uiControl != null && _uiControl.InvokeRequired)
                    {
                        _uiControl.Invoke(_toggleFullscreen);
                    }
                    else
                    {
                        _toggleFullscreen();
                    }

                    return Results.Ok(new { success = true });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new
                    {
                        success = false,
                        error = ex.Message
                    });
                }
            });

            // POST /api/ui/hide-menu - Hide the top menu bar
            app.MapPost("/api/ui/hide-menu", () =>
            {
                if (_hideMenu == null)
                {
                    return Results.BadRequest(new { success = false, error = "Hide menu handler not available" });
                }

                try
                {
                    // Invoke on UI thread if we have a control reference
                    if (_uiControl != null && _uiControl.InvokeRequired)
                    {
                        _uiControl.Invoke(_hideMenu);
                    }
                    else
                    {
                        _hideMenu();
                    }

                    return Results.Ok(new { success = true });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new
                    {
                        success = false,
                        error = ex.Message
                    });
                }
            });

            // POST /api/ui/show-menu - Show the top menu bar
            app.MapPost("/api/ui/show-menu", () =>
            {
                if (_showMenu == null)
                {
                    return Results.BadRequest(new { success = false, error = "Show menu handler not available" });
                }

                try
                {
                    // Invoke on UI thread if we have a control reference
                    if (_uiControl != null && _uiControl.InvokeRequired)
                    {
                        _uiControl.Invoke(_showMenu);
                    }
                    else
                    {
                        _showMenu();
                    }

                    return Results.Ok(new { success = true });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new
                    {
                        success = false,
                        error = ex.Message
                    });
                }
            });

            // POST /api/ui/controller/{playerNumber}/config - Open player controller config dialog
            app.MapPost("/api/ui/controller/{playerNumber:int}/config", (int playerNumber) =>
            {
                if (playerNumber < 1 || playerNumber > 2)
                {
                    return Results.BadRequest(new { success = false, error = "Only player 1 or 2 is supported" });
                }

                if (_openControllerConfig == null)
                {
                    return Results.BadRequest(new { success = false, error = "Controller config handler not available" });
                }

                try
                {
                    if (_uiControl != null && _uiControl.InvokeRequired)
                    {
                        _uiControl.Invoke(new Action(() => _openControllerConfig(playerNumber)));
                    }
                    else
                    {
                        _openControllerConfig(playerNumber);
                    }

                    return Results.Ok(new { success = true });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new
                    {
                        success = false,
                        error = ex.Message
                    });
                }
            });
        }
    }
}
