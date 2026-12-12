// Shared pixel generator (Windows draws it through Direct2D, Lite through a canvas). Ported from
// Windows/Rendering/Backgrounds/AnimatedBubbleBackground.cs by tools/port_bg.py; edit HERE, both apps pick it up.
using System;
using BrokenNes.Windows.Rendering;

namespace NesEmulator.Backgrounds
{
    /// <summary>
    /// Animated bubble background with purple colors and chaotic resonance
    /// </summary>
    public sealed class AnimatedBubblePixels : PixelBackground
    {
        public override int PixelWidth => Width;
        public override int PixelHeight => Height;
        public override float Opacity => 0.7f;

        private const int Width = 64;
        private const int Height = 48;
        private double time = 0.0;
        private double timeSinceLastUpdate = 0.0;
        private const double UpdateInterval = 0.033; // ~30 FPS for smoother animation
        
        // Bubble parameters - more chaotic with varying speeds
        private readonly Bubble[] bubbles;
        private const int BubbleCount = 25; // More bubbles!
        
        private struct Bubble
        {
            public float X, Y;
            public float VX, VY;
            public float Size;
            public float Phase;
            public float Frequency;
            public float Speed;
        }
        
        public AnimatedBubblePixels()
        {
            // Initialize bubbles with chaotic parameters
            bubbles = new Bubble[BubbleCount];
            var random = new Random(42); // Seeded for consistency
            
            for (int i = 0; i < BubbleCount; i++)
            {
                bubbles[i] = new Bubble
                {
                    X = (float)random.NextDouble(),
                    Y = (float)random.NextDouble(),
                    VX = ((float)random.NextDouble() - 0.5f) * 0.15f,
                    VY = ((float)random.NextDouble() - 0.5f) * 0.15f + 0.05f, // Slight upward bias
                    Size = 0.03f + (float)random.NextDouble() * 0.12f, // Varying sizes
                    Phase = (float)random.NextDouble() * (float)Math.PI * 2.0f,
                    Frequency = 2.0f + (float)random.NextDouble() * 4.0f,
                    Speed = 0.5f + (float)random.NextDouble() * 1.5f
                };
            }
        }
        
        public override void Update(double deltaTime)
        {
            time += deltaTime * 0.6; // Animation speed
            timeSinceLastUpdate += deltaTime;
            
            // Update bubble positions with chaotic resonance
            for (int i = 0; i < bubbles.Length; i++)
            {
                bubbles[i].X += bubbles[i].VX * (float)deltaTime * bubbles[i].Speed;
                bubbles[i].Y += bubbles[i].VY * (float)deltaTime * bubbles[i].Speed;
                
                // Add sine wave movement for more chaotic motion
                bubbles[i].X += (float)Math.Sin(time * bubbles[i].Frequency + bubbles[i].Phase) * 0.002f;
                bubbles[i].Y += (float)Math.Cos(time * bubbles[i].Frequency * 0.7f + bubbles[i].Phase) * 0.002f;
                
                // Wrap around screen edges
                if (bubbles[i].X < -0.2f) bubbles[i].X = 1.2f;
                if (bubbles[i].X > 1.2f) bubbles[i].X = -0.2f;
                if (bubbles[i].Y < -0.2f) bubbles[i].Y = 1.2f;
                if (bubbles[i].Y > 1.2f) bubbles[i].Y = -0.2f;
            }
        }
        
        
        
        protected override void Regenerate()
        {
            if (timeSinceLastUpdate < UpdateInterval)
            {
                return; // Don't update too frequently
            }
            
            timeSinceLastUpdate = 0.0;
            
            var pixelData = new byte[Width * Height * 4];
            
            float t = (float)time;
            
            // Create base purple gradient background
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    float nx = x / (float)Width;
                    float ny = y / (float)Height;
                    
                    // Base purple gradient from dark to lighter purple
                    float gradient = ny * 0.3f + 0.1f;
                    
                    // Add subtle animated noise for chaotic effect
                    float noise = (float)Math.Sin(nx * 10.0f + t * 0.5f) * 
                                  (float)Math.Cos(ny * 8.0f - t * 0.3f) * 0.05f;
                    
                    float intensity = gradient + noise;
                    
                    // Calculate bubble contribution at this pixel
                    float bubbleIntensity = 0f;
                    float bubbleGlow = 0f;
                    
                    for (int i = 0; i < bubbles.Length; i++)
                    {
                        float dx = nx - bubbles[i].X;
                        float dy = ny - bubbles[i].Y;
                        float dist = (float)Math.Sqrt(dx * dx + dy * dy);
                        float bubbleRadius = bubbles[i].Size;
                        
                        // Bubble with soft edge and pulsing
                        float pulse = 1.0f + (float)Math.Sin(t * bubbles[i].Frequency + bubbles[i].Phase) * 0.15f;
                        float edgeSoftness = 0.015f;
                        
                        if (dist < bubbleRadius * pulse)
                        {
                            // Inside bubble - lighter with soft edges
                            float edgeFactor = 1.0f - Math.Clamp((bubbleRadius * pulse - dist) / edgeSoftness, 0f, 1f);
                            float bubbleCore = (1.0f - dist / (bubbleRadius * pulse)) * 0.6f;
                            bubbleIntensity += bubbleCore * (1.0f - edgeFactor * 0.7f);
                        }
                        
                        // Glow around bubble
                        float glowRadius = bubbleRadius * pulse * 2.0f;
                        if (dist < glowRadius)
                        {
                            float glowFactor = 1.0f - dist / glowRadius;
                            bubbleGlow += glowFactor * glowFactor * 0.15f;
                        }
                    }
                    
                    intensity += bubbleIntensity + bubbleGlow;
                    intensity = Math.Clamp(intensity, 0f, 1f);
                    
                    // Purple color palette (hue 270-300°)
                    // More saturated and varied purples with chaotic shifts
                    float hue = 270.0f + (float)Math.Sin(t * 0.4f + nx * 5.0f + ny * 3.0f) * 30.0f;
                    float saturation = 0.6f + intensity * 0.3f + (float)Math.Sin(t + nx * 8.0f) * 0.1f;
                    float lightness = intensity * 0.5f + 0.05f;
                    
                    // Add chaotic sparkle effect
                    float sparkle = (float)Math.Sin(nx * 50.0f + t * 3.0f) * 
                                    (float)Math.Cos(ny * 47.0f - t * 2.5f);
                    if (sparkle > 0.95f && bubbleIntensity > 0.1f)
                    {
                        lightness += 0.2f;
                    }
                    
                    // Convert HSL to RGB
                    var rgb = ColorMath.HslToRgb(hue, saturation, lightness);
                    
                    int offset = (y * Width + x) * 4;
                    pixelData[offset + 0] = rgb.b; // B
                    pixelData[offset + 1] = rgb.g; // G
                    pixelData[offset + 2] = rgb.r; // R
                    pixelData[offset + 3] = 255;   // A
                }
            }
            
            // Update or create bitmap
            Publish(pixelData);
        }
        
        
        // Call this from Render to regenerate when needed
    }
}
