using System.Text;
using System.Text.Json.Nodes;
using MiniNinjas.Mods;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// Grass on the terrain, ported from the Python scatter.py: the game's OWN scatter system pointed
/// at our ground. A ZScatterObj entity (GMS type 0x2000CE) draws a prim whose 256-byte description
/// (word0 0x00090109) names a SURFACE -- a small triangle mesh -- and the engine grows the blades on
/// it at load. So a patch is: the painted cells as a surface (one quad a cell, on the terrain's own
/// triangles), a description cloned from one the level ships with the surface and bounds swapped,
/// and a scatter entity of the TERRAIN'S GROUP taken over to draw it (its prim rewritten IN PLACE --
/// an appended scatter prim crashed the loader). A grass the template does not ship is imported.
/// </summary>
static class GrassPass
{
    const uint ScatterType = 0x2000CE, DescMagic = 0x00090109;
    const int DescSize = 256, OffFaces = 0xE8, OffVerts = 0xEC;
    /// <summary>
    /// How many blades the engine grows on each triangle of a face of variant v: the first two words
    /// of entry v (16 bytes each) of the description's placement table (+0xD4). ninja.exe 0x4a2820
    /// counts them as it grows and ASSERTS (int3 at 0x4a2aed) that the total equals desc +0xE4.
    /// ⚠ The tables differ per grass: Basic White's is (23,22),(24,21)... but Ricefield's is (8,16)
    /// in every slot -- the Python scatter.py used the Basic White numbers for every grass, so a
    /// Ricefield patch stored 765 blades where the engine grew 408 and the game died loading it
    /// (the author 2026-12-01: "check why the game crashed when i tried too load in the custom level").
    /// </summary>
    static (int A, int B)[] BladeTable(byte[] prm, byte[] desc)
    {
        var t = Chunk(prm, (int)LE32.U(desc, 0xD4));
        if (t.Length < 128) throw new InvalidOperationException("the grass's placement table could not be read");
        return [.. Enumerable.Range(0, 8).Select(v => ((int)LE32.U(t, v * 16), (int)LE32.U(t, v * 16 + 4)))];
    }

    static byte[] Chunk(byte[] prm, int i)
    {
        var (toc, num) = Prm.Toc(prm);
        if (i < 0 || i >= num) return [];
        int off = (int)LE32.U(prm, toc + i * 16), sz = (int)LE32.U(prm, toc + i * 16 + 4);
        return off + sz <= prm.Length ? prm.AsSpan(off, sz).ToArray() : [];
    }

    static int? DescOfPrim(byte[] prm, int prim)
    {
        var p = Chunk(prm, prim);
        if (p.Length != 64 || LE32.U(p, 0) != Prm.PrimMagic) return null;
        var dl = Chunk(prm, (int)LE32.U(p, 24));
        for (int k = 0; k + 4 <= dl.Length; k += 4)
        {
            int did = (int)LE32.U(dl, k);
            var d = Chunk(prm, did);
            if (d.Length == DescSize && LE32.U(d, 0) == DescMagic) return did;
        }
        return null;
    }

    static int? TemplatePrimOf(byte[] prm, int descId)
    {
        var (_, num) = Prm.Toc(prm);
        for (int i = 0; i < num; i++)
        {
            var p = Chunk(prm, i);
            if (p.Length != 64 || LE32.U(p, 0) != Prm.PrimMagic) continue;
            var dl = Chunk(prm, (int)LE32.U(p, 24));
            for (int k = 0; k + 4 <= dl.Length; k += 4) if (LE32.U(dl, k) == (uint)descId) return i;
        }
        return null;
    }

    static Dictionary<int, (string Name, uint Type, bool On)> Entities(LevelFile lv, byte[] gms)
    {
        var buf = lv.Get(".buf");
        int table = LE32.I(gms, 0), count = LE32.I(gms, table);
        var d = new Dictionary<int, (string, uint, bool)>();
        for (int i = 0; i < count; i++)
        {
            int addr = 4 * (LE32.I(gms, table + 4 + i * 8) & 0xFFFFFF);
            if (addr + 0x60 > gms.Length) continue;
            int no = LE32.I(gms, addr);
            string name = "?";
            if (no >= 0 && no < buf.Length) { int e = Array.IndexOf(buf, (byte)0, no); if (e >= 0) name = Encoding.Latin1.GetString(buf, no, e - no); }
            d[i] = (name, LE32.U(gms, addr + 5 * 4), (LE32.U(gms, addr + 7 * 4) & SceneGraph.Deactivated) == 0);
        }
        return d;
    }

    sealed record Scatter(int I, string Name, bool On, int? Prim, int? Desc, string? Material, int Group);

    /// <summary>scatter_entities: every scatter entity, its prim and (for grass) its description and material.</summary>
    static List<Scatter> ScatterEntities(LevelFile lv, byte[] gms, byte[] prm, byte[] mat)
    {
        var ins = lv.ParsedPrp().Ins;
        var objs = SceneGraph.Walk(ins);
        var by = objs.ToDictionary(o => o.Index);
        var outl = new List<Scatter>();
        foreach (var (i, (name, type, on)) in Entities(lv, gms).OrderBy(e => e.Key))
        {
            if (type != ScatterType || !by.TryGetValue(i + 1, out var rec)) continue;
            int pe = SceneGraph.PropsEnd(ins, rec);
            int? prim = null;
            for (int j = rec.First; j < pe; j++) if (ins[j].Op == PrpOp.Int32) { prim = (int)ins[j].Num; break; }
            int? did = prim is { } pr ? DescOfPrim(prm, pr) : null;
            string? m = did is { } dd ? Mat.Name(mat, (int)(LE32.U(Chunk(prm, dd), 0x10) >> 16)) : null;
            outl.Add(new Scatter(i, name, on, prim, did, m, rec.Parent));
        }
        return outl;
    }

    public sealed record Kind(string Name, string Material, int? Desc, bool Local, string? Level, int Txid);

    /// <summary>grass_kinds: this level's own grasses (by count) first, then every other one in the game.</summary>
    static List<Kind> Kinds(List<Scatter> ents, string? catalogueJson)
    {
        var local = ents.Where(s => s.Desc is not null && !string.IsNullOrEmpty(s.Material) && s.Material!.Split('/')[^1].Contains("Scatter"))
            .GroupBy(s => s.Material!.Split('/')[^1])
            .Select(g => (Count: g.Count(), K: new Kind(g.Key, g.First().Material!, g.First().Desc, true, null, 0)))
            .OrderBy(x => -x.Count).ThenBy(x => x.K.Name, StringComparer.Ordinal).Select(x => x.K).ToList();
        var have = local.Select(k => k.Name).ToHashSet();
        var outl = new List<Kind>(local);
        try
        {
            if (catalogueJson is not null && File.Exists(catalogueJson) && JsonNode.Parse(File.ReadAllText(catalogueJson)) is JsonObject c)
                foreach (var k in (c["kinds"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var nm = k["name"]?.ToString() ?? "";
                    if (nm.Length == 0 || have.Contains(nm)) continue;
                    outl.Add(new Kind(nm, k["material"]?.ToString() ?? nm, null, false, k["level"]?.ToString(), (int)PyStudio.N(k["txid"])));
                }
        }
        catch { }
        return outl;
    }

    /// <summary>surface_from_cells: one quad a painted cell, on the terrain's own corners (terrain-local space).</summary>
    static (List<(double X, double Y, double Z)> Verts, List<int[]> Faces) Surface(IEnumerable<int> cellIds, double[] heights, int n, double w, double d)
    {
        int side = n + 1;
        double sx = w / n, sz = d / n;
        var index = new Dictionary<int, int>();
        var verts = new List<(double, double, double)>();
        int Vid(int ix, int iz)
        {
            int k = iz * side + ix;
            if (!index.TryGetValue(k, out var v))
            {
                v = index[k] = verts.Count;
                verts.Add((-w / 2.0 + ix * sx, heights[k], -d / 2.0 + iz * sz));
            }
            return v;
        }
        var faces = new List<int[]>();
        foreach (var c in cellIds.Distinct().OrderBy(x => x))
        {
            int ix = c % n, iz = c / n;
            if (ix < 0 || ix >= n || iz < 0 || iz >= n) continue;
            faces.Add([Vid(ix, iz), Vid(ix + 1, iz), Vid(ix, iz + 1), Vid(ix + 1, iz + 1)]);
        }
        return (verts, faces);
    }

    static (byte[] Bytes, int Blades) FaceRecords(List<int[]> faces, int seed, (int A, int B)[] Blades)
    {
        var rnd = new PyRandom(seed);
        var o = new List<byte>();
        int total = 0;
        foreach (var f in faces)
        {
            int v = rnd.RandRange(8);
            if (f.Length == 4)
            {
                o.AddRange([(byte)v, 1, 8, 8]);
                foreach (var x in f) { o.Add((byte)x); o.Add((byte)(x >> 8)); }
                total += Blades[v].A + Blades[v].B;
            }
            else
            {
                o.AddRange([(byte)v, 0, 8, 0]);
                foreach (var x in new[] { f[0], f[1], f[1], f[2] }) { o.Add((byte)x); o.Add((byte)(x >> 8)); }
                total += Blades[v].A;
            }
        }
        while (o.Count % 16 != 0) o.Add(0);
        return ([.. o], total);
    }

    /// <summary>append_scatter_prim: surface + description + colours + draw list appended, the host's prim rewritten in place.</summary>
    static (byte[] Prm, int Prim) AppendScatterPrim(byte[] prm, int templateDesc, List<(double X, double Y, double Z)> verts, List<int[]> faces, int seed, int? intoPrim, int? material)
    {
        var (toc, num) = Prm.Toc(prm);
        var tmpl = Chunk(prm, templateDesc);
        if (tmpl.Length != DescSize) throw new InvalidOperationException($"scatter template {templateDesc} is not a scatter description");
        if (verts.Count > 65535) throw new InvalidOperationException("a grass patch is limited to 65535 surface vertices");
        var vb = new List<byte>();
        foreach (var (x, y, z) in verts) { vb.AddRange(BitConverter.GetBytes((float)x)); vb.AddRange(BitConverter.GetBytes((float)y)); vb.AddRange(BitConverter.GetBytes((float)z)); }
        while (vb.Count % 16 != 0) vb.Add(0);
        var (fb, blades) = FaceRecords(faces, seed, BladeTable(prm, tmpl));
        double[] lo = [verts.Min(v => v.X), verts.Min(v => v.Y), verts.Min(v => v.Z)], hi = [verts.Max(v => v.X), verts.Max(v => v.Y), verts.Max(v => v.Z)];
        var rnd = new PyRandom(seed * 7919 + 1);
        var colours = new List<byte>();
        foreach (var _ in verts) colours.AddRange([0x10, 0x33, 0x33, 0xFF]);
        for (int k = 0; k < 364; k++) colours.Add((byte)rnd.RandRange(7));
        while (colours.Count % 16 != 0) colours.Add(0);

        var outb = new List<byte>(prm.Length + vb.Count + fb.Length + 2048);
        outb.AddRange(prm);
        var entries = new List<(int Off, int Size)>();
        int Add(byte[] data)
        {
            while (outb.Count % 16 != 0) outb.Add(0);
            entries.Add((outb.Count, data.Length));
            outb.AddRange(data);
            return num + entries.Count - 1;
        }
        int facesId = Add(fb), vertsId = Add([.. vb]);
        var desc = (byte[])tmpl.Clone();
        if (material is { } m) LE32.PutU(desc, 0x10, (LE32.U(desc, 0x10) & 0xFFFF) | ((uint)m << 16));
        for (int k = 0; k < 3; k++) { LE32.PutF(desc, 0x28 + k * 4, (float)((lo[k] + hi[k]) / 2.0)); LE32.PutF(desc, 0x34 + k * 4, (float)((hi[k] - lo[k]) / 2.0)); }
        LE32.PutU(desc, OffFaces, (uint)facesId);
        LE32.PutU(desc, OffVerts, (uint)vertsId);
        LE32.PutU(desc, 0x74, (uint)faces.Count); LE32.PutU(desc, 0x78, (uint)verts.Count);
        LE32.PutU(desc, 0xE4, (uint)blades);
        int descId = Add(desc);
        int colourId = Add([.. colours]);
        var list = new byte[16]; LE32.PutU(list, 0, (uint)descId);
        int listId = Add(list);
        var src = Chunk(prm, intoPrim ?? TemplatePrimOf(prm, templateDesc) ?? -1);
        byte[] prim;
        if (src.Length == 64) prim = (byte[])src.Clone();
        else { prim = new byte[64]; LE32.PutU(prim, 12, 2); LE32.PutU(prim, 16, 7); }
        LE32.PutU(prim, 0, Prm.PrimMagic);
        LE32.PutU(prim, 5 * 4, 1); LE32.PutU(prim, 6 * 4, (uint)listId); LE32.PutU(prim, 7 * 4, 0); LE32.PutU(prim, 15 * 4, (uint)colourId);
        for (int k = 0; k < 3; k++) { LE32.PutF(prim, (8 + k) * 4, (float)lo[k]); LE32.PutF(prim, (11 + k) * 4, (float)hi[k]); }
        int primId;
        var arr = outb;
        if (intoPrim is { } ip && src.Length == 64)
        {
            int po = (int)LE32.U(prm, toc + ip * 16);
            for (int k = 0; k < 64; k++) arr[po + k] = prim[k];
            primId = ip;
        }
        else primId = Add(prim);
        while (arr.Count % 16 != 0) arr.Add(0);
        int newToc = arr.Count;
        arr.AddRange(prm.AsSpan(toc, num * 16).ToArray());
        foreach (var (o2, sz2) in entries) { var e = new byte[16]; LE32.PutU(e, 0, (uint)o2); LE32.PutU(e, 4, (uint)sz2); LE32.PutU(e, 8, 1); arr.AddRange(e); }
        var result = arr.ToArray();
        LE32.PutU(result, 0, (uint)newToc); LE32.PutU(result, 4, (uint)(num + entries.Count)); LE32.PutU(result, 8, (uint)newToc);
        return (result, primId);
    }

    /// <summary>
    /// install_grass: patches = [{kind, cells, seed}] over the built terrain. Each takes over a scatter
    /// entity of the terrain's group. Returns the build log lines.
    /// </summary>
    public static List<string> Install(LevelFile lv, JsonArray patches, int terrainPrim, double[] pos, double w, double d, double[] heights, int cells,
                                       Dictionary<string, PlaceAsset.Source> shipped, string? catalogueJson, int? terrainGroup = null)
    {
        var steps = new List<string>();
        if (patches.Count == 0) return steps;
        var prm = lv.Get(".prm"); var mat = lv.Get(".mat"); var tex = lv.Get(".tex");
        var mat0 = mat; var tex0 = tex;
        var (gms, slack) = SceneGraph.GmsDecompress(lv.Get(".gms"));
        var ents = ScatterEntities(lv, gms, prm, mat);
        var kinds = Kinds(ents, catalogueJson);
        int? template = kinds.FirstOrDefault(k => k.Local)?.Desc;
        var ins = lv.ParsedPrp().Ins;
        var objs = SceneGraph.Walk(ins);
        var blocks = Bounds.Blocks(ins);
        var primIdxOf = new Dictionary<int, (int PrimIdx, int[] Pos)>();
        foreach (var (p, i, _) in blocks)
            if (SceneGraph.OwnerObject(objs, i) is { } rec) primIdxOf[rec.Index - 1] = (i, p);
        int? ti = blocks.Where(b => b.Prim == terrainPrim).Select(b => (int?)b.PrimIdx).FirstOrDefault();
        // ⚠ the group of the template's OWN terrain entity, not of whatever entity now carries the
        // first band: a group is culled as a unit, and a grass handed to a scatter of a far-off group
        // never shows (the author 2026-12-03: "i cant see the grass on epic2" -- the bands moved onto hosts
        // all over the template, and the grass followed band 1's group)
        int? group = terrainGroup ?? (ti is { } tii && SceneGraph.OwnerObject(objs, tii) is { } trec ? trec.Parent : null);
        var hosts = ents.Where(s => s.Group == group && primIdxOf.ContainsKey(s.I)).OrderBy(s => s.On).ThenBy(s => s.I).ToList();
        int used = 0, grown = 0;
        for (int n = 0; n < patches.Count; n++)
        {
            if (patches[n] is not JsonObject patch) continue;
            var cellIds = (patch["cells"] as JsonArray ?? []).Select(c => (int)PyStudio.N(c)).ToList();
            string want = patch["kind"]?.ToString() ?? "";
            var kind = kinds.FirstOrDefault(k => k.Name == want) ?? kinds.FirstOrDefault();
            if (kind is null || template is null) { steps.Add("⚠ grass: this level has no grass to copy"); continue; }
            int? material = null;
            int descTemplate = kind.Desc ?? template.Value;
            if (!kind.Local)
            {
                try { material = ImportKind(prm, ref mat, ref tex, kind, template.Value, shipped); }
                catch (Exception e) { steps.Add($"⚠ grass {kind.Name}: could not import — {e.Message}"); continue; }
                // ⚠ ITS OWN SETTINGS, not the template grass's (the author 2026-12-03: local grass shows, imported
                // does not): a kind's description carries its blade type (+0x44), sizes, colour, draw
                // distances and its own placement table (+0xD4); a bush texture drawn with a grass blade's
                // settings came out invisible. The kind's description is copied from its level, its
                // placement table with it, and the patch is built from that.
                try { (prm, descTemplate) = ImportDesc(prm, kind, shipped); }
                catch (Exception e) { steps.Add($"⚠ grass {kind.Name}: its own settings could not be read ({e.Message}) — built with this level's grass settings"); }
            }
            var (verts, faces) = Surface(cellIds, heights, cells, w, d);
            if (faces.Count == 0) continue;
            if (used >= hosts.Count) { steps.Add($"⚠ grass {kind.Name}: no free scatter entity left in the terrain's group ({hosts.Count} in all)"); continue; }
            var host = hosts[used++];
            int seed = patch["seed"] is { } sd && PyStudio.N(sd) != 0 ? (int)PyStudio.N(sd) : n + 1;
            int prim;
            (prm, prim) = AppendScatterPrim(prm, descTemplate, verts, faces, seed, host.Prim, material);
            var (pidx, posIdx) = primIdxOf[host.I];
            ins[pidx].Num = prim;
            for (int k = 0; k < 3; k++) ins[posIdx[k]].Num = (float)pos[k];
            var mats = Bounds.Matrices(ins);
            var row = mats.FirstOrDefault(m => m.PrimIdx == pidx).Row;
            if (row is not null)
            {
                var anc = Bounds.AncestorMatrix(ins, objs, mats, pidx);
                for (int k = 0; k < 9; k++) ins[row[k]].Num = (float)anc[k];
            }
            SceneGraph.SetActive(gms, host.I, true);
            SceneGraph.WriteField(gms, host.I, SceneGraph.PrimitiveOff, (uint)prim);
            lv.ReservedPrims.Add(prim);                     // no prop may take this entity over later
            grown++;
            steps.Add($"grass: {Pretty(kind.Name)} on {faces.Count} cell{(faces.Count == 1 ? "" : "s")}{(kind.Local ? "" : " (imported)")}");
        }
        lv.Set(".prm", prm);
        lv.Set(".gms", SceneGraph.GmsCompress(gms, slack));
        if (!ReferenceEquals(mat, mat0)) lv.Set(".mat", mat);
        if (!ReferenceEquals(tex, tex0)) lv.Set(".tex", tex);
        return steps;
    }

    /// <summary>
    /// A kind's own scatter description and placement table copied in from the level that ships it.
    /// Returns the new prm and the description's id (a template for AppendScatterPrim, which replaces
    /// its geometry, bounds, counts and material).
    /// </summary>
    static (byte[] Prm, int Desc) ImportDesc(byte[] prm, Kind kind, Dictionary<string, PlaceAsset.Source> shipped)
    {
        if (kind.Level is null || !shipped.TryGetValue(kind.Level, out var src)) throw new InvalidOperationException("its level is not installed");
        var (stoc, snum) = Prm.Toc(src.Prm);
        byte[]? desc = null;
        for (int i = 0; i < snum && desc is null; i++)
        {
            var c = Chunk(src.Prm, i);
            if (c.Length != DescSize || LE32.U(c, 0) != DescMagic) continue;
            var name = Mat.Name(src.Mat, (int)(LE32.U(c, 0x10) >> 16));
            if (name == kind.Material || name.Split('/')[^1] == kind.Name) desc = c;
        }
        if (desc is null) throw new InvalidOperationException("no description of it in " + kind.Level);
        var table = Chunk(src.Prm, (int)LE32.U(desc, 0xD4));
        if (table.Length < 128) throw new InvalidOperationException("its placement table is missing");
        var d = (byte[])desc.Clone();
        var (np, ids) = AppendChunks(prm, [table, d]);
        LE32.PutU(np, (int)LE32.U(np, (int)LE32.U(np, 0) + ids[1] * 16) + 0xD4, (uint)ids[0]);   // the copy points at its table
        return (np, ids[1]);
    }

    /// <summary>Chunks appended, with a new TOC (as AppendPropChunks does). Returns the new prm and their ids.</summary>
    static (byte[] Prm, int[] Ids) AppendChunks(byte[] prm, List<byte[]> chunks)
    {
        var (toc, num) = Prm.Toc(prm);
        var outb = new List<byte>(prm.Length + chunks.Sum(c => c.Length) + num * 16 + 256);
        outb.AddRange(prm);
        var at = new List<(int Off, int Size)>();
        foreach (var c in chunks)
        {
            while (outb.Count % 16 != 0) outb.Add(0);
            at.Add((outb.Count, c.Length));
            outb.AddRange(c);
        }
        while (outb.Count % 16 != 0) outb.Add(0);
        int newToc = outb.Count;
        outb.AddRange(prm.AsSpan(toc, num * 16).ToArray());
        foreach (var (o, s) in at) { var e = new byte[16]; LE32.PutU(e, 0, (uint)o); LE32.PutU(e, 4, (uint)s); LE32.PutU(e, 8, 1); outb.AddRange(e); }
        var res = outb.ToArray();
        LE32.PutU(res, 0, (uint)newToc); LE32.PutU(res, 4, (uint)(num + at.Count)); LE32.PutU(res, 8, (uint)newToc);
        return (res, [.. Enumerable.Range(num, at.Count)]);
    }

    static string Pretty(string n) => n.Replace("Plant_", "").Replace("_Scatter", "").Replace("_ALL", "").Replace('_', ' ');

    /// <summary>_import_kind: the grass's texture copied in and a local scatter material cloned onto it.</summary>
    static int ImportKind(byte[] prm, ref byte[] mat, ref byte[] tex, Kind kind, int template, Dictionary<string, PlaceAsset.Source> shipped)
    {
        if (PlaceAsset.MaterialByName(mat, kind.Material) is { } local && local > 0) return local;
        if (kind.Level is null || !shipped.TryGetValue(kind.Level, out var src)) throw new InvalidOperationException($"{kind.Name} comes from a level that is not installed");
        int donor = (int)(LE32.U(Chunk(prm, template), 0x10) >> 16);
        // the grass's own material WHOLE (its wobble, colours, render state and sort words), as props
        // now import theirs; a clone of the local scatter material only if that cannot be read
        if (PlaceAsset.MaterialByName(src.Mat, kind.Material) is { } sidx)
        {
            try
            {
                var t2 = tex; var map = new Dictionary<uint, uint>();
                int next = GroundPass.MaxTxidAll(tex, mat) + 1;
                foreach (var id in PlaceAsset.MaterialTxids(src.Mat, sidx))
                {
                    var tb = PlaceAsset.SrcTexBlob(src.Tex, (int)id) ?? throw new InvalidOperationException($"texture {id} is not in {kind.Level}");
                    t2 = PlaceAsset.TexInsert(t2, tb, next); map[id] = (uint)next; next++;
                }
                var tb0 = Mat.Table(mat);
                int ni = Enumerable.Range(0, tb0.Length).Where(i => tb0[i] != 0).DefaultIfEmpty(-1).Max() + 1;
                if (ni <= 0 || ni >= tb0.Length) throw new InvalidOperationException("the material table is full");
                mat = PlaceAsset.ImportWholeMaterial(mat, donor, src.Mat, sidx, ni, map, kind.Material);
                tex = t2;
                return ni;
            }
            catch { }
        }
        var blob = PlaceAsset.SrcTexBlob(src.Tex, kind.Txid) ?? throw new InvalidOperationException($"texture {kind.Txid} is not in {kind.Level}");
        int newTxid = GroundPass.MaxTxidAll(tex, mat) + 1;
        tex = PlaceAsset.TexInsert(tex, blob, newTxid);
        var tbl = Mat.Table(mat);
        int idx = Enumerable.Range(0, tbl.Length).Where(i => tbl[i] != 0).DefaultIfEmpty(-1).Max() + 1;
        if (idx <= 0 || idx >= tbl.Length) throw new InvalidOperationException("the material table is full");
        mat = PlaceAsset.CloneMaterial(mat, donor, idx, newTxid, kind.Material, null);
        return idx;
    }
}

/// <summary>
/// Python's random.Random(int) -- MT19937 seeded by init_by_array, randrange through getrandbits --
/// so the grass a build grows is the very grass the Python studio grows for the same seed.
/// </summary>
sealed class PyRandom
{
    readonly uint[] _mt = new uint[624];
    int _i;

    public PyRandom(long seed)
    {
        ulong s = (ulong)Math.Abs(seed);
        var key = new List<uint>();
        do { key.Add((uint)(s & 0xFFFFFFFF)); s >>= 32; } while (s != 0);
        InitGenrand(19650218u);
        int i = 1, j = 0, k = Math.Max(624, key.Count);
        for (; k > 0; k--)
        {
            _mt[i] = (_mt[i] ^ ((_mt[i - 1] ^ (_mt[i - 1] >> 30)) * 1664525u)) + key[j] + (uint)j;
            i++; j++;
            if (i >= 624) { _mt[0] = _mt[623]; i = 1; }
            if (j >= key.Count) j = 0;
        }
        for (k = 623; k > 0; k--)
        {
            _mt[i] = (_mt[i] ^ ((_mt[i - 1] ^ (_mt[i - 1] >> 30)) * 1566083941u)) - (uint)i;
            i++;
            if (i >= 624) { _mt[0] = _mt[623]; i = 1; }
        }
        _mt[0] = 0x80000000u;
        _i = 624;
    }

    void InitGenrand(uint s)
    {
        _mt[0] = s;
        for (int i = 1; i < 624; i++) _mt[i] = 1812433253u * (_mt[i - 1] ^ (_mt[i - 1] >> 30)) + (uint)i;
    }

    uint Next()
    {
        if (_i >= 624)
        {
            for (int k = 0; k < 624; k++)
            {
                uint y = (_mt[k] & 0x80000000u) | (_mt[(k + 1) % 624] & 0x7fffffffu);
                _mt[k] = _mt[(k + 397) % 624] ^ (y >> 1) ^ ((y & 1) != 0 ? 0x9908b0dfu : 0u);
            }
            _i = 0;
        }
        uint v = _mt[_i++];
        v ^= v >> 11; v ^= (v << 7) & 0x9d2c5680u; v ^= (v << 15) & 0xefc60000u; v ^= v >> 18;
        return v;
    }

    /// <summary>randrange(n) for n &lt;= 2^32: getrandbits(bit_length(n)) until it is below n.</summary>
    public int RandRange(int n)
    {
        int k = 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)n);
        while (true) { uint r = Next() >> (32 - k); if (r < n) return (int)r; }
    }
}
