using System.Buffers.Binary;
using System.Numerics;

namespace MiniNinjas.Mods;

/// <summary>
/// Tora's claws made into a weapon, one in each hand.
/// </summary>
/// <remarks>
/// ⚠ THE CLAWS ARE PART OF HIS BODY (found 2026-12-11): three little pieces on each hand, in the same points and the
/// same picture as the rest of him, in every look of his (on foot, in the boat, sneaking, near and far). So the
/// weapon goes in the same way: its points are added to his body's, every one on its hand, and the claws' triangles
/// go (their points stay, unused).
/// <para>
/// His skeleton is Hiro's, bone for bone, and a held thing sits on the "hand attacher" bone, as it is: the game's
/// own sword has its handle in Hiro's fist that way in his sword animations, and Tora's animations make the same
/// fist and leave that bone where it is. So what fits Hiro's hand fits his.
/// </para>
/// <para>
/// A body has one picture: his is squeezed into the left part of it (<see cref="Keep"/>) and the weapon's goes in
/// the part on the right, so everything drawn with his picture (the body, his eyes, the bits drawn from both sides)
/// is squeezed the same way.
/// </para>
/// </remarks>
public static class ClawSwap
{
    /// <summary>What a mod calls Tora's claws (<c>changes.weapons</c>).</summary>
    public const string Weapon = "claws";
    /// <summary>How much of the ninja's picture's width they keep.</summary>
    public const float Keep = 0.75f;

    /// <summary>A ninja who can hold a weapon in each hand this way.</summary>
    /// <param name="Who">Their name, and what a mod calls their body's picture (<see cref="ModCompiler.SlotTex"/>).</param>
    /// <param name="Part">What the Inventory calls them ("tora": "tora.body", "tora.weapon").</param>
    /// <param name="Weapon">What a mod calls what goes (<c>changes.weapons</c>).</param>
    /// <param name="Material">Their body's material.</param>
    /// <param name="Picture">The name of their picture, and of the one that says where they shine.</param>
    /// <param name="Claws">Do the little pieces on their hands go (Tora's claws)?</param>
    /// <param name="Bow">Does Shun's bow go (his own: the samurai's bows are the same model)?</param>
    public sealed record Hands(string Who, string Part, string Weapon, string Material, string Picture, bool Claws, bool Bow);

    public static readonly Hands Tora = new("Tora", "tora", Weapon, "Characters/Ninja/Tora", "Characters/Ninja/Tora", true, false);
    // ⚠ Shun is "Sniper" inside the game; his skeleton is Hiro's too, hand attachers and all
    public static readonly Hands Shun = new("Shun", "shun", "daggers", "Characters/Ninja/Sniper", "Characters/Ninja/Sniper_01", false, true);
    public static readonly Hands[] All = [Tora, Shun];

    /// <summary>Whose hands a mod's <c>changes.weapons</c> key is about (null: it is not this kind).</summary>
    public static Hands? For(string weapon) => All.FirstOrDefault(h => h.Weapon == weapon);

    /// <summary>The chunks of a level's .prm that change when they carry this (none: they are not in it).</summary>
    public static ChunkEdit[] Patch(byte[] prm, byte[] mat, Hands who, ClawSkin skin, Action<string>? log = null)
    {
        var p = new Character.Chunks(prm);
        var outp = new SortedDictionary<int, byte[]>();
        var done = new HashSet<int>();
        int w = skin.Points.Length / 40;
        var (tangent, binormal) = skin.Directions();
        foreach (var c in Character.Find(prm, mat, who.Material))
        {
            int rh = c.Bone("RIGHT_HAND"), lh = c.Bone("LEFT_HAND"), ra = c.Bone("r hand attacher"), la = c.Bone("l hand attacher");
            if (Math.Min(Math.Min(rh, lh), Math.Min(ra, la)) < 0) { log?.Invoke($"character {c.Root} has no hands: left alone"); continue; }
            var picture = MaterialSplit.MatDiffuseTxid(mat, c.Meshes.First(m => m.MaterialName == who.Material).Material);
            var drawn = c.Meshes.Where(m => MaterialSplit.MatDiffuseTxid(mat, m.Material) == picture).ToList();
            var lo = new Vector3(float.MaxValue); var hi = new Vector3(float.MinValue);
            foreach (var same in drawn.GroupBy(m => m.Index).OrderBy(g => g.Key))
            {
                if (!done.Add(same.Key)) continue;
                var meshes = same.DistinctBy(m => m.Vertex).ToList();
                if (meshes.Any(m => !done.Add(-1 - m.Vertex))) { log?.Invoke($"index {same.Key}: its points are drawn some other way too: left alone"); continue; }
                var first = meshes.OrderBy(m => m.Lod == 1 ? 0 : 1).First();
                var (verts, idx) = Character.Points(prm, first);
                int n = verts.Length;
                if (meshes.Any(m => p.I(m.Sidecar, 0) != n || p.Size(m.Vertex) < n * 52)) { log?.Invoke($"index {same.Key}: its point lists differ: left alone"); continue; }
                // Tora: the looks of him with claws. Shun: the ones with his hands (not the bits that hang on him).
                var claws = who.Claws ? Claws(verts, idx, rh, lh) : [];
                bool armed = who.Claws ? claws.Count > 0 : HasHands(verts, rh, lh);
                if (armed)
                {
                    var tris = new List<int>(idx.Length + skin.Triangles.Length * 2);
                    for (int t = 0; t + 2 < idx.Length; t += 3)
                        if (!claws.Contains(idx[t]) && !claws.Contains(idx[t + 1]) && !claws.Contains(idx[t + 2])) { tris.Add(idx[t]); tris.Add(idx[t + 1]); tris.Add(idx[t + 2]); }
                    foreach (int hand in new[] { 0, 1 }) foreach (int t in skin.Triangles) tris.Add(n + hand * w + t);
                    if (n + 2 * w > ushort.MaxValue || tris.Count > ushort.MaxValue) { log?.Invoke($"index {same.Key}: too many points with it: left alone"); continue; }
                    outp[same.Key] = Prm.BuildIndex(tris, BinaryPrimitives.ReadUInt16LittleEndian(p.Data(same.Key)));
                    log?.Invoke(who.Claws ? $"index {same.Key}: {claws.Count} claw points gone, {2 * w} points of the weapon in" : $"index {same.Key}: {2 * w} points of the weapon in");
                }
                foreach (var m in meshes)
                {
                    var data = new List<byte>((n + (armed ? 2 * w : 0)) * 52 + 16);
                    var own = p.Data(m.Vertex)[..(n * 52)].ToArray();
                    for (int o = 36; o < own.Length; o += 52)
                        BinaryPrimitives.WriteSingleLittleEndian(own.AsSpan(o), BinaryPrimitives.ReadSingleLittleEndian(own.AsSpan(o)) * Keep);
                    data.AddRange(own);
                    if (armed)
                        foreach (var (hand, at) in new[] { (rh, ra), (lh, la) })
                            data.AddRange(Held(skin, tangent, binormal, c.Bones[at].World, Slot(c, m, hand), ref lo, ref hi));
                    while (data.Count % 16 != 0) data.Add(0);
                    outp[m.Vertex] = [.. data];
                }
                if (armed)
                    foreach (var m in meshes.DistinctBy(m => m.Sidecar))
                    {
                        var side = p.Data(m.Sidecar).ToArray();
                        BinaryPrimitives.WriteInt32LittleEndian(side, n + 2 * w);
                        BinaryPrimitives.WriteInt32LittleEndian(side.AsSpan(8), n + 2 * w);
                        outp[m.Sidecar] = side;
                    }
            }
            // how big he is, so he is not taken for out of sight with a long one
            if (lo.X <= hi.X && p.Has(c.Root, 56))
            {
                var r = p.Data(c.Root).ToArray();
                for (int k = 0; k < 3; k++)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(r.AsSpan(32 + k * 4), Math.Min(lo[k], BinaryPrimitives.ReadSingleLittleEndian(r.AsSpan(32 + k * 4))));
                    BinaryPrimitives.WriteSingleLittleEndian(r.AsSpan(44 + k * 4), Math.Max(hi[k], BinaryPrimitives.ReadSingleLittleEndian(r.AsSpan(44 + k * 4))));
                }
                outp[c.Root] = r;
            }
        }
        return [.. outp.Select(x => new ChunkEdit(x.Key, x.Value))];
    }

    /// <summary>
    /// The claws: the pieces of a mesh that are on nothing but a hand. (Pieces = what hangs together by triangles,
    /// or by sharing a place; the hands themselves hang on the arms.)
    /// </summary>
    public static HashSet<int> Claws(Character.Vert[] verts, int[] idx, int rightHand, int leftHand)
    {
        var up = Enumerable.Range(0, verts.Length).ToArray();
        int Top(int a) { while (up[a] != a) a = up[a] = up[up[a]]; return a; }
        void Join(int a, int b) { a = Top(a); b = Top(b); if (a != b) up[a] = b; }
        for (int t = 0; t + 2 < idx.Length; t += 3)
            if (idx[t] < verts.Length && idx[t + 1] < verts.Length && idx[t + 2] < verts.Length) { Join(idx[t], idx[t + 1]); Join(idx[t], idx[t + 2]); }
        var at = new Dictionary<(int, int, int), int>();
        for (int i = 0; i < verts.Length; i++)
        {
            var k = ((int)MathF.Round(verts[i].P.X * 100), (int)MathF.Round(verts[i].P.Y * 100), (int)MathF.Round(verts[i].P.Z * 100));
            if (at.TryGetValue(k, out int j)) Join(i, j); else at[k] = i;
        }
        bool OnAHand(Character.Vert v)
        {
            for (int k = 0; k < 4; k++) if (v[k].W > 0.001f && v[k].Bone != rightHand && v[k].Bone != leftHand) return false;
            return true;
        }
        var outp = new HashSet<int>();
        foreach (var piece in Enumerable.Range(0, verts.Length).GroupBy(Top))
            if (piece.Count() <= 64 && piece.All(i => OnAHand(verts[i]))) outp.UnionWith(piece);
        return outp;
    }

    /// <summary>Is a mesh a look of the whole ninja, hands and all: some of its points on each hand?</summary>
    static bool HasHands(Character.Vert[] verts, int rightHand, int leftHand)
    {
        int r = 0, l = 0;
        foreach (var v in verts)
            for (int k = 0; k < 4; k++)
                if (v[k].W > 0.5f) { if (v[k].Bone == rightHand) r++; else if (v[k].Bone == leftHand) l++; }
        return r >= 8 && l >= 8;
    }

    /// <summary>
    /// Shun's bow made to draw nothing: every point of it the first one, so every triangle is a dot. (The same number
    /// of points: what the level says about how many there are stays true.)
    /// </summary>
    public static ChunkEdit Gone(byte[] prm, int vertexChunk)
    {
        var p = new Character.Chunks(prm);
        var d = p.Data(vertexChunk).ToArray();
        for (int o = 52; o + 52 <= d.Length; o += 52) Array.Copy(d, 0, d, o, 52);
        return new ChunkEdit(vertexChunk, d);
    }

    /// <summary>The mesh's own number for a bone (times 3, as its points keep it): the bone's, else the nearest one up that it has.</summary>
    static byte Slot(Character c, CharMesh m, int bone)
    {
        for (int at = bone; at >= 0; at = c.Bones[at].Parent)
            if (Array.IndexOf(m.Bones, at) is >= 0 and var s) return (byte)(s * 3);
        return 0;
    }

    /// <summary>The weapon's points as the body's (52 bytes), in the hand: where the attacher bone is when he stands still.</summary>
    static byte[] Held(ClawSkin skin, Vector3[] tangent, Vector3[] binormal, Matrix4x4 at, byte slot, ref Vector3 lo, ref Vector3 hi)
    {
        int w = skin.Points.Length / 40;
        var outp = new byte[w * 52];
        for (int i = 0; i < w; i++)
        {
            var s = skin.Points.AsSpan(i * 40, 40);
            var d = outp.AsSpan(i * 52, 52);
            var pos = Vector3.Transform(new Vector3(BinaryPrimitives.ReadSingleLittleEndian(s), BinaryPrimitives.ReadSingleLittleEndian(s[4..]), BinaryPrimitives.ReadSingleLittleEndian(s[8..])), at);
            lo = Vector3.Min(lo, pos); hi = Vector3.Max(hi, pos);
            BinaryPrimitives.WriteSingleLittleEndian(d, pos.X); BinaryPrimitives.WriteSingleLittleEndian(d[4..], pos.Y); BinaryPrimitives.WriteSingleLittleEndian(d[8..], pos.Z);
            BinaryPrimitives.WriteSingleLittleEndian(d[12..], 1);                 // all of it on the hand
            d[24] = d[25] = d[26] = d[27] = slot;
            Character.PutDir(d[28..], Vector3.TransformNormal(Character.Dir(s[12..]), at));
            s.Slice(16, 4).CopyTo(d[32..]);                                       // its colour: the body's points have one too (white)
            s.Slice(20, 8).CopyTo(d[36..]);                                       // where on the picture
            Character.PutDir(d[44..], Vector3.TransformNormal(tangent[i], at));    // which way the picture runs across, and down
            Character.PutDir(d[48..], Vector3.TransformNormal(binormal[i], at));
        }
        return outp;
    }
}

/// <summary>A weapon for Tora's hands, ready: its points, and his pictures with room made for its picture.</summary>
public sealed class ClawSkin
{
    /// <summary>40 bytes a point, as a held thing has them, in the hand (<see cref="WeaponSwap"/>); where on the picture is where on HIS.</summary>
    public required byte[] Points { get; init; }
    public required int[] Triangles { get; init; }
    /// <summary>His picture squeezed into the left part (<see cref="ClawSwap.Keep"/>), the weapon's on the right.</summary>
    public required Rgba Picture { get; init; }
    /// <summary>Where he shines (his second picture), the same way; the weapon does not.</summary>
    public required Rgba Shine { get; init; }

    /// <summary>How much of the column on the right goes round the weapon's picture, so what is next to it does not run into it.</summary>
    const int Margin = 8;

    /// <summary>
    /// Out of a weapon made for the hand and Tora's two pictures.
    /// </summary>
    /// <remarks>
    /// ⚠ The game's weapons REPEAT their picture (a blade runs over it two or three times), and a part of another
    /// picture does not repeat. Every triangle is moved by whole pictures to start in the first one (the same look),
    /// and the column holds the picture as many times over as they then reach.
    /// </remarks>
    public static ClawSkin Make(WeaponSkin weapon, Rgba tora, Rgba shine)
    {
        int n = weapon.Points.Length / 40;
        var tris = weapon.Triangles;
        var shift = new (int U, int V)[tris.Length / 3];
        float reachU = 1, reachV = 1;
        for (int t = 0; t < shift.Length; t++)
        {
            var (a, b, c) = (weapon.Uv(tris[t * 3]), weapon.Uv(tris[t * 3 + 1]), weapon.Uv(tris[t * 3 + 2]));
            var lo = Vector2.Min(a, Vector2.Min(b, c)); var hi = Vector2.Max(a, Vector2.Max(b, c));
            if (!float.IsFinite(lo.X + lo.Y + hi.X + hi.Y)) continue;
            shift[t] = ((int)MathF.Floor(lo.X + 1e-4f), (int)MathF.Floor(lo.Y + 1e-4f));
            reachU = Math.Max(reachU, hi.X - shift[t].U); reachV = Math.Max(reachV, hi.Y - shift[t].V);
        }
        int tilesU = Math.Max(1, (int)MathF.Ceiling(reachU - 1e-3f)), tilesV = Math.Max(1, (int)MathF.Ceiling(reachV - 1e-3f));

        int W = tora.Width, H = tora.Height, x0 = (int)MathF.Round(W * ClawSwap.Keep), cw = W - x0;
        float innerW = cw - 2 * Margin, innerH = H - 2 * Margin;
        var points = new List<byte>(n * 40);
        var outTris = new int[tris.Length];
        var made = new Dictionary<(int, int, int), int>();
        for (int t = 0; t < shift.Length; t++)
            for (int k = 0; k < 3; k++)
            {
                int i = tris[t * 3 + k];
                if (!made.TryGetValue((i, shift[t].U, shift[t].V), out int j))
                {
                    j = made[(i, shift[t].U, shift[t].V)] = points.Count / 40;
                    var raw = weapon.Points.AsSpan(i * 40, 40).ToArray();
                    var uv = weapon.Uv(i) - new Vector2(shift[t].U, shift[t].V);
                    if (!float.IsFinite(uv.X + uv.Y)) uv = Vector2.Zero;
                    BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(20), (x0 + Margin + uv.X / tilesU * innerW) / W);
                    BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(24), (Margin + uv.Y / tilesV * innerH) / H);
                    points.AddRange(raw);
                }
                outTris[t * 3 + k] = j;
            }

        var pic = Squeezed(tora, x0);
        var pw = weapon.Picture;
        for (int y = 0; y < H; y++)
            for (int x = x0; x < W; x++)
            {
                // where on the weapon's picture (repeating, so the margin goes on with it too)
                float u = (x + 0.5f - x0 - Margin) / innerW * tilesU, v = (y + 0.5f - Margin) / innerH * tilesV;
                var (r, g, b) = Sample(pw, u, v);
                int o = (y * W + x) * 4;
                (pic.Pixels[o], pic.Pixels[o + 1], pic.Pixels[o + 2], pic.Pixels[o + 3]) = (r, g, b, 255);
            }
        var dull = Squeezed(shine.Width == W && shine.Height == H ? shine : shine.Resize(W, H), x0);
        return new ClawSkin { Points = [.. points], Triangles = outTris, Picture = pic, Shine = dull };
    }

    /// <summary>The same, with another picture of him (his own, painted): the weapon's part stays.</summary>
    public ClawSkin WithBody(Rgba tora)
    {
        int W = Picture.Width, H = Picture.Height, x0 = (int)MathF.Round(W * ClawSwap.Keep);
        var pic = Squeezed(tora.Width == W && tora.Height == H ? tora : tora.Resize(W, H), x0);
        for (int y = 0; y < H; y++) Array.Copy(Picture.Pixels, (y * W + x0) * 4, pic.Pixels, (y * W + x0) * 4, (W - x0) * 4);
        return new ClawSkin { Points = Points, Triangles = Triangles, Picture = pic, Shine = Shine };
    }

    /// <summary>The picture in its left part, the rest black, all of it solid.</summary>
    static Rgba Squeezed(Rgba img, int x0)
    {
        var small = img.Resize(x0, img.Height);
        var outp = new Rgba(img.Width, img.Height);
        for (int y = 0; y < img.Height; y++) Array.Copy(small.Pixels, y * x0 * 4, outp.Pixels, y * img.Width * 4, x0 * 4);
        for (int i = 3; i < outp.Pixels.Length; i += 4) outp.Pixels[i] = 255;
        return outp;
    }

    /// <summary>A picture that repeats, read between its pixels.</summary>
    static (byte, byte, byte) Sample(Rgba img, float u, float v)
    {
        float x = (u - MathF.Floor(u)) * img.Width - 0.5f, y = (v - MathF.Floor(v)) * img.Height - 0.5f;
        int x1 = (int)MathF.Floor(x), y1 = (int)MathF.Floor(y);
        float fx = x - x1, fy = y - y1;
        float r = 0, g = 0, b = 0;
        for (int k = 0; k < 4; k++)
        {
            int px = ((x1 + (k & 1)) % img.Width + img.Width) % img.Width, py = ((y1 + (k >> 1)) % img.Height + img.Height) % img.Height;
            float f = ((k & 1) == 1 ? fx : 1 - fx) * ((k >> 1) == 1 ? fy : 1 - fy);
            int o = (py * img.Width + px) * 4;
            r += f * img.Pixels[o]; g += f * img.Pixels[o + 1]; b += f * img.Pixels[o + 2];
        }
        return ((byte)Math.Clamp(MathF.Round(r), 0, 255), (byte)Math.Clamp(MathF.Round(g), 0, 255), (byte)Math.Clamp(MathF.Round(b), 0, 255));
    }

    /// <summary>For every point, which way its picture runs across and down (in the hand), as his body's points have it.</summary>
    public (Vector3[] Tangent, Vector3[] Binormal) Directions()
    {
        int n = Points.Length / 40;
        var t = new Vector3[n]; var b = new Vector3[n];
        Vector3 P(int i) => new(F(i, 0), F(i, 4), F(i, 8));
        Vector2 Uv(int i) => new(F(i, 20), F(i, 24));
        for (int k = 0; k + 2 < Triangles.Length; k += 3)
        {
            int i0 = Triangles[k], i1 = Triangles[k + 1], i2 = Triangles[k + 2];
            var e1 = P(i1) - P(i0); var e2 = P(i2) - P(i0); var d1 = Uv(i1) - Uv(i0); var d2 = Uv(i2) - Uv(i0);
            float r = d1.X * d2.Y - d2.X * d1.Y;
            if (MathF.Abs(r) < 1e-12f) continue;
            var across = (e1 * d2.Y - e2 * d1.Y) / r; var down = (e2 * d1.X - e1 * d2.X) / r;
            foreach (int i in new[] { i0, i1, i2 }) { t[i] += across; b[i] += down; }
        }
        for (int i = 0; i < n; i++)
        {
            var nn = Character.Dir(Points.AsSpan(i * 40 + 12));
            if (nn.LengthSquared() > 1e-6f) nn = Vector3.Normalize(nn);
            t[i] -= Vector3.Dot(t[i], nn) * nn; b[i] -= Vector3.Dot(b[i], nn) * nn;
            if (t[i].LengthSquared() < 1e-12f) t[i] = Vector3.Cross(nn, Math.Abs(nn.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX);
            if (b[i].LengthSquared() < 1e-12f) b[i] = Vector3.Cross(nn, t[i]);
        }
        return (t, b);
    }

    float F(int i, int o) => BinaryPrimitives.ReadSingleLittleEndian(Points.AsSpan(i * 40 + o));

    // ── kept on disk ────────────────────────────────────────────────────────────────────────

    public void Save(string path)
    {
        using (var w = new BinaryWriter(File.Create(path + ".part")))
        {
            w.Write("claws-1");
            w.Write(Points.Length); w.Write(Points);
            w.Write(Triangles.Length); foreach (int t in Triangles) w.Write((ushort)t);
            foreach (var img in new[] { Picture, Shine }) { var png = Png.Encode(img); w.Write(png.Length); w.Write(png); }
        }
        File.Move(path + ".part", path, overwrite: true);
    }

    public static ClawSkin Load(string path)
    {
        using var r = new BinaryReader(File.OpenRead(path));
        if (r.ReadString() != "claws-1") throw new InvalidDataException("not a weapon for Tora");
        var points = r.ReadBytes(r.ReadInt32());
        var tris = new int[r.ReadInt32()]; for (int i = 0; i < tris.Length; i++) tris[i] = r.ReadUInt16();
        var pic = Png.Decode(r.ReadBytes(r.ReadInt32()));
        var shine = Png.Decode(r.ReadBytes(r.ReadInt32()));
        return new ClawSkin { Points = points, Triangles = tris, Picture = pic, Shine = shine };
    }
}
