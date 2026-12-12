// Shared pixel generator (Windows draws it through Direct2D, Lite through a canvas). Ported from
// Windows/Rendering/Backgrounds/LogisticMapBifurcationBackground.cs by tools/port_bg.py; edit HERE, both apps pick it up.
using System;
using BrokenNes.Windows.Rendering;

namespace NesEmulator.Backgrounds
{
    /// <summary>
    /// Logistic map bifurcation diagram - route to chaos visualization
    /// </summary>
    public sealed class LogisticMapBifurcationPixels : PixelBackground
    {
        public override int PixelWidth => Width;
        public override int PixelHeight => Height;
        public override float Opacity => 0.51f;

        private const int Width = 64;
        private const int Height = 48;
        private double time = 0.0;
        private double timeSinceLastUpdate = 0.0;
        private const double UpdateInterval = 0.058;
        
        public override void Update(double deltaTime)
        {
            time += deltaTime * 0.18;
            timeSinceLastUpdate += deltaTime;
        }
        
        
        
        protected override void Regenerate()
        {
            if (timeSinceLastUpdate < UpdateInterval)
                return;
            
            timeSinceLastUpdate = 0.0;
            
            var pixelData = new byte[Width * Height * 4];
            float t = (float)time;
            
            // Slowly scan through parameter space
            float rOffset = (float)Math.Sin(t * 0.15f) * 0.3f;
            
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    float nx = x / (float)Width;
                    float ny = y / (float)Height;
                    
                    // Map x to logistic parameter r (2.5 to 4.0)
                    float r = 2.8f + nx * 1.0f + rOffset;
                    
                    // Initialize population
                    float pop = ny;
                    
                    // Let transient die out
                    for (int i = 0; i < 50; i++)
                    {
                        pop = r * pop * (1.0f - pop);
                    }
                    
                    // Collect attractor points
                    float density = 0.0f;
                    for (int i = 0; i < 30; i++)
                    {
                        pop = r * pop * (1.0f - pop);
                        
                        // Measure closeness to current y position
                        float dist = Math.Abs(pop - ny);
                        if (dist < 0.05f)
                        {
                            density += (0.05f - dist) * 20.0f;
                        }
                    }
                    
                    float value = Math.Clamp(density, 0.0f, 1.0f);
                    
                    // Cobalt to cornflower blue
                    float hue = 210.0f + value * 25.0f;
                    float saturation = 0.6f + value * 0.25f;
                    float lightness = 0.18f + value * 0.35f;
                    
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
