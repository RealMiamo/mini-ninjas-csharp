using System.Buffers.Binary;
using System.Numerics;

namespace MiniNinjas.Mods;

/// <summary>
/// A ninja whose two sides each have their own half of the picture (the author 2026-12-23: "for all ninjas can we make a non mirrored
/// texture version? for mod studio").
/// </summary>
/// <remarks>
/// ⚠ ONLY A TEST (the author 2026-12-23: "non mirrored version is only a test", "needs more cooking ... it needs to be made for making hand
/// drawn art on top"): not in a release. A release build (<c>-p:ShipBuild=true</c>) reads no <c>changes.unmirror</c> and the studio
/// offers no Non-mirrored box.
/// </remarks>
/// <remarks>
/// THE GAME'S PICTURES ARE MIRRORED: a ninja's left and right half are drawn from the same places on their picture (84 to 100 %
/// of it, measured on the six ninjas and the Master), so what is painted on one side is on the other too, turned over. Writing
/// that reads well on their left reads backwards on their right: the left's triangles lie on the picture the way they lie on the
/// screen, the right's the other way round (measured in C01 and C02, 2026-12-23, as Mod Studio draws them, which is as the game
/// does).
/// <para>
/// THE SHEET: the picture keeps the size the level has room for (<see cref="Tex.PlanDxt1"/>), so it is cut in two. The TOP half
/// is their LEFT (+x: every skeleton's LEFT_ bones are there), laid out as the game's picture is; the BOTTOM half is their RIGHT,
/// the game's picture turned over left to right, so that what is painted there reads the right way on their right. Each side has
/// half the height of detail it had. A picture painted for the game (a reskin of before) is made into a sheet by putting it in
/// both halves (<see cref="Sheet"/>), and looks just as it did.
/// </para>
/// <para>
/// THE MODEL: every mesh drawn with the picture, in every level. Each triangle is on the side its middle is on; a point that
/// triangles of both sides use (down the middle of the chest, over the top of the head) is made twice, the second for their
/// right. Only the points' places on the picture change, the triangle lists (they name the second points) and how many points
/// a mesh has. Things of 40-byte points drawn with it (Hiro's head ribbon, his see-through copy) are not cut: they take the top.
/// The second picture of the name, where they SHINE, is laid out as the sheet is, from the level's own.
/// </para>
/// </remarks>
public static class Unmirror
{
    /// <summary>Goes up whenever a level would come out different (the compile cache is keyed on it).</summary>
    public const int Version = 1;

    /// <summary>A mod's name for a ninja (<c>changes.unmirror</c>) -> their reskin slot (<see cref="ModCompiler.SlotTex"/>).</summary>
    public static readonly Dictionary<string, string> Slots = new(StringComparer.Ordinal)
    {
        ["hiro"] = "Hiro", ["futo"] = "Futo", ["suzume"] = "Suzume", ["tora"] = "Tora",
        ["kunoichi"] = "Kunoichi", ["shun"] = "Shun", ["master"] = "Master",
    };

    /// <summary>The ninja a reskin slot is the body of, or null.</summary>
    public static string? WhoOf(string slot) => Slots.FirstOrDefault(kv => kv.Value == slot).Key;

    // ── the sheet ───────────────────────────────────────────────────────────────────────────

    /// <summary>Where a place on the game's picture is on the sheet: for their left (the top) or their right (the bottom, turned over).</summary>
    public static Vector2 Place(Vector2 uv, bool right) => right ? new(1 - uv.X, 0.5f + uv.Y * 0.5f) : new(uv.X, uv.Y * 0.5f);

    /// <summary>The game's picture, or one painted like it, as a sheet: twice as tall, the top as it is, the bottom turned over.</summary>
    public static Rgba Sheet(Rgba game)
    {
        int w = game.Width, h = game.Height;
        var s = new Rgba(w, h * 2);
        for (int y = 0; y < h; y++)
        {
            game.Pixels.AsSpan(y * w * 4, w * 4).CopyTo(s.Pixels.AsSpan(y * w * 4));
            for (int x = 0; x < w; x++)
                game.Pixels.AsSpan((y * w + x) * 4, 4).CopyTo(s.Pixels.AsSpan(((h + y) * w + w - 1 - x) * 4));
        }
        return s;
    }

    /// <summary>The way back: the top half (their left) as a picture for the game. What their right had of its own is gone.</summary>
    public static Rgba Top(Rgba sheet)
    {
        int w = sheet.Width, h = Math.Max(1, sheet.Height / 2);
        var t = new Rgba(w, h);
        sheet.Pixels.AsSpan(0, w * h * 4).CopyTo(t.Pixels);
        return t;
    }

    /// <summary>
    /// Is a picture of <paramref name="w"/> x <paramref name="h"/> laid out as a sheet (its sides twice as tall as the game's
    /// <paramref name="gameW"/> x <paramref name="gameH"/>), rather than as the game's picture?
    /// </summary>
    public static bool IsSheet(int w, int h, int gameW, int gameH)
    {
        if (w <= 0 || h <= 0 || gameW <= 0 || gameH <= 0) return false;
        double r = w / (double)h, game = gameW / (double)gameH, sheet = game / 2;
        return Math.Abs(Math.Log(r / sheet)) < Math.Abs(Math.Log(r / game));
    }

    // ── a mesh, cut down the middle ─────────────────────────────────────────────────────────

    /// <summary>
    /// A mesh cut down the middle: for every point it ends with, the point it is made from (the first ones are the mesh's own, in
    /// order; then the second copies) and whether it is on their right; its triangles, naming those points.
    /// </summary>
    public sealed record Cut(int[] From, bool[] Right, int[] Tris, int Doubled);

    /// <param name="left">Which way their left is.</param>
    /// <param name="middle">A place down their middle.</param>
    public static Cut Split(IReadOnlyList<Vector3> pos, IReadOnlyList<int> tris, Vector3 left, Vector3 middle)
    {
        int n = pos.Count, nt = tris.Count / 3;
        var right = new bool[nt];
        var used = new byte[n];                     // 1: by a triangle on their left, 2: on their right
        for (int t = 0; t < nt; t++)
        {
            int a = tris[t * 3], b = tris[t * 3 + 1], c = tris[t * 3 + 2];
            if ((uint)a >= n || (uint)b >= n || (uint)c >= n) continue;
            bool r = Vector3.Dot((pos[a] + pos[b] + pos[c]) / 3 - middle, left) < 0;
            right[t] = r;
            byte bit = r ? (byte)2 : (byte)1;
            used[a] |= bit; used[b] |= bit; used[c] |= bit;
        }
        var from = new List<int>(n + n / 16);
        var side = new List<bool>(n + n / 16);
        var twin = new int[n];
        for (int i = 0; i < n; i++) { from.Add(i); side.Add(used[i] == 2); twin[i] = i; }
        for (int i = 0; i < n; i++)
            if (used[i] == 3) { twin[i] = from.Count; from.Add(i); side.Add(true); }
        var outT = new int[tris.Count];
        for (int k = 0; k < tris.Count; k++)
        {
            int v = tris[k], t = k / 3;
            outT[k] = t < nt && right[t] && (uint)v < n ? twin[v] : v;
        }
        return new Cut([.. from], [.. side], outT, from.Count - n);
    }

    // ── a level ─────────────────────────────────────────────────────────────────────────────

    sealed record Mesh(int Root, int Sidecar, int Vertex, int Index, int Count, bool Ours);

    /// <summary>The chunks of a level's .prm that change when the picture called <paramref name="picture"/> is a sheet (none: no such picture here).</summary>
    public static ChunkEdit[] Patch(byte[] prm, byte[] mat, byte[] tex, string picture, Action<string>? log = null)
    {
        var ents = MaterialSplit.TexEntries(tex);
        int at = ents.FindIndex(e => e.Name == picture);
        if (at < 0) return [];
        uint txid = ents[at].Txid;
        var p = new Character.Chunks(prm);

        // every mesh of every model in the level, and whether it is drawn with the picture
        var meshes = new List<Mesh>();
        var drawnWith = new Dictionary<int, uint?>();
        for (int root = 0; root < p.Count; root++)
        {
            if (p.Size(root) != 64 || p.U(root, 0) != 0x00070100) continue;
            int n = p.I(root, 5), list = p.I(root, 6);
            if (n <= 0 || n > 400 || !p.Has(list, n * 4)) continue;
            for (int j = 0; j < n; j++)
            {
                int o = p.I(list, j);
                if (o <= 0 || !p.Has(o, 64) || p.U(o, 0) >> 16 != 8) continue;
                int rec = p.I(o, 10);
                if (rec <= 0 || !p.Has(rec, 4)) continue;
                int side = p.I(rec, 0);
                if (!p.Has(side, 16)) continue;
                int m = (int)(p.U(o, 4) >> 16);
                if (!drawnWith.TryGetValue(m, out var d)) drawnWith[m] = d = MaterialSplit.MatDiffuseTxid(mat, m);
                meshes.Add(new Mesh(root, side, p.I(side, 1), p.I(side, 3), p.I(side, 0), d == txid));
            }
        }
        var ours = meshes.Where(m => m.Ours).ToList();
        if (ours.Count == 0) return [];
        // (a chunk that something else is drawn from as well is left as it is)
        var others = meshes.Where(m => !m.Ours).SelectMany(m => new[] { m.Vertex, m.Index }).ToHashSet();

        // the pieces: meshes that share points or triangles go together (near and far away, with a hat and without)
        var parent = new Dictionary<int, int>();
        int Find(int x) { while (parent.TryGetValue(x, out var q) && q != x) x = parent[x] = parent.GetValueOrDefault(q, q); return x; }
        void Join(int a, int b) { parent.TryAdd(a, a); parent.TryAdd(b, b); a = Find(a); b = Find(b); if (a != b) parent[a] = b; }
        foreach (var m in ours) Join(m.Vertex, -1 - m.Index);

        var outp = new SortedDictionary<int, byte[]>();
        int cut = 0, top = 0, doubled = 0;
        foreach (var piece in ours.GroupBy(m => Find(m.Vertex)))
        {
            var all = piece.ToList();
            var verts = all.Select(m => m.Vertex).Distinct().ToList();
            var lists = all.Select(m => m.Index).Distinct().ToList();
            if (verts.Concat(lists).Any(others.Contains)) { log?.Invoke($"model {all[0].Root}: drawn with something else as well, left as it is"); continue; }
            int count = all[0].Count;
            if (count <= 0 || all.Any(m => m.Count != count) || verts.Any(v => !p.Has(v, count * 40)) || lists.Any(i => !p.Has(i, 4)))
            { log?.Invoke($"model {all[0].Root}: its meshes don't agree, left as it is"); continue; }
            bool full = verts.All(v => p.Size(v) >= count * 52), stiff = verts.All(v => p.Size(v) < count * 52);
            if (!full && !stiff) { log?.Invoke($"model {all[0].Root}: points of two sizes, left as it is"); continue; }

            if (stiff)
            {
                // a thing that stands as it is (or the game's cloth moves): the top half, uncut
                foreach (int v in verts)
                {
                    var d = p.Data(v).ToArray();
                    for (int i = 0; i < count; i++)
                    {
                        var w = d.AsSpan(i * 40 + 24);
                        BinaryPrimitives.WriteSingleLittleEndian(w, BinaryPrimitives.ReadSingleLittleEndian(w) * 0.5f);
                    }
                    outp[v] = d;
                }
                top++;
                continue;
            }

            // the triangles of every list, one after another, cut as one (a point is doubled for all of them alike)
            var tris = new List<int>();
            var spans = new List<(int List, int From, int Count, ushort Head)>();
            foreach (int ix in lists)
            {
                var d = p.Data(ix);
                int k = Math.Min(BinaryPrimitives.ReadUInt16LittleEndian(d[2..]), (d.Length - 4) / 2);
                spans.Add((ix, tris.Count, k, BinaryPrimitives.ReadUInt16LittleEndian(d)));
                for (int i = 0; i < k; i++) tris.Add(BinaryPrimitives.ReadUInt16LittleEndian(d[(4 + i * 2)..]));
            }
            var first = p.Data(verts[0]);
            var pos = new Vector3[count];
            for (int i = 0; i < count; i++)
                pos[i] = new(F(first, i * 52), F(first, i * 52 + 4), F(first, i * 52 + 8));
            var (left, middle) = Sides(prm, mat, all[0].Root);
            var c = Split(pos, tris, left, middle);
            if (c.From.Length > 0xffff) { log?.Invoke($"model {all[0].Root}: too many points once cut, left as it is"); continue; }

            foreach (int v in verts)
            {
                var d = p.Data(v);
                var nd = new byte[c.From.Length * 52];
                for (int i = 0; i < c.From.Length; i++)
                {
                    var s = d.Slice(c.From[i] * 52, 52);
                    s.CopyTo(nd.AsSpan(i * 52));
                    var uv = Place(new Vector2(F(s, 36), F(s, 40)), c.Right[i]);
                    BinaryPrimitives.WriteSingleLittleEndian(nd.AsSpan(i * 52 + 36), uv.X);
                    BinaryPrimitives.WriteSingleLittleEndian(nd.AsSpan(i * 52 + 40), uv.Y);
                }
                outp[v] = nd;
            }
            foreach (var (ix, from, k, head) in spans)
                outp[ix] = Prm.BuildIndex(new ArraySegment<int>(c.Tris, from, k), head);
            foreach (var m in all.DistinctBy(m => m.Sidecar))
            {
                var side = p.Data(m.Sidecar).ToArray();
                BinaryPrimitives.WriteInt32LittleEndian(side, c.From.Length);
                BinaryPrimitives.WriteInt32LittleEndian(side.AsSpan(8), c.From.Length);
                outp[m.Sidecar] = side;
            }
            cut++; doubled += c.Doubled;
        }
        if (cut + top > 0) log?.Invoke($"{picture}: {cut} model piece(s) cut down the middle ({doubled} point(s) doubled), {top} on the top half");
        return [.. outp.Select(x => new ChunkEdit(x.Key, x.Value))];
    }

    /// <summary>Which way a model's left is, and a place down its middle: from its arms when it has a skeleton, else +x and 0.</summary>
    static (Vector3 Left, Vector3 Middle) Sides(byte[] prm, byte[] mat, int root)
    {
        try
        {
            if (Character.At(prm, mat, root) is { } ch && ch.Bone("LEFT_UPPER_ARM") is >= 0 and var l && ch.Bone("RIGHT_UPPER_ARM") is >= 0 and var r)
            {
                Vector3 a = ch.Bones[l].World.Translation, b = ch.Bones[r].World.Translation;
                if ((a - b).Length() > 1e-3f) return (Vector3.Normalize(a - b), (a + b) / 2);
            }
        }
        catch { }
        return (Vector3.UnitX, Vector3.Zero);
    }

    /// <summary>
    /// The level's pictures of the name, laid out as the sheet: where they shine (always), and their colours when the mod brings
    /// none of its own (<paramref name="colours"/>).
    /// </summary>
    public static List<Edit> Pictures(byte[] tex, string picture, bool colours)
    {
        var edits = new List<Edit>();
        // (counted as Tex.PlanDxt1 counts them)
        var same = Tex.Parse(tex).Where(e => e.Name.Contains(picture, StringComparison.Ordinal) && e.Format == "DXT1").ToList();
        var ents = MaterialSplit.TexEntries(tex);
        for (int nth = colours ? 0 : 1; nth < Math.Min(2, same.Count); nth++)
        {
            int px = same[nth].PixelStart;
            int k = ents.FindIndex(e => px > e.Start && px < e.Start + e.Size);
            if (k < 0 || Potions.Decode(tex.AsSpan(ents[k].Start, Math.Min(ents[k].Size, tex.Length - ents[k].Start))) is not { } game) continue;
            var (ed, _, _) = Tex.PlanDxt1(tex, picture, Sheet(game), null, nth);
            edits.AddRange(ed);
        }
        return edits;
    }

    static float F(ReadOnlySpan<byte> b, int o) => BinaryPrimitives.ReadSingleLittleEndian(b[o..]);
}
