namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.LorenzAttractorPixels (Lite draws the same one).</summary>
    public class LorenzAttractorBackground : PixelD2DBackground
    {
        public LorenzAttractorBackground() : base(new NesEmulator.Backgrounds.LorenzAttractorPixels()) { }
    }
}
