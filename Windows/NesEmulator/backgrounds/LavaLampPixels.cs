// Shared pixel generator (Windows draws it through Direct2D, Lite through a canvas). Ported from
// Windows/Rendering/Backgrounds/LavaLampBackground.cs by tools/port_bg.py; edit HERE, both apps pick it up.
using System;
using BrokenNes.Windows.Rendering;

namespace NesEmulator.Backgrounds
{
    /// <summary>
    /// Lava lamp effect with metaball blobs rising slowly
    /// </summary>
    public sealed class LavaLampPixels : PixelBackground
    {
        public override int PixelWidth => Width;
        public override int PixelHeight => Height;
        public override float Opacity => 0.6f;

        private const int Width = 64;
        private const int Height = 48;
        private const int NumBlobs = 6;
        private double time = 0.0;
        private double timeSinceLastUpdate = 0.0;
        private const double UpdateInterval = 0.05;
        
        private (float x, float y, float radius, float phase)[] blobs;
        
        public LavaLampPixels()
        {
            blobs = new (float, float, float, float)[NumBlobs];
            var rand = new Random(123);
            for (int i = 0; i < NumBlobs; i++)
            {
                blobs[i] = (
                    (float)rand.NextDouble(),
                    (float)rand.NextDouble(),
                    0.15f + (float)rand.NextDouble() * 0.1f,
                    (float)rand.NextDouble() * 6.28f
                );
            }
        }
        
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
            
            // Update blob positions
            for (int i = 0; i < NumBlobs; i++)
            {
                float phase = blobs[i].phase;
                blobs[i].x = 0.5f + (float)Math.Sin(t * 0.4f + phase) * 0.3f;
                blobs[i].y = ((t * 0.1f + phase) % 1.0f);
            }
            
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    float nx = x / (float)Width;
                    float ny = y / (float)Height;
                    
                    // Metaball calculation
                    float value = 0.0f;
                    for (int i = 0; i < NumBlobs; i++)
                    {
                        float dx = nx - blobs[i].x;
                        float dy = ny - blobs[i].y;
                        float dist = (float)Math.Sqrt(dx * dx + dy * dy);
                        value += blobs[i].radius / (dist + 0.001f);
                    }
                    
                    value = Math.Clamp(value, 0.0f, 1.0f);
                    
                    // Warm magenta to orange
                    float hue = 320.0f + value * 60.0f;
                    float saturation = 0.7f;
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
