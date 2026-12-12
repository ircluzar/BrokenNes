// Shared pixel generator (Windows draws it through Direct2D, Lite through a canvas). Ported from
// Windows/Rendering/Backgrounds/ReactDiffusionBackground.cs by tools/port_bg.py; edit HERE, both apps pick it up.
using System;
using BrokenNes.Windows.Rendering;

namespace NesEmulator.Backgrounds
{
    /// <summary>
    /// Reaction-diffusion system creating organic patterns
    /// </summary>
    public sealed class ReactDiffusionPixels : PixelBackground
    {
        public override int PixelWidth => Width;
        public override int PixelHeight => Height;
        public override float Opacity => 0.55f;

        private const int Width = 64;
        private const int Height = 48;
        private double time = 0.0;
        private double timeSinceLastUpdate = 0.0;
        private const double UpdateInterval = 0.05;
        
        private float[,] gridA;
        private float[,] gridB;
        
        public ReactDiffusionPixels()
        {
            gridA = new float[Width, Height];
            gridB = new float[Width, Height];
            
            var rand = new Random(789);
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    gridA[x, y] = 1.0f;
                    gridB[x, y] = (float)rand.NextDouble() < 0.1f ? 1.0f : 0.0f;
                }
            }
        }
        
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
            
            // Gray-Scott parameters
            float Da = 1.0f;
            float Db = 0.5f;
            float f = 0.055f; // Feed rate
            float k = 0.062f; // Kill rate
            float dt = 0.5f;
            
            // Update grid
            var newA = new float[Width, Height];
            var newB = new float[Width, Height];
            
            for (int y = 1; y < Height - 1; y++)
            {
                for (int x = 1; x < Width - 1; x++)
                {
                    float a = gridA[x, y];
                    float b = gridB[x, y];
                    
                    // Laplacian
                    float laplaceA = (gridA[x - 1, y] + gridA[x + 1, y] + gridA[x, y - 1] + gridA[x, y + 1] - 4.0f * a);
                    float laplaceB = (gridB[x - 1, y] + gridB[x + 1, y] + gridB[x, y - 1] + gridB[x, y + 1] - 4.0f * b);
                    
                    float abb = a * b * b;
                    newA[x, y] = a + (Da * laplaceA - abb + f * (1.0f - a)) * dt;
                    newB[x, y] = b + (Db * laplaceB + abb - (k + f) * b) * dt;
                    
                    newA[x, y] = Math.Clamp(newA[x, y], 0.0f, 1.0f);
                    newB[x, y] = Math.Clamp(newB[x, y], 0.0f, 1.0f);
                }
            }
            
            gridA = newA;
            gridB = newB;
            
            var pixelData = new byte[Width * Height * 4];
            
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    float value = gridB[x, y];
                    
                    // Indigo to light blue
                    float hue = 220.0f + value * 40.0f;
                    float saturation = 0.6f;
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
