using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// Model Studio mode: the game's meshes by archive, and the viewport to look at one.
/// </summary>
/// <remarks>
/// Lists come from the backend's AssetLibrary (scan_assets / archives / archive_meshes, the same
/// calls the Edge page would make); geometry from Api.MeshGeometry, the typed twin of <c>mesh</c>.
/// The library scan is SHARED with the Level Editor (<see cref="EnsureLibrary"/>).
/// </remarks>
public partial class StudioWindow
{
    // ── the library, shared by both modes ───────────────────────────────────────────────────

    internal readonly List<(string Scene, string Archive, int Meshes)> Archives = [];
    bool _libReady, _libScanning;
    readonly List<Action> _libWaiting = [];
    DispatcherTimer? _scanPoll;
    string _libState = "";

    /// <summary>Index the imported archives once (on a worker), then run <paramref name="ready"/>.</summary>
    internal void EnsureLibrary(Action ready, Action<string>? progress = null)
    {
        if (_libReady) { ready(); return; }
        _libWaiting.Add(ready);
        if (_libScanning) return;
        _libScanning = true;
        var r = Call(_api.scan_assets());
        if (r["ok"]?.GetValue<bool>() != true && !Str(r, "error").Contains("already"))
        {
            _libScanning = false; _libState = Str(r, "error"); progress?.Invoke(_libState);
            return;
        }
        _scanPoll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _scanPoll.Tick += (_, _) =>
        {
            var p = Call(_api.scan_progress());
            if (p["finished"]?.GetValue<bool>() != true) { _libState = "reading " + Str(p, "current") + "…"; progress?.Invoke(_libState); return; }
            _scanPoll?.Stop(); _scanPoll = null;
            _libScanning = false; _libReady = true;
            Archives.Clear();
            var a = Call(_api.archives());
            foreach (var n in a["items"] as JsonArray ?? [])
                if (n is JsonObject o && (o["meshes"]?.GetValue<int>() ?? 0) > 0)
                    Archives.Add((Str(o, "scene"), Str(o, "archive"), o["meshes"]?.GetValue<int>() ?? 0));
            var w = _libWaiting.ToList(); _libWaiting.Clear();
            foreach (var f in w) { try { f(); } catch (Exception e) { App.Log("library ready", e); } }
        };
        _scanPoll.Start();
    }

    /// <summary>One archive's meshes, largest first (the backend's order).</summary>
    internal List<JsonObject> MeshesOf(string scene, string archive)
    {
        var r = Call(_api.archive_meshes(scene, archive));
        return [.. (r["items"] as JsonArray ?? []).OfType<JsonObject>()];
    }

    internal static string MeshKey(string scene, string archive, JsonObject m) =>
        $"{scene}/{archive}/{Str(m, "file")}#{m["vertex"]}:{m["index"]}";

    /// <summary>Read a mesh off a worker and hand it to the view (cached in the view by key).</summary>
    internal async Task<SceneView.MeshInfo?> LoadMesh(SceneView view, string scene, string archive, JsonObject m)
    {
        var key = MeshKey(scene, archive, m);
        if (view.HasMesh(key)) return view.Info(key);
        string file = Str(m, "file");
        int vertex = m["vertex"]?.GetValue<int>() ?? 0, index = m["index"]?.GetValue<int>() ?? 0;
        var g = await Task.Run(() => _api.MeshGeometry(scene, archive, file, vertex, index));
        if (g is null) return null;
        return view.AddMesh(key, g.Value.Positions, g.Value.Indices);
    }

    // ── Model Studio ────────────────────────────────────────────────────────────────────────

    readonly ComboBox _mArchive = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    readonly ListBox _meshList = new();
    readonly TextBlock _mState = Hint("—");
    readonly SceneView _mView = new();
    readonly TextBlock _sVerts = Num(), _sTris = Num(), _sSize = Num(), _sArchive = Num();
    readonly StackPanel _mDetails = new();
    List<JsonObject> _meshes = [];
    int _meshLoad;

    static TextBlock Num() { var t = new TextBlock { Text = "—", FontSize = 13, FontWeight = FontWeight.SemiBold }; t.Classes.Add("mono"); return t; }

    Control BuildModels()
    {
        _mArchive.Classes.Add("inp");
        _mArchive.SelectionChanged += (_, _) => PickArchive();
        _meshList.SelectionChanged += async (_, _) => { if (_mBrowse.SelectedIndex == 1) await PickMeshSafe(); else await PickNamedSafe(); };
        _mBrowse.Classes.Add("inp");
        _mBrowse.ItemsSource = new[] { "Ninjas & props", "Game archives" };
        _mBrowse.SelectedIndex = 0;
        _mBrowse.SelectionChanged += (_, _) => BrowseChanged();
        _mSearch.TextChanged += (_, _) => { if (_mBrowse.SelectedIndex == 0) FillNamed(); };
        _archiveBox.Children.Add(Lab("Archive", 10));
        _archiveBox.Children.Add(_mArchive);
        _archiveBox.IsVisible = false;

        var left = new DockPanel { Margin = new Thickness(12) };
        var top = new StackPanel { Children = { Lab("Browse"), _mBrowse, WithTop(_mSearch, 8), _archiveBox, WithTop(_mState, 8), _mListLab } };
        DockPanel.SetDock(top, Dock.Top);
        left.Children.Add(top);
        // the picked ninja's TARGETS, under the list (the Python studio's Targets grid)
        // (scrolls on its own, so it never squeezes the list away)
        var targets = new ScrollViewer { Content = _targetBox, MaxHeight = 330, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        targets.Bind(IsVisibleProperty, _targetBox.GetObservable(IsVisibleProperty));
        DockPanel.SetDock(targets, Dock.Bottom);
        left.Children.Add(targets);
        left.Children.Add(_meshList);

        // the viewport, with the Python studio's floating stats card along the bottom
        Control Stat(string label, TextBlock value) => new StackPanel { Margin = new Thickness(0, 0, 26, 0), Children = { Lab(label), value } };
        var stats = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(14),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { Stat("Verts", _sVerts), Stat("Tris", _sTris), Stat("Size", _sSize), Stat("Scene", _sArchive) } },
            IsHitTestVisible = false,
        };
        stats.Classes.Add("stats");
        var hint = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(14),
            Child = new TextBlock { Text = "drag: orbit · right-drag: pan · wheel: zoom · double-click: frame", FontSize = 11, Foreground = Brush.Parse("#9C8C74"), Margin = new Thickness(6, 2) },
            IsHitTestVisible = false,
        };
        hint.Classes.Add("float");
        var centre = new Grid { Children = { _mView, hint, stats } };

        _mDetails.Margin = new Thickness(16);
        _mDetails.Children.Add(Lab("Mesh"));
        _mDetails.Children.Add(Hint("Pick a mesh on the left to look at it. Every mesh comes straight out of the game's level archives."));

        return Columns(Side(left, true), centre, Side(new ScrollViewer { Content = _mDetails }, false));
    }

    void ModelsActivated()
    {
        Project(_projRoot is null ? "Model Studio" : ProjTitle, _levelDirty ? "UNSAVED" : _projRoot is null ? "BROWSING" : "SAVED");
        ProjectActions();
        Status(viewer: "ready", selected: "—", right: "orbit camera");
        if (Program.BrowseAll && _mBrowse.SelectedIndex != 1) { _mBrowse.SelectedIndex = 1; return; }
        if (_mBrowse.SelectedIndex == 1) EnsureLibrary(FillArchives, s => SetHint(_mState, s, ""));
        else FillNamed();
    }

    /// <summary>After Settings closes: an import may have added archives.</summary>
    void ModelsRefresh()
    {
        if (!_libReady) return;
        _libReady = false;
        EnsureLibrary(() => { FillArchives(); LevelLibraryChanged(); }, s => SetHint(_mState, s, ""));
    }

    void FillArchives()
    {
        if (_mBrowse.SelectedIndex != 1) return;
        _mArchive.ItemsSource = Archives.Select(a => $"{a.Scene} / {a.Archive}   ·   {a.Meshes} meshes").ToList();
        if (Archives.Count == 0) { SetHint(_mState, "No meshes yet — import the game's assets in Settings.", "warn"); return; }
        SetHint(_mState, $"{Archives.Sum(a => a.Meshes):N0} meshes in {Archives.Count} archive(s)", "ok");
        if (_mArchive.SelectedIndex < 0) _mArchive.SelectedIndex = 0;
        if (Program.BrowseAll) StartBrowseAll();
    }

    void PickArchive()
    {
        int i = _mArchive.SelectedIndex;
        if (i < 0 || i >= Archives.Count) return;
        var (scene, archive, _) = Archives[i];
        _meshes = MeshesOf(scene, archive);
        int n = 0;
        // ⚠ NUMBERED, NOT NAMED: one level .prm holds every mesh of the level, so the file name is the
        // same on every row. Real prop names need the GMS<->PRP pairing (a later step).
        _meshList.ItemsSource = _meshes.Select(o => $"mesh {++n}   ·   {o["tris"]?.GetValue<int>() ?? 0:N0} tris").ToList();
        Status(level: scene);
        if (Program.StartModels && _meshes.Count > 0) _meshList.SelectedIndex = 0;
    }

    async Task PickMeshSafe()
    {
        // ⚠ an exception out of an async UI handler ends the process: everything in here is caught
        try { await PickMesh(); }
        catch (Exception e) { Toast("could not show that mesh: " + e.Message); App.Log("PickMesh", e); }
    }

    async Task PickMesh()
    {
        int i = _meshList.SelectedIndex, a = _mArchive.SelectedIndex;
        if (i < 0 || i >= _meshes.Count || a < 0 || a >= Archives.Count) return;
        var (scene, archive, _) = Archives[a];
        var m = _meshes[i];
        int ticket = ++_meshLoad;
        Status(viewer: "loading…");
        var info = await LoadMesh(_mView, scene, archive, m);
        if (ticket != _meshLoad) return;                     // a newer pick has come in since
        Status(viewer: "ready", selected: $"mesh {i + 1}");
        if (info is null) { Toast("that mesh could not be read"); _mView.SetItems([], null); return; }
        _mView.FocusGroup = null;
        _subject = null; _targetBox.IsVisible = false;
        _mView.ShowSingle(MeshKey(scene, archive, m));
        var size = info.Max - info.Min;
        _sVerts.Text = $"{m["verts"]?.GetValue<int>() ?? 0:N0}";
        _sTris.Text = $"{info.Tris:N0}";
        _sSize.Text = $"{size.X / 100:0.0} × {size.Y / 100:0.0} × {size.Z / 100:0.0} m";
        _sArchive.Text = scene;
        _mDetails.Children.Clear();
        _mDetails.Children.Add(Lab("Mesh"));
        _mDetails.Children.Add(new TextBlock { Text = $"mesh {i + 1}", FontSize = 14, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 10) });
        void Row(string k, string v)
        {
            var val = new TextBlock { Text = v, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right };
            DockPanel.SetDock(val, Dock.Right);
            _mDetails.Children.Add(new DockPanel { Margin = new Thickness(0, 0, 0, 6), Children = { val, new TextBlock { Text = k, FontSize = 12, Foreground = Brush.Parse("#9C8C74") } } });
        }
        Row("Scene", scene);
        Row("Archive", archive);
        Row("File", Str(m, "file").Replace('\\', '/').Split('/').Last());
        Row("Vertex chunk", Str(m, "vertex"));
        Row("Index chunk", Str(m, "index"));
        Row("Size", _sSize.Text);
        _mDetails.Children.Add(WithTop(Hint("Size is in metres (the game measures in centimetres)."), 8));
    }

    /// <summary>The --browse-all stress test: every mesh of every archive, one per tick, then quit.</summary>
    void StartBrowseAll()
    {
        int arch = 0, mesh = 0, shown = 0;
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
        t.Tick += (_, _) =>
        {
            if (arch >= Archives.Count)
            {
                t.Stop();
                App.Log("browse-all", new Exception($"DONE: {shown} meshes shown in {Archives.Count} archives, GL error: {_mView.GlError ?? "none"}"));
                Close();
                return;
            }
            if (_mArchive.SelectedIndex != arch) { _mArchive.SelectedIndex = arch; mesh = 0; return; }
            if (mesh >= _meshes.Count) { arch++; return; }
            _meshList.SelectedIndex = mesh++;
            shown++;
        };
        t.Start();
    }
}
