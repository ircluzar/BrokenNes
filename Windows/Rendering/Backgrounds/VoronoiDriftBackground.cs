namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.VoronoiDriftPixels (Lite draws the same one).</summary>
    public class VoronoiDriftBackground : PixelD2DBackground
    {
        public VoronoiDriftBackground() : base(new NesEmulator.Backgrounds.VoronoiDriftPixels()) { }
    }
}
