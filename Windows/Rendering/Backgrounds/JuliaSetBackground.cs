namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.JuliaSetPixels (Lite draws the same one).</summary>
    public class JuliaSetBackground : PixelD2DBackground
    {
        public JuliaSetBackground() : base(new NesEmulator.Backgrounds.JuliaSetPixels()) { }
    }
}
