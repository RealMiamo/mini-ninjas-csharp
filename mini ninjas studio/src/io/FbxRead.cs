using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Text;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// Reads a BINARY FBX (6.1 to 7.7): its meshes as triangles, their UVs and materials, the pictures the materials wear, and its
/// skeleton with every point's weights. What Blender, Maya and the studio's own export write.
/// </summary>
/// <remarks>
/// (the author 2026-12-22: "let people add custom models for hiro".) Everything is given in the FILE'S OWN SPACE: every mesh is
/// placed by its node's whole transform, every bone stands where its bind says. Which way is up, how big a unit is and
/// left or right hand are left to whoever uses it (<see cref="HiroBody"/> fits the skeleton onto Hiro's).
/// <para>
/// ⚠ THE TEXT KIND OF FBX IS NOT READ: Blender only writes the binary kind, and the reader says so.
/// </para>
/// </remarks>
static class FbxRead
{
    /// <summary>One node of the file: its name, its values, and the nodes under it.</summary>
    public sealed class Node(string name)
    {
        public readonly string Name = name;
        public readonly List<object> Props = [];
        public readonly List<Node> Kids = [];
        public Node? Kid(string name) => Kids.Find(k => k.Name == name);
        public IEnumerable<Node> All(string name) => Kids.Where(k => k.Name == name);
        public long Id => Props.Count > 0 && Props[0] is long l ? l : Props.Count > 0 && Props[0] is int i ? i : 0;
        /// <summary>"Hips\0\x01Model" → "Hips".</summary>
        public string Title => Props.Count > 1 && Props[1] is string s ? Clean(s) : "";
        public string Kind => Props.Count > 2 && Props[2] is string s ? s : "";
        public double[] Doubles(string kid) => Kid(kid)?.Props.FirstOrDefault() switch { double[] d => d, float[] f => [.. f.Select(x => (double)x)], _ => [] };
        public int[] Ints(string kid) => Kid(kid)?.Props.FirstOrDefault() switch { int[] i => i, long[] l => [.. l.Select(x => (int)x)], _ => [] };
        public string Str(string kid) => Kid(kid)?.Props.FirstOrDefault() as string ?? "";

        /// <summary>A Properties70 value: its numbers (P: name, type, label, flags, values...).</summary>
        public double[]? P(string name)
        {
            foreach (var p in Kid("Properties70")?.All("P") ?? Kid("Properties60")?.All("Property") ?? [])
                if (p.Props.Count > 0 && p.Props[0] is string n && n == name)
                    return [.. p.Props.Skip(p.Name == "P" ? 4 : 3).Select(Num).Where(x => !double.IsNaN(x))];
            return null;
        }

        public string? PStr(string name)
        {
            foreach (var p in Kid("Properties70")?.All("P") ?? Kid("Properties60")?.All("Property") ?? [])
                if (p.Props.Count > 0 && p.Props[0] is string n && n == name) return p.Props.LastOrDefault() as string;
            return null;
        }
    }

    static double Num(object o) => o switch { double d => d, float f => f, int i => i, long l => l, short s => s, bool b => b ? 1 : 0, _ => double.NaN };

    static string Clean(string s)
    {
        int z = s.IndexOf('\0');
        if (z >= 0) s = s[..z];
        // "Model::Hips" (the old kind) and a Maya namespace ("mixamorig:Hips") are not part of the name
        if (s.Contains("::")) s = s[(s.LastIndexOf("::", StringComparison.Ordinal) + 2)..];
        return s;
    }

    // ── the file's nodes ────────────────────────────────────────────────────────────────────

    const string Magic = "Kaydara FBX Binary  ";

    public static Node Parse(byte[] b)
    {
        if (b.Length < 27 || Encoding.ASCII.GetString(b, 0, Magic.Length) != Magic)
        {
            if (b.Length > 0 && Encoding.ASCII.GetString(b, 0, Math.Min(b.Length, 200)).Contains("FBX", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("this FBX is saved as text: save it as binary FBX (Blender always does)");
            throw new InvalidDataException("not an FBX file");
        }
        int version = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(23));
        bool wide = version >= 7500;
        var root = new Node("");
        int at = 27;
        while (at < b.Length)
        {
            var n = ReadNode(b, ref at, wide);
            if (n is null) break;
            root.Kids.Add(n);
        }
        return root;
    }

    static Node? ReadNode(byte[] b, ref int at, bool wide)
    {
        int head = wide ? 25 : 13;
        if (at + head > b.Length) return null;
        long end = wide ? (long)BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(at)) : BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));
        long count = wide ? (long)BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(at + 8)) : BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at + 4));
        long listLen = wide ? (long)BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(at + 16)) : BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at + 8));
        int nameLen = b[at + head - 1];
        if (end == 0) { at += head; return null; }           // the empty record that ends a list
        if (end > b.Length || end < at) throw new InvalidDataException("the FBX file is cut short");
        var node = new Node(Encoding.ASCII.GetString(b, at + head, nameLen));
        int p = at + head + nameLen;
        int props = p;
        for (long i = 0; i < count; i++) node.Props.Add(ReadProp(b, ref p));
        p = (int)Math.Max(p, props + listLen);
        while (p < end)
        {
            var kid = ReadNode(b, ref p, wide);
            if (kid is null) break;
            node.Kids.Add(kid);
        }
        at = (int)end;
        return node;
    }

    static object ReadProp(byte[] b, ref int p)
    {
        char t = (char)b[p++];
        switch (t)
        {
            case 'Y': { var v = BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(p)); p += 2; return v; }
            case 'C': return b[p++] != 0;
            case 'I': { var v = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(p)); p += 4; return v; }
            case 'F': { var v = BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(p)); p += 4; return v; }
            case 'D': { var v = BinaryPrimitives.ReadDoubleLittleEndian(b.AsSpan(p)); p += 8; return v; }
            case 'L': { var v = BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(p)); p += 8; return v; }
            case 'S':
            case 'R':
            {
                int n = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(p)); p += 4;
                if (n < 0 || p + n > b.Length) throw new InvalidDataException("the FBX file is cut short");
                object v = t == 'S' ? Encoding.UTF8.GetString(b, p, n) : b.AsSpan(p, n).ToArray();
                p += n;
                return v;
            }
            case 'f': case 'd': case 'l': case 'i': case 'b':
            {
                int n = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(p)), enc = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(p + 4)), len = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(p + 8));
                p += 12;
                if (n < 0 || len < 0 || p + len > b.Length) throw new InvalidDataException("the FBX file is cut short");
                int size = t switch { 'f' or 'i' => 4, 'd' or 'l' => 8, _ => 1 };
                byte[] raw;
                if (enc == 1)
                {
                    raw = new byte[(long)n * size];
                    using var z = new ZLibStream(new MemoryStream(b, p, len), CompressionMode.Decompress);
                    z.ReadExactly(raw);
                }
                else raw = b.AsSpan(p, len).ToArray();
                p += len;
                return t switch
                {
                    'f' => Enumerable.Range(0, n).Select(i => BinaryPrimitives.ReadSingleLittleEndian(raw.AsSpan(i * 4))).ToArray(),
                    'd' => Enumerable.Range(0, n).Select(i => BinaryPrimitives.ReadDoubleLittleEndian(raw.AsSpan(i * 8))).ToArray(),
                    'l' => Enumerable.Range(0, n).Select(i => BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(i * 8))).ToArray(),
                    'i' => Enumerable.Range(0, n).Select(i => BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(i * 4))).ToArray(),
                    _ => raw.Select(x => x != 0).ToArray(),
                };
            }
            default: throw new InvalidDataException($"the FBX file has a value of a kind this does not know ('{t}')");
        }
    }

    // ── what is in it ───────────────────────────────────────────────────────────────────────

    /// <summary>A bone: its name, its parent (-1: none), and where it stands in the file's space when the model was bound to it.</summary>
    public sealed record Bone(string Name, int Parent, Vector3 At);

    /// <summary>A material: its name, the picture it wears (the file's bytes: PNG, JPG...) or else its colour (0..1).</summary>
    public sealed record Material(string Name, byte[]? Picture, string? PictureName, Vector3 Colour);

    /// <summary>
    /// Every mesh of the file as one: points in the file's space, triangles (the file's own order of corners), UVs as the
    /// file has them (origin bottom left), each triangle's material, and each point's bones (four, into <see cref="Bones"/>,
    /// with their weights; null when nothing in the file has weights).
    /// </summary>
    public sealed class Model
    {
        public float[] Pos = [];
        public int[] Idx = [];
        public float[]? Uv;
        public int[] TriMaterial = [];
        public List<Material> Materials = [];
        public List<Bone> Bones = [];
        public int[]? VertBones;
        public float[]? VertWeights;
        /// <summary>How many points of the meshes had no weight at all (in a file that has weights).</summary>
        public int Unweighted;
    }

    public static Model Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var root = Parse(bytes);
        return Read(root, Path.GetDirectoryName(Path.GetFullPath(path)) ?? "");
    }

    public static Model Read(Node root, string dir)
    {
        var objects = root.Kid("Objects") ?? throw new InvalidDataException("the FBX file has no objects in it");
        var byId = new Dictionary<long, Node>();
        foreach (var o in objects.Kids) byId.TryAdd(o.Id, o);
        // connections: child -> parents (with the property they hang on, "" for none)
        var parents = new Dictionary<long, List<(long Id, string Prop)>>();
        var children = new Dictionary<long, List<(long Id, string Prop)>>();
        foreach (var c in root.Kid("Connections")?.All("C") ?? [])
        {
            if (c.Props.Count < 3) continue;
            long ch = Convert.ToInt64(c.Props[1]), pa = Convert.ToInt64(c.Props[2]);
            string prop = c.Props.Count > 3 && c.Props[3] is string s ? s : "";
            (parents.TryGetValue(ch, out var pl) ? pl : parents[ch] = []).Add((pa, prop));
            (children.TryGetValue(pa, out var cl) ? cl : children[pa] = []).Add((ch, prop));
        }
        IEnumerable<Node> ParentsOf(long id, string? name = null) =>
            (parents.GetValueOrDefault(id) ?? []).Select(p => byId.GetValueOrDefault(p.Id)).OfType<Node>().Where(n => name is null || n.Name == name);
        IEnumerable<(Node N, string Prop)> ChildrenOf(long id, string? name = null) =>
            (children.GetValueOrDefault(id) ?? []).Select(c => (N: byId.GetValueOrDefault(c.Id), c.Prop)).Where(c => c.N is not null && (name is null || c.N.Name == name))!;

        // where each node stands: its own transform on its parent's
        var global = new Dictionary<long, Matrix4x4>();
        Matrix4x4 Global(Node m)
        {
            if (global.TryGetValue(m.Id, out var g)) return g;
            global[m.Id] = Matrix4x4.Identity;      // (a loop in a broken file stops here)
            var up = ParentsOf(m.Id, "Model").FirstOrDefault();
            g = Local(m) * (up is null ? Matrix4x4.Identity : Global(up));
            return global[m.Id] = g;
        }
        // the bind pose, when the file has one: where every node stood when the model was bound
        var bind = new Dictionary<long, Matrix4x4>();
        foreach (var pose in objects.All("Pose").Where(p => p.Kind == "BindPose" || p.Str("Type") == "BindPose"))
            foreach (var pn in pose.All("PoseNode"))
            {
                var node = pn.Kid("Node")?.Props.FirstOrDefault();
                var mtx = pn.Doubles("Matrix");
                if (node is not null && mtx.Length == 16) bind.TryAdd(Convert.ToInt64(node), M(mtx));
            }

        var model = new Model();

        // the bones: every limb, and anything a cluster names
        var boneOf = new Dictionary<long, int>();
        var clusters = objects.All("Deformer").Where(d => d.Kind == "Cluster").ToList();
        var linkOf = new Dictionary<long, Matrix4x4>();
        foreach (var cl in clusters)
        {
            var link = cl.Doubles("TransformLink");
            foreach (var b in ChildrenOf(cl.Id, "Model")) if (link.Length == 16) linkOf.TryAdd(b.N.Id, M(link));
        }
        var limbs = objects.All("Model").Where(m => m.Kind is "LimbNode" or "Limb" or "Root" || linkOf.ContainsKey(m.Id)).ToList();
        foreach (var l in limbs) boneOf[l.Id] = boneOf.Count;
        foreach (var l in limbs)
        {
            var at = linkOf.TryGetValue(l.Id, out var lk) ? lk : bind.TryGetValue(l.Id, out var bp) ? bp : Global(l);
            var up = ParentsOf(l.Id, "Model").FirstOrDefault(p => boneOf.ContainsKey(p.Id));
            model.Bones.Add(new Bone(l.Title, up is null ? -1 : boneOf[up.Id], at.Translation));
        }

        // the materials, and the picture each wears
        var matIndex = new Dictionary<long, int>();
        foreach (var mat in objects.All("Material"))
        {
            matIndex[mat.Id] = model.Materials.Count;
            var colour = mat.P("DiffuseColor") ?? mat.P("Diffuse") ?? [0.8, 0.8, 0.8];
            byte[]? pic = null; string? picName = null;
            var tex = ChildrenOf(mat.Id, "Texture").OrderByDescending(t => t.Prop.Contains("Diffuse", StringComparison.OrdinalIgnoreCase) || t.Prop.Contains("BaseColor", StringComparison.OrdinalIgnoreCase)).Select(t => t.N).FirstOrDefault();
            if (tex is not null) (pic, picName) = PictureOf(tex, ChildrenOf(tex.Id, "Video").Select(v => v.N).FirstOrDefault(), dir);
            model.Materials.Add(new Material(mat.Title, pic, picName, colour.Length >= 3 ? new Vector3((float)colour[0], (float)colour[1], (float)colour[2]) : new Vector3(0.8f)));
        }

        // the meshes
        var pos = new List<float>(); var uv = new List<float>(); var idx = new List<int>(); var triMat = new List<int>();
        var vb = new List<int>(); var vw = new List<float>();
        bool anyUv = false, anySkin = false;
        foreach (var geo in objects.All("Geometry").Where(g => g.Kind == "Mesh" || g.Kid("Vertices") is not null))
        {
            var cp = geo.Doubles("Vertices");
            var poly = geo.Ints("PolygonVertexIndex");
            if (cp.Length < 9 || poly.Length < 3) continue;
            var owner = ParentsOf(geo.Id, "Model").FirstOrDefault();
            var place = owner is null ? Matrix4x4.Identity : (bind.TryGetValue(owner.Id, out var ob) ? ob : Global(owner));
            if (owner is not null) place = Geometric(owner) * place;
            // the materials of the node the mesh hangs on, in its order
            var nodeMats = owner is null ? [] : ChildrenOf(owner.Id, "Material").Select(m => matIndex.GetValueOrDefault(m.N.Id, -1)).ToList();
            int[] perPoly = [];
            var lm = geo.Kid("LayerElementMaterial");
            if (lm is not null) perPoly = lm.Ints("Materials");
            bool allSame = lm is null || lm.Str("MappingInformationType") == "AllSame";

            // the UVs: by corner or by point, directly or through a list of indices
            var le = geo.Kid("LayerElementUV");
            double[] uvs = le?.Doubles("UV") ?? []; int[] uvIdx = le?.Ints("UVIndex") ?? [];
            string uvMap = le?.Str("MappingInformationType") ?? "", uvRef = le?.Str("ReferenceInformationType") ?? "";
            bool hasUv = uvs.Length >= 2;
            anyUv |= hasUv;

            // the skin: which bones each point follows
            var weights = new List<(int Bone, float W)>[cp.Length / 3];
            var skin = ChildrenOf(geo.Id, "Deformer").Select(c => c.N).FirstOrDefault(d => d.Kind == "Skin");
            if (skin is not null)
                foreach (var (cl, _) in ChildrenOf(skin.Id, "Deformer"))
                {
                    var bone = ChildrenOf(cl.Id, "Model").Select(m => m.N).FirstOrDefault();
                    if (bone is null || !boneOf.TryGetValue(bone.Id, out int bi)) continue;
                    var ix = cl.Ints("Indexes"); var w = cl.Doubles("Weights");
                    for (int k = 0; k < ix.Length && k < w.Length; k++)
                        if (ix[k] >= 0 && ix[k] < weights.Length && w[k] > 0) (weights[ix[k]] ??= []).Add((bi, (float)w[k]));
                    anySkin = true;
                }

            // a point of ours = a point of the mesh with one UV and one material (a seam makes two)
            var made = new Dictionary<(int Cp, int Uv, int Mat), int>();
            int Corner(int c, int corner, int mat)
            {
                int u = !hasUv ? -1 : uvMap == "ByPolygonVertex" ? (uvRef == "IndexToDirect" && corner < uvIdx.Length ? uvIdx[corner] : corner)
                                                             : (uvRef == "IndexToDirect" && c < uvIdx.Length ? uvIdx[c] : c);
                if (u >= 0 && u * 2 + 1 >= uvs.Length) u = -1;
                if (made.TryGetValue((c, u, mat), out int at)) return at;
                at = pos.Count / 3;
                var p = Vector3.Transform(new Vector3((float)cp[c * 3], (float)cp[c * 3 + 1], (float)cp[c * 3 + 2]), place);
                pos.Add(p.X); pos.Add(p.Y); pos.Add(p.Z);
                uv.Add(u >= 0 ? (float)uvs[u * 2] : 0); uv.Add(u >= 0 ? (float)uvs[u * 2 + 1] : 0);
                var ws = weights[c];
                if (ws is { Count: > 0 }) foreach (var (bb, ww) in ws.OrderByDescending(x => x.W).Take(4).Concat(Enumerable.Repeat((0, 0f), 4)).Take(4)) { vb.Add(bb); vw.Add(ww); }
                else { for (int k = 0; k < 4; k++) { vb.Add(0); vw.Add(0); } }
                return made[(c, u, mat)] = at;
            }
            var face = new List<int>();
            int polyNo = 0;
            for (int i = 0; i < poly.Length; i++)
            {
                int v = poly[i];
                bool last = v < 0;
                if (last) v = ~v;
                if (v * 3 + 2 >= cp.Length) { face.Clear(); continue; }
                face.Add(i); face.Add(v);
                if (!last) continue;
                int local = allSame ? (perPoly.Length > 0 ? perPoly[0] : 0) : polyNo < perPoly.Length ? perPoly[polyNo] : 0;
                int mat = local >= 0 && local < nodeMats.Count ? nodeMats[local] : nodeMats.Count > 0 ? nodeMats[0] : -1;
                // a fan from the first corner: the file's own order of corners
                for (int k = 2; k < face.Count / 2; k++)
                {
                    idx.Add(Corner(face[1], face[0], mat));
                    idx.Add(Corner(face[(k - 1) * 2 + 1], face[(k - 1) * 2], mat));
                    idx.Add(Corner(face[k * 2 + 1], face[k * 2], mat));
                    triMat.Add(mat);
                }
                face.Clear();
                polyNo++;
            }
        }
        if (idx.Count < 3) throw new InvalidDataException("the FBX file has no mesh in it");
        model.Pos = [.. pos]; model.Idx = [.. idx]; model.TriMaterial = [.. triMat];
        model.Uv = anyUv ? [.. uv] : null;
        if (anySkin)
        {
            model.VertBones = [.. vb]; model.VertWeights = [.. vw];
            for (int i = 0; i < vw.Count; i += 4) if (vw[i] <= 0) model.Unweighted++;
        }
        return model;
    }

    /// <summary>A texture's picture: inside the file, else the file it names beside the model (or in a folder next to it).</summary>
    static (byte[]?, string?) PictureOf(Node tex, Node? video, string dir)
    {
        if (video?.Kid("Content")?.Props.FirstOrDefault() is byte[] { Length: > 16 } inside)
            return (inside, Path.GetFileName(video.Str("RelativeFilename") is { Length: > 0 } r ? r : video.Str("Filename")));
        foreach (var name in new[] { tex.Str("RelativeFilename"), tex.Str("FileName"), video?.Str("RelativeFilename") ?? "", video?.Str("Filename") ?? "" })
        {
            if (name.Length == 0) continue;
            var file = name.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
            foreach (var guess in new[] { Path.IsPathRooted(file) ? file : Path.Combine(dir, file), Path.Combine(dir, Path.GetFileName(file)), Path.Combine(dir, "textures", Path.GetFileName(file)), Path.Combine(dir, "Textures", Path.GetFileName(file)) })
            {
                try { if (File.Exists(guess)) return (File.ReadAllBytes(guess), Path.GetFileName(guess)); }
                catch { }
            }
        }
        return (null, null);
    }

    // ── transforms ──────────────────────────────────────────────────────────────────────────

    /// <summary>16 numbers as the file keeps a matrix (its place in the last four, as System.Numerics has it).</summary>
    static Matrix4x4 M(double[] m) => new((float)m[0], (float)m[1], (float)m[2], (float)m[3], (float)m[4], (float)m[5], (float)m[6], (float)m[7],
                                          (float)m[8], (float)m[9], (float)m[10], (float)m[11], (float)m[12], (float)m[13], (float)m[14], (float)m[15]);

    static Vector3 V(double[]? v, float or) => v is { Length: >= 3 } ? new((float)v[0], (float)v[1], (float)v[2]) : new(or);

    /// <summary>A turn in degrees, in the node's order (row vectors: the first axis is the first one applied).</summary>
    static Matrix4x4 Turn(Vector3 deg, int order)
    {
        const float k = MathF.PI / 180f;
        var x = Matrix4x4.CreateRotationX(deg.X * k); var y = Matrix4x4.CreateRotationY(deg.Y * k); var z = Matrix4x4.CreateRotationZ(deg.Z * k);
        return order switch
        {
            1 => x * z * y,     // XZY
            2 => y * z * x,     // YZX
            3 => y * x * z,     // YXZ
            4 => z * x * y,     // ZXY
            5 => z * y * x,     // ZYX
            _ => x * y * z,     // XYZ
        };
    }

    /// <summary>A node's own transform, as the FBX SDK makes it: T·Roff·Rp·Rpre·R·Rpost⁻¹·Rp⁻¹·Soff·Sp·S·Sp⁻¹ (here in row vectors, the other way round).</summary>
    static Matrix4x4 Local(Node m)
    {
        int order = (int)(m.P("RotationOrder")?.FirstOrDefault() ?? 0);
        var t = Matrix4x4.CreateTranslation(V(m.P("Lcl Translation"), 0));
        var r = Turn(V(m.P("Lcl Rotation"), 0), order);
        var s = Matrix4x4.CreateScale(V(m.P("Lcl Scaling"), 1));
        var pre = Turn(V(m.P("PreRotation"), 0), 0);
        var post = Turn(V(m.P("PostRotation"), 0), 0);
        var rp = Matrix4x4.CreateTranslation(V(m.P("RotationPivot"), 0));
        var roff = Matrix4x4.CreateTranslation(V(m.P("RotationOffset"), 0));
        var sp = Matrix4x4.CreateTranslation(V(m.P("ScalingPivot"), 0));
        var soff = Matrix4x4.CreateTranslation(V(m.P("ScalingOffset"), 0));
        Matrix4x4.Invert(post, out var postI); Matrix4x4.Invert(rp, out var rpI); Matrix4x4.Invert(sp, out var spI);
        return spI * s * sp * soff * rpI * postI * r * pre * rp * roff * t;
    }

    /// <summary>What moves a node's mesh but not the nodes under it.</summary>
    static Matrix4x4 Geometric(Node m) =>
        Matrix4x4.CreateScale(V(m.P("GeometricScaling"), 1)) * Turn(V(m.P("GeometricRotation"), 0), 0) * Matrix4x4.CreateTranslation(V(m.P("GeometricTranslation"), 0));
}
