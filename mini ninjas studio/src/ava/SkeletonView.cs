using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using MiniNinjas.Mods;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// The SKELETON over a model: its bones drawn on top of it, their names, and the list of them. One of these lies over each 3D
/// view that shows a character (Model Studio, the Animation tab); in the Animation tab it moves with the clip.
/// </summary>
/// <remarks>
/// (the author 2026-12-15: "i also want too be able too see the skeleton in mod studio same with animation".)
/// <list type="bullet">
/// <item>A STICK goes from a bone's joint to the joint of the next one, so the stick is the part that turns with the first
/// bone. A bone nothing hangs on (a fingertip, the head) gets a short one along its own length (the game's bones lie along
/// their x axis).</item>
/// <item>No stick: the root (GROUND, on the floor between the feet), the bones of the face, and the places things are held by
/// (hand attachers): a ball each, or the head would be a hedgehog.</item>
/// <item>The bones are one mesh of the view (<see cref="SceneView.BonesKey"/>), drawn last over a fresh depth buffer: always in
/// front of the model, and sorted among themselves. The names are drawn here, over the view.</item>
/// </list>
/// What is switched on is the same in both places, and kept for the next start (setting "skeleton_view").
/// </remarks>
sealed partial class SkeletonView : Control
{
    enum Kind { Root, Body, Attach, Face }

    readonly SceneView _view;
    CharBone[] _bones = [];
    Matrix4x4[] _world = [];
    Kind[] _kind = [];
    readonly List<(int From, int To, float Stub)> _sticks = [];      // To -1: a stick of its own, that long
    float _size = 100;
    int _hot = -1, _picked = -1;

    // ── what is switched on (shared) ──

    static bool _on, _names, _clear;
    static event Action? Switched;
    static bool _read;
    readonly CheckBox _cOn = Check("Skeleton", "The model's bones, over the model"), _cNames = Check("Bone names", "Every bone's name, as it is in an exported FBX"),
                      _cClear = Check("See-through", "The model faint, so the bones stand out");
    bool _setting;

    /// <summary>The switches, for a corner of the view. Only there while a model with bones is.</summary>
    public Border Bar { get; }

    static CheckBox Check(string text, string tip)
    {
        var c = new CheckBox { Content = text, FontSize = 11.5, MinHeight = 0, Padding = new Thickness(6, 0, 0, 0) };
        ToolTip.SetTip(c, tip);
        return c;
    }

    public SkeletonView(SceneView view)
    {
        if (!_read)
        {
            _read = true;
            var s = Program.Arg("--skeleton") ?? Api.Setting("skeleton_view");        // (a test: --skeleton on,names,clear)
            _on = s.Contains("on"); _names = s.Contains("names"); _clear = s.Contains("clear");
        }
        _view = view;
        IsHitTestVisible = false;
        ClipToBounds = true;
        Bar = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(14), IsVisible = false,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Margin = new Thickness(6, 2), Children = { _cOn, _cNames, _cClear } },
        };
        Bar.Classes.Add("float");
        foreach (var c in new[] { _cOn, _cNames, _cClear })
            c.IsCheckedChanged += (_, _) =>
            {
                if (_setting) return;
                Switch(_cOn.IsChecked == true, _cNames.IsChecked == true, _cClear.IsChecked == true);
            };
        Switched += Show;
        view.SceneHover += p => Hover(_on && _bones.Length > 0 ? BoneAt(p) : -1);
        view.PointerExited += (_, _) => Hover(-1);
        view.OrbitClicked += p => { if (_on && _bones.Length > 0) Pick(BoneAt(p)); };
        view.Drawn += () => { if (_on && _bones.Length > 0 && (_names || _hot >= 0 || _picked >= 0 || _labelled)) InvalidateVisual(); };
        Show();
    }

    static void Switch(bool on, bool names, bool clear)
    {
        (_on, _names, _clear) = (on, names, clear);
        if (!Program.Has("--skeleton")) Api.SetSetting("skeleton_view", string.Join(",", new[] { on ? "on" : "", names ? "names" : "", clear ? "clear" : "" }.Where(x => x.Length > 0)));
        Switched?.Invoke();
    }

    void Show()
    {
        _setting = true;
        (_cOn.IsChecked, _cNames.IsChecked, _cClear.IsChecked) = (_on, _names, _clear);
        _cNames.IsVisible = _cClear.IsVisible = _on;
        _setting = false;
        bool any = _bones.Length > 0;
        if (_on && any) Upload();                        // (switched off, the mesh is not kept up to date)
        Bar.IsVisible = any;
        _view.ShowBones = _on && any;
        _view.SeeThrough = _on && _clear && any;
        _view.Refresh();
        InvalidateVisual();
    }

    // ── whose skeleton ──

    /// <summary>The model's bones as it stands (none: a model without any), and how big the model is.</summary>
    public void Set(CharBone[] bones, float size)
    {
        if (ReferenceEquals(bones, _bones)) { Pose([.. bones.Select(b => b.World)]); return; }
        _bones = bones; _hot = _picked = -1; _text.Clear();
        _size = Math.Max(1f, size);
        _world = [.. bones.Select(b => b.World)];
        _kind = [.. bones.Select((b, i) => i == 0 && b.Parent < 0 ? Kind.Root
            : b.Name.StartsWith("fa_", StringComparison.OrdinalIgnoreCase) ? Kind.Face
            : b.Name.Contains("attach", StringComparison.OrdinalIgnoreCase) || b.Name.Equals("aim_bone", StringComparison.OrdinalIgnoreCase) ? Kind.Attach : Kind.Body)];
        _sticks.Clear();
        var has = new bool[bones.Length];
        float Away(int b) => bones[b].Parent < 0 ? 0 : Vector3.Distance(bones[b].World.Translation, bones[bones[b].Parent].World.Translation);
        for (int b = 1; b < bones.Length; b++)
            if (_kind[b] == Kind.Body && bones[b].Parent > 0 && Away(b) > 1e-3f) { _sticks.Add((bones[b].Parent, b, 0)); has[bones[b].Parent] = true; }
        for (int b = 1; b < bones.Length; b++)
            if (_kind[b] == Kind.Body && !has[b]) _sticks.Add((b, -1, Math.Clamp(bones[b].Parent > 0 ? Away(b) * 0.7f : 0, _size * 0.012f, _size * 0.09f)));
        if (bones.Length == 0) _view.Forget(SceneView.BonesKey);
        FillList();
        Show();
        if (bones.Length > 0 && !_simmed && Program.Has("--sim-bones")) { _simmed = true; _ = Simulate(); }
    }

    static bool _simmed;

    /// <summary>--sim-bones: pointing, clicking, dragging and the list, through the view's own pointer events; what happened goes to the log.</summary>
    async Task Simulate()
    {
        await Task.Delay(3000);
        if (!_on) Switch(true, _names, _clear);
        var mouse = new Pointer(77, PointerType.Mouse, true);
        var root = (Visual)TopLevel.GetTopLevel(_view)!;
        void Move(Point p, bool held = false) => _view.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, _view, mouse, root, _view.TranslatePoint(p, root)!.Value, 0,
            new PointerPointProperties(held ? RawInputModifiers.LeftMouseButton : 0, PointerUpdateKind.Other), KeyModifiers.None));
        void Press(Point p) => _view.RaiseEvent(new PointerPressedEventArgs(_view, mouse, root, _view.TranslatePoint(p, root)!.Value, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
        void Release(Point p) => _view.RaiseEvent(new PointerReleasedEventArgs(_view, mouse, root, _view.TranslatePoint(p, root)!.Value, 0,
            new PointerPointProperties(0, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
        int hit = 0, beside = 0, wrong = 0, sticks = 0;
        for (int b = 0; b < _bones.Length; b++)
        {
            if (_view.ToScreen(_world[b].Translation) is not { } p) continue;
            Move(p);
            if (_hot == b) hit++;
            else if (_hot >= 0 && _view.ToScreen(_world[_hot].Translation) is { } q && Math.Abs(q.X - p.X) + Math.Abs(q.Y - p.Y) < 1.5) beside++;      // (two joints in one place)
            else wrong++;
        }
        foreach (var (from, to, _) in _sticks)
            if (to >= 0 && _view.ToScreen(Vector3.Lerp(_world[from].Translation, _world[to].Translation, 0.5f)) is { } p) { Move(p); if (_hot >= 0) sticks++; }
        int head = Math.Max(0, Array.FindIndex(_bones, x => x.Name == "HEAD"));
        var at = _view.ToScreen(_world[head].Translation) ?? default;
        Move(at); Press(at); Release(at);
        int clicked = _picked, inList = _list?.SelectedIndex ?? -2;
        Press(at); Move(at + new Point(60, 0), true); Release(at + new Point(60, 0));
        int afterDrag = _picked;
        var empty = new Point(6, _view.Bounds.Height / 2);
        Move(empty); Press(empty); Release(empty);
        int afterEmpty = _picked;
        Switch(false, _names, _clear);
        bool hidden = !_view.ShowBones;
        if (_list is not null) _list.SelectedIndex = Math.Min(3, _bones.Length - 1);
        App.Log("sim-bones", new Exception($"{_bones.Length} bones: pointed at {hit} right, {beside} at one in the same place, {wrong} wrong; {sticks} of {_sticks.Count(s => s.To >= 0)} sticks found; "
            + $"a click on {head} picks {clicked}, list {inList}; after a drag {afterDrag}; a click beside it {afterEmpty}; switched off {hidden}; from the list: {_picked}, on again {_on && _view.ShowBones}; names drawn {Labels}"));
    }

    /// <summary>The bones somewhere else (a frame of an animation).</summary>
    public void Pose(Matrix4x4[] world)
    {
        if (world.Length != _bones.Length || world.Length == 0) return;
        _world = world;
        if (_on) _view.UpdatePositions(SceneView.BonesKey, [Shape()]);
    }

    // ── the mesh ──

    static readonly Vector3 Middle = new(1f, 0.70f, 0.22f), LeftSide = new(0.32f, 0.66f, 1f), RightSide = new(1f, 0.40f, 0.34f), Held = new(0.45f, 0.92f, 0.45f),
                            Facial = new(0.92f, 0.86f, 0.74f), Lit = new(1f, 1f, 0.55f);

    [GeneratedRegex(@"(^|[ _])(l|left)\d*([ _]|$)", RegexOptions.IgnoreCase)] private static partial Regex LeftName();
    [GeneratedRegex(@"(^|[ _])(r|right)\d*([ _]|$)", RegexOptions.IgnoreCase)] private static partial Regex RightName();

    Vector3 Color(int b) =>
        b == _picked || b == _hot ? Lit : _kind[b] == Kind.Attach ? Held : _kind[b] is Kind.Face or Kind.Root ? Facial
        : LeftName().IsMatch(_bones[b].Name) ? LeftSide : RightName().IsMatch(_bones[b].Name) ? RightSide : Middle;

    void Upload()
    {
        var pos = Shape();
        var col = new float[pos.Length / 3 * 4];
        int v = 0;
        void Fill(Vector3 c)
        {
            // (the view's light is warm and never full: lifted so that the bones keep their colors)
            for (int i = 0; i < 24; i++, v++) (col[v * 4], col[v * 4 + 1], col[v * 4 + 2], col[v * 4 + 3]) = (c.X * 1.45f, c.Y * 1.55f, c.Z * 1.8f, 1);
        }
        foreach (var (from, _, _) in _sticks) Fill(Color(from));
        for (int b = 0; b < _bones.Length; b++) Fill(Color(b));
        _view.AddParts(SceneView.BonesKey, [new SceneView.Part("", pos, [.. Enumerable.Range(0, pos.Length / 3)], null, null, 0, 0, false, col)]);
    }

    /// <summary>Every stick, then every joint: 8 triangles each, always in the same order.</summary>
    float[] Shape()
    {
        var o = new float[(_sticks.Count + _bones.Length) * 72];
        int at = 0;
        void Tri(Vector3 a, Vector3 b, Vector3 c)
        {
            foreach (var p in (ReadOnlySpan<Vector3>)[a, b, c]) { o[at++] = p.X; o[at++] = p.Y; o[at++] = p.Z; }
        }
        Span<Vector3> ring = stackalloc Vector3[4];
        foreach (var (from, to, stub) in _sticks)
        {
            var m = _world[from];
            var a = m.Translation;
            var x = Norm(new Vector3(m.M11, m.M12, m.M13), Vector3.UnitX);
            var b = to >= 0 ? _world[to].Translation : a + x * stub;
            float len = Vector3.Distance(a, b);
            var d = Norm(b - a, x);
            // across the stick, along the bone's own axes: the stick visibly turns when the bone twists
            var y = new Vector3(m.M21, m.M22, m.M23); var z = new Vector3(m.M31, m.M32, m.M33);
            var side = MathF.Abs(Vector3.Dot(Norm(y, Vector3.UnitY), d)) < 0.8f ? y : z;
            var u = Norm(side - d * Vector3.Dot(side, d), MathF.Abs(d.Y) < 0.9f ? Vector3.Cross(d, Vector3.UnitY) : Vector3.UnitX);
            var w = Vector3.Cross(d, u);
            float half = Math.Clamp(len * 0.09f, _size * 0.0025f, _size * 0.013f);
            var mid = a + d * MathF.Min(len * 0.2f, half * 2.5f);
            (ring[0], ring[1], ring[2], ring[3]) = (mid + u * half, mid + w * half, mid - u * half, mid - w * half);
            for (int i = 0; i < 4; i++) { Tri(a, ring[(i + 1) % 4], ring[i]); Tri(b, ring[i], ring[(i + 1) % 4]); }
        }
        for (int b = 0; b < _bones.Length; b++)
        {
            var c = _world[b].Translation;
            float r = _size * (_kind[b] switch { Kind.Face => 0.0035f, Kind.Body => 0.006f, _ => 0.008f });
            if (b == _hot || b == _picked) r *= 1.5f;
            (ring[0], ring[1], ring[2], ring[3]) = (c + Vector3.UnitX * r, c + Vector3.UnitZ * r, c - Vector3.UnitX * r, c - Vector3.UnitZ * r);
            for (int i = 0; i < 4; i++) { Tri(c + Vector3.UnitY * r, ring[(i + 1) % 4], ring[i]); Tri(c - Vector3.UnitY * r, ring[i], ring[(i + 1) % 4]); }
        }
        return o;
    }

    static Vector3 Norm(Vector3 v, Vector3 otherwise) => v.LengthSquared() > 1e-9f ? Vector3.Normalize(v) : otherwise;

    // ── pointing at one ──

    /// <summary>The bone under a point of the view: a joint first, else the stick that turns with a bone; -1 for none.</summary>
    public int BoneAt(Point p)
    {
        var at = _world.Select(w => _view.ToScreen(w.Translation)).ToArray();
        int best = -1; double near = 9;
        for (int b = 0; b < at.Length; b++)
            if (at[b] is { } q && Math.Sqrt((q.X - p.X) * (q.X - p.X) + (q.Y - p.Y) * (q.Y - p.Y)) is var d && d < near) (best, near) = (b, d);
        if (best >= 0) return best;
        near = 6;
        foreach (var (from, to, stub) in _sticks)
        {
            var m = _world[from];
            var end = to >= 0 ? at[to] : _view.ToScreen(m.Translation + Norm(new Vector3(m.M11, m.M12, m.M13), Vector3.UnitX) * stub);
            if (at[from] is { } a && end is { } e && SceneView.SegDist(p, a, e) is var d && d < near) (best, near) = (from, d);
        }
        return best;
    }

    void Hover(int b)
    {
        if (b == _hot) return;
        _hot = b;
        if (_on && _bones.Length > 0) Upload();
        InvalidateVisual();
    }

    /// <summary>Light a bone up until another one is picked (-1: none).</summary>
    public void Pick(int b)
    {
        if (b == _picked) return;
        _picked = b;
        if (_on && _bones.Length > 0) Upload();
        if (_list is not null && _list.SelectedIndex != b) { _list.SelectedIndex = b; if (b >= 0) _list.ScrollIntoView(b); }
        InvalidateVisual();
    }

    // ── the list ──

    ListBox? _list;
    TextBlock? _listLab;
    StackPanel? _panel;

    /// <summary>"Skeleton · 57 bones" and the bones as a tree, for the panel on the right. The same control every time: it keeps its place.</summary>
    public Control Panel()
    {
        if (_panel is null)
        {
            _listLab = new TextBlock(); _listLab.Classes.Add("lab");
            _list = new ListBox { MaxHeight = 280, Margin = new Thickness(0, 6, 0, 0) };
            _list.SelectionChanged += (_, _) =>
            {
                if (_list.SelectedIndex < 0 || _list.SelectedIndex == _picked) return;
                if (!_on) Switch(true, _names, _clear);          // picking a bone from the list is asking to see it
                Pick(_list.SelectedIndex);
            };
            var hint = new TextBlock
            {
                Text = "Blue is the left side, red the right, green is where things are held. Point at a bone to see its name, click to keep it lit.",
                FontSize = 11, Foreground = Brush.Parse("#9C8C74"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
            };
            _panel = new StackPanel { Margin = new Thickness(0, 18, 0, 0), Children = { _listLab, _list, hint } };
            FillList();
        }
        (_panel.Parent as Avalonia.Controls.Panel)?.Children.Remove(_panel);
        return _panel;
    }

    void FillList()
    {
        if (_panel is null) return;
        _panel.IsVisible = _bones.Length > 0;
        _listLab!.Text = _bones.Length == 1 ? "SKELETON · 1 BONE" : $"SKELETON · {_bones.Length} BONES";
        var deep = new int[_bones.Length];
        for (int b = 0; b < deep.Length; b++) deep[b] = _bones[b].Parent < 0 ? 0 : deep[_bones[b].Parent] + 1;
        _list!.ItemsSource = _bones.Select((b, i) =>
        {
            var t = new TextBlock { Text = b.Name, FontSize = 11.5, Margin = new Thickness(Math.Min(deep[i], 12) * 9, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            return new ListBoxItem { Content = t, Padding = new Thickness(6, 2), MinHeight = 0 };
        }).ToList();
        _list.SelectedIndex = _picked;
    }

    // ── the names ──

    static readonly Typeface Face = new(FontFamily.Default);
    static readonly IBrush Ink = Brush.Parse("#ECE4D5"), Shade = Brush.Parse("#A0110E09"), LitInk = Brush.Parse("#15120D"), LitBack = Brush.Parse("#F0D060");
    readonly Dictionary<(int, bool), FormattedText> _text = [];
    bool _labelled;

    FormattedText Text(int b, bool lit)
    {
        if (_text.TryGetValue((b, lit), out var t)) return t;
        return _text[(b, lit)] = new FormattedText(_bones[b].Name, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, lit ? 12 : _kind[b] == Kind.Face ? 9 : 10.5, lit ? LitInk : Ink);
    }

    /// <summary>How many names were last drawn, for the tests.</summary>
    public int Labels { get; private set; }

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        _labelled = false; Labels = 0;
        if (!_on || _bones.Length == 0) return;
        var taken = new List<Rect>();
        void Label(int b, bool lit)
        {
            if (_view.ToScreen(_world[b].Translation) is not { } p) return;
            var t = Text(b, lit);
            var r = new Rect(p.X + 8, p.Y - t.Height / 2 - 1, t.Width + 8, t.Height + 2);
            // beside its joint, to the right, or to the left when something is there already
            if (!lit && taken.Any(q => q.Intersects(r))) { r = r.WithX(p.X - 8 - r.Width); if (taken.Any(q => q.Intersects(r))) return; }
            taken.Add(r);
            ctx.DrawRectangle(lit ? LitBack : Shade, null, r, 3, 3);
            ctx.DrawText(t, new Point(r.X + 4, r.Y + 1));
            _labelled = true; Labels++;
        }
        if (_picked >= 0) Label(_picked, true);
        if (_hot >= 0 && _hot != _picked) Label(_hot, true);
        if (!_names) return;
        // the body first: where there is no room for every name, the face and the fingers give way
        foreach (var b in Enumerable.Range(0, _bones.Length).Where(b => b != _hot && b != _picked)
                     .OrderBy(b => _kind[b] switch { Kind.Body => _bones[b].Name.Contains("FINGER") ? 1 : 0, Kind.Attach => 2, Kind.Face => 3, _ => 4 })) Label(b, false);
    }
}
