using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Avalonia.Threading;

namespace MiniNinjas.Studio.Ava;

/// <summary>One mesh placed in the scene.</summary>
public sealed class Placed
{
    public string Key = "";                 // which uploaded mesh it draws (SceneView.HasMesh)
    public string Label = "";
    public Vector3 Pos;                     // where its PIVOT stands
    public float RotY;                      // degrees about Y
    public float Scale = 1f;
    public bool Ghost;                      // drawn see-through, never picked (the placing preview)
    public bool Fixed;                      // drawn, never picked (the terrain)
    public bool Raw;                        // already in world space: drawn exactly as its vertices say

    /// <summary>
    /// The asset's shipped facing (a Python-studio entity's <c>basis</c>), applied BEFORE the turn.
    /// ⚠ entity meshes are stored in the game's raw orientation: without it most props lie on their side.
    /// </summary>
    public Matrix4x4? AssetBasis;

    /// <summary>
    /// ORIGIN MODE (an imported .mnstudio prop): its stored matrix, and <see cref="Pos"/> is the
    /// ORIGIN the mesh is drawn from -- world = M·v + origin, as the Python editor draws it.
    /// </summary>
    public Matrix4x4? Basis;

    /// <summary>A row-major 3x3 for column vectors (the Python / engine layout) as a System.Numerics matrix.</summary>
    public static Matrix4x4 FromColumnMajor(float[] m) =>
        new(m[0], m[3], m[6], 0, m[1], m[4], m[7], 0, m[2], m[5], m[8], 0, 0, 0, 0, 1);

    public static float[] ToColumnMajor(Matrix4x4 b) => [b.M11, b.M21, b.M31, b.M12, b.M22, b.M32, b.M13, b.M23, b.M33];

    /// <summary>
    /// Pivot mode: orient by the asset's facing, stand the oriented mesh's footprint centre (at its
    /// lowest point) on <see cref="Pos"/>, scaled and turned about it. Origin mode: M·v + origin.
    /// </summary>
    public Matrix4x4 Model(SceneView.MeshInfo m)
    {
        if (Raw) return Matrix4x4.Identity;
        if (Basis is { } b) return Matrix4x4.CreateScale(Scale) * b * Matrix4x4.CreateTranslation(Pos);
        var ab = AssetBasis ?? Matrix4x4.Identity;
        var (mn, mx) = OrientedBox(m, ab);
        var piv = new Vector3((mn.X + mx.X) / 2, mn.Y, (mn.Z + mx.Z) / 2);
        return ab * Matrix4x4.CreateTranslation(-piv) * Matrix4x4.CreateScale(Scale)
               * Matrix4x4.CreateRotationY(RotY * MathF.PI / 180f) * Matrix4x4.CreateTranslation(Pos);
    }

    static (Vector3, Vector3) OrientedBox(SceneView.MeshInfo m, Matrix4x4 b)
    {
        var mn = new Vector3(float.MaxValue); var mx = new Vector3(float.MinValue);
        for (int i = 0; i < 8; i++)
        {
            var c = new Vector3((i & 1) == 0 ? m.Min.X : m.Max.X, (i & 2) == 0 ? m.Min.Y : m.Max.Y, (i & 4) == 0 ? m.Min.Z : m.Max.Z);
            var w = Vector3.Transform(c, b);
            mn = Vector3.Min(mn, w); mx = Vector3.Max(mx, w);
        }
        return (mn, mx);
    }

    /// <summary>Where this piece really is: its mesh box through its whole transform.</summary>
    public (Vector3 Min, Vector3 Max) WorldBox(SceneView.MeshInfo m) => OrientedBox(m, Model(m));
}

/// <summary>
/// The 3D viewport for both modes: one mesh with an orbit camera (Model Studio), or a scene of
/// placed meshes with a fly camera (Level Editor).
/// </summary>
/// <remarks>
/// ⚠ OpenGL THROUGH AVALONIA (OpenGlControlBase), not a browser. On Windows the context is ANGLE
/// (GL ES over D3D11) unless the driver offers desktop GL, so the shaders pick their version line at
/// run time. ⚠ GlInterface has no Uniform3f/4f -- colours are chosen in the shader by a mode float.
/// <para>
/// ⚠ THREADS: meshes and the instance list are changed on the UI thread; the GL context lives in the
/// render pass. Uploads are queued and done in <see cref="OnOpenGlRender"/>; the instance list is
/// copied under a lock. A new context (the control leaving and re-entering the window) re-uploads
/// every mesh it knew.
/// </para>
/// <para>
/// ⚠ NOTHING THROWS OUT OF THE RENDER PASS -- an exception there ends the process (the studio's
/// first crashes: a NaN camera from a mesh with broken vertices).
/// </para>
/// </remarks>
public sealed unsafe class SceneView : OpenGlControlBase, Avalonia.Rendering.ICustomHitTest
{
    const int GL_ARRAY_BUFFER = 0x8892, GL_ELEMENT_ARRAY_BUFFER = 0x8893, GL_STATIC_DRAW = 0x88E4;
    const int GL_FLOAT = 0x1406, GL_UNSIGNED_INT = 0x1405, GL_UNSIGNED_BYTE = 0x1401, GL_TRIANGLES = 0x0004, GL_LINES = 0x0001;
    const int GL_DEPTH_TEST = 0x0B71, GL_LEQUAL = 0x0203, GL_BLEND = 0x0BE2, GL_SRC_ALPHA = 0x0302, GL_ONE_MINUS_SRC_ALPHA = 0x0303;
    const int GL_COLOR_BUFFER_BIT = 0x4000, GL_DEPTH_BUFFER_BIT = 0x0100;
    const int GL_VERTEX_SHADER = 0x8B31, GL_FRAGMENT_SHADER = 0x8B30;
    const int GL_TEXTURE_2D = 0x0DE1, GL_TEXTURE0 = 0x84C0, GL_RGBA = 0x1908, GL_LINEAR = 0x2601, GL_REPEAT = 0x2901;
    const int GL_TEXTURE_MIN_FILTER = 0x2801, GL_TEXTURE_MAG_FILTER = 0x2800, GL_TEXTURE_WRAP_S = 0x2802, GL_TEXTURE_WRAP_T = 0x2803;
    const int STRIDE = 48;                                     // pos 3, normal 3, uv 2, colour 4 -- floats

    public enum CameraMode { Orbit, Fly }

    /// <summary>What the CPU keeps of an uploaded mesh: bounds (for framing and picking) and its pivot.</summary>
    public sealed class MeshInfo
    {
        public Vector3 Min, Max, Pivot;
        /// <summary>The mean of its sane vertices (where the detail is: a sword's handle end).</summary>
        public Vector3 Centroid;
        public int Tris;
        public List<string> Groups = [];
    }

    /// <summary>
    /// One drawable part: triangles, optional UVs (2 per vertex), optional RGBA texture (decoded by the
    /// caller), a cut-out flag (holes where alpha is low), and the GROUP a target picks it by.
    /// </summary>
    /// <param name="Col">Per-vertex RGBA (0..1), multiplied into the texture -- the game's vertex colour (terrain tint, paint weight).</param>
    /// <param name="Blend">Drawn see-through after everything solid (paint layers, water).</param>
    /// <param name="Unlit">Flat colour, no shading (markers, the brush ring).</param>
    /// <param name="OnTop">Drawn last with the depth test off -- never buried in the ground.</param>
    public sealed record Part(string Group, float[] Pos, int[] Idx, float[]? Uv, byte[]? Rgba, int W, int H, bool Cut,
                              float[]? Col = null, bool Blend = false, bool Unlit = false, bool OnTop = false);

    sealed class GpuPart { public int Vao, Vbo, Ibo, Count, Tex, PartIndex; public int[] Safe = []; public bool Cut, Blend, Unlit, OnTop; public string Group = ""; }

    readonly object _gate = new();
    readonly Dictionary<string, List<Part>> _data = [];          // every mesh, for re-upload
    readonly HashSet<string> _dirty = [];
    readonly HashSet<string> _posDirty = [];          // only the vertex POSITIONS changed (an animation frame)

    /// <summary>
    /// New vertex positions for a mesh's parts (one array per part, null = unchanged): only the vertex
    /// buffers go up again -- the textures and index buffers stay -- so a skinned character can be
    /// re-posed every frame without re-uploading its textures.
    /// </summary>
    public void UpdatePositions(string key, IReadOnlyList<float[]?> pos)
    {
        lock (_gate)
        {
            if (!_data.TryGetValue(key, out var parts)) return;
            var np = new List<Part>(parts.Count);
            for (int i = 0; i < parts.Count; i++) np.Add(i < pos.Count && pos[i] is { } p && p.Length == parts[i].Pos.Length ? parts[i] with { Pos = p } : parts[i]);
            _data[key] = np;
            if (!_dirty.Contains(key)) _posDirty.Add(key);
        }
        RequestNextFrameRendering();
    }
    readonly Dictionary<string, List<GpuPart>> _gpu = [];
    readonly Dictionary<string, MeshInfo> _info = [];
    List<Placed> _items = [];
    Placed? _selected;

    int _prog, _uMvp, _uMode, _uTexOn, _uCut, _uFade, _gridVao, _gridVbo, _gridCount;
    // ⚠ GlInterface does not wrap glBlendFunc: fetched from the context itself
    delegate* unmanaged<int, int, void> _blendFunc;
    delegate* unmanaged<float, float, void> _polyOffset;
    const int GL_POLYGON_OFFSET_FILL = 0x8037;
    string? _glError;

    /// <summary>
    /// A TARGET: parts of this group are drawn as usual, every other part faded (Model Studio's
    /// target mode). Null = everything as usual.
    /// </summary>
    public string? FocusGroup;

    /// <summary>
    /// The height of the ground the editor works on: clicks, placing and orbiting meet it, and the
    /// grid is drawn on it. ⚠ An imported level stands where it stood in the game (C01's farm is at
    /// y ≈ 2100): with the ground fixed at 0, every click hit a plane 2100 below the level.
    /// </summary>
    public float GroundY;

    /// <summary>
    /// Where the grid is centred (X/Z, snapped to its 1 m lines). ⚠ An imported level stands ~100 m
    /// from the world centre, and a grid fixed at 0 floated off on its own away from the terrain.
    /// </summary>
    public Vector2 GridCenter;

    public CameraMode Mode = CameraMode.Orbit;

    /// <summary>
    /// HANDEDNESS (the Python editor's LVL_FLIP_Z fix). Glacier's world is LEFT-handed -- every
    /// shipped prop matrix has determinant -1 -- and this pipeline is right-handed, so drawing the
    /// world as it is shows it MIRRORED: a layout built here came out flipped left/right in game
    /// (the author 2026-11-30: "assets are flipped from left and right when u load in a level. we allready
    /// fixed this in the python version"). With this on, the camera lives in EDITOR SPACE -- the
    /// world with Z negated -- and the flip is applied inside the view, so every picture matches the
    /// game. Rays still come back in WORLD space (they go through the inverse), so picking, placing
    /// and sculpting need nothing; only what crosses into camera space is converted (<see cref="Ed"/>).
    /// </summary>
    public bool MirrorZ;

    // ── the gizmo (the Python editor's: three axis arrows on the selection, or a ring for turning) ──

    /// <summary>Where the gizmo stands (the selection's centre), how long its arrows are, which axis is lit, and arrows or a ring.</summary>
    public Vector3? GizmoAt;
    public float GizmoLen = 100f;
    public int GizmoHot = -1;
    public bool GizmoRing;
    /// <summary>With the rings: the two TILT rings too (X red, Z blue), not only the turn ring (Y green).</summary>
    public bool GizmoTilt;

    /// <summary>Show the gizmo at a point (null hides it).</summary>
    public void SetGizmo(Vector3? at, float len, bool ring, bool tilt = false)
    {
        if (at is not null) EnsureGizmoMeshes();
        GizmoAt = at; GizmoLen = Math.Max(1f, len); GizmoRing = ring; GizmoTilt = tilt;
        RequestNextFrameRendering();
    }

    // The rings answer 3 (about Y: the turn), 4 (about X) and 5 (about Z); the arrows 0..2.
    public const int RingY = 3, RingX = 4, RingZ = 5;

    /// <summary>The world axis a ring turns about.</summary>
    public static Vector3 RingAxis(int ring) => ring switch { RingX => Vector3.UnitX, RingZ => Vector3.UnitZ, _ => Vector3.UnitY };

    /// <summary>The unit ring (drawn about Y) laid into a ring's plane: about X it stands in YZ, about Z in XY.</summary>
    static Matrix4x4 RingTurn(int ring) => ring switch
    {
        RingX => Matrix4x4.CreateRotationZ(MathF.PI / 2),
        RingZ => Matrix4x4.CreateRotationX(MathF.PI / 2),
        _ => Matrix4x4.Identity,
    };

    /// <summary>The rings on show: the turn ring always, the tilt rings when <see cref="GizmoTilt"/>.</summary>
    public int[] Rings => GizmoTilt ? [RingY, RingX, RingZ] : [RingY];

    /// <summary>A point of a ring (angle a in its own plane), from the gizmo's centre.</summary>
    public Vector3 RingOffset(int ring, float a) => Vector3.Transform(new Vector3(MathF.Cos(a), 0, MathF.Sin(a)), RingTurn(ring)) * GizmoLen;

    const string ArrowKey = "__gizmo_arrow", RingKey = "__gizmo_ring";

    /// <summary>A unit arrow along +X (a square shaft and a pyramid head) and a unit ring about Y, uploaded once.</summary>
    void EnsureGizmoMeshes()
    {
        if (!HasMesh(ArrowKey))
        {
            var pos = new List<float>(); var idx = new List<int>();
            void Box(float x0, float x1, float h)
            {
                int o = pos.Count / 3;
                for (int i = 0; i < 8; i++) { pos.Add((i & 1) == 0 ? x0 : x1); pos.Add((i & 2) == 0 ? -h : h); pos.Add((i & 4) == 0 ? -h : h); }
                int[] f = [0, 1, 3, 0, 3, 2, 4, 6, 7, 4, 7, 5, 0, 4, 5, 0, 5, 1, 2, 3, 7, 2, 7, 6, 0, 2, 6, 0, 6, 4, 1, 5, 7, 1, 7, 3];
                foreach (var k in f) idx.Add(o + k);
            }
            Box(0.04f, 0.86f, 0.0065f);                                   // a thin shaft, like the Python editor's line
            int t = pos.Count / 3;                                         // the head: a pyramid from 0.8 to 1.0
            float hw = 0.03f;
            pos.AddRange([0.86f, -hw, -hw, 0.86f, hw, -hw, 0.86f, hw, hw, 0.86f, -hw, hw, 1.0f, 0, 0]);
            idx.AddRange([t, t + 1, t + 4, t + 1, t + 2, t + 4, t + 2, t + 3, t + 4, t + 3, t, t + 4, t, t + 2, t + 1, t, t + 3, t + 2]);
            AddMesh(ArrowKey, [.. pos], [.. idx]);
        }
        if (!HasMesh(RingKey))
        {
            var pos = new List<float>(); var idx = new List<int>();
            const int n = 64; const float r0 = 0.975f, r1 = 1.0f, hh = 0.008f;
            for (int i = 0; i < n; i++)
            {
                float a = i * MathF.PI * 2 / n, c = MathF.Cos(a), s = MathF.Sin(a);
                pos.AddRange([c * r0, -hh, s * r0, c * r1, -hh, s * r1, c * r0, hh, s * r0, c * r1, hh, s * r1]);
            }
            for (int i = 0; i < n; i++)
            {
                int a = i * 4, b = ((i + 1) % n) * 4;
                foreach (var (p0, p1) in new[] { (0, 1), (2, 3), (0, 2), (1, 3) })
                { idx.AddRange([a + p0, b + p0, a + p1, a + p1, b + p0, b + p1]); }
            }
            AddMesh(RingKey, [.. pos], [.. idx]);
        }
    }

    static readonly Matrix4x4[] AxisTurn = [Matrix4x4.Identity, Matrix4x4.CreateRotationZ(MathF.PI / 2), Matrix4x4.CreateRotationY(-MathF.PI / 2)];

    /// <summary>The end of an axis arrow in world space.</summary>
    public Vector3 GizmoEnd(int axis) => (GizmoAt ?? Vector3.Zero) + axis switch { 0 => Vector3.UnitX, 1 => Vector3.UnitY, _ => Vector3.UnitZ } * GizmoLen;

    /// <summary>Which axis arrow is under this point (nearest screen segment within 10 px), else -1; a ring answers its <see cref="RingY"/>/<see cref="RingX"/>/<see cref="RingZ"/>.</summary>
    public int GizmoAxisAt(Point p)
    {
        if (GizmoAt is not { } c || ToScreen(c) is not { } o) return -1;
        if (GizmoRing)
        {
            // the nearest ring OUTLINE on screen (its projected polygon), within 10 px -- where the rings
            // cross, the closer one wins
            int bestR = -1; double bestRD = 10;
            foreach (var ring in Rings)
            {
                const int n = 72;
                Point? prev = null;
                for (int i = 0; i <= n; i++)
                {
                    var q = ToScreen(c + RingOffset(ring, i * MathF.PI * 2 / n));
                    if (q is { } qq && prev is { } pp)
                    {
                        double d = SegDist(p, pp, qq);
                        if (d < bestRD) { bestRD = d; bestR = ring; }
                    }
                    prev = q;
                }
            }
            return bestR;
        }
        int best = -1; double bestD = 12;
        for (int ax = 0; ax < 3; ax++)
        {
            if (ToScreen(GizmoEnd(ax)) is not { } e) continue;
            double vx = e.X - o.X, vy = e.Y - o.Y, l2 = vx * vx + vy * vy;
            if (l2 < 1) continue;
            double t = Math.Clamp(((p.X - o.X) * vx + (p.Y - o.Y) * vy) / l2, 0, 1);
            double d = Math.Sqrt(Math.Pow(p.X - (o.X + vx * t), 2) + Math.Pow(p.Y - (o.Y + vy * t), 2));
            if (d < bestD) { bestD = d; best = ax; }
        }
        return best;
    }

    internal static double SegDist(Point p, Point a, Point b)
    {
        double vx = b.X - a.X, vy = b.Y - a.Y, l2 = vx * vx + vy * vy;
        double t = l2 < 1e-9 ? 0 : Math.Clamp(((p.X - a.X) * vx + (p.Y - a.Y) * vy) / l2, 0, 1);
        return Math.Sqrt(Math.Pow(p.X - (a.X + vx * t), 2) + Math.Pow(p.Y - (a.Y + vy * t), 2));
    }

    /// <summary>World units per screen pixel along an axis at the gizmo (to turn a drag into a move), and the axis' screen direction.</summary>
    public (double PerPixel, double Dx, double Dy)? GizmoAxisScreen(int axis)
    {
        if (GizmoAt is not { } c || ToScreen(c) is not { } o || ToScreen(GizmoEnd(axis)) is not { } e) return null;
        double vx = e.X - o.X, vy = e.Y - o.Y, l = Math.Sqrt(vx * vx + vy * vy);
        if (l < 1) return null;
        return (GizmoLen / l, vx / l, vy / l);
    }

    void DrawGizmo(GlInterface gl)
    {
        if (GizmoAt is not { } c || _prog == 0) return;
        if (!_gpu.ContainsKey(ArrowKey) || !_gpu.ContainsKey(RingKey)) return;
        gl.Disable(GL_DEPTH_TEST);                                         // never buried in what it moves
        gl.Uniform1f(_uTexOn, 0f); gl.Uniform1f(_uFade, 0f); gl.Uniform1f(_uCut, 0f);
        void Draw(string key, Matrix4x4 model, float mode)
        {
            var mvp = model * _viewProj;
            gl.UniformMatrix4fv(_uMvp, 1, false, &mvp);
            gl.Uniform1f(_uMode, mode);
            foreach (var g in _gpu[key]) { gl.BindVertexArray(g.Vao); gl.DrawElements(GL_TRIANGLES, g.Count, GL_UNSIGNED_INT, IntPtr.Zero); }
        }
        // the rings in the arrows' colours: X red, Y green, Z blue (lit when the cursor is on one)
        if (GizmoRing)
            foreach (var ring in Rings)
                Draw(RingKey, Matrix4x4.CreateScale(GizmoLen) * RingTurn(ring) * Matrix4x4.CreateTranslation(c),
                     GizmoHot == ring ? 8f : ring switch { RingX => 5f, RingZ => 7f, _ => 6f });
        else
            for (int ax = 0; ax < 3; ax++)
                Draw(ArrowKey, Matrix4x4.CreateScale(GizmoLen) * AxisTurn[ax] * Matrix4x4.CreateTranslation(c), GizmoHot == ax ? 8f : 5f + ax);
        gl.Enable(GL_DEPTH_TEST);
    }

    // ── a skeleton over the model (SkeletonView fills it) ──

    /// <summary>The mesh the bones are.</summary>
    public const string BonesKey = "__bones";
    /// <summary>Draw the bones: after everything else and in front of it, sorted only among themselves.</summary>
    public bool ShowBones;
    /// <summary>The models faint, as everything outside a target is.</summary>
    public bool SeeThrough;

    void DrawBones(GlInterface gl)
    {
        if (!ShowBones || !_gpu.TryGetValue(BonesKey, out var parts)) return;
        gl.Clear(GL_DEPTH_BUFFER_BIT);
        var mvp = _viewProj;
        gl.UniformMatrix4fv(_uMvp, 1, false, &mvp);
        gl.Uniform1f(_uMode, 0f); gl.Uniform1f(_uTexOn, 0f); gl.Uniform1f(_uFade, 0f); gl.Uniform1f(_uCut, 0f);
        foreach (var g in parts) { gl.BindVertexArray(g.Vao); gl.DrawElements(GL_TRIANGLES, g.Count, GL_UNSIGNED_INT, IntPtr.Zero); }
    }

    /// <summary>World ↔ editor space (the same mirror both ways).</summary>
    Vector3 Ed(Vector3 v) => MirrorZ ? new Vector3(v.X, v.Y, -v.Z) : v;
    // orbit
    Vector3 _target; float _dist = 500, _yaw = 0.7f, _pitch = 0.45f, _radius = 100;
    // fly
    Vector3 _eye = new(0, 450, 900); float _flyYaw = MathF.PI, _flyPitch = -0.35f;
    readonly HashSet<Key> _keys = [];

    Point _last; bool _drag, _pan, _look;
    // fly mode: left-drag on empty space ORBITS around the point grabbed (the author 2026-11-30: "let me
    // rotate around the view with my mouse")
    bool _orbiting; Vector3 _orbitPivot;
    Matrix4x4 _viewProj = Matrix4x4.Identity;

    /// <summary>A GL problem worth showing in the status bar (shader errors, a failed frame).</summary>
    public string? GlError => _glError;

    /// <summary>Level Editor: the left button went down on the scene (position in the control).</summary>
    public event Action<Point, KeyModifiers>? ScenePressed;
    public event Action<Point>? SceneDragged;
    public event Action<Point>? SceneReleased;
    public event Action<Point>? SceneHover;
    /// <summary>Orbit camera: a left click that did not turn the view.</summary>
    public event Action<Point>? OrbitClicked;
    /// <summary>A frame was drawn (the camera may have moved): what lies over the view follows.</summary>
    public event Action? Drawn;
    Point _downAt;

    public SceneView()
    {
        Focusable = true;
        ClipToBounds = true;
    }

    /// <summary>
    /// ⚠ THE WHOLE RECTANGLE TAKES THE MOUSE. Avalonia hit-tests what a control DRAWS, and an OpenGL
    /// surface draws nothing it knows about -- so no click, drag or wheel ever reached this control:
    /// "still can't move the viewer with my mouse" (the author 2026-11-30). Proven with real input: a drag
    /// left every pixel unchanged before this.
    /// </summary>
    public bool HitTest(Point p) => p.X >= 0 && p.Y >= 0 && p.X <= Bounds.Width && p.Y <= Bounds.Height;

    // ── meshes and instances (UI thread) ─────────────────────────────────────────────────────

    public bool HasMesh(string key) { lock (_gate) return _data.ContainsKey(key); }
    public MeshInfo? Info(string key) { lock (_gate) return _info.GetValueOrDefault(key); }

    readonly HashSet<string> _gone = [];
    /// <summary>Let go of a mesh that is not on show (its memory, and the graphics card's on the next frame).</summary>
    public void Forget(string key)
    {
        lock (_gate) { if (!_data.Remove(key)) return; _info.Remove(key); _dirty.Remove(key); _posDirty.Remove(key); _gone.Add(key); }
    }

    static bool Sane(float v) => float.IsFinite(v) && MathF.Abs(v) < 1e6f;

    /// <summary>Give the view an untextured mesh by key; it is uploaded on the next frame.</summary>
    public MeshInfo AddMesh(string key, float[] pos, int[] idx) => AddParts(key, [new Part("", pos, idx, null, null, 0, 0, false)]);

    /// <summary>Give the view a mesh made of parts (textured or not) by key.</summary>
    public MeshInfo AddParts(string key, List<Part> parts)
    {
        var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
        var sum = Vector3.Zero;
        int good = 0, tris = 0;
        foreach (var part in parts)
        {
            tris += part.Idx.Length / 3;
            var pos = part.Pos;
            for (int i = 0; i + 2 < pos.Length; i += 3)
            {
                if (!Sane(pos[i]) || !Sane(pos[i + 1]) || !Sane(pos[i + 2])) continue;     // ⚠ broken vertices
                var v = new Vector3(pos[i], pos[i + 1], pos[i + 2]);
                min = Vector3.Min(min, v); max = Vector3.Max(max, v);
                sum += v;
                good++;
            }
        }
        if (good == 0) { min = new Vector3(-50); max = new Vector3(50); }
        // the pivot: the middle of its footprint, on its lowest point -- so a placed prop stands ON the ground
        var info = new MeshInfo
        {
            Min = min, Max = max, Pivot = new Vector3((min.X + max.X) / 2, min.Y, (min.Z + max.Z) / 2), Tris = tris,
            Centroid = good > 0 ? sum / good : (min + max) / 2,
            Groups = [.. parts.Select(p => p.Group).Where(g => g.Length > 0).Distinct()],
        };
        lock (_gate) { _data[key] = parts; _dirty.Add(key); _info[key] = info; }
        RequestNextFrameRendering();
        return info;
    }

    /// <summary>
    /// Swap the texture of every part of a GROUP (a texture slot) in the meshes whose key starts with
    /// <paramref name="keyPrefix"/> -- a reskin shows on every target that shares the slot.
    /// </summary>
    public void SetGroupTexture(string keyPrefix, string group, byte[]? rgba, int w, int h)
    {
        lock (_gate)
            foreach (var k in _data.Keys.Where(k => k.StartsWith(keyPrefix, StringComparison.Ordinal)).ToList())
            {
                var parts = _data[k];
                if (!parts.Any(p => p.Group == group)) continue;
                _data[k] = [.. parts.Select(p => p.Group == group ? p with { Rgba = rgba, W = w, H = h } : p)];
                _dirty.Add(k);
            }
        RequestNextFrameRendering();
    }

    /// <summary>Replace what is drawn (the list is copied: later edits need <see cref="Refresh"/>).</summary>
    public void SetItems(IEnumerable<Placed> items, Placed? selected, IEnumerable<Placed>? alsoSelected = null)
    {
        lock (_gate) { _items = [.. items]; _selected = selected; _alsoSelected = alsoSelected is null ? [] : [.. alsoSelected]; }
        RequestNextFrameRendering();
    }

    HashSet<Placed> _alsoSelected = [];

    /// <summary>
    /// The ground's real height at (x, z), or null off it -- the terrain's surface. With it set, a
    /// click meets the sculpted ground instead of a flat plane, so pieces stand on hills.
    /// </summary>
    public Func<float, float, float?>? HeightAt;

    public void Refresh() => RequestNextFrameRendering();

    /// <summary>Model Studio: show one mesh alone, framed.</summary>
    public void ShowSingle(string key)
    {
        var info = Info(key);
        SetItems(info is null ? [] : [new Placed { Key = key, Pos = info.Pivot }], null);
        if (info is not null) FrameBounds(info.Min, info.Max);
    }

    /// <summary>Test hook: turn the orbit camera (radians).</summary>
    public void SetOrbit(float yaw, float pitch) { _yaw = yaw; _pitch = pitch; Refresh(); }

    /// <summary>The angle a model is framed from. Characters look the other way than props do: <see cref="Face"/> sees their front.</summary>
    /// <remarks>(Angles of the mirrored space, <see cref="MirrorZ"/>: seen from there, a character's front is on the near side.)</remarks>
    float _homeYaw = 0.7f, _homePitch = 0.45f;
    public void Face(bool character) { _homeYaw = character ? 0.55f : MathF.PI - 0.7f; _homePitch = character ? 0.22f : 0.45f; }

    public void FrameBounds(Vector3 min, Vector3 max)
    {
        _target = Ed((min + max) * 0.5f);
        _radius = Math.Clamp((max - min).Length() * 0.5f, 1f, 200000f);
        _dist = _radius * 2.6f; _yaw = _homeYaw; _pitch = _homePitch;
        if (Mode == CameraMode.Fly)
        {
            _flyYaw = MathF.PI * 0.75f; _flyPitch = -0.4f;
            _eye = _target - Forward() * (_radius * 2.4f);
        }
        RequestNextFrameRendering();
    }

    // ── camera maths ────────────────────────────────────────────────────────────────────────

    Vector3 Forward() => Mode == CameraMode.Fly
        ? new Vector3(MathF.Cos(_flyPitch) * MathF.Sin(_flyYaw), MathF.Sin(_flyPitch), MathF.Cos(_flyPitch) * MathF.Cos(_flyYaw))
        : -new Vector3(MathF.Cos(_pitch) * MathF.Sin(_yaw), MathF.Sin(_pitch), MathF.Cos(_pitch) * MathF.Cos(_yaw));

    Vector3 Eye() => Mode == CameraMode.Fly ? _eye
        : _target + _dist * new Vector3(MathF.Cos(_pitch) * MathF.Sin(_yaw), MathF.Sin(_pitch), MathF.Cos(_pitch) * MathF.Cos(_yaw));

    void SaneCamera()
    {
        static bool V(Vector3 v) => Sane(v.X) && Sane(v.Y) && Sane(v.Z);
        if (!V(_target)) _target = Vector3.Zero;
        if (!V(_eye)) _eye = new Vector3(0, 450, 900);
        if (!Sane(_radius) || _radius < 1f) _radius = 100f;
        if (!Sane(_dist) || _dist < 1f) _dist = _radius * 2.6f;
        if (!float.IsFinite(_yaw)) _yaw = 0.7f;
        if (!float.IsFinite(_pitch)) _pitch = 0.45f;
        if (!float.IsFinite(_flyYaw)) _flyYaw = MathF.PI;
        if (!float.IsFinite(_flyPitch)) _flyPitch = -0.35f;
    }

    (Matrix4x4 View, Matrix4x4 Proj) Camera(int w, int h)
    {
        SaneCamera();
        var eye = Eye();
        var view = Matrix4x4.CreateLookAt(eye, eye + Forward(), Vector3.UnitY);
        if (MirrorZ) view = Matrix4x4.CreateScale(1f, 1f, -1f) * view;       // world -> editor space, inside the pipeline
        float near = Mode == CameraMode.Fly ? 5f : MathF.Max(0.5f, _dist * 0.01f);
        float far = Mode == CameraMode.Fly ? 200000f : _dist + _radius * 20f + 5000f;
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 4f, Math.Max(1, w) / (float)Math.Max(1, h), near, far);
        return (view, proj);
    }

    /// <summary>Where a world point shows in the control (the inverse of <see cref="Ray"/>), or null behind the eye.</summary>
    public Point? ToScreen(Vector3 w)
    {
        double sc = VisualRoot?.RenderScaling ?? 1;
        int pw = Math.Max(1, (int)(Bounds.Width * sc)), ph = Math.Max(1, (int)(Bounds.Height * sc));
        var (view, proj) = Camera(pw, ph);
        var c = Vector4.Transform(new Vector4(w, 1), view * proj);
        if (c.W <= 0) return null;
        return new Point((c.X / c.W + 1) / 2 * Bounds.Width, (1 - c.Y / c.W) / 2 * Bounds.Height);
    }

    /// <summary>A ray from the eye through a point of the control.</summary>
    public (Vector3 Origin, Vector3 Dir) Ray(Point p)
    {
        double sc = VisualRoot?.RenderScaling ?? 1;
        int w = Math.Max(1, (int)(Bounds.Width * sc)), h = Math.Max(1, (int)(Bounds.Height * sc));
        var (view, proj) = Camera(w, h);
        float x = (float)(p.X / Math.Max(1, Bounds.Width) * 2 - 1), y = (float)(1 - p.Y / Math.Max(1, Bounds.Height) * 2);
        // ⚠ BUILT IN CAMERA SPACE and turned as a DIRECTION: inverting view×projection in floats
        // (near 5, far 200 000), or subtracting two points ~100 000 out, left the ray a fraction of
        // a degree off -- hundreds of units at a distance (the rotate rings turned 63° for a 60° drag)
        var cam = new Vector3(x / proj.M11, y / proj.M22, -1f);         // the pixel's direction, 1 unit ahead of the eye
        Matrix4x4.Invert(view, out var inv);                             // rigid (and the Z mirror): well conditioned
        float near = proj.M43 / proj.M33;                                // the near plane's distance (n·f/(n-f) ÷ f/(n-f))
        var dir = Vector3.Normalize(Vector3.TransformNormal(cam, inv));
        return (Vector3.Transform(Vector3.Zero, inv) + Vector3.TransformNormal(cam * near, inv), dir);
    }

    /// <summary>Where the ray through this point meets the ground (y = 0), if it does.</summary>
    public Vector3? Ground(Point p)
    {
        var (o, d) = Ray(p);
        if (HeightAt is { } h && Surface(o, d, h) is { } hit) return hit;
        if (MathF.Abs(d.Y) < 1e-5f) return null;
        float t = (GroundY - o.Y) / d.Y;
        if (t <= 0 || t > 1e6f) return null;
        return o + d * t;
    }

    /// <summary>The first place along the ray where it goes below the ground's surface (marched, then halved).</summary>
    static Vector3? Surface(Vector3 o, Vector3 d, Func<float, float, float?> h)
    {
        float step = 40f, prevT = 0;
        bool Below(float t) { var q = o + d * t; return h(q.X, q.Z) is { } y && q.Y <= y; }
        if (Below(0)) return null;
        for (float t = step; t < 120000f; t += step)
        {
            if (Below(t))
            {
                float a = prevT, b = t;
                for (int i = 0; i < 20; i++) { float m = (a + b) / 2; if (Below(m)) b = m; else a = m; }
                return o + d * b;
            }
            prevT = t;
            step = MathF.Min(400f, step * 1.04f);
        }
        return null;
    }

    /// <summary>
    /// The nearest placed mesh whose TRIANGLES are under this point, or null. (the author 2026-12-04: "make
    /// it so an asset only gets selected when directly clicked on" -- the bounding box alone picked a
    /// big tree from anywhere inside its box, empty air between the branches and the ground under it.)
    /// The box is only the quick test that skips the triangles of meshes the ray misses entirely.
    /// </summary>
    public Placed? Pick(Point p)
    {
        var (o, d) = Ray(p);
        Placed? best = null; float bestT = float.MaxValue;
        List<Placed> items; lock (_gate) items = [.. _items];
        foreach (var it in items)
        {
            if (it.Ghost || it.Fixed || Info(it.Key) is not { } m) continue;
            if (!Matrix4x4.Invert(it.Model(m), out var inv)) continue;
            var lo = Vector3.Transform(o, inv);
            var ld = Vector3.TransformNormal(d, inv);
            if (!RayBox(lo, ld, m.Min, m.Max, out float tb) || tb >= bestT) continue;
            List<Part>? parts; lock (_gate) _data.TryGetValue(it.Key, out parts);
            if (parts is null) continue;
            // the hit in the mesh's own space, measured back in the world (the model may scale)
            if (RayMesh(lo, ld, parts) is not { } tl) continue;
            var hitW = Vector3.Transform(lo + ld * tl, it.Model(m));
            float t = Vector3.Dot(hitW - o, d) / d.LengthSquared();
            if (t >= 0 && t < bestT) { bestT = t; best = it; }
        }
        return best;
    }

    /// <summary>The nearest triangle of these parts along a ray (Möller–Trumbore, both faces), as the ray's t.</summary>
    static float? RayMesh(Vector3 o, Vector3 d, List<Part> parts)
    {
        float best = float.MaxValue;
        foreach (var part in parts)
        {
            var pos = part.Pos; var idx = part.Idx;
            int nv = pos.Length / 3;
            for (int i = 0; i + 2 < idx.Length; i += 3)
            {
                int a = idx[i], b = idx[i + 1], c = idx[i + 2];
                if ((uint)a >= nv || (uint)b >= nv || (uint)c >= nv) continue;
                var v0 = new Vector3(pos[a * 3], pos[a * 3 + 1], pos[a * 3 + 2]);
                var e1 = new Vector3(pos[b * 3], pos[b * 3 + 1], pos[b * 3 + 2]) - v0;
                var e2 = new Vector3(pos[c * 3], pos[c * 3 + 1], pos[c * 3 + 2]) - v0;
                var pv = Vector3.Cross(d, e2);
                float det = Vector3.Dot(e1, pv);
                if (MathF.Abs(det) < 1e-12f) continue;
                float inv = 1f / det;
                var tv = o - v0;
                float u = Vector3.Dot(tv, pv) * inv;
                if (u < 0 || u > 1) continue;
                var qv = Vector3.Cross(tv, e1);
                float v = Vector3.Dot(d, qv) * inv;
                if (v < 0 || u + v > 1) continue;
                float t = Vector3.Dot(e2, qv) * inv;
                if (t > 0 && t < best) best = t;
            }
        }
        return best < float.MaxValue ? best : null;
    }

    static bool RayBox(Vector3 o, Vector3 d, Vector3 min, Vector3 max, out float t)
    {
        float t0 = 0, t1 = float.MaxValue;
        for (int i = 0; i < 3; i++)
        {
            float oi = i == 0 ? o.X : i == 1 ? o.Y : o.Z, di = i == 0 ? d.X : i == 1 ? d.Y : d.Z;
            float lo = i == 0 ? min.X : i == 1 ? min.Y : min.Z, hi = i == 0 ? max.X : i == 1 ? max.Y : max.Z;
            if (MathF.Abs(di) < 1e-9f) { if (oi < lo || oi > hi) { t = 0; return false; } continue; }
            float a = (lo - oi) / di, b = (hi - oi) / di;
            if (a > b) (a, b) = (b, a);
            t0 = MathF.Max(t0, a); t1 = MathF.Min(t1, b);
            if (t0 > t1) { t = 0; return false; }
        }
        t = t0;
        return true;
    }

    // ── GL ───────────────────────────────────────────────────────────────────────────────────

    string Shader(string body)
    {
        bool es = GlVersion.Type == GlProfileType.OpenGLES;
        return (es ? "#version 100\nprecision mediump float;\n" : "#version 120\n") + body;
    }

    const string VS = """
        attribute vec3 aPos;
        attribute vec3 aNrm;
        attribute vec2 aUv;
        attribute vec4 aCol;
        uniform mat4 uMvp;
        varying vec3 vN;
        varying vec2 vUv;
        varying vec4 vCol;
        void main() { vN = aNrm; vUv = aUv; vCol = aCol; gl_Position = uMvp * vec4(aPos, 1.0); }
        """;

    // uMode: 0 mesh, 1 grid line, 3 selected mesh, 4 ghost (placing preview), 5/6/7 gizmo X/Y/Z, 8 gizmo axis
    // under the cursor, 9 the turn ring. uTexOn: sample uTex
    // (unit 0). uCut: a cut-out material -- low alpha is a hole. uFade: drawn faint (not the target).
    const string FS = """
        varying vec3 vN;
        varying vec2 vUv;
        varying vec4 vCol;
        uniform float uMode;
        uniform float uTexOn;
        uniform float uCut;
        uniform float uFade;
        uniform sampler2D uTex;
        void main() {
          if (uMode > 0.5 && uMode < 1.5) { gl_FragColor = vec4(0.22, 0.19, 0.15, 1.0); return; }
          if (uMode > 9.5) { gl_FragColor = vCol; return; }                // 10: flat vertex colour
          if (uMode > 4.5) {
            vec3 g = vec3(1.0, 0.8, 0.3);                                  // 9: the turn ring
            if (uMode < 5.5) g = vec3(1.0, 0.35, 0.35);                   // 5: X
            else if (uMode < 6.5) g = vec3(0.45, 1.0, 0.45);              // 6: Y
            else if (uMode < 7.5) g = vec3(0.4, 0.6, 1.0);                // 7: Z
            else if (uMode < 8.5) g = vec3(1.0, 0.92, 0.25);              // 8: the axis under the cursor
            gl_FragColor = vec4(g, 1.0); return;
          }
          vec3 n = normalize(vN);
          float key = abs(dot(n, normalize(vec3(0.45, 0.8, 0.35))));
          float fill = abs(dot(n, normalize(vec3(-0.6, 0.2, -0.5)))) * 0.25;
          vec3 base = vec3(0.80, 0.74, 0.64);
          float a = 1.0;
          if (uTexOn > 0.5) {
            vec4 t = texture2D(uTex, vUv);
            if (uCut > 0.5 && t.a < 0.45) discard;
            base = t.rgb;
          }
          base *= vCol.rgb;
          a = vCol.a;
          vec3 c = base * (0.30 + 0.62 * key + fill);
          if (uMode > 2.5 && uMode < 3.5) c = mix(c, vec3(0.95, 0.40, 0.25), 0.45);
          if (uMode > 3.5 && uMode < 4.5) a = 0.45;
          if (uFade > 0.5) { c = mix(c, vec3(0.30, 0.27, 0.22), 0.6); a = 0.25; }
          gl_FragColor = vec4(c, a);
        }
        """;

    protected override void OnOpenGlInit(GlInterface gl)
    {
        try
        {
            int vs = gl.CreateShader(GL_VERTEX_SHADER);
            var e1 = gl.CompileShaderAndGetError(vs, Shader(VS));
            int fs = gl.CreateShader(GL_FRAGMENT_SHADER);
            var e2 = gl.CompileShaderAndGetError(fs, Shader(FS));
            if (e1 != null || e2 != null) { _glError = "shader: " + (e1 ?? e2); return; }
            _prog = gl.CreateProgram();
            gl.AttachShader(_prog, vs);
            gl.AttachShader(_prog, fs);
            gl.BindAttribLocationString(_prog, 0, "aPos");
            gl.BindAttribLocationString(_prog, 1, "aNrm");
            gl.BindAttribLocationString(_prog, 2, "aUv");
            gl.BindAttribLocationString(_prog, 3, "aCol");
            var e3 = gl.LinkProgramAndGetError(_prog);
            if (e3 != null) { _glError = "link: " + e3; return; }
            _uMvp = gl.GetUniformLocationString(_prog, "uMvp");
            _uMode = gl.GetUniformLocationString(_prog, "uMode");
            _uTexOn = gl.GetUniformLocationString(_prog, "uTexOn");
            _uCut = gl.GetUniformLocationString(_prog, "uCut");
            _uFade = gl.GetUniformLocationString(_prog, "uFade");
            BuildGrid(gl);
            var bf = gl.GetProcAddress("glBlendFunc");
            _blendFunc = bf != IntPtr.Zero ? (delegate* unmanaged<int, int, void>)bf : null;
            var po = gl.GetProcAddress("glPolygonOffset");
            _polyOffset = po != IntPtr.Zero ? (delegate* unmanaged<float, float, void>)po : null;
            // ⚠ a NEW context has no buffers: everything known goes up again
            lock (_gate) foreach (var k in _data.Keys) _dirty.Add(k);
        }
        catch (Exception e) { _glError = e.Message; }
    }

    protected override void OnOpenGlDeinit(GlInterface gl)
    {
        try
        {
            foreach (var list in _gpu.Values) foreach (var g in list) FreePart(gl, g);
            if (_gridVbo != 0) gl.DeleteBuffer(_gridVbo);
            if (_gridVao != 0) gl.DeleteVertexArray(_gridVao);
            if (_prog != 0) gl.DeleteProgram(_prog);
        }
        catch { }
        _gpu.Clear();
        _gridVbo = _gridVao = _prog = 0;
    }

    static void FreePart(GlInterface gl, GpuPart g)
    {
        gl.DeleteBuffer(g.Vbo); gl.DeleteBuffer(g.Ibo); gl.DeleteVertexArray(g.Vao);
        if (g.Tex != 0) gl.DeleteTexture(g.Tex);
    }

    void BuildGrid(GlInterface gl)
    {
        const int n = 40; const float step = 100f;
        var v = new List<float>();
        for (int i = -n; i <= n; i++)
        {
            float a = i * step, e = n * step;
            v.AddRange([a, 0, -e, 0, 1, 0, 0, 0, 1, 1, 1, 1, a, 0, e, 0, 1, 0, 0, 0, 1, 1, 1, 1]);
            v.AddRange([-e, 0, a, 0, 1, 0, 0, 0, 1, 1, 1, 1, e, 0, a, 0, 1, 0, 0, 0, 1, 1, 1, 1]);
        }
        var arr = v.ToArray();
        _gridCount = arr.Length / 12;
        _gridVao = gl.GenVertexArray();
        gl.BindVertexArray(_gridVao);
        _gridVbo = gl.GenBuffer();
        gl.BindBuffer(GL_ARRAY_BUFFER, _gridVbo);
        fixed (float* p = arr) gl.BufferData(GL_ARRAY_BUFFER, new IntPtr(arr.Length * 4), new IntPtr(p), GL_STATIC_DRAW);
        Attribs(gl);
        gl.BindVertexArray(0);
    }

    static void Attribs(GlInterface gl)
    {
        gl.VertexAttribPointer(0, 3, GL_FLOAT, 0, STRIDE, IntPtr.Zero);
        gl.EnableVertexAttribArray(0);
        gl.VertexAttribPointer(1, 3, GL_FLOAT, 0, STRIDE, new IntPtr(12));
        gl.EnableVertexAttribArray(1);
        gl.VertexAttribPointer(2, 2, GL_FLOAT, 0, STRIDE, new IntPtr(24));
        gl.EnableVertexAttribArray(2);
        gl.VertexAttribPointer(3, 4, GL_FLOAT, 0, STRIDE, new IntPtr(32));
        gl.EnableVertexAttribArray(3);
    }

    /// <summary>One mesh's parts up: positions + smooth normals + UVs interleaved, each part its own texture.</summary>
    /// <summary>Positions + smooth normals (over the given triangles) + UVs + colour, 12 floats a vertex.</summary>
    static float[] Interleave(Part part, int[] safe)
    {
        var pos = part.Pos; var uv = part.Uv;
        int nv = pos.Length / 3;
        bool Ok(int i) => Sane(pos[i * 3]) && Sane(pos[i * 3 + 1]) && Sane(pos[i * 3 + 2]);
        var nrm = new Vector3[nv];
        for (int t = 0; t + 2 < safe.Length; t += 3)
        {
            int a = safe[t], b = safe[t + 1], c = safe[t + 2];
            var pa = new Vector3(pos[a * 3], pos[a * 3 + 1], pos[a * 3 + 2]);
            var f = Vector3.Cross(new Vector3(pos[b * 3], pos[b * 3 + 1], pos[b * 3 + 2]) - pa, new Vector3(pos[c * 3], pos[c * 3 + 1], pos[c * 3 + 2]) - pa);
            if (!float.IsFinite(f.X) || !float.IsFinite(f.Y) || !float.IsFinite(f.Z)) continue;
            nrm[a] += f; nrm[b] += f; nrm[c] += f;
        }
        bool hasUv = uv is not null && uv.Length >= nv * 2;
        var inter = new float[nv * 12];
        var col = part.Col is { } cc && cc.Length >= nv * 4 ? cc : null;
        for (int i = 0; i < nv; i++)
        {
            var n = nrm[i].LengthSquared() > 1e-12f ? Vector3.Normalize(nrm[i]) : Vector3.UnitY;
            int o = i * 12;
            if (Ok(i)) { inter[o] = pos[i * 3]; inter[o + 1] = pos[i * 3 + 1]; inter[o + 2] = pos[i * 3 + 2]; }
            inter[o + 3] = n.X; inter[o + 4] = n.Y; inter[o + 5] = n.Z;
            if (hasUv) { float u = uv![i * 2], v = uv[i * 2 + 1]; inter[o + 6] = float.IsFinite(u) ? u : 0; inter[o + 7] = float.IsFinite(v) ? v : 0; }
            if (col is not null) { inter[o + 8] = col[i * 4]; inter[o + 9] = col[i * 4 + 1]; inter[o + 10] = col[i * 4 + 2]; inter[o + 11] = col[i * 4 + 3]; }
            else { inter[o + 8] = 1; inter[o + 9] = 1; inter[o + 10] = 1; inter[o + 11] = 1; }
        }
        return inter;
    }

    /// <summary>A mesh's vertex buffers again from new positions (UpdatePositions); textures and indices kept.</summary>
    void UploadPositions(GlInterface gl, string key, List<Part> parts)
    {
        if (!_gpu.TryGetValue(key, out var list)) { Upload(gl, key, parts); return; }
        foreach (var g in list)
        {
            if (g.PartIndex >= parts.Count) continue;
            var inter = Interleave(parts[g.PartIndex], g.Safe);
            gl.BindBuffer(GL_ARRAY_BUFFER, g.Vbo);
            fixed (float* p = inter) gl.BufferData(GL_ARRAY_BUFFER, new IntPtr(inter.Length * 4), new IntPtr(p), GL_STATIC_DRAW);
        }
        gl.BindBuffer(GL_ARRAY_BUFFER, 0);
    }

    void Upload(GlInterface gl, string key, List<Part> parts)
    {
        if (_gpu.Remove(key, out var old)) foreach (var g in old) FreePart(gl, g);
        var list = new List<GpuPart>();
        int partIndex = -1;
        foreach (var part in parts)
        {
            partIndex++;
            var pos = part.Pos; var idx = part.Idx; var uv = part.Uv;
            int nv = pos.Length / 3;
            bool Ok(int i) => Sane(pos[i * 3]) && Sane(pos[i * 3 + 1]) && Sane(pos[i * 3 + 2]);
            var nrm = new Vector3[nv];
            var safe = new List<int>(idx.Length);
            for (int t = 0; t + 2 < idx.Length; t += 3)
            {
                int a = idx[t], b = idx[t + 1], c = idx[t + 2];
                if ((uint)a >= nv || (uint)b >= nv || (uint)c >= nv || !Ok(a) || !Ok(b) || !Ok(c)) continue;
                var pa = new Vector3(pos[a * 3], pos[a * 3 + 1], pos[a * 3 + 2]);
                var pb = new Vector3(pos[b * 3], pos[b * 3 + 1], pos[b * 3 + 2]);
                var pc = new Vector3(pos[c * 3], pos[c * 3 + 1], pos[c * 3 + 2]);
                var f = Vector3.Cross(pb - pa, pc - pa);
                nrm[a] += f; nrm[b] += f; nrm[c] += f;
                safe.Add(a); safe.Add(b); safe.Add(c);
            }
            if (safe.Count == 0) continue;
            bool hasUv = uv is not null && uv.Length >= nv * 2;
            var inter = new float[nv * 12];
            var col = part.Col is { } cc && cc.Length >= nv * 4 ? cc : null;
            for (int i = 0; i < nv; i++)
            {
                var n = nrm[i].LengthSquared() > 1e-12f ? Vector3.Normalize(nrm[i]) : Vector3.UnitY;
                int o = i * 12;
                if (Ok(i)) { inter[o] = pos[i * 3]; inter[o + 1] = pos[i * 3 + 1]; inter[o + 2] = pos[i * 3 + 2]; }
                inter[o + 3] = n.X; inter[o + 4] = n.Y; inter[o + 5] = n.Z;
                if (hasUv) { float u = uv![i * 2], v = uv[i * 2 + 1]; inter[o + 6] = float.IsFinite(u) ? u : 0; inter[o + 7] = float.IsFinite(v) ? v : 0; }
                if (col is not null) { inter[o + 8] = col[i * 4]; inter[o + 9] = col[i * 4 + 1]; inter[o + 10] = col[i * 4 + 2]; inter[o + 11] = col[i * 4 + 3]; }
                else { inter[o + 8] = 1; inter[o + 9] = 1; inter[o + 10] = 1; inter[o + 11] = 1; }
            }
            var ind = safe.ToArray();
            var g = new GpuPart { Vao = gl.GenVertexArray(), Vbo = gl.GenBuffer(), Ibo = gl.GenBuffer(), Count = ind.Length, Cut = part.Cut, Group = part.Group, Blend = part.Blend, Unlit = part.Unlit, OnTop = part.OnTop, PartIndex = partIndex, Safe = ind };
            gl.BindVertexArray(g.Vao);
            gl.BindBuffer(GL_ARRAY_BUFFER, g.Vbo);
            fixed (float* p = inter) gl.BufferData(GL_ARRAY_BUFFER, new IntPtr(inter.Length * 4), new IntPtr(p), GL_STATIC_DRAW);
            Attribs(gl);
            gl.BindBuffer(GL_ELEMENT_ARRAY_BUFFER, g.Ibo);
            fixed (int* p = ind) gl.BufferData(GL_ELEMENT_ARRAY_BUFFER, new IntPtr(ind.Length * 4), new IntPtr(p), GL_STATIC_DRAW);
            gl.BindVertexArray(0);
            // the texture, if it came with one and the part has UVs to read it by
            if (hasUv && part.Rgba is { } rgba && part.W > 0 && part.H > 0 && rgba.Length >= part.W * part.H * 4)
            {
                g.Tex = gl.GenTexture();
                gl.BindTexture(GL_TEXTURE_2D, g.Tex);
                gl.TexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
                gl.TexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
                gl.TexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_REPEAT);
                gl.TexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_REPEAT);
                fixed (byte* p = rgba) gl.TexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, part.W, part.H, 0, GL_RGBA, GL_UNSIGNED_BYTE, new IntPtr(p));
                gl.BindTexture(GL_TEXTURE_2D, 0);
            }
            list.Add(g);
        }
        _gpu[key] = list;
    }

    protected override void OnOpenGlRender(GlInterface gl, int fb)
    {
        try { Render(gl); }
        catch (Exception e) { _glError = e.Message; }
        if (Drawn is { } d) Dispatcher.UIThread.Post(d);
    }

    void Render(GlInterface gl)
    {
        List<(string Key, List<Part> Parts)> up = [], moved = [];
        List<Placed> items; Placed? sel; HashSet<Placed> also;
        lock (_gate)
        {
            foreach (var k in _gone) if (!_data.ContainsKey(k) && _gpu.Remove(k, out var old)) foreach (var g in old) FreePart(gl, g);
            _gone.Clear();
            foreach (var k in _dirty) if (_data.TryGetValue(k, out var d)) up.Add((k, d));
            foreach (var k in _posDirty) if (!_dirty.Contains(k) && _data.TryGetValue(k, out var d)) moved.Add((k, d));
            _dirty.Clear(); _posDirty.Clear();
            items = [.. _items]; sel = _selected; also = _alsoSelected;
        }
        if (_prog != 0) foreach (var (k, p) in up) Upload(gl, k, p);
        if (_prog != 0) foreach (var (k, p) in moved) UploadPositions(gl, k, p);

        double scale = VisualRoot?.RenderScaling ?? 1;
        int w = Math.Max(1, (int)(Bounds.Width * scale)), h = Math.Max(1, (int)(Bounds.Height * scale));
        gl.Viewport(0, 0, w, h);
        gl.ClearColor(0.082f, 0.071f, 0.051f, 1f);       // --ground #15120d, the Python studio's
        gl.Clear(GL_COLOR_BUFFER_BIT | GL_DEPTH_BUFFER_BIT);
        if (_prog == 0) return;

        gl.Enable(GL_DEPTH_TEST);
        gl.DepthFunc(GL_LEQUAL);
        gl.UseProgram(_prog);
        gl.ActiveTexture(GL_TEXTURE0);
        bool animating = StepCamera();
        var (view, proj) = Camera(w, h);
        _viewProj = view * proj;
        var vp = _viewProj;
        gl.UniformMatrix4fv(_uMvp, 1, false, &vp);
        gl.Uniform1f(_uTexOn, 0f); gl.Uniform1f(_uCut, 0f); gl.Uniform1f(_uFade, 0f);

        if (_gridVao != 0)
        {
            // ⚠ a hair BELOW the ground: at its exact height the lines flickered through a flat terrain
            var gm = Matrix4x4.CreateTranslation(MathF.Round(GridCenter.X / 100f) * 100f, GroundY - 25f, MathF.Round(GridCenter.Y / 100f) * 100f) * _viewProj;
            gl.UniformMatrix4fv(_uMvp, 1, false, &gm);
            gl.Uniform1f(_uMode, 1f);
            gl.BindVertexArray(_gridVao);
            gl.DrawArrays(GL_LINES, 0, _gridCount);
        }

        Placed? ghost = null;
        var faded = new List<(Placed, GpuPart)>();
        foreach (var it in items)
        {
            if (it.Ghost) { ghost = it; continue; }
            DrawOne(gl, it, it == sel || also.Contains(it) ? 3f : 0f, faded);
        }
        if (_late.Count > 0)
        {
            if (_blendFunc != null) { gl.Enable(GL_BLEND); _blendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA); }
            if (_polyOffset != null) { gl.Enable(GL_POLYGON_OFFSET_FILL); _polyOffset(-2f, -8f); }
            foreach (var (it, g, md) in _late) if (!g.OnTop) DrawPart(gl, it, g, md, fade: false);
            if (_polyOffset != null) gl.Disable(GL_POLYGON_OFFSET_FILL);
            gl.Disable(GL_DEPTH_TEST);
            foreach (var (it, g, md) in _late) if (g.OnTop) DrawPart(gl, it, g, md, fade: false);
            gl.Enable(GL_DEPTH_TEST);
            if (_blendFunc != null) gl.Disable(GL_BLEND);
            _late.Clear();
        }
        if (ghost is not null || faded.Count > 0)
        {
            if (_blendFunc != null) { gl.Enable(GL_BLEND); _blendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA); }
            if (ghost is not null) DrawOne(gl, ghost, 4f, null);
            foreach (var (it, g) in faded) DrawPart(gl, it, g, 0f, fade: true);
            if (_blendFunc != null) gl.Disable(GL_BLEND);
        }
        DrawGizmo(gl);
        DrawBones(gl);
        gl.BindVertexArray(0);
        gl.BindTexture(GL_TEXTURE_2D, 0);
        if (animating) RequestNextFrameRendering();
    }

    /// <summary>Every part of one piece; parts outside the target are collected to be drawn faded last.</summary>
    readonly List<(Placed, GpuPart, float)> _late = [];

    void DrawOne(GlInterface gl, Placed it, float mode, List<(Placed, GpuPart)>? faded)
    {
        if (!_gpu.TryGetValue(it.Key, out var parts)) return;
        foreach (var g in parts)
        {
            if (faded is not null && (SeeThrough || FocusGroup is { } fg && g.Group != fg)) { faded.Add((it, g)); continue; }
            if (faded is not null && (g.Blend || g.OnTop)) { _late.Add((it, g, g.Unlit ? 10f : mode)); continue; }
            DrawPart(gl, it, g, g.Unlit ? 10f : mode, fade: false);
        }
    }

    void DrawPart(GlInterface gl, Placed it, GpuPart g, float mode, bool fade)
    {
        if (g.Count == 0 || Info(it.Key) is not { } m) return;
        var mvp = it.Model(m) * _viewProj;
        gl.UniformMatrix4fv(_uMvp, 1, false, &mvp);
        gl.Uniform1f(_uMode, mode);
        gl.Uniform1f(_uFade, fade ? 1f : 0f);
        gl.Uniform1f(_uTexOn, g.Tex != 0 ? 1f : 0f);
        gl.Uniform1f(_uCut, g.Cut ? 1f : 0f);
        gl.BindTexture(GL_TEXTURE_2D, g.Tex);
        gl.BindVertexArray(g.Vao);
        gl.DrawElements(GL_TRIANGLES, g.Count, GL_UNSIGNED_INT, IntPtr.Zero);
    }

    /// <summary>Level Editor: left-drag began on empty space -- orbit around what is under the cursor.</summary>
    public void BeginOrbit(Point p)
    {
        if (Mode != CameraMode.Fly) return;
        _orbiting = true;
        // ⚠ A NEAR PIVOT: a drag that starts on the horizon hits the ground kilometres away, and
        // orbiting about that swung the whole scene out of view (the first real-input test)
        var ahead = _eye + Vector3.Normalize(Forward()) * 800f;
        if (Pick(p) is { } it) _orbitPivot = Ed(it.Pos);
        else if (Ground(p) is { } g && Vector3.Distance(Ed(g), _eye) < 3000f) _orbitPivot = Ed(g);
        // nothing near under the cursor: the middle of the scene (set by the last framing), as "rotate
        // around the view" means -- a point in front of the eye only when there is no scene yet
        else _orbitPivot = _target != Vector3.Zero && Vector3.Distance(_target, _eye) < 30000f ? _target : ahead;
    }

    /// <summary>Turn the eye around the pivot (yaw about Y, pitch about the view's right axis), still looking at it.</summary>
    void OrbitBy(float dx, float dy)
    {
        var off = _eye - _orbitPivot;
        if (off.LengthSquared() < 1f) off = -Forward() * 300f;
        off = Vector3.Transform(off, Matrix4x4.CreateRotationY(-dx * 0.006f));
        var right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, off));
        var tilted = Vector3.Transform(off, Matrix4x4.CreateFromAxisAngle(right, dy * 0.006f));
        // never over the top: keep the eye between 85 degrees above and below the pivot
        var dir = Vector3.Normalize(tilted);
        if (MathF.Abs(dir.Y) < 0.996f) off = tilted;
        _eye = _orbitPivot + off;
        var look = Vector3.Normalize(_orbitPivot - _eye);
        _flyYaw = MathF.Atan2(look.X, look.Z);
        _flyPitch = MathF.Asin(Math.Clamp(look.Y, -1f, 1f));
    }

    /// <summary>
    /// The fly keys, given by the WINDOW: ⚠ relying on this control having keyboard focus lost them
    /// the moment the palette or the tree was clicked (the author: "let me move the camera").
    /// </summary>
    public bool FlyKey(Key k, bool down)
    {
        if (Mode != CameraMode.Fly) return false;
        var key = k switch { Key.Up => Key.W, Key.Down => Key.S, Key.Left => Key.A, Key.Right => Key.D, Key.PageUp => Key.E, Key.PageDown => Key.Q, _ => k };
        if (key is not (Key.W or Key.A or Key.S or Key.D or Key.Q or Key.E or Key.LeftShift or Key.RightShift)) return false;
        if (down) { _keys.Add(key); StartFlyTimer(); } else _keys.Remove(key);
        return key is not (Key.LeftShift or Key.RightShift);
    }

    // ── input ───────────────────────────────────────────────────────────────────────────────

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var pp = e.GetCurrentPoint(this).Properties;
        _last = _downAt = e.GetPosition(this);
        Focus();
        e.Pointer.Capture(this);
        if (Mode == CameraMode.Orbit)
        {
            _drag = pp.IsLeftButtonPressed;
            _pan = pp.IsRightButtonPressed || pp.IsMiddleButtonPressed;
            if (e.ClickCount == 2) { _dist = _radius * 2.6f; _yaw = _homeYaw; _pitch = _homePitch; Refresh(); }
            return;
        }
        // fly: right (M2) looks, middle pans, left belongs to the editor
        _look = pp.IsRightButtonPressed;
        _pan = pp.IsMiddleButtonPressed;
        if (pp.IsLeftButtonPressed) { _drag = true; ScenePressed?.Invoke(_last, e.KeyModifiers); }
        if (_look) StartFlyTimer();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag && Mode == CameraMode.Fly && !_orbiting) SceneReleased?.Invoke(e.GetPosition(this));
        if (_drag && Mode == CameraMode.Orbit && e.GetPosition(this) is var up && Math.Abs(up.X - _downAt.X) + Math.Abs(up.Y - _downAt.Y) < 4) OrbitClicked?.Invoke(up);
        _drag = _pan = _look = _orbiting = false;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var p = e.GetPosition(this);
        float dx = (float)(p.X - _last.X), dy = (float)(p.Y - _last.Y);
        _last = p;
        if (Mode == CameraMode.Orbit)
        {
            if (_drag) { _yaw -= dx * 0.01f; _pitch = Math.Clamp(_pitch + dy * 0.01f, -1.5f, 1.5f); Refresh(); }
            else if (_pan) { PanBy(dx, dy, _dist); Refresh(); }
            else SceneHover?.Invoke(p);
            return;
        }
        if (_orbiting) { OrbitBy(dx, dy); Refresh(); return; }
        if (_look) { _flyYaw -= dx * 0.005f; _flyPitch = Math.Clamp(_flyPitch - dy * 0.005f, -1.5f, 1.5f); Refresh(); }
        else if (_pan) { PanBy(dx, dy, 900f); Refresh(); }
        else if (_drag) SceneDragged?.Invoke(p);
        else SceneHover?.Invoke(p);
    }

    void PanBy(float dx, float dy, float atDistance)
    {
        var fwd = Vector3.Normalize(Forward());
        var right = Vector3.Normalize(Vector3.Cross(fwd, Vector3.UnitY));
        var up = Vector3.Cross(right, fwd);
        float k = atDistance * 2f * MathF.Tan(MathF.PI / 8f) / (float)Math.Max(1, Bounds.Height);
        var d = (-right * dx + up * dy) * k;
        if (Mode == CameraMode.Fly) _eye += d; else _target += d;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Mode == CameraMode.Orbit) _dist = Math.Clamp(_dist * MathF.Pow(0.88f, (float)e.Delta.Y), 1f, 1_000_000f);
        else
        {
            // dolly TOWARDS THE CURSOR, faster the further the eye is from the ground
            var (_, wdir) = Ray(e.GetPosition(this));
            var dir = Ed(wdir);                                 // the ray is in world space, the eye in editor space
            float step = Math.Clamp(MathF.Abs(_eye.Y) * 0.25f, 60f, 1500f);
            _dolly += dir * (float)e.Delta.Y * step;
            _lastFrame = _clock.Elapsed.TotalSeconds;
        }
        Refresh();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Mode != CameraMode.Fly) return;
        if (e.Key is Key.W or Key.A or Key.S or Key.D or Key.Q or Key.E or Key.LeftShift or Key.RightShift)
        {
            _keys.Add(e.Key);
            StartFlyTimer();
        }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        _keys.Remove(e.Key);
    }

    protected override void OnLostFocus(Avalonia.Interactivity.RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        _keys.Clear();
    }

    /// <summary>
    /// WASD fly, Q/E down/up, Shift faster -- the Python editor's keys -- while a key is held. The
    /// camera moves IN THE RENDER LOOP, timed by a Stopwatch: a 16 ms DispatcherTimer really ticks
    /// at 15.6 or 31 ms on Windows and TickCount64 has the same coarse steps, so the movement came
    /// in uneven jumps (the author 2026-12-01: "moving the camera arround in the level editor feels very
    /// choppy"). Each frame now moves exactly as far as the time it took, and asks for the next.
    /// </summary>
    void StartFlyTimer()
    {
        _lastFrame = _clock.Elapsed.TotalSeconds;
        RequestNextFrameRendering();
    }

    readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    double _lastFrame;
    Vector3 _dolly;                 // wheel travel still to go (eased out over a few frames)

    /// <summary>One frame of camera motion; true while it should keep animating.</summary>
    bool StepCamera()
    {
        double now = _clock.Elapsed.TotalSeconds;
        float dt = (float)Math.Clamp(now - _lastFrame, 0, 0.05);
        _lastFrame = now;
        bool more = false;
        if (Mode == CameraMode.Fly && _keys.Overlaps([Key.W, Key.A, Key.S, Key.D, Key.Q, Key.E]))
        {
            float speed = (_keys.Contains(Key.LeftShift) || _keys.Contains(Key.RightShift) ? 2400f : 700f) * dt;
            var fwd = Vector3.Normalize(Forward());
            var flat = new Vector3(fwd.X, 0, fwd.Z);
            flat = flat.LengthSquared() > 1e-6f ? Vector3.Normalize(flat) : Vector3.UnitZ;
            var right = Vector3.Normalize(Vector3.Cross(flat, Vector3.UnitY));
            var mv = Vector3.Zero;
            if (_keys.Contains(Key.W)) mv += fwd;
            if (_keys.Contains(Key.S)) mv -= fwd;
            if (_keys.Contains(Key.D)) mv += right;
            if (_keys.Contains(Key.A)) mv -= right;
            if (_keys.Contains(Key.E)) mv += Vector3.UnitY;
            if (_keys.Contains(Key.Q)) mv -= Vector3.UnitY;
            if (mv.LengthSquared() > 0) _eye += Vector3.Normalize(mv) * speed;
            more = true;
        }
        if (_dolly.LengthSquared() > 0)
        {
            var step = _dolly * (1f - MathF.Exp(-dt * 16f));
            if ((_dolly - step).LengthSquared() < 0.25f) step = _dolly;
            _eye += step; _dolly -= step;
            more |= _dolly.LengthSquared() > 0;
        }
        return more;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        Refresh();
    }
}
