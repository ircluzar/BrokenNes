using System;
using System.Collections.Generic;
using System.Linq;

namespace NesEmulator.NullProviders;

/// <summary>
/// "Random" (the default since 2026-12-12): draws one of the animated providers, picked at random. A fresh pick each time the
/// idle screen starts over (a new NES or the Lite idle counter going back to 0, i.e. app start and every Close Rom) or Reroll().
/// Shared by Lite and the desktop: both resolve "Random" through NullProviderRegistry.
/// </summary>
public class RandomNullProvider : INullProvider
{
    public const string Name = "Random";
    public string DisplayName => Name;
    public string Description => "A different animated idle screen each time";

    /// <summary>Providers never picked by Random: the plain ones (Static, Void) and any measured too slow or broken in Lite AOT.</summary>
    public static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase) { "Static", "Void", Name,
        // measured in Lite AOT 2026-12-12 (UAT/lite/test-lite-menubar.mjs --bench): Flow (Perlin noise field) costs ~11 ms a frame, too slow for 60 fps idle
        "Flow" };

    private static readonly Random rng = new();
    private INullProvider? current;
    private int lastFrame = int.MinValue;

    /// <summary>The display name of the provider being shown now ("" before the first frame).</summary>
    public string CurrentName => current?.DisplayName ?? "";

    public static IReadOnlyList<string> Pool =>
        NullProviderRegistry.GetAvailableProviders().Where(n => !Excluded.Contains(n)).ToList();

    public void Reroll()
    {
        var pool = Pool;
        if (pool.Count == 0) { current = NullProviderRegistry.GetDefaultProvider(); return; }
        string pick;
        do pick = pool[rng.Next(pool.Count)];
        while (pool.Count > 1 && current != null && string.Equals(pick, current.DisplayName, StringComparison.OrdinalIgnoreCase));
        current = NullProviderRegistry.GetProvider(pick);
    }

    public void GenerateFrame(byte[] frameBuffer, int frameCounter)
    {
        if (current == null || frameCounter < lastFrame) Reroll();
        lastFrame = frameCounter;
        current!.GenerateFrame(frameBuffer, frameCounter);
    }
}
