namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.MandelbrotDriftPixels (Lite draws the same one).</summary>
    public class MandelbrotDriftBackground : PixelD2DBackground
    {
        public MandelbrotDriftBackground() : base(new NesEmulator.Backgrounds.MandelbrotDriftPixels()) { }
    }
}
