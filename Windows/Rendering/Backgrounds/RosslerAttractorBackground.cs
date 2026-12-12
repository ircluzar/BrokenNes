namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.RosslerAttractorPixels (Lite draws the same one).</summary>
    public class RosslerAttractorBackground : PixelD2DBackground
    {
        public RosslerAttractorBackground() : base(new NesEmulator.Backgrounds.RosslerAttractorPixels()) { }
    }
}
