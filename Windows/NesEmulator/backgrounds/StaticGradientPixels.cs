using System;

namespace NesEmulator.Backgrounds;

/// <summary>The default background: horizontal dark-grey -> black -> dark-grey gradient with 8x8 Bayer dithering (256x240, static).</summary>
public sealed class StaticGradientPixels : PixelBackground
{
    private static readonly float[,] BayerMatrix8x8 = new float[8, 8]
    {
        {  0f/64f, 48f/64f, 12f/64f, 60f/64f,  3f/64f, 51f/64f, 15f/64f, 63f/64f },
        { 32f/64f, 16f/64f, 44f/64f, 28f/64f, 35f/64f, 19f/64f, 47f/64f, 31f/64f },
        {  8f/64f, 56f/64f,  4f/64f, 52f/64f, 11f/64f, 59f/64f,  7f/64f, 55f/64f },
        { 40f/64f, 24f/64f, 36f/64f, 20f/64f, 43f/64f, 27f/64f, 39f/64f, 23f/64f },
        {  2f/64f, 50f/64f, 14f/64f, 62f/64f,  1f/64f, 49f/64f, 13f/64f, 61f/64f },
        { 34f/64f, 18f/64f, 46f/64f, 30f/64f, 33f/64f, 17f/64f, 45f/64f, 29f/64f },
        { 10f/64f, 58f/64f,  6f/64f, 54f/64f,  9f/64f, 57f/64f,  5f/64f, 53f/64f },
        { 42f/64f, 26f/64f, 38f/64f, 22f/64f, 41f/64f, 25f/64f, 37f/64f, 21f/64f }
    };
    private static readonly byte[] GradientPalette = { 0, 12, 24, 36, 50 };
    public override int PixelWidth => 256;
    public override int PixelHeight => 240;
    public override void Update(double deltaTime) { }
    private bool done;
    protected override void Regenerate()
    {
        if (done) return;
        done = true;
        int w = PixelWidth, h = PixelHeight;
        var pixelData = new byte[w * h * 4];
        float centerX = w * 0.5f;
        int paletteSize = GradientPalette.Length;
        for (int i = 0; i < w * h; i++)
        {
            int x = i % w, y = i / w;
            float distFromCenterX = Math.Abs((x - centerX) / centerX);
            float intensity = Math.Clamp(1.0f - (float)Math.Pow(distFromCenterX, 1.8), 0f, 1f);
            float paletteFloat = intensity * (paletteSize - 1);
            float threshold = BayerMatrix8x8[y & 7, x & 7];
            float fractional = paletteFloat - (float)Math.Floor(paletteFloat);
            int paletteIndex = (int)paletteFloat;
            if (fractional > threshold && paletteIndex < paletteSize - 1) paletteIndex++;
            paletteIndex = Math.Clamp(paletteIndex, 0, paletteSize - 1);
            byte c = GradientPalette[paletteIndex];
            int o = i * 4;
            pixelData[o] = c; pixelData[o + 1] = c; pixelData[o + 2] = c; pixelData[o + 3] = 255;
        }
        Publish(pixelData);
    }
}
