// Shared pixel generator (Windows draws it through Direct2D, Lite through a canvas). Ported from
// Windows/Rendering/Backgrounds/LorenzAttractorBackground.cs by tools/port_bg.py; edit HERE, both apps pick it up.
using System;
using BrokenNes.Windows.Rendering;

namespace NesEmulator.Backgrounds
{
    /// <summary>
    /// Lorenz attractor visualization - chaotic but smooth flowing patterns
    /// </summary>
    public sealed class LorenzAttractorPixels : PixelBackground
    {
        public override int PixelWidth => Width;
        public override int PixelHeight => Height;
        public override float Opacity => 0.55f;

        private const int Width = 64;
        private const int Height = 48;
        private double time = 0.0;
        private double timeSinceLastUpdate = 0.0;
        private const double UpdateInterval = 0.04;
        
        private float x = 0.1f, y = 0.0f, z = 0.0f;
        
        public override void Update(double deltaTime)
        {
            time += deltaTime * 0.3;
            timeSinceLastUpdate += deltaTime;
        }
        
        
        
        protected override void Regenerate()
        {
            if (timeSinceLastUpdate < UpdateInterval)
                return;
            
            timeSinceLastUpdate = 0.0;
            
            var pixelData = new byte[Width * Height * 4];
            float t = (float)time;
            
            // Lorenz system parameters
            float sigma = 10.0f;
            float rho = 28.0f;
            float beta = 8.0f / 3.0f;
            float dt = 0.002f;
            
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    float nx = (x / (float)Width - 0.5f) * 2.0f;
                    float ny = (y / (float)Height - 0.5f) * 2.0f;
                    
                    // Initialize local Lorenz state
                    float lx = nx * 10.0f + (float)Math.Sin(t * 0.5f);
                    float ly = ny * 10.0f + (float)Math.Cos(t * 0.5f);
                    float lz = 20.0f + (float)Math.Sin(t * 0.3f) * 5.0f;
                    
                    // Iterate a few steps
                    for (int i = 0; i < 5; i++)
                    {
                        float dx = sigma * (ly - lx);
                        float dy = lx * (rho - lz) - ly;
                        float dz = lx * ly - beta * lz;
                        
                        lx += dx * dt;
                        ly += dy * dt;
                        lz += dz * dt;
                    }
                    
                    // Map to color
                    float value = (float)Math.Sqrt(lx * lx + ly * ly + lz * lz) / 50.0f;
                    value = Math.Clamp(value, 0.0f, 1.0f);
                    
                    // Deep teal to cyan
                    float hue = 170.0f + value * 30.0f;
                    float saturation = 0.6f + value * 0.2f;
                    float lightness = 0.15f + value * 0.35f;
                    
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
