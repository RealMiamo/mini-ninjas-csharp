using System.Buffers.Binary;
using System.IO.Compression;

namespace MiniNinjas.Mods;

/// <summary>A decoded image as straight RGBA8, origin top-left.</summary>
public sealed class Rgba(int width, int height)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public byte[] Pixels { get; } = new byte[width * height * 4];

    public (byte r, byte g, byte b, byte a) Get(int x, int y)
    {
        int i = (Math.Clamp(y, 0, Height - 1) * Width + Math.Clamp(x, 0, Width - 1)) * 4;
        return (Pixels[i], Pixels[i + 1], Pixels[i + 2], Pixels[i + 3]);
    }

    /// <summary>
    /// Box-average downscale (and nearest on the way up).
    /// <para>
    /// ⚠ NOT byte-identical to the Python baker, which resizes through PIL's LANCZOS. No
    /// hand-written resampler will match PIL exactly, so the port is tested on the parts that CAN
    /// be compared exactly — the TEX container parse and the DXT1 block encoder — and the resize is
    /// accepted as visually equivalent rather than claimed identical. A box average over the source
    /// footprint is the right choice for mip generation regardless: every source pixel contributes
    /// once, which is what stops a downscaled texture shimmering.
    /// </para>
    /// </summary>
    public Rgba Resize(int w, int h)
    {
        if (w == Width && h == Height) return this;
        var dst = new Rgba(w, h);
        double sx = (double)Width / w, sy = (double)Height / h;
        for (int y = 0; y < h; y++)
        {
            int y0 = (int)(y * sy), y1 = Math.Max(y0 + 1, (int)((y + 1) * sy));
            for (int x = 0; x < w; x++)
            {
                int x0 = (int)(x * sx), x1 = Math.Max(x0 + 1, (int)((x + 1) * sx));
                int r = 0, g = 0, b = 0, a = 0, n = 0;
                for (int yy = y0; yy < y1 && yy < Height; yy++)
                    for (int xx = x0; xx < x1 && xx < Width; xx++)
                    {
                        int i = (yy * Width + xx) * 4;
                        r += Pixels[i]; g += Pixels[i + 1]; b += Pixels[i + 2]; a += Pixels[i + 3]; n++;
                    }
                if (n == 0) n = 1;
                int o = (y * w + x) * 4;
                dst.Pixels[o] = (byte)(r / n); dst.Pixels[o + 1] = (byte)(g / n);
                dst.Pixels[o + 2] = (byte)(b / n); dst.Pixels[o + 3] = (byte)(a / n);
            }
        }
        return dst;
    }
}

/// <summary>
/// A PNG decoder, written out rather than taken from ImageSharp or System.Drawing: this tool ships
/// as one trimmed self-contained exe, and a mod's texture is always an 8-bit PNG.
/// Handles greyscale, palette, RGB and RGBA at 8 bits per channel, non-interlaced — and says
/// plainly what it cannot do instead of producing wrong pixels.
/// </summary>
public static class Png
{
    static readonly byte[] Sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static Rgba Decode(byte[] data)
    {
        if (data.Length < 8 || !data.AsSpan(0, 8).SequenceEqual(Sig))
            throw new InvalidDataException("not a PNG");

        int w = 0, h = 0, bitDepth = 0, colorType = 0, interlace = 0;
        byte[]? palette = null, alphaTab = null;
        var idat = new MemoryStream();
        int pos = 8;

        while (pos + 8 <= data.Length)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(pos));
            string type = System.Text.Encoding.ASCII.GetString(data, pos + 4, 4);
            int body = pos + 8;
            if (len < 0 || body + len > data.Length) break;
            switch (type)
            {
                case "IHDR":
                    w = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(body));
                    h = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(body + 4));
                    bitDepth = data[body + 8]; colorType = data[body + 9];
                    interlace = data[body + 12];
                    break;
                case "PLTE": palette = data[body..(body + len)]; break;
                case "tRNS": alphaTab = data[body..(body + len)]; break;
                case "IDAT": idat.Write(data, body, len); break;
            }
            if (type == "IEND") break;
            pos = body + len + 4;          // + CRC
        }

        if (w <= 0 || h <= 0) throw new InvalidDataException("PNG has no IHDR");
        if (bitDepth != 8) throw new NotSupportedException($"PNG bit depth {bitDepth}: only 8 is supported");
        if (interlace != 0) throw new NotSupportedException("interlaced PNG is not supported");

        int channels = colorType switch
        {
            0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4,
            _ => throw new NotSupportedException($"PNG colour type {colorType}")
        };
        if (colorType == 3 && palette is null) throw new InvalidDataException("palette PNG with no PLTE");

        idat.Position = 0;
        using var zs = new ZLibStream(idat, CompressionMode.Decompress);
        int stride = w * channels;
        var raw = new byte[(stride + 1) * h];
        zs.ReadExactly(raw);

        // undo the per-scanline filters, in place into a packed buffer
        var lines = new byte[h * stride];
        var zero = new byte[stride];
        for (int y = 0; y < h; y++)
        {
            int ft = raw[y * (stride + 1)];
            var cur = raw.AsSpan(y * (stride + 1) + 1, stride);
            var prev = y == 0 ? zero.AsSpan() : lines.AsSpan((y - 1) * stride, stride);
            var outLine = lines.AsSpan(y * stride, stride);
            cur.CopyTo(outLine);
            for (int i = 0; i < stride; i++)
            {
                int a = i >= channels ? outLine[i - channels] : 0;
                int b = prev[i];
                int c = i >= channels ? prev[i - channels] : 0;
                outLine[i] = ft switch
                {
                    0 => outLine[i],
                    1 => (byte)(outLine[i] + a),
                    2 => (byte)(outLine[i] + b),
                    3 => (byte)(outLine[i] + ((a + b) >> 1)),
                    4 => (byte)(outLine[i] + Paeth(a, b, c)),
                    _ => throw new InvalidDataException($"PNG filter type {ft}")
                };
            }
        }

        var img = new Rgba(w, h);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int s = y * stride + x * channels, d = (y * w + x) * 4;
                byte r, g, b, a = 255;
                switch (colorType)
                {
                    case 0: r = g = b = lines[s]; break;
                    case 4: r = g = b = lines[s]; a = lines[s + 1]; break;
                    case 2: r = lines[s]; g = lines[s + 1]; b = lines[s + 2]; break;
                    case 6: r = lines[s]; g = lines[s + 1]; b = lines[s + 2]; a = lines[s + 3]; break;
                    default:
                        int ix = lines[s] * 3;
                        r = palette![ix]; g = palette[ix + 1]; b = palette[ix + 2];
                        if (alphaTab is not null && lines[s] < alphaTab.Length) a = alphaTab[lines[s]];
                        break;
                }
                img.Pixels[d] = r; img.Pixels[d + 1] = g; img.Pixels[d + 2] = b; img.Pixels[d + 3] = a;
            }
        return img;
    }

    /// <summary>
    /// Write an RGBA image back out as a PNG. Only needed for the launcher's logo, which is
    /// recoloured and resized before it reaches the page, so the original bytes cannot be reused.
    /// Filter 0 on every scanline: the image is tiny and zlib does the work.
    /// </summary>
    public static byte[] Encode(Rgba img)
    {
        var raw = new byte[(img.Width * 4 + 1) * img.Height];
        for (int y = 0, o = 0; y < img.Height; y++)
        {
            raw[o++] = 0;                                     // filter: none
            Array.Copy(img.Pixels, y * img.Width * 4, raw, o, img.Width * 4);
            o += img.Width * 4;
        }
        using var z = new MemoryStream();
        using (var zs = new ZLibStream(z, CompressionLevel.Optimal, true)) zs.Write(raw);

        using var ms = new MemoryStream();
        ms.Write(Sig);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, img.Width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), img.Height);
        ihdr[8] = 8; ihdr[9] = 6;                              // 8-bit RGBA
        Chunk(ms, "IHDR", ihdr);
        Chunk(ms, "IDAT", z.ToArray());
        Chunk(ms, "IEND", []);
        return ms.ToArray();
    }

    static void Chunk(Stream s, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        var t = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(t); s.Write(data);
        var crcIn = new byte[t.Length + data.Length];
        t.CopyTo(crcIn, 0); data.CopyTo(crcIn, t.Length);
        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32.Compute(crcIn));
        s.Write(crc);
    }

    static byte Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return (byte)(pa <= pb && pa <= pc ? a : pb <= pc ? b : c);
    }
}
