namespace MiniNinjas.Studio.IO;

/// <summary>
/// Props whose collision the game would never test get it carried by the ground band under them.
/// </summary>
/// <remarks>
/// The game finds what you can bump into through the STATIC collision trees in the .oct. Each entry
/// there is {geom ref, box}, and the ref is a runtime number the loader makes, so a build can't add
/// entries. It can only move the template's own entries onto the props that take over their hosts.
/// The template has far fewer of those than a forest needs: in EPIC2 about 50 of 70 trees got a host
/// with no entry, and the player walked through them while the log said "solid" (the author 2026-12-02).
///
/// Every terrain band, though, owns an entry whose box covers its whole strip of ground. A band's
/// collision record can list strips from several meshes, so each such prop's collision triangles are
/// copied, in band space, into a collision-only mesh (the "_Glacier/Collision" material the game never
/// draws) on the band under it. The band's record is rebuilt over the ground and those meshes, and the
/// band's static box is grown to cover their height.
/// </remarks>
static class SharedGround
{
    /// <summary>A terrain band: host prim, ground mesh desc, its static-tree entry, its world box, and the point its vertices are relative to.</summary>
    public sealed record Band(int Prim, int GroundDesc, (int G, int T, int K) Entry, double[] Box, double[] Pos);

    /// <summary>A placed prop left without a static entry: its collision passes (prop space), world matrix (world = M·v, row-major) and position.</summary>
    public sealed record Orphan(string Name, List<PrmPart> Parts, double[] World, double[] Pos);

    const int MaxTrisPerMesh = 20000;          // 3 indices each stays under 16 bits; one vertex per corner
    const double NearBand = 2000.0;            // a prop just off the terrain's edge still rides the nearest band

    public static List<string> Apply(LevelFile lv)
    {
        var steps = new List<string>();
        if (lv.Orphans.Count == 0) return steps;
        if (lv.Bands.Count == 0)
        {
            steps.Add($"⚠ {lv.Orphans.Count} prop(s) walk-through: no collision slot of their own and no built ground to carry them ({string.Join(", ", lv.Orphans.Select(o => o.Name).Distinct())})");
            return steps;
        }

        // every prop's collision triangles in world space, handed to the band under its middle
        var byBand = new Dictionary<Band, List<(Orphan O, List<double[]> Tris)>>();
        var lost = new List<string>();
        foreach (var o in lv.Orphans)
        {
            var tris = WorldTriangles(o);
            if (tris.Count == 0) { lost.Add(o.Name); continue; }
            double cx = tris.Average(t => (t[0] + t[3] + t[6]) / 3), cz = tris.Average(t => (t[2] + t[5] + t[8]) / 3);
            Band? best = null; double bestD = double.MaxValue;
            foreach (var b in lv.Bands)
            {
                double dx = Math.Max(0, Math.Max(b.Box[0] - cx, cx - b.Box[3])), dz = Math.Max(0, Math.Max(b.Box[2] - cz, cz - b.Box[5]));
                double d = Math.Sqrt(dx * dx + dz * dz);
                if (d < bestD) { bestD = d; best = b; }
            }
            if (best is null || bestD > NearBand) { lost.Add(o.Name); continue; }
            if (!byBand.TryGetValue(best, out var l)) byBand[best] = l = [];
            l.Add((o, tris));
        }

        int carried = 0, triTotal = 0;
        foreach (var (band, list) in byBand)
        {
            try
            {
                triTotal += Carry(lv, band, list);
                carried += list.Count;
            }
            catch (Exception e)
            {
                steps.Add($"⚠ ground band {band.Prim} could not carry {list.Count} prop(s): {e.Message}");
                lost.AddRange(list.Select(x => x.O.Name));
            }
        }
        if (carried > 0) steps.Add($"{carried} prop{(carried == 1 ? "" : "s")} made solid through the ground bands ({triTotal:N0} collision triangles) — the level had no collision slot of their own left");
        if (lost.Count > 0) steps.Add($"⚠ {lost.Count} prop(s) still walk-through (not over the terrain): {string.Join(", ", lost.Distinct())}");
        return steps;
    }

    /// <summary>A prop's collision triangles in world space, 9 doubles each.</summary>
    static List<double[]> WorldTriangles(Orphan o)
    {
        var m = o.World; var outl = new List<double[]>();
        foreach (var p in o.Parts)
        {
            if (p.Idx.Length < 4 || p.Stride < 12) continue;
            int count = LE32.H(p.Idx, 2);
            for (int t = 0; t + 2 < count && 4 + (t + 2) * 2 + 2 <= p.Idx.Length; t += 3)
            {
                var tri = new double[9]; bool ok = true;
                for (int k = 0; k < 3; k++)
                {
                    int j = LE32.H(p.Idx, 4 + (t + k) * 2);
                    if (j >= p.VCount) { ok = false; break; }
                    double x = LE32.F(p.Verts, j * p.Stride), y = LE32.F(p.Verts, j * p.Stride + 4), z = LE32.F(p.Verts, j * p.Stride + 8);
                    tri[k * 3] = m[0] * x + m[1] * y + m[2] * z + o.Pos[0];
                    tri[k * 3 + 1] = m[3] * x + m[4] * y + m[5] * z + o.Pos[1];
                    tri[k * 3 + 2] = m[6] * x + m[7] * y + m[8] * z + o.Pos[2];
                }
                if (ok) outl.Add(tri);
            }
        }
        return outl;
    }

    /// <summary>The props' triangles as collision meshes on the band; its record and static box rebuilt. Returns the triangle count.</summary>
    static int Carry(LevelFile lv, Band band, List<(Orphan O, List<double[]> Tris)> list)
    {
        // ⚠ the copied mesh must be a HIDDEN collision pass. A prop's hitbox used to be only its
        // _Glacier/Collision passes, so the first one's desc words were safe to copy; since the real
        // hitboxes (2026-12-04) it can be a VISIBLE pass -- a snowy pine's branches block characters --
        // and its words + material made the game DRAW these position-only copies: black branches
        // laid over every tree (the author 2026-12-04: "the all pinetree snowy super big is some black
        // texture on it now"). Hidden = the desc words and material of a real collision pass.
        var like = list[0].O.Parts[0];                       // the vertex layout
        int stride = like.Stride;
        var words = (uint[])like.Words.Clone();
        int material = like.Material;
        if (CollisionLook(lv.Get(".prm"), lv.Get(".mat")) is { } look)
        {
            words[3] = look.W3; words[5] = look.W5; words[7] = look.W7; material = look.Mat;
        }
        else { words[3] = 0x00030000; words[5] = 0x70; words[7] = 0x00800000; }
        var all = list.SelectMany(x => x.Tris).ToList();
        var parts = new List<PrmPart>();
        double[] wlo = [band.Box[0], band.Box[1], band.Box[2]], whi = [band.Box[3], band.Box[4], band.Box[5]];
        for (int s = 0; s < all.Count; s += MaxTrisPerMesh)
        {
            var chunk = all.GetRange(s, Math.Min(MaxTrisPerMesh, all.Count - s));
            int vc = chunk.Count * 3;
            var verts = new byte[vc * stride];
            var idx = new byte[4 + vc * 2];
            LE32.PutH(idx, 0, LE32.H(like.Idx, 0)); LE32.PutH(idx, 2, (ushort)vc);
            for (int i = 0; i < chunk.Count; i++)
                for (int k = 0; k < 3; k++)
                {
                    int v = i * 3 + k;
                    for (int a = 0; a < 3; a++)
                    {
                        double wv = chunk[i][k * 3 + a];
                        wlo[a] = Math.Min(wlo[a], wv); whi[a] = Math.Max(whi[a], wv);
                        LE32.PutF(verts, v * stride + a * 4, (float)(wv - band.Pos[a]));
                    }
                    LE32.PutH(idx, 4 + v * 2, (ushort)v);
                }
            parts.Add(new PrmPart
            {
                Verts = verts, Idx = idx, VCount = vc, Stride = stride, Words = (uint[])words.Clone(),
                Sidecar = [(uint)vc, 0, (uint)vc, 0], Material = material, Name = Prm.CollisionMaterial, Collision = true,
                MatTwoSided = true,                                    // never doubled: it is not drawn
            });
        }

        var prm = lv.Get(".prm");
        var app = Prm.AppendPropChunks(prm, parts, q => q.Material);
        prm = app.Prm;

        // the band's draw list: what it had, then the new collision meshes
        var (toc, num) = Prm.Toc(prm);
        int po = Prm.Chunk(prm, toc, band.Prim, 64) ?? throw new InvalidOperationException("the band's prim header is gone");
        var w = LE32.Words(prm, po, 16);
        int lo = (int)LE32.U(prm, toc + (int)w[6] * 16), lsz = (int)LE32.U(prm, toc + (int)w[6] * 16 + 4);
        var descs = Enumerable.Range(0, Math.Min(lsz / 4, (int)w[5])).Select(k => LE32.U(prm, lo + k * 4)).ToList();
        descs.AddRange(app.Descs.Select(d => (uint)d));
        int slots = Math.Max(4, descs.Count); if (slots % 4 != 0) slots += 4 - slots % 4;
        var listData = new byte[slots * 4];
        for (int i = 0; i < descs.Count; i++) LE32.PutU(listData, i * 4, descs[i]);
        (prm, int listId) = AppendChunk(prm, listData);
        (toc, _) = Prm.Toc(prm);
        po = Prm.Chunk(prm, toc, band.Prim, 64)!.Value;
        LE32.PutU(prm, po + 5 * 4, (uint)descs.Count);
        LE32.PutU(prm, po + 6 * 4, (uint)listId);
        for (int a = 0; a < 3; a++)
        {
            LE32.PutF(prm, po + (8 + a) * 4, (float)Math.Min(LE32.F(prm, po + (8 + a) * 4), wlo[a] - band.Pos[a]));
            LE32.PutF(prm, po + (11 + a) * 4, (float)Math.Max(LE32.F(prm, po + (11 + a) * 4), whi[a] - band.Pos[a]));
        }

        // its collision record over the ground AND the props, and its static box over all of it
        var oct = Coll.OwnRecord(prm, lv.Get(".oct"), band.Prim, [band.GroundDesc, .. app.Descs]);
        Oct.SetEntryBox(oct, prm, band.Entry, [wlo[0], wlo[1], wlo[2], whi[0], whi[1], whi[2]]);
        lv.Set(".prm", prm);
        lv.Set(".oct", oct);
        return all.Count;
    }

    /// <summary>
    /// How this level marks a collision-only pass: desc words 3 (variant/LOD), 5 (what it blocks: 0x70
    /// characters) and 7 (0x00800000 = not drawn) and the material of one of its own _Glacier/Collision
    /// passes (C12's pine: 00030000 / 70 / 00800000, where its drawn passes carry 0x880 in word 7).
    /// </summary>
    static (uint W3, uint W5, uint W7, int Mat)? CollisionLook(byte[] prm, byte[] mat)
    {
        if (PlaceAsset.MaterialByName(mat, Prm.CollisionMaterial) is not { } cm) return null;
        var (toc, num) = Prm.Toc(prm);
        for (int cid = 0; cid < num; cid++)
        {
            if (Prm.Chunk(prm, toc, cid, 64) is not { } o) continue;
            var w = LE32.Words(prm, o, 16);
            if ((w[0] >> 16) != Prm.DescMagicHi || (int)(w[4] >> 16) != cm) continue;
            if ((w[7] & 0x00800000) == 0 || (w[5] & Coll.BlockBits) == 0) continue;
            return (w[3], w[5], w[7], cm);
        }
        return (0x00030000, 0x70, 0x00800000, cm);
    }

    /// <summary>One chunk appended, with a new TOC (as AppendPropChunks does).</summary>
    static (byte[] Prm, int Id) AppendChunk(byte[] prm, byte[] data)
    {
        var (toc, num) = Prm.Toc(prm);
        var outb = new List<byte>(prm.Length + data.Length + num * 16 + 64);
        outb.AddRange(prm);
        while (outb.Count % 16 != 0) outb.Add(0);
        int at = outb.Count;
        outb.AddRange(data);
        while (outb.Count % 16 != 0) outb.Add(0);
        int newToc = outb.Count;
        outb.AddRange(prm.AsSpan(toc, num * 16).ToArray());
        var e = new byte[16];
        LE32.PutU(e, 0, (uint)at); LE32.PutU(e, 4, (uint)data.Length); LE32.PutU(e, 8, 1);
        outb.AddRange(e);
        var res = outb.ToArray();
        LE32.PutU(res, 0, (uint)newToc); LE32.PutU(res, 4, (uint)(num + 1)); LE32.PutU(res, 8, (uint)newToc);
        return (res, num);
    }
}
