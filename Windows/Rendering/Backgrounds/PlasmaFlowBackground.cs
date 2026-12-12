namespace BrokenNes.Windows.Rendering
{
    /// <summary>Direct2D wrapper over the shared generator NesEmulator.Backgrounds.PlasmaFlowPixels (Lite draws the same one).</summary>
    public class PlasmaFlowBackground : PixelD2DBackground
    {
        public PlasmaFlowBackground() : base(new NesEmulator.Backgrounds.PlasmaFlowPixels()) { }
    }
}
