namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.BelousovZhabotinskyPixels (Lite draws the same one).</summary>
    public class BelousovZhabotinskyBackground : PixelD2DBackground
    {
        public BelousovZhabotinskyBackground() : base(new NesEmulator.Backgrounds.BelousovZhabotinskyPixels()) { }
    }
}
