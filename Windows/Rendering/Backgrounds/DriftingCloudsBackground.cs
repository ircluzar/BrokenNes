namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.DriftingCloudsPixels (Lite draws the same one).</summary>
    public class DriftingCloudsBackground : PixelD2DBackground
    {
        public DriftingCloudsBackground() : base(new NesEmulator.Backgrounds.DriftingCloudsPixels()) { }
    }
}
