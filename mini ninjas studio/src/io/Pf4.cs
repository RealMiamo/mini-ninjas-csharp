namespace MiniNinjas.Studio.IO;

/// <summary>
/// The PF4 navmesh (the GMS PATH_FINDER_DATA section) generated from the terrain, with the props cut out.
/// </summary>
/// <remarks>
/// Enemies path on PF4 data, which the template compiled for its OWN ground: on our terrain a samurai
/// walked the old village heights through the air (pf4.py's reason to exist). Record sizes from PF4::*
/// in ninja.pdb, checked by tiling C01's section to the byte. One graph.
///
/// ⚠ THE EDGE POOL (the author 2026-12-02, "game crashed": int3 at ninja.exe+0xEF2B1). At load the engine
/// gives every component edge entries from one fixed pool -- 14,000 (0x36B0) × 40 B, set up at
/// 0x4EF1AB, handed out by 0x4EF290, filled by 0x4EF320 -- 1 for an edge under 200 units, else 3 (the
/// load-time caller 0x4EFAB5 passes 0; a runtime one asks 9). pf4.py's one component per terrain cell
/// made 32,400 corners × 3 and the pool asserted. So corners × 3 stays under <see cref="Budget"/>.
///
/// THE PROPS ARE HOLES (the author: "add path too the samurais so they dont walk frouh the props"). Shipped
/// levels carry no static obstacles (C01: obst 0); the navmesh simply does not cover what you cannot
/// walk through. A fine grid (up to 126 cells a side) marks every cell a solid prop's collision
/// footprint touches; the free cells are cut, GUILLOTINE style, into rectangles -- which is the split
/// tree itself -- and every rectangle is a component whose edges name the neighbour across each piece
/// (a T-junction makes several pieces; -1 against a prop or the rim, as C01 marks walls). Blocked
/// regions are split-tree leaves that point at a neighbouring component.
///
/// HEIGHTS: each component carries a k-d HEIGHT TREE over its cells of the same grid, split on the
/// terrain mesh's own diagonal, two planes a cell -- so the navmesh height is the ground's to within the
/// grid (the author: "walking frouh the terrain sometimes" with the old 96-cell grid). Height-tree children are
/// RELATIVE to the component's firstHeightTree (C01 comp 3 at node 7: children 1 and 4); a negative
/// child is a leaf, plane = -1 - child.
/// </remarks>
static class Pf4
{
    /// <summary>The finest grid: planes (2 a cell) and height nodes (≈ 2 a cell) are int16 counts.</summary>
    public const int MaxGrid = 126;
    /// <summary>Edge entries we allow ourselves at load (corners × 3), under the pool's 14,000 with room for the runtime's.</summary>
    const int Budget = 11000;
    /// <summary>The largest free rectangle (cells a side): keeps a component's T-junction corners few.</summary>
    const int MaxRect = 24;

    /// <summary>A navmesh over the terrain with the props cut out, installed (the old block left in place, the header word repointed). Returns a log line.</summary>
    public static string Install(LevelFile lv, double w, double d, double[] pos, double[] heights, int cells, List<double[]>? footprints = null)
    {
        int n = Math.Max(2, Math.Min(cells, MaxGrid));
        while (true)
        {
            var built = Build(w, d, pos, heights, cells, n, footprints ?? []);
            if (built.Corners * 3 <= Budget || n <= 16)
            {
                if (built.Corners * 3 > 14000) throw new InvalidOperationException($"the navmesh needs {built.Corners * 3} edge entries, the game has 14000");
                var (gms, slack) = SceneGraph.GmsDecompress(lv.Get(".gms"));
                var grown = new List<byte>(gms);
                while (grown.Count % 16 != 0) grown.Add(0);
                int at = grown.Count;
                grown.AddRange(built.Section);
                var outb = grown.ToArray();
                LE32.PutU(outb, 0x34, (uint)at);
                lv.Set(".gms", SceneGraph.GmsCompress(outb, slack));
                return $"navmesh: {built.Comps} areas, {built.Corners} edges, heights on a {n}×{n} grid, {built.Holes} prop{(built.Holes == 1 ? "" : "s")} cut out so enemies walk round them";
            }
            n = Math.Max(16, (int)(n * 0.8));                      // too many edges: a coarser grid
        }
    }

    sealed record Result(byte[] Section, int Comps, int Corners, int Holes);

    static Result Build(double w, double d, double[] pos, double[] heights, int cells, int n, List<double[]> footprints)
    {
        double x0 = pos[0] - w / 2, z0 = pos[2] - d / 2, cw = w / n, cd = d / n;
        double Wx(int ix) => x0 + cw * ix;
        double Wz(int iz) => z0 + cd * iz;
        int side = n + 1;
        var hv = new double[side * side];
        for (int iz = 0; iz < side; iz++)
            for (int ix = 0; ix < side; ix++)
                hv[iz * side + ix] = TerrainPass.HeightAt(heights, cells, w, d, pos, Math.Clamp(Wx(ix), x0, x0 + w - 1e-3), Math.Clamp(Wz(iz), z0, z0 + d - 1e-3)) ?? pos[1];
        double Wy(int ix, int iz) => hv[iz * side + ix];

        // the holes: every cell a solid footprint touches -- not flat walkable pieces, not pebbles
        var blocked = new bool[n * n];
        int holes = 0;
        foreach (var f in footprints)
        {
            if (f[3] - f[0] < 60 && f[5] - f[2] < 60) continue;
            double cx = (f[0] + f[3]) / 2, cz = (f[2] + f[5]) / 2;
            double g = TerrainPass.HeightAt(heights, cells, w, d, pos, cx, cz) ?? f[1];
            if (f[4] < g + 80) continue;                             // you walk over it
            int ax = (int)Math.Floor((f[0] - x0) / cw), bx = (int)Math.Ceiling((f[3] - x0) / cw);
            int az = (int)Math.Floor((f[2] - z0) / cd), bz = (int)Math.Ceiling((f[5] - z0) / cd);
            ax = Math.Max(0, ax); az = Math.Max(0, az); bx = Math.Min(n, bx); bz = Math.Min(n, bz);
            if (ax >= bx || az >= bz) continue;
            holes++;
            for (int iz = az; iz < bz; iz++) for (int ix = ax; ix < bx; ix++) blocked[iz * n + ix] = true;
        }
        // prefix sums for "how many blocked in this region"
        var ps = new int[(n + 1) * (n + 1)];
        for (int iz = 0; iz < n; iz++)
            for (int ix = 0; ix < n; ix++)
                ps[(iz + 1) * (n + 1) + ix + 1] = (blocked[iz * n + ix] ? 1 : 0) + ps[iz * (n + 1) + ix + 1] + ps[(iz + 1) * (n + 1) + ix] - ps[iz * (n + 1) + ix];
        int Blocked(int a0, int a1, int b0, int b1) => ps[b1 * (n + 1) + a1] - ps[b0 * (n + 1) + a1] - ps[b1 * (n + 1) + a0] + ps[b0 * (n + 1) + a0];

        // the guillotine partition IS the graph's split tree (children global, leaves -2 - component)
        var rects = new List<(int X0, int X1, int Z0, int Z1)>();
        var split = new List<(int C0, int C1, float A, float B, float C)>();
        var blockedLeaves = new List<(int X0, int X1, int Z0, int Z1)>();
        const int Marker = -1_000_000;
        int Part(int a0, int a1, int b0, int b1)
        {
            int area = (a1 - a0) * (b1 - b0), bl = Blocked(a0, a1, b0, b1);
            if (bl == area) { blockedLeaves.Add((a0, a1, b0, b1)); return Marker - (blockedLeaves.Count - 1); }
            int cutX = -1, cutZ = -1;
            if (bl == 0)
            {
                if (a1 - a0 <= MaxRect && b1 - b0 <= MaxRect) { rects.Add((a0, a1, b0, b1)); return -2 - (rects.Count - 1); }
                if (a1 - a0 >= b1 - b0) cutX = (a0 + a1) / 2; else cutZ = (b0 + b1) / 2;
            }
            else
            {
                // the blocked cells' bounds here: peel off the biggest free strip beside them
                int lx = a1, hx = a0, lz = b1, hz = b0;
                for (int iz = b0; iz < b1; iz++)
                    for (int ix = a0; ix < a1; ix++)
                        if (blocked[iz * n + ix]) { lx = Math.Min(lx, ix); hx = Math.Max(hx, ix + 1); lz = Math.Min(lz, iz); hz = Math.Max(hz, iz + 1); }
                var opts = new List<(int Area, bool X, int At)>();
                if (lx > a0) opts.Add(((lx - a0) * (b1 - b0), true, lx));
                if (hx < a1) opts.Add(((a1 - hx) * (b1 - b0), true, hx));
                if (lz > b0) opts.Add(((lz - b0) * (a1 - a0), false, lz));
                if (hz < b1) opts.Add(((b1 - hz) * (a1 - a0), false, hz));
                if (opts.Count > 0) { var o = opts.MaxBy(o => o.Area); if (o.X) cutX = o.At; else cutZ = o.At; }
                else if (a1 - a0 >= b1 - b0) cutX = (a0 + a1) / 2; else cutZ = (b0 + b1) / 2;
            }
            int me = split.Count; split.Add(default);
            if (cutX >= 0)
            {
                int lo = Part(a0, cutX, b0, b1), hi = Part(cutX, a1, b0, b1);
                split[me] = (lo, hi, 1f, 0f, (float)Wx(cutX));
            }
            else
            {
                int lo = Part(a0, a1, b0, cutZ), hi = Part(a0, a1, cutZ, b1);
                split[me] = (lo, hi, 0f, 1f, (float)Wz(cutZ));
            }
            return me;
        }
        int root = Part(0, n, 0, n);
        if (rects.Count == 0) throw new InvalidOperationException("the props cover the whole terrain");
        if (split.Count == 0) split.Add((root, root, 1f, 0f, (float)Wx(n / 2)));   // one free rectangle: a node all the same

        var owner = new int[n * n];
        Array.Fill(owner, -1);
        for (int r = 0; r < rects.Count; r++)
        {
            var (a0, a1, b0, b1) = rects[r];
            for (int iz = b0; iz < b1; iz++) for (int ix = a0; ix < a1; ix++) owner[iz * n + ix] = r;
        }
        // a blocked leaf points at a free neighbour (a point inside a prop still has a component)
        int NearComp((int X0, int X1, int Z0, int Z1) b)
        {
            for (int iz = b.Z0 - 1; iz <= b.Z1; iz++)
                for (int ix = b.X0 - 1; ix <= b.X1; ix++)
                    if (ix >= 0 && iz >= 0 && ix < n && iz < n && owner[iz * n + ix] >= 0) return owner[iz * n + ix];
            return 0;
        }
        for (int i = 0; i < split.Count; i++)
        {
            var s = split[i];
            int Fix(int c) => c <= Marker ? -2 - NearComp(blockedLeaves[Marker - c]) : c;
            split[i] = (Fix(s.C0), Fix(s.C1), s.A, s.B, s.C);
        }

        // components: corners clockwise in (x, z), one per edge PIECE, naming the neighbour across it
        var vid = new Dictionary<(int, int), int>();
        var verts = new List<(int X, int Z)>();
        int V(int ix, int iz) { if (!vid.TryGetValue((ix, iz), out var v)) { v = verts.Count; vid[(ix, iz)] = v; verts.Add((ix, iz)); } return v; }
        int Own(int ix, int iz) => ix >= 0 && iz >= 0 && ix < n && iz < n ? owner[iz * n + ix] : -1;
        var corners = new List<(short Comp, short Vert)>();
        var comps = new List<(int FirstCorner, int Count, int FirstHt)>();
        var htrees = new List<(short C0, short C1, float A, float B, float C)>();
        var planes = new List<(float A, float B, float C)>();
        var nAcc = new Dictionary<int, (double X, double Z)>();
        foreach (var (a0, a1, b0, b1) in rects)
        {
            int first = corners.Count;
            var ring = new List<(int Vx, int Vz, int Nb)>();
            void Run(IEnumerable<int> steps, Func<int, int> nb, Func<int, (int, int)> start)
            {
                int prev = int.MinValue;
                foreach (var t in steps) { int c = nb(t); if (c != prev) { var (vx, vz) = start(t); ring.Add((vx, vz, c)); prev = c; } }
            }
            Run(Enumerable.Range(b0, b1 - b0), iz => Own(a0 - 1, iz), iz => (a0, iz));                       // west, +z
            Run(Enumerable.Range(a0, a1 - a0), ix => Own(ix, b1), ix => (ix, b1));                            // north, +x
            Run(Enumerable.Range(b0, b1 - b0).Reverse(), iz => Own(a1, iz), iz => (a1, iz + 1));              // east, -z
            Run(Enumerable.Range(a0, a1 - a0).Reverse(), ix => Own(ix, b0 - 1), ix => (ix + 1, b0));          // south, -x
            if (ring.Count > 255) throw new InvalidOperationException("a navmesh area has more than 255 edges");
            for (int j = 0; j < ring.Count; j++)
            {
                var (vx, vz, nb) = ring[j];
                var (ux, uz, _) = ring[(j + 1) % ring.Count];
                int va = V(vx, vz), vb = V(ux, uz);
                corners.Add(((short)nb, (short)va));
                double dx = Wx(ux) - Wx(vx), dz = Wz(uz) - Wz(vz), L = Math.Sqrt(dx * dx + dz * dz);
                if (L == 0) L = 1;
                foreach (var v in new[] { va, vb })
                {
                    var acc = nAcc.GetValueOrDefault(v);
                    nAcc[v] = (acc.X + dz / L, acc.Z - dx / L);
                }
            }
            // its height tree over its cells, children relative to its first node
            int rootHt = htrees.Count;
            int Node(int c0, int c1, int r0, int r1)
            {
                int me = htrees.Count; htrees.Add(default);
                if (c1 - c0 == 1 && r1 - r0 == 1)
                {
                    int ix = c0, iz = r0;
                    double[] pa = [Wx(ix), Wy(ix, iz), Wz(iz)], pb = [Wx(ix + 1), Wy(ix + 1, iz), Wz(iz)];
                    double[] pc = [Wx(ix), Wy(ix, iz + 1), Wz(iz + 1)], pe = [Wx(ix + 1), Wy(ix + 1, iz + 1), Wz(iz + 1)];
                    int p0 = planes.Count;
                    planes.Add(Plane(pa, pb, pc)); planes.Add(Plane(pb, pe, pc));
                    htrees[me] = ((short)(-1 - p0), (short)(-1 - (p0 + 1)), (float)(1.0 / cw), (float)(1.0 / cd), (float)(1.0 + Wx(ix) / cw + Wz(iz) / cd));
                }
                else if (c1 - c0 >= r1 - r0)
                {
                    int mid = (c0 + c1) / 2; int lo = Node(c0, mid, r0, r1), hi = Node(mid, c1, r0, r1);
                    htrees[me] = ((short)lo, (short)hi, 1f, 0f, (float)Wx(mid));
                }
                else
                {
                    int mid = (r0 + r1) / 2; int lo = Node(c0, c1, r0, mid), hi = Node(c0, c1, mid, r1);
                    htrees[me] = ((short)lo, (short)hi, 0f, 1f, (float)Wz(mid));
                }
                return me - rootHt;
            }
            Node(a0, a1, b0, b1);
            comps.Add((first, ring.Count, rootHt));
        }

        var body = new List<byte>();
        void I16(int v) { body.Add((byte)v); body.Add((byte)(v >> 8)); }
        void I32(int v) { I16(v & 0xFFFF); I16((v >> 16) & 0xFFFF); }
        void F(double v) => I32(BitConverter.SingleToInt32Bits((float)v));
        // counts: splitTree heightTree plane component graph node vertex link exitDist corner subNode obstId obst, pad
        int[] counts = [split.Count, htrees.Count, planes.Count, comps.Count, 1, 0, verts.Count, 0, 0, corners.Count, 0, 0, 0];
        if (counts.Any(c => c > short.MaxValue)) throw new InvalidOperationException("the navmesh is too big for PF4's 16-bit counts");
        foreach (var c in counts) I16(c);
        I16(0);
        foreach (var s in split) { I16(s.C0); I16(s.C1); F(s.A); F(s.B); F(s.C); }
        foreach (var s in htrees) { I16(s.C0); I16(s.C1); F(s.A); F(s.B); F(s.C); }
        foreach (var p in planes) { F(p.A); F(p.B); F(p.C); }
        foreach (var (fc, cnt, fh) in comps)
        {
            body.Add((byte)cnt); body.Add(0); body.Add(0); body.Add(0); I32(0);   // corners, subNodes, obstIds, pad, ptr
            I16(0); I16(fc); I16(0); I16(0); I16(fh); I16(0); I32(0);             // graph, firstCorner, firstSubNode, firstObstId, firstHeightTree, pad, ptr
        }
        double ymin = hv.Min(), ymax = hv.Max();
        I16(0); I16(verts.Count); I16(comps.Count); I16(0); I16(0); I16(0); I16(0); I16(0);       // nodes vertices components exits entrances firstNode firstVertex firstComponent
        I16(0); I16(0); I16(htrees.Count); I16(planes.Count); I32(0);                            // firstExitDist splitTree heightTree equations walkable
        F(x0); F(ymin - 600); F(z0); F(x0 + w); F(ymax + 600); F(z0 + d);
        for (int v = 0; v < verts.Count; v++)
        {
            var (ix, iz) = verts[v];
            var acc = nAcc.GetValueOrDefault(v); double L = Math.Sqrt(acc.X * acc.X + acc.Z * acc.Z);
            F(Wx(ix)); F(Wz(iz)); F(Wy(ix, iz)); F(L > 1e-6 ? acc.X / L : 0); F(L > 1e-6 ? acc.Z / L : 0);
        }
        foreach (var (comp, vert) in corners) { I16(comp); I16(vert); I32(0); }
        while ((body.Count + 4) % 16 != 0) body.Add(0);
        var section = new byte[4 + body.Count];
        LE32.PutU(section, 0, (uint)(body.Count + 8));
        body.CopyTo(section, 4);
        return new Result(section, comps.Count, corners.Count, holes);
    }

    static (float A, float B, float C) Plane(double[] p, double[] q, double[] r)
    {
        double x1 = p[0], y1 = p[1], z1 = p[2], x2 = q[0], y2 = q[1], z2 = q[2], x3 = r[0], y3 = r[1], z3 = r[2];
        double det = (x2 - x1) * (z3 - z1) - (x3 - x1) * (z2 - z1);
        if (Math.Abs(det) < 1e-9) return (0, 0, (float)y1);
        double a = ((y2 - y1) * (z3 - z1) - (y3 - y1) * (z2 - z1)) / det;
        double b = ((x2 - x1) * (y3 - y1) - (x3 - x1) * (y2 - y1)) / det;
        return ((float)a, (float)b, (float)(y1 - a * x1 - b * z1));
    }
}
