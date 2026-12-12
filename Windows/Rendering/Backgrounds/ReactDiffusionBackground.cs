namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.ReactDiffusionPixels (Lite draws the same one).</summary>
    public class ReactDiffusionBackground : PixelD2DBackground
    {
        public ReactDiffusionBackground() : base(new NesEmulator.Backgrounds.ReactDiffusionPixels()) { }
    }
}
