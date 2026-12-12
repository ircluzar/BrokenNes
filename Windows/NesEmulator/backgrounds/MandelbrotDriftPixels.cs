// Shared pixel generator (Windows draws it through Direct2D, Lite through a canvas). Ported from
// Windows/Rendering/Backgrounds/MandelbrotDriftBackground.cs by tools/port_bg.py; edit HERE, both apps pick it up.
using System;
using BrokenNes.Windows.Rendering;

namespace NesEmulator.Backgrounds
{
    /// <summary>
    /// Mandelbrot set with slowly zooming and color cycling
    /// </summary>
    public sealed class MandelbrotDriftPixels : PixelBackground
    {
        public override int PixelWidth => Width;
        public override int PixelHeight => Height;
        public override float Opacity => 0.5f;

        private const int Width = 64;
        private const int Height = 48;
        private double time = 0.0;
        private double timeSinceLastUpdate = 0.0;
        private const double UpdateInterval = 0.06;
        
        public override void Update(double deltaTime)
        {
            time += deltaTime * 0.18;
            timeSinceLastUpdate += deltaTime;
        }
        
        
        
        protected override void Regenerate()
        {
            if (timeSinceLastUpdate < UpdateInterval)
                return;
            
            timeSinceLastUpdate = 0.0;
            
            var pixelData = new byte[Width * Height * 4];
            float t = (float)time;
            
            // Slowly zoom in and out
            float zoom = 1.0f + (float)Math.Sin(t * 0.2f) * 0.5f;
            float centerX = -0.7f + (float)Math.Cos(t * 0.15f) * 0.3f;
            float centerY = 0.0f + (float)Math.Sin(t * 0.1f) * 0.3f;
            
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    float px = centerX + (x / (float)Width - 0.5f) * 3.0f / zoom;
                    float py = centerY + (y / (float)Height - 0.5f) * 3.0f / zoom;
                    
                    float zx = 0.0f;
                    float zy = 0.0f;
                    int iteration = 0;
                    int maxIter = 80;
                    
                    while (zx * zx + zy * zy < 4.0f && iteration < maxIter)
                    {
                        float xtemp = zx * zx - zy * zy + px;
                        zy = 2.0f * zx * zy + py;
                        zx = xtemp;
                        iteration++;
                    }
                    
                    if (iteration == maxIter)
                    {
                        // Inside set - dark
                        int offset = (y * Width + x) * 4;
                        pixelData[offset + 0] = 10;
                        pixelData[offset + 1] = 5;
                        pixelData[offset + 2] = 15;
                        pixelData[offset + 3] = 255;
                    }
                    else
                    {
                        // Smooth coloring with time-based shift
                        float smooth = iteration + 1.0f - (float)Math.Log(Math.Log(zx * zx + zy * zy)) / (float)Math.Log(2.0f);
                        smooth = (smooth + t * 10.0f) / maxIter;
                        smooth = (smooth % 1.0f);
                        
                        // Coral to amber gradient
                        float hue = 15.0f + smooth * 45.0f;
                        float saturation = 0.7f + smooth * 0.2f;
                        float lightness = 0.2f + smooth * 0.35f;
                        
                        var rgb = ColorMath.HslToRgb(hue, saturation, lightness);
                        
                        int offset = (y * Width + x) * 4;
                        pixelData[offset + 0] = rgb.b;
                        pixelData[offset + 1] = rgb.g;
                        pixelData[offset + 2] = rgb.r;
                        pixelData[offset + 3] = 255;
                    }
                }
            }
            
            Publish(pixelData);
        }
        
        
    }
}
