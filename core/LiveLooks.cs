using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;

namespace MiniNinjas.Mods;

/// <summary>
/// The Inventory changed while the game runs: what the overlay has to draw and paint instead, worked out from what the
/// last Launch put in the level files (<c>delivered</c>) and what is wanted now (<c>wanted</c>).
/// Nothing is reloaded and no file of the game changes (the author 2026-12-13: "i dont want it too reload at all").
/// </summary>
/// <remarks>
/// <b>Models:</b> every mesh (64-byte kind-8 chunk -> record -> sidecar: vertex count, vertex chunk, count, index chunk)
/// whose vertices or triangles differ becomes a <see cref="LiveLooksFile.Mesh"/>, keyed by the start of what the game
/// loaded. ⚠ KEYED BY ALL OF IT, AND ITS SIZES: a model's versions (Hiro's body: 990 and 700 points; with and without the
/// hat) begin with the very same points and triangles -- keyed by those alone the far one stood for both and the body
/// seen up close never changed, and with a look on, one version's body went on another (2026-12-13). ⚠ FAST BECAUSE NOTHING IS UNPACKED: a mod's model is whole chunks (<see cref="Ovr.Chunks"/>), so
/// the new pieces come straight out of them; where each piece of a level is, and the keys of the shipped ones, are read
/// once and remembered (cache/live/prm); the shipped pieces a Launch changed are read once a game (<see cref="Warm"/>),
/// for when they are wanted back.
/// <para>
/// <b>Pictures:</b> a level's .TEX keeps each picture as mips, each a 4-byte size and its bytes; a mod's edits are
/// whole mips. Each picture name is worked out once (they are the same picture in every level). The pictures the
/// overlay holds on to (<see cref="LiveLooksFile.Data.Watch"/>) are every picture the Inventory can change, as the
/// game loaded them; where each level's .TEX keeps them is learnt once and remembered (cache/live/tex).
/// </para>
/// </remarks>
public static class LiveLooks
{
    /// <summary>The overlay's file, beside the game: written whole, then put in place.</summary>
    public static void Write(string gameRoot, LiveLooksFile.Data data)
    {
        var path = Path.Combine(gameRoot, LiveLooksFile.Name);
        File.WriteAllBytes(path + ".part", LiveLooksFile.Write(data));
        File.Move(path + ".part", path, true);
    }

    /// <summary>A Launch: nothing of the last game's changes stays, nor anything an older launcher left for a reload.</summary>
    public static void Clear(string gameRoot, Action<string>? log = null)
    {
        foreach (var f in new[] { LiveLooksFile.Name, "overlay_live.txt", "overlay_live_level.txt" })
            try { File.Delete(Path.Combine(gameRoot, f)); } catch (Exception e) { log?.Invoke($"{f}: {e.Message}"); }
        var dir = Path.Combine(gameRoot, "live");
        if (Directory.Exists(dir)) try { Directory.Delete(dir, true); } catch (Exception e) { log?.Invoke("live: " + e.Message); }
        _shipped.Clear();
        _shippedPics.Clear();
    }

    static readonly int[] Strides = [52, 40, 36, 32, 28, 24];

    // ── marks: no two pieces the game holds are the same ─────────────────────────────────────

    /// <summary>
    /// Goes up when <see cref="Mark"/> marks otherwise: every level a mod changes a model in is then written again.
    /// </summary>
    public const int MarkVersion = 1;

    /// <summary>
    /// What a Launch does to every piece a mod changes (<see cref="MarkPrm"/>), and what <see cref="Build"/> does to work
    /// out what the game holds: the piece's own number in the last bits of its first point.
    /// </summary>
    /// <remarks>
    /// ⚠ THE GAME CAN HOLD TWO PIECES THAT ARE THE VERY SAME, and the overlay knows a piece only by what it holds. A look
    /// hides a ninja's hat by zeroing it, near and far version alike; it puts one model on two versions that count their
    /// bones alike. Back from the villager, Hiro's near pieces were drawn where his far ones were -- with the near ones'
    /// bone numbers on the far ones' bones: bits of him flew about (the author 2026-12-13, "hiro has some artifacts"). Marked,
    /// no two are alike. Nobody can see it: for 52-byte points (a ninja's: three weights at 12) the last 8 bits of each
    /// weight, a millionth; for the others the last 3 bits of where the point is.
    /// </remarks>
    /// <param name="entry">The level's .prm, as its zip names it (the same piece number in two levels is marked apart).</param>
    public static void Mark(Span<byte> vertices, int count, int chunk, string entry)
    {
        if (count <= 0) return;
        int stride = vertices.Length / count;
        if (stride < 12) return;
        static float F(Span<byte> b, int o) => BinaryPrimitives.ReadSingleLittleEndian(b[o..]);
        byte salt = (byte)LiveLooksFile.Fnv(Encoding.UTF8.GetBytes(entry.ToLowerInvariant()));
        if (stride == 52 && F(vertices, 12) is >= 0 and <= 1 && F(vertices, 16) is >= 0 and <= 1 && F(vertices, 20) is >= 0 and <= 1)
        {
            vertices[12] = (byte)chunk;
            vertices[16] = (byte)(chunk >> 8);
            vertices[20] = (byte)((chunk >> 16) ^ salt);
            return;
        }
        if (!float.IsFinite(F(vertices, 0)) || !float.IsFinite(F(vertices, 4)) || !float.IsFinite(F(vertices, 8))) return;
        vertices[0] = (byte)(vertices[0] & ~7 | chunk & 7);
        vertices[4] = (byte)(vertices[4] & ~7 | chunk >> 3 & 7);
        vertices[8] = (byte)(vertices[8] & ~7 | (chunk >> 6 ^ salt) & 7);
    }

    /// <summary>A Launch's .prm: every piece whose points <paramref name="edits"/> changes, marked (<see cref="Mark"/>).</summary>
    public static void MarkPrm(byte[] prm, ChunkEdit[] edits, string entry)
    {
        var edited = edits.Select(e => e.Chunk).ToHashSet();
        var c = new Character.Chunks(prm);
        var done = new HashSet<int>();
        for (int i = 0; i < c.Count; i++)
        {
            if (c.Size(i) != 64 || c.U(i, 0) >> 16 != 8) continue;
            int rec = c.I(i, 10);
            if (!c.Has(rec, 4)) continue;
            int side = c.I(rec, 0);
            if (!c.Has(side, 16)) continue;
            int n = c.I(side, 0), vc = c.I(side, 1);
            if (n <= 0 || !edited.Contains(vc) || !c.Has(vc, 12) || !done.Add(vc)) continue;
            Mark(prm.AsSpan(c.Offset(vc), c.Size(vc)), n, vc, entry);
        }
    }

    // the game's own pieces and pictures, as shipped: read once a game (Warm), or the first time one is wanted back
    static readonly ConcurrentDictionary<(string Archive, int Chunk), byte[]> _shipped = new();
    static readonly ConcurrentDictionary<(string Archive, int Start), byte[]> _shippedPics = new();

    /// <param name="later">How many of the changes cannot be made in the running game (the next Launch makes them).</param>
    public static LiveLooksFile.Data Build(string pristineRoot, IEnumerable<string> levelArchives, Composed delivered, Composed wanted,
                                           IEnumerable<string> watchNames, string cacheDir, out int later, Action<string>? log = null)
    {
        var data = new LiveLooksFile.Data();
        int notNow = 0;
        void Later(string why) { Interlocked.Increment(ref notNow); log?.Invoke(why); }
        var d = delivered.ByArchive();
        var w = wanted.ByArchive();
        var archives = d.Keys.Union(w.Keys, StringComparer.OrdinalIgnoreCase)
                        .Where(a => a.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToList();

        // ── models ──
        var meshes = new ConcurrentDictionary<(ulong, ulong, int, int), LiveLooksFile.Mesh>();
        Parallel.ForEach(archives, a =>
        {
            try { Meshes(pristineRoot, a, cacheDir, d.GetValueOrDefault(a), w.GetValueOrDefault(a), meshes, Later, log); }
            catch (Exception e) { Later($"  {a}: the models could not be worked out ({e.Message})"); }
        });
        data.Meshes.AddRange(meshes.Values);

        // ── pictures ──
        Pictures(pristineRoot, archives, [.. levelArchives], d, w, [.. watchNames], cacheDir, data, Later, log);
        later = notNow;
        return data;
    }

    /// <summary>
    /// Right after a Launch, off the game's way: where every level's pieces are (read once ever), and the shipped pieces
    /// and pictures this Launch changed (so that taking a look off again is as quick as putting one on).
    /// </summary>
    public static void Warm(string root, IEnumerable<string> levelArchives, Composed delivered, string cacheDir, Action<string>? log = null)
    {
        var d = delivered.ByArchive();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int pieces = 0, pictures = 0;
        Parallel.ForEach(levelArchives.Where(a => a.Contains("/Locations/", StringComparison.OrdinalIgnoreCase)),
                         new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, a =>
        {
            try
            {
                var items = d.GetValueOrDefault(a);
                byte[]? prm = null;
                if (PrmMap(root, a, cacheDir, log, b => prm = b) is not null && EntryOf(items, ".prm") is { } pe && items![pe] is { Chunks: { Length: > 0 } ch })
                {
                    prm ??= ReadEntry(Path.Combine(root, a), pe);
                    if (prm is not null)
                    {
                        var c = new Character.Chunks(prm);
                        foreach (var e in ch)
                            if (c.Has(e.Chunk, 0) && _shipped.TryAdd((a, e.Chunk), c.Data(e.Chunk).ToArray())) Interlocked.Increment(ref pieces);
                    }
                }
                if (EntryOf(items, ".tex") is { } te && items![te] is { Edits: { Length: > 0 } edits } && TexTable(root, a, cacheDir, log) is { } table)
                {
                    byte[]? tex = null;
                    foreach (var pic in table)
                    {
                        if (!edits.Any(e => e.In is null && e.Offset >= pic.Start && e.Offset < pic.End)) continue;
                        tex ??= ReadEntry(Path.Combine(root, a), te);
                        if (tex is null) break;
                        if (_shippedPics.TryAdd((a, pic.Start), tex.AsSpan(pic.Start, pic.End - pic.Start).ToArray())) Interlocked.Increment(ref pictures);
                    }
                }
            }
            catch (Exception e) { log?.Invoke($"  {a}: not read ahead ({e.Message})"); }
        });
        log?.Invoke($"live: read ahead -- {pieces} shipped piece(s), {pictures} shipped picture(s) ({sw.ElapsedMilliseconds} ms)");
    }

    static string? EntryOf(Dictionary<string, Ovr>? items, string ext) =>
        items?.Keys.FirstOrDefault(k => k.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

    static byte[]? ReadEntry(string zip, string? entry = null, string? ext = null)
    {
        if (!File.Exists(zip)) return null;
        using var fs = new FileStream(zip, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var all = Zip.Read(fs);
        var e = all.FirstOrDefault(x => entry is not null ? x.Name.Equals(entry, StringComparison.OrdinalIgnoreCase)
                                                          : x.Name.EndsWith(ext!, StringComparison.OrdinalIgnoreCase));
        return e is null ? null : Zip.ReadEntry(fs, e);
    }

    static int I(byte[] b, int word) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(word * 4));

    // ── models ─────────────────────────────────────────────────────────────────────────────

    /// <summary>One piece of a level as shipped: its sidecar, chunks, sizes and keys.</summary>
    sealed record Piece(int Side, int Vc, int Ic, int N, int Numbers, int Stride, ulong Vk, ulong Ik);

    /// <summary>Where a level's pieces are (read once, then remembered beside the launcher's cache).</summary>
    /// <param name="read">Given the shipped .prm when it had to be read for this.</param>
    static List<Piece>? PrmMap(string root, string a, string cacheDir, Action<string>? log, Action<byte[]>? read = null)
    {
        var src = Path.Combine(root, a);
        if (!File.Exists(src)) return null;
        var fi = new FileInfo(src);
        var stamp = $"v2|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";      // v2: keys over all of a piece
        var dir = Path.Combine(cacheDir, "live", "prm");
        var file = Path.Combine(dir, a.Replace('/', '_').Replace('\\', '_') + ".txt");
        try
        {
            if (File.Exists(file))
            {
                var lines = File.ReadAllLines(file);
                if (lines.Length > 0 && lines[0] == stamp) return [.. lines.Skip(1).Select(ParsePiece).OfType<Piece>()];
            }
        }
        catch { }
        var prm = ReadEntry(src, ext: ".prm");
        if (prm is null) return null;
        read?.Invoke(prm);
        var c = new Character.Chunks(prm);
        var outp = new List<Piece>();
        var sides = new HashSet<int>();
        for (int i = 0; i < c.Count; i++)
        {
            if (c.Size(i) != 64 || c.U(i, 0) >> 16 != 8) continue;
            int rec = c.I(i, 10);
            if (!c.Has(rec, 4)) continue;
            int side = c.I(rec, 0);
            if (!c.Has(side, 16) || !sides.Add(side)) continue;
            int n = c.I(side, 0), vc = c.I(side, 1), ic = c.I(side, 3);
            if (n <= 0 || !c.Has(vc, 1) || !c.Has(ic, 4)) continue;
            var dv = c.Data(vc); var di = c.Data(ic);
            int stride = dv.Length / n;
            if (Array.IndexOf(Strides, stride) < 0) continue;
            int dc = BinaryPrimitives.ReadUInt16LittleEndian(di[2..]);
            if (di.Length < 4 + dc * 2) continue;
            outp.Add(new Piece(side, vc, ic, n, dc, stride, LiveLooksFile.VertexKey(dv, stride, n), LiveLooksFile.IndexKey(di[4..], dc)));
        }
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllLines(file, [stamp, .. outp.Select(p => $"{p.Side}|{p.Vc}|{p.Ic}|{p.N}|{p.Numbers}|{p.Stride}|{p.Vk:x16}|{p.Ik:x16}")], new UTF8Encoding(false));
        }
        catch { }
        log?.Invoke($"  read where {a}'s pieces are ({outp.Count})");
        return outp;
    }

    static Piece? ParsePiece(string line)
    {
        var p = line.Split('|');
        if (p.Length != 8) return null;
        try
        {
            return new Piece(int.Parse(p[0]), int.Parse(p[1]), int.Parse(p[2]), int.Parse(p[3]), int.Parse(p[4]), int.Parse(p[5]),
                             ulong.Parse(p[6], System.Globalization.NumberStyles.HexNumber), ulong.Parse(p[7], System.Globalization.NumberStyles.HexNumber));
        }
        catch { return null; }
    }

    /// <summary>A mod's model as its chunks (the last word on each).</summary>
    static Dictionary<int, byte[]> ChunksOf(Ovr? o)
    {
        var m = new Dictionary<int, byte[]>();
        foreach (var c in o?.Chunks ?? []) m[c.Chunk] = c.Data;
        return m;
    }

    static void Meshes(string root, string a, string cacheDir, Dictionary<string, Ovr>? d, Dictionary<string, Ovr>? w,
                       ConcurrentDictionary<(ulong, ulong, int, int), LiveLooksFile.Mesh> outp, Action<string> later, Action<string>? log)
    {
        var entry = EntryOf(d, ".prm") ?? EntryOf(w, ".prm");
        if (entry is null) return;
        Ovr? dO = d?.GetValueOrDefault(entry), wO = w?.GetValueOrDefault(entry);
        if (dO?.Hash == wO?.Hash) return;
        if (dO?.Bytes is not null || wO?.Bytes is not null || dO?.Edits is { Length: > 0 } || wO?.Edits is { Length: > 0 })
        { later($"  {a}: a model that is a whole new file -- the next Launch changes it"); return; }
        var dEd = ChunksOf(dO);
        var wEd = ChunksOf(wO);
        var changed = new HashSet<int>();
        foreach (var (c, x) in dEd) if (!wEd.TryGetValue(c, out var y) || !x.AsSpan().SequenceEqual(y)) changed.Add(c);
        foreach (var c in wEd.Keys) if (!dEd.ContainsKey(c)) changed.Add(c);
        if (changed.Count == 0) return;
        if (PrmMap(root, a, cacheDir, log) is not { } map) { later($"  {a}: no models in the game"); return; }
        // ⚠ WHICH PICTURE A MODEL IS DRAWN WITH (its mesh chunk, w4 >> 16) cannot change in the running game: a weapon
        // drawn with its own picture (the hat paddle's wood) gets its shape now and its picture at the next Launch
        static bool IsMesh(byte[]? x) => x is { Length: 64 } && BinaryPrimitives.ReadUInt32LittleEndian(x) >> 16 == 8;
        foreach (int c in changed)
        {
            dEd.TryGetValue(c, out var dm); wEd.TryGetValue(c, out var wm);
            if (!IsMesh(dm) && !IsMesh(wm)) continue;
            if (dm is not null && wm is not null && I(dm, 4) >>> 16 == I(wm, 4) >>> 16) continue;
            later($"  {a}: a model drawn with another picture -- its picture changes at the next Launch");
            break;
        }

        // a shipped piece, read only when one is wanted back and Warm did not keep it
        Character.Chunks? shipped = null;
        byte[]? Shipped(int c)
        {
            if (_shipped.TryGetValue((a, c), out var m)) return m;
            if (shipped is null)
            {
                var b = ReadEntry(Path.Combine(root, a), entry);
                if (b is null) return null;
                shipped = new Character.Chunks(b);
            }
            return shipped.Has(c, 0) ? _shipped[(a, c)] = shipped.Data(c).ToArray() : null;
        }
        byte[]? Get(Dictionary<int, byte[]> ed, int c) => ed.TryGetValue(c, out var x) ? x : Shipped(c);

        int made = 0;
        foreach (var r in map)
        {
            // (a mod could point a sidecar at other chunks: each side's own word on where they are)
            var sD = dEd.GetValueOrDefault(r.Side); var sW = wEd.GetValueOrDefault(r.Side);
            if (sD is { Length: < 16 } || sW is { Length: < 16 }) continue;
            int vcD = sD is null ? r.Vc : I(sD, 1), icD = sD is null ? r.Ic : I(sD, 3);
            int vcW = sW is null ? r.Vc : I(sW, 1), icW = sW is null ? r.Ic : I(sW, 3);
            if (!changed.Contains(r.Side) && !changed.Contains(vcD) && !changed.Contains(icD) && !changed.Contains(vcW) && !changed.Contains(icW)) continue;

            // the game's piece, as the Launch made it
            int n, dc, stride; ulong vk, ik;
            if (sD is null && !dEd.ContainsKey(r.Vc) && !dEd.ContainsKey(r.Ic)) (n, dc, stride, vk, ik) = (r.N, r.Numbers, r.Stride, r.Vk, r.Ik);
            else
            {
                if (Get(dEd, vcD) is not { } dv || Get(dEd, icD) is not { } di || di.Length < 4) continue;
                n = sD is null ? r.N : I(sD, 0);
                if (n <= 0) continue;
                // (as the Launch marked it)
                if (dEd.ContainsKey(vcD) && dv.Length >= 12) { dv = (byte[])dv.Clone(); Mark(dv, n, vcD, entry); }
                stride = dv.Length / n;
                if (Array.IndexOf(Strides, stride) < 0) continue;
                dc = BinaryPrimitives.ReadUInt16LittleEndian(di.AsSpan(2));
                if (di.Length < 4 + dc * 2) continue;
                vk = LiveLooksFile.VertexKey(dv, stride, n);
                ik = LiveLooksFile.IndexKey(di.AsSpan(4), dc);
            }

            // what is wanted
            int nw = sW is null ? r.N : I(sW, 0);
            if (nw < 0 || Get(wEd, vcW) is not { } wv || Get(wEd, icW) is not { } wi || wi.Length < 4) continue;
            if (nw > 0 && (wv.Length < nw * stride || wv.Length / nw != stride))
            { later($"  {a}: a piece's points are of another kind ({wv.Length / nw} bytes, not {stride}) -- the next Launch changes it"); continue; }
            int wc = BinaryPrimitives.ReadUInt16LittleEndian(wi.AsSpan(2));
            if (wi.Length < 4 + wc * 2) continue;
            var nv = wv.AsSpan(0, nw * stride);
            // a cloth (Hiro's head ribbon): its points are the game's, moved every frame; its triangles come and go.
            // ⚠ As many points as shipped: a mod's weapon with two sides could look like one (shipped, only the ribbon
            // and the backpack's rope do, in all 22 levels)
            if (nw == n && n == r.N && CharacterSwap.IsCloth(nv, nw))
            {
                var shown = new List<ushort>();
                for (int k = 0; k + 2 < wc; k += 3)
                {
                    ushort T(int j) => BinaryPrimitives.ReadUInt16LittleEndian(wi.AsSpan(4 + (k + j) * 2));
                    if (T(0) != T(1) && T(1) != T(2) && T(2) != T(0)) { shown.Add(T(0)); shown.Add(T(1)); shown.Add(T(2)); }
                }
                if (shown.Count > 0 && Get(dEd, vcD) is { } had0 && !had0.AsSpan(12).SequenceEqual(wv.AsSpan(12)))
                    later($"  {a}: where a cloth finds its picture -- the next Launch changes it");
                if (ik == LiveLooksFile.IndexKey(wi.AsSpan(4), wc)) continue;
                outp[(0, ik, n, dc)] = new LiveLooksFile.Mesh(0, ik, n, dc, stride, [], [.. shown]);
                made++;
                continue;
            }
            bool hidden = nw == 0 || !nv.ContainsAnyExcept((byte)0);
            var idx = new ushort[hidden ? 0 : wc];
            for (int k = 0; k < idx.Length; k++) idx[k] = BinaryPrimitives.ReadUInt16LittleEndian(wi.AsSpan(4 + k * 2));
            // (two of the game's pieces can be the very same -- a look a Launch put on its near and far versions alike: the
            // most detailed of what they are to become stands for both)
            var mesh = new LiveLooksFile.Mesh(vk, ik, n, dc, stride, hidden ? [] : nv.ToArray(), idx);
            made++;
            outp.AddOrUpdate((vk, ik, n, dc), mesh, (_, had) =>
            {
                if (!had.Vertices.AsSpan().SequenceEqual(mesh.Vertices) || !had.Indices.AsSpan().SequenceEqual(mesh.Indices))
                    log?.Invoke($"  {a}: two pieces that are the very same in the game are to become different ones ({n} points) -- the bigger wins");
                return had.Vertices.Length >= mesh.Vertices.Length ? had : mesh;
            });
        }
        if (made > 0) log?.Invoke($"  {a}: {made} model piece(s)");
    }

    // ── pictures ───────────────────────────────────────────────────────────────────────────

    /// <summary>One picture of a level's .TEX: where each mip's bytes are, and the top mip's hash as shipped.</summary>
    sealed record Pic(string Name, int Nth, int[] Offsets, int[] Sizes, uint Crc)
    {
        public int Start => Offsets[0] - 4;
        public int End => Offsets[^1] + Sizes[^1];
    }

    static void Pictures(string root, List<string> changed, List<string> levels, Dictionary<string, Dictionary<string, Ovr>> d,
                         Dictionary<string, Dictionary<string, Ovr>> w, HashSet<string> watch, string cacheDir,
                         LiveLooksFile.Data data, Action<string> later, Action<string>? log)
    {
        var done = new HashSet<(string, int)>();
        var doneOwn = new HashSet<string>(StringComparer.Ordinal);
        var tables = new Dictionary<string, List<Pic>?>(StringComparer.OrdinalIgnoreCase);
        List<Pic>? Table(string a) => tables.TryGetValue(a, out var t) ? t : tables[a] = TexTable(root, a, cacheDir, log);

        // the pictures that are different now
        foreach (var a in changed)
        {
            var entry = EntryOf(d.GetValueOrDefault(a), ".tex") ?? EntryOf(w.GetValueOrDefault(a), ".tex");
            if (entry is null) continue;
            Ovr? dO = d.GetValueOrDefault(a)?.GetValueOrDefault(entry), wO = w.GetValueOrDefault(a)?.GetValueOrDefault(entry);
            if (dO?.Hash == wO?.Hash) continue;
            if (dO?.Bytes is not null || wO?.Bytes is not null) { later($"  {a}: its pictures are a whole new file -- the next Launch changes them"); continue; }
            if (Table(a) is not { } table) continue;
            byte[]? tex = null;
            byte[]? Shipped(Pic p)
            {
                if (_shippedPics.TryGetValue((a, p.Start), out var m)) return m;
                tex ??= ReadEntry(Path.Combine(root, a), entry);
                return tex is null ? null : _shippedPics[(a, p.Start)] = tex.AsSpan(p.Start, p.End - p.Start).ToArray();
            }
            byte[]? Wanted(Pic pic, List<Edit> we) => Covers(pic, we) ? Chain(null, pic, we) : Chain(Shipped(pic), pic, we);
            void Add(uint key, byte[] chain, Pic pic, string what)
            {
                data.Pictures.Add(new LiveLooksFile.Picture(key, chain));
                data.Watch.Add(key);
                data.Sizes.Add(pic.Sizes[0]);
                log?.Invoke($"  picture {what}: changes (from {a})");
            }

            foreach (var pic in table)
            {
                if (done.Contains((pic.Name, pic.Nth))) continue;
                var de = Inside(dO, pic); var we = Inside(wO, pic);
                if (Same(de, we)) continue;
                uint key = TopCrc(pic, de, Shipped);
                if (key == 0 || Wanted(pic, we) is not { } wChain) continue;
                Add(key, wChain, pic, $"{pic.Name} #{pic.Nth}");
                done.Add((pic.Name, pic.Nth));
            }

            // ⚠ A NINJA'S OWN PICTURE (OwnItems): the Launch put a copy of the shared one in, and a mod paints into the copy
            // (Edit.In, from where the copy starts). It can be painted again as long as the game has the copy: what was
            // painted into it is what tells it from the shared one.
            var dOwn = OwnEdits(dO); var wOwn = OwnEdits(wO);
            foreach (var k in dOwn.Keys.Union(wOwn.Keys))
            {
                if (doneOwn.Contains(k)) continue;
                var de = dOwn.GetValueOrDefault(k) ?? []; var we = wOwn.GetValueOrDefault(k) ?? [];
                if (Same(de, we)) continue;
                doneOwn.Add(k);
                if (de.Count == 0) { later($"  {a}: {k} gets a picture of its own -- the next Launch gives it one"); continue; }
                if (OwnPic(table, k) is not { } own) continue;
                uint key = TopCrc(own.Pic, Moved(de, own.At), Shipped);
                // (wanted no more: as the shared picture is wanted)
                var chain = we.Count > 0 ? Wanted(own.Pic, Moved(we, own.At)) : Wanted(own.Pic, Inside(wO, own.Pic));
                if (key == 0 || chain is null) continue;
                Add(key, chain, own.Pic, $"{k} (its own)");
            }
        }

        // every picture the Inventory can change, as the game loaded it: held on to from the moment it loads
        var want = new HashSet<string>(watch, StringComparer.Ordinal);
        var found = new HashSet<string>(StringComparer.Ordinal);
        var ownSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in levels.OrderBy(x => x.Contains("/C0", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var entry = EntryOf(d.GetValueOrDefault(a), ".tex");
            var dO = entry is null ? null : d.GetValueOrDefault(a)?.GetValueOrDefault(entry);
            var dOwn = OwnEdits(dO);
            if (found.Count == want.Count && dOwn.Keys.All(ownSeen.Contains)) continue;
            if (Table(a) is not { } table) continue;
            if (dO?.Bytes is not null) continue;
            foreach (var pic in table.Where(p => want.Contains(p.Name)))
            {
                var de = Inside(dO, pic);
                // the top mip as the game loaded it: shipped, or as the last Launch painted it
                uint crc = de.FirstOrDefault(e => e.Offset == pic.Offsets[0] && e.Data.Length == pic.Sizes[0]) is { Data: not null } top
                    ? LiveLooksFile.TexmodHash(top.Data) : pic.Crc;
                if (de.Count > 0 && !de.Any(e => e.Offset == pic.Offsets[0])) continue;      // partly painted: not known
                data.Watch.Add(crc);
                data.Sizes.Add(pic.Sizes[0]);
                found.Add(pic.Name);
            }
            // and the ninjas' own pictures, as painted (where the whole top mip was: else it is not known without reading)
            foreach (var (k, de) in dOwn)
            {
                if (ownSeen.Contains(k) || OwnPic(table, k) is not { } own) continue;
                var moved = Moved(de, own.At);
                if (moved.FirstOrDefault(e => e.Offset == own.Pic.Offsets[0] && e.Data.Length == own.Pic.Sizes[0]) is not { Data: not null } top) continue;
                data.Watch.Add(LiveLooksFile.TexmodHash(top.Data));
                data.Sizes.Add(own.Pic.Sizes[0]);
                ownSeen.Add(k);
            }
        }
        foreach (var n in want.Except(found)) log?.Invoke($"  picture {n}: in no level read so far");
    }

    /// <summary>The top mip's hash as the game has it: painted, or as shipped.</summary>
    static uint TopCrc(Pic pic, List<Edit> edits, Func<Pic, byte[]?> shipped) =>
        edits.FirstOrDefault(e => e.Offset == pic.Offsets[0] && e.Data.Length == pic.Sizes[0]) is { Data: not null } top
            ? LiveLooksFile.TexmodHash(top.Data)
            : edits.Count == 0 ? pic.Crc
            : Chain(shipped(pic), pic, edits) is { } c ? LiveLooksFile.TexmodHash(c.AsSpan(0, pic.Sizes[0])) : 0;

    /// <summary>A mod's paint for the ninjas' own pictures, by which one ("Sword/0").</summary>
    static Dictionary<string, List<Edit>> OwnEdits(Ovr? o) =>
        (o?.Edits ?? []).Where(e => e.In is not null).GroupBy(e => e.In!, StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.OrderBy(e => e.Offset).ToList(), StringComparer.Ordinal);

    /// <summary>
    /// The shared picture an own one ("Sword/0") is a copy of, and where in the .TEX a copy at the shared one's place
    /// would begin (edits into the copy count from there: its size, "1TXD1TXD", ..., its name at +36, then the mips).
    /// </summary>
    static (Pic Pic, int At)? OwnPic(List<Pic> table, string key)
    {
        var parts = key.Split('/');
        if (parts.Length != 2 || !int.TryParse(parts[1], out int n) || !ModCompiler.SlotTex.TryGetValue(parts[0], out var name)) return null;
        var same = table.Where(p => p.Name == name).ToList();
        if (same.Count == 0) return null;
        var pic = same.ElementAtOrDefault(n) ?? same[0];
        return (pic, pic.Start - 37 - Encoding.Latin1.GetByteCount(pic.Name));
    }

    static List<Edit> Moved(List<Edit> edits, int by) => [.. edits.Select(e => new Edit(e.Offset + by, e.Data))];

    static List<Edit> Inside(Ovr? o, Pic p) => [.. (o?.Edits ?? []).Where(e => e.In is null && e.Offset >= p.Start && e.Offset < p.End).OrderBy(e => e.Offset)];

    static bool Same(List<Edit> a, List<Edit> b) =>
        a.Count == b.Count && a.Zip(b).All(x => x.First.Offset == x.Second.Offset && x.First.In == x.Second.In && x.First.Data.AsSpan().SequenceEqual(x.Second.Data));

    /// <summary>Do the edits give every mip whole (so the shipped picture is not needed)?</summary>
    static bool Covers(Pic p, List<Edit> edits)
    {
        for (int k = 0; k < p.Offsets.Length; k++)
        {
            int o = p.Offsets[k], end = o + p.Sizes[k];
            if (!edits.Any(e => e.Offset <= o && e.Offset + e.Data.Length >= end)) return false;
        }
        return true;
    }

    /// <summary>Every mip of the picture, one after another: what it was (the shipped bytes from its start), with these edits over it.</summary>
    static byte[]? Chain(byte[]? shipped, Pic p, List<Edit> edits)
    {
        var region = shipped is not null ? (byte[])shipped.Clone() : new byte[p.End - p.Start];
        if (region.Length != p.End - p.Start) return null;
        foreach (var e in edits)
        {
            int at = e.Offset - p.Start;
            if (at >= 0 && at + e.Data.Length <= region.Length) e.Data.CopyTo(region, at);
        }
        var outp = new byte[p.Sizes.Sum()];
        int o = 0;
        for (int k = 0; k < p.Offsets.Length; k++) { region.AsSpan(p.Offsets[k] - p.Start, p.Sizes[k]).CopyTo(outp.AsSpan(o)); o += p.Sizes[k]; }
        return outp;
    }

    /// <summary>Where a level's .TEX keeps each picture (read once, then remembered beside the launcher's cache).</summary>
    static List<Pic>? TexTable(string root, string a, string cacheDir, Action<string>? log)
    {
        var src = Path.Combine(root, a);
        if (!File.Exists(src)) return null;
        var fi = new FileInfo(src);
        var stamp = $"{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        var dir = Path.Combine(cacheDir, "live", "tex");
        var file = Path.Combine(dir, a.Replace('/', '_').Replace('\\', '_') + ".txt");
        try
        {
            if (File.Exists(file))
            {
                var lines = File.ReadAllLines(file);
                if (lines.Length > 0 && lines[0] == stamp) return [.. lines.Skip(1).Select(ParsePic).OfType<Pic>()];
            }
        }
        catch { }
        var tex = ReadEntry(src, ext: ".tex");
        if (tex is null) return null;
        var outp = new List<Pic>();
        var nth = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var e in Tex.Parse(tex))
        {
            if (e.Format is not ("DXT1" or "DXT5")) continue;
            int k = nth.GetValueOrDefault(e.Name); nth[e.Name] = k + 1;
            int bpb = e.Format == "DXT1" ? 8 : 16;
            int ww = e.Height, hh = e.Width, p = e.PixelStart;            // ⚠ stored transposed against the header
            var offs = new List<int>(); var sizes = new List<int>();
            while (p + 4 <= tex.Length)
            {
                int sz = BinaryPrimitives.ReadInt32LittleEndian(tex.AsSpan(p));
                if (sz != Math.Max(1, (ww + 3) / 4) * Math.Max(1, (hh + 3) / 4) * bpb || p + 4 + sz > tex.Length) break;
                offs.Add(p + 4); sizes.Add(sz);
                p += 4 + sz;
                if (ww == 1 && hh == 1) break;
                ww = Math.Max(1, ww / 2); hh = Math.Max(1, hh / 2);
            }
            if (offs.Count == 0) continue;
            outp.Add(new Pic(e.Name, k, [.. offs], [.. sizes], LiveLooksFile.TexmodHash(tex.AsSpan(offs[0], sizes[0]))));
        }
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllLines(file, [stamp, .. outp.Select(p => $"{p.Name}|{p.Nth}|{p.Crc}|{string.Join(",", p.Offsets.Zip(p.Sizes, (o, s) => $"{o}:{s}"))}")], new UTF8Encoding(false));
        }
        catch { }
        log?.Invoke($"  read where {a}'s pictures are ({outp.Count})");
        return outp;
    }

    static Pic? ParsePic(string line)
    {
        var p = line.Split('|');
        if (p.Length != 4 || !int.TryParse(p[1], out var nth) || !uint.TryParse(p[2], out var crc)) return null;
        var parts = p[3].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Split(':')).ToList();
        if (parts.Count == 0 || parts.Any(x => x.Length != 2)) return null;
        return new Pic(p[0], nth, [.. parts.Select(x => int.Parse(x[0]))], [.. parts.Select(x => int.Parse(x[1]))], crc);
    }
}
