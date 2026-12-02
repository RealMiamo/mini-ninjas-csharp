namespace MiniNinjas.Overlay.Tpf;

/// <summary>
/// Turning a decoded replacement image into the exact bytes a live texture wants.
/// </summary>
/// <remarks>
/// A replacement is authored at whatever size the artist chose, but it has to be written into a
/// texture that already exists at its own size and format - so it is resized to the live
/// dimensions and encoded to the live format, per match, rather than guessed at up front.
/// <para>
/// Input everywhere here is tightly packed BGRA, which is what <see cref="Png"/> produces and the
/// byte order D3D's A8R8G8B8 expects.
/// </para>
/// </remarks>
internal static class Encode
{
    // D3DFORMAT values worth supporting. Small UI art is never DXT-compressed by the game, so the
    // uncompressed path is not optional.
    public const int DXT1 = 0x31545844, DXT3 = 0x33545844, DXT5 = 0x35545844;
    public const int A8R8G8B8 = 21, X8R8G8B8 = 22, R5G6B5 = 23, A1R5G5B5 = 25;
    public const int A4R4G4B4 = 26, A8 = 28, L8 = 50, A8L8 = 51;

    public static bool IsRaw(int fmt) =>
        fmt is A8R8G8B8 or X8R8G8B8 or R5G6B5 or A1R5G5B5 or A4R4G4B4 or A8 or L8 or A8L8;

    /// <summary>
    /// Bilinear resample. Good enough, and deliberately simple.
    /// </summary>
    /// <remarks>
    /// The Python pipeline used Lanczos. The visible difference after a DXT1 round-trip at the same
    /// dimensions is nil, and this runs inside the game's own render thread on the first frame a
    /// texture appears - where predictable cost matters more than the last fraction of sharpness.
    /// </remarks>
    public static byte[] Resize(byte[] src, int sw, int sh, int dw, int dh)
    {
        if (sw == dw && sh == dh) return src;
        var dst = new byte[dw * dh * 4];
        for (int y = 0; y < dh; y++)
        {
            float fy = sh <= 1 ? 0 : (y + 0.5f) * sh / dh - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(fy), 0, sh - 1);
            int y1 = Math.Clamp(y0 + 1, 0, sh - 1);
            float wy = Math.Clamp(fy - y0, 0, 1);
            for (int x = 0; x < dw; x++)
            {
                float fx = sw <= 1 ? 0 : (x + 0.5f) * sw / dw - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(fx), 0, sw - 1);
                int x1 = Math.Clamp(x0 + 1, 0, sw - 1);
                float wx = Math.Clamp(fx - x0, 0, 1);

                int o = (y * dw + x) * 4;
                for (int c = 0; c < 4; c++)
                {
                    float a = src[(y0 * sw + x0) * 4 + c] * (1 - wx) + src[(y0 * sw + x1) * 4 + c] * wx;
                    float b = src[(y1 * sw + x0) * 4 + c] * (1 - wx) + src[(y1 * sw + x1) * 4 + c] * wx;
                    dst[o + c] = (byte)Math.Clamp(a * (1 - wy) + b * wy + 0.5f, 0, 255);
                }
            }
        }
        return dst;
    }

    static ushort To565(int r, int g, int b) =>
        (ushort)(((r >> 3) << 11) | ((g >> 2) << 5) | (b >> 3));

    /// <summary>
    /// DXT1-compress, block by block, the same way the proven Python encoder does.
    /// </summary>
    /// <remarks>
    /// Endpoints are the darkest and brightest pixels in the block by luminance, then each pixel
    /// takes whichever of the four palette entries is nearest in squared RGB distance.
    /// <para>
    /// ⚠ COLOR0 MUST EXCEED COLOR1 FOR THE OPAQUE FOUR-COLOUR MODE. If color0 &lt;= color1 the
    /// block is interpreted as the three-colour-plus-transparent mode instead, and the texture comes
    /// out with holes in it. When both endpoints land on the same value the indices are all zero, so
    /// the pair only has to be unequal in a way that keeps the mode - hence the 1 when color0 is 0.
    /// </para>
    /// </remarks>
    public static byte[] Dxt1(byte[] bgra, int w, int h)
    {
        int bw = Math.Max(1, (w + 3) / 4), bh = Math.Max(1, (h + 3) / 4);
        var outv = new byte[bw * bh * 8];
        int at = 0;

        Span<int> rr = stackalloc int[16], gg = stackalloc int[16], bb = stackalloc int[16];

        for (int by = 0; by < bh; by++)
        for (int bx = 0; bx < bw; bx++)
        {
            float loL = float.MaxValue, hiL = float.MinValue;
            int loI = 0, hiI = 0;
            for (int j = 0; j < 4; j++)
            for (int i = 0; i < 4; i++)
            {
                int sx = Math.Min(bx * 4 + i, w - 1), sy = Math.Min(by * 4 + j, h - 1);
                int o = (sy * w + sx) * 4;
                int k = j * 4 + i;
                bb[k] = bgra[o]; gg[k] = bgra[o + 1]; rr[k] = bgra[o + 2];
                float lum = 0.299f * rr[k] + 0.587f * gg[k] + 0.114f * bb[k];
                if (lum < loL) { loL = lum; loI = k; }
                if (lum > hiL) { hiL = lum; hiI = k; }
            }

            ushort c0 = To565(rr[hiI], gg[hiI], bb[hiI]);
            ushort c1 = To565(rr[loI], gg[loI], bb[loI]);

            if (c0 == c1)
            {
                outv[at++] = (byte)(c0 & 0xff); outv[at++] = (byte)(c0 >> 8);
                ushort other = c0 != 0 ? c1 : (ushort)1;
                outv[at++] = (byte)(other & 0xff); outv[at++] = (byte)(other >> 8);
                at += 4;                                   // all indices 0
                continue;
            }

            int hr = rr[hiI], hg = gg[hiI], hb = bb[hiI];
            int lr = rr[loI], lg = gg[loI], lb = bb[loI];
            if (c0 < c1)
            {
                (c0, c1) = (c1, c0);
                (hr, lr) = (lr, hr); (hg, lg) = (lg, hg); (hb, lb) = (lb, hb);
            }

            Span<int> pr = [hr, lr, (2 * hr + lr) / 3, (hr + 2 * lr) / 3];
            Span<int> pg = [hg, lg, (2 * hg + lg) / 3, (hg + 2 * lg) / 3];
            Span<int> pb = [hb, lb, (2 * hb + lb) / 3, (hb + 2 * lb) / 3];

            uint bits = 0;
            for (int k = 0; k < 16; k++)
            {
                int best = 0, bestD = int.MaxValue;
                for (int pi = 0; pi < 4; pi++)
                {
                    int dr = rr[k] - pr[pi], dg = gg[k] - pg[pi], db = bb[k] - pb[pi];
                    int d = dr * dr + dg * dg + db * db;
                    if (d < bestD) { bestD = d; best = pi; }
                }
                bits |= (uint)best << (2 * k);
            }

            outv[at++] = (byte)(c0 & 0xff); outv[at++] = (byte)(c0 >> 8);
            outv[at++] = (byte)(c1 & 0xff); outv[at++] = (byte)(c1 >> 8);
            outv[at++] = (byte)(bits & 0xff); outv[at++] = (byte)((bits >> 8) & 0xff);
            outv[at++] = (byte)((bits >> 16) & 0xff); outv[at++] = (byte)((bits >> 24) & 0xff);
        }
        return outv;
    }

    /// <summary>
    /// DXT5: a DXT1 colour block preceded by an interpolated alpha block.
    /// </summary>
    /// <remarks>
    /// Alpha endpoints are the block's own min and max, which is exact when a block is uniformly
    /// opaque - the common case - and reasonable otherwise.
    /// </remarks>
    public static byte[] Dxt5(byte[] bgra, int w, int h)
    {
        var colour = Dxt1(bgra, w, h);
        int bw = Math.Max(1, (w + 3) / 4), bh = Math.Max(1, (h + 3) / 4);
        var outv = new byte[bw * bh * 16];

        for (int by = 0; by < bh; by++)
        for (int bx = 0; bx < bw; bx++)
        {
            int blk = by * bw + bx;
            int at = blk * 16;

            Span<int> a = stackalloc int[16];
            int amin = 255, amax = 0;
            for (int j = 0; j < 4; j++)
            for (int i = 0; i < 4; i++)
            {
                int sx = Math.Min(bx * 4 + i, w - 1), sy = Math.Min(by * 4 + j, h - 1);
                int v = bgra[(sy * w + sx) * 4 + 3];
                a[j * 4 + i] = v;
                if (v < amin) amin = v;
                if (v > amax) amax = v;
            }

            outv[at] = (byte)amax;
            outv[at + 1] = (byte)amin;
            if (amax == amin)
            {
                for (int k = 0; k < 6; k++) outv[at + 2 + k] = 0;   // every pixel takes index 0
            }
            else
            {
                ulong bits = 0;
                for (int k = 0; k < 16; k++)
                {
                    // 8 interpolated steps; index 0 = amax, 1 = amin, 2..7 between them
                    int t = (int)MathF.Round((amax - a[k]) * 7f / (amax - amin));
                    int idx = t == 0 ? 0 : t == 7 ? 1 : t + 1;
                    bits |= (ulong)(uint)idx << (3 * k);
                }
                for (int k = 0; k < 6; k++) outv[at + 2 + k] = (byte)(bits >> (8 * k));
            }

            Array.Copy(colour, blk * 8, outv, at + 8, 8);
        }
        return outv;
    }

    /// <summary>
    /// Uncompressed pixels, in the exact format and row pitch the live lock reports.
    /// </summary>
    /// <remarks>
    /// ⚠ THE PITCH IS NOT width * bytesPerPixel. The driver reports its own stride and it may carry
    /// alignment padding, so rows are written at the reported pitch and the buffer is sized by it.
    /// </remarks>
    public static byte[]? Raw(byte[] bgra, int w, int h, int pitch, int fmt)
    {
        int bpp = fmt switch
        {
            A8R8G8B8 or X8R8G8B8 => 4,
            R5G6B5 or A1R5G5B5 or A4R4G4B4 or A8L8 => 2,
            A8 or L8 => 1,
            _ => 0,
        };
        if (bpp == 0 || pitch < w * bpp) return null;

        var outv = new byte[pitch * h];
        for (int y = 0; y < h; y++)
        {
            int row = y * pitch;
            for (int x = 0; x < w; x++)
            {
                int s = (y * w + x) * 4;
                int b = bgra[s], g = bgra[s + 1], r = bgra[s + 2], al = bgra[s + 3];
                int o = row + x * bpp;
                switch (fmt)
                {
                    case A8R8G8B8:
                        outv[o] = (byte)b; outv[o + 1] = (byte)g; outv[o + 2] = (byte)r; outv[o + 3] = (byte)al;
                        break;
                    case X8R8G8B8:
                        outv[o] = (byte)b; outv[o + 1] = (byte)g; outv[o + 2] = (byte)r; outv[o + 3] = 0xff;
                        break;
                    case R5G6B5:
                    {
                        ushort v = To565(r, g, b);
                        outv[o] = (byte)(v & 0xff); outv[o + 1] = (byte)(v >> 8);
                        break;
                    }
                    case A1R5G5B5:
                    {
                        ushort v = (ushort)(((al >= 128 ? 1 : 0) << 15) | ((r >> 3) << 10)
                                            | ((g >> 3) << 5) | (b >> 3));
                        outv[o] = (byte)(v & 0xff); outv[o + 1] = (byte)(v >> 8);
                        break;
                    }
                    case A4R4G4B4:
                    {
                        ushort v = (ushort)(((al >> 4) << 12) | ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4));
                        outv[o] = (byte)(v & 0xff); outv[o + 1] = (byte)(v >> 8);
                        break;
                    }
                    case A8: outv[o] = (byte)al; break;
                    case L8: outv[o] = (byte)((r * 299 + g * 587 + b * 114) / 1000); break;
                    case A8L8:
                        outv[o] = (byte)((r * 299 + g * 587 + b * 114) / 1000);
                        outv[o + 1] = (byte)al;
                        break;
                }
            }
        }
        return outv;
    }
}
