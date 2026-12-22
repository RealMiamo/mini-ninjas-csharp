using System.Text.Json;
using System.Text.Json.Nodes;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// The asset catalogue built by THIS studio from the game the launcher points at: every distinct prop
/// mesh of every shipped level, its names, materials, size, hitbox, and a picture drawn from its own
/// textures (the author 2026-12-04: "an all assets tab that displays all the assets in the game … texture and
/// research on hitbox each"; and the C# studio must not take its assets from the Python one).
/// </summary>
/// <remarks>
/// An asset is keyed by its mesh (PlaceAsset.PartsId over the visible passes), so the same prop placed
/// in many levels is one entry listing every level and prim it is found in. Its HITBOX is what its
/// collision record tests where it ships (Coll.RecordDescs): "collision" = a separate
/// _Glacier/Collision mesh, "mesh" = its visible mesh itself (most shipped props: walls, roofs, rocks),
/// "box" = no record but small enough for the box hull the build gives it, "none" = walk-through.
/// </remarks>
static class CatalogueBuild
{
    sealed class Acc
    {
        public string Id = "";
        public readonly Dictionary<string, int> Names = [];
        public string[] Materials = [];
        public double[] Size = [0, 0, 0];
        public int Tris, Passes, HitTris;
        public string Hit = "none";
        public bool Character;
        public string Helper = "";                        // "" or what an invisible engine shape is for
        public readonly Dictionary<string, List<int>> Levels = [];
        // for its title: where it is used, its materials with their folders, its skeleton, its looks
        public readonly List<GameLevel.Use> Uses = [];
        public string[] FullMaterials = [];
        public MiniNinjas.Mods.Character? Skeleton;
        public List<(int Variant, string[] Materials)> Looks = [];
        public int SeenTris;                              // of the first look, next to it: what you see
        public bool ModelOnly;                            // only Model Studio can show it (every piece is one Prm.PropParts cannot read)
    }

    public const string FileName = "catalogue.json";
    /// <summary>Bumped whenever the catalogue gains content: an older one is rebuilt on its own (2: engine shapes, characters, the menu; 3: real names, skeletons, looks, the panda and the fishing rods).</summary>
    public const int Version = 3;
    public static string ThumbDir(string assetsDir) => Path.Combine(assetsDir, "thumbs_game");

    /// <summary>The pictures' own version: 2 = blended passes (snow shells) drawn by their vertex alpha; 3 = characters with their skins the right way round, one look and one distance only, materials in their own colour; 4 = an effect in its biggest frame.</summary>
    public const int ThumbsVersion = 4;
    static string ThumbsStamp(string assetsDir) => Path.Combine(ThumbDir(assetsDir), "version.txt");
    /// <summary>Are the pictures drawn by this version's renderer?</summary>
    public static bool ThumbsCurrent(string assetsDir)
    {
        try { return int.TryParse(File.ReadAllText(ThumbsStamp(assetsDir)).Trim(), out int v) && v >= ThumbsVersion; }
        catch { return false; }
    }

    /// <summary>Whether this studio has a catalogue of its own (built from the game, not copied in).</summary>
    public static bool HaveOwn(string assetsDir)
    {
        try
        {
            var d = JsonNode.Parse(File.ReadAllText(Path.Combine(assetsDir, FileName)));
            return d?["source"]?.ToString() == "game" && (int)(d["version"]?.GetValue<double>() ?? 1) >= Version;
        }
        catch { return false; }
    }

    /// <summary>Scan every level and write the catalogue. Returns a summary line.</summary>
    public static string Run(string gameDir, string assetsDir, Action<string>? progress = null)
    {
        var levels = Sources(gameDir);
        if (levels.Count == 0) throw new InvalidOperationException("no levels found under " + Path.Combine(gameDir, "Scenes", "Locations"));
        var all = new Dictionary<string, Acc>();
        int li = 0;
        foreach (var (stem, src) in levels)
        {
            li++;
            progress?.Invoke($"reading {stem} ({li}/{levels.Count})…");
            LevelFile lv;
            try { lv = LevelFile.Read(src.Zip); } catch { continue; }
            var prm = lv.Get(".prm"); var mat = lv.Get(".mat");
            var gl = GameLevel.Of(src.Zip, lv);
            byte[] oct; try { oct = lv.Get(".oct"); } catch { oct = []; }
            // which entity names use each prim
            var namesOf = new Dictionary<int, List<string>>();
            try
            {
                var ins = lv.ParsedPrp().Ins;
                var objs = SceneGraph.Walk(ins);
                var (gms, _) = SceneGraph.GmsDecompress(lv.Get(".gms"));
                var ents = Breakables.Entities(lv, gms);
                foreach (var (_, i, pid) in Bounds.Blocks(ins))
                {
                    if (pid <= 0 || SceneGraph.OwnerObject(objs, i) is not { } rec || !ents.TryGetValue(rec.Index - 1, out var e)) continue;
                    var nm = e.Name.Split('!')[^1].Split('#')[0];
                    if (!namesOf.TryGetValue((int)pid, out var l)) namesOf[(int)pid] = l = [];
                    l.Add(nm);
                }
            }
            catch { }
            foreach (var (pid, _) in Prm.PrimHeadersAll(prm))
            {
                List<PrmPart> parts;
                try { parts = Prm.PropParts(prm, mat, pid); } catch { continue; }
                var vis = parts.Where(p => !p.Collision).ToList();
                if (vis.Count == 0)
                {
                    // ⚠ every piece padded in a way PropParts does not know (the panda, the fishing rods): real
                    // models, shown and exported by Model Studio. They cannot be placed, so nothing else lists them.
                    var px = gl.Pieces(pid).Where(p => p.Frames == 1 && !ModelNames.Unseen(p.MaterialName) && p.Short != "Bad").ToList();
                    if (px.Count == 0 || gl.Skeleton(pid) is null) continue;
                    var xid = "m" + gl.PiecesId(px);
                    if (!all.TryGetValue(xid, out var xa))
                    {
                        all[xid] = xa = new Acc { Id = xid, ModelOnly = true, Character = gl.Skeleton(pid)!.Bones.Length > 10, Materials = [.. px.Select(p => p.Short).Distinct()], Passes = px.Count, Tris = px.Sum(p => p.Tris), Size = gl.SizeOf(px) };
                        Identify(xa, gl, pid);
                    }
                    if (!xa.Levels.TryGetValue(stem, out var xl)) xa.Levels[stem] = xl = [];
                    xl.Add(pid); AddUses(xa, gl, pid);
                    foreach (var n in namesOf.GetValueOrDefault(pid) ?? []) xa.Names[n] = xa.Names.GetValueOrDefault(n) + 1;
                    continue;
                }
                // the engine's own invisible shapes are assets too (the author 2026-12-04: "there is still a
                // bunch that you havent gotten"): collision walls/floors/stairs (WC_*), hiding spots,
                // sight blockers, room volumes -- kept, and named for what they do
                string helper = vis.All(p => p.Helper) ? HelperKind(vis) : "";
                string id;
                try { id = PlaceAsset.PartsId(vis); } catch { continue; }
                if (all.TryGetValue(id, out var have))
                {
                    if (!have.Levels.TryGetValue(stem, out var pl)) have.Levels[stem] = pl = [];
                    pl.Add(pid); AddUses(have, gl, pid);
                    foreach (var n in namesOf.GetValueOrDefault(pid) ?? []) have.Names[n] = have.Names.GetValueOrDefault(n) + 1;
                    continue;
                }
                var a = new Acc { Id = id, Helper = helper };
                a.Levels[stem] = [pid];
                Identify(a, gl, pid); AddUses(a, gl, pid);
                foreach (var n in namesOf.GetValueOrDefault(pid) ?? []) a.Names[n] = a.Names.GetValueOrDefault(n) + 1;
                a.Materials = [.. vis.Select(p => p.Name).Where(n => n.Length > 0).Distinct()];
                a.Passes = vis.Count;
                a.Tris = vis.Sum(p => p.Idx.Length >= 4 ? LE32.H(p.Idx, 2) / 3 : 0);
                double[] lo = [1e30, 1e30, 1e30], hi = [-1e30, -1e30, -1e30];
                foreach (var p in vis) foreach (var (x, y, z) in p.Positions())
                    { lo[0] = Math.Min(lo[0], x); lo[1] = Math.Min(lo[1], y); lo[2] = Math.Min(lo[2], z); hi[0] = Math.Max(hi[0], x); hi[1] = Math.Max(hi[1], y); hi[2] = Math.Max(hi[2], z); }
                a.Size = [Math.Round(hi[0] - lo[0], 1), Math.Round(hi[1] - lo[1], 1), Math.Round(hi[2] - lo[2], 1)];
                try { a.Character = PlaceAsset.IsCharacter(mat, parts); } catch { }
                // the hitbox, as the game has it
                var hit = oct.Length > 0 ? Coll.RecordDescs(prm, oct, pid) : [];
                // blocking = tested by the record AND a character-collision bit (word 5 & 0x70)
                var hitParts = parts.Where(p => hit.Contains(p.Desc) && (p.Collision || (p.Words.Length > 5 && (p.Words[5] & Coll.BlockBits) != 0))).ToList();
                a.HitTris = hitParts.Sum(p => p.Idx.Length >= 4 ? LE32.H(p.Idx, 2) / 3 : 0);
                a.Hit = hitParts.Count > 0 ? (hitParts.Any(p => !p.Collision) ? "mesh" : "collision")
                      : hit.Count > 0 ? "none"                                   // tested for camera/arrows only
                      : parts.Any(p => p.Collision) ? "collision"
                      : a.Size.Max() <= 4000 ? "box" : "none";
                all[id] = a;
            }
        }
        var rows = new JsonArray();
        foreach (var a in all.Values.OrderBy(x => BestName(x), StringComparer.OrdinalIgnoreCase))
        {
            string title = a.Helper.Length > 0 ? "" : ModelNames.Title(a.Uses, a.FullMaterials, a.Skeleton);
            var looks = a.Looks.Count > 1 || (a.Skeleton?.Bones.Length ?? 0) > 10 ? ModelNames.Looks(title, a.Looks) : [];
            var lvls = new JsonObject();
            foreach (var (k, v) in a.Levels) lvls[k] = new JsonArray([.. v.Select(x => (JsonNode)x)]);
            rows.Add(new JsonObject
            {
                ["id"] = a.Id, ["name"] = BestName(a),
                ["names"] = new JsonArray([.. a.Names.OrderByDescending(kv => kv.Value).Select(kv => (JsonNode)kv.Key)]),
                ["materials"] = new JsonArray([.. a.Materials.Select(m => (JsonNode)m)]),
                ["size"] = new JsonArray(a.Size[0], a.Size[1], a.Size[2]),
                ["tris"] = a.Helper.Length == 0 && a.SeenTris > 0 ? a.SeenTris : a.Tris, ["passes"] = a.Passes,
                ["solid"] = a.Hit is "mesh" or "collision", ["hit"] = a.Hit, ["hit_tris"] = a.HitTris,
                ["character"] = a.Character, ["helper"] = a.Helper.Length > 0 ? a.Helper : null, ["levels"] = lvls,
                ["title"] = title.Length > 0 ? title : null, ["bones"] = a.Skeleton?.Bones.Length ?? 0, ["model_only"] = a.ModelOnly ? true : null,
                ["looks"] = looks.Count > 0 ? new JsonArray([.. a.Looks.Select((l, i) => (JsonNode)new JsonObject { ["v"] = l.Variant, ["name"] = looks[i] })]) : null,
            });
        }
        var doc = new JsonObject
        {
            ["source"] = "game", ["version"] = Version, ["built"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
            ["levels"] = new JsonArray([.. levels.Select(l => (JsonNode)l.Key)]), ["entries"] = rows,
        };
        Directory.CreateDirectory(assetsDir);
        File.WriteAllText(Path.Combine(assetsDir, FileName), doc.ToJsonString());
        var hits = all.Values.GroupBy(x => x.Hit).ToDictionary(g => g.Key, g => g.Count());
        return $"{all.Count:N0} assets from {levels.Count} levels — hitbox: {hits.GetValueOrDefault("mesh")} own mesh, {hits.GetValueOrDefault("collision")} collision mesh, {hits.GetValueOrDefault("box")} box, {hits.GetValueOrDefault("none")} walk-through";
    }

    /// <summary>What names an asset that does not change from level to level: its materials, its skeleton, its looks.</summary>
    static void Identify(Acc a, GameLevel gl, int prim)
    {
        try
        {
            a.FullMaterials = [.. gl.Pieces(prim).Select(p => p.MaterialName).Where(m => m.Length > 0).Distinct()];
            a.Skeleton = gl.Skeleton(prim);
            a.Looks = gl.Looks(prim);
            a.SeenTris = gl.Seen(prim, a.Looks.Count > 0 ? a.Looks[0].Variant : 0).Sum(p => p.Tris);
        }
        catch { }
    }

    /// <summary>The objects this prim is drawn by here (the menu's copies and a hundred lamps alike: the first few hundred are plenty).</summary>
    static void AddUses(Acc a, GameLevel gl, int prim)
    {
        if (a.Uses.Count < 300) a.Uses.AddRange(gl.Uses(prim).Take(300 - a.Uses.Count));
    }

    /// <summary>Every scene the game ships with props: each level (not its loader) and the menu.</summary>
    static List<KeyValuePair<string, PlaceAsset.Source>> Sources(string gameDir)
    {
        var l = PlaceAsset.ShippedLevels(gameDir)
            .Where(kv => !kv.Key.Contains("loader", StringComparison.OrdinalIgnoreCase))
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).ToList();
        var menu = Path.Combine(gameDir, "Scenes", "frontend.zip");
        if (File.Exists(menu)) l.Add(new("frontend", new PlaceAsset.Source { Zip = menu }));
        return l;
    }

    /// <summary>What an invisible engine shape is for, from its material.</summary>
    static string HelperKind(List<PrmPart> vis)
    {
        var n = string.Join(" ", vis.Select(p => p.Name)).ToLowerInvariant();
        if (n.Contains("insidebound")) return "room volume";
        if (n.Contains("coverbox")) return "hiding spot";
        if (n.Contains("sightblock")) return "sight blocker";
        if (n.Contains("/wc_") || n.Contains("worldcoli")) return "invisible collision";
        return "engine helper";
    }

    static string BestName(Acc a) => a.Names.Count == 0 ? "Prop" : a.Names.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).First().Key;

    // ── the pictures ────────────────────────────────────────────────────────────────────────

    /// <summary>The picture of one look of an asset: the first look's is the asset's own.</summary>
    public static string ThumbName(string id, int variant, int first) => variant == first || variant == 0 ? id : $"{id}v{variant}";

    /// <summary>
    /// A picture for every catalogue entry that has none, drawn from the level it first ships in (each
    /// level read once). Returns how many were drawn.
    /// </summary>
    public static int Thumbs(string gameDir, string assetsDir, Action<string>? progress = null, bool redo = false)
    {
        var rows = Catalogue.Load(assetsDir);
        var levels = Sources(gameDir).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        var dir = ThumbDir(assetsDir);
        Directory.CreateDirectory(dir);
        redo |= !ThumbsCurrent(assetsDir);
        var todo = rows.Where(r => redo || !File.Exists(Path.Combine(dir, r.Id + ".png")))
                       .Select(r => (r, lvl: r.Levels.Keys.FirstOrDefault(levels.ContainsKey)))
                       .Where(t => t.lvl is not null).GroupBy(t => t.lvl!).ToList();
        int done = 0, total = todo.Sum(g => g.Count());
        foreach (var g in todo)
        {
            var lv = GameLevel.Open(levels[g.Key].Zip);
            var texCache = new Dictionary<int, (byte[] Rgba, int W, int H)?>();
            foreach (var (r, _) in g)
            {
                try
                {
                    // an invisible shape is drawn in a flat colour for what it is
                    (byte, byte, byte)? flat = r.Helper switch { "" => null, "invisible collision" => (90, 150, 220), "hiding spot" => (90, 190, 110), "sight blocker" => (200, 150, 70), "room volume" => (150, 120, 200), _ => (160, 160, 160) };
                    int first = r.Looks?.FirstOrDefault()?.Variant ?? 0;
                    foreach (var variant in r.Looks is { Length: > 1 } ls ? ls.Select(l => l.Variant) : [first])
                    {
                        List<Shape> shapes;
                        lock (GameModels.Busy) shapes = Shapes(lv, lv.Seen(r.Levels[g.Key][0], variant), texCache, flat is not null);
                        if (Render(shapes, 160, flat, r.Bones > 10) is { } png) File.WriteAllBytes(Path.Combine(dir, ThumbName(r.Id, variant, first) + ".png"), png);
                    }
                }
                catch { }
                if (++done % 50 == 0) progress?.Invoke($"pictures {done:N0} / {total:N0}…");
            }
        }
        File.WriteAllText(ThumbsStamp(assetsDir), ThumbsVersion.ToString());
        return done;
    }

    /// <summary>One piece to draw: its points, its picture and colour, and (a pass the game BLENDS) how much of it shows at each point.</summary>
    public sealed record Shape(float[] Pos, float[]? Uv, int[] Idx, byte[]? Alpha, (byte[] Rgba, int W, int H)? Tex, (float R, float G, float B) Tint);

    static List<Shape> Shapes(GameLevel lv, List<GamePiece> pieces, Dictionary<int, (byte[] Rgba, int W, int H)?> texCache, bool bare)
    {
        var l = new List<Shape>();
        foreach (var p in pieces)
        {
            var pt = lv.PointsOf(p, null);
            (byte[] Rgba, int W, int H)? t = null;
            if (!bare && p.Txid != 0 && !texCache.TryGetValue(p.Txid, out t))
            {
                t = TexDecode.Decode(lv.Tex, p.Txid);
                if (t is { } full && (full.W > 128 || full.H > 128)) t = Shrink(full.Rgba, full.W, full.H, 128);
                texCache[p.Txid] = t;
            }
            l.Add(new Shape(pt.Pos, pt.Uv, lv.TrisOf(p), !bare && PlaceAsset.RstaInt(lv.Mat, p.Material, "BENA") == 1 ? pt.Alpha : null, t, PlaceAsset.Tint(lv.Mat, p.Material) ?? (1, 1, 1)));
        }
        return l;
    }

    /// <summary>
    /// A small software render of a prop: orthographic, from above and to the side, textured (nearest
    /// texel, cut-out where the texture is see-through), lit from one side. PNG bytes, or null.
    /// A pass whose material BLENDS (RSTA BENA = 1) is drawn last and mixed in by its vertex alpha ×
    /// texture alpha -- a snowy pine's snow shell is opaque white texture whose coverage is the vertex
    /// alpha, and drawn solid it hid the tree in white.
    /// </summary>
    public static byte[]? Render(List<Shape> parts, int size, (byte R, byte G, byte B)? flat = null, bool front = false)
    {
        parts = [.. parts.Where(p => p.Alpha is null), .. parts.Where(p => p.Alpha is not null)];
        var pts = parts.SelectMany(p => Enumerable.Range(0, p.Pos.Length / 3).Select(i => (X: (double)p.Pos[i * 3], Y: (double)p.Pos[i * 3 + 1], Z: (double)p.Pos[i * 3 + 2]))).ToList();
        if (pts.Count < 3) return null;
        double[] lo = [pts.Min(q => q.X), pts.Min(q => q.Y), pts.Min(q => q.Z)], hi = [pts.Max(q => q.X), pts.Max(q => q.Y), pts.Max(q => q.Z)];
        double cx = (lo[0] + hi[0]) / 2, cy = (lo[1] + hi[1]) / 2, cz = (lo[2] + hi[2]) / 2;
        // camera: yaw 35°, pitch 25° (Glacier is Y-up and left-handed: Z mirrored like the editor's view)
        // (a character looks along -Z: from the other side, or you see its back)
        double yaw = (front ? 215 : 35) * Math.PI / 180, pitch = 25 * Math.PI / 180;
        (double X, double Y, double D) View(double x, double y, double z)
        {
            x -= cx; y -= cy; z = -(z - cz);
            double x1 = x * Math.Cos(yaw) - z * Math.Sin(yaw), z1 = x * Math.Sin(yaw) + z * Math.Cos(yaw);
            double y2 = y * Math.Cos(pitch) - z1 * Math.Sin(pitch), z2 = y * Math.Sin(pitch) + z1 * Math.Cos(pitch);
            return (x1, y2, z2);
        }
        var vp = pts.Select(p => View(p.X, p.Y, p.Z)).ToList();
        double ext = Math.Max(vp.Max(v => Math.Abs(v.X)), vp.Max(v => Math.Abs(v.Y))) * 1.08;
        if (ext <= 0) return null;
        double scale = size / 2.0 / ext;
        var rgba = new byte[size * size * 4];
        var zb = new float[size * size];
        Array.Fill(zb, float.MaxValue);
        // light from the upper left, two-sided
        double lx = -0.4, ly = 0.8, lz = -0.45, ll = Math.Sqrt(lx * lx + ly * ly + lz * lz); lx /= ll; ly /= ll; lz /= ll;
        foreach (var p in parts)
        {
            bool mix = p.Alpha is not null;
            var t = p.Tex;
            for (int k = 0; k + 2 < p.Idx.Length; k += 3)
            {
                int i0 = p.Idx[k], i1 = p.Idx[k + 1], i2 = p.Idx[k + 2];
                (double X, double Y, double Z) P(int i) => (p.Pos[i * 3], p.Pos[i * 3 + 1], p.Pos[i * 3 + 2]);
                (double U, double V) T(int i) => p.Uv is { } uv ? (uv[i * 2], uv[i * 2 + 1]) : (0, 0);
                double A(int i) => p.Alpha is { } al ? al[i] / 255.0 : 1;
                var (va0, va1, va2) = (A(i0), A(i1), A(i2));
                var (a, b, c) = (P(i0), P(i1), P(i2));
                double ux = b.X - a.X, uy = b.Y - a.Y, uz = b.Z - a.Z, wx = c.X - a.X, wy = c.Y - a.Y, wz = c.Z - a.Z;
                double nx = uy * wz - uz * wy, ny = uz * wx - ux * wz, nz = ux * wy - uy * wx, nl = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                double shade = nl > 0 ? 0.45 + 0.55 * Math.Abs((nx * lx + ny * ly + nz * lz) / nl) : 0.7;
                var s0 = View(a.X, a.Y, a.Z); var s1 = View(b.X, b.Y, b.Z); var s2 = View(c.X, c.Y, c.Z);
                double X0 = size / 2.0 + s0.X * scale, Y0 = size / 2.0 - s0.Y * scale;
                double X1 = size / 2.0 + s1.X * scale, Y1 = size / 2.0 - s1.Y * scale;
                double X2 = size / 2.0 + s2.X * scale, Y2 = size / 2.0 - s2.Y * scale;
                double area = (X1 - X0) * (Y2 - Y0) - (X2 - X0) * (Y1 - Y0);
                if (Math.Abs(area) < 1e-9) continue;
                var (t0, t1, t2) = (T(i0), T(i1), T(i2));
                int minX = Math.Max(0, (int)Math.Floor(Math.Min(X0, Math.Min(X1, X2)))), maxX = Math.Min(size - 1, (int)Math.Ceiling(Math.Max(X0, Math.Max(X1, X2))));
                int minY = Math.Max(0, (int)Math.Floor(Math.Min(Y0, Math.Min(Y1, Y2)))), maxY = Math.Min(size - 1, (int)Math.Ceiling(Math.Max(Y0, Math.Max(Y1, Y2))));
                for (int y = minY; y <= maxY; y++)
                    for (int x = minX; x <= maxX; x++)
                    {
                        double px = x + 0.5, py = y + 0.5;
                        double w0 = ((X1 - px) * (Y2 - py) - (X2 - px) * (Y1 - py)) / area;
                        double w1 = ((X2 - px) * (Y0 - py) - (X0 - px) * (Y2 - py)) / area;
                        double w2 = 1 - w0 - w1;
                        if (w0 < 0 || w1 < 0 || w2 < 0) continue;
                        float depth = (float)(w0 * s0.D + w1 * s1.D + w2 * s2.D);
                        int at = y * size + x;
                        if (depth >= zb[at]) continue;
                        byte r = flat?.R ?? 170, gg = flat?.G ?? 170, bb = flat?.B ?? 170, al = 255;
                        if (t is { } tt)
                        {
                            double u = w0 * t0.U + w1 * t1.U + w2 * t2.U, v = w0 * t0.V + w1 * t1.V + w2 * t2.V;
                            int tx2 = (int)Math.Floor((u - Math.Floor(u)) * tt.W) % tt.W, ty2 = (int)Math.Floor((v - Math.Floor(v)) * tt.H) % tt.H;
                            int ti = (ty2 * tt.W + tx2) * 4;
                            r = tt.Rgba[ti]; gg = tt.Rgba[ti + 1]; bb = tt.Rgba[ti + 2]; al = tt.Rgba[ti + 3];
                            if (!mix && al < 100) continue;               // cut-out: leaves, fences, cloth edges
                            r = (byte)Math.Min(255, r * p.Tint.R); gg = (byte)Math.Min(255, gg * p.Tint.G); bb = (byte)Math.Min(255, bb * p.Tint.B);
                        }
                        if (mix)
                        {
                            // mixed over what is there, no depth written: snow over bark
                            double mixA = (w0 * va0 + w1 * va1 + w2 * va2) * al / 255.0;
                            if (mixA < 0.03) continue;
                            double sr = r * shade, sg = gg * shade, sb = bb * shade;
                            if (rgba[at * 4 + 3] == 0) { rgba[at * 4] = (byte)Math.Min(255, sr); rgba[at * 4 + 1] = (byte)Math.Min(255, sg); rgba[at * 4 + 2] = (byte)Math.Min(255, sb); rgba[at * 4 + 3] = (byte)Math.Min(255, mixA * 255); }
                            else
                            {
                                rgba[at * 4] = (byte)Math.Min(255, rgba[at * 4] * (1 - mixA) + sr * mixA);
                                rgba[at * 4 + 1] = (byte)Math.Min(255, rgba[at * 4 + 1] * (1 - mixA) + sg * mixA);
                                rgba[at * 4 + 2] = (byte)Math.Min(255, rgba[at * 4 + 2] * (1 - mixA) + sb * mixA);
                            }
                            continue;
                        }
                        zb[at] = depth;
                        rgba[at * 4] = (byte)Math.Min(255, r * shade); rgba[at * 4 + 1] = (byte)Math.Min(255, gg * shade);
                        rgba[at * 4 + 2] = (byte)Math.Min(255, bb * shade); rgba[at * 4 + 3] = 255;
                    }
            }
        }
        return rgba.Where((_, i) => i % 4 == 3).Any(a => a != 0) ? Catalogue.Png(rgba, size, size) : null;
    }

    static (byte[] Rgba, int W, int H) Shrink(byte[] src, int w, int h, int max)
    {
        int f = Math.Max(1, Math.Max(w, h) / max);
        int nw = Math.Max(1, w / f), nh = Math.Max(1, h / f);
        var o = new byte[nw * nh * 4];
        for (int y = 0; y < nh; y++)
            for (int x = 0; x < nw; x++)
                Array.Copy(src, ((y * f) * w + x * f) * 4, o, (y * nw + x) * 4, 4);
        return (o, nw, nh);
    }
}
