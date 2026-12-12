namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.IkedaMapPixels (Lite draws the same one).</summary>
    public class IkedaMapBackground : PixelD2DBackground
    {
        public IkedaMapBackground() : base(new NesEmulator.Backgrounds.IkedaMapPixels()) { }
    }
}
