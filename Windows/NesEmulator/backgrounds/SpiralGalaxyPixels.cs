// Shared pixel generator (Windows draws it through Direct2D, Lite through a canvas). Ported from
// Windows/Rendering/Backgrounds/SpiralGalaxyBackground.cs by tools/port_bg.py; edit HERE, both apps pick it up.
using System;
using BrokenNes.Windows.Rendering;

namespace NesEmulator.Backgrounds
{
    /// <summary>
    /// Slowly rotating spiral galaxy pattern
    /// </summary>
    public sealed class SpiralGalaxyPixels : PixelBackground
    {
        public override int PixelWidth => Width;
        public override int PixelHeight => Height;
        public override float Opacity => 0.5f;

        private const int Width = 64;
        private const int Height = 48;
        private double time = 0.0;
        private double timeSinceLastUpdate = 0.0;
        private const double UpdateInterval = 0.05;
        
        public override void Update(double deltaTime)
        {
            time += deltaTime * 0.15;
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
                    float nx = (x / (float)Width - 0.5f) * 2.0f;
                    float ny = (y / (float)Height - 0.5f) * 2.0f;
                    
                    // Polar coordinates
                    float r = (float)Math.Sqrt(nx * nx + ny * ny);
                    float theta = (float)Math.Atan2(ny, nx);
                    
                    // Spiral arms
                    float armAngle = theta + r * 3.0f - t * 0.5f;
                    float armValue = (float)Math.Sin(armAngle * 2.0f) * 0.5f + 0.5f;
                    
                    // Radial falloff
                    float radialFalloff = (float)Math.Exp(-r * 1.5f);
                    
                    // Add some noise
                    float noise = (float)Math.Sin(nx * 10.0f + t) * (float)Math.Cos(ny * 10.0f - t) * 0.2f + 0.8f;
                    
                    float intensity = armValue * radialFalloff * noise;
                    intensity = Math.Clamp(intensity, 0.0f, 1.0f);
                    
                    // Deep space purple
                    float hue = 260.0f + intensity * 30.0f;
                    float saturation = 0.5f + intensity * 0.3f;
                    float lightness = 0.1f + intensity * 0.35f;
                    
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
