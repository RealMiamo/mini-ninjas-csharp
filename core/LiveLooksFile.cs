using System.Buffers.Binary;

namespace MiniNinjas.Mods;

/// <summary>
/// What the Inventory changes IN THE RUNNING GAME, without reloading anything: the launcher writes it (LiveLooks), the
/// overlay reads it (Tpf/LiveDraw). Compiled into both.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Models:</b> a piece of a model is drawn straight from its level-file data (vertices, then the triangle list),
///   one draw each. A piece is known by ALL of each: <see cref="VertexKey"/> over its vertices, <see cref="IndexKey"/>
///   over its triangle list. ⚠ NOT BY THEIR START: Hiro's body comes in versions (hat, no hat, glow; near, far) that
///   begin alike but count his bones each their own way -- with a look on, keyed by the start, one version's body went
///   on another and came out spiky (2026-12-13). The overlay draws <see cref="Mesh.Vertices"/> /
///   <see cref="Mesh.Indices"/> instead (nothing, when hidden).</item>
/// <item><b>Cloth</b> (Hiro's head ribbon): the game moves its points every frame, so it is known by its triangle list alone
///   (<see cref="Mesh.Moving"/>: no vertex key) and drawn with the points the game has, only its triangles ours.</item>
/// <item><b>Pictures:</b> known the way a texture pack knows them, by <see cref="TexmodHash"/> of the top mip as the game
///   loaded it. The overlay keeps hold of every <see cref="Data.Watch"/>ed one as it loads, and paints
///   <see cref="Picture.Chain"/> (every mip, the level file's order) into it when asked -- or back what it had.</item>
/// </list>
/// The keys are always of what the GAME LOADED (the last Launch put it in the level files), so changing back is just
/// another entry.
/// </remarks>
public static class LiveLooksFile
{
    public const string Name = "overlay_looks.bin";
    static readonly byte[] Magic = "MNLOOKS5"u8.ToArray();

    /// <param name="Count">How many vertices the game's piece has, and <paramref name="Numbers"/> how many numbers its
    /// triangle list (so a draw that cannot be it is passed by without looking).</param>
    public sealed record Mesh(ulong VertexKey, ulong IndexKey, int Count, int Numbers, int Stride, byte[] Vertices, ushort[] Indices)
    {
        /// <summary>The game moves its points: only its triangles are known and changed.</summary>
        public bool Moving => VertexKey == 0;
        public bool Hidden => Moving ? Indices.Length == 0 : Vertices.Length == 0;
    }

    public sealed record Picture(uint Crc, byte[] Chain);

    public sealed class Data
    {
        public int Gen;
        public List<Mesh> Meshes { get; } = [];
        public HashSet<uint> Watch { get; } = [];
        /// <summary>How many bytes the top mip of a watched picture has (so that only pictures that big are hashed).</summary>
        public HashSet<int> Sizes { get; } = [];
        public List<Picture> Pictures { get; } = [];
    }

    /// <summary>FNV-1a, 64 bits.</summary>
    public static ulong Fnv(ReadOnlySpan<byte> b)
    {
        ulong h = 14695981039346656037UL;
        foreach (var x in b) { h ^= x; h *= 1099511628211UL; }
        return h;
    }

    public static ulong VertexKey(ReadOnlySpan<byte> vertices, int stride, int count) =>
        Fnv(vertices[..Math.Min(vertices.Length, count * stride)]);

    /// <param name="count">How many numbers (three a triangle).</param>
    public static ulong IndexKey(ReadOnlySpan<byte> indices, int count) =>
        Fnv(indices[..Math.Min(indices.Length, count * 2)]);

    static readonly uint[] CrcTable = BuildCrc();
    static uint[] BuildCrc()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }

    /// <summary>Texmod's texture hash: CRC-32 over the top mip, ⚠ no final invert (as the overlay's TextureSwap).</summary>
    public static uint TexmodHash(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xff] ^ (crc >> 8);
        return crc;
    }

    public static byte[] Write(Data d)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(Magic);
        w.Write(d.Gen);
        // ⚠ EACH SHAPE ONCE: every level's Hiro is a piece of its own (each marked apart, LiveLooks.Mark), and they all
        // become the very same Hiro again -- 24 MB, not 1, the first time it was tried
        var verts = new List<byte[]>(); var idxs = new List<byte[]>();
        var seen = new Dictionary<(ulong, int, bool), List<int>>();
        int Once(byte[] x, bool isIdx)
        {
            var list = isIdx ? idxs : verts;
            var k = (Fnv(x), x.Length, isIdx);
            if (!seen.TryGetValue(k, out var had)) seen[k] = had = [];
            foreach (int j in had) if (list[j].AsSpan().SequenceEqual(x)) return j;
            list.Add(x); had.Add(list.Count - 1);
            return list.Count - 1;
        }
        var refs = d.Meshes.Select(m => (V: Once(m.Vertices, false), I: Once(System.Runtime.InteropServices.MemoryMarshal.AsBytes(m.Indices.AsSpan()).ToArray(), true))).ToList();
        w.Write(verts.Count);
        foreach (var x in verts) { w.Write(x.Length); w.Write(x); }
        w.Write(idxs.Count);
        foreach (var x in idxs) { w.Write(x.Length); w.Write(x); }
        w.Write(d.Meshes.Count);
        for (int k = 0; k < d.Meshes.Count; k++)
        {
            var m = d.Meshes[k];
            w.Write(m.VertexKey); w.Write(m.IndexKey); w.Write(m.Count); w.Write(m.Numbers); w.Write(m.Stride);
            w.Write(refs[k].V); w.Write(refs[k].I);
        }
        w.Write(d.Watch.Count);
        foreach (var c in d.Watch) w.Write(c);
        w.Write(d.Sizes.Count);
        foreach (var z in d.Sizes) w.Write(z);
        w.Write(d.Pictures.Count);
        foreach (var p in d.Pictures) { w.Write(p.Crc); w.Write(p.Chain.Length); w.Write(p.Chain); }
        w.Flush();
        return ms.ToArray();
    }

    /// <summary>The file, or null when it is not one (or half written).</summary>
    public static Data? Read(byte[] b)
    {
        try
        {
            if (b.Length < 12 || !b.AsSpan(0, 8).SequenceEqual(Magic)) return null;
            int p = 8;
            int I() { int v = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(p)); p += 4; return v; }
            uint U() { uint v = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(p)); p += 4; return v; }
            ulong L() { ulong v = BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(p)); p += 8; return v; }
            byte[] Bytes(int n) { if (n < 0 || p + n > b.Length) throw new InvalidDataException(); var r = b.AsSpan(p, n).ToArray(); p += n; return r; }
            var d = new Data { Gen = I() };
            var verts = new byte[I()][];
            for (int k = 0; k < verts.Length; k++) verts[k] = Bytes(I());
            var idxs = new ushort[I()][];
            for (int k = 0; k < idxs.Length; k++)
            {
                int n = I();
                if (n < 0 || (n & 1) != 0 || p + n > b.Length) return null;
                idxs[k] = new ushort[n / 2];
                for (int j = 0; j < idxs[k].Length; j++) { idxs[k][j] = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p)); p += 2; }
            }
            int meshes = I();
            for (int k = 0; k < meshes; k++)
            {
                ulong vk = L(), ik = L(); int count = I(), numbers = I(), stride = I();
                int vi = I(), ii = I();
                if ((uint)vi >= (uint)verts.Length || (uint)ii >= (uint)idxs.Length) return null;
                d.Meshes.Add(new Mesh(vk, ik, count, numbers, stride, verts[vi], idxs[ii]));
            }
            int watch = I();
            for (int k = 0; k < watch; k++) d.Watch.Add(U());
            int sizes = I();
            for (int k = 0; k < sizes; k++) d.Sizes.Add(I());
            int pics = I();
            for (int k = 0; k < pics; k++) { uint c = U(); d.Pictures.Add(new Picture(c, Bytes(I()))); }
            return d;
        }
        catch { return null; }
    }
}
