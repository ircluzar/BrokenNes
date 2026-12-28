namespace NesEmulator.Mix;

/// <summary>Game Boy shades as NES colours: the classic green DMG look (default) or plain greys.</summary>
internal static class GbShades
{
    /// <summary>The DMG screen: #9BBC0F, #8BAC0F, #306230, #0F380F (lightest first).</summary>
    public static readonly (int r, int g, int b)[] Green = { (0x9B, 0xBC, 0x0F), (0x8B, 0xAC, 0x0F), (0x30, 0x62, 0x30), (0x0F, 0x38, 0x0F) };
    public static int Shade(byte palette, int index) => palette >> (index * 2) & 3;
    /// <summary>A shade (0 lightest .. 3 darkest) as the NES colour nearest the chosen Game Boy look's.</summary>
    public static byte Nes(int shade) { var (r, g, b) = GbLook.Shades[shade]; return NesPalette.Nearest(r, g, b); }
    /// <summary>A shade as a SNES / CGB BGR555 colour in the chosen Game Boy look.</summary>
    public static ushort Bgr555(int shade) { var (r, g, b) = GbLook.Shades[shade]; return (ushort)(r >> 3 | (g >> 3) << 5 | (b >> 3) << 10); }
    /// <summary>Colour <paramref name="c"/> of a CGB palette as BGR555.</summary>
    public static ushort Cgb(byte[] palRam, int palette, int c) { int o = palette * 8 + c * 2; return (ushort)((palRam[o] | palRam[o + 1] << 8) & 0x7FFF); }   // bit 15 is unused on the chip; a game may leave it set, and the SNES colour tables have 32,768 entries
}

/// <summary>Which Game Boy screen colours to show: the original DMG green, greyscale, the Game Boy Pocket's tamer
/// greens, or Game Boy Color colours (a DMG game runs on a GBC in its compatibility mode, colourised by title).</summary>
public enum GbPaletteChoice { Green, Grey, Pocket, Color }

/// <summary>
/// BrokenNes 2: the Game Boy look, app-wide. <see cref="Palette"/> applies wherever a Game Boy picture is shown: the
/// Game Boy console, other consoles' games through the Game Boy picture chips (stock DMG, enhanced DMGS - Color runs that chip as a GBC)
/// and Game Boy games through NES/SNES picture chips. The inversions apply to those cross-console translations only: background and sprites apart.
/// <para>
/// Every path is upright by default: a colour's Game Boy shade follows its own brightness (<see cref="NesEmulator.Gb.GbColour.ShadeOf"/>), so bright is light and dark is dark,
/// whatever console the game is and whichever Game Boy chip draws it. <see cref="InvertBackground"/> mirrors the lightness of the background - the layers AND the backdrop -
/// and <see cref="InvertSprites"/> that of the sprites, the same way on every path: a DMG shade s becomes 3 - s, a Game Boy Color colour has its lightness mirrored with its hue kept
/// (<see cref="NesEmulator.Gb.GbColour.FlipLightness"/>, not a colour negative). The bezel around a cropped picture and the black outside a picture never flip.
/// </para>
/// </summary>
public static class GbLook
{
    public static volatile GbPaletteChoice Palette = GbPaletteChoice.Green;
    public static volatile bool InvertBackground, InvertSprites;

    private static readonly (int r, int g, int b)[] Grey = { (0xFF, 0xFF, 0xFF), (0xAA, 0xAA, 0xAA), (0x55, 0x55, 0x55), (0x00, 0x00, 0x00) };
    /// <summary>The Game Boy Pocket's screen: greys with a faint olive cast.</summary>
    private static readonly (int r, int g, int b)[] Pocket = { (0xC4, 0xCF, 0xA1), (0x8B, 0x95, 0x6D), (0x4D, 0x53, 0x3C), (0x1F, 0x1F, 0x1F) };

    /// <summary>The 4 DMG shades (lightest first) of the chosen look (Color: the original green, for places that need shades).</summary>
    public static (int r, int g, int b)[] Shades => Palette switch { GbPaletteChoice.Grey => Grey, GbPaletteChoice.Pocket => Pocket, _ => GbShades.Green };
    public static uint Argb(int shade) { var (r, g, b) = Shades[shade & 3]; return 0xFF000000u | (uint)(r << 16 | g << 8 | b); }
    /// <summary>Game Boy Color colours wanted (Game Boy pictures run as a GBC).</summary>
    public static bool Color => Palette == GbPaletteChoice.Color;
    public static int Background(int shade) => InvertBackground ? 3 - shade : shade;
    public static int Sprite(int shade) => InvertSprites ? 3 - shade : shade;
    /// <summary>A BGR555 colour with its lightness mirrored when asked (hue and saturation kept: <see cref="NesEmulator.Gb.GbColour.FlipLightness555"/>).</summary>
    public static ushort BackgroundColour(ushort bgr) => InvertBackground ? NesEmulator.Gb.GbColour.FlipLightness555(bgr) : bgr;
    public static ushort SpriteColour(ushort bgr) => InvertSprites ? NesEmulator.Gb.GbColour.FlipLightness555(bgr) : bgr;

    public static string Key(GbPaletteChoice p) => p.ToString().ToLowerInvariant();
    public static GbPaletteChoice FromKey(string? key) => key?.ToLowerInvariant() switch
    {
        "grey" or "gray" or "greyscale" or "grayscale" => GbPaletteChoice.Grey,
        "pocket" => GbPaletteChoice.Pocket,
        "color" or "colour" or "cgb" => GbPaletteChoice.Color,
        _ => GbPaletteChoice.Green,
    };
}
