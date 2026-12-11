using System.Numerics;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// Selecting and moving in the Level Editor as the Python editor does it: LEFT-CLICK selects what
/// is under the cursor, HOLD LEFT and drag draws a box that selects everything it touches (Shift adds
/// or drops), and the selection carries a GIZMO -- three axis arrows (red X, green Y, blue Z) to drag
/// it along an axis, or with the rotate tool (⟳, R) rings: drag one round, either way, to turn about
/// it (green = Y turns; red X and blue Z tilt, for ordinary props only). The left button
/// never moves the camera (M2 looks, WASD flies, the wheel dollies; Alt + left-drag orbits).
/// </summary>
/// <remarks>
/// (the author 2026-11-30: "i want left mouse when in selection mode too be a click too select asset in the
/// scene view and hold left click too select multiple assets at the same time. we are missing alot
/// of editor features like arrows showing when selecting an asset in the viewer".)
/// </remarks>
public partial class StudioWindow
{
    readonly Border _marquee = new()
    {
        IsVisible = false, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        BorderBrush = Brush.Parse("#D24B2C"), BorderThickness = new Thickness(1), Background = Brush.Parse("#30D24B2C"),
    };
    Point? _boxStart;
    bool _boxAdd;
    int _grabAxis = -1;
    Point _grabFrom;
    List<(LevelItem It, Vector3 Pos, float RotY, Matrix4x4? Basis)> _grabStart = [];
    Vector3? _grabSpawn;
    double _grabSpawnYaw;
    bool _gizmoRing;
    Button? _tTurn;

    // a RING drag (the author 2026-12-08: "the rings need to work to rotate ... both sides ... not change size
    // randomly while rotating"): the ring stays where and as big as it was when grabbed, and the point
    // of the ring under the cursor follows the cursor round, either way
    Vector3 _ringC;                 // the frozen centre everything turns about
    float _ringLen;                 // the frozen radius
    Vector3 _ringE1, _ringE2;       // the grabbed ring's plane (e2 = e1 turned +90° about its axis)
    bool _ringFlat;                 // the ring is seen nearly edge-on: drag along its tangent instead
    Vector2 _ringTan;               // ...that tangent on screen (unit)
    double _ringPrev, _ringTurned;  // the cursor's last angle in the ring's plane, and the radians turned so far
    List<(Matrix4x4 Basis, Vector3 Origin)?> _grabTilt = [];   // per piece: its ORIGIN-MODE form (for the tilt rings)
    readonly Dictionary<string, bool> _tiltOk = [];

    /// <summary>What the gizmo moves: the selected pieces (and the spawn when it is picked).</summary>
    List<LevelItem> Movables() => [.. AllSelected()];

    /// <summary>
    /// The gizmo on the selection's centre, its arrows as long as the selection is big (lvlSelCenter).
    /// ⚠ The size comes from each piece's OWN box edges through its transform -- lengths a turn does not
    /// change -- not from its world box, which swelled and shrank as the piece turned.
    /// </summary>
    void UpdateGizmo()
    {
        if (_grabAxis >= SceneView.RingY) { _lView.SetGizmo(_ringC, _ringLen, true, _lView.GizmoTilt); return; }
        var pts = new List<(Vector3 C, float Size)>();
        foreach (var it in Movables())
            if (_lView.Info(it.P.Key) is { } m)
            {
                var (a, b) = it.P.WorldBox(m);
                var model = it.P.Model(m);
                var e = m.Max - m.Min;
                float size = MathF.Max(Vector3.TransformNormal(new Vector3(e.X, 0, 0), model).Length(),
                             MathF.Max(Vector3.TransformNormal(new Vector3(0, e.Y, 0), model).Length(), Vector3.TransformNormal(new Vector3(0, 0, e.Z), model).Length()));
                pts.Add(((a + b) / 2, size));
            }
        if (_selWhole == "spawn" && _sel is null && SpawnPlaced() is { } sp) pts.Add((sp.Pos + new Vector3(0, 90, 0), 180));
        if (pts.Count == 0) { _lView.SetGizmo(null, 0, false); return; }
        var c = pts.Aggregate(Vector3.Zero, (s, p) => s + p.C) / pts.Count;
        float size0 = pts.Max(p => p.Size);
        _lView.SetGizmo(c, MathF.Max(size0 * 1.8f, 120f), _gizmoRing, _gizmoRing && CanTilt());
    }

    /// <summary>
    /// Whether the selection may TILT (the red and blue rings): only ordinary props, whose build takes
    /// their whole orientation. Breakables, tents, samurai and the spawn are built from their turn
    /// alone, so they get the turn ring only -- a tilt would look right here and be lost in the game.
    /// </summary>
    bool CanTilt()
    {
        if (_selWhole == "spawn" && _sel is null) return false;
        var all = Movables();
        return all.Count > 0 && all.All(it => it.Entity.Length > 0 && it.Breakable.Length == 0 && it.Enemy.Length == 0 && TiltOk(it.Entity));
    }

    bool TiltOk(string id)
    {
        if (_tiltOk.TryGetValue(id, out var ok)) return ok;
        ok = true;
        try
        {
            if (JsonNode.Parse(MiniNinjas.Studio.IO.PyStudio.JsonText(Path.Combine(Api.AssetsPath, "entities", id, "asset.json"))) is JsonObject a
                && (a["name"]?.ToString() ?? "").EndsWith("_Whole", StringComparison.OrdinalIgnoreCase)) ok = false;     // a tent: built from its yaw
            if (ok && MiniNinjas.Studio.IO.Enemies.KindOfAsset(Api.AssetsPath, id) is not null) ok = false;             // a samurai body
        }
        catch { }
        return _tiltOk[id] = ok;
    }

    void SetTurnTool(bool on)
    {
        _gizmoRing = on;
        _tTurn?.Classes.Set("on", on);
        _tSelect?.Classes.Set("on", !on && _tool == "select");
        UpdateGizmo();
        Status(right: on ? "rotate — drag a ring round, either way (green turns, red / blue tilt) · R back to move · Shift+R turns 15°" : "fly camera");
    }

    /// <summary>Where the cursor's ray meets the grabbed ring's plane, as an angle in it (null when it runs along the plane).</summary>
    double? RingAngle(Point p, Vector3 axis)
    {
        var (o, d) = _lView.Ray(p);
        float den = Vector3.Dot(d, axis);
        if (MathF.Abs(den) < 1e-6f) return null;
        var hit = o + d * (Vector3.Dot(_ringC - o, axis) / den) - _ringC;
        return Math.Atan2(Vector3.Dot(hit, _ringE2), Vector3.Dot(hit, _ringE1));
    }

    /// <summary>A grab on a ring: freeze it, choose how the drag reads (round the ring, or along it when edge-on).</summary>
    void BeginRing(int ring, Point p)
    {
        _ringC = _lView.GizmoAt ?? Vector3.Zero; _ringLen = _lView.GizmoLen;
        var axis = SceneView.RingAxis(ring);
        _ringE1 = Vector3.Normalize(Vector3.Cross(axis, MathF.Abs(axis.Y) > 0.9f ? Vector3.UnitX : Vector3.UnitY));
        _ringE2 = Vector3.Transform(_ringE1, Matrix4x4.CreateFromAxisAngle(axis, MathF.PI / 2));
        _ringTurned = 0;
        var (_, d) = _lView.Ray(p);
        _ringFlat = MathF.Abs(Vector3.Dot(d, axis)) < 0.2f || RingAngle(p, axis) is null;
        if (!_ringFlat) { _ringPrev = RingAngle(p, axis)!.Value; return; }
        // edge-on: the ring's point nearest the cursor, and which way it runs on screen when turned +
        double bestD = double.MaxValue, bestA = 0;
        for (int i = 0; i < 72; i++)
        {
            double a = i * Math.PI * 2 / 72;
            if (_lView.ToScreen(_ringC + (_ringE1 * (float)Math.Cos(a) + _ringE2 * (float)Math.Sin(a)) * _ringLen) is { } q)
            {
                double dd = (q.X - p.X) * (q.X - p.X) + (q.Y - p.Y) * (q.Y - p.Y);
                if (dd < bestD) { bestD = dd; bestA = a; }
            }
        }
        Vector3 At(double a) => _ringC + (_ringE1 * (float)Math.Cos(a) + _ringE2 * (float)Math.Sin(a)) * _ringLen;
        var s0 = _lView.ToScreen(At(bestA)); var s1 = _lView.ToScreen(At(bestA + 0.05));
        var t = s0 is { } u0 && s1 is { } u1 ? new Vector2((float)(u1.X - u0.X), (float)(u1.Y - u0.Y)) : Vector2.UnitX;
        _ringTan = t.LengthSquared() > 1e-6f ? Vector2.Normalize(t) : Vector2.UnitX;
    }

    /// <summary>How far the ring has been dragged round, in radians (+ = the way <see cref="Matrix4x4.CreateFromAxisAngle"/> turns).</summary>
    double RingDrag(Point p)
    {
        var axis = SceneView.RingAxis(_grabAxis);
        if (_ringFlat)
        {
            double along = (p.X - _grabFrom.X) * _ringTan.X + (p.Y - _grabFrom.Y) * _ringTan.Y;
            return along * 0.5 * Math.PI / 180;                         // half a degree a pixel along the ring
        }
        if (RingAngle(p, axis) is not { } a) return _ringTurned;
        double step = a - _ringPrev;
        step -= Math.Round(step / (2 * Math.PI)) * 2 * Math.PI;          // unwrapped: round and round is fine
        _ringPrev = a; _ringTurned += step;
        return _ringTurned;
    }

    /// <summary>Turn every grabbed piece (and the spawn) by phi about the ring's axis, about the frozen centre, from where it started.</summary>
    void ApplyRing(double phi)
    {
        var axis = SceneView.RingAxis(_grabAxis);
        var rw = Matrix4x4.CreateFromAxisAngle(axis, (float)phi);
        float deg = (float)(phi * 180 / Math.PI);
        for (int i = 0; i < _grabStart.Count; i++)
        {
            var (it, pos, rot, basis) = _grabStart[i];
            if (_grabAxis == SceneView.RingY && basis is null)
            {
                // a pivot-mode piece keeps its pivot form: the turn adds to its yaw, its pivot swings round the centre
                it.P.RotY = ((rot + deg) % 360 + 360) % 360;
                it.P.Pos = Vector3.Transform(pos - _ringC, rw) + _ringC;
            }
            else if (basis is { } b)
            {
                it.P.Basis = b * rw;
                it.P.Pos = Vector3.Transform(pos - _ringC, rw) + _ringC;
                if (_grabAxis == SceneView.RingY) it.P.RotY = ((rot + deg) % 360 + 360) % 360;
            }
            else if (_grabTilt[i] is { } o)
            {
                // a tilt: the piece goes to ORIGIN MODE (its whole matrix), as an imported prop is kept
                it.P.Basis = o.Basis * rw;
                it.P.Pos = Vector3.Transform(o.Origin - _ringC, rw) + _ringC;
            }
        }
        if (_grabSpawn is not null && _spawn is not null) _spawn["yaw"] = Math.Round(((_grabSpawnYaw + deg) % 360 + 360) % 360, 1);
    }

    /// <summary>A left press in select mode: on the gizmo -> drag it; else start the selection box.</summary>
    void SelectPress(Point p, KeyModifiers mods)
    {
        if (mods.HasFlag(KeyModifiers.Alt)) { _lView.BeginOrbit(p); return; }        // the old left-drag orbit, kept on Alt
        int ax = mods.HasFlag(KeyModifiers.Shift) ? -1 : _lView.GizmoAxisAt(p);
        if (ax >= 0)
        {
            _grabAxis = ax; _grabFrom = p;
            _dragBefore = Snapshot(); _dragMoved = false;
            _grabStart = [.. Movables().Select(it => (it, it.P.Pos, it.P.RotY, it.P.Basis))];
            _grabSpawn = _selWhole == "spawn" && _spawn?["pos"] is JsonArray { Count: 3 } sp ? new Vector3((float)Num0(sp[0]), (float)Num0(sp[1]), (float)Num0(sp[2])) : null;
            _grabSpawnYaw = Num0(_spawn?["yaw"]);
            // each pivot-mode piece's origin-mode form (S·B, origin): what a tilt turns
            _grabTilt = [.. _grabStart.Select(g => g.It.P.Basis is null && _lView.Info(g.It.P.Key) is { } m
                ? ((Matrix4x4, Vector3)?)((g.It.P.AssetBasis ?? Matrix4x4.Identity) * Matrix4x4.CreateRotationY(g.RotY * MathF.PI / 180f), g.It.P.Model(m).Translation)
                : null)];
            if (ax >= SceneView.RingY) BeginRing(ax, p);
            return;
        }
        _boxStart = p; _boxAdd = mods.HasFlag(KeyModifiers.Shift);
    }

    void SelectDrag(Point p)
    {
        if (_grabAxis >= 0)
        {
            if (_grabAxis >= SceneView.RingY) ApplyRing(RingDrag(p));       // a ring: turn about its axis, round the frozen centre
            else if (_lView.GizmoAxisScreen(_grabAxis) is { } a)
            {
                double along = (p.X - _grabFrom.X) * a.Dx + (p.Y - _grabFrom.Y) * a.Dy;     // pixels along the arrow
                float world = (float)(along * a.PerPixel);
                var dir = _grabAxis switch { 0 => Vector3.UnitX, 1 => Vector3.UnitY, _ => Vector3.UnitZ };
                foreach (var (it, pos, _, _) in _grabStart) it.P.Pos = pos + dir * world;    // every piece keeps its own offset
                if (_grabSpawn is { } s0) SetSpawn(s0 + dir * world);
            }
            _dragMoved = true;
            Redraw(); ShowProps();
            return;
        }
        if (_boxStart is { } b0)
        {
            double x = Math.Min(b0.X, p.X), y = Math.Min(b0.Y, p.Y), w = Math.Abs(p.X - b0.X), h = Math.Abs(p.Y - b0.Y);
            _marquee.Margin = new Thickness(x, y, 0, 0); _marquee.Width = w; _marquee.Height = h;
            _marquee.IsVisible = w > 2 || h > 2;
        }
    }

    void SelectRelease(Point p)
    {
        if (_grabAxis >= 0)
        {
            if (_dragMoved && _dragBefore is not null) { _undo.Push(_dragBefore); _redo.Clear(); _levelDirty = true; ShowLevelState(); RefreshTree(); }
            _grabAxis = -1; _dragBefore = null; _grabStart = []; _grabTilt = []; _grabSpawn = null;
            UpdateGizmo();
            return;
        }
        if (_boxStart is not { } b0) return;
        _boxStart = null; _marquee.IsVisible = false;
        double x0 = Math.Min(b0.X, p.X), y0 = Math.Min(b0.Y, p.Y), x1 = Math.Max(b0.X, p.X), y1 = Math.Max(b0.Y, p.Y);
        // a CLICK is a zero-size box and picks ONE thing (where two overlap, a box would take both)
        if (x1 - x0 < 3 && y1 - y0 < 3) { PickAt(p, _boxAdd); return; }
        var hits = new List<LevelItem>();
        foreach (var it in _level)
            if (_lView.Info(it.P.Key) is { } m && ScreenRect(it.P.WorldBox(m)) is { } r && r.X1 >= x0 && r.X0 <= x1 && r.Y1 >= y0 && r.Y0 <= y1) hits.Add(it);
        bool spawnHit = SpawnPlaced() is { } spm && _lView.Info(spm.Key) is { } sm && ScreenRect(spm.WorldBox(sm)) is { } sr && sr.X1 >= x0 && sr.X0 <= x1 && sr.Y1 >= y0 && sr.Y0 <= y1;
        var keep = _boxAdd ? AllSelected().ToList() : [];
        foreach (var h in hits) if (!keep.Contains(h)) keep.Add(h);
        _multi.Clear();
        _sel = keep.FirstOrDefault();
        foreach (var k in keep.Skip(1)) _multi.Add(k);
        _selWhole = _sel is null && spawnHit ? "spawn" : (_boxAdd ? _selWhole : null);
        RefreshTree(); ShowProps(); Redraw();
        int n = keep.Count;
        Status(selected: n == 0 ? (spawnHit ? "Spawn point" : "—") : n == 1 ? _sel!.P.Label : $"{n} pieces");
    }

    /// <summary>The on-screen rectangle of a world box (its eight corners projected), or null when behind the eye.</summary>
    (double X0, double Y0, double X1, double Y1)? ScreenRect((Vector3 Min, Vector3 Max) box)
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        for (int i = 0; i < 8; i++)
        {
            var c = new Vector3((i & 1) == 0 ? box.Min.X : box.Max.X, (i & 2) == 0 ? box.Min.Y : box.Max.Y, (i & 4) == 0 ? box.Min.Z : box.Max.Z);
            if (_lView.ToScreen(c) is not { } s) return null;
            x0 = Math.Min(x0, s.X); y0 = Math.Min(y0, s.Y); x1 = Math.Max(x1, s.X); y1 = Math.Max(y1, s.Y);
        }
        return (x0, y0, x1, y1);
    }

    /// <summary>A click: the piece (or the spawn) under the cursor; Shift adds it or drops it; empty space clears.</summary>
    void PickAt(Point p, bool add)
    {
        var hit = _lView.Pick(p);
        if (hit is not null && hit == _spawnPlaced)
        {
            _sel = null; _multi.Clear(); _selWhole = "spawn";
            RefreshTree(); ShowProps(); Redraw(); Status(selected: "Spawn point");
            return;
        }
        var item = hit is null ? null : _level.FirstOrDefault(x => x.P == hit);
        if (add && item is not null) { ToggleMulti(item); return; }
        _selWhole = null;
        Select(item);
        RefreshTree();
    }

    /// <summary>The arrow under the cursor lights up.</summary>
    void GizmoHover(Point p)
    {
        int ax = _lView.GizmoAt is null ? -1 : _lView.GizmoAxisAt(p);
        if (ax != _lView.GizmoHot) { _lView.GizmoHot = ax; _lView.Refresh(); }
    }
}
