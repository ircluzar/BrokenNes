namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.LogisticMapBifurcationPixels (Lite draws the same one).</summary>
    public class LogisticMapBifurcationBackground : PixelD2DBackground
    {
        public LogisticMapBifurcationBackground() : base(new NesEmulator.Backgrounds.LogisticMapBifurcationPixels()) { }
    }
}
