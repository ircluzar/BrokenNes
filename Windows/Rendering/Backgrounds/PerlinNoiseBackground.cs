namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.PerlinNoisePixels (Lite draws the same one).</summary>
    public class PerlinNoiseBackground : PixelD2DBackground
    {
        public PerlinNoiseBackground() : base(new NesEmulator.Backgrounds.PerlinNoisePixels()) { }
    }
}
