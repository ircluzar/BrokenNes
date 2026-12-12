namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared default gradient NesEmulator.Backgrounds.StaticGradientPixels (Lite draws the same one).</summary>
    public class StaticGradientBackground : PixelD2DBackground
    {
        public StaticGradientBackground() : base(new NesEmulator.Backgrounds.StaticGradientPixels()) { }
    }
}
