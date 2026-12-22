using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// Model Studio mode: its columns and viewport. What is listed is StudioWindow.Browse.cs, exporting is
/// StudioWindow.Export.cs.
/// </summary>
/// <remarks>
/// The first half is the Level Editor's: the AssetLibrary scan of imported archives (scan_assets /
/// archives / archive_meshes) its raw scene pieces are read from. Model Studio's own lists read the
/// game's levels directly (IO.GameModels).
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
    readonly ListBox _meshList = new() { Focusable = true };
    readonly TextBlock _mState = Hint("—");
    readonly SceneView _mView = new();
    SkeletonView? _mBones;
    readonly TextBlock _sVerts = Num(), _sTris = Num(), _sSize = Num(), _sArchive = Num();
    readonly StackPanel _mDetails = new();
    int _meshLoad;

    static TextBlock Num() { var t = new TextBlock { Text = "—", FontSize = 13, FontWeight = FontWeight.SemiBold }; t.Classes.Add("mono"); return t; }

    Control BuildModels()
    {
        _mArchive.Classes.Add("inp");
        _mArchive.SelectionChanged += (_, _) => _ = PickArchiveSafe();
        SetUpList();
        _mBrowse.Classes.Add("inp");
        _mBrowse.ItemsSource = new[] { "Everything", "Game archives" };
        _mBrowse.SelectedIndex = 0;
        _mBrowse.SelectionChanged += (_, _) => BrowseChanged();
        _mSearch.TextChanged += (_, _) => { if (ArchiveMode) _ = PickArchiveSafe(); else FillNamed(); };
        _archiveBox.Children.Add(Lab("Level", 10));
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
        var export = BuildExportBox();
        DockPanel.SetDock(export, Dock.Bottom);
        left.Children.Add(export);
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
        // ⚠ the game's world is left-handed (as the Level Editor and the list's little pictures): unmirrored, everyone's left
        // hand was on their right
        _mView.MirrorZ = true;
        _mBones = new SkeletonView(_mView);
        var centre = new Grid { Children = { _mView, _mBones, hint, _mBones.Bar, stats } };

        _mDetails.Margin = new Thickness(16);
        _mDetails.Children.Add(Lab("Model"));
        _mDetails.Children.Add(Hint("Pick something on the left to look at it. Everything comes straight out of the game's levels."));
        _mDetails.Children.Add(WithTop(Hint("Right-click to export it as FBX, with its textures and its skeleton. Hold Ctrl or Shift to pick several."), 8));

        return Columns(Side(left, true), centre, Side(new ScrollViewer { Content = _mDetails }, false));
    }

    void ModelsActivated()
    {
        Project(_projRoot is null ? "Model Studio" : ProjTitle, _levelDirty ? "UNSAVED" : _projRoot is null ? "BROWSING" : "SAVED");
        ProjectActions();
        Status(viewer: "ready", selected: "—", right: "orbit camera");
        if (Program.BrowseAll && _mBrowse.SelectedIndex != 1) { _mBrowse.SelectedIndex = 1; return; }
        FillList();
    }

    /// <summary>After Settings closes: the game folder may be another one, an import may have added archives.</summary>
    void ModelsRefresh()
    {
        _modelLevels = null; _rowsFor = null;
        if (_modelView is not null) FillList();
        if (!_libReady) return;
        _libReady = false;
        EnsureLibrary(LevelLibraryChanged);
    }

    /// <summary>The --browse-all stress test: every mesh of every level, one after another, then quit.</summary>
    async void StartBrowseAll()
    {
        Program.BrowseAll = false;
        // (--browse-each 100: only that many of every level)
        int shown = 0, bad = 0, each = int.TryParse(Program.Arg("--browse-each"), out int be) ? be : int.MaxValue;
        var log = new List<string>();
        try
        {
            for (int arch = 0; arch < _archiveStems.Count; arch++)
            {
                _mArchive.SelectedIndex = arch;
                for (int w = 0; w < 600 && (_rows.Count == 0 || !_rows[^1].Key.StartsWith(_archiveStems[arch] + ":")); w++) await Task.Delay(50);
                for (int i = 0, n = 0; i < _rows.Count && n < each; i++)
                {
                    if (_rows[i].Kind == "header") continue;
                    n++;
                    _meshList.Selection.Clear();
                    await PickRowSafe(_rows[i]);
                    shown++; if (_mView.Info("mesh:" + _rows[i].Key) is null) { bad++; log.Add("not shown: " + _rows[i].Key + " " + _rows[i].Text); }
                    await Task.Delay(1);
                }
                long before = Environment.WorkingSet >> 20;
                App.Log("browse-all", new Exception($"{_archiveStems[arch]}: {_rows.Count} rows, {before} MB in use, {GC.GetTotalMemory(true) >> 20} MB of it needed"));
            }
        }
        catch (Exception e) { App.Log("browse-all", e); }
        App.Log("browse-all", new Exception($"DONE: {shown} meshes shown in {_archiveStems.Count} levels, {bad} could not be, GL error: {_mView.GlError ?? "none"}" + Environment.NewLine + "  " + string.Join(Environment.NewLine + "  ", log)));
        Close();
    }
}
