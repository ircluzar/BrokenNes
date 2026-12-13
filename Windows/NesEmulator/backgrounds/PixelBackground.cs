using System;
using System.Collections.Generic;

namespace NesEmulator.Backgrounds;

/// <summary>
/// A background (the area around the game picture) as a small BGRA pixel generator with no drawing API.
/// Windows wraps each one in a Direct2D bitmap (BrokenNes.Windows.Rendering.PixelD2DBackground);
/// Lite scales the same pixels into a canvas behind the picture. Add a generator here and both apps get it.
/// </summary>
public abstract class PixelBackground
{
    public abstract int PixelWidth { get; }
    public abstract int PixelHeight { get; }
    /// <summary>How opaque the desktop draws it over black (Lite uses the same value).</summary>
    public virtual float Opacity => 1f;
    /// <summary>Advances the animation clock.</summary>
    public abstract void Update(double deltaTime);
    /// <summary>Recomputes the pixels when the generator's own interval has passed; calls Publish when it did.</summary>
    protected abstract void Regenerate();

    private byte[]? latest;
    private int version;
    /// <summary>BGRA, PixelWidth x PixelHeight; null until the first Regenerate published.</summary>
    public byte[]? Pixels => latest;
    /// <summary>Bumped on every Publish so a drawer can skip unchanged frames.</summary>
    public int Version => version;
    protected void Publish(byte[] bgra) { latest = bgra; version++; }
    /// <summary>Runs Regenerate (subject to the generator's interval); returns true when new pixels were published.</summary>
    public bool Refresh() { int v = version; Regenerate(); return version != v; }
}

/// <summary>Solid black (the desktop's "None (Black)").</summary>
public sealed class BlackPixels : PixelBackground
{
    private bool done;
    public override int PixelWidth => 1;
    public override int PixelHeight => 1;
    public override void Update(double deltaTime) { }
    protected override void Regenerate() { if (!done) { done = true; Publish(new byte[] { 0, 0, 0, 255 }); } }
}

/// <summary>
/// The shared background list in the desktop's menu names ("Gradient (Default)", "None (Black)", then A-Z by class name).
/// Explicit (no reflection) so Lite's AOT/trimmed build keeps every one.
/// </summary>
public static class BackgroundCatalog
{
    public const string Default = "Gradient (Default)";
    public const string Black = "None (Black)";
    /// <summary>"Random" (the default since 2026-12-12): one of the animated backgrounds, a fresh pick at app start and every Close Rom.</summary>
    public const string Random = "Random";
    /// <summary>Backgrounds Random never picks (plain or measured too slow/broken in Lite AOT). The gradient and black are never in the pool.</summary>
    public static readonly HashSet<string> RandomExcluded = new(StringComparer.OrdinalIgnoreCase) { };
    private static readonly System.Random rng = new();
    private static string lastPick = "";

    /// <summary>The animated backgrounds Random picks from.</summary>
    public static IReadOnlyList<string> RandomPool
    {
        get { var l = new List<string>(); foreach (var b in all) if (!RandomExcluded.Contains(b.Name)) l.Add(b.Name); return l; }
    }

    /// <summary>A random animated background name (never the same as the previous pick when there is a choice).</summary>
    public static string PickRandom()
    {
        var pool = RandomPool;
        if (pool.Count == 0) return Default;
        string pick;
        do pick = pool[rng.Next(pool.Count)]; while (pool.Count > 1 && pick == lastPick);
        return lastPick = pick;
    }

    /// <summary>The concrete name for a menu name: Random resolves to a fresh pick, anything else is itself.</summary>
    public static string Resolve(string? name) => string.Equals(name, Random, StringComparison.OrdinalIgnoreCase) ? PickRandom() : (name ?? Default);

    private static readonly (string Name, Func<PixelBackground> Make)[] all =
    {
        ("AnimatedBubble", () => new AnimatedBubblePixels()),
        ("AnimatedWave", () => new AnimatedWavePixels()),
        ("BelousovZhabotinsky", () => new BelousovZhabotinskyPixels()),
        ("BreathingGradients", () => new BreathingGradientsPixels()),
        ("CalmWaterReflection", () => new CalmWaterReflectionPixels()),
        ("CliffordAttractor", () => new CliffordAttractorPixels()),
        ("ComplexDomainColoring", () => new ComplexDomainColoringPixels()),
        ("DeJongAttractor", () => new DeJongAttractorPixels()),
        ("DriftingClouds", () => new DriftingCloudsPixels()),
        ("FlowingAurora", () => new FlowingAuroraPixels()),
        ("FractalFlame", () => new FractalFlamePixels()),
        ("GentleRipples", () => new GentleRipplesPixels()),
        ("HenonMap", () => new HenonMapPixels()),
        ("HopfBifurcation", () => new HopfBifurcationPixels()),
        ("IkedaMap", () => new IkedaMapPixels()),
        ("JuliaSet", () => new JuliaSetPixels()),
        ("LavaLamp", () => new LavaLampPixels()),
        ("LogisticMapBifurcation", () => new LogisticMapBifurcationPixels()),
        ("LorenzAttractor", () => new LorenzAttractorPixels()),
        ("MandelbrotDrift", () => new MandelbrotDriftPixels()),
        ("PerlinNoise", () => new PerlinNoisePixels()),
        ("PlasmaFlow", () => new PlasmaFlowPixels()),
        ("ReactDiffusion", () => new ReactDiffusionPixels()),
        ("RosslerAttractor", () => new RosslerAttractorPixels()),
        ("SpiralGalaxy", () => new SpiralGalaxyPixels()),
        ("StarfieldDrift", () => new StarfieldDriftPixels()),
        ("VoronoiDrift", () => new VoronoiDriftPixels()),
    };

    /// <summary>Menu names in menu order (same list the desktop builds by reflection).</summary>
    public static IReadOnlyList<string> Names
    {
        get
        {
            var l = new List<string> { Random, Default, Black };
            foreach (var b in all) l.Add(b.Name);
            return l;
        }
    }

    /// <summary>Makes a generator by menu name (or class name without "Background"); unknown names give the default gradient.</summary>
    public static PixelBackground Create(string? name)
    {
        name = Resolve(name);
        if (string.Equals(name, Black, StringComparison.OrdinalIgnoreCase) || string.Equals(name, "Black", StringComparison.OrdinalIgnoreCase)) return new BlackPixels();
        foreach (var b in all) if (string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase)) return b.Make();
        return new StaticGradientPixels();
    }
}
