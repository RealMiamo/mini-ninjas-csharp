using System.Numerics;
using MiniNinjas.Mods;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// Any character's skeleton, posed by any of the game's animations.
/// </summary>
/// <remarks>
/// THE RULE (2026-12-15), the same for every skeleton in the game:
/// <list type="bullet">
/// <item>a track names its bone by number; the skeleton's own table (<see cref="Character.Route"/>) says which bone that is.
/// ⚠ The table of the level the CLIP is from (GameLevel.RouteOf): a face's bones have other numbers in every level;</item>
/// <item>the track's turn IS the bone's turn on its parent, and its place IS the bone's place on its parent: they simply
/// take the place of <see cref="CharBone.Rest"/>. A bone with no track keeps its rest;</item>
/// <item>the first track is the root's (GROUND, the spot on the floor): how the character travels (forward is -z) and turns
/// in the world. <see cref="Pose"/> turns it but keeps it where it stands, so that it stays in view;</item>
/// <item>bone in the model = own * parent's (row vectors), and a point follows inverse(bind) * bone.</item>
/// </list>
/// It took this long because the bind matrices were first read with their axes in the wrong order (they are stored z, y, x).
/// That left a different leftover turn on every bone, and those were measured in the running game, for Hiro only and for 25 of
/// his bones exactly (hiro_anim_calib.json, now only in scripts/python). Read the right way round the leftovers are all nothing:
/// on those 25 bones this agrees with the measured poses to 0.00°. The ones it disagrees on were the guessed ones (thighs,
/// collarbones, fingers), and here the feet stand flat on the floor where they used to sink in.
/// <para>
/// ⚠ SOME CLIPS WERE MADE FOR ANOTHER BODY: nearly all of the Ninja Master's and a tenth of Futo's for the small ninjas' one. A
/// track's places are the limb lengths of the body it was made on, so played as they are they squeeze the character to that
/// size. Such a clip keeps the turns and takes the lengths from the skeleton itself; only the hips still move, by as much as
/// the legs are shorter or longer. (What the game does there is not known.)
/// </para>
/// </remarks>
sealed class CharRig
{
    public readonly CharBone[] Bones;
    readonly byte[] _route;
    readonly Matrix4x4[] _inverse;

    public CharRig(CharBone[] bones, byte[] route)
    {
        Bones = bones; _route = route;
        _inverse = [.. bones.Select(b => Matrix4x4.Invert(b.World, out var i) ? i : Matrix4x4.Identity)];
    }

    /// <summary>Which bone a track moves, or -1 when this skeleton has no such bone.</summary>
    public int BoneOf(AnmFile.Track t) => t.BoneId < _route.Length && _route[t.BoneId] < Bones.Length ? _route[t.BoneId] : -1;

    public Matrix4x4[] Bind => [.. Bones.Select(b => b.World)];

    /// <summary>How far a clip takes the character (cm) and how much it turns it (degrees), from its first frame to its last.</summary>
    public static (float Far, float Turn) Travel(AnmFile.Clip clip, CharRig rig)
    {
        if (clip.Tracks.FirstOrDefault(t => rig.BoneOf(t) is var b && b >= 0 && rig.Bones[b].Parent < 0) is not { } g) return (0, 0);
        float turn = g.Rot.Length < 2 ? 0 : MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(Quaternion.Normalize(g.Rot[0]), Quaternion.Normalize(g.Rot[^1]))), 0, 1)) * 360 / MathF.PI;
        return (g.Pos.Length < 2 ? 0 : Vector3.Distance(g.Pos[0], g.Pos[^1]), turn);
    }

    static bool IsAttach(string name) => name.Contains("attach", StringComparison.OrdinalIgnoreCase) || name.Contains("aim_bone", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Null when the clip was made for this body; else how long this body's legs are next to those of the one it was made for.
    /// </summary>
    public float? OtherBody(AnmFile.Clip clip)
    {
        float off = 0, own = 0, legs = 0, theirs = 0;
        foreach (var t in clip.Tracks)
        {
            int b = BoneOf(t);
            // the hips travel and what is held in a hand moves: only limbs have a length to compare
            if (b < 0 || t.Pos.Length == 0 || Bones[b].Parent <= 0 || IsAttach(Bones[b].Name)) continue;
            var rest = Bones[b].Rest.Translation;
            float l = rest.Length();
            if (l < 1f) continue;
            off += Vector3.Distance(t.Pos[0], rest); own += l;
            if (Bones[b].Name.EndsWith("CALF", StringComparison.Ordinal) || Bones[b].Name.EndsWith("FOOT", StringComparison.Ordinal)) { legs += l; theirs += t.Pos[0].Length(); }
        }
        if (own == 0 || off / own < 0.05f) return null;
        return theirs > 0 ? legs / theirs : 1f;
    }

    /// <summary>Where every bone is (in the model's space) at frame <paramref name="f"/> of a clip; no clip = as modelled.</summary>
    public Matrix4x4[] Pose(AnmFile.Clip? clip, double f, float? otherBody = null)
    {
        var own = new Matrix4x4[Bones.Length];
        for (int b = 0; b < own.Length; b++) own[b] = Bones[b].Rest;
        foreach (var t in clip?.Tracks ?? [])
        {
            int b = BoneOf(t);
            if (b < 0) continue;
            var at = own[b].Translation;
            if (t.Rot.Length > 0)
            {
                var (lo, hi, part) = Between(t.RotTimes, f);
                own[b] = Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(Quaternion.Slerp(t.Rot[lo], t.Rot[hi], part)));
            }
            if (t.Pos.Length > 0 && Bones[b].Parent >= 0 && (otherBody is null || Bones[b].Parent <= 0 || IsAttach(Bones[b].Name)))
            {
                var (lo, hi, part) = Between(t.PosTimes, f);
                at = Vector3.Lerp(t.Pos[lo], t.Pos[hi], part) * (Bones[b].Parent == 0 ? otherBody ?? 1f : 1f);
            }
            own[b].Translation = at;
        }
        var world = new Matrix4x4[own.Length];
        for (int b = 0; b < own.Length; b++) world[b] = Bones[b].Parent < 0 ? own[b] : own[b] * world[Bones[b].Parent];   // (a parent always comes first)
        return world;
    }

    /// <summary>What each bone does to the points that follow it, from where the bones are.</summary>
    public Matrix4x4[] Skin(Matrix4x4[] world)
    {
        var s = new Matrix4x4[world.Length];
        for (int b = 0; b < s.Length; b++) s[b] = _inverse[b] * world[b];
        return s;
    }

    /// <summary>A part's points moved by their bones.</summary>
    public static float[] Move(float[] pos, int[] bones, float[] weights, Matrix4x4[] skin)
    {
        var o = new float[pos.Length];
        for (int v = 0, n = pos.Length / 3; v < n; v++)
        {
            var p = new Vector3(pos[v * 3], pos[v * 3 + 1], pos[v * 3 + 2]); var q = Vector3.Zero;
            for (int k = v * 4; k < v * 4 + 4; k++) if (weights[k] > 0) q += Vector3.Transform(p, skin[bones[k]]) * weights[k];
            (o[v * 3], o[v * 3 + 1], o[v * 3 + 2]) = (q.X, q.Y, q.Z);
        }
        return o;
    }

    /// <summary>The keys around a frame, and how far it is from the first to the second.</summary>
    static (int Lo, int Hi, float Part) Between(int[] times, double f)
    {
        if (times.Length == 1 || f <= times[0]) return (0, 0, 0);
        int hi = Array.FindIndex(times, t => t >= f);
        if (hi < 0) return (times.Length - 1, times.Length - 1, 0);
        int span = times[hi] - times[hi - 1];
        return (hi - 1, hi, span > 0 ? (float)((f - times[hi - 1]) / span) : 0);
    }
}
