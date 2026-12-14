using System.Buffers.Binary;
using System.Numerics;

namespace MiniNinjas.Mods;

/// <summary>One mesh of a thing that is held in the hand (40 bytes a point).</summary>
public sealed record HeldMesh(int Object, int Material, string MaterialName, int Sidecar, int Vertex, int Index, int Count);

/// <summary>
/// Giving a ninja a weapon that somebody else in the game carries.
/// </summary>
/// <remarks>
/// Everything held in a hand is kept the same way: the hand is at 0,0,0 and the thing points up along y (leaning a
/// little, 0.18 x for every y), so one character's weapon sits right in another's hand and only the size can be wrong.
/// The level lists the weapons of EVERYBODY, so what a weapon is drawn with is already there; only the ninja's own
/// weapon is changed, and whoever else carries one keeps theirs.
/// </remarks>
public static class WeaponSwap
{
    /// <summary>A ninja's weapon: what its meshes are drawn with and how many points they have. The first is the one that is replaced.</summary>
    /// <param name="Hide">Do the others go? (A hammer is a handle and a head; a sword has another handle, for when it glows, that stays.)</param>
    sealed record Target((string Material, int Count)[] Meshes, bool Hide);

    static readonly Dictionary<string, Target> Targets = new()
    {
        ["sword"] = new([("Weapons/Sword_Ninja_01_WPN_LN", 244), ("Weapons/Sword_Ninja_01_WPN_LN", 159)], false),
        ["hammer"] = new([("Weapons/Club_Samurai_Large_WPN_LN", 88), ("Weapons/Club_Samurai_Large_WPN_LN", 36), ("Weapons/Club_Samurai_Large_02_WPN_LN", 120)], true),
    };

    /// <summary>Every held thing in a level that has these meshes: the chunk it is in, and the meshes in the order asked for.</summary>
    public static List<(int Root, HeldMesh[] Meshes)> Find(byte[] prm, byte[] mat, (string Material, int Count)[] wanted)
    {
        var p = new Character.Chunks(prm);
        var names = new Dictionary<int, string>();
        string Name(int m) => names.TryGetValue(m, out var n) ? n : names[m] = MaterialSplit.MatMaterial(mat, m)?.Name ?? "";
        var outp = new List<(int, HeldMesh[])>();
        for (int root = 0; root < p.Count; root++)
        {
            if (p.Size(root) != 64 || p.U(root, 0) != 0x00070100) continue;
            int n = p.I(root, 5), list = p.I(root, 6);
            if (n < wanted.Length || n > 16 || !p.Has(list, n * 4)) continue;
            var all = new List<HeldMesh>();
            for (int k = 0; k < n; k++)
            {
                int o = p.I(list, k);
                if (o <= 0 || !p.Has(o, 64) || p.U(o, 0) >> 16 != 8) continue;
                int rec = p.I(o, 10);
                if (rec <= 0 || !p.Has(rec, 4) || !p.Has(p.I(rec, 0), 16)) continue;
                int side = p.I(rec, 0), v = p.I(side, 1), count = p.I(side, 0);
                if (!p.Has(v, count * 40) || !p.Has(p.I(side, 3), 4)) continue;
                int m = (int)(p.U(o, 4) >> 16);
                all.Add(new(o, m, Name(m), side, v, p.I(side, 3), count));
            }
            var mine = new List<HeldMesh>();
            foreach (var (material, count) in wanted)
                if (all.FirstOrDefault(m => m.Count == count && m.MaterialName == material && !mine.Any(x => x.Vertex == m.Vertex)) is { } hit) mine.Add(hit);
            if (mine.Count == wanted.Length) outp.Add((root, [.. mine]));
        }
        return outp;
    }

    /// <summary>The points (40 bytes each) and triangles of some of a level's meshes, as one.</summary>
    public static (byte[] Points, int[] Triangles) Read(byte[] prm, IEnumerable<HeldMesh> meshes)
    {
        var p = new Character.Chunks(prm);
        var points = new List<byte>(); var tris = new List<int>();
        foreach (var m in meshes)
        {
            int first = points.Count / 40;
            points.AddRange(p.Data(m.Vertex)[..(m.Count * 40)]);
            var ix = p.Data(m.Index);
            int n = Math.Min(BinaryPrimitives.ReadUInt16LittleEndian(ix[2..]), (ix.Length - 4) / 2);
            for (int i = 0; i < n; i++) tris.Add(first + BinaryPrimitives.ReadUInt16LittleEndian(ix[(4 + i * 2)..]));
        }
        return ([.. points], [.. tris]);
    }

    /// <summary>The chunks of a level that change when the ninja whose <paramref name="weapon"/> it is carries this instead.</summary>
    public static ChunkEdit[] Patch(byte[] prm, byte[] mat, string weapon, WeaponSkin skin, Action<string>? log = null)
    {
        if (!Targets.TryGetValue(weapon, out var target)) throw new InvalidDataException($"no weapon called \"{weapon}\"");
        var p = new Character.Chunks(prm);
        var outp = new SortedDictionary<int, byte[]>();
        int? material = skin.Donor.Length == 0 ? null : Find(prm, mat, skin.Donor) is [var d, ..] ? d.Meshes[0].Material : -1;
        if (material == -1) { log?.Invoke("what it is drawn with is not in this level: left alone"); return []; }
        foreach (var (root, meshes) in Find(prm, mat, target.Meshes))
        {
            var m = meshes[0];
            foreach (var other in meshes.Skip(1))
                if (target.Hide) outp[other.Vertex] = new byte[p.Size(other.Vertex)];
                else if (skin.Fittings is { } metal) outp[other.Vertex] = WeaponSkin.Coloured(p.Data(other.Vertex).ToArray(), other.Count, metal);
            // (the game rounds them up to 16, so this does too)
            var points = new byte[(skin.Points.Length + 15) / 16 * 16];
            skin.Points.CopyTo(points, 0);
            outp[m.Vertex] = points;
            outp[m.Index] = Prm.BuildIndex(skin.Triangles, BinaryPrimitives.ReadUInt16LittleEndian(p.Data(m.Index)));
            var side = p.Data(m.Sidecar).ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(side, skin.Points.Length / 40);
            BinaryPrimitives.WriteInt32LittleEndian(side.AsSpan(8), skin.Points.Length / 40);
            outp[m.Sidecar] = side;
            if (material is { } mine && mine != m.Material)
            {
                var o = p.Data(m.Object).ToArray();
                BinaryPrimitives.WriteUInt32LittleEndian(o.AsSpan(16), (p.U(m.Object, 4) & 0xffff) | (uint)mine << 16);
                outp[m.Object] = o;
            }
            // how big the whole of it is, so a longer one is not taken for out of sight
            var (lo, hi) = skin.Box();
            var r = p.Data(root).ToArray();
            for (int k = 0; k < 3; k++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(r.AsSpan(32 + k * 4), Math.Min(lo[k], BinaryPrimitives.ReadSingleLittleEndian(r.AsSpan(32 + k * 4))));
                BinaryPrimitives.WriteSingleLittleEndian(r.AsSpan(44 + k * 4), Math.Max(hi[k], BinaryPrimitives.ReadSingleLittleEndian(r.AsSpan(44 + k * 4))));
            }
            outp[root] = r;
        }
        return [.. outp.Select(x => new ChunkEdit(x.Key, x.Value))];
    }
}

/// <summary>Somebody's weapon, made to fit a ninja's hand.</summary>
public sealed class WeaponSkin
{
    /// <summary>The meshes whose picture it wears (found again in every level), or none when it wears the ninja's own weapon's.</summary>
    public required (string Material, int Count)[] Donor { get; init; }
    /// <summary>40 bytes a point, as the game has them.</summary>
    public required byte[] Points { get; init; }
    public required int[] Triangles { get; init; }
    public required Rgba Picture { get; init; }
    /// <summary>The colour (0xRRGGBB) of a sword's fittings, for the handle that shows on its own when it is put away. Null: left as it is.</summary>
    public int? Fittings { get; init; }

    public Vector3 At(int i) => new(F(i, 0), F(i, 4), F(i, 8));
    public Vector2 Uv(int i) => new(F(i, 20), F(i, 24));
    /// <summary>The colour of a point, that its picture is multiplied by.</summary>
    public Vector3 Colour(int i) => new Vector3(Points[i * 40 + 18], Points[i * 40 + 17], Points[i * 40 + 16]) / 255;
    float F(int i, int o) => BinaryPrimitives.ReadSingleLittleEndian(Points.AsSpan(i * 40 + o));

    public (Vector3 Lo, Vector3 Hi) Box()
    {
        var lo = new Vector3(float.MaxValue); var hi = new Vector3(float.MinValue);
        for (int i = 0; i < Points.Length / 40; i++) { lo = Vector3.Min(lo, At(i)); hi = Vector3.Max(hi, At(i)); }
        return (lo, hi);
    }

    /// <summary>
    /// Stood up the way every held thing is (<see cref="WeaponSwap"/>): its handle, along <paramref name="axis"/>
    /// through <paramref name="grip"/>, becomes the hand's line, and the grip goes to the hand. For one its own
    /// character holds some other way: the Lumbering Fool's sword lies at a slant, its handle 60 away from his hand.
    /// </summary>
    /// <remarks>The light on it turns with it: the direction each point faces is in bytes 12-14 (z, y, x, 0 to 255).</remarks>
    public static byte[] Turned(byte[] points, Vector3 axis, Vector3 grip)
    {
        Vector3 from = Vector3.Normalize(axis), to = Vector3.Normalize(new Vector3(0.18f, 1, 0));
        float dot = Vector3.Dot(from, to);
        // ⚠ the very other way about (Hiro's hat paddle hangs from his hand, its blade down) has no shortest turn: it
        // goes over sideways, its front staying its front
        var turn = dot < -0.9999f
            ? Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(Vector3.UnitZ, to)), MathF.PI)
            : Quaternion.Normalize(new Quaternion(Vector3.Cross(from, to), 1 + dot));
        var d = (byte[])points.Clone();
        for (int o = 0; o + 40 <= d.Length; o += 40)
        {
            var at = Vector3.Transform(new Vector3(BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(o)), BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(o + 4)), BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(o + 8))) - grip, turn);
            for (int k = 0; k < 3; k++) BinaryPrimitives.WriteSingleLittleEndian(d.AsSpan(o + k * 4), at[k]);
            var n = Vector3.Transform(new Vector3(d[o + 14], d[o + 13], d[o + 12]) / 127.5f - Vector3.One, turn);
            (d[o + 14], d[o + 13], d[o + 12]) = (B(n.X), B(n.Y), B(n.Z));
        }
        return d;
        static byte B(float v) => (byte)Math.Clamp(MathF.Round((v + 1) * 127.5f), 0, 255);
    }

    /// <summary>The colour of every point (the picture is multiplied by it) times <paramref name="by"/> (red, green, blue).</summary>
    public static byte[] Tinted(byte[] points, Vector3 by)
    {
        var d = (byte[])points.Clone();
        static byte B(float v) => (byte)Math.Clamp(MathF.Round(v), 0, 255);
        for (int o = 16; o + 24 <= d.Length; o += 40)
            (d[o + 2], d[o + 1], d[o]) = (B(d[o + 2] * by.X), B(d[o + 1] * by.Y), B(d[o] * by.Z));
        return d;
    }

    /// <summary>Made this much bigger or smaller, and moved (in the hand: up along it, and sideways).</summary>
    public static byte[] Fit(byte[] points, float size, Vector3 move)
    {
        var d = (byte[])points.Clone();
        for (int o = 0; o + 40 <= d.Length; o += 40)
            for (int k = 0; k < 3; k++)
                BinaryPrimitives.WriteSingleLittleEndian(d.AsSpan(o + k * 4), BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(o + k * 4)) * size + move[k]);
        return d;
    }

    /// <summary>
    /// The points with everything that has a colour in another one. ⚠ The samurai's swords and Hiro's have the same
    /// picture: the gold on theirs and the steel on his is a colour in the points (what has none is white).
    /// </summary>
    public static byte[] Coloured(byte[] points, int count, int rgb)
    {
        var d = (byte[])points.Clone();
        for (int o = 16; o + 24 <= d.Length && o < count * 40; o += 40)
            if ((d[o] & d[o + 1] & d[o + 2]) != 255) (d[o], d[o + 1], d[o + 2]) = ((byte)rgb, (byte)(rgb >> 8), (byte)(rgb >> 16));
        return d;
    }

    // ── kept on disk ────────────────────────────────────────────────────────────────────────

    public void Save(string path)
    {
        using (var w = new BinaryWriter(File.Create(path + ".part")))
        {
            w.Write("weapon-2");
            w.Write(Fittings ?? -1);
            w.Write(Donor.Length); foreach (var (m, n) in Donor) { w.Write(m); w.Write(n); }
            w.Write(Points.Length); w.Write(Points);
            w.Write(Triangles.Length); foreach (int t in Triangles) w.Write((ushort)t);
            var png = Png.Encode(Picture);
            w.Write(png.Length); w.Write(png);
        }
        File.Move(path + ".part", path, overwrite: true);
    }

    public static WeaponSkin Load(string path)
    {
        using var r = new BinaryReader(File.OpenRead(path));
        if (r.ReadString() != "weapon-2") throw new InvalidDataException("not a weapon skin");
        int metal = r.ReadInt32();
        var donor = new (string, int)[r.ReadInt32()]; for (int i = 0; i < donor.Length; i++) donor[i] = (r.ReadString(), r.ReadInt32());
        var points = r.ReadBytes(r.ReadInt32());
        var tris = new int[r.ReadInt32()]; for (int i = 0; i < tris.Length; i++) tris[i] = r.ReadUInt16();
        return new WeaponSkin { Fittings = metal < 0 ? null : metal, Donor = donor, Points = points, Triangles = tris, Picture = Png.Decode(r.ReadBytes(r.ReadInt32())) };
    }
}
