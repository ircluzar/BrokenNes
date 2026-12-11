using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using NesEmulator.ToolApi;

namespace BrokenNes.Windows.WebApi
{
    public partial class WebApiServer
    {
        private ToolApi? _toolApi;

        /// <summary>The shared tool endpoints (NesEmulator/toolapi), wired to this server's hooks. The hooks are read at call time, so a
        /// hook the main form sets after the server starts is seen, as before.</summary>
        private ToolApi ToolApiInstance => _toolApi ??= new ToolApi
        {
            _getNes = () => _getNes(),
            _getCorruptor = () => _getCorruptor(),
            _setCrashBehavior = _setCrashBehavior == null ? null : behavior =>
            {
                // it rebuilds the config menus: on the UI thread
                if (_uiControl != null && _uiControl.InvokeRequired) _uiControl.Invoke(() => _setCrashBehavior(behavior));
                else _setCrashBehavior(behavior);
            },
            GetConsoleSession = () => GetConsoleSession?.Invoke(),
            ExternalChange = s => ExternalChange?.Invoke(s),
            ImagineUnlocked = () => IsImagineUnlockedAsync(),
            GetConsoleGh = () => GetConsoleGh?.Invoke(),
            GetFarmInfo = () => GetFarmInfo?.Invoke()!,
            PickStockpilePath = save => PickStockpilePath?.Invoke(save),
            GetStockpileFolder = () => GetStockpileFolder?.Invoke()!,
            GetTrueDomainSizes = () => GetTrueDomainSizes?.Invoke() ?? false,
            SetTrueDomainSizes = on => SetTrueDomainSizes?.Invoke(on),
            BetweenFrames = work => ConsoleBetweenFrames != null ? ConsoleBetweenFrames(work) : work(),   // the emulation lock: the frame loop is held while a repro runs
        };

        /// <summary>Every shared route on ASP.NET with its own path and verb; the body is read by ASP.NET (HttpToolRequest) and the answer
        /// goes out as Results.Ok / Results.BadRequest / Results.NotFound with the value the handler built - the same responses as when
        /// these handlers lived in this class.</summary>
        private void MapToolApi(WebApplication app)
        {
            foreach (var route in ToolApiInstance.Router.Routes)
            {
                var r = route;
                var param = r.ParameterName;
                app.MapMethods(r.Template, new[] { r.Verb }, async (HttpContext ctx) =>
                {
                    string? value = param != null && ctx.Request.RouteValues.TryGetValue(param, out var v) ? v?.ToString() : null;
                    var result = await r.Handler(new ToolContext(new HttpToolRequest(ctx)), value);
                    return result.Kind switch
                    {
                        ToolResultKind.Ok => Results.Ok(result.Value),
                        ToolResultKind.NotFound => Results.NotFound(result.Value),
                        _ => Results.BadRequest(result.Value),
                    };
                });
            }
        }

        private sealed class HttpToolRequest : ToolRequest
        {
            private readonly HttpContext _ctx;
            public HttpToolRequest(HttpContext ctx) { _ctx = ctx; }
            public override long? ContentLength => _ctx.Request.ContentLength;
            public override string? QueryValue(string key) => _ctx.Request.Query[key] is { Count: > 0 } q ? q[0] : null;
            public override async Task<T?> ReadFromJsonAsync<T>(System.Text.Json.JsonSerializerOptions? options = null) where T : default
                => options == null ? await _ctx.Request.ReadFromJsonAsync<T>() : await _ctx.Request.ReadFromJsonAsync<T>(options);
        }
    }
}
