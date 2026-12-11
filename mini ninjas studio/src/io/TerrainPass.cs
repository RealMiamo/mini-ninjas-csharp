using System.IO.Compression;
using System.Text.Json.Nodes;
using MiniNinjas.Mods;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// A level held in memory for a build: every archive entry, in order, with the PRP parsed once and
/// written once at the end (level_bundle: one 39 MB rewrite, not one per pass).
/// </summary>
sealed class LevelFile
{
    public readonly List<string> Order = [];
    public readonly Dictionary<string, byte[]> Blobs = [];
    public PrpFile? Prp;
    string? _prpName;

    /// <summary>
    /// The static-tree entries (group, type, index) this build has already moved to something of
    /// ours. Nothing may match them again: an entry is found by "a box of about this size near
    /// here", and a terrain band's freshly moved box -- 100 m wide in the middle of the map -- was
    /// matched by the next big prop's host and dragged off to that prop, which took the band out of
    /// the collision query (the author 2026-12-01, EPIC2: "some places on the terrain makes me fall
    /// frouh").
    /// </summary>
    public readonly HashSet<(int G, int T, int K)> ClaimedOct = [];

    /// <summary>
    /// Prims this build has already given a job (every terrain band's host). Nothing later may take
    /// them over: the prop survey skipped only the FIRST band, so with a big terrain (10 bands) five
    /// props were placed into bands 2..10 and those strips of ground -- the one under the spawn among
    /// them -- turned into rocks (the author 2026-12-01: "why the terrain is missing now when i load in").
    /// </summary>
    public readonly HashSet<int> ReservedPrims = [];

    /// <summary>Every terrain band this build made: its host prim, its ground mesh, its static-tree entry, its world box.</summary>
    public readonly List<SharedGround.Band> Bands = [];

    /// <summary>Props whose host has NO static-tree entry: their collision is never tested on its own (see <see cref="SharedGround"/>).</summary>
    public readonly List<SharedGround.Orphan> Orphans = [];

    /// <summary>World boxes of everything solid this build placed (props, tents): the holes in the navmesh.</summary>
    public readonly List<double[]> Footprints = [];

    /// <summary>Prims taken over IN PLACE by a prop (their header rewritten): every entity sharing one is spent.</summary>
    public readonly HashSet<int> HijackedPrims = [];

    /// <summary>
    /// The bounds each hijacked prim had BEFORE its header was rewritten: what the static entries of
    /// its other (switched-off) entities were authored with, so they can still be found
    /// (Breakables' tent floors take those entities).
    /// </summary>
    public readonly Dictionary<int, double[]> HijackedBoxes = [];

    public static LevelFile Read(string zip)
    {
        var l = new LevelFile();
        using var z = ZipFile.OpenRead(zip);
        foreach (var e in z.Entries)
        {
            using var s = e.Open(); using var ms = new MemoryStream(); s.CopyTo(ms);
            l.Order.Add(e.FullName); l.Blobs[e.FullName] = ms.ToArray();
        }
        return l;
    }

    public string NameOf(string ext) => Order.First(n => n.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
    public byte[] Get(string ext) => Blobs[NameOf(ext)];
    public void Set(string ext, byte[] data) => Blobs[NameOf(ext)] = data;

    public PrpFile ParsedPrp() { if (Prp is null) { _prpName = NameOf(".prp"); Prp = PrpFile.Parse(Blobs[_prpName]); } return Prp; }

    public void Write(string zip)
    {
        if (Prp is not null) Blobs[_prpName!] = Prp.Write();
        var tmp = zip + ".building";
        using (var fs = File.Create(tmp))
        using (var z = new ZipArchive(fs, ZipArchiveMode.Create))
            foreach (var n in Order)
            {
                using var s = z.CreateEntry(n, CompressionLevel.Fastest).Open();
                s.Write(Blobs[n]);
            }
        File.Move(tmp, zip, overwrite: true);
    }
}

/// <summary>
/// The sculptable terrain (level_editor.install_grid_terrain and its helpers), ported: the terrain
/// becomes a heightfield mesh in BANDS of grid rows, each band riding a prim the level's collision
/// was compiled with (its record taken over), and those hosts switched on at the terrain's place.
/// </summary>
/// <remarks>
/// NOT ported yet: painted layers, paths and a chosen ground material (the C# editor has no tools for
/// those): the ground is the level's most terrain-like material, tinted grass green, as Python does
/// for a terrain nobody painted.
/// </remarks>
static class TerrainPass
{
    // MaxCells: was 112, when a band's rows were bounded by its donor record's slots. With records of
    // their own, the real ceiling is bands × rows a band's 16-bit mesh holds: the TES template's 20
    // static hosts carry about 320 a side (SolidCells works it out for the level actually used).
    public const int Stride = 40, Cells = 32, MaxCells = 320;
    const double Thickness = 800.0, TargetTrisPerMu2 = 30.0;
    public const double DefaultTileUnits = 400.0;
    static readonly int[] GrassTint = [75, 93, 33];

    public sealed class Host
    {
        public int[] PosIdx = []; public int PrimIdx; public int Prim;
        public bool Static, Takeover, Active, SoleUser; public int Objects; public long Distance;
        public double[] Pos = [];
    }

    static long Dist(double[] a, double[] b) => (long)Math.Round(Math.Max(Math.Abs(a[0] - b[0]), Math.Max(Math.Abs(a[1] - b[1]), Math.Abs(a[2] - b[2]))), MidpointRounding.ToEven);

    /// <summary>asset_library.free_hosts: entities in the terrain's group, of its type, without controllers, ranked.</summary>
    public static List<Host> FreeHosts(LevelFile lv, int terrainPrim, double[] terrainPos)
    {
        var ins = lv.ParsedPrp().Ins;
        var blocks = Bounds.Blocks(ins);
        var objs = SceneGraph.Walk(ins);
        var (gms, _) = SceneGraph.GmsDecompress(lv.Get(".gms"));
        int terrI = blocks.FirstOrDefault(b => b.Prim == terrainPrim).PrimIdx;
        if (!blocks.Any(b => b.Prim == terrainPrim)) throw new InvalidOperationException("the terrain's entity could not be located");
        var trec = SceneGraph.OwnerObject(objs, terrI) ?? throw new InvalidOperationException("the terrain's entity could not be located");
        int group = trec.Parent;
        uint wantType = SceneGraph.ReadField(gms, trec.Index - 1, SceneGraph.TypeOff);
        var users = new Dictionary<long, List<int>>();
        foreach (var b in blocks)
            if (b.Prim > 0) { if (!users.TryGetValue(b.Prim, out var l)) users[b.Prim] = l = []; l.Add(b.PrimIdx); }
        var prm = lv.Get(".prm"); var oct = lv.Get(".oct");
        Oct.Index? index = null;
        try { var groups = Oct.Walk(oct, Oct.FirstRecord(prm)); if (groups.Count > 0) index = new Oct.Index(oct, groups); } catch { }
        var mats = Bounds.Matrices(ins);
        var outl = new List<Host>();
        foreach (var (p, i, pid) in blocks)
        {
            if (i == terrI || lv.ReservedPrims.Contains((int)pid)) continue;
            if (SceneGraph.OwnerObject(objs, i) is not { } rec || rec.Parent != group) continue;
            if (rec.Ctl != 0) continue;
            int e = rec.Index - 1;
            if (SceneGraph.ReadField(gms, e, SceneGraph.TypeOff) != wantType) continue;
            double[] q = [.. p.Select(k => (double)ins[k].F)];
            var shares = users.GetValueOrDefault(pid)?.Where(j => j != i).ToList() ?? [];
            bool coOff = true;
            foreach (var j in shares)
            {
                var rc = SceneGraph.OwnerObject(objs, j);
                if (rc is null || (SceneGraph.ReadField(gms, rc.Value.Index - 1, SceneGraph.ControlOff) & SceneGraph.Deactivated) == 0) { coOff = false; break; }
            }
            bool staticOk = false;
            if (index is not null)
                try { staticOk = Oct.Match(index, Oct.WorldBox(ins, p, i, prm, (int)pid, mats), null, lv.ClaimedOct) is not null; } catch { staticOk = false; }
            int nobj = Coll.RecordObjects(prm, oct, (int)pid);
            outl.Add(new Host
            {
                Static = staticOk, Takeover = nobj > 0 && (shares.Count == 0 || coOff), PosIdx = p, PrimIdx = i, Prim = (int)pid,
                Active = (SceneGraph.ReadField(gms, e, SceneGraph.ControlOff) & SceneGraph.Deactivated) == 0,
                Objects = nobj, SoleUser = (users.GetValueOrDefault(pid)?.Count ?? 0) == 1, Pos = q, Distance = Dist(q, terrainPos),
            });
        }
        // _host_rank: a record to take over, an entry the static world follows, switched on, nearest (stable)
        return [.. outl.OrderBy(h => !h.Takeover).ThenBy(h => !h.Static).ThenBy(h => !h.Active).ThenBy(h => h.Distance)];
    }

    /// <summary>
    /// The most grid rows ONE band can hold: a band is one mesh, and a mesh's vertex numbers and its
    /// index count are 16-bit. (top + underside = 4·n·r triangles, the end skirts 2n each, the side
    /// skirts 4 per row; the vertices are the top and the underside rows.) Collision is no limit any
    /// more: each band gets a record of its own sized to it (Coll.OwnRecord), where the old rule gave
    /// a band only as many rows as its host's donor record had slots.
    /// </summary>
    public static int RowsPerBand(int n)
    {
        int r = n;
        while (r > 1 && (3L * (4L * n * r + 4L * n + 4L * r) > 0xFFFF || 2L * (n + 1) * (r + 1) > 0xFFFF)) r--;
        return r;
    }

    /// <summary>How many grid rows these hosts can carry for an n-cell grid.</summary>
    static int SolidRows(List<Host> hs, int n) => (int)Math.Min(n, (long)hs.Count * RowsPerBand(n));

    /// <summary>A host a band can go on: the static collision trees know it (so its ground is walked on), its prim is its own, and it has a record to shape the band's after.</summary>
    static bool BandHost(Host c) => c.Static && c.SoleUser && c.Objects > 0;

    /// <summary>The biggest grid (cells a side) this level can build so every cell can be walked on.</summary>
    public static int SolidCells(LevelFile lv, int terrainPrim, double[] pos)
    {
        var solid = FreeHosts(lv, terrainPrim, pos).Where(BandHost).ToList();
        int n = MaxCells;
        while (n > 8 && SolidRows(solid, n) < n) n--;
        return n;
    }

    public static int CellsFor(double w, double d)
    {
        double area = w * d / 1e6;
        int n = (int)Math.Ceiling(Math.Sqrt(Math.Max(1.0, area * TargetTrisPerMu2 / 2.0)));
        return Math.Max(Cells, Math.Min(MaxCells, n));
    }

    static List<(Host H, int R0, int R1)> Bands(int n, List<Host> hosts)
    {
        var outl = new List<(Host, int, int)>();
        int row = 0, per = RowsPerBand(n);
        foreach (var h in hosts)                                  // FreeHosts' ranking: nearest first
        {
            if (row >= n) break;
            int rows = Math.Min(n - row, per);
            outl.Add((h, row, row + rows));
            row += rows;
        }
        if (row < n) throw new InvalidOperationException($"this scene's collision hosts can carry {row} of {n} terrain rows");
        return outl;
    }

    static Func<int, int, (double U, double V)> UvMapping(int cells, double aspect, double w)
    {
        double n = cells, t = w / DefaultTileUnits;
        return (ix, iz) =>
        {
            double fx = ix / n - 0.5, fz = iz / n - 0.5;
            double ru = fx * 1.0 - fz * 0.0, rv = fx * 0.0 + fz * 1.0;           // rot 0
            return (ru * t + t / 2.0, (rv * t + t / 2.0) * aspect);
        };
    }

    static byte[] Vertex((double X, double Y, double Z) p, (double U, double V) uv, byte[] tmpl, int[] rgb)
    {
        var row = (byte[])tmpl.Clone();
        LE32.PutF(row, 0, (float)p.X); LE32.PutF(row, 4, (float)p.Y); LE32.PutF(row, 8, (float)p.Z);
        LE32.PutF(row, 0x14, (float)uv.U); LE32.PutF(row, 0x18, (float)uv.V);
        row[0x10] = (byte)Math.Clamp(rgb[2], 0, 255); row[0x11] = (byte)Math.Clamp(rgb[1], 0, 255); row[0x12] = (byte)Math.Clamp(rgb[0], 0, 255);
        return row;
    }

    /// <summary>terrain_grid_mesh: one band of the heightfield slab (top, underside, skirts). -> (verts, idx)</summary>
    static (byte[] Verts, byte[] Idx) GridMesh(double w, double d, double[] heights, int n, byte[] tmpl, int[] rgb, Func<int, int, (double, double)> uv, int r0, int r1)
    {
        double hw = w / 2.0, hd = d / 2.0;
        int side = n + 1, nrows = r1 - r0, vrows = nrows + 1;
        var verts = new List<byte>();
        for (int iz = r0; iz <= r1; iz++)
            for (int ix = 0; ix < side; ix++)
                verts.AddRange(Vertex((-hw + w * (ix / (double)n), heights[iz * side + ix], -hd + d * (iz / (double)n)), uv(ix, iz), tmpl, rgb));
        int baseCount = side * vrows;
        double floorY = Math.Min(0.0, heights.Min()) - Thickness;
        for (int iz = r0; iz <= r1; iz++)
            for (int ix = 0; ix < side; ix++)
                verts.AddRange(Vertex((-hw + w * (ix / (double)n), floorY, -hd + d * (iz / (double)n)), uv(ix, iz), tmpl, rgb));
        var tris = new List<(int, int, int)>();
        for (int iz = 0; iz < nrows; iz++)
            for (int ix = 0; ix < n; ix++) { int a = iz * side + ix, b = a + 1, c = a + side, e = c + 1; tris.Add((a, b, c)); tris.Add((b, e, c)); }
        int off = baseCount;
        for (int iz = 0; iz < nrows; iz++)
            for (int ix = 0; ix < n; ix++) { int a = off + iz * side + ix, b = a + 1, c = a + side, e = c + 1; tris.Add((a, c, b)); tris.Add((b, c, e)); }
        if (r0 == 0)
            for (int ix = 0; ix < n; ix++) { int a = ix, b = ix + 1; tris.Add((a, b, off + a)); tris.Add((b, off + b, off + a)); }
        if (r1 == n)
            for (int ix = 0; ix < n; ix++) { int a2 = nrows * side + ix, b2 = a2 + 1; tris.Add((b2, a2, off + a2)); tris.Add((b2, off + a2, off + b2)); }
        for (int iz = 0; iz < nrows; iz++)
        {
            int a = iz * side, b = (iz + 1) * side;
            tris.Add((b, a, off + a)); tris.Add((b, off + a, off + b));
            int a2 = iz * side + n, b2 = (iz + 1) * side + n;
            tris.Add((a2, b2, off + a2)); tris.Add((b2, off + b2, off + a2));
        }
        var idx = new List<byte>(4 + tris.Count * 6);
        void H(int v) { idx.Add((byte)v); idx.Add((byte)(v >> 8)); }
        H(1); H(tris.Count * 3);
        foreach (var (a, b, c) in tris) { H(a); H(b); H(c); }
        while (idx.Count % 16 != 0) idx.Add(0);
        while (verts.Count % 16 != 0) verts.Add(0);
        return (verts.ToArray(), idx.ToArray());
    }

    public static double[] ResampleField(double[] field, int cells, double w, double d, int m) => Resample(field, cells, w, d, m);

    static double[] Resample(double[] field, int cells, double w, double d, int m)
    {
        int n = cells, side = n + 1, mside = m + 1;
        if (field.Length != side * side) return field;
        if (m == n) return (double[])field.Clone();
        var o = new double[mside * mside];
        for (int iz = 0; iz < mside; iz++)
            for (int ix = 0; ix < mside; ix++)
            {
                double x = -w / 2.0 + w * (ix / (double)m), z = -d / 2.0 + d * (iz / (double)m);
                double u = (x + w / 2.0) / w * n, v = (z + d / 2.0) / d * n;
                u = Math.Min(Math.Max(u, 0.0), n); v = Math.Min(Math.Max(v, 0.0), n);
                int ix0 = Math.Min((int)u, n - 1), iz0 = Math.Min((int)v, n - 1);
                double tx = u - ix0, tz = v - iz0;
                double a = field[iz0 * side + ix0], b = field[iz0 * side + ix0 + 1], c = field[(iz0 + 1) * side + ix0], e = field[(iz0 + 1) * side + ix0 + 1];
                o[iz * mside + ix] = (a + (b - a) * tx) + ((c + (e - c) * tx) - (a + (b - a) * tx)) * tz;
            }
        return o;
    }

    /// <summary>
    /// install_grid_terrain. <paramref name="have"/> is the level's own terrain (prim, pos, w/h/d from
    /// its sidecar); the doc gives size, height and heights. Returns the build log lines.
    /// </summary>
    public static List<string> Install(LevelFile lv, int terrainPrim, double[] pos, double w, double d, double h, double[]? heights, int cells) =>
        Install(lv, terrainPrim, pos, w, d, h, heights, cells, out _, out _, out _);

    /// <summary>... and which prim the terrain now is (the first band's host): what props are hosted next to.</summary>
    public static List<string> Install(LevelFile lv, int terrainPrim, double[] pos, double w, double d, double h, double[]? heights, int cells, out int builtPrim,
                                       out double[] usedHeights, out int usedCells,
                                       JsonObject? want = null, Dictionary<string, PlaceAsset.Source>? shipped = null)
    {
        builtPrim = terrainPrim;
        var steps = new List<string>();
        var prm = lv.Get(".prm"); var mat = lv.Get(".mat"); var tex = lv.Get(".tex");
        var old = Prm.PropParts(prm, mat, terrainPrim);
        if (old.Count == 0) throw new InvalidOperationException("the terrain's mesh could not be read");
        var tmpl = old[0].Verts[..Stride];
        var ins = lv.ParsedPrp().Ins;
        // ⚠ only hosts the STATIC collision trees know can carry ground you can stand on: a band on
        // any other host is drawn but never tested (GetStaticGeomsInBound does not find it). So the
        // bands go on those hosts only. Each band now gets a collision record of its own, sized to it,
        // so a host's slot count no longer limits anything: the TES template's 20 static hosts carry
        // a MaxCells grid with bands to spare (the old donor-slot rule stopped at 69×69).
        var hosts = FreeHosts(lv, terrainPrim, pos).Where(BandHost).ToList();
        if (hosts.Count == 0) throw new InvalidOperationException("this scene has no static collision host to build the terrain on");
        var mats0 = Bounds.Matrices(ins);
        var authored = new Dictionary<int, double[]>();
        foreach (var c in hosts) try { authored[c.PrimIdx] = Oct.WorldBox(ins, c.PosIdx, c.PrimIdx, prm, c.Prim, mats0); } catch { }
        // a grid that was EDITED at a resolution is built at it (expanding keeps the cell size, and
        // re-gridding it here would blur the shape); only an unedited one gets the size rule
        int n = heights is not null && heights.Length == (cells + 1) * (cells + 1) && cells >= 8 && cells <= MaxCells ? cells : Math.Max(cells, CellsFor(w, d));
        {
            int asked = n;
            while (n > 8 && SolidRows(hosts, n) < n) n--;
            if (n < asked) steps.Add($"⚠ the grid is {asked}×{asked}, but this level's solid hosts carry at most {n}×{n} — built at {n}×{n} (the shape resampled) so all of it can be walked on");
        }
        if (heights is not null && heights.Length != (n + 1) * (n + 1))
        {
            int srcN = (int)Math.Round(Math.Sqrt(heights.Length)) - 1;
            heights = Resample(heights, srcN, w, d, n);
        }
        heights ??= Enumerable.Repeat(h, (n + 1) * (n + 1)).ToArray();
        usedHeights = heights; usedCells = n;
        var bands = Bands(n, hosts);
        int baseMaterial = Mat.DefaultGround(prm, mat, Stride) ?? old[0].Material;
        // what it wears: the chosen ground (imported if the template lacks it), tint, tiling, paint, paths
        var mat0 = mat; var tex0 = tex;
        var look = GroundPass.Dress(want, prm, ref mat, ref tex, baseMaterial, n, w, d, shipped ?? [], steps);
        baseMaterial = look.Base;
        var uv = look.BaseUv;
        var oct = (byte[])lv.Get(".oct").Clone();
        var built = new List<(Host H, double[] BBox)>();
        var groundDesc = new Dictionary<int, int>();
        int pathsBuilt = 0;
        int totalTris = 0;
        foreach (var (host, r0, r1) in bands)
        {
            var (verts, idx) = GridMesh(w, d, heights, n, tmpl, look.BaseRgb, uv, r0, r1);
            int vcount = verts.Length / Stride;
            PrmPart PartFrom(byte[] v, byte[] ix, int vc, int material, bool collision) => new()
            {
                Verts = v, Idx = ix, VCount = vc, Stride = Stride, Words = old[0].Words,
                Sidecar = [(uint)vc, 0, (uint)vc, 0], Material = material, Collision = collision,
            };
            var parts = new List<PrmPart> { PartFrom(verts, idx, vcount, baseMaterial, true) };
            foreach (var (lm, al, rgb, luv) in look.Layers)
                if (GroundPass.OverlayMesh(w, d, heights, n, tmpl, al, rgb, luv, r0, r1) is { } ov)
                    parts.Add(PartFrom(ov.Verts, ov.Idx, ov.VCount, lm, false));
            if (built.Count == 0)                                              // paths ride the first band's prim
                foreach (var (pm, path, prgb, asp) in look.Paths)
                    if (GroundPass.PathRibbon(path, heights, n, w, d, pos, tmpl, prgb, asp) is { } rb)
                    { parts.Add(PartFrom(rb.Verts, rb.Idx, rb.VCount, pm, false)); pathsBuilt++; }
            double[] lo = [1e30, 1e30, 1e30], hi = [-1e30, -1e30, -1e30];
            foreach (var q in parts)
                foreach (var (x, y, z) in q.Positions())
                {
                    lo[0] = Math.Min(lo[0], x); lo[1] = Math.Min(lo[1], y); lo[2] = Math.Min(lo[2], z);
                    hi[0] = Math.Max(hi[0], x); hi[1] = Math.Max(hi[1], y); hi[2] = Math.Max(hi[2], z);
                }
            double[] bbox = [lo[0], lo[1], lo[2], hi[0], hi[1], hi[2]];
            var app = Prm.AppendPropChunks(prm, parts, q => q.Material);
            prm = app.Prm;
            var (toc, _) = Prm.Toc(prm);
            int po = Prm.Chunk(prm, toc, host.Prim, 64) ?? throw new InvalidOperationException($"host prim {host.Prim} has no header");
            LE32.PutU(prm, po + 5 * 4, (uint)parts.Count);
            LE32.PutU(prm, po + 6 * 4, (uint)app.List);
            for (int a = 0; a < 6; a++) LE32.PutF(prm, po + (8 + a) * 4, (float)bbox[a]);
            oct = Coll.OwnRecord(prm, oct, host.Prim, [app.Descs[0]]);       // every strip of the band, no slot limit
            built.Add((host, bbox));
            groundDesc[host.Prim] = app.Descs[0];
            lv.ReservedPrims.Add(host.Prim);
            totalTris += LE32.H(idx, 2) / 3;
        }
        // the static world: each band's box moved to where the band now is
        int moved = 0;
        try
        {
            var groups = Oct.Walk(oct, Oct.FirstRecord(prm));
            var index = new Oct.Index(oct, groups);
            foreach (var (host, bbox) in built)
            {
                if (!authored.TryGetValue(host.PrimIdx, out var was)) continue;
                double[] now = [pos[0] + bbox[0], pos[1] + bbox[1], pos[2] + bbox[2], pos[0] + bbox[3], pos[1] + bbox[4], pos[2] + bbox[5]];
                if (Oct.Relocate(oct, index, was, now, lv.ClaimedOct) is { } hit)
                {
                    moved++;
                    lv.Bands.Add(new SharedGround.Band(host.Prim, groundDesc[host.Prim], (hit.Group, hit.Type, hit.Index), now, pos));
                }
            }
        }
        catch (Exception e) { steps.Add("⚠ static collision trees: " + e.Message); }
        lv.Set(".prm", prm);
        lv.Set(".oct", oct);
        if (!ReferenceEquals(mat, mat0)) lv.Set(".mat", mat);
        if (!ReferenceEquals(tex, tex0)) lv.Set(".tex", tex);
        if (want?["ground"] is JsonObject gn && baseMaterial != (Mat.DefaultGround(prm, mat0, Stride) ?? -1)) steps.Add($"ground: {gn["name"]}");
        if (look.Layers.Count > 0) steps.Add($"terrain painted ({look.Layers.Count} texture{(look.Layers.Count == 1 ? "" : "s")})");
        if (pathsBuilt > 0) steps.Add($"{pathsBuilt} path{(pathsBuilt == 1 ? "" : "s")}");

        // every host switched on, with the control word of the entity that drew the terrain, at its place
        var (gms, slack) = SceneGraph.GmsDecompress(lv.Get(".gms"));
        var objs = SceneGraph.Walk(ins);
        var blocks = Bounds.Blocks(ins);
        int? oldI = blocks.Any(b => b.Prim == terrainPrim) ? blocks.First(b => b.Prim == terrainPrim).PrimIdx : null;
        uint wantCtl = 0;
        if (oldI is { } oi && SceneGraph.OwnerObject(objs, oi) is { } orec) wantCtl = SceneGraph.ReadField(gms, orec.Index - 1, SceneGraph.ControlOff);
        foreach (var (host, _) in built)
        {
            if (SceneGraph.OwnerObject(objs, host.PrimIdx) is { } hrec)
            {
                int he = hrec.Index - 1;
                if (wantCtl != 0) SceneGraph.WriteField(gms, he, SceneGraph.ControlOff, wantCtl);
                else SceneGraph.SetActive(gms, he, true);
                SceneGraph.WriteField(gms, he, SceneGraph.PrimitiveOff, (uint)host.Prim);
            }
            ins[host.PrimIdx].Num = host.Prim;
            for (int k = 0; k < 3; k++) ins[host.PosIdx[k]].Num = (float)pos[k];
            var mats = Bounds.Matrices(ins);
            var row = mats.FirstOrDefault(m => m.PrimIdx == host.PrimIdx).Row;
            if (row is not null)
            {
                var anc = Bounds.AncestorMatrix(ins, objs, mats, host.PrimIdx);
                for (int k = 0; k < 9; k++) ins[row[k]].Num = (float)anc[k];
            }
        }
        lv.Set(".gms", SceneGraph.GmsCompress(gms, slack));
        if (oldI is { } o2 && !built.Any(b => b.H.PrimIdx == o2)) ins[o2].Num = 0;
        if (built.Count > 0) builtPrim = built[0].H.Prim;
        steps.Add($"terrain {n}×{n} in {built.Count} band{(built.Count == 1 ? "" : "s")} ({totalTris:N0} triangles, solid; {moved} static box{(moved == 1 ? "" : "es")} moved)");
        return steps;
    }

    /// <summary>level_editor.terrain_height_at: the sculpted ground at a world XZ, or null.</summary>
    public static double? HeightAt(double[] heights, int n, double w, double d, double[] pos, double x, double z)
    {
        if (heights.Length != (n + 1) * (n + 1) || w <= 0 || d <= 0) return null;
        double u = (x - (pos[0] - w / 2.0)) / w, v = (z - (pos[2] - d / 2.0)) / d;
        if (u < 0 || u > 1 || v < 0 || v > 1) return null;
        int side = n + 1;
        double fx = Math.Min(n - 1e-6, Math.Max(0.0, u * n)), fz = Math.Min(n - 1e-6, Math.Max(0.0, v * n));
        int ix = (int)fx, iz = (int)fz;
        double tx = fx - ix, tz = fz - iz;
        double a = heights[iz * side + ix], b = heights[iz * side + ix + 1], c = heights[(iz + 1) * side + ix], e = heights[(iz + 1) * side + ix + 1];
        double hi = a + (b - a) * tx, lo = c + (e - c) * tx;
        return pos[1] + hi + (lo - hi) * tz;
    }
}
