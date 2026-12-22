using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiniNinjas.Mods;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// Model Studio's list. "Everything": the NINJAS FIRST (each opening its targets), then every character,
/// weapon, item and prop of the game by its real name, a row for each look. "Game archives": one level's
/// meshes, each with its name and texture. Ctrl and Shift pick several; a right click exports them.
/// </summary>
/// <remarks>
/// (the author 2026-11-30: "in mod studio tab i also need the default browse option where the ninjas show up
/// first prioritised"; 2026-12-15: "rightclick on any asset too export it as fbx? we also need a way too
/// select multiple assets at once" and "can you find the names for the unamed meshes? and get their
/// texture".) Some 12,000 rows: the rows are DATA and only those on screen are built (ListBox's own
/// VirtualizingStackPanel), so never put controls in ItemsSource here again.
/// </remarks>
public partial class StudioWindow
{
    readonly ComboBox _mBrowse = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    readonly TextBox _mSearch = Inp("Search characters, weapons & props…");
    readonly StackPanel _archiveBox = new();
    readonly TextBlock _mListLab = Lab("Everything", 16);

    /// <summary>One row: a heading, a ninja ("subject"), an asset of the catalogue in one look, an imported prop ("entity"), or one mesh of an archive.</summary>
    sealed class Row(string kind, string key, string text, string sub)
    {
        public string Kind => kind;
        public string Key => key;
        public string Text => text;
        public string Sub => sub;
        public Catalogue.Entry? Asset;
        public int Variant, Section;
        public string Thumb = "";
        public ArchiveMesh? Mesh;
        public string Zip = "";
        public string Hay = "";                                // what a search looks in besides the name
    }
    List<Row> _rows = [];

    bool ArchiveMode => _mBrowse.SelectedIndex == 1;

    void BrowseChanged()
    {
        _archiveBox.IsVisible = ArchiveMode;
        _targetBox.IsVisible = !ArchiveMode && _subject is not null;
        _mListLab.Text = ArchiveMode ? "MESHES" : "EVERYTHING";
        _mSearch.Watermark = ArchiveMode ? "Search this level's meshes…" : "Search characters, weapons & props…";
        _rowsFor = null;
        ShowRows([]);
        FillList();
    }

    void FillList() { if (ArchiveMode) FillArchives(); else FillNamed(); }

    void ShowRows(List<Row> rows)
    {
        _rows = rows;
        _meshList.ItemsSource = rows;
        PickedChanged();
    }

    // ── everything ──────────────────────────────────────────────────────────────────────────

    static readonly string[] Sections = ["CHARACTERS", "WEAPONS & ITEMS", "PROPS"];
    List<Row>? _assetRows;
    List<Catalogue.Entry>? _assetRowsOf;

    /// <summary>The catalogue as rows, sorted by section and name (made once per catalogue).</summary>
    List<Row> AssetRows()
    {
        var cat = _api.CatalogueRows();
        if (_assetRows is not null && ReferenceEquals(cat, _assetRowsOf)) return _assetRows;
        var l = new List<Row>(cat.Count);
        foreach (var e in cat)
        {
            if (e.Helper.Length > 0 || Catalogue.IsHelper(e) || e.Materials.Length > 0 && e.Materials.All(ModelNames.Unseen)) continue;            // invisible shapes: the archive list has them
            int section = e.Bones > 10 ? 0 : e.Bones > 0 ? 1 : 2;
            var what = $"{e.Tris:N0} tris" + (e.Bones > 10 ? $" · {e.Bones} bones" : "") + (e.Materials.Length > 0 && section > 0 ? " · " + ModelNames.Material(e.Materials[0]).Replace('_', ' ') : "");
            var hay = (string.Join(' ', e.Names ?? []) + " " + e.Name + " " + string.Join(' ', e.Materials) + " " + string.Join(' ', e.Levels.Keys)).ToLowerInvariant();
            var looks = e.Looks is { Length: > 0 } k ? k : [new Catalogue.Look(0, e.Label)];
            foreach (var look in looks)
                l.Add(new Row("asset", e.Id + ":" + look.Variant, look.Name.Length > 0 ? look.Name : e.Label, what)
                {
                    Asset = e, Variant = look.Variant, Section = section, Hay = hay,
                    Thumb = CatalogueBuild.ThumbName(e.Id, look.Variant, looks[0].Variant),
                });
        }
        _assetRowsOf = cat;
        return _assetRows = [.. l.OrderBy(r => r.Section).ThenBy(r => r.Text, StringComparer.OrdinalIgnoreCase).ThenByDescending(r => r.Asset!.Tris)];
    }

    string? _rowsFor;

    /// <summary>The ninjas, then everything else by section -- filtered by the search box (a ninja's gear is a target of its ninja).</summary>
    void FillNamed()
    {
        if (ArchiveMode) return;
        var q = (_mSearch.Text ?? "").Trim();
        var subj = Call(_api.subjects());
        bool have = subj["have"]?.GetValue<bool>() == true;
        var ents = (Call(_api.entities())["items"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var assets = AssetRows();
        // nothing new since the list was made: keep it, with its place and what is picked in it
        var stamp = $"{q}|{have}|{ents.Count}|{assets.Count}|{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(assets)}";
        if (_rowsFor == stamp && _rows.Count > 0) return;
        _rowsFor = stamp;

        var terms = q.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool Named(string t) => terms.All(x => t.Contains(x, StringComparison.OrdinalIgnoreCase));
        var rows = new List<Row>();
        void Add(string head, List<Row> l) { if (l.Count == 0) return; rows.Add(new Row("header", "", head, "")); rows.AddRange(l); }

        var ninjas = new List<Row>();
        if (have)
            foreach (var o in (subj["items"] as JsonArray ?? []).OfType<JsonObject>())
                // gear is no longer its own row: it is a TARGET of its ninja (the Python studio's way)
                if (o["ninja"]?.GetValue<bool>() == true && Named(Str(o, "label")))
                    ninjas.Add(new Row("subject", Str(o, "key"), $"{Str(o, "glyph")}   {Str(o, "label")}", Str(o, "hint")));
        Add("NINJAS", ninjas);
        var counts = new int[Sections.Length];
        for (int s = 0; s < Sections.Length; s++)
        {
            // found by its name first, then by its texture or level
            var mine = assets.Where(r => r.Section == s).ToList();
            var found = mine.Where(r => Named(r.Text)).ToList();
            if (terms.Length > 0) { var got = found.ToHashSet(); found.AddRange(mine.Where(r => !got.Contains(r) && terms.All(r.Hay.Contains))); }
            counts[s] = found.Count;
            Add(Sections[s], found);
        }
        var known = assets.Select(r => r.Asset!.Id).ToHashSet();
        Add("IMPORTED", [.. ents.Where(o => !known.Contains(Str(o, "id")) && Named(Str(o, "name"))).Select(o => new Row("entity", Str(o, "id"), Str(o, "name"), $"{o["tris"]?.GetValue<int>() ?? 0:N0} tris"))]);
        ShowRows(rows);

        if (!have && assets.Count == 0)
            SetHint(_mState, _gameDataTask is not null ? "Reading the ninjas from the game…" : "Everything here is read from the game — set the game folder in Settings.", "warn");
        else if (rows.Count == 0) SetHint(_mState, "Nothing is called that.", "warn");
        else SetHint(_mState, string.Join(" · ", new (int N, string What)[] { (ninjas.Count, "ninjas"), (counts[0], "characters"), (counts[1], "weapons & items"), (counts[2], "props") }.Where(x => x.N > 0).Select(x => $"{x.N:N0} {x.What}")), "ok");
        // the catalogue is this studio's own, read from the game: made the first time it is missing or older
        if (!CatalogueBuild.HaveOwn(AssetsHere)) StartCatalogueBuild();
        else if (!CatalogueBuild.ThumbsCurrent(AssetsHere)) StartCatalogueBuild(picturesOnly: true);

        if (Program.StartTarget is { } st && PyStudio.Targets.FirstOrDefault(x => x.Key == st) is { } stt)
        {
            Program.StartTarget = null;
            _ = Dispatcher.UIThread.InvokeAsync(async () =>
            {
                await SetTargetSafe(stt.Key);
                if (Program.ReskinSlot is { } rs && File.Exists(Program.ReskinImage)) ApplySlotTexture(rs, File.ReadAllBytes(Program.ReskinImage!));
                if (Program.ImportModel is { } im && File.Exists(im)) await ImportModelFile(stt, im);
                // (a test: --new-after <ms>: New pressed that long after the import -- its question shows, or it empties)
                if (int.TryParse(Program.Arg("--new-after"), out int na)) { await Task.Delay(na); if (Program.Has("--new-drop")) _levelDirty = false; _ = NewProject(); }
                if (Program.ExportMod is { } ex)
                {
                    await Task.Delay(1500);
                    ShowMode("mod");
                    await ExportMod(ex);
                }
            });
        }
        else if (Program.StartModels && _meshList.SelectedIndex < 0) _meshList.SelectedIndex = rows.FindIndex(r => r.Kind != "header");
    }

    /// <summary>The catalogue or its pictures were made again.</summary>
    void NamedRefresh()
    {
        _rowsFor = null; _assetRowsOf = null;
        if (_modelView is not null && !ArchiveMode) FillNamed();
    }

    // ── one level's meshes ──────────────────────────────────────────────────────────────────

    Dictionary<string, string>? _modelLevels;
    string _modelLevelsOf = "";
    readonly Dictionary<string, List<ArchiveMesh>> _archiveMeshes = [];
    List<string> _archiveStems = [];
    int _archiveLoad;

    /// <summary>Every level archive of the game folder, by its file's name.</summary>
    Dictionary<string, string> ModelLevels()
    {
        var game = _api.CleanGame();
        if (_modelLevels is null || _modelLevelsOf != game) { _modelLevels = GameModels.Levels(game, AssetsHere); _modelLevelsOf = game; _archiveMeshes.Clear(); }
        return _modelLevels;
    }

    static string LevelLabel(string stem) =>
        stem.Equals("frontend", StringComparison.OrdinalIgnoreCase) ? "Main menu" : stem.Replace("_Main", "").Replace('_', ' ');

    void FillArchives()
    {
        if (!ArchiveMode) return;
        // (the 22 "_loader" archives are the loading screens: no models in any of them)
        var stems = ModelLevels().Keys.Where(k => !k.EndsWith("_loader", StringComparison.OrdinalIgnoreCase)).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        if (stems.Count == 0) { SetHint(_mState, "No levels found — set the game folder in Settings.", "warn"); return; }
        if (!stems.SequenceEqual(_archiveStems))
        {
            _archiveStems = stems;
            _mArchive.ItemsSource = stems.Select(LevelLabel).ToList();
        }
        if (_mArchive.SelectedIndex < 0) _mArchive.SelectedIndex = 0;              // (its change fills the list)
        else _ = PickArchiveSafe();
        if (Program.BrowseAll) StartBrowseAll();
    }

    async Task PickArchiveSafe()
    {
        try { await PickArchive(); }
        catch (Exception e) { SetHint(_mState, "That level could not be read: " + e.Message, "warn"); App.Log("PickArchive", e); }
    }

    async Task PickArchive()
    {
        int i = _mArchive.SelectedIndex;
        if (!ArchiveMode || i < 0 || i >= _archiveStems.Count) return;
        var stem = _archiveStems[i];
        var zip = ModelLevels()[stem];
        int ticket = ++_archiveLoad;
        if (!_archiveMeshes.TryGetValue(stem, out var meshes))
        {
            SetHint(_mState, "Reading " + LevelLabel(stem) + "…", "");
            meshes = await Task.Run(() => GameModels.Meshes(zip));
            _archiveMeshes[stem] = meshes;
            if (ticket != _archiveLoad || !ArchiveMode) return;
        }
        var terms = (_mSearch.Text ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool Hit(ArchiveMesh m) => terms.All(t => m.Name.Contains(t, StringComparison.OrdinalIgnoreCase) || m.Material.Contains(t, StringComparison.OrdinalIgnoreCase));
        Row Of(ArchiveMesh m) => new("mesh", $"{stem}:{m.Prim}:{m.Vertex}", m.Name,
            $"{m.Tris:N0} tris" + (m.Bones > 0 ? $" · {m.Bones} bones" : "") + (m.Material.Length > 0 ? " · " + m.Material.Replace('_', ' ') : "") + (m.Textured ? "" : " · no texture") + (m.Hidden || m.Note.Length == 0 ? "" : " · " + m.Note)) { Mesh = m, Zip = zip };
        var shown = meshes.Where(m => !m.Hidden && Hit(m)).ToList();
        var unseen = meshes.Where(m => m.Hidden && Hit(m)).ToList();
        var rows = new List<Row>();
        if (shown.Count > 0) { rows.Add(new Row("header", "", "MESHES", "")); rows.AddRange(shown.Select(Of)); }
        if (unseen.Count > 0) { rows.Add(new Row("header", "", "NEVER SEEN IN THE GAME", "")); rows.AddRange(unseen.Select(Of)); }
        ShowRows(rows);
        if (rows.Count == 0) SetHint(_mState, "Nothing here is called that.", "warn");
        else SetHint(_mState, $"{shown.Count:N0} meshes" + (unseen.Count > 0 ? $" · {unseen.Count:N0} invisible shapes" : ""), "ok");
        Status(level: LevelLabel(stem));
        if (Program.StartModels && rows.Count > 1 && !Program.BrowseAll) _meshList.SelectedIndex = 1;
    }

    // ── the rows ────────────────────────────────────────────────────────────────────────────

    /// <summary>The list itself: rows built as they come on screen, several at a time with Ctrl or Shift, a menu on the right button.</summary>
    void SetUpList()
    {
        _meshList.SelectionMode = SelectionMode.Multiple;
        _meshList.ItemTemplate = new FuncDataTemplate<Row>((r, _) => r is null ? null : RowControl(r), supportsRecycling: false);
        ScrollViewer.SetHorizontalScrollBarVisibility(_meshList, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        // a heading is not something to pick
        _meshList.ContainerPrepared += (_, e) => e.Container.IsHitTestVisible = e.Index >= _rows.Count || _rows[e.Index].Kind != "header";
        _meshList.SelectionChanged += (_, e) =>
        {
            PickedChanged();
            if (e.AddedItems.OfType<Row>().LastOrDefault(r => r.Kind != "header") is { } r) _ = PickRowSafe(r);
        };
        _meshList.ContextRequested += (_, e) =>
        {
            // ⚠ the list picks the row under a right click by itself (and keeps a selection it is part of)
            e.Handled = true;
            var items = Picked();
            if (items.Count == 0 || (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is null) return;
            (_openMenu = ExportMenu(items)).Open(_meshList);
        };
    }

    /// <summary>The picked rows, headings left out, in the list's order.</summary>
    List<Row> Picked() => [.. _meshList.Selection.SelectedIndexes.Order().Where(i => i >= 0 && i < _rows.Count).Select(i => _rows[i]).Where(r => r.Kind != "header")];

    Control RowControl(Row r)
    {
        if (r.Kind == "header")
        {
            var h = new TextBlock { Text = r.Text, Margin = new Thickness(0, 8, 0, 0), IsHitTestVisible = false };
            h.Classes.Add("lab");
            return h;
        }
        if (r.Kind is "subject" or "entity")
        {
            var sub = new TextBlock { Text = r.Sub, FontSize = 10.5, Foreground = Brush.Parse("#9C8C74"), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(sub, Dock.Right);
            return new DockPanel
            {
                Children = { sub, new TextBlock { Text = r.Text, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 8, 0) } },
            };
        }
        var lines = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = r.Text.Replace('_', ' '), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = r.Sub, FontSize = 10, Foreground = Brush.Parse("#9C8C74"), TextTrimming = TextTrimming.CharacterEllipsis },
            },
        };
        ToolTip.SetTip(lines, r.Text + "\n" + r.Sub);
        if (r.Kind != "asset") return lines;
        var img = new Image { Stretch = Stretch.Uniform };
        var pic = new Border { Width = 32, Height = 32, Margin = new Thickness(-4, -2, 9, -2), CornerRadius = new CornerRadius(5), ClipToBounds = true, Background = Brush.Parse("#15120D"), Child = img };
        _ = LoadThumb(r.Thumb, img);
        DockPanel.SetDock(pic, Dock.Left);
        return new DockPanel { Children = { pic, lines } };
    }

    // ── looking at one ──────────────────────────────────────────────────────────────────────

    async Task PickRowSafe(Row r)
    {
        // ⚠ an exception out of an async UI handler ends the process: everything in here is caught
        try { await PickRow(r); }
        catch (Exception e) { Toast("could not show that: " + e.Message); App.Log("PickRow", e); Status(viewer: "ready"); }
    }

    /// <summary>How a row is read: what the viewport shows and what an export writes are the same model.</summary>
    Func<ModelData?> Reader(Row r)
    {
        var levels = ModelLevels();
        switch (r.Kind)
        {
            case "asset": return () => GameModels.Asset(levels, r.Asset!, r.Variant, r.Text);
            case "mesh": return () => GameModels.Mesh(r.Zip, r.Mesh!);
            case "entity": return () => _api.EntityParts(r.Key) is { } p ? GameModels.FromParts(r.Text, p) : null;
            default: return TargetItem(PyStudio.TargetsOf(r.Key).First()).Read;
        }
    }

    readonly Queue<string> _modelKeys = new();
    /// <summary>What the view does not keep of a model it has: its bones, and how many points it is.</summary>
    readonly Dictionary<string, (CharBone[] Bones, int Points)> _modelFacts = [];

    async Task PickRow(Row r)
    {
        if (r.Kind == "subject") { await OpenSubject(r.Key); return; }
        _subject = null; _targetBox.IsVisible = false;
        int ticket = ++_meshLoad; ++_targetLoad;
        Status(viewer: "loading…");
        var key = r.Kind + ":" + r.Key;
        var read = Reader(r);
        var png = new Dictionary<string, byte[]>();
        var info = await LoadParts(_mView, key, () =>
        {
            if (r.Kind == "entity") return _api.EntityParts(r.Key);
            var m = read();
            if (m is null || m.Parts.Count == 0) return null;
            var facts = (m.Bones, m.Parts.Sum(p => p.Pos.Length / 3));
            lock (_modelFacts) _modelFacts[key] = facts;
            return GameModels.View(m);
        }, png);
        // ⚠ the viewer keeps every mesh it was ever given: with 12,000 rows to click through, let the old ones go
        _modelKeys.Enqueue(key);
        while (_modelKeys.Count > 24) { var old = _modelKeys.Dequeue(); if (_modelKeys.Contains(old)) continue; _mView.Forget(old); lock (_modelFacts) _modelFacts.Remove(old); }
        if (ticket != _meshLoad) return;                           // a newer pick has come in since
        Status(viewer: "ready", selected: r.Text.Trim());
        if (info is null) { Toast("that could not be read"); _mView.SetItems([], null); _mBones!.Set([], 1); return; }
        (CharBone[] Bones, int Points) known; lock (_modelFacts) known = _modelFacts.GetValueOrDefault(key, ([], 0));
        int bones = known.Bones.Length, points = known.Points;
        _shownPng.Clear();
        foreach (var (g, p) in png) _shownPng[g] = p;
        _mView.FocusGroup = null;
        _mView.Face(bones > 10);
        _mView.ShowSingle(key);
        _mBones!.Set(known.Bones, BoneSize(info));

        var size = info.Max - info.Min;
        _sVerts.Text = points > 0 ? $"{points:N0}" : "—";
        _sTris.Text = $"{info.Tris:N0}";
        _sSize.Text = $"{size.X / 100:0.00} × {size.Y / 100:0.00} × {size.Z / 100:0.00} m";
        var what = r.Kind == "mesh" ? "Mesh" : r.Asset is { Bones: > 10 } ? "Character" : r.Asset is { Bones: > 0 } ? "Weapon or item" : "Prop";
        _sArchive.Text = r.Kind == "mesh" ? LevelLabel(r.Key.Split(':')[0]) : what.ToLowerInvariant();
        _mDetails.Children.Clear();
        _mDetails.Children.Add(Lab(what));
        _mDetails.Children.Add(new TextBlock { Text = r.Text.Trim().Replace('_', ' '), FontSize = 14, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        void Line(string k, string v)
        {
            if (v.Length == 0) return;
            var val = new TextBlock { Text = v, FontSize = 12, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Right, MaxWidth = 190 };
            DockPanel.SetDock(val, Dock.Right);
            _mDetails.Children.Add(new DockPanel { Margin = new Thickness(0, 0, 0, 6), Children = { val, new TextBlock { Text = k, FontSize = 12, Foreground = Brush.Parse("#9C8C74") } } });
        }
        Line("Triangles", $"{info.Tris:N0}");
        Line("Size", _sSize.Text);
        Line("Bones", bones > 0 ? bones.ToString() : "none");
        if (r.Asset is { } a)
            Line("Levels", string.Join(", ", a.Levels.Keys.Select(k => k.Equals("frontend", StringComparison.OrdinalIgnoreCase) ? "menu" : k.Split('_')[0]).Distinct(StringComparer.OrdinalIgnoreCase).Order()));
        if (r.Mesh is { } am) { Line("Material", am.Material.Replace('_', ' ')); Line("Note", am.Note); Line("Chunks", $"{am.Vertex} · {am.Index}"); }
        var export = Sbtn("Export as FBX…");
        export.Click += async (_, _) => await ExportSafe([r]);
        _mDetails.Children.Add(WithTop(export, 8));
        _mDetails.Children.Add(WithTop(Hint(bones > 0 ? "With its textures, its skeleton and its bone weights." : "With its textures. It has no skeleton."), 7));
        ShowTargets(r.Text.Trim(), info);
        if (bones > 0) _mDetails.Children.Add(_mBones.Panel());
    }

    /// <summary>How thick a skeleton is drawn goes by the model's longest side.</summary>
    static float BoneSize(SceneView.MeshInfo i) { var s = i.Max - i.Min; return MathF.Max(s.X, MathF.Max(s.Y, s.Z)); }

    /// <summary>Any geometry, read off a worker and handed to the view under a key (cached by key).</summary>
    internal async Task<SceneView.MeshInfo?> LoadGeometry(SceneView view, string key, Func<(float[] Positions, int[] Indices)?> read)
    {
        if (view.HasMesh(key)) return view.Info(key);
        var g = await Task.Run(read);
        return g is null ? null : view.AddMesh(key, g.Value.Positions, g.Value.Indices);
    }
}
