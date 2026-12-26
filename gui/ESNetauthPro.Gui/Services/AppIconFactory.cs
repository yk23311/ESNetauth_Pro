using Avalonia.Controls;

namespace ESNetauthPro.Gui.Services;

public static class AppIconFactory
{
    private static readonly Lazy<byte[]> CachedIcoBytes = new(BuildIcoBytes);

    public static WindowIcon CreateIcon()
    {
        using var ms = new MemoryStream(CachedIcoBytes.Value, writable: false);
        return new WindowIcon(ms);
    }

    private static byte[] BuildIcoBytes()
    {
        const int size = 32;
        const int xorSize = size * size * 4;
        const int andRowBytes = ((size + 31) / 32) * 4;
        const int andSize = andRowBytes * size;
        const int dibHeaderSize = 40;
        const int imageBytes = dibHeaderSize + xorSize + andSize;

        using var ms = new MemoryStream(6 + 16 + imageBytes);
        using var bw = new BinaryWriter(ms);

        // ICONDIR
        bw.Write((ushort)0); // Reserved
        bw.Write((ushort)1); // Type: ICO
        bw.Write((ushort)1); // Count

        // ICONDIRENTRY
        bw.Write((byte)size);
        bw.Write((byte)size);
        bw.Write((byte)0);   // ColorCount
        bw.Write((byte)0);   // Reserved
        bw.Write((ushort)1); // Planes
        bw.Write((ushort)32); // BitCount
        bw.Write((uint)imageBytes);
        bw.Write((uint)(6 + 16)); // ImageOffset

        // BITMAPINFOHEADER
        bw.Write((uint)dibHeaderSize);
        bw.Write(size);
        bw.Write(size * 2); // Height * 2 (XOR + AND masks)
        bw.Write((ushort)1);
        bw.Write((ushort)32);
        bw.Write((uint)0); // BI_RGB
        bw.Write((uint)(xorSize + andSize));
        bw.Write(0);
        bw.Write(0);
        bw.Write((uint)0);
        bw.Write((uint)0);

        // 7x9 pixel glyphs for 'E' and 'S'
        string[] glyphE =
        [
            "1111111",
            "1100000",
            "1100000",
            "1100000",
            "1111110",
            "1100000",
            "1100000",
            "1100000",
            "1111111"
        ];
        string[] glyphS =
        [
            "0111110",
            "1100001",
            "1100000",
            "0111000",
            "0011110",
            "0000011",
            "0000011",
            "1000011",
            "0111110"
        ];

        // DIB is bottom-up
        for (var y = size - 1; y >= 0; y--)
        {
            for (var x = 0; x < size; x++)
            {
                if (!IsInsideRoundedRect(x + 0.5, y + 0.5, size, size, 7.0))
                {
                    bw.Write((uint)0x00000000);
                    continue;
                }

                var isGlyph = false;
                var gy = y - 11;
                if (gy is >= 0 and < 9)
                {
                    var gxE = x - 7;
                    if (gxE is >= 0 and < 7 && glyphE[gy][gxE] == '1')
                        isGlyph = true;
                    var gxS = x - 18;
                    if (gxS is >= 0 and < 7 && glyphS[gy][gxS] == '1')
                        isGlyph = true;
                }

                if (isGlyph)
                {
                    // Pure white BGRA
                    bw.Write((byte)0xFF);
                    bw.Write((byte)0xFF);
                    bw.Write((byte)0xFF);
                    bw.Write((byte)0xFF);
                }
                else
                {
                    // #2563EB -> R=37, G=99, B=235 (subtle vertical gradient)
                    var t = y / (double)(size - 1);
                    var r = (byte)Math.Clamp((int)(37 + (29 - 37) * t), 0, 255);
                    var g = (byte)Math.Clamp((int)(99 + (78 - 99) * t), 0, 255);
                    var b = (byte)Math.Clamp((int)(235 + (216 - 235) * t), 0, 255);
                    bw.Write(b);
                    bw.Write(g);
                    bw.Write(r);
                    bw.Write((byte)0xFF);
                }
            }
        }

        // AND mask (all 0 since 32-bit alpha channel is used)
        bw.Write(new byte[andSize]);
        return ms.ToArray();
    }

    private static bool IsInsideRoundedRect(double x, double y, double w, double h, double r)
    {
        var cx = x < r ? r : (x > w - r ? w - r : x);
        var cy = y < r ? r : (y > h - r ? h - r : y);
        var dx = x - cx;
        var dy = y - cy;
        return dx * dx + dy * dy <= r * r;
    }
}
