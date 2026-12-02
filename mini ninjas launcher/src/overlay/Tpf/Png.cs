using System.IO.Compression;

namespace MiniNinjas.Overlay.Tpf;

/// <summary>
/// A PNG decoder, because every .tpf replacement seen so far is a PNG.
/// </summary>
/// <remarks>
/// Written out rather than taken from a library: the overlay is a NativeAOT DLL inside the game,
/// where <c>System.Drawing</c> is not available and pulling in an imaging stack to read one file
/// format is far more weight than the format costs.
/// <para>
/// ⚠ THE IDAT PAYLOAD IS ZLIB, NOT RAW DEFLATE. <see cref="DeflateStream"/> expects raw deflate, so
/// the two-byte zlib header must be skipped or it fails immediately. The Adler-32 trailer is simply
/// not checked.
/// </para>
/// <para>
/// ⚠ IDAT CAN BE SPLIT ACROSS ANY NUMBER OF CHUNKS, and the split may fall mid-deflate-block, so
/// they are concatenated before being inflated rather than decoded one at a time.
/// </para>
/// <para>
/// Interlaced PNGs are refused rather than decoded wrongly - Adam7 is a different traversal
/// entirely and a half-correct implementation would produce quietly scrambled textures.
/// </para>
/// </remarks>
internal static class Png
{
    /// <summary>Decode to tightly packed BGRA (the order D3D's A8R8G8B8 wants), or null.</summary>
    public static byte[]? Decode(byte[] d, out int width, out int height)
    {
        width = height = 0;
        try
        {
            if (d.Length < 8 || d[0] != 0x89 || d[1] != 'P' || d[2] != 'N' || d[3] != 'G') return null;

            int w = 0, h = 0, bits = 8, colour = 6, interlace = 0;
            var idat = new MemoryStream();
            byte[]? plte = null, trns = null;

            int at = 8;
            while (at + 8 <= d.Length)
            {
                int len = Be32(d, at);
                if (len < 0 || at + 12 + len > d.Length) break;
                var type = System.Text.Encoding.ASCII.GetString(d, at + 4, 4);
                int body = at + 8;

                switch (type)
                {
                    case "IHDR":
                        w = Be32(d, body);
                        h = Be32(d, body + 4);
                        bits = d[body + 8];
                        colour = d[body + 9];
                        interlace = d[body + 12];
                        break;
                    case "PLTE":
                        plte = new byte[len];
                        Array.Copy(d, body, plte, 0, len);
                        break;
                    case "tRNS":
                        trns = new byte[len];
                        Array.Copy(d, body, trns, 0, len);
                        break;
                    case "IDAT":
                        idat.Write(d, body, len);
                        break;
                }
                if (type == "IEND") break;
                at += 12 + len;
            }

            if (w <= 0 || h <= 0 || w > 8192 || h > 8192) return null;
            if (interlace != 0) { Win32.Log("png: interlaced images are not supported"); return null; }
            if (bits != 8 && bits != 16)
            { Win32.Log($"png: {bits}-bit images are not supported"); return null; }

            int channels = colour switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
            if (channels == 0) { Win32.Log($"png: colour type {colour} is not supported"); return null; }

            var raw = Inflate(idat.ToArray());
            int sample = bits / 8;
            int bpp = channels * sample;                 // bytes per pixel in the filtered data
            int stride = w * bpp;
            if (raw.Length < (stride + 1) * h) { Win32.Log("png: truncated image data"); return null; }

            Unfilter(raw, w, h, bpp, stride);

            var outv = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                int src = y * (stride + 1) + 1;
                int dst = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    int s = src + x * bpp;
                    byte r, g, b, a = 255;
                    switch (colour)
                    {
                        case 0: r = g = b = raw[s]; break;
                        case 2: r = raw[s]; g = raw[s + sample]; b = raw[s + 2 * sample]; break;
                        case 3:
                            int ix = raw[s];
                            if (plte is null || ix * 3 + 2 >= plte.Length) { r = g = b = 0; break; }
                            r = plte[ix * 3]; g = plte[ix * 3 + 1]; b = plte[ix * 3 + 2];
                            if (trns is not null && ix < trns.Length) a = trns[ix];
                            break;
                        case 4: r = g = b = raw[s]; a = raw[s + sample]; break;
                        default:
                            r = raw[s]; g = raw[s + sample]; b = raw[s + 2 * sample];
                            a = raw[s + 3 * sample];
                            break;
                    }
                    int o = dst + x * 4;
                    outv[o] = b; outv[o + 1] = g; outv[o + 2] = r; outv[o + 3] = a;   // BGRA
                }
            }

            width = w; height = h;
            return outv;
        }
        catch (Exception e) { Win32.Log("png: " + e.Message); return null; }
    }

    /// <summary>
    /// Undo the per-row filters, in place.
    /// </summary>
    /// <remarks>
    /// Each row carries a filter byte and is predicted from the row above and the pixel to the
    /// left, so this must run top to bottom with the row above already reconstructed.
    /// </remarks>
    static void Unfilter(byte[] raw, int w, int h, int bpp, int stride)
    {
        for (int y = 0; y < h; y++)
        {
            int row = y * (stride + 1);
            int f = raw[row];
            int cur = row + 1;
            int up = cur - (stride + 1);
            for (int i = 0; i < stride; i++)
            {
                int a = i >= bpp ? raw[cur + i - bpp] : 0;              // left
                int b = y > 0 ? raw[up + i] : 0;                        // above
                int c = y > 0 && i >= bpp ? raw[up + i - bpp] : 0;      // above-left
                int x = raw[cur + i];
                raw[cur + i] = f switch
                {
                    0 => (byte)x,
                    1 => (byte)(x + a),
                    2 => (byte)(x + b),
                    3 => (byte)(x + ((a + b) >> 1)),
                    4 => (byte)(x + Paeth(a, b, c)),
                    _ => (byte)x,
                };
            }
        }
    }

    static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    static byte[] Inflate(byte[] zlib)
    {
        // ⚠ SKIP THE TWO-BYTE ZLIB HEADER - DeflateStream wants raw deflate and will throw on it.
        using var src = new MemoryStream(zlib, 2, Math.Max(0, zlib.Length - 2));
        using var inf = new DeflateStream(src, CompressionMode.Decompress);
        using var dst = new MemoryStream();
        inf.CopyTo(dst);
        return dst.ToArray();
    }

    static int Be32(byte[] d, int at) =>
        (d[at] << 24) | (d[at + 1] << 16) | (d[at + 2] << 8) | d[at + 3];
}
