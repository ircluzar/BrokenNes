namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.HopfBifurcationPixels (Lite draws the same one).</summary>
    public class HopfBifurcationBackground : PixelD2DBackground
    {
        public HopfBifurcationBackground() : base(new NesEmulator.Backgrounds.HopfBifurcationPixels()) { }
    }
}
