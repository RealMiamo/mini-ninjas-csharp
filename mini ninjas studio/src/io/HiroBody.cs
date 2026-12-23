using System.Numerics;
using MiniNinjas.Mods;

namespace MiniNinjas.Studio.IO;

/// <summary>A ninja who can take a body of someone's own (<see cref="HiroBody"/>).</summary>
/// <param name="Who">The launcher's name for them (<c>changes.characters.&lt;who&gt;</c>).</param>
/// <param name="Targets">The studio's targets a model on which becomes their body (the first: the one read for their skeleton).</param>
/// <param name="Material">Their body's material: what the launcher finds them by in a level.</param>
/// <param name="Picture">Their picture's name, which the look's sheet takes the place of.</param>
/// <param name="Slot">The texture slot of their body's parts (a studio part's group).</param>
/// <param name="Pack">They have a backpack that can stay on (Hiro's scroll).</param>
/// <param name="Ribbon">They have a cloth ribbon drawn with their picture (Hiro's headband): their picture keeps a column of the sheet for it.</param>
/// <param name="Carries">What of theirs is in their own model, which a body of someone's own takes the place of (a hint).</param>
public sealed record BodyNinja(string Who, string Name, string[] Targets, string Material, string Picture, string Slot,
                               bool Pack = false, bool Ribbon = false, string Carries = "");

/// <summary>
/// A model of someone's own as A NINJA'S BODY: put on their skeleton, given their bones' weights, and packed the way the launcher
/// puts a look on them (<see cref="CharacterSkin"/>, the same as the phone game's outfits) -- in every level, moving with every one
/// of their animations.
/// </summary>
/// <remarks>
/// (the author 2026-12-22: "let people add custom models for hiro"; 12-23: "add the ability too add custom models for the rest of the
/// ninjas now". Every ninja's skeleton has Hiro's bone names, give or take a few, so all of this goes for each.)
/// <list type="bullet">
/// <item><b>An FBX with his bones</b> (best: the studio's own export of Hiro, changed in Blender and saved as FBX again) keeps
/// its own weights. It is put where his skeleton is by its bones: the turn, size and place that take the file's bones onto his
/// (whatever the program saved it with: metres or centimetres, Z or Y up).</item>
/// <item><b>Any other model</b> (OBJ, or an FBX without his bones) is placed by hand on the target, and each of its points then
/// follows the bones of the nearest points of his own body.</item>
/// <item>The picture: the model's on the left three quarters of one sheet, his own on the right quarter, so that the cloth
/// ribbon on his head (drawn with his picture) still finds its own.</item>
/// <item>⚠ A mesh counts its corners in 16 bits: more than <see cref="MaxTris"/> triangles are made fewer.</item>
/// </list>
/// </remarks>
static class HiroBody
{
    public const string Who = "hiro";
    public const string Material = "Characters/Ninja/Ninja01_All", Picture = "Characters/Ninja/MiniNinja01";
    /// <summary>Where it goes in a mod.</summary>
    public const string Arc = "assets/characters/hiro.skin";

    /// <summary>
    /// The ninjas, as the levels have them (C02 has them all: their body's material, its picture, their skeleton of Hiro's names).
    /// ⚠ A body of someone's own takes the place of EVERYTHING of theirs but the boat (<see cref="CharacterSwap.Patch"/>): Tora's
    /// claws are in his body's own model, Shun's quiver in his, so a model for them has to bring its own.
    /// </summary>
    public static readonly BodyNinja[] Ninjas =
    [
        new("hiro", "Hiro", ["hirobody", "hiro"], Material, Picture, "Hiro", Pack: true, Ribbon: true),
        new("futo", "Futo", ["futobody"], "Characters/Ninja/Futo_01", "Characters/Ninja/Futo_01", "Futo"),
        new("suzume", "Suzume", ["suzumebody"], "Characters/Ninja/Suzume", "Characters/Ninja/Suzume", "Suzume", Carries: "the sign on Suzume's hat"),
        new("tora", "Tora", ["torabody"], "Characters/Ninja/Tora", "Characters/Ninja/Tora", "Tora", Carries: "Tora's claws"),
        new("kunoichi", "Kunoichi", ["kunoichibody"], "Characters/Ninja/Kunoichi_01", "Characters/Ninja/Kunoichi_01", "Kunoichi"),
        new("shun", "Shun", ["shunbody"], "Characters/Ninja/Sniper", "Characters/Ninja/Sniper_01", "Shun", Carries: "Shun's quiver"),
    ];

    /// <summary>The ninja a model on this target becomes the body of, or null.</summary>
    public static BodyNinja? Of(string target) => Ninjas.FirstOrDefault(n => n.Targets.Contains(target));
    /// <summary>The ninja the launcher calls <paramref name="who"/>, or null.</summary>
    public static BodyNinja? Named(string who) => Ninjas.FirstOrDefault(n => n.Who == who);
    public static bool IsBody(string target) => Of(target) is not null;

    public const int MaxTris = ModCompiler.MaxTris;
    /// <summary>Hiro's sheet: his model's picture on the left three quarters, his own on the right quarter (his ribbon's).</summary>
    const int SheetW = 1024, SheetH = 512;
    /// <summary>Where his own picture is on the sheet (x, y, width, height, 0..1).</summary>
    static readonly float[] Column = [0.75f, 0, 0.25f, 1];
    /// <summary>The others': the model's picture is all of it, as big as theirs is in the game (1024 wide, 512 high).</summary>
    const int WholeW = 1024, WholeH = 512;

    /// <summary>Which of his bones a name is (any case; a program's prefix such as "mixamorig:" or "Armature|" left off), or -1.</summary>
    public static int BoneOf(CharBone[] bones, string name)
    {
        foreach (var n in new[] { name, name[(name.LastIndexOfAny([':', '|']) + 1)..] })
        {
            int at = Array.FindIndex(bones, b => string.Equals(b.Name, n, StringComparison.OrdinalIgnoreCase));
            if (at >= 0) return at;
        }
        return -1;
    }

    static Vector3 Mirror(Vector3 v) => new(v.X, v.Y, -v.Z);

    // ── an FBX onto his skeleton ────────────────────────────────────────────────────────────

    /// <summary>
    /// A file's model in his space. <see cref="Bones"/>/<see cref="Weights"/>: four of his bones a point (null when it was not
    /// made on his bones; a point with nothing is all zero). <see cref="Off"/>: how far the file's bones are from his on average
    /// after the fit (cm).
    /// </summary>
    /// <param name="Joints">Where its own skeleton has each of his bones (x, y, z per bone of his; NaN where it has none): what
    /// <see cref="AutoRig.Retarget"/> fits onto his.</param>
    public sealed record Placed(float[] Pos, int[]? Bones, float[]? Weights, int Matched, float Off, string[] NotHis, float[]? Joints = null);

    public static Placed FromFbx(FbxRead.Model m, CharBone[] hiro)
    {
        int n = m.Pos.Length / 3;
        var pos = new float[m.Pos.Length];
        // its bones by his names, or by the names other programs give them (Mixamo, Blender, Unreal, 3ds Max)
        var map = hiro.Length == 0 ? [.. m.Bones.Select(_ => -1)] : AutoRig.MapBones([.. m.Bones.Select(b => (b.Name, b.Parent))], hiro);
        var pairs = Enumerable.Range(0, map.Length).Where(b => map[b] >= 0).ToList();
        if (pairs.Count < 4 || m.VertBones is null || m.VertWeights is null)
        {
            // not made on his bones: as the file has it, its z turned over (the game is left-handed; that also keeps the triangles' fronts)
            for (int i = 0; i < n; i++) (pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2]) = (m.Pos[i * 3], m.Pos[i * 3 + 1], -m.Pos[i * 3 + 2]);
            return new(pos, null, null, pairs.Count, 0, []);
        }
        // put where he is by the bones of the body and legs (its arms may be held another way: a T against his A)
        string[] trunk = ["PELVIS", "SPINE", "SPINE_1", "NECK", "HEAD", "LEFT_THIGH", "RIGHT_THIGH", "LEFT_CALF", "RIGHT_CALF", "LEFT_FOOT", "RIGHT_FOOT"];
        var by = pairs.Where(b => trunk.Contains(hiro[map[b]].Name)).ToList();
        if (by.Count < 4) by = pairs;
        var a = by.Select(b => m.Bones[b].At).ToArray();
        var g = by.Select(b => Mirror(hiro[map[b]].World.Translation)).ToArray();
        var (s, q, t) = Similarity(a, g);
        float off = MathF.Sqrt(Enumerable.Range(0, a.Length).Average(i => Vector3.DistanceSquared(Vector3.Transform(a[i], q) * s + t, g[i])));
        for (int i = 0; i < n; i++)
        {
            var p = Vector3.Transform(new Vector3(m.Pos[i * 3], m.Pos[i * 3 + 1], m.Pos[i * 3 + 2]), q) * s + t;
            (pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2]) = (p.X, p.Y, -p.Z);
        }
        // its joints, in the same space: of the bones it gives one of his, the one nearest its root
        var joints = Enumerable.Repeat(float.NaN, hiro.Length * 3).ToArray();
        int Depth(int b) { int d = 0; while (b >= 0 && d < 256) { b = m.Bones[b].Parent; d++; } return d; }
        foreach (var grp in pairs.GroupBy(b => map[b]))
        {
            var j = Vector3.Transform(m.Bones[grp.MinBy(Depth)].At, q) * s + t;
            (joints[grp.Key * 3], joints[grp.Key * 3 + 1], joints[grp.Key * 3 + 2]) = (j.X, j.Y, -j.Z);
        }
        // a bone of the file's that he does not have: its nearest parent that he has
        var to = new int[map.Length];
        for (int b = 0; b < map.Length; b++)
        {
            int at = b, guard = 0;
            while (at >= 0 && map[at] < 0 && guard++ < 256) at = m.Bones[at].Parent;
            to[b] = at >= 0 && map[at] >= 0 ? map[at] : -1;
        }
        var bones = new int[n * 4]; var w = new float[n * 4];
        var notHis = new HashSet<string>();
        for (int i = 0; i < n; i++)
        {
            var acc = new Dictionary<int, float>();
            for (int k = 0; k < 4; k++)
            {
                float ww = m.VertWeights[i * 4 + k]; int fb = m.VertBones[i * 4 + k];
                if (ww <= 0 || fb < 0 || fb >= to.Length) continue;
                if (map[fb] < 0) notHis.Add(m.Bones[fb].Name);
                if (to[fb] >= 0) acc[to[fb]] = acc.GetValueOrDefault(to[fb]) + ww;
            }
            Put(bones, w, i, acc);
        }
        return new(pos, bones, w, pairs.Count, off, [.. notHis.Order()], joints);
    }

    /// <summary>A point's four strongest bones, adding up to one (none: all zero).</summary>
    static void Put(int[] bones, float[] w, int i, Dictionary<int, float> acc)
    {
        var top = acc.Where(x => x.Value > 1e-4f).OrderByDescending(x => x.Value).Take(4).ToList();
        float sum = top.Sum(x => x.Value);
        for (int k = 0; k < 4; k++)
        {
            bones[i * 4 + k] = k < top.Count ? top[k].Key : top.Count > 0 ? top[0].Key : 0;
            w[i * 4 + k] = k < top.Count && sum > 0 ? top[k].Value / sum : 0;
        }
    }

    /// <summary>The turn, size and place that take points <paramref name="a"/> nearest onto <paramref name="b"/> (Horn's quaternion way).</summary>
    public static (float S, Quaternion Q, Vector3 T) Similarity(Vector3[] a, Vector3[] b)
    {
        var ca = Vector3.Zero; var cb = Vector3.Zero;
        for (int i = 0; i < a.Length; i++) { ca += a[i]; cb += b[i]; }
        ca /= a.Length; cb /= b.Length;
        double xx = 0, xy = 0, xz = 0, yx = 0, yy = 0, yz = 0, zx = 0, zy = 0, zz = 0;
        for (int i = 0; i < a.Length; i++)
        {
            var p = a[i] - ca; var r = b[i] - cb;
            xx += p.X * r.X; xy += p.X * r.Y; xz += p.X * r.Z;
            yx += p.Y * r.X; yy += p.Y * r.Y; yz += p.Y * r.Z;
            zx += p.Z * r.X; zy += p.Z * r.Y; zz += p.Z * r.Z;
        }
        var nm = new double[4, 4]
        {
            { xx + yy + zz, yz - zy, zx - xz, xy - yx },
            { yz - zy, xx - yy - zz, xy + yx, zx + xz },
            { zx - xz, xy + yx, -xx + yy - zz, yz + zy },
            { xy - yx, zx + xz, yz + zy, -xx - yy + zz },
        };
        var (vals, vecs) = Eigen(nm);
        int best = 0;
        for (int k = 1; k < 4; k++) if (vals[k] > vals[best]) best = k;
        var q = Quaternion.Normalize(new Quaternion((float)vecs[1, best], (float)vecs[2, best], (float)vecs[3, best], (float)vecs[0, best]));
        double num = 0, den = 0;
        for (int i = 0; i < a.Length; i++)
        {
            var p = a[i] - ca;
            num += Vector3.Dot(Vector3.Transform(p, q), b[i] - cb);
            den += p.LengthSquared();
        }
        float s = den > 1e-12 ? (float)(num / den) : 1f;
        return (s, q, cb - Vector3.Transform(ca, q) * s);
    }

    /// <summary>Eigenvalues and eigenvectors (columns) of a symmetric matrix, by Jacobi's turns.</summary>
    static (double[] Vals, double[,] Vecs) Eigen(double[,] m)
    {
        int n = m.GetLength(0);
        var a = (double[,])m.Clone();
        var v = new double[n, n];
        for (int i = 0; i < n; i++) v[i, i] = 1;
        for (int sweep = 0; sweep < 64; sweep++)
        {
            double off = 0;
            for (int p = 0; p < n; p++) for (int q = p + 1; q < n; q++) off += a[p, q] * a[p, q];
            if (off < 1e-22) break;
            for (int p = 0; p < n; p++)
                for (int q = p + 1; q < n; q++)
                {
                    if (Math.Abs(a[p, q]) < 1e-30) continue;
                    double theta = (a[q, q] - a[p, p]) / (2 * a[p, q]);
                    double t = Math.Sign(theta) / (Math.Abs(theta) + Math.Sqrt(theta * theta + 1));
                    if (theta == 0) t = 1;
                    double c = 1 / Math.Sqrt(t * t + 1), s = t * c;
                    for (int k = 0; k < n; k++)
                    {
                        double akp = a[k, p], akq = a[k, q];
                        a[k, p] = c * akp - s * akq; a[k, q] = s * akp + c * akq;
                    }
                    for (int k = 0; k < n; k++)
                    {
                        double apk = a[p, k], aqk = a[q, k];
                        a[p, k] = c * apk - s * aqk; a[q, k] = s * apk + c * aqk;
                    }
                    for (int k = 0; k < n; k++)
                    {
                        double vkp = v[k, p], vkq = v[k, q];
                        v[k, p] = c * vkp - s * vkq; v[k, q] = s * vkp + c * vkq;
                    }
                }
        }
        return ([.. Enumerable.Range(0, n).Select(i => a[i, i])], v);
    }

    // ── his weights for a model without its own ─────────────────────────────────────────────

    /// <summary>
    /// The points his own body is made of, with their bones: where the weights of a model without its own come from. A face's
    /// bones and the eyes' are the head's (a nose that winks would be no good).
    /// </summary>
    /// <param name="slot">The texture slot of their body's parts (<see cref="BodyNinja.Slot"/>).</param>
    public static (Vector3[] P, int[] B, float[] W) Source(ModelData hiro, string slot = "Hiro")
    {
        int head = Array.FindIndex(hiro.Bones, b => b.Name == "HEAD");
        var face = hiro.Bones.Select((b, i) => head >= 0 && (b.Name.StartsWith("fa_", StringComparison.OrdinalIgnoreCase) || b.Name.Contains("EYE", StringComparison.OrdinalIgnoreCase)) ? head : i).ToArray();
        var p = new List<Vector3>(); var bs = new List<int>(); var ws = new List<float>();
        foreach (var part in hiro.Parts.Where(x => x.Texture == slot && x.Bones is not null && x.Weights is not null))
            for (int i = 0; i < part.Pos.Length / 3; i++)
            {
                p.Add(new(part.Pos[i * 3], part.Pos[i * 3 + 1], part.Pos[i * 3 + 2]));
                for (int k = 0; k < 4; k++) { int b = part.Bones![i * 4 + k]; bs.Add(b >= 0 && b < face.Length ? face[b] : 0); ws.Add(part.Weights![i * 4 + k]); }
            }
        return ([.. p], [.. bs], [.. ws]);
    }

    /// <summary>
    /// Each point (all, or only those with no weight yet) follows the bones of the six nearest points of his body, the nearer
    /// the more.
    /// </summary>
    public static void CopyWeights(float[] pos, int[] bones, float[] w, (Vector3[] P, int[] B, float[] W) src, bool onlyEmpty)
    {
        if (src.P.Length == 0) return;
        const int K = 6;
        int n = pos.Length / 3;
        Parallel.For(0, n, i =>
        {
            if (onlyEmpty && w[i * 4] > 0) return;
            var p = new Vector3(pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2]);
            Span<int> near = stackalloc int[K]; Span<float> dist = stackalloc float[K];
            near.Fill(-1); dist.Fill(float.MaxValue);
            for (int j = 0; j < src.P.Length; j++)
            {
                float d = Vector3.DistanceSquared(p, src.P[j]);
                if (d >= dist[K - 1]) continue;
                int at = K - 1;
                while (at > 0 && dist[at - 1] > d) { dist[at] = dist[at - 1]; near[at] = near[at - 1]; at--; }
                dist[at] = d; near[at] = j;
            }
            var acc = new Dictionary<int, float>();
            for (int k = 0; k < K; k++)
            {
                if (near[k] < 0) continue;
                float f = 1f / (dist[k] + 1f);
                for (int c = 0; c < 4; c++) { float ww = src.W[near[k] * 4 + c]; if (ww > 0) acc[src.B[near[k] * 4 + c]] = acc.GetValueOrDefault(src.B[near[k] * 4 + c]) + f * ww; }
            }
            Put(bones, w, i, acc);
        });
    }

    // ── several pictures as one ─────────────────────────────────────────────────────────────

    /// <summary>
    /// One picture for a model whose materials wear several (or only colours): each in its own square of a sheet, the UVs moved
    /// into it (as the file has them: origin bottom left). One picture for everything: kept as it is.
    /// </summary>
    public static (float[]? Uv, Rgba? Picture) OnePicture(FbxRead.Model m, Func<byte[], Rgba?> decode)
    {
        int n = m.Pos.Length / 3;
        var matOf = new int[n]; Array.Fill(matOf, -1);
        for (int t = 0; t < m.TriMaterial.Length; t++)
            for (int k = 0; k < 3; k++) matOf[m.Idx[t * 3 + k]] = m.TriMaterial[t];
        var used = matOf.Distinct().Order().ToList();
        var pics = new Dictionary<int, Rgba?>();
        foreach (int mat in used)
        {
            var md = mat >= 0 && mat < m.Materials.Count ? m.Materials[mat] : null;
            Rgba? img = null;
            if (md?.Picture is { } bytes) try { img = decode(bytes); } catch { img = null; }
            pics[mat] = img;
        }
        // each material's UVs: a picture repeated along a model (a sword's wrapping: UVs past 1) is put in its square repeated
        // as often, since one sheet can't repeat a part of itself
        var span = new Dictionary<int, (float U0, float Tu, float V0, float Tv)>();
        foreach (int mat in used)
        {
            float ulo = float.MaxValue, uhi = float.MinValue, vlo = float.MaxValue, vhi = float.MinValue;
            if (m.Uv is not null)
                for (int i = 0; i < n; i++)
                    if (matOf[i] == mat) { ulo = MathF.Min(ulo, m.Uv[i * 2]); uhi = MathF.Max(uhi, m.Uv[i * 2]); vlo = MathF.Min(vlo, m.Uv[i * 2 + 1]); vhi = MathF.Max(vhi, m.Uv[i * 2 + 1]); }
            if (ulo > uhi) { span[mat] = (0, 1, 0, 1); continue; }
            float u0 = MathF.Floor(ulo + 0.02f), v0 = MathF.Floor(vlo + 0.02f);
            span[mat] = (u0, Math.Clamp(MathF.Ceiling(uhi - 0.02f) - u0, 1, 8), v0, Math.Clamp(MathF.Ceiling(vhi - 0.02f) - v0, 1, 8));
        }
        bool plain = span.Values.All(s => s == (0, 1, 0, 1));
        // one picture (or none at all) and UVs: as the file has them
        var withPic = used.Where(x => pics[x] is not null).ToList();
        if (used.Count == 1 && m.Uv is not null && pics[used[0]] is not null && plain) return (m.Uv, pics[used[0]]);
        if (withPic.Count == 0 && used.All(x => x < 0)) return (m.Uv, null);
        if (withPic.Count == used.Count && m.Uv is not null && plain && withPic.Select(x => m.Materials[x].Picture).Distinct(ByteArrays.Instance).Count() == 1)
            return (m.Uv, pics[withPic[0]]);

        int count = used.Count, cols = (int)Math.Ceiling(Math.Sqrt(count)), rows = (count + cols - 1) / cols;
        int cell = Math.Clamp(2048 / Math.Max(cols, rows), 64, 1024);
        var sheet = new Rgba(cols * cell, rows * cell);
        var cellOf = new Dictionary<int, (int X, int Y)>();
        for (int c = 0; c < used.Count; c++)
        {
            int mat = used[c]; var (cx, cy) = (c % cols, c / cols);
            cellOf[mat] = (cx, cy);
            var img = pics[mat];
            var colour = mat >= 0 && mat < m.Materials.Count ? m.Materials[mat].Colour : new Vector3(0.8f);
            var (su0, stu, sv0, stv) = span[mat];
            var fill = img is null ? null : (stu, stv) == (1, 1) ? img.Resize(cell, cell) : Repeated(img, cell, su0, stu, sv0, stv);
            for (int y = 0; y < cell; y++)
                for (int x = 0; x < cell; x++)
                {
                    int o = ((cy * cell + y) * sheet.Width + cx * cell + x) * 4;
                    if (fill is not null) Array.Copy(fill.Pixels, (y * cell + x) * 4, sheet.Pixels, o, 4);
                    else { sheet.Pixels[o] = (byte)(Math.Clamp(colour.X, 0, 1) * 255); sheet.Pixels[o + 1] = (byte)(Math.Clamp(colour.Y, 0, 1) * 255); sheet.Pixels[o + 2] = (byte)(Math.Clamp(colour.Z, 0, 1) * 255); sheet.Pixels[o + 3] = 255; }
                }
        }
        var uv = new float[n * 2];
        for (int i = 0; i < n; i++)
        {
            var (cx, cy) = cellOf[matOf[i]];
            bool own = m.Uv is not null && pics[matOf[i]] is not null;
            var (u0, tu, v0, tv) = span[matOf[i]];
            float u = own ? Math.Clamp((m.Uv![i * 2] - u0) / tu, 0, 1) : 0.5f, down = own ? Math.Clamp((v0 + tv - m.Uv![i * 2 + 1]) / tv, 0, 1) : 0.5f;
            // (a little in from the square's edge, so the next one never bleeds in)
            const float pad = 0.01f;
            u = pad + u * (1 - 2 * pad); down = pad + down * (1 - 2 * pad);
            uv[i * 2] = (cx + u) / cols;
            uv[i * 2 + 1] = 1 - (cy + down) / rows;
        }
        return (uv, sheet);
    }

    /// <summary>A picture repeated over UVs <paramref name="u0"/>..+<paramref name="tu"/> by <paramref name="v0"/>..+<paramref name="tv"/>, in a square.</summary>
    static Rgba Repeated(Rgba img, int cell, float u0, float tu, float v0, float tv)
    {
        var o = new Rgba(cell, cell);
        for (int y = 0; y < cell; y++)
        {
            float v = v0 + tv - (y + 0.5f) / cell * tv;
            int sy = Math.Clamp((int)((1 - (v - MathF.Floor(v))) * img.Height), 0, img.Height - 1);
            for (int x = 0; x < cell; x++)
            {
                float u = u0 + (x + 0.5f) / cell * tu;
                int sx = Math.Clamp((int)((u - MathF.Floor(u)) * img.Width), 0, img.Width - 1);
                Array.Copy(img.Pixels, (sy * img.Width + sx) * 4, o.Pixels, (y * cell + x) * 4, 4);
            }
        }
        return o;
    }

    sealed class ByteArrays : IEqualityComparer<byte[]?>
    {
        public static readonly ByteArrays Instance = new();
        public bool Equals(byte[]? x, byte[]? y) => ReferenceEquals(x, y) || (x is not null && y is not null && x.AsSpan().SequenceEqual(y));
        public int GetHashCode(byte[]? b) => b is null ? 0 : b.Length;
    }

    // ── packed for the launcher ─────────────────────────────────────────────────────────────

    /// <summary>
    /// The look the launcher puts on Hiro (the one under, for him).
    /// </summary>
    public static CharacterSkin Skin(float[] pos, int[] idx, float[]? uv, Rgba? picture, int[] bones, float[] w, CharBone[] hiro, Rgba his,
                                     bool keepPack, bool ribbon, out string note) =>
        Skin(Ninjas[0], pos, idx, uv, picture, bones, w, hiro, his, keepPack, ribbon, out note);

    /// <summary>
    /// The look the launcher puts on a ninja. Points in their space (the target's), UVs as the file has them (origin bottom left),
    /// four of their bones a point with weights adding up to one.
    /// </summary>
    /// <param name="hiro">Their skeleton.</param>
    /// <param name="his">Their own picture, for a ninja with a ribbon (<see cref="BodyNinja.Ribbon"/>: on the sheet's right column, which it is drawn with).</param>
    /// <param name="keepPack">Their backpack stays on (<see cref="BodyNinja.Pack"/>).</param>
    /// <param name="ribbon">Their cloth ribbon stays on (<see cref="BodyNinja.Ribbon"/>).</param>
    public static CharacterSkin Skin(BodyNinja who, float[] pos, int[] idx, float[]? uv, Rgba? picture, int[] bones, float[] w, CharBone[] hiro, Rgba? his,
                                     bool keepPack, bool ribbon, out string note)
    {
        // (the part of the sheet the model's picture is on, across: Hiro's left three quarters, the others' all of it)
        float across = who.Ribbon ? Column[0] : 1;
        note = "";
        if (idx.Length / 3 > MaxTris || pos.Length / 3 >= 65535)
        {
            int before = idx.Length / 3;
            (pos, idx, uv, bones, w) = Fewer(pos, idx, uv, bones, w);
            note = $"{before:N0} triangles made {idx.Length / 3:N0} (the game takes {MaxTris:N0} at most)";
        }
        int n = pos.Length / 3;
        var nrm = Normals(pos, idx);
        var tan = Tangents(pos, idx, uv, nrm);
        var pts = new byte[n * 52];
        for (int i = 0; i < n; i++)
        {
            var d = pts.AsSpan(i * 52, 52);
            BitConverter.TryWriteBytes(d, pos[i * 3]); BitConverter.TryWriteBytes(d[4..], pos[i * 3 + 1]); BitConverter.TryWriteBytes(d[8..], pos[i * 3 + 2]);
            var by = Enumerable.Range(0, 4).Select(k => (B: bones[i * 4 + k], W: w[i * 4 + k])).Where(x => x.W > 0 && x.B >= 0 && x.B < hiro.Length).OrderByDescending(x => x.W).ToList();
            if (by.Count == 0) by.Add((Math.Max(0, Array.FindIndex(hiro, b => b.Name == "PELVIS")), 1));
            float sum = by.Sum(x => x.W);
            for (int k = 0; k < 4; k++)
            {
                if (k < 3) BitConverter.TryWriteBytes(d[(12 + k * 4)..], k < by.Count ? by[k].W / sum : 0f);
                d[24 + k] = (byte)(k < by.Count ? by[k].B : by[0].B);
            }
            Character.PutDir(d[28..], nrm[i]);
            d[32] = d[33] = d[34] = d[35] = 0xff;
            float u = uv is null ? 0.5f : Math.Clamp(uv[i * 2], 0, 1), v = uv is null ? 0.5f : Math.Clamp(uv[i * 2 + 1], 0, 1);
            BitConverter.TryWriteBytes(d[36..], u * across);
            BitConverter.TryWriteBytes(d[40..], 1 - v);
            Character.PutDir(d[44..], tan[i]);
            Character.PutDir(d[48..], Vector3.Cross(nrm[i], tan[i]));
        }
        Rgba sheet;
        if (who.Ribbon)
        {
            sheet = new Rgba(SheetW, SheetH);
            int left = (int)(SheetW * Column[0]);
            var body = (picture ?? Grey()).Resize(left, SheetH);
            var own = (his ?? new Rgba(4, 4)).Resize(SheetW - left, SheetH);
            for (int y = 0; y < SheetH; y++)
            {
                Array.Copy(body.Pixels, y * left * 4, sheet.Pixels, y * SheetW * 4, left * 4);
                Array.Copy(own.Pixels, y * own.Width * 4, sheet.Pixels, (y * SheetW + left) * 4, own.Width * 4);
            }
        }
        else
        {
            // (a copy: Resize gives back the very picture when it is that size already, and the line under writes in it)
            var body = (picture ?? Grey()).Resize(WholeW, WholeH);
            sheet = new Rgba(WholeW, WholeH);
            body.Pixels.CopyTo(sheet.Pixels, 0);
        }
        for (int i = 3; i < sheet.Pixels.Length; i += 4) sheet.Pixels[i] = 255;       // (a ninja's material has no see-through)
        return new CharacterSkin
        {
            Material = who.Material, PictureName = who.Picture, Keep = who.Pack && keepPack ? ["Scroll"] : [],
            Own = who.Ribbon ? Column : null, NoTie = who.Ribbon && !ribbon, Fine = true,
            Bones = [.. hiro.Select(b => b.Name)], Points = pts, Triangles = idx, Picture = sheet,
        };
    }

    static Rgba Grey()
    {
        var g = new Rgba(4, 4);
        for (int i = 0; i < g.Pixels.Length; i += 4) { g.Pixels[i] = g.Pixels[i + 1] = g.Pixels[i + 2] = 170; g.Pixels[i + 3] = 255; }
        return g;
    }

    /// <summary>Normals the game's way (its front is the clockwise side), smooth where points stand in the same place (a UV seam).</summary>
    public static Vector3[] Normals(float[] pos, int[] idx)
    {
        int n = pos.Length / 3;
        Vector3 P(int i) => new(pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2]);
        var same = new Dictionary<Vector3, int>();
        var group = new int[n];
        for (int i = 0; i < n; i++) { var p = P(i); if (!same.TryGetValue(p, out int g)) same[p] = g = same.Count; group[i] = g; }
        var acc = new Vector3[same.Count];
        for (int t = 0; t + 2 < idx.Length; t += 3)
        {
            var f = Vector3.Cross(P(idx[t + 2]) - P(idx[t]), P(idx[t + 1]) - P(idx[t]));
            acc[group[idx[t]]] += f; acc[group[idx[t + 1]]] += f; acc[group[idx[t + 2]]] += f;
        }
        var o = new Vector3[n];
        for (int i = 0; i < n; i++) o[i] = acc[group[i]].LengthSquared() > 1e-12f ? Vector3.Normalize(acc[group[i]]) : Vector3.UnitY;
        return o;
    }

    static Vector3[] Tangents(float[] pos, int[] idx, float[]? uv, Vector3[] nrm)
    {
        int n = nrm.Length;
        var t = new Vector3[n];
        if (uv is not null)
            for (int k = 0; k + 2 < idx.Length; k += 3)
            {
                int a = idx[k], b = idx[k + 1], c = idx[k + 2];
                var e1 = new Vector3(pos[b * 3] - pos[a * 3], pos[b * 3 + 1] - pos[a * 3 + 1], pos[b * 3 + 2] - pos[a * 3 + 2]);
                var e2 = new Vector3(pos[c * 3] - pos[a * 3], pos[c * 3 + 1] - pos[a * 3 + 1], pos[c * 3 + 2] - pos[a * 3 + 2]);
                float du1 = uv[b * 2] - uv[a * 2], dv1 = uv[b * 2 + 1] - uv[a * 2 + 1], du2 = uv[c * 2] - uv[a * 2], dv2 = uv[c * 2 + 1] - uv[a * 2 + 1];
                float r = du1 * dv2 - du2 * dv1;
                if (MathF.Abs(r) < 1e-12f) continue;
                var dir = (e1 * dv2 - e2 * dv1) / r;
                t[a] += dir; t[b] += dir; t[c] += dir;
            }
        for (int i = 0; i < n; i++)
        {
            var d = t[i] - nrm[i] * Vector3.Dot(nrm[i], t[i]);
            if (d.LengthSquared() < 1e-10f) d = Vector3.Cross(nrm[i], MathF.Abs(nrm[i].Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX);
            t[i] = Vector3.Normalize(d);
        }
        return t;
    }

    /// <summary>Fewer triangles: points that fall in one cell of a grid become one (finer grids first), their weights shared.</summary>
    static (float[], int[], float[]?, int[], float[]) Fewer(float[] pos, int[] idx, float[]? uv, int[] bones, float[] w)
    {
        int n = pos.Length / 3;
        var lo = new Vector3(float.MaxValue); var hi = new Vector3(float.MinValue);
        for (int i = 0; i < n; i++) { var p = new Vector3(pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2]); lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p); }
        float span = MathF.Max(MathF.Max(hi.X - lo.X, hi.Y - lo.Y), MathF.Max(hi.Z - lo.Z, 1e-3f));
        for (int g = 256; g >= 8; g = (int)(g * 0.85f))
        {
            float cell = span / g;
            var cells = new Dictionary<(int, int, int), int>();
            var remap = new int[n];
            for (int i = 0; i < n; i++)
            {
                var key = ((int)((pos[i * 3] - lo.X) / cell), (int)((pos[i * 3 + 1] - lo.Y) / cell), (int)((pos[i * 3 + 2] - lo.Z) / cell));
                if (!cells.TryGetValue(key, out int c)) cells[key] = c = cells.Count;
                remap[i] = c;
            }
            var tris = new List<int>(); var seen = new HashSet<(int, int, int)>();
            for (int k = 0; k + 2 < idx.Length; k += 3)
            {
                int a = remap[idx[k]], b = remap[idx[k + 1]], c = remap[idx[k + 2]];
                if (a == b || b == c || a == c) continue;
                int[] s = [a, b, c]; Array.Sort(s);
                if (!seen.Add((s[0], s[1], s[2]))) continue;
                tris.Add(a); tris.Add(b); tris.Add(c);
            }
            if (tris.Count / 3 > MaxTris || cells.Count >= 65535) continue;
            int m = cells.Count;
            var np = new float[m * 3]; var cnt = new int[m]; var nuv = uv is null ? null : new float[m * 2];
            var acc = new Dictionary<int, float>[m];
            for (int i = 0; i < n; i++)
            {
                int c = remap[i];
                np[c * 3] += pos[i * 3]; np[c * 3 + 1] += pos[i * 3 + 1]; np[c * 3 + 2] += pos[i * 3 + 2];
                if (cnt[c]++ == 0 && nuv is not null) { nuv[c * 2] = uv![i * 2]; nuv[c * 2 + 1] = uv[i * 2 + 1]; }
                var d = acc[c] ??= [];
                for (int k = 0; k < 4; k++) if (w[i * 4 + k] > 0) d[bones[i * 4 + k]] = d.GetValueOrDefault(bones[i * 4 + k]) + w[i * 4 + k];
            }
            var nb = new int[m * 4]; var nw = new float[m * 4];
            for (int c = 0; c < m; c++)
            {
                for (int k = 0; k < 3; k++) np[c * 3 + k] /= cnt[c];
                Put(nb, nw, c, acc[c] ?? []);
            }
            return (np, [.. tris], nuv, nb, nw);
        }
        throw new InvalidOperationException($"the model could not be made small enough for the game ({MaxTris:N0} triangles)");
    }
}
