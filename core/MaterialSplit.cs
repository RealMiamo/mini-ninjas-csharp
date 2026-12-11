using System.Buffers.Binary;
using System.Text;

namespace MiniNinjas.Mods;

/// <summary>One description chunk that draws a mesh with a given material.</summary>
public readonly record struct DescRow(int DescId, int DescOff, int VertexChunk, int VertexCount, uint Flags);

/// <summary>
/// Moves a mesh onto its OWN material and texture, so reskinning it cannot touch anything else
/// that shares the original.
/// <para>
/// Why this exists: Hiro's sword shares <c>Weapons/Sword_Ninja_01_WPN_LN</c> with the enemy samurai
/// swords AND their spears. A plain reskin bleeds onto all of them. Same for Suzume's flute (shared
/// with monk NPCs), Futo's hammer (shared with samurai clubs) and Kunoichi's spear.
/// </para>
/// </summary>
public static class MaterialSplit
{
    static readonly byte[] TexMagic = "1TXD1TXD"u8.ToArray();
    const int TrailerSize = 36;
    const int TrailerInstOff = 0x1c;

    /// <summary>⚠ Hiro's sword parts carry chunk flag 2 (attached character props); the samurai
    /// swords sharing the material are flag 1. That flag is what separates them.</summary>
    public const uint HiroChunkFlag = 2;

    public static uint Fourcc(string tag)
    {
        var b = Encoding.Latin1.GetBytes(tag);
        return (uint)(b[3] | (b[2] << 8) | (b[1] << 16) | (b[0] << 24));
    }

    public static string? TagOf(uint v)
    {
        Span<byte> b = [(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v];
        foreach (var c in b) if (c is < 32 or >= 127) return null;
        return Encoding.Latin1.GetString(b);
    }

    public static string CStr(ReadOnlySpan<byte> buf, int off, int limit = 120)
    {
        int end = off;
        while (end < buf.Length && buf[end] != 0 && end - off < limit) end++;
        return Encoding.Latin1.GetString(buf[off..end]);
    }

    static uint U32(ReadOnlySpan<byte> b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b[o..]);
    static void W32(Span<byte> b, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b[o..], v);

    // ── .TEX ────────────────────────────────────────────────────────────────────────────────
    public readonly record struct TexEnt(int Ordinal, int MagicOff, int Start, int Size, uint Txid, string Name);

    public static List<TexEnt> TexEntries(byte[] tex)
    {
        var outp = new List<TexEnt>();
        int pos = 0;
        while (true)
        {
            int i = IndexOf(tex, TexMagic, pos);
            if (i < 0 || i < 4) { if (i < 0) break; pos = i + 8; continue; }
            int size = (int)U32(tex, i - 4);
            uint txid = U32(tex, i + 8);
            outp.Add(new TexEnt(outp.Count, i, i - 4, size, txid, CStr(tex, i + 32)));
            pos = i + 8;
        }
        return outp;
    }

    static int IndexOf(byte[] hay, byte[] needle, int from)
    {
        if (from >= hay.Length) return -1;
        int i = hay.AsSpan(from).IndexOf(needle);
        return i < 0 ? -1 : i + from;
    }

    /// <summary>
    /// Insert a copy of a texture entry with a new TXID and name, just after the last entry.
    /// </summary>
    /// <remarks>
    /// ⚠ Two things here are load-bearing and were each paid for:
    /// the name at magic+32 is a C string and the PIXEL DATA STARTS RIGHT AFTER ITS TERMINATOR, so
    /// the replacement must keep the terminator at exactly the same offset — padded with '_', never
    /// NULs, because an early NUL shifts every mip offset; and the region at header[0] is the
    /// TXID→entry-offset LOOKUP TABLE, without an entry in which the engine resolves the texture to
    /// nothing and the mesh renders BLACK as soon as something forces a re-bind.
    /// </remarks>
    public static (byte[] tex, int insertedAt) TexAppendCopy(byte[] tex, int srcOrdinal, uint newTxid, string newName)
    {
        var ents = TexEntries(tex);
        var src = ents.First(e => e.Ordinal == srcOrdinal);
        var blob = tex[src.Start..(src.Start + src.Size)];

        W32(blob, 4 + 8, newTxid);                       // TXID lives at magic+8, magic is +4 in the blob

        int nameOff = 4 + 32;
        var old = CStr(blob, nameOff);
        var raw = Encoding.Latin1.GetBytes(newName);
        if (raw.Length > old.Length)
            throw new ArgumentException($"texture name \"{newName}\" is longer than the {old.Length}-byte field");
        for (int i = 0; i < old.Length; i++) blob[nameOff + i] = i < raw.Length ? raw[i] : (byte)'_';
        blob[nameOff + old.Length] = 0;

        var h = new uint[4];
        for (int k = 0; k < 4; k++) h[k] = U32(tex, k * 4);
        int insertAt = (int)h[0];
        if (insertAt <= 0 || insertAt > tex.Length) throw new InvalidDataException("unexpected .TEX header layout");

        var outp = new byte[tex.Length + blob.Length];
        tex.AsSpan(0, insertAt).CopyTo(outp);
        blob.CopyTo(outp.AsSpan(insertAt));
        tex.AsSpan(insertAt).CopyTo(outp.AsSpan(insertAt + blob.Length));

        uint delta = (uint)blob.Length;
        for (int k = 0; k < 2; k++) if (h[k] != 0) W32(outp, k * 4, h[k] + delta);
        if (h[3] > 0x1000) W32(outp, 12, h[3] + delta);

        int table = (int)(h[0] + delta);
        int slots = (int)((h[1] - h[0]) / 4);
        if (newTxid >= slots)
            throw new InvalidDataException($"TXID {newTxid} is outside the {slots}-slot .TEX lookup table");
        W32(outp, table + (int)newTxid * 4, (uint)insertAt);
        return (outp, insertAt);
    }

    // ── .MAT ────────────────────────────────────────────────────────────────────────────────
    public static int MatTableOffset(byte[] mat) => (int)U32(mat, 4);

    public sealed record MatInfo(int Trailer, int Inst, int NameBind, int BindRec, int Block, int Count, string? Name);

    /// <summary>
    /// Resolve a material table index.
    /// ⚠ A table entry points at a 36-byte trailer and the INST pointer lives at trailer+0x1c.
    /// Reading INST as "entry−12" happens to work in C01 but is wrong in general: it fails on ~8%
    /// of C01's materials and on the sword material in C03.
    /// </summary>
    public static MatInfo? MatMaterial(byte[] mat, int idx)
    {
        int tbl = MatTableOffset(mat);
        if (tbl + idx * 4 + 4 > mat.Length) return null;
        int off = (int)U32(mat, tbl + idx * 4);
        if (off == 0 || off + TrailerSize > mat.Length) return null;
        int inst = (int)U32(mat, off + TrailerInstOff);
        if (inst == 0 || inst + 12 > mat.Length) return null;
        if (TagOf(U32(mat, inst)) != "INST") return null;
        int nameBind = (int)U32(mat, inst + 4);
        // ⚠ INST points at a list (its name, then its BIND), and that list is where the game looks. The BIND that
        // happens to lie in front of INST is the same one in the game's own files, and need not be in ours.
        int bind = -1;
        for (int k = 0, n = (int)(U32(mat, inst + 8) & 0xffff); k < n && nameBind + k * 12 + 12 <= mat.Length; k++)
            if (TagOf(U32(mat, nameBind + k * 12)) == "BIND") { bind = nameBind + k * 12; break; }
        if (bind < 0) return null;
        uint bv = U32(mat, bind + 4), bx = U32(mat, bind + 8);
        string? name = null;
        if (nameBind + 8 <= mat.Length && TagOf(U32(mat, nameBind)) == "NAME")
            name = CStr(mat, (int)U32(mat, nameBind + 4));
        return new MatInfo(off, inst, nameBind, bind, (int)bv, (int)(bx & 0xffff), name);
    }

    public static uint? MatDiffuseTxid(byte[] mat, int idx)
    {
        var m = MatMaterial(mat, idx);
        if (m is null) return null;
        for (int k = 0; k < m.Count; k++)
        {
            int e = m.Block + k * 12;
            if (e + 12 > mat.Length) break;
            if (TagOf(U32(mat, e)) != "TEXT") continue;
            int v = (int)U32(mat, e + 4);
            if (v + 12 > mat.Length) continue;
            if (CStr(mat, (int)U32(mat, v + 4)) != "mapDiffuse") continue;
            int n = (int)(U32(mat, e + 8) & 0xffff);
            for (int j = 0; j < n; j++)
            {
                int s = v + j * 12;
                if (s + 12 > mat.Length) break;
                if (TagOf(U32(mat, s)) == "TXID") return U32(mat, s + 4);
            }
        }
        return null;
    }

    public static HashSet<uint> MatUsedTxids(byte[] mat)
    {
        var used = new HashSet<uint>();
        int tbl = MatTableOffset(mat);
        for (int idx = 0; idx < 2048; idx++)
        {
            if (tbl + idx * 4 + 4 > mat.Length) break;
            if (U32(mat, tbl + idx * 4) == 0) continue;
            var m = MatMaterial(mat, idx);
            if (m is null) continue;
            for (int k = 0; k < m.Count; k++)
            {
                int e = m.Block + k * 12;
                if (e + 12 > mat.Length) break;
                if (TagOf(U32(mat, e)) != "TEXT") continue;
                int v = (int)U32(mat, e + 4);
                int n = (int)(U32(mat, e + 8) & 0xffff);
                for (int j = 0; j < n; j++)
                {
                    int s = v + j * 12;
                    if (s + 12 > mat.Length) break;
                    if (TagOf(U32(mat, s)) == "TXID") used.Add(U32(mat, s + 4));
                }
            }
        }
        return used;
    }

    /// <summary>Append a clone of a material whose mapDiffuse TXID is <paramref name="newTxid"/>.</summary>
    public static (byte[] mat, int index) MatCloneMaterial(byte[] mat, int srcIdx, int dstIdx,
                                                          uint newTxid, string newName)
    {
        var src = MatMaterial(mat, srcIdx) ?? throw new InvalidDataException($"material {srcIdx} is not resolvable");

        int diffK = -1, diffSub = -1, diffN = 0;
        for (int k = 0; k < src.Count; k++)
        {
            int e = src.Block + k * 12;
            if (TagOf(U32(mat, e)) != "TEXT") continue;
            int v = (int)U32(mat, e + 4);
            if (CStr(mat, (int)U32(mat, v + 4)) != "mapDiffuse") continue;
            diffK = k; diffSub = v; diffN = (int)(U32(mat, e + 8) & 0xffff);
            break;
        }
        if (diffSub < 0) throw new InvalidDataException("source material has no mapDiffuse TEXT block");

        var h = new uint[4];
        for (int k = 0; k < 4; k++) h[k] = U32(mat, k * 4);
        int b = (int)h[0];                         // insert before the tail tables
        var blob = new List<byte>();
        int Cur() => b + blob.Count;

        // 1. cloned mapDiffuse sub-block with the TXID swapped
        int subOff = Cur();
        var sub = mat[diffSub..(diffSub + diffN * 12)];
        for (int j = 0; j < diffN; j++)
            if (TagOf(U32(sub, j * 12)) == "TXID") W32(sub, j * 12 + 4, newTxid);
        blob.AddRange(sub);

        // 2. cloned BIND block, repointing mapDiffuse at our sub-block
        int blockOff = Cur();
        var blk = mat[src.Block..(src.Block + src.Count * 12)];
        W32(blk, diffK * 12 + 4, (uint)subOff);
        blob.AddRange(blk);

        // 3. name string, padded to a word
        int nameOff = Cur();
        blob.AddRange(Encoding.Latin1.GetBytes(newName));
        blob.Add(0);
        while (blob.Count % 4 != 0) blob.Add(0);

        // 4. NAME bind, BIND record, INST record — same shapes as the source
        uint srcNameX = U32(mat, src.NameBind + 8);
        int nameBindOff = Cur();
        AddRec(blob, Fourcc("NAME"), (uint)nameOff, (srcNameX & 0xffff0000) | (uint)(newName.Length + 1));

        uint srcBindX = U32(mat, src.BindRec + 8);
        int bindOff = Cur();
        AddRec(blob, Fourcc("BIND"), (uint)blockOff, srcBindX);

        uint srcInstX = U32(mat, src.Inst + 8);
        int instOff = Cur();
        AddRec(blob, Fourcc("INST"), (uint)nameBindOff, srcInstX);

        // 5. the trailer the table points at, with its INST pointer repointed
        int trailerOff = Cur();
        var trailer = mat[src.Trailer..(src.Trailer + TrailerSize)];
        W32(trailer, TrailerInstOff, (uint)instOff);
        blob.AddRange(trailer);

        var outp = new byte[mat.Length + blob.Count];
        mat.AsSpan(0, b).CopyTo(outp);
        blob.CopyTo(outp, b);
        mat.AsSpan(b).CopyTo(outp.AsSpan(b + blob.Count));

        uint delta = (uint)blob.Count;
        foreach (int k in new[] { 0, 1, 3 }) if (h[k] > 0x1000) W32(outp, k * 4, h[k] + delta);

        int tbl = MatTableOffset(outp);
        W32(outp, tbl + dstIdx * 4, (uint)trailerOff);
        return (outp, dstIdx);

        static void AddRec(List<byte> into, uint a, uint c, uint d)
        {
            Span<byte> r = stackalloc byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(r, a);
            BinaryPrimitives.WriteUInt32LittleEndian(r[4..], c);
            BinaryPrimitives.WriteUInt32LittleEndian(r[8..], d);
            into.AddRange(r.ToArray());
        }
    }

    // ── .prm ────────────────────────────────────────────────────────────────────────────────
    /// <summary>Every 64-byte 0x0008-type description chunk: (id, offset, 16 words).</summary>
    public static List<(int Cid, int Off, uint[] W)> PrmDescChunks(byte[] prm)
    {
        var (toc, num) = ChunkFinder.TocHeader(prm);
        var outp = new List<(int, int, uint[])>();
        for (int cid = 0; cid < num; cid++)
        {
            var (o, s, _, _) = ChunkFinder.Entry(prm, toc, cid);
            if (s != 64 || o + 64 > prm.Length) continue;
            var w = new uint[16];
            for (int k = 0; k < 16; k++) w[k] = U32(prm, (int)o + k * 4);
            if ((w[0] >> 16) == 0x0008) outp.Add((cid, (int)o, w));
        }
        return outp;
    }

    /// <summary>description word10 → mesh record → sidecar → (vertex chunk, vertex count).</summary>
    public static (int vchunk, int vcount)? PrmDescVertexChunk(byte[] prm, uint[] w)
    {
        var (toc, num) = ChunkFinder.TocHeader(prm);
        int mr = (int)w[10];
        if (mr < 0 || mr >= num) return null;
        var (mo, ms, _, _) = ChunkFinder.Entry(prm, toc, mr);
        if (ms != 16) return null;
        int sc = (int)U32(prm, (int)mo);
        if (sc < 0 || sc >= num) return null;
        var (so, ss, _, _) = ChunkFinder.Entry(prm, toc, sc);
        if (ss != 16) return null;
        return ((int)U32(prm, (int)so + 4), (int)U32(prm, (int)so));
    }

    public static void PrmSetMaterial(byte[] prm, int descOff, int newIdx)
    {
        uint w4 = U32(prm, descOff + 16);
        W32(prm, descOff + 16, ((uint)newIdx << 16) | (w4 & 0xffff));
    }

    /// <summary>
    /// The description rows that draw a given vertex chunk, and the material they use.
    /// This is the shape every <c>find_*_parts</c> in the Python shares.
    /// </summary>
    public static (int? material, List<DescRow> rows) PartsForVertexChunk(byte[] prm, int vc)
    {
        var (toc, _) = ChunkFinder.TocHeader(prm);
        var rows = new List<DescRow>();
        int? mat = null;
        foreach (var (cid, off, w) in PrmDescChunks(prm))
        {
            var r = PrmDescVertexChunk(prm, w);
            if (r is null || r.Value.vchunk != vc) continue;
            var (_, _, f, _) = ChunkFinder.Entry(prm, toc, vc);
            rows.Add(new DescRow(cid, off, vc, r.Value.vcount, f));
            mat ??= (int)(w[4] >> 16);
        }
        return (mat, rows);
    }

    /// <summary>
    /// Hiro's sword material and every part of HIS sword on it.
    /// ⚠ Selected by chunk flag 2, which picks exactly Hiro's blade, sheath and second part while
    /// excluding the samurai swords on the same material (flag 1).
    /// </summary>
    public static (int? material, List<DescRow> rows) FindSwordMaterial(byte[] prm)
    {
        var chunks = ChunkFinder.Locate(prm);
        if (chunks.Blade is null) return (null, []);
        int bladeVc = chunks.Blade.Value.Vertex;
        var (toc, _) = ChunkFinder.TocHeader(prm);

        int? matIdx = null;
        foreach (var (cid, off, w) in PrmDescChunks(prm))
        {
            var r = PrmDescVertexChunk(prm, w);
            if (r is null || r.Value.vchunk != bladeVc) continue;
            var (_, _, f, _) = ChunkFinder.Entry(prm, toc, bladeVc);
            if (f == HiroChunkFlag) { matIdx = (int)(w[4] >> 16); break; }
        }
        if (matIdx is null) return (null, []);

        var rows = new List<DescRow>();
        foreach (var (cid, off, w) in PrmDescChunks(prm))
        {
            if ((int)(w[4] >> 16) != matIdx.Value) continue;
            var r = PrmDescVertexChunk(prm, w);
            if (r is null) continue;
            var (_, _, f, _) = ChunkFinder.Entry(prm, toc, r.Value.vchunk);
            if (f == HiroChunkFlag)
                rows.Add(new DescRow(cid, off, r.Value.vchunk, r.Value.vcount, f));
        }
        return (matIdx, rows);
    }

    /// <summary>
    /// Move <paramref name="group"/> onto a fresh clone of <paramref name="srcMaterial"/>, backed
    /// by its own copy of that material's diffuse texture. Chainable — every offset is re-derived
    /// from the current headers, so repeated calls stack safely.
    /// </summary>
    public static (byte[] prm, byte[] mat, byte[] tex, int newMaterial, uint newTxid) SplitGroup(
        byte[] prm, byte[] mat, byte[] tex, int srcMaterial, IReadOnlyList<DescRow> group,
        string texName, string matName)
    {
        var srcTxid = MatDiffuseTxid(mat, srcMaterial)
            ?? throw new InvalidDataException($"material {srcMaterial} has no mapDiffuse TXID");

        var ents = TexEntries(tex);
        var src = ents.FirstOrDefault(e => e.Txid == srcTxid);
        if (src.Name is null && src.Size == 0)
            throw new InvalidDataException($"no .TEX entry carries TXID {srcTxid}");

        uint usedMax = MatUsedTxids(mat).DefaultIfEmpty(0u).Max();
        uint newTxid = Math.Max(ents.Max(e => e.Txid), usedMax) + 1;

        // ⚠ THE MATERIAL TABLE IS DENSE. Slot 0 is empty and 1..N are filled with no holes, and the
        // engine walks it until it hits a zero — so a new material MUST go at last_used + 1.
        // Appending at a fixed index (this once hardcoded 438, taken from C01) leaves a gap in any
        // level with fewer materials: the entry is never reached and the mesh silently DISAPPEARS.
        // That broke the sword in 15 of 22 levels while looking perfect in C01.
        int tbl = MatTableOffset(mat);
        int lastUsed = -1;
        for (int i = 0; i < 2048 && tbl + i * 4 + 4 <= mat.Length; i++)
            if (U32(mat, tbl + i * 4) != 0) lastUsed = i;
        if (lastUsed < 0) throw new InvalidDataException("material table is empty");
        int newIdx = lastUsed + 1;
        if (newIdx >= 2048) throw new InvalidDataException($"material table full ({newIdx} >= 2048)");

        tex = TexAppendCopy(tex, src.Ordinal, newTxid, texName).tex;
        mat = MatCloneMaterial(mat, srcMaterial, newIdx, newTxid, matName).mat;

        var outPrm = (byte[])prm.Clone();
        foreach (var row in group) PrmSetMaterial(outPrm, row.DescOff, newIdx);
        return (outPrm, mat, tex, newIdx, newTxid);
    }

    // ── DXT1 cutout alpha ───────────────────────────────────────────────────────────────────
    static void StripDxt1Block(byte[] tex, int o)
    {
        ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(tex.AsSpan(o));
        ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(tex.AsSpan(o + 2));
        if (c0 > c1) return;
        ushort n0 = c0 > 0 ? c0 : (ushort)1;
        BinaryPrimitives.WriteUInt16LittleEndian(tex.AsSpan(o), n0);
        BinaryPrimitives.WriteUInt16LittleEndian(tex.AsSpan(o + 2), (ushort)(n0 - 1));
        W32(tex, o + 4, 0);                      // every pixel -> index 0
    }

    /// <summary>
    /// Neutralise DXT1 1-bit-alpha blocks in the named entry, so a custom model's UVs cannot land
    /// on legacy cutout regions and render see-through.
    /// </summary>
    /// <remarks>
    /// ⚠ MIP0 ONLY, DELIBERATELY. An earlier version walked the whole mip chain and was proven, by
    /// live crash isolation, to cause a deterministic access violation at level load — the same
    /// signature twice, isolated to writes at mip >= 1, while a mip0-only bake of the identical
    /// edit loaded cleanly. Why mip >= 1 crashes was never established, so this stays mip0-only:
    /// what was proven safe live, not what looks correct on paper.
    /// </remarks>
    public static byte[] ForceOpaqueDxt1(byte[] tex, string name)
    {
        var outp = (byte[])tex.Clone();
        int pos = 0;
        while (true)
        {
            int i = IndexOf(outp, TexMagic, pos);
            if (i < 0) return outp;
            pos = i + 8;
            if (i < 4) continue;
            uint wh = U32(outp, i + 12), m = U32(outp, i + 16);
            int w = (int)(wh & 0xffff), h = (int)(wh >> 16);
            int nul = Array.IndexOf(outp, (byte)0, i + 32);
            if (nul < 0) continue;
            // ⚠ the copy's name is padded with trailing '_' to the source field width, so this
            // matches by PREFIX, never equality
            if (!CStr(outp, i + 32).StartsWith(name, StringComparison.Ordinal)) continue;

            int ps = nul + 1;
            int esz = (int)U32(outp, i - 4);
            int avail = esz - (ps - (i - 4)) - 4;
            int levels = (int)Math.Max(1, m);
            int chain = 0, ww = w, hh = h;
            for (int k = 0; k < levels; k++)
            {
                chain += Math.Max(1, (ww + 3) / 4) * Math.Max(1, (hh + 3) / 4) * 8;
                ww = Math.Max(1, ww / 2); hh = Math.Max(1, hh / 2);
            }
            // not actually DXT1 (likely DXT5): refuse rather than corrupt it
            if (Math.Abs(avail - chain) > 64) return outp;

            int pxOff = ps + 4;
            int bx = Math.Max(1, (w + 3) / 4), byN = Math.Max(1, (h + 3) / 4);
            for (int by = 0; by < byN; by++)
                for (int bxi = 0; bxi < bx; bxi++)
                {
                    int o = pxOff + (by * bx + bxi) * 8;
                    if (o + 8 <= outp.Length) StripDxt1Block(outp, o);
                }
            return outp;
        }
    }
}
