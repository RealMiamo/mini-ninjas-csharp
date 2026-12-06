using System.Text.Json.Nodes;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// The level editor's catalogues built from the game -- ports of the Python studio's
/// level_editor.ground_catalogue (every paintable ground texture, with a picture) and
/// scatter.grass_catalogue (every grass/flower/leaf scatter material), written in the same files
/// and format the Python studio used (<c>game assets/ground_palette.json</c>,
/// <c>game assets/ground_palette/</c>), so nothing has to be copied from it.
/// </summary>
public static class PaletteBuild
{
    const int TerrainStride = 40;
    public static string Dir(string assetsDir) => Path.Combine(assetsDir, "ground_palette");
    public static string GroundFile(string assetsDir) => Path.Combine(assetsDir, "ground_palette.json");
    public static string GrassFile(string assetsDir) => Path.Combine(Dir(assetsDir), "grass_catalogue.json");

    static readonly string[] GroundWords = ["dirt", "grass", "ground", "mud", "sand", "gravel", "stone", "rock", "path",
                                            "snow", "moss", "soil", "earth", "pebble", "cobble", "lava", "tile", "ice"];
    static readonly string[] NotGround = ["backdrop", "_ps3", "_360", "armor", "magic_", "snowball", "lod", "roof",
                                          "mushroom", "pine", "flower", "leaf", "tombstone", "wather", "boundingwall",
                                          "statue", "signpost", "lamp", "stairs", "trim", "shrine", "ricehouse", "plaster",
                                          "wood_", "ceramic"];

    /// <summary>The level zips the catalogues read: every C* level but loaders and no-enemy copies, sorted by path (import_studio_mod._level_zips_in).</summary>
    public static List<string> LevelZips(string gameDir)
    {
        var root = Path.Combine(gameDir, "Scenes", "Locations");
        if (!Directory.Exists(root)) return [];
        return Directory.GetDirectories(root, "C*")
            .SelectMany(d => Directory.GetFiles(d, "*.zip"))
            .Where(z => Path.GetFileName(z).ToLowerInvariant() is var l && !l.Contains("loader") && !l.Contains("noenemies") && !l.Contains("_ne."))
            .OrderBy(z => z, StringComparer.Ordinal).ToList();
    }

    static string Stem(string zip) => Path.GetFileNameWithoutExtension(zip);

    public static bool Have(string assetsDir) => File.Exists(GroundFile(assetsDir)) && File.Exists(GrassFile(assetsDir));

    /// <summary>Both catalogues and the ground pictures. Returns a one-line summary.</summary>
    public static string Build(string gameDir, string assetsDir, Action<string>? progress = null)
    {
        var zips = LevelZips(gameDir);
        if (zips.Count == 0) throw new InvalidOperationException("no levels found under " + Path.Combine(gameDir, "Scenes", "Locations"));
        Directory.CreateDirectory(Dir(assetsDir));
        var stems = zips.Select(Stem).OrderBy(s => s, StringComparer.Ordinal).ToList();

        var best = new Dictionary<string, Dictionary<string, JsonObject>> { ["overlay"] = [], ["base"] = [] };
        var presets = new Dictionary<string, Dictionary<string, List<(string Level, int[] Rgb)>>> { ["overlay"] = [], ["base"] = [] };
        var grass = new Dictionary<string, JsonObject>();
        var sources = new Dictionary<string, PlaceAsset.Source>();
        int li = 0;
        foreach (var z in zips)
        {
            var stem = Stem(z);
            progress?.Invoke($"{++li}/{zips.Count} {stem}");
            var src = new PlaceAsset.Source { Zip = z };
            sources[stem] = src;
            byte[] prm, mat, tex; uint[] tbl;
            try { prm = src.Prm; mat = src.Mat; tex = src.Tex; tbl = Mat.Table(mat); }
            catch { continue; }

            // grass: scatter materials under /Plant/, the first level to ship a name wins
            for (int i = 0; i < tbl.Length; i++)
            {
                if (tbl[i] == 0) continue;
                var nm = Mat.Name(mat, i);
                var sh = nm.Split('/')[^1];
                if (!sh.Contains("Scatter") || !nm.Contains("/Plant/") || grass.ContainsKey(sh)) continue;
                if (Mat.DiffuseTxid(mat, i) is not int gt || gt == 0) continue;
                grass[sh] = new JsonObject { ["name"] = sh, ["material"] = nm, ["level"] = stem, ["index"] = i, ["txid"] = gt };
            }

            // ground: the terrain layout's materials
            HashSet<int> pool; Dictionary<int, int> sizes; Dictionary<int, int[]> tints;
            try { pool = [.. Prm.StrideMaterials(prm, TerrainStride)]; sizes = TexSizes(tex); tints = VertexTints(prm); }
            catch { continue; }
            for (int i = 0; i < tbl.Length; i++)
            {
                if (tbl[i] == 0 || !pool.Contains(i)) continue;
                var nm = Mat.Name(mat, i);
                var low = nm.ToLowerInvariant();
                var sh = nm.Split('/')[^1];
                if (sh.Length == 0 || low.StartsWith('_') || NotGround.Any(low.Contains)) continue;
                string? kind = low.Contains("_alpha_") ? "overlay" : GroundWords.Any(low.Contains) ? "base" : null;
                if (kind is null) continue;
                if (Mat.DiffuseTxid(mat, i) is not int txid || txid == 0) continue;
                int size = sizes.GetValueOrDefault(txid);
                tints.TryGetValue(i, out var rgb);
                if (rgb is not null)
                {
                    var lst = presets[kind].TryGetValue(sh, out var l) ? l : presets[kind][sh] = [];
                    if (!lst.Any(p => Close(p.Rgb, rgb))) lst.Add((stem, rgb));
                }
                if (!best[kind].TryGetValue(sh, out var cur) || size > (int)cur["bytes"]!)
                    best[kind][sh] = new JsonObject
                    {
                        ["name"] = sh, ["level"] = stem, ["index"] = i, ["txid"] = txid, ["bytes"] = size,
                        ["tint"] = Rgb(rgb ?? [255, 255, 255]),
                    };
            }
        }

        foreach (var kind in new[] { "overlay", "base" })
            foreach (var (nm, e) in best[kind])
                e["tints"] = new JsonArray([.. (presets[kind].TryGetValue(nm, out var l) ? l : []).Select(p => (JsonNode)new JsonObject { ["level"] = p.Level, ["rgb"] = Rgb(p.Rgb) })]);

        // one list of TEXTURES: a picture that ships only as an overlay can still be the ground, and the reverse
        var merged = new Dictionary<string, JsonObject>();
        var mergedTints = new Dictionary<string, List<(string Level, int[] Rgb)>>();
        foreach (var kind in new[] { "base", "overlay" })
            foreach (var e in best[kind].Values)
            {
                var stem = TextureStem(e["name"]!.ToString());
                if (!merged.TryGetValue(stem, out var m)) { merged[stem] = m = new JsonObject { ["name"] = stem, ["kinds"] = new JsonObject() }; mergedTints[stem] = []; }
                m["kinds"]![kind] = new JsonObject
                {
                    ["short"] = e["name"]!.ToString(), ["level"] = e["level"]!.ToString(), ["index"] = (int)e["index"]!,
                    ["txid"] = (int)e["txid"]!, ["tint"] = e["tint"]!.DeepClone(),
                };
                var ts = mergedTints[stem];
                foreach (var t in new[] { (e["level"]!.ToString(), Ints(e["tint"])) }.Concat(((JsonArray)e["tints"]!).Select(x => (x!["level"]!.ToString(), Ints(x["rgb"])))))
                    if (!ts.Any(p => Close(p.Rgb, t.Item2))) ts.Add(t);
            }
        foreach (var (stem, m) in merged)
        {
            var src = (m["kinds"]!["base"] ?? m["kinds"]!["overlay"])!;
            m["tints"] = new JsonArray([.. mergedTints[stem].Select(p => (JsonNode)new JsonObject { ["level"] = p.Level, ["rgb"] = Rgb(p.Rgb) })]);
            m["level"] = src["level"]!.ToString(); m["index"] = (int)src["index"]!; m["txid"] = (int)src["txid"]!; m["tint"] = src["tint"]!.DeepClone();
        }

        static JsonArray Sorted(IEnumerable<JsonObject> xs) =>
            new([.. xs.OrderBy(e => e["name"]!.ToString().ToLowerInvariant(), StringComparer.Ordinal)]);
        var ground = new JsonObject
        {
            ["source"] = "game",
            ["levels"] = new JsonArray([.. stems.Select(s => (JsonNode)s)]),
            ["overlay"] = Sorted(best["overlay"].Values), ["base"] = Sorted(best["base"].Values), ["all"] = Sorted(merged.Values),
        };

        // the pictures: each texture's diffuse, at most 256 across, opaque (level_editor.material_thumbnails)
        progress?.Invoke("pictures");
        int drawn = 0;
        foreach (var grp in merged.Values.Select(m => (m["kinds"]!["base"] ?? m["kinds"]!["overlay"])!).GroupBy(s => s["level"]!.ToString()))
        {
            if (!sources.TryGetValue(grp.Key, out var src)) continue;
            byte[] tex;
            try { tex = src.Tex; } catch { continue; }
            foreach (var s in grp)
            {
                var file = Path.Combine(Dir(assetsDir), s["short"]!.ToString() + ".png");
                try
                {
                    if (TexDecode.Decode(tex, (int)s["txid"]!) is not { } d) continue;
                    var (o, ow, oh) = Thumb(d.Rgba, d.W, d.H, 256);
                    File.WriteAllBytes(file, Catalogue.Png(o, ow, oh));
                    drawn++;
                }
                catch { }
            }
        }

        var grassDoc = new JsonObject
        {
            ["source"] = "game",
            ["levels"] = new JsonArray([.. stems.Select(s => (JsonNode)s)]),
            ["kinds"] = new JsonArray([.. grass.Values.OrderBy(k => k["name"]!.ToString(), StringComparer.Ordinal)]),
        };
        Write(GroundFile(assetsDir), ground.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        Write(GrassFile(assetsDir), grassDoc.ToJsonString());
        return $"{merged.Count} ground textures ({drawn} pictures), {grass.Count} grasses";
    }

    static void Write(string path, string text)
    {
        var tmp = path + ".part";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }

    static bool Close(int[] a, int[] b) => Math.Max(Math.Abs(a[0] - b[0]), Math.Max(Math.Abs(a[1] - b[1]), Math.Abs(a[2] - b[2]))) < 12;
    static JsonArray Rgb(int[] c) => new(c[0], c[1], c[2]);
    static int[] Ints(JsonNode? n) => [.. ((JsonArray)n!).Select(x => (int)x!)];

    /// <summary>level_editor.texture_stem: Dirt_Ground_01_Crack_ALL and Dirt_Ground_01_Crack_Alpha_ALL are one texture.</summary>
    public static string TextureStem(string shortName)
    {
        var st = System.Text.RegularExpressions.Regex.Replace(shortName, "_alpha", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        st = System.Text.RegularExpressions.Regex.Replace(st, "_(all|ml|solid|noalpha|alphaopaque|transonopaque)$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        st = System.Text.RegularExpressions.Regex.Replace(st, "_(all|ml)$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return st;
    }

    /// <summary>txid -> entry byte size (sword_material_split.tex_entries).</summary>
    static Dictionary<int, int> TexSizes(byte[] tex)
    {
        var d = new Dictionary<int, int>();
        var mag = "1TXD1TXD"u8.ToArray();
        int pos = 0;
        while (true)
        {
            int i = tex.AsSpan(pos).IndexOf(mag);
            if (i < 0) break;
            i += pos; pos = i + 8;
            if (i < 4 || i + 12 > tex.Length) continue;
            d[(int)LE32.U(tex, i + 8)] = (int)LE32.U(tex, i - 4);      // a later entry of the same id wins, as the dict comprehension does
        }
        return d;
    }

    /// <summary>level_editor._material_vertex_tints: material -> mean vertex colour of its stride-40 meshes.</summary>
    static Dictionary<int, int[]> VertexTints(byte[] prm, int perMesh = 400)
    {
        int toc = (int)LE32.U(prm, 0), num = (int)LE32.U(prm, 4);
        var acc = new Dictionary<int, long[]>();
        for (int i = 0; i < num; i++)
        {
            int off = (int)LE32.U(prm, toc + i * 16), sz = (int)LE32.U(prm, toc + i * 16 + 4);
            if (sz != 64 || (long)off + 64 > prm.Length) continue;
            var w = LE32.Words(prm, off, 16);
            if ((w[0] >> 16) != 8 || w[10] == 0 || w[10] >= num) continue;
            int vcount, voff;
            try
            {
                int mroff = (int)LE32.U(prm, toc + (int)w[10] * 16);
                int sc0 = (int)LE32.U(prm, mroff);
                int sdoff = (int)LE32.U(prm, toc + sc0 * 16);
                vcount = (int)LE32.U(prm, sdoff); int vchunk = (int)LE32.U(prm, sdoff + 4);
                if (vcount == 0 || vchunk >= num) continue;
                voff = (int)LE32.U(prm, toc + vchunk * 16); int vsz = (int)LE32.U(prm, toc + vchunk * 16 + 4);
                if (vsz / vcount != TerrainStride) continue;
            }
            catch { continue; }
            int mi = (int)(w[4] >> 16);
            if (!acc.TryGetValue(mi, out var a)) acc[mi] = a = new long[4];
            int step = Math.Max(1, vcount / perMesh);
            for (int k = 0; k < vcount; k += step)
            {
                int p = voff + k * TerrainStride + 0x10;
                if (p + 3 > prm.Length) break;
                a[0] += prm[p + 2]; a[1] += prm[p + 1]; a[2] += prm[p]; a[3]++;
            }
        }
        return acc.Where(kv => kv.Value[3] > 0).ToDictionary(kv => kv.Key, kv => new[] { (int)(kv.Value[0] / kv.Value[3]), (int)(kv.Value[1] / kv.Value[3]), (int)(kv.Value[2] / kv.Value[3]) });
    }

    /// <summary>An opaque picture at most <paramref name="size"/> across (the same dimensions as the Python palette's), area-averaged.</summary>
    static (byte[] Rgba, int W, int H) Thumb(byte[] rgba, int w, int h, int size)
    {
        int ow = w, oh = h;
        if (Math.Max(w, h) > size)
        {
            if (w == h) ow = oh = size;
            else { ow = Math.Max(1, w * size / Math.Max(w, h)); oh = Math.Max(1, h * size / Math.Max(w, h)); }
        }
        var o = new byte[ow * oh * 4];
        for (int y = 0; y < oh; y++)
        {
            int y0 = y * h / oh, y1 = Math.Max(y0 + 1, (y + 1) * h / oh);
            for (int x = 0; x < ow; x++)
            {
                int x0 = x * w / ow, x1 = Math.Max(x0 + 1, (x + 1) * w / ow);
                long r = 0, g = 0, b = 0, n = 0;
                for (int yy = y0; yy < y1; yy++)
                    for (int xx = x0; xx < x1; xx++)
                    {
                        int p = (yy * w + xx) * 4;
                        r += rgba[p]; g += rgba[p + 1]; b += rgba[p + 2]; n++;
                    }
                int q = (y * ow + x) * 4;
                o[q] = (byte)(r / n); o[q + 1] = (byte)(g / n); o[q + 2] = (byte)(b / n); o[q + 3] = 255;
            }
        }
        return (o, ow, oh);
    }
}
