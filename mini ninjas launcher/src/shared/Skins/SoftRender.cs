using System.Numerics;
using MiniNinjas.Mods;

namespace MiniNinjas.Launcher.Skins;

/// <summary>Triangles with a picture on them, ready to draw.</summary>
public sealed class DrawMesh
{
    public Vector3[] Pos = [];
    public Vector3[] Nrm = [];
    public Vector2[] Uv = [];
    public int[] Idx = [];
    public Rgba? Tex;
    /// <summary>A colour for every point, that the picture is multiplied by. Empty: none.</summary>
    public Vector3[] Tint = [];
    /// <summary>See-through where its picture is (alpha under half), as the game draws it: Suzume's hat sign (<see cref="ModCompiler.CutOutSlots"/>).</summary>
    public bool Cut;

    /// <summary>Smooth normals, with the points that sit on the same spot sharing one (the game splits them at texture seams).</summary>
    public void MakeNormals()
    {
        var acc = new Dictionary<(int, int, int), Vector3>();
        (int, int, int) Key(Vector3 p) => ((int)MathF.Round(p.X * 50), (int)MathF.Round(p.Y * 50), (int)MathF.Round(p.Z * 50));
        for (int t = 0; t + 2 < Idx.Length; t += 3)
        {
            var (a, b, c) = (Pos[Idx[t]], Pos[Idx[t + 1]], Pos[Idx[t + 2]]);
            var n = Vector3.Cross(b - a, c - a);
            if (!float.IsFinite(n.X + n.Y + n.Z)) continue;
            foreach (var p in (Vector3[])[a, b, c]) { var k = Key(p); acc[k] = acc.GetValueOrDefault(k) + n; }
        }
        Nrm = new Vector3[Pos.Length];
        for (int i = 0; i < Pos.Length; i++)
        {
            var n = acc.GetValueOrDefault(Key(Pos[i]));
            Nrm[i] = n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : Vector3.UnitY;
        }
    }
}

/// <summary>How to look at it: turned by Yaw, tipped by Pitch, rolled by Roll (radians), Zoom 1 = fills the picture.</summary>
public readonly record struct View(float Yaw, float Pitch = 0.10f, float Roll = 0, float Zoom = 1, bool Shadow = true);

/// <summary>
/// Draws a ninja or a weapon into a picture, on the CPU.
/// </summary>
/// <remarks>
/// ⚠ NO GRAPHICS CARD, ON PURPOSE. The launcher has no 3D view and this project may not take one
/// (plain net10.0, also meant for Linux). A ninja is about five thousand triangles: a picture is a
/// few milliseconds, quick enough to turn under the mouse.
/// </remarks>
public static class SoftRender
{
    /// <summary>The middle, half size and widest turning radius of what will be drawn.</summary>
    public static (Vector3 Mid, Vector3 Half, float Radius) Bounds(IEnumerable<DrawMesh> meshes)
    {
        var mn = new Vector3(float.MaxValue); var mx = new Vector3(float.MinValue);
        foreach (var m in meshes)
            foreach (int i in m.Idx)
            {
                var p = m.Pos[i];
                if (!float.IsFinite(p.X + p.Y + p.Z)) continue;
                mn = Vector3.Min(mn, p); mx = Vector3.Max(mx, p);
            }
        if (mn.X > mx.X) return (Vector3.Zero, Vector3.One, 1);
        var mid = (mn + mx) / 2;
        float r = 0;
        foreach (var m in meshes)
            foreach (int i in m.Idx)
            {
                var p = m.Pos[i] - mid;
                if (float.IsFinite(p.X + p.Y + p.Z)) r = Math.Max(r, MathF.Sqrt(p.X * p.X + p.Z * p.Z));
            }
        return (mid, (mx - mn) / 2, Math.Max(r, 1e-3f));
    }

    /// <summary>Draw it w x h on a see-through background (straight alpha RGBA).</summary>
    public static Rgba Draw(IReadOnlyList<DrawMesh> meshes, int w, int h, View view, int ss = 2)
    {
        int W = w * ss, H = h * ss;
        var col = new float[W * H * 3];
        var cov = new bool[W * H];
        var shadowOnly = new bool[W * H];
        var zb = new float[W * H];
        var (mid, half, rad) = Bounds(meshes);
        var rot = Matrix4x4.CreateRotationY(view.Yaw) * Matrix4x4.CreateRotationX(view.Pitch) * Matrix4x4.CreateRotationZ(view.Roll);

        // how big it comes out: on an upright spin, by the widest it ever gets, so a turn does not wobble
        float ex, ey;
        if (view.Roll == 0) { ex = rad; ey = half.Y * MathF.Cos(view.Pitch) + rad * MathF.Abs(MathF.Sin(view.Pitch)); }
        else
        {
            ex = ey = 1e-3f;
            foreach (var m in meshes)
                foreach (int i in m.Idx)
                {
                    var p = Vector3.Transform(m.Pos[i] - mid, rot);
                    if (float.IsFinite(p.X + p.Y)) { ex = Math.Max(ex, MathF.Abs(p.X)); ey = Math.Max(ey, MathF.Abs(p.Y)); }
                }
        }
        float scale = Math.Min(W * 0.47f / ex, H * 0.455f / ey) * view.Zoom;
        // a camera a few lengths away: near things a little bigger, which is what makes it look solid
        float dist = Math.Max(ex, ey) * 5.5f;
        float cx = W / 2f, cy = H / 2f;

        if (view.Shadow && view.Roll == 0)
            DrawShadow(col, shadowOnly, W, H, cx, cy + half.Y * scale * 0.97f, rad * scale * 0.62f);

        var l1 = Vector3.Normalize(new Vector3(-0.45f, 0.75f, 0.75f));
        var l2 = Vector3.Normalize(new Vector3(0.9f, 0.15f, 0.25f));
        foreach (var m in meshes)
        {
            int n = m.Pos.Length;
            var sx = new float[n]; var sy = new float[n]; var iz = new float[n]; var li = new float[n]; var ri = new float[n];
            for (int i = 0; i < n; i++)
            {
                var p = Vector3.Transform(m.Pos[i] - mid, rot);
                if (!float.IsFinite(p.X + p.Y + p.Z)) { iz[i] = float.NaN; continue; }
                float f = dist / Math.Max(dist * 0.1f, dist - p.Z);
                sx[i] = cx + p.X * scale * f; sy[i] = cy - p.Y * scale * f; iz[i] = f;
                var nr = i < m.Nrm.Length ? Vector3.TransformNormal(m.Nrm[i], rot) : Vector3.UnitZ;
                if (nr.Z < 0) nr = -nr;                     // both sides are drawn, both face us
                float d1 = Math.Max(0, Vector3.Dot(nr, l1)), d2 = Math.Max(0, Vector3.Dot(nr, l2));
                li[i] = 0.50f + 0.62f * d1 + 0.14f * d2;
                ri[i] = 0.18f * MathF.Pow(1 - Math.Clamp(nr.Z, 0, 1), 3f);
            }
            var px = m.Tex?.Pixels; int tw = m.Tex?.Width ?? 0, th = m.Tex?.Height ?? 0;
            bool hasUv = px is not null && m.Uv.Length >= n, tinted = m.Tint.Length >= n;
            for (int t = 0; t + 2 < m.Idx.Length; t += 3)
            {
                int a = m.Idx[t], b = m.Idx[t + 1], c = m.Idx[t + 2];
                if (float.IsNaN(iz[a]) || float.IsNaN(iz[b]) || float.IsNaN(iz[c])) continue;
                float area = (sx[b] - sx[a]) * (sy[c] - sy[a]) - (sx[c] - sx[a]) * (sy[b] - sy[a]);
                if (MathF.Abs(area) < 1e-6f) continue;
                int x0 = Math.Max(0, (int)MathF.Floor(Math.Min(sx[a], Math.Min(sx[b], sx[c]))));
                int x1 = Math.Min(W - 1, (int)MathF.Ceiling(Math.Max(sx[a], Math.Max(sx[b], sx[c]))));
                int y0 = Math.Max(0, (int)MathF.Floor(Math.Min(sy[a], Math.Min(sy[b], sy[c]))));
                int y1 = Math.Min(H - 1, (int)MathF.Ceiling(Math.Max(sy[a], Math.Max(sy[b], sy[c]))));
                float inv = 1 / area;
                for (int y = y0; y <= y1; y++)
                {
                    float fy = y + 0.5f;
                    for (int x = x0; x <= x1; x++)
                    {
                        float fx = x + 0.5f;
                        float wb = ((fx - sx[a]) * (sy[c] - sy[a]) - (sx[c] - sx[a]) * (fy - sy[a])) * inv;
                        if (wb < 0) continue;
                        float wc = ((sx[b] - sx[a]) * (fy - sy[a]) - (fx - sx[a]) * (sy[b] - sy[a])) * inv;
                        if (wc < 0) continue;
                        float wa = 1 - wb - wc;
                        if (wa < 0) continue;
                        float z = wa * iz[a] + wb * iz[b] + wc * iz[c];
                        int o = y * W + x;
                        if (z <= zb[o]) continue;
                        float r = 0.72f, g = 0.70f, bl = 0.67f, al = 1;
                        if (hasUv)
                        {
                            float u = (wa * m.Uv[a].X * iz[a] + wb * m.Uv[b].X * iz[b] + wc * m.Uv[c].X * iz[c]) / z;
                            float v = (wa * m.Uv[a].Y * iz[a] + wb * m.Uv[b].Y * iz[b] + wc * m.Uv[c].Y * iz[c]) / z;
                            if (float.IsFinite(u) && float.IsFinite(v)) Sample(px!, tw, th, u, v, out r, out g, out bl, out al);
                        }
                        if (m.Cut && al < 0.5f) continue;       // (clear: what is behind it shows)
                        zb[o] = z;
                        if (tinted)
                        {
                            var k = wa * m.Tint[a] + wb * m.Tint[b] + wc * m.Tint[c];
                            r *= k.X; g *= k.Y; bl *= k.Z;
                        }
                        float light = wa * li[a] + wb * li[b] + wc * li[c], rim = wa * ri[a] + wb * ri[b] + wc * ri[c];
                        col[o * 3] = r * light + rim; col[o * 3 + 1] = g * light + rim; col[o * 3 + 2] = bl * light + rim;
                        cov[o] = true;
                        shadowOnly[o] = false;
                    }
                }
            }
        }

        var img = new Rgba(w, h);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float r = 0, g = 0, b = 0, al = 0;
                for (int yy = 0; yy < ss; yy++)
                    for (int xx = 0; xx < ss; xx++)
                    {
                        int o = (y * ss + yy) * W + x * ss + xx;
                        if (shadowOnly[o]) { al += col[o * 3]; continue; }      // the shadow: black, this much of it
                        if (!cov[o]) continue;
                        r += col[o * 3]; g += col[o * 3 + 1]; b += col[o * 3 + 2]; al += 1;
                    }
                if (al <= 0) continue;
                int q = (y * w + x) * 4;
                img.Pixels[q] = B(r / al); img.Pixels[q + 1] = B(g / al); img.Pixels[q + 2] = B(b / al);
                img.Pixels[q + 3] = B(al / (ss * ss));
            }
        return img;
    }

    static byte B(float v) => (byte)Math.Clamp(v * 255f + 0.5f, 0, 255);

    static void DrawShadow(float[] col, bool[] mark, int W, int H, float cx, float y0, float rx)
    {
        float ry = Math.Max(1, rx * 0.17f);
        for (int y = Math.Max(0, (int)(y0 - ry)); y <= Math.Min(H - 1, (int)(y0 + ry)); y++)
            for (int x = Math.Max(0, (int)(cx - rx)); x <= Math.Min(W - 1, (int)(cx + rx)); x++)
            {
                float dx = (x - cx) / rx, dy = (y - y0) / ry, d = dx * dx + dy * dy;
                if (d >= 1) continue;
                int o = y * W + x;
                mark[o] = true; col[o * 3] = 0.55f * (1 - d) * (1 - d);      // kept in red until it is blended
            }
    }

    static void Sample(byte[] px, int w, int h, float u, float v, out float r, out float g, out float b, out float al)
    {
        u -= MathF.Floor(u); v -= MathF.Floor(v);
        float x = u * w - 0.5f, y = v * h - 0.5f;
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
        float fx = x - x0, fy = y - y0;
        x0 = ((x0 % w) + w) % w; y0 = ((y0 % h) + h) % h;
        int x1 = (x0 + 1) % w, y1 = (y0 + 1) % h;
        int a = (y0 * w + x0) * 4, bb = (y0 * w + x1) * 4, c = (y1 * w + x0) * 4, d = (y1 * w + x1) * 4;
        float wa = (1 - fx) * (1 - fy), wb = fx * (1 - fy), wc = (1 - fx) * fy, wd = fx * fy;
        const float k = 1 / 255f;
        r = (px[a] * wa + px[bb] * wb + px[c] * wc + px[d] * wd) * k;
        g = (px[a + 1] * wa + px[bb + 1] * wb + px[c + 1] * wc + px[d + 1] * wd) * k;
        b = (px[a + 2] * wa + px[bb + 2] * wb + px[c + 2] * wc + px[d + 2] * wd) * k;
        al = (px[a + 3] * wa + px[bb + 3] * wb + px[c + 3] * wc + px[d + 3] * wd) * k;
    }
}
