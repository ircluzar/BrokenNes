namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.FractalFlamePixels (Lite draws the same one).</summary>
    public class FractalFlameBackground : PixelD2DBackground
    {
        public FractalFlameBackground() : base(new NesEmulator.Backgrounds.FractalFlamePixels()) { }
    }
}
