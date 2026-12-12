namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.CalmWaterReflectionPixels (Lite draws the same one).</summary>
    public class CalmWaterReflectionBackground : PixelD2DBackground
    {
        public CalmWaterReflectionBackground() : base(new NesEmulator.Backgrounds.CalmWaterReflectionPixels()) { }
    }
}
