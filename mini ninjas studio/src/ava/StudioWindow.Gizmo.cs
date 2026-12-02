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
/// it along an axis, or with the turn tool (⟳) a ring: drag sideways to turn it. The left button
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

    /// <summary>What the gizmo moves: the selected pieces (and the spawn when it is picked).</summary>
    List<LevelItem> Movables() => [.. AllSelected()];

    /// <summary>The gizmo on the selection's centre, its arrows as long as the selection is big (lvlSelCenter).</summary>
    void UpdateGizmo()
    {
        var pts = new List<(Vector3 C, float Size)>();
        foreach (var it in Movables())
            if (_lView.Info(it.P.Key) is { } m) { var (a, b) = it.P.WorldBox(m); pts.Add(((a + b) / 2, MathF.Max(b.X - a.X, MathF.Max(b.Y - a.Y, b.Z - a.Z)))); }
        if (_selWhole == "spawn" && _sel is null && SpawnPlaced() is { } sp) pts.Add((sp.Pos + new Vector3(0, 90, 0), 180));
        if (pts.Count == 0) { _lView.SetGizmo(null, 0, false); return; }
        var c = pts.Aggregate(Vector3.Zero, (s, p) => s + p.C) / pts.Count;
        float size = pts.Max(p => p.Size);
        _lView.SetGizmo(c, MathF.Max(size * 1.8f, 120f), _gizmoRing);
    }

    void SetTurnTool(bool on)
    {
        _gizmoRing = on;
        _tTurn?.Classes.Set("on", on);
        _tSelect?.Classes.Set("on", !on && _tool == "select");
        UpdateGizmo();
        Status(right: on ? "turn — drag the ring sideways · R / Shift+R turn 15°" : "fly camera");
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
            return;
        }
        _boxStart = p; _boxAdd = mods.HasFlag(KeyModifiers.Shift);
    }

    void SelectDrag(Point p)
    {
        if (_grabAxis >= 0)
        {
            if (_grabAxis == 3)
            {
                // the ring: a sideways drag turns the selection (half a degree a pixel)
                float deg = (float)(p.X - _grabFrom.X) * 0.5f;
                foreach (var (it, _, rot, basis) in _grabStart)
                {
                    if (basis is { } b) it.P.Basis = b * Matrix4x4.CreateRotationY(deg * MathF.PI / 180f);
                    else it.P.RotY = ((rot + deg) % 360 + 360) % 360;
                }
                if (_grabSpawn is not null && _spawn is not null) _spawn["yaw"] = Math.Round(((_grabSpawnYaw + deg) % 360 + 360) % 360, 1);
            }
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
            _grabAxis = -1; _dragBefore = null; _grabStart = []; _grabSpawn = null;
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
