using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.JSInterop;

namespace BrokenNes.Services
{
    /// <summary>
    /// The idle screen's Random picks, readable from the page (DotNet.invokeMethodAsync('BrokenNesLite', 'IdleShown')) without opening a tool,
    /// and the cost of every null provider / background measured right here in WASM (IdleBench): UAT/lite/test-lite-menubar.mjs.
    /// </summary>
    public static class IdleProbe
    {
        [JSInvokable("IdleShown")]
        public static string IdleShown() =>
            NesEmulator.NES.PreferredNullProvider + "|" + NesEmulator.NullProviders.NullProviderRegistry.ResolveShown(NesEmulator.NES.PreferredNullProvider);

        /// <summary>Tab-separated lines: kind, name, ms per frame, frames timed, in the Random pool (1/0).</summary>
        [JSInvokable("IdleBench")]
        public static string IdleBench()
        {
            var sb = new System.Text.StringBuilder();
            var buf = new byte[256 * 240 * 4];
            var pool = NesEmulator.NullProviders.RandomNullProvider.Pool;
            foreach (var n in NesEmulator.NullProviders.NullProviderRegistry.GetAvailableProviders())
            {
                if (n == NesEmulator.NullProviders.RandomNullProvider.Name) continue;
                var p = NesEmulator.NullProviders.NullProviderRegistry.GetProvider(n);
                p.GenerateFrame(buf, 0);
                var sw = System.Diagnostics.Stopwatch.StartNew(); int k = 0;
                while (k < 120 && (k < 5 || sw.ElapsedMilliseconds < 1500)) p.GenerateFrame(buf, ++k);
                sb.Append("provider\t").Append(n).Append('\t').Append((sw.Elapsed.TotalMilliseconds / k).ToString("F3", System.Globalization.CultureInfo.InvariantCulture)).Append('\t').Append(k).Append('\t').Append(pool.Contains(n) ? 1 : 0).Append('\n');
            }
            var bpool = NesEmulator.Backgrounds.BackgroundCatalog.RandomPool;
            foreach (var n in NesEmulator.Backgrounds.BackgroundCatalog.Names)
            {
                if (n == NesEmulator.Backgrounds.BackgroundCatalog.Random) continue;
                var g = NesEmulator.Backgrounds.BackgroundCatalog.Create(n);
                g.Update(0.05); g.Refresh();
                var sw = System.Diagnostics.Stopwatch.StartNew(); int k = 0;
                while (k < 60 && (k < 3 || sw.ElapsedMilliseconds < 1500)) { g.Update(0.05); g.Refresh(); k++; }
                sb.Append("background\t").Append(n).Append('\t').Append((sw.Elapsed.TotalMilliseconds / k).ToString("F3", System.Globalization.CultureInfo.InvariantCulture)).Append('\t').Append(k).Append('\t').Append(bpool.Contains(n) ? 1 : 0).Append('\n');
            }
            return sb.ToString();
        }
    }
}
