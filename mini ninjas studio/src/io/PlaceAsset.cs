using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MiniNinjas.Mods;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// Placing a library prop as a real prop of the level (asset_library.place_asset and what it needs:
/// materials resolved or imported, meshes appended, a host entity repointed at it, its collision
/// record taken over or appended, its static box moved). Ported for Build &amp; Play.
/// </summary>
/// <remarks>
/// (the author 2026-11-30: "make all props and assets each work".) The prop is read from the SHIPPED level
/// it came from (asset.json found_in), every pass of it, collision included; a prop without a hull
/// gets a box hull. ⚠ The world orientation is taken from the editor, not recomputed from a yaw:
/// what the editor draws is what is written.
/// </remarks>
static class PlaceAsset
{
    const double HullMaxSize = 4000.0;
    static readonly string[] SkinnedPrefixes = ["weapons/", "characters/", "character/"];

    // ── .MAT / .TEX editing (sword_material_split + asset_library material helpers) ─────────

    internal static string? Tag(uint v) { var b = new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v }; return b.All(c => c >= 32 && c < 127) ? Encoding.Latin1.GetString(b) : null; }
    static uint FourCC(string s) => ((uint)s[0] << 24) | ((uint)s[1] << 16) | ((uint)s[2] << 8) | s[3];
    internal static string CStr(byte[] buf, int off) { int e = off; while (e < buf.Length && buf[e] != 0 && e - off < 120) e++; return Encoding.Latin1.GetString(buf, off, e - off); }

    sealed record MatInfo(int Trailer, int Inst, int NameBind, int BindRec, int Block, int Count, string? Name);

    static MatInfo? Material(byte[] mat, int idx)
    {
        int tbl = Mat.TableOffset(mat);
        int off = (int)LE32.U(mat, tbl + idx * 4);
        if (off == 0 || off + 36 > mat.Length) return null;
        int inst = (int)LE32.U(mat, off + 0x1c);
        if (inst == 0 || inst + 12 > mat.Length || Tag(LE32.U(mat, inst)) != "INST") return null;
        int nameBind = (int)LE32.U(mat, inst + 4);
        if (Tag(LE32.U(mat, inst - 12)) != "BIND") return null;
        int bv = (int)LE32.U(mat, inst - 8), bx = (int)LE32.U(mat, inst - 4);
        string? name = Tag(LE32.U(mat, nameBind)) == "NAME" ? CStr(mat, (int)LE32.U(mat, nameBind + 4)) : null;
        return new MatInfo(off, inst, nameBind, inst - 12, bv, bx & 0xffff, name);
    }

    internal static int? MaterialByName(byte[] mat, string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        var tbl = Mat.Table(mat);
        for (int i = 0; i < tbl.Length; i++) if (tbl[i] != 0 && Material(mat, i)?.Name == name) return i;
        return null;
    }

    static (int K, int Sub, int N)? RstaProp(byte[] mat, MatInfo m)
    {
        for (int k = 0; k < m.Count; k++)
            if (Tag(LE32.U(mat, m.Block + k * 12)) == "RSTA") return (k, (int)LE32.U(mat, m.Block + k * 12 + 4), (int)(LE32.U(mat, m.Block + k * 12 + 8) & 0xffff));
        return null;
    }

    internal static byte[]? MatRsta(byte[] mat, int idx)
    {
        if (Material(mat, idx) is not { } m || RstaProp(mat, m) is not { } r) return null;
        return mat.AsSpan(r.Sub, r.N * 12).ToArray();
    }

    /// <summary>An integer render-state value of a material (ZBIA, BENA, …), or null.</summary>
    internal static int? RstaInt(byte[] mat, int idx, string tag)
    {
        try
        {
            var r = MatRsta(mat, idx);
            if (r is null) return null;
            for (int k = 0; k < r.Length / 12; k++)
                if (Tag(LE32.U(r, k * 12)) == tag && (LE32.U(r, k * 12 + 8) >> 16) > 1) return (int)LE32.U(r, k * 12 + 4);
        }
        catch { }
        return null;
    }

    internal static string? RstaCull(byte[] mat, int idx)
    {
        try
        {
            var r = MatRsta(mat, idx);
            if (r is null) return null;
            for (int k = 0; k < r.Length / 12; k++)
            {
                uint t = LE32.U(r, k * 12), v = LE32.U(r, k * 12 + 4), x = LE32.U(r, k * 12 + 8);
                if (Tag(t) == "CULL" && (x >> 16) == 1 && v != 0) return CStr(mat, (int)v);
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// The colour the game multiplies a material's picture by (COLO "v4DiffuseColor"), or null for none:
    /// the grey and brown rabbits share the white one's picture, the four bombs share one grey ball.
    /// </summary>
    internal static (float R, float G, float B)? Tint(byte[] mat, int idx)
    {
        try
        {
            if (Material(mat, idx) is not { } m) return null;
            for (int k = 0; k < m.Count; k++)
            {
                int at = m.Block + k * 12;
                if (Tag(LE32.U(mat, at)) != "COLO") continue;
                int v = (int)LE32.U(mat, at + 4), n = (int)(LE32.U(mat, at + 8) & 0xffff), val = -1; bool on = true; string name = "";
                for (int j = 0; j < n; j++)
                {
                    int w = (int)LE32.U(mat, v + j * 12 + 4);
                    switch (Tag(LE32.U(mat, v + j * 12)))
                    {
                        case "NAME": name = CStr(mat, w); break;
                        case "ENAB": on = w != 0; break;
                        case "VALU": if ((LE32.U(mat, v + j * 12 + 8) & 0xffff) >= 3) val = w; break;
                    }
                }
                if (name != "v4DiffuseColor") continue;
                if (!on || val < 0) return null;
                float r = LE32.F(mat, val), g = LE32.F(mat, val + 4), b = LE32.F(mat, val + 8);
                if (!(r >= 0 && g >= 0 && b >= 0 && r <= 8 && g <= 8 && b <= 8)) return null;
                return Math.Abs(r - 1) + Math.Abs(g - 1) + Math.Abs(b - 1) < 0.01f ? null : (r, g, b);
            }
        }
        catch { }
        return null;
    }

    static bool IsSkinned(byte[]? mat, int idx)
    {
        if (mat is null || idx == 0) return false;
        try { var nm = (Material(mat, idx)?.Name ?? "").ToLowerInvariant(); return SkinnedPrefixes.Any(nm.StartsWith); } catch { return false; }
    }

    /// <summary>Whether a prop's visible parts are a character's (their materials under Characters/ in the level they come from).</summary>
    public static bool IsCharacter(byte[] srcMat, List<PrmPart> parts)
    {
        var vis = parts.Where(p => !p.Collision).ToList();
        return vis.Count > 0 && vis.Count(p => (Material(srcMat, p.Material)?.Name ?? "").StartsWith("Characters/", StringComparison.OrdinalIgnoreCase)) * 2 > vis.Count;
    }

    static int? FirstSceneryMaterial(byte[] mat)
    {
        var tbl = Mat.Table(mat);
        for (int i = 0; i < tbl.Length; i++)
        {
            if (tbl[i] == 0) continue;
            var nm = Material(mat, i)?.Name ?? "";
            if (nm.ToLowerInvariant().StartsWith("locations/") && !IsSkinned(mat, i)) return i;
        }
        return null;
    }

    /// <summary>_find_donor_desc: the first description whose mesh has this stride (not a skinned material).</summary>
    static uint[]? FindDonorDesc(byte[] prm, int stride, byte[]? mat)
    {
        var (toc, num) = Prm.Toc(prm);
        for (int cid = 0; cid < num; cid++)
        {
            if (Prm.Chunk(prm, toc, cid, 64) is not { } o) continue;
            var w = LE32.Words(prm, o, 16);
            if ((w[0] >> 16) != Prm.DescMagicHi) continue;
            if (!(w[10] > 0 && w[10] < num) || Prm.Chunk(prm, toc, (int)w[10], 16) is not { } mo) continue;
            int sid = (int)LE32.U(prm, mo);
            if (!(sid > 0 && sid < num) || Prm.Chunk(prm, toc, sid, 16) is not { } so) continue;
            int vc = (int)LE32.U(prm, so), vch = (int)LE32.U(prm, so + 4);
            if (!(vc != 0 && vch > 0 && vch < num)) continue;
            int vsz = (int)LE32.U(prm, toc + vch * 16 + 4);
            if (vsz / vc == stride)
            {
                if (IsSkinned(mat, (int)(w[4] >> 16))) continue;
                return w;
            }
        }
        return null;
    }

    static int? DonorByRsta(byte[] dst, byte[] src, int srcIdx, List<int> candidates)
    {
        var want = MatRsta(src, srcIdx);
        if (want is null) return null;
        var hit = candidates.Where(i => MatRsta(dst, i) is { } r && r.AsSpan().SequenceEqual(want)).ToList();
        foreach (var i in hit) if ((Material(dst, i)?.Name ?? "").StartsWith("Locations/")) return i;
        return hit.Count > 0 ? hit[0] : null;
    }

    static readonly byte[][] TexMagics = [.. new[] { "1TXD1TXD", "3TXD3TXD", "5TXD5TXD", "ABGRABGR", "4A614A61" }.Select(Encoding.ASCII.GetBytes)];

    internal static byte[]? SrcTexBlob(byte[] srcTex, int txid)
    {
        foreach (var mag in TexMagics)
        {
            int pos = 0;
            while (true)
            {
                int i = srcTex.AsSpan(pos).IndexOf(mag);
                if (i < 0) break;
                i += pos; pos = i + 8;
                if (i < 4 || LE32.U(srcTex, i + 8) != (uint)txid) continue;
                int size = (int)LE32.U(srcTex, i - 4), start = i - 4;
                if (size <= 0 || start + size > srcTex.Length) continue;
                return srcTex.AsSpan(start, size).ToArray();
            }
        }
        return null;
    }


    /// <remarks>
    /// ⚠ EVERY texture format, not only DXT1: an imported cut-out or alpha texture (DXT5, ABGR …)
    /// was invisible to this count, so the next import was handed the SAME number and one of the two
    /// props drew the other's texture (or none: black).
    /// </remarks>
    internal static int MaxTxid(byte[] tex, byte[] mat)
    {
        int max = 0;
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
        var tbl = Mat.Table(mat);
        for (int idx = 0; idx < tbl.Length; idx++)
        {
            if (tbl[idx] == 0 || Material(mat, idx) is not { } m) continue;
            for (int k = 0; k < m.Count; k++)
            {
                uint t = LE32.U(mat, m.Block + k * 12), v = LE32.U(mat, m.Block + k * 12 + 4), x = LE32.U(mat, m.Block + k * 12 + 8);
                if (Tag(t) != "TEXT") continue;
                for (int j = 0; j < (x & 0xffff); j++)
                    if (Tag(LE32.U(mat, (int)v + j * 12)) == "TXID") max = Math.Max(max, (int)LE32.U(mat, (int)v + j * 12 + 4));
            }
        }
        return max;
    }

    /// <summary>tex_insert_entry: a texture entry from another level, under a new TXID, with its lookup slot.</summary>
    internal static byte[] TexInsert(byte[] tex, byte[] blob, int newTxid)
    {
        blob = (byte[])blob.Clone();
        LE32.PutU(blob, 4 + 8, (uint)newTxid);
        var h = LE32.Words(tex, 0, 4);
        int insertAt = (int)h[0];
        if (!(insertAt > 0 && insertAt <= tex.Length)) throw new InvalidOperationException("unexpected .TEX header layout");
        var o = new byte[tex.Length + blob.Length];
        tex.AsSpan(0, insertAt).CopyTo(o); blob.CopyTo(o, insertAt); tex.AsSpan(insertAt).CopyTo(o.AsSpan(insertAt + blob.Length));
        int delta = blob.Length;
        for (int k = 0; k < 2; k++) if (h[k] != 0) LE32.PutU(o, k * 4, h[k] + (uint)delta);
        if (h[3] > 0x1000) LE32.PutU(o, 12, h[3] + (uint)delta);
        int table = (int)h[0] + delta, slots = (int)(h[1] - h[0]) / 4;
        if (!(newTxid >= 0 && newTxid < slots)) throw new InvalidOperationException($"TXID {newTxid} outside the {slots}-slot .TEX lookup table");
        LE32.PutU(o, table + newTxid * 4, (uint)insertAt);
        return o;
    }

    /// <summary>
    /// A material carried over WHOLE from another level: every property block deep-copied (render
    /// state, glow, colours, specular, wobble, scroll), every texture it names remapped through
    /// <paramref name="txmap"/>, and its own trailer words. Only the trailer's level-wide words (the
    /// "Standard" class string, the class index) come from <paramref name="donor"/>, a material of
    /// this level.
    /// </summary>
    /// <remarks>
    /// (the author 2026-12-04: "the all pinetree snowy super big is some black texture on it now".) The old
    /// import cloned a LOCAL donor (the tree's own bark) and swapped in the texture and render state.
    /// That kept the donor's trailer: word 3 = 0 (opaque sort, the snow wants 0x36/0x31) and word 6
    /// = 5 (bark; the snow wants 0xD/0x13), and dropped the snow's IlluminationEnabled + colour, so the
    /// cut-out branches and the TRANS_ON_OPAQUE snow layer drew as solid black.
    /// Entry kinds (x &gt;&gt; 16): 1 = string, 2 = inline int, 3 = sub-block of n entries, 0 = float
    /// (n == 1 inline, else a pointer to n floats).
    /// </remarks>
    internal static byte[] ImportWholeMaterial(byte[] mat, int donor, byte[] srcMat, int srcIdx, int dstIdx, Dictionary<uint, uint> txmap, string newName)
    {
        var src = Material(srcMat, srcIdx) ?? throw new InvalidOperationException($"source material {srcIdx} not resolvable");
        var dm = Material(mat, donor) ?? throw new InvalidOperationException($"material {donor} not resolvable");
        var h = LE32.Words(mat, 0, 4);
        int bas = (int)h[0];
        var blob = new List<byte>();
        int Cur() => bas + blob.Count;
        void Pad() { while (blob.Count % 4 != 0) blob.Add(0); }
        int Str(string s) { int o = Cur(); blob.AddRange(Encoding.Latin1.GetBytes(s)); blob.Add(0); Pad(); return o; }
        int Entries(int off, int n, int depth)
        {
            if (depth > 4 || n > 256 || off <= 0 || off + n * 12 > srcMat.Length) throw new InvalidOperationException("material block out of range");
            var ents = new (uint T, uint V, uint X)[n];
            for (int k = 0; k < n; k++)
            {
                uint t = LE32.U(srcMat, off + k * 12), v = LE32.U(srcMat, off + k * 12 + 4), x = LE32.U(srcMat, off + k * 12 + 8);
                uint kind = x >> 16, cnt = x & 0xffff;
                switch (kind)
                {
                    case 1:
                        if (v != 0) { var s = CStr(srcMat, (int)v); v = (uint)Str(s); x = (x & 0xffff0000) | (uint)(s.Length + 1); }
                        break;
                    case 3:
                        v = (uint)Entries((int)v, (int)cnt, depth + 1);
                        break;
                    case 2:
                        if (Tag(t) == "TXID" && v != 0) v = txmap.TryGetValue(v, out var nt) ? nt : throw new InvalidOperationException($"texture {v} not carried over");
                        break;
                    case 0:
                        if (cnt > 1)
                        {
                            if (v == 0 || v + cnt * 4 > srcMat.Length) throw new InvalidOperationException("material value out of range");
                            int o = Cur(); blob.AddRange(srcMat.AsSpan((int)v, (int)cnt * 4).ToArray()); v = (uint)o;
                        }
                        break;
                    default: throw new InvalidOperationException($"unknown material entry kind {kind}");
                }
                ents[k] = (t, v, x);
            }
            int at = Cur();
            foreach (var (t, v, x) in ents) { var e = new byte[12]; LE32.PutU(e, 0, t); LE32.PutU(e, 4, v); LE32.PutU(e, 8, x); blob.AddRange(e); }
            return at;
        }
        int blockOff = Entries(src.Block, src.Count, 0);
        int nameOff = Str(newName);
        void Rec(uint a, uint b, uint c) { var e = new byte[12]; LE32.PutU(e, 0, a); LE32.PutU(e, 4, b); LE32.PutU(e, 8, c); blob.AddRange(e); }
        int nameBindOff = Cur(); Rec(FourCC("NAME"), (uint)nameOff, (LE32.U(srcMat, src.NameBind + 8) & 0xffff0000) | (uint)(newName.Length + 1));
        Rec(FourCC("BIND"), (uint)blockOff, (LE32.U(srcMat, src.BindRec + 8) & 0xffff0000) | (uint)src.Count);
        int instOff = Cur(); Rec(FourCC("INST"), (uint)nameBindOff, LE32.U(mat, dm.Inst + 8));
        int trailerOff = Cur();
        // the donor's trailer for the level-wide words, the source's own sort / shader / variant words
        var trailer = mat.AsSpan(dm.Trailer, 36).ToArray();
        foreach (int w in new[] { 3, 5, 6 }) LE32.PutU(trailer, w * 4, LE32.U(srcMat, src.Trailer + w * 4));
        LE32.PutU(trailer, 0x1c, (uint)instOff);
        blob.AddRange(trailer);
        var bl = blob.ToArray();
        var o2 = new byte[mat.Length + bl.Length];
        mat.AsSpan(0, bas).CopyTo(o2); bl.CopyTo(o2, bas); mat.AsSpan(bas).CopyTo(o2.AsSpan(bas + bl.Length));
        foreach (var k in new[] { 0, 1, 3 }) if (h[k] > 0x1000) LE32.PutU(o2, k * 4, h[k] + (uint)bl.Length);
        LE32.PutU(o2, Mat.TableOffset(o2) + dstIdx * 4, (uint)trailerOff);
        return o2;
    }

    /// <summary>Every texture a material names (TXID entries in its TEXT blocks), non-zero.</summary>
    internal static List<uint> MaterialTxids(byte[] mat, int idx)
    {
        var outl = new List<uint>();
        if (Material(mat, idx) is not { } m) return outl;
        for (int k = 0; k < m.Count; k++)
        {
            uint t = LE32.U(mat, m.Block + k * 12), v = LE32.U(mat, m.Block + k * 12 + 4), x = LE32.U(mat, m.Block + k * 12 + 8);
            if (Tag(t) != "TEXT" || (x >> 16) != 3) continue;
            for (int j = 0; j < (x & 0xffff); j++)
                if (Tag(LE32.U(mat, (int)v + j * 12)) == "TXID" && LE32.U(mat, (int)v + j * 12 + 4) is var id && id != 0 && !outl.Contains(id)) outl.Add(id);
        }
        return outl;
    }

    /// <summary>mat_clone_material: a clone of a material with its diffuse TXID swapped (and another level's render state ported).</summary>
    internal static byte[] CloneMaterial(byte[] mat, int srcIdx, int dstIdx, int newTxid, string newName, (byte[] Mat, int Idx)? rstaFrom, int? zbia = null)
    {
        var src = Material(mat, srcIdx) ?? throw new InvalidOperationException($"material {srcIdx} not resolvable");
        // a chosen depth bias needs a render state of the clone's OWN (a plain clone shares its donor's)
        if (zbia is not null && rstaFrom is null) rstaFrom = (mat, srcIdx);
        int diffK = -1, diffSub = 0, diffN = 0;
        for (int k = 0; k < src.Count; k++)
        {
            uint t = LE32.U(mat, src.Block + k * 12), v = LE32.U(mat, src.Block + k * 12 + 4), x = LE32.U(mat, src.Block + k * 12 + 8);
            if (Tag(t) != "TEXT") continue;
            if (CStr(mat, (int)LE32.U(mat, (int)v + 4)) == "mapDiffuse") { diffK = k; diffSub = (int)v; diffN = (int)(x & 0xffff); break; }
        }
        if (diffK < 0) throw new InvalidOperationException("source material has no mapDiffuse TEXT block");
        var h = LE32.Words(mat, 0, 4);
        int bas = (int)h[0];
        var blob = new List<byte>();
        int Cur() => bas + blob.Count;
        int subOff = Cur();
        var sub = mat.AsSpan(diffSub, diffN * 12).ToArray();
        for (int j = 0; j < diffN; j++) if (Tag(LE32.U(sub, j * 12)) == "TXID") LE32.PutU(sub, j * 12 + 4, (uint)newTxid);
        blob.AddRange(sub);
        int blockOff = Cur();
        var blk = mat.AsSpan(src.Block, src.Count * 12).ToArray();
        LE32.PutU(blk, diffK * 12 + 4, (uint)subOff);
        blob.AddRange(blk);
        if (rstaFrom is { } rf && Material(rf.Mat, rf.Idx) is { } sm && RstaProp(rf.Mat, sm) is { } sp && RstaProp(mat, src) is { } dp)
        {
            var ents = new List<(uint T, uint V, uint X)>();
            for (int k = 0; k < sp.N; k++)
            {
                uint t = LE32.U(rf.Mat, sp.Sub + k * 12), v = LE32.U(rf.Mat, sp.Sub + k * 12 + 4), x = LE32.U(rf.Mat, sp.Sub + k * 12 + 8);
                if ((x >> 16) == 1 && v != 0)
                {
                    var txt = CStr(rf.Mat, (int)v);
                    int off = Cur();
                    blob.AddRange(Encoding.Latin1.GetBytes(txt)); blob.Add(0);
                    while (blob.Count % 4 != 0) blob.Add(0);
                    v = (uint)off; x = (x & 0xffff0000) | (uint)(txt.Length + 1);
                }
                if (zbia is { } zb && Tag(t) == "ZBIA") v = (uint)zb;
                ents.Add((t, v, x));
            }
            int rstaOff = Cur();
            foreach (var (t, v, x) in ents) { var e = new byte[12]; LE32.PutU(e, 0, t); LE32.PutU(e, 4, v); LE32.PutU(e, 8, x); blob.AddRange(e); }
            LE32.PutU(blk, dp.K * 12 + 4, (uint)rstaOff);
            LE32.PutU(blk, dp.K * 12 + 8, (3u << 16) | (uint)ents.Count);
            for (int i = 0; i < blk.Length; i++) blob[blockOff - bas + i] = blk[i];
        }
        int nameOff = Cur();
        blob.AddRange(Encoding.Latin1.GetBytes(newName)); blob.Add(0);
        while (blob.Count % 4 != 0) blob.Add(0);
        void Rec(uint a, uint b, uint c) { var e = new byte[12]; LE32.PutU(e, 0, a); LE32.PutU(e, 4, b); LE32.PutU(e, 8, c); blob.AddRange(e); }
        uint srcNameX = LE32.U(mat, src.NameBind + 8);
        int nameBindOff = Cur(); Rec(FourCC("NAME"), (uint)nameOff, (srcNameX & 0xffff0000) | (uint)(newName.Length + 1));
        uint srcBindX = LE32.U(mat, src.BindRec + 8);
        Rec(FourCC("BIND"), (uint)blockOff, srcBindX);
        uint srcInstX = LE32.U(mat, src.Inst + 8);
        int instOff = Cur(); Rec(FourCC("INST"), (uint)nameBindOff, srcInstX);
        int trailerOff = Cur();
        var trailer = mat.AsSpan(src.Trailer, 36).ToArray();
        LE32.PutU(trailer, 0x1c, (uint)instOff);
        blob.AddRange(trailer);
        var bl = blob.ToArray();
        var o = new byte[mat.Length + bl.Length];
        mat.AsSpan(0, bas).CopyTo(o); bl.CopyTo(o, bas); mat.AsSpan(bas).CopyTo(o.AsSpan(bas + bl.Length));
        foreach (var k in new[] { 0, 1, 3 }) if (h[k] > 0x1000) LE32.PutU(o, k * 4, h[k] + (uint)bl.Length);
        LE32.PutU(o, Mat.TableOffset(o) + dstIdx * 4, (uint)trailerOff);
        return o;
    }

    /// <summary>import_material: a texture + material carried in from the prop's own level.</summary>
    static (byte[] Tex, byte[] Mat, int Idx) ImportMaterial(byte[] tex, byte[] mat, byte[] srcTex, int srcTxid, int donor, string label, (byte[] Mat, int Idx) rstaFrom)
    {
        // the material WHOLE, under its own name (so the next prop wearing it finds it by name), with
        // every texture it uses; the old donor clone only when that cannot be read
        try
        {
            var srcName = Material(rstaFrom.Mat, rstaFrom.Idx)?.Name;
            var tbl0 = Mat.Table(mat);
            int idx0 = Enumerable.Range(0, tbl0.Length).Where(i => tbl0[i] != 0).DefaultIfEmpty(-1).Max() + 1;
            if (!string.IsNullOrEmpty(srcName) && idx0 > 0 && idx0 < tbl0.Length)
            {
                var t2 = tex;
                var map = new Dictionary<uint, uint>();
                int next = MaxTxid(tex, mat) + 1;
                foreach (var id in MaterialTxids(rstaFrom.Mat, rstaFrom.Idx))
                {
                    var tb = SrcTexBlob(srcTex, (int)id) ?? throw new InvalidOperationException($"texture {id} is not in the source level");
                    int nt = next++;
                    t2 = TexInsert(t2, tb, nt);
                    map[id] = (uint)nt;
                }
                var m2 = ImportWholeMaterial(mat, donor, rstaFrom.Mat, rstaFrom.Idx, idx0, map, srcName);
                return (t2, m2, idx0);
            }
        }
        catch (Exception e) { System.Diagnostics.Debug.WriteLine("whole material import: " + e.Message); }
        var blob = SrcTexBlob(srcTex, srcTxid) ?? throw new InvalidOperationException($"texture {srcTxid} is not in the source level");
        int newTxid = MaxTxid(tex, mat) + 1;
        tex = TexInsert(tex, blob, newTxid);
        var tbl = Mat.Table(mat);
        int newIdx = Enumerable.Range(0, tbl.Length).Where(i => tbl[i] != 0).DefaultIfEmpty(-1).Max() + 1;
        if (newIdx <= 0) throw new InvalidOperationException("this level has no material table");
        if (newIdx >= tbl.Length) throw new InvalidOperationException("material table is full");
        mat = CloneMaterial(mat, donor, newIdx, newTxid, label, rstaFrom);
        return (tex, mat, newIdx);
    }

    /// <summary>resolve_materials: a material in THIS level for each pass -- by name, else imported.</summary>
    static Dictionary<PrmPart, int> ResolveMaterials(byte[] prm, ref byte[] mat, ref byte[] tex, List<PrmPart> parts, byte[] srcMat, byte[] srcTex, string label)
    {
        var chosen = new Dictionary<PrmPart, int>();
        foreach (var part in parts)
        {
            var dw = FindDonorDesc(prm, part.Stride, mat);
            int material = dw is not null ? (int)(dw[4] >> 16) : 0;
            var same = MaterialByName(mat, part.Name);
            bool decided = false;
            if (same is { } sm) { material = sm; decided = true; }
            else if (part.Txid is { } txid && txid != 0)
            {
                try
                {
                    int? sib = null;
                    foreach (var other in parts)
                    {
                        if (other == part || other.Collision) continue;
                        if (MaterialByName(mat, other.Name) is { } hit) { sib = hit; break; }
                    }
                    var byState = DonorByRsta(mat, srcMat, part.Material, Prm.StrideMaterials(prm, part.Stride));
                    if (byState is { } bs && IsSkinned(mat, bs)) byState = null;
                    int donor = sib ?? byState ?? material;
                    (tex, mat, material) = ImportMaterial(tex, mat, srcTex, txid, donor, label, (srcMat, part.Material));
                    decided = true;
                }
                catch { }
            }
            if (!decided && IsSkinned(mat, material)) material = FirstSceneryMaterial(mat) ?? 0;
            chosen[part] = material;
            try { part.MatTwoSided = RstaCull(mat, material) == "TwoSided"; } catch { part.MatTwoSided = false; }
        }
        return chosen;
    }

    // ── geometry helpers ────────────────────────────────────────────────────────────────────

    /// <summary>box_hull_part: a 12-triangle box hull from the visible bounds, for a prop that ships without one.</summary>
    static PrmPart? BoxHull(List<PrmPart> parts)
    {
        var vis = parts.Where(p => !p.Collision && !p.Helper).ToList();
        var pts = vis.SelectMany(p => p.Positions()).ToList();
        if (pts.Count == 0) return null;
        double[] lo = [pts.Min(q => q.X), pts.Min(q => q.Y), pts.Min(q => q.Z)], hi = [pts.Max(q => q.X), pts.Max(q => q.Y), pts.Max(q => q.Z)];
        if (Enumerable.Range(0, 3).Max(k => hi[k] - lo[k]) > HullMaxSize) return null;
        var d = vis.OrderByDescending(p => p.VCount).First();
        int stride = d.Stride;
        double[][] corners = [[lo[0], lo[1], lo[2]], [hi[0], lo[1], lo[2]], [hi[0], lo[1], hi[2]], [lo[0], lo[1], hi[2]], [lo[0], hi[1], lo[2]], [hi[0], hi[1], lo[2]], [hi[0], hi[1], hi[2]], [lo[0], hi[1], hi[2]]];
        var verts = new byte[8 * stride];
        for (int i = 0; i < 8; i++) for (int k = 0; k < 3; k++) LE32.PutF(verts, i * stride + k * 4, (float)corners[i][k]);
        int[] flat = [0, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7, 0, 1, 5, 0, 5, 4, 1, 2, 6, 1, 6, 5, 2, 3, 7, 2, 7, 6, 3, 0, 4, 3, 4, 7];
        var idx = new byte[4 + flat.Length * 2];
        LE32.PutH(idx, 0, 1); LE32.PutH(idx, 2, (ushort)flat.Length);
        for (int i = 0; i < flat.Length; i++) LE32.PutH(idx, 4 + i * 2, (ushort)flat[i]);
        var words = (uint[])d.Words.Clone(); words[5] = 0x70;
        return new PrmPart { Verts = verts, Idx = idx, VCount = 8, Stride = stride, Words = words, Sidecar = [8, 0, 8, 0], Material = d.Material, Txid = 0, Name = Prm.CollisionMaterial, Collision = true };
    }

    /// <summary>Mesh description word 7 of a pass that collides but is never drawn (every `_Glacier/Collision` hull).</summary>
    const uint CollisionOnly = 0x00800000;

    static void SetDescFlags(byte[] prm, int desc, uint bits)
    {
        var (toc, _) = Prm.Toc(prm);
        if (Prm.Chunk(prm, toc, desc, 64) is { } o) LE32.PutU(prm, o + 20, LE32.U(prm, o + 20) | bits);
    }

    static byte[]? LevelRecord(byte[] oct, byte[] prm, int prim)
    {
        var (toc, _) = Prm.Toc(prm);
        if (Prm.Chunk(prm, toc, prim, 64) is not { } o) return null;
        uint w7 = LE32.U(prm, o + 28);
        if (w7 == 0) return null;
        int off = (int)w7 - 5;
        if (off < 0 || off + 4 > oct.Length) return null;
        int size = (int)LE32.U(oct, off);
        if (size < 0x40 || off + size > oct.Length) return null;
        return oct.AsSpan(off, size).ToArray();
    }

    /// <summary>own_collision: a record of the prop's own, shaped after a template, inserted before the sentinel.</summary>
    static byte[] OwnCollision(byte[] prm, byte[] oct, int ourPrim, List<int> collDescs, byte[] template)
    {
        var (toc, _) = Prm.Toc(prm);
        int bas = Coll.RecordsEnd(prm, oct) ?? throw new InvalidOperationException("this level has no collision records to append to");
        int sentinel = bas - 4;
        var strips = collDescs.SelectMany(d => Coll.StripsOf(prm, toc, d)).ToList();
        var allv = strips.SelectMany(s => s.Verts).ToList();
        if (allv.Count == 0) throw new InvalidOperationException("no vertices resolved from the collision mesh");
        double minx = allv.Min(v => v.X), maxx = allv.Max(v => v.X), miny = allv.Min(v => v.Y), maxy = allv.Max(v => v.Y), minz = allv.Min(v => v.Z), maxz = allv.Max(v => v.Z);
        double[] org = [(minx + maxx) / 2.0, (miny + maxy) / 2.0, (minz + maxz) / 2.0];
        double span = Math.Max(Math.Max(maxx - minx, maxy - miny), Math.Max(maxz - minz, 1e-3));
        double scale = 65536.0 / (span * 1.10);
        int Q(double v, int a) => Math.Max(0, Math.Min(65535, LE32.Round((v - org[a]) * scale) + 32768));
        var rec = (byte[])template.Clone();
        int size = (int)LE32.U(rec, 0);
        if (size != rec.Length || size < 0x40) throw new InvalidOperationException("the template record is not usable");
        int objBase = 0x20 + (int)LE32.U(rec, 0x20);
        int nobj = (size - objBase) / 16;
        if (nobj <= 0) throw new InvalidOperationException("the template record carries no collision objects");
        foreach (var at in new[] { 0x08, 0x24 }) { LE32.PutF(rec, at, (float)org[0]); LE32.PutF(rec, at + 4, (float)org[1]); LE32.PutF(rec, at + 8, (float)org[2]); LE32.PutF(rec, at + 12, (float)scale); }
        int oldEntries = (oct.Length - bas) / 8;
        var newSub = new List<byte>();
        for (int i = 0; i < nobj; i++)
        {
            var sp = strips[Math.Min(i, strips.Count - 1)];
            var vv = sp.Verts.Count > 0 ? sp.Verts : allv;
            LE32.PutU(rec, objBase + i * 16, (uint)((oldEntries + i) * 8));
            int[] qs = [Q(vv.Min(v => v.X), 0), Q(vv.Min(v => v.Y), 1), Q(vv.Min(v => v.Z), 2), Q(vv.Max(v => v.X), 0), Q(vv.Max(v => v.Y), 1), Q(vv.Max(v => v.Z), 2)];
            for (int k = 0; k < 6; k++) LE32.PutH(rec, objBase + i * 16 + 4 + k * 2, (ushort)qs[k]);
            var e = new byte[8]; LE32.PutU(e, 0, (uint)sp.Start); LE32.PutU(e, 4, (uint)sp.Desc); newSub.AddRange(e);
        }
        var o = new byte[oct.Length + rec.Length + newSub.Count];
        oct.AsSpan(0, sentinel).CopyTo(o);
        rec.CopyTo(o, sentinel);
        oct.AsSpan(sentinel).CopyTo(o.AsSpan(sentinel + rec.Length));
        newSub.ToArray().CopyTo(o, oct.Length + rec.Length);
        int po = Prm.Chunk(prm, toc, ourPrim, 64)!.Value;
        LE32.PutU(prm, po + 28, (uint)(sentinel + 5));
        return o;
    }

    static double[] Apply(double[] m, double x, double y, double z) => [m[0] * x + m[1] * y + m[2] * z, m[3] * x + m[4] * y + m[5] * z, m[6] * x + m[7] * y + m[8] * z];

    static double[] OrientedBBox(double[] bb, double[] m)
    {
        double[] lo = [1e30, 1e30, 1e30], hi = [-1e30, -1e30, -1e30];
        foreach (var cx in new[] { bb[0], bb[3] }) foreach (var cy in new[] { bb[1], bb[4] }) foreach (var cz in new[] { bb[2], bb[5] })
                {
                    var w = Apply(m, cx, cy, cz);
                    for (int r = 0; r < 3; r++) { lo[r] = Math.Min(lo[r], w[r]); hi[r] = Math.Max(hi[r], w[r]); }
                }
        return [lo[0], lo[1], lo[2], hi[0], hi[1], hi[2]];
    }

    static int TrianglesOf(PrmPart p) => p.Idx.Length >= 4 ? LE32.H(p.Idx, 2) / 3 : 0;

    // ── the level a prop ships in ───────────────────────────────────────────────────────────

    /// <summary>A shipped level read only for the parts we need, kept for the whole build.</summary>
    public sealed class Source
    {
        public required string Zip;
        byte[]? _prm, _mat, _tex, _oct;
        byte[] Read(string ext)
        {
            using var z = System.IO.Compression.ZipFile.OpenRead(Zip);
            var e = z.Entries.First(x => x.FullName.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
            using var s = e.Open(); using var ms = new MemoryStream(); s.CopyTo(ms); return ms.ToArray();
        }
        public byte[] Prm => _prm ??= Read(".prm");
        public byte[] Mat => _mat ??= Read(".mat");
        public byte[] Tex => _tex ??= Read(".tex");
        public byte[] Oct => _oct ??= Read(".oct");
    }

    /// <summary>The shipped levels by stem (lowercase), from a game folder.</summary>
    public static Dictionary<string, Source> ShippedLevels(params string?[] gameDirs)
    {
        var d = new Dictionary<string, Source>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in gameDirs)
        {
            if (string.IsNullOrEmpty(g)) continue;
            var root = Path.Combine(g, "Scenes", "Locations");
            if (!Directory.Exists(root)) continue;
            foreach (var dir in Directory.GetDirectories(root))
            {
                var code = Path.GetFileName(dir);
                if (!(code.Length == 3 && code[0] is 'C' or 'c' && char.IsDigit(code[1]) && char.IsDigit(code[2]))) continue;
                // ⚠ the level as SHIPPED: its .ORIG when a mod was installed into it (an asset is
                // found by its chunks, and a mod's textures must not ride into a built level)
                foreach (var z in Directory.GetFiles(dir, "*.zip"))
                    d.TryAdd(Path.GetFileNameWithoutExtension(z), new Source { Zip = File.Exists(z + ".ORIG") ? z + ".ORIG" : z });
            }
        }
        return d;
    }

    // ── the hosts, surveyed once per build ──────────────────────────────────────────────────

    public sealed class Survey
    {
        public required List<TerrainPass.Host> Rows;
        public required int TerrainPrim;
    }

    /// <summary>
    /// The hosts still free. ⚠ Only a prim that was taken over IN PLACE (its header rewritten for the
    /// new prop) is gone for every entity sharing it; a prop that gets a prim of its own only repoints
    /// its entity, and the others sharing the old mesh stay free. The old rule dropped all of them, so
    /// a template whose props are instances of a few meshes ran out at ~94 of its 311 entities (the author
    /// 2026-12-03: "think we just need too make the cap unlimited" -- 9 trees were never built).
    /// </summary>
    static List<TerrainPass.Host> Spend(List<TerrainPass.Host> rows, HashSet<int> used, HashSet<int> hijacked)
        => [.. rows.Where(h => !used.Contains(h.PrimIdx) && (h.Prim == 0 || !hijacked.Contains(h.Prim)))];

    /// <summary>
    /// place_asset. <paramref name="world"/> is the prop's world orientation (row-major, world = M·v,
    /// as the editor draws it); <paramref name="worldPos"/> the point its visible bottom stands on.
    /// Returns a log line; adds the host's prim instruction to <paramref name="used"/>.
    /// </summary>
    public static string Place(LevelFile lv, string assetsDir, string assetId, double[] worldPos, double[] world,
                               Dictionary<string, Source> levels, Survey survey, double[] terrainPos, HashSet<int> used,
                               Func<double, double, double?>? groundAt, double[]? standAt = null)
    {
        var aj = Path.Combine(assetsDir, "entities", assetId, "asset.json");
        var rec = JsonNode.Parse(PyStudio.JsonText(aj)) as JsonObject ?? throw new InvalidOperationException("no asset.json");
        string name = rec["name"]?.ToString() ?? "asset";
        Source? src = null; List<PrmPart> parts = []; int srcPrim = 0;
        foreach (var where in rec["found_in"] as JsonArray ?? [])
        {
            if (where is not JsonObject w || !levels.TryGetValue(w["level"]?.ToString() ?? "", out var cand)) continue;
            int prim = (int)PyStudio.N(w["prim"]);
            var allp = Prm.PropParts(cand.Prm, cand.Mat, prim);
            var vis = allp.Where(q => !q.Collision).ToList();
            if (vis.Count > 0 && PartsId(vis) == assetId) { src = cand; parts = allp; srcPrim = prim; break; }
        }
        if (src is null) throw new InvalidOperationException($"could not read {name} from any level it was found in");
        // ⚠ a CHARACTER's body is not a prop: its materials are skinned, so the game draws it with the
        // character shader, which uploads a bone palette a prop does not have -- the garbage count
        // overflowed the 768-slot shader-constant buffer and the game asserted (ninja.exe+0x922dc)
        // a moment after the level loaded (the author 2026-12-01: three samurai bodies the catalogue calls
        // "Ground"). Refused, with the reason in the build log.
        if (IsCharacter(src.Mat, parts)) throw new InvalidOperationException("this is a character's body (a skinned mesh), not a prop — the game can't draw one standing still, it crashes");
        // THE HITBOX: the passes the prop's collision record tests where it ships -- a "_Glacier/Collision"
        // mesh, or (most props) its visible mesh itself; a box hull only for a prop with no record
        // ⚠ a pass in the record BLOCKS only with a character-collision bit (desc word 5 & 0x70): C01's
        // walls/floors/ground are 0x7A/0x172/0x52, its collision meshes 0x70/0x60, while plants, water
        // surfaces and decorative wood are 0x102 -- in the record for the camera and arrows only. A
        // record that blocks nothing is walk-through, as in the game; a box hull only with no record.
        var hitDescs = Coll.RecordDescs(src.Prm, src.Oct, srcPrim);
        bool IsHit(PrmPart q) => q.Collision || (q.Desc != 0 && hitDescs.Contains(q.Desc) && q.Words.Length > 5 && (q.Words[5] & Coll.BlockBits) != 0);
        bool madeHull = false;
        if (!parts.Any(IsHit) && hitDescs.Count == 0 && BoxHull(parts) is { } hull) { parts = [.. parts, hull]; madeHull = true; }
        var (stoc, _) = Prm.Toc(src.Prm);
        var srcPrimWords = LE32.Words(src.Prm, Prm.Chunk(src.Prm, stoc, srcPrim, 64)!.Value, 16);
        int need = 0;
        foreach (var cp in parts.Where(IsHit)) need += Math.Max(1, (TrianglesOf(cp) + 31) / 32);

        // the host: a record to take over, followed by the static world, on, nearest the drop point
        var hosts = Spend(survey.Rows, used, lv.HijackedPrims);
        foreach (var h in hosts) h.Distance = (long)Math.Round(Math.Max(Math.Abs(h.Pos[0] - worldPos[0]), Math.Max(Math.Abs(h.Pos[1] - worldPos[1]), Math.Abs(h.Pos[2] - worldPos[2]))), MidpointRounding.ToEven);
        hosts = [.. hosts.OrderBy(h => !h.Takeover).ThenBy(h => !h.Static).ThenBy(h => !h.Active).ThenBy(h => h.Distance)];
        if (need > 1 && hosts.Count > 0)
        {
            var roomy = hosts.Where(h => h.Objects >= need).ToList();
            if (roomy.Count > 0) hosts = [.. roomy, .. hosts.Where(h => !roomy.Contains(h))];
        }
        if (hosts.Count == 0) throw new InvalidOperationException($"this scene has no entity left to carry a prop ({used.Count} already used)");
        var host = hosts[0];
        bool shortOf = need > 1 && host.Objects > 0 && host.Objects < need;

        var prm = lv.Get(".prm"); var mat = lv.Get(".mat"); var tex = lv.Get(".tex");
        var ins = lv.ParsedPrp().Ins;
        double[]? hostAuthored = null;
        try { hostAuthored = Oct.WorldBox(ins, host.PosIdx, host.PrimIdx, prm, host.Prim, Bounds.Matrices(ins)); } catch { }

        var label = name.Length > 20 ? name[..20] : name;
        var chosen = ResolveMaterials(prm, ref mat, ref tex, parts, src.Mat, src.Tex, label);
        var app = Prm.AppendPropChunks(prm, parts, q => chosen[q], srcPrimWords);
        var newPrm = app.Prm;
        int primId = app.Prim;
        int? hijack = host.Takeover ? host.Prim : null;
        if (hijack is { } hp) lv.HijackedPrims.Add(hp);
        if (hijack is { } hj)
        {
            var (ntoc, _) = Prm.Toc(newPrm);
            if (Prm.Chunk(newPrm, ntoc, hj, 64) is { } po)
            {
                if (!lv.HijackedBoxes.ContainsKey(hj)) lv.HijackedBoxes[hj] = [.. Enumerable.Range(0, 6).Select(a => (double)LE32.F(newPrm, po + 32 + a * 4))];
                LE32.PutU(newPrm, po + 20, (uint)app.Descs.Count);
                LE32.PutU(newPrm, po + 24, (uint)app.List);
                for (int a = 0; a < 6; a++) LE32.PutF(newPrm, po + 32 + a * 4, (float)app.BBox[a]);
                primId = hj;
            }
            else hijack = null;
        }
        lv.Set(".mat", mat); lv.Set(".tex", tex);

        var oct = lv.Get(".oct");
        var coll = parts.Select((q, k) => (q, k)).Where(t => IsHit(t.q)).Select(t => app.Descs[t.k]).ToList();
        // only a pure collision pass is flagged collision-only; a visible pass that is also the hitbox stays drawn
        var collOnly = parts.Select((q, k) => (q, k)).Where(t => t.q.Collision).Select(t => app.Descs[t.k]).ToList();
        string? collNote = null;
        if (coll.Count > 0)
        {
            try
            {
                foreach (var d in collOnly) SetDescFlags(newPrm, d, 0x102);
                // a record of its OWN, sized to its whole hitbox (as the terrain bands have): taking over
                // a host's record, or shaping one after the terrain's, capped it at their slot counts --
                // with the real hitboxes that left most props "partly solid (1 of 20 strips)"
                var (ntoc, _) = Prm.Toc(newPrm);
                int po = Prm.Chunk(newPrm, ntoc, primId, 64)!.Value;
                if (LE32.U(newPrm, po + 28) == 0)
                {
                    // a new prim has no record to copy the header of: lend it the terrain's
                    int tpo = Prm.Chunk(newPrm, ntoc, survey.TerrainPrim, 64) ?? throw new InvalidOperationException("this scene has no terrain record to shape collision after");
                    uint tw7 = LE32.U(newPrm, tpo + 28);
                    if (tw7 == 0) throw new InvalidOperationException("this scene has no terrain record to shape collision after");
                    LE32.PutU(newPrm, po + 28, tw7);
                }
                oct = Coll.OwnRecord(newPrm, oct, primId, coll);
                shortOf = false;
            }
            catch (Exception e) { collNote = e.Message; }
        }
        else collNote = "this asset has no collision mesh";
        lv.Set(".prm", newPrm);
        lv.Set(".oct", oct);

        // where it stands: its VISIBLE bottom on the drop point, turned as the editor shows it
        var visPts = parts.Where(p => !p.Collision).SelectMany(p => p.Positions()).ToList();
        double[] bb = visPts.Count > 0 ? [visPts.Min(q => q.X), visPts.Min(q => q.Y), visPts.Min(q => q.Z), visPts.Max(q => q.X), visPts.Max(q => q.Y), visPts.Max(q => q.Z)] : app.BBox;
        var objs = SceneGraph.Walk(ins);
        var mats = Bounds.Matrices(ins);
        var anc = Bounds.AncestorMatrix(ins, objs, mats, host.PrimIdx);
        var mtx = Bounds.MatMul(world, Bounds.Transpose(anc));
        var obb = OrientedBBox(bb, world);
        double[] stand = standAt is not null ? [.. standAt] : [worldPos[0], worldPos[1] - obb[1], worldPos[2]];
        // prop_follow_ground: a prop within 2.2 m of the ground that was BUILT is seated on it (the
        // editor's unsculpted ground is drawn at the slab's top, the built one at its base); one
        // higher up is up there on purpose
        double bottom = stand[1] + obb[1];
        if (groundAt?.Invoke(stand[0], stand[2]) is { } gNow && Math.Abs(bottom - gNow) <= 220.0) stand[1] += gNow - bottom;
        ins[host.PrimIdx].Num = primId;
        for (int n = 0; n < 3; n++) ins[host.PosIdx[n]].Num = (float)stand[n];
        var row = mats.FirstOrDefault(m => m.PrimIdx == host.PrimIdx).Row;
        if (row is not null)
        {
            var stored = Bounds.Transpose(mtx);
            for (int n = 0; n < 9; n++) ins[row[n]].Num = (float)stored[n];
        }

        // the static world: the host's box moved to where the prop now stands
        int moved = 0;
        if (hostAuthored is not null)
        {
            try
            {
                var o3 = (byte[])lv.Get(".oct").Clone();
                var idx = new Oct.Index(o3, Oct.Walk(o3, Oct.FirstRecord(lv.Get(".prm"))));
                double[] now = [stand[0] + obb[0], stand[1] + obb[1], stand[2] + obb[2], stand[0] + obb[3], stand[1] + obb[4], stand[2] + obb[5]];
                if (Oct.Relocate(o3, idx, hostAuthored, now, lv.ClaimedOct) is not null) moved = 1;
                lv.Set(".oct", o3);
            }
            catch { }
        }
        // ⚠ no static entry = the game never tests this prop's collision, whatever its record holds
        // (the author 2026-12-02, EPIC2: ~50 of 70 trees walk-through while the log said "solid"). Its
        // collision mesh is handed to the ground band under it instead (SharedGround, after all props).
        bool orphan = moved == 0 && collNote is null;
        if (orphan)
        {
            var (ntoc, nnum) = Prm.Toc(newPrm);
            var cparts = coll.Select(d => Prm.MeshFromDesc(newPrm, ntoc, nnum, d)).OfType<PrmPart>().ToList();
            if (cparts.Count > 0) lv.Orphans.Add(new SharedGround.Orphan(name, cparts, world, stand));
            else collNote = "its collision mesh could not be read back";
        }
        // its FOOTPRINT, for the navmesh: the world box of what you bump into (its collision passes),
        // so a samurai paths round the trunk, not round the canopy
        if (collNote is null)
        {
            double[] lo = [1e30, 1e30, 1e30], hi = [-1e30, -1e30, -1e30];
            foreach (var cp in parts.Where(IsHit))
                foreach (var (x, y, z) in cp.Positions())
                {
                    var wv = Apply(world, x, y, z);
                    for (int a = 0; a < 3; a++) { lo[a] = Math.Min(lo[a], wv[a] + stand[a]); hi[a] = Math.Max(hi[a], wv[a] + stand[a]); }
                }
            if (lo[0] < hi[0]) lv.Footprints.Add([lo[0], lo[1], lo[2], hi[0], hi[1], hi[2]]);
        }

        // the host switched on with the terrain entity's control word, its declaration's mesh id ours
        var (gms, slack) = SceneGraph.GmsDecompress(lv.Get(".gms"));
        if (SceneGraph.OwnerObject(objs, host.PrimIdx) is { } owner)
        {
            uint wantCtl = 0;
            var tb = Bounds.Blocks(ins).FirstOrDefault(b => b.Prim == survey.TerrainPrim);
            if (tb.Pos is not null && SceneGraph.OwnerObject(objs, tb.PrimIdx) is { } trec) wantCtl = SceneGraph.ReadField(gms, trec.Index - 1, SceneGraph.ControlOff);
            if (wantCtl != 0) SceneGraph.WriteField(gms, owner.Index - 1, SceneGraph.ControlOff, wantCtl);
            else SceneGraph.SetActive(gms, owner.Index - 1, true);
            SceneGraph.WriteField(gms, owner.Index - 1, SceneGraph.PrimitiveOff, (uint)primId);
            lv.Set(".gms", SceneGraph.GmsCompress(gms, slack));
        }
        used.Add(host.PrimIdx);
        var solid = collNote is null ? (shortOf ? $"partly solid ({host.Objects} of {need} collision strips fit)" : madeHull ? "solid (box hull)"
                    : parts.Any(q => q.Collision) ? "solid" : "solid (its own mesh, as in the game)") : "walk-through: " + collNote;
        if (orphan && collNote is null) solid += " — via the ground";
        return $"{name} — {solid}";
    }

    /// <summary>
    /// breakables.asset_meshes: one library asset's passes appended to the level (materials resolved
    /// or imported, as a prop placement does). Nothing is repointed: the caller decides what draws it.
    /// Returns its new prim, its collision desc ids (a box hull when it ships none) and its local box.
    /// </summary>
    /// <param name="lift">
    /// Every vertex moved DOWN by this much (collision included), so the object drawing it can stand
    /// that much higher and look the same: a breakable's loot pops from its object's position, and a
    /// destroyed tent's has to pop above the canvas, not under it (Breakables.Apply).
    /// </param>
    /// <param name="catchLoot">
    /// The stage the loot pops onto: a second prim is appended, its FLOOR (see below), for a static
    /// host to carry (<see cref="Breakables"/>).
    /// </param>
    public static (int Prim, List<int> CollDescs, double[] BBox, int FloorPrim, List<int> FloorDescs) AppendAsset(LevelFile lv, string assetsDir, string assetId, Dictionary<string, Source> levels, double lift = 0, bool catchLoot = false)
    {
        var aj = Path.Combine(assetsDir, "entities", assetId, "asset.json");
        var rec = JsonNode.Parse(PyStudio.JsonText(aj)) as JsonObject ?? throw new InvalidOperationException("no asset.json");
        string name = rec["name"]?.ToString() ?? "asset";
        Source? src = null; List<PrmPart> parts = []; int srcPrim = 0;
        foreach (var where in rec["found_in"] as JsonArray ?? [])
        {
            if (where is not JsonObject w || !levels.TryGetValue(w["level"]?.ToString() ?? "", out var cand)) continue;
            int prim = (int)PyStudio.N(w["prim"]);
            var allp = Prm.PropParts(cand.Prm, cand.Mat, prim);
            var vis = allp.Where(q => !q.Collision).ToList();
            if (vis.Count > 0 && PartsId(vis) == assetId) { src = cand; parts = allp; srcPrim = prim; break; }
        }
        if (src is null) throw new InvalidOperationException($"could not read {name} from any level it was found in");
        // THE HITBOX AS IT SHIPS: every pass the source's own collision record tests, each with its own
        // collision bits (desc word 5). ⚠ The game's tent splits the work (C04/C06/C08, all 3 stages):
        // its "_Glacier/Collision" hull is 0x70 -- characters only -- while the canvas, flags and poles
        // are 0x102 and in the record too, so an ARROW or a sword lands on the canvas: Fabric, whose
        // arrows stick (ZProjectileArrow::CanArrowStickInMaterial), with Fabric's hit effect. This used
        // to put only the hull in the record and OR 0x102 into it, so every hit landed on the hidden
        // hull -- material "Default": arrows bounced off and the hit effect was Default's (the author
        // 2026-12-08: "the material doesent hold arrows" / "tree cut effect"). Only an asset whose source
        // has no record still gets the old hull (its own collision pass, or a box) made hittable.
        var hitDescs = Coll.RecordDescs(src.Prm, src.Oct, srcPrim);
        bool asShipped = hitDescs.Count > 0 && parts.Any(p => p.Desc != 0 && hitDescs.Contains(p.Desc));
        if (!asShipped && !parts.Any(p => p.Collision) && BoxHull(parts) is { } hull) parts = [.. parts, hull];
        if (lift != 0)
            foreach (var p in parts)
            {
                p.Verts = (byte[])p.Verts.Clone();   // the source level's bytes stay as they are
                for (int i = 0; i < p.VCount; i++) LE32.PutF(p.Verts, i * p.Stride + 4, (float)(LE32.F(p.Verts, i * p.Stride + 4) - lift));
            }
        var (stoc, _) = Prm.Toc(src.Prm);
        var words = LE32.Words(src.Prm, Prm.Chunk(src.Prm, stoc, srcPrim, 64)!.Value, 16);
        var prm = lv.Get(".prm"); var mat = lv.Get(".mat"); var tex = lv.Get(".tex");
        var chosen = ResolveMaterials(prm, ref mat, ref tex, parts, src.Mat, src.Tex, name.Length > 20 ? name[..20] : name);
        var app = Prm.AppendPropChunks(prm, parts, q => chosen[q], words, doubleSheets: false);
        List<int> coll;
        if (asShipped)
            coll = [.. parts.Select((q, k) => (q, k)).Where(t => t.q.Desc != 0 && hitDescs.Contains(t.q.Desc)).Select(t => app.Descs[t.k])];
        else
        {
            coll = [.. parts.Select((q, k) => (q, k)).Where(t => t.q.Collision).Select(t => app.Descs[t.k])];
            foreach (var d in coll) SetDescFlags(app.Prm, d, 0x102);
        }
        // ⚠ THE LOOT ONLY LANDS ON THE STATIC WORLD. A dropped coin's line test (ZPopItem::FrameUpdate →
        // ZTreeGroup::ChkLineColi, mask 2) passes 0 for the flag that makes ZCollisionBase::CalcLineColi_
        // run its DYNAMIC pass (vt+0x58), so it is tested against the static bound trees (.oct) alone.
        // The game's tent groups are BOUNDING_Static -- C06's Tent_Destroyed has its own entry there,
        // switched off at load like ours -- but a tent here rides a vase's group, which is
        // BOUNDING_DynamicAutoAssign: the player and arrows stand on and stick in its stages, the coins
        // fall straight through the canvas (the author 2026-12-08: "the tent with flag sometimes has the coins
        // randomly falling below the tent and under the terrain" / "still falls frouh" -- Builder 12's
        // reversed twins on the drawn stage were dynamic too, so they caught nothing). So this stage
        // also gets a FLOOR: its coin-solid surfaces (bit 0x2: the canvas, flag and poles, both
        // windings) in a prim of their own whose every pass only collides (desc word 7 = 0x00800000, as
        // the game's own collision-only passes are flagged), for a static host to carry where the stage
        // is drawn (Breakables.Floor). Same materials, so a coin hitting it sounds like the canvas.
        int floorPrim = 0; List<int> floorDescs = [];
        if (catchLoot)
        {
            var floor = new List<PrmPart>();
            foreach (var p in parts)
            {
                bool coin = asShipped
                    ? !p.Collision && p.Desc != 0 && hitDescs.Contains(p.Desc) && p.Words.Length > 7 && (p.Words[5] & 0x2) != 0
                    : p.Collision && p.Words.Length > 7;
                if (!coin) continue;
                foreach (var idx in Prm.ReversedIdx(p.Idx) is { } rev ? [p.Idx, rev] : new[] { p.Idx })
                {
                    var w = (uint[])p.Words.Clone(); w[7] = CollisionOnly;
                    if (!asShipped) w[5] |= 0x102;
                    var f = new PrmPart { Desc = p.Desc, Verts = p.Verts, Idx = idx, VCount = p.VCount, Stride = p.Stride, Material = p.Material, Flags = p.Flags,
                                          Words = w, Sidecar = p.Sidecar, Name = p.Name, Txid = p.Txid, Helper = p.Helper, MatTwoSided = true };
                    chosen[f] = chosen[p];
                    floor.Add(f);
                }
            }
            if (floor.Count > 0)
            {
                var fapp = Prm.AppendPropChunks(app.Prm, floor, q => chosen[q], words, doubleSheets: false);
                app = (fapp.Prm, app.Prim, app.Descs, app.List, app.BBox);
                floorPrim = fapp.Prim; floorDescs = fapp.Descs;
            }
        }
        lv.Set(".prm", app.Prm); lv.Set(".mat", mat); lv.Set(".tex", tex);
        var visPts = parts.Where(p => !p.Collision).SelectMany(p => p.Positions()).ToList();
        double[] bb = visPts.Count > 0 ? [visPts.Min(q => q.X), visPts.Min(q => q.Y), visPts.Min(q => q.Z), visPts.Max(q => q.X), visPts.Max(q => q.Y), visPts.Max(q => q.Z)] : app.BBox;
        return (app.Prim, coll, bb, floorPrim, floorDescs);
    }

    /// <summary>asset_library.parts_id: one sha1 over the visible passes, in order.</summary>
    public static string PartsId(List<PrmPart> vis)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        foreach (var p in vis) { sha.AppendData(p.Verts); sha.AppendData(p.Idx); }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant()[..16];
    }
}
