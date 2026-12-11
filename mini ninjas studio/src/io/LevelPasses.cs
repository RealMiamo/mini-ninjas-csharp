using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using MiniNinjas.Mods;

namespace MiniNinjas.Studio.IO;

// ═════════════════════════════════════════════════════════════════════════════════════════════
//  The Python level builder's lower layers, ported for Build & Play (the author chose the port,
//  2026-11-30). Each class is the namesake Python module, same algorithms and same order, so the
//  output can be compared against Python's byte for byte on the same input:
//    Prm        level_editor._prm_toc/_chunk + asset_library mesh/part/chunk helpers
//    Mat        sword_material_split .MAT reading (material name, diffuse TXID)
//    SceneGraph scene_graph.py (GMS <-> PRP pairing, the GMS table)
//    Oct        oct_trees.py + bounds._object_count (the static collision trees)
//    Coll       asset_library collision takeover (_strips, _quantiser, take_over_collision)
//    Bounds     level_editor._bounding_blocks / _bounding_matrices + ancestor_matrix
// ═════════════════════════════════════════════════════════════════════════════════════════════

/// <summary>Little-endian reads and writes on a byte array.</summary>
static class LE32
{
    public static uint U(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o));
    public static int I(byte[] b, int o) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(o));
    public static ushort H(byte[] b, int o) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o));
    public static float F(byte[] b, int o) => BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(o));
    public static void PutU(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), v);
    public static void PutH(byte[] b, int o, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o), v);
    public static void PutF(byte[] b, int o, float v) => BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(o), v);
    public static uint[] Words(byte[] b, int o, int n) { var w = new uint[n]; for (int i = 0; i < n; i++) w[i] = U(b, o + i * 4); return w; }
    /// <summary>Python's round(): half to even.</summary>
    public static int Round(double v) => (int)Math.Round(v, MidpointRounding.ToEven);
}

/// <summary>One mesh pass of a prop (asset_library._mesh_from_desc / prop_parts).</summary>
sealed class PrmPart
{
    public int Desc;
    public byte[] Verts = [], Idx = [];
    public int VCount, Stride, Material;
    public uint Flags;
    public uint[] Words = [];
    public uint[] Sidecar = [];
    public string Name = "";
    public bool Collision;
    /// <summary>The diffuse TXID of its material (for importing it), whether it is engine helper geometry, whether its material draws both faces.</summary>
    public int? Txid;
    public bool Helper, MatTwoSided;

    public IEnumerable<(double X, double Y, double Z)> Positions()
    {
        for (int i = 0; i < VCount; i++)
            yield return (LE32.F(Verts, i * Stride), LE32.F(Verts, i * Stride + 4), LE32.F(Verts, i * Stride + 8));
    }
}

static class Prm
{
    public const uint PrimMagic = 0x00070100;
    public const uint DescMagicHi = 0x0008;
    public const string CollisionMaterial = "_Glacier/Collision";

    public static (int Toc, int Num) Toc(byte[] prm)
    {
        if (prm.Length < 16) return (0, 0);
        int toc = (int)LE32.U(prm, 0), num = (int)LE32.U(prm, 4);
        if (num <= 0 || (long)toc + num * 16L > prm.Length) return (0, 0);
        return (toc, num);
    }

    public static int? Chunk(byte[] prm, int toc, int i, int? want = null)
    {
        int off = (int)LE32.U(prm, toc + i * 16), sz = (int)LE32.U(prm, toc + i * 16 + 4);
        if ((long)off + sz > prm.Length || (want is { } w && sz != w)) return null;
        return off;
    }

    public static int StrideOf(int vsz, int vcount)
    {
        foreach (var trailer in new[] { 0, 8 })
            if (vcount != 0 && (vsz - trailer) % vcount == 0)
            {
                int st = (vsz - trailer) / vcount;
                if (st >= 12 && st <= 64) return st;
            }
        return 0;
    }

    public static PrmPart? MeshFromDesc(byte[] prm, int toc, int num, int did)
    {
        if (Chunk(prm, toc, did, 64) is not { } dOff) return null;
        var dw = LE32.Words(prm, dOff, 16);
        if ((dw[0] >> 16) != DescMagicHi) return null;
        if (!(dw[10] > 0 && dw[10] < num) || Chunk(prm, toc, (int)dw[10], 16) is not { } mo) return null;
        int sid = (int)LE32.U(prm, mo);
        if (!(sid > 0 && sid < num) || Chunk(prm, toc, sid, 16) is not { } so) return null;
        var sc = LE32.Words(prm, so, 4);
        int vcount = (int)sc[0], vchunk = (int)sc[1], ichunk = (int)sc[3];
        if (!(vchunk > 0 && vchunk < num && ichunk > 0 && ichunk < num && vcount != 0)) return null;
        int vo = (int)LE32.U(prm, toc + vchunk * 16), vsz = (int)LE32.U(prm, toc + vchunk * 16 + 4);
        int io = (int)LE32.U(prm, toc + ichunk * 16), isz = (int)LE32.U(prm, toc + ichunk * 16 + 4);
        int stride = StrideOf(vsz, vcount);
        if ((long)vo + vsz > prm.Length || (long)io + isz > prm.Length || stride == 0) return null;
        return new PrmPart
        {
            Desc = did, Verts = prm.AsSpan(vo, vsz).ToArray(), Idx = prm.AsSpan(io, isz).ToArray(), VCount = vcount, Stride = stride,
            Material = (int)(dw[4] >> 16), Flags = dw[5], Words = dw, Sidecar = sc,
        };
    }

    /// <summary>Every pass of a prop (asset_library.prop_parts).</summary>
    public static List<PrmPart> PropParts(byte[] prm, byte[] mat, int prim)
    {
        var (toc, num) = Toc(prm);
        var outp = new List<PrmPart>();
        if (Chunk(prm, toc, prim, 64) is not { } off) return outp;
        var w = LE32.Words(prm, off, 16);
        if (w[0] != PrimMagic || w[5] == 0 || !(w[6] > 0 && w[6] < num)) return outp;
        int lo = (int)LE32.U(prm, toc + (int)w[6] * 16), lsz = (int)LE32.U(prm, toc + (int)w[6] * 16 + 4);
        if ((long)lo + lsz > prm.Length) return outp;
        int n = Math.Min(lsz / 4, (int)Math.Max(w[5], 1));
        for (int k = 0; k < n; k++)
        {
            var m = MeshFromDesc(prm, toc, num, (int)LE32.U(prm, lo + k * 4));
            if (m is null) continue;
            m.Name = Mat.Name(mat, m.Material);
            m.Collision = m.Name == CollisionMaterial;
            m.Txid = Mat.DiffuseTxid(mat, m.Material);
            m.Helper = m.Name.StartsWith("_Glacier/", StringComparison.Ordinal);
            outp.Add(m);
        }
        return outp;
    }

    /// <summary>Every prim header chunk: id → (offset, 16 words).</summary>
    public static Dictionary<int, (int Off, uint[] W)> PrimHeadersAll(byte[] prm)
    {
        var (toc, num) = Toc(prm);
        var outd = new Dictionary<int, (int, uint[])>();
        for (int cid = 0; cid < num; cid++)
        {
            if (Chunk(prm, toc, cid, 64) is not { } o) continue;
            if (LE32.U(prm, o) != PrimMagic) continue;
            outd[cid] = (o, LE32.Words(prm, o, 16));
        }
        return outd;
    }

    /// <summary>Every material used on a mesh with this vertex stride, in file order.</summary>
    public static List<int> StrideMaterials(byte[] prm, int stride)
    {
        var (toc, num) = Toc(prm);
        var outl = new List<int>(); var seen = new HashSet<int>();
        for (int cid = 0; cid < num; cid++)
        {
            if (Chunk(prm, toc, cid, 64) is not { } o) continue;
            var w = LE32.Words(prm, o, 16);
            if ((w[0] >> 16) != DescMagicHi) continue;
            if (!(w[10] > 0 && w[10] < num) || Chunk(prm, toc, (int)w[10], 16) is not { } mo) continue;
            int sid = (int)LE32.U(prm, mo);
            if (!(sid > 0 && sid < num) || Chunk(prm, toc, sid, 16) is not { } so) continue;
            int vc = (int)LE32.U(prm, so), vch = (int)LE32.U(prm, so + 4);
            if (!(vc != 0 && vch > 0 && vch < num)) continue;
            int vsz = (int)LE32.U(prm, toc + vch * 16 + 4);
            if (vsz / vc == stride)
            {
                int m = (int)(w[4] >> 16);
                if (seen.Add(m)) outl.Add(m);
            }
        }
        return outl;
    }

    static List<(int, int, int)> Triangles(byte[] idx)
    {
        var t = new List<(int, int, int)>();
        if (idx.Length < 4) return t;
        int count = LE32.H(idx, 2);
        if (4 + count * 2 > idx.Length) return t;
        for (int i = 0; i + 2 < count; i += 3) t.Add((LE32.H(idx, 4 + i * 2), LE32.H(idx, 6 + i * 2), LE32.H(idx, 8 + i * 2)));
        return t;
    }

    /// <summary>Does the part have an edge used by exactly one triangle? (is_open_sheet)</summary>
    public static bool IsOpenSheet(byte[] idx)
    {
        var tris = Triangles(idx);
        if (tris.Count == 0) return false;
        var seen = new Dictionary<(int, int), int>();
        foreach (var (a, b, c) in tris)
            foreach (var (p, q) in new[] { (a, b), (b, c), (c, a) })
            {
                var k = (Math.Min(p, q), Math.Max(p, q));
                seen[k] = seen.GetValueOrDefault(k) + 1;
            }
        return seen.Values.Any(v => v == 1);
    }

    /// <summary>The same triangle list with every triangle turned to face the other way, or null if it is not one.</summary>
    public static byte[]? ReversedIdx(byte[] idx)
    {
        if (idx.Length < 4) return null;
        int count = LE32.H(idx, 2);
        if (count == 0 || count % 3 != 0 || 4 + count * 2 > idx.Length) return null;
        var o = (byte[])idx.Clone();
        for (int i = 0; i < count; i += 3)
        {
            LE32.PutH(o, 4 + (i + 1) * 2, (ushort)LE32.H(idx, 4 + (i + 2) * 2));
            LE32.PutH(o, 4 + (i + 2) * 2, (ushort)LE32.H(idx, 4 + (i + 1) * 2));
        }
        return o;
    }

    public static byte[] DoubleSidedIdx(byte[] idx)
    {
        if (idx.Length < 4) return idx;
        int head = LE32.H(idx, 0), count = LE32.H(idx, 2);
        if (count % 3 != 0 || 4 + count * 2 > idx.Length) return idx;
        var ix = new int[count];
        for (int i = 0; i < count; i++) ix[i] = LE32.H(idx, 4 + i * 2);
        var both = new List<int>(ix);
        for (int i = 0; i < count; i += 3) { both.Add(ix[i]); both.Add(ix[i + 2]); both.Add(ix[i + 1]); }
        if (both.Count > 0xFFFF) return idx;
        var o = new byte[4 + both.Count * 2];
        LE32.PutH(o, 0, (ushort)head); LE32.PutH(o, 2, (ushort)both.Count);
        for (int i = 0; i < both.Count; i++) LE32.PutH(o, 4 + i * 2, (ushort)both[i]);
        return o;
    }

    /// <summary>
    /// Append a complete prop -- meshes, descriptions, a draw list and a prim header -- and a new TOC
    /// (asset_library.append_prop_chunks). Returns the new prm and the ids.
    /// </summary>
    /// <param name="doubleSheets">
    /// Give an open sheet whose material culls one side a reversed copy of every triangle (a prop dropped
    /// mirrored would show its back). ⚠ false = the triangles exactly as shipped: a breakable is only ever
    /// TURNED, and the copy fights with geometry the artists already put behind a one-sided sheet -- the
    /// tent's flag has a 4-triangle backing patch 0.08..0.65 off it, so from behind the copied flag and
    /// the patch flickered (the author 2026-12-08: "the tent with a flag on has texture flickering").
    /// </param>
    public static (byte[] Prm, int Prim, List<int> Descs, int List, double[] BBox) AppendPropChunks(byte[] prm, List<PrmPart> parts, Func<PrmPart, int> materialFor, uint[]? srcPrimWords = null, bool doubleSheets = true)
    {
        var (toc, num) = Toc(prm);
        var outb = new List<byte>(prm.Length + 65536);
        outb.AddRange(prm);
        var entries = new List<(int Off, int Size)>();
        int nextId = num;
        var descIds = new List<int>();
        double[] lo = [1e30, 1e30, 1e30], hi = [-1e30, -1e30, -1e30];
        void Pad() { while (outb.Count % 16 != 0) outb.Add(0); }
        foreach (var part in parts)
        {
            int vertexId = nextId, indexId = nextId + 1, sidecarId = nextId + 2, meshrecId = nextId + 3, descId = nextId + 4;
            nextId += 5;
            var src = part.Sidecar.Length == 4 ? part.Sidecar : [(uint)part.VCount, 0, 0, 0];
            var sidecar = new byte[16];
            LE32.PutU(sidecar, 0, src[0]); LE32.PutU(sidecar, 4, (uint)vertexId); LE32.PutU(sidecar, 8, src[2]); LE32.PutU(sidecar, 12, (uint)indexId);
            var meshrec = new byte[16];
            LE32.PutU(meshrec, 0, (uint)sidecarId);
            var desc = new byte[64];
            for (int k = 0; k < 16; k++) LE32.PutU(desc, k * 4, part.Words[k]);
            LE32.PutU(desc, 10 * 4, (uint)meshrecId);
            LE32.PutU(desc, 4 * 4, (part.Words[4] & 0xFFFF) | ((uint)materialFor(part) << 16));
            var idx = part.Idx;
            // a sheet gets its back -- unless its material already draws both faces
            if (doubleSheets && !part.MatTwoSided && IsOpenSheet(idx)) idx = DoubleSidedIdx(idx);
            foreach (var data in new[] { part.Verts, idx, sidecar, meshrec, desc })
            {
                Pad();
                entries.Add((outb.Count, data.Length));
                outb.AddRange(data);
            }
            descIds.Add(descId);
            foreach (var (x, y, z) in part.Positions())
            {
                lo[0] = Math.Min(lo[0], x); lo[1] = Math.Min(lo[1], y); lo[2] = Math.Min(lo[2], z);
                hi[0] = Math.Max(hi[0], x); hi[1] = Math.Max(hi[1], y); hi[2] = Math.Max(hi[2], z);
            }
        }
        int slots = Math.Max(4, descIds.Count);
        if (slots % 4 != 0) slots += 4 - slots % 4;
        var drawlist = new byte[slots * 4];
        for (int i = 0; i < descIds.Count; i++) LE32.PutU(drawlist, i * 4, (uint)descIds[i]);
        Pad();
        int listId = nextId;
        entries.Add((outb.Count, drawlist.Length));
        outb.AddRange(drawlist);
        nextId++;
        var prim = new byte[64];
        var words = srcPrimWords ?? [PrimMagic, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        for (int k = 0; k < 16; k++) LE32.PutU(prim, k * 4, words[k]);
        LE32.PutU(prim, 0, PrimMagic);
        LE32.PutU(prim, 5 * 4, (uint)descIds.Count);
        LE32.PutU(prim, 6 * 4, (uint)listId);
        LE32.PutU(prim, 7 * 4, 0);
        for (int a = 0; a < 3; a++) { LE32.PutF(prim, (8 + a) * 4, (float)lo[a]); LE32.PutF(prim, (11 + a) * 4, (float)hi[a]); }
        Pad();
        int primId = nextId;
        entries.Add((outb.Count, prim.Length));
        outb.AddRange(prim);
        Pad();
        int newToc = outb.Count;
        outb.AddRange(prm.AsSpan(toc, num * 16).ToArray());
        foreach (var (o2, sz2) in entries)
        {
            var e = new byte[16];
            LE32.PutU(e, 0, (uint)o2); LE32.PutU(e, 4, (uint)sz2); LE32.PutU(e, 8, 1);
            outb.AddRange(e);
        }
        var res = outb.ToArray();
        LE32.PutU(res, 0, (uint)newToc);
        LE32.PutU(res, 4, (uint)(num + entries.Count));
        LE32.PutU(res, 8, (uint)newToc);
        return (res, primId, descIds, listId, [lo[0], lo[1], lo[2], hi[0], hi[1], hi[2]]);
    }
}

/// <summary>.MAT reading (sword_material_split).</summary>
static class Mat
{
    static string? Tag(uint v)
    {
        var b = new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };
        return b.All(c => c >= 32 && c < 127) ? Encoding.Latin1.GetString(b) : null;
    }

    static string CStr(byte[] buf, int off, int limit = 120)
    {
        int end = off;
        while (end < buf.Length && buf[end] != 0 && end - off < limit) end++;
        return Encoding.Latin1.GetString(buf, off, Math.Max(0, end - off));
    }

    public static int TableOffset(byte[] mat) => (int)LE32.U(mat, 4);

    /// <summary>(block, count, name) of a material by table index, or null.</summary>
    public static (int Block, int Count, string? Name)? Material(byte[] mat, int idx)
    {
        int tbl = TableOffset(mat);
        if (tbl + idx * 4 + 4 > mat.Length) return null;
        int off = (int)LE32.U(mat, tbl + idx * 4);
        if (off == 0 || off + 36 > mat.Length) return null;
        int inst = (int)LE32.U(mat, off + 0x1c);
        if (inst == 0 || inst + 12 > mat.Length) return null;
        if (Tag(LE32.U(mat, inst)) != "INST") return null;
        int nameBind = (int)LE32.U(mat, inst + 4);
        uint bt = LE32.U(mat, inst - 12), bv = LE32.U(mat, inst - 8), bx = LE32.U(mat, inst - 4);
        if (Tag(bt) != "BIND") return null;
        string? name = null;
        if (nameBind + 8 <= mat.Length && Tag(LE32.U(mat, nameBind)) == "NAME") name = CStr(mat, (int)LE32.U(mat, nameBind + 4));
        return ((int)bv, (int)(bx & 0xffff), name);
    }

    public static string Name(byte[] mat, int idx) { try { return Material(mat, idx)?.Name ?? ""; } catch { return ""; } }

    public static int? DiffuseTxid(byte[] mat, int idx)
    {
        try
        {
            if (Material(mat, idx) is not { } m) return null;
            for (int k = 0; k < m.Count; k++)
            {
                uint t = LE32.U(mat, m.Block + k * 12), v = LE32.U(mat, m.Block + k * 12 + 4), x = LE32.U(mat, m.Block + k * 12 + 8);
                if (Tag(t) != "TEXT") continue;
                uint sv = LE32.U(mat, (int)v + 4);
                if (CStr(mat, (int)sv) != "mapDiffuse") continue;
                for (int j = 0; j < (x & 0xffff); j++)
                    if (Tag(LE32.U(mat, (int)v + j * 12)) == "TXID") return (int)LE32.U(mat, (int)v + j * 12 + 4);
            }
        }
        catch { }
        return null;
    }

    /// <summary>The table's 2048 entries.</summary>
    public static uint[] Table(byte[] mat) => LE32.Words(mat, TableOffset(mat), 2048);

    static readonly string[] GroundPrefs = ["plant_grass_white_all", "dirt_ground_01", "dirt_path_02", "stone_cobbles", "stone_basic_01"];
    static readonly string[] GroundWords = ["dirt", "grass", "ground", "mud", "sand", "gravel", "stone", "rock", "path"];

    /// <summary>level_editor.default_ground_material: the most terrain-like ground material on the terrain's vertex layout.</summary>
    public static int? DefaultGround(byte[] prm, byte[] mat, int stride)
    {
        var pool = Prm.StrideMaterials(prm, stride).ToHashSet();
        var tbl = Table(mat);
        var mats = new List<(int I, string Name)>();
        for (int i = 0; i < tbl.Length; i++)
        {
            if (tbl[i] == 0 || !pool.Contains(i)) continue;
            var nm = Name(mat, i);
            var low = nm.ToLowerInvariant();
            if (GroundWords.Any(low.Contains) && !low.Contains("_alpha_") && !low.StartsWith('_')) mats.Add((i, nm));
        }
        foreach (var pref in GroundPrefs)
            foreach (var (i, nm) in mats)
                if (nm.ToLowerInvariant().Split('/')[^1].StartsWith(pref)) return i;
        return mats.Count > 0 ? mats[0].I : null;
    }

    static readonly byte[][] TexMagics = [.. new[] { "1TXD1TXD", "3TXD3TXD", "5TXD5TXD", "ABGRABGR", "4A614A61" }.Select(Encoding.ASCII.GetBytes)];

    /// <summary>level_editor.texture_dims: (w, h) of a TEX entry by TXID (stored transposed).</summary>
    public static (int W, int H) TextureDims(byte[] tex, int txid)
    {
        foreach (var mag in TexMagics)
        {
            int pos = 0;
            while (true)
            {
                int i = tex.AsSpan(pos).IndexOf(mag);
                if (i < 0) break;
                i += pos;
                pos = i + 8;
                if (i + 16 <= tex.Length && LE32.U(tex, i + 8) == (uint)txid)
                {
                    uint wh = LE32.U(tex, i + 12);
                    return ((int)(wh >> 16) is var w && w != 0 ? w : 1, (int)(wh & 0xFFFF) is var h && h != 0 ? h : 1);
                }
            }
        }
        return (1, 1);
    }
}

/// <summary>scene_graph.py: the GMS ↔ PRP pairing and the GMS declaration table.</summary>
static class SceneGraph
{
    public const uint Deactivated = 0x400;
    public const int ControlOff = 0x1C, PrimitiveOff = 0x0C, TypeOff = 0x14;

    /// <summary>(objectIndex, first, end, depth, parent, children, controllers)</summary>
    public readonly record struct Obj(int Index, int First, int End, int Depth, int Parent, int Kids, int Ctl);

    static bool Begin(PrpOp o) => o is PrpOp.BeginObject or PrpOp.BeginNamedObject;
    static bool Container(PrpOp o) => o is PrpOp.Container or PrpOp.NamedContainer;

    static int EndOfObject(List<PrpIns> ins, int i)
    {
        int depth = 0;
        for (; i < ins.Count; i++)
        {
            var op = ins[i].Op;
            if (Begin(op)) depth++;
            else if (op == PrpOp.EndObject) { if (depth == 0) return i; depth--; }
        }
        throw new InvalidDataException("unterminated object in the PRP");
    }

    /// <summary>The EndObject closing the object whose body starts at <paramref name="i"/>.</summary>
    public static int EndOf(List<PrpIns> ins, int i) => EndOfObject(ins, i);

    /// <summary>scene_graph.object_layout's first answer: where an object's own properties end.</summary>
    public static int PropsEnd(List<PrpIns> ins, Obj rec) => EndOfObject(ins, rec.First + 1) + 1;

    public static List<Obj> Walk(List<PrpIns> ins)
    {
        var outl = new List<Obj>();
        int n = 0;
        (int Next, int Idx) Visit(int i, int depth, int parent)
        {
            int start = i;
            if (!Begin(ins[i].Op)) throw new InvalidDataException($"expected an object at {i}, got {ins[i].Op}");
            i = EndOfObject(ins, i + 1) + 1;
            if (!Container(ins[i].Op)) throw new InvalidDataException($"expected the controllers container at {i}");
            int nctl = (int)ins[i].Num; i++;
            for (int c = 0; c < nctl; c++)
            {
                if (ins[i].Op != PrpOp.String) throw new InvalidDataException($"expected a controller name at {i}");
                i = EndOfObject(ins, i + 2) + 1;
            }
            int idx = n++;
            if (!Container(ins[i].Op)) throw new InvalidDataException($"expected the children container at {i}");
            int nkids = (int)ins[i].Num; i++;
            for (int k = 0; k < nkids; k++) i = Visit(i, depth + 1, idx).Next;
            outl.Add(new Obj(idx, start, i, depth, parent, nkids, nctl));
            return (i, idx);
        }
        Visit(0, 0, -1);
        outl.Sort((a, b) => a.Index.CompareTo(b.Index));
        return outl;
    }

    /// <summary>The innermost object whose span holds this instruction.</summary>
    public static Obj? OwnerObject(List<Obj> objs, int instruction)
    {
        Obj? best = null;
        foreach (var r in objs)
            if (r.First <= instruction && instruction < r.End && (best is null || r.Depth > best.Value.Depth)) best = r;
        return best;
    }

    public static (byte[] Body, int Slack) GmsDecompress(byte[] raw)
    {
        int size = LE32.I(raw, 0), bufferSize = LE32.I(raw, 4);
        bool plain = raw[8] != 0;
        int slack = bufferSize - (raw.Length - 9);
        if (plain) return (raw[9..], slack);
        using var ds = new DeflateStream(new MemoryStream(raw, 9, raw.Length - 9), CompressionMode.Decompress);
        using var ms = new MemoryStream(Math.Max(size, 16));
        ds.CopyTo(ms);
        return (ms.ToArray(), slack);
    }

    public static byte[] GmsCompress(byte[] body, int slack)
    {
        using var ms = new MemoryStream();
        using (var ds = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true)) ds.Write(body);
        var payload = ms.ToArray();
        var o = new byte[9 + payload.Length];
        LE32.PutU(o, 0, (uint)body.Length); LE32.PutU(o, 4, (uint)(payload.Length + Math.Max(slack, 0))); o[8] = 0;
        payload.CopyTo(o, 9);
        return o;
    }

    public static int DeclarationOffset(byte[] gms, int entry)
    {
        int table = LE32.I(gms, 0), count = LE32.I(gms, table);
        if (entry < 0 || entry >= count) throw new IndexOutOfRangeException($"GMS entry {entry} out of range ({count} entries)");
        int decl = LE32.I(gms, table + 4 + entry * 8);
        return 4 * (decl & 0xFFFFFF);
    }

    public static uint ReadField(byte[] gms, int entry, int field) => LE32.U(gms, DeclarationOffset(gms, entry) + field);
    public static void WriteField(byte[] gms, int entry, int field, uint value) => LE32.PutU(gms, DeclarationOffset(gms, entry) + field, value);

    public static (uint Before, uint After) SetActive(byte[] gms, int entry, bool on)
    {
        int at = DeclarationOffset(gms, entry) + ControlOff;
        uint before = LE32.U(gms, at), after = on ? before & ~Deactivated : before | Deactivated;
        LE32.PutU(gms, at, after);
        return (before, after);
    }
}

/// <summary>level_editor._bounding_blocks / _bounding_matrices, and asset_library.ancestor_matrix.</summary>
static class Bounds
{
    /// <summary>Every BOUNDING_Static block: (position float indices, primid instruction, primid).</summary>
    public static List<(int[] Pos, int PrimIdx, long Prim)> Blocks(List<PrpIns> ins)
    {
        var outl = new List<(int[], int, long)>();
        foreach (var (arrays, ints) in Scan(ins))
        {
            var pos = arrays.FirstOrDefault(a => a.Length == 3);
            if (pos is not null && ints.Count > 0) outl.Add((pos, ints[0], (long)ins[ints[0]].Num));
        }
        return outl;
    }

    /// <summary>The 9-float transform of each BOUNDING_Static block, keyed by its PrimId instruction (insertion order).</summary>
    public static List<(int PrimIdx, int[] Row)> Matrices(List<PrpIns> ins)
    {
        var outl = new List<(int, int[])>();
        var seen = new HashSet<int>();
        foreach (var (arrays, ints) in Scan(ins))
        {
            var m = arrays.FirstOrDefault(a => a.Length == 9);
            if (ints.Count > 0 && m is not null && seen.Add(ints[0])) outl.Add((ints[0], m));
        }
        return outl;
    }

    static IEnumerable<(List<int[]> Arrays, List<int> Ints)> Scan(List<PrpIns> ins)
    {
        for (int i = 0; i < ins.Count; i++)
        {
            var x = ins[i];
            if (x.Op != PrpOp.StringOrArrayE || x.Text != "BOUNDING_Static") continue;
            var arrays = new List<int[]>(); var ints = new List<int>();
            for (int j = i; j < ins.Count && ins[j].Op != PrpOp.EndObject; j++)
            {
                if (ins[j].Op == PrpOp.Array)
                {
                    var fl = new List<int>();
                    for (int k = j + 1; k < ins.Count && ins[k].Op == PrpOp.Float32; k++) fl.Add(k);
                    arrays.Add([.. fl]);
                }
                else if (ins[j].Op == PrpOp.Int32) ints.Add(j);
            }
            yield return (arrays, ints);
        }
    }

    public static double[] MatMul(double[] a, double[] b)
    {
        var o = new double[9];
        for (int r = 0; r < 3; r++) for (int c = 0; c < 3; c++) o[r * 3 + c] = a[r * 3] * b[c] + a[r * 3 + 1] * b[3 + c] + a[r * 3 + 2] * b[6 + c];
        return o;
    }

    public static double[] Transpose(double[] m) => [m[0], m[3], m[6], m[1], m[4], m[7], m[2], m[5], m[8]];

    /// <summary>The product of an entity's ANCESTORS' matrices, child first (asset_library.ancestor_matrix).</summary>
    public static double[] AncestorMatrix(List<PrpIns> ins, List<SceneGraph.Obj> objs, List<(int PrimIdx, int[] Row)> mats, int primIdx)
    {
        var by = objs.ToDictionary(o => o.Index);
        var rec = SceneGraph.OwnerObject(objs, primIdx);
        var chain = new List<double[]>();
        SceneGraph.Obj? r = rec is { } r0 && r0.Parent >= 0 && by.TryGetValue(r0.Parent, out var p0) ? p0 : null;
        while (r is { } cur)
        {
            foreach (var (pidx, row) in mats)
            {
                if (cur.First <= pidx && pidx < cur.End && SceneGraph.OwnerObject(objs, pidx)?.Index == cur.Index)
                {
                    chain.Add(Transpose([.. row.Select(k => (double)ins[k].F)]));
                    break;
                }
            }
            r = cur.Parent >= 0 && by.TryGetValue(cur.Parent, out var pp) ? pp : null;
        }
        double[] outm = [1, 0, 0, 0, 1, 0, 0, 0, 1];
        foreach (var m in chain) outm = MatMul(outm, m);
        return outm;
    }
}

/// <summary>oct_trees.py: the static collision trees (with bounds._object_count).</summary>
static class Oct
{
    public sealed class Tree { public int TreeAt, Size, ObjOff, Count, Objects; public double Scale; public double[] Origin = new double[3]; }

    public static int ObjectCountAt(byte[] data, int tree, int objoff) => ObjectCount(data, tree, objoff);

    static int ObjectCount(byte[] oct, int tree, int objoff)
    {
        // bounds._nodes / _object_count over the tree's bytes: nodes start at +20, 6 bytes each
        int nn = (objoff - 20) / 6;
        var nodes = new (int Info, int Child, int Obj)[Math.Max(0, nn)];
        for (int i = 0; i < nn; i++) nodes[i] = (LE32.H(oct, tree + 20 + i * 6), LE32.H(oct, tree + 22 + i * 6), LE32.H(oct, tree + 24 + i * 6));
        var seen = new HashSet<int>(); int top = 0;
        var stack = new Stack<int>(); stack.Push(0);
        while (stack.Count > 0)
        {
            int i = stack.Pop();
            if (seen.Contains(i) || i >= nodes.Length) continue;
            seen.Add(i);
            var (info, firstChild, firstObj) = nodes[i];
            top = Math.Max(top, firstObj + ((info >> 3) & 0xFFF));
            if (firstChild != 0)
                for (int j = firstChild; j < nodes.Length; j++)
                {
                    stack.Push(j);
                    if ((nodes[j].Info & 0x8000) != 0) break;
                }
        }
        return top;
    }

    public static List<Tree?[]> Walk(byte[] oct, int limit)
    {
        var groups = new List<Tree?[]>();
        int at = 0x10;
        while (at < limit - 0x20)
        {
            var g = new List<Tree?>(); bool ok = true;
            for (int k = 0; k < 5; k++)
            {
                if (at + 16 > oct.Length) { ok = false; break; }
                int size = (int)LE32.U(oct, at);
                if (size == 0) { g.Add(null); at += 16; continue; }
                double scale = LE32.F(oct, at + 4);
                double[] org = [LE32.F(oct, at + 8), LE32.F(oct, at + 12), LE32.F(oct, at + 16)];
                int tree = at + 0x20;
                if (!(size > 0 && size < 400000 && scale > 0.00001 && scale < 1000.0)) { ok = false; break; }
                int objoff = (int)LE32.U(oct, tree);
                int n;
                try { n = ObjectCount(oct, tree, objoff); } catch { ok = false; break; }
                g.Add(new Tree { TreeAt = tree, Size = size, Scale = scale, Origin = org, ObjOff = objoff, Count = n, Objects = tree + objoff });
                at = tree + ((size + 0xf) & ~0xf);
            }
            if (!ok) break;
            groups.Add([.. g]);
        }
        return groups;
    }

    static (uint Ref, double[] Box) Entry(byte[] oct, Tree t, int k)
    {
        int o = t.Objects + k * 16;
        uint r = LE32.U(oct, o);
        var box = new double[6];
        for (int a = 0; a < 6; a++) box[a] = (LE32.H(oct, o + 4 + a * 2) - 0x8000) / t.Scale + t.Origin[a % 3];
        return (r, box);
    }

    public static int FirstRecord(byte[] prm)
    {
        var offs = Prm.PrimHeadersAll(prm).Values.Where(v => v.W[7] != 0).Select(v => (int)v.W[7] - 5).ToList();
        return offs.Count > 0 ? offs.Min() : prm.Length;
    }

    /// <summary>A geom's world box as the collision compiler saw it: local bbox, rotated, translated.</summary>
    public static double[] WorldBox(List<PrpIns> ins, int[] posIdx, int primIdx, byte[] prm, int prim, List<(int PrimIdx, int[] Row)> mats)
    {
        var (o, _) = Prm.PrimHeadersAll(prm)[prim];
        return WorldBox(ins, posIdx, primIdx, [.. Enumerable.Range(0, 6).Select(i => (double)LE32.F(prm, o + 32 + i * 4))], mats);
    }

    /// <summary>The same for a prim whose bounds are given (a hijacked prim's, as they were authored).</summary>
    public static double[] WorldBox(List<PrpIns> ins, int[] posIdx, int primIdx, double[] bb, List<(int PrimIdx, int[] Row)> mats)
    {
        double[] q = [.. posIdx.Select(k => (double)ins[k].F)];
        int[]? row = mats.FirstOrDefault(m => m.PrimIdx == primIdx).Row;
        double[]? m = row?.Select(k => (double)ins[k].F).ToArray();
        double[] lo = [1e30, 1e30, 1e30], hi = [-1e30, -1e30, -1e30];
        foreach (var cx in new[] { bb[0], bb[3] })
            foreach (var cy in new[] { bb[1], bb[4] })
                foreach (var cz in new[] { bb[2], bb[5] })
                {
                    double[] v = m is null ? [cx, cy, cz] : [m[0] * cx + m[3] * cy + m[6] * cz, m[1] * cx + m[4] * cy + m[7] * cz, m[2] * cx + m[5] * cy + m[8] * cz];
                    for (int a = 0; a < 3; a++) { lo[a] = Math.Min(lo[a], q[a] + v[a]); hi[a] = Math.Max(hi[a], q[a] + v[a]); }
                }
        return [lo[0], lo[1], lo[2], hi[0], hi[1], hi[2]];
    }

    public sealed class Hit { public int Group, Type, Index; public uint Ref; public double[] Box = []; public Tree T = null!; public double[] Centre = []; public double Distance; }

    /// <summary>Every entry bucketed by 2000-unit cell of its centre (the per-build index).</summary>
    public sealed class Index
    {
        public readonly Dictionary<(int, int, int), List<Hit>> Cells = [];
        public Index(byte[] oct, List<Tree?[]> groups)
        {
            for (int gi = 0; gi < groups.Count; gi++)
                for (int ti = 0; ti < groups[gi].Length; ti++)
                {
                    if (groups[gi][ti] is not { } t) continue;
                    for (int k = 0; k < t.Count; k++)
                    {
                        var (r, box) = Entry(oct, t, k);
                        double[] c = [(box[0] + box[3]) / 2, (box[1] + box[4]) / 2, (box[2] + box[5]) / 2];
                        var key = ((int)Math.Floor(c[0] / 2000.0), (int)Math.Floor(c[1] / 2000.0), (int)Math.Floor(c[2] / 2000.0));
                        if (!Cells.TryGetValue(key, out var l)) Cells[key] = l = [];
                        l.Add(new Hit { Group = gi, Type = ti, Index = k, Ref = r, Box = box, T = t, Centre = c });
                    }
                }
        }
    }

    static List<Hit> Near(Index idx, double[] wb, double tol)
    {
        double[] c = [(wb[0] + wb[3]) / 2, (wb[1] + wb[4]) / 2, (wb[2] + wb[5]) / 2];
        int reach = (int)Math.Floor(tol / 2000.0) + 1;
        int[] b = [(int)Math.Floor(c[0] / 2000.0), (int)Math.Floor(c[1] / 2000.0), (int)Math.Floor(c[2] / 2000.0)];
        var outl = new List<Hit>();
        for (int dx = -reach; dx <= reach; dx++)
            for (int dy = -reach; dy <= reach; dy++)
                for (int dz = -reach; dz <= reach; dz++)
                    if (idx.Cells.TryGetValue((b[0] + dx, b[1] + dy, b[2] + dz), out var l))
                        foreach (var e in l)
                        {
                            double d = Math.Sqrt(Math.Pow(e.Centre[0] - c[0], 2) + Math.Pow(e.Centre[1] - c[1], 2) + Math.Pow(e.Centre[2] - c[2], 2));
                            if (d <= tol) outl.Add(new Hit { Group = e.Group, Type = e.Type, Index = e.Index, Ref = e.Ref, Box = e.Box, T = e.T, Centre = e.Centre, Distance = d });
                        }
        return outl;
    }

    public static Hit? Match(Index idx, double[] authored, double? tol = null, HashSet<(int G, int T, int K)>? claimed = null)
    {
        double size = Math.Max(authored[3] - authored[0], Math.Max(authored[4] - authored[1], authored[5] - authored[2]));
        double t = tol ?? Math.Max(60.0, size * 0.10);
        double[] want = [authored[3] - authored[0], authored[4] - authored[1], authored[5] - authored[2]];
        Hit? best = null;
        foreach (var h in Near(idx, authored, t))
        {
            double[] got = [h.Box[3] - h.Box[0], h.Box[4] - h.Box[1], h.Box[5] - h.Box[2]];
            if (claimed is not null && claimed.Contains((h.Group, h.Type, h.Index))) continue;
            bool ok = true;
            for (int a = 0; a < 3; a++) if (!(Math.Max(got[a], want[a]) <= 2.0 * Math.Max(Math.Min(got[a], want[a]), 1.0))) { ok = false; break; }
            if (!ok) continue;
            if (best is null || h.Distance < best.Distance) best = h;
        }
        return best;
    }

    /// <summary>Whether a world box can be stored in this tree without its 16-bit coordinates clipping.</summary>
    static bool Fits(Tree t, double[] box)
    {
        double r = 32767.0 / t.Scale;
        for (int a = 0; a < 3; a++) if (box[a] < t.Origin[a] - r || box[a + 3] > t.Origin[a] + r) return false;
        return true;
    }

    /// <summary>
    /// Widen a tree GROUP's coordinate range so a box fits: every entry is stored as 16 bits about the
    /// group's centre at the group's scale, so a box past the range was CLIPPED -- a 182 m terrain in
    /// TES's room 7 (±138 m) lost a 12 m strip along its west edge from the collision lookup. Every
    /// entry of every tree in the group is decoded and stored again about a centre and scale that also
    /// cover the new box (rounded outwards, so no box shrinks); both copies of the centre and scale --
    /// the group header's and the tree's own -- are rewritten, as the shipped files keep them equal.
    /// </summary>
    static void Widen(byte[] oct, Index idx, int group, double[] box)
    {
        var trees = idx.Cells.Values.SelectMany(l => l).Where(h => h.Group == group).Select(h => h.T).Distinct().ToList();
        if (trees.Count == 0) return;
        var t0 = trees[0];
        double r = 32767.0 / t0.Scale;
        double[] lo = new double[3], hi = new double[3];
        for (int a = 0; a < 3; a++) { lo[a] = Math.Min(t0.Origin[a] - r, box[a]); hi[a] = Math.Max(t0.Origin[a] + r, box[a + 3]); }
        float[] c = [(float)((lo[0] + hi[0]) / 2), (float)((lo[1] + hi[1]) / 2), (float)((lo[2] + hi[2]) / 2)];
        double half = Enumerable.Range(0, 3).Max(a => Math.Max(hi[a] - c[a], c[a] - lo[a])) * 1.01;
        float ns = (float)(32767.0 / half);
        foreach (var t in trees)
        {
            var boxes = new List<double[]>();
            for (int k = 0; k < t.Count; k++) boxes.Add(Entry(oct, t, k).Box);
            int hdr = t.TreeAt - 0x20;
            LE32.PutF(oct, hdr + 4, ns); LE32.PutF(oct, t.TreeAt + 16, ns);
            for (int a = 0; a < 3; a++) { LE32.PutF(oct, hdr + 8 + a * 4, c[a]); LE32.PutF(oct, t.TreeAt + 4 + a * 4, c[a]); }
            t.Scale = ns; t.Origin = [c[0], c[1], c[2]];
            for (int k = 0; k < boxes.Count; k++)
            {
                var b = boxes[k]; int o = t.Objects + k * 16 + 4;
                for (int a = 0; a < 6; a++)
                {
                    double q = (b[a] - t.Origin[a % 3]) * t.Scale + 0x8000;
                    LE32.PutH(oct, o + a * 2, (ushort)Math.Clamp(a < 3 ? Math.Floor(q) : Math.Ceiling(q), 0, 0xFFFF));
                }
            }
        }
    }

    static void SetBox(byte[] oct, Tree t, int k, double[] box)
    {
        int Q(double v, int a) => Math.Max(0, Math.Min(0xFFFF, LE32.Round((v - t.Origin[a]) * t.Scale) + 0x8000));
        int o = t.Objects + k * 16 + 4;
        int[] qs = [Q(box[0], 0), Q(box[1], 1), Q(box[2], 2), Q(box[3], 0), Q(box[4], 1), Q(box[5], 2)];
        for (int i = 0; i < 6; i++) LE32.PutH(oct, o + i * 2, (ushort)qs[i]);
    }

    static void Flatten(byte[] oct, Tree t)
    {
        int n = Math.Min(t.Count, 0xFFF);
        LE32.PutH(oct, t.TreeAt + 20, (ushort)((n << 3) | 0x8000));
        LE32.PutH(oct, t.TreeAt + 22, 0);
        LE32.PutH(oct, t.TreeAt + 24, 0);
    }

    /// <summary>Move a geom in the static world: its entry found by its authored box, given the new one. Null when it has none.</summary>
    public static Hit? Relocate(byte[] oct, Index idx, double[] authored, double[] newBox, HashSet<(int G, int T, int K)>? claimed = null)
    {
        var hit = Match(idx, authored, null, claimed);
        if (hit is null) return null;
        claimed?.Add((hit.Group, hit.Type, hit.Index));
        if (!Fits(hit.T, newBox)) Widen(oct, idx, hit.Group, newBox);
        SetBox(oct, hit.T, hit.Index, newBox);
        Flatten(oct, hit.T);
        return hit;
    }

    /// <summary>Set the box of a KNOWN entry (group, tree, index), widening its group's range if it must.</summary>
    public static void SetEntryBox(byte[] oct, byte[] prm, (int G, int T, int K) at, double[] box)
    {
        var idx = new Index(oct, Walk(oct, FirstRecord(prm)));
        var hit = idx.Cells.Values.SelectMany(l => l).FirstOrDefault(h => h.Group == at.G && h.Type == at.T && h.Index == at.K)
                  ?? throw new InvalidOperationException("the band's static entry is gone");
        if (!Fits(hit.T, box)) Widen(oct, idx, hit.Group, box);
        SetBox(oct, hit.T, hit.Index, box);
    }
}

/// <summary>asset_library collision: a record taken over for our mesh (take_over_collision).</summary>
static class Coll
{
    const int TrisPerStrip = 32;

    public static int? RecordsEnd(byte[] prm, byte[] oct)
    {
        var offs = Prm.PrimHeadersAll(prm).Values.Where(v => v.W[7] != 0).Select(v => (int)v.W[7] - 5).OrderBy(x => x).ToList();
        if (offs.Count == 0) return null;
        int last = offs[^1];
        int end = last + (int)LE32.U(oct, last);
        if (LE32.U(oct, end) == 0xFFFFFFFF) end += 4;
        return end;
    }

    /// <summary>
    /// The mesh descriptions a prim's collision record TESTS (its strip entries' desc chunks): the
    /// prop's real hitbox. ⚠ Most shipped props have no "_Glacier/Collision" pass at all -- their record
    /// tests the VISIBLE mesh (C01+C09: 1260 of 1748 prims; walls, roofs, rocks, floors, cages), so the
    /// old material rule called them walk-through (the author 2026-12-04: "research on hitbox each").
    /// </summary>
    /// <summary>Description word-5 bits that make a pass block characters (collision meshes 0x70/0x60, walls 0x7A, ground 0x172).</summary>
    public const uint BlockBits = 0x70;

    public static HashSet<int> RecordDescs(byte[] prm, byte[] oct, int prim)
    {
        var outs = new HashSet<int>();
        try
        {
            var (toc, _) = Prm.Toc(prm);
            if (Prm.Chunk(prm, toc, prim, 64) is not { } o) return outs;
            uint w7 = LE32.U(prm, o + 28);
            if (w7 == 0) return outs;
            int off = (int)w7 - 5;
            if (off < 0 || off + 0x40 > oct.Length) return outs;
            int size = (int)LE32.U(oct, off), ob = (int)LE32.U(oct, off + 0x20);
            if (size < 0x40 || off + size > oct.Length) return outs;
            int bas = RecordsEnd(prm, oct) ?? -1;
            if (bas < 0) return outs;
            int n = (size - 0x20 - ob) / 16;
            for (int k = 0; k < n; k++)
            {
                uint r = LE32.U(oct, off + 0x20 + ob + k * 16);
                if (bas + r + 8 <= oct.Length) outs.Add((int)LE32.U(oct, bas + (int)r + 4));
            }
        }
        catch { }
        return outs;
    }

    /// <summary>How many collision objects a prim's record holds (asset_library._record_objects).</summary>
    public static int RecordObjects(byte[] prm, byte[] oct, int prim)
    {
        try
        {
            var (toc, _) = Prm.Toc(prm);
            if (Prm.Chunk(prm, toc, prim, 64) is not { } o) return 0;
            var w = LE32.Words(prm, o, 16);
            if (w[0] != Prm.PrimMagic || w[7] == 0) return 0;
            int off = (int)w[7] - 5;
            int size = (int)LE32.U(oct, off);
            if (size < 0x40 || off + size > oct.Length) return 0;
            int ob = (int)LE32.U(oct, off + 0x20);
            return (off + size - (off + 0x20 + ob)) / 16;
        }
        catch { return 0; }
    }

    public sealed record Strip(int Desc, int Start, List<(double X, double Y, double Z)> Verts);

    public static List<Strip> StripsOf(byte[] prm, int toc, int desc) => Strips(prm, toc, desc);

    static List<Strip> Strips(byte[] prm, int toc, int desc)
    {
        int dOff = Prm.Chunk(prm, toc, desc, 64)!.Value;
        var dw = LE32.Words(prm, dOff, 16);
        int mo = Prm.Chunk(prm, toc, (int)dw[10], 16)!.Value;
        int sid = (int)LE32.U(prm, mo);
        int so = Prm.Chunk(prm, toc, sid, 16)!.Value;
        int vc = (int)LE32.U(prm, so), vch = (int)LE32.U(prm, so + 4), ich = (int)LE32.U(prm, so + 12);
        int vo = (int)LE32.U(prm, toc + vch * 16), vsz = (int)LE32.U(prm, toc + vch * 16 + 4);
        int io = (int)LE32.U(prm, toc + ich * 16);
        int stride = Prm.StrideOf(vsz, vc), tris = LE32.H(prm, io + 2) / 3;
        var outl = new List<Strip>();
        for (int st = 0; st < Math.Max(tris, 1); st += TrisPerStrip)
        {
            var verts = new List<(double, double, double)>();
            for (int t = st; t < Math.Min(st + TrisPerStrip, tris); t++)
                for (int k = 0; k < 3; k++)
                {
                    int j = LE32.H(prm, io + 4 + (t * 3 + k) * 2);
                    if (j < vc) verts.Add((LE32.F(prm, vo + j * stride), LE32.F(prm, vo + j * stride + 4), LE32.F(prm, vo + j * stride + 8)));
                }
            outl.Add(new Strip(desc, st, verts));
        }
        return outl;
    }

    /// <summary>
    /// A record of the prim's OWN, sized to its collision mesh: one object per 32-triangle strip, so a
    /// mesh is never cut to a donor's slot count (the author 2026-12-02: "remove the max sizing for terrain").
    /// The host's current record is the template for the header and tree header only (field +4 is a
    /// constant, +0x18 a saved runtime address, nothing depends on the object count); its root node is
    /// made FLAT -- every object under it, no children -- the shape the proven terrain and well records
    /// have. Inserted before the records' sentinel, its strip entries appended at the end of the file:
    /// strip refs are offsets from the records' end, so the entries already there keep theirs. The
    /// host's word7 is pointed at it; its old record stays where it is, unused.
    /// </summary>
    public static byte[] OwnRecord(byte[] prm, byte[] oct, int ourPrim, List<int> collDescs)
    {
        var (toc, _) = Prm.Toc(prm);
        int po = Prm.Chunk(prm, toc, ourPrim, 64) ?? throw new InvalidOperationException($"prim {ourPrim} has no header");
        int w7 = (int)LE32.U(prm, po + 28);
        if (w7 == 0) throw new InvalidOperationException($"prim {ourPrim} has no collision record to shape ours after");
        int tOff = w7 - 5, tSize = (int)LE32.U(oct, tOff);
        int tObjOff = (int)LE32.U(oct, tOff + 0x20);
        int head = 0x20 + tObjOff;                                   // header + tree header + its nodes
        if (tSize < 0x40 || head > tSize || tObjOff < 26) throw new InvalidOperationException("the host's record is not usable as a template");
        int bas = RecordsEnd(prm, oct) ?? throw new InvalidOperationException("this level has no collision records");
        int sentinel = bas - 4;
        if (LE32.U(oct, sentinel) != 0xFFFFFFFF) throw new InvalidOperationException("the collision records have no end marker");

        var strips = collDescs.SelectMany(d => Strips(prm, toc, d)).Where(s => s.Verts.Count > 0).ToList();
        if (strips.Count == 0) throw new InvalidOperationException("no vertices resolved from the collision mesh");
        if (strips.Count > 0xFFF) throw new InvalidOperationException($"{strips.Count} collision strips is more than one record holds (4095)");
        var allv = strips.SelectMany(s => s.Verts).ToList();
        double minx = allv.Min(v => v.X), maxx = allv.Max(v => v.X), miny = allv.Min(v => v.Y), maxy = allv.Max(v => v.Y), minz = allv.Min(v => v.Z), maxz = allv.Max(v => v.Z);
        double[] org = [(minx + maxx) / 2.0, (miny + maxy) / 2.0, (minz + maxz) / 2.0];
        double span = Math.Max(Math.Max(maxx - minx, maxy - miny), Math.Max(maxz - minz, 1e-3));
        double scale = 65536.0 / (span * 1.10);
        int Q(double v, int a) => Math.Max(0, Math.Min(65535, LE32.Round((v - org[a]) * scale) + 32768));

        int n = strips.Count;
        var rec = new byte[head + n * 16];
        oct.AsSpan(tOff, head).CopyTo(rec);
        LE32.PutU(rec, 0, (uint)rec.Length);
        foreach (var at in new[] { 0x08, 0x24 }) { LE32.PutF(rec, at, (float)org[0]); LE32.PutF(rec, at + 4, (float)org[1]); LE32.PutF(rec, at + 8, (float)org[2]); LE32.PutF(rec, at + 12, (float)scale); }
        LE32.PutH(rec, 0x34, (ushort)((n << 3) | 0x8000)); LE32.PutH(rec, 0x36, 0); LE32.PutH(rec, 0x38, 0);
        int oldEntries = (oct.Length - bas) / 8;
        var sub = new byte[n * 8];
        for (int i = 0; i < n; i++)
        {
            var vv = strips[i].Verts;
            int o = head + i * 16;
            LE32.PutU(rec, o, (uint)((oldEntries + i) * 8));
            int[] qs = [Q(vv.Min(v => v.X), 0), Q(vv.Min(v => v.Y), 1), Q(vv.Min(v => v.Z), 2), Q(vv.Max(v => v.X), 0), Q(vv.Max(v => v.Y), 1), Q(vv.Max(v => v.Z), 2)];
            for (int k = 0; k < 6; k++) LE32.PutH(rec, o + 4 + k * 2, (ushort)qs[k]);
            LE32.PutU(sub, i * 8, (uint)strips[i].Start); LE32.PutU(sub, i * 8 + 4, (uint)strips[i].Desc);
        }
        var outb = new byte[oct.Length + rec.Length + sub.Length];
        oct.AsSpan(0, sentinel).CopyTo(outb);
        rec.CopyTo(outb, sentinel);
        oct.AsSpan(sentinel).CopyTo(outb.AsSpan(sentinel + rec.Length));
        sub.CopyTo(outb, oct.Length + rec.Length);
        LE32.PutU(prm, po + 28, (uint)(sentinel + 5));
        return outb;
    }

    /// <summary>Rewrite an existing record for our collision mesh (take_over_collision). Edits prm and oct in place.</summary>
    public static void TakeOver(byte[] prm, byte[] oct, int ourPrim, int collDesc, uint donorWord7) => TakeOverMany(prm, oct, ourPrim, [collDesc], donorWord7);

    /// <summary>take_over_collision over EVERY collision pass of a prop (a house's stairs are a second one).</summary>
    public static void TakeOverMany(byte[] prm, byte[] oct, int ourPrim, List<int> collDescs, uint donorWord7)
    {
        var (toc, _) = Prm.Toc(prm);
        var bas = RecordsEnd(prm, oct);
        int off = (int)donorWord7 - 5;
        int size = (int)LE32.U(oct, off);
        int objBase = off + 0x20 + (int)LE32.U(oct, off + 0x20);
        int nobj = (off + size - objBase) / 16;
        if (bas is null || nobj <= 0) throw new InvalidOperationException("that entity's record carries no collision objects");
        var strips = collDescs.SelectMany(d => Strips(prm, toc, d)).ToList();
        var allv = strips.SelectMany(s => s.Verts).ToList();
        if (allv.Count == 0) throw new InvalidOperationException("no vertices resolved from the collision mesh");
        double minx = allv.Min(v => v.X), maxx = allv.Max(v => v.X), miny = allv.Min(v => v.Y), maxy = allv.Max(v => v.Y), minz = allv.Min(v => v.Z), maxz = allv.Max(v => v.Z);
        double[] org = [(minx + maxx) / 2.0, (miny + maxy) / 2.0, (minz + maxz) / 2.0];
        double span = Math.Max(Math.Max(maxx - minx, maxy - miny), Math.Max(maxz - minz, 1e-3));
        double scale = 65536.0 / (span * 1.10);
        int Q(double v, int a) => Math.Max(0, Math.Min(65535, LE32.Round((v - org[a]) * scale) + 32768));
        foreach (var at in new[] { off + 8, off + 0x24 })
        {
            LE32.PutF(oct, at, (float)org[0]); LE32.PutF(oct, at + 4, (float)org[1]); LE32.PutF(oct, at + 8, (float)org[2]); LE32.PutF(oct, at + 12, (float)scale);
        }
        int nUse = Math.Min(nobj, strips.Count);
        LE32.PutH(oct, off + 0x34, (ushort)((nUse << 3) | 0x8000)); LE32.PutH(oct, off + 0x36, 0); LE32.PutH(oct, off + 0x38, 0);
        for (int i = 0; i < nUse; i++)
        {
            uint r = LE32.U(oct, objBase + i * 16);
            var vv = strips[i].Verts.Count > 0 ? strips[i].Verts : allv;
            int[] qs = [Q(vv.Min(v => v.X), 0), Q(vv.Min(v => v.Y), 1), Q(vv.Min(v => v.Z), 2), Q(vv.Max(v => v.X), 0), Q(vv.Max(v => v.Y), 1), Q(vv.Max(v => v.Z), 2)];
            LE32.PutU(oct, objBase + i * 16, r);
            for (int k = 0; k < 6; k++) LE32.PutH(oct, objBase + i * 16 + 4 + k * 2, (ushort)qs[k]);
            LE32.PutU(oct, bas.Value + (int)r, (uint)strips[i].Start);
            LE32.PutU(oct, bas.Value + (int)r + 4, (uint)strips[i].Desc);
        }
        int po = Prm.Chunk(prm, toc, ourPrim, 64)!.Value;
        LE32.PutU(prm, po + 7 * 4, donorWord7);
    }
}
