using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;

namespace NesEmulator.ToolApi
{
    // Transport-neutral endpoint layer for the corruption tool pages (Glitch Harvester / RTC, Corruption Slop, Butchering Mode).
    // The handlers are written once (ToolApi.*.cs) against ToolRouter / ToolContext / ToolResults. The desktop HTTP server maps every
    // route onto ASP.NET (WebApiServer.ToolApi.cs: same paths, same verbs, Results.Ok / Results.BadRequest, the request body read by
    // ASP.NET itself), so desktop behaviour is unchanged. BrokenNes Lite calls the same routes in-process through a [JSInvokable] host
    // (WebLite/Services/ToolApiHost.cs) that shared/webapi.js reaches with its in-browser transport.

    public enum ToolResultKind { Ok, BadRequest, NotFound }

    public sealed class ToolResult
    {
        public ToolResultKind Kind { get; init; }
        public object? Value { get; init; }
        public int Status => Kind switch { ToolResultKind.Ok => 200, ToolResultKind.NotFound => 404, _ => 400 };
    }

    public static class ToolResults
    {
        public static ToolResult Ok(object? value = null) => new() { Kind = ToolResultKind.Ok, Value = value };
        public static ToolResult BadRequest(object? value = null) => new() { Kind = ToolResultKind.BadRequest, Value = value };
        public static ToolResult NotFound(object? value = null) => new() { Kind = ToolResultKind.NotFound, Value = value };
    }

    /// <summary>The request as a handler sees it: the JSON body, its length, the query string.</summary>
    public abstract class ToolRequest
    {
        public abstract Task<T?> ReadFromJsonAsync<T>(JsonSerializerOptions? options = null);
        public abstract long? ContentLength { get; }
        public abstract string? QueryValue(string key);
    }

    public sealed class ToolContext
    {
        public ToolContext(ToolRequest request) { Request = request; }
        public ToolRequest Request { get; }
    }

    /// <summary>An in-process request (BrokenNes Lite): the body is a JSON string, read with the web defaults ASP.NET uses.</summary>
    public sealed class StringToolRequest : ToolRequest
    {
        public static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
        private readonly string? _body;
        private readonly Dictionary<string, string> _query;
        public StringToolRequest(string? body, Dictionary<string, string>? query) { _body = body; _query = query ?? new(StringComparer.OrdinalIgnoreCase); }
        public override long? ContentLength => _body?.Length ?? 0;
        public override string? QueryValue(string key) => _query.TryGetValue(key, out var v) ? v : null;
        public override Task<T?> ReadFromJsonAsync<T>(JsonSerializerOptions? options = null) where T : default
        {
            if (string.IsNullOrWhiteSpace(_body)) throw new JsonException("The request body is empty.");
            return Task.FromResult(JsonSerializer.Deserialize<T>(_body, options ?? WebJson));
        }
    }

    public delegate Task<ToolResult> ToolHandler(ToolContext context, string? routeValue);

    public sealed class ToolRoute
    {
        public ToolRoute(string verb, string template, ToolHandler handler)
        {
            Verb = verb; Template = template; Handler = handler;
            Segments = template.Trim('/').Split('/');
        }
        public string Verb { get; }
        public string Template { get; }
        public ToolHandler Handler { get; }
        internal string[] Segments { get; }
        /// <summary>The route parameter's name ({id}, {name}), or null when the route has none.</summary>
        public string? ParameterName
        {
            get { foreach (var s in Segments) if (s.StartsWith('{')) return s.Trim('{', '}'); return null; }
        }

        public bool TryMatch(string verb, string path, out string? routeValue)
        {
            routeValue = null;
            if (!string.Equals(verb, Verb, StringComparison.OrdinalIgnoreCase)) return false;
            var parts = path.Trim('/').Split('/');
            if (parts.Length != Segments.Length) return false;
            for (int i = 0; i < parts.Length; i++)
            {
                if (Segments[i].StartsWith('{')) { if (parts[i].Length == 0) return false; routeValue = Uri.UnescapeDataString(parts[i]); }
                else if (!string.Equals(Segments[i], parts[i], StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }
    }

    /// <summary>Collects the routes. MapGet/MapPost/MapPut/MapDelete keep the ASP.NET minimal-API shapes the handlers were written in.</summary>
    public sealed class ToolRouter
    {
        public List<ToolRoute> Routes { get; } = new();

        private void Add(string verb, string t, ToolHandler h) => Routes.Add(new ToolRoute(verb, t, h));

        private static ToolHandler W(Func<ToolResult> f) => (c, v) => Task.FromResult(f());
        private static ToolHandler W(Func<Task<ToolResult>> f) => (c, v) => f();
        private static ToolHandler W(Func<ToolContext, ToolResult> f) => (c, v) => Task.FromResult(f(c));
        private static ToolHandler W(Func<ToolContext, Task<ToolResult>> f) => (c, v) => f(c);
        private static ToolHandler W(Func<string, ToolResult> f) => (c, v) => Task.FromResult(f(v!));
        private static ToolHandler W(Func<string, Task<ToolResult>> f) => (c, v) => f(v!);
        private static ToolHandler W(Func<string, ToolContext, ToolResult> f) => (c, v) => Task.FromResult(f(v!, c));
        private static ToolHandler W(Func<string, ToolContext, Task<ToolResult>> f) => (c, v) => f(v!, c);

        public void MapGet(string t, Func<ToolResult> h) => Add("GET", t, W(h));
        public void MapGet(string t, Func<Task<ToolResult>> h) => Add("GET", t, W(h));
        public void MapGet(string t, Func<ToolContext, ToolResult> h) => Add("GET", t, W(h));
        public void MapGet(string t, Func<ToolContext, Task<ToolResult>> h) => Add("GET", t, W(h));
        public void MapGet(string t, Func<string, ToolResult> h) => Add("GET", t, W(h));
        public void MapGet(string t, Func<string, Task<ToolResult>> h) => Add("GET", t, W(h));

        public void MapPost(string t, Func<ToolResult> h) => Add("POST", t, W(h));
        public void MapPost(string t, Func<Task<ToolResult>> h) => Add("POST", t, W(h));
        public void MapPost(string t, Func<ToolContext, ToolResult> h) => Add("POST", t, W(h));
        public void MapPost(string t, Func<ToolContext, Task<ToolResult>> h) => Add("POST", t, W(h));
        public void MapPost(string t, Func<string, ToolResult> h) => Add("POST", t, W(h));
        public void MapPost(string t, Func<string, Task<ToolResult>> h) => Add("POST", t, W(h));
        public void MapPost(string t, Func<string, ToolContext, ToolResult> h) => Add("POST", t, W(h));
        public void MapPost(string t, Func<string, ToolContext, Task<ToolResult>> h) => Add("POST", t, W(h));

        public void MapPut(string t, Func<string, ToolContext, Task<ToolResult>> h) => Add("PUT", t, W(h));
        public void MapPut(string t, Func<ToolContext, Task<ToolResult>> h) => Add("PUT", t, W(h));

        public void MapDelete(string t, Func<ToolResult> h) => Add("DELETE", t, W(h));
        public void MapDelete(string t, Func<string, ToolResult> h) => Add("DELETE", t, W(h));

        public ToolRoute? Find(string verb, string path, out string? routeValue)
        {
            foreach (var r in Routes) if (r.TryMatch(verb, path, out routeValue)) return r;
            routeValue = null;
            return null;
        }
    }
}
