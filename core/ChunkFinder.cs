using System.Buffers.Binary;
using System.Text.Json;

namespace MiniNinjas.Mods;

/// <summary>A located mesh: its vertex chunk and the index chunk the sidecar points at.</summary>
public readonly record struct ChunkPair(int Vertex, int Index);

/// <summary>Everything <see cref="ChunkFinder.Locate"/> managed to resolve in one level.</summary>
public sealed class LevelChunks
{
    public ChunkPair? Blade, Pack, Glow, Flute;
    public int? SheathVertex, CoverVertex;
    public List<int> SheathCandidates = [], CoverCandidates = [];
    public (ChunkPair Head, List<int> Hide)? Hammer;
    public (ChunkPair Blade, ChunkPair? Handle)? KunoichiSpear;
    public (ChunkPair Main, ChunkPair? Piece2)? ShunBow;
    /// <summary>Why nothing could be resolved, when that is a fault rather than a real negative.</summary>
    public string? Problem;
}

/// <summary>
/// Finds Hiro's sword, the pack, Futo's hammer and the rest in ANY level by SIGNATURE, rather than
/// by the hardcoded chunk ids that only hold for C01.
/// <para>
/// Chunk ids are assigned per level's compiled PRM, but the underlying mesh assets are identical,
/// so exact byte size + flags + actual vertex positions identify them uniquely. ⚠ Size alone is
/// not enough: in bigger levels unrelated meshes coincidentally share a size — C01 itself has a
/// chunk that matches the blade's size and is not the blade. Positions disambiguate cleanly,
/// because two unrelated meshes never share actual coordinates.
/// </para>
/// </summary>
public static class ChunkFinder
{
    /// <summary>name → (reference chunk id, stride, byte size, flags).</summary>
    public static readonly Dictionary<string, (int Cid, int Stride, int Size, int Flags)> RefChunks = new()
    {
        ["blade"]                 = (307, 40, 9760, 2),
        ["sheath"]                = (312, 40, 6368, 2),
        ["pack"]                  = (10544, 52, 14720, 9),
        // shares the BACKPACK's texture, not the sword's
        ["cover"]                 = (10489, 40, 1120, 1),
        // the flat blade-shaped card shown during attack frames: a SEPARATE mesh, so replacing only
        // the sword leaves this vanilla and the weapon appears to revert mid-swing
        ["glow"]                  = (319, 40, 2528, 2),
        // Futo's hammer is the shared Club_Samurai mesh: handle, HEAD (the swap target), end
        ["hammer"]                = (243, 40, 3520, 1),
        ["hammer_handle"]         = (238, 40, 1440, 1),
        ["hammer_end"]            = (248, 40, 4800, 1),
        ["flute"]                 = (409, 40, 1520, 1),
        ["kunoichi_spear"]        = (137, 40, 3168, 1),
        ["kunoichi_spear_handle"] = (132, 40, 800, 1),
        // ⚠ stride-52 SKINNED, unlike every other weapon target, which are static V40 props
        ["shun_bow"]              = (344, 52, 6448, 1),
        // 85 verts x 52 + 12 bytes trailing pad = 4432
        ["shun_bow_2"]            = (350, 52, 4432, 1),
    };

    static Dictionary<string, List<(float, float, float)>>? _refs;

    /// <summary>
    /// Reference vertex positions, from the precomputed <c>level_chunk_refs.json</c> inside this
    /// program — so neither a 34 MB level backup nor a file that a release can forget is needed.
    /// </summary>
    public static Dictionary<string, List<(float, float, float)>> References(string? searchFrom = null)
    {
        if (_refs is not null) return _refs;
        using var own = typeof(ChunkFinder).Assembly.GetManifestResourceStream("level_chunk_refs.json");
        var path = own is null ? FindRefJson(searchFrom) : null;
        if (own is null && path is null)
            throw new FileNotFoundException(
                "level_chunk_refs.json not found — mesh swaps need it to identify chunks by signature");
        using var doc = own is not null ? JsonDocument.Parse(own) : JsonDocument.Parse(File.ReadAllText(path!));
        var outp = new Dictionary<string, List<(float, float, float)>>();
        foreach (var name in RefChunks.Keys)
        {
            if (!doc.RootElement.TryGetProperty(name, out var e)) continue;
            var list = new List<(float, float, float)>();
            foreach (var p in e.GetProperty("pos").EnumerateArray())
            {
                var a = p.EnumerateArray().ToArray();
                list.Add(((float)a[0].GetDouble(), (float)a[1].GetDouble(), (float)a[2].GetDouble()));
            }
            outp[name] = list;
        }
        return _refs = outp;
    }

    static string? FindRefJson(string? from)
    {
        var seen = new List<string>();
        var d = from ?? AppContext.BaseDirectory;
        for (int i = 0; i < 12 && d is not null; i++)
        {
            foreach (var rel in new[]
            {
                Path.Combine(d, "level_chunk_refs.json"),
                Path.Combine(d, "scripts", "python", "level_chunk_refs.json"),
                Path.Combine(d, "Tools", "level_chunk_refs.json"),
            })
            { seen.Add(rel); if (File.Exists(rel)) return rel; }
            d = Path.GetDirectoryName(d.TrimEnd(Path.DirectorySeparatorChar));
        }
        return null;
    }

    public static (int toc, int num) TocHeader(ReadOnlySpan<byte> prm) =>
        (BinaryPrimitives.ReadInt32LittleEndian(prm), BinaryPrimitives.ReadInt32LittleEndian(prm[4..]));

    public static (uint off, uint size, uint flags, uint pad) Entry(ReadOnlySpan<byte> prm, int toc, int i)
    {
        var s = prm[(toc + i * 16)..];
        return (BinaryPrimitives.ReadUInt32LittleEndian(s),
                BinaryPrimitives.ReadUInt32LittleEndian(s[4..]),
                BinaryPrimitives.ReadUInt32LittleEndian(s[8..]),
                BinaryPrimitives.ReadUInt32LittleEndian(s[12..]));
    }

    static List<(float, float, float)> Positions(ReadOnlySpan<byte> prm, uint off, uint sz, int stride)
    {
        int n = (int)(sz / stride);
        var outp = new List<(float, float, float)>(n);
        for (int k = 0; k < n; k++)
        {
            var s = prm[((int)off + k * stride)..];
            outp.Add((BinaryPrimitives.ReadSingleLittleEndian(s),
                      BinaryPrimitives.ReadSingleLittleEndian(s[4..]),
                      BinaryPrimitives.ReadSingleLittleEndian(s[8..])));
        }
        return outp;
    }

    static bool Close(List<(float, float, float)> a, List<(float, float, float)> b, double eps = 0.05)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (Math.Abs(a[i].Item1 - b[i].Item1) >= eps ||
                Math.Abs(a[i].Item2 - b[i].Item2) >= eps ||
                Math.Abs(a[i].Item3 - b[i].Item3) >= eps) return false;
        return true;
    }

    public static List<int> FindBySignature(ReadOnlySpan<byte> prm, int toc, int num, string name,
                                            Dictionary<string, List<(float, float, float)>> refs)
    {
        var (_, stride, size, flags) = RefChunks[name];
        var matches = new List<int>();
        if (!refs.TryGetValue(name, out var refPos)) return matches;
        for (int i = 0; i < num; i++)
        {
            var (off, sz, fl, _) = Entry(prm, toc, i);
            if (sz != size || fl != flags) continue;
            if (off + sz > prm.Length) continue;
            if (Close(Positions(prm, off, sz, stride), refPos)) matches.Add(i);
        }
        return matches;
    }

    /// <summary>
    /// Given a vertex chunk, scan nearby chunks for the 16-byte sidecar {a, vc, c, ic} that
    /// references it. Returns the index chunk, or null.
    /// </summary>
    public static int? ReverseSidecar(ReadOnlySpan<byte> prm, int toc, int num, int vc, int window = 8)
    {
        for (int i = Math.Max(0, vc - window); i < Math.Min(num, vc + window + 1); i++)
        {
            var (off, sz, _, _) = Entry(prm, toc, i);
            if (sz != 16 || off + 16 > prm.Length) continue;
            var s = prm[(int)off..];
            if (BinaryPrimitives.ReadUInt32LittleEndian(s[4..]) == vc)
                return (int)BinaryPrimitives.ReadUInt32LittleEndian(s[12..]);
        }
        return null;
    }

    /// <summary>
    /// Resolve every known target in one level's PRM.
    /// <para>
    /// ⚠ NEVER THROWS. Each signature is resolved independently and a missing or ambiguous one just
    /// comes back null. An earlier version raised when the blade was not uniquely found, which
    /// aborted the whole function before it reached the hammer or flute — fatal in the real
    /// multi-mod workflow, because a sword mod baked first legitimately overwrites chunk 307's
    /// geometry, and a later hammer-only mod must not be collateral damage of that.
    /// </para>
    /// </summary>
    public static LevelChunks Locate(byte[] prm, string? refsFrom = null)
    {
        var r = new LevelChunks();
        // ⚠ record WHY nothing resolved. Swallowing a missing level_chunk_refs.json made every
        // level look like it simply had no sword, hammer or bow in it — indistinguishable from a
        // real negative, and the reason an empty result is never silent any more.
        Dictionary<string, List<(float, float, float)>> refs;
        try { refs = References(refsFrom); }
        catch (Exception ex) { r.Problem = ex.Message; return r; }

        var (toc, num) = TocHeader(prm);
        if (toc <= 0 || num <= 0 || toc + num * 16 > prm.Length) return r;

        List<int> Sig(string n) { try { return FindBySignature(prm, toc, num, n, refs); } catch { return []; } }
        ChunkPair? One(string n)
        {
            var m = Sig(n);
            if (m.Count != 1) return null;
            var ic = ReverseSidecar(prm, toc, num, m[0]);
            return ic is null ? null : new ChunkPair(m[0], ic.Value);
        }
        static int Nearest(List<int> xs, int to) => xs.OrderBy(i => Math.Abs(i - to)).First();

        r.Blade = One("blade");
        int? vcBlade = r.Blade?.Vertex;

        r.SheathCandidates = Sig("sheath");
        if (r.SheathCandidates.Count > 0)
            r.SheathVertex = vcBlade is int vb ? Nearest(r.SheathCandidates, vb) : r.SheathCandidates[0];

        r.Pack = One("pack");

        r.CoverCandidates = Sig("cover");
        if (r.CoverCandidates.Count == 1) r.CoverVertex = r.CoverCandidates[0];

        if (vcBlade is int vb2)
        {
            var gm = Sig("glow");
            if (gm.Count > 0)
            {
                int vg = Nearest(gm, vb2);
                var ig = ReverseSidecar(prm, toc, num, vg);
                if (ig is not null) r.Glow = new ChunkPair(vg, ig.Value);
            }
        }

        var hm = Sig("hammer");
        if (hm.Count > 0)
        {
            int vh = hm[0];
            var ih = ReverseSidecar(prm, toc, num, vh);
            if (ih is not null)
            {
                var hide = new List<int>();
                var hh = Sig("hammer_handle"); if (hh.Count > 0) hide.Add(Nearest(hh, vh));
                var he = Sig("hammer_end");    if (he.Count > 0) hide.Add(Nearest(he, vh));
                r.Hammer = (new ChunkPair(vh, ih.Value), hide);
            }
        }

        var fm = Sig("flute");
        if (fm.Count == 1)
        {
            var ifl = ReverseSidecar(prm, toc, num, fm[0]);
            if (ifl is not null) r.Flute = new ChunkPair(fm[0], ifl.Value);
        }

        var km = Sig("kunoichi_spear");
        if (km.Count == 1)
        {
            var ik = ReverseSidecar(prm, toc, num, km[0]);
            if (ik is not null)
            {
                ChunkPair? handle = null;
                var kh = Sig("kunoichi_spear_handle");
                if (kh.Count > 0)
                {
                    int vh2 = Nearest(kh, km[0]);
                    var ih2 = ReverseSidecar(prm, toc, num, vh2);
                    if (ih2 is not null) handle = new ChunkPair(vh2, ih2.Value);
                }
                r.KunoichiSpear = (new ChunkPair(km[0], ik.Value), handle);
            }
        }

        var sm = Sig("shun_bow");
        if (sm.Count == 1)
        {
            var isb = ReverseSidecar(prm, toc, num, sm[0]);
            if (isb is not null)
            {
                ChunkPair? piece2 = null;
                var s2 = Sig("shun_bow_2");
                if (s2.Count > 0)
                {
                    int v2 = Nearest(s2, sm[0]);
                    var i2 = ReverseSidecar(prm, toc, num, v2);
                    if (i2 is not null) piece2 = new ChunkPair(v2, i2.Value);
                }
                r.ShunBow = (new ChunkPair(sm[0], isb.Value), piece2);
            }
        }
        return r;
    }
}
