namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.SpiralGalaxyPixels (Lite draws the same one).</summary>
    public class SpiralGalaxyBackground : PixelD2DBackground
    {
        public SpiralGalaxyBackground() : base(new NesEmulator.Backgrounds.SpiralGalaxyPixels()) { }
    }
}
