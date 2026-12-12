using SharpDX;
using SharpDX.Direct2D1;
using SharpDX.DXGI;
using SharpDX.Mathematics.Interop;
using NesEmulator.Backgrounds;

namespace BrokenNes.Windows.Rendering
{
    /// <summary>
    /// Draws a shared NesEmulator.Backgrounds.PixelBackground through Direct2D. Same call pattern the old self-contained
    /// backgrounds had: pixels are (re)generated on Initialize and on UpdateTexture, then drawn scaled with the generator's opacity.
    /// </summary>
    public abstract class PixelD2DBackground : IBackground
    {
        protected readonly PixelBackground Pixels;
        private SharpDX.Direct2D1.Bitmap? bitmap;
        private int uploaded = -1;

        protected PixelD2DBackground(PixelBackground pixels) { Pixels = pixels; }

        public void Update(double deltaTime) => Pixels.Update(deltaTime);

        public void Render(RenderTarget renderTarget, RawRectangleF destRect)
        {
            if (bitmap != null)
                renderTarget.DrawBitmap(bitmap, destRect, Pixels.Opacity, BitmapInterpolationMode.NearestNeighbor);
        }

        public void Initialize(RenderTarget renderTarget, int clientWidth, int clientHeight)
        {
            Pixels.Refresh();
            if (uploaded != Pixels.Version || bitmap == null) { bitmap?.Dispose(); bitmap = null; uploaded = -1; Upload(renderTarget); }
        }

        internal void UpdateTexture(RenderTarget renderTarget)
        {
            Pixels.Refresh();
            Upload(renderTarget);
        }

        private void Upload(RenderTarget renderTarget)
        {
            var px = Pixels.Pixels;
            if (px == null || uploaded == Pixels.Version) return;
            bitmap?.Dispose();
            using (var stream = new DataStream(px.Length, true, true))
            {
                stream.Write(px, 0, px.Length);
                stream.Position = 0;
                var props = new BitmapProperties(new PixelFormat(Format.B8G8R8A8_UNorm, SharpDX.Direct2D1.AlphaMode.Ignore));
                bitmap = new SharpDX.Direct2D1.Bitmap(renderTarget, new Size2(Pixels.PixelWidth, Pixels.PixelHeight), stream, Pixels.PixelWidth * 4, props);
            }
            uploaded = Pixels.Version;
        }

        public void Dispose()
        {
            bitmap?.Dispose();
            bitmap = null;
            uploaded = -1;
        }
    }
}
