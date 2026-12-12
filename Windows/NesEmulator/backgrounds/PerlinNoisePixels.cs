// Shared pixel generator (Windows draws it through Direct2D, Lite through a canvas). Ported from
// Windows/Rendering/Backgrounds/PerlinNoiseBackground.cs by tools/port_bg.py; edit HERE, both apps pick it up.
using System;
using BrokenNes.Windows.Rendering;

namespace NesEmulator.Backgrounds
{
    /// <summary>
    /// Smooth Perlin noise background with gentle color transitions
    /// </summary>
    public sealed class PerlinNoisePixels : PixelBackground
    {
        public override int PixelWidth => Width;
        public override int PixelHeight => Height;
        public override float Opacity => 0.5f;

        private const int Width = 64;
        private const int Height = 48;
        private double time = 0.0;
        private double timeSinceLastUpdate = 0.0;
        private const double UpdateInterval = 0.05; // 20 FPS
        
        public override void Update(double deltaTime)
        {
            time += deltaTime * 0.2; // Very slow animation
            timeSinceLastUpdate += deltaTime;
        }
        
        
        
        protected override void Regenerate()
        {
            if (timeSinceLastUpdate < UpdateInterval)
                return;
            
            timeSinceLastUpdate = 0.0;
            
            var pixelData = new byte[Width * Height * 4];
            float t = (float)time;
            
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    float nx = x / (float)Width * 4.0f;
                    float ny = y / (float)Height * 4.0f;
                    
                    // Multi-octave Perlin-like noise
                    float noise = 0.0f;
                    noise += (float)Math.Sin(nx * 2.0f + t) * (float)Math.Cos(ny * 2.0f + t) * 0.5f;
                    noise += (float)Math.Sin(nx * 4.0f - t * 0.7f) * (float)Math.Cos(ny * 4.0f - t * 0.7f) * 0.25f;
                    noise += (float)Math.Sin(nx * 8.0f + t * 0.5f) * (float)Math.Cos(ny * 8.0f + t * 0.5f) * 0.125f;
                    noise = (noise + 1.0f) * 0.5f; // Normalize to 0-1
                    
                    // Soft purple to pink gradient
                    float hue = 280.0f + noise * 40.0f;
                    float saturation = 0.4f + noise * 0.3f;
                    float lightness = 0.2f + noise * 0.3f;
                    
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
