using System.IO.Compression;
using System.Numerics;
using System.Text.Json;
using MiniNinjas.Mods;
using MiniNinjas.Overlay.Tpf;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Launcher.Skins;

/// <summary>
/// The ninjas and their weapons, read out of the player's own game, standing the way the game stands them.
/// </summary>
/// <remarks>
/// The geometry is Mod Studio's (<see cref="SubjectsBuild"/>, compiled into the launcher): read once
/// from the level archives and kept in cache/ninjas. Standing: the game's own idle animation, on
/// Hiro's bones -- the other ninjas borrow them, as they do in the studio's Animation tab (their own
/// skeletons are not decoded), which is plenty for a picture.
/// </remarks>
public sealed class NinjaModels
{
    sealed class Part
    {
        public string Slot = "";
        public Vector3[] Pos = [];
        public Vector2[] Uv = [];
        public int[] Idx = [];
        public int[] Bones = [];
        public float[] W = [];
        public string Palette = "";
    }

    readonly List<Part> _parts = [];
    readonly Dictionary<int, DrawMesh> _posed = [];

    /// <summary>The game's own picture for each slot.</summary>
    public readonly Dictionary<string, Rgba> Textures = [];

    /// <summary>What a Texmod pack calls each slot's picture (the hash of the bytes the game uploads).</summary>
    public readonly Dictionary<uint, string> SlotOfHash = [];

    const string Stamp = "ninjas-2";

    /// <summary>Read them (slow the first time: the game's levels are opened; quick afterwards).</summary>
    public static NinjaModels Load(string gamePath, string cacheDir, Action<string>? say = null)
    {
        Directory.CreateDirectory(cacheDir);
        var json = Path.Combine(cacheDir, SubjectsBuild.FileName);
        var stamp = Path.Combine(cacheDir, "made.txt");
        var hashes = Path.Combine(cacheDir, "textures.txt");
        if (!File.Exists(json) || !File.Exists(hashes) || !File.Exists(stamp) || File.ReadAllText(stamp) != Stamp)
        {
            say?.Invoke("Reading the ninjas from your game (only the first time)…");
            SubjectsBuild.Build(gamePath, cacheDir);
            File.WriteAllLines(hashes, HashSlots(gamePath).Select(kv => $"{kv.Key:x8}|{kv.Value}"));
            File.WriteAllText(stamp, Stamp);
        }
        var m = new NinjaModels();
        m.Read(json);
        foreach (var line in File.ReadAllLines(hashes))
            if (line.Split('|') is [var h, var slot] && uint.TryParse(h, System.Globalization.NumberStyles.HexNumber, null, out var hash)) m.SlotOfHash[hash] = slot;
        try { m.Pose(gamePath); }
        catch { m.Bind(); }           // no animation to be had: arms out, but a picture
        return m;
    }

    // ── reading ─────────────────────────────────────────────────────────────────────────────
    void Read(string path)
    {
        using var doc = JsonDocument.Parse(PyStudio.JsonText(path));
        var root = doc.RootElement;
        foreach (var t in root.GetProperty("textures").EnumerateObject())
        {
            var uri = t.Value.GetString() ?? "";
            int comma = uri.IndexOf(',');
            if (comma > 0) try { Textures[t.Name] = Png.Decode(Convert.FromBase64String(uri[(comma + 1)..])); } catch { }
        }
        foreach (var e in root.GetProperty("model").GetProperty("parts").EnumerateArray())
        {
            static float F(JsonElement x) => x.ValueKind == JsonValueKind.Number ? (float)x.GetDouble() : float.NaN;
            var p = new Part { Slot = e.GetProperty("tex").GetString() ?? "" };
            p.Pos = [.. e.GetProperty("verts").EnumerateArray().Select(v => new Vector3(F(v[0]), F(v[1]), F(v[2])))];
            p.Uv = [.. e.GetProperty("uvs").EnumerateArray().Select(v => new Vector2(F(v[0]), F(v[1])))];
            var idx = new List<int>();
            foreach (var x in e.GetProperty("tris").EnumerateArray())
                if (x.ValueKind == JsonValueKind.Array) idx.AddRange(x.EnumerateArray().Select(y => y.GetInt32()));
                else idx.Add(x.GetInt32());
            p.Idx = idx.Any(i => i < 0 || i >= p.Pos.Length) ? [] : [.. idx];
            p.Palette = e.TryGetProperty("pal", out var pal) && pal.ValueKind == JsonValueKind.String ? pal.GetString() ?? "" : "";
            if (p.Palette is "body" or "upper" && e.TryGetProperty("bones", out var bn) && e.TryGetProperty("wts", out var wt)) Weights(p, bn, wt);
            _parts.Add(p);
        }
    }

    /// <summary>The bone weights, as PyStudio.SkinParts reads them (a NaN weight means "rigid on the first bone").</summary>
    static void Weights(Part p, JsonElement bones, JsonElement wts)
    {
        int n = p.Pos.Length;
        p.Bones = new int[n * 4]; p.W = new float[n * 4];
        var bl = bones.EnumerateArray().ToList(); var wl = wts.EnumerateArray().ToList();
        for (int v = 0; v < n && v < bl.Count && v < wl.Count; v++)
        {
            var bb = bl[v].EnumerateArray().ToList(); var ww = wl[v].EnumerateArray().ToList();
            int Slot(int j) => j < bb.Count && bb[j].ValueKind == JsonValueKind.Number ? (int)bb[j].GetDouble() : 0;
            if (ww.Any(x => x.ValueKind != JsonValueKind.Number)) { p.Bones[v * 4] = Slot(0); p.W[v * 4] = 1; continue; }
            float sum = 0;
            for (int j = 0; j < 4 && j < ww.Count; j++)
            {
                double x = ww[j].GetDouble();
                p.Bones[v * 4 + j] = Slot(j);
                p.W[v * 4 + j] = x > 0 ? (float)x : 0;
                sum += p.W[v * 4 + j];
            }
            if (sum > 1e-6f) for (int j = 0; j < 4; j++) p.W[v * 4 + j] /= sum; else p.W[v * 4] = 1;
        }
    }

    /// <summary>Texmod's name for every slot's picture: the hash of its biggest mip as the game uploads it.</summary>
    static Dictionary<uint, string> HashSlots(string gamePath)
    {
        var outp = new Dictionary<uint, string>();
        var want = NinjaParts.Parts.SelectMany(p => p.Slots).Where(ModCompiler.SlotTex.ContainsKey)
                             .GroupBy(s => ModCompiler.SlotTex[s]).ToDictionary(g => g.Key, g => g.First());
        var done = new HashSet<string>();
        var dir = Path.Combine(gamePath, "Scenes", "Locations");
        foreach (var zip in Directory.EnumerateFiles(dir, "*.zip", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            if (done.Count == want.Count) break;
            if (Path.GetFileName(zip).Contains("loader", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using var z = ZipFile.OpenRead(File.Exists(zip + ".ORIG") ? zip + ".ORIG" : zip);
                var e = z.Entries.FirstOrDefault(x => x.FullName.EndsWith(".TEX", StringComparison.OrdinalIgnoreCase));
                if (e is null) continue;
                using var ms = new MemoryStream((int)e.Length);
                using (var s = e.Open()) s.CopyTo(ms);
                var data = ms.ToArray();
                foreach (var t in Tex.Parse(data))
                {
                    if (!want.TryGetValue(t.Name, out var slot) || !done.Add(t.Name)) continue;
                    int len = Math.Max(1, (t.Width + 3) / 4) * Math.Max(1, (t.Height + 3) / 4) * t.BytesPerBlock;
                    int at = t.PixelStart + 4;
                    if (at + len <= data.Length) outp[Crc32.TexmodHash(data.AsSpan(at, len))] = slot;
                }
            }
            catch { }
        }
        return outp;
    }

    // ── standing ────────────────────────────────────────────────────────────────────────────
    void Bind()
    {
        for (int i = 0; i < _parts.Count; i++) _posed[i] = Mesh(_parts[i], _parts[i].Pos);
    }

    static DrawMesh Mesh(Part p, Vector3[] pos)
    {
        // ⚠ the game's world is left-handed: unmirrored, left and right come out swapped
        var d = new DrawMesh { Pos = [.. pos.Select(v => v with { Z = -v.Z })], Uv = p.Uv, Idx = [.. Flip(p.Idx)] };
        d.MakeNormals();
        return d;
    }

    static IEnumerable<int> Flip(int[] idx)
    {
        for (int i = 0; i + 2 < idx.Length; i += 3) { yield return idx[i]; yield return idx[i + 2]; yield return idx[i + 1]; }
    }

    void Pose(string gamePath)
    {
        Bind();
        var dir = Path.Combine(gamePath, "Scenes", "Locations", "C01");
        var zip = Directory.EnumerateFiles(dir, "*.zip").First(f => !Path.GetFileName(f).Contains("loader", StringComparison.OrdinalIgnoreCase));
        if (File.Exists(zip + ".ORIG")) zip += ".ORIG";
        var anm = AnmFile.FromZip(zip);
        byte[] prm;
        using (var z = ZipFile.OpenRead(zip))
        {
            using var s = z.Entries.First(x => x.FullName.EndsWith(".prm", StringComparison.OrdinalIgnoreCase)).Open();
            using var ms = new MemoryStream(); s.CopyTo(ms); prm = ms.ToArray();
        }
        var rig = new HiroRig(prm);
        AnmFile.Clip? Idle(string set)
        {
            if (!anm.Collections.TryGetValue(set, out var list)) return null;
            foreach (var c in list) if (anm.Names[c].EndsWith("/Stand#stand_idle", StringComparison.OrdinalIgnoreCase)) return anm.Decode(c);
            foreach (var c in list) if (anm.Names[c].EndsWith("#stand_idle", StringComparison.OrdinalIgnoreCase)) return anm.Decode(c);
            return null;
        }
        var ninja = Idle("Ninja") ?? throw new InvalidDataException("no idle animation");
        var skin = rig.Skin(ninja, 0);

        // Hiro: his own bones (0-11 are his parts; the rigid ones ride the bone they hang on)
        var refP = new List<Vector3>(); var refB = new List<int[]>(); var refW = new List<float[]>();
        for (int i = 0; i <= 11; i++)
        {
            var p = _parts[i];
            if (p.W.Length == 0 || !rig.SlotMaps.TryGetValue(p.Palette, out var map)) continue;
            var bones = p.Bones.Select(b => map.TryGetValue(b, out int x) ? x : -1).ToArray();
            _posed[i] = Mesh(p, Skin(p.Pos, bones, p.W, skin));
            if (i > 3 || p.Slot != "Hiro") continue;
            for (int v = 0; v < p.Pos.Length; v++)
            {
                if (!float.IsFinite(p.Pos[v].X + p.Pos[v].Y + p.Pos[v].Z)) continue;
                refP.Add(p.Pos[v]); refB.Add(bones[(v * 4)..(v * 4 + 4)]); refW.Add(p.W[(v * 4)..(v * 4 + 4)]);
            }
        }
        // the others, on his bones
        foreach (var (body, extra, set) in new (int, int[], string)[] { (17, [], "Futo"), (18, [29], "Ninja"), (19, [22], "Ninja"), (20, [], "Ninja"), (21, [23], "Ninja") })
            try { Borrow(rig, set == "Ninja" ? skin : rig.Skin(Idle(set) ?? ninja, 0), [body, .. extra], refP, refB, refW); } catch { }
    }

    static Vector3[] Skin(Vector3[] src, int[] bones, float[] w, float[][] skin)
    {
        var dst = new Vector3[src.Length];
        for (int v = 0; v < src.Length; v++)
        {
            var p = src[v]; var o = Vector3.Zero;
            for (int j = 0; j < 4; j++)
            {
                float k = w[v * 4 + j]; int b = bones[v * 4 + j];
                if (k == 0) continue;
                if (b < 0 || b >= skin.Length) { o += k * p; continue; }
                var m = skin[b];
                o += k * new Vector3(m[0] * p.X + m[1] * p.Y + m[2] * p.Z + m[3], m[4] * p.X + m[5] * p.Y + m[6] * p.Z + m[7], m[8] * p.X + m[9] * p.Y + m[10] * p.Z + m[11]);
            }
            dst[v] = o;
        }
        return dst;
    }

    /// <summary>StudioWindow.Anim's TransferRig: fit the ninja onto Hiro's size, take the nearest skin's bones, pose, and keep their own proportions.</summary>
    void Borrow(HiroRig rig, float[][] skin, int[] parts, List<Vector3> refP, List<int[]> refB, List<float[]> refW)
    {
        var hMin = new Vector3(float.MaxValue); var hMax = new Vector3(float.MinValue);
        foreach (var p in refP) { hMin = Vector3.Min(hMin, p); hMax = Vector3.Max(hMax, p); }
        var tMin = new Vector3(float.MaxValue); var tMax = new Vector3(float.MinValue);
        foreach (var v in parts.SelectMany(i => _parts[i].Pos))
            if (float.IsFinite(v.X + v.Y + v.Z)) { tMin = Vector3.Min(tMin, v); tMax = Vector3.Max(tMax, v); }
        var sizeT = Vector3.Max(tMax - tMin, new(1e-3f)); var sizeH = Vector3.Max(hMax - hMin, new(1e-3f));
        Vector3 ToHiro(Vector3 p) => hMin + (p - tMin) / sizeT * sizeH;
        Vector3 FromHiro(Vector3 p) => tMin + (p - hMin) / sizeH * sizeT;
        float neck = rig.BindJoint(4).Y, head = rig.BindJoint(5).Y;

        var fitted = new float[skin.Length][];
        for (int b = 0; b < skin.Length; b++)
        {
            var m = skin[b]; var tb = rig.BindJoint(b);
            var tw = new Vector3(m[0] * tb.X + m[1] * tb.Y + m[2] * tb.Z + m[3], m[4] * tb.X + m[5] * tb.Y + m[6] * tb.Z + m[7], m[8] * tb.X + m[9] * tb.Y + m[10] * tb.Z + m[11]);
            var j0 = FromHiro(tb); var jt = FromHiro(tw);
            var t = jt - new Vector3(m[0] * j0.X + m[1] * j0.Y + m[2] * j0.Z, m[4] * j0.X + m[5] * j0.Y + m[6] * j0.Z, m[8] * j0.X + m[9] * j0.Y + m[10] * j0.Z);
            fitted[b] = [m[0], m[1], m[2], t.X, m[4], m[5], m[6], t.Y, m[8], m[9], m[10], t.Z];
        }
        var P = refP.ToArray();
        foreach (int i in parts)
        {
            var part = _parts[i];
            int n = part.Pos.Length;
            var bones = new int[n * 4]; var w = new float[n * 4];
            Parallel.For(0, n, v =>
            {
                const int K = 6;
                var p = ToHiro(part.Pos[v]);
                Span<float> bd = stackalloc float[K]; Span<int> bi = stackalloc int[K];
                bd.Fill(float.MaxValue); bi.Fill(-1);
                for (int r = 0; r < P.Length; r++)
                {
                    float d = Vector3.DistanceSquared(p, P[r]);
                    if (d >= bd[K - 1]) continue;
                    int at = K - 1;
                    while (at > 0 && bd[at - 1] > d) { bd[at] = bd[at - 1]; bi[at] = bi[at - 1]; at--; }
                    bd[at] = d; bi[at] = r;
                }
                var acc = new Dictionary<int, float>();
                for (int k = 0; k < K; k++)
                {
                    if (bi[k] < 0) continue;
                    float wk = 1f / (bd[k] + 1e-2f);
                    var (rb, rw) = (refB[bi[k]], refW[bi[k]]);
                    for (int j = 0; j < 4; j++) if (rw[j] > 0 && rb[j] >= 0) acc[rb[j]] = acc.GetValueOrDefault(rb[j]) + wk * rw[j];
                }
                if (p.Y > neck && head > neck)              // the head is rigid
                {
                    float hw = Math.Clamp((p.Y - neck) / (head - neck), 0f, 1f), tot = acc.Values.Sum();
                    if (tot > 0) foreach (var key in acc.Keys.ToList()) acc[key] = acc[key] / tot * (1 - hw);
                    acc[5] = acc.GetValueOrDefault(5) + hw;
                }
                var top = acc.OrderByDescending(kv => kv.Value).Take(4).ToList();
                float sum = top.Sum(kv => kv.Value);
                for (int j = 0; j < 4; j++)
                {
                    bones[v * 4 + j] = j < top.Count ? top[j].Key : -1;
                    w[v * 4 + j] = j < top.Count && sum > 0 ? top[j].Value / sum : (j == 0 ? 1 : 0);
                }
            });
            _posed[i] = Mesh(part, Skin(part.Pos, bones, w, fitted));
        }
    }

    // ── handing out ─────────────────────────────────────────────────────────────────────────

    /// <summary>The texture slot one of the model parts wears.</summary>
    public string SlotOf(int part) => part < _parts.Count ? _parts[part].Slot : "";

    /// <summary>One model part standing, wearing <paramref name="tex"/> (the game's own when null).</summary>
    public DrawMesh? Get(int part, Rgba? tex)
    {
        if (!_posed.TryGetValue(part, out var m) || m.Idx.Length == 0) return null;
        return new DrawMesh { Pos = m.Pos, Nrm = m.Nrm, Uv = m.Uv, Idx = m.Idx, Tex = tex ?? Textures.GetValueOrDefault(_parts[part].Slot) };
    }

    /// <summary>A mod's model (its .obj), which sits in the same space as the part it replaces.</summary>
    public static DrawMesh FromObj(string obj, Rgba? tex)
    {
        var (v, t) = MiniNinjas.Mods.Prm.LoadObj(obj);
        (v, t) = MiniNinjas.Mods.Prm.Decimate(v, t, ModCompiler.MaxTris);
        var d = new DrawMesh
        {
            Pos = [.. v.Select(x => new Vector3((float)x.P.X, (float)x.P.Y, -(float)x.P.Z))],
            Uv = [.. v.Select(x => new Vector2((float)x.T.U, 1 - (float)x.T.V))],      // an .obj's v runs up
            Idx = [.. Flip([.. t])], Tex = tex,
        };
        d.MakeNormals();
        return d;
    }

    /// <summary>A left and a right one (the claws) brought together, instead of as far apart as the hands.</summary>
    public static List<DrawMesh> Closer(List<DrawMesh> meshes)
    {
        var pts = meshes.SelectMany(m => m.Idx.Select(i => m.Pos[i])).ToArray();
        if (pts.Length == 0) return meshes;
        float mid = (pts.Min(p => p.X) + pts.Max(p => p.X)) / 2;
        var left = pts.Where(p => p.X < mid).ToArray(); var right = pts.Where(p => p.X >= mid).ToArray();
        if (left.Length == 0 || right.Length == 0) return meshes;
        float gap = right.Min(p => p.X) - left.Max(p => p.X), wide = Math.Max(left.Max(p => p.X) - left.Min(p => p.X), right.Max(p => p.X) - right.Min(p => p.X));
        float move = Math.Max(0, gap - wide * 0.5f) / 2;
        // and both at the same depth and height: one hand hangs in front of the other
        Vector3 Mid(Vector3[] a) => a.Aggregate(Vector3.Zero, (x, y) => x + y) / a.Length;
        var lm = Mid(left); var rm = Mid(right);
        var dl = new Vector3(move, (rm.Y - lm.Y) / 2, (rm.Z - lm.Z) / 2); var dr = new Vector3(-move, (lm.Y - rm.Y) / 2, (lm.Z - rm.Z) / 2);
        return [.. meshes.Select(m => new DrawMesh { Pos = [.. m.Pos.Select(p => p + (p.X < mid ? dl : dr))], Nrm = m.Nrm, Uv = m.Uv, Idx = m.Idx, Tex = m.Tex, Tint = m.Tint })];
    }

    /// <summary>
    /// A weapon laid out to be looked at: its longest side along x, its broad side facing us.
    /// The axes come from the game's own weapon, so every skin of it lies the same way.
    /// </summary>
    public static List<DrawMesh> LayOut(List<DrawMesh> meshes, List<DrawMesh> like)
    {
        var pts = like.SelectMany(m => m.Idx.Select(i => m.Pos[i])).Where(p => float.IsFinite(p.X + p.Y + p.Z)).ToArray();
        if (pts.Length < 3) return meshes;
        var mid = pts.Aggregate(Vector3.Zero, (a, b) => a + b) / pts.Length;
        var c = new double[3, 3];
        foreach (var p in pts)
        {
            var d = p - mid; float[] q = [d.X, d.Y, d.Z];
            for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) c[i, j] += q[i] * q[j];
        }
        Vector3 Top(double[,] m)
        {
            var v = new Vector3(0.6f, 0.7f, 0.5f);
            for (int k = 0; k < 64; k++)
            {
                v = new Vector3((float)(m[0, 0] * v.X + m[0, 1] * v.Y + m[0, 2] * v.Z), (float)(m[1, 0] * v.X + m[1, 1] * v.Y + m[1, 2] * v.Z), (float)(m[2, 0] * v.X + m[2, 1] * v.Y + m[2, 2] * v.Z));
                float l = v.Length(); if (l < 1e-20f) return Vector3.UnitX; v /= l;
            }
            return v;
        }
        var a1 = Top(c);
        double lam = 0; float[] e = [a1.X, a1.Y, a1.Z];
        for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) lam += e[i] * c[i, j] * e[j];
        for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) c[i, j] -= lam * e[i] * e[j];
        var a2 = Top(c); a2 = Vector3.Normalize(a2 - a1 * Vector3.Dot(a1, a2));
        if (a1.Y + 0.3f * a1.X < 0) a1 = -a1;
        if (a2.Y + 0.3f * a2.X < 0) a2 = -a2;
        var a3 = Vector3.Cross(a1, a2);
        return [.. meshes.Select(m =>
        {
            Vector3 T(Vector3 p) => new(Vector3.Dot(p, a1), Vector3.Dot(p, a2), Vector3.Dot(p, a3));
            return new DrawMesh { Pos = [.. m.Pos.Select(p => T(p - mid))], Nrm = [.. m.Nrm.Select(T)], Uv = m.Uv, Idx = m.Idx, Tex = m.Tex, Tint = m.Tint };
        })];
    }
}
