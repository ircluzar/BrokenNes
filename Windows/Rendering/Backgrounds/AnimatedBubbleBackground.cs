namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.AnimatedBubblePixels (Lite draws the same one).</summary>
    public class AnimatedBubbleBackground : PixelD2DBackground
    {
        public AnimatedBubbleBackground() : base(new NesEmulator.Backgrounds.AnimatedBubblePixels()) { }
    }
}
