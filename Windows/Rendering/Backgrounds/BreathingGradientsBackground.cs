namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.BreathingGradientsPixels (Lite draws the same one).</summary>
    public class BreathingGradientsBackground : PixelD2DBackground
    {
        public BreathingGradientsBackground() : base(new NesEmulator.Backgrounds.BreathingGradientsPixels()) { }
    }
}
