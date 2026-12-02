using System.Globalization;
using System.Numerics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// Imported models on a target -- the Python studio's LAYERS. An .obj lands on the active target as
/// a candidate replacement: moved, turned and scaled with the fields, fitted to the target, given its
/// own texture, and shipped by Mod Builder as a mesh swap.
/// </summary>
/// <remarks>
/// (the author 2026-11-30: "continue getting more features".) The maths is mod_studio.html's, so a model
/// placed here exports exactly as it would from there:
/// <list type="bullet">
/// <item>world = Rz·Rx·Ry·(v − pivot)·scale + offset (worldVerts / layerModel)</item>
/// <item>"Fit": height-fit standing on the target; long thin targets fit the longest axis instead</item>
/// <item>"Orient" (blades): a full PCA frame, long→X, thin→Y, mid→Z, baked into the vertices</item>
/// <item>⚠ UVs are kept as the file has them (OBJ: origin bottom-left) and flipped only for display
/// -- the export writes them back untouched, as Python's does</item>
/// </list>
/// </remarks>
public partial class StudioWindow
{
    sealed class Layer
    {
        public string Id = "", Name = "", Target = "";
        public float[] Pos = [];          // as imported (or as oriented)
        public int[] Idx = [];
        public float[]? Uv;               // as in the file
        public byte[]? TexPng;
        public Vector3 Off, Rot, Pivot;   // Rot in degrees
        public float Scale = 1f;
        public bool Visible = true;

        /// <summary>Rz·Rx·Ry about the pivot, scaled, then offset -- as a row-vector matrix.</summary>
        public Matrix4x4 Matrix()
        {
            const float d = MathF.PI / 180f;
            return Matrix4x4.CreateTranslation(-Pivot) * Matrix4x4.CreateRotationY(Rot.Y * d) * Matrix4x4.CreateRotationX(Rot.X * d)
                   * Matrix4x4.CreateRotationZ(Rot.Z * d) * Matrix4x4.CreateScale(Scale) * Matrix4x4.CreateTranslation(Off);
        }
    }

    readonly List<Layer> _mLayers = [];
    Layer? _selLayer;
    bool _baseVisible = true;
    int _layerSeq;

    /// <summary>Targets whose reference is a long blade lying along +X (they fit and orient by length).</summary>
    static readonly HashSet<string> BladeTargets = ["sword", "suzumeweapon", "kunoichispear"];

    static string LayerKey(Layer l) => "layer:" + l.Id;

    /// <summary>The target and its visible layers in the view (framed when asked).</summary>
    void ShowTargetScene(SceneView.MeshInfo? frameOn = null)
    {
        if (_target is not { } k) return;
        var items = new List<Placed>();
        if (_baseVisible && _mView.Info(TargetKey(k)) is { } bi) items.Add(new Placed { Key = TargetKey(k), Pos = bi.Pivot });
        foreach (var l in _mLayers.Where(l => l.Target == k && l.Visible))
        {
            var p = new Placed { Key = LayerKey(l), Basis = l.Matrix() };
            items.Add(p);
        }
        // no selection tint: it would hide the model's texture (the panel shows which one is picked)
        _mView.SetItems(items, null);
        if (frameOn is not null) _mView.FrameBounds(frameOn.Min, frameOn.Max);
    }

    /// <summary>The layer's mesh in the view: UVs flipped for display only, its texture if it has one.</summary>
    void UploadLayer(Layer l)
    {
        float[]? uv = null;
        if (l.Uv is { } u) { uv = (float[])u.Clone(); for (int i = 1; i < uv.Length; i += 2) uv[i] = 1f - uv[i]; }
        var tex = l.Uv is null ? null : DecodePng(l.TexPng);
        _mView.AddParts(LayerKey(l), [new SceneView.Part("layer", l.Pos, l.Idx, uv, tex?.Rgba, tex?.W ?? 0, tex?.H ?? 0, false)]);
    }

    /// <summary>The target's frame: bounds centre, lowest point, height and longest extent.</summary>
    (Vector3 Cen, float YMin, float H, float Frame)? TargetFrame(PyTarget t)
    {
        var info = (t.FrameFrom is { } ff ? _mView.Info(TargetKey(ff)) : null) ?? _mView.Info(TargetKey(t.Key));
        if (info is null) return null;
        var s = info.Max - info.Min;
        return ((info.Min + info.Max) / 2, info.Min.Y, MathF.Max(s.Y, 1e-3f), MathF.Max(MathF.Max(s.X, s.Y), MathF.Max(s.Z, 1e-3f)));
    }

    // ── importing ───────────────────────────────────────────────────────────────────────────

    async Task ImportModel(PyTarget t)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = $"Model for {t.Short}", AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Wavefront OBJ") { Patterns = ["*.obj"] }],
            });
            if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
            await ImportModelFile(t, path);
        }
        catch (Exception e) { Toast("could not import that model: " + e.Message); App.Log("ImportModel", e); }
    }

    internal async Task<bool> ImportModelFile(PyTarget t, string path)
    {
        var text = await File.ReadAllTextAsync(path);
        var (pos, idx, uv) = await Task.Run(() => ParseObj(text));
        if (pos.Length < 9 || idx.Length < 3) { Toast("no mesh found in " + Path.GetFileName(path)); return false; }
        var l = new Layer { Id = "L" + (++_layerSeq), Name = Path.GetFileNameWithoutExtension(path), Target = t.Key, Pos = pos, Idx = idx, Uv = uv };
        // a long-blade target: turn the model onto the blade axis (a foreign model rarely matches it)
        if (BladeTargets.Contains(t.Key) && TargetFrame(t) is { } f) l.Pos = OrientToBlade(pos, f);
        Identity(l);
        // a texture beside it with the same name comes along (model.obj + model.png)
        foreach (var ext in new[] { ".png", ".jpg", ".jpeg" })
        {
            var guess = Path.ChangeExtension(path, ext);
            if (l.Uv is not null && File.Exists(guess)) { l.TexPng = ToPng(await File.ReadAllBytesAsync(guess)); break; }
        }
        _mLayers.Add(l);
        _selLayer = l;
        _levelDirty = true;
        UploadLayer(l);
        ShowTargetScene();
        RefreshTargetPanel();
        Toast($"{l.Name} imported onto {t.Short}" + (BladeTargets.Contains(t.Key) ? " (turned onto the blade axis)" : " at its own size") +
              (l.Uv is null ? " — no UVs, so it can't take a texture" : ""));
        return true;
    }

    /// <summary>OBJ: unified v/vt indexing (a position used with two UVs becomes two vertices), faces fanned.</summary>
    static (float[] Pos, int[] Idx, float[]? Uv) ParseObj(string text)
    {
        var (verts, tris) = MiniNinjas.Mods.Prm.LoadObj(text);
        bool hasUv = text.Contains("\nvt ") || text.StartsWith("vt ");
        var pos = new float[verts.Count * 3];
        var uv = hasUv ? new float[verts.Count * 2] : null;
        for (int i = 0; i < verts.Count; i++)
        {
            var v = verts[i];
            pos[i * 3] = (float)v.P.X; pos[i * 3 + 1] = (float)v.P.Y; pos[i * 3 + 2] = (float)v.P.Z;
            if (uv is not null) { uv[i * 2] = (float)v.T.U; uv[i * 2 + 1] = (float)v.T.V; }
        }
        return (pos, [.. tris], uv);
    }

    static Vector3 Centroid(float[] p)
    {
        var c = Vector3.Zero; int n = p.Length / 3;
        for (int i = 0; i < n; i++) c += new Vector3(p[i * 3], p[i * 3 + 1], p[i * 3 + 2]);
        return n > 0 ? c / n : c;
    }

    /// <summary>Keep the model's own size and place (identityXform).</summary>
    static void Identity(Layer l) { var c = Centroid(l.Pos); l.Pivot = c; l.Off = c; l.Rot = Vector3.Zero; l.Scale = 1; }

    /// <summary>Fit to the target (fitToTarget): blades by their longest axis, the rest by height.</summary>
    void FitLayer(Layer l, PyTarget t)
    {
        if (TargetFrame(t) is not { } f) return;
        var mn = new Vector3(float.MaxValue); var mx = new Vector3(float.MinValue);
        for (int i = 0; i + 2 < l.Pos.Length; i += 3) { var v = new Vector3(l.Pos[i], l.Pos[i + 1], l.Pos[i + 2]); mn = Vector3.Min(mn, v); mx = Vector3.Max(mx, v); }
        var c = Centroid(l.Pos);
        l.Pivot = c; l.Rot = Vector3.Zero;
        if (BladeTargets.Contains(t.Key))
        {
            var ext = MathF.Max(MathF.Max(mx.X - mn.X, mx.Y - mn.Y), MathF.Max(mx.Z - mn.Z, 1e-3f));
            l.Scale = f.Frame / ext * 0.95f;
            l.Off = f.Cen;
        }
        else
        {
            l.Scale = f.H / MathF.Max(mx.Y - mn.Y, 1e-3f);
            l.Off = new Vector3(f.Cen.X, f.YMin + (c.Y - mn.Y) * l.Scale, f.Cen.Z);
        }
    }

    /// <summary>
    /// orientGeoToTarget: a full PCA frame (long→X, thin→Y, mid→Z, right-handed so nothing mirrors),
    /// scaled to the target's length along X and set on the grid at the target's centre.
    /// </summary>
    float[] OrientToBlade(float[] p, (Vector3 Cen, float YMin, float H, float Frame) f)
    {
        int n = p.Length / 3;
        var c = Centroid(p);
        var cov = new double[3, 3];
        for (int i = 0; i < n; i++)
        {
            double[] d = [p[i * 3] - c.X, p[i * 3 + 1] - c.Y, p[i * 3 + 2] - c.Z];
            for (int a = 0; a < 3; a++) for (int b = 0; b < 3; b++) cov[a, b] += d[a] * d[b];
        }
        var eig = new List<(double Val, Vector3 Vec)>();
        var A = (double[,])cov.Clone();
        for (int e = 0; e < 3; e++)
        {
            double[] x = [1, 0.3, 0.7];
            for (int it = 0; it < 220; it++)
            {
                var r = new double[3];
                for (int a = 0; a < 3; a++) for (int b = 0; b < 3; b++) r[a] += A[a, b] * x[b];
                var L = Math.Sqrt(r[0] * r[0] + r[1] * r[1] + r[2] * r[2]); if (L == 0) L = 1;
                x = [r[0] / L, r[1] / L, r[2] / L];
            }
            var Ax = new double[3];
            for (int a = 0; a < 3; a++) for (int b = 0; b < 3; b++) Ax[a] += A[a, b] * x[b];
            double val = x[0] * Ax[0] + x[1] * Ax[1] + x[2] * Ax[2];
            eig.Add((val, new Vector3((float)x[0], (float)x[1], (float)x[2])));
            for (int a = 0; a < 3; a++) for (int b = 0; b < 3; b++) A[a, b] -= val * x[a] * x[b];
        }
        eig.Sort((a, b) => b.Val.CompareTo(a.Val));
        var L1 = Vector3.Normalize(eig[0].Vec); var M1 = eig[1].Vec;
        float lo = float.MaxValue, hi = float.MinValue;
        for (int i = 0; i < n; i++) { var q = Vector3.Dot(new Vector3(p[i * 3], p[i * 3 + 1], p[i * 3 + 2]) - c, L1); lo = MathF.Min(lo, q); hi = MathF.Max(hi, q); }
        var ti = _target is { } k ? _mView.Info(TargetKey(k)) : null;
        // ⚠ WHICH END IS THE HANDLE: PCA gives the axis, not its sign, so a blade could land tip-first
        // (Python leaves that to a 180° turn). The handle is where the detail is -- the vertices'
        // mean sits toward it -- in the game's weapon and in almost any model; point them the same way.
        if (ti is not null)
        {
            float targetSide = ti.Centroid.X - (ti.Min.X + ti.Max.X) / 2;       // the game's handle end, along +X
            float modelSide = -(lo + hi) / 2;                                   // the mean sits at 0 on L1
            if (MathF.Abs(targetSide) > 1e-3f && MathF.Abs(modelSide) > 1e-3f && MathF.Sign(targetSide) != MathF.Sign(modelSide))
            { L1 = -L1; M1 = -M1; (lo, hi) = (-hi, -lo); }
        }
        var S1 = Vector3.Normalize(Vector3.Cross(L1, M1));
        M1 = Vector3.Cross(S1, L1);
        // the target's own extent along its blade axis (+X), from its bounds
        var tLen = ti is not null ? ti.Max.X - ti.Min.X : f.Frame;
        float s = MathF.Max(tLen, 1e-3f) / MathF.Max(hi - lo, 1e-3f);
        var o = new float[p.Length];
        var mn = new Vector3(float.MaxValue); var mx = new Vector3(float.MinValue);
        for (int i = 0; i < n; i++)
        {
            var d = new Vector3(p[i * 3], p[i * 3 + 1], p[i * 3 + 2]) - c;
            var r = new Vector3(Vector3.Dot(L1, d), Vector3.Dot(S1, d), Vector3.Dot(M1, d)) * s;
            o[i * 3] = r.X; o[i * 3 + 1] = r.Y; o[i * 3 + 2] = r.Z;
            mn = Vector3.Min(mn, r); mx = Vector3.Max(mx, r);
        }
        // ⚠ centred by its BOUNDS, not the vertex mean: a detailed handle drags the mean toward it,
        // and the blade came out a third of its length past the game's (Python does the same)
        var shift = new Vector3(f.Cen.X - (mn.X + mx.X) / 2, f.YMin - mn.Y, f.Cen.Z - (mn.Z + mx.Z) / 2);
        for (int i = 0; i < n; i++) { o[i * 3] += shift.X; o[i * 3 + 1] += shift.Y; o[i * 3 + 2] += shift.Z; }
        return o;
    }

    static byte[] ToPng(byte[] image)
    {
        using var ms = new MemoryStream(image);
        using var bmp = new Avalonia.Media.Imaging.Bitmap(ms);
        using var outMs = new MemoryStream();
        bmp.Save(outMs);
        return outMs.ToArray();
    }

    // ── the panel ───────────────────────────────────────────────────────────────────────────

    /// <summary>Layers: the base (the game's mesh) and every model imported onto this target.</summary>
    void LayersSection(PyTarget t)
    {
        _mDetails.Children.Add(Lab("Layers", 18));
        _mDetails.Children.Add(LayerRow(t.Short, "base · the game's mesh", _baseVisible, _selLayer is null,
            onPick: () => { _selLayer = null; ShowTargetScene(); RefreshTargetPanel(); },
            onEye: () => { _baseVisible = !_baseVisible; ShowTargetScene(); RefreshTargetPanel(); }, onDelete: null));
        foreach (var l in _mLayers.Where(l => l.Target == t.Key))
        {
            var lay = l;
            _mDetails.Children.Add(LayerRow(l.Name, $"{l.Pos.Length / 3:N0} v · {l.Idx.Length / 3:N0} tris" + (l.Uv is null ? "" : " · UVs"), l.Visible, l == _selLayer,
                onPick: () => { _selLayer = lay; ShowTargetScene(); RefreshTargetPanel(); },
                onEye: () => { lay.Visible = !lay.Visible; ShowTargetScene(); RefreshTargetPanel(); },
                onDelete: () => { _mLayers.Remove(lay); _levelDirty = true; if (_selLayer == lay) _selLayer = null; ShowTargetScene(); RefreshTargetPanel(); Toast(lay.Name + " removed"); }));
        }
        var imp = Sbtn("Import model (.obj)…");
        imp.Click += async (_, _) => await ImportModel(t);
        _mDetails.Children.Add(WithTop(imp, 4));
        if (!ModExport.MeshTargets.Contains(t.Key))
            _mDetails.Children.Add(WithTop(Hint("A model on this target is for looking only — the launcher can swap the mesh of the sword, backpack, Futo's hammer, Suzume's flute, Kunoichi's spear and Shun's bow."), 6));
        if (_selLayer is { } sl && sl.Target == t.Key) LayerEditor(sl, t);
    }

    Control LayerRow(string name, string sub, bool visible, bool selected, Action onPick, Action onEye, Action? onDelete)
    {
        var eye = new Button { Content = visible ? "👁" : "—", Width = 28 }; eye.Classes.Add("tool");
        ToolTip.SetTip(eye, visible ? "Hide" : "Show");
        eye.Click += (_, _) => onEye();
        var right = new StackPanel { Orientation = Orientation.Horizontal, Children = { eye } };
        if (onDelete is not null)
        {
            var del = new Button { Content = "✕", Width = 28 }; del.Classes.Add("tool");
            ToolTip.SetTip(del, "Remove this model");
            del.Click += (_, _) => onDelete();
            right.Children.Add(del);
        }
        DockPanel.SetDock(right, Dock.Right);
        var text = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = name, FontSize = 12.5, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Opacity = visible ? 1 : 0.5 },
                new TextBlock { Text = sub, FontSize = 10.5, Foreground = Brush.Parse("#9C8C74") },
            },
        };
        var row = new Border
        {
            Padding = new Thickness(8, 5), Margin = new Thickness(0, 0, 0, 5), CornerRadius = new CornerRadius(7),
            Background = Brush.Parse(selected ? "#2A1710" : "#1C1811"), BorderBrush = Brush.Parse(selected ? "#D24B2C" : "#392F22"), BorderThickness = new Thickness(1),
            Child = new DockPanel { Children = { right, text } }, Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        row.PointerPressed += (_, e) => { if (e.Source is not Button && (e.Source as Control)?.FindAncestorOfType<Button>() is null) onPick(); };
        return row;
    }

    /// <summary>The selected model: where it sits, its turn and size, fitting, and its own texture.</summary>
    void LayerEditor(Layer l, PyTarget t)
    {
        _mDetails.Children.Add(Lab("Selected model", 14));
        NumericUpDown Box(float v, decimal step)
        {
            var n = NumBox(step); n.Value = (decimal)MathF.Round(v, 2); n.MinWidth = 0; n.HorizontalAlignment = HorizontalAlignment.Stretch;
            return n;
        }
        Grid Row3(string label, NumericUpDown a, NumericUpDown b, NumericUpDown c)
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("62,*,*,*"), Margin = new Thickness(0, 0, 0, 6) };
            var lab = new TextBlock { Text = label, FontSize = 11.5, Foreground = Brush.Parse("#9C8C74"), VerticalAlignment = VerticalAlignment.Center };
            g.Children.Add(lab);
            int col = 1;
            foreach (var n in new[] { a, b, c }) { Grid.SetColumn(n, col++); n.Margin = new Thickness(0, 0, 4, 0); g.Children.Add(n); }
            return g;
        }
        var ox = Box(l.Off.X, 1); var oy = Box(l.Off.Y, 1); var oz = Box(l.Off.Z, 1);
        var rx = Box(l.Rot.X, 15); var ry = Box(l.Rot.Y, 15); var rz = Box(l.Rot.Z, 15);
        var sc = Box(l.Scale * 100, 5); sc.Minimum = 0.01m;
        void Changed()
        {
            l.Off = new Vector3((float)(ox.Value ?? 0), (float)(oy.Value ?? 0), (float)(oz.Value ?? 0));
            l.Rot = new Vector3((float)(rx.Value ?? 0), (float)(ry.Value ?? 0), (float)(rz.Value ?? 0));
            l.Scale = MathF.Max(0.0001f, (float)(sc.Value ?? 100) / 100f);
            ShowTargetScene();
        }
        foreach (var n in new[] { ox, oy, oz, rx, ry, rz, sc }) n.ValueChanged += (_, _) => Changed();
        _mDetails.Children.Add(Row3("Position", ox, oy, oz));
        _mDetails.Children.Add(Row3("Turn °", rx, ry, rz));
        var scRow = new Grid { ColumnDefinitions = new ColumnDefinitions("62,*"), Margin = new Thickness(0, 0, 0, 6) };
        scRow.Children.Add(new TextBlock { Text = "Scale %", FontSize = 11.5, Foreground = Brush.Parse("#9C8C74"), VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(sc, 1); scRow.Children.Add(sc);
        _mDetails.Children.Add(scRow);

        var fit = Sbtn("✦ Fit to " + t.Short); ToolTip.SetTip(fit, BladeTargets.Contains(t.Key) ? "Scale its longest side to the blade and centre it" : "Scale it to the target's height and stand it where the target stands");
        fit.Click += (_, _) => { FitLayer(l, t); ShowTargetScene(); RefreshTargetPanel(); Toast($"{l.Name} fitted to {t.Short}"); };
        var orig = Sbtn("Original size"); ToolTip.SetTip(orig, "Back to the model's own size and place");
        orig.Click += (_, _) => { Identity(l); ShowTargetScene(); RefreshTargetPanel(); };
        var row = new WrapPanel { Children = { fit, orig } };
        foreach (var b in row.Children) b.Margin = new Thickness(0, 0, 5, 5);
        if (BladeTargets.Contains(t.Key))
        {
            var orient = Sbtn("Orient onto blade"); ToolTip.SetTip(orient, "Turn its longest axis onto the blade, flat side down");
            orient.Click += (_, _) => { if (TargetFrame(t) is { } f) { l.Pos = OrientToBlade(l.Pos, f); Identity(l); UploadLayer(l); ShowTargetScene(); RefreshTargetPanel(); } };
            orient.Margin = new Thickness(0, 0, 5, 5);
            row.Children.Add(orient);
        }
        _mDetails.Children.Add(row);

        // its own texture
        _mDetails.Children.Add(Lab("Model texture", 10));
        if (l.Uv is null) { _mDetails.Children.Add(Hint("This model has no UVs, so a texture can't be mapped onto it.")); return; }
        if (l.TexPng is { } png)
        {
            try
            {
                using var ms = new MemoryStream(png);
                var bmp = new Avalonia.Media.Imaging.Bitmap(ms);
                _mDetails.Children.Add(new Border
                {
                    Width = 96, Height = 96, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(6), ClipToBounds = true,
                    BorderBrush = Brush.Parse("#4FA085"), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 6),
                    Child = new Image { Source = bmp, Stretch = Stretch.UniformToFill },
                });
            }
            catch { }
        }
        var timp = Sbtn(l.TexPng is null ? "Import texture…" : "Replace texture…");
        timp.Click += async (_, _) =>
        {
            try
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Texture for " + l.Name, AllowMultiple = false,
                    FileTypeFilter = [new FilePickerFileType("Images") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp"] }],
                });
                if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
                l.TexPng = ToPng(await File.ReadAllBytesAsync(path));
                UploadLayer(l); ShowTargetScene(); RefreshTargetPanel();
            }
            catch (Exception e) { Toast("could not use that picture: " + e.Message); }
        };
        var trow = new WrapPanel { Children = { timp } };
        if (l.TexPng is not null)
        {
            var trem = Sbtn("Remove");
            trem.Click += (_, _) => { l.TexPng = null; UploadLayer(l); ShowTargetScene(); RefreshTargetPanel(); };
            trem.Margin = new Thickness(5, 0, 0, 0);
            trow.Children.Add(trem);
        }
        _mDetails.Children.Add(trow);
        if (ModExport.TargetSlot.TryGetValue(t.Key, out var slot))
            _mDetails.Children.Add(WithTop(Hint($"In game this texture goes into the {GroupName(t.Short, slot)} slot."), 6));
    }

    // ── for Mod Builder ─────────────────────────────────────────────────────────────────────

    /// <summary>One model per mesh target (the selected one if it is there, else the newest), placed and written as OBJ.</summary>
    List<MeshExport> CollectMeshExports()
    {
        var list = new List<MeshExport>();
        foreach (var key in ModExport.MeshTargets)
        {
            var ls = _mLayers.Where(l => l.Target == key).ToList();
            if (ls.Count == 0) continue;
            var l = ls.Contains(_selLayer!) ? _selLayer! : ls[^1];
            var label = PyStudio.Targets.FirstOrDefault(x => x.Key == key)?.Label ?? key;
            list.Add(new MeshExport(key, l.Name, LayerObj(l, label), l.Uv is not null, l.Uv is null ? null : l.TexPng));
        }
        return list;
    }

    /// <summary>layerToObjText: placed vertices (4 dp), the file's own UVs, 1-based faces.</summary>
    static string LayerObj(Layer l, string replaces)
    {
        var inv = CultureInfo.InvariantCulture;
        var m = l.Matrix();
        var sb = new StringBuilder($"# Mini Ninjas Mod Studio export\n# candidate: {l.Name}\n# replaces: {replaces}\n");
        for (int i = 0; i + 2 < l.Pos.Length; i += 3)
        {
            var v = Vector3.Transform(new Vector3(l.Pos[i], l.Pos[i + 1], l.Pos[i + 2]), m);
            sb.Append("v ").Append(v.X.ToString("0.0000", inv)).Append(' ').Append(v.Y.ToString("0.0000", inv)).Append(' ').Append(v.Z.ToString("0.0000", inv)).Append('\n');
        }
        if (l.Uv is { } uv)
        {
            for (int i = 0; i + 1 < uv.Length; i += 2) sb.Append("vt ").Append(uv[i].ToString("0.000000", inv)).Append(' ').Append(uv[i + 1].ToString("0.000000", inv)).Append('\n');
            for (int i = 0; i + 2 < l.Idx.Length; i += 3)
            {
                int a = l.Idx[i] + 1, b = l.Idx[i + 1] + 1, c = l.Idx[i + 2] + 1;
                sb.Append($"f {a}/{a} {b}/{b} {c}/{c}\n");
            }
        }
        else for (int i = 0; i + 2 < l.Idx.Length; i += 3) sb.Append($"f {l.Idx[i] + 1} {l.Idx[i + 1] + 1} {l.Idx[i + 2] + 1}\n");
        return sb.ToString();
    }
}
