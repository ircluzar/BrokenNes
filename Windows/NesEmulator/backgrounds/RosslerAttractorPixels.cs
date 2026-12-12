// Shared pixel generator (Windows draws it through Direct2D, Lite through a canvas). Ported from
// Windows/Rendering/Backgrounds/RosslerAttractorBackground.cs by tools/port_bg.py; edit HERE, both apps pick it up.
using System;
using BrokenNes.Windows.Rendering;

namespace NesEmulator.Backgrounds
{
    /// <summary>
    /// Rössler attractor - chaotic strange attractor creating organic flowing patterns
    /// </summary>
    public sealed class RosslerAttractorPixels : PixelBackground
    {
        public override int PixelWidth => Width;
        public override int PixelHeight => Height;
        public override float Opacity => 0.55f;

        private const int Width = 64;
        private const int Height = 48;
        private double time = 0.0;
        private double timeSinceLastUpdate = 0.0;
        private const double UpdateInterval = 0.045;
        
        public override void Update(double deltaTime)
        {
            time += deltaTime * 0.22;
            timeSinceLastUpdate += deltaTime;
        }
        
        
        
        protected override void Regenerate()
        {
            if (timeSinceLastUpdate < UpdateInterval)
                return;
            
            timeSinceLastUpdate = 0.0;
            
            var pixelData = new byte[Width * Height * 4];
            float t = (float)time;
            
            // Rössler parameters
            float a = 0.2f;
            float b = 0.2f;
            float c = 5.7f + (float)Math.Sin(t * 0.1f) * 0.5f; // Slowly varying parameter
            float dt = 0.01f;
            
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    float nx = (x / (float)Width - 0.5f) * 2.0f;
                    float ny = (y / (float)Height - 0.5f) * 2.0f;
                    
                    // Initialize state from position
                    float rx = nx * 5.0f + (float)Math.Sin(t * 0.4f) * 2.0f;
                    float ry = ny * 5.0f + (float)Math.Cos(t * 0.3f) * 2.0f;
                    float rz = 10.0f;
                    
                    // Iterate system
                    for (int i = 0; i < 8; i++)
                    {
                        float dx = -ry - rz;
                        float dy = rx + a * ry;
                        float dz = b + rz * (rx - c);
                        
                        rx += dx * dt;
                        ry += dy * dt;
                        rz += dz * dt;
                    }
                    
                    // Map trajectory to color
                    float magnitude = (float)Math.Sqrt(rx * rx + ry * ry + rz * rz) / 30.0f;
                    magnitude = Math.Clamp(magnitude, 0.0f, 1.0f);
                    
                    float phase = (float)Math.Atan2(ry, rx) / (float)Math.PI;
                    
                    // Emerald to jade
                    float hue = 150.0f + phase * 30.0f + magnitude * 20.0f;
                    float saturation = 0.5f + magnitude * 0.3f;
                    float lightness = 0.18f + magnitude * 0.32f;
                    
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
