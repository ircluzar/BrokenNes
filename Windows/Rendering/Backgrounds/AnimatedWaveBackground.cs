namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.AnimatedWavePixels (Lite draws the same one).</summary>
    public class AnimatedWaveBackground : PixelD2DBackground
    {
        public AnimatedWaveBackground() : base(new NesEmulator.Backgrounds.AnimatedWavePixels()) { }
    }
}
