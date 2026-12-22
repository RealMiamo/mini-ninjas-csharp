using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// Writes a game model as an FBX: its meshes, its pictures, and its skeleton with every point's weights.
/// </summary>
/// <remarks>
/// (the author 2026-12-15: "i want too be able too export models as fbx with texture and skeleton + bones".)
/// BINARY FBX 7.4, written here -- Blender does not read the text kind, and nothing may be downloaded or
/// installed to make one. The pictures are inside the file and beside it too.
/// <para>
/// ⚠ THE GAME IS LEFT-HANDED, FBX IS RIGHT-HANDED: Z is mirrored on points, normals and bones. A mirror
/// turns every triangle inside out, and the game's front is the clockwise side where FBX's is the other
/// one, so the two cancel: the corners keep their order.
/// </para>
/// <para>
/// ⚠ BONES ARE TURNED to run along their own Y. The game's run along X, and Blender draws a bone along Y,
/// so they stuck out sideways. The same turn for every bone (<see cref="Along"/>); the points and where
/// each bone stands are untouched.
/// </para>
/// </remarks>
static class FbxFile
{
    /// <summary>Write <paramref name="m"/> to <paramref name="path"/>; its pictures also go to <paramref name="texturesDir"/> (next to the file).</summary>
    public static void Write(ModelData m, string path, string texturesDir)
    {
        if (m.Parts.Count == 0) throw new InvalidOperationException("there is nothing to draw in it");
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var pics = Pictures(m, dir, texturesDir);
        var tmp = path + ".part";
        using (var f = File.Create(tmp)) Build(m, pics).Save(f);
        File.Move(tmp, path, overwrite: true);
    }

    sealed record Picture(string Name, string Relative, byte[] Png);

    /// <summary>The model's pictures, each once, saved beside the file. A different picture that has the same name gets a number; nothing already there is written over.</summary>
    static Dictionary<string, Picture> Pictures(ModelData m, string dir, string texturesDir)
    {
        var outd = new Dictionary<string, Picture>();
        foreach (var p in m.Parts)
        {
            if (p.Png is null) continue;
            var key = Key(p.Png);
            if (outd.ContainsKey(key)) continue;
            Directory.CreateDirectory(texturesDir);
            var stem = SafeName(p.Texture.Length > 0 ? p.Texture.Split('/')[^1] : p.Material.Length > 0 ? p.Material : p.Name);
            string file = Path.Combine(texturesDir, stem + ".png");
            for (int n = 2; File.Exists(file); n++)
            {
                if (new FileInfo(file).Length == p.Png.Length && File.ReadAllBytes(file).AsSpan().SequenceEqual(p.Png)) break;
                file = Path.Combine(texturesDir, $"{stem} {n}.png");
            }
            if (!File.Exists(file)) File.WriteAllBytes(file, p.Png);
            // ⚠ only the way FROM the file: a full path would put the maker's Windows name in every model they share
            outd[key] = new Picture(Path.GetFileNameWithoutExtension(file), Path.GetRelativePath(dir, file), p.Png);
        }
        return outd;
    }

    static string Key(byte[] png) => Convert.ToHexString(SHA1.HashData(png));

    /// <summary>A name Windows takes as a file name.</summary>
    public static string SafeName(string n)
    {
        var bad = Path.GetInvalidFileNameChars();
        var s = new string([.. n.Select(c => bad.Contains(c) ? '_' : c)]).Trim().TrimEnd('.');
        if (s.Length > 80) s = s[..80].Trim();
        return s.Length == 0 ? "model" : s;
    }

    // ── bones ──────────────────────────────────────────────────────────────────────────────

    /// <summary>The turn every bone gets: its own Y is what the game has as X (and its Z is turned over to stay right-handed).</summary>
    static readonly Matrix4x4 Along = new(0, 1, 0, 0, 1, 0, 0, 0, 0, 0, -1, 0, 0, 0, 0, 1);

    /// <summary>A bone's place in the file, from the game's (row vectors; mirrored in Z on both sides).</summary>
    public static Matrix4x4 BoneWorld(Matrix4x4 w)
    {
        var s = Matrix4x4.CreateScale(1, 1, -1);
        return Along * (s * w * s);
    }

    /// <summary>The three turns (degrees, X first) and the place of a matrix of row vectors.</summary>
    public static (double[] T, double[] R) Parts(Matrix4x4 m)
    {
        double x, y = Math.Asin(Math.Clamp(-m.M13, -1.0, 1.0)), z;
        if (Math.Abs(m.M13) < 0.999999) { x = Math.Atan2(m.M23, m.M33); z = Math.Atan2(m.M12, m.M11); }
        else { x = Math.Atan2(-m.M32, m.M22); z = 0; }
        const double deg = 180 / Math.PI;
        return ([m.M41, m.M42, m.M43], [x * deg, y * deg, z * deg]);
    }

    static double[] Flat(Matrix4x4 m) => [m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44];

    // ── the document ───────────────────────────────────────────────────────────────────────

    sealed class Mesh
    {
        public string Name = "";
        public readonly List<double> Pos = [], Nrm = [], Uv = [], Col = [];
        public readonly List<int> Poly = [], UvIdx = [], Mat = [];
        public readonly List<string> Materials = [];                              // by part, in order
        public readonly Dictionary<int, (List<int> I, List<double> W)> Weights = [];
    }

    static Doc Build(ModelData m, Dictionary<string, Picture> pics)
    {
        var d = new Doc();
        bool rigged = m.Bones.Length > 0 && m.Parts.Any(p => p.Bones is not null);
        // a body comes as its pieces (body, hat, eyes) so each can be picked; a thing as one mesh with several materials
        bool apart = m.Bones.Length > 10;
        var groups = apart ? m.Parts.Select(p => (p.Name, List: new List<ModelPart> { p })).ToList() : [(m.Name, m.Parts)];

        var (mats, texOf) = Materials(d, m, pics);

        // the bones, and where each stands
        long root = 0; long[] boneIds = []; Matrix4x4[] world = [];
        var pose = new List<(long Id, Matrix4x4 W)>();
        if (rigged)
        {
            root = d.Id();
            long ra = d.Id();
            d.Objects.Add(Node("NodeAttribute", ra, Cls(m.Name, "NodeAttribute"), "Null").With(Leaf("TypeFlags", "Null")));
            d.Objects.Add(ModelNode(root, m.Name, "Null", null));
            d.Connect("OO", ra, root); d.Connect("OO", root, 0);
            pose.Add((root, Matrix4x4.Identity));
            world = [.. m.Bones.Select(b => BoneWorld(b.World))];
            boneIds = [.. m.Bones.Select(_ => d.Id())];
            for (int b = 0; b < m.Bones.Length; b++)
            {
                int up = m.Bones[b].Parent;
                var local = world[b];
                if (up >= 0 && Matrix4x4.Invert(world[up], out var inv)) local = world[b] * inv;
                long at = d.Id();
                d.Objects.Add(Node("NodeAttribute", at, Cls(m.Bones[b].Name, "NodeAttribute"), "LimbNode")
                    .With(Props(P("Size", "double", "Number", "", 3.0)), Leaf("TypeFlags", "Skeleton")));
                d.Objects.Add(ModelNode(boneIds[b], m.Bones[b].Name, "LimbNode", local));
                d.Connect("OO", at, boneIds[b]);
                d.Connect("OO", boneIds[b], up >= 0 ? boneIds[up] : root);
                pose.Add((boneIds[b], world[b]));
            }
        }

        foreach (var (name, list) in groups)
        {
            var mesh = Merge(name, list);
            if (mesh.Poly.Count == 0) continue;
            long geo = d.Id(), mod = d.Id();
            d.Objects.Add(Geometry(geo, mesh));
            d.Objects.Add(ModelNode(mod, name, "Mesh", null));
            d.Connect("OO", mod, rigged ? root : 0);
            d.Connect("OO", geo, mod);
            foreach (var mat in mesh.Materials) d.Connect("OO", mats[mat], mod);
            pose.Add((mod, Matrix4x4.Identity));
            if (!rigged || mesh.Weights.Count == 0) continue;
            long skin = d.Id();
            d.Objects.Add(Node("Deformer", skin, Cls(name, "Deformer"), "Skin").With(Leaf("Version", 101), Leaf("Link_DeformAcuracy", 50.0)));
            d.Connect("OO", skin, geo);
            foreach (var (b, (pi, pw)) in mesh.Weights.OrderBy(x => x.Key))
            {
                long cl = d.Id();
                Matrix4x4.Invert(world[b], out var inv);
                d.Objects.Add(Node("Deformer", cl, Cls(m.Bones[b].Name, "SubDeformer"), "Cluster").With(
                    Leaf("Version", 100), Leaf("UserData", "", ""), Leaf("Indexes", pi.ToArray()), Leaf("Weights", pw.ToArray()),
                    Leaf("Transform", Flat(inv)), Leaf("TransformLink", Flat(world[b]))));
                d.Connect("OO", cl, skin);
                d.Connect("OO", boneIds[b], cl);
            }
        }

        if (rigged)
        {
            var bp = Node("Pose", d.Id(), Cls(m.Name, "Pose"), "BindPose").With(Leaf("Type", "BindPose"), Leaf("Version", 100), Leaf("NbPoseNodes", pose.Count));
            foreach (var (id, w) in pose) bp.With(new N("PoseNode").With(Leaf("Node", id), Leaf("Matrix", Flat(w))));
            d.Objects.Add(bp);
        }
        return d;
    }

    /// <summary>One material per look of a piece (its picture and how it is drawn), linked to its picture.</summary>
    static (Dictionary<string, long> Ids, Dictionary<string, long> Tex) Materials(Doc d, ModelData m, Dictionary<string, Picture> pics)
    {
        var ids = new Dictionary<string, long>(); var tex = new Dictionary<string, long>();
        foreach (var p in m.Parts)
        {
            var key = MatKey(p);
            if (ids.ContainsKey(key)) continue;
            long id = ids[key] = d.Id();
            d.Objects.Add(Node("Material", id, Cls(p.Material.Length > 0 ? p.Material : p.Name, "Material"), "").With(
                Leaf("Version", 102), Leaf("ShadingModel", "phong"), Leaf("MultiLayer", 0),
                Props(P("DiffuseColor", "Color", "", "A", 0.8, 0.8, 0.8), P("DiffuseFactor", "Number", "", "A", 1.0),
                      P("SpecularColor", "Color", "", "A", 0.0, 0.0, 0.0), P("SpecularFactor", "Number", "", "A", 0.0), P("ShininessExponent", "Number", "", "A", 2.0),
                      P("EmissiveColor", "Color", "", "A", 0.0, 0.0, 0.0), P("EmissiveFactor", "Number", "", "A", 0.0))));
            if (p.Png is null || !pics.TryGetValue(Key(p.Png), out var pic)) continue;
            var tk = Key(p.Png);
            if (!tex.TryGetValue(tk, out var t))
            {
                t = tex[tk] = d.Id();
                long v = d.Id();
                d.Objects.Add(Node("Video", v, Cls(pic.Name, "Video"), "Clip").With(
                    Leaf("Type", "Clip"), Props(P("Path", "KString", "XRefUrl", "", pic.Relative)), Leaf("UseMipMap", 0),
                    Leaf("Filename", pic.Relative), Leaf("RelativeFilename", pic.Relative), Leaf("Content", pic.Png)));
                d.Objects.Add(Node("Texture", t, Cls(pic.Name, "Texture"), "").With(
                    Leaf("Type", "TextureVideoClip"), Leaf("Version", 202), Leaf("TextureName", Cls(pic.Name, "Texture")),
                    Props(P("UVSet", "KString", "", "", "UVMap"), P("UseMaterial", "bool", "", "", 1)),
                    Leaf("Media", Cls(pic.Name, "Video")), Leaf("FileName", pic.Relative), Leaf("RelativeFilename", pic.Relative),
                    Leaf("ModelUVTranslation", 0.0, 0.0), Leaf("ModelUVScaling", 1.0, 1.0),
                    Leaf("Texture_Alpha_Source", p.SeeThrough ? "Alpha_Black" : "None"), Leaf("Cropping", 0, 0, 0, 0)));
                d.Connect("OO", v, t);
            }
            d.Connect("OP", t, id, "DiffuseColor");
            if (p.SeeThrough) d.Connect("OP", t, id, "TransparentColor");
        }
        return (ids, tex);
    }

    static string MatKey(ModelPart p) => $"{p.Material}|{(p.Png is null ? "" : Key(p.Png))}|{p.SeeThrough}";

    /// <summary>
    /// Pieces put together as one mesh. The game splits a point wherever its picture or its shading breaks;
    /// here they are one point again (the pictures' and shading's corners are kept per triangle), so the
    /// mesh is whole when it is opened.
    /// </summary>
    static Mesh Merge(string name, List<ModelPart> parts)
    {
        var o = new Mesh { Name = name };
        bool colour = parts.Any(p => p.Alpha is not null);
        foreach (var p in parts)
        {
            int mat = o.Materials.IndexOf(MatKey(p));
            if (mat < 0) { mat = o.Materials.Count; o.Materials.Add(MatKey(p)); }
            var at = new Dictionary<(int, int, int, string), int>(); var map = new int[p.Pos.Length / 3]; Array.Fill(map, -1);
            var extra = new Dictionary<int, int>();
            var faces = new HashSet<(int, int, int)>();
            int uvBase = o.Uv.Count / 2;
            for (int i = 0; i < map.Length; i++) { o.Uv.Add(p.Uv is null ? 0 : p.Uv[i * 2]); o.Uv.Add(p.Uv is null ? 0 : 1 - p.Uv[i * 2 + 1]); }

            int NewPoint(int i)
            {
                int id = o.Pos.Count / 3;
                o.Pos.Add(p.Pos[i * 3]); o.Pos.Add(p.Pos[i * 3 + 1]); o.Pos.Add(-p.Pos[i * 3 + 2]);
                if (p.Bones is not null && p.Weights is not null)
                {
                    var sum = new Dictionary<int, double>();
                    for (int k = 0; k < 4; k++) if (p.Weights[i * 4 + k] > 0) sum[p.Bones[i * 4 + k]] = sum.GetValueOrDefault(p.Bones[i * 4 + k]) + p.Weights[i * 4 + k];
                    foreach (var (b, w) in sum)
                    {
                        if (!o.Weights.TryGetValue(b, out var l)) o.Weights[b] = l = ([], []);
                        l.I.Add(id); l.W.Add(w);
                    }
                }
                return id;
            }
            int Point(int i)
            {
                if (map[i] >= 0) return map[i];
                var held = p.Bones is null || p.Weights is null ? "" : string.Join(",", Enumerable.Range(i * 4, 4).Where(k => p.Weights[k] > 0).Select(k => $"{p.Bones[k]}:{p.Weights[k]:0.000}"));
                var key = ((int)MathF.Round(p.Pos[i * 3] * 1000), (int)MathF.Round(p.Pos[i * 3 + 1] * 1000), (int)MathF.Round(p.Pos[i * 3 + 2] * 1000), held);
                if (!at.TryGetValue(key, out int id)) at[key] = id = NewPoint(i);
                return map[i] = id;
            }

            for (int t = 0; t + 2 < p.Idx.Length; t += 3)
            {
                int a = p.Idx[t], b = p.Idx[t + 1], c = p.Idx[t + 2];
                int x = Point(a), y = Point(b), z = Point(c);
                // ⚠ the back of a sheet is the same three points the other way round: as one mesh that is
                // the same face twice, and a modelling program throws one away. The back keeps its own points.
                var s = new[] { x, y, z }; Array.Sort(s);
                if (x == y || y == z || x == z || !faces.Add((s[0], s[1], s[2])))
                {
                    int Own(int i) => extra.TryGetValue(i, out var e) ? e : extra[i] = NewPoint(i);
                    (x, y, z) = (Own(a), Own(b), Own(c));
                }
                o.Poly.Add(x); o.Poly.Add(y); o.Poly.Add(~z);
                foreach (var i in new[] { a, b, c })
                {
                    o.Nrm.Add(p.Nrm[i * 3]); o.Nrm.Add(p.Nrm[i * 3 + 1]); o.Nrm.Add(-p.Nrm[i * 3 + 2]);
                    o.UvIdx.Add(uvBase + i);
                    if (colour) { o.Col.Add(1); o.Col.Add(1); o.Col.Add(1); o.Col.Add(p.Alpha is null ? 1 : p.Alpha[i]); }
                }
                o.Mat.Add(mat);
            }
        }
        return o;
    }

    static N Geometry(long id, Mesh m)
    {
        var g = Node("Geometry", id, Cls(m.Name, "Geometry"), "Mesh").With(
            new N("Properties70"), Leaf("GeometryVersion", 124), Leaf("Vertices", m.Pos.ToArray()), Leaf("PolygonVertexIndex", m.Poly.ToArray()),
            new N("LayerElementNormal", 0).With(Leaf("Version", 101), Leaf("Name", ""), Leaf("MappingInformationType", "ByPolygonVertex"),
                Leaf("ReferenceInformationType", "Direct"), Leaf("Normals", m.Nrm.ToArray())),
            new N("LayerElementUV", 0).With(Leaf("Version", 101), Leaf("Name", "UVMap"), Leaf("MappingInformationType", "ByPolygonVertex"),
                Leaf("ReferenceInformationType", "IndexToDirect"), Leaf("UV", m.Uv.ToArray()), Leaf("UVIndex", m.UvIdx.ToArray())));
        bool one = m.Materials.Count <= 1;
        g.With(new N("LayerElementMaterial", 0).With(Leaf("Version", 101), Leaf("Name", ""), Leaf("MappingInformationType", one ? "AllSame" : "ByPolygon"),
            Leaf("ReferenceInformationType", "IndexToDirect"), Leaf("Materials", one ? new[] { 0 } : m.Mat.ToArray())));
        if (m.Col.Count > 0)
            g.With(new N("LayerElementColor", 0).With(Leaf("Version", 101), Leaf("Name", "Blend"), Leaf("MappingInformationType", "ByPolygonVertex"),
                Leaf("ReferenceInformationType", "Direct"), Leaf("Colors", m.Col.ToArray())));
        var layer = new N("Layer", 0).With(Leaf("Version", 100));
        foreach (var t in m.Col.Count > 0 ? new[] { "Normal", "UV", "Material", "Color" } : ["Normal", "UV", "Material"])
            layer.With(new N("LayerElement").With(Leaf("Type", "LayerElement" + t), Leaf("TypedIndex", 0)));
        return g.With(layer);
    }

    static N ModelNode(long id, string name, string kind, Matrix4x4? local)
    {
        var props = new List<N> { P("InheritType", "enum", "", "", 1), P("DefaultAttributeIndex", "int", "Integer", "", 0) };
        if (local is { } l)
        {
            var (t, r) = Parts(l);
            props.Add(P("Lcl Translation", "Lcl Translation", "", "A", t[0], t[1], t[2]));
            props.Add(P("Lcl Rotation", "Lcl Rotation", "", "A", r[0], r[1], r[2]));
            props.Add(P("Lcl Scaling", "Lcl Scaling", "", "A", 1.0, 1.0, 1.0));
        }
        return Node("Model", id, Cls(name, "Model"), kind).With(Leaf("Version", 232), Props([.. props]), Leaf("Shading", true), Leaf("Culling", "CullingOff"));
    }

    static string Cls(string name, string cls) => name + "\0\u0001" + cls;
    static N Node(string kind, long id, string name, string sub) => new(kind, id, name, sub);
    static N Leaf(string name, params object[] v) => new(name, v);
    static N Leaf(string name, int[] v) => new(name, (object)v);
    static N Leaf(string name, double[] v) => new(name, (object)v);
    static N Leaf(string name, byte[] v) => new(name, (object)v);
    static N Props(params N[] p) => new N("Properties70").With(p);
    static N P(string name, string type, string label, string flags, params object[] v) => new("P", [name, type, label, flags, .. v]);

    // ── the binary format ──────────────────────────────────────────────────────────────────

    sealed class N(string name, params object[] props)
    {
        public readonly string Name = name;
        public readonly object[] Vals = props;
        public readonly List<N> Kids = [];
        public N With(params N[] k) { Kids.AddRange(k); return this; }
    }

    sealed class Doc
    {
        long _id = 1_000_000;
        public long Id() => ++_id;
        public readonly List<N> Objects = [], Links = [];
        public void Connect(string how, long child, long parent, string? prop = null) =>
            Links.Add(prop is null ? new N("C", how, child, parent) : new N("C", how, child, parent, prop));

        public void Save(Stream s)
        {
            var top = new List<N>
            {
                new N("FBXHeaderExtension").With(Leaf("FBXHeaderVersion", 1003), Leaf("FBXVersion", 7400), Leaf("EncryptionType", 0),
                    new N("CreationTimeStamp").With(Leaf("Version", 1000), Leaf("Year", 1970), Leaf("Month", 1), Leaf("Day", 1), Leaf("Hour", 10), Leaf("Minute", 0), Leaf("Second", 0), Leaf("Millisecond", 0)),
                    Leaf("Creator", "Mini Ninjas Mod Studio " + StudioUpdate.Version)),
                Leaf("FileId", FileId), Leaf("CreationTime", "1970-01-01 10:00:00:000"), Leaf("Creator", "Mini Ninjas Mod Studio " + StudioUpdate.Version),
                new N("GlobalSettings").With(Leaf("Version", 1000), Props(
                    P("UpAxis", "int", "Integer", "", 1), P("UpAxisSign", "int", "Integer", "", 1), P("FrontAxis", "int", "Integer", "", 2), P("FrontAxisSign", "int", "Integer", "", 1),
                    P("CoordAxis", "int", "Integer", "", 0), P("CoordAxisSign", "int", "Integer", "", 1), P("OriginalUpAxis", "int", "Integer", "", 1), P("OriginalUpAxisSign", "int", "Integer", "", 1),
                    P("UnitScaleFactor", "double", "Number", "", 1.0), P("OriginalUnitScaleFactor", "double", "Number", "", 1.0), P("TimeMode", "enum", "", "", 6))),
                new N("Documents").With(Leaf("Count", 1), new N("Document", Id(), "Scene", "Scene").With(new N("Properties70"), Leaf("RootNode", 0L))),
                new N("References"),
            };
            var defs = new N("Definitions").With(Leaf("Version", 100), Leaf("Count", Objects.Count + 1), new N("ObjectType", "GlobalSettings").With(Leaf("Count", 1)));
            foreach (var g in Objects.GroupBy(o => o.Name)) defs.With(new N("ObjectType", g.Key).With(Leaf("Count", g.Count())));
            top.Add(defs);
            top.Add(new N("Objects").With([.. Objects]));
            top.Add(new N("Connections").With([.. Links]));
            top.Add(new N("Takes").With(Leaf("Current", "")));

            using var w = new BinaryWriter(s, Encoding.UTF8, leaveOpen: true);
            w.Write("Kaydara FBX Binary  \0"u8); w.Write((byte)0x1A); w.Write((byte)0); w.Write(7400);
            foreach (var n in top) Put(w, n);
            w.Write(new byte[13]);
            w.Write(Foot); w.Write(0);
            long pad = 16 - s.Position % 16;
            w.Write(new byte[pad]); w.Write(7400); w.Write(new byte[120]);
            w.Write([0xf8, 0x5a, 0x8c, 0x6a, 0xde, 0xf5, 0xd9, 0x7e, 0xec, 0xe9, 0x0c, 0xe3, 0x75, 0x8f, 0x29, 0x0b]);
        }

        static readonly byte[] FileId = [0x28, 0xb3, 0x2a, 0xeb, 0xb6, 0x24, 0xcc, 0xc2, 0xbf, 0xc8, 0xb0, 0x2a, 0xa9, 0x2b, 0xfc, 0xf1];
        static readonly byte[] Foot = [0xfa, 0xbc, 0xab, 0x09, 0xd0, 0xc8, 0xd4, 0x66, 0xb1, 0x76, 0xfb, 0x83, 0x1c, 0xf7, 0x26, 0x7e];

        static void Put(BinaryWriter w, N n)
        {
            var s = w.BaseStream;
            long head = s.Position;
            w.Write(0u); w.Write((uint)n.Vals.Length); w.Write(0u);
            var name = Encoding.ASCII.GetBytes(n.Name);
            w.Write((byte)name.Length); w.Write(name);
            long at = s.Position;
            foreach (var v in n.Vals) Value(w, v);
            long props = s.Position - at;
            if (n.Kids.Count > 0 || n.Vals.Length == 0)
            {
                foreach (var k in n.Kids) Put(w, k);
                w.Write(new byte[13]);
            }
            long end = s.Position;
            if (end > uint.MaxValue) throw new InvalidOperationException("the model is too big for an FBX");
            s.Position = head; w.Write((uint)end); s.Position = head + 8; w.Write((uint)props); s.Position = end;
        }

        static void Value(BinaryWriter w, object v)
        {
            switch (v)
            {
                case bool b: w.Write((byte)'C'); w.Write((byte)(b ? 1 : 0)); break;
                case int i: w.Write((byte)'I'); w.Write(i); break;
                case long l: w.Write((byte)'L'); w.Write(l); break;
                case double x: w.Write((byte)'D'); w.Write(x); break;
                case string t: { var b = Encoding.UTF8.GetBytes(t); w.Write((byte)'S'); w.Write(b.Length); w.Write(b); break; }
                case byte[] r: w.Write((byte)'R'); w.Write(r.Length); w.Write(r); break;
                case int[] a: Pack(w, 'i', a.Length, System.Runtime.InteropServices.MemoryMarshal.AsBytes(a.AsSpan())); break;
                case double[] a: Pack(w, 'd', a.Length, System.Runtime.InteropServices.MemoryMarshal.AsBytes(a.AsSpan())); break;
                default: throw new NotSupportedException(v.GetType().Name);
            }
        }

        static void Pack(BinaryWriter w, char kind, int count, ReadOnlySpan<byte> raw)
        {
            w.Write((byte)kind); w.Write(count);
            if (raw.Length < 128) { w.Write(0); w.Write(raw.Length); w.Write(raw); return; }
            using var ms = new MemoryStream();
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(raw);
            w.Write(1); w.Write((int)ms.Length); w.Write(ms.GetBuffer(), 0, (int)ms.Length);
        }
    }
}
