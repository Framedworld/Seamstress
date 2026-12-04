namespace Seamstress.Mcp;

/// <summary>Drawing on an RGBA buffer for annotated images: lines, dots and small capital text (a 5 x 7 pixel font).</summary>
public sealed class ImageDraw
{
    public int Width { get; }
    public int Height { get; }
    public byte[] Rgba { get; }

    public ImageDraw(int width, int height, byte[] rgba)
    {
        Width = width;
        Height = height;
        Rgba = rgba;
    }

    public ImageDraw(RgbaImage image) : this(image.Width, image.Height, image.Rgba) { }

    public RgbaImage ToImage() => new(Width, Height, Rgba);

    /// <summary>Colour from "#RRGGBB".</summary>
    public static (byte R, byte G, byte B) Hex(string hex)
    {
        hex = hex.TrimStart('#');
        if (hex.Length == 8)
            hex = hex[2..];
        if (hex.Length == 6 && int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out int v))
            return ((byte)(v >> 16), (byte)(v >> 8), (byte)v);
        return (255, 90, 95);
    }

    public void Set(int x, int y, (byte R, byte G, byte B) c, float alpha = 1f)
    {
        if (x < 0 || y < 0 || x >= Width || y >= Height)
            return;
        int o = 4 * (y * Width + x);
        if (alpha >= 1f)
        {
            Rgba[o] = c.R; Rgba[o + 1] = c.G; Rgba[o + 2] = c.B; Rgba[o + 3] = 255;
            return;
        }
        Rgba[o] = (byte)(Rgba[o] + (c.R - Rgba[o]) * alpha);
        Rgba[o + 1] = (byte)(Rgba[o + 1] + (c.G - Rgba[o + 1]) * alpha);
        Rgba[o + 2] = (byte)(Rgba[o + 2] + (c.B - Rgba[o + 2]) * alpha);
        Rgba[o + 3] = 255;
    }

    /// <summary>A line <paramref name="thickness"/> pixels wide; <paramref name="visible"/> may hide parts of it, and
    /// <paramref name="dash"/> &gt; 0 draws it dashed with dashes that many pixels long.</summary>
    public void Line(float x0, float y0, float x1, float y1, (byte R, byte G, byte B) c, int thickness = 1,
        Func<float, int, int, bool>? visible = null, int dash = 0)
    {
        float len = MathF.Max(MathF.Abs(x1 - x0), MathF.Abs(y1 - y0));
        int steps = Math.Max(1, (int)MathF.Ceiling(len));
        int lo = -(thickness - 1) / 2, hi = thickness / 2;
        for (int i = 0; i <= steps; i++)
        {
            if (dash > 0 && (i / dash) % 2 == 1)
                continue;
            float t = i / (float)steps;
            int x = (int)MathF.Floor(x0 + (x1 - x0) * t), y = (int)MathF.Floor(y0 + (y1 - y0) * t);
            if (visible != null && !visible(t, x, y))
                continue;
            for (int dy = lo; dy <= hi; dy++)
                for (int dx = lo; dx <= hi; dx++)
                    Set(x + dx, y + dy, c);
        }
    }

    public void Cross(int x, int y, int size, (byte R, byte G, byte B) c)
    {
        Line(x - size, y, x + size + 1, y, (0, 0, 0), 3);
        Line(x, y - size, x, y + size + 1, (0, 0, 0), 3);
        Line(x - size, y, x + size + 1, y, c);
        Line(x, y - size, x, y + size + 1, c);
    }

    // ---- text ----------------------------------------------------------------------------------------------------

    /// <summary>Width in pixels of <paramref name="text"/> at <paramref name="scale"/>.</summary>
    public static int TextWidth(string text, int scale) => text.Length == 0 ? 0 : (text.Length * 6 - 1) * scale;

    public static int TextHeight(int scale) => 7 * scale;

    /// <summary>Capitals with a one-pixel dark outline so they read over anything; (x, y) is the top left.</summary>
    public void Text(string text, int x, int y, int scale, (byte R, byte G, byte B) c, bool outline = true)
    {
        if (outline)
        {
            for (int oy = -1; oy <= 1; oy++)
                for (int ox = -1; ox <= 1; ox++)
                    if (ox != 0 || oy != 0)
                        Glyphs(text, x + ox, y + oy, scale, (12, 12, 14));
        }
        Glyphs(text, x, y, scale, c);
    }

    private void Glyphs(string text, int x, int y, int scale, (byte R, byte G, byte B) c)
    {
        foreach (char ch in text)
        {
            var rows = Glyph(ch);
            for (int r = 0; r < 7; r++)
                for (int b = 0; b < 5; b++)
                    if ((rows[r] & (0x10 >> b)) != 0)
                        for (int sy = 0; sy < scale; sy++)
                            for (int sx = 0; sx < scale; sx++)
                                Set(x + b * scale + sx, y + r * scale + sy, c);
            x += 6 * scale;
        }
    }

    private static byte[] Glyph(char ch)
    {
        ch = char.ToUpperInvariant(ch);
        return Font.TryGetValue(ch, out var g) ? g : Font['?'];
    }

    private static readonly Dictionary<char, byte[]> Font = new()
    {
        ['A'] = new byte[] { 0x0E, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11 },
        ['B'] = new byte[] { 0x1E, 0x11, 0x11, 0x1E, 0x11, 0x11, 0x1E },
        ['C'] = new byte[] { 0x0E, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0E },
        ['D'] = new byte[] { 0x1E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x1E },
        ['E'] = new byte[] { 0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x1F },
        ['F'] = new byte[] { 0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x10 },
        ['G'] = new byte[] { 0x0E, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0F },
        ['H'] = new byte[] { 0x11, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11 },
        ['I'] = new byte[] { 0x0E, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E },
        ['J'] = new byte[] { 0x07, 0x02, 0x02, 0x02, 0x02, 0x12, 0x0C },
        ['K'] = new byte[] { 0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11 },
        ['L'] = new byte[] { 0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1F },
        ['M'] = new byte[] { 0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11 },
        ['N'] = new byte[] { 0x11, 0x11, 0x19, 0x15, 0x13, 0x11, 0x11 },
        ['O'] = new byte[] { 0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E },
        ['P'] = new byte[] { 0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10 },
        ['Q'] = new byte[] { 0x0E, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0D },
        ['R'] = new byte[] { 0x1E, 0x11, 0x11, 0x1E, 0x14, 0x12, 0x11 },
        ['S'] = new byte[] { 0x0F, 0x10, 0x10, 0x0E, 0x01, 0x01, 0x1E },
        ['T'] = new byte[] { 0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04 },
        ['U'] = new byte[] { 0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E },
        ['V'] = new byte[] { 0x11, 0x11, 0x11, 0x11, 0x11, 0x0A, 0x04 },
        ['W'] = new byte[] { 0x11, 0x11, 0x11, 0x15, 0x15, 0x15, 0x0A },
        ['X'] = new byte[] { 0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11 },
        ['Y'] = new byte[] { 0x11, 0x11, 0x11, 0x0A, 0x04, 0x04, 0x04 },
        ['Z'] = new byte[] { 0x1F, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1F },
        ['0'] = new byte[] { 0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E },
        ['1'] = new byte[] { 0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E },
        ['2'] = new byte[] { 0x0E, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1F },
        ['3'] = new byte[] { 0x1F, 0x02, 0x04, 0x02, 0x01, 0x11, 0x0E },
        ['4'] = new byte[] { 0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02 },
        ['5'] = new byte[] { 0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E },
        ['6'] = new byte[] { 0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E },
        ['7'] = new byte[] { 0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08 },
        ['8'] = new byte[] { 0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E },
        ['9'] = new byte[] { 0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C },
        [' '] = new byte[] { 0, 0, 0, 0, 0, 0, 0 },
        ['-'] = new byte[] { 0, 0, 0, 0x1F, 0, 0, 0 },
        ['_'] = new byte[] { 0, 0, 0, 0, 0, 0, 0x1F },
        ['.'] = new byte[] { 0, 0, 0, 0, 0, 0x0C, 0x0C },
        [','] = new byte[] { 0, 0, 0, 0, 0x0C, 0x04, 0x08 },
        [':'] = new byte[] { 0, 0x0C, 0x0C, 0, 0x0C, 0x0C, 0 },
        ['('] = new byte[] { 0x02, 0x04, 0x08, 0x08, 0x08, 0x04, 0x02 },
        [')'] = new byte[] { 0x08, 0x04, 0x02, 0x02, 0x02, 0x04, 0x08 },
        ['/'] = new byte[] { 0, 0x01, 0x02, 0x04, 0x08, 0x10, 0 },
        ['\''] = new byte[] { 0x0C, 0x04, 0x08, 0, 0, 0, 0 },
        ['+'] = new byte[] { 0, 0x04, 0x04, 0x1F, 0x04, 0x04, 0 },
        ['#'] = new byte[] { 0x0A, 0x0A, 0x1F, 0x0A, 0x1F, 0x0A, 0x0A },
        ['&'] = new byte[] { 0x0C, 0x12, 0x14, 0x08, 0x15, 0x12, 0x0D },
        ['%'] = new byte[] { 0x18, 0x19, 0x02, 0x04, 0x08, 0x13, 0x03 },
        ['='] = new byte[] { 0, 0, 0x1F, 0, 0x1F, 0, 0 },
        ['?'] = new byte[] { 0x0E, 0x11, 0x01, 0x02, 0x04, 0, 0x04 },
    };
}
