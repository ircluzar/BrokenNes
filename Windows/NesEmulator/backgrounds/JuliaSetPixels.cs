// Shared pixel generator (Windows draws it through Direct2D, Lite through a canvas). Ported from
// Windows/Rendering/Backgrounds/JuliaSetBackground.cs by tools/port_bg.py; edit HERE, both apps pick it up.
using System;
using BrokenNes.Windows.Rendering;

namespace NesEmulator.Backgrounds
{
    /// <summary>
    /// Animated Julia set fractal with slowly changing parameters
    /// </summary>
    public sealed class JuliaSetPixels : PixelBackground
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
            time += deltaTime * 0.2;
            timeSinceLastUpdate += deltaTime;
        }
        
        
        
        protected override void Regenerate()
        {
            if (timeSinceLastUpdate < UpdateInterval)
                return;
            
            timeSinceLastUpdate = 0.0;
            
            var pixelData = new byte[Width * Height * 4];
            float t = (float)time;
            
            // Slowly varying Julia set parameters
            float cx = -0.7f + (float)Math.Sin(t * 0.3f) * 0.15f;
            float cy = 0.27015f + (float)Math.Cos(t * 0.25f) * 0.1f;
            
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    float zx = (x / (float)Width - 0.5f) * 3.0f;
                    float zy = (y / (float)Height - 0.5f) * 3.0f;
                    
                    int iteration = 0;
                    int maxIter = 50;
                    
                    while (zx * zx + zy * zy < 4.0f && iteration < maxIter)
                    {
                        float xtemp = zx * zx - zy * zy + cx;
                        zy = 2.0f * zx * zy + cy;
                        zx = xtemp;
                        iteration++;
                    }
                    
                    float smooth = iteration + 1.0f - (float)Math.Log(Math.Log(zx * zx + zy * zy)) / (float)Math.Log(2.0f);
                    smooth = smooth / maxIter;
                    smooth = Math.Clamp(smooth, 0.0f, 1.0f);
                    
                    // Green to emerald gradient
                    float hue = 140.0f + smooth * 40.0f;
                    float saturation = 0.5f + smooth * 0.3f;
                    float lightness = 0.15f + smooth * 0.3f;
                    
                    var rgb = ColorMath.HslToRgb(hue, saturation, lightness);
                    
                    int offset = (y * Width + x) * 4;
                    pixelData[offset + 0] = rgb.b;
                    pixelData[offset + 1] = rgb.g;
                    pixelData[offset + 2] = rgb.r;
                    pixelData[offset + 3] = 255;
                }
            }
            
            Publish(pixelData);
        }
        
        
    }
}
