using System.Numerics;
using System.Text.Json.Nodes;
using MiniNinjas.Mods;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// Mod Studio's side of <see cref="Unmirror"/> (the author 2026-12-23: "for all ninjas can we make a non mirrored texture version?
/// for mod studio"): a ninja's parts cut down the middle the way the launcher cuts the game's, so the view, and an FBX, wear a
/// sheet just as the game will.
/// </summary>
/// <remarks>
/// subjects.json holds a body as the level does (no turn: their left is +x), so the same rule cuts it: a triangle is on the
/// side its middle is on, and a point both sides use is made twice. A part of 40-byte points (Hiro's head ribbon) the game does
/// not cut: it takes the top half, as here.
/// </remarks>
public static class UnmirrorParts
{
    static HashSet<int>? _stiff;

    /// <summary>Is subjects.json part <paramref name="index"/> made of 40-byte points (the recipe's stride), which take the top uncut?</summary>
    public static bool Stiff(int index)
    {
        if (_stiff is null)
        {
            var s = new HashSet<int>();
            try
            {
                int i = 0;
                foreach (var p in SubjectsBuild.Recipe()["parts"]!.AsArray())
                {
                    if (p?["stride"] is JsonNode n && (int)n.GetValue<double>() == 40) s.Add(i);
                    i++;
                }
            }
            catch { }
            _stiff = s;
        }
        return _stiff.Contains(index);
    }

    /// <summary>A part as it is drawn with a sheet.</summary>
    public static MeshPart Cut(MeshPart p, bool stiff)
    {
        if (p.Uv is null) return p;
        if (stiff) return p with { Uv = TopUvs(p.Uv) };
        var c = Split(p.Pos, p.Idx);
        return p with { Pos = Pick(p.Pos, c.From, 3), Idx = c.Tris, Uv = Uvs(p.Uv, c), Alpha = p.Alpha is null ? null : Pick(p.Alpha, c.From, 1) };
    }

    /// <summary>Points as flat x, y, z, cut down x = 0 (+x is their left).</summary>
    public static Unmirror.Cut Split(float[] pos, int[] tris)
    {
        var v = new Vector3[pos.Length / 3];
        for (int i = 0; i < v.Length; i++) v[i] = new(pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2]);
        return Unmirror.Split(v, tris, Vector3.UnitX, Vector3.Zero);
    }

    /// <summary>Every point's place on the sheet, after the cut.</summary>
    public static float[] Uvs(float[] uv, Unmirror.Cut c)
    {
        var o = new float[c.From.Length * 2];
        for (int i = 0; i < c.From.Length; i++)
        {
            int f = c.From[i];
            var q = Unmirror.Place(new Vector2(uv[f * 2], uv[f * 2 + 1]), c.Right[i]);
            o[i * 2] = q.X; o[i * 2 + 1] = q.Y;
        }
        return o;
    }

    /// <summary>Places on the top half (their left), uncut.</summary>
    public static float[] TopUvs(float[] uv)
    {
        var o = (float[])uv.Clone();
        for (int i = 1; i < o.Length; i += 2) o[i] *= 0.5f;
        return o;
    }

    /// <summary>A per-point list (<paramref name="k"/> numbers a point) for the points after the cut.</summary>
    public static T[] Pick<T>(T[] a, int[] from, int k)
    {
        var o = new T[from.Length * k];
        for (int i = 0; i < from.Length; i++) Array.Copy(a, from[i] * k, o, i * k, k);
        return o;
    }
}
