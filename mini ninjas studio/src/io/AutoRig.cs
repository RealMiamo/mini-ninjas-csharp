using System.Numerics;
using MiniNinjas.Mods;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// A model of anybody's on HIS skeleton, the three ways (the author 2026-12-22: "add the choises between using hiros skeleton, using the
/// models skeleton and generating a skeleton ... a skeleton generator like mixamo ... too make the model auto fix"):
/// <list type="bullet">
/// <item><b>His skeleton</b>: the model stays where it is put, each point follows his nearest parts (<see cref="HiroBody.CopyWeights"/>).</item>
/// <item><b>The model's own</b>: its bones matched to his by name (his own, Mixamo's, Blender's, Unreal's, 3ds Max's), its own
/// weights, then the model is bent and sized bone by bone onto his skeleton (<see cref="Retarget"/>).</item>
/// <item><b>Generated</b>: a model standing in a T or an A finds its groin, legs, arms, neck and head (<see cref="Detect"/>), all 57 of
/// his bones are put in it where they are in him (<see cref="Joints"/>), it is weighted (<see cref="Weights"/>) and then fitted
/// onto him like the second way.</item>
/// </list>
/// Whichever: triangles that face into the body are turned round (<see cref="FaceOut"/>): a model made the other way round
/// (an .obj most of all) was see-through in the game (the author 2026-12-22: "hiro is halfway seefrouh").
/// </summary>
/// <remarks>
/// ⚠ The generator learns where every bone goes FROM HIRO: the same landmarks are found on his own body (<see cref="Him"/>), so his
/// bones go to the same places in proportion. Run on his own body it gives his own skeleton back.
/// </remarks>
static class AutoRig
{
    // ── him ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// A ninja (Hiro first of all), as the rigging needs them: their skeleton, which way they face, their landmarks, and their weighted
    /// points. Every ninja's skeleton has his bone names, give or take a few (the author 12-23: custom models for the rest of the ninjas).
    /// </summary>
    public sealed class Him
    {
        public readonly CharBone[] Bones;
        public readonly Vector3[] J;
        public readonly Vector3 Left, Front;
        public readonly Marks Marks;
        public readonly (Vector3[] P, int[] B, float[] W) Source;

        /// <param name="slot">The texture slot of their body's parts (<see cref="BodyNinja.Slot"/>).</param>
        public Him(ModelData hiro, string slot = "Hiro")
        {
            Bones = hiro.Bones;
            J = [.. Bones.Select(b => b.World.Translation)];
            Vector3 At(string n) => Bone(Bones, n) is var i and >= 0 ? J[i] : Vector3.Zero;
            Left = Flat(At("LEFT_UPPER_ARM") - At("RIGHT_UPPER_ARM"), Vector3.UnitX);
            var toes = Flat(At("LEFT_TOE") - At("LEFT_FOOT") + At("RIGHT_TOE") - At("RIGHT_FOOT"), Vector3.UnitZ);
            Front = Flat(toes - Left * Vector3.Dot(toes, Left), Vector3.Cross(Left, Vector3.UnitY));
            var pos = new List<float>(); var idx = new List<int>();
            foreach (var p in hiro.Parts.Where(p => p.Texture == slot))
            {
                int at = pos.Count / 3;
                pos.AddRange(p.Pos); idx.AddRange(p.Idx.Select(i => i + at));
            }
            Marks = Detect([.. pos], [.. idx], Left, Front, null);
            Source = HiroBody.Source(hiro, slot);
        }
    }

    static Vector3 Flat(Vector3 v, Vector3 or) { v.Y = 0; return v.LengthSquared() > 1e-8f ? Vector3.Normalize(v) : or; }

    public static int Bone(CharBone[] bones, string name) => Array.FindIndex(bones, b => b.Name == name);

    // ── landmarks ───────────────────────────────────────────────────────────────────────────

    /// <summary>An arm: where it meets the side of the body (<paramref name="I"/>) and its tip (<paramref name="E"/>), in the body's frame.</summary>
    public sealed record Arm(Vector3 I, Vector3 E);
    /// <summary>A leg: the top of it under the groin, the shin above the foot, and the tip of the foot, in the body's frame.</summary>
    public sealed record Leg(Vector3 C, Vector3 B, Vector3 Toe);

    /// <summary>
    /// Where a standing body's parts are, in its own frame: x across (to its left), y up, z to its front. <see cref="Left"/> and
    /// <see cref="Front"/> say how that frame lies in the world (turned round when the model faces away).
    /// </summary>
    /// <param name="Reach">How much further its feet stick out in front of the shins than behind (of its height): below nothing, it faces away.</param>
    public sealed record Marks(Vector3 Left, Vector3 Front, bool Turned, float U0, float F0, float Bottom, float Top, float G, float N,
                               float Tw, float Td, float HeadW, float HeadD, float HeadF, Arm?[] Arms, Leg?[] Legs, string Notes, float Reach = 0)
    {
        public Vector3 In(Vector3 p) => new(Vector3.Dot(p, Left), p.Y, Vector3.Dot(p, Front));
        public Vector3 Out(Vector3 q) => Left * q.X + Vector3.UnitY * q.Y + Front * q.Z;
        public float H => Top - Bottom;
    }

    /// <summary>The landmarks of a model standing up (y), facing about the way <paramref name="front"/> says (turned round if its feet point away).</summary>
    public static Marks Detect(float[] pos, int[] idx, Vector3 left, Vector3 front, Marks? him)
    {
        var s = Samples(pos, idx, 30000);
        var m = DetectOnce(s, left, front, him, false, out bool back);
        return back ? DetectOnce(s, -left, -front, him, true, out _) : m;
    }

    static Marks DetectOnce(Vector3[] world, Vector3 left, Vector3 front, Marks? him, bool turned, out bool feetBack)
    {
        var notes = new List<string>();
        if (turned) notes.Add("it faced away, so it was turned round");
        int n = world.Length;
        var p = new Vector3[n];
        for (int i = 0; i < n; i++) p[i] = new(Vector3.Dot(world[i], left), world[i].Y, Vector3.Dot(world[i], front));
        float bottom = p.Min(q => q.Y), top = p.Max(q => q.Y), H = MathF.Max(top - bottom, 1e-3f);
        float u0 = Median(p.Select(q => q.X));
        const int Bands = 100;
        var bands = new List<int>[Bands];
        for (int b = 0; b < Bands; b++) bands[b] = [];
        int BandOf(float y) => Math.Clamp((int)((y - bottom) / H * Bands), 0, Bands - 1);
        for (int i = 0; i < n; i++) bands[BandOf(p[i].Y)].Add(i);
        float bw = H / 150;

        bool Gap(int b)
        {
            bool l = false, r = false;
            foreach (int i in bands[b])
            {
                float d = p[i].X - u0;
                if (MathF.Abs(d) < 1.5f * bw) return false;
                if (d < 0) r = true; else l = true;
            }
            return l && r;
        }
        // the central piece of a band (the body, not the arms beside it): from the middle out until nothing for two steps
        (float Lo, float Hi) Block(int b)
        {
            var bins = new HashSet<int>();
            foreach (int i in bands[b]) bins.Add((int)MathF.Floor((p[i].X - u0) / bw));
            if (!bins.Contains(0) && !bins.Contains(-1)) return (0, 0);
            int hi = 0, lo = -1;
            while (bins.Contains(hi + 1) || bins.Contains(hi + 2)) hi++;
            while (bins.Contains(lo - 1) || bins.Contains(lo - 2)) lo--;
            return (lo * bw, (hi + 1) * bw);
        }

        // the groin: the highest band (below three quarters up) with nothing in the middle, between the legs
        float G = float.NaN;
        for (int b = 75; b >= 3; b--) if (Gap(b) && Gap(b - 1)) { G = bottom + (b + 1) * H / Bands; break; }
        if (float.IsNaN(G) || G - bottom < 0.2f * H)
        {
            G = bottom + (him is null ? 0.45f : (him.G - him.Bottom) / him.H) * H;
            notes.Add("no gap between its legs (a robe?): its legs were put where his are");
        }

        // its body: how wide and deep it is over the belly and chest
        var widths = new List<float>(); var mids = new List<float>(); var depths = new List<float>();
        for (int b = BandOf(G + 0.1f * (top - G)); b <= BandOf(G + 0.45f * (top - G)); b++)
        {
            var (lo, hi) = Block(b);
            if (hi - lo <= 0) continue;
            widths.Add(MathF.Max(hi, -lo));
            var fs = bands[b].Where(i => p[i].X - u0 >= lo && p[i].X - u0 <= hi).Select(i => p[i].Z).ToList();
            if (fs.Count == 0) continue;
            mids.Add((fs.Min() + fs.Max()) / 2); depths.Add((fs.Max() - fs.Min()) / 2);
        }
        float Tw = widths.Count > 0 ? Median(widths) : 0.15f * H, F0 = mids.Count > 0 ? Median(mids) : Median(p.Select(q => q.Z)), Td = depths.Count > 0 ? Median(depths) : 0.1f * H;
        Tw = MathF.Max(Tw, 0.02f * H); Td = MathF.Max(Td, 0.02f * H);

        // the arms: what is out beyond the sides of the body, above the legs. That can be more than an arm (a big head, a hat's
        // brim, hair): seen from the front it falls into pieces, and the arm is the lowest big one
        var arms = new Arm?[2];
        for (int k = 0; k < 2; k++)
        {
            float sg = k == 0 ? 1 : -1;
            var a = Pieces(Enumerable.Range(0, n).Where(i => p[i].Y > G - 0.05f * H && sg * (p[i].X - u0) > 1.2f * Tw).Select(i => p[i]).ToList(), H / 60, Math.Max(30, n / 500));
            if (a.Count < Math.Max(30, n / 500)) { notes.Add($"no {(k == 0 ? "left" : "right")} arm found away from its body: stand it in a T or an A"); continue; }
            var mean = a.Aggregate(Vector3.Zero, (x, y) => x + y) / a.Count;
            var axis = Principal(a, mean);
            if (MathF.Abs(axis.X) >= 0.15f ? sg * axis.X < 0 : axis.Y > 0) axis = -axis;
            float tmin = float.MaxValue, tmax = float.MinValue;
            foreach (var q in a) { float t = Vector3.Dot(q - mean, axis); tmin = MathF.Min(tmin, t); tmax = MathF.Max(tmax, t); }
            var I = MathF.Abs(axis.X) >= 0.15f ? mean + axis * ((u0 + sg * Tw - mean.X) / axis.X) : mean + axis * tmin;
            arms[k] = new(I, mean + axis * tmax);
        }

        // the neck: the narrowest of the body between the shoulders and the top; the head above it
        float S = arms.OfType<Arm>().Select(x => x.I.Y).DefaultIfEmpty(G + 0.6f * (top - G)).Max();
        S = Math.Clamp(S, G + 0.2f * (top - G), top - 0.1f * (top - G));
        // (a neck has something wider above it, the head; a body with none, its head sunk in its shoulders, gets his proportions)
        float N = float.NaN, narrow = float.MaxValue;
        var width = new float[Bands];
        for (int b = 0; b < Bands; b++) { var (lo, hi) = Block(b); width[b] = hi - lo; }
        for (int b = BandOf(S); b <= BandOf(S + 0.7f * (top - S)); b++)
        {
            if (width[b] <= 0 || width[b] >= narrow) continue;
            float above = 0;
            for (int c = b + 1; c < Bands; c++) above = MathF.Max(above, width[c]);
            if (above >= 1.08f * width[b]) { narrow = width[b]; N = bottom + (b + 0.5f) * H / Bands; }
        }
        if (float.IsNaN(N))
        {
            float hs = him is null ? 0 : him.Arms.OfType<Arm>().Select(x => x.I.Y).DefaultIfEmpty(him.G + 0.6f * (him.Top - him.G)).Max();
            N = S + (him is null ? 0.15f : Math.Clamp((him.N - hs) / MathF.Max(him.Top - hs, 1e-3f), 0.05f, 0.5f)) * (top - S);
        }
        float headW = 0, fLo = float.MaxValue, fHi = float.MinValue;
        for (int b = BandOf(N) + 1; b < Bands; b++)
        {
            var (lo, hi) = Block(b);
            if (hi - lo <= 0) continue;
            headW = MathF.Max(headW, MathF.Max(hi, -lo));
            foreach (int i in bands[b]) if (p[i].X - u0 >= lo && p[i].X - u0 <= hi) { fLo = MathF.Min(fLo, p[i].Z); fHi = MathF.Max(fHi, p[i].Z); }
        }
        if (headW <= 0) { headW = Tw * 0.8f; fLo = F0 - Td; fHi = F0 + Td; }

        // the legs: each side under the groin; where the foot points says which way it faces
        var legs = new Leg?[2];
        var reach = new List<float>();
        for (int k = 0; k < 2; k++)
        {
            float sg = k == 0 ? 1 : -1;
            var l = Enumerable.Range(0, n).Where(i => p[i].Y < G && sg * (p[i].X - u0) > 0).Select(i => p[i]).ToList();
            if (l.Count < 20) continue;
            float yb = l.Min(q => q.Y), len = MathF.Max(G - yb, 1e-3f);
            var low = l.Where(q => q.Y < yb + 0.05f * len).ToList();
            var toe = low.MaxBy(q => q.Z);
            Vector3 Mean(IEnumerable<Vector3> qs, Vector3 or) { var list = qs.ToList(); return list.Count == 0 ? or : list.Aggregate(Vector3.Zero, (x, y) => x + y) / list.Count; }
            var C = Mean(l.Where(q => q.Y >= G - 0.08f * len), new Vector3(u0 + sg * Tw * 0.5f, G, F0)) with { Y = G };
            var B = Mean(l.Where(q => q.Y >= yb + 0.15f * len && q.Y <= yb + 0.22f * len), new Vector3(C.X, yb + 0.18f * len, C.Z));
            legs[k] = new(C, B, toe);
            // a foot sticks out further in front of the shin (the toes) than behind it (the heel)
            reach.Add((toe.Z - B.Z) - (B.Z - low.Min(q => q.Z)));
        }
        var ls = legs.OfType<Leg>().ToList();
        // (only when both feet clearly say so: a long coat or a cloak behind the legs mustn't turn it round)
        float rh = reach.Count > 0 ? reach.Average() / H : 0;
        feetBack = reach.Count == 2 && reach.All(r => r < 0) && rh < -0.02f && !notes.Any(x => x.Contains("robe"));
        if (ls.Count < 2) notes.Add("its legs could not be told apart");
        return new Marks(left, front, turned, u0, F0, bottom, top, G, N, Tw, Td, headW, MathF.Max((fHi - fLo) / 2, 0.02f * H), (fLo + fHi) / 2, arms, legs, string.Join("; ", notes), rh);
    }

    /// <summary>Of points seen from the front (x across, y up), the lowest piece that hangs together and is big enough (at least a fifth of the biggest).</summary>
    static List<Vector3> Pieces(List<Vector3> pts, float cell, int least)
    {
        if (pts.Count < least) return pts;
        var cells = new Dictionary<(int, int), int>();
        var of = new int[pts.Count];
        for (int i = 0; i < pts.Count; i++)
        {
            var c = ((int)MathF.Floor(pts[i].X / cell), (int)MathF.Floor(pts[i].Y / cell));
            if (!cells.TryGetValue(c, out int at)) cells[c] = at = cells.Count;
            of[i] = at;
        }
        var parent = Enumerable.Range(0, cells.Count).ToArray();
        int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
        foreach (var ((cx, cy), at) in cells)
            for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                    if (cells.TryGetValue((cx + dx, cy + dy), out int nb)) parent[Find(nb)] = Find(at);
        var groups = Enumerable.Range(0, pts.Count).GroupBy(i => Find(of[i])).Select(g => g.Select(i => pts[i]).ToList()).ToList();
        int big = groups.Max(g => g.Count);
        return groups.Where(g => g.Count >= Math.Max(least, big / 5)).MinBy(g => g.Average(q => q.Y)) ?? pts;
    }

    /// <summary>Points all over its surface (its corners and more inside its bigger triangles), so a thin band always has some.</summary>
    static Vector3[] Samples(float[] pos, int[] idx, int want)
    {
        int n = pos.Length / 3;
        Vector3 P(int i) => new(pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2]);
        var list = new List<Vector3>(n + want);
        for (int i = 0; i < n; i++) list.Add(P(i));
        var area = new double[idx.Length / 3]; double total = 0;
        for (int t = 0; t < area.Length; t++) { area[t] = Vector3.Cross(P(idx[t * 3 + 1]) - P(idx[t * 3]), P(idx[t * 3 + 2]) - P(idx[t * 3])).Length() / 2; total += area[t]; }
        if (total <= 0) return [.. list];
        var rng = new Random(1234);
        for (int t = 0; t < area.Length; t++)
        {
            int k = (int)Math.Floor(area[t] / total * want + rng.NextDouble());
            var (a, b, c) = (P(idx[t * 3]), P(idx[t * 3 + 1]), P(idx[t * 3 + 2]));
            for (int j = 0; j < k; j++)
            {
                float r1 = (float)rng.NextDouble(), r2 = (float)rng.NextDouble();
                if (r1 + r2 > 1) { r1 = 1 - r1; r2 = 1 - r2; }
                list.Add(a + (b - a) * r1 + (c - a) * r2);
            }
        }
        return [.. list];
    }

    static float Median(IEnumerable<float> xs) { var a = xs.Order().ToArray(); return a.Length == 0 ? 0 : a[a.Length / 2]; }

    static Vector3 Principal(List<Vector3> pts, Vector3 mean)
    {
        double xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
        foreach (var q in pts) { var d = q - mean; xx += d.X * d.X; xy += d.X * d.Y; xz += d.X * d.Z; yy += d.Y * d.Y; yz += d.Y * d.Z; zz += d.Z * d.Z; }
        var v = new Vector3(1, 0.3f, 0.2f);
        for (int it = 0; it < 64; it++)
        {
            v = new Vector3((float)(xx * v.X + xy * v.Y + xz * v.Z), (float)(xy * v.X + yy * v.Y + yz * v.Z), (float)(xz * v.X + yz * v.Y + zz * v.Z));
            float L = v.Length(); if (L < 1e-12f) return Vector3.UnitX; v /= L;
        }
        return v;
    }

    // ── his bones in it ─────────────────────────────────────────────────────────────────────

    enum Region { Torso, Head, LeftArm, RightArm, LeftLeg, RightLeg, LeftFoot, RightFoot }

    static Region RegionOf(string name)
    {
        bool left = name.StartsWith("LEFT", StringComparison.Ordinal) || name.StartsWith("l ", StringComparison.Ordinal);
        if (name.Contains("FINGER") || name.Contains("HAND") || name.Contains("hand") || name.Contains("FORE") || name.Contains("UPPER_ARM")) return left ? Region.LeftArm : Region.RightArm;
        if (name.Contains("THIGH") || name.Contains("CALF")) return left ? Region.LeftLeg : Region.RightLeg;
        if (name.Contains("FOOT") || name.Contains("TOE")) return left ? Region.LeftFoot : Region.RightFoot;
        if (name == "HEAD" || name.StartsWith("fa_", StringComparison.Ordinal)) return Region.Head;
        return Region.Torso;
    }

    /// <summary>His every bone where it goes in a model with these landmarks (in the world).</summary>
    public static Vector3[] Joints(Marks m, Him him)
    {
        var h = him.Marks;
        float[] kh = Knots(h), km = Knots(m);
        float Y(float y)
        {
            int i = y <= kh[1] ? 0 : y <= kh[2] ? 1 : 2;
            float t = (y - kh[i]) / MathF.Max(kh[i + 1] - kh[i], 1e-4f);
            return km[i] + t * (km[i + 1] - km[i]);
        }
        Vector3 Torso(Vector3 q) => new(m.U0 + (q.X - h.U0) * (m.Tw / h.Tw), Y(q.Y), m.F0 + (q.Z - h.F0) * (m.Td / h.Td));
        Vector3 Head(Vector3 q) => new(m.U0 + (q.X - h.U0) * (m.HeadW / h.HeadW), Y(q.Y), m.HeadF + (q.Z - h.HeadF) * (m.HeadD / h.HeadD));
        static Vector3 Along(Vector3 q, Vector3 a0, Vector3 a1, Vector3 b0, Vector3 b1)
        {
            var da = a1 - a0; var db = b1 - b0;
            float la = MathF.Max(da.Length(), 1e-4f), lb = MathF.Max(db.Length(), 1e-4f);
            float t = Vector3.Dot(q - a0, da) / (la * la);
            var perp = q - a0 - da * t;
            return b0 + db * t + Vector3.Transform(perp, Turn(da / la, db / lb)) * (lb / la);
        }
        // the head joint from the body, as the neck (the middle of a head with a bun, a hat or long hair is no place for it: the
        // head would be fitted on tipped); his face's bones around it, sized to its head
        int hb = Bone(him.Bones, "HEAD");
        var headAt = hb >= 0 ? Torso(h.In(him.J[hb])) : Vector3.Zero;
        var headOff = hb >= 0 ? headAt - Head(h.In(him.J[hb])) : Vector3.Zero;
        var outp = new Vector3[him.Bones.Length];
        for (int b = 0; b < outp.Length; b++)
        {
            var q = h.In(him.J[b]);
            var r = RegionOf(him.Bones[b].Name);
            int k = r is Region.LeftArm or Region.LeftLeg or Region.LeftFoot ? 0 : 1;
            Vector3 o = r switch
            {
                Region.Head => Head(q) + headOff,
                Region.LeftArm or Region.RightArm when h.Arms[k] is { } ha && m.Arms[k] is { } ma => Along(q, ha.I, ha.E, ma.I, ma.E),
                Region.LeftLeg or Region.RightLeg when h.Legs[k] is { } hl && m.Legs[k] is { } ml => Along(q, hl.C, hl.B, ml.C, ml.B),
                Region.LeftFoot or Region.RightFoot when h.Legs[k] is { } hf && m.Legs[k] is { } mf => Along(q, hf.B, hf.Toe, mf.B, mf.Toe),
                _ => Torso(q),
            };
            outp[b] = m.Out(o);
        }
        return outp;
    }

    static float[] Knots(Marks m)
    {
        float b = m.Bottom, g = MathF.Max(m.G, b + 1e-3f), n = MathF.Max(m.N, g + 1e-3f), t = MathF.Max(m.Top, n + 1e-3f);
        return [b, g, n, t];
    }

    /// <summary>The turn that takes direction <paramref name="a"/> onto <paramref name="b"/> (both of length one), the shortest way.</summary>
    static Quaternion Turn(Vector3 a, Vector3 b)
    {
        float d = Math.Clamp(Vector3.Dot(a, b), -1, 1);
        if (d > 0.99999f) return Quaternion.Identity;
        if (d < -0.99999f)
        {
            var ax = Vector3.Cross(a, Vector3.UnitY);
            if (ax.LengthSquared() < 1e-6f) ax = Vector3.Cross(a, Vector3.UnitX);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(ax), MathF.PI);
        }
        return Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(a, b)), MathF.Acos(d));
    }

    // ── the main bones: what a body is weighted to ─────────────────────────────────────────

    static readonly string[] Spine = ["PELVIS", "SPINE", "SPINE_1", "NECK", "HEAD"];
    static readonly string[][] Chains =
    [
        Spine,
        ["LEFT_CLAVICLE", "LEFT_UPPER_ARM", "LEFT_FOREARM", "LEFT_HAND"], ["RIGHT_CLAVICLE", "RIGHT_UPPER_ARM", "RIGHT_FOREARM", "RIGHT_HAND"],
        ["LEFT_THIGH", "LEFT_CALF", "LEFT_FOOT", "LEFT_TOE"], ["RIGHT_THIGH", "RIGHT_CALF", "RIGHT_FOOT", "RIGHT_TOE"],
    ];
    /// <summary>The bone a chain hangs from (the arms from the chest, the legs from the hips).</summary>
    static readonly string?[] ChainFrom = [null, "SPINE_1", "SPINE_1", "PELVIS", "PELVIS"];

    /// <summary>
    /// Weights for a model his bones have been put in (<see cref="Joints"/>): each point to the two or three bones nearest to it
    /// on its own side, smoothed over the model's surface so a joint bends softly.
    /// </summary>
    public static (int[] Bones, float[] W) Weights(float[] pos, int[] idx, Vector3[] joints, Marks m, CharBone[] bones)
    {
        int n = pos.Length / 3;
        float H = m.H;
        // every main bone as a stick: from its joint to the next one's (the last of a chain: on, to the tip)
        var sticks = new List<(int Bone, Vector3 A, Vector3 B, int Side, bool Limb, bool Leg)>();
        foreach (var chain in Chains)
            for (int c = 0; c < chain.Length; c++)
            {
                int b = Bone(bones, chain[c]);
                if (b < 0) continue;
                var a = joints[b];
                Vector3 end;
                if (c + 1 < chain.Length && Bone(bones, chain[c + 1]) is var nb and >= 0) end = joints[nb];
                else
                {
                    int side = chain[c].StartsWith("LEFT") ? 0 : 1;
                    end = chain[c] switch
                    {
                        "HEAD" => m.Out(new Vector3(m.U0, m.Top, m.HeadF)),
                        "LEFT_HAND" or "RIGHT_HAND" when m.Arms[side] is { } arm => m.Out(arm.E),
                        "LEFT_TOE" or "RIGHT_TOE" when m.Legs[side] is { } leg => m.Out(leg.Toe),
                        _ => a + (a - joints[Bone(bones, chain[Math.Max(0, c - 1)])]) * 0.5f,
                    };
                }
                int sd = chain[c].StartsWith("LEFT") ? 1 : chain[c].StartsWith("RIGHT") ? -1 : 0;
                sticks.Add((b, a, end, sd, sd != 0 && !chain[c].Contains("CLAVICLE"), chain[c].Contains("THIGH") || chain[c].Contains("CALF") || chain[c].Contains("FOOT") || chain[c].Contains("TOE")));
            }
        float pad = 0.015f * H, legTop = m.G + 0.25f * (m.N - m.G);
        var acc = new Dictionary<int, float>[n];
        Parallel.For(0, n, i =>
        {
            var p = new Vector3(pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2]);
            float u = Vector3.Dot(p, m.Left) - m.U0;
            int side = u > 0.08f * m.Tw ? 1 : u < -0.08f * m.Tw ? -1 : 0;
            var best = new List<(int B, float D)>();
            foreach (var s in sticks)
            {
                if (s.Side != 0 && s.Side != side) continue;
                if (s.Leg && p.Y > legTop) continue;
                if (s.Limb && !s.Leg && MathF.Abs(u) < 0.6f * m.Tw) continue;
                best.Add((s.Bone, ToStick(p, s.A, s.B)));
            }
            if (best.Count == 0) foreach (var s in sticks) best.Add((s.Bone, ToStick(p, s.A, s.B)));
            var d = new Dictionary<int, float>();
            foreach (var (b, dist) in best.OrderBy(x => x.D).Take(3))
            {
                float w = 1 / MathF.Pow(dist + pad, 4);
                d[b] = d.GetValueOrDefault(b) + w;
            }
            float sum = d.Values.Sum();
            foreach (var k in d.Keys.ToList()) d[k] /= sum;
            acc[i] = d;
        });
        // smoothed over the surface (points in the same place, a UV seam, are one)
        var near = Neighbours(pos, idx);
        for (int it = 0; it < 3; it++)
        {
            var next = new Dictionary<int, float>[n];
            Parallel.For(0, n, i =>
            {
                var d = acc[i].ToDictionary(x => x.Key, x => x.Value * 0.5f);
                if (near[i].Count == 0) { next[i] = acc[i]; return; }
                float share = 0.5f / near[i].Count;
                foreach (int j in near[i]) foreach (var (b, w) in acc[j]) d[b] = d.GetValueOrDefault(b) + w * share;
                next[i] = d;
            });
            acc = next;
        }
        var bo = new int[n * 4]; var wo = new float[n * 4];
        for (int i = 0; i < n; i++)
        {
            var top = acc[i].Where(x => x.Value > 1e-3f).OrderByDescending(x => x.Value).Take(4).ToList();
            float sum = top.Sum(x => x.Value);
            for (int k = 0; k < 4; k++) { bo[i * 4 + k] = k < top.Count ? top[k].Key : top.Count > 0 ? top[0].Key : 0; wo[i * 4 + k] = k < top.Count && sum > 0 ? top[k].Value / sum : 0; }
        }
        return (bo, wo);
    }

    static float ToStick(Vector3 p, Vector3 a, Vector3 b)
    {
        var ab = b - a; float l = ab.LengthSquared();
        float t = l < 1e-8f ? 0 : Math.Clamp(Vector3.Dot(p - a, ab) / l, 0, 1);
        return Vector3.Distance(p, a + ab * t);
    }

    /// <summary>Each point's neighbours over the triangles, points in one place counting as one.</summary>
    static List<int>[] Neighbours(float[] pos, int[] idx)
    {
        int n = pos.Length / 3;
        var weld = Weld(pos);
        var byGroup = new Dictionary<int, HashSet<int>>();
        for (int t = 0; t + 2 < idx.Length; t += 3)
            for (int k = 0; k < 3; k++)
            {
                int a = weld[idx[t + k]], b = weld[idx[t + (k + 1) % 3]];
                if (a == b) continue;
                (byGroup.TryGetValue(a, out var sa) ? sa : byGroup[a] = []).Add(b);
                (byGroup.TryGetValue(b, out var sb) ? sb : byGroup[b] = []).Add(a);
            }
        var firstOf = new Dictionary<int, List<int>>();
        for (int i = 0; i < n; i++) (firstOf.TryGetValue(weld[i], out var l) ? l : firstOf[weld[i]] = []).Add(i);
        var outp = new List<int>[n];
        for (int i = 0; i < n; i++)
            outp[i] = byGroup.TryGetValue(weld[i], out var g) ? [.. g.Select(x => firstOf[x][0])] : [];
        return outp;
    }

    static int[] Weld(float[] pos)
    {
        int n = pos.Length / 3;
        var same = new Dictionary<(float, float, float), int>();
        var g = new int[n];
        for (int i = 0; i < n; i++)
        {
            var key = (pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2]);
            if (!same.TryGetValue(key, out int at)) same[key] = at = same.Count;
            g[i] = at;
        }
        return g;
    }

    // ── onto his skeleton ───────────────────────────────────────────────────────────────────

    /// <summary>
    /// The model bent and sized onto his skeleton: every main bone of its own (<paramref name="joints"/>, NaN where it has none)
    /// is turned onto his and stretched to his length, and each point goes where its bones take it. Bones it has none of are
    /// left where they are. First it is made his size as a whole (by its body and legs), so a model made ten times bigger is
    /// not ten times too thick on him; then each bone is only lengthened or shortened.
    /// </summary>
    public static float[] Retarget(float[] pos, int[] bones, float[] w, Vector3[] joints, Him him) => Retarget(pos, bones, w, joints, him, out _);

    public static float[] Retarget(float[] pos, int[] bones, float[] w, Vector3[] joints, Him him, out float size)
    {
        int nb = him.Bones.Length;
        var has = new bool[nb];
        for (int b = 0; b < nb; b++) has[b] = b < joints.Length && !float.IsNaN(joints[b].X);
        int NextOf(string[] chain, int i)
        {
            for (int j = i + 1; j < chain.Length; j++) if (Bone(him.Bones, chain[j]) is var x and >= 0 && has[x]) return x;
            return -1;
        }
        // how much bigger he is, as a whole: his body and legs against its own (all its bones if those aren't there)
        double lm = 0, lh = 0;
        foreach (int c in new[] { 0, 3, 4, 1, 2 })
        {
            if (c == 1 && lm > 0) break;
            for (int i = 0; i < Chains[c].Length; i++)
                if (Bone(him.Bones, Chains[c][i]) is var b and >= 0 && has[b] && NextOf(Chains[c], i) is var nx and >= 0)
                { lm += (joints[nx] - joints[b]).Length(); lh += (him.J[nx] - him.J[b]).Length(); }
        }
        float g = lm > 1e-6 && lh > 1e-6 ? (float)(lh / lm) : 1f;
        size = g;
        // and which way it stands against him, as a whole (by its hips and shoulders): a bone that stands up (the spine, the
        // legs) can't tell a body turned round from one that isn't, so the whole body is turned his way first
        var whole = Facing(joints, has, him.J, him.Bones);
        // every main bone: its joint in the model and in him, its turn, its stretch and along what
        var fit = new (Vector3 From, Vector3 To, Quaternion Q, float S, Vector3 Axis)?[nb];
        for (int c = 0; c < Chains.Length; c++)
        {
            var chain = Chains[c];
            int up = ChainFrom[c] is { } f ? Bone(him.Bones, f) : -1;
            var last = up >= 0 && fit[up] is { } u ? (u.Q, g, u.Axis) : (whole, g, Vector3.UnitY);
            for (int i = 0; i < chain.Length; i++)
            {
                int b = Bone(him.Bones, chain[i]);
                if (b < 0 || !has[b]) continue;
                int next = NextOf(chain, i);
                // (the last of a chain, the head, a hand, a toe: turned as the one before it, only made his size)
                last = (last.Item1, g, last.Item3);
                if (next >= 0)
                {
                    var dm = joints[next] - joints[b]; var dh = him.J[next] - him.J[b];
                    if (dm.Length() > 1e-3f && dh.Length() > 1e-3f)
                    {
                        var am = Vector3.Normalize(dm);
                        last = (Quaternion.Concatenate(whole, Turn(Vector3.Transform(am, whole), Vector3.Normalize(dh))), Math.Clamp(dh.Length() / dm.Length() / g, 0.2f, 5f) * g, am);
                    }
                }
                fit[b] = (joints[b], him.J[b], last.Item1, last.Item2, last.Item3);
            }
        }
        // the others go with the main bone they hang from (fingers with the hand, the face with the head...)
        var use = new int[nb];
        for (int b = 0; b < nb; b++)
        {
            int at = b, guard = 0;
            while (at >= 0 && fit[at] is null && guard++ < 64) at = him.Bones[at].Parent;
            use[b] = at >= 0 && fit[at] is not null ? at : Bone(him.Bones, "PELVIS") is var pv and >= 0 && fit[pv] is not null ? pv : -1;
        }
        int n = pos.Length / 3;
        var outp = new float[pos.Length];
        Parallel.For(0, n, i =>
        {
            var p = new Vector3(pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2]);
            var q = Vector3.Zero; float sum = 0;
            for (int k = 0; k < 4; k++)
            {
                float ww = w[i * 4 + k]; int b = bones[i * 4 + k];
                if (ww <= 0 || b < 0 || b >= nb || use[b] < 0) continue;
                var (from, to, turn, s, axis) = fit[use[b]]!.Value;
                var d = p - from; float a = Vector3.Dot(d, axis);
                q += (to + Vector3.Transform(d * g + axis * (a * (s - g)), turn)) * ww; sum += ww;
            }
            if (sum <= 0) q = p; else q /= sum;
            (outp[i * 3], outp[i * 3 + 1], outp[i * 3 + 2]) = (q.X, q.Y, q.Z);
        });
        return outp;
    }

    /// <summary>The turn from the way a body stands (up its spine, across its hips and shoulders) to the way he does; none if it can't be told.</summary>
    static Quaternion Facing(Vector3[] joints, bool[] has, Vector3[] his, CharBone[] bones)
    {
        Vector3? Frame(Vector3[] j, bool all, out Vector3 l)
        {
            l = Vector3.Zero;
            Vector3? At(string n) => Bone(bones, n) is var b and >= 0 && (all || has[b]) ? j[b] : null;
            var pelvis = At("PELVIS");
            var top = At("NECK") ?? At("SPINE_1") ?? At("HEAD");
            if (pelvis is null || top is null) return null;
            foreach (var (a, b) in new[] { ("LEFT_THIGH", "RIGHT_THIGH"), ("LEFT_UPPER_ARM", "RIGHT_UPPER_ARM"), ("LEFT_CLAVICLE", "RIGHT_CLAVICLE") })
                if (At(a) is { } x && At(b) is { } y) l += x - y;
            return l.LengthSquared() < 1e-8f ? null : top.Value - pelvis.Value;
        }
        if (Frame(joints, false, out var lm) is not { } um || Frame(his, true, out var lh) is not { } uh) return Quaternion.Identity;
        static Matrix4x4 Rows(Vector3 up, Vector3 left)
        {
            var u = Vector3.Normalize(up);
            var l = left - u * Vector3.Dot(left, u);
            l = l.LengthSquared() < 1e-8f ? Vector3.UnitX : Vector3.Normalize(l);
            var f = Vector3.Cross(l, u);
            return new Matrix4x4(l.X, l.Y, l.Z, 0, u.X, u.Y, u.Z, 0, f.X, f.Y, f.Z, 0, 0, 0, 0, 1);
        }
        var q = Quaternion.CreateFromRotationMatrix(Matrix4x4.Transpose(Rows(um, lm)) * Rows(uh, lh));
        return float.IsNaN(q.X) ? Quaternion.Identity : Quaternion.Normalize(q);
    }

    // ── its faces out ───────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Each piece of the model (what hangs together) facing out: the side of its triangles the game draws (its winding,
    /// <see cref="HiroBody.Normals"/>) should look out. A closed piece (a body, a head, an eye: few open edges) is judged by the
    /// room it closes in, which is less than nothing when it is inside out; an open one (a cape, a strip of hair) by whether
    /// its faces look away from his bones, and turned only when clearly not. <paramref name="why"/> gets a line a piece.
    /// </summary>
    public static int[] FaceOut(float[] pos, int[] idx, Him him, out int flipped, List<string>? why = null)
    {
        var sticks = new List<(Vector3 A, Vector3 B)>();
        foreach (var chain in Chains)
            for (int c = 0; c < chain.Length; c++)
            {
                int b = Bone(him.Bones, chain[c]);
                if (b < 0) continue;
                int nb = c + 1 < chain.Length ? Bone(him.Bones, chain[c + 1]) : -1;
                int pb = c > 0 ? Bone(him.Bones, chain[c - 1]) : -1;
                sticks.Add((him.J[b], nb >= 0 ? him.J[nb] : pb >= 0 ? him.J[b] + (him.J[b] - him.J[pb]) * 0.5f : him.J[b]));
            }
        int n = pos.Length / 3, tris = idx.Length / 3;
        var weld = Weld(pos);
        var parent = Enumerable.Range(0, n).ToArray();
        int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
        var firstAt = new Dictionary<int, int>();
        for (int i = 0; i < n; i++) if (!firstAt.TryAdd(weld[i], i)) parent[Find(i)] = Find(firstAt[weld[i]]);
        for (int t = 0; t < tris; t++) { parent[Find(idx[t * 3 + 1])] = Find(idx[t * 3]); parent[Find(idx[t * 3 + 2])] = Find(idx[t * 3]); }
        Vector3 P(int i) => new(pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2]);
        var root = new int[tris];
        for (int t = 0; t < tris; t++) root[t] = Find(idx[t * 3]);
        // each piece's middle, its open edges (used by one triangle only) and all its edges
        var mid = new Dictionary<int, (Vector3 Sum, double Area)>();
        var edges = new Dictionary<(int, int), int>();
        for (int t = 0; t < tris; t++)
        {
            var (a, b, c) = (P(idx[t * 3]), P(idx[t * 3 + 1]), P(idx[t * 3 + 2]));
            float ar = Vector3.Cross(b - a, c - a).Length();
            var o = mid.GetValueOrDefault(root[t]);
            mid[root[t]] = (o.Sum + (a + b + c) / 3 * ar, o.Area + ar);
            for (int k = 0; k < 3; k++)
            {
                int x = weld[idx[t * 3 + k]], y = weld[idx[t * 3 + (k + 1) % 3]];
                if (x == y) continue;
                var e = (Math.Min(x, y), Math.Max(x, y));
                edges[e] = edges.GetValueOrDefault(e) + 1;
            }
        }
        var open = new Dictionary<int, (int Open, int All)>();
        var firstWith = new Dictionary<int, int>();
        for (int i = 0; i < n; i++) firstWith.TryAdd(weld[i], i);
        foreach (var (e, count) in edges)
        {
            int r = Find(firstWith[e.Item1]);
            var o = open.GetValueOrDefault(r);
            open[r] = (o.Open + (count == 1 ? 1 : 0), o.All + 1);
        }
        var vol = new double[tris];
        var vote = new double[tris];
        Parallel.For(0, tris, t =>
        {
            var (a, b, c) = (P(idx[t * 3]), P(idx[t * 3 + 1]), P(idx[t * 3 + 2]));
            var nrm = Vector3.Cross(c - a, b - a);
            float area = nrm.Length();
            if (area < 1e-10f) return;
            var (sum, all) = mid[root[t]];
            vol[t] = Vector3.Dot(a - sum / (float)Math.Max(all, 1e-12), nrm);
            var m = (a + b + c) / 3;
            float bestD = float.MaxValue; var bestQ = m;
            foreach (var (s0, s1) in sticks)
            {
                var ab = s1 - s0; float l = ab.LengthSquared();
                float k = l < 1e-8f ? 0 : Math.Clamp(Vector3.Dot(m - s0, ab) / l, 0, 1);
                var q = s0 + ab * k; float d = Vector3.DistanceSquared(m, q);
                if (d < bestD) { bestD = d; bestQ = q; }
            }
            var away = m - bestQ;
            if (away.LengthSquared() < 1e-8f) return;
            vote[t] = Math.Sign(Vector3.Dot(nrm, away)) * (double)area;
        });
        var sums = new Dictionary<int, (double V, double AbsV, double S, double AbsS, int Tris)>();
        for (int t = 0; t < tris; t++)
        {
            var o = sums.GetValueOrDefault(root[t]);
            sums[root[t]] = (o.V + vol[t], o.AbsV + Math.Abs(vol[t]), o.S + vote[t], o.AbsS + Math.Abs(vote[t]), o.Tris + 1);
        }
        // the closed pieces that clearly close a room in or out first (sure); every other piece goes as most of those went (a
        // model made inside out is so all over) unless both its room and its faces against his bones clearly say otherwise
        var turn = new HashSet<int>();
        var order = sums.OrderByDescending(x => x.Value.Tris).ToList();
        var said = new Dictionary<int, string>();
        double closedTurned = 0, closedAll = 0;
        bool Closed(int r) { var (op, all) = open.GetValueOrDefault(r); return all > 0 && op <= 0.1 * all; }
        double Rv((double V, double AbsV, double S, double AbsS, int Tris) s) => s.AbsV > 0 ? s.V / s.AbsV : 0;
        double Rs((double V, double AbsV, double S, double AbsS, int Tris) s) => s.AbsS > 0 ? s.S / s.AbsS : 0;
        foreach (var (r, s) in order)
            if (Closed(r) && Math.Abs(Rv(s)) > 0.5)
            {
                closedAll += s.AbsV;
                if (Rv(s) < 0) { turn.Add(r); closedTurned += s.AbsV; }
                said[r] = "by its room";
            }
        bool most = closedAll > 0 && closedTurned > closedAll / 2;
        foreach (var (r, s) in order)
        {
            if (said.ContainsKey(r)) continue;
            double rs = Rs(s), rv = Rv(s);
            bool fine = rs > 0.5 && rv > 0.5, wrong = rs < -0.5 && rv < -0.5;
            bool flip = most ? !fine : wrong;
            if (flip) turn.Add(r);
            said[r] = fine || wrong ? "by its room and his bones" : "as the rest";
        }
        if (why is not null)
            foreach (var (r, s) in order.Where(x => x.Value.Tris >= 10 || turn.Contains(x.Key)))
            {
                var (op, all) = open.GetValueOrDefault(r);
                why.Add($"{s.Tris} tris, {(Closed(r) ? "closed" : "open")} ({op}/{all} edges open), room {Rv(s):+0.00;-0.00}, from his bones {Rs(s):+0.00;-0.00}: {said[r]}{(turn.Contains(r) ? " → turned round" : "")}");
            }
        var outp = (int[])idx.Clone();
        flipped = 0;
        for (int t = 0; t < tris; t++)
            if (turn.Contains(root[t])) { (outp[t * 3 + 1], outp[t * 3 + 2]) = (outp[t * 3 + 2], outp[t * 3 + 1]); flipped++; }
        return outp;
    }

    // ── someone else's bones by name ────────────────────────────────────────────────────────

    /// <summary>
    /// Which of his bones each bone of a model's skeleton is (-1: none of his; it then goes with its parent): his own names first,
    /// then the names other programs give them (Mixamo "mixamorig:LeftForeArm", Blender "forearm.L", Unreal "lowerarm_l", 3ds Max
    /// "Bip01 L Forearm"...). A chain of spine bones: the lowest is his SPINE, the rest his SPINE_1.
    /// </summary>
    public static int[] MapBones(IReadOnlyList<(string Name, int Parent)> bones, CharBone[] hiro)
    {
        var map = new int[bones.Count];
        var role = new string?[bones.Count];
        int Depth(int b) { int d = 0; while (b >= 0 && d < 256) { b = bones[b].Parent; d++; } return d; }
        var spines = new List<int>();
        for (int b = 0; b < bones.Count; b++)
        {
            map[b] = HiroBody.BoneOf(hiro, bones[b].Name);
            if (map[b] >= 0) continue;
            var (side, core) = Split(bones[b].Name);
            string? r = core switch
            {
                "hips" or "hip" or "pelvis" => "PELVIS",
                "neck" => "NECK",
                "head" => "HEAD",
                "shoulder" or "clavicle" or "collar" or "collarbone" => "CLAVICLE",
                "arm" or "upperarm" or "uparm" => "UPPER_ARM",
                "forearm" or "lowerarm" or "elbow" => "FOREARM",
                "hand" or "wrist" => "HAND",
                "upleg" or "thigh" or "upperleg" => "THIGH",
                "leg" or "calf" or "shin" or "lowerleg" or "knee" => "CALF",
                "foot" or "ankle" => "FOOT",
                "toebase" or "toe" or "toes" or "ball" => "TOE",
                _ when core.StartsWith("spine") || core.StartsWith("chest") || core.StartsWith("upperchest") || core.StartsWith("torso") => "spine",
                _ when core.StartsWith("neck") => "NECK",
                _ => null,
            };
            if (r == "spine") { spines.Add(b); continue; }
            if (r is null) { map[b] = -1; continue; }
            bool limb = r is not ("PELVIS" or "NECK" or "HEAD");
            if (limb && side == 0) { map[b] = -1; continue; }
            map[b] = Bone(hiro, limb ? (side > 0 ? "LEFT_" : "RIGHT_") + r : r);
        }
        // the spine: lowest first; with no hip bone of its own the lowest is the hips (Blender's "spine" is)
        spines.Sort((a, b) => Depth(a).CompareTo(Depth(b)));
        bool Has(string n) => map.Any(x => x >= 0 && hiro[x].Name == n);
        bool hips = Has("PELVIS"), spine = Has("SPINE");
        // a long spine and no head (Blender's Rigify: spine .004/.005 the neck, .006 the head)
        if (!Has("HEAD") && spines.Count >= 5)
        {
            map[spines[^1]] = Bone(hiro, "HEAD"); spines.RemoveAt(spines.Count - 1);
            if (!Has("NECK")) { map[spines[^1]] = Bone(hiro, "NECK"); spines.RemoveAt(spines.Count - 1); }
        }
        for (int i = 0; i < spines.Count; i++)
            map[spines[i]] = Bone(hiro, !hips && i == 0 ? "PELVIS" : !spine && i == (hips ? 0 : 1) ? "SPINE" : "SPINE_1");
        return map;
    }

    /// <summary>Words in bone names that say nothing about which bone it is (VRoid "J_Bip_C_", Character Creator "CC_Base_", 3ds Max "Bip01", Blender "DEF-"...).</summary>
    static readonly HashSet<string> Junk = ["j", "bip", "bip01", "bip001", "c", "mixamorig", "def", "org", "mch", "cc", "base", "valvebiped", "jnt", "bn", "joint", "bone"];

    /// <summary>A bone name's side (1 left, -1 right, 0 neither) and what is left of it, small and without separators.</summary>
    static (int Side, string Core) Split(string name)
    {
        var s = name[(name.LastIndexOfAny([':', '|']) + 1)..];
        var low = s.ToLowerInvariant();
        int side = 0;
        if (low.Contains("left")) { side = 1; low = low.Replace("left", " "); }
        else if (low.Contains("right")) { side = -1; low = low.Replace("right", " "); }
        var words = low.Split([' ', '_', '.', '-'], StringSplitOptions.RemoveEmptyEntries).ToList();
        if (side == 0)
        {
            int at = words.FindIndex(x => x is "l" or "r");
            if (at >= 0) { side = words[at] == "l" ? 1 : -1; words.RemoveAt(at); }
            else if (words.Count == 1 && s.Length > 1 && (s[0] == 'L' || s[0] == 'R') && char.IsUpper(s[1])) { side = s[0] == 'L' ? 1 : -1; words[0] = words[0][1..]; }
        }
        words.RemoveAll(Junk.Contains);
        var core = string.Concat(words);
        // numbers on the end of a limb (Unreal's "upperarm_l", "spine_01"): kept for the spine's order only
        if (!core.StartsWith("spine")) core = core.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        return (side, core);
    }
}
