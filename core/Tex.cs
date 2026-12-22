using System.Buffers.Binary;

namespace MiniNinjas.Mods;

/// <summary>One texture inside a level's TEX blob, as the `1TXD1TXD` records describe it.</summary>
public sealed record TexEntry(string Name, int Width, int Height, string Format,
                              int PixelStart, int PixelBytes, int BytesPerBlock);

/// <summary>
/// The TEX container and the DXT1 encoder, ported from the Python baker
/// (<c>entries_raw</c> / <c>encode_dxt1</c> / <c>patch_tex_bytes</c>).
/// </summary>
public static class Tex
{
    static readonly byte[] Magic = "1TXD1TXD"u8.ToArray();

    /// <summary>
    /// Every texture record in the blob, found by scanning for the magic rather than following a
    /// table of contents — which is how the Python side does it and why it tolerates the odd
    /// layouts in these files.
    /// </summary>
    public static List<TexEntry> Parse(ReadOnlySpan<byte> data)
    {
        var outp = new List<TexEntry>();
        int pos = 0;
        while (true)
        {
            int i = IndexOf(data, Magic, pos);
            if (i < 0) break;
            pos = i + 8;
            if (i < 4) continue;

            int esz = BinaryPrimitives.ReadInt32LittleEndian(data[(i - 4)..]);
            if (i + 20 > data.Length) continue;
            uint wh = BinaryPrimitives.ReadUInt32LittleEndian(data[(i + 12)..]);
            uint m  = BinaryPrimitives.ReadUInt32LittleEndian(data[(i + 16)..]);
            int w = (int)(wh & 0xffff), h = (int)(wh >> 16);
            // a record is only believed if the dimensions are sane powers of two: the scan will
            // otherwise latch onto the magic appearing inside pixel data
            if (!(w > 0 && h > 0 && (w & (w - 1)) == 0 && (h & (h - 1)) == 0 && w <= 4096 && h <= 4096))
                continue;

            int nameStart = i + 32;
            if (nameStart >= data.Length) continue;
            int nul = IndexOf(data, [0], nameStart);
            if (nul < 0) continue;
            string nm = System.Text.Encoding.Latin1.GetString(data[nameStart..nul]);

            int ps = nul + 1;
            int pb = esz - (ps - (i - 4));
            if (pb <= 0) continue;
            int avail = pb - 4;

            int Chain(int bpb, int levels)
            {
                int t = 0, ww = w, hh = h;
                for (int k = 0; k < levels; k++)
                {
                    t += Math.Max(1, (ww + 3) / 4) * Math.Max(1, (hh + 3) / 4) * bpb;
                    ww = Math.Max(1, ww / 2); hh = Math.Max(1, hh / 2);
                }
                return t;
            }
            int levels = (int)Math.Max(1, m);
            // the format is deduced from how much pixel data there is: a DXT5 block is 16 bytes
            // against DXT1's 8, so the two mip chains are far enough apart to tell apart
            int c1 = Chain(8, levels), c5 = Chain(16, levels);
            string fc; int bpb;
            if (Math.Abs(avail - c1) <= 64) { bpb = 8; fc = "DXT1"; }
            else if (Math.Abs(avail - c5) <= 64) { bpb = 16; fc = "DXT5"; }
            else continue;

            outp.Add(new TexEntry(nm, w, h, fc, ps, pb, bpb));
        }
        return outp;
    }

    static int IndexOf(ReadOnlySpan<byte> hay, ReadOnlySpan<byte> needle, int from)
    {
        if (from >= hay.Length) return -1;
        int i = hay[from..].IndexOf(needle);
        return i < 0 ? -1 : i + from;
    }

    /// <summary>DXT1: two 565 endpoints and 2 bits per pixel. Ported line for line.</summary>
    /// <param name="clear">
    /// Texels with alpha under 128 are see-through: their block is written the other way DXT1 has (the first colour not above
    /// the second: three colours, and the fourth is "clear"), the way the game's own hat sign is. Only for a thing the game
    /// draws see-through (<see cref="ModCompiler.CutOutSlots"/>); every other picture stays as solid as it always was.
    /// </param>
    public static byte[] EncodeDxt1(Rgba img, bool clear = false)
    {
        int w = img.Width, h = img.Height;
        var outp = new byte[Math.Max(1, (w + 3) / 4) * Math.Max(1, (h + 3) / 4) * 8];
        int o = 0;
        Span<int> r = stackalloc int[16], g = stackalloc int[16], b = stackalloc int[16];
        Span<bool> see = stackalloc bool[16];

        for (int by = 0; by < h; by += 4)
            for (int bx = 0; bx < w; bx += 4)
            {
                int loI = 0, hiI = 0;
                double loL = double.MaxValue, hiL = double.MinValue;
                bool anySee = false;
                for (int j = 0; j < 4; j++)
                    for (int i = 0; i < 4; i++)
                    {
                        int k = j * 4 + i;
                        var (pr, pg, pb_, pa) = img.Get(Math.Min(bx + i, w - 1), Math.Min(by + j, h - 1));
                        r[k] = pr; g[k] = pg; b[k] = pb_;
                        see[k] = clear && pa < 128;
                        if (see[k]) { anySee = true; continue; }
                        double lum = 0.299 * pr + 0.587 * pg + 0.114 * pb_;
                        if (lum < loL) { loL = lum; loI = k; }
                        if (lum > hiL) { hiL = lum; hiI = k; }
                    }
                if (anySee) { ClearBlock(outp.AsSpan(o, 8), r, g, b, see, loL <= hiL ? loI : -1, hiI); o += 8; continue; }

                int c0 = C565(r[hiI], g[hiI], b[hiI]), c1 = C565(r[loI], g[loI], b[loI]);
                if (c0 == c1)
                {
                    // a flat block: the Python side writes c1=1 when c0 is 0 so the pair stays
                    // ordered c0 > c1 and the decoder does not switch to the 3-colour+alpha mode
                    BinaryPrimitives.WriteUInt16LittleEndian(outp.AsSpan(o), (ushort)c0);
                    BinaryPrimitives.WriteUInt16LittleEndian(outp.AsSpan(o + 2), (ushort)(c0 != 0 ? c1 : 1));
                    BinaryPrimitives.WriteUInt32LittleEndian(outp.AsSpan(o + 4), 0);
                    o += 8;
                    continue;
                }

                int hR = r[hiI], hG = g[hiI], hB = b[hiI], lR = r[loI], lG = g[loI], lB = b[loI];
                if (c0 < c1)
                {
                    (c0, c1) = (c1, c0);
                    (hR, lR) = (lR, hR); (hG, lG) = (lG, hG); (hB, lB) = (lB, hB);
                }

                Span<int> pr2 = [hR, lR, (2 * hR + lR) / 3, (hR + 2 * lR) / 3];
                Span<int> pg2 = [hG, lG, (2 * hG + lG) / 3, (hG + 2 * lG) / 3];
                Span<int> pb2 = [hB, lB, (2 * hB + lB) / 3, (hB + 2 * lB) / 3];

                uint bits = 0;
                for (int k = 0; k < 16; k++)
                {
                    int best = 0, bestD = int.MaxValue;
                    for (int p = 0; p < 4; p++)
                    {
                        int dr = r[k] - pr2[p], dg = g[k] - pg2[p], db = b[k] - pb2[p];
                        int d = dr * dr + dg * dg + db * db;
                        if (d < bestD) { bestD = d; best = p; }
                    }
                    bits |= (uint)best << (2 * k);
                }
                BinaryPrimitives.WriteUInt16LittleEndian(outp.AsSpan(o), (ushort)c0);
                BinaryPrimitives.WriteUInt16LittleEndian(outp.AsSpan(o + 2), (ushort)c1);
                BinaryPrimitives.WriteUInt32LittleEndian(outp.AsSpan(o + 4), bits);
                o += 8;
            }
        return outp;
    }

    static int C565(int r, int g, int b) => ((r >> 3) << 11) | ((g >> 2) << 5) | (b >> 3);

    /// <summary>
    /// A block with see-through texels: colour 0 not above colour 1, so index 2 is halfway between them and index 3 is clear.
    /// <paramref name="lo"/> -1: nothing in it is solid.
    /// </summary>
    static void ClearBlock(Span<byte> outp, Span<int> r, Span<int> g, Span<int> b, Span<bool> see, int lo, int hi)
    {
        if (lo < 0)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(outp, 0);
            BinaryPrimitives.WriteUInt16LittleEndian(outp[2..], 0);
            BinaryPrimitives.WriteUInt32LittleEndian(outp[4..], 0xFFFFFFFF);
            return;
        }
        int c0 = C565(r[lo], g[lo], b[lo]), c1 = C565(r[hi], g[hi], b[hi]);
        int aR = r[lo], aG = g[lo], aB = b[lo], bR = r[hi], bG = g[hi], bB = b[hi];
        if (c0 > c1) { (c0, c1) = (c1, c0); (aR, bR) = (bR, aR); (aG, bG) = (bG, aG); (aB, bB) = (bB, aB); }
        Span<int> pr = [aR, bR, (aR + bR) / 2], pg = [aG, bG, (aG + bG) / 2], pb = [aB, bB, (aB + bB) / 2];
        uint bits = 0;
        for (int k = 0; k < 16; k++)
        {
            int best = 3;
            if (!see[k])
            {
                int bestD = int.MaxValue;
                for (int p = 0; p < 3; p++)
                {
                    int dr = r[k] - pr[p], dg = g[k] - pg[p], db = b[k] - pb[p];
                    int d = dr * dr + dg * dg + db * db;
                    if (d < bestD) { bestD = d; best = p; }
                }
            }
            bits |= (uint)best << (2 * k);
        }
        BinaryPrimitives.WriteUInt16LittleEndian(outp, (ushort)c0);
        BinaryPrimitives.WriteUInt16LittleEndian(outp[2..], (ushort)c1);
        BinaryPrimitives.WriteUInt32LittleEndian(outp[4..], bits);
    }

    /// <summary>
    /// Replace every mip of the first DXT1 entry whose name contains <paramref name="nameSub"/>.
    /// </summary>
    /// <remarks>
    /// ⚠ ONLY THE FIRST MATCH, and that is not an optimisation. Several different images share one
    /// texture name: for Hiro, entry 0 is the diffuse colour map and entry 1 is the SPECULAR MASK
    /// (mostly black). Writing the colour image over both turned the mask full-bright and made
    /// characters look wet and liquid under specular light. The Python baker learned this the hard
    /// way; the same rule is kept here, and the entries left alone are reported rather than
    /// silently skipped.
    /// </remarks>
    public static (byte[] data, int mips, List<string> skipped) PatchDxt1(
        byte[] tex, string nameSub, Rgba img, Func<int, int, byte[]>? mipCache = null)
    {
        var (edits, mips, skipped) = PlanDxt1(tex, nameSub, img, mipCache);
        var data = (byte[])tex.Clone();
        foreach (var e in edits) e.Data.CopyTo(data, e.Offset);
        return (data, mips, skipped);
    }

    /// <summary>
    /// The same work, returned as the byte runs to write rather than a patched copy.
    /// <para>
    /// ⚠ This is what makes the compile cache small. A reskin rewrites a few hundred KB of mip data
    /// inside a 78 MB blob, so keeping the edits costs a rounding error where keeping the result
    /// cost 1.8 GB for a single mod. Every edit is the exact size the file already reserves, so
    /// offsets never move — which also means several slots can be planned against the same
    /// pristine bytes and the results simply concatenated.
    /// </para>
    /// </summary>
    /// <param name="nth">Which of the pictures of that name: 0 = the colours, 1 (if there is one) = where it shines.</param>
    public static (List<Edit> edits, int mips, List<string> skipped) PlanDxt1(
        byte[] tex, string nameSub, Rgba img, Func<int, int, byte[]>? mipCache = null, int nth = 0)
    {
        var all = Parse(tex);
        var match = all.Where(e => e.Name.Contains(nameSub, StringComparison.Ordinal)
                                && e.Format == "DXT1").ToList();
        if (match.Count == 0)
            throw new KeyNotFoundException($"no DXT1 TEX entry matching \"{nameSub}\"");

        var edits = new List<Edit>();
        if (nth >= match.Count) return (edits, 0, []);
        var e0 = match[nth];
        // ⚠ the stored mip layout is TRANSPOSED against the header dimensions
        int w = e0.Height, h = e0.Width;
        int p = e0.PixelStart, mips = 0;

        while (p + 4 <= tex.Length)
        {
            int sz = BinaryPrimitives.ReadInt32LittleEndian(tex.AsSpan(p));
            int expect = Math.Max(1, w / 4) * Math.Max(1, h / 4) * 8;
            if (sz != expect || sz < 8) break;
            var enc = mipCache is not null ? mipCache(w, h) : EncodeDxt1(img.Resize(w, h));
            if (enc.Length != sz) throw new InvalidDataException(
                $"encoded {enc.Length} bytes for a {w}x{h} mip the file reserves {sz} for");
            edits.Add(new Edit(p + 4, enc));
            p += 4 + sz; mips++;
            if (w == 1 && h == 1) break;
            w = Math.Max(1, w / 2); h = Math.Max(1, h / 2);
        }
        return (edits, mips, match.Where(e => e != e0).Select(e => $"{e.Name} @0x{e.PixelStart:x}").ToList());
    }

    /// <summary>
    /// The byte runs that paint a picture over one <paramref name="entry"/> of a .TEX, counted from the entry's start.
    /// </summary>
    /// <remarks>The hammer's other half is the one picture a ninja carries that is kept as plain R,G,B,A (its A is where it shines, and stays).</remarks>
    public static List<Edit> PlanEntry(byte[] entry, Rgba img, Func<int, int, byte[]>? dxt = null)
    {
        var edits = new List<Edit>();
        var magic = entry.AsSpan(4, 8);
        bool dxt1 = magic.SequenceEqual(Magic), plain = magic.SequenceEqual("ABGRABGR"u8);
        if (!dxt1 && !plain) return edits;
        // the sizes are kept the other way round
        int w = BinaryPrimitives.ReadUInt16LittleEndian(entry.AsSpan(18)), h = BinaryPrimitives.ReadUInt16LittleEndian(entry.AsSpan(16));
        int nul = Array.IndexOf(entry, (byte)0, 36);
        if (nul < 0 || w == 0 || h == 0) return edits;
        for (int p = nul + 1; p + 4 <= entry.Length; )
        {
            int sz = BinaryPrimitives.ReadInt32LittleEndian(entry.AsSpan(p));
            if (sz != (dxt1 ? Math.Max(1, w / 4) * Math.Max(1, h / 4) * 8 : w * h * 4) || p + 4 + sz > entry.Length) break;
            byte[] enc;
            if (dxt1) enc = dxt?.Invoke(w, h) ?? EncodeDxt1(img.Resize(w, h));
            else
            {
                enc = (byte[])img.Resize(w, h).Pixels.Clone();
                for (int i = 3; i < sz; i += 4) enc[i] = entry[p + 4 + i];
            }
            if (enc.Length != sz) throw new InvalidDataException($"encoded {enc.Length} bytes for a {w}x{h} mip the file reserves {sz} for");
            edits.Add(new Edit(p + 4, enc));
            p += 4 + sz;
            if (w == 1 && h == 1) break;
            w = Math.Max(1, w / 2); h = Math.Max(1, h / 2);
        }
        return edits;
    }
}
