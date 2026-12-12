namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.ComplexDomainColoringPixels (Lite draws the same one).</summary>
    public class ComplexDomainColoringBackground : PixelD2DBackground
    {
        public ComplexDomainColoringBackground() : base(new NesEmulator.Backgrounds.ComplexDomainColoringPixels()) { }
    }
}
