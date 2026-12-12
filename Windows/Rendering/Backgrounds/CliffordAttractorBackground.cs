namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.CliffordAttractorPixels (Lite draws the same one).</summary>
    public class CliffordAttractorBackground : PixelD2DBackground
    {
        public CliffordAttractorBackground() : base(new NesEmulator.Backgrounds.CliffordAttractorPixels()) { }
    }
}
