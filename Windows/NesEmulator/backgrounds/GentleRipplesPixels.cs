// Shared pixel generator (Windows draws it through Direct2D, Lite through a canvas). Ported from
// Windows/Rendering/Backgrounds/GentleRipplesBackground.cs by tools/port_bg.py; edit HERE, both apps pick it up.
using System;
using BrokenNes.Windows.Rendering;

namespace NesEmulator.Backgrounds
{
    /// <summary>
    /// Serene water ripple background with slow, calming concentric waves
    /// </summary>
    public sealed class GentleRipplesPixels : PixelBackground
    {
        public override int PixelWidth => Width;
        public override int PixelHeight => Height;
        public override float Opacity => 0.6f;

        private const int Width = 64;
        private const int Height = 48;
        private double time = 0.0;
        private double timeSinceLastUpdate = 0.0;
        private const double UpdateInterval = 0.05;
        
        // Ripple sources
        private struct RippleSource
        {
            public float X, Y;
            public float Phase;
            public float Speed;
        }
        
        private readonly RippleSource[] rippleSources;
        
        public GentleRipplesPixels()
        {
            // Initialize a few ripple sources at strategic positions
            rippleSources = new RippleSource[]
            {
                new RippleSource { X = 0.3f, Y = 0.4f, Phase = 0.0f, Speed = 0.2f },
                new RippleSource { X = 0.7f, Y = 0.6f, Phase = 1.5f, Speed = 0.15f },
                new RippleSource { X = 0.5f, Y = 0.3f, Phase = 3.0f, Speed = 0.18f }
            };
        }
        
        public override void Update(double deltaTime)
        {
            time += deltaTime * 0.12; // Very slow ripple propagation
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
                    
                    // Base color - deep blue
                    float baseIntensity = 0.12f;
                    
                    // Accumulate ripple effects from all sources
                    float rippleEffect = 0f;
                    
                    foreach (var source in rippleSources)
                    {
                        float dx = nx - source.X;
                        float dy = ny - source.Y;
                        float distance = (float)Math.Sqrt(dx * dx + dy * dy);
                        
                        // Concentric ripples expanding outward
                        float ripple = (float)Math.Sin((distance * 15.0f) - (t * source.Speed) + source.Phase);
                        
                        // Fade out with distance
                        float attenuation = 1.0f / (1.0f + distance * 3.0f);
                        
                        rippleEffect += ripple * attenuation * 0.15f;
                    }
                    
                    float intensity = baseIntensity + rippleEffect;
                    intensity = Math.Clamp(intensity, 0.05f, 0.5f);
                    
                    // Blue water colors with slight color shift based on depth
                    float hue = 200.0f + rippleEffect * 20.0f; // Blue to cyan
                    float saturation = 0.65f + Math.Abs(rippleEffect) * 0.25f;
                    float lightness = intensity * 0.45f;
                    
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
