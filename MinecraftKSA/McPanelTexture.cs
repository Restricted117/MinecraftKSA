namespace MinecraftKSA;

/// The idle world panel: a grass-green Minecraft plate with a centred
/// "Play Minecraft" button. Rasterised once on the CPU, bottom-up so it matches
/// the GL readback convention the world quad's UVs already expect.
///
/// DECLARATION ORDER MATTERS: the palette and font must be declared before
/// Normal/Hover, because C# runs static field initialisers in textual order and
/// Build() reads both.
internal static class McPanelTexture
{
    public const int Width = 512;
    public const int Height = 288;

    // Button box, in top-down pixels.
    private const float BtnX = 116f, BtnY = 108f, BtnW = 280f, BtnH = 72f;

    // ---- palette (must precede Normal/Hover) ------------------------------
    private static readonly (byte R, byte G, byte B) GrassDeep = (0x24, 0x4A, 0x17);
    private static readonly (byte R, byte G, byte B) GrassMid = (0x3B, 0x74, 0x25);
    private static readonly (byte R, byte G, byte B) GrassLit = (0x55, 0x99, 0x33);
    private static readonly (byte R, byte G, byte B) EdgeDark = (0x14, 0x2A, 0x0D);
    private static readonly (byte R, byte G, byte B) FaceNormal = (0x6B, 0xAA, 0x3C);
    private static readonly (byte R, byte G, byte B) FaceHover = (0x8A, 0xCE, 0x57);
    private static readonly (byte R, byte G, byte B) BevelLit = (0xB6, 0xE8, 0x7C);
    private static readonly (byte R, byte G, byte B) BevelDark = (0x2C, 0x54, 0x1B);
    private static readonly (byte R, byte G, byte B) Ink = (0xFF, 0xFF, 0xFF);
    private static readonly (byte R, byte G, byte B) InkShadow = (0x16, 0x2C, 0x0E);
    private static readonly (byte R, byte G, byte B) Hint = (0xC8, 0xE8, 0xA6);

    // ---- 5x7 pixel font (must precede Normal/Hover) -----------------------
    private static readonly Dictionary<char, string[]> Font = new()
    {
        ['P'] = new[] { "11110", "10001", "10001", "11110", "10000", "10000", "10000" },
        ['M'] = new[] { "10001", "11011", "10101", "10101", "10001", "10001", "10001" },
        ['a'] = new[] { "00000", "00000", "01110", "00001", "01111", "10001", "01111" },
        ['c'] = new[] { "00000", "00000", "01110", "10001", "10000", "10001", "01110" },
        ['e'] = new[] { "00000", "00000", "01110", "10001", "11111", "10000", "01110" },
        ['f'] = new[] { "00110", "01001", "01000", "11100", "01000", "01000", "01000" },
        ['i'] = new[] { "00100", "00000", "01100", "00100", "00100", "00100", "01110" },
        ['k'] = new[] { "10000", "10000", "10010", "10100", "11000", "10100", "10010" },
        ['l'] = new[] { "01100", "00100", "00100", "00100", "00100", "00100", "01110" },
        ['n'] = new[] { "00000", "00000", "11110", "10001", "10001", "10001", "10001" },
        ['o'] = new[] { "00000", "00000", "01110", "10001", "10001", "10001", "01110" },
        ['p'] = new[] { "00000", "00000", "11110", "10001", "11110", "10000", "10000" },
        ['r'] = new[] { "00000", "00000", "10110", "11001", "10000", "10000", "10000" },
        ['t'] = new[] { "01000", "01000", "11100", "01000", "01000", "01001", "00110" },
        ['y'] = new[] { "00000", "00000", "10001", "10001", "01111", "00001", "01110" },
        [' '] = new[] { "00000", "00000", "00000", "00000", "00000", "00000", "00000" },
    };

    // ---- rasters (last, so the above are ready) ---------------------------
    public static readonly byte[] Normal = Build(false);
    public static readonly byte[] Hover = Build(true);

    /// u,v come from the world raycast: v = 1 at the panel's top edge.
    public static bool HitButton(float u, float v)
    {
        float px = u * Width;
        float py = (1f - v) * Height;
        return px >= BtnX && px <= BtnX + BtnW && py >= BtnY && py <= BtnY + BtnH;
    }

    private static byte[] Build(bool hover)
    {
        var buf = new byte[Width * Height * 4];
        try
        {
            Paint(buf, hover);
        }
        catch (Exception ex)
        {
            // A failed static initialiser is permanent for the process, so never
            // let one escape: fall back to a plain green plate.
            Console.WriteLine($"[MinecraftKSA] McPanelTexture.Build failed: {ex}");
            McLog.Error("McPanelTexture.Build", ex);
            SolidFill(buf, GrassMid);
        }
        return buf;
    }

    private static void Paint(byte[] buf, bool hover)
    {
        // Ground: vertical grass gradient + deterministic dither + vignette.
        for (int y = 0; y < Height; y++)
        {
            float t = y / (float)(Height - 1);
            var a = t < 0.55f ? GrassDeep : GrassMid;
            var b = t < 0.55f ? GrassMid : GrassLit;
            float k = t < 0.55f ? t / 0.55f : (t - 0.55f) / 0.45f;

            for (int x = 0; x < Width; x++)
            {
                float fx = (x / (float)Width - 0.5f) * 2f;
                float fy = (y / (float)Height - 0.5f) * 2f;
                float vig = 1f - 0.30f * MathF.Min(1f, (fx * fx + fy * fy) * 0.62f);

                int n = Hash(x, y);
                float dither = ((n & 15) - 7.5f) * 0.9f;

                // faint block lattice, evoking terrain tiles
                bool seam = (x % 32 == 0) || (y % 32 == 0);
                float lattice = seam ? -5f : 0f;

                byte r = Clamp(Lerp(a.R, b.R, k) * vig + dither + lattice);
                byte g = Clamp(Lerp(a.G, b.G, k) * vig + dither + lattice);
                byte bl = Clamp(Lerp(a.B, b.B, k) * vig + dither + lattice);
                Put(buf, x, y, r, g, bl, 255);
            }
        }

        // Frame: dark inset border with a lit top lip.
        Rect(buf, 0, 0, Width, 4, EdgeDark);
        Rect(buf, 0, Height - 4, Width, 4, EdgeDark);
        Rect(buf, 0, 0, 4, Height, EdgeDark);
        Rect(buf, Width - 4, 0, 4, Height, EdgeDark);
        Rect(buf, 4, 4, Width - 8, 2, GrassLit);

        // Wordmark.
        Text(buf, "Minecraft", 150, 44, 4, Ink, InkShadow);
        Rect(buf, 150, 84, 212, 2, BevelLit);
        Rect(buf, 150, 86, 212, 1, EdgeDark);

        // Button: shadow, dark rim, face, bevels.
        int bx = (int)BtnX, by = (int)BtnY, bw = (int)BtnW, bh = (int)BtnH;
        Rect(buf, bx + 5, by + 6, bw, bh, EdgeDark);          // drop shadow
        Rect(buf, bx, by, bw, bh, EdgeDark);                  // rim
        var face = hover ? FaceHover : FaceNormal;
        Rect(buf, bx + 3, by + 3, bw - 6, bh - 6, face);
        Rect(buf, bx + 3, by + 3, bw - 6, 3, BevelLit);       // top bevel
        Rect(buf, bx + 3, by + 3, 3, bh - 6, BevelLit);       // left bevel
        Rect(buf, bx + 3, by + bh - 6, bw - 6, 3, BevelDark); // bottom bevel
        Rect(buf, bx + bw - 6, by + 3, 3, bh - 6, BevelDark); // right bevel

        if (hover)
        {
            Rect(buf, bx + 6, by + 6, bw - 12, 1, BevelLit);
            Rect(buf, bx + 6, by + bh - 7, bw - 12, 1, BevelLit);
        }

        Text(buf, "Play Minecraft", bx + 15, by + 25, 3, Ink, InkShadow);
        Text(buf, "click to play", 179, 214, 2, Hint, InkShadow);

        // Corner pips.
        Pip(buf, 14, 14); Pip(buf, Width - 22, 14);
        Pip(buf, 14, Height - 22); Pip(buf, Width - 22, Height - 22);
    }

    private static void SolidFill(byte[] buf, (byte R, byte G, byte B) c)
    {
        for (int i = 0; i < Width * Height; i++)
        {
            buf[i * 4] = c.R; buf[i * 4 + 1] = c.G;
            buf[i * 4 + 2] = c.B; buf[i * 4 + 3] = 255;
        }
    }

    private static void Pip(byte[] buf, int x, int y)
    {
        Rect(buf, x, y, 8, 8, EdgeDark);
        Rect(buf, x + 1, y + 1, 6, 6, BevelLit);
        Rect(buf, x + 2, y + 2, 4, 4, GrassMid);
    }

    // ---- raster helpers (y is top-down; stored bottom-up) ----------------

    private static void Put(byte[] buf, int x, int y, byte r, byte g, byte b, byte a)
    {
        if ((uint)x >= Width || (uint)y >= Height) return;
        int i = ((Height - 1 - y) * Width + x) * 4;
        buf[i] = r; buf[i + 1] = g; buf[i + 2] = b; buf[i + 3] = a;
    }

    private static void Rect(byte[] buf, int x, int y, int w, int h,
                             (byte R, byte G, byte B) c)
    {
        for (int j = y; j < y + h; j++)
            for (int i = x; i < x + w; i++)
                Put(buf, i, j, c.R, c.G, c.B, 255);
    }

    private static void Text(byte[] buf, string s, int x, int y, int scale,
                             (byte R, byte G, byte B) fg, (byte R, byte G, byte B) shadow)
    {
        int pen = x;
        foreach (char ch in s)
        {
            // Guard the lookup as well as the glyph shape — a missing or short
            // row must degrade to a blank cell, never throw.
            if (Font is not null && Font.TryGetValue(ch, out var rows) && rows is { Length: >= 7 })
            {
                for (int r = 0; r < 7; r++)
                {
                    string row = rows[r];
                    if (row is null || row.Length < 5) continue;
                    for (int c = 0; c < 5; c++)
                    {
                        if (row[c] != '1') continue;
                        Rect(buf, pen + c * scale + scale, y + r * scale + scale,
                             scale, scale, shadow);
                        Rect(buf, pen + c * scale, y + r * scale, scale, scale, fg);
                    }
                }
            }
            pen += 6 * scale;
        }
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
    private static byte Clamp(float v) => (byte)Math.Clamp((int)MathF.Round(v), 0, 255);

    private static int Hash(int x, int y)
    {
        unchecked
        {
            int h = x * 374761393 + y * 668265263;
            h = (h ^ (h >> 13)) * 1274126177;
            return h ^ (h >> 16);
        }
    }
}