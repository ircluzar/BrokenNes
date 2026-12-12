// Shared pixel generator (Windows draws it through Direct2D, Lite through a canvas). Ported from
// Windows/Rendering/Backgrounds/FractalFlameBackground.cs by tools/port_bg.py; edit HERE, both apps pick it up.
using System;
using BrokenNes.Windows.Rendering;

namespace NesEmulator.Backgrounds
{
    /// <summary>
    /// Fractal flame-inspired background with smooth transformations
    /// </summary>
    public sealed class FractalFlamePixels : PixelBackground
    {
        public override int PixelWidth => Width;
        public override int PixelHeight => Height;
        public override float Opacity => 0.55f;

        private const int Width = 64;
        private const int Height = 48;
        private double time = 0.0;
        private double timeSinceLastUpdate = 0.0;
        private const double UpdateInterval = 0.05;
        
        public override void Update(double deltaTime)
        {
            time += deltaTime * 0.25;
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
                    float nx = (x / (float)Width - 0.5f) * 3.0f;
                    float ny = (y / (float)Height - 0.5f) * 3.0f;
                    
                    // Apply flame-like transformations
                    float px = nx;
                    float py = ny;
                    
                    for (int i = 0; i < 3; i++)
                    {
                        float r = (float)Math.Sqrt(px * px + py * py);
                        float theta = (float)Math.Atan2(py, px);
                        
                        // Sinusoidal variation
                        float tx = (float)Math.Sin(px + t * 0.3f);
                        float ty = (float)Math.Sin(py - t * 0.2f);
                        
                        // Spherical variation
                        float r2 = r * r + 0.0001f;
                        tx = (tx + px / r2) * 0.5f;
                        ty = (ty + py / r2) * 0.5f;
                        
                        px = tx;
                        py = ty;
                    }
                    
                    float intensity = (float)Math.Exp(-Math.Sqrt(px * px + py * py) * 0.5f);
                    intensity = Math.Clamp(intensity, 0.0f, 1.0f);
                    
                    // Deep blue to violet
                    float hue = 240.0f + intensity * 60.0f;
                    float saturation = 0.6f + intensity * 0.3f;
                    float lightness = 0.15f + intensity * 0.35f;
                    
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
