using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using MiniNinjas.Mods;

namespace MiniNinjas.Studio.IO;

/// <summary>One mesh of a game model, as its description chunk says it: which vertices, which triangles, which material.</summary>
sealed class GamePiece
{
    public int Desc, Vertex, Index, Count, Stride, Material;
    /// <summary>An effect keeps one copy of its points per animation frame in the same chunk (word 11); 1 for everything else.</summary>
    public int Frames = 1;
    public string MaterialName = "";
    public int Txid;
    public int Variant, Lod;
    /// <summary>A piece that hangs on ONE bone (a blade, a helmet): that bone, else -1.</summary>
    public int RigidBone = -1;

    public string Short => MaterialName.Split('/')[^1];
    public int Tris;
}

/// <summary>One mesh of a model ready to draw or export: points in the game's own space (Y up, left-handed, centimetres).</summary>
/// <param name="Alpha">per point 0..1, for a piece the game blends by it (snow over bark), else null</param>
/// <param name="Bones">four bones per point, with <paramref name="Weights"/>; null for a model with no skeleton</param>
sealed record ModelPart(string Name, string Material, float[] Pos, float[] Nrm, float[]? Uv, int[] Idx, float[]? Alpha,
                        byte[]? Png, string Texture, bool SeeThrough, int[]? Bones, float[]? Weights);

/// <summary>A model ready to draw or export: its pieces, and its skeleton when the game gives it one.</summary>
sealed record ModelData(string Name, List<ModelPart> Parts, CharBone[] Bones)
{
    public int Tris => Parts.Sum(p => p.Idx.Length / 3);
}

/// <summary>One mesh of an archive as Model Studio lists it.</summary>
sealed record ArchiveMesh(string Name, string Material, int Prim, int Vertex, int Index, int Verts, int Tris, int Bones, bool Textured, bool Hidden, string Note);

/// <summary>
/// One level archive read for its models: exact pieces, names, skeletons, pictures.
/// </summary>
/// <remarks>
/// (the author 2026-12-15: "can you find the names for the unamed meshes? and get their texture".) The archive
/// browser used to GUESS which index chunk belongs to a vertex chunk, and over the 22 levels it paired
/// 5,270 meshes with someone else's triangles and left out 15,000 it could not pair. Nothing is guessed
/// here: prim header → its list → description (word 10 → sidecar: points, vertex chunk, index chunk;
/// word 4 high = material; word 3 = variant and level of detail).
/// <para>
/// ⚠ A VERTEX CHUNK IS PADDED TO 16 BYTES, so count × 52 can end 4, 8 or 12 short of it. Prm.StrideOf
/// only knows 0 and 8, which drops every other skinned piece (the Panda has none left). It is not
/// changed there: an asset's ID is the hash of the pieces that reader returns, and projects keep IDs.
/// </para>
/// <para>
/// NAMES. A model's own object is usually named for nothing ("Ground", "Object27"); the object it hangs
/// in is the real one ("Mushroom_Oyster", "Cat", "Hammer_Futo_01").
/// </para>
/// </remarks>
sealed class GameLevel
{
    public readonly string Zip;
    public string Stem => Path.GetFileNameWithoutExtension(Zip.EndsWith(".ORIG", StringComparison.OrdinalIgnoreCase) ? Zip[..^5] : Zip);

    byte[]? _prm, _mat, _tex;
    public byte[] Prm => _prm ??= Read(".prm");
    public byte[] Mat => _mat ??= Read(".mat");
    public byte[] Tex => _tex ??= Read(".tex");

    readonly LevelFile? _file;
    GameLevel(string zip, LevelFile? file = null) { Zip = zip; _file = file; }

    /// <summary>The same, over an archive that is already read (the catalogue reads every level once).</summary>
    public static GameLevel Of(string zip, LevelFile file) => new(zip, file) { _prm = file.Get(".prm"), _mat = file.Get(".mat") };

    static readonly object Gate = new();
    static readonly List<(GameLevel Lv, DateTime When)> Recent = [];

    /// <summary>The archive, kept while it is one of the last three used (a level is 100 MB and more).</summary>
    public static GameLevel Open(string zip)
    {
        var when = File.GetLastWriteTimeUtc(zip);
        lock (Gate)
        {
            int i = Recent.FindIndex(r => r.Lv.Zip.Equals(zip, StringComparison.OrdinalIgnoreCase) && r.When == when);
            var lv = i >= 0 ? Recent[i].Lv : new GameLevel(zip);
            if (i >= 0) Recent.RemoveAt(i);
            Recent.Insert(0, (lv, when));
            if (Recent.Count > 3) Recent.RemoveRange(3, Recent.Count - 3);
            return lv;
        }
    }

    /// <summary>Let go of the levels kept for the next time.</summary>
    public static void Forget() { lock (Gate) Recent.Clear(); }

    byte[] Read(string ext)
    {
        using var z = ZipFile.OpenRead(Zip);
        var e = z.Entries.First(n => n.FullName.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
        using var s = e.Open();
        var ms = new MemoryStream((int)e.Length);
        s.CopyTo(ms);
        return ms.ToArray();
    }

    // ── pieces ─────────────────────────────────────────────────────────────────────────────

    (int Toc, int Num)? _toc;
    (int Toc, int Num) Toc => _toc ??= IO.Prm.Toc(Prm);
    int Size(int c) => (int)LE32.U(Prm, Toc.Toc + c * 16 + 4);
    uint Word(int c, int w) => LE32.U(Prm, (int)LE32.U(Prm, Toc.Toc + c * 16) + w * 4);
    bool Has(int c, int bytes) => c > 0 && c < Toc.Num && Size(c) >= bytes && (long)LE32.U(Prm, Toc.Toc + c * 16) + Size(c) <= Prm.Length;

    readonly Dictionary<int, (string Name, int Txid)> _mats = [];
    (string Name, int Txid) Material(int m) =>
        _mats.TryGetValue(m, out var v) ? v : _mats[m] = (IO.Mat.Name(Mat, m), IO.Mat.DiffuseTxid(Mat, m) ?? 0);

    /// <summary>Every mesh of a prim, as its descriptions say.</summary>
    public List<GamePiece> Pieces(int prim)
    {
        var outl = new List<GamePiece>();
        if (!Has(prim, 64) || Word(prim, 0) != IO.Prm.PrimMagic) return outl;
        int n = (int)Word(prim, 5), list = (int)Word(prim, 6);
        if (n is <= 0 or > 400 || !Has(list, 4)) return outl;
        for (int k = 0; k < Math.Min(n, Size(list) / 4); k++)
            if (Piece((int)Word(list, k)) is { } p) outl.Add(p);
        return outl;
    }

    GamePiece? Piece(int desc)
    {
        if (!Has(desc, 64) || Size(desc) != 64 || Word(desc, 0) >> 16 != IO.Prm.DescMagicHi) return null;
        int rec = (int)Word(desc, 10);
        if (!Has(rec, 4)) return null;
        int side = (int)Word(rec, 0);
        if (!Has(side, 16)) return null;
        int count = (int)Word(side, 0), vertex = (int)Word(side, 1), index = (int)Word(side, 3);
        if (count is <= 0 or > 100000 || !Has(vertex, count * 12) || !Has(index, 4)) return null;
        int frames = Math.Max(1, (int)Word(desc, 11));
        if (frames > 4096) frames = 1;
        int stride = StrideOf(Size(vertex), count, ref frames);
        if (stride == 0) return null;
        var m = Material((int)(Word(desc, 4) >> 16));
        uint w3 = Word(desc, 3);
        return new GamePiece
        {
            Desc = desc, Vertex = vertex, Index = index, Count = count, Stride = stride, Frames = frames,
            Material = (int)(Word(desc, 4) >> 16), MaterialName = m.Name, Txid = m.Txid,
            Variant = (int)(w3 >> 24), Lod = (int)(w3 >> 16 & 0xFF), Tris = LE32.H(Prm, (int)LE32.U(Prm, Toc.Toc + index * 16) + 2) / 3,
            // ⚠ a rigid piece of a skeleton has no bones per point: its description's word 14 says ONE, and
            // word 15 IS the bone (on a skinned piece word 15 is a chunk). Its points are in the model's space.
            RigidBone = stride != 52 && Word(desc, 14) == 1 && Word(desc, 15) < 200 ? (int)Word(desc, 15) : -1,
        };
    }

    static int StrideOf(int size, int count, ref int frames)
    {
        int Fit(int f)
        {
            int best = 0, pad = 16;
            foreach (var st in new[] { 52, 40, 36 })
            {
                long p = size - (long)st * count * f;
                if (p >= 0 && p < pad) { best = st; pad = (int)p; }
            }
            return best;
        }
        int s = Fit(frames);
        if (s == 0 && frames > 1) { s = Fit(1); if (s != 0) frames = 1; }
        return s;
    }

    List<int>? _prims;
    /// <summary>Every prim header of the level.</summary>
    public List<int> Prims
    {
        get
        {
            if (_prims is not null) return _prims;
            var l = new List<int>();
            for (int i = 1; i < Toc.Num; i++) if (Size(i) == 64 && Word(i, 0) == IO.Prm.PrimMagic) l.Add(i);
            return _prims = l;
        }
    }

    readonly Dictionary<int, Character?> _skeletons = [];
    /// <summary>A prim's skeleton, or null when it has none.</summary>
    public Character? Skeleton(int prim)
    {
        lock (_skeletons)
        {
            if (_skeletons.TryGetValue(prim, out var c)) return c;
            try { c = Character.At(Prm, Mat, prim); } catch { c = null; }
            return _skeletons[prim] = c;
        }
    }

    /// <summary>
    /// Which bone each number in THIS level's animations stands for (<see cref="Character.Route"/>), for a skeleton that may
    /// have been read from another level; null when nobody here has these bones.
    /// </summary>
    /// <remarks>⚠ The numbers of the body (up to 67) are the same in every level; those of the face, a cape or a beard are
    /// dealt out anew in each, so a table from one level moves the wrong face bones with another level's clips.</remarks>
    public byte[]? RouteOf(CharBone[] bones) =>
        Prims.Select(Skeleton).FirstOrDefault(c => c is not null && c.Bones.Length == bones.Length && c.Bones.Zip(bones).All(x => x.First.Name == x.Second.Name && x.First.Parent == x.Second.Parent))?.Route;

    Dictionary<int, (Character C, CharMesh M)>? _owners;
    /// <summary>Which skeleton draws a vertex chunk (the one with the most bones when several do).</summary>
    public (Character C, CharMesh M)? OwnerOf(int vertex)
    {
        if (_owners is null)
        {
            var d = new Dictionary<int, (Character C, CharMesh M)>();
            foreach (var p in Prims)
                if (Skeleton(p) is { } c)
                    foreach (var m in c.Meshes)
                        if (!d.TryGetValue(m.Vertex, out var have) || have.C.Bones.Length < c.Bones.Length) d[m.Vertex] = (c, m);
            _owners = d;
        }
        return _owners.TryGetValue(vertex, out var o) ? o : null;
    }

    // ── names ──────────────────────────────────────────────────────────────────────────────

    /// <summary>One placement of a prim: the object that draws it, the object that one hangs in, and how many drawn things hang there.</summary>
    public readonly record struct Use(string Own, string Parent, int Kids);

    Dictionary<int, List<Use>>? _uses;
    static readonly List<Use> NoUse = [];

    public List<Use> Uses(int prim)
    {
        if (_uses is null)
        {
            var d = new Dictionary<int, List<Use>>();
            try
            {
                var lv = _file ?? new LevelFile();
                if (_file is null) foreach (var ext in new[] { ".prp", ".gms", ".buf" }) { lv.Order.Add("x" + ext); lv.Blobs["x" + ext] = Read(ext); }
                var ins = lv.ParsedPrp().Ins;
                var objs = SceneGraph.Walk(ins);
                var (gms, _) = SceneGraph.GmsDecompress(lv.Get(".gms"));
                var ents = Breakables.Entities(lv, gms);
                string NameOf(int obj) => ents.TryGetValue(obj - 1, out var e) ? e.Name.Split('!')[^1] : "";
                var drawn = new List<(int Prim, SceneGraph.Obj Rec)>();
                foreach (var (_, i, pid) in Bounds.Blocks(ins))
                    if (pid > 0 && SceneGraph.OwnerObject(objs, i) is { } rec) drawn.Add(((int)pid, rec));
                var kids = drawn.GroupBy(x => x.Rec.Parent).ToDictionary(g => g.Key, g => g.Select(x => x.Rec.Index).Distinct().Count());
                foreach (var (p, rec) in drawn)
                {
                    if (!d.TryGetValue(p, out var l)) d[p] = l = [];
                    l.Add(new Use(NameOf(rec.Index), NameOf(rec.Parent), kids.GetValueOrDefault(rec.Parent, 1)));
                }
            }
            catch (Exception e) { LastError = e.Message; }
            _uses = d;
        }
        return _uses.TryGetValue(prim, out var u) ? u : NoUse;
    }

    public string LastError = "";

    /// <summary>What a prim is called, in words an artist would know.</summary>
    public string Title(int prim) =>
        ModelNames.Title(Uses(prim), [.. Pieces(prim).Select(p => p.MaterialName)], Skeleton(prim));

    // ── geometry ───────────────────────────────────────────────────────────────────────────

    public sealed record Points(float[] Pos, float[] Nrm, float[]? Uv, byte[] Alpha, int[]? Bones, float[]? Weights);

    /// <summary>
    /// Where a piece's points start: an animated effect is its points again for every frame, and the one to show is the
    /// biggest (a glow dome starts as a single point and grows).
    /// </summary>
    int FrameOf(GamePiece p)
    {
        int o = (int)LE32.U(Prm, Toc.Toc + p.Vertex * 16), best = o;
        if (p.Frames <= 1) return o;
        float big = -1;
        for (int f = 0; f < p.Frames; f++)
        {
            int at = o + f * p.Count * p.Stride;
            var lo = new Vector3(float.MaxValue); var hi = new Vector3(float.MinValue);
            for (int i = 0; i < p.Count; i++)
            {
                var v = new Vector3(LE32.F(Prm, at + i * p.Stride), LE32.F(Prm, at + i * p.Stride + 4), LE32.F(Prm, at + i * p.Stride + 8));
                lo = Vector3.Min(lo, v); hi = Vector3.Max(hi, v);
            }
            float size = (hi - lo).Length();
            if (size > big && size < 1e6f) (big, best) = (size, at);      // (a tie: the first)
        }
        return best;
    }

    /// <summary>A piece's points (an effect: the frame it is biggest in, <see cref="FrameOf"/>).</summary>
    public Points PointsOf(GamePiece p, Character? c)
    {
        int o = FrameOf(p), n = p.Count;
        var pos = new float[n * 3]; var nrm = new float[n * 3]; var uv = new float[n * 2]; var alpha = new byte[n];
        // skinned 52: normal @28, colour @32, uv @36; 40: normal @12, colour @16, uv @20; 36: no normal found, uv @20
        int nOff = p.Stride == 52 ? 28 : p.Stride == 40 ? 12 : -1, aOff = p.Stride == 52 ? 35 : 19, uOff = p.Stride == 52 ? 36 : 20;
        for (int i = 0; i < n; i++)
        {
            int at = o + i * p.Stride;
            for (int k = 0; k < 3; k++) pos[i * 3 + k] = LE32.F(Prm, at + k * 4);
            if (nOff >= 0)
            {
                var d = Character.Dir(Prm.AsSpan(at + nOff, 4));
                d = d.LengthSquared() > 1e-6f ? Vector3.Normalize(d) : Vector3.UnitY;
                (nrm[i * 3], nrm[i * 3 + 1], nrm[i * 3 + 2]) = (d.X, d.Y, d.Z);
            }
            uv[i * 2] = LE32.F(Prm, at + uOff); uv[i * 2 + 1] = LE32.F(Prm, at + uOff + 4);
            alpha[i] = Prm[at + aOff];
        }
        if (uv.Any(x => !float.IsFinite(x) || MathF.Abs(x) > 1e5f)) for (int i = 0; i < uv.Length; i++) if (!float.IsFinite(uv[i]) || MathF.Abs(uv[i]) > 1e5f) uv[i] = 0;
        int[]? bones = null; float[]? w = null;
        if (c is not null)
        {
            bones = new int[n * 4]; w = new float[n * 4];
            var mine = c.Meshes.FirstOrDefault(m => m.Object == p.Desc);
            if (p.Stride == 52 && mine is not null)
            {
                var (vs, _) = Character.Points(Prm, mine);
                for (int i = 0; i < n && i < vs.Length; i++)
                    for (int k = 0; k < 4; k++) { bones[i * 4 + k] = vs[i][k].Bone; w[i * 4 + k] = vs[i][k].W; }
                Normalize(bones, w);
            }
            else
            {
                int b = p.RigidBone >= 0 && p.RigidBone < c.Bones.Length ? p.RigidBone : Math.Min(1, c.Bones.Length - 1);
                for (int i = 0; i < n; i++) { bones[i * 4] = b; w[i * 4] = 1; }
            }
        }
        return new Points(pos, nOff >= 0 ? nrm : [], uv, alpha, bones, w);
    }

    /// <summary>Weights that add up to 1; a point nothing holds follows its first bone.</summary>
    public static void Normalize(int[] bones, float[] w)
    {
        for (int i = 0; i < w.Length; i += 4)
        {
            float sum = w[i] + w[i + 1] + w[i + 2] + w[i + 3];
            if (!(sum > 1e-4f)) { (w[i], w[i + 1], w[i + 2], w[i + 3]) = (1, 0, 0, 0); continue; }
            for (int k = 0; k < 4; k++) w[i + k] /= sum;
        }
    }

    /// <summary>A piece's triangles, without broken or empty ones.</summary>
    public int[] TrisOf(GamePiece p)
    {
        int o = (int)LE32.U(Prm, Toc.Toc + p.Index * 16), n = Math.Min(LE32.H(Prm, o + 2), (Size(p.Index) - 4) / 2);
        var outl = new List<int>(n);
        for (int i = 0; i + 2 < n; i += 3)
        {
            int a = LE32.H(Prm, o + 4 + i * 2), b = LE32.H(Prm, o + 6 + i * 2), c = LE32.H(Prm, o + 8 + i * 2);
            if (a >= p.Count || b >= p.Count || c >= p.Count || a == b || b == c || a == c) continue;
            outl.Add(a); outl.Add(b); outl.Add(c);
        }
        return [.. outl];
    }

    // ── pictures ───────────────────────────────────────────────────────────────────────────

    readonly Dictionary<(int, bool, (float, float, float)?), (byte[]? Png, string Name)> _pics = [];

    /// <summary>
    /// A material's picture as a PNG, and its name: in the colour the game gives it (<see cref="PlaceAsset.Tint"/>),
    /// and without see-through parts when the material is opaque (its alpha is something else).
    /// </summary>
    public (byte[]? Png, string Name) Picture(int txid, int material, bool seeThrough)
    {
        if (txid == 0) return (null, "");
        var tint = PlaceAsset.Tint(Mat, material);
        lock (_pics)
        {
            if (_pics.TryGetValue((txid, seeThrough, tint), out var have)) return have;
            (byte[]?, string) r = (null, "");
            if (TexDecode.Index(Tex).TryGetValue(txid, out var t))
            {
                var rgba = TexDecode.Pixels(Tex, t, seeThrough ? true : null);
                if (!seeThrough) for (int i = 3; i < rgba.Length; i += 4) rgba[i] = 255;
                if (tint is { } c)
                    for (int i = 0; i < rgba.Length; i += 4)
                    {
                        rgba[i] = (byte)Math.Min(255, rgba[i] * c.R + 0.5f); rgba[i + 1] = (byte)Math.Min(255, rgba[i + 1] * c.G + 0.5f); rgba[i + 2] = (byte)Math.Min(255, rgba[i + 2] * c.B + 0.5f);
                    }
                // a coloured copy goes by its material: the four bombs share one picture's name
                r = (Catalogue.Png(rgba, t.W, t.H), tint is null ? t.Name : IO.Mat.Name(Mat, material));
            }
            return _pics[(txid, seeThrough, tint)] = r;
        }
    }

    // ── a whole model ──────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The pieces you see when you stand next to it: one look, the nearest level of detail, without the
    /// blob shadow, the hit flash and the invisible shapes.
    /// </summary>
    public List<GamePiece> Seen(int prim, int variant)
    {
        var all = Pieces(prim);
        var near = Nearest(all.Where(p => p.Variant == 0 || p.Variant == variant || variant == 0 && all.All(q => q.Variant != 0)));
        var seen = near.Where(p => !ModelNames.Unseen(p.MaterialName)).ToList();
        return seen.Count > 0 ? seen : near;
    }

    /// <summary>Word 3's third byte is WHICH distances a piece is drawn at, one bit each; bit 0 is next to it.</summary>
    static List<GamePiece> Nearest(IEnumerable<GamePiece> pieces)
    {
        var l = pieces.ToList();
        for (int bit = 0; bit < 8; bit++)
        {
            var at = l.Where(p => (p.Lod >> bit & 1) != 0).ToList();
            if (at.Count > 0) return at;
        }
        return l;
    }

    /// <summary>
    /// The looks worth showing (a rabbit is white, grey or brown; a ninja has a hat or not), each with its
    /// materials, biggest piece first: each different, none of them the glow or fade copies the game
    /// flashes over a body. Named by <see cref="ModelNames.Looks"/>.
    /// </summary>
    public List<(int Variant, string[] Materials)> Looks(int prim)
    {
        var outl = new List<(int, string[])>(); var seen = new HashSet<string>();
        var variants = Pieces(prim).Select(p => p.Variant).Where(v => v > 0).Distinct().Order().ToList();
        string[] Mats(int v) => [.. Seen(prim, v).OrderByDescending(p => p.Count).Select(p => p.Short)];
        foreach (var v in variants)
        {
            var ps = Seen(prim, v).Where(p => p.Variant == v).ToList();
            if (ps.Count == 0 || ps.All(p => ModelNames.Unseen(p.MaterialName) || ModelNames.FlashCopy(p.MaterialName))) continue;
            if (seen.Add(string.Join("|", ps.Select(p => p.MaterialName + ":" + Hash(p)).Order()))) outl.Add((v, Mats(v)));
        }
        if (outl.Count == 0) outl.Add((variants.FirstOrDefault(), Mats(variants.FirstOrDefault())));
        return outl;
    }

    string Hash(GamePiece p)
    {
        int o = (int)LE32.U(Prm, Toc.Toc + p.Vertex * 16);
        return Convert.ToHexString(SHA1.HashData(Prm.AsSpan(o, p.Count * p.Stride)))[..12];
    }

    /// <summary>Pieces known by what they are made of (as PlaceAsset.PartsId is for the ones that reader knows).</summary>
    public string PiecesId(List<GamePiece> ps) =>
        Convert.ToHexString(SHA1.HashData(System.Text.Encoding.ASCII.GetBytes(string.Join("|", ps.Select(Hash))))).ToLowerInvariant()[..16];

    public double[] SizeOf(List<GamePiece> ps)
    {
        float[] lo = [1e30f, 1e30f, 1e30f], hi = [-1e30f, -1e30f, -1e30f];
        foreach (var p in ps)
        {
            var q = PointsOf(p, null).Pos;
            for (int i = 0; i < q.Length; i++) { lo[i % 3] = Math.Min(lo[i % 3], q[i]); hi[i % 3] = Math.Max(hi[i % 3], q[i]); }
        }
        return [Math.Round(hi[0] - lo[0], 1), Math.Round(hi[1] - lo[1], 1), Math.Round(hi[2] - lo[2], 1)];
    }

    /// <summary>A prim as a model: the pieces you see in one look, or just one mesh of it (<paramref name="vertex"/>).</summary>
    public ModelData Model(int prim, int variant, string name, int? vertex = null)
    {
        var skel = Skeleton(prim);
        var ps = vertex is { } v ? [.. Pieces(prim).Where(p => p.Vertex == v).OrderBy(p => ModelNames.Unseen(p.MaterialName) || ModelNames.FlashCopy(p.MaterialName)).Take(1)] : Seen(prim, variant);
        var parts = new List<ModelPart>(); var used = new HashSet<string>();
        foreach (var p in ps)
        {
            var idx = TrisOf(p);
            if (idx.Length == 0) continue;
            var pt = PointsOf(p, skel);
            bool clear = Catalogue.Transparent(Mat, p.Material);
            var (png, tex) = Picture(p.Txid, p.Material, clear);
            float[]? alpha = null;
            if (PlaceAsset.RstaInt(Mat, p.Material, "BENA") == 1 && pt.Alpha.Any(a => a != 255)) alpha = [.. pt.Alpha.Select(a => a / 255f)];
            var label = ModelNames.Material(p.MaterialName);
            if (label.Length == 0) label = "Part";
            if (!used.Add(label)) { int k = 2; while (!used.Add($"{label} {k}")) k++; label = $"{label} {k}"; }
            parts.Add(new ModelPart(label, p.Short, pt.Pos, pt.Nrm.Length > 0 ? pt.Nrm : FaceNormals(pt.Pos, idx), pt.Uv, idx, alpha, png, tex, clear, pt.Bones, pt.Weights));
        }
        return new ModelData(name, parts, skel?.Bones ?? []);
    }

    /// <summary>Smooth normals from the triangles (a left-handed space: the front is the clockwise side).</summary>
    public static float[] FaceNormals(float[] pos, int[] idx)
    {
        var n = new Vector3[pos.Length / 3];
        Vector3 P(int i) => new(pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2]);
        for (int i = 0; i + 2 < idx.Length; i += 3)
        {
            var f = Vector3.Cross(P(idx[i + 2]) - P(idx[i]), P(idx[i + 1]) - P(idx[i]));
            n[idx[i]] += f; n[idx[i + 1]] += f; n[idx[i + 2]] += f;
        }
        var o = new float[pos.Length];
        for (int i = 0; i < n.Length; i++)
        {
            var d = n[i].LengthSquared() > 1e-12f ? Vector3.Normalize(n[i]) : Vector3.UnitY;
            (o[i * 3], o[i * 3 + 1], o[i * 3 + 2]) = (d.X, d.Y, d.Z);
        }
        return o;
    }

    // ── the archive's list ─────────────────────────────────────────────────────────────────

    List<ArchiveMesh>? _list;

    /// <summary>Every mesh of the level by name: what it is, its material, whether it has a texture. Shapes you never see and meshes nothing uses come last.</summary>
    public List<ArchiveMesh> Meshes()
    {
        if (_list is not null) return _list;
        var seen = new HashSet<int>(); var rows = new List<(int Rank, ArchiveMesh M)>();
        foreach (var prim in Prims)
        {
            var ps = Pieces(prim);
            if (ps.Count == 0) continue;
            string? title = null;
            // the plain skin of a mesh before its glow copy: that is the one whose texture you want to see
            foreach (var p in ps.OrderBy(p => ModelNames.Unseen(p.MaterialName) || ModelNames.FlashCopy(p.MaterialName)))
            {
                if (!seen.Add(p.Vertex)) continue;
                title ??= Title(prim);
                bool hidden = ModelNames.Unseen(p.MaterialName);
                rows.Add((hidden ? 1 : 0, new ArchiveMesh(title, ModelNames.Material(p.MaterialName), prim, p.Vertex, p.Index, p.Count, p.Tris,
                    Skeleton(prim)?.Bones.Length ?? 0, p.Txid != 0, hidden, hidden ? "never seen in the game" : p.Frames > 1 ? $"effect, {p.Frames} frames" : (p.Lod & 1) == 0 ? "drawn from afar" : "")));
            }
        }
        return _list = [.. rows.OrderBy(r => r.Rank).ThenBy(r => r.M.Name, StringComparer.OrdinalIgnoreCase).ThenByDescending(r => r.M.Tris).Select(r => r.M)];
    }
}

/// <summary>What Model Studio and the exporter ask for: a catalogue asset, an archive's mesh, or a ninja's target -- as one <see cref="ModelData"/>.</summary>
static class GameModels
{
    /// <summary>Where the levels are: the game folder's, as they shipped; the menu's scene; then archives imported earlier that the game folder lacks.</summary>
    public static Dictionary<string, string> Levels(string? gameDir, string assetsDir)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (stem, s) in PlaceAsset.ShippedLevels(gameDir, assetsDir)) d[stem] = s.Zip;
        if (!string.IsNullOrEmpty(gameDir))
        {
            var menu = Path.Combine(gameDir, "Scenes", "frontend.zip");
            if (File.Exists(menu)) d["frontend"] = File.Exists(menu + ".ORIG") ? menu + ".ORIG" : menu;
        }
        return d;
    }

    /// <summary>Hold this to read a level: the viewport, an export and the catalogue's pictures may all want the same one at once.</summary>
    public static readonly object Busy = new();

    /// <summary>One mesh of an archive.</summary>
    public static ModelData Mesh(string zip, ArchiveMesh m)
    {
        lock (Busy) return GameLevel.Open(zip).Model(m.Prim, 0, m.Name, m.Vertex);
    }

    /// <summary>Every mesh of an archive, by name.</summary>
    public static List<ArchiveMesh> Meshes(string zip) { lock (Busy) return GameLevel.Open(zip).Meshes(); }

    /// <summary>Parts the viewport has (a prop from outside the game), with no skeleton.</summary>
    public static ModelData FromParts(string name, List<MeshPart> parts)
    {
        var used = new HashSet<string>();
        string Label(string g) { var b = g.Length > 0 ? g : "Part"; var n = b; for (int k = 2; !used.Add(n); k++) n = $"{b} {k}"; return n; }
        return new ModelData(name, [.. parts.Select(p => { var l = Label(p.Group); return new ModelPart(l, l, p.Pos, GameLevel.FaceNormals(p.Pos, p.Idx), p.Uv, p.Idx, p.Alpha, p.Png, l, p.Cut, null, null); })], []);
    }

    /// <summary>A catalogue asset in one look (0: its first).</summary>
    public static ModelData Asset(Dictionary<string, string> levels, Catalogue.Entry e, int variant, string name)
    {
        if (variant == 0) variant = e.Looks?.FirstOrDefault()?.Variant ?? 0;
        // the level already open first: a batch from one level then reads it once
        lock (Busy)
        foreach (var (stem, prims) in e.Levels)
        {
            if (prims.Length == 0 || !levels.TryGetValue(stem, out var zip)) continue;
            var m = GameLevel.Open(zip).Model(prims[0], variant, name);
            if (m.Parts.Count > 0) return m;
        }
        throw new InvalidOperationException("none of the levels that ship it are in the game folder");
    }

    /// <summary>The level an asset is read from, to put a batch in an order that opens each level once.</summary>
    public static string LevelOf(Dictionary<string, string> levels, Catalogue.Entry e) => e.Levels.Keys.FirstOrDefault(levels.ContainsKey) ?? "";

    // ── the ninjas' targets ────────────────────────────────────────────────────────────────

    /// <summary>
    /// A ninja's target (a whole ninja, or one piece of gear) on the game's own skeleton, with its own
    /// pictures or the ones put on it here.
    /// </summary>
    /// <remarks>
    /// The target's points come from chunks the recipe names (SubjectsBuild), so a point's bones are read
    /// from the same chunk: it is drawn by a real character whose mesh says which bone each number means.
    /// A RIGID piece (Hiro's sword, his back rope) is drawn by nobody's skeleton in that place: it follows
    /// the bone it was placed by -- the one standing where the recipe's placement puts it, else the one
    /// his slot map names.
    /// </remarks>
    /// <param name="sides">Slots drawn non-mirrored (<see cref="Unmirror"/>): their parts are cut down the middle to wear a sheet.</param>
    public static ModelData? Target(string assetsDir, Dictionary<string, string> levels, PyTarget t, IReadOnlyDictionary<string, byte[]>? custom = null,
                                    IReadOnlySet<string>? sides = null)
    {
        lock (Busy) return ReadTarget(assetsDir, levels, t, custom, sides);
    }

    static ModelData? ReadTarget(string assetsDir, Dictionary<string, string> levels, PyTarget t, IReadOnlyDictionary<string, byte[]>? custom,
                                 IReadOnlySet<string>? sides)
    {
        var meshes = PyStudio.TargetParts(assetsDir, t);
        if (meshes is null) return null;
        var recipe = SubjectsBuild.Recipe()["parts"]!.AsArray();
        var order = t.Parts.OrderBy(x => x).ToList();
        var src = new List<(MeshPart Mesh, JsonObject Rec, GameLevel? Lv, List<(int Chunk, int Local)> Where, (Character C, CharMesh M)? Own)>();
        for (int k = 0; k < meshes.Count && k < order.Count; k++)
        {
            var rec = recipe[order[k]]!.AsObject();
            GameLevel? lv = null; var where = new List<(int, int)>(); (Character, CharMesh)? own = null;
            if (rec["level"]?.ToString() is { } code && LevelZip(levels, code) is { } zip)
            {
                lv = GameLevel.Open(zip);
                int stride = rec["stride"] is JsonNode sn ? (int)sn.GetValue<double>() : 52;
                var flat = new List<(int, int)>();
                foreach (var c in rec["chunks"]!.AsArray())
                {
                    int ch = (int)c!.GetValue<double>();
                    var (toc, num) = Prm.Toc(lv.Prm);
                    int n = ch < num ? (int)LE32.U(lv.Prm, toc + ch * 16 + 4) / stride : 0;
                    for (int i = 0; i < n; i++) flat.Add((ch, i));
                    own ??= lv.OwnerOf(ch);
                }
                where = rec["idx"] is JsonArray ix ? [.. ix.Select(i => (int)i!.GetValue<double>()).Select(i => i < flat.Count ? flat[i] : (-1, 0))] : flat;
            }
            src.Add((meshes[k], rec, lv, where, own));
        }

        // the ninja's skeleton; a weapon on its own keeps the one it has in the game
        // (⚠ Hiro's hat is the Ninja Master's too, whose skeleton has more bones: whoever the target belongs to comes first)
        Character? theirs = null;
        if (PyStudio.TargetsOf(t.Subject).FirstOrDefault() is { } whole && recipe[whole.Parts[0]] is JsonObject bodyRec && bodyRec["level"]?.ToString() is { } home && LevelZip(levels, home) is { } homeZip
            && GameLevel.Open(homeZip).OwnerOf((int)bodyRec["chunks"]![0]!.GetValue<double>()) is { } owner
            && src.Any(s => s.Own is not null && s.Where.Any(w => w.Chunk >= 0 && owner.C.Meshes.Any(m => m.Vertex == w.Chunk)))) theirs = owner.C;
        var main = theirs ?? src.Where(s => s.Own is not null).Select(s => s.Own!.Value.C).OrderByDescending(c => c.Bones.Length).FirstOrDefault();
        bool body = main is not null && main.Bones.Length > 10;
        var parts = new List<ModelPart>(); var used = new HashSet<string>();
        foreach (var (mesh, rec, lv, where, own) in src)
        {
            int n = mesh.Pos.Length / 3;
            var pos = (float[])mesh.Pos.Clone(); float[]? nrm = null;
            int[]? bones = null; float[]? w = null;
            if (lv is not null && where.Count >= n)
            {
                // ⚠ one reader per chunk: a body is several (Futo's is three)
                var cache = new Dictionary<int, (GameLevel.Points P, Character C)?>();
                (GameLevel.Points P, Character C)? Chunk(int ch)
                {
                    if (cache.TryGetValue(ch, out var h)) return h;
                    if (lv.OwnerOf(ch) is { } o && lv.Pieces(o.C.Root).FirstOrDefault(p => p.Desc == o.M.Object) is { } piece) h = (lv.PointsOf(piece, o.C), o.C);
                    return cache[ch] = h;
                }
                bool rigid = own is null || own.Value.C.Bones.Length <= 10;
                nrm = new float[n * 3];
                if (main is not null) { bones = new int[n * 4]; w = new float[n * 4]; }
                int hold = body && rigid ? HoldBone(main!, rec) : -1;
                var turn = rec["affine"] is JsonArray af ? af.Select(r => r!.AsArray().Select(x => (float)x!.GetValue<double>()).ToArray()).ToArray() : null;
                for (int i = 0; i < n; i++)
                {
                    var (ch, at) = where[i];
                    var c = ch >= 0 ? Chunk(ch) : null;
                    Vector3 d = Vector3.Zero;
                    if (c is { } g && at * 3 + 2 < g.P.Nrm.Length)
                    {
                        d = new(g.P.Nrm[at * 3], g.P.Nrm[at * 3 + 1], g.P.Nrm[at * 3 + 2]);
                        if (!(body && rigid)) for (int k = 0; k < 3; k++) pos[i * 3 + k] = g.P.Pos[at * 3 + k];   // the game's own place, not the rounded copy
                        else if (turn is not null) d = new(d.X * turn[0][0] + d.Y * turn[1][0] + d.Z * turn[2][0], d.X * turn[0][1] + d.Y * turn[1][1] + d.Z * turn[2][1], d.X * turn[0][2] + d.Y * turn[1][2] + d.Z * turn[2][2]);
                    }
                    if (d.LengthSquared() > 1e-9f) d = Vector3.Normalize(d);
                    (nrm[i * 3], nrm[i * 3 + 1], nrm[i * 3 + 2]) = (d.X, d.Y, d.Z);
                    if (bones is null || w is null) continue;
                    if (hold >= 0) { bones[i * 4] = hold; w[i * 4] = 1; }
                    else if (c is { } gg && gg.P.Bones is { } gb && gg.P.Weights is { } gw)
                        for (int k = 0; k < 4; k++)
                        {
                            bones[i * 4 + k] = ReferenceEquals(gg.C, main) ? gb[at * 4 + k] : Math.Max(0, main!.Bone(gg.C.Bones[gb[at * 4 + k]].Name));
                            w[i * 4 + k] = gw[at * 4 + k];
                        }
                    else w[i * 4] = 1;
                }
                if (bones is not null) GameLevel.Normalize(bones, w!);
            }
            var idx = new List<int>(mesh.Idx.Length);
            for (int i = 0; i + 2 < mesh.Idx.Length; i += 3)
                if (mesh.Idx[i] != mesh.Idx[i + 1] && mesh.Idx[i + 1] != mesh.Idx[i + 2] && mesh.Idx[i] != mesh.Idx[i + 2]) { idx.Add(mesh.Idx[i]); idx.Add(mesh.Idx[i + 1]); idx.Add(mesh.Idx[i + 2]); }
            int[] tris = [.. idx];
            if (nrm is null || Enumerable.Range(0, n).Any(i => nrm[i * 3] == 0 && nrm[i * 3 + 1] == 0 && nrm[i * 3 + 2] == 0)) nrm = GameLevel.FaceNormals(pos, tris);
            if (main is not null && bones is null) { bones = new int[n * 4]; w = new float[n * 4]; for (int i = 0; i < n; i++) w[i * 4] = 1; }
            var png = custom is not null && custom.TryGetValue(mesh.Group, out var cp) ? cp : mesh.Png;
            string label = mesh.Group;
            if (!used.Add(label)) { int k = 2; while (!used.Add($"{label} {k}")) k++; label = $"{label} {k}"; }
            var uv = mesh.Uv;
            if (sides is not null && sides.Contains(mesh.Group) && uv is not null)
            {
                // non-mirrored: cut down the middle, every per-point list with it (a 40-byte part takes the top, uncut)
                if (rec["stride"] is JsonNode st && (int)st.GetValue<double>() == 40) uv = UnmirrorParts.TopUvs(uv);
                else
                {
                    var c = UnmirrorParts.Split(pos, tris);
                    uv = UnmirrorParts.Uvs(uv, c);
                    pos = UnmirrorParts.Pick(pos, c.From, 3); nrm = UnmirrorParts.Pick(nrm, c.From, 3); tris = c.Tris;
                    if (bones is not null) bones = UnmirrorParts.Pick(bones, c.From, 4);
                    if (w is not null) w = UnmirrorParts.Pick(w, c.From, 4);
                }
            }
            // (Suzume's own sign, black on her as in the game, goes out as a picture of its own: PyStudio.BlackOn)
            var picture = mesh.GamePng is not null && ReferenceEquals(png, mesh.Png) ? mesh.Group + "_Black" : mesh.Group;
            parts.Add(new ModelPart(label, mesh.Group, pos, nrm, uv, tris, null, png, picture, mesh.Cut, bones, w));
        }
        return new ModelData(t.Label, parts, main?.Bones ?? []);
    }

    /// <summary>The level a recipe's code means: the first archive of that folder that is the level itself (as SubjectsBuild picks it).</summary>
    static string? LevelZip(Dictionary<string, string> levels, string code) =>
        levels.Where(l => l.Key.StartsWith(code + "_", StringComparison.OrdinalIgnoreCase) && !l.Key.Contains("loader", StringComparison.OrdinalIgnoreCase)
                          && !l.Key.Contains("noenemies", StringComparison.OrdinalIgnoreCase))
              .OrderBy(l => l.Key, StringComparer.OrdinalIgnoreCase).Select(l => l.Value).FirstOrDefault();

    /// <summary>The bone a rigid piece hangs on.</summary>
    static int HoldBone(Character c, JsonObject rec)
    {
        if (rec["hold"]?.ToString() is { } name && c.Bone(name) is >= 0 and var named) return named;
        if (rec["affine"] is JsonArray a && a.Count == 4)
        {
            var at = new Vector3((float)a[3]![0]!.GetValue<double>(), (float)a[3]![1]!.GetValue<double>(), (float)a[3]![2]!.GetValue<double>());
            int best = Enumerable.Range(0, c.Bones.Length).MinBy(b => Vector3.Distance(c.Bones[b].World.Translation, at));
            if (at.Length() > 1 && Vector3.Distance(c.Bones[best].World.Translation, at) < 0.5f) return best;
        }
        try
        {
            using var s = typeof(GameModels).Assembly.GetManifestResourceStream("anim/hiro_slotmaps.json");
            var pal = rec["meta"]?["pal"]?.ToString() == "upper" ? "834:981" : "700:782";
            var slot = rec["bonemap"] is JsonObject bm ? bm.First().Value!.ToString() : "7";
            if (s is not null && JsonNode.Parse(s)?[pal]?[slot] is JsonNode b && b.GetValue<int>() < c.Bones.Length) return b.GetValue<int>();
        }
        catch { }
        return Math.Max(0, c.Bone("weapon attach back"));
    }

    /// <summary>The same model as the viewport's parts.</summary>
    public static List<MeshPart> View(ModelData m) =>
        [.. m.Parts.Select(p => new MeshPart(p.Name, p.Pos, p.Idx, p.Uv, p.Png, p.SeeThrough, p.Alpha))];
}
