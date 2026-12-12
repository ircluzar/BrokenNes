namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.GentleRipplesPixels (Lite draws the same one).</summary>
    public class GentleRipplesBackground : PixelD2DBackground
    {
        public GentleRipplesBackground() : base(new NesEmulator.Backgrounds.GentleRipplesPixels()) { }
    }
}
