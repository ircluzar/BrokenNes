// Shared pixel generator (Windows draws it through Direct2D, Lite through a canvas). Ported from
// Windows/Rendering/Backgrounds/CalmWaterReflectionBackground.cs by tools/port_bg.py; edit HERE, both apps pick it up.
using System;
using BrokenNes.Windows.Rendering;

namespace NesEmulator.Backgrounds
{
    /// <summary>
    /// Calm water reflection with gentle ripples
    /// </summary>
    public sealed class CalmWaterReflectionPixels : PixelBackground
    {
        public override int PixelWidth => Width;
        public override int PixelHeight => Height;
        public override float Opacity => 0.5f;

        private const int Width = 64;
        private const int Height = 48;
        private double time = 0.0;
        private double timeSinceLastUpdate = 0.0;
        private const double UpdateInterval = 0.04;
        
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
            
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    float nx = x / (float)Width;
                    float ny = y / (float)Height;
                    
                    // Multiple gentle ripples
                    float ripple1 = (float)Math.Sin(nx * 8.0f + t * 0.5f) * (float)Math.Cos(ny * 6.0f + t * 0.4f);
                    float ripple2 = (float)Math.Sin(nx * 12.0f - t * 0.3f) * (float)Math.Cos(ny * 10.0f - t * 0.35f);
                    float ripple3 = (float)Math.Sin(nx * 5.0f + t * 0.6f) * (float)Math.Cos(ny * 7.0f + t * 0.45f);
                    
                    float ripples = (ripple1 * 0.4f + ripple2 * 0.3f + ripple3 * 0.3f);
                    ripples = (ripples + 1.0f) * 0.5f; // Normalize
                    
                    // Depth gradient (darker at bottom)
                    float depth = ny * 0.3f;
                    
                    // Combine
                    float value = ripples * 0.7f + depth * 0.3f;
                    
                    // Turquoise water
                    float hue = 180.0f + value * 20.0f;
                    float saturation = 0.5f + value * 0.2f;
                    float lightness = 0.25f + value * 0.2f;
                    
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
