using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace MiniNinjas.Mods;

/// <summary>A studio-frame vertex: a position and a UV.</summary>
/// <summary>
/// ⚠ DOUBLE, not float. Python parses OBJ coordinates as doubles and keeps double precision all
/// the way through the transform, narrowing to float32 only when the vertex buffer is packed.
/// Holding these as float instead rounds at every step and the output diverges from the baker's
/// byte for byte — which is how this was caught.
/// </summary>
public readonly record struct ObjVert((double X, double Y, double Z) P, (double U, double V) T);

/// <summary>
/// The PRM mesh path, ported from the Python baker (load_obj_text / decimate / build_v40 /
/// build_v52 / build_index / patch_prm / patch_prm_pack).
/// <para>
/// Every constant and byte offset here was established empirically against real chunks and is
/// carried over with its reasoning — these are not things to re-derive by guessing.
/// </para>
/// </summary>
public static class Prm
{
    // ── OBJ ─────────────────────────────────────────────────────────────────────────────────
    /// <summary>
    /// Positions and UVs with unified v/vt indexing: a position reused with a different UV becomes
    /// its own vertex, because that is what a vertex buffer needs. Faces are fanned to triangles
    /// and negative (relative) indices are supported.
    /// </summary>
    public static (List<ObjVert> verts, List<int> tris) LoadObj(string objText)
    {
        var pos = new List<(double, double, double)>();
        var uv = new List<(double, double)>();
        var map = new Dictionary<(int, int), int>();
        var verts = new List<ObjVert>();
        var tris = new List<int>();

        foreach (var raw in objText.Split('\n'))
        {
            var t = raw.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (t.Length == 0) continue;
            if (t[0] == "v" && t.Length >= 4)
                pos.Add((F(t[1]), F(t[2]), F(t[3])));
            else if (t[0] == "vt" && t.Length >= 3)
                uv.Add((F(t[1]), F(t[2])));
            else if (t[0] == "f")
            {
                var face = new List<int>();
                for (int i = 1; i < t.Length; i++)
                {
                    var p = t[i].Split('/');
                    int vi = int.Parse(p[0]);
                    vi = vi > 0 ? vi - 1 : pos.Count + vi;
                    int ti = -1;
                    if (p.Length > 1 && p[1].Length > 0)
                    {
                        ti = int.Parse(p[1]);
                        ti = ti > 0 ? ti - 1 : uv.Count + ti;
                    }
                    var key = (vi, ti);
                    if (!map.TryGetValue(key, out int idx))
                    {
                        idx = map[key] = verts.Count;
                        verts.Add(new ObjVert(pos[vi], ti >= 0 ? uv[ti] : (0.0, 0.0)));
                    }
                    face.Add(idx);
                }
                for (int k = 1; k < face.Count - 1; k++)
                { tris.Add(face[0]); tris.Add(face[k]); tris.Add(face[k + 1]); }
            }
        }
        return (verts, tris);

        static double F(string s) => double.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Vertex-clustering decimation down to a triangle budget.
    /// ⚠ The index count field is a u16, so the vertex count must stay under 65535 as well as the
    /// triangle budget — both conditions have to hold before a grid size is accepted.
    /// </summary>
    public static (List<ObjVert> verts, List<int> tris) Decimate(
        List<ObjVert> verts, List<int> tris, int maxTris)
    {
        if (tris.Count / 3 <= maxTris && verts.Count < 65535) return (verts, tris);

        double loX = verts.Min(v => v.P.X), loY = verts.Min(v => v.P.Y), loZ = verts.Min(v => v.P.Z);
        double span = Math.Max(Math.Max(verts.Max(v => v.P.X) - loX, verts.Max(v => v.P.Y) - loY),
                               verts.Max(v => v.P.Z) - loZ);
        if (span <= 0) span = 1.0;

        for (int n = 192; n >= 8; n = (int)(n * 0.85))
        {
            double cell = span / n;
            var cmap = new Dictionary<(int, int, int), int>();
            var remap = new int[verts.Count];
            var acc = new List<(double x, double y, double z, int n)>();
            var firstUv = new List<(double, double)>();

            for (int i = 0; i < verts.Count; i++)
            {
                var p = verts[i].P;
                var key = ((int)((p.X - loX) / cell), (int)((p.Y - loY) / cell), (int)((p.Z - loZ) / cell));
                if (!cmap.TryGetValue(key, out int ci))
                {
                    ci = cmap[key] = cmap.Count;
                    acc.Add((0, 0, 0, 0));
                    firstUv.Add(verts[i].T);
                }
                var a = acc[ci];
                acc[ci] = (a.x + p.X, a.y + p.Y, a.z + p.Z, a.n + 1);
                remap[i] = ci;
            }

            var nv = new List<ObjVert>(cmap.Count);
            for (int i = 0; i < acc.Count; i++)
                nv.Add(new ObjVert((acc[i].x / acc[i].n, acc[i].y / acc[i].n, acc[i].z / acc[i].n), firstUv[i]));

            var nt = new List<int>();
            var seen = new HashSet<(int, int, int)>();
            for (int k = 0; k + 2 < tris.Count; k += 3)
            {
                int a = remap[tris[k]], b = remap[tris[k + 1]], c = remap[tris[k + 2]];
                if (a == b || b == c || a == c) continue;
                var s = new[] { a, b, c }; Array.Sort(s);
                if (!seen.Add((s[0], s[1], s[2]))) continue;
                nt.Add(a); nt.Add(b); nt.Add(c);
            }
            if (nt.Count / 3 <= maxTris && nv.Count < 65535) return (nv, nt);
        }
        throw new InvalidOperationException("decimation failed to reach the index budget");
    }

    // ── normals ─────────────────────────────────────────────────────────────────────────────
    static (double, double, double) FaceNormal((double X, double Y, double Z) a,
                                               (double X, double Y, double Z) b,
                                               (double X, double Y, double Z) c)
    {
        double ux = b.X - a.X, uy = b.Y - a.Y, uz = b.Z - a.Z;
        double vx = c.X - a.X, vy = c.Y - a.Y, vz = c.Z - a.Z;
        double nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx;
        double l = Math.Sqrt(nx * nx + ny * ny + nz * nz);
        return l > 1e-9 ? (nx / l, ny / l, nz / l) : (0.0, 0.0, 1.0);
    }

    /// <summary>
    /// Smooth per-vertex normals from the winding.
    /// ⚠ These replace the old behaviour of copying ONE template vertex's normal onto every new
    /// vertex, which froze the whole imported mesh to a single original face's lighting — the
    /// "shader looks off in different lights" bug reported on Shun's bow.
    /// </summary>
    public static List<(double, double, double)> ComputeVertexNormals(
        IReadOnlyList<(double X, double Y, double Z)> positions, IReadOnlyList<int> tris)
    {
        var acc = new (double x, double y, double z)[positions.Count];
        for (int i = 0; i + 2 < tris.Count; i += 3)
        {
            int a = tris[i], b = tris[i + 1], c = tris[i + 2];
            var (nx, ny, nz) = FaceNormal(positions[a], positions[b], positions[c]);
            foreach (int k in stackalloc[] { a, b, c })
                acc[k] = (acc[k].x + nx, acc[k].y + ny, acc[k].z + nz);
        }
        var outp = new List<(double, double, double)>(positions.Count);
        foreach (var (nx, ny, nz) in acc)
        {
            double l = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            outp.Add(l > 1e-9 ? (nx / l, ny / l, nz / l) : (0.0, 0.0, 1.0));
        }
        return outp;
    }

    /// <summary>
    /// Unit normal to the 4 bytes of the D3DCOLOR-typed NORMAL element.
    /// ⚠ Channel order is byte0←z, byte1←x, byte2←y, signed/127 — calibrated against real chunk 278
    /// face normals. It is not the obvious x,y,z order.
    /// </summary>
    public static byte[] PackNormalD3DColor((double x, double y, double z) n)
    {
        static sbyte Enc(double v) => (sbyte)Math.Clamp((int)Math.Round(v * 127, MidpointRounding.AwayFromZero), -127, 127);
        return [(byte)Enc(n.z), (byte)Enc(n.x), (byte)Enc(n.y), 0];
    }

    // ── vertex buffers ──────────────────────────────────────────────────────────────────────
    /// <summary>
    /// V40 stream-0: POSITION(FLOAT3)@0, NORMAL(D3DCOLOR)@12, COLOR3(D3DCOLOR)@16,
    /// TEXCOORD0(FLOAT2)@20, TANGENT@28, BINORMAL@32, TEXCOORD1@36.
    /// ⚠ COLOR3 is forced to white: the template's own value is often a dark baked-shadow colour,
    /// which is what made imported meshes look "way too dark". TANGENT/BINORMAL are carried over.
    /// ⚠ OBJ's V runs bottom-up, so it is written as 1-v.
    /// </summary>
    public static byte[] BuildV40(IReadOnlyList<(double X, double Y, double Z)> positions,
                                  IReadOnlyList<(double U, double V)> uvs,
                                  byte[] tpl, IReadOnlyList<int>? tris)
    {
        var normals = tris is { Count: > 0 } ? ComputeVertexNormals(positions, tris) : null;
        var outp = new byte[positions.Count * 40];
        for (int i = 0; i < positions.Count; i++)
        {
            int o = i * 40;
            tpl.CopyTo(outp, o);
            BinaryPrimitives.WriteSingleLittleEndian(outp.AsSpan(o), (float)positions[i].X);
            BinaryPrimitives.WriteSingleLittleEndian(outp.AsSpan(o + 4), (float)positions[i].Y);
            BinaryPrimitives.WriteSingleLittleEndian(outp.AsSpan(o + 8), (float)positions[i].Z);
            if (normals is not null)
            {
                PackNormalD3DColor(normals[i]).CopyTo(outp, o + 12);
                outp[o + 16] = outp[o + 17] = outp[o + 18] = outp[o + 19] = 0xff;
            }
            BinaryPrimitives.WriteSingleLittleEndian(outp.AsSpan(o + 20), (float)uvs[i].U);
            BinaryPrimitives.WriteSingleLittleEndian(outp.AsSpan(o + 24), (float)(1.0 - uvs[i].V));
        }
        return outp;
    }

    /// <summary>
    /// V52 rigid single-bone: POS@0, WEIGHTS@12, BONEIDX@24, NORMAL@28, COLOR@32, UV0@36.
    /// ⚠ <paramref name="boneIdx"/> is a LOCAL palette slot for this vertex chunk, not a global
    /// skeleton bone — each V52 chunk has its own slot→bone remap. 0 happens to be right for the
    /// backpack; Shun's bow is not uniformly 0 and passes its own.
    /// </summary>
    public static byte[] BuildV52(IReadOnlyList<(double X, double Y, double Z)> positions,
                                  IReadOnlyList<(double U, double V)> uvs,
                                  byte[] tpl, int boneIdx, IReadOnlyList<int>? tris)
    {
        var normals = tris is { Count: > 0 } ? ComputeVertexNormals(positions, tris) : null;
        var outp = new byte[positions.Count * 52];
        for (int i = 0; i < positions.Count; i++)
        {
            int o = i * 52;
            tpl.CopyTo(outp, o);
            BinaryPrimitives.WriteSingleLittleEndian(outp.AsSpan(o), (float)positions[i].X);
            BinaryPrimitives.WriteSingleLittleEndian(outp.AsSpan(o + 4), (float)positions[i].Y);
            BinaryPrimitives.WriteSingleLittleEndian(outp.AsSpan(o + 8), (float)positions[i].Z);
            BinaryPrimitives.WriteSingleLittleEndian(outp.AsSpan(o + 12), 1.0f);   // fully bound
            BinaryPrimitives.WriteSingleLittleEndian(outp.AsSpan(o + 16), 0.0f);
            BinaryPrimitives.WriteSingleLittleEndian(outp.AsSpan(o + 20), 0.0f);
            outp[o + 24] = outp[o + 25] = outp[o + 26] = outp[o + 27] = (byte)boneIdx;
            if (normals is not null)
            {
                PackNormalD3DColor(normals[i]).CopyTo(outp, o + 28);
                outp[o + 32] = outp[o + 33] = outp[o + 34] = outp[o + 35] = 0xff;
            }
            BinaryPrimitives.WriteSingleLittleEndian(outp.AsSpan(o + 36), (float)uvs[i].U);
            BinaryPrimitives.WriteSingleLittleEndian(outp.AsSpan(o + 40), (float)(1.0 - uvs[i].V));
        }
        return outp;
    }

    /// <summary>Index buffer: a u16 carried from the original, the count, the indices, pad to 16.</summary>
    public static byte[] BuildIndex(IReadOnlyList<int> tris, ushort unk0)
    {
        int n = 4 + tris.Count * 2;
        int padded = (n + 15) / 16 * 16;
        var outp = new byte[padded];
        BinaryPrimitives.WriteUInt16LittleEndian(outp, unk0);
        BinaryPrimitives.WriteUInt16LittleEndian(outp.AsSpan(2), (ushort)tris.Count);
        for (int i = 0; i < tris.Count; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(outp.AsSpan(4 + i * 2), (ushort)tris[i]);
        return outp;
    }

    // ── chunk-space transforms ──────────────────────────────────────────────────────────────
    /// <summary>
    /// ⚠ CHUNK-307 SPECIFIC — the sword only. A fixed axis permute plus offset, derived
    /// empirically; round-trips against the real chunk with ~0.0005 units of error. Every other
    /// target must use its own affine (see <see cref="MakeToChunk"/>): reusing this one for the
    /// hammer and flute is what put imported models in the wrong place and at the wrong size, even
    /// though they looked right in the studio.
    /// </summary>
    public static (double, double, double) FlatToChunk((double X, double Y, double Z) v)
    {
        const double px = -17.209685, py = 5.062502, pz = -10.140867;
        double qx = v.X - px, qy = v.Y - py, qz = v.Z - pz;
        return (qz, qx, qy);
    }

    /// <summary>
    /// Build a studio→chunk-local map from the 4x3 affine subjects_recipe.json stores for a part,
    /// where <c>studio = chunk_local @ M[:3] + M[3]</c>. Returns its inverse.
    /// </summary>
    public static Func<(double, double, double), (double, double, double)> MakeToChunk(double[][] affine)
    {
        var m = Invert3x3(affine);
        double tx = affine[3][0], ty = affine[3][1], tz = affine[3][2];
        return v =>
        {
            double dx = v.Item1 - tx, dy = v.Item2 - ty, dz = v.Item3 - tz;
            return (dx * m[0][0] + dy * m[1][0] + dz * m[2][0],
                    dx * m[0][1] + dy * m[1][1] + dz * m[2][1],
                    dx * m[0][2] + dy * m[1][2] + dz * m[2][2]);
        };
    }

    static double[][] Invert3x3(double[][] M)
    {
        double a = M[0][0], b = M[0][1], c = M[0][2];
        double d = M[1][0], e = M[1][1], f = M[1][2];
        double g = M[2][0], h = M[2][1], i = M[2][2];
        double det = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
        return
        [
            [(e * i - f * h) / det, (c * h - b * i) / det, (b * f - c * e) / det],
            [(f * g - d * i) / det, (a * i - c * g) / det, (c * d - a * f) / det],
            [(d * h - e * g) / det, (b * g - a * h) / det, (a * e - b * d) / det],
        ];
    }

    // ── the PRM file ────────────────────────────────────────────────────────────────────────
    /// <summary>TOC helpers over a PRM's 16-byte entry table.</summary>
    public sealed class Writer(List<byte> prm)
    {
        public List<byte> Data { get; } = prm;
        readonly int _toc = BinaryPrimitives.ReadInt32LittleEndian(CollectionsMarshal.AsSpan(prm));
        public int Count { get; } =
            BinaryPrimitives.ReadInt32LittleEndian(CollectionsMarshal.AsSpan(prm)[4..]);

        public (uint off, uint size, uint flags, uint pad) Entry(int i)
        {
            var s = CollectionsMarshal.AsSpan(Data)[(_toc + i * 16)..];
            return (BinaryPrimitives.ReadUInt32LittleEndian(s),
                    BinaryPrimitives.ReadUInt32LittleEndian(s[4..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(s[8..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(s[12..]));
        }

        public void SetEntry(int i, int off, int size)
        {
            var s = CollectionsMarshal.AsSpan(Data)[(_toc + i * 16)..];
            BinaryPrimitives.WriteUInt32LittleEndian(s, (uint)off);
            BinaryPrimitives.WriteUInt32LittleEndian(s[4..], (uint)size);
        }

        public void Align16() { while (Data.Count % 16 != 0) Data.Add(0); }

        /// <summary>
        /// The 16-byte record that repeats the vertex and index counts.
        /// ⚠ Searched in a window around the vertex chunk, matching on the counts themselves — the
        /// sidecar is near its chunk but not at a fixed offset from it.
        /// </summary>
        public (int index, int off) FindSidecar(int vc, int ic)
        {
            for (int i = Math.Max(0, vc - 4); i < Math.Min(Count, vc + 5); i++)
            {
                var (off, sz, _, _) = Entry(i);
                if (sz != 16) continue;
                var s = CollectionsMarshal.AsSpan(Data)[(int)off..];
                if (BinaryPrimitives.ReadUInt32LittleEndian(s[4..]) == vc &&
                    BinaryPrimitives.ReadUInt32LittleEndian(s[12..]) == ic)
                    return (i, (int)off);
            }
            throw new KeyNotFoundException($"no sidecar for {vc}/{ic}");
        }
    }

    /// <summary>
    /// Replace a V40 mesh in a PRM.
    /// ⚠ <paramref name="doubleSided"/> emits every triangle in BOTH windings — needed where the
    /// material culls the winding the OBJ happens to use, which made the hammer look hollow. The
    /// normals are computed from the ORIGINAL single-winding triangles: doubling first would cancel
    /// every shared vertex's normal to exactly zero, since each face is negated by its own reverse.
    /// </summary>
    public static byte[] PatchPrm(byte[] prm, List<ObjVert> verts, List<int> tris,
                                  IEnumerable<(int vc, int ic)> targets,
                                  IEnumerable<int>? hide = null,
                                  Func<(double, double, double), (double, double, double)>? toChunk = null,
                                  bool doubleSided = false,
                                  Action<string>? log = null)
    {
        var data = new List<byte>(prm);
        var w = new Writer(data);
        var uvs = verts.Select(v => v.T).ToList();
        toChunk ??= FlatToChunk;

        var idxTris = tris;
        if (doubleSided)
        {
            idxTris = new List<int>(tris);
            for (int i = 0; i + 2 < tris.Count; i += 3)
            { idxTris.Add(tris[i]); idxTris.Add(tris[i + 2]); idxTris.Add(tris[i + 1]); }
        }

        foreach (var (vc, ic) in targets)
        {
            var (voff, _, _, _) = w.Entry(vc);
            var (ioff, _, _, _) = w.Entry(ic);
            var tpl = data.GetRange((int)voff, 40).ToArray();
            ushort unk0 = BinaryPrimitives.ReadUInt16LittleEndian(CollectionsMarshal.AsSpan(data)[(int)ioff..]);

            var mapped = verts.Select(v => toChunk(v.P)).ToList();
            var vbuf = BuildV40(mapped, uvs, tpl, tris);
            var ibuf = BuildIndex(idxTris, unk0);

            w.Align16(); int vpos = data.Count; data.AddRange(vbuf);
            w.Align16(); int ipos = data.Count; data.AddRange(ibuf);
            w.SetEntry(vc, vpos, vbuf.Length);
            w.SetEntry(ic, ipos, ibuf.Length);

            var (sci, scoff) = w.FindSidecar(vc, ic);
            int nverts = vbuf.Length / 40;
            var sp = CollectionsMarshal.AsSpan(data)[scoff..];
            BinaryPrimitives.WriteUInt32LittleEndian(sp, (uint)nverts);
            BinaryPrimitives.WriteUInt32LittleEndian(sp[8..], (uint)nverts);
            log?.Invoke($"  {vc}/{ic}: V40 {vbuf.Length}B, IDX {ibuf.Length}B, sidecar {sci} count={nverts}");
        }

        Hide(data, w, hide, log);
        return data.ToArray();
    }

    /// <summary>Replace a V52 (skinned) mesh. Identity coordinate mapping: studio local == chunk local.</summary>
    public static byte[] PatchPrmPack(byte[] prm, List<ObjVert> verts, List<int> tris,
                                      IEnumerable<(int vc, int ic)> targets,
                                      IEnumerable<int>? hide = null, int boneIdx = 0,
                                      Action<string>? log = null)
    {
        var data = new List<byte>(prm);
        var w = new Writer(data);
        var uvs = verts.Select(v => v.T).ToList();
        var positions = verts.Select(v => v.P).ToList();

        foreach (var (vc, ic) in targets)
        {
            var (voff, _, _, _) = w.Entry(vc);
            var (ioff, _, _, _) = w.Entry(ic);
            var tpl = data.GetRange((int)voff, 52).ToArray();
            ushort unk0 = BinaryPrimitives.ReadUInt16LittleEndian(CollectionsMarshal.AsSpan(data)[(int)ioff..]);

            var vbuf = BuildV52(positions, uvs, tpl, boneIdx, tris);
            var ibuf = BuildIndex(tris, unk0);

            w.Align16(); int vpos = data.Count; data.AddRange(vbuf);
            w.Align16(); int ipos = data.Count; data.AddRange(ibuf);
            w.SetEntry(vc, vpos, vbuf.Length);
            w.SetEntry(ic, ipos, ibuf.Length);

            var (sci, scoff) = w.FindSidecar(vc, ic);
            int nverts = vbuf.Length / 52;
            var sp = CollectionsMarshal.AsSpan(data)[scoff..];
            BinaryPrimitives.WriteUInt32LittleEndian(sp, (uint)nverts);
            BinaryPrimitives.WriteUInt32LittleEndian(sp[8..], (uint)nverts);
            log?.Invoke($"  {vc}/{ic}: V52 {vbuf.Length}B, IDX {ibuf.Length}B, sidecar {sci} count={nverts}");
        }

        Hide(data, w, hide, log);
        return data.ToArray();
    }

    /// <summary>Point the given chunks at one shared run of zeroes, so they draw nothing.</summary>
    static void Hide(List<byte> data, Writer w, IEnumerable<int>? hide, Action<string>? log)
    {
        var list = hide?.ToList();
        if (list is null || list.Count == 0) return;
        int sz = list.Max(i => (int)w.Entry(i).size);
        w.Align16();
        int blob = data.Count;
        data.AddRange(new byte[sz]);
        foreach (int i in list) w.SetEntry(i, blob, (int)w.Entry(i).size);
        log?.Invoke($"  hidden: {string.Join(", ", list)}");
    }
}
