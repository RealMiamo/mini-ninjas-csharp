using System.Text;
using System.Text.Json.Nodes;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// The terrain's LOOK in the built level, ported from the Python level_editor: the base ground
/// texture (any of the game's, imported from the level that ships it), its tint and tiling, the
/// painted layers (one extra pass per texture, the vertex alpha is the blend weight) and the path
/// ribbons. <see cref="TerrainPass.Install"/> calls in here for every band.
/// </summary>
static class GroundPass
{
    const int Stride = 40;
    public const int MaxPaintLayers = 6;
    const int PathSteps = 8;
    static readonly string[] GroundWords = ["dirt", "grass", "ground", "mud", "sand", "gravel", "stone", "rock", "path"];
    static readonly string[] GroundPrefs = ["plant_grass_white_all", "dirt_ground_01", "dirt_path_02", "stone_cobbles", "stone_basic_01"];

    static IEnumerable<(int I, string Name)> Pool(byte[] prm, byte[] mat)
    {
        var pool = Prm.StrideMaterials(prm, Stride).ToHashSet();
        var tbl = Mat.Table(mat);
        for (int i = 0; i < tbl.Length; i++)
            if (tbl[i] != 0 && pool.Contains(i)) yield return (i, Mat.Name(mat, i));
    }

    /// <summary>_local_material_by_name: a terrain-layout material of THIS level whose name ends in <paramref name="shortName"/>.</summary>
    static int? LocalByName(byte[] mat, byte[] prm, string shortName)
    {
        foreach (var (i, nm) in Pool(prm, mat)) if (nm.Split('/')[^1] == shortName) return i;
        return null;
    }

    static List<int> Overlays(byte[] prm, byte[] mat) =>
        [.. Pool(prm, mat).Where(p => p.Name.Contains("_alpha_", StringComparison.OrdinalIgnoreCase) && !p.Name.StartsWith('_')).Select(p => p.I)];

    static List<(int I, string Name)> Grounds(byte[] prm, byte[] mat) =>
        [.. Pool(prm, mat).Where(p => { var l = p.Name.ToLowerInvariant(); return GroundWords.Any(l.Contains) && !l.Contains("_alpha_") && !l.StartsWith('_'); })];

    static int? DefaultGroundFrom(byte[] prm, byte[] mat)
    {
        var ms = Grounds(prm, mat);
        foreach (var pref in GroundPrefs) foreach (var (i, nm) in ms) if (nm.ToLowerInvariant().Split('/')[^1].StartsWith(pref)) return i;
        return ms.Count > 0 ? ms[0].I : null;
    }

    static readonly byte[][] TexMagics = [.. new[] { "1TXD1TXD", "3TXD3TXD", "5TXD5TXD", "ABGRABGR", "4A614A61" }.Select(Encoding.ASCII.GetBytes)];

    /// <summary>The entry's name in a .TEX (the text 32 bytes after its magic).</summary>
    static string? TexName(byte[] tex, int magicAt)
    {
        int s = magicAt + 32, e = s;
        while (e < tex.Length && tex[e] != 0 && e - s < 200) e++;
        return e < tex.Length ? Encoding.Latin1.GetString(tex, s, e - s) : null;
    }

    /// <summary>_local_txid_by_name: the TXID of this level's texture of exactly this name.</summary>
    static int? LocalTxidByName(byte[] tex, string name)
    {
        foreach (var mag in TexMagics)
        {
            int pos = 0;
            while (true)
            {
                int i = tex.AsSpan(pos).IndexOf(mag);
                if (i < 0) break;
                i += pos; pos = i + 8;
                if (TexName(tex, i) == name) return (int)LE32.U(tex, i + 8);
            }
        }
        return null;
    }

    static string? SrcTexName(byte[] srcTex, int txid)
    {
        foreach (var mag in TexMagics)
        {
            int pos = 0;
            while (true)
            {
                int i = srcTex.AsSpan(pos).IndexOf(mag);
                if (i < 0) break;
                i += pos; pos = i + 8;
                if (i >= 4 && LE32.U(srcTex, i + 8) == (uint)txid) return TexName(srcTex, i);
            }
        }
        return null;
    }

    /// <summary>The largest TXID in use (every texture format, and every material's references).</summary>
    internal static int MaxTxidAll(byte[] tex, byte[] mat)
    {
        int max = PlaceAsset.MaxTxid(tex, mat);
        foreach (var mag in TexMagics)
        {
            int pos = 0;
            while (true)
            {
                int i = tex.AsSpan(pos).IndexOf(mag);
                if (i < 0) break;
                i += pos; pos = i + 8;
                max = Math.Max(max, (int)LE32.U(tex, i + 8));
            }
        }
        return max;
    }

    static int NextMaterial(byte[] mat)
    {
        var tbl = Mat.Table(mat);
        int n = Enumerable.Range(0, tbl.Length).Where(i => tbl[i] != 0).DefaultIfEmpty(-1).Max() + 1;
        if (n <= 0) throw new InvalidOperationException("this level has no material table");
        if (n >= tbl.Length) throw new InvalidOperationException("material table is full");
        return n;
    }

    /// <summary>
    /// resolve_ground_material: a material index in this level for a catalogue entry, importing the
    /// texture from the level that ships it (a LOCAL material of the same kind is cloned onto it, so
    /// an overlay keeps a real overlay's blending). <paramref name="kind"/> is "base" or "overlay".
    /// </summary>
    public static int Resolve(byte[] prm, ref byte[] mat, ref byte[] tex, JsonObject entry, string? nameOverride, string kind,
                              Dictionary<string, PlaceAsset.Source> shipped)
    {
        string shortName = nameOverride ?? entry["name"]?.ToString() ?? "";
        if (entry["custom"]?.GetValue<bool>() == true) throw new InvalidOperationException($"custom texture {shortName}: not in the C# studio yet");
        string? level = entry["level"]?.ToString(); int txid = (int)PyStudio.N(entry["txid"]);
        if (entry["kinds"] is JsonObject kinds)
        {
            if (kinds[kind] is JsonObject k)
            {
                var ks = k["short"]?.ToString() ?? shortName;
                if (LocalByName(mat, prm, ks) is { } loc) return loc;
                level = k["level"]?.ToString(); txid = (int)PyStudio.N(k["txid"]); shortName = ks;
            }
            else
            {
                var other = (kinds["base"] ?? kinds["overlay"]) as JsonObject;
                shortName = (entry["name"]?.ToString() ?? shortName) + (kind == "overlay" ? "_Alpha_ALL" : "_ALL");
                if (LocalByName(mat, prm, shortName) is { } loc) return loc;
                level = other?["level"]?.ToString(); txid = (int)PyStudio.N(other?["txid"]);
            }
        }
        if (LocalByName(mat, prm, shortName) is { } local) return local;
        if (string.IsNullOrEmpty(level)) throw new InvalidOperationException($"{shortName} is not in this level and has no source to import it from");
        if (!shipped.TryGetValue(level, out var src)) throw new InvalidOperationException($"source level {level} for {shortName} is not installed");
        var donors = kind == "overlay" ? Overlays(prm, mat) : [.. Grounds(prm, mat).Select(g => g.I)];
        if (donors.Count == 0) throw new InvalidOperationException($"this level has no {kind} material to clone");
        int donor = donors[0];
        if (kind == "base" && DefaultGroundFrom(prm, mat) is { } pref) donor = pref;
        var stex = src.Tex;
        var srcName = SrcTexName(stex, txid);
        string label = "Locations/All_Levels/Imported/" + shortName;
        if (srcName is not null && LocalTxidByName(tex, srcName) is { } ltx)
        {
            int ni = NextMaterial(mat);
            mat = PlaceAsset.CloneMaterial(mat, donor, ni, ltx, label, null);
            return ni;
        }
        var blob = PlaceAsset.SrcTexBlob(stex, txid) ?? throw new InvalidOperationException($"texture {txid} is not in {level}");
        int newTxid = MaxTxidAll(tex, mat) + 1;
        tex = PlaceAsset.TexInsert(tex, blob, newTxid);
        int idx = NextMaterial(mat);
        mat = PlaceAsset.CloneMaterial(mat, donor, idx, newTxid, label, null);
        return idx;
    }

    // ── the meshes ──────────────────────────────────────────────────────────────────────────

    /// <summary>_terrain_vertex: the level's own vertex layout with position, UV, colour (BGRA) and blend weight set.</summary>
    public static byte[] Vertex((double X, double Y, double Z) p, (double U, double V) uv, byte[] tmpl, int? alpha, int[]? rgb)
    {
        var row = (byte[])tmpl.Clone();
        LE32.PutF(row, 0, (float)p.X); LE32.PutF(row, 4, (float)p.Y); LE32.PutF(row, 8, (float)p.Z);
        LE32.PutF(row, 0x14, (float)uv.U); LE32.PutF(row, 0x18, (float)uv.V);
        if (alpha is { } a) row[0x13] = (byte)Math.Clamp(a, 0, 255);
        if (rgb is not null) { row[0x10] = (byte)Math.Clamp(rgb[2], 0, 255); row[0x11] = (byte)Math.Clamp(rgb[1], 0, 255); row[0x12] = (byte)Math.Clamp(rgb[0], 0, 255); }
        return row;
    }

    /// <summary>uv_mapping: a world tile size (default 400) turned about the middle, V by the texture's aspect.</summary>
    public static Func<int, int, (double U, double V)> UvMapping(int cells, double aspect, double w, JsonObject? uv)
    {
        double n = cells;
        double a = PyStudio.N(uv?["rot"]) * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a);
        double t = w / (uv?["tile"] is { } tl && PyStudio.N(tl) > 0 ? PyStudio.N(tl) : TerrainPass.DefaultTileUnits);
        return (ix, iz) =>
        {
            double fx = ix / n - 0.5, fz = iz / n - 0.5;
            double ru = fx * c - fz * s, rv = fx * s + fz * c;
            return (ru * t + t / 2.0, (rv * t + t / 2.0) * aspect);
        };
    }

    static byte[] Index(List<(int, int, int)> tris)
    {
        var idx = new List<byte>(4 + tris.Count * 6);
        void H(int v) { idx.Add((byte)v); idx.Add((byte)(v >> 8)); }
        H(1); H(tris.Count * 3);
        foreach (var (a, b, c) in tris) { H(a); H(b); H(c); }
        while (idx.Count % 16 != 0) idx.Add(0);
        return [.. idx];
    }

    /// <summary>terrain_overlay_mesh: only the cells a stroke touched, each corner's weight in its alpha.</summary>
    public static (byte[] Verts, byte[] Idx, int VCount)? OverlayMesh(double w, double d, double[] heights, int n, byte[] tmpl, int[] alphas, int[]? rgb,
                                                                     Func<int, int, (double, double)> uv, int r0, int r1)
    {
        int side = n + 1;
        double hw = w / 2, hd = d / 2;
        var verts = new List<byte>();
        var seen = new Dictionary<(int, int), int>();
        var tris = new List<(int, int, int)>();
        int Vid(int ix, int iz)
        {
            if (!seen.TryGetValue((ix, iz), out var v))
            {
                v = seen[(ix, iz)] = seen.Count;
                verts.AddRange(Vertex((-hw + w * (ix / (double)n), heights[iz * side + ix], -hd + d * (iz / (double)n)), uv(ix, iz), tmpl, alphas[iz * side + ix], rgb));
            }
            return v;
        }
        for (int iz = r0; iz < r1; iz++)
            for (int ix = 0; ix < n; ix++)
            {
                int c0 = iz * side + ix;
                if (Math.Max(Math.Max(alphas[c0], alphas[c0 + 1]), Math.Max(alphas[c0 + side], alphas[c0 + side + 1])) <= 0) continue;
                int a = Vid(ix, iz), b = Vid(ix + 1, iz), c2 = Vid(ix, iz + 1), e = Vid(ix + 1, iz + 1);
                tris.Add((a, b, c2)); tris.Add((b, e, c2));
            }
        if (tris.Count == 0) return null;
        while (verts.Count % 16 != 0) verts.Add(0);
        return ([.. verts], Index(tris), seen.Count);
    }

    /// <summary>path_samples: a Catmull-Rom smoothed polyline, PATH_STEPS samples a span, each with its unit tangent.</summary>
    static List<(double X, double Z, double Tx, double Tz)> PathSamples(List<(double X, double Z)> pts)
    {
        var o = new List<(double X, double Z)>();
        if (pts.Count < 2) return [];
        if (pts.Count == 2)
            for (int k = 0; k <= PathSteps; k++) { double t = k / (double)PathSteps; o.Add((pts[0].X + (pts[1].X - pts[0].X) * t, pts[0].Z + (pts[1].Z - pts[0].Z) * t)); }
        else
        {
            var ext = new List<(double X, double Z)> { pts[0] }; ext.AddRange(pts); ext.Add(pts[^1]);
            for (int i = 1; i < ext.Count - 2; i++)
            {
                var (p0, p1, p2, p3) = (ext[i - 1], ext[i], ext[i + 1], ext[i + 2]);
                bool last = i == ext.Count - 3;
                for (int k = 0; k < PathSteps + (last ? 1 : 0); k++)
                {
                    double t = k / (double)PathSteps, t2 = t * t, t3 = t2 * t;
                    double x = 0.5 * ((2 * p1.X) + (-p0.X + p2.X) * t + (2 * p0.X - 5 * p1.X + 4 * p2.X - p3.X) * t2 + (-p0.X + 3 * p1.X - 3 * p2.X + p3.X) * t3);
                    double z = 0.5 * ((2 * p1.Z) + (-p0.Z + p2.Z) * t + (2 * p0.Z - 5 * p1.Z + 4 * p2.Z - p3.Z) * t2 + (-p0.Z + 3 * p1.Z - 3 * p2.Z + p3.Z) * t3);
                    o.Add((x, z));
                }
            }
        }
        var res = new List<(double, double, double, double)>();
        for (int i = 0; i < o.Count; i++)
        {
            var a = o[Math.Max(0, i - 1)]; var b = o[Math.Min(o.Count - 1, i + 1)];
            double tx = b.X - a.X, tz = b.Z - a.Z, l = Math.Sqrt(tx * tx + tz * tz); if (l == 0) l = 1;
            res.Add((o[i].X, o[i].Z, tx / l, tz / l));
        }
        return res;
    }

    /// <summary>terrain_height_local: the mesh's own two triangles per cell, at a LOCAL (x, z).</summary>
    static double HeightLocal(double[] heights, int n, double w, double d, double lx, double lz)
    {
        int side = n + 1;
        double u = Math.Clamp((lx + w / 2) / w * n, 0, n - 1e-6), v = Math.Clamp((lz + d / 2) / d * n, 0, n - 1e-6);
        int ix = (int)u, iz = (int)v;
        double fx = u - ix, fz = v - iz;
        double H(int a, int b) => heights[b * side + a];
        if (fx + fz <= 1) return H(ix, iz) + (H(ix + 1, iz) - H(ix, iz)) * fx + (H(ix, iz + 1) - H(ix, iz)) * fz;
        return H(ix + 1, iz + 1) + (H(ix, iz + 1) - H(ix + 1, iz + 1)) * (1 - fx) + (H(ix + 1, iz) - H(ix + 1, iz + 1)) * (1 - fz);
    }

    /// <summary>path_ribbon_mesh: the path in the terrain's LOCAL space, four vertices across, the edges faded to nothing.</summary>
    /// <summary>One vertex of a path ribbon: where it is, its UV (U along the path, V across) and its blend weight.</summary>
    public readonly record struct RibbonVert(double X, double Y, double Z, double U, double V, int Alpha);

    /// <summary>
    /// A path's ribbon, shared by the editor and the build so they agree: the line smoothed as
    /// path_samples does it, the texture running ALONG it (U = distance / tile, V = across), the
    /// edges faded. Unlike the Python ribbon (four vertices across, a row per sample) it is cut into
    /// pieces no bigger than a third of a terrain cell and each vertex takes the HIGHEST ground near
    /// it, so the path lies over bumps and ridges instead of sinking into them
    /// (the author 2026-12-01: "pathsbeing affecte by the terrain instead of sinking under it").
    /// </summary>
    public static (List<RibbonVert> Verts, List<(int, int, int)> Tris)? Ribbon(List<(double X, double Z)> pts, double width, double feather, double tile,
                                                                             double step, Func<double, double, double> ground, double lift = 2.0)
    {
        var raw = PathSamples(pts);
        if (raw.Count < 2) return null;
        step = Math.Max(10, step);
        // the centre line again, no two samples further apart than a step
        var line = new List<(double X, double Z, double Tx, double Tz, double S)>();
        double run = 0;
        for (int i = 0; i < raw.Count; i++)
        {
            var (x, z, tx, tz) = raw[i];
            if (i > 0)
            {
                var (px, pz, ptx, ptz) = raw[i - 1];
                double len = Math.Sqrt((x - px) * (x - px) + (z - pz) * (z - pz));
                int k = Math.Max(1, (int)Math.Ceiling(len / step));
                for (int m = 1; m < k; m++)
                {
                    double t = m / (double)k, ax = ptx + (tx - ptx) * t, az = ptz + (tz - ptz) * t, l = Math.Sqrt(ax * ax + az * az);
                    if (l < 1e-9) { ax = tx; az = tz; l = 1; }
                    line.Add((px + (x - px) * t, pz + (z - pz) * t, ax / l, az / l, run + len * t));
                }
                run += len;
            }
            line.Add((x, z, tx, tz, run));
        }
        feather = Math.Clamp(feather, 0, 0.95);
        double half = width / 2, inner = half * (1 - feather);
        // across: the faded edge, then the solid middle cut into step-sized pieces
        var across = new List<(double Off, int A, double V)> { (-half, 0, 0.0) };
        int mid = Math.Max(1, (int)Math.Ceiling(2 * inner / step));
        for (int m = 0; m <= mid; m++) across.Add((-inner + 2 * inner * m / mid, 255, feather / 2 + (1 - feather) * m / mid));
        across.Add((half, 0, 1.0));
        if (inner <= 0.5) across = [(-half, 0, 0.0), (0, 255, 0.5), (half, 0, 1.0)];
        int cols = across.Count;
        if (line.Count * cols > 60000) return null;                         // 16-bit indices
        double r = step / 2;
        double High(double x, double z) => Math.Max(Math.Max(ground(x, z), Math.Max(ground(x - r, z), ground(x + r, z))), Math.Max(ground(x, z - r), ground(x, z + r)));
        var verts = new List<RibbonVert>(line.Count * cols);
        foreach (var (x, z, tx, tz, sDist) in line)
        {
            double nx = -tz, nz = tx;
            foreach (var (off, a, v) in across)
            {
                double px = x + nx * off, pz = z + nz * off;
                verts.Add(new RibbonVert(px, High(px, pz) + lift, pz, sDist / tile, v, a));
            }
        }
        var tris = new List<(int, int, int)>();
        for (int i = 0; i < line.Count - 1; i++)
        {
            int a = i * cols, b = a + cols;
            for (int k = 0; k < cols - 1; k++) { tris.Add((a + k, b + k, a + k + 1)); tris.Add((b + k, b + k + 1, a + k + 1)); }
        }
        return (verts, tris);
    }

    /// <summary>The path's ribbon in the terrain's LOCAL space (path_ribbon_mesh, following the ground -- see <see cref="Ribbon"/>).</summary>
    public static (byte[] Verts, byte[] Idx, int VCount)? PathRibbon(JsonObject path, double[] heights, int n, double w, double d, double[] pos, byte[] tmpl, int[]? rgb, double aspect)
    {
        var pts = (path["points"] as JsonArray ?? []).OfType<JsonArray>().Where(q => q.Count >= 2).Select(q => (PyStudio.N(q[0]) - pos[0], PyStudio.N(q[1]) - pos[2])).ToList();
        double width = PyStudio.N(path["width"], 300); if (width <= 0) width = 300;
        double feather = path["feather"] is null ? 0.35 : PyStudio.N(path["feather"]);
        double tile = PyStudio.N(path["tile"]) is var tl && tl > 0 ? tl : width * aspect;
        double Ground(double x, double z) => HeightLocal(heights, n, w, d, Math.Clamp(x, -w / 2, w / 2), Math.Clamp(z, -d / 2, d / 2));
        if (Ribbon(pts, width, feather, tile, Math.Min(w, d) / n / 3, Ground) is not { } rb) return null;
        var verts = new List<byte>(rb.Verts.Count * Stride);
        foreach (var v in rb.Verts)
            verts.AddRange(Vertex((Math.Clamp(v.X, -w / 2, w / 2), v.Y, Math.Clamp(v.Z, -d / 2, d / 2)), (v.U, v.V), tmpl, v.Alpha, rgb));
        while (verts.Count % 16 != 0) verts.Add(0);
        return ([.. verts], Index(rb.Tris), rb.Verts.Count);
    }

    // ── what the terrain wears ──────────────────────────────────────────────────────────────

    static int[]? Rgb(JsonNode? n) => n is JsonArray { Count: 3 } a ? [(int)PyStudio.N(a[0]), (int)PyStudio.N(a[1]), (int)PyStudio.N(a[2])] : null;

    /// <summary>level_editor.terrain_tint.</summary>
    public static int[] Tint(JsonObject? tr)
    {
        if (Rgb(tr?["tint"]) is { } t) return t;
        var g = tr?["ground"] as JsonObject;
        if (Rgb(g?["tint"]) is { } gt) return gt;
        var nm = (g?["name"]?.ToString() ?? "").ToLowerInvariant();
        return nm.Length == 0 || nm.Contains("_white") ? [75, 93, 33] : [255, 255, 255];
    }

    /// <summary>What a built terrain is dressed in: base material, its UV map and tint, the paint layers and the paths, each resolved in this level.</summary>
    public sealed class Look
    {
        public int Base;
        public Func<int, int, (double U, double V)> BaseUv = null!;
        public int[] BaseRgb = [75, 93, 33];
        public List<(int Material, int[] Alphas, int[]? Rgb, Func<int, int, (double U, double V)> Uv)> Layers = [];
        public List<(int Material, JsonObject Path, int[]? Rgb, double Aspect)> Paths = [];
    }

    /// <summary>
    /// The look of the terrain the document describes, its materials resolved (imported where the
    /// template lacks them) into <paramref name="mat"/>/<paramref name="tex"/>. Anything that cannot be
    /// resolved is left out with a line in <paramref name="steps"/>.
    /// </summary>
    public static Look Dress(JsonObject? want, byte[] prm, ref byte[] mat, ref byte[] tex, int defaultBase, int n, double w, double d,
                             Dictionary<string, PlaceAsset.Source> shipped, List<string> steps)
    {
        var look = new Look { Base = defaultBase, BaseRgb = Tint(want) };
        if (want?["ground"] is JsonObject g && (g["name"]?.ToString() ?? "").Length > 0)
        {
            try { look.Base = Resolve(prm, ref mat, ref tex, g, null, "base", shipped); }
            catch (Exception e) { steps.Add($"⚠ ground texture {g["name"]}: {e.Message} — the template's ground is used"); }
        }
        var (tw, th) = Mat.TextureDims(tex, Mat.DiffuseTxid(mat, look.Base) ?? 0);
        look.BaseUv = UvMapping(n, tw / (double)Math.Max(1, th), w, want?["uv"] as JsonObject);
        // ⚠ a paint or path pass must have its ground's DEPTH BIAS: every shipped ground + _Alpha_ pair
        // has the same ZBIA on both (TES 0-0..4-4, C10 likewise), the passes being coplanar. An imported
        // overlay cloned from an unrelated donor kept ZBIA 0 over a ZBIA 2 ground and was drawn BEHIND
        // it (the author 2026-12-04: "texture tool texture doesent display the texture in game")
        int? baseBias = PlaceAsset.RstaInt(mat, look.Base, "ZBIA");
        int Biased(ref byte[] m, int idx)
        {
            if (baseBias is not { } zb || PlaceAsset.RstaInt(m, idx, "ZBIA") == zb) return idx;
            int ni = NextMaterial(m);
            m = PlaceAsset.CloneMaterial(m, idx, ni, Mat.DiffuseTxid(m, idx) ?? 0, (Mat.Name(m, idx) is { Length: > 0 } nm ? nm : "Imported/Paint") + "_ZB" + zb, null, zb);
            return ni;
        }
        int side = n + 1;
        foreach (var l in (want?["layers"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (look.Layers.Count >= MaxPaintLayers) { steps.Add($"⚠ only {MaxPaintLayers} paint layers are built"); break; }
            var al = (l["alphas"] as JsonArray)?.Select(v => (int)Math.Round(PyStudio.N(v))).ToArray();
            if (al is null || al.All(a => a <= 0)) continue;
            if (al.Length != side * side)
            {
                int srcN = (int)Math.Round(Math.Sqrt(al.Length)) - 1;
                al = [.. TerrainPass.ResampleField([.. al.Select(a => (double)a)], srcN, w, d, n).Select(v => Math.Clamp((int)Math.Round(v), 0, 255))];
            }
            var srcObj = l["source"] as JsonObject;
            var name = l["name"]?.ToString();
            int matIdx;
            try
            {
                var entry = srcObj ?? new JsonObject { ["name"] = name };
                matIdx = Resolve(prm, ref mat, ref tex, entry, name ?? srcObj?["name"]?.ToString(), "overlay", shipped);
            }
            catch (Exception e) { steps.Add($"⚠ paint layer {name}: {e.Message}"); continue; }
            matIdx = Biased(ref mat, matIdx);
            int[]? rgb = Rgb(l["tint"]) ?? ((name ?? "").Contains("_white", StringComparison.OrdinalIgnoreCase) ? look.BaseRgb : Rgb(srcObj?["tint"]));
            var (lw, lh) = Mat.TextureDims(tex, Mat.DiffuseTxid(mat, matIdx) ?? 0);
            look.Layers.Add((matIdx, al, rgb, UvMapping(n, lw / (double)Math.Max(1, lh), w, l["uv"] as JsonObject)));
        }
        foreach (var p in (want?["paths"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var srcObj = p["source"] as JsonObject;
            var name = p["name"]?.ToString();
            if (p["kind"]?.ToString() == "route" || (srcObj is null && string.IsNullOrEmpty(name)) || (p["points"] as JsonArray)?.Count < 2) continue;
            int matIdx;
            try { matIdx = Resolve(prm, ref mat, ref tex, srcObj ?? new JsonObject { ["name"] = name }, name ?? srcObj?["name"]?.ToString(), "overlay", shipped); }
            catch (Exception e) { steps.Add($"⚠ path {name}: {e.Message}"); continue; }
            var (pw, ph) = Mat.TextureDims(tex, Mat.DiffuseTxid(mat, matIdx) ?? 0);
            matIdx = Biased(ref mat, matIdx);
            look.Paths.Add((matIdx, p, Rgb(p["tint"]) ?? Rgb(srcObj?["tint"]), pw / (double)Math.Max(1, ph)));
        }
        return look;
    }
}
