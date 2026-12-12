namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.HenonMapPixels (Lite draws the same one).</summary>
    public class HenonMapBackground : PixelD2DBackground
    {
        public HenonMapBackground() : base(new NesEmulator.Backgrounds.HenonMapPixels()) { }
    }
}
