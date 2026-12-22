using System.Buffers.Binary;
using System.Numerics;

namespace MiniNinjas.Mods;

/// <summary>
/// Puts one character's model on another one's skeleton: a Tengu that moves with Futo's animations.
/// </summary>
/// <remarks>
/// ⚠ THE SKELETON IS NOT TOUCHED. Futo keeps his 51 bones (the hammer, the hat and the game's own code count on
/// them), and every animation of his carries the length of every one of his bones, so a Tengu skeleton would
/// be pulled to Futo's size anyway. The Tengu's points are moved to where Futo's bones are instead: every bone's
/// piece is turned and stretched onto Futo's bone of the same name.
/// </remarks>
public static class CharacterSwap
{
    /// <summary>
    /// What a bone of the donor's is called on the one wearing it. ⚠ A FACE IS THE HEAD'S, ALL OF IT: the same names sit
    /// elsewhere in another face (Ashida's eyes are 13 units lower on his head than Hiro's, the Master's 9; a beak is not a
    /// chin). Put on Hiro's face bones, their brows sank into the head and their eyes stood on end (the author 2026-12-16), and
    /// every blink would swing the lids about a place above them. So it keeps its own shape, and doesn't blink.
    /// </summary>
    static string Called(string bone) => bone.StartsWith("fa_", StringComparison.Ordinal) ? "HEAD" : bone;

    /// <summary>Which of <paramref name="on"/>'s bones each of the donor's goes by: the same name, else its parent's.</summary>
    public static int[] BoneMap(Character donor, Character on)
    {
        var map = new int[donor.Bones.Length];
        for (int b = 0; b < map.Length; b++)
        {
            int at = b, to = -1;
            for (; at >= 0 && to < 0; at = donor.Bones[at].Parent)
                to = on.Bone(Called(donor.Bones[at].Name));
            map[b] = Math.Max(to, 0);
        }
        return map;
    }

    static readonly (string Bone, string To)[] Along =
    [
        ("PELVIS", "SPINE"), ("SPINE", "SPINE_1"), ("SPINE_1", "NECK"), ("NECK", "HEAD"),
        ("LEFT_CLAVICLE", "LEFT_UPPER_ARM"), ("LEFT_UPPER_ARM", "LEFT_FOREARM"), ("LEFT_FOREARM", "LEFT_HAND"), ("LEFT_HAND", "LEFT_FINGER_2"),
        ("RIGHT_CLAVICLE", "RIGHT_UPPER_ARM"), ("RIGHT_UPPER_ARM", "RIGHT_FOREARM"), ("RIGHT_FOREARM", "RIGHT_HAND"), ("RIGHT_HAND", "RIGHT_FINGER_2"),
        ("LEFT_THIGH", "LEFT_CALF"), ("LEFT_CALF", "LEFT_FOOT"),
        ("RIGHT_THIGH", "RIGHT_CALF"), ("RIGHT_CALF", "RIGHT_FOOT"),
        ("LEFT_FINGER_0", "LEFT_FINGER_0_1"), ("LEFT_FINGER_1", "LEFT_FINGER_1_1"), ("LEFT_FINGER_2", "LEFT_FINGER_2_1"), ("LEFT_FINGER_3", "LEFT_FINGER_3_1"),
        ("RIGHT_FINGER_0", "RIGHT_FINGER_0_1"), ("RIGHT_FINGER_1", "RIGHT_FINGER_1_1"), ("RIGHT_FINGER_2", "RIGHT_FINGER_2_1"), ("RIGHT_FINGER_3", "RIGHT_FINGER_3_1"),
    ];

    /// <summary>How the one wearing it stands when their neck is straight, as it is in all their animations (Futo's model has it bent).</summary>
    static Matrix4x4[] Standing(Character on)
    {
        var w = new Matrix4x4[on.Bones.Length];
        for (int b = 0; b < w.Length; b++)
        {
            var (name, parent, world, rest) = on.Bones[b];
            if (parent < 0 || parent >= b) { w[b] = world; continue; }
            if (name is "NECK" or "HEAD") rest = Matrix4x4.CreateTranslation(rest.Translation);
            w[b] = rest * w[parent];
        }
        return w;
    }

    /// <summary>For every bone of the donor, how its piece moves from the donor's model to the model of the one wearing it.</summary>
    /// <param name="size">How much bigger the wearer is, sideways of the bones.</param>
    /// <param name="head">How much bigger their head is (NaN: as <paramref name="size"/>).</param>
    /// <param name="tilt">How far the head looks down (Futo looks at the ground when he stands).</param>
    public static Matrix4x4[] Fit(Character donor, Character on, int[] map, float size = 1.15f, float head = float.NaN, float tilt = 0.2f)
    {
        if (float.IsNaN(head)) head = size;
        var stand = Standing(on);
        var turn = new Matrix4x4[donor.Bones.Length];
        var outp = new Matrix4x4[donor.Bones.Length];
        for (int b = 0; b < donor.Bones.Length; b++)
        {
            var bone = donor.Bones[b];
            var from = bone.World.Translation;
            int to = map[b];
            bool own = on.Bones[to].Name == bone.Name;
            // the toes stay on the foot (a bird's are nowhere near a person's)
            if ((!own || bone.Name.EndsWith("_TOE", StringComparison.Ordinal)) && bone.Parent >= 0 && bone.Parent < b) { outp[b] = outp[bone.Parent]; turn[b] = turn[bone.Parent]; continue; }
            var at = stand[to].Translation;
            var m = Matrix4x4.CreateScale(size);
            var t = Matrix4x4.Identity;
            if (Along.FirstOrDefault(a => a.Bone == bone.Name) is { To: { } next } && donor.Bone(next) is >= 0 and var dn && on.Bone(next) is >= 0 and var tn)
            {
                var d = donor.Bones[dn].World.Translation - from; var e = stand[tn].Translation - at;
                float len = e.Length() / Math.Max(d.Length(), 1e-3f);
                t = Turn(Vector3.Normalize(d), Vector3.Normalize(e));
                m = Stretch(Vector3.Normalize(d), len, size) * t;
            }
            // flat on the ground, whichever way the leg comes down on it
            else if (bone.Name.EndsWith("_FOOT", StringComparison.Ordinal)) m = Stretch(Vector3.UnitY, at.Y / Math.Max(from.Y, 1f), size);
            else if (bone.Parent >= 0 && bone.Parent < b && bone.Name != "HEAD") { t = turn[bone.Parent]; m *= t; }
            // Futo looks at the ground when he stands, and a beak is a long thing to look at the ground with
            else if (bone.Name == "HEAD") { t = Matrix4x4.CreateRotationX(tilt); m = Matrix4x4.CreateScale(head) * t; }
            turn[b] = t;
            outp[b] = Matrix4x4.CreateTranslation(-from) * m * Matrix4x4.CreateTranslation(at);
            // it was fitted to the one wearing it standing; the model is kept with the neck bent
            if (Matrix4x4.Invert(stand[to], out var inv)) outp[b] *= inv * on.Bones[to].World;
        }
        return outp;
    }

    /// <summary>The shortest turn that takes one direction to another.</summary>
    static Matrix4x4 Turn(Vector3 a, Vector3 b)
    {
        float d = Vector3.Dot(a, b);
        if (d > 0.99999f) return Matrix4x4.Identity;
        if (d < -0.9999f) return Matrix4x4.CreateRotationX(MathF.PI);
        var ax = Vector3.Normalize(Vector3.Cross(a, b));
        return Matrix4x4.CreateFromAxisAngle(ax, MathF.Acos(Math.Clamp(d, -1, 1)));
    }

    /// <summary><paramref name="along"/> times longer along a direction, <paramref name="across"/> times wider.</summary>
    static Matrix4x4 Stretch(Vector3 dir, float along, float across)
    {
        float k = along - across;
        return new(across + k * dir.X * dir.X, k * dir.X * dir.Y, k * dir.X * dir.Z, 0,
                   k * dir.Y * dir.X, across + k * dir.Y * dir.Y, k * dir.Y * dir.Z, 0,
                   k * dir.Z * dir.X, k * dir.Z * dir.Y, across + k * dir.Z * dir.Z, 0, 0, 0, 0, 1);
    }

    /// <summary>The donor's points, moved onto the one wearing it, their bones counted the wearer's way.</summary>
    public static Character.Vert[] Move(Character.Vert[] verts, Matrix4x4[] fit, int[] map)
    {
        var outp = new Character.Vert[verts.Length];
        for (int i = 0; i < verts.Length; i++)
        {
            var v = verts[i];
            Vector3 p = default, n = default;
            float sum = 0;
            for (int k = 0; k < 4; k++)
            {
                var (b, w) = v[k];
                if (w <= 0) continue;
                p += w * Vector3.Transform(v.P, fit[b]);
                n += w * Vector3.TransformNormal(v.N, fit[b]);
                sum += w;
            }
            if (sum <= 0) { p = Vector3.Transform(v.P, fit[v.A.Bone]); n = v.N; sum = 1; }
            v.P = p / sum; v.N = n;
            v.A.Bone = map[v.A.Bone]; v.B.Bone = map[v.B.Bone]; v.C.Bone = map[v.C.Bone]; v.D.Bone = map[v.D.Bone];
            outp[i] = v;
        }
        return outp;
    }

    /// <summary>How a point's directions (which way it faces) come out, given where its bones take it.</summary>
    public delegate Vector3 Turner(ReadOnlySpan<byte> dir);
    public static Turner Turned(Character.Vert v, Matrix4x4[] fit) => dir =>
    {
        var d = Character.Dir(dir); Vector3 n = default;
        for (int k = 0; k < 4; k++) if (v[k].W > 0) n += v[k].W * Vector3.TransformNormal(d, fit[v[k].Bone]);
        return n.LengthSquared() > 1e-8f ? n : d;
    };

    // ── into a level ────────────────────────────────────────────────────────────────────────

    static readonly string[] Legs = ["THIGH", "CALF", "FOOT", "TOE"];

    /// <summary>
    /// The chunks of a level's .prm that change when a ninja wears <paramref name="skin"/> (none: they are not in it).
    /// </summary>
    /// <remarks>
    /// ⚠ NOTHING BUT POINTS AND TRIANGLES IS WRITTEN. Which bones a mesh may use is a list the game shares between
    /// characters, so it stays as it is, and a point on a bone that is not in it rides the next one up (the far-away
    /// copy has no fingers, the one sitting in the boat no legs: those are left out).
    /// <para>
    /// ⚠ A BODY IN PIECES (Hiro's, 2026-12-12): a mesh may use only so many bones, so his legs are a mesh of their own
    /// (and his hands and face, and his feet). The look's legs go in the mesh with his legs' bones, the rest in the
    /// body; his other pieces are not shown.
    /// </para>
    /// <para>
    /// ⚠ THE BOAT STAYS: in the boat look a ninja sits in their hat (a mesh of theirs, with the sign on it). Hidden
    /// with the hats before 2026-12-12, so a Tengu Futo sat on the water.
    /// </para>
    /// <para>
    /// A LOOK MADE FOR THIS VERY SKELETON (<see cref="CharacterSkin.Fine"/>: Hiro's outfits from the mobile game) moves with
    /// every bone of it: what the body's mesh has no bones for (his thumbs and fingertips, the eyelids, the eyes) goes in the
    /// piece of his that has them.
    /// </para>
    /// </remarks>
    public static ChunkEdit[] Patch(byte[] prm, byte[] mat, CharacterSkin skin, Action<string>? log = null)
    {
        var outp = new SortedDictionary<int, byte[]>();
        var p = new Character.Chunks(prm);
        var theirs = new HashSet<int>();
        uint? drawnWith = null;
        foreach (var c in Character.Find(prm, mat, skin.Material))
        {
            if (!c.Bones.Select(b => b.Name).SequenceEqual(skin.Bones)) { log?.Invoke($"character {c.Root} has other bones ({c.Bones.Length}): left alone"); continue; }
            int Points(CharMesh m) => p.I(m.Sidecar, 0);
            bool HasLegs(CharMesh m) => m.Bones.Any(b => c.Bones[b].Name.EndsWith("_CALF", StringComparison.Ordinal));
            var looks = c.Meshes.GroupBy(m => (m.Variant, m.Lod)).ToList();
            // the biggest mesh of every look (with a hat, in the boat...) and distance is the body; the rest are
            // the hat, the mask and the like, and are not shown
            var bodies = looks.Select(g => g.MaxBy(Points)!).Where(m => Points(m) > 800).ToList();
            var body = bodies.Select(m => m.Vertex).ToHashSet();
            if (body.Count == 0) continue;
            var picture = MaterialSplit.MatDiffuseTxid(mat, bodies[0].Material);
            theirs.Add(c.Root);
            drawnWith ??= picture;
            var legs = new HashSet<int>();
            foreach (var b in bodies.Where(b => !HasLegs(b)))
                if (looks.First(g => g.Key == (b.Variant, b.Lod)).Where(m => !body.Contains(m.Vertex) && HasLegs(m) && MaterialSplit.MatDiffuseTxid(mat, m.Material) == picture).MaxBy(Points) is { } l)
                    legs.Add(l.Vertex);
            var boat = c.Meshes.Where(m => m.MaterialName.Contains("Boat", StringComparison.OrdinalIgnoreCase)).ToList();
            var keep = c.Meshes.Where(m => boat.Any(b => b.Variant == m.Variant && b.Bones.SequenceEqual(m.Bones)) || skin.Keep.Any(k => m.MaterialName.Contains(k, StringComparison.OrdinalIgnoreCase)))
                               .Select(m => m.Vertex).ToHashSet();
            foreach (int v in c.Meshes.Select(m => m.Vertex).Distinct())
                if (!body.Contains(v) && !legs.Contains(v) && !keep.Contains(v)) outp[v] = new byte[p.Size(v)];

            // the pieces of his that can take the rest, and the triangles they get. ⚠ One list of triangles is drawn near (the
            // hands' 27 bones) and far away (the same hands, only 3), from points of their own: what a piece knows is what its
            // near one knows, and whatever goes in it goes in both
            var small = !skin.Fine ? [] : c.Meshes.Where(m => m.Bones.Length > 0 && !body.Contains(m.Vertex) && !legs.Contains(m.Vertex) && !keep.Contains(m.Vertex)
                                                             && MaterialSplit.MatDiffuseTxid(mat, m.Material) == picture).GroupBy(m => m.Index).Select(g => (Index: g.Key, All: g.ToList(), g.MaxBy(m => m.Bones.Length)!.Bones)).ToList();
            var taken = new Dictionary<int, List<int>>();

            var isLeg = c.Bones.Select(b => Legs.Any(l => b.Name.Contains(l, StringComparison.Ordinal))).ToArray();
            bool Leg(int v) => isLeg[skin.Points[v * 52 + 24]];
            foreach (var same in c.Meshes.Where(m => body.Contains(m.Vertex) || legs.Contains(m.Vertex)).GroupBy(m => m.Index))
            {
                // the legs' mesh: the look's legs. A body with legs: all of it. One without: all but the legs.
                bool onlyLegs = same.Any(m => legs.Contains(m.Vertex)), all = !onlyLegs && same.All(HasLegs);
                var tris = new List<int>(skin.Triangles.Length);
                // (a piece shown in every look this mesh is shown in: else something would be missing from one of them)
                var with = small.Where(p => same.All(s => p.All.Any(x => x.Variant == s.Variant && x.Lod == s.Lod))).ToList();
                var fresh = with.Where(p => !taken.ContainsKey(p.Index)).Select(p => p.Index).ToHashSet();
                var known = same.MaxBy(m => m.Bones.Length)!.Bones;
                for (int t = 0; t + 2 < skin.Triangles.Length; t += 3)
                {
                    var (x, y, z) = (skin.Triangles[t], skin.Triangles[t + 1], skin.Triangles[t + 2]);
                    bool leg = (Leg(x) ? 1 : 0) + (Leg(y) ? 1 : 0) + (Leg(z) ? 1 : 0) >= 2;
                    if (!all && leg != onlyLegs) continue;
                    if (with.Count > 0 && !Knows(skin.Points, x, y, z, known) && with.Find(p => Knows(skin.Points, x, y, z, p.Bones)) is { All: not null } better)
                    {
                        if (!fresh.Contains(better.Index)) continue;
                        if (!taken.TryGetValue(better.Index, out var its)) taken[better.Index] = its = [];
                        its.Add(x); its.Add(y); its.Add(z);
                        continue;
                    }
                    tris.Add(x); tris.Add(y); tris.Add(z);
                }
                outp[same.Key] = Prm.BuildIndex(tris, BinaryPrimitives.ReadUInt16LittleEndian(p.Data(same.Key)));
                foreach (var m in same.DistinctBy(m => m.Vertex)) outp[m.Vertex] = Worn(skin.Points, m, c);
                foreach (var m in same.DistinctBy(m => m.Sidecar))
                {
                    var side = p.Data(m.Sidecar).ToArray();
                    BinaryPrimitives.WriteInt32LittleEndian(side, skin.Points.Length / 52);
                    BinaryPrimitives.WriteInt32LittleEndian(side.AsSpan(8), skin.Points.Length / 52);
                    outp[m.Sidecar] = side;
                }
            }
            foreach (var (index, all) in taken)
            {
                var its = small.First(p => p.Index == index).All;
                // only the points it draws: there are up to five such pieces for every look of his
                var used = all.Distinct().Order().ToArray();
                var at = used.Select((x, i) => (x, i)).ToDictionary(x => x.x, x => x.i);
                var points = new byte[used.Length * 52];
                for (int i = 0; i < used.Length; i++) skin.Points.AsSpan(used[i] * 52, 52).CopyTo(points.AsSpan(i * 52));
                outp[index] = Prm.BuildIndex([.. all.Select(x => at[x])], BinaryPrimitives.ReadUInt16LittleEndian(p.Data(index)));
                foreach (var m in its.DistinctBy(m => m.Vertex)) outp[m.Vertex] = Worn(points, m, c);
                foreach (var m in its.DistinctBy(m => m.Sidecar))
                {
                    var side = p.Data(m.Sidecar).ToArray();
                    BinaryPrimitives.WriteInt32LittleEndian(side, used.Length);
                    BinaryPrimitives.WriteInt32LittleEndian(side.AsSpan(8), used.Length);
                    outp[m.Sidecar] = side;
                }
            }
        }
        if (drawnWith is { } pic && (skin.NoTie || skin.Own is { Length: 4 })) OwnThings(p, mat, pic, theirs, skin.Own, skin.NoTie, outp, log);
        return [.. outp.Select(x => new ChunkEdit(x.Key, x.Value))];
    }

    /// <summary>Does a mesh have every bone that the three corners of a triangle follow?</summary>
    static bool Knows(byte[] points, int x, int y, int z, int[] bones)
    {
        foreach (int v in (ReadOnlySpan<int>)[x, y, z])
        {
            float rest = 1;
            for (int k = 0; k < 4; k++)
            {
                float w = k < 3 ? BinaryPrimitives.ReadSingleLittleEndian(points.AsSpan(v * 52 + 12 + k * 4)) : rest;
                rest -= w;
                if (w > 0.02f && !bones.Contains(points[v * 52 + 24 + k])) return false;
            }
        }
        return true;
    }

    /// <summary>
    /// The other things drawn with the ninja's picture (Hiro's: the cloth ribbon on his headband, and a see-through
    /// copy of him with its eyes) find it where the sheet keeps it (<see cref="CharacterSkin.Own"/>), so they look as
    /// they did. ⚠ Only where on the picture changes: the ribbon is moved by the game's cloth, its points stay.
    /// <para>
    /// ⚠ A LOOK WITHOUT THE RIBBON (<see cref="CharacterSkin.NoTie"/>; the author 2026-12-16: a villager, the samurai and Ashida
    /// wear no head tie) has its TRIANGLES made nothing, its points left as they are: the game's cloth moves the points
    /// by a list of its own (in the level's .PRP: which hang on which, and the triangles it works the light out with), and
    /// takes the model's triangle list for nothing but drawing. Points at nothing would be links of no length.
    /// </para>
    /// </summary>
    static void OwnThings(Character.Chunks p, byte[] mat, uint picture, HashSet<int> theirs, float[]? own, bool noTie, SortedDictionary<int, byte[]> outp, Action<string>? log)
    {
        var done = new HashSet<int>();
        for (int root = 0; root < p.Count; root++)
        {
            if (theirs.Contains(root) || p.Size(root) != 64 || p.U(root, 0) != 0x00070100) continue;
            int n = p.I(root, 5), list = p.I(root, 6);
            if (n <= 0 || n > 16 || !p.Has(list, n * 4)) continue;
            for (int k = 0; k < n; k++)
            {
                int o = p.I(list, k);
                if (o <= 0 || !p.Has(o, 64) || p.U(o, 0) >> 16 != 8) continue;
                int rec = p.I(o, 10);
                if (rec <= 0 || !p.Has(rec, 4) || !p.Has(p.I(rec, 0), 16)) continue;
                int side = p.I(rec, 0), v = p.I(side, 1), count = p.I(side, 0);
                // (40 bytes a point: a thing that stands as it is, not one with bones)
                if (count <= 0 || p.Size(v) < count * 40 || p.Size(v) >= count * 52 || outp.ContainsKey(v) || !done.Add(v)) continue;
                if (MaterialSplit.MatDiffuseTxid(mat, (int)(p.U(o, 4) >> 16)) != picture) continue;
                var d = p.Data(v).ToArray();
                int tris = p.I(side, 3);
                if (noTie && IsCloth(d, count) && p.Has(tris, 4))
                {
                    outp[tris] = Nothing(p.Data(tris));
                    log?.Invoke($"model {root}: the ribbon, not worn with this");
                    continue;
                }
                if (own is null) continue;
                for (int i = 0; i < count; i++)
                {
                    float u = BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(i * 40 + 20)), w = BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(i * 40 + 24));
                    BinaryPrimitives.WriteSingleLittleEndian(d.AsSpan(i * 40 + 20), own[0] + Math.Clamp(u, 0, 1) * own[2]);
                    BinaryPrimitives.WriteSingleLittleEndian(d.AsSpan(i * 40 + 24), own[1] + Math.Clamp(w, 0, 1) * own[3]);
                }
                outp[v] = d;
                log?.Invoke($"model {root}: drawn with the ninja's picture, which it still finds");
            }
        }
    }

    /// <summary>
    /// Is a model of 40-byte points a cloth's: every point twice, the second half (its back) where the first is. The game
    /// moves those every frame.
    /// </summary>
    public static bool IsCloth(ReadOnlySpan<byte> points, int count)
    {
        if (count < 8 || count % 2 != 0 || points.Length / count != 40) return false;
        // (a piece a mod hid: every point in one place)
        if (!points.ContainsAnyExcept((byte)0)) return false;
        for (int i = 0; i < count / 2; i++)
            for (int k = 0; k < 3; k++)
                if (MathF.Abs(BinaryPrimitives.ReadSingleLittleEndian(points[(i * 40 + k * 4)..]) - BinaryPrimitives.ReadSingleLittleEndian(points[((i + count / 2) * 40 + k * 4)..])) > 1e-3f) return false;
        return true;
    }

    /// <summary>A triangle list as long as this one that draws nothing: every triangle is its first point, three times.</summary>
    static byte[] Nothing(ReadOnlySpan<byte> list)
    {
        var d = list.ToArray();
        int n = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(2));
        for (int t = 0; t + 2 < n && 4 + (t + 3) * 2 <= d.Length; t += 3)
        {
            d.AsSpan(4 + t * 2, 2).CopyTo(d.AsSpan(6 + t * 2));
            d.AsSpan(4 + t * 2, 2).CopyTo(d.AsSpan(8 + t * 2));
        }
        return d;
    }

    /// <summary>The points with their bones counted the way one mesh counts them.</summary>
    static byte[] Worn(byte[] points, CharMesh m, Character c)
    {
        var slot = new byte[c.Bones.Length];
        for (int b = 0; b < slot.Length; b++)
        {
            int at = b, s = -1;
            for (; at >= 0 && s < 0; at = c.Bones[at].Parent) s = Array.IndexOf(m.Bones, at);
            slot[b] = (byte)(Math.Max(s, 0) * 3);
        }
        var d = (byte[])points.Clone();
        for (int o = 24; o + 4 <= d.Length; o += 52)
            for (int k = 0; k < 4; k++) d[o + k] = d[o + k] < slot.Length ? slot[d[o + k]] : (byte)0;
        return d;
    }
}

/// <summary>Another character's look, ready for a ninja to wear: its model on the ninja's bones, its pictures on one sheet.</summary>
public sealed class CharacterSkin
{
    /// <summary>The material of the ninja who wears it.</summary>
    public required string Material { get; init; }
    /// <summary>The name of their picture (Futo's is his material's; Hiro's is "MiniNinja01").</summary>
    public string PictureName { get => _picture ?? Material; init => _picture = value; }
    string? _picture;
    /// <summary>What of theirs stays, by its material (Hiro's backpack).</summary>
    public string[] Keep { get; init; } = [];
    /// <summary>Where on the sheet their own picture is (x, y, width, height, 0..1), for their other things drawn with it; null: nowhere.</summary>
    public float[]? Own { get; init; }
    /// <summary>The ribbon on their head goes with this look: it is not drawn.</summary>
    public bool NoTie { get; init; }
    /// <summary>It was made for the wearer's very skeleton: its fingers, eyelids and eyes move with theirs.</summary>
    public bool Fine { get; init; }
    /// <summary>The wearer's bones, in order. A character with any others is left alone.</summary>
    public required string[] Bones { get; init; }
    /// <summary>52 bytes a point, as the game has them, except that the four bones are the skeleton's own numbers. The first is the one it follows most.</summary>
    public required byte[] Points { get; init; }
    public required int[] Triangles { get; init; }
    public required Rgba Picture { get; init; }

    /// <summary>One of the character's meshes, and the part of the sheet its picture is on (0..1).</summary>
    public sealed record Piece(CharMesh Mesh, float X, float Y, float W, float H, bool BothSides);

    /// <summary>A donor out of a level, fitted onto the wearer.</summary>
    /// <param name="size">How much bigger the wearer is, sideways of the bones; <paramref name="head"/> and <paramref name="tilt"/> the same for the head (<see cref="CharacterSwap.Fit"/>).</param>
    public static CharacterSkin Make(string material, byte[] prm, Character donor, Character on, IEnumerable<Piece> pieces, Rgba picture,
                                     float size = 1.15f, float head = float.NaN, float tilt = 0.2f)
    {
        var map = CharacterSwap.BoneMap(donor, on);
        var fit = CharacterSwap.Fit(donor, on, map, size, head, tilt);
        var points = new List<byte>(); var tris = new List<int>();
        foreach (var piece in pieces)
        {
            var (from, idx) = Character.Points(prm, piece.Mesh);
            var moved = CharacterSwap.Move(from, fit, map);
            for (int side = 0; side < (piece.BothSides ? 2 : 1); side++)
            {
                int first = points.Count / 52;
                for (int i = 0; i < moved.Length; i++)
                {
                    var v = moved[i]; var raw = (byte[])v.Raw.Clone();
                    var by = Enumerable.Range(0, 4).Select(k => v[k]).Where(x => x.W > 0).OrderByDescending(x => x.W).ToList();
                    if (by.Count == 0) by.Add((v.A.Bone, 1));
                    float sum = by.Sum(x => x.W);
                    BinaryPrimitives.WriteSingleLittleEndian(raw, v.P.X); BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(4), v.P.Y); BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(8), v.P.Z);
                    for (int k = 0; k < 4; k++)
                    {
                        if (k < 3) BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(12 + k * 4), k < by.Count ? by[k].W / sum : 0);
                        raw[24 + k] = (byte)(k < by.Count ? by[k].Bone : by[0].Bone);
                    }
                    var turned = CharacterSwap.Turned(from[i], fit);
                    float flip = side == 0 ? 1 : -1;
                    Character.PutDir(raw.AsSpan(28), turned(v.Raw.AsSpan(28)) * flip);
                    Character.PutDir(raw.AsSpan(44), turned(v.Raw.AsSpan(44)));
                    Character.PutDir(raw.AsSpan(48), turned(v.Raw.AsSpan(48)) * flip);
                    BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(36), piece.X + v.Uv.X * piece.W);
                    BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(40), piece.Y + v.Uv.Y * piece.H);
                    points.AddRange(raw);
                }
                for (int t = 0; t + 2 < idx.Length; t += 3)
                {
                    tris.Add(first + idx[t]);
                    tris.Add(first + idx[side == 0 ? t + 1 : t + 2]);
                    tris.Add(first + idx[side == 0 ? t + 2 : t + 1]);
                }
            }
        }
        return new CharacterSkin { Material = material, Bones = [.. on.Bones.Select(b => b.Name)], Points = [.. points], Triangles = [.. tris], Picture = picture };
    }

    // ── kept on disk ────────────────────────────────────────────────────────────────────────

    public void Save(string path)
    {
        File.WriteAllBytes(path + ".part", Bytes());
        File.Move(path + ".part", path, overwrite: true);
    }

    /// <summary>The look as it is kept on disk (and in a mod).</summary>
    public byte[] Bytes()
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write(Fine ? "character-4" : "character-3"); w.Write(Material); w.Write(PictureName); w.Write(NoTie);
            w.Write(Keep.Length); foreach (var k in Keep) w.Write(k);
            w.Write(Own?.Length ?? 0); foreach (var f in Own ?? []) w.Write(f);
            w.Write(Bones.Length); foreach (var b in Bones) w.Write(b);
            w.Write(Points.Length); w.Write(Points);
            w.Write(Triangles.Length); foreach (int t in Triangles) w.Write((ushort)t);
            var png = Png.Encode(Picture);
            w.Write(png.Length); w.Write(png);
        }
        return ms.ToArray();
    }

    public static CharacterSkin Load(string path)
    {
        using var s = File.OpenRead(path);
        return Load(s);
    }

    /// <summary>A look kept in a mod (Mod Studio's own model on Hiro: "characters": {"hiro": "file:assets/characters/hiro.skin"}).</summary>
    public static CharacterSkin Load(byte[] bytes) => Load(new MemoryStream(bytes));

    public static CharacterSkin Load(Stream stream)
    {
        using var r = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        var kind = r.ReadString();
        if (kind is not ("character-1" or "character-2" or "character-3" or "character-4")) throw new InvalidDataException("not a character skin");
        var material = r.ReadString();
        string picture = material; string[] keep = []; float[] own = []; bool noTie = false;
        if (kind != "character-1")
        {
            picture = r.ReadString();
            if (kind is "character-3" or "character-4") noTie = r.ReadBoolean();
            keep = new string[r.ReadInt32()]; for (int i = 0; i < keep.Length; i++) keep[i] = r.ReadString();
            own = new float[r.ReadInt32()]; for (int i = 0; i < own.Length; i++) own[i] = r.ReadSingle();
        }
        var bones = new string[r.ReadInt32()]; for (int i = 0; i < bones.Length; i++) bones[i] = r.ReadString();
        var points = r.ReadBytes(r.ReadInt32());
        var tris = new int[r.ReadInt32()]; for (int i = 0; i < tris.Length; i++) tris[i] = r.ReadUInt16();
        return new CharacterSkin { Material = material, PictureName = picture, Keep = keep, Own = own.Length == 4 ? own : null, NoTie = noTie, Fine = kind == "character-4", Bones = bones, Points = points, Triangles = tris, Picture = Png.Decode(r.ReadBytes(r.ReadInt32())) };
    }
}
