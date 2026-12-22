using System.Text;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// One texture of a level's .TEX as straight RGBA (asset_library._texture_png +
/// extract_game_assets._decode_entry): found by its TXID at the entry magic + 8, mip 0 after the
/// name, dimensions stored TRANSPOSED. DXT1 / DXT3 / DXT5, ABGR (bytes already R,G,B,A) and A4R4G4B4.
/// </summary>
static class TexDecode
{
    static readonly (string Magic, string Fc)[] Magics =
        [("1TXD1TXD", "DXT1"), ("3TXD3TXD", "DXT3"), ("5TXD5TXD", "DXT5"), ("ABGRABGR", "ABGR"), ("4A614A61", "A4R4G4B4")];

    public static (byte[] Rgba, int W, int H)? Decode(byte[] tex, int txid, bool? punch = null)
    {
        foreach (var (magic, fc) in Magics)
        {
            var mag = Encoding.ASCII.GetBytes(magic);
            int pos = 0;
            while (true)
            {
                int i = tex.AsSpan(pos).IndexOf(mag);
                if (i < 0) break;
                i += pos; pos = i + 8;
                try
                {
                    if (LE32.U(tex, i + 8) != (uint)txid) continue;
                    uint wh = LE32.U(tex, i + 12);
                    int sw = (int)(wh & 0xffff), sh = (int)(wh >> 16);
                    int nu = Array.IndexOf(tex, (byte)0, i + 32);
                    if (nu < 0) continue;
                    int ls0 = (int)LE32.U(tex, nu + 1);
                    if (nu + 5 + ls0 > tex.Length) continue;
                    var px = tex.AsSpan(nu + 5, ls0).ToArray();
                    int w = sh, h = sw;                                   // transposed
                    return (Unpack(px, w, h, fc, punch), w, h);
                }
                catch { continue; }
            }
        }
        return null;
    }

    /// <summary>One texture of a .TEX: where its pixels are, how big it is, what the game calls it.</summary>
    public sealed record Entry(int Txid, string Format, int W, int H, string Name, int At, int Length);

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], Dictionary<int, Entry>> Indexes = [];

    /// <summary>Every texture of a .TEX by its number, found once per file (<see cref="Decode"/> walks the whole file per picture).</summary>
    public static Dictionary<int, Entry> Index(byte[] tex) => Indexes.GetValue(tex, static t =>
    {
        var d = new Dictionary<int, Entry>();
        foreach (var (magic, fc) in Magics)                                   // the same order as Decode: the first that fits wins
        {
            var mag = Encoding.ASCII.GetBytes(magic);
            for (int pos = 0; ;)
            {
                int i = t.AsSpan(pos).IndexOf(mag);
                if (i < 0) break;
                i += pos; pos = i + 8;
                if (i + 33 > t.Length) continue;
                uint wh = LE32.U(t, i + 12);
                int sw = (int)(wh & 0xffff), sh = (int)(wh >> 16), nu = Array.IndexOf(t, (byte)0, i + 32);
                if (nu < 0 || nu - i > 300 || nu + 5 > t.Length || sw is 0 or > 8192 || sh is 0 or > 8192) continue;
                int len = (int)LE32.U(t, nu + 1);
                if (len < 0 || (long)nu + 5 + len > t.Length) continue;
                int txid = (int)LE32.U(t, i + 8);
                d.TryAdd(txid, new Entry(txid, fc, sh, sw, Encoding.Latin1.GetString(t, i + 32, nu - i - 32), nu + 5, len));   // stored transposed
            }
        }
        return d;
    });

    /// <summary>An indexed texture's pixels (RGBA).</summary>
    public static byte[] Pixels(byte[] tex, Entry e, bool? punch = null) => Unpack(tex.AsSpan(e.At, e.Length).ToArray(), e.W, e.H, e.Format, punch);

    /// <summary><paramref name="punch"/>: null asks the 10% heuristic; a caller that KNOWS (the material is transparent) says so -- the tent canvas is 5.4% punch-through and decoded opaque (black) by the heuristic.</summary>
    static byte[] Unpack(byte[] px, int w, int h, string fc, bool? punch = null) => fc switch
    {
        "DXT1" => Dxt(px, w, h, 1, punch ?? PunchFraction(px, w, h) >= 0.10),
        "DXT3" => Dxt(px, w, h, 3, false),
        "DXT5" => Dxt(px, w, h, 5, false),
        "ABGR" => px.AsSpan(0, Math.Min(px.Length, w * h * 4)).ToArray() is var a && a.Length == w * h * 4 ? a : Pad(a, w * h * 4),
        "A4R4G4B4" => Argb4(px, w, h),
        _ => new byte[w * h * 4],
    };

    static byte[] Pad(byte[] a, int n) { var o = new byte[n]; a.CopyTo(o, 0); return o; }

    static byte[] Argb4(byte[] d, int w, int h)
    {
        var o = new byte[w * h * 4];
        for (int i = 0; i < w * h && i * 2 + 1 < d.Length; i++)
        {
            int v = d[i * 2] | (d[i * 2 + 1] << 8);
            o[i * 4] = (byte)(((v >> 8) & 0xF) * 17); o[i * 4 + 1] = (byte)(((v >> 4) & 0xF) * 17);
            o[i * 4 + 2] = (byte)((v & 0xF) * 17); o[i * 4 + 3] = (byte)(((v >> 12) & 0xF) * 17);
        }
        return o;
    }

    /// <summary>_dxt1_punch_fraction: how much of a DXT1 texture its 3-colour mode would make see-through.</summary>
    static double PunchFraction(byte[] d, int w, int h)
    {
        int n = Math.Min(d.Length / 8, Math.Max(1, (w + 3) / 4) * Math.Max(1, (h + 3) / 4));
        if (n <= 0) return 0;
        long hits = 0;
        for (int i = 0; i < n; i++)
        {
            uint cc = LE32.U(d, i * 8), b = LE32.U(d, i * 8 + 4);
            if ((cc & 0xFFFF) <= (cc >> 16)) hits += System.Numerics.BitOperations.PopCount(b & (b >> 1) & 0x55555555u);
        }
        return hits / (double)(n * 16);
    }

    static (byte R, byte G, byte B) C565(int c) => ((byte)(((c >> 11) & 31) * 255 / 31), (byte)(((c >> 5) & 63) * 255 / 63), (byte)((c & 31) * 255 / 31));

    static byte[] Dxt(byte[] d, int w, int h, int kind, bool punch)
    {
        var o = new byte[w * h * 4];
        int bs = kind == 1 ? 8 : 16, bw = (w + 3) / 4, bh = (h + 3) / 4;
        var pal = new (byte R, byte G, byte B, byte A)[4];
        var alpha = new byte[16];
        for (int by = 0; by < bh; by++)
            for (int bx = 0; bx < bw; bx++)
            {
                int b = (by * bw + bx) * bs;
                if (b + bs > d.Length) return o;
                int cb = kind == 1 ? b : b + 8;
                int c0 = d[cb] | (d[cb + 1] << 8), c1 = d[cb + 2] | (d[cb + 3] << 8);
                var (r0, g0, b0) = C565(c0); var (r1, g1, b1) = C565(c1);
                pal[0] = (r0, g0, b0, 255); pal[1] = (r1, g1, b1, 255);
                if (kind != 1 || c0 > c1)
                {
                    pal[2] = ((byte)((2 * r0 + r1) / 3), (byte)((2 * g0 + g1) / 3), (byte)((2 * b0 + b1) / 3), 255);
                    pal[3] = ((byte)((r0 + 2 * r1) / 3), (byte)((g0 + 2 * g1) / 3), (byte)((b0 + 2 * b1) / 3), 255);
                }
                else
                {
                    pal[2] = ((byte)((r0 + r1) / 2), (byte)((g0 + g1) / 2), (byte)((b0 + b1) / 2), 255);
                    pal[3] = (0, 0, 0, (byte)(punch ? 0 : 255));
                }
                uint bits = LE32.U(d, cb + 4);
                if (kind == 3)
                {
                    ulong ab = BitConverter.ToUInt64(d, b);
                    for (int k = 0; k < 16; k++) alpha[k] = (byte)(((ab >> (4 * k)) & 0xF) * 17);
                }
                else if (kind == 5)
                {
                    int a0 = d[b], a1 = d[b + 1];
                    ulong ab = 0; for (int k = 0; k < 6; k++) ab |= (ulong)d[b + 2 + k] << (8 * k);
                    for (int k = 0; k < 16; k++)
                    {
                        int code = (int)((ab >> (3 * k)) & 7);
                        alpha[k] = (byte)(code == 0 ? a0 : code == 1 ? a1
                            : a0 > a1 ? ((8 - code) * a0 + (code - 1) * a1) / 7
                            : code == 6 ? 0 : code == 7 ? 255 : ((6 - code) * a0 + (code - 1) * a1) / 5);
                    }
                }
                for (int py = 0; py < 4; py++)
                    for (int px = 0; px < 4; px++)
                    {
                        int x = bx * 4 + px, y = by * 4 + py;
                        if (x >= w || y >= h) continue;
                        int k = py * 4 + px;
                        var c = pal[(bits >> (2 * k)) & 3];
                        int q = (y * w + x) * 4;
                        o[q] = c.R; o[q + 1] = c.G; o[q + 2] = c.B;
                        o[q + 3] = kind == 1 ? c.A : alpha[k];
                    }
            }
        return o;
    }
}
