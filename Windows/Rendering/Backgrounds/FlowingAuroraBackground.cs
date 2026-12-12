namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.FlowingAuroraPixels (Lite draws the same one).</summary>
    public class FlowingAuroraBackground : PixelD2DBackground
    {
        public FlowingAuroraBackground() : base(new NesEmulator.Backgrounds.FlowingAuroraPixels()) { }
    }
}
