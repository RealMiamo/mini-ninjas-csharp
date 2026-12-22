using System.Buffers.Binary;
using System.Numerics;

namespace MiniNinjas.Mods;

/// <summary>One bone of a character: its name, its parent, where it stands when nobody is moving, and how it hangs on its parent.</summary>
/// <param name="World">Bind pose, in the model's space. Row vectors: p' = p * World (rows = the bone's x, y, z axes, then where it is).</param>
/// <param name="Rest">The same, relative to its parent.</param>
public sealed record CharBone(string Name, int Parent, Matrix4x4 World, Matrix4x4 Rest);

/// <summary>
/// One mesh of a character. The same vertices can be listed several times, once per <see cref="Variant"/> (with a
/// hat, without...) and <see cref="Lod"/> (near = 1 and 2, far = 0x7c).
/// </summary>
/// <param name="Bones">Which bone each of the mesh's own numbers stands for (its vertices count bones this way).</param>
public sealed record CharMesh(int Object, int Variant, int Lod, int Material, string MaterialName, int Sidecar, int Vertex, int Index, int PaletteChunk, int[] Bones);

/// <summary>
/// A character in a level's .prm: skeleton and meshes. Decoded 2026-12-10 from the level files:
/// <list type="bullet">
/// <item>root chunk (64 bytes, starts 00 01 07 00): w4 -> a chunk whose second word is the skeleton's chunk;
///   w5 = how many meshes, w6 -> the chunk that lists them;</item>
/// <item>mesh chunk (64 bytes, kind 8): w3 = variant&lt;&lt;24 | lod&lt;&lt;16 | 3; w4&gt;&gt;16 = its material; w10 -> a
///   record whose first word is the sidecar (vertex count, vertex chunk, count, index chunk); w14 = how many runs of
///   bones it uses, w15 -> those runs: (how many * 12, first * 12). The runs laid end to end are the mesh's own
///   numbers for its bones;</item>
/// <item>vertex (52 bytes): where @0, three weights @12, four bones @24 (number * 3), normal @28, uv @36;</item>
/// <item>skeleton: [0] how many; [1] 64 bytes each, the NAME at +28; [2] bind; [3] on its parent; [8] 256 bytes,
///   which bone an animation's bone number means; [13] parents; [18] bind, inverted. A matrix is 12 floats: the
///   bone's z, y and x axes, then where it is.</item>
/// </list>
/// </summary>
public sealed class Character
{
    public int Root { get; init; }
    public CharBone[] Bones { get; init; } = [];
    /// <summary>Which bone an animation's bone number means (255 = none).</summary>
    public byte[] Route { get; init; } = [];
    public List<CharMesh> Meshes { get; init; } = [];

    public int Bone(string name) => Array.FindIndex(Bones, b => b.Name == name);

    /// <summary>Every character in a level that wears the material named <paramref name="material"/>.</summary>
    public static List<Character> Find(byte[] prm, byte[] mat, string material)
    {
        var p = new Chunks(prm);
        var names = new Dictionary<int, string>();
        string Name(int m) => names.TryGetValue(m, out var n) ? n : names[m] = MaterialSplit.MatMaterial(mat, m)?.Name ?? "";
        var outp = new List<Character>();
        for (int i = 0; i < p.Count; i++)
        {
            if (p.Size(i) != 64 || p.U(i, 0) != 0x00070100) continue;
            if (Read(p, i, Name) is { } c && c.Meshes.Any(m => m.MaterialName == material)) outp.Add(c);
        }
        return outp;
    }

    /// <summary>The character whose root chunk is <paramref name="root"/> (a catalogue entry's prim), or null when that chunk has no skeleton.</summary>
    /// <param name="minBones">Fewer bones than this is no character (a butterfly has two, a fish six).</param>
    public static Character? At(byte[] prm, byte[] mat, int root, int minBones = 1)
    {
        var p = new Chunks(prm);
        if (!p.Has(root, 64) || p.U(root, 0) != 0x00070100) return null;
        var names = new Dictionary<int, string>();
        return Read(p, root, m => names.TryGetValue(m, out var n) ? n : names[m] = MaterialSplit.MatMaterial(mat, m)?.Name ?? "", minBones);
    }

    static Character? Read(Chunks p, int root, Func<int, string> name, int minBones = 10)
    {
        int parts = p.I(root, 4), n = p.I(root, 5), list = p.I(root, 6);
        if (!p.Has(parts, 8) || n is <= 0 or > 400 || !p.Has(list, n * 4)) return null;
        int sk = p.I(parts, 1);
        if (sk <= 0 || !p.Has(sk, 19 * 4)) return null;
        int bones = p.I(sk, 0), names = p.I(sk, 1), bind = p.I(sk, 2), rest = p.I(sk, 3), route = p.I(sk, 8), par = p.I(sk, 13);
        if (bones < minBones || bones > 200 || !p.Has(names, bones * 64) || !p.Has(bind, bones * 48) || !p.Has(rest, bones * 48) || !p.Has(route, 256) || !p.Has(par, bones)) return null;

        var meshes = new List<CharMesh>();
        for (int k = 0; k < n; k++)
        {
            int o = p.I(list, k);
            if (o <= 0 || !p.Has(o, 64) || p.U(o, 0) >> 16 != 8) continue;
            int rec = p.I(o, 10);
            if (rec <= 0 || !p.Has(rec, 4)) continue;
            int side = p.I(rec, 0);
            if (!p.Has(side, 16)) continue;
            int runs = p.I(o, 14), runChunk = p.I(o, 15);
            if (runs is < 0 or > 40 || (runs > 0 && !p.Has(runChunk, runs * 8))) continue;
            var map = new List<int>();
            for (int r = 0; r < runs; r++)
            {
                // ⚠ a RIGID piece says one run too, and its word 15 is the bone itself, not a chunk: read as one, that is
                // whatever chunk 1, 2, 3... holds (in C11's boss level, millions of bones: 8 GB). A vertex counts its bones in bytes.
                int len = p.I(runChunk, r * 2) / 12, from = p.I(runChunk, r * 2 + 1) / 12;
                if (len < 0 || from < 0 || (long)from + len > 256) { map.Clear(); break; }
                for (int j = 0; j < len; j++) map.Add(from + j);
            }
            int m = (int)(p.U(o, 4) >> 16);
            uint w3 = p.U(o, 3);
            meshes.Add(new CharMesh(o, (int)(w3 >> 24), (int)(w3 >> 16 & 0xff), m, name(m), side, p.I(side, 1), p.I(side, 3), runChunk, [.. map]));
        }
        if (meshes.Count == 0) return null;
        return new Character
        {
            Root = root, Meshes = meshes, Route = p.Data(route)[..256].ToArray(),
            Bones = [.. Enumerable.Range(0, bones).Select(b =>
            {
                int q = p.Data(par)[b];
                return new CharBone(MaterialSplit.CStr(p.Data(names), b * 64 + 28, 36), q < bones ? q : -1, p.Matrix(bind, b), p.Matrix(rest, b));
            })],
        };
    }

    // ── the meshes' points ──────────────────────────────────────────────────────────────────

    /// <summary>One corner of a mesh, its bones counted the skeleton's way. <see cref="D"/> gets what the three stored weights leave.</summary>
    public struct Vert
    {
        public Vector3 P, N;
        public Vector2 Uv;
        public (int Bone, float W) A, B, C, D;
        public byte[] Raw;

        public readonly (int Bone, float W) this[int k] => k switch { 0 => A, 1 => B, 2 => C, _ => D };
    }

    /// <summary>A direction as the game keeps it: a colour, so z, y, x and 0..255 for -1..1 (checked against the faces: 0.93).</summary>
    public static Vector3 Dir(ReadOnlySpan<byte> b) => new(b[2] / 127.5f - 1, b[1] / 127.5f - 1, b[0] / 127.5f - 1);

    public static void PutDir(Span<byte> b, Vector3 d)
    {
        float l = d.Length();
        if (l > 1e-6f) d /= l; else d = Vector3.UnitY;
        static byte B(float x) => (byte)Math.Clamp((int)MathF.Round((x + 1) * 127.5f), 0, 255);
        (b[0], b[1], b[2]) = (B(d.Z), B(d.Y), B(d.X));
    }

    public static (Vert[] Verts, int[] Idx) Points(byte[] prm, CharMesh m)
    {
        var p = new Chunks(prm);
        int count = p.I(m.Sidecar, 0);
        var d = p.Data(m.Vertex);
        count = Math.Min(count, d.Length / 52);
        var v = new Vert[count];
        for (int i = 0; i < count; i++)
        {
            var s = d[(i * 52)..];
            var (a, b, c, last) = (One(s, 0, m.Bones), One(s, 1, m.Bones), One(s, 2, m.Bones), One(s, 3, m.Bones));
            v[i] = new Vert
            {
                P = new(F(s, 0), F(s, 4), F(s, 8)), Uv = new(F(s, 36), F(s, 40)), A = a, B = b, C = c, D = last, Raw = s[..52].ToArray(),
                N = Dir(s[28..]),
            };
        }
        var ix = p.Data(m.Index);
        int nIdx = BinaryPrimitives.ReadUInt16LittleEndian(ix[2..]);
        var idx = new int[Math.Min(nIdx, (ix.Length - 4) / 2)];
        for (int i = 0; i < idx.Length; i++) idx[i] = BinaryPrimitives.ReadUInt16LittleEndian(ix[(4 + i * 2)..]);
        return (v, idx);
    }

    /// <summary>One of a vertex's three bones and how much it follows it.</summary>
    static (int, float) One(ReadOnlySpan<byte> v, int k, int[] bones)
    {
        float w = k < 3 ? F(v, 12 + k * 4) : 1 - F(v, 12) - F(v, 16) - F(v, 20);
        if (k == 3 && w < 0.004f) w = 0;
        int slot = v[24 + k] / 3;
        return (slot < bones.Length ? bones[slot] : 0, float.IsFinite(w) && w > 0 ? w : 0);
    }

    static float F(ReadOnlySpan<byte> b, int o) => BinaryPrimitives.ReadSingleLittleEndian(b[o..]);

    /// <summary>The chunks of a .prm.</summary>
    internal sealed class Chunks
    {
        readonly byte[] _b;
        readonly int _toc;
        public readonly int Count;
        public Chunks(byte[] prm)
        {
            _b = prm;
            _toc = BinaryPrimitives.ReadInt32LittleEndian(prm); Count = BinaryPrimitives.ReadInt32LittleEndian(prm.AsSpan(4));
            if (_toc < 0 || Count < 0 || (long)_toc + (long)Count * 16 > prm.Length) throw new InvalidDataException("not a .prm");
        }
        public int Offset(int i) => BinaryPrimitives.ReadInt32LittleEndian(_b.AsSpan(_toc + i * 16));
        public int Size(int i) => BinaryPrimitives.ReadInt32LittleEndian(_b.AsSpan(_toc + i * 16 + 4));
        public ReadOnlySpan<byte> Data(int i)
        {
            int o = Offset(i), n = Size(i);
            return o < 0 || n < 0 || (long)o + n > _b.Length ? [] : _b.AsSpan(o, n);
        }
        public bool Has(int i, int bytes) => i >= 0 && i < Count && Data(i).Length >= bytes;
        public uint U(int i, int word) => BinaryPrimitives.ReadUInt32LittleEndian(Data(i)[(word * 4)..]);
        public int I(int i, int word) => (int)U(i, word);
        public Matrix4x4 Matrix(int i, int at)
        {
            var d = Data(i)[(at * 48)..];
            return new(F(d, 24), F(d, 28), F(d, 32), 0, F(d, 12), F(d, 16), F(d, 20), 0, F(d, 0), F(d, 4), F(d, 8), 0, F(d, 36), F(d, 40), F(d, 44), 1);
        }
    }
}
