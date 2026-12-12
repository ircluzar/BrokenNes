// Shared pixel generator (Windows draws it through Direct2D, Lite through a canvas). Ported from
// Windows/Rendering/Backgrounds/DriftingCloudsBackground.cs by tools/port_bg.py; edit HERE, both apps pick it up.
using System;
using BrokenNes.Windows.Rendering;

namespace NesEmulator.Backgrounds
{
    /// <summary>
    /// Serene drifting clouds background with soft, slow-moving cloud formations
    /// </summary>
    public sealed class DriftingCloudsPixels : PixelBackground
    {
        public override int PixelWidth => Width;
        public override int PixelHeight => Height;
        public override float Opacity => 0.7f;

        private const int Width = 64;
        private const int Height = 48;
        private double time = 0.0;
        private double timeSinceLastUpdate = 0.0;
        private const double UpdateInterval = 0.06;
        
        public override void Update(double deltaTime)
        {
            time += deltaTime * 0.08; // Very slow cloud drift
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
                    
                    // Sky gradient - darker at top, lighter at horizon
                    float skyGradient = ny * 0.3f + 0.08f;
                    
                    // Multi-octave noise for cloud formation
                    // Layer 1: Large cloud masses
                    float cloud1 = (float)Math.Sin((nx + t * 0.1f) * 3.0f) * 
                                   (float)Math.Cos((ny + t * 0.05f) * 2.5f);
                    
                    // Layer 2: Medium details
                    float cloud2 = (float)Math.Sin((nx + t * 0.15f) * 6.0f) * 
                                   (float)Math.Cos((ny - t * 0.08f) * 5.0f) * 0.5f;
                    
                    // Layer 3: Fine details
                    float cloud3 = (float)Math.Sin((nx - t * 0.12f) * 12.0f) * 
                                   (float)Math.Sin((ny + t * 0.06f) * 10.0f) * 0.25f;
                    
                    // Combine cloud layers with smooth threshold
                    float cloudNoise = (cloud1 + cloud2 + cloud3) / 3.0f;
                    
                    // Soft threshold for cloud visibility
                    float cloudDensity = Math.Max(0f, (cloudNoise - 0.2f) * 2.0f);
                    cloudDensity = cloudDensity * cloudDensity; // Square for softer falloff
                    
                    // Clouds appear more in the upper portion
                    cloudDensity *= (1.0f - ny * 0.7f);
                    
                    float intensity = skyGradient + cloudDensity * 0.25f;
                    intensity = Math.Clamp(intensity, 0.05f, 0.6f);
                    
                    // Warm sunset-ish sky colors
                    float hue = 200.0f + ny * 30.0f + cloudDensity * 15.0f; // Blue to slightly warmer
                    float saturation = 0.3f + cloudDensity * 0.2f;
                    float lightness = intensity * 0.5f;
                    
                    // Subtle color variation in clouds
                    if (cloudDensity > 0.1f)
                    {
                        hue += (float)Math.Sin(nx * 10.0f + t * 0.3f) * 5.0f;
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
