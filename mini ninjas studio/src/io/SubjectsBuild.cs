using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// The ninjas (subjects.json) built from the game itself -- a port of the Python studio's
/// generate_subjects.build, so this studio needs nothing the Python one made.
/// </summary>
/// <remarks>
/// The RECIPE (embedded, recipes/subjects_recipe.json, the Python studio's own file) says, per part,
/// which level PRM chunks it is, the affine that places it, its bones; the geometry and pictures
/// come out of the player's level archives. A part the game does not hold as plain chunks can be
/// stored in the recipe whole ("geom"): none is since the holster was found (chunk 1036). A cut-out part ("idx") is points picked from
/// chunks, at its "stride", through its "affine" when it has one.
/// <para>
/// ⚠ MATCHES PYTHON EXACTLY: same rounding (round-half-even on the exact double), the same
/// first-zip-wins search order, and DXT colours bit-replicated (r&lt;&lt;3|r&gt;&gt;2), not scaled
/// by 255/31 as <see cref="TexDecode"/> does -- verified part-for-part and pixel-for-pixel against
/// the Python build (scratchpad/subjects_diff.py).
/// </para>
/// </remarks>
public static class SubjectsBuild
{
    public const string FileName = "subjects.json";

    /// <summary>Goes up when the recipe or the way it is read changes, so that a file made before is made again (2: the rope on
    /// Hiro's back and the knot behind his head, which had two of their axes swapped; 3: his sword and its holster where the game
    /// puts them; 4: the rope and the head ribbon where the level file hangs them -- they are cloth, each in a group of its own with
    /// an offset, and not straight on the bone; 5: a picture with holes -- Suzume's hat sign, the flute -- has the colour of the
    /// nearest solid texel in its holes, not black).</summary>
    const int Made = 5;

    /// <summary>Is the file here, and made by this version?</summary>
    public static bool Current(string assetsDir)
    {
        try
        {
            using var s = File.OpenRead(Path.Combine(assetsDir, FileName));
            var head = new byte[32];
            return Encoding.ASCII.GetString(head, 0, s.ReadAtLeast(head, head.Length, false)).StartsWith($"{{\"made\":{Made},", StringComparison.Ordinal);
        }
        catch (IOException) { return false; }
    }

    internal static JsonObject Recipe()
    {
        using var s = typeof(SubjectsBuild).Assembly.GetManifestResourceStream("recipes/subjects_recipe.json")
                      ?? throw new FileNotFoundException("subjects_recipe.json is not built into this studio");
        return (JsonObject)JsonNode.Parse(s)!;
    }

    static bool Skipped(string zip)
    {
        var low = Path.GetFileName(zip).ToLowerInvariant();
        return low.Contains("loader") || low.Contains("noenemies") || low.Contains("_ne.");
    }

    /// <summary>Every C* level zip, in the order Python's glob walks them (NTFS name order).</summary>
    static List<string> LevelZips(string gameDir)
    {
        var root = Path.Combine(gameDir, "Scenes", "Locations");
        var outp = new List<string>();
        if (!Directory.Exists(root)) return outp;
        foreach (var d in Directory.GetDirectories(root, "C*").OrderBy(x => Path.GetFileName(x), StringComparer.OrdinalIgnoreCase))
            outp.AddRange(Directory.GetFiles(d, "*.zip").OrderBy(x => Path.GetFileName(x), StringComparer.OrdinalIgnoreCase));
        return outp;
    }

    /// <summary>
    /// ⚠ THE VANILLA ARCHIVE WHEN THERE IS ONE. A level a mod was installed into keeps the original
    /// beside it as <c>.zip.ORIG</c>; the recipe's chunk numbers are the original's, and a mod that
    /// adds chunks shifts them (the launcher's ModdedGame gave Hiro's bow pack a 7,434-vertex house).
    /// </summary>
    static string Vanilla(string zip) => File.Exists(zip + ".ORIG") ? zip + ".ORIG" : zip;

    static byte[]? FirstEntry(string zip, string ext)
    {
        using var z = ZipFile.OpenRead(Vanilla(zip));
        var e = z.Entries.FirstOrDefault(n => n.FullName.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
        if (e is null) return null;
        using var s = e.Open();
        var ms = new MemoryStream((int)e.Length);
        s.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>level_prm: the first non-loader zip of the level that has a PRM.</summary>
    static byte[]? LevelPrm(List<string> zips, string level)
    {
        foreach (var zp in zips)
        {
            if (!string.Equals(Path.GetFileName(Path.GetDirectoryName(zp)), level, StringComparison.OrdinalIgnoreCase) || Skipped(zp)) continue;
            if (FirstEntry(zp, ".PRM") is { } b) return b;
        }
        return null;
    }

    record Chunk(List<double[]> V, List<double[]> U, List<int[]> T, int Off, int N);

    static (uint O, uint Sz) Entry(byte[] prm, int toc, int i) => (LE32.U(prm, toc + i * 16), LE32.U(prm, toc + i * 16 + 4));

    /// <summary>read_chunk: verts + uvs at the stride, and the triangles of its paired index chunk.</summary>
    static Chunk? ReadChunk(byte[] prm, int vc, int stride)
    {
        int toc = (int)LE32.U(prm, 0), num = (int)LE32.U(prm, 4);
        if (vc < 0 || vc >= num) return null;
        var (o, sz) = Entry(prm, toc, vc);
        if (sz < stride) return null;
        int n = (int)(sz / stride), uoff = stride == 52 ? 36 : 20, off = (int)o;
        var V = new List<double[]>(n); var U = new List<double[]>(n);
        for (int i = 0; i < n; i++)
        {
            int p = off + i * stride;
            V.Add([LE32.F(prm, p), LE32.F(prm, p + 4), LE32.F(prm, p + 8)]);
            U.Add([LE32.F(prm, p + uoff), LE32.F(prm, p + uoff + 4)]);
        }
        int? ic = null;
        for (int i = Math.Max(0, vc - 12); i < Math.Min(num, vc + 13); i++)
        {
            var (oo, ss) = Entry(prm, toc, i);
            if (ss == 16 && LE32.U(prm, (int)oo + 4) == (uint)vc) { ic = (int)LE32.U(prm, (int)oo + 12); break; }
        }
        var T = new List<int[]>();
        if (ic is int c && c >= 0 && c < num)
        {
            int io = (int)Entry(prm, toc, c).O;
            int cnt = LE32.H(prm, io + 2);
            if ((long)io + 4 + cnt * 2 <= prm.Length)
                for (int i = 0; i < cnt - 2; i += 3)
                {
                    int a = LE32.H(prm, io + 4 + i * 2), b = LE32.H(prm, io + 6 + i * 2), d = LE32.H(prm, io + 8 + i * 2);
                    if (Math.Max(a, Math.Max(b, d)) < n) T.Add([a, b, d]);
                }
        }
        return new Chunk(V, U, T, off, n);
    }

    /// <summary>Python's round(x, d): half-to-even on the double's EXACT decimal value.</summary>
    static double R(double x, int d) => !double.IsFinite(x) ? x :
        (double)Math.Round(decimal.Parse(x.ToString("F25", System.Globalization.CultureInfo.InvariantCulture), System.Globalization.CultureInfo.InvariantCulture), d, MidpointRounding.ToEven);

    /// <summary>Numbers as JSON; a NaN/infinite value (742 of Hiro's weights) is null -- Python writes NaN, which JSON has not, and the readers treat null as broken.</summary>
    static JsonArray Arr(IEnumerable<double> xs) { var a = new JsonArray(); foreach (var x in xs) a.Add(double.IsFinite(x) ? JsonValue.Create(x) : null); return a; }

    /// <summary>Build subjects.json from the game into <paramref name="assetsDir"/>. Returns a one-line summary.</summary>
    public static string Build(string gameDir, string assetsDir, Action<string>? progress = null)
    {
        var rec = Recipe();
        var zips = LevelZips(gameDir);
        if (zips.Count == 0) throw new InvalidOperationException("no levels found under " + Path.Combine(gameDir, "Scenes", "Locations"));
        var prms = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
        byte[] Prm(string level)
        {
            if (!prms.TryGetValue(level, out var b)) { progress?.Invoke("reading " + level); prms[level] = b = LevelPrm(zips, level); }
            return b ?? throw new InvalidOperationException($"level {level} has no PRM in this game folder");
        }

        var parts = new JsonArray();
        int pi = 0;
        foreach (var prn in rec["parts"]!.AsArray())
        {
            var pr = prn!.AsObject();
            var part = (JsonObject)pr["meta"]!.DeepClone();
            if (pr["geom"] is JsonObject geom)
                foreach (var kv in geom) part[kv.Key] = kv.Value?.DeepClone();
            else
            {
                var prm = Prm(pr["level"]!.GetValue<string>());
                var chunks = pr["chunks"]!.AsArray().Select(c => c!.GetValue<int>()).ToList();
                if (pr["idx"] is JsonArray idxs)
                {
                    // a hand-split subset of these chunks (stride 52 unless it says, placed by its affine if it has one)
                    int stride = pr["stride"] is JsonNode sn ? sn.GetValue<int>() : 52;
                    var V = new List<double[]>(); var U = new List<double[]>(); var T = new List<int[]>();
                    foreach (var c in chunks)
                    {
                        var r = ReadChunk(prm, c, stride) ?? throw new InvalidOperationException($"part {pi}: chunk {c} unreadable");
                        int bse = V.Count; V.AddRange(r.V); U.AddRange(r.U);
                        T.AddRange(r.T.Select(t => new[] { t[0] + bse, t[1] + bse, t[2] + bse }));
                    }
                    var idx = idxs.Select(i => i!.GetValue<int>()).ToList();
                    if (idx.Any(i => i < 0 || i >= V.Count)) throw new InvalidOperationException($"part {pi}: the chunks hold {V.Count} points, fewer than the recipe picks");
                    var A = pr["affine"] is JsonArray aff ? aff.Select(row => row!.AsArray().Select(x => x!.GetValue<double>()).ToArray()).ToArray() : null;
                    double[] At(double[] v) => A is null ? v : [.. Enumerable.Range(0, 3).Select(k => v[0] * A[0][k] + v[1] * A[1][k] + v[2] * A[2][k] + A[3][k])];
                    part["verts"] = new JsonArray(idx.Select(i => (JsonNode)Arr(At(V[i]).Select(x => R(x, 3)))).ToArray());
                    part["uvs"] = new JsonArray(idx.Select(i => (JsonNode)Arr(U[i].Select(x => R(x, 5)))).ToArray());
                    if (pr["tris"] is JsonNode tr) part["tris"] = tr.DeepClone();
                    else
                    {
                        var inv = new Dictionary<int, int>(); for (int l = 0; l < idx.Count; l++) inv[idx[l]] = l;
                        var ta = new JsonArray();
                        foreach (var t in T)
                            if (inv.ContainsKey(t[0]) && inv.ContainsKey(t[1]) && inv.ContainsKey(t[2])) { ta.Add(inv[t[0]]); ta.Add(inv[t[1]]); ta.Add(inv[t[2]]); }
                        part["tris"] = ta;
                    }
                }
                else
                {
                    int stride = pr["stride"]!.GetValue<int>();
                    var V = new List<double[]>(); var U = new List<double[]>(); var T = new List<int[]>();
                    var BN = new List<int[]>(); var WT = new List<double[]>();
                    foreach (var c in chunks)
                    {
                        var r = ReadChunk(prm, c, stride) ?? throw new InvalidOperationException($"part {pi}: chunk {c} unreadable");
                        int bse = V.Count; V.AddRange(r.V); U.AddRange(r.U);
                        T.AddRange(r.T.Select(t => new[] { t[0] + bse, t[1] + bse, t[2] + bse }));
                        for (int i = 0; i < r.N; i++)
                        {
                            int p = r.Off + i * stride;
                            // (only a 52-byte point has weights and bones; a 40-byte one, the sword and the holster, is stiff)
                            BN.Add([prm[p + 24], prm[p + 25], prm[p + 26], prm[p + 27]]);
                            WT.Add(stride == 52 ? [LE32.F(prm, p + 12), LE32.F(prm, p + 16), LE32.F(prm, p + 20), 0.0] : [1.0, 0.0, 0.0, 0.0]);
                        }
                    }
                    var M = pr["affine"]!.AsArray().Select(row => row!.AsArray().Select(x => x!.GetValue<double>()).ToArray()).ToArray();
                    part["verts"] = new JsonArray(V.Select(v => (JsonNode)Arr(Enumerable.Range(0, 3).Select(k =>
                        R(v[0] * M[0][k] + v[1] * M[1][k] + v[2] * M[2][k] + M[3][k], 3)))).ToArray());
                    if (pr["uvs"] is JsonNode uvs) part["uvs"] = uvs.DeepClone();
                    else
                    {
                        bool flip = pr["uvflip"] is JsonNode f && f.GetValueKind() switch { JsonValueKind.True => true, JsonValueKind.Number => f.GetValue<double>() != 0, _ => false };
                        part["uvs"] = new JsonArray(U.Select(u => (JsonNode)Arr([R(u[0], 5), R(flip ? 1.0 - u[1] : u[1], 5)])).ToArray());
                    }
                    if (pr["tris"] is JsonNode tr) part["tris"] = tr.DeepClone();
                    else { var ta = new JsonArray(); foreach (var t in T) { ta.Add(t[0]); ta.Add(t[1]); ta.Add(t[2]); } part["tris"] = ta; }
                    JsonArray Wts() => new(WT.Select(w => (JsonNode)Arr(w.Select(x => R(x, 3)))).ToArray());
                    if (pr["bones"] is JsonNode bones) { part["bones"] = bones.DeepClone(); part["wts"] = Wts(); }
                    else if (pr["bonemap"] is JsonObject bm)
                    {
                        // ⚠ EVERY BONE, NOT JUST THE FIRST. Python kept the first and wrote 0 -- the hips -- for the
                        // rest, so half the skin round Hiro's eyes followed his hips when he stood, and his eyeballs
                        // came out through his cheeks. One the recipe does not know rides the first one.
                        int Slot(int raw, int or) => bm[raw.ToString()] is JsonNode n ? n.GetValue<int>() : or;
                        part["bones"] = new JsonArray(BN.Select((b, v) =>
                        {
                            int first = stride == 52 ? Slot(b[0], b[0]) : bm.First().Value!.GetValue<int>();
                            int More(int j) => stride == 52 && WT[v][j] > 0 ? Slot(b[j], first) : 0;
                            return (JsonNode)new JsonArray(first, More(1), More(2), 0);
                        }).ToArray());
                        part["wts"] = Wts();
                    }
                }
            }
            parts.Add(part);
            pi++;
        }

        progress?.Invoke("pictures");
        var want = new Dictionary<string, string>();          // slot -> texture name
        var punch = new HashSet<string>();                     // names whose DXT1 "transparent" colour is see-through
        var textures = new JsonObject();
        foreach (var (slot, tr) in rec["textures"]!.AsObject())
        {
            if (tr!["data"] is JsonNode d) textures[slot] = d.GetValue<string>();
            else
            {
                var nm = tr["name"]!.GetValue<string>();
                want[slot] = nm; textures[slot] = "";
                if (tr["punch"] is JsonNode pn && pn.GetValueKind() == JsonValueKind.True) punch.Add(nm);
            }
        }
        var found = Textures(zips, want.Values.ToHashSet(), punch);
        foreach (var (slot, name) in want)
            if (found.TryGetValue(name, out var uri)) textures[slot] = uri;

        var doc = new JsonObject { ["made"] = Made, ["model"] = new JsonObject { ["parts"] = parts }, ["textures"] = textures };
        Directory.CreateDirectory(assetsDir);
        var dst = Path.Combine(assetsDir, FileName);
        var tmp = dst + ".part";
        File.WriteAllText(tmp, doc.ToJsonString());
        File.Move(tmp, dst, overwrite: true);
        int missing = want.Values.Count(n => !found.ContainsKey(n));
        return $"{parts.Count} parts, {found.Count} pictures from the game" + (missing > 0 ? $" ({missing} not found)" : "");
    }

    // ── pictures by name (extract_game_assets._tex_entries + _dxt_decode) ─────────────────────

    /// <summary>Each wanted name's PNG data URI, from the first level .TEX (in zip order) that has it.</summary>
    static Dictionary<string, string> Textures(List<string> zips, HashSet<string> names, HashSet<string> punch)
    {
        var outp = new Dictionary<string, string>();
        foreach (var zp in zips)
        {
            if (outp.Count == names.Count) break;
            if (Skipped(zp)) continue;
            byte[]? data;
            try { data = FirstEntry(zp, ".TEX"); } catch { continue; }
            if (data is null) continue;
            foreach (var e in TexEntries(data))
            {
                if (!names.Contains(e.Name) || outp.ContainsKey(e.Name)) continue;
                int w = e.H, h = e.W;                                     // transposed
                int ls0 = Math.Max(1, (w + 3) / 4) * Math.Max(1, (h + 3) / 4) * e.Bpb;
                int start = e.Ps + 4, len = Math.Max(0, Math.Min(ls0, data.Length - start));
                var rgba = DxtExact(data.AsSpan(start, len).ToArray(), w, h, e.Dxt5, punch.Contains(e.Name));
                // ⚠ ITS HOLES ARE BLACK, AND A VIEW THAT SMOOTHS THE PICTURE MIXES THAT INTO THE EDGE: a black outline round Suzume's
                // hat sign in the studio's view and in every program that opens the exported model (the author 2026-12-23). Its holes
                // take the colour of the nearest solid texel (still see-through), as the launcher does for the game (Rgba.CutOut).
                if (punch.Contains(e.Name) && HasHoles(rgba))
                {
                    var img = new MiniNinjas.Mods.Rgba(w, h);
                    rgba.CopyTo(img.Pixels, 0);
                    rgba = img.CutOut().Pixels;
                }
                outp[e.Name] = "data:image/png;base64," + Convert.ToBase64String(Catalogue.Png(rgba, w, h));
            }
        }
        return outp;
    }

    record TexEntry(string Name, int W, int H, bool Dxt5, int Ps, int Bpb);

    static List<TexEntry> TexEntries(byte[] data)
    {
        var mag = "1TXD1TXD"u8.ToArray();
        var outp = new List<TexEntry>();
        int pos = 0;
        while (true)
        {
            int i = data.AsSpan(pos).IndexOf(mag);
            if (i < 0) break;
            i += pos; pos = i + 8;
            if (i < 4 || i + 20 > data.Length) continue;
            uint esz = LE32.U(data, i - 4), wh = LE32.U(data, i + 12), m = LE32.U(data, i + 16);
            int w = (int)(wh & 0xffff), h = (int)(wh >> 16);
            if (!(w > 0 && h > 0 && (w & (w - 1)) == 0 && (h & (h - 1)) == 0 && w <= 4096 && h <= 4096)) continue;
            if (i + 32 > data.Length) continue;
            int nu = Array.IndexOf(data, (byte)0, i + 32);
            if (nu < 0) continue;
            var nm = Encoding.Latin1.GetString(data, i + 32, nu - (i + 32));
            int ps = nu + 1;
            long pb = esz - (long)(ps - (i - 4));
            if (pb <= 0) continue;
            long avail = pb - 4;
            long Chain(int bpb)
            {
                long t = 0; int ww = w, hh = h;
                for (int l = 0; l < Math.Max(1, (int)m); l++) { t += (long)Math.Max(1, (ww + 3) / 4) * Math.Max(1, (hh + 3) / 4) * bpb; ww = Math.Max(1, ww / 2); hh = Math.Max(1, hh / 2); }
                return t;
            }
            if (Math.Abs(avail - Chain(8)) <= 64) outp.Add(new(nm, w, h, false, ps, 8));
            else if (Math.Abs(avail - Chain(16)) <= 64) outp.Add(new(nm, w, h, true, ps, 16));
        }
        return outp;
    }

    static bool HasHoles(byte[] rgba)
    {
        for (int i = 3; i < rgba.Length; i += 4) if (rgba[i] < 255) return true;
        return false;
    }

    static (int, int, int) C565(int c)
    {
        int r = (c >> 11) & 31, g = (c >> 5) & 63, b = c & 31;
        return (r << 3 | r >> 2, g << 2 | g >> 4, b << 3 | b >> 2);
    }

    /// <summary>_dxt_decode: DXT1 index 3 (when c0 &lt;= c1) is opaque black, or see-through black with
    /// <paramref name="punch"/> (the flute and the hat sign have holes); DXT5 always 4 colours.</summary>
    static byte[] DxtExact(byte[] d, int w, int h, bool dxt5, bool punch = false)
    {
        var o = new byte[w * h * 4];
        int bpb = dxt5 ? 16 : 8, bx = (w + 3) / 4;
        var col = new (int R, int G, int B)[4];
        for (int by = 0; by < (h + 3) / 4; by++)
            for (int bxi = 0; bxi < bx; bxi++)
            {
                int ob = (by * bx + bxi) * bpb;
                if (ob + bpb > d.Length) break;
                int a0 = 0, a1 = 0, co = ob; ulong abits = 0;
                if (dxt5) { a0 = d[ob]; a1 = d[ob + 1]; for (int k = 0; k < 6; k++) abits |= (ulong)d[ob + 2 + k] << (8 * k); co = ob + 8; }
                int c0 = d[co] | d[co + 1] << 8, c1 = d[co + 2] | d[co + 3] << 8;
                uint bits = LE32.U(d, co + 4);
                col[0] = C565(c0); col[1] = C565(c1);
                if (c0 > c1 || dxt5)
                {
                    col[2] = ((2 * col[0].R + col[1].R) / 3, (2 * col[0].G + col[1].G) / 3, (2 * col[0].B + col[1].B) / 3);
                    col[3] = ((col[0].R + 2 * col[1].R) / 3, (col[0].G + 2 * col[1].G) / 3, (col[0].B + 2 * col[1].B) / 3);
                }
                else
                {
                    col[2] = ((col[0].R + col[1].R) / 2, (col[0].G + col[1].G) / 2, (col[0].B + col[1].B) / 2);
                    col[3] = (0, 0, 0);
                }
                for (int py = 0; py < 4; py++)
                    for (int px = 0; px < 4; px++)
                    {
                        int x = bxi * 4 + px, y = by * 4 + py;
                        if (x >= w || y >= h) continue;
                        int k = py * 4 + px;
                        int ci = (int)((bits >> (2 * k)) & 3);
                        var c = col[ci];
                        int a = punch && !dxt5 && c0 <= c1 && ci == 3 ? 0 : 255;
                        if (dxt5)
                        {
                            int ac = (int)((abits >> (3 * k)) & 7);
                            a = a0 > a1
                                ? ac switch { 0 => a0, 1 => a1, _ => ((8 - ac) * a0 + (ac - 1) * a1) / 7 }
                                : ac switch { 0 => a0, 1 => a1, 6 => 0, 7 => 255, _ => ((6 - ac) * a0 + (ac - 1) * a1) / 5 };
                        }
                        int p = (y * w + x) * 4;
                        o[p] = (byte)c.R; o[p + 1] = (byte)c.G; o[p + 2] = (byte)c.B; o[p + 3] = (byte)a;
                    }
            }
        return o;
    }
}
