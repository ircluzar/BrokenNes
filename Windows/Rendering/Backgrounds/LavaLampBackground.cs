namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.LavaLampPixels (Lite draws the same one).</summary>
    public class LavaLampBackground : PixelD2DBackground
    {
        public LavaLampBackground() : base(new NesEmulator.Backgrounds.LavaLampPixels()) { }
    }
}
