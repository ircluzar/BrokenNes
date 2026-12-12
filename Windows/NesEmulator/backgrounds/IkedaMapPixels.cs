// Shared pixel generator (Windows draws it through Direct2D, Lite through a canvas). Ported from
// Windows/Rendering/Backgrounds/IkedaMapBackground.cs by tools/port_bg.py; edit HERE, both apps pick it up.
using System;
using BrokenNes.Windows.Rendering;

namespace NesEmulator.Backgrounds
{
    /// <summary>
    /// Ikeda map - chaotic laser dynamics creating fractal-like patterns
    /// </summary>
    public sealed class IkedaMapPixels : PixelBackground
    {
        public override int PixelWidth => Width;
        public override int PixelHeight => Height;
        public override float Opacity => 0.54f;

        private const int Width = 64;
        private const int Height = 48;
        private double time = 0.0;
        private double timeSinceLastUpdate = 0.0;
        private const double UpdateInterval = 0.048;
        
        public override void Update(double deltaTime)
        {
            time += deltaTime * 0.21;
            timeSinceLastUpdate += deltaTime;
        }
        
        
        
        protected override void Regenerate()
        {
            if (timeSinceLastUpdate < UpdateInterval)
                return;
            
            timeSinceLastUpdate = 0.0;
            
            var pixelData = new byte[Width * Height * 4];
            float t = (float)time;
            
            float u = 0.9f; // Parameter
            
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    float nx = (x / (float)Width - 0.5f) * 6.0f;
                    float ny = (y / (float)Height - 0.5f) * 6.0f;
                    
                    float ix = nx;
                    float iy = ny;
                    
                    float divergence = 0.0f;
                    
                    for (int i = 0; i < 15; i++)
                    {
                        float c0 = 0.4f - 6.0f / (1.0f + ix * ix + iy * iy);
                        float tn = c0 + (float)Math.Sin(t * 0.3f) * 0.1f;
                        
                        float newX = 1.0f + u * (ix * (float)Math.Cos(tn) - iy * (float)Math.Sin(tn));
                        float newY = u * (ix * (float)Math.Sin(tn) + iy * (float)Math.Cos(tn));
                        
                        divergence += (float)Math.Sqrt((newX - ix) * (newX - ix) + (newY - iy) * (newY - iy));
                        
                        ix = newX;
                        iy = newY;
                    }
                    
                    float value = Math.Clamp(divergence / 25.0f, 0.0f, 1.0f);
                    
                    // Violet to lavender
                    float hue = 270.0f + value * 25.0f;
                    float saturation = 0.5f + value * 0.35f;
                    float lightness = 0.22f + value * 0.28f;
                    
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
