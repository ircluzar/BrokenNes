// Shared pixel generator (Windows draws it through Direct2D, Lite through a canvas). Ported from
// Windows/Rendering/Backgrounds/PlasmaFlowBackground.cs by tools/port_bg.py; edit HERE, both apps pick it up.
using System;
using BrokenNes.Windows.Rendering;

namespace NesEmulator.Backgrounds
{
    /// <summary>
    /// Classic plasma effect with slow, flowing colors
    /// </summary>
    public sealed class PlasmaFlowPixels : PixelBackground
    {
        public override int PixelWidth => Width;
        public override int PixelHeight => Height;
        public override float Opacity => 0.6f;

        private const int Width = 64;
        private const int Height = 48;
        private double time = 0.0;
        private double timeSinceLastUpdate = 0.0;
        private const double UpdateInterval = 0.04;
        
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
            
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    float nx = x / (float)Width;
                    float ny = y / (float)Height;
                    
                    // Classic plasma formula with multiple sine waves
                    float v1 = (float)Math.Sin(nx * 10.0f + t);
                    float v2 = (float)Math.Sin(10.0f * (nx * (float)Math.Sin(t / 2.0f) + ny * (float)Math.Cos(t / 3.0f)) + t);
                    float cx = nx + 0.5f * (float)Math.Sin(t / 5.0f);
                    float cy = ny + 0.5f * (float)Math.Cos(t / 3.0f);
                    float v3 = (float)Math.Sin((float)Math.Sqrt(100.0f * (cx * cx + cy * cy) + 1.0f) + t);
                    
                    float plasma = (v1 + v2 + v3) / 3.0f;
                    plasma = (plasma + 1.0f) * 0.5f;
                    
                    // Map to orange-red gradient
                    float hue = 10.0f + plasma * 40.0f;
                    float saturation = 0.7f;
                    float lightness = 0.25f + plasma * 0.25f;
                    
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
