namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.DeJongAttractorPixels (Lite draws the same one).</summary>
    public class DeJongAttractorBackground : PixelD2DBackground
    {
        public DeJongAttractorBackground() : base(new NesEmulator.Backgrounds.DeJongAttractorPixels()) { }
    }
}
