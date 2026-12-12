// Shared pixel generator (Windows draws it through Direct2D, Lite through a canvas). Ported from
// Windows/Rendering/Backgrounds/ComplexDomainColoringBackground.cs by tools/port_bg.py; edit HERE, both apps pick it up.
using System;
using BrokenNes.Windows.Rendering;

namespace NesEmulator.Backgrounds
{
    /// <summary>
    /// Complex function domain coloring - maps complex plane to colors revealing structure
    /// </summary>
    public sealed class ComplexDomainColoringPixels : PixelBackground
    {
        public override int PixelWidth => Width;
        public override int PixelHeight => Height;
        public override float Opacity => 0.53f;

        private const int Width = 64;
        private const int Height = 48;
        private double time = 0.0;
        private double timeSinceLastUpdate = 0.0;
        private const double UpdateInterval = 0.054;
        
        public override void Update(double deltaTime)
        {
            time += deltaTime * 0.19;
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
                    
                    // Complex number z = nx + i*ny
                    float zReal = nx;
                    float zImag = ny;
                    
                    // Apply complex function: f(z) = z^3 + c*z where c varies with time
                    float cReal = (float)Math.Cos(t * 0.3f) * 0.5f;
                    float cImag = (float)Math.Sin(t * 0.3f) * 0.5f;
                    
                    // z^3
                    float z2Real = zReal * zReal - zImag * zImag;
                    float z2Imag = 2.0f * zReal * zImag;
                    float z3Real = z2Real * zReal - z2Imag * zImag;
                    float z3Imag = z2Real * zImag + z2Imag * zReal;
                    
                    // + c*z
                    float czReal = cReal * zReal - cImag * zImag;
                    float czImag = cReal * zImag + cImag * zReal;
                    
                    float fReal = z3Real + czReal;
                    float fImag = z3Imag + czImag;
                    
                    // Convert to polar
                    float magnitude = (float)Math.Sqrt(fReal * fReal + fImag * fImag);
                    float angle = (float)Math.Atan2(fImag, fReal);
                    
                    // Map angle to hue (domain coloring)
                    float hue = (angle / (float)Math.PI + 1.0f) * 180.0f; // 0-360
                    
                    // Map magnitude to lightness with log scaling
                    float lightness = 0.2f + Math.Clamp((float)Math.Log(magnitude + 1.0f) * 0.15f, 0.0f, 0.35f);
                    float saturation = 0.6f;
                    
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
