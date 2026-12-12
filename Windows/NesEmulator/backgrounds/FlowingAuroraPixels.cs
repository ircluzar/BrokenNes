// Shared pixel generator (Windows draws it through Direct2D, Lite through a canvas). Ported from
// Windows/Rendering/Backgrounds/FlowingAuroraBackground.cs by tools/port_bg.py; edit HERE, both apps pick it up.
using System;
using BrokenNes.Windows.Rendering;

namespace NesEmulator.Backgrounds
{
    /// <summary>
    /// Serene flowing aurora background with slow, ethereal movements
    /// </summary>
    public sealed class FlowingAuroraPixels : PixelBackground
    {
        public override int PixelWidth => Width;
        public override int PixelHeight => Height;
        public override float Opacity => 0.65f;

        private const int Width = 64;
        private const int Height = 48;
        private double time = 0.0;
        private double timeSinceLastUpdate = 0.0;
        private const double UpdateInterval = 0.05; // 20 FPS for smooth slow motion
        
        public override void Update(double deltaTime)
        {
            time += deltaTime * 0.15; // Very slow animation speed
            timeSinceLastUpdate += deltaTime;
        }
        
        
        
        protected override void Regenerate()
        {
            if (timeSinceLastUpdate < UpdateInterval)
            {
                return;
            }
            
            timeSinceLastUpdate = 0.0;
            
            var pixelData = new byte[Width * Height * 4];
            float t = (float)time;
            
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    float nx = x / (float)Width;
                    float ny = y / (float)Height;
                    
                    // Base gradient from dark at bottom to slightly lighter at top
                    float baseIntensity = (1.0f - ny) * 0.15f + 0.05f;
                    
                    // Multiple layers of flowing aurora curtains with different speeds
                    float wave1 = (float)Math.Sin(nx * 3.0f + t * 0.3f + ny * 2.0f) * 
                                  (float)Math.Sin(ny * 4.0f + t * 0.2f) * 0.3f;
                    
                    float wave2 = (float)Math.Sin(nx * 4.0f - t * 0.25f + ny * 1.5f) * 
                                  (float)Math.Cos(ny * 3.0f - t * 0.15f) * 0.25f;
                    
                    float wave3 = (float)Math.Sin(nx * 2.5f + t * 0.35f + ny * 3.0f) * 
                                  (float)Math.Sin(ny * 2.5f + t * 0.18f) * 0.2f;
                    
                    // Combine waves with vertical gradient bias
                    float auroraIntensity = (wave1 + wave2 + wave3) * (1.0f - ny * 0.5f);
                    auroraIntensity = Math.Max(0f, auroraIntensity);
                    
                    float intensity = baseIntensity + auroraIntensity;
                    intensity = Math.Clamp(intensity, 0f, 0.8f);
                    
                    // Aurora colors: teal to green to purple gradient
                    // Slowly shift colors over time
                    float colorShift = (float)Math.Sin(t * 0.1f + nx * 2.0f) * 30.0f;
                    float hue = 170.0f + colorShift + auroraIntensity * 40.0f; // Teal/cyan to green
                    float saturation = 0.7f + auroraIntensity * 0.2f;
                    float lightness = intensity * 0.4f;
                    
                    // Add subtle shimmer
                    float shimmer = (float)Math.Sin(nx * 20.0f + t * 0.8f) * 
                                   (float)Math.Cos(ny * 18.0f - t * 0.6f);
                    if (shimmer > 0.92f && auroraIntensity > 0.15f)
                    {
                        lightness += 0.08f;
                    }
                    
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
