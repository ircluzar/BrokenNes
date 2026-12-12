namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.StarfieldDriftPixels (Lite draws the same one).</summary>
    public class StarfieldDriftBackground : PixelD2DBackground
    {
        public StarfieldDriftBackground() : base(new NesEmulator.Backgrounds.StarfieldDriftPixels()) { }
    }
}
