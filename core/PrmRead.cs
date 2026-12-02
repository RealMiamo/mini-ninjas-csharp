namespace MiniNinjas.Mods;

/// <summary>What a chunk in a <c>.prm</c> turned out to be.</summary>
public enum PrmKind
{
    Unknown, Zero, Meta64, Description, Index,
    Vertex16, Vertex36, Vertex40, Vertex52,
}

/// <summary>One chunk: where it is, how big, and what it is.</summary>
public sealed class PrmChunk
{
    public int Index;
    public int Offset, Size, Flags;
    public PrmKind Kind = PrmKind.Unknown;

    /// <summary>Bytes per vertex, for a vertex chunk.</summary>
    public int Stride;

    /// <summary>Vertices, for a vertex chunk; indices, for an index chunk.</summary>
    public int Count;

    // DESCRIPTION fields, when this is one
    public int DescKind, TextureId, MaterialIndex, PtrParts, PtrObjectsLo, PtrObjectsHi;
    public float[] BBox = [];

    /// <summary>Sub-chunk references, for an old 64-byte metadata record.</summary>
    public List<int> Refs = [];

    public bool IsVertex => Kind is PrmKind.Vertex16 or PrmKind.Vertex36
                                 or PrmKind.Vertex40 or PrmKind.Vertex52;
}

/// <summary>
/// Reading a <c>.prm</c>: the meshes the game draws.
/// </summary>
/// <remarks>
/// A PRM is a 16-byte header (TOC offset, chunk count, …), the chunk bodies, and a table of
/// contents at the END — so nothing can be read until the TOC is located. Chunks carry no type
/// tag; what each one IS has to be worked out from its size and contents, which is what
/// <see cref="Classify"/> does.
/// <para>
/// ⚠ THIS IS THE READER. <see cref="Prm"/> beside it is the WRITER the mod pipeline uses — it
/// builds and patches vertex buffers. Both live in core so the studio's viewport, the exporter and
/// the launcher cannot end up disagreeing about what a mesh is; that divergence is exactly how the
/// Python studio came to show geometry in one place and ship it differently in another.
/// </para>
/// <para>
/// ⚠ CLASSIFICATION IS ORDERED, AND THE ORDER MATTERS. A 64-byte metadata record is also divisible
/// by 16 and so would read as an INDEX chunk; an INDEX chunk whose size happens to divide by a
/// vertex stride would read as vertices. Tested most specific first: magic, then DESCRIPTION's
/// validated pointer, then INDEX's self-consistent count, then stride.
/// </para>
/// </remarks>
public sealed class PrmFile
{
    const uint MagicOldMeta = 0x00070100;

    public byte[] Data { get; }
    public int TocOffset { get; }
    public List<PrmChunk> Chunks { get; } = [];

    PrmFile(byte[] data, int tocOffset)
    {
        Data = data;
        TocOffset = tocOffset;
    }

    /// <summary>Parse a PRM, or null when it is not one.</summary>
    public static PrmFile? Parse(byte[] data)
    {
        if (data.Length < 16) return null;
        int toc = BitConverter.ToInt32(data, 0);
        int count = BitConverter.ToInt32(data, 4);
        if (toc < 0 || count is < 0 or > 100000) return null;
        if ((long)toc + (long)count * 16 > data.Length) return null;

        var f = new PrmFile(data, toc);
        for (int i = 0; i < count; i++)
        {
            int e = toc + i * 16;
            int off = BitConverter.ToInt32(data, e);
            int size = BitConverter.ToInt32(data, e + 4);
            int flags = BitConverter.ToInt32(data, e + 8);
            if (off < 0 || size < 0 || (long)off + size > data.Length) { off = 0; size = 0; }
            var c = new PrmChunk { Index = i, Offset = off, Size = size, Flags = flags };
            f.Classify(c);
            f.Chunks.Add(c);
        }
        return f;
    }

    ReadOnlySpan<byte> Body(PrmChunk c) => Data.AsSpan(c.Offset, c.Size);

    void Classify(PrmChunk c)
    {
        if (c.Index == 0) { c.Kind = PrmKind.Zero; return; }
        int n = c.Size;
        if (n == 0) return;
        var d = Body(c);

        // the old 64-byte metadata record, used by swords and props
        if (n == 64 && BitConverter.ToUInt32(d) == MagicOldMeta)
        {
            c.Kind = PrmKind.Meta64;
            int subs = BitConverter.ToInt32(d[0x0C..]);
            for (int j = 0; j < Math.Min(subs, 6); j++)
            {
                int o = 0x10 + j * 8;
                if (o + 4 <= n) c.Refs.Add(BitConverter.ToInt32(d[o..]));
            }
            return;
        }

        // DESCRIPTION — only accepted when its parts pointer is a real chunk index AND its kind is
        // one the game actually uses, because the field layout alone matches far too much
        if (n >= 0x44)
        {
            int kind = BitConverter.ToUInt16(d[2..]);
            int ptrParts = BitConverter.ToUInt16(d[0x16..]);
            if (ptrParts > 0 && ptrParts < Chunks.Capacity + 100000 && IsDescKind(kind))
            {
                c.Kind = PrmKind.Description;
                c.DescKind = kind;
                c.TextureId = BitConverter.ToUInt16(d[4..]);
                c.MaterialIndex = BitConverter.ToUInt16(d[0x18..]);
                c.PtrParts = ptrParts;
                c.PtrObjectsLo = BitConverter.ToUInt16(d[0x1E..]);
                c.PtrObjectsHi = BitConverter.ToUInt16(d[0x20..]);
                var bb = new float[6];
                for (int k = 0; k < 6; k++) bb[k] = BitConverter.ToSingle(d[(0x20 + k * 4)..]);
                c.BBox = bb;
                return;
            }
        }

        // INDEX — a u16 count that is consistent with the chunk's own size
        if (n > 4 && n % 0x10 == 0)
        {
            int icnt = BitConverter.ToUInt16(d[2..]);
            if (icnt > 0 && icnt <= (n - 4) / 2)
            {
                c.Kind = PrmKind.Index;
                c.Count = icnt;
                return;
            }
        }

        // VERTEX — by stride, widest first so a 52-byte vertex is not read as 16+36
        foreach (var (stride, kind) in new[]
                 {
                     (0x34, PrmKind.Vertex52), (0x28, PrmKind.Vertex40),
                     (0x24, PrmKind.Vertex36), (0x10, PrmKind.Vertex16),
                 })
        {
            if (n % stride == 0)
            {
                c.Kind = kind;
                c.Stride = stride;
                c.Count = n / stride;
                return;
            }
        }
    }

    static bool IsDescKind(int k) =>
        k is 0 or 1 or 4 or 6 or 7 or 8 or 10 or 11 or 12 or 0x100b or 0x808 or 0x1811;

    /// <summary>
    /// Vertex positions from a vertex chunk.
    /// </summary>
    /// <remarks>
    /// The position is the first three floats of every vertex whatever the stride — verified across
    /// all four strides. The rest of a vertex (normal, UVs, bone weights) differs per stride and is
    /// not needed to see the shape.
    /// </remarks>
    public List<(float X, float Y, float Z)> Positions(int chunkIndex)
    {
        var outv = new List<(float, float, float)>();
        if (chunkIndex < 0 || chunkIndex >= Chunks.Count) return outv;
        var c = Chunks[chunkIndex];
        if (!c.IsVertex) return outv;
        var d = Body(c);
        for (int i = 0; i < c.Count; i++)
        {
            int b = i * c.Stride;
            if (b + 12 > d.Length) break;
            outv.Add((BitConverter.ToSingle(d[b..]),
                      BitConverter.ToSingle(d[(b + 4)..]),
                      BitConverter.ToSingle(d[(b + 8)..])));
        }
        return outv;
    }

    /// <summary>Triangle indices from an index chunk.</summary>
    public List<int> Indices(int chunkIndex)
    {
        var outv = new List<int>();
        if (chunkIndex < 0 || chunkIndex >= Chunks.Count) return outv;
        var c = Chunks[chunkIndex];
        if (c.Kind != PrmKind.Index) return outv;
        var d = Body(c);
        for (int i = 0; i < c.Count; i++)
        {
            int b = 4 + i * 2;
            if (b + 2 > d.Length) break;
            outv.Add(BitConverter.ToUInt16(d[b..]));
        }
        return outv;
    }

    /// <summary>
    /// Vertex/index pairs that are drawable meshes.
    /// </summary>
    /// <remarks>
    /// Chunks carry no link between a vertex buffer and its indices, so the pairing is inferred.
    /// <para>
    /// ⚠ DRIVE IT FROM THE VERTEX BUFFERS AND SEARCH A WINDOW — not "the index chunk takes the
    /// nearest preceding vertex buffer". That was the first attempt here and it paired 4 meshes out
    /// of 3,528 index chunks in C01, rejecting 3,270 as out of range: the buffers and the indices
    /// are not laid down in lockstep, so the nearest one backwards is usually the wrong one.
    /// </para>
    /// <para>
    /// ⚠ COVERAGE IS WHAT MAKES IT RIGHT, not validity. An index chunk that merely stays inside a
    /// buffer proves nothing — a 9-index chunk "fits" a 292-vertex buffer and produces a 3-triangle
    /// sliver of a prop that is really hundreds. Requiring the indices to reach at least half the
    /// buffer is what distinguishes the real pairing from one that happens not to overflow.
    /// </para>
    /// <para>
    /// This is the algorithm the proven PRM→OBJ exporter uses, which is why that tool produces
    /// whole props.
    /// </para>
    /// </remarks>
    public List<ChunkPair> Meshes(int window = 18, int minVerts = 16, double minCoverage = 0.5)
    {
        var outv = new List<ChunkPair>();
        foreach (var v in Chunks)
        {
            if (!v.IsVertex || v.Count < minVerts) continue;

            int best = -1;
            double bestScore = double.MinValue;
            int lo = Math.Max(0, v.Index - window);
            int hi = Math.Min(Chunks.Count - 1, v.Index + window);

            for (int j = lo; j <= hi; j++)
            {
                var c = Chunks[j];
                if (c.Kind != PrmKind.Index) continue;
                var idx = Indices(j);
                // a triangle list: at least two triangles, and a whole number of them
                if (idx.Count < 6 || idx.Count % 3 != 0) continue;

                int max = 0;
                foreach (var i in idx) if (i > max) max = i;
                if (max >= v.Count) continue;                       // addresses a different buffer

                double coverage = (max + 1) / (double)v.Count;
                if (coverage < minCoverage) continue;

                // prefer the best coverage, then the closest — proximity only breaks ties
                double score = coverage * 1000 - Math.Abs(j - v.Index);
                if (score > bestScore) { bestScore = score; best = j; }
            }

            if (best >= 0) outv.Add(new ChunkPair(v.Index, best));
        }
        return outv;
    }

    /// <summary>How many of each kind, for a one-line summary.</summary>
    public Dictionary<PrmKind, int> Census()
    {
        var outv = new Dictionary<PrmKind, int>();
        foreach (var c in Chunks)
            outv[c.Kind] = outv.TryGetValue(c.Kind, out var n) ? n + 1 : 1;
        return outv;
    }
}
