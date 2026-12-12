// Shared pixel generator (Windows draws it through Direct2D, Lite through a canvas). Ported from
// Windows/Rendering/Backgrounds/HenonMapBackground.cs by tools/port_bg.py; edit HERE, both apps pick it up.
using System;
using BrokenNes.Windows.Rendering;

namespace NesEmulator.Backgrounds
{
    /// <summary>
    /// Hénon map - discrete-time dynamical system creating butterfly patterns
    /// </summary>
    public sealed class HenonMapPixels : PixelBackground
    {
        public override int PixelWidth => Width;
        public override int PixelHeight => Height;
        public override float Opacity => 0.51f;

        private const int Width = 64;
        private const int Height = 48;
        private double time = 0.0;
        private double timeSinceLastUpdate = 0.0;
        private const double UpdateInterval = 0.052;
        
        public override void Update(double deltaTime)
        {
            time += deltaTime * 0.17;
            timeSinceLastUpdate += deltaTime;
        }
        
        
        
        protected override void Regenerate()
        {
            if (timeSinceLastUpdate < UpdateInterval)
                return;
            
            timeSinceLastUpdate = 0.0;
            
            var pixelData = new byte[Width * Height * 4];
            float t = (float)time;
            
            // Hénon parameters
            float a = 1.4f + (float)Math.Sin(t * 0.14f) * 0.08f;
            float b = 0.3f;
            
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    float nx = (x / (float)Width - 0.5f) * 3.0f;
                    float ny = (y / (float)Height - 0.5f) * 3.0f;
                    
                    float hx = nx;
                    float hy = ny;
                    float prevHx = 0.0f;
                    
                    float lyapunov = 0.0f;
                    
                    for (int i = 0; i < 20; i++)
                    {
                        prevHx = hx;
                        float newX = 1.0f - a * hx * hx + hy;
                        float newY = b * hx;
                        
                        lyapunov += (float)Math.Abs(newX - hx);
                        
                        hx = newX;
                        hy = newY;
                        
                        if (float.IsNaN(hx) || float.IsInfinity(hx))
                        {
                            lyapunov = 0.0f;
                            break;
                        }
                    }
                    
                    float value = Math.Clamp(lyapunov / 15.0f, 0.0f, 1.0f);
                    
                    // Chartreuse to lime
                    float hue = 80.0f + value * 35.0f;
                    float saturation = 0.6f + value * 0.25f;
                    float lightness = 0.2f + value * 0.3f;
                    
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
