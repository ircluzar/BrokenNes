using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using BrokenNes;
using NesEmulator.Systems;

namespace NesEmulator.ToolApi
{
    /// <summary>
    /// The same-seed check (docs/projects/lite-align-plan.md L4/L6): seed the corruptor, read the frame's hash, and one repeatable run that
    /// both apps answer the same way - load a state, seed, blast and/or put a Butchering preset on, run N frames with no pads, hash the picture,
    /// then put the game back as it was. A state taken on the desktop and fed to Lite (or the other way) must give the same hash.
    /// </summary>
    public sealed partial class ToolApi
    {
        /// <summary>Runs work between frames, with the host's frame loop held off (desktop: its emulation lock); null = run it directly (Lite's one thread).</summary>
        public Func<Func<object>, object>? BetweenFrames { get; set; }

        private T Locked<T>(Func<T> work) => BetweenFrames != null ? (T)BetweenFrames(() => work()!) : work();

        public sealed class SeedRequest { public int Seed { get; set; } }

        public sealed class ReproRequest
        {
            /// <summary>The state to start from: the NES's state text, or a console session's state in base64. Empty = the game as it is now.</summary>
            public string? State { get; set; }
            public int Seed { get; set; } = 1;
            /// <summary>Blast once (the corruptor's blast type and intensity) after the seed.</summary>
            public bool Blast { get; set; }
            public string? BlastType { get; set; }
            public int? Intensity { get; set; }
            /// <summary>Only these RTC domains for the blast (e.g. ["RAM"]); null = the current selection.</summary>
            public List<string>? Domains { get; set; }
            /// <summary>A built-in Butchering preset (Webmodules/ButcheringMode/builtins/&lt;console&gt;.json) put on before the frames run.</summary>
            public string? ButcherPreset { get; set; }
            public ButcherSettings? Butcher { get; set; }
            public int Frames { get; set; } = 60;
            /// <summary>Put the game back to where it was afterwards (default).</summary>
            public bool Restore { get; set; } = true;
        }

        private static string Sha1(byte[] b) => Convert.ToHexString(SHA1.HashData(b)).ToLowerInvariant();
        private static byte[] Bytes(uint[] px) { var b = new byte[px.Length * 4]; Buffer.BlockCopy(px, 0, b, 0, b.Length); return b; }

        private string? FrameHashNow(out string console)
        {
            var s = GetConsoleSession?.Invoke();
            if (s != null) { console = Consoles.Key(s.Console); return Sha1(Bytes(s.Frame)); }
            var nes = _getNes();
            console = nes != null ? "nes" : "none";
            return nes == null ? null : Sha1(nes.GetFrameBuffer());
        }

        private void RegisterReproEndpoints(ToolRouter app)
        {
            // POST /api/tools/seed {seed} - the corruptor's generator from this seed: the next blasts repeat
            app.MapPost("/api/tools/seed", async (ToolContext context) =>
            {
                var corruptor = _getCorruptor();
                if (corruptor == null) return ToolResults.BadRequest(new { success = false, error = "Corruptor not initialized" });
                var f = await ReadOptionalAsync<SeedRequest>(context);
                if (f == null) return ToolResults.BadRequest(new { success = false, error = "send { seed }" });
                corruptor.Seed(f.Seed);
                return ToolResults.Ok(new { success = true, seed = f.Seed });
            });

            // GET /api/tools/frame-hash - SHA-1 of the picture on screen now (the NES's frame buffer, or the console session's ARGB frame)
            app.MapGet("/api/tools/frame-hash", () =>
            {
                var h = Locked(() => FrameHashNow(out string c) is { } x ? (object)new { success = true, console = c, hash = x } : new { success = false, console = c, hash = (string?)null });
                return ToolResults.Ok(h);
            });

            // POST /api/tools/repro - the repeatable run (ReproRequest); answers the hash, the state it started from and what it ran on
            app.MapPost("/api/tools/repro", async (ToolContext context) =>
            {
                var corruptor = _getCorruptor();
                if (corruptor == null) return ToolResults.BadRequest(new { success = false, error = "Corruptor not initialized" });
                var f = await ReadOptionalAsync<ReproRequest>(context) ?? new ReproRequest();
                try { return ToolResults.Ok(Locked(() => Repro(corruptor, f))); }
                catch (Exception ex) { return ToolResults.BadRequest(new { success = false, error = ex.Message }); }
            });
        }

        private object Repro(Corruptor corruptor, ReproRequest f)
        {
            var s = GetConsoleSession?.Invoke();
            var nes = s == null ? _getNes() : null;
            if (s == null && nes == null) throw new InvalidOperationException("no game is running");
            if (s != null && !s.SupportsState) throw new InvalidOperationException(s.StateUnsupportedReason);

            string current = s != null ? Convert.ToBase64String(s.SaveState()) : nes!.SaveState();
            string start = string.IsNullOrEmpty(f.State) ? current : f.State!;
            void Load(string st) { if (s != null) s.LoadState(Convert.FromBase64String(st)); else nes!.LoadState(st); }

            string? oldType = corruptor.BlastType; int oldIntensity = corruptor.CorruptIntensity;
            var oldSel = corruptor.MemoryDomains.ToDictionary(d => d.Key, d => d.Selected);
            var host = ButcherHost(out string bconsole);
            var oldButcher = host?.Butcher?.Settings;
            string? hash; string console; object? blast = null; string? preset = null;
            try
            {
                if (!string.IsNullOrEmpty(f.State)) Load(start);
                if (f.BlastType != null) corruptor.BlastType = f.BlastType;
                if (f.Intensity is int i) corruptor.CorruptIntensity = i;
                if (f.Domains != null) foreach (var d in corruptor.MemoryDomains) d.Selected = f.Domains.Contains(d.Key, StringComparer.OrdinalIgnoreCase);
                corruptor.Seed(f.Seed);
                var settings = f.Butcher;
                if (settings == null && !string.IsNullOrEmpty(f.ButcherPreset))
                {
                    if (!LoadBuiltInPresets(bconsole).TryGetValue(f.ButcherPreset!, out settings)) throw new InvalidOperationException($"no built-in {bconsole} preset '{f.ButcherPreset}'");
                    preset = f.ButcherPreset;
                }
                if (settings != null)
                {
                    if (host == null) throw new InvalidOperationException("Butchering mode does not run on this game");
                    host.ApplyButcher(settings);
                }
                if (f.Blast)
                {
                    var gh = ConsoleGhHost();
                    if (gh != null) { var r = corruptor.GlitchHarvester.LiveBlast(gh); blast = new { applied = r.Applied, changed = r.Changed }; }
                    else { corruptor.Blast(nes!); blast = new { info = corruptor.LastBlastInfo }; }
                }
                for (int n = 0; n < Math.Clamp(f.Frames, 0, 36000); n++)
                {
                    if (s != null) { s.SetPad(0, default); s.SetPad(1, default); s.RunFrame(); }
                    else nes!.RunFrame();
                }
                hash = FrameHashNow(out console);
            }
            finally
            {
                if (f.Restore)
                {
                    if (f.Butcher != null || preset != null) host?.ApplyButcher(oldButcher ?? new ButcherSettings());
                    try { Load(current); } catch { }
                }
                corruptor.BlastType = oldType ?? corruptor.BlastType; corruptor.CorruptIntensity = oldIntensity;
                foreach (var d in corruptor.MemoryDomains) if (oldSel.TryGetValue(d.Key, out bool sel)) d.Selected = sel;
            }
            return new
            {
                success = true, console, hash, frames = f.Frames, seed = f.Seed, preset, blast,
                domains = corruptor.MemoryDomains.Select(d => new { key = d.Key, size = d.Size }),
                state = string.IsNullOrEmpty(f.State) ? start : null,
            };
        }
    }
}
